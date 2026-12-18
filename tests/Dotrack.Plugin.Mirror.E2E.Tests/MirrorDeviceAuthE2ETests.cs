using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dotrack.Abstractions.Commands;
using Dotrack.Plugin.Mirror.Protocol;
using Xunit;

namespace Dotrack.Plugin.Mirror.E2E.Tests;

/// <summary>
/// Stage 2 (<c>mirror-device-auth</c>) real cross-process E2E verification combining real Go <c>mirror-relay</c>
/// and real dual-target <c>Dotrack.Host</c> subprocesses with isolated <c>DOTRACK_HOME</c> installations.
/// Covers acceptance criteria B03, B04, B05, and B06.
/// </summary>
[Collection("MirrorE2E")]
public sealed class MirrorDeviceAuthE2ETests(MirrorE2EFixture fixture)
{
    [Fact]
    public async Task DeviceIdentity_InitShowRotate_PrivateKeySecretStoreIsolation_AndDoctorHealthy_WorkEndToEnd()
    {
        // B03 & B06: Real Dotrack.Host loads Dotrack.Plugin.Mirror with BouncyCastle.Cryptography bundled,
        // passes doctor health check, initializes/shows/rotates Ed25519 device identity with zero plaintext private key leakage.
        var home = await fixture.CreateIsolatedInstalledHomeAsync();

        var doctor = await fixture.RunDotrackAsync(home, ["doctor", "--skip-network", "--output", "json"]);
        Assert.True(doctor.ExitCode == ExitCodes.Success, $"doctor failed:\nSTDOUT:\n{doctor.Stdout}\nSTDERR:\n{doctor.Stderr}");
        using (var doc = JsonDocument.Parse(doctor.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("healthy").GetBoolean());
            Assert.Equal(0, doc.RootElement.GetProperty("summary").GetProperty("fail").GetInt32());
        }

        // Before init, device show reports initialized=false
        var showBefore = await fixture.RunDotrackAsync(home, ["mirror", "device", "show", "--output", "json"]);
        Assert.True(showBefore.ExitCode == ExitCodes.Success, $"device show (before init) failed:\n{showBefore.Stderr}");
        using (var doc = JsonDocument.Parse(showBefore.Stdout))
        {
            Assert.False(doc.RootElement.GetProperty("initialized").GetBoolean());
        }

        // Init Ed25519 device identity
        var initRes = await fixture.RunDotrackAsync(
            home,
            ["mirror", "device", "init", "--id", "dev-e2e-laptop", "--label", "E2E Laptop", "--allow-cleartext-fallback", "--output", "json"]);
        Assert.True(initRes.ExitCode == ExitCodes.Success, $"device init failed:\n{initRes.Stderr}\n{initRes.Stdout}");

        string initialPubKey;
        string initialFingerprint;
        using (var doc = JsonDocument.Parse(initRes.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("created").GetBoolean());
            Assert.Equal("dev-e2e-laptop", doc.RootElement.GetProperty("deviceId").GetString());
            Assert.Equal("E2E Laptop", doc.RootElement.GetProperty("label").GetString());
            Assert.Equal("ed25519", doc.RootElement.GetProperty("keyAlgorithm").GetString());
            Assert.True(doc.RootElement.GetProperty("privateKeyStored").GetBoolean());
            initialPubKey = doc.RootElement.GetProperty("publicKey").GetString()!;
            initialFingerprint = doc.RootElement.GetProperty("fingerprint").GetString()!;
            Assert.Equal(43, initialPubKey.Length);
            Assert.Equal(16, initialFingerprint.Length);
        }

        // Verify secret store holds the private seed while device.json & config.json never contain it
        var secretFile = Path.Combine(home, "config", "secrets", "dotrack.mirror.json");
        Assert.True(File.Exists(secretFile), $"Expected scoped secret file at '{secretFile}'.");
        var secretFileRaw = await File.ReadAllTextAsync(secretFile);
        Assert.Contains("device-private-key", secretFileRaw, StringComparison.Ordinal);

        // Extract raw stored seed value if cleartext fallback or verify via auth/show absence
        string? storedSeed = null;
        try
        {
            using var secretDoc = JsonDocument.Parse(secretFileRaw);
            if (secretDoc.RootElement.TryGetProperty("device-private-key", out var seedEl) && seedEl.ValueKind == JsonValueKind.String)
            {
                storedSeed = seedEl.GetString();
            }
        }
        catch
        {
            // Platform keyring or encrypted secret wrapper is also valid; proceed with structural checks.
        }

        var deviceJsonPath = Path.Combine(home, "data", "mirror", "device.json");
        Assert.True(File.Exists(deviceJsonPath), $"Expected public metadata at '{deviceJsonPath}'.");
        var deviceJsonRaw = await File.ReadAllTextAsync(deviceJsonPath);
        Assert.Contains("dev-e2e-laptop", deviceJsonRaw, StringComparison.Ordinal);
        Assert.Contains(initialPubKey, deviceJsonRaw, StringComparison.Ordinal);
        Assert.DoesNotContain("privateKey", deviceJsonRaw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("seed", deviceJsonRaw, StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(storedSeed))
        {
            Assert.DoesNotContain(storedSeed, deviceJsonRaw, StringComparison.Ordinal);
        }

        var configFile = Path.Combine(home, "config", "config.json");
        if (File.Exists(configFile))
        {
            var configRaw = await File.ReadAllTextAsync(configFile);
            Assert.DoesNotContain("device-private-key", configRaw, StringComparison.Ordinal);
            if (!string.IsNullOrEmpty(storedSeed))
            {
                Assert.DoesNotContain(storedSeed, configRaw, StringComparison.Ordinal);
            }
        }

        // `mirror device show` (both text and json) must never print private seed
        var showJson = await fixture.RunDotrackAsync(home, ["mirror", "device", "show", "--output", "json"]);
        Assert.Equal(ExitCodes.Success, showJson.ExitCode);
        using (var doc = JsonDocument.Parse(showJson.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("initialized").GetBoolean());
            Assert.Equal("dev-e2e-laptop", doc.RootElement.GetProperty("deviceId").GetString());
            Assert.Equal(initialFingerprint, doc.RootElement.GetProperty("fingerprint").GetString());
            Assert.True(doc.RootElement.GetProperty("privateKeyStored").GetBoolean());
        }

        var showText = await fixture.RunDotrackAsync(home, ["mirror", "device", "show"]);
        Assert.Equal(ExitCodes.Success, showText.ExitCode);
        if (!string.IsNullOrEmpty(storedSeed))
        {
            Assert.DoesNotContain(storedSeed, showJson.Stdout, StringComparison.Ordinal);
            Assert.DoesNotContain(storedSeed, showJson.Stderr, StringComparison.Ordinal);
            Assert.DoesNotContain(storedSeed, showText.Stdout, StringComparison.Ordinal);
            Assert.DoesNotContain(storedSeed, showText.Stderr, StringComparison.Ordinal);
        }

        // `mirror device rotate` preserves deviceId while replacing keypair & fingerprint
        var rotateRes = await fixture.RunDotrackAsync(
            home,
            ["mirror", "device", "rotate", "--label", "E2E Laptop Rotated", "--allow-cleartext-fallback", "--output", "json"]);
        Assert.True(rotateRes.ExitCode == ExitCodes.Success, $"device rotate failed:\n{rotateRes.Stderr}");
        using (var doc = JsonDocument.Parse(rotateRes.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("rotated").GetBoolean());
            Assert.Equal("dev-e2e-laptop", doc.RootElement.GetProperty("deviceId").GetString());
            Assert.Equal("E2E Laptop Rotated", doc.RootElement.GetProperty("label").GetString());
            var newPubKey = doc.RootElement.GetProperty("publicKey").GetString()!;
            var newFp = doc.RootElement.GetProperty("fingerprint").GetString()!;
            Assert.NotEqual(initialPubKey, newPubKey);
            Assert.NotEqual(initialFingerprint, newFp);
        }
    }

    [Fact]
    public async Task ZeroTrustPairing_SilentRepeatedExec_AgentRestartPersistence_Reject_AndKeyRotation_WorkEndToEnd()
    {
        // B03 & B04: Full zero-trust loop with NO callerToken on either side:
        // pair (6-digit code) -> trust approve -> silent repeated exec -> agent restart -> silent auto-refresh exec
        // -> pairing rejection -> device rotate invalidates old grant until re-paired.
        var agentHome = await fixture.CreateIsolatedInstalledHomeAsync();
        var clientHome = await fixture.CreateIsolatedInstalledHomeAsync();
        var rejectedClientHome = await fixture.CreateIsolatedInstalledHomeAsync();
        var workDir = fixture.CreateTempDirectory("device-auth-work");
        var agentsFile = Path.Combine(fixture.CreateTempDirectory("device-auth-relay"), "agents.json");

        const string agentId = "e2e-zero-trust-node";

        await using var relay = await fixture.StartRelayAsync(
            "127.0.0.1:0",
            agentsFile,
            autoRegister: true);

        // NOTE: NO DOTRACK_MIRROR_CALLER_TOKEN and NO agent-secret! Unified Ed25519 identity + fail-closed device auth.
        var agentProc = fixture.StartDotrackBackground(
            agentHome,
            ["mirror", "agent", "--relay", relay.BaseUrl, "--agent-id", agentId, "--workdir", workDir, "--allow-cleartext-fallback"]);

        try
        {
            await agentProc.WaitForStderrMatchAsync(
                static line => line.Contains("[mirror:connected]", StringComparison.Ordinal),
                TimeSpan.FromSeconds(20));

            // 1. Unpaired device cannot execute (fail-closed)
            var initUnpaired = await fixture.RunDotrackAsync(
                clientHome,
                ["mirror", "device", "init", "--id", "dev-e2e-primary", "--label", "Primary DevBox", "--allow-cleartext-fallback", "--output", "json"]);
            Assert.Equal(ExitCodes.Success, initUnpaired.ExitCode);

            var deniedBeforePair = await fixture.RunDotrackAsync(
                clientHome,
                ["mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl, "--no-stdin", "--allow-cleartext-fallback", "--output", "json", "--", fixture.PythonExecutable, "-c", "print('nope')"]);
            Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, deniedBeforePair.ExitCode);
            Assert.Contains("device_not_trusted", deniedBeforePair.Stderr, StringComparison.Ordinal);

            // 2. First-time pairing with 6-digit confirm code: B starts `mirror pair`, A runs `trust pending` & `trust approve <code>`
            var (grantId, confirmCode) = await PairAndApproveAsync(
                agentHome,
                clientHome,
                relay.BaseUrl,
                agentId,
                expectedDeviceId: "dev-e2e-primary",
                label: "Primary DevBox");

            Assert.StartsWith("grt_", grantId, StringComparison.Ordinal);
            Assert.Equal(6, confirmCode.Length);

            // Verify trusted-devices.json on A and paired-targets.json on B were persisted
            var trustedDevicesPath = Path.Combine(agentHome, "data", "mirror", "trusted-devices.json");
            var pairedTargetsPath = Path.Combine(clientHome, "data", "mirror", "paired-targets.json");
            Assert.True(File.Exists(trustedDevicesPath), $"Expected '{trustedDevicesPath}' on Agent A.");
            Assert.True(File.Exists(pairedTargetsPath), $"Expected '{pairedTargetsPath}' on Client B.");

            var trustList = await fixture.RunDotrackAsync(agentHome, ["mirror", "trust", "list", "--output", "json"]);
            Assert.Equal(ExitCodes.Success, trustList.ExitCode);
            using (var doc = JsonDocument.Parse(trustList.Stdout))
            {
                Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
                var dev = doc.RootElement.GetProperty("devices")[0];
                Assert.Equal("dev-e2e-primary", dev.GetProperty("deviceId").GetString());
                Assert.Equal(grantId, dev.GetProperty("grantId").GetString());
                Assert.False(dev.GetProperty("revoked").GetBoolean());
            }

            // 3. Subsequent `mirror exec` runs silently WITHOUT confirmation and WITHOUT callerToken!
            var exec1 = await fixture.RunDotrackAsync(
                clientHome,
                ["mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl, "--no-stdin", "--allow-cleartext-fallback", "--output", "json", "--", fixture.PythonExecutable, "-c", "print('silent-exec-1')"]);
            Assert.True(exec1.ExitCode == 0, $"First silent exec failed:\nSTDOUT:\n{exec1.Stdout}\nSTDERR:\n{exec1.Stderr}");
            Assert.Empty(exec1.Stderr);
            using (var doc = JsonDocument.Parse(exec1.Stdout))
            {
                Assert.True(doc.RootElement.GetProperty("transportOk").GetBoolean());
                Assert.Equal(0, doc.RootElement.GetProperty("remoteExitCode").GetInt32());
                Assert.Equal("silent-exec-1", doc.RootElement.GetProperty("stdout").GetString()!.Trim());
            }

            // Verify cached grant token exists in B's ISecretStore (`mirror auth show` lists key without leaking plaintext)
            var authShowB = await fixture.RunDotrackAsync(clientHome, ["mirror", "auth", "show", "--output", "json"]);
            Assert.Equal(ExitCodes.Success, authShowB.ExitCode);
            using (var doc = JsonDocument.Parse(authShowB.Stdout))
            {
                var keys = doc.RootElement.GetProperty("storedKeys").EnumerateArray().Select(static e => e.GetString()!).ToArray();
                Assert.Contains("device-private-key", keys);
                Assert.Contains($"device-grant-token:{agentId}", keys);
            }

            // Second consecutive exec reuses cached token seamlessly
            var exec2 = await fixture.RunDotrackAsync(
                clientHome,
                ["mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl, "--no-stdin", "--allow-cleartext-fallback", "--", fixture.PythonExecutable, "-c", "print('silent-exec-2')"]);
            Assert.Equal(0, exec2.ExitCode);
            Assert.Equal("silent-exec-2", exec2.Stdout.Trim());

            // 4. Restart `mirror agent` (wiping in-memory short-lived tokens on A):
            // B must automatically refresh via silent challenge -> Ed25519 sign -> exchange WITHOUT re-pairing!
            await agentProc.DisposeAsync();
            agentProc = fixture.StartDotrackBackground(
                agentHome,
                ["mirror", "agent", "--relay", relay.BaseUrl, "--agent-id", agentId, "--workdir", workDir, "--allow-cleartext-fallback"]);

            await agentProc.WaitForStderrMatchAsync(
                static line => line.Contains("[mirror:connected]", StringComparison.Ordinal) &&
                               line.Contains("generation=2", StringComparison.Ordinal),
                TimeSpan.FromSeconds(20));

            var execAfterRestart = await fixture.RunDotrackAsync(
                clientHome,
                ["mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl, "--no-stdin", "--allow-cleartext-fallback", "--", fixture.PythonExecutable, "-c", "print('after-agent-restart-ok')"]);
            Assert.True(execAfterRestart.ExitCode == 0, $"Exec after agent restart failed:\nSTDOUT:\n{execAfterRestart.Stdout}\nSTDERR:\n{execAfterRestart.Stderr}");
            Assert.Equal("after-agent-restart-ok", execAfterRestart.Stdout.Trim());

            // 5. Pairing rejection flow (`mirror trust reject <code>` -> `mirror pair` exits 255 with `pairing_rejected`)
            await using (var rejectPairProc = fixture.StartDotrackBackground(
                rejectedClientHome,
                ["mirror", "pair", "-t", agentId, "--relay", relay.BaseUrl, "--label", "Untrusted Guest", "--timeout", "30", "--allow-cleartext-fallback", "--output", "json"]))
            {
                var rejectCode = await WaitForConfirmCodeAsync(rejectPairProc, TimeSpan.FromSeconds(15));
                await WaitForPendingCodeOnAgentAsync(agentHome, rejectCode, TimeSpan.FromSeconds(10));

                var rejectRes = await fixture.RunDotrackAsync(
                    agentHome,
                    ["mirror", "trust", "reject", rejectCode, "--reason", "not_recognized", "--output", "json"]);
                Assert.True(rejectRes.ExitCode == ExitCodes.Success, $"trust reject failed:\n{rejectRes.Stderr}");

                var pairExit = await rejectPairProc.WaitForExitAsync(TimeSpan.FromSeconds(15));
                Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, pairExit);
                Assert.Contains("pairing_rejected", rejectPairProc.GetAllStderr(), StringComparison.Ordinal);
                using var rejectJson = JsonDocument.Parse(rejectPairProc.GetAllStdout());
                Assert.False(rejectJson.RootElement.GetProperty("ok").GetBoolean());
                Assert.Equal("pairing_rejected", rejectJson.RootElement.GetProperty("errorCode").GetString());
            }

            // 6. Rotating B's device keypair immediately purges cached token and blocks exec (`invalid_device_signature`) until re-paired
            var rotateRes = await fixture.RunDotrackAsync(
                clientHome,
                ["mirror", "device", "rotate", "--allow-cleartext-fallback", "--output", "json"]);
            Assert.Equal(ExitCodes.Success, rotateRes.ExitCode);

            var execAfterRotate = await fixture.RunDotrackAsync(
                clientHome,
                ["mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl, "--no-stdin", "--allow-cleartext-fallback", "--", fixture.PythonExecutable, "-c", "print('should-fail')"]);
            Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, execAfterRotate.ExitCode);
            Assert.Contains("invalid_device_signature", execAfterRotate.Stderr, StringComparison.Ordinal);

            // Re-pairing the rotated key succeeds and restores silent exec
            var (rotatedGrantId, _) = await PairAndApproveAsync(
                agentHome,
                clientHome,
                relay.BaseUrl,
                agentId,
                expectedDeviceId: "dev-e2e-primary",
                label: "Primary DevBox");
            Assert.NotEqual(grantId, rotatedGrantId);

            var execAfterRePair = await fixture.RunDotrackAsync(
                clientHome,
                ["mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl, "--no-stdin", "--allow-cleartext-fallback", "--", fixture.PythonExecutable, "-c", "print('repaired-ok')"]);
            Assert.Equal(0, execAfterRePair.ExitCode);
            Assert.Equal("repaired-ok", execAfterRePair.Stdout.Trim());
        }
        finally
        {
            await agentProc.DisposeAsync();
        }
    }

    [Fact]
    public async Task DeviceRevocation_OnlineInstantKill_OfflineRestartReject_MultiDeviceIsolation_AndAuditLog_WorkEndToEnd()
    {
        // B05: Real online revocation kills in-flight command & grandchild immediately via GRANT_REVOKED without
        // disturbing another paired device; offline revocation persists across agent restart; audit.jsonl records
        // clientDeviceId/grantId/authMethod with zero secret leakage.
        var agentHome = await fixture.CreateIsolatedInstalledHomeAsync();
        var device1Home = await fixture.CreateIsolatedInstalledHomeAsync();
        var device2Home = await fixture.CreateIsolatedInstalledHomeAsync();
        var workDir = fixture.CreateTempDirectory("revoke-work");
        var agentsFile = Path.Combine(fixture.CreateTempDirectory("revoke-relay"), "agents.json");

        const string agentId = "e2e-revoke-node";

        await using var relay = await fixture.StartRelayAsync(
            "127.0.0.1:0",
            agentsFile,
            autoRegister: true);

        // Run agent in strict `--auth-mode device` (callerToken disabled, unified Ed25519 tunnel auth)
        var agentProc = fixture.StartDotrackBackground(
            agentHome,
            ["mirror", "agent", "--relay", relay.BaseUrl, "--agent-id", agentId, "--workdir", workDir, "--auth-mode", "device", "--allow-cleartext-fallback"]);

        try
        {
            await agentProc.WaitForStderrMatchAsync(
                static line => line.Contains("[mirror:connected]", StringComparison.Ordinal),
                TimeSpan.FromSeconds(20));

            // Initialize and pair Device 1 and Device 2
            var init1 = await fixture.RunDotrackAsync(
                device1Home,
                ["mirror", "device", "init", "--id", "dev-e2e-alpha", "--label", "Alpha Laptop", "--allow-cleartext-fallback", "--output", "json"]);
            Assert.Equal(ExitCodes.Success, init1.ExitCode);

            var init2 = await fixture.RunDotrackAsync(
                device2Home,
                ["mirror", "device", "init", "--id", "dev-e2e-beta", "--label", "Beta Workstation", "--allow-cleartext-fallback", "--output", "json"]);
            Assert.Equal(ExitCodes.Success, init2.ExitCode);

            var (grant1, _) = await PairAndApproveAsync(agentHome, device1Home, relay.BaseUrl, agentId, "dev-e2e-alpha", "Alpha Laptop");
            var (grant2, _) = await PairAndApproveAsync(agentHome, device2Home, relay.BaseUrl, agentId, "dev-e2e-beta", "Beta Workstation");

            // Prime Device 2's cached grant token so both devices have active tokens
            var betaWarm = await fixture.RunDotrackAsync(
                device2Home,
                ["mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl, "--auth-mode", "device", "--no-stdin", "--allow-cleartext-fallback", "--", fixture.PythonExecutable, "-c", "print('beta-ready')"]);
            Assert.Equal(0, betaWarm.ExitCode);
            Assert.Equal("beta-ready", betaWarm.Stdout.Trim());

            // 1. Online revocation: start a long-running exec on Device 1 that spawns a 60s grandchild process
            var pidFile = Path.Combine(workDir, "revoke-grandchild.pid");
            var spawnScript =
                "import subprocess, sys, time; " +
                "p = subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(60)']); " +
                "open(sys.argv[1], 'w').write(str(p.pid)); " +
                "print('STARTED', flush=True); " +
                "time.sleep(60)";

            await using var longRunningAlpha = fixture.StartDotrackBackground(
                device1Home,
                [
                    "mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl, "--auth-mode", "device",
                    "--no-stdin", "--allow-cleartext-fallback", "--",
                    fixture.PythonExecutable, "-c", spawnScript, pidFile,
                ]);

            await WaitUntilAsync(
                () => Task.FromResult(File.Exists(pidFile) && new FileInfo(pidFile).Length > 0),
                TimeSpan.FromSeconds(15),
                "Device 1 remote process did not write grandchild PID file in time.");

            var grandchildPid = int.Parse((await File.ReadAllTextAsync(pidFile)).Trim(), CultureInfo.InvariantCulture);

            // Revoke Device 1 while its command is actively running!
            var revokeAlpha = await fixture.RunDotrackAsync(
                agentHome,
                ["mirror", "trust", "revoke", "dev-e2e-alpha", "--output", "json"]);
            Assert.True(revokeAlpha.ExitCode == ExitCodes.Success, $"trust revoke alpha failed:\n{revokeAlpha.Stderr}");
            using (var doc = JsonDocument.Parse(revokeAlpha.Stdout))
            {
                Assert.True(doc.RootElement.GetProperty("revoked").GetBoolean());
                Assert.Equal(grant1, doc.RootElement.GetProperty("grantId").GetString());
            }

            // In-flight command on Device 1 must terminate immediately with exit 255 & device_revoked
            var alphaExit = await longRunningAlpha.WaitForExitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, alphaExit);
            Assert.Contains("device_revoked", longRunningAlpha.GetAllStderr(), StringComparison.Ordinal);

            // Agent must log both local revocation and relay GRANT_REVOKED_ACK
            await agentProc.WaitForStderrMatchAsync(
                line => line.Contains("[mirror:revoked]", StringComparison.Ordinal) && line.Contains(grant1, StringComparison.Ordinal),
                TimeSpan.FromSeconds(10));
            await agentProc.WaitForStderrMatchAsync(
                line => line.Contains("[mirror:revoked-ack]", StringComparison.Ordinal) && line.Contains(grant1, StringComparison.Ordinal),
                TimeSpan.FromSeconds(10));

            // Remote grandchild process must be dead (zero orphans!)
            await AssertProcessExitedAsync(grandchildPid, TimeSpan.FromSeconds(5), $"AGENT STDERR:\n{agentProc.GetAllStderr()}\nALPHA STDOUT:\n{longRunningAlpha.GetAllStdout()}\nALPHA STDERR:\n{longRunningAlpha.GetAllStderr()}");

            // Subsequent exec from revoked Device 1 must be rejected immediately with 255 & device_revoked
            var alphaRetry = await fixture.RunDotrackAsync(
                device1Home,
                ["mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl, "--auth-mode", "device", "--no-stdin", "--allow-cleartext-fallback", "--", fixture.PythonExecutable, "-c", "print('nope')"]);
            Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, alphaRetry.ExitCode);
            Assert.Contains("device_revoked", alphaRetry.Stderr, StringComparison.Ordinal);

            // Device 2 must be completely unaffected by Device 1's revocation
            var betaStillWorks = await fixture.RunDotrackAsync(
                device2Home,
                ["mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl, "--auth-mode", "device", "--no-stdin", "--allow-cleartext-fallback", "--", fixture.PythonExecutable, "-c", "print('beta-unaffected')"]);
            Assert.True(betaStillWorks.ExitCode == 0, $"Device 2 should remain authorized:\n{betaStillWorks.Stderr}");
            Assert.Equal("beta-unaffected", betaStillWorks.Stdout.Trim());

            // 2. Offline revocation: stop Agent A, revoke Device 2 by grantId while offline, restart Agent A
            await agentProc.DisposeAsync();

            var revokeBetaOffline = await fixture.RunDotrackAsync(
                agentHome,
                ["mirror", "trust", "revoke", grant2, "--output", "json"]);
            Assert.True(revokeBetaOffline.ExitCode == ExitCodes.Success, $"offline trust revoke beta failed:\n{revokeBetaOffline.Stderr}");

            agentProc = fixture.StartDotrackBackground(
                agentHome,
                ["mirror", "agent", "--relay", relay.BaseUrl, "--agent-id", agentId, "--workdir", workDir, "--auth-mode", "device", "--allow-cleartext-fallback"]);

            await agentProc.WaitForStderrMatchAsync(
                static line => line.Contains("[mirror:connected]", StringComparison.Ordinal) &&
                               line.Contains("generation=2", StringComparison.Ordinal),
                TimeSpan.FromSeconds(20));

            var betaAfterOfflineRevoke = await fixture.RunDotrackAsync(
                device2Home,
                ["mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl, "--auth-mode", "device", "--no-stdin", "--allow-cleartext-fallback", "--", fixture.PythonExecutable, "-c", "print('nope')"]);
            Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, betaAfterOfflineRevoke.ExitCode);
            Assert.Contains("device_revoked", betaAfterOfflineRevoke.Stderr, StringComparison.Ordinal);

            // `trust list` shows 0 active, `--include-revoked` shows both revoked devices
            var activeList = await fixture.RunDotrackAsync(agentHome, ["mirror", "trust", "list", "--output", "json"]);
            using (var doc = JsonDocument.Parse(activeList.Stdout))
            {
                Assert.Equal(0, doc.RootElement.GetProperty("count").GetInt32());
            }

            var allList = await fixture.RunDotrackAsync(agentHome, ["mirror", "trust", "list", "--include-revoked", "--output", "json"]);
            using (var doc = JsonDocument.Parse(allList.Stdout))
            {
                Assert.Equal(2, doc.RootElement.GetProperty("count").GetInt32());
            }

            // 3. Audit log verification: records clientDeviceId, grantId, authMethod="device" and ZERO secret leakage
            var auditPath = Path.Combine(agentHome, "data", "mirror", "audit.jsonl");
            Assert.True(File.Exists(auditPath), $"Expected audit log at '{auditPath}'.");

            var auditRaw = await ReadSharedFileTextAsync(auditPath);
            Assert.DoesNotContain("device-private-key", auditRaw, StringComparison.Ordinal);
            Assert.DoesNotContain("mdt_", auditRaw, StringComparison.Ordinal);

            var entries = auditRaw
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(static line => JsonDocument.Parse(line))
                .ToList();
            try
            {
                Assert.Contains(entries, doc =>
                    doc.RootElement.TryGetProperty("clientDeviceId", out var devEl) &&
                    devEl.GetString() == "dev-e2e-beta" &&
                    doc.RootElement.TryGetProperty("grantId", out var grantEl) &&
                    grantEl.GetString() == grant2 &&
                    doc.RootElement.TryGetProperty("authMethod", out var methodEl) &&
                    methodEl.GetString() == "device" &&
                    doc.RootElement.GetProperty("outcome").GetString() == "completed");

                Assert.Contains(entries, doc =>
                    doc.RootElement.TryGetProperty("clientDeviceId", out var devEl) &&
                    devEl.GetString() == "dev-e2e-alpha" &&
                    doc.RootElement.TryGetProperty("grantId", out var grantEl) &&
                    grantEl.GetString() == grant1 &&
                    doc.RootElement.TryGetProperty("errorCode", out var errEl) &&
                    errEl.GetString() == MirrorErrorCodes.DeviceRevoked);
            }
            finally
            {
                foreach (var doc in entries)
                {
                    doc.Dispose();
                }
            }
        }
        finally
        {
            await agentProc.DisposeAsync();
        }
    }

    private async Task<(string GrantId, string ConfirmCode)> PairAndApproveAsync(
        string agentHome,
        string clientHome,
        string relayBaseUrl,
        string agentId,
        string expectedDeviceId,
        string label)
    {
        await using var pairProc = fixture.StartDotrackBackground(
            clientHome,
            ["mirror", "pair", "-t", agentId, "--relay", relayBaseUrl, "--label", label, "--timeout", "30", "--allow-cleartext-fallback", "--output", "json"]);

        var confirmCode = await WaitForConfirmCodeAsync(pairProc, TimeSpan.FromSeconds(15));
        await WaitForPendingCodeOnAgentAsync(agentHome, confirmCode, TimeSpan.FromSeconds(10));

        var approveRes = await fixture.RunDotrackAsync(
            agentHome,
            ["mirror", "trust", "approve", confirmCode, "--output", "json"]);
        Assert.True(approveRes.ExitCode == ExitCodes.Success, $"trust approve failed:\nSTDOUT:\n{approveRes.Stdout}\nSTDERR:\n{approveRes.Stderr}");

        string approvedGrantId;
        using (var approveDoc = JsonDocument.Parse(approveRes.Stdout))
        {
            Assert.True(approveDoc.RootElement.GetProperty("approved").GetBoolean());
            Assert.Equal(expectedDeviceId, approveDoc.RootElement.GetProperty("deviceId").GetString());
            approvedGrantId = approveDoc.RootElement.GetProperty("grantId").GetString()!;
        }

        var pairExit = await pairProc.WaitForExitAsync(TimeSpan.FromSeconds(15));
        Assert.True(pairExit == ExitCodes.Success, $"mirror pair failed (exit {pairExit}):\nSTDOUT:\n{pairProc.GetAllStdout()}\nSTDERR:\n{pairProc.GetAllStderr()}");

        using var pairDoc = JsonDocument.Parse(pairProc.GetAllStdout());
        Assert.True(pairDoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.Equal("approved", pairDoc.RootElement.GetProperty("status").GetString());
        Assert.Equal(approvedGrantId, pairDoc.RootElement.GetProperty("grantId").GetString());
        Assert.Equal(expectedDeviceId, pairDoc.RootElement.GetProperty("clientDeviceId").GetString());

        // Stage 4: Pairing must return and pin the Agent's Ed25519 identity triplet
        var agentDeviceJson = await File.ReadAllTextAsync(Path.Combine(agentHome, "data", "mirror", "device.json"));
        using var agentDeviceDoc = JsonDocument.Parse(agentDeviceJson);
        var expectedAgentDeviceId = agentDeviceDoc.RootElement.GetProperty("deviceId").GetString()!;
        var expectedAgentPublicKey = agentDeviceDoc.RootElement.GetProperty("publicKey").GetString()!;
        var expectedAgentFingerprint = agentDeviceDoc.RootElement.GetProperty("fingerprint").GetString()!;

        Assert.Equal(expectedAgentDeviceId, pairDoc.RootElement.GetProperty("agentDeviceId").GetString());
        Assert.Equal(expectedAgentPublicKey, pairDoc.RootElement.GetProperty("agentPublicKey").GetString());
        Assert.Equal(expectedAgentFingerprint, pairDoc.RootElement.GetProperty("agentFingerprint").GetString());

        var pairedTargetsRaw = await File.ReadAllTextAsync(Path.Combine(clientHome, "data", "mirror", "paired-targets.json"));
        using var pairedTargetsDoc = JsonDocument.Parse(pairedTargetsRaw);
        var pinnedEntry = pairedTargetsDoc.RootElement.GetProperty("targets")
            .EnumerateArray()
            .Single(t => t.GetProperty("agentId").GetString() == agentId);
        Assert.Equal(expectedAgentDeviceId, pinnedEntry.GetProperty("agentDeviceId").GetString());
        Assert.Equal(expectedAgentPublicKey, pinnedEntry.GetProperty("agentPublicKey").GetString());
        Assert.Equal(expectedAgentFingerprint, pinnedEntry.GetProperty("agentFingerprint").GetString());

        return (approvedGrantId, confirmCode);
    }

    private static async Task<string> WaitForConfirmCodeAsync(ManagedProcess pairProc, TimeSpan timeout)
    {
        var line = await pairProc.WaitForStderrMatchAsync(
            static l => l.Contains("Confirm Code", StringComparison.OrdinalIgnoreCase),
            timeout);

        var match = Regex.Match(line, @"\b(\d{6})\b");
        Assert.True(match.Success, $"Could not parse 6-digit confirm code from pair stderr line: {line}");
        return match.Groups[1].Value;
    }

    private async Task WaitForPendingCodeOnAgentAsync(string agentHome, string confirmCode, TimeSpan timeout)
    {
        await WaitUntilAsync(
            async () =>
            {
                var pending = await fixture.RunDotrackAsync(agentHome, ["mirror", "trust", "pending", "--output", "json"]);
                if (pending.ExitCode != ExitCodes.Success)
                {
                    return false;
                }

                using var doc = JsonDocument.Parse(pending.Stdout);
                foreach (var item in doc.RootElement.GetProperty("pending").EnumerateArray())
                {
                    if (item.GetProperty("confirmCode").GetString() == confirmCode)
                    {
                        return true;
                    }
                }

                return false;
            },
            timeout,
            $"Pending pairing code '{confirmCode}' did not appear on agent host within {timeout.TotalSeconds}s.");
    }

    private static async Task<string> ReadSharedFileTextAsync(string path)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 4096,
            useAsync: true);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync();
    }

    private static async Task AssertProcessExitedAsync(int pid, TimeSpan timeout, string? diagnostics = null)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                using var proc = Process.GetProcessById(pid);
                if (proc.HasExited)
                {
                    return;
                }
            }
            catch (ArgumentException)
            {
                return;
            }
            catch (InvalidOperationException)
            {
                return;
            }

            await Task.Delay(100).ConfigureAwait(false);
        }

        Assert.Fail($"Grandchild process {pid} was still running after online device revocation.\n{diagnostics}");
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> predicate, TimeSpan timeout, string failureMessage)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await predicate().ConfigureAwait(false))
            {
                return;
            }

            await Task.Delay(150).ConfigureAwait(false);
        }

        Assert.Fail(failureMessage);
    }
}
