namespace Dotrack.Plugin.Mirror.Protocol;

/// <summary>
/// Represents a single <c>mirror-v1</c> wire frame carrying an 8-byte big-endian header and opaque payload.
/// </summary>
public readonly record struct MirrorFrame(
    byte Version,
    MirrorFrameType Type,
    uint StreamId,
    MirrorFrameFlags Flags,
    ReadOnlyMemory<byte> Payload)
{
    /// <summary>
    /// Gets a value indicating whether <see cref="MirrorFrameFlags.Fin"/> is set on this frame.
    /// </summary>
    public bool IsFin => (Flags & MirrorFrameFlags.Fin) != 0;

    /// <summary>
    /// Gets a value indicating whether <see cref="MirrorFrameFlags.Binary"/> is set on this frame.
    /// </summary>
    public bool IsBinary => (Flags & MirrorFrameFlags.Binary) != 0;

    /// <summary>
    /// Gets a value indicating whether <see cref="MirrorFrameFlags.Encrypted"/> is set on this frame.
    /// </summary>
    public bool IsEncrypted => (Flags & MirrorFrameFlags.Encrypted) != 0;

    /// <summary>
    /// Creates a version 1 <see cref="MirrorFrame"/> with raw payload bytes.
    /// </summary>
    public static MirrorFrame Create(
        MirrorFrameType type,
        uint streamId,
        MirrorFrameFlags flags,
        ReadOnlyMemory<byte> payload = default)
    {
        return new MirrorFrame(MirrorProtocolConstants.Version, type, streamId, flags, payload);
    }

    /// <summary>
    /// Creates a version 1 <see cref="MirrorFrame"/> with a UTF-8 JSON-encoded payload.
    /// </summary>
    public static MirrorFrame CreateJson<T>(
        MirrorFrameType type,
        uint streamId,
        MirrorFrameFlags flags,
        T payload)
    {
        var bytes = MirrorFrameCodec.SerializeJsonPayload(payload);
        return new MirrorFrame(MirrorProtocolConstants.Version, type, streamId, flags, bytes);
    }

    /// <summary>
    /// Creates a version 1 binary data <see cref="MirrorFrame"/> (<see cref="MirrorFrameFlags.Binary"/> set).
    /// </summary>
    public static MirrorFrame CreateBinary(
        MirrorFrameType type,
        uint streamId,
        ReadOnlyMemory<byte> payload,
        bool fin = false)
    {
        var flags = fin
            ? MirrorFrameFlags.Binary | MirrorFrameFlags.Fin
            : MirrorFrameFlags.Binary;
        return new MirrorFrame(MirrorProtocolConstants.Version, type, streamId, flags, payload);
    }

    /// <summary>
    /// Deserializes the UTF-8 JSON payload of this frame into <typeparamref name="T"/>.
    /// </summary>
    public T DecodeJsonPayload<T>()
    {
        return MirrorFrameCodec.DeserializeJsonPayload<T>(Payload.Span);
    }
}
