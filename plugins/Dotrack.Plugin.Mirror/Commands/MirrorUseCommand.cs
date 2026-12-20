using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.ControlPlane;
using Dotrack.Plugin.Mirror.Device;
using Microsoft.Extensions.DependencyInjection;

namespace Dotrack.Plugin.Mirror.Commands;

/// <summary>
/// Switches the active profile's default target host and relay URL (<c>dotrack mirror use &lt;alias|agentId&gt;</c>).
/// </summary>
[Command("use", Description = "Switch the active profile default target host by alias or agentId.")]
public sealed class MirrorUseCommand : CommandBase<MirrorRootCommand>
{
    private readonly IClientControlPlane _clientControlPlane;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorUseCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorUseCommand(IClientControlPlane clientControlPlane)
    {
        _clientControlPlane = clientControlPlane ?? throw new ArgumentNullException(nameof(clientControlPlane));
    }

    [Argument(0, "selector", Description = "Paired host alias or agentId to set as default.", Required = true)]
    public string Selector { get; set; } = string.Empty;

    /// <inheritdoc />
    public override Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (string.IsNullOrWhiteSpace(Selector))
        {
            throw new CommandUsageException("Host selector (alias or agentId) is required.", "mirror use", "selector");
        }

        var profileName = MirrorProfileSettingsStore.SanitizeProfileName(context.ActiveProfile);
        try
        {
            var selected = _clientControlPlane.SwitchDefaultHost(
                context.Paths.DataDirectory,
                context.ActiveProfile,
                Selector.Trim());

            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    SchemaVersion = ControlPlaneSchema.CurrentVersion,
                    Ok = true,
                    Profile = profileName,
                    DefaultTarget = selected.AgentId,
                    selected.Alias,
                    selected.RelayUrl,
                    selected.AgentFingerprint,
                });
            }
            else
            {
                var aliasPart = string.IsNullOrWhiteSpace(selected.Alias) ? string.Empty : $" (alias '{selected.Alias}')";
                context.Output.WriteResultLine($"Switched default target in profile '{profileName}' to '{selected.AgentId}'{aliasPart} ({selected.RelayUrl}).");
            }

            return Task.FromResult(ExitCodes.Success);
        }
        catch (TrustStoreException ex)
        {
            context.Output.WriteError($"[mirror:{ex.ErrorCode}] {ex.Message}");
            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    SchemaVersion = ControlPlaneSchema.CurrentVersion,
                    Ok = false,
                    Profile = profileName,
                    ErrorCode = ex.ErrorCode,
                    Message = ex.Message,
                });
            }

            return Task.FromResult(ExitCodes.RuntimeError);
        }
    }
}
