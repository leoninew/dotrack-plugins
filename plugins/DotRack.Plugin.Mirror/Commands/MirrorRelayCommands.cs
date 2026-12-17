using DotRack.Abstractions.Commands;
using DotRack.Abstractions.Output;
using DotRack.Plugin.Mirror.Configuration;
using DotRack.Plugin.Mirror.Protocol;
using DotRack.Plugin.Mirror.Relay;

namespace DotRack.Plugin.Mirror.Commands;

/// <summary>
/// Command group for managing local and remote <c>mirror-relay</c> instances (<c>dotrack mirror relay</c>).
/// </summary>
[Command("relay", Description = "Download, locate, start, or inspect mirror-relay instances.")]
public sealed class MirrorRelayCommand : CommandBase<MirrorRootCommand>
{
}

/// <summary>
/// Downloads and verifies the platform-matched <c>mirror-relay</c> binary against <c>checksums.txt</c>.
/// </summary>
[Command("download", Description = "Download and SHA-256 verify the mirror-relay binary.")]
public sealed class MirrorRelayDownloadCommand(IRelayBinaryManager binaryManager) : CommandBase<MirrorRelayCommand>
{
    private readonly IRelayBinaryManager _binaryManager = binaryManager ?? throw new ArgumentNullException(nameof(binaryManager));

    [Option("--version", Description = "Relay release version to download (defaults to mirror:relayVersion or 0.1.0).")]
    public string? Version { get; set; }

    [Option("--repo", Description = "GitHub repository (owner/repo) hosting mirror-relay releases.")]
    public string? Repo { get; set; }

    [Option("--base-url", Description = "Custom base URL overriding GitHub Releases download location.")]
    public string? BaseUrl { get; set; }

    [Option("--os", Description = "Override target OS (linux, windows, darwin).")]
    public string? Os { get; set; }

    [Option("--arch", Description = "Override target CPU architecture (amd64, arm64).")]
    public string? Arch { get; set; }

    [Option("--force", Description = "Re-download even when the binary is already cached locally.")]
    public bool Force { get; set; }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var settings = MirrorSettings.FromConfiguration(context.Configuration);
        var version = string.IsNullOrWhiteSpace(Version) ? settings.RelayVersion : Version.Trim();
        var repo = string.IsNullOrWhiteSpace(Repo) ? settings.RelayRepo : Repo.Trim();
        var baseUrl = string.IsNullOrWhiteSpace(BaseUrl) ? settings.RelayBaseUrl : BaseUrl.Trim();

        try
        {
            var result = await _binaryManager
                .EnsureDownloadedAsync(
                    new RelayDownloadRequest
                    {
                        DataDirectory = context.Paths.DataDirectory,
                        Version = version,
                        Repo = repo,
                        BaseUrl = baseUrl,
                        OsOverride = Os,
                        ArchOverride = Arch,
                        Force = Force,
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    result.Version,
                    result.Os,
                    result.Arch,
                    result.AssetName,
                    result.Path,
                    result.Sha256,
                    result.Downloaded,
                    result.FromCache,
                    result.SourceUrl,
                });
            }
            else
            {
                context.Output.WriteResultLine($"Path: {result.Path}");
                context.Output.WriteResultLine($"Version: {result.Version}");
                context.Output.WriteResultLine($"Platform: {result.Os}/{result.Arch}");
                context.Output.WriteResultLine($"SHA-256: {result.Sha256}");
                context.Output.WriteResultLine($"Source: {(result.FromCache ? "cache" : result.SourceUrl ?? "download")}");
            }

            return ExitCodes.Success;
        }
        catch (RelayDownloadException ex)
        {
            context.Output.WriteError($"[mirror:{ex.ErrorCode}] {ex.Message}");
            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    TransportOk = !ex.IsTransportError,
                    ex.ErrorCode,
                    ex.Message,
                });
            }

            return ex.IsTransportError
                ? MirrorProtocolConstants.ExitCodeTransportError
                : ExitCodes.RuntimeError;
        }
    }
}

/// <summary>
/// Resolves and prints the deterministic local cache path, version, and existence of the <c>mirror-relay</c> binary.
/// </summary>
[Command("path", Description = "Show the resolved local path, version, and existence state of mirror-relay.")]
public sealed class MirrorRelayPathCommand(IRelayBinaryManager binaryManager) : CommandBase<MirrorRelayCommand>
{
    private readonly IRelayBinaryManager _binaryManager = binaryManager ?? throw new ArgumentNullException(nameof(binaryManager));

    [Option("--version", Description = "Relay release version (defaults to mirror:relayVersion or 0.1.0).")]
    public string? Version { get; set; }

    [Option("--os", Description = "Override target OS (linux, windows, darwin).")]
    public string? Os { get; set; }

    [Option("--arch", Description = "Override target CPU architecture (amd64, arm64).")]
    public string? Arch { get; set; }

