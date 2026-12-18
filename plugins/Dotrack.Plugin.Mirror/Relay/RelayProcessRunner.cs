using System.Diagnostics;
using System.Globalization;
using Dotrack.Abstractions.Commands;

namespace Dotrack.Plugin.Mirror.Relay;

/// <summary>
/// Options forwarded to the <c>mirror-relay</c> child process by <c>dotrack mirror relay start</c>.
/// </summary>
public sealed record RelayStartOptions
{
    /// <summary>Resolved executable path to launch.</summary>
    public required string BinaryPath { get; init; }

    /// <summary>Listen address (for example, <c>:8443</c> or <c>127.0.0.1:8080</c>).</summary>
    public string? Listen { get; init; }

    /// <summary>Path to the relay <c>agents.json</c> file.</summary>
    public string? AgentsFile { get; init; }

    /// <summary>Path to TLS certificate PEM file.</summary>
    public string? TlsCert { get; init; }

    /// <summary>Path to TLS private key PEM file.</summary>
    public string? TlsKey { get; init; }

    /// <summary>Enable reverse-proxy TLS termination mode.</summary>
    public bool TrustedProxy { get; init; }

    /// <summary>Optional comma-separated trusted proxy CIDRs.</summary>
    public string? TrustedProxyCidrs { get; init; }

    /// <summary>Public HTTPS origin when running behind a trusted reverse proxy.</summary>
    public string? PublicOrigin { get; init; }

    /// <summary>Explicitly allow insecure HTTP for local/LAN testing.</summary>
    public bool AllowInsecureHttp { get; init; }

    /// <summary>Optional override for TOFU auto-registration (<see langword="null"/> keeps relay default).</summary>
    public bool? AutoRegister { get; init; }

    /// <summary>Optional maximum registered agents limit.</summary>
    public int? MaxAgents { get; init; }

    /// <summary>Optional bearer API token for <c>GET /v1/agents</c>.</summary>
    public string? ApiToken { get; init; }

    /// <summary>When <see langword="true"/> (default), prepends the <c>serve</c> subcommand required by <c>mirror-relay</c>.</summary>
    public bool IncludeServeSubcommand { get; init; } = true;

    /// <summary>Optional additional raw arguments (primarily for tests).</summary>
    public IReadOnlyList<string>? ExtraArguments { get; init; }
}

/// <summary>
/// Executes a <c>mirror-relay</c> binary in the foreground, forwarding its output to <c>stderr</c>
/// and terminating its process tree when cancelled.
/// </summary>
public interface IRelayProcessRunner
{
    /// <summary>
    /// Runs the configured relay process until it exits or <paramref name="cancellationToken"/> is triggered.
    /// </summary>
    Task<int> RunAsync(
        RelayStartOptions options,
        TextWriter stderrWriter,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default <see cref="IRelayProcessRunner"/> backed by <see cref="Process"/>.
/// </summary>
public sealed class RelayProcessRunner : IRelayProcessRunner
{
    /// <summary>
    /// Builds the exact command-line argument vector forwarded to <c>mirror-relay</c>.
    /// </summary>
    public static IReadOnlyList<string> BuildArguments(RelayStartOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var args = new List<string>();
        if (options.IncludeServeSubcommand)
        {
            args.Add("serve");
        }

        AddOptionalPair(args, "--listen", options.Listen);
        AddOptionalPair(args, "--agents-file", options.AgentsFile);
        AddOptionalPair(args, "--tls-cert", options.TlsCert);
        AddOptionalPair(args, "--tls-key", options.TlsKey);

        if (options.TrustedProxy)
        {
            args.Add("--trusted-proxy");
        }

        AddOptionalPair(args, "--trusted-proxy-cidrs", options.TrustedProxyCidrs);
        AddOptionalPair(args, "--public-origin", options.PublicOrigin);

        if (options.AllowInsecureHttp)
        {
            args.Add("--allow-insecure-http");
        }

        if (options.AutoRegister.HasValue)
        {
            args.Add(options.AutoRegister.Value ? "--auto-register=true" : "--auto-register=false");
        }

        if (options.MaxAgents.HasValue)
        {
            args.Add("--max-agents");
            args.Add(options.MaxAgents.Value.ToString(CultureInfo.InvariantCulture));
        }

        AddOptionalPair(args, "--api-token", options.ApiToken);

        if (options.ExtraArguments is not null)
        {
            args.AddRange(options.ExtraArguments);
        }

        return args;
    }

    /// <inheritdoc />
    public async Task<int> RunAsync(
        RelayStartOptions options,
        TextWriter stderrWriter,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(stderrWriter);

        var startInfo = new ProcessStartInfo
        {
            FileName = options.BinaryPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = false,
            CreateNoWindow = true,
        };

        foreach (var arg in BuildArguments(options))
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start relay binary '{options.BinaryPath}'.");
        }

        var writeGate = new object();
        var stdoutPump = PumpLinesToStderrAsync(process.StandardOutput, stderrWriter, writeGate);
        var stderrPump = PumpLinesToStderrAsync(process.StandardError, stderrWriter, writeGate);

        var stoppedByCancellation = false;

        using var cancellationRegistration = cancellationToken.Register(() =>
        {
            stoppedByCancellation = true;
            TryKillProcessTree(process);
        });

        try
        {
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            if (!process.HasExited)
            {
                TryKillProcessTree(process);
                try
                {
                    await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                    // Process already exited.
                }
            }

            await Task.WhenAll(stdoutPump, stderrPump).ConfigureAwait(false);
            lock (writeGate)
            {
                stderrWriter.Flush();
            }
        }

        if (stoppedByCancellation || cancellationToken.IsCancellationRequested)
        {
            return ExitCodes.Cancelled;
        }

        return process.ExitCode;
    }

    private static async Task PumpLinesToStderrAsync(
        StreamReader reader,
        TextWriter stderrWriter,
        object writeGate)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                lock (writeGate)
                {
                    stderrWriter.WriteLine(line);
                    stderrWriter.Flush();
                }
            }
        }
        catch (IOException)
        {
            // Pipe closed when child process terminated.
        }
        catch (ObjectDisposedException)
        {
            // Stream closed on shutdown.
        }
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
            // Process already exited.
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Process terminating or inaccessible.
        }
    }

    private static void AddOptionalPair(List<string> args, string flag, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            args.Add(flag);
            args.Add(value.Trim());
        }
    }
}
