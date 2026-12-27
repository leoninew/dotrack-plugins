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
using Dotrack.Plugin.Mirror.Exec;
using Dotrack.Plugin.Mirror.Policy;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Relay;
using Dotrack.Plugin.Mirror.Security;
using Dotrack.Plugin.Mirror.Service;
using Dotrack.Plugin.Mirror.Tests.TestHelpers;
using Dotrack.Plugin.Mirror.Workspace;
using Xunit;

namespace Dotrack.Plugin.Mirror.Tests;

public sealed class Stage4UnifiedIdentityTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "dotrack-mirror-stage4-tests", Guid.NewGuid().ToString("N"));

    public Stage4UnifiedIdentityTests()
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
    [InlineData("Leon-MacBook", "leon-macbook")]
    [InlineData("My Workstation #1", "my-workstation-1")]
    [InlineData("---dev_box.02---", "dev-box-02")]
    [InlineData("a", "a")]
    [InlineData("我的电脑", "host")]
    [InlineData("___", "host")]
    [InlineData("", "host")]
    public void Ed25519DeviceCrypto_BuildHostnameSlug_AndGenerateDefaultDeviceId_ProduceReadableUniqueIds(string input, string expectedSlug)
    {
        var slug = Ed25519DeviceCrypto.BuildHostnameSlug(input);
        Assert.Equal(expectedSlug, slug);

        var generated = Ed25519DeviceCrypto.GenerateDefaultDeviceId(input);
        Assert.StartsWith($"{expectedSlug}-", generated, StringComparison.Ordinal);
        Assert.Matches($"^{expectedSlug}-[0-9a-f]{{6}}$", generated);
        Assert.True(ClientDeviceIdValidator.IsValid(generated));
        Assert.True(AgentIdValidator.IsValid(generated));
    }

    [Fact]
    public void Ed25519DeviceCrypto_GenerateDefaultDeviceId_TruncatesOver64CharsCleanly()
    {
        var longHost = "host-" + new string('a', 52) + "-extra-segment";
        var generated = Ed25519DeviceCrypto.GenerateDefaultDeviceId(longHost);
        Assert.InRange(generated.Length, 8, 64);
        Assert.DoesNotContain("--", generated, StringComparison.Ordinal);
        Assert.Matches("^[a-z0-9][a-z0-9-]*-[0-9a-f]{6}$", generated);
        Assert.True(ClientDeviceIdValidator.IsValid(generated));
        Assert.True(AgentIdValidator.IsValid(generated));
    }

    [Theory]
    [InlineData("build-linux-01", "build-linux-01")]
    [InlineData("My Workstation #1", "My-Workstation--1")]
    [InlineData("---dev_box.02", "dev_box.02")]
    [InlineData("a", "mirror-host")]
    [InlineData("___", "mirror-host")]
    [InlineData("", "mirror-host")]
    public void AgentIdValidator_ResolveDefaultFromHostname_SanitizesAndFallsBackCleanly(string input, string expected)
    {
        var resolved = AgentIdValidator.ResolveDefaultFromHostname(input);
        Assert.Equal(expected, resolved);
        Assert.True(AgentIdValidator.IsValid(resolved));
    }

    [Fact]
    public void AgentIdValidator_ResolveDefaultFromHostname_TruncatesOver64Chars()
    {
        var longHost = "host-" + new string('a', 80);
        var resolved = AgentIdValidator.ResolveDefaultFromHostname(longHost);
        Assert.Equal(64, resolved.Length);
        Assert.True(AgentIdValidator.IsValid(resolved));
    }

    [Fact]
    public async Task MirrorUpCommand_ForegroundZeroConfig_AutoInitializesEd25519IdentityCompletesThreeStepHandshakeAndAttachesAgentPinOnApproval()
    {
        var trustStore = new TrustedDeviceStore();
        var identityStore = new DeviceIdentityStore();
        var joinCodeStore = new JoinCodeStore();
        var profileStore = new MirrorProfileSettingsStore();
        var runtimeStore = new AgentRuntimeStateStore(isPidAlive: static _ => false);
        var controlPlane = new AgentControlPlane(runtimeStore, new AgentControlCommandStore(), trustStore, joinCodeStore);
        var serviceManager = new AgentServiceManager(new SystemServiceProcessRunner(), new SystemServicePlatformProvider(new FakeEnvironmentVariableProvider()), controlPlane);
        var (agentWs, relayWs) = InMemoryWebSocket.CreatePair();
        await using var relayChannel = new MirrorWebSocketFrameChannel(relayWs);

        using var cts = new CancellationTokenSource();
        var connector = new FakeWebSocketConnector((_, _) => Task.FromResult(new MirrorWebSocketFrameChannel(agentWs)));
        var runner = new MirrorAgentRunner(connector, trustStore: trustStore, joinCodeStore: joinCodeStore, runtimeStateStore: runtimeStore);

        using var httpClient = new HttpClient();
        var ctx = new FakeCommandContext(OutputFormat.Text, tempRoot: _tempRoot);
        var cmd = new MirrorUpCommand(
            new RelayHttpClient(httpClient),
            identityStore,
            profileStore,
            runner,
            new ToolCapabilityProber(),
            controlPlane,
            runtimeStore,
            serviceManager,
            joinCodeStore,
            CreateIsolatedWorkspaceResolver())
        {
            Relay = "https://relay.example.com",
            AgentId = null, // Omit --agent-id to verify automatic sanitized hostname default
            WorkDir = _tempRoot,
            SkipProbe = true,
            AllowCleartextFallback = true,
        };

        var agentTask = cmd.ExecuteAsync(ctx, cts.Token);

        // 1. AUTH_HELLO carries unified readable <hostname-slug>-<6hex> deviceId reused as default agentId
        var helloFrame = await relayChannel.ReceiveFrameAsync();
        Assert.NotNull(helloFrame);
        Assert.Equal(MirrorFrameType.AuthHello, helloFrame.Value.Type);
        var hello = helloFrame.Value.DecodeJsonPayload<AuthHelloPayload>();
        Assert.Equal(MirrorProtocolConstants.DeviceKeyAlgorithmEd25519, hello.KeyAlgorithm);
        Assert.True(ClientDeviceIdValidator.IsValid(hello.DeviceId));

        var savedIdentity = identityStore.TryGet(ctx.Paths.DataDirectory);
        Assert.NotNull(savedIdentity);
        Assert.Equal(savedIdentity!.DeviceId, hello.DeviceId);
        Assert.Equal(savedIdentity.DeviceId, hello.AgentId);
        Assert.StartsWith($"{Ed25519DeviceCrypto.BuildHostnameSlug()}-", savedIdentity.DeviceId, StringComparison.Ordinal);
        Assert.Equal(savedIdentity.PublicKey, hello.PublicKey);

        // 2. Relay sends AUTH_CHALLENGE (6) -> Agent signs & sends AUTH_RESPONSE (7)
        const string challengeId = "tchl_stage4zero00000000000001";
        const string nonce = "stage4_zero_nonce_0123456789abcdef012345678";
        await relayChannel.SendFrameAsync(MirrorFrame.CreateJson(
            MirrorFrameType.AuthChallenge,
            0,
            MirrorFrameFlags.Fin,
            new AuthChallengePayload { ChallengeId = challengeId, Nonce = nonce, ExpiresAt = "2026-12-17T09:20:00Z" }));

        var respFrame = await relayChannel.ReceiveFrameAsync();
        Assert.NotNull(respFrame);
        Assert.Equal(MirrorFrameType.AuthResponse, respFrame.Value.Type);
        var authResp = respFrame.Value.DecodeJsonPayload<AuthResponsePayload>();
        Assert.Equal(challengeId, authResp.ChallengeId);
        var canonical = Ed25519DeviceCrypto.BuildTunnelAuthMessage(hello.AgentId, hello.DeviceId, hello.PublicKey, challengeId, nonce);
        Assert.True(Ed25519DeviceCrypto.VerifyBase64Url(hello.PublicKey, canonical, authResp.Signature));

        // 3. Relay sends AUTH_OK (2)
        await relayChannel.SendFrameAsync(MirrorFrame.CreateJson(
            MirrorFrameType.AuthOk,
            0,
            MirrorFrameFlags.Fin,
            new AuthOkPayload
            {
                AgentId = hello.AgentId,
                DeviceId = hello.DeviceId,
                Fingerprint = savedIdentity.Fingerprint,
                Generation = 1,
            }));

        // 4. Send a valid join-proof PAIR_REQUEST and verify PAIR_DECISION carries AgentDeviceId/AgentPublicKey/AgentFingerprint
        var issued = joinCodeStore.Create(ctx.Paths.DataDirectory, hello.AgentId, ttlSeconds: 300, maxUses: 1);
        var clientKp = Ed25519DeviceCrypto.GenerateKeyPair();
        var now = DateTimeOffset.UtcNow;
        var issuedAt = now.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture);
        const string clientDevId = "dev-clientpin0001";
        var clientProof = Ed25519DeviceCrypto.SignBase64Url(
            clientKp.SeedBase64Url,
            Ed25519DeviceCrypto.BuildPairProofMessage(hello.AgentId, clientDevId, "ed25519", clientKp.PublicKeyBase64Url, issuedAt));
        var joinProof = JoinCodeCrypto.ComputeProof(issued.DisplayCode, hello.AgentId, clientDevId, clientKp.PublicKeyBase64Url, issuedAt);

        await relayChannel.SendFrameAsync(MirrorFrame.CreateJson(
            MirrorFrameType.PairRequest,
            0,
            MirrorFrameFlags.Fin,
            new PairRequestPayload
            {
                RequestId = "pair_stage4pin0000000000000000000001",
                AgentId = hello.AgentId,
                DeviceLabel = "client-laptop",
                ConfirmCode = "654321",
                ExpiresAt = now.AddMinutes(2).ToString("O"),
                ClientDeviceId = clientDevId,
                ClientKeyAlgorithm = "ed25519",
                ClientPublicKey = clientKp.PublicKeyBase64Url,
                ClientFingerprint = clientKp.Fingerprint,
                ClientProof = clientProof,
                ClientProofIssuedAt = issuedAt,
                JoinProof = joinProof,
            }));

        var decisionFrame = await relayChannel.ReceiveFrameAsync();
        Assert.NotNull(decisionFrame);
        Assert.Equal(MirrorFrameType.PairDecision, decisionFrame.Value.Type);
        var decision = decisionFrame.Value.DecodeJsonPayload<PairDecisionPayload>();
        Assert.True(decision.Approved);
        Assert.Equal(savedIdentity.DeviceId, decision.AgentDeviceId);
        Assert.Equal(savedIdentity.PublicKey, decision.AgentPublicKey);
        Assert.Equal(savedIdentity.Fingerprint, decision.AgentFingerprint);

        await cts.CancelAsync();
        Assert.Equal(ExitCodes.Cancelled, await agentTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains($"deviceId={savedIdentity.DeviceId}", ctx.OutputWriter.StderrText, StringComparison.Ordinal);
        Assert.Contains($"fingerprint={savedIdentity.Fingerprint}", ctx.OutputWriter.StderrText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MirrorAgentRunner_AuthErrorAfterAuthResponse_FailsFastWith255WithoutReconnecting()
    {
        var agentKp = Ed25519DeviceCrypto.GenerateKeyPair();
        var attempts = 0;

        var connector = new FakeWebSocketConnector((_, _) =>
        {
            attempts++;
            var (clientWs, serverWs) = InMemoryWebSocket.CreatePair();
            _ = Task.Run(async () =>
            {
                await using var srv = new MirrorWebSocketFrameChannel(serverWs);
                _ = await srv.ReceiveFrameAsync(); // AUTH_HELLO
                await srv.SendFrameAsync(MirrorFrame.CreateJson(
                    MirrorFrameType.AuthChallenge,
                    0,
                    MirrorFrameFlags.Fin,
                    new AuthChallengePayload { ChallengeId = "tchl_fail00000000000000000001", Nonce = "fail_nonce_0123456789abcdef0123456789abcdef", ExpiresAt = "2026-12-17T09:20:00Z" }));
                _ = await srv.ReceiveFrameAsync(); // AUTH_RESPONSE
                await srv.SendFrameAsync(MirrorFrame.CreateJson(
                    MirrorFrameType.AuthError,
                    0,
                    MirrorFrameFlags.Fin,
                    new AuthErrorPayload { Code = MirrorErrorCodes.InvalidDeviceSignature, Message = "Signature rejected" }));
            });
            return Task.FromResult(new MirrorWebSocketFrameChannel(clientWs));
        });

        using var stderr = new StringWriter();
        var runner = new MirrorAgentRunner(connector, (_, _) => Task.CompletedTask);
        var exitCode = await runner.RunAsync(
            new AgentRunnerOptions
            {
                RelayBaseUri = new Uri("https://relay.example.com"),
                AgentId = "sig-fail-agent",
                AgentDeviceId = "dev-sigfail00001",
                AgentPublicKey = agentKp.PublicKeyBase64Url,
                AgentFingerprint = agentKp.Fingerprint,
                AgentPrivateKeySeed = agentKp.SeedBase64Url,
                WorkDir = _tempRoot,
                DataDirectory = _tempRoot,
            },
            stderr);

        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, exitCode);
        Assert.Equal(1, attempts);
        Assert.Contains("[mirror:invalid_device_signature]", stderr.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MirrorAgentRunner_FileNotFoundAndFileLoadExceptions_FailFastWithoutReconnectingAndReportMissingFile()
    {
        var agentKp = Ed25519DeviceCrypto.GenerateKeyPair();
        foreach (var (exceptionFactory, expectedType, expectedFile) in new (Func<Exception>, string, string)[]
        {
            (() => new FileNotFoundException(string.Empty, "System.Runtime.Intrinsics, Version=6.0.0.0"), "System.IO.FileNotFoundException", "System.Runtime.Intrinsics, Version=6.0.0.0"),
            (() => new FileLoadException(string.Empty, "Missing.Runtime.Dependency"), "System.IO.FileLoadException", "Missing.Runtime.Dependency"),
        })
        {
            var attempts = 0;
            var connector = new FakeWebSocketConnector((_, _) =>
            {
                attempts++;
                return Task.FromException<MirrorWebSocketFrameChannel>(exceptionFactory());
            });

            using var stderr = new StringWriter();
            var runner = new MirrorAgentRunner(connector, (_, _) => Task.CompletedTask);
            var exitCode = await runner.RunAsync(
                new AgentRunnerOptions
                {
                    RelayBaseUri = new Uri("https://relay.example.com"),
                    AgentId = "load-fail-agent",
                    AgentDeviceId = "dev-loadfail0001",
                    AgentPublicKey = agentKp.PublicKeyBase64Url,
                    AgentFingerprint = agentKp.Fingerprint,
                    AgentPrivateKeySeed = agentKp.SeedBase64Url,
                    WorkDir = _tempRoot,
                    DataDirectory = _tempRoot,
                },
                stderr);

            Assert.Equal(ExitCodes.RuntimeError, exitCode);
            Assert.Equal(1, attempts);
            var errText = stderr.ToString();
            Assert.Contains("[mirror:internal_error]", errText, StringComparison.Ordinal);
            Assert.Contains(expectedType, errText, StringComparison.Ordinal);
            Assert.Contains(expectedFile, errText, StringComparison.Ordinal);
            Assert.DoesNotContain("[mirror:reconnect]", errText, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task MirrorAgentRunner_TransientErrorWithEmptyMessage_FallsBackToExceptionTypeName()
    {
        var agentKp = Ed25519DeviceCrypto.GenerateKeyPair();
        using var cts = new CancellationTokenSource();
        var attempts = 0;

        var connector = new FakeWebSocketConnector((_, _) =>
        {
            attempts++;
            if (attempts == 1)
            {
                return Task.FromException<MirrorWebSocketFrameChannel>(new System.Net.WebSockets.WebSocketException(string.Empty));
            }

            cts.Cancel();
            return Task.FromException<MirrorWebSocketFrameChannel>(new OperationCanceledException(cts.Token));
        });

        using var stderr = new StringWriter();
        var runner = new MirrorAgentRunner(connector, (_, _) => Task.CompletedTask);
        var exitCode = await runner.RunAsync(
            new AgentRunnerOptions
            {
                RelayBaseUri = new Uri("https://relay.example.com"),
                AgentId = "empty-msg-agent",
                AgentDeviceId = "dev-emptymsg0001",
                AgentPublicKey = agentKp.PublicKeyBase64Url,
                AgentFingerprint = agentKp.Fingerprint,
                AgentPrivateKeySeed = agentKp.SeedBase64Url,
                WorkDir = _tempRoot,
                DataDirectory = _tempRoot,
            },
            stderr,
            cts.Token);

        Assert.Equal(ExitCodes.Cancelled, exitCode);
        Assert.Equal(2, attempts);
        Assert.Contains(
            "[mirror:tunnel_disconnected] Tunnel connection error: System.Net.WebSockets.WebSocketException",
            stderr.ToString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public void MirrorErrorCodes_FormatExceptionDetail_CoversBlankMessageFileNameAndInnerException()
    {
        var fnf = new FileNotFoundException(string.Empty, "System.Runtime.Intrinsics, Version=6.0.0.0");
        var fnfDetail = MirrorErrorCodes.FormatExceptionDetail(fnf);
        Assert.Contains("System.IO.FileNotFoundException", fnfDetail, StringComparison.Ordinal);
        Assert.Contains("file='System.Runtime.Intrinsics, Version=6.0.0.0'", fnfDetail, StringComparison.Ordinal);

        var nested = new IOException("Socket reset", new InvalidOperationException("TLS handshake failed"));
        var nestedDetail = MirrorErrorCodes.FormatExceptionDetail(nested);
        Assert.Equal("Socket reset; inner=TLS handshake failed", nestedDetail);

        Assert.False(MirrorAgentRunner.IsTransientTunnelException(fnf));
        Assert.False(MirrorAgentRunner.IsTransientTunnelException(new FileLoadException(string.Empty, "foo")));
        Assert.True(MirrorAgentRunner.IsTransientTunnelException(new IOException("broken pipe")));
    }

    [Fact]
    public async Task MirrorPairingService_PersistsPinnedAgentPublicKeyAndRejectsFingerprintMismatch()
    {
        var agentKp = Ed25519DeviceCrypto.GenerateKeyPair();
        const string agentDeviceId = "dev-pinnedagent01";
        var identityStore = new DeviceIdentityStore();
        var trustStore = new TrustedDeviceStore();
        Assert.True(JoinCodeCrypto.TryNormalize(JoinCodeCrypto.Generate(), out var normalizedCode));

        var returnBadFingerprint = false;

        using var httpClient = new HttpClient(new StubHttpMessageHandler(req =>
        {
            if (req.Method == HttpMethod.Post && req.RequestUri!.AbsolutePath == "/v1/pairings")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, new
                {
                    requestId = "pair_0123456789abcdef0123456789abcdef",
                    agentId = "build-pin-01",
                    confirmCode = "112233",
                    claimSecret = "claim_secret_01",
                    status = "pending",
                    expiresAt = "2026-12-17T09:20:00Z",
                }));
            }

            if (req.Method == HttpMethod.Get && req.RequestUri!.AbsolutePath == "/v1/pairings/pair_0123456789abcdef0123456789abcdef")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, new
                {
                    requestId = "pair_0123456789abcdef0123456789abcdef",
                    agentId = "build-pin-01",
                    confirmCode = "112233",
                    status = "approved",
                    grantId = "grt_0123456789abcdef01234567",
                    agentDeviceId,
                    agentPublicKey = agentKp.PublicKeyBase64Url,
                    agentFingerprint = returnBadFingerprint ? "0000000000000000" : agentKp.Fingerprint,
                    expiresAt = "2026-12-17T09:20:00Z",
                }));
            }

            return Task.FromResult(JsonResponse(HttpStatusCode.NotFound, new { code = "invalid_request", message = "unexpected" }));
        }));

        var relayClient = new RelayHttpClient(httpClient);
        var pairingService = new MirrorPairingService(relayClient, identityStore, trustStore);

        // 1. Valid approval persists pinned agent triad
        var okCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: Path.Combine(_tempRoot, "pair-ok"));
        var okOutcome = await pairingService.PairAsync(
            new MirrorPairingRequest
            {
                RelayBaseUri = new Uri("https://relay.example.com"),
                TargetAgentId = "build-pin-01",
                NormalizedJoinCode = normalizedCode,
                AllowCleartextFallback = true,
                PollInterval = TimeSpan.FromMilliseconds(10),
            },
            okCtx);
        Assert.Equal(ExitCodes.Success, okOutcome.ExitCode);
        Assert.Equal(agentDeviceId, okOutcome.AgentDeviceId);
        Assert.Equal(agentKp.PublicKeyBase64Url, okOutcome.AgentPublicKey);
        Assert.Equal(agentKp.Fingerprint, okOutcome.AgentFingerprint);

        var pinned = trustStore.TryGetPairedTarget(okCtx.Paths.DataDirectory, "build-pin-01");
        Assert.NotNull(pinned);
        Assert.Equal(agentDeviceId, pinned!.AgentDeviceId);
        Assert.Equal(agentKp.PublicKeyBase64Url, pinned.AgentPublicKey);
        Assert.Equal(agentKp.Fingerprint, pinned.AgentFingerprint);

        // 2. Tampered agentFingerprint is rejected with exit 255 and NOT saved
        returnBadFingerprint = true;
        var badCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: Path.Combine(_tempRoot, "pair-bad"));
        var badOutcome = await pairingService.PairAsync(
            new MirrorPairingRequest
            {
                RelayBaseUri = new Uri("https://relay.example.com"),
                TargetAgentId = "build-pin-01",
                NormalizedJoinCode = normalizedCode,
                AllowCleartextFallback = true,
                PollInterval = TimeSpan.FromMilliseconds(10),
            },
            badCtx);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, badOutcome.ExitCode);
        Assert.Equal(MirrorErrorCodes.InvalidDeviceAuth, badOutcome.ErrorCode);
        Assert.Null(trustStore.TryGetPairedTarget(badCtx.Paths.DataDirectory, "build-pin-01"));
    }

    [Fact]
    public async Task MirrorExecCommand_E2eeWithPinnedKey_RejectsUnsignedAndMitmSubstitutedAgentKey()
    {
        var realAgentKp = Ed25519DeviceCrypto.GenerateKeyPair();
        var mitmAttackerKp = Ed25519DeviceCrypto.GenerateKeyPair();
        const string realAgentDeviceId = "dev-realagent0001";

        var identityStore = new DeviceIdentityStore();
        var trustStore = new TrustedDeviceStore();

        var config = new Dictionary<string, string?>
        {
            [MirrorConfigurationKeys.RelayUrl] = "https://relay.example.com",
            [MirrorConfigurationKeys.DefaultTarget] = "pin-target-01",
        };

        var ctxBase = new FakeCommandContext(OutputFormat.Json, config, tempRoot: _tempRoot, isInputRedirected: false);
        TestDeviceAuthHelper.SeedClientIdentity(
            ctxBase,
            identityStore,
            trustStore,
            "pin-target-01",
            "https://relay.example.com",
            cachedToken: "mdt_exec_pin_01",
            pinnedAgentKeys: realAgentKp,
            pinnedAgentDeviceId: realAgentDeviceId);

        // Case 1: Unsigned EXEC_STARTED.e2ee -> rejected with STREAM_RESET(e2ee_handshake_failed) & exit 255
        await AssertE2eeHandshakeRejectedAsync(
            ctxBase,
            config,
            identityStore,
            trustStore,
            (_, agentEphPub) => new E2eeHandshakePayload
            {
                Algorithm = MirrorProtocolConstants.E2eeAlgorithmX25519Aes256Gcm,
                EphemeralPublicKey = agentEphPub,
            });

        // Case 2: Relay MITM signs with attacker's own Ed25519 key (valid sig, wrong pinned publicKey) -> rejected!
        await AssertE2eeHandshakeRejectedAsync(
            ctxBase,
            config,
            identityStore,
            trustStore,
            (open, agentEphPub) => MirrorE2eeSession.SignAgentHandshake(
                open.RequestId,
                open.AgentId,
                realAgentDeviceId,
                mitmAttackerKp.PublicKeyBase64Url,
                mitmAttackerKp.SeedBase64Url,
                open.E2ee!.EphemeralPublicKey,
                agentEphPub));
    }

    [Fact]
    public async Task MirrorTargetsAndCapabilities_AutomaticallyUseEd25519DeviceSigningWhenNoApiTokenConfigured()
    {
        var identityStore = new DeviceIdentityStore();
        var resolver = new MirrorCredentialResolver(new FakeEnvironmentVariableProvider());
        var ctxDir = Path.Combine(_tempRoot, "api-sign");
        var baseCtx = new FakeCommandContext(
            OutputFormat.Text,
            new Dictionary<string, string?> { [MirrorConfigurationKeys.RelayUrl] = "https://relay.example.com" },
            tempRoot: ctxDir);

        // Initialize local Ed25519 identity; DO NOT set relay-api-token
        var localId = identityStore.EnsureInitialized(baseCtx.Paths.DataDirectory, baseCtx.Secrets).Identity;

        var verifiedRequests = new List<(string Method, string Path, string AgentId, string DeviceId)>();

        using var httpClient = new HttpClient(new StubHttpMessageHandler(req =>
        {
            Assert.Null(req.Headers.Authorization);

            var hdrAgentId = req.Headers.GetValues(MirrorProtocolConstants.RelayApiAgentIdHeader).Single();
            var hdrDeviceId = req.Headers.GetValues(MirrorProtocolConstants.RelayApiDeviceIdHeader).Single();
            var hdrTimestamp = req.Headers.GetValues(MirrorProtocolConstants.RelayApiTimestampHeader).Single();
            var hdrSignature = req.Headers.GetValues(MirrorProtocolConstants.RelayApiSignatureHeader).Single();

            // Canonical PATH must NOT include query string (?tag=gpu)
            var canonicalPath = req.RequestUri!.AbsolutePath;
            var canonical = Ed25519DeviceCrypto.BuildRelayApiMessage(req.Method.Method, canonicalPath, hdrAgentId, hdrDeviceId, hdrTimestamp);
            Assert.True(Ed25519DeviceCrypto.VerifyBase64Url(localId.PublicKey, canonical, hdrSignature));
            verifiedRequests.Add((req.Method.Method, canonicalPath, hdrAgentId, hdrDeviceId));

            if (canonicalPath == "/v1/agents")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, new
                {
                    agents = new[]
                    {
                        new
                        {
                            agentId = "gpu-01",
                            deviceId = "dev-gpuagent0001",
                            fingerprint = "1122334455667788",
                            generation = 4,
                            os = "linux",
                            arch = "amd64",
                            hostname = "gpu-box",
                            workDir = "/work",
                            agentVersion = "0.1.0",
                            tags = new[] { "gpu" },
                            capabilities = new { policyMode = "allowlist", allowShell = false, supportsE2EE = true, requireE2EE = true, supportsDetach = true },
                        },
                    },
                }));
            }

            if (canonicalPath == "/v1/agents/gpu-01")
            {
                return Task.FromResult(JsonResponse(HttpStatusCode.OK, new
                {
                    agent = new
                    {
                        agentId = "gpu-01",
                        deviceId = "dev-gpuagent0001",
                        fingerprint = "1122334455667788",
                        generation = 4,
                        os = "linux",
                        arch = "amd64",
                        hostname = "gpu-box",
                        workDir = "/work",
                        agentVersion = "0.1.0",
                        tags = new[] { "gpu" },
                        capabilities = new { policyMode = "allowlist", allowShell = false, supportsE2EE = true, requireE2EE = true, supportsDetach = true },
                    },
                }));
            }

            return Task.FromResult(JsonResponse(HttpStatusCode.NotFound, new { code = "invalid_request", message = "unexpected" }));
        }));

        var relayClient = new RelayHttpClient(httpClient);

        // 1. mirror targets --tag gpu (verifies PATH="/v1/agents" excludes "?tag=gpu" & displays deviceId/fingerprint)
        var targetsCtx = new FakeCommandContext(OutputFormat.Text, new Dictionary<string, string?> { [MirrorConfigurationKeys.RelayUrl] = "https://relay.example.com" }, secretStore: baseCtx.SecretStore, tempRoot: ctxDir);
        var targetsCmd = new MirrorTargetsCommand(relayClient, resolver, identityStore) { Tag = "gpu" };
        Assert.Equal(ExitCodes.Success, await targetsCmd.ExecuteAsync(targetsCtx));
        Assert.Contains("device=dev-gpuagent0001", targetsCtx.OutputWriter.StdoutText);
        Assert.Contains("fp=1122334455667788", targetsCtx.OutputWriter.StdoutText);

        // 2. mirror capabilities gpu-01 (uses Ed25519 signature & displays Identity line)
        var capsCtx = new FakeCommandContext(OutputFormat.Text, new Dictionary<string, string?> { [MirrorConfigurationKeys.RelayUrl] = "https://relay.example.com" }, secretStore: baseCtx.SecretStore, tempRoot: ctxDir);
        var capsCmd = new MirrorCapabilitiesCommand(relayClient, resolver, identityStore, new TrustedDeviceStore()) { TargetArgument = "gpu-01", AgentId = "my-cli-node" };
        Assert.Equal(ExitCodes.Success, await capsCmd.ExecuteAsync(capsCtx));
        Assert.Contains("deviceId=dev-gpuagent0001", capsCtx.OutputWriter.StdoutText);
        Assert.Contains("fingerprint=1122334455667788", capsCtx.OutputWriter.StdoutText);

        Assert.Equal(2, verifiedRequests.Count);
        Assert.Equal(("GET", "/v1/agents", localId.DeviceId, localId.DeviceId), verifiedRequests[0]);
        Assert.Equal(("GET", "/v1/agents/gpu-01", "my-cli-node", localId.DeviceId), verifiedRequests[1]);
    }

    private async Task AssertE2eeHandshakeRejectedAsync(
        FakeCommandContext baseCtx,
        IDictionary<string, string?> config,
        DeviceIdentityStore identityStore,
        TrustedDeviceStore trustStore,
        Func<ExecOpenPayload, string, E2eeHandshakePayload> buildServerE2ee)
    {
        var (clientWs, serverWs) = InMemoryWebSocket.CreatePair();
        await using var serverChannel = new MirrorWebSocketFrameChannel(serverWs);
        var resetReceived = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var serverTask = Task.Run(async () =>
        {
            var openFrame = await serverChannel.ReceiveFrameAsync();
            Assert.NotNull(openFrame);
            var open = openFrame.Value.DecodeJsonPayload<ExecOpenPayload>();
            Assert.NotNull(open.E2ee);

            var agentEph = MirrorE2eeSession.GenerateEphemeralKeyPair();
            await serverChannel.SendFrameAsync(MirrorFrame.CreateJson(
                MirrorFrameType.ExecStarted,
                1,
                MirrorFrameFlags.None,
                new ExecStartedPayload
                {
                    RequestId = open.RequestId,
                    Pid = 123,
                    StartedAt = "2026-12-17T09:15:00Z",
                    E2ee = buildServerE2ee(open, agentEph.PublicKeyBase64Url),
                }));

            while (true)
            {
                var next = await serverChannel.ReceiveFrameAsync();
                if (next is null)
                {
                    break;
                }

                if (next.Value.Type == MirrorFrameType.StreamReset)
                {
                    resetReceived.TrySetResult(next.Value.DecodeJsonPayload<StreamResetPayload>().Code);
                    break;
                }
            }
        });

        var execRunner = new MirrorExecRunner(new FakeWebSocketConnector((_, _) => Task.FromResult(new MirrorWebSocketFrameChannel(clientWs))));
        var ctx = new FakeCommandContext(OutputFormat.Json, config, secretStore: baseCtx.SecretStore, tempRoot: _tempRoot, isInputRedirected: false)
        {
            UnmatchedTokens = ["--", "echo", "hi"],
        };

        var cmd = new MirrorExecCommand(execRunner, identityStore, trustStore)
        {
            E2ee = true,
        };

        var exitCode = await cmd.ExecuteAsync(ctx);
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, exitCode);
        Assert.Contains($"[mirror:{MirrorErrorCodes.E2eeHandshakeFailed}]", ctx.OutputWriter.StderrText);
        Assert.Equal(MirrorErrorCodes.E2eeHandshakeFailed, await resetReceived.Task.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    private static HttpResponseMessage JsonResponse(HttpStatusCode statusCode, object payload) => new(statusCode)
    {
        Content = new StringContent(JsonSerializer.Serialize(payload, MirrorFrameCodec.JsonOptions), Encoding.UTF8, "application/json"),
    };

    private MirrorWorkspaceResolver CreateIsolatedWorkspaceResolver() =>
        new(new FakeHomePlatformProvider(Path.Combine(_tempRoot, "fake-home")));

    private sealed class FakeHomePlatformProvider(string userHomeDirectory) : IServicePlatformProvider
    {
        public ServicePlatformKind Platform => ServicePlatformKind.Linux;

        public string UserHomeDirectory => userHomeDirectory;

        public string? XdgConfigHome => null;

        public string? LocalAppDataDirectory => null;

        public string? CurrentProcessPath => null;

        public string? DotrackHomeOverride => null;
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request);
    }
}
