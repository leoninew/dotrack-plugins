using System.Text;
using System.Text.Json;
using Dotrack.Plugin.Mirror.Protocol;

namespace Dotrack.Plugin.Mirror.Agent;

/// <summary>
/// Structured non-sensitive audit entry persisted as one JSON line to <c>&lt;DataDir&gt;/mirror/audit.jsonl</c>.
/// Never contains <c>callerToken</c>, <c>deviceAuthToken</c>, private key seeds, or environment variable values.
/// </summary>
public sealed record MirrorAuditEntry
{
    /// <summary>UTC ISO-8601 timestamp when the audit record was recorded.</summary>
    public string Timestamp { get; init; } = DateTimeOffset.UtcNow.ToString("O");

    /// <summary>Execution request identifier.</summary>
    public string RequestId { get; init; } = string.Empty;

    /// <summary>Agent identifier handling the request.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Tunnel session generation.</summary>
    public long Generation { get; init; }

    /// <summary>Execution outcome (<c>completed</c>, <c>caller_auth_failed</c>, <c>max_streams_reached</c>, etc.).</summary>
    public string Outcome { get; init; } = string.Empty;

    /// <summary>Command and arguments requested.</summary>
    public IReadOnlyList<string> Argv { get; init; } = [];

    /// <summary>Whether shell execution mode was requested.</summary>
    public bool Shell { get; init; }

    /// <summary>Optional working directory requested.</summary>
    public string? Cwd { get; init; }

    /// <summary>Names (keys only, never values) of extra environment variables supplied.</summary>
    public IReadOnlyList<string>? EnvKeys { get; init; }

    /// <summary>Process exit code when execution finished.</summary>
    public int? ExitCode { get; init; }

    /// <summary>Total execution duration in milliseconds.</summary>
    public long DurationMs { get; init; }

    /// <summary>Whether execution was terminated due to timeout.</summary>
    public bool TimedOut { get; init; }

    /// <summary>Whether execution was cancelled by signal or reset.</summary>
    public bool Cancelled { get; init; }

    /// <summary>Optional canonical protocol error code.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>Client device identifier when authorized via Stage 2 device auth.</summary>
    public string? ClientDeviceId { get; init; }

    /// <summary>Trust grant identifier when authorized via Stage 2 device auth.</summary>
    public string? GrantId { get; init; }

    /// <summary>Authentication method used (<c>device</c>, <c>token</c>, or <c>none</c>).</summary>
    public string? AuthMethod { get; init; }

    /// <summary>Optional Stage 3 policy denial explanation recorded when execution is blocked by policy.</summary>
    public string? PolicyReason { get; init; }

    /// <summary>Optional Stage 5 action identifier (<c>file_upload</c> or <c>file_download</c>).</summary>
    public string? Action { get; init; }

    /// <summary>Optional canonical remote file path for file transfer events.</summary>
    public string? RemotePath { get; init; }

    /// <summary>Optional complete file size in bytes for file transfer events.</summary>
    public long? BytesTotal { get; init; }

    /// <summary>Optional bytes newly transferred during this session.</summary>
    public long? BytesTransferred { get; init; }

    /// <summary>Optional resume starting byte offset for file transfer events.</summary>
    public long? ResumedFrom { get; init; }

    /// <summary>Optional indicator of whether end-to-end encryption was active.</summary>
    public bool? E2ee { get; init; }
}

/// <summary>
/// Thread-safe append-only JSONL audit writer for <c>mirror agent</c>.
/// Enforces <c>0600</c> file permissions on Unix systems.
/// </summary>
public sealed class AuditLogWriter : IDisposable
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private int _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="AuditLogWriter"/> class targeting <paramref name="filePath"/>.
    /// </summary>
    public AuditLogWriter(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        FilePath = filePath;
    }

    /// <summary>Gets the full path of the audit JSONL file.</summary>
    public string FilePath { get; }

    /// <summary>
    /// Resolves the canonical audit log path under <paramref name="dataDirectory"/> (<c>&lt;DataDir&gt;/mirror/audit.jsonl</c>).
    /// </summary>
    public static string GetDefaultPath(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        return Path.Combine(dataDirectory, "mirror", "audit.jsonl");
    }

    /// <summary>
    /// Serializes and appends a single <see cref="MirrorAuditEntry"/> line atomically under a lock.
    /// </summary>
    public async Task WriteAsync(MirrorAuditEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var line = JsonSerializer.Serialize(entry, MirrorFrameCodec.JsonOptions) + "\n";
        var bytes = Encoding.UTF8.GetBytes(line);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var directory = Path.GetDirectoryName(FilePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await using var stream = new FileStream(
                FilePath,
                FileMode.Append,
                FileAccess.Write,
                FileShare.ReadWrite,
                bufferSize: 4096,
                useAsync: true);

            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(FilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _writeLock.Dispose();
    }
}
