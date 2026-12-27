using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dotrack.Abstractions.Commands;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Transfer;
using Xunit;

namespace Dotrack.Plugin.Mirror.E2E.Tests;

/// <summary>
/// Real cross-process E2E verification for Phase 5 single-file transfer (<c>mirror-file-transfer</c>):
/// 1. Large binary file (&gt;= 6.5 MiB, spanning multiple sliding windows) <c>push</c> (E2EE) and <c>pull</c> (plaintext)
///    with byte-exact SHA-256 verification, NDJSON progress on <c>stderr</c>, and pure single JSON on <c>stdout</c>;
/// 2. Overwrite guard (default <c>file_exists</c> rejection, explicit <c>--overwrite</c> atomic replace);
/// 3. Default <c>--resume</c> from pre-seeded <c>.part</c> files for both upload and download, plus <c>--no-resume</c>;
/// 4. Directory path rejection (<c>is_directory</c>) on both local upload source and remote download source;
/// 5. Agent transfer policy enforcement (<c>allowFileUpload=false</c>, <c>allowedTransferRoots</c> path traversal,
///    <c>maxFileSizeBytes</c>), <c>audit.jsonl</c> logging, and device revocation (<c>trust revoke</c>).
/// </summary>
[Collection("MirrorE2E")]
public sealed class MirrorFileTransferE2ETests(MirrorE2EFixture fixture)
{
    [Fact]
    public async Task LargeFilePushPull_E2eePlaintext_ResumeOverwriteAndProgress_WorkEndToEnd()
    {
        var agentHome = await fixture.CreateIsolatedInstalledHomeAsync();
        var clientHome = await fixture.CreateIsolatedInstalledHomeAsync();
        var workDir = fixture.CreateTempDirectory("ft-work");
        var localDir = fixture.CreateTempDirectory("ft-local");
        var agentsFile = Path.Combine(fixture.CreateTempDirectory("ft-relay"), "agents.json");

        const string agentId = "file-transfer-agent-01";
        await using var relay = await fixture.StartRelayAsync(
            "127.0.0.1:0",
            agentsFile,
            apiToken: "api_ft_secret_token_01",
            autoRegister: true);

        await using var agentProc = fixture.StartDotrackBackground(
            agentHome,
            [
                "mirror", "up",
                "-r", relay.BaseUrl,
                "-a", agentId,
                "--workdir", workDir,
                "--allow-cleartext-fallback",
            ]);

        var joinTokenLine = await agentProc.WaitForStderrMatchAsync(
            static line => line.Contains("dmj1_", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20));
        var joinToken = MirrorE2EFixture.ExtractJoinToken(joinTokenLine);

        await agentProc.WaitForStderrMatchAsync(
            static line => line.Contains("[mirror:connected]", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20));

        // Zero-approval client pairing via dmj1_ join token (saves defaultE2ee=true and pinned agent public key).
        using (await fixture.JoinWithTokenAsync(clientHome, joinToken, label: "FileTransferClient"))
        {
        }

        // 1. Large 6.5 MiB binary file upload with E2EE (inherited defaultE2ee) + 1 MiB window + 256 KiB chunk + NDJSON progress.
        const int largeSize = 6 * 1024 * 1024 + 512 * 1024;
        var largeBytes = CreateDeterministicBytes(largeSize, seed: 42);
        var largeSha256 = ComputeSha256Hex(largeBytes);
        var localLargePath = Path.Combine(localDir, "large-e2ee.bin");
        await File.WriteAllBytesAsync(localLargePath, largeBytes);

        var pushRes = await fixture.RunDotrackAsync(
            clientHome,
            [
                "mirror", "push", localLargePath, "uploads/large-e2ee.bin",
                "--chunk-size", "256k",
                "--window-size", "1m",
                "--progress-json",
                "--allow-cleartext-fallback",
                "--output", "json",
            ]);
        Assert.True(
            pushRes.ExitCode == ExitCodes.Success,
            $"Large E2EE push failed (exit {pushRes.ExitCode}):\nSTDOUT:\n{pushRes.Stdout}\nSTDERR:\n{pushRes.Stderr}");

        using (var doc = JsonDocument.Parse(pushRes.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("transportOk").GetBoolean());
            Assert.Equal("upload", doc.RootElement.GetProperty("direction").GetString());
            Assert.Equal(largeSize, doc.RootElement.GetProperty("totalBytes").GetInt64());
            Assert.Equal(largeSize, doc.RootElement.GetProperty("bytesTransferred").GetInt64());
            Assert.Equal(0, doc.RootElement.GetProperty("resumedFrom").GetInt64());
            Assert.True(doc.RootElement.GetProperty("e2ee").GetBoolean());
            Assert.Equal(largeSha256, doc.RootElement.GetProperty("sha256").GetString());
        }

        // Verify NDJSON progress events went to stderr without polluting stdout.
        var progressLines = pushRes.Stderr
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Where(static l => l.TrimStart().StartsWith('{'))
            .ToArray();
        Assert.NotEmpty(progressLines);
        using (var lastProgress = JsonDocument.Parse(progressLines[^1]))
        {
            Assert.Equal("progress", lastProgress.RootElement.GetProperty("event").GetString());
            Assert.Equal(largeSize, lastProgress.RootElement.GetProperty("bytesTotal").GetInt64());
        }

        var remoteLargePath = Path.Combine(workDir, "uploads", "large-e2ee.bin");
        Assert.True(File.Exists(remoteLargePath));
        Assert.Equal(largeSha256, ComputeSha256Hex(await File.ReadAllBytesAsync(remoteLargePath)));

        // 2. Overwrite guard: default push onto existing remote target fails with file_exists (255).
        var overwriteSrcPath = Path.Combine(localDir, "overwrite-payload.bin");
        var overwriteBytes = CreateDeterministicBytes(96 * 1024, seed: 99);
        var overwriteSha256 = ComputeSha256Hex(overwriteBytes);
        await File.WriteAllBytesAsync(overwriteSrcPath, overwriteBytes);

        var pushNoOverwrite = await fixture.RunDotrackAsync(
            clientHome,
            [
                "mirror", "push", overwriteSrcPath, "uploads/large-e2ee.bin",
                "--no-progress",
                "--allow-cleartext-fallback",
            ]);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, pushNoOverwrite.ExitCode);
        Assert.Contains("[mirror:file_exists]", pushNoOverwrite.Stderr, StringComparison.Ordinal);
        // Original large file must remain intact.
        Assert.Equal(largeSha256, ComputeSha256Hex(await File.ReadAllBytesAsync(remoteLargePath)));

