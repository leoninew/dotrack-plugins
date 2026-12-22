namespace Dotrack.Plugin.Mirror.Protocol;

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

    /// <summary>HTTP header carrying the signing agent ID for Ed25519-authenticated relay API calls.</summary>
    public const string RelayApiAgentIdHeader = "X-Mirror-Agent-Id";

    /// <summary>HTTP header carrying the signing device ID for Ed25519-authenticated relay API calls.</summary>
    public const string RelayApiDeviceIdHeader = "X-Mirror-Device-Id";

    /// <summary>HTTP header carrying the RFC3339 UTC timestamp for Ed25519-authenticated relay API calls.</summary>
    public const string RelayApiTimestampHeader = "X-Mirror-Timestamp";

    /// <summary>HTTP header carrying the base64url Ed25519 signature for relay API calls.</summary>
    public const string RelayApiSignatureHeader = "X-Mirror-Signature";

    /// <summary>Domain-separation prefix for Stage 4 Ed25519 tunnel challenge-response authentication.</summary>
    public const string TunnelAuthPrefix = "dotrack-mirror-v1:tunnel-auth";

    /// <summary>Domain-separation prefix for Stage 4 Ed25519 signed relay HTTP API requests.</summary>
    public const string RelayApiPrefix = "dotrack-mirror-v1:relay-api";

    /// <summary>Domain-separation prefix for Stage 4 Ed25519 anti-MITM E2EE handshake signing.</summary>
    public const string E2eeHandshakePrefix = "dotrack-mirror-v1:e2ee-handshake";

    /// <summary>Domain-separation prefix for symmetric client-initiated self-revoke signing (<c>SPEC.md</c> Section 14.1).</summary>
    public const string SelfRevokeDomainPrefix = "dotrack-mirror-v1:self-revoke";

    /// <summary>Maximum permitted clock skew in seconds for self-revoke timestamps.</summary>
    public const int SelfRevokeMaxSkewSeconds = 300;

    /// <summary>Current relay agent store schema version (Ed25519 public-key only).</summary>
    public const int AgentStoreSchemaVersion = 2;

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

    /// <summary>Domain prefix for HMAC-SHA256 one-time join-code proofs (<c>SPEC.md</c> Section 11).</summary>
    public const string JoinCodeDomainPrefix = "dotrack-mirror-v1:join-proof";

    /// <summary>30-character Crockford Base32 subset alphabet excluding ambiguous characters (0/O/1/I/L).</summary>
    public const string JoinCodeAlphabet = "ABCDEFGHJKMNPQRSTVWXYZ23456789";

    /// <summary>Normalized character length of a one-time join code (formatted as <c>XXXX-XXXX</c>).</summary>
    public const int JoinCodeLength = 8;

    /// <summary>Default lifetime in seconds for a one-time join code (5 minutes).</summary>
    public const int JoinCodeDefaultTtlSeconds = 300;

    /// <summary>Minimum allowed lifetime in seconds for a one-time join code.</summary>
    public const int JoinCodeMinTtlSeconds = 30;

    /// <summary>Maximum allowed lifetime in seconds for a one-time join code (1 hour).</summary>
    public const int JoinCodeMaxTtlSeconds = 3600;

    /// <summary>Default maximum number of uses for a one-time join code.</summary>
    public const int JoinCodeDefaultMaxUses = 1;

    /// <summary>Upper bound on <c>--uses</c> when issuing a join code.</summary>
    public const int JoinCodeMaxUsesLimit = 20;

    /// <summary>Number of consecutive failed proof verifications before an active join code is locked and destroyed.</summary>
    public const int JoinCodeMaxFailedAttempts = 5;

    /// <summary>Maximum permitted character length of <c>joinProof</c> on the wire.</summary>
    public const int MaxJoinProofLength = 128;

    /// <summary>Prefix for self-contained one-time join tokens (<c>SPEC.md</c> Section 13).</summary>
    public const string JoinTokenPrefix = "dmj1_";

    /// <summary>Schema version embedded in self-contained join token payloads (<c>v</c>).</summary>
    public const int JoinTokenVersion = 1;

    /// <summary>Maximum permitted total character length of an encoded <c>dmj1_...</c> join token.</summary>
    public const int MaxJoinTokenLength = 1024;

    /// <summary>Default join-code TTL in seconds when issued by <c>dotrack mirror up</c> (15 minutes).</summary>
    public const int UpDefaultJoinCodeTtlSeconds = 900;

    /// <summary>Default file transfer chunk size in bytes (64 KiB).</summary>
    public const int DefaultFileChunkBytes = 65_536;

    /// <summary>Minimum permitted file transfer chunk size in bytes (64 KiB).</summary>
    public const int MinFileChunkBytes = 65_536;

    /// <summary>Maximum permitted file transfer chunk size in bytes (512 KiB).</summary>
    public const int MaxFileChunkBytes = 524_288;

    /// <summary>Default per-stream sliding window size for file transfers in bytes (512 KiB).</summary>
    public const int DefaultFileWindowBytes = 524_288;

    /// <summary>Minimum permitted per-stream sliding window size for file transfers in bytes (512 KiB).</summary>
    public const int MinFileWindowBytes = 524_288;

    /// <summary>Maximum permitted per-stream sliding window size for file transfers in bytes (4 MiB).</summary>
    public const int MaxFileWindowBytes = 4_194_304;

    /// <summary>Default idle timeout in seconds without file transfer progress (60s).</summary>
    public const int DefaultFileIdleTimeoutSeconds = 60;

    /// <summary>Default maximum concurrent file transfer streams on <c>mirror-relay</c>.</summary>
    public const int DefaultMaxTransferStreams = 8;

    /// <summary>Canonical file transfer direction string for client-to-agent upload (<c>push</c>).</summary>
    public const string FileDirectionUpload = "upload";

    /// <summary>Canonical file transfer direction string for agent-to-client download (<c>pull</c>).</summary>
    public const string FileDirectionDownload = "download";

    /// <summary>Canonical single-file entry type identifier (<c>SPEC.md</c> §12.4).</summary>
    public const string FileEntryTypeFile = "file";

    /// <summary>Canonical recursive directory archive entry type identifier (<c>SPEC.md</c> §12.4).</summary>
    public const string FileEntryTypeDirectory = "directory";

    /// <summary>Canonical uncompressed transfer stream identifier (<c>SPEC.md</c> §12.4).</summary>
    public const string FileCompressionNone = "none";

    /// <summary>Canonical Gzip streaming compression identifier (<c>SPEC.md</c> §12.4).</summary>
    public const string FileCompressionGzip = "gzip";

    /// <summary>Maximum number of <c>--exclude</c> glob patterns permitted in a single directory transfer request.</summary>
    public const int MaxDirectoryExcludePatterns = 64;

    /// <summary>Maximum number of entries (files + directories) permitted in a single directory archive stream.</summary>
    public const int MaxDirectoryEntries = 100_000;

    /// <summary>Returns <see langword="true"/> when <paramref name="value"/> is a valid case-sensitive <c>entryType</c> (<c>"file"</c> or <c>"directory"</c>).</summary>
    public static bool IsValidFileEntryType(string? value) =>
        string.Equals(value, FileEntryTypeFile, StringComparison.Ordinal) ||
        string.Equals(value, FileEntryTypeDirectory, StringComparison.Ordinal);

    /// <summary>Returns <see langword="true"/> when <paramref name="value"/> is a valid case-sensitive <c>compression</c> mode (<c>"none"</c> or <c>"gzip"</c>).</summary>
    public static bool IsValidFileCompression(string? value) =>
        string.Equals(value, FileCompressionNone, StringComparison.Ordinal) ||
        string.Equals(value, FileCompressionGzip, StringComparison.Ordinal);

    /// <summary>Canonical Stage 3 E2EE algorithm identifier.</summary>
    public const string E2eeAlgorithmX25519Aes256Gcm = "x25519-aes256gcm";

    /// <summary>Per-frame E2EE wire overhead in bytes (8-byte sequence number + 16-byte GCM tag).</summary>
    public const int E2eeFrameOverheadBytes = 24;

    /// <summary>Maximum plaintext chunk length in bytes when E2EE is enabled (<c>65536 - 24</c>).</summary>
    public const int E2eeMaxPlaintextChunkBytes = MaxChunkBytes - E2eeFrameOverheadBytes;

    /// <summary>Fixed ASCII prefix for the 35-byte E2EE frame AAD.</summary>
    public const string E2eeAadPrefix = "dotrack-mirror-v1:frame";

    /// <summary>Domain prefix used to compute the 32-byte HKDF salt for an E2EE session.</summary>
    public const string E2eeSaltPrefix = "dotrack-mirror-v1:e2ee-salt";

    /// <summary>HKDF info string for client-to-agent (<c>STDIN_DATA</c>) key and base IV derivation.</summary>
    public const string E2eeInfoC2A = "dotrack-mirror-v1:e2ee:c2a";

    /// <summary>HKDF info string for agent-to-client (<c>STDOUT_DATA</c>/<c>STDERR_DATA</c>) key and base IV derivation.</summary>
    public const string E2eeInfoA2C = "dotrack-mirror-v1:e2ee:a2c";

    /// <summary>Default public relay base URL used when no explicit relay is configured.</summary>
    public const string DefaultRelayUrl = "https://relay.example.com";

    /// <summary>Default GitHub repository hosting <c>mirror-relay</c> releases.</summary>
    public const string DefaultRelayRepo = "leoninew/dotrack-plugins";

    /// <summary>Default GitHub Releases tag prefix for <c>dotrack-plugin-mirror-relay</c> artifacts.</summary>
    public const string DefaultRelayTagPrefix = "dotrack-plugin-mirror-relay-v";

    /// <summary>Default <c>mirror-relay</c> release version.</summary>
    public const string DefaultRelayVersion = "0.1.0";

    /// <summary>Fixed <c>ISecretStore</c> scope reserved for <c>Dotrack.Plugin.Mirror</c>.</summary>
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
