using Dotrack.Abstractions.Commands;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Security;
using Microsoft.Extensions.Configuration;

namespace Dotrack.Plugin.Mirror.Configuration;

/// <summary>
/// Resolved non-secret configuration settings for <c>Dotrack.Plugin.Mirror</c>.
/// Precedence: explicit CLI flags (resolved by commands) &gt; explicit environment variables
/// (<c>DOTRACK_MIRROR__*</c>) &gt; target host record (resolved by <see cref="MirrorTargetResolver"/>)
/// &gt; plugin profile (<see cref="MirrorProfileSettingsStore"/>) &gt; Host <see cref="IConfiguration"/>
/// (<c>BundledDefault</c> / legacy <c>config.json</c>) &gt; built-in defaults.
/// </summary>
public sealed record MirrorSettings
{
    private static readonly MirrorProfileSettingsStore SharedProfileStore = new();
    private static readonly IEnvironmentVariableProvider DefaultEnvironmentProvider = new SystemEnvironmentVariableProvider();

    /// <summary>Configured relay base URL, if set.</summary>
    public string? RelayUrl { get; init; }

    /// <summary>Configured default target <c>agentId</c>, if set.</summary>
    public string? DefaultTarget { get; init; }

    /// <summary>Configured local <c>agentId</c> for <c>mirror agent</c>, if set.</summary>
    public string? AgentId { get; init; }

    /// <summary>Configured default working directory for <c>mirror agent</c>, if set.</summary>
    public string? WorkDir { get; init; }

    /// <summary>Whether <c>mirror agent</c> restricts allowed working directories and file transfers to its workspace directory.</summary>
    public bool RestrictToWorkspace { get; init; }

    /// <summary>Configured default capability/routing tags for <c>mirror agent</c>.</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>Configured explicit tool names to probe and expose on <c>mirror agent</c>.</summary>
    public IReadOnlyList<string> ExposeTools { get; init; } = [];

    /// <summary>Whether <c>mirror agent</c> requires Stage 3 E2EE by default.</summary>
    public bool RequireE2ee { get; init; }

    /// <summary>Whether <c>mirror exec</c> and transfer commands enable Stage 3 E2EE by default.</summary>
    public bool DefaultE2ee { get; init; }

    /// <summary>Configured GitHub repository for <c>mirror-relay</c> releases.</summary>
    public string RelayRepo { get; init; } = MirrorProtocolConstants.DefaultRelayRepo;

    /// <summary>Configured custom download base URL override, if set.</summary>
    public string? RelayBaseUrl { get; init; }

    /// <summary>Configured <c>mirror-relay</c> binary version.</summary>
    public string RelayVersion { get; init; } = MirrorProtocolConstants.DefaultRelayVersion;

    /// <summary>Whether cleartext <c>0600</c> fallback is permitted on headless Unix without a keyring.</summary>
    public bool AllowCleartextSecretFallback { get; init; }

    /// <summary>Optional custom base URL overriding GitHub Releases for <c>dotrack mirror update</c>.</summary>
    public string? UpdateBaseUrl { get; init; }

    /// <summary>
    /// Returns the canonical <c>DOTRACK_*</c> environment variable name for a Dotrack configuration key
    /// (for example, <c>mirror:relayUrl</c> -&gt; <c>DOTRACK_MIRROR__RELAYURL</c>).
    /// </summary>
    public static string GetEnvironmentVariableName(string configKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(configKey);
        return "DOTRACK_" + configKey.Replace(":", "__", StringComparison.Ordinal).ToUpperInvariant();
    }

    /// <summary>
    /// Returns the explicit environment variable override for <paramref name="configKey"/> if set,
    /// checking both canonical uppercase (<c>DOTRACK_MIRROR__RELAYURL</c>) and exact-cased variants.
    /// </summary>
    public static string? TryGetEnvironmentOverride(
        ICommandContext context,
        string configKey,
        IEnvironmentVariableProvider? envProvider = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        var effectiveEnv = ResolveEnvironmentProvider(context, envProvider);
        return TryGetEnvironmentOverride(effectiveEnv, configKey);
    }

