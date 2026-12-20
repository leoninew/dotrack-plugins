using System.Text;
using System.Text.Json;
using Dotrack.Abstractions.Commands;
using Dotrack.Plugin.Mirror.Protocol;
using Xunit;

namespace Dotrack.Plugin.Mirror.E2E.Tests;

/// <summary>
/// Real cross-process E2E verification for zero-approval one-time join token onboarding (<c>mirror up</c> + <c>mirror join</c>):
/// 1. <c>dotrack mirror up --foreground</c> automatically emits a single-use self-contained <c>dmj1_...</c> join token;
/// 2. Client 1 runs <c>dotrack mirror join &lt;dmj1_...&gt;</c> and completes zero-approval pairing,
///    public key pinning, end-to-end PING, and default E2EE remote execution;
/// 3. Reusing the consumed single-use join token from Client 2 fails fast with <c>[mirror:join_code_invalid]</c> (exit 255);
/// 4. Running <c>dotrack mirror up</c> on the running agent host reuses the live tunnel to issue a fresh <c>dmj1_...</c>,
///    <c>up --list-codes</c> hides plaintext codes, Client 2 pairs via stdin <c>mirror join -</c>, and <c>up --clear-codes</c>
///    clears remaining active join codes.
/// </summary>
[Collection("MirrorE2E")]
public sealed class MirrorJoinCodeE2ETests(MirrorE2EFixture fixture)
{
    [Fact]
    public async Task MirrorUpAutoJoinToken_SmartReuseAndCodeManagement_ZeroApprovalPairingAndE2eeExec_WorkEndToEnd()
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

        // 1. Start `dotrack mirror up --foreground` — automatically generates one-time dmj1_ join token and connects.
        await using var agentProc = fixture.StartDotrackBackground(
            agentHome,
            [
                "mirror", "up", "--foreground",
                "-r", relay.BaseUrl,
                "-a", agentId,
                "--workdir", workDir,
                "--allow-cleartext-fallback",
            ]);

        var joinTokenLine = await agentProc.WaitForStderrMatchAsync(
            static line => line.Contains("dmj1_", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20));
        var initialJoinToken = MirrorE2EFixture.ExtractJoinToken(joinTokenLine);

        var connectedLine = await agentProc.WaitForStderrMatchAsync(
            static line => line.Contains("[mirror:connected]", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20));
        Assert.Contains($"agentId={agentId}", connectedLine, StringComparison.Ordinal);

        // 2. Client 1 runs `dotrack mirror join <initialJoinToken>` — ZERO manual approval on agent!
        var client1Join = await fixture.RunDotrackAsync(
            client1Home,
            [
                "mirror", "join", initialJoinToken,
                "--label", "JoinCodeClient1",
                "--allow-cleartext-fallback",
                "--timeout", "30",
                "--output", "json",
            ]);
        Assert.True(
            client1Join.ExitCode == ExitCodes.Success,
            $"Client 1 join failed (exit {client1Join.ExitCode}):\nSTDOUT:\n{client1Join.Stdout}\nSTDERR:\n{client1Join.Stderr}");
        Assert.DoesNotContain(initialJoinToken, client1Join.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(initialJoinToken, client1Join.Stderr, StringComparison.Ordinal);

        string pinnedAgentFingerprint;
        using (var doc = JsonDocument.Parse(client1Join.Stdout))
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
        var exec1 = await fixture.RunDotrackAsync(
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

        // 3. Client 2 attempting to reuse the already-consumed single-use join token fails fast with join_code_invalid (255).
        var client2Reuse = await fixture.RunDotrackAsync(
            client2Home,
            [
                "mirror", "join", initialJoinToken,
                "--label", "JoinCodeClient2",
                "--allow-cleartext-fallback",
                "--timeout", "20",
            ]);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, client2Reuse.ExitCode);
        Assert.Contains("[mirror:join_code_invalid]", client2Reuse.Stderr, StringComparison.Ordinal);

        // 4. Issue a fresh one-time join token via smart `dotrack mirror up` reuse while the agent is online.
        var statePath = Path.Combine(agentHome, "data", "mirror", "runtime-state.json");
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTimeOffset.UtcNow < deadline &&
               (!File.Exists(statePath) || !(await File.ReadAllTextAsync(statePath)).Contains("\"connected\"", StringComparison.Ordinal)))
        {
            await Task.Delay(100);
        }

