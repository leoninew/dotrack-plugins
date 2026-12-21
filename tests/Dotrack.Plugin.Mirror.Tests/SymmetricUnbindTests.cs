using System.Net;
using System.Text;
using System.Text.Json;
using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Plugin.Mirror.Agent;
using Dotrack.Plugin.Mirror.Commands;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.ControlPlane;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Relay;
using Dotrack.Plugin.Mirror.Security;
using Dotrack.Plugin.Mirror.Tests.TestHelpers;
using Xunit;

namespace Dotrack.Plugin.Mirror.Tests;

public sealed class SymmetricUnbindTests : IDisposable
{
    private readonly string _tempRoot;

    public SymmetricUnbindTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "dotrack-mirror-unbind-tests", Guid.NewGuid().ToString("N"));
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
            // Best-effort cleanup.
        }
    }

    [Fact]
    public void SymmetricUnbindFixture_FramesAndEd25519Signatures_MatchSpecification()
    {
        var fixturePath = Path.Combine(FindRepoRoot(), "protocol", "mirror-v1", "fixtures", "symmetric_unbind.json");
        using var doc = JsonDocument.Parse(File.ReadAllText(fixturePath, Encoding.UTF8));
        var root = doc.RootElement;

        Assert.Equal(MirrorProtocolConstants.SelfRevokeDomainPrefix, root.GetProperty("domainPrefix").GetString());
        Assert.Equal(MirrorProtocolConstants.SelfRevokeMaxSkewSeconds, root.GetProperty("maxSkewSeconds").GetInt32());

        var frameTypes = root.GetProperty("frameTypes");
        Assert.Equal((byte)MirrorFrameType.GrantSelfRevoke, frameTypes.GetProperty("grantSelfRevoke").GetByte());
        Assert.Equal((byte)MirrorFrameType.GrantSelfRevokeResult, frameTypes.GetProperty("grantSelfRevokeResult").GetByte());
        Assert.True(MirrorFrameType.GrantSelfRevoke.IsValid());
        Assert.True(MirrorFrameType.GrantSelfRevokeResult.IsValid());
        Assert.True(MirrorFrameType.GrantSelfRevoke.IsControlPriority());
        Assert.True(MirrorFrameType.GrantSelfRevokeResult.IsControlPriority());

        var vec = root.GetProperty("ed25519Vector");
        var seedB64 = vec.GetProperty("seedBase64Url").GetString()!;
        var pubB64 = vec.GetProperty("publicKeyBase64Url").GetString()!;
        var fp = vec.GetProperty("fingerprint").GetString()!;
        var derived = Ed25519DeviceCrypto.FromSeedBase64Url(seedB64);
        Assert.Equal(pubB64, derived.PublicKeyBase64Url);
        Assert.Equal(fp, derived.Fingerprint);

        var canonical = Ed25519DeviceCrypto.BuildSelfRevokeMessage(
            vec.GetProperty("agentId").GetString()!,
            vec.GetProperty("clientDeviceId").GetString()!,
            vec.GetProperty("grantId").GetString()!,
            vec.GetProperty("timestamp").GetString()!);
        Assert.Equal(vec.GetProperty("canonicalPayload").GetString(), canonical);
        Assert.Equal(vec.GetProperty("canonicalPayloadHex").GetString(), Convert.ToHexString(Encoding.UTF8.GetBytes(canonical)).ToLowerInvariant());

        var expectedSig = vec.GetProperty("signatureBase64Url").GetString()!;
        var tamperedSig = vec.GetProperty("tamperedSignatureBase64Url").GetString()!;
        Assert.Equal(expectedSig, Ed25519DeviceCrypto.SignBase64Url(seedB64, canonical));
        Assert.True(Ed25519DeviceCrypto.VerifyBase64Url(pubB64, canonical, expectedSig));
        Assert.False(Ed25519DeviceCrypto.VerifyBase64Url(pubB64, canonical, tamperedSig));

        var tamperedCanonical = Ed25519DeviceCrypto.BuildSelfRevokeMessage(
            vec.GetProperty("agentId").GetString()!,
            vec.GetProperty("clientDeviceId").GetString()!,
            vec.GetProperty("tamperedGrantId").GetString()!,
            vec.GetProperty("timestamp").GetString()!);
        Assert.False(Ed25519DeviceCrypto.VerifyBase64Url(pubB64, tamperedCanonical, expectedSig));

        foreach (var sample in root.GetProperty("frameSamples").EnumerateArray())
        {
            var wire = Convert.FromHexString(sample.GetProperty("wireHex").GetString()!);
            var decoded = MirrorFrameCodec.Decode(wire);
            Assert.Equal((MirrorFrameType)sample.GetProperty("type").GetByte(), decoded.Type);
            Assert.Equal(0u, decoded.StreamId);
            Assert.Equal(MirrorFrameFlags.Fin, decoded.Flags);

            MirrorFrame reencoded = decoded.Type switch
            {
                MirrorFrameType.GrantSelfRevoke => MirrorFrame.CreateJson(
                    MirrorFrameType.GrantSelfRevoke,
                    0,
                    MirrorFrameFlags.Fin,
                    decoded.DecodeJsonPayload<GrantSelfRevokePayload>()),
                MirrorFrameType.GrantSelfRevokeResult => MirrorFrame.CreateJson(
                    MirrorFrameType.GrantSelfRevokeResult,
                    0,
                    MirrorFrameFlags.Fin,
                    decoded.DecodeJsonPayload<GrantSelfRevokeResultPayload>()),
                _ => throw new InvalidOperationException($"Unexpected frame type: {decoded.Type}"),
            };

            var reencodedWire = MirrorFrameCodec.Encode(reencoded);
            Assert.Equal(sample.GetProperty("headerHex").GetString(), Convert.ToHexString(reencodedWire.AsSpan(0, 8)).ToLowerInvariant());
            var roundTripped = MirrorFrameCodec.Decode(reencodedWire);
            Assert.Equal(decoded.Type, roundTripped.Type);
        }
    }

    [Fact]
    public void DeviceAuthService_HandleSelfRevoke_ValidatesSignatureOwnershipWindowAndIdempotency()
    {
        var dataDir = Path.Combine(_tempRoot, "agent-data");
        Directory.CreateDirectory(dataDir);
        var now = new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.Zero);
        var trustStore = new TrustedDeviceStore();
        var authService = new DeviceAuthService(trustStore, dataDir, "agent-1", utcNow: () => now);

        var kp1 = Ed25519DeviceCrypto.GenerateKeyPair();
        var kp2 = Ed25519DeviceCrypto.GenerateKeyPair();
        var rec1 = trustStore.ApproveDirect(dataDir, "dev-client-01", "c1", "ed25519", kp1.PublicKeyBase64Url, kp1.Fingerprint, now);
        var rec2 = trustStore.ApproveDirect(dataDir, "dev-client-02", "c2", "ed25519", kp2.PublicKeyBase64Url, kp2.Fingerprint, now);
        var ts = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ");

        // 1. Out-of-window timestamp rejected with invalid_device_signature
        var staleTs = now.AddSeconds(-301).UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ");
        var staleMsg = Ed25519DeviceCrypto.BuildSelfRevokeMessage("agent-1", rec1.DeviceId, rec1.GrantId, staleTs);
        var staleRes = authService.HandleSelfRevoke(new GrantSelfRevokePayload
        {
            RequestId = "r1",
            AgentId = "agent-1",
            ClientDeviceId = rec1.DeviceId,
            GrantId = rec1.GrantId,
            Timestamp = staleTs,
            Signature = Ed25519DeviceCrypto.SignBase64Url(kp1.SeedBase64Url, staleMsg),
        });
        Assert.False(staleRes.Ok);
        Assert.Equal(MirrorErrorCodes.InvalidDeviceSignature, staleRes.ErrorCode);

        // 2. Cross-device grantId attempt rejected with device_not_trusted (victim untouched)
        var crossMsg = Ed25519DeviceCrypto.BuildSelfRevokeMessage("agent-1", rec1.DeviceId, rec2.GrantId, ts);
        var crossRes = authService.HandleSelfRevoke(new GrantSelfRevokePayload
        {
            RequestId = "r2",
            AgentId = "agent-1",
            ClientDeviceId = rec1.DeviceId,
            GrantId = rec2.GrantId,
            Timestamp = ts,
            Signature = Ed25519DeviceCrypto.SignBase64Url(kp1.SeedBase64Url, crossMsg),
        });
        Assert.False(crossRes.Ok);
        Assert.Equal(MirrorErrorCodes.DeviceNotTrusted, crossRes.ErrorCode);
        Assert.False(trustStore.FindTrustedDevice(dataDir, rec2.DeviceId)!.Revoked);

        // 3. Forged/wrong-key signature rejected with invalid_device_signature
        var validMsg = Ed25519DeviceCrypto.BuildSelfRevokeMessage("agent-1", rec1.DeviceId, rec1.GrantId, ts);
        var badSigRes = authService.HandleSelfRevoke(new GrantSelfRevokePayload
        {
            RequestId = "r3",
            AgentId = "agent-1",
            ClientDeviceId = rec1.DeviceId,
            GrantId = rec1.GrantId,
            Timestamp = ts,
            Signature = Ed25519DeviceCrypto.SignBase64Url(kp2.SeedBase64Url, validMsg),
        });
        Assert.False(badSigRes.Ok);
        Assert.Equal(MirrorErrorCodes.InvalidDeviceSignature, badSigRes.ErrorCode);
        Assert.False(trustStore.FindTrustedDevice(dataDir, rec1.DeviceId)!.Revoked);

        // 4. Valid self-revoke marks revoked=true without duplicating revocations.json queue
        var okRes = authService.HandleSelfRevoke(new GrantSelfRevokePayload
        {
            RequestId = "r4",
            AgentId = "agent-1",
            ClientDeviceId = rec1.DeviceId,
            GrantId = rec1.GrantId,
            Timestamp = ts,
            Signature = Ed25519DeviceCrypto.SignBase64Url(kp1.SeedBase64Url, validMsg),
        });
        Assert.True(okRes.Ok);
        Assert.True(okRes.Revoked);
        Assert.False(okRes.AlreadyRevoked);
        Assert.Equal(rec1.GrantId, okRes.GrantId);
        Assert.True(trustStore.FindTrustedDevice(dataDir, rec1.DeviceId)!.Revoked);
        Assert.Empty(trustStore.DrainPendingRevocations(dataDir));

        // 5. Repeat is idempotent (alreadyRevoked=true)
        var repeatRes = authService.HandleSelfRevoke(new GrantSelfRevokePayload
        {
            RequestId = "r5",
            AgentId = "agent-1",
            ClientDeviceId = rec1.DeviceId,
            GrantId = rec1.GrantId,
            Timestamp = ts,
            Signature = Ed25519DeviceCrypto.SignBase64Url(kp1.SeedBase64Url, validMsg),
        });
        Assert.True(repeatRes.Ok);
        Assert.True(repeatRes.Revoked);
        Assert.True(repeatRes.AlreadyRevoked);
        Assert.Equal(0, repeatRes.ClosedStreams);
        // Device 2 remains completely unaffected
        Assert.False(trustStore.FindTrustedDevice(dataDir, rec2.DeviceId)!.Revoked);
    }

    [Fact]
    public async Task MirrorAgentRunner_HandlesGrantSelfRevokeControlFrame_EmitsGrantRevokedAndResult()
    {
        var dataDir = Path.Combine(_tempRoot, "runner-agent");
        Directory.CreateDirectory(dataDir);
        var trustStore = new TrustedDeviceStore();
        var clientKeys = Ed25519DeviceCrypto.GenerateKeyPair();
        var agentKeys = Ed25519DeviceCrypto.GenerateKeyPair();
        var rec = trustStore.ApproveDirect(dataDir, "dev-runner-01", "runner-client", "ed25519", clientKeys.PublicKeyBase64Url, clientKeys.Fingerprint);

        var (agentWs, relayWs) = InMemoryWebSocket.CreatePair();
        await using var relayChannel = new MirrorWebSocketFrameChannel(relayWs);
        var runner = new MirrorAgentRunner(
            new FakeWebSocketConnector((_, _) => Task.FromResult(new MirrorWebSocketFrameChannel(agentWs))),
            trustStore: trustStore,
            runtimeStateStore: new AgentRuntimeStateStore(isPidAlive: static _ => false));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stderr = new StringWriter();
        var runTask = runner.RunAsync(new AgentRunnerOptions
        {
            RelayBaseUri = new Uri("http://127.0.0.1:18080"),
            AgentId = "agent-sr",
            AgentDeviceId = "dev-agent-sr",
            AgentPublicKey = agentKeys.PublicKeyBase64Url,
            AgentFingerprint = agentKeys.Fingerprint,
            AgentPrivateKeySeed = agentKeys.SeedBase64Url,
            WorkDir = _tempRoot,
            DataDirectory = dataDir,
        }, stderr, cts.Token);

        // Complete 3-step Ed25519 tunnel auth
        var hello = await relayChannel.ReceiveFrameAsync(cts.Token);
        Assert.Equal(MirrorFrameType.AuthHello, hello!.Value.Type);
        await relayChannel.SendFrameAsync(MirrorFrame.CreateJson(MirrorFrameType.AuthChallenge, 0, MirrorFrameFlags.Fin, new AuthChallengePayload
        {
            ChallengeId = "tchl_0123456789abcdef01234567",
            Nonce = "nonce_sr_01",
            ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(30).ToString("O"),
        }), cts.Token);
        var authResp = await relayChannel.ReceiveFrameAsync(cts.Token);
        Assert.Equal(MirrorFrameType.AuthResponse, authResp!.Value.Type);
        await relayChannel.SendFrameAsync(MirrorFrame.CreateJson(MirrorFrameType.AuthOk, 0, MirrorFrameFlags.Fin, new AuthOkPayload
        {
            AgentId = "agent-sr",
            DeviceId = "dev-agent-sr",
            Fingerprint = agentKeys.Fingerprint,
            Generation = 1,
            HeartbeatIntervalSec = 20,
            HeartbeatTimeoutSec = 10,
        }), cts.Token);

        // Send valid GRANT_SELF_REVOKE (8)
        var ts = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
        var msg = Ed25519DeviceCrypto.BuildSelfRevokeMessage("agent-sr", rec.DeviceId, rec.GrantId, ts);
        await relayChannel.SendFrameAsync(MirrorFrame.CreateJson(MirrorFrameType.GrantSelfRevoke, 0, MirrorFrameFlags.Fin, new GrantSelfRevokePayload
        {
            RequestId = "rpc_sr_1",
            AgentId = "agent-sr",
            ClientDeviceId = rec.DeviceId,
            GrantId = rec.GrantId,
            Timestamp = ts,
            Signature = Ed25519DeviceCrypto.SignBase64Url(clientKeys.SeedBase64Url, msg),
        }), cts.Token);

        var receivedTypes = new List<MirrorFrameType>();
        GrantSelfRevokeResultPayload? resultPayload = null;
        GrantRevokedPayload? revokedPayload = null;
        while (receivedTypes.Count < 2)
        {
            var f = await relayChannel.ReceiveFrameAsync(cts.Token);
            Assert.NotNull(f);
            receivedTypes.Add(f.Value.Type);
            if (f.Value.Type == MirrorFrameType.GrantRevoked)
            {
                revokedPayload = f.Value.DecodeJsonPayload<GrantRevokedPayload>();
            }
            else if (f.Value.Type == MirrorFrameType.GrantSelfRevokeResult)
            {
                resultPayload = f.Value.DecodeJsonPayload<GrantSelfRevokeResultPayload>();
            }
        }

        Assert.NotNull(revokedPayload);
        Assert.Equal(rec.GrantId, revokedPayload.GrantId);
        Assert.NotNull(resultPayload);
        Assert.True(resultPayload.Ok);
        Assert.True(resultPayload.Revoked);
        Assert.False(resultPayload.AlreadyRevoked);
        Assert.True(trustStore.FindTrustedDevice(dataDir, rec.DeviceId)!.Revoked);

        await cts.CancelAsync();
        await runTask;
    }

    [Fact]
    public async Task HostsRemoveAndDisconnectHost_HandleOnlineAlreadyRevokedOffline404UnreachableAndGuidance()
    {
        var trustStore = new TrustedDeviceStore();
        var profileStore = new MirrorProfileSettingsStore();
        var identityStore = new DeviceIdentityStore();
        var pingService = new MirrorPingService(new FakeWebSocketConnector((_, _) => throw new NotSupportedException()));
        var agentControl = new AgentControlPlane(new AgentRuntimeStateStore(isPidAlive: static _ => false), new AgentControlCommandStore(), trustStore, new JoinCodeStore());

        static HttpResponseMessage JsonResp(HttpStatusCode code, string json) =>
            new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        Func<HttpRequestMessage, HttpResponseMessage> handler = _ => JsonResp(HttpStatusCode.OK, """{"ok":true,"revoked":true,"alreadyRevoked":false,"grantId":"grt_01"}""");
        using var httpClient = new HttpClient(new StubHttpHandler(req => handler(req)));
        var relayClient = new RelayHttpClient(httpClient);
        var clientControl = new ClientControlPlane(trustStore, profileStore, pingService, relayClient, identityStore);

        FakeCommandContext SeedClient(string name, string agentId, string alias, string grantId)
        {
            var ctx = new FakeCommandContext(OutputFormat.Json, tempRoot: Path.Combine(_tempRoot, name));
            var init = identityStore.EnsureInitialized(ctx.Paths.DataDirectory, ctx.Secrets, new DeviceInitOptions { AllowCleartextFallback = true });
            trustStore.SavePairedTarget(ctx.Paths.DataDirectory, new PairedTargetRecord
            {
                AgentId = agentId,
                Alias = alias,
                RelayUrl = "https://relay.example.com",
                GrantId = grantId,
                ClientDeviceId = init.Identity.DeviceId,
                PairedAt = DateTimeOffset.UtcNow.ToString("O"),
            });
            ctx.Secrets.SetSecret(MirrorProtocolConstants.SecretStoreScope, MirrorSecretKeys.BuildDeviceGrantTokenKey(agentId), "mdt_cached");
            profileStore.Update(ctx.Paths.DataDirectory, ctx.ActiveProfile, p => p with { DefaultTarget = agentId });
            return ctx;
        }

        // 1. Online 200 OK via hosts remove verifies valid Ed25519 signature & clears local state
        string? capturedPath = null;
        DeviceSelfRevokeRequest? capturedReq = null;
        handler = req =>
        {
            capturedPath = req.RequestUri?.AbsolutePath;
            capturedReq = JsonSerializer.Deserialize<DeviceSelfRevokeRequest>(req.Content!.ReadAsStringAsync().Result, MirrorFrameCodec.JsonOptions);
            return JsonResp(HttpStatusCode.OK, """{"ok":true,"revoked":true,"alreadyRevoked":false,"grantId":"grt_online"}""");
        };
        var onlineCtx = SeedClient("online", "agent-online", "win", "grt_online");
        var onlinePub = identityStore.TryGet(onlineCtx.Paths.DataDirectory)!.PublicKey;
        Assert.Equal(ExitCodes.Success, await new MirrorHostsRemoveCommand(clientControl) { Selector = "win" }.ExecuteAsync(onlineCtx));
        Assert.Equal("/v1/auth/revoke", capturedPath);
        Assert.NotNull(capturedReq);
        var verifyMsg = Ed25519DeviceCrypto.BuildSelfRevokeMessage(capturedReq.AgentId, capturedReq.ClientDeviceId, capturedReq.GrantId, capturedReq.Timestamp);
        Assert.True(Ed25519DeviceCrypto.VerifyBase64Url(onlinePub, verifyMsg, capturedReq.Signature));
        using (var doc = JsonDocument.Parse(onlineCtx.OutputWriter.StdoutText))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("removed").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("remoteRevoked").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("grantTokenCleared").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("defaultTargetCleared").GetBoolean());
        }
        Assert.Null(trustStore.TryGetPairedTarget(onlineCtx.Paths.DataDirectory, "agent-online"));

        // 2. Offline 503 agent_offline via disconnect --host clears local and returns 0 with deviceId note
        handler = _ => JsonResp(HttpStatusCode.ServiceUnavailable, """{"code":"agent_offline","message":"Target agent is not connected"}""");
        var offlineCtx = SeedClient("offline", "agent-offline", "box", "grt_offline");
        var offlineDeviceId = identityStore.TryGet(offlineCtx.Paths.DataDirectory)!.DeviceId;
        Assert.Equal(ExitCodes.Success, await new MirrorDisconnectCommand(agentControl, clientControl) { Host = "box" }.ExecuteAsync(offlineCtx));
        using (var doc = JsonDocument.Parse(offlineCtx.OutputWriter.StdoutText))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("removed").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("remoteRevoked").GetBoolean());
            Assert.Equal("agent_offline", doc.RootElement.GetProperty("remoteRevokeReason").GetString());
            Assert.Contains($"trust revoke {offlineDeviceId}", doc.RootElement.GetProperty("remoteRevokeMessage").GetString(), StringComparison.Ordinal);
        }

        // 3. Old relay 404 (no JSON error body) -> remoteRevokeReason="http_404", still exit 0
        handler = _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("404 page not found") };
        var oldRelayCtx = SeedClient("oldrelay", "agent-old", "legacy", "grt_old");
        Assert.Equal(ExitCodes.Success, await new MirrorHostsRemoveCommand(clientControl) { Selector = "legacy" }.ExecuteAsync(oldRelayCtx));
        using (var doc = JsonDocument.Parse(oldRelayCtx.OutputWriter.StdoutText))
        {
            Assert.True(doc.RootElement.GetProperty("removed").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("remoteRevoked").GetBoolean());
            Assert.Equal("http_404", doc.RootElement.GetProperty("remoteRevokeReason").GetString());
        }

        // 4. Network unreachable -> remoteRevokeReason="relay_unreachable", still exit 0
        handler = _ => throw new HttpRequestException("connection refused");
        var netCtx = SeedClient("netfail", "agent-net", "down", "grt_net");
        Assert.Equal(ExitCodes.Success, await new MirrorHostsRemoveCommand(clientControl) { Selector = "down" }.ExecuteAsync(netCtx));
        using (var doc = JsonDocument.Parse(netCtx.OutputWriter.StdoutText))
        {
            Assert.True(doc.RootElement.GetProperty("removed").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("remoteRevoked").GetBoolean());
            Assert.Equal(MirrorErrorCodes.RelayUnreachable, doc.RootElement.GetProperty("remoteRevokeReason").GetString());
        }

        // 5. Invalid --timeout <= 0 throws CommandUsageException
        await Assert.ThrowsAsync<CommandUsageException>(() =>
            new MirrorHostsRemoveCommand(clientControl) { Selector = "win", TimeoutSeconds = 0 }.ExecuteAsync(netCtx));
        await Assert.ThrowsAsync<CommandUsageException>(() =>
            new MirrorDisconnectCommand(agentControl, clientControl) { Host = "win", TimeoutSeconds = 0 }.ExecuteAsync(netCtx));

        // 6. Client device_revoked error guidance is enriched once and non-duplicating
        var guided = MirrorErrorCodes.FormatTargetErrorMessage(MirrorErrorCodes.DeviceRevoked, "Device authorization has been revoked.", "win-prod");
        Assert.Contains("dotrack mirror hosts remove win-prod", guided, StringComparison.Ordinal);
        Assert.Contains("dotrack mirror join <dmj1_...> --force-pair", guided, StringComparison.Ordinal);
        Assert.Equal(guided, MirrorErrorCodes.FormatTargetErrorMessage(MirrorErrorCodes.DeviceRevoked, guided, "win-prod"));
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Dotrack.Plugins.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Dotrack.Plugins.sln.");
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _ = cancellationToken;
            return Task.FromResult(handler(request));
        }
    }
}
