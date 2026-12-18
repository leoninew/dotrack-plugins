using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dotrack.Plugin.Mirror.Protocol;

/// <summary>
/// Big-endian binary encoder and decoder for <c>mirror-v1</c> wire frames and camelCase JSON payloads.
/// </summary>
public static class MirrorFrameCodec
{
    /// <summary>
    /// Shared JSON serialization options enforcing <c>camelCase</c>, forward-compatible unknown field ignoring,
    /// and omitting null optional properties.
    /// </summary>
    public static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// Serializes a payload DTO into UTF-8 JSON bytes using <see cref="JsonOptions"/>.
    /// </summary>
    public static byte[] SerializeJsonPayload<T>(T payload)
    {
        return JsonSerializer.SerializeToUtf8Bytes(payload, JsonOptions);
    }

    /// <summary>
    /// Deserializes UTF-8 JSON bytes into <typeparamref name="T"/> using <see cref="JsonOptions"/>.
    /// </summary>
    public static T DeserializeJsonPayload<T>(ReadOnlySpan<byte> utf8Json)
    {
        try
        {
            var result = JsonSerializer.Deserialize<T>(utf8Json, JsonOptions);
            if (result is null)
            {
                throw new MirrorProtocolException(
                    MirrorErrorCodes.InvalidRequest,
                    $"Failed to deserialize JSON payload as {typeof(T).Name}: payload evaluated to null.");
            }

            return result;
        }
        catch (JsonException ex)
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.InvalidRequest,
                $"Invalid JSON payload for {typeof(T).Name}: {ex.Message}",
                ex);
        }
    }

    /// <summary>
    /// Encodes <paramref name="frame"/> into a newly allocated wire byte array.
    /// </summary>
    public static byte[] Encode(MirrorFrame frame)
    {
        ValidateForEncode(frame);

        var totalLength = MirrorProtocolConstants.HeaderSizeBytes + frame.Payload.Length;
        var buffer = new byte[totalLength];
        WriteFrame(frame, buffer);
        return buffer;
    }

    /// <summary>
    /// Encodes <paramref name="frame"/> directly into <paramref name="destination"/> and returns the bytes written.
    /// </summary>
    public static int Encode(MirrorFrame frame, Span<byte> destination)
    {
        ValidateForEncode(frame);

        var totalLength = MirrorProtocolConstants.HeaderSizeBytes + frame.Payload.Length;
        if (destination.Length < totalLength)
        {
            throw new ArgumentException(
                $"Destination buffer is too small ({destination.Length} bytes); {totalLength} bytes required.",
                nameof(destination));
        }

        WriteFrame(frame, destination);
        return totalLength;
    }

    /// <summary>
    /// Decodes a wire message buffer into a <see cref="MirrorFrame"/>, throwing <see cref="MirrorProtocolException"/>
    /// with the canonical error code on protocol violations.
    /// </summary>
    public static MirrorFrame Decode(ReadOnlyMemory<byte> wire)
    {
        if (!TryDecode(wire, out var frame, out var errorCode, out var errorMessage))
        {
            throw new MirrorProtocolException(errorCode!, errorMessage!);
        }

        return frame;
    }

    /// <summary>
    /// Decodes a wire message span into a <see cref="MirrorFrame"/> with an owned payload copy.
    /// </summary>
    public static MirrorFrame Decode(ReadOnlySpan<byte> wire)
    {
        if (!TryDecodeHeader(wire, out var version, out var type, out var streamId, out var flags, out var errorCode, out var errorMessage))
        {
            throw new MirrorProtocolException(errorCode!, errorMessage!);
        }

        var payloadSpan = wire.Slice(MirrorProtocolConstants.HeaderSizeBytes);
        var payloadCopy = payloadSpan.Length == 0 ? ReadOnlyMemory<byte>.Empty : payloadSpan.ToArray();
        return new MirrorFrame(version, type, streamId, flags, payloadCopy);
    }

    /// <summary>
    /// Attempts to decode a wire message buffer into a <see cref="MirrorFrame"/> without throwing.
    /// </summary>
    public static bool TryDecode(
        ReadOnlyMemory<byte> wire,
        out MirrorFrame frame,
        out string? errorCode,
        out string? errorMessage)
    {
        if (!TryDecodeHeader(wire.Span, out var version, out var type, out var streamId, out var flags, out errorCode, out errorMessage))
        {
            frame = default;
            return false;
        }

        var payload = wire.Length == MirrorProtocolConstants.HeaderSizeBytes
            ? ReadOnlyMemory<byte>.Empty
            : wire.Slice(MirrorProtocolConstants.HeaderSizeBytes);

        frame = new MirrorFrame(version, type, streamId, flags, payload);
        return true;
    }

    private static bool TryDecodeHeader(
        ReadOnlySpan<byte> wire,
        out byte version,
        out MirrorFrameType type,
        out uint streamId,
        out MirrorFrameFlags flags,
        out string? errorCode,
        out string? errorMessage)
    {
        version = 0;
        type = default;
        streamId = 0;
        flags = MirrorFrameFlags.None;

        if (wire.Length < MirrorProtocolConstants.HeaderSizeBytes)
        {
            errorCode = MirrorErrorCodes.FrameTooShort;
            errorMessage = $"Wire frame length {wire.Length} is shorter than the required {MirrorProtocolConstants.HeaderSizeBytes}-byte header.";
            return false;
        }

        if (wire.Length > MirrorProtocolConstants.MaxWsMessageSize)
        {
            errorCode = MirrorErrorCodes.FrameTooLarge;
            errorMessage = $"Wire frame length {wire.Length} exceeds maximum allowed size {MirrorProtocolConstants.MaxWsMessageSize}.";
            return false;
        }

        version = wire[0];
        if (version != MirrorProtocolConstants.Version)
        {
            errorCode = MirrorErrorCodes.UnsupportedVersion;
            errorMessage = $"Unsupported mirror protocol version {version}; expected {MirrorProtocolConstants.Version}.";
            return false;
        }

        var rawType = wire[1];
        if (!MirrorFrameTypeExtensions.IsDefined(rawType))
        {
            errorCode = MirrorErrorCodes.UnknownFrameType;
            errorMessage = $"Unknown mirror frame type {rawType}.";
            return false;
        }

        type = (MirrorFrameType)rawType;
        streamId = BinaryPrimitives.ReadUInt32BigEndian(wire.Slice(2, 4));
        flags = (MirrorFrameFlags)BinaryPrimitives.ReadUInt16BigEndian(wire.Slice(6, 2));

        errorCode = null;
        errorMessage = null;
        return true;
    }

    private static void ValidateForEncode(MirrorFrame frame)
    {
        if (frame.Version != MirrorProtocolConstants.Version)
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.UnsupportedVersion,
                $"Cannot encode unsupported protocol version {frame.Version}; expected {MirrorProtocolConstants.Version}.");
        }

        if (!frame.Type.IsValid())
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.UnknownFrameType,
                $"Cannot encode unknown mirror frame type {(byte)frame.Type}.");
        }

        var totalLength = MirrorProtocolConstants.HeaderSizeBytes + frame.Payload.Length;
        if (totalLength > MirrorProtocolConstants.MaxWsMessageSize)
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.FrameTooLarge,
                $"Encoded frame length {totalLength} exceeds maximum allowed size {MirrorProtocolConstants.MaxWsMessageSize}.");
        }
    }

    private static void WriteFrame(MirrorFrame frame, Span<byte> destination)
    {
        destination[0] = frame.Version;
        destination[1] = (byte)frame.Type;
        BinaryPrimitives.WriteUInt32BigEndian(destination.Slice(2, 4), frame.StreamId);
        BinaryPrimitives.WriteUInt16BigEndian(destination.Slice(6, 2), (ushort)frame.Flags);

        if (!frame.Payload.IsEmpty)
        {
            frame.Payload.Span.CopyTo(destination.Slice(MirrorProtocolConstants.HeaderSizeBytes));
        }
    }
}
