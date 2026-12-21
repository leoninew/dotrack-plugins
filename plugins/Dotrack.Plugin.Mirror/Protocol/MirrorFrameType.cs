namespace Dotrack.Plugin.Mirror.Protocol;

/// <summary>
/// Frame type identifiers defined by <c>mirror-v1</c>.
/// </summary>
public enum MirrorFrameType : byte
{
    /// <summary>Agent tunnel authentication request (<c>StreamID = 0</c>).</summary>
    AuthHello = 1,

    /// <summary>Relay authentication success response (<c>StreamID = 0</c>).</summary>
    AuthOk = 2,

    /// <summary>Relay authentication failure response (<c>StreamID = 0</c>).</summary>
    AuthError = 3,

    /// <summary>Heartbeat or end-to-end probe request (<c>StreamID = 0</c>).</summary>
    Ping = 4,

    /// <summary>Heartbeat or end-to-end probe response (<c>StreamID = 0</c>).</summary>
    Pong = 5,

    /// <summary>Relay Ed25519 tunnel authentication challenge (<c>StreamID = 0</c>).</summary>
    AuthChallenge = 6,

    /// <summary>Agent Ed25519 tunnel authentication signature response (<c>StreamID = 0</c>).</summary>
    AuthResponse = 7,

    /// <summary>Client-initiated grant self-revocation RPC from relay to agent (<c>StreamID = 0</c>).</summary>
    GrantSelfRevoke = 8,

    /// <summary>Result of client-initiated grant self-revocation from agent to relay (<c>StreamID = 0</c>).</summary>
    GrantSelfRevokeResult = 9,

    /// <summary>Pairing request forwarded from relay to agent (<c>StreamID = 0</c>).</summary>
    PairRequest = 10,

    /// <summary>Pairing approval or rejection sent from agent to relay (<c>StreamID = 0</c>).</summary>
    PairDecision = 11,

    /// <summary>Grant revocation notification sent from agent to relay (<c>StreamID = 0</c>).</summary>
    GrantRevoked = 12,

    /// <summary>Relay acknowledgement of grant revocation (<c>StreamID = 0</c>).</summary>
    GrantRevokedAck = 13,

    /// <summary>Device auth challenge RPC from relay to agent (<c>StreamID = 0</c>).</summary>
    DeviceAuthChallenge = 14,

    /// <summary>Device auth challenge result from agent to relay (<c>StreamID = 0</c>).</summary>
    DeviceAuthChallengeResult = 15,

    /// <summary>Device auth signature exchange RPC from relay to agent (<c>StreamID = 0</c>).</summary>
    DeviceAuthExchange = 16,

    /// <summary>Device auth exchange result from agent to relay (<c>StreamID = 0</c>).</summary>
    DeviceAuthExchangeResult = 17,

    /// <summary>Detached job control RPC from relay to agent (<c>StreamID = 0</c>).</summary>
    JobControl = 18,

    /// <summary>Detached job control result from agent to relay (<c>StreamID = 0</c>).</summary>
    JobControlResult = 19,

    /// <summary>Open remote command execution stream (<c>StreamID >= 1</c>).</summary>
    ExecOpen = 20,

    /// <summary>Remote process started notification (<c>StreamID >= 1</c>).</summary>
    ExecStarted = 21,

    /// <summary>Raw binary standard input chunk (<c>StreamID >= 1</c>).</summary>
    StdinData = 22,

    /// <summary>Raw binary standard output chunk (<c>StreamID >= 1</c>).</summary>
    StdoutData = 23,

    /// <summary>Raw binary standard error chunk (<c>StreamID >= 1</c>).</summary>
    StderrData = 24,

    /// <summary>Signal delivery to a running execution stream (<c>StreamID >= 1</c>).</summary>
    ExecSignal = 25,

    /// <summary>Remote process exit notification (<c>StreamID >= 1</c>).</summary>
    ExecExit = 26,

    /// <summary>Open a file upload or download stream (<c>StreamID >= 1</c>).</summary>
    FileOpen = 30,

    /// <summary>Agent acknowledgement and negotiated parameters for a file stream (<c>StreamID >= 1</c>).</summary>
    FileReady = 31,

    /// <summary>Raw binary (or E2EE-encrypted) file data chunk (<c>StreamID >= 1</c>).</summary>
    FileChunk = 32,

