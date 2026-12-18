using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DotRack.Abstractions.Commands;
using DotRack.Plugin.Mirror.Protocol;
using Xunit;

namespace DotRack.Plugin.Mirror.E2E.Tests;

/// <summary>
/// Real cross-process E2E verification for Phase 2 file transfer extensions (<c>mirror-file-transfer-ext</c>):
/// 1. Recursive directory upload and download (<c>-R</c>) with streaming Gzip (<c>-z</c>), E2EE, <c>--exclude</c>,
///    empty subdirectory preservation, default overwrite protection (<c>file_exists</c>), and <c>--overwrite</c>;
/// 2. Single-file streaming compression (<c>-z</c>) verifying wire savings + SHA-256 parity, auto-skip on <c>.zip</c>,
///    and <c>--compress-force</c>;
/// 3. <c>dotrack mirror cp</c> sugar for single files and recursive directories with Windows drive path safety.
/// </summary>
[Collection("MirrorE2E")]
public sealed class MirrorFileTransferExtE2ETests(MirrorE2EFixture fixture)
{
    [Fact]
    public async Task DirectoryRecursiveGzipE2ee_SingleFileCompress_AndMirrorCp_WorkEndToEnd()
    {
        var agentHome = await fixture.CreateIsolatedInstalledHomeAsync();
        var clientHome = await fixture.CreateIsolatedInstalledHomeAsync();
        var workDir = fixture.CreateTempDirectory("ftext-work");
        var localRoot = fixture.CreateTempDirectory("ftext-local");
        var agentsFile = Path.Combine(fixture.CreateTempDirectory("ftext-relay"), "agents.json");

        const string agentId = "file-ext-agent-01";
        await using var relay = await fixture.StartRelayAsync(
            "127.0.0.1:0",
            agentsFile,
            apiToken: "api_ftext_secret_token_01",
            autoRegister: true);

        await using var agentProc = fixture.StartDotRackBackground(
            agentHome,
            [
                "mirror", "setup", "agent",
                "-r", relay.BaseUrl,
                "-a", agentId,
                "--workdir", workDir,
                "--allow-cleartext-fallback",
                "--start",
            ]);

        var joinCodeLine = await agentProc.WaitForStderrMatchAsync(
            static line => line.Contains("One-time join code:", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20));
        var joinCode = Regex.Match(joinCodeLine, @"One-time join code:\s*([A-Z2-9]{4}-[A-Z2-9]{4})").Groups[1].Value;

        await agentProc.WaitForStderrMatchAsync(
            static line => line.Contains("[mirror:connected]", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20));

        var setupClient = await fixture.RunDotRackAsync(
            clientHome,
            [
                "mirror", "setup", "client",
                "-r", relay.BaseUrl,
                "-t", agentId,
                "--label", "FileExtClient",
                "--join-code", joinCode,
                "--allow-cleartext-fallback",
                "--timeout", "30",
                "--output", "json",
            ]);
        Assert.True(
            setupClient.ExitCode == ExitCodes.Success,
            $"setup client failed:\nSTDOUT:\n{setupClient.Stdout}\nSTDERR:\n{setupClient.Stderr}");

        // Build multi-level local directory with nested files, empty dir, compressible log, and excluded entries.
        var srcDir = Path.Combine(localRoot, "project");
        Directory.CreateDirectory(Path.Combine(srcDir, "sub", "nested"));
        Directory.CreateDirectory(Path.Combine(srcDir, "empty-dir"));
        Directory.CreateDirectory(Path.Combine(srcDir, ".git"));
        Directory.CreateDirectory(Path.Combine(srcDir, "node_modules", "pkg"));

        var readmeBytes = Encoding.UTF8.GetBytes("hello from mirror directory transfer\n");
        var nestedBytes = Encoding.UTF8.GetBytes("nested-content-v1");
        var bigLogBytes = CreateCompressibleTextBytes(1536 * 1024);

        await File.WriteAllBytesAsync(Path.Combine(srcDir, "README.txt"), readmeBytes);
        await File.WriteAllBytesAsync(Path.Combine(srcDir, "sub", "nested", "data.txt"), nestedBytes);
        await File.WriteAllBytesAsync(Path.Combine(srcDir, "sub", "app.log"), bigLogBytes);
        await File.WriteAllTextAsync(Path.Combine(srcDir, ".git", "config"), "ignored-git");
        await File.WriteAllTextAsync(Path.Combine(srcDir, "node_modules", "pkg", "index.js"), "ignored-node");
        await File.WriteAllTextAsync(Path.Combine(srcDir, "scratch.tmp"), "ignored-tmp");

        // 1. Recursive directory upload (`push -R -z --exclude`) with E2EE inherited from profile.
        var dirPush = await fixture.RunDotRackAsync(
            clientHome,
            [
                "mirror", "push", "-R", "-z",
                "--exclude", ".git",
                "--exclude", "node_modules/**",
                "--exclude", "*.tmp",
                "--no-progress",
                "--allow-cleartext-fallback",
                "--output", "json",
                srcDir, "remote-project",
            ]);
        Assert.True(
            dirPush.ExitCode == ExitCodes.Success,
            $"Directory push failed (exit {dirPush.ExitCode}):\nSTDOUT:\n{dirPush.Stdout}\nSTDERR:\n{dirPush.Stderr}");

        using (var doc = JsonDocument.Parse(dirPush.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("transportOk").GetBoolean());
            Assert.Equal("upload", doc.RootElement.GetProperty("direction").GetString());
            Assert.Equal("directory", doc.RootElement.GetProperty("entryType").GetString());
            Assert.Equal("gzip", doc.RootElement.GetProperty("compression").GetString());
            Assert.True(doc.RootElement.GetProperty("e2ee").GetBoolean());
            Assert.Equal(3, doc.RootElement.GetProperty("filesTransferred").GetInt32());
            var total = doc.RootElement.GetProperty("totalBytes").GetInt64();
            var wire = doc.RootElement.GetProperty("wireBytesTransferred").GetInt64();
            Assert.True(wire > 0 && wire < total / 5, $"Expected strong gzip compression ratio, got wire={wire}, total={total}");
        }

        var remoteTree = Path.Combine(workDir, "remote-project");
        Assert.Equal(readmeBytes, await File.ReadAllBytesAsync(Path.Combine(remoteTree, "README.txt")));
        Assert.Equal(nestedBytes, await File.ReadAllBytesAsync(Path.Combine(remoteTree, "sub", "nested", "data.txt")));
        Assert.Equal(ComputeSha256Hex(bigLogBytes), ComputeSha256Hex(await File.ReadAllBytesAsync(Path.Combine(remoteTree, "sub", "app.log"))));
        Assert.True(Directory.Exists(Path.Combine(remoteTree, "empty-dir")));
        Assert.False(Directory.Exists(Path.Combine(remoteTree, ".git")));
        Assert.False(Directory.Exists(Path.Combine(remoteTree, "node_modules")));
        Assert.False(File.Exists(Path.Combine(remoteTree, "scratch.tmp")));

        // 2. Directory overwrite guard: re-pushing without `--overwrite` fails with `file_exists`.
        var updatedNested = Encoding.UTF8.GetBytes("nested-content-v2-updated");
        await File.WriteAllBytesAsync(Path.Combine(srcDir, "sub", "nested", "data.txt"), updatedNested);

        var dirPushBlocked = await fixture.RunDotRackAsync(
            clientHome,
            [
                "mirror", "push", "-R",
                "--exclude", ".git",
                "--exclude", "node_modules/**",
                "--exclude", "*.tmp",
                "--no-progress",
                "--allow-cleartext-fallback",
                srcDir, "remote-project",
            ]);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, dirPushBlocked.ExitCode);
        Assert.Contains("[mirror:file_exists]", dirPushBlocked.Stderr, StringComparison.Ordinal);

