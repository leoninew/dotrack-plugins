using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Relay;

namespace Dotrack.Plugin.Mirror.Update;

/// <summary>
/// Abstraction over executing a staged host binary in an isolated <c>DOTRACK_HOME</c> directory for precheck.
/// </summary>
public interface IUpdatePrecheckProcessRunner
{
    /// <summary>
    /// Runs <paramref name="fileName"/> with <paramref name="arguments"/> and optional environment overrides,
    /// returning its exit code and captured stdout/stderr streams.
    /// </summary>
    Task<UpdatePrecheckProcessResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environmentOverrides = null,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default <see cref="IUpdatePrecheckProcessRunner"/> backed by <see cref="Process"/>.
/// </summary>
public sealed class SystemUpdatePrecheckProcessRunner : IUpdatePrecheckProcessRunner
{
    /// <inheritdoc />
    public async Task<UpdatePrecheckProcessResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        IReadOnlyDictionary<string, string>? environmentOverrides = null,
        string? workingDirectory = null,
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

        if (!string.IsNullOrWhiteSpace(workingDirectory))
        {
            startInfo.WorkingDirectory = workingDirectory;
        }

        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        if (environmentOverrides is not null)
        {
            foreach (var (key, value) in environmentOverrides)
            {
                startInfo.Environment[key] = value;
            }
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                return new UpdatePrecheckProcessResult(1, string.Empty, $"Failed to start '{fileName}'.");
            }
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            return new UpdatePrecheckProcessResult(127, string.Empty, $"Executable '{fileName}' not found: {ex.Message}");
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
        return new UpdatePrecheckProcessResult(process.ExitCode, stdout, stderr);
    }
}

/// <summary>
/// Resolves update versions from GitHub Releases or custom HTTP(S) sources, downloads and strictly verifies
/// bundle archives against <c>checksums.txt</c>, safely extracts payloads without path traversal, and runs
/// isolated <c>DOTRACK_HOME</c> prechecks on staged host binaries.
/// </summary>
public interface IMirrorBundleUpdateManager
{
    /// <summary>
    /// Probes the configured update source for the requested version and target platform without modifying local files.
    /// </summary>
    Task<MirrorUpdateCheckResult> CheckForUpdateAsync(
        MirrorUpdateCheckRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Downloads (or resolves a local offline archive), enforces SHA-256 verification, safely extracts into a
    /// staging directory, and executes isolated precheck on the staged host binary.
    /// </summary>
    Task<MirrorStagedBundleResult> StageAndVerifyAsync(
        MirrorBundleStageRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default implementation of <see cref="IMirrorBundleUpdateManager"/>.
/// </summary>
public sealed partial class MirrorBundleUpdateManager : IMirrorBundleUpdateManager
{
    private static readonly HashSet<string> SupportedRids = new(StringComparer.Ordinal)
    {
        "win-x64",
        "win-arm64",
        "linux-x64",
        "linux-arm64",
        "osx-arm64",
        "osx-x64",
    };

    private static readonly Regex ArchiveVersionPattern = CreateArchiveVersionRegex();
    private static readonly Regex NupkgVersionPattern = CreateNupkgVersionRegex();
    private static readonly Regex WindowsDrivePrefixPattern = CreateWindowsDrivePrefixRegex();

    private readonly HttpClient _httpClient;
    private readonly IUpdatePrecheckProcessRunner _precheckRunner;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorBundleUpdateManager"/> class.
    /// </summary>
    public MirrorBundleUpdateManager(
        HttpClient httpClient,
        IUpdatePrecheckProcessRunner? precheckRunner = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
        _precheckRunner = precheckRunner ?? new SystemUpdatePrecheckProcessRunner();
    }

    /// <inheritdoc />
    public async Task<MirrorUpdateCheckResult> CheckForUpdateAsync(
        MirrorUpdateCheckRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var rid = ResolveRid(request.RidOverride);
        var resolved = await ResolveOnlineReleaseAsync(
            request.Version,
            request.Source,
            request.Repo,
            request.GitHubApiBaseUrl,
            request.GitHubWebBaseUrl,
            rid,
            request.AllowInsecureHttp,
            cancellationToken).ConfigureAwait(false);

        var updateAvailable = IsUpdateAvailable(request.CurrentVersion, resolved.Version);
        return new MirrorUpdateCheckResult(
            CurrentVersion: NormalizeOptionalVersion(request.CurrentVersion),
            LatestVersion: resolved.Version,
            UpdateAvailable: updateAvailable,
            Rid: rid,
            AssetName: resolved.AssetName,
            ExpectedSha256: resolved.ExpectedSha256,
            SourceKind: resolved.SourceKind.ToWireName(),
            ResolvedSourceUrl: resolved.AssetUrl,
            ChecksumsUrl: resolved.ChecksumsUrl,
            ReleaseTag: resolved.ReleaseTag,
            Warnings: resolved.Warnings);
    }

    /// <inheritdoc />
    public async Task<MirrorStagedBundleResult> StageAndVerifyAsync(
        MirrorBundleStageRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.StagingRootDirectory);

        var rid = ResolveRid(request.RidOverride);
        Directory.CreateDirectory(request.StagingRootDirectory);
        var stagingDir = Path.Combine(
            Path.GetFullPath(request.StagingRootDirectory),
            $"stage-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);

        try
        {
            if (!string.IsNullOrWhiteSpace(request.ArchivePath))
            {
                return await StageLocalArchiveAsync(request, rid, stagingDir, cancellationToken).ConfigureAwait(false);
            }

            return await StageOnlineArchiveAsync(request, rid, stagingDir, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            TryDeleteDirectory(stagingDir);
            throw;
        }
    }

    /// <summary>
    /// Resolves and validates a target runtime identifier (for example <c>linux-x64</c>, <c>win-x64</c>, or <c>osx-arm64</c>).
    /// </summary>
    public static string ResolveRid(string? ridOverride = null)
    {
        if (string.IsNullOrWhiteSpace(ridOverride))
        {
            var os = OperatingSystem.IsWindows()
                ? "win"
                : OperatingSystem.IsMacOS()
                    ? "osx"
                    : OperatingSystem.IsLinux()
                        ? "linux"
                        : throw new MirrorUpdateException(
                            MirrorErrorCodes.UnsupportedPlatform,
                            $"Unsupported operating system '{RuntimeInformation.OSDescription}'.");

            var arch = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 => "x64",
                Architecture.Arm64 => "arm64",
                var other => throw new MirrorUpdateException(
                    MirrorErrorCodes.UnsupportedPlatform,
                    $"Unsupported CPU architecture '{other}'."),
            };

            var detected = $"{os}-{arch}";
            if (!SupportedRids.Contains(detected))
            {
                throw new MirrorUpdateException(
                    MirrorErrorCodes.UnsupportedPlatform,
                    $"Unsupported runtime identifier '{detected}'.");
            }

            return detected;
        }

        var normalized = ridOverride.Trim().ToLowerInvariant();
        normalized = normalized switch
        {
            "windows-amd64" or "windows-x64" or "win-amd64" => "win-x64",
            "windows-arm64" => "win-arm64",
            "linux-amd64" => "linux-x64",
            "darwin-arm64" or "macos-arm64" => "osx-arm64",
            "darwin-x64" or "darwin-amd64" or "macos-x64" or "macos-amd64" or "osx-amd64" => "osx-x64",
            _ => normalized,
        };

        if (!SupportedRids.Contains(normalized))
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.UnsupportedPlatform,
                $"Unsupported runtime identifier '{ridOverride}'. Supported RIDs: {string.Join(", ", SupportedRids.Order(StringComparer.Ordinal))}.");
        }

        return normalized;
    }

    /// <summary>
    /// Returns the canonical archive filename for a bundle version and target RID.
    /// </summary>
    public static string GetAssetFileName(string version, string rid)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ArgumentException.ThrowIfNullOrWhiteSpace(rid);

        var extension = rid.StartsWith("win-", StringComparison.Ordinal) ? ".zip" : ".tar.gz";
        return $"{MirrorUpdateConstants.ArchivePrefix}{version}-{rid}{extension}";
    }

