using System.Text.Json;
using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Plugin.Mirror.Agent;
using Dotrack.Plugin.Mirror.Commands;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.ControlPlane;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Policy;
using Dotrack.Plugin.Mirror.Relay;
using Dotrack.Plugin.Mirror.Security;
using Dotrack.Plugin.Mirror.Service;
using Dotrack.Plugin.Mirror.Shortcuts;
using Dotrack.Plugin.Mirror.Tests.TestHelpers;
using Dotrack.Plugin.Mirror.Workspace;
using Xunit;

namespace Dotrack.Plugin.Mirror.Tests;

public sealed class MirrorWorkspaceCommandTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(),
        "dotrack-mirror-workspace-cmd-tests",
        Guid.NewGuid().ToString("N"));

    private readonly string _fakeHome;

    public MirrorWorkspaceCommandTests()
    {
        _fakeHome = Path.Combine(_tempRoot, "home");
        Directory.CreateDirectory(_fakeHome);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            try
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    [Fact]
    public async Task MirrorUpCommand_BackgroundUsesDefaultWorkspace_ForwardsWorkspaceOnly_AndDoesNotPersistDefault()
    {
        var platform = new FakePlatformProvider(ServicePlatformKind.Linux, _fakeHome, Path.Combine(_tempRoot, "xdg"));
        var resolver = new MirrorWorkspaceResolver(platform);
        var defaultWs = resolver.GetDefaultWorkspacePath();
        var runtimeStore = new AgentRuntimeStateStore(isPidAlive: static pid => pid == 8888);
        var controlStore = new AgentControlCommandStore();
        var trustStore = new TrustedDeviceStore();
        var joinCodeStore = new JoinCodeStore();
        var identityStore = new DeviceIdentityStore();
        var profileStore = new MirrorProfileSettingsStore();
        var controlPlane = new AgentControlPlane(runtimeStore, controlStore, trustStore, joinCodeStore);

        var ctx = new FakeCommandContext(OutputFormat.Json, tempRoot: Path.Combine(_tempRoot, "host")) { ActiveProfile = "ws-bg" };
        var runner = new FakeServiceProcessRunner((file, args) =>
        {
            if (file == "systemctl" && args.Contains("enable"))
            {
                runtimeStore.Write(ctx.Paths.DataDirectory, new AgentRuntimeState
                {
                    Pid = 8888,
                    InstanceNonce = "11223344556677889900aabbccddeeff",
                    HostingMode = ControlPlaneSchema.HostingModeService,
                    AgentId = "ws-agent",
                    RelayUrl = "https://relay.example.com",
                    WorkDir = defaultWs,
                    State = "connected",
                    Generation = 1,
                    StartedAt = DateTimeOffset.UtcNow.ToString("O"),
                    UpdatedAt = DateTimeOffset.UtcNow.ToString("O"),
                });
            }

            return new ServiceProcessResult(0, string.Empty, string.Empty);
        });

        var serviceManager = new AgentServiceManager(runner, platform, controlPlane);
        var agentRunner = new MirrorAgentRunner(
            new FakeWebSocketConnector((_, _) => throw new InvalidOperationException("Must not run foreground.")),
            trustStore: trustStore,
            joinCodeStore: joinCodeStore,
            runtimeStateStore: runtimeStore,
            controlCommandStore: controlStore);

        using var httpClient = new HttpClient();
        var cmd = new MirrorUpCommand(
            new RelayHttpClient(httpClient),
            identityStore,
            profileStore,
            agentRunner,
            new ToolCapabilityProber(),
            controlPlane,
            runtimeStore,
            serviceManager,
            joinCodeStore,
            resolver)
        {
            Relay = "https://relay.example.com",
            AgentId = "ws-agent",
            Background = true,
            WorkspaceOnly = true,
            SkipProbe = true,
            AllowCleartextFallback = true,
        };

        Assert.Equal(ExitCodes.Success, await cmd.ExecuteAsync(ctx));
        Assert.True(Directory.Exists(defaultWs));

        // Default workspace must NOT be persisted into profile.json, while explicit --workspace-only IS persisted.
        var savedProfile = profileStore.Load(ctx.Paths.DataDirectory, "ws-bg");
        Assert.Null(savedProfile.WorkDir);
        Assert.True(savedProfile.RestrictToWorkspace);

        var spec = serviceManager.ResolveSpec(ctx.Paths.DataDirectory, "ws-bg");
        var unitText = File.ReadAllText(spec.DefinitionPath);
        var systemdEscapedWs = defaultWs.Replace("\\", "\\\\", StringComparison.Ordinal);
        Assert.Contains($"\"--workdir\" \"{systemdEscapedWs}\"", unitText, StringComparison.Ordinal);
        Assert.Contains("\"--workspace-only\"", unitText, StringComparison.Ordinal);

        using var doc = JsonDocument.Parse(ctx.OutputWriter.StdoutText);
        Assert.Equal(defaultWs, doc.RootElement.GetProperty("workDir").GetString());
        Assert.True(doc.RootElement.GetProperty("restrictToWorkspace").GetBoolean());

        // Reuse path reports workDir + restrictToWorkspace
        var reuseCtx = new FakeCommandContext(OutputFormat.Json, secretStore: ctx.SecretStore, tempRoot: Path.Combine(_tempRoot, "host"))
        {
            ActiveProfile = "ws-bg",
        };
        Assert.Equal(ExitCodes.Success, await cmd.ExecuteAsync(reuseCtx));
        using var reuseDoc = JsonDocument.Parse(reuseCtx.OutputWriter.StdoutText);
        Assert.True(reuseDoc.RootElement.GetProperty("alreadyRunning").GetBoolean());
        Assert.Equal(defaultWs, reuseDoc.RootElement.GetProperty("workDir").GetString());
        Assert.True(reuseDoc.RootElement.GetProperty("restrictToWorkspace").GetBoolean());
    }

    [Fact]
    public async Task MirrorUpCommand_BackgroundRejectsSandboxConflictBeforeProfileOrServiceMutation()
    {
        var platform = new FakePlatformProvider(ServicePlatformKind.Linux, _fakeHome, Path.Combine(_tempRoot, "xdg-conflict"));
        var resolver = new MirrorWorkspaceResolver(platform);
        var outsideDir = Path.Combine(_tempRoot, "outside");
        Directory.CreateDirectory(outsideDir);

        var runtimeStore = new AgentRuntimeStateStore(isPidAlive: static _ => false);
        var controlPlane = new AgentControlPlane(runtimeStore, new AgentControlCommandStore(), new TrustedDeviceStore(), new JoinCodeStore());
        var serviceCalls = 0;
        var serviceManager = new AgentServiceManager(
            new FakeServiceProcessRunner((_, _) =>
            {
                serviceCalls++;
                return new ServiceProcessResult(0, string.Empty, string.Empty);
            }),
            platform,
            controlPlane);
        var profileStore = new MirrorProfileSettingsStore();
        var ctx = new FakeCommandContext(OutputFormat.Json, tempRoot: Path.Combine(_tempRoot, "host-conflict")) { ActiveProfile = "conflict" };

        using var httpClient = new HttpClient();
        var cmd = new MirrorUpCommand(
            new RelayHttpClient(httpClient),
            new DeviceIdentityStore(),
            profileStore,
            new MirrorAgentRunner(new FakeWebSocketConnector((_, _) => throw new InvalidOperationException())),
            new ToolCapabilityProber(),
            controlPlane,
            runtimeStore,
            serviceManager,
            new JoinCodeStore(),
            resolver)
        {
            Relay = "https://relay.example.com",
            AgentId = "conflict-node",
            Background = true,
            WorkspaceOnly = true,
            AllowCwds = [outsideDir],
            SkipProbe = true,
            AllowCleartextFallback = true,
        };

        await Assert.ThrowsAsync<CommandUsageException>(() => cmd.ExecuteAsync(ctx));
        Assert.Equal(0, serviceCalls);
        Assert.False(File.Exists(MirrorProfileSettingsStore.GetProfileFilePath(ctx.Paths.DataDirectory, "conflict")));
    }

    [Fact]
    public async Task MirrorUpCommand_RespectsEnvWorkDir_AndEmitsOverlapWarningToStderr()
    {
        var platform = new FakePlatformProvider(ServicePlatformKind.Linux, _fakeHome, Path.Combine(_tempRoot, "xdg-env"));
        var resolver = new MirrorWorkspaceResolver(platform);
        var hostRoot = Path.Combine(_tempRoot, "host-env");
        var envProvider = new FakeEnvironmentVariableProvider(new Dictionary<string, string?>
        {
            [MirrorSettings.GetEnvironmentVariableName(MirrorConfigurationKeys.WorkDir)] = Path.Combine(hostRoot, "data"),
        });
        var ctx = new FakeCommandContext(OutputFormat.Json, tempRoot: hostRoot, envProvider: envProvider) { ActiveProfile = "env-prof" };
        Directory.CreateDirectory(ctx.Paths.DataDirectory);

        var runtimeStore = new AgentRuntimeStateStore(isPidAlive: static pid => pid == 9001);
        var controlPlane = new AgentControlPlane(runtimeStore, new AgentControlCommandStore(), new TrustedDeviceStore(), new JoinCodeStore());
        var serviceManager = new AgentServiceManager(
            new FakeServiceProcessRunner((file, args) =>
            {
                if (file == "systemctl" && args.Contains("enable"))
                {
                    runtimeStore.Write(ctx.Paths.DataDirectory, new AgentRuntimeState
                    {
                        Pid = 9001,
                        InstanceNonce = "aabbccddeeff00112233445566778899",
                        HostingMode = ControlPlaneSchema.HostingModeService,
                        AgentId = "env-agent",
                        RelayUrl = "https://relay.example.com",
                        WorkDir = ctx.Paths.DataDirectory,
                        State = "connected",
                        Generation = 1,
                        StartedAt = DateTimeOffset.UtcNow.ToString("O"),
                        UpdatedAt = DateTimeOffset.UtcNow.ToString("O"),
                    });
                }

                return new ServiceProcessResult(0, string.Empty, string.Empty);
            }),
            platform,
            controlPlane);

        using var httpClient = new HttpClient();
        var cmd = new MirrorUpCommand(
            new RelayHttpClient(httpClient),
            new DeviceIdentityStore(),
            new MirrorProfileSettingsStore(),
            new MirrorAgentRunner(new FakeWebSocketConnector((_, _) => throw new InvalidOperationException())),
            new ToolCapabilityProber(),
            controlPlane,
            runtimeStore,
            serviceManager,
            new JoinCodeStore(),
            resolver)
        {
            Relay = "https://relay.example.com",
            AgentId = "env-agent",
            Background = true,
            SkipProbe = true,
            AllowCleartextFallback = true,
        };

        Assert.Equal(ExitCodes.Success, await cmd.ExecuteAsync(ctx));
        Assert.Contains("[mirror:workspace_overlap]", ctx.OutputWriter.StderrText, StringComparison.Ordinal);

        // stdout must remain clean, parseable single JSON.
        using var doc = JsonDocument.Parse(ctx.OutputWriter.StdoutText);
        Assert.Equal(Path.GetFullPath(ctx.Paths.DataDirectory), doc.RootElement.GetProperty("workDir").GetString());
    }

    [Fact]
    public async Task MirrorServiceInstallCommand_EmbedsDefaultWorkspaceAndWorkspaceOnlyFlag()
    {
        var platform = new FakePlatformProvider(ServicePlatformKind.MacOS, _fakeHome, null);
        var resolver = new MirrorWorkspaceResolver(platform);
        var defaultWs = resolver.GetDefaultWorkspacePath();
        var runtimeStore = new AgentRuntimeStateStore(isPidAlive: static _ => false);
        var controlPlane = new AgentControlPlane(runtimeStore, new AgentControlCommandStore(), new TrustedDeviceStore(), new JoinCodeStore());
        var manager = new AgentServiceManager(
            new FakeServiceProcessRunner((_, _) => new ServiceProcessResult(0, string.Empty, string.Empty)),
            platform,
            controlPlane);
        var profileStore = new MirrorProfileSettingsStore();
        var ctx = new FakeCommandContext(OutputFormat.Json, tempRoot: Path.Combine(_tempRoot, "svc-host")) { ActiveProfile = "mac-ws" };

        var installCmd = new MirrorServiceInstallCommand(manager, profileStore, resolver)
        {
            Relay = "https://relay.example.com",
            AgentId = "mac-node",
            WorkspaceOnly = true,
            NoStart = true,
        };

        Assert.Equal(ExitCodes.Success, await installCmd.ExecuteAsync(ctx));
        Assert.True(Directory.Exists(defaultWs));
        var spec = manager.ResolveSpec(ctx.Paths.DataDirectory, "mac-ws");
        var plist = File.ReadAllText(spec.DefinitionPath);
        Assert.Contains("<string>--workdir</string>", plist, StringComparison.Ordinal);
        Assert.Contains($"<string>{defaultWs}</string>", plist, StringComparison.Ordinal);
        Assert.Contains("<string>--workspace-only</string>", plist, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MirrorStatusCommand_ReportsConfiguredAndActiveRuntimeWorkspace()
    {
        var platform = new FakePlatformProvider(ServicePlatformKind.Linux, _fakeHome, null);
        var resolver = new MirrorWorkspaceResolver(platform);
        var defaultWs = resolver.GetDefaultWorkspacePath();
        var runtimeWs = Path.Combine(_tempRoot, "runtime-ws");
        Directory.CreateDirectory(runtimeWs);

        var runtimeStore = new AgentRuntimeStateStore(isPidAlive: static pid => pid == 7777);
        var controlPlane = new AgentControlPlane(runtimeStore, new AgentControlCommandStore(), new TrustedDeviceStore(), new JoinCodeStore());
        var clientControlPlane = new ClientControlPlane(new TrustedDeviceStore(), new MirrorProfileSettingsStore(), new MirrorPingService(new FakeWebSocketConnector((_, _) => throw new InvalidOperationException())));
        var profileStore = new MirrorProfileSettingsStore();
        var identityStore = new DeviceIdentityStore();

        var ctx = new FakeCommandContext(OutputFormat.Json, tempRoot: Path.Combine(_tempRoot, "status-host"));
        var statusCmd = new MirrorStatusCommand(controlPlane, clientControlPlane, identityStore, profileStore, resolver);

        // 1. Stopped -> reports default workspace with exists=false
        Assert.Equal(ExitCodes.Success, await statusCmd.ExecuteAsync(ctx));
        using (var doc = JsonDocument.Parse(ctx.OutputWriter.StdoutText))
        {
            var ws = doc.RootElement.GetProperty("workspace");
            Assert.Equal(defaultWs, ws.GetProperty("path").GetString());
            Assert.Equal(MirrorWorkspaceResolver.SourceDefault, ws.GetProperty("source").GetString());
            Assert.False(ws.GetProperty("exists").GetBoolean());
            Assert.True(ws.GetProperty("isDefault").GetBoolean());
            Assert.False(ws.GetProperty("restrictToWorkspace").GetBoolean());
        }

        // 2. Alive with different RuntimeState.WorkDir -> prefers active runtime workspace
        runtimeStore.Write(ctx.Paths.DataDirectory, new AgentRuntimeState
        {
            Pid = 7777,
            AgentId = "live-node",
            RelayUrl = "https://relay.example.com",
            WorkDir = runtimeWs,
            State = "connected",
            Generation = 2,
            StartedAt = DateTimeOffset.UtcNow.ToString("O"),
            UpdatedAt = DateTimeOffset.UtcNow.ToString("O"),
        });

        var liveTextCtx = new FakeCommandContext(OutputFormat.Text, tempRoot: Path.Combine(_tempRoot, "status-host"));
        Assert.Equal(ExitCodes.Success, await statusCmd.ExecuteAsync(liveTextCtx));
        Assert.Contains($"Workspace    : {Path.GetFullPath(runtimeWs)}", liveTextCtx.OutputWriter.StdoutText, StringComparison.Ordinal);
        Assert.Contains("source=runtime", liveTextCtx.OutputWriter.StdoutText, StringComparison.Ordinal);

        var liveJsonCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: Path.Combine(_tempRoot, "status-host"));
        Assert.Equal(ExitCodes.Success, await statusCmd.ExecuteAsync(liveJsonCtx));
        using (var liveDoc = JsonDocument.Parse(liveJsonCtx.OutputWriter.StdoutText))
        {
            var ws = liveDoc.RootElement.GetProperty("workspace");
            Assert.Equal(Path.GetFullPath(runtimeWs), ws.GetProperty("path").GetString());
            Assert.Equal("runtime", ws.GetProperty("source").GetString());
            Assert.True(ws.GetProperty("exists").GetBoolean());
            Assert.False(ws.GetProperty("isDefault").GetBoolean());
        }
    }

    [Fact]
    public async Task MirrorWorkspaceCommands_AreReadOnlyOnShow_CleanSafely_AndEmitOverlapWarningsToStderr()
    {
        var platform = new FakePlatformProvider(ServicePlatformKind.Linux, _fakeHome, null);
        var resolver = new MirrorWorkspaceResolver(platform);
        var defaultWs = resolver.GetDefaultWorkspacePath();
        var profileStore = new MirrorProfileSettingsStore();

        // 1. Root 'mirror workspace' is read-only and does NOT create missing ~/.dotrack/workspace
        var rootCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: Path.Combine(_tempRoot, "ws-cmd-host"));
        var rootCmd = new MirrorWorkspaceCommand(resolver, profileStore);
        Assert.Equal(ExitCodes.Success, await rootCmd.ExecuteAsync(rootCtx));
        Assert.False(Directory.Exists(defaultWs));
        using (var doc = JsonDocument.Parse(rootCtx.OutputWriter.StdoutText))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("show", doc.RootElement.GetProperty("action").GetString());
            Assert.Equal(defaultWs, doc.RootElement.GetProperty("path").GetString());
            Assert.Equal(MirrorWorkspaceResolver.SourceDefault, doc.RootElement.GetProperty("source").GetString());
            Assert.False(doc.RootElement.GetProperty("exists").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("isDefault").GetBoolean());
            Assert.Equal(0, doc.RootElement.GetProperty("cleanupCandidateCount").GetInt32());
        }

        // 2. Show with overlap + stale update dir
        Directory.CreateDirectory(defaultWs);
        var staleDir = Path.Combine(defaultWs, ".dotrack-mirror-update-abc123");
        var keepDir = Path.Combine(defaultWs, "user-app");
        Directory.CreateDirectory(staleDir);
        Directory.CreateDirectory(keepDir);
        File.WriteAllBytes(Path.Combine(staleDir, "pkg.tar"), new byte[64]);
        File.WriteAllText(Path.Combine(keepDir, "readme.txt"), "keep");

        var overlapHostRoot = Path.Combine(_tempRoot, "overlap-host");
        Directory.CreateDirectory(Path.Combine(overlapHostRoot, "data"));
        var overlapCtx = new FakeCommandContext(
            OutputFormat.Json,
            configValues: new Dictionary<string, string?>
            {
                [MirrorConfigurationKeys.WorkDir] = Path.Combine(overlapHostRoot, "data"),
            },
            tempRoot: overlapHostRoot);
        var showCmd = new MirrorWorkspaceShowCommand(resolver, profileStore);
        Assert.Equal(ExitCodes.Success, await showCmd.ExecuteAsync(overlapCtx));
        Assert.Contains("[mirror:workspace_overlap]", overlapCtx.OutputWriter.StderrText, StringComparison.Ordinal);
        using (var overlapDoc = JsonDocument.Parse(overlapCtx.OutputWriter.StdoutText))
        {
            Assert.True(overlapDoc.RootElement.GetProperty("overlapWarnings").GetArrayLength() >= 1);
        }

        // 3. Clean --dry-run preserves stale dir
        var dryCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: Path.Combine(_tempRoot, "ws-cmd-host"));
        var dryCmd = new MirrorWorkspaceCleanCommand(resolver, profileStore) { DryRun = true };
        Assert.Equal(ExitCodes.Success, await dryCmd.ExecuteAsync(dryCtx));
        Assert.True(Directory.Exists(staleDir));
        using (var dryDoc = JsonDocument.Parse(dryCtx.OutputWriter.StdoutText))
        {
            Assert.True(dryDoc.RootElement.GetProperty("dryRun").GetBoolean());
            Assert.Equal(0, dryDoc.RootElement.GetProperty("deletedCount").GetInt32());
            Assert.Equal(1, dryDoc.RootElement.GetProperty("candidates").GetArrayLength());
        }

        // 4. Clean removes stale dir and preserves user files
        var cleanCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: Path.Combine(_tempRoot, "ws-cmd-host"));
        var cleanCmd = new MirrorWorkspaceCleanCommand(resolver, profileStore) { DryRun = false };
        Assert.Equal(ExitCodes.Success, await cleanCmd.ExecuteAsync(cleanCtx));
        Assert.False(Directory.Exists(staleDir));
        Assert.True(Directory.Exists(keepDir));
        using (var cleanDoc = JsonDocument.Parse(cleanCtx.OutputWriter.StdoutText))
        {
            Assert.True(cleanDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.False(cleanDoc.RootElement.GetProperty("dryRun").GetBoolean());
            Assert.Equal(1, cleanDoc.RootElement.GetProperty("deletedCount").GetInt32());
            Assert.Equal(64, cleanDoc.RootElement.GetProperty("reclaimedBytes").GetInt64());
        }
    }

    [Fact]
    public void MirrorShortcutManager_IncludesWorkspaceSubcommand()
    {
        Assert.Contains("workspace", MirrorShortcutManager.KnownSubcommands);
        Assert.Contains("workspace", MirrorShortcutManager.RenderPosixShShim("/opt/dotrack/dotrack"), StringComparison.Ordinal);
        Assert.Contains("workspace", MirrorShortcutManager.RenderWindowsCmdShim(@"C:\dotrack\dotrack.exe"), StringComparison.Ordinal);
    }

    private sealed class FakeServiceProcessRunner(Func<string, IReadOnlyList<string>, ServiceProcessResult> handler)
        : IServiceProcessRunner
    {
        public Task<ServiceProcessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(handler(fileName, arguments));
    }

    private sealed class FakePlatformProvider(ServicePlatformKind platform, string userHomeDirectory, string? xdgConfigHome)
        : IServicePlatformProvider
    {
        public ServicePlatformKind Platform => platform;

        public string UserHomeDirectory => userHomeDirectory;

        public string? XdgConfigHome => xdgConfigHome;

        public string? LocalAppDataDirectory => null;

        public string? CurrentProcessPath => platform == ServicePlatformKind.Windows ? @"C:\dotrack\dotrack.exe" : "/opt/dotrack/dotrack";

        public string? DotrackHomeOverride => null;
    }
}
