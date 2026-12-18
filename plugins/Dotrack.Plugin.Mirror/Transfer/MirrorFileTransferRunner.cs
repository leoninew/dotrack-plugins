using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Net.WebSockets;
using System.Security.Cryptography;
using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Abstractions.Security;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Relay;
using Dotrack.Plugin.Mirror.Security;

namespace Dotrack.Plugin.Mirror.Transfer;

/// <summary>
/// Parameters for executing a single-file upload (<c>push</c>) or download (<c>pull</c>) via <see cref="MirrorFileTransferRunner"/>.
/// </summary>
public sealed record MirrorFileTransferOptions
{
    /// <summary>Relay base URI (<c>http(s)://</c> or <c>ws(s)://</c>).</summary>
    public required Uri RelayBaseUri { get; init; }

    /// <summary>Validated target <c>agentId</c>.</summary>
    public required string TargetAgentId { get; init; }

    /// <summary>Transfer direction: <c>"upload"</c> or <c>"download"</c>.</summary>
    public required string Direction { get; init; }

    /// <summary>Local file path (source for upload; target path for download).</summary>
    public required string LocalPath { get; init; }

    /// <summary>Remote file path sent in <c>FILE_OPEN.remotePath</c>.</summary>
    public required string RemotePath { get; init; }

    /// <summary>Optional Stage 1 caller authentication token.</summary>
    public string? CallerToken { get; init; }

    /// <summary>When <see langword="true"/>, authenticates via Stage 2 Ed25519 device auth with cached token reuse and single refresh.</summary>
    public bool UseDeviceAuth { get; init; }

    /// <summary>Local client device identifier used when <see cref="UseDeviceAuth"/> is <see langword="true"/>.</summary>
    public string? ClientDeviceId { get; init; }

    /// <summary>Local Ed25519 private key seed (unpadded base64url) used for silent challenge signing.</summary>
    public string? DevicePrivateKeySeed { get; init; }

    /// <summary>Whether headless Unix hosts without a keyring may fall back to <c>0600</c> secret cache files.</summary>
    public bool AllowCleartextSecretFallback { get; init; }

    /// <summary>Whether resumable transfer via sibling <c>.part</c> files is enabled (default <see langword="true"/>).</summary>
    public bool Resume { get; init; } = true;

    /// <summary>Whether overwriting an existing destination file is allowed (default <see langword="false"/>).</summary>
    public bool Overwrite { get; init; }

    /// <summary>When <see langword="true"/>, negotiates Stage 3/4 E2EE encryption with pinned agent Ed25519 verification.</summary>
    public bool UseE2ee { get; init; }

    /// <summary>Optional pinned Ed25519 public key of the target agent from <c>paired-targets.json</c>.</summary>
    public string? PinnedAgentPublicKey { get; init; }

    /// <summary>Optional pinned Ed25519 device ID of the target agent from <c>paired-targets.json</c>.</summary>
    public string? PinnedAgentDeviceId { get; init; }

    /// <summary>Requested chunk size in bytes (default 256 KiB).</summary>
    public int ChunkSize { get; init; } = MirrorProtocolConstants.DefaultFileChunkBytes;

    /// <summary>Requested sliding window size in bytes (default 2 MiB).</summary>
    public int WindowBytes { get; init; } = MirrorProtocolConstants.DefaultFileWindowBytes;

    /// <summary>Idle timeout without transfer progress in seconds (default 60s).</summary>
    public int IdleTimeoutSeconds { get; init; } = MirrorProtocolConstants.DefaultFileIdleTimeoutSeconds;

    /// <summary>Requested progress rendering mode.</summary>
    public TransferProgressMode ProgressMode { get; init; } = TransferProgressMode.Auto;

    /// <summary>When <see langword="true"/>, enables recursive directory transfer (<c>-R|--recursive</c>).</summary>
    public bool Recursive { get; init; }

    /// <summary>When <see langword="true"/>, enables streaming Gzip compression (<c>-z|--compress</c>, skipping already-compressed single-file extensions).</summary>
    public bool Compress { get; init; }

    /// <summary>When <see langword="true"/>, forces streaming Gzip compression even for already-compressed extensions (<c>--compress-force</c>).</summary>
    public bool CompressForce { get; init; }

    /// <summary>Optional glob exclude patterns applied during recursive directory transfers (<c>--exclude</c>).</summary>
    public IReadOnlyList<string>? Excludes { get; init; }

    /// <summary>Optional explicit request ID (auto-generated when omitted).</summary>
    public string? RequestId { get; init; }

    /// <summary>Optional test hook overriding available local free disk space checks for downloads.</summary>
    internal Func<string, long?>? FreeSpaceProvider { get; init; }
}

/// <summary>
/// Structured JSON result emitted on <c>stdout</c> by <c>dotrack mirror push/pull --output json</c>.
/// </summary>
public sealed record MirrorFileTransferJsonResult
{
    /// <summary>Whether the transfer completed and passed SHA-256 verification and atomic commit.</summary>
    public bool TransportOk { get; init; }

    /// <summary>Target agent identifier.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Request identifier.</summary>
    public string RequestId { get; init; } = string.Empty;

    /// <summary>Transfer direction (<c>upload</c> or <c>download</c>).</summary>
    public string Direction { get; init; } = string.Empty;

    /// <summary>Normalized local file path.</summary>
    public string LocalPath { get; init; } = string.Empty;

    /// <summary>Canonical remote file path.</summary>
    public string RemotePath { get; init; } = string.Empty;

    /// <summary>Complete file size in bytes.</summary>
    public long TotalBytes { get; init; }

    /// <summary>Bytes newly transferred in this session.</summary>
    public long BytesTransferred { get; init; }

    /// <summary>Starting byte offset if resumed from a <c>.part</c> file.</summary>
    public long ResumedFrom { get; init; }

    /// <summary>Verified 64-character lowercase hex SHA-256 of the complete file or uncompressed Tar stream.</summary>
    public string? Sha256 { get; init; }

    /// <summary>Optional entry type (<c>"file"</c> or <c>"directory"</c>; <c>SPEC.md</c> §12.4).</summary>
    public string? EntryType { get; init; }

    /// <summary>Optional effective compression mode (<c>"none"</c> or <c>"gzip"</c>; <c>SPEC.md</c> §12.4).</summary>
    public string? Compression { get; init; }

    /// <summary>Optional number of regular files transferred during a recursive directory transfer.</summary>
    public int? FilesTransferred { get; init; }

    /// <summary>Optional actual wire payload bytes transferred (post-compression, pre-E2EE).</summary>
    public long? WireBytesTransferred { get; init; }

    /// <summary>Whether Stage 3/4 E2EE protected <c>FILE_CHUNK</c> frames.</summary>
    public bool E2ee { get; init; }

    /// <summary>Total wall-clock transfer duration in milliseconds.</summary>
    public long DurationMs { get; init; }

    /// <summary>Average session throughput in bytes per second.</summary>
    public double AverageBytesPerSec { get; init; }

    /// <summary>Whether the transfer was cancelled locally via Ctrl+C.</summary>
    public bool Cancelled { get; init; }

    /// <summary>Canonical error code when <see cref="TransportOk"/> is <see langword="false"/>.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>Human-readable error description when <see cref="TransportOk"/> is <see langword="false"/>.</summary>
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Client-side streaming file transfer engine for <c>dotrack mirror push</c> and <c>dotrack mirror pull</c>.
/// Implements chunked transfer over <c>/exec/v1</c>, negotiated sliding-window flow control,
/// prefix-verified <c>.part</c> resume, Stage 2/4 silent device auth with single refresh,
/// Stage 3/4 E2EE with pinned agent Ed25519 anti-MITM verification, idle timeout, and throttled <c>stderr</c> progress.
/// </summary>
public sealed class MirrorFileTransferRunner
{
    private const uint CallerStreamId = 1;

    private readonly IMirrorWebSocketConnector _connector;
    private readonly IRelayHttpClient? _relayHttpClient;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorFileTransferRunner"/> class.
    /// </summary>
    public MirrorFileTransferRunner(
        IMirrorWebSocketConnector connector,
        IRelayHttpClient? relayHttpClient = null)
    {
        ArgumentNullException.ThrowIfNull(connector);
        _connector = connector;
        _relayHttpClient = relayHttpClient;
    }

    /// <summary>
    /// Executes the upload or download described by <paramref name="options"/> against <paramref name="context"/>.
    /// </summary>
    public async Task<int> ExecuteAsync(
        MirrorFileTransferOptions options,
        ICommandContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(context);

        var requestId = string.IsNullOrWhiteSpace(options.RequestId)
            ? $"req_ft_{Guid.NewGuid():N}"[..22]
            : options.RequestId.Trim();

        var jsonMode = context.Format == OutputFormat.Json;
        var startedTs = Stopwatch.GetTimestamp();
        var direction = options.Direction.Trim().ToLowerInvariant();
        var localFullPath = Path.GetFullPath(options.LocalPath);

        // Pre-flight local filesystem validation before opening network connections
        if (direction == MirrorProtocolConstants.FileDirectionUpload)
        {
            if (Directory.Exists(localFullPath))
            {
                if (!options.Recursive)
                {
                    return EmitFailure(
                        context,
                        jsonMode,
                        options,
                        requestId,
                        localFullPath,
                        options.RemotePath,
                        MirrorErrorCodes.IsDirectory,
                        $"Local path '{localFullPath}' is a directory. Pass -R/--recursive to transfer directories.",
                        startedTs);
                }
            }
            else if (!File.Exists(localFullPath))
            {
                return EmitFailure(
                    context,
                    jsonMode,
                    options,
                    requestId,
                    localFullPath,
                    options.RemotePath,
                    MirrorErrorCodes.FileNotFound,
                    $"Local source path '{localFullPath}' was not found.",
                    startedTs);
            }
        }
        else if (direction == MirrorProtocolConstants.FileDirectionDownload)
        {
            if (options.Recursive)
            {
                if (File.Exists(localFullPath))
                {
                    return EmitFailure(
                        context,
                        jsonMode,
                        options,
                        requestId,
                        localFullPath,
                        options.RemotePath,
                        MirrorErrorCodes.FileExists,
                        $"Local destination path '{localFullPath}' already exists as a regular file.",
                        startedTs);
                }
            }
            else
            {
                if (Directory.Exists(localFullPath))
                {
                    return EmitFailure(
                        context,
                        jsonMode,
                        options,
                        requestId,
                        localFullPath,
                        options.RemotePath,
                        MirrorErrorCodes.IsDirectory,
                        $"Local destination path '{localFullPath}' is a directory.",
                        startedTs);
                }

                if (!options.Overwrite && File.Exists(localFullPath))
                {
                    return EmitFailure(
                        context,
                        jsonMode,
                        options,
                        requestId,
                        localFullPath,
                        options.RemotePath,
                        MirrorErrorCodes.FileExists,
                        $"Local file '{localFullPath}' already exists. Pass --overwrite to replace it.",
                        startedTs);
                }
            }
        }
        else
        {
            throw new CommandUsageException($"Unsupported transfer direction '{options.Direction}'.");
        }

        if (!options.UseDeviceAuth)
        {
            var single = await ExecuteSingleAttemptAsync(
                options,
                context,
                requestId,
                localFullPath,
                jsonMode,
                startedTs,
                clientDeviceId: null,
                deviceAuthToken: null,
                allowSilentRetryOnAuthExpiry: false,
                cancellationToken).ConfigureAwait(false);
            return single.ExitCode;
        }

        var cacheKey = MirrorSecretKeys.BuildDeviceGrantTokenKey(options.TargetAgentId);
        var cachedToken = context.Secrets.TryGetSecret(MirrorProtocolConstants.SecretStoreScope, cacheKey);
        var usedCachedToken = !string.IsNullOrEmpty(cachedToken);
        var activeToken = cachedToken;

        if (!usedCachedToken)
        {
            var auth = await AuthenticateDeviceAsync(options, context, cacheKey, requestId, localFullPath, jsonMode, startedTs, cancellationToken).ConfigureAwait(false);
            if (!auth.Success)
            {
                return auth.FailureExitCode;
            }

            activeToken = auth.DeviceToken!;
        }

        var attempt = await ExecuteSingleAttemptAsync(
            options,
            context,
            requestId,
            localFullPath,
            jsonMode,
            startedTs,
            options.ClientDeviceId,
            activeToken,
            allowSilentRetryOnAuthExpiry: usedCachedToken,
            cancellationToken).ConfigureAwait(false);

        if (attempt.ShouldClearCachedToken)
        {
            TryDeleteCachedToken(context.Secrets, cacheKey);
        }

        if (!attempt.ShouldRefreshAndRetry)
        {
            return attempt.ExitCode;
        }

        TryDeleteCachedToken(context.Secrets, cacheKey);
        var refreshed = await AuthenticateDeviceAsync(options, context, cacheKey, requestId, localFullPath, jsonMode, startedTs, cancellationToken).ConfigureAwait(false);
        if (!refreshed.Success)
        {
            return refreshed.FailureExitCode;
        }

        var retry = await ExecuteSingleAttemptAsync(
            options,
            context,
            requestId,
            localFullPath,
            jsonMode,
            startedTs,
            options.ClientDeviceId,
            refreshed.DeviceToken!,
            allowSilentRetryOnAuthExpiry: false,
            cancellationToken).ConfigureAwait(false);

        if (retry.ShouldClearCachedToken)
        {
            TryDeleteCachedToken(context.Secrets, cacheKey);
        }

        return retry.ExitCode;
    }

