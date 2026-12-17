using DotRack.Abstractions.Commands;
using DotRack.Abstractions.Output;
using DotRack.Plugin.Mirror.Aliases;
using DotRack.Plugin.Mirror.Configuration;
using DotRack.Plugin.Mirror.Protocol;

namespace DotRack.Plugin.Mirror.Commands;

/// <summary>
/// Command group for managing local remote-command alias mappings (<c>dotrack mirror alias</c>).
/// </summary>
[Command("alias", Description = "Manage local shortcut aliases for remote mirror commands.")]
public sealed class MirrorAliasCommand : CommandBase<MirrorRootCommand>
{
}

/// <summary>
/// Creates or updates a local remote-command alias in <c>&lt;DataDir&gt;/mirror/aliases.json</c>.
/// </summary>
[Command(
    "set",
    Description = "Save or update a remote command alias (pass base command after '--').",
    AllowUnmatchedTokens = true)]
public sealed class MirrorAliasSetCommand(AliasStore aliasStore) : CommandBase<MirrorAliasCommand>
{
    private readonly AliasStore _aliasStore = aliasStore ?? throw new ArgumentNullException(nameof(aliasStore));

    [Argument(0, "name", Description = "Alias name matching ^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$.", Required = true)]
    public string Name { get; set; } = string.Empty;

    [Option("-t|--target", Description = "Target agent ID (overrides mirror:defaultTarget).")]
    public string? Target { get; set; }

    [Option("-r|--relay", Description = "Optional relay base URL bound to this alias.")]
    public string? Relay { get; set; }

    [Option("--cwd", Description = "Optional default working directory on the remote agent.")]
    public string? Cwd { get; set; }

    [Option("--timeout", Description = "Default remote timeout in seconds (0 uses agent default).")]
    public int TimeoutSeconds { get; set; }

    [Option("--shell", Description = "Execute via remote platform shell by default.")]
    public bool Shell { get; set; }

    [Option("--raw", Description = "Emit raw binary stdout/stderr bytes by default.")]
    public bool Raw { get; set; }

    [Option("--no-stdin", Description = "Disable local stdin streaming by default.")]
    public bool NoStdin { get; set; }

    [Option("-e|--env", Description = "Default environment variables in KEY=VALUE format (repeatable).")]
    public string[]? Env { get; set; }

    [Option("--auth-mode", Description = "Default authentication mode: auto, device, or token.")]
    public string? AuthMode { get; set; }

    [Option("--e2ee", Description = "Enable Stage 3 end-to-end encryption by default for this alias.")]
    public bool E2ee { get; set; }

    /// <inheritdoc />
    public override Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var validatedName = AliasNameValidator.ValidateOrThrow(Name, "mirror alias set", "name");

        if (TimeoutSeconds < 0)
        {
            throw new CommandUsageException("--timeout cannot be negative.", "mirror alias set", "--timeout");
        }

        var settings = MirrorSettings.FromConfiguration(context.Configuration);
        var rawTarget = !string.IsNullOrWhiteSpace(Target) ? Target : settings.DefaultTarget;
        var validatedTarget = AgentIdValidator.ValidateOrThrow(rawTarget, "mirror alias set", "--target");

        string? validatedRelay = null;
        if (!string.IsNullOrWhiteSpace(Relay))
        {
            validatedRelay = MirrorRelayEndpoint.ParseBaseUri(Relay, "mirror alias set").ToString().TrimEnd('/');
        }

        string? normalizedAuthMode = null;
        if (!string.IsNullOrWhiteSpace(AuthMode))
        {
            normalizedAuthMode = MirrorAuthModeParser.Parse(AuthMode, "mirror alias set").ToString().ToLowerInvariant();
        }

        var argv = ExtractBaseArgv(context.UnmatchedTokens);
        if (argv.Count == 0 || string.IsNullOrWhiteSpace(argv[0]))
        {
            throw new CommandUsageException(
                "Remote base command is required after '--'. Example: dotrack mirror alias set rgit -t build-01 -- git",
                "mirror alias set");
        }