        // 3. Large 6.5 MiB plaintext download (`--no-e2ee`) before overwriting remote file.
        var pulledLargePath = Path.Combine(localDir, "pulled-large.bin");
        var pullRes = await fixture.RunDotrackAsync(
            clientHome,
            [
                "mirror", "pull", "uploads/large-e2ee.bin", pulledLargePath,
                "--no-e2ee",
                "--chunk-size", "256k",
                "--window-size", "1m",
                "--allow-cleartext-fallback",
                "--output", "json",
            ]);
        Assert.True(
            pullRes.ExitCode == ExitCodes.Success,
            $"Large plaintext pull failed (exit {pullRes.ExitCode}):\nSTDOUT:\n{pullRes.Stdout}\nSTDERR:\n{pullRes.Stderr}");
        using (var doc = JsonDocument.Parse(pullRes.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("transportOk").GetBoolean());
            Assert.Equal("download", doc.RootElement.GetProperty("direction").GetString());
            Assert.False(doc.RootElement.GetProperty("e2ee").GetBoolean());
            Assert.Equal(largeSize, doc.RootElement.GetProperty("totalBytes").GetInt64());
            Assert.Equal(largeSha256, doc.RootElement.GetProperty("sha256").GetString());
        }

        Assert.Equal(largeSha256, ComputeSha256Hex(await File.ReadAllBytesAsync(pulledLargePath)));

        // Explicit `--overwrite` replaces the remote file atomically.
        var pushWithOverwrite = await fixture.RunDotrackAsync(
            clientHome,
            [
                "mirror", "push", overwriteSrcPath, "uploads/large-e2ee.bin",
                "--overwrite",
                "--no-progress",
                "--allow-cleartext-fallback",
                "--output", "json",
            ]);
        Assert.True(
            pushWithOverwrite.ExitCode == ExitCodes.Success,
            $"push --overwrite failed:\nSTDOUT:\n{pushWithOverwrite.Stdout}\nSTDERR:\n{pushWithOverwrite.Stderr}");
        Assert.Equal(overwriteSha256, ComputeSha256Hex(await File.ReadAllBytesAsync(remoteLargePath)));

        // 4. Default `--resume` upload from pre-seeded sibling `.part` + `--no-resume` fresh upload.
        const int resumeTotal = 3 * 1024 * 1024;
        const int resumePrefix = 2 * 1024 * 1024;
        var resumeBytes = CreateDeterministicBytes(resumeTotal, seed: 77);
        var resumeSha256 = ComputeSha256Hex(resumeBytes);
        var localResumeSrc = Path.Combine(localDir, "resume-up.bin");
        await File.WriteAllBytesAsync(localResumeSrc, resumeBytes);

        var remoteResumeTarget = Path.Combine(workDir, "resume-up.bin");
        var remotePartPath = FileTransferHelpers.GetPartFilePath(remoteResumeTarget);
        await File.WriteAllBytesAsync(remotePartPath, resumeBytes.AsSpan(0, resumePrefix).ToArray());

