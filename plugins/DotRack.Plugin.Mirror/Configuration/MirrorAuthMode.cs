using DotRack.Abstractions.Commands;

namespace DotRack.Plugin.Mirror.Configuration;

/// <summary>
/// Authentication mode controlling how <c>mirror agent</c> and <c>mirror exec</c>
/// select between Stage 2 zero-trust Ed25519 device auth and Stage 1 shared caller tokens.
/// </summary>
public enum MirrorAuthMode
{
    /// <summary>
    /// Automatically uses Ed25519 device authentication when paired/configured, while remaining compatible
    /// with Stage 1 caller tokens when configured.
    /// </summary>
    Auto,

    /// <summary>
    /// Strictly requires Stage 2 Ed25519 device authentication and disables Stage 1 caller tokens.
    /// </summary>
    Device,

    /// <summary>
    /// Uses Stage 1 shared caller token authentication only.
    /// </summary>
    Token,
}

/// <summary>
/// Parses and validates <see cref="MirrorAuthMode"/> CLI option values.
/// </summary>
public static class MirrorAuthModeParser
{
    /// <summary>
    /// Parses <paramref name="rawMode"/> (<c>auto</c>, <c>device</c>, or <c>token</c>), defaulting to <see cref="MirrorAuthMode.Auto"/>.
    /// </summary>
    public static MirrorAuthMode Parse(string? rawMode, string? commandName = null)
    {
        if (string.IsNullOrWhiteSpace(rawMode))
        {
            return MirrorAuthMode.Auto;
        }

        return rawMode.Trim().ToLowerInvariant() switch
        {
            "auto" => MirrorAuthMode.Auto,
            "device" => MirrorAuthMode.Device,
            "token" => MirrorAuthMode.Token,
            _ => throw new CommandUsageException(
                $"Invalid --auth-mode '{rawMode}'. Expected one of: auto, device, token.",
                commandName,
                "--auth-mode"),
        };
    }
}
