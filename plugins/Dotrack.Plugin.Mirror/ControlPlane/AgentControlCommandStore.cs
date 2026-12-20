using System.Security.Cryptography;
using Dotrack.Plugin.Mirror.Device;

namespace Dotrack.Plugin.Mirror.ControlPlane;

/// <summary>
/// Multi-process-safe atomic command queue persisted at <c>&lt;DataDir&gt;/mirror/control-commands.json</c>.
/// Operator commands (<c>mirror disconnect</c>) enqueue actions; the running <c>mirror agent</c>/<c>mirror up</c>
/// process drains and executes them within its 150ms control poll loop.
/// </summary>
public sealed class AgentControlCommandStore
{
    /// <summary>Returns the canonical path to <c>&lt;DataDir&gt;/mirror/control-commands.json</c>.</summary>
    public static string GetControlCommandsPath(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        return Path.Combine(dataDirectory, "mirror", "control-commands.json");
    }

    /// <summary>
    /// Atomically appends a control command to <c>control-commands.json</c>.
    /// </summary>
    public AgentControlCommand Enqueue(string dataDirectory, AgentControlCommand command, DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(command);
        var path = GetControlCommandsPath(dataDirectory);
        var stamped = command with
        {
            Id = string.IsNullOrWhiteSpace(command.Id)
                ? "cmd_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant()
                : command.Id.Trim(),
            IssuedAt = string.IsNullOrWhiteSpace(command.IssuedAt)
                ? (now ?? DateTimeOffset.UtcNow).ToString("O")
                : command.IssuedAt,
        };

        return AtomicJsonFileStore.ExecuteWithFileLock(path, () =>
        {
            var doc = AtomicJsonFileStore.ReadOrDefault<ControlCommandsDocument>(path) ?? new ControlCommandsDocument();
            var list = doc.Commands.ToList();
            list.Add(stamped);
            AtomicJsonFileStore.WriteAtomic(path, new ControlCommandsDocument { Commands = list });
            return stamped;
        });
    }

    /// <summary>
    /// Atomically drains all pending control commands from <c>control-commands.json</c>.
    /// </summary>
    public IReadOnlyList<AgentControlCommand> Drain(string dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            return [];
        }

        var path = GetControlCommandsPath(dataDirectory);
        if (!File.Exists(path))
        {
            return [];
        }

        return AtomicJsonFileStore.ExecuteWithFileLock<IReadOnlyList<AgentControlCommand>>(path, () =>
        {
            var doc = AtomicJsonFileStore.ReadOrDefault<ControlCommandsDocument>(path);
            if (doc?.Commands is null || doc.Commands.Count == 0)
            {
                return [];
            }

            AtomicJsonFileStore.WriteAtomic(path, new ControlCommandsDocument { Commands = [] });
            return doc.Commands.ToArray();
        });
    }

    private sealed record ControlCommandsDocument
    {
        public IReadOnlyList<AgentControlCommand> Commands { get; init; } = [];
    }
}
