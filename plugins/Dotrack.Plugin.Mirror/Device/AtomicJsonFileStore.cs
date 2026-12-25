using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dotrack.Plugin.Mirror.Device;

/// <summary>
/// Multi-process-safe atomic JSON file storage utility using same-directory temp files,
/// cross-process lock files, bounded retries on Windows <c>SharingViolation</c>,
/// <see cref="File.Move(string, string, bool)"/> atomic replacement, and Unix <c>0600</c> permissions.
/// </summary>
internal static class AtomicJsonFileStore
{
    private const int MaxIoRetries = 20;
    private const int InitialRetryDelayMs = 15;

    private static readonly ConcurrentDictionary<string, object> InProcessFileLocks =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    internal static JsonSerializerOptions JsonOptions { get; } = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
    };

    /// <summary>
    /// Reads and deserializes a JSON file with shared read access and transient retry handling.
    /// Returns <see langword="default"/> when the file does not exist.
    /// </summary>
    public static T? ReadOrDefault<T>(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        if (!File.Exists(filePath))
        {
            return default;
        }

        for (var attempt = 0; attempt < MaxIoRetries; attempt++)
        {
            try
            {
                if (!File.Exists(filePath))
                {
                    return default;
                }

                using var stream = new FileStream(
                    filePath,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);

                if (stream.Length == 0)
                {
                    return default;
                }

                return JsonSerializer.Deserialize<T>(stream, JsonOptions);
            }
            catch (FileNotFoundException)
            {
                return default;
            }
            catch (DirectoryNotFoundException)
            {
                return default;
            }
            catch (IOException) when (attempt < MaxIoRetries - 1)
            {
                Thread.Sleep(ComputeRetryDelayMs(attempt));
            }
            catch (UnauthorizedAccessException) when (attempt < MaxIoRetries - 1)
            {
                Thread.Sleep(ComputeRetryDelayMs(attempt));
            }
        }

        // Final attempt without swallowing
        using var finalStream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
        return finalStream.Length == 0 ? default : JsonSerializer.Deserialize<T>(finalStream, JsonOptions);
    }

    /// <summary>
    /// Atomically writes <paramref name="value"/> to <paramref name="filePath"/> via a same-directory temp file,
    /// flushing to disk, applying Unix <c>0600</c> mode, and replacing with bounded retry on sharing conflicts.
    /// </summary>
    public static void WriteAtomic<T>(string filePath, T value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var directory = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var fileName = Path.GetFileName(filePath);
        var tempPath = Path.Combine(directory ?? ".", $".{fileName}.{Guid.NewGuid():N}.tmp");
        var jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, JsonOptions) + "\n");
        var moved = false;

        try
        {
            using (var stream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096))
            {
                stream.Write(jsonBytes, 0, jsonBytes.Length);
                stream.Flush(flushToDisk: true);
            }

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(tempPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            for (var attempt = 0; attempt < MaxIoRetries; attempt++)
            {
                try
                {
                    File.Move(tempPath, filePath, overwrite: true);
                    moved = true;
                    break;
                }
                catch (IOException) when (attempt < MaxIoRetries - 1)
                {
                    Thread.Sleep(ComputeRetryDelayMs(attempt));
                }
                catch (UnauthorizedAccessException) when (attempt < MaxIoRetries - 1)
                {
                    Thread.Sleep(ComputeRetryDelayMs(attempt));
                }
            }

            if (!moved)
            {
                File.Move(tempPath, filePath, overwrite: true);
                moved = true;
            }
        }
        finally
        {
            if (!moved && File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                    // Best-effort cleanup of temp file.
                }
            }
        }
    }

    /// <summary>
    /// Executes an exclusive cross-process read-modify-write transaction guarded by a sibling <c>.lock</c> file.
    /// </summary>
    public static TResult ExecuteWithFileLock<TResult>(string lockTargetPath, Func<TResult> action)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(lockTargetPath);
        ArgumentNullException.ThrowIfNull(action);

        var directory = Path.GetDirectoryName(lockTargetPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var lockPath = lockTargetPath + ".lock";
        var inProcessGate = InProcessFileLocks.GetOrAdd(Path.GetFullPath(lockPath), static _ => new object());

        lock (inProcessGate)
        {
            FileStream? lockStream = null;

            try
            {
                for (var attempt = 0; attempt < MaxIoRetries * 2; attempt++)
                {
                    try
                    {
                        lockStream = new FileStream(
                            lockPath,
                            FileMode.OpenOrCreate,
                            FileAccess.ReadWrite,
                            FileShare.None);

                        if (!OperatingSystem.IsWindows())
                        {
                            File.SetUnixFileMode(lockPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                        }

                        break;
                    }
                    catch (IOException) when (attempt < (MaxIoRetries * 2) - 1)
                    {
                        Thread.Sleep(ComputeRetryDelayMs(attempt));
                    }
                    catch (UnauthorizedAccessException) when (attempt < (MaxIoRetries * 2) - 1)
                    {
                        Thread.Sleep(ComputeRetryDelayMs(attempt));
                    }
                }

                lockStream ??= new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                return action();
            }
            finally
            {
                lockStream?.Dispose();
            }
        }
    }

    private static int ComputeRetryDelayMs(int attempt)
    {
        return Math.Min(InitialRetryDelayMs * (attempt + 1), 150);
    }
}
