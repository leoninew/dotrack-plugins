using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Dotrack.Abstractions.Commands;
using Dotrack.Plugin.Mirror.Policy;
using Dotrack.Plugin.Mirror.Protocol;

namespace Dotrack.Plugin.Mirror.Transfer;

/// <summary>
/// Shared file-transfer utilities for deterministic sibling <c>.part</c> naming,
/// incremental SHA-256 verification, size parsing, disk-space checks, and atomic commit.
/// </summary>
public static class FileTransferHelpers
{
    private const int HashBufferBytes = 131_072;

    /// <summary>
    /// File extensions already compressed where single-file <c>--compress</c> automatically downgrades to
    /// <c>compression="none"</c> unless <c>--compress-force</c> is specified (<c>SPEC.md</c> §12.4).
    /// </summary>
    public static IReadOnlySet<string> IncompressibleExtensions { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".zip",
        ".gz",
        ".tgz",
        ".bz2",
        ".xz",
        ".zst",
        ".7z",
        ".rar",
        ".nupkg",
        ".jpg",
        ".jpeg",
        ".png",
        ".webp",
        ".gif",
        ".mp3",
        ".mp4",
        ".mkv",
        ".pdf",
        ".woff2",
    };

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="filePath"/> has an already-compressed file extension.
    /// </summary>
    public static bool IsIncompressibleExtension(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return false;
        }

