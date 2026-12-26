using System.Text.RegularExpressions;

namespace Dotrack.Plugin.Mirror.Update;

/// <summary>
/// Shared constants for <c>dotrack-plugin-mirror</c> self-update resolution, verification, and state persistence.
/// </summary>
public static class MirrorUpdateConstants
{
    /// <summary>Canonical NuGet package and bundled plugin identifier.</summary>
    public const string PluginPackageId = "dotrack-plugin-mirror";

    /// <summary>Default GitHub repository hosting <c>dotrack-plugin-mirror</c> releases.</summary>
    public const string DefaultRepo = "leoninew/dotrack-plugins";

    /// <summary>GitHub Releases tag prefix used for <c>dotrack-plugin-mirror</c> releases in the multi-plugin repository.</summary>
    public const string DefaultReleaseTagPrefix = "dotrack-plugin-mirror-v";

    /// <summary>Canonical bundle archive filename prefix.</summary>
    public const string ArchivePrefix = "dotrack-plugin-mirror-";

    /// <summary>Canonical checksum manifest filename.</summary>
    public const string ChecksumsFileName = "checksums.txt";

    /// <summary>Optional latest version manifest filename supported by custom <c>--source</c> endpoints.</summary>
    public const string LatestManifestFileName = "latest.json";

    /// <summary>Default GitHub REST API base URL.</summary>
    public const string DefaultGitHubApiBaseUrl = "https://api.github.com";

    /// <summary>Default GitHub web base URL.</summary>
    public const string DefaultGitHubWebBaseUrl = "https://github.com";

    /// <summary>User-Agent header sent to GitHub API and download endpoints.</summary>
    public const string DefaultUserAgent = "dotrack-plugin-mirror-updater/1.0";

    /// <summary>Current schema version of <c>update-state.json</c>.</summary>
    public const int StateSchemaVersion = 1;

    /// <summary>Reserved source keyword selecting default GitHub Releases.</summary>
    public const string GitHubSourceKeyword = "github";

    /// <summary>Reserved version keyword selecting the latest stable release.</summary>
    public const string LatestVersionKeyword = "latest";
}

/// <summary>
/// Classification of the local <c>dotrack-plugin-mirror</c> installation layout.
/// </summary>
public enum MirrorInstallKind
{
    /// <summary>Portable <c>[bundled]</c> archive installed in a fixed directory without versioned symlinks.</summary>
    BundledFixed,

    /// <summary>Portable <c>[bundled]</c> archive installed in versioned subdirectories fronted by a symlink.</summary>
    BundledVersionedSymlink,

    /// <summary>Standalone <c>dotrack</c> host with <c>dotrack-plugin-mirror</c> installed as a user plugin (<c>[enabled]</c>).</summary>
    InstalledPlugin,
}

/// <summary>
/// Wire-friendly string conversions for <see cref="MirrorInstallKind"/> and <see cref="MirrorUpdateStage"/>.
/// </summary>
public static class MirrorUpdateEnumExtensions
{
    /// <summary>Converts <paramref name="kind"/> to its canonical snake_case identifier.</summary>
    public static string ToWireName(this MirrorInstallKind kind) => kind switch
    {
        MirrorInstallKind.BundledFixed => "bundled_fixed",
        MirrorInstallKind.BundledVersionedSymlink => "bundled_versioned_symlink",
        MirrorInstallKind.InstalledPlugin => "installed_plugin",
        _ => kind.ToString().ToLowerInvariant(),
    };

    /// <summary>Converts <paramref name="stage"/> to its canonical snake_case identifier.</summary>
    public static string ToWireName(this MirrorUpdateStage stage) => stage switch
    {
        MirrorUpdateStage.Staged => "staged",
        MirrorUpdateStage.Prechecked => "prechecked",
        MirrorUpdateStage.Stopping => "stopping",
        MirrorUpdateStage.Swapping => "swapping",
        MirrorUpdateStage.Restarting => "restarting",
        MirrorUpdateStage.Completed => "completed",
        MirrorUpdateStage.RolledBack => "rolled_back",
        MirrorUpdateStage.Failed => "failed",
        _ => stage.ToString().ToLowerInvariant(),
    };

