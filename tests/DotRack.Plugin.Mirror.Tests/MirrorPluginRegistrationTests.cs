using System.Reflection;
using DotRack.Abstractions.Commands;
using DotRack.Abstractions.Host;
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
using DotRack.Plugin.Mirror.Tests.TestHelpers;
using DotRack.Plugin.Mirror.Transfer;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DotRack.Plugin.Mirror.Tests;

public sealed class MirrorPluginRegistrationTests
{
    [Fact]
    public void MirrorPlugin_Configure_RegistersExpectedCommandsAndServicesWithoutBuildingProvider()
    {
        var metadata = typeof(MirrorPlugin).GetCustomAttribute<PluginMetadataAttribute>();
        Assert.NotNull(metadata);
        Assert.Equal("dotrack-mirror-plugin", metadata.Id);

        var builder = new RecordingPluginBuilder();
        var plugin = new MirrorPlugin();

        plugin.Configure(builder);

        Assert.Contains(typeof(MirrorRootCommand), builder.RegisteredCommands);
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
