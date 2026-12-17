using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using DotRack.Abstractions.Commands;
using DotRack.Plugin.Mirror.Protocol;
using DotRack.Plugin.Mirror.Tests.TestHelpers;
using Xunit;

namespace DotRack.Plugin.Mirror.Tests;

public sealed class ProtocolFixtureContractTests
{
    private static readonly JsonDocument FixtureDocument = LoadFixtureDocument();

    private static JsonDocument LoadFixtureDocument()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            var candidate = Path.Combine(directory.FullName, "protocol", "mirror-v1", "fixtures", "frames.json");
            if (File.Exists(candidate))
            {
                return JsonDocument.Parse(File.ReadAllText(candidate, Encoding.UTF8));
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException("Could not locate protocol/mirror-v1/fixtures/frames.json from test output directory.");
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

    private static MirrorFrame ReencodeTypedSample(MirrorFrame decoded) => decoded.Type switch
    {
        MirrorFrameType.AuthHello => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<AuthHelloPayload>()),
        MirrorFrameType.AuthOk => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<AuthOkPayload>()),
        MirrorFrameType.AuthError => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<AuthErrorPayload>()),
        MirrorFrameType.Ping => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<PingPayload>()),
        MirrorFrameType.Pong => MirrorFrame.CreateJson(decoded.Type, decoded.StreamId, decoded.Flags, decoded.DecodeJsonPayload<PongPayload>()),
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
