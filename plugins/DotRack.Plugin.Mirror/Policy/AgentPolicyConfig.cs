namespace DotRack.Plugin.Mirror.Policy;

/// <summary>
/// Per-device policy override keyed by <c>clientDeviceId</c> inside <see cref="AgentPolicyConfig.DevicePolicies"/>.
/// Any non-null property replaces the base agent policy for that authenticated device.
/// </summary>
public sealed record DevicePolicyOverride
{
    /// <summary>Optional override for shell execution permission.</summary>
    public bool? AllowShell { get; init; }

    /// <summary>Optional override for allowed command names.</summary>
    public IReadOnlyList<string>? AllowedCommands { get; init; }

    /// <summary>Optional override for denied command names.</summary>
    public IReadOnlyList<string>? DeniedCommands { get; init; }

    /// <summary>Optional override for permitted working directory roots.</summary>
    public IReadOnlyList<string>? AllowedCwds { get; init; }

    /// <summary>Optional override for permitted caller-supplied environment variable keys.</summary>
    public IReadOnlyList<string>? AllowedEnvKeys { get; init; }

    /// <summary>Optional override requiring E2EE for this device.</summary>
    public bool? RequireE2ee { get; init; }

    /// <summary>Optional override permitting or denying file uploads (<c>mirror push</c>).</summary>
    public bool? AllowFileUpload { get; init; }

    /// <summary>Optional override permitting or denying file downloads (<c>mirror pull</c>).</summary>
    public bool? AllowFileDownload { get; init; }

    /// <summary>Optional override restricting permitted file transfer root directories.</summary>
    public IReadOnlyList<string>? AllowedTransferRoots { get; init; }

    /// <summary>Optional override restricting maximum transferable file size in bytes.</summary>
    public long? MaxFileSizeBytes { get; init; }
}

/// <summary>
/// Agent-side execution policy configuration controlling command allow/deny lists, working directory boundaries,
/// shell execution, environment variable filtering, E2EE enforcement, and per-device overrides.
/// </summary>
public sealed record AgentPolicyConfig
{
    /// <summary>
    /// Optional explicit shell permission. When <see langword="null"/>, defaults to <see langword="true"/>
    /// in <c>unrestricted</c> mode and <see langword="false"/> in <c>allowlist</c> mode.
    /// </summary>
    public bool? AllowShell { get; init; }

    /// <summary>Non-empty list activates strict <c>allowlist</c> mode permitting only these executables.</summary>
    public IReadOnlyList<string>? AllowedCommands { get; init; }

    /// <summary>Executables always rejected (takes precedence over <see cref="AllowedCommands"/>).</summary>
    public IReadOnlyList<string>? DeniedCommands { get; init; }

    /// <summary>Optional directory roots constraining permitted remote <c>cwd</c> values.</summary>
    public IReadOnlyList<string>? AllowedCwds { get; init; }

    /// <summary>Optional explicit allowlist of caller-supplied environment variable keys.</summary>
    public IReadOnlyList<string>? AllowedEnvKeys { get; init; }

    /// <summary>Optional explicit list of tool names to probe and advertise in <c>AUTH_HELLO.capabilities</c>.</summary>
    public IReadOnlyList<string>? ExposeTools { get; init; }

    /// <summary>When <see langword="true"/>, rejects any <c>EXEC_OPEN</c> or <c>FILE_OPEN</c> without a valid Stage 3/4 E2EE handshake.</summary>
    public bool RequireE2ee { get; init; }

    /// <summary>Optional file upload (<c>push</c>) permission; defaults to <see langword="true"/> when omitted.</summary>
    public bool? AllowFileUpload { get; init; }

    /// <summary>Optional file download (<c>pull</c>) permission; defaults to <see langword="true"/> when omitted.</summary>
    public bool? AllowFileDownload { get; init; }

    /// <summary>Optional directory roots constraining file transfer paths (falls back to <see cref="AllowedCwds"/> when omitted).</summary>
    public IReadOnlyList<string>? AllowedTransferRoots { get; init; }

    /// <summary>Optional maximum single-file transfer size in bytes (<c>&gt; 0</c> enforces <c>file_too_large</c>).</summary>
    public long? MaxFileSizeBytes { get; init; }

    /// <summary>Optional per-<c>clientDeviceId</c> policy overrides.</summary>
    public IReadOnlyDictionary<string, DevicePolicyOverride>? DevicePolicies { get; init; }

    /// <summary>Default unrestricted policy preserving Stage 1/2 backward compatibility.</summary>
    public static AgentPolicyConfig Unrestricted { get; } = new();

    /// <summary>Gets a value indicating whether strict <c>allowlist</c> mode is active.</summary>
    public bool IsAllowlistMode => AllowedCommands is { Count: > 0 };

    /// <summary>Gets the canonical advertised policy mode string (<c>allowlist</c> or <c>unrestricted</c>).</summary>
    public string EffectivePolicyMode => IsAllowlistMode ? "allowlist" : "unrestricted";

    /// <summary>Gets the effective shell execution permission.</summary>
    public bool EffectiveAllowShell => AllowShell ?? !IsAllowlistMode;

    /// <summary>Gets the effective file upload (<c>push</c>) permission (defaults to <see langword="true"/>).</summary>
    public bool EffectiveAllowFileUpload => AllowFileUpload ?? true;

    /// <summary>Gets the effective file download (<c>pull</c>) permission (defaults to <see langword="true"/>).</summary>
    public bool EffectiveAllowFileDownload => AllowFileDownload ?? true;

    /// <summary>
    /// Gets the effective allowed root directories for file transfers
    /// (<see cref="AllowedTransferRoots"/> when configured, otherwise falling back to <see cref="AllowedCwds"/>).
    /// </summary>
    public IReadOnlyList<string>? EffectiveAllowedTransferRoots =>
        AllowedTransferRoots is { Count: > 0 } ? AllowedTransferRoots : AllowedCwds;

    /// <summary>
    /// Resolves the effective policy for <paramref name="clientDeviceId"/> by applying any matching
    /// entry in <see cref="DevicePolicies"/> on top of this base policy.
    /// </summary>
    public AgentPolicyConfig ResolveForDevice(string? clientDeviceId)
    {
        if (string.IsNullOrWhiteSpace(clientDeviceId) ||
            DevicePolicies is null ||
            !DevicePolicies.TryGetValue(clientDeviceId.Trim(), out var deviceOverride))
        {
            return this;
        }

        return new AgentPolicyConfig
        {
            AllowShell = deviceOverride.AllowShell ?? AllowShell,
            AllowedCommands = deviceOverride.AllowedCommands ?? AllowedCommands,
            DeniedCommands = deviceOverride.DeniedCommands ?? DeniedCommands,
            AllowedCwds = deviceOverride.AllowedCwds ?? AllowedCwds,
            AllowedEnvKeys = deviceOverride.AllowedEnvKeys ?? AllowedEnvKeys,
            ExposeTools = ExposeTools,
            RequireE2ee = deviceOverride.RequireE2ee ?? RequireE2ee,
            AllowFileUpload = deviceOverride.AllowFileUpload ?? AllowFileUpload,
            AllowFileDownload = deviceOverride.AllowFileDownload ?? AllowFileDownload,
            AllowedTransferRoots = deviceOverride.AllowedTransferRoots ?? AllowedTransferRoots,
            MaxFileSizeBytes = deviceOverride.MaxFileSizeBytes ?? MaxFileSizeBytes,
            DevicePolicies = null,
        };
    }
}