    /// <summary>File transfer completion summary / atomic commit acknowledgement (<c>StreamID >= 1</c>).</summary>
    FileDone = 33,

    /// <summary>Per-stream sliding window credit replenishment (<c>StreamID >= 1</c>).</summary>
    StreamWindow = 40,

    /// <summary>Abort or error termination for a stream or session (<c>StreamID >= 0</c>).</summary>
    StreamReset = 41,
}

/// <summary>
/// Helper methods for validating and classifying <see cref="MirrorFrameType"/> values.
/// </summary>
public static class MirrorFrameTypeExtensions
{
    /// <summary>
    /// Determines whether <paramref name="rawValue"/> is a defined <c>mirror-v1</c> frame type.
    /// </summary>
    public static bool IsDefined(byte rawValue) => rawValue switch
    {
        (byte)MirrorFrameType.AuthHello => true,
        (byte)MirrorFrameType.AuthOk => true,
        (byte)MirrorFrameType.AuthError => true,
        (byte)MirrorFrameType.Ping => true,
        (byte)MirrorFrameType.Pong => true,
        (byte)MirrorFrameType.AuthChallenge => true,
        (byte)MirrorFrameType.AuthResponse => true,
        (byte)MirrorFrameType.GrantSelfRevoke => true,
        (byte)MirrorFrameType.GrantSelfRevokeResult => true,
        (byte)MirrorFrameType.PairRequest => true,
        (byte)MirrorFrameType.PairDecision => true,
        (byte)MirrorFrameType.GrantRevoked => true,
        (byte)MirrorFrameType.GrantRevokedAck => true,
        (byte)MirrorFrameType.DeviceAuthChallenge => true,
        (byte)MirrorFrameType.DeviceAuthChallengeResult => true,
        (byte)MirrorFrameType.DeviceAuthExchange => true,
        (byte)MirrorFrameType.DeviceAuthExchangeResult => true,
        (byte)MirrorFrameType.JobControl => true,
        (byte)MirrorFrameType.JobControlResult => true,
        (byte)MirrorFrameType.ExecOpen => true,
        (byte)MirrorFrameType.ExecStarted => true,
        (byte)MirrorFrameType.StdinData => true,
        (byte)MirrorFrameType.StdoutData => true,
        (byte)MirrorFrameType.StderrData => true,
        (byte)MirrorFrameType.ExecSignal => true,
        (byte)MirrorFrameType.ExecExit => true,
        (byte)MirrorFrameType.FileOpen => true,
        (byte)MirrorFrameType.FileReady => true,
        (byte)MirrorFrameType.FileChunk => true,
        (byte)MirrorFrameType.FileDone => true,
        (byte)MirrorFrameType.StreamWindow => true,
        (byte)MirrorFrameType.StreamReset => true,
        _ => false,
    };

    /// <summary>
    /// Determines whether <paramref name="type"/> is a valid defined <c>mirror-v1</c> frame type.
    /// </summary>
    public static bool IsValid(this MirrorFrameType type) => IsDefined((byte)type);

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="type"/> belongs to the high-priority control queue
    /// that preempts FIFO data frames.
    /// </summary>
    public static bool IsControlPriority(this MirrorFrameType type) => type switch
    {
        MirrorFrameType.AuthHello => true,
        MirrorFrameType.AuthOk => true,
        MirrorFrameType.AuthError => true,
        MirrorFrameType.Ping => true,
        MirrorFrameType.Pong => true,
        MirrorFrameType.AuthChallenge => true,
        MirrorFrameType.AuthResponse => true,
        MirrorFrameType.GrantSelfRevoke => true,
        MirrorFrameType.GrantSelfRevokeResult => true,
        MirrorFrameType.PairRequest => true,
        MirrorFrameType.PairDecision => true,
        MirrorFrameType.GrantRevoked => true,
        MirrorFrameType.GrantRevokedAck => true,
        MirrorFrameType.DeviceAuthChallenge => true,
        MirrorFrameType.DeviceAuthChallengeResult => true,
        MirrorFrameType.DeviceAuthExchange => true,
        MirrorFrameType.DeviceAuthExchangeResult => true,
        MirrorFrameType.JobControl => true,
        MirrorFrameType.JobControlResult => true,
        MirrorFrameType.ExecSignal => true,
        MirrorFrameType.StreamWindow => true,
        MirrorFrameType.StreamReset => true,
        _ => false,
    };
}
