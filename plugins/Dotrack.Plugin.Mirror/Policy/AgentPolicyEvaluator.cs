using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Workspace;

namespace Dotrack.Plugin.Mirror.Policy;

/// <summary>
/// Result returned by <see cref="AgentPolicyEvaluator.Evaluate"/>.
/// </summary>
public sealed record PolicyEvaluationResult(
    bool Allowed,
    string? ErrorCode,
    string? Reason)
{
    /// <summary>Singleton result representing an allowed execution request.</summary>
    public static PolicyEvaluationResult Allow { get; } = new(true, null, null);

    /// <summary>Creates a denied policy evaluation result.</summary>
    public static PolicyEvaluationResult Deny(string errorCode, string reason) =>
        new(false, errorCode, reason);
}

/// <summary>
/// Evaluates incoming <see cref="ExecOpenPayload"/> requests against an <see cref="AgentPolicyConfig"/>,
/// enforcing E2EE requirements, shell restrictions, command deny/allow lists, canonical CWD boundaries,
/// dangerous environment variable blocking, and per-device overrides.
/// </summary>
public sealed class AgentPolicyEvaluator
{
    /// <summary>
    /// High-risk environment variable keys blocked automatically in <c>allowlist</c> mode
    /// unless explicitly permitted via <see cref="AgentPolicyConfig.AllowedEnvKeys"/>.
    /// </summary>
    public static IReadOnlySet<string> DangerousEnvKeys { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "PATH",
        "PATHEXT",
        "LD_PRELOAD",
        "LD_LIBRARY_PATH",
        "LD_AUDIT",
        "DYLD_INSERT_LIBRARIES",
        "DYLD_LIBRARY_PATH",
        "DYLD_FRAMEWORK_PATH",
        "NODE_OPTIONS",
        "PYTHONSTARTUP",
        "PYTHONPATH",
        "PYTHONHOME",
        "DOTNET_STARTUP_HOOKS",
        "COMPLUS_StartupHooks",
        "CORECLR_PROFILER",
        "CORECLR_PROFILER_PATH",
        "BASH_ENV",
        "ENV",
        "IFS",
        "GIT_SSH_COMMAND",
        "GIT_EXEC_PATH",
        "PERL5OPT",
        "RUBYOPT",
        "JAVA_TOOL_OPTIONS",
    };

    private readonly AgentPolicyConfig _basePolicy;
    private readonly bool _isWindows;
    private readonly string? _userHomeDirectoryOverride;

    /// <summary>
    /// Initializes a new instance of the <see cref="AgentPolicyEvaluator"/> class.
    /// </summary>
    public AgentPolicyEvaluator(
        AgentPolicyConfig? basePolicy = null,
        bool? isWindowsOverride = null,
        string? userHomeDirectoryOverride = null)
    {
        _basePolicy = basePolicy ?? AgentPolicyConfig.Unrestricted;
        _isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
        _userHomeDirectoryOverride = string.IsNullOrWhiteSpace(userHomeDirectoryOverride)
            ? null
            : userHomeDirectoryOverride;
    }

    private string EffectiveUserHomeDirectory =>
        _userHomeDirectoryOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Gets the base policy configured for this evaluator.</summary>
    public AgentPolicyConfig BasePolicy => _basePolicy;