        var ext = Path.GetExtension(filePath.Trim());
        return !string.IsNullOrEmpty(ext) && IncompressibleExtensions.Contains(ext);
    }

    /// <summary>
    /// Resolves the effective <c>compression</c> value (<c>"none"</c> or <c>"gzip"</c>) for a single-file transfer,
    /// honoring smart extension skipping unless <paramref name="compressForce"/> is set.
    /// </summary>
    public static string ResolveSingleFileCompression(string? filePath, bool compress, bool compressForce)
    {
        if (compressForce)
        {
            return MirrorProtocolConstants.FileCompressionGzip;
        }

        if (!compress)
        {
            return MirrorProtocolConstants.FileCompressionNone;
        }

        return IsIncompressibleExtension(filePath)
            ? MirrorProtocolConstants.FileCompressionNone
            : MirrorProtocolConstants.FileCompressionGzip;
    }

    /// <summary>
    /// Parses repeatable or comma-separated <c>--exclude</c> glob patterns and enforces
    /// <see cref="MirrorProtocolConstants.MaxDirectoryExcludePatterns"/>.
    /// </summary>
    public static IReadOnlyList<string>? ParseExcludePatterns(string[]? rawExcludes, string commandName)
    {
        if (rawExcludes is null || rawExcludes.Length == 0)
        {
            return null;
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in rawExcludes)
        {
            if (string.IsNullOrWhiteSpace(item))
            {
                continue;
            }

            foreach (var part in item.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (part.Length == 0)
                {
                    continue;
                }

                if (seen.Add(part))
                {
                    result.Add(part);
                }
            }
        }

        if (result.Count > MirrorProtocolConstants.MaxDirectoryExcludePatterns)
        {
            throw new CommandUsageException(
                $"Too many --exclude patterns ({result.Count}); maximum allowed is {MirrorProtocolConstants.MaxDirectoryExcludePatterns}.",
                commandName,
                "--exclude");
        }

        return result.Count > 0 ? result : null;
    }

    /// <summary>
    /// Computes the deterministic sibling hidden <c>.part</c> path for <paramref name="targetFullPath"/>:
    /// <c>.mirror-&lt;sha256(normalizedTarget)[..12]&gt;.part</c> in the same directory so atomic
    /// <see cref="File.Move(string, string, bool)"/> never crosses filesystem boundaries.
    /// Existing ancestor symlinks on the parent directory (such as macOS <c>/var -&gt; /private/var</c>)
    /// are canonicalized so agent and client/test paths to the same physical file produce identical <c>.part</c> names.
    /// </summary>
    public static string GetPartFilePath(string targetFullPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetFullPath);

        var normalized = Path.GetFullPath(targetFullPath);
        var directory = Path.GetDirectoryName(normalized) ?? Environment.CurrentDirectory;
        var fileName = Path.GetFileName(normalized);

        string canonicalDirectory;
        try
        {
            canonicalDirectory = AgentPolicyEvaluator.ResolvePathWithSymlinks(directory);
        }
        catch (IOException)
        {
            canonicalDirectory = directory;
        }
        catch (UnauthorizedAccessException)
        {
            canonicalDirectory = directory;
        }

        var canonicalTarget = string.IsNullOrEmpty(fileName)
            ? canonicalDirectory
            : Path.Combine(canonicalDirectory, fileName);
        var hashInput = OperatingSystem.IsWindows() ? canonicalTarget.ToLowerInvariant() : canonicalTarget;
        var hashHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hashInput))).ToLowerInvariant();
        return Path.Combine(canonicalDirectory, $".mirror-{hashHex[..12]}.part");
    }

    /// <summary>
    /// Clamps a requested file transfer chunk size into <c>[MinFileChunkBytes, MaxFileChunkBytes]</c>.
    /// </summary>
    public static int ClampChunkSize(int requested)
    {
        if (requested <= 0)
        {
            return MirrorProtocolConstants.DefaultFileChunkBytes;
        }

        return Math.Clamp(requested, MirrorProtocolConstants.MinFileChunkBytes, MirrorProtocolConstants.MaxFileChunkBytes);
    }

    /// <summary>
    /// Clamps a requested file transfer sliding window into <c>[MinFileWindowBytes, MaxFileWindowBytes]</c>.
    /// </summary>
    public static int ClampWindowBytes(int requested)
    {
        if (requested <= 0)
        {
            return MirrorProtocolConstants.DefaultFileWindowBytes;
        }

        return Math.Clamp(requested, MirrorProtocolConstants.MinFileWindowBytes, MirrorProtocolConstants.MaxFileWindowBytes);
    }

    /// <summary>
    /// Parses a CLI byte size string supporting raw integers or <c>k/kb/kib/m/mb/mib</c> suffixes
    /// and validates the inclusive <c>[minValue, maxValue]</c> range.
    /// </summary>
    public static int ParseByteSizeOption(
        string? raw,
        int defaultValue,
        int minValue,
        int maxValue,
        string commandName,
        string optionName)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return defaultValue;
        }

        var text = raw.Trim();
        long multiplier = 1;
        string numberPart = text;

        if (text.EndsWith("mib", StringComparison.OrdinalIgnoreCase))
        {
            multiplier = 1024L * 1024L;
            numberPart = text[..^3];
        }
        else if (text.EndsWith("mb", StringComparison.OrdinalIgnoreCase))
        {
            multiplier = 1024L * 1024L;
            numberPart = text[..^2];
        }
        else if (text.EndsWith('m') || text.EndsWith('M'))
        {
            multiplier = 1024L * 1024L;
            numberPart = text[..^1];
        }
        else if (text.EndsWith("kib", StringComparison.OrdinalIgnoreCase))
        {
            multiplier = 1024L;
            numberPart = text[..^3];
        }
        else if (text.EndsWith("kb", StringComparison.OrdinalIgnoreCase))
        {
            multiplier = 1024L;
            numberPart = text[..^2];
        }
        else if (text.EndsWith('k') || text.EndsWith('K'))
        {
            multiplier = 1024L;
            numberPart = text[..^1];
        }

        if (!long.TryParse(numberPart.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ||
            parsed <= 0)
        {
            throw new CommandUsageException(
                $"Invalid value '{raw}' for {optionName}. Expected a positive byte count (for example, 256k, 2m, or 262144).",
                commandName,
                optionName);
        }

        long bytes;
        try
        {
            bytes = checked(parsed * multiplier);
        }
        catch (OverflowException)
        {
            throw new CommandUsageException(
                $"Value '{raw}' for {optionName} is too large.",
                commandName,
                optionName);
        }

        if (bytes < minValue || bytes > maxValue)
        {
            throw new CommandUsageException(
                $"{optionName} must be between {minValue} and {maxValue} bytes (got {bytes}).",
                commandName,
                optionName);
        }

        return (int)bytes;
    }

    /// <summary>
    /// Computes the lowercase 64-character hex SHA-256 of the first <paramref name="prefixBytes"/> bytes of
    /// <paramref name="filePath"/> and returns an active <see cref="IncrementalHash"/> already fed with that prefix.
    /// </summary>
    public static async Task<(IncrementalHash Hash, string PrefixSha256Hex)> SeedIncrementalHashFromFileAsync(
        string filePath,
        long prefixBytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentOutOfRangeException.ThrowIfNegative(prefixBytes);

        var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        try
        {
            if (prefixBytes > 0)
            {
                await using var stream = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite,
                    bufferSize: HashBufferBytes,
                    useAsync: true);

                var buffer = new byte[HashBufferBytes];
                long remaining = prefixBytes;
                while (remaining > 0)
                {
                    var toRead = (int)Math.Min(buffer.Length, remaining);
                    var read = await stream.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                    if (read == 0)
                    {
                        throw new EndOfStreamException($"File '{filePath}' ended before expected prefix length {prefixBytes}.");
                    }

                    hash.AppendData(buffer, 0, read);
                    remaining -= read;
                }
            }

            var snapshot = hash.GetCurrentHash();
            return (hash, Convert.ToHexString(snapshot).ToLowerInvariant());
        }
        catch
        {
            hash.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Computes the lowercase 64-character hex SHA-256 of the first <paramref name="byteCount"/> bytes of <paramref name="filePath"/>.
    /// </summary>
    public static async Task<string> ComputePrefixSha256Async(
        string filePath,
        long byteCount,
        CancellationToken cancellationToken = default)
    {
        var (hash, hex) = await SeedIncrementalHashFromFileAsync(filePath, byteCount, cancellationToken).ConfigureAwait(false);
        hash.Dispose();
        return hex;
    }

    /// <summary>
    /// Extracts the leaf file name from a remote path that may use either POSIX <c>'/'</c> or Windows <c>'\'</c> separators.
    /// </summary>
    public static string ExtractRemoteFileName(string remotePath)
    {
        if (string.IsNullOrWhiteSpace(remotePath))
        {
            return string.Empty;
        }

        var trimmed = remotePath.Trim().TrimEnd('/', '\\');
        var lastSep = trimmed.LastIndexOfAny(['/', '\\']);
        return lastSep >= 0 ? trimmed[(lastSep + 1)..] : trimmed;
    }

    /// <summary>
    /// Attempts to query available free disk space in bytes on the filesystem containing <paramref name="path"/>.
    /// Returns <see langword="null"/> if the platform cannot determine free space.
    /// </summary>
    public static long? TryGetAvailableFreeSpace(string path)
    {
        try
        {
            var fullPath = Path.GetFullPath(path);
            var root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrWhiteSpace(root))
            {
                return null;
            }

            var drive = new DriveInfo(root);
            return drive.IsReady ? drive.AvailableFreeSpace : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Applies Unix <c>0600</c> owner-only read/write permissions to <paramref name="filePath"/> on non-Windows hosts.
    /// </summary>
    public static void SetUnixMode0600BestEffort(string filePath)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(filePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch
        {
            // Best-effort on filesystems without POSIX mode bits.
        }
    }

    /// <summary>
    /// Applies modification time in UTC Unix milliseconds to <paramref name="filePath"/> on a best-effort basis.
    /// </summary>
    public static void ApplyMtimeBestEffort(string filePath, long? mtimeUnixMs)
    {
        if (mtimeUnixMs is null or <= 0)
        {
            return;
        }

        try
        {
            var utc = DateTimeOffset.FromUnixTimeMilliseconds(mtimeUnixMs.Value).UtcDateTime;
            File.SetLastWriteTimeUtc(filePath, utc);
        }
        catch
        {
            // Ignore invalid timestamps or permission errors.
        }
    }

    /// <summary>
    /// Atomically commits <paramref name="partPath"/> to <paramref name="targetPath"/> while enforcing the
    /// <paramref name="overwrite"/> guard. Returns <see langword="false"/> if the target already exists and
    /// <paramref name="overwrite"/> is <see langword="false"/>.
    /// </summary>
    public static bool TryCommitPartAtomically(string partPath, string targetPath, bool overwrite)
    {
        if (!overwrite && File.Exists(targetPath))
        {
            return false;
        }

        try
        {
            File.Move(partPath, targetPath, overwrite: overwrite);
            return true;
        }
        catch (IOException) when (!overwrite && File.Exists(targetPath))
        {
            return false;
        }
    }

    /// <summary>
    /// Formats a byte count into a concise human-readable IEC unit string (for example, <c>473.1 MiB</c>).
    /// </summary>
    public static string FormatBytes(double bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes.ToString("0", CultureInfo.InvariantCulture)} B";
        }

        string[] units = ["KiB", "MiB", "GiB", "TiB"];
        var value = bytes / 1024.0;
        var unitIdx = 0;
        while (value >= 1024.0 && unitIdx < units.Length - 1)
        {
            value /= 1024.0;
            unitIdx++;
        }

        var format = value >= 100 ? "0.0" : value >= 10 ? "0.0" : "0.00";
        return $"{value.ToString(format, CultureInfo.InvariantCulture)} {units[unitIdx]}";
    }
}
