using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Protocol;

namespace Dotrack.Plugin.Mirror.Agent;

/// <summary>
/// Result returned when starting a detached background job via <see cref="DetachedJobManager"/>.
/// </summary>
public sealed record DetachedJobStartResult(
    bool Started,
    JobSummaryPayload? Job,
    string? ErrorCode,
    string? ErrorMessage);

/// <summary>
/// Manages Stage 3 detached background jobs on the mirror agent (<c>--detach</c> and <c>JOB_CONTROL</c>).
/// Persists job metadata and stdout/stderr logs under <c>&lt;DataDir&gt;/mirror/jobs/&lt;jobId&gt;/</c>
/// with Unix <c>0600</c> permissions and survives tunnel disconnects/reconnects.
/// </summary>
public sealed partial class DetachedJobManager : IAsyncDisposable
{
    /// <summary>Default trailing log read size in bytes (64 KiB).</summary>
    public const int DefaultTailBytes = 65536;

    /// <summary>Maximum allowed trailing log read size in bytes (256 KiB).</summary>
    public const int MaxTailBytes = 262144;

    private const int TimeoutExitCode = 124;

    private readonly string _dataDirectory;
    private readonly string _agentId;
    private readonly ConcurrentDictionary<string, ActiveDetachedJob> _activeJobs = new(StringComparer.Ordinal);

    /// <summary>
    /// Initializes a new instance of the <see cref="DetachedJobManager"/> class.
    /// </summary>
    public DetachedJobManager(string dataDirectory, string agentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);

