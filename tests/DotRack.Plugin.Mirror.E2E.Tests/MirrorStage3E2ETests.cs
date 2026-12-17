using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DotRack.Abstractions.Commands;
using DotRack.Plugin.Mirror.Protocol;
using Xunit;

namespace DotRack.Plugin.Mirror.E2E.Tests;

/// <summary>
/// Stage 3 (<c>mirror-stage3</c>) real cross-process E2E verification combining real Go <c>mirror-relay</c>
/// and real dual-target <c>DotRack.Host</c> subprocesses with isolated <c>DOTRACK_HOME</c> installations.
/// Covers acceptance criteria C02, C03, C04, C05, and C06.
/// </summary>
[Collection("MirrorE2E")]
public sealed class MirrorStage3E2ETests(MirrorE2EFixture fixture)
{
    [Fact]
    public async Task PolicyEnforcement_AndCapabilityDiscovery_WorkEndToEnd()
    {
        // C02 & C03: Real Go relay capability/tag filtering + GET /v1/agents/{id},
        // mirror targets --tag, mirror capabilities (caps alias), and Agent-side allowlist/CWD/shell/env policy enforcement.
        var agent1Home = await fixture.CreateIsolatedInstalledHomeAsync();
        var agent2Home = await fixture.CreateIsolatedInstalledHomeAsync();
        var callerHome = await fixture.CreateIsolatedInstalledHomeAsync();

        var parentTemp = fixture.CreateTempDirectory("stage3-policy");
        var allowedDir = Path.Combine(parentTemp, "sandbox-allowed");
        var outsideDir = Path.Combine(parentTemp, "outside-forbidden");
        Directory.CreateDirectory(allowedDir);
        Directory.CreateDirectory(outsideDir);

        var agentsFile = Path.Combine(fixture.CreateTempDirectory("stage3-policy-relay"), "agents.json");

        const string agent1Id = "stage3-policy-node";
        const string agent2Id = "stage3-cpu-node";
        const string agent1Secret = "sec_s3_policy_agent1_0123456789abcd";
        const string agent2Secret = "sec_s3_policy_agent2_fedcba98765432";
        const string callerToken = "tok_s3_policy_caller_11223344556677";
        const string apiToken = "api_s3_policy_token_99887766554433";

        await using var relay = await fixture.StartRelayAsync(
            "127.0.0.1:0",
            agentsFile,
            apiToken: apiToken,
            autoRegister: true);

        await using var agent1 = fixture.StartDotRackBackground(
            agent1Home,
            [
                "mirror", "agent",
                "--relay", relay.BaseUrl,
                "--agent-id", agent1Id,
                "--workdir", allowedDir,
                "--allow", fixture.PythonExecutable,
                "--allow-cwd", allowedDir,
                "--no-shell",
                "--tag", "gpu",
                "--tag", "build-linux",
                "--expose", fixture.PythonExecutable,
            ],
            new Dictionary<string, string?>
            {
                ["DOTRACK_MIRROR_AGENT_SECRET"] = agent1Secret,
                ["DOTRACK_MIRROR_CALLER_TOKEN"] = callerToken,
            });

        await using var agent2 = fixture.StartDotRackBackground(
            agent2Home,
            [
                "mirror", "agent",
                "--relay", relay.BaseUrl,
                "--agent-id", agent2Id,
                "--workdir", outsideDir,
                "--tag", "cpu",
            ],
            new Dictionary<string, string?>
            {
                ["DOTRACK_MIRROR_AGENT_SECRET"] = agent2Secret,
                ["DOTRACK_MIRROR_CALLER_TOKEN"] = callerToken,
            });

        await agent1.WaitForStderrMatchAsync(
            static l => l.Contains("[mirror:connected]", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20));
        await agent2.WaitForStderrMatchAsync(
            static l => l.Contains("[mirror:connected]", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20));

        var callerEnv = new Dictionary<string, string?>
        {
            ["DOTRACK_MIRROR_CALLER_TOKEN"] = callerToken,
            ["DOTRACK_MIRROR_RELAY_API_TOKEN"] = apiToken,
        };

        // 1. `mirror targets --tag gpu` returns only agent1 with advertised tags & capabilities
        var gpuTargets = await fixture.RunDotRackAsync(
            callerHome,
            ["mirror", "targets", "--relay", relay.BaseUrl, "--tag", "GPU", "--output", "json"],
            callerEnv);
        Assert.True(gpuTargets.ExitCode == ExitCodes.Success, $"targets --tag failed:\n{gpuTargets.Stderr}\n{gpuTargets.Stdout}");
        using (var doc = JsonDocument.Parse(gpuTargets.Stdout))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
            var entry = doc.RootElement.GetProperty("agents")[0];
            Assert.Equal(agent1Id, entry.GetProperty("agentId").GetString());
            var tags = entry.GetProperty("tags").EnumerateArray().Select(static e => e.GetString()!).ToArray();
            Assert.Contains("gpu", tags);
            Assert.Contains("build-linux", tags);
            Assert.Equal("allowlist", entry.GetProperty("capabilities").GetProperty("policyMode").GetString());
        }

