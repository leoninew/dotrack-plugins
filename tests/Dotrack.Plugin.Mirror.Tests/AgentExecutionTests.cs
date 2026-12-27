using System.Diagnostics;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Dotrack.Abstractions.Commands;
using Dotrack.Plugin.Mirror.Agent;
using Dotrack.Plugin.Mirror.ControlPlane;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Security;
using Dotrack.Plugin.Mirror.Tests.TestHelpers;
using Xunit;

namespace Dotrack.Plugin.Mirror.Tests;

public sealed class AgentExecutionTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "dotrack-mirror-agent-tests", Guid.NewGuid().ToString("N"));

    public AgentExecutionTests()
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

    [Fact]
    public async Task RemoteProcessExecutor_RejectsUnauthenticatedAndRevokedDeviceRequests()
    {
        var (agentWs, relayWs) = InMemoryWebSocket.CreatePair();
        await using var agentChannel = new MirrorWebSocketFrameChannel(agentWs);
        await using var relayChannel = new MirrorWebSocketFrameChannel(relayWs);
        await using var sender = new PrioritizedFrameSender(agentChannel);
        using var diag = new StringWriter();

        var auth = TestDeviceAuthHelper.CreateAuthorizedDevice(_tempRoot, "node-auth-strict");

        await using var executor = new RemoteProcessExecutor(
            new AgentExecutionOptions
            {
                AgentId = "node-auth-strict",
                Generation = 1,
                DefaultWorkDir = _tempRoot,
                DeviceAuthService = auth.DeviceAuth,
            },
            sender,
            diag);

        // 1. Missing device auth token -> STREAM_RESET(device_not_trusted)
        executor.HandleExecOpen(1, new ExecOpenPayload
        {
            AgentId = "node-auth-strict",
            RequestId = "req_no_token",
            Argv = ["echo", "nope"],
            Shell = true,
        });
        var noTokenReset = await ReceiveWithTimeoutAsync(relayChannel);
        Assert.Equal(MirrorFrameType.StreamReset, noTokenReset.Type);
        Assert.Equal(MirrorErrorCodes.DeviceNotTrusted, noTokenReset.DecodeJsonPayload<StreamResetPayload>().Code);

        // 2. Revoked device token -> STREAM_RESET(device_revoked)
        auth.TrustStore.RevokeDevice(_tempRoot, auth.GrantId);
        executor.HandleExecOpen(2, new ExecOpenPayload
        {
            AgentId = "node-auth-strict",
            RequestId = "req_revoked",
            ClientDeviceId = auth.ClientDeviceId,
            DeviceAuthToken = auth.DeviceToken,
            Argv = ["echo", "nope"],
            Shell = true,
        });
        var revokedReset = await ReceiveWithTimeoutAsync(relayChannel);
        Assert.Equal(MirrorFrameType.StreamReset, revokedReset.Type);
        Assert.Equal(MirrorErrorCodes.DeviceRevoked, revokedReset.DecodeJsonPayload<StreamResetPayload>().Code);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RemoteProcessExecutor_VerifiesEd25519DeviceTokenAndWritesLeakFreeAuditLog()
    {
        const string wrongDeviceToken = "mdt_wrong_secret_device_token_111111";
        const string secretEnvValue = "env_secret_value_do_not_log_777";

        var auth = TestDeviceAuthHelper.CreateAuthorizedDevice(_tempRoot, "node-a1");

        var (agentWs, relayWs) = InMemoryWebSocket.CreatePair();
        await using var agentChannel = new MirrorWebSocketFrameChannel(agentWs);
        await using var relayChannel = new MirrorWebSocketFrameChannel(relayWs);
        await using var sender = new PrioritizedFrameSender(agentChannel);

        var auditPath = AuditLogWriter.GetDefaultPath(_tempRoot);
        using var auditWriter = new AuditLogWriter(auditPath);
        using var diag = new StringWriter();

        await using var executor = new RemoteProcessExecutor(
            new AgentExecutionOptions
            {
                AgentId = "node-a1",
                Generation = 3,
                DefaultWorkDir = _tempRoot,
                DeviceAuthService = auth.DeviceAuth,
                AuditWriter = auditWriter,
            },
            sender,
            diag);

        // 1. Invalid deviceAuthToken is rejected with STREAM_RESET(device_token_expired)
        executor.HandleExecOpen(1, new ExecOpenPayload
        {
            AgentId = "node-a1",
            RequestId = "req_bad_auth",
            ClientDeviceId = auth.ClientDeviceId,
            DeviceAuthToken = wrongDeviceToken,
            Argv = ["echo", "nope"],
            Shell = true,
            Env = new Dictionary<string, string> { ["MY_SECRET_KEY"] = secretEnvValue },
        });

        var resetFrame = await ReceiveWithTimeoutAsync(relayChannel);
        Assert.Equal(MirrorFrameType.StreamReset, resetFrame.Type);
        Assert.Equal(1u, resetFrame.StreamId);
        var reset = resetFrame.DecodeJsonPayload<StreamResetPayload>();
        Assert.Equal(MirrorErrorCodes.DeviceTokenExpired, reset.Code);

        // 2. Valid Ed25519 deviceAuthToken executes command and completes cleanly
        executor.HandleExecOpen(2, new ExecOpenPayload
        {
            AgentId = "node-a1",
            RequestId = "req_good_auth",
            ClientDeviceId = auth.ClientDeviceId,
            DeviceAuthToken = auth.DeviceToken,
            Argv = ["echo mirror-auth-ok"],
            Shell = true,
            Env = new Dictionary<string, string> { ["MY_SECRET_KEY"] = secretEnvValue },
        });

        var frames = await ReadUntilExitAsync(relayChannel, streamId: 2);
        Assert.Contains(frames, static f => f.Type == MirrorFrameType.ExecStarted);
        var stdoutText = CombineStreamText(frames, MirrorFrameType.StdoutData);
        Assert.Contains("mirror-auth-ok", stdoutText, StringComparison.Ordinal);
        var exitFrame = frames.Last();
        Assert.Equal(MirrorFrameType.ExecExit, exitFrame.Type);
        Assert.Equal(0, exitFrame.DecodeJsonPayload<ExecExitPayload>().ExitCode);

        // Wait briefly for async audit flush
        await WaitForFileLinesAsync(auditPath, expectedCount: 2);

        var auditContent = await File.ReadAllTextAsync(auditPath, Encoding.UTF8);
        Assert.DoesNotContain(auth.DeviceToken, auditContent, StringComparison.Ordinal);
        Assert.DoesNotContain(wrongDeviceToken, auditContent, StringComparison.Ordinal);
        Assert.DoesNotContain(secretEnvValue, auditContent, StringComparison.Ordinal);

        var lines = auditContent.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);

        var docs = lines.Select(static line => JsonDocument.Parse(line)).ToArray();
        try
        {
            var byRequestId = docs.ToDictionary(
                static d => d.RootElement.GetProperty("requestId").GetString() ?? string.Empty,
                static d => d.RootElement,
                StringComparer.Ordinal);

            Assert.True(byRequestId.TryGetValue("req_bad_auth", out var firstAudit));
            Assert.Equal(MirrorErrorCodes.DeviceTokenExpired, firstAudit.GetProperty("outcome").GetString());

            Assert.True(byRequestId.TryGetValue("req_good_auth", out var secondAudit));
            Assert.Equal("completed", secondAudit.GetProperty("outcome").GetString());
            Assert.Equal("device", secondAudit.GetProperty("authMethod").GetString());
            Assert.Equal(auth.ClientDeviceId, secondAudit.GetProperty("clientDeviceId").GetString());
            Assert.Equal(auth.GrantId, secondAudit.GetProperty("grantId").GetString());
            Assert.Equal(0, secondAudit.GetProperty("exitCode").GetInt32());
            var envKeys = secondAudit.GetProperty("envKeys").EnumerateArray().Select(static e => e.GetString()).ToArray();
            Assert.Contains("MY_SECRET_KEY", envKeys);
        }
        finally
        {
            foreach (var doc in docs)
            {
                doc.Dispose();
            }
        }
    }

    [Fact]
    public async Task PrioritizedFrameSender_ControlFramesStrictlyPreemptQueuedDataFrames()
    {
        var gateWs = new GatedWebSocket();
        await using var channel = new MirrorWebSocketFrameChannel(gateWs);
        await using var sender = new PrioritizedFrameSender(channel, dataQueueCapacity: 64);

        // Enqueue first data frame and wait until writer blocks inside SendAsync
        await sender.EnqueueDataAsync(MirrorFrame.CreateBinary(MirrorFrameType.StdoutData, 1, "first"u8.ToArray()));
        await gateWs.WaitForFirstSendEnteredAsync();

        // While writer is blocked, enqueue 5 data frames THEN 2 control frames
        for (var i = 0; i < 5; i++)
        {
            await sender.EnqueueDataAsync(MirrorFrame.CreateBinary(MirrorFrameType.StdoutData, 1, Encoding.UTF8.GetBytes($"data-{i}")));
        }

        await sender.EnqueueControlAsync(MirrorFrame.Create(MirrorFrameType.Pong, 0, MirrorFrameFlags.Fin, "probe:1"u8.ToArray()));
        await sender.EnqueueControlAsync(MirrorFrame.CreateJson(MirrorFrameType.StreamWindow, 1, MirrorFrameFlags.None, new StreamWindowPayload { DeltaBytes = 262144 }));

        // Release gate and wait for all 8 frames to flush
        gateWs.ReleaseAll();
        await sender.CompleteAndDrainAsync();

        var types = gateWs.SentFrames.Select(static f => f.Type).ToArray();
        Assert.Equal(8, types.Length);
        Assert.Equal(MirrorFrameType.StdoutData, types[0]); // Already in flight before control arrived
        Assert.Equal(MirrorFrameType.Pong, types[1]);       // Control preempted remaining 5 data frames
        Assert.Equal(MirrorFrameType.StreamWindow, types[2]);
        Assert.All(types.Skip(3), static t => Assert.Equal(MirrorFrameType.StdoutData, t));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RemoteProcessExecutor_LargeOutputOver2MiB_HonorsSlidingWindowBackpressureAndDrainsBeforeExit()
    {
        const int targetBytes = 2 * 1024 * 1024 + 131072; // 2.125 MiB (> 2 MiB)
        var dataFile = Path.Combine(_tempRoot, "large-payload.bin");
        var expectedPayload = new byte[targetBytes];
        for (var i = 0; i < expectedPayload.Length; i++)
        {
            expectedPayload[i] = (byte)('A' + (i % 26));
        }

        await File.WriteAllBytesAsync(dataFile, expectedPayload);

        var (agentWs, relayWs) = InMemoryWebSocket.CreatePair();
        await using var agentChannel = new MirrorWebSocketFrameChannel(agentWs);
        await using var relayChannel = new MirrorWebSocketFrameChannel(relayWs);
        await using var sender = new PrioritizedFrameSender(agentChannel, dataQueueCapacity: 16);
        using var diag = new StringWriter();

        var auth = TestDeviceAuthHelper.CreateAuthorizedDevice(_tempRoot, "node-big");

        await using var executor = new RemoteProcessExecutor(
            new AgentExecutionOptions
            {
                AgentId = "node-big",
                Generation = 1,
                DefaultWorkDir = _tempRoot,
                DeviceAuthService = auth.DeviceAuth,
                StreamWindowBytes = MirrorProtocolConstants.StreamWindowBytes,
                WindowReplenishThresholdBytes = MirrorProtocolConstants.WindowReplenishThresholdBytes,
                MaxChunkBytes = MirrorProtocolConstants.MaxChunkBytes,
            },
            sender,
            diag);

        var (argv, shell) = BuildEmitFileCommand(dataFile);
        executor.HandleExecOpen(7, new ExecOpenPayload
        {
            AgentId = "node-big",
            RequestId = "req_big_2mb",
            ClientDeviceId = auth.ClientDeviceId,
            DeviceAuthToken = auth.DeviceToken,
            Argv = argv,
            Shell = shell,
        });

        using var receivedStdout = new MemoryStream(targetBytes);
        var receiveWindow = new StreamReceiveWindow(MirrorProtocolConstants.WindowReplenishThresholdBytes);
        var windowFramesSent = 0;
        var pausedAtInitialWindow = false;
        ExecExitPayload? exitPayload = null;

        while (true)
        {
            var frame = await ReceiveWithTimeoutAsync(relayChannel, timeoutSeconds: 15);
            Assert.Equal(7u, frame.StreamId);

            if (frame.Type == MirrorFrameType.StdoutData)
            {
                Assert.True(frame.Payload.Length <= MirrorProtocolConstants.MaxChunkBytes);
                if (!frame.Payload.IsEmpty)
                {
                    receivedStdout.Write(frame.Payload.Span);
                }

                // Verify backpressure actually pauses output at initial 512 KiB before we replenish the first time
                if (!pausedAtInitialWindow && receivedStdout.Length == MirrorProtocolConstants.StreamWindowBytes)
                {
                    pausedAtInitialWindow = true;
                    using var probeTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
                    await Assert.ThrowsAnyAsync<OperationCanceledException>(
                        () => relayChannel.ReceiveFrameAsync(probeTimeout.Token));

                    // Replenish full 512 KiB window and continue normal 256 KiB replenishment thereafter
                    executor.HandleStreamWindow(7, MirrorProtocolConstants.StreamWindowBytes);
                    windowFramesSent++;
                    _ = receiveWindow.RecordConsumed(MirrorProtocolConstants.StreamWindowBytes);
                }
                else if (pausedAtInitialWindow && !frame.Payload.IsEmpty)
                {
                    var delta = receiveWindow.RecordConsumed(frame.Payload.Length);
                    if (delta > 0)
                    {
                        executor.HandleStreamWindow(7, delta);
                        windowFramesSent++;
                    }
                }
            }
            else if (frame.Type == MirrorFrameType.ExecExit)
            {
                exitPayload = frame.DecodeJsonPayload<ExecExitPayload>();
                break;
            }
        }

        Assert.True(pausedAtInitialWindow, "Expected output producer to pause when 512 KiB initial window was exhausted.");
        // Exact mathematical lower bound for 2.125 MiB payload with 512 KiB initial window, 256 KiB replenish threshold,
        // and 64 KiB max chunk: 1 + floor((2.125 MiB - 512 KiB) / (256 KiB + 64 KiB)) = 6 (macOS pipe reads may span 256 KiB).
        Assert.True(windowFramesSent >= 6, $"Expected multiple STREAM_WINDOW replenishments (>= 6), got {windowFramesSent}.");
        Assert.NotNull(exitPayload);
        Assert.Equal(0, exitPayload.ExitCode);
        Assert.Equal(expectedPayload.Length, receivedStdout.Length);
        Assert.Equal(expectedPayload, receivedStdout.ToArray());
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RemoteProcessExecutor_SignalKillsEntireProcessTreeWithNoOrphanGrandchild()
    {
        var (agentWs, relayWs) = InMemoryWebSocket.CreatePair();
        await using var agentChannel = new MirrorWebSocketFrameChannel(agentWs);
        await using var relayChannel = new MirrorWebSocketFrameChannel(relayWs);
        await using var sender = new PrioritizedFrameSender(agentChannel);
        using var diag = new StringWriter();

        var auth = TestDeviceAuthHelper.CreateAuthorizedDevice(_tempRoot, "node-tree");

        await using var executor = new RemoteProcessExecutor(
            new AgentExecutionOptions
            {
                AgentId = "node-tree",
                Generation = 1,
                DefaultWorkDir = _tempRoot,
                DeviceAuthService = auth.DeviceAuth,
                SignalGracePeriod = TimeSpan.FromMilliseconds(200),
            },
            sender,
            diag);

        var (argv, shell) = BuildSpawnGrandchildCommand();
        executor.HandleExecOpen(11, new ExecOpenPayload
        {
            AgentId = "node-tree",
            RequestId = "req_tree_kill",
            ClientDeviceId = auth.ClientDeviceId,
            DeviceAuthToken = auth.DeviceToken,
            Argv = argv,
            Shell = shell,
        });

        // Read until the parent process emits "GRANDCHILD_PID=<pid>"
        int? grandchildPid = null;
        var stdoutAccum = new StringBuilder();
        while (grandchildPid is null)
        {
            var frame = await ReceiveWithTimeoutAsync(relayChannel, timeoutSeconds: 30);
            if (frame.Type == MirrorFrameType.StdoutData && !frame.Payload.IsEmpty)
            {
                stdoutAccum.Append(Encoding.UTF8.GetString(frame.Payload.Span));
                var text = stdoutAccum.ToString();
                var markerIdx = text.IndexOf("GRANDCHILD_PID=", StringComparison.Ordinal);
                if (markerIdx >= 0)
                {
                    var lineEnd = text.IndexOf('\n', markerIdx);
                    if (lineEnd > markerIdx)
                    {
                        var pidText = text[(markerIdx + "GRANDCHILD_PID=".Length)..lineEnd].Trim();
                        grandchildPid = int.Parse(pidText, CultureInfo.InvariantCulture);
                    }
                }
            }
        }

        Assert.True(IsProcessRunning(grandchildPid.Value), $"Expected grandchild PID {grandchildPid.Value} to be running before signal.");

        // Send SIGINT -> agent must terminate entire process tree (including grandchild) and emit EXEC_EXIT
        executor.HandleExecSignal(11, new ExecSignalPayload { Signal = MirrorProtocolConstants.SignalInt });

        var remaining = await ReadUntilExitAsync(relayChannel, streamId: 11);
        var exit = remaining.Last().DecodeJsonPayload<ExecExitPayload>();
        Assert.True(exit.Cancelled);

        // Poll briefly for OS process table cleanup and assert grandchild is gone
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (IsProcessRunning(grandchildPid.Value) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.False(IsProcessRunning(grandchildPid.Value), $"Grandchild PID {grandchildPid.Value} survived process tree termination!");
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RemoteProcessExecutor_CommandNotFoundReturns127_AndTimeoutReturns124_AndMaxConcurrentRejects()
    {
        var (agentWs, relayWs) = InMemoryWebSocket.CreatePair();
        await using var agentChannel = new MirrorWebSocketFrameChannel(agentWs);
        await using var relayChannel = new MirrorWebSocketFrameChannel(relayWs);
        await using var sender = new PrioritizedFrameSender(agentChannel);
        using var diag = new StringWriter();

        var auth = TestDeviceAuthHelper.CreateAuthorizedDevice(_tempRoot, "node-edge");

        await using var executor = new RemoteProcessExecutor(
            new AgentExecutionOptions
            {
                AgentId = "node-edge",
                Generation = 1,
                DefaultWorkDir = _tempRoot,
                DeviceAuthService = auth.DeviceAuth,
                MaxConcurrentStreams = 1,
            },
            sender,
            diag);

        // 1. Executable not found -> STDERR_DATA + EXEC_EXIT(127)
        executor.HandleExecOpen(1, new ExecOpenPayload
        {
            AgentId = "node-edge",
            RequestId = "req_missing_exe",
            ClientDeviceId = auth.ClientDeviceId,
            DeviceAuthToken = auth.DeviceToken,
            Argv = ["definitely_nonexistent_mirror_binary_xyz_98765"],
            Shell = false,
        });

        var missingFrames = await ReadUntilExitAsync(relayChannel, streamId: 1);
        Assert.Contains("command not found", CombineStreamText(missingFrames, MirrorFrameType.StderrData), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(MirrorProtocolConstants.ExitCodeCommandNotFound, missingFrames.Last().DecodeJsonPayload<ExecExitPayload>().ExitCode);

        // 2. Timeout -> timedOut=true, exitCode=124; concurrent second stream -> max_streams_reached
        var (sleepArgv, sleepShell) = BuildSleepCommand(15);
        executor.HandleExecOpen(2, new ExecOpenPayload
        {
            AgentId = "node-edge",
            RequestId = "req_timeout",
            ClientDeviceId = auth.ClientDeviceId,
            DeviceAuthToken = auth.DeviceToken,
            Argv = sleepArgv,
            Shell = sleepShell,
            TimeoutSec = 3,
        });

        // Wait until stream 2 starts, then submit stream 3 which must hit MaxConcurrentStreams=1
        var started = await ReceiveWithTimeoutAsync(relayChannel, timeoutSeconds: 15);
        Assert.Equal(MirrorFrameType.ExecStarted, started.Type);
        Assert.Equal(2u, started.StreamId);

        executor.HandleExecOpen(3, new ExecOpenPayload
        {
            AgentId = "node-edge",
            RequestId = "req_over_limit",
            ClientDeviceId = auth.ClientDeviceId,
            DeviceAuthToken = auth.DeviceToken,
            Argv = ["echo", "blocked"],
            Shell = true,
        });

        var sawMaxStreamsReset = false;
        ExecExitPayload? timeoutExit = null;
        while (!sawMaxStreamsReset || timeoutExit is null)
        {
            var frame = await ReceiveWithTimeoutAsync(relayChannel, timeoutSeconds: 15);
            if (frame.StreamId == 3 && frame.Type == MirrorFrameType.StreamReset)
            {
                Assert.Equal(MirrorErrorCodes.MaxStreamsReached, frame.DecodeJsonPayload<StreamResetPayload>().Code);
                sawMaxStreamsReset = true;
            }
            else if (frame.StreamId == 2 && frame.Type == MirrorFrameType.ExecExit)
            {
                timeoutExit = frame.DecodeJsonPayload<ExecExitPayload>();
            }
        }

        Assert.True(sawMaxStreamsReset);
        Assert.NotNull(timeoutExit);
        Assert.True(timeoutExit.TimedOut);
        Assert.Equal(124, timeoutExit.ExitCode);
    }

    [Fact]
    public async Task MirrorAgentRunner_AuthErrorFailsFast_AndDisconnectReconnectsWithBackoffAndPingEcho()
    {
        // Verify deterministic exponential backoff + jitter bounds
        var d0Min = MirrorAgentRunner.ComputeReconnectDelay(0, 500, 30000, 0.0);
        var d0Max = MirrorAgentRunner.ComputeReconnectDelay(0, 500, 30000, 1.0);
        var d2Mid = MirrorAgentRunner.ComputeReconnectDelay(2, 500, 30000, 0.5);
        var d10Cap = MirrorAgentRunner.ComputeReconnectDelay(10, 500, 30000, 1.0);
        Assert.Equal(TimeSpan.FromMilliseconds(500), d0Min);
        Assert.Equal(TimeSpan.FromMilliseconds(625), d0Max);
        Assert.Equal(TimeSpan.FromMilliseconds(2000), d2Mid);
        Assert.Equal(TimeSpan.FromMilliseconds(30000), d10Cap);

        var agentKeys = Ed25519DeviceCrypto.GenerateKeyPair();
        const string agentDeviceId = "dev-agenttest0001";

        // 1. AUTH_ERROR returns 255 immediately without reconnecting
        var authAttempts = 0;
        var authRejectConnector = new FakeWebSocketConnector((_, _) =>
        {
            authAttempts++;
            var (clientWs, serverWs) = InMemoryWebSocket.CreatePair();
            _ = Task.Run(async () =>
            {
                await using var srv = new MirrorWebSocketFrameChannel(serverWs);
                var hello = await srv.ReceiveFrameAsync();
                Assert.Equal(MirrorFrameType.AuthHello, hello!.Value.Type);
                await srv.SendFrameAsync(MirrorFrame.CreateJson(
                    MirrorFrameType.AuthError,
                    0,
                    MirrorFrameFlags.Fin,
                    new AuthErrorPayload { Code = MirrorErrorCodes.AuthFailed, Message = "Unknown agent public key" }));
            });
            return Task.FromResult(new MirrorWebSocketFrameChannel(clientWs));
        });

        using var authStderr = new StringWriter();
        var authRunner = new MirrorAgentRunner(authRejectConnector, (_, _) => Task.CompletedTask, () => 0.5);
        var authExit = await authRunner.RunAsync(
            new AgentRunnerOptions
            {
                RelayBaseUri = new Uri("https://relay.example.com"),
                AgentId = "node-auth",
                AgentDeviceId = agentDeviceId,
                AgentPublicKey = agentKeys.PublicKeyBase64Url,
                AgentFingerprint = agentKeys.Fingerprint,
                AgentPrivateKeySeed = agentKeys.SeedBase64Url,
                WorkDir = _tempRoot,
                DataDirectory = _tempRoot,
            },
            authStderr);

        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, authExit);
        Assert.Equal(1, authAttempts);
        Assert.Contains("[mirror:auth_failed]", authStderr.ToString(), StringComparison.Ordinal);

        // 2. Transient disconnect triggers reconnect; 3-step Ed25519 handshake succeeds; PING echoed verbatim as PONG
        var connectCount = 0;
        var recordedDelays = new List<TimeSpan>();
        using var stopCts = new CancellationTokenSource();

        var reconnectConnector = new FakeWebSocketConnector((_, _) =>
        {
            var currentAttempt = Interlocked.Increment(ref connectCount);
            var (clientWs, serverWs) = InMemoryWebSocket.CreatePair();

            _ = Task.Run(async () =>
            {
                await using var srv = new MirrorWebSocketFrameChannel(serverWs);
                var helloFrame = await srv.ReceiveFrameAsync();
                Assert.Equal(MirrorFrameType.AuthHello, helloFrame!.Value.Type);
                var hello = helloFrame.Value.DecodeJsonPayload<AuthHelloPayload>();
                Assert.Equal(agentDeviceId, hello.DeviceId);
                Assert.Equal(agentKeys.PublicKeyBase64Url, hello.PublicKey);

                var challengeId = $"tchl_{currentAttempt:d24}";
                const string nonce = "reconnect_test_nonce_0123456789abcdef01234";
                await srv.SendFrameAsync(MirrorFrame.CreateJson(
                    MirrorFrameType.AuthChallenge,
                    0,
                    MirrorFrameFlags.Fin,
                    new AuthChallengePayload { ChallengeId = challengeId, Nonce = nonce, ExpiresAt = "2026-12-17T09:20:00Z" }));

                var respFrame = await srv.ReceiveFrameAsync();
                Assert.NotNull(respFrame);
                Assert.Equal(MirrorFrameType.AuthResponse, respFrame.Value.Type);
                var authResp = respFrame.Value.DecodeJsonPayload<AuthResponsePayload>();
                Assert.Equal(challengeId, authResp.ChallengeId);
                var canonical = Ed25519DeviceCrypto.BuildTunnelAuthMessage(hello.AgentId, hello.DeviceId, hello.PublicKey, challengeId, nonce);
                Assert.True(Ed25519DeviceCrypto.VerifyBase64Url(hello.PublicKey, canonical, authResp.Signature));

                await srv.SendFrameAsync(MirrorFrame.CreateJson(
                    MirrorFrameType.AuthOk,
                    0,
                    MirrorFrameFlags.Fin,
                    new AuthOkPayload
                    {
                        AgentId = "node-reconn",
                        DeviceId = agentDeviceId,
                        Fingerprint = agentKeys.Fingerprint,
                        Generation = currentAttempt,
                    }));

                if (currentAttempt == 1)
                {
                    // Simulate relay restart / disconnect on first session
                    await srv.CloseGracefullyAsync(WebSocketCloseStatus.EndpointUnavailable, "relay restart");
                    return;
                }

                // Second session: verify empty heartbeat PING and opaque probe PING echo verbatim
                await srv.SendFrameAsync(MirrorFrame.Create(MirrorFrameType.Ping, 0, MirrorFrameFlags.Fin));
                var emptyPong = await srv.ReceiveFrameAsync();
                Assert.NotNull(emptyPong);
                Assert.Equal(MirrorFrameType.Pong, emptyPong.Value.Type);
                Assert.True(emptyPong.Value.Payload.IsEmpty);

                var probeBytes = "probe:42"u8.ToArray();
                await srv.SendFrameAsync(MirrorFrame.Create(MirrorFrameType.Ping, 0, MirrorFrameFlags.Fin, probeBytes));
                var probePong = await srv.ReceiveFrameAsync();
                Assert.NotNull(probePong);
                Assert.Equal(MirrorFrameType.Pong, probePong.Value.Type);
                Assert.Equal(probeBytes, probePong.Value.Payload.ToArray());

                await stopCts.CancelAsync();
            });

            return Task.FromResult(new MirrorWebSocketFrameChannel(clientWs));
        });

        using var reconnStderr = new StringWriter();
        var reconnRunner = new MirrorAgentRunner(
            reconnectConnector,
            (delay, _) =>
            {
                recordedDelays.Add(delay);
                return Task.CompletedTask;
            },
            () => 0.5);

        var reconnExit = await reconnRunner.RunAsync(
            new AgentRunnerOptions
            {
                RelayBaseUri = new Uri("http://127.0.0.1:8080"),
                AgentId = "node-reconn",
                AgentDeviceId = agentDeviceId,
                AgentPublicKey = agentKeys.PublicKeyBase64Url,
                AgentFingerprint = agentKeys.Fingerprint,
                AgentPrivateKeySeed = agentKeys.SeedBase64Url,
                WorkDir = _tempRoot,
                ReconnectMinMs = 500,
                ReconnectMaxMs = 4000,
                DataDirectory = _tempRoot,
            },
            reconnStderr,
            stopCts.Token);

        Assert.Equal(ExitCodes.Cancelled, reconnExit);
        Assert.Equal(2, connectCount);
        Assert.Single(recordedDelays);
        Assert.Equal(TimeSpan.FromMilliseconds(500), recordedDelays[0]);
    }

    [Fact]
    public async Task MirrorAgentRunner_TunnelHeartbeatWatchdog_DetectsSleepWakeAndHalfOpenSocketAndReconnects()
    {
        var agentKeys = Ed25519DeviceCrypto.GenerateKeyPair();
        const string agentDeviceId = "dev-agentwatchdog01";

        var currentUtc = new DateTimeOffset(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);
        long currentUtcTicks = currentUtc.UtcTicks;
        DateTimeOffset ReadUtc() => new(Volatile.Read(ref currentUtcTicks), TimeSpan.Zero);
        void AdvanceUtc(TimeSpan delta) => Interlocked.Add(ref currentUtcTicks, delta.Ticks);

        var connectCount = 0;
        var activeProbePayloads = new List<string>();
        var events = new List<MirrorLifecycleEvent>();
        var gen1Connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gen1ProbeAnswered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gen2Connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stopCts = new CancellationTokenSource();

        var connector = new FakeWebSocketConnector((_, _) =>
        {
            var attempt = Interlocked.Increment(ref connectCount);
            var (clientWs, serverWs) = InMemoryWebSocket.CreatePair();

            _ = Task.Run(async () =>
            {
                await using var srv = new MirrorWebSocketFrameChannel(serverWs);
                var helloFrame = await srv.ReceiveFrameAsync();
                Assert.NotNull(helloFrame);
                Assert.Equal(MirrorFrameType.AuthHello, helloFrame.Value.Type);

                await srv.SendFrameAsync(MirrorFrame.CreateJson(
                    MirrorFrameType.AuthChallenge,
                    0,
                    MirrorFrameFlags.Fin,
                    new AuthChallengePayload
                    {
                        ChallengeId = $"tchl_wd_{attempt:d18}",
                        Nonce = "watchdog_test_nonce_0123456789abcdef01234",
                        ExpiresAt = "2026-12-23T01:00:00Z",
                    }));

                var authResp = await srv.ReceiveFrameAsync();
                Assert.NotNull(authResp);
                Assert.Equal(MirrorFrameType.AuthResponse, authResp.Value.Type);

                await srv.SendFrameAsync(MirrorFrame.CreateJson(
                    MirrorFrameType.AuthOk,
                    0,
                    MirrorFrameFlags.Fin,
                    new AuthOkPayload
                    {
                        AgentId = "node-watchdog",
                        DeviceId = agentDeviceId,
                        Fingerprint = agentKeys.Fingerprint,
                        Generation = attempt,
                        HeartbeatIntervalSec = 20,
                        HeartbeatTimeoutSec = 10,
                    }));

                if (attempt == 1)
                {
                    // Probe 1 (healthy tunnel after wall-clock forward jump): relay answers PONG -> must stay on gen=1
                    var firstPing = await ReceiveWithTimeoutAsync(srv, 10);
                    Assert.Equal(MirrorFrameType.Ping, firstPing.Type);
                    var firstPayload = Encoding.ASCII.GetString(firstPing.Payload.Span);
                    lock (activeProbePayloads)
                    {
                        activeProbePayloads.Add(firstPayload);
                    }

                    Assert.StartsWith("agent-hb:", firstPayload, StringComparison.Ordinal);
                    await srv.SendFrameAsync(MirrorFrame.Create(MirrorFrameType.Pong, 0, MirrorFrameFlags.Fin, firstPing.Payload.ToArray()));

                    // Synchronize over the single FIFO WebSocket so the client is guaranteed to have processed PONG
                    // and refreshed TunnelLivenessState before Phase 2 advances the fake wall clock.
                    var syncPayload = Encoding.ASCII.GetBytes("sync-after-probe-1");
                    await srv.SendFrameAsync(MirrorFrame.Create(MirrorFrameType.Ping, 0, MirrorFrameFlags.Fin, syncPayload));
                    var syncPong = await ReceiveWithTimeoutAsync(srv, 10);
                    Assert.Equal(MirrorFrameType.Pong, syncPong.Type);
                    Assert.Equal("sync-after-probe-1", Encoding.ASCII.GetString(syncPong.Payload.Span));
                    gen1ProbeAnswered.TrySetResult();

                    // Probe 2 (half-open zombie tunnel after laptop sleep): receive PING and deliberately do NOT reply or close!
                    var secondPing = await ReceiveWithTimeoutAsync(srv, 10);
                    Assert.Equal(MirrorFrameType.Ping, secondPing.Type);
                    lock (activeProbePayloads)
                    {
                        activeProbePayloads.Add(Encoding.ASCII.GetString(secondPing.Payload.Span));
                    }

                    // Hold server socket open silently until client watchdog times out and test shuts down
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, stopCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        // Expected when test completes.
                    }

                    return;
                }

                // Attempt 2: keep server socket open until test observes client-side tunnel_connected and cancels stopCts
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, stopCts.Token);
                }
                catch (OperationCanceledException)
                {
                    // Expected when test cancels after gen=2 connected.
                }
            });

            return Task.FromResult(new MirrorWebSocketFrameChannel(clientWs));
        });

        var runtimeStore = new AgentRuntimeStateStore(isPidAlive: static _ => true);
        using var stderr = new StringWriter();
        var runner = new MirrorAgentRunner(
            connector,
            delayAsync: static (_, _) => Task.CompletedTask,
            nextJitterSample: static () => 0.5,
            runtimeStateStore: runtimeStore,
            utcNowProvider: ReadUtc);

        var runTask = runner.RunAsync(
            new AgentRunnerOptions
            {
                RelayBaseUri = new Uri("https://relay.example.com"),
                AgentId = "node-watchdog",
                AgentDeviceId = agentDeviceId,
                AgentPublicKey = agentKeys.PublicKeyBase64Url,
                AgentFingerprint = agentKeys.Fingerprint,
                AgentPrivateKeySeed = agentKeys.SeedBase64Url,
                WorkDir = _tempRoot,
                DataDirectory = _tempRoot,
                ControlPollInterval = TimeSpan.FromMilliseconds(20),
                TunnelIdlePingInterval = TimeSpan.FromSeconds(30),
                TunnelPingTimeout = TimeSpan.FromMilliseconds(500),
                EventSink = new RecordingEventSink(e =>
                {
                    lock (events)
                    {
                        events.Add(e);
                    }

                    if (e.Event == "tunnel_connected")
                    {
                        if (e.Generation == 1)
                        {
                            gen1Connected.TrySetResult();
                        }
                        else if (e.Generation == 2)
                        {
                            gen2Connected.TrySetResult();
                        }
                    }
                }),
            },
            stderr,
            stopCts.Token);

        await gen1Connected.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Phase 1: simulate wall-clock jump (+10h) while relay is healthy -> PONG keeps gen=1 alive
        AdvanceUtc(TimeSpan.FromHours(10));
        await gen1ProbeAnswered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(TimeSpan.FromMilliseconds(120));
        Assert.Equal(1, Volatile.Read(ref connectCount));

        // Phase 2: simulate another sleep (+10h) with half-open silent socket -> watchdog times out and reconnects to gen=2
        AdvanceUtc(TimeSpan.FromHours(10));
        await gen2Connected.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await stopCts.CancelAsync();

        var exitCode = await runTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(ExitCodes.Cancelled, exitCode);
        Assert.Equal(2, Volatile.Read(ref connectCount));
        Assert.Equal(["agent-hb:1", "agent-hb:2"], activeProbePayloads);
        Assert.Contains("Tunnel heartbeat timeout", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains(events, static e => e.Event == "tunnel_disconnected" && e.Reason == "heartbeat_timeout" && e.Generation == 1);
        Assert.Contains(events, static e => e.Event == "tunnel_connected" && e.Generation == 2);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RemoteProcessExecutor_PipelinedStdinImmediatelyAfterExecOpen_NeverDropsFinFrame()
    {
        var (agentWs, relayWs) = InMemoryWebSocket.CreatePair();
        await using var agentChannel = new MirrorWebSocketFrameChannel(agentWs);
        await using var relayChannel = new MirrorWebSocketFrameChannel(relayWs);
        await using var sender = new PrioritizedFrameSender(agentChannel);
        using var diag = new StringWriter();

        var auth = TestDeviceAuthHelper.CreateAuthorizedDevice(_tempRoot, "node-pipe-race");

        await using var executor = new RemoteProcessExecutor(
            new AgentExecutionOptions
            {
                AgentId = "node-pipe-race",
                Generation = 1,
                DefaultWorkDir = _tempRoot,
                DeviceAuthService = auth.DeviceAuth,
            },
            sender,
            diag);

        var (argv, shell) = OperatingSystem.IsWindows()
            ? (new[] { "findstr", "/N", "." }, false)
            : (new[] { "/bin/cat" }, false);

        for (uint streamId = 1; streamId <= 10; streamId++)
        {
            var payloadText = $"race-line-{streamId}\n";
            var payloadBytes = Encoding.UTF8.GetBytes(payloadText);

            // Pipeline EXEC_OPEN + STDIN_DATA(FIN) synchronously with zero delay on the tunnel read loop.
            executor.HandleExecOpen(streamId, new ExecOpenPayload
            {
                AgentId = "node-pipe-race",
                RequestId = $"req_pipe_{streamId}",
                ClientDeviceId = auth.ClientDeviceId,
                DeviceAuthToken = auth.DeviceToken,
                Argv = argv,
                Shell = shell,
                HasStdin = true,
            });
            executor.HandleStdinData(streamId, payloadBytes, fin: true);

            var frames = await ReadUntilExitAsync(relayChannel, streamId);
            var exitFrame = Assert.Single(frames, static f => f.Type == MirrorFrameType.ExecExit);
            var exit = exitFrame.DecodeJsonPayload<ExecExitPayload>();
            Assert.Equal(0, exit.ExitCode);

            var stdout = CombineStreamText(frames, MirrorFrameType.StdoutData);
            Assert.Contains($"race-line-{streamId}", stdout, StringComparison.Ordinal);
        }
    }

    private static async Task<MirrorFrame> ReceiveWithTimeoutAsync(MirrorWebSocketFrameChannel channel, int timeoutSeconds = 5)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        var frame = await channel.ReceiveFrameAsync(cts.Token);
        Assert.NotNull(frame);
        return frame.Value;
    }

    private static async Task<List<MirrorFrame>> ReadUntilExitAsync(MirrorWebSocketFrameChannel channel, uint streamId)
    {
        var list = new List<MirrorFrame>();
        while (true)
        {
            var frame = await ReceiveWithTimeoutAsync(channel, timeoutSeconds: 10);
            if (frame.StreamId != streamId)
            {
                continue;
            }

            list.Add(frame);
            if (frame.Type is MirrorFrameType.ExecExit or MirrorFrameType.StreamReset)
            {
                return list;
            }
        }
    }

    private static string CombineStreamText(IEnumerable<MirrorFrame> frames, MirrorFrameType type)
    {
        using var ms = new MemoryStream();
        foreach (var f in frames)
        {
            if (f.Type == type && !f.Payload.IsEmpty)
            {
                ms.Write(f.Payload.Span);
            }
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static async Task WaitForFileLinesAsync(string path, int expectedCount)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(path))
            {
                try
                {
                    await using var stream = new FileStream(
                        path,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete,
                        bufferSize: 4096,
                        useAsync: true);
                    using var reader = new StreamReader(stream, Encoding.UTF8);
                    var content = await reader.ReadToEndAsync();
                    var lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                    if (lines.Length >= expectedCount)
                    {
                        return;
                    }
                }
                catch (IOException)
                {
                    // Transient sharing contention on Windows while the audit writer flushes.
                }
            }

            await Task.Delay(25);
        }
    }

    private static (IReadOnlyList<string> Argv, bool Shell) BuildEmitFileCommand(string filePath)
    {
        if (OperatingSystem.IsWindows())
        {
            return ([$"type \"{filePath}\""], true);
        }

        return (["/bin/cat", filePath], false);
    }

    private static (IReadOnlyList<string> Argv, bool Shell) BuildSleepCommand(int seconds)
    {
        if (OperatingSystem.IsWindows())
        {
            return ([$"ping -n {seconds + 1} 127.0.0.1 >nul"], true);
        }

        return (["/bin/sleep", seconds.ToString(CultureInfo.InvariantCulture)], false);
    }

    private static (IReadOnlyList<string> Argv, bool Shell) BuildSpawnGrandchildCommand()
    {
        if (OperatingSystem.IsWindows())
        {
            // Spawn a real direct child process (UseShellExecute = false, CreateProcess) so it belongs to powershell.exe's process tree.
            const string script =
                "$psi = New-Object System.Diagnostics.ProcessStartInfo 'ping.exe', '-n 60 127.0.0.1'; " +
                "$psi.UseShellExecute = $false; " +
                "$psi.CreateNoWindow = $true; " +
                "$p = [System.Diagnostics.Process]::Start($psi); " +
                "Write-Output ('GRANDCHILD_PID=' + $p.Id); " +
                "[Console]::Out.Flush(); " +
                "Start-Sleep -Seconds 60";
            return (["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", script], false);
        }

        return (["/bin/sh", "-c", "sleep 60 & echo GRANDCHILD_PID=$!; wait"], false);
    }

    private static bool IsProcessRunning(int pid)
    {
        try
        {
            using var proc = Process.GetProcessById(pid);
            return !proc.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private sealed class GatedWebSocket : WebSocket
    {
        private readonly TaskCompletionSource<bool> _firstSendEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<MirrorFrame> _sentFrames = [];
        private int _sendCount;

        public IReadOnlyList<MirrorFrame> SentFrames => _sentFrames;

        public Task WaitForFirstSendEnteredAsync() => _firstSendEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        public void ReleaseAll() => _release.TrySetResult(true);

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() { }
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));

        public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            var frame = MirrorFrameCodec.Decode(buffer.AsSpan());
            _sentFrames.Add(frame);

            if (Interlocked.Increment(ref _sendCount) == 1)
            {
                _firstSendEntered.TrySetResult(true);
                await _release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private sealed class RecordingEventSink(Action<MirrorLifecycleEvent> onEvent) : IMirrorEventSink
    {
        public void Emit(MirrorLifecycleEvent evt) => onEvent(evt);
    }
}
