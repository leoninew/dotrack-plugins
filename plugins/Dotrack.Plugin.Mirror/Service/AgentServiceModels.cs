using Dotrack.Plugin.Mirror.ControlPlane;

namespace Dotrack.Plugin.Mirror.Service;

/// <summary>
/// Resolved platform-specific descriptors and file paths for a user-level mirror agent background service.
/// </summary>
public sealed record AgentServiceSpec
{
    /// <summary>Host platform kind.</summary>
    public ServicePlatformKind Platform { get; init; }

    /// <summary>Canonical lowercase platform name (<c>windows</c>, <c>linux</c>, or <c>macos</c>).</summary>
    public string PlatformName => Platform switch
    {
        ServicePlatformKind.Windows => "windows",
        ServicePlatformKind.MacOS => "macos",
        _ => "linux",
    };

    /// <summary>Sanitized profile identifier.</summary>
    public string Profile { get; init; } = "default";

    /// <summary>Platform-native service/task/label name.</summary>
    public string ServiceName { get; init; } = string.Empty;

    /// <summary>Absolute path to the launcher script, systemd unit file, or launchd plist.</summary>
    public string DefinitionPath { get; init; } = string.Empty;

    /// <summary>Absolute path to the non-secret background agent log file.</summary>
    public string LogFilePath { get; init; } = string.Empty;

    /// <summary>Resolved <c>dotrack</c> executable path or command name embedded in the service definition.</summary>
    public string DotrackExecutable { get; init; } = "dotrack";
}

/// <summary>
/// Options for installing or updating a user-level mirror agent background service.
/// </summary>
public sealed record AgentServiceInstallOptions
{
    /// <summary>Dotrack data directory (<c>ICommandContext.Paths.DataDirectory</c>).</summary>
    public required string DataDirectory { get; init; }

    /// <summary>Active profile name (defaults to <c>default</c>).</summary>
    public string? ProfileName { get; init; }

    /// <summary>Optional explicit path to the <c>dotrack</c> executable.</summary>
    public string? DotrackExecutableOverride { get; init; }

    /// <summary>Optional relay URL explicitly passed to <c>mirror up</c>.</summary>
    public string? RelayUrl { get; init; }

    /// <summary>Optional agent ID explicitly passed to <c>mirror up</c>.</summary>
    public string? AgentId { get; init; }

    /// <summary>Optional working directory explicitly passed to <c>mirror up</c>.</summary>
    public string? WorkDir { get; init; }

    /// <summary>Whether to pass <c>--workspace-only</c> to the background agent.</summary>
    public bool RestrictToWorkspace { get; init; }

    /// <summary>Optional Stage 3 execution policy file path.</summary>
    public string? PolicyFile { get; init; }

    /// <summary>Whether to pass <c>--require-e2ee</c> to the background agent.</summary>
    public bool RequireE2ee { get; init; }

    /// <summary>Whether to pass <c>--no-shell</c> to the background agent.</summary>
    public bool NoShell { get; init; }

    /// <summary>Whether to pass <c>--allow-cleartext-fallback</c> to the background agent.</summary>
    public bool AllowCleartextFallback { get; init; }

    /// <summary>Optional capability/routing tags forwarded via <c>--tag</c>.</summary>
    public IReadOnlyList<string>? Tags { get; init; }

    /// <summary>Optional exposed tool names forwarded via <c>--expose</c>.</summary>
    public IReadOnlyList<string>? ExposeTools { get; init; }

    /// <summary>Optional allowlisted commands forwarded via <c>--allow</c>.</summary>
    public IReadOnlyList<string>? AllowCommands { get; init; }

    /// <summary>Optional denied commands forwarded via <c>--deny</c>.</summary>
    public IReadOnlyList<string>? DenyCommands { get; init; }

    /// <summary>Optional allowed working directories forwarded via <c>--allow-cwd</c>.</summary>
    public IReadOnlyList<string>? AllowCwds { get; init; }

    /// <summary>Optional allowed environment variable keys forwarded via <c>--allow-env</c>.</summary>
    public IReadOnlyList<string>? AllowEnvKeys { get; init; }

    /// <summary>Whether to start the service immediately after installation (default: <see langword="true"/>).</summary>
    public bool StartImmediately { get; init; } = true;
}

/// <summary>
/// Structured result returned by <c>install</c>, <c>uninstall</c>, <c>start</c>, and <c>stop</c> operations.
/// </summary>
public sealed record AgentServiceOperationResult
{
    /// <summary>JSON schema version (<see cref="ControlPlaneSchema.CurrentVersion"/>).</summary>
    public int SchemaVersion { get; init; } = ControlPlaneSchema.CurrentVersion;

    /// <summary>Whether the operation completed successfully.</summary>
    public bool Ok { get; init; }

