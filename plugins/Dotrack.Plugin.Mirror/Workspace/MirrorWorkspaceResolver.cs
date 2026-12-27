using Dotrack.Abstractions.Commands;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.Policy;
using Dotrack.Plugin.Mirror.Security;
using Dotrack.Plugin.Mirror.Service;

namespace Dotrack.Plugin.Mirror.Workspace;

/// <summary>
/// Resolved Mirror workspace directory together with its winning configuration source.
/// </summary>
/// <param name="Path">Absolute normalized path to the resolved workspace directory.</param>
/// <param name="Source">Winning source identifier (<c>cli</c>, <c>env</c>, <c>profile</c>, <c>config</c>, or <c>default</c>).</param>
/// <param name="IsDefault"><see langword="true"/> when the built-in <c>~/.dotrack/workspace</c> default was selected.</param>
/// <param name="RawValue">Optional raw value before <c>~</c> expansion and full-path normalization.</param>
public sealed record ResolvedWorkspaceInfo(
    string Path,
    string Source,
    bool IsDefault,
    string? RawValue = null);

/// <summary>
/// Describes a stale <c>.dotrack-mirror-update-*</c> staging directory discovered inside the workspace.
/// </summary>
/// <param name="Name">Directory name relative to the workspace root.</param>
/// <param name="FullPath">Absolute normalized path to the candidate directory.</param>
/// <param name="SizeBytes">Best-effort total size in bytes of regular files within the directory.</param>
/// <param name="LastWriteTimeUtc">Last write timestamp in UTC.</param>
public sealed record WorkspaceCleanupCandidate(
    string Name,
    string FullPath,
    long SizeBytes,
    DateTimeOffset LastWriteTimeUtc);

/// <summary>
/// Summary returned by <see cref="MirrorWorkspaceResolver.CleanStaleUpdateDirectories"/>.
/// </summary>
/// <param name="WorkspacePath">Absolute workspace directory scanned.</param>
/// <param name="DryRun"><see langword="true"/> when no directories were removed.</param>
/// <param name="Candidates">Matching stale staging directories discovered.</param>
/// <param name="DeletedCount">Number of directories deleted during this run.</param>
/// <param name="ReclaimedBytes">Total bytes accounted for by deleted directories.</param>
/// <param name="Errors">Non-fatal error messages encountered while deleting individual directories.</param>
public sealed record WorkspaceCleanupResult(
    string WorkspacePath,
    bool DryRun,
    IReadOnlyList<WorkspaceCleanupCandidate> Candidates,
    int DeletedCount,
    long ReclaimedBytes,
    IReadOnlyList<string> Errors);

/// <summary>
/// Resolves, initializes, validates, sandboxes, and cleans the Mirror default business workspace
/// (<c>~/.dotrack/workspace</c>) without touching host configuration or secret storage.
/// </summary>
public sealed class MirrorWorkspaceResolver
{
    /// <summary>Hidden root directory name under the user home directory.</summary>
    public const string DotrackDirectoryName = ".dotrack";

    /// <summary>Default workspace subdirectory name under <c>~/.dotrack</c>.</summary>
    public const string WorkspaceDirectoryName = "workspace";

    /// <summary>Prefix identifying legacy remote self-update staging directories safe to clean.</summary>
    public const string StaleUpdateDirectoryPrefix = ".dotrack-mirror-update-";

    /// <summary>Source label when <c>--workdir</c> was supplied explicitly on the command line.</summary>
    public const string SourceCli = "cli";

    /// <summary>Source label when <c>DOTRACK_MIRROR__WORKDIR</c> was supplied via environment variable.</summary>
    public const string SourceEnv = "env";

    /// <summary>Source label when <c>profile.WorkDir</c> was loaded from plugin profile settings.</summary>
    public const string SourceProfile = "profile";

    /// <summary>Source label when <c>mirror:workDir</c> was loaded from host <c>IConfiguration</c>.</summary>
    public const string SourceConfig = "config";

    /// <summary>Source label when no override was configured and <c>~/.dotrack/workspace</c> was selected.</summary>
    public const string SourceDefault = "default";

    private static readonly MirrorProfileSettingsStore SharedProfileStore = new();
    private static readonly IEnvironmentVariableProvider DefaultEnvironmentProvider = new SystemEnvironmentVariableProvider();

    private readonly IServicePlatformProvider _platformProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorWorkspaceResolver"/> class.
    /// </summary>
    public MirrorWorkspaceResolver(IServicePlatformProvider? platformProvider = null)
    {
        _platformProvider = platformProvider ?? new SystemServicePlatformProvider();
    }