    private async Task<TransferAttemptOutcome> ExecuteSingleAttemptAsync(
        MirrorFileTransferOptions options,
        ICommandContext context,
        string requestId,
        string localFullPath,
        bool jsonMode,
        long startedTs,
        string? clientDeviceId,
        string? deviceAuthToken,
        bool allowSilentRetryOnAuthExpiry,
        CancellationToken cancellationToken)
    {
        var direction = options.Direction.Trim().ToLowerInvariant();
        var idleTimeout = TimeSpan.FromSeconds(Math.Max(1, options.IdleTimeoutSeconds));

        var isDirectory = direction == MirrorProtocolConstants.FileDirectionUpload
            ? Directory.Exists(localFullPath)
            : options.Recursive;

        string effectiveCompression;
        if (isDirectory)
        {
            effectiveCompression = (options.Compress || options.CompressForce)
                ? MirrorProtocolConstants.FileCompressionGzip
                : MirrorProtocolConstants.FileCompressionNone;
        }
        else
        {
            var extHintPath = direction == MirrorProtocolConstants.FileDirectionUpload
                ? localFullPath
                : options.RemotePath;
            effectiveCompression = FileTransferHelpers.ResolveSingleFileCompression(extHintPath, options.Compress, options.CompressForce);
        }

        var useGzip = string.Equals(effectiveCompression, MirrorProtocolConstants.FileCompressionGzip, StringComparison.Ordinal);
        var effectiveResume = !isDirectory && !useGzip && options.Resume;

        long uploadFileSize = 0;
        long? uploadMtimeUnixMs = null;
        DirectoryScanResult? uploadDirScan = null;
        long? downloadResumeOffset = null;
        string? downloadResumePrefixSha256 = null;
        string? localPartPath = null;

        if (direction == MirrorProtocolConstants.FileDirectionUpload)
        {
            if (isDirectory)
            {
                try
                {
                    uploadDirScan = DirectoryArchiveStreamer.ScanDirectory(localFullPath, options.Excludes, maxTotalBytes: null, cancellationToken);
                }
                catch (MirrorProtocolException ex)
                {
                    var code = EmitFailure(context, jsonMode, options, requestId, localFullPath, options.RemotePath, ex.ErrorCode, ex.Message, startedTs);
                    return new TransferAttemptOutcome(code, false, false);
                }
            }
            else
            {
                var info = new FileInfo(localFullPath);
                uploadFileSize = info.Length;
                uploadMtimeUnixMs = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();
            }
        }
        else if (!isDirectory)
        {
            localPartPath = FileTransferHelpers.GetPartFilePath(localFullPath);
            if (effectiveResume && File.Exists(localPartPath))
            {
                var partLen = new FileInfo(localPartPath).Length;
                if (partLen > 0)
                {
                    downloadResumeOffset = partLen;
                    downloadResumePrefixSha256 = await FileTransferHelpers
                        .ComputePrefixSha256Async(localPartPath, partLen, cancellationToken)
                        .ConfigureAwait(false);
                }
            }
        }

        X25519KeyPair? clientEphemeral = null;
        E2eeHandshakePayload? clientE2eePayload = null;
        if (options.UseE2ee)
        {
            clientEphemeral = MirrorE2eeSession.GenerateEphemeralKeyPair();
            clientE2eePayload = new E2eeHandshakePayload
            {
                Algorithm = MirrorProtocolConstants.E2eeAlgorithmX25519Aes256Gcm,
                EphemeralPublicKey = clientEphemeral.PublicKeyBase64Url,
            };
        }

        var execWsUri = MirrorRelayEndpoint.BuildWebSocketUri(
            options.RelayBaseUri,
            "/exec/v1",
            $"agent={Uri.EscapeDataString(options.TargetAgentId)}");

        MirrorWebSocketFrameChannel channel;
        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            connectCts.CancelAfter(TimeSpan.FromSeconds(MirrorProtocolConstants.HeartbeatTimeoutSeconds));
            channel = await _connector.ConnectAsync(execWsUri, connectCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new TransferAttemptOutcome(EmitCancelled(context, jsonMode, options, requestId, localFullPath, options.RemotePath, 0, 0, 0, startedTs), false, false);
        }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or IOException)
        {
            var code = EmitFailure(context, jsonMode, options, requestId, localFullPath, options.RemotePath, MirrorErrorCodes.RelayUnreachable, $"Failed to connect to relay '{options.RelayBaseUri}': {ex.Message}", startedTs);
            return new TransferAttemptOutcome(code, false, false);
        }

        await using (channel)
        {
            await using var sender = new PrioritizedFrameSender(channel, idleTimeout, cancellationToken: CancellationToken.None);

            var openPayload = new FileOpenPayload
            {
                AgentId = options.TargetAgentId,
                RequestId = requestId,
                Direction = direction,
                RemotePath = options.RemotePath,
                FileSize = uploadFileSize,
                ChunkSize = FileTransferHelpers.ClampChunkSize(options.ChunkSize),
                WindowBytes = FileTransferHelpers.ClampWindowBytes(options.WindowBytes),
                Resume = effectiveResume,
                Overwrite = options.Overwrite,
                ResumeOffset = downloadResumeOffset,
                ResumePrefixSha256 = downloadResumePrefixSha256,
                MtimeUnixMs = uploadMtimeUnixMs,
                CallerToken = options.UseDeviceAuth ? null : options.CallerToken,
                ClientDeviceId = clientDeviceId,
                DeviceAuthToken = deviceAuthToken,
                E2ee = clientE2eePayload,
                EntryType = isDirectory ? MirrorProtocolConstants.FileEntryTypeDirectory : (useGzip ? MirrorProtocolConstants.FileEntryTypeFile : null),
                Compression = (isDirectory || useGzip) ? effectiveCompression : null,
                FileCount = uploadDirScan?.FileCount,
                TotalUncompressedBytes = uploadDirScan?.TotalUncompressedBytes,
                Excludes = (isDirectory && direction == MirrorProtocolConstants.FileDirectionDownload && options.Excludes is { Count: > 0 })
                    ? options.Excludes
                    : null,
            };

            try
            {
                await sender.EnqueueDataAsync(
                    MirrorFrame.CreateJson(MirrorFrameType.FileOpen, CallerStreamId, MirrorFrameFlags.None, openPayload),
                    cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return new TransferAttemptOutcome(EmitCancelled(context, jsonMode, options, requestId, localFullPath, options.RemotePath, 0, 0, 0, startedTs), false, false);
            }

            // Wait for FILE_READY (31) or STREAM_RESET (41)
            MirrorFrame? readyFrame;
            try
            {
                readyFrame = await ReceiveWithIdleTimeoutAsync(channel, idleTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await TrySendBestEffortResetAsync(sender, channel, MirrorErrorCodes.TransferAborted, "Cancelled by user.").ConfigureAwait(false);
                return new TransferAttemptOutcome(EmitCancelled(context, jsonMode, options, requestId, localFullPath, options.RemotePath, 0, 0, 0, startedTs), false, false);
            }
            catch (TimeoutException)
            {
                await TrySendBestEffortResetAsync(sender, channel, MirrorErrorCodes.TransferTimeout, $"Timed out awaiting FILE_READY after {idleTimeout.TotalSeconds:0}s.").ConfigureAwait(false);
                var code = EmitFailure(context, jsonMode, options, requestId, localFullPath, options.RemotePath, MirrorErrorCodes.TransferTimeout, $"Timed out awaiting FILE_READY after {idleTimeout.TotalSeconds:0}s.", startedTs);
                return new TransferAttemptOutcome(code, false, false);
            }
            catch (Exception ex) when (ex is WebSocketException or MirrorProtocolException or IOException)
            {
                var code = EmitFailure(context, jsonMode, options, requestId, localFullPath, options.RemotePath, MirrorErrorCodes.TunnelDisconnected, $"Connection closed before FILE_READY: {ex.Message}", startedTs);
                return new TransferAttemptOutcome(code, false, false);
            }

            if (readyFrame is null)
            {
                var code = EmitFailure(context, jsonMode, options, requestId, localFullPath, options.RemotePath, MirrorErrorCodes.TunnelDisconnected, "Relay closed the connection before returning FILE_READY.", startedTs);
                return new TransferAttemptOutcome(code, false, false);
            }

            if (readyFrame.Value.Type == MirrorFrameType.StreamReset)
            {
                var reset = readyFrame.Value.Payload.IsEmpty
                    ? new StreamResetPayload { Code = MirrorErrorCodes.TransferAborted, Reason = "Transfer rejected." }
                    : readyFrame.Value.DecodeJsonPayload<StreamResetPayload>();
                var resetCode = string.IsNullOrWhiteSpace(reset.Code) ? MirrorErrorCodes.TransferAborted : reset.Code;
                var resetReason = string.IsNullOrWhiteSpace(reset.Reason) ? "Transfer rejected by peer." : reset.Reason;

                if (allowSilentRetryOnAuthExpiry && IsRetryableDeviceAuthError(resetCode))
                {
                    return new TransferAttemptOutcome(MirrorProtocolConstants.ExitCodeTransportError, ShouldClearCachedToken: true, ShouldRefreshAndRetry: true);
                }

                var shouldClear = IsRevocationOrAuthError(resetCode);
                var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, options.RemotePath, resetCode, resetReason, startedTs);
                return new TransferAttemptOutcome(exitCode, shouldClear, false);
            }

            if (readyFrame.Value.Type != MirrorFrameType.FileReady)
            {
                var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, options.RemotePath, MirrorErrorCodes.InvalidRequest, $"Expected FILE_READY, received {readyFrame.Value.Type}.", startedTs);
                return new TransferAttemptOutcome(exitCode, false, false);
            }

            var ready = readyFrame.Value.DecodeJsonPayload<FileReadyPayload>();
            var effectiveRemotePath = string.IsNullOrWhiteSpace(ready.RemotePath) ? options.RemotePath : ready.RemotePath;
            var negotiatedChunkSize = FileTransferHelpers.ClampChunkSize(ready.ChunkSize);
            var negotiatedWindowBytes = FileTransferHelpers.ClampWindowBytes(ready.WindowBytes);

            // Stage 3/4 E2EE handshake verification with pinned agent Ed25519 key
            MirrorE2eeSession? e2eeSession = null;
            if (options.UseE2ee)
            {
                try
                {
                    e2eeSession = MirrorE2eeSession.CreateForClient(
                        requestId,
                        options.TargetAgentId,
                        clientEphemeral!,
                        ready.E2ee,
                        options.PinnedAgentPublicKey,
                        options.PinnedAgentDeviceId);
                }
                catch (MirrorProtocolException ex)
                {
                    await TrySendBestEffortResetAsync(sender, channel, MirrorErrorCodes.E2eeHandshakeFailed, ex.Message).ConfigureAwait(false);
                    var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.E2eeHandshakeFailed, ex.Message, startedTs);
                    return new TransferAttemptOutcome(exitCode, false, false);
                }
            }