    /// <summary>
    /// Evaluates <paramref name="open"/> with resolved <paramref name="effectiveWorkDir"/> and optional
    /// authenticated <paramref name="authenticatedClientDeviceId"/>.
    /// </summary>
    public PolicyEvaluationResult Evaluate(
        ExecOpenPayload open,
        string effectiveWorkDir,
        string? authenticatedClientDeviceId = null)
    {
        ArgumentNullException.ThrowIfNull(open);

        var policy = _basePolicy.ResolveForDevice(authenticatedClientDeviceId);

        // 1. E2EE requirement check
        if (policy.RequireE2ee)
        {
            if (open.E2ee is null)
            {
                return PolicyEvaluationResult.Deny(
                    MirrorErrorCodes.E2eeRequired,
                    "Target agent requires end-to-end encryption (--e2ee).");
            }

            if (!string.Equals(open.E2ee.Algorithm, MirrorProtocolConstants.E2eeAlgorithmX25519Aes256Gcm, StringComparison.Ordinal))
            {
                return PolicyEvaluationResult.Deny(
                    MirrorErrorCodes.E2eeHandshakeFailed,
                    $"Unsupported E2EE algorithm '{open.E2ee.Algorithm}'.");
            }
        }

        // 2. Shell execution check
        if (open.Shell && !policy.EffectiveAllowShell)
        {
            return PolicyEvaluationResult.Deny(
                MirrorErrorCodes.PolicyDenied,
                "Shell execution (--shell) is disabled by agent policy.");
        }

        // 3. Executable validation (DeniedCommands takes strict priority over AllowedCommands)
        if (open.Argv is null || open.Argv.Count == 0 || string.IsNullOrWhiteSpace(open.Argv[0]))
        {
            return PolicyEvaluationResult.Deny(
                MirrorErrorCodes.InvalidRequest,
                "Command argv[0] cannot be empty.");
        }

        var rawCommand = open.Argv[0].Trim();
        if (ContainsPathTraversal(rawCommand))
        {
            return PolicyEvaluationResult.Deny(
                MirrorErrorCodes.PolicyDenied,
                $"Executable '{rawCommand}' contains forbidden path traversal segments.");
        }

        var commandCheck = EvaluateCommand(rawCommand, policy);
        if (!commandCheck.Allowed)
        {
            return commandCheck;
        }

        // 4. Working directory boundary check
        if (policy.AllowedCwds is { Count: > 0 })
        {
            if (string.IsNullOrWhiteSpace(effectiveWorkDir) || !IsWithinAllowedCwds(effectiveWorkDir, policy.AllowedCwds))
            {
                return PolicyEvaluationResult.Deny(
                    MirrorErrorCodes.PolicyDenied,
                    $"Working directory '{effectiveWorkDir}' is outside permitted allowedCwds.");
            }
        }

        // 5. Environment variable filtering
        if (open.Env is { Count: > 0 })
        {
            var envCheck = EvaluateEnvironment(open.Env, policy);
            if (!envCheck.Allowed)
            {
                return envCheck;
            }
        }

        return PolicyEvaluationResult.Allow;
    }

