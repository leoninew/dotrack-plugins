using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dotrack.Abstractions.Commands;
using Dotrack.Plugin.Mirror.Protocol;
using Xunit;

namespace Dotrack.Plugin.Mirror.E2E.Tests;

/// <summary>
/// Cross-process E2E tests for symmetric client-initiated unbinding (<c>GRANT_SELF_REVOKE (8)/(9)</c>
/// and <c>POST /v1/auth/revoke</c>):
/// 1. Online client unbind via <c>mirror hosts remove</c> revokes the agent grant, aborts active streams,
///    blocks subsequent reconnection with the same Ed25519 key, and surfaces unbind guidance;
/// 2. Offline agent unbind via <c>mirror disconnect --host</c> cleans local inventory/token without blocking (exit 0).
/// </summary>
[Collection("MirrorE2E")]
public sealed class MirrorSymmetricUnbindE2ETests(MirrorE2EFixture fixture)
{
    [Fact]
    public async Task ClientOnlineUnbind_AbortsInFlightStreamBlocksReconnect_AndOfflineUnbindCleansLocalOnly()
    {
        var agentHome = await fixture.CreateIsolatedInstalledHomeAsync();
        var clientHome = await fixture.CreateIsolatedInstalledHomeAsync();
        var workDir = fixture.CreateTempDirectory("unbind-work");
        var agentsFile = Path.Combine(fixture.CreateTempDirectory("unbind-relay"), "agents.json");

        const string agentId = "unbind-agent-01";
        await using var relay = await fixture.StartRelayAsync(
            "127.0.0.1:0",
            agentsFile,
            apiToken: "api_unbind_secret_01",
            autoRegister: true);

        await using (var agentProc = fixture.StartDotrackBackground(
            agentHome,
            [
                "mirror", "up",
                "-r", relay.BaseUrl,
                "-a", agentId,
                "--workdir", workDir,
                "--allow-cleartext-fallback",
            ]))
        {
            var tokenLine = await agentProc.WaitForStderrMatchAsync(
                static l => l.Contains("dmj1_", StringComparison.Ordinal),
                TimeSpan.FromSeconds(20));
            var joinToken = MirrorE2EFixture.ExtractJoinToken(tokenLine);
            await agentProc.WaitForStderrMatchAsync(
                static l => l.Contains("[mirror:connected]", StringComparison.Ordinal),
                TimeSpan.FromSeconds(20));

            using var joinDoc = await fixture.JoinWithTokenAsync(clientHome, joinToken, label: "UnbindClient", alias: "ubox", skipProbe: false);
            Assert.True(joinDoc.RootElement.GetProperty("paired").GetBoolean());
            var clientDeviceId = joinDoc.RootElement.GetProperty("clientDeviceId").GetString()!;
            var grantId = joinDoc.RootElement.GetProperty("grantId").GetString()!;

            // 0. Forged signature (401) and mismatched/cross-device grantId (403) must be rejected without revoking ubox
            using (var http = new HttpClient())
            {
                var nowTs = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
                using var forgedResp = await http.PostAsJsonAsync(
                    $"{relay.BaseUrl.TrimEnd('/')}/v1/auth/revoke",
                    new
                    {
                        agentId,
                        clientDeviceId,
                        grantId,
                        timestamp = nowTs,
                        signature = "0sXjJYVTxVz78if3W90BMD1ScrBqCqPJyAWeFyBFrWVdoQz-u_KnAJz0CY2v2_55TRaRXtSmyPIHbuB8n-RfDA",
                    });
                Assert.Equal(HttpStatusCode.Unauthorized, forgedResp.StatusCode);
                var forgedBody = await forgedResp.Content.ReadAsStringAsync();
                Assert.Contains(MirrorErrorCodes.InvalidDeviceSignature, forgedBody, StringComparison.Ordinal);

                using var wrongGrantResp = await http.PostAsJsonAsync(
                    $"{relay.BaseUrl.TrimEnd('/')}/v1/auth/revoke",
                    new
                    {
                        agentId,
                        clientDeviceId,
                        grantId = "grt_ffffffffffffffff",
                        timestamp = nowTs,
                        signature = "0sXjJYVTxVz78if3W90BMD1ScrBqCqPJyAWeFyBFrWVdoQz-u_KnAJz0CY2v2_55TRaRXtSmyPIHbuB8n-RfDQ",
                    });
                Assert.Equal(HttpStatusCode.Forbidden, wrongGrantResp.StatusCode);
                var wrongGrantBody = await wrongGrantResp.Content.ReadAsStringAsync();
                Assert.Contains(MirrorErrorCodes.DeviceNotTrusted, wrongGrantBody, StringComparison.Ordinal);
            }

            // 1. Start a long-running remote command on ubox (proving rejected attacks left grant intact)
            await using var execProc = fixture.StartDotrackBackground(
                clientHome,
                [
                    "mirror", "exec",
                    "-t", "ubox",
                    "--allow-cleartext-fallback",
                    "--",
                    fixture.PythonExecutable, "-c", "import time, sys; print('started', file=sys.stderr, flush=True); time.sleep(30)",
                ]);
            await execProc.WaitForStderrMatchAsync(
                static l => l.Contains("started", StringComparison.Ordinal),
                TimeSpan.FromSeconds(20));

            // 2. Client unbinds online via `mirror hosts remove ubox --output json`
            var removeRes = await fixture.RunDotrackAsync(
                clientHome,
                ["mirror", "hosts", "remove", "ubox", "--output", "json"]);
            Assert.True(
                removeRes.ExitCode == ExitCodes.Success,
                $"hosts remove failed (exit {removeRes.ExitCode}):\nSTDOUT:\n{removeRes.Stdout}\nSTDERR:\n{removeRes.Stderr}");
            using (var remDoc = JsonDocument.Parse(removeRes.Stdout))
            {
                Assert.True(remDoc.RootElement.GetProperty("ok").GetBoolean());
                Assert.True(remDoc.RootElement.GetProperty("removed").GetBoolean());
                Assert.True(remDoc.RootElement.GetProperty("remoteRevoked").GetBoolean());
            }

            // 3. In-flight stream must abort promptly with device_revoked
            var execExit = await execProc.WaitForExitAsync(TimeSpan.FromSeconds(15));
            Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, execExit);

            // 4. Subsequent attempt using raw agentId & same Ed25519 private key must fail with device_revoked + guidance
            var retryRes = await fixture.RunDotrackAsync(
                clientHome,
                [
                    "mirror", "exec",
                    "-r", relay.BaseUrl,
                    "-t", agentId,
                    "--allow-cleartext-fallback",
                    "--",
                    fixture.PythonExecutable, "-c", "print('should-not-run')",
                ]);
            Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, retryRes.ExitCode);
            Assert.Contains(MirrorErrorCodes.DeviceRevoked, retryRes.Stderr, StringComparison.Ordinal);
            Assert.Contains("dotrack mirror hosts remove", retryRes.Stderr, StringComparison.Ordinal);
        }

        // 5. Offline unbind scenario: re-pair a second alias, stop agent, then disconnect --host returns 0 with remoteRevoked=false
        var agent2Home = await fixture.CreateIsolatedInstalledHomeAsync();
        const string agent2Id = "unbind-agent-02";
        string? client2DeviceId = null;
        await using (var agent2Proc = fixture.StartDotrackBackground(
            agent2Home,
            [
                "mirror", "up",
                "-r", relay.BaseUrl,
                "-a", agent2Id,
                "--workdir", workDir,
                "--allow-cleartext-fallback",
            ]))
        {
            var tokenLine2 = await agent2Proc.WaitForStderrMatchAsync(
                static l => l.Contains("dmj1_", StringComparison.Ordinal),
                TimeSpan.FromSeconds(20));
            var joinToken2 = MirrorE2EFixture.ExtractJoinToken(tokenLine2);
            await agent2Proc.WaitForStderrMatchAsync(
                static l => l.Contains("[mirror:connected]", StringComparison.Ordinal),
                TimeSpan.FromSeconds(20));

            using var joinDoc2 = await fixture.JoinWithTokenAsync(clientHome, joinToken2, label: "UnbindClient2", alias: "offbox", skipProbe: false);
            client2DeviceId = joinDoc2.RootElement.GetProperty("clientDeviceId").GetString();
        }

        // Wait briefly for relay to mark agent2 disconnected
        await Task.Delay(500);
        var offlineDisc = await fixture.RunDotrackAsync(
            clientHome,
            ["mirror", "disconnect", "--host", "offbox", "--output", "json"]);
        Assert.True(
            offlineDisc.ExitCode == ExitCodes.Success,
            $"offline disconnect --host failed (exit {offlineDisc.ExitCode}):\nSTDOUT:\n{offlineDisc.Stdout}\nSTDERR:\n{offlineDisc.Stderr}");
        using (var offDoc = JsonDocument.Parse(offlineDisc.Stdout))
        {
            Assert.True(offDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(offDoc.RootElement.GetProperty("removed").GetBoolean());
            Assert.False(offDoc.RootElement.GetProperty("remoteRevoked").GetBoolean());
            Assert.Equal(MirrorErrorCodes.AgentOffline, offDoc.RootElement.GetProperty("remoteRevokeReason").GetString());
            if (!string.IsNullOrEmpty(client2DeviceId))
            {
                Assert.Contains($"trust revoke {client2DeviceId}", offDoc.RootElement.GetProperty("remoteRevokeMessage").GetString(), StringComparison.Ordinal);
            }
        }
    }
}
