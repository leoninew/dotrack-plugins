using DotRack.Plugin.Mirror.Protocol;
using Microsoft.Extensions.Configuration;

namespace DotRack.Plugin.Mirror.Configuration;

/// <summary>
/// Resolved non-secret configuration settings for <c>DotRack.Plugin.Mirror</c>.
/// </summary>
public sealed record MirrorSettings
{
    /// <summary>Configured relay base URL, if set.</summary>
    public string? RelayUrl { get; init; }

    /// <summary>Configured default target <c>agentId</c>, if set.</summary>
    public string? DefaultTarget { get; init; }

    /// <summary>Configured GitHub repository for <c>mirror-relay</c> releases.</summary>
    public string RelayRepo { get; init; } = MirrorProtocolConstants.DefaultRelayRepo;

    /// <summary>Configured custom download base URL override, if set.</summary>
    public string? RelayBaseUrl { get; init; }

    /// <summary>Configured <c>mirror-relay</c> binary version.</summary>
    public string RelayVersion { get; init; } = MirrorProtocolConstants.DefaultRelayVersion;

    /// <summary>Whether cleartext <c>0600</c> fallback is permitted on headless Unix without a keyring.</summary>
    public bool AllowCleartextSecretFallback { get; init; }

    /// <summary>
    /// Reads and normalizes <see cref="MirrorSettings"/> from the active DotRack <see cref="IConfiguration"/>.
    /// </summary>
    public static MirrorSettings FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var relayUrl = NormalizeOptional(configuration[MirrorConfigurationKeys.RelayUrl]);
        var defaultTarget = NormalizeOptional(configuration[MirrorConfigurationKeys.DefaultTarget]);
        var relayRepo = NormalizeOptional(configuration[MirrorConfigurationKeys.RelayRepo])
            ?? MirrorProtocolConstants.DefaultRelayRepo;
        var relayBaseUrl = NormalizeOptional(configuration[MirrorConfigurationKeys.RelayBaseUrl]);
        var relayVersion = NormalizeOptional(configuration[MirrorConfigurationKeys.RelayVersion])
            ?? MirrorProtocolConstants.DefaultRelayVersion;

        var allowCleartextRaw = configuration[MirrorConfigurationKeys.AllowCleartextSecretFallback];
        var allowCleartext = bool.TryParse(allowCleartextRaw, out var parsed) && parsed;

        return new MirrorSettings
        {
            RelayUrl = relayUrl,
            DefaultTarget = defaultTarget,
            RelayRepo = relayRepo,
            RelayBaseUrl = relayBaseUrl,
            RelayVersion = relayVersion,
            AllowCleartextSecretFallback = allowCleartext,
        };
    }

    private static string? NormalizeOptional(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
