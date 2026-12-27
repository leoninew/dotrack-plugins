namespace Dotrack.Plugin.Mirror.Configuration;

/// <summary>
/// Configuration key paths read from <c>IConfiguration</c> (layered Dotrack config/profile/env).
/// Secrets are never stored under these keys.
/// </summary>
public static class MirrorConfigurationKeys
{
    /// <summary>Base URL of the <c>mirror-relay</c> server (for example, <c>https://relay.example.com</c>).</summary>
    public const string RelayUrl = "mirror:relayUrl";

    /// <summary>Default target <c>agentId</c> used by <c>mirror exec</c> and <c>mirror ping</c>.</summary>
    public const string DefaultTarget = "mirror:defaultTarget";

    /// <summary>Default local <c>agentId</c> advertised by <c>mirror agent</c>.</summary>
    public const string AgentId = "mirror:agentId";

    /// <summary>Default working directory used by <c>mirror agent</c>.</summary>
    public const string WorkDir = "mirror:workDir";

    /// <summary>Whether <c>mirror agent</c> restricts allowed working directories and file transfers to its workspace directory.</summary>
    public const string RestrictToWorkspace = "mirror:restrictToWorkspace";

    /// <summary>Default capability/routing tags advertised by <c>mirror agent</c>.</summary>
    public const string Tags = "mirror:tags";

    /// <summary>Default exposed tool names probed by <c>mirror agent</c>.</summary>
    public const string ExposeTools = "mirror:exposeTools";

    /// <summary>Whether <c>mirror agent</c> requires Stage 3 end-to-end encryption by default.</summary>
    public const string RequireE2ee = "mirror:requireE2ee";

    /// <summary>Whether <c>mirror exec</c> enables Stage 3 end-to-end encryption by default.</summary>
    public const string DefaultE2ee = "mirror:defaultE2ee";

    /// <summary>GitHub repository (<c>owner/repo</c>) hosting <c>mirror-relay</c> release binaries.</summary>
    public const string RelayRepo = "mirror:relayRepo";

    /// <summary>Optional custom base URL overriding GitHub Releases when downloading <c>mirror-relay</c>.</summary>
    public const string RelayBaseUrl = "mirror:relayBaseUrl";

    /// <summary>Default <c>mirror-relay</c> release version.</summary>
    public const string RelayVersion = "mirror:relayVersion";

    /// <summary>Whether headless Unix systems without a keyring may fall back to <c>0600</c> secret files.</summary>
    public const string AllowCleartextSecretFallback = "mirror:allowCleartextSecretFallback";

    /// <summary>Optional custom base URL overriding GitHub Releases when checking or downloading mirror self-updates.</summary>
    public const string UpdateBaseUrl = "mirror:updateBaseUrl";
}