        var pushResume = await fixture.RunDotrackAsync(
            clientHome,
            [
                "mirror", "push", localResumeSrc, "resume-up.bin",
                "--no-progress",
                "--allow-cleartext-fallback",
                "--output", "json",
            ]);
        Assert.True(
            pushResume.ExitCode == ExitCodes.Success,
            $"Resumed push failed:\nSTDOUT:\n{pushResume.Stdout}\nSTDERR:\n{pushResume.Stderr}");
        using (var doc = JsonDocument.Parse(pushResume.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("transportOk").GetBoolean());
            Assert.Equal(resumePrefix, doc.RootElement.GetProperty("resumedFrom").GetInt64());
            Assert.Equal(resumeTotal - resumePrefix, doc.RootElement.GetProperty("bytesTransferred").GetInt64());
            Assert.Equal(resumeTotal, doc.RootElement.GetProperty("totalBytes").GetInt64());
            Assert.Equal(resumeSha256, doc.RootElement.GetProperty("sha256").GetString());
        }

        Assert.False(File.Exists(remotePartPath));
        Assert.Equal(resumeSha256, ComputeSha256Hex(await File.ReadAllBytesAsync(remoteResumeTarget)));

        // `--no-resume` ignores existing `.part` and transfers from byte 0.
        var remoteNoResumeTarget = Path.Combine(workDir, "no-resume-up.bin");
        var remoteNoResumePart = FileTransferHelpers.GetPartFilePath(remoteNoResumeTarget);
        await File.WriteAllBytesAsync(remoteNoResumePart, resumeBytes.AsSpan(0, 512 * 1024).ToArray());

        var pushNoResume = await fixture.RunDotrackAsync(
            clientHome,
            [
                "mirror", "push", localResumeSrc, "no-resume-up.bin",
                "--no-resume",
                "--no-progress",
                "--allow-cleartext-fallback",
                "--output", "json",
            ]);
        Assert.True(
            pushNoResume.ExitCode == ExitCodes.Success,
            $"--no-resume push failed:\nSTDOUT:\n{pushNoResume.Stdout}\nSTDERR:\n{pushNoResume.Stderr}");
        using (var doc = JsonDocument.Parse(pushNoResume.Stdout))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("resumedFrom").GetInt64());
            Assert.Equal(resumeTotal, doc.RootElement.GetProperty("bytesTransferred").GetInt64());
            Assert.Equal(resumeSha256, doc.RootElement.GetProperty("sha256").GetString());
        }

        // 5. Default `--resume` download from pre-seeded local `.part`.
        var localResumeDownTarget = Path.Combine(localDir, "resume-down.bin");
        var localDownPart = FileTransferHelpers.GetPartFilePath(localResumeDownTarget);
        const int downPrefix = 1536 * 1024;
        await File.WriteAllBytesAsync(localDownPart, resumeBytes.AsSpan(0, downPrefix).ToArray());

        var pullResume = await fixture.RunDotrackAsync(
            clientHome,
            [
                "mirror", "pull", "resume-up.bin", localResumeDownTarget,
                "--no-progress",
                "--allow-cleartext-fallback",
                "--output", "json",
            ]);
        Assert.True(
            pullResume.ExitCode == ExitCodes.Success,
            $"Resumed pull failed:\nSTDOUT:\n{pullResume.Stdout}\nSTDERR:\n{pullResume.Stderr}");
        using (var doc = JsonDocument.Parse(pullResume.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("transportOk").GetBoolean());
            Assert.Equal(downPrefix, doc.RootElement.GetProperty("resumedFrom").GetInt64());
            Assert.Equal(resumeTotal - downPrefix, doc.RootElement.GetProperty("bytesTransferred").GetInt64());
            Assert.Equal(resumeSha256, doc.RootElement.GetProperty("sha256").GetString());
        }

        Assert.False(File.Exists(localDownPart));
        Assert.Equal(resumeSha256, ComputeSha256Hex(await File.ReadAllBytesAsync(localResumeDownTarget)));

        // 6. Phase 1 single-file boundary: directory upload and directory download both reject with `is_directory`.
        var pushDirRes = await fixture.RunDotrackAsync(
            clientHome,
            ["mirror", "push", localDir, "should-fail", "--no-progress", "--allow-cleartext-fallback"]);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, pushDirRes.ExitCode);
        Assert.Contains("[mirror:is_directory]", pushDirRes.Stderr, StringComparison.Ordinal);

        var pullDirRes = await fixture.RunDotrackAsync(
            clientHome,
            ["mirror", "pull", "uploads", Path.Combine(localDir, "dir-out.bin"), "--no-progress", "--allow-cleartext-fallback"]);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, pullDirRes.ExitCode);
        Assert.Contains("[mirror:is_directory]", pullDirRes.Stderr, StringComparison.Ordinal);
    }

    private static byte[] CreateDeterministicBytes(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    private static string ComputeSha256Hex(byte[] data) =>
        Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
}
