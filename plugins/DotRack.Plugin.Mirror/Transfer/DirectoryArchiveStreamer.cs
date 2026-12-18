using System.Buffers;
using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Threading.Channels;
using DotRack.Plugin.Mirror.Policy;
using DotRack.Plugin.Mirror.Protocol;

namespace DotRack.Plugin.Mirror.Transfer;

/// <summary>
/// Single filesystem entry discovered during pre-transfer directory scanning.
/// </summary>
public sealed record DirectoryArchiveEntry(
    string FullPath,
    string PosixRelativePath,
    bool IsDirectory,
    long Length,
    DateTimeOffset ModificationTimeUtc,
    UnixFileMode SafeUnixMode);

/// <summary>
/// Pre-scan summary of a directory tree after applying <c>--exclude</c> patterns and symlink safety checks.
/// </summary>
public sealed record DirectoryScanResult(
    string RealRootPath,
    IReadOnlyList<DirectoryArchiveEntry> Entries,
    int FileCount,
    long TotalUncompressedBytes);

/// <summary>
/// Output summary produced after streaming a PAX tar (optionally gzip-compressed) directory archive.
/// </summary>
public sealed record ArchiveWriteSummary(
    int FilesTransferred,
    long UncompressedTarBytes,
    string UncompressedTarSha256,
    long WireBytesTransferred);

/// <summary>
/// Output summary produced after streaming extraction of a PAX tar (optionally gzip-compressed) directory archive.
/// </summary>
public sealed record ArchiveExtractSummary(
    int FilesTransferred,
    long ExtractedFileBytes,
    long UncompressedTarBytes,
    string UncompressedTarSha256);

/// <summary>
/// Output summary produced after streaming gzip compression or decompression of a single file.
/// </summary>
public sealed record SingleFileGzipSummary(
    long UncompressedBytes,
    string UncompressedSha256,
    long WireBytes);

/// <summary>
/// Streaming PAX tar + optional Gzip archiver/extractor with strict Tar Slip and symlink-escape defense,
/// plus streaming single-file Gzip helpers. Uses only .NET BCL APIs (<see cref="TarWriter"/>, <see cref="TarReader"/>,
/// <see cref="GZipStream"/>, and <see cref="Channel{T}"/>) with zero full temporary archive files.
/// </summary>
public static class DirectoryArchiveStreamer
{
    private const int DefaultCopyBufferBytes = 65_536;
    private const int BoundedChannelChunks = 8;

    private const UnixFileMode SafePermissionMask =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    private const UnixFileMode DefaultFileMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead;

    private const UnixFileMode DefaultDirMode =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    /// <summary>
    /// Scans <paramref name="rootDirectory"/> deterministically while applying <paramref name="excludes"/>,
    /// skipping symlinks that escape the root (and directory symlinks to prevent traversal cycles),
    /// and enforcing <see cref="MirrorProtocolConstants.MaxDirectoryEntries"/> and <paramref name="maxTotalBytes"/>.
    /// </summary>
    public static DirectoryScanResult ScanDirectory(
        string rootDirectory,
        IReadOnlyList<string>? excludes = null,
        long? maxTotalBytes = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);

