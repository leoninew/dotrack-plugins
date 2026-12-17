namespace DotRack.Plugin.Mirror.Configuration;

/// <summary>
/// Configuration key paths read from <c>IConfiguration</c> (layered DotRack config/profile/env).
/// Secrets are never stored under these keys.
/// </summary>
public static class MirrorConfigurationKeys
{
    /// <summary>Base URL of the <c>mirror-relay</c> server (for example, <c>https://relay.example.com</c>).</summary>
    public const string RelayUrl = "mirror:relayUrl";

    /// <summary>Default target <c>agentId</c> used by <c>mirror exec</c> and <c>mirror ping</c>.</summary>
    public const string DefaultTarget = "mirror:defaultTarget";

    /// <summary>GitHub repository (<c>owner/repo</c>) hosting <c>mirror-relay</c> release binaries.</summary>
    public const string RelayRepo = "mirror:relayRepo";

    /// <summary>Optional custom base URL overriding GitHub Releases when downloading <c>mirror-relay</c>.</summary>
    public const string RelayBaseUrl = "mirror:relayBaseUrl";

    /// <summary>Default <c>mirror-relay</c> release version.</summary>
    public const string RelayVersion = "mirror:relayVersion";

    /// <summary>Whether headless Unix systems without a keyring may fall back to <c>0600</c> secret files.</summary>
    public const string AllowCleartextSecretFallback = "mirror:allowCleartextSecretFallback";
}