    /// <summary>
    /// Evaluates a Stage 5 <see cref="FileOpenPayload"/> against the effective device policy,
    /// checking E2EE, direction permissions, upload size limit, canonical path normalization,
    /// symlink target resolution, and <c>allowedTransferRoots</c> (falling back to <c>allowedCwds</c>).
    /// </summary>
    public PolicyEvaluationResult EvaluateFileTransfer(
        FileOpenPayload open,
        string defaultWorkDir,
        out string? resolvedFullPath,
        string? authenticatedClientDeviceId = null)
    {
        ArgumentNullException.ThrowIfNull(open);
        resolvedFullPath = null;

        var policy = _basePolicy.ResolveForDevice(authenticatedClientDeviceId);
        var direction = open.Direction?.Trim().ToLowerInvariant();
        if (direction is not (MirrorProtocolConstants.FileDirectionUpload or MirrorProtocolConstants.FileDirectionDownload))
        {
            return PolicyEvaluationResult.Deny(
                MirrorErrorCodes.InvalidRequest,
                $"Invalid file transfer direction '{open.Direction}'. Expected 'upload' or 'download'.");
        }

        if (open.EntryType is not null && !MirrorProtocolConstants.IsValidFileEntryType(open.EntryType))
        {
            return PolicyEvaluationResult.Deny(
                MirrorErrorCodes.InvalidRequest,
                $"Invalid file transfer entryType '{open.EntryType}'. Expected 'file' or 'directory'.");
        }

        if (open.Compression is not null && !MirrorProtocolConstants.IsValidFileCompression(open.Compression))
        {
            return PolicyEvaluationResult.Deny(
                MirrorErrorCodes.InvalidRequest,
                $"Invalid file transfer compression '{open.Compression}'. Expected 'none' or 'gzip'.");
        }

        if (open.Excludes is { Count: > MirrorProtocolConstants.MaxDirectoryExcludePatterns })
        {
            return PolicyEvaluationResult.Deny(
                MirrorErrorCodes.InvalidRequest,
                $"Too many exclude patterns ({open.Excludes.Count}); maximum allowed is {MirrorProtocolConstants.MaxDirectoryExcludePatterns}.");
        }

        var isDirectory = string.Equals(open.EntryType, MirrorProtocolConstants.FileEntryTypeDirectory, StringComparison.Ordinal);

        // 1. E2EE requirement check
        if (policy.RequireE2ee)
        {
            if (open.E2ee is null)
            {
                return PolicyEvaluationResult.Deny(
                    MirrorErrorCodes.E2eeRequired,
                    "Target agent requires end-to-end encryption (--e2ee) for file transfers.");
            }

            if (!string.Equals(open.E2ee.Algorithm, MirrorProtocolConstants.E2eeAlgorithmX25519Aes256Gcm, StringComparison.Ordinal))
            {
                return PolicyEvaluationResult.Deny(
                    MirrorErrorCodes.E2eeHandshakeFailed,
                    $"Unsupported E2EE algorithm '{open.E2ee.Algorithm}'.");
            }
        }

        // 2. Direction permission check
        if (direction == MirrorProtocolConstants.FileDirectionUpload && !policy.EffectiveAllowFileUpload)
        {
            return PolicyEvaluationResult.Deny(
                MirrorErrorCodes.PolicyDenied,
                "File upload is disabled by agent policy.");
        }

        if (direction == MirrorProtocolConstants.FileDirectionDownload && !policy.EffectiveAllowFileDownload)
        {
            return PolicyEvaluationResult.Deny(
                MirrorErrorCodes.PolicyDenied,
                "File download is disabled by agent policy.");
        }

        // 3. Upload size validation
        if (direction == MirrorProtocolConstants.FileDirectionUpload)
        {
            if (open.FileSize < 0 || open.TotalUncompressedBytes is < 0 || open.FileCount is < 0)
            {
                return PolicyEvaluationResult.Deny(
                    MirrorErrorCodes.InvalidRequest,
                    $"Invalid negative file transfer size or count (fileSize={open.FileSize}, totalUncompressedBytes={open.TotalUncompressedBytes}, fileCount={open.FileCount}).");
            }

            if (isDirectory && open.FileCount is > MirrorProtocolConstants.MaxDirectoryEntries)
            {
                return PolicyEvaluationResult.Deny(
                    MirrorErrorCodes.FileTooLarge,
                    $"Directory fileCount {open.FileCount.Value} exceeds maximum permitted entries ({MirrorProtocolConstants.MaxDirectoryEntries}).");
            }

            var declaredBytes = isDirectory ? (open.TotalUncompressedBytes ?? 0L) : open.FileSize;
            if (policy.MaxFileSizeBytes is > 0 && declaredBytes > policy.MaxFileSizeBytes.Value)
            {
                return PolicyEvaluationResult.Deny(
                    MirrorErrorCodes.FileTooLarge,
                    $"Transfer size {declaredBytes} bytes exceeds agent maxFileSizeBytes ({policy.MaxFileSizeBytes.Value} bytes).");
            }
        }

        // 4. Path normalization + symlink escape protection
        if (string.IsNullOrWhiteSpace(open.RemotePath) || open.RemotePath.Contains('\0', StringComparison.Ordinal))
        {
            return PolicyEvaluationResult.Deny(
                MirrorErrorCodes.PathDenied,
                "Remote file path is empty or contains invalid characters.");
        }

        string candidateFullPath;
        try
        {
            var expandedRemote = MirrorWorkspaceResolver.ExpandUserHome(open.RemotePath.Trim(), EffectiveUserHomeDirectory);
            var expandedDefaultWorkDir = string.IsNullOrWhiteSpace(defaultWorkDir)
                ? defaultWorkDir
                : MirrorWorkspaceResolver.ExpandUserHome(defaultWorkDir, EffectiveUserHomeDirectory);
            var combined = Path.IsPathRooted(expandedRemote)
                ? expandedRemote
                : Path.Combine(expandedDefaultWorkDir, expandedRemote);
            candidateFullPath = Path.GetFullPath(combined);
        }
        catch (Exception ex)
        {
            return PolicyEvaluationResult.Deny(
                MirrorErrorCodes.PathDenied,
                $"Invalid remote path '{open.RemotePath}': {ex.Message}");
        }

        string realFullPath;
        try
        {
            realFullPath = ResolvePathWithSymlinks(candidateFullPath);
        }
        catch (Exception ex)
        {
            return PolicyEvaluationResult.Deny(
                MirrorErrorCodes.PathDenied,
                $"Unable to resolve remote path '{open.RemotePath}': {ex.Message}");
        }

        var allowedRoots = policy.EffectiveAllowedTransferRoots;
        if (allowedRoots is { Count: > 0 } && !IsWithinAllowedTransferRoots(realFullPath, allowedRoots))
        {
            return PolicyEvaluationResult.Deny(
                MirrorErrorCodes.PathDenied,
                $"Remote path '{open.RemotePath}' resolves outside permitted transfer roots.");
        }

        resolvedFullPath = realFullPath;
        return PolicyEvaluationResult.Allow;
    }

