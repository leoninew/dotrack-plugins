using DotRack.Abstractions.Commands;
using DotRack.Abstractions.Output;
using DotRack.Plugin.Mirror.Configuration;
using DotRack.Plugin.Mirror.Protocol;
using DotRack.Plugin.Mirror.Relay;
using DotRack.Plugin.Mirror.Security;

namespace DotRack.Plugin.Mirror.Commands;

/// <summary>
/// Queries <c>GET /v1/agents</c> on the configured relay using Bearer authentication to list online agents.
/// </summary>
[Command("targets", Description = "List online mirror agents currently connected to the relay.")]
public sealed class MirrorTargetsCommand(
    IRelayHttpClient relayHttpClient,
    MirrorCredentialResolver credentialResolver) : CommandBase<MirrorRootCommand>
{
    private readonly IRelayHttpClient _relayHttpClient = relayHttpClient ?? throw new ArgumentNullException(nameof(relayHttpClient));
    private readonly MirrorCredentialResolver _credentialResolver = credentialResolver ?? throw new ArgumentNullException(nameof(credentialResolver));

    [Option("-r|--relay", Description = "Relay base URL (overrides mirror:relayUrl).")]
    public string? Relay { get; set; }

    [Option("--api-token", Description = "Explicit bearer token for GET /v1/agents (overrides env and ISecretStore).")]
    public string? ApiToken { get; set; }

    [Option("-a|--agent-id", Description = "Optional agent ID to select a node-scoped agent-secret as fallback bearer token.")]
    public string? AgentId { get; set; }

    [Option("--tag", Description = "Filter online agents by capability/routing tag.")]
    public string? Tag { get; set; }

    [Option("--timeout", Description = "Request timeout in seconds (default: 10).")]
    public int TimeoutSeconds { get; set; } = MirrorProtocolConstants.HeartbeatTimeoutSeconds;

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (TimeoutSeconds <= 0)
        {
            throw new CommandUsageException("--timeout must be a positive integer.", "mirror targets", "--timeout");
        }

        var settings = MirrorSettings.FromConfiguration(context.Configuration);
        var relayBaseUri = MirrorRelayEndpoint.ResolveBaseUri(Relay, settings, "mirror targets");

        var validatedAgentId = string.IsNullOrWhiteSpace(AgentId)
            ? settings.DefaultTarget
            : AgentIdValidator.ValidateOrThrow(AgentId, "mirror targets", "--agent-id");

        var bearer = _credentialResolver.ResolveRelayHttpBearerToken(
            context.Secrets,
            agentId: validatedAgentId,
            explicitApiToken: ApiToken);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));

        try
        {
            var response = await _relayHttpClient
                .GetAgentsAsync(relayBaseUri, bearer.Value, Tag, timeoutCts.Token)
                .ConfigureAwait(false);

            var agents = response.Agents ?? [];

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
                foreach (var agent in agents)
                {
                    var tagsText = agent.Tags is { Count: > 0 }
                        ? $"\ttags={string.Join(',', agent.Tags)}"
                        : string.Empty;
                    var policyText = !string.IsNullOrWhiteSpace(agent.Capabilities?.PolicyMode)
                        ? $"\tpolicy={agent.Capabilities.PolicyMode}"
                        : string.Empty;

                    context.Output.WriteResultLine(
                        $"{agent.AgentId}\t{agent.Os}/{agent.Arch}\tgen={agent.Generation}\tstreams={agent.ActiveStreams}{policyText}{tagsText}\thost={agent.Hostname}\tdir={agent.WorkDir}");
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
            WriteTargetsError(context, relayBaseUri, MirrorErrorCodes.RelayUnreachable, "Timed out waiting for relay /v1/agents response.");
            return MirrorProtocolConstants.ExitCodeTransportError;
        }
        catch (RelayRequestException ex)
        {
            WriteTargetsError(context, relayBaseUri, ex.ErrorCode, ex.Message);
            return MirrorProtocolConstants.ExitCodeTransportError;
        }
    }

    private static void WriteTargetsError(ICommandContext context, Uri relayBaseUri, string errorCode, string message)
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