    /// <summary>Operation name (<c>install</c>, <c>uninstall</c>, <c>start</c>, <c>stop</c>).</summary>
    public string Action { get; init; } = string.Empty;

    /// <summary>Platform name (<c>windows</c>, <c>linux</c>, or <c>macos</c>).</summary>
    public string Platform { get; init; } = string.Empty;

    /// <summary>Sanitized profile name.</summary>
    public string Profile { get; init; } = string.Empty;

    /// <summary>Platform service/task/label name.</summary>
    public string ServiceName { get; init; } = string.Empty;

    /// <summary>Path to the generated service definition or launcher script.</summary>
    public string DefinitionPath { get; init; } = string.Empty;

    /// <summary>Path to the background agent log file.</summary>
    public string LogFilePath { get; init; } = string.Empty;

    /// <summary>Whether the service definition is installed after this operation.</summary>
    public bool Installed { get; init; }

    /// <summary>Whether the service was started or left running by this operation.</summary>
    public bool Running { get; init; }

    /// <summary>Whether graceful ControlPlane stop was queued prior to stopping/uninstalling.</summary>
    public bool GracefulStopRequested { get; init; }

    /// <summary>Effective hosting mode (<c>service</c> or <c>detached</c>), when applicable.</summary>
    public string? HostingMode { get; init; }

    /// <summary>Whether automatic fallback from OS user service to detached background process was used.</summary>
    public bool FallbackUsed { get; init; }

    /// <summary>Process identifier of the started or stopped detached agent, when available.</summary>
    public int? Pid { get; init; }

    /// <summary>Optional machine-readable error code when <see cref="Ok"/> is <see langword="false"/>.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>Human-readable summary or error message.</summary>
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// Aggregated status combining OS-level user service state and Phase 2 ControlPlane <c>runtime-state.json</c>.
/// </summary>
public sealed record AgentServiceStatusResult
{
    /// <summary>JSON schema version (<see cref="ControlPlaneSchema.CurrentVersion"/>).</summary>
    public int SchemaVersion { get; init; } = ControlPlaneSchema.CurrentVersion;

    /// <summary>Whether status inspection completed without unexpected errors.</summary>
    public bool Ok { get; init; } = true;

    /// <summary>Platform name (<c>windows</c>, <c>linux</c>, or <c>macos</c>).</summary>
    public string Platform { get; init; } = string.Empty;

    /// <summary>Sanitized profile name.</summary>
    public string Profile { get; init; } = string.Empty;

    /// <summary>Platform service/task/label name.</summary>
    public string ServiceName { get; init; } = string.Empty;

    /// <summary>Path to the service definition or launcher script.</summary>
    public string DefinitionPath { get; init; } = string.Empty;

    /// <summary>Path to the background agent log file.</summary>
    public string LogFilePath { get; init; } = string.Empty;

    /// <summary>Whether the user-level service is installed.</summary>
    public bool Installed { get; init; }

    /// <summary>Whether the OS service manager reports the service as running/active.</summary>
    public bool ServiceRunning { get; init; }

    /// <summary>Raw normalized OS service state string (for example, <c>running</c>, <c>ready</c>, <c>active</c>, <c>inactive</c>, <c>not_installed</c>).</summary>
    public string ServiceState { get; init; } = "not_installed";

    /// <summary>Whether the local mirror agent process is alive according to <c>runtime-state.json</c>.</summary>
    public bool AgentAlive { get; init; }

    /// <summary>Effective hosting mode (<c>foreground</c>, <c>service</c>, or <c>detached</c>), when known.</summary>
    public string? HostingMode { get; init; }

    /// <summary>Latest runtime state snapshot from <c>runtime-state.json</c>, if available.</summary>
    public AgentRuntimeState? RuntimeState { get; init; }

    /// <summary>Number of currently active execution/transfer sessions.</summary>
    public int ActiveSessionCount { get; init; }
}

/// <summary>
/// Tail log lines read from <c>&lt;DataDir&gt;/mirror/logs/agent-&lt;profile&gt;.log</c>.
/// </summary>
public sealed record AgentServiceLogsResult
{
    /// <summary>JSON schema version (<see cref="ControlPlaneSchema.CurrentVersion"/>).</summary>
    public int SchemaVersion { get; init; } = ControlPlaneSchema.CurrentVersion;

    /// <summary>Whether log retrieval succeeded.</summary>
    public bool Ok { get; init; } = true;

    /// <summary>Sanitized profile name.</summary>
    public string Profile { get; init; } = string.Empty;

    /// <summary>Absolute path to the background agent log file.</summary>
    public string LogFilePath { get; init; } = string.Empty;

    /// <summary>Whether the log file exists on disk.</summary>
    public bool Exists { get; init; }

    /// <summary>Number of lines returned.</summary>
    public int LineCount { get; init; }

    /// <summary>Tail log lines in chronological order.</summary>
    public IReadOnlyList<string> Lines { get; init; } = [];
}
