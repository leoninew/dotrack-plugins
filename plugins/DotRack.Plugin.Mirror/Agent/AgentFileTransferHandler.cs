using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Threading.Channels;
using DotRack.Plugin.Mirror.Policy;
using DotRack.Plugin.Mirror.Protocol;
using DotRack.Plugin.Mirror.Security;
using DotRack.Plugin.Mirror.Transfer;

namespace DotRack.Plugin.Mirror.Agent;

/// <summary>
/// Agent-side Stage 5 single-file chunked transfer handler supporting <c>FILE_OPEN (30)</c>,
/// <c>FILE_READY (31)</c>, <c>FILE_CHUNK (32)</c>, and <c>FILE_DONE (33)</c> with authorization,
/// path/symlink policy enforcement, disk-space checks, <c>.part</c> prefix-verified resume,
/// sliding-window backpressure, idle timeout, E2EE, audit logging, and live grant revocation.
/// </summary>
public sealed class AgentFileTransferHandler : IAsyncDisposable
{
    private readonly AgentExecutionOptions _options;
    private readonly PrioritizedFrameSender _sender;
    private readonly Func<string?, string?, string?, RemoteProcessExecutor.ExecAuthOutcome> _authorizeCredentials;
    private readonly TextWriter _diagnosticWriter;
    private readonly SemaphoreSlim _concurrencyGate;
    private readonly ConcurrentDictionary<uint, ActiveFileTransfer> _transfers = new();
    private readonly CancellationTokenSource _sessionCts = new();
    private int _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="AgentFileTransferHandler"/> class.
    /// </summary>
    internal AgentFileTransferHandler(
        AgentExecutionOptions options,
        PrioritizedFrameSender sender,
        Func<string?, string?, string?, RemoteProcessExecutor.ExecAuthOutcome> authorizeCredentials,
        TextWriter diagnosticWriter)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(sender);
        ArgumentNullException.ThrowIfNull(authorizeCredentials);
        ArgumentNullException.ThrowIfNull(diagnosticWriter);

