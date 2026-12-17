namespace DotRack.Plugin.Mirror.Protocol;

/// <summary>
/// Big-endian 16-bit frame header flags defined by <c>mirror-v1</c>.
/// </summary>
[Flags]
public enum MirrorFrameFlags : ushort
{
    /// <summary>No flags set.</summary>
    None = 0x0000,

    /// <summary>Final frame for the channel, stream, or control message.</summary>
    Fin = 0x0001,

    /// <summary>Payload contains opaque raw binary bytes.</summary>
    Binary = 0x0002,
}
