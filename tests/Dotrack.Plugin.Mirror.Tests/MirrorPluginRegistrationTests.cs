using System.Reflection;
using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Host;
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
using Dotrack.Plugin.Mirror.Tests.TestHelpers;
using Dotrack.Plugin.Mirror.Transfer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Dotrack.Plugin.Mirror.Tests;

public sealed class MirrorPluginRegistrationTests
{
    [Fact]
    public void MirrorPlugin_Configure_RegistersExpectedCommandsAndServicesWithoutBuildingProvider()
    {
        var metadata = typeof(MirrorPlugin).GetCustomAttribute<PluginMetadataAttribute>();
        Assert.NotNull(metadata);
        Assert.Equal("dotrack-plugin-mirror", metadata.Id);

        var builder = new RecordingPluginBuilder();
        var plugin = new MirrorPlugin();

        plugin.Configure(builder);

        Assert.Contains(typeof(MirrorRootCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorUpCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorJoinCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorHostsCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorHostsRenameCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorHostsRemoveCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorUseCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorStatusCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorDisconnectCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorServiceCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorServiceInstallCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorServiceUninstallCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorServiceStartCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorServiceStopCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorServiceStatusCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorServiceLogsCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorShortcutCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorShortcutInstallCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorShortcutUninstallCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorShortcutStatusCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorSetupCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorSetupAgentCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorSetupClientCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorRelayCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorRelayDownloadCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorRelayPathCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorRelayStartCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorRelayStatusCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorAuthCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorAuthSetCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorAuthShowCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorAuthClearCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorDeviceCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorDeviceInitCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorDeviceShowCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorDeviceRotateCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorPairCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorInviteCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorTrustCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorTrustListCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorTrustPendingCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorTrustApproveCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorTrustRejectCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorTrustRevokeCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorTargetsCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorCapabilitiesCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorJobsCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorJobsListCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorJobsStatusCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorJobsLogsCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorJobsCancelCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorPingCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorAgentCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorExecCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorPushCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorPullCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorCpCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorAliasCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorAliasSetCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorAliasListCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorAliasShowCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorAliasRemoveCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorAliasExportShimsCommand), builder.RegisteredCommands);
        Assert.Contains(typeof(MirrorRunCommand), builder.RegisteredCommands);

        Assert.Contains(builder.Services, static s => s.ServiceType == typeof(IEnvironmentVariableProvider));
        Assert.Contains(builder.Services, static s => s.ServiceType == typeof(MirrorCredentialResolver));
        Assert.Contains(builder.Services, static s => s.ServiceType == typeof(HttpClient));
        Assert.Contains(builder.Services, static s => s.ServiceType == typeof(IRelayBinaryManager));
        Assert.Contains(builder.Services, static s => s.ServiceType == typeof(IRelayProcessRunner));
        Assert.Contains(builder.Services, static s => s.ServiceType == typeof(IRelayHttpClient));
        Assert.Contains(builder.Services, static s => s.ServiceType == typeof(IMirrorWebSocketConnector));
        Assert.Contains(builder.Services, static s => s.ServiceType == typeof(MirrorAgentRunner));
        Assert.Contains(builder.Services, static s => s.ServiceType == typeof(MirrorExecRunner));
        Assert.Contains(builder.Services, static s => s.ServiceType == typeof(MirrorFileTransferRunner));
        Assert.Contains(builder.Services, static s => s.ServiceType == typeof(DeviceIdentityStore));
        Assert.Contains(builder.Services, static s => s.ServiceType == typeof(TrustedDeviceStore));
        Assert.Contains(builder.Services, static s => s.ServiceType == typeof(JoinCodeStore));
        Assert.Contains(builder.Services, static s => s.ServiceType == typeof(MirrorProfileSettingsStore));
        Assert.Contains(builder.Services, static s => s.ServiceType == typeof(MirrorPairingService));
        Assert.Contains(builder.Services, static s => s.ServiceType == typeof(MirrorPingService));
        Assert.Contains(builder.Services, static s => s.ServiceType == typeof(AliasStore));
        Assert.Contains(builder.Services, static s => s.ServiceType == typeof(AgentRuntimeStateStore));
        Assert.Contains(builder.Services, static s => s.ServiceType == typeof(AgentControlCommandStore));
        Assert.Contains(builder.Services, static s => s.ServiceType == typeof(IAgentControlPlane));
        Assert.Contains(builder.Services, static s => s.ServiceType == typeof(IClientControlPlane));
        Assert.Contains(builder.Services, static s => s.ServiceType == typeof(IServiceProcessRunner));
        Assert.Contains(builder.Services, static s => s.ServiceType == typeof(IServicePlatformProvider));
        Assert.Contains(builder.Services, static s => s.ServiceType == typeof(AgentServiceManager));
        Assert.Contains(builder.Services, static s => s.ServiceType == typeof(MirrorShortcutManager));

        var rootAttr = typeof(MirrorRootCommand).GetCustomAttribute<CommandAttribute>();
        Assert.NotNull(rootAttr);
        Assert.Equal("mirror", rootAttr.Name);
        Assert.Contains("m", rootAttr.Aliases);

        var execAttr = typeof(MirrorExecCommand).GetCustomAttribute<CommandAttribute>();
        Assert.NotNull(execAttr);
        Assert.Equal("exec", execAttr.Name);
        Assert.Contains("x", execAttr.Aliases);

        var setupAttr = typeof(MirrorSetupCommand).GetCustomAttribute<CommandAttribute>();
        Assert.NotNull(setupAttr);
        Assert.Equal("setup", setupAttr.Name);
        Assert.Contains("init", setupAttr.Aliases);
        Assert.Contains(builder.Services, static s => s.ServiceType == typeof(ToolCapabilityProber));

        // Guard against short-option conflicts on file transfer commands (-r is --relay, -R is --recursive, -z is --compress)
        var relayOpt = typeof(MirrorFileTransferCommandBase).GetProperty(nameof(MirrorFileTransferCommandBase.Relay))!.GetCustomAttribute<OptionAttribute>();
        var recursiveOpt = typeof(MirrorFileTransferCommandBase).GetProperty(nameof(MirrorFileTransferCommandBase.Recursive))!.GetCustomAttribute<OptionAttribute>();
        var compressOpt = typeof(MirrorFileTransferCommandBase).GetProperty(nameof(MirrorFileTransferCommandBase.Compress))!.GetCustomAttribute<OptionAttribute>();
        Assert.Equal("-r|--relay", relayOpt?.Template);
        Assert.Equal("-R|--recursive", recursiveOpt?.Template);
        Assert.Equal("-z|--compress", compressOpt?.Template);

        // Guard against Microsoft.Extensions.DependencyInjection constructor ambiguity (multiple public constructors of equal max arity).
        foreach (var cmdType in builder.RegisteredCommands)
        {
            var publicCtors = cmdType.GetConstructors(BindingFlags.Public | BindingFlags.Instance);
            Assert.NotEmpty(publicCtors);
            var maxArity = publicCtors.Max(static c => c.GetParameters().Length);
            var maxCtors = publicCtors.Where(c => c.GetParameters().Length == maxArity).ToArray();
            Assert.True(
                maxCtors.Length == 1,
                $"Command '{cmdType.FullName}' has {maxCtors.Length} public constructors with max parameter count {maxArity}, which causes ServiceProvider ambiguity.");
        }
    }

    private sealed class RecordingPluginBuilder : IPluginBuilder
    {
        public List<Type> RegisteredCommands { get; } = [];

        public IConfiguration Configuration { get; } = new InMemoryConfiguration();

        public IServiceCollection Services { get; } = new FakeServiceCollection();

        public IHostMetadata Host { get; } = new FakeHostMetadata();

        public IHostPaths Paths { get; } = new FakeHostPaths(Path.GetTempPath());

        public IPluginBuilder AddCommand<TCommand>()
            where TCommand : class, ICommand
        {
            RegisteredCommands.Add(typeof(TCommand));
            return this;
        }

        public IPluginBuilder AddCommand(Type commandType)
        {
            RegisteredCommands.Add(commandType);
            return this;
        }

        public IPluginBuilder AddCommandsFromAssembly(Assembly assembly) => this;

        public IPluginBuilder AddCommand(string name, Action<ICommandBuilder> configure) => this;
    }
}