            using (e2eeSession)
            {
                var confirmedCompression = string.IsNullOrEmpty(ready.Compression) ? effectiveCompression : ready.Compression;
                var confirmedUseGzip = string.Equals(confirmedCompression, MirrorProtocolConstants.FileCompressionGzip, StringComparison.Ordinal);

                if (direction == MirrorProtocolConstants.FileDirectionUpload)
                {
                    if (isDirectory)
                    {
                        return await RunDirectoryUploadTransferAsync(
                            options,
                            context,
                            channel,
                            sender,
                            requestId,
                            localFullPath,
                            effectiveRemotePath,
                            uploadDirScan!,
                            confirmedUseGzip,
                            negotiatedChunkSize,
                            negotiatedWindowBytes,
                            idleTimeout,
                            e2eeSession,
                            jsonMode,
                            startedTs,
                            cancellationToken).ConfigureAwait(false);
                    }

                    if (confirmedUseGzip)
                    {
                        return await RunSingleFileGzipUploadTransferAsync(
                            options,
                            context,
                            channel,
                            sender,
                            requestId,
                            localFullPath,
                            effectiveRemotePath,
                            uploadFileSize,
                            uploadMtimeUnixMs,
                            negotiatedChunkSize,
                            negotiatedWindowBytes,
                            idleTimeout,
                            e2eeSession,
                            jsonMode,
                            startedTs,
                            cancellationToken).ConfigureAwait(false);
                    }

                    return await RunUploadTransferAsync(
                        options,
                        context,
                        channel,
                        sender,
                        requestId,
                        localFullPath,
                        effectiveRemotePath,
                        uploadFileSize,
                        uploadMtimeUnixMs,
                        ready,
                        negotiatedChunkSize,
                        negotiatedWindowBytes,
                        idleTimeout,
                        e2eeSession,
                        jsonMode,
                        startedTs,
                        cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    if (isDirectory)
                    {
                        return await RunDirectoryDownloadTransferAsync(
                            options,
                            context,
                            channel,
                            sender,
                            requestId,
                            localFullPath,
                            effectiveRemotePath,
                            ready,
                            confirmedUseGzip,
                            negotiatedWindowBytes,
                            idleTimeout,
                            e2eeSession,
                            jsonMode,
                            startedTs,
                            cancellationToken).ConfigureAwait(false);
                    }

                    if (confirmedUseGzip)
                    {
                        return await RunSingleFileGzipDownloadTransferAsync(
                            options,
                            context,
                            channel,
                            sender,
                            requestId,
                            localFullPath,
                            localPartPath!,
                            effectiveRemotePath,
                            ready,
                            negotiatedWindowBytes,
                            idleTimeout,
                            e2eeSession,
                            jsonMode,
                            startedTs,
                            cancellationToken).ConfigureAwait(false);
                    }

                    return await RunDownloadTransferAsync(
                        options,
                        context,
                        channel,
                        sender,
                        requestId,
                        localFullPath,
                        localPartPath!,
                        effectiveRemotePath,
                        downloadResumeOffset ?? 0,
                        ready,
                        negotiatedWindowBytes,
                        idleTimeout,
                        e2eeSession,
                        jsonMode,
                        startedTs,
                        cancellationToken).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task<TransferAttemptOutcome> RunUploadTransferAsync(
        MirrorFileTransferOptions options,
        ICommandContext context,
        MirrorWebSocketFrameChannel channel,
        PrioritizedFrameSender sender,
        string requestId,
        string localFullPath,
        string effectiveRemotePath,
        long totalBytes,
        long? mtimeUnixMs,
        FileReadyPayload ready,
        int chunkSize,
        int windowBytes,
        TimeSpan idleTimeout,
        MirrorE2eeSession? e2eeSession,
        bool jsonMode,
        long startedTs,
        CancellationToken cancellationToken)
    {
        var resumeOffset = Math.Max(0L, ready.ResumeOffset);
        if (resumeOffset > totalBytes)
        {
            await TrySendBestEffortResetAsync(sender, channel, MirrorErrorCodes.ChecksumMismatch, "Agent returned resumeOffset larger than local file size.").ConfigureAwait(false);
            var code = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.ChecksumMismatch, "Agent returned invalid resumeOffset exceeding local file size. Retry with --no-resume.", startedTs);
            return new TransferAttemptOutcome(code, false, false);
        }

        IncrementalHash? runningHash = null;
        try
        {
            if (resumeOffset > 0)
            {
                if (string.IsNullOrWhiteSpace(ready.ResumePrefixSha256))
                {
                    await TrySendBestEffortResetAsync(sender, channel, MirrorErrorCodes.ChecksumMismatch, "Agent omitted resumePrefixSha256 for upload resume.").ConfigureAwait(false);
                    var code = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.ChecksumMismatch, "Agent omitted resumePrefixSha256 for upload resume. Retry with --no-resume.", startedTs);
                    return new TransferAttemptOutcome(code, false, false);
                }

                string localPrefixSha256;
                (runningHash, localPrefixSha256) = await FileTransferHelpers
                    .SeedIncrementalHashFromFileAsync(localFullPath, resumeOffset, cancellationToken)
                    .ConfigureAwait(false);

                if (!string.Equals(localPrefixSha256, ready.ResumePrefixSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    await TrySendBestEffortResetAsync(sender, channel, MirrorErrorCodes.ChecksumMismatch, "Local file prefix changed since partial upload.").ConfigureAwait(false);
                    var code = EmitFailure(
                        context,
                        jsonMode,
                        options,
                        requestId,
                        localFullPath,
                        effectiveRemotePath,
                        MirrorErrorCodes.ChecksumMismatch,
                        $"Local file prefix [0..{resumeOffset}) SHA-256 mismatch against remote .part (local file may have changed). Re-run with --no-resume to upload from scratch.",
                        startedTs);
                    return new TransferAttemptOutcome(code, false, false);
                }
            }
            else
            {
                runningHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            }

            using var progress = TransferProgressReporter.Create(
                context.Streams,
                options.ProgressMode,
                MirrorProtocolConstants.FileDirectionUpload,
                totalBytes,
                resumeOffset,
                e2eeSession is not null);

            var sendWindow = new StreamSendWindow(windowBytes);
            using var transferCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            StreamResetPayload? remoteReset = null;
            FileDonePayload? agentFinalDone = null;
            Exception? receiveError = null;
            var agentDoneTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            // Background receiver reading STREAM_WINDOW, STREAM_RESET, and final FILE_DONE(FlagFin)
            var receiveTask = Task.Run(async () =>
            {
                try
                {
                    while (!transferCts.Token.IsCancellationRequested)
                    {
                        var frame = await channel.ReceiveFrameAsync(transferCts.Token).ConfigureAwait(false);
                        if (frame is null)
                        {
                            break;
                        }

                        if (frame.Value.Type == MirrorFrameType.StreamWindow)
                        {
                            var win = frame.Value.DecodeJsonPayload<StreamWindowPayload>();
                            sendWindow.AddCredit(win.DeltaBytes);
                        }
                        else if (frame.Value.Type == MirrorFrameType.StreamReset)
                        {
                            remoteReset = frame.Value.Payload.IsEmpty
                                ? new StreamResetPayload { Code = MirrorErrorCodes.TransferAborted, Reason = "Upload reset by peer." }
                                : frame.Value.DecodeJsonPayload<StreamResetPayload>();
                            sendWindow.Abort();
                            await transferCts.CancelAsync().ConfigureAwait(false);
                            agentDoneTcs.TrySetResult(false);
                            break;
                        }
                        else if (frame.Value.Type == MirrorFrameType.FileDone)
                        {
                            agentFinalDone = frame.Value.DecodeJsonPayload<FileDonePayload>();
                            agentDoneTcs.TrySetResult(true);
                            break;
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    // Expected on completion/cancel.
                }
                catch (Exception ex)
                {
                    receiveError = ex;
                    sendWindow.Abort();
                }
                finally
                {
                    agentDoneTcs.TrySetResult(false);
                }
            }, CancellationToken.None);

            long bytesTransferred = 0;
            var e2eeOverhead = e2eeSession is not null ? MirrorProtocolConstants.E2eeFrameOverheadBytes : 0;
            var maxPlaintext = Math.Max(1, chunkSize - e2eeOverhead);
            var buffer = ArrayPool<byte>.Shared.Rent(maxPlaintext);

            try
            {
                await using var sourceStream = new FileStream(
                    localFullPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite,
                    bufferSize: Math.Min(chunkSize, 131_072),
                    useAsync: true);

                sourceStream.Position = resumeOffset;
                long remaining = totalBytes - resumeOffset;

                if (remaining == 0)
                {
                    if (e2eeSession is not null)
                    {
                        await AcquireSendWindowWithIdleTimeoutAsync(sendWindow, idleTimeout, e2eeOverhead, e2eeOverhead, transferCts.Token).ConfigureAwait(false);
                        var emptyFin = e2eeSession.EncryptFrame(MirrorFrameType.FileChunk, CallerStreamId, ReadOnlySpan<byte>.Empty, fin: true);
                        await EnqueueDataWithIdleTimeoutAsync(sender, emptyFin, idleTimeout, transferCts.Token).ConfigureAwait(false);
                    }
                    else
                    {
                        await EnqueueDataWithIdleTimeoutAsync(
                            sender,
                            MirrorFrame.CreateBinary(MirrorFrameType.FileChunk, CallerStreamId, ReadOnlyMemory<byte>.Empty, fin: true),
                            idleTimeout,
                            transferCts.Token).ConfigureAwait(false);
                    }
                }
                else
                {
                    while (remaining > 0)
                    {
                        var minWire = e2eeOverhead + 1;
                        var maxWire = (int)Math.Min(chunkSize, remaining + e2eeOverhead);
                        var grantedWire = await AcquireSendWindowWithIdleTimeoutAsync(sendWindow, idleTimeout, minWire, maxWire, transferCts.Token).ConfigureAwait(false);
                        var maxPlainToRead = (int)Math.Min(remaining, grantedWire - e2eeOverhead);

                        var read = await ReadUpToAsync(sourceStream, buffer.AsMemory(0, maxPlainToRead), transferCts.Token).ConfigureAwait(false);
                        if (read < maxPlainToRead)
                        {
                            sendWindow.AddCredit(maxPlainToRead - read);
                        }

                        if (read == 0)
                        {
                            throw new EndOfStreamException("Local source file ended unexpectedly during upload.");
                        }

                        runningHash.AppendData(buffer, 0, read);
                        bytesTransferred += read;
                        remaining -= read;
                        var isFin = remaining == 0;

                        MirrorFrame frame;
                        if (e2eeSession is not null)
                        {
                            frame = e2eeSession.EncryptFrame(MirrorFrameType.FileChunk, CallerStreamId, buffer.AsSpan(0, read), isFin);
                        }
                        else
                        {
                            var copy = new byte[read];
                            Buffer.BlockCopy(buffer, 0, copy, 0, read);
                            frame = MirrorFrame.CreateBinary(MirrorFrameType.FileChunk, CallerStreamId, copy, isFin);
                        }

                        await EnqueueDataWithIdleTimeoutAsync(sender, frame, idleTimeout, transferCts.Token).ConfigureAwait(false);
                        progress.Report(bytesTransferred);
                    }
                }

                var fullSha256 = Convert.ToHexString(runningHash.GetHashAndReset()).ToLowerInvariant();
                await EnqueueDataWithIdleTimeoutAsync(
                    sender,
                    MirrorFrame.CreateJson(
                        MirrorFrameType.FileDone,
                        CallerStreamId,
                        MirrorFrameFlags.None,
                        new FileDonePayload
                        {
                            RequestId = requestId,
                            Sha256 = fullSha256,
                            BytesTransferred = bytesTransferred,
                            TotalBytes = totalBytes,
                            MtimeUnixMs = mtimeUnixMs,
                        }),
                    idleTimeout,
                    transferCts.Token).ConfigureAwait(false);

                // Wait for Agent FILE_DONE(FlagFin) acknowledging atomic commit
                using var doneIdleCts = CancellationTokenSource.CreateLinkedTokenSource(transferCts.Token);
                doneIdleCts.CancelAfter(idleTimeout);
                try
                {
                    await agentDoneTcs.Task.WaitAsync(doneIdleCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!transferCts.Token.IsCancellationRequested)
                {
                    throw new TimeoutException($"Timed out waiting for agent FILE_DONE confirmation after {idleTimeout.TotalSeconds:0}s.");
                }

                await transferCts.CancelAsync().ConfigureAwait(false);
                await receiveTask.ConfigureAwait(false);

                if (remoteReset is not null)
                {
                    progress.Complete(bytesTransferred, succeeded: false);
                    var resetCode = string.IsNullOrWhiteSpace(remoteReset.Code) ? MirrorErrorCodes.TransferAborted : remoteReset.Code;
                    var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, resetCode, remoteReset.Reason, startedTs);
                    return new TransferAttemptOutcome(exitCode, IsRevocationOrAuthError(resetCode), false);
                }

                if (agentFinalDone is null)
                {
                    progress.Complete(bytesTransferred, succeeded: false);
                    var msg = receiveError is not null
                        ? $"Upload interrupted before commit confirmation: {receiveError.Message}"
                        : "Connection closed before receiving agent FILE_DONE confirmation.";
                    var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.TunnelDisconnected, msg, startedTs);
                    return new TransferAttemptOutcome(exitCode, false, false);
                }

                progress.Complete(bytesTransferred, succeeded: true);
                var committedRemote = string.IsNullOrWhiteSpace(agentFinalDone.RemotePath) ? effectiveRemotePath : agentFinalDone.RemotePath;
                await channel.CloseGracefullyAsync(WebSocketCloseStatus.NormalClosure, "upload complete", CancellationToken.None).ConfigureAwait(false);
                return new TransferAttemptOutcome(
                    EmitSuccess(
                        context,
                        jsonMode,
                        options,
                        requestId,
                        localFullPath,
                        committedRemote,
                        totalBytes,
                        bytesTransferred,
                        resumeOffset,
                        fullSha256,
                        e2eeSession is not null,
                        startedTs,
                        entryType: MirrorProtocolConstants.FileEntryTypeFile,
                        compression: MirrorProtocolConstants.FileCompressionNone,
                        filesTransferred: null,
                        wireBytesTransferred: bytesTransferred),
                    false,
                    false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                progress.Complete(bytesTransferred, succeeded: false);
                sendWindow.Abort();
                await TrySendBestEffortResetAsync(sender, channel, MirrorErrorCodes.TransferAborted, "Upload cancelled by user.").ConfigureAwait(false);
                await transferCts.CancelAsync().ConfigureAwait(false);
                try
                {
                    await receiveTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort receive cleanup.
                }

                return new TransferAttemptOutcome(
                    EmitCancelled(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, totalBytes, bytesTransferred, resumeOffset, startedTs),
                    false,
                    false);
            }
            catch (OperationCanceledException) when (remoteReset is not null)
            {
                progress.Complete(bytesTransferred, succeeded: false);
                var resetCode = string.IsNullOrWhiteSpace(remoteReset.Code) ? MirrorErrorCodes.TransferAborted : remoteReset.Code;
                var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, resetCode, remoteReset.Reason, startedTs);
                return new TransferAttemptOutcome(exitCode, IsRevocationOrAuthError(resetCode), false);
            }
            catch (TimeoutException ex)
            {
                progress.Complete(bytesTransferred, succeeded: false);
                await TrySendBestEffortResetAsync(sender, channel, MirrorErrorCodes.TransferTimeout, ex.Message).ConfigureAwait(false);
                var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.TransferTimeout, ex.Message, startedTs);
                return new TransferAttemptOutcome(exitCode, false, false);
            }
            catch (Exception ex)
            {
                progress.Complete(bytesTransferred, succeeded: false);
                var errCode = ex is MirrorProtocolException mpe ? mpe.ErrorCode : MirrorErrorCodes.TunnelDisconnected;
                var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, errCode, ex.Message, startedTs);
                return new TransferAttemptOutcome(exitCode, false, false);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        finally
        {
            runningHash?.Dispose();
        }
    }

    private async Task<TransferAttemptOutcome> RunDownloadTransferAsync(
        MirrorFileTransferOptions options,
        ICommandContext context,
        MirrorWebSocketFrameChannel channel,
        PrioritizedFrameSender sender,
        string requestId,
        string localFullPath,
        string localPartPath,
        string effectiveRemotePath,
        long requestedResumeOffset,
        FileReadyPayload ready,
        int windowBytes,
        TimeSpan idleTimeout,
        MirrorE2eeSession? e2eeSession,
        bool jsonMode,
        long startedTs,
        CancellationToken cancellationToken)
    {
        var totalBytes = Math.Max(0L, ready.FileSize);
        var acceptedResumeOffset = (ready.ResumeOffset > 0 && ready.ResumeOffset == requestedResumeOffset && ready.ResumeOffset <= totalBytes)
            ? ready.ResumeOffset
            : 0L;

        var parentDir = Path.GetDirectoryName(localFullPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        // Check local free disk space for remaining bytes
        var neededBytes = Math.Max(0L, totalBytes - acceptedResumeOffset);
        var freeSpaceProvider = options.FreeSpaceProvider ?? FileTransferHelpers.TryGetAvailableFreeSpace;
        var freeBytes = freeSpaceProvider(parentDir ?? localFullPath);
        if (freeBytes is not null && freeBytes.Value < neededBytes)
        {
            await TrySendBestEffortResetAsync(sender, channel, MirrorErrorCodes.InsufficientSpace, $"Insufficient local disk space: need {neededBytes} bytes, available {freeBytes.Value} bytes.").ConfigureAwait(false);
            var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.InsufficientSpace, $"Insufficient local disk space: need {neededBytes} bytes, available {freeBytes.Value} bytes.", startedTs);
            return new TransferAttemptOutcome(exitCode, false, false);
        }

        IncrementalHash? runningHash = null;
        try
        {
            if (acceptedResumeOffset > 0 && File.Exists(localPartPath))
            {
                (runningHash, _) = await FileTransferHelpers
                    .SeedIncrementalHashFromFileAsync(localPartPath, acceptedResumeOffset, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                acceptedResumeOffset = 0;
                runningHash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            }

            using var progress = TransferProgressReporter.Create(
                context.Streams,
                options.ProgressMode,
                MirrorProtocolConstants.FileDirectionDownload,
                totalBytes,
                acceptedResumeOffset,
                e2eeSession is not null);

            var receiveWindow = new StreamReceiveWindow(Math.Max(1, windowBytes / 2));
            long bytesTransferred = 0;
            var receivedFinChunk = false;
            FileDonePayload? agentDone = null;

            try
            {
                await using (var partStream = new FileStream(
                    localPartPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: 131_072,
                    useAsync: true))
                {
                    FileTransferHelpers.SetUnixMode0600BestEffort(localPartPath);
                    if (acceptedResumeOffset == 0)
                    {
                        partStream.SetLength(0);
                        partStream.Position = 0;
                    }
                    else
                    {
                        partStream.Position = acceptedResumeOffset;
                    }

                    while (!receivedFinChunk)
                    {
                        var maybeFrame = await ReceiveWithIdleTimeoutAsync(channel, idleTimeout, cancellationToken).ConfigureAwait(false);
                        if (maybeFrame is null)
                        {
                            await partStream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                            progress.Complete(bytesTransferred, succeeded: false);
                            var code = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.TunnelDisconnected, "Connection closed before download finished (partial .part preserved for resume).", startedTs);
                            return new TransferAttemptOutcome(code, false, false);
                        }

                        var frame = maybeFrame.Value;
                        if (frame.Type == MirrorFrameType.StreamReset)
                        {
                            await partStream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                            progress.Complete(bytesTransferred, succeeded: false);
                            var reset = frame.Payload.IsEmpty
                                ? new StreamResetPayload { Code = MirrorErrorCodes.TransferAborted, Reason = "Download reset by peer." }
                                : frame.DecodeJsonPayload<StreamResetPayload>();
                            var resetCode = string.IsNullOrWhiteSpace(reset.Code) ? MirrorErrorCodes.TransferAborted : reset.Code;
                            var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, resetCode, reset.Reason, startedTs);
                            return new TransferAttemptOutcome(exitCode, IsRevocationOrAuthError(resetCode), false);
                        }

                        if (frame.Type != MirrorFrameType.FileChunk)
                        {
                            await partStream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                            progress.Complete(bytesTransferred, succeeded: false);
                            var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.InvalidRequest, $"Expected FILE_CHUNK during download, received {frame.Type}.", startedTs);
                            return new TransferAttemptOutcome(exitCode, false, false);
                        }

                        ReadOnlyMemory<byte> plaintext;
                        if (e2eeSession is not null)
                        {
                            try
                            {
                                plaintext = e2eeSession.DecryptFrame(frame);
                            }
                            catch (MirrorProtocolException ex)
                            {
                                await partStream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                                progress.Complete(bytesTransferred, succeeded: false);
                                await TrySendBestEffortResetAsync(sender, channel, MirrorErrorCodes.E2eeHandshakeFailed, ex.Message).ConfigureAwait(false);
                                var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.E2eeHandshakeFailed, ex.Message, startedTs);
                                return new TransferAttemptOutcome(exitCode, false, false);
                            }
                        }
                        else
                        {
                            plaintext = frame.Payload;
                        }

                        if (acceptedResumeOffset + bytesTransferred + plaintext.Length > totalBytes)
                        {
                            await partStream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                            progress.Complete(bytesTransferred, succeeded: false);
                            await TrySendBestEffortResetAsync(sender, channel, MirrorErrorCodes.ChecksumMismatch, "Downloaded data exceeded declared fileSize.").ConfigureAwait(false);
                            var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.ChecksumMismatch, "Downloaded data exceeded declared fileSize.", startedTs);
                            return new TransferAttemptOutcome(exitCode, false, false);
                        }

                        if (!plaintext.IsEmpty)
                        {
                            await partStream.WriteAsync(plaintext, cancellationToken).ConfigureAwait(false);
                            runningHash.AppendData(plaintext.Span);
                            bytesTransferred += plaintext.Length;
                        }

                        var delta = receiveWindow.RecordConsumed(frame.Payload.Length);
                        if (delta > 0)
                        {
                            sender.TryEnqueueControl(MirrorFrame.CreateJson(
                                MirrorFrameType.StreamWindow,
                                CallerStreamId,
                                MirrorFrameFlags.None,
                                new StreamWindowPayload { DeltaBytes = delta }));
                        }

                        progress.Report(bytesTransferred);

                        if (frame.IsFin)
                        {
                            receivedFinChunk = true;
                        }
                    }

                    await partStream.FlushAsync(cancellationToken).ConfigureAwait(false);

                    // Wait for Agent FILE_DONE(FlagFin)
                    var maybeDone = await ReceiveWithIdleTimeoutAsync(channel, idleTimeout, cancellationToken).ConfigureAwait(false);
                    if (maybeDone is null)
                    {
                        progress.Complete(bytesTransferred, succeeded: false);
                        var code = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.TunnelDisconnected, "Connection closed before receiving FILE_DONE summary.", startedTs);
                        return new TransferAttemptOutcome(code, false, false);
                    }

                    if (maybeDone.Value.Type == MirrorFrameType.StreamReset)
                    {
                        progress.Complete(bytesTransferred, succeeded: false);
                        var reset = maybeDone.Value.Payload.IsEmpty
                            ? new StreamResetPayload { Code = MirrorErrorCodes.TransferAborted, Reason = "Download reset before completion." }
                            : maybeDone.Value.DecodeJsonPayload<StreamResetPayload>();
                        var resetCode = string.IsNullOrWhiteSpace(reset.Code) ? MirrorErrorCodes.TransferAborted : reset.Code;
                        var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, resetCode, reset.Reason, startedTs);
                        return new TransferAttemptOutcome(exitCode, IsRevocationOrAuthError(resetCode), false);
                    }

                    if (maybeDone.Value.Type != MirrorFrameType.FileDone)
                    {
                        progress.Complete(bytesTransferred, succeeded: false);
                        var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.InvalidRequest, $"Expected FILE_DONE after final FILE_CHUNK, received {maybeDone.Value.Type}.", startedTs);
                        return new TransferAttemptOutcome(exitCode, false, false);
                    }

