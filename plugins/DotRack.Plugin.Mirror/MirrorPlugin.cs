using System.Net.Http.Headers;
using DotRack.Abstractions.Commands;
using DotRack.Abstractions.Plugins;
using DotRack.Plugin.Mirror.Agent;
using DotRack.Plugin.Mirror.Aliases;
using DotRack.Plugin.Mirror.Commands;
using DotRack.Plugin.Mirror.Configuration;
using DotRack.Plugin.Mirror.Device;
using DotRack.Plugin.Mirror.Exec;
using DotRack.Plugin.Mirror.Policy;
using DotRack.Plugin.Mirror.Protocol;
using DotRack.Plugin.Mirror.Relay;
using DotRack.Plugin.Mirror.Security;
using DotRack.Plugin.Mirror.Transfer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DotRack.Plugin.Mirror;

/// <summary>
/// Entry point for the DotRack Mirror plugin.
/// </summary>
[PluginMetadata(
    "dotrack-mirror-plugin",
    DisplayName = "DotRack Mirror",
    Description = "Cross-network CLI command mirroring plugin for DotRack.",
    HostApiVersion = "0.2",
    MinHostVersion = "0.0.2")]
public sealed class MirrorPlugin : IDotRackPlugin
{
    /// <inheritdoc />
    public void Configure(IPluginBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.Services.TryAddSingleton<IEnvironmentVariableProvider, SystemEnvironmentVariableProvider>();
        builder.Services.TryAddSingleton<MirrorCredentialResolver>();
        builder.Services.TryAddSingleton<HttpClient>(static _ => CreateDefaultHttpClient());
        builder.Services.TryAddSingleton<IRelayBinaryManager, RelayBinaryManager>();
        builder.Services.TryAddSingleton<IRelayProcessRunner, RelayProcessRunner>();
        builder.Services.TryAddSingleton<IRelayHttpClient, RelayHttpClient>();
        builder.Services.TryAddSingleton<IMirrorWebSocketConnector, ClientWebSocketConnector>();
        builder.Services.TryAddSingleton<DeviceIdentityStore>();
        builder.Services.TryAddSingleton<TrustedDeviceStore>();
        builder.Services.TryAddSingleton<JoinCodeStore>();
        builder.Services.TryAddSingleton<MirrorProfileSettingsStore>();
        builder.Services.TryAddSingleton<MirrorPairingService>();
        builder.Services.TryAddSingleton<MirrorPingService>();
        builder.Services.TryAddSingleton<AliasStore>();
        builder.Services.TryAddSingleton<ToolCapabilityProber>(static _ => new ToolCapabilityProber());
        builder.Services.TryAddSingleton<MirrorAgentRunner>(static sp =>
            new MirrorAgentRunner(
                sp.GetRequiredService<IMirrorWebSocketConnector>(),
                trustStore: sp.GetRequiredService<TrustedDeviceStore>(),
                capabilityProber: sp.GetRequiredService<ToolCapabilityProber>(),
                joinCodeStore: sp.GetRequiredService<JoinCodeStore>()));
        builder.Services.TryAddSingleton<MirrorExecRunner>(static sp =>
            new MirrorExecRunner(
                sp.GetRequiredService<IMirrorWebSocketConnector>(),
                sp.GetRequiredService<IRelayHttpClient>()));
        builder.Services.TryAddSingleton<MirrorFileTransferRunner>(static sp =>
            new MirrorFileTransferRunner(
                sp.GetRequiredService<IMirrorWebSocketConnector>(),
                sp.GetRequiredService<IRelayHttpClient>()));

        builder.AddCommand<MirrorRootCommand>();

        builder.AddCommand<MirrorSetupCommand>();
        builder.AddCommand<MirrorSetupAgentCommand>();
        builder.AddCommand<MirrorSetupClientCommand>();

        builder.AddCommand<MirrorRelayCommand>();
        builder.AddCommand<MirrorRelayDownloadCommand>();
        builder.AddCommand<MirrorRelayPathCommand>();
        builder.AddCommand<MirrorRelayStartCommand>();
        builder.AddCommand<MirrorRelayStatusCommand>();

        builder.AddCommand<MirrorAuthCommand>();
        builder.AddCommand<MirrorAuthSetCommand>();
        builder.AddCommand<MirrorAuthShowCommand>();
        builder.AddCommand<MirrorAuthClearCommand>();

        builder.AddCommand<MirrorDeviceCommand>();
        builder.AddCommand<MirrorDeviceInitCommand>();
        builder.AddCommand<MirrorDeviceShowCommand>();
        builder.AddCommand<MirrorDeviceRotateCommand>();

        builder.AddCommand<MirrorPairCommand>();
        builder.AddCommand<MirrorInviteCommand>();

        builder.AddCommand<MirrorTrustCommand>();
        builder.AddCommand<MirrorTrustListCommand>();
        builder.AddCommand<MirrorTrustPendingCommand>();
        builder.AddCommand<MirrorTrustApproveCommand>();
        builder.AddCommand<MirrorTrustRejectCommand>();
        builder.AddCommand<MirrorTrustRevokeCommand>();

        builder.AddCommand<MirrorAliasCommand>();
        builder.AddCommand<MirrorAliasSetCommand>();
        builder.AddCommand<MirrorAliasListCommand>();
        builder.AddCommand<MirrorAliasShowCommand>();
        builder.AddCommand<MirrorAliasRemoveCommand>();
        builder.AddCommand<MirrorAliasExportShimsCommand>();
        builder.AddCommand<MirrorRunCommand>();

        builder.AddCommand<MirrorTargetsCommand>();
        builder.AddCommand<MirrorCapabilitiesCommand>();
        builder.AddCommand<MirrorJobsCommand>();
        builder.AddCommand<MirrorJobsListCommand>();
        builder.AddCommand<MirrorJobsStatusCommand>();
        builder.AddCommand<MirrorJobsLogsCommand>();
        builder.AddCommand<MirrorJobsCancelCommand>();
        builder.AddCommand<MirrorPingCommand>();
        builder.AddCommand<MirrorAgentCommand>();
        builder.AddCommand<MirrorExecCommand>();
        builder.AddCommand<MirrorPushCommand>();
        builder.AddCommand<MirrorPullCommand>();
        builder.AddCommand<MirrorCpCommand>();
    }

    private static HttpClient CreateDefaultHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            AutomaticDecompression = System.Net.DecompressionMethods.All,
        };

        var client = new HttpClient(handler, disposeHandler: true);
        client.DefaultRequestHeaders.UserAgent.Add(
            new ProductInfoHeaderValue("DotRack.Plugin.Mirror", MirrorProtocolConstants.DefaultRelayVersion));
        return client;
    }
}

/// <summary>
/// Top-level command group for CLI mirroring (<c>dotrack mirror</c>).
/// </summary>
[Command("mirror", Description = "Mirror and execute CLI commands across NAT/firewalls via mirror-relay.")]
public sealed class MirrorRootCommand : CommandBase
{
}
