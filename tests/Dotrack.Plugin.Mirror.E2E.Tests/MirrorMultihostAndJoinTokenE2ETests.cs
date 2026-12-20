using System.Text.Json;
using System.Text.RegularExpressions;
using Dotrack.Abstractions.Commands;
using Xunit;

namespace Dotrack.Plugin.Mirror.E2E.Tests;

/// <summary>
/// Real cross-process E2E verification for Phase 2 (<c>20261220-mirror-multihost-and-join-token</c>):
/// 1. Two independent Go relay instances + two agents launched via <c>dotrack mirror up</c> (with <c>--events-json</c>);
/// 2. Smart anti-hijack reuse when <c>dotrack mirror up</c> is invoked on an already-running agent;
/// 3. Single client with stale legacy host <c>mirror:relayUrl</c> pairs with both agents via <c>dotrack mirror join &lt;dmj1_...&gt; --as &lt;alias&gt;</c>;
/// 4. Multi-host management (<c>hosts --probe</c>, <c>use</c>, <c>hosts rename</c>) and automatic per-host relay routing for <c>exec</c> &amp; <c>cp</c>;
/// 5. UI-ready runtime observability (<c>runtime-state.json</c> with zero secrets, <c>--events-json</c>, <c>status</c>)
///    and bidirectional disconnect (<c>disconnect --stream</c>, <c>disconnect --agent</c>, <c>disconnect --host</c>).
/// </summary>
[Collection("MirrorE2E")]
public sealed class MirrorMultihostAndJoinTokenE2ETests(MirrorE2EFixture fixture)
{
    private static readonly Regex JoinTokenRegex = new(@"dmj1_[A-Za-z0-9_-]+", RegexOptions.Compiled);