        // 2. `mirror capabilities` (and `caps` alias) via GET /v1/agents/{agentId}
        var caps = await fixture.RunDotRackAsync(
            callerHome,
            ["mirror", "caps", agent1Id, "--relay", relay.BaseUrl, "--output", "json"],
            callerEnv);
        Assert.True(caps.ExitCode == ExitCodes.Success, $"caps failed:\n{caps.Stderr}\n{caps.Stdout}");
        using (var doc = JsonDocument.Parse(caps.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("transportOk").GetBoolean());
            var agentObj = doc.RootElement.GetProperty("agent");
            Assert.Equal(agent1Id, agentObj.GetProperty("agentId").GetString());
            var capObj = agentObj.GetProperty("capabilities");
            Assert.Equal("allowlist", capObj.GetProperty("policyMode").GetString());
            Assert.False(capObj.GetProperty("allowShell").GetBoolean());
            Assert.True(capObj.GetProperty("supportsE2EE").GetBoolean());
            Assert.False(capObj.GetProperty("requireE2EE").GetBoolean());
            Assert.True(capObj.GetProperty("supportsDetach").GetBoolean());

            var tools = capObj.GetProperty("exposedTools").EnumerateArray().ToArray();
            Assert.Contains(tools, t =>
                string.Equals(t.GetProperty("name").GetString(), fixture.PythonExecutable, StringComparison.OrdinalIgnoreCase) &&
                t.GetProperty("available").GetBoolean());
        }

        // 3. Allowed command inside allowedDir succeeds
        var allowedExec = await fixture.RunDotRackAsync(
            callerHome,
            [
                "mirror", "exec", "-t", agent1Id, "--relay", relay.BaseUrl, "--no-stdin", "--cwd", allowedDir, "--",
                fixture.PythonExecutable, "-c", "print('policy-allowed-ok')",
            ],
            callerEnv);
        Assert.True(allowedExec.ExitCode == 0, $"Allowed exec failed:\n{allowedExec.Stderr}\n{allowedExec.Stdout}");
        Assert.Equal("policy-allowed-ok", allowedExec.Stdout.Trim());

