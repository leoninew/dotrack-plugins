using System.Diagnostics;
using System.Security;
using System.Text;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.ControlPlane;

namespace Dotrack.Plugin.Mirror.Service;

/// <summary>
/// Non-admin user-level background service manager supporting Windows (<c>schtasks /Create /XML</c> +
/// <c>conhost.exe --headless</c> + launcher <c>.cmd</c>),
/// Linux (<c>systemd --user</c>), and macOS (<c>launchd</c> LaunchAgent), integrated with
/// <see cref="IAgentControlPlane"/> for graceful shutdown and unified runtime status.
/// </summary>
public sealed class AgentServiceManager
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly HashSet<string> WindowsTaskRunningStates = new(StringComparer.OrdinalIgnoreCase)
    {
        "Running",
        "正在运行",
        "執行中",
        "実行中",
        "실행 중",
        "Wird ausgeführt",
        "En cours d'exécution",
        "En ejecución",
        "Выполняется",
        "Em execução",
        "In esecuzione",
    };

    private const int DefaultDetachedReadyTimeoutSeconds = 5;
    private const int DefaultServiceReadyTimeoutSeconds = 10;
    private const int DefaultDetachedPollIntervalMs = 150;
    private const int DetachedFailureLogTailLines = 20;

    private static readonly string[] CommonAllowedServiceEnvKeys =
    [
        "DOTNET_ROOT",
        "DOTNET_ROOT_ARM64",
        "DOTNET_ROOT_X64",
    ];

    private readonly IServiceProcessRunner _processRunner;
    private readonly IServicePlatformProvider _platformProvider;
    private readonly IAgentControlPlane _agentControlPlane;
    private readonly Func<DetachedProcessRequest, CancellationToken, Task<DetachedProcessStartResult>> _detachedLauncher;
    private readonly TimeSpan _detachedReadyTimeout;
    private readonly TimeSpan _serviceReadyTimeout;
    private readonly TimeSpan _detachedPollInterval;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;

    /// <summary>
    /// Initializes a new instance of the <see cref="AgentServiceManager"/> class.
    /// </summary>
    public AgentServiceManager(
        IServiceProcessRunner processRunner,
        IServicePlatformProvider platformProvider,
        IAgentControlPlane agentControlPlane)
        : this(
            processRunner,
            platformProvider,
            agentControlPlane,
            detachedLauncher: null,
            detachedReadyTimeout: null,
            detachedPollInterval: null,
            delayAsync: null,
            serviceReadyTimeout: null)
    {
    }

    internal AgentServiceManager(
        IServiceProcessRunner processRunner,
        IServicePlatformProvider platformProvider,
        IAgentControlPlane agentControlPlane,
        Func<DetachedProcessRequest, CancellationToken, Task<DetachedProcessStartResult>>? detachedLauncher,
        TimeSpan? detachedReadyTimeout = null,
        TimeSpan? detachedPollInterval = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null,
        TimeSpan? serviceReadyTimeout = null)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _platformProvider = platformProvider ?? throw new ArgumentNullException(nameof(platformProvider));
        _agentControlPlane = agentControlPlane ?? throw new ArgumentNullException(nameof(agentControlPlane));
        _detachedLauncher = detachedLauncher ?? StartDetachedProcessDefaultAsync;
        _detachedReadyTimeout = detachedReadyTimeout ?? TimeSpan.FromSeconds(DefaultDetachedReadyTimeoutSeconds);
        _serviceReadyTimeout = serviceReadyTimeout ?? TimeSpan.FromSeconds(DefaultServiceReadyTimeoutSeconds);
        _detachedPollInterval = detachedPollInterval ?? TimeSpan.FromMilliseconds(DefaultDetachedPollIntervalMs);
        _delayAsync = delayAsync ?? (static (delay, ct) => Task.Delay(delay, ct));
    }

    /// <summary>
    /// Resolves the <c>dotrack</c> executable path to embed into generated service definitions or shortcuts.
    /// </summary>
    public string ResolveDotrackExecutable(string? explicitOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitOverride))
        {
            return explicitOverride.Trim();
        }

        var current = _platformProvider.CurrentProcessPath;
        if (!string.IsNullOrWhiteSpace(current))
        {
            var fileNameNoExt = Path.GetFileNameWithoutExtension(current);
            if (!string.Equals(fileNameNoExt, "dotnet", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(fileNameNoExt, "testhost", StringComparison.OrdinalIgnoreCase))
            {
                return current;
            }
        }

        return _platformProvider.Platform == ServicePlatformKind.Windows ? "dotrack.exe" : "dotrack";
    }

    /// <summary>
    /// Resolves the platform-native service name, definition path, and log file path for <paramref name="profileName"/>.
    /// </summary>
    public AgentServiceSpec ResolveSpec(
        string dataDirectory,
        string? profileName,
        string? dotrackExecutableOverride = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);

        var profile = MirrorProfileSettingsStore.SanitizeProfileName(profileName);
        var platform = _platformProvider.Platform;
        var dotrackExe = ResolveDotrackExecutable(dotrackExecutableOverride);
        var logFilePath = Path.GetFullPath(Path.Combine(dataDirectory, "mirror", "logs", $"agent-{profile}.log"));

        return platform switch
        {
            ServicePlatformKind.Windows => new AgentServiceSpec
            {
                Platform = platform,
                Profile = profile,
                ServiceName = $"DotrackMirrorAgent-{profile}",
                DefinitionPath = Path.GetFullPath(Path.Combine(dataDirectory, "mirror", "service", $"run-agent-{profile}.cmd")),
                LogFilePath = logFilePath,
                DotrackExecutable = dotrackExe,
            },
            ServicePlatformKind.MacOS => new AgentServiceSpec
            {
                Platform = platform,
                Profile = profile,
                ServiceName = $"io.dotrack.mirror.agent.{profile}",
                DefinitionPath = Path.GetFullPath(Path.Combine(
                    _platformProvider.UserHomeDirectory,
                    "Library",
                    "LaunchAgents",
                    $"io.dotrack.mirror.agent.{profile}.plist")),
                LogFilePath = logFilePath,
                DotrackExecutable = dotrackExe,
            },
            _ => new AgentServiceSpec
            {
                Platform = ServicePlatformKind.Linux,
                Profile = profile,
                ServiceName = $"dotrack-mirror-agent-{profile}.service",
                DefinitionPath = Path.GetFullPath(Path.Combine(
                    !string.IsNullOrWhiteSpace(_platformProvider.XdgConfigHome)
                        ? _platformProvider.XdgConfigHome!
                        : Path.Combine(_platformProvider.UserHomeDirectory, ".config"),
                    "systemd",
                    "user",
                    $"dotrack-mirror-agent-{profile}.service")),
                LogFilePath = logFilePath,
                DotrackExecutable = dotrackExe,
            },
        };
    }

    /// <summary>
    /// Generates the platform-native service definition or launcher script contents (zero secrets).
    /// </summary>
    public string RenderDefinition(AgentServiceSpec spec, AgentServiceInstallOptions options)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(options);

        var args = BuildAgentArguments(spec.Profile, options);
        var serviceEnv = BuildServiceEnvironment(spec.Platform, ControlPlaneSchema.HostingModeService);

        return spec.Platform switch
        {
            ServicePlatformKind.Windows => RenderWindowsLauncher(spec, args, serviceEnv),
            ServicePlatformKind.MacOS => RenderMacOsPlist(spec, args, serviceEnv),
            _ => RenderLinuxSystemdUnit(spec, args, serviceEnv),
        };
    }

    /// <summary>
    /// Resolves the sibling Windows Task Scheduler XML definition path for a Windows <see cref="AgentServiceSpec"/>.
    /// </summary>
    public static string ResolveWindowsTaskXmlPath(AgentServiceSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var dir = Path.GetDirectoryName(spec.DefinitionPath) ?? string.Empty;
        return Path.GetFullPath(Path.Combine(dir, $"task-{spec.Profile}.xml"));
    }

    /// <summary>
    /// Renders a UTF-16 Windows Task Scheduler 1.2 XML definition that runs <see cref="AgentServiceSpec.DefinitionPath"/>
    /// via <c>conhost.exe --headless</c> under the current user's least-privilege interactive token with no console window,
    /// no 72-hour execution timeout, and no battery kill policy.
    /// </summary>
    public static string RenderWindowsTaskXml(AgentServiceSpec spec, string? windowsUserId = null)
    {
        ArgumentNullException.ThrowIfNull(spec);

        var trimmedUserId = string.IsNullOrWhiteSpace(windowsUserId) ? null : windowsUserId.Trim();
        var escapedProfile = XmlEscape(spec.Profile);
        var escapedLauncherPath = XmlEscape(spec.DefinitionPath);

        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n");
        sb.Append("<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n");
        sb.Append("  <RegistrationInfo>\r\n");
        sb.Append($"    <Description>Dotrack Mirror Agent ({escapedProfile})</Description>\r\n");
        sb.Append("  </RegistrationInfo>\r\n");
        sb.Append("  <Triggers>\r\n");
        sb.Append("    <LogonTrigger>\r\n");
        sb.Append("      <Enabled>true</Enabled>\r\n");
        if (!string.IsNullOrEmpty(trimmedUserId))
        {
            sb.Append($"      <UserId>{XmlEscape(trimmedUserId)}</UserId>\r\n");
        }

        sb.Append("    </LogonTrigger>\r\n");
        sb.Append("  </Triggers>\r\n");
        sb.Append("  <Principals>\r\n");
        sb.Append("    <Principal id=\"Author\">\r\n");
        if (!string.IsNullOrEmpty(trimmedUserId))
        {
            sb.Append($"      <UserId>{XmlEscape(trimmedUserId)}</UserId>\r\n");
        }

        sb.Append("      <LogonType>InteractiveToken</LogonType>\r\n");
        sb.Append("      <RunLevel>LeastPrivilege</RunLevel>\r\n");
        sb.Append("    </Principal>\r\n");
        sb.Append("  </Principals>\r\n");
        sb.Append("  <Settings>\r\n");
        sb.Append("    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n");
        sb.Append("    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n");
        sb.Append("    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n");
        sb.Append("    <AllowHardTerminate>true</AllowHardTerminate>\r\n");
        sb.Append("    <StartWhenAvailable>true</StartWhenAvailable>\r\n");
        sb.Append("    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\r\n");
        sb.Append("    <IdleSettings>\r\n");
        sb.Append("      <StopOnIdleEnd>false</StopOnIdleEnd>\r\n");
        sb.Append("      <RestartOnIdle>false</RestartOnIdle>\r\n");
        sb.Append("    </IdleSettings>\r\n");
        sb.Append("    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n");
        sb.Append("    <Enabled>true</Enabled>\r\n");
        sb.Append("    <Hidden>true</Hidden>\r\n");
        sb.Append("    <RunOnlyIfIdle>false</RunOnlyIfIdle>\r\n");
        sb.Append("    <WakeToRun>false</WakeToRun>\r\n");
        sb.Append("    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>\r\n");
        sb.Append("    <Priority>7</Priority>\r\n");
        sb.Append("  </Settings>\r\n");
        sb.Append("  <Actions Context=\"Author\">\r\n");
        sb.Append("    <Exec>\r\n");
        sb.Append("      <Command>conhost.exe</Command>\r\n");
        sb.Append($"      <Arguments>--headless cmd.exe /d /c &quot;{escapedLauncherPath}&quot;</Arguments>\r\n");
        sb.Append("    </Exec>\r\n");
        sb.Append("  </Actions>\r\n");
        sb.Append("</Task>\r\n");
        return sb.ToString();
    }

    /// <summary>
    /// Installs (or updates) the user-level background service definition and optionally starts it immediately.
    /// </summary>
    public async Task<AgentServiceOperationResult> InstallAsync(
        AgentServiceInstallOptions options,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        var spec = ResolveSpec(options.DataDirectory, options.ProfileName, options.DotrackExecutableOverride);
        var logDir = Path.GetDirectoryName(spec.LogFilePath);
        if (!string.IsNullOrWhiteSpace(logDir))
        {
            Directory.CreateDirectory(logDir);
        }

        var content = RenderDefinition(spec, options);
        WriteTextAtomic(spec.DefinitionPath, content);

        var priorStatus = _agentControlPlane.GetStatus(options.DataDirectory);
        var priorWasAlive = priorStatus.IsAlive;
        var priorNonce = priorStatus.RuntimeState?.InstanceNonce;
        var priorStartedAt = priorStatus.RuntimeState?.StartedAt;

        switch (spec.Platform)
        {
            case ServicePlatformKind.Windows:
            {
                var taskXmlPath = ResolveWindowsTaskXmlPath(spec);
                var taskXml = RenderWindowsTaskXml(spec, _platformProvider.WindowsUserId);
                WriteTextAtomic(taskXmlPath, taskXml, Encoding.Unicode);

                var create = await _processRunner.RunAsync(
                    "schtasks",
                    ["/Create", "/F", "/TN", spec.ServiceName, "/XML", taskXmlPath],
                    cancellationToken).ConfigureAwait(false);
                if (create.ExitCode != 0)
                {
                    return Failure("install", spec, installed: false, "service_install_failed", FormatProcessError("schtasks /Create", create));
                }

                var running = false;
                int? readyPid = null;
                if (options.StartImmediately)
                {
                    var run = await _processRunner.RunAsync(
                        "schtasks",
                        ["/Run", "/TN", spec.ServiceName],
                        cancellationToken).ConfigureAwait(false);
                    if (run.ExitCode != 0)
                    {
                        return Failure("install", spec, installed: true, "service_start_failed", FormatProcessError("schtasks /Run", run));
                    }

                    var readiness = await WaitForServiceReadinessAsync(
                        "install",
                        options.DataDirectory,
                        spec,
                        priorWasAlive,
                        priorNonce,
                        priorStartedAt,
                        cancellationToken).ConfigureAwait(false);
                    if (readiness.Failure is not null)
                    {
                        return readiness.Failure;
                    }

                    readyPid = readiness.Pid;
                    running = true;
                }

                return Success(
                    "install",
                    spec,
                    installed: true,
                    running: running,
                    message: running
                        ? $"Installed and started Windows user task '{spec.ServiceName}'."
                        : $"Installed Windows user task '{spec.ServiceName}' (not started).",
                    hostingMode: running ? ControlPlaneSchema.HostingModeService : null,
                    pid: readyPid);
            }

            case ServicePlatformKind.MacOS:
            {
                // Unload any stale registration best-effort before loading updated plist.
                _ = await _processRunner.RunAsync(
                    "launchctl",
                    ["unload", "-w", spec.DefinitionPath],
                    cancellationToken).ConfigureAwait(false);

                var running = false;
                int? readyPid = null;
                if (options.StartImmediately)
                {
                    var load = await _processRunner.RunAsync(
                        "launchctl",
                        ["load", "-w", spec.DefinitionPath],
                        cancellationToken).ConfigureAwait(false);
                    if (load.ExitCode != 0)
                    {
                        return Failure("install", spec, installed: true, "service_start_failed", FormatProcessError("launchctl load", load));
                    }

                    var readiness = await WaitForServiceReadinessAsync(
                        "install",
                        options.DataDirectory,
                        spec,
                        priorWasAlive: false,
                        priorNonce,
                        priorStartedAt,
                        cancellationToken).ConfigureAwait(false);
                    if (readiness.Failure is not null)
                    {
                        return readiness.Failure;
                    }

                    readyPid = readiness.Pid;
                    running = true;
                }

                return Success(
                    "install",
                    spec,
                    installed: true,
                    running: running,
                    message: running
                        ? $"Installed and loaded macOS LaunchAgent '{spec.ServiceName}'."
                        : $"Installed macOS LaunchAgent plist '{spec.ServiceName}' (not loaded).",
                    hostingMode: running ? ControlPlaneSchema.HostingModeService : null,
                    pid: readyPid);
            }

            default:
            {
                var reload = await _processRunner.RunAsync(
                    "systemctl",
                    ["--user", "daemon-reload"],
                    cancellationToken).ConfigureAwait(false);
                if (reload.ExitCode != 0)
                {
                    if (options.StartImmediately && IsSystemdUserUnavailable(reload))
                    {
                        CleanupFileBestEffort(spec.DefinitionPath);
                        return await StartDetachedFallbackAsync(
                            options,
                            spec,
                            FormatProcessError("systemctl --user daemon-reload", reload),
                            cancellationToken).ConfigureAwait(false);
                    }

                    return Failure("install", spec, installed: true, "service_install_failed", FormatProcessError("systemctl --user daemon-reload", reload));
                }

                var enableArgs = options.StartImmediately
                    ? new[] { "--user", "enable", "--now", spec.ServiceName }
                    : new[] { "--user", "enable", spec.ServiceName };
                var enable = await _processRunner.RunAsync("systemctl", enableArgs, cancellationToken).ConfigureAwait(false);
                if (enable.ExitCode != 0)
                {
                    if (options.StartImmediately && IsSystemdUserUnavailable(enable))
                    {
                        CleanupFileBestEffort(spec.DefinitionPath);
                        return await StartDetachedFallbackAsync(
                            options,
                            spec,
                            FormatProcessError("systemctl --user enable", enable),
                            cancellationToken).ConfigureAwait(false);
                    }

                    return Failure("install", spec, installed: true, "service_install_failed", FormatProcessError("systemctl --user enable", enable));
                }

                int? readyPid = null;
                if (options.StartImmediately)
                {
                    var readiness = await WaitForServiceReadinessAsync(
                        "install",
                        options.DataDirectory,
                        spec,
                        priorWasAlive,
                        priorNonce,
                        priorStartedAt,
                        cancellationToken).ConfigureAwait(false);
                    if (readiness.Failure is not null)
                    {
                        return readiness.Failure;
                    }

                    readyPid = readiness.Pid;
                }

                return Success(
                    "install",
                    spec,
                    installed: true,
                    running: options.StartImmediately,
                    message: options.StartImmediately
                        ? $"Installed and started Linux user unit '{spec.ServiceName}'."
                        : $"Installed and enabled Linux user unit '{spec.ServiceName}' (not started).",
                    hostingMode: options.StartImmediately ? ControlPlaneSchema.HostingModeService : null,
                    pid: readyPid);
            }
        }
    }

    /// <summary>
    /// Starts the mirror agent as a terminal-independent detached background process on Linux environments
    /// where <c>systemctl</c> or a user <c>systemd</c> D-Bus session is unavailable.
    /// </summary>
    public async Task<AgentServiceOperationResult> StartDetachedFallbackAsync(
        AgentServiceInstallOptions options,
        AgentServiceSpec? spec = null,
        string? fallbackReason = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        var resolvedSpec = spec ?? ResolveSpec(options.DataDirectory, options.ProfileName, options.DotrackExecutableOverride);
        var logDir = Path.GetDirectoryName(resolvedSpec.LogFilePath);
        if (!string.IsNullOrWhiteSpace(logDir))
        {
            Directory.CreateDirectory(logDir);
        }

        var priorState = _agentControlPlane.GetStatus(options.DataDirectory).RuntimeState;
        var priorNonce = priorState?.InstanceNonce;
        var priorStartedAt = priorState?.StartedAt;

        var environment = BuildServiceEnvironment(resolvedSpec.Platform, ControlPlaneSchema.HostingModeDetached);

        var request = new DetachedProcessRequest(
            resolvedSpec.DotrackExecutable,
            BuildAgentArguments(resolvedSpec.Profile, options),
            resolvedSpec.LogFilePath,
            environment);

        var launch = await _detachedLauncher(request, cancellationToken).ConfigureAwait(false);
        if (!launch.Started)
        {
            var reasonSuffix = string.IsNullOrWhiteSpace(fallbackReason) ? string.Empty : $" (fallback from: {fallbackReason})";
            return Failure(
                "install",
                resolvedSpec,
                installed: false,
                "service_install_failed",
                $"Failed to start detached background agent: {launch.ErrorMessage ?? "unknown error"}{reasonSuffix}",
                hostingMode: ControlPlaneSchema.HostingModeDetached,
                fallbackUsed: true);
        }

        var deadline = DateTimeOffset.UtcNow + _detachedReadyTimeout;
        while (true)
        {
            var status = _agentControlPlane.GetStatus(options.DataDirectory);
            var runtime = status.RuntimeState;
            if (status.IsAlive && runtime is not null && IsNewDetachedRuntime(runtime, launch.Pid, priorNonce, priorStartedAt))
            {
                return Success(
                    "install",
                    resolvedSpec,
                    installed: false,
                    running: true,
                    message: $"Linux user systemd unavailable; started detached background agent (PID {runtime.Pid}, log: {resolvedSpec.LogFilePath}).",
                    hostingMode: ControlPlaneSchema.HostingModeDetached,
                    fallbackUsed: true,
                    pid: runtime.Pid);
            }

            if (launch.HasExitedEarly?.Invoke() == true)
            {
                return BuildDetachedStartupFailure(options.DataDirectory, resolvedSpec, "Detached agent exited immediately during startup.", launch.Pid);
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                break;
            }

            await _delayAsync(_detachedPollInterval, cancellationToken).ConfigureAwait(false);
        }

        return BuildDetachedStartupFailure(
            options.DataDirectory,
            resolvedSpec,
            $"Timed out after {_detachedReadyTimeout.TotalSeconds:0.#}s waiting for detached agent runtime-state.json readiness.",
            launch.Pid);
    }

    /// <summary>
    /// Starts an already-installed user-level background service.
    /// </summary>
    public async Task<AgentServiceOperationResult> StartAsync(
        string dataDirectory,
        string? profileName,
        CancellationToken cancellationToken = default)
    {
        var spec = ResolveSpec(dataDirectory, profileName);
        if (!File.Exists(spec.DefinitionPath))
        {
            return Failure(
                "start",
                spec,
                installed: false,
                "service_not_installed",
                $"Service definition '{spec.DefinitionPath}' is not installed. Run 'dotrack mirror service install' first.");
        }

        var priorStatus = _agentControlPlane.GetStatus(dataDirectory);
        var priorWasAlive = priorStatus.IsAlive;
        var priorNonce = priorStatus.RuntimeState?.InstanceNonce;
        var priorStartedAt = priorStatus.RuntimeState?.StartedAt;

        ServiceProcessResult res;
        switch (spec.Platform)
        {
            case ServicePlatformKind.Windows:
                res = await _processRunner.RunAsync("schtasks", ["/Run", "/TN", spec.ServiceName], cancellationToken).ConfigureAwait(false);
                break;

            case ServicePlatformKind.MacOS:
                res = await _processRunner.RunAsync("launchctl", ["load", "-w", spec.DefinitionPath], cancellationToken).ConfigureAwait(false);
                if (res.ExitCode == 0)
                {
                    _ = await _processRunner.RunAsync("launchctl", ["start", spec.ServiceName], cancellationToken).ConfigureAwait(false);
                }

                break;

            default:
                res = await _processRunner.RunAsync("systemctl", ["--user", "start", spec.ServiceName], cancellationToken).ConfigureAwait(false);
                break;
        }

        if (res.ExitCode != 0)
        {
            return Failure("start", spec, installed: true, "service_start_failed", FormatProcessError("service start", res));
        }

        var readiness = await WaitForServiceReadinessAsync(
            "start",
            dataDirectory,
            spec,
            priorWasAlive,
            priorNonce,
            priorStartedAt,
            cancellationToken).ConfigureAwait(false);
        if (readiness.Failure is not null)
        {
            return readiness.Failure;
        }

        return Success(
            "start",
            spec,
            installed: true,
            running: true,
            $"Started user-level service '{spec.ServiceName}'.",
            hostingMode: ControlPlaneSchema.HostingModeService,
            pid: readiness.Pid);
    }

    /// <summary>
    /// Gracefully stops the running agent via <see cref="IAgentControlPlane.StopAgent"/> and invokes the OS user service stop command.
    /// </summary>
    public async Task<AgentServiceOperationResult> StopAsync(
        string dataDirectory,
        string? profileName,
        CancellationToken cancellationToken = default)
    {
        var spec = ResolveSpec(dataDirectory, profileName);
        var controlStatus = _agentControlPlane.GetStatus(dataDirectory);
        var isDetached = controlStatus.IsAlive &&
            string.Equals(controlStatus.RuntimeState?.HostingMode, ControlPlaneSchema.HostingModeDetached, StringComparison.OrdinalIgnoreCase);
        var gracefulRequested = TryRequestGracefulStop(dataDirectory);
        var installed = File.Exists(spec.DefinitionPath);

        if (isDetached)
        {
            return Success(
                "stop",
                spec,
                installed: installed,
                running: false,
                message: $"Requested graceful stop for detached mirror agent (PID {controlStatus.RuntimeState?.Pid}).",
                gracefulStopRequested: gracefulRequested,
                hostingMode: ControlPlaneSchema.HostingModeDetached,
                pid: controlStatus.RuntimeState?.Pid);
        }

        ServiceProcessResult res;
        switch (spec.Platform)
        {
            case ServicePlatformKind.Windows:
                res = await _processRunner.RunAsync("schtasks", ["/End", "/TN", spec.ServiceName], cancellationToken).ConfigureAwait(false);
                break;

            case ServicePlatformKind.MacOS:
                res = await _processRunner.RunAsync("launchctl", ["stop", spec.ServiceName], cancellationToken).ConfigureAwait(false);
                break;

            default:
                res = await _processRunner.RunAsync("systemctl", ["--user", "stop", spec.ServiceName], cancellationToken).ConfigureAwait(false);
                break;
        }

        if (res.ExitCode != 0 && !gracefulRequested)
        {
            return Failure("stop", spec, installed, "service_stop_failed", FormatProcessError("service stop", res), gracefulRequested);
        }

        return Success(
            "stop",
            spec,
            installed: installed,
            running: false,
            message: $"Stopped user-level service '{spec.ServiceName}'.",
            gracefulStopRequested: gracefulRequested,
            hostingMode: controlStatus.RuntimeState?.HostingMode ?? ControlPlaneSchema.HostingModeService,
            pid: controlStatus.RuntimeState?.Pid);
    }

    /// <summary>
    /// Gracefully stops, unregisters, and deletes the user-level background service definition.
    /// </summary>
    public async Task<AgentServiceOperationResult> UninstallAsync(
        string dataDirectory,
        string? profileName,
        CancellationToken cancellationToken = default)
    {
        var spec = ResolveSpec(dataDirectory, profileName);
        var gracefulRequested = TryRequestGracefulStop(dataDirectory);

        switch (spec.Platform)
        {
            case ServicePlatformKind.Windows:
                _ = await _processRunner.RunAsync("schtasks", ["/End", "/TN", spec.ServiceName], cancellationToken).ConfigureAwait(false);
                _ = await _processRunner.RunAsync("schtasks", ["/Delete", "/F", "/TN", spec.ServiceName], cancellationToken).ConfigureAwait(false);
                break;

            case ServicePlatformKind.MacOS:
                _ = await _processRunner.RunAsync("launchctl", ["unload", "-w", spec.DefinitionPath], cancellationToken).ConfigureAwait(false);
                break;

            default:
                _ = await _processRunner.RunAsync("systemctl", ["--user", "disable", "--now", spec.ServiceName], cancellationToken).ConfigureAwait(false);
                break;
        }

        if (File.Exists(spec.DefinitionPath))
        {
            File.Delete(spec.DefinitionPath);
        }

        if (spec.Platform == ServicePlatformKind.Windows)
        {
            var taskXmlPath = ResolveWindowsTaskXmlPath(spec);
            if (File.Exists(taskXmlPath))
            {
                File.Delete(taskXmlPath);
            }
        }

        if (spec.Platform == ServicePlatformKind.Linux)
        {
            _ = await _processRunner.RunAsync("systemctl", ["--user", "daemon-reload"], cancellationToken).ConfigureAwait(false);
        }

        return Success(
            "uninstall",
            spec,
            installed: false,
            running: false,
            message: $"Uninstalled user-level service '{spec.ServiceName}'.",
            gracefulStopRequested: gracefulRequested);
    }

    /// <summary>
    /// Queries OS user-level service status and merges it with <see cref="IAgentControlPlane.GetStatus"/>.
    /// </summary>
    public async Task<AgentServiceStatusResult> GetStatusAsync(
        string dataDirectory,
        string? profileName,
        CancellationToken cancellationToken = default)
    {
        var spec = ResolveSpec(dataDirectory, profileName);
        var controlStatus = _agentControlPlane.GetStatus(dataDirectory);
        var definitionExists = File.Exists(spec.DefinitionPath);

        bool installed;
        bool running;
        string serviceState;

        switch (spec.Platform)
        {
            case ServicePlatformKind.Windows:
            {
                var query = await _processRunner.RunAsync(
                    "schtasks",
                    ["/Query", "/TN", spec.ServiceName, "/FO", "LIST"],
                    cancellationToken).ConfigureAwait(false);
                installed = query.ExitCode == 0 || definitionExists;
                if (query.ExitCode != 0)
                {
                    running = false;
                    serviceState = definitionExists ? "unregistered" : "not_installed";
                }
                else
                {
                    running = IsWindowsScheduledTaskRunning(query.StandardOutput);
                    serviceState = running ? "running" : "ready";
                }

                break;
            }

            case ServicePlatformKind.MacOS:
            {
                var list = await _processRunner.RunAsync(
                    "launchctl",
                    ["list", spec.ServiceName],
                    cancellationToken).ConfigureAwait(false);
                installed = definitionExists || list.ExitCode == 0;
                if (list.ExitCode != 0)
                {
                    running = false;
                    serviceState = definitionExists ? "unloaded" : "not_installed";
                }
                else
                {
                    running = list.StandardOutput.Contains("\"PID\"", StringComparison.OrdinalIgnoreCase) ||
                              list.StandardOutput.Contains("PID =", StringComparison.OrdinalIgnoreCase);
                    serviceState = running ? "running" : "loaded";
                }

                break;
            }

            default:
            {
                var isDetachedAlive = controlStatus.IsAlive &&
                    string.Equals(controlStatus.RuntimeState?.HostingMode, ControlPlaneSchema.HostingModeDetached, StringComparison.OrdinalIgnoreCase);
                if (!definitionExists && isDetachedAlive)
                {
                    installed = false;
                    running = false;
                    serviceState = ControlPlaneSchema.HostingModeDetached;
                    break;
                }

                var active = await _processRunner.RunAsync(
                    "systemctl",
                    ["--user", "is-active", spec.ServiceName],
                    cancellationToken).ConfigureAwait(false);
                var raw = active.StandardOutput.Trim().ToLowerInvariant();
                installed = definitionExists || (active.ExitCode == 0);
                running = active.ExitCode == 0 && string.Equals(raw, "active", StringComparison.Ordinal);
                serviceState = !installed
                    ? (isDetachedAlive ? ControlPlaneSchema.HostingModeDetached : "not_installed")
                    : string.IsNullOrEmpty(raw)
                        ? (running ? "active" : (IsSystemdUserUnavailable(active) ? "unavailable" : "inactive"))
                        : raw;
                break;
            }
        }

        var effectiveHostingMode = controlStatus.IsAlive
            ? (controlStatus.RuntimeState?.HostingMode ?? (running ? ControlPlaneSchema.HostingModeService : null))
            : (running ? ControlPlaneSchema.HostingModeService : null);

        return new AgentServiceStatusResult
        {
            SchemaVersion = ControlPlaneSchema.CurrentVersion,
            Ok = true,
            Platform = spec.PlatformName,
            Profile = spec.Profile,
            ServiceName = spec.ServiceName,
            DefinitionPath = spec.DefinitionPath,
            LogFilePath = spec.LogFilePath,
            Installed = installed,
            ServiceRunning = running,
            ServiceState = serviceState,
            AgentAlive = controlStatus.IsAlive,
            HostingMode = effectiveHostingMode,
            RuntimeState = controlStatus.RuntimeState,
            ActiveSessionCount = controlStatus.ActiveSessions.Count,
        };
    }

    /// <summary>
    /// Reads the trailing <paramref name="tailLines"/> lines from the background agent log file using shared read access.
    /// </summary>
    public AgentServiceLogsResult ReadLogs(string dataDirectory, string? profileName, int tailLines = 50)
    {
        var spec = ResolveSpec(dataDirectory, profileName);
        var clampedLines = Math.Clamp(tailLines, 1, 5000);

        if (!File.Exists(spec.LogFilePath))
        {
            return new AgentServiceLogsResult
            {
                SchemaVersion = ControlPlaneSchema.CurrentVersion,
                Ok = true,
                Profile = spec.Profile,
                LogFilePath = spec.LogFilePath,
                Exists = false,
                LineCount = 0,
                Lines = [],
            };
        }

        var buffer = new Queue<string>(clampedLines);
        using (var stream = new FileStream(spec.LogFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(stream, Utf8NoBom, detectEncodingFromByteOrderMarks: true))
        {
            while (reader.ReadLine() is { } line)
            {
                if (buffer.Count == clampedLines)
                {
                    buffer.Dequeue();
                }

                buffer.Enqueue(line);
            }
        }

        var resultLines = buffer.ToArray();
        return new AgentServiceLogsResult
        {
            SchemaVersion = ControlPlaneSchema.CurrentVersion,
            Ok = true,
            Profile = spec.Profile,
            LogFilePath = spec.LogFilePath,
            Exists = true,
            LineCount = resultLines.Length,
            Lines = resultLines,
        };
    }

    internal static bool IsSystemdUserUnavailable(ServiceProcessResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (result.ExitCode == 0)
        {
            return false;
        }

        if (result.ExitCode == 127)
        {
            return true;
        }

        var combined = $"{result.StandardError}\n{result.StandardOutput}";
        if (string.IsNullOrWhiteSpace(combined))
        {
            return false;
        }

        return combined.Contains("not found", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("No such file or directory", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("Failed to connect to bus", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("Failed to connect to user scope bus", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("System has not been booted with systemd", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("DBUS_SESSION_BUS_ADDRESS", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("XDG_RUNTIME_DIR", StringComparison.OrdinalIgnoreCase)
            || combined.Contains("No medium found", StringComparison.OrdinalIgnoreCase)
            || (combined.Contains("Failed to connect to", StringComparison.OrdinalIgnoreCase)
                && combined.Contains("bus", StringComparison.OrdinalIgnoreCase))
            || (combined.Contains("is not running", StringComparison.OrdinalIgnoreCase)
                && combined.Contains("systemd", StringComparison.OrdinalIgnoreCase));
    }

    internal const string DetachedLaunchScript =
        "log=\"$1\"\n" +
        "shift\n" +
        "if command -v setsid >/dev/null 2>&1; then\n" +
        "  setsid \"$@\" </dev/null >>\"$log\" 2>&1 &\n" +
        "elif command -v nohup >/dev/null 2>&1; then\n" +
        "  nohup \"$@\" </dev/null >>\"$log\" 2>&1 &\n" +
        "else\n" +
        "  trap '' HUP\n" +
        "  \"$@\" </dev/null >>\"$log\" 2>&1 &\n" +
        "fi\n" +
        "echo $!\n";

    internal static async Task<DetachedProcessStartResult> StartDetachedProcessDefaultAsync(
        DetachedProcessRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (OperatingSystem.IsWindows())
        {
            return new DetachedProcessStartResult(
                Started: false,
                Pid: null,
                ErrorMessage: "Detached Unix fallback is only supported on Linux/Unix hosts.");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = "/bin/sh",
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        startInfo.ArgumentList.Add("-c");
        startInfo.ArgumentList.Add(DetachedLaunchScript);
        startInfo.ArgumentList.Add("_");
        startInfo.ArgumentList.Add(request.LogFilePath);
        startInfo.ArgumentList.Add(request.Executable);
        foreach (var arg in request.Arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        foreach (var (key, value) in request.EnvironmentVariables)
        {
            startInfo.Environment[key] = value;
        }

        try
        {
            using var wrapper = Process.Start(startInfo);
            if (wrapper is null)
            {
                return new DetachedProcessStartResult(Started: false, Pid: null, ErrorMessage: "Failed to spawn /bin/sh detached launcher.");
            }

            var stdoutTask = wrapper.StandardOutput.ReadToEndAsync(cancellationToken);
            var stderrTask = wrapper.StandardError.ReadToEndAsync(cancellationToken);
            await wrapper.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            var stdout = (await stdoutTask.ConfigureAwait(false)).Trim();
            var stderr = (await stderrTask.ConfigureAwait(false)).Trim();

            if (wrapper.ExitCode != 0)
            {
                var detail = string.IsNullOrWhiteSpace(stderr) ? $"exit code {wrapper.ExitCode}" : stderr;
                return new DetachedProcessStartResult(Started: false, Pid: null, ErrorMessage: detail);
            }

            int? pid = int.TryParse(stdout, out var parsedPid) && parsedPid > 0 ? parsedPid : null;
            return new DetachedProcessStartResult(Started: true, Pid: pid, ErrorMessage: null);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return new DetachedProcessStartResult(Started: false, Pid: null, ErrorMessage: ex.Message);
        }
    }

    private static bool IsNewRuntime(
        AgentRuntimeState runtime,
        string? priorNonce,
        string? priorStartedAt)
    {
        if (!string.IsNullOrWhiteSpace(runtime.InstanceNonce) &&
            !string.Equals(runtime.InstanceNonce, priorNonce, StringComparison.Ordinal))
        {
            return true;
        }

        return !string.IsNullOrWhiteSpace(runtime.StartedAt) &&
               !string.Equals(runtime.StartedAt, priorStartedAt, StringComparison.Ordinal);
    }

    private static bool IsNewDetachedRuntime(
        AgentRuntimeState runtime,
        int? launchedPid,
        string? priorNonce,
        string? priorStartedAt)
    {
        if (launchedPid.HasValue && runtime.Pid == launchedPid.Value)
        {
            return true;
        }

        if (IsNewRuntime(runtime, priorNonce, priorStartedAt))
        {
            return true;
        }

        return string.Equals(runtime.HostingMode, ControlPlaneSchema.HostingModeDetached, StringComparison.OrdinalIgnoreCase) &&
               !string.Equals(runtime.StartedAt, priorStartedAt, StringComparison.Ordinal);
    }

    private async Task<(int? Pid, AgentServiceOperationResult? Failure)> WaitForServiceReadinessAsync(
        string action,
        string dataDirectory,
        AgentServiceSpec spec,
        bool priorWasAlive,
        string? priorNonce,
        string? priorStartedAt,
        CancellationToken cancellationToken)
    {
        if (_serviceReadyTimeout <= TimeSpan.Zero)
        {
            return (null, null);
        }

        var deadline = DateTimeOffset.UtcNow + _serviceReadyTimeout;
        while (true)
        {
            var status = _agentControlPlane.GetStatus(dataDirectory);
            var runtime = status.RuntimeState;

            if (runtime is not null &&
                string.Equals(runtime.State, "stopped", StringComparison.OrdinalIgnoreCase) &&
                IsNewRuntime(runtime, priorNonce, priorStartedAt))
            {
                return (
                    null,
                    BuildServiceStartupFailure(
                        action,
                        dataDirectory,
                        spec,
                        $"Background service '{spec.ServiceName}' exited immediately during startup.",
                        runtime.Pid));
            }

            if (status.IsAlive &&
                runtime is not null &&
                (IsNewRuntime(runtime, priorNonce, priorStartedAt) || priorWasAlive))
            {
                return (runtime.Pid, null);
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                break;
            }

            await _delayAsync(_detachedPollInterval, cancellationToken).ConfigureAwait(false);
        }

        return (
            null,
            BuildServiceStartupFailure(
                action,
                dataDirectory,
                spec,
                $"Background service '{spec.ServiceName}' did not report a healthy agent runtime within {_serviceReadyTimeout.TotalSeconds:0.#}s.",
                pid: null));
    }

    private AgentServiceOperationResult BuildServiceStartupFailure(
        string action,
        string dataDirectory,
        AgentServiceSpec spec,
        string reason,
        int? pid)
    {
        var logs = ReadLogs(dataDirectory, spec.Profile, DetachedFailureLogTailLines);
        var tail = logs.Exists && logs.Lines.Count > 0
            ? $"\nLog tail ({spec.LogFilePath}):\n{string.Join('\n', logs.Lines)}"
            : $"\nLog path: {spec.LogFilePath}";

        return Failure(
            action,
            spec,
            installed: true,
            "service_start_failed",
            $"{reason}{tail}\nInspect logs with 'dotrack mirror service logs' or remove the service with 'dotrack mirror service uninstall'.",
            hostingMode: ControlPlaneSchema.HostingModeService,
            pid: pid);
    }

    private Dictionary<string, string> BuildServiceEnvironment(ServicePlatformKind platform, string hostingMode)
    {
        var env = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [ControlPlaneSchema.HostingModeEnvVar] = hostingMode,
        };

        var dotrackHome = SanitizeSingleLineEnvValue(_platformProvider.DotrackHomeOverride);
        if (!string.IsNullOrEmpty(dotrackHome))
        {
            env["DOTRACK_HOME"] = dotrackHome;
        }

        var source = _platformProvider.ServiceEnvironmentVariables;
        if (source is null || source.Count == 0)
        {
            return env;
        }

        foreach (var key in CommonAllowedServiceEnvKeys)
        {
            TryAddAllowlistedEnv(env, source, key);
        }

        if (platform == ServicePlatformKind.Windows)
        {
            TryAddAllowlistedEnv(env, source, "DOTNET_ROOT(x86)");
        }
        else
        {
            TryAddAllowlistedEnv(env, source, "PATH");
        }

        return env;
    }

    private static void TryAddAllowlistedEnv(
        Dictionary<string, string> target,
        IReadOnlyDictionary<string, string> source,
        string key)
    {
        if (target.ContainsKey(key))
        {
            return;
        }

        if (!source.TryGetValue(key, out var rawValue))
        {
            return;
        }

        var value = SanitizeSingleLineEnvValue(rawValue);
        if (!string.IsNullOrEmpty(value))
        {
            target[key] = value;
        }
    }

    private static string? SanitizeSingleLineEnvValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.IndexOfAny(['\r', '\n', '\0']) >= 0 ? null : trimmed;
    }

    private AgentServiceOperationResult BuildDetachedStartupFailure(
        string dataDirectory,
        AgentServiceSpec spec,
        string reason,
        int? pid)
    {
        var logs = ReadLogs(dataDirectory, spec.Profile, DetachedFailureLogTailLines);
        var tail = logs.Exists && logs.Lines.Count > 0
            ? $"\nLog tail ({spec.LogFilePath}):\n{string.Join('\n', logs.Lines)}"
            : $"\nLog path: {spec.LogFilePath}";

        return Failure(
            "install",
            spec,
            installed: false,
            "service_start_failed",
            $"{reason}{tail}",
            hostingMode: ControlPlaneSchema.HostingModeDetached,
            fallbackUsed: true,
            pid: pid);
    }

    private static void CleanupFileBestEffort(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup of unused unit file when falling back to detached mode.
        }
    }

    internal static bool IsWindowsScheduledTaskRunning(string? queryOutput)
    {
        if (string.IsNullOrWhiteSpace(queryOutput))
        {
            return false;
        }

        using var reader = new StringReader(queryOutput);
        while (reader.ReadLine() is { } line)
        {
            var colonIndex = line.IndexOfAny([':', '：']);
            if (colonIndex < 0 || colonIndex + 1 >= line.Length)
            {
                continue;
            }

            var value = line[(colonIndex + 1)..].Trim();
            if (WindowsTaskRunningStates.Contains(value))
            {
                return true;
            }
        }

        return false;
    }

    private bool TryRequestGracefulStop(string dataDirectory)
    {
        try
        {
            var status = _agentControlPlane.GetStatus(dataDirectory);
            if (!status.IsAlive)
            {
                return false;
            }

            _ = _agentControlPlane.StopAgent(dataDirectory);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static IReadOnlyList<string> BuildAgentArguments(string profile, AgentServiceInstallOptions options)
    {
        var args = new List<string>
        {
            "--profile",
            profile,
            "mirror",
            "up",
            "--no-join-code",
            "--skip-probe",
        };

        if (!string.IsNullOrWhiteSpace(options.RelayUrl))
        {
            args.Add("--relay");
            args.Add(options.RelayUrl.Trim().TrimEnd('/'));
        }

        if (!string.IsNullOrWhiteSpace(options.AgentId))
        {
            args.Add("--agent-id");
            args.Add(options.AgentId.Trim());
        }

        if (!string.IsNullOrWhiteSpace(options.WorkDir))
        {
            args.Add("--workdir");
            args.Add(options.WorkDir.Trim());
        }

        if (!string.IsNullOrWhiteSpace(options.PolicyFile))
        {
            args.Add("--policy-file");
            args.Add(options.PolicyFile.Trim());
        }

        if (options.RequireE2ee)
        {
            args.Add("--require-e2ee");
        }

        if (options.NoShell)
        {
            args.Add("--no-shell");
        }

        if (options.AllowCleartextFallback)
        {
            args.Add("--allow-cleartext-fallback");
        }

        AppendRepeatedOption(args, "--allow", options.AllowCommands);
        AppendRepeatedOption(args, "--deny", options.DenyCommands);
        AppendRepeatedOption(args, "--allow-cwd", options.AllowCwds);
        AppendRepeatedOption(args, "--allow-env", options.AllowEnvKeys);
        AppendRepeatedOption(args, "--tag", options.Tags);
        AppendRepeatedOption(args, "--expose", options.ExposeTools);

        return args;
    }

    private static void AppendRepeatedOption(List<string> args, string optionName, IReadOnlyList<string>? values)
    {
        if (values is null || values.Count == 0)
        {
            return;
        }

        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                args.Add(optionName);
                args.Add(value.Trim());
            }
        }
    }

    private static string RenderWindowsLauncher(
        AgentServiceSpec spec,
        IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string> environment)
    {
        var logDir = Path.GetDirectoryName(spec.LogFilePath) ?? string.Empty;
        var sb = new StringBuilder();
        sb.Append("@echo off\r\n");
        sb.Append("rem Managed by Dotrack Mirror service (schemaVersion=1)\r\n");
        sb.Append("setlocal\r\n");
        if (!string.IsNullOrWhiteSpace(logDir))
        {
            sb.Append($"if not exist \"{EscapeCmdDoubleQuoted(logDir)}\" mkdir \"{EscapeCmdDoubleQuoted(logDir)}\"\r\n");
        }

        foreach (var (key, value) in environment)
        {
            sb.Append($"set \"{EscapeCmdEnvValue(key)}={EscapeCmdEnvValue(value)}\"\r\n");
        }

        sb.Append($"\"{EscapeCmdDoubleQuoted(spec.DotrackExecutable)}\"");
        foreach (var arg in args)
        {
            sb.Append(' ');
            sb.Append(FormatCmdArg(arg));
        }

        sb.Append($" >> \"{EscapeCmdDoubleQuoted(spec.LogFilePath)}\" 2>&1\r\n");
        return sb.ToString();
    }

    private static string RenderLinuxSystemdUnit(
        AgentServiceSpec spec,
        IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string> environment)
    {
        var sb = new StringBuilder();
        sb.Append("[Unit]\n");
        sb.Append($"Description=Dotrack Mirror Agent ({spec.Profile})\n");
        sb.Append("After=network-online.target\n");
        sb.Append("Wants=network-online.target\n\n");
        sb.Append("[Service]\n");
        sb.Append("Type=simple\n");
        foreach (var (key, value) in environment)
        {
            sb.Append($"Environment=\"{EscapeSystemdValue(key)}={EscapeSystemdValue(value)}\"\n");
        }

        sb.Append($"ExecStart=\"{EscapeSystemdValue(spec.DotrackExecutable)}\"");
        foreach (var arg in args)
        {
            sb.Append(' ');
            sb.Append($"\"{EscapeSystemdValue(arg)}\"");
        }

        sb.Append('\n');
        sb.Append("Restart=on-failure\n");
        sb.Append("RestartSec=5\n");
        sb.Append($"StandardOutput=append:{spec.LogFilePath}\n");
        sb.Append($"StandardError=append:{spec.LogFilePath}\n\n");
        sb.Append("[Install]\n");
        sb.Append("WantedBy=default.target\n");
        return sb.ToString();
    }

    private static string RenderMacOsPlist(
        AgentServiceSpec spec,
        IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string> environment)
    {
        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n");
        sb.Append("<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n");
        sb.Append("<plist version=\"1.0\">\n");
        sb.Append("<dict>\n");
        sb.Append("  <key>Label</key>\n");
        sb.Append($"  <string>{XmlEscape(spec.ServiceName)}</string>\n");
        sb.Append("  <key>ProgramArguments</key>\n");
        sb.Append("  <array>\n");
        sb.Append($"    <string>{XmlEscape(spec.DotrackExecutable)}</string>\n");
        foreach (var arg in args)
        {
            sb.Append($"    <string>{XmlEscape(arg)}</string>\n");
        }

        sb.Append("  </array>\n");
        sb.Append("  <key>EnvironmentVariables</key>\n");
        sb.Append("  <dict>\n");
        foreach (var (key, value) in environment)
        {
            sb.Append($"    <key>{XmlEscape(key)}</key>\n");
            sb.Append($"    <string>{XmlEscape(value)}</string>\n");
        }

        sb.Append("  </dict>\n");

        sb.Append("  <key>RunAtLoad</key>\n");
        sb.Append("  <true/>\n");
        sb.Append("  <key>KeepAlive</key>\n");
        sb.Append("  <true/>\n");
        sb.Append("  <key>StandardOutPath</key>\n");
        sb.Append($"  <string>{XmlEscape(spec.LogFilePath)}</string>\n");
        sb.Append("  <key>StandardErrorPath</key>\n");
        sb.Append($"  <string>{XmlEscape(spec.LogFilePath)}</string>\n");
        sb.Append("</dict>\n");
        sb.Append("</plist>\n");
        return sb.ToString();
    }

    private static void WriteTextAtomic(string path, string content) =>
        WriteTextAtomic(path, content, Utf8NoBom);

    private static void WriteTextAtomic(string path, string content, Encoding encoding)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmpPath = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            File.WriteAllText(tmpPath, content, encoding);
            File.Move(tmpPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmpPath))
            {
                try
                {
                    File.Delete(tmpPath);
                }
                catch
                {
                    // Best-effort temp cleanup.
                }
            }
        }
    }

    private static string FormatCmdArg(string value)
    {
        return value.Any(static c => char.IsWhiteSpace(c) || c is '"' or '&' or '|' or '<' or '>' or '^')
            ? $"\"{EscapeCmdDoubleQuoted(value)}\""
            : value;
    }

    private static string EscapeCmdDoubleQuoted(string value) =>
        value.Replace("\"", "\"\"", StringComparison.Ordinal);

    private static string EscapeCmdEnvValue(string value) =>
        value.Replace("%", "%%", StringComparison.Ordinal).Replace("\"", "\"\"", StringComparison.Ordinal);

    private static string EscapeSystemdValue(string value) =>
        value
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("\"", "\\\"", StringComparison.Ordinal)
            .Replace("%", "%%", StringComparison.Ordinal);

    private static string XmlEscape(string value) =>
        SecurityElement.Escape(value) ?? value;

    private static string FormatProcessError(string action, ServiceProcessResult res)
    {
        var detail = !string.IsNullOrWhiteSpace(res.StandardError)
            ? res.StandardError.Trim()
            : !string.IsNullOrWhiteSpace(res.StandardOutput)
                ? res.StandardOutput.Trim()
                : $"exit code {res.ExitCode}";
        return $"{action} failed (exit={res.ExitCode}): {detail}";
    }

    private static AgentServiceOperationResult Success(
        string action,
        AgentServiceSpec spec,
        bool installed,
        bool running,
        string message,
        bool gracefulStopRequested = false,
        string? hostingMode = null,
        bool fallbackUsed = false,
        int? pid = null) => new()
        {
            SchemaVersion = ControlPlaneSchema.CurrentVersion,
            Ok = true,
            Action = action,
            Platform = spec.PlatformName,
            Profile = spec.Profile,
            ServiceName = spec.ServiceName,
            DefinitionPath = spec.DefinitionPath,
            LogFilePath = spec.LogFilePath,
            Installed = installed,
            Running = running,
            GracefulStopRequested = gracefulStopRequested,
            HostingMode = hostingMode,
            FallbackUsed = fallbackUsed,
            Pid = pid,
            Message = message,
        };

    private static AgentServiceOperationResult Failure(
        string action,
        AgentServiceSpec spec,
        bool installed,
        string errorCode,
        string message,
        bool gracefulStopRequested = false,
        string? hostingMode = null,
        bool fallbackUsed = false,
        int? pid = null) => new()
        {
            SchemaVersion = ControlPlaneSchema.CurrentVersion,
            Ok = false,
            Action = action,
            Platform = spec.PlatformName,
            Profile = spec.Profile,
            ServiceName = spec.ServiceName,
            DefinitionPath = spec.DefinitionPath,
            LogFilePath = spec.LogFilePath,
            Installed = installed,
            Running = false,
            GracefulStopRequested = gracefulStopRequested,
            HostingMode = hostingMode,
            FallbackUsed = fallbackUsed,
            Pid = pid,
            ErrorCode = errorCode,
            Message = message,
        };
}

internal sealed record DetachedProcessRequest(
    string Executable,
    IReadOnlyList<string> Arguments,
    string LogFilePath,
    IReadOnlyDictionary<string, string> EnvironmentVariables);

internal sealed record DetachedProcessStartResult(
    bool Started,
    int? Pid,
    string? ErrorMessage,
    Func<bool>? HasExitedEarly = null);