    [Fact]
    public async Task OneClientTwoAgentsAcrossTwoRelays_UpJoinHostsRoutingAndControlPlaneDisconnect_WorkEndToEnd()
    {
        var agent1Home = await fixture.CreateIsolatedInstalledHomeAsync();
        var agent2Home = await fixture.CreateIsolatedInstalledHomeAsync();
        var clientHome = await fixture.CreateIsolatedInstalledHomeAsync();

        var agent1WorkDir = fixture.CreateTempDirectory("mh-agent1-work");
        var agent2WorkDir = fixture.CreateTempDirectory("mh-agent2-work");
        var clientWorkDir = fixture.CreateTempDirectory("mh-client-work");

        var relay1AgentsFile = Path.Combine(fixture.CreateTempDirectory("mh-relay1"), "agents.json");
        var relay2AgentsFile = Path.Combine(fixture.CreateTempDirectory("mh-relay2"), "agents.json");

        await using var relay1 = await fixture.StartRelayAsync(
            "127.0.0.1:0",
            relay1AgentsFile,
            apiToken: "api_mh_relay1_token",
            autoRegister: true);
        await using var relay2 = await fixture.StartRelayAsync(
            "127.0.0.1:0",
            relay2AgentsFile,
            apiToken: "api_mh_relay2_token",
            autoRegister: true);

        // Seed a bogus legacy host config value on the client to prove Phase 2 precedence
        // (Target Host / Plugin Profile > Host IConfiguration) eliminates config_shadowed.
        var seedBogus = await fixture.RunDotrackAsync(
            clientHome,
            ["config", "set", "mirror:relayUrl", "http://127.0.0.1:9"]);
        Assert.Equal(ExitCodes.Success, seedBogus.ExitCode);

        // 1. Launch Agent 1 (win-node on Relay 1) in foreground with --events-json, and Agent 2 (linux-node on Relay 2).
        await using var agent1Proc = fixture.StartDotrackBackground(
            agent1Home,
            [
                "mirror", "up", "--foreground",
                "-r", relay1.BaseUrl,
                "-a", "win-node",
                "--workdir", agent1WorkDir,
                "--allow-cleartext-fallback",
                "--events-json",
            ]);

        var token1Line = await agent1Proc.WaitForStderrMatchAsync(
            static line => line.Contains("dmj1_", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20));
        var token1 = ExtractJoinToken(token1Line);

        var agent1ConnectedEvent = await agent1Proc.WaitForStderrMatchAsync(
            static line => line.TrimStart().StartsWith('{') && line.Contains("\"tunnel_connected\"", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20));
        using (var evtDoc = JsonDocument.Parse(agent1ConnectedEvent.Trim()))
        {
            Assert.Equal(1, evtDoc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("tunnel_connected", evtDoc.RootElement.GetProperty("event").GetString());
            Assert.Equal("win-node", evtDoc.RootElement.GetProperty("agentId").GetString());
        }

        await using var agent2Proc = fixture.StartDotrackBackground(
            agent2Home,
            [
                "mirror", "up", "--foreground",
                "-r", relay2.BaseUrl,
                "-a", "linux-node",
                "--workdir", agent2WorkDir,
                "--allow-cleartext-fallback",
            ]);

        var token2Line = await agent2Proc.WaitForStderrMatchAsync(
            static line => line.Contains("dmj1_", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20));
        var token2 = ExtractJoinToken(token2Line);

        await agent2Proc.WaitForStderrMatchAsync(
            static line => line.Contains("[mirror:connected]", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20));

        // 2. Smart reuse: running `mirror up --output json` on Agent 1's home reuses the active tunnel
        //    and emits a fresh dmj1_ token without hijacking or bumping generation.
        var agent1StatePath = Path.Combine(agent1Home, "data", "mirror", "runtime-state.json");
        await WaitForFileConditionAsync(
            agent1StatePath,
            static content => content.Contains("\"connected\"", StringComparison.Ordinal),
            TimeSpan.FromSeconds(10));

        var reuseRes = await fixture.RunDotrackAsync(
            agent1Home,
            ["mirror", "up", "--output", "json"]);
        Assert.True(
            reuseRes.ExitCode == ExitCodes.Success,
            $"Smart mirror up reuse failed:\nSTDOUT:\n{reuseRes.Stdout}\nSTDERR:\n{reuseRes.Stderr}");

        string reusedToken1;
        using (var doc = JsonDocument.Parse(reuseRes.Stdout))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("alreadyRunning").GetBoolean());
            Assert.Equal("win-node", doc.RootElement.GetProperty("agentId").GetString());
            Assert.Equal(1, doc.RootElement.GetProperty("generation").GetInt64());
            reusedToken1 = doc.RootElement.GetProperty("joinToken").GetString()!;
            Assert.StartsWith("dmj1_", reusedToken1, StringComparison.Ordinal);
            Assert.NotEqual(token1, reusedToken1);
        }