    /// <summary>
    /// Validates <paramref name="actualFileSize"/> against <see cref="AgentPolicyConfig.MaxFileSizeBytes"/>
    /// (used for <c>download</c> after inspecting the remote file metadata).
    /// </summary>
    public PolicyEvaluationResult CheckFileSizeLimit(long actualFileSize, string? authenticatedClientDeviceId = null)
    {
        var policy = _basePolicy.ResolveForDevice(authenticatedClientDeviceId);
        if (policy.MaxFileSizeBytes is > 0 && actualFileSize > policy.MaxFileSizeBytes.Value)
        {
            return PolicyEvaluationResult.Deny(
                MirrorErrorCodes.FileTooLarge,
                $"File size {actualFileSize} bytes exceeds agent maxFileSizeBytes ({policy.MaxFileSizeBytes.Value} bytes).");
        }

        return PolicyEvaluationResult.Allow;
    }

    /// <summary>
    /// Returns the effective <see cref="AgentPolicyConfig.MaxFileSizeBytes"/> limit for <paramref name="authenticatedClientDeviceId"/>,
    /// or <see langword="null"/> when no size limit is configured.
    /// </summary>
    public long? GetEffectiveMaxFileSizeBytes(string? authenticatedClientDeviceId = null)
    {
        var policy = _basePolicy.ResolveForDevice(authenticatedClientDeviceId);
        return policy.MaxFileSizeBytes is > 0 ? policy.MaxFileSizeBytes.Value : null;
    }

    /// <summary>
    /// Resolves symlinks along existing path ancestors and the leaf itself using
    /// <see cref="FileSystemInfo.ResolveLinkTarget(bool)"/> so symlink escapes outside allowed roots are detected
    /// even when the final file or subdirectories do not exist yet.
    /// </summary>
    public static string ResolvePathWithSymlinks(string fullPath)
    {
        const int maxPasses = 16;
        var current = Path.GetFullPath(fullPath);

        for (var pass = 0; pass < maxPasses; pass++)
        {
            var resolved = ResolvePathWithSymlinksSinglePass(current);
            if (string.Equals(resolved, current, StringComparison.Ordinal))
            {
                return resolved;
            }

            current = resolved;
        }

        return current;
    }

    private static string ResolvePathWithSymlinksSinglePass(string fullPath)
    {
        var normalized = Path.GetFullPath(fullPath);
        var root = Path.GetPathRoot(normalized);
        if (string.IsNullOrEmpty(root))
        {
            return normalized;
        }

        var relative = normalized[root.Length..];
        var segments = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        var current = root;

        for (var i = 0; i < segments.Length; i++)
        {
            var next = Path.Combine(current, segments[i]);
            var isLast = i == segments.Length - 1;

            if (Directory.Exists(next))
            {
                var dirInfo = new DirectoryInfo(next);
                var resolved = dirInfo.ResolveLinkTarget(returnFinalTarget: true);
                current = resolved is not null ? Path.GetFullPath(resolved.FullName) : Path.GetFullPath(next);
            }
            else if (File.Exists(next))
            {
                var fileInfo = new FileInfo(next);
                var resolved = fileInfo.ResolveLinkTarget(returnFinalTarget: true);
                current = resolved is not null ? Path.GetFullPath(resolved.FullName) : Path.GetFullPath(next);
            }
            else
            {
                // Non-existent segment (or broken symlink — check link target explicitly).
                var maybeFileLink = new FileInfo(next);
                if (maybeFileLink.LinkTarget is not null)
                {
                    var resolved = maybeFileLink.ResolveLinkTarget(returnFinalTarget: true);
                    if (resolved is not null)
                    {
                        current = Path.GetFullPath(resolved.FullName);
                        continue;
                    }
                }

                // Append remaining non-existent segments verbatim without further filesystem traversal.
                current = next;
                for (var j = i + 1; j < segments.Length; j++)
                {
                    current = Path.Combine(current, segments[j]);
                }

                return Path.GetFullPath(current);
            }

            if (isLast)
            {
                return current;
            }
        }

        return Path.GetFullPath(current);
    }

