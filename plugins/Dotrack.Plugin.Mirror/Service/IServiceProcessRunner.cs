using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Dotrack.Plugin.Mirror.Security;

namespace Dotrack.Plugin.Mirror.Service;

/// <summary>
/// Supported operating system families for user-level background agent service hosting.
/// </summary>
public enum ServicePlatformKind
{
    /// <summary>Windows user-level Task Scheduler (<c>schtasks /Create /XML</c> + <c>conhost.exe --headless</c>).</summary>
    Windows,

    /// <summary>Linux user-level systemd (<c>systemctl --user</c>).</summary>
    Linux,

    /// <summary>macOS user-level LaunchAgent (<c>launchctl</c> + <c>~/Library/LaunchAgents</c>).</summary>
    MacOS,
}

/// <summary>
/// Captured outcome of executing a system service management utility (<c>schtasks</c>, <c>systemctl</c>, or <c>launchctl</c>).
/// </summary>
public sealed record ServiceProcessResult(
    int ExitCode,
    string StandardOutput,
    string StandardError);

/// <summary>
/// Abstraction over external process execution for user-level background service operations,
/// enabling deterministic cross-platform unit testing without modifying host OS schedules.
/// </summary>
public interface IServiceProcessRunner
{
    /// <summary>Executes <paramref name="fileName"/> with <paramref name="arguments"/> and captures exit code, stdout, and stderr.</summary>
    Task<ServiceProcessResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Abstraction over host platform detection and standard user paths for service and shortcut installation.
/// </summary>
public interface IServicePlatformProvider
{
    /// <summary>Current host platform family.</summary>
    ServicePlatformKind Platform { get; }

    /// <summary>Current user home directory.</summary>
    string UserHomeDirectory { get; }

    /// <summary>Optional <c>XDG_CONFIG_HOME</c> override on Linux.</summary>
    string? XdgConfigHome { get; }

    /// <summary>Optional <c>LOCALAPPDATA</c> path on Windows.</summary>
    string? LocalAppDataDirectory { get; }

    /// <summary>Full path to the currently executing host binary (<see cref="Environment.ProcessPath"/>), if available.</summary>
    string? CurrentProcessPath { get; }

    /// <summary>Optional <c>DOTRACK_HOME</c> environment variable override, if set.</summary>
    string? DotrackHomeOverride { get; }

    /// <summary>
    /// Optional Windows account identifier (<c>DOMAIN\User</c> or <c>User</c>) used for
    /// non-admin user-scoped <c>LogonTrigger</c> Task Scheduler XML registration.
    /// </summary>
    string? WindowsUserId => null;

    /// <summary>
    /// Optional allowlisted non-secret runtime environment variables captured from the installing shell
    /// (such as <c>DOTNET_ROOT</c>, <c>DOTNET_ROOT_ARM64</c>, <c>DOTNET_ROOT_X64</c>, and Unix <c>PATH</c>)
    /// to propagate into user-level background service definitions.
    /// </summary>
    IReadOnlyDictionary<string, string>? ServiceEnvironmentVariables => null;
}

/// <summary>
/// Default <see cref="IServiceProcessRunner"/> backed by <see cref="Process"/>.
/// </summary>
public sealed class SystemServiceProcessRunner : IServiceProcessRunner
{
    private const uint WindowsCpOemcp = 1;
    private static readonly UTF8Encoding StrictUtf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly UTF8Encoding LenientUtf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    /// <inheritdoc />
    public async Task<ServiceProcessResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(arguments);

        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                return new ServiceProcessResult(1, string.Empty, $"Failed to start '{fileName}'.");
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            return new ServiceProcessResult(127, string.Empty, $"Executable '{fileName}' not found: {ex.Message}");
        }

        var stdoutTask = ReadAllBytesAsync(process.StandardOutput.BaseStream, cancellationToken);
        var stderrTask = ReadAllBytesAsync(process.StandardError.BaseStream, cancellationToken);

        try
        {
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Best-effort process cleanup on cancellation.
            }

