using System.Text;
using System.Text.Json;
using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Plugin.Mirror.Commands;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Security;
using Dotrack.Plugin.Mirror.Tests.TestHelpers;
using Xunit;

namespace Dotrack.Plugin.Mirror.Tests;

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
    public async Task MirrorTrustCommands_ApproveDirectListRevokeAndPairedTargetsWorkEndToEnd()
    {
        var trustStore = new TrustedDeviceStore();
        var baseCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var dataDir = baseCtx.Paths.DataDirectory;

        var kp1 = Ed25519DeviceCrypto.GenerateKeyPair();
        var now = DateTimeOffset.UtcNow;

        // 1. Directly approve trusted device (join-code auto-approval path)
        var approved = trustStore.ApproveDirect(
            dataDir,
            clientDeviceId: "dev-1111111111111111",
            deviceLabel: "laptop-1",
            keyAlgorithm: MirrorProtocolConstants.DeviceKeyAlgorithmEd25519,
            clientPublicKey: kp1.PublicKeyBase64Url,
            clientFingerprint: kp1.Fingerprint,
            now: now);
        var grantId1 = approved.GrantId;
        Assert.StartsWith("grt_", grantId1, StringComparison.Ordinal);
        Assert.Equal(28, grantId1.Length); // "grt_" + 24 hex chars

        // 2. List active trusted devices (both JSON and human-readable text output)
        var listCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var listCmd = new MirrorTrustListCommand(trustStore);
        Assert.Equal(ExitCodes.Success, await listCmd.ExecuteAsync(listCtx));
        using (var doc = JsonDocument.Parse(listCtx.OutputWriter.StdoutText))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
            Assert.Equal(grantId1, doc.RootElement.GetProperty("devices")[0].GetProperty("grantId").GetString());
        }

        var listTextCtx = new FakeCommandContext(OutputFormat.Text, tempRoot: _tempRoot);
        Assert.Equal(ExitCodes.Success, await listCmd.ExecuteAsync(listTextCtx));
        Assert.Equal(
            $"dev-1111111111111111\t{kp1.Fingerprint}\tlaptop-1\tactive\tapproved={approved.ApprovedAt}",
            listTextCtx.OutputWriter.StdoutText.Trim());

        // 3. Revoke marks device revoked offline AND enqueues revocation event for online agent
        var revokeTextCtx = new FakeCommandContext(OutputFormat.Text, tempRoot: _tempRoot);
        var revokeCmd = new MirrorTrustRevokeCommand(trustStore) { DeviceIdOrGrantId = grantId1 };
        Assert.Equal(ExitCodes.Success, await revokeCmd.ExecuteAsync(revokeTextCtx));
        Assert.Equal("Device 'dev-1111111111111111' has been revoked.", revokeTextCtx.OutputWriter.StdoutText.Trim());

        var revokeAgainJsonCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        Assert.Equal(ExitCodes.Success, await revokeCmd.ExecuteAsync(revokeAgainJsonCtx));
        using (var doc = JsonDocument.Parse(revokeAgainJsonCtx.OutputWriter.StdoutText))
        {
            Assert.True(doc.RootElement.GetProperty("revoked").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("alreadyRevoked").GetBoolean());
            Assert.Equal("dev-1111111111111111", doc.RootElement.GetProperty("deviceId").GetString());
        }

        var revocations = trustStore.DrainPendingRevocations(dataDir);
        Assert.Single(revocations);
        Assert.Equal(grantId1, revocations[0].GrantId);
        Assert.Equal("dev-1111111111111111", revocations[0].ClientDeviceId);
        Assert.Empty(trustStore.DrainPendingRevocations(dataDir));

        // 4. Default trust list excludes revoked; --include-revoked shows it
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

        // 5. Paired target client-side persistence round-trip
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
    [Trait("Category", "Integration")]
    public async Task TrustedDeviceStore_ConcurrentAtomicReadsAndWrites_DoNotThrowSharingViolationOrCorruptJson()
    {
        var trustStore = new TrustedDeviceStore();
        var dataDir = Path.Combine(_tempRoot, "concurrent-data");
        var now = DateTimeOffset.UtcNow;

        var tasks = Enumerable.Range(0, 12).Select(i => Task.Run(() =>
        {
            var kp = Ed25519DeviceCrypto.GenerateKeyPair();
            var deviceId = $"dev-concurrent-{i:d2}";

            var approved = trustStore.ApproveDirect(
                dataDir,
                clientDeviceId: deviceId,
                deviceLabel: $"device-{i}",
                keyAlgorithm: MirrorProtocolConstants.DeviceKeyAlgorithmEd25519,
                clientPublicKey: kp.PublicKeyBase64Url,
                clientFingerprint: kp.Fingerprint,
                now: now);
            _ = trustStore.ListTrustedDevices(dataDir);

            if (i % 2 == 0)
            {
                _ = trustStore.RevokeDevice(dataDir, approved.GrantId, now);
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
