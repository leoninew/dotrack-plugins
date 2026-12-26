namespace Dotrack.Plugin.Mirror.Protocol;

/// <summary>
/// Canonical protocol and codec error codes defined by <c>mirror-v1</c>.
/// </summary>
public static class MirrorErrorCodes
{
    /// <summary>Agent authentication with the relay failed.</summary>
    public const string AuthFailed = "auth_failed";

    /// <summary>Caller token verification failed on the target agent.</summary>
    public const string CallerAuthFailed = "caller_auth_failed";

    /// <summary>Target agent is not currently connected to the relay.</summary>
    public const string AgentOffline = "agent_offline";

    /// <summary>Agent identifier failed syntax validation.</summary>
    public const string InvalidAgentId = "invalid_agent_id";

    /// <summary>Request payload or protocol sequence is invalid.</summary>
    public const string InvalidRequest = "invalid_request";

    /// <summary>Target agent or tunnel reached its concurrent stream limit.</summary>
    public const string MaxStreamsReached = "max_streams_reached";

    /// <summary>Agent failed to start the requested remote process.</summary>
    public const string ExecStartFailed = "exec_start_failed";

    /// <summary>Stream flow-control window or inbox limit was exceeded.</summary>
    public const string StreamOverflow = "stream_overflow";

    /// <summary>Relay or agent tunnel disconnected unexpectedly.</summary>
    public const string TunnelDisconnected = "tunnel_disconnected";

    /// <summary>HTTP API bearer authentication failed.</summary>
    public const string Unauthorized = "unauthorized";

    /// <summary>Unexpected internal error.</summary>
    public const string InternalError = "internal_error";

    /// <summary>Client device is not present in the target agent's trusted device store.</summary>
    public const string DeviceNotTrusted = "device_not_trusted";

    /// <summary>Client device or grant has been revoked.</summary>
    public const string DeviceRevoked = "device_revoked";

    /// <summary>Device authentication token or credentials are invalid.</summary>
    public const string InvalidDeviceAuth = "invalid_device_auth";

    /// <summary>Ed25519 signature verification failed.</summary>
    public const string InvalidDeviceSignature = "invalid_device_signature";

    /// <summary>One-time device authentication challenge has expired or was already consumed.</summary>
    public const string ChallengeExpired = "challenge_expired";

    /// <summary>Short-lived device authentication token has expired.</summary>
    public const string DeviceTokenExpired = "device_token_expired";

    /// <summary>Pairing request has expired or is no longer available.</summary>
    public const string PairingExpired = "pairing_expired";

    /// <summary>Pairing request was explicitly rejected by the target agent operator.</summary>
    public const string PairingRejected = "pairing_rejected";

    /// <summary>Pairing or device authentication request exceeded rate limits.</summary>
    public const string PairingRateLimited = "pairing_rate_limited";

    /// <summary>Execution request was rejected by the target agent's command/cwd/shell/env policy.</summary>
    public const string PolicyDenied = "policy_denied";

    /// <summary>Target agent requires Stage 3 end-to-end encryption (<c>--e2ee</c>).</summary>
    public const string E2eeRequired = "e2ee_required";

    /// <summary>End-to-end encryption handshake, authentication tag, or sequence verification failed.</summary>
    public const string E2eeHandshakeFailed = "e2ee_handshake_failed";

    /// <summary>Requested detached background job was not found on the target agent.</summary>
    public const string JobNotFound = "job_not_found";

    /// <summary>One-time join code proof was invalid, expired, exhausted, or locked out.</summary>
    public const string JoinCodeInvalid = "join_code_invalid";

    /// <summary>Requested remote or local source file does not exist.</summary>
    public const string FileNotFound = "file_not_found";

    /// <summary>Target file already exists and <c>overwrite</c> was not enabled.</summary>
    public const string FileExists = "file_exists";

    /// <summary>Source or destination path refers to a directory (unsupported in Phase 1 single-file transfer).</summary>
    public const string IsDirectory = "is_directory";

    /// <summary>Transfer path is outside agent <c>allowedTransferRoots</c>/<c>allowedCwds</c> or attempts symlink traversal.</summary>
    public const string PathDenied = "path_denied";