        _dataDirectory = dataDirectory;
        _agentId = agentId;
    }

    [GeneratedRegex("^job_[0-9a-f]{16}$", RegexOptions.CultureInvariant)]
    private static partial Regex JobIdRegex();

    /// <summary>Returns the root jobs directory (<c>&lt;DataDir&gt;/mirror/jobs</c>).</summary>
    public static string GetJobsRootDirectory(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        return Path.Combine(dataDirectory, "mirror", "jobs");
    }

    /// <summary>Returns the persistence directory for a validated <paramref name="jobId"/>.</summary>
    public static string GetJobDirectory(string dataDirectory, string jobId)
    {
        if (!IsValidJobId(jobId))
        {
            throw new ArgumentException($"Invalid jobId '{jobId}'.", nameof(jobId));
        }

        return Path.Combine(GetJobsRootDirectory(dataDirectory), jobId);
    }

    /// <summary>Returns <see langword="true"/> when <paramref name="jobId"/> matches <c>^job_[0-9a-f]{16}$</c>.</summary>
    public static bool IsValidJobId(string? jobId) =>
        !string.IsNullOrEmpty(jobId) && JobIdRegex().IsMatch(jobId);

    /// <summary>
    /// Starts a detached background process, persists its initial metadata to disk, and asynchronously
    /// streams stdout/stderr to <c>0600</c> log files without tying its lifecycle to the tunnel connection.
    /// </summary>
    public Task<DetachedJobStartResult> StartJobAsync(
        ExecOpenPayload open,
        string effectiveWorkDir,
        string? clientDeviceId,
        string? grantId,
        int maxTimeoutSeconds)
    {
        ArgumentNullException.ThrowIfNull(open);
        ArgumentException.ThrowIfNullOrWhiteSpace(effectiveWorkDir);

        var jobId = GenerateJobId();
        var jobDir = GetJobDirectory(_dataDirectory, jobId);
        Directory.CreateDirectory(jobDir);

        var stdoutPath = Path.Combine(jobDir, "stdout.log");
        var stderrPath = Path.Combine(jobDir, "stderr.log");
        var metaPath = Path.Combine(jobDir, "meta.json");

        var startInfo = RemoteProcessExecutor.BuildProcessStartInfo(open, effectiveWorkDir);
        Process process;
        try
        {
            process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                process.Dispose();
                TryCleanupDirectory(jobDir);
                return Task.FromResult(new DetachedJobStartResult(
                    Started: false,
                    Job: null,
                    ErrorCode: MirrorErrorCodes.ExecStartFailed,
                    ErrorMessage: $"Failed to start detached process '{open.Argv[0]}'."));
            }
        }
        catch (Exception ex)
        {
            TryCleanupDirectory(jobDir);
            return Task.FromResult(new DetachedJobStartResult(
                Started: false,
                Job: null,
                ErrorCode: MirrorErrorCodes.ExecStartFailed,
                ErrorMessage: $"Failed to start detached process '{open.Argv[0]}': {ex.Message}"));
        }

        // Detached jobs do not accept interactive stdin.
        try
        {
            process.StandardInput.Close();
        }
        catch
        {
            // Process may have exited immediately.
        }

        var startedTimestamp = Stopwatch.GetTimestamp();
        var startedAt = DateTimeOffset.UtcNow.ToString("O");
        var pid = SafeGetPid(process);

        var initialSummary = new JobSummaryPayload
        {
            JobId = jobId,
            AgentId = _agentId,
            Status = "running",
            Argv = open.Argv.ToArray(),
            Shell = open.Shell,
            Cwd = effectiveWorkDir,
            Pid = pid,
            StartedAt = startedAt,
            ClientDeviceId = clientDeviceId,
            GrantId = grantId,
        };

        // Pre-create empty 0600 log files so immediate `logs` requests succeed cleanly.
        InitializeEmptyLogFile(stdoutPath);
        InitializeEmptyLogFile(stderrPath);
        AtomicJsonFileStore.WriteAtomic(metaPath, initialSummary);

        var effectiveTimeoutSec = open.TimeoutSec > 0
            ? Math.Min(open.TimeoutSec, Math.Max(1, maxTimeoutSeconds))
            : Math.Max(1, maxTimeoutSeconds);

        var activeJob = new ActiveDetachedJob(
            jobId,
            metaPath,
            stdoutPath,
            stderrPath,
            initialSummary,
            startedTimestamp,
            process);

        _activeJobs[jobId] = activeJob;
        activeJob.MonitorTask = Task.Run(() => MonitorJobAsync(activeJob, effectiveTimeoutSec));

        return Task.FromResult(new DetachedJobStartResult(
            Started: true,
            Job: initialSummary,
            ErrorCode: null,
            ErrorMessage: null));
    }

    /// <summary>
    /// Executes a <c>JOB_CONTROL</c> action (<c>list</c>, <c>status</c>, <c>logs</c>, or <c>cancel</c>)
    /// and returns the corresponding <see cref="JobControlResultPayload"/>.
    /// </summary>
    public async Task<JobControlResultPayload> HandleJobControlAsync(
        JobControlPayload request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var requestId = request.RequestId ?? string.Empty;
        var action = (request.Action ?? string.Empty).Trim().ToLowerInvariant();

        switch (action)
        {
            case "list":
                return new JobControlResultPayload
                {
                    RequestId = requestId,
                    Ok = true,
                    Jobs = ListAllJobs(),
                };

            case "status":
            {
                var jobId = (request.JobId ?? string.Empty).Trim();
                var summary = TryGetJobSummary(jobId);
                if (summary is null)
                {
                    return JobNotFoundResult(requestId, jobId);
                }

                return new JobControlResultPayload
                {
                    RequestId = requestId,
                    Ok = true,
                    Job = summary,
                };
            }

            case "logs":
            {
                var jobId = (request.JobId ?? string.Empty).Trim();
                var summary = TryGetJobSummary(jobId);
                if (summary is null)
                {
                    return JobNotFoundResult(requestId, jobId);
                }

                var tailBytes = request.TailBytes is > 0
                    ? Math.Min(request.TailBytes.Value, MaxTailBytes)
                    : DefaultTailBytes;

                var jobDir = GetJobDirectory(_dataDirectory, jobId);
                var (stdoutText, stdoutTruncated) = ReadTailUtf8(Path.Combine(jobDir, "stdout.log"), tailBytes);
                var (stderrText, stderrTruncated) = ReadTailUtf8(Path.Combine(jobDir, "stderr.log"), tailBytes);

                return new JobControlResultPayload
                {
                    RequestId = requestId,
                    Ok = true,
                    Job = summary,
                    Stdout = stdoutText,
                    Stderr = stderrText,
                    Truncated = stdoutTruncated || stderrTruncated,
                };
            }

            case "cancel":
            {
                var jobId = (request.JobId ?? string.Empty).Trim();
                var summary = TryGetJobSummary(jobId);
                if (summary is null)
                {
                    return JobNotFoundResult(requestId, jobId);
                }

                if (_activeJobs.TryGetValue(jobId, out var activeJob))
                {
                    activeJob.CancelAndKillTree();
                    if (activeJob.MonitorTask is { } monitorTask)
                    {
                        try
                        {
                            await monitorTask.WaitAsync(TimeSpan.FromSeconds(3), cancellationToken).ConfigureAwait(false);
                        }
                        catch (TimeoutException)
                        {
                            // Process kill signaled; persist cancelled snapshot immediately.
                            activeJob.ForcePersistCancelledIfNeeded();
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch
                        {
                            // Best-effort wait.
                        }
                    }

                    summary = TryGetJobSummary(jobId) ?? activeJob.Snapshot;
                }

                return new JobControlResultPayload
                {
                    RequestId = requestId,
                    Ok = true,
                    Job = summary,
                };
            }

            default:
                return new JobControlResultPayload
                {
                    RequestId = requestId,
                    Ok = false,
                    ErrorCode = MirrorErrorCodes.InvalidRequest,
                    Message = $"Unsupported job action '{request.Action}'. Expected list, status, logs, or cancel.",
                };
        }
    }

    /// <summary>
    /// Cancels all currently running jobs managed by this instance (used during explicit test teardown).
    /// </summary>
    internal async Task CancelAllActiveJobsAsync()
    {
        var tasks = new List<Task>();
        foreach (var kvp in _activeJobs)
        {
            kvp.Value.CancelAndKillTree();
            if (kvp.Value.MonitorTask is { } task)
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
                // Best-effort cleanup.
            }
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        // Do NOT kill detached jobs on normal manager disposal / tunnel reconnect;
        // jobs are intentionally decoupled from tunnel lifetime.
        return ValueTask.CompletedTask;
    }

    private async Task MonitorJobAsync(ActiveDetachedJob job, int timeoutSeconds)
    {
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        using var timeoutReg = timeoutCts.Token.Register(() => job.TriggerTimeout());

        var process = job.Process;
        try
        {
            var stdoutPump = PumpStreamToLogFileAsync(process.StandardOutput.BaseStream, job.StdoutPath);
            var stderrPump = PumpStreamToLogFileAsync(process.StandardError.BaseStream, job.StderrPath);

            try
            {
                await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                // Process already exited.
            }

            var pumps = Task.WhenAll(stdoutPump, stderrPump);
            if (job.IsCancelled || job.IsTimedOut)
            {
                try
                {
                    await pumps.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                }
                catch
                {
                    // Ignore lingering grandchild handle timeouts after kill.
                }
            }
            else
            {
                try
                {
                    await pumps.ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort log drain.
                }
            }

            var exitCode = job.IsTimedOut
                ? TimeoutExitCode
                : NormalizeExitCode(SafeGetExitCode(process));

            var finalStatus = job.IsCancelled
                ? "cancelled"
                : exitCode == 0
                    ? "completed"
                    : "failed";

            job.CompleteAndPersist(finalStatus, exitCode);
        }
        finally
        {
            // Detach under mutex gate before disposing the Win32/POSIX handle so in-flight Kill() never races.
            job.DetachProcess();
            process.Dispose();
            _activeJobs.TryRemove(job.JobId, out _);
        }
    }

    private IReadOnlyList<JobSummaryPayload> ListAllJobs()
    {
        var byId = new Dictionary<string, JobSummaryPayload>(StringComparer.Ordinal);

        // 1. Load persisted jobs from disk (survives agent restarts)
        var jobsRoot = GetJobsRootDirectory(_dataDirectory);
        if (Directory.Exists(jobsRoot))
        {
            foreach (var dir in Directory.EnumerateDirectories(jobsRoot))
            {
                var dirName = Path.GetFileName(dir);
                if (!IsValidJobId(dirName))
                {
                    continue;
                }

                var metaPath = Path.Combine(dir, "meta.json");
                var loaded = AtomicJsonFileStore.ReadOrDefault<JobSummaryPayload>(metaPath);
                if (loaded is not null && !string.IsNullOrWhiteSpace(loaded.JobId))
                {
                    byId[loaded.JobId] = loaded;
                }
            }
        }

        // 2. Overlay live in-memory snapshots for actively running jobs
        foreach (var kvp in _activeJobs)
        {
            byId[kvp.Key] = kvp.Value.Snapshot;
        }

        return byId.Values
            .OrderByDescending(static j => j.StartedAt, StringComparer.Ordinal)
            .ThenBy(static j => j.JobId, StringComparer.Ordinal)
            .ToArray();
    }

    private JobSummaryPayload? TryGetJobSummary(string jobId)
    {
        if (!IsValidJobId(jobId))
        {
            return null;
        }

        if (_activeJobs.TryGetValue(jobId, out var active))
        {
            return active.Snapshot;
        }

        var metaPath = Path.Combine(GetJobDirectory(_dataDirectory, jobId), "meta.json");
        return AtomicJsonFileStore.ReadOrDefault<JobSummaryPayload>(metaPath);
    }

    private static JobControlResultPayload JobNotFoundResult(string requestId, string jobId) => new()
    {
        RequestId = requestId,
        Ok = false,
        ErrorCode = MirrorErrorCodes.JobNotFound,
        Message = $"Detached job '{jobId}' was not found on this agent.",
    };

    private static async Task PumpStreamToLogFileAsync(Stream source, string logFilePath)
    {
        try
        {
            await using var fileStream = new FileStream(
                logFilePath,
                FileMode.Append,
                FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 8192,
                useAsync: true);

            if (!OperatingSystem.IsWindows())
            {
                TrySetUnixMode0600(logFilePath);
            }

            var buffer = new byte[8192];
            while (true)
            {
                int read;
                try
                {
                    read = await source.ReadAsync(buffer, CancellationToken.None).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                if (read == 0)
                {
                    break;
                }

                await fileStream.WriteAsync(buffer.AsMemory(0, read), CancellationToken.None).ConfigureAwait(false);
                await fileStream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch
        {
            // Best-effort log streaming.
        }
    }

    private static (string Text, bool Truncated) ReadTailUtf8(string filePath, int tailBytes)
    {
        if (!File.Exists(filePath))
        {
            return (string.Empty, false);
        }

        using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);

        var totalLength = stream.Length;
        if (totalLength == 0)
        {
            return (string.Empty, false);
        }

        var truncated = totalLength > tailBytes;
        var bytesToRead = (int)Math.Min(totalLength, tailBytes);
        if (truncated)
        {
            stream.Seek(-bytesToRead, SeekOrigin.End);
        }

        var buffer = new byte[bytesToRead];
        var totalRead = 0;
        while (totalRead < bytesToRead)
        {
            var n = stream.Read(buffer, totalRead, bytesToRead - totalRead);
            if (n == 0)
            {
                break;
            }

            totalRead += n;
        }

        return (Encoding.UTF8.GetString(buffer, 0, totalRead), truncated);
    }

    private static void InitializeEmptyLogFile(string filePath)
    {
        using var fs = new FileStream(
            filePath,
            FileMode.OpenOrCreate,
            FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete);
        if (!OperatingSystem.IsWindows())
        {
            TrySetUnixMode0600(filePath);
        }
    }

    private static void TrySetUnixMode0600(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch
        {
            // Best-effort permission hardening.
        }
    }

    private static string GenerateJobId()
    {
        var bytes = RandomNumberGenerator.GetBytes(8);
        return "job_" + Convert.ToHexString(bytes).ToLowerInvariant();
    }

    private static int SafeGetPid(Process process)
    {
        try
        {
            return process.Id;
        }
        catch
        {
            return 0;
        }
    }

    private static int SafeGetExitCode(Process process)
    {
        try
        {
            return process.ExitCode;
        }
        catch
        {
            return 1;
        }
    }

    private static int NormalizeExitCode(int rawExitCode)
    {
        if (rawExitCode is >= 0 and <= 255)
        {
            return rawExitCode;
        }

        return rawExitCode == 0 ? 0 : 1;
    }

    private static void TryCleanupDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private static void TryKillProcessTree(Process? process)
    {
        if (process is null)
        {
            return;
        }

        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // Already exited.
        }
        catch (Win32Exception)
        {
            // Terminating or inaccessible.
        }
    }

    private sealed class ActiveDetachedJob
    {
        private readonly object _gate = new();
        private readonly string _metaPath;
        private readonly long _startedTimestamp;
        private Process? _process;
        private JobSummaryPayload _snapshot;
        private int _cancelled;
        private int _timedOut;
        private int _completed;

        public ActiveDetachedJob(
            string jobId,
            string metaPath,
            string stdoutPath,
            string stderrPath,
            JobSummaryPayload initialSummary,
            long startedTimestamp,
            Process process)
        {
            JobId = jobId;
            _metaPath = metaPath;
            StdoutPath = stdoutPath;
            StderrPath = stderrPath;
            _snapshot = initialSummary;
            _startedTimestamp = startedTimestamp;
            Process = process;
            _process = process;
        }

        public string JobId { get; }

        public string StdoutPath { get; }

        public string StderrPath { get; }

        public Process Process { get; }

        public Task? MonitorTask { get; set; }

        public bool IsCancelled => Volatile.Read(ref _cancelled) != 0;

        public bool IsTimedOut => Volatile.Read(ref _timedOut) != 0;

        public JobSummaryPayload Snapshot
        {
            get
            {
                lock (_gate)
                {
                    return _snapshot;
                }
            }
        }

        public void CancelAndKillTree()
        {
            Interlocked.Exchange(ref _cancelled, 1);
            lock (_gate)
            {
                TryKillProcessTree(_process);
            }
        }

        public void TriggerTimeout()
        {
            if (Interlocked.Exchange(ref _timedOut, 1) != 0)
            {
                return;
            }

            lock (_gate)
            {
                TryKillProcessTree(_process);
            }
        }

        public void DetachProcess()
        {
            lock (_gate)
            {
                _process = null;
            }
        }

        public void CompleteAndPersist(string status, int exitCode)
        {
            if (Interlocked.Exchange(ref _completed, 1) != 0)
            {
                return;
            }

            var durationMs = Math.Max(0L, (long)Math.Round(Stopwatch.GetElapsedTime(_startedTimestamp).TotalMilliseconds));
            var completedAt = DateTimeOffset.UtcNow.ToString("O");

            JobSummaryPayload updated;
            lock (_gate)
            {
                updated = _snapshot with
                {
                    Status = status,
                    ExitCode = exitCode,
                    CompletedAt = completedAt,
                    DurationMs = durationMs,
                };
            }

            AtomicJsonFileStore.WriteAtomic(_metaPath, updated);

            lock (_gate)
            {
                _snapshot = updated;
            }
        }

        public void ForcePersistCancelledIfNeeded()
        {
            if (Interlocked.Exchange(ref _completed, 1) != 0)
            {
                return;
            }

            var durationMs = Math.Max(0L, (long)Math.Round(Stopwatch.GetElapsedTime(_startedTimestamp).TotalMilliseconds));
            var completedAt = DateTimeOffset.UtcNow.ToString("O");

            JobSummaryPayload updated;
            lock (_gate)
            {
                updated = _snapshot with
                {
                    Status = "cancelled",
                    CompletedAt = completedAt,
                    DurationMs = durationMs,
                };
            }

            AtomicJsonFileStore.WriteAtomic(_metaPath, updated);

            lock (_gate)
            {
                _snapshot = updated;
            }
        }
    }
}
