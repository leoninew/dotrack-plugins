using System.Text.Json;
using System.Text.Json.Serialization;

namespace Dotrack.Plugin.Mirror.ControlPlane;

/// <summary>
/// Event sink receiving structured lifecycle events from <c>mirror agent</c> / <c>mirror up</c>.
/// </summary>
public interface IMirrorEventSink
{
    /// <summary>Emits a single lifecycle event.</summary>
    void Emit(MirrorLifecycleEvent lifecycleEvent);
}

/// <summary>
/// No-op event sink used when <c>--events-json</c> is disabled.
/// </summary>
public sealed class NullMirrorEventSink : IMirrorEventSink
{
    /// <summary>Singleton no-op sink instance.</summary>
    public static NullMirrorEventSink Instance { get; } = new();

    private NullMirrorEventSink()
    {
    }

    /// <inheritdoc />
    public void Emit(MirrorLifecycleEvent lifecycleEvent)
    {
    }
}

/// <summary>
/// Writes single-line NDJSON (<c>schemaVersion: 1</c>) lifecycle events to a target <see cref="TextWriter"/>
/// (typically <c>ICommandContext.Output.StandardError</c>) under thread-safe synchronization.
/// </summary>
public sealed class NdjsonMirrorEventSink : IMirrorEventSink
{
    private static readonly JsonSerializerOptions NdjsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };

    private readonly TextWriter _writer;
    private readonly object _gate = new();

    /// <summary>
    /// Initializes a new instance of the <see cref="NdjsonMirrorEventSink"/> class.
    /// </summary>
    public NdjsonMirrorEventSink(TextWriter writer)
    {
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
    }

    /// <inheritdoc />
    public void Emit(MirrorLifecycleEvent lifecycleEvent)
    {
        ArgumentNullException.ThrowIfNull(lifecycleEvent);
        var normalized = lifecycleEvent with
        {
            SchemaVersion = ControlPlaneSchema.CurrentVersion,
            Timestamp = string.IsNullOrWhiteSpace(lifecycleEvent.Timestamp)
                ? DateTimeOffset.UtcNow.ToString("O")
                : lifecycleEvent.Timestamp,
        };

        var line = JsonSerializer.Serialize(normalized, NdjsonOptions);
        lock (_gate)
        {
            _writer.WriteLine(line);
            _writer.Flush();
        }
    }
}