    /// <summary>Converts <paramref name="kind"/> to its canonical snake_case identifier.</summary>
    public static string ToWireName(this MirrorUpdateSourceKind kind) => kind switch
    {
        MirrorUpdateSourceKind.GitHub => "github",
        MirrorUpdateSourceKind.Custom => "custom",
        MirrorUpdateSourceKind.LocalArchive => "local_archive",
        _ => kind.ToString().ToLowerInvariant(),
    };
}

/// <summary>
/// Lifecycle stages recorded in <c>update-state.json</c>.
/// </summary>
public enum MirrorUpdateStage
{
    /// <summary>Archive was downloaded/resolved, verified, and extracted to staging.</summary>
    Staged,

    /// <summary>Staged host binary passed isolated <c>DOTRACK_HOME</c> precheck.</summary>
    Prechecked,

    /// <summary>Stopping the running background agent service prior to swapping files.</summary>
    Stopping,

    /// <summary>Backing up old files and swapping in the staged payload.</summary>
    Swapping,

    /// <summary>Restarting the background agent service on the new binary.</summary>
    Restarting,

    /// <summary>Update completed successfully.</summary>
    Completed,

    /// <summary>Swap failed and the previous installation was restored.</summary>
    RolledBack,

    /// <summary>Update failed without completing rollback or before swapping began.</summary>
    Failed,
}

/// <summary>
/// Origin kind for an update archive.
/// </summary>
public enum MirrorUpdateSourceKind
{
    /// <summary>Default GitHub Releases source (<c>dotrack-plugin-mirror-v*</c>).</summary>
    GitHub,

    /// <summary>User-specified custom HTTP(S) base URL (<c>--source</c> or <c>mirror:updateBaseUrl</c>).</summary>
    Custom,

    /// <summary>Local offline archive passed via <c>--archive</c>.</summary>
    LocalArchive,
}

/// <summary>
/// Supported archive formats for offline and online updates.
/// </summary>
public enum MirrorUpdateArchiveKind
{
    /// <summary>ZIP bundle archive (<c>.zip</c>).</summary>
    Zip,

    /// <summary>Gzip-compressed tar bundle archive (<c>.tar.gz</c> or <c>.tgz</c>).</summary>
    TarGz,

    /// <summary>NuGet plugin package (<c>.nupkg</c>) for Route B installations.</summary>
    Nupkg,
}

/// <summary>
/// Shadowing or local-link state detected for <c>dotrack-plugin-mirror</c> in <c>plugins.json</c>.
/// </summary>
public enum MirrorPluginShadowKind
{
    /// <summary>No shadowing or linked development plugin detected.</summary>
    None,

    /// <summary>Plugin is locally <c>[linked]</c> and must not be silently overwritten.</summary>
    Linked,

    /// <summary>An <c>[enabled]</c> user plugin entry shadows the bundled payload.</summary>
    EnabledShadow,

    /// <summary>A <c>[disabled]</c> user plugin entry exists alongside the bundled payload.</summary>
    DisabledShadow,
}

/// <summary>
/// Structured exception raised by update resolution, verification, extraction, precheck, and self-update components.
/// </summary>
public sealed class MirrorUpdateException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorUpdateException"/> class.
    /// </summary>
    public MirrorUpdateException(
        string errorCode,
        string message,
        bool isTransportError = false,
        Exception? innerException = null)
        : base(message, innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);
        ErrorCode = errorCode;
        IsTransportError = isTransportError;
    }

    /// <summary>Gets the structured mirror error code (without the <c>mirror:</c> prefix).</summary>
    public string ErrorCode { get; }

    /// <summary>Gets a value indicating whether the failure originated from network or HTTP transport.</summary>
    public bool IsTransportError { get; }
}