        // 3. Client joins BOTH agents across TWO relays using single-command `mirror join <dmj1_...> --as <alias>`.
        var join1 = await fixture.RunDotrackAsync(
            clientHome,
            [
                "mirror", "join", reusedToken1,
                "--as", "win",
                "--tag", "desktop",
                "--allow-cleartext-fallback",
                "--timeout", "30",
                "--output", "json",
            ]);
        Assert.True(
            join1.ExitCode == ExitCodes.Success,
            $"join win failed (exit {join1.ExitCode}):\nSTDOUT:\n{join1.Stdout}\nSTDERR:\n{join1.Stderr}");
        Assert.DoesNotContain("config_shadowed", join1.Stderr, StringComparison.Ordinal);
        using (var doc = JsonDocument.Parse(join1.Stdout))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("paired").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("pingOk").GetBoolean());
            Assert.Equal("win", doc.RootElement.GetProperty("alias").GetString());
            Assert.Equal("win-node", doc.RootElement.GetProperty("agentId").GetString());
            Assert.Equal(relay1.BaseUrl, doc.RootElement.GetProperty("relayUrl").GetString());
        }

        var join2 = await fixture.RunDotrackAsync(
            clientHome,
            [
                "mirror", "join", token2,
                "--as", "linux",
                "--tag", "build",
                "--allow-cleartext-fallback",
                "--timeout", "30",
                "--output", "json",
            ]);
        Assert.True(
            join2.ExitCode == ExitCodes.Success,
            $"join linux failed (exit {join2.ExitCode}):\nSTDOUT:\n{join2.Stdout}\nSTDERR:\n{join2.Stderr}");
        using (var doc = JsonDocument.Parse(join2.Stdout))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("paired").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("pingOk").GetBoolean());
            Assert.Equal("linux", doc.RootElement.GetProperty("alias").GetString());
            Assert.Equal("linux-node", doc.RootElement.GetProperty("agentId").GetString());
            Assert.Equal(relay2.BaseUrl, doc.RootElement.GetProperty("relayUrl").GetString());
        }

        // 4. `mirror hosts --probe --output json` probes BOTH hosts concurrently across BOTH relays.
        var hostsProbe = await fixture.RunDotrackAsync(
            clientHome,
            ["mirror", "hosts", "--probe", "--timeout", "10", "--output", "json"]);
        Assert.True(
            hostsProbe.ExitCode == ExitCodes.Success,
            $"hosts --probe failed:\nSTDOUT:\n{hostsProbe.Stdout}\nSTDERR:\n{hostsProbe.Stderr}");
        using (var doc = JsonDocument.Parse(hostsProbe.Stdout))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.True(doc.RootElement.GetProperty("probed").GetBoolean());
            Assert.Equal(2, doc.RootElement.GetProperty("count").GetInt32());
            var hosts = doc.RootElement.GetProperty("hosts").EnumerateArray().ToArray();
            var winHost = hosts.Single(h => h.GetProperty("alias").GetString() == "win");
            var linuxHost = hosts.Single(h => h.GetProperty("alias").GetString() == "linux");
            Assert.True(winHost.GetProperty("online").GetBoolean());
            Assert.False(winHost.GetProperty("isDefault").GetBoolean());
            Assert.True(linuxHost.GetProperty("online").GetBoolean());
            Assert.True(linuxHost.GetProperty("isDefault").GetBoolean());
        }

        // 5. Multi-host automatic relay routing (ZERO -r flag!):
        //    - Default exec hits linux (Relay 2)
        //    - `-t win` exec hits win (Relay 1)
        //    - `cp <local> win:from-client.txt` hits win (Relay 1)
        var execDefault = await fixture.RunDotrackAsync(
            clientHome,
            ["mirror", "exec", "--", fixture.PythonExecutable, "-c", "import os; print('CWD=' + os.getcwd())"]);
        Assert.Equal(ExitCodes.Success, execDefault.ExitCode);
        Assert.Contains(Path.GetFileName(agent2WorkDir), execDefault.Stdout, StringComparison.OrdinalIgnoreCase);

        var execWin = await fixture.RunDotrackAsync(
            clientHome,
            ["mirror", "exec", "-t", "win", "--", fixture.PythonExecutable, "-c", "import os; print('CWD=' + os.getcwd())"]);
        Assert.Equal(ExitCodes.Success, execWin.ExitCode);
        Assert.Contains(Path.GetFileName(agent1WorkDir), execWin.Stdout, StringComparison.OrdinalIgnoreCase);

        var localUploadFile = Path.Combine(clientWorkDir, "hello-win.txt");
        await File.WriteAllTextAsync(localUploadFile, "MULTIHOST_CP_PAYLOAD_OK");
        var cpUpload = await fixture.RunDotrackAsync(
            clientHome,
            ["mirror", "cp", localUploadFile, "win:from-client.txt", "--no-progress", "--output", "json"]);
        Assert.True(
            cpUpload.ExitCode == ExitCodes.Success,
            $"cp win:from-client.txt failed:\nSTDOUT:\n{cpUpload.Stdout}\nSTDERR:\n{cpUpload.Stderr}");
        Assert.Equal("MULTIHOST_CP_PAYLOAD_OK", await File.ReadAllTextAsync(Path.Combine(agent1WorkDir, "from-client.txt")));

        // 6. `mirror use win` switches default target + relay, and `hosts rename win win-prod` works.
        var useWin = await fixture.RunDotrackAsync(clientHome, ["mirror", "use", "win", "--output", "json"]);
        Assert.Equal(ExitCodes.Success, useWin.ExitCode);
        using (var doc = JsonDocument.Parse(useWin.Stdout))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("win-node", doc.RootElement.GetProperty("defaultTarget").GetString());
            Assert.Equal(relay1.BaseUrl, doc.RootElement.GetProperty("relayUrl").GetString());
        }

        var execAfterUse = await fixture.RunDotrackAsync(
            clientHome,
            ["mirror", "exec", "--", fixture.PythonExecutable, "-c", "import os; print('CWD=' + os.getcwd())"]);
        Assert.Equal(ExitCodes.Success, execAfterUse.ExitCode);
        Assert.Contains(Path.GetFileName(agent1WorkDir), execAfterUse.Stdout, StringComparison.OrdinalIgnoreCase);

        var renameRes = await fixture.RunDotrackAsync(
            clientHome,
            ["mirror", "hosts", "rename", "win", "win-prod", "--output", "json"]);
        Assert.Equal(ExitCodes.Success, renameRes.ExitCode);
        var execRenamed = await fixture.RunDotrackAsync(
            clientHome,
            ["mirror", "exec", "-t", "win-prod", "--", fixture.PythonExecutable, "-c", "print('RENAMED_ALIAS_OK')"]);
        Assert.Equal(ExitCodes.Success, execRenamed.ExitCode);
        Assert.Contains("RENAMED_ALIAS_OK", execRenamed.Stdout, StringComparison.Ordinal);

        // 7. Visualization status + runtime-state.json active session + bidirectional disconnect:
        var statusRes = await fixture.RunDotrackAsync(agent1Home, ["mirror", "status", "--output", "json"]);
        Assert.Equal(ExitCodes.Success, statusRes.ExitCode);
        using (var doc = JsonDocument.Parse(statusRes.Stdout))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.True(doc.RootElement.GetProperty("agent").GetProperty("isAlive").GetBoolean());
            Assert.Equal("win-node", doc.RootElement.GetProperty("agent").GetProperty("agentId").GetString());
        }

        // Start a long-running remote command on Agent 1 and abort ONLY that single stream via `disconnect --stream`.
        await using var longExec = fixture.StartDotrackBackground(
            clientHome,
            [
                "mirror", "exec", "-t", "win-prod", "--",
                fixture.PythonExecutable, "-c", "import sys, time; print('LONG_RUNNING_STARTED', file=sys.stderr, flush=True); time.sleep(30)",
            ]);

        await longExec.WaitForStderrMatchAsync(
            static line => line.Contains("LONG_RUNNING_STARTED", StringComparison.Ordinal),
            TimeSpan.FromSeconds(15));

        var activeSessionJson = await WaitForFileConditionAsync(
            agent1StatePath,
            static content => content.Contains("\"activeSessions\"", StringComparison.Ordinal) &&
                              content.Contains("\"exec\"", StringComparison.Ordinal),
            TimeSpan.FromSeconds(10));

        // Verify runtime-state.json never contains secret material.
        Assert.DoesNotContain("privateKey", activeSessionJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("callerToken", activeSessionJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("api_mh_relay1_token", activeSessionJson, StringComparison.Ordinal);

        uint activeStreamId;
        using (var stateDoc = JsonDocument.Parse(activeSessionJson))
        {
            Assert.Equal(1, stateDoc.RootElement.GetProperty("schemaVersion").GetInt32());
            var sessions = stateDoc.RootElement.GetProperty("activeSessions").EnumerateArray().ToArray();
            Assert.NotEmpty(sessions);
            activeStreamId = sessions[0].GetProperty("streamId").GetUInt32();
            Assert.True(activeStreamId >= 1);
        }

        var disconnectStream = await fixture.RunDotrackAsync(
            agent1Home,
            ["mirror", "disconnect", "--stream", activeStreamId.ToString(), "--output", "json"]);
        Assert.Equal(ExitCodes.Success, disconnectStream.ExitCode);
        using (var doc = JsonDocument.Parse(disconnectStream.Stdout))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("disconnect_session", doc.RootElement.GetProperty("action").GetString());
        }

        var longExitCode = await longExec.WaitForExitAsync(TimeSpan.FromSeconds(10));
        Assert.NotEqual(ExitCodes.Success, longExitCode);

        // Agent 1 remains online and Client 1 remains trusted after single-stream disconnect!
        var execAfterStreamDisconnect = await fixture.RunDotrackAsync(
            clientHome,
            ["mirror", "exec", "-t", "win-prod", "--", fixture.PythonExecutable, "-c", "print('STILL_TRUSTED_OK')"]);
        Assert.Equal(ExitCodes.Success, execAfterStreamDisconnect.ExitCode);
        Assert.Contains("STILL_TRUSTED_OK", execAfterStreamDisconnect.Stdout, StringComparison.Ordinal);

        // 8. Gracefully stop Agent 1 via `mirror disconnect --agent`.
        var stopAgent = await fixture.RunDotrackAsync(
            agent1Home,
            ["mirror", "disconnect", "--agent", "--output", "json"]);
        Assert.Equal(ExitCodes.Success, stopAgent.ExitCode);
        using (var doc = JsonDocument.Parse(stopAgent.Stdout))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.Equal("stop_agent", doc.RootElement.GetProperty("action").GetString());
        }

        var agent1Exit = await agent1Proc.WaitForExitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(ExitCodes.Success, agent1Exit);
        await WaitForFileConditionAsync(
            agent1StatePath,
            static content => content.Contains("\"stopped\"", StringComparison.Ordinal),
            TimeSpan.FromSeconds(5));

        // 9. Client-side disconnect removes host `linux` cleanly.
        var disconnectHost = await fixture.RunDotrackAsync(
            clientHome,
            ["mirror", "disconnect", "--host", "linux", "--output", "json"]);
        Assert.Equal(ExitCodes.Success, disconnectHost.ExitCode);
        using (var doc = JsonDocument.Parse(disconnectHost.Stdout))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.True(doc.RootElement.GetProperty("removed").GetBoolean());
            Assert.Equal("linux-node", doc.RootElement.GetProperty("agentId").GetString());
        }

        var hostsAfterRemove = await fixture.RunDotrackAsync(
            clientHome,
            ["mirror", "hosts", "--output", "json"]);
        Assert.Equal(ExitCodes.Success, hostsAfterRemove.ExitCode);
        using (var doc = JsonDocument.Parse(hostsAfterRemove.Stdout))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
        }
    }

    private static string ExtractJoinToken(string text)
    {
        var match = JoinTokenRegex.Match(text);
        Assert.True(match.Success, $"Could not extract dmj1_ join token from: '{text}'");
        return match.Value;
    }

    private static async Task<string> WaitForFileConditionAsync(
        string path,
        Func<string, bool> predicate,
        TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        string lastContent = string.Empty;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (File.Exists(path))
            {
                try
                {
                    lastContent = await File.ReadAllTextAsync(path).ConfigureAwait(false);
                    if (predicate(lastContent))
                    {
                        return lastContent;
                    }
                }
                catch (IOException)
                {
                    // Concurrent atomic rename retry.
                }
            }

            await Task.Delay(100).ConfigureAwait(false);
        }

        throw new TimeoutException($"Timed out waiting for condition on '{path}'. Last content:\n{lastContent}");
    }
}