    /// <summary>Gets the user home directory exposed by the injected platform provider.</summary>
    public string UserHomeDirectory => _platformProvider.UserHomeDirectory;

    /// <summary>
    /// Returns the absolute normalized default Mirror workspace path (<c>~/.dotrack/workspace</c>).
    /// </summary>
    public string GetDefaultWorkspacePath()
    {
        var home = _platformProvider.UserHomeDirectory;
        if (string.IsNullOrWhiteSpace(home))
        {
            throw new InvalidOperationException("User home directory could not be determined for the default Mirror workspace.");
        }

        return Path.GetFullPath(Path.Combine(home, DotrackDirectoryName, WorkspaceDirectoryName));
    }

    /// <summary>
    /// Expands <c>~</c>, <c>~/...</c>, and <c>~\...</c> against <paramref name="userHomeDirectory"/>.
    /// Never expands cross-user forms such as <c>~otheruser</c> or <c>~otheruser/path</c>.
    /// </summary>
    public static string ExpandUserHome(string rawPath, string? userHomeDirectory)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return rawPath;
        }

        var trimmed = rawPath.Trim();
        if (string.IsNullOrWhiteSpace(userHomeDirectory))
        {
            return trimmed;
        }

        var home = userHomeDirectory.Trim();
        if (string.Equals(trimmed, "~", StringComparison.Ordinal))
        {
            return home;
        }

        if (trimmed.StartsWith("~/", StringComparison.Ordinal) ||
            trimmed.StartsWith("~\\", StringComparison.Ordinal))
        {
            var relative = trimmed[2..].TrimStart('/', '\\');
            if (relative.Length == 0)
            {
                return home;
            }

            relative = relative
                .Replace('/', Path.DirectorySeparatorChar)
                .Replace('\\', Path.DirectorySeparatorChar);
            return Path.Combine(home, relative);
        }

        return trimmed;
    }

    /// <summary>
    /// Expands <c>~</c>, <c>~/...</c>, and <c>~\...</c> against this resolver's injected user home directory.
    /// </summary>
    public string ExpandUserHome(string rawPath) => ExpandUserHome(rawPath, _platformProvider.UserHomeDirectory);

    /// <summary>
    /// Resolves the effective workspace using the layered precedence:
    /// <c>cli</c> &gt; <c>env</c> (<c>DOTRACK_MIRROR__WORKDIR</c>) &gt; <c>profile</c> &gt; <c>config</c> &gt; <c>default</c>.
    /// </summary>
    public ResolvedWorkspaceInfo Resolve(
        string? cliWorkDir,
        string? envWorkDir,
        string? profileWorkDir,
        string? configWorkDir,
        string commandName = "mirror up")
    {
        if (TryPickRaw(cliWorkDir) is { } cli)
        {
            return BuildResolved(cli, SourceCli, isDefault: false, commandName);
        }

        if (TryPickRaw(envWorkDir) is { } env)
        {
            return BuildResolved(env, SourceEnv, isDefault: false, commandName);
        }

        if (TryPickRaw(profileWorkDir) is { } profile)
        {
            return BuildResolved(profile, SourceProfile, isDefault: false, commandName);
        }

        if (TryPickRaw(configWorkDir) is { } config)
        {
            return BuildResolved(config, SourceConfig, isDefault: false, commandName);
        }

        return new ResolvedWorkspaceInfo(
            Path: GetDefaultWorkspacePath(),
            Source: SourceDefault,
            IsDefault: true,
            RawValue: null);
    }

    /// <summary>
    /// Resolves the effective workspace from an <see cref="ICommandContext"/>, explicitly checking
    /// <see cref="MirrorSettings.TryGetEnvironmentOverride(IEnvironmentVariableProvider?, string)"/>
    /// before <c>profile.WorkDir</c> and <c>IConfiguration["mirror:workDir"]</c> so environment overrides
    /// are attributed to <c>env</c> rather than <c>config</c>.
    /// </summary>
    public ResolvedWorkspaceInfo Resolve(
        ICommandContext context,
        string? cliWorkDir = null,
        MirrorProfileSettingsStore? profileStore = null,
        IEnvironmentVariableProvider? envProvider = null,
        string commandName = "mirror up")
    {
        ArgumentNullException.ThrowIfNull(context);

        var effectiveEnv = ResolveEnvironmentProvider(context, envProvider);
        var envWorkDir = MirrorSettings.TryGetEnvironmentOverride(effectiveEnv, MirrorConfigurationKeys.WorkDir);

        var store = profileStore ?? SharedProfileStore;
        var profileWorkDir = !string.IsNullOrWhiteSpace(context.Paths?.DataDirectory)
            ? store.Load(context.Paths.DataDirectory, context.ActiveProfile).WorkDir
            : null;

        var configWorkDir = context.Configuration[MirrorConfigurationKeys.WorkDir];
        return Resolve(cliWorkDir, envWorkDir, profileWorkDir, configWorkDir, commandName);
    }

    /// <summary>
    /// Ensures the resolved workspace directory exists. Automatically creates the default
    /// <c>~/.dotrack/workspace</c> directory; throws <see cref="CommandUsageException"/> when an
    /// explicit override from CLI, environment, profile, or config points to a missing directory.
    /// </summary>
    public string EnsureReady(ResolvedWorkspaceInfo resolved, string commandName = "mirror up")
    {
        ArgumentNullException.ThrowIfNull(resolved);

        if (resolved.IsDefault)
        {
            if (!Directory.Exists(resolved.Path))
            {
                Directory.CreateDirectory(resolved.Path);
            }

            return resolved.Path;
        }

        if (!Directory.Exists(resolved.Path))
        {
            var optionHint = string.Equals(resolved.Source, SourceCli, StringComparison.Ordinal)
                ? "--workdir"
                : null;
            var sourceLabel = FormatSourceLabel(resolved.Source);
            throw new CommandUsageException(
                $"Working directory does not exist: '{resolved.Path}' (source: {sourceLabel}).",
                commandName,
                optionHint);
        }

        return resolved.Path;
    }

    /// <summary>
    /// Detects whether <paramref name="workspacePath"/> overlaps with (equals, contains, or resides inside)
    /// the host <paramref name="configDirectory"/> or <paramref name="dataDirectory"/>, returning human-readable
    /// security warnings suitable for <c>stderr</c>.
    /// </summary>
    public IReadOnlyList<string> DetectHostDirectoryOverlapWarnings(
        string workspacePath,
        string? configDirectory,
        string? dataDirectory)
    {
        var warnings = new List<string>();
        if (string.IsNullOrWhiteSpace(workspacePath))
        {
            return warnings;
        }

        string canonicalWorkspace;
        try
        {
            canonicalWorkspace = NormalizeCanonicalPath(ExpandUserHome(workspacePath));
        }
        catch
        {
            return warnings;
        }

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        CheckOverlap(warnings, canonicalWorkspace, configDirectory, "config directory", comparison);
        CheckOverlap(warnings, canonicalWorkspace, dataDirectory, "data directory", comparison);
        return warnings;
    }

    /// <summary>
    /// Applies optional workspace sandboxing to <paramref name="basePolicy"/>. When
    /// <paramref name="restrictToWorkspace"/> is <see langword="true"/>, constrains
    /// <see cref="AgentPolicyConfig.AllowedCwds"/> (and via fallback
    /// <see cref="AgentPolicyConfig.EffectiveAllowedTransferRoots"/>) to <paramref name="workspacePath"/>,
    /// rejects any base or per-device path override escaping the workspace, and normalizes empty
    /// per-device root lists to <see langword="null"/> so <see cref="AgentPolicyConfig.ResolveForDevice"/>
    /// cannot silently clear the baseline restriction.
    /// </summary>
    public AgentPolicyConfig ApplyWorkspaceSandbox(
        AgentPolicyConfig basePolicy,
        string workspacePath,
        bool restrictToWorkspace,
        string commandName = "mirror up")
    {
        ArgumentNullException.ThrowIfNull(basePolicy);
        if (!restrictToWorkspace)
        {
            return basePolicy;
        }

        if (string.IsNullOrWhiteSpace(workspacePath))
        {
            throw new CommandUsageException("Workspace path cannot be empty when workspace sandboxing is enabled.", commandName, "--workdir");
        }

        string canonicalWorkspace;
        try
        {
            canonicalWorkspace = NormalizeCanonicalPath(ExpandUserHome(workspacePath));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new CommandUsageException($"Invalid workspace path '{workspacePath}': {ex.Message}", commandName, "--workdir", ex);
        }

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var normalizedBaseCwds = ValidateAndNormalizePolicyRoots(
            basePolicy.AllowedCwds,
            canonicalWorkspace,
            "allowedCwds",
            commandName,
            deviceId: null,
            comparison) ?? [canonicalWorkspace];

        var normalizedBaseTransferRoots = ValidateAndNormalizePolicyRoots(
            basePolicy.AllowedTransferRoots,
            canonicalWorkspace,
            "allowedTransferRoots",
            commandName,
            deviceId: null,
            comparison);

        IReadOnlyDictionary<string, DevicePolicyOverride>? normalizedDevicePolicies = null;
        if (basePolicy.DevicePolicies is { Count: > 0 })
        {
            var dict = new Dictionary<string, DevicePolicyOverride>(StringComparer.Ordinal);
            foreach (var (deviceId, overrideConfig) in basePolicy.DevicePolicies)
            {
                if (overrideConfig is null)
                {
                    continue;
                }

                // Normalize non-null empty arrays (Count == 0) to null so ResolveForDevice
                // cannot wipe out the workspace sandbox baseline with an empty list.
                var deviceCwds = ValidateAndNormalizePolicyRoots(
                    overrideConfig.AllowedCwds,
                    canonicalWorkspace,
                    "allowedCwds",
                    commandName,
                    deviceId,
                    comparison);

                var deviceTransferRoots = ValidateAndNormalizePolicyRoots(
                    overrideConfig.AllowedTransferRoots,
                    canonicalWorkspace,
                    "allowedTransferRoots",
                    commandName,
                    deviceId,
                    comparison);

                dict[deviceId] = overrideConfig with
                {
                    AllowedCwds = deviceCwds,
                    AllowedTransferRoots = deviceTransferRoots,
                };
            }

            normalizedDevicePolicies = dict;
        }

        return basePolicy with
        {
            AllowedCwds = normalizedBaseCwds,
            AllowedTransferRoots = normalizedBaseTransferRoots,
            DevicePolicies = normalizedDevicePolicies,
        };
    }

    /// <summary>
    /// Scans direct child directories of <paramref name="workspacePath"/> for non-symlink directories
    /// whose names start with <see cref="StaleUpdateDirectoryPrefix"/>.
    /// </summary>
    public IReadOnlyList<WorkspaceCleanupCandidate> InspectCleanupCandidates(string workspacePath)
    {
        if (string.IsNullOrWhiteSpace(workspacePath))
        {
            return [];
        }

        string canonicalWorkspace;
        try
        {
            canonicalWorkspace = NormalizeCanonicalPath(ExpandUserHome(workspacePath));
        }
        catch
        {
            return [];
        }

        if (!Directory.Exists(canonicalWorkspace))
        {
            return [];
        }

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var candidates = new List<WorkspaceCleanupCandidate>();
        var workspaceInfo = new DirectoryInfo(canonicalWorkspace);
        IEnumerable<DirectoryInfo> directories;
        try
        {
            directories = workspaceInfo.EnumerateDirectories($"{StaleUpdateDirectoryPrefix}*", SearchOption.TopDirectoryOnly);
        }
        catch
        {
            return [];
        }

        foreach (var dir in directories)
        {
            if (!IsSafeCleanupCandidate(dir, canonicalWorkspace, comparison, out var fullPath))
            {
                continue;
            }

            var sizeBytes = ComputeDirectorySizeSafe(fullPath);
            DateTimeOffset lastWriteUtc;
            try
            {
                lastWriteUtc = new DateTimeOffset(dir.LastWriteTimeUtc, TimeSpan.Zero);
            }
            catch
            {
                lastWriteUtc = DateTimeOffset.MinValue;
            }

            candidates.Add(new WorkspaceCleanupCandidate(dir.Name, fullPath, sizeBytes, lastWriteUtc));
        }

        candidates.Sort(static (a, b) => StringComparer.Ordinal.Compare(a.Name, b.Name));
        return candidates;
    }

    /// <summary>
    /// Removes stale <c>.dotrack-mirror-update-*</c> direct subdirectories inside <paramref name="workspacePath"/>
    /// (or reports them without modifying disk when <paramref name="dryRun"/> is <see langword="true"/>).
    /// </summary>
    public WorkspaceCleanupResult CleanStaleUpdateDirectories(string workspacePath, bool dryRun)
    {
        var canonicalWorkspace = string.IsNullOrWhiteSpace(workspacePath)
            ? workspacePath
            : NormalizeCanonicalPath(ExpandUserHome(workspacePath));
        var candidates = InspectCleanupCandidates(canonicalWorkspace);
        if (dryRun || candidates.Count == 0)
        {
            return new WorkspaceCleanupResult(
                WorkspacePath: canonicalWorkspace,
                DryRun: dryRun,
                Candidates: candidates,
                DeletedCount: 0,
                ReclaimedBytes: 0,
                Errors: []);
        }

        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var deletedCount = 0;
        long reclaimedBytes = 0;
        var errors = new List<string>();

        foreach (var candidate in candidates)
        {
            try
            {
                var dir = new DirectoryInfo(candidate.FullPath);
                if (!dir.Exists)
                {
                    continue;
                }

                if (!IsSafeCleanupCandidate(dir, canonicalWorkspace, comparison, out var verifiedPath))
                {
                    continue;
                }

                Directory.Delete(verifiedPath, recursive: true);
                deletedCount++;
                reclaimedBytes += candidate.SizeBytes;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add($"Failed to remove '{candidate.Name}': {ex.Message}");
            }
        }

        return new WorkspaceCleanupResult(
            WorkspacePath: canonicalWorkspace,
            DryRun: false,
            Candidates: candidates,
            DeletedCount: deletedCount,
            ReclaimedBytes: reclaimedBytes,
            Errors: errors);
    }

    private ResolvedWorkspaceInfo BuildResolved(string rawValue, string source, bool isDefault, string commandName)
    {
        var expanded = ExpandUserHome(rawValue, _platformProvider.UserHomeDirectory);
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(expanded);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            var optionHint = string.Equals(source, SourceCli, StringComparison.Ordinal) ? "--workdir" : null;
            throw new CommandUsageException(
                $"Invalid working directory '{rawValue}' (source: {FormatSourceLabel(source)}): {ex.Message}",
                commandName,
                optionHint,
                ex);
        }

        return new ResolvedWorkspaceInfo(fullPath, source, isDefault, rawValue);
    }

    private void CheckOverlap(
        List<string> warnings,
        string canonicalWorkspace,
        string? rawHostDir,
        string hostDirLabel,
        StringComparison comparison)
    {
        if (string.IsNullOrWhiteSpace(rawHostDir))
        {
            return;
        }

        string canonicalHostDir;
        try
        {
            canonicalHostDir = NormalizeCanonicalPath(ExpandUserHome(rawHostDir));
        }
        catch
        {
            return;
        }

        if (string.Equals(canonicalWorkspace, canonicalHostDir, comparison))
        {
            warnings.Add(
                $"Security warning: workspace directory '{canonicalWorkspace}' is identical to the host {hostDirLabel} '{canonicalHostDir}'. " +
                "Isolate the workspace (for example, ~/.dotrack/workspace) to avoid exposing configuration, state, or secrets.");
        }
        else if (IsStrictlyInside(canonicalWorkspace, canonicalHostDir, comparison))
        {
            warnings.Add(
                $"Security warning: workspace directory '{canonicalWorkspace}' is inside the host {hostDirLabel} '{canonicalHostDir}'. " +
                "Isolate the workspace (for example, ~/.dotrack/workspace) to avoid exposing configuration, state, or secrets.");
        }
        else if (IsStrictlyInside(canonicalHostDir, canonicalWorkspace, comparison))
        {
            warnings.Add(
                $"Security warning: workspace directory '{canonicalWorkspace}' contains the host {hostDirLabel} '{canonicalHostDir}'. " +
                "Isolate the workspace (for example, ~/.dotrack/workspace) to avoid exposing configuration, state, or secrets.");
        }
    }

    private IReadOnlyList<string>? ValidateAndNormalizePolicyRoots(
        IReadOnlyList<string>? rawRoots,
        string canonicalWorkspace,
        string fieldName,
        string commandName,
        string? deviceId,
        StringComparison comparison)
    {
        if (rawRoots is null || rawRoots.Count == 0)
        {
            return null;
        }

        var normalized = new List<string>(rawRoots.Count);
        var seen = new HashSet<string>(StringComparer.FromComparison(comparison));

        foreach (var rawEntry in rawRoots)
        {
            if (string.IsNullOrWhiteSpace(rawEntry))
            {
                continue;
            }

            string canonicalEntry;
            try
            {
                canonicalEntry = NormalizeCanonicalPath(ExpandUserHome(rawEntry));
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                var scope = deviceId is null ? fieldName : $"devicePolicies[{deviceId}].{fieldName}";
                throw new CommandUsageException(
                    $"Invalid path '{rawEntry}' in {scope}: {ex.Message}",
                    commandName,
                    "--workspace-only",
                    ex);
            }

            if (!IsEqualOrInside(canonicalEntry, canonicalWorkspace, comparison))
            {
                var scope = deviceId is null ? fieldName : $"devicePolicies[{deviceId}].{fieldName}";
                throw new CommandUsageException(
                    $"Workspace sandbox conflict: {scope} entry '{rawEntry}' resolves to '{canonicalEntry}', which is outside workspace '{canonicalWorkspace}'.",
                    commandName,
                    "--workspace-only");
            }

            if (seen.Add(canonicalEntry))
            {
                normalized.Add(canonicalEntry);
            }
        }

        return normalized.Count == 0 ? null : normalized;
    }

    private static bool IsSafeCleanupCandidate(
        DirectoryInfo dir,
        string canonicalWorkspace,
        StringComparison comparison,
        out string fullPath)
    {
        fullPath = string.Empty;
        if (!dir.Name.StartsWith(StaleUpdateDirectoryPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        if (dir.LinkTarget is not null)
        {
            return false;
        }

        try
        {
            if ((dir.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                return false;
            }
        }
        catch
        {
            return false;
        }

        string candidateFull;
        try
        {
            candidateFull = TrimTrailingSeparators(Path.GetFullPath(dir.FullName));
        }
        catch
        {
            return false;
        }

        if (!IsStrictlyInside(candidateFull, canonicalWorkspace, comparison))
        {
            return false;
        }

        var parentDir = Path.GetDirectoryName(candidateFull);
        if (parentDir is null ||
            !string.Equals(TrimTrailingSeparators(parentDir), canonicalWorkspace, comparison))
        {
            return false;
        }

        string resolvedCandidate;
        try
        {
            resolvedCandidate = NormalizeCanonicalPath(candidateFull);
        }
        catch
        {
            return false;
        }

        if (!IsStrictlyInside(resolvedCandidate, canonicalWorkspace, comparison))
        {
            return false;
        }

        fullPath = candidateFull;
        return true;
    }

    private static long ComputeDirectorySizeSafe(string directoryPath)
    {
        long total = 0;
        var pending = new Stack<string>();
        pending.Push(directoryPath);

        while (pending.Count > 0)
        {
            var current = pending.Pop();
            try
            {
                foreach (var entry in new DirectoryInfo(current).EnumerateFileSystemInfos("*", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        if (entry.LinkTarget is not null || (entry.Attributes & FileAttributes.ReparsePoint) != 0)
                        {
                            continue;
                        }

                        if (entry is FileInfo file)
                        {
                            total += file.Length;
                        }
                        else if (entry is DirectoryInfo subDir)
                        {
                            pending.Push(subDir.FullName);
                        }
                    }
                    catch
                    {
                        // Skip unreadable entries during best-effort size calculation.
                    }
                }
            }
            catch
            {
                // Skip unreadable directories during best-effort size calculation.
            }
        }

        return total;
    }

    private static string NormalizeCanonicalPath(string path) =>
        TrimTrailingSeparators(AgentPolicyEvaluator.ResolvePathWithSymlinks(Path.GetFullPath(path)));

    private static string TrimTrailingSeparators(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath);
        if (!string.IsNullOrEmpty(root) && string.Equals(fullPath, root, StringComparison.Ordinal))
        {
            return fullPath;
        }

        return fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static bool IsEqualOrInside(string candidate, string root, StringComparison comparison) =>
        string.Equals(candidate, root, comparison) || IsStrictlyInside(candidate, root, comparison);

    private static bool IsStrictlyInside(string candidate, string root, StringComparison comparison)
    {
        var prefix = root.EndsWith(Path.DirectorySeparatorChar)
            ? root
            : root + Path.DirectorySeparatorChar;
        return candidate.Length > prefix.Length && candidate.StartsWith(prefix, comparison);
    }

    private static string? TryPickRaw(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string FormatSourceLabel(string source) => source switch
    {
        SourceCli => "--workdir",
        SourceEnv => MirrorSettings.GetEnvironmentVariableName(MirrorConfigurationKeys.WorkDir),
        SourceProfile => "profile workDir",
        SourceConfig => MirrorConfigurationKeys.WorkDir,
        SourceDefault => "default",
        _ => source,
    };

    private static IEnvironmentVariableProvider ResolveEnvironmentProvider(
        ICommandContext context,
        IEnvironmentVariableProvider? explicitProvider)
    {
        if (explicitProvider is not null)
        {
            return explicitProvider;
        }

        if (context.Services?.GetService(typeof(IEnvironmentVariableProvider)) is IEnvironmentVariableProvider registered)
        {
            return registered;
        }

        return DefaultEnvironmentProvider;
    }
}
