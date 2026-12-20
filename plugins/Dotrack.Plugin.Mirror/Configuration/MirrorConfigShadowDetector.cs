using Dotrack.Abstractions.Commands;

namespace Dotrack.Plugin.Mirror.Configuration;

/// <summary>
/// Detects explicit <c>DOTRACK_MIRROR__*</c> environment variables that shadow persisted profile defaults
/// and returns actionable diagnostic warnings.
/// </summary>
internal static class MirrorConfigShadowDetector
{
    public static IReadOnlyList<string> DetectOverrides(
        ICommandContext context,
        string profileName,
        string? savedRelayUrl,
        string? savedDefaultTarget,
        string? savedAgentId)
    {
        ArgumentNullException.ThrowIfNull(context);
        var warnings = new List<string>();

        CheckEnvironmentOverride(
            context,
            MirrorConfigurationKeys.RelayUrl,
            savedRelayUrl,
            profileName,
            normalizeUrl: true,
            warnings);
        CheckEnvironmentOverride(
            context,
            MirrorConfigurationKeys.DefaultTarget,
            savedDefaultTarget,
            profileName,
            normalizeUrl: false,
            warnings);
        CheckEnvironmentOverride(
            context,
            MirrorConfigurationKeys.AgentId,
            savedAgentId,
            profileName,
            normalizeUrl: false,
            warnings);

        return warnings;
    }

    private static void CheckEnvironmentOverride(
        ICommandContext context,
        string key,
        string? savedValue,
        string profileName,
        bool normalizeUrl,
        List<string> warnings)
    {
        if (string.IsNullOrWhiteSpace(savedValue))
        {
            return;
        }

        var envRaw = MirrorSettings.TryGetEnvironmentOverride(context, key);
        if (string.IsNullOrWhiteSpace(envRaw))
        {
            return;
        }

        var envTrimmed = normalizeUrl ? envRaw.Trim().TrimEnd('/') : envRaw.Trim();
        var savedTrimmed = normalizeUrl ? savedValue.Trim().TrimEnd('/') : savedValue.Trim();
        var comparison = normalizeUrl ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        if (!string.Equals(envTrimmed, savedTrimmed, comparison))
        {
            var envName = MirrorSettings.GetEnvironmentVariableName(key);
            warnings.Add(
                $"Environment variable '{envName}' ('{envTrimmed}') overrides profile '{profileName}' value ('{savedTrimmed}'). Unset '{envName}' so zero-argument commands use '{savedTrimmed}'.");
        }
    }
}
