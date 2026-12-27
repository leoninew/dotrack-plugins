using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Plugin.Mirror.Agent;
using Dotrack.Plugin.Mirror.Commands;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.ControlPlane;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Policy;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Relay;
using Dotrack.Plugin.Mirror.Security;
using Dotrack.Plugin.Mirror.Service;
using Dotrack.Plugin.Mirror.Tests.TestHelpers;
using Dotrack.Plugin.Mirror.Workspace;
using Dotrack.Plugin.Mirror.Transfer;
using Xunit;

namespace Dotrack.Plugin.Mirror.Tests;

public sealed class MultihostJoinTokenControlPlaneTests : IDisposable
{
    private readonly string _tempRoot;

    public MultihostJoinTokenControlPlaneTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "dotrack-mirror-p2-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public async Task MirrorJoinCommand_SupportsPositionalStdinEnvAliasNoDefault_AndFailsClosedOnFingerprintMismatch()
    {
        var agentKey = Ed25519DeviceCrypto.GenerateKeyPair();
        var agentDeviceId = "dev-agent-join-01";
        var joinCode = JoinCodeCrypto.Generate();

        using var mockRelay = new InMemoryHttpMessageHandler(req =>
        {
            if (req.Path == "/healthz")
            {
                return MockHttpResponse.Json(200, """{"status":"ok","mode":"http","version":"0.1.0","onlineAgents":1}""");
            }

            if (req.Method == "POST" && req.Path == "/v1/pairings")
            {
                return MockHttpResponse.Json(201, """{"requestId":"pair_01","agentId":"gpu-box","confirmCode":"123456","claimSecret":"claim-01","status":"pending","expiresAt":"2099-01-01T00:00:00Z"}""");
            }

            if (req.Method == "GET" && req.Path == "/v1/pairings/pair_01")
            {
                var body = JsonSerializer.Serialize(new
                {
                    requestId = "pair_01",
                    agentId = "gpu-box",
                    confirmCode = "123456",
                    status = "approved",
                    grantId = "grt_0123456789abcdef01234567",
                    agentDeviceId,
                    agentPublicKey = agentKey.PublicKeyBase64Url,
                    agentFingerprint = agentKey.Fingerprint,
                    expiresAt = "2099-01-01T00:00:00Z",
                });
                return MockHttpResponse.Json(200, body);
            }

            return MockHttpResponse.Text(404, "not found");
        });

        using var httpClient = mockRelay.CreateHttpClient();
        var relayHttp = new RelayHttpClient(httpClient);
        var identityStore = new DeviceIdentityStore();
        var trustStore = new TrustedDeviceStore();
        var profileStore = new MirrorProfileSettingsStore();
        var pairingService = new MirrorPairingService(relayHttp, identityStore, trustStore);
        var pingService = new MirrorPingService(CreatePongConnector());

        // 1. Fail-closed on mismatched fingerprint: MUST return 255 with agent_identity_mismatch and write NOTHING to paired-targets.json
        var mismatchedRoot = Path.Combine(_tempRoot, "mismatch");
        var wrongFingerprint = agentKey.Fingerprint[0] == 'a' ? "b" + agentKey.Fingerprint[1..] : "a" + agentKey.Fingerprint[1..];
        var tamperedToken = JoinTokenCodec.Encode(mockRelay.BaseUri.ToString(), "gpu-box", joinCode, wrongFingerprint);

        var mismatchCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: mismatchedRoot);
        var mismatchCmd = new MirrorJoinCommand(relayHttp, identityStore, trustStore, profileStore, pairingService, pingService, mismatchCtx.EnvironmentProvider)
        {
            Token = tamperedToken,
            Alias = "gpu",
        };
        var mismatchExit = await mismatchCmd.ExecuteAsync(mismatchCtx);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, mismatchExit);
        Assert.Contains(MirrorErrorCodes.AgentIdentityMismatch, mismatchCtx.OutputWriter.StderrText, StringComparison.Ordinal);
        Assert.Empty(trustStore.ListPairedTargets(mismatchCtx.Paths.DataDirectory));
        using (var mismatchJson = JsonDocument.Parse(mismatchCtx.OutputWriter.StdoutText))
        {
            Assert.Equal(1, mismatchJson.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.False(mismatchJson.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(MirrorErrorCodes.AgentIdentityMismatch, mismatchJson.RootElement.GetProperty("errorCode").GetString());
        }

        // 2. Valid positional join token with matching fingerprint + --as gpu + --tag build,gpu
        var validToken = JoinTokenCodec.Encode(mockRelay.BaseUri.ToString(), "gpu-box", joinCode, agentKey.Fingerprint);
        var joinCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot) { ActiveProfile = "work" };
        var joinCmd = new MirrorJoinCommand(relayHttp, identityStore, trustStore, profileStore, pairingService, pingService, joinCtx.EnvironmentProvider)
        {
            Token = validToken,
            Alias = "gpu",
            Tags = ["build,gpu"],
        };
        Assert.Equal(ExitCodes.Success, await joinCmd.ExecuteAsync(joinCtx));
        using (var joinDoc = JsonDocument.Parse(joinCtx.OutputWriter.StdoutText))
        {
            Assert.Equal(1, joinDoc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.True(joinDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("gpu-box", joinDoc.RootElement.GetProperty("agentId").GetString());
            Assert.Equal("gpu", joinDoc.RootElement.GetProperty("alias").GetString());
            Assert.Equal(agentKey.Fingerprint, joinDoc.RootElement.GetProperty("agentFingerprint").GetString());
            Assert.True(joinDoc.RootElement.GetProperty("defaultTargetUpdated").GetBoolean());
            Assert.True(joinDoc.RootElement.GetProperty("defaultE2ee").GetBoolean());
            Assert.True(joinDoc.RootElement.GetProperty("pingOk").GetBoolean());
        }

        var savedTarget = trustStore.ResolvePairedTarget(joinCtx.Paths.DataDirectory, "gpu");
        Assert.NotNull(savedTarget);
        Assert.Equal("gpu-box", savedTarget.AgentId);
        Assert.Equal("gpu", savedTarget.Alias);
        Assert.Equal(["build", "gpu"], savedTarget.Tags);

        var savedProfile = profileStore.Load(joinCtx.Paths.DataDirectory, "work");
        Assert.Equal("gpu-box", savedProfile.DefaultTarget);
        Assert.Equal(mockRelay.BaseUri.ToString().TrimEnd('/'), savedProfile.RelayUrl);
        Assert.True(savedProfile.DefaultE2ee);

        // 3. Stdin token ("-") with --no-default and --no-e2ee
        var stdinRoot = Path.Combine(_tempRoot, "stdin");
        var stdinCtx = new FakeCommandContext(OutputFormat.Json, stdinText: validToken + "\n", tempRoot: stdinRoot);
        profileStore.Save(stdinCtx.Paths.DataDirectory, "default", new MirrorProfileSettings { DefaultTarget = "keep-me", RelayUrl = "https://keep.example" });
        var stdinCmd = new MirrorJoinCommand(relayHttp, identityStore, trustStore, profileStore, pairingService, pingService, stdinCtx.EnvironmentProvider)
        {
            Token = "-",
            NoDefault = true,
            NoE2ee = true,
            SkipProbe = true,
        };
        Assert.Equal(ExitCodes.Success, await stdinCmd.ExecuteAsync(stdinCtx));
        var stdinProfile = profileStore.Load(stdinCtx.Paths.DataDirectory, "default");
        Assert.Equal("keep-me", stdinProfile.DefaultTarget);
        Assert.False(stdinProfile.DefaultE2ee);

        // 4. Environment variable fallback (DOTRACK_MIRROR_JOIN_TOKEN)
        var envRoot = Path.Combine(_tempRoot, "env");
        var envProvider = new FakeEnvironmentVariableProvider(new Dictionary<string, string?>
        {
            [MirrorSecretKeys.EnvJoinToken] = validToken,
        });
        var envCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: envRoot, envProvider: envProvider);
        var envCmd = new MirrorJoinCommand(relayHttp, identityStore, trustStore, profileStore, pairingService, pingService, envProvider)
        {
            SkipProbe = true,
        };
        Assert.Equal(ExitCodes.Success, await envCmd.ExecuteAsync(envCtx));
        Assert.NotNull(trustStore.TryGetPairedTarget(envCtx.Paths.DataDirectory, "gpu-box"));
    }

    [Fact]
    public async Task MirrorUpCommand_WhenSameAgentAlreadyAlive_ReusesTunnelAndIssuesFresh15MinJoinToken()
    {
        var runtimeStore = new AgentRuntimeStateStore(isPidAlive: static pid => pid == 4242);
        var controlStore = new AgentControlCommandStore();
        var trustStore = new TrustedDeviceStore();
        var joinCodeStore = new JoinCodeStore();
        var identityStore = new DeviceIdentityStore();
        var profileStore = new MirrorProfileSettingsStore();
        var controlPlane = new AgentControlPlane(runtimeStore, controlStore, trustStore, joinCodeStore);
        var serviceManager = new AgentServiceManager(new SystemServiceProcessRunner(), new SystemServicePlatformProvider(new FakeEnvironmentVariableProvider()), controlPlane);

        var ctx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var identity = identityStore.EnsureInitialized(ctx.Paths.DataDirectory, ctx.Secrets, new DeviceInitOptions { AllowCleartextFallback = true }).Identity;

        runtimeStore.Write(ctx.Paths.DataDirectory, new AgentRuntimeState
        {
            Pid = 4242,
            AgentId = "dev-workstation",
            AgentDeviceId = identity.DeviceId,
            AgentFingerprint = identity.Fingerprint,
            RelayUrl = "https://relay.example.com",
            State = "connected",
            Generation = 7,
            StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5).ToString("O"),
            ConnectedAt = DateTimeOffset.UtcNow.AddMinutes(-5).ToString("O"),
        });

        var connectCalls = 0;
        var agentRunner = new MirrorAgentRunner(
            new FakeWebSocketConnector((_, _) =>
            {
                Interlocked.Increment(ref connectCalls);
                throw new InvalidOperationException("Tunnel must not be hijacked when already running.");
            }),
            trustStore: trustStore,
            joinCodeStore: joinCodeStore,
            runtimeStateStore: runtimeStore,
            controlCommandStore: controlStore);

        using var httpClient = new HttpClient();
        var cmd = new MirrorUpCommand(
            new RelayHttpClient(httpClient),
            identityStore,
            profileStore,
            agentRunner,
            new ToolCapabilityProber(),
            controlPlane,
            runtimeStore,
            serviceManager,
            joinCodeStore,
            new MirrorWorkspaceResolver(new FakePlatformProvider(Path.Combine(_tempRoot, "fake-home"))))
        {
            AgentId = "dev-workstation",
        };

        Assert.Equal(ExitCodes.Success, await cmd.ExecuteAsync(ctx));
        Assert.Equal(0, connectCalls);

        using var doc = JsonDocument.Parse(ctx.OutputWriter.StdoutText);
        Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.True(doc.RootElement.GetProperty("alreadyRunning").GetBoolean());
        Assert.Equal(MirrorUpCommand.ResolveCurrentPluginVersion(), doc.RootElement.GetProperty("version").GetString());
        Assert.Equal(4242, doc.RootElement.GetProperty("pid").GetInt32());
        Assert.Equal(7, doc.RootElement.GetProperty("generation").GetInt64());
        var token = doc.RootElement.GetProperty("joinToken").GetString();
        Assert.NotNull(token);
        Assert.True(JoinTokenCodec.TryParse(token, out var parsed, out _));
        Assert.Equal("dev-workstation", parsed!.AgentId);
        Assert.Equal("https://relay.example.com", parsed.RelayUrl);
        Assert.Equal(identity.Fingerprint, parsed.AgentFingerprint);

        // Text output must include plugin version and omit the redundant 'Join Token :' line above 'dotrack mirror join ...'
        var textCtx = new FakeCommandContext(OutputFormat.Text, secretStore: ctx.SecretStore, tempRoot: _tempRoot);
        Assert.Equal(ExitCodes.Success, await cmd.ExecuteAsync(textCtx));
        Assert.Contains($"(v{MirrorUpCommand.ResolveCurrentPluginVersion()})", textCtx.OutputWriter.StdoutText, StringComparison.Ordinal);
        Assert.DoesNotContain("Join Token", textCtx.OutputWriter.StdoutText, StringComparison.Ordinal);
        Assert.Contains("dotrack mirror join dmj1_", textCtx.OutputWriter.StdoutText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MirrorUpCommand_ForegroundHotkeysViaCommandStreams_AndSilentEofKeepsTunnelAlive()
    {
        var runtimeStore = new AgentRuntimeStateStore(isPidAlive: static _ => true);
        var controlStore = new AgentControlCommandStore();
        var trustStore = new TrustedDeviceStore();
        var joinCodeStore = new JoinCodeStore();
        var identityStore = new DeviceIdentityStore();
        var profileStore = new MirrorProfileSettingsStore();
        var controlPlane = new AgentControlPlane(runtimeStore, controlStore, trustStore, joinCodeStore);
        var serviceManager = new AgentServiceManager(new SystemServiceProcessRunner(), new SystemServicePlatformProvider(new FakeEnvironmentVariableProvider()), controlPlane);

        using var httpClient = new HttpClient();

        // 1. Hotkeys i -> s -> q through context.Streams.StandardInput (zero static Console)
        var connectedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var agentRunner = new MirrorAgentRunner(
            CreateTunnelConnector(onConnected: () => connectedTcs.TrySetResult()),
            trustStore: trustStore,
            joinCodeStore: joinCodeStore,
            runtimeStateStore: runtimeStore,
            controlCommandStore: controlStore);

        var hotkeyCtx = new FakeCommandContext(OutputFormat.Text, stdinText: "i\ns\nq\n", tempRoot: Path.Combine(_tempRoot, "hotkeys"));
        var upCmd = new MirrorUpCommand(
            new RelayHttpClient(httpClient),
            identityStore,
            profileStore,
            agentRunner,
            new ToolCapabilityProber(),
            controlPlane,
            runtimeStore,
            serviceManager,
            joinCodeStore,
            new MirrorWorkspaceResolver(new FakePlatformProvider(Path.Combine(_tempRoot, "fake-home"))))
        {
            Relay = "http://127.0.0.1:18080",
            AgentId = "hotkey-box",
            WorkDir = _tempRoot,
            SkipProbe = true,
            AllowCleartextFallback = true,
        };

        var exitCode = await upCmd.ExecuteAsync(hotkeyCtx);
        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Contains($"(v{MirrorUpCommand.ResolveCurrentPluginVersion()})", hotkeyCtx.OutputWriter.StderrText, StringComparison.Ordinal);
        Assert.DoesNotContain("Join Token :", hotkeyCtx.OutputWriter.StderrText, StringComparison.Ordinal);
        Assert.Contains("[mirror:invite] New join token", hotkeyCtx.OutputWriter.StderrText, StringComparison.Ordinal);
        Assert.Contains("[mirror:status] agentId=hotkey-box", hotkeyCtx.OutputWriter.StderrText, StringComparison.Ordinal);
        Assert.Contains($"version={MirrorUpCommand.ResolveCurrentPluginVersion()}", hotkeyCtx.OutputWriter.StderrText, StringComparison.Ordinal);
        Assert.Contains("Stopping mirror agent gracefully", hotkeyCtx.OutputWriter.StderrText, StringComparison.Ordinal);

        // 2. Empty stdin EOF MUST exit hotkey loop silently without killing the tunnel
        var eofConnectedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var eofRunner = new MirrorAgentRunner(
            CreateTunnelConnector(onConnected: () => eofConnectedTcs.TrySetResult()),
            trustStore: trustStore,
            joinCodeStore: joinCodeStore,
            runtimeStateStore: runtimeStore,
            controlCommandStore: controlStore);

        var eofCtx = new FakeCommandContext(OutputFormat.Text, stdinText: string.Empty, tempRoot: Path.Combine(_tempRoot, "eof"));
        var eofCmd = new MirrorUpCommand(
            new RelayHttpClient(httpClient),
            identityStore,
            profileStore,
            eofRunner,
            new ToolCapabilityProber(),
            controlPlane,
            runtimeStore,
            serviceManager,
            joinCodeStore,
            new MirrorWorkspaceResolver(new FakePlatformProvider(Path.Combine(_tempRoot, "fake-home"))))
        {
            Relay = "http://127.0.0.1:18080",
            AgentId = "eof-box",
            WorkDir = _tempRoot,
            SkipProbe = true,
            AllowCleartextFallback = true,
        };

        using var cts = new CancellationTokenSource();
        var runTask = eofCmd.ExecuteAsync(eofCtx, cts.Token);
        await eofConnectedTcs.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await Task.Delay(200);
        Assert.False(runTask.IsCompleted, "EOF on stdin must not prematurely terminate the running agent tunnel.");

        await cts.CancelAsync();
        var eofExit = await runTask.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(ExitCodes.Cancelled, eofExit);
    }

    [Fact]
    public async Task MultiHostInventory_SupportsAliasesPerHostRelayRouting_HostsUseRenameRemoveAndCp()
    {
        var trustStore = new TrustedDeviceStore();
        var profileStore = new MirrorProfileSettingsStore();
        var identityStore = new DeviceIdentityStore();
        var pingUris = new List<Uri>();

        var pingConnector = new FakeWebSocketConnector((uri, ct) =>
        {
            lock (pingUris)
            {
                pingUris.Add(uri);
            }

            var (clientWs, serverWs) = InMemoryWebSocket.CreatePair();
            _ = Task.Run(async () =>
            {
                await using var server = new MirrorWebSocketFrameChannel(serverWs);
                var ping = await server.ReceiveFrameAsync(ct);
                if (ping is not null && ping.Value.Type == MirrorFrameType.Ping)
                {
                    var req = ping.Value.DecodeJsonPayload<PingPayload>();
                    await server.SendFrameAsync(
                        MirrorFrame.CreateJson(MirrorFrameType.Pong, 0, MirrorFrameFlags.Fin, new PongPayload
                        {
                            AgentId = req.AgentId,
                            ClientTsMs = req.ClientTsMs,
                            RelayRttMs = 4,
                            AgentOnline = true,
                            Generation = 1,
                        }),
                        ct);
                    await server.CloseGracefullyAsync(WebSocketCloseStatus.NormalClosure, "ok", ct);
                }
            }, CancellationToken.None);
            return Task.FromResult(new MirrorWebSocketFrameChannel(clientWs));
        });

        var pingService = new MirrorPingService(pingConnector);
        var clientControlPlane = new ClientControlPlane(trustStore, profileStore, pingService);

        var seedCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var dataDir = seedCtx.Paths.DataDirectory;

        // Pair 2 hosts across 2 distinct relays
        var keyA = Ed25519DeviceCrypto.GenerateKeyPair();
        var keyB = Ed25519DeviceCrypto.GenerateKeyPair();
        trustStore.SavePairedTarget(dataDir, new PairedTargetRecord
        {
            AgentId = "agent-gpu-01",
            Alias = "gpu",
            RelayUrl = "http://relay-a.local:18080",
            GrantId = "grt_aaaaaaaaaaaaaaaaaaaaaaaa",
            ClientDeviceId = "dev-client-01",
            DeviceFingerprint = "1111111111111111",
            AgentDeviceId = "dev-agent-a",
            AgentPublicKey = keyA.PublicKeyBase64Url,
            AgentFingerprint = keyA.Fingerprint,
            Tags = ["gpu", "linux"],
            PairedAt = DateTimeOffset.UtcNow.ToString("O"),
        });
        trustStore.SavePairedTarget(dataDir, new PairedTargetRecord
        {
            AgentId = "agent-win-02",
            Alias = "win",
            RelayUrl = "http://relay-b.local:19090",
            GrantId = "grt_bbbbbbbbbbbbbbbbbbbbbbbb",
            ClientDeviceId = "dev-client-01",
            DeviceFingerprint = "1111111111111111",
            AgentDeviceId = "dev-agent-b",
            AgentPublicKey = keyB.PublicKeyBase64Url,
            AgentFingerprint = keyB.Fingerprint,
            Tags = ["windows"],
            PairedAt = DateTimeOffset.UtcNow.ToString("O"),
        });

        profileStore.Save(dataDir, "default", new MirrorProfileSettings
        {
            DefaultTarget = "agent-gpu-01",
            RelayUrl = "http://relay-a.local:18080",
            DefaultE2ee = false,
        });

        // 1. mirror hosts --probe --output json
        var hostsCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var hostsCmd = new MirrorHostsCommand(clientControlPlane, profileStore) { Probe = true };
        Assert.Equal(ExitCodes.Success, await hostsCmd.ExecuteAsync(hostsCtx));
        using (var hostsDoc = JsonDocument.Parse(hostsCtx.OutputWriter.StdoutText))
        {
            Assert.Equal(1, hostsDoc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal(2, hostsDoc.RootElement.GetProperty("count").GetInt32());
            var arr = hostsDoc.RootElement.GetProperty("hosts").EnumerateArray().ToArray();
            var gpuHost = arr.Single(static h => h.GetProperty("alias").GetString() == "gpu");
            var winHost = arr.Single(static h => h.GetProperty("alias").GetString() == "win");
            Assert.True(gpuHost.GetProperty("isDefault").GetBoolean());
            Assert.False(winHost.GetProperty("isDefault").GetBoolean());
            Assert.True(gpuHost.GetProperty("online").GetBoolean());
            Assert.True(winHost.GetProperty("online").GetBoolean());
        }

        // Verify probe routed each host to its own relay URL
        Assert.Contains(pingUris, static u => u.Host == "relay-a.local" && u.Port == 18080 && u.Query.Contains("agent=agent-gpu-01", StringComparison.Ordinal));
        Assert.Contains(pingUris, static u => u.Host == "relay-b.local" && u.Port == 19090 && u.Query.Contains("agent=agent-win-02", StringComparison.Ordinal));

        // 2. mirror hosts --tag windows filters accurately
        var tagCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var tagCmd = new MirrorHostsCommand(clientControlPlane, profileStore) { Tag = "windows" };
        Assert.Equal(ExitCodes.Success, await tagCmd.ExecuteAsync(tagCtx));
        using (var tagDoc = JsonDocument.Parse(tagCtx.OutputWriter.StdoutText))
        {
            Assert.Equal(1, tagDoc.RootElement.GetProperty("count").GetInt32());
            Assert.Equal("win", tagDoc.RootElement.GetProperty("hosts")[0].GetProperty("alias").GetString());
        }

        // 3. mirror use win switches default target and relayUrl
        var useCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var useCmd = new MirrorUseCommand(clientControlPlane) { Selector = "win" };
        Assert.Equal(ExitCodes.Success, await useCmd.ExecuteAsync(useCtx));
        var afterUseProfile = profileStore.Load(dataDir, "default");
        Assert.Equal("agent-win-02", afterUseProfile.DefaultTarget);
        Assert.Equal("http://relay-b.local:19090", afterUseProfile.RelayUrl);

        // 4. mirror ping -t gpu routes to relay-a even though profile default is now relay-b!
        pingUris.Clear();
        var pingAliasCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var pingCmd = new MirrorPingCommand(pingService, trustStore) { TargetOption = "gpu" };
        Assert.Equal(ExitCodes.Success, await pingCmd.ExecuteAsync(pingAliasCtx));
        Assert.Single(pingUris);
        Assert.Equal("relay-a.local", pingUris[0].Host);
        Assert.Equal(18080, pingUris[0].Port);
        Assert.Contains("agent=agent-gpu-01", pingUris[0].Query, StringComparison.Ordinal);
        Assert.NotNull(trustStore.TryGetPairedTarget(dataDir, "agent-gpu-01")!.LastUsedAt);

        // 5. mirror cp <alias>:<path> resolves alias and per-host relay URL
        Uri? observedCpUri = null;
        var cpConnector = new FakeWebSocketConnector((uri, ct) =>
        {
            _ = ct;
            observedCpUri = uri;
            var (clientWs, serverWs) = InMemoryWebSocket.CreatePair();
            _ = Task.Run(async () =>
            {
                await using var server = new MirrorWebSocketFrameChannel(serverWs);
                var open = await server.ReceiveFrameAsync(CancellationToken.None);
                Assert.Equal(MirrorFrameType.FileOpen, open!.Value.Type);
                await server.SendFrameAsync(
                    MirrorFrame.CreateJson(MirrorFrameType.StreamReset, open.Value.StreamId, MirrorFrameFlags.Fin, new StreamResetPayload
                    {
                        Code = MirrorErrorCodes.TransferAborted,
                        Reason = "test_probe_complete",
                    }),
                    CancellationToken.None);
                await server.CloseGracefullyAsync(WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);
            }, CancellationToken.None);
            return Task.FromResult(new MirrorWebSocketFrameChannel(clientWs));
        });
        using var httpClient = new HttpClient();
        var cpLocalFile = Path.Combine(_tempRoot, "hello.txt");
        File.WriteAllText(cpLocalFile, "hello world");
        var cpCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        TestDeviceAuthHelper.SeedClientIdentity(cpCtx, identityStore, trustStore, "agent-gpu-01", "http://relay-a.local:18080");
        var cpCmd = new MirrorCpCommand(
            new MirrorFileTransferRunner(cpConnector, new RelayHttpClient(httpClient)),
            identityStore,
            trustStore)
        {
            Source = cpLocalFile,
            Destination = "gpu:remote.txt",
            NoProgress = true,
        };
        _ = await cpCmd.ExecuteAsync(cpCtx);
        Assert.NotNull(observedCpUri);
        Assert.Equal("relay-a.local", observedCpUri.Host);
        Assert.Contains("agent=agent-gpu-01", observedCpUri.Query, StringComparison.Ordinal);

        // 6. Alias rename + collision rejection (exit 2)
        var collisionCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var collisionCmd = new MirrorHostsRenameCommand(clientControlPlane) { Selector = "gpu", NewAlias = "win" };
        await Assert.ThrowsAsync<CommandUsageException>(() => collisionCmd.ExecuteAsync(collisionCtx));

        var renameCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var renameCmd = new MirrorHostsRenameCommand(clientControlPlane) { Selector = "gpu", NewAlias = "gpu-prod" };
        Assert.Equal(ExitCodes.Success, await renameCmd.ExecuteAsync(renameCtx));
        Assert.Equal("gpu-prod", trustStore.TryGetPairedTarget(dataDir, "agent-gpu-01")!.Alias);

        // 7. mirror hosts remove win deletes paired host, clears cached grant token, and unsets defaultTarget
        var removeCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        removeCtx.SecretStore.SetSecret(MirrorProtocolConstants.SecretStoreScope, MirrorSecretKeys.BuildDeviceGrantTokenKey("agent-win-02"), "mdt_cached_secret_token");
        var removeCmd = new MirrorHostsRemoveCommand(clientControlPlane) { Selector = "win" };
        Assert.Equal(ExitCodes.Success, await removeCmd.ExecuteAsync(removeCtx));
        Assert.Null(trustStore.TryGetPairedTarget(dataDir, "agent-win-02"));
        Assert.Null(removeCtx.SecretStore.TryGetSecret(MirrorProtocolConstants.SecretStoreScope, MirrorSecretKeys.BuildDeviceGrantTokenKey("agent-win-02")));
        Assert.Null(profileStore.Load(dataDir, "default").DefaultTarget);
    }

    [Fact]
    public async Task ControlPlane_RuntimeStateZeroSecrets_NdjsonEvents_StatusAndBidirectionalDisconnect()
    {
        var runtimeStore = new AgentRuntimeStateStore(isPidAlive: static _ => true);
        var controlStore = new AgentControlCommandStore();
        var trustStore = new TrustedDeviceStore();
        var joinCodeStore = new JoinCodeStore();
        var identityStore = new DeviceIdentityStore();
        var profileStore = new MirrorProfileSettingsStore();
        var agentControlPlane = new AgentControlPlane(runtimeStore, controlStore, trustStore, joinCodeStore);
        var clientControlPlane = new ClientControlPlane(trustStore, profileStore, new MirrorPingService(CreatePongConnector()));

        var statusProbeCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var dataDir = statusProbeCtx.Paths.DataDirectory;

        var agentKey = Ed25519DeviceCrypto.GenerateKeyPair();
        var clientKey = Ed25519DeviceCrypto.GenerateKeyPair();
        var clientDeviceId = "dev-client-ctrl-01";

        // Pre-trust client device directly
        _ = trustStore.ApproveDirect(
            dataDir,
            clientDeviceId: clientDeviceId,
            deviceLabel: "Client",
            keyAlgorithm: MirrorProtocolConstants.DeviceKeyAlgorithmEd25519,
            clientPublicKey: clientKey.PublicKeyBase64Url,
            clientFingerprint: clientKey.Fingerprint);

        // Bridge WebSocket pair so test drives relay side of tunnel directly
        var (agentWs, relayWs) = InMemoryWebSocket.CreatePair();
        await using var relaySide = new MirrorWebSocketFrameChannel(relayWs);
        var eventsWriter = new StringWriter();
        var eventSink = new NdjsonMirrorEventSink(eventsWriter);
        var runnerStderr = new StringWriter();

        var runner = new MirrorAgentRunner(
            new FakeWebSocketConnector((_, _) => Task.FromResult(new MirrorWebSocketFrameChannel(agentWs))),
            trustStore: trustStore,
            joinCodeStore: joinCodeStore,
            runtimeStateStore: runtimeStore,
            controlCommandStore: controlStore);

        var runTask = runner.RunAsync(
            new AgentRunnerOptions
            {
                RelayBaseUri = new Uri("http://127.0.0.1:18080"),
                AgentId = "ctrl-agent",
                AgentDeviceId = "dev-agent-ctrl-01",
                AgentPublicKey = agentKey.PublicKeyBase64Url,
                AgentFingerprint = agentKey.Fingerprint,
                AgentPrivateKeySeed = agentKey.SeedBase64Url,
                WorkDir = _tempRoot,
                DataDirectory = dataDir,
                ControlPollInterval = TimeSpan.FromMilliseconds(30),
                EventSink = eventSink,
                RuntimeStateStore = runtimeStore,
                ControlCommandStore = controlStore,
            },
            runnerStderr,
            CancellationToken.None);

        // Complete Stage 4 tunnel handshake
        var hello = await relaySide.ReceiveFrameAsync(CancellationToken.None);
        Assert.Equal(MirrorFrameType.AuthHello, hello!.Value.Type);
        await relaySide.SendFrameAsync(
            MirrorFrame.CreateJson(MirrorFrameType.AuthChallenge, 0, MirrorFrameFlags.Fin, new AuthChallengePayload
            {
                ChallengeId = "chl_01",
                Nonce = "nonce_01",
            }),
            CancellationToken.None);
        var authResp = await relaySide.ReceiveFrameAsync(CancellationToken.None);
        Assert.Equal(MirrorFrameType.AuthResponse, authResp!.Value.Type);
        await relaySide.SendFrameAsync(
            MirrorFrame.CreateJson(MirrorFrameType.AuthOk, 0, MirrorFrameFlags.Fin, new AuthOkPayload
            {
                AgentId = "ctrl-agent",
                DeviceId = "dev-agent-ctrl-01",
                Fingerprint = agentKey.Fingerprint,
                Generation = 3,
                HeartbeatIntervalSec = 20,
                HeartbeatTimeoutSec = 10,
                StreamWindowBytes = MirrorProtocolConstants.StreamWindowBytes,
                MaxChunkBytes = MirrorProtocolConstants.MaxChunkBytes,
            }),
            CancellationToken.None);

        // Exchange a device token for clientDeviceId
        await relaySide.SendFrameAsync(
            MirrorFrame.CreateJson(MirrorFrameType.DeviceAuthChallenge, 0, MirrorFrameFlags.Fin, new DeviceAuthChallengePayload
            {
                RequestId = "req_chl_1",
                AgentId = "ctrl-agent",
                ClientDeviceId = clientDeviceId,
            }),
            CancellationToken.None);
        var chlResFrame = await relaySide.ReceiveFrameAsync(CancellationToken.None);
        var chlRes = chlResFrame!.Value.DecodeJsonPayload<DeviceAuthChallengeResultPayload>();
        Assert.True(chlRes.Ok);

        var authSig = Ed25519DeviceCrypto.SignBase64Url(
            clientKey.SeedBase64Url,
            Ed25519DeviceCrypto.BuildDeviceAuthMessage("ctrl-agent", clientDeviceId, chlRes.ChallengeId!, chlRes.Nonce!));
        await relaySide.SendFrameAsync(
            MirrorFrame.CreateJson(MirrorFrameType.DeviceAuthExchange, 0, MirrorFrameFlags.Fin, new DeviceAuthExchangePayload
            {
                RequestId = "req_ex_1",
                AgentId = "ctrl-agent",
                ChallengeId = chlRes.ChallengeId!,
                ClientDeviceId = clientDeviceId,
                Signature = authSig,
            }),
            CancellationToken.None);
        var exResFrame = await relaySide.ReceiveFrameAsync(CancellationToken.None);
        var exRes = exResFrame!.Value.DecodeJsonPayload<DeviceAuthExchangeResultPayload>();
        Assert.True(exRes.Ok);
        var deviceToken = exRes.DeviceToken!;

        // Start a long-running exec stream (streamId = 10)
        var sleepCmd = OperatingSystem.IsWindows()
            ? new[] { "cmd.exe", "/c", "ping -n 30 127.0.0.1 >nul" }
            : new[] { "/bin/sh", "-c", "sleep 30" };
        await relaySide.SendFrameAsync(
            MirrorFrame.CreateJson(MirrorFrameType.ExecOpen, 10, MirrorFrameFlags.None, new ExecOpenPayload
            {
                RequestId = "req_stream_10",
                Argv = sleepCmd,
                ClientDeviceId = clientDeviceId,
                DeviceAuthToken = deviceToken,
            }),
            CancellationToken.None);

        var startedFrame = await WaitForFrameAsync(relaySide, f => f.Type == MirrorFrameType.ExecStarted && f.StreamId == 10, TimeSpan.FromSeconds(15));
        Assert.NotNull(startedFrame);

        // 1. Verify runtime-state.json contains active session, PID-reuse metadata, and ZERO secrets
        var runtimeRawJson = File.ReadAllText(AgentRuntimeStateStore.GetRuntimeStatePath(dataDir));
        Assert.DoesNotContain(agentKey.SeedBase64Url, runtimeRawJson, StringComparison.Ordinal);
        Assert.DoesNotContain(deviceToken, runtimeRawJson, StringComparison.Ordinal);
        using (var rtDoc = JsonDocument.Parse(runtimeRawJson))
        {
            Assert.Equal(1, rtDoc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.False(string.IsNullOrWhiteSpace(rtDoc.RootElement.GetProperty("processStartTimeUtc").GetString()));
            var nonce = rtDoc.RootElement.GetProperty("instanceNonce").GetString();
            Assert.NotNull(nonce);
            Assert.Matches("^[0-9a-f]{32}$", nonce);
            Assert.Equal(ControlPlaneSchema.HostingModeForeground, rtDoc.RootElement.GetProperty("hostingMode").GetString());
        }

        // 2. Verify dotrack mirror status --output json
        var statusCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var statusCmd = new MirrorStatusCommand(
            agentControlPlane,
            clientControlPlane,
            identityStore,
            profileStore,
            new MirrorWorkspaceResolver(new FakePlatformProvider(Path.Combine(_tempRoot, "fake-home"))));
        Assert.Equal(ExitCodes.Success, await statusCmd.ExecuteAsync(statusCtx));
        using (var statusDoc = JsonDocument.Parse(statusCtx.OutputWriter.StdoutText))
        {
            Assert.Equal(1, statusDoc.RootElement.GetProperty("schemaVersion").GetInt32());
            var agentEl = statusDoc.RootElement.GetProperty("agent");
            Assert.True(agentEl.GetProperty("isAlive").GetBoolean());
            Assert.Equal("connected", agentEl.GetProperty("state").GetString());
            Assert.Equal(ControlPlaneSchema.HostingModeForeground, agentEl.GetProperty("hostingMode").GetString());
            Assert.Equal(3, agentEl.GetProperty("generation").GetInt64());
            var sessions = agentEl.GetProperty("activeSessions").EnumerateArray().ToArray();
            Assert.Contains(sessions, s => s.GetProperty("streamId").GetUInt32() == 10 && s.GetProperty("clientDeviceId").GetString() == clientDeviceId);
        }

        // 3. dotrack mirror disconnect --stream 10 immediately aborts stream 10
        var discStreamCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var discStreamCmd = new MirrorDisconnectCommand(agentControlPlane, clientControlPlane) { StreamId = 10 };
        Assert.Equal(ExitCodes.Success, await discStreamCmd.ExecuteAsync(discStreamCtx));
        var reset10 = await WaitForFrameAsync(relaySide, f => f.Type == MirrorFrameType.StreamReset && f.StreamId == 10, TimeSpan.FromSeconds(15));
        Assert.NotNull(reset10);
        Assert.Equal(MirrorErrorCodes.TransferAborted, reset10.Value.DecodeJsonPayload<StreamResetPayload>().Code);

        // 4. dotrack mirror disconnect --device (without --revoke) aborts stream 11 while preserving trust!
        await relaySide.SendFrameAsync(
            MirrorFrame.CreateJson(MirrorFrameType.ExecOpen, 11, MirrorFrameFlags.None, new ExecOpenPayload
            {
                RequestId = "req_stream_11",
                Argv = sleepCmd,
                ClientDeviceId = clientDeviceId,
                DeviceAuthToken = deviceToken,
            }),
            CancellationToken.None);
        Assert.NotNull(await WaitForFrameAsync(relaySide, f => f.Type == MirrorFrameType.ExecStarted && f.StreamId == 11, TimeSpan.FromSeconds(15)));

        var discDevCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var discDevCmd = new MirrorDisconnectCommand(agentControlPlane, clientControlPlane) { Device = clientDeviceId, Revoke = false };
        Assert.Equal(ExitCodes.Success, await discDevCmd.ExecuteAsync(discDevCtx));
        var reset11 = await WaitForFrameAsync(relaySide, f => f.Type == MirrorFrameType.StreamReset && f.StreamId == 11, TimeSpan.FromSeconds(15));
        Assert.NotNull(reset11);
        Assert.False(trustStore.FindTrustedDevice(dataDir, clientDeviceId)!.Revoked);

        // 5. dotrack mirror disconnect --device --revoke revokes trust permanently
        var revokeDevCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var revokeDevCmd = new MirrorDisconnectCommand(agentControlPlane, clientControlPlane) { Device = clientDeviceId, Revoke = true };
        Assert.Equal(ExitCodes.Success, await revokeDevCmd.ExecuteAsync(revokeDevCtx));
        Assert.True(trustStore.FindTrustedDevice(dataDir, clientDeviceId)!.Revoked);

        // 6. dotrack mirror disconnect --agent gracefully stops MirrorAgentRunner returning ExitCodes.Success (0)
        var stopAgentCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var stopAgentCmd = new MirrorDisconnectCommand(agentControlPlane, clientControlPlane) { StopAgent = true };
        Assert.Equal(ExitCodes.Success, await stopAgentCmd.ExecuteAsync(stopAgentCtx));

        var runnerExit = await runTask.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(ExitCodes.Success, runnerExit);

        var finalState = runtimeStore.Read(dataDir);
        Assert.NotNull(finalState);
        Assert.Equal("stopped", finalState.State);
        Assert.Empty(finalState.ActiveSessions);

        // 7. Verify --events-json emitted valid single-line NDJSON with schemaVersion=1
        var ndjsonLines = eventsWriter.ToString()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.NotEmpty(ndjsonLines);
        var eventNames = new List<string>();
        foreach (var line in ndjsonLines)
        {
            using var evDoc = JsonDocument.Parse(line);
            Assert.Equal(1, evDoc.RootElement.GetProperty("schemaVersion").GetInt32());
            eventNames.Add(evDoc.RootElement.GetProperty("event").GetString()!);
        }

        Assert.Contains("agent_starting", eventNames);
        Assert.Contains("tunnel_connected", eventNames);
        Assert.Contains("session_started", eventNames);
        Assert.Contains("session_ended", eventNames);
        Assert.Contains("control_command_applied", eventNames);
        Assert.Contains("agent_stopped", eventNames);

        // 8. Usage validation on disconnect command (missing or conflicting options -> exit 2)
        await Assert.ThrowsAsync<CommandUsageException>(() =>
            new MirrorDisconnectCommand(agentControlPlane, clientControlPlane).ExecuteAsync(new FakeCommandContext(tempRoot: _tempRoot)));
        await Assert.ThrowsAsync<CommandUsageException>(() =>
            new MirrorDisconnectCommand(agentControlPlane, clientControlPlane) { StreamId = 1, StopAgent = true }.ExecuteAsync(new FakeCommandContext(tempRoot: _tempRoot)));
        await Assert.ThrowsAsync<CommandUsageException>(() =>
            new MirrorDisconnectCommand(agentControlPlane, clientControlPlane) { StopAgent = true, Revoke = true }.ExecuteAsync(new FakeCommandContext(tempRoot: _tempRoot)));
    }

    private static FakeWebSocketConnector CreatePongConnector()
    {
        return new FakeWebSocketConnector((endpoint, ct) =>
        {
            _ = endpoint;
            var (clientWs, serverWs) = InMemoryWebSocket.CreatePair();
            _ = Task.Run(async () =>
            {
                await using var server = new MirrorWebSocketFrameChannel(serverWs);
                var ping = await server.ReceiveFrameAsync(ct);
                if (ping is not null && ping.Value.Type == MirrorFrameType.Ping)
                {
                    var req = ping.Value.DecodeJsonPayload<PingPayload>();
                    await server.SendFrameAsync(
                        MirrorFrame.CreateJson(MirrorFrameType.Pong, 0, MirrorFrameFlags.Fin, new PongPayload
                        {
                            AgentId = req.AgentId,
                            ClientTsMs = req.ClientTsMs,
                            RelayRttMs = 5,
                            AgentOnline = true,
                            Generation = 1,
                        }),
                        ct);
                    await server.CloseGracefullyAsync(WebSocketCloseStatus.NormalClosure, "ok", ct);
                }
            }, CancellationToken.None);
            return Task.FromResult(new MirrorWebSocketFrameChannel(clientWs));
        });
    }

    private static FakeWebSocketConnector CreateTunnelConnector(Action onConnected)
    {
        return new FakeWebSocketConnector((endpoint, ct) =>
        {
            _ = endpoint;
            _ = ct;
            var (agentWs, relayWs) = InMemoryWebSocket.CreatePair();
            _ = Task.Run(async () =>
            {
                await using var relaySide = new MirrorWebSocketFrameChannel(relayWs);
                try
                {
                    var hello = await relaySide.ReceiveFrameAsync(CancellationToken.None);
                    if (hello is null)
                    {
                        return;
                    }

                    var helloPayload = hello.Value.DecodeJsonPayload<AuthHelloPayload>();
                    await relaySide.SendFrameAsync(
                        MirrorFrame.CreateJson(MirrorFrameType.AuthChallenge, 0, MirrorFrameFlags.Fin, new AuthChallengePayload
                        {
                            ChallengeId = "chl_up_1",
                            Nonce = "nonce_up_1",
                        }),
                        CancellationToken.None);
                    _ = await relaySide.ReceiveFrameAsync(CancellationToken.None);
                    await relaySide.SendFrameAsync(
                        MirrorFrame.CreateJson(MirrorFrameType.AuthOk, 0, MirrorFrameFlags.Fin, new AuthOkPayload
                        {
                            AgentId = helloPayload.AgentId,
                            DeviceId = helloPayload.DeviceId,
                            Generation = 1,
                            HeartbeatIntervalSec = 20,
                            HeartbeatTimeoutSec = 10,
                            StreamWindowBytes = MirrorProtocolConstants.StreamWindowBytes,
                            MaxChunkBytes = MirrorProtocolConstants.MaxChunkBytes,
                        }),
                        CancellationToken.None);
                    onConnected();

                    while (await relaySide.ReceiveFrameAsync(CancellationToken.None) is not null)
                    {
                        // Drain frames until agent closes tunnel.
                    }
                }
                catch
                {
                    // Tunnel closed.
                }
            }, CancellationToken.None);
            return Task.FromResult(new MirrorWebSocketFrameChannel(agentWs));
        });
    }

    private static async Task<MirrorFrame?> WaitForFrameAsync(
        MirrorWebSocketFrameChannel channel,
        Func<MirrorFrame, bool> predicate,
        TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        while (!cts.Token.IsCancellationRequested)
        {
            var frame = await channel.ReceiveFrameAsync(cts.Token);
            if (frame is null)
            {
                return null;
            }

            if (predicate(frame.Value))
            {
                return frame;
            }
        }

        return null;
    }

    private sealed class FakePlatformProvider(string userHomeDirectory) : IServicePlatformProvider
    {
        public ServicePlatformKind Platform => ServicePlatformKind.Linux;

        public string UserHomeDirectory => userHomeDirectory;

        public string? XdgConfigHome => null;

        public string? LocalAppDataDirectory => null;

        public string? CurrentProcessPath => null;

        public string? DotrackHomeOverride => null;
    }
}
