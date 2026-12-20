using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Security;
using Microsoft.Extensions.DependencyInjection;

namespace Dotrack.Plugin.Mirror.Commands;

/// <summary>
/// Issues, lists, or clears short-lived one-time join codes for zero-approval client pairing (<c>dotrack mirror invite</c>).
/// </summary>
[Command("invite", Description = "Issue, list, or clear one-time join codes for automatic client pairing on this agent host.")]
public sealed class MirrorInviteCommand : CommandBase<MirrorRootCommand>
{
    private readonly JoinCodeStore _joinCodeStore;
    private readonly MirrorProfileSettingsStore _profileStore;
    private readonly DeviceIdentityStore _identityStore;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorInviteCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorInviteCommand(
        JoinCodeStore joinCodeStore,
        MirrorProfileSettingsStore profileStore,
        DeviceIdentityStore identityStore)
    {
        _joinCodeStore = joinCodeStore ?? throw new ArgumentNullException(nameof(joinCodeStore));
        _profileStore = profileStore ?? throw new ArgumentNullException(nameof(profileStore));
        _identityStore = identityStore ?? throw new ArgumentNullException(nameof(identityStore));
    }

    /// <summary>
    /// Compatibility constructor using a default <see cref="DeviceIdentityStore"/>.
    /// </summary>
    public MirrorInviteCommand(
        JoinCodeStore joinCodeStore,
        MirrorProfileSettingsStore profileStore)
        : this(joinCodeStore, profileStore, new DeviceIdentityStore())
    {
    }

    /// <summary>
    /// Convenience constructor using default stores.
    /// </summary>
    public MirrorInviteCommand(JoinCodeStore joinCodeStore)
        : this(joinCodeStore, new MirrorProfileSettingsStore(), new DeviceIdentityStore())
    {
    }

    [Option("-a|--agent-id", Description = "Target agent ID scope (defaults to profile agentId or sanitized hostname).")]
    public string? AgentId { get; set; }

    [Option("-r|--relay", Description = "Relay base URL embedded into the copy-paste setup client command (defaults to profile relayUrl).")]
    public string? Relay { get; set; }

    [Option("--ttl", Description = "Join code lifetime in seconds (30-3600, default: 300).")]
    public int TtlSeconds { get; set; } = MirrorProtocolConstants.JoinCodeDefaultTtlSeconds;

    [Option("--uses", Description = "Maximum number of uses before automatic destruction (1-20, default: 1).")]
    public int MaxUses { get; set; } = MirrorProtocolConstants.JoinCodeDefaultMaxUses;

    [Option("--label", Description = "Optional operator note describing the intended client device or recipient.")]
    public string? Label { get; set; }

    [Option("--list", Description = "List active join code metadata (never prints plaintext codes).")]
    public bool List { get; set; }

    [Option("--clear", Description = "Clear active join codes (scoped to --agent-id if specified, otherwise clears all).")]
    public bool Clear { get; set; }

    /// <inheritdoc />
    public override Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (List && Clear)
        {
            throw new CommandUsageException(
                "--list and --clear cannot be used together.",
                "mirror invite",
                "--clear");
        }

        var settings = MirrorSettings.FromContext(context, _profileStore);