    /// <summary>File size exceeds agent <c>maxFileSizeBytes</c> policy limit.</summary>
    public const string FileTooLarge = "file_too_large";

    /// <summary>Target filesystem lacks sufficient free disk space to complete the transfer.</summary>
    public const string InsufficientSpace = "insufficient_space";

    /// <summary>SHA-256 resume prefix or final full-file checksum verification failed.</summary>
    public const string ChecksumMismatch = "checksum_mismatch";

    /// <summary>File transfer was aborted by cancellation, peer reset, or revocation.</summary>
    public const string TransferAborted = "transfer_aborted";

    /// <summary>File transfer exceeded the configured idle timeout without data progress.</summary>
    public const string TransferTimeout = "transfer_timeout";

    /// <summary>Join token pinned agent fingerprint did not match the agent identity returned during pairing.</summary>
    public const string AgentIdentityMismatch = "agent_identity_mismatch";

    /// <summary>Wire frame is shorter than the 8-byte fixed header.</summary>
    public const string FrameTooShort = "frame_too_short";

    /// <summary>Wire frame carries an unsupported protocol version.</summary>
    public const string UnsupportedVersion = "unsupported_version";

    /// <summary>Wire frame carries an unknown frame type identifier.</summary>
    public const string UnknownFrameType = "unknown_frame_type";

    /// <summary>Wire frame exceeds <see cref="MirrorProtocolConstants.MaxWsMessageSize"/>.</summary>
    public const string FrameTooLarge = "frame_too_large";

    /// <summary>Relay endpoint could not be reached or timed out.</summary>
    public const string RelayUnreachable = "relay_unreachable";

    /// <summary>Configured update source URL or release layout is invalid or unresolvable.</summary>
    public const string UpdateSourceInvalid = "update_source_invalid";

    /// <summary>Requested update version string is invalid.</summary>
    public const string UpdateVersionInvalid = "update_version_invalid";

    /// <summary>Current or specified target platform RID is not supported for self-update bundles.</summary>
    public const string UnsupportedPlatform = "unsupported_platform";

    /// <summary>Downloading an update manifest or archive failed.</summary>
    public const string DownloadFailed = "download_failed";

    /// <summary>Expected asset entry was not found in the <c>checksums.txt</c> manifest.</summary>
    public const string ChecksumNotFound = "checksum_not_found";

    /// <summary>The downloaded <c>checksums.txt</c> manifest could not be parsed.</summary>
    public const string InvalidChecksumManifest = "invalid_checksum_manifest";

    /// <summary>Update archive format is unsupported, corrupted, or violates safe extraction rules.</summary>
    public const string ArchiveInvalid = "archive_invalid";

    /// <summary>Isolated precheck of the staged new host binary failed.</summary>
    public const string UpdatePrecheckFailed = "update_precheck_failed";

    /// <summary>Self-update refused to stop a foreground unmanaged agent process without explicit consent.</summary>
    public const string ForegroundAgentRunning = "foreground_agent_running";

    /// <summary>Self-update refused to overwrite a locally <c>[linked]</c> development plugin.</summary>
    public const string LinkedPluginBlocked = "linked_plugin_blocked";

    /// <summary>Automatic rollback after a failed self-update swap did not succeed.</summary>
    public const string UpdateRollbackFailed = "update_rollback_failed";

    /// <summary>Self-update operation failed.</summary>
    public const string UpdateFailed = "update_failed";

    /// <summary>Remote host did not reconnect with an incremented generation within the verification timeout.</summary>
    public const string UpdateVerifyTimeout = "update_verify_timeout";