    /// <summary>
    /// Returns the explicit environment variable override for <paramref name="configKey"/> from <paramref name="envProvider"/>.
    /// </summary>
    public static string? TryGetEnvironmentOverride(
        IEnvironmentVariableProvider? envProvider,
        string configKey)
    {
        if (envProvider is null || string.IsNullOrWhiteSpace(configKey))
        {
            return null;
        }

        var canonical = GetEnvironmentVariableName(configKey);
        var value = NormalizeOptional(envProvider.GetEnvironmentVariable(canonical));
        if (value is not null)
        {
            return value;
        }

        var exactCased = "DOTRACK_" + configKey.Replace(":", "__", StringComparison.Ordinal);
        if (!string.Equals(exactCased, canonical, StringComparison.Ordinal))
        {
            return NormalizeOptional(envProvider.GetEnvironmentVariable(exactCased));
        }

        return null;
    }

    /// <summary>
    /// Reads and merges <see cref="MirrorSettings"/> using the authoritative precedence:
    /// explicit environment variables (<c>DOTRACK_MIRROR__*</c>) &gt; persisted profile defaults
    /// (<see cref="MirrorProfileSettingsStore"/>) &gt; Host <see cref="IConfiguration"/>
    /// (<c>BundledDefault</c> / legacy <c>config.json</c>) &gt; built-in defaults.
    /// </summary>
    public static MirrorSettings FromContext(
        ICommandContext context,
        MirrorProfileSettingsStore? profileStore = null,
        IEnvironmentVariableProvider? envProvider = null)
    {
        ArgumentNullException.ThrowIfNull(context);

        var store = profileStore ?? SharedProfileStore;
        var profileSettings = !string.IsNullOrWhiteSpace(context.Paths?.DataDirectory)
            ? store.Load(context.Paths.DataDirectory, context.ActiveProfile)
            : null;
        var effectiveEnv = ResolveEnvironmentProvider(context, envProvider);

        return FromConfiguration(context.Configuration, profileSettings, effectiveEnv);
    }

    /// <summary>
    /// Merges optional explicit environment variables over <paramref name="profileSettings"/> over
    /// Host <paramref name="configuration"/> and built-in defaults.
    /// </summary>
    public static MirrorSettings FromConfiguration(
        IConfiguration configuration,
        MirrorProfileSettings? profileSettings,
        IEnvironmentVariableProvider? envProvider = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var relayUrl = TryGetEnvironmentOverride(envProvider, MirrorConfigurationKeys.RelayUrl)
            ?? NormalizeOptional(profileSettings?.RelayUrl)
            ?? NormalizeOptional(configuration[MirrorConfigurationKeys.RelayUrl]);
        var defaultTarget = TryGetEnvironmentOverride(envProvider, MirrorConfigurationKeys.DefaultTarget)
            ?? NormalizeOptional(profileSettings?.DefaultTarget)
            ?? NormalizeOptional(configuration[MirrorConfigurationKeys.DefaultTarget]);
        var agentId = TryGetEnvironmentOverride(envProvider, MirrorConfigurationKeys.AgentId)
            ?? NormalizeOptional(profileSettings?.AgentId)
            ?? NormalizeOptional(configuration[MirrorConfigurationKeys.AgentId]);
        var workDir = TryGetEnvironmentOverride(envProvider, MirrorConfigurationKeys.WorkDir)
            ?? NormalizeOptional(profileSettings?.WorkDir)
            ?? NormalizeOptional(configuration[MirrorConfigurationKeys.WorkDir]);
        var relayRepo = TryGetEnvironmentOverride(envProvider, MirrorConfigurationKeys.RelayRepo)
            ?? NormalizeOptional(profileSettings?.RelayRepo)
            ?? NormalizeOptional(configuration[MirrorConfigurationKeys.RelayRepo])
            ?? MirrorProtocolConstants.DefaultRelayRepo;
        var relayBaseUrl = TryGetEnvironmentOverride(envProvider, MirrorConfigurationKeys.RelayBaseUrl)
            ?? NormalizeOptional(profileSettings?.RelayBaseUrl)
            ?? NormalizeOptional(configuration[MirrorConfigurationKeys.RelayBaseUrl]);
        var relayVersion = TryGetEnvironmentOverride(envProvider, MirrorConfigurationKeys.RelayVersion)
            ?? NormalizeOptional(profileSettings?.RelayVersion)
            ?? NormalizeOptional(configuration[MirrorConfigurationKeys.RelayVersion])
            ?? MirrorProtocolConstants.DefaultRelayVersion;
        var updateBaseUrl = TryGetEnvironmentOverride(envProvider, MirrorConfigurationKeys.UpdateBaseUrl)
            ?? NormalizeOptional(profileSettings?.UpdateBaseUrl)
            ?? NormalizeOptional(configuration[MirrorConfigurationKeys.UpdateBaseUrl]);

        var allowCleartext = ResolveBool(
            TryGetEnvironmentOverride(envProvider, MirrorConfigurationKeys.AllowCleartextSecretFallback),
            profileSettings?.AllowCleartextSecretFallback,
            configuration[MirrorConfigurationKeys.AllowCleartextSecretFallback]);
        var requireE2ee = ResolveBool(
            TryGetEnvironmentOverride(envProvider, MirrorConfigurationKeys.RequireE2ee),
            profileSettings?.RequireE2ee,
            configuration[MirrorConfigurationKeys.RequireE2ee]);
        var defaultE2ee = ResolveBool(
            TryGetEnvironmentOverride(envProvider, MirrorConfigurationKeys.DefaultE2ee),
            profileSettings?.DefaultE2ee,
            configuration[MirrorConfigurationKeys.DefaultE2ee]);
        var restrictToWorkspace = ResolveBool(
            TryGetEnvironmentOverride(envProvider, MirrorConfigurationKeys.RestrictToWorkspace),
            profileSettings?.RestrictToWorkspace,
            configuration[MirrorConfigurationKeys.RestrictToWorkspace]);

        var tags = ResolveList(envProvider, profileSettings?.Tags, configuration, MirrorConfigurationKeys.Tags);
        var exposeTools = ResolveList(envProvider, profileSettings?.ExposeTools, configuration, MirrorConfigurationKeys.ExposeTools);

        return new MirrorSettings
        {
            RelayUrl = relayUrl,
            DefaultTarget = defaultTarget,
            AgentId = agentId,
            WorkDir = workDir,
            RestrictToWorkspace = restrictToWorkspace,
            Tags = tags,
            ExposeTools = exposeTools,
            RequireE2ee = requireE2ee,
            DefaultE2ee = defaultE2ee,
            RelayRepo = relayRepo,
            RelayBaseUrl = relayBaseUrl,
            RelayVersion = relayVersion,
            AllowCleartextSecretFallback = allowCleartext,
            UpdateBaseUrl = updateBaseUrl,
        };
    }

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

