using DotRack.Plugin.Mirror.Protocol;

namespace DotRack.Plugin.Mirror.Policy;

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

    /// <summary>
    /// Initializes a new instance of the <see cref="AgentPolicyEvaluator"/> class.
    /// </summary>
    public AgentPolicyEvaluator(AgentPolicyConfig? basePolicy = null, bool? isWindowsOverride = null)
    {
        _basePolicy = basePolicy ?? AgentPolicyConfig.Unrestricted;
        _isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
    }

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
            normalizedCandidate = NormalizeDirectoryPath(Path.GetFullPath(candidateDir));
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
                normalizedRoot = NormalizeDirectoryPath(Path.GetFullPath(rawAllowed.Trim()));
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