    /// <inheritdoc />
    public override Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var settings = MirrorSettings.FromConfiguration(context.Configuration);
        var version = string.IsNullOrWhiteSpace(Version) ? settings.RelayVersion : Version.Trim();
        var info = _binaryManager.ResolveBinaryPath(context.Paths.DataDirectory, version, Os, Arch);

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                info.Path,
                info.Version,
                info.Os,
                info.Arch,
                info.AssetName,
                info.Exists,
            });
        }
        else
        {
            context.Output.WriteResultLine($"Path: {info.Path}");
            context.Output.WriteResultLine($"Version: {info.Version}");
            context.Output.WriteResultLine($"Platform: {info.Os}/{info.Arch}");
            context.Output.WriteResultLine($"Exists: {(info.Exists ? "true" : "false")}");
        }

        return Task.FromResult(ExitCodes.Success);
    }
}

/// <summary>
/// Starts <c>mirror-relay</c> in the foreground, downloading it on demand unless <c>--binary</c> or <c>--no-download</c> is set.
/// </summary>
[Command("start", Description = "Start mirror-relay in the foreground, forwarding its output to stderr.")]
public sealed class MirrorRelayStartCommand(
    IRelayBinaryManager binaryManager,
    IRelayProcessRunner processRunner) : CommandBase<MirrorRelayCommand>
{
    private readonly IRelayBinaryManager _binaryManager = binaryManager ?? throw new ArgumentNullException(nameof(binaryManager));
    private readonly IRelayProcessRunner _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));

    [Option("--binary", Description = "Explicit path to a local mirror-relay executable (bypasses download/cache).")]
    public string? Binary { get; set; }

    [Option("--no-download", Description = "Fail instead of automatically downloading mirror-relay if not cached.")]
    public bool NoDownload { get; set; }

    [Option("--version", Description = "Relay release version (defaults to mirror:relayVersion or 0.1.0).")]
    public string? Version { get; set; }

    [Option("--repo", Description = "GitHub repository (owner/repo) hosting mirror-relay releases.")]
    public string? Repo { get; set; }

    [Option("--base-url", Description = "Custom base URL overriding GitHub Releases download location.")]
    public string? BaseUrl { get; set; }

    [Option("--listen", Description = "Relay listen address (for example, :8443 or 127.0.0.1:8080).")]
    public string? Listen { get; set; }

    [Option("--agents-file", Description = "Path to the relay agents.json credential store file.")]
    public string? AgentsFile { get; set; }

    [Option("--tls-cert", Description = "Path to the TLS certificate PEM file.")]
    public string? TlsCert { get; set; }

    [Option("--tls-key", Description = "Path to the TLS private key PEM file.")]
    public string? TlsKey { get; set; }

    [Option("--trusted-proxy", Description = "Run behind a TLS-terminating reverse proxy.")]
    public bool TrustedProxy { get; set; }

    [Option("--trusted-proxy-cidrs", Description = "Comma-separated CIDRs of trusted reverse proxies.")]
    public string? TrustedProxyCidrs { get; set; }

    [Option("--public-origin", Description = "Public HTTPS origin when running in --trusted-proxy mode.")]
    public string? PublicOrigin { get; set; }

    [Option("--allow-insecure-http", Description = "Explicitly allow plaintext HTTP for local or LAN testing.")]
    public bool AllowInsecureHttp { get; set; }

    [Option("--auto-register", Description = "Enable or disable TOFU first-time agent auto-registration (true/false).")]
    public bool? AutoRegister { get; set; }

    [Option("--max-agents", Description = "Maximum number of registered agents permitted by the relay.")]
    public int? MaxAgents { get; set; }

    [Option("--api-token", Description = "Bearer API token protecting GET /v1/agents on the relay.")]
    public string? ApiToken { get; set; }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (MaxAgents is <= 0)
        {
            throw new CommandUsageException("--max-agents must be a positive integer.", "mirror relay start", "--max-agents");
        }

        string binaryPath;

        if (!string.IsNullOrWhiteSpace(Binary))
        {
            binaryPath = Path.GetFullPath(Binary.Trim());
            if (!File.Exists(binaryPath))
            {
                context.Output.WriteError($"[mirror:binary_not_found] Relay binary not found at '{binaryPath}'.");
                return ExitCodes.RuntimeError;
            }
        }
        else
        {
            var settings = MirrorSettings.FromConfiguration(context.Configuration);
            var version = string.IsNullOrWhiteSpace(Version) ? settings.RelayVersion : Version.Trim();
            var pathInfo = _binaryManager.ResolveBinaryPath(context.Paths.DataDirectory, version);

            if (pathInfo.Exists)
            {
                binaryPath = pathInfo.Path;
            }
            else if (NoDownload)
            {
                context.Output.WriteError(
                    $"[mirror:binary_not_found] Cached mirror-relay {pathInfo.Version} ({pathInfo.Os}/{pathInfo.Arch}) not found at '{pathInfo.Path}'. Run 'dotrack mirror relay download' or omit --no-download.");
                return ExitCodes.RuntimeError;
            }
            else
            {
                var repo = string.IsNullOrWhiteSpace(Repo) ? settings.RelayRepo : Repo.Trim();
                var baseUrl = string.IsNullOrWhiteSpace(BaseUrl) ? settings.RelayBaseUrl : BaseUrl.Trim();
                context.Output.WriteDiagnostic(
                    $"Downloading mirror-relay {pathInfo.Version} ({pathInfo.Os}/{pathInfo.Arch})...");

                try
                {
                    var downloadResult = await _binaryManager
                        .EnsureDownloadedAsync(
                            new RelayDownloadRequest
                            {
                                DataDirectory = context.Paths.DataDirectory,
                                Version = version,
                                Repo = repo,
                                BaseUrl = baseUrl,
                            },
                            cancellationToken)
                        .ConfigureAwait(false);

                    binaryPath = downloadResult.Path;
                }
                catch (RelayDownloadException ex)
                {
                    context.Output.WriteError($"[mirror:{ex.ErrorCode}] {ex.Message}");
                    return ex.IsTransportError
                        ? MirrorProtocolConstants.ExitCodeTransportError
                        : ExitCodes.RuntimeError;
                }
            }
        }

        var effectiveAgentsFile = string.IsNullOrWhiteSpace(AgentsFile)
            ? Path.Combine(context.Paths.DataDirectory, "mirror", "relay", "agents.json")
            : Path.GetFullPath(AgentsFile.Trim());

        var startOptions = new RelayStartOptions
        {
            BinaryPath = binaryPath,
            Listen = Listen,
            AgentsFile = effectiveAgentsFile,
            TlsCert = TlsCert,
            TlsKey = TlsKey,
            TrustedProxy = TrustedProxy,
            TrustedProxyCidrs = TrustedProxyCidrs,
            PublicOrigin = PublicOrigin,
            AllowInsecureHttp = AllowInsecureHttp,
            AutoRegister = AutoRegister,
            MaxAgents = MaxAgents,
            ApiToken = ApiToken,
        };

        try
        {
            return await _processRunner
                .RunAsync(startOptions, context.Output.StandardError, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            context.Output.WriteError($"[mirror:{MirrorErrorCodes.InternalError}] Failed to run mirror-relay: {ex.Message}");
            return ExitCodes.RuntimeError;
        }
    }
}

