using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Relay;
using Dotrack.Plugin.Mirror.Security;
using Microsoft.Extensions.DependencyInjection;

namespace Dotrack.Plugin.Mirror.Commands;

/// <summary>
/// Queries declared Stage 3 capabilities, tags, policy mode, and exposed tools for online agents
/// via <c>GET /v1/agents/{agentId}</c> or <c>GET /v1/agents</c>.
/// </summary>
[Command(
    "capabilities",
    Aliases = ["caps"],
    Description = "Inspect declared policy mode, tags, E2EE support, and exposed tools of online mirror agents.")]
public sealed class MirrorCapabilitiesCommand : CommandBase<MirrorRootCommand>
{
    private readonly IRelayHttpClient _relayHttpClient;
    private readonly MirrorCredentialResolver _credentialResolver;
    private readonly DeviceIdentityStore _identityStore;
    private readonly TrustedDeviceStore _trustStore;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorCapabilitiesCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorCapabilitiesCommand(
        IRelayHttpClient relayHttpClient,
        MirrorCredentialResolver credentialResolver,
        DeviceIdentityStore identityStore,
        TrustedDeviceStore trustStore)
    {
        _relayHttpClient = relayHttpClient ?? throw new ArgumentNullException(nameof(relayHttpClient));
        _credentialResolver = credentialResolver ?? throw new ArgumentNullException(nameof(credentialResolver));
        _identityStore = identityStore ?? throw new ArgumentNullException(nameof(identityStore));
        _trustStore = trustStore ?? throw new ArgumentNullException(nameof(trustStore));
    }

    /// <summary>
    /// Compatibility constructor using the default <see cref="TrustedDeviceStore"/>.
    /// </summary>
    public MirrorCapabilitiesCommand(
        IRelayHttpClient relayHttpClient,
        MirrorCredentialResolver credentialResolver,
        DeviceIdentityStore identityStore)
        : this(relayHttpClient, credentialResolver, identityStore, new TrustedDeviceStore())
    {
    }

    /// <summary>
    /// Convenience constructor using default stores.
    /// </summary>
    public MirrorCapabilitiesCommand(
        IRelayHttpClient relayHttpClient,
        MirrorCredentialResolver credentialResolver)
        : this(relayHttpClient, credentialResolver, new DeviceIdentityStore(), new TrustedDeviceStore())
    {
    }

    [Argument(0, "target", Description = "Optional target agent ID to query directly via GET /v1/agents/{agentId}.", Required = false)]
    public string? TargetArgument { get; set; }

    [Option("-t|--target", Description = "Optional target agent ID (overrides positional target).")]
    public string? Target { get; set; }

    [Option("-r|--relay", Description = "Relay base URL (overrides mirror:relayUrl).")]
    public string? Relay { get; set; }

    [Option("--api-token", Description = "Explicit bearer token for relay HTTP API (overrides env and ISecretStore).")]
    public string? ApiToken { get; set; }

    [Option("-a|--agent-id", Description = "Optional agent ID used when signing requests with local Ed25519 device identity (defaults to sanitized hostname).")]
    public string? AgentId { get; set; }

    [Option("--tag", Description = "Optional tag filter when querying all online agents.")]
    public string? Tag { get; set; }

    [Option("--timeout", Description = "Request timeout in seconds (default: 10).")]
    public int TimeoutSeconds { get; set; } = MirrorProtocolConstants.HeartbeatTimeoutSeconds;

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (TimeoutSeconds <= 0)
        {
            throw new CommandUsageException("--timeout must be a positive integer.", "mirror capabilities", "--timeout");
        }

        var settings = MirrorSettings.FromContext(context);
        var rawExplicitTarget = !string.IsNullOrWhiteSpace(Target) ? Target : TargetArgument;
        Uri relayBaseUri;
        string? validatedTarget = null;
        if (!string.IsNullOrWhiteSpace(rawExplicitTarget))
        {
            var resolvedTarget = MirrorTargetResolver.Resolve(context, settings, _trustStore, rawExplicitTarget, Relay, "mirror capabilities");
            validatedTarget = resolvedTarget.AgentId;
            relayBaseUri = resolvedTarget.RelayBaseUri;
        }
        else
        {
            relayBaseUri = MirrorRelayEndpoint.ResolveBaseUri(Relay, settings, "mirror capabilities");
        }

        var bearer = _credentialResolver.ResolveRelayHttpBearerToken(
            context.Secrets,
            explicitApiToken: ApiToken);

