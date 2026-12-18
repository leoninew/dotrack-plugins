using System.Globalization;
using System.Text;
using System.Text.Json;
using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Plugin.Mirror.Protocol;

namespace Dotrack.Plugin.Mirror.Transfer;

/// <summary>
/// Rendering mode for <see cref="TransferProgressReporter"/>.
/// </summary>
public enum TransferProgressMode
{
    /// <summary>Automatically selects TTY single-line bar or non-TTY milestone lines based on <c>ICommandStreams.IsErrorRedirected</c>.</summary>
    Auto = 0,

    /// <summary>Suppresses all progress output.</summary>
    Disabled = 1,

    /// <summary>Emits structured NDJSON progress events to <c>stderr</c> (<c>--progress-json</c>).</summary>
    Json = 2,

    /// <summary>Forces single-line <c>\r</c> TTY progress bar rendering (primarily for deterministic tests).</summary>
    Tty = 3,

    /// <summary>Forces non-TTY milestone line rendering without control characters.</summary>
    NonTty = 4,
}

/// <summary>
/// Throttled file transfer progress renderer writing exclusively to <see cref="ICommandStreams.OpenStandardError"/>
/// so <c>stdout</c> stays 100% pure for <c>text</c> and <c>--output json</c> results.
/// </summary>
public sealed class TransferProgressReporter : IDisposable
{
    private static readonly TimeSpan DefaultTtyThrottle = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan DefaultNonTtyInterval = TimeSpan.FromSeconds(5);

    private readonly Stream? _ownedStderrStream;
    private readonly TextWriter? _writer;
    private readonly TransferProgressMode _resolvedMode;
    private readonly string _direction;
    private readonly long _totalBytes;
    private readonly long _resumedFrom;
    private readonly bool _e2ee;
    private readonly string? _entryType;
    private readonly int? _fileCount;
    private readonly string? _compression;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly TimeSpan _ttyThrottle;
    private readonly TimeSpan _nonTtyInterval;

    private readonly DateTimeOffset _startedAt;
    private DateTimeOffset _lastEmitAt;
    private int _lastNonTtyBucket = -1;
    private int _lastTtyLineLength;
    private bool _hasEmittedTtyLine;
    private bool _finished;
    private int _disposed;

    /// <summary>
    /// Creates a reporter bound to <paramref name="streams"/> (<see cref="ICommandStreams.OpenStandardError"/>).
    /// </summary>
    public static TransferProgressReporter Create(
        ICommandStreams streams,
        TransferProgressMode requestedMode,
        string direction,
        long totalBytes,
        long resumedFrom,
        bool e2ee,
        Func<DateTimeOffset>? utcNow = null,
        string? entryType = null,
        int? fileCount = null,
        string? compression = null)
    {
        ArgumentNullException.ThrowIfNull(streams);

        var resolvedMode = requestedMode switch
        {
            TransferProgressMode.Auto => streams.IsErrorRedirected ? TransferProgressMode.NonTty : TransferProgressMode.Tty,
            _ => requestedMode,
        };

        if (resolvedMode == TransferProgressMode.Disabled)
        {
            return new TransferProgressReporter(null, null, TransferProgressMode.Disabled, direction, totalBytes, resumedFrom, e2ee, utcNow, entryType: entryType, fileCount: fileCount, compression: compression);
        }

        var stderrStream = streams.OpenStandardError();
        var writer = new StreamWriter(stderrStream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufferSize: 1024, leaveOpen: false)
        {
            AutoFlush = true,
            NewLine = "\n",
        };
        return new TransferProgressReporter(stderrStream, writer, resolvedMode, direction, totalBytes, resumedFrom, e2ee, utcNow, entryType: entryType, fileCount: fileCount, compression: compression);
    }

    /// <summary>
    /// Internal constructor accepting an explicit <see cref="TextWriter"/> and clock for deterministic unit testing.
    /// </summary>
    internal TransferProgressReporter(
        Stream? ownedStderrStream,
        TextWriter? writer,
        TransferProgressMode resolvedMode,
        string direction,
        long totalBytes,
        long resumedFrom,
        bool e2ee,
        Func<DateTimeOffset>? utcNow = null,
        TimeSpan? ttyThrottle = null,
        TimeSpan? nonTtyInterval = null,
        string? entryType = null,
        int? fileCount = null,
        string? compression = null)
    {
        _ownedStderrStream = ownedStderrStream;
        _writer = writer;
        _resolvedMode = resolvedMode;
        _direction = direction;
        _totalBytes = Math.Max(0, totalBytes);
        _resumedFrom = Math.Clamp(resumedFrom, 0, _totalBytes);
        _e2ee = e2ee;
        _entryType = entryType;
        _fileCount = fileCount;
        _compression = compression;
        _utcNow = utcNow ?? (static () => DateTimeOffset.UtcNow);
        _ttyThrottle = ttyThrottle ?? DefaultTtyThrottle;
        _nonTtyInterval = nonTtyInterval ?? DefaultNonTtyInterval;
        _startedAt = _utcNow();
        _lastEmitAt = DateTimeOffset.MinValue;
    }

