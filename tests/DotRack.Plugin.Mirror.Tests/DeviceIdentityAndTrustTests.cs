using System.Text;
using System.Text.Json;
using DotRack.Abstractions.Commands;
using DotRack.Abstractions.Output;
using DotRack.Plugin.Mirror.Commands;
using DotRack.Plugin.Mirror.Device;
using DotRack.Plugin.Mirror.Protocol;
using DotRack.Plugin.Mirror.Security;
using DotRack.Plugin.Mirror.Tests.TestHelpers;
using Xunit;

namespace DotRack.Plugin.Mirror.Tests;

public sealed class DeviceIdentityAndTrustTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "dotrack-mirror-device-trust-tests", Guid.NewGuid().ToString("N"));

    public DeviceIdentityAndTrustTests()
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
    public async Task MirrorDeviceCommands_InitShowRotate_KeepPrivateKeyOutOfDiskAndOutputs()
    {
        var store = new DeviceIdentityStore();
        var secrets = new InMemorySecretStore { RequireCleartextFallbackFlag = true };

        // 1. Show before init returns initialized=false
        var showBeforeCtx = new FakeCommandContext(OutputFormat.Json, secretStore: secrets, tempRoot: _tempRoot);
        var showCmd = new MirrorDeviceShowCommand(store);
        Assert.Equal(ExitCodes.Success, await showCmd.ExecuteAsync(showBeforeCtx));
        using (var doc = JsonDocument.Parse(showBeforeCtx.OutputWriter.StdoutText))
        {
            Assert.False(doc.RootElement.GetProperty("initialized").GetBoolean());
        }

        // 2. Init without --allow-cleartext-fallback fails cleanly on headless secret store without writing device.json
        var initFailCtx = new FakeCommandContext(OutputFormat.Json, secretStore: secrets, tempRoot: _tempRoot);
        var initFailCmd = new MirrorDeviceInitCommand(store) { Label = "my-laptop", AllowCleartextFallback = false };
        Assert.Equal(ExitCodes.RuntimeError, await initFailCmd.ExecuteAsync(initFailCtx));
        Assert.False(File.Exists(DeviceIdentityStore.GetFilePath(initFailCtx.Paths.DataDirectory)));

        // 3. Init succeeds with --allow-cleartext-fallback and stores seed exclusively in ISecretStore
        var initCtx = new FakeCommandContext(OutputFormat.Json, secretStore: secrets, tempRoot: _tempRoot);
        var initCmd = new MirrorDeviceInitCommand(store)
        {
            DeviceId = "laptop-leon-01",
            Label = "Leon Laptop",
            AllowCleartextFallback = true,
        };
        Assert.Equal(ExitCodes.Success, await initCmd.ExecuteAsync(initCtx));

        var seed1 = secrets.TryGetSecret(MirrorProtocolConstants.SecretStoreScope, MirrorSecretKeys.DevicePrivateKey);
        Assert.False(string.IsNullOrEmpty(seed1));
        Assert.Equal(43, seed1!.Length);

        var deviceJsonPath = DeviceIdentityStore.GetFilePath(initCtx.Paths.DataDirectory);
        Assert.True(File.Exists(deviceJsonPath));
        var deviceJsonText = await File.ReadAllTextAsync(deviceJsonPath, Encoding.UTF8);

        // Private key seed MUST NEVER appear in device.json or CLI stdout/stderr
        Assert.DoesNotContain(seed1, deviceJsonText, StringComparison.Ordinal);
        Assert.DoesNotContain(seed1, initCtx.OutputWriter.StdoutText, StringComparison.Ordinal);
        Assert.DoesNotContain(seed1, initCtx.OutputWriter.StderrText, StringComparison.Ordinal);

        string publicKey1;
        string fingerprint1;
        string createdAt1;
        using (var doc = JsonDocument.Parse(initCtx.OutputWriter.StdoutText))
        {
            Assert.True(doc.RootElement.GetProperty("created").GetBoolean());
            Assert.Equal("laptop-leon-01", doc.RootElement.GetProperty("deviceId").GetString());
            Assert.Equal("Leon Laptop", doc.RootElement.GetProperty("label").GetString());
            Assert.Equal("ed25519", doc.RootElement.GetProperty("keyAlgorithm").GetString());
            publicKey1 = doc.RootElement.GetProperty("publicKey").GetString()!;
            fingerprint1 = doc.RootElement.GetProperty("fingerprint").GetString()!;
            createdAt1 = doc.RootElement.GetProperty("createdAt").GetString()!;
        }

        // Verify public key & fingerprint match derived seed
        var derived1 = Ed25519DeviceCrypto.FromSeedBase64Url(seed1);
        Assert.Equal(derived1.PublicKeyBase64Url, publicKey1);
        Assert.Equal(derived1.Fingerprint, fingerprint1);

        // 4. Re-running init without --force is idempotent (keeps existing identity)
        var initAgainCtx = new FakeCommandContext(OutputFormat.Json, secretStore: secrets, tempRoot: _tempRoot);
        var initAgainCmd = new MirrorDeviceInitCommand(store) { AllowCleartextFallback = true };
        Assert.Equal(ExitCodes.Success, await initAgainCmd.ExecuteAsync(initAgainCtx));
        using (var doc = JsonDocument.Parse(initAgainCtx.OutputWriter.StdoutText))
        {
            Assert.False(doc.RootElement.GetProperty("created").GetBoolean());
            Assert.Equal(publicKey1, doc.RootElement.GetProperty("publicKey").GetString());
        }

        // 5. Show in JSON and Text never leaks private key
        var showJsonCtx = new FakeCommandContext(OutputFormat.Json, secretStore: secrets, tempRoot: _tempRoot);
        Assert.Equal(ExitCodes.Success, await showCmd.ExecuteAsync(showJsonCtx));
        Assert.DoesNotContain(seed1, showJsonCtx.OutputWriter.StdoutText, StringComparison.Ordinal);
        using (var doc = JsonDocument.Parse(showJsonCtx.OutputWriter.StdoutText))
        {
            Assert.True(doc.RootElement.GetProperty("initialized").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("privateKeyStored").GetBoolean());
            Assert.Equal(fingerprint1, doc.RootElement.GetProperty("fingerprint").GetString());
        }

        var showTextCtx = new FakeCommandContext(OutputFormat.Text, secretStore: secrets, tempRoot: _tempRoot);
        Assert.Equal(ExitCodes.Success, await showCmd.ExecuteAsync(showTextCtx));
        Assert.DoesNotContain(seed1, showTextCtx.OutputWriter.StdoutText, StringComparison.Ordinal);
        Assert.Contains(fingerprint1, showTextCtx.OutputWriter.StdoutText, StringComparison.Ordinal);

        // 6. Rotate preserves deviceId & createdAt, generates fresh Ed25519 keypair, and updates ISecretStore
        var rotateCtx = new FakeCommandContext(OutputFormat.Json, secretStore: secrets, tempRoot: _tempRoot);
        var rotateCmd = new MirrorDeviceRotateCommand(store) { Label = "Leon Laptop (Rotated)", AllowCleartextFallback = true };
        Assert.Equal(ExitCodes.Success, await rotateCmd.ExecuteAsync(rotateCtx));

        var seed2 = secrets.TryGetSecret(MirrorProtocolConstants.SecretStoreScope, MirrorSecretKeys.DevicePrivateKey);
        Assert.False(string.IsNullOrEmpty(seed2));
        Assert.NotEqual(seed1, seed2);
        Assert.DoesNotContain(seed2!, rotateCtx.OutputWriter.StdoutText, StringComparison.Ordinal);

        var rotatedJsonOnDisk = await File.ReadAllTextAsync(deviceJsonPath, Encoding.UTF8);
        Assert.DoesNotContain(seed2!, rotatedJsonOnDisk, StringComparison.Ordinal);

        using (var doc = JsonDocument.Parse(rotateCtx.OutputWriter.StdoutText))
        {
            Assert.True(doc.RootElement.GetProperty("rotated").GetBoolean());
            Assert.Equal("laptop-leon-01", doc.RootElement.GetProperty("deviceId").GetString());
            Assert.Equal("Leon Laptop (Rotated)", doc.RootElement.GetProperty("label").GetString());
            Assert.Equal(createdAt1, doc.RootElement.GetProperty("createdAt").GetString());
            Assert.NotEqual(publicKey1, doc.RootElement.GetProperty("publicKey").GetString());
            Assert.NotEqual(fingerprint1, doc.RootElement.GetProperty("fingerprint").GetString());
        }
    }

    [Fact]
    public async Task MirrorTrustCommands_PendingApproveRejectListRevokeAndExpiryWorkEndToEnd()
    {
        var trustStore = new TrustedDeviceStore();
        var baseCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var dataDir = baseCtx.Paths.DataDirectory;

        var kp1 = Ed25519DeviceCrypto.GenerateKeyPair();
        var kp2 = Ed25519DeviceCrypto.GenerateKeyPair();
        var kpExpired = Ed25519DeviceCrypto.GenerateKeyPair();
        var now = DateTimeOffset.UtcNow;

        trustStore.AddOrUpdatePendingPairing(dataDir, new PendingPairingRecord
        {
            RequestId = "pair_11111111111111111111111111111111",
            AgentId = "build-linux-01",
            DeviceLabel = "laptop-1",
            ConfirmCode = "482913",
            ExpiresAt = now.AddMinutes(2).ToString("O"),
            ClientDeviceId = "dev-1111111111111111",
            ClientKeyAlgorithm = MirrorProtocolConstants.DeviceKeyAlgorithmEd25519,
            ClientPublicKey = kp1.PublicKeyBase64Url,
            ClientFingerprint = kp1.Fingerprint,
            ReceivedAt = now.ToString("O"),
        }, now);

        trustStore.AddOrUpdatePendingPairing(dataDir, new PendingPairingRecord
        {
            RequestId = "pair_22222222222222222222222222222222",
            AgentId = "build-linux-01",
            DeviceLabel = "laptop-2",
            ConfirmCode = "774120",
            ExpiresAt = now.AddMinutes(2).ToString("O"),
            ClientDeviceId = "dev-2222222222222222",
            ClientKeyAlgorithm = MirrorProtocolConstants.DeviceKeyAlgorithmEd25519,
            ClientPublicKey = kp2.PublicKeyBase64Url,
            ClientFingerprint = kp2.Fingerprint,
            ReceivedAt = now.AddSeconds(1).ToString("O"),
        }, now);

        // Seed an expired pending record directly on disk to test expiry rejection
        var expiredRecord = new PendingPairingRecord
        {
            RequestId = "pair_expired000000000000000000000000",
            AgentId = "build-linux-01",
            DeviceLabel = "old-laptop",
            ConfirmCode = "999000",
            ExpiresAt = now.AddSeconds(-30).ToString("O"),
            ClientDeviceId = "dev-expired000000001",
            ClientKeyAlgorithm = MirrorProtocolConstants.DeviceKeyAlgorithmEd25519,
            ClientPublicKey = kpExpired.PublicKeyBase64Url,
            ClientFingerprint = kpExpired.Fingerprint,
            ReceivedAt = now.AddMinutes(-3).ToString("O"),
        };
        AtomicJsonFileStore.WriteAtomic(
            TrustedDeviceStore.GetPendingPairingsPath(dataDir),
            new
            {
                Pending = new[]
                {
                    trustStore.ListPendingPairings(dataDir)[0],
                    trustStore.ListPendingPairings(dataDir)[1],
                    expiredRecord,
                },
            });

        // 1. mirror trust pending hides expired by default
        var pendingCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var pendingCmd = new MirrorTrustPendingCommand(trustStore);
        Assert.Equal(ExitCodes.Success, await pendingCmd.ExecuteAsync(pendingCtx));
        using (var doc = JsonDocument.Parse(pendingCtx.OutputWriter.StdoutText))
        {
            Assert.Equal(2, doc.RootElement.GetProperty("count").GetInt32());
        }

        // 2. Approving expired pairing fails with pairing_expired and does NOT trust it
        var approveExpiredCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var approveExpiredCmd = new MirrorTrustApproveCommand(trustStore) { CodeOrRequestId = "999000" };
        Assert.Equal(ExitCodes.RuntimeError, await approveExpiredCmd.ExecuteAsync(approveExpiredCtx));
        Assert.Contains("[mirror:pairing_expired]", approveExpiredCtx.OutputWriter.StderrText, StringComparison.Ordinal);
        Assert.Null(trustStore.FindTrustedDevice(dataDir, "dev-expired000000001"));

        // 3. Approve laptop-1 by confirmCode
        var approveCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var approveCmd = new MirrorTrustApproveCommand(trustStore) { CodeOrRequestId = "482913" };
        Assert.Equal(ExitCodes.Success, await approveCmd.ExecuteAsync(approveCtx));

        string grantId1;
        using (var doc = JsonDocument.Parse(approveCtx.OutputWriter.StdoutText))
        {
            Assert.True(doc.RootElement.GetProperty("approved").GetBoolean());
            Assert.Equal("dev-1111111111111111", doc.RootElement.GetProperty("deviceId").GetString());
            grantId1 = doc.RootElement.GetProperty("grantId").GetString()!;
            Assert.StartsWith("grt_", grantId1, StringComparison.Ordinal);
            Assert.Equal(28, grantId1.Length); // "grt_" + 24 hex chars
        }

        // 4. Reject laptop-2 by requestId
        var rejectCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var rejectCmd = new MirrorTrustRejectCommand(trustStore)
        {
            CodeOrRequestId = "pair_22222222222222222222222222222222",
            Reason = "Unknown device",
        };
        Assert.Equal(ExitCodes.Success, await rejectCmd.ExecuteAsync(rejectCtx));
        using (var doc = JsonDocument.Parse(rejectCtx.OutputWriter.StdoutText))
        {
            Assert.True(doc.RootElement.GetProperty("rejected").GetBoolean());
            Assert.Equal("Unknown device", doc.RootElement.GetProperty("reason").GetString());
        }

        // Verify pair-decisions.json recorded both decisions and DrainPendingDecisions clears it
        var decisions = trustStore.DrainPendingDecisions(dataDir);
        Assert.Equal(2, decisions.Count);
        Assert.Contains(decisions, d => d.RequestId == "pair_11111111111111111111111111111111" && d.Approved && d.GrantId == grantId1);
        Assert.Contains(decisions, static d => d.RequestId == "pair_22222222222222222222222222222222" && !d.Approved && d.Reason == "Unknown device");
        Assert.Empty(trustStore.DrainPendingDecisions(dataDir));

        // 5. List active trusted devices
        var listCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var listCmd = new MirrorTrustListCommand(trustStore);
        Assert.Equal(ExitCodes.Success, await listCmd.ExecuteAsync(listCtx));
        using (var doc = JsonDocument.Parse(listCtx.OutputWriter.StdoutText))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
            Assert.Equal(grantId1, doc.RootElement.GetProperty("devices")[0].GetProperty("grantId").GetString());
        }

        // 6. Revoke by grantId marks device revoked offline AND enqueues revocation event for online agent
        var revokeCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var revokeCmd = new MirrorTrustRevokeCommand(trustStore) { DeviceIdOrGrantId = grantId1 };
        Assert.Equal(ExitCodes.Success, await revokeCmd.ExecuteAsync(revokeCtx));
        using (var doc = JsonDocument.Parse(revokeCtx.OutputWriter.StdoutText))
        {
            Assert.True(doc.RootElement.GetProperty("revoked").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("alreadyRevoked").GetBoolean());
            Assert.Equal("dev-1111111111111111", doc.RootElement.GetProperty("deviceId").GetString());
        }

        var revocations = trustStore.DrainPendingRevocations(dataDir);
        Assert.Single(revocations);
        Assert.Equal(grantId1, revocations[0].GrantId);
        Assert.Equal("dev-1111111111111111", revocations[0].ClientDeviceId);
        Assert.Empty(trustStore.DrainPendingRevocations(dataDir));

        // 7. Default trust list excludes revoked; --include-revoked shows it
        var listAfterCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        Assert.Equal(ExitCodes.Success, await listCmd.ExecuteAsync(listAfterCtx));
        using (var doc = JsonDocument.Parse(listAfterCtx.OutputWriter.StdoutText))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("count").GetInt32());
        }

        var listInclRevokedCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var listInclCmd = new MirrorTrustListCommand(trustStore) { IncludeRevoked = true };
        Assert.Equal(ExitCodes.Success, await listInclCmd.ExecuteAsync(listInclRevokedCtx));
        using (var doc = JsonDocument.Parse(listInclRevokedCtx.OutputWriter.StdoutText))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
            Assert.True(doc.RootElement.GetProperty("devices")[0].GetProperty("revoked").GetBoolean());
        }

        // 8. Paired target client-side persistence round-trip
        trustStore.SavePairedTarget(dataDir, new PairedTargetRecord
        {
            AgentId = "build-linux-01",
            RelayUrl = "https://relay.example.com",
            GrantId = grantId1,
            ClientDeviceId = "dev-1111111111111111",
            DeviceFingerprint = kp1.Fingerprint,
            PairedAt = now.ToString("O"),
        });
        var savedTarget = trustStore.TryGetPairedTarget(dataDir, "build-linux-01");
        Assert.NotNull(savedTarget);
        Assert.Equal(grantId1, savedTarget.GrantId);
        Assert.Single(trustStore.ListPairedTargets(dataDir));
        Assert.True(trustStore.RemovePairedTarget(dataDir, "build-linux-01"));
        Assert.Empty(trustStore.ListPairedTargets(dataDir));
    }

    [Fact]
    public async Task TrustedDeviceStore_ConcurrentAtomicReadsAndWrites_DoNotThrowSharingViolationOrCorruptJson()
    {
        var trustStore = new TrustedDeviceStore();
        var dataDir = Path.Combine(_tempRoot, "concurrent-data");
        var now = DateTimeOffset.UtcNow;

        var tasks = Enumerable.Range(0, 12).Select(i => Task.Run(() =>
        {
            var kp = Ed25519DeviceCrypto.GenerateKeyPair();
            var reqId = $"pair_{i:d32}";
            var code = $"{100000 + i:d6}";
            var deviceId = $"dev-concurrent-{i:d2}";

            trustStore.AddOrUpdatePendingPairing(dataDir, new PendingPairingRecord
            {
                RequestId = reqId,
                AgentId = "agent-c",
                DeviceLabel = $"device-{i}",
                ConfirmCode = code,
                ExpiresAt = now.AddMinutes(5).ToString("O"),
                ClientDeviceId = deviceId,
                ClientKeyAlgorithm = MirrorProtocolConstants.DeviceKeyAlgorithmEd25519,
                ClientPublicKey = kp.PublicKeyBase64Url,
                ClientFingerprint = kp.Fingerprint,
                ReceivedAt = now.ToString("O"),
            }, now);

            _ = trustStore.ListPendingPairings(dataDir, now: now);
            var approved = trustStore.ApprovePairing(dataDir, code, now);
            _ = trustStore.ListTrustedDevices(dataDir);

            if (i % 2 == 0)
            {
                _ = trustStore.RevokeDevice(dataDir, approved.Device.GrantId, now);
            }
        })).ToArray();

        await Task.WhenAll(tasks);

        var allDevices = trustStore.ListTrustedDevices(dataDir, includeRevoked: true);
        Assert.Equal(12, allDevices.Count);
        Assert.Equal(6, allDevices.Count(static d => d.Revoked));
        Assert.Equal(6, trustStore.ListTrustedDevices(dataDir, includeRevoked: false).Count);

        var mirrorDir = Path.Combine(dataDir, "mirror");
        Assert.DoesNotContain(Directory.GetFiles(mirrorDir), static f => f.EndsWith(".tmp", StringComparison.Ordinal));
    }
}
