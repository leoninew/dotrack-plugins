using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using DotRack.Abstractions.Commands;
using DotRack.Plugin.Mirror.Protocol;
using DotRack.Plugin.Mirror.Relay;
using Xunit;

namespace DotRack.Plugin.Mirror.E2E.Tests;

/// <summary>
/// Full cross-process E2E verification combining real Go <c>mirror-relay</c> and real dual-target
/// <c>DotRack.Host</c> subprocesses with isolated <c>DOTRACK_HOME</c> plugin installations.
/// Covers acceptance criteria A03, A04, A05, and A06.
/// </summary>
[Collection("MirrorE2E")]
public sealed class MirrorEndToEndTests(MirrorE2EFixture fixture)
{
    [Fact]
    public async Task PluginInstall_DoctorHealthy_AndAuthSecretStoreIsolation_WorkEndToEnd()
    {
        // A06: Install dual-target DotRack.Plugin.Mirror.0.1.0.nupkg into isolated DOTRACK_HOME and verify doctor health
        var home = await fixture.CreateIsolatedInstalledHomeAsync();

        var doctor = await fixture.RunDotRackAsync(home, ["doctor", "--skip-network", "--output", "json"]);
        Assert.True(doctor.ExitCode == ExitCodes.Success, $"doctor failed:\nSTDOUT:\n{doctor.Stdout}\nSTDERR:\n{doctor.Stderr}");
        using (var doc = JsonDocument.Parse(doctor.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("healthy").GetBoolean());
            Assert.Equal(0, doc.RootElement.GetProperty("summary").GetProperty("fail").GetInt32());
        }

        var pluginInfo = await fixture.RunDotRackAsync(home, ["plugin", "info", "DotRack.Plugin.Mirror", "--output", "json"]);
        Assert.True(pluginInfo.ExitCode == ExitCodes.Success, $"plugin info failed:\n{pluginInfo.Stderr}");
        using (var doc = JsonDocument.Parse(pluginInfo.Stdout))
        {
            Assert.Equal("DotRack.Plugin.Mirror", doc.RootElement.GetProperty("id").GetString());
            Assert.Equal("healthy", doc.RootElement.GetProperty("status").GetString());
        }

        // A05 & Stage 4: `agent-secret` is removed (exit 2); remaining credentials persisted via ISecretStore
        // (never plaintext in config.json and never printed by auth show).
        const string callerToken = "tok_e2e_caller_secret_value_55443322";
        const string apiToken = "api_e2e_relay_secret_value_11223344";

        var removedAgentSecret = await fixture.RunDotRackAsync(
            home,
            ["mirror", "auth", "set", "agent-secret", "--agent-id", "e2e-node", "--token-stdin", "--allow-cleartext-fallback", "--output", "json"],
            stdinBytes: Encoding.UTF8.GetBytes("legacy_secret_rejected\n"));
        Assert.Equal(ExitCodes.UsageError, removedAgentSecret.ExitCode);

        var setCaller = await fixture.RunDotRackAsync(
            home,
            ["mirror", "auth", "set", "caller-token", "--agent-id", "e2e-node", "--token-stdin", "--allow-cleartext-fallback", "--output", "json"],
            stdinBytes: Encoding.UTF8.GetBytes(callerToken + "\n"));
        Assert.True(setCaller.ExitCode == ExitCodes.Success, $"auth set caller-token failed:\n{setCaller.Stderr}");

        var setApi = await fixture.RunDotRackAsync(
            home,
            ["mirror", "auth", "set", "relay-api-token", "--token-stdin", "--allow-cleartext-fallback", "--output", "json"],
            stdinBytes: Encoding.UTF8.GetBytes(apiToken + "\n"));
        Assert.True(setApi.ExitCode == ExitCodes.Success, $"auth set relay-api-token failed:\n{setApi.Stderr}");

        var show = await fixture.RunDotRackAsync(home, ["mirror", "auth", "show", "--agent-id", "e2e-node", "--output", "json"]);
        Assert.True(show.ExitCode == ExitCodes.Success, $"auth show failed:\n{show.Stderr}");
        Assert.DoesNotContain(callerToken, show.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(apiToken, show.Stdout, StringComparison.Ordinal);
        Assert.DoesNotContain(callerToken, show.Stderr, StringComparison.Ordinal);

        using (var doc = JsonDocument.Parse(show.Stdout))
        {
            Assert.Equal(MirrorProtocolConstants.SecretStoreScope, doc.RootElement.GetProperty("scope").GetString());
            var keys = doc.RootElement.GetProperty("storedKeys").EnumerateArray().Select(static e => e.GetString()!).ToArray();
            Assert.Contains("caller-token:e2e-node", keys);
            Assert.Contains("relay-api-token", keys);
            Assert.DoesNotContain("agent-secret:e2e-node", keys);
        }

        // Verify isolated secret file exists and config.json contains no plaintext secret
        var secretFile = Path.Combine(home, "config", "secrets", "dotrack.mirror.json");
        Assert.True(File.Exists(secretFile), $"Expected scoped secret file at '{secretFile}'.");
        var configFile = Path.Combine(home, "config", "config.json");
        if (File.Exists(configFile))
        {
            var configContent = await File.ReadAllTextAsync(configFile);
            Assert.DoesNotContain(callerToken, configContent, StringComparison.Ordinal);
            Assert.DoesNotContain(apiToken, configContent, StringComparison.Ordinal);
        }

        var clear = await fixture.RunDotRackAsync(home, ["mirror", "auth", "clear", "--all", "--output", "json"]);
        Assert.True(clear.ExitCode == ExitCodes.Success, $"auth clear failed:\n{clear.Stderr}");
        using (var doc = JsonDocument.Parse(clear.Stdout))
        {
            Assert.Equal(2, doc.RootElement.GetProperty("deletedCount").GetInt32());
        }
    }

    [Fact]
    public async Task RelayDownload_VerifySha256_TamperReject_AndBinaryStartStop_WorkEndToEnd()
    {
        // A03: Real DotRack CLI downloads real compiled mirror-relay from HTTP mock simulating GitHub Releases,
        // verifies SHA-256, rejects tampered binary, and starts/stops relay via --binary fallback.
        var home = await fixture.CreateIsolatedInstalledHomeAsync();
        var (os, arch) = RelayPlatform.Resolve();
        var assetName = RelayPlatform.GetAssetFileName("0.1.0", os, arch);
        var realBinaryBytes = await File.ReadAllBytesAsync(fixture.RelayBinaryPath);
        var realSha256 = Convert.ToHexString(SHA256.HashData(realBinaryBytes)).ToLowerInvariant();
        var validChecksums = Encoding.UTF8.GetBytes($"{realSha256}  {assetName}\n");

        await using var validServer = new LoopbackFileServer(path => path switch
        {
            "/checksums.txt" => (200, validChecksums, "text/plain; charset=utf-8"),
            var p when p == "/" + assetName => (200, realBinaryBytes, "application/octet-stream"),
            _ => (404, Encoding.UTF8.GetBytes("not found"), "text/plain"),
        });

        var download = await fixture.RunDotRackAsync(
            home,
            ["mirror", "relay", "download", "--version", "0.1.0", "--base-url", validServer.BaseUrl, "--output", "json"]);
        Assert.True(download.ExitCode == ExitCodes.Success, $"relay download failed:\n{download.Stderr}\n{download.Stdout}");

        string downloadedPath;
        using (var doc = JsonDocument.Parse(download.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("downloaded").GetBoolean());
            Assert.Equal(realSha256, doc.RootElement.GetProperty("sha256").GetString());
            downloadedPath = doc.RootElement.GetProperty("path").GetString()!;
            Assert.True(File.Exists(downloadedPath));
        }

        var pathCmd = await fixture.RunDotRackAsync(home, ["mirror", "relay", "path", "--version", "0.1.0", "--output", "json"]);
        Assert.Equal(ExitCodes.Success, pathCmd.ExitCode);
        using (var doc = JsonDocument.Parse(pathCmd.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("exists").GetBoolean());
            Assert.Equal(downloadedPath, doc.RootElement.GetProperty("path").GetString());
        }

        // Tampered download must be rejected with checksum_mismatch and leave no cached file
        var tamperedAssetName = RelayPlatform.GetAssetFileName("0.1.1", os, arch);
        var tamperedBytes = Encoding.UTF8.GetBytes("tampered-relay-binary-content");
        var tamperedChecksums = Encoding.UTF8.GetBytes($"{realSha256}  {tamperedAssetName}\n");

        await using var tamperedServer = new LoopbackFileServer(path => path switch
        {
            "/checksums.txt" => (200, tamperedChecksums, "text/plain; charset=utf-8"),
            var p when p == "/" + tamperedAssetName => (200, tamperedBytes, "application/octet-stream"),
            _ => (404, Encoding.UTF8.GetBytes("not found"), "text/plain"),
        });

        var tamperedRes = await fixture.RunDotRackAsync(
            home,
            ["mirror", "relay", "download", "--version", "0.1.1", "--base-url", tamperedServer.BaseUrl, "--output", "json"]);
        Assert.Equal(ExitCodes.RuntimeError, tamperedRes.ExitCode);
        Assert.Contains("checksum_mismatch", tamperedRes.Stderr, StringComparison.Ordinal);

        var pathAfterTamper = await fixture.RunDotRackAsync(home, ["mirror", "relay", "path", "--version", "0.1.1", "--output", "json"]);
        using (var doc = JsonDocument.Parse(pathAfterTamper.Stdout))
        {
            Assert.False(doc.RootElement.GetProperty("exists").GetBoolean());
        }

        // Start real relay via `dotrack mirror relay start --binary <real> --listen 127.0.0.1:0 --allow-insecure-http`
        await using var relayStartProc = fixture.StartDotRackBackground(
            home,
            ["mirror", "relay", "start", "--binary", fixture.RelayBinaryPath, "--listen", "127.0.0.1:0", "--allow-insecure-http"]);

        var listenLine = await relayStartProc.WaitForStderrMatchAsync(
            static line => line.Contains("mirror-relay listening", StringComparison.Ordinal) &&
                           line.Contains("addr=", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20));

        var addrMatch = Regex.Match(listenLine, @"addr=([^\s]+)");
        Assert.True(addrMatch.Success, $"Unexpected relay listen line: {listenLine}");
        var relayUrl = $"http://{addrMatch.Groups[1].Value.Trim('"')}";

        var statusRes = await fixture.RunDotRackAsync(home, ["mirror", "relay", "status", "--relay", relayUrl, "--output", "json"]);
        Assert.True(statusRes.ExitCode == ExitCodes.Success, $"relay status failed:\n{statusRes.Stderr}\n{statusRes.Stdout}");
        using (var doc = JsonDocument.Parse(statusRes.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("transportOk").GetBoolean());
            Assert.Equal("ok", doc.RootElement.GetProperty("status").GetString());
            Assert.Equal("http", doc.RootElement.GetProperty("mode").GetString());
        }

        await relayStartProc.StopAsync();
        Assert.True(relayStartProc.HasExited);
    }

    [Fact]
    public async Task AgentRelayExec_StreamingBinaryPassthroughExitCodesJsonTargetsAndPing_WorkEndToEnd()
    {
        // A04: Full real cross-process Agent <-> Go Relay <-> Exec loop
        var agentHome = await fixture.CreateIsolatedInstalledHomeAsync();
        var callerHome = await fixture.CreateIsolatedInstalledHomeAsync();
        var workDir = fixture.CreateTempDirectory("agent-work");
        var agentsFile = Path.Combine(fixture.CreateTempDirectory("relay-data"), "agents.json");

        const string agentId = "e2e-agent-01";
        const string callerToken = "tok_e2e_caller_secret_fedcba9876543210";
        const string apiToken = "api_e2e_targets_token_1122334455667788";

        await using var relay = await fixture.StartRelayAsync(
            "127.0.0.1:0",
            agentsFile,
            apiToken: apiToken,
            autoRegister: true);

        // Start real A-side `dotrack mirror agent` subprocess (Stage 4: unified Ed25519 tunnel auth, zero agent-secret)
        var agentEnv = new Dictionary<string, string?>
        {
            ["DOTRACK_MIRROR_CALLER_TOKEN"] = callerToken,
        };

        await using var agentProc = fixture.StartDotRackBackground(
            agentHome,
            ["mirror", "agent", "--relay", relay.BaseUrl, "--agent-id", agentId, "--workdir", workDir, "--allow-cleartext-fallback"],
            agentEnv);

        await agentProc.WaitForStderrMatchAsync(
            static line => line.Contains("[mirror:connected]", StringComparison.Ordinal),
            TimeSpan.FromSeconds(20));

        var callerEnv = new Dictionary<string, string?>
        {
            ["DOTRACK_MIRROR_CALLER_TOKEN"] = callerToken,
            ["DOTRACK_MIRROR_RELAY_API_TOKEN"] = apiToken,
        };

        // 1. `dotrack mirror targets` verifies online agent metadata including Ed25519 deviceId & fingerprint
        var targets = await fixture.RunDotRackAsync(
            callerHome,
            ["mirror", "targets", "--relay", relay.BaseUrl, "--output", "json"],
            callerEnv);
        Assert.True(targets.ExitCode == ExitCodes.Success, $"targets failed:\n{targets.Stderr}\n{targets.Stdout}");
        using (var doc = JsonDocument.Parse(targets.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("transportOk").GetBoolean());
            Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
            var agentEntry = doc.RootElement.GetProperty("agents")[0];
            Assert.Equal(agentId, agentEntry.GetProperty("agentId").GetString());
            Assert.Equal(1, agentEntry.GetProperty("generation").GetInt64());
            Assert.Equal(workDir, agentEntry.GetProperty("workDir").GetString());
            Assert.False(string.IsNullOrWhiteSpace(agentEntry.GetProperty("deviceId").GetString()));
            Assert.Equal(16, agentEntry.GetProperty("fingerprint").GetString()!.Length);
        }

        // 1b. `dotrack mirror targets` from agentHome without apiToken authenticates automatically via Ed25519 signed headers
        var signedTargets = await fixture.RunDotRackAsync(
            agentHome,
            ["mirror", "targets", "--relay", relay.BaseUrl, "--agent-id", agentId, "--output", "json"]);
        Assert.True(signedTargets.ExitCode == ExitCodes.Success, $"Ed25519-signed targets failed:\n{signedTargets.Stderr}\n{signedTargets.Stdout}");
        using (var doc = JsonDocument.Parse(signedTargets.Stdout))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
            Assert.Equal(agentId, doc.RootElement.GetProperty("agents")[0].GetProperty("agentId").GetString());
        }

        // 2. `dotrack mirror ping` verifies end-to-end B -> Relay -> A -> Relay -> B RTT probe
        var ping = await fixture.RunDotRackAsync(
            callerHome,
            ["mirror", "ping", "-t", agentId, "--relay", relay.BaseUrl, "--output", "json"],
            callerEnv);
        Assert.True(ping.ExitCode == ExitCodes.Success, $"ping failed:\n{ping.Stderr}\n{ping.Stdout}");
        using (var doc = JsonDocument.Parse(ping.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("transportOk").GetBoolean());
            Assert.Equal(agentId, doc.RootElement.GetProperty("agentId").GetString());
            Assert.True(doc.RootElement.GetProperty("agentOnline").GetBoolean());
            Assert.Equal(1, doc.RootElement.GetProperty("generation").GetInt64());
        }

        // 3. `--` passthrough of reserved host flags + argv[] direct execution (no shell expansion)
        var passthrough = await fixture.RunDotRackAsync(
            callerHome,
            [
                "mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl, "--no-stdin", "--output", "json", "--",
                fixture.PythonExecutable, "-c", "import json, sys; print(json.dumps(sys.argv[1:]))",
                "--help", "--output", "yaml", "--verbose", "--no-plugin", "a b",
            ],
            callerEnv);
        Assert.True(passthrough.ExitCode == ExitCodes.Success, $"passthrough exec failed:\n{passthrough.Stderr}\n{passthrough.Stdout}");
        Assert.Empty(passthrough.Stderr);
        using (var doc = JsonDocument.Parse(passthrough.Stdout))
        {
            Assert.True(doc.RootElement.GetProperty("transportOk").GetBoolean());
            Assert.Equal(0, doc.RootElement.GetProperty("remoteExitCode").GetInt32());
            Assert.False(doc.RootElement.GetProperty("timedOut").GetBoolean());
            var innerStdout = doc.RootElement.GetProperty("stdout").GetString()!.Trim();
            var forwardedArgv = JsonSerializer.Deserialize<string[]>(innerStdout);
            Assert.NotNull(forwardedArgv);
            Assert.Equal(["--help", "--output", "yaml", "--verbose", "--no-plugin", "a b"], forwardedArgv);
        }

        // 4. Strict stdout / stderr separation in text mode
        var splitStreams = await fixture.RunDotRackAsync(
            callerHome,
            [
                "mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl, "--no-stdin", "--",
                fixture.PythonExecutable, "-c",
                "import sys; sys.stdout.write('OUT-LINE\\n'); sys.stderr.write('ERR-LINE\\n')",
            ],
            callerEnv);
        Assert.Equal(0, splitStreams.ExitCode);
        Assert.Equal("OUT-LINE\n", splitStreams.Stdout.Replace("\r\n", "\n"));
        Assert.Equal("ERR-LINE\n", splitStreams.Stderr.Replace("\r\n", "\n"));

        // 5. Raw binary stdin -> stdout lossless passthrough (NUL bytes & invalid UTF-8 bytes)
        byte[] rawBinary = [0x00, 0x01, 0x02, 0x7F, 0x80, 0xC0, 0xC1, 0xFE, 0xFF, 0x0D, 0x0A, 0x00, 0xDE, 0xAD, 0xBE, 0xEF];
        var binaryEcho = await fixture.RunDotRackAsync(
            callerHome,
            [
                "mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl, "--raw", "--",
                fixture.PythonExecutable, "-c",
                "import sys; data = sys.stdin.buffer.read(); sys.stdout.buffer.write(data); sys.stdout.buffer.flush()",
            ],
            callerEnv,
            stdinBytes: rawBinary);
        Assert.Equal(0, binaryEcho.ExitCode);
        Assert.Equal(rawBinary, binaryEcho.StdoutBytes);

        // 6. Exact exit codes 0, 1, 42, 127 (explicit) and 127 (command not found)
        foreach (var expectedCode in new[] { 0, 1, 42, 127 })
        {
            var exitRes = await fixture.RunDotRackAsync(
                callerHome,
                [
                    "mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl, "--no-stdin", "--",
                    fixture.PythonExecutable, "-c", $"import sys; sys.exit({expectedCode})",
                ],
                callerEnv);
            Assert.Equal(expectedCode, exitRes.ExitCode);
        }

        var missingCmd = await fixture.RunDotRackAsync(
            callerHome,
            ["mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl, "--no-stdin", "--", "nonexistent_dotrack_mirror_cmd_xyz"],
            callerEnv);
        Assert.Equal(MirrorProtocolConstants.ExitCodeCommandNotFound, missingCmd.ExitCode);
        Assert.Contains("command not found", missingCmd.Stderr, StringComparison.OrdinalIgnoreCase);

        // 7. --shell mode + --cwd + -e KEY=VALUE
        var subDir = Path.Combine(workDir, "sub-cwd");
        Directory.CreateDirectory(subDir);
        var shellCmd = OperatingSystem.IsWindows()
            ? "echo %MIRROR_E2E_ENV% && cd"
            : "printf '%s\\n' \"$MIRROR_E2E_ENV\" && pwd";
        var shellRes = await fixture.RunDotRackAsync(
            callerHome,
            [
                "mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl,
                "--shell", "--cwd", subDir, "-e", "MIRROR_E2E_ENV=hello_shell_e2e", "--no-stdin", "--",
                shellCmd,
            ],
            callerEnv);
        Assert.True(shellRes.ExitCode == 0, $"shell exec failed:\n{shellRes.Stderr}\n{shellRes.Stdout}");
        Assert.Contains("hello_shell_e2e", shellRes.Stdout, StringComparison.Ordinal);
        Assert.Contains("sub-cwd", shellRes.Stdout, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SecurityReliability_AuthRejectTimeoutProcessTreeBackpressureReconnectAndAudit_WorkEndToEnd()
    {
        // A05: Auth rejection, process tree kill on timeout (zero orphan grandchildren),
        // 4 MiB backpressure streaming over 512 KiB window, relay restart auto-reconnect, and 0600 audit log.
        var agentHome = await fixture.CreateIsolatedInstalledHomeAsync();
        var callerHome = await fixture.CreateIsolatedInstalledHomeAsync();
        var workDir = fixture.CreateTempDirectory("agent-rel-work");
        var agentsFile = Path.Combine(fixture.CreateTempDirectory("relay-rel-data"), "agents.json");

        const string agentId = "e2e-rel-agent";
        const string callerToken = "tok_e2e_rel_caller_abcdef0123456789";
        const string wrongCallerToken = "tok_e2e_wrong_caller_000000000000";
        const string apiToken = "api_e2e_rel_token_5566778899001122";

        var fixedPort = MirrorE2EFixture.ReserveFreeLoopbackPort();
        var fixedListen = $"127.0.0.1:{fixedPort}";

        var relay = await fixture.StartRelayAsync(
            fixedListen,
            agentsFile,
            apiToken: apiToken,
            autoRegister: true);

        try
        {
            var agentEnv = new Dictionary<string, string?>
            {
                ["DOTRACK_MIRROR_CALLER_TOKEN"] = callerToken,
            };

            await using var agentProc = fixture.StartDotRackBackground(
                agentHome,
                [
                    "mirror", "agent", "--relay", relay.BaseUrl, "--agent-id", agentId, "--workdir", workDir,
                    "--reconnect-min-ms", "200", "--reconnect-max-ms", "1000", "--allow-cleartext-fallback",
                ],
                agentEnv);

            await agentProc.WaitForStderrMatchAsync(
                static line => line.Contains("[mirror:connected]", StringComparison.Ordinal) &&
                               line.Contains("generation=1", StringComparison.Ordinal),
                TimeSpan.FromSeconds(20));

            // 1. Impersonating an already-registered agentId with a different Ed25519 device key must fail fast with 255 & auth_failed
            var badAgent = await fixture.RunDotRackAsync(
                callerHome,
                ["mirror", "agent", "--relay", relay.BaseUrl, "--agent-id", agentId, "--workdir", workDir, "--allow-cleartext-fallback"],
                new Dictionary<string, string?>
                {
                    ["DOTRACK_MIRROR_CALLER_TOKEN"] = callerToken,
                });
            Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, badAgent.ExitCode);
            Assert.Contains("auth_failed", badAgent.Stderr, StringComparison.Ordinal);

            // 2. Wrong callerToken rejected locally by Agent A with exit 255 & caller_auth_failed
            var badCaller = await fixture.RunDotRackAsync(
                callerHome,
                ["mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl, "--no-stdin", "--output", "json", "--", fixture.PythonExecutable, "-c", "print('should-not-run')"],
                new Dictionary<string, string?>
                {
                    ["DOTRACK_MIRROR_CALLER_TOKEN"] = wrongCallerToken,
                });
            Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, badCaller.ExitCode);
            Assert.Contains("caller_auth_failed", badCaller.Stderr, StringComparison.Ordinal);
            using (var doc = JsonDocument.Parse(badCaller.Stdout))
            {
                Assert.False(doc.RootElement.GetProperty("transportOk").GetBoolean());
                Assert.Equal("caller_auth_failed", doc.RootElement.GetProperty("errorCode").GetString());
            }

            // 3. Offline target returns exit 255 & agent_offline
            var offline = await fixture.RunDotRackAsync(
                callerHome,
                ["mirror", "exec", "-t", "ghost-offline-agent", "--relay", relay.BaseUrl, "--no-stdin", "--", fixture.PythonExecutable, "-c", "print('x')"],
                new Dictionary<string, string?>
                {
                    ["DOTRACK_MIRROR_CALLER_TOKEN"] = callerToken,
                });
            Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, offline.ExitCode);
            Assert.Contains("agent_offline", offline.Stderr, StringComparison.Ordinal);

            var validCallerEnv = new Dictionary<string, string?>
            {
                ["DOTRACK_MIRROR_CALLER_TOKEN"] = callerToken,
                ["DOTRACK_MIRROR_RELAY_API_TOKEN"] = apiToken,
            };

            // 4. --timeout kills entire remote process tree including long-lived grandchild (no orphans)
            var pidFile = Path.Combine(workDir, "grandchild.pid");
            var spawnScript =
                "import subprocess, sys, time; " +
                "p = subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(60)']); " +
                "open(sys.argv[1], 'w').write(str(p.pid)); " +
                "time.sleep(60)";

            var timeoutRes = await fixture.RunDotRackAsync(
                callerHome,
                [
                    "mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl, "--timeout", "2", "--no-stdin", "--output", "json", "--",
                    fixture.PythonExecutable, "-c", spawnScript, pidFile,
                ],
                validCallerEnv,
                timeout: TimeSpan.FromSeconds(25));

            Assert.Equal(124, timeoutRes.ExitCode);
            using (var doc = JsonDocument.Parse(timeoutRes.Stdout))
            {
                Assert.True(doc.RootElement.GetProperty("transportOk").GetBoolean());
                Assert.True(doc.RootElement.GetProperty("timedOut").GetBoolean());
                Assert.Equal(124, doc.RootElement.GetProperty("remoteExitCode").GetInt32());
            }

            Assert.True(File.Exists(pidFile), "Grandchild PID file should have been written before timeout.");
            var grandchildPid = int.Parse((await File.ReadAllTextAsync(pidFile)).Trim(), CultureInfo.InvariantCulture);
            await AssertProcessExitedAsync(grandchildPid, TimeSpan.FromSeconds(5));

            // 5. Large output streaming (4 MiB = 8x the 512 KiB sliding window) with exact SHA-256 verification
            const int totalBytes = 4 * 1024 * 1024;
            var expectedChunk = new byte[65536];
            for (var i = 0; i < expectedChunk.Length; i++)
            {
                expectedChunk[i] = (byte)(i & 0xFF);
            }

            using var expectedHasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            for (var i = 0; i < totalBytes / expectedChunk.Length; i++)
            {
                expectedHasher.AppendData(expectedChunk);
            }

            var expectedSha = Convert.ToHexString(expectedHasher.GetHashAndReset()).ToLowerInvariant();

            var bigStreamScript =
                "import sys; chunk = bytes(i & 0xFF for i in range(65536)); " +
                "out = sys.stdout.buffer\n" +
                "for _ in range(64):\n" +
                "    out.write(chunk)\n" +
                "out.flush()";

            var bigRes = await fixture.RunDotRackAsync(
                callerHome,
                [
                    "mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl, "--raw", "--no-stdin", "--",
                    fixture.PythonExecutable, "-c", bigStreamScript,
                ],
                validCallerEnv,
                timeout: TimeSpan.FromSeconds(45));

            Assert.True(bigRes.ExitCode == 0, $"4 MiB stream failed (exit {bigRes.ExitCode}):\n{bigRes.Stderr}");
            Assert.Equal(totalBytes, bigRes.StdoutBytes.Length);
            var actualSha = Convert.ToHexString(SHA256.HashData(bigRes.StdoutBytes)).ToLowerInvariant();
            Assert.Equal(expectedSha, actualSha);

            // 6. Relay restart -> running agent automatically reconnects and resumes execution
            await relay.DisposeAsync();
            relay = await fixture.StartRelayAsync(
                fixedListen,
                agentsFile,
                apiToken: apiToken,
                autoRegister: true);

            // Wait until restarted relay shows agent online again via `mirror targets`
            await WaitUntilAsync(
                async () =>
                {
                    var probe = await fixture.RunDotRackAsync(
                        callerHome,
                        ["mirror", "targets", "--relay", relay.BaseUrl, "--output", "json"],
                        validCallerEnv);
                    if (probe.ExitCode != ExitCodes.Success)
                    {
                        return false;
                    }

                    using var doc = JsonDocument.Parse(probe.Stdout);
                    return doc.RootElement.GetProperty("count").GetInt32() == 1;
                },
                TimeSpan.FromSeconds(15),
                "Agent did not reconnect after relay restart.");

            var afterRestart = await fixture.RunDotRackAsync(
                callerHome,
                ["mirror", "exec", "-t", agentId, "--relay", relay.BaseUrl, "--no-stdin", "--", fixture.PythonExecutable, "-c", "print('reconnected-ok')"],
                validCallerEnv);
            Assert.Equal(0, afterRestart.ExitCode);
            Assert.Equal("reconnected-ok", afterRestart.Stdout.Trim());

            // 7. Audit log written under <agentHome>/data/mirror/audit.jsonl with zero secret leakage
            var auditPath = Path.Combine(agentHome, "data", "mirror", "audit.jsonl");
            Assert.True(File.Exists(auditPath), $"Expected audit log at '{auditPath}'.");
            var auditRaw = await File.ReadAllTextAsync(auditPath);
            Assert.DoesNotContain("device-private-key", auditRaw, StringComparison.Ordinal);
            Assert.DoesNotContain(callerToken, auditRaw, StringComparison.Ordinal);
            Assert.DoesNotContain(wrongCallerToken, auditRaw, StringComparison.Ordinal);

            var auditLines = auditRaw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.True(auditLines.Length >= 4, $"Expected at least 4 audit records, got {auditLines.Length}.");

            var outcomes = new List<string>();
            foreach (var line in auditLines)
            {
                using var doc = JsonDocument.Parse(line);
                outcomes.Add(doc.RootElement.GetProperty("outcome").GetString()!);
            }

            Assert.Contains("caller_auth_failed", outcomes);
            Assert.Contains("timed_out", outcomes);
            Assert.Contains("completed", outcomes);
        }
        finally
        {
            await relay.DisposeAsync();
        }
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
                // Process no longer exists.
                return;
            }
            catch (InvalidOperationException)
            {
                return;
            }

            await Task.Delay(100).ConfigureAwait(false);
        }

        Assert.Fail($"Grandchild process {pid} was still running after timeout termination.");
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

            await Task.Delay(250).ConfigureAwait(false);
        }

        Assert.Fail(failureMessage);
    }
}