        // With `--overwrite`, updated file replaces remote copy atomically.
        var dirPushOverwrite = await fixture.RunDotRackAsync(
            clientHome,
            [
                "mirror", "push", "-R", "-z", "--overwrite",
                "--exclude", ".git",
                "--exclude", "node_modules/**",
                "--exclude", "*.tmp",
                "--no-progress",
                "--allow-cleartext-fallback",
                "--output", "json",
                srcDir, "remote-project",
            ]);
        Assert.True(
            dirPushOverwrite.ExitCode == ExitCodes.Success,
            $"Directory push --overwrite failed:\nSTDOUT:\n{dirPushOverwrite.Stdout}\nSTDERR:\n{dirPushOverwrite.Stderr}");
        Assert.Equal(updatedNested, await File.ReadAllBytesAsync(Path.Combine(remoteTree, "sub", "nested", "data.txt")));

        // 3. Recursive directory download (`pull -R -z --exclude`) filters on Agent side.
        await File.WriteAllTextAsync(Path.Combine(remoteTree, "ignore-me.skip"), "remote-excluded");
        var pulledDir = Path.Combine(localRoot, "pulled-project");

        var dirPull = await fixture.RunDotRackAsync(
            clientHome,
            [
                "mirror", "pull", "-R", "-z",
                "--exclude", "*.skip",
                "--no-progress",
                "--allow-cleartext-fallback",
                "--output", "json",
                "remote-project", pulledDir,
            ]);
        Assert.True(
            dirPull.ExitCode == ExitCodes.Success,
            $"Directory pull failed:\nSTDOUT:\n{dirPull.Stdout}\nSTDERR:\n{dirPull.Stderr}");

