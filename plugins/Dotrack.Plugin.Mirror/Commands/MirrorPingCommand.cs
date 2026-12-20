using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Relay;
using Microsoft.Extensions.DependencyInjection;

namespace Dotrack.Plugin.Mirror.Commands;

/// <summary>
/// Sends an end-to-end <c>PING</c> probe over <c>/exec/v1?agent=&lt;id&gt;</c> and reports both end-to-end RTT and relay RTT.
/// </summary>
[Command("ping", Description = "Probe end-to-end connectivity and latency to a target agent via the relay.")]
public sealed class MirrorPingCommand : CommandBase<MirrorRootCommand>
{
    private readonly MirrorPingService _pingService;
    private readonly TrustedDeviceStore _trustStore;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorPingCommand"/> class using the shared ping service.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorPingCommand(MirrorPingService pingService, TrustedDeviceStore trustStore)
    {
        _pingService = pingService ?? throw new ArgumentNullException(nameof(pingService));
        _trustStore = trustStore ?? throw new ArgumentNullException(nameof(trustStore));
    }

    /// <summary>
    /// Compatibility constructor using a default <see cref="TrustedDeviceStore"/>.
    /// </summary>
    public MirrorPingCommand(MirrorPingService pingService)
        : this(pingService, new TrustedDeviceStore())
    {
    }

    /// <summary>
    /// Compatibility constructor accepting <see cref="IMirrorWebSocketConnector"/> directly.
    /// </summary>
    internal MirrorPingCommand(IMirrorWebSocketConnector webSocketConnector)
        : this(new MirrorPingService(webSocketConnector), new TrustedDeviceStore())
    {
    }

    [Argument(0, "target", Description = "Target agent ID (overrides --target and mirror:defaultTarget).", Required = false)]
    public string? TargetArgument { get; set; }

    [Option("-t|--target", Description = "Target agent ID (overrides mirror:defaultTarget).")]
    public string? TargetOption { get; set; }

    [Option("-r|--relay", Description = "Relay base URL (overrides mirror:relayUrl).")]
    public string? Relay { get; set; }

    [Option("--timeout", Description = "Probe timeout in seconds (default: 10).")]
    public int TimeoutSeconds { get; set; } = MirrorProtocolConstants.HeartbeatTimeoutSeconds;

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (TimeoutSeconds <= 0)
        {
            throw new CommandUsageException("--timeout must be a positive integer.", "mirror ping", "--timeout");
        }

        var settings = MirrorSettings.FromContext(context);

        var rawTarget = !string.IsNullOrWhiteSpace(TargetArgument)
            ? TargetArgument
            : !string.IsNullOrWhiteSpace(TargetOption)
                ? TargetOption
                : settings.DefaultTarget;

        var resolvedTarget = MirrorTargetResolver.Resolve(context, settings, _trustStore, rawTarget, Relay, "mirror ping");
        var relayBaseUri = resolvedTarget.RelayBaseUri;
        var targetAgentId = resolvedTarget.AgentId;

        var outcome = await _pingService
            .ProbeAsync(relayBaseUri, targetAgentId, TimeoutSeconds, cancellationToken)
            .ConfigureAwait(false);

        if (outcome.ExitCode == ExitCodes.Cancelled)
        {
            return ExitCodes.Cancelled;
        }

        if (!outcome.TransportOk)
        {
            var errorCode = outcome.ErrorCode ?? MirrorErrorCodes.InternalError;
            var message = outcome.Message ?? "Ping probe failed.";
            context.Output.WriteError($"[mirror:{errorCode}] {message}");
            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    TransportOk = false,
                    outcome.RelayUrl,
                    outcome.AgentId,
                    ErrorCode = errorCode,
                    Message = message,
                });
            }

            return outcome.ExitCode;
        }

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                TransportOk = true,
                outcome.RelayUrl,
                outcome.AgentId,
                outcome.AgentOnline,
                outcome.Generation,
                outcome.RelayRttMs,
                outcome.EndToEndRttMs,
                outcome.ClientTsMs,
            });
        }
        else
        {
            context.Output.WriteResultLine(
                $"pong from {outcome.AgentId}: online={outcome.AgentOnline.ToString().ToLowerInvariant()} generation={outcome.Generation} relayRtt={outcome.RelayRttMs}ms rtt={outcome.EndToEndRttMs}ms");
        }

        return ExitCodes.Success;
    }
}
