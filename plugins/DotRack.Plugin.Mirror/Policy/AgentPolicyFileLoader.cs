using System.Text;
using System.Text.Json;
using DotRack.Abstractions.Commands;
using DotRack.Plugin.Mirror.Protocol;

namespace DotRack.Plugin.Mirror.Policy;

/// <summary>
/// Loads JSON <see cref="AgentPolicyConfig"/> files and merges CLI option overrides cleanly.
/// </summary>
public static class AgentPolicyFileLoader
{
    /// <summary>
    /// Reads and validates an <see cref="AgentPolicyConfig"/> JSON file from <paramref name="filePath"/>.
    /// </summary>
    public static AgentPolicyConfig LoadFromFile(string filePath, string? commandName = null)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new CommandUsageException("Policy file path cannot be empty.", commandName, "--policy-file");
        }

        var fullPath = Path.GetFullPath(filePath.Trim());
        if (!File.Exists(fullPath))
        {
            throw new CommandUsageException($"Policy file not found: '{fullPath}'.", commandName, "--policy-file");
        }

        try
        {
            var json = File.ReadAllText(fullPath, Encoding.UTF8);
            var parsed = JsonSerializer.Deserialize<AgentPolicyConfig>(json, MirrorFrameCodec.JsonOptions);
            if (parsed is null)
            {
                throw new CommandUsageException($"Policy file '{fullPath}' deserialized to null.", commandName, "--policy-file");
            }

            return parsed;
        }
        catch (JsonException ex)
        {
            throw new CommandUsageException($"Invalid policy JSON in '{fullPath}': {ex.Message}", commandName, "--policy-file", ex);
        }
        catch (IOException ex)
        {
            throw new CommandUsageException($"Failed to read policy file '{fullPath}': {ex.Message}", commandName, "--policy-file", ex);
        }
    }

    /// <summary>
    /// Merges optional CLI policy overrides on top of a base <see cref="AgentPolicyConfig"/>.
    /// </summary>
    public static AgentPolicyConfig MergeCliOverrides(
        AgentPolicyConfig? basePolicy,
        IReadOnlyList<string>? allowCommands = null,
        IReadOnlyList<string>? denyCommands = null,
        IReadOnlyList<string>? allowCwds = null,
        bool? allowShell = null,
        IReadOnlyList<string>? allowEnvKeys = null,
        IReadOnlyList<string>? exposeTools = null,
        bool? requireE2ee = null)
    {
        var effective = basePolicy ?? AgentPolicyConfig.Unrestricted;

        return new AgentPolicyConfig
        {
            AllowShell = allowShell ?? effective.AllowShell,
            AllowedCommands = MergeLists(effective.AllowedCommands, allowCommands),
            DeniedCommands = MergeLists(effective.DeniedCommands, denyCommands),
            AllowedCwds = MergeLists(effective.AllowedCwds, allowCwds),
            AllowedEnvKeys = MergeLists(effective.AllowedEnvKeys, allowEnvKeys),
            ExposeTools = MergeLists(effective.ExposeTools, exposeTools),
            RequireE2ee = requireE2ee ?? effective.RequireE2ee,
            AllowFileUpload = effective.AllowFileUpload,
            AllowFileDownload = effective.AllowFileDownload,
            AllowedTransferRoots = effective.AllowedTransferRoots,
            MaxFileSizeBytes = effective.MaxFileSizeBytes,
            DevicePolicies = effective.DevicePolicies,
        };
    }

    private static IReadOnlyList<string>? MergeLists(IReadOnlyList<string>? first, IReadOnlyList<string>? second)
    {
        var hasFirst = first is { Count: > 0 };
        var hasSecond = second is { Count: > 0 };
        if (!hasFirst && !hasSecond)
        {
            return null;
        }

        var merged = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        if (hasFirst)
        {
            foreach (var item in first!)
            {
                if (!string.IsNullOrWhiteSpace(item))
                {
                    var trimmed = item.Trim();
                    if (seen.Add(trimmed))
                    {
                        merged.Add(trimmed);
                    }
                }
            }
        }

        if (hasSecond)
        {
            foreach (var item in second!)
            {
                if (!string.IsNullOrWhiteSpace(item))
                {
                    var trimmed = item.Trim();
                    if (seen.Add(trimmed))
                    {
                        merged.Add(trimmed);
                    }
                }
            }
        }

        return merged.Count == 0 ? null : merged;
    }
}
