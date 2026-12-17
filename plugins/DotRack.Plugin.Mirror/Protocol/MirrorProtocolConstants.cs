namespace DotRack.Plugin.Mirror.Protocol;

/// <summary>
/// Authoritative wire protocol constants, limits, and exit codes defined by <c>protocol/mirror-v1/SPEC.md</c>.
/// </summary>
public static class MirrorProtocolConstants
{
    /// <summary>Protocol major version.</summary>
    public const byte Version = 1;

    /// <summary>Fixed big-endian binary header size in bytes.</summary>
    public const int HeaderSizeBytes = 8;

    /// <summary>Maximum data payload bytes per frame (64 KiB).</summary>
    public const int MaxChunkBytes = 65536;

    /// <summary>Initial per-stream sliding window size per direction in bytes (512 KiB).</summary>
    public const int StreamWindowBytes = 524288;

    /// <summary>Threshold in bytes after which a receiver replenishes the stream window (256 KiB).</summary>
    public const int WindowReplenishThresholdBytes = 262144;

    /// <summary>Default maximum concurrent execution streams per agent tunnel.</summary>
    public const int MaxConcurrentStreams = 64;

    /// <summary>Maximum allowed WebSocket message size in bytes (1 MiB).</summary>
    public const int MaxWsMessageSize = 1048576;

    /// <summary>Default tunnel heartbeat interval in seconds.</summary>
    public const int HeartbeatIntervalSeconds = 20;

    /// <summary>Default heartbeat response and single write timeout in seconds.</summary>
    public const int HeartbeatTimeoutSeconds = 10;

    /// <summary>Regular expression pattern for valid <c>agentId</c> values.</summary>
    public const string AgentIdPattern = "^[A-Za-z0-9][A-Za-z0-9._-]{1,63}$";

    /// <summary>Regular expression pattern for valid <c>clientDeviceId</c> values (4-64 chars).</summary>
    public const string ClientDeviceIdPattern = "^[A-Za-z0-9][A-Za-z0-9._-]{3,63}$";

    /// <summary>HTTP header name carrying the pairing claim secret on <c>GET /v1/pairings/{requestId}</c>.</summary>
    public const string ClaimSecretHeader = "X-Mirror-Claim-Secret";

    /// <summary>Canonical key algorithm identifier for RFC 8032 Ed25519 device keys.</summary>
    public const string DeviceKeyAlgorithmEd25519 = "ed25519";

    /// <summary>Default pairing ticket TTL in seconds.</summary>
    public const int PairingDefaultTtlSeconds = 120;

    /// <summary>Maximum pairing ticket TTL in seconds.</summary>
    public const int PairingMaxTtlSeconds = 180;

    /// <summary>Pairing claim memory retention TTL in seconds.</summary>
    public const int PairingClaimMemoryTtlSeconds = 60;

    /// <summary>One-time device authentication challenge TTL in seconds.</summary>
    public const int DeviceChallengeTtlSeconds = 30;

    /// <summary>Default short-lived bound device token TTL in seconds.</summary>
    public const int DeviceTokenTtlSeconds = 600;

    /// <summary>Maximum permitted clock skew in seconds for pairing proof timestamps.</summary>
    public const int PairProofMaxSkewSeconds = 300;

    /// <summary>Default per-IP pairing/auth rate limit per minute.</summary>
    public const int PairingRateLimitPerMinute = 10;

    /// <summary>Default maximum pending pairing requests per agent.</summary>
    public const int PairingMaxPendingPerAgent = 5;

    /// <summary>Default maximum global in-flight pairing requests.</summary>
    public const int PairingMaxGlobalCount = 256;

    /// <summary>Default GitHub repository hosting <c>mirror-relay</c> releases.</summary>
    public const string DefaultRelayRepo = "leoninew/dotrack-mirror";

    /// <summary>Default <c>mirror-relay</c> release version.</summary>
    public const string DefaultRelayVersion = "0.1.0";

    /// <summary>Fixed <c>ISecretStore</c> scope reserved for <c>DotRack.Plugin.Mirror</c>.</summary>
    public const string SecretStoreScope = "dotrack.mirror";

    /// <summary>Process exit code for successful execution.</summary>
    public const int ExitCodeSuccess = 0;

    /// <summary>Process exit code for runtime errors.</summary>
    public const int ExitCodeRuntimeError = 1;

    /// <summary>Process exit code for CLI usage or validation errors.</summary>
    public const int ExitCodeUsageError = 2;

    /// <summary>Process exit code when a remote command executable cannot be found.</summary>
    public const int ExitCodeCommandNotFound = 127;

    /// <summary>Process exit code when local execution is cancelled before receiving remote exit.</summary>
    public const int ExitCodeCancelled = 130;

    /// <summary>Process exit code for relay/transport/auth/offline failures.</summary>
    public const int ExitCodeTransportError = 255;

    /// <summary>Interrupt signal name for <c>EXEC_SIGNAL</c>.</summary>
    public const string SignalInt = "SIGINT";

    /// <summary>Terminate signal name for <c>EXEC_SIGNAL</c>.</summary>
    public const string SignalTerm = "SIGTERM";

    /// <summary>Force-kill signal name for <c>EXEC_SIGNAL</c>.</summary>
    public const string SignalKill = "SIGKILL";
}
