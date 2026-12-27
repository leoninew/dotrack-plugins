using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security;
using System.Text;
using Dotrack.Plugin.Mirror.ControlPlane;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Service;
using Dotrack.Plugin.Mirror.Shortcuts;
using Dotrack.Plugin.Mirror.Templates;

namespace Dotrack.Plugin.Mirror.Update;

/// <summary>
/// Parameters for launching a detached POSIX shell script outside the current process tree.
/// </summary>
public sealed record DetachedUpdaterLaunchRequest(
    ServicePlatformKind Platform,
    string ScriptPath,
    string LogFilePath,
    string? WorkingDirectory);

/// <summary>
/// Executes local <c>dotrack-plugin-mirror</c> self-updates across Windows, macOS, and Linux,
/// covering both <c>[bundled]</c> portable archives (Route A) and <c>[enabled]</c> user plugins (Route B).
/// </summary>
public interface IMirrorSelfUpdater
{
    /// <summary>
    /// Inspects the local installation, verifies and prechecks the target update,
    /// and performs or schedules the swap and optional restart.
    /// </summary>
    Task<MirrorSelfUpdateResult> UpdateAsync(
        MirrorSelfUpdateRequest request,
        string dataDirectory,
        string configDirectory,
        string? profileName = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default implementation of <see cref="IMirrorSelfUpdater"/>.
/// </summary>
public sealed class MirrorSelfUpdater : IMirrorSelfUpdater
{
    private const int DefaultMacOsRetainedVersions = 2;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly IMirrorBundleUpdateManager _bundleUpdateManager;
    private readonly MirrorInstallInspector _installInspector;
    private readonly UpdateStateStore _stateStore;
    private readonly IServiceProcessRunner _processRunner;
    private readonly IServicePlatformProvider _platformProvider;
    private readonly IAgentControlPlane _agentControlPlane;
    private readonly MirrorShortcutManager _shortcutManager;
    private readonly Func<DetachedUpdaterLaunchRequest, CancellationToken, Task> _detachedUpdaterLauncher;
    private readonly Func<int> _currentPidProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorSelfUpdater"/> class.
    /// </summary>
    public MirrorSelfUpdater(
        IMirrorBundleUpdateManager bundleUpdateManager,
        MirrorInstallInspector installInspector,
        UpdateStateStore stateStore,
        IServiceProcessRunner processRunner,
        IServicePlatformProvider platformProvider,
        IAgentControlPlane agentControlPlane,
        MirrorShortcutManager shortcutManager)
        : this(
            bundleUpdateManager,
            installInspector,
            stateStore,
            processRunner,
            platformProvider,
            agentControlPlane,
            shortcutManager,
            detachedUpdaterLauncher: null,
            currentPidProvider: null)
    {
    }

    internal MirrorSelfUpdater(
        IMirrorBundleUpdateManager bundleUpdateManager,
        MirrorInstallInspector installInspector,
        UpdateStateStore stateStore,
        IServiceProcessRunner processRunner,
        IServicePlatformProvider platformProvider,
        IAgentControlPlane agentControlPlane,
        MirrorShortcutManager shortcutManager,
        Func<DetachedUpdaterLaunchRequest, CancellationToken, Task>? detachedUpdaterLauncher,
        Func<int>? currentPidProvider = null)
    {
        _bundleUpdateManager = bundleUpdateManager ?? throw new ArgumentNullException(nameof(bundleUpdateManager));
        _installInspector = installInspector ?? throw new ArgumentNullException(nameof(installInspector));
        _stateStore = stateStore ?? throw new ArgumentNullException(nameof(stateStore));
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _platformProvider = platformProvider ?? throw new ArgumentNullException(nameof(platformProvider));
        _agentControlPlane = agentControlPlane ?? throw new ArgumentNullException(nameof(agentControlPlane));
        _shortcutManager = shortcutManager ?? throw new ArgumentNullException(nameof(shortcutManager));
        _detachedUpdaterLauncher = detachedUpdaterLauncher ?? LaunchDetachedPosixScriptAsync;
        _currentPidProvider = currentPidProvider ?? (() => Environment.ProcessId);
    }

    /// <inheritdoc />
    public async Task<MirrorSelfUpdateResult> UpdateAsync(
        MirrorSelfUpdateRequest request,
        string dataDirectory,
        string configDirectory,
        string? profileName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(configDirectory);

        var install = _installInspector.Inspect(dataDirectory, configDirectory);
        var warnings = new List<string>(install.Warnings);

        // Guard 1: refuse to silently overwrite locally [linked] development plugins.
        if (install.ShadowKind == MirrorPluginShadowKind.Linked)
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.LinkedPluginBlocked,
                $"Plugin '{MirrorUpdateConstants.PluginPackageId}' is locally [linked] at '{install.ShadowPluginPath ?? "(unknown)"}'. Unlink it or update the linked checkout manually.");
        }

        var controlStatus = _agentControlPlane.GetStatus(dataDirectory);
        var runtimeMode = DetectRuntimeMode(controlStatus);
        var serviceSpec = new AgentServiceManager(_processRunner, _platformProvider, _agentControlPlane)
            .ResolveSpec(dataDirectory, profileName, install.HostBinaryPath);

        // Guard 2: refuse to kill an unmanaged foreground agent unless explicitly permitted.
        if (runtimeMode == LocalAgentRuntimeMode.ForegroundRunning && !request.AllowForegroundStop)
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.ForegroundAgentRunning,
                "A foreground unmanaged mirror agent is currently running. Stop it first or pass --allow-foreground-stop to proceed (no background service will be started automatically).");
        }

        var isOffline = !string.IsNullOrWhiteSpace(request.ArchivePath);
        var offlineKind = isOffline ? MirrorBundleUpdateManager.DetectArchiveKind(request.ArchivePath!) : (MirrorUpdateArchiveKind?)null;
        var rid = ResolvePlatformRid(_platformProvider.Platform);

        // Guard 3: Route B (installed_plugin) offline updates must be .nupkg.
        if (install.InstallKind == MirrorInstallKind.InstalledPlugin &&
            isOffline &&
            offlineKind != MirrorUpdateArchiveKind.Nupkg)
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.ArchiveInvalid,
                $"Route B (installed_plugin) offline updates require a .nupkg package, got '{request.ArchivePath}'.");
        }

        var updateId = $"{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..8]}";
        var stateFilePath = UpdateStateStore.ResolveStateFilePath(dataDirectory);
        var logFilePath = UpdateStateStore.ResolveLogFilePath(dataDirectory, updateId);

        // Online pre-check for same-version short-circuit (zero writes, zero restarts).
        MirrorUpdateCheckResult? checkResult = null;
        if (!isOffline && install.InstallKind != MirrorInstallKind.InstalledPlugin)
        {
            checkResult = await _bundleUpdateManager.CheckForUpdateAsync(new MirrorUpdateCheckRequest
            {
                Version = request.Version,
                Source = request.Source,
                RidOverride = rid,
                CurrentVersion = install.PluginVersion,
                AllowInsecureHttp = request.AllowInsecureHttp,
            }, cancellationToken).ConfigureAwait(false);

            if (checkResult.Warnings is { Count: > 0 })
            {
                warnings.AddRange(checkResult.Warnings);
            }

            if (!request.Force && !checkResult.UpdateAvailable)
            {
                return new MirrorSelfUpdateResult(
                    UpdateId: updateId,
                    Status: "up_to_date",
                    InstallKind: install.InstallKind.ToWireName(),
                    FromVersion: install.PluginVersion,
                    ToVersion: checkResult.LatestVersion,
                    Changed: false,
                    ScheduledDetached: false,
                    RestartTriggered: false,
                    RolledBack: false,
                    HostBinaryPath: install.HostBinaryPath,
                    SymlinkPath: install.SymlinkPath,
                    StateFilePath: stateFilePath,
                    LogFilePath: null,
                    HostUpgradeHint: null,
                    Message: $"dotrack-plugin-mirror is already at version {checkResult.LatestVersion}.",
                    Warnings: warnings);
            }
        }

        // Route B delegation OR offline .nupkg applied on Route A.
        if (install.InstallKind == MirrorInstallKind.InstalledPlugin ||
            (isOffline && offlineKind == MirrorUpdateArchiveKind.Nupkg))
        {
            return await ExecutePluginDelegatedUpdateAsync(
                request,
                install,
                runtimeMode,
                controlStatus,
                serviceSpec,
                updateId,
                stateFilePath,
                logFilePath,
                dataDirectory,
                rid,
                warnings,
                cancellationToken).ConfigureAwait(false);
        }

        // Route A: download/verify/extract/precheck self-contained bundle.
        var stagingRoot = Path.Combine(dataDirectory, "mirror", "update", "staging");
        var staged = await _bundleUpdateManager.StageAndVerifyAsync(new MirrorBundleStageRequest
        {
            StagingRootDirectory = stagingRoot,
            Version = checkResult?.LatestVersion ?? request.Version,
            Source = request.Source,
            ArchivePath = request.ArchivePath,
            ExpectedSha256 = request.ExpectedSha256,
            RidOverride = rid,
            AllowInsecureHttp = request.AllowInsecureHttp,
        }, cancellationToken).ConfigureAwait(false);

        warnings.AddRange(staged.PrecheckWarnings);

        // Local offline bundle same-version short-circuit.
        if (isOffline && !request.Force && VersionsEqual(install.PluginVersion, staged.Version))
        {
            TryDeleteDirectoryBestEffort(staged.StagingDirectory);
            return new MirrorSelfUpdateResult(
                UpdateId: updateId,
                Status: "up_to_date",
                InstallKind: install.InstallKind.ToWireName(),
                FromVersion: install.PluginVersion,
                ToVersion: staged.Version,
                Changed: false,
                ScheduledDetached: false,
                RestartTriggered: false,
                RolledBack: false,
                HostBinaryPath: install.HostBinaryPath,
                SymlinkPath: install.SymlinkPath,
                StateFilePath: stateFilePath,
                LogFilePath: null,
                HostUpgradeHint: null,
                Message: $"dotrack-plugin-mirror is already at version {staged.Version}.",
                Warnings: warnings);
        }

        var startedAt = DateTimeOffset.UtcNow;
        _stateStore.Save(dataDirectory, new MirrorUpdateStateRecord
        {
            UpdateId = updateId,
            FromHostVersion = install.HostVersion,
            FromVersion = install.PluginVersion,
            ToHostVersion = staged.PrecheckHostVersion,
            ToVersion = staged.Version,
            InstallKind = install.InstallKind.ToWireName(),
            Stage = MirrorUpdateStage.Prechecked.ToWireName(),
            LogFilePath = logFilePath,
            StartedAtUtc = startedAt,
        });

        return _platformProvider.Platform switch
        {
            ServicePlatformKind.Windows => await ExecuteWindowsBundleUpdateAsync(
                request,
                install,
                staged,
                runtimeMode,
                serviceSpec,
                updateId,
                stateFilePath,
                logFilePath,
                dataDirectory,
                startedAt,
                warnings,
                cancellationToken).ConfigureAwait(false),

            ServicePlatformKind.MacOS => await ExecuteMacOsBundleUpdateAsync(
                request,
                install,
                staged,
                runtimeMode,
                controlStatus,
                serviceSpec,
                updateId,
                stateFilePath,
                logFilePath,
                dataDirectory,
                startedAt,
                warnings,
                cancellationToken).ConfigureAwait(false),

            _ => await ExecuteLinuxBundleUpdateAsync(
                request,
                install,
                staged,
                runtimeMode,
                controlStatus,
                serviceSpec,
                updateId,
                stateFilePath,
                logFilePath,
                dataDirectory,
                startedAt,
                warnings,
                cancellationToken).ConfigureAwait(false),
        };
    }

    private async Task<MirrorSelfUpdateResult> ExecutePluginDelegatedUpdateAsync(
        MirrorSelfUpdateRequest request,
        MirrorInstallInfo install,
        LocalAgentRuntimeMode runtimeMode,
        AgentControlPlaneStatus controlStatus,
        AgentServiceSpec serviceSpec,
        string updateId,
        string stateFilePath,
        string logFilePath,
        string dataDirectory,
        string rid,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        string? targetVersion = null;
        string? resolvedArchivePath = null;
        string? stagedNupkgDirectory = null;
        var isOffline = !string.IsNullOrWhiteSpace(request.ArchivePath);

        try
        {
            if (isOffline)
            {
                var stagingRoot = Path.Combine(dataDirectory, "mirror", "update", "staging");
                var stagedNupkg = await _bundleUpdateManager.StageAndVerifyAsync(new MirrorBundleStageRequest
                {
                    StagingRootDirectory = stagingRoot,
                    Version = request.Version,
                    ArchivePath = request.ArchivePath,
                    ExpectedSha256 = request.ExpectedSha256,
                    RidOverride = rid,
                }, cancellationToken).ConfigureAwait(false);

                stagedNupkgDirectory = stagedNupkg.StagingDirectory;
                targetVersion = stagedNupkg.Version;
                resolvedArchivePath = stagedNupkg.ArchivePath;

                if (!request.Force && VersionsEqual(install.PluginVersion, targetVersion))
                {
                    return new MirrorSelfUpdateResult(
                        UpdateId: updateId,
                        Status: "up_to_date",
                        InstallKind: install.InstallKind.ToWireName(),
                        FromVersion: install.PluginVersion,
                        ToVersion: targetVersion,
                        Changed: false,
                        ScheduledDetached: false,
                        RestartTriggered: false,
                        RolledBack: false,
                        HostBinaryPath: install.HostBinaryPath,
                        SymlinkPath: install.SymlinkPath,
                        StateFilePath: stateFilePath,
                        LogFilePath: null,
                        HostUpgradeHint: null,
                        Message: $"dotrack-plugin-mirror is already at version {targetVersion}.",
                        Warnings: warnings);
                }
            }
            else if (!string.IsNullOrWhiteSpace(request.Version) &&
                     !string.Equals(request.Version.Trim(), MirrorUpdateConstants.LatestVersionKeyword, StringComparison.OrdinalIgnoreCase))
            {
                targetVersion = MirrorBundleUpdateManager.NormalizeExplicitVersion(request.Version);
                if (!request.Force && VersionsEqual(install.PluginVersion, targetVersion))
                {
                    return new MirrorSelfUpdateResult(
                        UpdateId: updateId,
                        Status: "up_to_date",
                        InstallKind: install.InstallKind.ToWireName(),
                        FromVersion: install.PluginVersion,
                        ToVersion: targetVersion,
                        Changed: false,
                        ScheduledDetached: false,
                        RestartTriggered: false,
                        RolledBack: false,
                        HostBinaryPath: install.HostBinaryPath,
                        SymlinkPath: install.SymlinkPath,
                        StateFilePath: stateFilePath,
                        LogFilePath: null,
                        HostUpgradeHint: null,
                        Message: $"dotrack-plugin-mirror is already at version {targetVersion}.",
                        Warnings: warnings);
                }
            }

            var startedAt = DateTimeOffset.UtcNow;

            if (runtimeMode == LocalAgentRuntimeMode.ForegroundRunning && request.AllowForegroundStop)
            {
                _ = _agentControlPlane.StopAgent(dataDirectory);
            }

            _stateStore.Save(dataDirectory, new MirrorUpdateStateRecord
            {
                UpdateId = updateId,
                FromHostVersion = install.HostVersion,
                FromVersion = install.PluginVersion,
                ToVersion = targetVersion ?? request.Version,
                InstallKind = install.InstallKind.ToWireName(),
                Stage = MirrorUpdateStage.Swapping.ToWireName(),
                LogFilePath = logFilePath,
                StartedAtUtc = startedAt,
            });

            List<string> args;
            if (isOffline)
            {
                args = ["plugin", "install", resolvedArchivePath!];
            }
            else
            {
                args = ["plugin", "upgrade", MirrorUpdateConstants.PluginPackageId];
                if (targetVersion is not null)
                {
                    args.Add("--version");
                    args.Add(targetVersion);
                }
            }

            var result = await _processRunner
                .RunAsync(install.HostBinaryPath, args, cancellationToken)
                .ConfigureAwait(false);

            if (result.ExitCode != 0)
            {
                var errMsg = $"Plugin update command '{string.Join(' ', args)}' failed (exit {result.ExitCode}): {FormatProcessFailure(result)}";
                _stateStore.Save(dataDirectory, new MirrorUpdateStateRecord
                {
                    UpdateId = updateId,
                    FromHostVersion = install.HostVersion,
                    FromVersion = install.PluginVersion,
                    ToVersion = targetVersion ?? request.Version,
                    InstallKind = install.InstallKind.ToWireName(),
                    Stage = MirrorUpdateStage.Failed.ToWireName(),
                    ErrorCode = MirrorErrorCodes.UpdateFailed,
                    ErrorMessage = errMsg,
                    LogFilePath = logFilePath,
                    StartedAtUtc = startedAt,
                    CompletedAtUtc = DateTimeOffset.UtcNow,
                });
                throw new MirrorUpdateException(MirrorErrorCodes.UpdateFailed, errMsg);
            }

            var restartTriggered = false;
            var scheduledDetached = false;
            if ((runtimeMode == LocalAgentRuntimeMode.ServiceRunning || runtimeMode == LocalAgentRuntimeMode.DetachedRunning) &&
                !request.NoRestart)
            {
                if (runtimeMode == LocalAgentRuntimeMode.DetachedRunning &&
                    _platformProvider.Platform != ServicePlatformKind.Windows)
                {
                    var scriptPath = Path.Combine(dataDirectory, "mirror", "update", $"restart-{updateId}.sh");
                    Directory.CreateDirectory(Path.GetDirectoryName(scriptPath)!);
                    Directory.CreateDirectory(Path.GetDirectoryName(logFilePath)!);
                    var restartScript = RenderUnixDetachedRestartScript(
                        install.HostBinaryPath,
                        serviceSpec.Profile,
                        controlStatus.RuntimeState?.Pid,
                        logFilePath,
                        scriptPath,
                        stateFilePath,
                        _platformProvider.DotrackHomeOverride);
                    WritePosixScript(scriptPath, restartScript);

                    _stateStore.Save(dataDirectory, new MirrorUpdateStateRecord
                    {
                        UpdateId = updateId,
                        FromHostVersion = install.HostVersion,
                        FromVersion = install.PluginVersion,
                        ToVersion = targetVersion ?? request.Version,
                        InstallKind = install.InstallKind.ToWireName(),
                        Stage = MirrorUpdateStage.Restarting.ToWireName(),
                        LogFilePath = logFilePath,
                        StartedAtUtc = startedAt,
                    });

                    await _detachedUpdaterLauncher(
                        new DetachedUpdaterLaunchRequest(_platformProvider.Platform, scriptPath, logFilePath, install.AppDirectory),
                        cancellationToken).ConfigureAwait(false);
                    restartTriggered = true;
                    scheduledDetached = true;
                }
                else if (runtimeMode == LocalAgentRuntimeMode.ServiceRunning)
                {
                    _stateStore.Save(dataDirectory, new MirrorUpdateStateRecord
                    {
                        UpdateId = updateId,
                        FromHostVersion = install.HostVersion,
                        FromVersion = install.PluginVersion,
                        ToVersion = targetVersion ?? request.Version,
                        InstallKind = install.InstallKind.ToWireName(),
                        Stage = MirrorUpdateStage.Restarting.ToWireName(),
                        LogFilePath = logFilePath,
                        StartedAtUtc = startedAt,
                    });

                    await ScheduleDetachedServiceRestartAsync(
                        install,
                        controlStatus,
                        serviceSpec,
                        updateId,
                        targetVersion ?? request.Version,
                        stateFilePath,
                        logFilePath,
                        dataDirectory,
                        startedAt,
                        cancellationToken).ConfigureAwait(false);
                    restartTriggered = true;
                    scheduledDetached = true;
                }
            }

            var hostHint = install.InstallKind == MirrorInstallKind.InstalledPlugin
                ? "To upgrade the standalone Dotrack host itself, run 'dotnet tool update -g Dotrack.Host' or install the latest release binary manually."
                : null;

            if (!scheduledDetached)
            {
                _stateStore.Save(dataDirectory, new MirrorUpdateStateRecord
                {
                    UpdateId = updateId,
                    FromHostVersion = install.HostVersion,
                    FromVersion = install.PluginVersion,
                    ToVersion = targetVersion ?? request.Version,
                    InstallKind = install.InstallKind.ToWireName(),
                    Stage = MirrorUpdateStage.Completed.ToWireName(),
                    LogFilePath = logFilePath,
                    StartedAtUtc = startedAt,
                    CompletedAtUtc = DateTimeOffset.UtcNow,
                });
            }

            return new MirrorSelfUpdateResult(
                UpdateId: updateId,
                Status: "delegated",
                InstallKind: install.InstallKind.ToWireName(),
                FromVersion: install.PluginVersion,
                ToVersion: targetVersion ?? request.Version,
                Changed: true,
                ScheduledDetached: scheduledDetached,
                RestartTriggered: restartTriggered,
                RolledBack: false,
                HostBinaryPath: install.HostBinaryPath,
                SymlinkPath: install.SymlinkPath,
                StateFilePath: stateFilePath,
                LogFilePath: logFilePath,
                HostUpgradeHint: hostHint,
                Message: scheduledDetached
                    ? $"Delegated plugin update via '{string.Join(' ', args)}' and scheduled detached service restart."
                    : $"Delegated plugin update via '{string.Join(' ', args)}'.",
                Warnings: warnings);
        }
        finally
        {
            TryDeleteDirectoryBestEffort(stagedNupkgDirectory);
        }
    }

    private async Task<MirrorSelfUpdateResult> ExecuteWindowsBundleUpdateAsync(
        MirrorSelfUpdateRequest request,
        MirrorInstallInfo install,
        MirrorStagedBundleResult staged,
        LocalAgentRuntimeMode runtimeMode,
        AgentServiceSpec serviceSpec,
        string updateId,
        string stateFilePath,
        string logFilePath,
        string dataDirectory,
        DateTimeOffset startedAt,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        if (runtimeMode == LocalAgentRuntimeMode.ForegroundRunning && request.AllowForegroundStop)
        {
            _ = _agentControlPlane.StopAgent(dataDirectory);
        }

        var updateWorkDir = Path.Combine(dataDirectory, "mirror", "update");
        var backupDir = Path.Combine(updateWorkDir, "backups", updateId);
        var scriptPath = Path.Combine(updateWorkDir, $"update-{updateId}.ps1");
        var xmlPath = Path.Combine(updateWorkDir, $"task-update-{updateId}.xml");
        var tempTaskName = $"DotrackMirrorSelfUpdate-{updateId}";
        var shouldRestartService = runtimeMode == LocalAgentRuntimeMode.ServiceRunning && !request.NoRestart;
        var callerPid = _currentPidProvider();

        Directory.CreateDirectory(updateWorkDir);
        Directory.CreateDirectory(Path.GetDirectoryName(logFilePath)!);

        var scriptContent = RenderWindowsUpdaterScript(new WindowsUpdaterScriptModel(
            UpdateId: updateId,
            TempTaskName: tempTaskName,
            ScriptPath: scriptPath,
            XmlPath: xmlPath,
            LogFilePath: logFilePath,
            StateFilePath: stateFilePath,
            InstallKind: install.InstallKind.ToWireName(),
            FromHostVersion: install.HostVersion,
            FromVersion: install.PluginVersion,
            ToHostVersion: staged.PrecheckHostVersion,
            ToVersion: staged.Version,
            AppDirectory: install.AppDirectory,
            HostBinaryPath: install.HostBinaryPath,
            StagedBundleDirectory: staged.ExtractedDirectory!,
            StagingDirectory: staged.StagingDirectory,
            BackupDirectory: backupDir,
            ServiceName: serviceSpec.ServiceName,
            StopService: runtimeMode == LocalAgentRuntimeMode.ServiceRunning,
            RestartService: shouldRestartService,
            CallerPid: callerPid,
            DotrackHomeOverride: _platformProvider.DotrackHomeOverride,
            StartedAtUtc: startedAt));

        var taskXml = RenderWindowsUpdaterTaskXml(
            updateId,
            scriptPath,
            _platformProvider.WindowsUserId);

        File.WriteAllText(scriptPath, scriptContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        File.WriteAllText(xmlPath, taskXml, Encoding.Unicode);

        var createResult = await _processRunner
            .RunAsync("schtasks", ["/Create", "/F", "/TN", tempTaskName, "/XML", xmlPath], cancellationToken)
            .ConfigureAwait(false);

        if (createResult.ExitCode != 0)
        {
            var errMsg = $"Failed to create temporary Windows updater task '{tempTaskName}': {FormatProcessFailure(createResult)}";
            SaveFailedState(dataDirectory, updateId, install, staged.PrecheckHostVersion, staged.Version, logFilePath, startedAt, MirrorErrorCodes.UpdateFailed, errMsg);
            throw new MirrorUpdateException(MirrorErrorCodes.UpdateFailed, errMsg);
        }

        var runResult = await _processRunner
            .RunAsync("schtasks", ["/Run", "/TN", tempTaskName], cancellationToken)
            .ConfigureAwait(false);

        if (runResult.ExitCode != 0)
        {
            _ = await _processRunner.RunAsync("schtasks", ["/Delete", "/F", "/TN", tempTaskName], cancellationToken).ConfigureAwait(false);
            var errMsg = $"Failed to trigger temporary Windows updater task '{tempTaskName}': {FormatProcessFailure(runResult)}";
            SaveFailedState(dataDirectory, updateId, install, staged.PrecheckHostVersion, staged.Version, logFilePath, startedAt, MirrorErrorCodes.UpdateFailed, errMsg);
            throw new MirrorUpdateException(MirrorErrorCodes.UpdateFailed, errMsg);
        }

        return new MirrorSelfUpdateResult(
            UpdateId: updateId,
            Status: "scheduled",
            InstallKind: install.InstallKind.ToWireName(),
            FromVersion: install.PluginVersion,
            ToVersion: staged.Version,
            Changed: true,
            ScheduledDetached: true,
            RestartTriggered: shouldRestartService,
            RolledBack: false,
            HostBinaryPath: install.HostBinaryPath,
            SymlinkPath: install.SymlinkPath,
            StateFilePath: stateFilePath,
            LogFilePath: logFilePath,
            HostUpgradeHint: null,
            Message: $"Scheduled detached Windows self-update task '{tempTaskName}'. Monitor '{logFilePath}' and '{stateFilePath}'.",
            Warnings: warnings);
    }

    private async Task<MirrorSelfUpdateResult> ExecuteMacOsBundleUpdateAsync(
        MirrorSelfUpdateRequest request,
        MirrorInstallInfo install,
        MirrorStagedBundleResult staged,
        LocalAgentRuntimeMode runtimeMode,
        AgentControlPlaneStatus controlStatus,
        AgentServiceSpec serviceSpec,
        string updateId,
        string stateFilePath,
        string logFilePath,
        string dataDirectory,
        DateTimeOffset startedAt,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        if (runtimeMode == LocalAgentRuntimeMode.ForegroundRunning && request.AllowForegroundStop)
        {
            _ = _agentControlPlane.StopAgent(dataDirectory);
        }

        var backupDir = Path.Combine(dataDirectory, "mirror", "update", "backups", updateId);
        var isVersioned = install.InstallKind == MirrorInstallKind.BundledVersionedSymlink;
        var targetAppDir = isVersioned
            ? Path.Combine(
                install.VersionRootDirectory ?? Path.GetDirectoryName(install.AppDirectory)!,
                $"{MirrorUpdateConstants.ArchivePrefix}{staged.Version}-{staged.Rid}")
            : install.AppDirectory;
        var targetHostBinary = Path.Combine(targetAppDir, "dotrack");

        string? inPlaceRollbackTargetDir = null;
        var symlinkModified = false;
        string? plistBackupPath = null;
        var plistModified = false;

        _stateStore.Save(dataDirectory, new MirrorUpdateStateRecord
        {
            UpdateId = updateId,
            FromHostVersion = install.HostVersion,
            FromVersion = install.PluginVersion,
            ToHostVersion = staged.PrecheckHostVersion,
            ToVersion = staged.Version,
            InstallKind = install.InstallKind.ToWireName(),
            Stage = MirrorUpdateStage.Swapping.ToWireName(),
            LogFilePath = logFilePath,
            BackupDirectory = backupDir,
            StartedAtUtc = startedAt,
        });

        try
        {
            try
            {
                if (isVersioned)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(targetAppDir)!);
                    var sameTargetDir = PathsEqual(targetAppDir, install.AppDirectory);
                    if (sameTargetDir || Directory.Exists(targetAppDir))
                    {
                        if (Directory.Exists(targetAppDir))
                        {
                            BackupDirectoryTree(targetAppDir, backupDir);
                            inPlaceRollbackTargetDir = targetAppDir;
                            ReplaceBundleContentsInPlace(staged.ExtractedDirectory!, targetAppDir, updateId);
                        }
                        else
                        {
                            CopyDirectoryRecursive(staged.ExtractedDirectory!, targetAppDir);
                        }
                    }
                    else
                    {
                        CopyDirectoryRecursive(staged.ExtractedDirectory!, targetAppDir);
                    }

                    EnsureUnixExecutable(targetHostBinary);
                    _ = await _processRunner
                        .RunAsync("xattr", ["-dr", "com.apple.quarantine", targetAppDir], cancellationToken)
                        .ConfigureAwait(false);

                    if (!string.IsNullOrWhiteSpace(install.SymlinkPath))
                    {
                        var linkResult = await _processRunner
                            .RunAsync("ln", ["-sfn", targetHostBinary, install.SymlinkPath], cancellationToken)
                            .ConfigureAwait(false);
                        if (linkResult.ExitCode != 0)
                        {
                            throw new IOException($"Failed to update symlink '{install.SymlinkPath}': {FormatProcessFailure(linkResult)}");
                        }

                        symlinkModified = true;
                    }

                    RefreshManagedShortcutsIfNeeded(install, targetHostBinary, warnings);

                    if (File.Exists(serviceSpec.DefinitionPath))
                    {
                        plistBackupPath = Path.Combine(backupDir, Path.GetFileName(serviceSpec.DefinitionPath));
                        Directory.CreateDirectory(backupDir);
                        File.Copy(serviceSpec.DefinitionPath, plistBackupPath, overwrite: true);
                        plistModified = UpdateServiceDefinitionPathsIfNeeded(
                            serviceSpec.DefinitionPath,
                            install.HostBinaryPath,
                            install.AppDirectory,
                            targetHostBinary,
                            targetAppDir);

                        var lintResult = await _processRunner
                            .RunAsync("plutil", ["-lint", serviceSpec.DefinitionPath], cancellationToken)
                            .ConfigureAwait(false);
                        if (lintResult.ExitCode != 0)
                        {
                            throw new IOException($"LaunchAgent plist validation failed ('plutil -lint'): {FormatProcessFailure(lintResult)}");
                        }
                    }

                    if (request.Prune)
                    {
                        PruneOldVersionedDirectories(
                            install.VersionRootDirectory ?? Path.GetDirectoryName(install.AppDirectory)!,
                            keepDirectories: [targetAppDir, install.AppDirectory],
                            DefaultMacOsRetainedVersions);
                    }
                }
                else
                {
                    BackupBundleEntries(install.AppDirectory, "dotrack", backupDir);
                    inPlaceRollbackTargetDir = install.AppDirectory;
                    SwapBundleInPlace(staged.ExtractedDirectory!, install.AppDirectory, "dotrack", updateId);
                    EnsureUnixExecutable(targetHostBinary);

                    _ = await _processRunner
                        .RunAsync("xattr", ["-dr", "com.apple.quarantine", install.AppDirectory], cancellationToken)
                        .ConfigureAwait(false);

                    if (File.Exists(serviceSpec.DefinitionPath))
                    {
                        var lintResult = await _processRunner
                            .RunAsync("plutil", ["-lint", serviceSpec.DefinitionPath], cancellationToken)
                            .ConfigureAwait(false);
                        if (lintResult.ExitCode != 0)
                        {
                            warnings.Add($"LaunchAgent plist lint reported an issue: {FormatProcessFailure(lintResult)}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                var rollbackError = await TryRollbackMacOsAsync(
                    inPlaceRollbackTargetDir,
                    symlinkModified,
                    install,
                    backupDir,
                    plistBackupPath,
                    plistModified,
                    serviceSpec.DefinitionPath,
                    cancellationToken).ConfigureAwait(false);

                if (rollbackError is not null)
                {
                    var failMsg = $"macOS self-update failed ({ex.Message}) and rollback also failed ({rollbackError}).";
                    _stateStore.Save(dataDirectory, new MirrorUpdateStateRecord
                    {
                        UpdateId = updateId,
                        FromHostVersion = install.HostVersion,
                        FromVersion = install.PluginVersion,
                        ToHostVersion = staged.PrecheckHostVersion,
                        ToVersion = staged.Version,
                        InstallKind = install.InstallKind.ToWireName(),
                        Stage = MirrorUpdateStage.Failed.ToWireName(),
                        RolledBack = false,
                        ErrorCode = MirrorErrorCodes.UpdateRollbackFailed,
                        ErrorMessage = failMsg,
                        LogFilePath = logFilePath,
                        BackupDirectory = backupDir,
                        StartedAtUtc = startedAt,
                        CompletedAtUtc = DateTimeOffset.UtcNow,
                    });
                    throw new MirrorUpdateException(MirrorErrorCodes.UpdateRollbackFailed, failMsg, innerException: ex);
                }

                var msg = $"macOS self-update swap failed and was rolled back: {ex.Message}";
                _stateStore.Save(dataDirectory, new MirrorUpdateStateRecord
                {
                    UpdateId = updateId,
                    FromHostVersion = install.HostVersion,
                    FromVersion = install.PluginVersion,
                    ToHostVersion = staged.PrecheckHostVersion,
                    ToVersion = staged.Version,
                    InstallKind = install.InstallKind.ToWireName(),
                    Stage = MirrorUpdateStage.RolledBack.ToWireName(),
                    RolledBack = true,
                    ErrorCode = MirrorErrorCodes.UpdateFailed,
                    ErrorMessage = msg,
                    LogFilePath = logFilePath,
                    BackupDirectory = backupDir,
                    StartedAtUtc = startedAt,
                    CompletedAtUtc = DateTimeOffset.UtcNow,
                });
                throw new MirrorUpdateException(MirrorErrorCodes.UpdateFailed, msg, innerException: ex);
            }
        }
        finally
        {
            TryDeleteDirectoryBestEffort(staged.StagingDirectory);
        }

        if ((runtimeMode == LocalAgentRuntimeMode.ServiceRunning || runtimeMode == LocalAgentRuntimeMode.DetachedRunning) &&
            !request.NoRestart)
        {
            var scriptPath = Path.Combine(dataDirectory, "mirror", "update", $"restart-{updateId}.sh");
            Directory.CreateDirectory(Path.GetDirectoryName(scriptPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(logFilePath)!);

            var restartScript = runtimeMode == LocalAgentRuntimeMode.ServiceRunning
                ? RenderMacOsLaunchdRestartScript(serviceSpec, logFilePath, scriptPath, stateFilePath)
                : RenderUnixDetachedRestartScript(
                    targetHostBinary,
                    serviceSpec.Profile,
                    controlStatus.RuntimeState?.Pid,
                    logFilePath,
                    scriptPath,
                    stateFilePath,
                    _platformProvider.DotrackHomeOverride);

            WritePosixScript(scriptPath, restartScript);

            _stateStore.Save(dataDirectory, new MirrorUpdateStateRecord
            {
                UpdateId = updateId,
                FromHostVersion = install.HostVersion,
                FromVersion = install.PluginVersion,
                ToHostVersion = staged.PrecheckHostVersion,
                ToVersion = staged.Version,
                InstallKind = install.InstallKind.ToWireName(),
                Stage = MirrorUpdateStage.Restarting.ToWireName(),
                LogFilePath = logFilePath,
                BackupDirectory = backupDir,
                StartedAtUtc = startedAt,
            });

            await _detachedUpdaterLauncher(
                new DetachedUpdaterLaunchRequest(ServicePlatformKind.MacOS, scriptPath, logFilePath, targetAppDir),
                cancellationToken).ConfigureAwait(false);

            return new MirrorSelfUpdateResult(
                UpdateId: updateId,
                Status: "scheduled",
                InstallKind: install.InstallKind.ToWireName(),
                FromVersion: install.PluginVersion,
                ToVersion: staged.Version,
                Changed: true,
                ScheduledDetached: true,
                RestartTriggered: true,
                RolledBack: false,
                HostBinaryPath: targetHostBinary,
                SymlinkPath: install.SymlinkPath,
                StateFilePath: stateFilePath,
                LogFilePath: logFilePath,
                HostUpgradeHint: null,
                Message: $"Updated bundle to {staged.Version} and scheduled detached service restart.",
                Warnings: warnings);
        }

        _stateStore.Save(dataDirectory, new MirrorUpdateStateRecord
        {
            UpdateId = updateId,
            FromHostVersion = install.HostVersion,
            FromVersion = install.PluginVersion,
            ToHostVersion = staged.PrecheckHostVersion,
            ToVersion = staged.Version,
            InstallKind = install.InstallKind.ToWireName(),
            Stage = MirrorUpdateStage.Completed.ToWireName(),
            LogFilePath = logFilePath,
            BackupDirectory = backupDir,
            StartedAtUtc = startedAt,
            CompletedAtUtc = DateTimeOffset.UtcNow,
        });

        return new MirrorSelfUpdateResult(
            UpdateId: updateId,
            Status: "updated",
            InstallKind: install.InstallKind.ToWireName(),
            FromVersion: install.PluginVersion,
            ToVersion: staged.Version,
            Changed: true,
            ScheduledDetached: false,
            RestartTriggered: false,
            RolledBack: false,
            HostBinaryPath: targetHostBinary,
            SymlinkPath: install.SymlinkPath,
            StateFilePath: stateFilePath,
            LogFilePath: logFilePath,
            HostUpgradeHint: null,
            Message: $"Updated bundle to {staged.Version}.",
            Warnings: warnings);
    }

    private async Task<MirrorSelfUpdateResult> ExecuteLinuxBundleUpdateAsync(
        MirrorSelfUpdateRequest request,
        MirrorInstallInfo install,
        MirrorStagedBundleResult staged,
        LocalAgentRuntimeMode runtimeMode,
        AgentControlPlaneStatus controlStatus,
        AgentServiceSpec serviceSpec,
        string updateId,
        string stateFilePath,
        string logFilePath,
        string dataDirectory,
        DateTimeOffset startedAt,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        if (runtimeMode == LocalAgentRuntimeMode.ForegroundRunning && request.AllowForegroundStop)
        {
            _ = _agentControlPlane.StopAgent(dataDirectory);
        }

        var backupDir = Path.Combine(dataDirectory, "mirror", "update", "backups", updateId);
        var isVersioned = install.InstallKind == MirrorInstallKind.BundledVersionedSymlink;
        var targetAppDir = isVersioned
            ? Path.Combine(
                install.VersionRootDirectory ?? Path.GetDirectoryName(install.AppDirectory)!,
                $"{MirrorUpdateConstants.ArchivePrefix}{staged.Version}-{staged.Rid}")
            : install.AppDirectory;
        var targetHostBinary = Path.Combine(targetAppDir, "dotrack");

        string? inPlaceRollbackTargetDir = null;
        var symlinkModified = false;
        string? unitBackupPath = null;
        var unitModified = false;

        _stateStore.Save(dataDirectory, new MirrorUpdateStateRecord
        {
            UpdateId = updateId,
            FromHostVersion = install.HostVersion,
            FromVersion = install.PluginVersion,
            ToHostVersion = staged.PrecheckHostVersion,
            ToVersion = staged.Version,
            InstallKind = install.InstallKind.ToWireName(),
            Stage = MirrorUpdateStage.Swapping.ToWireName(),
            LogFilePath = logFilePath,
            BackupDirectory = backupDir,
            StartedAtUtc = startedAt,
        });

        try
        {
            try
            {
                if (isVersioned && !PathsEqual(targetAppDir, install.AppDirectory))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(targetAppDir)!);
                    if (Directory.Exists(targetAppDir))
                    {
                        BackupDirectoryTree(targetAppDir, backupDir);
                        inPlaceRollbackTargetDir = targetAppDir;
                        ReplaceBundleContentsInPlace(staged.ExtractedDirectory!, targetAppDir, updateId);
                    }
                    else
                    {
                        CopyDirectoryRecursive(staged.ExtractedDirectory!, targetAppDir);
                    }

                    EnsureUnixExecutable(targetHostBinary);
                    if (!string.IsNullOrWhiteSpace(install.SymlinkPath))
                    {
                        var linkResult = await _processRunner
                            .RunAsync("ln", ["-sfn", targetHostBinary, install.SymlinkPath], cancellationToken)
                            .ConfigureAwait(false);
                        if (linkResult.ExitCode != 0)
                        {
                            throw new IOException($"Failed to update symlink '{install.SymlinkPath}': {FormatProcessFailure(linkResult)}");
                        }

                        symlinkModified = true;
                    }

                    RefreshManagedShortcutsIfNeeded(install, targetHostBinary, warnings);

                    if (File.Exists(serviceSpec.DefinitionPath))
                    {
                        unitBackupPath = Path.Combine(backupDir, Path.GetFileName(serviceSpec.DefinitionPath));
                        Directory.CreateDirectory(backupDir);
                        File.Copy(serviceSpec.DefinitionPath, unitBackupPath, overwrite: true);
                        unitModified = UpdateServiceDefinitionPathsIfNeeded(
                            serviceSpec.DefinitionPath,
                            install.HostBinaryPath,
                            install.AppDirectory,
                            targetHostBinary,
                            targetAppDir);
                        if (unitModified)
                        {
                            var reloadResult = await _processRunner
                                .RunAsync("systemctl", ["--user", "daemon-reload"], cancellationToken)
                                .ConfigureAwait(false);
                            if (reloadResult.ExitCode != 0)
                            {
                                throw new IOException($"Failed to reload systemd user daemon after updating unit '{serviceSpec.DefinitionPath}': {FormatProcessFailure(reloadResult)}");
                            }
                        }
                    }
                }
                else
                {
                    BackupBundleEntries(install.AppDirectory, "dotrack", backupDir);
                    inPlaceRollbackTargetDir = install.AppDirectory;
                    SwapBundleInPlace(staged.ExtractedDirectory!, install.AppDirectory, "dotrack", updateId);
                    EnsureUnixExecutable(targetHostBinary);
                }
            }
            catch (Exception ex)
            {
                var rollbackError = await TryRollbackLinuxBundleAsync(
                    inPlaceRollbackTargetDir,
                    symlinkModified,
                    install,
                    backupDir,
                    unitBackupPath,
                    unitModified,
                    serviceSpec.DefinitionPath,
                    cancellationToken).ConfigureAwait(false);
                if (rollbackError is not null)
                {
                    var failMsg = $"Linux self-update failed ({ex.Message}) and rollback also failed ({rollbackError}).";
                    _stateStore.Save(dataDirectory, new MirrorUpdateStateRecord
                    {
                        UpdateId = updateId,
                        FromHostVersion = install.HostVersion,
                        FromVersion = install.PluginVersion,
                        ToHostVersion = staged.PrecheckHostVersion,
                        ToVersion = staged.Version,
                        InstallKind = install.InstallKind.ToWireName(),
                        Stage = MirrorUpdateStage.Failed.ToWireName(),
                        RolledBack = false,
                        ErrorCode = MirrorErrorCodes.UpdateRollbackFailed,
                        ErrorMessage = failMsg,
                        LogFilePath = logFilePath,
                        BackupDirectory = backupDir,
                        StartedAtUtc = startedAt,
                        CompletedAtUtc = DateTimeOffset.UtcNow,
                    });
                    throw new MirrorUpdateException(MirrorErrorCodes.UpdateRollbackFailed, failMsg, innerException: ex);
                }

                var msg = $"Linux self-update swap failed and was rolled back: {ex.Message}";
                _stateStore.Save(dataDirectory, new MirrorUpdateStateRecord
                {
                    UpdateId = updateId,
                    FromHostVersion = install.HostVersion,
                    FromVersion = install.PluginVersion,
                    ToHostVersion = staged.PrecheckHostVersion,
                    ToVersion = staged.Version,
                    InstallKind = install.InstallKind.ToWireName(),
                    Stage = MirrorUpdateStage.RolledBack.ToWireName(),
                    RolledBack = true,
                    ErrorCode = MirrorErrorCodes.UpdateFailed,
                    ErrorMessage = msg,
                    LogFilePath = logFilePath,
                    BackupDirectory = backupDir,
                    StartedAtUtc = startedAt,
                    CompletedAtUtc = DateTimeOffset.UtcNow,
                });
                throw new MirrorUpdateException(MirrorErrorCodes.UpdateFailed, msg, innerException: ex);
            }
        }
        finally
        {
            TryDeleteDirectoryBestEffort(staged.StagingDirectory);
        }

        if ((runtimeMode == LocalAgentRuntimeMode.ServiceRunning || runtimeMode == LocalAgentRuntimeMode.DetachedRunning) &&
            !request.NoRestart)
        {
            var scriptPath = Path.Combine(dataDirectory, "mirror", "update", $"restart-{updateId}.sh");
            Directory.CreateDirectory(Path.GetDirectoryName(scriptPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(logFilePath)!);

            var restartScript = runtimeMode == LocalAgentRuntimeMode.ServiceRunning
                ? RenderLinuxSystemdRestartScript(serviceSpec.ServiceName, logFilePath, scriptPath, stateFilePath)
                : RenderUnixDetachedRestartScript(
                    targetHostBinary,
                    serviceSpec.Profile,
                    controlStatus.RuntimeState?.Pid,
                    logFilePath,
                    scriptPath,
                    stateFilePath,
                    _platformProvider.DotrackHomeOverride);

            WritePosixScript(scriptPath, restartScript);

            _stateStore.Save(dataDirectory, new MirrorUpdateStateRecord
            {
                UpdateId = updateId,
                FromHostVersion = install.HostVersion,
                FromVersion = install.PluginVersion,
                ToHostVersion = staged.PrecheckHostVersion,
                ToVersion = staged.Version,
                InstallKind = install.InstallKind.ToWireName(),
                Stage = MirrorUpdateStage.Restarting.ToWireName(),
                LogFilePath = logFilePath,
                BackupDirectory = backupDir,
                StartedAtUtc = startedAt,
            });

            await _detachedUpdaterLauncher(
                new DetachedUpdaterLaunchRequest(ServicePlatformKind.Linux, scriptPath, logFilePath, targetAppDir),
                cancellationToken).ConfigureAwait(false);

            return new MirrorSelfUpdateResult(
                UpdateId: updateId,
                Status: "scheduled",
                InstallKind: install.InstallKind.ToWireName(),
                FromVersion: install.PluginVersion,
                ToVersion: staged.Version,
                Changed: true,
                ScheduledDetached: true,
                RestartTriggered: true,
                RolledBack: false,
                HostBinaryPath: targetHostBinary,
                SymlinkPath: install.SymlinkPath,
                StateFilePath: stateFilePath,
                LogFilePath: logFilePath,
                HostUpgradeHint: null,
                Message: $"Updated bundle to {staged.Version} and scheduled detached service restart.",
                Warnings: warnings);
        }

        _stateStore.Save(dataDirectory, new MirrorUpdateStateRecord
        {
            UpdateId = updateId,
            FromHostVersion = install.HostVersion,
            FromVersion = install.PluginVersion,
            ToHostVersion = staged.PrecheckHostVersion,
            ToVersion = staged.Version,
            InstallKind = install.InstallKind.ToWireName(),
            Stage = MirrorUpdateStage.Completed.ToWireName(),
            LogFilePath = logFilePath,
            BackupDirectory = backupDir,
            StartedAtUtc = startedAt,
            CompletedAtUtc = DateTimeOffset.UtcNow,
        });

        return new MirrorSelfUpdateResult(
            UpdateId: updateId,
            Status: "updated",
            InstallKind: install.InstallKind.ToWireName(),
            FromVersion: install.PluginVersion,
            ToVersion: staged.Version,
            Changed: true,
            ScheduledDetached: false,
            RestartTriggered: false,
            RolledBack: false,
            HostBinaryPath: targetHostBinary,
            SymlinkPath: install.SymlinkPath,
            StateFilePath: stateFilePath,
            LogFilePath: logFilePath,
            HostUpgradeHint: null,
            Message: $"Updated bundle to {staged.Version}.",
            Warnings: warnings);
    }

    private async Task ScheduleDetachedServiceRestartAsync(
        MirrorInstallInfo install,
        AgentControlPlaneStatus controlStatus,
        AgentServiceSpec serviceSpec,
        string updateId,
        string? toVersion,
        string stateFilePath,
        string logFilePath,
        string dataDirectory,
        DateTimeOffset startedAt,
        CancellationToken cancellationToken)
    {
        var updateWorkDir = Path.Combine(dataDirectory, "mirror", "update");
        Directory.CreateDirectory(updateWorkDir);
        Directory.CreateDirectory(Path.GetDirectoryName(logFilePath)!);

        switch (serviceSpec.Platform)
        {
            case ServicePlatformKind.Windows:
            {
                var scriptPath = Path.Combine(updateWorkDir, $"restart-{updateId}.ps1");
                var xmlPath = Path.Combine(updateWorkDir, $"task-restart-{updateId}.xml");
                var tempTaskName = $"DotrackMirrorRestart-{updateId}";
                var scriptContent = RenderWindowsServiceRestartScript(new WindowsServiceRestartScriptModel(
                    UpdateId: updateId,
                    TempTaskName: tempTaskName,
                    ScriptPath: scriptPath,
                    XmlPath: xmlPath,
                    LogFilePath: logFilePath,
                    StateFilePath: stateFilePath,
                    HostBinaryPath: install.HostBinaryPath,
                    Profile: serviceSpec.Profile,
                    ServiceName: serviceSpec.ServiceName,
                    CallerPid: _currentPidProvider(),
                    AgentPid: controlStatus.RuntimeState?.Pid ?? 0,
                    DotrackHomeOverride: _platformProvider.DotrackHomeOverride,
                    InstallKind: install.InstallKind.ToWireName(),
                    FromHostVersion: install.HostVersion,
                    FromVersion: install.PluginVersion,
                    ToVersion: toVersion,
                    StartedAtUtc: startedAt));

                var taskXml = RenderWindowsUpdaterTaskXml(
                    updateId,
                    scriptPath,
                    _platformProvider.WindowsUserId);

                File.WriteAllText(scriptPath, scriptContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
                File.WriteAllText(xmlPath, taskXml, Encoding.Unicode);

                var createResult = await _processRunner
                    .RunAsync("schtasks", ["/Create", "/F", "/TN", tempTaskName, "/XML", xmlPath], cancellationToken)
                    .ConfigureAwait(false);
                if (createResult.ExitCode != 0)
                {
                    var errMsg = $"Failed to create temporary Windows service restart task '{tempTaskName}': {FormatProcessFailure(createResult)}";
                    SaveFailedState(dataDirectory, updateId, install, null, toVersion ?? string.Empty, logFilePath, startedAt, MirrorErrorCodes.UpdateFailed, errMsg);
                    throw new MirrorUpdateException(MirrorErrorCodes.UpdateFailed, errMsg);
                }

                var runResult = await _processRunner
                    .RunAsync("schtasks", ["/Run", "/TN", tempTaskName], cancellationToken)
                    .ConfigureAwait(false);
                if (runResult.ExitCode != 0)
                {
                    _ = await _processRunner.RunAsync("schtasks", ["/Delete", "/F", "/TN", tempTaskName], cancellationToken).ConfigureAwait(false);
                    var errMsg = $"Failed to trigger temporary Windows service restart task '{tempTaskName}': {FormatProcessFailure(runResult)}";
                    SaveFailedState(dataDirectory, updateId, install, null, toVersion ?? string.Empty, logFilePath, startedAt, MirrorErrorCodes.UpdateFailed, errMsg);
                    throw new MirrorUpdateException(MirrorErrorCodes.UpdateFailed, errMsg);
                }

                break;
            }

            case ServicePlatformKind.MacOS:
            {
                var scriptPath = Path.Combine(updateWorkDir, $"restart-{updateId}.sh");
                var restartScript = RenderMacOsLaunchdRestartScript(serviceSpec, logFilePath, scriptPath, stateFilePath);
                WritePosixScript(scriptPath, restartScript);
                await _detachedUpdaterLauncher(
                    new DetachedUpdaterLaunchRequest(ServicePlatformKind.MacOS, scriptPath, logFilePath, install.AppDirectory),
                    cancellationToken).ConfigureAwait(false);
                break;
            }

            default:
            {
                var scriptPath = Path.Combine(updateWorkDir, $"restart-{updateId}.sh");
                var restartScript = RenderLinuxSystemdRestartScript(serviceSpec.ServiceName, logFilePath, scriptPath, stateFilePath);
                WritePosixScript(scriptPath, restartScript);
                await _detachedUpdaterLauncher(
                    new DetachedUpdaterLaunchRequest(ServicePlatformKind.Linux, scriptPath, logFilePath, install.AppDirectory),
                    cancellationToken).ConfigureAwait(false);
                break;
            }
        }
    }

    private async Task<string?> TryRollbackMacOsAsync(
        string? inPlaceRollbackTargetDir,
        bool symlinkModified,
        MirrorInstallInfo install,
        string backupDir,
        string? plistBackupPath,
        bool plistModified,
        string plistPath,
        CancellationToken cancellationToken)
    {
        var errors = new List<string>();

        if (!string.IsNullOrWhiteSpace(inPlaceRollbackTargetDir) && Directory.Exists(backupDir))
        {
            try
            {
                RestoreBundleEntries(backupDir, inPlaceRollbackTargetDir, "dotrack");
            }
            catch (Exception ex)
            {
                errors.Add($"restore bundle '{inPlaceRollbackTargetDir}': {ex.Message}");
            }
        }

        if (symlinkModified && !string.IsNullOrWhiteSpace(install.SymlinkPath))
        {
            try
            {
                var linkResult = await _processRunner
                    .RunAsync("ln", ["-sfn", install.HostBinaryPath, install.SymlinkPath], cancellationToken)
                    .ConfigureAwait(false);
                if (linkResult.ExitCode != 0)
                {
                    errors.Add($"restore symlink '{install.SymlinkPath}': {FormatProcessFailure(linkResult)}");
                }
            }
            catch (Exception ex)
            {
                errors.Add($"restore symlink '{install.SymlinkPath}': {ex.Message}");
            }
        }

        if (plistModified && plistBackupPath is not null && File.Exists(plistBackupPath))
        {
            try
            {
                File.Copy(plistBackupPath, plistPath, overwrite: true);
            }
            catch (Exception ex)
            {
                errors.Add($"restore plist '{plistPath}': {ex.Message}");
            }
        }

        return errors.Count > 0 ? string.Join("; ", errors) : null;
    }

    private async Task<string?> TryRollbackLinuxBundleAsync(
        string? inPlaceRollbackTargetDir,
        bool symlinkModified,
        MirrorInstallInfo install,
        string backupDir,
        string? unitBackupPath,
        bool unitModified,
        string unitPath,
        CancellationToken cancellationToken)
    {
        var errors = new List<string>();

        if (!string.IsNullOrWhiteSpace(inPlaceRollbackTargetDir) && Directory.Exists(backupDir))
        {
            try
            {
                RestoreBundleEntries(backupDir, inPlaceRollbackTargetDir, "dotrack");
            }
            catch (Exception ex)
            {
                errors.Add($"restore bundle '{inPlaceRollbackTargetDir}': {ex.Message}");
            }
        }

        if (symlinkModified && !string.IsNullOrWhiteSpace(install.SymlinkPath))
        {
            try
            {
                var linkResult = await _processRunner
                    .RunAsync("ln", ["-sfn", install.HostBinaryPath, install.SymlinkPath], cancellationToken)
                    .ConfigureAwait(false);
                if (linkResult.ExitCode != 0)
                {
                    errors.Add($"restore symlink '{install.SymlinkPath}': {FormatProcessFailure(linkResult)}");
                }
            }
            catch (Exception ex)
            {
                errors.Add($"restore symlink '{install.SymlinkPath}': {ex.Message}");
            }
        }

        if (unitModified && unitBackupPath is not null && File.Exists(unitBackupPath))
        {
            try
            {
                File.Copy(unitBackupPath, unitPath, overwrite: true);
                _ = await _processRunner
                    .RunAsync("systemctl", ["--user", "daemon-reload"], cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                errors.Add($"restore systemd unit '{unitPath}': {ex.Message}");
            }
        }

        return errors.Count > 0 ? string.Join("; ", errors) : null;
    }

    private void RefreshManagedShortcutsIfNeeded(
        MirrorInstallInfo install,
        string newTargetHostBinary,
        List<string> warnings)
    {
        var candidateDirs = new List<string>();
        if (!string.IsNullOrWhiteSpace(install.SymlinkPath))
        {
            var symlinkDir = Path.GetDirectoryName(install.SymlinkPath);
            if (!string.IsNullOrWhiteSpace(symlinkDir))
            {
                candidateDirs.Add(Path.GetFullPath(symlinkDir));
            }
        }

        var localBin = Path.GetFullPath(Path.Combine(_platformProvider.UserHomeDirectory, ".local", "bin"));
        if (!candidateDirs.Contains(localBin, StringComparer.Ordinal))
        {
            candidateDirs.Add(localBin);
        }

        var replacementExecutable = !string.IsNullOrWhiteSpace(install.SymlinkPath)
            ? install.SymlinkPath!
            : newTargetHostBinary;

        foreach (var dir in candidateDirs)
        {
            var shimPath = Path.Combine(dir, MirrorShortcutManager.DefaultShortcutName);
            if (!File.Exists(shimPath))
            {
                continue;
            }

            try
            {
                var content = File.ReadAllText(shimPath, Utf8NoBom);
                if (content.Contains(MirrorShortcutManager.ManagedMarker, StringComparison.Ordinal) &&
                    content.Contains(install.AppDirectory, StringComparison.Ordinal))
                {
                    _ = _shortcutManager.Install(
                        explicitDirectory: dir,
                        rawName: MirrorShortcutManager.DefaultShortcutName,
                        dotrackExecutableOverride: replacementExecutable,
                        force: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                warnings.Add($"Could not refresh managed shortcut '{shimPath}': {ex.Message}");
            }
        }
    }

    private static bool UpdateServiceDefinitionPathsIfNeeded(
        string definitionPath,
        string oldHostBinary,
        string oldAppDir,
        string newHostBinary,
        string newAppDir)
    {
        var content = File.ReadAllText(definitionPath, Utf8NoBom);
        var updated = content
            .Replace(oldHostBinary, newHostBinary, StringComparison.Ordinal)
            .Replace(oldAppDir, newAppDir, StringComparison.Ordinal);

        if (string.Equals(content, updated, StringComparison.Ordinal))
        {
            return false;
        }

        WriteTextAtomic(definitionPath, updated, Utf8NoBom);
        return true;
    }

    private static void PruneOldVersionedDirectories(
        string versionRoot,
        IReadOnlyCollection<string> keepDirectories,
        int retainCount)
    {
        if (!Directory.Exists(versionRoot))
        {
            return;
        }

        var keepSet = new HashSet<string>(
            keepDirectories.Select(d => Path.GetFullPath(d).TrimEnd(Path.DirectorySeparatorChar)),
            StringComparer.Ordinal);

        var candidates = Directory.GetDirectories(versionRoot)
            .Where(d => MirrorInstallInspector.IsVersionedBundleDirectoryName(Path.GetFileName(d)))
            .Select(d => new
            {
                FullPath = Path.GetFullPath(d).TrimEnd(Path.DirectorySeparatorChar),
                Version = ExtractVersionFromBundleDirName(Path.GetFileName(d)),
                LastWriteUtc = Directory.GetLastWriteTimeUtc(d),
            })
            .OrderByDescending(x => x.Version)
            .ThenByDescending(x => x.LastWriteUtc)
            .ToList();

        var retained = 0;
        foreach (var candidate in candidates)
        {
            if (retained < retainCount || keepSet.Contains(candidate.FullPath))
            {
                retained++;
                continue;
            }

            try
            {
                Directory.Delete(candidate.FullPath, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort pruning of older version directories.
            }
        }
    }

    private static MirrorSemVer? ExtractVersionFromBundleDirName(string dirName)
    {
        if (!dirName.StartsWith(MirrorUpdateConstants.ArchivePrefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var rest = dirName[MirrorUpdateConstants.ArchivePrefix.Length..];
        foreach (var suffix in new[] { "-osx-arm64", "-osx-x64", "-linux-x64", "-linux-arm64", "-win-x64", "-win-arm64" })
        {
            if (rest.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                var verPart = rest[..^suffix.Length];
                return MirrorSemVer.TryParse(verPart, out var semVer) ? semVer : null;
            }
        }

        return null;
    }

    internal static string RenderWindowsUpdaterTaskXml(
        string updateId,
        string scriptPath,
        string? windowsUserId = null,
        string? powerShellExecutable = null)
    {
        var escapedId = XmlEscape(updateId);
        var escapedScriptPath = XmlEscape(scriptPath);
        var trimmedUserId = string.IsNullOrWhiteSpace(windowsUserId) ? null : windowsUserId.Trim();
        var psExe = XmlEscape(string.IsNullOrWhiteSpace(powerShellExecutable)
            ? ResolveWindowsPowerShellExecutable()
            : powerShellExecutable.Trim());

        var userIdBlock = string.IsNullOrEmpty(trimmedUserId)
            ? string.Empty
            : $"      <UserId>{XmlEscape(trimmedUserId)}</UserId>\n";

        return EmbeddedTemplateRenderer.Render(
            "Update/Templates/windows-update-task.xml",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["DESCRIPTION"] = $"Dotrack Mirror Self-Update ({escapedId})",
                ["USER_ID_BLOCK"] = userIdBlock,
                ["PS_EXE"] = psExe,
                ["SCRIPT_PATH"] = escapedScriptPath,
                ["WORKING_DIRECTORY_BLOCK"] = string.Empty,
            },
            TemplateLineEnding.CrLf);
    }

    internal static string ResolveWindowsPowerShellExecutable()
    {
        if (OperatingSystem.IsWindows())
        {
            var systemRoot = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrWhiteSpace(systemRoot))
            {
                var winPs = Path.Combine(systemRoot, "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
                if (File.Exists(winPs))
                {
                    return "powershell.exe";
                }
            }

            var pathVar = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            foreach (var dir in pathVar.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                try
                {
                    if (File.Exists(Path.Combine(dir, "pwsh.exe")))
                    {
                        return "pwsh.exe";
                    }
                }
                catch
                {
                    // Ignore malformed PATH segments.
                }
            }
        }

        return "powershell.exe";
    }

    internal static string RenderWindowsUpdaterScript(WindowsUpdaterScriptModel model)
    {
        var dotrackHomeBlock = string.IsNullOrWhiteSpace(model.DotrackHomeOverride)
            ? string.Empty
            : $"$env:DOTRACK_HOME = '{PsEscape(model.DotrackHomeOverride)}'\n";

        return EmbeddedTemplateRenderer.Render(
            "Update/Templates/windows-self-update.ps1",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["UPDATE_ID"] = PsEscape(model.UpdateId),
                ["TEMP_TASK_NAME"] = PsEscape(model.TempTaskName),
                ["SCRIPT_PATH"] = PsEscape(model.ScriptPath),
                ["XML_PATH"] = PsEscape(model.XmlPath),
                ["LOG_FILE_PATH"] = PsEscape(model.LogFilePath),
                ["STATE_FILE_PATH"] = PsEscape(model.StateFilePath),
                ["APP_DIR"] = PsEscape(model.AppDirectory),
                ["HOST_BIN"] = PsEscape(model.HostBinaryPath),
                ["STAGED_DIR"] = PsEscape(model.StagedBundleDirectory),
                ["STAGING_ROOT"] = PsEscape(model.StagingDirectory),
                ["BACKUP_DIR"] = PsEscape(model.BackupDirectory),
                ["SERVICE_NAME"] = PsEscape(model.ServiceName),
                ["STOP_SERVICE"] = model.StopService ? "$true" : "$false",
                ["RESTART_SERVICE"] = model.RestartService ? "$true" : "$false",
                ["CALLER_PID"] = model.CallerPid.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["DOTRACK_HOME_BLOCK"] = dotrackHomeBlock,
                ["INSTALL_KIND"] = PsEscape(model.InstallKind),
                ["FROM_HOST_VERSION"] = PsEscape(model.FromHostVersion ?? string.Empty),
                ["FROM_VERSION"] = PsEscape(model.FromVersion ?? string.Empty),
                ["TO_HOST_VERSION"] = PsEscape(model.ToHostVersion ?? string.Empty),
                ["TO_VERSION"] = PsEscape(model.ToVersion),
                ["STARTED_AT_UTC"] = PsEscape(model.StartedAtUtc.ToString("O")),
                ["STATE_SCHEMA_VERSION"] = MirrorUpdateConstants.StateSchemaVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
            },
            TemplateLineEnding.CrLf);
    }

    internal static string RenderWindowsServiceRestartScript(WindowsServiceRestartScriptModel model)
    {
        var dotrackHomeBlock = string.IsNullOrWhiteSpace(model.DotrackHomeOverride)
            ? string.Empty
            : $"$env:DOTRACK_HOME = '{PsEscape(model.DotrackHomeOverride)}'\n";

        return EmbeddedTemplateRenderer.Render(
            "Update/Templates/windows-service-restart.ps1",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["UPDATE_ID"] = PsEscape(model.UpdateId),
                ["TEMP_TASK_NAME"] = PsEscape(model.TempTaskName),
                ["SCRIPT_PATH"] = PsEscape(model.ScriptPath),
                ["XML_PATH"] = PsEscape(model.XmlPath),
                ["LOG_FILE_PATH"] = PsEscape(model.LogFilePath),
                ["STATE_FILE_PATH"] = PsEscape(model.StateFilePath),
                ["HOST_BIN"] = PsEscape(model.HostBinaryPath),
                ["PROFILE"] = PsEscape(model.Profile),
                ["SERVICE_NAME"] = PsEscape(model.ServiceName),
                ["CALLER_PID"] = model.CallerPid.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["AGENT_PID"] = model.AgentPid.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["DOTRACK_HOME_BLOCK"] = dotrackHomeBlock,
                ["INSTALL_KIND"] = PsEscape(model.InstallKind),
                ["FROM_HOST_VERSION"] = PsEscape(model.FromHostVersion ?? string.Empty),
                ["FROM_VERSION"] = PsEscape(model.FromVersion ?? string.Empty),
                ["TO_VERSION"] = PsEscape(model.ToVersion ?? string.Empty),
                ["STARTED_AT_UTC"] = PsEscape(model.StartedAtUtc.ToString("O")),
                ["STATE_SCHEMA_VERSION"] = MirrorUpdateConstants.StateSchemaVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
            },
            TemplateLineEnding.CrLf);
    }

    internal static string RenderMacOsLaunchdRestartScript(
        AgentServiceSpec spec,
        string logFilePath,
        string scriptPath,
        string stateFilePath) =>
        EmbeddedTemplateRenderer.Render(
            "Update/Templates/macos-launchd-restart.sh",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["LOG_PATH"] = ShQuote(logFilePath),
                ["PLIST_PATH"] = ShQuote(spec.DefinitionPath),
                ["SERVICE_LABEL"] = ShQuote(spec.ServiceName),
                ["SCRIPT_PATH"] = ShQuote(scriptPath),
                ["STATE_FILE_PATH"] = ShQuote(stateFilePath),
            },
            TemplateLineEnding.Lf);

    internal static string RenderLinuxSystemdRestartScript(
        string serviceName,
        string logFilePath,
        string scriptPath,
        string stateFilePath) =>
        EmbeddedTemplateRenderer.Render(
            "Update/Templates/linux-systemd-restart.sh",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["LOG_PATH"] = ShQuote(logFilePath),
                ["SERVICE_NAME"] = ShQuote(serviceName),
                ["SCRIPT_PATH"] = ShQuote(scriptPath),
                ["STATE_FILE_PATH"] = ShQuote(stateFilePath),
            },
            TemplateLineEnding.Lf);

    internal static string RenderUnixDetachedRestartScript(
        string hostBinaryPath,
        string profile,
        int? oldPid,
        string logFilePath,
        string scriptPath,
        string stateFilePath,
        string? dotrackHomeOverride = null)
    {
        var dotrackHomeBlock = string.IsNullOrWhiteSpace(dotrackHomeOverride)
            ? string.Empty
            : $"export DOTRACK_HOME={ShQuote(dotrackHomeOverride)}\n";

        var killOldPidBlock = oldPid is > 0
            ? $"kill -TERM {oldPid.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)} >>\"$LOG\" 2>&1 || true\nsleep 1\n"
            : string.Empty;

        return EmbeddedTemplateRenderer.Render(
            "Update/Templates/unix-detached-restart.sh",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["LOG_PATH"] = ShQuote(logFilePath),
                ["HOST_BIN"] = ShQuote(hostBinaryPath),
                ["PROFILE"] = ShQuote(profile),
                ["SCRIPT_PATH"] = ShQuote(scriptPath),
                ["STATE_FILE_PATH"] = ShQuote(stateFilePath),
                ["DOTRACK_HOME_BLOCK"] = dotrackHomeBlock,
                ["KILL_OLD_PID_BLOCK"] = killOldPidBlock,
            },
            TemplateLineEnding.Lf);
    }

    private static string LoadDetachedPosixLauncherScript() =>
        EmbeddedTemplateRenderer.LoadRaw("Update/Templates/posix-detached-launcher.sh")
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace("\r", "\n", StringComparison.Ordinal);

    private static async Task LaunchDetachedPosixScriptAsync(
        DetachedUpdaterLaunchRequest request,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "/bin/sh",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = false,
            RedirectStandardOutput = false,
            RedirectStandardError = false,
        };

        if (!string.IsNullOrWhiteSpace(request.WorkingDirectory))
        {
            startInfo.WorkingDirectory = request.WorkingDirectory;
        }

        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(LoadDetachedPosixLauncherScript());
        startInfo.ArgumentList.Add("_");
        startInfo.ArgumentList.Add(request.ScriptPath);

        using var process = Process.Start(startInfo)
            ?? throw new MirrorUpdateException(
                MirrorErrorCodes.UpdateFailed,
                $"Failed to launch detached restart script '{request.ScriptPath}'.");

        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
    }

    private void SaveFailedState(
        string dataDirectory,
        string updateId,
        MirrorInstallInfo install,
        string? toHostVersion,
        string? toVersion,
        string? logFilePath,
        DateTimeOffset startedAt,
        string errorCode,
        string errorMessage)
    {
        _stateStore.Save(dataDirectory, new MirrorUpdateStateRecord
        {
            UpdateId = updateId,
            FromHostVersion = install.HostVersion,
            FromVersion = install.PluginVersion,
            ToHostVersion = toHostVersion,
            ToVersion = toVersion,
            InstallKind = install.InstallKind.ToWireName(),
            Stage = MirrorUpdateStage.Failed.ToWireName(),
            ErrorCode = errorCode,
            ErrorMessage = errorMessage,
            LogFilePath = logFilePath,
            StartedAtUtc = startedAt,
            CompletedAtUtc = DateTimeOffset.UtcNow,
        });
    }

    private static LocalAgentRuntimeMode DetectRuntimeMode(AgentControlPlaneStatus status)
    {
        if (!status.IsAlive)
        {
            return LocalAgentRuntimeMode.None;
        }

        var mode = status.RuntimeState?.HostingMode;
        if (string.Equals(mode, ControlPlaneSchema.HostingModeService, StringComparison.OrdinalIgnoreCase))
        {
            return LocalAgentRuntimeMode.ServiceRunning;
        }

        if (string.Equals(mode, ControlPlaneSchema.HostingModeDetached, StringComparison.OrdinalIgnoreCase))
        {
            return LocalAgentRuntimeMode.DetachedRunning;
        }

        return LocalAgentRuntimeMode.ForegroundRunning;
    }

    private static string ResolvePlatformRid(ServicePlatformKind platform)
    {
        var os = platform switch
        {
            ServicePlatformKind.Windows => "win",
            ServicePlatformKind.MacOS => "osx",
            _ => "linux",
        };
        var arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
        return $"{os}-{arch}";
    }

    private static void BackupBundleEntries(string appDir, string binaryName, string backupDir)
    {
        Directory.CreateDirectory(backupDir);
        var binPath = Path.Combine(appDir, binaryName);
        if (File.Exists(binPath))
        {
            File.Copy(binPath, Path.Combine(backupDir, binaryName), overwrite: true);
        }

        foreach (var sub in new[] { "bundled-plugins", "defaults" })
        {
            var src = Path.Combine(appDir, sub);
            if (Directory.Exists(src))
            {
                CopyDirectoryRecursive(src, Path.Combine(backupDir, sub));
            }
        }
    }

    private static void RestoreBundleEntries(string backupDir, string appDir, string binaryName)
    {
        var backupBin = Path.Combine(backupDir, binaryName);
        if (File.Exists(backupBin))
        {
            var targetBin = Path.Combine(appDir, binaryName);
            var tmpBin = Path.Combine(appDir, $".{binaryName}.rollback.{Guid.NewGuid():N}.tmp");
            File.Copy(backupBin, tmpBin, overwrite: true);
            EnsureUnixExecutable(tmpBin);
            File.Move(tmpBin, targetBin, overwrite: true);
        }

        foreach (var sub in new[] { "bundled-plugins", "defaults" })
        {
            var src = Path.Combine(backupDir, sub);
            if (!Directory.Exists(src))
            {
                continue;
            }

            var dst = Path.Combine(appDir, sub);
            if (Directory.Exists(dst))
            {
                Directory.Delete(dst, recursive: true);
            }

            CopyDirectoryRecursive(src, dst);
        }
    }

    private static void SwapBundleInPlace(string stagedDir, string appDir, string binaryName, string updateId)
    {
        var stagedBin = Path.Combine(stagedDir, binaryName);
        var targetBin = Path.Combine(appDir, binaryName);
        var tempBin = Path.Combine(appDir, $".{binaryName}.{updateId}.tmp");
        File.Copy(stagedBin, tempBin, overwrite: true);
        EnsureUnixExecutable(tempBin);
        File.Move(tempBin, targetBin, overwrite: true);

        foreach (var sub in new[] { "bundled-plugins", "defaults" })
        {
            var src = Path.Combine(stagedDir, sub);
            if (!Directory.Exists(src))
            {
                continue;
            }

            var dst = Path.Combine(appDir, sub);
            var tmpDir = Path.Combine(appDir, $".{sub}.{updateId}.tmp");
            if (Directory.Exists(tmpDir))
            {
                Directory.Delete(tmpDir, recursive: true);
            }

            CopyDirectoryRecursive(src, tmpDir);
            if (Directory.Exists(dst))
            {
                Directory.Delete(dst, recursive: true);
            }

            Directory.Move(tmpDir, dst);
        }
    }

    private static void ReplaceBundleContentsInPlace(string stagedDir, string targetAppDir, string updateId)
    {
        var binaryName = File.Exists(Path.Combine(stagedDir, "dotrack.exe")) ? "dotrack.exe" : "dotrack";
        SwapBundleInPlace(stagedDir, targetAppDir, binaryName, updateId);
    }

    private static void BackupDirectoryTree(string sourceDir, string backupDir)
    {
        if (Directory.Exists(backupDir))
        {
            Directory.Delete(backupDir, recursive: true);
        }

        CopyDirectoryRecursive(sourceDir, backupDir);
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destinationDir)
    {
        Directory.CreateDirectory(destinationDir);
        foreach (var file in Directory.GetFiles(sourceDir))
        {
            File.Copy(file, Path.Combine(destinationDir, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var subDir in Directory.GetDirectories(sourceDir))
        {
            CopyDirectoryRecursive(subDir, Path.Combine(destinationDir, Path.GetFileName(subDir)));
        }
    }

    private static void EnsureUnixExecutable(string path)
    {
        if (OperatingSystem.IsWindows() || !File.Exists(path))
        {
            return;
        }

        File.SetUnixFileMode(
            path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }

    private static void WritePosixScript(string path, string content)
    {
        WriteTextAtomic(path, content.Replace("\r\n", "\n", StringComparison.Ordinal), Utf8NoBom);
        EnsureUnixExecutable(path);
    }

    private static void WriteTextAtomic(string path, string content, Encoding encoding)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            File.WriteAllText(tmp, content, encoding);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp))
            {
                try
                {
                    File.Delete(tmp);
                }
                catch
                {
                    // Best-effort cleanup.
                }
            }
        }
    }

    private static bool VersionsEqual(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        if (MirrorSemVer.TryParse(left, out var l) && MirrorSemVer.TryParse(right, out var r))
        {
            return l!.CompareTo(r) == 0;
        }

        return string.Equals(left.Trim().TrimStart('v', 'V'), right.Trim().TrimStart('v', 'V'), StringComparison.OrdinalIgnoreCase);
    }

    private static bool PathsEqual(string left, string right)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(
            Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar),
            Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar),
            comparison);
    }

    private static string FormatProcessFailure(ServiceProcessResult result)
    {
        var detail = !string.IsNullOrWhiteSpace(result.StandardError)
            ? result.StandardError.Trim()
            : result.StandardOutput.Trim();
        return string.IsNullOrWhiteSpace(detail) ? $"exit code {result.ExitCode}" : detail;
    }

    private static void TryDeleteDirectoryBestEffort(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path))
        {
            return;
        }

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup of temp staging directory.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup of temp staging directory.
        }
    }

    private static string XmlEscape(string value) => SecurityElement.Escape(value) ?? value;

    private static string PsEscape(string value) => value.Replace("'", "''", StringComparison.Ordinal);

    private static string ShQuote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    private enum LocalAgentRuntimeMode
    {
        None,
        ServiceRunning,
        DetachedRunning,
        ForegroundRunning,
    }

    internal sealed record WindowsUpdaterScriptModel(
        string UpdateId,
        string TempTaskName,
        string ScriptPath,
        string XmlPath,
        string LogFilePath,
        string StateFilePath,
        string InstallKind,
        string? FromHostVersion,
        string? FromVersion,
        string? ToHostVersion,
        string ToVersion,
        string AppDirectory,
        string HostBinaryPath,
        string StagedBundleDirectory,
        string StagingDirectory,
        string BackupDirectory,
        string ServiceName,
        bool StopService,
        bool RestartService,
        int CallerPid,
        string? DotrackHomeOverride,
        DateTimeOffset StartedAtUtc);

    internal sealed record WindowsServiceRestartScriptModel(
        string UpdateId,
        string TempTaskName,
        string ScriptPath,
        string XmlPath,
        string LogFilePath,
        string StateFilePath,
        string HostBinaryPath,
        string Profile,
        string ServiceName,
        int CallerPid,
        int AgentPid,
        string? DotrackHomeOverride,
        string InstallKind,
        string? FromHostVersion,
        string? FromVersion,
        string? ToVersion,
        DateTimeOffset StartedAtUtc);
}
