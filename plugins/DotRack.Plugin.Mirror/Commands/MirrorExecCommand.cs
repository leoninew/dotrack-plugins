using DotRack.Abstractions.Commands;
using DotRack.Plugin.Mirror.Configuration;
using DotRack.Plugin.Mirror.Exec;
using DotRack.Plugin.Mirror.Protocol;
using DotRack.Plugin.Mirror.Security;

namespace DotRack.Plugin.Mirror.Commands;

/// <summary>
/// Executes a remote CLI command on a connected mirror agent via <c>/exec/v1</c>,
/// streaming raw binary <c>stdin</c>/<c>stdout</c>/<c>stderr</c> and propagating the exact remote exit code.
/// </summary>
[Command(
    "exec",
    Description = "Execute a command on a remote mirror agent (pass command after '--').",
    AllowUnmatchedTokens = true)]
public sealed class MirrorExecCommand(
    MirrorExecRunner execRunner,
    MirrorCredentialResolver credentialResolver) : CommandBase<MirrorRootCommand>
{
    private readonly MirrorExecRunner _execRunner = execRunner ?? throw new ArgumentNullException(nameof(execRunner));
    private readonly MirrorCredentialResolver _credentialResolver = credentialResolver ?? throw new ArgumentNullException(nameof(credentialResolver));

    [Option("-t|--target", Description = "Target agent ID (overrides mirror:defaultTarget).")]
    public string? Target { get; set; }

    [Option("-r|--relay", Description = "Relay base URL (overrides mirror:relayUrl).")]
    public string? Relay { get; set; }

    [Option("--cwd", Description = "Optional working directory on the remote agent.")]
    public string? Cwd { get; set; }

    [Option("--timeout", Description = "Execution timeout in seconds (0 uses agent default).")]
    public int TimeoutSeconds { get; set; }

    [Option("--shell", Description = "Run the remote command via the target platform shell (cmd.exe /c or /bin/sh -c).")]
    public bool Shell { get; set; }

    [Option("--raw", Description = "Write raw binary stdout/stderr bytes directly even if JSON format is configured.")]
    public bool Raw { get; set; }

    [Option("--no-stdin", Description = "Do not forward local standard input to the remote process.")]
    public bool NoStdin { get; set; }

    [Option("-e|--env", Description = "Additional environment variables in KEY=VALUE format (repeatable).")]
    public string[]? Env { get; set; }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (TimeoutSeconds < 0)
        {
            throw new CommandUsageException("--timeout cannot be negative.", "mirror exec", "--timeout");
        }

        var settings = MirrorSettings.FromConfiguration(context.Configuration);
        var relayBaseUri = MirrorRelayEndpoint.ResolveBaseUri(Relay, settings, "mirror exec");

        var rawTarget = !string.IsNullOrWhiteSpace(Target) ? Target : settings.DefaultTarget;
        var targetAgentId = AgentIdValidator.ValidateOrThrow(rawTarget, "mirror exec", "--target");

        var argv = ExtractRemoteArgv(context.UnmatchedTokens);
        if (argv.Count == 0 || string.IsNullOrWhiteSpace(argv[0]))
        {
            throw new CommandUsageException(
                "Remote command is required after '--'. Example: dotrack mirror exec -t <agent> -- git status --short",
                "mirror exec");
        }

        var envMap = ParseEnvEntries(Env);
        var callerToken = _credentialResolver.Resolve(context.Secrets, MirrorSecretKind.CallerToken, targetAgentId);
        var hasStdin = !NoStdin && context.Streams.IsInputRedirected;

        var execOptions = new MirrorExecOptions
        {
            RelayBaseUri = relayBaseUri,
            TargetAgentId = targetAgentId,
            CallerToken = callerToken.Value,
            Argv = argv,
            Shell = Shell,
            Cwd = Cwd,
            Env = envMap,
            TimeoutSeconds = TimeoutSeconds,
            HasStdin = hasStdin,
            RawMode = Raw,
        };

        return await _execRunner
            .ExecuteAsync(execOptions, context, cancellationToken)
            .ConfigureAwait(false);
    }

    private static IReadOnlyList<string> ExtractRemoteArgv(IReadOnlyList<string> unmatchedTokens)
    {
        if (unmatchedTokens is null || unmatchedTokens.Count == 0)
        {
            return [];
        }

        // Guard against a literal leading "--" if invoked directly outside System.CommandLine token splitting.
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
                throw new CommandUsageException(
                    "Invalid --env entry: expected KEY=VALUE.",
                    "mirror exec",
                    "--env");
            }

            var eqIndex = entry.IndexOf('=');
            if (eqIndex <= 0)
            {
                throw new CommandUsageException(
                    $"Invalid --env entry '{entry}': expected KEY=VALUE with a non-empty key.",
                    "mirror exec",
                    "--env");
            }

            var key = entry[..eqIndex];
            var value = entry[(eqIndex + 1)..];
            map[key] = value;
        }

        return map;
    }
}
