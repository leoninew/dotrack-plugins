using System.Text;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.ControlPlane;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Service;
using Dotrack.Plugin.Mirror.Shortcuts;
using Dotrack.Plugin.Mirror.Update;
using Xunit;

namespace Dotrack.Plugin.Mirror.Tests;

public sealed class MirrorSelfUpdaterTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(),
        "dotrack-mirror-self-updater-tests",
        Guid.NewGuid().ToString("N"));

    private string DataDir => Path.Combine(_tempRoot, "data");
    private string ConfigDir => Path.Combine(_tempRoot, "config");
    private string HomeDir => Path.Combine(_tempRoot, "home");

    public MirrorSelfUpdaterTests()
    {
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(ConfigDir);
        Directory.CreateDirectory(HomeDir);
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
    public void UpdateStateStore_RoundTripsAndUpdatesAtomicallyWithoutSecrets()
    {
        var store = new UpdateStateStore();
        Assert.Null(store.Read(DataDir));

        var started = DateTimeOffset.UtcNow;
        var saved = store.Save(DataDir, new MirrorUpdateStateRecord
        {
            UpdateId = "upd-1",
            FromHostVersion = "0.0.3",
            FromVersion = "0.2.6",
            ToHostVersion = "0.0.4",
            ToVersion = "0.2.7",
            InstallKind = MirrorInstallKind.BundledFixed.ToWireName(),
            Stage = MirrorUpdateStage.Prechecked.ToWireName(),
            StartedAtUtc = started,
        });

        Assert.Equal(MirrorUpdateConstants.StateSchemaVersion, saved.SchemaVersion);
        var loaded = store.Read(DataDir);
        Assert.NotNull(loaded);
        Assert.Equal("upd-1", loaded!.UpdateId);
        Assert.Equal("0.0.3", loaded.FromHostVersion);
        Assert.Equal("0.0.4", loaded.ToHostVersion);
        Assert.Equal("0.2.6", loaded.FromVersion);
        Assert.Equal("0.2.7", loaded.ToVersion);

        var updated = store.Update(DataDir, current => current! with
        {
            Stage = MirrorUpdateStage.Completed.ToWireName(),
            CompletedAtUtc = DateTimeOffset.UtcNow,
        });
        Assert.Equal("completed", updated.Stage);
        Assert.NotNull(updated.CompletedAtUtc);
    }

    [Fact]
    public void MirrorInstallInspector_DetectsBundledFixed_VersionedSymlink_AndInstalledPlugin()
    {
        // 1. BundledFixed (Windows)
        var fixedAppDir = CreateFakeBundledInstall(Path.Combine(_tempRoot, "win-fixed"), "0.2.6", isWindows: true);
        var winPlatform = new FakePlatformProvider(ServicePlatformKind.Windows, HomeDir, Path.Combine(fixedAppDir, "dotrack.exe"));
        var fixedInfo = new MirrorInstallInspector(winPlatform, fixedAppDir, currentHostVersion: "0.0.3")
            .Inspect(DataDir, ConfigDir);
        Assert.Equal(MirrorInstallKind.BundledFixed, fixedInfo.InstallKind);
        Assert.Equal("0.2.6", fixedInfo.PluginVersion);
        Assert.Equal("0.0.3", fixedInfo.HostVersion);

        // 2. BundledVersionedSymlink (macOS)
        var macVersionedDir = CreateFakeBundledInstall(
            Path.Combine(_tempRoot, "mac-root", "dotrack-plugin-mirror-0.2.6-osx-arm64"),
            "0.2.6",
            isWindows: false);
        var macSymlink = Path.Combine(HomeDir, ".local", "bin", "dotrack");
        var macPlatform = new FakePlatformProvider(ServicePlatformKind.MacOS, HomeDir, Path.Combine(macVersionedDir, "dotrack"));
        var macInfo = new MirrorInstallInspector(
            macPlatform,
            macVersionedDir,
            symlinkProbe: p => string.Equals(p, macSymlink, StringComparison.Ordinal) ? Path.Combine(macVersionedDir, "dotrack") : null)
            .Inspect(DataDir, ConfigDir);
        Assert.Equal(MirrorInstallKind.BundledVersionedSymlink, macInfo.InstallKind);
        Assert.Equal(macSymlink, macInfo.SymlinkPath);
        Assert.Equal(Path.GetFullPath(Path.Combine(_tempRoot, "mac-root")), macInfo.VersionRootDirectory);

        // 3. InstalledPlugin (Route B, no bundled-plugins dir)
        var routeBDir = Path.Combine(_tempRoot, "route-b");
        Directory.CreateDirectory(routeBDir);
        File.WriteAllText(Path.Combine(routeBDir, "dotrack"), "fake-host");
        var linuxPlatform = new FakePlatformProvider(ServicePlatformKind.Linux, HomeDir, Path.Combine(routeBDir, "dotrack"));
        var routeBInfo = new MirrorInstallInspector(linuxPlatform, routeBDir).Inspect(DataDir, ConfigDir);
        Assert.Equal(MirrorInstallKind.InstalledPlugin, routeBInfo.InstallKind);
        Assert.Null(routeBInfo.BundledPluginDirectory);
    }

    [Fact]
    public void MirrorInstallInspector_DetectsLinkedAndShadowEntries()
    {
        var appDir = CreateFakeBundledInstall(Path.Combine(_tempRoot, "bundled-shadow"), "0.2.6", isWindows: false);
        var platform = new FakePlatformProvider(ServicePlatformKind.Linux, HomeDir, Path.Combine(appDir, "dotrack"));

        // Linked
        File.WriteAllText(
            Path.Combine(DataDir, "plugins.json"),
            """{"plugins":[{"id":"dotrack-plugin-mirror","installKind":"linked","path":"/dev/mirror","enabled":true}]}""");
        var linkedInfo = new MirrorInstallInspector(platform, appDir).Inspect(DataDir, ConfigDir);
        Assert.Equal(MirrorPluginShadowKind.Linked, linkedInfo.ShadowKind);

        // Disabled shadow
        File.WriteAllText(
            Path.Combine(DataDir, "plugins.json"),
            """{"plugins":[{"id":"dotrack-plugin-mirror","installKind":"nuget","version":"0.2.5","enabled":false}]}""");
        var disabledInfo = new MirrorInstallInspector(platform, appDir).Inspect(DataDir, ConfigDir);
        Assert.Equal(MirrorPluginShadowKind.DisabledShadow, disabledInfo.ShadowKind);

        // Enabled shadow (>= bundled version)
        File.WriteAllText(
            Path.Combine(DataDir, "plugins.json"),
            """{"plugins":[{"id":"dotrack-plugin-mirror","installKind":"nuget","version":"0.2.7","enabled":true}]}""");
        var enabledInfo = new MirrorInstallInspector(platform, appDir).Inspect(DataDir, ConfigDir);
        Assert.Equal(MirrorPluginShadowKind.EnabledShadow, enabledInfo.ShadowKind);
        Assert.Equal("0.2.7", enabledInfo.PluginVersion);
    }

    [Fact]
    public async Task UpdateAsync_GuardsLinkedPlugin_ForegroundProtection_AndUpToDateShortCircuit()
    {
        var appDir = CreateFakeBundledInstall(Path.Combine(_tempRoot, "guards-app"), "0.2.6", isWindows: false);
        var platform = new FakePlatformProvider(ServicePlatformKind.Linux, HomeDir, Path.Combine(appDir, "dotrack"));
        var runner = new FakeProcessRunner();
        var controlPlane = new FakeControlPlane();
        var bundleMgr = new FakeBundleUpdateManager();

        // 1. Linked plugin blocked
        File.WriteAllText(
            Path.Combine(DataDir, "plugins.json"),
            """{"plugins":[{"id":"dotrack-plugin-mirror","installKind":"linked","path":"/dev/checkout"}]}""");
        var updater = CreateUpdater(platform, appDir, bundleMgr, runner, controlPlane);
        var linkedEx = await Assert.ThrowsAsync<MirrorUpdateException>(() =>
            updater.UpdateAsync(new MirrorSelfUpdateRequest(), DataDir, ConfigDir));
        Assert.Equal(MirrorErrorCodes.LinkedPluginBlocked, linkedEx.ErrorCode);

        File.Delete(Path.Combine(DataDir, "plugins.json"));

        // 2. Foreground agent blocked without AllowForegroundStop
        controlPlane.Status = AliveStatus(ControlPlaneSchema.HostingModeForeground, pid: 1234);
        var fgEx = await Assert.ThrowsAsync<MirrorUpdateException>(() =>
            updater.UpdateAsync(new MirrorSelfUpdateRequest(), DataDir, ConfigDir));
        Assert.Equal(MirrorErrorCodes.ForegroundAgentRunning, fgEx.ErrorCode);

        // 3. Up-to-date short-circuit (zero disk writes, zero process calls)
        controlPlane.Status = new AgentControlPlaneStatus { IsAlive = false };
        bundleMgr.CheckResult = new MirrorUpdateCheckResult(
            "0.2.6", "0.2.6", UpdateAvailable: false, "linux-x64",
            "dotrack-plugin-mirror-0.2.6-linux-x64.tar.gz", "abc", "github", "https://example.invalid/a", null, null);
        var upToDate = await updater.UpdateAsync(new MirrorSelfUpdateRequest { Version = "latest" }, DataDir, ConfigDir);
        Assert.Equal("up_to_date", upToDate.Status);
        Assert.False(upToDate.Changed);
        Assert.Empty(runner.Commands);
        Assert.Null(new UpdateStateStore().Read(DataDir));
    }

    [Fact]
    public async Task UpdateAsync_Windows_SchedulesDetachedTaskForServiceAndPureClient()
    {
        var appDir = CreateFakeBundledInstall(Path.Combine(_tempRoot, "win-app"), "0.2.6", isWindows: true);

        var stagedDir = CreateFakeStagedBundle(Path.Combine(_tempRoot, "win-staged"), "0.2.7", isWindows: true);
        var platform = new FakePlatformProvider(ServicePlatformKind.Windows, HomeDir, Path.Combine(appDir, "dotrack.exe"));
        var runner = new FakeProcessRunner();
        var controlPlane = new FakeControlPlane { Status = AliveStatus(ControlPlaneSchema.HostingModeService, pid: 4321) };
        var bundleMgr = new FakeBundleUpdateManager
        {
            CheckResult = NewCheckResult("0.2.6", "0.2.7", "win-x64"),
            StagedResult = NewStagedResult("0.2.7", "win-x64", stagedDir, isWindows: true),
        };

        var updater = CreateUpdater(platform, appDir, bundleMgr, runner, controlPlane, pidProvider: () => 9999);
        var result = await updater.UpdateAsync(new MirrorSelfUpdateRequest { Version = "0.2.7" }, DataDir, ConfigDir, "default");

        Assert.Equal("scheduled", result.Status);
        Assert.True(result.ScheduledDetached);
        Assert.True(result.RestartTriggered);
        Assert.True(result.Changed);

        var createCmd = Assert.Single(runner.Commands, c => c.FileName == "schtasks" && c.Args[0] == "/Create");
        var xmlPath = createCmd.Args[^1];
        Assert.True(File.Exists(xmlPath));
        var xmlText = File.ReadAllText(xmlPath, Encoding.Unicode);
        Assert.Contains("conhost.exe", xmlText, StringComparison.Ordinal);
        Assert.Contains("--headless", xmlText, StringComparison.Ordinal);
        Assert.Contains("<ExecutionTimeLimit>PT10M</ExecutionTimeLimit>", xmlText, StringComparison.Ordinal);

        var scriptPath = Path.Combine(DataDir, "mirror", "update", $"update-{result.UpdateId}.ps1");
        Assert.True(File.Exists(scriptPath));
        var scriptText = File.ReadAllText(scriptPath);
        Assert.Contains("$stopService = $true", scriptText, StringComparison.Ordinal);
        Assert.Contains("$restartService = $true", scriptText, StringComparison.Ordinal);
        Assert.Contains("$serviceStopped = $true", scriptText, StringComparison.Ordinal);
        Assert.Contains("Write-State 'stopping'", scriptText, StringComparison.Ordinal);
        Assert.Contains("Restoring service '$serviceName' after pre-swap failure", scriptText, StringComparison.Ordinal);
        Assert.Contains("$callerPid = 9999", scriptText, StringComparison.Ordinal);
        Assert.Contains("$runCode = $LASTEXITCODE", scriptText, StringComparison.Ordinal);
        Assert.Contains("if ($runCode -ne 0)", scriptText, StringComparison.Ordinal);
        Assert.DoesNotContain("$LASTEXITCODE:", scriptText, StringComparison.Ordinal);
        Assert.Contains("Failed to restart service '$serviceName'", scriptText, StringComparison.Ordinal);
        Assert.Contains("Restore-Backup", scriptText, StringComparison.Ordinal);
        Assert.Contains("schtasks /Delete /F /TN", scriptText, StringComparison.Ordinal);
        Assert.Contains(result.LogFilePath!, scriptText, StringComparison.Ordinal);

        // Pure client host (no service running) still schedules detached task on Windows, without starting any service!
        runner.Commands.Clear();
        File.WriteAllText(Path.Combine(ConfigDir, "config.json"), """{"mirror:relayUrl":"https://relay.example.invalid"}""");
        controlPlane.Status = new AgentControlPlaneStatus { IsAlive = false };
        var clientResult = await updater.UpdateAsync(new MirrorSelfUpdateRequest { Version = "0.2.7" }, DataDir, ConfigDir, "default");
        Assert.Equal("scheduled", clientResult.Status);
        Assert.True(clientResult.ScheduledDetached);
        Assert.False(clientResult.RestartTriggered);
        var clientScript = File.ReadAllText(Path.Combine(DataDir, "mirror", "update", $"update-{clientResult.UpdateId}.ps1"));
        Assert.Contains("$stopService = $false", clientScript, StringComparison.Ordinal);
        Assert.Contains("$restartService = $false", clientScript, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UpdateAsync_MacOs_VersionedSymlink_SwitchesSymlink_RefreshesShortcut_UpdatesPlist_PrunesAndSchedulesRestart()
    {
        var versionRoot = Path.Combine(_tempRoot, "mac-versions");
        var v24 = CreateFakeBundledInstall(Path.Combine(versionRoot, "dotrack-plugin-mirror-0.2.4-osx-arm64"), "0.2.4", isWindows: false);
        var v25 = CreateFakeBundledInstall(Path.Combine(versionRoot, "dotrack-plugin-mirror-0.2.5-osx-arm64"), "0.2.5", isWindows: false);
        var v26 = CreateFakeBundledInstall(Path.Combine(versionRoot, "dotrack-plugin-mirror-0.2.6-osx-arm64"), "0.2.6", isWindows: false);
        var stagedDir = CreateFakeStagedBundle(Path.Combine(_tempRoot, "mac-staged"), "0.2.7", isWindows: false);

        var binDir = Path.Combine(HomeDir, ".local", "bin");
        Directory.CreateDirectory(binDir);
        var symlinkPath = Path.Combine(binDir, "dotrack");
        var dmPath = Path.Combine(binDir, "dm");
        File.WriteAllText(dmPath, MirrorShortcutManager.RenderPosixShShim(Path.Combine(v26, "dotrack")));

        var plistDir = Path.Combine(HomeDir, "Library", "LaunchAgents");
        Directory.CreateDirectory(plistDir);
        var plistPath = Path.Combine(plistDir, "io.dotrack.mirror.agent.default.plist");
        File.WriteAllText(plistPath, $"<plist><string>{Path.Combine(v26, "dotrack")}</string></plist>");

        var platform = new FakePlatformProvider(ServicePlatformKind.MacOS, HomeDir, Path.Combine(v26, "dotrack"));
        var runner = new FakeProcessRunner();
        var controlPlane = new FakeControlPlane { Status = AliveStatus(ControlPlaneSchema.HostingModeService, pid: 777) };
        var bundleMgr = new FakeBundleUpdateManager
        {
            CheckResult = NewCheckResult("0.2.6", "0.2.7", "osx-arm64"),
            StagedResult = NewStagedResult("0.2.7", "osx-arm64", stagedDir, isWindows: false),
        };
        DetachedUpdaterLaunchRequest? launched = null;

        var updater = CreateUpdater(
            platform,
            v26,
            bundleMgr,
            runner,
            controlPlane,
            symlinkProbe: p => string.Equals(p, symlinkPath, StringComparison.Ordinal) ? Path.Combine(v26, "dotrack") : null,
            detachedLauncher: (req, _) => { launched = req; return Task.CompletedTask; });

        var result = await updater.UpdateAsync(new MirrorSelfUpdateRequest { Version = "0.2.7", Prune = true }, DataDir, ConfigDir, "default");

        Assert.Equal("scheduled", result.Status);
        Assert.True(result.ScheduledDetached);
        Assert.True(result.RestartTriggered);

        var v27 = Path.Combine(versionRoot, "dotrack-plugin-mirror-0.2.7-osx-arm64");
        Assert.True(Directory.Exists(v27));
        Assert.Contains(runner.Commands, c => c.FileName == "xattr" && c.Args is ["-dr", "com.apple.quarantine", _]);
        Assert.Contains(runner.Commands, c => c.FileName == "ln" && c.Args is ["-sfn", _, _] && c.Args[2] == symlinkPath);
        Assert.Contains(runner.Commands, c => c.FileName == "plutil" && c.Args is ["-lint", _]);

        // Managed dm shortcut refreshed to point to symlink instead of old v26 path
        var dmContent = File.ReadAllText(dmPath);
        Assert.Contains(symlinkPath, dmContent, StringComparison.Ordinal);
        Assert.DoesNotContain(v26, dmContent, StringComparison.Ordinal);

        // Plist updated to v27 binary path
        Assert.Contains(v27, File.ReadAllText(plistPath), StringComparison.Ordinal);

        // Prune removed older v24 and v25 while keeping v26 (previous) and v27 (new)
        Assert.True(Directory.Exists(v26));
        Assert.False(Directory.Exists(v25));
        Assert.False(Directory.Exists(v24));

        Assert.NotNull(launched);
        var scriptText = File.ReadAllText(launched!.ScriptPath);
        Assert.Contains("launchctl bootout", scriptText, StringComparison.Ordinal);
        Assert.Contains("|| true", scriptText, StringComparison.Ordinal);
        Assert.Contains("launchctl bootstrap", scriptText, StringComparison.Ordinal);
        Assert.Contains("launchctl kickstart -k", scriptText, StringComparison.Ordinal);
        Assert.Contains("os.replace(tmp,p)", scriptText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UpdateAsync_MacOs_PlutilFailure_RollsBackSymlinkAndPlist()
    {
        var versionRoot = Path.Combine(_tempRoot, "mac-rollback");
        var v26 = CreateFakeBundledInstall(Path.Combine(versionRoot, "dotrack-plugin-mirror-0.2.6-osx-arm64"), "0.2.6", isWindows: false);
        var stagedDir = CreateFakeStagedBundle(Path.Combine(_tempRoot, "mac-rollback-staged"), "0.2.7", isWindows: false);

        var binDir = Path.Combine(HomeDir, ".local", "bin");
        Directory.CreateDirectory(binDir);
        var symlinkPath = Path.Combine(binDir, "dotrack");

        var plistDir = Path.Combine(HomeDir, "Library", "LaunchAgents");
        Directory.CreateDirectory(plistDir);
        var plistPath = Path.Combine(plistDir, "io.dotrack.mirror.agent.default.plist");
        var originalPlist = $"<plist><string>{Path.Combine(v26, "dotrack")}</string></plist>";
        File.WriteAllText(plistPath, originalPlist);

        var platform = new FakePlatformProvider(ServicePlatformKind.MacOS, HomeDir, Path.Combine(v26, "dotrack"));
        var runner = new FakeProcessRunner(cmd =>
            cmd.FileName == "plutil" ? new ServiceProcessResult(1, string.Empty, "invalid plist") : new ServiceProcessResult(0, string.Empty, string.Empty));
        var bundleMgr = new FakeBundleUpdateManager
        {
            CheckResult = NewCheckResult("0.2.6", "0.2.7", "osx-arm64"),
            StagedResult = NewStagedResult("0.2.7", "osx-arm64", stagedDir, isWindows: false),
        };

        var updater = CreateUpdater(
            platform,
            v26,
            bundleMgr,
            runner,
            new FakeControlPlane(),
            symlinkProbe: p => string.Equals(p, symlinkPath, StringComparison.Ordinal) ? Path.Combine(v26, "dotrack") : null);

        var ex = await Assert.ThrowsAsync<MirrorUpdateException>(() =>
            updater.UpdateAsync(new MirrorSelfUpdateRequest { Version = "0.2.7" }, DataDir, ConfigDir, "default"));
        Assert.Equal(MirrorErrorCodes.UpdateFailed, ex.ErrorCode);

        // Plist restored & symlink rolled back to v26
        Assert.Equal(originalPlist, File.ReadAllText(plistPath));
        Assert.Equal(2, runner.Commands.Count(c => c.FileName == "ln"));
        Assert.Equal(Path.Combine(v26, "dotrack"), runner.Commands.Last(c => c.FileName == "ln").Args[1]);

        var state = new UpdateStateStore().Read(DataDir);
        Assert.NotNull(state);
        Assert.True(state!.RolledBack);
        Assert.Equal("rolled_back", state.Stage);
    }

    [Fact]
    public async Task UpdateAsync_Linux_SwapsAtomically_HandlesSystemd_Detached_PureClient_AndRollback()
    {
        // 1. systemd --user running
        var appDir = CreateFakeBundledInstall(Path.Combine(_tempRoot, "linux-app"), "0.2.6", isWindows: false);
        var stagedDir = CreateFakeStagedBundle(Path.Combine(_tempRoot, "linux-staged"), "0.2.7", isWindows: false);
        var platform = new FakePlatformProvider(ServicePlatformKind.Linux, HomeDir, Path.Combine(appDir, "dotrack"));
        var runner = new FakeProcessRunner();
        var controlPlane = new FakeControlPlane { Status = AliveStatus(ControlPlaneSchema.HostingModeService, pid: 555) };
        var bundleMgr = new FakeBundleUpdateManager
        {
            CheckResult = NewCheckResult("0.2.6", "0.2.7", "linux-x64"),
            StagedResult = NewStagedResult("0.2.7", "linux-x64", stagedDir, isWindows: false),
        };
        DetachedUpdaterLaunchRequest? launched = null;

        var updater = CreateUpdater(
            platform,
            appDir,
            bundleMgr,
            runner,
            controlPlane,
            detachedLauncher: (req, _) => { launched = req; return Task.CompletedTask; });

        var svcResult = await updater.UpdateAsync(new MirrorSelfUpdateRequest { Version = "0.2.7" }, DataDir, ConfigDir, "default");
        Assert.Equal("scheduled", svcResult.Status);
        Assert.True(svcResult.ScheduledDetached);
        Assert.True(svcResult.RestartTriggered);
        Assert.Equal("fake-host-0.2.7", File.ReadAllText(Path.Combine(appDir, "dotrack")));
        Assert.Contains("systemctl --user restart", File.ReadAllText(launched!.ScriptPath), StringComparison.Ordinal);

        // 2. detached running with --force
        launched = null;
        var stagedDir2 = CreateFakeStagedBundle(Path.Combine(_tempRoot, "linux-staged-2"), "0.2.7", isWindows: false);
        bundleMgr.StagedResult = NewStagedResult("0.2.7", "linux-x64", stagedDir2, isWindows: false);
        controlPlane.Status = AliveStatus(ControlPlaneSchema.HostingModeDetached, pid: 888);
        var detachedResult = await updater.UpdateAsync(new MirrorSelfUpdateRequest { Version = "0.2.7", Force = true }, DataDir, ConfigDir, "ops");
        Assert.Equal("scheduled", detachedResult.Status);
        Assert.False(Directory.Exists(stagedDir2));
        var detachedScript = File.ReadAllText(launched!.ScriptPath);
        Assert.Contains("kill -TERM 888", detachedScript, StringComparison.Ordinal);
        Assert.Contains("PROFILE='ops'", detachedScript, StringComparison.Ordinal);
        Assert.Contains("--profile \"$PROFILE\" mirror up -b --no-join-code --skip-probe", detachedScript, StringComparison.Ordinal);

        // 3. Pure client (no running service) completes synchronously
        launched = null;
        var stagedDir3 = CreateFakeStagedBundle(Path.Combine(_tempRoot, "linux-staged-3"), "0.2.7", isWindows: false);
        bundleMgr.StagedResult = NewStagedResult("0.2.7", "linux-x64", stagedDir3, isWindows: false);
        controlPlane.Status = new AgentControlPlaneStatus { IsAlive = false };
        var syncResult = await updater.UpdateAsync(new MirrorSelfUpdateRequest { Version = "0.2.7", Force = true }, DataDir, ConfigDir, "default");
        Assert.Equal("updated", syncResult.Status);
        Assert.False(syncResult.ScheduledDetached);
        Assert.False(syncResult.RestartTriggered);
        Assert.Null(launched);
        Assert.False(Directory.Exists(stagedDir3));

        // 4. Swap failure triggers automatic rollback
        var brokenStage = Path.Combine(_tempRoot, "linux-broken-stage");
        Directory.CreateDirectory(brokenStage); // missing 'dotrack' binary
        bundleMgr.StagedResult = NewStagedResult("0.2.8", "linux-x64", brokenStage, isWindows: false);
        bundleMgr.CheckResult = NewCheckResult("0.2.7", "0.2.8", "linux-x64");
        var ex = await Assert.ThrowsAsync<MirrorUpdateException>(() =>
            updater.UpdateAsync(new MirrorSelfUpdateRequest { Version = "0.2.8", Force = true }, DataDir, ConfigDir, "default"));
        Assert.Equal(MirrorErrorCodes.UpdateFailed, ex.ErrorCode);
        var state = new UpdateStateStore().Read(DataDir);
        Assert.True(state!.RolledBack);
        Assert.Equal("rolled_back", state.Stage);
        Assert.Equal("fake-host-0.2.7", File.ReadAllText(Path.Combine(appDir, "dotrack")));
    }

    [Fact]
    public async Task UpdateAsync_RouteB_DelegatesPluginUpgradeAndOfflineNupkg_AndRejectsOfflineZip()
    {
        var routeBDir = Path.Combine(_tempRoot, "route-b-app");
        Directory.CreateDirectory(routeBDir);
        var hostBin = Path.Combine(routeBDir, "dotrack");
        File.WriteAllText(hostBin, "standalone-host");

        var platform = new FakePlatformProvider(ServicePlatformKind.Linux, HomeDir, hostBin);
        var runner = new FakeProcessRunner();
        var controlPlane = new FakeControlPlane { Status = AliveStatus(ControlPlaneSchema.HostingModeService, pid: 101) };
        var bundleMgr = new FakeBundleUpdateManager();

        DetachedUpdaterLaunchRequest? launched = null;
        var updater = CreateUpdater(
            platform,
            routeBDir,
            bundleMgr,
            runner,
            controlPlane,
            detachedLauncher: (req, _) =>
            {
                launched = req;
                return Task.CompletedTask;
            });

        // 1. Online Route B delegates to `plugin upgrade` with explicit --version, provides host upgrade hint,
        //    and schedules a detached systemd restart (never inline inside the agent process tree)
        var online = await updater.UpdateAsync(new MirrorSelfUpdateRequest { Version = "9.9.8" }, DataDir, ConfigDir, "default");
        Assert.Equal("delegated", online.Status);
        Assert.True(online.Changed);
        Assert.True(online.RestartTriggered);
        Assert.True(online.ScheduledDetached);
        Assert.NotNull(online.HostUpgradeHint);
        Assert.Contains("dotnet tool update", online.HostUpgradeHint, StringComparison.Ordinal);
        Assert.Contains(runner.Commands, c => c.Args is ["plugin", "upgrade", "dotrack-plugin-mirror", "--version", "9.9.8"]);
        Assert.DoesNotContain(runner.Commands, c => c.FileName == "systemctl");
        Assert.NotNull(launched);
        Assert.True(File.Exists(launched!.ScriptPath));
        Assert.Contains("systemctl --user restart", File.ReadAllText(launched.ScriptPath), StringComparison.Ordinal);
        var stateAfterOnline = new UpdateStateStore().Read(DataDir);
        Assert.NotNull(stateAfterOnline);
        Assert.Equal("restarting", stateAfterOnline!.Stage);

        // 2. Offline .nupkg delegates to `plugin install` and cleans temp staging without deleting original nupkg
        runner.Commands.Clear();
        launched = null;
        var nupkgPath = Path.Combine(_tempRoot, "dotrack-plugin-mirror.9.9.9.nupkg");
        File.WriteAllText(nupkgPath, "fake-nupkg");
        var nupkgStageDir = Path.Combine(_tempRoot, "nupkg-stage");
        Directory.CreateDirectory(nupkgStageDir);
        bundleMgr.StagedResult = new MirrorStagedBundleResult(
            "9.9.9", "linux-x64", MirrorUpdateSourceKind.LocalArchive, MirrorUpdateArchiveKind.Nupkg,
            nupkgPath, "dotrack-plugin-mirror.9.9.9.nupkg", "sha", true, null, null, nupkgStageDir, null, null, null, null, false, []);
        var offline = await updater.UpdateAsync(new MirrorSelfUpdateRequest { ArchivePath = nupkgPath }, DataDir, ConfigDir, "default");
        Assert.Equal("delegated", offline.Status);
        Assert.True(offline.ScheduledDetached);
        Assert.NotNull(launched);
        Assert.Contains(runner.Commands, c => c.Args is ["plugin", "install", _] && c.Args[2] == nupkgPath);
        Assert.False(Directory.Exists(nupkgStageDir));
        Assert.True(File.Exists(nupkgPath));

        // 3. Offline .zip rejected on Route B
        var zipPath = Path.Combine(_tempRoot, "dotrack-plugin-mirror-9.9.9-linux-x64.zip");
        var zipEx = await Assert.ThrowsAsync<MirrorUpdateException>(() =>
            updater.UpdateAsync(new MirrorSelfUpdateRequest { ArchivePath = zipPath }, DataDir, ConfigDir, "default"));
        Assert.Equal(MirrorErrorCodes.ArchiveInvalid, zipEx.ErrorCode);
    }

    [Fact]
    public async Task UpdateAsync_RouteB_WindowsServiceRunning_SchedulesDetachedSchtasksRestart_WithGracefulAgentStop()
    {
        var routeBDir = Path.Combine(_tempRoot, "route-b-win-app");
        Directory.CreateDirectory(routeBDir);
        var hostBin = Path.Combine(routeBDir, "dotrack.exe");
        File.WriteAllText(hostBin, "standalone-host");

        var platform = new FakePlatformProvider(ServicePlatformKind.Windows, HomeDir, hostBin);
        var runner = new FakeProcessRunner();
        var controlPlane = new FakeControlPlane { Status = AliveStatus(ControlPlaneSchema.HostingModeService, pid: 48688) };
        var bundleMgr = new FakeBundleUpdateManager();
        var nupkgPath = Path.Combine(_tempRoot, "dotrack-plugin-mirror.9.9.9.nupkg");
        File.WriteAllText(nupkgPath, "fake-nupkg");
        var nupkgStageDir = Path.Combine(_tempRoot, "win-nupkg-stage");
        Directory.CreateDirectory(nupkgStageDir);
        bundleMgr.StagedResult = new MirrorStagedBundleResult(
            "9.9.9", "win-x64", MirrorUpdateSourceKind.LocalArchive, MirrorUpdateArchiveKind.Nupkg,
            nupkgPath, "dotrack-plugin-mirror.9.9.9.nupkg", "sha", true, null, null, nupkgStageDir, null, null, null, null, false, []);

        var updater = CreateUpdater(platform, routeBDir, bundleMgr, runner, controlPlane, pidProvider: () => 7777);
        var result = await updater.UpdateAsync(new MirrorSelfUpdateRequest { ArchivePath = nupkgPath }, DataDir, ConfigDir, "default");

        Assert.Equal("delegated", result.Status);
        Assert.True(result.Changed);
        Assert.True(result.RestartTriggered);
        Assert.True(result.ScheduledDetached);
        Assert.Contains(runner.Commands, c => c.Args is ["plugin", "install", _] && c.Args[2] == nupkgPath);
        Assert.DoesNotContain(runner.Commands, c => c.FileName == "schtasks" && c.Args.Contains("/End", StringComparer.Ordinal));
        Assert.Contains(runner.Commands, c => c.FileName == "schtasks" && c.Args is ["/Create", "/F", "/TN", _, "/XML", _] && c.Args[3].StartsWith("DotrackMirrorRestart-", StringComparison.Ordinal));
        Assert.Contains(runner.Commands, c => c.FileName == "schtasks" && c.Args is ["/Run", "/TN", _] && c.Args[2].StartsWith("DotrackMirrorRestart-", StringComparison.Ordinal));

        var restartScript = Path.Combine(DataDir, "mirror", "update", $"restart-{result.UpdateId}.ps1");
        Assert.True(File.Exists(restartScript));
        var scriptText = File.ReadAllText(restartScript);
        Assert.Contains("$callerPid = 7777", scriptText, StringComparison.Ordinal);
        Assert.Contains("$agentPid = 48688", scriptText, StringComparison.Ordinal);
        Assert.Contains("mirror disconnect --agent", scriptText, StringComparison.Ordinal);
        Assert.Contains("schtasks /End /TN $serviceName", scriptText, StringComparison.Ordinal);
        Assert.Contains("schtasks /Run /TN $serviceName", scriptText, StringComparison.Ordinal);

        var state = new UpdateStateStore().Read(DataDir);
        Assert.NotNull(state);
        Assert.Equal("restarting", state!.Stage);
    }

    [Fact]
    public async Task UpdateAsync_ForegroundWithAllowStop_StopsAgentWithoutStartingBackgroundService()
    {
        var appDir = CreateFakeBundledInstall(Path.Combine(_tempRoot, "fg-app"), "0.2.6", isWindows: false);
        var stagedDir = CreateFakeStagedBundle(Path.Combine(_tempRoot, "fg-staged"), "0.2.7", isWindows: false);
        var platform = new FakePlatformProvider(ServicePlatformKind.Linux, HomeDir, Path.Combine(appDir, "dotrack"));
        var runner = new FakeProcessRunner();
        var controlPlane = new FakeControlPlane { Status = AliveStatus(ControlPlaneSchema.HostingModeForeground, pid: 333) };
        var bundleMgr = new FakeBundleUpdateManager
        {
            CheckResult = NewCheckResult("0.2.6", "0.2.7", "linux-x64"),
            StagedResult = NewStagedResult("0.2.7", "linux-x64", stagedDir, isWindows: false),
        };

        var updater = CreateUpdater(platform, appDir, bundleMgr, runner, controlPlane);
        var result = await updater.UpdateAsync(
            new MirrorSelfUpdateRequest { Version = "0.2.7", AllowForegroundStop = true },
            DataDir,
            ConfigDir);

        Assert.True(controlPlane.StopAgentCalled);
        Assert.False(result.RestartTriggered);
        Assert.False(result.ScheduledDetached);
        Assert.Equal("updated", result.Status);
    }

    [Fact]
    public async Task UpdateAsync_VersionedSameDirForce_RestoresBackupOnFailure_AndCleansStaging_OnLinuxAndMacOs()
    {
        // 1. Linux versioned same-dir (--force) mid-swap failure (AFTER dotrack & bundled-plugins are overwritten)
        // must restore BOTH dotrack and bundled-plugins from backup + clean staging
        var linuxRoot = Path.Combine(_tempRoot, "linux-ver-rollback");
        var linuxV26 = CreateFakeBundledInstall(Path.Combine(linuxRoot, "dotrack-plugin-mirror-0.2.6-linux-x64"), "0.2.6", isWindows: false);
        var linuxSymlink = Path.Combine(HomeDir, ".local", "bin", "dotrack");
        var linuxBrokenStage = CreateFakeStagedBundle(Path.Combine(_tempRoot, "linux-ver-broken-stage"), "0.2.6", isWindows: false);
        File.WriteAllText(Path.Combine(linuxBrokenStage, "dotrack"), "corrupted-half-written");
        File.WriteAllText(
            Path.Combine(linuxBrokenStage, "bundled-plugins", "dotrack-plugin-mirror", "dotrack-plugin.json"),
            """{"id":"dotrack-plugin-mirror","version":"0.2.6-corrupted"}""");
        // Replace target's 'defaults' directory with a regular file so SwapBundleInPlace overwrites dotrack &
        // bundled-plugins first, then throws IOException when moving staged 'defaults' directory onto the file.
        Directory.Delete(Path.Combine(linuxV26, "defaults"), recursive: true);
        File.WriteAllText(Path.Combine(linuxV26, "defaults"), "blocker-file");

        var linuxPlatform = new FakePlatformProvider(ServicePlatformKind.Linux, HomeDir, Path.Combine(linuxV26, "dotrack"));
        var linuxBundleMgr = new FakeBundleUpdateManager
        {
            CheckResult = NewCheckResult("0.2.6", "0.2.6", "linux-x64"),
            StagedResult = NewStagedResult("0.2.6", "linux-x64", linuxBrokenStage, isWindows: false),
        };
        var linuxUpdater = CreateUpdater(
            linuxPlatform,
            linuxV26,
            linuxBundleMgr,
            new FakeProcessRunner(),
            new FakeControlPlane(),
            symlinkProbe: p => string.Equals(p, linuxSymlink, StringComparison.Ordinal) ? Path.Combine(linuxV26, "dotrack") : null);

        var linuxEx = await Assert.ThrowsAsync<MirrorUpdateException>(() =>
            linuxUpdater.UpdateAsync(new MirrorSelfUpdateRequest { Version = "0.2.6", Force = true }, DataDir, ConfigDir, "default"));
        Assert.Equal(MirrorErrorCodes.UpdateFailed, linuxEx.ErrorCode);
        Assert.Equal("fake-host-0.2.6", File.ReadAllText(Path.Combine(linuxV26, "dotrack")));
        Assert.Contains("\"0.2.6\"", File.ReadAllText(Path.Combine(linuxV26, "bundled-plugins", "dotrack-plugin-mirror", "dotrack-plugin.json")));
        Assert.False(Directory.Exists(linuxBrokenStage));
        var linuxState = new UpdateStateStore().Read(DataDir);
        Assert.True(linuxState!.RolledBack);
        Assert.Equal("rolled_back", linuxState.Stage);

        // 2. macOS versioned same-dir (--force) overwritten then plutil -lint fails -> must restore overwritten dir, symlink, and plist!
        var macRoot = Path.Combine(_tempRoot, "mac-ver-inplace-rollback");
        var macV26 = CreateFakeBundledInstall(Path.Combine(macRoot, "dotrack-plugin-mirror-0.2.6-osx-arm64"), "0.2.6", isWindows: false);
        var macStaged = CreateFakeStagedBundle(Path.Combine(_tempRoot, "mac-ver-inplace-stage"), "0.2.6", isWindows: false);
        File.WriteAllText(Path.Combine(macStaged, "dotrack"), "new-overwritten-binary-0.2.6");
        File.WriteAllText(
            Path.Combine(macStaged, "bundled-plugins", "dotrack-plugin-mirror", "dotrack-plugin.json"),
            """{"id":"dotrack-plugin-mirror","version":"0.2.6-new"}""");

        var macSymlink = Path.Combine(HomeDir, ".local", "bin", "dotrack");
        var plistDir = Path.Combine(HomeDir, "Library", "LaunchAgents");
        Directory.CreateDirectory(plistDir);
        var plistPath = Path.Combine(plistDir, "io.dotrack.mirror.agent.rbprof.plist");
        var originalPlist = $"<plist><string>{Path.Combine(macV26, "dotrack")}</string></plist>";
        File.WriteAllText(plistPath, originalPlist);

        var macPlatform = new FakePlatformProvider(ServicePlatformKind.MacOS, HomeDir, Path.Combine(macV26, "dotrack"));
        var macRunner = new FakeProcessRunner(cmd =>
            cmd.FileName == "plutil"
                ? new ServiceProcessResult(1, string.Empty, "lint failed")
                : new ServiceProcessResult(0, string.Empty, string.Empty));
        var macBundleMgr = new FakeBundleUpdateManager
        {
            CheckResult = NewCheckResult("0.2.6", "0.2.6", "osx-arm64"),
            StagedResult = NewStagedResult("0.2.6", "osx-arm64", macStaged, isWindows: false),
        };
        var macUpdater = CreateUpdater(
            macPlatform,
            macV26,
            macBundleMgr,
            macRunner,
            new FakeControlPlane(),
            symlinkProbe: p => string.Equals(p, macSymlink, StringComparison.Ordinal) ? Path.Combine(macV26, "dotrack") : null);

        var macEx = await Assert.ThrowsAsync<MirrorUpdateException>(() =>
            macUpdater.UpdateAsync(new MirrorSelfUpdateRequest { Version = "0.2.6", Force = true }, DataDir, ConfigDir, "rbprof"));
        Assert.Equal(MirrorErrorCodes.UpdateFailed, macEx.ErrorCode);
        Assert.Equal("fake-host-0.2.6", File.ReadAllText(Path.Combine(macV26, "dotrack")));
        Assert.Contains("\"0.2.6\"", File.ReadAllText(Path.Combine(macV26, "bundled-plugins", "dotrack-plugin-mirror", "dotrack-plugin.json")));
        Assert.Equal(originalPlist, File.ReadAllText(plistPath));
        Assert.False(Directory.Exists(macStaged));
        var macState = new UpdateStateStore().Read(DataDir);
        Assert.True(macState!.RolledBack);
        Assert.Equal("rolled_back", macState.Stage);

        // 3. macOS rollback itself fails (ln fails on rollback) -> records update_rollback_failed with rolledBack=false
        var macStaged2 = CreateFakeStagedBundle(Path.Combine(_tempRoot, "mac-ver-rbfail-stage"), "0.2.7", isWindows: false);
        var lnCalls = 0;
        var macFailRollbackRunner = new FakeProcessRunner(cmd =>
        {
            if (cmd.FileName == "ln")
            {
                lnCalls++;
                return lnCalls == 1
                    ? new ServiceProcessResult(0, string.Empty, string.Empty)
                    : new ServiceProcessResult(1, string.Empty, "ln rollback failed");
            }

            return cmd.FileName == "plutil"
                ? new ServiceProcessResult(1, string.Empty, "lint failed")
                : new ServiceProcessResult(0, string.Empty, string.Empty);
        });
        macBundleMgr.CheckResult = NewCheckResult("0.2.6", "0.2.7", "osx-arm64");
        macBundleMgr.StagedResult = NewStagedResult("0.2.7", "osx-arm64", macStaged2, isWindows: false);
        var macRbFailUpdater = CreateUpdater(
            macPlatform,
            macV26,
            macBundleMgr,
            macFailRollbackRunner,
            new FakeControlPlane(),
            symlinkProbe: p => string.Equals(p, macSymlink, StringComparison.Ordinal) ? Path.Combine(macV26, "dotrack") : null);

        var rbFailEx = await Assert.ThrowsAsync<MirrorUpdateException>(() =>
            macRbFailUpdater.UpdateAsync(new MirrorSelfUpdateRequest { Version = "0.2.7" }, DataDir, ConfigDir, "rbprof"));
        Assert.Equal(MirrorErrorCodes.UpdateRollbackFailed, rbFailEx.ErrorCode);
        var rbFailState = new UpdateStateStore().Read(DataDir);
        Assert.False(rbFailState!.RolledBack);
        Assert.Equal("failed", rbFailState.Stage);
        Assert.Equal(MirrorErrorCodes.UpdateRollbackFailed, rbFailState.ErrorCode);
    }

    [Fact]
    public async Task UpdateAsync_Linux_VersionedSymlink_UpdatesSystemdUnitAndReloadsDaemon_AndRollsBackOnReloadFailure()
    {
        var versionRoot = Path.Combine(_tempRoot, "linux-systemd-ver");
        var v26 = CreateFakeBundledInstall(Path.Combine(versionRoot, "dotrack-plugin-mirror-0.2.6-linux-x64"), "0.2.6", isWindows: false);
        var staged27 = CreateFakeStagedBundle(Path.Combine(_tempRoot, "linux-systemd-stage-27"), "0.2.7", isWindows: false);

        var symlinkPath = Path.Combine(HomeDir, ".local", "bin", "dotrack");
        var systemdDir = Path.Combine(HomeDir, ".config", "systemd", "user");
        Directory.CreateDirectory(systemdDir);
        var unitPath = Path.Combine(systemdDir, "dotrack-mirror-agent-default.service");
        var originalUnit = $"[Service]\nExecStart=\"{Path.Combine(v26, "dotrack")}\" --profile default mirror up\n";
        File.WriteAllText(unitPath, originalUnit);

        var platform = new FakePlatformProvider(ServicePlatformKind.Linux, HomeDir, Path.Combine(v26, "dotrack"));
        var runner = new FakeProcessRunner();
        var controlPlane = new FakeControlPlane { Status = AliveStatus(ControlPlaneSchema.HostingModeService, pid: 901) };
        var bundleMgr = new FakeBundleUpdateManager
        {
            CheckResult = NewCheckResult("0.2.6", "0.2.7", "linux-x64"),
            StagedResult = NewStagedResult("0.2.7", "linux-x64", staged27, isWindows: false),
        };
        var updater = CreateUpdater(
            platform,
            v26,
            bundleMgr,
            runner,
            controlPlane,
            symlinkProbe: p => string.Equals(p, symlinkPath, StringComparison.Ordinal) ? Path.Combine(v26, "dotrack") : null);

        var ok = await updater.UpdateAsync(new MirrorSelfUpdateRequest { Version = "0.2.7" }, DataDir, ConfigDir, "default");
        Assert.Equal("scheduled", ok.Status);
        Assert.False(Directory.Exists(staged27));
        var v27 = Path.Combine(versionRoot, "dotrack-plugin-mirror-0.2.7-linux-x64");
        Assert.Contains(Path.Combine(v27, "dotrack"), File.ReadAllText(unitPath), StringComparison.Ordinal);
        Assert.Contains(runner.Commands, c => c.FileName == "systemctl" && c.Args is ["--user", "daemon-reload"]);

        // Now simulate daemon-reload failure -> unit and symlink must roll back
        File.WriteAllText(unitPath, originalUnit);
        var staged28 = CreateFakeStagedBundle(Path.Combine(_tempRoot, "linux-systemd-stage-28"), "0.2.8", isWindows: false);
        var failReloadRunner = new FakeProcessRunner(cmd =>
            cmd.FileName == "systemctl" && cmd.Args is ["--user", "daemon-reload"]
                ? new ServiceProcessResult(1, string.Empty, "dbus error")
                : new ServiceProcessResult(0, string.Empty, string.Empty));
        bundleMgr.CheckResult = NewCheckResult("0.2.6", "0.2.8", "linux-x64");
        bundleMgr.StagedResult = NewStagedResult("0.2.8", "linux-x64", staged28, isWindows: false);
        var failUpdater = CreateUpdater(
            platform,
            v26,
            bundleMgr,
            failReloadRunner,
            controlPlane,
            symlinkProbe: p => string.Equals(p, symlinkPath, StringComparison.Ordinal) ? Path.Combine(v26, "dotrack") : null);

        var ex = await Assert.ThrowsAsync<MirrorUpdateException>(() =>
            failUpdater.UpdateAsync(new MirrorSelfUpdateRequest { Version = "0.2.8" }, DataDir, ConfigDir, "default"));
        Assert.Equal(MirrorErrorCodes.UpdateFailed, ex.ErrorCode);
        Assert.Equal(originalUnit, File.ReadAllText(unitPath));
        Assert.Equal(2, failReloadRunner.Commands.Count(c => c.FileName == "ln"));
        Assert.Equal(Path.Combine(v26, "dotrack"), failReloadRunner.Commands.Last(c => c.FileName == "ln").Args[1]);
        Assert.False(Directory.Exists(staged28));
    }

    private MirrorSelfUpdater CreateUpdater(
        IServicePlatformProvider platform,
        string appDir,
        IMirrorBundleUpdateManager bundleManager,
        IServiceProcessRunner processRunner,
        IAgentControlPlane controlPlane,
        Func<string, string?>? symlinkProbe = null,
        Func<DetachedUpdaterLaunchRequest, CancellationToken, Task>? detachedLauncher = null,
        Func<int>? pidProvider = null)
    {
        var inspector = new MirrorInstallInspector(platform, appDir, symlinkProbe: symlinkProbe, currentHostVersion: "0.0.3");
        var stateStore = new UpdateStateStore();
        var shortcutManager = new MirrorShortcutManager(platform);
        return new MirrorSelfUpdater(
            bundleManager,
            inspector,
            stateStore,
            processRunner,
            platform,
            controlPlane,
            shortcutManager,
            detachedLauncher ?? ((_, _) => Task.CompletedTask),
            pidProvider ?? (() => 4242));
    }

    private static string CreateFakeBundledInstall(string dir, string version, bool isWindows)
    {
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, "defaults"));
        var pluginDir = Path.Combine(dir, "bundled-plugins", "dotrack-plugin-mirror");
        Directory.CreateDirectory(pluginDir);
        File.WriteAllText(Path.Combine(dir, isWindows ? "dotrack.exe" : "dotrack"), $"fake-host-{version}");
        File.WriteAllText(Path.Combine(dir, "defaults", "config.json"), "{}");
        File.WriteAllText(Path.Combine(pluginDir, "dotrack-plugin.json"), $$"""{"id":"dotrack-plugin-mirror","version":"{{version}}"}""");
        return Path.GetFullPath(dir);
    }

    private static string CreateFakeStagedBundle(string dir, string version, bool isWindows) =>
        CreateFakeBundledInstall(dir, version, isWindows);

    private static MirrorUpdateCheckResult NewCheckResult(string current, string latest, string rid) =>
        new(current, latest, UpdateAvailable: !string.Equals(current, latest, StringComparison.Ordinal),
            rid, MirrorBundleUpdateManager.GetAssetFileName(latest, rid), "sha256hex",
            "github", $"https://example.invalid/{latest}", $"https://example.invalid/{latest}/checksums.txt",
            $"dotrack-plugin-mirror-v{latest}");

    private static MirrorStagedBundleResult NewStagedResult(string version, string rid, string extractedDir, bool isWindows) =>
        new(version, rid, MirrorUpdateSourceKind.GitHub,
            isWindows ? MirrorUpdateArchiveKind.Zip : MirrorUpdateArchiveKind.TarGz,
            Path.Combine(extractedDir, "archive"),
            MirrorBundleUpdateManager.GetAssetFileName(version, rid),
            "sha256hex", true,
            "https://example.invalid/archive",
            "https://example.invalid/checksums.txt",
            extractedDir,
            extractedDir,
            Path.Combine(extractedDir, isWindows ? "dotrack.exe" : "dotrack"),
            "0.0.4",
            version,
            PrecheckPassed: true,
            PrecheckWarnings: []);

    private static AgentControlPlaneStatus AliveStatus(string hostingMode, int pid) =>
        new()
        {
            IsAlive = true,
            RuntimeState = new AgentRuntimeState
            {
                Pid = pid,
                State = "connected",
                HostingMode = hostingMode,
            },
        };

    private sealed class FakePlatformProvider(ServicePlatformKind platform, string homeDir, string currentProcessPath)
        : IServicePlatformProvider
    {
        public ServicePlatformKind Platform { get; } = platform;
        public string UserHomeDirectory { get; } = homeDir;
        public string? XdgConfigHome => null;
        public string? LocalAppDataDirectory => null;
        public string? CurrentProcessPath { get; } = currentProcessPath;
        public string? DotrackHomeOverride => null;
        public string? WindowsUserId => "TEST\\User";
    }

    private sealed class FakeProcessRunner(Func<(string FileName, IReadOnlyList<string> Args), ServiceProcessResult>? handler = null)
        : IServiceProcessRunner
    {
        public List<(string FileName, IReadOnlyList<string> Args)> Commands { get; } = [];

        public Task<ServiceProcessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default)
        {
            Commands.Add((fileName, arguments));
            var result = handler?.Invoke((fileName, arguments)) ?? new ServiceProcessResult(0, string.Empty, string.Empty);
            return Task.FromResult(result);
        }
    }

    private sealed class FakeControlPlane : IAgentControlPlane
    {
        public AgentControlPlaneStatus Status { get; set; } = new() { IsAlive = false };
        public bool StopAgentCalled { get; private set; }

        public AgentControlPlaneStatus GetStatus(string dataDirectory, DateTimeOffset? now = null) => Status;

        public IssuedJoinTokenResult IssueJoinToken(string dataDirectory, string agentId, string relayUrl, int ttlSeconds, int maxUses, string? label = null, string? agentFingerprint = null) =>
            throw new NotSupportedException();

        public AgentControlActionResult DisconnectSession(string dataDirectory, uint streamId) =>
            throw new NotSupportedException();

        public AgentControlActionResult DisconnectDevice(string dataDirectory, string deviceOrGrantId, bool revoke = false) =>
            throw new NotSupportedException();

        public AgentControlActionResult StopAgent(string dataDirectory)
        {
            StopAgentCalled = true;
            return new AgentControlActionResult { Ok = true, Action = ControlPlaneSchema.ActionStopAgent, AgentWasAlive = Status.IsAlive };
        }
    }

    private sealed class FakeBundleUpdateManager : IMirrorBundleUpdateManager
    {
        public MirrorUpdateCheckResult? CheckResult { get; set; }
        public MirrorStagedBundleResult? StagedResult { get; set; }

        public Task<MirrorUpdateCheckResult> CheckForUpdateAsync(MirrorUpdateCheckRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(CheckResult ?? throw new InvalidOperationException("CheckResult not configured."));

        public Task<MirrorStagedBundleResult> StageAndVerifyAsync(MirrorBundleStageRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(StagedResult ?? throw new InvalidOperationException("StagedResult not configured."));
    }
}
