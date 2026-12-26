using System.Text;
using System.Text.RegularExpressions;
using Dotrack.Abstractions.Commands;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Templates;

namespace Dotrack.Plugin.Mirror.Aliases;

/// <summary>
/// Validates local mirror command alias names (<c>^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$</c>).
/// </summary>
public static partial class AliasNameValidator
{
    /// <summary>Regular expression pattern for valid alias names.</summary>
    public const string Pattern = "^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$";

    [GeneratedRegex(Pattern, RegexOptions.CultureInvariant)]
    private static partial Regex AliasRegex();

    /// <summary>Returns <see langword="true"/> when <paramref name="name"/> is a valid alias name.</summary>
    public static bool IsValid(string? name) =>
        !string.IsNullOrEmpty(name) && AliasRegex().IsMatch(name);

    /// <summary>Validates <paramref name="name"/> or throws <see cref="CommandUsageException"/>.</summary>
    public static string ValidateOrThrow(string? name, string? commandName = null, string? memberName = null)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new CommandUsageException(
                $"Alias name is required and must match '{Pattern}'.",
                commandName,
                memberName);
        }

        var trimmed = name.Trim();
        if (!IsValid(trimmed))
        {
            throw new CommandUsageException(
                $"Invalid alias name '{name}'. Must be 1-64 characters, start with a letter or digit, and contain only letters, digits, '.', '_', or '-'.",
                commandName,
                memberName);
        }

        return trimmed;
    }
}

/// <summary>
/// Persisted local command alias mapping in <c>&lt;DataDir&gt;/mirror/aliases.json</c>.
/// Never stores secret tokens or private keys.
/// </summary>
public sealed record CommandAliasRecord
{
    /// <summary>Unique alias name.</summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>Target agent identifier.</summary>
    public string Target { get; init; } = string.Empty;

    /// <summary>Optional relay URL override for this alias.</summary>
    public string? RelayUrl { get; init; }

    /// <summary>Base remote command and argument vector.</summary>
    public IReadOnlyList<string> Argv { get; init; } = [];

    /// <summary>Optional remote working directory override.</summary>
    public string? Cwd { get; init; }

    /// <summary>Optional remote timeout in seconds (0 uses agent default).</summary>
    public int TimeoutSeconds { get; init; }

    /// <summary>Whether to execute via the remote platform shell.</summary>
    public bool Shell { get; init; }

    /// <summary>Whether to emit raw binary output bypassing JSON wrapping.</summary>
    public bool Raw { get; init; }

    /// <summary>Whether to disable local stdin streaming.</summary>
    public bool NoStdin { get; init; }

    /// <summary>Optional non-secret environment variables passed to the remote command.</summary>
    public IReadOnlyDictionary<string, string>? Env { get; init; }

    /// <summary>Whether to enable Stage 3 end-to-end encryption (<c>--e2ee</c>) by default.</summary>
    public bool E2ee { get; init; }

    /// <summary>UTC RFC3339 timestamp when this alias was created.</summary>
    public string CreatedAt { get; init; } = string.Empty;

    /// <summary>UTC RFC3339 timestamp when this alias was last updated.</summary>
    public string UpdatedAt { get; init; } = string.Empty;
}

/// <summary>
/// Result returned by <see cref="AliasStore.ExportShims"/>.
/// </summary>
public sealed record AliasShimExportResult(
    string OutputDirectory,
    IReadOnlyList<string> WrittenFiles,
    IReadOnlyList<string> SkippedFiles);

/// <summary>
/// Multi-process-safe atomic store managing local command aliases under <c>&lt;DataDir&gt;/mirror/aliases.json</c>
/// and generating cross-platform executable shim wrappers.
/// </summary>
public sealed class AliasStore
{
    /// <summary>Returns the canonical path to <c>&lt;DataDir&gt;/mirror/aliases.json</c>.</summary>
    public static string GetFilePath(string dataDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        return Path.Combine(dataDirectory, "mirror", "aliases.json");
    }

    /// <summary>
    /// Creates or updates a command alias atomically in <c>aliases.json</c>.
    /// </summary>
    public CommandAliasRecord Set(string dataDirectory, CommandAliasRecord alias)
    {
        ArgumentNullException.ThrowIfNull(alias);
        var validatedName = AliasNameValidator.ValidateOrThrow(alias.Name, "mirror alias set", "name");
        var filePath = GetFilePath(dataDirectory);

        return AtomicJsonFileStore.ExecuteWithFileLock(filePath, () =>
        {
            var doc = AtomicJsonFileStore.ReadOrDefault<AliasesDocument>(filePath) ?? new AliasesDocument();
            var existing = doc.Aliases.FirstOrDefault(a => string.Equals(a.Name, validatedName, StringComparison.Ordinal));
            var now = DateTimeOffset.UtcNow.ToString("O");

            var saved = alias with
            {
                Name = validatedName,
                CreatedAt = existing is not null && !string.IsNullOrWhiteSpace(existing.CreatedAt)
                    ? existing.CreatedAt
                    : now,
                UpdatedAt = now,
            };

            var updatedList = doc.Aliases
                .Where(a => !string.Equals(a.Name, validatedName, StringComparison.Ordinal))
                .Append(saved)
                .OrderBy(static a => a.Name, StringComparer.Ordinal)
                .ToList();

            AtomicJsonFileStore.WriteAtomic(filePath, new AliasesDocument { Aliases = updatedList });
            return saved;
        });
    }