/// <summary>
/// Checks relay health via <c>GET /healthz</c> and outputs structured status in text or JSON format.
/// </summary>
[Command("status", Description = "Query GET /healthz on a mirror-relay instance.")]
public sealed class MirrorRelayStatusCommand(IRelayHttpClient relayHttpClient) : CommandBase<MirrorRelayCommand>
{
    private readonly IRelayHttpClient _relayHttpClient = relayHttpClient ?? throw new ArgumentNullException(nameof(relayHttpClient));

    [Option("-r|--relay", Description = "Relay base URL (overrides mirror:relayUrl).")]
    public string? Relay { get; set; }

    [Option("--timeout", Description = "Request timeout in seconds (default: 10).")]
    public int TimeoutSeconds { get; set; } = MirrorProtocolConstants.HeartbeatTimeoutSeconds;

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (TimeoutSeconds <= 0)
        {
            throw new CommandUsageException("--timeout must be a positive integer.", "mirror relay status", "--timeout");
        }

        var settings = MirrorSettings.FromConfiguration(context.Configuration);
        var relayBaseUri = MirrorRelayEndpoint.ResolveBaseUri(Relay, settings, "mirror relay status");

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(TimeoutSeconds));

        try
        {
            var health = await _relayHttpClient
                .GetHealthAsync(relayBaseUri, timeoutCts.Token)
                .ConfigureAwait(false);

            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    TransportOk = true,
                    RelayUrl = relayBaseUri.ToString().TrimEnd('/'),
                    health.Status,
                    health.Mode,
                    health.Version,
                    health.OnlineAgents,
                });
            }
            else
            {
                context.Output.WriteResultLine($"Relay: {relayBaseUri.ToString().TrimEnd('/')}");
                context.Output.WriteResultLine($"Status: {health.Status}");
                context.Output.WriteResultLine($"Mode: {health.Mode}");
                context.Output.WriteResultLine($"Version: {health.Version}");
                context.Output.WriteResultLine($"Online Agents: {health.OnlineAgents}");
            }

            return ExitCodes.Success;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return ExitCodes.Cancelled;
        }
        catch (OperationCanceledException)
        {
            const string message = "Timed out waiting for relay /healthz response.";
            WriteStatusError(context, relayBaseUri, MirrorErrorCodes.RelayUnreachable, message);
            return MirrorProtocolConstants.ExitCodeTransportError;
        }
        catch (RelayRequestException ex)
        {
            WriteStatusError(context, relayBaseUri, ex.ErrorCode, ex.Message);
            return MirrorProtocolConstants.ExitCodeTransportError;
        }
    }

    private static void WriteStatusError(ICommandContext context, Uri relayBaseUri, string errorCode, string message)
    {
        context.Output.WriteError($"[mirror:{errorCode}] {message}");
        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                TransportOk = false,
                RelayUrl = relayBaseUri.ToString().TrimEnd('/'),
                ErrorCode = errorCode,
                Message = message,
            });
        }
    }
}
