using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DotRack.Abstractions.Commands;
using DotRack.Plugin.Mirror.Protocol;
using Xunit;

namespace DotRack.Plugin.Mirror.E2E.Tests;

/// <summary>
/// Real cross-process E2E verification for the one-line onboarding workflow:
/// <c>dotrack mirror setup agent</c> -> zero-arg <c>dotrack mirror agent</c> ->
/// <c>dotrack mirror setup client</c> (auto-pair, pin, PING) -> zero-arg <c>dotrack mirror exec -- &lt;cmd&gt;</c>
/// (with default anti-MITM <c>--e2ee</c>), plus <c>--no-e2ee</c> override and <c>init</c> alias.
/// Covers acceptance criteria O03 and O04.
/// </summary>
[Collection("MirrorE2E")]
public sealed class MirrorOneLineOnboardingE2ETests(MirrorE2EFixture fixture)
{
    [Fact]
    public async Task OneLineSetupAgentAndClient_ZeroArgAgentAndExecWithDefaultE2ee_WorkEndToEnd()
    {
        var agentHome = await fixture.CreateIsolatedInstalledHomeAsync();
        var clientHome = await fixture.CreateIsolatedInstalledHomeAsync();
        var workDir = fixture.CreateTempDirectory("onboarding-work");
        var agentsFile = Path.Combine(fixture.CreateTempDirectory("onboarding-relay"), "agents.json");

        var expectedDefaultAgentId = AgentIdValidator.ResolveDefaultFromHostname();
        const string relayApiToken = "api_onboarding_secret_token_99887766";

        await using var relay = await fixture.StartRelayAsync(
            "127.0.0.1:0",
            agentsFile,
            apiToken: relayApiToken,
            autoRegister: true);

        // 1. One-line agent setup (no -a flag -> defaults to sanitized hostname; persists profile defaults & probes /healthz)
        var setupAgent = await fixture.RunDotRackAsync(
            agentHome,
            [
                "mirror", "setup", "agent",
                "-r", relay.BaseUrl,
                "--workdir", workDir,
                "--tag", "desktop,onboarding",
                "--expose", fixture.PythonExecutable,
                "--require-e2ee",
                "--allow-cleartext-fallback",
                "--output", "json",
            ]);
        Assert.True(setupAgent.ExitCode == ExitCodes.Success, $"setup agent failed:\nSTDOUT:\n{setupAgent.Stdout}\nSTDERR:\n{setupAgent.Stderr}");

        string agentDeviceId;
        string agentPublicKey;
        string agentFingerprint;
        using (var doc = JsonDocument.Parse(setupAgent.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("agent", doc.RootElement.GetProperty("role").GetString());
            Assert.Equal(expectedDefaultAgentId, doc.RootElement.GetProperty("agentId").GetString());
            Assert.True(doc.RootElement.GetProperty("relayReachable").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("requireE2ee").GetBoolean());
            Assert.Contains("dotrack mirror setup client", doc.RootElement.GetProperty("nextClientCommand").GetString()!, StringComparison.Ordinal);
            agentDeviceId = doc.RootElement.GetProperty("deviceId").GetString()!;
            agentPublicKey = doc.RootElement.GetProperty("publicKey").GetString()!;
            agentFingerprint = doc.RootElement.GetProperty("fingerprint").GetString()!;
        }

        // Verify persisted agent profile JSON exists and contains zero secrets
        var agentProfilePath = Path.Combine(agentHome, "data", "mirror", "profiles", "default.json");
        Assert.True(File.Exists(agentProfilePath), $"Expected agent profile JSON at '{agentProfilePath}'.");
        var agentProfileRaw = await File.ReadAllTextAsync(agentProfilePath);
        Assert.Contains(relay.BaseUrl, agentProfileRaw, StringComparison.Ordinal);
        Assert.DoesNotContain("privateKey", agentProfileRaw, StringComparison.OrdinalIgnoreCase);

        // 2. Start `dotrack mirror agent` with ZERO arguments (inherits relayUrl, agentId, workDir, tags, expose, requireE2ee, allowCleartextFallback!)
        await using var agentProc = fixture.StartDotRackBackground(agentHome, ["mirror", "agent"]);
        var connectedLine = await agentProc.WaitForStderrMatchAsync(
            static line => line.Contains("[mirror:connected]", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20));
        Assert.Contains($"agentId={expectedDefaultAgentId}", connectedLine, StringComparison.Ordinal);

        // 3. One-line client setup via `init` alias (persists profile, stores API token in ISecretStore, pairs & pins Agent key, runs end-to-end PING)
        await using (var setupClientProc = fixture.StartDotRackBackground(
                         clientHome,
                         [
                             "mirror", "init", "client",
                             "-r", relay.BaseUrl,
                             "-t", expectedDefaultAgentId,
                             "--label", "OneLineController",
                             "--allow-cleartext-fallback",
                             "--timeout", "30",
                             "--output", "json",
                         ]))
        {
            var confirmCode = await WaitForConfirmCodeAsync(setupClientProc, TimeSpan.FromSeconds(15));
            await WaitForPendingCodeOnAgentAsync(agentHome, confirmCode, TimeSpan.FromSeconds(10));

            var approveRes = await fixture.RunDotRackAsync(
                agentHome,
                ["mirror", "trust", "approve", confirmCode, "--output", "json"]);
            Assert.True(approveRes.ExitCode == ExitCodes.Success, $"trust approve failed:\n{approveRes.Stderr}");

            var clientExit = await setupClientProc.WaitForExitAsync(TimeSpan.FromSeconds(20));
            Assert.True(
                clientExit == ExitCodes.Success,
                $"setup client failed (exit {clientExit}):\nSTDOUT:\n{setupClientProc.GetAllStdout()}\nSTDERR:\n{setupClientProc.GetAllStderr()}");

            using var doc = JsonDocument.Parse(setupClientProc.GetAllStdout());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("client", doc.RootElement.GetProperty("role").GetString());
            Assert.Equal(expectedDefaultAgentId, doc.RootElement.GetProperty("defaultTarget").GetString());
            Assert.True(doc.RootElement.GetProperty("defaultE2ee").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("paired").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("alreadyPaired").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("pingOk").GetBoolean());
            Assert.Equal(agentDeviceId, doc.RootElement.GetProperty("agentDeviceId").GetString());
            Assert.Equal(agentPublicKey, doc.RootElement.GetProperty("agentPublicKey").GetString());
            Assert.Equal(agentFingerprint, doc.RootElement.GetProperty("agentFingerprint").GetString());
        }

        // 4. Re-running `dotrack mirror setup client` with --api-token-stdin and ZERO -r/-t is idempotent (alreadyPaired=true, token never written to profile JSON!)
        var idempotentClient = await fixture.RunDotRackAsync(
            clientHome,
            ["mirror", "setup", "client", "--api-token-stdin", "--output", "json"],
            stdinBytes: Encoding.UTF8.GetBytes(relayApiToken + "\n"));
        Assert.True(idempotentClient.ExitCode == ExitCodes.Success, $"Idempotent setup client failed:\n{idempotentClient.Stderr}\n{idempotentClient.Stdout}");
        using (var doc = JsonDocument.Parse(idempotentClient.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("paired").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("alreadyPaired").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("pingOk").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("apiTokenStored").GetBoolean());
        }

        var clientProfilePath = Path.Combine(clientHome, "data", "mirror", "profiles", "default.json");
        var clientProfileRaw = await File.ReadAllTextAsync(clientProfilePath);
        Assert.DoesNotContain(relayApiToken, clientProfileRaw, StringComparison.Ordinal);

        // 5. ZERO-ARGUMENT `dotrack mirror exec -- <cmd>` works out of the box and automatically uses anti-MITM E2EE
        // (proving defaultE2ee=true satisfies Agent's --require-e2ee without passing -r, -t, --e2ee, or --allow-cleartext-fallback!)
        var zeroArgExec = await fixture.RunDotRackAsync(
            clientHome,
            [
                "mirror", "exec", "--no-stdin", "--",
                fixture.PythonExecutable, "-c", "import os; print('ONE-LINE-OK|' + os.path.basename(os.getcwd()))",
            ]);
        Assert.True(zeroArgExec.ExitCode == 0, $"Zero-arg exec failed:\nSTDOUT:\n{zeroArgExec.Stdout}\nSTDERR:\n{zeroArgExec.Stderr}");
        Assert.Equal($"ONE-LINE-OK|{Path.GetFileName(workDir)}", zeroArgExec.Stdout.Trim());

        // 6. Explicit `--no-e2ee` overrides profile `defaultE2ee=true` and is rejected by Agent's `--require-e2ee`
        var plainOverride = await fixture.RunDotRackAsync(
            clientHome,
            ["mirror", "exec", "--no-e2ee", "--no-stdin", "--", fixture.PythonExecutable, "-c", "print('plain')"]);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, plainOverride.ExitCode);
        Assert.Contains(MirrorErrorCodes.E2eeRequired, plainOverride.Stderr, StringComparison.Ordinal);

        // 7. Zero-argument `mirror targets` on both client (via stored relay-api-token) and agent (via Ed25519 signed headers)
        var clientTargets = await fixture.RunDotRackAsync(clientHome, ["mirror", "targets", "--output", "json"]);
        Assert.True(clientTargets.ExitCode == ExitCodes.Success, $"Client zero-arg targets failed:\n{clientTargets.Stderr}");
        using (var doc = JsonDocument.Parse(clientTargets.Stdout))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
            var agentEntry = doc.RootElement.GetProperty("agents")[0];
            Assert.Equal(expectedDefaultAgentId, agentEntry.GetProperty("agentId").GetString());
            Assert.True(agentEntry.GetProperty("capabilities").GetProperty("requireE2EE").GetBoolean());
        }

        var agentTargets = await fixture.RunDotRackAsync(agentHome, ["mirror", "targets", "--output", "json"]);
        Assert.True(agentTargets.ExitCode == ExitCodes.Success, $"Agent zero-arg signed targets failed:\n{agentTargets.Stderr}");
        using (var doc = JsonDocument.Parse(agentTargets.Stdout))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
        }
    }

    private static async Task<string> WaitForConfirmCodeAsync(ManagedProcess proc, TimeSpan timeout)
    {
        var line = await proc.WaitForStderrMatchAsync(
            static l => l.Contains("Confirm Code", StringComparison.OrdinalIgnoreCase),
            timeout);
        var match = Regex.Match(line, @"\b(\d{6})\b");
        Assert.True(match.Success, $"Could not parse 6-digit confirm code from stderr: {line}");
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
