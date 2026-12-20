using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Plugin.Mirror.Agent;
using Dotrack.Plugin.Mirror.Commands;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Policy;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Security;
using Dotrack.Plugin.Mirror.Tests.TestHelpers;
using Dotrack.Plugin.Mirror.Transfer;
using Xunit;

namespace Dotrack.Plugin.Mirror.Tests;

public sealed class FileTransferExtTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "dotrack-mirror-ft-ext-tests", Guid.NewGuid().ToString("N"));

    public FileTransferExtTests()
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

    [Fact]
    public async Task DirectoryTransfer_UploadAndDownload_WithEmptyDirExcludesGzipAndE2ee_RoundTripsExactTree()
    {
        var agentWorkDir = Path.Combine(_tempRoot, "agent-work");
        var clientSrcDir = Path.Combine(_tempRoot, "client-src");
        var clientPullDir = Path.Combine(_tempRoot, "client-pull");
        Directory.CreateDirectory(agentWorkDir);
        Directory.CreateDirectory(clientSrcDir);

        // Multi-level tree with empty directory, compressible text, binary data, and excluded items
        Directory.CreateDirectory(Path.Combine(clientSrcDir, "src", "nested"));
        Directory.CreateDirectory(Path.Combine(clientSrcDir, "empty-sub", "deep-empty"));
        Directory.CreateDirectory(Path.Combine(clientSrcDir, ".git"));
        Directory.CreateDirectory(Path.Combine(clientSrcDir, "node_modules", "pkg"));
        Directory.CreateDirectory(Path.Combine(clientSrcDir, "logs"));

        var repeatedText = string.Concat(Enumerable.Repeat("mirror-directory-streaming-line-0123456789\n", 1500));
        await File.WriteAllTextAsync(Path.Combine(clientSrcDir, "README.md"), repeatedText, Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(clientSrcDir, "src", "nested", "app.cs"), "Console.WriteLine(\"ok\");\n", Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(clientSrcDir, "logs", "keep.txt"), "keep-me", Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(clientSrcDir, "logs", "debug.log"), "remote-download-exclude-me", Encoding.UTF8);

        // Excluded during upload
        await File.WriteAllTextAsync(Path.Combine(clientSrcDir, ".git", "HEAD"), "ref: refs/heads/main\n", Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(clientSrcDir, "node_modules", "pkg", "index.js"), "module.exports = {};\n", Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(clientSrcDir, "src", "scratch.tmp"), "temporary", Encoding.UTF8);

        var knownMtime = new DateTime(2026, 12, 18, 10, 30, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(Path.Combine(clientSrcDir, "README.md"), knownMtime);

        var agentKeys = Ed25519DeviceCrypto.GenerateKeyPair();
        await using var harness = new InMemoryFileTransferExtHarness(agentWorkDir, agentKeys);
        var runner = new MirrorFileTransferRunner(harness.Connector);

        // 1. Recursive upload with --compress + --e2ee + --exclude
        var pushCtx = harness.CreateClientContext(_tempRoot);
        var pushExit = await runner.ExecuteAsync(
            new MirrorFileTransferOptions
            {
                RelayBaseUri = new Uri("http://127.0.0.1:18080"),
                TargetAgentId = "ft-agent",
                Direction = MirrorProtocolConstants.FileDirectionUpload,
                LocalPath = clientSrcDir,
                RemotePath = "deployed/app",
                ClientDeviceId = harness.ClientDeviceId,
                DevicePrivateKeySeed = harness.ClientPrivateKeySeed,
                Recursive = true,
                Compress = true,
                Excludes = [".git", "node_modules/**", "*.tmp"],
                UseE2ee = true,
                PinnedAgentPublicKey = agentKeys.PublicKeyBase64Url,
                PinnedAgentDeviceId = "dev-ft-agent",
                ProgressMode = TransferProgressMode.Json,
            },
            pushCtx);

        Assert.Equal(ExitCodes.Success, pushExit);

        var remoteAppRoot = Path.Combine(agentWorkDir, "deployed", "app");
        Assert.True(File.Exists(Path.Combine(remoteAppRoot, "README.md")));
        Assert.Equal(repeatedText, await File.ReadAllTextAsync(Path.Combine(remoteAppRoot, "README.md"), Encoding.UTF8));
        Assert.Equal(knownMtime, File.GetLastWriteTimeUtc(Path.Combine(remoteAppRoot, "README.md")));
        Assert.True(File.Exists(Path.Combine(remoteAppRoot, "src", "nested", "app.cs")));
        Assert.True(File.Exists(Path.Combine(remoteAppRoot, "logs", "keep.txt")));
        Assert.True(File.Exists(Path.Combine(remoteAppRoot, "logs", "debug.log")));
        Assert.True(Directory.Exists(Path.Combine(remoteAppRoot, "empty-sub", "deep-empty")));

        // Excluded paths must not exist remotely
        Assert.False(Directory.Exists(Path.Combine(remoteAppRoot, ".git")));
        Assert.False(Directory.Exists(Path.Combine(remoteAppRoot, "node_modules")));
        Assert.False(File.Exists(Path.Combine(remoteAppRoot, "src", "scratch.tmp")));

        // Verify stdout pure single JSON + compression effectiveness + stderr NDJSON progress
        using (var doc = JsonDocument.Parse(pushCtx.OutputWriter.StdoutText))
        {
            var root = doc.RootElement;
            Assert.True(root.GetProperty("transportOk").GetBoolean());
            Assert.Equal("directory", root.GetProperty("entryType").GetString());
            Assert.Equal("gzip", root.GetProperty("compression").GetString());
            Assert.Equal(4, root.GetProperty("filesTransferred").GetInt32());
            Assert.True(root.GetProperty("e2ee").GetBoolean());
            var totalBytes = root.GetProperty("totalBytes").GetInt64();
            var wireBytes = root.GetProperty("wireBytesTransferred").GetInt64();
            Assert.True(wireBytes > 0 && wireBytes < totalBytes / 3, $"Expected gzip wireBytes ({wireBytes}) < totalBytes/3 ({totalBytes / 3}).");
        }

        var progressStderr = Encoding.UTF8.GetString(pushCtx.StreamsImpl.StderrBytes).Trim();
        Assert.NotEmpty(progressStderr);
        foreach (var line in progressStderr.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var evt = JsonDocument.Parse(line);
            Assert.Equal("progress", evt.RootElement.GetProperty("event").GetString());
            Assert.Equal("directory", evt.RootElement.GetProperty("entryType").GetString());
            Assert.Equal("gzip", evt.RootElement.GetProperty("compression").GetString());
        }

        // 2. Recursive download back with remote --exclude "*.log" + gzip + E2EE
        var pullCtx = harness.CreateClientContext(_tempRoot);
        var pullExit = await runner.ExecuteAsync(
            new MirrorFileTransferOptions
            {
                RelayBaseUri = new Uri("http://127.0.0.1:18080"),
                TargetAgentId = "ft-agent",
                Direction = MirrorProtocolConstants.FileDirectionDownload,
                LocalPath = clientPullDir,
                RemotePath = "deployed/app",
                ClientDeviceId = harness.ClientDeviceId,
                DevicePrivateKeySeed = harness.ClientPrivateKeySeed,
                Recursive = true,
                Compress = true,
                Excludes = ["*.log"],
                UseE2ee = true,
                PinnedAgentPublicKey = agentKeys.PublicKeyBase64Url,
                PinnedAgentDeviceId = "dev-ft-agent",
                ProgressMode = TransferProgressMode.Disabled,
            },
            pullCtx);

        Assert.Equal(ExitCodes.Success, pullExit);
        Assert.True(File.Exists(Path.Combine(clientPullDir, "README.md")));
        Assert.Equal(repeatedText, await File.ReadAllTextAsync(Path.Combine(clientPullDir, "README.md"), Encoding.UTF8));
        Assert.True(File.Exists(Path.Combine(clientPullDir, "src", "nested", "app.cs")));
        Assert.True(File.Exists(Path.Combine(clientPullDir, "logs", "keep.txt")));
        Assert.False(File.Exists(Path.Combine(clientPullDir, "logs", "debug.log")));
        Assert.True(Directory.Exists(Path.Combine(clientPullDir, "empty-sub", "deep-empty")));

        using (var doc = JsonDocument.Parse(pullCtx.OutputWriter.StdoutText))
        {
            var root = doc.RootElement;
            Assert.True(root.GetProperty("transportOk").GetBoolean());
            Assert.Equal("directory", root.GetProperty("entryType").GetString());
            Assert.Equal("gzip", root.GetProperty("compression").GetString());
            Assert.Equal(3, root.GetProperty("filesTransferred").GetInt32());
            Assert.True(root.GetProperty("wireBytesTransferred").GetInt64() < root.GetProperty("totalBytes").GetInt64() / 3);
        }
    }

    [Fact]
    public async Task DirectoryArchiveStreamer_TarSlipAndForbiddenEntries_AreStrictlyRejected()
    {
        var destRoot = Path.Combine(_tempRoot, "tar-slip-dest");
        Directory.CreateDirectory(destRoot);

        // 1. Absolute path (/etc/passwd)
        using (var absTar = BuildSingleRegularFileTar("/etc/passwd", "root:x:0:0"u8.ToArray()))
        {
            var ex = await Assert.ThrowsAsync<MirrorProtocolException>(() =>
                DirectoryArchiveStreamer.ExtractDirectoryFromStreamAsync(absTar, destRoot, useGzip: false, overwrite: true));
            Assert.Equal(MirrorErrorCodes.PathDenied, ex.ErrorCode);
        }

        // 2. Parent traversal (../escape.txt and sub/../../escape.txt)
        foreach (var evilPath in new[] { "../escape.txt", "sub/../../escape.txt", @"sub\..\..\escape.txt" })
        {
            using var travTar = BuildSingleRegularFileTar(evilPath, "evil"u8.ToArray());
            var ex = await Assert.ThrowsAsync<MirrorProtocolException>(() =>
                DirectoryArchiveStreamer.ExtractDirectoryFromStreamAsync(travTar, destRoot, useGzip: false, overwrite: true));
            Assert.Equal(MirrorErrorCodes.PathDenied, ex.ErrorCode);
        }

        Assert.False(File.Exists(Path.Combine(_tempRoot, "escape.txt")));

        // 3. Windows drive prefix (C:\evil.txt and D:/evil.txt)
        foreach (var drivePath in new[] { @"C:\evil.txt", "D:/evil.txt", "./C:/evil.txt" })
        {
            using var driveTar = BuildSingleRegularFileTar(drivePath, "evil"u8.ToArray());
            var ex = await Assert.ThrowsAsync<MirrorProtocolException>(() =>
                DirectoryArchiveStreamer.ExtractDirectoryFromStreamAsync(driveTar, destRoot, useGzip: false, overwrite: true));
            Assert.Equal(MirrorErrorCodes.PathDenied, ex.ErrorCode);
        }

        // 4. Symbolic link entry
        using (var symTar = new MemoryStream())
        {
            await using (var writer = new TarWriter(symTar, TarEntryFormat.Pax, leaveOpen: true))
            {
                var link = new PaxTarEntry(TarEntryType.SymbolicLink, "link-out")
                {
                    LinkName = "/etc/shadow",
                };
                await writer.WriteEntryAsync(link);
            }

            symTar.Position = 0;
            var ex = await Assert.ThrowsAsync<MirrorProtocolException>(() =>
                DirectoryArchiveStreamer.ExtractDirectoryFromStreamAsync(symTar, destRoot, useGzip: false, overwrite: true));
            Assert.Equal(MirrorErrorCodes.PathDenied, ex.ErrorCode);
        }

        // 5. Hard link entry
        using (var hardTar = new MemoryStream())
        {
            await using (var writer = new TarWriter(hardTar, TarEntryFormat.Pax, leaveOpen: true))
            {
                var link = new PaxTarEntry(TarEntryType.HardLink, "hard-out")
                {
                    LinkName = "../secret.txt",
                };
                await writer.WriteEntryAsync(link);
            }

            hardTar.Position = 0;
            var ex = await Assert.ThrowsAsync<MirrorProtocolException>(() =>
                DirectoryArchiveStreamer.ExtractDirectoryFromStreamAsync(hardTar, destRoot, useGzip: false, overwrite: true));
            Assert.Equal(MirrorErrorCodes.PathDenied, ex.ErrorCode);
        }

        // 6. Exceeds maxTotalBytes limit
        using (var bigTar = BuildSingleRegularFileTar("big.bin", new byte[4096]))
        {
            var ex = await Assert.ThrowsAsync<MirrorProtocolException>(() =>
                DirectoryArchiveStreamer.ExtractDirectoryFromStreamAsync(bigTar, destRoot, useGzip: false, overwrite: true, maxTotalBytes: 1024));
            Assert.Equal(MirrorErrorCodes.FileTooLarge, ex.ErrorCode);
        }

        Assert.Empty(Directory.GetFileSystemEntries(destRoot));
    }

    [Fact]
    public async Task DirectoryTransfer_OverwriteFalse_RejectsExistingFile_AndOverwriteTrue_Replaces()
    {
        var agentWorkDir = Path.Combine(_tempRoot, "agent-ow");
        var clientSrcDir = Path.Combine(_tempRoot, "client-ow");
        Directory.CreateDirectory(agentWorkDir);
        Directory.CreateDirectory(clientSrcDir);

        var localFile = Path.Combine(clientSrcDir, "config.json");
        await File.WriteAllTextAsync(localFile, "{\"v\":1}", Encoding.UTF8);

        var agentKeys = Ed25519DeviceCrypto.GenerateKeyPair();
        await using var harness = new InMemoryFileTransferExtHarness(agentWorkDir, agentKeys);
        var runner = new MirrorFileTransferRunner(harness.Connector);

        // Initial upload succeeds
        var ctx1 = harness.CreateClientContext(_tempRoot);
        Assert.Equal(
            ExitCodes.Success,
            await runner.ExecuteAsync(
                new MirrorFileTransferOptions
                {
                    RelayBaseUri = new Uri("http://127.0.0.1:18080"),
                    TargetAgentId = "ft-agent",
                    Direction = MirrorProtocolConstants.FileDirectionUpload,
                    LocalPath = clientSrcDir,
                    RemotePath = "cfg",
                    ClientDeviceId = harness.ClientDeviceId,
                    DevicePrivateKeySeed = harness.ClientPrivateKeySeed,
                    Recursive = true,
                    Overwrite = false,
                    ProgressMode = TransferProgressMode.Disabled,
                },
                ctx1));

        // Update local content and re-upload without --overwrite -> rejected with file_exists
        await File.WriteAllTextAsync(localFile, "{\"v\":2}", Encoding.UTF8);
        var ctx2 = harness.CreateClientContext(_tempRoot);
        var exit2 = await runner.ExecuteAsync(
            new MirrorFileTransferOptions
            {
                RelayBaseUri = new Uri("http://127.0.0.1:18080"),
                TargetAgentId = "ft-agent",
                Direction = MirrorProtocolConstants.FileDirectionUpload,
                LocalPath = clientSrcDir,
                RemotePath = "cfg",
                ClientDeviceId = harness.ClientDeviceId,
                DevicePrivateKeySeed = harness.ClientPrivateKeySeed,
                Recursive = true,
                Overwrite = false,
                ProgressMode = TransferProgressMode.Disabled,
            },
            ctx2);

        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, exit2);
        using (var doc = JsonDocument.Parse(ctx2.OutputWriter.StdoutText))
        {
            Assert.False(doc.RootElement.GetProperty("transportOk").GetBoolean());
            Assert.Equal(MirrorErrorCodes.FileExists, doc.RootElement.GetProperty("errorCode").GetString());
        }

        // Original remote file untouched
        var remoteFile = Path.Combine(agentWorkDir, "cfg", "config.json");
        Assert.Equal("{\"v\":1}", await File.ReadAllTextAsync(remoteFile, Encoding.UTF8));

        // Re-upload with --overwrite -> succeeds and updates file
        var ctx3 = harness.CreateClientContext(_tempRoot);
        Assert.Equal(
            ExitCodes.Success,
            await runner.ExecuteAsync(
                new MirrorFileTransferOptions
                {
                    RelayBaseUri = new Uri("http://127.0.0.1:18080"),
                    TargetAgentId = "ft-agent",
                    Direction = MirrorProtocolConstants.FileDirectionUpload,
                    LocalPath = clientSrcDir,
                    RemotePath = "cfg",
                    ClientDeviceId = harness.ClientDeviceId,
                    DevicePrivateKeySeed = harness.ClientPrivateKeySeed,
                    Recursive = true,
                    Overwrite = true,
                    ProgressMode = TransferProgressMode.Disabled,
                },
                ctx3));

        Assert.Equal("{\"v\":2}", await File.ReadAllTextAsync(remoteFile, Encoding.UTF8));
    }

    [Fact]
    public async Task SingleFileCompression_LargeTextCompressesWithE2ee_AndAutoSkipsZipUnlessForced()
    {
        var agentWorkDir = Path.Combine(_tempRoot, "agent-gz");
        var clientWorkDir = Path.Combine(_tempRoot, "client-gz");
        Directory.CreateDirectory(agentWorkDir);
        Directory.CreateDirectory(clientWorkDir);

        // 512 KiB highly compressible log text
        var logBytes = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("2026-12-18T12:00:00Z INFO mirror-transfer-compressible-line-payload\n", 8000)));
        var expectedLogSha = Convert.ToHexString(SHA256.HashData(logBytes)).ToLowerInvariant();
        var localLog = Path.Combine(clientWorkDir, "service.log");
        await File.WriteAllBytesAsync(localLog, logBytes);

        // Incompressible extension (.zip)
        var zipBytes = Encoding.UTF8.GetBytes(new string('A', 65_536));
        var expectedZipSha = Convert.ToHexString(SHA256.HashData(zipBytes)).ToLowerInvariant();
        var localZip = Path.Combine(clientWorkDir, "bundle.zip");
        await File.WriteAllBytesAsync(localZip, zipBytes);

        var agentKeys = Ed25519DeviceCrypto.GenerateKeyPair();
        await using var harness = new InMemoryFileTransferExtHarness(agentWorkDir, agentKeys);
        var runner = new MirrorFileTransferRunner(harness.Connector);

        // 1. Upload compressible .log with --compress + --e2ee
        var pushLogCtx = harness.CreateClientContext(_tempRoot);
        Assert.Equal(
            ExitCodes.Success,
            await runner.ExecuteAsync(
                new MirrorFileTransferOptions
                {
                    RelayBaseUri = new Uri("http://127.0.0.1:18080"),
                    TargetAgentId = "ft-agent",
                    Direction = MirrorProtocolConstants.FileDirectionUpload,
                    LocalPath = localLog,
                    RemotePath = "service.log",
                    ClientDeviceId = harness.ClientDeviceId,
                    DevicePrivateKeySeed = harness.ClientPrivateKeySeed,
                    Compress = true,
                    UseE2ee = true,
                    PinnedAgentPublicKey = agentKeys.PublicKeyBase64Url,
                    PinnedAgentDeviceId = "dev-ft-agent",
                    ProgressMode = TransferProgressMode.Disabled,
                },
                pushLogCtx));

        Assert.Equal(logBytes, await File.ReadAllBytesAsync(Path.Combine(agentWorkDir, "service.log")));
        using (var doc = JsonDocument.Parse(pushLogCtx.OutputWriter.StdoutText))
        {
            var root = doc.RootElement;
            Assert.True(root.GetProperty("transportOk").GetBoolean());
            Assert.Equal("gzip", root.GetProperty("compression").GetString());
            Assert.Equal(expectedLogSha, root.GetProperty("sha256").GetString());
            Assert.Equal(logBytes.Length, root.GetProperty("totalBytes").GetInt64());
            var wire = root.GetProperty("wireBytesTransferred").GetInt64();
            Assert.True(wire > 0 && wire < logBytes.Length / 10, $"Expected heavy compression: wire={wire}, raw={logBytes.Length}.");
        }

        // 2. Download .log back with --compress + --e2ee
        var downloadedLog = Path.Combine(clientWorkDir, "service-downloaded.log");
        var pullLogCtx = harness.CreateClientContext(_tempRoot);
        Assert.Equal(
            ExitCodes.Success,
            await runner.ExecuteAsync(
                new MirrorFileTransferOptions
                {
                    RelayBaseUri = new Uri("http://127.0.0.1:18080"),
                    TargetAgentId = "ft-agent",
                    Direction = MirrorProtocolConstants.FileDirectionDownload,
                    LocalPath = downloadedLog,
                    RemotePath = "service.log",
                    ClientDeviceId = harness.ClientDeviceId,
                    DevicePrivateKeySeed = harness.ClientPrivateKeySeed,
                    Compress = true,
                    UseE2ee = true,
                    PinnedAgentPublicKey = agentKeys.PublicKeyBase64Url,
                    PinnedAgentDeviceId = "dev-ft-agent",
                    ProgressMode = TransferProgressMode.Disabled,
                },
                pullLogCtx));

        Assert.Equal(logBytes, await File.ReadAllBytesAsync(downloadedLog));
        using (var doc = JsonDocument.Parse(pullLogCtx.OutputWriter.StdoutText))
        {
            var root = doc.RootElement;
            Assert.Equal("gzip", root.GetProperty("compression").GetString());
            Assert.Equal(expectedLogSha, root.GetProperty("sha256").GetString());
            Assert.True(root.GetProperty("wireBytesTransferred").GetInt64() < logBytes.Length / 10);
        }

        // 3. Upload .zip with --compress (without --compress-force) -> auto-downgrades to compression="none"
        var pushZipSkipCtx = harness.CreateClientContext(_tempRoot);
        Assert.Equal(
            ExitCodes.Success,
            await runner.ExecuteAsync(
                new MirrorFileTransferOptions
                {
                    RelayBaseUri = new Uri("http://127.0.0.1:18080"),
                    TargetAgentId = "ft-agent",
                    Direction = MirrorProtocolConstants.FileDirectionUpload,
                    LocalPath = localZip,
                    RemotePath = "bundle-skip.zip",
                    ClientDeviceId = harness.ClientDeviceId,
                    DevicePrivateKeySeed = harness.ClientPrivateKeySeed,
                    Compress = true,
                    CompressForce = false,
                    ProgressMode = TransferProgressMode.Disabled,
                },
                pushZipSkipCtx));

        using (var doc = JsonDocument.Parse(pushZipSkipCtx.OutputWriter.StdoutText))
        {
            Assert.Equal("none", doc.RootElement.GetProperty("compression").GetString());
            Assert.Equal(expectedZipSha, doc.RootElement.GetProperty("sha256").GetString());
            Assert.Equal(zipBytes.Length, doc.RootElement.GetProperty("wireBytesTransferred").GetInt64());
        }

        // 4. Upload .zip with --compress-force -> forces compression="gzip"
        var pushZipForceCtx = harness.CreateClientContext(_tempRoot);
        Assert.Equal(
            ExitCodes.Success,
            await runner.ExecuteAsync(
                new MirrorFileTransferOptions
                {
                    RelayBaseUri = new Uri("http://127.0.0.1:18080"),
                    TargetAgentId = "ft-agent",
                    Direction = MirrorProtocolConstants.FileDirectionUpload,
                    LocalPath = localZip,
                    RemotePath = "bundle-forced.zip",
                    ClientDeviceId = harness.ClientDeviceId,
                    DevicePrivateKeySeed = harness.ClientPrivateKeySeed,
                    Compress = true,
                    CompressForce = true,
                    ProgressMode = TransferProgressMode.Disabled,
                },
                pushZipForceCtx));

        using (var doc = JsonDocument.Parse(pushZipForceCtx.OutputWriter.StdoutText))
        {
            Assert.Equal("gzip", doc.RootElement.GetProperty("compression").GetString());
            Assert.Equal(expectedZipSha, doc.RootElement.GetProperty("sha256").GetString());
            Assert.True(doc.RootElement.GetProperty("wireBytesTransferred").GetInt64() < zipBytes.Length / 10);
        }
    }

    [Fact]
    public async Task MirrorCpPathParser_AndMirrorCpCommand_HandleWindowsDrivesAndEndToEndRouting()
    {
        // Windows drive paths & URIs must NEVER be misclassified as remote endpoints
        foreach (var localPath in new[] { @"C:\work\a.txt", "D:/work/b.txt", "E:rel.txt", "./local/file.txt", "/var/tmp/x", "https://example.com/file" })
        {
            var ep = MirrorCpPathParser.ParseEndpoint(localPath);
            Assert.False(ep.IsRemote, $"Expected '{localPath}' to be parsed as local.");
            Assert.Null(ep.AgentId);
        }

        var remoteEp = MirrorCpPathParser.ParseEndpoint("build-linux-01:/workspace/dist");
        Assert.True(remoteEp.IsRemote);
        Assert.Equal("build-linux-01", remoteEp.AgentId);
        Assert.Equal("/workspace/dist", remoteEp.Path);

        // Local -> local and remote -> remote and conflicting --target must throw CommandUsageException (host maps to exit code 2)
        var bothLocal = Assert.Throws<CommandUsageException>(() =>
            MirrorCpPathParser.ResolvePair(@"C:\src\a.txt", @"D:\dst\b.txt", explicitTargetOption: null));
        Assert.Equal("mirror cp", bothLocal.CommandName);

        var bothRemote = Assert.Throws<CommandUsageException>(() =>
            MirrorCpPathParser.ResolvePair("node-a:/a.txt", "node-b:/b.txt", explicitTargetOption: null));
        Assert.Equal("mirror cp", bothRemote.CommandName);

        var conflictTarget = Assert.Throws<CommandUsageException>(() =>
            MirrorCpPathParser.ResolvePair(@"C:\src\a.txt", "node-a:/dst/a.txt", explicitTargetOption: "node-b"));
        Assert.Contains("--target", conflictTarget.Message, StringComparison.Ordinal);

        // End-to-end MirrorCpCommand execution: local dir -> ft-agent:cp-dir -> local copy
        var agentWorkDir = Path.Combine(_tempRoot, "agent-cp");
        var localSrcDir = Path.Combine(_tempRoot, "cp-src");
        var localDstDir = Path.Combine(_tempRoot, "cp-dst");
        Directory.CreateDirectory(agentWorkDir);
        Directory.CreateDirectory(localSrcDir);
        await File.WriteAllTextAsync(Path.Combine(localSrcDir, "hello.txt"), "hello-from-cp", Encoding.UTF8);

        var identityStore = new DeviceIdentityStore();
        var trustStore = new TrustedDeviceStore();
        var ctxUp = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var clientId = identityStore.EnsureInitialized(ctxUp.Paths.DataDirectory, ctxUp.Secrets, new DeviceInitOptions { AllowCleartextFallback = true }).Identity;
        var clientKeys = Ed25519DeviceCrypto.FromSeedBase64Url(identityStore.TryGetPrivateKeySeed(ctxUp.Secrets)!);

        var agentKeys = Ed25519DeviceCrypto.GenerateKeyPair();
        await using var harness = new InMemoryFileTransferExtHarness(
            agentWorkDir,
            agentKeys,
            clientDeviceId: clientId.DeviceId,
            clientKeys: clientKeys);
        var runner = new MirrorFileTransferRunner(harness.Connector);
        ctxUp.SecretStore.SetSecret(
            MirrorProtocolConstants.SecretStoreScope,
            MirrorSecretKeys.BuildDeviceGrantTokenKey("ft-agent"),
            harness.DeviceToken);

        var cpUpload = new MirrorCpCommand(runner, identityStore, trustStore)
        {
            Source = localSrcDir,
            Destination = "ft-agent:cp-remote",
            Relay = "http://127.0.0.1:18080",
            Recursive = true,
            Compress = true,
            NoE2ee = true,
            NoProgress = true,
        };
        Assert.Equal(ExitCodes.Success, await cpUpload.ExecuteAsync(ctxUp));
        Assert.Equal("hello-from-cp", await File.ReadAllTextAsync(Path.Combine(agentWorkDir, "cp-remote", "hello.txt"), Encoding.UTF8));

        var ctxDown = new FakeCommandContext(OutputFormat.Json, secretStore: ctxUp.SecretStore, tempRoot: _tempRoot);
        var cpDownload = new MirrorCpCommand(runner, identityStore, trustStore)
        {
            Source = "ft-agent:cp-remote",
            Destination = localDstDir,
            Relay = "http://127.0.0.1:18080",
            Recursive = true,
            Compress = true,
            NoE2ee = true,
            NoProgress = true,
        };
        Assert.Equal(ExitCodes.Success, await cpDownload.ExecuteAsync(ctxDown));
        Assert.Equal("hello-from-cp", await File.ReadAllTextAsync(Path.Combine(localDstDir, "hello.txt"), Encoding.UTF8));
    }

    [Fact]
    public void TransferGlobMatcher_AndProgressReporter_FormatDirectoryAndCompressionCleanly()
    {
        var matcher = new TransferGlobMatcher([".git", "node_modules/**", "*.tmp", "build/"], ignoreCase: false);
        Assert.True(matcher.IsExcluded(".git", isDirectory: true));
        Assert.True(matcher.IsExcluded(".git/config", isDirectory: false));
        Assert.True(matcher.IsExcluded("sub/.git/HEAD", isDirectory: false));
        Assert.True(matcher.IsExcluded("node_modules", isDirectory: true));
        Assert.True(matcher.IsExcluded("node_modules/pkg/index.js", isDirectory: false));
        Assert.True(matcher.IsExcluded("src/cache.tmp", isDirectory: false));
        Assert.True(matcher.IsExcluded("build", isDirectory: true));
        Assert.True(matcher.IsExcluded("build/out.dll", isDirectory: false));
        Assert.False(matcher.IsExcluded("src/app.cs", isDirectory: false));
        Assert.False(matcher.IsExcluded("build", isDirectory: false));

        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var nonTtyWriter = new StringWriter { NewLine = "\n" };
        using (var reporter = new TransferProgressReporter(
            ownedStderrStream: null,
            writer: nonTtyWriter,
            resolvedMode: TransferProgressMode.NonTty,
            direction: MirrorProtocolConstants.FileDirectionUpload,
            totalBytes: 100_000,
            resumedFrom: 0,
            e2ee: true,
            utcNow: () => now,
            entryType: MirrorProtocolConstants.FileEntryTypeDirectory,
            fileCount: 5,
            compression: MirrorProtocolConstants.FileCompressionGzip))
        {
            reporter.Report(50_000, force: true, filesCompleted: 2);
            reporter.Complete(100_000, succeeded: true, filesCompleted: 5);
        }

        var text = nonTtyWriter.ToString();
        Assert.DoesNotContain('\r', text);
        Assert.Contains("(2/5 files)", text);
        Assert.Contains("(5/5 files)", text);
        Assert.Contains("(gzip, E2EE)", text);
    }

    private static MemoryStream BuildSingleRegularFileTar(string entryName, byte[] content)
    {
        var ms = new MemoryStream();
        using (var writer = new TarWriter(ms, TarEntryFormat.Pax, leaveOpen: true))
        {
            using var data = new MemoryStream(content);
            var entry = new PaxTarEntry(TarEntryType.RegularFile, entryName)
            {
                DataStream = data,
            };
            writer.WriteEntry(entry);
        }

        ms.Position = 0;
        return ms;
    }

    private sealed class InMemoryFileTransferExtHarness : IAsyncDisposable
    {
        private readonly string _agentWorkDir;
        private readonly Ed25519DeviceKeyPair _agentKeys;
        private readonly TestAuthorizedDeviceFixture _auth;
        private readonly AgentPolicyConfig? _policy;
        private readonly List<IAsyncDisposable> _disposables = [];

        public InMemoryFileTransferExtHarness(
            string agentWorkDir,
            Ed25519DeviceKeyPair agentKeys,
            AgentPolicyConfig? policy = null,
            string? clientDeviceId = null,
            Ed25519DeviceKeyPair? clientKeys = null)
        {
            _agentWorkDir = agentWorkDir;
            _agentKeys = agentKeys;
            _policy = policy;
            var authDataDir = Path.Combine(agentWorkDir, ".test-auth-data");
            Directory.CreateDirectory(authDataDir);
            _auth = TestDeviceAuthHelper.CreateAuthorizedDevice(
                authDataDir,
                "ft-agent",
                clientDeviceId: clientDeviceId ?? "dev-ftextclient01",
                agentDeviceId: "dev-ft-agent",
                agentKeys: agentKeys,
                clientKeys: clientKeys);
            Connector = new FakeWebSocketConnector(ConnectAsync);
        }

        public IMirrorWebSocketConnector Connector { get; }

        public string ClientDeviceId => _auth.ClientDeviceId;

        public string ClientPrivateKeySeed => _auth.ClientKeys.SeedBase64Url;

        public string DeviceToken => _auth.DeviceToken;

        public FakeCommandContext CreateClientContext(string tempRoot)
        {
            var ctx = new FakeCommandContext(OutputFormat.Json, tempRoot: tempRoot);
            ctx.SecretStore.SetSecret(
                MirrorProtocolConstants.SecretStoreScope,
                MirrorSecretKeys.BuildDeviceGrantTokenKey("ft-agent"),
                _auth.DeviceToken);
            return ctx;
        }

        private Task<MirrorWebSocketFrameChannel> ConnectAsync(Uri uri, CancellationToken cancellationToken)
        {
            _ = uri;
            _ = cancellationToken;
            var (clientWs, agentWs) = InMemoryWebSocket.CreatePair();
            var agentChannel = new MirrorWebSocketFrameChannel(agentWs);
            var sender = new PrioritizedFrameSender(agentChannel);
            var diag = new StringWriter();

            var options = new AgentExecutionOptions
            {
                AgentId = "ft-agent",
                Generation = 1,
                DefaultWorkDir = _agentWorkDir,
                DeviceAuthService = _auth.DeviceAuth,
                PolicyEvaluator = new AgentPolicyEvaluator(_policy),
                AgentDeviceId = "dev-ft-agent",
                AgentPublicKey = _agentKeys.PublicKeyBase64Url,
                AgentPrivateKeySeed = _agentKeys.SeedBase64Url,
            };

            var executor = new RemoteProcessExecutor(options, sender, diag);
            var handler = new AgentFileTransferHandler(options, sender, executor.AuthorizeCredentials, diag);
            _disposables.Add(handler);
            _disposables.Add(executor);
            _disposables.Add(sender);
            _disposables.Add(agentChannel);

            _ = Task.Run(async () =>
            {
                try
                {
                    while (true)
                    {
                        var frame = await agentChannel.ReceiveFrameAsync(CancellationToken.None);
                        if (frame is null)
                        {
                            break;
                        }

                        switch (frame.Value.Type)
                        {
                            case MirrorFrameType.FileOpen:
                                handler.HandleFileOpen(frame.Value.StreamId, frame.Value.DecodeJsonPayload<FileOpenPayload>());
                                break;
                            case MirrorFrameType.FileChunk:
                            case MirrorFrameType.FileDone:
                                handler.HandleIncomingFrame(frame.Value);
                                break;
                            case MirrorFrameType.StreamWindow:
                                handler.TryHandleStreamWindow(frame.Value.StreamId, frame.Value.DecodeJsonPayload<StreamWindowPayload>().DeltaBytes);
                                break;
                            case MirrorFrameType.StreamReset:
                                var reset = frame.Value.Payload.IsEmpty ? null : frame.Value.DecodeJsonPayload<StreamResetPayload>();
                                handler.TryHandleStreamReset(frame.Value.StreamId, reset);
                                break;
                        }
                    }
                }
                catch
                {
                    // Connection closed at end of test.
                }
            }, CancellationToken.None);

            return Task.FromResult(new MirrorWebSocketFrameChannel(clientWs));
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var d in _disposables)
            {
                try
                {
                    await d.DisposeAsync();
                }
                catch
                {
                    // Best-effort cleanup.
                }
            }
        }
    }
}