                    agentDone = maybeDone.Value.DecodeJsonPayload<FileDonePayload>();
                }

                // Verify complete byte count and SHA-256 before committing .part -> target
                var computedSha256 = Convert.ToHexString(runningHash.GetHashAndReset()).ToLowerInvariant();
                var actualTotal = acceptedResumeOffset + bytesTransferred;
                if (actualTotal != totalBytes ||
                    agentDone.TotalBytes != totalBytes ||
                    !string.Equals(computedSha256, agentDone.Sha256?.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    progress.Complete(bytesTransferred, succeeded: false);
                    var exitCode = EmitFailure(
                        context,
                        jsonMode,
                        options,
                        requestId,
                        localFullPath,
                        effectiveRemotePath,
                        MirrorErrorCodes.ChecksumMismatch,
                        $"Downloaded file SHA-256 mismatch (expected {totalBytes}B/{agentDone.Sha256}, actual {actualTotal}B/{computedSha256}). Target file was not modified.",
                        startedTs);
                    return new TransferAttemptOutcome(exitCode, false, false);
                }

                if (!FileTransferHelpers.TryCommitPartAtomically(localPartPath, localFullPath, options.Overwrite))
                {
                    progress.Complete(bytesTransferred, succeeded: false);
                    var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.FileExists, $"Local file '{localFullPath}' already exists. Pass --overwrite to replace it.", startedTs);
                    return new TransferAttemptOutcome(exitCode, false, false);
                }

