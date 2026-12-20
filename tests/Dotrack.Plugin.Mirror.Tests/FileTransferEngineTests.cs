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

public sealed class FileTransferEngineTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "dotrack-mirror-ft-tests", Guid.NewGuid().ToString("N"));

    public FileTransferEngineTests()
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
    public async Task PushAndPull_LargeMultiChunkAndZeroByteFiles_WithWindowBackpressureAndE2ee_RoundTripByteExact()
    {
        var agentWorkDir = Path.Combine(_tempRoot, "agent-work");
        var clientWorkDir = Path.Combine(_tempRoot, "client-work");
        Directory.CreateDirectory(agentWorkDir);
        Directory.CreateDirectory(clientWorkDir);

        var auditPath = Path.Combine(_tempRoot, "audit.jsonl");
        var agentKeys = Ed25519DeviceCrypto.GenerateKeyPair();

        // 1.5 MiB deterministic binary payload spanning multiple 64 KiB chunks and > 512 KiB window replenishments
        var sourceBytes = new byte[1_572_864 + 777];
        new Random(20261218).NextBytes(sourceBytes);
        var expectedSha = Convert.ToHexString(SHA256.HashData(sourceBytes)).ToLowerInvariant();

        var localUploadSource = Path.Combine(clientWorkDir, "large-payload.bin");
        await File.WriteAllBytesAsync(localUploadSource, sourceBytes);

        await using var harness = new InMemoryFileTransferHarness(
            agentWorkDir,
            agentKeys,
            auditPath: auditPath);

        var runner = new MirrorFileTransferRunner(harness.Connector);

        // 1. Upload 1.5 MiB with E2EE + 64 KiB chunk + 512 KiB window (triggers multiple STREAM_WINDOW replenishments)
        var pushCtx = harness.CreateClientContext(_tempRoot);
        var pushExit = await runner.ExecuteAsync(
            new MirrorFileTransferOptions
            {
                RelayBaseUri = new Uri("http://127.0.0.1:18080"),
                TargetAgentId = "ft-agent",
                Direction = MirrorProtocolConstants.FileDirectionUpload,
                LocalPath = localUploadSource,
                RemotePath = "nested/large-payload.bin",
                ClientDeviceId = harness.ClientDeviceId,
                DevicePrivateKeySeed = harness.ClientPrivateKeySeed,
                UseE2ee = true,
                PinnedAgentPublicKey = agentKeys.PublicKeyBase64Url,
                PinnedAgentDeviceId = "dev-ft-agent",
                ChunkSize = MirrorProtocolConstants.MinFileChunkBytes,
                WindowBytes = MirrorProtocolConstants.MinFileWindowBytes,
                ProgressMode = TransferProgressMode.Json,
            },
            pushCtx);

        Assert.Equal(ExitCodes.Success, pushExit);
        var remoteUploadedPath = Path.Combine(agentWorkDir, "nested", "large-payload.bin");
        Assert.True(File.Exists(remoteUploadedPath));
        Assert.False(File.Exists(FileTransferHelpers.GetPartFilePath(remoteUploadedPath)));
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(remoteUploadedPath));

        // Verify stdout is a single pure JSON object and stderr received NDJSON progress events
        using (var doc = JsonDocument.Parse(pushCtx.OutputWriter.StdoutText))
        {
            var root = doc.RootElement;
            Assert.True(root.GetProperty("transportOk").GetBoolean());
            Assert.Equal("upload", root.GetProperty("direction").GetString());
            Assert.Equal(sourceBytes.Length, root.GetProperty("totalBytes").GetInt64());
            Assert.Equal(sourceBytes.Length, root.GetProperty("bytesTransferred").GetInt64());
            Assert.Equal(0, root.GetProperty("resumedFrom").GetInt64());
            Assert.Equal(expectedSha, root.GetProperty("sha256").GetString());
            Assert.True(root.GetProperty("e2ee").GetBoolean());
        }

        var progressStderr = Encoding.UTF8.GetString(pushCtx.StreamsImpl.StderrBytes).Trim();
        Assert.NotEmpty(progressStderr);
        foreach (var line in progressStderr.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var evt = JsonDocument.Parse(line);
            Assert.Equal("progress", evt.RootElement.GetProperty("event").GetString());
        }

        // 2. Download 1.5 MiB back with E2EE + 64 KiB chunk + 512 KiB window
        var localDownloadDest = Path.Combine(clientWorkDir, "downloaded-large.bin");
        var pullCtx = harness.CreateClientContext(_tempRoot);
        var pullExit = await runner.ExecuteAsync(
            new MirrorFileTransferOptions
            {
                RelayBaseUri = new Uri("http://127.0.0.1:18080"),
                TargetAgentId = "ft-agent",
                Direction = MirrorProtocolConstants.FileDirectionDownload,
                LocalPath = localDownloadDest,
                RemotePath = "nested/large-payload.bin",
                ClientDeviceId = harness.ClientDeviceId,
                DevicePrivateKeySeed = harness.ClientPrivateKeySeed,
                UseE2ee = true,
                PinnedAgentPublicKey = agentKeys.PublicKeyBase64Url,
                PinnedAgentDeviceId = "dev-ft-agent",
                ChunkSize = MirrorProtocolConstants.MinFileChunkBytes,
                WindowBytes = MirrorProtocolConstants.MinFileWindowBytes,
                ProgressMode = TransferProgressMode.Disabled,
            },
            pullCtx);

        Assert.Equal(ExitCodes.Success, pullExit);
        Assert.True(File.Exists(localDownloadDest));
        Assert.False(File.Exists(FileTransferHelpers.GetPartFilePath(localDownloadDest)));
        Assert.Equal(sourceBytes, await File.ReadAllBytesAsync(localDownloadDest));

        // 3. Zero-byte empty file upload & download with E2EE (encrypted empty FIN frame)
        var emptySource = Path.Combine(clientWorkDir, "empty.bin");
        await File.WriteAllBytesAsync(emptySource, []);
        var emptyPushCtx = harness.CreateClientContext(_tempRoot);
        Assert.Equal(
            ExitCodes.Success,
            await runner.ExecuteAsync(
                new MirrorFileTransferOptions
                {
                    RelayBaseUri = new Uri("http://127.0.0.1:18080"),
                    TargetAgentId = "ft-agent",
                    Direction = MirrorProtocolConstants.FileDirectionUpload,
                    LocalPath = emptySource,
                    RemotePath = "empty.bin",
                    ClientDeviceId = harness.ClientDeviceId,
                    DevicePrivateKeySeed = harness.ClientPrivateKeySeed,
                    UseE2ee = true,
                    PinnedAgentPublicKey = agentKeys.PublicKeyBase64Url,
                    PinnedAgentDeviceId = "dev-ft-agent",
                    ProgressMode = TransferProgressMode.Disabled,
                },
                emptyPushCtx));

        var emptyDownload = Path.Combine(clientWorkDir, "empty-pulled.bin");
        var emptyPullCtx = harness.CreateClientContext(_tempRoot);
        Assert.Equal(
            ExitCodes.Success,
            await runner.ExecuteAsync(
                new MirrorFileTransferOptions
                {
                    RelayBaseUri = new Uri("http://127.0.0.1:18080"),
                    TargetAgentId = "ft-agent",
                    Direction = MirrorProtocolConstants.FileDirectionDownload,
                    LocalPath = emptyDownload,
                    RemotePath = "empty.bin",
                    ClientDeviceId = harness.ClientDeviceId,
                    DevicePrivateKeySeed = harness.ClientPrivateKeySeed,
                    UseE2ee = true,
                    PinnedAgentPublicKey = agentKeys.PublicKeyBase64Url,
                    PinnedAgentDeviceId = "dev-ft-agent",
                    ProgressMode = TransferProgressMode.Disabled,
                },
                emptyPullCtx));
        Assert.Empty(await File.ReadAllBytesAsync(emptyDownload));

        // 4. Wait for agent transfer handlers to flush audit entries, then verify zero secret leakage
        await harness.DisposeAsync();
        var auditText = await File.ReadAllTextAsync(auditPath);
        Assert.Contains("\"action\":\"file_upload\"", auditText, StringComparison.Ordinal);
        Assert.Contains("\"action\":\"file_download\"", auditText, StringComparison.Ordinal);
        Assert.DoesNotContain(harness.DeviceToken, auditText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PushAndPull_ResumeHitPrefixMismatchNoResumeAndOverwriteProtection_WorkDeterministically()
    {
        var agentWorkDir = Path.Combine(_tempRoot, "resume-agent");
        var clientWorkDir = Path.Combine(_tempRoot, "resume-client");
        Directory.CreateDirectory(agentWorkDir);
        Directory.CreateDirectory(clientWorkDir);

        var agentKeys = Ed25519DeviceCrypto.GenerateKeyPair();

        var payload = new byte[300_000];
        new Random(42).NextBytes(payload);
        var localSource = Path.Combine(clientWorkDir, "resume.bin");
        await File.WriteAllBytesAsync(localSource, payload);

        await using var harness = new InMemoryFileTransferHarness(agentWorkDir, agentKeys);
        var runner = new MirrorFileTransferRunner(harness.Connector);

        // 1. Upload resume hit: pre-seed remote .part with valid first 128 KiB
        var remoteTarget = Path.Combine(agentWorkDir, "resume.bin");
        var remotePart = FileTransferHelpers.GetPartFilePath(remoteTarget);
        const int prefixLen = 131_072;
        await File.WriteAllBytesAsync(remotePart, payload[..prefixLen]);

        var resumePushCtx = harness.CreateClientContext(_tempRoot);
        var resumePushExit = await runner.ExecuteAsync(
            new MirrorFileTransferOptions
            {
                RelayBaseUri = new Uri("http://127.0.0.1:18080"),
                TargetAgentId = "ft-agent",
                Direction = MirrorProtocolConstants.FileDirectionUpload,
                LocalPath = localSource,
                RemotePath = "resume.bin",
                ClientDeviceId = harness.ClientDeviceId,
                DevicePrivateKeySeed = harness.ClientPrivateKeySeed,
                Resume = true,
                ChunkSize = MirrorProtocolConstants.MinFileChunkBytes,
                ProgressMode = TransferProgressMode.Disabled,
            },
            resumePushCtx);

        Assert.Equal(ExitCodes.Success, resumePushExit);
        Assert.Equal(payload, await File.ReadAllBytesAsync(remoteTarget));
        using (var doc = JsonDocument.Parse(resumePushCtx.OutputWriter.StdoutText))
        {
            Assert.Equal(prefixLen, doc.RootElement.GetProperty("resumedFrom").GetInt64());
            Assert.Equal(payload.Length - prefixLen, doc.RootElement.GetProperty("bytesTransferred").GetInt64());
        }

        // 2. Upload overwrite protection: existing remote file rejected with file_exists unless --overwrite
        var noOverwriteCtx = harness.CreateClientContext(_tempRoot);
        var noOverwriteExit = await runner.ExecuteAsync(
            new MirrorFileTransferOptions
            {
                RelayBaseUri = new Uri("http://127.0.0.1:18080"),
                TargetAgentId = "ft-agent",
                Direction = MirrorProtocolConstants.FileDirectionUpload,
                LocalPath = localSource,
                RemotePath = "resume.bin",
                ClientDeviceId = harness.ClientDeviceId,
                DevicePrivateKeySeed = harness.ClientPrivateKeySeed,
                Overwrite = false,
                ProgressMode = TransferProgressMode.Disabled,
            },
            noOverwriteCtx);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, noOverwriteExit);
        Assert.Contains("[mirror:file_exists]", noOverwriteCtx.OutputWriter.StderrText, StringComparison.Ordinal);

        // 3. Upload prefix mismatch rejects with checksum_mismatch and suggests --no-resume; --no-resume succeeds
        var tamperedTarget = Path.Combine(agentWorkDir, "tampered.bin");
        var tamperedPart = FileTransferHelpers.GetPartFilePath(tamperedTarget);
        var badPrefix = (byte[])payload[..prefixLen].Clone();
        badPrefix[10] ^= 0xFF;
        await File.WriteAllBytesAsync(tamperedPart, badPrefix);

        var mismatchCtx = harness.CreateClientContext(_tempRoot);
        var mismatchExit = await runner.ExecuteAsync(
            new MirrorFileTransferOptions
            {
                RelayBaseUri = new Uri("http://127.0.0.1:18080"),
                TargetAgentId = "ft-agent",
                Direction = MirrorProtocolConstants.FileDirectionUpload,
                LocalPath = localSource,
                RemotePath = "tampered.bin",
                ClientDeviceId = harness.ClientDeviceId,
                DevicePrivateKeySeed = harness.ClientPrivateKeySeed,
                Resume = true,
                ProgressMode = TransferProgressMode.Disabled,
            },
            mismatchCtx);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, mismatchExit);
        Assert.Contains("[mirror:checksum_mismatch]", mismatchCtx.OutputWriter.StderrText, StringComparison.Ordinal);
        Assert.Contains("--no-resume", mismatchCtx.OutputWriter.StderrText, StringComparison.Ordinal);
        Assert.False(File.Exists(tamperedTarget));

        var noResumeCtx = harness.CreateClientContext(_tempRoot);
        Assert.Equal(
            ExitCodes.Success,
            await runner.ExecuteAsync(
                new MirrorFileTransferOptions
                {
                    RelayBaseUri = new Uri("http://127.0.0.1:18080"),
                    TargetAgentId = "ft-agent",
                    Direction = MirrorProtocolConstants.FileDirectionUpload,
                    LocalPath = localSource,
                    RemotePath = "tampered.bin",
                    ClientDeviceId = harness.ClientDeviceId,
                    DevicePrivateKeySeed = harness.ClientPrivateKeySeed,
                    Resume = false,
                    ProgressMode = TransferProgressMode.Disabled,
                },
                noResumeCtx));
        Assert.Equal(payload, await File.ReadAllBytesAsync(tamperedTarget));

        // 4. Download resume hit & fallback on corrupted local .part
        var pullDest = Path.Combine(clientWorkDir, "pulled-resume.bin");
        var pullPart = FileTransferHelpers.GetPartFilePath(pullDest);
        await File.WriteAllBytesAsync(pullPart, payload[..prefixLen]);

        var pullResumeCtx = harness.CreateClientContext(_tempRoot);
        Assert.Equal(
            ExitCodes.Success,
            await runner.ExecuteAsync(
                new MirrorFileTransferOptions
                {
                    RelayBaseUri = new Uri("http://127.0.0.1:18080"),
                    TargetAgentId = "ft-agent",
                    Direction = MirrorProtocolConstants.FileDirectionDownload,
                    LocalPath = pullDest,
                    RemotePath = "resume.bin",
                    ClientDeviceId = harness.ClientDeviceId,
                    DevicePrivateKeySeed = harness.ClientPrivateKeySeed,
                    Resume = true,
                    ProgressMode = TransferProgressMode.Disabled,
                },
                pullResumeCtx));
        Assert.Equal(payload, await File.ReadAllBytesAsync(pullDest));
        using (var doc = JsonDocument.Parse(pullResumeCtx.OutputWriter.StdoutText))
        {
            Assert.Equal(prefixLen, doc.RootElement.GetProperty("resumedFrom").GetInt64());
            Assert.Equal(payload.Length - prefixLen, doc.RootElement.GetProperty("bytesTransferred").GetInt64());
        }

        // Existing local destination rejected with file_exists unless --overwrite
        var pullExistsCtx = harness.CreateClientContext(_tempRoot);
        Assert.Equal(
            MirrorProtocolConstants.ExitCodeTransportError,
            await runner.ExecuteAsync(
                new MirrorFileTransferOptions
                {
                    RelayBaseUri = new Uri("http://127.0.0.1:18080"),
                    TargetAgentId = "ft-agent",
                    Direction = MirrorProtocolConstants.FileDirectionDownload,
                    LocalPath = pullDest,
                    RemotePath = "resume.bin",
                    ClientDeviceId = harness.ClientDeviceId,
                    DevicePrivateKeySeed = harness.ClientPrivateKeySeed,
                    Overwrite = false,
                    ProgressMode = TransferProgressMode.Disabled,
                },
                pullExistsCtx));
        Assert.Contains("[mirror:file_exists]", pullExistsCtx.OutputWriter.StderrText, StringComparison.Ordinal);

        // Corrupted local .part on download safely falls back to resumeOffset=0 and downloads complete file
        var pullFallbackDest = Path.Combine(clientWorkDir, "pulled-fallback.bin");
        await File.WriteAllBytesAsync(FileTransferHelpers.GetPartFilePath(pullFallbackDest), badPrefix);
        var pullFallbackCtx = harness.CreateClientContext(_tempRoot);
        Assert.Equal(
            ExitCodes.Success,
            await runner.ExecuteAsync(
                new MirrorFileTransferOptions
                {
                    RelayBaseUri = new Uri("http://127.0.0.1:18080"),
                    TargetAgentId = "ft-agent",
                    Direction = MirrorProtocolConstants.FileDirectionDownload,
                    LocalPath = pullFallbackDest,
                    RemotePath = "resume.bin",
                    ClientDeviceId = harness.ClientDeviceId,
                    DevicePrivateKeySeed = harness.ClientPrivateKeySeed,
                    Resume = true,
                    ProgressMode = TransferProgressMode.Disabled,
                },
                pullFallbackCtx));
        Assert.Equal(payload, await File.ReadAllBytesAsync(pullFallbackDest));
        using (var doc = JsonDocument.Parse(pullFallbackCtx.OutputWriter.StdoutText))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("resumedFrom").GetInt64());
            Assert.Equal(payload.Length, doc.RootElement.GetProperty("bytesTransferred").GetInt64());
        }
    }

    [Fact]
    public async Task PolicyPathEscapeDirectoryRejectionDiskSpaceAndGrantRevocation_EnforceSecurityBoundaries()
    {
        var allowedRoot = Path.Combine(_tempRoot, "allowed");
        var outsideRoot = Path.Combine(_tempRoot, "outside");
        var subDir = Path.Combine(allowedRoot, "subdir");
        Directory.CreateDirectory(allowedRoot);
        Directory.CreateDirectory(outsideRoot);
        Directory.CreateDirectory(subDir);

        var outsideFile = Path.Combine(outsideRoot, "secret.txt");
        await File.WriteAllTextAsync(outsideFile, "top-secret");

        var localSmallFile = Path.Combine(_tempRoot, "small.bin");
        await File.WriteAllBytesAsync(localSmallFile, new byte[4096]);

        var agentKeys = Ed25519DeviceCrypto.GenerateKeyPair();

        var policy = new AgentPolicyConfig
        {
            AllowedTransferRoots = [allowedRoot],
            MaxFileSizeBytes = 2048,
            AllowFileUpload = true,
            AllowFileDownload = true,
        };

        await using var harness = new InMemoryFileTransferHarness(
            allowedRoot,
            agentKeys,
            policy: policy,
            freeSpaceProvider: _ => 1024);

        var runner = new MirrorFileTransferRunner(harness.Connector);

        // 1. Local directory passed to push -> rejected upfront with is_directory
        var dirPushCtx = harness.CreateClientContext(_tempRoot);
        var dirPushExit = await runner.ExecuteAsync(
            new MirrorFileTransferOptions
            {
                RelayBaseUri = new Uri("http://127.0.0.1:18080"),
                TargetAgentId = "ft-agent",
                Direction = MirrorProtocolConstants.FileDirectionUpload,
                LocalPath = subDir,
                RemotePath = "subdir",
                ClientDeviceId = harness.ClientDeviceId,
                DevicePrivateKeySeed = harness.ClientPrivateKeySeed,
                ProgressMode = TransferProgressMode.Disabled,
            },
            dirPushCtx);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, dirPushExit);
        Assert.Contains("[mirror:is_directory]", dirPushCtx.OutputWriter.StderrText, StringComparison.Ordinal);

        // 2. Remote directory passed to pull -> rejected by agent with is_directory
        var dirPullCtx = harness.CreateClientContext(_tempRoot);
        var dirPullExit = await runner.ExecuteAsync(
            new MirrorFileTransferOptions
            {
                RelayBaseUri = new Uri("http://127.0.0.1:18080"),
                TargetAgentId = "ft-agent",
                Direction = MirrorProtocolConstants.FileDirectionDownload,
                LocalPath = Path.Combine(_tempRoot, "dir-out.bin"),
                RemotePath = "subdir",
                ClientDeviceId = harness.ClientDeviceId,
                DevicePrivateKeySeed = harness.ClientPrivateKeySeed,
                ProgressMode = TransferProgressMode.Disabled,
            },
            dirPullCtx);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, dirPullExit);
        Assert.Contains("[mirror:is_directory]", dirPullCtx.OutputWriter.StderrText, StringComparison.Ordinal);

        // 3. Path traversal ../outside/secret.txt -> rejected with path_denied
        var escapeCtx = harness.CreateClientContext(_tempRoot);
        var escapeExit = await runner.ExecuteAsync(
            new MirrorFileTransferOptions
            {
                RelayBaseUri = new Uri("http://127.0.0.1:18080"),
                TargetAgentId = "ft-agent",
                Direction = MirrorProtocolConstants.FileDirectionDownload,
                LocalPath = Path.Combine(_tempRoot, "escape-out.txt"),
                RemotePath = Path.Combine("..", "outside", "secret.txt"),
                ClientDeviceId = harness.ClientDeviceId,
                DevicePrivateKeySeed = harness.ClientPrivateKeySeed,
                ProgressMode = TransferProgressMode.Disabled,
            },
            escapeCtx);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, escapeExit);
        Assert.Contains("[mirror:path_denied]", escapeCtx.OutputWriter.StderrText, StringComparison.Ordinal);

        // 4. Symlink escape inside allowedRoot pointing outside -> rejected with path_denied (when OS permits symlink creation)
        var linkPath = Path.Combine(allowedRoot, "escape-link.txt");
        var symlinkCreated = false;
        try
        {
            File.CreateSymbolicLink(linkPath, outsideFile);
            symlinkCreated = true;
        }
        catch (UnauthorizedAccessException)
        {
            // Windows without Developer Mode / elevation may disallow file symlinks.
        }
        catch (IOException)
        {
            // Unsupported filesystem.
        }

        if (symlinkCreated)
        {
            var eval = new AgentPolicyEvaluator(policy);
            var symResult = eval.EvaluateFileTransfer(
                new FileOpenPayload
                {
                    Direction = MirrorProtocolConstants.FileDirectionDownload,
                    RemotePath = "escape-link.txt",
                },
                allowedRoot,
                out _);
            Assert.False(symResult.Allowed);
            Assert.Equal(MirrorErrorCodes.PathDenied, symResult.ErrorCode);
        }

        // 5. Upload exceeding MaxFileSizeBytes -> file_too_large
        var tooLargeCtx = harness.CreateClientContext(_tempRoot);
        var tooLargeExit = await runner.ExecuteAsync(
            new MirrorFileTransferOptions
            {
                RelayBaseUri = new Uri("http://127.0.0.1:18080"),
                TargetAgentId = "ft-agent",
                Direction = MirrorProtocolConstants.FileDirectionUpload,
                LocalPath = localSmallFile,
                RemotePath = "too-large.bin",
                ClientDeviceId = harness.ClientDeviceId,
                DevicePrivateKeySeed = harness.ClientPrivateKeySeed,
                ProgressMode = TransferProgressMode.Disabled,
            },
            tooLargeCtx);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, tooLargeExit);
        Assert.Contains("[mirror:file_too_large]", tooLargeCtx.OutputWriter.StderrText, StringComparison.Ordinal);

        // 6. Upload exceeding free disk space (1500B <= 2048 maxFileSize, > 1024 freeSpace) -> insufficient_space
        var mediumFile = Path.Combine(_tempRoot, "medium.bin");
        await File.WriteAllBytesAsync(mediumFile, new byte[1500]);
        var noSpaceCtx = harness.CreateClientContext(_tempRoot);
        var noSpaceExit = await runner.ExecuteAsync(
            new MirrorFileTransferOptions
            {
                RelayBaseUri = new Uri("http://127.0.0.1:18080"),
                TargetAgentId = "ft-agent",
                Direction = MirrorProtocolConstants.FileDirectionUpload,
                LocalPath = mediumFile,
                RemotePath = "no-space.bin",
                ClientDeviceId = harness.ClientDeviceId,
                DevicePrivateKeySeed = harness.ClientPrivateKeySeed,
                ProgressMode = TransferProgressMode.Disabled,
            },
            noSpaceCtx);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, noSpaceExit);
        Assert.Contains("[mirror:insufficient_space]", noSpaceCtx.OutputWriter.StderrText, StringComparison.Ordinal);

        // 7. Policy direction toggles, AllowedCwds fallback, and RequireE2ee
        var dirPolicyEval = new AgentPolicyEvaluator(new AgentPolicyConfig
        {
            AllowFileUpload = false,
            AllowFileDownload = true,
            AllowedCwds = [allowedRoot],
            RequireE2ee = true,
        });
        var noE2eeRes = dirPolicyEval.EvaluateFileTransfer(
            new FileOpenPayload { Direction = MirrorProtocolConstants.FileDirectionDownload, RemotePath = "ok.bin" },
            allowedRoot,
            out _);
        Assert.False(noE2eeRes.Allowed);
        Assert.Equal(MirrorErrorCodes.E2eeRequired, noE2eeRes.ErrorCode);

        var uploadBlockedRes = dirPolicyEval.EvaluateFileTransfer(
            new FileOpenPayload
            {
                Direction = MirrorProtocolConstants.FileDirectionUpload,
                RemotePath = "ok.bin",
                FileSize = 10,
                E2ee = new E2eeHandshakePayload { Algorithm = MirrorProtocolConstants.E2eeAlgorithmX25519Aes256Gcm, EphemeralPublicKey = "AAAA" },
            },
            allowedRoot,
            out _);
        Assert.False(uploadBlockedRes.Allowed);
        Assert.Equal(MirrorErrorCodes.PolicyDenied, uploadBlockedRes.ErrorCode);

        // 8. Live grant revocation aborts active file transfer stream cleanly
        var (agentWs, relayWs) = InMemoryWebSocket.CreatePair();
        await using var agentChannel = new MirrorWebSocketFrameChannel(agentWs);
        await using var relayChannel = new MirrorWebSocketFrameChannel(relayWs);
        await using var sender = new PrioritizedFrameSender(agentChannel);
        using var diag = new StringWriter();

        var execOpts = new AgentExecutionOptions
        {
            AgentId = "revoke-agent",
            DefaultWorkDir = allowedRoot,
        };
        await using var transferHandler = new AgentFileTransferHandler(
            execOpts,
            sender,
            (_, _) => new RemoteProcessExecutor.ExecAuthOutcome(true, null, null, "grt_live_revoke_01", "dev-client-01", "device"),
            diag);

        transferHandler.HandleFileOpen(1, new FileOpenPayload
        {
            AgentId = "revoke-agent",
            RequestId = "req_revoke_ft",
            Direction = MirrorProtocolConstants.FileDirectionUpload,
            RemotePath = "in-flight.bin",
            FileSize = 1024,
        });

        var ready = await relayChannel.ReceiveFrameAsync();
        Assert.NotNull(ready);
        Assert.Equal(MirrorFrameType.FileReady, ready.Value.Type);
        Assert.Equal("grt_live_revoke_01", ready.Value.DecodeJsonPayload<FileReadyPayload>().GrantId);

        var aborted = transferHandler.AbortStreamsByGrant("grt_live_revoke_01", MirrorErrorCodes.DeviceRevoked, "Revoked");
        Assert.Equal(1, aborted);

        var resetFrame = await relayChannel.ReceiveFrameAsync();
        Assert.NotNull(resetFrame);
        Assert.Equal(MirrorFrameType.StreamReset, resetFrame.Value.Type);
        Assert.Equal(MirrorErrorCodes.DeviceRevoked, resetFrame.Value.DecodeJsonPayload<StreamResetPayload>().Code);
    }

    [Fact]
    public void TransferProgressReporter_TtyNonTtyJsonAndDisabled_FormatCorrectlyWithoutTouchingStdout()
    {
        var clock = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);

        // 1. TTY mode: 150ms throttle + carriage-return bar + (E2EE) + trailing newline on Complete
        using (var ttyWriter = new StringWriter())
        {
            using var tty = new TransferProgressReporter(null, ttyWriter, TransferProgressMode.Tty, "upload", 1000, 0, e2ee: true, utcNow: () => clock);
            clock = clock.AddSeconds(1);
            tty.Report(250);
            clock = clock.AddMilliseconds(50); // throttled (< 150ms)
            tty.Report(300);
            clock = clock.AddMilliseconds(200); // emitted
            tty.Report(500);
            clock = clock.AddSeconds(1);
            tty.Complete(1000, succeeded: true);

            var text = ttyWriter.ToString();
            Assert.Contains("\r[", text, StringComparison.Ordinal);
            Assert.Contains("50.0%", text, StringComparison.Ordinal);
            Assert.Contains("100.0%", text, StringComparison.Ordinal);
            Assert.Contains("(E2EE)", text, StringComparison.Ordinal);
            Assert.EndsWith("\n", text, StringComparison.Ordinal);
            // 30.0% was throttled
            Assert.DoesNotContain("30.0%", text, StringComparison.Ordinal);
        }

        // 2. Non-TTY mode: no carriage returns or ANSI codes, emits on 10% milestones and 5s intervals
        using (var nonTtyWriter = new StringWriter { NewLine = "\n" })
        {
            clock = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
            using var nonTty = new TransferProgressReporter(null, nonTtyWriter, TransferProgressMode.NonTty, "download", 1000, 0, e2ee: false, utcNow: () => clock);
            clock = clock.AddSeconds(1);
            nonTty.Report(50);   // 5% -> initial line (bucket 0)
            clock = clock.AddSeconds(1);
            nonTty.Report(80);   // 8% -> skipped (still bucket 0, < 5s)
            clock = clock.AddSeconds(1);
            nonTty.Report(150);  // 15% -> bucket 1 emitted
            clock = clock.AddSeconds(6);
            nonTty.Report(160);  // 16% -> time interval >= 5s emitted
            nonTty.Complete(1000, succeeded: true);

            var text = nonTtyWriter.ToString();
            Assert.DoesNotContain("\r", text, StringComparison.Ordinal);
            Assert.DoesNotContain("\u001b", text, StringComparison.Ordinal);
            var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(4, lines.Length);
            Assert.Contains("15.0%", lines[1], StringComparison.Ordinal);
            Assert.Contains("16.0%", lines[2], StringComparison.Ordinal);
            Assert.Contains("100.0%", lines[3], StringComparison.Ordinal);
        }

        // 3. JSON mode: valid NDJSON
        using (var jsonWriter = new StringWriter())
        {
            clock = new DateTimeOffset(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
            using var jsonRep = new TransferProgressReporter(null, jsonWriter, TransferProgressMode.Json, "upload", 2000, 500, e2ee: true, utcNow: () => clock);
            clock = clock.AddSeconds(1);
            jsonRep.Report(500);
            clock = clock.AddSeconds(1);
            jsonRep.Complete(1500, succeeded: true);

            var lines = jsonWriter.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
            Assert.Equal(2, lines.Length);
            using var first = JsonDocument.Parse(lines[0]);
            Assert.Equal("progress", first.RootElement.GetProperty("event").GetString());
            Assert.Equal(1000, first.RootElement.GetProperty("bytesTransferred").GetInt64());
            Assert.Equal(2000, first.RootElement.GetProperty("bytesTotal").GetInt64());
            Assert.Equal(50.0, first.RootElement.GetProperty("percent").GetDouble());
        }

        // 4. Disabled mode: emits nothing
        using (var disabledWriter = new StringWriter())
        {
            using var disabled = new TransferProgressReporter(null, disabledWriter, TransferProgressMode.Disabled, "upload", 1000, 0, e2ee: false);
            disabled.Report(500, force: true);
            disabled.Complete(1000, succeeded: true);
            Assert.Empty(disabledWriter.ToString());
        }
    }

    [Fact]
    public async Task PushAndPullCommands_ParseByteSizesRejectConflictsAndInheritDefaultE2ee()
    {
        Assert.Equal(65_536, MirrorProtocolConstants.DefaultFileChunkBytes);
        Assert.Equal(524_288, MirrorProtocolConstants.DefaultFileWindowBytes);
        Assert.Equal(65_536, FileTransferHelpers.ParseByteSizeOption(null, MirrorProtocolConstants.DefaultFileChunkBytes, 65_536, 524_288, "mirror push", "--chunk-size"));
        Assert.Equal(524_288, FileTransferHelpers.ParseByteSizeOption(null, MirrorProtocolConstants.DefaultFileWindowBytes, 524_288, 4_194_304, "mirror push", "--window-size"));
        Assert.Equal(65_536, FileTransferHelpers.ParseByteSizeOption("64k", MirrorProtocolConstants.DefaultFileChunkBytes, 65_536, 524_288, "mirror push", "--chunk-size"));
        Assert.Equal(262_144, FileTransferHelpers.ParseByteSizeOption("256KiB", MirrorProtocolConstants.DefaultFileChunkBytes, 65_536, 524_288, "mirror push", "--chunk-size"));
        Assert.Equal(2_097_152, FileTransferHelpers.ParseByteSizeOption("2m", MirrorProtocolConstants.DefaultFileWindowBytes, 524_288, 4_194_304, "mirror push", "--window-size"));
        Assert.Equal(4_194_304, FileTransferHelpers.ParseByteSizeOption("4194304", MirrorProtocolConstants.DefaultFileWindowBytes, 524_288, 4_194_304, "mirror push", "--window-size"));
        Assert.Throws<CommandUsageException>(() => FileTransferHelpers.ParseByteSizeOption("16k", MirrorProtocolConstants.DefaultFileChunkBytes, 65_536, 524_288, "mirror push", "--chunk-size"));
        Assert.Throws<CommandUsageException>(() => FileTransferHelpers.ParseByteSizeOption("8m", MirrorProtocolConstants.DefaultFileWindowBytes, 524_288, 4_194_304, "mirror push", "--window-size"));

        var defaultTransferOpts = new MirrorFileTransferOptions
        {
            RelayBaseUri = new Uri("http://127.0.0.1:18080"),
            TargetAgentId = "ft-agent",
            Direction = MirrorProtocolConstants.FileDirectionUpload,
            LocalPath = "a.bin",
            RemotePath = "a.bin",
        };
        Assert.Equal(65_536, defaultTransferOpts.ChunkSize);
        Assert.Equal(524_288, defaultTransferOpts.WindowBytes);

        var profileStore = new MirrorProfileSettingsStore();
        var identityStore = new DeviceIdentityStore();
        var trustStore = new TrustedDeviceStore();
        var dummyRunner = new MirrorFileTransferRunner(new FakeWebSocketConnector((_, _) => throw new InvalidOperationException()));

        var ctx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot) { ActiveProfile = "ft-cmd" };
        profileStore.Save(ctx.Paths.DataDirectory, "ft-cmd", new MirrorProfileSettings
        {
            RelayUrl = "http://127.0.0.1:18080",
            DefaultTarget = "ft-agent",
            DefaultE2ee = true,
        });

        await Assert.ThrowsAsync<CommandUsageException>(() =>
            new MirrorPushCommand(dummyRunner, identityStore, trustStore)
            {
                LocalPath = "a.bin",
                Resume = true,
                NoResume = true,
            }.ExecuteAsync(ctx));

        await Assert.ThrowsAsync<CommandUsageException>(() =>
            new MirrorPullCommand(dummyRunner, identityStore, trustStore)
            {
                RemotePath = "a.bin",
                E2ee = true,
                NoE2ee = true,
            }.ExecuteAsync(ctx));

        await Assert.ThrowsAsync<CommandUsageException>(() =>
            new MirrorPushCommand(dummyRunner, identityStore, trustStore)
            {
                LocalPath = "a.bin",
                NoProgress = true,
                ProgressJson = true,
            }.ExecuteAsync(ctx));

        // Verify PushCommand inherits profile relayUrl, defaultTarget, and defaultE2ee=true, and respects --no-e2ee
        var agentWorkDir = Path.Combine(_tempRoot, "cmd-agent");
        Directory.CreateDirectory(agentWorkDir);
        var localFile = Path.Combine(_tempRoot, "cmd-upload.bin");
        await File.WriteAllBytesAsync(localFile, Encoding.UTF8.GetBytes("hello-mirror-push"));

        // Pin agent key on client and authorize client device on agent harness
        var clientId = identityStore.EnsureInitialized(ctx.Paths.DataDirectory, ctx.Secrets, new DeviceInitOptions { AllowCleartextFallback = true }).Identity;
        var clientSeed = identityStore.TryGetPrivateKeySeed(ctx.Secrets)!;
        var clientKeys = Ed25519DeviceCrypto.FromSeedBase64Url(clientSeed);
        var agentKeys = Ed25519DeviceCrypto.GenerateKeyPair();
        await using var harness = new InMemoryFileTransferHarness(
            agentWorkDir,
            agentKeys,
            clientDeviceId: clientId.DeviceId,
            clientKeys: clientKeys);
        var realRunner = new MirrorFileTransferRunner(harness.Connector);

        trustStore.SavePairedTarget(ctx.Paths.DataDirectory, new PairedTargetRecord
        {
            AgentId = "ft-agent",
            RelayUrl = "http://127.0.0.1:18080",
            GrantId = harness.GrantId,
            ClientDeviceId = clientId.DeviceId,
            DeviceFingerprint = clientId.Fingerprint,
            AgentDeviceId = "dev-ft-agent",
            AgentPublicKey = agentKeys.PublicKeyBase64Url,
            AgentFingerprint = agentKeys.Fingerprint,
            PairedAt = DateTimeOffset.UtcNow.ToString("O"),
        });
        ctx.Secrets.SetSecret(
            MirrorProtocolConstants.SecretStoreScope,
            MirrorSecretKeys.BuildDeviceGrantTokenKey("ft-agent"),
            harness.DeviceToken);

        var pushWithDefaultE2eeCtx = new FakeCommandContext(OutputFormat.Json, secretStore: ctx.SecretStore, tempRoot: _tempRoot) { ActiveProfile = "ft-cmd" };
        var pushDefaultCmd = new MirrorPushCommand(realRunner, identityStore, trustStore)
        {
            LocalPath = localFile,
            NoProgress = true,
        };
        Assert.Equal(ExitCodes.Success, await pushDefaultCmd.ExecuteAsync(pushWithDefaultE2eeCtx));
        using (var doc = JsonDocument.Parse(pushWithDefaultE2eeCtx.OutputWriter.StdoutText))
        {
            Assert.True(doc.RootElement.GetProperty("e2ee").GetBoolean());
        }

        // --no-e2ee overrides profile defaultE2ee=true
        var pushPlainCtx = new FakeCommandContext(OutputFormat.Json, secretStore: ctx.SecretStore, tempRoot: _tempRoot) { ActiveProfile = "ft-cmd" };
        var pushPlainCmd = new MirrorPushCommand(realRunner, identityStore, trustStore)
        {
            LocalPath = localFile,
            RemotePath = "plain.bin",
            NoE2ee = true,
            NoProgress = true,
        };
        Assert.Equal(ExitCodes.Success, await pushPlainCmd.ExecuteAsync(pushPlainCtx));
        using (var doc = JsonDocument.Parse(pushPlainCtx.OutputWriter.StdoutText))
        {
            Assert.False(doc.RootElement.GetProperty("e2ee").GetBoolean());
        }
    }

    [Fact]
    public void GetPartFilePath_CanonicalizesParentDirectorySymlinksAndNonExistentChildSegments()
    {
        var realDir = Path.Combine(_tempRoot, "real-part-dir");
        Directory.CreateDirectory(realDir);
        var resolvedRealDir = AgentPolicyEvaluator.ResolvePathWithSymlinks(realDir);

        var fromReal = FileTransferHelpers.GetPartFilePath(Path.Combine(realDir, "nested", "payload.bin"));
        var fromResolved = FileTransferHelpers.GetPartFilePath(Path.Combine(resolvedRealDir, "nested", "payload.bin"));
        Assert.Equal(fromResolved, fromReal);

        // When OS permits directory symlinks (always true on macOS/Linux, and on Windows with Developer Mode),
        // verify a symlinked parent alias produces the exact same .mirror-<hash>.part path as the real directory.
        var linkDir = Path.Combine(_tempRoot, "symlink-part-dir");
        var createdLink = false;
        try
        {
            Directory.CreateSymbolicLink(linkDir, realDir);
            createdLink = true;
        }
        catch (UnauthorizedAccessException)
        {
            // Windows without Developer Mode / elevation.
        }
        catch (IOException)
        {
            // Unsupported filesystem.
        }

        if (createdLink)
        {
            var viaLink = FileTransferHelpers.GetPartFilePath(Path.Combine(linkDir, "resume.bin"));
            var viaReal = FileTransferHelpers.GetPartFilePath(Path.Combine(realDir, "resume.bin"));
            Assert.Equal(viaReal, viaLink);

            var viaLinkNested = FileTransferHelpers.GetPartFilePath(Path.Combine(linkDir, "future-sub", "resume.bin"));
            var viaRealNested = FileTransferHelpers.GetPartFilePath(Path.Combine(realDir, "future-sub", "resume.bin"));
            Assert.Equal(viaRealNested, viaLinkNested);
        }
    }

    private sealed class InMemoryFileTransferHarness : IAsyncDisposable
    {
        private readonly string _agentWorkDir;
        private readonly Ed25519DeviceKeyPair _agentKeys;
        private readonly TestAuthorizedDeviceFixture _auth;
        private readonly AgentPolicyConfig? _policy;
        private readonly AuditLogWriter? _auditWriter;
        private readonly Func<string, long?>? _freeSpaceProvider;
        private readonly List<IAsyncDisposable> _disposables = [];

        public InMemoryFileTransferHarness(
            string agentWorkDir,
            Ed25519DeviceKeyPair agentKeys,
            AgentPolicyConfig? policy = null,
            string? auditPath = null,
            Func<string, long?>? freeSpaceProvider = null,
            string? clientDeviceId = null,
            Ed25519DeviceKeyPair? clientKeys = null)
        {
            _agentWorkDir = agentWorkDir;
            _agentKeys = agentKeys;
            _policy = policy;
            _auditWriter = auditPath is not null ? new AuditLogWriter(auditPath) : null;
            _freeSpaceProvider = freeSpaceProvider;

            var authDataDir = Path.Combine(agentWorkDir, ".test-auth-data");
            Directory.CreateDirectory(authDataDir);
            _auth = TestDeviceAuthHelper.CreateAuthorizedDevice(
                authDataDir,
                "ft-agent",
                clientDeviceId: clientDeviceId ?? "dev-ftclient0001",
                agentDeviceId: "dev-ft-agent",
                agentKeys: agentKeys,
                clientKeys: clientKeys);

            Connector = new FakeWebSocketConnector(ConnectAsync);
        }

        public IMirrorWebSocketConnector Connector { get; }

        public string ClientDeviceId => _auth.ClientDeviceId;

        public string ClientPrivateKeySeed => _auth.ClientKeys.SeedBase64Url;

        public string DeviceToken => _auth.DeviceToken;

        public string GrantId => _auth.GrantId;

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
                AuditWriter = _auditWriter,
                FreeSpaceProvider = _freeSpaceProvider,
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

            _disposables.Clear();
            _auditWriter?.Dispose();
        }
    }
}