    /// <summary>
    /// Detects the archive format from a filename or path.
    /// </summary>
    public static MirrorUpdateArchiveKind DetectArchiveKind(string archivePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);

        if (archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
            archivePath.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
        {
            return MirrorUpdateArchiveKind.TarGz;
        }

        if (archivePath.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase))
        {
            return MirrorUpdateArchiveKind.Nupkg;
        }

        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return MirrorUpdateArchiveKind.Zip;
        }

        throw new MirrorUpdateException(
            MirrorErrorCodes.ArchiveInvalid,
            $"Unsupported update archive format for '{archivePath}'. Expected .zip, .tar.gz, .tgz, or .nupkg.");
    }

    /// <summary>
    /// Parses a <c>latest.json</c> payload (<c>{"version":"..."}</c>) and returns the normalized SemVer string.
    /// </summary>
    public static string ParseLatestVersionManifest(string json, string sourceUrl)
    {
        ArgumentNullException.ThrowIfNull(json);

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("version", out var versionProp) ||
                versionProp.ValueKind != JsonValueKind.String)
            {
                throw new MirrorUpdateException(
                    MirrorErrorCodes.UpdateSourceInvalid,
                    $"Invalid latest manifest at '{sourceUrl}': expected JSON object with string property 'version'. Pass --version explicitly to bypass latest resolution.");
            }

            return NormalizeExplicitVersion(versionProp.GetString());
        }
        catch (JsonException ex)
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.UpdateSourceInvalid,
                $"Invalid JSON in latest manifest at '{sourceUrl}': {ex.Message}. Pass --version explicitly to bypass latest resolution.",
                innerException: ex);
        }
    }

    /// <summary>
    /// Safely extracts a <c>.zip</c>, <c>.nupkg</c>, or <c>.tar.gz</c> archive into <paramref name="destinationDirectory"/>,
    /// rejecting path traversal, rooted paths, drive prefixes, and link/special entries.
    /// </summary>
    public static void ExtractArchiveSafely(
        string archivePath,
        MirrorUpdateArchiveKind archiveKind,
        string destinationDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);

        Directory.CreateDirectory(destinationDirectory);
        var fullRoot = Path.GetFullPath(destinationDirectory);
        var fullRootWithSeparator = EnsureTrailingSeparator(fullRoot);

        switch (archiveKind)
        {
            case MirrorUpdateArchiveKind.Zip:
            case MirrorUpdateArchiveKind.Nupkg:
                ExtractZipSafely(archivePath, fullRoot, fullRootWithSeparator);
                break;

            case MirrorUpdateArchiveKind.TarGz:
                ExtractTarGzSafely(archivePath, fullRoot, fullRootWithSeparator);
                break;

            default:
                throw new MirrorUpdateException(
                    MirrorErrorCodes.ArchiveInvalid,
                    $"Unsupported archive kind '{archiveKind}'.");
        }
    }

    private async Task<MirrorStagedBundleResult> StageLocalArchiveAsync(
        MirrorBundleStageRequest request,
        string rid,
        string stagingDir,
        CancellationToken cancellationToken)
    {
        var fullArchivePath = Path.GetFullPath(request.ArchivePath!);
        if (!File.Exists(fullArchivePath))
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.FileNotFound,
                $"Local update archive '{fullArchivePath}' was not found.");
        }

        var archiveKind = DetectArchiveKind(fullArchivePath);
        var assetName = Path.GetFileName(fullArchivePath);
        var version = ResolveLocalArchiveVersion(request.Version, assetName, archiveKind);

        var actualSha = await RelayChecksumParser
            .ComputeFileSha256HexAsync(fullArchivePath, cancellationToken)
            .ConfigureAwait(false);

        var shaVerified = false;
        if (!string.IsNullOrWhiteSpace(request.ExpectedSha256))
        {
            var expectedSha = request.ExpectedSha256.Trim().ToLowerInvariant();
            if (!RelayChecksumParser.FixedTimeEqualsHex(expectedSha, actualSha))
            {
                throw new MirrorUpdateException(
                    MirrorErrorCodes.ChecksumMismatch,
                    $"SHA-256 verification failed for local archive '{assetName}'. Expected {expectedSha}, got {actualSha}.");
            }

            shaVerified = true;
        }

        var extractDir = Path.Combine(stagingDir, "extracted");
        ExtractArchiveSafely(fullArchivePath, archiveKind, extractDir);

        if (archiveKind == MirrorUpdateArchiveKind.Nupkg)
        {
            return new MirrorStagedBundleResult(
                Version: version,
                Rid: rid,
                SourceKind: MirrorUpdateSourceKind.LocalArchive,
                ArchiveKind: archiveKind,
                ArchivePath: fullArchivePath,
                AssetName: assetName,
                Sha256: actualSha,
                Sha256Verified: shaVerified,
                SourceUrl: null,
                ChecksumsUrl: null,
                StagingDirectory: stagingDir,
                ExtractedDirectory: extractDir,
                HostBinaryPath: null,
                PrecheckHostVersion: null,
                PrecheckPluginVersion: null,
                PrecheckPassed: false,
                PrecheckWarnings: ["Host binary precheck skipped for .nupkg plugin package."]);
        }

        var (bundleRoot, hostBinaryPath) = LocateExtractedBundle(extractDir, rid);
        EnsureUnixExecutableIfNeeded(hostBinaryPath);

        string? precheckHostVersion = null;
        string? precheckPluginVersion = null;
        var precheckPassed = false;
        var warnings = new List<string>();

        if (!request.SkipPrecheck)
        {
            var precheck = await RunIsolatedPrecheckAsync(
                hostBinaryPath,
                bundleRoot,
                stagingDir,
                version,
                cancellationToken).ConfigureAwait(false);

            precheckHostVersion = precheck.HostVersion;
            precheckPluginVersion = precheck.PluginVersion;
            precheckPassed = true;
            warnings.AddRange(precheck.Warnings);
        }

        return new MirrorStagedBundleResult(
            Version: version,
            Rid: rid,
            SourceKind: MirrorUpdateSourceKind.LocalArchive,
            ArchiveKind: archiveKind,
            ArchivePath: fullArchivePath,
            AssetName: assetName,
            Sha256: actualSha,
            Sha256Verified: shaVerified,
            SourceUrl: null,
            ChecksumsUrl: null,
            StagingDirectory: stagingDir,
            ExtractedDirectory: bundleRoot,
            HostBinaryPath: hostBinaryPath,
            PrecheckHostVersion: precheckHostVersion,
            PrecheckPluginVersion: precheckPluginVersion,
            PrecheckPassed: precheckPassed,
            PrecheckWarnings: warnings);
    }

    private async Task<MirrorStagedBundleResult> StageOnlineArchiveAsync(
        MirrorBundleStageRequest request,
        string rid,
        string stagingDir,
        CancellationToken cancellationToken)
    {
        var resolved = await ResolveOnlineReleaseAsync(
            request.Version,
            request.Source,
            request.Repo,
            request.GitHubApiBaseUrl,
            request.GitHubWebBaseUrl,
            rid,
            request.AllowInsecureHttp,
            cancellationToken).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(resolved.ExpectedSha256))
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.ChecksumNotFound,
                $"Asset '{resolved.AssetName}' was not listed in checksums manifest at '{resolved.ChecksumsUrl}'.");
        }

        var archiveKind = DetectArchiveKind(resolved.AssetName);
        var downloadPath = Path.Combine(stagingDir, resolved.AssetName);
        var tempDownloadPath = downloadPath + ".tmp";

        try
        {
            await DownloadFileAsync(resolved.AssetUrl, tempDownloadPath, cancellationToken).ConfigureAwait(false);

            var actualSha = await RelayChecksumParser
                .ComputeFileSha256HexAsync(tempDownloadPath, cancellationToken)
                .ConfigureAwait(false);

            if (!RelayChecksumParser.FixedTimeEqualsHex(resolved.ExpectedSha256, actualSha))
            {
                throw new MirrorUpdateException(
                    MirrorErrorCodes.ChecksumMismatch,
                    $"SHA-256 verification failed for '{resolved.AssetName}'. Expected {resolved.ExpectedSha256}, got {actualSha}. Temporary file removed.");
            }

            if (!string.IsNullOrWhiteSpace(request.ExpectedSha256))
            {
                var callerExpected = request.ExpectedSha256.Trim().ToLowerInvariant();
                if (!RelayChecksumParser.FixedTimeEqualsHex(callerExpected, actualSha))
                {
                    throw new MirrorUpdateException(
                        MirrorErrorCodes.ChecksumMismatch,
                        $"SHA-256 verification failed against --sha256 for '{resolved.AssetName}'. Expected {callerExpected}, got {actualSha}.");
                }
            }

            File.Move(tempDownloadPath, downloadPath, overwrite: true);

            var extractDir = Path.Combine(stagingDir, "extracted");
            ExtractArchiveSafely(downloadPath, archiveKind, extractDir);

            var (bundleRoot, hostBinaryPath) = LocateExtractedBundle(extractDir, rid);
            EnsureUnixExecutableIfNeeded(hostBinaryPath);

            var warnings = new List<string>(resolved.Warnings);
            string? precheckHostVersion = null;
            string? precheckPluginVersion = null;
            var precheckPassed = false;

            if (!request.SkipPrecheck)
            {
                var precheck = await RunIsolatedPrecheckAsync(
                    hostBinaryPath,
                    bundleRoot,
                    stagingDir,
                    resolved.Version,
                    cancellationToken).ConfigureAwait(false);

                precheckHostVersion = precheck.HostVersion;
                precheckPluginVersion = precheck.PluginVersion;
                precheckPassed = true;
                warnings.AddRange(precheck.Warnings);
            }

            return new MirrorStagedBundleResult(
                Version: resolved.Version,
                Rid: rid,
                SourceKind: resolved.SourceKind,
                ArchiveKind: archiveKind,
                ArchivePath: downloadPath,
                AssetName: resolved.AssetName,
                Sha256: actualSha,
                Sha256Verified: true,
                SourceUrl: resolved.AssetUrl,
                ChecksumsUrl: resolved.ChecksumsUrl,
                StagingDirectory: stagingDir,
                ExtractedDirectory: bundleRoot,
                HostBinaryPath: hostBinaryPath,
                PrecheckHostVersion: precheckHostVersion,
                PrecheckPluginVersion: precheckPluginVersion,
                PrecheckPassed: precheckPassed,
                PrecheckWarnings: warnings);
        }
        finally
        {
            TryDeleteFile(tempDownloadPath);
        }
    }

    private async Task<ResolvedRelease> ResolveOnlineReleaseAsync(
        string? rawVersion,
        string? rawSource,
        string? rawRepo,
        string? gitHubApiBaseUrlOverride,
        string? gitHubWebBaseUrlOverride,
        string rid,
        bool allowInsecureHttp,
        CancellationToken cancellationToken)
    {
        var isLatest = string.IsNullOrWhiteSpace(rawVersion) ||
                       string.Equals(rawVersion.Trim(), MirrorUpdateConstants.LatestVersionKeyword, StringComparison.OrdinalIgnoreCase);

        var isGitHub = string.IsNullOrWhiteSpace(rawSource) ||
                       string.Equals(rawSource.Trim(), MirrorUpdateConstants.GitHubSourceKeyword, StringComparison.OrdinalIgnoreCase);

        if (isGitHub)
        {
            var repo = NormalizeGitHubRepo(rawRepo);
            var apiBaseUrl = NormalizeSourceUrl(
                string.IsNullOrWhiteSpace(gitHubApiBaseUrlOverride)
                    ? MirrorUpdateConstants.DefaultGitHubApiBaseUrl
                    : gitHubApiBaseUrlOverride,
                allowInsecureHttp);
            var webBaseUrl = NormalizeSourceUrl(
                string.IsNullOrWhiteSpace(gitHubWebBaseUrlOverride)
                    ? MirrorUpdateConstants.DefaultGitHubWebBaseUrl
                    : gitHubWebBaseUrlOverride,
                allowInsecureHttp);

            var warnings = new List<string>();
            string version;
            if (isLatest)
            {
                (version, var latestWarning) = await ResolveGitHubLatestVersionAsync(
                    repo,
                    apiBaseUrl,
                    webBaseUrl,
                    cancellationToken).ConfigureAwait(false);
                if (latestWarning is not null)
                {
                    warnings.Add(latestWarning);
                }
            }
            else
            {
                version = NormalizeExplicitVersion(rawVersion);
            }

            var tag = $"{MirrorUpdateConstants.DefaultReleaseTagPrefix}{version}";
            var releaseBaseUrl = $"{webBaseUrl}/{repo}/releases/download/{tag}";
            var assetName = GetAssetFileName(version, rid);
            var checksumsUrl = $"{releaseBaseUrl}/{MirrorUpdateConstants.ChecksumsFileName}";
            var assetUrl = $"{releaseBaseUrl}/{assetName}";

            var checksums = await DownloadAndParseChecksumsAsync(checksumsUrl, cancellationToken).ConfigureAwait(false);
            if (!checksums.TryGetValue(assetName, out var expectedSha))
            {
                throw new MirrorUpdateException(
                    MirrorErrorCodes.ChecksumNotFound,
                    $"Asset '{assetName}' was not listed in checksums manifest at '{checksumsUrl}'.");
            }

            return new ResolvedRelease(
                SourceKind: MirrorUpdateSourceKind.GitHub,
                Version: version,
                ReleaseTag: tag,
                AssetName: assetName,
                AssetUrl: assetUrl,
                ChecksumsUrl: checksumsUrl,
                ExpectedSha256: expectedSha,
                Warnings: warnings);
        }

        var customBaseUrl = NormalizeSourceUrl(rawSource!, allowInsecureHttp);
        return await ResolveCustomSourceAsync(customBaseUrl, rawVersion, isLatest, rid, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<(string Version, string? Warning)> ResolveGitHubLatestVersionAsync(
        string repo,
        string apiBaseUrl,
        string webBaseUrl,
        CancellationToken cancellationToken)
    {
        var apiUrl = $"{apiBaseUrl}/repos/{repo}/releases?per_page=30";
        using var apiRequest = CreateGetRequest(apiUrl, accept: "application/vnd.github+json");
        HttpResponseMessage apiResponse;
        try
        {
            apiResponse = await _httpClient
                .SendAsync(apiRequest, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.DownloadFailed,
                $"Network error querying GitHub Releases API '{apiUrl}': {ex.Message}",
                isTransportError: true,
                innerException: ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.DownloadFailed,
                $"Timed out querying GitHub Releases API '{apiUrl}'.",
                isTransportError: true,
                innerException: ex);
        }

        using (apiResponse)
        {
            if (apiResponse.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                var fallbackVersion = await ResolveGitHubLatestViaRedirectAsync(repo, webBaseUrl, cancellationToken)
                    .ConfigureAwait(false);
                var warning = $"GitHub API returned HTTP {(int)apiResponse.StatusCode}; fell back to /releases/latest redirect verification.";
                return (fallbackVersion, warning);
            }

            if (!apiResponse.IsSuccessStatusCode)
            {
                throw new MirrorUpdateException(
                    MirrorErrorCodes.DownloadFailed,
                    $"Failed to query GitHub Releases API '{apiUrl}': HTTP {(int)apiResponse.StatusCode} {apiResponse.ReasonPhrase}.",
                    isTransportError: true);
            }

            var json = await apiResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var best = ParseHighestGitHubReleaseVersion(json);
            if (best is null)
            {
                throw new MirrorUpdateException(
                    MirrorErrorCodes.UpdateSourceInvalid,
                    $"No stable release matching tag prefix '{MirrorUpdateConstants.DefaultReleaseTagPrefix}*' was found at '{apiUrl}'. Pass --version explicitly.");
            }

            return (best.ToCoreString(), null);
        }
    }

    private async Task<string> ResolveGitHubLatestViaRedirectAsync(
        string repo,
        string webBaseUrl,
        CancellationToken cancellationToken)
    {
        var latestUrl = $"{webBaseUrl}/{repo}/releases/latest";
        using var request = CreateGetRequest(latestUrl);
        HttpResponseMessage response;
        try
        {
            response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.DownloadFailed,
                $"Network error querying '{latestUrl}': {ex.Message}",
                isTransportError: true,
                innerException: ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.DownloadFailed,
                $"Timed out querying '{latestUrl}'.",
                isTransportError: true,
                innerException: ex);
        }

        using (response)
        {
            Uri? candidateUri = null;
            if ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is { } location)
            {
                candidateUri = location.IsAbsoluteUri ? location : new Uri(new Uri(latestUrl), location);
            }
            else if (response.IsSuccessStatusCode)
            {
                candidateUri = response.RequestMessage?.RequestUri;
            }
            else
            {
                throw new MirrorUpdateException(
                    MirrorErrorCodes.DownloadFailed,
                    $"GitHub Releases API was rate-limited and fallback '{latestUrl}' failed with HTTP {(int)response.StatusCode} {response.ReasonPhrase}.",
                    isTransportError: true);
            }

            var finalUrl = candidateUri?.ToString() ?? string.Empty;
            const string tagMarker = "/releases/tag/";
            var markerIndex = finalUrl.IndexOf(tagMarker, StringComparison.OrdinalIgnoreCase);
            if (markerIndex < 0)
            {
                throw new MirrorUpdateException(
                    MirrorErrorCodes.UpdateSourceInvalid,
                    $"Fallback redirect from '{latestUrl}' resolved to '{finalUrl}', which does not reference a release tag with prefix '{MirrorUpdateConstants.DefaultReleaseTagPrefix}'. Pass --version explicitly.");
            }

            var rawTag = finalUrl[(markerIndex + tagMarker.Length)..];
            var queryOrFragment = rawTag.IndexOfAny(['?', '#', '/']);
            if (queryOrFragment >= 0)
            {
                rawTag = rawTag[..queryOrFragment];
            }

            rawTag = Uri.UnescapeDataString(rawTag);
            if (!rawTag.StartsWith(MirrorUpdateConstants.DefaultReleaseTagPrefix, StringComparison.Ordinal))
            {
                throw new MirrorUpdateException(
                    MirrorErrorCodes.UpdateSourceInvalid,
                    $"GitHub '/releases/latest' redirected to tag '{rawTag}', which does not match required prefix '{MirrorUpdateConstants.DefaultReleaseTagPrefix}'. Pass --version explicitly.");
            }

            var versionPart = rawTag[MirrorUpdateConstants.DefaultReleaseTagPrefix.Length..];
            if (!MirrorSemVer.TryParse(versionPart, out var semVer) || semVer!.IsPrerelease)
            {
                throw new MirrorUpdateException(
                    MirrorErrorCodes.UpdateSourceInvalid,
                    $"GitHub '/releases/latest' redirected to tag '{rawTag}' with invalid or prerelease version '{versionPart}'. Pass --version explicitly.");
            }

            return semVer.ToCoreString();
        }
    }

    private static MirrorSemVer? ParseHighestGitHubReleaseVersion(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                throw new MirrorUpdateException(
                    MirrorErrorCodes.UpdateSourceInvalid,
                    "GitHub Releases API returned an unexpected JSON payload (expected array).");
            }

            MirrorSemVer? highest = null;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var isDraft = item.TryGetProperty("draft", out var draftProp) &&
                              draftProp.ValueKind == JsonValueKind.True;
                var isPrerelease = item.TryGetProperty("prerelease", out var preProp) &&
                                   preProp.ValueKind == JsonValueKind.True;
                if (isDraft || isPrerelease)
                {
                    continue;
                }

                if (!item.TryGetProperty("tag_name", out var tagProp) || tagProp.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var tag = tagProp.GetString();
                if (string.IsNullOrWhiteSpace(tag) ||
                    !tag.StartsWith(MirrorUpdateConstants.DefaultReleaseTagPrefix, StringComparison.Ordinal))
                {
                    continue;
                }

                var versionPart = tag[MirrorUpdateConstants.DefaultReleaseTagPrefix.Length..];
                if (!MirrorSemVer.TryParse(versionPart, out var semVer) || semVer!.IsPrerelease)
                {
                    continue;
                }

                if (highest is null || semVer.CompareTo(highest) > 0)
                {
                    highest = semVer;
                }
            }

            return highest;
        }
        catch (JsonException ex)
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.UpdateSourceInvalid,
                $"Failed to parse GitHub Releases API response: {ex.Message}",
                innerException: ex);
        }
    }

    private async Task<ResolvedRelease> ResolveCustomSourceAsync(
        string baseUrl,
        string? rawVersion,
        bool isLatest,
        string rid,
        CancellationToken cancellationToken)
    {
        if (isLatest)
        {
            var latestJsonUrl = $"{baseUrl}/{MirrorUpdateConstants.LatestManifestFileName}";
            var latestJsonText = await TryDownloadTextAllowNotFoundAsync(latestJsonUrl, cancellationToken)
                .ConfigureAwait(false);

            if (latestJsonText is not null)
            {
                var versionFromManifest = ParseLatestVersionManifest(latestJsonText, latestJsonUrl);
                return await ResolveCustomExplicitVersionAsync(baseUrl, versionFromManifest, rid, cancellationToken)
                    .ConfigureAwait(false);
            }

            var flatChecksumsUrl = $"{baseUrl}/{MirrorUpdateConstants.ChecksumsFileName}";
            var flatManifestText = await TryDownloadTextAllowNotFoundAsync(flatChecksumsUrl, cancellationToken)
                .ConfigureAwait(false);

            if (flatManifestText is null)
            {
                throw new MirrorUpdateException(
                    MirrorErrorCodes.UpdateSourceInvalid,
                    $"Could not resolve latest version from custom source '{baseUrl}': neither '{MirrorUpdateConstants.LatestManifestFileName}' nor '{MirrorUpdateConstants.ChecksumsFileName}' was found. Specify --version explicitly.");
            }

            var checksums = ParseChecksumsOrThrow(flatManifestText, flatChecksumsUrl);
            var (highestVersion, assetName, expectedSha) = SelectHighestVersionForRid(checksums, rid);
            if (highestVersion is null || assetName is null || expectedSha is null)
            {
                throw new MirrorUpdateException(
                    MirrorErrorCodes.UpdateSourceInvalid,
                    $"Could not resolve latest version for RID '{rid}' from '{flatChecksumsUrl}'. Specify --version explicitly.");
            }

            return new ResolvedRelease(
                SourceKind: MirrorUpdateSourceKind.Custom,
                Version: highestVersion.ToCoreString(),
                ReleaseTag: null,
                AssetName: assetName,
                AssetUrl: $"{baseUrl}/{assetName}",
                ChecksumsUrl: flatChecksumsUrl,
                ExpectedSha256: expectedSha,
                Warnings: []);
        }

        var explicitVersion = NormalizeExplicitVersion(rawVersion);
        return await ResolveCustomExplicitVersionAsync(baseUrl, explicitVersion, rid, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<ResolvedRelease> ResolveCustomExplicitVersionAsync(
        string baseUrl,
        string version,
        string rid,
        CancellationToken cancellationToken)
    {
        var tag = $"{MirrorUpdateConstants.DefaultReleaseTagPrefix}{version}";
        var tagVersionedBaseUrl = $"{baseUrl}/{tag}";
        var tagVersionedChecksumsUrl = $"{tagVersionedBaseUrl}/{MirrorUpdateConstants.ChecksumsFileName}";
        var bareVersionedBaseUrl = $"{baseUrl}/{version}";
        var bareVersionedChecksumsUrl = $"{bareVersionedBaseUrl}/{MirrorUpdateConstants.ChecksumsFileName}";
        var assetName = GetAssetFileName(version, rid);

        var tagVersionedManifest = await TryDownloadTextAllowNotFoundAsync(tagVersionedChecksumsUrl, cancellationToken)
            .ConfigureAwait(false);

        string effectiveBaseUrl;
        string checksumsUrl;
        string manifestText;

        if (tagVersionedManifest is not null)
        {
            effectiveBaseUrl = tagVersionedBaseUrl;
            checksumsUrl = tagVersionedChecksumsUrl;
            manifestText = tagVersionedManifest;
        }
        else
        {
            var bareVersionedManifest = await TryDownloadTextAllowNotFoundAsync(bareVersionedChecksumsUrl, cancellationToken)
                .ConfigureAwait(false);

            if (bareVersionedManifest is not null)
            {
                effectiveBaseUrl = bareVersionedBaseUrl;
                checksumsUrl = bareVersionedChecksumsUrl;
                manifestText = bareVersionedManifest;
            }
            else
            {
                var flatChecksumsUrl = $"{baseUrl}/{MirrorUpdateConstants.ChecksumsFileName}";
                var flatManifest = await TryDownloadTextAllowNotFoundAsync(flatChecksumsUrl, cancellationToken)
                    .ConfigureAwait(false);

                if (flatManifest is null)
                {
                    throw new MirrorUpdateException(
                        MirrorErrorCodes.DownloadFailed,
                        $"Could not find checksums manifest for version '{version}' at '{tagVersionedChecksumsUrl}', '{bareVersionedChecksumsUrl}', or '{flatChecksumsUrl}'.",
                        isTransportError: true);
                }

                effectiveBaseUrl = baseUrl;
                checksumsUrl = flatChecksumsUrl;
                manifestText = flatManifest;
            }
        }

        var checksums = ParseChecksumsOrThrow(manifestText, checksumsUrl);
        if (!checksums.TryGetValue(assetName, out var expectedSha))
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.ChecksumNotFound,
                $"Asset '{assetName}' was not listed in checksums manifest at '{checksumsUrl}'.");
        }

        return new ResolvedRelease(
            SourceKind: MirrorUpdateSourceKind.Custom,
            Version: version,
            ReleaseTag: string.Equals(effectiveBaseUrl, tagVersionedBaseUrl, StringComparison.Ordinal) ? tag : null,
            AssetName: assetName,
            AssetUrl: $"{effectiveBaseUrl}/{assetName}",
            ChecksumsUrl: checksumsUrl,
            ExpectedSha256: expectedSha,
            Warnings: []);
    }

    private static (MirrorSemVer? Version, string? AssetName, string? Sha256) SelectHighestVersionForRid(
        IReadOnlyDictionary<string, string> checksums,
        string rid)
    {
        var extension = rid.StartsWith("win-", StringComparison.Ordinal) ? ".zip" : ".tar.gz";
        var suffix = $"-{rid}{extension}";

        MirrorSemVer? bestVersion = null;
        string? bestAsset = null;
        string? bestSha = null;

        foreach (var (fileName, sha) in checksums)
        {
            if (!fileName.StartsWith(MirrorUpdateConstants.ArchivePrefix, StringComparison.Ordinal) ||
                !fileName.EndsWith(suffix, StringComparison.Ordinal))
            {
                continue;
            }

            var versionPart = fileName[MirrorUpdateConstants.ArchivePrefix.Length..^suffix.Length];
            if (!MirrorSemVer.TryParse(versionPart, out var semVer) || semVer!.IsPrerelease)
            {
                continue;
            }

            if (bestVersion is null || semVer.CompareTo(bestVersion) > 0)
            {
                bestVersion = semVer;
                bestAsset = fileName;
                bestSha = sha;
            }
        }

        return (bestVersion, bestAsset, bestSha);
    }

    private async Task<PrecheckOutcome> RunIsolatedPrecheckAsync(
        string hostBinaryPath,
        string workingDirectory,
        string stagingDir,
        string expectedPluginVersion,
        CancellationToken cancellationToken)
    {
        var precheckHome = Path.Combine(stagingDir, $"precheck-home-{Guid.NewGuid():N}");
        Directory.CreateDirectory(precheckHome);

        try
        {
            var envOverrides = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["DOTRACK_HOME"] = precheckHome,
            };

            var versionResult = await _precheckRunner
                .RunAsync(hostBinaryPath, ["--version"], envOverrides, workingDirectory, cancellationToken)
                .ConfigureAwait(false);

            if (versionResult.ExitCode != 0)
            {
                throw new MirrorUpdateException(
                    MirrorErrorCodes.UpdatePrecheckFailed,
                    $"Staged host binary '--version' precheck failed with exit code {versionResult.ExitCode}: {SummarizeOutput(versionResult.StandardError, versionResult.StandardOutput)}");
            }

            var hostVersion = ExtractHostVersion(versionResult.StandardOutput);
            if (string.IsNullOrWhiteSpace(hostVersion))
            {
                hostVersion = ExtractHostVersion(versionResult.StandardError);
            }

            if (string.IsNullOrWhiteSpace(hostVersion))
            {
                throw new MirrorUpdateException(
                    MirrorErrorCodes.UpdatePrecheckFailed,
                    "Staged host binary '--version' exited with code 0 but produced empty output.");
            }

            var pluginListResult = await _precheckRunner
                .RunAsync(hostBinaryPath, ["plugin", "list", "--output", "json"], envOverrides, workingDirectory, cancellationToken)
                .ConfigureAwait(false);

            if (pluginListResult.ExitCode != 0)
            {
                throw new MirrorUpdateException(
                    MirrorErrorCodes.UpdatePrecheckFailed,
                    $"Staged host binary 'plugin list --output json' precheck failed with exit code {pluginListResult.ExitCode}: {SummarizeOutput(pluginListResult.StandardError, pluginListResult.StandardOutput)}");
            }

            var (pluginVersion, warnings) = VerifyPluginListOutput(pluginListResult.StandardOutput, expectedPluginVersion);
            return new PrecheckOutcome(hostVersion, pluginVersion, warnings);
        }
        finally
        {
            TryDeleteDirectory(precheckHome);
        }
    }

    private static (string PluginVersion, IReadOnlyList<string> Warnings) VerifyPluginListOutput(
        string stdout,
        string expectedPluginVersion)
    {
        if (string.IsNullOrWhiteSpace(stdout))
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.UpdatePrecheckFailed,
                "Staged host binary 'plugin list --output json' produced empty output.");
        }

        var trimmed = stdout.Trim();
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var items = FindPluginArray(doc.RootElement);
                if (items is null)
                {
                    throw new MirrorUpdateException(
                        MirrorErrorCodes.UpdatePrecheckFailed,
                        "Staged host binary 'plugin list --output json' returned JSON without a recognizable plugin array.");
                }

                foreach (var entry in items.Value.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var id = GetFirstStringProperty(entry, "id", "packageId", "name");
                    if (!string.Equals(id, MirrorUpdateConstants.PluginPackageId, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var actualVersion = GetFirstStringProperty(entry, "version");
                    var status = GetFirstStringProperty(entry, "status", "state", "health");
                    var isDisabled = TryGetPropertyIgnoreCase(entry, "enabled", out var enabledProp) &&
                                     enabledProp.ValueKind == JsonValueKind.False;
                    var isDegraded = (TryGetPropertyIgnoreCase(entry, "degraded", out var degProp) && degProp.ValueKind == JsonValueKind.True) ||
                                     isDisabled ||
                                     string.Equals(status, "degraded", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(status, "disabled", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(status, "failed", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(status, "error", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(status, "incompatible", StringComparison.OrdinalIgnoreCase);

                    if (isDegraded)
                    {
                        throw new MirrorUpdateException(
                            MirrorErrorCodes.UpdatePrecheckFailed,
                            $"Staged plugin '{MirrorUpdateConstants.PluginPackageId}' reported unhealthy status '{status ?? "degraded"}' during isolated precheck.");
                    }

                    if (!VersionsMatch(actualVersion, expectedPluginVersion))
                    {
                        throw new MirrorUpdateException(
                            MirrorErrorCodes.UpdatePrecheckFailed,
                            $"Staged plugin '{MirrorUpdateConstants.PluginPackageId}' reported version '{actualVersion ?? "(none)"}', expected '{expectedPluginVersion}'.");
                    }

                    return (NormalizeOptionalVersion(actualVersion) ?? expectedPluginVersion, []);
                }

                throw new MirrorUpdateException(
                    MirrorErrorCodes.UpdatePrecheckFailed,
                    $"Staged host binary did not list plugin '{MirrorUpdateConstants.PluginPackageId}' in isolated precheck.");
            }
            catch (JsonException)
            {
                // Fall through to plain-text compatibility check below.
            }
        }

        // Plain-text fallback when a host build does not emit JSON for `plugin list --output json`.
        var lines = trimmed.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var line in lines)
        {
            if (!line.Contains(MirrorUpdateConstants.PluginPackageId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (line.Contains("degraded", StringComparison.OrdinalIgnoreCase))
            {
                throw new MirrorUpdateException(
                    MirrorErrorCodes.UpdatePrecheckFailed,
                    $"Staged plugin '{MirrorUpdateConstants.PluginPackageId}' reported degraded status in text output: '{line}'.");
            }

            if (!line.Contains(expectedPluginVersion, StringComparison.OrdinalIgnoreCase))
            {
                throw new MirrorUpdateException(
                    MirrorErrorCodes.UpdatePrecheckFailed,
                    $"Staged plugin line '{line}' does not contain expected version '{expectedPluginVersion}'.");
            }

            return (expectedPluginVersion, ["Precheck parsed plain-text 'plugin list' fallback output because JSON was unavailable."]);
        }

        throw new MirrorUpdateException(
            MirrorErrorCodes.UpdatePrecheckFailed,
            $"Staged host binary 'plugin list' output did not include '{MirrorUpdateConstants.PluginPackageId}' version '{expectedPluginVersion}'.");
    }

    private static JsonElement? FindPluginArray(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            return root;
        }

        if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (var name in new[] { "plugins", "items", "results", "data" })
            {
                if (TryGetPropertyIgnoreCase(root, name, out var prop) && prop.ValueKind == JsonValueKind.Array)
                {
                    return prop;
                }
            }
        }

        return null;
    }

    private static string? GetFirstStringProperty(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (TryGetPropertyIgnoreCase(obj, name, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                var value = prop.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value.Trim();
                }
            }
        }

        return null;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (var property in obj.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static void ExtractZipSafely(string archivePath, string fullRoot, string fullRootWithSeparator)
    {
        try
        {
            using var zip = ZipFile.OpenRead(archivePath);
            foreach (var entry in zip.Entries)
            {
                var rawName = entry.FullName;
                if (IsZipSymlink(entry))
                {
                    throw new MirrorUpdateException(
                        MirrorErrorCodes.ArchiveInvalid,
                        $"Archive entry '{rawName}' is a symbolic link, which is forbidden.");
                }

                var isDirectory = rawName.EndsWith('/') || rawName.EndsWith('\\');
                var normalizedRelative = ValidateAndNormalizeEntryPath(rawName, allowEmptyRoot: isDirectory);
                if (normalizedRelative is null)
                {
                    continue;
                }

                var destinationPath = ResolveSafeDestinationPath(fullRoot, fullRootWithSeparator, normalizedRelative, rawName);
                if (isDirectory)
                {
                    Directory.CreateDirectory(destinationPath);
                    continue;
                }

                var parentDir = Path.GetDirectoryName(destinationPath);
                if (!string.IsNullOrEmpty(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }

                entry.ExtractToFile(destinationPath, overwrite: true);
            }
        }
        catch (MirrorUpdateException)
        {
            throw;
        }
        catch (InvalidDataException ex)
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.ArchiveInvalid,
                $"Invalid zip archive '{archivePath}': {ex.Message}",
                innerException: ex);
        }
    }

    private static void ExtractTarGzSafely(string archivePath, string fullRoot, string fullRootWithSeparator)
    {
        try
        {
            using var fileStream = File.OpenRead(archivePath);
            using var gzipStream = new GZipStream(fileStream, CompressionMode.Decompress);
            using var tarReader = new TarReader(gzipStream);

            TarEntry? entry;
            while ((entry = tarReader.GetNextEntry()) is not null)
            {
                if (entry.EntryType is TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes)
                {
                    continue;
                }

                var rawName = entry.Name;
                if (entry.EntryType is TarEntryType.SymbolicLink or TarEntryType.HardLink)
                {
                    throw new MirrorUpdateException(
                        MirrorErrorCodes.ArchiveInvalid,
                        $"Tar archive entry '{rawName}' is a link ({entry.EntryType}), which is forbidden.");
                }

                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.Directory))
                {
                    throw new MirrorUpdateException(
                        MirrorErrorCodes.ArchiveInvalid,
                        $"Tar archive entry '{rawName}' has unsupported entry type '{entry.EntryType}'.");
                }

                var isDirectory = entry.EntryType == TarEntryType.Directory;
                var normalizedRelative = ValidateAndNormalizeEntryPath(rawName, allowEmptyRoot: isDirectory);
                if (normalizedRelative is null)
                {
                    continue;
                }

                var destinationPath = ResolveSafeDestinationPath(fullRoot, fullRootWithSeparator, normalizedRelative, rawName);
                if (isDirectory)
                {
                    Directory.CreateDirectory(destinationPath);
                    continue;
                }

                var parentDir = Path.GetDirectoryName(destinationPath);
                if (!string.IsNullOrEmpty(parentDir))
                {
                    Directory.CreateDirectory(parentDir);
                }

                entry.ExtractToFile(destinationPath, overwrite: true);

                if (!OperatingSystem.IsWindows())
                {
                    // Strip setuid/setgid/sticky bits; preserve standard rwx permission bits.
                    var safeMode = entry.Mode & (
                        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                        UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
                        UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                    if (safeMode != UnixFileMode.None)
                    {
                        File.SetUnixFileMode(destinationPath, safeMode);
                    }
                }
            }
        }
        catch (MirrorUpdateException)
        {
            throw;
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.ArchiveInvalid,
                $"Invalid tar.gz archive '{archivePath}': {ex.Message}",
                innerException: ex);
        }
    }

    private static bool IsZipSymlink(ZipArchiveEntry entry)
    {
        var unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
        return unixMode == 0xA000;
    }

    private static string? ValidateAndNormalizeEntryPath(string rawName, bool allowEmptyRoot)
    {
        if (string.IsNullOrEmpty(rawName))
        {
            if (allowEmptyRoot)
            {
                return null;
            }

            throw new MirrorUpdateException(
                MirrorErrorCodes.ArchiveInvalid,
                "Archive contains an entry with an empty path.");
        }

        if (rawName.Contains('\0', StringComparison.Ordinal))
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.ArchiveInvalid,
                $"Archive entry '{rawName}' contains a null character.");
        }

        if (rawName.StartsWith('/') || rawName.StartsWith('\\'))
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.ArchiveInvalid,
                $"Archive entry '{rawName}' uses a rooted absolute path, which is forbidden.");
        }

        if (WindowsDrivePrefixPattern.IsMatch(rawName))
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.ArchiveInvalid,
                $"Archive entry '{rawName}' uses a drive-letter prefix, which is forbidden.");
        }

        var unified = rawName.Replace('\\', '/');
        var rawSegments = unified.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var cleanSegments = new List<string>(rawSegments.Length);

        foreach (var segment in rawSegments)
        {
            if (string.Equals(segment, ".", StringComparison.Ordinal))
            {
                continue;
            }

            if (string.Equals(segment, "..", StringComparison.Ordinal))
            {
                throw new MirrorUpdateException(
                    MirrorErrorCodes.ArchiveInvalid,
                    $"Archive entry '{rawName}' attempts path traversal via '..'.");
            }

            if (WindowsDrivePrefixPattern.IsMatch(segment))
            {
                throw new MirrorUpdateException(
                    MirrorErrorCodes.ArchiveInvalid,
                    $"Archive entry '{rawName}' contains a drive-letter segment, which is forbidden.");
            }

            cleanSegments.Add(segment);
        }

        if (cleanSegments.Count == 0)
        {
            if (allowEmptyRoot)
            {
                return null;
            }

            throw new MirrorUpdateException(
                MirrorErrorCodes.ArchiveInvalid,
                $"Archive entry '{rawName}' resolves to an empty relative file path.");
        }

        return Path.Combine(cleanSegments.ToArray());
    }

    private static string ResolveSafeDestinationPath(
        string fullRoot,
        string fullRootWithSeparator,
        string normalizedRelative,
        string rawName)
    {
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        var destinationPath = Path.GetFullPath(Path.Combine(fullRoot, normalizedRelative));
        if (!destinationPath.StartsWith(fullRootWithSeparator, comparison) &&
            !string.Equals(destinationPath, fullRoot, comparison))
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.ArchiveInvalid,
                $"Archive entry '{rawName}' escapes the extraction directory.");
        }

        return destinationPath;
    }

    private static (string BundleRoot, string HostBinaryPath) LocateExtractedBundle(string extractDir, string rid)
    {
        var binaryName = rid.StartsWith("win-", StringComparison.Ordinal) ? "dotrack.exe" : "dotrack";
        var directPath = Path.Combine(extractDir, binaryName);
        if (File.Exists(directPath))
        {
            return (extractDir, directPath);
        }

        var subDirs = Directory.GetDirectories(extractDir);
        if (subDirs.Length == 1)
        {
            var nestedPath = Path.Combine(subDirs[0], binaryName);
            if (File.Exists(nestedPath))
            {
                return (subDirs[0], nestedPath);
            }
        }

        foreach (var candidateDir in subDirs)
        {
            var candidateBinary = Path.Combine(candidateDir, binaryName);
            if (File.Exists(candidateBinary))
            {
                return (candidateDir, candidateBinary);
            }
        }

        throw new MirrorUpdateException(
            MirrorErrorCodes.ArchiveInvalid,
            $"Extracted update archive does not contain expected host binary '{binaryName}'.");
    }

    private static void EnsureUnixExecutableIfNeeded(string hostBinaryPath)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        File.SetUnixFileMode(
            hostBinaryPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
    }

    private async Task<IReadOnlyDictionary<string, string>> DownloadAndParseChecksumsAsync(
        string checksumsUrl,
        CancellationToken cancellationToken)
    {
        var manifestText = await DownloadTextAsync(checksumsUrl, cancellationToken).ConfigureAwait(false);
        return ParseChecksumsOrThrow(manifestText, checksumsUrl);
    }

    private static IReadOnlyDictionary<string, string> ParseChecksumsOrThrow(string manifestText, string checksumsUrl)
    {
        try
        {
            return RelayChecksumParser.ParseManifest(manifestText);
        }
        catch (RelayDownloadException ex)
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.InvalidChecksumManifest,
                $"Invalid checksums manifest at '{checksumsUrl}': {ex.Message}",
                innerException: ex);
        }
    }

    private async Task<string> DownloadTextAsync(string url, CancellationToken cancellationToken)
    {
        using var request = CreateGetRequest(url);
        try
        {
            using var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw new MirrorUpdateException(
                    MirrorErrorCodes.DownloadFailed,
                    $"Failed to download '{url}': HTTP {(int)response.StatusCode} {response.ReasonPhrase}.",
                    isTransportError: true);
            }

            return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (MirrorUpdateException)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.DownloadFailed,
                $"Network error downloading '{url}': {ex.Message}",
                isTransportError: true,
                innerException: ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.DownloadFailed,
                $"Timed out downloading '{url}'.",
                isTransportError: true,
                innerException: ex);
        }
    }

    private async Task<string?> TryDownloadTextAllowNotFoundAsync(string url, CancellationToken cancellationToken)
    {
        using var request = CreateGetRequest(url);
        try
        {
            using var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return null;
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new MirrorUpdateException(
                    MirrorErrorCodes.DownloadFailed,
                    $"Failed to download '{url}': HTTP {(int)response.StatusCode} {response.ReasonPhrase}.",
                    isTransportError: true);
            }

            return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (MirrorUpdateException)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.DownloadFailed,
                $"Network error downloading '{url}': {ex.Message}",
                isTransportError: true,
                innerException: ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.DownloadFailed,
                $"Timed out downloading '{url}'.",
                isTransportError: true,
                innerException: ex);
        }
    }

    private async Task DownloadFileAsync(string url, string destinationPath, CancellationToken cancellationToken)
    {
        using var request = CreateGetRequest(url);
        try
        {
            using var response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                throw new MirrorUpdateException(
                    MirrorErrorCodes.DownloadFailed,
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
        catch (MirrorUpdateException)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.DownloadFailed,
                $"Network error downloading '{url}': {ex.Message}",
                isTransportError: true,
                innerException: ex);
        }
        catch (TaskCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.DownloadFailed,
                $"Timed out downloading '{url}'.",
                isTransportError: true,
                innerException: ex);
        }
    }

    private static HttpRequestMessage CreateGetRequest(string url, string? accept = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("User-Agent", MirrorUpdateConstants.DefaultUserAgent);
        if (!string.IsNullOrEmpty(accept))
        {
            request.Headers.TryAddWithoutValidation("Accept", accept);
        }

        return request;
    }

    internal static string NormalizeSourceUrl(string rawUrl, bool allowInsecureHttp)
    {
        var trimmed = rawUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.UpdateSourceInvalid,
                $"Invalid update source URL '{rawUrl}'. Expected an absolute https:// URL.");
        }

        if (string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            if (!allowInsecureHttp)
            {
                throw new MirrorUpdateException(
                    MirrorErrorCodes.UpdateSourceInvalid,
                    $"Insecure http:// update source URL '{rawUrl}' is rejected. Use https:// or pass --allow-insecure-http explicitly.");
            }
        }
        else if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.UpdateSourceInvalid,
                $"Unsupported update source URL scheme '{uri.Scheme}' in '{rawUrl}'. Expected https://.");
        }

        return trimmed;
    }

    private static string NormalizeGitHubRepo(string? rawRepo)
    {
        var effective = string.IsNullOrWhiteSpace(rawRepo)
            ? MirrorUpdateConstants.DefaultRepo
            : rawRepo.Trim().Trim('/');

        var parts = effective.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || parts[0].Contains("..", StringComparison.Ordinal) || parts[1].Contains("..", StringComparison.Ordinal))
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.UpdateSourceInvalid,
                $"Invalid GitHub repository '{rawRepo}'. Expected 'owner/repo'.");
        }

        return $"{parts[0]}/{parts[1]}";
    }

    internal static string NormalizeExplicitVersion(string? rawVersion)
    {
        if (!MirrorSemVer.TryParse(rawVersion, out var semVer))
        {
            throw new MirrorUpdateException(
                MirrorErrorCodes.UpdateVersionInvalid,
                $"Invalid update version '{rawVersion}'. Expected a SemVer version such as '0.2.7' or 'latest'.");
        }

        return semVer!.ToCoreString();
    }

    private static string? NormalizeOptionalVersion(string? rawVersion)
    {
        if (string.IsNullOrWhiteSpace(rawVersion))
        {
            return null;
        }

        return MirrorSemVer.TryParse(rawVersion, out var semVer)
            ? semVer!.ToCoreString()
            : rawVersion.Trim().TrimStart('v', 'V');
    }

    private static string ResolveLocalArchiveVersion(
        string? rawVersion,
        string assetName,
        MirrorUpdateArchiveKind archiveKind)
    {
        if (!string.IsNullOrWhiteSpace(rawVersion) &&
            !string.Equals(rawVersion.Trim(), MirrorUpdateConstants.LatestVersionKeyword, StringComparison.OrdinalIgnoreCase))
        {
            return NormalizeExplicitVersion(rawVersion);
        }

        var pattern = archiveKind == MirrorUpdateArchiveKind.Nupkg ? NupkgVersionPattern : ArchiveVersionPattern;
        var match = pattern.Match(assetName);
        if (match.Success && MirrorSemVer.TryParse(match.Groups["version"].Value, out var inferred))
        {
            return inferred!.ToCoreString();
        }

        throw new MirrorUpdateException(
            MirrorErrorCodes.UpdateVersionInvalid,
            $"Could not infer version from local archive filename '{assetName}'. Pass --version explicitly.");
    }

    private static bool IsUpdateAvailable(string? currentVersion, string latestVersion)
    {
        if (string.IsNullOrWhiteSpace(currentVersion))
        {
            return true;
        }

        if (MirrorSemVer.TryParse(currentVersion, out var currentSemVer) &&
            MirrorSemVer.TryParse(latestVersion, out var latestSemVer))
        {
            return latestSemVer!.CompareTo(currentSemVer) > 0;
        }

        return !string.Equals(
            NormalizeOptionalVersion(currentVersion),
            NormalizeOptionalVersion(latestVersion),
            StringComparison.OrdinalIgnoreCase);
    }

    private static bool VersionsMatch(string? actualVersion, string expectedVersion)
    {
        if (string.IsNullOrWhiteSpace(actualVersion))
        {
            return false;
        }

        if (MirrorSemVer.TryParse(actualVersion, out var actualSemVer) &&
            MirrorSemVer.TryParse(expectedVersion, out var expectedSemVer))
        {
            return actualSemVer!.CompareTo(expectedSemVer) == 0;
        }

        return string.Equals(
            NormalizeOptionalVersion(actualVersion),
            NormalizeOptionalVersion(expectedVersion),
            StringComparison.OrdinalIgnoreCase);
    }

    private static string ExtractHostVersion(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return string.Empty;
        }

        var firstLine = output
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();

        return firstLine ?? string.Empty;
    }

    private static string SummarizeOutput(string stderr, string stdout)
    {
        var text = !string.IsNullOrWhiteSpace(stderr) ? stderr.Trim() : stdout.Trim();
        return text.Length > 400 ? text[..400] + "..." : text;
    }

    private static string EnsureTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) || path.EndsWith(Path.AltDirectorySeparatorChar)
            ? path
            : path + Path.DirectorySeparatorChar;

    private static void TryDeleteFile(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Best-effort cleanup of temp artifact.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup of temp artifact.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup of temp precheck directory.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup of temp precheck directory.
        }
    }

    [GeneratedRegex(@"^dotrack-plugin-mirror-(?<version>.+)-(?:win-x64|win-arm64|linux-x64|linux-arm64|osx-arm64|osx-x64)\.(?:zip|tar\.gz|tgz)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreateArchiveVersionRegex();

    [GeneratedRegex(@"^dotrack-plugin-mirror\.(?<version>.+)\.nupkg$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreateNupkgVersionRegex();

    [GeneratedRegex(@"^[A-Za-z]:", RegexOptions.CultureInvariant)]
    private static partial Regex CreateWindowsDrivePrefixRegex();

    private sealed record ResolvedRelease(
        MirrorUpdateSourceKind SourceKind,
        string Version,
        string? ReleaseTag,
        string AssetName,
        string AssetUrl,
        string ChecksumsUrl,
        string? ExpectedSha256,
        IReadOnlyList<string> Warnings);

    private sealed record PrecheckOutcome(
        string HostVersion,
        string PluginVersion,
        IReadOnlyList<string> Warnings);
}
