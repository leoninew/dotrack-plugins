using System.Globalization;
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
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Relay;
using Dotrack.Plugin.Mirror.Security;
using Dotrack.Plugin.Mirror.Tests.TestHelpers;
using Xunit;

namespace Dotrack.Plugin.Mirror.Tests;

public sealed class DeviceAuthPairingAndRevocationTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "dotrack-mirror-stage2-t04-tests", Guid.NewGuid().ToString("N"));

    public DeviceAuthPairingAndRevocationTests()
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
    public async Task MirrorPairingService_SuccessRejectedExpiredAndRateLimited_FollowExactRelayContract()
    {
        var identityStore = new DeviceIdentityStore();
        var trustStore = new TrustedDeviceStore();
        var secrets = new InMemorySecretStore();
        var joinCode = JoinCodeCrypto.Generate();
        Assert.True(JoinCodeCrypto.TryNormalize(joinCode, out var normalizedJoinCode));

        const string expectedClaimSecret = "claim_secret_0123456789abcdef0123456789abcdef";
        const string expectedRequestId = "pair_0123456789abcdef0123456789abcdef";
        const string expectedGrantId = "grt_0123456789abcdef01234567";

        // 1. Success flow: auto-inits device, sends valid Ed25519 pair-proof + joinProof,
        // polls pending -> approved with X-Mirror-Claim-Secret, saves paired-targets.json.
        var pollCount = 0;
        string? capturedClaimHeader = null;
        CreatePairingRequest? capturedCreateReq = null;

        var mockHttp = new MockRelayHttpClient
        {
            OnCreatePairing = (_, req) =>
            {
                capturedCreateReq = req;
                return Task.FromResult(new CreatePairingResponse
                {
                    RequestId = expectedRequestId,
                    AgentId = req.AgentId,
                    ConfirmCode = "482913",
                    ClaimSecret = expectedClaimSecret,
                    Status = "pending",
                    ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2).ToString("O"),
                });
            },
            OnGetPairingStatus = (_, reqId, claim) =>
            {
                Assert.Equal(expectedRequestId, reqId);
                capturedClaimHeader = claim;
                pollCount++;
                var status = pollCount == 1 ? "pending" : "approved";
                return Task.FromResult(new PairingStatusResponse
                {
                    RequestId = reqId,
                    AgentId = "build-linux-01",
                    ConfirmCode = "482913",
                    Status = status,
                    GrantId = status == "approved" ? expectedGrantId : null,
                    ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2).ToString("O"),
                });
            },
        };

        var pairingService = new MirrorPairingService(mockHttp, identityStore, trustStore);
        var ctx = new FakeCommandContext(OutputFormat.Json, secretStore: secrets, tempRoot: _tempRoot);
        var outcome = await pairingService.PairAsync(
            new MirrorPairingRequest
            {
                RelayBaseUri = new Uri("https://relay.example.com"),
                TargetAgentId = "build-linux-01",
                Label = "leon-laptop",
                NormalizedJoinCode = normalizedJoinCode,
                AllowCleartextFallback = true,
                PollInterval = TimeSpan.FromMilliseconds(10),
            },
            ctx);

        Assert.True(outcome.Ok);
        Assert.Equal(ExitCodes.Success, outcome.ExitCode);
        Assert.Equal("approved", outcome.Status);
        Assert.Equal(expectedGrantId, outcome.GrantId);
        Assert.Equal(expectedClaimSecret, capturedClaimHeader);
        Assert.NotNull(capturedCreateReq);
        Assert.Equal("ed25519", capturedCreateReq.ClientKeyAlgorithm);
        Assert.False(string.IsNullOrWhiteSpace(capturedCreateReq.JoinProof));

        // Verify both clientProof and joinProof sent in POST /v1/pairings are cryptographically valid!
        var canonical = Ed25519DeviceCrypto.BuildPairProofMessage(
            capturedCreateReq.AgentId,
            capturedCreateReq.ClientDeviceId,
            capturedCreateReq.ClientKeyAlgorithm,
            capturedCreateReq.ClientPublicKey,
            capturedCreateReq.ClientProofIssuedAt);
        Assert.True(Ed25519DeviceCrypto.VerifyBase64Url(capturedCreateReq.ClientPublicKey, canonical, capturedCreateReq.ClientProof));
        Assert.True(JoinCodeCrypto.VerifyProof(
            joinCode,
            capturedCreateReq.AgentId,
            capturedCreateReq.ClientDeviceId,
            capturedCreateReq.ClientPublicKey,
            capturedCreateReq.ClientProofIssuedAt,
            capturedCreateReq.JoinProof));

        // Saved to paired-targets.json
        var saved = trustStore.TryGetPairedTarget(ctx.Paths.DataDirectory, "build-linux-01");
        Assert.NotNull(saved);
        Assert.Equal(expectedGrantId, saved.GrantId);

        // 2. Rejected flow -> exit 255 + pairing_rejected
        mockHttp.OnGetPairingStatus = (_, reqId, _) => Task.FromResult(new PairingStatusResponse
        {
            RequestId = reqId,
            AgentId = "build-linux-01",
            ConfirmCode = "482913",
            Status = "rejected",
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(2).ToString("O"),
        });

        var rejectCtx = new FakeCommandContext(OutputFormat.Json, secretStore: secrets, tempRoot: _tempRoot);
        var rejectOutcome = await pairingService.PairAsync(
            new MirrorPairingRequest
            {
                RelayBaseUri = new Uri("https://relay.example.com"),
                TargetAgentId = "build-linux-01",
                NormalizedJoinCode = normalizedJoinCode,
                AllowCleartextFallback = true,
                PollInterval = TimeSpan.FromMilliseconds(10),
            },
            rejectCtx);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, rejectOutcome.ExitCode);
        Assert.Equal(MirrorErrorCodes.PairingRejected, rejectOutcome.ErrorCode);

        // 3. Expired flow -> exit 255 + pairing_expired
        mockHttp.OnGetPairingStatus = (_, reqId, _) => Task.FromResult(new PairingStatusResponse
        {
            RequestId = reqId,
            AgentId = "build-linux-01",
            ConfirmCode = "482913",
            Status = "expired",
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1).ToString("O"),
        });

        var expiredCtx = new FakeCommandContext(OutputFormat.Json, secretStore: secrets, tempRoot: _tempRoot);
        var expiredOutcome = await pairingService.PairAsync(
            new MirrorPairingRequest
            {
                RelayBaseUri = new Uri("https://relay.example.com"),
                TargetAgentId = "build-linux-01",
                NormalizedJoinCode = normalizedJoinCode,
                AllowCleartextFallback = true,
                PollInterval = TimeSpan.FromMilliseconds(10),
            },
            expiredCtx);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, expiredOutcome.ExitCode);
        Assert.Equal(MirrorErrorCodes.PairingExpired, expiredOutcome.ErrorCode);

        // 4. Rate limited on POST /v1/pairings -> exit 255 + pairing_rate_limited
        mockHttp.OnCreatePairing = (_, _) => throw new RelayRequestException(
            MirrorErrorCodes.PairingRateLimited,
            "Too many requests",
            HttpStatusCode.TooManyRequests);

        var rateCtx = new FakeCommandContext(OutputFormat.Json, secretStore: secrets, tempRoot: _tempRoot);
        var rateOutcome = await pairingService.PairAsync(
            new MirrorPairingRequest
            {
                RelayBaseUri = new Uri("https://relay.example.com"),
                TargetAgentId = "build-linux-01",
                NormalizedJoinCode = normalizedJoinCode,
                AllowCleartextFallback = true,
                PollInterval = TimeSpan.FromMilliseconds(10),
            },
            rateCtx);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, rateOutcome.ExitCode);
        Assert.Equal(MirrorErrorCodes.PairingRateLimited, rateOutcome.ErrorCode);
    }

    [Fact]
    public void DeviceAuthService_ValidatesPairProofAndMandatoryJoinProof_PreventsChallengeReplay_AndEnforcesOfflineRevocation()
    {
        var trustStore = new TrustedDeviceStore();
        var joinCodeStore = new JoinCodeStore();
        var dataDir = Path.Combine(_tempRoot, "agent-auth-svc");
        var currentNow = new DateTimeOffset(2026, 12, 17, 6, 0, 0, TimeSpan.Zero);
        var authService = new DeviceAuthService(trustStore, dataDir, "agent-z1", () => currentNow, joinCodeStore: joinCodeStore);

        var kp = Ed25519DeviceCrypto.GenerateKeyPair();
        const string clientDeviceId = "dev-aabbccdd11223344";
        using var stderr = new StringWriter();

        // 1. Invalid pair-proof (tampered signature) is rejected immediately
        var issuedAt = currentNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var validMsg = Ed25519DeviceCrypto.BuildPairProofMessage("agent-z1", clientDeviceId, "ed25519", kp.PublicKeyBase64Url, issuedAt);
        var validProof = Ed25519DeviceCrypto.SignBase64Url(kp.SeedBase64Url, validMsg);

        Assert.True(Ed25519DeviceCrypto.TryBase64UrlDecode(validProof, out var rawSig));
        rawSig[0] ^= 0xFF;
        var badProof = Ed25519DeviceCrypto.Base64UrlEncode(rawSig);

        var badDecision = authService.HandlePairRequest(new PairRequestPayload
        {
            RequestId = "pair_bad_proof",
            AgentId = "agent-z1",
            DeviceLabel = "attacker",
            ConfirmCode = "111222",
            ExpiresAt = currentNow.AddMinutes(2).ToString("O"),
            ClientDeviceId = clientDeviceId,
            ClientKeyAlgorithm = "ed25519",
            ClientPublicKey = kp.PublicKeyBase64Url,
            ClientFingerprint = kp.Fingerprint,
            ClientProof = badProof,
            ClientProofIssuedAt = issuedAt,
        }, stderr);

        Assert.False(badDecision.Approved);
        Assert.Equal("invalid_proof", badDecision.Reason);

        // 2. Stale timestamp (> 300s skew) is rejected immediately
        var staleIssuedAt = currentNow.AddSeconds(-305).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var staleMsg = Ed25519DeviceCrypto.BuildPairProofMessage("agent-z1", clientDeviceId, "ed25519", kp.PublicKeyBase64Url, staleIssuedAt);
        var staleDecision = authService.HandlePairRequest(new PairRequestPayload
        {
            RequestId = "pair_stale",
            AgentId = "agent-z1",
            DeviceLabel = "stale",
            ConfirmCode = "333444",
            ExpiresAt = currentNow.AddMinutes(2).ToString("O"),
            ClientDeviceId = clientDeviceId,
            ClientKeyAlgorithm = "ed25519",
            ClientPublicKey = kp.PublicKeyBase64Url,
            ClientFingerprint = kp.Fingerprint,
            ClientProof = Ed25519DeviceCrypto.SignBase64Url(kp.SeedBase64Url, staleMsg),
            ClientProofIssuedAt = staleIssuedAt,
        }, stderr);

        Assert.False(staleDecision.Approved);
        Assert.Equal("invalid_proof", staleDecision.Reason);

        // 3. Valid clientProof WITHOUT joinProof is immediately rejected with join_code_invalid (no 6-digit manual fallback!)
        var missingJoinDecision = authService.HandlePairRequest(new PairRequestPayload
        {
            RequestId = "pair_missing_join_proof",
            AgentId = "agent-z1",
            DeviceLabel = "legacy-client",
            ConfirmCode = "556677",
            ExpiresAt = currentNow.AddMinutes(2).ToString("O"),
            ClientDeviceId = clientDeviceId,
            ClientKeyAlgorithm = "ed25519",
            ClientPublicKey = kp.PublicKeyBase64Url,
            ClientFingerprint = kp.Fingerprint,
            ClientProof = validProof,
            ClientProofIssuedAt = issuedAt,
            JoinProof = null,
        }, stderr);

        Assert.False(missingJoinDecision.Approved);
        Assert.Equal(MirrorErrorCodes.JoinCodeInvalid, missingJoinDecision.Reason);
        Assert.Null(trustStore.FindTrustedDevice(dataDir, clientDeviceId));

        // Before approval, challenge fails with device_not_trusted
        var untrustedRes = authService.HandleChallenge(new DeviceAuthChallengePayload
        {
            RequestId = "rpc_untrusted",
            AgentId = "agent-z1",
            ClientDeviceId = clientDeviceId,
        });
        Assert.False(untrustedRes.Ok);
        Assert.Equal(MirrorErrorCodes.DeviceNotTrusted, untrustedRes.ErrorCode);

        // 4. Valid clientProof + valid joinProof auto-approves immediately and persists to trusted-devices.json
        var issuedCode = joinCodeStore.Create(dataDir, "agent-z1", ttlSeconds: 300, maxUses: 1, now: currentNow);
        var validJoinProof = JoinCodeCrypto.ComputeProof(issuedCode.DisplayCode, "agent-z1", clientDeviceId, kp.PublicKeyBase64Url, issuedAt);
        var approvedDecision = authService.HandlePairRequest(new PairRequestPayload
        {
            RequestId = "pair_valid_join_01",
            AgentId = "agent-z1",
            DeviceLabel = "trusted-laptop",
            ConfirmCode = "556677",
            ExpiresAt = currentNow.AddMinutes(2).ToString("O"),
            ClientDeviceId = clientDeviceId,
            ClientKeyAlgorithm = "ed25519",
            ClientPublicKey = kp.PublicKeyBase64Url,
            ClientFingerprint = kp.Fingerprint,
            ClientProof = validProof,
            ClientProofIssuedAt = issuedAt,
            JoinProof = validJoinProof,
        }, stderr);

        Assert.True(approvedDecision.Approved);
        Assert.False(string.IsNullOrWhiteSpace(approvedDecision.GrantId));
        var approvedGrantId = approvedDecision.GrantId!;

        // 5. Issue challenge and exchange -> succeeds once, REPLAY immediately fails with challenge_expired!
        var ch = authService.HandleChallenge(new DeviceAuthChallengePayload
        {
            RequestId = "rpc_ch1",
            AgentId = "agent-z1",
            ClientDeviceId = clientDeviceId,
        });
        Assert.True(ch.Ok);
        Assert.StartsWith("chl_", ch.ChallengeId!, StringComparison.Ordinal);

        var authMsg = Ed25519DeviceCrypto.BuildDeviceAuthMessage("agent-z1", clientDeviceId, ch.ChallengeId!, ch.Nonce!);
        var authSig = Ed25519DeviceCrypto.SignBase64Url(kp.SeedBase64Url, authMsg);

        var ex1 = authService.HandleExchange(new DeviceAuthExchangePayload
        {
            RequestId = "rpc_ex1",
            AgentId = "agent-z1",
            ChallengeId = ch.ChallengeId!,
            ClientDeviceId = clientDeviceId,
            Signature = authSig,
        });
        Assert.True(ex1.Ok);
        Assert.Equal(approvedGrantId, ex1.GrantId);
        Assert.StartsWith("mdt_", ex1.DeviceToken!, StringComparison.Ordinal);

        // Replay exact same challengeId -> MUST fail with challenge_expired
        var exReplay = authService.HandleExchange(new DeviceAuthExchangePayload
        {
            RequestId = "rpc_ex_replay",
            AgentId = "agent-z1",
            ChallengeId = ch.ChallengeId!,
            ClientDeviceId = clientDeviceId,
            Signature = authSig,
        });
        Assert.False(exReplay.Ok);
        Assert.Equal(MirrorErrorCodes.ChallengeExpired, exReplay.ErrorCode);

        // Token validates cleanly right now
        var valOk = authService.ValidateDeviceAuthToken(clientDeviceId, ex1.DeviceToken);
        Assert.True(valOk.IsValid);
        Assert.Equal(approvedGrantId, valOk.GrantId);

        // 6. Offline revocation directly on disk immediately rejects token with device_revoked even without polling!
        trustStore.RevokeDevice(dataDir, approvedGrantId, currentNow);
        var valRevoked = authService.ValidateDeviceAuthToken(clientDeviceId, ex1.DeviceToken);
        Assert.False(valRevoked.IsValid);
        Assert.Equal(MirrorErrorCodes.DeviceRevoked, valRevoked.ErrorCode);

        // Subsequent challenge also returns device_revoked
        var chRevoked = authService.HandleChallenge(new DeviceAuthChallengePayload
        {
            RequestId = "rpc_ch_revoked",
            AgentId = "agent-z1",
            ClientDeviceId = clientDeviceId,
        });
        Assert.False(chRevoked.Ok);
        Assert.Equal(MirrorErrorCodes.DeviceRevoked, chRevoked.ErrorCode);
    }

    [Fact]
    public async Task MirrorExecCommand_SilentDeviceAuth_CachesReusesAutoRefreshesAndClearsOnRevoke()
    {
        var identityStore = new DeviceIdentityStore();
        var trustStore = new TrustedDeviceStore();
        var secrets = new InMemorySecretStore();
        var clientDataDir = Path.Combine(_tempRoot, "client-data");

        var init = identityStore.EnsureInitialized(
            clientDataDir,
            secrets,
            new DeviceInitOptions { DeviceId = "dev-exec-client01", Label = "exec-box", AllowCleartextFallback = true });

        trustStore.SavePairedTarget(clientDataDir, new PairedTargetRecord
        {
            AgentId = "prod-node-01",
            RelayUrl = "https://relay.example.com",
            GrantId = "grt_0123456789abcdef01234567",
            ClientDeviceId = init.Identity.DeviceId,
            DeviceFingerprint = init.Identity.Fingerprint,
            PairedAt = DateTimeOffset.UtcNow.ToString("O"),
        });

        var challengeCalls = 0;
        var exchangeCalls = 0;
        var tokenCounter = 0;

        var mockHttp = new MockRelayHttpClient
        {
            OnChallenge = (_, req) =>
            {
                challengeCalls++;
                Assert.Equal("prod-node-01", req.AgentId);
                Assert.Equal(init.Identity.DeviceId, req.ClientDeviceId);
                return Task.FromResult(new DeviceAuthChallengeResponse
                {
                    ChallengeId = $"chl_{challengeCalls:d24}",
                    Nonce = $"nonce_{challengeCalls:d16}",
                    AgentId = req.AgentId,
                    ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(30).ToString("O"),
                });
            },
            OnExchange = (_, req) =>
            {
                exchangeCalls++;
                // Verify client signed challenge with its Ed25519 private key
                var expectedMsg = Ed25519DeviceCrypto.BuildDeviceAuthMessage(
                    req.AgentId,
                    req.ClientDeviceId,
                    req.ChallengeId,
                    $"nonce_{challengeCalls:d16}");
                Assert.True(Ed25519DeviceCrypto.VerifyBase64Url(init.Identity.PublicKey, expectedMsg, req.Signature));

                var issuedToken = $"mdt_issued_token_{++tokenCounter}";
                return Task.FromResult(new DeviceAuthExchangeResponse
                {
                    Status = "authorized",
                    AgentId = req.AgentId,
                    GrantId = "grt_0123456789abcdef01234567",
                    DeviceToken = issuedToken,
                    ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10).ToString("O"),
                });
            },
        };

        var wsAttempts = 0;
        var rejectFirstTokenAsExpired = false;
        var rejectAsRevoked = false;
        var observedTokens = new List<string?>();

        var connector = new FakeWebSocketConnector((_, _) =>
        {
            wsAttempts++;
            var (clientWs, serverWs) = InMemoryWebSocket.CreatePair();
            _ = Task.Run(async () =>
            {
                await using var srv = new MirrorWebSocketFrameChannel(serverWs);
                var openFrame = await srv.ReceiveFrameAsync();
                Assert.NotNull(openFrame);
                var open = openFrame.Value.DecodeJsonPayload<ExecOpenPayload>();
                observedTokens.Add(open.DeviceAuthToken);

                if (rejectAsRevoked)
                {
                    await srv.SendFrameAsync(MirrorFrame.CreateJson(
                        MirrorFrameType.StreamReset,
                        1,
                        MirrorFrameFlags.Fin,
                        new StreamResetPayload { Code = MirrorErrorCodes.DeviceRevoked, Reason = "Revoked" }));
                    return;
                }

                if (rejectFirstTokenAsExpired && open.DeviceAuthToken == "mdt_issued_token_1")
                {
                    await srv.SendFrameAsync(MirrorFrame.CreateJson(
                        MirrorFrameType.StreamReset,
                        1,
                        MirrorFrameFlags.Fin,
                        new StreamResetPayload { Code = MirrorErrorCodes.DeviceTokenExpired, Reason = "Expired" }));
                    return;
                }

                await srv.SendFrameAsync(MirrorFrame.CreateJson(
                    MirrorFrameType.ExecStarted,
                    1,
                    MirrorFrameFlags.None,
                    new ExecStartedPayload { RequestId = open.RequestId, Pid = 123, StartedAt = "2026-12-17T06:00:00Z", GrantId = "grt_0123456789abcdef01234567" }));
                await srv.SendFrameAsync(MirrorFrame.CreateBinary(MirrorFrameType.StdoutData, 1, "device-auth-ok\n"u8.ToArray(), fin: true));
                await srv.SendFrameAsync(MirrorFrame.CreateJson(
                    MirrorFrameType.ExecExit,
                    1,
                    MirrorFrameFlags.Fin,
                    new ExecExitPayload { RequestId = open.RequestId, ExitCode = 0, DurationMs = 5 }));
            });

            return Task.FromResult(new MirrorWebSocketFrameChannel(clientWs));
        });

        var execRunner = new MirrorExecRunner(connector, mockHttp);

        FakeCommandContext CreateExecCtx()
        {
            var ctx = new FakeCommandContext(OutputFormat.Json, secretStore: secrets, tempRoot: Path.Combine(_tempRoot, "client-home"), isInputRedirected: false)
            {
                UnmatchedTokens = ["echo", "ok"],
            };
            // Point DataDirectory to clientDataDir via custom wrapper? Easier: use tempRoot directly where DataDirectory = <tempRoot>/data!
            return ctx;
        }

        // Re-initialize identity inside <tempRoot>/client-home/data so FakeCommandContext.Paths.DataDirectory matches cleanly
        var sharedHome = Path.Combine(_tempRoot, "client-home");
        var sharedDataDir = Path.Combine(sharedHome, "data");
        identityStore.EnsureInitialized(
            sharedDataDir,
            secrets,
            new DeviceInitOptions { DeviceId = "dev-exec-client01", Label = "exec-box", Force = true, AllowCleartextFallback = true });
        init = new DeviceInitResult(identityStore.TryGet(sharedDataDir)!, Created: false);
        trustStore.SavePairedTarget(sharedDataDir, new PairedTargetRecord
        {
            AgentId = "prod-node-01",
            RelayUrl = "https://relay.example.com",
            GrantId = "grt_0123456789abcdef01234567",
            ClientDeviceId = init.Identity.DeviceId,
            DeviceFingerprint = init.Identity.Fingerprint,
            PairedAt = DateTimeOffset.UtcNow.ToString("O"),
        });

        // 1. First exec: no cached token -> challenge + exchange -> caches token -> executes
        var ctx1 = CreateExecCtx();
        var cmd1 = new MirrorExecCommand(execRunner, identityStore, trustStore)
        {
            Relay = "https://relay.example.com",
            Target = "prod-node-01",
            AllowCleartextFallback = true,
        };
        Assert.Equal(0, await cmd1.ExecuteAsync(ctx1));
        Assert.Equal(1, challengeCalls);
        Assert.Equal(1, exchangeCalls);
        Assert.Equal("mdt_issued_token_1", secrets.TryGetSecret(MirrorProtocolConstants.SecretStoreScope, "device-grant-token:prod-node-01"));

        // 2. Second exec: reuses cached token -> ZERO challenge/exchange HTTP calls!
        var ctx2 = CreateExecCtx();
        Assert.Equal(0, await cmd1.ExecuteAsync(ctx2));
        Assert.Equal(1, challengeCalls);
        Assert.Equal(1, exchangeCalls);
        Assert.Equal("mdt_issued_token_1", observedTokens.Last());

        // 3. Third exec: cached token rejected as device_token_expired -> silently refreshes and retries once -> succeeds!
        rejectFirstTokenAsExpired = true;
        var ctx3 = CreateExecCtx();
        Assert.Equal(0, await cmd1.ExecuteAsync(ctx3));
        Assert.Equal(2, challengeCalls);
        Assert.Equal(2, exchangeCalls);
        Assert.Equal("mdt_issued_token_2", secrets.TryGetSecret(MirrorProtocolConstants.SecretStoreScope, "device-grant-token:prod-node-01"));

        // 4. Fourth exec: agent rejects as device_revoked -> clears cached token immediately and exits 255!
        rejectAsRevoked = true;
        var ctx4 = CreateExecCtx();
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, await cmd1.ExecuteAsync(ctx4));
        Assert.Contains("[mirror:device_revoked]", ctx4.OutputWriter.StderrText, StringComparison.Ordinal);
        Assert.Null(secrets.TryGetSecret(MirrorProtocolConstants.SecretStoreScope, "device-grant-token:prod-node-01"));
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task OnlineRevocation_InLiveAgentRunner_KillsActiveProcessTreeEmitsGrantRevokedAndAuditsWithoutLeaks()
    {
        var trustStore = new TrustedDeviceStore();
        var agentDataDir = Path.Combine(_tempRoot, "live-agent-data");
        var kp = Ed25519DeviceCrypto.GenerateKeyPair();
        const string clientDeviceId = "dev-live-revoke01";
        var now = DateTimeOffset.UtcNow;

        var approved = trustStore.ApproveDirect(
            agentDataDir,
            clientDeviceId: clientDeviceId,
            deviceLabel: "revoke-laptop",
            keyAlgorithm: "ed25519",
            clientPublicKey: kp.PublicKeyBase64Url,
            clientFingerprint: kp.Fingerprint,
            now: now);

        var (agentWs, relayWs) = InMemoryWebSocket.CreatePair();
        await using var relayChannel = new MirrorWebSocketFrameChannel(relayWs);

        var connector = new FakeWebSocketConnector((_, _) => Task.FromResult(new MirrorWebSocketFrameChannel(agentWs)));
        var runner = new MirrorAgentRunner(connector, trustStore: trustStore);

        using var agentCts = new CancellationTokenSource();
        using var agentStderr = new StringWriter();

        var agentKp = Ed25519DeviceCrypto.GenerateKeyPair();
        const string agentDeviceId = "dev-liveagent0001";

        var agentTask = runner.RunAsync(
            new AgentRunnerOptions
            {
                RelayBaseUri = new Uri("http://127.0.0.1:8080"),
                AgentId = "live-agent-01",
                AgentDeviceId = agentDeviceId,
                AgentPublicKey = agentKp.PublicKeyBase64Url,
                AgentFingerprint = agentKp.Fingerprint,
                AgentPrivateKeySeed = agentKp.SeedBase64Url,
                WorkDir = _tempRoot,
                DataDirectory = agentDataDir,
                ControlPollInterval = TimeSpan.FromMilliseconds(30),
                SignalGracePeriod = TimeSpan.FromMilliseconds(150),
            },
            agentStderr,
            agentCts.Token);

        // 1. Handshake AUTH_HELLO -> AUTH_CHALLENGE -> AUTH_RESPONSE -> AUTH_OK
        var hello = await ReceiveFrameWithTimeoutAsync(relayChannel);
        Assert.Equal(MirrorFrameType.AuthHello, hello.Type);
        await relayChannel.SendFrameAsync(MirrorFrame.CreateJson(
            MirrorFrameType.AuthChallenge,
            0,
            MirrorFrameFlags.Fin,
            new AuthChallengePayload { ChallengeId = "tchl_live00000000000000000001", Nonce = "live_nonce_0123456789abcdef0123456789abcdef", ExpiresAt = "2026-12-17T09:20:00Z" }));
        var authRespFrame = await ReceiveFrameWithTimeoutAsync(relayChannel);
        Assert.Equal(MirrorFrameType.AuthResponse, authRespFrame.Type);
        await relayChannel.SendFrameAsync(MirrorFrame.CreateJson(
            MirrorFrameType.AuthOk,
            0,
            MirrorFrameFlags.Fin,
            new AuthOkPayload { AgentId = "live-agent-01", DeviceId = agentDeviceId, Fingerprint = agentKp.Fingerprint, Generation = 1 }));

        // 2. Complete DEVICE_AUTH_CHALLENGE + DEVICE_AUTH_EXCHANGE over tunnel RPC
        await relayChannel.SendFrameAsync(MirrorFrame.CreateJson(
            MirrorFrameType.DeviceAuthChallenge,
            0,
            MirrorFrameFlags.Fin,
            new DeviceAuthChallengePayload
            {
                RequestId = "rpc_c1",
                AgentId = "live-agent-01",
                ClientDeviceId = clientDeviceId,
            }));

        var chResultFrame = await ReceiveFrameWithTimeoutAsync(relayChannel);
        Assert.Equal(MirrorFrameType.DeviceAuthChallengeResult, chResultFrame.Type);
        var chResult = chResultFrame.DecodeJsonPayload<DeviceAuthChallengeResultPayload>();
        Assert.True(chResult.Ok);

        var sig = Ed25519DeviceCrypto.SignBase64Url(
            kp.SeedBase64Url,
            Ed25519DeviceCrypto.BuildDeviceAuthMessage("live-agent-01", clientDeviceId, chResult.ChallengeId!, chResult.Nonce!));

        await relayChannel.SendFrameAsync(MirrorFrame.CreateJson(
            MirrorFrameType.DeviceAuthExchange,
            0,
            MirrorFrameFlags.Fin,
            new DeviceAuthExchangePayload
            {
                RequestId = "rpc_e1",
                AgentId = "live-agent-01",
                ChallengeId = chResult.ChallengeId!,
                ClientDeviceId = clientDeviceId,
                Signature = sig,
            }));

        var exResultFrame = await ReceiveFrameWithTimeoutAsync(relayChannel);
        Assert.Equal(MirrorFrameType.DeviceAuthExchangeResult, exResultFrame.Type);
        var exResult = exResultFrame.DecodeJsonPayload<DeviceAuthExchangeResultPayload>();
        Assert.True(exResult.Ok);
        var issuedDeviceToken = exResult.DeviceToken!;

        // 3. Verify requests without valid device credentials are rejected even if callerToken is set
        await relayChannel.SendFrameAsync(MirrorFrame.CreateJson(
            MirrorFrameType.ExecOpen,
            99,
            MirrorFrameFlags.None,
            new ExecOpenPayload
            {
                AgentId = "live-agent-01",
                RequestId = "req_reject_token_mode",
                CallerToken = "some_stage1_token",
                Argv = ["echo", "nope"],
                Shell = true,
            }));

        var tokenRejectFrame = await ReceiveFrameWithTimeoutAsync(relayChannel);
        Assert.Equal(MirrorFrameType.StreamReset, tokenRejectFrame.Type);
        Assert.Equal(99u, tokenRejectFrame.StreamId);
        Assert.Equal(MirrorErrorCodes.DeviceNotTrusted, tokenRejectFrame.DecodeJsonPayload<StreamResetPayload>().Code);

        // 4. Launch a long-running command authorized by the device token -> verify EXEC_STARTED carries grantId!
        var (sleepArgv, sleepShell) = BuildSleepCommand(30);
        await relayChannel.SendFrameAsync(MirrorFrame.CreateJson(
            MirrorFrameType.ExecOpen,
            5,
            MirrorFrameFlags.None,
            new ExecOpenPayload
            {
                AgentId = "live-agent-01",
                RequestId = "req_active_for_revoke",
                ClientDeviceId = clientDeviceId,
                DeviceAuthToken = issuedDeviceToken,
                Argv = sleepArgv,
                Shell = sleepShell,
            }));

        var startedFrame = await ReceiveFrameWithTimeoutAsync(relayChannel);
        Assert.Equal(MirrorFrameType.ExecStarted, startedFrame.Type);
        var started = startedFrame.DecodeJsonPayload<ExecStartedPayload>();
        Assert.Equal(approved.GrantId, started.GrantId);

        // 5. Revoke grant ONLINE while process is running -> expect STREAM_RESET("device_revoked") AND GRANT_REVOKED (12)!
        trustStore.RevokeDevice(agentDataDir, approved.GrantId);

        var sawStreamReset = false;
        var sawGrantRevoked = false;
        while (!sawStreamReset || !sawGrantRevoked)
        {
            var f = await ReceiveFrameWithTimeoutAsync(relayChannel, timeoutSeconds: 5);
            if (f.Type == MirrorFrameType.StreamReset && f.StreamId == 5)
            {
                Assert.Equal(MirrorErrorCodes.DeviceRevoked, f.DecodeJsonPayload<StreamResetPayload>().Code);
                sawStreamReset = true;
            }
            else if (f.Type == MirrorFrameType.GrantRevoked && f.StreamId == 0)
            {
                var revokedPayload = f.DecodeJsonPayload<GrantRevokedPayload>();
                Assert.Equal(approved.GrantId, revokedPayload.GrantId);
                Assert.Equal(clientDeviceId, revokedPayload.ClientDeviceId);
                sawGrantRevoked = true;
            }
        }

        Assert.True(sawStreamReset);
        Assert.True(sawGrantRevoked);

        // 6. Re-attempting EXEC_OPEN with the invalidated device token immediately returns device_revoked
        await relayChannel.SendFrameAsync(MirrorFrame.CreateJson(
            MirrorFrameType.ExecOpen,
            6,
            MirrorFrameFlags.None,
            new ExecOpenPayload
            {
                AgentId = "live-agent-01",
                RequestId = "req_after_revoke",
                ClientDeviceId = clientDeviceId,
                DeviceAuthToken = issuedDeviceToken,
                Argv = ["echo", "blocked"],
                Shell = true,
            }));

        var afterRevokeFrame = await ReceiveFrameWithTimeoutAsync(relayChannel);
        Assert.Equal(MirrorFrameType.StreamReset, afterRevokeFrame.Type);
        Assert.Equal(6u, afterRevokeFrame.StreamId);
        Assert.Equal(MirrorErrorCodes.DeviceRevoked, afterRevokeFrame.DecodeJsonPayload<StreamResetPayload>().Code);

        await agentCts.CancelAsync();
        await agentTask;

        // 7. Verify audit.jsonl recorded clientDeviceId, grantId, authMethod="device" and NEVER leaked deviceToken or private seed!
        var auditPath = AuditLogWriter.GetDefaultPath(agentDataDir);
        Assert.True(File.Exists(auditPath));
        string auditText;
        using (var fs = new FileStream(auditPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var reader = new StreamReader(fs, Encoding.UTF8))
        {
            auditText = await reader.ReadToEndAsync();
        }
        Assert.DoesNotContain(issuedDeviceToken, auditText, StringComparison.Ordinal);
        Assert.DoesNotContain(kp.SeedBase64Url, auditText, StringComparison.Ordinal);
        Assert.Contains(clientDeviceId, auditText, StringComparison.Ordinal);
        Assert.Contains(approved.GrantId, auditText, StringComparison.Ordinal);
        Assert.Contains("\"authMethod\":\"device\"", auditText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RelayHttpClient_DeviceAuthAndPairingEndpoints_SendExactHeadersAndParseRelayErrors()
    {
        string? observedClaimHeader = null;

        using var mockHandler = new InMemoryHttpMessageHandler(req =>
        {
            if (req.Method == "POST" && req.Path == "/v1/pairings")
            {
                return MockHttpResponse.Json(
                    200,
                    """{"requestId":"pair_abc123","agentId":"agent-1","confirmCode":"123456","claimSecret":"claim_xyz","status":"pending","expiresAt":"2026-12-17T06:02:00Z"}""");
            }

            if (req.Method == "GET" && req.Path == "/v1/pairings/pair_abc123")
            {
                req.Headers.TryGetValue(MirrorProtocolConstants.ClaimSecretHeader, out observedClaimHeader);
                return MockHttpResponse.Json(
                    200,
                    """{"requestId":"pair_abc123","agentId":"agent-1","confirmCode":"123456","status":"approved","grantId":"grt_11223344556677889900aabb","expiresAt":"2026-12-17T06:02:00Z"}""");
            }

            if (req.Method == "POST" && req.Path == "/v1/auth/challenge")
            {
                return MockHttpResponse.Json(
                    200,
                    """{"challengeId":"chl_1234","nonce":"nonce_abcd","agentId":"agent-1","expiresAt":"2026-12-17T06:00:30Z"}""");
            }

            if (req.Method == "POST" && req.Path == "/v1/auth/exchange")
            {
                return MockHttpResponse.Json(
                    403,
                    """{"code":"device_revoked","message":"Device grant was revoked"}""");
            }

            return MockHttpResponse.Text(404, "not found");
        });

        using var httpClient = mockHandler.CreateHttpClient();
        var client = new RelayHttpClient(httpClient);

        var created = await client.CreatePairingAsync(mockHandler.BaseUri, new CreatePairingRequest
        {
            AgentId = "agent-1",
            DeviceLabel = "box",
            ClientDeviceId = "dev-12345678",
            ClientKeyAlgorithm = "ed25519",
            ClientPublicKey = "pub",
            ClientProof = "proof",
            ClientProofIssuedAt = "2026-12-17T06:00:00Z",
        });
        Assert.Equal("pair_abc123", created.RequestId);
        Assert.Equal("claim_xyz", created.ClaimSecret);

        var status = await client.GetPairingStatusAsync(mockHandler.BaseUri, created.RequestId, created.ClaimSecret);
        Assert.Equal("claim_xyz", observedClaimHeader);
        Assert.Equal("approved", status.Status);
        Assert.Equal("grt_11223344556677889900aabb", status.GrantId);

        var challenge = await client.RequestDeviceAuthChallengeAsync(mockHandler.BaseUri, new DeviceAuthChallengeRequest
        {
            AgentId = "agent-1",
            ClientDeviceId = "dev-12345678",
        });
        Assert.Equal("chl_1234", challenge.ChallengeId);
        Assert.Equal("nonce_abcd", challenge.Nonce);

        var ex = await Assert.ThrowsAsync<RelayRequestException>(() =>
            client.ExchangeDeviceAuthAsync(mockHandler.BaseUri, new DeviceAuthExchangeRequest
            {
                AgentId = "agent-1",
                ChallengeId = "chl_1234",
                ClientDeviceId = "dev-12345678",
                Signature = "sig",
            }));
        Assert.Equal(MirrorErrorCodes.DeviceRevoked, ex.ErrorCode);
    }

    [Fact]
    public async Task RelayHttpClient_UnstructuredHttp404AndGatewayErrors_MapToAccurateCodesAndIncludeEndpointUrl()
    {
        var healthStatusCode = 404;

        using var mockHandler = new InMemoryHttpMessageHandler(req =>
        {
            if (req.Method == "GET" && req.Path == "/healthz")
            {
                return MockHttpResponse.Text(healthStatusCode, "404 page not found\n");
            }

            return MockHttpResponse.Text(404, "not found");
        });

        using var httpClient = mockHandler.CreateHttpClient();
        var client = new RelayHttpClient(httpClient);

        // 1. /healthz 404 (e.g. deleted Traefik route) must report relay_unreachable with full URL, NOT pairing_expired
        var health404 = await Assert.ThrowsAsync<RelayRequestException>(() => client.GetHealthAsync(mockHandler.BaseUri));
        Assert.Equal(MirrorErrorCodes.RelayUnreachable, health404.ErrorCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, health404.StatusCode);
        Assert.Contains("/healthz", health404.Message, StringComparison.Ordinal);
        Assert.Contains("404", health404.Message, StringComparison.Ordinal);

        // 2. /healthz 503 and 502 must report relay_unreachable with URL
        healthStatusCode = 503;
        var health503 = await Assert.ThrowsAsync<RelayRequestException>(() => client.GetHealthAsync(mockHandler.BaseUri));
        Assert.Equal(MirrorErrorCodes.RelayUnreachable, health503.ErrorCode);
        Assert.Contains("/healthz", health503.Message, StringComparison.Ordinal);

        healthStatusCode = 502;
        var health502 = await Assert.ThrowsAsync<RelayRequestException>(() => client.GetHealthAsync(mockHandler.BaseUri));
        Assert.Equal(MirrorErrorCodes.RelayUnreachable, health502.ErrorCode);
        Assert.Contains("/healthz", health502.Message, StringComparison.Ordinal);

        // 3. /v1/agents 404 maps to relay_unreachable with URL
        var agents404 = await Assert.ThrowsAsync<RelayRequestException>(() => client.GetAgentsAsync(mockHandler.BaseUri, bearerToken: null));
        Assert.Equal(MirrorErrorCodes.RelayUnreachable, agents404.ErrorCode);
        Assert.Contains("/v1/agents", agents404.Message, StringComparison.Ordinal);

        // 4. Endpoint-specific 404 fallback codes stay preserved
        var pairing404 = await Assert.ThrowsAsync<RelayRequestException>(() =>
            client.GetPairingStatusAsync(mockHandler.BaseUri, "pair_missing", "claim_secret"));
        Assert.Equal(MirrorErrorCodes.PairingExpired, pairing404.ErrorCode);
        Assert.Contains("/v1/pairings/pair_missing", pairing404.Message, StringComparison.Ordinal);

        var agentDetail404 = await Assert.ThrowsAsync<RelayRequestException>(() =>
            client.GetAgentAsync(mockHandler.BaseUri, "node-01", bearerToken: null));
        Assert.Equal(MirrorErrorCodes.AgentOffline, agentDetail404.ErrorCode);
        Assert.Contains("/v1/agents/node-01", agentDetail404.Message, StringComparison.Ordinal);

        var job404 = await Assert.ThrowsAsync<RelayRequestException>(() =>
            client.SendJobControlAsync(mockHandler.BaseUri, new JobControlHttpRequest
            {
                AgentId = "node-01",
                Action = "status",
                JobId = "job_123",
            }));
        Assert.Equal(MirrorErrorCodes.JobNotFound, job404.ErrorCode);
        Assert.Contains("/v1/jobs", job404.Message, StringComparison.Ordinal);
    }

    private static async Task<MirrorFrame> ReceiveFrameWithTimeoutAsync(MirrorWebSocketFrameChannel channel, int timeoutSeconds = 5)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        var frame = await channel.ReceiveFrameAsync(cts.Token);
        Assert.NotNull(frame);
        return frame.Value;
    }

    private static (IReadOnlyList<string> Argv, bool Shell) BuildSleepCommand(int seconds)
    {
        if (OperatingSystem.IsWindows())
        {
            return ([$"ping -n {seconds + 1} 127.0.0.1 >nul"], true);
        }

        return (["/bin/sleep", seconds.ToString(CultureInfo.InvariantCulture)], false);
    }

    private sealed class MockRelayHttpClient : IRelayHttpClient
    {
        public Func<Uri, CreatePairingRequest, Task<CreatePairingResponse>>? OnCreatePairing { get; set; }

        public Func<Uri, string, string, Task<PairingStatusResponse>>? OnGetPairingStatus { get; set; }

        public Func<Uri, DeviceAuthChallengeRequest, Task<DeviceAuthChallengeResponse>>? OnChallenge { get; set; }

        public Func<Uri, DeviceAuthExchangeRequest, Task<DeviceAuthExchangeResponse>>? OnExchange { get; set; }

        public Task<RelayHealthResponse> GetHealthAsync(Uri relayBaseUri, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<RelayAgentsResponse> GetAgentsAsync(Uri relayBaseUri, string? bearerToken, string? tag = null, RelayApiDeviceAuth? deviceAuth = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<RelayAgentDetailResponse> GetAgentAsync(Uri relayBaseUri, string agentId, string? bearerToken, RelayApiDeviceAuth? deviceAuth = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<JobControlResultPayload> SendJobControlAsync(Uri relayBaseUri, JobControlHttpRequest request, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<CreatePairingResponse> CreatePairingAsync(Uri relayBaseUri, CreatePairingRequest request, CancellationToken cancellationToken = default) =>
            OnCreatePairing!(relayBaseUri, request);

        public Task<PairingStatusResponse> GetPairingStatusAsync(Uri relayBaseUri, string requestId, string claimSecret, CancellationToken cancellationToken = default) =>
            OnGetPairingStatus!(relayBaseUri, requestId, claimSecret);

        public Task<DeviceAuthChallengeResponse> RequestDeviceAuthChallengeAsync(Uri relayBaseUri, DeviceAuthChallengeRequest request, CancellationToken cancellationToken = default) =>
            OnChallenge!(relayBaseUri, request);

        public Task<DeviceAuthExchangeResponse> ExchangeDeviceAuthAsync(Uri relayBaseUri, DeviceAuthExchangeRequest request, CancellationToken cancellationToken = default) =>
            OnExchange!(relayBaseUri, request);

        public Task<DeviceSelfRevokeResponse> RevokeSelfAsync(Uri relayBaseUri, DeviceSelfRevokeRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DeviceSelfRevokeResponse { Ok = true, Revoked = true, GrantId = request.GrantId });
    }
}