        var reuseUp = await fixture.RunDotrackAsync(
            agentHome,
            [
                "mirror", "up",
                "--join-code-ttl", "180",
                "--join-code-uses", "1",
                "--output", "json",
            ]);
        Assert.True(reuseUp.ExitCode == ExitCodes.Success, $"mirror up reuse failed:\nSTDOUT:\n{reuseUp.Stdout}\nSTDERR:\n{reuseUp.Stderr}");

        string freshJoinCode;
        string freshJoinToken;
        using (var doc = JsonDocument.Parse(reuseUp.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("alreadyRunning").GetBoolean());
            Assert.Equal(agentId, doc.RootElement.GetProperty("agentId").GetString());
            freshJoinCode = doc.RootElement.GetProperty("joinCode").GetString()!;
            freshJoinToken = doc.RootElement.GetProperty("joinToken").GetString()!;
            Assert.Matches("^[A-Z2-9]{4}-[A-Z2-9]{4}$", freshJoinCode);
            Assert.StartsWith("dmj1_", freshJoinToken, StringComparison.Ordinal);
            Assert.Contains($"dotrack mirror join {freshJoinToken}", doc.RootElement.GetProperty("joinCommand").GetString()!, StringComparison.Ordinal);
        }

        // `mirror up --list-codes` reports metadata without exposing plaintext code.
        var listRes = await fixture.RunDotrackAsync(agentHome, ["mirror", "up", "--list-codes", "--output", "json"]);
        Assert.Equal(ExitCodes.Success, listRes.ExitCode);
        Assert.DoesNotContain(freshJoinCode, listRes.Stdout, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(freshJoinCode.Replace("-", string.Empty, StringComparison.Ordinal), listRes.Stdout, StringComparison.OrdinalIgnoreCase);
        using (var doc = JsonDocument.Parse(listRes.Stdout))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("list-codes", doc.RootElement.GetProperty("action").GetString());
            Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
        }

        // 5. Client 2 pairs automatically via stdin `mirror join -` using the fresh join token and executes remotely.
        var client2Join = await fixture.RunDotrackAsync(
            client2Home,
            [
                "mirror", "join", "-",
                "--label", "JoinCodeClient2",
                "--allow-cleartext-fallback",
                "--timeout", "30",
                "--output", "json",
            ],
            stdinBytes: Encoding.UTF8.GetBytes(freshJoinToken + "\n"));
        Assert.True(
            client2Join.ExitCode == ExitCodes.Success,
            $"Client 2 stdin join failed (exit {client2Join.ExitCode}):\nSTDOUT:\n{client2Join.Stdout}\nSTDERR:\n{client2Join.Stderr}");
        using (var doc = JsonDocument.Parse(client2Join.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("paired").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("pingOk").GetBoolean());
            Assert.Equal(pinnedAgentFingerprint, doc.RootElement.GetProperty("agentFingerprint").GetString());
        }

        var exec2 = await fixture.RunDotrackAsync(
            client2Home,
            ["mirror", "exec", "--", fixture.PythonExecutable, "-c", "print('CLIENT2_JOIN_OK')"]);
        Assert.Equal(ExitCodes.Success, exec2.ExitCode);
        Assert.Contains("CLIENT2_JOIN_OK", exec2.Stdout, StringComparison.Ordinal);

        // 6. Confirm `mirror up --clear-codes` clears active codes cleanly.
        var reuseUp2 = await fixture.RunDotrackAsync(agentHome, ["mirror", "up", "--output", "json"]);
        Assert.Equal(ExitCodes.Success, reuseUp2.ExitCode);
        var clearRes = await fixture.RunDotrackAsync(agentHome, ["mirror", "up", "--clear-codes", "--output", "json"]);
        Assert.Equal(ExitCodes.Success, clearRes.ExitCode);
        using (var doc = JsonDocument.Parse(clearRes.Stdout))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("clear-codes", doc.RootElement.GetProperty("action").GetString());
            Assert.Equal(1, doc.RootElement.GetProperty("clearedCount").GetInt32());
        }
    }
}