    /// <summary>
    /// Looks up a saved alias by name, returning <see langword="null"/> if not found.
    /// </summary>
    public CommandAliasRecord? TryGet(string dataDirectory, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var doc = AtomicJsonFileStore.ReadOrDefault<AliasesDocument>(GetFilePath(dataDirectory));
        return doc?.Aliases.FirstOrDefault(a => string.Equals(a.Name, name.Trim(), StringComparison.Ordinal));
    }

    /// <summary>
    /// Lists all saved aliases in deterministic ascending order, optionally filtered by <paramref name="targetAgentId"/>.
    /// </summary>
    public IReadOnlyList<CommandAliasRecord> List(string dataDirectory, string? targetAgentId = null)
    {
        var doc = AtomicJsonFileStore.ReadOrDefault<AliasesDocument>(GetFilePath(dataDirectory));
        if (doc?.Aliases is null || doc.Aliases.Count == 0)
        {
            return [];
        }

        IEnumerable<CommandAliasRecord> query = doc.Aliases;
        if (!string.IsNullOrWhiteSpace(targetAgentId))
        {
            var trimmedTarget = targetAgentId.Trim();
            query = query.Where(a => string.Equals(a.Target, trimmedTarget, StringComparison.Ordinal));
        }

        return query.OrderBy(static a => a.Name, StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// Removes a saved alias by name, returning <see langword="true"/> if an existing alias was deleted.
    /// </summary>
    public bool Remove(string dataDirectory, string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        var filePath = GetFilePath(dataDirectory);
        if (!File.Exists(filePath))
        {
            return false;
        }

        var trimmed = name.Trim();
        return AtomicJsonFileStore.ExecuteWithFileLock(filePath, () =>
        {
            var doc = AtomicJsonFileStore.ReadOrDefault<AliasesDocument>(filePath) ?? new AliasesDocument();
            var remaining = doc.Aliases
                .Where(a => !string.Equals(a.Name, trimmed, StringComparison.Ordinal))
                .ToList();

            if (remaining.Count == doc.Aliases.Count)
            {
                return false;
            }

            AtomicJsonFileStore.WriteAtomic(filePath, new AliasesDocument { Aliases = remaining });
            return true;
        });
    }

    /// <summary>
    /// Exports cross-platform POSIX shell (<c>0755</c>) and Windows <c>.cmd</c> shim wrapper scripts
    /// for all saved aliases into <paramref name="outputDirectory"/>.
    /// </summary>
    public AliasShimExportResult ExportShims(string dataDirectory, string outputDirectory, bool force = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);

        var fullOutputDir = Path.GetFullPath(outputDirectory.Trim());
        Directory.CreateDirectory(fullOutputDir);

        var aliases = List(dataDirectory);
        var written = new List<string>();
        var skipped = new List<string>();

        foreach (var alias in aliases)
        {
            var validatedName = AliasNameValidator.ValidateOrThrow(alias.Name, "mirror alias export-shims");

            // 1. POSIX sh shim (LF, chmod 0755 on Unix)
            var posixPath = Path.Combine(fullOutputDir, validatedName);
            if (!force && File.Exists(posixPath))
            {
                skipped.Add(posixPath);
            }
            else
            {
                var posixScript = EmbeddedTemplateRenderer.Render(
                    "Aliases/Templates/alias-shim.sh",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["ALIAS_NAME"] = validatedName,
                    },
                    TemplateLineEnding.Lf);
                File.WriteAllText(posixPath, posixScript, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(
                        posixPath,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                        UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                }

                written.Add(posixPath);
            }

            // 2. Windows .cmd shim (CRLF)
            var cmdPath = Path.Combine(fullOutputDir, $"{validatedName}.cmd");
            if (!force && File.Exists(cmdPath))
            {
                skipped.Add(cmdPath);
            }
            else
            {
                var cmdScript = EmbeddedTemplateRenderer.Render(
                    "Aliases/Templates/alias-shim.cmd",
                    new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["ALIAS_NAME"] = validatedName,
                    },
                    TemplateLineEnding.CrLf);
                File.WriteAllText(cmdPath, cmdScript, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                written.Add(cmdPath);
            }
        }

        return new AliasShimExportResult(fullOutputDir, written, skipped);
    }

    private sealed record AliasesDocument
    {
        public IReadOnlyList<CommandAliasRecord> Aliases { get; init; } = [];
    }
}