        using (var doc = JsonDocument.Parse(dirPull.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("transportOk").GetBoolean());
            Assert.Equal("download", doc.RootElement.GetProperty("direction").GetString());
            Assert.Equal("directory", doc.RootElement.GetProperty("entryType").GetString());
            Assert.Equal("gzip", doc.RootElement.GetProperty("compression").GetString());
            Assert.Equal(3, doc.RootElement.GetProperty("filesTransferred").GetInt32());
        }

        Assert.Equal(updatedNested, await File.ReadAllBytesAsync(Path.Combine(pulledDir, "sub", "nested", "data.txt")));
        Assert.Equal(ComputeSha256Hex(bigLogBytes), ComputeSha256Hex(await File.ReadAllBytesAsync(Path.Combine(pulledDir, "sub", "app.log"))));
        Assert.True(Directory.Exists(Path.Combine(pulledDir, "empty-dir")));
        Assert.False(File.Exists(Path.Combine(pulledDir, "ignore-me.skip")));

        // 4. Single-file `-z` compression (large text compresses heavily; `.zip` auto-skips; `--compress-force` forces gzip).
        var logSrcPath = Path.Combine(localRoot, "single-big.log");
        await File.WriteAllBytesAsync(logSrcPath, bigLogBytes);
        var logSha = ComputeSha256Hex(bigLogBytes);

        var pushGz = await fixture.RunDotRackAsync(
            clientHome,
            [
                "mirror", "push", "-z", "--no-progress", "--allow-cleartext-fallback", "--output", "json",
                logSrcPath, "single-big.log",
            ]);
        Assert.True(pushGz.ExitCode == ExitCodes.Success, $"Single -z push failed:\n{pushGz.Stderr}");
        using (var doc = JsonDocument.Parse(pushGz.Stdout))
        {
            Assert.Equal("gzip", doc.RootElement.GetProperty("compression").GetString());
            Assert.Equal(logSha, doc.RootElement.GetProperty("sha256").GetString());
            var wire = doc.RootElement.GetProperty("wireBytesTransferred").GetInt64();
            Assert.True(wire > 0 && wire < bigLogBytes.Length / 5, $"Expected single-file gzip savings, wire={wire}");
        }

        Assert.Equal(logSha, ComputeSha256Hex(await File.ReadAllBytesAsync(Path.Combine(workDir, "single-big.log"))));

        var zipSrcPath = Path.Combine(localRoot, "archive.zip");
        var zipBytes = CreateCompressibleTextBytes(128 * 1024);
        await File.WriteAllBytesAsync(zipSrcPath, zipBytes);

