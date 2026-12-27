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
    public async Task Orchestrator_UnsupportedMirrorUpdateHost_WarnsOnCheck_AndFailsFastOnDryRunAndUpdate()
    {
        // Cross-OS remote parent helper + mirror update --help detection coverage
        Assert.Equal(@"C:\Tools\dotrack", RemoteUpdateOrchestrator.GetRemoteParentDirectory(@"C:\Tools\dotrack\dotrack.exe", "windows"));
        Assert.Equal(@"C:\", RemoteUpdateOrchestrator.GetRemoteParentDirectory(@"C:\dotrack.exe", "windows"));
        Assert.Equal("/opt/dotrack", RemoteUpdateOrchestrator.GetRemoteParentDirectory("/opt/dotrack/dotrack", "linux"));

        // System.CommandLine parent-help fallback on older versions (< 0.2.8) exits 0 with 'dotrack mirror [command]'
        Assert.False(RemoteUpdateOrchestrator.ParseSupportsMirrorUpdateHelp(
            new RemoteExecOutcome(true, 0, "Usage:\r\n  dotrack mirror [command] [options]\r\nCommands:\r\n  up\r\n", string.Empty, null, null)));
        Assert.True(RemoteUpdateOrchestrator.ParseSupportsMirrorUpdateHelp(
            new RemoteExecOutcome(true, 0, "Usage:\r\n  dotrack mirror update [options]\r\n  --local\r\n  --archive\r\n", string.Empty, null, null)));

        var (ctx, trustStore) = SetupControllerWithHosts(("win-1", "winbox", "https://relay.example.invalid", []));
        var bundleMgr = new FakeBundleManager();
        var transport = new FakeRemoteTransport
        {
            OnPing = (_, _) => new RemotePingOutcome(true, true, 1, null, null),
            OnExec = (_, argv) =>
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

                return HandleStandardModernHost(argv, "0.2.6", "0.2.8", false, directPullOk: false);
            },
        };

        var orchestrator = CreateOrchestrator(transport, bundleMgr, new FakeClientControlPlane(trustStore, ctx.Paths.DataDirectory), trustStore);

        // 1. --check succeeds with warning instructing manual upgrade to 0.2.8+
        var checkBatch = await orchestrator.ExecuteAsync(
            new RemoteUpdateRequest { TargetSelector = "winbox", Check = true, Version = "0.2.8" },
            ctx);
        Assert.True(checkBatch.Ok);
        var checkItem = Assert.Single(checkBatch.Results);
        Assert.Equal("update_available", checkItem.Status);
        Assert.False(checkItem.SupportsMirrorUpdate);
        Assert.Contains(checkItem.Warnings, w => w.Contains("0.2.8+", StringComparison.Ordinal));
        Assert.Empty(transport.PushedFiles);

        // 2. --dry-run fails fast with update_failed
        var dryBatch = await orchestrator.ExecuteAsync(
            new RemoteUpdateRequest { TargetSelector = "winbox", DryRun = true, Version = "0.2.8" },
            ctx);
        Assert.False(dryBatch.Ok);
        var dryItem = Assert.Single(dryBatch.Results);
        Assert.Equal("failed", dryItem.Status);
        Assert.Equal(MirrorErrorCodes.UpdateFailed, dryItem.ErrorCode);
        Assert.Contains("does not support 'dotrack mirror update'", dryItem.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("0.2.8+", dryItem.ErrorMessage, StringComparison.Ordinal);

        // 3. Real update fails fast with update_failed without staging or pushing any files
        var updateBatch = await orchestrator.ExecuteAsync(
            new RemoteUpdateRequest { TargetSelector = "winbox", Version = "0.2.8" },
            ctx);
        Assert.False(updateBatch.Ok);
        var updateItem = Assert.Single(updateBatch.Results);
        Assert.Equal("failed", updateItem.Status);
        Assert.Equal(MirrorErrorCodes.UpdateFailed, updateItem.ErrorCode);
        Assert.Contains("0.2.8+", updateItem.ErrorMessage, StringComparison.Ordinal);
        Assert.Null(bundleMgr.LastStageRequest);
        Assert.Empty(transport.PushedFiles);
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
