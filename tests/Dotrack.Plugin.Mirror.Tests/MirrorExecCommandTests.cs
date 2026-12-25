using System.Text;
using System.Text.Json;
using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Plugin.Mirror.Agent;
using Dotrack.Plugin.Mirror.Commands;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Exec;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Security;
using Dotrack.Plugin.Mirror.Tests.TestHelpers;
using Xunit;

namespace Dotrack.Plugin.Mirror.Tests;

public sealed class MirrorExecCommandTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "dotrack-mirror-exec-tests", Guid.NewGuid().ToString("N"));

    public MirrorExecCommandTests()
    {
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            try
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(42)]
    [InlineData(127)]
    public async Task MirrorExecCommand_PropagatesExactRemoteExitCodes(int remoteExitCode)
    {
        var (clientWs, serverWs) = InMemoryWebSocket.CreatePair();
        await using var serverChannel = new MirrorWebSocketFrameChannel(serverWs);

        var serverTask = Task.Run(async () =>
        {
            var openFrame = await serverChannel.ReceiveFrameAsync();
            Assert.NotNull(openFrame);
            Assert.Equal(MirrorFrameType.ExecOpen, openFrame.Value.Type);
            Assert.Equal(1u, openFrame.Value.StreamId);
            var open = openFrame.Value.DecodeJsonPayload<ExecOpenPayload>();
            Assert.Equal("target-01", open.AgentId);
            Assert.Equal(["cmd", "arg1"], open.Argv);

            await serverChannel.SendFrameAsync(MirrorFrame.CreateJson(
                MirrorFrameType.ExecStarted,
                1,
                MirrorFrameFlags.None,
                new ExecStartedPayload { RequestId = open.RequestId, Pid = 1001, StartedAt = "2026-12-17T05:00:00Z" }));

            await serverChannel.SendFrameAsync(MirrorFrame.CreateJson(
                MirrorFrameType.ExecExit,
                1,
                MirrorFrameFlags.Fin,
                new ExecExitPayload
                {
                    RequestId = open.RequestId,
                    ExitCode = remoteExitCode,
                    TimedOut = false,
                    Cancelled = false,
                    DurationMs = 15,
                }));
        });

        var connector = new FakeWebSocketConnector((_, _) => Task.FromResult(new MirrorWebSocketFrameChannel(clientWs)));
        var execRunner = new MirrorExecRunner(connector);
        var identityStore = new DeviceIdentityStore();
        var trustStore = new TrustedDeviceStore();

        var ctx = new FakeCommandContext(
            OutputFormat.Text,
            new Dictionary<string, string?>
            {
                [MirrorConfigurationKeys.RelayUrl] = "https://relay.example.com",
                [MirrorConfigurationKeys.DefaultTarget] = "target-01",
            },
            isInputRedirected: false,
            tempRoot: _tempRoot)
        {
            UnmatchedTokens = ["cmd", "arg1"],
        };
        TestDeviceAuthHelper.SeedClientIdentity(ctx, identityStore, trustStore, "target-01", "https://relay.example.com");

        var cmd = new MirrorExecCommand(execRunner, identityStore, trustStore);
        var exitCode = await cmd.ExecuteAsync(ctx);
        await serverTask;

        Assert.Equal(remoteExitCode, exitCode);
        Assert.Equal("wss://relay.example.com/exec/v1?agent=target-01", connector.LastConnectedUri?.ToString());
    }

    [Fact]
    public async Task MirrorExecCommand_UsageErrorsThrowCommandUsageException()
    {
        var connector = new FakeWebSocketConnector((_, _) => throw new InvalidOperationException("Should not connect."));
        var execRunner = new MirrorExecRunner(connector);
        var identityStore = new DeviceIdentityStore();
        var trustStore = new TrustedDeviceStore();

        var config = new Dictionary<string, string?>
        {
            [MirrorConfigurationKeys.RelayUrl] = "https://relay.example.com",
            [MirrorConfigurationKeys.DefaultTarget] = "target-01",
        };

        // Empty UnmatchedTokens -> exit 2 (CommandUsageException)
        var emptyCtx = new FakeCommandContext(OutputFormat.Text, config, tempRoot: _tempRoot) { UnmatchedTokens = [] };
        var cmd = new MirrorExecCommand(execRunner, identityStore, trustStore);
        await Assert.ThrowsAsync<CommandUsageException>(() => cmd.ExecuteAsync(emptyCtx));

        // Malformed --env -> exit 2
        var badEnvCtx = new FakeCommandContext(OutputFormat.Text, config, tempRoot: _tempRoot) { UnmatchedTokens = ["echo", "hi"] };
        var badEnvCmd = new MirrorExecCommand(execRunner, identityStore, trustStore) { Env = ["MISSING_EQUALS"] };
        await Assert.ThrowsAsync<CommandUsageException>(() => badEnvCmd.ExecuteAsync(badEnvCtx));

        // Negative --timeout -> exit 2
        var negTimeoutCmd = new MirrorExecCommand(execRunner, identityStore, trustStore) { TimeoutSeconds = -5 };
        await Assert.ThrowsAsync<CommandUsageException>(() => negTimeoutCmd.ExecuteAsync(badEnvCtx));
    }

    [Fact]
    public async Task MirrorExecCommand_StreamsLosslessBinaryStdinStdoutStderrAndReplenishesWindow()
    {
        var stdinBinary = new byte[] { 0x00, 0x01, 0x02, 0x7F, 0x80, 0xFE, 0xFF, 0x0D, 0x0A };
        var stdoutBinary = new byte[300 * 1024]; // > 256 KiB to trigger STREAM_WINDOW replenishment
        for (var i = 0; i < stdoutBinary.Length; i++)
        {
            stdoutBinary[i] = (byte)(i % 256);
        }

        var stderrBinary = new byte[] { 0xFA, 0x00, 0xFB, 0xFF };

        var receivedStdin = new MemoryStream();
        var sawStdinFin = false;
        var sawStreamWindow = false;
        var windowDeltaTotal = 0;

        var (clientWs, serverWs) = InMemoryWebSocket.CreatePair();
        await using var serverChannel = new MirrorWebSocketFrameChannel(serverWs);

        var serverTask = Task.Run(async () =>
        {
            var openFrame = await serverChannel.ReceiveFrameAsync();
            Assert.NotNull(openFrame);
            var open = openFrame.Value.DecodeJsonPayload<ExecOpenPayload>();
            Assert.True(open.HasStdin);
            Assert.Equal("mdt_device_binary_token", open.DeviceAuthToken);
            Assert.False(string.IsNullOrWhiteSpace(open.ClientDeviceId));
            Assert.Equal("1", open.Env!["FOO"]);

            // Read stdin chunks until Fin
            while (!sawStdinFin)
            {
                var f = await serverChannel.ReceiveFrameAsync();
                Assert.NotNull(f);
                if (f.Value.Type == MirrorFrameType.StdinData)
                {
                    if (!f.Value.Payload.IsEmpty)
                    {
                        receivedStdin.Write(f.Value.Payload.Span);
                    }

                    if (f.Value.IsFin)
                    {
                        sawStdinFin = true;
                    }
                }
            }

            // Send > 256 KiB raw binary stdout in 64 KiB chunks plus raw binary stderr
            for (var offset = 0; offset < stdoutBinary.Length; offset += MirrorProtocolConstants.MaxChunkBytes)
            {
                var len = Math.Min(MirrorProtocolConstants.MaxChunkBytes, stdoutBinary.Length - offset);
                var chunk = stdoutBinary.AsMemory(offset, len);
                await serverChannel.SendFrameAsync(MirrorFrame.CreateBinary(MirrorFrameType.StdoutData, 1, chunk, fin: false));
            }

            await serverChannel.SendFrameAsync(MirrorFrame.CreateBinary(MirrorFrameType.StdoutData, 1, ReadOnlyMemory<byte>.Empty, fin: true));
            await serverChannel.SendFrameAsync(MirrorFrame.CreateBinary(MirrorFrameType.StderrData, 1, stderrBinary, fin: true));

            // Expect STREAM_WINDOW replenishment from caller before sending EXEC_EXIT
            using var winCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var winFrame = await serverChannel.ReceiveFrameAsync(winCts.Token);
            Assert.NotNull(winFrame);
            Assert.Equal(MirrorFrameType.StreamWindow, winFrame.Value.Type);
            sawStreamWindow = true;
            windowDeltaTotal += winFrame.Value.DecodeJsonPayload<StreamWindowPayload>().DeltaBytes;

            await serverChannel.SendFrameAsync(MirrorFrame.CreateJson(
                MirrorFrameType.ExecExit,
                1,
                MirrorFrameFlags.Fin,
                new ExecExitPayload { RequestId = open.RequestId, ExitCode = 0, DurationMs = 20 }));
        });

        var store = new InMemorySecretStore();
        var identityStore = new DeviceIdentityStore();
        var trustStore = new TrustedDeviceStore();

        var connector = new FakeWebSocketConnector((_, _) => Task.FromResult(new MirrorWebSocketFrameChannel(clientWs)));
        var execRunner = new MirrorExecRunner(connector);

        var ctx = new FakeCommandContext(
            OutputFormat.Text,
            secretStore: store,
            stdinBytes: stdinBinary,
            isInputRedirected: true,
            tempRoot: _tempRoot)
        {
            UnmatchedTokens = ["cat"],
        };
        TestDeviceAuthHelper.SeedClientIdentity(ctx, identityStore, trustStore, "bin-agent", "http://127.0.0.1:8080", cachedToken: "mdt_device_binary_token");

        var cmd = new MirrorExecCommand(execRunner, identityStore, trustStore)
        {
            Relay = "http://127.0.0.1:8080",
            Target = "bin-agent",
            Env = ["FOO=1"],
        };

        var exitCode = await cmd.ExecuteAsync(ctx);
        await serverTask;

        Assert.Equal(0, exitCode);
        Assert.True(sawStdinFin);
        Assert.Equal(stdinBinary, receivedStdin.ToArray());
        Assert.Equal(stdoutBinary, ctx.StreamsImpl.StdoutBytes);
        Assert.Equal(stderrBinary, ctx.StreamsImpl.StderrBytes);
        Assert.True(sawStreamWindow);
        Assert.True(windowDeltaTotal >= MirrorProtocolConstants.WindowReplenishThresholdBytes);
    }

    [Fact]
    public async Task MirrorExecCommand_JsonOutputIsPureSingleObject_AndTransportErrorReturns255()
    {
        // 1. Pure single JSON object on stdout when --output json
        var (clientWs1, serverWs1) = InMemoryWebSocket.CreatePair();
        await using var srv1 = new MirrorWebSocketFrameChannel(serverWs1);

        var srvTask1 = Task.Run(async () =>
        {
            var open = (await srv1.ReceiveFrameAsync())!.Value.DecodeJsonPayload<ExecOpenPayload>();
            Assert.False(open.HasStdin); // --no-stdin enforced
            await srv1.SendFrameAsync(MirrorFrame.CreateBinary(MirrorFrameType.StdoutData, 1, "hello-json-stdout\n"u8.ToArray(), fin: true));
            await srv1.SendFrameAsync(MirrorFrame.CreateBinary(MirrorFrameType.StderrData, 1, "warn-stderr\n"u8.ToArray(), fin: true));
            await srv1.SendFrameAsync(MirrorFrame.CreateJson(
                MirrorFrameType.ExecExit,
                1,
                MirrorFrameFlags.Fin,
                new ExecExitPayload { RequestId = open.RequestId, ExitCode = 7, DurationMs = 33 }));
        });

        var execRunner1 = new MirrorExecRunner(new FakeWebSocketConnector((_, _) => Task.FromResult(new MirrorWebSocketFrameChannel(clientWs1))));
        var identityStore = new DeviceIdentityStore();
        var trustStore = new TrustedDeviceStore();

        var jsonCtx = new FakeCommandContext(OutputFormat.Json, isInputRedirected: true, tempRoot: _tempRoot) { UnmatchedTokens = ["test-cmd"] };
        TestDeviceAuthHelper.SeedClientIdentity(jsonCtx, identityStore, trustStore, "node-json", "https://relay.example.com");
        var cmd1 = new MirrorExecCommand(execRunner1, identityStore, trustStore)
        {
            Relay = "https://relay.example.com",
            Target = "node-json",
            NoStdin = true,
        };

        var exit1 = await cmd1.ExecuteAsync(jsonCtx);
        await srvTask1;

        Assert.Equal(7, exit1);
        Assert.Empty(jsonCtx.StreamsImpl.StdoutBytes); // Did not leak raw bytes into stdout
        var jsonLines = jsonCtx.OutputWriter.StdoutText.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(jsonLines);

        using (var doc = JsonDocument.Parse(jsonLines[0]))
        {
            Assert.True(doc.RootElement.GetProperty("transportOk").GetBoolean());
            Assert.Equal("node-json", doc.RootElement.GetProperty("agentId").GetString());
            Assert.Equal(7, doc.RootElement.GetProperty("remoteExitCode").GetInt32());
            Assert.Equal(33, doc.RootElement.GetProperty("durationMs").GetInt64());
            Assert.Equal("hello-json-stdout\n", doc.RootElement.GetProperty("stdout").GetString());
            Assert.Equal("warn-stderr\n", doc.RootElement.GetProperty("stderr").GetString());
        }

        // 2. STREAM_RESET (agent_offline) returns 255 with [mirror:agent_offline] on stderr and transportOk: false in JSON
        var (clientWs2, serverWs2) = InMemoryWebSocket.CreatePair();
        await using var srv2 = new MirrorWebSocketFrameChannel(serverWs2);
        var srvTask2 = Task.Run(async () =>
        {
            _ = await srv2.ReceiveFrameAsync();
            await srv2.SendFrameAsync(MirrorFrame.CreateJson(
                MirrorFrameType.StreamReset,
                1,
                MirrorFrameFlags.Fin,
                new StreamResetPayload { Code = MirrorErrorCodes.AgentOffline, Reason = "Target agent is offline" }));
        });

        var execRunner2 = new MirrorExecRunner(new FakeWebSocketConnector((_, _) => Task.FromResult(new MirrorWebSocketFrameChannel(clientWs2))));
        var errCtx = new FakeCommandContext(OutputFormat.Json, secretStore: jsonCtx.SecretStore, isInputRedirected: false, tempRoot: _tempRoot) { UnmatchedTokens = ["echo", "hi"] };
        TestDeviceAuthHelper.SeedClientIdentity(errCtx, identityStore, trustStore, "offline-node", "https://relay.example.com");
        var cmd2 = new MirrorExecCommand(execRunner2, identityStore, trustStore)
        {
            Relay = "https://relay.example.com",
            Target = "offline-node",
        };

        var exit2 = await cmd2.ExecuteAsync(errCtx);
        await srvTask2;

        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, exit2);
        Assert.Contains("[mirror:agent_offline]", errCtx.OutputWriter.StderrText, StringComparison.Ordinal);
        using (var doc = JsonDocument.Parse(errCtx.OutputWriter.StdoutText))
        {
            Assert.False(doc.RootElement.GetProperty("transportOk").GetBoolean());
            Assert.Equal(MirrorErrorCodes.AgentOffline, doc.RootElement.GetProperty("errorCode").GetString());
        }
    }

    [Fact]
    public async Task MirrorExecRunner_LocalCancelSendsSigintAndReturns130WhenGraceExpires()
    {
        var (clientWs, serverWs) = InMemoryWebSocket.CreatePair();
        await using var srv = new MirrorWebSocketFrameChannel(serverWs);

        var startedSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var receivedSignal = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receivedReset = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var serverTask = Task.Run(async () =>
        {
            var open = (await srv.ReceiveFrameAsync())!.Value.DecodeJsonPayload<ExecOpenPayload>();
            await srv.SendFrameAsync(MirrorFrame.CreateJson(
                MirrorFrameType.ExecStarted,
                1,
                MirrorFrameFlags.None,
                new ExecStartedPayload { RequestId = open.RequestId, Pid = 999, StartedAt = "2026-12-17T05:00:00Z" }));
            startedSent.TrySetResult();

            // Read frames from caller without replying EXEC_EXIT so grace period expires
            while (true)
            {
                var f = await srv.ReceiveFrameAsync();
                if (f is null)
                {
                    break;
                }

                if (f.Value.Type == MirrorFrameType.ExecSignal)
                {
                    receivedSignal.TrySetResult(f.Value.DecodeJsonPayload<ExecSignalPayload>().Signal);
                }
                else if (f.Value.Type == MirrorFrameType.StreamReset)
                {
                    receivedReset.TrySetResult(true);
                    break;
                }
            }
        });

        var runner = new MirrorExecRunner(new FakeWebSocketConnector((_, _) => Task.FromResult(new MirrorWebSocketFrameChannel(clientWs))));
        var ctx = new FakeCommandContext(OutputFormat.Json, isInputRedirected: false, tempRoot: _tempRoot);
        var identityStore = new DeviceIdentityStore();
        var trustStore = new TrustedDeviceStore();
        var (clientId, _) = TestDeviceAuthHelper.SeedClientIdentity(ctx, identityStore, trustStore, "slow-node", "https://relay.example.com");

        using var cts = new CancellationTokenSource();
        var execTask = runner.ExecuteAsync(
            new MirrorExecOptions
            {
                RelayBaseUri = new Uri("https://relay.example.com"),
                TargetAgentId = "slow-node",
                ClientDeviceId = clientId.DeviceId,
                Argv = ["sleep", "60"],
                CancelGracePeriod = TimeSpan.FromMilliseconds(250),
            },
            ctx,
            cts.Token);

        await startedSent.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(50);
        await cts.CancelAsync();

        var exitCode = await execTask.WaitAsync(TimeSpan.FromSeconds(15));
        await serverTask.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(MirrorProtocolConstants.ExitCodeCancelled, exitCode);
        Assert.Equal(MirrorProtocolConstants.SignalInt, await receivedSignal.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(await receivedReset.Task.WaitAsync(TimeSpan.FromSeconds(10)));

        using var doc = JsonDocument.Parse(ctx.OutputWriter.StdoutText);
        Assert.False(doc.RootElement.GetProperty("transportOk").GetBoolean());
        Assert.True(doc.RootElement.GetProperty("cancelled").GetBoolean());
        Assert.Equal("cancelled", doc.RootElement.GetProperty("errorCode").GetString());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task EndToEndInMemory_ExecAndRemoteProcessExecutor_RunsRealCommandWithEnvAndExitCode()
    {
        var store = new InMemorySecretStore();
        var identityStore = new DeviceIdentityStore();
        var trustStore = new TrustedDeviceStore();

        var shellCmd = OperatingSystem.IsWindows()
            ? "echo VAL=%MIRROR_TEST_VAR% && exit /b 42"
            : "echo VAL=$MIRROR_TEST_VAR && exit 42";

        var ctx = new FakeCommandContext(OutputFormat.Json, secretStore: store, isInputRedirected: false, tempRoot: _tempRoot)
        {
            UnmatchedTokens = [shellCmd],
        };
        var clientIdentity = identityStore.EnsureInitialized(
            ctx.Paths.DataDirectory,
            ctx.Secrets,
            new DeviceInitOptions { AllowCleartextFallback = true }).Identity;
        var clientSeed = identityStore.TryGetPrivateKeySeed(ctx.Secrets)!;
        var clientKeys = Ed25519DeviceCrypto.FromSeedBase64Url(clientSeed);

        var agentDataDir = Path.Combine(_tempRoot, "agent-data");
        Directory.CreateDirectory(agentDataDir);
        var auth = TestDeviceAuthHelper.CreateAuthorizedDevice(
            agentDataDir,
            "inmem-agent",
            clientDeviceId: clientIdentity.DeviceId,
            clientKeys: clientKeys);
        ctx.Secrets.SetSecret(
            MirrorProtocolConstants.SecretStoreScope,
            MirrorSecretKeys.DeviceGrantTokenPrefix + "inmem-agent",
            auth.DeviceToken);

        var (execClientWs, bridgeToExecWs) = InMemoryWebSocket.CreatePair();
        var (agentWs, bridgeToAgentWs) = InMemoryWebSocket.CreatePair();

        await using var agentChannel = new MirrorWebSocketFrameChannel(agentWs);
        await using var agentSender = new PrioritizedFrameSender(agentChannel);
        using var agentDiag = new StringWriter();
        await using var executor = new RemoteProcessExecutor(
            new AgentExecutionOptions
            {
                AgentId = "inmem-agent",
                Generation = 1,
                DefaultWorkDir = _tempRoot,
                DeviceAuthService = auth.DeviceAuth,
            },
            agentSender,
            agentDiag);

        // Simple in-memory bridge simulating relay forwarding between /exec/v1 and /tunnel/v1
        using var bridgeCts = new CancellationTokenSource();
        var bridgeTask = Task.Run(async () =>
        {
            await using var execSide = new MirrorWebSocketFrameChannel(bridgeToExecWs);
            await using var agentSide = new MirrorWebSocketFrameChannel(bridgeToAgentWs);

            var execToAgent = Task.Run(async () =>
            {
                while (!bridgeCts.Token.IsCancellationRequested)
                {
                    var f = await execSide.ReceiveFrameAsync(bridgeCts.Token);
                    if (f is null)
                    {
                        break;
                    }

                    switch (f.Value.Type)
                    {
                        case MirrorFrameType.ExecOpen:
                            executor.HandleExecOpen(f.Value.StreamId, f.Value.DecodeJsonPayload<ExecOpenPayload>());
                            break;
                        case MirrorFrameType.StdinData:
                            executor.HandleStdinData(f.Value.StreamId, f.Value.Payload, f.Value.IsFin);
                            break;
                        case MirrorFrameType.ExecSignal:
                            executor.HandleExecSignal(f.Value.StreamId, f.Value.DecodeJsonPayload<ExecSignalPayload>());
                            break;
                        case MirrorFrameType.StreamWindow:
                            executor.HandleStreamWindow(f.Value.StreamId, f.Value.DecodeJsonPayload<StreamWindowPayload>().DeltaBytes);
                            break;
                        case MirrorFrameType.StreamReset:
                            executor.HandleStreamReset(f.Value.StreamId, f.Value.DecodeJsonPayload<StreamResetPayload>());
                            break;
                    }
                }
            });

            var agentToExec = Task.Run(async () =>
            {
                while (!bridgeCts.Token.IsCancellationRequested)
                {
                    var f = await agentSide.ReceiveFrameAsync(bridgeCts.Token);
                    if (f is null)
                    {
                        break;
                    }

                    await execSide.SendFrameAsync(f.Value, bridgeCts.Token);
                    if (f.Value.Type is MirrorFrameType.ExecExit or MirrorFrameType.StreamReset)
                    {
                        break;
                    }
                }
            });

            await Task.WhenAny(execToAgent, agentToExec);
        });

        var execRunner = new MirrorExecRunner(new FakeWebSocketConnector((_, _) => Task.FromResult(new MirrorWebSocketFrameChannel(execClientWs))));

        var cmd = new MirrorExecCommand(execRunner, identityStore, trustStore)
        {
            Relay = "http://127.0.0.1:8080",
            Target = "inmem-agent",
            Shell = true,
            Cwd = _tempRoot,
            Env = ["MIRROR_TEST_VAR=hello_mirror_42"],
        };

        var exitCode = await cmd.ExecuteAsync(ctx);
        await bridgeCts.CancelAsync();
        try
        {
            await bridgeTask.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // Bridge cancelled cleanly.
        }

        Assert.Equal(42, exitCode);
        using var doc = JsonDocument.Parse(ctx.OutputWriter.StdoutText);
        Assert.True(doc.RootElement.GetProperty("transportOk").GetBoolean());
        Assert.Equal(42, doc.RootElement.GetProperty("remoteExitCode").GetInt32());
        Assert.Contains("VAL=hello_mirror_42", doc.RootElement.GetProperty("stdout").GetString(), StringComparison.Ordinal);
    }
}
