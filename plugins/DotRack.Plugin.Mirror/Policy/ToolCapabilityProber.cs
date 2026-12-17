using DotRack.Plugin.Mirror.Protocol;

namespace DotRack.Plugin.Mirror.Policy;

/// <summary>
/// Probes local <c>PATH</c> availability for exposed or allowlisted tools and builds
/// the <see cref="AgentCapabilitiesPayload"/> advertised in <c>AUTH_HELLO</c>.
/// </summary>
public sealed class ToolCapabilityProber
{
    private readonly Func<string?> _getPathEnv;
    private readonly Func<string?> _getPathExtEnv;
    private readonly Func<string, bool> _fileExists;
    private readonly bool _isWindows;

    /// <summary>
    /// Initializes a new instance of the <see cref="ToolCapabilityProber"/> class.
    /// </summary>
    public ToolCapabilityProber(
        Func<string?>? getPathEnv = null,
        Func<string?>? getPathExtEnv = null,
        Func<string, bool>? fileExists = null,
        bool? isWindowsOverride = null)
    {
        _getPathEnv = getPathEnv ?? (static () => Environment.GetEnvironmentVariable("PATH"));
        _getPathExtEnv = getPathExtEnv ?? (static () => Environment.GetEnvironmentVariable("PATHEXT"));
        _fileExists = fileExists ?? File.Exists;
        _isWindows = isWindowsOverride ?? OperatingSystem.IsWindows();
    }

    /// <summary>
    /// Builds an <see cref="AgentCapabilitiesPayload"/> summarizing <paramref name="policy"/> and probing
    /// the availability of configured tools.
    /// </summary>
    public AgentCapabilitiesPayload BuildCapabilities(AgentPolicyConfig policy)
    {
        ArgumentNullException.ThrowIfNull(policy);

        var candidateTools = policy.ExposeTools is { Count: > 0 }
            ? policy.ExposeTools
            : policy.AllowedCommands;

        List<ExposedToolPayload>? probedTools = null;
        if (candidateTools is { Count: > 0 })
        {
            probedTools = [];
            var seen = new HashSet<string>(_isWindows ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

            foreach (var rawName in candidateTools)
            {
                if (string.IsNullOrWhiteSpace(rawName))
                {
                    continue;
                }

                var toolName = rawName.Trim();
                if (!seen.Add(toolName))
                {
                    continue;
                }

                var resolvedPath = TryResolveExecutablePath(toolName);
                probedTools.Add(new ExposedToolPayload
                {
                    Name = toolName,
                    Available = resolvedPath is not null,
                    Path = resolvedPath,
                });
            }
        }

        return new AgentCapabilitiesPayload
        {
            PolicyMode = policy.EffectivePolicyMode,
            AllowShell = policy.EffectiveAllowShell,
            AllowedCommands = policy.IsAllowlistMode ? policy.AllowedCommands : null,
            ExposedTools = probedTools is { Count: > 0 } ? probedTools : null,
            SupportsE2ee = true,
            RequireE2ee = policy.RequireE2ee,
            SupportsDetach = true,
        };
    }

    /// <summary>
    /// Attempts to locate <paramref name="toolName"/> on disk or via <c>PATH</c>.
    /// </summary>
    public string? TryResolveExecutablePath(string toolName)
    {
        if (string.IsNullOrWhiteSpace(toolName))
        {
            return null;
        }

        var trimmed = toolName.Trim();
        if (trimmed.IndexOfAny(['/', '\\']) >= 0)
        {
            return _fileExists(trimmed) ? trimmed : null;
        }

        var pathValue = _getPathEnv();
        if (string.IsNullOrWhiteSpace(pathValue))
        {
            return null;
        }

        var pathSeparator = _isWindows ? ';' : ':';
        var directories = pathValue.Split(pathSeparator, StringSplitOptions.RemoveEmptyEntries);
        var extensions = GetCandidateExtensions(trimmed);

        foreach (var rawDir in directories)
        {
            var dir = rawDir.Trim().Trim('"');
            if (string.IsNullOrEmpty(dir))
            {
                continue;
            }

            foreach (var ext in extensions)
            {
                var candidate = Path.Combine(dir, trimmed + ext);
                if (_fileExists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private string[] GetCandidateExtensions(string toolName)
    {
        if (!_isWindows)
        {
            return [string.Empty];
        }

        if (Path.HasExtension(toolName))
        {
            return [string.Empty];
        }

        var rawPathExt = _getPathExtEnv();
        if (string.IsNullOrWhiteSpace(rawPathExt))
        {
            return [".exe", ".cmd", ".bat", ".com"];
        }

        var list = rawPathExt
            .Split(';', StringSplitOptions.RemoveEmptyEntries)
            .Select(static e => e.Trim().ToLowerInvariant())
            .Where(static e => e.StartsWith('.'))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return list.Length > 0 ? list : [".exe", ".cmd", ".bat", ".com"];
    }
}