    private bool IsWithinAllowedTransferRoots(string resolvedCandidatePath, IReadOnlyList<string> allowedRoots)
    {
        var normalizedCandidate = NormalizeDirectoryPath(resolvedCandidatePath);
        var comparison = _isWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        foreach (var rawAllowed in allowedRoots)
        {
            if (string.IsNullOrWhiteSpace(rawAllowed))
            {
                continue;
            }

            string normalizedRoot;
            try
            {
                var expandedAllowed = MirrorWorkspaceResolver.ExpandUserHome(rawAllowed.Trim(), EffectiveUserHomeDirectory);
                normalizedRoot = NormalizeDirectoryPath(ResolvePathWithSymlinks(Path.GetFullPath(expandedAllowed)));
            }
            catch
            {
                continue;
            }

            if (string.Equals(normalizedCandidate, normalizedRoot, comparison))
            {
                return true;
            }

            var rootPrefix = normalizedRoot.EndsWith(Path.DirectorySeparatorChar)
                ? normalizedRoot
                : normalizedRoot + Path.DirectorySeparatorChar;

            if (normalizedCandidate.StartsWith(rootPrefix, comparison))
            {
                return true;
            }
        }

        return false;
    }

    private PolicyEvaluationResult EvaluateCommand(string rawCommand, AgentPolicyConfig policy)
    {
        var comparison = _isWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var hasSeparator = HasDirectorySeparator(rawCommand);
        var baseName = ExtractNormalizedCommandName(rawCommand, _isWindows);

        // DeniedCommands always wins (matches both full normalized command and basename).
        if (policy.DeniedCommands is { Count: > 0 })
        {
            foreach (var denied in policy.DeniedCommands)
            {
                if (string.IsNullOrWhiteSpace(denied))
                {
                    continue;
                }

                var normalizedDenied = NormalizePattern(denied, _isWindows);
                if (string.Equals(baseName, normalizedDenied, comparison) ||
                    string.Equals(NormalizePattern(rawCommand, _isWindows), normalizedDenied, comparison))
                {
                    return PolicyEvaluationResult.Deny(
                        MirrorErrorCodes.PolicyDenied,
                        $"Command '{rawCommand}' is explicitly denied by agent policy.");
                }
            }
        }

        if (!policy.IsAllowlistMode)
        {
            return PolicyEvaluationResult.Allow;
        }

        foreach (var allowed in policy.AllowedCommands!)
        {
            if (string.IsNullOrWhiteSpace(allowed))
            {
                continue;
            }

            var allowedTrimmed = allowed.Trim();
            var allowedHasSeparator = HasDirectorySeparator(allowedTrimmed);

            if (allowedHasSeparator)
            {
                // Full path allowlist entry requires canonical path equality.
                if (hasSeparator &&
                    string.Equals(
                        NormalizeFullCommandPath(rawCommand, _isWindows),
                        NormalizeFullCommandPath(allowedTrimmed, _isWindows),
                        comparison))
                {
                    return PolicyEvaluationResult.Allow;
                }
            }
            else if (!hasSeparator)
            {
                // Bare command name entry only matches bare invocations (blocks /tmp/evil/git path hijacking).
                if (string.Equals(baseName, NormalizePattern(allowedTrimmed, _isWindows), comparison))
                {
                    return PolicyEvaluationResult.Allow;
                }
            }
        }

        return PolicyEvaluationResult.Deny(
            MirrorErrorCodes.PolicyDenied,
            $"Command '{rawCommand}' is not permitted by agent allowlist policy.");
    }

