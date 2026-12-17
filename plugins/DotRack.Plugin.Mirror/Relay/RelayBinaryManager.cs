using DotRack.Plugin.Mirror.Protocol;

namespace DotRack.Plugin.Mirror.Relay;

/// <summary>
/// Exception raised when downloading or verifying a <c>mirror-relay</c> binary fails.
/// </summary>
public sealed class RelayDownloadException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="RelayDownloadException"/> class.
    /// </summary>
    public RelayDownloadException(
        string errorCode,
        string message,
        bool isTransportError = false,
        Exception? innerException = null)
        : base(message, innerException)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(errorCode);
        ErrorCode = errorCode;
        IsTransportError = isTransportError;
    }

    /// <summary>Gets the structured error code (for example, <c>checksum_mismatch</c> or <c>download_failed</c>).</summary>
    public string ErrorCode { get; }

    /// <summary>Gets a value indicating whether the failure was caused by HTTP/network transport.</summary>
    public bool IsTransportError { get; }
}

/// <summary>
/// Resolved location metadata for a cached <c>mirror-relay</c> binary.
/// </summary>
public sealed record RelayBinaryPathInfo(
    string Path,
    string Version,
    string Os,
    string Arch,
    string AssetName,
    bool Exists);

/// <summary>
/// Parameters for downloading and verifying a <c>mirror-relay</c> binary.
/// </summary>
public sealed record RelayDownloadRequest
{
    /// <summary>Host data directory (<c>IHostPaths.DataDirectory</c>).</summary>
    public required string DataDirectory { get; init; }

    /// <summary>Target relay version (defaults to <c>0.1.0</c>).</summary>
    public string Version { get; init; } = MirrorProtocolConstants.DefaultRelayVersion;

    /// <summary>GitHub repository (<c>owner/repo</c>) used when <see cref="BaseUrl"/> is not set.</summary>
    public string Repo { get; init; } = MirrorProtocolConstants.DefaultRelayRepo;

    /// <summary>Optional custom base URL overriding GitHub Releases.</summary>
    public string? BaseUrl { get; init; }

    /// <summary>Optional target OS override.</summary>
    public string? OsOverride { get; init; }

    /// <summary>Optional target CPU architecture override.</summary>
    public string? ArchOverride { get; init; }

    /// <summary>When <see langword="true"/>, bypasses existing cached binaries and re-downloads.</summary>
    public bool Force { get; init; }
}

/// <summary>
/// Result of resolving or downloading a verified <c>mirror-relay</c> binary.
/// </summary>
public sealed record RelayDownloadResult(
    string Path,
    string Version,
    string Os,
    string Arch,
    string AssetName,
    string Sha256,
    bool Downloaded,
    bool FromCache,
    string? SourceUrl);

/// <summary>
/// Manages local caching, downloading, and SHA-256 verification of <c>mirror-relay</c> binaries.
/// </summary>
public interface IRelayBinaryManager
{
    /// <summary>
    /// Resolves the deterministic local cache path for a <c>mirror-relay</c> binary without touching the network.
    /// </summary>
    RelayBinaryPathInfo ResolveBinaryPath(
        string dataDirectory,
        string version,
        string? osOverride = null,
        string? archOverride = null);

    /// <summary>
    /// Ensures the requested <c>mirror-relay</c> binary is present locally, downloading and strictly verifying
    /// its SHA-256 digest against <c>checksums.txt</c> when missing or when <see cref="RelayDownloadRequest.Force"/> is set.
    /// </summary>
    Task<RelayDownloadResult> EnsureDownloadedAsync(
        RelayDownloadRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default implementation of <see cref="IRelayBinaryManager"/>.
/// </summary>
public sealed class RelayBinaryManager : IRelayBinaryManager
{
    private readonly HttpClient _httpClient;

    /// <summary>
    /// Initializes a new instance of the <see cref="RelayBinaryManager"/> class.
    /// </summary>
    public RelayBinaryManager(HttpClient httpClient)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
    }

    /// <inheritdoc />
    public RelayBinaryPathInfo ResolveBinaryPath(
        string dataDirectory,
        string version,
        string? osOverride = null,
        string? archOverride = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);

        var normalizedVersion = RelayPlatform.NormalizeVersion(version, "mirror relay");
        var (os, arch) = RelayPlatform.Resolve(osOverride, archOverride, "mirror relay");
        var assetName = RelayPlatform.GetAssetFileName(normalizedVersion, os, arch);
        var targetPath = System.IO.Path.Combine(dataDirectory, "mirror", "relay", normalizedVersion, assetName);

        return new RelayBinaryPathInfo(
            Path: targetPath,
            Version: normalizedVersion,
            Os: os,
            Arch: arch,
            AssetName: assetName,
            Exists: File.Exists(targetPath));
    }