    /// <summary>Gets the resolved concrete rendering mode.</summary>
    public TransferProgressMode ResolvedMode => _resolvedMode;

    /// <summary>
    /// Reports newly transferred byte progress (cumulative session bytes transferred since <c>resumedFrom</c>).
    /// </summary>
    public void Report(long sessionBytesTransferred, bool force = false, int? filesCompleted = null)
    {
        if (_resolvedMode == TransferProgressMode.Disabled || _writer is null || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        var now = _utcNow();
        var overallBytes = _totalBytes > 0
            ? Math.Min(_totalBytes, _resumedFrom + Math.Max(0, sessionBytesTransferred))
            : Math.Max(0, sessionBytesTransferred);
        var percent = _totalBytes == 0 ? 100.0 : Math.Clamp((double)overallBytes * 100.0 / _totalBytes, 0.0, 100.0);
        var elapsedSec = Math.Max(0.001, (now - _startedAt).TotalSeconds);
        var bytesPerSec = sessionBytesTransferred > 0 ? sessionBytesTransferred / elapsedSec : 0.0;
        var remainingBytes = Math.Max(0, _totalBytes - overallBytes);
        var etaSeconds = bytesPerSec > 0.0 ? remainingBytes / bytesPerSec : (double?)null;

        switch (_resolvedMode)
        {
            case TransferProgressMode.Tty:
                if (!force && _lastEmitAt != DateTimeOffset.MinValue && (now - _lastEmitAt) < _ttyThrottle)
                {
                    return;
                }

                EmitTtyLine(overallBytes, percent, bytesPerSec, etaSeconds, filesCompleted);
                _lastEmitAt = now;
                break;

            case TransferProgressMode.NonTty:
                var bucket = (int)Math.Floor(percent / 10.0);
                var timeDue = _lastEmitAt == DateTimeOffset.MinValue || (now - _lastEmitAt) >= _nonTtyInterval;
                if (!force && bucket <= _lastNonTtyBucket && !timeDue)
                {
                    return;
                }

                EmitNonTtyLine(overallBytes, percent, bytesPerSec, etaSeconds, filesCompleted);
                _lastNonTtyBucket = Math.Max(_lastNonTtyBucket, bucket);
                _lastEmitAt = now;
                break;

            case TransferProgressMode.Json:
                if (!force && _lastEmitAt != DateTimeOffset.MinValue && (now - _lastEmitAt) < _ttyThrottle)
                {
                    return;
                }

                EmitJsonEvent("progress", overallBytes, percent, bytesPerSec, etaSeconds, filesCompleted);
                _lastEmitAt = now;
                break;
        }
    }

    /// <summary>
    /// Finalizes progress rendering (emitting the 100% update on success and closing any TTY carriage-return line cleanly).
    /// </summary>
    public void Complete(long sessionBytesTransferred, bool succeeded, int? filesCompleted = null)
    {
        if (_finished || _resolvedMode == TransferProgressMode.Disabled || _writer is null || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        _finished = true;
        if (succeeded)
        {
            Report(sessionBytesTransferred, force: true, filesCompleted: filesCompleted ?? _fileCount);
        }

        if (_resolvedMode == TransferProgressMode.Tty && _hasEmittedTtyLine)
        {
            _writer.Write("\n");
            _writer.Flush();
        }
    }

    private void EmitTtyLine(long overallBytes, double percent, double bytesPerSec, double? etaSeconds, int? filesCompleted)
    {
        const int barWidth = 20;
        var filled = (int)Math.Round(percent / 100.0 * barWidth);
        filled = Math.Clamp(filled, 0, barWidth);

        string bar;
        if (filled >= barWidth)
        {
            bar = new string('=', barWidth);
        }
        else if (filled <= 0)
        {
            bar = new string('-', barWidth);
        }
        else
        {
            bar = new string('=', filled - 1) + ">" + new string('-', barWidth - filled);
        }

        var speedText = $"{FileTransferHelpers.FormatBytes(bytesPerSec)}/s";
        var etaText = FormatEta(etaSeconds);
        var filesTag = FormatFilesTag(filesCompleted);
        var flagsTag = FormatFeatureFlagsTag();
        var line = $"[{bar}] {percent,5:0.0}%  {FileTransferHelpers.FormatBytes(overallBytes)} / {FileTransferHelpers.FormatBytes(_totalBytes)}{filesTag}  {speedText}  ETA {etaText}{flagsTag}";

        var padding = line.Length < _lastTtyLineLength ? new string(' ', _lastTtyLineLength - line.Length) : string.Empty;
        _lastTtyLineLength = Math.Max(_lastTtyLineLength, line.Length);
        _hasEmittedTtyLine = true;

        _writer!.Write('\r');
        _writer.Write(line);
        if (padding.Length > 0)
        {
            _writer.Write(padding);
        }

        _writer.Flush();
    }

    private void EmitNonTtyLine(long overallBytes, double percent, double bytesPerSec, double? etaSeconds, int? filesCompleted)
    {
        var speedText = $"{FileTransferHelpers.FormatBytes(bytesPerSec)}/s";
        var etaText = FormatEta(etaSeconds);
        var filesTag = FormatFilesTag(filesCompleted);
        var flagsTag = FormatFeatureFlagsTag();
        _writer!.WriteLine(
            $"[mirror:{_direction}] {percent.ToString("0.0", CultureInfo.InvariantCulture)}% ({FileTransferHelpers.FormatBytes(overallBytes)} / {FileTransferHelpers.FormatBytes(_totalBytes)}{filesTag}, {speedText}, ETA {etaText}){flagsTag}");
    }

    private void EmitJsonEvent(string eventName, long overallBytes, double percent, double bytesPerSec, double? etaSeconds, int? filesCompleted)
    {
        var payload = new
        {
            Event = eventName,
            Direction = _direction,
            EntryType = _entryType,
            Compression = _compression,
            BytesTransferred = overallBytes,
            BytesTotal = _totalBytes,
            ResumedFrom = _resumedFrom,
            FilesTransferred = filesCompleted,
            FilesTotal = _fileCount,
            Percent = Math.Round(percent, 2),
            BytesPerSec = Math.Round(bytesPerSec, 2),
            EtaSeconds = etaSeconds.HasValue ? Math.Round(etaSeconds.Value, 2) : (double?)null,
            E2ee = _e2ee,
        };
        _writer!.WriteLine(JsonSerializer.Serialize(payload, MirrorFrameCodec.JsonOptions));
    }

    private string FormatFilesTag(int? filesCompleted)
    {
        if (!string.Equals(_entryType, MirrorProtocolConstants.FileEntryTypeDirectory, StringComparison.Ordinal))
        {
            return string.Empty;
        }

        if (filesCompleted is not null && _fileCount is > 0)
        {
            return $" ({filesCompleted.Value}/{_fileCount.Value} files)";
        }

        if (_fileCount is not null)
        {
            return $" ({_fileCount.Value} files)";
        }

        return filesCompleted is not null ? $" ({filesCompleted.Value} files)" : string.Empty;
    }

    private string FormatFeatureFlagsTag()
    {
        var isGzip = string.Equals(_compression, MirrorProtocolConstants.FileCompressionGzip, StringComparison.Ordinal);
        return (isGzip, _e2ee) switch
        {
            (true, true) => " (gzip, E2EE)",
            (true, false) => " (gzip)",
            (false, true) => " (E2EE)",
            (false, false) => string.Empty,
        };
    }

    private static string FormatEta(double? etaSeconds)
    {
        if (etaSeconds is null || double.IsNaN(etaSeconds.Value) || double.IsInfinity(etaSeconds.Value) || etaSeconds.Value < 0)
        {
            return "--:--";
        }

        var ts = TimeSpan.FromSeconds(Math.Min(etaSeconds.Value, 359_999));
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}"
            : $"{ts.Minutes:00}:{ts.Seconds:00}";
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_resolvedMode == TransferProgressMode.Tty && _hasEmittedTtyLine && !_finished && _writer is not null)
        {
            try
            {
                _writer.Write("\n");
                _writer.Flush();
            }
            catch
            {
                // Best-effort trailing newline on abnormal exit.
            }
        }

        _writer?.Dispose();
        _ownedStderrStream?.Dispose();
    }
}
