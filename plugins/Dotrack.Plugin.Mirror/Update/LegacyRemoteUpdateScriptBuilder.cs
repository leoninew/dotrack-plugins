using System.Security;
using Dotrack.Plugin.Mirror.Templates;

namespace Dotrack.Plugin.Mirror.Update;

/// <summary>
/// Parameters describing a legacy remote host upgrade performed via detached scripts
/// when the remote agent does not yet support <c>dotrack mirror update</c>.
/// </summary>
public sealed record LegacyRemoteUpdateScriptRequest
{
    /// <summary>Unique update identifier.</summary>
    public required string UpdateId { get; init; }

    /// <summary>Normalized remote OS (<c>windows</c>, <c>macos</c>, or <c>linux</c>).</summary>
    public required string Os { get; init; }

    /// <summary>Remote runtime identifier (for example <c>win-x64</c>, <c>osx-arm64</c>, or <c>linux-x64</c>).</summary>
    public required string Rid { get; init; }

    /// <summary>Target plugin version (without leading <c>v</c>).</summary>
    public required string TargetVersion { get; init; }

    /// <summary>Relative or absolute path to the pushed archive on the remote host.</summary>
    public required string RemoteArchivePath { get; init; }

    /// <summary>Expected lowercase SHA-256 hex digest of the pushed archive.</summary>
    public required string ExpectedSha256 { get; init; }

    /// <summary>Relative or absolute temporary staging directory on the remote host.</summary>
    public required string RemoteStageDir { get; init; }

    /// <summary>Remote host binary path (for example <c>dotrack.exe</c> or <c>/opt/dotrack/dotrack</c>).</summary>
    public string? HostBinaryPath { get; init; }

    /// <summary>Remote installation application directory.</summary>
    public string? AppDirectory { get; init; }

    /// <summary>Optional symlink path for versioned macOS/Linux installations.</summary>
    public string? SymlinkPath { get; init; }

    /// <summary>Optional version root directory holding sibling versioned directories.</summary>
    public string? VersionRootDirectory { get; init; }

    /// <summary>Remote installation kind (<c>bundled_fixed</c> or <c>bundled_versioned_symlink</c>).</summary>
    public string InstallKind { get; init; } = "bundled_fixed";

    /// <summary>Remote hosting mode (<c>service</c>, <c>detached</c>, <c>foreground</c>, or <c>none</c>).</summary>
    public string HostingMode { get; init; } = "none";

    /// <summary>Platform service/task/label name, when managed by a user service.</summary>
    public string? ServiceName { get; init; }

    /// <summary>Optional LaunchAgent <c>.plist</c> path on macOS.</summary>
    public string? ServiceDefinitionPath { get; init; }

    /// <summary>Optional active profile name used for detached restart.</summary>
    public string Profile { get; init; } = "default";

    /// <summary>Optional relay URL to persist to user base config before replacing <c>defaults/config.json</c>.</summary>
    public string? MigrateRelayUrl { get; init; }

    /// <summary>When <see langword="true"/>, replaces files without restarting the background service.</summary>
    public bool NoRestart { get; init; }

    /// <summary>When <see langword="true"/>, prunes older macOS versioned bundle directories beyond the latest two.</summary>
    public bool Prune { get; init; }
}