    /// <inheritdoc />
    public async Task<RelayDownloadResult> EnsureDownloadedAsync(
        RelayDownloadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var pathInfo = ResolveBinaryPath(
            request.DataDirectory,
            request.Version,
            request.OsOverride,
            request.ArchOverride);

        if (!request.Force && File.Exists(pathInfo.Path))
        {
            var existingHash = await RelayChecksumParser
                .ComputeFileSha256HexAsync(pathInfo.Path, cancellationToken)
                .ConfigureAwait(false);

            return new RelayDownloadResult(
                Path: pathInfo.Path,
                Version: pathInfo.Version,
                Os: pathInfo.Os,
                Arch: pathInfo.Arch,
                AssetName: pathInfo.AssetName,
                Sha256: existingHash,
                Downloaded: false,
                FromCache: true,
                SourceUrl: null);
        }

        var baseUrl = ResolveDownloadBaseUrl(request.Repo, pathInfo.Version, request.BaseUrl);
        var checksumsUrl = $"{baseUrl}/checksums.txt";
        var assetUrl = $"{baseUrl}/{pathInfo.AssetName}";

        var manifestContent = await DownloadTextAsync(checksumsUrl, cancellationToken).ConfigureAwait(false);
        var checksums = RelayChecksumParser.ParseManifest(manifestContent);

        if (!checksums.TryGetValue(pathInfo.AssetName, out var expectedSha256))
        {
            throw new RelayDownloadException(
                "checksum_not_found",
                $"Asset '{pathInfo.AssetName}' was not listed in checksums manifest at '{checksumsUrl}'.");
        }

        var directory = System.IO.Path.GetDirectoryName(pathInfo.Path)!;
        Directory.CreateDirectory(directory);

        var tempPath = System.IO.Path.Combine(directory, $".{pathInfo.AssetName}.{Guid.NewGuid():N}.tmp");
        var moved = false;

        try
        {
            await DownloadFileAsync(assetUrl, tempPath, cancellationToken).ConfigureAwait(false);

            var actualSha256 = await RelayChecksumParser
                .ComputeFileSha256HexAsync(tempPath, cancellationToken)
                .ConfigureAwait(false);

            if (!RelayChecksumParser.FixedTimeEqualsHex(expectedSha256, actualSha256))
            {
                throw new RelayDownloadException(
                    "checksum_mismatch",
                    $"SHA-256 verification failed for '{pathInfo.AssetName}'. Expected {expectedSha256}, got {actualSha256}. Temporary file removed.");
            }

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(
                    tempPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            File.Move(tempPath, pathInfo.Path, overwrite: true);
            moved = true;

            return new RelayDownloadResult(
                Path: pathInfo.Path,
                Version: pathInfo.Version,
                Os: pathInfo.Os,
                Arch: pathInfo.Arch,
                AssetName: pathInfo.AssetName,
                Sha256: actualSha256,
                Downloaded: true,
                FromCache: false,
                SourceUrl: assetUrl);
        }
        finally
        {
            if (!moved && File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch (IOException)
                {
                    // Best-effort cleanup of failed temp artifact.
                }
                catch (UnauthorizedAccessException)
                {
                    // Best-effort cleanup of failed temp artifact.
                }
            }
        }
    }

    internal static string ResolveDownloadBaseUrl(string repo, string normalizedVersion, string? baseUrlOverride)
    {
        if (!string.IsNullOrWhiteSpace(baseUrlOverride))
        {
            var trimmed = baseUrlOverride.Trim().TrimEnd('/');
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var customUri) ||
                (customUri.Scheme is not ("http" or "https")))
            {
                throw new RelayDownloadException(
                    "invalid_base_url",
                    $"Invalid relay download base URL '{baseUrlOverride}'. Expected an http:// or https:// URL.");
            }

            return trimmed;
        }

        var effectiveRepo = string.IsNullOrWhiteSpace(repo)
            ? MirrorProtocolConstants.DefaultRelayRepo
            : repo.Trim().Trim('/');

        return $"https://github.com/{effectiveRepo}/releases/download/{MirrorProtocolConstants.DefaultRelayTagPrefix}{normalizedVersion}";
    }

    private async Task<string> DownloadTextAsync(string url, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _httpClient
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw new RelayDownloadException(
                    "download_failed",
                    $"Failed to download '{url}': HTTP {(int)response.StatusCode} {response.ReasonPhrase}.",
                    isTransportError: true);
            }

            return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (RelayDownloadException)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            throw new RelayDownloadException(
                "download_failed",
                $"Network error downloading '{url}': {ex.Message}",
                isTransportError: true,
                ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RelayDownloadException(
                "download_failed",
                $"Timed out downloading '{url}'.",
                isTransportError: true,
                ex);
        }
    }

    private async Task DownloadFileAsync(string url, string destinationPath, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await _httpClient
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw new RelayDownloadException(
                    "download_failed",
                    $"Failed to download '{url}': HTTP {(int)response.StatusCode} {response.ReasonPhrase}.",
                    isTransportError: true);
            }

            await using var sourceStream = await response.Content
                .ReadAsStreamAsync(cancellationToken)
                .ConfigureAwait(false);

            await using var targetStream = new FileStream(
                destinationPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 81920,
                useAsync: true);

            await sourceStream.CopyToAsync(targetStream, cancellationToken).ConfigureAwait(false);
            await targetStream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (RelayDownloadException)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            throw new RelayDownloadException(
                "download_failed",
                $"Network error downloading '{url}': {ex.Message}",
                isTransportError: true,
                ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new RelayDownloadException(
                "download_failed",
                $"Timed out downloading '{url}'.",
                isTransportError: true,
                ex);
        }
    }
}
