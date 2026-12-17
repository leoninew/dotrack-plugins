using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using DotRack.Abstractions.Commands;
using DotRack.Plugin.Mirror.Protocol;
using DotRack.Plugin.Mirror.Security;
using DotRack.Plugin.Mirror.Tests.TestHelpers;
using Xunit;

namespace DotRack.Plugin.Mirror.Tests;

public sealed class ProtocolFixtureContractTests
{
    private static readonly JsonDocument FixtureDocument = LoadFixtureDocument("frames.json");
    private static readonly JsonDocument DeviceAuthFixtureDocument = LoadFixtureDocument("device_auth.json");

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
        Assert.Equal(MirrorProtocolConstants.DefaultRelayRepo, root.GetProperty("defaultRelayRepo").GetString());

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
        Assert.Equal((byte)MirrorFrameType.PairRequest, frameTypes.GetProperty("pairRequest").GetByte());
        Assert.Equal((byte)MirrorFrameType.PairDecision, frameTypes.GetProperty("pairDecision").GetByte());
        Assert.Equal((byte)MirrorFrameType.GrantRevoked, frameTypes.GetProperty("grantRevoked").GetByte());
        Assert.Equal((byte)MirrorFrameType.GrantRevokedAck, frameTypes.GetProperty("grantRevokedAck").GetByte());
        Assert.Equal((byte)MirrorFrameType.DeviceAuthChallenge, frameTypes.GetProperty("deviceAuthChallenge").GetByte());
        Assert.Equal((byte)MirrorFrameType.DeviceAuthChallengeResult, frameTypes.GetProperty("deviceAuthChallengeResult").GetByte());
        Assert.Equal((byte)MirrorFrameType.DeviceAuthExchange, frameTypes.GetProperty("deviceAuthExchange").GetByte());
        Assert.Equal((byte)MirrorFrameType.DeviceAuthExchangeResult, frameTypes.GetProperty("deviceAuthExchangeResult").GetByte());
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
            .ToArray();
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
        Assert.True(MirrorFrameType.PairRequest.IsControlPriority());
        Assert.True(MirrorFrameType.PairDecision.IsControlPriority());
        Assert.True(MirrorFrameType.GrantRevoked.IsControlPriority());
        Assert.True(MirrorFrameType.GrantRevokedAck.IsControlPriority());
        Assert.True(MirrorFrameType.DeviceAuthChallenge.IsControlPriority());
        Assert.True(MirrorFrameType.DeviceAuthChallengeResult.IsControlPriority());
        Assert.True(MirrorFrameType.DeviceAuthExchange.IsControlPriority());
        Assert.True(MirrorFrameType.DeviceAuthExchangeResult.IsControlPriority());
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

    private static string FlipFirstSignatureByte(string sigBase64Url)
    {
        Assert.True(Ed25519DeviceCrypto.TryBase64UrlDecode(sigBase64Url, out var raw));
        raw[0] ^= 0x01;
        return Ed25519DeviceCrypto.Base64UrlEncode(raw);
    }

    private static MirrorFrame ReencodeTypedSample(MirrorFrame decoded) => decoded.Type switch
    {
        MirrorFrameType.AuthHello => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<AuthHelloPayload>()),
        MirrorFrameType.AuthOk => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<AuthOkPayload>()),
        MirrorFrameType.AuthError => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<AuthErrorPayload>()),
        MirrorFrameType.Ping => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<PingPayload>()),
        MirrorFrameType.Pong => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<PongPayload>()),
        MirrorFrameType.PairRequest => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<PairRequestPayload>()),
        MirrorFrameType.PairDecision => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<PairDecisionPayload>()),
        MirrorFrameType.GrantRevoked => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<GrantRevokedPayload>()),
        MirrorFrameType.GrantRevokedAck => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<GrantRevokedAckPayload>()),
        MirrorFrameType.DeviceAuthChallenge => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<DeviceAuthChallengePayload>()),
        MirrorFrameType.DeviceAuthChallengeResult => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<DeviceAuthChallengeResultPayload>()),
        MirrorFrameType.DeviceAuthExchange => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<DeviceAuthExchangePayload>()),
        MirrorFrameType.DeviceAuthExchangeResult => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<DeviceAuthExchangeResultPayload>()),
        MirrorFrameType.ExecOpen => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<ExecOpenPayload>()),
        MirrorFrameType.ExecStarted => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<ExecStartedPayload>()),
        MirrorFrameType.ExecSignal => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<ExecSignalPayload>()),
        MirrorFrameType.ExecExit => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<ExecExitPayload>()),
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
