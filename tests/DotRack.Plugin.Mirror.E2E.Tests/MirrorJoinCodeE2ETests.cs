using System.Text.Json;
using System.Text.RegularExpressions;
using DotRack.Abstractions.Commands;
using DotRack.Plugin.Mirror.Protocol;
using Xunit;

namespace DotRack.Plugin.Mirror.E2E.Tests;

/// <summary>
/// Real cross-process E2E verification for zero-approval one-time join code onboarding (<c>mirror-join-code</c>):
/// 1. <c>dotrack mirror setup agent --start</c> automatically emits a single-use join code and copy-paste command;
/// 2. Client 1 runs <c>dotrack mirror setup client --join-code &lt;code&gt;</c> and completes zero-approval pairing,
///    public key pinning, end-to-end PING, and default E2EE remote execution without any <c>mirror trust approve</c>;
/// 3. Reusing the consumed single-use join code from Client 2 fails fast with <c>[mirror:join_code_invalid]</c> (exit 255);
/// 4. Running <c>dotrack mirror invite</c> on the agent host issues a fresh join code while the agent is online,
///    <c>invite --list</c> hides plaintext codes, Client 2 pairs automatically with the new code, and <c>invite --clear</c>
///    clears active join codes.
/// </summary>
[Collection("MirrorE2E")]
public sealed class MirrorJoinCodeE2ETests(MirrorE2EFixture fixture)
{
    [Fact]
    public async Task SetupAgentAutoJoinCode_AndMirrorInvite_ZeroApprovalPairingAndE2eeExec_WorkEndToEnd()
    {
        var agentHome = await fixture.CreateIsolatedInstalledHomeAsync();
        var client1Home = await fixture.CreateIsolatedInstalledHomeAsync();
        var client2Home = await fixture.CreateIsolatedInstalledHomeAsync();
        var workDir = fixture.CreateTempDirectory("joincode-work");
        var agentsFile = Path.Combine(fixture.CreateTempDirectory("joincode-relay"), "agents.json");

        const string agentId = "join-code-agent-01";
        await using var relay = await fixture.StartRelayAsync(
            "127.0.0.1:0",
            agentsFile,
            apiToken: "api_joincode_secret_token_01",
            autoRegister: true);

        // 1. Start `dotrack mirror setup agent --start` — automatically generates one-time join code and connects.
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
        var codeMatch = Regex.Match(joinCodeLine, @"One-time join code:\s*([A-Z2-9]{4}-[A-Z2-9]{4})");
        Assert.True(codeMatch.Success, $"Could not extract join code from stderr line: '{joinCodeLine}'");
        var initialJoinCode = codeMatch.Groups[1].Value;

        var connectedLine = await agentProc.WaitForStderrMatchAsync(
            static line => line.Contains("[mirror:connected]", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20));
        Assert.Contains($"agentId={agentId}", connectedLine, StringComparison.Ordinal);

        // 2. Client 1 runs `setup client --join-code <initialJoinCode>` — ZERO manual approval on agent!
        var client1Setup = await fixture.RunDotRackAsync(
            client1Home,
            [
                "mirror", "setup", "client",
                "-r", relay.BaseUrl,
                "-t", agentId,
                "--label", "JoinCodeClient1",
                "--join-code", initialJoinCode.ToLowerInvariant(),
                "--allow-cleartext-fallback",
                "--timeout", "30",
                "--output", "json",
            ]);
        Assert.True(
            client1Setup.ExitCode == ExitCodes.Success,
            $"Client 1 join-code setup failed (exit {client1Setup.ExitCode}):\nSTDOUT:\n{client1Setup.Stdout}\nSTDERR:\n{client1Setup.Stderr}");
        Assert.DoesNotContain(initialJoinCode, client1Setup.Stdout, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(initialJoinCode, client1Setup.Stderr, StringComparison.OrdinalIgnoreCase);

        string pinnedAgentFingerprint;
        using (var doc = JsonDocument.Parse(client1Setup.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("paired").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("alreadyPaired").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("defaultE2ee").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("pingOk").GetBoolean());
            pinnedAgentFingerprint = doc.RootElement.GetProperty("agentFingerprint").GetString()!;
            Assert.False(string.IsNullOrWhiteSpace(pinnedAgentFingerprint));
        }

        // Verify Client 1 can immediately run a zero-arg E2EE remote command.
        var exec1 = await fixture.RunDotRackAsync(
            client1Home,
            [
                "mirror", "exec", "--output", "json", "--",
                fixture.PythonExecutable, "-c", "import sys; print('JOIN_CODE_E2EE_OK'); sys.exit(7)",
            ]);
        Assert.Equal(7, exec1.ExitCode);
        using (var doc = JsonDocument.Parse(exec1.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("transportOk").GetBoolean());
            Assert.Equal(7, doc.RootElement.GetProperty("remoteExitCode").GetInt32());
            Assert.Contains("JOIN_CODE_E2EE_OK", doc.RootElement.GetProperty("stdout").GetString()!, StringComparison.Ordinal);
        }

        // 3. Client 2 attempting to reuse the already-consumed single-use join code fails fast with join_code_invalid (255).
        var client2Reuse = await fixture.RunDotRackAsync(
            client2Home,
            [
                "mirror", "setup", "client",
                "-r", relay.BaseUrl,
                "-t", agentId,
                "--label", "JoinCodeClient2",
                "--join-code", initialJoinCode,
                "--allow-cleartext-fallback",
                "--timeout", "20",
            ]);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, client2Reuse.ExitCode);
        Assert.Contains("[mirror:join_code_invalid]", client2Reuse.Stderr, StringComparison.Ordinal);

        // 4. Issue a fresh one-time join code via `dotrack mirror invite` while the agent is running in another process.
        var inviteRes = await fixture.RunDotRackAsync(
            agentHome,
            [
                "mirror", "invite",
                "--ttl", "180",
                "--uses", "1",
                "--label", "for-client-2",
                "--output", "json",
            ]);
        Assert.True(inviteRes.ExitCode == ExitCodes.Success, $"mirror invite failed:\nSTDOUT:\n{inviteRes.Stdout}\nSTDERR:\n{inviteRes.Stderr}");

        string freshJoinCode;
        using (var doc = JsonDocument.Parse(inviteRes.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("create", doc.RootElement.GetProperty("action").GetString());
            Assert.Equal(agentId, doc.RootElement.GetProperty("agentId").GetString());
            freshJoinCode = doc.RootElement.GetProperty("joinCode").GetString()!;
            Assert.Matches("^[A-Z2-9]{4}-[A-Z2-9]{4}$", freshJoinCode);
            Assert.Contains($"--join-code {freshJoinCode}", doc.RootElement.GetProperty("clientCommand").GetString()!, StringComparison.Ordinal);
        }

        // `mirror invite --list` reports metadata without exposing plaintext code.
        var listRes = await fixture.RunDotRackAsync(agentHome, ["mirror", "invite", "--list", "--output", "json"]);
        Assert.Equal(ExitCodes.Success, listRes.ExitCode);
        Assert.DoesNotContain(freshJoinCode, listRes.Stdout, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(freshJoinCode.Replace("-", string.Empty, StringComparison.Ordinal), listRes.Stdout, StringComparison.OrdinalIgnoreCase);
        using (var doc = JsonDocument.Parse(listRes.Stdout))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
        }

        // 5. Client 2 pairs automatically via stdin `--join-code -` using the fresh invite code and executes remotely.
        var client2Setup = await fixture.RunDotRackAsync(
            client2Home,
            [
                "mirror", "setup", "client",
                "-r", relay.BaseUrl,
                "-t", agentId,
                "--label", "JoinCodeClient2",
                "--join-code", "-",
                "--allow-cleartext-fallback",
                "--timeout", "30",
                "--output", "json",
            ],
            stdinBytes: System.Text.Encoding.UTF8.GetBytes(freshJoinCode + "\n"));
        Assert.True(
            client2Setup.ExitCode == ExitCodes.Success,
            $"Client 2 invite setup failed (exit {client2Setup.ExitCode}):\nSTDOUT:\n{client2Setup.Stdout}\nSTDERR:\n{client2Setup.Stderr}");
        using (var doc = JsonDocument.Parse(client2Setup.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("paired").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("pingOk").GetBoolean());
            Assert.Equal(pinnedAgentFingerprint, doc.RootElement.GetProperty("agentFingerprint").GetString());
        }

        var exec2 = await fixture.RunDotRackAsync(
            client2Home,
            ["mirror", "exec", "--", fixture.PythonExecutable, "-c", "print('CLIENT2_INVITE_OK')"]);
        Assert.Equal(ExitCodes.Success, exec2.ExitCode);
        Assert.Contains("CLIENT2_INVITE_OK", exec2.Stdout, StringComparison.Ordinal);

        // 6. Confirm `mirror invite --clear` succeeds cleanly.
        var invite2 = await fixture.RunDotRackAsync(agentHome, ["mirror", "invite", "--output", "json"]);
        Assert.Equal(ExitCodes.Success, invite2.ExitCode);
        var clearRes = await fixture.RunDotRackAsync(agentHome, ["mirror", "invite", "--clear", "--output", "json"]);
        Assert.Equal(ExitCodes.Success, clearRes.ExitCode);
        using (var doc = JsonDocument.Parse(clearRes.Stdout))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("cleared").GetInt32());
        }
    }
}