        var envMap = ParseEnvEntries(Env);

        var saved = _aliasStore.Set(
            context.Paths.DataDirectory,
            new CommandAliasRecord
            {
                Name = validatedName,
                Target = validatedTarget,
                RelayUrl = validatedRelay,
                Argv = argv,
                Cwd = string.IsNullOrWhiteSpace(Cwd) ? null : Cwd.Trim(),
                TimeoutSeconds = TimeoutSeconds,
                Shell = Shell,
                Raw = Raw,
                NoStdin = NoStdin,
                Env = envMap,
                AuthMode = normalizedAuthMode,
                E2ee = E2ee,
            });

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                Saved = true,
                Alias = saved,
            });
        }
        else
        {
            context.Output.WriteResultLine(
                $"Saved alias '{saved.Name}' -> target={saved.Target} argv=[{string.Join(' ', saved.Argv)}]{(saved.E2ee ? " (e2ee)" : string.Empty)}.");
        }

        return Task.FromResult(ExitCodes.Success);
    }

    private static IReadOnlyList<string> ExtractBaseArgv(IReadOnlyList<string> unmatchedTokens)
    {
        if (unmatchedTokens is null || unmatchedTokens.Count == 0)
        {
            return [];
        }

        if (string.Equals(unmatchedTokens[0], "--", StringComparison.Ordinal))
        {
            return unmatchedTokens.Skip(1).ToArray();
        }

        return unmatchedTokens;
    }

    private static Dictionary<string, string>? ParseEnvEntries(string[]? entries)
    {
        if (entries is null || entries.Length == 0)
        {
            return null;
        }

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in entries)
        {
            if (string.IsNullOrEmpty(entry))
            {
                throw new CommandUsageException("Invalid --env entry: expected KEY=VALUE.", "mirror alias set", "--env");
            }

            var eqIndex = entry.IndexOf('=');
            if (eqIndex <= 0)
            {
                throw new CommandUsageException(
                    $"Invalid --env entry '{entry}': expected KEY=VALUE with a non-empty key.",
                    "mirror alias set",
                    "--env");
            }

            map[entry[..eqIndex]] = entry[(eqIndex + 1)..];
        }

        return map;
    }
}

/// <summary>
/// Lists saved local remote-command aliases.
/// </summary>
[Command("list", Description = "List saved mirror command aliases.")]
public sealed class MirrorAliasListCommand(AliasStore aliasStore) : CommandBase<MirrorAliasCommand>
{
    private readonly AliasStore _aliasStore = aliasStore ?? throw new ArgumentNullException(nameof(aliasStore));

    [Option("-t|--target", Description = "Filter aliases targeting a specific agent ID.")]
    public string? Target { get; set; }

    /// <inheritdoc />
    public override Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var aliases = _aliasStore.List(context.Paths.DataDirectory, Target);

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                Count = aliases.Count,
                Target,
                Aliases = aliases,
            });
        }
        else if (aliases.Count == 0)
        {
            context.Output.WriteResultLine("No mirror aliases configured.");
        }
        else
        {
            foreach (var a in aliases)
            {
                context.Output.WriteResultLine(
                    $"{a.Name}\t{a.Target}\t{string.Join(' ', a.Argv)}{(a.E2ee ? "\te2ee" : string.Empty)}");
            }
        }

        return Task.FromResult(ExitCodes.Success);
    }
}

/// <summary>
/// Displays the full configuration of a single saved alias.
/// </summary>
[Command("show", Description = "Show details of a saved mirror command alias.")]
public sealed class MirrorAliasShowCommand(AliasStore aliasStore) : CommandBase<MirrorAliasCommand>
{
    private readonly AliasStore _aliasStore = aliasStore ?? throw new ArgumentNullException(nameof(aliasStore));

    [Argument(0, "name", Description = "Alias name to display.", Required = true)]
    public string Name { get; set; } = string.Empty;