    /// <summary>
    /// All standard runtime error codes specified in <c>protocol/mirror-v1/SPEC.md</c> Section 5.
    /// </summary>
    public static IReadOnlyList<string> StandardErrorCodes { get; } =
    [
        AuthFailed,
        CallerAuthFailed,
        AgentOffline,
        InvalidAgentId,
        InvalidRequest,
        MaxStreamsReached,
        ExecStartFailed,
        StreamOverflow,
        TunnelDisconnected,
        Unauthorized,
        InternalError,
        DeviceNotTrusted,
        DeviceRevoked,
        InvalidDeviceAuth,
        InvalidDeviceSignature,
        ChallengeExpired,
        DeviceTokenExpired,
        PairingExpired,
        PairingRejected,
        PairingRateLimited,
        PolicyDenied,
        E2eeRequired,
        E2eeHandshakeFailed,
        JobNotFound,
        JoinCodeInvalid,
        FileNotFound,
        FileExists,
        IsDirectory,
        PathDenied,
        FileTooLarge,
        InsufficientSpace,
        ChecksumMismatch,
        TransferAborted,
        TransferTimeout,
    ];

    /// <summary>
    /// Ensures <see cref="AgentOffline"/> diagnostics explicitly name <paramref name="targetAgentId"/>
    /// and <see cref="DeviceRevoked"/> diagnostics guide the caller to remove the local entry or re-pair.
    /// </summary>
    public static string FormatTargetErrorMessage(string errorCode, string? message, string? targetAgentId)
    {
        var trimmedMessage = string.IsNullOrWhiteSpace(message) ? string.Empty : message.Trim();
        var trimmedAgent = string.IsNullOrWhiteSpace(targetAgentId) ? null : targetAgentId.Trim();

        if (string.Equals(errorCode, DeviceRevoked, StringComparison.Ordinal))
        {
            var baseMsg = trimmedMessage.Length > 0
                ? trimmedMessage
                : "Device authorization has been revoked.";
            if (baseMsg.Contains("dotrack mirror hosts remove", StringComparison.OrdinalIgnoreCase))
            {
                return baseMsg;
            }

            var targetArg = trimmedAgent ?? "<alias>";
            return $"{baseMsg.TrimEnd('.')} This device has been unbound from '{targetArg}'. Run 'dotrack mirror hosts remove {targetArg}' to clean the local entry, or run 'dotrack mirror up' on the host and re-pair with 'dotrack mirror join <dmj1_...> --force-pair'.";
        }

        if (!string.Equals(errorCode, AgentOffline, StringComparison.Ordinal) ||
            trimmedAgent is null)
        {
            return trimmedMessage;
        }

        if (trimmedMessage.Contains(trimmedAgent, StringComparison.Ordinal))
        {
            return trimmedMessage;
        }

        if (trimmedMessage.Length == 0 ||
            string.Equals(trimmedMessage, "Target agent is not connected", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(trimmedMessage, "Target agent is not connected.", StringComparison.OrdinalIgnoreCase))
        {
            return $"Target agent '{trimmedAgent}' is not connected.";
        }

        return $"{trimmedMessage.TrimEnd('.')} (target: '{trimmedAgent}').";
    }

    /// <summary>
    /// Formats a non-empty diagnostic description for <paramref name="exception"/>, falling back to its type name
    /// when <see cref="Exception.Message"/> is blank (for example under trimmed <c>UseSystemResourceKeys=true</c>
    /// single-file builds) and appending missing assembly/file metadata or inner exception details when present.
    /// </summary>
    public static string FormatExceptionDetail(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var parts = new List<string>(capacity: 3);
        var message = string.IsNullOrWhiteSpace(exception.Message)
            ? exception.GetType().FullName ?? exception.GetType().Name
            : exception.Message.Trim();
        parts.Add(message);

        var missingFile = exception switch
        {
            FileNotFoundException fnf => fnf.FileName,
            FileLoadException fl => fl.FileName,
            _ => null,
        };
        if (!string.IsNullOrWhiteSpace(missingFile) &&
            !message.Contains(missingFile, StringComparison.Ordinal))
        {
            parts.Add($"file='{missingFile}'");
        }

        if (exception.InnerException is { } inner)
        {
            var innerDetail = string.IsNullOrWhiteSpace(inner.Message)
                ? inner.GetType().FullName ?? inner.GetType().Name
                : inner.Message.Trim();
            if (!message.Contains(innerDetail, StringComparison.Ordinal))
            {
                parts.Add($"inner={innerDetail}");
            }
        }

        return string.Join("; ", parts);
    }
}