/// <summary>
/// Lightweight, strict SemVer 2.0.0 representation and precedence comparator with zero third-party dependencies.
/// </summary>
public sealed partial class MirrorSemVer : IComparable<MirrorSemVer>, IEquatable<MirrorSemVer>
{
    private static readonly Regex SemVerPattern = CreateSemVerRegex();

    private MirrorSemVer(
        int major,
        int minor,
        int patch,
        string? prerelease,
        string? buildMetadata)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
        Prerelease = string.IsNullOrEmpty(prerelease) ? null : prerelease;
        BuildMetadata = string.IsNullOrEmpty(buildMetadata) ? null : buildMetadata;
    }

    /// <summary>Gets the major version component.</summary>
    public int Major { get; }

    /// <summary>Gets the minor version component.</summary>
    public int Minor { get; }

    /// <summary>Gets the patch version component.</summary>
    public int Patch { get; }

    /// <summary>Gets the optional dot-separated prerelease identifier.</summary>
    public string? Prerelease { get; }

    /// <summary>Gets the optional build metadata (ignored during precedence comparison).</summary>
    public string? BuildMetadata { get; }

    /// <summary>Gets a value indicating whether this version is a prerelease.</summary>
    public bool IsPrerelease => Prerelease is not null;

    /// <summary>
    /// Attempts to strictly parse a SemVer 2.0.0 string (accepting an optional leading <c>v</c>/<c>V</c>).
    /// </summary>
    public static bool TryParse(string? raw, out MirrorSemVer? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        var trimmed = raw.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
        {
            trimmed = trimmed[1..];
        }

        var match = SemVerPattern.Match(trimmed);
        if (!match.Success)
        {
            return false;
        }

        if (!int.TryParse(match.Groups["major"].Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var major) ||
            !int.TryParse(match.Groups["minor"].Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var minor) ||
            !int.TryParse(match.Groups["patch"].Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var patch))
        {
            return false;
        }

        var prerelease = match.Groups["pre"].Success ? match.Groups["pre"].Value : null;
        if (prerelease is not null && !ValidatePrerelease(prerelease))
        {
            return false;
        }

        var build = match.Groups["build"].Success ? match.Groups["build"].Value : null;
        version = new MirrorSemVer(major, minor, patch, prerelease, build);
        return true;
    }

    /// <summary>
    /// Parses a strict SemVer 2.0.0 string or throws <see cref="FormatException"/>.
    /// </summary>
    public static MirrorSemVer Parse(string raw) =>
        TryParse(raw, out var version)
            ? version!
            : throw new FormatException($"'{raw}' is not a valid SemVer 2.0.0 version string.");

    /// <summary>Returns the canonical SemVer string without a leading <c>v</c> or build metadata.</summary>
    public string ToCoreString() =>
        Prerelease is null
            ? $"{Major}.{Minor}.{Patch}"
            : $"{Major}.{Minor}.{Patch}-{Prerelease}";

    /// <inheritdoc />
    public override string ToString()
    {
        var core = ToCoreString();
        return BuildMetadata is null ? core : $"{core}+{BuildMetadata}";
    }

    /// <inheritdoc />
    public int CompareTo(MirrorSemVer? other)
    {
        if (other is null)
        {
            return 1;
        }

        var cmp = Major.CompareTo(other.Major);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = Minor.CompareTo(other.Minor);
        if (cmp != 0)
        {
            return cmp;
        }

        cmp = Patch.CompareTo(other.Patch);
        if (cmp != 0)
        {
            return cmp;
        }

        if (Prerelease is null && other.Prerelease is null)
        {
            return 0;
        }

        if (Prerelease is null)
        {
            return 1;
        }

        if (other.Prerelease is null)
        {
            return -1;
        }

        var leftParts = Prerelease.Split('.');
        var rightParts = other.Prerelease.Split('.');
        var count = Math.Min(leftParts.Length, rightParts.Length);

        for (var i = 0; i < count; i++)
        {
            var left = leftParts[i];
            var right = rightParts[i];
            var leftIsNum = IsNumericIdentifier(left);
            var rightIsNum = IsNumericIdentifier(right);

            if (leftIsNum && rightIsNum)
            {
                cmp = CompareNumericIdentifiers(left, right);
            }
            else if (leftIsNum)
            {
                return -1;
            }
            else if (rightIsNum)
            {
                return 1;
            }
            else
            {
                cmp = string.CompareOrdinal(left, right);
            }

            if (cmp != 0)
            {
                return cmp;
            }
        }

        return leftParts.Length.CompareTo(rightParts.Length);
    }

    /// <inheritdoc />
    public bool Equals(MirrorSemVer? other) =>
        other is not null && CompareTo(other) == 0;

    /// <inheritdoc />
    public override bool Equals(object? obj) => Equals(obj as MirrorSemVer);

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(Major, Minor, Patch, Prerelease);

    private static bool ValidatePrerelease(string prerelease)
    {
        var parts = prerelease.Split('.');
        foreach (var part in parts)
        {
            if (part.Length == 0)
            {
                return false;
            }

            if (IsNumericIdentifier(part) && part.Length > 1 && part[0] == '0')
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsNumericIdentifier(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        foreach (var ch in value)
        {
            if (ch < '0' || ch > '9')
            {
                return false;
            }
        }

        return true;
    }

    private static int CompareNumericIdentifiers(string left, string right)
    {
        var cmp = left.Length.CompareTo(right.Length);
        return cmp != 0 ? cmp : string.CompareOrdinal(left, right);
    }

    [GeneratedRegex(
        @"^(?<major>0|[1-9]\d*)\.(?<minor>0|[1-9]\d*)\.(?<patch>0|[1-9]\d*)(?:-(?<pre>[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+(?<build>[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?$",
        RegexOptions.CultureInvariant)]
    private static partial Regex CreateSemVerRegex();
}

/// <summary>
/// Request parameters for checking available <c>dotrack-plugin-mirror</c> updates without modifying local files.
/// </summary>
public sealed record MirrorUpdateCheckRequest
{
    /// <summary>Target version (<c>latest</c> or an explicit SemVer string).</summary>
    public string Version { get; init; } = MirrorUpdateConstants.LatestVersionKeyword;

    /// <summary>Optional custom source base URL or <c>github</c> for default GitHub Releases.</summary>
    public string? Source { get; init; }

    /// <summary>GitHub repository (<c>owner/repo</c>) used when source is GitHub Releases.</summary>
    public string Repo { get; init; } = MirrorUpdateConstants.DefaultRepo;

    /// <summary>Optional GitHub REST API base URL override (primarily for deterministic testing).</summary>
    public string? GitHubApiBaseUrl { get; init; }

    /// <summary>Optional GitHub web base URL override (primarily for deterministic testing).</summary>
    public string? GitHubWebBaseUrl { get; init; }

    /// <summary>Optional runtime identifier override (for example, <c>linux-x64</c> or <c>win-x64</c>).</summary>
    public string? RidOverride { get; init; }

    /// <summary>Currently installed plugin version used to compute <see cref="MirrorUpdateCheckResult.UpdateAvailable"/>.</summary>
    public string? CurrentVersion { get; init; }

    /// <summary>When <see langword="true"/>, permits plain <c>http://</c> source URLs.</summary>
    public bool AllowInsecureHttp { get; init; }
}

/// <summary>
/// Result of probing an update source for a target version and platform archive.
/// </summary>
public sealed record MirrorUpdateCheckResult(
    string? CurrentVersion,
    string LatestVersion,
    bool UpdateAvailable,
    string Rid,
    string AssetName,
    string? ExpectedSha256,
    string SourceKind,
    string ResolvedSourceUrl,
    string? ChecksumsUrl,
    string? ReleaseTag,
    IReadOnlyList<string>? Warnings = null);

/// <summary>
/// Request parameters for downloading/resolving, verifying, extracting, and prechecking an update archive.
/// </summary>
public sealed record MirrorBundleStageRequest
{
    /// <summary>Parent directory under which an isolated staging subdirectory will be created.</summary>
    public required string StagingRootDirectory { get; init; }

    /// <summary>Target version (<c>latest</c> or an explicit SemVer string).</summary>
    public string Version { get; init; } = MirrorUpdateConstants.LatestVersionKeyword;

    /// <summary>Optional custom source base URL or <c>github</c> for default GitHub Releases.</summary>
    public string? Source { get; init; }

    /// <summary>GitHub repository (<c>owner/repo</c>) used when source is GitHub Releases.</summary>
    public string Repo { get; init; } = MirrorUpdateConstants.DefaultRepo;

    /// <summary>Optional GitHub REST API base URL override (primarily for deterministic testing).</summary>
    public string? GitHubApiBaseUrl { get; init; }

    /// <summary>Optional GitHub web base URL override (primarily for deterministic testing).</summary>
    public string? GitHubWebBaseUrl { get; init; }

    /// <summary>Optional path to a local offline archive (<c>.zip</c>, <c>.tar.gz</c>, or <c>.nupkg</c>).</summary>
    public string? ArchivePath { get; init; }

    /// <summary>Optional expected SHA-256 hex digest (mandatory match when supplied for offline archives or online downloads).</summary>
    public string? ExpectedSha256 { get; init; }

    /// <summary>Optional runtime identifier override.</summary>
    public string? RidOverride { get; init; }

    /// <summary>When <see langword="true"/>, permits plain <c>http://</c> source URLs.</summary>
    public bool AllowInsecureHttp { get; init; }

    /// <summary>When <see langword="true"/>, skips executing the staged host binary precheck.</summary>
    public bool SkipPrecheck { get; init; }
}

/// <summary>
/// Result of downloading/verifying, extracting, and prechecking a staged update bundle.
/// </summary>
public sealed record MirrorStagedBundleResult(
    string Version,
    string Rid,
    MirrorUpdateSourceKind SourceKind,
    MirrorUpdateArchiveKind ArchiveKind,
    string ArchivePath,
    string AssetName,
    string Sha256,
    bool Sha256Verified,
    string? SourceUrl,
    string? ChecksumsUrl,
    string StagingDirectory,
    string? ExtractedDirectory,
    string? HostBinaryPath,
    string? PrecheckHostVersion,
    string? PrecheckPluginVersion,
    bool PrecheckPassed,
    IReadOnlyList<string> PrecheckWarnings);

/// <summary>
/// Captured output of executing a staged host binary during isolated precheck.
/// </summary>
public sealed record UpdatePrecheckProcessResult(
    int ExitCode,
    string StandardOutput,
    string StandardError);

/// <summary>
/// Inspection snapshot of the local <c>dotrack</c> host and <c>dotrack-plugin-mirror</c> installation.
/// </summary>
public sealed record MirrorInstallInfo(
    MirrorInstallKind InstallKind,
    string HostBinaryPath,
    string AppDirectory,
    string? SymlinkPath,
    string? VersionRootDirectory,
    string? HostVersion,
    string? PluginVersion,
    string? LoadedPluginPath,
    string? BundledPluginDirectory,
    string? BundledPluginVersion,
    string? DefaultsConfigPath,
    string? DefaultsRelayUrl,
    bool RelayUrlNeedsMigration,
    MirrorPluginShadowKind ShadowKind,
    string? ShadowPluginPath,
    string? ShadowPluginVersion,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Persisted state record stored at <c>&lt;DataDir&gt;/mirror/update-state.json</c>.
/// </summary>
public sealed record MirrorUpdateStateRecord
{
    /// <summary>Schema version of this state document.</summary>
    public int SchemaVersion { get; init; } = MirrorUpdateConstants.StateSchemaVersion;

    /// <summary>Unique identifier of the update attempt.</summary>
    public string UpdateId { get; init; } = string.Empty;

    /// <summary>Host version before the update began.</summary>
    public string? FromHostVersion { get; init; }

    /// <summary>Plugin version before the update began.</summary>
    public string? FromVersion { get; init; }

    /// <summary>Target host version for the update.</summary>
    public string? ToHostVersion { get; init; }

    /// <summary>Target plugin version for the update.</summary>
    public string? ToVersion { get; init; }

    /// <summary>Canonical wire name of the detected installation layout.</summary>
    public string InstallKind { get; init; } = string.Empty;

    /// <summary>Canonical wire name of the latest lifecycle stage reached.</summary>
    public string Stage { get; init; } = string.Empty;

    /// <summary>Gets a value indicating whether a failed swap was rolled back to the previous installation.</summary>
    public bool RolledBack { get; init; }

    /// <summary>Optional structured error code when the update failed or rolled back.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>Optional diagnostic error message when the update failed or rolled back.</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>Optional path to the detached updater log file.</summary>
    public string? LogFilePath { get; init; }

    /// <summary>Optional path to the backup directory created before swapping files.</summary>
    public string? BackupDirectory { get; init; }

    /// <summary>UTC timestamp when the update attempt started.</summary>
    public DateTimeOffset StartedAtUtc { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>UTC timestamp of the last state update.</summary>
    public DateTimeOffset UpdatedAtUtc { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>UTC timestamp when the update attempt reached a terminal state, if completed.</summary>
    public DateTimeOffset? CompletedAtUtc { get; init; }
}

/// <summary>
/// Request parameters for executing a local self-update via <c>MirrorSelfUpdater</c>.
/// </summary>
public sealed record MirrorSelfUpdateRequest
{
    /// <summary>Target version (<c>latest</c> or an explicit SemVer string).</summary>
    public string Version { get; init; } = MirrorUpdateConstants.LatestVersionKeyword;

    /// <summary>Optional custom source base URL or <c>github</c>.</summary>
    public string? Source { get; init; }

    /// <summary>Optional local offline archive path (<c>.zip</c>, <c>.tar.gz</c>, or <c>.nupkg</c>).</summary>
    public string? ArchivePath { get; init; }

    /// <summary>Optional expected SHA-256 hex digest for verification.</summary>
    public string? ExpectedSha256 { get; init; }

    /// <summary>When <see langword="true"/>, replaces files without restarting the background service.</summary>
    public bool NoRestart { get; init; }

    /// <summary>When <see langword="true"/>, allows stopping a foreground unmanaged agent process.</summary>
    public bool AllowForegroundStop { get; init; }

    /// <summary>When <see langword="true"/>, permits plain <c>http://</c> source URLs.</summary>
    public bool AllowInsecureHttp { get; init; }

    /// <summary>When <see langword="true"/>, prunes older macOS versioned bundle directories beyond the latest two.</summary>
    public bool Prune { get; init; }

    /// <summary>When <see langword="true"/>, proceeds even when the target version matches the current version.</summary>
    public bool Force { get; init; }
}

/// <summary>
/// Result returned by a local self-update attempt.
/// </summary>
public sealed record MirrorSelfUpdateResult(
    string UpdateId,
    string Status,
    string InstallKind,
    string? FromVersion,
    string? ToVersion,
    bool Changed,
    bool ScheduledDetached,
    bool RelayUrlMigrated,
    bool RestartTriggered,
    bool RolledBack,
    string? HostBinaryPath,
    string? SymlinkPath,
    string? StateFilePath,
    string? LogFilePath,
    string? HostUpgradeHint,
    string? Message,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Resolved remote host target passed to <see cref="IRemoteUpdateTransport"/> and <see cref="IRemoteUpdateOrchestrator"/>.
/// </summary>
public sealed record RemoteTargetDescriptor(
    string AgentId,
    string? Alias,
    Uri RelayBaseUri,
    Dotrack.Plugin.Mirror.Device.PairedTargetRecord? PairedTarget,
    IReadOnlyList<string> Tags);

/// <summary>
/// Snapshot gathered from a single remote host using lightweight non-shell probes prior to updating.
/// </summary>
public sealed record RemoteProbeInfo(
    string Rid,
    string Os,
    string? Arch,
    string? HostVersion,
    string? PluginVersion,
    string InstallKind,
    string? HostingMode,
    bool AgentAlive,
    bool ServiceInstalled,
    bool ServiceRunning,
    string? ServiceName,
    string? ServiceDefinitionPath,
    string? HostBinaryPath,
    string? AppDirectory,
    string? SymlinkPath,
    string? VersionRootDirectory,
    string? DefaultsRelayUrl,
    bool RelayUrlNeedsMigration,
    bool SupportsMirrorUpdate,
    MirrorPluginShadowKind ShadowKind,
    long GenerationBefore,
    IReadOnlyList<string> Warnings,
    string? WindowsPowerShellExecutable = null);

/// <summary>
/// Request parameters for remote single-host (<c>-t</c>) or fleet (<c>--all</c>) updates.
/// </summary>
public sealed record RemoteUpdateRequest
{
    /// <summary>Optional target selector (alias or <c>agentId</c>) when updating a single host.</summary>
    public string? TargetSelector { get; init; }

    /// <summary>Optional relay URL override applied to target resolution.</summary>
    public string? RelayOverride { get; init; }

    /// <summary>When <see langword="true"/>, updates all paired hosts (filtered by <see cref="TagFilter"/>).</summary>
    public bool All { get; init; }

    /// <summary>Optional tag filter used with <see cref="All"/>.</summary>
    public string? TagFilter { get; init; }

    /// <summary>When <see langword="true"/>, probes hosts and checks available updates without writing files.</summary>
    public bool Check { get; init; }

    /// <summary>When <see langword="true"/>, returns the planned actions without writing files or restarting agents.</summary>
    public bool DryRun { get; init; }

    /// <summary>Maximum concurrent host updates during <see cref="All"/> (default <c>2</c>, valid range <c>1–8</c>).</summary>
    public int Concurrency { get; init; } = 2;

    /// <summary>Maximum seconds to wait for a restarted remote host to reconnect with an incremented generation.</summary>
    public int VerifyTimeoutSeconds { get; init; } = 45;

    /// <summary>Target SemVer version or <c>latest</c>.</summary>
    public string Version { get; init; } = MirrorUpdateConstants.LatestVersionKeyword;

    /// <summary>Optional custom source base URL or <c>github</c>.</summary>
    public string? Source { get; init; }

    /// <summary>Optional local offline archive path pushed from the controller.</summary>
    public string? ArchivePath { get; init; }

    /// <summary>Optional expected SHA-256 hex digest for <see cref="ArchivePath"/>.</summary>
    public string? ExpectedSha256 { get; init; }

    /// <summary>When <see langword="true"/>, swaps remote files without restarting the background service.</summary>
    public bool NoRestart { get; init; }

    /// <summary>When <see langword="true"/>, allows stopping a foreground unmanaged remote agent.</summary>
    public bool AllowForegroundStop { get; init; }

    /// <summary>When <see langword="true"/>, permits plain <c>http://</c> source URLs.</summary>
    public bool AllowInsecureHttp { get; init; }

    /// <summary>When <see langword="true"/>, prunes older macOS versioned bundle directories beyond the latest two.</summary>
    public bool Prune { get; init; }

    /// <summary>When <see langword="true"/>, proceeds even when the remote host already runs the target version.</summary>
    public bool Force { get; init; }
}

/// <summary>
/// Per-host outcome returned by remote single-host or batch update orchestration.
/// </summary>
public sealed record RemoteHostUpdateResult
{
    /// <summary>Display target name (local alias when configured, otherwise <see cref="AgentId"/>).</summary>
    public string Target { get; init; } = string.Empty;

    /// <summary>Target agent identifier.</summary>
    public string AgentId { get; init; } = string.Empty;

    /// <summary>Optional local alias.</summary>
    public string? Alias { get; init; }

    /// <summary>Whether this host succeeded (or was intentionally skipped as offline under <c>--all</c>).</summary>
    public bool Ok { get; init; }

    /// <summary>Status string (<c>updated</c>, <c>scheduled</c>, <c>delegated</c>, <c>up_to_date</c>, <c>update_available</c>, <c>skipped_offline</c>, <c>skipped_up_to_date</c>, <c>dry_run</c>, or <c>failed</c>).</summary>
    public string Status { get; init; } = string.Empty;

    /// <summary>Detected remote runtime identifier.</summary>
    public string? Rid { get; init; }

    /// <summary>Plugin version before update.</summary>
    public string? FromVersion { get; init; }

    /// <summary>Target or resulting plugin version.</summary>
    public string? ToVersion { get; init; }

    /// <summary>Host version before update.</summary>
    public string? FromHostVersion { get; init; }

    /// <summary>Host version observed after update.</summary>
    public string? ToHostVersion { get; init; }

    /// <summary>Detected remote install layout.</summary>
    public string? InstallKind { get; init; }

    /// <summary>Whether the remote host already supported <c>dotrack mirror update</c>.</summary>
    public bool SupportsMirrorUpdate { get; init; }

    /// <summary>Distribution path used or planned (<c>direct_pull</c>, <c>controller_push</c>, <c>legacy_push</c>, or <c>none</c>).</summary>
    public string? DistributionMode { get; init; }

    /// <summary>Whether files were modified or an update was triggered on the host.</summary>
    public bool Changed { get; init; }

    /// <summary>Whether a service restart was triggered.</summary>
    public bool RestartTriggered { get; init; }

    /// <summary>Whether the update rolled back on the remote host.</summary>
    public bool RolledBack { get; init; }

    /// <summary>Relay generation before update.</summary>
    public long? GenerationBefore { get; init; }

    /// <summary>Relay generation observed after reconnect.</summary>
    public long? GenerationAfter { get; init; }

    /// <summary>Result of post-update <c>dotrack doctor --skip-network --output json</c>.</summary>
    public bool? DoctorHealthy { get; init; }

    /// <summary>Optional host upgrade hint for Route B installations.</summary>
    public string? HostUpgradeHint { get; init; }

    /// <summary>Optional structured error code when <see cref="Ok"/> is <see langword="false"/>.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>Optional diagnostic error message when <see cref="Ok"/> is <see langword="false"/>.</summary>
    public string? ErrorMessage { get; init; }

    /// <summary>Human-readable summary message.</summary>
    public string? Message { get; init; }

    /// <summary>Non-fatal warnings collected during probe, update, or cleanup.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];
}

/// <summary>
/// Aggregate counts for a remote update batch.
/// </summary>
public sealed record RemoteUpdateSummary(
    int Total,
    int Updated,
    int SkippedOffline,
    int SkippedUpToDate,
    int UpdateAvailable,
    int DryRun,
    int Failed);

/// <summary>
/// Structured result returned by <see cref="IRemoteUpdateOrchestrator.ExecuteAsync"/>.
/// </summary>
public sealed record RemoteUpdateBatchResult(
    int SchemaVersion,
    bool Ok,
    string Mode,
    string? TargetVersion,
    RemoteUpdateSummary Summary,
    IReadOnlyList<RemoteHostUpdateResult> Results);
