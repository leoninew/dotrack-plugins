using System.Diagnostics;
using System.Text;
using Dotrack.Plugin.Mirror.Security;

namespace Dotrack.Plugin.Mirror.Service;

/// <summary>
/// Supported operating system families for user-level background agent service hosting.
/// </summary>
public enum ServicePlatformKind
{
    /// <summary>Windows user-level Task Scheduler (<c>schtasks /SC ONLOGON</c>).</summary>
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
}

/// <summary>
/// Default <see cref="IServiceProcessRunner"/> backed by <see cref="Process"/>.
/// </summary>
public sealed class SystemServiceProcessRunner : IServiceProcessRunner
{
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
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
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

        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);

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

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        return new ServiceProcessResult(process.ExitCode, stdout, stderr);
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

    private static string? NormalizeOptional(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
