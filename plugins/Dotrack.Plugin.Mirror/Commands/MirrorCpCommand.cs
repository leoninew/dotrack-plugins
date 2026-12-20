using Dotrack.Abstractions.Commands;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Security;
using Dotrack.Plugin.Mirror.Transfer;
using Microsoft.Extensions.DependencyInjection;

namespace Dotrack.Plugin.Mirror.Commands;

/// <summary>
/// <c>scp</c>-style copy command routing <c>local -&gt; agent:remote</c> to upload and
/// <c>agent:remote -&gt; local</c> to download (<c>dotrack mirror cp &lt;source&gt; &lt;destination&gt;</c>).
/// </summary>
[Command("cp", Description = "Copy files or directories (-R) between local host and a remote mirror agent (<agent>:<path>).")]
public sealed class MirrorCpCommand : MirrorFileTransferCommandBase
{
    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorCpCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorCpCommand(
        MirrorFileTransferRunner transferRunner,
        MirrorCredentialResolver credentialResolver,
        DeviceIdentityStore identityStore,
        TrustedDeviceStore trustStore)
        : base(transferRunner, credentialResolver, identityStore, trustStore)
    {
    }

    [Argument(0, "source", Description = "Local path or remote '<agentId>:<path>' source.", Required = true)]
    public string Source { get; set; } = string.Empty;

    [Argument(1, "destination", Description = "Local path or remote '<agentId>:<path>' destination.", Required = true)]
    public string Destination { get; set; } = string.Empty;

    /// <inheritdoc />
    protected override string CommandName => "mirror cp";

    /// <inheritdoc />
    protected override MirrorCpResolution ResolveTransferPlan(ICommandContext context, MirrorSettings settings, TrustedDeviceStore trustStore)
    {
        _ = settings;
        var plan = MirrorCpPathParser.ResolvePair(Source, Destination, explicitTargetOption: null, Recursive, CommandName);
        var pairedEndpoint = trustStore.ResolvePairedTarget(context.Paths.DataDirectory, plan.TargetAgentId);
        var resolvedEndpointAgentId = pairedEndpoint?.AgentId ?? plan.TargetAgentId;

        if (!string.IsNullOrWhiteSpace(Target))
        {
            var pairedExplicit = trustStore.ResolvePairedTarget(context.Paths.DataDirectory, Target.Trim());
            var resolvedExplicitAgentId = pairedExplicit?.AgentId ?? Target.Trim();
            if (!string.Equals(resolvedExplicitAgentId, resolvedEndpointAgentId, StringComparison.Ordinal))
            {
                throw new CommandUsageException(
                    $"Target option '--target {Target.Trim()}' conflicts with remote endpoint agent '{plan.TargetAgentId}'.",
                    CommandName,
                    "--target");
            }
        }

        return plan with { TargetAgentId = resolvedEndpointAgentId };
    }
}
