using Dotrack.Abstractions.Commands;
using Dotrack.Plugin.Mirror.Protocol;
using Microsoft.Extensions.Configuration;

namespace Dotrack.Plugin.Mirror.Configuration;

/// <summary>
/// Resolved non-secret configuration settings for <c>Dotrack.Plugin.Mirror</c>.
/// Precedence: explicit CLI flags (resolved by commands) &gt; Host <see cref="IConfiguration"/>
/// (<c>dotrack config set</c> / environment variables) &gt; <see cref="MirrorProfileSettingsStore"/> &gt; built-in defaults.
/// </summary>
public sealed record MirrorSettings
{
    private static readonly MirrorProfileSettingsStore SharedProfileStore = new();

    /// <summary>Configured relay base URL, if set.</summary>
    public string? RelayUrl { get; init; }

    /// <summary>Configured default target <c>agentId</c>, if set.</summary>
    public string? DefaultTarget { get; init; }

    /// <summary>Configured local <c>agentId</c> for <c>mirror agent</c>, if set.</summary>
    public string? AgentId { get; init; }

    /// <summary>Configured default working directory for <c>mirror agent</c>, if set.</summary>
    public string? WorkDir { get; init; }

    /// <summary>Configured default capability/routing tags for <c>mirror agent</c>.</summary>
    public IReadOnlyList<string> Tags { get; init; } = [];

    /// <summary>Configured explicit tool names to probe and expose on <c>mirror agent</c>.</summary>
    public IReadOnlyList<string> ExposeTools { get; init; } = [];

    /// <summary>Whether <c>mirror agent</c> requires Stage 3 E2EE by default.</summary>
    public bool RequireE2ee { get; init; }

    /// <summary>Whether <c>mirror exec</c> enables Stage 3 E2EE by default.</summary>
    public bool DefaultE2ee { get; init; }

    /// <summary>Configured default caller authorization mode (<c>auto</c>, <c>device</c>, or <c>token</c>), if set.</summary>
    public string? AuthMode { get; init; }

    /// <summary>Configured GitHub repository for <c>mirror-relay</c> releases.</summary>
    public string RelayRepo { get; init; } = MirrorProtocolConstants.DefaultRelayRepo;

    /// <summary>Configured custom download base URL override, if set.</summary>
    public string? RelayBaseUrl { get; init; }

    /// <summary>Configured <c>mirror-relay</c> binary version.</summary>
    public string RelayVersion { get; init; } = MirrorProtocolConstants.DefaultRelayVersion;

    /// <summary>Whether cleartext <c>0600</c> fallback is permitted on headless Unix without a keyring.</summary>
    public bool AllowCleartextSecretFallback { get; init; }

    /// <summary>
    /// Reads and merges <see cref="MirrorSettings"/> from <see cref="ICommandContext.Configuration"/>
    /// (highest priority) over persisted profile defaults in <see cref="MirrorProfileSettingsStore"/>
    /// for <see cref="ICommandContext.ActiveProfile"/>.
    /// </summary>
    public static MirrorSettings FromContext(ICommandContext context, MirrorProfileSettingsStore? profileStore = null)
    {
        ArgumentNullException.ThrowIfNull(context);

        var store = profileStore ?? SharedProfileStore;
        var profileSettings = !string.IsNullOrWhiteSpace(context.Paths?.DataDirectory)
            ? store.Load(context.Paths.DataDirectory, context.ActiveProfile)
            : null;

        return FromConfiguration(context.Configuration, profileSettings);
    }

    /// <summary>
    /// Reads and normalizes <see cref="MirrorSettings"/> from the active Dotrack <see cref="IConfiguration"/>.
    /// </summary>
    public static MirrorSettings FromConfiguration(IConfiguration configuration)
    {
        return FromConfiguration(configuration, profileSettings: null);
    }

    /// <summary>
    /// Merges <paramref name="configuration"/> over optional <paramref name="profileSettings"/> and built-in defaults.
    /// </summary>
    public static MirrorSettings FromConfiguration(
        IConfiguration configuration,
        MirrorProfileSettings? profileSettings)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var relayUrl = NormalizeOptional(configuration[MirrorConfigurationKeys.RelayUrl])
            ?? NormalizeOptional(profileSettings?.RelayUrl);
        var defaultTarget = NormalizeOptional(configuration[MirrorConfigurationKeys.DefaultTarget])
            ?? NormalizeOptional(profileSettings?.DefaultTarget);
        var agentId = NormalizeOptional(configuration[MirrorConfigurationKeys.AgentId])
            ?? NormalizeOptional(profileSettings?.AgentId);
        var workDir = NormalizeOptional(configuration[MirrorConfigurationKeys.WorkDir])
            ?? NormalizeOptional(profileSettings?.WorkDir);
        var authMode = NormalizeOptional(configuration[MirrorConfigurationKeys.AuthMode])
            ?? NormalizeOptional(profileSettings?.AuthMode);
        var relayRepo = NormalizeOptional(configuration[MirrorConfigurationKeys.RelayRepo])
            ?? NormalizeOptional(profileSettings?.RelayRepo)
            ?? MirrorProtocolConstants.DefaultRelayRepo;
        var relayBaseUrl = NormalizeOptional(configuration[MirrorConfigurationKeys.RelayBaseUrl])
            ?? NormalizeOptional(profileSettings?.RelayBaseUrl);
        var relayVersion = NormalizeOptional(configuration[MirrorConfigurationKeys.RelayVersion])
            ?? NormalizeOptional(profileSettings?.RelayVersion)
            ?? MirrorProtocolConstants.DefaultRelayVersion;

        var allowCleartext = ResolveBool(
            configuration[MirrorConfigurationKeys.AllowCleartextSecretFallback],
            profileSettings?.AllowCleartextSecretFallback);
        var requireE2ee = ResolveBool(
            configuration[MirrorConfigurationKeys.RequireE2ee],
            profileSettings?.RequireE2ee);
        var defaultE2ee = ResolveBool(
            configuration[MirrorConfigurationKeys.DefaultE2ee],
            profileSettings?.DefaultE2ee);

        var tags = ResolveList(configuration, MirrorConfigurationKeys.Tags, profileSettings?.Tags);
        var exposeTools = ResolveList(configuration, MirrorConfigurationKeys.ExposeTools, profileSettings?.ExposeTools);

        return new MirrorSettings
        {
            RelayUrl = relayUrl,
            DefaultTarget = defaultTarget,
            AgentId = agentId,
            WorkDir = workDir,
            Tags = tags,
            ExposeTools = exposeTools,
            RequireE2ee = requireE2ee,
            DefaultE2ee = defaultE2ee,
            AuthMode = authMode,
            RelayRepo = relayRepo,
            RelayBaseUrl = relayBaseUrl,
            RelayVersion = relayVersion,
            AllowCleartextSecretFallback = allowCleartext,
        };
    }

    private static bool ResolveBool(string? configValue, bool? profileValue)
    {
        if (bool.TryParse(configValue, out var parsed))
        {
            return parsed;
        }

        return profileValue ?? false;
    }

    private static IReadOnlyList<string> ResolveList(
        IConfiguration configuration,
        string key,
        IReadOnlyList<string>? profileValues)
    {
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
            // Minimal IConfiguration implementations may not support GetSection; fall back to indexed lookup.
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

        if (sectionItems.Count > 0)
        {
            return NormalizeList(sectionItems);
        }

        return profileValues is { Count: > 0 } ? NormalizeList(profileValues) : [];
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