    private static bool ResolveBool(string? envValue, bool? profileValue, string? configValue)
    {
        if (bool.TryParse(envValue, out var parsedEnv))
        {
            return parsedEnv;
        }

        if (profileValue.HasValue)
        {
            return profileValue.Value;
        }

        if (bool.TryParse(configValue, out var parsedConfig))
        {
            return parsedConfig;
        }

        return false;
    }

    private static IReadOnlyList<string> ResolveList(
        IEnvironmentVariableProvider? envProvider,
        IReadOnlyList<string>? profileValues,
        IConfiguration configuration,
        string key)
    {
        var envRaw = TryGetEnvironmentOverride(envProvider, key);
        if (!string.IsNullOrWhiteSpace(envRaw))
        {
            return NormalizeList([envRaw]);
        }

        if (profileValues is { Count: > 0 })
        {
            return NormalizeList(profileValues);
        }

        var raw = configuration[key];
        if (!string.IsNullOrWhiteSpace(raw))
        {
            return NormalizeList([raw]);
        }

        var sectionItems = new List<string>();
        try
        {
            foreach (var child in configuration.GetSection(key).GetChildren())
            {
                if (!string.IsNullOrWhiteSpace(child.Value))
                {
                    sectionItems.Add(child.Value);
                }
            }
        }
        catch (NotSupportedException)
        {
            for (var index = 0; index < 128; index++)
            {
                var indexed = configuration[$"{key}:{index}"];
                if (indexed is null)
                {
                    break;
                }

                if (!string.IsNullOrWhiteSpace(indexed))
                {
                    sectionItems.Add(indexed);
                }
            }
        }

        return sectionItems.Count > 0 ? NormalizeList(sectionItems) : [];
    }

    internal static IReadOnlyList<string> NormalizeList(IEnumerable<string> values)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in values)
        {
            if (string.IsNullOrWhiteSpace(entry))
            {
                continue;
            }

            foreach (var part in entry.Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                var trimmed = part.Trim();
                if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
                {
                    result.Add(trimmed);
                }
            }
        }

        return result;
    }

    private static string? NormalizeOptional(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