    /// <inheritdoc />
    public override Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var validatedName = AliasNameValidator.ValidateOrThrow(Name, "mirror alias show", "name");
        var alias = _aliasStore.TryGet(context.Paths.DataDirectory, validatedName);

        if (alias is null)
        {
            context.Output.WriteError($"[mirror:alias_not_found] Alias '{validatedName}' not found.");
            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    Found = false,
                    Name = validatedName,
                    ErrorCode = "alias_not_found",
                });
            }

            return Task.FromResult(ExitCodes.RuntimeError);
        }

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                Found = true,
                Alias = alias,
            });
        }
        else
        {
            context.Output.WriteResultLine($"Name: {alias.Name}");
            context.Output.WriteResultLine($"Target: {alias.Target}");
            if (!string.IsNullOrEmpty(alias.RelayUrl))
            {
                context.Output.WriteResultLine($"Relay: {alias.RelayUrl}");
            }

            context.Output.WriteResultLine($"Command: {string.Join(' ', alias.Argv)}");
            if (!string.IsNullOrEmpty(alias.Cwd))
            {
                context.Output.WriteResultLine($"Cwd: {alias.Cwd}");
            }

            context.Output.WriteResultLine($"E2EE: {(alias.E2ee ? "true" : "false")}");
            context.Output.WriteResultLine($"Shell: {(alias.Shell ? "true" : "false")}");
        }

        return Task.FromResult(ExitCodes.Success);
    }
}

/// <summary>
/// Removes a saved command alias.
/// </summary>
[Command("remove", Aliases = ["rm"], Description = "Delete a saved mirror command alias.")]
public sealed class MirrorAliasRemoveCommand(AliasStore aliasStore) : CommandBase<MirrorAliasCommand>
{
    private readonly AliasStore _aliasStore = aliasStore ?? throw new ArgumentNullException(nameof(aliasStore));

    [Argument(0, "name", Description = "Alias name to remove.", Required = true)]
    public string Name { get; set; } = string.Empty;

    /// <inheritdoc />
    public override Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var validatedName = AliasNameValidator.ValidateOrThrow(Name, "mirror alias remove", "name");
        var removed = _aliasStore.Remove(context.Paths.DataDirectory, validatedName);

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                Name = validatedName,
                Removed = removed,
            });
        }
        else
        {
            context.Output.WriteResultLine(removed
                ? $"Removed alias '{validatedName}'."
                : $"Alias '{validatedName}' was not found.");
        }

        return Task.FromResult(ExitCodes.Success);
    }
}

/// <summary>
/// Generates executable POSIX sh and Windows <c>.cmd</c> shim scripts for all saved aliases.
/// </summary>
[Command("export-shims", Description = "Export executable POSIX sh and Windows .cmd shim wrappers for saved aliases.")]
public sealed class MirrorAliasExportShimsCommand(AliasStore aliasStore) : CommandBase<MirrorAliasCommand>
{
    private readonly AliasStore _aliasStore = aliasStore ?? throw new ArgumentNullException(nameof(aliasStore));

    [Option("--dir", Description = "Output directory where shim scripts will be written.", Required = true)]
    public string OutputDirectory { get; set; } = string.Empty;

    [Option("--force", Description = "Overwrite existing shim files in the target directory.")]
    public bool Force { get; set; }

    /// <inheritdoc />
    public override Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (string.IsNullOrWhiteSpace(OutputDirectory))
        {
            throw new CommandUsageException("--dir is required.", "mirror alias export-shims", "--dir");
        }

        var result = _aliasStore.ExportShims(context.Paths.DataDirectory, OutputDirectory, Force);

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                result.OutputDirectory,
                WrittenCount = result.WrittenFiles.Count,
                SkippedCount = result.SkippedFiles.Count,
                result.WrittenFiles,
                result.SkippedFiles,
            });
        }
        else
        {
            context.Output.WriteResultLine(
                $"Exported {result.WrittenFiles.Count} shim file(s) to '{result.OutputDirectory}' (skipped {result.SkippedFiles.Count}).");
        }

        return Task.FromResult(ExitCodes.Success);
    }
}
