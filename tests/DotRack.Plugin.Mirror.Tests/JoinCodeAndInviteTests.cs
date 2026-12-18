using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;
using DotRack.Abstractions.Commands;
using DotRack.Abstractions.Output;
using DotRack.Plugin.Mirror.Agent;
using DotRack.Plugin.Mirror.Commands;
using DotRack.Plugin.Mirror.Configuration;
using DotRack.Plugin.Mirror.Device;
using DotRack.Plugin.Mirror.Policy;
using DotRack.Plugin.Mirror.Protocol;
using DotRack.Plugin.Mirror.Relay;
using DotRack.Plugin.Mirror.Security;
using DotRack.Plugin.Mirror.Tests.TestHelpers;
using Xunit;

namespace DotRack.Plugin.Mirror.Tests;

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
    public async Task JoinCodeStore_SingleUseMultiUseExpiryLockoutAndConcurrentConsume_WorkAtomically()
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

        // 5. Concurrent consume race on a single-use code allows strictly 1 winner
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

            // Persisted directly to trusted-devices.json; pending-pairings.json remains empty
            var trusted = trustStore.FindTrustedDevice(dataDir, "dev-client-01");
            Assert.NotNull(trusted);
            Assert.Equal(decision.GrantId, trusted!.GrantId);
            Assert.Empty(trustStore.ListPendingPairings(dataDir, now: now));

            var diagText = okDiag.ToString();
            Assert.Contains("[mirror:pair_auto_approved]", diagText, StringComparison.Ordinal);
            Assert.DoesNotContain(issued.DisplayCode, diagText, StringComparison.Ordinal);
            Assert.DoesNotContain(issued.Record.NormalizedCode, diagText, StringComparison.Ordinal);
            Assert.DoesNotContain(validJoinProof, diagText, StringComparison.Ordinal);
        }

        // 3. Reusing the exhausted join code immediately rejects with join_code_invalid and never queues pending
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
            Assert.Empty(trustStore.ListPendingPairings(dataDir, now: now));

            var rejectText = rejectDiag.ToString();
            Assert.Contains("[mirror:pair_auto_rejected]", rejectText, StringComparison.Ordinal);
            Assert.DoesNotContain(issued.DisplayCode, rejectText, StringComparison.Ordinal);
            Assert.DoesNotContain(validJoinProof, rejectText, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task MirrorInviteCommand_CreatesListsWithoutPlaintextAndClears()
    {
        var joinCodeStore = new JoinCodeStore();
        var profileStore = new MirrorProfileSettingsStore();

        var createCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var createCmd = new MirrorInviteCommand(joinCodeStore, profileStore)
        {
            AgentId = "invite-node",
            Relay = "https://relay.example.com",
            TtlSeconds = 600,
            MaxUses = 2,
            Label = "ci-runner",
        };

        Assert.Equal(ExitCodes.Success, await createCmd.ExecuteAsync(createCtx));
        string issuedCode;
        string codeId;
        using (var doc = JsonDocument.Parse(createCtx.OutputWriter.StdoutText))
        {
            var root = doc.RootElement;
            Assert.True(root.GetProperty("ok").GetBoolean());
            Assert.Equal("create", root.GetProperty("action").GetString());
            issuedCode = root.GetProperty("joinCode").GetString()!;
            codeId = root.GetProperty("id").GetString()!;
            Assert.Equal(2, root.GetProperty("maxUses").GetInt32());
            Assert.Equal(
                $"dotrack mirror setup client -r https://relay.example.com -t invite-node --join-code {issuedCode}",
                root.GetProperty("clientCommand").GetString());
        }

        Assert.True(JoinCodeCrypto.TryNormalize(issuedCode, out var normalizedIssued));

        // --list in JSON & text MUST NEVER leak plaintext code or normalized code
        var listJsonCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var listCmd = new MirrorInviteCommand(joinCodeStore, profileStore) { List = true };
        Assert.Equal(ExitCodes.Success, await listCmd.ExecuteAsync(listJsonCtx));
        Assert.DoesNotContain(issuedCode, listJsonCtx.OutputWriter.StdoutText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(normalizedIssued, listJsonCtx.OutputWriter.StdoutText, StringComparison.OrdinalIgnoreCase);
        using (var doc = JsonDocument.Parse(listJsonCtx.OutputWriter.StdoutText))
        {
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

        // --clear removes matching codes
        var clearCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var clearCmd = new MirrorInviteCommand(joinCodeStore, profileStore) { Clear = true, AgentId = "invite-node" };
        Assert.Equal(ExitCodes.Success, await clearCmd.ExecuteAsync(clearCtx));
        using (var doc = JsonDocument.Parse(clearCtx.OutputWriter.StdoutText))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("cleared").GetInt32());
        }

        Assert.Empty(joinCodeStore.ListActive(clearCtx.Paths.DataDirectory));

        // Usage validation checks
        await Assert.ThrowsAsync<CommandUsageException>(() =>
            new MirrorInviteCommand(joinCodeStore, profileStore) { List = true, Clear = true }.ExecuteAsync(clearCtx));
        await Assert.ThrowsAsync<CommandUsageException>(() =>
            new MirrorInviteCommand(joinCodeStore, profileStore) { TtlSeconds = 10 }.ExecuteAsync(clearCtx));
        await Assert.ThrowsAsync<CommandUsageException>(() =>
            new MirrorInviteCommand(joinCodeStore, profileStore) { MaxUses = 25 }.ExecuteAsync(clearCtx));
    }

    [Fact]
    public async Task SetupAgentCommand_DefaultJoinCodeAndNoJoinCodeAndTtlBounds_WorkAsSpecified()
    {
        await using var mockServer = new LocalHttpMockServer(req =>
            req.Path == "/healthz"
                ? MockHttpResponse.Json(200, """{"status":"ok","mode":"http","version":"0.1.0","onlineAgents":0}""")
                : MockHttpResponse.Text(404, "not found"));

        using var httpClient = new HttpClient();
        var relayHttpClient = new RelayHttpClient(httpClient);
        var identityStore = new DeviceIdentityStore();
        var profileStore = new MirrorProfileSettingsStore();
        var joinCodeStore = new JoinCodeStore();
        var agentRunner = new MirrorAgentRunner(new FakeWebSocketConnector((_, _) => throw new InvalidOperationException()));
        var credResolver = new MirrorCredentialResolver(new FakeEnvironmentVariableProvider());
        var prober = new ToolCapabilityProber();

        // 1. Default setup agent issues a one-time join code and includes --join-code in nextClientCommand
        var ctxDefault = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var cmdDefault = new MirrorSetupAgentCommand(relayHttpClient, identityStore, profileStore, agentRunner, credResolver, prober, joinCodeStore)
        {
            Relay = mockServer.BaseUri.ToString(),
            AgentId = "setup-join-node",
            JoinCodeTtlSeconds = 180,
            AllowCleartextFallback = true,
        };

        Assert.Equal(ExitCodes.Success, await cmdDefault.ExecuteAsync(ctxDefault));
        using (var doc = JsonDocument.Parse(ctxDefault.OutputWriter.StdoutText))
        {
            var root = doc.RootElement;
            var joinCode = root.GetProperty("joinCode").GetString();
            Assert.False(string.IsNullOrWhiteSpace(joinCode));
            Assert.True(JoinCodeCrypto.TryNormalize(joinCode, out _));
            Assert.False(string.IsNullOrWhiteSpace(root.GetProperty("joinCodeExpiresAt").GetString()));
            Assert.Equal(
                $"dotrack mirror setup client -r {mockServer.BaseUri.ToString().TrimEnd('/')} -t setup-join-node --join-code {joinCode}",
                root.GetProperty("nextClientCommand").GetString());
        }

        Assert.Single(joinCodeStore.ListActive(ctxDefault.Paths.DataDirectory, "setup-join-node"));
        joinCodeStore.Clear(ctxDefault.Paths.DataDirectory);

        // 2. --no-join-code skips generating any join code
        var ctxNoCode = new FakeCommandContext(OutputFormat.Json, secretStore: ctxDefault.SecretStore, tempRoot: _tempRoot);
        var cmdNoCode = new MirrorSetupAgentCommand(relayHttpClient, identityStore, profileStore, agentRunner, credResolver, prober, joinCodeStore)
        {
            Relay = mockServer.BaseUri.ToString(),
            AgentId = "setup-join-node",
            NoJoinCode = true,
            AllowCleartextFallback = true,
        };

        Assert.Equal(ExitCodes.Success, await cmdNoCode.ExecuteAsync(ctxNoCode));
        using (var doc = JsonDocument.Parse(ctxNoCode.OutputWriter.StdoutText))
        {
            var root = doc.RootElement;
            Assert.Equal(JsonValueKind.Null, root.GetProperty("joinCode").ValueKind);
            Assert.Equal(
                $"dotrack mirror setup client -r {mockServer.BaseUri.ToString().TrimEnd('/')} -t setup-join-node",
                root.GetProperty("nextClientCommand").GetString());
        }

        Assert.Empty(joinCodeStore.ListActive(ctxNoCode.Paths.DataDirectory, "setup-join-node"));

        // 3. Out-of-range --join-code-ttl throws CommandUsageException (exit 2)
        await Assert.ThrowsAsync<CommandUsageException>(() =>
            new MirrorSetupAgentCommand(relayHttpClient, identityStore, profileStore, agentRunner, credResolver, prober, joinCodeStore)
            {
                Relay = mockServer.BaseUri.ToString(),
                JoinCodeTtlSeconds = 15,
            }.ExecuteAsync(ctxNoCode));
    }

    [Fact]
    public async Task ClientSetupAndPair_WithJoinCodeCliStdinEnvAndJoinCodeInvalid_WorkEndToEndWithoutSecretLeak()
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

        // 1. setup client --join-code <code > submits verifiable joinProof and never leaks code/proof
        var ctx1 = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot) { ActiveProfile = "jc-client" };
        var cmd1 = new MirrorSetupClientCommand(relayHttpClient, identityStore, trustStore, profileStore, pairingService, pingService, emptyEnv)
        {
            Relay = relayBaseUrl,
            Target = "node-jc",
            JoinCode = "  k7m9 p2xq ",
            AllowCleartextFallback = true,
            PollInterval = TimeSpan.FromMilliseconds(15),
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

        // 2. Idempotent re-run when already paired (even with --join-code) skips re-pairing; --force-pair re-pairs
        var ctx2 = new FakeCommandContext(OutputFormat.Json, secretStore: ctx1.SecretStore, tempRoot: _tempRoot) { ActiveProfile = "jc-client" };
        var cmd2 = new MirrorSetupClientCommand(relayHttpClient, identityStore, trustStore, profileStore, pairingService, pingService, emptyEnv)
        {
            JoinCode = validJoinCode,
            PollInterval = TimeSpan.FromMilliseconds(15),
        };
        Assert.Equal(ExitCodes.Success, await cmd2.ExecuteAsync(ctx2));
        Assert.Equal(1, createCalls);
        using (var doc = JsonDocument.Parse(ctx2.OutputWriter.StdoutText))
        {
            Assert.True(doc.RootElement.GetProperty("alreadyPaired").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("paired").GetBoolean());
        }

        // 3. mirror pair --join-code - reads join code from ICommandStreams.StandardInput
        var pairStdinCtx = new FakeCommandContext(
            OutputFormat.Json,
            stdinText: validJoinCode + "\n",
            secretStore: ctx1.SecretStore,
            tempRoot: _tempRoot);
        var pairStdinCmd = new MirrorPairCommand(pairingService, emptyEnv)
        {
            Relay = relayBaseUrl,
            Target = "node-jc",
            JoinCode = "-",
            AllowCleartextFallback = true,
            PollInterval = TimeSpan.FromMilliseconds(15),
        };
        Assert.Equal(ExitCodes.Success, await pairStdinCmd.ExecuteAsync(pairStdinCtx));
        Assert.Equal(2, createCalls);
        Assert.True(JoinCodeCrypto.VerifyProof(
            validJoinCode,
            "node-jc",
            lastReceivedClientDeviceId!,
            lastReceivedClientPubKey!,
            lastReceivedIssuedAt!,
            lastReceivedJoinProof));

        // 4. Environment variable DOTRACK_MIRROR_JOIN_CODE fallback + join_code_invalid rejection returns 255
        rejectWithInvalidJoinCode = true;
        var envWithBadCode = new FakeEnvironmentVariableProvider(new Dictionary<string, string?>
        {
            [MirrorSecretKeys.EnvJoinCode] = badJoinCode,
        });
        var rejectCtx = new FakeCommandContext(OutputFormat.Json, secretStore: ctx1.SecretStore, tempRoot: _tempRoot) { ActiveProfile = "jc-client" };
        var rejectCmd = new MirrorSetupClientCommand(relayHttpClient, identityStore, trustStore, profileStore, pairingService, pingService, envWithBadCode)
        {
            ForcePair = true,
            PollInterval = TimeSpan.FromMilliseconds(15),
        };
        var rejectExit = await rejectCmd.ExecuteAsync(rejectCtx);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, rejectExit);
        Assert.Contains("[mirror:join_code_invalid]", rejectCtx.OutputWriter.StderrText, StringComparison.Ordinal);
        Assert.DoesNotContain(badJoinCode, rejectCtx.OutputWriter.StderrText, StringComparison.OrdinalIgnoreCase);
        using (var doc = JsonDocument.Parse(rejectCtx.OutputWriter.StdoutText))
        {
            Assert.Equal(MirrorErrorCodes.JoinCodeInvalid, doc.RootElement.GetProperty("errorCode").GetString());
        }

        // 5. Validation & conflict errors exit 2 (CommandUsageException)
        await Assert.ThrowsAsync<CommandUsageException>(() =>
            new MirrorSetupClientCommand(relayHttpClient, identityStore, trustStore, profileStore, pairingService, pingService, emptyEnv)
            {
                Relay = relayBaseUrl,
                Target = "node-jc",
                JoinCode = "INVALID-0O1IL",
            }.ExecuteAsync(rejectCtx));

        await Assert.ThrowsAsync<CommandUsageException>(() =>
            new MirrorSetupClientCommand(relayHttpClient, identityStore, trustStore, profileStore, pairingService, pingService, emptyEnv)
            {
                Relay = relayBaseUrl,
                Target = "node-jc",
                JoinCode = validJoinCode,
                NoPair = true,
            }.ExecuteAsync(rejectCtx));
    }

    private static HttpResponseMessage JsonResponse(System.Net.HttpStatusCode statusCode, string json)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
        };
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
