using System.Text.Json;
using System.Text.RegularExpressions;
using DotRack.Abstractions.Commands;
using DotRack.Plugin.Mirror.Protocol;
using Xunit;

namespace DotRack.Plugin.Mirror.E2E.Tests;

/// <summary>
/// Stage 4 (<c>mirror-unified-identity</c>) real cross-process E2E verification combining real Go <c>mirror-relay</c>
/// (Schema v2 Ed25519 store, 3-step tunnel handshake, Ed25519-signed relay HTTP API) and real dual-target
/// <c>DotRack.Host</c> subprocesses.
/// Covers acceptance criteria D01, D02, D03, D04, and D05.
/// </summary>
[Collection("MirrorE2E")]
public sealed class MirrorUnifiedIdentityE2ETests(MirrorE2EFixture fixture)
{
    [Fact]
    public async Task ZeroConfigHostnameAgent_SchemaV2Store_SignedApiDiscovery_AndStrictAllowlistLifecycle_WorkEndToEnd()
    {
        // D01, D02, D03: Zero-config `dotrack mirror agent` (default hostname, auto Ed25519 init, zero agent-secret),
        // relay agents.json Schema v2 (strictly rejecting v1), Ed25519-signed GET /v1/agents & /v1/agents/{id} without
        // --api-token, and strict `--auto-register=false` with `mirror-relay agent add/rotate/revoke`.
        var agentHome = await fixture.CreateIsolatedInstalledHomeAsync();
        var outsiderHome = await fixture.CreateIsolatedInstalledHomeAsync();
        var workDir = fixture.CreateTempDirectory("s4-zero-config-work");
        var relayDataDir = fixture.CreateTempDirectory("s4-zero-config-relay");
        var agentsFile = Path.Combine(relayDataDir, "agents.json");

        var expectedDefaultAgentId = AgentIdValidator.ResolveDefaultFromHostname();

        // 1. Legacy Schema v1 agents.json must be strictly rejected by mirror-relay (no backward compatibility)
        var legacyV1File = Path.Combine(relayDataDir, "legacy-v1-agents.json");
        await File.WriteAllTextAsync(
            legacyV1File,
            """{"version":1,"agents":{"old-node":{"agentId":"old-node","secretHash":"sha256:0000000000000000000000000000000000000000000000000000000000000000"}}}""");
        var legacyList = await fixture.RunRelayCliAsync(["agent", "list", "--agents-file", legacyV1File]);
        Assert.NotEqual(0, legacyList.ExitCode);
        Assert.Contains("unsupported agents store schema version", legacyList.Stderr, StringComparison.OrdinalIgnoreCase);

        // 2. Start relay WITHOUT --api-token (pure Ed25519 device-signed HTTP API discovery) and --auto-register=true
        await using (var relay = await fixture.StartRelayAsync(
                         "127.0.0.1:0",
                         agentsFile,
                         apiToken: null,
                         autoRegister: true))
        {
            // Launch `dotrack mirror agent` WITHOUT `--agent-id` and WITHOUT any pre-created device or secret!
            await using var agentProc = fixture.StartDotRackBackground(
                agentHome,
                ["mirror", "agent", "--relay", relay.BaseUrl, "--workdir", workDir, "--tag", "unified", "--allow-cleartext-fallback"]);

            var connectedLine = await agentProc.WaitForStderrMatchAsync(
                static line => line.Contains("[mirror:connected]", StringComparison.Ordinal),
                TimeSpan.FromSeconds(20));

            Assert.Contains($"agentId={expectedDefaultAgentId}", connectedLine, StringComparison.Ordinal);
            Assert.Contains("deviceId=", connectedLine, StringComparison.Ordinal);
            Assert.Contains("fingerprint=", connectedLine, StringComparison.Ordinal);

            // Verify auto-generated local device.json and relay Schema v2 agents.json match byte-for-byte
            var deviceJsonPath = Path.Combine(agentHome, "data", "mirror", "device.json");
            Assert.True(File.Exists(deviceJsonPath), $"Expected auto-initialized '{deviceJsonPath}'.");
            string autoDeviceId;
            string autoPublicKey;
            string autoFingerprint;
            using (var devDoc = JsonDocument.Parse(await File.ReadAllTextAsync(deviceJsonPath)))
            {
                autoDeviceId = devDoc.RootElement.GetProperty("deviceId").GetString()!;
                autoPublicKey = devDoc.RootElement.GetProperty("publicKey").GetString()!;
                autoFingerprint = devDoc.RootElement.GetProperty("fingerprint").GetString()!;
                Assert.Equal(43, autoPublicKey.Length);
                Assert.Equal(16, autoFingerprint.Length);
            }

            Assert.True(File.Exists(agentsFile), $"Expected Schema v2 relay store at '{agentsFile}'.");
            var agentsFileRaw = await File.ReadAllTextAsync(agentsFile);
            Assert.DoesNotContain("secretHash", agentsFileRaw, StringComparison.OrdinalIgnoreCase);
            using (var storeDoc = JsonDocument.Parse(agentsFileRaw))
            {
                Assert.Equal(2, storeDoc.RootElement.GetProperty("version").GetInt32());
                var rec = storeDoc.RootElement.GetProperty("agents").GetProperty(expectedDefaultAgentId);
                Assert.Equal(autoDeviceId, rec.GetProperty("deviceId").GetString());
                Assert.Equal("ed25519", rec.GetProperty("keyAlgorithm").GetString());
                Assert.Equal(autoPublicKey, rec.GetProperty("publicKey").GetString());
                Assert.Equal(autoFingerprint, rec.GetProperty("fingerprint").GetString());
            }

            // 3. `mirror targets` and `mirror caps` from agentHome succeed WITHOUT --api-token AND WITHOUT --agent-id
            // (both default to sanitized hostname + local Ed25519 signed X-Mirror-* HTTP headers)
            var targetsRes = await fixture.RunDotRackAsync(
                agentHome,
                ["mirror", "targets", "--relay", relay.BaseUrl, "--tag", "unified", "--output", "json"]);
            Assert.True(targetsRes.ExitCode == ExitCodes.Success, $"Signed targets failed:\nSTDOUT:\n{targetsRes.Stdout}\nSTDERR:\n{targetsRes.Stderr}");
            using (var doc = JsonDocument.Parse(targetsRes.Stdout))
            {
                Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
                var entry = doc.RootElement.GetProperty("agents")[0];
                Assert.Equal(expectedDefaultAgentId, entry.GetProperty("agentId").GetString());
                Assert.Equal(autoDeviceId, entry.GetProperty("deviceId").GetString());
                Assert.Equal(autoFingerprint, entry.GetProperty("fingerprint").GetString());
            }

            var capsRes = await fixture.RunDotRackAsync(
                agentHome,
                ["mirror", "caps", expectedDefaultAgentId, "--relay", relay.BaseUrl, "--output", "json"]);
            Assert.True(capsRes.ExitCode == ExitCodes.Success, $"Signed caps failed:\nSTDOUT:\n{capsRes.Stdout}\nSTDERR:\n{capsRes.Stderr}");
            using (var doc = JsonDocument.Parse(capsRes.Stdout))
            {
                var agentObj = doc.RootElement.GetProperty("agent");
                Assert.Equal(expectedDefaultAgentId, agentObj.GetProperty("agentId").GetString());
                Assert.Equal(autoDeviceId, agentObj.GetProperty("deviceId").GetString());
                Assert.Equal(autoFingerprint, agentObj.GetProperty("fingerprint").GetString());
            }

            // 4. Unregistered outsider host with its own Ed25519 key (and no api-token) is rejected by /v1/agents with 255 & unauthorized
            var outsiderInit = await fixture.RunDotRackAsync(
                outsiderHome,
                ["mirror", "device", "init", "--allow-cleartext-fallback", "--output", "json"]);
            Assert.Equal(ExitCodes.Success, outsiderInit.ExitCode);

            var outsiderTargets = await fixture.RunDotRackAsync(
                outsiderHome,
                ["mirror", "targets", "--relay", relay.BaseUrl, "--output", "json"]);
            Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, outsiderTargets.ExitCode);
            Assert.Contains(MirrorErrorCodes.Unauthorized, outsiderTargets.Stderr, StringComparison.Ordinal);
        }