        RelayApiDeviceAuth? deviceAuth = null;
        if (!bearer.HasValue)
        {
            var localIdentity = _identityStore.TryGet(context.Paths.DataDirectory);
            var localSeed = _identityStore.TryGetPrivateKeySeed(context.Secrets);
            if (localIdentity is not null && !string.IsNullOrEmpty(localSeed))
            {
                var signingAgentId = !string.IsNullOrWhiteSpace(AgentId)
                    ? AgentIdValidator.ValidateOrThrow(AgentId, "mirror capabilities", "--agent-id")
                    : AgentIdValidator.ResolveDefaultFromHostname();
                deviceAuth = new RelayApiDeviceAuth(signingAgentId, localIdentity.DeviceId, localSeed);
            }
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));

        try
        {
            if (validatedTarget is not null)
            {
                var detail = await _relayHttpClient
                    .GetAgentAsync(relayBaseUri, validatedTarget, bearer.Value, deviceAuth, timeoutCts.Token)
                    .ConfigureAwait(false);

                if (context.Format == OutputFormat.Json)
                {
                    context.Output.WriteJson(new
                    {
                        TransportOk = true,
                        RelayUrl = relayBaseUri.ToString().TrimEnd('/'),
                        detail.Agent,
                    });
                }
                else
                {
                    WriteAgentCapabilitiesText(context, detail.Agent);
                }

                return ExitCodes.Success;
            }

            var list = await _relayHttpClient
                .GetAgentsAsync(relayBaseUri, bearer.Value, Tag, deviceAuth, timeoutCts.Token)
                .ConfigureAwait(false);

            var agents = list.Agents ?? [];
            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    TransportOk = true,
                    RelayUrl = relayBaseUri.ToString().TrimEnd('/'),
                    Tag = string.IsNullOrWhiteSpace(Tag) ? null : Tag.Trim(),
                    Count = agents.Count,
                    Agents = agents,
                });
            }
            else if (agents.Count == 0)
            {
                context.Output.WriteResultLine("No online agents.");
            }
            else
            {
                for (var i = 0; i < agents.Count; i++)
                {
                    if (i > 0)
                    {
                        context.Output.WriteResultLine();
                    }

                    WriteAgentCapabilitiesText(context, agents[i]);
                }
            }

            return ExitCodes.Success;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return ExitCodes.Cancelled;
        }
        catch (OperationCanceledException)
        {
            WriteError(context, relayBaseUri, MirrorErrorCodes.RelayUnreachable, "Timed out waiting for relay capabilities response.");
            return MirrorProtocolConstants.ExitCodeTransportError;
        }
        catch (RelayRequestException ex)
        {
            WriteError(context, relayBaseUri, ex.ErrorCode, ex.Message);
            return MirrorProtocolConstants.ExitCodeTransportError;
        }
    }

    private static void WriteAgentCapabilitiesText(ICommandContext context, RelayAgentInfo agent)
    {
        context.Output.WriteResultLine($"Agent: {agent.AgentId} ({agent.Os}/{agent.Arch}, host={agent.Hostname}, version={agent.AgentVersion})");
        if (!string.IsNullOrWhiteSpace(agent.DeviceId) || !string.IsNullOrWhiteSpace(agent.Fingerprint))
        {
            context.Output.WriteResultLine($"Identity: deviceId={agent.DeviceId ?? "(unknown)"}, fingerprint={agent.Fingerprint ?? "(unknown)"}");
        }

        if (agent.Tags is { Count: > 0 })
        {
            context.Output.WriteResultLine($"Tags: {string.Join(", ", agent.Tags)}");
        }

        var caps = agent.Capabilities;
        if (caps is null)
        {
            context.Output.WriteResultLine("Capabilities: (not advertised)");
            return;
        }

        context.Output.WriteResultLine(
            $"Policy: mode={caps.PolicyMode ?? "unrestricted"}, allowShell={caps.AllowShell}, supportsE2EE={caps.SupportsE2ee}, requireE2EE={caps.RequireE2ee}, supportsDetach={caps.SupportsDetach}");

        if (caps.AllowedCommands is { Count: > 0 })
        {
            context.Output.WriteResultLine($"AllowedCommands: {string.Join(", ", caps.AllowedCommands)}");
        }

        if (caps.ExposedTools is { Count: > 0 })
        {
            context.Output.WriteResultLine("ExposedTools:");
            foreach (var tool in caps.ExposedTools)
            {
                var status = tool.Available ? $"available ({tool.Path})" : "unavailable";
                context.Output.WriteResultLine($"  - {tool.Name}: {status}");
            }
        }
    }

    private static void WriteError(ICommandContext context, Uri relayBaseUri, string errorCode, string message)
    {
        context.Output.WriteError($"[mirror:{errorCode}] {message}");
        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                TransportOk = false,
                RelayUrl = relayBaseUri.ToString().TrimEnd('/'),
                ErrorCode = errorCode,
                Message = message,
            });
        }
    }
}