    private PolicyEvaluationResult EvaluateEnvironment(
        IReadOnlyDictionary<string, string> requestedEnv,
        AgentPolicyConfig policy)
    {
        var hasExplicitAllowedEnv = policy.AllowedEnvKeys is { Count: > 0 };
        var allowedSet = hasExplicitAllowedEnv
            ? new HashSet<string>(
                policy.AllowedEnvKeys!.Where(static k => !string.IsNullOrWhiteSpace(k)).Select(static k => k.Trim()),
                _isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            : null;

        foreach (var key in requestedEnv.Keys)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                return PolicyEvaluationResult.Deny(MirrorErrorCodes.PolicyDenied, "Empty environment variable name is not allowed.");
            }

            if (allowedSet is not null)
            {
                if (!allowedSet.Contains(key))
                {
                    return PolicyEvaluationResult.Deny(
                        MirrorErrorCodes.PolicyDenied,
                        $"Environment variable '{key}' is not in agent allowedEnvKeys.");
                }
            }
            else if (policy.IsAllowlistMode && DangerousEnvKeys.Contains(key))
            {
                return PolicyEvaluationResult.Deny(
                    MirrorErrorCodes.PolicyDenied,
                    $"Dangerous environment variable '{key}' is blocked in allowlist mode unless explicitly listed in allowedEnvKeys.");
            }
        }

        return PolicyEvaluationResult.Allow;
    }

    private bool IsWithinAllowedCwds(string candidateDir, IReadOnlyList<string> allowedCwds)
    {
        string normalizedCandidate;
        try
        {
            var expandedCandidate = MirrorWorkspaceResolver.ExpandUserHome(candidateDir.Trim(), EffectiveUserHomeDirectory);
            normalizedCandidate = NormalizeDirectoryPath(ResolvePathWithSymlinks(Path.GetFullPath(expandedCandidate)));
        }
        catch
        {
            return false;
        }

        var comparison = _isWindows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        foreach (var rawAllowed in allowedCwds)
        {
            if (string.IsNullOrWhiteSpace(rawAllowed))
            {
                continue;
            }

            string normalizedRoot;
            try
            {
                var expandedAllowed = MirrorWorkspaceResolver.ExpandUserHome(rawAllowed.Trim(), EffectiveUserHomeDirectory);
                normalizedRoot = NormalizeDirectoryPath(ResolvePathWithSymlinks(Path.GetFullPath(expandedAllowed)));
            }
            catch
            {
                continue;
            }

            if (string.Equals(normalizedCandidate, normalizedRoot, comparison))
            {
                return true;
            }

            var rootPrefix = normalizedRoot.EndsWith(Path.DirectorySeparatorChar)
                ? normalizedRoot
                : normalizedRoot + Path.DirectorySeparatorChar;

            if (normalizedCandidate.StartsWith(rootPrefix, comparison))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeDirectoryPath(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath);
        if (!string.IsNullOrEmpty(root) && string.Equals(fullPath, root, StringComparison.Ordinal))
        {
            return fullPath;
        }

        return fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    }

    private static bool ContainsPathTraversal(string command)
    {
        var segments = command.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var segment in segments)
        {
            if (string.Equals(segment, "..", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasDirectorySeparator(string command) =>
        command.IndexOfAny(['/', '\\']) >= 0;

    private static string ExtractNormalizedCommandName(string command, bool isWindows)
    {
        var lastSep = command.LastIndexOfAny(['/', '\\']);
        var name = lastSep >= 0 ? command[(lastSep + 1)..] : command;
        return NormalizePattern(name, isWindows);
    }

    private static string NormalizePattern(string name, bool isWindows)
    {
        var trimmed = name.Trim();
        if (isWindows && trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && trimmed.Length > 4)
        {
            return trimmed[..^4];
        }

        return trimmed;
    }

    private static string NormalizeFullCommandPath(string path, bool isWindows)
    {
        var normalized = Path.GetFullPath(path.Trim());
        if (isWindows && normalized.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && normalized.Length > 4)
        {
            return normalized[..^4];
        }

        return normalized;
    }
}
