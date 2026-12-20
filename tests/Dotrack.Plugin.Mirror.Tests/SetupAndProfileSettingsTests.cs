using System.Net.WebSockets;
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

public sealed class SetupAndProfileSettingsTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "dotrack-mirror-setup-tests", Guid.NewGuid().ToString("N"));

    public SetupAndProfileSettingsTests()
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
    public void ProfileSettingsStore_IsolatesProfilesSanitizesPathTraversalAndAppliesPrecedence()
    {
        var store = new MirrorProfileSettingsStore();
        var dataDir = Path.Combine(_tempRoot, "data");

        // 1. Path traversal sanitization keeps profile files strictly under <DataDir>/mirror/profiles
        var profilesRoot = Path.GetFullPath(Path.Combine(dataDir, "mirror", "profiles"));
        foreach (var rawProfile in new[] { "../escape", "../../etc/passwd", "..", "   ", "team/alpha\\beta" })
        {
            var resolved = MirrorProfileSettingsStore.GetProfileFilePath(dataDir, rawProfile);
            Assert.StartsWith(profilesRoot + Path.DirectorySeparatorChar, resolved, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith(".json", resolved, StringComparison.OrdinalIgnoreCase);
        }

        // 2. Multi-profile isolation
        store.Save(dataDir, "prod", new MirrorProfileSettings
        {
            RelayUrl = "https://prod.relay.example",
            DefaultTarget = "prod-node",
            AgentId = "prod-agent",
            Tags = ["prod", "linux"],
            DefaultE2ee = true,
            RequireE2ee = true,
            AuthMode = "device",
        });

        store.Save(dataDir, "staging", new MirrorProfileSettings
        {
            RelayUrl = "https://staging.relay.example",
            DefaultTarget = "stage-node",
            DefaultE2ee = false,
            AuthMode = "auto",
        });

        var prodCtx = new FakeCommandContext(tempRoot: _tempRoot) { ActiveProfile = "prod" };
        var prodSettings = MirrorSettings.FromContext(prodCtx, store);
        Assert.Equal("https://prod.relay.example", prodSettings.RelayUrl);
        Assert.Equal("prod-node", prodSettings.DefaultTarget);
        Assert.Equal("prod-agent", prodSettings.AgentId);
        Assert.Equal(["prod", "linux"], prodSettings.Tags);
        Assert.True(prodSettings.DefaultE2ee);
        Assert.True(prodSettings.RequireE2ee);
        Assert.Equal("device", prodSettings.AuthMode);

        var stagingCtx = new FakeCommandContext(tempRoot: _tempRoot) { ActiveProfile = "staging" };
        var stagingSettings = MirrorSettings.FromContext(stagingCtx, store);
        Assert.Equal("https://staging.relay.example", stagingSettings.RelayUrl);
        Assert.Equal("stage-node", stagingSettings.DefaultTarget);
        Assert.False(stagingSettings.DefaultE2ee);
        Assert.Null(stagingSettings.AgentId);

        // 3. Plugin Profile overrides Host IConfiguration (including BundledDefault and legacy config.json),
        //    while explicit DOTRACK_MIRROR__* environment variables override Profile!
        var hostFallbackCtx = new FakeCommandContext(
            configValues: new Dictionary<string, string?>
            {
                [MirrorConfigurationKeys.RelayUrl] = "https://bundled-default.relay.example",
                [MirrorConfigurationKeys.DefaultTarget] = "legacy-node",
                [MirrorConfigurationKeys.DefaultE2ee] = "false",
                [MirrorConfigurationKeys.Tags] = "legacy-tag",
                [MirrorConfigurationKeys.RelayBaseUrl] = "https://host-fallback.example/releases",
            },
            tempRoot: _tempRoot)
        {
            ActiveProfile = "prod",
        };

        var profileWins = MirrorSettings.FromContext(hostFallbackCtx, store);
        Assert.Equal("https://prod.relay.example", profileWins.RelayUrl);
        Assert.Equal("prod-node", profileWins.DefaultTarget);
        Assert.True(profileWins.DefaultE2ee);
        Assert.Equal(["prod", "linux"], profileWins.Tags);
        // Fields absent in profile still fall back to Host IConfiguration
        Assert.Equal("https://host-fallback.example/releases", profileWins.RelayBaseUrl);

        // 4. Explicit DOTRACK_MIRROR__* environment variables override Profile
        var envOverrideCtx = new FakeCommandContext(
            configValues: new Dictionary<string, string?>
            {
                [MirrorConfigurationKeys.RelayUrl] = "https://bundled-default.relay.example",
            },
            tempRoot: _tempRoot,
            envProvider: new FakeEnvironmentVariableProvider(new Dictionary<string, string?>
            {
                [MirrorSettings.GetEnvironmentVariableName(MirrorConfigurationKeys.RelayUrl)] = "https://env-override.relay.example",
                [MirrorSettings.GetEnvironmentVariableName(MirrorConfigurationKeys.DefaultTarget)] = "env-node",
                [MirrorSettings.GetEnvironmentVariableName(MirrorConfigurationKeys.DefaultE2ee)] = "false",
                [MirrorSettings.GetEnvironmentVariableName(MirrorConfigurationKeys.Tags)] = "env-tag,gpu",
            }))
        {
            ActiveProfile = "prod",
        };

        var merged = MirrorSettings.FromContext(envOverrideCtx, store);
        Assert.Equal("https://env-override.relay.example", merged.RelayUrl);
        Assert.Equal("env-node", merged.DefaultTarget);
        Assert.False(merged.DefaultE2ee);
        Assert.Equal(["env-tag", "gpu"], merged.Tags);
        // Non-overridden fields still fall back to profile settings
        Assert.Equal("prod-agent", merged.AgentId);
        Assert.True(merged.RequireE2ee);
    }

    [Fact]
    public async Task SetupAgentCommand_PersistsProfileProbesHealthHandlesFailureAndSkipProbeWithoutLeakingSecrets()
    {
        var healthy = true;
        await using var mockServer = new LocalHttpMockServer(req =>
        {
            if (req.Path == "/healthz")
            {
                return healthy
                    ? MockHttpResponse.Json(200, """{"status":"ok","mode":"http","version":"0.1.0","onlineAgents":1}""")
                    : MockHttpResponse.Json(503, """{"code":"relay_unreachable","message":"maintenance"}""");
            }

            return MockHttpResponse.Text(404, "not found");
        });

        var workDir = Path.Combine(_tempRoot, "agent-work");
        Directory.CreateDirectory(workDir);

        using var httpClient = new HttpClient();
        var relayHttpClient = new RelayHttpClient(httpClient);
        var identityStore = new DeviceIdentityStore();
        var profileStore = new MirrorProfileSettingsStore();
        var trustStore = new TrustedDeviceStore();
        var agentRunner = new MirrorAgentRunner(new FakeWebSocketConnector((_, _) => throw new InvalidOperationException()), trustStore: trustStore);
        var credentialResolver = new MirrorCredentialResolver(new FakeEnvironmentVariableProvider());
        var prober = new ToolCapabilityProber();

        // 1. Happy path with /healthz 200
        var ctx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot) { ActiveProfile = "office" };
        var cmd = new MirrorSetupAgentCommand(relayHttpClient, identityStore, profileStore, agentRunner, credentialResolver, prober)
        {
            Relay = mockServer.BaseUri.ToString(),
            AgentId = "office-box",
            Label = "Office Workstation",
            WorkDir = workDir,
            AuthMode = "device",
            Tags = ["gpu,linux", "build"],
            ExposeTools = ["dotnet"],
            RequireE2ee = true,
            AllowCleartextFallback = true,
        };

        var exitCode = await cmd.ExecuteAsync(ctx);
        Assert.Equal(ExitCodes.Success, exitCode);

        using (var doc = JsonDocument.Parse(ctx.OutputWriter.StdoutText))
        {
            var root = doc.RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean());
            Assert.Equal("agent", root.GetProperty("role").GetString());
            Assert.Equal("office", root.GetProperty("profile").GetString());
            Assert.Equal("office-box", root.GetProperty("agentId").GetString());
            Assert.True(root.GetProperty("relayReachable").GetBoolean());
            Assert.False(root.GetProperty("probeSkipped").GetBoolean());
            Assert.True(root.GetProperty("requireE2ee").GetBoolean());
            Assert.Equal("device", root.GetProperty("authMode").GetString());
            Assert.Contains($"dotrack mirror setup client -r {mockServer.BaseUri.ToString().TrimEnd('/')} -t office-box", root.GetProperty("nextClientCommand").GetString());
            Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("deviceId").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("publicKey").GetString()));
            Assert.Equal(16, root.GetProperty("fingerprint").GetString()!.Length);
        }

        // Verify profile JSON contains zero private key / secret material
        var privateSeed = identityStore.TryGetPrivateKeySeed(ctx.Secrets);
        Assert.False(string.IsNullOrWhiteSpace(privateSeed));
        var profilePath = MirrorProfileSettingsStore.GetProfileFilePath(ctx.Paths.DataDirectory, "office");
        var profileJson = await File.ReadAllTextAsync(profilePath);
        Assert.DoesNotContain(privateSeed!, profileJson, StringComparison.Ordinal);
        Assert.Contains("office-box", profileJson, StringComparison.Ordinal);

        // 2. Relay probe failure returns 255 with [mirror:...] diagnostic on stderr
        healthy = false;
        var failCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot, secretStore: ctx.SecretStore) { ActiveProfile = "office" };
        var failCmd = new MirrorSetupAgentCommand(relayHttpClient, identityStore, profileStore, agentRunner, credentialResolver, prober);
        var failExit = await failCmd.ExecuteAsync(failCtx);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, failExit);
        Assert.Contains("[mirror:", failCtx.OutputWriter.StderrText, StringComparison.Ordinal);

        // 3. --skip-probe succeeds even when relay is unhealthy
        var skipCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot, secretStore: ctx.SecretStore) { ActiveProfile = "office" };
        var skipCmd = new MirrorSetupAgentCommand(relayHttpClient, identityStore, profileStore, agentRunner, credentialResolver, prober)
        {
            SkipProbe = true,
        };
        var skipExit = await skipCmd.ExecuteAsync(skipCtx);
        Assert.Equal(ExitCodes.Success, skipExit);
        using (var doc = JsonDocument.Parse(skipCtx.OutputWriter.StdoutText))
        {
            Assert.True(doc.RootElement.GetProperty("probeSkipped").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("relayReachable").GetBoolean());
        }
    }

    [Fact]
    public async Task SetupAgentCommand_WithStart_LaunchesAgentUsingPersistedSettingsAndPolicy()
    {
        await using var mockServer = new LocalHttpMockServer(req =>
            req.Path == "/healthz"
                ? MockHttpResponse.Json(200, """{"status":"ok","mode":"http","version":"0.1.0","onlineAgents":0}""")
                : MockHttpResponse.Text(404, "not found"));

        AuthHelloPayload? capturedHello = null;
        var handshakeCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var connector = new FakeWebSocketConnector(async (_uri, ct) =>
        {
            var (clientWs, serverWs) = InMemoryWebSocket.CreatePair();
            _ = Task.Run(async () =>
            {
                await using var serverChannel = new MirrorWebSocketFrameChannel(serverWs);
                var helloFrame = await serverChannel.ReceiveFrameAsync(ct);
                if (helloFrame is null)
                {
                    return;
                }

                capturedHello = helloFrame.Value.DecodeJsonPayload<AuthHelloPayload>();
                await serverChannel.SendFrameAsync(
                    MirrorFrame.CreateJson(
                        MirrorFrameType.AuthChallenge,
                        0,
                        MirrorFrameFlags.Fin,
                        new AuthChallengePayload
                        {
                            ChallengeId = "tchl_0123456789abcdef01234567",
                            Nonce = "test_nonce_1234567890",
                            ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(30).ToString("O"),
                        }),
                    ct);

                var respFrame = await serverChannel.ReceiveFrameAsync(ct);
                Assert.NotNull(respFrame);
                Assert.Equal(MirrorFrameType.AuthResponse, respFrame.Value.Type);

                await serverChannel.SendFrameAsync(
                    MirrorFrame.CreateJson(
                        MirrorFrameType.AuthOk,
                        0,
                        MirrorFrameFlags.Fin,
                        new AuthOkPayload
                        {
                            AgentId = capturedHello.AgentId,
                            DeviceId = capturedHello.DeviceId,
                            Fingerprint = Ed25519DeviceCrypto.ComputeFingerprintFromBase64Url(capturedHello.PublicKey),
                            Generation = 1,
                            HeartbeatIntervalSec = 20,
                            HeartbeatTimeoutSec = 10,
                        }),
                    ct);

                handshakeCompleted.TrySetResult();
            }, CancellationToken.None);

            await Task.CompletedTask;
            return new MirrorWebSocketFrameChannel(clientWs);
        });

        using var httpClient = new HttpClient();
        var cmd = new MirrorSetupAgentCommand(
            new RelayHttpClient(httpClient),
            new DeviceIdentityStore(),
            new MirrorProfileSettingsStore(),
            new MirrorAgentRunner(connector, trustStore: new TrustedDeviceStore()),
            new MirrorCredentialResolver(new FakeEnvironmentVariableProvider()),
            new ToolCapabilityProber())
        {
            Relay = mockServer.BaseUri.ToString(),
            AgentId = "start-agent-01",
            Tags = ["gpu", "cn-east"],
            RequireE2ee = true,
            AllowCleartextFallback = true,
            Start = true,
        };

        var ctx = new FakeCommandContext(OutputFormat.Text, tempRoot: _tempRoot);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var runTask = cmd.ExecuteAsync(ctx, cts.Token);

        await handshakeCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cts.Cancel();

        var exitCode = await runTask;
        Assert.Equal(ExitCodes.Cancelled, exitCode);
        Assert.NotNull(capturedHello);
        Assert.Equal("start-agent-01", capturedHello!.AgentId);
        Assert.Equal(["gpu", "cn-east"], capturedHello.Tags);
        Assert.NotNull(capturedHello.Capabilities);
        Assert.True(capturedHello.Capabilities!.RequireE2ee);
        Assert.Empty(ctx.OutputWriter.StdoutText);
        Assert.Contains("dotrack mirror setup client -r", ctx.OutputWriter.StderrText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SetupClientCommand_PairsPinsPingsStoresApiTokenIdempotentlyAndSupportsForcePair()
    {
        var agentKeyPair = Ed25519DeviceCrypto.GenerateKeyPair();
        const string agentDeviceId = "dev-remote-agent-01";
        var createPairingCalls = 0;

        await using var mockServer = new LocalHttpMockServer(req =>
        {
            if (req.Path == "/healthz")
            {
                return MockHttpResponse.Json(200, """{"status":"ok","mode":"http","version":"0.1.0","onlineAgents":1}""");
            }

            if (req.Method == "POST" && req.Path == "/v1/pairings")
            {
                var callNum = Interlocked.Increment(ref createPairingCalls);
                return MockHttpResponse.Json(201, JsonSerializer.Serialize(new
                {
                    requestId = $"req_pair_{callNum}",
                    agentId = "node-a",
                    confirmCode = "654321",
                    claimSecret = $"claim_{callNum}",
                    status = "pending",
                    expiresAt = DateTimeOffset.UtcNow.AddMinutes(2).ToString("O"),
                }));
            }

            if (req.Method == "GET" && req.Path.StartsWith("/v1/pairings/req_pair_", StringComparison.Ordinal))
            {
                return MockHttpResponse.Json(200, JsonSerializer.Serialize(new
                {
                    requestId = req.Path["/v1/pairings/".Length..],
                    agentId = "node-a",
                    confirmCode = "654321",
                    status = "approved",
                    grantId = "grt_0123456789abcdef01234567",
                    agentDeviceId,
                    agentPublicKey = agentKeyPair.PublicKeyBase64Url,
                    agentFingerprint = agentKeyPair.Fingerprint,
                    expiresAt = DateTimeOffset.UtcNow.AddMinutes(2).ToString("O"),
                }));
            }

            return MockHttpResponse.Text(404, "not found");
        });

        var pingCalls = 0;
        var wsConnector = new FakeWebSocketConnector(async (_uri, ct) =>
        {
            Interlocked.Increment(ref pingCalls);
            var (clientWs, serverWs) = InMemoryWebSocket.CreatePair();
            _ = Task.Run(async () =>
            {
                await using var serverChannel = new MirrorWebSocketFrameChannel(serverWs);
                var pingFrame = await serverChannel.ReceiveFrameAsync(ct);
                if (pingFrame is not null && pingFrame.Value.Type == MirrorFrameType.Ping)
                {
                    var ping = pingFrame.Value.DecodeJsonPayload<PingPayload>();
                    await serverChannel.SendFrameAsync(
                        MirrorFrame.CreateJson(
                            MirrorFrameType.Pong,
                            0,
                            MirrorFrameFlags.Fin,
                            new PongPayload
                            {
                                AgentId = ping.AgentId,
                                AgentOnline = true,
                                Generation = 7,
                                RelayRttMs = 4,
                                ClientTsMs = ping.ClientTsMs,
                            }),
                        ct);
                    await serverChannel.CloseGracefullyAsync(WebSocketCloseStatus.NormalClosure, "ok", ct);
                }
            }, CancellationToken.None);

            await Task.CompletedTask;
            return new MirrorWebSocketFrameChannel(clientWs);
        });

        using var httpClient = new HttpClient();
        var relayHttpClient = new RelayHttpClient(httpClient);
        var identityStore = new DeviceIdentityStore();
        var trustStore = new TrustedDeviceStore();
        var profileStore = new MirrorProfileSettingsStore();
        var pairingService = new MirrorPairingService(relayHttpClient, identityStore, trustStore);
        var pingService = new MirrorPingService(wsConnector);

        const string secretApiToken = "api_super_secret_token_987654";

        // 1. First setup: pairs, pins agent public key, stores API token via stdin, runs PING, sets defaultE2ee=true
        var ctx1 = new FakeCommandContext(
            OutputFormat.Json,
            stdinText: secretApiToken + "\n",
            tempRoot: _tempRoot)
        {
            ActiveProfile = "work",
        };
        var cmd1 = new MirrorSetupClientCommand(relayHttpClient, identityStore, trustStore, profileStore, pairingService, pingService)
        {
            Relay = mockServer.BaseUri.ToString(),
            Target = "node-a",
            Label = "My Laptop",
            ApiTokenStdin = true,
            AllowCleartextFallback = true,
            PollInterval = TimeSpan.FromMilliseconds(15),
        };

        var exit1 = await cmd1.ExecuteAsync(ctx1);
        Assert.Equal(ExitCodes.Success, exit1);
        Assert.Equal(1, createPairingCalls);
        Assert.Equal(1, pingCalls);
        Assert.Contains("654321", ctx1.OutputWriter.StderrText, StringComparison.Ordinal);

        using (var doc = JsonDocument.Parse(ctx1.OutputWriter.StdoutText))
        {
            var root = doc.RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean());
            Assert.True(root.GetProperty("paired").GetBoolean());
            Assert.False(root.GetProperty("alreadyPaired").GetBoolean());
            Assert.True(root.GetProperty("pingOk").GetBoolean());
            Assert.True(root.GetProperty("defaultE2ee").GetBoolean());
            Assert.True(root.GetProperty("apiTokenStored").GetBoolean());
            Assert.Equal(agentKeyPair.Fingerprint, root.GetProperty("agentFingerprint").GetString());
        }

        // Verify API token is in ISecretStore and NOT in profile JSON
        Assert.Equal(secretApiToken, ctx1.Secrets.TryGetSecret(MirrorProtocolConstants.SecretStoreScope, MirrorSecretKeys.DefaultRelayApiTokenKey));
        var profilePath = MirrorProfileSettingsStore.GetProfileFilePath(ctx1.Paths.DataDirectory, "work");
        var profileJson = await File.ReadAllTextAsync(profilePath);
        Assert.DoesNotContain(secretApiToken, profileJson, StringComparison.Ordinal);

        var pinned = trustStore.TryGetPairedTarget(ctx1.Paths.DataDirectory, "node-a");
        Assert.NotNull(pinned);
        Assert.Equal(agentKeyPair.PublicKeyBase64Url, pinned!.AgentPublicKey);

        // 2. Second setup on same profile/relay/target skips redundant pairing idempotently, still runs PING
        var ctx2 = new FakeCommandContext(OutputFormat.Json, secretStore: ctx1.SecretStore, tempRoot: _tempRoot) { ActiveProfile = "work" };
        var cmd2 = new MirrorSetupClientCommand(relayHttpClient, identityStore, trustStore, profileStore, pairingService, pingService)
        {
            PollInterval = TimeSpan.FromMilliseconds(15),
        };
        var exit2 = await cmd2.ExecuteAsync(ctx2);
        Assert.Equal(ExitCodes.Success, exit2);
        Assert.Equal(1, createPairingCalls);
        Assert.Equal(2, pingCalls);
        using (var doc = JsonDocument.Parse(ctx2.OutputWriter.StdoutText))
        {
            Assert.False(doc.RootElement.GetProperty("paired").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("alreadyPaired").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("pingOk").GetBoolean());
        }

        // 3. --force-pair triggers a fresh pairing request
        var ctx3 = new FakeCommandContext(OutputFormat.Json, secretStore: ctx1.SecretStore, tempRoot: _tempRoot) { ActiveProfile = "work" };
        var cmd3 = new MirrorSetupClientCommand(relayHttpClient, identityStore, trustStore, profileStore, pairingService, pingService)
        {
            ForcePair = true,
            PollInterval = TimeSpan.FromMilliseconds(15),
        };
        var exit3 = await cmd3.ExecuteAsync(ctx3);
        Assert.Equal(ExitCodes.Success, exit3);
        Assert.Equal(2, createPairingCalls);
        Assert.Equal(3, pingCalls);
        using (var doc = JsonDocument.Parse(ctx3.OutputWriter.StdoutText))
        {
            Assert.True(doc.RootElement.GetProperty("paired").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("alreadyPaired").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("pingOk").GetBoolean());
        }
    }

    [Fact]
    public async Task SetupClientCommand_NoPairNoE2eeAndConflictingFlags_BehaveAsSpecified()
    {
        await using var mockServer = new LocalHttpMockServer(req =>
            req.Path == "/healthz"
                ? MockHttpResponse.Json(200, """{"status":"ok","mode":"http","version":"0.1.0","onlineAgents":0}""")
                : MockHttpResponse.Text(404, "not found"));

        using var httpClient = new HttpClient();
        var relayHttpClient = new RelayHttpClient(httpClient);
        var identityStore = new DeviceIdentityStore();
        var trustStore = new TrustedDeviceStore();
        var profileStore = new MirrorProfileSettingsStore();
        var pairingService = new MirrorPairingService(relayHttpClient, identityStore, trustStore);
        var pingService = new MirrorPingService(new FakeWebSocketConnector((_, _) => throw new InvalidOperationException("PING must not run with --no-pair")));

        var ctx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var cmd = new MirrorSetupClientCommand(relayHttpClient, identityStore, trustStore, profileStore, pairingService, pingService)
        {
            Relay = mockServer.BaseUri.ToString(),
            Target = "offline-node",
            NoE2ee = true,
            NoPair = true,
            AllowCleartextFallback = true,
        };

        var exitCode = await cmd.ExecuteAsync(ctx);
        Assert.Equal(ExitCodes.Success, exitCode);
        using (var doc = JsonDocument.Parse(ctx.OutputWriter.StdoutText))
        {
            var root = doc.RootElement;
            Assert.False(root.GetProperty("defaultE2ee").GetBoolean());
            Assert.False(root.GetProperty("paired").GetBoolean());
            Assert.True(root.GetProperty("pingSkipped").GetBoolean());
        }

        // Conflicting --e2ee and --no-e2ee throws CommandUsageException (exit 2)
        var conflictE2ee = new MirrorSetupClientCommand(relayHttpClient, identityStore, trustStore, profileStore, pairingService, pingService)
        {
            Relay = mockServer.BaseUri.ToString(),
            E2ee = true,
            NoE2ee = true,
        };
        await Assert.ThrowsAsync<CommandUsageException>(() => conflictE2ee.ExecuteAsync(ctx));

        // Conflicting --no-pair and --force-pair throws CommandUsageException (exit 2)
        var conflictPair = new MirrorSetupClientCommand(relayHttpClient, identityStore, trustStore, profileStore, pairingService, pingService)
        {
            Relay = mockServer.BaseUri.ToString(),
            NoPair = true,
            ForcePair = true,
        };
        await Assert.ThrowsAsync<CommandUsageException>(() => conflictPair.ExecuteAsync(ctx));
    }

    [Fact]
    public async Task ZeroArgAgentAndExecCommands_InheritProfileDefaultsDefaultE2eeAndOverrides()
    {
        var profileStore = new MirrorProfileSettingsStore();
        var identityStore = new DeviceIdentityStore();
        var trustStore = new TrustedDeviceStore();
        var agentWorkDir = Path.Combine(_tempRoot, "inherited-workdir");
        Directory.CreateDirectory(agentWorkDir);

        // 1. Zero-arg mirror agent inherits profile relay, agentId, workDir, tags, exposeTools, requireE2ee, authMode
        var agentCtx = new FakeCommandContext(OutputFormat.Text, tempRoot: _tempRoot) { ActiveProfile = "zero-agent" };
        profileStore.Save(agentCtx.Paths.DataDirectory, "zero-agent", new MirrorProfileSettings
        {
            RelayUrl = "http://127.0.0.1:9191",
            AgentId = "inherited-agent",
            WorkDir = agentWorkDir,
            Tags = ["edge", "arm64"],
            ExposeTools = ["dotnet"],
            RequireE2ee = true,
            AuthMode = "device",
            AllowCleartextSecretFallback = true,
        });

        AuthHelloPayload? capturedHello = null;
        var agentAuthed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var agentConnector = new FakeWebSocketConnector(async (uri, ct) =>
        {
            Assert.Equal("ws://127.0.0.1:9191/tunnel/v1", uri.ToString());
            var (clientWs, serverWs) = InMemoryWebSocket.CreatePair();
            _ = Task.Run(async () =>
            {
                await using var serverChannel = new MirrorWebSocketFrameChannel(serverWs);
                var hello = await serverChannel.ReceiveFrameAsync(ct);
                capturedHello = hello!.Value.DecodeJsonPayload<AuthHelloPayload>();
                await serverChannel.SendFrameAsync(
                    MirrorFrame.CreateJson(
                        MirrorFrameType.AuthChallenge,
                        0,
                        MirrorFrameFlags.Fin,
                        new AuthChallengePayload
                        {
                            ChallengeId = "tchl_abcdef0123456789abcdef01",
                            Nonce = "n1",
                            ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(30).ToString("O"),
                        }),
                    ct);
                _ = await serverChannel.ReceiveFrameAsync(ct);
                await serverChannel.SendFrameAsync(
                    MirrorFrame.CreateJson(
                        MirrorFrameType.AuthOk,
                        0,
                        MirrorFrameFlags.Fin,
                        new AuthOkPayload { AgentId = capturedHello.AgentId, Generation = 1, HeartbeatIntervalSec = 20, HeartbeatTimeoutSec = 10 }),
                    ct);
                agentAuthed.TrySetResult();
            }, CancellationToken.None);

            await Task.CompletedTask;
            return new MirrorWebSocketFrameChannel(clientWs);
        });

        using (var agentCts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            var agentCmd = new MirrorAgentCommand(
                new MirrorAgentRunner(agentConnector, trustStore: trustStore),
                new MirrorCredentialResolver(new FakeEnvironmentVariableProvider()),
                identityStore,
                new ToolCapabilityProber());

            var runTask = agentCmd.ExecuteAsync(agentCtx, agentCts.Token);
            await agentAuthed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            agentCts.Cancel();
            Assert.Equal(ExitCodes.Cancelled, await runTask);
        }

        Assert.NotNull(capturedHello);
        Assert.Equal("inherited-agent", capturedHello!.AgentId);
        Assert.Equal(agentWorkDir, capturedHello.WorkDir);
        Assert.Equal(["edge", "arm64"], capturedHello.Tags);
        Assert.True(capturedHello.Capabilities!.RequireE2ee);

        // 2. Zero-arg mirror exec inherits relayUrl, defaultTarget, and defaultE2ee=true; --no-e2ee & --detach override cleanly
        var execCtxBase = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot) { ActiveProfile = "zero-client" };
        profileStore.Save(execCtxBase.Paths.DataDirectory, "zero-client", new MirrorProfileSettings
        {
            RelayUrl = "http://127.0.0.1:9292",
            DefaultTarget = "inherited-agent",
            DefaultE2ee = true,
            AllowCleartextSecretFallback = true,
        });

        var agentKeyPair = Ed25519DeviceCrypto.GenerateKeyPair();
        var clientIdentity = identityStore.EnsureInitialized(
            execCtxBase.Paths.DataDirectory,
            execCtxBase.Secrets,
            new DeviceInitOptions { AllowCleartextFallback = true }).Identity;
        trustStore.SavePairedTarget(
            execCtxBase.Paths.DataDirectory,
            new PairedTargetRecord
            {
                AgentId = "inherited-agent",
                RelayUrl = "http://127.0.0.1:9292",
                GrantId = "grt_abcdef0123456789abcdef01",
                ClientDeviceId = clientIdentity.DeviceId,
                DeviceFingerprint = clientIdentity.Fingerprint,
                AgentDeviceId = "dev-inherited-agent",
                AgentPublicKey = agentKeyPair.PublicKeyBase64Url,
                AgentFingerprint = agentKeyPair.Fingerprint,
                PairedAt = DateTimeOffset.UtcNow.ToString("O"),
            });
        execCtxBase.Secrets.SetSecret(
            MirrorProtocolConstants.SecretStoreScope,
            MirrorSecretKeys.DeviceGrantTokenPrefix + "inherited-agent",
            "mdt_cached_grant_token_for_exec_test");

        var observedOpens = new List<ExecOpenPayload>();
        var execConnector = new FakeWebSocketConnector(async (uri, ct) =>
        {
            Assert.Equal("ws://127.0.0.1:9292/exec/v1?agent=inherited-agent", uri.ToString());
            var (clientWs, serverWs) = InMemoryWebSocket.CreatePair();
            _ = Task.Run(async () =>
            {
                await using var serverChannel = new MirrorWebSocketFrameChannel(serverWs);
                var openFrame = await serverChannel.ReceiveFrameAsync(ct);
                var open = openFrame!.Value.DecodeJsonPayload<ExecOpenPayload>();
                lock (observedOpens)
                {
                    observedOpens.Add(open);
                }

                E2eeHandshakePayload? agentE2ee = null;
                MirrorE2eeSession? agentE2eeSession = null;
                if (open.E2ee is not null)
                {
                    var agentEphemeral = MirrorE2eeSession.GenerateEphemeralKeyPair();
                    agentE2eeSession = MirrorE2eeSession.CreateForAgent(open.RequestId, agentEphemeral, open.E2ee);
                    agentE2ee = MirrorE2eeSession.SignAgentHandshake(
                        open.RequestId,
                        open.AgentId,
                        "dev-inherited-agent",
                        agentKeyPair.PublicKeyBase64Url,
                        agentKeyPair.SeedBase64Url,
                        open.E2ee.EphemeralPublicKey,
                        agentEphemeral.PublicKeyBase64Url);
                }

                await serverChannel.SendFrameAsync(
                    MirrorFrame.CreateJson(
                        MirrorFrameType.ExecStarted,
                        1,
                        MirrorFrameFlags.Fin,
                        new ExecStartedPayload
                        {
                            RequestId = open.RequestId,
                            Pid = 4242,
                            GrantId = "grt_abcdef0123456789abcdef01",
                            E2ee = agentE2ee,
                            JobId = open.Detach == true ? "job_0123456789abcdef" : null,
                        }),
                    ct);

                if (open.Detach != true)
                {
                    var stdoutBytes = Encoding.UTF8.GetBytes("hello-from-default-e2ee\n");
                    if (agentE2eeSession is not null)
                    {
                        await serverChannel.SendFrameAsync(
                            agentE2eeSession.EncryptFrame(MirrorFrameType.StdoutData, 1, stdoutBytes, true),
                            ct);
                    }
                    else
                    {
                        await serverChannel.SendFrameAsync(
                            MirrorFrame.CreateBinary(MirrorFrameType.StdoutData, 1, stdoutBytes, true),
                            ct);
                    }
                }

                await serverChannel.SendFrameAsync(
                    MirrorFrame.CreateJson(
                        MirrorFrameType.ExecExit,
                        1,
                        MirrorFrameFlags.Fin,
                        new ExecExitPayload
                        {
                            RequestId = open.RequestId,
                            ExitCode = 0,
                            DurationMs = 5,
                        }),
                    ct);
            }, CancellationToken.None);

            await Task.CompletedTask;
            return new MirrorWebSocketFrameChannel(clientWs);
        });

        using var httpClient = new HttpClient();
        var execRunner = new MirrorExecRunner(execConnector, new RelayHttpClient(httpClient));
        var credResolver = new MirrorCredentialResolver(new FakeEnvironmentVariableProvider());

        // 2a. Zero flags -> inherits relayUrl, defaultTarget, and defaultE2ee=true!
        var ctxDefaultE2ee = new FakeCommandContext(OutputFormat.Json, secretStore: execCtxBase.SecretStore, tempRoot: _tempRoot, isInputRedirected: false)
        {
            ActiveProfile = "zero-client",
            UnmatchedTokens = ["--", "echo", "hi"],
        };
        var execDefaultCmd = new MirrorExecCommand(execRunner, credResolver, identityStore, trustStore);
        Assert.Equal(ExitCodes.Success, await execDefaultCmd.ExecuteAsync(ctxDefaultE2ee));
        Assert.NotNull(observedOpens[^1].E2ee);
        using (var doc = JsonDocument.Parse(ctxDefaultE2ee.OutputWriter.StdoutText))
        {
            Assert.Equal("hello-from-default-e2ee\n", doc.RootElement.GetProperty("stdout").GetString());
        }

        // 2b. --no-e2ee disables defaultE2ee for a single execution
        var ctxNoE2ee = new FakeCommandContext(OutputFormat.Json, secretStore: execCtxBase.SecretStore, tempRoot: _tempRoot, isInputRedirected: false)
        {
            ActiveProfile = "zero-client",
            UnmatchedTokens = ["--", "echo", "plain"],
        };
        var execNoE2eeCmd = new MirrorExecCommand(execRunner, credResolver, identityStore, trustStore) { NoE2ee = true };
        Assert.Equal(ExitCodes.Success, await execNoE2eeCmd.ExecuteAsync(ctxNoE2ee));
        Assert.Null(observedOpens[^1].E2ee);

        // 2c. --detach does not conflict with profile defaultE2ee=true (automatically disables E2EE)
        var ctxDetach = new FakeCommandContext(OutputFormat.Json, secretStore: execCtxBase.SecretStore, tempRoot: _tempRoot, isInputRedirected: false)
        {
            ActiveProfile = "zero-client",
            UnmatchedTokens = ["--", "sleep", "5"],
        };
        var execDetachCmd = new MirrorExecCommand(execRunner, credResolver, identityStore, trustStore) { Detach = true };
        Assert.Equal(ExitCodes.Success, await execDetachCmd.ExecuteAsync(ctxDetach));
        Assert.True(observedOpens[^1].Detach);
        Assert.Null(observedOpens[^1].E2ee);

        // 2d. Explicit --e2ee + --detach still throws CommandUsageException (exit 2)
        var execConflictDetach = new MirrorExecCommand(execRunner, credResolver, identityStore, trustStore) { E2ee = true, Detach = true };
        await Assert.ThrowsAsync<CommandUsageException>(() => execConflictDetach.ExecuteAsync(ctxDetach));

        // 2e. Explicit --e2ee + --no-e2ee throws CommandUsageException (exit 2)
        var execConflictNoE2ee = new MirrorExecCommand(execRunner, credResolver, identityStore, trustStore) { E2ee = true, NoE2ee = true };
        await Assert.ThrowsAsync<CommandUsageException>(() => execConflictNoE2ee.ExecuteAsync(ctxNoE2ee));
    }

    [Fact]
    public async Task SetupClient_WhenEnvironmentVariableShadowsProfile_EmitsConfigShadowedWarnings_AndBundledHostConfigDoesNot()
    {
        var profileStore = new MirrorProfileSettingsStore();
        var identityStore = new DeviceIdentityStore();
        var trustStore = new TrustedDeviceStore();
        using var httpClient = new HttpClient();
        var relayHttp = new RelayHttpClient(httpClient);
        var pairingService = new MirrorPairingService(relayHttp, identityStore, trustStore);
        var pingService = new MirrorPingService(new FakeWebSocketConnector((_, _) => throw new InvalidOperationException("Not called")));

        // 1. Host IConfiguration (e.g. BundledDefault or legacy config.json) MUST NOT produce false config_shadowed warnings
        var hostOnlyCtx = new FakeCommandContext(
            OutputFormat.Json,
            configValues: new Dictionary<string, string?>
            {
                [MirrorConfigurationKeys.DefaultTarget] = "OLD-HOST-01",
                [MirrorConfigurationKeys.RelayUrl] = "https://bundled-relay.example.com",
            },
            tempRoot: _tempRoot)
        {
            ActiveProfile = "shadow-clean",
        };

        var hostOnlyCmd = new MirrorSetupClientCommand(relayHttp, identityStore, trustStore, profileStore, pairingService, pingService)
        {
            Relay = "https://new-relay.example.com",
            Target = "NEW-HOST-02",
            NoPair = true,
            SkipProbe = true,
        };

        Assert.Equal(ExitCodes.Success, await hostOnlyCmd.ExecuteAsync(hostOnlyCtx));
        Assert.DoesNotContain("[mirror:config_shadowed]", hostOnlyCtx.OutputWriter.StderrText, StringComparison.Ordinal);
        using (var cleanDoc = JsonDocument.Parse(hostOnlyCtx.OutputWriter.StdoutText))
        {
            Assert.Empty(cleanDoc.RootElement.GetProperty("warnings").EnumerateArray());
        }

        // 2. Explicit DOTRACK_MIRROR__* environment variables DO shadow profile and emit config_shadowed warnings
        var envShadowCtx = new FakeCommandContext(
            OutputFormat.Json,
            tempRoot: _tempRoot,
            envProvider: new FakeEnvironmentVariableProvider(new Dictionary<string, string?>
            {
                [MirrorSettings.GetEnvironmentVariableName(MirrorConfigurationKeys.DefaultTarget)] = "ENV-HOST-01",
                [MirrorSettings.GetEnvironmentVariableName(MirrorConfigurationKeys.RelayUrl)] = "https://env-relay.example.com",
            }))
        {
            ActiveProfile = "shadow-env",
        };

        var envShadowCmd = new MirrorSetupClientCommand(relayHttp, identityStore, trustStore, profileStore, pairingService, pingService)
        {
            Relay = "https://new-relay.example.com",
            Target = "NEW-HOST-02",
            NoPair = true,
            SkipProbe = true,
        };

        Assert.Equal(ExitCodes.Success, await envShadowCmd.ExecuteAsync(envShadowCtx));
        Assert.Contains("[mirror:config_shadowed]", envShadowCtx.OutputWriter.StderrText, StringComparison.Ordinal);
        Assert.Contains("DOTRACK_MIRROR__DEFAULTTARGET", envShadowCtx.OutputWriter.StderrText, StringComparison.Ordinal);
        Assert.Contains("DOTRACK_MIRROR__RELAYURL", envShadowCtx.OutputWriter.StderrText, StringComparison.Ordinal);

        using var doc = JsonDocument.Parse(envShadowCtx.OutputWriter.StdoutText);
        var warnings = doc.RootElement.GetProperty("warnings").EnumerateArray().Select(static e => e.GetString()).ToArray();
        Assert.Equal(2, warnings.Length);
        Assert.Contains(warnings, static w => w is not null && w.Contains("ENV-HOST-01", StringComparison.Ordinal) && w.Contains("NEW-HOST-02", StringComparison.Ordinal));
        Assert.Contains(warnings, static w => w is not null && w.Contains("https://env-relay.example.com", StringComparison.Ordinal));
    }

    [Fact]
    public void FormatTargetErrorMessage_IncludesAgentIdForGenericOfflineMessage()
    {
        var formatted = MirrorErrorCodes.FormatTargetErrorMessage(
            MirrorErrorCodes.AgentOffline,
            "Target agent is not connected",
            "workstation-01");
        Assert.Equal("Target agent 'workstation-01' is not connected.", formatted);

        var alreadyNamed = MirrorErrorCodes.FormatTargetErrorMessage(
            MirrorErrorCodes.AgentOffline,
            "Target agent 'workstation-01' disconnected",
            "workstation-01");
        Assert.Equal("Target agent 'workstation-01' disconnected", alreadyNamed);

        var customReason = MirrorErrorCodes.FormatTargetErrorMessage(
            MirrorErrorCodes.AgentOffline,
            "Target agent is offline",
            "build-01");
        Assert.Equal("Target agent is offline (target: 'build-01').", customReason);
    }
}