            throw;
        }

        var stdoutBytes = await stdoutTask.ConfigureAwait(false);
        var stderrBytes = await stderrTask.ConfigureAwait(false);
        var isWindows = OperatingSystem.IsWindows();
        var stdout = DecodeProcessOutput(stdoutBytes, isWindows);
        var stderr = DecodeProcessOutput(stderrBytes, isWindows);
        return new ServiceProcessResult(process.ExitCode, stdout, stderr);
    }

    internal static string DecodeProcessOutput(byte[] bytes, bool isWindows)
    {
        if (bytes.Length == 0)
        {
            return string.Empty;
        }

        var offset = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? 3 : 0;
        var count = bytes.Length - offset;
        if (count == 0)
        {
            return string.Empty;
        }

        try
        {
            return StrictUtf8NoBom.GetString(bytes, offset, count);
        }
        catch (DecoderFallbackException)
        {
            if (isWindows && OperatingSystem.IsWindows())
            {
                var oemDecoded = TryDecodeWindowsOem(bytes, offset, count);
                if (oemDecoded is not null)
                {
                    return oemDecoded;
                }
            }

            return LenientUtf8NoBom.GetString(bytes, offset, count);
        }
    }

    private static async Task<byte[]> ReadAllBytesAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        return buffer.ToArray();
    }

    private static string? TryDecodeWindowsOem(byte[] bytes, int offset, int count) =>
        TryDecodeWindowsCodePage(WindowsCpOemcp, bytes, offset, count);

    internal static string? TryDecodeWindowsCodePage(uint codePage, byte[] bytes, int offset, int count)
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        try
        {
            var slice = offset == 0 && count == bytes.Length ? bytes : bytes[offset..(offset + count)];
            var requiredChars = NativeMethods.MultiByteToWideChar(codePage, 0, slice, slice.Length, null, 0);
            if (requiredChars <= 0)
            {
                return null;
            }

            var chars = new char[requiredChars];
            var written = NativeMethods.MultiByteToWideChar(codePage, 0, slice, slice.Length, chars, chars.Length);
            return written > 0 ? new string(chars, 0, written) : null;
        }
        catch
        {
            return null;
        }
    }

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
        internal static extern int MultiByteToWideChar(
            uint codePage,
            uint dwFlags,
            byte[] lpMultiByteStr,
            int cbMultiByte,
            [Out] char[]? lpWideCharStr,
            int cchWideChar);
    }
}

/// <summary>
/// Default <see cref="IServicePlatformProvider"/> reading real host OS metadata and environment variables.
/// </summary>
public sealed class SystemServicePlatformProvider : IServicePlatformProvider
{
    private readonly IEnvironmentVariableProvider _envProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="SystemServicePlatformProvider"/> class.
    /// </summary>
    public SystemServicePlatformProvider(IEnvironmentVariableProvider? envProvider = null)
    {
        _envProvider = envProvider ?? new SystemEnvironmentVariableProvider();
    }

    /// <inheritdoc />
    public ServicePlatformKind Platform =>
        OperatingSystem.IsWindows()
            ? ServicePlatformKind.Windows
            : OperatingSystem.IsMacOS()
                ? ServicePlatformKind.MacOS
                : ServicePlatformKind.Linux;

    /// <inheritdoc />
    public string UserHomeDirectory =>
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <inheritdoc />
    public string? XdgConfigHome =>
        NormalizeOptional(_envProvider.GetEnvironmentVariable("XDG_CONFIG_HOME"));

    /// <inheritdoc />
    public string? LocalAppDataDirectory =>
        NormalizeOptional(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))
        ?? NormalizeOptional(_envProvider.GetEnvironmentVariable("LOCALAPPDATA"));

    /// <inheritdoc />
    public string? CurrentProcessPath =>
        NormalizeOptional(Environment.ProcessPath);

    /// <inheritdoc />
    public string? DotrackHomeOverride =>
        NormalizeOptional(_envProvider.GetEnvironmentVariable("DOTRACK_HOME"));

    /// <inheritdoc />
    public string? WindowsUserId => ResolveWindowsUserId();

    /// <inheritdoc />
    public IReadOnlyDictionary<string, string>? ServiceEnvironmentVariables => ResolveServiceEnvironmentVariables();

    private IReadOnlyDictionary<string, string>? ResolveServiceEnvironmentVariables()
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        TryCaptureAllowed(result, "DOTNET_ROOT");
        TryCaptureAllowed(result, "DOTNET_ROOT_ARM64");
        TryCaptureAllowed(result, "DOTNET_ROOT_X64");

        if (Platform == ServicePlatformKind.Windows)
        {
            TryCaptureAllowed(result, "DOTNET_ROOT(x86)");
        }
        else
        {
            TryCaptureAllowed(result, "PATH");
        }

        return result.Count > 0 ? result : null;
    }

    private void TryCaptureAllowed(Dictionary<string, string> target, string key)
    {
        var value = NormalizeSingleLine(_envProvider.GetEnvironmentVariable(key));
        if (!string.IsNullOrEmpty(value))
        {
            target[key] = value;
        }
    }

    private static string? NormalizeSingleLine(string? value)
    {
        var normalized = NormalizeOptional(value);
        if (string.IsNullOrEmpty(normalized))
        {
            return null;
        }

        return normalized.IndexOfAny(['\r', '\n', '\0']) >= 0 ? null : normalized;
    }

    private static string? ResolveWindowsUserId()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        var user = NormalizeOptional(Environment.UserName);
        if (string.IsNullOrEmpty(user))
        {
            return null;
        }

        var domain = NormalizeOptional(Environment.UserDomainName);
        return string.IsNullOrEmpty(domain) ? user : $"{domain}\\{user}";
    }

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
