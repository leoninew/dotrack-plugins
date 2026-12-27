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

        // Run agent with unified Ed25519 device auth
        var agentProc = fixture.StartDotrackBackground(
            agentHome,
            ["mirror", "up", "--relay", relay.BaseUrl, "--agent-id", agentId, "--workdir", workDir, "--allow-cleartext-fallback"]);

        try
        {
            var firstTokenLine = await agentProc.WaitForStderrMatchAsync(
                static line => line.Contains("dmj1_", StringComparison.Ordinal),
                TimeSpan.FromSeconds(20));
            var firstToken = MirrorE2EFixture.ExtractJoinToken(firstTokenLine);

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

            var grant1 = await JoinAndVerifyPinAsync(agentHome, device1Home, agentId, "dev-e2e-alpha", "Alpha Laptop", joinToken: firstToken);
            var grant2 = await JoinAndVerifyPinAsync(agentHome, device2Home, agentId, "dev-e2e-beta", "Beta Workstation");

            // Prime Device 2's cached grant token so both devices have active tokens
            var betaWarm = await fixture.RunDotrackAsync(
                device2Home,
                ["mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl, "--no-stdin", "--allow-cleartext-fallback", "--", fixture.PythonExecutable, "-c", "print('beta-ready')"]);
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
                    "mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl,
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
                ["mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl, "--no-stdin", "--allow-cleartext-fallback", "--", fixture.PythonExecutable, "-c", "print('nope')"]);
            Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, alphaRetry.ExitCode);
            Assert.Contains("device_revoked", alphaRetry.Stderr, StringComparison.Ordinal);

            // Device 2 must be completely unaffected by Device 1's revocation
            var betaStillWorks = await fixture.RunDotrackAsync(
                device2Home,
                ["mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl, "--no-stdin", "--allow-cleartext-fallback", "--", fixture.PythonExecutable, "-c", "print('beta-unaffected')"]);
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
                ["mirror", "up", "--no-join-code", "--relay", relay.BaseUrl, "--agent-id", agentId, "--workdir", workDir, "--allow-cleartext-fallback"]);

            await agentProc.WaitForStderrMatchAsync(
                static line => line.Contains("[mirror:connected]", StringComparison.Ordinal) &&
                               line.Contains("generation=2", StringComparison.Ordinal),
                TimeSpan.FromSeconds(20));

            var betaAfterOfflineRevoke = await fixture.RunDotrackAsync(
                device2Home,
                ["mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl, "--no-stdin", "--allow-cleartext-fallback", "--", fixture.PythonExecutable, "-c", "print('nope')"]);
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

    private async Task<string> JoinAndVerifyPinAsync(
        string agentHome,
        string clientHome,
        string agentId,
        string expectedDeviceId,
        string label,
        string? joinToken = null,
        bool forcePair = false)
    {
        using var joinDoc = joinToken is not null
            ? await fixture.JoinWithTokenAsync(clientHome, joinToken, label: label, noE2ee: true, forcePair: forcePair)
            : await fixture.IssueAndJoinAsync(agentHome, clientHome, agentId, label: label, noE2ee: true, forcePair: forcePair);

        Assert.True(joinDoc.RootElement.GetProperty("ok").GetBoolean());
        Assert.True(joinDoc.RootElement.GetProperty("paired").GetBoolean());
        Assert.Equal(expectedDeviceId, joinDoc.RootElement.GetProperty("clientDeviceId").GetString());
        var approvedGrantId = joinDoc.RootElement.GetProperty("grantId").GetString()!;

        // Pairing must return and pin the Agent's Ed25519 identity triplet
        var agentDeviceJson = await File.ReadAllTextAsync(Path.Combine(agentHome, "data", "mirror", "device.json"));
        using var agentDeviceDoc = JsonDocument.Parse(agentDeviceJson);
        var expectedAgentDeviceId = agentDeviceDoc.RootElement.GetProperty("deviceId").GetString()!;
        var expectedAgentPublicKey = agentDeviceDoc.RootElement.GetProperty("publicKey").GetString()!;
        var expectedAgentFingerprint = agentDeviceDoc.RootElement.GetProperty("fingerprint").GetString()!;

        Assert.Equal(expectedAgentFingerprint, joinDoc.RootElement.GetProperty("agentFingerprint").GetString());

        var pairedTargetsRaw = await File.ReadAllTextAsync(Path.Combine(clientHome, "data", "mirror", "paired-targets.json"));
        using var pairedTargetsDoc = JsonDocument.Parse(pairedTargetsRaw);
        var pinnedEntry = pairedTargetsDoc.RootElement.GetProperty("targets")
            .EnumerateArray()
            .Single(t => t.GetProperty("agentId").GetString() == agentId);
        Assert.Equal(expectedAgentDeviceId, pinnedEntry.GetProperty("agentDeviceId").GetString());
        Assert.Equal(expectedAgentPublicKey, pinnedEntry.GetProperty("agentPublicKey").GetString());
        Assert.Equal(expectedAgentFingerprint, pinnedEntry.GetProperty("agentFingerprint").GetString());

        return approvedGrantId;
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