/// <summary>
/// Builds decoupled self-update scripts and Task Scheduler XML definitions for legacy remote agents
/// that do not yet expose <c>dotrack mirror update</c>. Enforces SHA-256 verification, isolated
/// <c>DOTRACK_HOME</c> precheck before stopping services, <c>relayUrl</c> migration, backup rollback,
/// and process-tree escape across Windows, macOS, and Linux.
/// </summary>
public static class LegacyRemoteUpdateScriptBuilder
{
    /// <summary>
    /// Generates a Windows PowerShell self-update script with SHA-256 check, isolated <c>DOTRACK_HOME</c>
    /// precheck, <c>relayUrl</c> migration, exclusive lock polling, backup/rollback, and task self-cleanup.
    /// </summary>
    public static string BuildWindowsUpdaterScript(
        LegacyRemoteUpdateScriptRequest request,
        string tempTaskName,
        string remoteScriptPath,
        string remoteXmlPath)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(tempTaskName);
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteScriptPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteXmlPath);

        var stopService = string.Equals(request.HostingMode, "service", StringComparison.OrdinalIgnoreCase);
        var restartService = stopService && !request.NoRestart;
        var serviceName = string.IsNullOrWhiteSpace(request.ServiceName)
            ? $"DotrackMirrorAgent-{request.Profile}"
            : request.ServiceName!;

        return EmbeddedTemplateRenderer.Render(
            "Update/Templates/legacy-windows-update.ps1",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["UPDATE_ID"] = PsEscape(request.UpdateId),
                ["TEMP_TASK_NAME"] = PsEscape(tempTaskName),
                ["SCRIPT_PATH"] = PsEscape(remoteScriptPath),
                ["XML_PATH"] = PsEscape(remoteXmlPath),
                ["REMOTE_ARCHIVE_PATH"] = PsEscape(request.RemoteArchivePath),
                ["EXPECTED_SHA256"] = PsEscape(request.ExpectedSha256.ToLowerInvariant()),
                ["REMOTE_STAGE_DIR"] = PsEscape(request.RemoteStageDir),
                ["TARGET_VERSION"] = PsEscape(request.TargetVersion),
                ["SERVICE_NAME"] = PsEscape(serviceName),
                ["STOP_SERVICE"] = stopService ? "$true" : "$false",
                ["RESTART_SERVICE"] = restartService ? "$true" : "$false",
                ["MIGRATE_RELAY_URL"] = PsEscape(request.MigrateRelayUrl ?? string.Empty),
                ["HOST_BIN_HINT"] = PsEscape(request.HostBinaryPath ?? string.Empty),
                ["APP_DIR_HINT"] = PsEscape(request.AppDirectory ?? string.Empty),
                ["SERVICE_DEF_PATH"] = PsEscape(request.ServiceDefinitionPath ?? string.Empty),
            },
            TemplateLineEnding.CrLf);
    }

    /// <summary>
    /// Generates a UTF-16 Windows Task Scheduler 1.2 XML definition running the legacy updater script headlessly.
    /// </summary>
    public static string BuildWindowsTaskXml(
        string updateId,
        string remoteScriptPath,
        string? workingDirectory = null,
        string? powerShellExecutable = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(updateId);
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteScriptPath);

        var escapedId = SecurityElement.Escape(updateId) ?? updateId;
        var escapedScript = SecurityElement.Escape(remoteScriptPath) ?? remoteScriptPath;
        var rawPsExe = string.IsNullOrWhiteSpace(powerShellExecutable) ? "powershell.exe" : powerShellExecutable.Trim();
        var escapedPsExe = SecurityElement.Escape(rawPsExe) ?? rawPsExe;
        var workingDirBlock = string.IsNullOrWhiteSpace(workingDirectory)
            ? string.Empty
            : $"      <WorkingDirectory>{SecurityElement.Escape(workingDirectory) ?? workingDirectory}</WorkingDirectory>\n";

        return EmbeddedTemplateRenderer.Render(
            "Update/Templates/windows-update-task.xml",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["DESCRIPTION"] = $"Dotrack Mirror Legacy Update ({escapedId})",
                ["USER_ID_BLOCK"] = string.Empty,
                ["PS_EXE"] = escapedPsExe,
                ["SCRIPT_PATH"] = escapedScript,
                ["WORKING_DIRECTORY_BLOCK"] = workingDirBlock,
            },
            TemplateLineEnding.CrLf);
    }

    /// <summary>
    /// Generates a POSIX <c>sh</c> (pure LF) decoupled self-update script for legacy macOS or Linux hosts.
    /// Includes SHA-256 verification, isolated <c>DOTRACK_HOME</c> precheck, <c>relayUrl</c> migration,
    /// backup rollback, and service/detached restart.
    /// </summary>
    public static string BuildPosixUpdateScript(LegacyRemoteUpdateScriptRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var isMac = string.Equals(request.Os, "macos", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(request.Os, "darwin", StringComparison.OrdinalIgnoreCase);
        var isVersioned = string.Equals(request.InstallKind, "bundled_versioned_symlink", StringComparison.OrdinalIgnoreCase);
        var restartService = string.Equals(request.HostingMode, "service", StringComparison.OrdinalIgnoreCase) && !request.NoRestart;
        var restartDetached = string.Equals(request.HostingMode, "detached", StringComparison.OrdinalIgnoreCase) && !request.NoRestart;
        var serviceName = string.IsNullOrWhiteSpace(request.ServiceName)
            ? (isMac ? $"io.dotrack.mirror.agent.{request.Profile}" : $"dotrack-mirror-agent-{request.Profile}.service")
            : request.ServiceName!;

        return EmbeddedTemplateRenderer.Render(
            "Update/Templates/legacy-posix-update.sh",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["UPDATE_ID"] = ShQuote(request.UpdateId),
                ["ARCHIVE"] = ShQuote(request.RemoteArchivePath),
                ["EXPECTED_SHA"] = ShQuote(request.ExpectedSha256.ToLowerInvariant()),
                ["STAGE_DIR"] = ShQuote(request.RemoteStageDir),
                ["TARGET_VER"] = ShQuote(request.TargetVersion),
                ["RID"] = ShQuote(request.Rid),
                ["HOST_BIN_HINT"] = ShQuote(request.HostBinaryPath ?? string.Empty),
                ["APP_DIR_HINT"] = ShQuote(request.AppDirectory ?? string.Empty),
                ["SYMLINK_PATH"] = ShQuote(request.SymlinkPath ?? string.Empty),
                ["VERSION_ROOT"] = ShQuote(request.VersionRootDirectory ?? string.Empty),
                ["MIGRATE_RELAY"] = ShQuote(request.MigrateRelayUrl ?? string.Empty),
                ["SERVICE_NAME"] = ShQuote(serviceName),
                ["PLIST_PATH"] = ShQuote(request.ServiceDefinitionPath ?? string.Empty),
                ["PROFILE"] = ShQuote(request.Profile),
                ["RESTART_SERVICE"] = restartService ? "1" : "0",
                ["RESTART_DETACHED"] = restartDetached ? "1" : "0",
                ["IS_VERSIONED"] = isVersioned ? "1" : "0",
                ["PRUNE"] = request.Prune ? "1" : "0",
                ["IS_MAC"] = isMac ? "1" : "0",
            },
            TemplateLineEnding.Lf);
    }

    /// <summary>
    /// Generates a lightweight Windows PowerShell script that restarts a running agent service
    /// asynchronously in a detached scheduled task (used after legacy Route B plugin delegation).
    /// </summary>
    public static string BuildWindowsDetachedRestartScript(
        string updateId,
        string tempTaskName,
        string remoteScriptPath,
        string remoteXmlPath,
        string serviceName,
        string remoteStageDir,
        string? hostBinaryPath = null,
        string? serviceDefinitionPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(updateId);
        ArgumentException.ThrowIfNullOrWhiteSpace(tempTaskName);
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteScriptPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteXmlPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteStageDir);

        return EmbeddedTemplateRenderer.Render(
            "Update/Templates/legacy-windows-restart.ps1",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["UPDATE_ID"] = PsEscape(updateId),
                ["TEMP_TASK_NAME"] = PsEscape(tempTaskName),
                ["SCRIPT_PATH"] = PsEscape(remoteScriptPath),
                ["XML_PATH"] = PsEscape(remoteXmlPath),
                ["REMOTE_STAGE_DIR"] = PsEscape(remoteStageDir),
                ["SERVICE_NAME"] = PsEscape(serviceName),
                ["HOST_BIN_HINT"] = PsEscape(hostBinaryPath ?? string.Empty),
                ["SERVICE_DEF_PATH"] = PsEscape(serviceDefinitionPath ?? string.Empty),
            },
            TemplateLineEnding.CrLf);
    }

    /// <summary>
    /// Generates a pure-LF POSIX <c>sh</c> script that restarts a running agent service or detached process
    /// asynchronously in a detached session (used after legacy Route B plugin delegation).
    /// </summary>
    public static string BuildPosixDetachedRestartScript(
        string updateId,
        string os,
        string hostingMode,
        string? serviceName,
        string? serviceDefinitionPath,
        string profile,
        string remoteStageDir,
        string? hostBinaryPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(updateId);
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteStageDir);

        var isMac = string.Equals(os, "macos", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(os, "darwin", StringComparison.OrdinalIgnoreCase);
        var restartService = string.Equals(hostingMode, "service", StringComparison.OrdinalIgnoreCase);
        var restartDetached = string.Equals(hostingMode, "detached", StringComparison.OrdinalIgnoreCase);
        var effectiveServiceName = string.IsNullOrWhiteSpace(serviceName)
            ? (isMac ? $"io.dotrack.mirror.agent.{profile}" : $"dotrack-mirror-agent-{profile}.service")
            : serviceName!;

        return EmbeddedTemplateRenderer.Render(
            "Update/Templates/legacy-posix-restart.sh",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["STAGE_DIR"] = ShQuote(remoteStageDir),
                ["SERVICE_NAME"] = ShQuote(effectiveServiceName),
                ["PLIST_PATH"] = ShQuote(serviceDefinitionPath ?? string.Empty),
                ["PROFILE"] = ShQuote(string.IsNullOrWhiteSpace(profile) ? "default" : profile),
                ["HOST_BIN_HINT"] = ShQuote(hostBinaryPath ?? string.Empty),
                ["RESTART_SERVICE"] = restartService ? "1" : "0",
                ["RESTART_DETACHED"] = restartDetached ? "1" : "0",
                ["IS_MAC"] = isMac ? "1" : "0",
                ["START_LOG_MESSAGE"] = ShQuote($"Starting detached POSIX agent restart for update {updateId}."),
            },
            TemplateLineEnding.Lf);
    }

    /// <summary>
    /// Returns the POSIX command arguments that launch <paramref name="remoteScriptPath"/> in a detached
    /// session using a 4-tier fallback (<c>setsid</c> -> <c>python3</c> -> <c>perl</c> -> <c>nohup</c>).
    /// </summary>
    public static IReadOnlyList<string> BuildPosixDetachedLaunchArgv(string remoteScriptPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteScriptPath);
        var quoted = ShQuote(remoteScriptPath);
        var command =
            $"if command -v setsid >/dev/null 2>&1; then setsid /bin/sh {quoted} >/dev/null 2>&1 & " +
            $"elif command -v python3 >/dev/null 2>&1; then python3 -c \"import subprocess,sys; subprocess.Popen(['/bin/sh', sys.argv[1]], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, start_new_session=True)\" {quoted}; " +
            $"elif command -v perl >/dev/null 2>&1; then perl -MPOSIX -e 'fork() and exit; POSIX::setsid(); open STDIN,\"</dev/null\"; open STDOUT,\">/dev/null\"; open STDERR,\">/dev/null\"; exec(\"/bin/sh\", $ARGV[0]);' {quoted}; " +
            $"else nohup /bin/sh {quoted} >/dev/null 2>&1 & fi";
        return ["/bin/sh", "-c", command];
    }

    private static string PsEscape(string value) => value.Replace("'", "''", StringComparison.Ordinal);

    private static string ShQuote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}
