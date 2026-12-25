using System.Reflection;
using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Host;
using Dotrack.Abstractions.Plugins;
using Dotrack.Plugin.Mirror.Commands;
using Dotrack.Plugin.Mirror.Tests.TestHelpers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Dotrack.Plugin.Mirror.Tests;

public sealed class MirrorPluginRegistrationTests
{
    [Fact]
    public void MirrorPlugin_Configure_RegistersResolvableCommandGraphAndCoreContracts()
    {
        var metadata = typeof(MirrorPlugin).GetCustomAttribute<PluginMetadataAttribute>();
        Assert.NotNull(metadata);
        Assert.Equal("dotrack-plugin-mirror", metadata.Id);

        var builder = new RecordingPluginBuilder();
        var plugin = new MirrorPlugin();

        plugin.Configure(builder);

        Assert.NotEmpty(builder.RegisteredCommands);
        Assert.Equal(builder.RegisteredCommands.Count, builder.RegisteredCommands.Distinct().Count());
        Assert.Contains(typeof(MirrorRootCommand), builder.RegisteredCommands);

        // Verify key public command names and short aliases remain stable
        var rootAttr = typeof(MirrorRootCommand).GetCustomAttribute<CommandAttribute>();
        Assert.NotNull(rootAttr);
        Assert.Equal("mirror", rootAttr.Name);
        Assert.Contains("m", rootAttr.Aliases);

        var execAttr = typeof(MirrorExecCommand).GetCustomAttribute<CommandAttribute>();
        Assert.NotNull(execAttr);
        Assert.Equal("exec", execAttr.Name);
        Assert.Contains("x", execAttr.Aliases);

        // Guard against short-option conflicts on file transfer commands (-r is --relay, -R is --recursive, -z is --compress)
        var relayOpt = typeof(MirrorFileTransferCommandBase).GetProperty(nameof(MirrorFileTransferCommandBase.Relay))!.GetCustomAttribute<OptionAttribute>();
        var recursiveOpt = typeof(MirrorFileTransferCommandBase).GetProperty(nameof(MirrorFileTransferCommandBase.Recursive))!.GetCustomAttribute<OptionAttribute>();
        var compressOpt = typeof(MirrorFileTransferCommandBase).GetProperty(nameof(MirrorFileTransferCommandBase.Compress))!.GetCustomAttribute<OptionAttribute>();
        Assert.Equal("-r|--relay", relayOpt?.Template);
        Assert.Equal("-R|--recursive", recursiveOpt?.Template);
        Assert.Equal("-z|--compress", compressOpt?.Template);

        // Behavioral DI contract: every registered command must resolve cleanly from the services
        // registered during Configure(builder) without missing dependency registrations.
        using var provider = new LightweightServiceProvider(builder.Services);
        foreach (var commandType in builder.RegisteredCommands)
        {
            var instance = provider.Activate(commandType);
            Assert.IsAssignableFrom<ICommand>(instance);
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

    private sealed class LightweightServiceProvider : IServiceProvider, IDisposable
    {
        private readonly Dictionary<Type, ServiceDescriptor> _descriptors = [];
        private readonly Dictionary<Type, object> _singletons = [];
        private readonly HashSet<Type> _resolving = [];

        public LightweightServiceProvider(IServiceCollection services)
        {
            foreach (var descriptor in services)
            {
                _descriptors[descriptor.ServiceType] = descriptor;
            }
        }

        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(IServiceProvider))
            {
                return this;
            }

            if (_singletons.TryGetValue(serviceType, out var existing))
            {
                return existing;
            }

            if (!_descriptors.TryGetValue(serviceType, out var descriptor))
            {
                return null;
            }

            if (!_resolving.Add(serviceType))
            {
                throw new InvalidOperationException($"Circular service dependency detected for '{serviceType.FullName}'.");
            }

            try
            {
                var created = descriptor.ImplementationInstance
                    ?? (descriptor.ImplementationFactory is not null
                        ? descriptor.ImplementationFactory(this)
                        : Activate(descriptor.ImplementationType!));

                if (descriptor.Lifetime == ServiceLifetime.Singleton)
                {
                    _singletons[serviceType] = created;
                }

                return created;
            }
            finally
            {
                _resolving.Remove(serviceType);
            }
        }

        public object Activate(Type type)
        {
            var ctors = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance)
                .OrderByDescending(static c => c.GetParameters().Length)
                .ToArray();
            if (ctors.Length == 0)
            {
                throw new InvalidOperationException($"Type '{type.FullName}' has no public constructor.");
            }

            foreach (var ctor in ctors)
            {
                var parameters = ctor.GetParameters();
                var args = new object?[parameters.Length];
                var allResolved = true;
                for (var i = 0; i < parameters.Length; i++)
                {
                    var p = parameters[i];
                    var resolved = GetService(p.ParameterType);
                    if (resolved is not null)
                    {
                        args[i] = resolved;
                    }
                    else if (p.HasDefaultValue)
                    {
                        args[i] = p.DefaultValue;
                    }
                    else
                    {
                        allResolved = false;
                        break;
                    }
                }

                if (allResolved)
                {
                    return ctor.Invoke(args);
                }
            }

            var missing = ctors[0].GetParameters()
                .Where(p => !p.HasDefaultValue && GetService(p.ParameterType) is null)
                .Select(static p => p.ParameterType.Name);
            throw new InvalidOperationException(
                $"Failed to resolve constructor dependencies for '{type.FullName}'. Missing: {string.Join(", ", missing)}");
        }

        public void Dispose()
        {
            foreach (var instance in _singletons.Values)
            {
                if (instance is IDisposable disposable)
                {
                    disposable.Dispose();
                }
            }
        }
    }
}
