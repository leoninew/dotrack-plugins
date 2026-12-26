using System.Formats.Tar;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Tests.TestHelpers;
using Dotrack.Plugin.Mirror.Update;
using Xunit;

namespace Dotrack.Plugin.Mirror.Tests;

public sealed class MirrorBundleUpdateManagerTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(),
        "dotrack-mirror-update-tests",
        Guid.NewGuid().ToString("N"));

    public MirrorBundleUpdateManagerTests()
    {
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            try
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    [Theory]
    [InlineData("0.2.10", "0.2.9", 1)]
    [InlineData("v0.2.7", "0.2.7", 0)]
    [InlineData("1.0.0", "1.0.0-rc.1", 1)]
    [InlineData("1.0.0-rc.10", "1.0.0-rc.2", 1)]
    [InlineData("1.0.0-alpha", "1.0.0-alpha.1", -1)]
    [InlineData("1.0.0+build.1", "1.0.0+build.2", 0)]
    public void MirrorSemVer_ComparesStrictPrecedence(string left, string right, int expectedSign)
    {
        var l = MirrorSemVer.Parse(left);
        var r = MirrorSemVer.Parse(right);
        Assert.Equal(expectedSign, Math.Sign(l.CompareTo(r)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("01.2.3")]
    [InlineData("1.2")]
    [InlineData("1.2.3.4")]
    [InlineData("../0.2.7")]
    [InlineData("1.0.0-01")]
    public void MirrorSemVer_RejectsInvalidVersions(string raw)
    {
        Assert.False(MirrorSemVer.TryParse(raw, out _));
    }

    [Theory]
    [InlineData("win-x64", "0.2.7", "dotrack-plugin-mirror-0.2.7-win-x64.zip")]
    [InlineData("win-arm64", "0.2.7", "dotrack-plugin-mirror-0.2.7-win-arm64.zip")]
    [InlineData("linux-x64", "0.2.7", "dotrack-plugin-mirror-0.2.7-linux-x64.tar.gz")]
    [InlineData("linux-arm64", "0.2.7", "dotrack-plugin-mirror-0.2.7-linux-arm64.tar.gz")]
    [InlineData("osx-arm64", "0.2.7", "dotrack-plugin-mirror-0.2.7-osx-arm64.tar.gz")]
    [InlineData("osx-x64", "0.2.7", "dotrack-plugin-mirror-0.2.7-osx-x64.tar.gz")]
    [InlineData("windows-amd64", "0.2.7", "dotrack-plugin-mirror-0.2.7-win-x64.zip")]
    [InlineData("darwin-arm64", "0.2.7", "dotrack-plugin-mirror-0.2.7-osx-arm64.tar.gz")]
    public void ResolveRid_AndAssetFileName_MapAllSupportedPlatforms(string inputRid, string version, string expectedAsset)
    {
        var rid = MirrorBundleUpdateManager.ResolveRid(inputRid);
        Assert.Equal(expectedAsset, MirrorBundleUpdateManager.GetAssetFileName(version, rid));
    }

    [Fact]
    public void ResolveRid_RejectsUnsupportedRid()
    {
        var ex = Assert.Throws<MirrorUpdateException>(() => MirrorBundleUpdateManager.ResolveRid("freebsd-x64"));
        Assert.Equal(MirrorErrorCodes.UnsupportedPlatform, ex.ErrorCode);
    }

    [Fact]
    public void NormalizeSourceUrl_RejectsInsecureHttpUnlessExplicitlyAllowed()
    {
        var httpEx = Assert.Throws<MirrorUpdateException>(() =>
            MirrorBundleUpdateManager.NormalizeSourceUrl("http://updates.example.com", allowInsecureHttp: false));
        Assert.Equal(MirrorErrorCodes.UpdateSourceInvalid, httpEx.ErrorCode);

        var allowed = MirrorBundleUpdateManager.NormalizeSourceUrl("http://updates.example.com/", allowInsecureHttp: true);
        Assert.Equal("http://updates.example.com", allowed);

        var ftpEx = Assert.Throws<MirrorUpdateException>(() =>
            MirrorBundleUpdateManager.NormalizeSourceUrl("ftp://updates.example.com", allowInsecureHttp: true));
        Assert.Equal(MirrorErrorCodes.UpdateSourceInvalid, ftpEx.ErrorCode);
    }

    [Fact]
    public async Task CheckForUpdateAsync_GitHubLatest_FiltersMultiPluginReleasesAndSelectsHighestStableSemVer()
    {
        var assetName = "dotrack-plugin-mirror-0.2.10-linux-x64.tar.gz";
        var fakeSha = ComputeSha256Hex("fake-bundle-bytes");
        var requestedPaths = new List<string>();
        string? seenUserAgent = null;

        var releasesJson = """
            [
              { "tag_name": "dotrack-plugin-mirror-relay-v9.9.9", "draft": false, "prerelease": false },
              { "tag_name": "dotrack-plugin-other-v5.0.0", "draft": false, "prerelease": false },
              { "tag_name": "dotrack-plugin-mirror-v0.3.0-rc.1", "draft": false, "prerelease": true },
              { "tag_name": "dotrack-plugin-mirror-v0.3.0", "draft": true, "prerelease": false },
              { "tag_name": "dotrack-plugin-mirror-v0.2.6", "draft": false, "prerelease": false },
              { "tag_name": "dotrack-plugin-mirror-v0.2.9", "draft": false, "prerelease": false },
              { "tag_name": "dotrack-plugin-mirror-v0.2.10", "draft": false, "prerelease": false }
            ]
            """;

        using var handler = new RoutingHttpMessageHandler(req =>
        {
            requestedPaths.Add(req.RequestUri!.AbsoluteUri);
            if (req.RequestUri.Host == "api.test.local")
            {
                seenUserAgent = req.Headers.UserAgent.ToString();
                if (req.RequestUri.PathAndQuery == "/repos/leoninew/dotrack-plugins/releases?per_page=30")
                {
                    return CreateJsonResponse(HttpStatusCode.OK, releasesJson);
                }
            }

            if (req.RequestUri.Host == "github.test.local" &&
                req.RequestUri.AbsolutePath == "/leoninew/dotrack-plugins/releases/download/dotrack-plugin-mirror-v0.2.10/checksums.txt")
            {
                return CreateTextResponse(HttpStatusCode.OK, $"{fakeSha}  {assetName}\n");
            }

            return CreateTextResponse(HttpStatusCode.NotFound, "not found");
        });

        using var httpClient = new HttpClient(handler);
        var manager = new MirrorBundleUpdateManager(httpClient);

        var result = await manager.CheckForUpdateAsync(new MirrorUpdateCheckRequest
        {
            Version = "latest",
            CurrentVersion = "0.2.9",
            RidOverride = "linux-x64",
            GitHubApiBaseUrl = "https://api.test.local",
            GitHubWebBaseUrl = "https://github.test.local",
        });

        Assert.Equal("0.2.10", result.LatestVersion);
        Assert.Equal("0.2.9", result.CurrentVersion);
        Assert.True(result.UpdateAvailable);
        Assert.Equal("dotrack-plugin-mirror-v0.2.10", result.ReleaseTag);
        Assert.Equal(assetName, result.AssetName);
        Assert.Equal(fakeSha, result.ExpectedSha256);
        Assert.Equal("github", result.SourceKind);
        Assert.Contains("dotrack-plugin-mirror-updater", seenUserAgent, StringComparison.Ordinal);
        Assert.Contains(requestedPaths, p => p.Contains("per_page=30", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task CheckForUpdateAsync_GitHubApiRateLimited_FallsBackToRedirectAndVerifiesPrefix(HttpStatusCode statusCode)
    {
        var assetName = "dotrack-plugin-mirror-0.2.7-win-x64.zip";
        var fakeSha = ComputeSha256Hex("win-bundle");

        using var handler = new RoutingHttpMessageHandler(req =>
        {
            if (req.RequestUri!.Host == "api.test.local")
            {
                return CreateTextResponse(statusCode, "rate limit exceeded");
            }

            if (req.RequestUri.AbsolutePath == "/leoninew/dotrack-plugins/releases/latest")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found) { RequestMessage = req };
                redirect.Headers.Location = new Uri("https://github.test.local/leoninew/dotrack-plugins/releases/tag/dotrack-plugin-mirror-v0.2.7");
                return redirect;
            }

            if (req.RequestUri.AbsolutePath == "/leoninew/dotrack-plugins/releases/download/dotrack-plugin-mirror-v0.2.7/checksums.txt")
            {
                return CreateTextResponse(HttpStatusCode.OK, $"{fakeSha}  {assetName}\n");
            }

            return CreateTextResponse(HttpStatusCode.NotFound, "not found");
        });

        using var httpClient = new HttpClient(handler);
        var manager = new MirrorBundleUpdateManager(httpClient);

        var result = await manager.CheckForUpdateAsync(new MirrorUpdateCheckRequest
        {
            Version = "latest",
            CurrentVersion = "0.2.7",
            RidOverride = "win-x64",
            GitHubApiBaseUrl = "https://api.test.local",
            GitHubWebBaseUrl = "https://github.test.local",
        });

        Assert.Equal("0.2.7", result.LatestVersion);
        Assert.False(result.UpdateAvailable);
        Assert.NotNull(result.Warnings);
        Assert.Contains(result.Warnings!, w => w.Contains("fell back", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task CheckForUpdateAsync_GitHubApiRateLimited_RejectsWrongTagPrefixRedirect()
    {
        using var handler = new RoutingHttpMessageHandler(req =>
        {
            if (req.RequestUri!.Host == "api.test.local")
            {
                return CreateTextResponse(HttpStatusCode.TooManyRequests, "rate limit");
            }

            var redirect = new HttpResponseMessage(HttpStatusCode.Found) { RequestMessage = req };
            redirect.Headers.Location = new Uri("https://github.test.local/leoninew/dotrack-plugins/releases/tag/dotrack-plugin-mirror-relay-v0.1.0");
            return redirect;
        });

        using var httpClient = new HttpClient(handler);
        var manager = new MirrorBundleUpdateManager(httpClient);

        var ex = await Assert.ThrowsAsync<MirrorUpdateException>(() =>
            manager.CheckForUpdateAsync(new MirrorUpdateCheckRequest
            {
                Version = "latest",
                RidOverride = "linux-x64",
                GitHubApiBaseUrl = "https://api.test.local",
                GitHubWebBaseUrl = "https://github.test.local",
            }));

        Assert.Equal(MirrorErrorCodes.UpdateSourceInvalid, ex.ErrorCode);
        Assert.Contains("dotrack-plugin-mirror-v", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CheckForUpdateAsync_GitHubApiRateLimited_SupportsAutoFollowedRedirectUri()
    {
        var assetName = "dotrack-plugin-mirror-0.2.8-linux-x64.tar.gz";
        var fakeSha = ComputeSha256Hex("linux-bundle");

        using var handler = new RoutingHttpMessageHandler(req =>
        {
            if (req.RequestUri!.Host == "api.test.local")
            {
                return CreateTextResponse(HttpStatusCode.Forbidden, "rate limit");
            }

            if (req.RequestUri.AbsolutePath == "/leoninew/dotrack-plugins/releases/latest")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = new HttpRequestMessage(
                        HttpMethod.Get,
                        "https://github.test.local/leoninew/dotrack-plugins/releases/tag/dotrack-plugin-mirror-v0.2.8"),
                    Content = new StringContent("<html></html>"),
                };
            }

            if (req.RequestUri.AbsolutePath == "/leoninew/dotrack-plugins/releases/download/dotrack-plugin-mirror-v0.2.8/checksums.txt")
            {
                return CreateTextResponse(HttpStatusCode.OK, $"{fakeSha}  {assetName}\n");
            }

            return CreateTextResponse(HttpStatusCode.NotFound, "not found");
        });

        using var httpClient = new HttpClient(handler);
        var manager = new MirrorBundleUpdateManager(httpClient);

        var result = await manager.CheckForUpdateAsync(new MirrorUpdateCheckRequest
        {
            Version = "latest",
            RidOverride = "linux-x64",
            GitHubApiBaseUrl = "https://api.test.local",
            GitHubWebBaseUrl = "https://github.test.local",
        });

        Assert.Equal("0.2.8", result.LatestVersion);
        Assert.Equal("dotrack-plugin-mirror-v0.2.8", result.ReleaseTag);
    }

    [Fact]
    public async Task CustomSource_ExplicitVersion_PrefersVersionedDirectoryThenFallsBackToFlatChecksums()
    {
        const string assetName = "dotrack-plugin-mirror-0.2.7-win-x64.zip";
        var sha = ComputeSha256Hex("zip-bytes");
        var probedPaths = new List<string>();

        using var versionedHandler = new InMemoryHttpMessageHandler(req =>
        {
            probedPaths.Add(req.Path);
            return req.Path switch
            {
                "/dotrack-plugin-mirror-v0.2.7/checksums.txt" => MockHttpResponse.Text(200, $"{sha}  {assetName}\n"),
                _ => MockHttpResponse.Text(404, "not found"),
            };
        }, baseUrl: "https://custom.test.local");

        using var versionedClient = versionedHandler.CreateHttpClient();
        var versionedManager = new MirrorBundleUpdateManager(versionedClient);
        var vResult = await versionedManager.CheckForUpdateAsync(new MirrorUpdateCheckRequest
        {
            Version = "0.2.7",
            Source = "https://custom.test.local",
            RidOverride = "win-x64",
        });

        Assert.Equal("https://custom.test.local/dotrack-plugin-mirror-v0.2.7/" + assetName, vResult.ResolvedSourceUrl);
        Assert.Equal("custom", vResult.SourceKind);
        Assert.Equal("dotrack-plugin-mirror-v0.2.7", vResult.ReleaseTag);
        Assert.Single(probedPaths);

        probedPaths.Clear();
        using var bareVersionedHandler = new InMemoryHttpMessageHandler(req =>
        {
            probedPaths.Add(req.Path);
            return req.Path switch
            {
                "/0.2.7/checksums.txt" => MockHttpResponse.Text(200, $"{sha}  {assetName}\n"),
                _ => MockHttpResponse.Text(404, "not found"),
            };
        }, baseUrl: "https://custom.test.local");

        using var bareVersionedClient = bareVersionedHandler.CreateHttpClient();
        var bareVersionedManager = new MirrorBundleUpdateManager(bareVersionedClient);
        var bResult = await bareVersionedManager.CheckForUpdateAsync(new MirrorUpdateCheckRequest
        {
            Version = "0.2.7",
            Source = "https://custom.test.local",
            RidOverride = "win-x64",
        });

        Assert.Equal("https://custom.test.local/0.2.7/" + assetName, bResult.ResolvedSourceUrl);
        Assert.Null(bResult.ReleaseTag);
        Assert.Equal(
            ["/dotrack-plugin-mirror-v0.2.7/checksums.txt", "/0.2.7/checksums.txt"],
            probedPaths);

        probedPaths.Clear();
        using var flatHandler = new InMemoryHttpMessageHandler(req =>
        {
            probedPaths.Add(req.Path);
            return req.Path switch
            {
                "/checksums.txt" => MockHttpResponse.Text(200, $"{sha}  {assetName}\n"),
                _ => MockHttpResponse.Text(404, "not found"),
            };
        }, baseUrl: "https://custom.test.local");

        using var flatClient = flatHandler.CreateHttpClient();
        var flatManager = new MirrorBundleUpdateManager(flatClient);
        var fResult = await flatManager.CheckForUpdateAsync(new MirrorUpdateCheckRequest
        {
            Version = "0.2.7",
            Source = "https://custom.test.local",
            RidOverride = "win-x64",
        });

        Assert.Equal("https://custom.test.local/" + assetName, fResult.ResolvedSourceUrl);
        Assert.Null(fResult.ReleaseTag);
        Assert.Equal(
            ["/dotrack-plugin-mirror-v0.2.7/checksums.txt", "/0.2.7/checksums.txt", "/checksums.txt"],
            probedPaths);
    }

    [Fact]
    public async Task CustomSource_Latest_UsesLatestJson_ThenFallsBackToFlatChecksums_ElseErrorsClearly()
    {
        var sha26 = ComputeSha256Hex("26");
        var sha210 = ComputeSha256Hex("210");
        var sha29 = ComputeSha256Hex("29");

        // 1. latest.json present
        using var latestJsonHandler = new InMemoryHttpMessageHandler(req => req.Path switch
        {
            "/latest.json" => MockHttpResponse.Json(200, """{"version":"0.2.10"}"""),
            "/dotrack-plugin-mirror-v0.2.10/checksums.txt" => MockHttpResponse.Text(200, $"{sha210}  dotrack-plugin-mirror-0.2.10-linux-x64.tar.gz\n"),
            _ => MockHttpResponse.Text(404, "not found"),
        }, baseUrl: "https://custom.test.local");

        using var latestJsonClient = latestJsonHandler.CreateHttpClient();
        var latestJsonManager = new MirrorBundleUpdateManager(latestJsonClient);
        var res1 = await latestJsonManager.CheckForUpdateAsync(new MirrorUpdateCheckRequest
        {
            Version = "latest",
            Source = "https://custom.test.local",
            RidOverride = "linux-x64",
        });
        Assert.Equal("0.2.10", res1.LatestVersion);
        Assert.Equal(sha210, res1.ExpectedSha256);

        // 2. latest.json missing -> fallback to flat checksums.txt picking highest SemVer for exact RID
        var flatManifest = $"""
            {sha26}  dotrack-plugin-mirror-0.2.6-linux-x64.tar.gz
            {sha29}  dotrack-plugin-mirror-0.2.9-linux-x64.tar.gz
            {sha210}  dotrack-plugin-mirror-0.2.10-linux-x64.tar.gz
            {sha210}  dotrack-plugin-mirror-0.9.9-win-x64.zip
            """;
        using var fallbackHandler = new InMemoryHttpMessageHandler(req => req.Path switch
        {
            "/checksums.txt" => MockHttpResponse.Text(200, flatManifest),
            _ => MockHttpResponse.Text(404, "not found"),
        }, baseUrl: "https://custom.test.local");

        using var fallbackClient = fallbackHandler.CreateHttpClient();
        var fallbackManager = new MirrorBundleUpdateManager(fallbackClient);
        var res2 = await fallbackManager.CheckForUpdateAsync(new MirrorUpdateCheckRequest
        {
            Version = "latest",
            Source = "https://custom.test.local",
            RidOverride = "linux-x64",
        });
        Assert.Equal("0.2.10", res2.LatestVersion);
        Assert.Equal("dotrack-plugin-mirror-0.2.10-linux-x64.tar.gz", res2.AssetName);
        Assert.Equal("https://custom.test.local/dotrack-plugin-mirror-0.2.10-linux-x64.tar.gz", res2.ResolvedSourceUrl);

        // 3. Both missing -> update_source_invalid instructing --version
        using var emptyHandler = new InMemoryHttpMessageHandler(
            _ => MockHttpResponse.Text(404, "not found"),
            baseUrl: "https://custom.test.local");
        using var emptyClient = emptyHandler.CreateHttpClient();
        var emptyManager = new MirrorBundleUpdateManager(emptyClient);
        var ex = await Assert.ThrowsAsync<MirrorUpdateException>(() =>
            emptyManager.CheckForUpdateAsync(new MirrorUpdateCheckRequest
            {
                Version = "latest",
                Source = "https://custom.test.local",
                RidOverride = "linux-x64",
            }));
        Assert.Equal(MirrorErrorCodes.UpdateSourceInvalid, ex.ErrorCode);
        Assert.Contains("--version", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StageAndVerifyAsync_OnlineZip_VerifiesChecksum_ExtractsAndRunsIsolatedPrecheck()
    {
        const string version = "0.2.7";
        const string rid = "win-x64";
        const string assetName = "dotrack-plugin-mirror-0.2.7-win-x64.zip";
        var archiveBytes = CreateValidZipBundleBytes(version, rid);
        var sha = ComputeSha256Hex(archiveBytes);

        using var handler = new InMemoryHttpMessageHandler(req => req.Path switch
        {
            "/dotrack-plugin-mirror-v0.2.7/checksums.txt" => MockHttpResponse.Text(200, $"{sha}  {assetName}\n"),
            "/dotrack-plugin-mirror-v0.2.7/" + assetName => new MockHttpResponse(200, archiveBytes),
            _ => MockHttpResponse.Text(404, "not found"),
        }, baseUrl: "https://custom.test.local");

        var runner = new FakePrecheckRunner((fileName, args, env, _) =>
        {
            Assert.NotNull(env);
            Assert.True(env!.TryGetValue("DOTRACK_HOME", out var isolatedHome));
            Assert.True(Directory.Exists(isolatedHome));
            Assert.False(File.Exists(Path.Combine(isolatedHome!, "plugins.json")));

            if (args is ["--version"])
            {
                return new UpdatePrecheckProcessResult(0, "0.0.4\n", string.Empty);
            }

            Assert.Equal(["plugin", "list", "--output", "json"], args);
            return new UpdatePrecheckProcessResult(
                0,
                """{"plugins":[{"id":"dotrack-plugin-mirror","version":"0.2.7","status":"loaded"}]}""",
                string.Empty);
        });

        using var httpClient = handler.CreateHttpClient();
        var manager = new MirrorBundleUpdateManager(httpClient, runner);

        var result = await manager.StageAndVerifyAsync(new MirrorBundleStageRequest
        {
            StagingRootDirectory = _tempRoot,
            Version = version,
            Source = "https://custom.test.local",
            RidOverride = rid,
        });

        Assert.Equal(version, result.Version);
        Assert.Equal(rid, result.Rid);
        Assert.Equal(MirrorUpdateSourceKind.Custom, result.SourceKind);
        Assert.Equal(MirrorUpdateArchiveKind.Zip, result.ArchiveKind);
        Assert.True(result.Sha256Verified);
        Assert.Equal(sha, result.Sha256);
        Assert.True(result.PrecheckPassed);
        Assert.Equal("0.0.4", result.PrecheckHostVersion);
        Assert.Equal("0.2.7", result.PrecheckPluginVersion);
        Assert.NotNull(result.HostBinaryPath);
        Assert.True(File.Exists(result.HostBinaryPath));
        Assert.Equal(2, runner.Calls.Count);

        // Verify temporary precheck home was cleaned up.
        Assert.DoesNotContain(
            Directory.GetDirectories(result.StagingDirectory),
            d => Path.GetFileName(d).StartsWith("precheck-home-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task StageAndVerifyAsync_ChecksumMismatch_AbortsBeforePrecheckAndRemovesTempFile()
    {
        const string version = "0.2.7";
        const string rid = "win-x64";
        const string assetName = "dotrack-plugin-mirror-0.2.7-win-x64.zip";
        var archiveBytes = CreateValidZipBundleBytes(version, rid);
        var wrongSha = ComputeSha256Hex("different-content");

        using var handler = new InMemoryHttpMessageHandler(req => req.Path switch
        {
            "/checksums.txt" => MockHttpResponse.Text(200, $"{wrongSha}  {assetName}\n"),
            "/" + assetName => new MockHttpResponse(200, archiveBytes),
            _ => MockHttpResponse.Text(404, "not found"),
        }, baseUrl: "https://custom.test.local");

        var runner = new FakePrecheckRunner((_, _, _, _) =>
            throw new InvalidOperationException("Precheck must never execute when SHA-256 verification fails."));

        using var httpClient = handler.CreateHttpClient();
        var manager = new MirrorBundleUpdateManager(httpClient, runner);

        var ex = await Assert.ThrowsAsync<MirrorUpdateException>(() =>
            manager.StageAndVerifyAsync(new MirrorBundleStageRequest
            {
                StagingRootDirectory = _tempRoot,
                Version = version,
                Source = "https://custom.test.local",
                RidOverride = rid,
            }));

        Assert.Equal(MirrorErrorCodes.ChecksumMismatch, ex.ErrorCode);
        Assert.Empty(runner.Calls);

        var tmpFiles = Directory.GetFiles(_tempRoot, "*.tmp", SearchOption.AllDirectories);
        Assert.Empty(tmpFiles);
    }

    [Fact]
    public async Task StageAndVerifyAsync_LocalArchives_SupportTarGzZipAndNupkgAndOptionalSha256()
    {
        // 1. Local .tar.gz with matching --sha256
        var tarGzPath = Path.Combine(_tempRoot, "dotrack-plugin-mirror-0.2.7-linux-x64.tar.gz");
        File.WriteAllBytes(tarGzPath, CreateValidTarGzBundleBytes("0.2.7", "linux-x64"));
        var tarGzSha = ComputeSha256Hex(File.ReadAllBytes(tarGzPath));

        var runner = new FakePrecheckRunner((_, args, _, _) =>
            args is ["--version"]
                ? new UpdatePrecheckProcessResult(0, "0.0.4\n", string.Empty)
                : new UpdatePrecheckProcessResult(0, "dotrack-plugin-mirror  0.2.7  [bundled]\n", string.Empty));

        using var httpClient = new HttpClient();
        var manager = new MirrorBundleUpdateManager(httpClient, runner);

        var tarResult = await manager.StageAndVerifyAsync(new MirrorBundleStageRequest
        {
            StagingRootDirectory = Path.Combine(_tempRoot, "staging"),
            ArchivePath = tarGzPath,
            ExpectedSha256 = tarGzSha.ToUpperInvariant(),
            RidOverride = "linux-x64",
        });

        Assert.Equal(MirrorUpdateArchiveKind.TarGz, tarResult.ArchiveKind);
        Assert.Equal(MirrorUpdateSourceKind.LocalArchive, tarResult.SourceKind);
        Assert.True(tarResult.Sha256Verified);
        Assert.True(tarResult.PrecheckPassed);
        Assert.Contains(tarResult.PrecheckWarnings, w => w.Contains("plain-text", StringComparison.OrdinalIgnoreCase));

        // 2. Local .tar.gz with mismatched --sha256 fails
        var badShaEx = await Assert.ThrowsAsync<MirrorUpdateException>(() =>
            manager.StageAndVerifyAsync(new MirrorBundleStageRequest
            {
                StagingRootDirectory = Path.Combine(_tempRoot, "staging"),
                ArchivePath = tarGzPath,
                ExpectedSha256 = ComputeSha256Hex("wrong"),
                RidOverride = "linux-x64",
            }));
        Assert.Equal(MirrorErrorCodes.ChecksumMismatch, badShaEx.ErrorCode);

        // 3. Local .nupkg extracts safely and skips host binary precheck
        var nupkgPath = Path.Combine(_tempRoot, "dotrack-plugin-mirror.0.2.7.nupkg");
        CreateSimpleZip(nupkgPath, [("dotrack-plugin-mirror.nuspec", "<package/>")]);
        var nupkgResult = await manager.StageAndVerifyAsync(new MirrorBundleStageRequest
        {
            StagingRootDirectory = Path.Combine(_tempRoot, "staging"),
            ArchivePath = nupkgPath,
            RidOverride = "linux-x64",
        });
        Assert.Equal(MirrorUpdateArchiveKind.Nupkg, nupkgResult.ArchiveKind);
        Assert.Equal("0.2.7", nupkgResult.Version);
        Assert.False(nupkgResult.PrecheckPassed);
        Assert.Null(nupkgResult.HostBinaryPath);
    }

    [Theory]
    [InlineData("../escape.txt")]
    [InlineData("sub/../../escape.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("C:\\Windows\\System32\\evil.dll")]
    [InlineData("foo\\..\\..\\evil.txt")]
    public void ExtractArchiveSafely_Zip_BlocksTraversalAndRootedPaths(string maliciousEntryName)
    {
        var zipPath = Path.Combine(_tempRoot, $"malicious-{Guid.NewGuid():N}.zip");
        CreateSimpleZip(zipPath, [(maliciousEntryName, "evil")]);

        var extractDir = Path.Combine(_tempRoot, $"extract-{Guid.NewGuid():N}");
        var ex = Assert.Throws<MirrorUpdateException>(() =>
            MirrorBundleUpdateManager.ExtractArchiveSafely(zipPath, MirrorUpdateArchiveKind.Zip, extractDir));
        Assert.Equal(MirrorErrorCodes.ArchiveInvalid, ex.ErrorCode);
    }

    [Fact]
    public void ExtractArchiveSafely_Zip_BlocksUnixSymlinkEntry()
    {
        var zipPath = Path.Combine(_tempRoot, "symlink.zip");
        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            var entry = zip.CreateEntry("dotrack");
            // POSIX S_IFLNK (0xA000) | 0777 stored in upper 16 bits of ExternalAttributes
            entry.ExternalAttributes = unchecked((int)(0xA1FFu << 16));
            using var writer = new StreamWriter(entry.Open());
            writer.Write("/etc/passwd");
        }

        var extractDir = Path.Combine(_tempRoot, "extract-symlink-zip");
        var ex = Assert.Throws<MirrorUpdateException>(() =>
            MirrorBundleUpdateManager.ExtractArchiveSafely(zipPath, MirrorUpdateArchiveKind.Zip, extractDir));
        Assert.Equal(MirrorErrorCodes.ArchiveInvalid, ex.ErrorCode);
    }

    [Fact]
    public void ExtractArchiveSafely_TarGz_BlocksTraversalRootedAndLinks()
    {
        var badEntries = new Action<TarWriter>[]
        {
            writer => writer.WriteEntry(CreateTarFileEntry("../evil.txt", "evil")),
            writer => writer.WriteEntry(CreateTarFileEntry("/abs/evil.txt", "evil")),
            writer => writer.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, "link-out") { LinkName = "/etc/passwd" }),
            writer => writer.WriteEntry(new PaxTarEntry(TarEntryType.HardLink, "hard-out") { LinkName = "target" }),
        };

        foreach (var writeBadEntry in badEntries)
        {
            var tarGzPath = Path.Combine(_tempRoot, $"bad-{Guid.NewGuid():N}.tar.gz");
            using (var fs = File.Create(tarGzPath))
            using (var gz = new GZipStream(fs, CompressionLevel.Fastest))
            using (var tw = new TarWriter(gz, TarEntryFormat.Pax))
            {
                writeBadEntry(tw);
            }

            var extractDir = Path.Combine(_tempRoot, $"extract-{Guid.NewGuid():N}");
            var ex = Assert.Throws<MirrorUpdateException>(() =>
                MirrorBundleUpdateManager.ExtractArchiveSafely(tarGzPath, MirrorUpdateArchiveKind.TarGz, extractDir));
            Assert.Equal(MirrorErrorCodes.ArchiveInvalid, ex.ErrorCode);
        }
    }

    [Theory]
    [InlineData(1, "0.0.4", 0, """[{"id":"dotrack-plugin-mirror","version":"0.2.7","status":"loaded"}]""")]
    [InlineData(0, "0.0.4", 1, """[{"id":"dotrack-plugin-mirror","version":"0.2.7","status":"loaded"}]""")]
    [InlineData(0, "0.0.4", 0, """[{"id":"dotrack-plugin-mirror","version":"0.2.7","status":"degraded"}]""")]
    [InlineData(0, "0.0.4", 0, """[{"id":"dotrack-plugin-mirror","version":"0.2.6","status":"loaded"}]""")]
    [InlineData(0, "0.0.4", 0, """[{"id":"other-plugin","version":"1.0.0","status":"loaded"}]""")]
    [InlineData(0, "0.0.4", 0, "dotrack-plugin-mirror  0.2.7  degraded")]
    public async Task StageAndVerifyAsync_PrecheckFailure_ThrowsAndCleansPrecheckHome(
        int versionExitCode,
        string versionOutput,
        int listExitCode,
        string listOutput)
    {
        var zipPath = Path.Combine(_tempRoot, "dotrack-plugin-mirror-0.2.7-win-x64.zip");
        File.WriteAllBytes(zipPath, CreateValidZipBundleBytes("0.2.7", "win-x64"));

        string? capturedPrecheckHome = null;
        var runner = new FakePrecheckRunner((_, args, env, _) =>
        {
            capturedPrecheckHome = env!["DOTRACK_HOME"];
            return args is ["--version"]
                ? new UpdatePrecheckProcessResult(versionExitCode, versionOutput, "boom")
                : new UpdatePrecheckProcessResult(listExitCode, listOutput, "list boom");
        });

        using var httpClient = new HttpClient();
        var manager = new MirrorBundleUpdateManager(httpClient, runner);

        var ex = await Assert.ThrowsAsync<MirrorUpdateException>(() =>
            manager.StageAndVerifyAsync(new MirrorBundleStageRequest
            {
                StagingRootDirectory = Path.Combine(_tempRoot, "staging"),
                ArchivePath = zipPath,
                RidOverride = "win-x64",
            }));

        Assert.Equal(MirrorErrorCodes.UpdatePrecheckFailed, ex.ErrorCode);
        Assert.NotNull(capturedPrecheckHome);
        Assert.False(Directory.Exists(capturedPrecheckHome));
    }

    private static byte[] CreateValidZipBundleBytes(string version, string rid)
    {
        var root = $"dotrack-plugin-mirror-{version}-{rid}";
        var binaryName = rid.StartsWith("win-", StringComparison.Ordinal) ? "dotrack.exe" : "dotrack";
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            WriteZipText(zip, $"{root}/{binaryName}", "fake-host-binary");
            WriteZipText(zip, $"{root}/defaults/config.json", "{}");
            WriteZipText(zip, $"{root}/bundled-plugins/dotrack-plugin-mirror/dotrack-plugin.json", $$"""{"id":"dotrack-plugin-mirror","version":"{{version}}"}""");
        }

        return ms.ToArray();
    }

    private static byte[] CreateValidTarGzBundleBytes(string version, string rid)
    {
        var root = $"dotrack-plugin-mirror-{version}-{rid}";
        using var ms = new MemoryStream();
        using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
        using (var tw = new TarWriter(gz, TarEntryFormat.Pax))
        {
            tw.WriteEntry(CreateTarFileEntry($"{root}/dotrack", "#!/bin/sh\necho fake\n"));
            tw.WriteEntry(CreateTarFileEntry($"{root}/defaults/config.json", "{}"));
            tw.WriteEntry(CreateTarFileEntry($"{root}/bundled-plugins/dotrack-plugin-mirror/dotrack-plugin.json", $$"""{"id":"dotrack-plugin-mirror","version":"{{version}}"}"""));
        }

        return ms.ToArray();
    }

    private static void CreateSimpleZip(string path, IEnumerable<(string Name, string Content)> entries)
    {
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            WriteZipText(zip, name, content);
        }
    }

    private static void WriteZipText(ZipArchive zip, string entryName, string content)
    {
        var entry = zip.CreateEntry(entryName);
        using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
        writer.Write(content);
    }

    private static PaxTarEntry CreateTarFileEntry(string name, string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        return new PaxTarEntry(TarEntryType.RegularFile, name)
        {
            DataStream = new MemoryStream(bytes),
            Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                   UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                   UnixFileMode.OtherRead | UnixFileMode.OtherExecute,
        };
    }

    private static string ComputeSha256Hex(string text) =>
        ComputeSha256Hex(Encoding.UTF8.GetBytes(text));

    private static string ComputeSha256Hex(byte[] bytes) =>
        Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static HttpResponseMessage CreateTextResponse(HttpStatusCode statusCode, string body) =>
        new(statusCode)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/plain"),
        };

    private static HttpResponseMessage CreateJsonResponse(HttpStatusCode statusCode, string json)
    {
        var resp = new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8),
        };
        resp.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        return resp;
    }

    private sealed class RoutingHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var resp = handler(request);
            resp.RequestMessage ??= request;
            return Task.FromResult(resp);
        }
    }

    private sealed class FakePrecheckRunner(
        Func<string, IReadOnlyList<string>, IReadOnlyDictionary<string, string>?, string?, UpdatePrecheckProcessResult> handler)
        : IUpdatePrecheckProcessRunner
    {
        public List<(string FileName, IReadOnlyList<string> Args, IReadOnlyDictionary<string, string>? Env)> Calls { get; } = [];

        public Task<UpdatePrecheckProcessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            IReadOnlyDictionary<string, string>? environmentOverrides = null,
            string? workingDirectory = null,
            CancellationToken cancellationToken = default)
        {
            Calls.Add((fileName, arguments, environmentOverrides));
            return Task.FromResult(handler(fileName, arguments, environmentOverrides, workingDirectory));
        }
    }
}