        var pushZipAutoSkip = await fixture.RunDotRackAsync(
            clientHome,
            [
                "mirror", "push", "-z", "--no-progress", "--allow-cleartext-fallback", "--output", "json",
                zipSrcPath, "archive-auto.zip",
            ]);
        Assert.True(pushZipAutoSkip.ExitCode == ExitCodes.Success, $"Zip auto-skip push failed:\n{pushZipAutoSkip.Stderr}");
        using (var doc = JsonDocument.Parse(pushZipAutoSkip.Stdout))
        {
            Assert.Equal("none", doc.RootElement.GetProperty("compression").GetString());
        }

        var pushZipForce = await fixture.RunDotRackAsync(
            clientHome,
            [
                "mirror", "push", "-z", "--compress-force", "--no-progress", "--allow-cleartext-fallback", "--output", "json",
                zipSrcPath, "archive-forced.zip",
            ]);
        Assert.True(pushZipForce.ExitCode == ExitCodes.Success, $"Zip --compress-force push failed:\n{pushZipForce.Stderr}");
        using (var doc = JsonDocument.Parse(pushZipForce.Stdout))
        {
            Assert.Equal("gzip", doc.RootElement.GetProperty("compression").GetString());
        }

        // 5. `dotrack mirror cp` sugar (upload + download + recursive directory, preserving Windows drive paths).
        var cpSrcFile = Path.Combine(localRoot, "cp-input.txt");
        var cpContent = "CP_SUGAR_END_TO_END_OK";
        await File.WriteAllTextAsync(cpSrcFile, cpContent);

        var cpUp = await fixture.RunDotRackAsync(
            clientHome,
            [
                "mirror", "cp", "--no-progress", "--allow-cleartext-fallback", "--output", "json",
                cpSrcFile, $"{agentId}:cp-remote.txt",
            ]);
        Assert.True(cpUp.ExitCode == ExitCodes.Success, $"mirror cp upload failed:\nSTDOUT:\n{cpUp.Stdout}\nSTDERR:\n{cpUp.Stderr}");
        Assert.Equal(cpContent, await File.ReadAllTextAsync(Path.Combine(workDir, "cp-remote.txt")));

        var cpDownDest = Path.Combine(localRoot, "cp-downloaded.txt");
        var cpDown = await fixture.RunDotRackAsync(
            clientHome,
            [
                "mirror", "cp", "--no-progress", "--allow-cleartext-fallback", "--output", "json",
                $"{agentId}:cp-remote.txt", cpDownDest,
            ]);
        Assert.True(cpDown.ExitCode == ExitCodes.Success, $"mirror cp download failed:\nSTDOUT:\n{cpDown.Stdout}\nSTDERR:\n{cpDown.Stderr}");
        Assert.Equal(cpContent, await File.ReadAllTextAsync(cpDownDest));

        var cpDirUp = await fixture.RunDotRackAsync(
            clientHome,
            [
                "mirror", "cp", "-R", "-z",
                "--exclude", ".git",
                "--exclude", "node_modules/**",
                "--exclude", "*.tmp",
                "--no-progress",
                "--allow-cleartext-fallback",
                "--output", "json",
                srcDir, $"{agentId}:cp-project",
            ]);
        Assert.True(cpDirUp.ExitCode == ExitCodes.Success, $"mirror cp -R failed:\nSTDOUT:\n{cpDirUp.Stdout}\nSTDERR:\n{cpDirUp.Stderr}");
        Assert.Equal(updatedNested, await File.ReadAllBytesAsync(Path.Combine(workDir, "cp-project", "sub", "nested", "data.txt")));
    }

    private static byte[] CreateCompressibleTextBytes(int approxBytes)
    {
        var line = Encoding.UTF8.GetBytes("2026-12-18T12:00:00Z INFO dotrack-mirror transfer pipeline steady chunk verification line 0123456789\n");
        var ms = new MemoryStream(approxBytes + line.Length);
        while (ms.Length < approxBytes)
        {
            ms.Write(line, 0, line.Length);
        }

        return ms.ToArray();
    }

    private static string ComputeSha256Hex(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
}