        // 4. Disallowed executable -> exit 255 & policy_denied
        var deniedExe = await fixture.RunDotRackAsync(
            callerHome,
            [
                "mirror", "exec", "-t", agent1Id, "--relay", relay.BaseUrl, "--no-stdin", "--output", "json", "--",
                "git", "--version",
            ],
            callerEnv);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, deniedExe.ExitCode);
        Assert.Contains(MirrorErrorCodes.PolicyDenied, deniedExe.Stderr, StringComparison.Ordinal);

        // 5. CWD traversal outside allowedDir -> exit 255 & policy_denied
        var deniedCwd = await fixture.RunDotRackAsync(
            callerHome,
            [
                "mirror", "exec", "-t", agent1Id, "--relay", relay.BaseUrl, "--no-stdin",
                "--cwd", Path.Combine(allowedDir, "..", "outside-forbidden"), "--",
                fixture.PythonExecutable, "-c", "print('escaped')",
            ],
            callerEnv);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, deniedCwd.ExitCode);
        Assert.Contains(MirrorErrorCodes.PolicyDenied, deniedCwd.Stderr, StringComparison.Ordinal);

        // 6. --shell disabled -> exit 255 & policy_denied
        var deniedShell = await fixture.RunDotRackAsync(
            callerHome,
            [
                "mirror", "exec", "-t", agent1Id, "--relay", relay.BaseUrl, "--no-stdin", "--shell", "--",
                "echo should-not-run",
            ],
            callerEnv);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, deniedShell.ExitCode);
        Assert.Contains(MirrorErrorCodes.PolicyDenied, deniedShell.Stderr, StringComparison.Ordinal);

        // 7. Dangerous env override (PATH) in allowlist mode -> exit 255 & policy_denied
        var deniedEnv = await fixture.RunDotRackAsync(
            callerHome,
            [
                "mirror", "exec", "-t", agent1Id, "--relay", relay.BaseUrl, "--no-stdin",
                "-e", "PATH=/tmp/evil", "--",
                fixture.PythonExecutable, "-c", "print('hijacked')",
            ],
            callerEnv);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, deniedEnv.ExitCode);
        Assert.Contains(MirrorErrorCodes.PolicyDenied, deniedEnv.Stderr, StringComparison.Ordinal);

        // 8. Audit log records policy_denied + policyReason with zero secret leakage
        var auditPath = Path.Combine(agent1Home, "data", "mirror", "audit.jsonl");
        Assert.True(File.Exists(auditPath), $"Expected audit log at '{auditPath}'.");
        var auditRaw = await ReadSharedFileTextAsync(auditPath);
        Assert.DoesNotContain(agent1Secret, auditRaw, StringComparison.Ordinal);
        Assert.DoesNotContain(callerToken, auditRaw, StringComparison.Ordinal);

        var auditDocs = auditRaw
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(static l => JsonDocument.Parse(l))
            .ToList();
        try
        {
            var deniedEntries = auditDocs.Where(static d =>
                d.RootElement.TryGetProperty("outcome", out var o) &&
                o.GetString() == MirrorErrorCodes.PolicyDenied).ToList();
            Assert.True(deniedEntries.Count >= 4, $"Expected at least 4 policy_denied audit entries, found {deniedEntries.Count}.");
            Assert.All(deniedEntries, static d =>
                Assert.False(string.IsNullOrWhiteSpace(d.RootElement.GetProperty("policyReason").GetString())));
        }
        finally
        {
            foreach (var d in auditDocs)
            {
                d.Dispose();
            }
        }
    }

    [Fact]
    public async Task EndToEndEncryption_RequireE2ee_BinaryStdinStdout_AndLargeStream_WorkEndToEnd()
    {
        // C04: Real Go relay (blind forwarding FlagEncrypted) + Stage 2 zero-trust device auth + Stage 3 --require-e2ee & --e2ee
        var agentHome = await fixture.CreateIsolatedInstalledHomeAsync();
        var clientHome = await fixture.CreateIsolatedInstalledHomeAsync();
        var workDir = fixture.CreateTempDirectory("stage3-e2ee-work");
        var agentsFile = Path.Combine(fixture.CreateTempDirectory("stage3-e2ee-relay"), "agents.json");

        const string agentId = "stage3-e2ee-node";
        const string agentSecret = "sec_s3_e2ee_agent_secret_0123456789";
        const string apiToken = "api_s3_e2ee_token_1122334455667788";

        await using var relay = await fixture.StartRelayAsync(
            "127.0.0.1:0",
            agentsFile,
            apiToken: apiToken,
            autoRegister: true);

        await using var agentProc = fixture.StartDotRackBackground(
            agentHome,
            [
                "mirror", "agent",
                "--relay", relay.BaseUrl,
                "--agent-id", agentId,
                "--workdir", workDir,
                "--auth-mode", "device",
                "--require-e2ee",
            ],
            new Dictionary<string, string?>
            {
                ["DOTRACK_MIRROR_AGENT_SECRET"] = agentSecret,
            });

        await agentProc.WaitForStderrMatchAsync(
            static l => l.Contains("[mirror:connected]", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20));

        // Pair client device via Stage 2 zero-trust 6-digit flow (zero callerToken!)
        var initClient = await fixture.RunDotRackAsync(
            clientHome,
            ["mirror", "device", "init", "--id", "dev-s3-e2ee", "--label", "Stage3 E2EE Client", "--allow-cleartext-fallback", "--output", "json"]);
        Assert.Equal(ExitCodes.Success, initClient.ExitCode);

        await PairAndApproveAsync(agentHome, clientHome, relay.BaseUrl, agentId, "dev-s3-e2ee", "Stage3 E2EE Client");

        // 1. Capabilities advertises requireE2EE=true
        var caps = await fixture.RunDotRackAsync(
            clientHome,
            ["mirror", "capabilities", "-t", agentId, "--relay", relay.BaseUrl, "--api-token", apiToken, "--output", "json"]);
        Assert.Equal(ExitCodes.Success, caps.ExitCode);
        using (var doc = JsonDocument.Parse(caps.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("agent").GetProperty("capabilities").GetProperty("requireE2EE").GetBoolean());
        }

        // 2. Plaintext `mirror exec` (without --e2ee) is rejected with 255 & e2ee_required
        var plainDenied = await fixture.RunDotRackAsync(
            clientHome,
            [
                "mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl, "--no-stdin", "--allow-cleartext-fallback", "--",
                fixture.PythonExecutable, "-c", "print('plain-should-fail')",
            ]);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, plainDenied.ExitCode);
        Assert.Contains(MirrorErrorCodes.E2eeRequired, plainDenied.Stderr, StringComparison.Ordinal);

        // 3. Raw binary stdin -> stdout over `--e2ee` (NUL bytes & invalid UTF-8)
        byte[] binaryPayload = [0x00, 0x01, 0x7F, 0x80, 0xC0, 0xFE, 0xFF, 0x00, 0xDE, 0xAD, 0xBE, 0xEF, 0x42, 0x0A];
        var e2eeBinary = await fixture.RunDotRackAsync(
            clientHome,
            [
                "mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl, "--e2ee", "--raw", "--allow-cleartext-fallback", "--",
                fixture.PythonExecutable, "-c",
                "import sys; d = sys.stdin.buffer.read(); sys.stdout.buffer.write(d); sys.stdout.buffer.flush()",
            ],
            stdinBytes: binaryPayload);
        Assert.True(e2eeBinary.ExitCode == 0, $"E2EE binary exec failed:\n{e2eeBinary.Stderr}");
        Assert.Equal(binaryPayload, e2eeBinary.StdoutBytes);

        // 4. 1 MiB encrypted stream (2x 512 KiB window, multi-chunk encrypted replenishment) with exact SHA-256 verification
        const int totalBytes = 1024 * 1024;
        var expectedChunk = new byte[65536];
        for (var i = 0; i < expectedChunk.Length; i++)
        {
            expectedChunk[i] = (byte)((i * 7 + 13) & 0xFF);
        }

        using var expectedHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        for (var i = 0; i < totalBytes / expectedChunk.Length; i++)
        {
            expectedHasher.AppendData(expectedChunk);
        }

        var expectedSha = Convert.ToHexString(expectedHasher.GetHashAndReset()).ToLowerInvariant();
        var bigE2eeScript =
            "import sys; chunk = bytes((i * 7 + 13) & 0xFF for i in range(65536)); out = sys.stdout.buffer\n" +
            "for _ in range(16):\n" +
            "    out.write(chunk)\n" +
            "out.flush()";

        var bigE2ee = await fixture.RunDotRackAsync(
            clientHome,
            [
                "mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl, "--e2ee", "--raw", "--no-stdin", "--allow-cleartext-fallback", "--",
                fixture.PythonExecutable, "-c", bigE2eeScript,
            ],
            timeout: TimeSpan.FromSeconds(45));
        Assert.True(bigE2ee.ExitCode == 0, $"1 MiB E2EE stream failed (exit {bigE2ee.ExitCode}):\n{bigE2ee.Stderr}");
        Assert.Equal(totalBytes, bigE2ee.StdoutBytes.Length);
        var actualSha = Convert.ToHexString(SHA256.HashData(bigE2ee.StdoutBytes)).ToLowerInvariant();
        Assert.Equal(expectedSha, actualSha);
    }

    [Fact]
    public async Task Aliases_Shims_AndDetachedJobs_LifecycleAndCancelTree_WorkEndToEnd()
    {
        // C05: Local command aliases (`mirror alias set/list/show/remove/export-shims` & `mirror run`) +
        // Detached background jobs (`mirror exec --detach` & `mirror jobs list/status/logs/cancel`) with zero orphan grandchildren.
        var agentHome = await fixture.CreateIsolatedInstalledHomeAsync();
        var clientHome = await fixture.CreateIsolatedInstalledHomeAsync();
        var workDir = fixture.CreateTempDirectory("stage3-jobs-work");
        var shimsDir = fixture.CreateTempDirectory("stage3-shims");
        var agentsFile = Path.Combine(fixture.CreateTempDirectory("stage3-jobs-relay"), "agents.json");

        const string agentId = "stage3-jobs-node";
        const string agentSecret = "sec_s3_jobs_agent_secret_fedcba98765";

        await using var relay = await fixture.StartRelayAsync(
            "127.0.0.1:0",
            agentsFile,
            autoRegister: true);

        await using var agentProc = fixture.StartDotRackBackground(
            agentHome,
            [
                "mirror", "agent",
                "--relay", relay.BaseUrl,
                "--agent-id", agentId,
                "--workdir", workDir,
                "--auth-mode", "device",
            ],
            new Dictionary<string, string?>
            {
                ["DOTRACK_MIRROR_AGENT_SECRET"] = agentSecret,
            });

        await agentProc.WaitForStderrMatchAsync(
            static l => l.Contains("[mirror:connected]", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20));

        // Pair client device via Stage 2 zero-trust device auth (zero callerToken!)
        var initClient = await fixture.RunDotRackAsync(
            clientHome,
            ["mirror", "device", "init", "--id", "dev-s3-jobs", "--label", "Stage3 Jobs Client", "--allow-cleartext-fallback", "--output", "json"]);
        Assert.Equal(ExitCodes.Success, initClient.ExitCode);

        await PairAndApproveAsync(agentHome, clientHome, relay.BaseUrl, agentId, "dev-s3-jobs", "Stage3 Jobs Client");

        // 1. Local Alias set / list / show / run (with E2EE!) / export-shims / remove
        var aliasSet = await fixture.RunDotRackAsync(
            clientHome,
            [
                "mirror", "alias", "set", "pyecho",
                "-t", agentId, "--relay", relay.BaseUrl, "--e2ee", "--no-stdin", "--output", "json", "--",
                fixture.PythonExecutable, "-c", "import sys; print('ALIAS:' + '|'.join(sys.argv[1:]))",
            ]);
        Assert.True(aliasSet.ExitCode == ExitCodes.Success, $"alias set failed:\n{aliasSet.Stderr}\n{aliasSet.Stdout}");

        var aliasList = await fixture.RunDotRackAsync(clientHome, ["mirror", "alias", "list", "--output", "json"]);
        Assert.Equal(ExitCodes.Success, aliasList.ExitCode);
        using (var doc = JsonDocument.Parse(aliasList.Stdout))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
            Assert.Equal("pyecho", doc.RootElement.GetProperty("aliases")[0].GetProperty("name").GetString());
        }

        var aliasShow = await fixture.RunDotRackAsync(clientHome, ["mirror", "alias", "show", "pyecho", "--output", "json"]);
        Assert.Equal(ExitCodes.Success, aliasShow.ExitCode);
        using (var doc = JsonDocument.Parse(aliasShow.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("found").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("alias").GetProperty("e2ee").GetBoolean());
        }

        var aliasRun = await fixture.RunDotRackAsync(
            clientHome,
            ["mirror", "run", "pyecho", "--allow-cleartext-fallback", "--", "alpha", "beta"]);
        Assert.True(aliasRun.ExitCode == 0, $"mirror run failed:\n{aliasRun.Stderr}\n{aliasRun.Stdout}");
        Assert.Equal("ALIAS:alpha|beta", aliasRun.Stdout.Trim());

        var exportShims = await fixture.RunDotRackAsync(
            clientHome,
            ["mirror", "alias", "export-shims", "--dir", shimsDir, "--output", "json"]);
        Assert.True(exportShims.ExitCode == ExitCodes.Success, $"export-shims failed:\n{exportShims.Stderr}");
        var unixShim = Path.Combine(shimsDir, "pyecho");
        var winShim = Path.Combine(shimsDir, "pyecho.cmd");
        Assert.True(File.Exists(unixShim), "Expected POSIX shim script.");
        Assert.True(File.Exists(winShim), "Expected Windows .cmd shim script.");
        Assert.Contains("mirror run", await File.ReadAllTextAsync(unixShim), StringComparison.Ordinal);
        Assert.Contains("mirror run", await File.ReadAllTextAsync(winShim), StringComparison.Ordinal);

        var aliasRemove = await fixture.RunDotRackAsync(clientHome, ["mirror", "alias", "remove", "pyecho", "--output", "json"]);
        Assert.Equal(ExitCodes.Success, aliasRemove.ExitCode);
        using (var doc = JsonDocument.Parse(aliasRemove.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("removed").GetBoolean());
        }

        // 2. --detach and --e2ee cannot be combined -> exit 2
        var invalidCombo = await fixture.RunDotRackAsync(
            clientHome,
            ["mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl, "--detach", "--e2ee", "--", fixture.PythonExecutable, "-c", "print('no')"]);
        Assert.Equal(ExitCodes.UsageError, invalidCombo.ExitCode);

        // 3. Short detached job: start -> poll status until completed -> read stdout & stderr logs -> verify in list
        var startShort = await fixture.RunDotRackAsync(
            clientHome,
            [
                "mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl, "--detach", "--allow-cleartext-fallback", "--output", "json", "--",
                fixture.PythonExecutable, "-c",
                "import sys; sys.stdout.write('detached-out-line\\n'); sys.stderr.write('detached-err-line\\n')",
            ]);
        Assert.True(startShort.ExitCode == ExitCodes.Success, $"detach start failed:\n{startShort.Stderr}\n{startShort.Stdout}");

        string shortJobId;
        using (var doc = JsonDocument.Parse(startShort.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("transportOk").GetBoolean());
            shortJobId = doc.RootElement.GetProperty("jobId").GetString()!;
            Assert.Matches("^job_[0-9a-f]{16}$", shortJobId);
        }

        await WaitUntilAsync(
            async () =>
            {
                var st = await fixture.RunDotRackAsync(
                    clientHome,
                    ["mirror", "jobs", "status", shortJobId, "-t", agentId, "--relay", relay.BaseUrl, "--allow-cleartext-fallback", "--output", "json"]);
                if (st.ExitCode != ExitCodes.Success)
                {
                    return false;
                }

                using var doc = JsonDocument.Parse(st.Stdout);
                var status = doc.RootElement.GetProperty("job").GetProperty("status").GetString();
                return string.Equals(status, "completed", StringComparison.Ordinal);
            },
            TimeSpan.FromSeconds(15),
            $"Short detached job '{shortJobId}' did not reach completed status in time.");

        var shortLogs = await fixture.RunDotRackAsync(
            clientHome,
            ["mirror", "jobs", "logs", shortJobId, "-t", agentId, "--relay", relay.BaseUrl, "--allow-cleartext-fallback", "--output", "json"]);
        Assert.True(shortLogs.ExitCode == ExitCodes.Success, $"jobs logs failed:\n{shortLogs.Stderr}");
        using (var doc = JsonDocument.Parse(shortLogs.Stdout))
        {
            Assert.Contains("detached-out-line", doc.RootElement.GetProperty("stdout").GetString()!, StringComparison.Ordinal);
            Assert.Contains("detached-err-line", doc.RootElement.GetProperty("stderr").GetString()!, StringComparison.Ordinal);
            Assert.Equal(0, doc.RootElement.GetProperty("job").GetProperty("exitCode").GetInt32());
        }

        var jobList = await fixture.RunDotRackAsync(
            clientHome,
            ["mirror", "jobs", "list", "-t", agentId, "--relay", relay.BaseUrl, "--allow-cleartext-fallback", "--output", "json"]);
        Assert.Equal(ExitCodes.Success, jobList.ExitCode);
        using (var doc = JsonDocument.Parse(jobList.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("count").GetInt32() >= 1);
            var ids = doc.RootElement.GetProperty("jobs").EnumerateArray().Select(static j => j.GetProperty("jobId").GetString()!).ToArray();
            Assert.Contains(shortJobId, ids);
        }

        // 4. Long-running detached job spawning 60s grandchild -> `mirror jobs cancel` kills entire tree (zero orphan!)
        var pidFile = Path.Combine(workDir, "detached-grandchild.pid");
        var spawnScript =
            "import subprocess, sys, time; " +
            "p = subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(60)']); " +
            "open(sys.argv[1], 'w').write(str(p.pid)); " +
            "print('DETACHED-RUNNING', flush=True); " +
            "time.sleep(60)";

        var startLong = await fixture.RunDotRackAsync(
            clientHome,
            [
                "mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl, "--detach", "--allow-cleartext-fallback", "--output", "json", "--",
                fixture.PythonExecutable, "-c", spawnScript, pidFile,
            ]);
        Assert.True(startLong.ExitCode == ExitCodes.Success, $"long detach start failed:\n{startLong.Stderr}");

        string longJobId;
        using (var doc = JsonDocument.Parse(startLong.Stdout))
        {
            longJobId = doc.RootElement.GetProperty("jobId").GetString()!;
        }

        await WaitUntilAsync(
            () => Task.FromResult(File.Exists(pidFile) && new FileInfo(pidFile).Length > 0),
            TimeSpan.FromSeconds(15),
            "Detached job did not write grandchild PID file in time.");

        var grandchildPid = int.Parse((await File.ReadAllTextAsync(pidFile)).Trim(), CultureInfo.InvariantCulture);

        var runningStatus = await fixture.RunDotRackAsync(
            clientHome,
            ["mirror", "jobs", "status", longJobId, "-t", agentId, "--relay", relay.BaseUrl, "--allow-cleartext-fallback", "--output", "json"]);
        Assert.Equal(ExitCodes.Success, runningStatus.ExitCode);
        using (var doc = JsonDocument.Parse(runningStatus.Stdout))
        {
            Assert.Equal("running", doc.RootElement.GetProperty("job").GetProperty("status").GetString());
        }

        var cancelRes = await fixture.RunDotRackAsync(
            clientHome,
            ["mirror", "jobs", "cancel", longJobId, "-t", agentId, "--relay", relay.BaseUrl, "--allow-cleartext-fallback", "--output", "json"]);
        Assert.True(cancelRes.ExitCode == ExitCodes.Success, $"jobs cancel failed:\n{cancelRes.Stderr}\n{cancelRes.Stdout}");
        using (var doc = JsonDocument.Parse(cancelRes.Stdout))
        {
            Assert.Equal("cancelled", doc.RootElement.GetProperty("job").GetProperty("status").GetString());
        }

        await AssertProcessExitedAsync(grandchildPid, TimeSpan.FromSeconds(5));

        // 5. Missing job ID returns exit 255 & job_not_found
        var missingJob = await fixture.RunDotRackAsync(
            clientHome,
            ["mirror", "jobs", "status", "job_0000000000000000", "-t", agentId, "--relay", relay.BaseUrl, "--allow-cleartext-fallback", "--output", "json"]);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, missingJob.ExitCode);
        Assert.Contains(MirrorErrorCodes.JobNotFound, missingJob.Stderr, StringComparison.Ordinal);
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
        await WaitUntilAsync(
            async () =>
            {
                var pending = await fixture.RunDotRackAsync(agentHome, ["mirror", "trust", "pending", "--output", "json"]);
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
            $"Pending pairing code '{confirmCode}' did not appear on agent host.");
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
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }

    private static async Task AssertProcessExitedAsync(int pid, TimeSpan timeout)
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

        Assert.Fail($"Grandchild process {pid} was still running after detached job cancel.");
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