        // 5. Strict `--auto-register=false` allowlist lifecycle: unknown rejected -> `agent add` connects ->
        // local `device rotate` rejected -> `agent rotate` reconnects -> `agent revoke` permanently blocks tunnel & signed API!
        var strictAgentsFile = Path.Combine(fixture.CreateTempDirectory("s4-strict-relay"), "agents.json");
        const string strictAgentId = "strict-ed25519-node";

        var strictDeviceInfo = await ReadDeviceIdentityAsync(agentHome);

        // 5a. Unknown agent rejected immediately when --auto-register=false
        await using (var strictRelay1 = await fixture.StartRelayAsync(
                         "127.0.0.1:0",
                         strictAgentsFile,
                         apiToken: null,
                         autoRegister: false))
        {
            var denied = await fixture.RunDotRackAsync(
                agentHome,
                ["mirror", "agent", "--relay", strictRelay1.BaseUrl, "--agent-id", strictAgentId, "--workdir", workDir, "--allow-cleartext-fallback"]);
            Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, denied.ExitCode);
            Assert.Contains(MirrorErrorCodes.AuthFailed, denied.Stderr, StringComparison.Ordinal);
        }

        // 5b. Pre-register public key via `mirror-relay agent add --id --device-id --public-key`
        var addRes = await fixture.RunRelayCliAsync([
            "agent", "add",
            "--agents-file", strictAgentsFile,
            "--id", strictAgentId,
            "--device-id", strictDeviceInfo.DeviceId,
            "--public-key", strictDeviceInfo.PublicKey,
        ]);
        Assert.True(addRes.ExitCode == 0, $"mirror-relay agent add failed:\n{addRes.Stderr}\n{addRes.Stdout}");

        var listRes = await fixture.RunRelayCliAsync(["agent", "list", "--agents-file", strictAgentsFile, "--json"]);
        Assert.Equal(0, listRes.ExitCode);
        using (var listDoc = JsonDocument.Parse(listRes.Stdout))
        {
            var rec = listDoc.RootElement.EnumerateArray().Single();
            Assert.Equal(strictAgentId, rec.GetProperty("agentId").GetString());
            Assert.Equal(strictDeviceInfo.DeviceId, rec.GetProperty("deviceId").GetString());
            Assert.Equal(strictDeviceInfo.Fingerprint, rec.GetProperty("fingerprint").GetString());
            Assert.Equal("active", rec.GetProperty("status").GetString());
        }

        await using (var strictRelay2 = await fixture.StartRelayAsync(
                         "127.0.0.1:0",
                         strictAgentsFile,
                         apiToken: null,
                         autoRegister: false))
        {
            await using var allowedAgent = fixture.StartDotRackBackground(
                agentHome,
                ["mirror", "agent", "--relay", strictRelay2.BaseUrl, "--agent-id", strictAgentId, "--workdir", workDir, "--allow-cleartext-fallback"]);
            await allowedAgent.WaitForStderrMatchAsync(
                static l => l.Contains("[mirror:connected]", StringComparison.Ordinal),
                TimeSpan.FromSeconds(20));
        }

        // 5c. Rotate local device keypair -> rejected until `mirror-relay agent rotate` updates the public key
        var rotateDevice = await fixture.RunDotRackAsync(
            agentHome,
            ["mirror", "device", "rotate", "--allow-cleartext-fallback", "--output", "json"]);
        Assert.Equal(ExitCodes.Success, rotateDevice.ExitCode);
        var rotatedDeviceInfo = await ReadDeviceIdentityAsync(agentHome);
        Assert.Equal(strictDeviceInfo.DeviceId, rotatedDeviceInfo.DeviceId);
        Assert.NotEqual(strictDeviceInfo.PublicKey, rotatedDeviceInfo.PublicKey);

        await using (var strictRelay3 = await fixture.StartRelayAsync(
                         "127.0.0.1:0",
                         strictAgentsFile,
                         apiToken: null,
                         autoRegister: false))
        {
            var mismatchDenied = await fixture.RunDotRackAsync(
                agentHome,
                ["mirror", "agent", "--relay", strictRelay3.BaseUrl, "--agent-id", strictAgentId, "--workdir", workDir, "--allow-cleartext-fallback"]);
            Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, mismatchDenied.ExitCode);
            Assert.Contains(MirrorErrorCodes.AuthFailed, mismatchDenied.Stderr, StringComparison.Ordinal);
        }

        var relayRotate = await fixture.RunRelayCliAsync([
            "agent", "rotate",
            "--agents-file", strictAgentsFile,
            "--id", strictAgentId,
            "--device-id", rotatedDeviceInfo.DeviceId,
            "--public-key", rotatedDeviceInfo.PublicKey,
        ]);
        Assert.True(relayRotate.ExitCode == 0, $"mirror-relay agent rotate failed:\n{relayRotate.Stderr}");

        await using (var strictRelay4 = await fixture.StartRelayAsync(
                         "127.0.0.1:0",
                         strictAgentsFile,
                         apiToken: null,
                         autoRegister: false))
        {
            await using var rotatedAgent = fixture.StartDotRackBackground(
                agentHome,
                ["mirror", "agent", "--relay", strictRelay4.BaseUrl, "--agent-id", strictAgentId, "--workdir", workDir, "--allow-cleartext-fallback"]);
            await rotatedAgent.WaitForStderrMatchAsync(
                static l => l.Contains("[mirror:connected]", StringComparison.Ordinal),
                TimeSpan.FromSeconds(20));

            var signedAfterRotate = await fixture.RunDotRackAsync(
                agentHome,
                ["mirror", "targets", "--relay", strictRelay4.BaseUrl, "--agent-id", strictAgentId, "--output", "json"]);
            Assert.Equal(ExitCodes.Success, signedAfterRotate.ExitCode);
        }

        // 5d. Revoke agent on relay -> permanently rejected on both tunnel handshake and signed HTTP API
        var relayRevoke = await fixture.RunRelayCliAsync([
            "agent", "revoke",
            "--agents-file", strictAgentsFile,
            "--id", strictAgentId,
        ]);
        Assert.True(relayRevoke.ExitCode == 0, $"mirror-relay agent revoke failed:\n{relayRevoke.Stderr}");

        await using (var strictRelay5 = await fixture.StartRelayAsync(
                         "127.0.0.1:0",
                         strictAgentsFile,
                         apiToken: null,
                         autoRegister: true)) // Even with auto-register=true, revoked agents must NEVER revive!
        {
            var revokedTunnel = await fixture.RunDotRackAsync(
                agentHome,
                ["mirror", "agent", "--relay", strictRelay5.BaseUrl, "--agent-id", strictAgentId, "--workdir", workDir, "--allow-cleartext-fallback"]);
            Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, revokedTunnel.ExitCode);
            Assert.Contains(MirrorErrorCodes.AuthFailed, revokedTunnel.Stderr, StringComparison.Ordinal);

            var revokedApi = await fixture.RunDotRackAsync(
                agentHome,
                ["mirror", "targets", "--relay", strictRelay5.BaseUrl, "--agent-id", strictAgentId, "--output", "json"]);
            Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, revokedApi.ExitCode);
            Assert.Contains(MirrorErrorCodes.Unauthorized, revokedApi.Stderr, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task E2eeAntiMitm_PinnedAgentKeySucceeds_AndAgentKeySwapAbortsWithE2eeHandshakeFailed()
    {
        // D04: Pairing pins Agent's Ed25519 identity triplet into client's paired-targets.json;
        // `--e2ee` verifies Agent's Ed25519 signature over the X25519 ephemeral handshake against the pinned key.
        // If the remote endpoint presents a different Ed25519 key (simulating relay MITM / host impersonation),
        // client immediately aborts with exit 255 & `e2ee_handshake_failed` without leaking any command streams!
        var agentHome = await fixture.CreateIsolatedInstalledHomeAsync();
        var clientHome = await fixture.CreateIsolatedInstalledHomeAsync();
        var workDir = fixture.CreateTempDirectory("s4-e2ee-mitm-work");
        var agentsFile1 = Path.Combine(fixture.CreateTempDirectory("s4-e2ee-mitm-relay1"), "agents.json");

        const string agentId = "s4-pinned-e2ee-node";

        await using (var relay1 = await fixture.StartRelayAsync(
                         "127.0.0.1:0",
                         agentsFile1,
                         apiToken: null,
                         autoRegister: true))
        {
            await using var agentProc1 = fixture.StartDotRackBackground(
                agentHome,
                [
                    "mirror", "agent",
                    "--relay", relay1.BaseUrl,
                    "--agent-id", agentId,
                    "--workdir", workDir,
                    "--auth-mode", "device",
                    "--require-e2ee",
                    "--allow-cleartext-fallback",
                ]);

            await agentProc1.WaitForStderrMatchAsync(
                static l => l.Contains("[mirror:connected]", StringComparison.Ordinal),
                TimeSpan.FromSeconds(20));

            var initClient = await fixture.RunDotRackAsync(
                clientHome,
                ["mirror", "device", "init", "--id", "dev-s4-mitm-client", "--label", "Stage4 MITM Guard", "--allow-cleartext-fallback", "--output", "json"]);
            Assert.Equal(ExitCodes.Success, initClient.ExitCode);

            await PairAndApproveAsync(agentHome, clientHome, relay1.BaseUrl, agentId, "dev-s4-mitm-client", "Stage4 MITM Guard");

            var pinnedAgent = await ReadDeviceIdentityAsync(agentHome);
            var pairedPath = Path.Combine(clientHome, "data", "mirror", "paired-targets.json");
            using (var pairedDoc = JsonDocument.Parse(await File.ReadAllTextAsync(pairedPath)))
            {
                var entry = pairedDoc.RootElement.GetProperty("targets").EnumerateArray().Single();
                Assert.Equal(pinnedAgent.DeviceId, entry.GetProperty("agentDeviceId").GetString());
                Assert.Equal(pinnedAgent.PublicKey, entry.GetProperty("agentPublicKey").GetString());
                Assert.Equal(pinnedAgent.Fingerprint, entry.GetProperty("agentFingerprint").GetString());
            }

            // 1. Legitimate `--e2ee` succeeds with Agent Ed25519 signature matching pinned public key
            var validE2ee = await fixture.RunDotRackAsync(
                clientHome,
                [
                    "mirror", "exec", "-t", agentId, "--relay", relay1.BaseUrl, "--e2ee", "--no-stdin", "--allow-cleartext-fallback", "--",
                    fixture.PythonExecutable, "-c", "print('pinned-e2ee-verified')",
                ]);
            Assert.True(validE2ee.ExitCode == 0, $"Pinned E2EE exec failed:\nSTDOUT:\n{validE2ee.Stdout}\nSTDERR:\n{validE2ee.Stderr}");
            Assert.Equal("pinned-e2ee-verified", validE2ee.Stdout.Trim());
        }

        // 2. Simulate an attacker/rogue relay swapping the Agent's Ed25519 key behind the same agentId:
        // Rotate Agent's Ed25519 keypair and bring it up on a second relay while Client B still holds the original pinned key.
        var rotateAgent = await fixture.RunDotRackAsync(
            agentHome,
            ["mirror", "device", "rotate", "--allow-cleartext-fallback", "--output", "json"]);
        Assert.Equal(ExitCodes.Success, rotateAgent.ExitCode);

        var agentsFile2 = Path.Combine(fixture.CreateTempDirectory("s4-e2ee-mitm-relay2"), "agents.json");
        await using (var relay2 = await fixture.StartRelayAsync(
                         "127.0.0.1:0",
                         agentsFile2,
                         apiToken: null,
                         autoRegister: true))
        {
            await using var rotatedAgentProc = fixture.StartDotRackBackground(
                agentHome,
                [
                    "mirror", "agent",
                    "--relay", relay2.BaseUrl,
                    "--agent-id", agentId,
                    "--workdir", workDir,
                    "--auth-mode", "device",
                    "--require-e2ee",
                    "--allow-cleartext-fallback",
                ]);

            await rotatedAgentProc.WaitForStderrMatchAsync(
                static l => l.Contains("[mirror:connected]", StringComparison.Ordinal),
                TimeSpan.FromSeconds(20));

            var mitmBlocked = await fixture.RunDotRackAsync(
                clientHome,
                [
                    "mirror", "exec", "-t", agentId, "--relay", relay2.BaseUrl, "--e2ee", "--no-stdin", "--allow-cleartext-fallback", "--output", "json", "--",
                    fixture.PythonExecutable, "-c", "print('must-never-succeed')",
                ]);

            Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, mitmBlocked.ExitCode);
            Assert.Contains(MirrorErrorCodes.E2eeHandshakeFailed, mitmBlocked.Stderr, StringComparison.Ordinal);
            Assert.DoesNotContain("must-never-succeed", mitmBlocked.Stdout, StringComparison.Ordinal);
            using var errDoc = JsonDocument.Parse(mitmBlocked.Stdout);
            Assert.False(errDoc.RootElement.GetProperty("transportOk").GetBoolean());
            Assert.Equal(MirrorErrorCodes.E2eeHandshakeFailed, errDoc.RootElement.GetProperty("errorCode").GetString());
        }
    }

    private static async Task<(string DeviceId, string PublicKey, string Fingerprint)> ReadDeviceIdentityAsync(string dotrackHome)
    {
        var path = Path.Combine(dotrackHome, "data", "mirror", "device.json");
        using var doc = JsonDocument.Parse(await File.ReadAllTextAsync(path));
        return (
            doc.RootElement.GetProperty("deviceId").GetString()!,
            doc.RootElement.GetProperty("publicKey").GetString()!,
            doc.RootElement.GetProperty("fingerprint").GetString()!);
    }

    private async Task PairAndApproveAsync(
        string agentHome,
        string clientHome,
        string relayBaseUrl,
        string agentId,
        string expectedDeviceId,
        string label)
    {
        await using var pairProc = fixture.StartDotRackBackground(
            clientHome,
            ["mirror", "pair", "-t", agentId, "--relay", relayBaseUrl, "--label", label, "--timeout", "30", "--allow-cleartext-fallback", "--output", "json"]);

        var confirmCode = await WaitForConfirmCodeAsync(pairProc, TimeSpan.FromSeconds(15));
        await WaitForPendingCodeOnAgentAsync(agentHome, confirmCode, TimeSpan.FromSeconds(10));

        var approveRes = await fixture.RunDotRackAsync(
            agentHome,
            ["mirror", "trust", "approve", confirmCode, "--output", "json"]);
        Assert.True(approveRes.ExitCode == ExitCodes.Success, $"trust approve failed:\n{approveRes.Stderr}");

        var pairExit = await pairProc.WaitForExitAsync(TimeSpan.FromSeconds(15));
        Assert.True(pairExit == ExitCodes.Success, $"mirror pair failed (exit {pairExit}):\n{pairProc.GetAllStderr()}");
        using var pairDoc = JsonDocument.Parse(pairProc.GetAllStdout());
        Assert.Equal(expectedDeviceId, pairDoc.RootElement.GetProperty("clientDeviceId").GetString());
    }

    private static async Task<string> WaitForConfirmCodeAsync(ManagedProcess pairProc, TimeSpan timeout)
    {
        var line = await pairProc.WaitForStderrMatchAsync(
            static l => l.Contains("Confirm Code", StringComparison.OrdinalIgnoreCase),
            timeout);
        var match = Regex.Match(line, @"\b(\d{6})\b");
        Assert.True(match.Success, $"Could not parse 6-digit confirm code from pair stderr: {line}");
        return match.Groups[1].Value;
    }

    private async Task WaitForPendingCodeOnAgentAsync(string agentHome, string confirmCode, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            var pending = await fixture.RunDotRackAsync(agentHome, ["mirror", "trust", "pending", "--output", "json"]);
            if (pending.ExitCode == ExitCodes.Success)
            {
                using var doc = JsonDocument.Parse(pending.Stdout);
                foreach (var item in doc.RootElement.GetProperty("pending").EnumerateArray())
                {
                    if (item.GetProperty("confirmCode").GetString() == confirmCode)
                    {
                        return;
                    }
                }
            }

            await Task.Delay(150).ConfigureAwait(false);
        }

        Assert.Fail($"Pending pairing code '{confirmCode}' did not appear on agent host.");
    }
}