        _options = options;
        _sender = sender;
        _authorizeCredentials = authorizeCredentials;
        _diagnosticWriter = diagnosticWriter;
        _concurrencyGate = new SemaphoreSlim(Math.Max(1, options.MaxConcurrentStreams), Math.Max(1, options.MaxConcurrentStreams));
    }

    /// <summary>Gets the number of currently active file transfer streams.</summary>
    public int ActiveTransferCount => _transfers.Count;

    /// <summary>
    /// Handles an incoming <c>FILE_OPEN (30)</c> frame on <paramref name="streamId"/>.
    /// </summary>
    public void HandleFileOpen(uint streamId, FileOpenPayload open)
    {
        ArgumentNullException.ThrowIfNull(open);

        if (streamId == 0)
        {
            SendResetControl(0, MirrorErrorCodes.InvalidRequest, "FILE_OPEN requires streamId >= 1.");
            return;
        }

        if (Volatile.Read(ref _disposed) != 0 || _sessionCts.IsCancellationRequested)
        {
            SendResetControl(streamId, MirrorErrorCodes.TunnelDisconnected, "Agent session is shutting down.");
            return;
        }

        var active = new ActiveFileTransfer(streamId, _sessionCts.Token);
        if (!_transfers.TryAdd(streamId, active))
        {
            active.Dispose();
            SendResetControl(streamId, MirrorErrorCodes.InvalidRequest, $"Stream {streamId} is already active.");
            return;
        }

        active.CompletionTask = Task.Run(() => RunTransferAsync(active, open), CancellationToken.None);
    }

    /// <summary>
    /// Delivers an incoming <c>FILE_CHUNK (32)</c> or <c>FILE_DONE (33)</c> frame to the matching active file transfer stream.
    /// </summary>
    public void HandleIncomingFrame(MirrorFrame frame)
    {
        if (!_transfers.TryGetValue(frame.StreamId, out var active))
        {
            return;
        }

        var payloadCopy = frame.Payload.IsEmpty ? Array.Empty<byte>() : frame.Payload.ToArray();
        var frameCopy = new MirrorFrame(frame.Version, frame.Type, frame.StreamId, frame.Flags, payloadCopy);
        active.EnqueueInbound(frameCopy);
    }

    /// <summary>
    /// Routes a <c>STREAM_WINDOW (40)</c> credit update to an active file transfer stream if owned by this handler.
    /// </summary>
    public bool TryHandleStreamWindow(uint streamId, int deltaBytes)
    {
        if (_transfers.TryGetValue(streamId, out var active))
        {
            active.AddSendWindowCredit(deltaBytes);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Routes a <c>STREAM_RESET (41)</c> frame to an active file transfer stream if owned by this handler.
    /// </summary>
    public bool TryHandleStreamReset(uint streamId, StreamResetPayload? payload)
    {
        if (_transfers.TryGetValue(streamId, out var active))
        {
            active.AbortFromRemoteReset(payload?.Code ?? MirrorErrorCodes.TransferAborted, payload?.Reason ?? "Reset by peer.");
            return true;
        }

        return false;
    }

    /// <summary>
    /// Immediately aborts every active file transfer bound to <paramref name="grantId"/> (live revocation),
    /// releasing file handles (preserving <c>.part</c> for future resume) and sending <c>STREAM_RESET</c>.
    /// </summary>
    public int AbortStreamsByGrant(string grantId, string errorCode, string reason)
    {
        if (string.IsNullOrWhiteSpace(grantId))
        {
            return 0;
        }

        var abortedCount = 0;
        foreach (var kvp in _transfers)
        {
            var transfer = kvp.Value;
            if (string.Equals(transfer.GrantId, grantId, StringComparison.Ordinal))
            {
                abortedCount++;
                SendResetControl(transfer.StreamId, errorCode, reason);
                transfer.AbortFromRevocation(errorCode, reason);
            }
        }

        return abortedCount;
    }

    /// <summary>
    /// Aborts all active file transfer streams and waits briefly for cleanup on session disconnect.
    /// </summary>
    public async Task AbortAllAsync()
    {
        try
        {
            await _sessionCts.CancelAsync().ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // Already disposed.
        }

        var tasks = new List<Task>();
        foreach (var kvp in _transfers)
        {
            kvp.Value.AbortFromDisconnect();
            if (kvp.Value.CompletionTask is { } task)
            {
                tasks.Add(task);
            }
        }

        if (tasks.Count > 0)
        {
            try
            {
                await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort cleanup wait.
            }
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await AbortAllAsync().ConfigureAwait(false);
        _sessionCts.Dispose();
        _concurrencyGate.Dispose();
    }

    private async Task RunTransferAsync(ActiveFileTransfer active, FileOpenPayload open)
    {
        var streamId = active.StreamId;
        var startedTs = Stopwatch.GetTimestamp();
        var requestId = string.IsNullOrWhiteSpace(open.RequestId) ? $"req_file_{streamId}" : open.RequestId.Trim();
        var direction = open.Direction?.Trim().ToLowerInvariant() ?? string.Empty;
        var actionName = direction == MirrorProtocolConstants.FileDirectionDownload ? "file_download" : "file_upload";
        var acquiredGate = false;

        try
        {
            // 1. Authorization (reuses RemoteProcessExecutor auth logic 1:1)
            var auth = _authorizeCredentials(open.CallerToken, open.ClientDeviceId, open.DeviceAuthToken);
            if (!auth.IsAuthorized)
            {
                var errCode = auth.ErrorCode ?? MirrorErrorCodes.CallerAuthFailed;
                var errMsg = auth.ErrorMessage ?? "Authorization failed.";
                SendResetControl(streamId, errCode, errMsg);
                await WriteAuditSafeAsync(new MirrorAuditEntry
                {
                    RequestId = requestId,
                    AgentId = _options.AgentId,
                    Generation = _options.Generation,
                    Action = actionName,
                    RemotePath = open.RemotePath,
                    Outcome = errCode,
                    ErrorCode = errCode,
                    DurationMs = ElapsedMs(startedTs),
                    ClientDeviceId = auth.ClientDeviceId,
                    GrantId = auth.GrantId,
                    AuthMethod = auth.AuthMethod,
                    E2ee = open.E2ee is not null,
                }).ConfigureAwait(false);
                return;
            }

            active.SetAuthContext(auth.ClientDeviceId, auth.GrantId, auth.AuthMethod);

            // 2. Concurrency limit
            if (!_concurrencyGate.Wait(0))
            {
                SendResetControl(streamId, MirrorErrorCodes.MaxStreamsReached, $"Agent reached max concurrent transfer streams ({_options.MaxConcurrentStreams}).");
                await WriteAuditSafeAsync(new MirrorAuditEntry
                {
                    RequestId = requestId,
                    AgentId = _options.AgentId,
                    Generation = _options.Generation,
                    Action = actionName,
                    RemotePath = open.RemotePath,
                    Outcome = MirrorErrorCodes.MaxStreamsReached,
                    ErrorCode = MirrorErrorCodes.MaxStreamsReached,
                    DurationMs = ElapsedMs(startedTs),
                    ClientDeviceId = auth.ClientDeviceId,
                    GrantId = auth.GrantId,
                    AuthMethod = auth.AuthMethod,
                    E2ee = open.E2ee is not null,
                }).ConfigureAwait(false);
                return;
            }

            acquiredGate = true;

            // 3. Policy evaluation (E2EE, direction, size limit, canonical path & symlink boundary)
            var evaluator = _options.PolicyEvaluator ?? new AgentPolicyEvaluator();
            var policyResult = evaluator.EvaluateFileTransfer(open, _options.DefaultWorkDir, out var resolvedPath, auth.ClientDeviceId);
            if (!policyResult.Allowed || string.IsNullOrEmpty(resolvedPath))
            {
                var errCode = policyResult.ErrorCode ?? MirrorErrorCodes.PathDenied;
                var errReason = policyResult.Reason ?? "File transfer denied by agent policy.";
                SendResetControl(streamId, errCode, errReason);
                await WriteAuditSafeAsync(new MirrorAuditEntry
                {
                    RequestId = requestId,
                    AgentId = _options.AgentId,
                    Generation = _options.Generation,
                    Action = actionName,
                    RemotePath = open.RemotePath,
                    Outcome = errCode,
                    ErrorCode = errCode,
                    PolicyReason = errReason,
                    DurationMs = ElapsedMs(startedTs),
                    ClientDeviceId = auth.ClientDeviceId,
                    GrantId = auth.GrantId,
                    AuthMethod = auth.AuthMethod,
                    E2ee = open.E2ee is not null,
                }).ConfigureAwait(false);
                return;
            }

            // 4. Optional Stage 3/4 E2EE handshake
            MirrorE2eeSession? e2eeSession = null;
            E2eeHandshakePayload? agentE2eeHandshake = null;
            if (open.E2ee is not null)
            {
                try
                {
                    if (string.IsNullOrWhiteSpace(_options.AgentDeviceId) ||
                        string.IsNullOrWhiteSpace(_options.AgentPublicKey) ||
                        string.IsNullOrWhiteSpace(_options.AgentPrivateKeySeed))
                    {
                        throw new MirrorProtocolException(
                            MirrorErrorCodes.E2eeHandshakeFailed,
                            "Agent Ed25519 identity is unavailable to sign E2EE handshake.");
                    }

                    var ephemeral = MirrorE2eeSession.GenerateEphemeralKeyPair();
                    e2eeSession = MirrorE2eeSession.CreateForAgent(requestId, ephemeral, open.E2ee);
                    agentE2eeHandshake = MirrorE2eeSession.SignAgentHandshake(
                        requestId,
                        _options.AgentId,
                        _options.AgentDeviceId,
                        _options.AgentPublicKey,
                        _options.AgentPrivateKeySeed,
                        open.E2ee.EphemeralPublicKey,
                        ephemeral.PublicKeyBase64Url);
                }
                catch (MirrorProtocolException ex)
                {
                    e2eeSession?.Dispose();
                    SendResetControl(streamId, MirrorErrorCodes.E2eeHandshakeFailed, ex.Message);
                    await WriteAuditSafeAsync(new MirrorAuditEntry
                    {
                        RequestId = requestId,
                        AgentId = _options.AgentId,
                        Generation = _options.Generation,
                        Action = actionName,
                        RemotePath = resolvedPath,
                        Outcome = MirrorErrorCodes.E2eeHandshakeFailed,
                        ErrorCode = MirrorErrorCodes.E2eeHandshakeFailed,
                        DurationMs = ElapsedMs(startedTs),
                        ClientDeviceId = auth.ClientDeviceId,
                        GrantId = auth.GrantId,
                        AuthMethod = auth.AuthMethod,
                        E2ee = true,
                    }).ConfigureAwait(false);
                    return;
                }
            }

            using (e2eeSession)
            {
                if (direction == MirrorProtocolConstants.FileDirectionUpload)
                {
                    await HandleUploadAsync(
                        active,
                        open,
                        requestId,
                        resolvedPath,
                        auth,
                        e2eeSession,
                        agentE2eeHandshake,
                        startedTs).ConfigureAwait(false);
                }
                else
                {
                    await HandleDownloadAsync(
                        active,
                        open,
                        requestId,
                        resolvedPath,
                        evaluator,
                        auth,
                        e2eeSession,
                        agentE2eeHandshake,
                        startedTs).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _diagnosticWriter.WriteLine($"[mirror:file_transfer_error] stream={streamId} request={requestId}: {ex.Message}");
            _diagnosticWriter.Flush();
            SendResetControl(streamId, MirrorErrorCodes.InternalError, $"File transfer failed: {ex.Message}");
        }
        finally
        {
            _transfers.TryRemove(streamId, out _);
            if (acquiredGate)
            {
                _concurrencyGate.Release();
            }

            active.Dispose();
        }
    }

    private async Task HandleUploadAsync(
        ActiveFileTransfer active,
        FileOpenPayload open,
        string requestId,
        string resolvedPath,
        RemoteProcessExecutor.ExecAuthOutcome auth,
        MirrorE2eeSession? e2eeSession,
        E2eeHandshakePayload? agentE2eeHandshake,
        long startedTs)
    {
        var streamId = active.StreamId;
        var fileSize = open.FileSize;

        if (Directory.Exists(resolvedPath))
        {
            SendResetControl(streamId, MirrorErrorCodes.IsDirectory, $"Remote path '{resolvedPath}' is a directory. Phase 1 supports single files only.");
            await WriteFileAuditAsync(requestId, "file_upload", resolvedPath, fileSize, 0, 0, e2eeSession is not null, MirrorErrorCodes.IsDirectory, MirrorErrorCodes.IsDirectory, auth, startedTs).ConfigureAwait(false);
            return;
        }

        if (!open.Overwrite && File.Exists(resolvedPath))
        {
            SendResetControl(streamId, MirrorErrorCodes.FileExists, $"Remote file '{resolvedPath}' already exists. Pass --overwrite to replace it.");
            await WriteFileAuditAsync(requestId, "file_upload", resolvedPath, fileSize, 0, 0, e2eeSession is not null, MirrorErrorCodes.FileExists, MirrorErrorCodes.FileExists, auth, startedTs).ConfigureAwait(false);
            return;
        }

        var parentDir = Path.GetDirectoryName(resolvedPath);
        if (!string.IsNullOrEmpty(parentDir))
        {
            try
            {
                Directory.CreateDirectory(parentDir);
            }
            catch (Exception ex)
            {
                SendResetControl(streamId, MirrorErrorCodes.PathDenied, $"Failed to prepare destination directory: {ex.Message}");
                await WriteFileAuditAsync(requestId, "file_upload", resolvedPath, fileSize, 0, 0, e2eeSession is not null, MirrorErrorCodes.PathDenied, MirrorErrorCodes.PathDenied, auth, startedTs).ConfigureAwait(false);
                return;
            }
        }

        var chunkSize = FileTransferHelpers.ClampChunkSize(open.ChunkSize);
        var windowBytes = FileTransferHelpers.ClampWindowBytes(open.WindowBytes);
        var partPath = FileTransferHelpers.GetPartFilePath(resolvedPath);

        long resumeOffset = 0;
        string? resumePrefixSha256 = null;
        IncrementalHash? runningHash = null;

        try
        {
            if (open.Resume && File.Exists(partPath))
            {
                var partLen = new FileInfo(partPath).Length;
                if (partLen > 0 && partLen <= fileSize)
                {
                    (runningHash, resumePrefixSha256) = await FileTransferHelpers
                        .SeedIncrementalHashFromFileAsync(partPath, partLen, active.AbortedToken)
                        .ConfigureAwait(false);
                    resumeOffset = partLen;
                }
            }

            runningHash ??= IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            // Check available free disk space for remaining bytes
            var neededBytes = Math.Max(0L, fileSize - resumeOffset);
            var freeSpaceProvider = _options.FreeSpaceProvider ?? FileTransferHelpers.TryGetAvailableFreeSpace;
            var freeBytes = freeSpaceProvider(parentDir ?? resolvedPath);
            if (freeBytes is not null && freeBytes.Value < neededBytes)
            {
                SendResetControl(
                    streamId,
                    MirrorErrorCodes.InsufficientSpace,
                    $"Insufficient disk space on target host: need {neededBytes} bytes, available {freeBytes.Value} bytes.");
                await WriteFileAuditAsync(requestId, "file_upload", resolvedPath, fileSize, 0, resumeOffset, e2eeSession is not null, MirrorErrorCodes.InsufficientSpace, MirrorErrorCodes.InsufficientSpace, auth, startedTs).ConfigureAwait(false);
                return;
            }

            // Send FILE_READY (31)
            await TrySendDataFrameAsync(
                MirrorFrame.CreateJson(
                    MirrorFrameType.FileReady,
                    streamId,
                    MirrorFrameFlags.None,
                    new FileReadyPayload
                    {
                        RequestId = requestId,
                        GrantId = auth.GrantId,
                        Direction = MirrorProtocolConstants.FileDirectionUpload,
                        RemotePath = resolvedPath,
                        FileSize = fileSize,
                        ChunkSize = chunkSize,
                        WindowBytes = windowBytes,
                        ResumeOffset = resumeOffset,
                        ResumePrefixSha256 = resumePrefixSha256,
                        E2ee = agentE2eeHandshake,
                    }),
                active.AbortedToken).ConfigureAwait(false);

            var receiveWindow = new StreamReceiveWindow(Math.Max(1, windowBytes / 2));
            long bytesTransferred = 0;
            var receivedFinChunk = false;
            FileDonePayload? clientDone = null;

            await using (var partStream = await OpenPartStreamWithRetryAsync(
                partPath,
                Math.Min(chunkSize, 131_072),
                active.AbortedToken).ConfigureAwait(false))
            {
                FileTransferHelpers.SetUnixMode0600BestEffort(partPath);
                if (resumeOffset == 0)
                {
                    partStream.SetLength(0);
                    partStream.Position = 0;
                }
                else
                {
                    partStream.Position = resumeOffset;
                }

                while (!receivedFinChunk)
                {
                    var maybeFrame = await ReadNextInboundWithIdleTimeoutAsync(active).ConfigureAwait(false);
                    if (maybeFrame is null)
                    {
                        await partStream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                        var outcomeCode = active.AbortErrorCode ?? MirrorErrorCodes.TransferAborted;
                        if (active.TimedOut)
                        {
                            SendResetControl(streamId, MirrorErrorCodes.TransferTimeout, $"Upload idle timeout after {_options.FileIdleTimeout.TotalSeconds:0}s.");
                            outcomeCode = MirrorErrorCodes.TransferTimeout;
                        }

                        await WriteFileAuditAsync(requestId, "file_upload", resolvedPath, fileSize, bytesTransferred, resumeOffset, e2eeSession is not null, outcomeCode, outcomeCode, auth, startedTs).ConfigureAwait(false);
                        return;
                    }

                    var frame = maybeFrame.Value;
                    if (frame.Type != MirrorFrameType.FileChunk)
                    {
                        SendResetControl(streamId, MirrorErrorCodes.InvalidRequest, $"Expected FILE_CHUNK during upload, got {frame.Type}.");
                        await WriteFileAuditAsync(requestId, "file_upload", resolvedPath, fileSize, bytesTransferred, resumeOffset, e2eeSession is not null, MirrorErrorCodes.InvalidRequest, MirrorErrorCodes.InvalidRequest, auth, startedTs).ConfigureAwait(false);
                        return;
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
                            SendResetControl(streamId, MirrorErrorCodes.E2eeHandshakeFailed, ex.Message);
                            await WriteFileAuditAsync(requestId, "file_upload", resolvedPath, fileSize, bytesTransferred, resumeOffset, true, MirrorErrorCodes.E2eeHandshakeFailed, MirrorErrorCodes.E2eeHandshakeFailed, auth, startedTs).ConfigureAwait(false);
                            return;
                        }
                    }
                    else
                    {
                        plaintext = frame.Payload;
                    }

                    if (resumeOffset + bytesTransferred + plaintext.Length > fileSize)
                    {
                        SendResetControl(streamId, MirrorErrorCodes.FileTooLarge, "Uploaded byte count exceeded declared fileSize.");
                        await WriteFileAuditAsync(requestId, "file_upload", resolvedPath, fileSize, bytesTransferred, resumeOffset, e2eeSession is not null, MirrorErrorCodes.FileTooLarge, MirrorErrorCodes.FileTooLarge, auth, startedTs).ConfigureAwait(false);
                        return;
                    }

                    if (!plaintext.IsEmpty)
                    {
                        await partStream.WriteAsync(plaintext, active.AbortedToken).ConfigureAwait(false);
                        runningHash.AppendData(plaintext.Span);
                        bytesTransferred += plaintext.Length;
                    }

                    var delta = receiveWindow.RecordConsumed(frame.Payload.Length);
                    if (delta > 0)
                    {
                        _sender.TryEnqueueControl(MirrorFrame.CreateJson(
                            MirrorFrameType.StreamWindow,
                            streamId,
                            MirrorFrameFlags.None,
                            new StreamWindowPayload { DeltaBytes = delta }));
                    }

                    if (frame.IsFin)
                    {
                        receivedFinChunk = true;
                    }
                }

                await partStream.FlushAsync(active.AbortedToken).ConfigureAwait(false);

                // Wait for client FILE_DONE (33)
                var maybeDone = await ReadNextInboundWithIdleTimeoutAsync(active).ConfigureAwait(false);
                if (maybeDone is null)
                {
                    var outcomeCode = active.AbortErrorCode ?? MirrorErrorCodes.TransferAborted;
                    if (active.TimedOut)
                    {
                        SendResetControl(streamId, MirrorErrorCodes.TransferTimeout, $"Timed out awaiting FILE_DONE after {_options.FileIdleTimeout.TotalSeconds:0}s.");
                        outcomeCode = MirrorErrorCodes.TransferTimeout;
                    }

                    await WriteFileAuditAsync(requestId, "file_upload", resolvedPath, fileSize, bytesTransferred, resumeOffset, e2eeSession is not null, outcomeCode, outcomeCode, auth, startedTs).ConfigureAwait(false);
                    return;
                }

                if (maybeDone.Value.Type != MirrorFrameType.FileDone)
                {
                    SendResetControl(streamId, MirrorErrorCodes.InvalidRequest, $"Expected FILE_DONE after final FILE_CHUNK, got {maybeDone.Value.Type}.");
                    await WriteFileAuditAsync(requestId, "file_upload", resolvedPath, fileSize, bytesTransferred, resumeOffset, e2eeSession is not null, MirrorErrorCodes.InvalidRequest, MirrorErrorCodes.InvalidRequest, auth, startedTs).ConfigureAwait(false);
                    return;
                }

                clientDone = maybeDone.Value.DecodeJsonPayload<FileDonePayload>();
            }

            // Verify complete byte count and full-file SHA-256
            var computedSha256 = Convert.ToHexString(runningHash.GetHashAndReset()).ToLowerInvariant();
            var actualTotal = resumeOffset + bytesTransferred;
            if (actualTotal != fileSize ||
                clientDone.TotalBytes != fileSize ||
                !string.Equals(computedSha256, clientDone.Sha256?.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                SendResetControl(
                    streamId,
                    MirrorErrorCodes.ChecksumMismatch,
                    $"Uploaded file integrity check failed (expected {fileSize}B/{clientDone.Sha256}, received {actualTotal}B/{computedSha256}).");
                await WriteFileAuditAsync(requestId, "file_upload", resolvedPath, fileSize, bytesTransferred, resumeOffset, e2eeSession is not null, MirrorErrorCodes.ChecksumMismatch, MirrorErrorCodes.ChecksumMismatch, auth, startedTs).ConfigureAwait(false);
                return;
            }

            // Secondary overwrite guard + atomic File.Move commit
            if (!FileTransferHelpers.TryCommitPartAtomically(partPath, resolvedPath, open.Overwrite))
            {
                SendResetControl(streamId, MirrorErrorCodes.FileExists, $"Remote file '{resolvedPath}' already exists. Pass --overwrite to replace it.");
                await WriteFileAuditAsync(requestId, "file_upload", resolvedPath, fileSize, bytesTransferred, resumeOffset, e2eeSession is not null, MirrorErrorCodes.FileExists, MirrorErrorCodes.FileExists, auth, startedTs).ConfigureAwait(false);
                return;
            }

            var effectiveMtime = clientDone.MtimeUnixMs ?? open.MtimeUnixMs;
            FileTransferHelpers.ApplyMtimeBestEffort(resolvedPath, effectiveMtime);

            // Send final FILE_DONE(FlagFin) acknowledging atomic commit
            await TrySendDataFrameAsync(
                MirrorFrame.CreateJson(
                    MirrorFrameType.FileDone,
                    streamId,
                    MirrorFrameFlags.Fin,
                    new FileDonePayload
                    {
                        RequestId = requestId,
                        RemotePath = resolvedPath,
                        Sha256 = computedSha256,
                        BytesTransferred = bytesTransferred,
                        TotalBytes = fileSize,
                        MtimeUnixMs = effectiveMtime,
                    }),
                active.AbortedToken).ConfigureAwait(false);

            await WriteFileAuditAsync(requestId, "file_upload", resolvedPath, fileSize, bytesTransferred, resumeOffset, e2eeSession is not null, "completed", null, auth, startedTs).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            var outcomeCode = active.AbortErrorCode ?? MirrorErrorCodes.TransferAborted;
            await WriteFileAuditAsync(requestId, "file_upload", resolvedPath, fileSize, 0, resumeOffset, e2eeSession is not null, outcomeCode, outcomeCode, auth, startedTs).ConfigureAwait(false);
        }
        finally
        {
            runningHash?.Dispose();
        }
    }

    private async Task HandleDownloadAsync(
        ActiveFileTransfer active,
        FileOpenPayload open,
        string requestId,
        string resolvedPath,
        AgentPolicyEvaluator evaluator,
        RemoteProcessExecutor.ExecAuthOutcome auth,
        MirrorE2eeSession? e2eeSession,
        E2eeHandshakePayload? agentE2eeHandshake,
        long startedTs)
    {
        var streamId = active.StreamId;

        if (Directory.Exists(resolvedPath))
        {
            SendResetControl(streamId, MirrorErrorCodes.IsDirectory, $"Remote path '{resolvedPath}' is a directory. Phase 1 supports single files only.");
            await WriteFileAuditAsync(requestId, "file_download", resolvedPath, 0, 0, 0, e2eeSession is not null, MirrorErrorCodes.IsDirectory, MirrorErrorCodes.IsDirectory, auth, startedTs).ConfigureAwait(false);
            return;
        }

        if (!File.Exists(resolvedPath))
        {
            SendResetControl(streamId, MirrorErrorCodes.FileNotFound, $"Remote file '{resolvedPath}' was not found.");
            await WriteFileAuditAsync(requestId, "file_download", resolvedPath, 0, 0, 0, e2eeSession is not null, MirrorErrorCodes.FileNotFound, MirrorErrorCodes.FileNotFound, auth, startedTs).ConfigureAwait(false);
            return;
        }

        var fileInfo = new FileInfo(resolvedPath);
        var fileSize = fileInfo.Length;
        var mtimeUnixMs = new DateTimeOffset(fileInfo.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds();

        var sizeCheck = evaluator.CheckFileSizeLimit(fileSize, auth.ClientDeviceId);
        if (!sizeCheck.Allowed)
        {
            SendResetControl(streamId, sizeCheck.ErrorCode ?? MirrorErrorCodes.FileTooLarge, sizeCheck.Reason ?? "File exceeds agent size limit.");
            await WriteFileAuditAsync(requestId, "file_download", resolvedPath, fileSize, 0, 0, e2eeSession is not null, MirrorErrorCodes.FileTooLarge, MirrorErrorCodes.FileTooLarge, auth, startedTs).ConfigureAwait(false);
            return;
        }

        var chunkSize = FileTransferHelpers.ClampChunkSize(open.ChunkSize);
        var windowBytes = FileTransferHelpers.ClampWindowBytes(open.WindowBytes);

        long acceptedResumeOffset = 0;
        IncrementalHash? runningHash = null;

        try
        {
            if (open.Resume &&
                open.ResumeOffset is > 0 &&
                open.ResumeOffset.Value <= fileSize &&
                !string.IsNullOrWhiteSpace(open.ResumePrefixSha256))
            {
                var (candidateHash, prefixHex) = await FileTransferHelpers
                    .SeedIncrementalHashFromFileAsync(resolvedPath, open.ResumeOffset.Value, active.AbortedToken)
                    .ConfigureAwait(false);

                if (string.Equals(prefixHex, open.ResumePrefixSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    acceptedResumeOffset = open.ResumeOffset.Value;
                    runningHash = candidateHash;
                }
                else
                {
                    candidateHash.Dispose();
                }
            }

            runningHash ??= IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            var sendWindow = active.InitializeSendWindow(windowBytes);

            await TrySendDataFrameAsync(
                MirrorFrame.CreateJson(
                    MirrorFrameType.FileReady,
                    streamId,
                    MirrorFrameFlags.None,
                    new FileReadyPayload
                    {
                        RequestId = requestId,
                        GrantId = auth.GrantId,
                        Direction = MirrorProtocolConstants.FileDirectionDownload,
                        RemotePath = resolvedPath,
                        FileSize = fileSize,
                        ChunkSize = chunkSize,
                        WindowBytes = windowBytes,
                        ResumeOffset = acceptedResumeOffset,
                        MtimeUnixMs = mtimeUnixMs,
                        E2ee = agentE2eeHandshake,
                    }),
                active.AbortedToken).ConfigureAwait(false);

            long bytesTransferred = 0;
            var e2eeOverhead = e2eeSession is not null ? MirrorProtocolConstants.E2eeFrameOverheadBytes : 0;
            var maxPlaintextPerChunk = Math.Max(1, chunkSize - e2eeOverhead);
            var buffer = ArrayPool<byte>.Shared.Rent(maxPlaintextPerChunk);

            try
            {
                await using var sourceStream = new FileStream(
                    resolvedPath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite,
                    bufferSize: Math.Min(chunkSize, 131_072),
                    useAsync: true);

                sourceStream.Position = acceptedResumeOffset;
                long remaining = fileSize - acceptedResumeOffset;

                if (remaining == 0)
                {
                    if (e2eeSession is not null)
                    {
                        await AcquireSendWindowWithIdleTimeoutAsync(sendWindow, active, e2eeOverhead, e2eeOverhead).ConfigureAwait(false);
                        var emptyFin = e2eeSession.EncryptFrame(MirrorFrameType.FileChunk, streamId, ReadOnlySpan<byte>.Empty, fin: true);
                        await SendDataWithIdleTimeoutAsync(emptyFin, active).ConfigureAwait(false);
                    }
                    else
                    {
                        await SendDataWithIdleTimeoutAsync(
                            MirrorFrame.CreateBinary(MirrorFrameType.FileChunk, streamId, ReadOnlyMemory<byte>.Empty, fin: true),
                            active).ConfigureAwait(false);
                    }
                }
                else
                {
                    while (remaining > 0)
                    {
                        var minWireRequired = e2eeOverhead + 1;
                        var maxWireRequest = (int)Math.Min(chunkSize, remaining + e2eeOverhead);
                        var grantedWire = await AcquireSendWindowWithIdleTimeoutAsync(sendWindow, active, minWireRequired, maxWireRequest).ConfigureAwait(false);
                        var maxPlainToRead = (int)Math.Min(remaining, grantedWire - e2eeOverhead);

                        var read = await ReadExactlyUpToAsync(sourceStream, buffer.AsMemory(0, maxPlainToRead), active.AbortedToken).ConfigureAwait(false);
                        if (read < maxPlainToRead)
                        {
                            sendWindow.AddCredit(maxPlainToRead - read);
                        }

                        if (read == 0)
                        {
                            // Source file shrank unexpectedly during download
                            SendResetControl(streamId, MirrorErrorCodes.TransferAborted, "Source file ended unexpectedly during download.");
                            await WriteFileAuditAsync(requestId, "file_download", resolvedPath, fileSize, bytesTransferred, acceptedResumeOffset, e2eeSession is not null, MirrorErrorCodes.TransferAborted, MirrorErrorCodes.TransferAborted, auth, startedTs).ConfigureAwait(false);
                            return;
                        }

                        runningHash.AppendData(buffer, 0, read);
                        bytesTransferred += read;
                        remaining -= read;
                        var isFin = remaining == 0;

                        MirrorFrame chunkFrame;
                        if (e2eeSession is not null)
                        {
                            chunkFrame = e2eeSession.EncryptFrame(MirrorFrameType.FileChunk, streamId, buffer.AsSpan(0, read), isFin);
                        }
                        else
                        {
                            var payloadCopy = new byte[read];
                            Buffer.BlockCopy(buffer, 0, payloadCopy, 0, read);
                            chunkFrame = MirrorFrame.CreateBinary(MirrorFrameType.FileChunk, streamId, payloadCopy, isFin);
                        }

                        await SendDataWithIdleTimeoutAsync(chunkFrame, active).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            var finalSha256 = Convert.ToHexString(runningHash.GetHashAndReset()).ToLowerInvariant();
            await SendDataWithIdleTimeoutAsync(
                MirrorFrame.CreateJson(
                    MirrorFrameType.FileDone,
                    streamId,
                    MirrorFrameFlags.Fin,
                    new FileDonePayload
                    {
                        RequestId = requestId,
                        RemotePath = resolvedPath,
                        Sha256 = finalSha256,
                        BytesTransferred = bytesTransferred,
                        TotalBytes = fileSize,
                        MtimeUnixMs = mtimeUnixMs,
                    }),
                active).ConfigureAwait(false);

            await WriteFileAuditAsync(requestId, "file_download", resolvedPath, fileSize, bytesTransferred, acceptedResumeOffset, e2eeSession is not null, "completed", null, auth, startedTs).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            var outcomeCode = active.AbortErrorCode ?? (active.TimedOut ? MirrorErrorCodes.TransferTimeout : MirrorErrorCodes.TransferAborted);
            if (active.TimedOut)
            {
                SendResetControl(streamId, MirrorErrorCodes.TransferTimeout, $"Download idle timeout after {_options.FileIdleTimeout.TotalSeconds:0}s.");
            }

            await WriteFileAuditAsync(requestId, "file_download", resolvedPath, fileSize, 0, acceptedResumeOffset, e2eeSession is not null, outcomeCode, outcomeCode, auth, startedTs).ConfigureAwait(false);
        }
        finally
        {
            runningHash?.Dispose();
        }
    }

    private async Task<MirrorFrame?> ReadNextInboundWithIdleTimeoutAsync(ActiveFileTransfer active)
    {
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(active.AbortedToken);
        idleCts.CancelAfter(_options.FileIdleTimeout);

        try
        {
            if (await active.InboundReader.WaitToReadAsync(idleCts.Token).ConfigureAwait(false) &&
                active.InboundReader.TryRead(out var frame))
            {
                return frame;
            }

            return null;
        }
        catch (OperationCanceledException) when (!active.AbortedToken.IsCancellationRequested)
        {
            active.MarkTimedOut();
            return null;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private async ValueTask<int> AcquireSendWindowWithIdleTimeoutAsync(
        StreamSendWindow sendWindow,
        ActiveFileTransfer active,
        int minBytes,
        int maxBytes)
    {
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(active.AbortedToken);
        idleCts.CancelAfter(_options.FileIdleTimeout);
        try
        {
            return await sendWindow.AcquireAtLeastAsync(minBytes, maxBytes, idleCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!active.AbortedToken.IsCancellationRequested)
        {
            active.MarkTimedOut();
            throw;
        }
    }

    private async ValueTask SendDataWithIdleTimeoutAsync(MirrorFrame frame, ActiveFileTransfer active)
    {
        using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(active.AbortedToken);
        idleCts.CancelAfter(_options.FileIdleTimeout);
        try
        {
            await _sender.EnqueueDataAsync(frame, idleCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!active.AbortedToken.IsCancellationRequested)
        {
            active.MarkTimedOut();
            throw;
        }
    }

    private static async Task<int> ReadExactlyUpToAsync(Stream stream, Memory<byte> destination, CancellationToken cancellationToken)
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

    private async ValueTask TrySendDataFrameAsync(MirrorFrame frame, CancellationToken cancellationToken)
    {
        try
        {
            await _sender.EnqueueDataAsync(frame, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Stream or session aborted.
        }
    }

    private static async Task<FileStream> OpenPartStreamWithRetryAsync(
        string partPath,
        int bufferSize,
        CancellationToken cancellationToken)
    {
        const int maxAttempts = 20;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return new FileStream(
                    partPath,
                    FileMode.OpenOrCreate,
                    FileAccess.ReadWrite,
                    FileShare.None,
                    bufferSize: bufferSize,
                    useAsync: true);
            }
            catch (IOException) when (attempt < maxAttempts)
            {
                await Task.Delay(15, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private void SendResetControl(uint streamId, string code, string reason)
    {
        _sender.TryEnqueueControl(MirrorFrame.CreateJson(
            MirrorFrameType.StreamReset,
            streamId,
            MirrorFrameFlags.Fin,
            new StreamResetPayload
            {
                Code = code,
                Reason = reason,
            }));
    }

    private async Task WriteFileAuditAsync(
        string requestId,
        string action,
        string remotePath,
        long totalBytes,
        long transferredBytes,
        long resumedFrom,
        bool e2ee,
        string outcome,
        string? errorCode,
        RemoteProcessExecutor.ExecAuthOutcome auth,
        long startedTs)
    {
        await WriteAuditSafeAsync(new MirrorAuditEntry
        {
            RequestId = requestId,
            AgentId = _options.AgentId,
            Generation = _options.Generation,
            Action = action,
            RemotePath = remotePath,
            BytesTotal = totalBytes,
            BytesTransferred = transferredBytes,
            ResumedFrom = resumedFrom,
            E2ee = e2ee,
            Outcome = outcome,
            ErrorCode = errorCode,
            DurationMs = ElapsedMs(startedTs),
            ClientDeviceId = auth.ClientDeviceId,
            GrantId = auth.GrantId,
            AuthMethod = auth.AuthMethod,
        }).ConfigureAwait(false);
    }

    private async Task WriteAuditSafeAsync(MirrorAuditEntry entry)
    {
        if (_options.AuditWriter is null)
        {
            return;
        }

        try
        {
            await _options.AuditWriter.WriteAsync(entry, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _diagnosticWriter.WriteLine($"[mirror:audit_warning] Failed to write file transfer audit log: {ex.Message}");
            _diagnosticWriter.Flush();
        }
    }

    private static long ElapsedMs(long startedTimestamp) =>
        Math.Max(0L, (long)Math.Round(Stopwatch.GetElapsedTime(startedTimestamp).TotalMilliseconds));

    private sealed class ActiveFileTransfer : IDisposable
    {
        private readonly CancellationTokenSource _abortCts;
        private readonly Channel<MirrorFrame> _inboundChannel;
        private readonly object _windowGate = new();
        private StreamSendWindow? _sendWindow;
        private int _pendingWindowCredits;
        private int _timedOut;
        private int _disposed;

        public ActiveFileTransfer(uint streamId, CancellationToken sessionToken)
        {
            StreamId = streamId;
            _abortCts = CancellationTokenSource.CreateLinkedTokenSource(sessionToken);
            _inboundChannel = Channel.CreateUnbounded<MirrorFrame>(new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
                AllowSynchronousContinuations = false,
            });
        }

        public uint StreamId { get; }

        public string? ClientDeviceId { get; private set; }

        public string? GrantId { get; private set; }

        public string? AuthMethod { get; private set; }

        public string? AbortErrorCode { get; private set; }

        public bool TimedOut => Volatile.Read(ref _timedOut) != 0;

        public CancellationToken AbortedToken => _abortCts.Token;

        public ChannelReader<MirrorFrame> InboundReader => _inboundChannel.Reader;

        public Task? CompletionTask { get; set; }

        public void SetAuthContext(string? clientDeviceId, string? grantId, string? authMethod)
        {
            ClientDeviceId = clientDeviceId;
            GrantId = grantId;
            AuthMethod = authMethod;
        }

        public StreamSendWindow InitializeSendWindow(int windowBytes)
        {
            lock (_windowGate)
            {
                _sendWindow = new StreamSendWindow(windowBytes);
                if (_pendingWindowCredits > 0)
                {
                    _sendWindow.AddCredit(_pendingWindowCredits);
                    _pendingWindowCredits = 0;
                }

                return _sendWindow;
            }
        }

        public void AddSendWindowCredit(int deltaBytes)
        {
            if (deltaBytes <= 0)
            {
                return;
            }

            lock (_windowGate)
            {
                if (_sendWindow is not null)
                {
                    _sendWindow.AddCredit(deltaBytes);
                }
                else
                {
                    _pendingWindowCredits += deltaBytes;
                }
            }
        }

        public void EnqueueInbound(MirrorFrame frame)
        {
            _inboundChannel.Writer.TryWrite(frame);
        }

        public void MarkTimedOut()
        {
            Interlocked.Exchange(ref _timedOut, 1);
            AbortErrorCode ??= MirrorErrorCodes.TransferTimeout;
        }

        public void AbortFromRemoteReset(string code, string reason)
        {
            _ = reason;
            AbortErrorCode ??= string.IsNullOrWhiteSpace(code) ? MirrorErrorCodes.TransferAborted : code;
            CancelAndUnblock();
        }

        public void AbortFromRevocation(string code, string reason)
        {
            _ = reason;
            AbortErrorCode = string.IsNullOrWhiteSpace(code) ? MirrorErrorCodes.DeviceRevoked : code;
            CancelAndUnblock();
        }

        public void AbortFromDisconnect()
        {
            AbortErrorCode ??= MirrorErrorCodes.TunnelDisconnected;
            CancelAndUnblock();
        }

        private void CancelAndUnblock()
        {
            _inboundChannel.Writer.TryComplete();
            lock (_windowGate)
            {
                _sendWindow?.Abort();
            }

            try
            {
                _abortCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // Already disposed.
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _inboundChannel.Writer.TryComplete();
            lock (_windowGate)
            {
                _sendWindow?.Abort();
            }

            _abortCts.Dispose();
        }
    }
}