        var fullRoot = Path.GetFullPath(rootDirectory);
        if (!Directory.Exists(fullRoot))
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.FileNotFound,
                $"Directory '{fullRoot}' was not found.");
        }

        var realRoot = AgentPolicyEvaluator.ResolvePathWithSymlinks(fullRoot);
        var matcher = new TransferGlobMatcher(excludes);
        var entries = new List<DirectoryArchiveEntry>();
        var pendingDirs = new Stack<(string FullPath, string PosixRelPath)>();
        pendingDirs.Push((realRoot, string.Empty));

        var fileCount = 0;
        long totalBytes = 0;

        while (pendingDirs.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (currentFull, currentRel) = pendingDirs.Pop();

            DirectoryInfo dirInfo;
            FileSystemInfo[] children;
            try
            {
                dirInfo = new DirectoryInfo(currentFull);
                children = dirInfo.GetFileSystemInfos();
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                throw new MirrorProtocolException(
                    MirrorErrorCodes.PathDenied,
                    $"Unable to enumerate directory '{currentFull}': {ex.Message}",
                    ex);
            }

            Array.Sort(children, static (a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));

            var childDirs = new List<(string FullPath, string PosixRelPath)>();

            foreach (var child in children)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var childRel = string.IsNullOrEmpty(currentRel)
                    ? child.Name
                    : $"{currentRel}/{child.Name}";
                var isDir = child is DirectoryInfo;

                // Never follow directory symlinks (prevents cycles & root escapes);
                // skip file symlinks whose target is broken or outside realRoot.
                if (child.LinkTarget is not null || (child.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    if (isDir)
                    {
                        continue;
                    }

                    FileSystemInfo? target;
                    try
                    {
                        target = child.ResolveLinkTarget(returnFinalTarget: true);
                    }
                    catch
                    {
                        continue;
                    }

                    if (target is null)
                    {
                        continue;
                    }

                    var targetFull = Path.GetFullPath(target.FullName);
                    if (!IsPathInsideRoot(realRoot, targetFull) || !File.Exists(targetFull))
                    {
                        continue;
                    }
                }

                if (matcher.IsExcluded(childRel, isDir))
                {
                    continue;
                }

                if (entries.Count >= MirrorProtocolConstants.MaxDirectoryEntries)
                {
                    throw new MirrorProtocolException(
                        MirrorErrorCodes.FileTooLarge,
                        $"Directory exceeds maximum permitted entry count ({MirrorProtocolConstants.MaxDirectoryEntries}).");
                }

                if (isDir)
                {
                    var safeMode = ReadSafeUnixMode(child.FullName, isDirectory: true);
                    var mtime = new DateTimeOffset(child.LastWriteTimeUtc, TimeSpan.Zero);
                    entries.Add(new DirectoryArchiveEntry(
                        child.FullName,
                        childRel,
                        IsDirectory: true,
                        Length: 0,
                        ModificationTimeUtc: mtime,
                        SafeUnixMode: safeMode));
                    childDirs.Add((child.FullName, childRel));
                }
                else if (child is FileInfo fileInfo)
                {
                    var len = fileInfo.Length;
                    totalBytes += len;
                    if (maxTotalBytes is > 0 && totalBytes > maxTotalBytes.Value)
                    {
                        throw new MirrorProtocolException(
                            MirrorErrorCodes.FileTooLarge,
                            $"Directory total size ({totalBytes} bytes) exceeds maximum permitted limit ({maxTotalBytes.Value} bytes).");
                    }

                    fileCount++;
                    var safeMode = ReadSafeUnixMode(fileInfo.FullName, isDirectory: false);
                    var mtime = new DateTimeOffset(fileInfo.LastWriteTimeUtc, TimeSpan.Zero);
                    entries.Add(new DirectoryArchiveEntry(
                        fileInfo.FullName,
                        childRel,
                        IsDirectory: false,
                        Length: len,
                        ModificationTimeUtc: mtime,
                        SafeUnixMode: safeMode));
                }
            }

            // Push subdirectories in reverse order so Stack pops them in ascending Ordinal order.
            for (var i = childDirs.Count - 1; i >= 0; i--)
            {
                pendingDirs.Push(childDirs[i]);
            }
        }

        return new DirectoryScanResult(realRoot, entries, fileCount, totalBytes);
    }

    /// <summary>
    /// Streams a PAX tar archive (optionally wrapped in <see cref="GZipStream"/>) directly into
    /// <paramref name="emitChunkAsync"/> with bounded memory and zero temporary archive files.
    /// Computes the uncompressed Tar stream SHA-256 while streaming.
    /// </summary>
    public static async Task<ArchiveWriteSummary> StreamDirectoryArchiveToChunksAsync(
        DirectoryScanResult scan,
        bool useGzip,
        int maxChunkBytes,
        Func<ReadOnlyMemory<byte>, bool, CancellationToken, ValueTask> emitChunkAsync,
        Action<long>? onUncompressedProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scan);
        ArgumentNullException.ThrowIfNull(emitChunkAsync);

        var effectiveChunkBytes = Math.Max(1024, maxChunkBytes);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var bridge = new ChannelStreamBridge(BoundedChannelChunks, effectiveChunkBytes);

        long uncompressedTarBytes = 0;
        string uncompressedTarSha256 = string.Empty;
        var filesWritten = 0;

        var producerTask = Task.Run(async () =>
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            try
            {
                await using (var channelWriter = bridge.CreateWriteStream(linkedCts.Token))
                {
                    Stream tarSink = channelWriter;
                    GZipStream? gzip = null;
                    if (useGzip)
                    {
                        gzip = new GZipStream(channelWriter, CompressionLevel.Fastest, leaveOpen: true);
                        tarSink = gzip;
                    }

                    try
                    {
                        await using (var hashingStream = new HashingWriteStream(tarSink, hash, leaveOpen: true))
                        {
                            await using (var tarWriter = new TarWriter(hashingStream, TarEntryFormat.Pax, leaveOpen: true))
                            {
                                long sourceFileBytesStreamed = 0;
                                foreach (var entry in scan.Entries)
                                {
                                    linkedCts.Token.ThrowIfCancellationRequested();

                                    if (entry.IsDirectory)
                                    {
                                        var dirEntry = new PaxTarEntry(TarEntryType.Directory, entry.PosixRelativePath + "/")
                                        {
                                            ModificationTime = entry.ModificationTimeUtc,
                                            Mode = entry.SafeUnixMode,
                                        };
                                        await tarWriter.WriteEntryAsync(dirEntry, linkedCts.Token).ConfigureAwait(false);
                                    }
                                    else
                                    {
                                        await using var fs = new FileStream(
                                            entry.FullPath,
                                            FileMode.Open,
                                            FileAccess.Read,
                                            FileShare.ReadWrite,
                                            bufferSize: DefaultCopyBufferBytes,
                                            useAsync: true);

                                        var fileEntry = new PaxTarEntry(TarEntryType.RegularFile, entry.PosixRelativePath)
                                        {
                                            DataStream = fs,
                                            ModificationTime = entry.ModificationTimeUtc,
                                            Mode = entry.SafeUnixMode,
                                        };

                                        await tarWriter.WriteEntryAsync(fileEntry, linkedCts.Token).ConfigureAwait(false);
                                        filesWritten++;
                                        sourceFileBytesStreamed += entry.Length;
                                        onUncompressedProgress?.Invoke(sourceFileBytesStreamed);
                                    }
                                }
                            }

                            await hashingStream.FlushAsync(linkedCts.Token).ConfigureAwait(false);
                            uncompressedTarBytes = hashingStream.TotalBytes;
                        }
                    }
                    finally
                    {
                        if (gzip is not null)
                        {
                            await gzip.DisposeAsync().ConfigureAwait(false);
                        }
                    }

                    await channelWriter.FlushAsync(linkedCts.Token).ConfigureAwait(false);
                }

                uncompressedTarSha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
                bridge.CompleteWriter();
            }
            catch (Exception ex)
            {
                bridge.CompleteWriter(ex);
                throw;
            }
        }, CancellationToken.None);

        long wireBytesTransferred = 0;
        try
        {
            wireBytesTransferred = await DrainChannelToChunksAsync(
                bridge.Reader,
                emitChunkAsync,
                linkedCts.Token).ConfigureAwait(false);

            await producerTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            bridge.FailReader(ex);
            await linkedCts.CancelAsync().ConfigureAwait(false);
            try
            {
                await producerTask.ConfigureAwait(false);
            }
            catch
            {
                // Original error takes precedence.
            }

            throw;
        }

        return new ArchiveWriteSummary(
            filesWritten,
            uncompressedTarBytes,
            uncompressedTarSha256,
            wireBytesTransferred);
    }

    /// <summary>
    /// Streams a single file through <see cref="GZipStream"/> into <paramref name="emitChunkAsync"/>
    /// while computing the SHA-256 digest of the raw uncompressed file bytes.
    /// </summary>
    public static async Task<SingleFileGzipSummary> StreamSingleFileGzipToChunksAsync(
        string filePath,
        long expectedFileSize,
        int maxChunkBytes,
        Func<ReadOnlyMemory<byte>, bool, CancellationToken, ValueTask> emitChunkAsync,
        Action<long>? onUncompressedProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentNullException.ThrowIfNull(emitChunkAsync);

        var effectiveChunkBytes = Math.Max(1024, maxChunkBytes);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var bridge = new ChannelStreamBridge(BoundedChannelChunks, effectiveChunkBytes);

        long uncompressedBytes = 0;
        string uncompressedSha256 = string.Empty;

        var producerTask = Task.Run(async () =>
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = ArrayPool<byte>.Shared.Rent(DefaultCopyBufferBytes);
            try
            {
                await using (var channelWriter = bridge.CreateWriteStream(linkedCts.Token))
                {
                    await using (var gzip = new GZipStream(channelWriter, CompressionLevel.Fastest, leaveOpen: true))
                    await using (var source = new FileStream(
                        filePath,
                        FileMode.Open,
                        FileAccess.Read,
                        FileShare.ReadWrite,
                        bufferSize: DefaultCopyBufferBytes,
                        useAsync: true))
                    {
                        long remaining = expectedFileSize;
                        while (remaining > 0)
                        {
                            var toRead = (int)Math.Min(buffer.Length, remaining);
                            var read = await source.ReadAsync(buffer.AsMemory(0, toRead), linkedCts.Token).ConfigureAwait(false);
                            if (read == 0)
                            {
                                throw new EndOfStreamException($"Source file '{filePath}' ended unexpectedly before {expectedFileSize} bytes.");
                            }

                            hash.AppendData(buffer, 0, read);
                            await gzip.WriteAsync(buffer.AsMemory(0, read), linkedCts.Token).ConfigureAwait(false);
                            uncompressedBytes += read;
                            remaining -= read;
                            onUncompressedProgress?.Invoke(uncompressedBytes);
                        }

                        await gzip.FlushAsync(linkedCts.Token).ConfigureAwait(false);
                    }

                    await channelWriter.FlushAsync(linkedCts.Token).ConfigureAwait(false);
                }

                uncompressedSha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
                bridge.CompleteWriter();
            }
            catch (Exception ex)
            {
                bridge.CompleteWriter(ex);
                throw;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }, CancellationToken.None);

        long wireBytes = 0;
        try
        {
            wireBytes = await DrainChannelToChunksAsync(
                bridge.Reader,
                emitChunkAsync,
                linkedCts.Token).ConfigureAwait(false);

            await producerTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            bridge.FailReader(ex);
            await linkedCts.CancelAsync().ConfigureAwait(false);
            try
            {
                await producerTask.ConfigureAwait(false);
            }
            catch
            {
                // Original error takes precedence.
            }

            throw;
        }

        return new SingleFileGzipSummary(uncompressedBytes, uncompressedSha256, wireBytes);
    }

    /// <summary>
    /// Validates a single tar entry path against Tar Slip attacks, absolute paths, Windows drive letters,
    /// NUL bytes, <c>..</c> segments, and symlink escapes outside <paramref name="destRootFull"/>.
    /// </summary>
    public static string ValidateTarEntryPath(
        string destRootFull,
        string destRootReal,
        string? rawEntryName,
        bool isDirectory,
        out bool isRootDirectoryEntry)
    {
        isRootDirectoryEntry = false;

        if (string.IsNullOrEmpty(rawEntryName) || rawEntryName.Contains('\0', StringComparison.Ordinal))
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.PathDenied,
                "Tar entry name is empty or contains a NUL byte.");
        }

        if (rawEntryName.StartsWith('/') || rawEntryName.StartsWith('\\'))
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.PathDenied,
                $"Tar entry '{rawEntryName}' uses a forbidden absolute path.");
        }

        if (HasWindowsDrivePrefix(rawEntryName))
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.PathDenied,
                $"Tar entry '{rawEntryName}' uses a forbidden Windows drive prefix.");
        }

        var rawSegments = rawEntryName.Split(['/', '\\'], StringSplitOptions.None);
        var cleanSegments = new List<string>(rawSegments.Length);

        for (var i = 0; i < rawSegments.Length; i++)
        {
            var seg = rawSegments[i];
            if (seg.Length == 0)
            {
                // Trailing slash on a directory entry (e.g. "sub/") is normal; empty internal segment is skipped.
                continue;
            }

            if (string.Equals(seg, ".", StringComparison.Ordinal))
            {
                continue;
            }

            if (string.Equals(seg, "..", StringComparison.Ordinal))
            {
                throw new MirrorProtocolException(
                    MirrorErrorCodes.PathDenied,
                    $"Tar entry '{rawEntryName}' contains forbidden parent traversal segment '..'.");
            }

            if (HasWindowsDrivePrefix(seg))
            {
                throw new MirrorProtocolException(
                    MirrorErrorCodes.PathDenied,
                    $"Tar entry '{rawEntryName}' contains forbidden drive-prefixed segment '{seg}'.");
            }

            cleanSegments.Add(seg);
        }

        if (cleanSegments.Count == 0)
        {
            if (isDirectory)
            {
                isRootDirectoryEntry = true;
                return destRootFull;
            }

            throw new MirrorProtocolException(
                MirrorErrorCodes.PathDenied,
                $"Tar file entry '{rawEntryName}' resolves to the root directory.");
        }

        var combined = destRootFull;
        foreach (var seg in cleanSegments)
        {
            combined = Path.Combine(combined, seg);
        }

        string candidateFull;
        try
        {
            candidateFull = Path.GetFullPath(combined);
        }
        catch (Exception ex)
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.PathDenied,
                $"Tar entry '{rawEntryName}' is not a valid filesystem path: {ex.Message}",
                ex);
        }

        if (!IsPathInsideRoot(destRootFull, candidateFull))
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.PathDenied,
                $"Tar entry '{rawEntryName}' escapes destination root '{destRootFull}'.");
        }

        var resolvedCandidate = AgentPolicyEvaluator.ResolvePathWithSymlinks(candidateFull);
        if (!IsPathInsideRoot(destRootReal, resolvedCandidate))
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.PathDenied,
                $"Tar entry '{rawEntryName}' escapes destination root via symbolic link.");
        }

        return resolvedCandidate;
    }

    /// <summary>
    /// Extracts a PAX tar archive (optionally gzip-compressed) from <paramref name="wireStream"/> into
    /// <paramref name="destRootDirectory"/> with strict Tar Slip defense, symlink rejection,
    /// entry/byte limits, overwrite protection, atomic per-file <c>.part</c> commit, and full
    /// uncompressed Tar stream SHA-256 computation.
    /// </summary>
    public static async Task<ArchiveExtractSummary> ExtractDirectoryFromStreamAsync(
        Stream wireStream,
        string destRootDirectory,
        bool useGzip,
        bool overwrite,
        long? maxTotalBytes = null,
        Action<long, int>? onProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(wireStream);
        ArgumentException.ThrowIfNullOrWhiteSpace(destRootDirectory);

        var destRootFull = Path.GetFullPath(destRootDirectory);
        if (File.Exists(destRootFull))
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.FileExists,
                $"Destination path '{destRootFull}' already exists as a regular file.");
        }

        Directory.CreateDirectory(destRootFull);
        var destRootReal = AgentPolicyEvaluator.ResolvePathWithSymlinks(destRootFull);

        var filesTransferred = 0;
        var entryCount = 0;
        long extractedFileBytes = 0;
        var directoryMtimes = new List<(string Path, DateTimeOffset Mtime)>();
        var copyBuffer = ArrayPool<byte>.Shared.Rent(DefaultCopyBufferBytes);

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            Stream uncompressedSource = wireStream;
            GZipStream? gzip = null;
            if (useGzip)
            {
                gzip = new GZipStream(wireStream, CompressionMode.Decompress, leaveOpen: true);
                uncompressedSource = gzip;
            }

            long uncompressedTarBytes;
            try
            {
                await using var hashingStream = new HashingReadStream(uncompressedSource, hash, leaveOpen: true);
                await using (var tarReader = new TarReader(hashingStream, leaveOpen: true))
                {
                    while (await tarReader.GetNextEntryAsync(copyData: false, cancellationToken).ConfigureAwait(false) is { } entry)
                    {
                        cancellationToken.ThrowIfCancellationRequested();

                        entryCount++;
                        if (entryCount > MirrorProtocolConstants.MaxDirectoryEntries)
                        {
                            throw new MirrorProtocolException(
                                MirrorErrorCodes.FileTooLarge,
                                $"Archive exceeded maximum permitted entry count ({MirrorProtocolConstants.MaxDirectoryEntries}).");
                        }

                        var isDir = entry.EntryType == TarEntryType.Directory;
                        var isFile = entry.EntryType is TarEntryType.RegularFile or TarEntryType.V7RegularFile;
                        if (!isDir && !isFile)
                        {
                            throw new MirrorProtocolException(
                                MirrorErrorCodes.PathDenied,
                                $"Tar entry '{entry.Name}' has forbidden entry type '{entry.EntryType}'. Symbolic links, hard links, and device nodes are rejected.");
                        }

                        var targetPath = ValidateTarEntryPath(destRootFull, destRootReal, entry.Name, isDir, out var isRootDir);

                        if (isDir)
                        {
                            if (!isRootDir)
                            {
                                if (File.Exists(targetPath))
                                {
                                    throw new MirrorProtocolException(
                                        MirrorErrorCodes.FileExists,
                                        $"Cannot create directory '{targetPath}' because a regular file already exists at that path.");
                                }

                                Directory.CreateDirectory(targetPath);
                                var verifiedDir = AgentPolicyEvaluator.ResolvePathWithSymlinks(targetPath);
                                if (!IsPathInsideRoot(destRootReal, verifiedDir))
                                {
                                    throw new MirrorProtocolException(
                                        MirrorErrorCodes.PathDenied,
                                        $"Directory '{entry.Name}' escaped destination root via symbolic link.");
                                }

                                ApplySafeUnixModeBestEffort(verifiedDir, entry.Mode, isDirectory: true);
                                if (entry.ModificationTime > DateTimeOffset.UnixEpoch)
                                {
                                    directoryMtimes.Add((verifiedDir, entry.ModificationTime));
                                }
                            }

                            continue;
                        }

                        // Regular file
                        if (Directory.Exists(targetPath))
                        {
                            throw new MirrorProtocolException(
                                MirrorErrorCodes.IsDirectory,
                                $"Cannot write file '{targetPath}' because a directory already exists at that path.");
                        }

                        if (!overwrite && File.Exists(targetPath))
                        {
                            throw new MirrorProtocolException(
                                MirrorErrorCodes.FileExists,
                                $"Destination file '{targetPath}' already exists. Pass --overwrite to replace existing files.");
                        }

                        if (entry.Length < 0)
                        {
                            throw new MirrorProtocolException(
                                MirrorErrorCodes.InvalidRequest,
                                $"Tar entry '{entry.Name}' has invalid negative length ({entry.Length}).");
                        }

                        if (maxTotalBytes is > 0 && extractedFileBytes + entry.Length > maxTotalBytes.Value)
                        {
                            throw new MirrorProtocolException(
                                MirrorErrorCodes.FileTooLarge,
                                $"Archive extracted size exceeds maximum permitted limit ({maxTotalBytes.Value} bytes).");
                        }

                        var parentDir = Path.GetDirectoryName(targetPath);
                        if (!string.IsNullOrEmpty(parentDir))
                        {
                            Directory.CreateDirectory(parentDir);
                            var verifiedParent = AgentPolicyEvaluator.ResolvePathWithSymlinks(parentDir);
                            if (!IsPathInsideRoot(destRootReal, verifiedParent))
                            {
                                throw new MirrorProtocolException(
                                    MirrorErrorCodes.PathDenied,
                                    $"Parent directory of '{entry.Name}' escaped destination root via symbolic link.");
                            }
                        }

                        var partPath = FileTransferHelpers.GetPartFilePath(targetPath);
                        var committed = false;
                        try
                        {
                            await using (var partStream = new FileStream(
                                partPath,
                                FileMode.Create,
                                FileAccess.Write,
                                FileShare.None,
                                bufferSize: DefaultCopyBufferBytes,
                                useAsync: true))
                            {
                                FileTransferHelpers.SetUnixMode0600BestEffort(partPath);
                                if (entry.DataStream is not null)
                                {
                                    while (true)
                                    {
                                        var read = await entry.DataStream
                                            .ReadAsync(copyBuffer.AsMemory(0, copyBuffer.Length), cancellationToken)
                                            .ConfigureAwait(false);
                                        if (read == 0)
                                        {
                                            break;
                                        }

                                        extractedFileBytes += read;
                                        if (maxTotalBytes is > 0 && extractedFileBytes > maxTotalBytes.Value)
                                        {
                                            throw new MirrorProtocolException(
                                                MirrorErrorCodes.FileTooLarge,
                                                $"Archive extracted size ({extractedFileBytes} bytes) exceeded limit ({maxTotalBytes.Value} bytes).");
                                        }

                                        await partStream.WriteAsync(copyBuffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                                    }
                                }

                                await partStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                            }

                            if (!FileTransferHelpers.TryCommitPartAtomically(partPath, targetPath, overwrite))
                            {
                                throw new MirrorProtocolException(
                                    MirrorErrorCodes.FileExists,
                                    $"Destination file '{targetPath}' already exists. Pass --overwrite to replace existing files.");
                            }

                            committed = true;
                        }
                        finally
                        {
                            if (!committed)
                            {
                                TryDeleteFileBestEffort(partPath);
                            }
                        }

                        ApplySafeUnixModeBestEffort(targetPath, entry.Mode, isDirectory: false);
                        if (entry.ModificationTime > DateTimeOffset.UnixEpoch)
                        {
                            FileTransferHelpers.ApplyMtimeBestEffort(targetPath, entry.ModificationTime.ToUnixTimeMilliseconds());
                        }

                        filesTransferred++;
                        onProgress?.Invoke(extractedFileBytes, filesTransferred);
                    }
                }

                // Drain trailing tar EOF zero blocks (and gzip footer/CRC32) so uncompressed Tar SHA-256 matches sender byte-for-byte.
                while (await hashingStream.ReadAsync(copyBuffer.AsMemory(0, copyBuffer.Length), cancellationToken).ConfigureAwait(false) > 0)
                {
                    // Draining remaining tar padding bytes through HashingReadStream.
                }

                uncompressedTarBytes = hashingStream.TotalBytes;
            }
            finally
            {
                if (gzip is not null)
                {
                    await gzip.DisposeAsync().ConfigureAwait(false);
                }
            }

            // Apply directory timestamps in reverse order (deepest first) so creating children does not clobber parent mtime.
            for (var i = directoryMtimes.Count - 1; i >= 0; i--)
            {
                try
                {
                    Directory.SetLastWriteTimeUtc(directoryMtimes[i].Path, directoryMtimes[i].Mtime.UtcDateTime);
                }
                catch
                {
                    // Best-effort directory mtime preservation.
                }
            }

            var computedSha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            return new ArchiveExtractSummary(
                filesTransferred,
                extractedFileBytes,
                uncompressedTarBytes,
                computedSha256);
        }
        catch (InvalidDataException ex)
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.ChecksumMismatch,
                $"Corrupt compressed or tar archive stream: {ex.Message}",
                ex);
        }
        catch (EndOfStreamException ex)
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.ChecksumMismatch,
                $"Truncated archive stream: {ex.Message}",
                ex);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(copyBuffer);
        }
    }

    /// <summary>
    /// Decompresses a gzip-compressed single-file stream from <paramref name="wireStream"/> into
    /// <paramref name="partPath"/> while computing the uncompressed SHA-256 and enforcing <paramref name="expectedFileSize"/>.
    /// </summary>
    public static async Task<SingleFileGzipSummary> DecompressSingleFileFromStreamAsync(
        Stream wireStream,
        string partPath,
        long expectedFileSize,
        Action<long>? onUncompressedProgress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(wireStream);
        ArgumentException.ThrowIfNullOrWhiteSpace(partPath);

        var copyBuffer = ArrayPool<byte>.Shared.Rent(DefaultCopyBufferBytes);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long decompressedBytes = 0;

        try
        {
            await using var gzip = new GZipStream(wireStream, CompressionMode.Decompress, leaveOpen: true);
            await using var partStream = new FileStream(
                partPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: DefaultCopyBufferBytes,
                useAsync: true);

            FileTransferHelpers.SetUnixMode0600BestEffort(partPath);

            while (true)
            {
                var read = await gzip.ReadAsync(copyBuffer.AsMemory(0, copyBuffer.Length), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                decompressedBytes += read;
                if (expectedFileSize >= 0 && decompressedBytes > expectedFileSize)
                {
                    throw new MirrorProtocolException(
                        MirrorErrorCodes.FileTooLarge,
                        $"Decompressed file size ({decompressedBytes} bytes) exceeded declared fileSize ({expectedFileSize} bytes).");
                }

                hash.AppendData(copyBuffer, 0, read);
                await partStream.WriteAsync(copyBuffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                onUncompressedProgress?.Invoke(decompressedBytes);
            }

            await partStream.FlushAsync(cancellationToken).ConfigureAwait(false);
            var sha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            return new SingleFileGzipSummary(decompressedBytes, sha256, 0);
        }
        catch (InvalidDataException ex)
        {
            throw new MirrorProtocolException(
                MirrorErrorCodes.ChecksumMismatch,
                $"Corrupt gzip stream during file transfer: {ex.Message}",
                ex);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(copyBuffer);
        }
    }

    /// <summary>
    /// Creates a bounded producer/consumer byte-chunk bridge for concurrent network reception and
    /// background decompression/tar extraction.
    /// </summary>
    public static ChannelStreamBridge CreateBridge(int capacity = BoundedChannelChunks, int writeChunkSize = DefaultCopyBufferBytes) =>
        new(capacity, writeChunkSize);

    private static async Task<long> DrainChannelToChunksAsync(
        ChannelReader<byte[]> reader,
        Func<ReadOnlyMemory<byte>, bool, CancellationToken, ValueTask> emitChunkAsync,
        CancellationToken cancellationToken)
    {
        long totalWireBytes = 0;
        byte[]? pending = null;

        await foreach (var chunk in reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
        {
            if (chunk.Length == 0)
            {
                continue;
            }

            if (pending is not null)
            {
                await emitChunkAsync(pending, false, cancellationToken).ConfigureAwait(false);
                totalWireBytes += pending.Length;
            }

            pending = chunk;
        }

        if (pending is not null)
        {
            await emitChunkAsync(pending, true, cancellationToken).ConfigureAwait(false);
            totalWireBytes += pending.Length;
        }
        else
        {
            await emitChunkAsync(ReadOnlyMemory<byte>.Empty, true, cancellationToken).ConfigureAwait(false);
        }

        return totalWireBytes;
    }

    private static bool HasWindowsDrivePrefix(string value) =>
        value.Length >= 2 && char.IsAsciiLetter(value[0]) && value[1] == ':';

    private static bool IsPathInsideRoot(string rootFullPath, string candidateFullPath)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var normalizedRoot = rootFullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var normalizedCandidate = candidateFullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

        if (string.Equals(normalizedCandidate, normalizedRoot, comparison))
        {
            return true;
        }

        var prefix = normalizedRoot.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedRoot
            : normalizedRoot + Path.DirectorySeparatorChar;
        return normalizedCandidate.StartsWith(prefix, comparison);
    }

    private static UnixFileMode ReadSafeUnixMode(string path, bool isDirectory)
    {
        if (OperatingSystem.IsWindows())
        {
            return isDirectory ? DefaultDirMode : DefaultFileMode;
        }

        try
        {
            var raw = File.GetUnixFileMode(path);
            var safe = raw & SafePermissionMask;
            if (safe == UnixFileMode.None)
            {
                return isDirectory ? DefaultDirMode : DefaultFileMode;
            }

            return safe;
        }
        catch
        {
            return isDirectory ? DefaultDirMode : DefaultFileMode;
        }
    }

    private static void ApplySafeUnixModeBestEffort(string path, UnixFileMode tarMode, bool isDirectory)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            var safe = tarMode & SafePermissionMask;
            if (safe == UnixFileMode.None)
            {
                safe = isDirectory ? DefaultDirMode : DefaultFileMode;
            }
            else
            {
                // Always retain owner read/write (and execute for dirs) so subsequent entries can be extracted.
                safe |= UnixFileMode.UserRead | UnixFileMode.UserWrite;
                if (isDirectory)
                {
                    safe |= UnixFileMode.UserExecute;
                }
            }

            File.SetUnixFileMode(path, safe);
        }
        catch
        {
            // Best-effort on filesystems without POSIX mode bits.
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

    /// <summary>
    /// Bounded producer/consumer byte-chunk bridge supporting both synchronous and asynchronous <see cref="Stream"/> views.
    /// </summary>
    public sealed class ChannelStreamBridge
    {
        private readonly Channel<byte[]> _channel;
        private readonly int _chunkSize;
        private volatile Exception? _readerError;

        internal ChannelStreamBridge(int capacity, int chunkSize)
        {
            _chunkSize = Math.Max(1024, chunkSize);
            _channel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(Math.Max(2, capacity))
            {
                SingleReader = true,
                SingleWriter = true,
                FullMode = BoundedChannelFullMode.Wait,
                AllowSynchronousContinuations = false,
            });
        }

        /// <summary>Gets the underlying chunk reader.</summary>
        public ChannelReader<byte[]> Reader => _channel.Reader;

        /// <summary>Enqueues an already-allocated byte chunk directly into the bridge.</summary>
        public async ValueTask WriteChunkAsync(byte[] chunk, CancellationToken cancellationToken)
        {
            if (_readerError is not null)
            {
                throw _readerError;
            }

            await _channel.Writer.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>Marks the writer side complete (optionally propagating an exception to the reader).</summary>
        public void CompleteWriter(Exception? error = null)
        {
            _channel.Writer.TryComplete(error);
        }

        /// <summary>Marks the reader side faulted and drains buffered items so any blocked writer unblocks immediately.</summary>
        public void FailReader(Exception error)
        {
            _readerError = error;
            _channel.Writer.TryComplete(error);
            while (_channel.Reader.TryRead(out _))
            {
                // Drain to unblock pending WaitToWriteAsync.
            }
        }

        /// <summary>Creates a buffered writable <see cref="Stream"/> feeding chunks into this bridge.</summary>
        public Stream CreateWriteStream(CancellationToken cancellationToken) =>
            new ChannelWriteStream(this, _chunkSize, cancellationToken);

        /// <summary>Creates a readable <see cref="Stream"/> draining chunks from this bridge.</summary>
        public Stream CreateReadStream(CancellationToken cancellationToken) =>
            new ChannelReadStream(this, cancellationToken);

        internal Exception? ReaderError => _readerError;

        internal ChannelWriter<byte[]> Writer => _channel.Writer;
    }

    private sealed class ChannelWriteStream : Stream
    {
        private readonly ChannelStreamBridge _bridge;
        private readonly int _chunkSize;
        private readonly CancellationToken _ct;
        private byte[] _buffer;
        private int _buffered;

        public ChannelWriteStream(ChannelStreamBridge bridge, int chunkSize, CancellationToken ct)
        {
            _bridge = bridge;
            _chunkSize = chunkSize;
            _ct = ct;
            _buffer = new byte[chunkSize];
        }

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count) =>
            WriteAsync(buffer.AsMemory(offset, count), _ct).AsTask().GetAwaiter().GetResult();

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.IsEmpty)
            {
                return;
            }

            WriteAsync(buffer.ToArray(), _ct).AsTask().GetAwaiter().GetResult();
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_ct, cancellationToken);
            var offset = 0;
            while (offset < buffer.Length)
            {
                if (_bridge.ReaderError is not null)
                {
                    throw _bridge.ReaderError;
                }

                var space = _chunkSize - _buffered;
                var toCopy = Math.Min(space, buffer.Length - offset);
                buffer.Slice(offset, toCopy).Span.CopyTo(_buffer.AsSpan(_buffered, toCopy));
                _buffered += toCopy;
                offset += toCopy;

                if (_buffered == _chunkSize)
                {
                    var full = _buffer;
                    _buffer = new byte[_chunkSize];
                    _buffered = 0;
                    await _bridge.Writer.WriteAsync(full, linked.Token).ConfigureAwait(false);
                }
            }
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() => FlushAsync(_ct).GetAwaiter().GetResult();

        public override async Task FlushAsync(CancellationToken cancellationToken)
        {
            if (_buffered <= 0)
            {
                return;
            }

            if (_bridge.ReaderError is not null)
            {
                throw _bridge.ReaderError;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_ct, cancellationToken);
            var partial = new byte[_buffered];
            Buffer.BlockCopy(_buffer, 0, partial, 0, _buffered);
            _buffered = 0;
            await _bridge.Writer.WriteAsync(partial, linked.Token).ConfigureAwait(false);
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }

    private sealed class ChannelReadStream : Stream
    {
        private readonly ChannelStreamBridge _bridge;
        private readonly CancellationToken _ct;
        private byte[]? _current;
        private int _offset;

        public ChannelReadStream(ChannelStreamBridge bridge, CancellationToken ct)
        {
            _bridge = bridge;
            _ct = ct;
        }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            ReadAsync(buffer.AsMemory(offset, count), _ct).AsTask().GetAwaiter().GetResult();

        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty)
            {
                return 0;
            }

            var tmp = ArrayPool<byte>.Shared.Rent(buffer.Length);
            try
            {
                var read = ReadAsync(tmp.AsMemory(0, buffer.Length), _ct).AsTask().GetAwaiter().GetResult();
                tmp.AsSpan(0, read).CopyTo(buffer);
                return read;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(tmp);
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty)
            {
                return 0;
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(_ct, cancellationToken);
            while (_current is null || _offset >= _current.Length)
            {
                if (!await _bridge.Reader.WaitToReadAsync(linked.Token).ConfigureAwait(false))
                {
                    return 0;
                }

                if (_bridge.Reader.TryRead(out var next))
                {
                    if (next.Length == 0)
                    {
                        continue;
                    }

                    _current = next;
                    _offset = 0;
                    break;
                }
            }

            var available = _current!.Length - _offset;
            var toCopy = Math.Min(available, buffer.Length);
            _current.AsSpan(_offset, toCopy).CopyTo(buffer.Span);
            _offset += toCopy;
            if (_offset >= _current.Length)
            {
                _current = null;
                _offset = 0;
            }

            return toCopy;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class HashingWriteStream : Stream
    {
        private readonly Stream _inner;
        private readonly IncrementalHash _hash;
        private readonly bool _leaveOpen;

        public HashingWriteStream(Stream inner, IncrementalHash hash, bool leaveOpen)
        {
            _inner = inner;
            _hash = hash;
            _leaveOpen = leaveOpen;
        }

        public long TotalBytes { get; private set; }

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => TotalBytes;

        public override long Position
        {
            get => TotalBytes;
            set => throw new NotSupportedException();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count <= 0)
            {
                return;
            }

            _hash.AppendData(buffer, offset, count);
            TotalBytes += count;
            _inner.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (buffer.IsEmpty)
            {
                return;
            }

            _hash.AppendData(buffer);
            TotalBytes += buffer.Length;
            _inner.Write(buffer);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (buffer.IsEmpty)
            {
                return;
            }

            _hash.AppendData(buffer.Span);
            TotalBytes += buffer.Length;
            await _inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() => _inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) => _inner.FlushAsync(cancellationToken);

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_leaveOpen)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private sealed class HashingReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly IncrementalHash _hash;
        private readonly bool _leaveOpen;

        public HashingReadStream(Stream inner, IncrementalHash hash, bool leaveOpen)
        {
            _inner = inner;
            _hash = hash;
            _leaveOpen = leaveOpen;
        }

        public long TotalBytes { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => TotalBytes;
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = _inner.Read(buffer, offset, count);
            if (read > 0)
            {
                _hash.AppendData(buffer, offset, read);
                TotalBytes += read;
            }

            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            var read = _inner.Read(buffer);
            if (read > 0)
            {
                _hash.AppendData(buffer[..read]);
                TotalBytes += read;
            }

            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var read = await _inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read > 0)
            {
                _hash.AppendData(buffer.Span[..read]);
                TotalBytes += read;
            }

            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_leaveOpen)
            {
                _inner.Dispose();
            }

            base.Dispose(disposing);
        }
    }
}
