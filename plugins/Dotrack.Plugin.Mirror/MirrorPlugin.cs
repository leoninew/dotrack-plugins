using System.Net.Http.Headers;
using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Plugins;
using Dotrack.Plugin.Mirror.Agent;
using Dotrack.Plugin.Mirror.Aliases;
using Dotrack.Plugin.Mirror.Commands;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.ControlPlane;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Exec;
using Dotrack.Plugin.Mirror.Policy;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Relay;
using Dotrack.Plugin.Mirror.Security;
using Dotrack.Plugin.Mirror.Service;
using Dotrack.Plugin.Mirror.Shortcuts;
using Dotrack.Plugin.Mirror.Transfer;
using Dotrack.Plugin.Mirror.Update;
using Dotrack.Plugin.Mirror.Workspace;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Dotrack.Plugin.Mirror;

/// <summary>
/// Entry point for the Dotrack Mirror plugin.
/// </summary>
[PluginMetadata(
    "dotrack-plugin-mirror",
    DisplayName = "Dotrack Mirror",
    Description = "Cross-network CLI command mirroring plugin for Dotrack.",
    HostApiVersion = "0.2",
    MinHostVersion = "0.0.2")]
public sealed class MirrorPlugin : IDotrackPlugin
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
        builder.Services.TryAddSingleton<AgentRuntimeStateStore>(static _ => new AgentRuntimeStateStore());
        builder.Services.TryAddSingleton<AgentControlCommandStore>();
        builder.Services.TryAddSingleton<IAgentControlPlane, AgentControlPlane>();
        builder.Services.TryAddSingleton<IClientControlPlane, ClientControlPlane>();
        builder.Services.TryAddSingleton<IServiceProcessRunner, SystemServiceProcessRunner>();
        builder.Services.TryAddSingleton<IServicePlatformProvider>(static sp =>
            new SystemServicePlatformProvider(sp.GetRequiredService<IEnvironmentVariableProvider>()));
        builder.Services.TryAddSingleton<MirrorWorkspaceResolver>(static sp =>
            new MirrorWorkspaceResolver(sp.GetRequiredService<IServicePlatformProvider>()));
        builder.Services.TryAddSingleton<AgentServiceManager>();
        builder.Services.TryAddSingleton<MirrorShortcutManager>();
        builder.Services.TryAddSingleton<IUpdatePrecheckProcessRunner, SystemUpdatePrecheckProcessRunner>();
        builder.Services.TryAddSingleton<IMirrorBundleUpdateManager>(static sp =>
            new MirrorBundleUpdateManager(
                sp.GetRequiredService<HttpClient>(),
                sp.GetRequiredService<IUpdatePrecheckProcessRunner>()));
        builder.Services.TryAddSingleton<MirrorInstallInspector>(static sp =>
            new MirrorInstallInspector(sp.GetRequiredService<IServicePlatformProvider>()));
        builder.Services.TryAddSingleton<UpdateStateStore>();
        builder.Services.TryAddSingleton<IMirrorSelfUpdater>(static sp =>
            new MirrorSelfUpdater(
                sp.GetRequiredService<IMirrorBundleUpdateManager>(),
                sp.GetRequiredService<MirrorInstallInspector>(),
                sp.GetRequiredService<UpdateStateStore>(),
                sp.GetRequiredService<IServiceProcessRunner>(),
                sp.GetRequiredService<IServicePlatformProvider>(),
                sp.GetRequiredService<IAgentControlPlane>(),
                sp.GetRequiredService<MirrorShortcutManager>()));
        builder.Services.TryAddSingleton<MirrorAgentRunner>(static sp =>
            new MirrorAgentRunner(
                sp.GetRequiredService<IMirrorWebSocketConnector>(),
                trustStore: sp.GetRequiredService<TrustedDeviceStore>(),
                capabilityProber: sp.GetRequiredService<ToolCapabilityProber>(),
                joinCodeStore: sp.GetRequiredService<JoinCodeStore>(),
                runtimeStateStore: sp.GetRequiredService<AgentRuntimeStateStore>(),
                controlCommandStore: sp.GetRequiredService<AgentControlCommandStore>()));
        builder.Services.TryAddSingleton<MirrorExecRunner>(static sp =>
            new MirrorExecRunner(
                sp.GetRequiredService<IMirrorWebSocketConnector>(),
                sp.GetRequiredService<IRelayHttpClient>()));
        builder.Services.TryAddSingleton<MirrorFileTransferRunner>(static sp =>
            new MirrorFileTransferRunner(
                sp.GetRequiredService<IMirrorWebSocketConnector>(),
                sp.GetRequiredService<IRelayHttpClient>()));
        builder.Services.TryAddSingleton<IRemoteUpdateTransport>(static sp =>
            new MirrorRemoteUpdateTransport(
                sp.GetRequiredService<MirrorPingService>(),
                sp.GetRequiredService<MirrorExecRunner>(),
                sp.GetRequiredService<MirrorFileTransferRunner>(),
                sp.GetRequiredService<DeviceIdentityStore>(),
                sp.GetRequiredService<TrustedDeviceStore>()));
        builder.Services.TryAddSingleton<IRemoteUpdateOrchestrator>(static sp =>
            new RemoteUpdateOrchestrator(
                sp.GetRequiredService<IRemoteUpdateTransport>(),
                sp.GetRequiredService<IMirrorBundleUpdateManager>(),
                sp.GetRequiredService<IClientControlPlane>(),
                sp.GetRequiredService<TrustedDeviceStore>()));

        builder.AddCommand<MirrorRootCommand>();

        builder.AddCommand<MirrorUpCommand>();
        builder.AddCommand<MirrorJoinCommand>();
        builder.AddCommand<MirrorHostsCommand>();
        builder.AddCommand<MirrorHostsRenameCommand>();
        builder.AddCommand<MirrorHostsRemoveCommand>();
        builder.AddCommand<MirrorUseCommand>();
        builder.AddCommand<MirrorStatusCommand>();
        builder.AddCommand<MirrorDisconnectCommand>();

        builder.AddCommand<MirrorWorkspaceCommand>();
        builder.AddCommand<MirrorWorkspaceShowCommand>();
        builder.AddCommand<MirrorWorkspaceCleanCommand>();

        builder.AddCommand<MirrorServiceCommand>();
        builder.AddCommand<MirrorServiceInstallCommand>();
        builder.AddCommand<MirrorServiceUninstallCommand>();
        builder.AddCommand<MirrorServiceStartCommand>();
        builder.AddCommand<MirrorServiceStopCommand>();
        builder.AddCommand<MirrorServiceStatusCommand>();
        builder.AddCommand<MirrorServiceLogsCommand>();

        builder.AddCommand<MirrorShortcutCommand>();
        builder.AddCommand<MirrorShortcutInstallCommand>();
        builder.AddCommand<MirrorShortcutUninstallCommand>();
        builder.AddCommand<MirrorShortcutStatusCommand>();

        builder.AddCommand<MirrorUpdateCommand>();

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

        builder.AddCommand<MirrorTrustCommand>();
        builder.AddCommand<MirrorTrustListCommand>();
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
            new ProductInfoHeaderValue("Dotrack.Plugin.Mirror", MirrorProtocolConstants.DefaultRelayVersion));
        return client;
    }
}

/// <summary>
/// Top-level command group for CLI mirroring (<c>dotrack mirror</c> / <c>dotrack m</c>).
/// </summary>
[Command("mirror", Aliases = ["m"], Description = "Mirror and execute CLI commands across NAT/firewalls via mirror-relay.")]
public sealed class MirrorRootCommand : CommandBase
{
}
