using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Dotrack.Abstractions.Commands;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Security;
using Dotrack.Plugin.Mirror.Tests.TestHelpers;
using Xunit;

namespace Dotrack.Plugin.Mirror.Tests;

public sealed class ProtocolFixtureContractTests
{
    private static readonly JsonDocument FixtureDocument = LoadFixtureDocument("frames.json");
    private static readonly JsonDocument DeviceAuthFixtureDocument = LoadFixtureDocument("device_auth.json");
    private static readonly JsonDocument Stage3FixtureDocument = LoadFixtureDocument("stage3.json");
    private static readonly JsonDocument UnifiedIdentityFixtureDocument = LoadFixtureDocument("unified_identity.json");
    private static readonly JsonDocument JoinCodeFixtureDocument = LoadFixtureDocument("join_code.json");
    private static readonly JsonDocument FileTransferFixtureDocument = LoadFixtureDocument("file_transfer.json");
    private static readonly JsonDocument FileTransferExtFixtureDocument = LoadFixtureDocument("file_transfer_ext.json");
    private static readonly JsonDocument JoinTokenFixtureDocument = LoadFixtureDocument("join_token.json");

    private static JsonDocument LoadFixtureDocument(string fileName)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "protocol", "mirror-v1", "fixtures", fileName);
            if (File.Exists(candidate))
            {
                return JsonDocument.Parse(File.ReadAllText(candidate, Encoding.UTF8));
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException($"Could not locate protocol/mirror-v1/fixtures/{fileName} from test output directory.");
    }

    [Fact]
    public void ProtocolConstants_MatchSharedFixture()
    {
        var root = FixtureDocument.RootElement;

        Assert.Equal(MirrorProtocolConstants.Version, root.GetProperty("version").GetByte());
        Assert.Equal(MirrorProtocolConstants.HeaderSizeBytes, root.GetProperty("headerSizeBytes").GetInt32());
        Assert.Equal(MirrorProtocolConstants.AgentIdPattern, root.GetProperty("agentIdPattern").GetString());
        Assert.Equal("leoninew/dotrack-plugins", MirrorProtocolConstants.DefaultRelayRepo);
        Assert.Equal("dotrack-plugin-mirror-relay-v", MirrorProtocolConstants.DefaultRelayTagPrefix);
        var fixtureDefaultRelayRepo = root.GetProperty("defaultRelayRepo").GetString();
        Assert.True(
            fixtureDefaultRelayRepo is "leoninew/dotrack-plugins" or "leoninew/dotrack-mirror",
            $"Unexpected fixture defaultRelayRepo '{fixtureDefaultRelayRepo}'.");

        var limits = root.GetProperty("limits");
        Assert.Equal(MirrorProtocolConstants.MaxChunkBytes, limits.GetProperty("maxChunkBytes").GetInt32());
        Assert.Equal(MirrorProtocolConstants.StreamWindowBytes, limits.GetProperty("streamWindowBytes").GetInt32());
        Assert.Equal(MirrorProtocolConstants.WindowReplenishThresholdBytes, limits.GetProperty("windowReplenishThresholdBytes").GetInt32());
        Assert.Equal(MirrorProtocolConstants.MaxConcurrentStreams, limits.GetProperty("maxConcurrentStreams").GetInt32());
        Assert.Equal(MirrorProtocolConstants.MaxWsMessageSize, limits.GetProperty("maxWsMessageSize").GetInt32());
        Assert.Equal(MirrorProtocolConstants.HeartbeatIntervalSeconds, limits.GetProperty("heartbeatIntervalSeconds").GetInt32());
        Assert.Equal(MirrorProtocolConstants.HeartbeatTimeoutSeconds, limits.GetProperty("heartbeatTimeoutSeconds").GetInt32());

        var flags = root.GetProperty("flags");
        Assert.Equal((ushort)MirrorFrameFlags.None, flags.GetProperty("none").GetUInt16());
        Assert.Equal((ushort)MirrorFrameFlags.Fin, flags.GetProperty("fin").GetUInt16());
        Assert.Equal((ushort)MirrorFrameFlags.Binary, flags.GetProperty("binary").GetUInt16());
        Assert.Equal((ushort)MirrorFrameFlags.Encrypted, flags.GetProperty("encrypted").GetUInt16());

        var exitCodes = root.GetProperty("exitCodes");
        Assert.Equal(MirrorProtocolConstants.ExitCodeSuccess, exitCodes.GetProperty("success").GetInt32());
        Assert.Equal(MirrorProtocolConstants.ExitCodeRuntimeError, exitCodes.GetProperty("runtimeError").GetInt32());
        Assert.Equal(MirrorProtocolConstants.ExitCodeUsageError, exitCodes.GetProperty("usageError").GetInt32());
        Assert.Equal(MirrorProtocolConstants.ExitCodeCommandNotFound, exitCodes.GetProperty("commandNotFound").GetInt32());
        Assert.Equal(MirrorProtocolConstants.ExitCodeCancelled, exitCodes.GetProperty("cancelled").GetInt32());
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, exitCodes.GetProperty("transportError").GetInt32());

        var frameTypes = root.GetProperty("frameTypes");
        Assert.Equal((byte)MirrorFrameType.AuthHello, frameTypes.GetProperty("authHello").GetByte());
        Assert.Equal((byte)MirrorFrameType.AuthOk, frameTypes.GetProperty("authOk").GetByte());
        Assert.Equal((byte)MirrorFrameType.AuthError, frameTypes.GetProperty("authError").GetByte());
        Assert.Equal((byte)MirrorFrameType.Ping, frameTypes.GetProperty("ping").GetByte());
        Assert.Equal((byte)MirrorFrameType.Pong, frameTypes.GetProperty("pong").GetByte());
        Assert.Equal((byte)MirrorFrameType.AuthChallenge, frameTypes.GetProperty("authChallenge").GetByte());
        Assert.Equal((byte)MirrorFrameType.AuthResponse, frameTypes.GetProperty("authResponse").GetByte());
        Assert.Equal((byte)MirrorFrameType.PairRequest, frameTypes.GetProperty("pairRequest").GetByte());
        Assert.Equal((byte)MirrorFrameType.PairDecision, frameTypes.GetProperty("pairDecision").GetByte());
        Assert.Equal((byte)MirrorFrameType.GrantRevoked, frameTypes.GetProperty("grantRevoked").GetByte());
        Assert.Equal((byte)MirrorFrameType.GrantRevokedAck, frameTypes.GetProperty("grantRevokedAck").GetByte());
        Assert.Equal((byte)MirrorFrameType.DeviceAuthChallenge, frameTypes.GetProperty("deviceAuthChallenge").GetByte());
        Assert.Equal((byte)MirrorFrameType.DeviceAuthChallengeResult, frameTypes.GetProperty("deviceAuthChallengeResult").GetByte());
        Assert.Equal((byte)MirrorFrameType.DeviceAuthExchange, frameTypes.GetProperty("deviceAuthExchange").GetByte());
        Assert.Equal((byte)MirrorFrameType.DeviceAuthExchangeResult, frameTypes.GetProperty("deviceAuthExchangeResult").GetByte());
        Assert.Equal((byte)MirrorFrameType.JobControl, frameTypes.GetProperty("jobControl").GetByte());
        Assert.Equal((byte)MirrorFrameType.JobControlResult, frameTypes.GetProperty("jobControlResult").GetByte());
        Assert.Equal((byte)MirrorFrameType.ExecOpen, frameTypes.GetProperty("execOpen").GetByte());
        Assert.Equal((byte)MirrorFrameType.ExecStarted, frameTypes.GetProperty("execStarted").GetByte());
        Assert.Equal((byte)MirrorFrameType.StdinData, frameTypes.GetProperty("stdinData").GetByte());
        Assert.Equal((byte)MirrorFrameType.StdoutData, frameTypes.GetProperty("stdoutData").GetByte());
        Assert.Equal((byte)MirrorFrameType.StderrData, frameTypes.GetProperty("stderrData").GetByte());
        Assert.Equal((byte)MirrorFrameType.ExecSignal, frameTypes.GetProperty("execSignal").GetByte());
        Assert.Equal((byte)MirrorFrameType.ExecExit, frameTypes.GetProperty("execExit").GetByte());
        Assert.Equal((byte)MirrorFrameType.StreamWindow, frameTypes.GetProperty("streamWindow").GetByte());
        Assert.Equal((byte)MirrorFrameType.StreamReset, frameTypes.GetProperty("streamReset").GetByte());

        var fixtureErrorCodes = root.GetProperty("errorCodes")
            .EnumerateArray()
            .Select(static e => e.GetString()!)
            .ToList();
        var joinCodeError = JoinCodeFixtureDocument.RootElement.GetProperty("errorCode").GetString()!;
        if (!fixtureErrorCodes.Contains(joinCodeError, StringComparer.Ordinal))
        {
            fixtureErrorCodes.Add(joinCodeError);
        }

        foreach (var fileErr in FileTransferFixtureDocument.RootElement.GetProperty("errorCodes").EnumerateArray())
        {
            var code = fileErr.GetString()!;
            if (!fixtureErrorCodes.Contains(code, StringComparer.Ordinal))
            {
                fixtureErrorCodes.Add(code);
            }
        }

        Assert.Equal(fixtureErrorCodes, MirrorErrorCodes.StandardErrorCodes);
    }

    [Fact]
    public void AgentIds_MatchSharedFixtureValidAndInvalidSets()
    {
        var root = FixtureDocument.RootElement;

        foreach (var valid in root.GetProperty("validAgentIds").EnumerateArray())
        {
            var id = valid.GetString()!;
            Assert.True(AgentIdValidator.IsValid(id), $"Expected valid agentId '{id}' to pass.");
            Assert.Equal(id, AgentIdValidator.ValidateOrThrow(id));
        }

        foreach (var invalid in root.GetProperty("invalidAgentIds").EnumerateArray())
        {
            var id = invalid.GetString()!;
            Assert.False(AgentIdValidator.IsValid(id), $"Expected invalid agentId '{id}' to fail.");
            Assert.Throws<CommandUsageException>(() => AgentIdValidator.ValidateOrThrow(id));
        }
    }

    [Fact]
    public void JsonSamples_BidirectionalHeaderAndTypedPayloadRoundTrip()
    {
        var samples = FixtureDocument.RootElement.GetProperty("jsonSamples").EnumerateArray().ToArray();
        Assert.Equal(12, samples.Length);

        foreach (var sample in samples)
        {
            var name = sample.GetProperty("name").GetString()!;
            var version = sample.GetProperty("version").GetByte();
            var frameType = (MirrorFrameType)sample.GetProperty("type").GetByte();
            var streamId = sample.GetProperty("streamId").GetUInt32();
            var flags = (MirrorFrameFlags)sample.GetProperty("flags").GetUInt16();
            var expectedHeaderHex = sample.GetProperty("headerHex").GetString()!;
            var payloadJson = sample.GetProperty("payload").GetRawText();

            // 1. Decode wire frame built from fixture headerHex + raw fixture payload JSON
            var fixtureHeaderBytes = Convert.FromHexString(expectedHeaderHex);
            var fixturePayloadBytes = Encoding.UTF8.GetBytes(payloadJson);
            var wireFromFixture = new byte[fixtureHeaderBytes.Length + fixturePayloadBytes.Length];
            Buffer.BlockCopy(fixtureHeaderBytes, 0, wireFromFixture, 0, fixtureHeaderBytes.Length);
            Buffer.BlockCopy(fixturePayloadBytes, 0, wireFromFixture, fixtureHeaderBytes.Length, fixturePayloadBytes.Length);

            var decoded = MirrorFrameCodec.Decode(wireFromFixture);
            Assert.Equal(version, decoded.Version);
            Assert.Equal(frameType, decoded.Type);
            Assert.Equal(streamId, decoded.StreamId);
            Assert.Equal(flags, decoded.Flags);

            // 2. Round-trip through the strongly-typed DTO and verify exact headerHex + JSON semantic equality
            var reencodedFrame = ReencodeTypedSample(decoded);
            var reencodedWire = MirrorFrameCodec.Encode(reencodedFrame);
            var actualHeaderHex = Convert.ToHexString(reencodedWire.AsSpan(0, MirrorProtocolConstants.HeaderSizeBytes)).ToLowerInvariant();
            Assert.Equal(expectedHeaderHex, actualHeaderHex);

            var redecoded = MirrorFrameCodec.Decode(reencodedWire);
            using var expectedDoc = JsonDocument.Parse(payloadJson);
            using var actualDoc = JsonDocument.Parse(redecoded.Payload);
            AssertJsonElementEquivalent(expectedDoc.RootElement, actualDoc.RootElement, name);
        }
    }

    [Fact]
    public void BinarySamples_BidirectionalWireHexExactMatch()
    {
        var samples = FixtureDocument.RootElement.GetProperty("binarySamples").EnumerateArray().ToArray();
        Assert.Equal(6, samples.Length);

        foreach (var sample in samples)
        {
            var version = sample.GetProperty("version").GetByte();
            var frameType = (MirrorFrameType)sample.GetProperty("type").GetByte();
            var streamId = sample.GetProperty("streamId").GetUInt32();
            var flags = (MirrorFrameFlags)sample.GetProperty("flags").GetUInt16();
            var expectedWireHex = sample.GetProperty("wireHex").GetString()!;
            var expectedPayloadHex = sample.GetProperty("payloadHex").GetString()!;

            var payloadBytes = expectedPayloadHex.Length == 0 ? [] : Convert.FromHexString(expectedPayloadHex);
            var frame = new MirrorFrame(version, frameType, streamId, flags, payloadBytes);

            var encoded = MirrorFrameCodec.Encode(frame);
            Assert.Equal(expectedWireHex, Convert.ToHexString(encoded).ToLowerInvariant());

            var decoded = MirrorFrameCodec.Decode(Convert.FromHexString(expectedWireHex));
            Assert.Equal(version, decoded.Version);
            Assert.Equal(frameType, decoded.Type);
            Assert.Equal(streamId, decoded.StreamId);
            Assert.Equal(flags, decoded.Flags);
            Assert.Equal(expectedPayloadHex, Convert.ToHexString(decoded.Payload.Span).ToLowerInvariant());
        }
    }

    [Fact]
    public void InvalidFrames_RejectedWithExpectedCanonicalErrorCodes()
    {
        var invalidFrames = FixtureDocument.RootElement.GetProperty("invalidFrames").EnumerateArray().ToArray();
        Assert.Equal(6, invalidFrames.Length);

        foreach (var invalid in invalidFrames)
        {
            var wireHex = invalid.GetProperty("wireHex").GetString()!;
            var expectedError = invalid.GetProperty("expectedError").GetString()!;
            var wireBytes = wireHex.Length == 0 ? [] : Convert.FromHexString(wireHex);

            var ex = Assert.Throws<MirrorProtocolException>(() => MirrorFrameCodec.Decode(wireBytes));
            Assert.Equal(expectedError, ex.ErrorCode);

            var ok = MirrorFrameCodec.TryDecode(wireBytes, out _, out var errorCode, out _);
            Assert.False(ok);
            Assert.Equal(expectedError, errorCode);
        }
    }

    [Fact]
    public void FrameTypePriorityClassification_FollowsSpecPreemptionRules()
    {
        Assert.True(MirrorFrameType.AuthHello.IsControlPriority());
        Assert.True(MirrorFrameType.AuthOk.IsControlPriority());
        Assert.True(MirrorFrameType.AuthError.IsControlPriority());
        Assert.True(MirrorFrameType.Ping.IsControlPriority());
        Assert.True(MirrorFrameType.Pong.IsControlPriority());
        Assert.True(MirrorFrameType.AuthChallenge.IsControlPriority());
        Assert.True(MirrorFrameType.AuthResponse.IsControlPriority());
        Assert.True(MirrorFrameType.PairRequest.IsControlPriority());
        Assert.True(MirrorFrameType.PairDecision.IsControlPriority());
        Assert.True(MirrorFrameType.GrantRevoked.IsControlPriority());
        Assert.True(MirrorFrameType.GrantRevokedAck.IsControlPriority());
        Assert.True(MirrorFrameType.DeviceAuthChallenge.IsControlPriority());
        Assert.True(MirrorFrameType.DeviceAuthChallengeResult.IsControlPriority());
        Assert.True(MirrorFrameType.DeviceAuthExchange.IsControlPriority());
        Assert.True(MirrorFrameType.DeviceAuthExchangeResult.IsControlPriority());
        Assert.True(MirrorFrameType.JobControl.IsControlPriority());
        Assert.True(MirrorFrameType.JobControlResult.IsControlPriority());
        Assert.True(MirrorFrameType.ExecSignal.IsControlPriority());
        Assert.True(MirrorFrameType.StreamWindow.IsControlPriority());
        Assert.True(MirrorFrameType.StreamReset.IsControlPriority());

        Assert.False(MirrorFrameType.ExecOpen.IsControlPriority());
        Assert.False(MirrorFrameType.ExecStarted.IsControlPriority());
        Assert.False(MirrorFrameType.StdinData.IsControlPriority());
        Assert.False(MirrorFrameType.StdoutData.IsControlPriority());
        Assert.False(MirrorFrameType.StderrData.IsControlPriority());
        Assert.False(MirrorFrameType.ExecExit.IsControlPriority());
    }

    [Fact]
    public async Task MirrorWebSocketFrameChannel_HandlesFragmentedBinaryMessagesAndCleanClose()
    {
        var (clientWs, serverWs) = InMemoryWebSocket.CreatePair();
        await using var client = new MirrorWebSocketFrameChannel(clientWs);
        await using var server = new MirrorWebSocketFrameChannel(serverWs);

        var largePayload = new byte[40000];
        for (var i = 0; i < largePayload.Length; i++)
        {
            largePayload[i] = (byte)(i % 251);
        }

        var sentFrame = MirrorFrame.CreateBinary(MirrorFrameType.StdoutData, streamId: 9, largePayload, fin: true);
        await client.SendFrameAsync(sentFrame);

        var received = await server.ReceiveFrameAsync();
        Assert.NotNull(received);
        Assert.Equal(MirrorFrameType.StdoutData, received.Value.Type);
        Assert.Equal(9u, received.Value.StreamId);
        Assert.True(received.Value.IsBinary);
        Assert.True(received.Value.IsFin);
        Assert.Equal(largePayload, received.Value.Payload.ToArray());

        // Verify non-binary TextMessage is rejected
        await clientWs.SendAsync(
            new ArraySegment<byte>(Encoding.UTF8.GetBytes("hello")),
            WebSocketMessageType.Text,
            endOfMessage: true,
            CancellationToken.None);

        var protoEx = await Assert.ThrowsAsync<MirrorProtocolException>(() => server.ReceiveFrameAsync());
        Assert.Equal(MirrorErrorCodes.InvalidRequest, protoEx.ErrorCode);

        // Clean close returns null
        await client.CloseGracefullyAsync();
        Assert.Null(await server.ReceiveFrameAsync());
    }

    [Fact]
    public void DeviceAuthFixture_ConstantsClientDeviceIdsAndRfc8032Ed25519VectorsMatchByteForByte()
    {
        var root = DeviceAuthFixtureDocument.RootElement;

        Assert.Equal(MirrorProtocolConstants.ClientDeviceIdPattern, root.GetProperty("clientDeviceIdPattern").GetString());
        Assert.Equal(MirrorProtocolConstants.ClaimSecretHeader, root.GetProperty("claimSecretHeader").GetString());
        Assert.Equal(MirrorProtocolConstants.DeviceKeyAlgorithmEd25519, root.GetProperty("keyAlgorithm").GetString());

        var policy = root.GetProperty("pairingPolicy");
        Assert.Equal(MirrorProtocolConstants.PairingDefaultTtlSeconds, policy.GetProperty("defaultTtlSeconds").GetInt32());
        Assert.Equal(MirrorProtocolConstants.PairingMaxTtlSeconds, policy.GetProperty("maxTtlSeconds").GetInt32());
        Assert.Equal(MirrorProtocolConstants.PairingClaimMemoryTtlSeconds, policy.GetProperty("claimMemoryTtlSeconds").GetInt32());
        Assert.Equal(MirrorProtocolConstants.DeviceChallengeTtlSeconds, policy.GetProperty("challengeTtlSeconds").GetInt32());
        Assert.Equal(MirrorProtocolConstants.DeviceTokenTtlSeconds, policy.GetProperty("deviceTokenTtlSeconds").GetInt32());
        Assert.Equal(MirrorProtocolConstants.PairProofMaxSkewSeconds, policy.GetProperty("proofMaxSkewSeconds").GetInt32());
        Assert.Equal(MirrorProtocolConstants.PairingRateLimitPerMinute, policy.GetProperty("rateLimitPerMinute").GetInt32());
        Assert.Equal(MirrorProtocolConstants.PairingMaxPendingPerAgent, policy.GetProperty("maxPendingPerAgent").GetInt32());
        Assert.Equal(MirrorProtocolConstants.PairingMaxGlobalCount, policy.GetProperty("maxGlobalPairings").GetInt32());

        foreach (var valid in root.GetProperty("validClientDeviceIds").EnumerateArray())
        {
            var id = valid.GetString()!;
            Assert.True(ClientDeviceIdValidator.IsValid(id), $"Expected valid clientDeviceId '{id}' to pass.");
            Assert.Equal(id, ClientDeviceIdValidator.ValidateOrThrow(id));
        }

        foreach (var invalid in root.GetProperty("invalidClientDeviceIds").EnumerateArray())
        {
            var id = invalid.GetString()!;
            Assert.False(ClientDeviceIdValidator.IsValid(id), $"Expected invalid clientDeviceId '{id}' to fail.");
            Assert.Throws<CommandUsageException>(() => ClientDeviceIdValidator.ValidateOrThrow(id));
        }

        // RFC 8032 Test Vector 1 deterministic keypair, fingerprint, pair-proof, and device-auth signatures
        var vec = root.GetProperty("ed25519Vector");
        var seedHex = vec.GetProperty("seedHex").GetString()!;
        var expectedSeedB64 = vec.GetProperty("seedBase64Url").GetString()!;
        var expectedPubHex = vec.GetProperty("publicKeyHex").GetString()!;
        var expectedPubB64 = vec.GetProperty("publicKeyBase64Url").GetString()!;
        var expectedFingerprint = vec.GetProperty("fingerprint").GetString()!;
        var agentId = vec.GetProperty("agentId").GetString()!;
        var clientDeviceId = vec.GetProperty("clientDeviceId").GetString()!;

        var derivedFromHex = Ed25519DeviceCrypto.FromSeed(Convert.FromHexString(seedHex));
        var derivedFromB64 = Ed25519DeviceCrypto.FromSeedBase64Url(expectedSeedB64);

        Assert.Equal(expectedSeedB64, derivedFromHex.SeedBase64Url);
        Assert.Equal(expectedPubB64, derivedFromHex.PublicKeyBase64Url);
        Assert.Equal(expectedFingerprint, derivedFromHex.Fingerprint);
        Assert.Equal(derivedFromHex, derivedFromB64);
        Assert.True(Ed25519DeviceCrypto.TryBase64UrlDecode(derivedFromHex.PublicKeyBase64Url, out var pubRawBytes));
        Assert.Equal(expectedPubHex, Convert.ToHexString(pubRawBytes).ToLowerInvariant());
        Assert.Equal(expectedFingerprint, Ed25519DeviceCrypto.ComputeFingerprintFromBase64Url(expectedPubB64));

        // pair-proof canonical message + deterministic signature + verification + tamper rejection
        var pairProof = vec.GetProperty("pairProof");
        var issuedAt = pairProof.GetProperty("issuedAt").GetString()!;
        var expectedPairMsg = pairProof.GetProperty("canonicalMessage").GetString()!;
        var expectedPairSig = pairProof.GetProperty("signatureBase64Url").GetString()!;

        var actualPairMsg = Ed25519DeviceCrypto.BuildPairProofMessage(
            agentId,
            clientDeviceId,
            MirrorProtocolConstants.DeviceKeyAlgorithmEd25519,
            expectedPubB64,
            issuedAt);
        Assert.Equal(expectedPairMsg, actualPairMsg);

        var actualPairSig = Ed25519DeviceCrypto.SignBase64Url(expectedSeedB64, actualPairMsg);
        Assert.Equal(expectedPairSig, actualPairSig);
        Assert.True(Ed25519DeviceCrypto.VerifyBase64Url(expectedPubB64, actualPairMsg, actualPairSig));

        // Tamper signature & message -> must reject
        var tamperedPairSig = FlipFirstSignatureByte(actualPairSig);
        Assert.False(Ed25519DeviceCrypto.VerifyBase64Url(expectedPubB64, actualPairMsg, tamperedPairSig));
        Assert.False(Ed25519DeviceCrypto.VerifyBase64Url(expectedPubB64, actualPairMsg + "x", actualPairSig));

        // device-auth canonical message + deterministic signature + verification + tamper rejection
        var deviceAuth = vec.GetProperty("deviceAuth");
        var challengeId = deviceAuth.GetProperty("challengeId").GetString()!;
        var nonce = deviceAuth.GetProperty("nonce").GetString()!;
        var expectedAuthMsg = deviceAuth.GetProperty("canonicalMessage").GetString()!;
        var expectedAuthSig = deviceAuth.GetProperty("signatureBase64Url").GetString()!;

        var actualAuthMsg = Ed25519DeviceCrypto.BuildDeviceAuthMessage(agentId, clientDeviceId, challengeId, nonce);
        Assert.Equal(expectedAuthMsg, actualAuthMsg);

        var actualAuthSig = Ed25519DeviceCrypto.SignBase64Url(expectedSeedB64, actualAuthMsg);
        Assert.Equal(expectedAuthSig, actualAuthSig);
        Assert.True(Ed25519DeviceCrypto.VerifyBase64Url(expectedPubB64, actualAuthMsg, actualAuthSig));

        var tamperedAuthSig = FlipFirstSignatureByte(actualAuthSig);
        Assert.False(Ed25519DeviceCrypto.VerifyBase64Url(expectedPubB64, actualAuthMsg, tamperedAuthSig));
        Assert.False(Ed25519DeviceCrypto.VerifyBase64Url(Ed25519DeviceCrypto.GenerateKeyPair().PublicKeyBase64Url, actualAuthMsg, actualAuthSig));
    }

    [Fact]
    public void DeviceAuthFixture_AllEightControlFramesRoundTripExactHeaderAndPayload()
    {
        var samples = DeviceAuthFixtureDocument.RootElement.GetProperty("frameSamples").EnumerateArray().ToArray();
        Assert.Equal(8, samples.Length);

        foreach (var sample in samples)
        {
            var name = sample.GetProperty("name").GetString()!;
            var version = sample.GetProperty("version").GetByte();
            var frameType = (MirrorFrameType)sample.GetProperty("type").GetByte();
            var streamId = sample.GetProperty("streamId").GetUInt32();
            var flags = (MirrorFrameFlags)sample.GetProperty("flags").GetUInt16();
            var expectedHeaderHex = sample.GetProperty("headerHex").GetString()!;
            var payloadJson = sample.GetProperty("payload").GetRawText();

            Assert.True(frameType.IsControlPriority(), $"Expected {name} ({frameType}) to be control-priority.");

            var fixtureHeaderBytes = Convert.FromHexString(expectedHeaderHex);
            var fixturePayloadBytes = Encoding.UTF8.GetBytes(payloadJson);
            var wireFromFixture = new byte[fixtureHeaderBytes.Length + fixturePayloadBytes.Length];
            Buffer.BlockCopy(fixtureHeaderBytes, 0, wireFromFixture, 0, fixtureHeaderBytes.Length);
            Buffer.BlockCopy(fixturePayloadBytes, 0, wireFromFixture, fixtureHeaderBytes.Length, fixturePayloadBytes.Length);

            var decoded = MirrorFrameCodec.Decode(wireFromFixture);
            Assert.Equal(version, decoded.Version);
            Assert.Equal(frameType, decoded.Type);
            Assert.Equal(streamId, decoded.StreamId);
            Assert.Equal(flags, decoded.Flags);

            var reencodedFrame = ReencodeTypedSample(decoded);
            var reencodedWire = MirrorFrameCodec.Encode(reencodedFrame);
            var actualHeaderHex = Convert.ToHexString(reencodedWire.AsSpan(0, MirrorProtocolConstants.HeaderSizeBytes)).ToLowerInvariant();
            Assert.Equal(expectedHeaderHex, actualHeaderHex);

            var redecoded = MirrorFrameCodec.Decode(reencodedWire);
            using var expectedDoc = JsonDocument.Parse(payloadJson);
            using var actualDoc = JsonDocument.Parse(redecoded.Payload);
            AssertJsonElementEquivalent(expectedDoc.RootElement, actualDoc.RootElement, name);
        }
    }

    [Fact]
    public void Stage3Fixture_E2eeRfc7748VectorsAndEncryptedFramesMatchByteForByte()
    {
        var root = Stage3FixtureDocument.RootElement;

        var constants = root.GetProperty("constants");
        Assert.Equal(MirrorProtocolConstants.E2eeAlgorithmX25519Aes256Gcm, constants.GetProperty("e2eeAlgorithm").GetString());
        Assert.Equal(MirrorProtocolConstants.E2eeFrameOverheadBytes, constants.GetProperty("e2eeOverheadBytes").GetInt32());
        Assert.Equal(MirrorProtocolConstants.E2eeMaxPlaintextChunkBytes, constants.GetProperty("e2eeMaxPlaintextLen").GetInt32());
        Assert.Equal(MirrorProtocolConstants.E2eeAadPrefix, constants.GetProperty("e2eeAadPrefix").GetString());
        Assert.Equal(MirrorProtocolConstants.E2eeSaltPrefix, constants.GetProperty("e2eeSaltPrefix").GetString());
        Assert.Equal(MirrorProtocolConstants.E2eeInfoC2A, constants.GetProperty("e2eeInfoC2A").GetString());
        Assert.Equal(MirrorProtocolConstants.E2eeInfoA2C, constants.GetProperty("e2eeInfoA2C").GetString());

        Assert.Equal((ushort)MirrorFrameFlags.Encrypted, root.GetProperty("flags").GetProperty("encrypted").GetUInt16());

        var stage3FrameTypes = root.GetProperty("stage3FrameTypes");
        Assert.Equal((byte)MirrorFrameType.JobControl, stage3FrameTypes.GetProperty("jobControl").GetByte());
        Assert.Equal((byte)MirrorFrameType.JobControlResult, stage3FrameTypes.GetProperty("jobControlResult").GetByte());

        foreach (var errCode in root.GetProperty("stage3ErrorCodes").EnumerateArray())
        {
            Assert.Contains(errCode.GetString()!, MirrorErrorCodes.StandardErrorCodes);
        }

        // RFC 7748 deterministic X25519 key derivation + HKDF-SHA256 directional key schedule
        var vec = root.GetProperty("e2eeVector");
        var requestId = vec.GetProperty("requestId").GetString()!;
        var clientPrivHex = vec.GetProperty("clientPrivateKeyHex").GetString()!;
        var clientPrivB64 = vec.GetProperty("clientPrivateKeyBase64Url").GetString()!;
        var clientPubHex = vec.GetProperty("clientPublicKeyHex").GetString()!;
        var clientPubB64 = vec.GetProperty("clientPublicKeyBase64Url").GetString()!;
        var agentPrivHex = vec.GetProperty("agentPrivateKeyHex").GetString()!;
        var agentPrivB64 = vec.GetProperty("agentPrivateKeyBase64Url").GetString()!;
        var agentPubHex = vec.GetProperty("agentPublicKeyHex").GetString()!;
        var agentPubB64 = vec.GetProperty("agentPublicKeyBase64Url").GetString()!;

        var clientKeyPair = MirrorE2eeSession.FromPrivateKey(Convert.FromHexString(clientPrivHex));
        var agentKeyPair = MirrorE2eeSession.FromPrivateKey(Convert.FromHexString(agentPrivHex));

        Assert.Equal(clientPrivB64, clientKeyPair.PrivateKeyBase64Url);
        Assert.Equal(clientPubB64, clientKeyPair.PublicKeyBase64Url);
        Assert.Equal(clientKeyPair, MirrorE2eeSession.FromPrivateKeyBase64Url(clientPrivB64));
        Assert.True(Ed25519DeviceCrypto.TryBase64UrlDecode(clientKeyPair.PublicKeyBase64Url, out var clientPubBytes));
        Assert.Equal(clientPubHex, Convert.ToHexString(clientPubBytes).ToLowerInvariant());

        Assert.Equal(agentPrivB64, agentKeyPair.PrivateKeyBase64Url);
        Assert.Equal(agentPubB64, agentKeyPair.PublicKeyBase64Url);
        Assert.Equal(agentKeyPair, MirrorE2eeSession.FromPrivateKeyBase64Url(agentPrivB64));
        Assert.True(Ed25519DeviceCrypto.TryBase64UrlDecode(agentKeyPair.PublicKeyBase64Url, out var agentPubBytes));
        Assert.Equal(agentPubHex, Convert.ToHexString(agentPubBytes).ToLowerInvariant());

        var clientDerived = MirrorE2eeSession.DeriveKeys(requestId, clientPrivB64, clientPubB64, agentPubB64, localIsClient: true);
        var agentDerived = MirrorE2eeSession.DeriveKeys(requestId, agentPrivB64, clientPubB64, agentPubB64, localIsClient: false);

        Assert.Equal(vec.GetProperty("sharedSecretHex").GetString(), Convert.ToHexString(clientDerived.SharedSecret).ToLowerInvariant());
        Assert.Equal(vec.GetProperty("saltHex").GetString(), Convert.ToHexString(clientDerived.Salt).ToLowerInvariant());
        Assert.Equal(vec.GetProperty("c2aKeyHex").GetString(), Convert.ToHexString(clientDerived.C2AKey).ToLowerInvariant());
        Assert.Equal(vec.GetProperty("c2aBaseIvHex").GetString(), Convert.ToHexString(clientDerived.C2ABaseIv).ToLowerInvariant());
        Assert.Equal(vec.GetProperty("a2cKeyHex").GetString(), Convert.ToHexString(clientDerived.A2CKey).ToLowerInvariant());
        Assert.Equal(vec.GetProperty("a2cBaseIvHex").GetString(), Convert.ToHexString(clientDerived.A2CBaseIv).ToLowerInvariant());

        Assert.Equal(clientDerived.SharedSecret, agentDerived.SharedSecret);
        Assert.Equal(clientDerived.Salt, agentDerived.Salt);
        Assert.Equal(clientDerived.C2AKey, agentDerived.C2AKey);
        Assert.Equal(clientDerived.C2ABaseIv, agentDerived.C2ABaseIv);
        Assert.Equal(clientDerived.A2CKey, agentDerived.A2CKey);
        Assert.Equal(clientDerived.A2CBaseIv, agentDerived.A2CBaseIv);

        // Encrypt & decrypt all 4 fixture frames and assert exact wireHex, aadHex, nonceHex, encryptedPayloadHex
        var agentVec = UnifiedIdentityFixtureDocument.RootElement.GetProperty("agentEd25519Vector");
        var fixtureAgentId = agentVec.GetProperty("agentId").GetString()!;
        var fixtureAgentDeviceId = agentVec.GetProperty("agentDeviceId").GetString()!;
        var fixtureAgentPub = agentVec.GetProperty("publicKeyBase64Url").GetString()!;
        var fixtureAgentSeed = agentVec.GetProperty("seedBase64Url").GetString()!;
        var signedAgentHandshake = MirrorE2eeSession.SignAgentHandshake(
            requestId,
            fixtureAgentId,
            fixtureAgentDeviceId,
            fixtureAgentPub,
            fixtureAgentSeed,
            clientKeyPair.PublicKeyBase64Url,
            agentKeyPair.PublicKeyBase64Url);

        using var clientSession = MirrorE2eeSession.CreateForClient(
            requestId,
            fixtureAgentId,
            clientKeyPair,
            signedAgentHandshake,
            pinnedAgentPublicKey: fixtureAgentPub,
            pinnedAgentDeviceId: fixtureAgentDeviceId);
        using var agentSession = MirrorE2eeSession.CreateForAgent(
            requestId,
            agentKeyPair,
            new E2eeHandshakePayload
            {
                Algorithm = MirrorProtocolConstants.E2eeAlgorithmX25519Aes256Gcm,
                EphemeralPublicKey = clientKeyPair.PublicKeyBase64Url,
            });

        var encryptedFrames = vec.GetProperty("encryptedFrames").EnumerateArray().ToArray();
        Assert.Equal(4, encryptedFrames.Length);

        MirrorFrame? firstEncryptedStdoutFrame = null;
        byte[]? firstEncryptedStdoutWire = null;
        Span<byte> actualNonce = stackalloc byte[MirrorE2eeSession.NonceSizeBytes];
        Span<byte> actualAad = stackalloc byte[MirrorE2eeSession.AadSizeBytes];

        foreach (var sample in encryptedFrames)
        {
            var direction = sample.GetProperty("direction").GetString()!;
            var version = sample.GetProperty("version").GetByte();
            var frameType = (MirrorFrameType)sample.GetProperty("type").GetByte();
            var streamId = sample.GetProperty("streamId").GetUInt32();
            var flags = (MirrorFrameFlags)sample.GetProperty("flags").GetUInt16();
            var seq = sample.GetProperty("seq").GetUInt64();
            var expectedHeaderHex = sample.GetProperty("headerHex").GetString()!;
            var expectedAadHex = sample.GetProperty("aadHex").GetString()!;
            var expectedNonceHex = sample.GetProperty("nonceHex").GetString()!;
            var expectedEncryptedPayloadHex = sample.GetProperty("encryptedPayloadHex").GetString()!;
            var expectedWireHex = sample.GetProperty("wireHex").GetString()!;
            var plaintextHex = sample.GetProperty("plaintextHex").GetString()!;
            var plaintextBytes = plaintextHex.Length == 0 ? [] : Convert.FromHexString(plaintextHex);

            var baseIv = string.Equals(direction, "c2a", StringComparison.Ordinal)
                ? clientDerived.C2ABaseIv
                : clientDerived.A2CBaseIv;

            MirrorE2eeSession.BuildNonce(baseIv, frameType, seq, actualNonce);
            Assert.Equal(expectedNonceHex, Convert.ToHexString(actualNonce).ToLowerInvariant());

            MirrorE2eeSession.BuildAad(version, frameType, flags, seq, actualAad);
            Assert.Equal(expectedAadHex, Convert.ToHexString(actualAad).ToLowerInvariant());

            var fin = (flags & MirrorFrameFlags.Fin) != 0;
            var encryptedFrame = string.Equals(direction, "c2a", StringComparison.Ordinal)
                ? clientSession.EncryptFrame(frameType, streamId, plaintextBytes, fin)
                : agentSession.EncryptFrame(frameType, streamId, plaintextBytes, fin);

            Assert.True(encryptedFrame.IsEncrypted);
            Assert.Equal(flags, encryptedFrame.Flags);
            Assert.Equal(expectedEncryptedPayloadHex, Convert.ToHexString(encryptedFrame.Payload.Span).ToLowerInvariant());

            var encodedWire = MirrorFrameCodec.Encode(encryptedFrame);
            Assert.Equal(expectedHeaderHex, Convert.ToHexString(encodedWire.AsSpan(0, MirrorProtocolConstants.HeaderSizeBytes)).ToLowerInvariant());
            Assert.Equal(expectedWireHex, Convert.ToHexString(encodedWire).ToLowerInvariant());

            var wireDecoded = MirrorFrameCodec.Decode(Convert.FromHexString(expectedWireHex));
            var decrypted = string.Equals(direction, "c2a", StringComparison.Ordinal)
                ? agentSession.DecryptFrame(wireDecoded)
                : clientSession.DecryptFrame(wireDecoded);

            Assert.Equal(plaintextBytes, decrypted);

            if (firstEncryptedStdoutFrame is null && frameType == MirrorFrameType.StdoutData)
            {
                firstEncryptedStdoutFrame = wireDecoded;
                firstEncryptedStdoutWire = encodedWire;
            }
        }

        // Negative security assertions: replay, tampered ciphertext, forged FlagFin, plaintext downgrade, low-order key
        Assert.NotNull(firstEncryptedStdoutFrame);
        Assert.NotNull(firstEncryptedStdoutWire);

        // 1. Replay of seq=0 after seq=0 & seq=1 already decrypted must fail
        var replayEx = Assert.Throws<MirrorProtocolException>(() => clientSession.DecryptFrame(firstEncryptedStdoutFrame.Value));
        Assert.Equal(MirrorErrorCodes.E2eeHandshakeFailed, replayEx.ErrorCode);

        // 2. Tampered ciphertext / tag on a fresh session must fail
        using var freshClientSession = MirrorE2eeSession.CreateForClient(
            requestId,
            fixtureAgentId,
            clientKeyPair,
            signedAgentHandshake,
            pinnedAgentPublicKey: fixtureAgentPub,
            pinnedAgentDeviceId: fixtureAgentDeviceId);
        var tamperedPayload = firstEncryptedStdoutFrame.Value.Payload.ToArray();
        tamperedPayload[^1] ^= 0xFF;
        var tamperedFrame = new MirrorFrame(
            firstEncryptedStdoutFrame.Value.Version,
            firstEncryptedStdoutFrame.Value.Type,
            firstEncryptedStdoutFrame.Value.StreamId,
            firstEncryptedStdoutFrame.Value.Flags,
            tamperedPayload);
        var tamperEx = Assert.Throws<MirrorProtocolException>(() => freshClientSession.DecryptFrame(tamperedFrame));
        Assert.Equal(MirrorErrorCodes.E2eeHandshakeFailed, tamperEx.ErrorCode);

        // 3. Forged FlagFin (covered by AAD) must fail
        var forgedFinFrame = new MirrorFrame(
            firstEncryptedStdoutFrame.Value.Version,
            firstEncryptedStdoutFrame.Value.Type,
            firstEncryptedStdoutFrame.Value.StreamId,
            firstEncryptedStdoutFrame.Value.Flags ^ MirrorFrameFlags.Fin,
            firstEncryptedStdoutFrame.Value.Payload);
        var forgedFinEx = Assert.Throws<MirrorProtocolException>(() => freshClientSession.DecryptFrame(forgedFinFrame));
        Assert.Equal(MirrorErrorCodes.E2eeHandshakeFailed, forgedFinEx.ErrorCode);

        // 4. Plaintext downgrade (missing Encrypted flag) must fail
        var plaintextDowngrade = MirrorFrame.CreateBinary(MirrorFrameType.StdoutData, streamId: 5, "plain"u8.ToArray(), fin: true);
        var downgradeEx = Assert.Throws<MirrorProtocolException>(() => freshClientSession.DecryptFrame(plaintextDowngrade));
        Assert.Equal(MirrorErrorCodes.E2eeHandshakeFailed, downgradeEx.ErrorCode);

        // 5. All-zero low-order X25519 remote public key must fail even with valid signature
        var allZeroPub = Ed25519DeviceCrypto.Base64UrlEncode(new byte[32]);
        var lowOrderSigned = MirrorE2eeSession.SignAgentHandshake(
            requestId,
            fixtureAgentId,
            fixtureAgentDeviceId,
            fixtureAgentPub,
            fixtureAgentSeed,
            clientKeyPair.PublicKeyBase64Url,
            allZeroPub);
        var lowOrderEx = Assert.Throws<MirrorProtocolException>(() => MirrorE2eeSession.CreateForClient(
            requestId,
            fixtureAgentId,
            clientKeyPair,
            lowOrderSigned,
            pinnedAgentPublicKey: fixtureAgentPub,
            pinnedAgentDeviceId: fixtureAgentDeviceId));
        Assert.Equal(MirrorErrorCodes.E2eeHandshakeFailed, lowOrderEx.ErrorCode);
    }

    [Fact]
    public void UnifiedIdentityFixture_Rfc8032Vector2ThreeSignaturesAndSixFramesMatchByteForByte()
    {
        var root = UnifiedIdentityFixtureDocument.RootElement;

        Assert.Equal(MirrorProtocolConstants.AgentStoreSchemaVersion, root.GetProperty("agentStoreSchemaVersion").GetInt32());

        var frameTypes = root.GetProperty("frameTypes");
        Assert.Equal((byte)MirrorFrameType.AuthChallenge, frameTypes.GetProperty("authChallenge").GetByte());
        Assert.Equal((byte)MirrorFrameType.AuthResponse, frameTypes.GetProperty("authResponse").GetByte());

        var headers = root.GetProperty("headers");
        Assert.Equal(MirrorProtocolConstants.RelayApiAgentIdHeader, headers.GetProperty("agentId").GetString());
        Assert.Equal(MirrorProtocolConstants.RelayApiDeviceIdHeader, headers.GetProperty("deviceId").GetString());
        Assert.Equal(MirrorProtocolConstants.RelayApiTimestampHeader, headers.GetProperty("timestamp").GetString());
        Assert.Equal(MirrorProtocolConstants.RelayApiSignatureHeader, headers.GetProperty("signature").GetString());

        var prefixes = root.GetProperty("prefixes");
        Assert.Equal(MirrorProtocolConstants.TunnelAuthPrefix, prefixes.GetProperty("tunnelAuth").GetString());
        Assert.Equal(MirrorProtocolConstants.RelayApiPrefix, prefixes.GetProperty("relayApi").GetString());
        Assert.Equal(MirrorProtocolConstants.E2eeHandshakePrefix, prefixes.GetProperty("e2eeHandshake").GetString());

        // RFC 8032 Vector 2 deterministic key derivation & fingerprint
        var vec = root.GetProperty("agentEd25519Vector");
        var seedHex = vec.GetProperty("seedHex").GetString()!;
        var expectedSeedB64 = vec.GetProperty("seedBase64Url").GetString()!;
        var expectedPubHex = vec.GetProperty("publicKeyHex").GetString()!;
        var expectedPubB64 = vec.GetProperty("publicKeyBase64Url").GetString()!;
        var expectedFingerprint = vec.GetProperty("fingerprint").GetString()!;
        var agentId = vec.GetProperty("agentId").GetString()!;
        var agentDeviceId = vec.GetProperty("agentDeviceId").GetString()!;

        var derived = Ed25519DeviceCrypto.FromSeed(Convert.FromHexString(seedHex));
        Assert.Equal(expectedSeedB64, derived.SeedBase64Url);
        Assert.Equal(expectedPubB64, derived.PublicKeyBase64Url);
        Assert.Equal(expectedFingerprint, derived.Fingerprint);
        Assert.Equal(derived, Ed25519DeviceCrypto.FromSeedBase64Url(expectedSeedB64));
        Assert.True(Ed25519DeviceCrypto.TryBase64UrlDecode(derived.PublicKeyBase64Url, out var pubBytes));
        Assert.Equal(expectedPubHex, Convert.ToHexString(pubBytes).ToLowerInvariant());

        // 1. tunnel-auth canonical message & signature
        var tunnelAuth = vec.GetProperty("tunnelAuth");
        var tunnelMsg = Ed25519DeviceCrypto.BuildTunnelAuthMessage(
            agentId,
            agentDeviceId,
            expectedPubB64,
            tunnelAuth.GetProperty("challengeId").GetString()!,
            tunnelAuth.GetProperty("nonce").GetString()!);
        Assert.Equal(tunnelAuth.GetProperty("canonicalMessage").GetString(), tunnelMsg);
        var tunnelSig = Ed25519DeviceCrypto.SignBase64Url(expectedSeedB64, tunnelMsg);
        Assert.Equal(tunnelAuth.GetProperty("signatureBase64Url").GetString(), tunnelSig);
        Assert.True(Ed25519DeviceCrypto.VerifyBase64Url(expectedPubB64, tunnelMsg, tunnelSig));
        Assert.False(Ed25519DeviceCrypto.VerifyBase64Url(expectedPubB64, tunnelMsg, FlipFirstSignatureByte(tunnelSig)));

        // 2. relay-api canonical message & signature
        var relayApi = vec.GetProperty("relayApiAuth");
        var relayMsg = Ed25519DeviceCrypto.BuildRelayApiMessage(
            relayApi.GetProperty("method").GetString()!,
            relayApi.GetProperty("path").GetString()!,
            agentId,
            agentDeviceId,
            relayApi.GetProperty("timestamp").GetString()!);
        Assert.Equal(relayApi.GetProperty("canonicalMessage").GetString(), relayMsg);
        var relaySig = Ed25519DeviceCrypto.SignBase64Url(expectedSeedB64, relayMsg);
        Assert.Equal(relayApi.GetProperty("signatureBase64Url").GetString(), relaySig);
        Assert.True(Ed25519DeviceCrypto.VerifyBase64Url(expectedPubB64, relayMsg, relaySig));
        Assert.False(Ed25519DeviceCrypto.VerifyBase64Url(expectedPubB64, relayMsg, FlipFirstSignatureByte(relaySig)));

        // 3. e2ee-handshake canonical message, signature, and MirrorE2eeSession anti-MITM enforcement
        var e2eeAuth = vec.GetProperty("e2eeHandshakeAuth");
        var e2eeReqId = e2eeAuth.GetProperty("requestId").GetString()!;
        var clientEphPub = e2eeAuth.GetProperty("clientEphemeralPublicKey").GetString()!;
        var agentEphPub = e2eeAuth.GetProperty("agentEphemeralPublicKey").GetString()!;
        var e2eeMsg = Ed25519DeviceCrypto.BuildE2eeHandshakeMessage(
            e2eeReqId,
            agentId,
            agentDeviceId,
            clientEphPub,
            agentEphPub);
        Assert.Equal(e2eeAuth.GetProperty("canonicalMessage").GetString(), e2eeMsg);
        var signedHandshake = MirrorE2eeSession.SignAgentHandshake(
            e2eeReqId,
            agentId,
            agentDeviceId,
            expectedPubB64,
            expectedSeedB64,
            clientEphPub,
            agentEphPub);
        Assert.Equal(e2eeAuth.GetProperty("signatureBase64Url").GetString(), signedHandshake.Signature);

        var stage3Vec = Stage3FixtureDocument.RootElement.GetProperty("e2eeVector");
        var clientEphPair = MirrorE2eeSession.FromPrivateKey(Convert.FromHexString(stage3Vec.GetProperty("clientPrivateKeyHex").GetString()!));
        Assert.Equal(clientEphPub, clientEphPair.PublicKeyBase64Url);

        // Accepts valid signed handshake with matching pin
        using (var okSession = MirrorE2eeSession.CreateForClient(e2eeReqId, agentId, clientEphPair, signedHandshake, expectedPubB64, agentDeviceId))
        {
            Assert.NotNull(okSession);
        }

        // Rejects unsigned handshake
        var unsignedHandshake = signedHandshake with { Signature = null };
        var unsignedEx = Assert.Throws<MirrorProtocolException>(() =>
            MirrorE2eeSession.CreateForClient(e2eeReqId, agentId, clientEphPair, unsignedHandshake));
        Assert.Equal(MirrorErrorCodes.E2eeHandshakeFailed, unsignedEx.ErrorCode);

        // Rejects tampered signature
        var tamperedHandshake = signedHandshake with { Signature = FlipFirstSignatureByte(signedHandshake.Signature!) };
        var tamperedEx = Assert.Throws<MirrorProtocolException>(() =>
            MirrorE2eeSession.CreateForClient(e2eeReqId, agentId, clientEphPair, tamperedHandshake, expectedPubB64, agentDeviceId));
        Assert.Equal(MirrorErrorCodes.E2eeHandshakeFailed, tamperedEx.ErrorCode);

        // Rejects mismatched pinned public key (MITM attack)
        var attackerKey = Ed25519DeviceCrypto.GenerateKeyPair();
        var mitmHandshake = MirrorE2eeSession.SignAgentHandshake(
            e2eeReqId,
            agentId,
            agentDeviceId,
            attackerKey.PublicKeyBase64Url,
            attackerKey.SeedBase64Url,
            clientEphPub,
            agentEphPub);
        var mitmEx = Assert.Throws<MirrorProtocolException>(() =>
            MirrorE2eeSession.CreateForClient(e2eeReqId, agentId, clientEphPair, mitmHandshake, expectedPubB64, agentDeviceId));
        Assert.Equal(MirrorErrorCodes.E2eeHandshakeFailed, mitmEx.ErrorCode);

        // Rejects mismatched pinned agentDeviceId
        var wrongDevEx = Assert.Throws<MirrorProtocolException>(() =>
            MirrorE2eeSession.CreateForClient(e2eeReqId, agentId, clientEphPair, signedHandshake, expectedPubB64, "dev-different-0001"));
        Assert.Equal(MirrorErrorCodes.E2eeHandshakeFailed, wrongDevEx.ErrorCode);

        // 4. All 6 Stage 4 frameSamples round-trip exact headerHex and JSON payload
        var frameSamples = root.GetProperty("frameSamples").EnumerateArray().ToArray();
        Assert.Equal(6, frameSamples.Length);
        foreach (var sample in frameSamples)
        {
            var name = sample.GetProperty("name").GetString()!;
            var version = sample.GetProperty("version").GetByte();
            var frameType = (MirrorFrameType)sample.GetProperty("type").GetByte();
            var streamId = sample.GetProperty("streamId").GetUInt32();
            var flags = (MirrorFrameFlags)sample.GetProperty("flags").GetUInt16();
            var expectedHeaderHex = sample.GetProperty("headerHex").GetString()!;
            var payloadJson = sample.GetProperty("payload").GetRawText();

            var fixtureHeaderBytes = Convert.FromHexString(expectedHeaderHex);
            var fixturePayloadBytes = Encoding.UTF8.GetBytes(payloadJson);
            var wireFromFixture = new byte[fixtureHeaderBytes.Length + fixturePayloadBytes.Length];
            Buffer.BlockCopy(fixtureHeaderBytes, 0, wireFromFixture, 0, fixtureHeaderBytes.Length);
            Buffer.BlockCopy(fixturePayloadBytes, 0, wireFromFixture, fixtureHeaderBytes.Length, fixturePayloadBytes.Length);

            var decoded = MirrorFrameCodec.Decode(wireFromFixture);
            Assert.Equal(version, decoded.Version);
            Assert.Equal(frameType, decoded.Type);
            Assert.Equal(streamId, decoded.StreamId);
            Assert.Equal(flags, decoded.Flags);

            var reencodedFrame = ReencodeTypedSample(decoded);
            var reencodedWire = MirrorFrameCodec.Encode(reencodedFrame);
            var actualHeaderHex = Convert.ToHexString(reencodedWire.AsSpan(0, MirrorProtocolConstants.HeaderSizeBytes)).ToLowerInvariant();
            Assert.Equal(expectedHeaderHex, actualHeaderHex);

            var redecoded = MirrorFrameCodec.Decode(reencodedWire);
            using var expectedDoc = JsonDocument.Parse(payloadJson);
            using var actualDoc = JsonDocument.Parse(redecoded.Payload);
            AssertJsonElementEquivalent(expectedDoc.RootElement, actualDoc.RootElement, name);
        }
    }

    [Fact]
    public void Stage3Fixture_JsonSamplesRoundTripExactHeaderAndPayload()
    {
        var samples = Stage3FixtureDocument.RootElement.GetProperty("jsonSamples").EnumerateArray().ToArray();
        Assert.Equal(3, samples.Length);

        foreach (var sample in samples)
        {
            var name = sample.GetProperty("name").GetString()!;
            var version = sample.GetProperty("version").GetByte();
            var frameType = (MirrorFrameType)sample.GetProperty("type").GetByte();
            var streamId = sample.GetProperty("streamId").GetUInt32();
            var flags = (MirrorFrameFlags)sample.GetProperty("flags").GetUInt16();
            var expectedHeaderHex = sample.GetProperty("headerHex").GetString()!;
            var payloadJson = sample.GetProperty("payload").GetRawText();

            var fixtureHeaderBytes = Convert.FromHexString(expectedHeaderHex);
            var fixturePayloadBytes = Encoding.UTF8.GetBytes(payloadJson);
            var wireFromFixture = new byte[fixtureHeaderBytes.Length + fixturePayloadBytes.Length];
            Buffer.BlockCopy(fixtureHeaderBytes, 0, wireFromFixture, 0, fixtureHeaderBytes.Length);
            Buffer.BlockCopy(fixturePayloadBytes, 0, wireFromFixture, fixtureHeaderBytes.Length, fixturePayloadBytes.Length);

            var decoded = MirrorFrameCodec.Decode(wireFromFixture);
            Assert.Equal(version, decoded.Version);
            Assert.Equal(frameType, decoded.Type);
            Assert.Equal(streamId, decoded.StreamId);
            Assert.Equal(flags, decoded.Flags);

            var reencodedFrame = ReencodeTypedSample(decoded);
            var reencodedWire = MirrorFrameCodec.Encode(reencodedFrame);
            var actualHeaderHex = Convert.ToHexString(reencodedWire.AsSpan(0, MirrorProtocolConstants.HeaderSizeBytes)).ToLowerInvariant();
            Assert.Equal(expectedHeaderHex, actualHeaderHex);

            var redecoded = MirrorFrameCodec.Decode(reencodedWire);
            using var expectedDoc = JsonDocument.Parse(payloadJson);
            using var actualDoc = JsonDocument.Parse(redecoded.Payload);
            AssertJsonElementEquivalent(expectedDoc.RootElement, actualDoc.RootElement, name);
        }
    }

    [Fact]
    public void JoinCodeFixture_NormalizationDeterministicProofAndFrameSample_MatchByteForByte()
    {
        var root = JoinCodeFixtureDocument.RootElement;

        Assert.Equal(MirrorProtocolConstants.JoinCodeDomainPrefix, root.GetProperty("domainPrefix").GetString());
        Assert.Equal(MirrorProtocolConstants.JoinCodeAlphabet, root.GetProperty("alphabet").GetString());
        Assert.Equal(MirrorProtocolConstants.JoinCodeLength, root.GetProperty("codeLength").GetInt32());
        Assert.Equal(MirrorErrorCodes.JoinCodeInvalid, root.GetProperty("errorCode").GetString());
        Assert.Contains(MirrorErrorCodes.JoinCodeInvalid, MirrorErrorCodes.StandardErrorCodes);

        var policy = root.GetProperty("policy");
        Assert.Equal(MirrorProtocolConstants.JoinCodeDefaultTtlSeconds, policy.GetProperty("defaultTtlSeconds").GetInt32());
        Assert.Equal(MirrorProtocolConstants.JoinCodeMinTtlSeconds, policy.GetProperty("minTtlSeconds").GetInt32());
        Assert.Equal(MirrorProtocolConstants.JoinCodeMaxTtlSeconds, policy.GetProperty("maxTtlSeconds").GetInt32());
        Assert.Equal(MirrorProtocolConstants.JoinCodeDefaultMaxUses, policy.GetProperty("defaultMaxUses").GetInt32());
        Assert.Equal(MirrorProtocolConstants.JoinCodeMaxUsesLimit, policy.GetProperty("maxUsesLimit").GetInt32());
        Assert.Equal(MirrorProtocolConstants.JoinCodeMaxFailedAttempts, policy.GetProperty("maxFailedAttempts").GetInt32());
        Assert.Equal(MirrorProtocolConstants.MaxJoinProofLength, policy.GetProperty("maxJoinProofLength").GetInt32());

        foreach (var sample in root.GetProperty("normalizationSamples").EnumerateArray())
        {
            var input = sample.GetProperty("input").GetString()!;
            var expected = sample.GetProperty("expected").GetString()!;
            Assert.True(JoinCodeCrypto.TryNormalize(input, out var actual), $"Expected '{input}' to normalize.");
            Assert.Equal(expected, actual);
            Assert.Equal($"{expected[..4]}-{expected[4..]}", JoinCodeCrypto.FormatDisplay(actual));
        }

        foreach (var invalid in root.GetProperty("invalidCodes").EnumerateArray())
        {
            var raw = invalid.GetString();
            Assert.False(JoinCodeCrypto.TryNormalize(raw, out _), $"Expected '{raw}' to be rejected.");
        }

        var vector = root.GetProperty("vector");
        var displayCode = vector.GetProperty("joinCodeDisplay").GetString()!;
        var normalizedCode = vector.GetProperty("joinCodeNormalized").GetString()!;
        var agentId = vector.GetProperty("agentId").GetString()!;
        var clientDeviceId = vector.GetProperty("clientDeviceId").GetString()!;
        var clientPublicKey = vector.GetProperty("clientPublicKey").GetString()!;
        var issuedAt = vector.GetProperty("clientProofIssuedAt").GetString()!;
        var expectedCanonical = vector.GetProperty("canonicalMessage").GetString()!;
        var expectedHex = vector.GetProperty("joinProofHex").GetString()!;
        var expectedBase64Url = vector.GetProperty("joinProofBase64Url").GetString()!;

        Assert.True(JoinCodeCrypto.TryNormalize(displayCode, out var norm));
        Assert.Equal(normalizedCode, norm);
        Assert.Equal(expectedCanonical, JoinCodeCrypto.BuildJoinProofMessage(agentId, clientDeviceId, clientPublicKey, issuedAt));

        var actualProof = JoinCodeCrypto.ComputeProof(displayCode, agentId, clientDeviceId, clientPublicKey, issuedAt);
        Assert.Equal(expectedBase64Url, actualProof);
        Assert.True(Ed25519DeviceCrypto.TryBase64UrlDecode(actualProof, out var rawProofBytes));
        Assert.Equal(expectedHex, Convert.ToHexString(rawProofBytes).ToLowerInvariant());

        Assert.True(JoinCodeCrypto.VerifyProof(displayCode, agentId, clientDeviceId, clientPublicKey, issuedAt, expectedBase64Url));
        Assert.True(JoinCodeCrypto.VerifyProof(normalizedCode, agentId, clientDeviceId, clientPublicKey, issuedAt, expectedBase64Url));
        Assert.False(JoinCodeCrypto.VerifyProof(displayCode, "other-agent", clientDeviceId, clientPublicKey, issuedAt, expectedBase64Url));
        Assert.False(JoinCodeCrypto.VerifyProof(displayCode, agentId, clientDeviceId, clientPublicKey, "2026-12-17T06:00:01Z", expectedBase64Url));

        var tamperedChar = expectedBase64Url[0] == 'A' ? 'B' : 'A';
        var tamperedProof = tamperedChar + expectedBase64Url[1..];
        Assert.False(JoinCodeCrypto.VerifyProof(displayCode, agentId, clientDeviceId, clientPublicKey, issuedAt, tamperedProof));

        // Verify PAIR_REQUEST frame with joinProof headerHex and round-trip payload
        var frameSample = root.GetProperty("frameSample");
        var frameType = (MirrorFrameType)frameSample.GetProperty("type").GetByte();
        var streamId = frameSample.GetProperty("streamId").GetUInt32();
        var flags = (MirrorFrameFlags)frameSample.GetProperty("flags").GetUInt16();
        var expectedHeaderHex = frameSample.GetProperty("headerHex").GetString()!;
        var payloadElement = frameSample.GetProperty("payload");
        var payloadBytes = Encoding.UTF8.GetBytes(payloadElement.GetRawText());

        var encoded = MirrorFrameCodec.Encode(MirrorFrame.Create(frameType, streamId, flags, payloadBytes));
        Assert.Equal(expectedHeaderHex, Convert.ToHexString(encoded.AsSpan(0, MirrorProtocolConstants.HeaderSizeBytes)).ToLowerInvariant());

        var decoded = MirrorFrameCodec.Decode(encoded);
        var pairRequest = decoded.DecodeJsonPayload<PairRequestPayload>();
        Assert.Equal(expectedBase64Url, pairRequest.JoinProof);
        Assert.True(JoinCodeCrypto.VerifyProof(
            displayCode,
            pairRequest.AgentId,
            pairRequest.ClientDeviceId,
            pairRequest.ClientPublicKey,
            pairRequest.ClientProofIssuedAt,
            pairRequest.JoinProof));

        var reEncoded = ReencodeTypedSample(decoded);
        using var reEncodedDoc = JsonDocument.Parse(reEncoded.Payload);
        AssertJsonElementEquivalent(payloadElement, reEncodedDoc.RootElement, "join_code.frameSample.payload");
    }

    [Fact]
    public void FileTransferFixture_ConstantsErrorsFramesAndE2eeChunkVectors_MatchByteForByte()
    {
        var root = FileTransferFixtureDocument.RootElement;

        // 1. Constants
        var constants = root.GetProperty("constants");
        Assert.Equal(MirrorProtocolConstants.DefaultFileChunkBytes, constants.GetProperty("defaultFileChunkBytes").GetInt32());
        Assert.Equal(MirrorProtocolConstants.MinFileChunkBytes, constants.GetProperty("minFileChunkBytes").GetInt32());
        Assert.Equal(MirrorProtocolConstants.MaxFileChunkBytes, constants.GetProperty("maxFileChunkBytes").GetInt32());
        Assert.Equal(MirrorProtocolConstants.DefaultFileWindowBytes, constants.GetProperty("defaultFileWindowBytes").GetInt32());
        Assert.Equal(MirrorProtocolConstants.MinFileWindowBytes, constants.GetProperty("minFileWindowBytes").GetInt32());
        Assert.Equal(MirrorProtocolConstants.MaxFileWindowBytes, constants.GetProperty("maxFileWindowBytes").GetInt32());
        Assert.Equal(MirrorProtocolConstants.DefaultFileIdleTimeoutSeconds, constants.GetProperty("defaultFileIdleTimeoutSeconds").GetInt32());
        Assert.Equal(MirrorProtocolConstants.DefaultMaxTransferStreams, constants.GetProperty("defaultMaxTransferStreams").GetInt32());

        // 2. Frame types (all defined, none control priority)
        var frameTypes = root.GetProperty("frameTypes");
        Assert.Equal((byte)MirrorFrameType.FileOpen, frameTypes.GetProperty("fileOpen").GetByte());
        Assert.Equal((byte)MirrorFrameType.FileReady, frameTypes.GetProperty("fileReady").GetByte());
        Assert.Equal((byte)MirrorFrameType.FileChunk, frameTypes.GetProperty("fileChunk").GetByte());
        Assert.Equal((byte)MirrorFrameType.FileDone, frameTypes.GetProperty("fileDone").GetByte());
        foreach (var ft in new[] { MirrorFrameType.FileOpen, MirrorFrameType.FileReady, MirrorFrameType.FileChunk, MirrorFrameType.FileDone })
        {
            Assert.True(ft.IsValid());
            Assert.False(ft.IsControlPriority());
        }

        // 3. Error codes
        var expectedErrors = root.GetProperty("errorCodes").EnumerateArray().Select(static e => e.GetString()!).ToArray();
        Assert.Equal(9, expectedErrors.Length);
        foreach (var err in expectedErrors)
        {
            Assert.Contains(err, MirrorErrorCodes.StandardErrorCodes);
        }

        // 4. JSON samples (FILE_OPEN, FILE_READY, FILE_DONE client & agent)
        foreach (var sample in root.GetProperty("jsonSamples").EnumerateArray())
        {
            var name = sample.GetProperty("name").GetString()!;
            var type = (MirrorFrameType)sample.GetProperty("type").GetByte();
            var streamId = sample.GetProperty("streamId").GetUInt32();
            var flags = (MirrorFrameFlags)sample.GetProperty("flags").GetUInt16();
            var expectedHeaderHex = sample.GetProperty("headerHex").GetString()!;
            var payloadElement = sample.GetProperty("payload");
            var payloadBytes = Encoding.UTF8.GetBytes(payloadElement.GetRawText());

            var wire = MirrorFrameCodec.Encode(MirrorFrame.Create(type, streamId, flags, payloadBytes));
            Assert.Equal(expectedHeaderHex, Convert.ToHexString(wire.AsSpan(0, MirrorProtocolConstants.HeaderSizeBytes)).ToLowerInvariant());

            var decoded = MirrorFrameCodec.Decode(wire);
            var reencoded = ReencodeTypedSample(decoded);
            using var actualDoc = JsonDocument.Parse(reencoded.Payload);
            AssertJsonElementEquivalent(payloadElement, actualDoc.RootElement, name);
        }

        // 5. Plaintext binary samples (FILE_CHUNK)
        foreach (var sample in root.GetProperty("binarySamples").EnumerateArray())
        {
            var type = (MirrorFrameType)sample.GetProperty("type").GetByte();
            var streamId = sample.GetProperty("streamId").GetUInt32();
            var flags = (MirrorFrameFlags)sample.GetProperty("flags").GetUInt16();
            var payloadBytes = Convert.FromHexString(sample.GetProperty("payloadHex").GetString()!);
            var expectedHeaderHex = sample.GetProperty("headerHex").GetString()!;
            var expectedWireHex = sample.GetProperty("wireHex").GetString()!;

            var wire = MirrorFrameCodec.Encode(MirrorFrame.Create(type, streamId, flags, payloadBytes));
            Assert.Equal(expectedHeaderHex, Convert.ToHexString(wire.AsSpan(0, MirrorProtocolConstants.HeaderSizeBytes)).ToLowerInvariant());
            Assert.Equal(expectedWireHex, Convert.ToHexString(wire).ToLowerInvariant());

            var decoded = MirrorFrameCodec.Decode(wire);
            Assert.Equal(type, decoded.Type);
            Assert.Equal(streamId, decoded.StreamId);
            Assert.Equal(flags, decoded.Flags);
            Assert.Equal(payloadBytes, decoded.Payload.ToArray());
        }

        // 6. E2EE X25519 + HKDF + Ed25519 handshake signature + 4 FILE_CHUNK encrypted frames
        var vec = root.GetProperty("e2eeVector");
        var requestId = vec.GetProperty("requestId").GetString()!;
        var agentId = vec.GetProperty("agentId").GetString()!;
        var agentDeviceId = vec.GetProperty("agentDeviceId").GetString()!;
        var agentEd25519Pub = vec.GetProperty("agentEd25519PublicKey").GetString()!;
        var handshakeSig = vec.GetProperty("handshakeSignature").GetString()!;
        var clientPriv = vec.GetProperty("clientPrivateKeyBase64Url").GetString()!;
        var clientPub = vec.GetProperty("clientPublicKeyBase64Url").GetString()!;
        var agentPriv = vec.GetProperty("agentPrivateKeyBase64Url").GetString()!;
        var agentPub = vec.GetProperty("agentPublicKeyBase64Url").GetString()!;

        var derivedClient = MirrorE2eeSession.DeriveKeys(requestId, clientPriv, clientPub, agentPub, localIsClient: true);
        var derivedAgent = MirrorE2eeSession.DeriveKeys(requestId, agentPriv, clientPub, agentPub, localIsClient: false);
        Assert.Equal(vec.GetProperty("sharedSecretHex").GetString(), Convert.ToHexString(derivedClient.SharedSecret).ToLowerInvariant());
        Assert.Equal(vec.GetProperty("saltHex").GetString(), Convert.ToHexString(derivedClient.Salt).ToLowerInvariant());
        Assert.Equal(vec.GetProperty("c2aKeyHex").GetString(), Convert.ToHexString(derivedClient.C2AKey).ToLowerInvariant());
        Assert.Equal(vec.GetProperty("c2aBaseIvHex").GetString(), Convert.ToHexString(derivedClient.C2ABaseIv).ToLowerInvariant());
        Assert.Equal(vec.GetProperty("a2cKeyHex").GetString(), Convert.ToHexString(derivedClient.A2CKey).ToLowerInvariant());
        Assert.Equal(vec.GetProperty("a2cBaseIvHex").GetString(), Convert.ToHexString(derivedClient.A2CBaseIv).ToLowerInvariant());
        Assert.Equal(derivedClient.SharedSecret, derivedAgent.SharedSecret);

        var clientKeyPair = MirrorE2eeSession.FromPrivateKeyBase64Url(clientPriv);
        var agentKeyPair = MirrorE2eeSession.FromPrivateKeyBase64Url(agentPriv);
        Assert.Equal(clientPub, clientKeyPair.PublicKeyBase64Url);
        Assert.Equal(agentPub, agentKeyPair.PublicKeyBase64Url);

        var agentHandshake = new E2eeHandshakePayload
        {
            Algorithm = MirrorProtocolConstants.E2eeAlgorithmX25519Aes256Gcm,
            EphemeralPublicKey = agentPub,
            AgentDeviceId = agentDeviceId,
            AgentPublicKey = agentEd25519Pub,
            Signature = handshakeSig,
        };

        using var clientSession = MirrorE2eeSession.CreateForClient(
            requestId,
            agentId,
            clientKeyPair,
            agentHandshake,
            pinnedAgentPublicKey: agentEd25519Pub,
            pinnedAgentDeviceId: agentDeviceId);

        using var agentSession = MirrorE2eeSession.CreateForAgent(
            requestId,
            agentKeyPair,
            new E2eeHandshakePayload
            {
                Algorithm = MirrorProtocolConstants.E2eeAlgorithmX25519Aes256Gcm,
                EphemeralPublicKey = clientPub,
            });

        // Reject tampered Ed25519 handshake signature
        Assert.Throws<MirrorProtocolException>(() =>
            MirrorE2eeSession.CreateForClient(
                requestId,
                agentId,
                clientKeyPair,
                agentHandshake with { Signature = FlipFirstSignatureByte(handshakeSig) },
                pinnedAgentPublicKey: agentEd25519Pub,
                pinnedAgentDeviceId: agentDeviceId));

        Span<byte> nonce = stackalloc byte[12];
        Span<byte> aad = stackalloc byte[35];
        foreach (var ef in vec.GetProperty("encryptedFrames").EnumerateArray())
        {
            var direction = ef.GetProperty("direction").GetString()!;
            var type = (MirrorFrameType)ef.GetProperty("type").GetByte();
            var streamId = ef.GetProperty("streamId").GetUInt32();
            var flags = (MirrorFrameFlags)ef.GetProperty("flags").GetUInt16();
            var seq = ef.GetProperty("seq").GetUInt64();
            var plaintext = Convert.FromHexString(ef.GetProperty("plaintextHex").GetString()!);
            var expectedNonceHex = ef.GetProperty("nonceHex").GetString()!;
            var expectedAadHex = ef.GetProperty("aadHex").GetString()!;
            var expectedHeaderHex = ef.GetProperty("headerHex").GetString()!;
            var expectedPayloadHex = ef.GetProperty("encryptedPayloadHex").GetString()!;
            var expectedWireHex = ef.GetProperty("wireHex").GetString()!;

            MirrorE2eeSession.BuildNonce(direction == "c2a" ? derivedClient.C2ABaseIv : derivedClient.A2CBaseIv, type, seq, nonce);
            Assert.Equal(expectedNonceHex, Convert.ToHexString(nonce).ToLowerInvariant());

            MirrorE2eeSession.BuildAad(MirrorProtocolConstants.Version, type, flags, seq, aad);
            Assert.Equal(expectedAadHex, Convert.ToHexString(aad).ToLowerInvariant());

            var fin = (flags & MirrorFrameFlags.Fin) != 0;
            var encrypted = direction == "c2a"
                ? clientSession.EncryptFrame(type, streamId, plaintext, fin)
                : agentSession.EncryptFrame(type, streamId, plaintext, fin);

            var wire = MirrorFrameCodec.Encode(encrypted);
            Assert.Equal(expectedHeaderHex, Convert.ToHexString(wire.AsSpan(0, MirrorProtocolConstants.HeaderSizeBytes)).ToLowerInvariant());
            Assert.Equal(expectedPayloadHex, Convert.ToHexString(encrypted.Payload.Span).ToLowerInvariant());
            Assert.Equal(expectedWireHex, Convert.ToHexString(wire).ToLowerInvariant());

            // Tampered ciphertext must be rejected before advancing receiver seq
            var tamperedBytes = encrypted.Payload.ToArray();
            tamperedBytes[^1] ^= 0x01;
            var tamperedFrame = new MirrorFrame(encrypted.Version, encrypted.Type, encrypted.StreamId, encrypted.Flags, tamperedBytes);
            Assert.Throws<MirrorProtocolException>(() =>
                direction == "c2a"
                    ? agentSession.DecryptFrame(tamperedFrame)
                    : clientSession.DecryptFrame(tamperedFrame));

            var decrypted = direction == "c2a"
                ? agentSession.DecryptFrame(encrypted)
                : clientSession.DecryptFrame(encrypted);
            Assert.Equal(plaintext, decrypted);
        }
    }

    [Fact]
    public void FileTransferExtFixture_ConstantsValidationAndJsonSamples_MatchByteForByte()
    {
        var root = FileTransferExtFixtureDocument.RootElement;

        // 1. Constants
        var constants = root.GetProperty("constants");
        Assert.Equal(MirrorProtocolConstants.FileEntryTypeFile, constants.GetProperty("entryTypeFile").GetString());
        Assert.Equal(MirrorProtocolConstants.FileEntryTypeDirectory, constants.GetProperty("entryTypeDirectory").GetString());
        Assert.Equal(MirrorProtocolConstants.FileCompressionNone, constants.GetProperty("compressionNone").GetString());
        Assert.Equal(MirrorProtocolConstants.FileCompressionGzip, constants.GetProperty("compressionGzip").GetString());
        Assert.Equal(MirrorProtocolConstants.MaxDirectoryExcludePatterns, constants.GetProperty("maxDirectoryExcludePatterns").GetInt32());
        Assert.Equal(MirrorProtocolConstants.MaxDirectoryEntries, constants.GetProperty("maxDirectoryEntries").GetInt32());

        // 2. EntryType & Compression case-sensitive validation
        foreach (var valid in root.GetProperty("validEntryTypes").EnumerateArray())
        {
            Assert.True(MirrorProtocolConstants.IsValidFileEntryType(valid.GetString()), $"Expected valid entryType '{valid.GetString()}'.");
        }

        foreach (var invalid in root.GetProperty("invalidEntryTypes").EnumerateArray())
        {
            Assert.False(MirrorProtocolConstants.IsValidFileEntryType(invalid.GetString()), $"Expected invalid entryType '{invalid.GetString()}'.");
        }

        foreach (var valid in root.GetProperty("validCompressions").EnumerateArray())
        {
            Assert.True(MirrorProtocolConstants.IsValidFileCompression(valid.GetString()), $"Expected valid compression '{valid.GetString()}'.");
        }

        foreach (var invalid in root.GetProperty("invalidCompressions").EnumerateArray())
        {
            Assert.False(MirrorProtocolConstants.IsValidFileCompression(invalid.GetString()), $"Expected invalid compression '{invalid.GetString()}'.");
        }

        // 3. All 4 Phase 2 JSON samples round-trip exact headerHex and typed JSON fields
        var samples = root.GetProperty("jsonSamples").EnumerateArray().ToArray();
        Assert.Equal(4, samples.Length);

        foreach (var sample in samples)
        {
            var name = sample.GetProperty("name").GetString()!;
            var type = (MirrorFrameType)sample.GetProperty("type").GetByte();
            var streamId = sample.GetProperty("streamId").GetUInt32();
            var flags = (MirrorFrameFlags)sample.GetProperty("flags").GetUInt16();
            var expectedHeaderHex = sample.GetProperty("headerHex").GetString()!;
            var payloadElement = sample.GetProperty("payload");
            var payloadBytes = Encoding.UTF8.GetBytes(payloadElement.GetRawText());

            var wire = MirrorFrameCodec.Encode(MirrorFrame.Create(type, streamId, flags, payloadBytes));
            Assert.Equal(expectedHeaderHex, Convert.ToHexString(wire.AsSpan(0, MirrorProtocolConstants.HeaderSizeBytes)).ToLowerInvariant());

            var decoded = MirrorFrameCodec.Decode(wire);
            var reencoded = ReencodeTypedSample(decoded);
            var reencodedWire = MirrorFrameCodec.Encode(reencoded);
            Assert.Equal(expectedHeaderHex, Convert.ToHexString(reencodedWire.AsSpan(0, MirrorProtocolConstants.HeaderSizeBytes)).ToLowerInvariant());

            using var actualDoc = JsonDocument.Parse(reencoded.Payload);
            AssertJsonElementEquivalent(payloadElement, actualDoc.RootElement, name);
        }
    }

    private static string FlipFirstSignatureByte(string sigBase64Url)
    {
        Assert.True(Ed25519DeviceCrypto.TryBase64UrlDecode(sigBase64Url, out var raw));
        raw[0] ^= 0x01;
        return Ed25519DeviceCrypto.Base64UrlEncode(raw);
    }

    [Fact]
    public void JoinTokenFixture_ConstantsValidAndInvalidTokens_MatchByteForByte()
    {
        var root = JoinTokenFixtureDocument.RootElement;
        var constants = root.GetProperty("constants");

        Assert.Equal(MirrorProtocolConstants.Version, root.GetProperty("protocolVersion").GetByte());
        Assert.Equal(MirrorProtocolConstants.JoinTokenPrefix, constants.GetProperty("prefix").GetString());
        Assert.Equal(MirrorProtocolConstants.JoinTokenVersion, constants.GetProperty("version").GetInt32());
        Assert.Equal(MirrorProtocolConstants.MaxJoinTokenLength, constants.GetProperty("maxTokenLength").GetInt32());
        Assert.Equal(MirrorProtocolConstants.UpDefaultJoinCodeTtlSeconds, constants.GetProperty("upDefaultJoinCodeTtlSeconds").GetInt32());
        Assert.Equal(300, MirrorProtocolConstants.JoinCodeDefaultTtlSeconds);
        Assert.Equal("agent_identity_mismatch", MirrorErrorCodes.AgentIdentityMismatch);

        var validTokens = root.GetProperty("validTokens").EnumerateArray().ToArray();
        Assert.Equal(2, validTokens.Length);
        foreach (var item in validTokens)
        {
            var name = item.GetProperty("name").GetString()!;
            var expectedToken = item.GetProperty("token").GetString()!;
            var payloadEl = item.GetProperty("payload");

            var expectedV = payloadEl.GetProperty("v").GetInt32();
            var expectedR = payloadEl.GetProperty("r").GetString()!;
            var expectedA = payloadEl.GetProperty("a").GetString()!;
            var expectedC = payloadEl.GetProperty("c").GetString()!;
            string? expectedF = payloadEl.TryGetProperty("f", out var fEl) && fEl.ValueKind == JsonValueKind.String
                ? fEl.GetString()
                : null;

            Assert.True(JoinTokenCodec.TryParse(expectedToken, out var decoded, out var err), $"{name}: failed to parse: {err}");
            Assert.NotNull(decoded);
            Assert.Equal(expectedV, decoded.Version);
            Assert.Equal(expectedR, decoded.RelayUrl);
            Assert.Equal(expectedA, decoded.AgentId);
            Assert.Equal(expectedC, decoded.JoinCode);
            Assert.Equal(expectedF, decoded.AgentFingerprint);

            var reencoded = JoinTokenCodec.Encode(expectedR, expectedA, expectedC, expectedF);
            Assert.Equal(expectedToken, reencoded);
        }

        var invalidTokens = root.GetProperty("invalidTokens").EnumerateArray().ToArray();
        Assert.Equal(7, invalidTokens.Length);
        foreach (var item in invalidTokens)
        {
            var name = item.GetProperty("name").GetString()!;
            var rawToken = item.GetProperty("token").GetString()!;
            Assert.False(JoinTokenCodec.TryParse(rawToken, out _, out _), $"Expected invalid token '{name}' to be rejected.");
            Assert.Throws<CommandUsageException>(() => JoinTokenCodec.ParseOrThrow(rawToken, "mirror join"));
        }
    }

    private static MirrorFrame ReencodeTypedSample(MirrorFrame decoded) => decoded.Type switch
    {
        MirrorFrameType.AuthHello => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<AuthHelloPayload>()),
        MirrorFrameType.AuthOk => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<AuthOkPayload>()),
        MirrorFrameType.AuthError => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<AuthErrorPayload>()),
        MirrorFrameType.Ping => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<PingPayload>()),
        MirrorFrameType.Pong => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<PongPayload>()),
        MirrorFrameType.AuthChallenge => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<AuthChallengePayload>()),
        MirrorFrameType.AuthResponse => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<AuthResponsePayload>()),
        MirrorFrameType.PairRequest => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<PairRequestPayload>()),
        MirrorFrameType.PairDecision => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<PairDecisionPayload>()),
        MirrorFrameType.GrantRevoked => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<GrantRevokedPayload>()),
        MirrorFrameType.GrantRevokedAck => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<GrantRevokedAckPayload>()),
        MirrorFrameType.DeviceAuthChallenge => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<DeviceAuthChallengePayload>()),
        MirrorFrameType.DeviceAuthChallengeResult => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<DeviceAuthChallengeResultPayload>()),
        MirrorFrameType.DeviceAuthExchange => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<DeviceAuthExchangePayload>()),
        MirrorFrameType.DeviceAuthExchangeResult => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<DeviceAuthExchangeResultPayload>()),
        MirrorFrameType.JobControl => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<JobControlPayload>()),
        MirrorFrameType.JobControlResult => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<JobControlResultPayload>()),
        MirrorFrameType.ExecOpen => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<ExecOpenPayload>()),
        MirrorFrameType.ExecStarted => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<ExecStartedPayload>()),
        MirrorFrameType.ExecSignal => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<ExecSignalPayload>()),
        MirrorFrameType.ExecExit => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<ExecExitPayload>()),
        MirrorFrameType.FileOpen => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<FileOpenPayload>()),
        MirrorFrameType.FileReady => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<FileReadyPayload>()),
        MirrorFrameType.FileDone => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<FileDonePayload>()),
        MirrorFrameType.StreamWindow => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<StreamWindowPayload>()),
        MirrorFrameType.StreamReset => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<StreamResetPayload>()),
        _ => throw new InvalidOperationException($"Unexpected JSON sample frame type: {decoded.Type}"),
    };

    private static void AssertJsonElementEquivalent(JsonElement expected, JsonElement actual, string context)
    {
        Assert.True(expected.ValueKind == actual.ValueKind, $"{context}: ValueKind mismatch {expected.ValueKind} vs {actual.ValueKind}");

        switch (expected.ValueKind)
        {
            case JsonValueKind.Object:
                var expectedProps = expected.EnumerateObject().ToDictionary(static p => p.Name, static p => p.Value, StringComparer.Ordinal);
                var actualProps = actual.EnumerateObject().ToDictionary(static p => p.Name, static p => p.Value, StringComparer.Ordinal);
                Assert.Equal(expectedProps.Count, actualProps.Count);
                foreach (var (key, expectedVal) in expectedProps)
                {
                    Assert.True(actualProps.TryGetValue(key, out var actualVal), $"{context}: Missing property '{key}'.");
                    AssertJsonElementEquivalent(expectedVal, actualVal, $"{context}.{key}");
                }

                break;

            case JsonValueKind.Array:
                var expectedArr = expected.EnumerateArray().ToArray();
                var actualArr = actual.EnumerateArray().ToArray();
                Assert.Equal(expectedArr.Length, actualArr.Length);
                for (var i = 0; i < expectedArr.Length; i++)
                {
                    AssertJsonElementEquivalent(expectedArr[i], actualArr[i], $"{context}[{i}]");
                }

                break;

            case JsonValueKind.String:
                Assert.Equal(expected.GetString(), actual.GetString());
                break;

            case JsonValueKind.Number:
                Assert.Equal(expected.GetInt64(), actual.GetInt64());
                break;

            case JsonValueKind.True:
            case JsonValueKind.False:
                Assert.Equal(expected.GetBoolean(), actual.GetBoolean());
                break;

            case JsonValueKind.Null:
                break;
        }
    }
}
