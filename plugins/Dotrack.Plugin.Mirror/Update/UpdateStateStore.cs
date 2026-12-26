using Dotrack.Plugin.Mirror.Device;

namespace Dotrack.Plugin.Mirror.Update;

/// <summary>
/// Persists non-secret self-update lifecycle state at <c>&lt;DataDir&gt;/mirror/update-state.json</c>
/// using <see cref="AtomicJsonFileStore"/>.
/// </summary>
public sealed class UpdateStateStore
{
    /// <summary>
    /// Resolves the canonical path to <c>update-state.json</c> under <paramref name="dataDirectory"/>.
    /// </summary>
    public static string ResolveStateFilePath(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        return Path.GetFullPath(Path.Combine(dataDirectory, "mirror", "update-state.json"));
    }

    /// <summary>
    /// Resolves the canonical path to the detached self-update log file for <paramref name="updateId"/>.
    /// </summary>
    public static string ResolveLogFilePath(string dataDirectory, string updateId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(updateId);
        return Path.GetFullPath(Path.Combine(dataDirectory, "mirror", "logs", $"update-{updateId}.log"));
    }

    /// <summary>
    /// Reads the latest persisted <see cref="MirrorUpdateStateRecord"/>, or <see langword="null"/> if none exists.
    /// </summary>
    public MirrorUpdateStateRecord? Read(string dataDirectory)
    {
        var path = ResolveStateFilePath(dataDirectory);
        return AtomicJsonFileStore.ReadOrDefault<MirrorUpdateStateRecord>(path);
    }

    /// <summary>
    /// Atomically persists <paramref name="record"/> to <c>update-state.json</c>.
    /// </summary>
    public MirrorUpdateStateRecord Save(string dataDirectory, MirrorUpdateStateRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var path = ResolveStateFilePath(dataDirectory);
        var normalized = record with
        {
            SchemaVersion = MirrorUpdateConstants.StateSchemaVersion,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
        };
        AtomicJsonFileStore.WriteAtomic(path, normalized);
        return normalized;
    }

    /// <summary>
    /// Executes an exclusive cross-process read-modify-write update on <c>update-state.json</c>.
    /// </summary>
    public MirrorUpdateStateRecord Update(
        string dataDirectory,
        Func<MirrorUpdateStateRecord?, MirrorUpdateStateRecord> mutator)
    {
        ArgumentNullException.ThrowIfNull(mutator);
        var path = ResolveStateFilePath(dataDirectory);
        return AtomicJsonFileStore.ExecuteWithFileLock(path, () =>
        {
            var current = AtomicJsonFileStore.ReadOrDefault<MirrorUpdateStateRecord>(path);
            var updated = mutator(current) with
            {
                SchemaVersion = MirrorUpdateConstants.StateSchemaVersion,
                UpdatedAtUtc = DateTimeOffset.UtcNow,
            };
            AtomicJsonFileStore.WriteAtomic(path, updated);
            return updated;
        });
    }
}
