using System.Text.Json;
using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Plugin.Mirror.Commands;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Security;
using Dotrack.Plugin.Mirror.Service;
using Dotrack.Plugin.Mirror.Shortcuts;
using Dotrack.Plugin.Mirror.Tests.TestHelpers;
using Dotrack.Plugin.Mirror.Update;
using Xunit;

namespace Dotrack.Plugin.Mirror.Tests;

public sealed class MirrorUpdateCommandTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(),
        "dotrack-mirror-update-cmd-tests",
        Guid.NewGuid().ToString("N"));

    public MirrorUpdateCommandTests()
    {
        Directory.CreateDirectory(_tempRoot);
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
    public async Task ExecuteAsync_MutuallyExclusiveOptions_ThrowCommandUsageException()
    {
        var cmdCases = new MirrorUpdateCommand[]
        {
            CreateCommand(out _, out _).With(c => { c.Sha256 = "abc"; }),
            CreateCommand(out _, out _).With(c => { c.Archive = "a.zip"; c.Source = "https://updates.example.invalid"; }),
            CreateCommand(out _, out _).With(c => { c.Check = true; c.Archive = "a.zip"; }),
            CreateCommand(out _, out _).With(c => { c.Check = true; c.Sha256 = "abc"; }),
            CreateCommand(out _, out _).With(c => { c.Check = true; c.NoRestart = true; }),
            CreateCommand(out _, out _).With(c => { c.Check = true; c.AllowForegroundStop = true; }),
            CreateCommand(out _, out _).With(c => { c.Check = true; c.Prune = true; }),
        };

        foreach (var cmd in cmdCases)
        {
            var ctx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
            var ex = await Assert.ThrowsAsync<CommandUsageException>(() => cmd.ExecuteAsync(ctx));
            Assert.False(string.IsNullOrWhiteSpace(ex.Message));
        }
    }

    [Fact]
    public async Task ExecuteAsync_Check_JsonOutputAndSourcePrecedence()
    {
        var cmd = CreateCommand(out var bundleMgr, out _);
        cmd.Check = true;

        var configValues = new Dictionary<string, string?>
        {
            [MirrorConfigurationKeys.UpdateBaseUrl] = "https://cfg.example.invalid",
        };
        var envCtx = new FakeCommandContext(OutputFormat.Json, configValues, tempRoot: _tempRoot);
        var profileStore = new MirrorProfileSettingsStore();
        profileStore.Save(envCtx.Paths.DataDirectory, "default", new MirrorProfileSettings
        {
            UpdateBaseUrl = "https://profile.example.invalid",
        });

        // 1. Env var overrides profile & IConfiguration
        var envProvider = new FakeEnvironmentProvider(new Dictionary<string, string>
        {
            ["DOTRACK_MIRROR__UPDATEBASEURL"] = "https://env.example.invalid",
        });
        var envSettings = MirrorSettings.FromContext(envCtx, profileStore, envProvider);
        Assert.Equal("https://env.example.invalid", envSettings.UpdateBaseUrl);

        // 2. Profile overrides IConfiguration when env absent
        var profileSettings = MirrorSettings.FromContext(envCtx, profileStore, new FakeEnvironmentProvider([]));
        Assert.Equal("https://profile.example.invalid", profileSettings.UpdateBaseUrl);

        // 3. IConfiguration fallback when profile absent
        var cfgSettings = MirrorSettings.FromConfiguration(
            new InMemoryConfiguration(configValues),
            profileSettings: null,
            envProvider: new FakeEnvironmentProvider([]));
        Assert.Equal("https://cfg.example.invalid", cfgSettings.UpdateBaseUrl);

        // 4. Check --output json emits single structured JSON on stdout, warnings only on stderr
        bundleMgr.CheckResult = new MirrorUpdateCheckResult(
            CurrentVersion: "0.2.6",
            LatestVersion: "0.2.7",
            UpdateAvailable: true,
            Rid: "win-x64",
            AssetName: "dotrack-plugin-mirror-0.2.7-win-x64.zip",
            ExpectedSha256: "abc123",
            SourceKind: "custom",
            ResolvedSourceUrl: "https://cli.example.invalid/dotrack-plugin-mirror-0.2.7-win-x64.zip",
            ChecksumsUrl: "https://cli.example.invalid/checksums.txt",
            ReleaseTag: null,
            Warnings: ["check-warning-sample"]);
        cmd.Source = "https://cli.example.invalid";

        var checkCtx = new FakeCommandContext(OutputFormat.Json, configValues, tempRoot: _tempRoot);
        var exit = await cmd.ExecuteAsync(checkCtx);

        Assert.Equal(ExitCodes.Success, exit);
        Assert.Equal("https://cli.example.invalid", bundleMgr.LastCheckRequest?.Source);
        Assert.Contains("[warning] check-warning-sample", checkCtx.OutputWriter.StderrText, StringComparison.Ordinal);

        using var doc = JsonDocument.Parse(checkCtx.OutputWriter.StdoutText);
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.Equal("check", root.GetProperty("mode").GetString());
        Assert.Equal("0.2.7", root.GetProperty("targetVersion").GetString());
        Assert.True(root.GetProperty("updateAvailable").GetBoolean());
        Assert.Equal(1, root.GetProperty("results").GetArrayLength());
        Assert.Equal("update_available", root.GetProperty("results")[0].GetProperty("status").GetString());
    }

    [Fact]
    public async Task ExecuteAsync_LocalUpdate_ReturnsJson_AndMapsErrorAndCancelExitCodes()
    {
        var cmd = CreateCommand(out _, out var selfUpdater);
        cmd.Local = true;
        cmd.Version = "0.2.7";
        cmd.Archive = "C:/tmp/dotrack-plugin-mirror-0.2.7-win-x64.zip";
        cmd.Sha256 = "deadbeef";
        cmd.NoRestart = true;
        cmd.Prune = true;
        cmd.Force = true;

        selfUpdater.Result = new MirrorSelfUpdateResult(
            UpdateId: "upd-42",
            Status: "scheduled",
            InstallKind: "bundled_fixed",
            FromVersion: "0.2.6",
            ToVersion: "0.2.7",
            Changed: true,
            ScheduledDetached: true,
            RelayUrlMigrated: true,
            RestartTriggered: false,
            RolledBack: false,
            HostBinaryPath: "C:/dotrack/dotrack.exe",
            SymlinkPath: null,
            StateFilePath: "C:/data/mirror/update-state.json",
            LogFilePath: "C:/data/mirror/logs/update-upd-42.log",
            HostUpgradeHint: null,
            Message: "Scheduled update.",
            Warnings: ["local-warning"]);

        var ctx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var exit = await cmd.ExecuteAsync(ctx);
        Assert.Equal(ExitCodes.Success, exit);
        Assert.Contains("[warning] local-warning", ctx.OutputWriter.StderrText, StringComparison.Ordinal);

        Assert.NotNull(selfUpdater.LastRequest);
        Assert.Null(selfUpdater.LastRequest!.Source);
        Assert.Equal("deadbeef", selfUpdater.LastRequest.ExpectedSha256);
        Assert.True(selfUpdater.LastRequest.NoRestart);
        Assert.True(selfUpdater.LastRequest.Prune);
        Assert.True(selfUpdater.LastRequest.Force);

        using (var doc = JsonDocument.Parse(ctx.OutputWriter.StdoutText))
        {
            var root = doc.RootElement;
            Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
            Assert.True(root.GetProperty("ok").GetBoolean());
            Assert.Equal("local", root.GetProperty("mode").GetString());
            Assert.Equal("0.2.7", root.GetProperty("targetVersion").GetString());
            Assert.Equal("bundled_fixed", root.GetProperty("installKind").GetString());
            Assert.Equal("scheduled", root.GetProperty("status").GetString());
            Assert.True(root.GetProperty("relayUrlMigrated").GetBoolean());
            Assert.Equal(1, root.GetProperty("results").GetArrayLength());
        }

        // MirrorUpdateException maps to exit code 255 + structured error JSON
        selfUpdater.ExceptionToThrow = new MirrorUpdateException(MirrorErrorCodes.ForegroundAgentRunning, "foreground alive");
        var errCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var errExit = await cmd.ExecuteAsync(errCtx);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, errExit);
        Assert.Contains("[mirror:foreground_agent_running]", errCtx.OutputWriter.StderrText, StringComparison.Ordinal);
        using (var errDoc = JsonDocument.Parse(errCtx.OutputWriter.StdoutText))
        {
            Assert.False(errDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(MirrorErrorCodes.ForegroundAgentRunning, errDoc.RootElement.GetProperty("errorCode").GetString());
        }

        // Cancellation maps to exit code 130
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        selfUpdater.ExceptionToThrow = new OperationCanceledException(cts.Token);
        var cancelCtx = new FakeCommandContext(OutputFormat.Text, tempRoot: _tempRoot);
        var cancelExit = await cmd.ExecuteAsync(cancelCtx, cts.Token);
        Assert.Equal(MirrorProtocolConstants.ExitCodeCancelled, cancelExit);
    }

    [Fact]
    public void ShortcutAndAgentVersion_AreWiredCorrectly()
    {
        Assert.Contains("update", MirrorShortcutManager.KnownSubcommands);
        var version = MirrorUpCommand.ResolveCurrentPluginVersion();
        Assert.False(string.IsNullOrWhiteSpace(version));
        Assert.DoesNotContain('+', version);
        Assert.NotEqual(MirrorProtocolConstants.DefaultRelayVersion, version);
    }

    private MirrorUpdateCommand CreateCommand(
        out FakeBundleUpdateManager bundleManager,
        out FakeSelfUpdater selfUpdater)
    {
        bundleManager = new FakeBundleUpdateManager();
        selfUpdater = new FakeSelfUpdater();
        var platform = new FakePlatformProvider(_tempRoot);
        var inspector = new MirrorInstallInspector(platform, _tempRoot);
        return new MirrorUpdateCommand(bundleManager, inspector, selfUpdater);
    }

    private sealed class FakePlatformProvider(string appDir) : IServicePlatformProvider
    {
        public ServicePlatformKind Platform => ServicePlatformKind.Windows;
        public string UserHomeDirectory => appDir;
        public string? XdgConfigHome => null;
        public string? LocalAppDataDirectory => appDir;
        public string? CurrentProcessPath => Path.Combine(appDir, "dotrack.exe");
        public string? DotrackHomeOverride => null;
    }

    private sealed class FakeEnvironmentProvider(Dictionary<string, string> vars) : IEnvironmentVariableProvider
    {
        public string? GetEnvironmentVariable(string name) =>
            vars.TryGetValue(name, out var value) ? value : null;
    }

    private sealed class FakeBundleUpdateManager : IMirrorBundleUpdateManager
    {
        public MirrorUpdateCheckRequest? LastCheckRequest { get; private set; }
        public MirrorUpdateCheckResult? CheckResult { get; set; }

        public Task<MirrorUpdateCheckResult> CheckForUpdateAsync(
            MirrorUpdateCheckRequest request,
            CancellationToken cancellationToken = default)
        {
            LastCheckRequest = request;
            return Task.FromResult(CheckResult ?? throw new InvalidOperationException("CheckResult not set."));
        }

        public Task<MirrorStagedBundleResult> StageAndVerifyAsync(
            MirrorBundleStageRequest request,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeSelfUpdater : IMirrorSelfUpdater
    {
        public MirrorSelfUpdateRequest? LastRequest { get; private set; }
        public MirrorSelfUpdateResult? Result { get; set; }
        public Exception? ExceptionToThrow { get; set; }

        public Task<MirrorSelfUpdateResult> UpdateAsync(
            MirrorSelfUpdateRequest request,
            string dataDirectory,
            string configDirectory,
            string? profileName = null,
            CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            if (ExceptionToThrow is not null)
            {
                throw ExceptionToThrow;
            }

            return Task.FromResult(Result ?? throw new InvalidOperationException("Result not set."));
        }
    }
}

internal static class MirrorUpdateCommandTestExtensions
{
    public static MirrorUpdateCommand With(this MirrorUpdateCommand command, Action<MirrorUpdateCommand> configure)
    {
        configure(command);
        return command;
    }
}
