using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Plugin.Mirror.Commands;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Relay;
using Dotrack.Plugin.Mirror.Tests.TestHelpers;
using Xunit;

namespace Dotrack.Plugin.Mirror.Tests;

public sealed class RelayBinaryManagerTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "dotrack-mirror-relay-tests", Guid.NewGuid().ToString("N"));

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
                // Best effort cleanup.
            }
        }
    }

    [Theory]
    [InlineData("0.1.0", "linux", "amd64", "dotrack-plugin-mirror-relay-0.1.0-linux-amd64")]
    [InlineData("0.1.0", "linux", "arm64", "dotrack-plugin-mirror-relay-0.1.0-linux-arm64")]
    [InlineData("0.1.0", "windows", "amd64", "dotrack-plugin-mirror-relay-0.1.0-windows-amd64.exe")]
    [InlineData("0.1.0", "darwin", "arm64", "dotrack-plugin-mirror-relay-0.1.0-darwin-arm64")]
    [InlineData("0.1.0", "darwin", "amd64", "dotrack-plugin-mirror-relay-0.1.0-darwin-amd64")]
    [InlineData("v0.2.3", "win", "x64", "dotrack-plugin-mirror-relay-0.2.3-windows-amd64.exe")]
    public void RelayPlatform_ResolvesAllFiveTargetsDeterministically(string version, string os, string arch, string expectedAsset)
    {
        var normalizedVersion = RelayPlatform.NormalizeVersion(version);
        var (resolvedOs, resolvedArch) = RelayPlatform.Resolve(os, arch);
        Assert.Equal(expectedAsset, RelayPlatform.GetAssetFileName(normalizedVersion, resolvedOs, resolvedArch));
    }

    [Fact]
    public void RelayPlatform_RejectsUnsupportedTargetAndTraversalVersion()
    {
        Assert.Throws<CommandUsageException>(() => RelayPlatform.Resolve("windows", "arm64"));
        Assert.Throws<CommandUsageException>(() => RelayPlatform.NormalizeVersion("../0.1.0"));
    }

    [Fact]
    public void ResolveDownloadBaseUrl_UsesDotrackPluginsRepoAndComponentTagPrefix()
    {
        Assert.Equal("leoninew/dotrack-plugins", MirrorProtocolConstants.DefaultRelayRepo);
        Assert.Equal("dotrack-plugin-mirror-relay-v", MirrorProtocolConstants.DefaultRelayTagPrefix);

        var defaultUrl = RelayBinaryManager.ResolveDownloadBaseUrl(
            repo: string.Empty,
            normalizedVersion: "0.1.0",
            baseUrlOverride: null);
        Assert.Equal("https://github.com/leoninew/dotrack-plugins/releases/download/dotrack-plugin-mirror-relay-v0.1.0", defaultUrl);

        var customRepoUrl = RelayBinaryManager.ResolveDownloadBaseUrl(
            repo: "acme/custom-plugins/",
            normalizedVersion: "1.2.3",
            baseUrlOverride: null);
        Assert.Equal("https://github.com/acme/custom-plugins/releases/download/dotrack-plugin-mirror-relay-v1.2.3", customRepoUrl);

        var overrideUrl = RelayBinaryManager.ResolveDownloadBaseUrl(
            repo: "leoninew/dotrack-plugins",
            normalizedVersion: "0.1.0",
            baseUrlOverride: "https://mirror.internal/releases/");
        Assert.Equal("https://mirror.internal/releases", overrideUrl);
    }

    [Fact]
    public async Task EnsureDownloadedAsync_VerifiesSha256_CachesAndSupportsForce()
    {
        const string version = "0.1.0";
        const string assetName = "dotrack-plugin-mirror-relay-0.1.0-linux-amd64";
        var binaryBytes = Encoding.UTF8.GetBytes("#!/bin/sh\necho fake-relay-binary\n");
        var expectedSha = Convert.ToHexString(SHA256.HashData(binaryBytes)).ToLowerInvariant();
        var checksumsBody = $"{expectedSha}  {assetName}\n";

        using var mockHandler = new InMemoryHttpMessageHandler(req => req.Path switch
        {
            "/checksums.txt" => MockHttpResponse.Text(200, checksumsBody),
            "/" + assetName => new MockHttpResponse(200, binaryBytes),
            _ => MockHttpResponse.Text(404, "not found"),
        });

        using var httpClient = mockHandler.CreateHttpClient();
        var manager = new RelayBinaryManager(httpClient);

        // 1. Fresh download verifies checksum and moves atomically into cache
        var first = await manager.EnsureDownloadedAsync(new RelayDownloadRequest
        {
            DataDirectory = _tempRoot,
            Version = version,
            BaseUrl = mockHandler.BaseUri.ToString(),
            OsOverride = "linux",
            ArchOverride = "amd64",
        });

        Assert.True(first.Downloaded);
        Assert.False(first.FromCache);
        Assert.Equal(expectedSha, first.Sha256);
        Assert.True(File.Exists(first.Path));
        Assert.Equal(binaryBytes, await File.ReadAllBytesAsync(first.Path));
        Assert.Equal(2, mockHandler.RequestCount);

        var cacheDir = Path.GetDirectoryName(first.Path)!;
        Assert.DoesNotContain(Directory.GetFiles(cacheDir), static f => f.EndsWith(".tmp", StringComparison.Ordinal));

        // 2. Cache hit makes zero HTTP calls
        var cached = await manager.EnsureDownloadedAsync(new RelayDownloadRequest
        {
            DataDirectory = _tempRoot,
            Version = version,
            BaseUrl = mockHandler.BaseUri.ToString(),
            OsOverride = "linux",
            ArchOverride = "amd64",
        });

        Assert.False(cached.Downloaded);
        Assert.True(cached.FromCache);
        Assert.Equal(first.Path, cached.Path);
        Assert.Equal(expectedSha, cached.Sha256);
        Assert.Equal(2, mockHandler.RequestCount);

        // 3. Force flag re-downloads and verifies again
        var forced = await manager.EnsureDownloadedAsync(new RelayDownloadRequest
        {
            DataDirectory = _tempRoot,
            Version = version,
            BaseUrl = mockHandler.BaseUri.ToString(),
            OsOverride = "linux",
            ArchOverride = "amd64",
            Force = true,
        });

        Assert.True(forced.Downloaded);
        Assert.False(forced.FromCache);
        Assert.Equal(4, mockHandler.RequestCount);
    }

    [Fact]
    public async Task EnsureDownloadedAsync_TamperedHash_RejectsAndCleansTemporaryFile()
    {
        const string version = "0.1.0";
        const string assetName = "dotrack-plugin-mirror-relay-0.1.0-linux-amd64";
        var originalBytes = Encoding.UTF8.GetBytes("trusted-binary");
        var tamperedBytes = Encoding.UTF8.GetBytes("tampered-binary");
        var expectedSha = Convert.ToHexString(SHA256.HashData(originalBytes)).ToLowerInvariant();

        using var mockHandler = new InMemoryHttpMessageHandler(req => req.Path switch
        {
            "/checksums.txt" => MockHttpResponse.Text(200, $"{expectedSha}  {assetName}\n"),
            "/" + assetName => new MockHttpResponse(200, tamperedBytes),
            _ => MockHttpResponse.Text(404, "not found"),
        });

        using var httpClient = mockHandler.CreateHttpClient();
        var manager = new RelayBinaryManager(httpClient);

        var ex = await Assert.ThrowsAsync<RelayDownloadException>(() =>
            manager.EnsureDownloadedAsync(new RelayDownloadRequest
            {
                DataDirectory = _tempRoot,
                Version = version,
                BaseUrl = mockHandler.BaseUri.ToString(),
                OsOverride = "linux",
                ArchOverride = "amd64",
            }));

        Assert.Equal("checksum_mismatch", ex.ErrorCode);

        var resolved = manager.ResolveBinaryPath(_tempRoot, version, "linux", "amd64");
        Assert.False(resolved.Exists);
        var targetDir = Path.GetDirectoryName(resolved.Path)!;
        if (Directory.Exists(targetDir))
        {
            Assert.Empty(Directory.GetFiles(targetDir));
        }
    }

    [Fact]
    public void RelayProcessRunner_BuildArguments_ForwardsAllRelayFlagsAccurately()
    {
        var args = RelayProcessRunner.BuildArguments(new RelayStartOptions
        {
            BinaryPath = "/usr/local/bin/mirror-relay",
            Listen = "127.0.0.1:8443",
            AgentsFile = "/var/lib/mirror/agents.json",
            TlsCert = "/etc/ssl/cert.pem",
            TlsKey = "/etc/ssl/key.pem",
            TrustedProxy = true,
            TrustedProxyCidrs = "10.0.0.0/8,127.0.0.1/32",
            PublicOrigin = "https://relay.example.com",
            AllowInsecureHttp = true,
            AutoRegister = false,
            MaxAgents = 32,
            ApiToken = "api_tok_secret",
        });

        Assert.Equal(
            [
                "serve",
                "--listen", "127.0.0.1:8443",
                "--agents-file", "/var/lib/mirror/agents.json",
                "--tls-cert", "/etc/ssl/cert.pem",
                "--tls-key", "/etc/ssl/key.pem",
                "--trusted-proxy",
                "--trusted-proxy-cidrs", "10.0.0.0/8,127.0.0.1/32",
                "--public-origin", "https://relay.example.com",
                "--allow-insecure-http",
                "--auto-register=false",
                "--max-agents", "32",
                "--api-token", "api_tok_secret",
            ],
            args);
    }

    [Fact]
    public async Task MirrorRelayStartCommand_MissingBinaryAndUncachedNoDownload_ReturnRuntimeError()
    {
        using var httpClient = new HttpClient();
        var binaryManager = new RelayBinaryManager(httpClient);
        var processRunner = new RelayProcessRunner();

        // 1. MirrorRelayStartCommand --binary with nonexistent file returns RuntimeError
        var startCommand = new MirrorRelayStartCommand(binaryManager, processRunner)
        {
            Binary = Path.Combine(_tempRoot, "does-not-exist-relay"),
        };
        var missingContext = new FakeCommandContext(OutputFormat.Text, tempRoot: _tempRoot);
        var missingExit = await startCommand.ExecuteAsync(missingContext);
        Assert.Equal(ExitCodes.RuntimeError, missingExit);
        Assert.Contains("binary_not_found", missingContext.OutputWriter.StderrText, StringComparison.Ordinal);

        // 2. MirrorRelayStartCommand --no-download fails cleanly when binary is not cached
        var noDownloadCommand = new MirrorRelayStartCommand(binaryManager, processRunner)
        {
            NoDownload = true,
            Version = "9.9.9",
        };
        var noDownloadContext = new FakeCommandContext(OutputFormat.Text, tempRoot: _tempRoot);
        var noDownloadExit = await noDownloadCommand.ExecuteAsync(noDownloadContext);
        Assert.Equal(ExitCodes.RuntimeError, noDownloadExit);
        Assert.Contains("mirror relay download", noDownloadContext.OutputWriter.StderrText, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task RelayProcessRunner_RealSubprocess_RoutesOutputToStderrAndCancelsCleanly()
    {
        var processRunner = new RelayProcessRunner();

        var (shellBinary, shortExitScript) = GetQuickExitBinary();
        var context = new FakeCommandContext(OutputFormat.Text, tempRoot: _tempRoot);

        // 1. --binary fallback launches process and routes stdout/stderr strictly to stderr (keeping stdout empty)
        var exitCode = await processRunner.RunAsync(
            new RelayStartOptions
            {
                BinaryPath = shellBinary,
                IncludeServeSubcommand = false,
                ExtraArguments = shortExitScript,
            },
            context.Output.StandardError);

        Assert.Equal(0, exitCode);
        Assert.Empty(context.OutputWriter.StdoutText);
        Assert.Contains("relay-mock-started", context.OutputWriter.StderrText, StringComparison.Ordinal);

        // 2. Cancellation kills running child process tree and returns ExitCodes.Cancelled (130)
        var (longBinary, longArgs) = GetSleepBinary();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        var cancelledExit = await processRunner.RunAsync(
            new RelayStartOptions
            {
                BinaryPath = longBinary,
                IncludeServeSubcommand = false,
                ExtraArguments = longArgs,
            },
            context.Output.StandardError,
            cts.Token);

        Assert.Equal(ExitCodes.Cancelled, cancelledExit);
    }

    [Fact]
    public async Task MirrorRelayCommands_PathDownloadAndStatus_SupportJsonAndText()
    {
        const string version = "0.1.0";
        const string assetName = "dotrack-plugin-mirror-relay-0.1.0-darwin-arm64";
        var binaryBytes = Encoding.UTF8.GetBytes("darwin-arm64-binary-payload");
        var expectedSha = Convert.ToHexString(SHA256.HashData(binaryBytes)).ToLowerInvariant();

        using var mockHandler = new InMemoryHttpMessageHandler(req => req.Path switch
        {
            "/checksums.txt" => MockHttpResponse.Text(200, $"{expectedSha}  {assetName}\n"),
            "/" + assetName => new MockHttpResponse(200, binaryBytes),
            "/healthz" => MockHttpResponse.Json(200, """{"status":"ok","mode":"http","version":"0.1.0","onlineAgents":3}"""),
            _ => MockHttpResponse.Text(404, "not found"),
        });

        using var httpClient = mockHandler.CreateHttpClient();
        var binaryManager = new RelayBinaryManager(httpClient);
        var relayHttpClient = new RelayHttpClient(httpClient);

        // Path before download (JSON)
        var pathCtxBefore = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var pathCmd = new MirrorRelayPathCommand(binaryManager) { Version = version, Os = "darwin", Arch = "arm64" };
        Assert.Equal(ExitCodes.Success, await pathCmd.ExecuteAsync(pathCtxBefore));
        using (var doc = JsonDocument.Parse(pathCtxBefore.OutputWriter.StdoutText))
        {
            Assert.False(doc.RootElement.GetProperty("exists").GetBoolean());
            Assert.Equal(assetName, doc.RootElement.GetProperty("assetName").GetString());
        }

        // Download (JSON)
        var dlCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var dlCmd = new MirrorRelayDownloadCommand(binaryManager)
        {
            Version = version,
            BaseUrl = mockHandler.BaseUri.ToString(),
            Os = "darwin",
            Arch = "arm64",
        };
        Assert.Equal(ExitCodes.Success, await dlCmd.ExecuteAsync(dlCtx));
        using (var doc = JsonDocument.Parse(dlCtx.OutputWriter.StdoutText))
        {
            Assert.True(doc.RootElement.GetProperty("downloaded").GetBoolean());
            Assert.Equal(expectedSha, doc.RootElement.GetProperty("sha256").GetString());
        }

        // Path after download (Text)
        var pathCtxAfter = new FakeCommandContext(OutputFormat.Text, tempRoot: _tempRoot);
        Assert.Equal(ExitCodes.Success, await pathCmd.ExecuteAsync(pathCtxAfter));
        Assert.Contains("Exists: true", pathCtxAfter.OutputWriter.StdoutText, StringComparison.Ordinal);

        // Status (JSON)
        var statusCtx = new FakeCommandContext(
            OutputFormat.Json,
            new Dictionary<string, string?> { [MirrorConfigurationKeys.RelayUrl] = mockHandler.BaseUri.ToString() },
            tempRoot: _tempRoot);
        var statusCmd = new MirrorRelayStatusCommand(relayHttpClient);
        Assert.Equal(ExitCodes.Success, await statusCmd.ExecuteAsync(statusCtx));
        using (var doc = JsonDocument.Parse(statusCtx.OutputWriter.StdoutText))
        {
            Assert.True(doc.RootElement.GetProperty("transportOk").GetBoolean());
            Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal("http", doc.RootElement.GetProperty("mode").GetString());
            Assert.Equal(3, doc.RootElement.GetProperty("onlineAgents").GetInt32());
        }
    }

    private static (string FileName, string[] Args) GetQuickExitBinary()
    {
        if (OperatingSystem.IsWindows())
        {
            return ("cmd.exe", ["/c", "echo relay-mock-started"]);
        }

        return ("/bin/sh", ["-c", "echo relay-mock-started"]);
    }

    private static (string FileName, string[] Args) GetSleepBinary()
    {
        if (OperatingSystem.IsWindows())
        {
            return ("cmd.exe", ["/c", "ping -n 30 127.0.0.1 >nul"]);
        }

        return ("/bin/sh", ["-c", "sleep 30"]);
    }
}
