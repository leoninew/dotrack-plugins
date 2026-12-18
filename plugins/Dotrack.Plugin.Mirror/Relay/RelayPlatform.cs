using System.Runtime.InteropServices;
using Dotrack.Abstractions.Commands;

namespace Dotrack.Plugin.Mirror.Relay;

/// <summary>
/// Resolves supported <c>mirror-relay</c> target platforms and release artifact names per <c>SPEC.md</c> Section 7.
/// </summary>
public static class RelayPlatform
{
    private static readonly HashSet<(string Os, string Arch)> SupportedTargets =
    [
        ("linux", "amd64"),
        ("linux", "arm64"),
        ("windows", "amd64"),
        ("darwin", "arm64"),
        ("darwin", "amd64"),
    ];

    /// <summary>
    /// Resolves and validates the normalized <c>(os, arch)</c> pair using optional overrides or the current host runtime.
    /// </summary>
    public static (string Os, string Arch) Resolve(
        string? osOverride = null,
        string? archOverride = null,
        string? commandName = null)
    {
        var os = string.IsNullOrWhiteSpace(osOverride)
            ? DetectCurrentOs(commandName)
            : NormalizeOs(osOverride, commandName);

        var arch = string.IsNullOrWhiteSpace(archOverride)
            ? DetectCurrentArch(commandName)
            : NormalizeArch(archOverride, commandName);

        if (!SupportedTargets.Contains((os, arch)))
        {
            throw new CommandUsageException(
                $"Unsupported mirror-relay platform '{os}/{arch}'. Supported platforms: linux/amd64, linux/arm64, windows/amd64, darwin/arm64, darwin/amd64.",
                commandName);
        }

        return (os, arch);
    }

    /// <summary>
    /// Validates a relay version token (rejecting path traversal or directory separators) and strips an optional leading <c>v</c>.
    /// </summary>
    public static string NormalizeVersion(string? rawVersion, string? commandName = null)
    {
        if (string.IsNullOrWhiteSpace(rawVersion))
        {
            throw new CommandUsageException("Relay version cannot be empty.", commandName, "--version");
        }

        var trimmed = rawVersion.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
        {
            trimmed = trimmed[1..];
        }

        if (trimmed.Length == 0 ||
            trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.IndexOfAny(['/', '\\', ':', '*', '?', '"', '<', '>', '|']) >= 0)
        {
            throw new CommandUsageException(
                $"Invalid relay version '{rawVersion}'.",
                commandName,
                "--version");
        }

        return trimmed;
    }

    /// <summary>
    /// Builds the canonical release artifact filename (<c>dotrack-plugin-mirror-relay-&lt;version&gt;-&lt;os&gt;-&lt;arch&gt;[.exe]</c>).
    /// </summary>
    public static string GetAssetFileName(string version, string os, string arch)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ArgumentException.ThrowIfNullOrWhiteSpace(os);
        ArgumentException.ThrowIfNullOrWhiteSpace(arch);

        var extension = string.Equals(os, "windows", StringComparison.Ordinal) ? ".exe" : string.Empty;
        return $"dotrack-plugin-mirror-relay-{version}-{os}-{arch}{extension}";
    }

    private static string DetectCurrentOs(string? commandName)
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return "windows";
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            return "linux";
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            return "darwin";
        }

        throw new CommandUsageException(
            $"Unsupported current operating system '{RuntimeInformation.OSDescription}'. Specify --os explicitly.",
            commandName);
    }

    private static string DetectCurrentArch(string? commandName) => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => "amd64",
        Architecture.Arm64 => "arm64",
        var other => throw new CommandUsageException(
            $"Unsupported current CPU architecture '{other}'. Specify --arch explicitly.",
            commandName),
    };

    private static string NormalizeOs(string rawOs, string? commandName) => rawOs.Trim().ToLowerInvariant() switch
    {
        "linux" => "linux",
        "windows" or "win" or "win32" => "windows",
        "darwin" or "osx" or "macos" => "darwin",
        _ => throw new CommandUsageException(
            $"Unsupported OS '{rawOs}'. Expected linux, windows, or darwin.",
            commandName,
            "--os"),
    };

    private static string NormalizeArch(string rawArch, string? commandName) => rawArch.Trim().ToLowerInvariant() switch
    {
        "amd64" or "x64" or "x86_64" => "amd64",
        "arm64" or "aarch64" => "arm64",
        _ => throw new CommandUsageException(
            $"Unsupported architecture '{rawArch}'. Expected amd64 or arm64.",
            commandName,
            "--arch"),
    };
}
