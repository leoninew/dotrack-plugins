using System.Net;
using System.Text;
using System.Text.Json;
using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Plugin.Mirror.Agent;
using Dotrack.Plugin.Mirror.Commands;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Exec;
using Dotrack.Plugin.Mirror.Policy;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Relay;
using Dotrack.Plugin.Mirror.Security;
using Dotrack.Plugin.Mirror.Tests.TestHelpers;
using Xunit;

namespace Dotrack.Plugin.Mirror.Tests;

public sealed class Stage3IntegrationTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "dotrack-mirror-stage3-int", Guid.NewGuid().ToString("N"));

    public Stage3IntegrationTests()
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
    public async Task RemoteProcessExecutor_PolicyDeniedAndRequireE2ee_SendStreamResetAndWriteAuditWithoutSecrets()
    {
        var auditPath = Path.Combine(_tempRoot, "audit.jsonl");
        using var auditWriter = new AuditLogWriter(auditPath);
        var auth = TestDeviceAuthHelper.CreateAuthorizedDevice(_tempRoot, "policy-agent");

        var (agentWs, relayWs) = InMemoryWebSocket.CreatePair();
        await using var agentChannel = new MirrorWebSocketFrameChannel(agentWs);
        await using var relayChannel = new MirrorWebSocketFrameChannel(relayWs);
        await using var sender = new PrioritizedFrameSender(agentChannel);
        using var diag = new StringWriter();

        var policy = new AgentPolicyConfig
        {
            AllowedCommands = ["dotnet"],
            RequireE2ee = true,
        };

        await using var executor = new RemoteProcessExecutor(
            new AgentExecutionOptions
            {
                AgentId = "policy-agent",
                Generation = 3,
                DefaultWorkDir = _tempRoot,
                DeviceAuthService = auth.DeviceAuth,
                PolicyEvaluator = new AgentPolicyEvaluator(policy),
                AuditWriter = auditWriter,
            },
            sender,
            diag);

        // 1. Missing E2EE rejected with e2ee_required
        executor.HandleExecOpen(1, new ExecOpenPayload
        {
            RequestId = "req_no_e2ee",
            AgentId = "policy-agent",
            ClientDeviceId = auth.ClientDeviceId,
            DeviceAuthToken = auth.DeviceToken,
            Argv = ["dotnet", "--version"],
        });

        var reset1 = await relayChannel.ReceiveFrameAsync();
        Assert.NotNull(reset1);
        Assert.Equal(MirrorFrameType.StreamReset, reset1.Value.Type);
        var payload1 = reset1.Value.DecodeJsonPayload<StreamResetPayload>();
        Assert.Equal(MirrorErrorCodes.E2eeRequired, payload1.Code);

        // 2. Valid E2EE but disallowed command rejected with policy_denied
        var clientKeys = MirrorE2eeSession.GenerateEphemeralKeyPair();
        executor.HandleExecOpen(2, new ExecOpenPayload
        {
            RequestId = "req_disallowed_cmd",
            AgentId = "policy-agent",
            ClientDeviceId = auth.ClientDeviceId,
            DeviceAuthToken = auth.DeviceToken,
            Argv = ["curl", "https://example.com"],
            E2ee = new E2eeHandshakePayload
            {
                Algorithm = MirrorProtocolConstants.E2eeAlgorithmX25519Aes256Gcm,
                EphemeralPublicKey = clientKeys.PublicKeyBase64Url,
            },
        });

        var reset2 = await relayChannel.ReceiveFrameAsync();
        Assert.NotNull(reset2);
        Assert.Equal(MirrorFrameType.StreamReset, reset2.Value.Type);
        var payload2 = reset2.Value.DecodeJsonPayload<StreamResetPayload>();
        Assert.Equal(MirrorErrorCodes.PolicyDenied, payload2.Code);

        var lines = await WaitForFileLinesAsync(auditPath, expectedLines: 2);
        Assert.Equal(2, lines.Length);
        var allText = string.Join('\n', lines);
        Assert.DoesNotContain(auth.DeviceToken, allText, StringComparison.Ordinal);

        var docs = lines.Select(static line => JsonDocument.Parse(line)).ToArray();
        try
        {
            var byRequestId = docs.ToDictionary(
                static d => d.RootElement.GetProperty("requestId").GetString() ?? string.Empty,
                static d => d.RootElement,
                StringComparer.Ordinal);

            Assert.True(byRequestId.TryGetValue("req_no_e2ee", out var doc1));
            Assert.Equal(MirrorErrorCodes.E2eeRequired, doc1.GetProperty("outcome").GetString());
            Assert.False(string.IsNullOrWhiteSpace(doc1.GetProperty("policyReason").GetString()));

            Assert.True(byRequestId.TryGetValue("req_disallowed_cmd", out var doc2));
            Assert.Equal(MirrorErrorCodes.PolicyDenied, doc2.GetProperty("outcome").GetString());
            Assert.Contains("curl", doc2.GetProperty("policyReason").GetString(), StringComparison.Ordinal);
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
    [Trait("Category", "Integration")]
    public async Task EndToEndInMemory_E2eeStreaming_EncryptsStdinAndLargeStdoutAndRejectsTampering()
    {
        const string secretSentinel = "SUPER_SECRET_E2EE_PAYLOAD_XYZ_987654321";

        // Part A: Full bidirectional E2EE (stdin -> stdout + >128 KiB output across multiple chunks & window replenishment)
        var (execClientWs, bridgeToExecWs) = InMemoryWebSocket.CreatePair();
        var (agentWs, bridgeToAgentWs) = InMemoryWebSocket.CreatePair();

        await using var agentChannel = new MirrorWebSocketFrameChannel(agentWs);
        await using var agentSender = new PrioritizedFrameSender(agentChannel);
        using var agentDiag = new StringWriter();

        var agentIdentity = Ed25519DeviceCrypto.GenerateKeyPair();
        const string agentDeviceId = "dev-e2eeagent0001";
        var auth = TestDeviceAuthHelper.CreateAuthorizedDevice(
            _tempRoot,
            "e2ee-agent",
            agentDeviceId: agentDeviceId,
            agentKeys: agentIdentity);

        await using var executor = new RemoteProcessExecutor(
            new AgentExecutionOptions
            {
                AgentId = "e2ee-agent",
                Generation = 1,
                DefaultWorkDir = _tempRoot,
                DeviceAuthService = auth.DeviceAuth,
                PolicyEvaluator = new AgentPolicyEvaluator(new AgentPolicyConfig { RequireE2ee = true }),
                AgentDeviceId = agentDeviceId,
                AgentPublicKey = agentIdentity.PublicKeyBase64Url,
                AgentPrivateKeySeed = agentIdentity.SeedBase64Url,
                StreamWindowBytes = 64 * 1024,
                WindowReplenishThresholdBytes = 32 * 1024,
            },
            agentSender,
            agentDiag);

        var observedEncryptedStdinFrames = 0;
        var observedEncryptedStdoutFrames = 0;
        var plaintextLeakedOnWire = false;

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
                            if (f.Value.IsEncrypted)
                            {
                                Interlocked.Increment(ref observedEncryptedStdinFrames);
                            }

                            if (Encoding.UTF8.GetString(f.Value.Payload.Span).Contains(secretSentinel, StringComparison.Ordinal))
                            {
                                plaintextLeakedOnWire = true;
                            }

                            executor.HandleStdinData(f.Value);
                            break;
                        case MirrorFrameType.StreamWindow:
                            executor.HandleStreamWindow(f.Value.StreamId, f.Value.DecodeJsonPayload<StreamWindowPayload>().DeltaBytes);
                            break;
                        case MirrorFrameType.StreamReset:
                            executor.HandleStreamReset(f.Value.StreamId, f.Value.Payload.IsEmpty ? null : f.Value.DecodeJsonPayload<StreamResetPayload>());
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

                    if (f.Value.Type == MirrorFrameType.StdoutData)
                    {
                        if (f.Value.IsEncrypted)
                        {
                            Interlocked.Increment(ref observedEncryptedStdoutFrames);
                        }

                        if (Encoding.UTF8.GetString(f.Value.Payload.Span).Contains(secretSentinel, StringComparison.Ordinal))
                        {
                            plaintextLeakedOnWire = true;
                        }
                    }

                    await execSide.SendFrameAsync(f.Value, bridgeCts.Token);
                    if (f.Value.Type is MirrorFrameType.ExecExit or MirrorFrameType.StreamReset)
                    {
                        break;
                    }
                }
            });

            await agentToExec;
            await bridgeCts.CancelAsync();
            try
            {
                await execToAgent;
            }
            catch (OperationCanceledException)
            {
                // Bridge completed.
            }
        });

        // Build a ~160 KiB stdin input containing the sentinel so it forces multiple encrypted chunks + window replenishment.
        var repeatedLine = $"{secretSentinel}|0123456789abcdef0123456789abcdef\n";
        var sb = new StringBuilder(170 * 1024);
        for (var i = 0; i < 2400; i++)
        {
            sb.Append(repeatedLine);
        }

        var expectedInput = sb.ToString();
        var (shellCmd, shellArgs) = BuildStdinEchoCommand();

        var connector = new FakeWebSocketConnector((_, _) => Task.FromResult(new MirrorWebSocketFrameChannel(execClientWs)));
        var execRunner = new MirrorExecRunner(connector);
        var execCtx = new FakeCommandContext(
            OutputFormat.Json,
            stdinText: expectedInput,
            tempRoot: _tempRoot,
            isInputRedirected: true);
        execCtx.SecretStore.SetSecret(
            MirrorProtocolConstants.SecretStoreScope,
            MirrorSecretKeys.BuildDeviceGrantTokenKey("e2ee-agent"),
            auth.DeviceToken);

        var exitCode = await execRunner.ExecuteAsync(
            new MirrorExecOptions
            {
                RelayBaseUri = new Uri("https://relay.example.com"),
                TargetAgentId = "e2ee-agent",
                ClientDeviceId = auth.ClientDeviceId,
                DevicePrivateKeySeed = auth.ClientKeys.SeedBase64Url,
                Argv = [shellCmd, .. shellArgs],
                Shell = false,
                HasStdin = true,
                UseE2ee = true,
                PinnedAgentPublicKey = agentIdentity.PublicKeyBase64Url,
                PinnedAgentDeviceId = agentDeviceId,
                StreamWindowBytes = 64 * 1024,
                WindowReplenishThresholdBytes = 32 * 1024,
            },
            execCtx);

        await bridgeTask.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(0, exitCode);
        Assert.False(plaintextLeakedOnWire, "Plaintext sentinel must NEVER appear in cleartext on the wire when --e2ee is enabled.");
        Assert.True(observedEncryptedStdinFrames >= 2, $"Expected multiple encrypted STDIN_DATA frames, got {observedEncryptedStdinFrames}.");
        Assert.True(observedEncryptedStdoutFrames >= 2, $"Expected multiple encrypted STDOUT_DATA frames, got {observedEncryptedStdoutFrames}.");

        using (var doc = JsonDocument.Parse(execCtx.OutputWriter.StdoutText))
        {
            Assert.True(doc.RootElement.GetProperty("transportOk").GetBoolean());
            Assert.Equal(0, doc.RootElement.GetProperty("remoteExitCode").GetInt32());
            var actualStdout = doc.RootElement.GetProperty("stdout").GetString()!.Replace("\r\n", "\n", StringComparison.Ordinal);
            Assert.Equal(expectedInput, actualStdout);
        }

        // Part B: Tampered encrypted frame on the wire must fail with e2ee_handshake_failed (exit 255)
        var (tamperClientWs, tamperServerWs) = InMemoryWebSocket.CreatePair();
        await using var tamperServer = new MirrorWebSocketFrameChannel(tamperServerWs);
        var resetReceivedByServer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var tamperServerTask = Task.Run(async () =>
        {
            var openFrame = await tamperServer.ReceiveFrameAsync();
            Assert.NotNull(openFrame);
            var open = openFrame.Value.DecodeJsonPayload<ExecOpenPayload>();
            Assert.NotNull(open.E2ee);

            var agentKeys = MirrorE2eeSession.GenerateEphemeralKeyPair();
            using var agentSession = MirrorE2eeSession.CreateForAgent(open.RequestId, agentKeys, open.E2ee);
            var signedE2ee = MirrorE2eeSession.SignAgentHandshake(
                open.RequestId,
                open.AgentId,
                agentDeviceId,
                agentIdentity.PublicKeyBase64Url,
                agentIdentity.SeedBase64Url,
                open.E2ee.EphemeralPublicKey,
                agentKeys.PublicKeyBase64Url);

            await tamperServer.SendFrameAsync(MirrorFrame.CreateJson(
                MirrorFrameType.ExecStarted,
                1,
                MirrorFrameFlags.None,
                new ExecStartedPayload
                {
                    RequestId = open.RequestId,
                    Pid = 777,
                    StartedAt = "2026-12-17T06:00:00Z",
                    E2ee = signedE2ee,
                }));

            var legitEncrypted = agentSession.EncryptFrame(MirrorFrameType.StdoutData, 1, "secret-data"u8, fin: true);
            var corruptedPayload = legitEncrypted.Payload.ToArray();
            corruptedPayload[^1] ^= 0x5A; // corrupt GCM authentication tag
            var corruptedFrame = new MirrorFrame(legitEncrypted.Version, legitEncrypted.Type, legitEncrypted.StreamId, legitEncrypted.Flags, corruptedPayload);
            await tamperServer.SendFrameAsync(corruptedFrame);

            while (true)
            {
                var next = await tamperServer.ReceiveFrameAsync();
                if (next is null)
                {
                    break;
                }

                if (next.Value.Type == MirrorFrameType.StreamReset)
                {
                    var reset = next.Value.DecodeJsonPayload<StreamResetPayload>();
                    resetReceivedByServer.TrySetResult(reset.Code);
                    break;
                }
            }
        });

        var tamperRunner = new MirrorExecRunner(new FakeWebSocketConnector((_, _) => Task.FromResult(new MirrorWebSocketFrameChannel(tamperClientWs))));
        var tamperCtx = new FakeCommandContext(OutputFormat.Json, secretStore: execCtx.SecretStore, tempRoot: _tempRoot, isInputRedirected: false);
        var tamperExit = await tamperRunner.ExecuteAsync(
            new MirrorExecOptions
            {
                RelayBaseUri = new Uri("https://relay.example.com"),
                TargetAgentId = "e2ee-agent",
                ClientDeviceId = auth.ClientDeviceId,
                DevicePrivateKeySeed = auth.ClientKeys.SeedBase64Url,
                Argv = ["echo", "hi"],
                UseE2ee = true,
            },
            tamperCtx);

        await tamperServerTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, tamperExit);
        Assert.Contains($"[mirror:{MirrorErrorCodes.E2eeHandshakeFailed}]", tamperCtx.OutputWriter.StderrText);
        Assert.Equal(MirrorErrorCodes.E2eeHandshakeFailed, await resetReceivedByServer.Task.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task MirrorExecCommand_RejectsCombiningE2eeAndDetach()
    {
        var connector = new FakeWebSocketConnector((_, _) => throw new InvalidOperationException("Should not connect."));
        var execRunner = new MirrorExecRunner(connector);

        var ctx = new FakeCommandContext(
            OutputFormat.Text,
            new Dictionary<string, string?>
            {
                [MirrorConfigurationKeys.RelayUrl] = "https://relay.example.com",
                [MirrorConfigurationKeys.DefaultTarget] = "agent-01",
            },
            tempRoot: _tempRoot)
        {
            UnmatchedTokens = ["--", "echo", "hello"],
        };

        var cmd = new MirrorExecCommand(execRunner, new DeviceIdentityStore(), new TrustedDeviceStore())
        {
            E2ee = true,
            Detach = true,
        };

        await Assert.ThrowsAsync<CommandUsageException>(() => cmd.ExecuteAsync(ctx));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task DetachedJobManager_PersistsAcrossRestartsTruncatesLogsAndKillsProcessTreeOnCancel()
    {
        var dataDir = Path.Combine(_tempRoot, "agent-data");
        var manager1 = new DetachedJobManager(dataDir, "jobs-agent-01");

        // 1. Run a fast detached job producing both stdout (>512 bytes) and stderr
        var (echoCmd, echoArgs) = BuildMultiLineOutputCommand();
        var start1 = await manager1.StartJobAsync(
            new ExecOpenPayload
            {
                RequestId = "req_job_1",
                AgentId = "jobs-agent-01",
                Argv = [echoCmd, .. echoArgs],
                Shell = false,
            },
            _tempRoot,
            clientDeviceId: "dev-client-01",
            grantId: "grt_0123456789abcdef01234567",
            maxTimeoutSeconds: 30);

        Assert.True(start1.Started);
        Assert.NotNull(start1.Job);
        var jobId1 = start1.Job!.JobId;
        Assert.True(DetachedJobManager.IsValidJobId(jobId1));

        // Poll until completed (generous budget for loaded Windows CI runners)
        JobSummaryPayload? finishedJob = null;
        for (var i = 0; i < 300; i++)
        {
            var statusRes = await manager1.HandleJobControlAsync(new JobControlPayload
            {
                RequestId = "rpc_status",
                AgentId = "jobs-agent-01",
                Action = "status",
                JobId = jobId1,
            });
            Assert.True(statusRes.Ok);
            if (statusRes.Job?.Status is "completed" or "failed")
            {
                finishedJob = statusRes.Job;
                break;
            }

            await Task.Delay(50);
        }

        Assert.NotNull(finishedJob);
        Assert.Equal("completed", finishedJob!.Status);
        Assert.Equal(0, finishedJob.ExitCode);
        Assert.Equal("dev-client-01", finishedJob.ClientDeviceId);
        Assert.Equal("grt_0123456789abcdef01234567", finishedJob.GrantId);

        // Verify truncated logs read
        var logsRes = await manager1.HandleJobControlAsync(new JobControlPayload
        {
            RequestId = "rpc_logs",
            AgentId = "jobs-agent-01",
            Action = "logs",
            JobId = jobId1,
            TailBytes = 64,
        });
        Assert.True(logsRes.Ok);
        Assert.True(logsRes.Truncated);
        Assert.NotNull(logsRes.Stdout);
        Assert.True(Encoding.UTF8.GetByteCount(logsRes.Stdout!) <= 64);

        // Simulate agent restart: brand new DetachedJobManager loads persisted job from disk
        var managerAfterRestart = new DetachedJobManager(dataDir, "jobs-agent-01");
        var listAfterRestart = await managerAfterRestart.HandleJobControlAsync(new JobControlPayload
        {
            RequestId = "rpc_list",
            AgentId = "jobs-agent-01",
            Action = "list",
        });
        Assert.True(listAfterRestart.Ok);
        Assert.Contains(listAfterRestart.Jobs!, j => j.JobId == jobId1 && j.Status == "completed");

        // Unknown jobId returns job_not_found
        var missingRes = await managerAfterRestart.HandleJobControlAsync(new JobControlPayload
        {
            RequestId = "rpc_missing",
            AgentId = "jobs-agent-01",
            Action = "status",
            JobId = "job_deadbeefdeadbeef",
        });
        Assert.False(missingRes.Ok);
        Assert.Equal(MirrorErrorCodes.JobNotFound, missingRes.ErrorCode);

        // 2. Start a long-running sleeper job and cancel it cleanly
        var (sleepCmd, sleepArgs) = BuildLongSleepCommand();
        var start2 = await manager1.StartJobAsync(
            new ExecOpenPayload
            {
                RequestId = "req_job_sleep",
                AgentId = "jobs-agent-01",
                Argv = [sleepCmd, .. sleepArgs],
                Shell = false,
            },
            _tempRoot,
            clientDeviceId: null,
            grantId: null,
            maxTimeoutSeconds: 60);

        Assert.True(start2.Started);
        var sleepJobId = start2.Job!.JobId;

        var cancelRes = await manager1.HandleJobControlAsync(new JobControlPayload
        {
            RequestId = "rpc_cancel",
            AgentId = "jobs-agent-01",
            Action = "cancel",
            JobId = sleepJobId,
        });
        Assert.True(cancelRes.Ok);
        Assert.Equal("cancelled", cancelRes.Job!.Status);

        await manager1.CancelAllActiveJobsAsync();
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MirrorAgentRunner_AdvertisesTagsCapabilities_AndHandlesAuthorizedJobControlAndDetach()
    {
        var agentKp = Ed25519DeviceCrypto.GenerateKeyPair();
        const string agentDeviceId = "dev-capsagent0001";
        var clientKp = Ed25519DeviceCrypto.GenerateKeyPair();
        const string clientDeviceId = "dev-capsclient001";
        var runnerDataDir = Path.Combine(_tempRoot, "runner-data");
        var trustStore = new TrustedDeviceStore();
        _ = trustStore.ApproveDirect(
            runnerDataDir,
            clientDeviceId: clientDeviceId,
            deviceLabel: "caps-client",
            keyAlgorithm: MirrorProtocolConstants.DeviceKeyAlgorithmEd25519,
            clientPublicKey: clientKp.PublicKeyBase64Url,
            clientFingerprint: clientKp.Fingerprint);

        var (agentWs, relayWs) = InMemoryWebSocket.CreatePair();
        await using var relayChannel = new MirrorWebSocketFrameChannel(relayWs);

        using var runnerCts = new CancellationTokenSource();
        var connector = new FakeWebSocketConnector((_, _) => Task.FromResult(new MirrorWebSocketFrameChannel(agentWs)));
        var runner = new MirrorAgentRunner(connector, trustStore: trustStore);
        using var stderr = new StringWriter();

        var runnerTask = runner.RunAsync(
            new AgentRunnerOptions
            {
                RelayBaseUri = new Uri("https://relay.example.com"),
                AgentId = "caps-agent-01",
                AgentDeviceId = agentDeviceId,
                AgentPublicKey = agentKp.PublicKeyBase64Url,
                AgentFingerprint = agentKp.Fingerprint,
                AgentPrivateKeySeed = agentKp.SeedBase64Url,
                WorkDir = _tempRoot,
                DataDirectory = runnerDataDir,
                Tags = ["linux", "gpu"],
                Policy = new AgentPolicyConfig
                {
                    AllowedCommands = [OperatingSystem.IsWindows() ? "cmd" : "/bin/sh"],
                    AllowShell = true,
                },
            },
            stderr,
            runnerCts.Token);

        // 1. Verify AUTH_HELLO carries Stage 3 tags/capabilities and complete Stage 4 3-step Ed25519 handshake
        var helloFrame = await relayChannel.ReceiveFrameAsync();
        Assert.NotNull(helloFrame);
        Assert.Equal(MirrorFrameType.AuthHello, helloFrame.Value.Type);
        var hello = helloFrame.Value.DecodeJsonPayload<AuthHelloPayload>();
        Assert.Equal(["linux", "gpu"], hello.Tags);
        Assert.Equal(agentDeviceId, hello.DeviceId);
        Assert.Equal(agentKp.PublicKeyBase64Url, hello.PublicKey);
        Assert.NotNull(hello.Capabilities);
        Assert.Equal("allowlist", hello.Capabilities!.PolicyMode);
        Assert.True(hello.Capabilities.SupportsE2ee);
        Assert.True(hello.Capabilities.SupportsDetach);

        await relayChannel.SendFrameAsync(MirrorFrame.CreateJson(
            MirrorFrameType.AuthChallenge,
            0,
            MirrorFrameFlags.Fin,
            new AuthChallengePayload
            {
                ChallengeId = "tchl_caps00000000000000000001",
                Nonce = "caps_nonce_0123456789abcdef0123456789abcdef",
                ExpiresAt = "2026-12-17T09:20:00Z",
            }));
        var authRespFrame = await relayChannel.ReceiveFrameAsync();
        Assert.NotNull(authRespFrame);
        Assert.Equal(MirrorFrameType.AuthResponse, authRespFrame.Value.Type);

        await relayChannel.SendFrameAsync(MirrorFrame.CreateJson(
            MirrorFrameType.AuthOk,
            0,
            MirrorFrameFlags.Fin,
            new AuthOkPayload
            {
                AgentId = "caps-agent-01",
                DeviceId = agentDeviceId,
                Fingerprint = agentKp.Fingerprint,
                Generation = 1,
                HeartbeatIntervalSec = 30,
                HeartbeatTimeoutSec = 10,
                StreamWindowBytes = MirrorProtocolConstants.StreamWindowBytes,
                MaxChunkBytes = MirrorProtocolConstants.MaxChunkBytes,
            }));

        // Exchange a real Ed25519 device token over the live tunnel
        await relayChannel.SendFrameAsync(MirrorFrame.CreateJson(
            MirrorFrameType.DeviceAuthChallenge,
            0,
            MirrorFrameFlags.Fin,
            new DeviceAuthChallengePayload
            {
                RequestId = "rpc_caps_chl",
                AgentId = "caps-agent-01",
                ClientDeviceId = clientDeviceId,
            }));
        var chlRes = (await relayChannel.ReceiveFrameAsync())!.Value.DecodeJsonPayload<DeviceAuthChallengeResultPayload>();
        Assert.True(chlRes.Ok);
        var sig = Ed25519DeviceCrypto.SignBase64Url(
            clientKp.SeedBase64Url,
            Ed25519DeviceCrypto.BuildDeviceAuthMessage("caps-agent-01", clientDeviceId, chlRes.ChallengeId!, chlRes.Nonce!));
        await relayChannel.SendFrameAsync(MirrorFrame.CreateJson(
            MirrorFrameType.DeviceAuthExchange,
            0,
            MirrorFrameFlags.Fin,
            new DeviceAuthExchangePayload
            {
                RequestId = "rpc_caps_ex",
                AgentId = "caps-agent-01",
                ChallengeId = chlRes.ChallengeId!,
                ClientDeviceId = clientDeviceId,
                Signature = sig,
            }));
        var exRes = (await relayChannel.ReceiveFrameAsync())!.Value.DecodeJsonPayload<DeviceAuthExchangeResultPayload>();
        Assert.True(exRes.Ok);
        var deviceToken = exRes.DeviceToken!;

        // 2. Unauthorized JOB_CONTROL rejected with device_not_trusted
        await relayChannel.SendFrameAsync(MirrorFrame.CreateJson(
            MirrorFrameType.JobControl,
            0,
            MirrorFrameFlags.Fin,
            new JobControlPayload
            {
                RequestId = "rpc_bad_auth",
                AgentId = "caps-agent-01",
                Action = "list",
                CallerToken = "wrong_token",
            }));

        var badJobResFrame = await relayChannel.ReceiveFrameAsync();
        Assert.NotNull(badJobResFrame);
        Assert.Equal(MirrorFrameType.JobControlResult, badJobResFrame.Value.Type);
        var badJobRes = badJobResFrame.Value.DecodeJsonPayload<JobControlResultPayload>();
        Assert.False(badJobRes.Ok);
        Assert.Equal(MirrorErrorCodes.DeviceNotTrusted, badJobRes.ErrorCode);

        // 3. Start a detached job via EXEC_OPEN(detach=true)
        var (detCmd, detArgs) = BuildFastEchoCommand("detached-hello");
        await relayChannel.SendFrameAsync(MirrorFrame.CreateJson(
            MirrorFrameType.ExecOpen,
            1,
            MirrorFrameFlags.None,
            new ExecOpenPayload
            {
                RequestId = "req_detach_01",
                AgentId = "caps-agent-01",
                ClientDeviceId = clientDeviceId,
                DeviceAuthToken = deviceToken,
                Argv = [detCmd, .. detArgs],
                Shell = false,
                Detach = true,
            }));

        var startedFrame = await relayChannel.ReceiveFrameAsync();
        Assert.NotNull(startedFrame);
        Assert.Equal(MirrorFrameType.ExecStarted, startedFrame.Value.Type);
        var started = startedFrame.Value.DecodeJsonPayload<ExecStartedPayload>();
        Assert.False(string.IsNullOrWhiteSpace(started.JobId));

        var exitFrame = await relayChannel.ReceiveFrameAsync();
        Assert.NotNull(exitFrame);
        Assert.Equal(MirrorFrameType.ExecExit, exitFrame.Value.Type);
        Assert.Equal(0, exitFrame.Value.DecodeJsonPayload<ExecExitPayload>().ExitCode);

        // 4. Authorized JOB_CONTROL list returns the newly created detached job
        await relayChannel.SendFrameAsync(MirrorFrame.CreateJson(
            MirrorFrameType.JobControl,
            0,
            MirrorFrameFlags.Fin,
            new JobControlPayload
            {
                RequestId = "rpc_list_ok",
                AgentId = "caps-agent-01",
                Action = "list",
                ClientDeviceId = clientDeviceId,
                DeviceAuthToken = deviceToken,
            }));

        var okJobResFrame = await relayChannel.ReceiveFrameAsync();
        Assert.NotNull(okJobResFrame);
        Assert.Equal(MirrorFrameType.JobControlResult, okJobResFrame.Value.Type);
        var okJobRes = okJobResFrame.Value.DecodeJsonPayload<JobControlResultPayload>();
        Assert.True(okJobRes.Ok);
        Assert.Contains(okJobRes.Jobs!, j => j.JobId == started.JobId);

        await runnerCts.CancelAsync();
        var exit = await runnerTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ExitCodes.Cancelled, exit);
    }

    [Fact]
    public async Task TargetsTagFilter_Capabilities_AndJobsCommands_FollowRelayHttpContractAndDeviceAuthRefresh()
    {
        var identityStore = new DeviceIdentityStore();
        var trustStore = new TrustedDeviceStore();
        var resolver = new MirrorCredentialResolver(new FakeEnvironmentVariableProvider());

        var configDict = new Dictionary<string, string?>
        {
            [MirrorConfigurationKeys.RelayUrl] = "https://relay.example.com",
            [MirrorConfigurationKeys.DefaultTarget] = "gpu-01",
        };
        var sharedCtx = new FakeCommandContext(OutputFormat.Json, configDict, tempRoot: _tempRoot);
        sharedCtx.SecretStore.SetSecret(MirrorProtocolConstants.SecretStoreScope, MirrorSecretKeys.DefaultRelayApiTokenKey, "api_tok_01");

        // Initialize local device & paired target
        var identity = identityStore.EnsureInitialized(
            sharedCtx.Paths.DataDirectory,
            sharedCtx.Secrets,
            new DeviceInitOptions { DeviceId = "dev-jobs-01", Label = "laptop" }).Identity;
        trustStore.SavePairedTarget(sharedCtx.Paths.DataDirectory, new PairedTargetRecord
        {
            AgentId = "gpu-01",
            GrantId = "grt_0123456789abcdef01234567",
            RelayUrl = "https://relay.example.com",
            PairedAt = "2026-12-17T06:00:00Z",
        });

        // Pre-populate an expired cached device token to verify single silent refresh
        var cacheKey = MirrorSecretKeys.BuildDeviceGrantTokenKey("gpu-01");
        sharedCtx.SecretStore.SetSecret(MirrorProtocolConstants.SecretStoreScope, cacheKey, "mdt_expired_token");

        var challengeCount = 0;
        var exchangeCount = 0;
        var jobsCallCount = 0;
        var revokeOnNextJobCall = false;

        using var httpClient = new HttpClient(new StubHttpMessageHandler(async request =>
        {
            var pathAndQuery = request.RequestUri!.PathAndQuery;
            if (request.Method == HttpMethod.Get && pathAndQuery == "/v1/agents?tag=gpu")
            {
                return JsonResponse(HttpStatusCode.OK, new
                {
                    agents = new[]
                    {
                        new
                        {
                            agentId = "gpu-01",
                            generation = 2,
                            os = "linux",
                            arch = "amd64",
                            hostname = "gpu-host",
                            workDir = "/work",
                            agentVersion = "0.1.0",
                            activeStreams = 0,
                            tags = new[] { "gpu", "linux" },
                            capabilities = new
                            {
                                policyMode = "allowlist",
                                allowShell = false,
                                allowedCommands = new[] { "git", "dotnet" },
                                supportsE2EE = true,
                                requireE2EE = false,
                                supportsDetach = true,
                            },
                        },
                    },
                });
            }

            if (request.Method == HttpMethod.Get && pathAndQuery == "/v1/agents/gpu-01")
            {
                return JsonResponse(HttpStatusCode.OK, new
                {
                    agent = new
                    {
                        agentId = "gpu-01",
                        generation = 2,
                        os = "linux",
                        arch = "amd64",
                        hostname = "gpu-host",
                        workDir = "/work",
                        agentVersion = "0.1.0",
                        tags = new[] { "gpu" },
                        capabilities = new
                        {
                            policyMode = "allowlist",
                            allowShell = false,
                            allowedCommands = new[] { "dotnet" },
                            exposedTools = new[] { new { name = "dotnet", available = true, path = "/usr/bin/dotnet" } },
                            supportsE2EE = true,
                            requireE2EE = true,
                            supportsDetach = true,
                        },
                    },
                });
            }

            if (request.Method == HttpMethod.Get && pathAndQuery == "/v1/agents/offline-agent")
            {
                return JsonResponse(HttpStatusCode.NotFound, new { code = "agent_offline", message = "Target agent is not connected" });
            }

            if (request.Method == HttpMethod.Post && pathAndQuery == "/v1/auth/challenge")
            {
                challengeCount++;
                return JsonResponse(HttpStatusCode.OK, new
                {
                    challengeId = "chl_0123456789abcdef01234567",
                    nonce = "nonce_stage3_jobs_test",
                    agentId = "gpu-01",
                    expiresAt = "2026-12-17T07:00:00Z",
                });
            }

            if (request.Method == HttpMethod.Post && pathAndQuery == "/v1/auth/exchange")
            {
                exchangeCount++;
                var bodyText = await request.Content!.ReadAsStringAsync();
                using var bodyDoc = JsonDocument.Parse(bodyText);
                var sig = bodyDoc.RootElement.GetProperty("signature").GetString()!;
                var canonical = Ed25519DeviceCrypto.BuildDeviceAuthMessage("gpu-01", identity.DeviceId, "chl_0123456789abcdef01234567", "nonce_stage3_jobs_test");
                Assert.True(Ed25519DeviceCrypto.VerifyBase64Url(identity.PublicKey, canonical, sig));

                return JsonResponse(HttpStatusCode.OK, new
                {
                    status = "authorized",
                    agentId = "gpu-01",
                    grantId = "grt_0123456789abcdef01234567",
                    deviceToken = "mdt_fresh_token_01",
                    expiresAt = "2026-12-17T07:10:00Z",
                });
            }

            if (request.Method == HttpMethod.Post && pathAndQuery == "/v1/jobs")
            {
                jobsCallCount++;
                var bodyText = await request.Content!.ReadAsStringAsync();
                using var bodyDoc = JsonDocument.Parse(bodyText);
                var action = bodyDoc.RootElement.GetProperty("action").GetString();
                var token = bodyDoc.RootElement.TryGetProperty("deviceAuthToken", out var tokEl) ? tokEl.GetString() : null;

                if (revokeOnNextJobCall)
                {
                    return JsonResponse(HttpStatusCode.Forbidden, new { code = "device_revoked", message = "Device has been revoked" });
                }

                if (token == "mdt_expired_token")
                {
                    return JsonResponse(HttpStatusCode.Unauthorized, new { code = "device_token_expired", message = "Token expired" });
                }

                Assert.Equal("mdt_fresh_token_01", token);

                if (action == "list")
                {
                    return JsonResponse(HttpStatusCode.OK, new
                    {
                        requestId = "rpc_1",
                        ok = true,
                        jobs = new[]
                        {
                            new
                            {
                                jobId = "job_0123456789abcdef",
                                agentId = "gpu-01",
                                status = "completed",
                                argv = new[] { "dotnet", "test" },
                                exitCode = 0,
                                pid = 1234,
                                durationMs = 500,
                            },
                        },
                    });
                }

                if (action == "logs")
                {
                    return JsonResponse(HttpStatusCode.OK, new
                    {
                        requestId = "rpc_2",
                        ok = true,
                        job = new { jobId = "job_0123456789abcdef", agentId = "gpu-01", status = "completed", exitCode = 0 },
                        stdout = "all green\n",
                        stderr = "warn line\n",
                        truncated = false,
                    });
                }

                if (action == "status" && bodyDoc.RootElement.GetProperty("jobId").GetString() == "job_0000000000000000")
                {
                    return JsonResponse(HttpStatusCode.NotFound, new { code = "job_not_found", message = "Job not found" });
                }
            }

            return JsonResponse(HttpStatusCode.NotFound, new { code = "invalid_request", message = $"Unexpected route {pathAndQuery}" });
        }));

        var relayClient = new RelayHttpClient(httpClient);

        // 1. mirror targets --tag gpu
        var targetsCtx = new FakeCommandContext(OutputFormat.Text, configDict, secretStore: sharedCtx.SecretStore, tempRoot: _tempRoot);
        var targetsCmd = new MirrorTargetsCommand(relayClient, resolver, identityStore) { Tag = "gpu" };
        Assert.Equal(ExitCodes.Success, await targetsCmd.ExecuteAsync(targetsCtx));
        Assert.Contains("gpu-01", targetsCtx.OutputWriter.StdoutText);
        Assert.Contains("policy=allowlist", targetsCtx.OutputWriter.StdoutText);
        Assert.Contains("tags=gpu,linux", targetsCtx.OutputWriter.StdoutText);

        // 2. mirror capabilities gpu-01 (JSON) & offline agent (255)
        var capsCtx = new FakeCommandContext(OutputFormat.Json, configDict, secretStore: sharedCtx.SecretStore, tempRoot: _tempRoot);
        var capsCmd = new MirrorCapabilitiesCommand(relayClient, resolver, identityStore, trustStore) { TargetArgument = "gpu-01" };
        Assert.Equal(ExitCodes.Success, await capsCmd.ExecuteAsync(capsCtx));
        using (var doc = JsonDocument.Parse(capsCtx.OutputWriter.StdoutText))
        {
            Assert.True(doc.RootElement.GetProperty("transportOk").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("agent").GetProperty("capabilities").GetProperty("requireE2EE").GetBoolean());
        }

        var offlineCapsCtx = new FakeCommandContext(OutputFormat.Json, configDict, secretStore: sharedCtx.SecretStore, tempRoot: _tempRoot);
        var offlineCapsExit = await new MirrorCapabilitiesCommand(relayClient, resolver, identityStore, trustStore) { Target = "offline-agent" }.ExecuteAsync(offlineCapsCtx);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, offlineCapsExit);
        Assert.Contains("[mirror:agent_offline]", offlineCapsCtx.OutputWriter.StderrText);

        // 3. mirror jobs list: hits expired cached token -> silently refreshes once -> succeeds and updates cache
        var jobsListCtx = new FakeCommandContext(OutputFormat.Json, configDict, secretStore: sharedCtx.SecretStore, tempRoot: _tempRoot);
        var jobsListCmd = new MirrorJobsListCommand(relayClient, identityStore, trustStore);
        Assert.Equal(ExitCodes.Success, await jobsListCmd.ExecuteAsync(jobsListCtx));
        Assert.Equal(1, challengeCount);
        Assert.Equal(1, exchangeCount);
        Assert.Equal(2, jobsCallCount);
        Assert.Equal("mdt_fresh_token_01", sharedCtx.SecretStore.TryGetSecret(MirrorProtocolConstants.SecretStoreScope, cacheKey));

        // 4. mirror jobs logs reuses fresh cached token without extra challenge/exchange
        var jobsLogsCtx = new FakeCommandContext(OutputFormat.Text, configDict, secretStore: sharedCtx.SecretStore, tempRoot: _tempRoot);
        var jobsLogsCmd = new MirrorJobsLogsCommand(relayClient, identityStore, trustStore) { JobId = "job_0123456789abcdef" };
        Assert.Equal(ExitCodes.Success, await jobsLogsCmd.ExecuteAsync(jobsLogsCtx));
        Assert.Equal(1, challengeCount);
        Assert.Equal("all green\n", jobsLogsCtx.OutputWriter.StdoutText);
        Assert.Equal("warn line\n", jobsLogsCtx.OutputWriter.StderrText);

        // 5. mirror jobs status on unknown jobId returns 255 with [mirror:job_not_found]
        var missingJobCtx = new FakeCommandContext(OutputFormat.Json, configDict, secretStore: sharedCtx.SecretStore, tempRoot: _tempRoot);
        var missingJobExit = await new MirrorJobsStatusCommand(relayClient, identityStore, trustStore) { JobId = "job_0000000000000000" }.ExecuteAsync(missingJobCtx);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, missingJobExit);
        Assert.Contains("[mirror:job_not_found]", missingJobCtx.OutputWriter.StderrText);

        // 6. Revoked device clears cached token and returns 255 with [mirror:device_revoked]
        revokeOnNextJobCall = true;
        var revokedCtx = new FakeCommandContext(OutputFormat.Json, configDict, secretStore: sharedCtx.SecretStore, tempRoot: _tempRoot);
        var revokedExit = await new MirrorJobsListCommand(relayClient, identityStore, trustStore).ExecuteAsync(revokedCtx);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, revokedExit);
        Assert.Contains("[mirror:device_revoked]", revokedCtx.OutputWriter.StderrText);
        Assert.Null(sharedCtx.SecretStore.TryGetSecret(MirrorProtocolConstants.SecretStoreScope, cacheKey));
    }

    private static (string FileName, string[] Args) BuildStdinEchoCommand()
    {
        if (OperatingSystem.IsWindows())
        {
            return ("powershell", ["-NoProfile", "-Command", "[Console]::OpenStandardInput().CopyTo([Console]::OpenStandardOutput())"]);
        }

        return ("/bin/cat", []);
    }

    private static (string FileName, string[] Args) BuildFastEchoCommand(string message)
    {
        if (OperatingSystem.IsWindows())
        {
            return ("cmd", ["/d", "/s", "/c", $"echo {message}"]);
        }

        return ("/bin/sh", ["-c", $"printf '%s\\n' '{message}'"]);
    }

    private static (string FileName, string[] Args) BuildMultiLineOutputCommand()
    {
        if (OperatingSystem.IsWindows())
        {
            return ("cmd", ["/d", "/c", "(for /L %i in (1,1,30) do @echo line_%i_0123456789abcdef) & echo err_tail 1>&2"]);
        }

        return ("/bin/sh", ["-c", "i=1; while [ $i -le 30 ]; do echo \"line_${i}_0123456789abcdef\"; i=$((i+1)); done; echo err_tail >&2"]);
    }

    private static (string FileName, string[] Args) BuildLongSleepCommand()
    {
        if (OperatingSystem.IsWindows())
        {
            return ("ping", ["-n", "31", "127.0.0.1"]);
        }

        return ("/bin/sh", ["-c", "sleep 30"]);
    }

    private static async Task<string[]> WaitForFileLinesAsync(string filePath, int expectedLines)
    {
        for (var i = 0; i < 60; i++)
        {
            if (File.Exists(filePath))
            {
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(fs, Encoding.UTF8);
                var content = await reader.ReadToEndAsync();
                var lines = content.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (lines.Length >= expectedLines)
                {
                    return lines;
                }
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"Timed out waiting for {expectedLines} lines in '{filePath}'.");
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, object payload) => new(statusCode)
    {
        Content = new StringContent(JsonSerializer.Serialize(payload, MirrorFrameCodec.JsonOptions), Encoding.UTF8, "application/json"),
    };

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request);
    }
}