                FileTransferHelpers.ApplyMtimeBestEffort(localFullPath, agentDone.MtimeUnixMs ?? ready.MtimeUnixMs);
                progress.Complete(bytesTransferred, succeeded: true);
                await channel.CloseGracefullyAsync(WebSocketCloseStatus.NormalClosure, "download complete", CancellationToken.None).ConfigureAwait(false);
                return new TransferAttemptOutcome(
                    EmitSuccess(
                        context,
                        jsonMode,
                        options,
                        requestId,
                        localFullPath,
                        effectiveRemotePath,
                        totalBytes,
                        bytesTransferred,
                        acceptedResumeOffset,
                        computedSha256,
                        e2eeSession is not null,
                        startedTs,
                        entryType: MirrorProtocolConstants.FileEntryTypeFile,
                        compression: MirrorProtocolConstants.FileCompressionNone,
                        filesTransferred: null,
                        wireBytesTransferred: bytesTransferred),
                    false,
                    false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                progress.Complete(bytesTransferred, succeeded: false);
                await TrySendBestEffortResetAsync(sender, channel, MirrorErrorCodes.TransferAborted, "Download cancelled by user.").ConfigureAwait(false);
                return new TransferAttemptOutcome(
                    EmitCancelled(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, totalBytes, bytesTransferred, acceptedResumeOffset, startedTs),
                    false,
                    false);
            }
            catch (TimeoutException ex)
            {
                progress.Complete(bytesTransferred, succeeded: false);
                await TrySendBestEffortResetAsync(sender, channel, MirrorErrorCodes.TransferTimeout, ex.Message).ConfigureAwait(false);
                var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.TransferTimeout, ex.Message, startedTs);
                return new TransferAttemptOutcome(exitCode, false, false);
            }
            catch (Exception ex)
            {
                progress.Complete(bytesTransferred, succeeded: false);
                var errCode = ex is MirrorProtocolException mpe ? mpe.ErrorCode : MirrorErrorCodes.TunnelDisconnected;
                var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, errCode, ex.Message, startedTs);
                return new TransferAttemptOutcome(exitCode, false, false);
            }
        }
        finally
        {
            runningHash?.Dispose();
        }
    }

    private async Task<TransferAttemptOutcome> RunDirectoryUploadTransferAsync(
        MirrorFileTransferOptions options,
        ICommandContext context,
        MirrorWebSocketFrameChannel channel,
        PrioritizedFrameSender sender,
        string requestId,
        string localFullPath,
        string effectiveRemotePath,
        DirectoryScanResult scan,
        bool useGzip,
        int chunkSize,
        int windowBytes,
        TimeSpan idleTimeout,
        MirrorE2eeSession? e2eeSession,
        bool jsonMode,
        long startedTs,
        CancellationToken cancellationToken)
    {
        var compression = useGzip ? MirrorProtocolConstants.FileCompressionGzip : MirrorProtocolConstants.FileCompressionNone;
        using var progress = TransferProgressReporter.Create(
            context.Streams,
            options.ProgressMode,
            MirrorProtocolConstants.FileDirectionUpload,
            scan.TotalUncompressedBytes,
            resumedFrom: 0,
            e2eeSession is not null,
            entryType: MirrorProtocolConstants.FileEntryTypeDirectory,
            fileCount: scan.FileCount,
            compression: compression);

        var sendWindow = new StreamSendWindow(windowBytes);
        using var transferCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        StreamResetPayload? remoteReset = null;
        FileDonePayload? agentFinalDone = null;
        Exception? receiveError = null;
        var agentDoneTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var receiveTask = StartUploadControlReceiveLoop(
            channel,
            sendWindow,
            transferCts,
            reset => remoteReset = reset,
            done => agentFinalDone = done,
            err => receiveError = err,
            agentDoneTcs);

        long progressBytes = 0;
        var e2eeOverhead = e2eeSession is not null ? MirrorProtocolConstants.E2eeFrameOverheadBytes : 0;
        var maxPlaintext = Math.Max(1, chunkSize - e2eeOverhead);

        try
        {
            var summary = await DirectoryArchiveStreamer
                .StreamDirectoryArchiveToChunksAsync(
                    scan,
                    useGzip,
                    maxPlaintext,
                    (chunk, isFin, ct) => SendClientChunkWithWindowAsync(sender, sendWindow, chunkSize, idleTimeout, e2eeSession, chunk, isFin, ct),
                    uncompressed =>
                    {
                        Interlocked.Exchange(ref progressBytes, uncompressed);
                        progress.Report(uncompressed);
                    },
                    transferCts.Token)
                .ConfigureAwait(false);

            await EnqueueDataWithIdleTimeoutAsync(
                sender,
                MirrorFrame.CreateJson(
                    MirrorFrameType.FileDone,
                    CallerStreamId,
                    MirrorFrameFlags.None,
                    new FileDonePayload
                    {
                        RequestId = requestId,
                        Sha256 = summary.UncompressedTarSha256,
                        BytesTransferred = summary.UncompressedTarBytes,
                        TotalBytes = summary.UncompressedTarBytes,
                        FilesTransferred = summary.FilesTransferred,
                        WireBytesTransferred = summary.WireBytesTransferred,
                    }),
                idleTimeout,
                transferCts.Token).ConfigureAwait(false);

            using var doneIdleCts = CancellationTokenSource.CreateLinkedTokenSource(transferCts.Token);
            doneIdleCts.CancelAfter(idleTimeout);
            try
            {
                await agentDoneTcs.Task.WaitAsync(doneIdleCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!transferCts.Token.IsCancellationRequested)
            {
                throw new TimeoutException($"Timed out waiting for agent FILE_DONE confirmation after {idleTimeout.TotalSeconds:0}s.");
            }

            await transferCts.CancelAsync().ConfigureAwait(false);
            await receiveTask.ConfigureAwait(false);

            if (remoteReset is not null)
            {
                progress.Complete(Interlocked.Read(ref progressBytes), succeeded: false);
                var resetCode = string.IsNullOrWhiteSpace(remoteReset.Code) ? MirrorErrorCodes.TransferAborted : remoteReset.Code;
                var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, resetCode, remoteReset.Reason, startedTs);
                return new TransferAttemptOutcome(exitCode, IsRevocationOrAuthError(resetCode), false);
            }

            if (agentFinalDone is null)
            {
                progress.Complete(Interlocked.Read(ref progressBytes), succeeded: false);
                var msg = receiveError is not null
                    ? $"Directory upload interrupted before confirmation: {receiveError.Message}"
                    : "Connection closed before receiving agent FILE_DONE confirmation.";
                var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.TunnelDisconnected, msg, startedTs);
                return new TransferAttemptOutcome(exitCode, false, false);
            }

            progress.Complete(scan.TotalUncompressedBytes, succeeded: true, filesCompleted: summary.FilesTransferred);
            var committedRemote = string.IsNullOrWhiteSpace(agentFinalDone.RemotePath) ? effectiveRemotePath : agentFinalDone.RemotePath;
            await channel.CloseGracefullyAsync(WebSocketCloseStatus.NormalClosure, "directory upload complete", CancellationToken.None).ConfigureAwait(false);
            return new TransferAttemptOutcome(
                EmitSuccess(
                    context,
                    jsonMode,
                    options,
                    requestId,
                    localFullPath,
                    committedRemote,
                    summary.UncompressedTarBytes,
                    summary.UncompressedTarBytes,
                    resumedFrom: 0,
                    summary.UncompressedTarSha256,
                    e2eeSession is not null,
                    startedTs,
                    entryType: MirrorProtocolConstants.FileEntryTypeDirectory,
                    compression: compression,
                    filesTransferred: summary.FilesTransferred,
                    wireBytesTransferred: summary.WireBytesTransferred),
                false,
                false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            progress.Complete(Interlocked.Read(ref progressBytes), succeeded: false);
            sendWindow.Abort();
            await TrySendBestEffortResetAsync(sender, channel, MirrorErrorCodes.TransferAborted, "Directory upload cancelled by user.").ConfigureAwait(false);
            await transferCts.CancelAsync().ConfigureAwait(false);
            await AwaitReceiveCleanupAsync(receiveTask).ConfigureAwait(false);
            return new TransferAttemptOutcome(
                EmitCancelled(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, scan.TotalUncompressedBytes, Interlocked.Read(ref progressBytes), 0, startedTs),
                false,
                false);
        }
        catch (OperationCanceledException) when (remoteReset is not null)
        {
            progress.Complete(Interlocked.Read(ref progressBytes), succeeded: false);
            var resetCode = string.IsNullOrWhiteSpace(remoteReset.Code) ? MirrorErrorCodes.TransferAborted : remoteReset.Code;
            var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, resetCode, remoteReset.Reason, startedTs);
            return new TransferAttemptOutcome(exitCode, IsRevocationOrAuthError(resetCode), false);
        }
        catch (TimeoutException ex)
        {
            progress.Complete(Interlocked.Read(ref progressBytes), succeeded: false);
            await TrySendBestEffortResetAsync(sender, channel, MirrorErrorCodes.TransferTimeout, ex.Message).ConfigureAwait(false);
            var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.TransferTimeout, ex.Message, startedTs);
            return new TransferAttemptOutcome(exitCode, false, false);
        }
        catch (Exception ex)
        {
            progress.Complete(Interlocked.Read(ref progressBytes), succeeded: false);
            var errCode = ex is MirrorProtocolException mpe ? mpe.ErrorCode : MirrorErrorCodes.TunnelDisconnected;
            var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, errCode, ex.Message, startedTs);
            return new TransferAttemptOutcome(exitCode, false, false);
        }
    }

    private async Task<TransferAttemptOutcome> RunSingleFileGzipUploadTransferAsync(
        MirrorFileTransferOptions options,
        ICommandContext context,
        MirrorWebSocketFrameChannel channel,
        PrioritizedFrameSender sender,
        string requestId,
        string localFullPath,
        string effectiveRemotePath,
        long totalBytes,
        long? mtimeUnixMs,
        int chunkSize,
        int windowBytes,
        TimeSpan idleTimeout,
        MirrorE2eeSession? e2eeSession,
        bool jsonMode,
        long startedTs,
        CancellationToken cancellationToken)
    {
        using var progress = TransferProgressReporter.Create(
            context.Streams,
            options.ProgressMode,
            MirrorProtocolConstants.FileDirectionUpload,
            totalBytes,
            resumedFrom: 0,
            e2eeSession is not null,
            entryType: MirrorProtocolConstants.FileEntryTypeFile,
            fileCount: null,
            compression: MirrorProtocolConstants.FileCompressionGzip);

        var sendWindow = new StreamSendWindow(windowBytes);
        using var transferCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        StreamResetPayload? remoteReset = null;
        FileDonePayload? agentFinalDone = null;
        Exception? receiveError = null;
        var agentDoneTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var receiveTask = StartUploadControlReceiveLoop(
            channel,
            sendWindow,
            transferCts,
            reset => remoteReset = reset,
            done => agentFinalDone = done,
            err => receiveError = err,
            agentDoneTcs);

        long progressBytes = 0;
        var e2eeOverhead = e2eeSession is not null ? MirrorProtocolConstants.E2eeFrameOverheadBytes : 0;
        var maxPlaintext = Math.Max(1, chunkSize - e2eeOverhead);

        try
        {
            var summary = await DirectoryArchiveStreamer
                .StreamSingleFileGzipToChunksAsync(
                    localFullPath,
                    totalBytes,
                    maxPlaintext,
                    (chunk, isFin, ct) => SendClientChunkWithWindowAsync(sender, sendWindow, chunkSize, idleTimeout, e2eeSession, chunk, isFin, ct),
                    uncompressed =>
                    {
                        Interlocked.Exchange(ref progressBytes, uncompressed);
                        progress.Report(uncompressed);
                    },
                    transferCts.Token)
                .ConfigureAwait(false);

            await EnqueueDataWithIdleTimeoutAsync(
                sender,
                MirrorFrame.CreateJson(
                    MirrorFrameType.FileDone,
                    CallerStreamId,
                    MirrorFrameFlags.None,
                    new FileDonePayload
                    {
                        RequestId = requestId,
                        Sha256 = summary.UncompressedSha256,
                        BytesTransferred = totalBytes,
                        TotalBytes = totalBytes,
                        MtimeUnixMs = mtimeUnixMs,
                        WireBytesTransferred = summary.WireBytes,
                    }),
                idleTimeout,
                transferCts.Token).ConfigureAwait(false);

            using var doneIdleCts = CancellationTokenSource.CreateLinkedTokenSource(transferCts.Token);
            doneIdleCts.CancelAfter(idleTimeout);
            try
            {
                await agentDoneTcs.Task.WaitAsync(doneIdleCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!transferCts.Token.IsCancellationRequested)
            {
                throw new TimeoutException($"Timed out waiting for agent FILE_DONE confirmation after {idleTimeout.TotalSeconds:0}s.");
            }

            await transferCts.CancelAsync().ConfigureAwait(false);
            await receiveTask.ConfigureAwait(false);

            if (remoteReset is not null)
            {
                progress.Complete(Interlocked.Read(ref progressBytes), succeeded: false);
                var resetCode = string.IsNullOrWhiteSpace(remoteReset.Code) ? MirrorErrorCodes.TransferAborted : remoteReset.Code;
                var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, resetCode, remoteReset.Reason, startedTs);
                return new TransferAttemptOutcome(exitCode, IsRevocationOrAuthError(resetCode), false);
            }

            if (agentFinalDone is null)
            {
                progress.Complete(Interlocked.Read(ref progressBytes), succeeded: false);
                var msg = receiveError is not null
                    ? $"Upload interrupted before commit confirmation: {receiveError.Message}"
                    : "Connection closed before receiving agent FILE_DONE confirmation.";
                var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.TunnelDisconnected, msg, startedTs);
                return new TransferAttemptOutcome(exitCode, false, false);
            }

            progress.Complete(totalBytes, succeeded: true);
            var committedRemote = string.IsNullOrWhiteSpace(agentFinalDone.RemotePath) ? effectiveRemotePath : agentFinalDone.RemotePath;
            await channel.CloseGracefullyAsync(WebSocketCloseStatus.NormalClosure, "upload complete", CancellationToken.None).ConfigureAwait(false);
            return new TransferAttemptOutcome(
                EmitSuccess(
                    context,
                    jsonMode,
                    options,
                    requestId,
                    localFullPath,
                    committedRemote,
                    totalBytes,
                    totalBytes,
                    resumedFrom: 0,
                    summary.UncompressedSha256,
                    e2eeSession is not null,
                    startedTs,
                    entryType: MirrorProtocolConstants.FileEntryTypeFile,
                    compression: MirrorProtocolConstants.FileCompressionGzip,
                    filesTransferred: null,
                    wireBytesTransferred: summary.WireBytes),
                false,
                false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            progress.Complete(Interlocked.Read(ref progressBytes), succeeded: false);
            sendWindow.Abort();
            await TrySendBestEffortResetAsync(sender, channel, MirrorErrorCodes.TransferAborted, "Upload cancelled by user.").ConfigureAwait(false);
            await transferCts.CancelAsync().ConfigureAwait(false);
            await AwaitReceiveCleanupAsync(receiveTask).ConfigureAwait(false);
            return new TransferAttemptOutcome(
                EmitCancelled(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, totalBytes, Interlocked.Read(ref progressBytes), 0, startedTs),
                false,
                false);
        }
        catch (OperationCanceledException) when (remoteReset is not null)
        {
            progress.Complete(Interlocked.Read(ref progressBytes), succeeded: false);
            var resetCode = string.IsNullOrWhiteSpace(remoteReset.Code) ? MirrorErrorCodes.TransferAborted : remoteReset.Code;
            var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, resetCode, remoteReset.Reason, startedTs);
            return new TransferAttemptOutcome(exitCode, IsRevocationOrAuthError(resetCode), false);
        }
        catch (TimeoutException ex)
        {
            progress.Complete(Interlocked.Read(ref progressBytes), succeeded: false);
            await TrySendBestEffortResetAsync(sender, channel, MirrorErrorCodes.TransferTimeout, ex.Message).ConfigureAwait(false);
            var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.TransferTimeout, ex.Message, startedTs);
            return new TransferAttemptOutcome(exitCode, false, false);
        }
        catch (Exception ex)
        {
            progress.Complete(Interlocked.Read(ref progressBytes), succeeded: false);
            var errCode = ex is MirrorProtocolException mpe ? mpe.ErrorCode : MirrorErrorCodes.TunnelDisconnected;
            var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, errCode, ex.Message, startedTs);
            return new TransferAttemptOutcome(exitCode, false, false);
        }
    }

    private async Task<TransferAttemptOutcome> RunDirectoryDownloadTransferAsync(
        MirrorFileTransferOptions options,
        ICommandContext context,
        MirrorWebSocketFrameChannel channel,
        PrioritizedFrameSender sender,
        string requestId,
        string localFullPath,
        string effectiveRemotePath,
        FileReadyPayload ready,
        bool useGzip,
        int windowBytes,
        TimeSpan idleTimeout,
        MirrorE2eeSession? e2eeSession,
        bool jsonMode,
        long startedTs,
        CancellationToken cancellationToken)
    {
        var compression = useGzip ? MirrorProtocolConstants.FileCompressionGzip : MirrorProtocolConstants.FileCompressionNone;
        var expectedUncompressedBytes = Math.Max(0L, ready.TotalUncompressedBytes ?? 0L);

        if (expectedUncompressedBytes > 0)
        {
            var freeSpaceProvider = options.FreeSpaceProvider ?? FileTransferHelpers.TryGetAvailableFreeSpace;
            var freeBytes = freeSpaceProvider(Path.GetDirectoryName(localFullPath) ?? localFullPath);
            if (freeBytes is not null && freeBytes.Value < expectedUncompressedBytes)
            {
                await TrySendBestEffortResetAsync(sender, channel, MirrorErrorCodes.InsufficientSpace, $"Insufficient local disk space: need {expectedUncompressedBytes} bytes, available {freeBytes.Value} bytes.").ConfigureAwait(false);
                var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.InsufficientSpace, $"Insufficient local disk space: need {expectedUncompressedBytes} bytes, available {freeBytes.Value} bytes.", startedTs);
                return new TransferAttemptOutcome(exitCode, false, false);
            }
        }

        using var progress = TransferProgressReporter.Create(
            context.Streams,
            options.ProgressMode,
            MirrorProtocolConstants.FileDirectionDownload,
            expectedUncompressedBytes,
            resumedFrom: 0,
            e2eeSession is not null,
            entryType: MirrorProtocolConstants.FileEntryTypeDirectory,
            fileCount: ready.FileCount,
            compression: compression);

        using var extractCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var bridge = DirectoryArchiveStreamer.CreateBridge();
        long extractedBytesProgress = 0;

        var extractTask = Task.Run(async () =>
        {
            try
            {
                await using var readStream = bridge.CreateReadStream(extractCts.Token);
                return await DirectoryArchiveStreamer
                    .ExtractDirectoryFromStreamAsync(
                        readStream,
                        localFullPath,
                        useGzip,
                        options.Overwrite,
                        maxTotalBytes: null,
                        (bytes, files) =>
                        {
                            Interlocked.Exchange(ref extractedBytesProgress, bytes);
                            progress.Report(bytes, filesCompleted: files);
                        },
                        extractCts.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                bridge.FailReader(ex);
                throw;
            }
        }, CancellationToken.None);

        var receiveWindow = new StreamReceiveWindow(Math.Max(1, windowBytes / 2));
        long wireBytesReceived = 0;

        try
        {
            var receivedFinChunk = false;
            while (!receivedFinChunk)
            {
                var maybeFrame = await ReceiveWithIdleTimeoutAsync(channel, idleTimeout, extractCts.Token).ConfigureAwait(false);
                if (maybeFrame is null)
                {
                    bridge.CompleteWriter(new IOException("Connection closed before directory download completed."));
                    await extractCts.CancelAsync().ConfigureAwait(false);
                    await AwaitIgnoringErrorAsync(extractTask).ConfigureAwait(false);
                    progress.Complete(Interlocked.Read(ref extractedBytesProgress), succeeded: false);
                    var code = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.TunnelDisconnected, "Connection closed before directory download finished.", startedTs);
                    return new TransferAttemptOutcome(code, false, false);
                }

                var frame = maybeFrame.Value;
                if (frame.Type == MirrorFrameType.StreamReset)
                {
                    bridge.CompleteWriter(new OperationCanceledException("Download reset by peer."));
                    await extractCts.CancelAsync().ConfigureAwait(false);
                    await AwaitIgnoringErrorAsync(extractTask).ConfigureAwait(false);
                    progress.Complete(Interlocked.Read(ref extractedBytesProgress), succeeded: false);
                    var reset = frame.Payload.IsEmpty
                        ? new StreamResetPayload { Code = MirrorErrorCodes.TransferAborted, Reason = "Download reset by peer." }
                        : frame.DecodeJsonPayload<StreamResetPayload>();
                    var resetCode = string.IsNullOrWhiteSpace(reset.Code) ? MirrorErrorCodes.TransferAborted : reset.Code;
                    var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, resetCode, reset.Reason, startedTs);
                    return new TransferAttemptOutcome(exitCode, IsRevocationOrAuthError(resetCode), false);
                }

                if (frame.Type != MirrorFrameType.FileChunk)
                {
                    bridge.CompleteWriter(new MirrorProtocolException(MirrorErrorCodes.InvalidRequest, $"Expected FILE_CHUNK, received {frame.Type}."));
                    await extractCts.CancelAsync().ConfigureAwait(false);
                    await AwaitIgnoringErrorAsync(extractTask).ConfigureAwait(false);
                    progress.Complete(Interlocked.Read(ref extractedBytesProgress), succeeded: false);
                    var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.InvalidRequest, $"Expected FILE_CHUNK during directory download, received {frame.Type}.", startedTs);
                    return new TransferAttemptOutcome(exitCode, false, false);
                }

                ReadOnlyMemory<byte> plaintext;
                if (e2eeSession is not null)
                {
                    try
                    {
                        plaintext = e2eeSession.DecryptFrame(frame);
                    }
                    catch (MirrorProtocolException ex)
                    {
                        bridge.CompleteWriter(ex);
                        await extractCts.CancelAsync().ConfigureAwait(false);
                        await AwaitIgnoringErrorAsync(extractTask).ConfigureAwait(false);
                        progress.Complete(Interlocked.Read(ref extractedBytesProgress), succeeded: false);
                        await TrySendBestEffortResetAsync(sender, channel, MirrorErrorCodes.E2eeHandshakeFailed, ex.Message).ConfigureAwait(false);
                        var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.E2eeHandshakeFailed, ex.Message, startedTs);
                        return new TransferAttemptOutcome(exitCode, false, false);
                    }
                }
                else
                {
                    plaintext = frame.Payload;
                }

                if (!plaintext.IsEmpty)
                {
                    wireBytesReceived += plaintext.Length;
                    await bridge.WriteChunkAsync(plaintext.ToArray(), extractCts.Token).ConfigureAwait(false);
                }

                var delta = receiveWindow.RecordConsumed(frame.Payload.Length);
                if (delta > 0)
                {
                    sender.TryEnqueueControl(MirrorFrame.CreateJson(
                        MirrorFrameType.StreamWindow,
                        CallerStreamId,
                        MirrorFrameFlags.None,
                        new StreamWindowPayload { DeltaBytes = delta }));
                }

                if (frame.IsFin)
                {
                    receivedFinChunk = true;
                }
            }

            bridge.CompleteWriter();
            var extractSummary = await extractTask.ConfigureAwait(false);

            var maybeDone = await ReceiveWithIdleTimeoutAsync(channel, idleTimeout, cancellationToken).ConfigureAwait(false);
            if (maybeDone is null)
            {
                progress.Complete(extractSummary.ExtractedFileBytes, succeeded: false);
                var code = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.TunnelDisconnected, "Connection closed before receiving FILE_DONE summary.", startedTs);
                return new TransferAttemptOutcome(code, false, false);
            }

            if (maybeDone.Value.Type == MirrorFrameType.StreamReset)
            {
                progress.Complete(extractSummary.ExtractedFileBytes, succeeded: false);
                var reset = maybeDone.Value.Payload.IsEmpty
                    ? new StreamResetPayload { Code = MirrorErrorCodes.TransferAborted, Reason = "Download reset before completion." }
                    : maybeDone.Value.DecodeJsonPayload<StreamResetPayload>();
                var resetCode = string.IsNullOrWhiteSpace(reset.Code) ? MirrorErrorCodes.TransferAborted : reset.Code;
                var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, resetCode, reset.Reason, startedTs);
                return new TransferAttemptOutcome(exitCode, IsRevocationOrAuthError(resetCode), false);
            }

            if (maybeDone.Value.Type != MirrorFrameType.FileDone)
            {
                progress.Complete(extractSummary.ExtractedFileBytes, succeeded: false);
                var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.InvalidRequest, $"Expected FILE_DONE after final FILE_CHUNK, received {maybeDone.Value.Type}.", startedTs);
                return new TransferAttemptOutcome(exitCode, false, false);
            }

            var agentDone = maybeDone.Value.DecodeJsonPayload<FileDonePayload>();
            if (!string.Equals(extractSummary.UncompressedTarSha256, agentDone.Sha256?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                progress.Complete(extractSummary.ExtractedFileBytes, succeeded: false);
                var exitCode = EmitFailure(
                    context,
                    jsonMode,
                    options,
                    requestId,
                    localFullPath,
                    effectiveRemotePath,
                    MirrorErrorCodes.ChecksumMismatch,
                    $"Downloaded directory archive SHA-256 mismatch (expected {agentDone.Sha256}, actual {extractSummary.UncompressedTarSha256}).",
                    startedTs);
                return new TransferAttemptOutcome(exitCode, false, false);
            }

            progress.Complete(extractSummary.ExtractedFileBytes, succeeded: true, filesCompleted: extractSummary.FilesTransferred);
            await channel.CloseGracefullyAsync(WebSocketCloseStatus.NormalClosure, "directory download complete", CancellationToken.None).ConfigureAwait(false);
            return new TransferAttemptOutcome(
                EmitSuccess(
                    context,
                    jsonMode,
                    options,
                    requestId,
                    localFullPath,
                    effectiveRemotePath,
                    extractSummary.UncompressedTarBytes,
                    extractSummary.UncompressedTarBytes,
                    resumedFrom: 0,
                    extractSummary.UncompressedTarSha256,
                    e2eeSession is not null,
                    startedTs,
                    entryType: MirrorProtocolConstants.FileEntryTypeDirectory,
                    compression: compression,
                    filesTransferred: extractSummary.FilesTransferred,
                    wireBytesTransferred: wireBytesReceived),
                false,
                false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            bridge.CompleteWriter();
            await extractCts.CancelAsync().ConfigureAwait(false);
            await AwaitIgnoringErrorAsync(extractTask).ConfigureAwait(false);
            progress.Complete(Interlocked.Read(ref extractedBytesProgress), succeeded: false);
            await TrySendBestEffortResetAsync(sender, channel, MirrorErrorCodes.TransferAborted, "Directory download cancelled by user.").ConfigureAwait(false);
            return new TransferAttemptOutcome(
                EmitCancelled(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, expectedUncompressedBytes, Interlocked.Read(ref extractedBytesProgress), 0, startedTs),
                false,
                false);
        }
        catch (TimeoutException ex)
        {
            bridge.CompleteWriter(ex);
            await extractCts.CancelAsync().ConfigureAwait(false);
            await AwaitIgnoringErrorAsync(extractTask).ConfigureAwait(false);
            progress.Complete(Interlocked.Read(ref extractedBytesProgress), succeeded: false);
            await TrySendBestEffortResetAsync(sender, channel, MirrorErrorCodes.TransferTimeout, ex.Message).ConfigureAwait(false);
            var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.TransferTimeout, ex.Message, startedTs);
            return new TransferAttemptOutcome(exitCode, false, false);
        }
        catch (MirrorProtocolException ex)
        {
            bridge.CompleteWriter(ex);
            await extractCts.CancelAsync().ConfigureAwait(false);
            await AwaitIgnoringErrorAsync(extractTask).ConfigureAwait(false);
            progress.Complete(Interlocked.Read(ref extractedBytesProgress), succeeded: false);
            await TrySendBestEffortResetAsync(sender, channel, ex.ErrorCode, ex.Message).ConfigureAwait(false);
            var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, ex.ErrorCode, ex.Message, startedTs);
            return new TransferAttemptOutcome(exitCode, false, false);
        }
        catch (Exception ex)
        {
            bridge.CompleteWriter(ex);
            await extractCts.CancelAsync().ConfigureAwait(false);
            await AwaitIgnoringErrorAsync(extractTask).ConfigureAwait(false);
            progress.Complete(Interlocked.Read(ref extractedBytesProgress), succeeded: false);
            var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.TunnelDisconnected, ex.Message, startedTs);
            return new TransferAttemptOutcome(exitCode, false, false);
        }
    }

    private async Task<TransferAttemptOutcome> RunSingleFileGzipDownloadTransferAsync(
        MirrorFileTransferOptions options,
        ICommandContext context,
        MirrorWebSocketFrameChannel channel,
        PrioritizedFrameSender sender,
        string requestId,
        string localFullPath,
        string localPartPath,
        string effectiveRemotePath,
        FileReadyPayload ready,
        int windowBytes,
        TimeSpan idleTimeout,
        MirrorE2eeSession? e2eeSession,
        bool jsonMode,
        long startedTs,
        CancellationToken cancellationToken)
    {
        var totalBytes = Math.Max(0L, ready.FileSize);

        var parentDir = Path.GetDirectoryName(localFullPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            Directory.CreateDirectory(parentDir);
        }

        var freeSpaceProvider = options.FreeSpaceProvider ?? FileTransferHelpers.TryGetAvailableFreeSpace;
        var freeBytes = freeSpaceProvider(parentDir ?? localFullPath);
        if (freeBytes is not null && freeBytes.Value < totalBytes)
        {
            await TrySendBestEffortResetAsync(sender, channel, MirrorErrorCodes.InsufficientSpace, $"Insufficient local disk space: need {totalBytes} bytes, available {freeBytes.Value} bytes.").ConfigureAwait(false);
            var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.InsufficientSpace, $"Insufficient local disk space: need {totalBytes} bytes, available {freeBytes.Value} bytes.", startedTs);
            return new TransferAttemptOutcome(exitCode, false, false);
        }

        using var progress = TransferProgressReporter.Create(
            context.Streams,
            options.ProgressMode,
            MirrorProtocolConstants.FileDirectionDownload,
            totalBytes,
            resumedFrom: 0,
            e2eeSession is not null,
            entryType: MirrorProtocolConstants.FileEntryTypeFile,
            fileCount: null,
            compression: MirrorProtocolConstants.FileCompressionGzip);

        using var decompressCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var bridge = DirectoryArchiveStreamer.CreateBridge();
        long decompressedProgress = 0;
        var committed = false;

        var decompressTask = Task.Run(async () =>
        {
            try
            {
                await using var readStream = bridge.CreateReadStream(decompressCts.Token);
                return await DirectoryArchiveStreamer
                    .DecompressSingleFileFromStreamAsync(
                        readStream,
                        localPartPath,
                        totalBytes,
                        bytes =>
                        {
                            Interlocked.Exchange(ref decompressedProgress, bytes);
                            progress.Report(bytes);
                        },
                        decompressCts.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                bridge.FailReader(ex);
                throw;
            }
        }, CancellationToken.None);

        var receiveWindow = new StreamReceiveWindow(Math.Max(1, windowBytes / 2));
        long wireBytesReceived = 0;

        try
        {
            var receivedFinChunk = false;
            while (!receivedFinChunk)
            {
                var maybeFrame = await ReceiveWithIdleTimeoutAsync(channel, idleTimeout, decompressCts.Token).ConfigureAwait(false);
                if (maybeFrame is null)
                {
                    bridge.CompleteWriter(new IOException("Connection closed before compressed download finished."));
                    await decompressCts.CancelAsync().ConfigureAwait(false);
                    await AwaitIgnoringErrorAsync(decompressTask).ConfigureAwait(false);
                    progress.Complete(Interlocked.Read(ref decompressedProgress), succeeded: false);
                    var code = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.TunnelDisconnected, "Connection closed before download finished.", startedTs);
                    return new TransferAttemptOutcome(code, false, false);
                }

                var frame = maybeFrame.Value;
                if (frame.Type == MirrorFrameType.StreamReset)
                {
                    bridge.CompleteWriter(new OperationCanceledException("Download reset by peer."));
                    await decompressCts.CancelAsync().ConfigureAwait(false);
                    await AwaitIgnoringErrorAsync(decompressTask).ConfigureAwait(false);
                    progress.Complete(Interlocked.Read(ref decompressedProgress), succeeded: false);
                    var reset = frame.Payload.IsEmpty
                        ? new StreamResetPayload { Code = MirrorErrorCodes.TransferAborted, Reason = "Download reset by peer." }
                        : frame.DecodeJsonPayload<StreamResetPayload>();
                    var resetCode = string.IsNullOrWhiteSpace(reset.Code) ? MirrorErrorCodes.TransferAborted : reset.Code;
                    var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, resetCode, reset.Reason, startedTs);
                    return new TransferAttemptOutcome(exitCode, IsRevocationOrAuthError(resetCode), false);
                }

                if (frame.Type != MirrorFrameType.FileChunk)
                {
                    bridge.CompleteWriter(new MirrorProtocolException(MirrorErrorCodes.InvalidRequest, $"Expected FILE_CHUNK, received {frame.Type}."));
                    await decompressCts.CancelAsync().ConfigureAwait(false);
                    await AwaitIgnoringErrorAsync(decompressTask).ConfigureAwait(false);
                    progress.Complete(Interlocked.Read(ref decompressedProgress), succeeded: false);
                    var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.InvalidRequest, $"Expected FILE_CHUNK during download, received {frame.Type}.", startedTs);
                    return new TransferAttemptOutcome(exitCode, false, false);
                }

                ReadOnlyMemory<byte> plaintext;
                if (e2eeSession is not null)
                {
                    try
                    {
                        plaintext = e2eeSession.DecryptFrame(frame);
                    }
                    catch (MirrorProtocolException ex)
                    {
                        bridge.CompleteWriter(ex);
                        await decompressCts.CancelAsync().ConfigureAwait(false);
                        await AwaitIgnoringErrorAsync(decompressTask).ConfigureAwait(false);
                        progress.Complete(Interlocked.Read(ref decompressedProgress), succeeded: false);
                        await TrySendBestEffortResetAsync(sender, channel, MirrorErrorCodes.E2eeHandshakeFailed, ex.Message).ConfigureAwait(false);
                        var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.E2eeHandshakeFailed, ex.Message, startedTs);
                        return new TransferAttemptOutcome(exitCode, false, false);
                    }
                }
                else
                {
                    plaintext = frame.Payload;
                }

                if (!plaintext.IsEmpty)
                {
                    wireBytesReceived += plaintext.Length;
                    await bridge.WriteChunkAsync(plaintext.ToArray(), decompressCts.Token).ConfigureAwait(false);
                }

                var delta = receiveWindow.RecordConsumed(frame.Payload.Length);
                if (delta > 0)
                {
                    sender.TryEnqueueControl(MirrorFrame.CreateJson(
                        MirrorFrameType.StreamWindow,
                        CallerStreamId,
                        MirrorFrameFlags.None,
                        new StreamWindowPayload { DeltaBytes = delta }));
                }

                if (frame.IsFin)
                {
                    receivedFinChunk = true;
                }
            }

            bridge.CompleteWriter();
            var decompressed = await decompressTask.ConfigureAwait(false);

            var maybeDone = await ReceiveWithIdleTimeoutAsync(channel, idleTimeout, cancellationToken).ConfigureAwait(false);
            if (maybeDone is null)
            {
                progress.Complete(decompressed.UncompressedBytes, succeeded: false);
                var code = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.TunnelDisconnected, "Connection closed before receiving FILE_DONE summary.", startedTs);
                return new TransferAttemptOutcome(code, false, false);
            }

            if (maybeDone.Value.Type == MirrorFrameType.StreamReset)
            {
                progress.Complete(decompressed.UncompressedBytes, succeeded: false);
                var reset = maybeDone.Value.Payload.IsEmpty
                    ? new StreamResetPayload { Code = MirrorErrorCodes.TransferAborted, Reason = "Download reset before completion." }
                    : maybeDone.Value.DecodeJsonPayload<StreamResetPayload>();
                var resetCode = string.IsNullOrWhiteSpace(reset.Code) ? MirrorErrorCodes.TransferAborted : reset.Code;
                var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, resetCode, reset.Reason, startedTs);
                return new TransferAttemptOutcome(exitCode, IsRevocationOrAuthError(resetCode), false);
            }

            if (maybeDone.Value.Type != MirrorFrameType.FileDone)
            {
                progress.Complete(decompressed.UncompressedBytes, succeeded: false);
                var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.InvalidRequest, $"Expected FILE_DONE after final FILE_CHUNK, received {maybeDone.Value.Type}.", startedTs);
                return new TransferAttemptOutcome(exitCode, false, false);
            }

            var agentDone = maybeDone.Value.DecodeJsonPayload<FileDonePayload>();
            if (decompressed.UncompressedBytes != totalBytes ||
                agentDone.TotalBytes != totalBytes ||
                !string.Equals(decompressed.UncompressedSha256, agentDone.Sha256?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                progress.Complete(decompressed.UncompressedBytes, succeeded: false);
                var exitCode = EmitFailure(
                    context,
                    jsonMode,
                    options,
                    requestId,
                    localFullPath,
                    effectiveRemotePath,
                    MirrorErrorCodes.ChecksumMismatch,
                    $"Downloaded gzip file SHA-256 mismatch (expected {totalBytes}B/{agentDone.Sha256}, actual {decompressed.UncompressedBytes}B/{decompressed.UncompressedSha256}). Target file was not modified.",
                    startedTs);
                return new TransferAttemptOutcome(exitCode, false, false);
            }

            if (!FileTransferHelpers.TryCommitPartAtomically(localPartPath, localFullPath, options.Overwrite))
            {
                progress.Complete(decompressed.UncompressedBytes, succeeded: false);
                var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.FileExists, $"Local file '{localFullPath}' already exists. Pass --overwrite to replace it.", startedTs);
                return new TransferAttemptOutcome(exitCode, false, false);
            }

            committed = true;
            FileTransferHelpers.ApplyMtimeBestEffort(localFullPath, agentDone.MtimeUnixMs ?? ready.MtimeUnixMs);
            progress.Complete(totalBytes, succeeded: true);
            await channel.CloseGracefullyAsync(WebSocketCloseStatus.NormalClosure, "download complete", CancellationToken.None).ConfigureAwait(false);
            return new TransferAttemptOutcome(
                EmitSuccess(
                    context,
                    jsonMode,
                    options,
                    requestId,
                    localFullPath,
                    effectiveRemotePath,
                    totalBytes,
                    totalBytes,
                    resumedFrom: 0,
                    decompressed.UncompressedSha256,
                    e2eeSession is not null,
                    startedTs,
                    entryType: MirrorProtocolConstants.FileEntryTypeFile,
                    compression: MirrorProtocolConstants.FileCompressionGzip,
                    filesTransferred: null,
                    wireBytesTransferred: wireBytesReceived),
                false,
                false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            bridge.CompleteWriter();
            await decompressCts.CancelAsync().ConfigureAwait(false);
            await AwaitIgnoringErrorAsync(decompressTask).ConfigureAwait(false);
            progress.Complete(Interlocked.Read(ref decompressedProgress), succeeded: false);
            await TrySendBestEffortResetAsync(sender, channel, MirrorErrorCodes.TransferAborted, "Download cancelled by user.").ConfigureAwait(false);
            return new TransferAttemptOutcome(
                EmitCancelled(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, totalBytes, Interlocked.Read(ref decompressedProgress), 0, startedTs),
                false,
                false);
        }
        catch (TimeoutException ex)
        {
            bridge.CompleteWriter(ex);
            await decompressCts.CancelAsync().ConfigureAwait(false);
            await AwaitIgnoringErrorAsync(decompressTask).ConfigureAwait(false);
            progress.Complete(Interlocked.Read(ref decompressedProgress), succeeded: false);
            await TrySendBestEffortResetAsync(sender, channel, MirrorErrorCodes.TransferTimeout, ex.Message).ConfigureAwait(false);
            var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.TransferTimeout, ex.Message, startedTs);
            return new TransferAttemptOutcome(exitCode, false, false);
        }
        catch (MirrorProtocolException ex)
        {
            bridge.CompleteWriter(ex);
            await decompressCts.CancelAsync().ConfigureAwait(false);
            await AwaitIgnoringErrorAsync(decompressTask).ConfigureAwait(false);
            progress.Complete(Interlocked.Read(ref decompressedProgress), succeeded: false);
            await TrySendBestEffortResetAsync(sender, channel, ex.ErrorCode, ex.Message).ConfigureAwait(false);
            var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, ex.ErrorCode, ex.Message, startedTs);
            return new TransferAttemptOutcome(exitCode, false, false);
        }
        catch (Exception ex)
        {
            bridge.CompleteWriter(ex);
            await decompressCts.CancelAsync().ConfigureAwait(false);
            await AwaitIgnoringErrorAsync(decompressTask).ConfigureAwait(false);
            progress.Complete(Interlocked.Read(ref decompressedProgress), succeeded: false);
            var exitCode = EmitFailure(context, jsonMode, options, requestId, localFullPath, effectiveRemotePath, MirrorErrorCodes.TunnelDisconnected, ex.Message, startedTs);
            return new TransferAttemptOutcome(exitCode, false, false);
        }
        finally
        {
            if (!committed)
            {
                TryDeleteFileBestEffort(localPartPath);
            }
        }
    }

    private static Task StartUploadControlReceiveLoop(
        MirrorWebSocketFrameChannel channel,
        StreamSendWindow sendWindow,
        CancellationTokenSource transferCts,
        Action<StreamResetPayload> onReset,
        Action<FileDonePayload> onDone,
        Action<Exception> onError,
        TaskCompletionSource<bool> agentDoneTcs)
    {
        return Task.Run(async () =>
        {
            try
            {
                while (!transferCts.Token.IsCancellationRequested)
                {
                    var frame = await channel.ReceiveFrameAsync(transferCts.Token).ConfigureAwait(false);
                    if (frame is null)
                    {
                        break;
                    }

                    if (frame.Value.Type == MirrorFrameType.StreamWindow)
                    {
                        var win = frame.Value.DecodeJsonPayload<StreamWindowPayload>();
                        sendWindow.AddCredit(win.DeltaBytes);
                    }
                    else if (frame.Value.Type == MirrorFrameType.StreamReset)
                    {
                        var reset = frame.Value.Payload.IsEmpty
                            ? new StreamResetPayload { Code = MirrorErrorCodes.TransferAborted, Reason = "Upload reset by peer." }
                            : frame.Value.DecodeJsonPayload<StreamResetPayload>();
                        onReset(reset);
                        sendWindow.Abort();
                        await transferCts.CancelAsync().ConfigureAwait(false);
                        agentDoneTcs.TrySetResult(false);
                        break;
                    }
                    else if (frame.Value.Type == MirrorFrameType.FileDone)
                    {
                        onDone(frame.Value.DecodeJsonPayload<FileDonePayload>());
                        agentDoneTcs.TrySetResult(true);
                        break;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Expected on completion/cancel.
            }
            catch (Exception ex)
            {
                onError(ex);
                sendWindow.Abort();
            }
            finally
            {
                agentDoneTcs.TrySetResult(false);
            }
        }, CancellationToken.None);
    }

    private static async ValueTask SendClientChunkWithWindowAsync(
        PrioritizedFrameSender sender,
        StreamSendWindow sendWindow,
        int chunkSize,
        TimeSpan idleTimeout,
        MirrorE2eeSession? e2eeSession,
        ReadOnlyMemory<byte> chunk,
        bool isFin,
        CancellationToken cancellationToken)
    {
        var e2eeOverhead = e2eeSession is not null ? MirrorProtocolConstants.E2eeFrameOverheadBytes : 0;

        if (chunk.IsEmpty)
        {
            if (!isFin)
            {
                return;
            }

            if (e2eeSession is not null)
            {
                await AcquireSendWindowWithIdleTimeoutAsync(sendWindow, idleTimeout, e2eeOverhead, e2eeOverhead, cancellationToken).ConfigureAwait(false);
                var emptyFin = e2eeSession.EncryptFrame(MirrorFrameType.FileChunk, CallerStreamId, ReadOnlySpan<byte>.Empty, fin: true);
                await EnqueueDataWithIdleTimeoutAsync(sender, emptyFin, idleTimeout, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await EnqueueDataWithIdleTimeoutAsync(
                    sender,
                    MirrorFrame.CreateBinary(MirrorFrameType.FileChunk, CallerStreamId, ReadOnlyMemory<byte>.Empty, fin: true),
                    idleTimeout,
                    cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        var offset = 0;
        while (offset < chunk.Length)
        {
            var remaining = chunk.Length - offset;
            var minWire = e2eeOverhead + 1;
            var maxWire = Math.Min(chunkSize, remaining + e2eeOverhead);
            var grantedWire = await AcquireSendWindowWithIdleTimeoutAsync(sendWindow, idleTimeout, minWire, maxWire, cancellationToken).ConfigureAwait(false);
            var toSend = Math.Min(remaining, grantedWire - e2eeOverhead);
            var slice = chunk.Slice(offset, toSend);
            offset += toSend;
            var frameIsFin = isFin && offset == chunk.Length;

            MirrorFrame frame;
            if (e2eeSession is not null)
            {
                frame = e2eeSession.EncryptFrame(MirrorFrameType.FileChunk, CallerStreamId, slice.Span, frameIsFin);
            }
            else
            {
                frame = MirrorFrame.CreateBinary(MirrorFrameType.FileChunk, CallerStreamId, slice.ToArray(), frameIsFin);
            }

            await EnqueueDataWithIdleTimeoutAsync(sender, frame, idleTimeout, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task AwaitReceiveCleanupAsync(Task receiveTask)
    {
        try
        {
            await receiveTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private static async Task AwaitIgnoringErrorAsync(Task task)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private static void TryDeleteFileBestEffort(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private async Task<DeviceTokenAcquireResult> AuthenticateDeviceAsync(
        MirrorFileTransferOptions options,
        ICommandContext context,
        string cacheKey,
        string requestId,
        string localFullPath,
        bool jsonMode,
        long startedTs,
        CancellationToken cancellationToken)
    {
        if (_relayHttpClient is null)
        {
            var code = EmitFailure(context, jsonMode, options, requestId, localFullPath, options.RemotePath, MirrorErrorCodes.InternalError, "Relay HTTP client is not configured for device authentication.", startedTs);
            return new DeviceTokenAcquireResult(false, null, code);
        }

        if (string.IsNullOrWhiteSpace(options.ClientDeviceId) || string.IsNullOrWhiteSpace(options.DevicePrivateKeySeed))
        {
            var code = EmitFailure(context, jsonMode, options, requestId, localFullPath, options.RemotePath, MirrorErrorCodes.DeviceNotTrusted, "Local device identity or private key is missing. Run 'dotrack mirror device init' and 'dotrack mirror pair'.", startedTs);
            return new DeviceTokenAcquireResult(false, null, code);
        }

        try
        {
            var challenge = await _relayHttpClient
                .RequestDeviceAuthChallengeAsync(
                    options.RelayBaseUri,
                    new DeviceAuthChallengeRequest
                    {
                        AgentId = options.TargetAgentId,
                        ClientDeviceId = options.ClientDeviceId,
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            var canonical = Ed25519DeviceCrypto.BuildDeviceAuthMessage(
                options.TargetAgentId,
                options.ClientDeviceId,
                challenge.ChallengeId,
                challenge.Nonce);
            var signature = Ed25519DeviceCrypto.SignBase64Url(options.DevicePrivateKeySeed, canonical);

            var exchanged = await _relayHttpClient
                .ExchangeDeviceAuthAsync(
                    options.RelayBaseUri,
                    new DeviceAuthExchangeRequest
                    {
                        AgentId = options.TargetAgentId,
                        ChallengeId = challenge.ChallengeId,
                        ClientDeviceId = options.ClientDeviceId,
                        Signature = signature,
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(exchanged.DeviceToken))
            {
                var code = EmitFailure(context, jsonMode, options, requestId, localFullPath, options.RemotePath, MirrorErrorCodes.InvalidDeviceAuth, "Relay returned an empty device authentication token.", startedTs);
                return new DeviceTokenAcquireResult(false, null, code);
            }

            try
            {
                context.Secrets.SetSecret(
                    MirrorProtocolConstants.SecretStoreScope,
                    cacheKey,
                    exchanged.DeviceToken,
                    new SecretStoreOptions { AllowClearTextFallback = options.AllowCleartextSecretFallback });
            }
            catch (SecretStoreException)
            {
                // Proceed with in-memory token even if caching fails.
            }

            return new DeviceTokenAcquireResult(true, exchanged.DeviceToken, ExitCodes.Success);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new DeviceTokenAcquireResult(false, null, EmitCancelled(context, jsonMode, options, requestId, localFullPath, options.RemotePath, 0, 0, 0, startedTs));
        }
        catch (RelayRequestException ex)
        {
            if (IsRevocationOrAuthError(ex.ErrorCode))
            {
                TryDeleteCachedToken(context.Secrets, cacheKey);
            }

            var code = EmitFailure(context, jsonMode, options, requestId, localFullPath, options.RemotePath, ex.ErrorCode, ex.Message, startedTs);
            return new DeviceTokenAcquireResult(false, null, code);
        }
    }

    private static async Task<MirrorFrame?> ReceiveWithIdleTimeoutAsync(
        MirrorWebSocketFrameChannel channel,
        TimeSpan idleTimeout,
        CancellationToken cancellationToken)
    {
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        idleCts.CancelAfter(idleTimeout);
        try
        {
            return await channel.ReceiveFrameAsync(idleCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Transfer idle timeout after {idleTimeout.TotalSeconds:0}s.");
        }
    }

    private static async ValueTask<int> AcquireSendWindowWithIdleTimeoutAsync(
        StreamSendWindow sendWindow,
        TimeSpan idleTimeout,
        int minBytes,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        idleCts.CancelAfter(idleTimeout);
        try
        {
            return await sendWindow.AcquireAtLeastAsync(minBytes, maxBytes, idleCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Upload send-window idle timeout after {idleTimeout.TotalSeconds:0}s.");
        }
    }

    private static async ValueTask EnqueueDataWithIdleTimeoutAsync(
        PrioritizedFrameSender sender,
        MirrorFrame frame,
        TimeSpan idleTimeout,
        CancellationToken cancellationToken)
    {
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        idleCts.CancelAfter(idleTimeout);
        try
        {
            await sender.EnqueueDataAsync(frame, idleCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Upload outbound queue idle timeout after {idleTimeout.TotalSeconds:0}s.");
        }
    }

    private static async Task<int> ReadUpToAsync(Stream stream, Memory<byte> destination, CancellationToken cancellationToken)
    {
        var total = 0;
        while (total < destination.Length)
        {
            var read = await stream.ReadAsync(destination[total..], cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }

    private static async Task TrySendBestEffortResetAsync(
        PrioritizedFrameSender sender,
        MirrorWebSocketFrameChannel channel,
        string code,
        string reason)
    {
        var resetFrame = MirrorFrame.CreateJson(
            MirrorFrameType.StreamReset,
            CallerStreamId,
            MirrorFrameFlags.Fin,
            new StreamResetPayload { Code = code, Reason = reason });

        try
        {
            sender.TryEnqueueControl(resetFrame);
            using var drainCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            await sender.CompleteAndDrainAsync(drainCts.Token).ConfigureAwait(false);
        }
        catch
        {
            try
            {
                using var directCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
                await channel.SendFrameAsync(resetFrame, directCts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort.
            }
        }
    }

    private static int EmitSuccess(
        ICommandContext context,
        bool jsonMode,
        MirrorFileTransferOptions options,
        string requestId,
        string localFullPath,
        string remotePath,
        long totalBytes,
        long bytesTransferred,
        long resumedFrom,
        string sha256,
        bool e2ee,
        long startedTs,
        string? entryType = null,
        string? compression = null,
        int? filesTransferred = null,
        long? wireBytesTransferred = null)
    {
        var durationMs = ElapsedMs(startedTs);
        var avgBps = durationMs > 0 ? bytesTransferred * 1000.0 / durationMs : bytesTransferred;

        if (jsonMode)
        {
            context.Output.WriteJson(new MirrorFileTransferJsonResult
            {
                TransportOk = true,
                AgentId = options.TargetAgentId,
                RequestId = requestId,
                Direction = options.Direction,
                LocalPath = localFullPath,
                RemotePath = remotePath,
                TotalBytes = totalBytes,
                BytesTransferred = bytesTransferred,
                ResumedFrom = resumedFrom,
                Sha256 = sha256,
                EntryType = entryType,
                Compression = compression,
                FilesTransferred = filesTransferred,
                WireBytesTransferred = wireBytesTransferred,
                E2ee = e2ee,
                DurationMs = durationMs,
                AverageBytesPerSec = Math.Round(avgBps, 2),
            });
        }
        else
        {
            var arrow = options.Direction == MirrorProtocolConstants.FileDirectionUpload
                ? $"{localFullPath} -> {options.TargetAgentId}:{remotePath}"
                : $"{options.TargetAgentId}:{remotePath} -> {localFullPath}";
            var filesTag = filesTransferred is not null ? $", {filesTransferred.Value} files" : string.Empty;
            var resumeTag = resumedFrom > 0 ? $", resumedFrom={FileTransferHelpers.FormatBytes(resumedFrom)}" : string.Empty;
            var compressTag = string.Equals(compression, MirrorProtocolConstants.FileCompressionGzip, StringComparison.Ordinal) && wireBytesTransferred is not null
                ? $", gzip wire={FileTransferHelpers.FormatBytes(wireBytesTransferred.Value)}"
                : string.Empty;
            var e2eeTag = e2ee ? ", E2EE" : string.Empty;
            var shaPrefix = sha256.Length >= 16 ? sha256[..16] : sha256;
            context.Output.WriteResultLine(
                $"{options.Direction} complete: {arrow} ({FileTransferHelpers.FormatBytes(totalBytes)}{filesTag}{resumeTag}{compressTag}, avg={FileTransferHelpers.FormatBytes(avgBps)}/s, sha256={shaPrefix}…{e2eeTag})");
        }

        return ExitCodes.Success;
    }

    private static int EmitFailure(
        ICommandContext context,
        bool jsonMode,
        MirrorFileTransferOptions options,
        string requestId,
        string localFullPath,
        string remotePath,
        string errorCode,
        string errorMessage,
        long startedTs)
    {
        var formatted = MirrorErrorCodes.FormatTargetErrorMessage(errorCode, errorMessage, options.TargetAgentId);
        context.Output.WriteError($"[mirror:{errorCode}] {formatted}");
        if (jsonMode)
        {
            context.Output.WriteJson(new MirrorFileTransferJsonResult
            {
                TransportOk = false,
                AgentId = options.TargetAgentId,
                RequestId = requestId,
                Direction = options.Direction,
                LocalPath = localFullPath,
                RemotePath = remotePath,
                E2ee = options.UseE2ee,
                DurationMs = ElapsedMs(startedTs),
                ErrorCode = errorCode,
                ErrorMessage = formatted,
            });
        }

        return MirrorProtocolConstants.ExitCodeTransportError;
    }

    private static int EmitCancelled(
        ICommandContext context,
        bool jsonMode,
        MirrorFileTransferOptions options,
        string requestId,
        string localFullPath,
        string remotePath,
        long totalBytes,
        long bytesTransferred,
        long resumedFrom,
        long startedTs)
    {
        const string message = "File transfer cancelled by user (partial .part file preserved for resume).";
        context.Output.WriteError($"[mirror:cancelled] {message}");
        if (jsonMode)
        {
            context.Output.WriteJson(new MirrorFileTransferJsonResult
            {
                TransportOk = false,
                AgentId = options.TargetAgentId,
                RequestId = requestId,
                Direction = options.Direction,
                LocalPath = localFullPath,
                RemotePath = remotePath,
                TotalBytes = totalBytes,
                BytesTransferred = bytesTransferred,
                ResumedFrom = resumedFrom,
                E2ee = options.UseE2ee,
                DurationMs = ElapsedMs(startedTs),
                Cancelled = true,
                ErrorCode = MirrorErrorCodes.TransferAborted,
                ErrorMessage = message,
            });
        }

        return ExitCodes.Cancelled;
    }

    private static bool IsRetryableDeviceAuthError(string code) =>
        string.Equals(code, MirrorErrorCodes.DeviceTokenExpired, StringComparison.Ordinal) ||
        string.Equals(code, MirrorErrorCodes.CallerAuthFailed, StringComparison.Ordinal) ||
        string.Equals(code, MirrorErrorCodes.InvalidDeviceAuth, StringComparison.Ordinal);

    private static bool IsRevocationOrAuthError(string code) =>
        string.Equals(code, MirrorErrorCodes.DeviceRevoked, StringComparison.Ordinal) ||
        string.Equals(code, MirrorErrorCodes.DeviceNotTrusted, StringComparison.Ordinal) ||
        IsRetryableDeviceAuthError(code);

    private static void TryDeleteCachedToken(ISecretStore secretStore, string cacheKey)
    {
        try
        {
            secretStore.DeleteSecret(MirrorProtocolConstants.SecretStoreScope, cacheKey);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private static long ElapsedMs(long startedTimestamp) =>
        Math.Max(0L, (long)Math.Round(Stopwatch.GetElapsedTime(startedTimestamp).TotalMilliseconds));

    private sealed record DeviceTokenAcquireResult(bool Success, string? DeviceToken, int FailureExitCode);

    private sealed record TransferAttemptOutcome(int ExitCode, bool ShouldClearCachedToken, bool ShouldRefreshAndRetry);
}
