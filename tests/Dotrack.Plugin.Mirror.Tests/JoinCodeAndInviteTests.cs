using System.Globalization;
using System.Net.WebSockets;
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
using Xunit;

namespace Dotrack.Plugin.Mirror.Tests;

public sealed class JoinCodeAndInviteTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "dotrack-mirror-joincode-tests", Guid.NewGuid().ToString("N"));

    public JoinCodeAndInviteTests()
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
    public void JoinCodeStore_SingleUseMultiUseExpiryAndLockout_WorkAtomically()
    {
        var store = new JoinCodeStore();
        var dataDir = Path.Combine(_tempRoot, "store-data");
        var t0 = new DateTimeOffset(2026, 12, 18, 5, 0, 0, TimeSpan.Zero);
        var issuedAt = t0.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var clientKeys = Ed25519DeviceCrypto.GenerateKeyPair();

        // 1. Single-use code is removed immediately on first successful consume
        var single = store.Create(dataDir, "agent-a", ttlSeconds: 300, maxUses: 1, label: "once", now: t0);
        Assert.Matches("^[ABCDEFGHJKMNPQRSTVWXYZ23456789]{4}-[ABCDEFGHJKMNPQRSTVWXYZ23456789]{4}$", single.DisplayCode);

        var singleProof = JoinCodeCrypto.ComputeProof(single.DisplayCode, "agent-a", "dev-c1", clientKeys.PublicKeyBase64Url, issuedAt);
        var first = store.TryConsumeMatchingProof(dataDir, "agent-a", "dev-c1", clientKeys.PublicKeyBase64Url, issuedAt, singleProof, t0.AddSeconds(10));
        Assert.True(first.Matched);
        Assert.Equal(single.Record.Id, first.CodeId);
        Assert.Equal(0, first.RemainingUses);
        Assert.Empty(store.ListActive(dataDir, "agent-a", t0.AddSeconds(10)));

        var replay = store.TryConsumeMatchingProof(dataDir, "agent-a", "dev-c1", clientKeys.PublicKeyBase64Url, issuedAt, singleProof, t0.AddSeconds(11));
        Assert.False(replay.Matched);

        // 2. Multi-use code decrements until zero, then deletes
        var multi = store.Create(dataDir, "agent-a", ttlSeconds: 300, maxUses: 3, label: "team", now: t0);
        var multiProof = JoinCodeCrypto.ComputeProof(multi.DisplayCode, "agent-a", "dev-c2", clientKeys.PublicKeyBase64Url, issuedAt);
        Assert.Equal(2, store.TryConsumeMatchingProof(dataDir, "agent-a", "dev-c2", clientKeys.PublicKeyBase64Url, issuedAt, multiProof, t0.AddSeconds(1)).RemainingUses);
        Assert.Equal(1, store.TryConsumeMatchingProof(dataDir, "agent-a", "dev-c2", clientKeys.PublicKeyBase64Url, issuedAt, multiProof, t0.AddSeconds(2)).RemainingUses);
        var third = store.TryConsumeMatchingProof(dataDir, "agent-a", "dev-c2", clientKeys.PublicKeyBase64Url, issuedAt, multiProof, t0.AddSeconds(3));
        Assert.True(third.Matched);
        Assert.Equal(0, third.RemainingUses);
        Assert.False(store.TryConsumeMatchingProof(dataDir, "agent-a", "dev-c2", clientKeys.PublicKeyBase64Url, issuedAt, multiProof, t0.AddSeconds(4)).Matched);

        // 3. Expired code is rejected and pruned
        var shortLived = store.Create(dataDir, "agent-a", ttlSeconds: 30, maxUses: 1, label: "short", now: t0);
        var shortProof = JoinCodeCrypto.ComputeProof(shortLived.DisplayCode, "agent-a", "dev-c3", clientKeys.PublicKeyBase64Url, issuedAt);
        Assert.False(store.TryConsumeMatchingProof(dataDir, "agent-a", "dev-c3", clientKeys.PublicKeyBase64Url, issuedAt, shortProof, t0.AddSeconds(31)).Matched);
        Assert.Empty(store.ListActive(dataDir, "agent-a", t0.AddSeconds(31)));

        // 4. 5 consecutive failed attempts lock and destroy the active code (other agent's code unaffected)
        var lockedTarget = store.Create(dataDir, "agent-a", ttlSeconds: 300, maxUses: 2, label: "lock-me", now: t0);
        var otherAgentCode = store.Create(dataDir, "agent-b", ttlSeconds: 300, maxUses: 1, label: "keep-me", now: t0);
        var wrongProof = JoinCodeCrypto.ComputeProof("AAAA-AAAA", "agent-a", "dev-bad", clientKeys.PublicKeyBase64Url, issuedAt);
        for (var i = 0; i < MirrorProtocolConstants.JoinCodeMaxFailedAttempts; i++)
        {
            Assert.False(store.TryConsumeMatchingProof(dataDir, "agent-a", "dev-bad", clientKeys.PublicKeyBase64Url, issuedAt, wrongProof, t0.AddSeconds(5 + i)).Matched);
        }

        // Real proof must now fail because the code was destroyed at failure #5
        var validAfterLock = JoinCodeCrypto.ComputeProof(lockedTarget.DisplayCode, "agent-a", "dev-c4", clientKeys.PublicKeyBase64Url, issuedAt);
        Assert.False(store.TryConsumeMatchingProof(dataDir, "agent-a", "dev-c4", clientKeys.PublicKeyBase64Url, issuedAt, validAfterLock, t0.AddSeconds(20)).Matched);
        Assert.Empty(store.ListActive(dataDir, "agent-a", t0.AddSeconds(20)));
        Assert.Single(store.ListActive(dataDir, "agent-b", t0.AddSeconds(20)));
        Assert.Equal(otherAgentCode.Record.Id, store.ListActive(dataDir, "agent-b", t0.AddSeconds(20))[0].Id);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task JoinCodeStore_ConcurrentConsume_AllowsStrictlyOneWinner()
    {
        var store = new JoinCodeStore();
        var dataDir = Path.Combine(_tempRoot, "store-race-data");
        var t0 = new DateTimeOffset(2026, 12, 18, 5, 0, 0, TimeSpan.Zero);
        var issuedAt = t0.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var clientKeys = Ed25519DeviceCrypto.GenerateKeyPair();

        var raceCode = store.Create(dataDir, "agent-race", ttlSeconds: 300, maxUses: 1, now: t0);
        var raceProof = JoinCodeCrypto.ComputeProof(raceCode.DisplayCode, "agent-race", "dev-race", clientKeys.PublicKeyBase64Url, issuedAt);
        var tasks = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => store.TryConsumeMatchingProof(dataDir, "agent-race", "dev-race", clientKeys.PublicKeyBase64Url, issuedAt, raceProof, t0.AddSeconds(1))))
            .ToArray();
        var results = await Task.WhenAll(tasks);
        Assert.Equal(1, results.Count(static r => r.Matched));
        Assert.Equal(7, results.Count(static r => !r.Matched));
    }

    [Fact]
    public void DeviceAuthService_AutoApprovesValidJoinProofRejectsInvalidAndNeverLogsSecrets()
    {
        var dataDir = Path.Combine(_tempRoot, "agent-auth");
        var trustStore = new TrustedDeviceStore();
        var joinCodeStore = new JoinCodeStore();
        var agentKeys = Ed25519DeviceCrypto.GenerateKeyPair();
        var clientKeys = Ed25519DeviceCrypto.GenerateKeyPair();
        var now = new DateTimeOffset(2026, 12, 18, 5, 30, 0, TimeSpan.Zero);
        var issuedAt = now.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

        var authService = new DeviceAuthService(
            trustStore,
            dataDir,
            "agent-auto",
            utcNow: () => now,
            joinCodeStore: joinCodeStore,
            agentDeviceId: "dev-agent-auto",
            agentPublicKey: agentKeys.PublicKeyBase64Url,
            agentFingerprint: agentKeys.Fingerprint);

        var issued = joinCodeStore.Create(dataDir, "agent-auto", ttlSeconds: 300, maxUses: 1, label: "auto", now: now);
        var validClientProof = Ed25519DeviceCrypto.SignBase64Url(
            clientKeys.SeedBase64Url,
            Ed25519DeviceCrypto.BuildPairProofMessage("agent-auto", "dev-client-01", "ed25519", clientKeys.PublicKeyBase64Url, issuedAt));
        var validJoinProof = JoinCodeCrypto.ComputeProof(
            issued.DisplayCode,
            "agent-auto",
            "dev-client-01",
            clientKeys.PublicKeyBase64Url,
            issuedAt);

        // 1. Invalid clientProof fails before consuming the join code
        using (var badClientDiag = new StringWriter())
        {
            var badReq = new PairRequestPayload
            {
                RequestId = "pair_bad_client_proof",
                AgentId = "agent-auto",
                DeviceLabel = "attacker",
                ConfirmCode = "111222",
                ExpiresAt = now.AddMinutes(2).ToString("O"),
                ClientDeviceId = "dev-client-01",
                ClientKeyAlgorithm = "ed25519",
                ClientPublicKey = clientKeys.PublicKeyBase64Url,
                ClientFingerprint = clientKeys.Fingerprint,
                ClientProof = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
                ClientProofIssuedAt = issuedAt,
                JoinProof = validJoinProof,
            };

            var badDecision = authService.HandlePairRequest(badReq, badClientDiag);
            Assert.NotNull(badDecision);
            Assert.False(badDecision!.Approved);
            Assert.Equal("invalid_proof", badDecision.Reason);
            Assert.Single(joinCodeStore.ListActive(dataDir, "agent-auto", now));
        }

        // 2. Valid clientProof + valid joinProof auto-approves immediately without pending-pairings.json
        using (var okDiag = new StringWriter())
        {
            var okReq = new PairRequestPayload
            {
                RequestId = "pair_auto_ok",
                AgentId = "agent-auto",
                DeviceLabel = "laptop-auto",
                ConfirmCode = "222333",
                ExpiresAt = now.AddMinutes(2).ToString("O"),
                ClientDeviceId = "dev-client-01",
                ClientKeyAlgorithm = "ed25519",
                ClientPublicKey = clientKeys.PublicKeyBase64Url,
                ClientFingerprint = clientKeys.Fingerprint,
                ClientProof = validClientProof,
                ClientProofIssuedAt = issuedAt,
                JoinProof = validJoinProof,
            };

            var decision = authService.HandlePairRequest(okReq, okDiag);
            Assert.NotNull(decision);
            Assert.True(decision!.Approved);
            Assert.StartsWith("grt_", decision.GrantId, StringComparison.Ordinal);
            Assert.Equal("dev-agent-auto", decision.AgentDeviceId);
            Assert.Equal(agentKeys.PublicKeyBase64Url, decision.AgentPublicKey);
            Assert.Equal(agentKeys.Fingerprint, decision.AgentFingerprint);

            // Persisted directly to trusted-devices.json
            var trusted = trustStore.FindTrustedDevice(dataDir, "dev-client-01");
            Assert.NotNull(trusted);
            Assert.Equal(decision.GrantId, trusted!.GrantId);

            var diagText = okDiag.ToString();
            Assert.Contains("[mirror:pair_auto_approved]", diagText, StringComparison.Ordinal);
            Assert.DoesNotContain(issued.DisplayCode, diagText, StringComparison.Ordinal);
            Assert.DoesNotContain(issued.Record.NormalizedCode, diagText, StringComparison.Ordinal);
            Assert.DoesNotContain(validJoinProof, diagText, StringComparison.Ordinal);
        }

        // 3. Reusing the exhausted join code immediately rejects with join_code_invalid
        using (var rejectDiag = new StringWriter())
        {
            var replayReq = new PairRequestPayload
            {
                RequestId = "pair_auto_replay",
                AgentId = "agent-auto",
                DeviceLabel = "laptop-auto",
                ConfirmCode = "333444",
                ExpiresAt = now.AddMinutes(2).ToString("O"),
                ClientDeviceId = "dev-client-01",
                ClientKeyAlgorithm = "ed25519",
                ClientPublicKey = clientKeys.PublicKeyBase64Url,
                ClientFingerprint = clientKeys.Fingerprint,
                ClientProof = validClientProof,
                ClientProofIssuedAt = issuedAt,
                JoinProof = validJoinProof,
            };

            var rejected = authService.HandlePairRequest(replayReq, rejectDiag);
            Assert.NotNull(rejected);
            Assert.False(rejected!.Approved);
            Assert.Equal(MirrorErrorCodes.JoinCodeInvalid, rejected.Reason);

            var rejectText = rejectDiag.ToString();
            Assert.Contains("[mirror:pair_auto_rejected]", rejectText, StringComparison.Ordinal);
            Assert.DoesNotContain(issued.DisplayCode, rejectText, StringComparison.Ordinal);
            Assert.DoesNotContain(validJoinProof, rejectText, StringComparison.Ordinal);
        }

        // 4. Missing joinProof immediately rejects with join_code_invalid
        using (var missingDiag = new StringWriter())
        {
            var missingReq = new PairRequestPayload
            {
                RequestId = "pair_missing_join",
                AgentId = "agent-auto",
                DeviceLabel = "laptop-no-code",
                ConfirmCode = "444555",
                ExpiresAt = now.AddMinutes(2).ToString("O"),
                ClientDeviceId = "dev-client-02",
                ClientKeyAlgorithm = "ed25519",
                ClientPublicKey = clientKeys.PublicKeyBase64Url,
                ClientFingerprint = clientKeys.Fingerprint,
                ClientProof = Ed25519DeviceCrypto.SignBase64Url(
                    clientKeys.SeedBase64Url,
                    Ed25519DeviceCrypto.BuildPairProofMessage("agent-auto", "dev-client-02", "ed25519", clientKeys.PublicKeyBase64Url, issuedAt)),
                ClientProofIssuedAt = issuedAt,
                JoinProof = null,
            };

            var missingDecision = authService.HandlePairRequest(missingReq, missingDiag);
            Assert.False(missingDecision.Approved);
            Assert.Equal(MirrorErrorCodes.JoinCodeInvalid, missingDecision.Reason);
            Assert.Null(trustStore.FindTrustedDevice(dataDir, "dev-client-02"));
        }
    }

    [Fact]
    public async Task MirrorUpCommand_ListCodesClearCodesAndConflictFlags_WorkWithoutLeakingPlaintext()
    {
        var joinCodeStore = new JoinCodeStore();
        var profileStore = new MirrorProfileSettingsStore();
        var identityStore = new DeviceIdentityStore();
        var trustStore = new TrustedDeviceStore();
        var runtimeStore = new AgentRuntimeStateStore(isPidAlive: static _ => false);
        var controlPlane = new AgentControlPlane(runtimeStore, new AgentControlCommandStore(), trustStore, joinCodeStore);
        var serviceManager = new AgentServiceManager(new SystemServiceProcessRunner(), new SystemServicePlatformProvider(new FakeEnvironmentVariableProvider()), controlPlane);
        var agentRunner = new MirrorAgentRunner(new FakeWebSocketConnector((_, _) => throw new InvalidOperationException()));
        using var httpClient = new HttpClient();
        var relayHttp = new RelayHttpClient(httpClient);

        MirrorUpCommand CreateUpCommand() => new(
            relayHttp,
            identityStore,
            profileStore,
            agentRunner,
            new ToolCapabilityProber(),
            controlPlane,
            runtimeStore,
            serviceManager,
            joinCodeStore,
            new MirrorWorkspaceResolver(new FakeHomePlatformProvider(Path.Combine(_tempRoot, "fake-home"))));

        var seedCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var issued = joinCodeStore.Create(seedCtx.Paths.DataDirectory, "invite-node", ttlSeconds: 600, maxUses: 2, label: "ci-runner");
        var issuedCode = issued.DisplayCode;
        var codeId = issued.Record.Id;
        Assert.True(JoinCodeCrypto.TryNormalize(issuedCode, out var normalizedIssued));

        // 1. --list-codes in JSON & text MUST NEVER leak plaintext code or normalized code
        var listJsonCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var listCmd = CreateUpCommand();
        listCmd.ListCodes = true;
        Assert.Equal(ExitCodes.Success, await listCmd.ExecuteAsync(listJsonCtx));
        Assert.DoesNotContain(issuedCode, listJsonCtx.OutputWriter.StdoutText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(normalizedIssued, listJsonCtx.OutputWriter.StdoutText, StringComparison.OrdinalIgnoreCase);
        using (var doc = JsonDocument.Parse(listJsonCtx.OutputWriter.StdoutText))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("list-codes", doc.RootElement.GetProperty("action").GetString());
            var codes = doc.RootElement.GetProperty("codes");
            Assert.Equal(1, codes.GetArrayLength());
            Assert.Equal(codeId, codes[0].GetProperty("id").GetString());
            Assert.Equal("invite-node", codes[0].GetProperty("agentId").GetString());
            Assert.Equal(2, codes[0].GetProperty("remainingUses").GetInt32());
            Assert.Equal(0, codes[0].GetProperty("failedAttempts").GetInt32());
        }

        var listTextCtx = new FakeCommandContext(OutputFormat.Text, tempRoot: _tempRoot);
        Assert.Equal(ExitCodes.Success, await listCmd.ExecuteAsync(listTextCtx));
        Assert.Contains(codeId, listTextCtx.OutputWriter.StdoutText, StringComparison.Ordinal);
        Assert.DoesNotContain(issuedCode, listTextCtx.OutputWriter.StdoutText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(normalizedIssued, listTextCtx.OutputWriter.StdoutText, StringComparison.OrdinalIgnoreCase);

        // 2. --clear-codes removes matching codes
        var clearCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var clearCmd = CreateUpCommand();
        clearCmd.ClearCodes = true;
        clearCmd.AgentId = "invite-node";
        Assert.Equal(ExitCodes.Success, await clearCmd.ExecuteAsync(clearCtx));
        using (var doc = JsonDocument.Parse(clearCtx.OutputWriter.StdoutText))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("clear-codes", doc.RootElement.GetProperty("action").GetString());
            Assert.Equal(1, doc.RootElement.GetProperty("clearedCount").GetInt32());
        }

        Assert.Empty(joinCodeStore.ListActive(clearCtx.Paths.DataDirectory));

        // 3. Usage validation & mutual exclusion checks (all exit 2 / CommandUsageException)
        var conflictListClear = CreateUpCommand();
        conflictListClear.ListCodes = true;
        conflictListClear.ClearCodes = true;
        await Assert.ThrowsAsync<CommandUsageException>(() => conflictListClear.ExecuteAsync(clearCtx));

        var conflictListBg = CreateUpCommand();
        conflictListBg.ListCodes = true;
        conflictListBg.Background = true;
        await Assert.ThrowsAsync<CommandUsageException>(() => conflictListBg.ExecuteAsync(clearCtx));

        var conflictClearBg = CreateUpCommand();
        conflictClearBg.ClearCodes = true;
        conflictClearBg.Background = true;
        await Assert.ThrowsAsync<CommandUsageException>(() => conflictClearBg.ExecuteAsync(clearCtx));

        var eventsWithBg = CreateUpCommand();
        eventsWithBg.EventsJson = true;
        eventsWithBg.Background = true;
        await Assert.ThrowsAsync<CommandUsageException>(() => eventsWithBg.ExecuteAsync(clearCtx));

        var eventsWithList = CreateUpCommand();
        eventsWithList.EventsJson = true;
        eventsWithList.ListCodes = true;
        await Assert.ThrowsAsync<CommandUsageException>(() => eventsWithList.ExecuteAsync(clearCtx));

        var eventsWithClear = CreateUpCommand();
        eventsWithClear.EventsJson = true;
        eventsWithClear.ClearCodes = true;
        await Assert.ThrowsAsync<CommandUsageException>(() => eventsWithClear.ExecuteAsync(clearCtx));

        var badTtl = CreateUpCommand();
        badTtl.Relay = "https://relay.example.com";
        badTtl.JoinCodeTtlSeconds = 10;
        await Assert.ThrowsAsync<CommandUsageException>(() => badTtl.ExecuteAsync(clearCtx));

        var badUses = CreateUpCommand();
        badUses.Relay = "https://relay.example.com";
        badUses.JoinCodeUses = 25;
        await Assert.ThrowsAsync<CommandUsageException>(() => badUses.ExecuteAsync(clearCtx));
    }

    [Fact]
    public async Task MirrorJoinAndPairingService_WithJoinProofAndJoinCodeInvalid_WorkEndToEndWithoutSecretLeak()
    {
        var agentKeys = Ed25519DeviceCrypto.GenerateKeyPair();
        const string validJoinCode = "K7M9-P2XQ";
        const string badJoinCode = "W8R4-N3TV";

        string? lastReceivedJoinProof = null;
        string? lastReceivedClientDeviceId = null;
        string? lastReceivedClientPubKey = null;
        string? lastReceivedIssuedAt = null;
        var rejectWithInvalidJoinCode = false;
        var createCalls = 0;

        var fakeHandler = new InlineHttpMessageHandler(async (req, ct) =>
        {
            var path = req.RequestUri!.AbsolutePath;
            if (path == "/healthz")
            {
                return JsonResponse(System.Net.HttpStatusCode.OK, """{"status":"ok","mode":"http","version":"0.1.0","onlineAgents":1}""");
            }

            if (req.Method == HttpMethod.Post && path == "/v1/pairings")
            {
                var callId = Interlocked.Increment(ref createCalls);
                var body = await req.Content!.ReadAsStringAsync(ct);
                using var bodyDoc = JsonDocument.Parse(body);
                var root = bodyDoc.RootElement;
                lastReceivedJoinProof = root.TryGetProperty("joinProof", out var jp) ? jp.GetString() : null;
                lastReceivedClientDeviceId = root.GetProperty("clientDeviceId").GetString();
                lastReceivedClientPubKey = root.GetProperty("clientPublicKey").GetString();
                lastReceivedIssuedAt = root.GetProperty("clientProofIssuedAt").GetString();

                return JsonResponse(
                    System.Net.HttpStatusCode.OK,
                    JsonSerializer.Serialize(new
                    {
                        requestId = $"req_jc_{callId}",
                        agentId = root.GetProperty("agentId").GetString(),
                        confirmCode = "999888",
                        claimSecret = $"claim_jc_{callId}",
                        status = "pending",
                        expiresAt = DateTimeOffset.UtcNow.AddMinutes(2).ToString("O"),
                    }));
            }

            if (req.Method == HttpMethod.Get && path.StartsWith("/v1/pairings/req_jc_", StringComparison.Ordinal))
            {
                if (rejectWithInvalidJoinCode)
                {
                    return JsonResponse(
                        System.Net.HttpStatusCode.OK,
                        JsonSerializer.Serialize(new
                        {
                            requestId = path["/v1/pairings/".Length..],
                            agentId = "node-jc",
                            confirmCode = "999888",
                            status = "rejected",
                            reason = MirrorErrorCodes.JoinCodeInvalid,
                            expiresAt = DateTimeOffset.UtcNow.AddMinutes(2).ToString("O"),
                        }));
                }

                return JsonResponse(
                    System.Net.HttpStatusCode.OK,
                    JsonSerializer.Serialize(new
                    {
                        requestId = path["/v1/pairings/".Length..],
                        agentId = "node-jc",
                        confirmCode = "999888",
                        status = "approved",
                        grantId = "grt_fedcba9876543210fedcba98",
                        agentDeviceId = "dev-node-jc",
                        agentPublicKey = agentKeys.PublicKeyBase64Url,
                        agentFingerprint = agentKeys.Fingerprint,
                        expiresAt = DateTimeOffset.UtcNow.AddMinutes(2).ToString("O"),
                    }));
            }

            return new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        });
        const string relayBaseUrl = "http://127.0.0.1:18080";

        var pingConnector = new FakeWebSocketConnector(async (_uri, ct) =>
        {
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
                                Generation = 2,
                                RelayRttMs = 3,
                                ClientTsMs = ping.ClientTsMs,
                            }),
                        ct);
                    await serverChannel.CloseGracefullyAsync(WebSocketCloseStatus.NormalClosure, "ok", ct);
                }
            }, CancellationToken.None);

            await Task.CompletedTask;
            return new MirrorWebSocketFrameChannel(clientWs);
        });

        using var httpClient = new HttpClient(fakeHandler);
        var relayHttpClient = new RelayHttpClient(httpClient);
        var identityStore = new DeviceIdentityStore();
        var trustStore = new TrustedDeviceStore();
        var profileStore = new MirrorProfileSettingsStore();
        var pairingService = new MirrorPairingService(relayHttpClient, identityStore, trustStore);
        var pingService = new MirrorPingService(pingConnector);
        var emptyEnv = new FakeEnvironmentVariableProvider();

        // 1. mirror join <dmj1_...> submits verifiable joinProof and never leaks code/proof
        var validToken = JoinTokenCodec.Encode(relayBaseUrl, "node-jc", validJoinCode, agentKeys.Fingerprint);
        var ctx1 = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot) { ActiveProfile = "jc-client" };
        var cmd1 = new MirrorJoinCommand(relayHttpClient, identityStore, trustStore, profileStore, pairingService, pingService, emptyEnv)
        {
            Token = validToken,
            AllowCleartextFallback = true,
        };

        Assert.Equal(ExitCodes.Success, await cmd1.ExecuteAsync(ctx1));
        Assert.Equal(1, createCalls);
        Assert.NotNull(lastReceivedJoinProof);
        Assert.True(JoinCodeCrypto.VerifyProof(
            validJoinCode,
            "node-jc",
            lastReceivedClientDeviceId!,
            lastReceivedClientPubKey!,
            lastReceivedIssuedAt!,
            lastReceivedJoinProof));

        Assert.DoesNotContain(validJoinCode, ctx1.OutputWriter.StdoutText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(validJoinCode, ctx1.OutputWriter.StderrText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("K7M9P2XQ", ctx1.OutputWriter.StdoutText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("K7M9P2XQ", ctx1.OutputWriter.StderrText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(lastReceivedJoinProof!, ctx1.OutputWriter.StdoutText, StringComparison.Ordinal);
        Assert.DoesNotContain(lastReceivedJoinProof!, ctx1.OutputWriter.StderrText, StringComparison.Ordinal);

        // 2. join_code_invalid rejection returns 255 without leaking join code
        rejectWithInvalidJoinCode = true;
        var badToken = JoinTokenCodec.Encode(relayBaseUrl, "node-jc", badJoinCode, agentKeys.Fingerprint);
        var rejectCtx = new FakeCommandContext(OutputFormat.Json, secretStore: ctx1.SecretStore, tempRoot: Path.Combine(_tempRoot, "jc-reject")) { ActiveProfile = "jc-client" };
        var rejectCmd = new MirrorJoinCommand(relayHttpClient, identityStore, trustStore, profileStore, pairingService, pingService, emptyEnv)
        {
            Token = badToken,
            AllowCleartextFallback = true,
        };
        var rejectExit = await rejectCmd.ExecuteAsync(rejectCtx);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, rejectExit);
        Assert.Contains("[mirror:join_code_invalid]", rejectCtx.OutputWriter.StderrText, StringComparison.Ordinal);
        Assert.DoesNotContain(badJoinCode, rejectCtx.OutputWriter.StderrText, StringComparison.OrdinalIgnoreCase);
        using (var doc = JsonDocument.Parse(rejectCtx.OutputWriter.StdoutText))
        {
            Assert.Equal(MirrorErrorCodes.JoinCodeInvalid, doc.RootElement.GetProperty("errorCode").GetString());
        }
    }

    private static HttpResponseMessage JsonResponse(System.Net.HttpStatusCode statusCode, string json)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
        };
    }

    private sealed class FakeHomePlatformProvider(string userHomeDirectory) : IServicePlatformProvider
    {
        public ServicePlatformKind Platform => ServicePlatformKind.Linux;

        public string UserHomeDirectory => userHomeDirectory;

        public string? XdgConfigHome => null;

        public string? LocalAppDataDirectory => null;

        public string? CurrentProcessPath => null;

        public string? DotrackHomeOverride => null;
    }

    private sealed class InlineHttpMessageHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return handler(request, cancellationToken);
        }
    }
}