        if (List)
        {
            var filterAgent = !string.IsNullOrWhiteSpace(AgentId)
                ? AgentIdValidator.ValidateOrThrow(AgentId, "mirror invite", "--agent-id")
                : null;
            var active = _joinCodeStore.ListActive(context.Paths.DataDirectory, filterAgent);

            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    Ok = true,
                    Action = "list",
                    Count = active.Count,
                    Codes = active.Select(static c => new
                    {
                        c.Id,
                        c.AgentId,
                        c.Label,
                        c.CreatedAt,
                        c.ExpiresAt,
                        c.MaxUses,
                        c.RemainingUses,
                        c.FailedAttempts,
                    }),
                });
            }
            else if (active.Count == 0)
            {
                context.Output.WriteResultLine("No active join codes.");
            }
            else
            {
                context.Output.WriteResultLine($"Active join codes ({active.Count}):");
                foreach (var c in active)
                {
                    var labelSuffix = string.IsNullOrWhiteSpace(c.Label) ? string.Empty : $" label={c.Label}";
                    context.Output.WriteResultLine(
                        $"  {c.Id}  agent={c.AgentId ?? "*"}  remaining={c.RemainingUses}/{c.MaxUses}  failed={c.FailedAttempts}/{MirrorProtocolConstants.JoinCodeMaxFailedAttempts}  expires={c.ExpiresAt}{labelSuffix}");
                }
            }

            return Task.FromResult(ExitCodes.Success);
        }

        if (Clear)
        {
            var clearAgent = !string.IsNullOrWhiteSpace(AgentId)
                ? AgentIdValidator.ValidateOrThrow(AgentId, "mirror invite", "--agent-id")
                : null;
            var clearedCount = _joinCodeStore.Clear(context.Paths.DataDirectory, clearAgent);

            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    Ok = true,
                    Action = "clear",
                    AgentId = clearAgent,
                    Cleared = clearedCount,
                });
            }
            else
            {
                var scopeDesc = clearAgent is null ? "all agents" : $"agent '{clearAgent}'";
                context.Output.WriteResultLine($"Cleared {clearedCount} active join code(s) for {scopeDesc}.");
            }

            return Task.FromResult(ExitCodes.Success);
        }

        if (TtlSeconds < MirrorProtocolConstants.JoinCodeMinTtlSeconds ||
            TtlSeconds > MirrorProtocolConstants.JoinCodeMaxTtlSeconds)
        {
            throw new CommandUsageException(
                $"--ttl must be between {MirrorProtocolConstants.JoinCodeMinTtlSeconds} and {MirrorProtocolConstants.JoinCodeMaxTtlSeconds} seconds.",
                "mirror invite",
                "--ttl");
        }

        if (MaxUses < 1 || MaxUses > MirrorProtocolConstants.JoinCodeMaxUsesLimit)
        {
            throw new CommandUsageException(
                $"--uses must be between 1 and {MirrorProtocolConstants.JoinCodeMaxUsesLimit}.",
                "mirror invite",
                "--uses");
        }

        var resolvedAgentId = !string.IsNullOrWhiteSpace(AgentId)
            ? AgentIdValidator.ValidateOrThrow(AgentId, "mirror invite", "--agent-id")
            : !string.IsNullOrWhiteSpace(settings.AgentId)
                ? AgentIdValidator.ValidateOrThrow(settings.AgentId, "mirror invite", "--agent-id")
                : AgentIdValidator.ResolveDefaultFromHostname();

        string? normalizedRelayUrl = null;
        if (!string.IsNullOrWhiteSpace(Relay) || !string.IsNullOrWhiteSpace(settings.RelayUrl))
        {
            var relayUri = MirrorRelayEndpoint.ResolveBaseUri(Relay, settings, "mirror invite");
            normalizedRelayUrl = relayUri.ToString().TrimEnd('/');
        }

        var created = _joinCodeStore.Create(
            context.Paths.DataDirectory,
            resolvedAgentId,
            TtlSeconds,
            MaxUses,
            Label);

        var relayArg = normalizedRelayUrl ?? "<relay-url>";
        var clientCommand = $"dotrack mirror setup client -r {relayArg} -t {resolvedAgentId} --join-code {created.DisplayCode}";
        var agentFingerprint = _identityStore.TryGet(context.Paths.DataDirectory)?.Fingerprint;
        string? joinToken = null;
        string? joinCommand = null;
        if (!string.IsNullOrWhiteSpace(normalizedRelayUrl))
        {
            joinToken = JoinTokenCodec.Encode(normalizedRelayUrl, resolvedAgentId, created.DisplayCode, agentFingerprint);
            joinCommand = $"dotrack mirror join {joinToken}";
        }

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                Ok = true,
                Action = "create",
                created.Record.Id,
                AgentId = resolvedAgentId,
                RelayUrl = normalizedRelayUrl,
                AgentFingerprint = agentFingerprint,
                JoinCode = created.DisplayCode,
                JoinToken = joinToken,
                JoinCommand = joinCommand,
                created.Record.Label,
                created.Record.CreatedAt,
                created.Record.ExpiresAt,
                TtlSeconds,
                created.Record.MaxUses,
                created.Record.RemainingUses,
                ClientCommand = clientCommand,
            });
        }
        else
        {
            context.Output.WriteResultLine($"Issued one-time join code for agent '{resolvedAgentId}':");
            context.Output.WriteResultLine($"  Join Code  : {created.DisplayCode}");
            if (joinToken is not null)
            {
                context.Output.WriteResultLine($"  Join Token : {joinToken}");
            }

            context.Output.WriteResultLine($"  Code ID    : {created.Record.Id}");
            context.Output.WriteResultLine($"  Expires At : {created.Record.ExpiresAt} ({TtlSeconds}s)");
            context.Output.WriteResultLine($"  Max Uses   : {created.Record.MaxUses}");
            if (!string.IsNullOrWhiteSpace(created.Record.Label))
            {
                context.Output.WriteResultLine($"  Label      : {created.Record.Label}");
            }

            context.Output.WriteResultLine("Run on client host:");
            if (joinCommand is not null)
            {
                context.Output.WriteResultLine($"  {joinCommand}");
            }

            context.Output.WriteResultLine($"  {clientCommand}");
        }

        return Task.FromResult(ExitCodes.Success);
    }
}
