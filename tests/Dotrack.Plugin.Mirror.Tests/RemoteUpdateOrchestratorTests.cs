using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Abstractions.Security;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.ControlPlane;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Exec;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Relay;
using Dotrack.Plugin.Mirror.Security;
using Dotrack.Plugin.Mirror.Tests.TestHelpers;
using Dotrack.Plugin.Mirror.Transfer;
using Dotrack.Plugin.Mirror.Update;
using Xunit;

namespace Dotrack.Plugin.Mirror.Tests;

public sealed class RemoteUpdateOrchestratorTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(),
        "dotrack-mirror-remote-update-tests",
        Guid.NewGuid().ToString("N"));

    public RemoteUpdateOrchestratorTests()
    {
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            try
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    [Fact]
    public void LegacyRemoteUpdateScriptBuilder_GeneratesSafeScriptsAndFourTierLauncher()
    {
        var winReq = new LegacyRemoteUpdateScriptRequest
        {
            UpdateId = "u1",
            Os = "windows",
            Rid = "win-x64",
            TargetVersion = "0.2.8",
            RemoteArchivePath = ".dotrack-mirror-update-u1/dotrack-plugin-mirror-0.2.8-win-x64.zip",
            ExpectedSha256 = "abcdef0123456789",
            RemoteStageDir = ".dotrack-mirror-update-u1",
            HostingMode = "service",
            ServiceName = "DotrackMirrorAgent-default",
            ServiceDefinitionPath = @"C:\Users\u\AppData\Local\dotrack\data\mirror\service\run-agent-default.cmd",
            MigrateRelayUrl = "https://relay.example.invalid",
        };
        var ps = LegacyRemoteUpdateScriptBuilder.BuildWindowsUpdaterScript(
            winReq,
            "DotrackMirrorLegacyUpdate-u1",
            ".dotrack-mirror-update-u1/update-u1.ps1",
            ".dotrack-mirror-update-u1/task-update-u1.xml");
        Assert.Contains("DOTRACK_HOME = $precheckHome", ps, StringComparison.Ordinal);
        Assert.Contains("$LASTEXITCODE -ne 0", ps, StringComparison.Ordinal);
        Assert.Contains("$serviceStopped = $true", ps, StringComparison.Ordinal);
        Assert.Contains("Restore-Backup", ps, StringComparison.Ordinal);
        Assert.Contains("schtasks /Delete /F /TN", ps, StringComparison.Ordinal);
        Assert.Contains("mirror:relayUrl", ps, StringComparison.Ordinal);
        Assert.Contains("$serviceDefPath", ps, StringComparison.Ordinal);
        Assert.Contains("run-agent-default.cmd", ps, StringComparison.Ordinal);

        var xml = LegacyRemoteUpdateScriptBuilder.BuildWindowsTaskXml(
            "u1",
            @"C:\Users\alice\.dotrack-mirror-update-u1\update-u1.ps1",
            @"C:\Users\alice\.dotrack-mirror-update-u1");
        Assert.Contains("encoding=\"UTF-16\"", xml, StringComparison.Ordinal);
        Assert.Contains("conhost.exe", xml, StringComparison.Ordinal);
        Assert.Contains("--headless", xml, StringComparison.Ordinal);
        Assert.Contains("<ExecutionTimeLimit>PT10M</ExecutionTimeLimit>", xml, StringComparison.Ordinal);
        Assert.Contains("<WorkingDirectory>C:\\Users\\alice\\.dotrack-mirror-update-u1</WorkingDirectory>", xml, StringComparison.Ordinal);
        var xmlPwsh = LegacyRemoteUpdateScriptBuilder.BuildWindowsTaskXml(
            "u1",
            @"C:\Users\alice\.dotrack-mirror-update-u1\update-u1.ps1",
            @"C:\Users\alice\.dotrack-mirror-update-u1",
            "pwsh.exe");
        Assert.Contains("--headless pwsh.exe -NoProfile", xmlPwsh, StringComparison.Ordinal);
        Assert.Contains("$PSNativeCommandUseErrorActionPreference = $false", ps, StringComparison.Ordinal);
        Assert.Contains("defaults\\config.json", ps, StringComparison.Ordinal);
        Assert.Contains("$completed = $true", ps, StringComparison.Ordinal);

        var macReq = winReq with { Os = "macos", Rid = "osx-arm64", InstallKind = "bundled_versioned_symlink", ServiceDefinitionPath = "/Users/u/Library/LaunchAgents/io.dotrack.mirror.agent.default.plist", Prune = true };
        var macSh = LegacyRemoteUpdateScriptBuilder.BuildPosixUpdateScript(macReq);
        Assert.DoesNotContain('\r', macSh);
        Assert.Contains("com.apple.quarantine", macSh, StringComparison.Ordinal);
        Assert.Contains("plutil -lint", macSh, StringComparison.Ordinal);
        Assert.Contains("launchctl bootout", macSh, StringComparison.Ordinal);
        Assert.Contains("launchctl kickstart -k", macSh, StringComparison.Ordinal);
        Assert.Contains("launchctl load -w", macSh, StringComparison.Ordinal);
        Assert.Contains("PRUNE=1", macSh, StringComparison.Ordinal);
        Assert.Contains("defaults/config.json", macSh, StringComparison.Ordinal);
        Assert.Contains("os.path.realpath", macSh, StringComparison.Ordinal);
        Assert.Contains("readlink -f", macSh, StringComparison.Ordinal);
        Assert.Contains("Cwd=abs_path", macSh, StringComparison.Ordinal);
        Assert.Contains("\"$NEW_DIR\" != \"$OLD_APP_DIR\"", macSh, StringComparison.Ordinal);

        var linuxReq = winReq with { Os = "linux", Rid = "linux-x64", InstallKind = "bundled_versioned_symlink", ServiceName = "dotrack-mirror-agent-default.service" };
        var linuxSh = LegacyRemoteUpdateScriptBuilder.BuildPosixUpdateScript(linuxReq);
        Assert.DoesNotContain('\r', linuxSh);
        Assert.DoesNotContain("trap rollback ERR", linuxSh, StringComparison.Ordinal);
        Assert.Contains("do_swap()", linuxSh, StringComparison.Ordinal);
        Assert.Contains("os.path.realpath", linuxSh, StringComparison.Ordinal);
        Assert.Contains("\"$NEW_DIR\" != \"$OLD_APP_DIR\"", linuxSh, StringComparison.Ordinal);
        Assert.Contains("systemctl --user daemon-reload", linuxSh, StringComparison.Ordinal);
        Assert.Contains("systemctl --user restart", linuxSh, StringComparison.Ordinal);

        var winRestartPs = LegacyRemoteUpdateScriptBuilder.BuildWindowsDetachedRestartScript(
            "u1", "DotrackMirrorLegacyRestart-u1", @"C:\tmp\restart-u1.ps1", @"C:\tmp\task-restart-u1.xml",
            "DotrackMirrorAgent-default", @"C:\tmp", serviceDefinitionPath: @"C:\Users\u\run-agent-default.cmd");
        Assert.Contains("$LASTEXITCODE -ne 0", winRestartPs, StringComparison.Ordinal);
        Assert.Contains("run-agent-default.cmd", winRestartPs, StringComparison.Ordinal);

        var posixRestartSh = LegacyRemoteUpdateScriptBuilder.BuildPosixDetachedRestartScript(
            "u1", "linux", "service", "dotrack-mirror-agent-default.service", null, "default", ".dotrack-mirror-update-u1");
        Assert.DoesNotContain('\r', posixRestartSh);
        Assert.Contains("systemctl --user restart", posixRestartSh, StringComparison.Ordinal);

        var launcher = LegacyRemoteUpdateScriptBuilder.BuildPosixDetachedLaunchArgv(".dotrack-mirror-update-u1/update-u1.sh");
        Assert.Equal("/bin/sh", launcher[0]);
        Assert.Equal("-c", launcher[1]);
        Assert.Contains("setsid", launcher[2], StringComparison.Ordinal);
        Assert.Contains("python3", launcher[2], StringComparison.Ordinal);
        Assert.Contains("perl", launcher[2], StringComparison.Ordinal);
        Assert.Contains("nohup", launcher[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task RemoteUpdateTransport_BuffersOutputSilentlyAndRetriesOnE2eeRequired()
    {
        var ctx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var identityStore = new DeviceIdentityStore();
        var init = identityStore.EnsureInitialized(ctx.Paths.DataDirectory, ctx.Secrets, new DeviceInitOptions { AllowCleartextFallback = true });
        var trustStore = new TrustedDeviceStore();
        var agentKp = Ed25519DeviceCrypto.GenerateKeyPair();
        trustStore.SavePairedTarget(ctx.Paths.DataDirectory, new PairedTargetRecord
        {
            AgentId = "agent-e2ee",
            RelayUrl = "https://relay.example.invalid",
            GrantId = "grant-1",
            ClientDeviceId = init.Identity.DeviceId,
            DeviceFingerprint = init.Identity.Fingerprint,
            AgentDeviceId = "agent-dev-1",
            AgentPublicKey = agentKp.PublicKeyBase64Url,
            AgentFingerprint = agentKp.Fingerprint,
            Alias = "box",
            PairedAt = DateTimeOffset.UtcNow.ToString("O"),
        });

        var execAttempts = 0;
        var secondAttemptHadE2ee = false;
        ctx.Secrets.SetSecret(
            MirrorProtocolConstants.SecretStoreScope,
            MirrorSecretKeys.BuildDeviceGrantTokenKey("agent-e2ee"),
            "mdt_cached_grant_token",
            new SecretStoreOptions { AllowClearTextFallback = true });

        var connector = new FakeWsConnector(async (uri, ct) =>
        {
            var attempt = Interlocked.Increment(ref execAttempts);
            var (client, server) = InMemoryWebSocket.CreatePair();
            _ = Task.Run(async () =>
            {
                var serverChannel = new MirrorWebSocketFrameChannel(server);
                // Read EXEC_OPEN
                var openFrame = await serverChannel.ReceiveFrameAsync(ct);
                if (attempt == 1)
                {
                    await serverChannel.SendFrameAsync(
                        MirrorFrame.CreateJson(MirrorFrameType.StreamReset, 1, MirrorFrameFlags.Fin, new StreamResetPayload
                        {
                            Code = MirrorErrorCodes.E2eeRequired,
                            Reason = "E2EE required",
                        }),
                        ct);
                }
                else
                {
                    var openPayload = openFrame?.DecodeJsonPayload<ExecOpenPayload>();
                    secondAttemptHadE2ee = openPayload?.E2ee is not null;
                    await serverChannel.SendFrameAsync(
                        MirrorFrame.CreateJson(MirrorFrameType.StreamReset, 1, MirrorFrameFlags.Fin, new StreamResetPayload
                        {
                            Code = MirrorErrorCodes.E2eeHandshakeFailed,
                            Reason = "verified retry sent e2ee",
                        }),
                        ct);
                }
            }, ct);
            return await Task.FromResult(new MirrorWebSocketFrameChannel(client));
        });

        var transport = new MirrorRemoteUpdateTransport(
            new MirrorPingService(connector),
            new MirrorExecRunner(connector),
            new MirrorFileTransferRunner(connector),
            identityStore,
            trustStore);

        var target = new RemoteTargetDescriptor(
            "agent-e2ee",
            "box",
            new Uri("https://relay.example.invalid"),
            trustStore.TryGetPairedTarget(ctx.Paths.DataDirectory, "agent-e2ee"),
            []);

        var outcome = await transport.ExecAsync(target, ctx, ["dotrack", "--version"]);
        // Outer stdout/stderr MUST stay completely untouched (zero pollution)!
        Assert.Empty(ctx.OutputWriter.StdoutText);
        Assert.Empty(ctx.OutputWriter.StderrText);
        Assert.Equal(2, execAttempts); // first attempt hit e2ee_required, auto-retried with UseE2ee=true!
        Assert.True(secondAttemptHadE2ee);
        Assert.Equal(MirrorErrorCodes.E2eeHandshakeFailed, outcome.ErrorCode);
    }

    [Fact]
    public async Task Orchestrator_SingleHost_DirectPull_VerifiesGenerationAndDoctor()
    {
        var (ctx, trustStore) = SetupControllerWithHosts(("linux-1", "box1", "https://relay.example.invalid", []));
        var transport = new FakeRemoteTransport();
        var pingCount = 0;
        transport.OnPing = (t, _) =>
        {
            pingCount++;
            return new RemotePingOutcome(true, true, Generation: pingCount == 1 ? 5 : 6, null, null);
        };
        transport.OnExec = (t, argv) => HandleStandardModernHost(argv, oldVersion: "0.2.7", newVersion: "0.2.8", pingCount > 1, directPullOk: true);

        var orchestrator = CreateOrchestrator(transport, new FakeBundleManager(), new FakeClientControlPlane(trustStore, ctx.Paths.DataDirectory), trustStore);
        var batch = await orchestrator.ExecuteAsync(new RemoteUpdateRequest { TargetSelector = "box1", Version = "0.2.8" }, ctx);

        Assert.True(batch.Ok);
        Assert.Equal("remote", batch.Mode);
        var item = Assert.Single(batch.Results);
        Assert.True(item.Ok);
        Assert.Equal("updated", item.Status);
        Assert.Equal("direct_pull", item.DistributionMode);
        Assert.Equal(5, item.GenerationBefore);
        Assert.Equal(6, item.GenerationAfter);
        Assert.True(item.DoctorHealthy);
        Assert.Equal("0.2.8", item.ToVersion);
        Assert.Empty(transport.PushedFiles);
    }

    [Fact]
    public async Task Orchestrator_SingleHost_Offline_FailsWithAgentOffline()
    {
        var (ctx, trustStore) = SetupControllerWithHosts(("linux-1", "box1", "https://relay.example.invalid", []));
        var transport = new FakeRemoteTransport
        {
            OnPing = (_, _) => new RemotePingOutcome(false, false, 0, MirrorErrorCodes.AgentOffline, "offline"),
        };

        var orchestrator = CreateOrchestrator(transport, new FakeBundleManager(), new FakeClientControlPlane(trustStore, ctx.Paths.DataDirectory), trustStore);
        var batch = await orchestrator.ExecuteAsync(new RemoteUpdateRequest { TargetSelector = "box1", Version = "0.2.8" }, ctx);

        Assert.False(batch.Ok);
        var item = Assert.Single(batch.Results);
        Assert.False(item.Ok);
        Assert.Equal("failed", item.Status);
        Assert.Equal(MirrorErrorCodes.AgentOffline, item.ErrorCode);
    }

    [Fact]
    public async Task Orchestrator_DirectPullFailure_FallsBackToPushWithSkipPrecheckTrueAndCleansUp()
    {
        var (ctx, trustStore) = SetupControllerWithHosts(("linux-1", "box1", "https://relay.example.invalid", []));
        var bundleMgr = new FakeBundleManager();
        var transport = new FakeRemoteTransport();
        var pingCount = 0;
        transport.OnPing = (_, _) =>
        {
            pingCount++;
            return new RemotePingOutcome(true, true, pingCount == 1 ? 10 : 11, null, null);
        };
        transport.OnExec = (_, argv) =>
        {
            if (argv is ["dotrack", "mirror", "update", "--local", "--version", ..])
            {
                return new RemoteExecOutcome(true, 255, """{"ok":false,"errorCode":"download_failed","message":"network blocked"}""", string.Empty, null, null);
            }

            if (argv is ["dotrack", "mirror", "update", "--local", "--archive", ..])
            {
                return new RemoteExecOutcome(true, 0, """{"ok":true,"status":"scheduled","restartTriggered":true,"message":"scheduled"}""", string.Empty, null, null);
            }

            return HandleStandardModernHost(argv, "0.2.7", "0.2.8", pingCount > 1, directPullOk: false);
        };

        var orchestrator = CreateOrchestrator(transport, bundleMgr, new FakeClientControlPlane(trustStore, ctx.Paths.DataDirectory), trustStore);
        var batch = await orchestrator.ExecuteAsync(new RemoteUpdateRequest { TargetSelector = "box1", Version = "0.2.8" }, ctx);

        Assert.True(batch.Ok);
        var item = Assert.Single(batch.Results);
        Assert.Equal("updated", item.Status);
        Assert.Equal("controller_push", item.DistributionMode);
        Assert.NotNull(bundleMgr.LastStageRequest);
        Assert.True(bundleMgr.LastStageRequest!.SkipPrecheck);
        Assert.Equal("linux-x64", bundleMgr.LastStageRequest.RidOverride);
        var push = Assert.Single(transport.PushedFiles);
        Assert.StartsWith(".dotrack-mirror-update-", push.RemotePath, StringComparison.Ordinal);
        Assert.Contains(transport.ExecCalls, c => c.Argv is ["rm", "-rf", _]);
    }

    [Fact]
    public async Task Orchestrator_LegacyHost_PushesArchiveAndScript_AndVerifiesReconnect()
    {
        var (ctx, trustStore) = SetupControllerWithHosts(("win-1", "winbox", "https://relay.example.invalid", []));
        var bundleMgr = new FakeBundleManager();
        var capturedXml = string.Empty;
        var capturedPs = string.Empty;
        var transport = new FakeRemoteTransport
        {
            OnPush = (_, localPath, relRemotePath) =>
            {
                if (relRemotePath.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                {
                    capturedXml = File.ReadAllText(localPath, Encoding.Unicode);
                }
                else if (relRemotePath.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase))
                {
                    capturedPs = File.ReadAllText(localPath, Encoding.UTF8);
                }

                var canonical = @"C:\Users\winbox\" + relRemotePath.Replace('/', '\\');
                return new RemoteFilePushOutcome(true, 1024, "sha256hex", null, null, canonical);
            },
        };
        var pingCount = 0;
        transport.OnPing = (_, _) =>
        {
            pingCount++;
            return new RemotePingOutcome(true, true, pingCount == 1 ? 1 : 2, null, null);
        };
        transport.OnExec = (_, argv) =>
        {
            if (argv is ["dotrack", "mirror", "update", "--help"])
            {
                return new RemoteExecOutcome(true, 2, string.Empty, "Unknown command 'update'", null, null);
            }

            if (argv is ["dotrack", "mirror", "service", "status", "--output", "json"])
            {
                return new RemoteExecOutcome(true, 0, """{"platform":"windows","hostingMode":"service","agentAlive":true,"installed":true,"serviceRunning":true,"serviceName":"DotrackMirrorAgent-default"}""", string.Empty, null, null);
            }

            if (argv is ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", "[System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture"])
            {
                return new RemoteExecOutcome(true, 0, "X64\n", string.Empty, null, null);
            }

            if (argv is ["schtasks", ..])
            {
                return new RemoteExecOutcome(true, 0, "SUCCESS", string.Empty, null, null);
            }

            return HandleStandardModernHost(argv, "0.2.6", "0.2.8", pingCount > 1, directPullOk: false);
        };

        var orchestrator = CreateOrchestrator(transport, bundleMgr, new FakeClientControlPlane(trustStore, ctx.Paths.DataDirectory), trustStore);
        var batch = await orchestrator.ExecuteAsync(new RemoteUpdateRequest { TargetSelector = "winbox", Version = "0.2.8" }, ctx);

        Assert.True(batch.Ok);
        var item = Assert.Single(batch.Results);
        Assert.Equal("updated", item.Status);
        Assert.Equal("legacy_push", item.DistributionMode);
        Assert.False(item.SupportsMirrorUpdate);
        Assert.True(bundleMgr.LastStageRequest!.SkipPrecheck);
        Assert.Equal("win-x64", bundleMgr.LastStageRequest.RidOverride);
        // Pushed archive + .ps1 + .xml, using canonical absolute Windows paths in XML/PS1/schtasks
        Assert.Equal(3, transport.PushedFiles.Count);
        Assert.Contains(@"C:\Users\winbox\.dotrack-mirror-update-", capturedXml, StringComparison.Ordinal);
        Assert.Contains("<WorkingDirectory>C:\\Users\\winbox\\.dotrack-mirror-update-", capturedXml, StringComparison.Ordinal);
        Assert.Contains(@"C:\Users\winbox\.dotrack-mirror-update-", capturedPs, StringComparison.Ordinal);
        Assert.Contains(transport.ExecCalls, c => c.Argv is ["schtasks", "/Create", "/F", "/TN", _, "/XML", var xmlPath] && xmlPath.StartsWith(@"C:\Users\winbox\", StringComparison.Ordinal));
        Assert.Contains(transport.ExecCalls, c => c.Argv is ["schtasks", "/Run", "/TN", _]);
    }

    [Fact]
    public async Task Orchestrator_LegacyHost_NoRestart_DefersStageCleanup_AndCrossOsPathHelpersWork()
    {
        // Cross-OS remote path helper coverage
        Assert.Equal(@"C:\Tools\dotrack", RemoteUpdateOrchestrator.GetRemoteParentDirectory(@"C:\Tools\dotrack\dotrack.exe", "windows"));
        Assert.Equal(@"C:\", RemoteUpdateOrchestrator.GetRemoteParentDirectory(@"C:\dotrack.exe", "windows"));
        Assert.Equal("/opt/dotrack", RemoteUpdateOrchestrator.GetRemoteParentDirectory("/opt/dotrack/dotrack", "linux"));
        Assert.Equal(@"C:\Users\a\update.ps1", RemoteUpdateOrchestrator.CombineRemotePath(@"C:\Users\a\", "update.ps1", "windows"));
        Assert.Equal("/tmp/stage/update.sh", RemoteUpdateOrchestrator.CombineRemotePath("/tmp/stage/", "update.sh", "linux"));

        // System.CommandLine parent-help fallback on older versions (< 0.2.8) exits 0 with 'dotrack mirror [command]'
        Assert.False(RemoteUpdateOrchestrator.ParseSupportsMirrorUpdateHelp(
            new RemoteExecOutcome(true, 0, "Usage:\r\n  dotrack mirror [command] [options]\r\nCommands:\r\n  up\r\n", string.Empty, null, null)));
        Assert.True(RemoteUpdateOrchestrator.ParseSupportsMirrorUpdateHelp(
            new RemoteExecOutcome(true, 0, "Usage:\r\n  dotrack mirror update [options]\r\n  --local\r\n  --archive\r\n", string.Empty, null, null)));

        var (ctx, trustStore) = SetupControllerWithHosts(("win-1", "winbox", "https://relay.example.invalid", []));
        var transport = new FakeRemoteTransport
        {
            OnPing = (_, _) => new RemotePingOutcome(true, true, 1, null, null),
            OnPush = (_, _, rel) => new RemoteFilePushOutcome(true, 1024, "sha", null, null, @"C:\Users\winbox\" + rel.Replace('/', '\\')),
            OnExec = (_, argv) =>
            {
                if (argv is ["dotrack", "mirror", "update", "--help"])
                {
                    return new RemoteExecOutcome(true, 2, string.Empty, "Unknown command", null, null);
                }

                if (argv is ["dotrack", "mirror", "service", "status", "--output", "json"])
                {
                    return new RemoteExecOutcome(true, 0, """{"platform":"windows","hostingMode":"service","agentAlive":true,"installed":true,"serviceRunning":true,"serviceName":"DotrackMirrorAgent-default"}""", string.Empty, null, null);
                }

                if (argv is ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", "[System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture"])
                {
                    return new RemoteExecOutcome(true, 0, "X64\n", string.Empty, null, null);
                }

                if (argv is ["schtasks", ..])
                {
                    return new RemoteExecOutcome(true, 0, "SUCCESS", string.Empty, null, null);
                }

                return HandleStandardModernHost(argv, "0.2.6", "0.2.8", false, directPullOk: false);
            },
        };

        var orchestrator = CreateOrchestrator(transport, new FakeBundleManager(), new FakeClientControlPlane(trustStore, ctx.Paths.DataDirectory), trustStore);
        var batch = await orchestrator.ExecuteAsync(
            new RemoteUpdateRequest { TargetSelector = "winbox", Version = "0.2.8", NoRestart = true },
            ctx);

        Assert.True(batch.Ok);
        var item = Assert.Single(batch.Results);
        Assert.Equal("scheduled", item.Status);
        // MUST NOT prematurely delete the remote stage dir while the detached legacy task is running!
        Assert.DoesNotContain(transport.ExecCalls, c => c.Argv.Any(a => a.Contains("Remove-Item", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Orchestrator_LegacyInstalledPlugin_DelegatesOnlineAndNupkg_RejectsBundleArchive()
    {
        var (ctx, trustStore) = SetupControllerWithHosts(("lin-rb", "rb-host", "https://relay.example.invalid", []));

        // 1. Online legacy Route B -> executes 'dotrack plugin upgrade' (NO bundle download!), schedules detached restart, verifies reconnect, returns HostUpgradeHint
        var bundleMgr1 = new FakeBundleManager();
        var pingCount = 0;
        var transport1 = new FakeRemoteTransport
        {
            OnPing = (_, _) =>
            {
                pingCount++;
                return new RemotePingOutcome(true, true, pingCount == 1 ? 4 : 5, null, null);
            },
            OnPush = (_, _, rel) => new RemoteFilePushOutcome(true, 256, "sha", null, null, "/home/user/" + rel),
            OnExec = (_, argv) =>
            {
                if (argv is ["dotrack", "mirror", "update", "--help"])
                {
                    return new RemoteExecOutcome(true, 2, string.Empty, "Unknown command 'update'", null, null);
                }

                if (argv is ["dotrack", "plugin", "list", "--output", "json"])
                {
                    var ver = pingCount > 1 ? "0.2.8" : "0.2.6";
                    return new RemoteExecOutcome(true, 0, $$"""{"plugins":[{"id":"dotrack-plugin-mirror","version":"{{ver}}","installKind":"installed","enabled":true}]}""", string.Empty, null, null);
                }

                if (argv is ["dotrack", "plugin", "upgrade", "dotrack-plugin-mirror", "--version", "0.2.8"])
                {
                    return new RemoteExecOutcome(true, 0, "Upgraded dotrack-plugin-mirror to 0.2.8", string.Empty, null, null);
                }

                return HandleStandardModernHost(argv, "0.2.6", "0.2.8", pingCount > 1, directPullOk: false);
            },
        };

        var orch1 = CreateOrchestrator(transport1, bundleMgr1, new FakeClientControlPlane(trustStore, ctx.Paths.DataDirectory), trustStore);
        var onlineBatch = await orch1.ExecuteAsync(new RemoteUpdateRequest { TargetSelector = "rb-host", Version = "0.2.8" }, ctx);

        Assert.True(onlineBatch.Ok);
        var onlineItem = Assert.Single(onlineBatch.Results);
        Assert.Equal("updated", onlineItem.Status);
        Assert.Equal("installed_plugin", onlineItem.InstallKind);
        Assert.Equal("direct_pull", onlineItem.DistributionMode);
        Assert.Equal(5, onlineItem.GenerationAfter);
        Assert.Contains("dotnet tool update -g Dotrack.Host", onlineItem.HostUpgradeHint, StringComparison.Ordinal);
        // MUST NOT download a portable bundle archive for Route B!
        Assert.Null(bundleMgr1.LastStageRequest);
        Assert.Contains(transport1.ExecCalls, c => c.Argv is ["dotrack", "plugin", "upgrade", "dotrack-plugin-mirror", "--version", "0.2.8"]);
        // Detached POSIX restart script was pushed and launched
        Assert.Contains(transport1.PushedFiles, p => p.RemotePath.Contains("restart-", StringComparison.Ordinal));
        Assert.Contains(transport1.ExecCalls, c => c.Argv is ["/bin/sh", "-c", var s] && s.Contains("restart-", StringComparison.Ordinal));

        // 2. Offline .nupkg on legacy Route B -> pushes .nupkg and runs 'dotrack plugin install <canonical-path>'
        var nupkgPath = Path.Combine(_tempRoot, "dotrack-plugin-mirror.0.2.8.nupkg");
        File.WriteAllText(nupkgPath, "nupkg-bytes");
        var transport2 = new FakeRemoteTransport
        {
            OnPing = (_, _) => new RemotePingOutcome(true, true, 1, null, null),
            OnPush = (_, _, rel) => new RemoteFilePushOutcome(true, 512, "sha", null, null, "/home/user/" + rel),
            OnExec = (_, argv) =>
            {
                if (argv is ["dotrack", "mirror", "update", "--help"])
                {
                    return new RemoteExecOutcome(true, 2, string.Empty, "Unknown command 'update'", null, null);
                }

                if (argv is ["dotrack", "plugin", "list", "--output", "json"])
                {
                    return new RemoteExecOutcome(true, 0, """{"plugins":[{"id":"dotrack-plugin-mirror","version":"0.2.6","installKind":"installed","enabled":true}]}""", string.Empty, null, null);
                }

                if (argv is ["dotrack", "plugin", "install", var p] && p.EndsWith("dotrack-plugin-mirror.0.2.8.nupkg", StringComparison.Ordinal))
                {
                    return new RemoteExecOutcome(true, 0, "Installed", string.Empty, null, null);
                }

                return HandleStandardModernHost(argv, "0.2.6", "0.2.8", false, directPullOk: false);
            },
        };

        var orch2 = CreateOrchestrator(transport2, new FakeBundleManager(), new FakeClientControlPlane(trustStore, ctx.Paths.DataDirectory), trustStore);
        var nupkgBatch = await orch2.ExecuteAsync(
            new RemoteUpdateRequest { TargetSelector = "rb-host", ArchivePath = nupkgPath, NoRestart = true },
            ctx);

        Assert.True(nupkgBatch.Ok);
        var nupkgItem = Assert.Single(nupkgBatch.Results);
        Assert.Equal("delegated", nupkgItem.Status);
        Assert.Equal("legacy_push", nupkgItem.DistributionMode);
        Assert.Contains("dotnet tool update -g Dotrack.Host", nupkgItem.HostUpgradeHint, StringComparison.Ordinal);
        Assert.Contains(transport2.ExecCalls, c => c.Argv is ["dotrack", "plugin", "install", var p] && p.StartsWith("/home/user/.dotrack-mirror-update-", StringComparison.Ordinal));

        // 3. Offline bundle .tar.gz on legacy Route B -> immediately rejected with archive_invalid without pushing
        var bundleTarGz = Path.Combine(_tempRoot, "dotrack-plugin-mirror-0.2.8-linux-x64.tar.gz");
        File.WriteAllText(bundleTarGz, "tar-bytes");
        var transport3 = new FakeRemoteTransport
        {
            OnPing = (_, _) => new RemotePingOutcome(true, true, 1, null, null),
            OnExec = (_, argv) =>
            {
                if (argv is ["dotrack", "mirror", "update", "--help"])
                {
                    return new RemoteExecOutcome(true, 2, string.Empty, "Unknown command 'update'", null, null);
                }

                if (argv is ["dotrack", "plugin", "list", "--output", "json"])
                {
                    return new RemoteExecOutcome(true, 0, """{"plugins":[{"id":"dotrack-plugin-mirror","version":"0.2.6","installKind":"installed","enabled":true}]}""", string.Empty, null, null);
                }

                return HandleStandardModernHost(argv, "0.2.6", "0.2.8", false, directPullOk: false);
            },
        };

        var orch3 = CreateOrchestrator(transport3, new FakeBundleManager(), new FakeClientControlPlane(trustStore, ctx.Paths.DataDirectory), trustStore);
        var rejectBatch = await orch3.ExecuteAsync(new RemoteUpdateRequest { TargetSelector = "rb-host", ArchivePath = bundleTarGz }, ctx);

        Assert.False(rejectBatch.Ok);
        Assert.Equal(MirrorErrorCodes.ArchiveInvalid, Assert.Single(rejectBatch.Results).ErrorCode);
        Assert.Empty(transport3.PushedFiles);
    }

    [Fact]
    public async Task Orchestrator_Fleet_SkipsOfflineAndUpToDate_BoundsConcurrency_AndIsolatesFailures()
    {
        var (ctx, trustStore) = SetupControllerWithHosts(
            ("h-offline", "offline", "https://relay.example.invalid", ["prod"]),
            ("h-current", "current", "https://relay.example.invalid", ["prod"]),
            ("h-ok-1", "ok1", "https://relay.example.invalid", ["prod"]),
            ("h-ok-2", "ok2", "https://relay.example.invalid", ["prod"]),
            ("h-fail", "fail", "https://relay.example.invalid", ["prod"]));

        var active = 0;
        var maxActive = 0;
        var pingCounts = new ConcurrentDictionary<string, int>();
        var transport = new FakeRemoteTransport();
        transport.OnPing = (t, _) =>
        {
            if (t.AgentId == "h-offline")
            {
                return new RemotePingOutcome(false, false, 0, MirrorErrorCodes.AgentOffline, "offline");
            }

            var c = pingCounts.AddOrUpdate(t.AgentId, 1, (_, prev) => prev + 1);
            return new RemotePingOutcome(true, true, c == 1 ? 1 : 2, null, null);
        };
        transport.OnExec = (t, argv) =>
        {
            var cur = Interlocked.Increment(ref active);
            try
            {
                int prevMax;
                do
                {
                    prevMax = Volatile.Read(ref maxActive);
                } while (cur > prevMax && Interlocked.CompareExchange(ref maxActive, cur, prevMax) != prevMax);

                if (t.AgentId == "h-current")
                {
                    return HandleStandardModernHost(argv, "0.2.8", "0.2.8", false, true);
                }

                if (t.AgentId == "h-fail" && argv is ["dotrack", "mirror", "update", "--local", "--version", ..])
                {
                    return new RemoteExecOutcome(true, 255, """{"ok":false,"errorCode":"update_precheck_failed","message":"boom"}""", string.Empty, null, null);
                }

                var restarted = pingCounts.TryGetValue(t.AgentId, out var p) && p > 1;
                return HandleStandardModernHost(argv, "0.2.7", "0.2.8", restarted, true);
            }
            finally
            {
                Interlocked.Decrement(ref active);
            }
        };

        var orchestrator = CreateOrchestrator(transport, new FakeBundleManager(), new FakeClientControlPlane(trustStore, ctx.Paths.DataDirectory), trustStore);
        var batch = await orchestrator.ExecuteAsync(
            new RemoteUpdateRequest { All = true, TagFilter = "prod", Version = "0.2.8", Concurrency = 2 },
            ctx);

        Assert.False(batch.Ok); // h-fail failed
        Assert.True(maxActive <= 2);
        Assert.Equal(5, batch.Summary.Total);
        Assert.Equal(2, batch.Summary.Updated);
        Assert.Equal(1, batch.Summary.SkippedOffline);
        Assert.Equal(1, batch.Summary.SkippedUpToDate);
        Assert.Equal(1, batch.Summary.Failed);
        Assert.True(batch.Results.Single(r => r.AgentId == "h-offline").Ok);
        Assert.Equal("skipped_offline", batch.Results.Single(r => r.AgentId == "h-offline").Status);
    }

    [Fact]
    public async Task Orchestrator_Check_DryRun_ArchiveMismatch_Linked_PolicyDenied_AndVerifyTimeout()
    {
        var (ctx, trustStore) = SetupControllerWithHosts(("linux-1", "box", "https://relay.example.invalid", []));
        var transport = new FakeRemoteTransport();
        transport.OnPing = (_, _) => new RemotePingOutcome(true, true, 3, null, null);
        transport.OnExec = (_, argv) => HandleStandardModernHost(argv, "0.2.7", "0.2.8", false, true);

        var orchestrator = CreateOrchestrator(transport, new FakeBundleManager(), new FakeClientControlPlane(trustStore, ctx.Paths.DataDirectory), trustStore);

        // 1. Check mode (zero writes)
        var check = await orchestrator.ExecuteAsync(new RemoteUpdateRequest { TargetSelector = "box", Check = true, Version = "0.2.8" }, ctx);
        Assert.True(check.Ok);
        Assert.Equal("check", check.Mode);
        Assert.Equal("update_available", Assert.Single(check.Results).Status);
        Assert.Empty(transport.PushedFiles);

        // 2. DryRun mode (zero writes)
        var dry = await orchestrator.ExecuteAsync(new RemoteUpdateRequest { TargetSelector = "box", DryRun = true, Version = "0.2.8" }, ctx);
        Assert.True(dry.Ok);
        Assert.Equal("dry_run", dry.Mode);
        Assert.Equal("direct_pull", Assert.Single(dry.Results).DistributionMode);

        // 3. Offline archive RID mismatch
        var wrongRidZip = Path.Combine(_tempRoot, "dotrack-plugin-mirror-0.2.8-win-x64.zip");
        File.WriteAllText(wrongRidZip, "zip");
        var mismatch = await orchestrator.ExecuteAsync(new RemoteUpdateRequest { TargetSelector = "box", ArchivePath = wrongRidZip }, ctx);
        Assert.False(mismatch.Ok);
        Assert.Equal(MirrorErrorCodes.ArchiveInvalid, Assert.Single(mismatch.Results).ErrorCode);

        // 4. Verify timeout with rolledBack read from remote update-state.json (checks DOTRACK_HOME/data and macOS path too)
        var capturedStateProbeScript = string.Empty;
        transport.OnExec = (_, argv) =>
        {
            if (argv is ["/bin/sh", "-c", var script] && script.Contains("update-state.json", StringComparison.Ordinal))
            {
                capturedStateProbeScript = script;
                return new RemoteExecOutcome(true, 0, """{"rolledBack":true,"errorMessage":"bad binary"}""", string.Empty, null, null);
            }

            return HandleStandardModernHost(argv, "0.2.7", "0.2.8", false, true);
        };
        var timeoutRes = await orchestrator.ExecuteAsync(
            new RemoteUpdateRequest { TargetSelector = "box", Version = "0.2.8", VerifyTimeoutSeconds = 5 },
            ctx);
        Assert.False(timeoutRes.Ok);
        var tItem = Assert.Single(timeoutRes.Results);
        Assert.Equal(MirrorErrorCodes.UpdateVerifyTimeout, tItem.ErrorCode);
        Assert.True(tItem.RolledBack);
        Assert.Contains("DOTRACK_HOME/data/mirror/update-state.json", capturedStateProbeScript, StringComparison.Ordinal);
        Assert.Contains("Library/Application Support/dotrack/data/mirror/update-state.json", capturedStateProbeScript, StringComparison.Ordinal);

        // 5. Linked plugin blocked
        transport.OnExec = (_, argv) =>
            argv is ["dotrack", "plugin", "list", "--output", "json"]
                ? new RemoteExecOutcome(true, 0, """{"plugins":[{"id":"dotrack-plugin-mirror","version":"0.2.7","installKind":"linked","enabled":true}]}""", string.Empty, null, null)
                : HandleStandardModernHost(argv, "0.2.7", "0.2.8", false, true);
        var linked = await orchestrator.ExecuteAsync(new RemoteUpdateRequest { TargetSelector = "box", Version = "0.2.8" }, ctx);
        Assert.Equal(MirrorErrorCodes.LinkedPluginBlocked, Assert.Single(linked.Results).ErrorCode);

        // 6. Policy denied yields actionable message
        transport.OnExec = (_, argv) =>
            new RemoteExecOutcome(false, null, string.Empty, string.Empty, MirrorErrorCodes.PolicyDenied, "blocked");
        var policy = await orchestrator.ExecuteAsync(new RemoteUpdateRequest { TargetSelector = "box", Version = "0.2.8" }, ctx);
        Assert.Equal(MirrorErrorCodes.PolicyDenied, Assert.Single(policy.Results).ErrorCode);
        Assert.Contains("policy denied", policy.Results[0].ErrorMessage, StringComparison.OrdinalIgnoreCase);

        // 7. Invalid concurrency throws CommandUsageException
        await Assert.ThrowsAsync<CommandUsageException>(() =>
            orchestrator.ExecuteAsync(new RemoteUpdateRequest { All = true, Concurrency = 0 }, ctx));
        await Assert.ThrowsAsync<CommandUsageException>(() =>
            orchestrator.ExecuteAsync(new RemoteUpdateRequest { All = true, Concurrency = 9 }, ctx));
    }

    [Fact]
    public async Task ExecuteAsync_DetectsRolledBackRemoteUpdateStateAfterReconnect_EvenOnForceSameVersion()
    {
        var (ctx, trustStore) = SetupControllerWithHosts(("win-box", "winbox", "https://relay.example.com", []));
        var transport = new FakeRemoteTransport();
        var pingCount = 0;
        transport.OnPing = (_, _) =>
        {
            pingCount++;
            return new RemotePingOutcome(true, true, pingCount == 1 ? 14 : 15, null, null);
        };
        transport.OnExec = (_, argv) =>
        {
            if (argv is ["dotrack", "mirror", "update", "--local", ..])
            {
                return new RemoteExecOutcome(true, 0, """{"ok":true,"status":"scheduled","updateId":"upd-bom-1","restartTriggered":true,"message":"scheduled"}""", string.Empty, null, null);
            }

            if (argv is ["/bin/sh", "-c", var script] && script.Contains("update-state.json", StringComparison.Ordinal))
            {
                return new RemoteExecOutcome(true, 0, "\uFEFF{\"updateId\":\"upd-bom-1\",\"stage\":\"rolled_back\",\"rolledBack\":true,\"errorCode\":\"update_failed\",\"errorMessage\":\"path too long\"}", string.Empty, null, null);
            }

            return HandleStandardModernHost(argv, "0.2.8", "0.2.8", restarted: pingCount > 1, directPullOk: true);
        };

        var orchestrator = CreateOrchestrator(
            transport,
            new FakeBundleManager(),
            new FakeClientControlPlane(trustStore, ctx.Paths.DataDirectory),
            trustStore);

        var res = await orchestrator.ExecuteAsync(
            new RemoteUpdateRequest { TargetSelector = "winbox", Version = "0.2.8", Force = true, VerifyTimeoutSeconds = 10 },
            ctx);

        Assert.False(res.Ok);
        var item = Assert.Single(res.Results);
        Assert.Equal("failed", item.Status);
        Assert.True(item.RolledBack);
        Assert.Equal(15, item.GenerationAfter);
        Assert.Equal(MirrorErrorCodes.UpdateFailed, item.ErrorCode);
        Assert.Contains("path too long", item.ErrorMessage, StringComparison.Ordinal);
    }

    private RemoteUpdateOrchestrator CreateOrchestrator(
        IRemoteUpdateTransport transport,
        IMirrorBundleUpdateManager bundleManager,
        IClientControlPlane controlPlane,
        TrustedDeviceStore trustStore)
    {
        var clock = DateTimeOffset.UtcNow;
        return new RemoteUpdateOrchestrator(
            transport,
            bundleManager,
            controlPlane,
            trustStore,
            delayAsync: (d, _) => { clock += d; return Task.CompletedTask; },
            utcNow: () => clock);
    }

    private (FakeCommandContext Context, TrustedDeviceStore TrustStore) SetupControllerWithHosts(
        params (string AgentId, string Alias, string RelayUrl, string[] Tags)[] hosts)
    {
        var ctx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var trustStore = new TrustedDeviceStore();
        foreach (var (agentId, alias, relayUrl, tags) in hosts)
        {
            trustStore.SavePairedTarget(ctx.Paths.DataDirectory, new PairedTargetRecord
            {
                AgentId = agentId,
                Alias = alias,
                RelayUrl = relayUrl,
                GrantId = "grant-" + agentId,
                ClientDeviceId = "ctrl-1",
                DeviceFingerprint = "fp-ctrl",
                Tags = tags,
                PairedAt = DateTimeOffset.UtcNow.ToString("O"),
            });
        }

        return (ctx, trustStore);
    }

    private static RemoteExecOutcome HandleStandardModernHost(
        IReadOnlyList<string> argv,
        string oldVersion,
        string newVersion,
        bool restarted,
        bool directPullOk)
    {
        var currentVer = restarted ? newVersion : oldVersion;
        if (argv is ["dotrack", "--version"])
        {
            return new RemoteExecOutcome(true, 0, restarted ? "0.0.4\n" : "0.0.3\n", string.Empty, null, null);
        }

        if (argv is ["dotrack", "plugin", "list", "--output", "json"])
        {
            return new RemoteExecOutcome(true, 0, $$"""{"plugins":[{"id":"dotrack-plugin-mirror","version":"{{currentVer}}","installKind":"bundled","enabled":true}]}""", string.Empty, null, null);
        }

        if (argv is ["dotrack", "mirror", "service", "status", "--output", "json"])
        {
            return new RemoteExecOutcome(true, 0, """{"platform":"linux","hostingMode":"service","agentAlive":true,"installed":true,"serviceRunning":true,"serviceName":"dotrack-mirror-agent-default.service"}""", string.Empty, null, null);
        }

        if (argv is ["dotrack", "mirror", "update", "--help"])
        {
            return new RemoteExecOutcome(true, 0, "Usage: dotrack mirror update", string.Empty, null, null);
        }

        if (argv is ["uname", "-sm"])
        {
            return new RemoteExecOutcome(true, 0, "Linux x86_64\n", string.Empty, null, null);
        }

        if (argv is ["dotrack", "mirror", "update", "--local", ..])
        {
            return directPullOk
                ? new RemoteExecOutcome(true, 0, """{"ok":true,"status":"scheduled","restartTriggered":true,"message":"scheduled"}""", string.Empty, null, null)
                : new RemoteExecOutcome(true, 255, """{"ok":false,"errorCode":"download_failed","message":"unreachable"}""", string.Empty, null, null);
        }

        if (argv is ["dotrack", "doctor", "--skip-network", "--output", "json"])
        {
            return new RemoteExecOutcome(true, 0, """{"healthy":true}""", string.Empty, null, null);
        }

        if (argv is ["rm", "-rf", ..])
        {
            return new RemoteExecOutcome(true, 0, string.Empty, string.Empty, null, null);
        }

        return new RemoteExecOutcome(true, 0, string.Empty, string.Empty, null, null);
    }

    private sealed class FakeRemoteTransport : IRemoteUpdateTransport
    {
        public Func<RemoteTargetDescriptor, int, RemotePingOutcome>? OnPing { get; set; }
        public Func<RemoteTargetDescriptor, IReadOnlyList<string>, RemoteExecOutcome>? OnExec { get; set; }
        public Func<RemoteTargetDescriptor, string, string, RemoteFilePushOutcome>? OnPush { get; set; }
        public List<(RemoteTargetDescriptor Target, IReadOnlyList<string> Argv)> ExecCalls { get; } = [];
        public List<(RemoteTargetDescriptor Target, string LocalPath, string RemotePath)> PushedFiles { get; } = [];

        public Task<RemotePingOutcome> PingAsync(RemoteTargetDescriptor target, int timeoutSeconds = 10, CancellationToken cancellationToken = default) =>
            Task.FromResult(OnPing?.Invoke(target, timeoutSeconds) ?? new RemotePingOutcome(true, true, 1, null, null));

        public Task<RemoteExecOutcome> ExecAsync(RemoteTargetDescriptor target, ICommandContext context, IReadOnlyList<string> argv, int timeoutSeconds = 60, string? cwd = null, bool useShell = false, CancellationToken cancellationToken = default)
        {
            lock (ExecCalls)
            {
                ExecCalls.Add((target, argv));
            }

            return Task.FromResult(OnExec?.Invoke(target, argv) ?? new RemoteExecOutcome(true, 0, string.Empty, string.Empty, null, null));
        }

        public Task<RemoteFilePushOutcome> PushFileAsync(RemoteTargetDescriptor target, ICommandContext context, string localPath, string remotePath, bool overwrite = true, CancellationToken cancellationToken = default)
        {
            lock (PushedFiles)
            {
                PushedFiles.Add((target, localPath, remotePath));
            }

            return Task.FromResult(OnPush?.Invoke(target, localPath, remotePath) ?? new RemoteFilePushOutcome(true, 1024, "sha256hex", null, null, remotePath));
        }
    }

    private sealed class FakeBundleManager : IMirrorBundleUpdateManager
    {
        public MirrorBundleStageRequest? LastStageRequest { get; private set; }

        public Task<MirrorUpdateCheckResult> CheckForUpdateAsync(MirrorUpdateCheckRequest request, CancellationToken cancellationToken = default) =>
            Task.FromResult(new MirrorUpdateCheckResult(
                request.CurrentVersion, "0.2.8", true, request.RidOverride ?? "linux-x64",
                MirrorBundleUpdateManager.GetAssetFileName("0.2.8", request.RidOverride ?? "linux-x64"),
                "sha", "github", "https://example.invalid/a", null, null));

        public Task<MirrorStagedBundleResult> StageAndVerifyAsync(MirrorBundleStageRequest request, CancellationToken cancellationToken = default)
        {
            LastStageRequest = request;
            var rid = request.RidOverride ?? "linux-x64";
            var asset = MirrorBundleUpdateManager.GetAssetFileName(request.Version, rid);
            var dir = Path.Combine(request.StagingRootDirectory, "s1");
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, asset);
            File.WriteAllText(file, "bundle-bytes");
            var sha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("bundle-bytes"))).ToLowerInvariant();
            return Task.FromResult(new MirrorStagedBundleResult(
                request.Version, rid, MirrorUpdateSourceKind.GitHub,
                rid.StartsWith("win-", StringComparison.Ordinal) ? MirrorUpdateArchiveKind.Zip : MirrorUpdateArchiveKind.TarGz,
                file, asset, sha, true, "https://example.invalid/a", "https://example.invalid/c",
                dir, null, null, null, null, false, []));
        }
    }

    private sealed class FakeClientControlPlane(TrustedDeviceStore trustStore, string dataDirectory) : IClientControlPlane
    {
        public IReadOnlyList<HostInventoryItem> ListHosts(string dataDir, string? defaultTargetAgentId, string? tagFilter = null) =>
            trustStore.ListPairedTargets(dataDirectory)
                .Where(t => string.IsNullOrWhiteSpace(tagFilter) || (t.Tags?.Contains(tagFilter, StringComparer.OrdinalIgnoreCase) == true))
                .Select(t => new HostInventoryItem
                {
                    AgentId = t.AgentId,
                    Alias = t.Alias,
                    RelayUrl = t.RelayUrl,
                    Tags = t.Tags ?? [],
                    IsDefault = string.Equals(t.AgentId, defaultTargetAgentId, StringComparison.OrdinalIgnoreCase),
                })
                .ToList();

        public Task<IReadOnlyList<HostInventoryItem>> ProbeHostsAsync(IReadOnlyList<HostInventoryItem> hosts, int timeoutSeconds, CancellationToken cancellationToken = default) =>
            Task.FromResult(hosts);

        public PairedTargetRecord SwitchDefaultHost(string dataDir, string? profileName, string selector) => throw new NotSupportedException();
        public PairedTargetRecord RenameHost(string dataDir, string selector, string newAlias) => throw new NotSupportedException();
        public HostDisconnectResult DisconnectHost(string dataDir, string? profileName, string selector, ISecretStore secrets) => throw new NotSupportedException();
    }

    private sealed class FakeWsConnector(Func<Uri, CancellationToken, Task<MirrorWebSocketFrameChannel>> connect) : IMirrorWebSocketConnector
    {
        public Task<MirrorWebSocketFrameChannel> ConnectAsync(Uri webSocketUri, CancellationToken cancellationToken = default) =>
            connect(webSocketUri, cancellationToken);
    }
}
