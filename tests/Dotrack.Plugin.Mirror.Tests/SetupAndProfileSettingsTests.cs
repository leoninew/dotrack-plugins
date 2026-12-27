using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Plugin.Mirror.Agent;
using Dotrack.Plugin.Mirror.Commands;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.ControlPlane;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Exec;
using Dotrack.Plugin.Mirror.Policy;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Relay;
using Dotrack.Plugin.Mirror.Security;
using Dotrack.Plugin.Mirror.Service;
using Dotrack.Plugin.Mirror.Tests.TestHelpers;
using Dotrack.Plugin.Mirror.Workspace;
using Xunit;

namespace Dotrack.Plugin.Mirror.Tests;

public sealed class SetupAndProfileSettingsTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "dotrack-mirror-setup-tests", Guid.NewGuid().ToString("N"));

    public SetupAndProfileSettingsTests()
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
    public void ProfileSettingsStore_IsolatesProfilesSanitizesPathTraversalAndAppliesPrecedence()
    {
        var store = new MirrorProfileSettingsStore();
        var dataDir = Path.Combine(_tempRoot, "data");

        // 1. Path traversal sanitization keeps profile files strictly under <DataDir>/mirror/profiles
        var profilesRoot = Path.GetFullPath(Path.Combine(dataDir, "mirror", "profiles"));
        foreach (var rawProfile in new[] { "../escape", "../../etc/passwd", "..", "   ", "team/alpha\\beta" })
        {
            var resolved = MirrorProfileSettingsStore.GetProfileFilePath(dataDir, rawProfile);
            Assert.StartsWith(profilesRoot + Path.DirectorySeparatorChar, resolved, StringComparison.OrdinalIgnoreCase);
            Assert.EndsWith(".json", resolved, StringComparison.OrdinalIgnoreCase);
        }

        // 2. Multi-profile isolation
        store.Save(dataDir, "prod", new MirrorProfileSettings
        {
            RelayUrl = "https://prod.relay.example",
            DefaultTarget = "prod-node",
            AgentId = "prod-agent",
            Tags = ["prod", "linux"],
            DefaultE2ee = true,
            RequireE2ee = true,
        });

        store.Save(dataDir, "staging", new MirrorProfileSettings
        {
            RelayUrl = "https://staging.relay.example",
            DefaultTarget = "stage-node",
            DefaultE2ee = false,
        });

        var prodCtx = new FakeCommandContext(tempRoot: _tempRoot) { ActiveProfile = "prod" };
        var prodSettings = MirrorSettings.FromContext(prodCtx, store);
        Assert.Equal("https://prod.relay.example", prodSettings.RelayUrl);
        Assert.Equal("prod-node", prodSettings.DefaultTarget);
        Assert.Equal("prod-agent", prodSettings.AgentId);
        Assert.Equal(["prod", "linux"], prodSettings.Tags);
        Assert.True(prodSettings.DefaultE2ee);
        Assert.True(prodSettings.RequireE2ee);

        var stagingCtx = new FakeCommandContext(tempRoot: _tempRoot) { ActiveProfile = "staging" };
        var stagingSettings = MirrorSettings.FromContext(stagingCtx, store);
        Assert.Equal("https://staging.relay.example", stagingSettings.RelayUrl);
        Assert.Equal("stage-node", stagingSettings.DefaultTarget);
        Assert.False(stagingSettings.DefaultE2ee);
        Assert.Null(stagingSettings.AgentId);

        // 3. Plugin Profile overrides Host IConfiguration (including BundledDefault and legacy config.json),
        //    while explicit DOTRACK_MIRROR__* environment variables override Profile!
        var hostFallbackCtx = new FakeCommandContext(
            configValues: new Dictionary<string, string?>
            {
                [MirrorConfigurationKeys.RelayUrl] = "https://bundled-default.relay.example",
                [MirrorConfigurationKeys.DefaultTarget] = "legacy-node",
                [MirrorConfigurationKeys.DefaultE2ee] = "false",
                [MirrorConfigurationKeys.Tags] = "legacy-tag",
                [MirrorConfigurationKeys.RelayBaseUrl] = "https://host-fallback.example/releases",
            },
            tempRoot: _tempRoot)
        {
            ActiveProfile = "prod",
        };

        var profileWins = MirrorSettings.FromContext(hostFallbackCtx, store);
        Assert.Equal("https://prod.relay.example", profileWins.RelayUrl);
        Assert.Equal("prod-node", profileWins.DefaultTarget);
        Assert.True(profileWins.DefaultE2ee);
        Assert.Equal(["prod", "linux"], profileWins.Tags);
        // Fields absent in profile still fall back to Host IConfiguration
        Assert.Equal("https://host-fallback.example/releases", profileWins.RelayBaseUrl);

        // 4. Explicit DOTRACK_MIRROR__* environment variables override Profile
        var envOverrideCtx = new FakeCommandContext(
            configValues: new Dictionary<string, string?>
            {
                [MirrorConfigurationKeys.RelayUrl] = "https://bundled-default.relay.example",
            },
            tempRoot: _tempRoot,
            envProvider: new FakeEnvironmentVariableProvider(new Dictionary<string, string?>
            {
                [MirrorSettings.GetEnvironmentVariableName(MirrorConfigurationKeys.RelayUrl)] = "https://env-override.relay.example",
                [MirrorSettings.GetEnvironmentVariableName(MirrorConfigurationKeys.DefaultTarget)] = "env-node",
                [MirrorSettings.GetEnvironmentVariableName(MirrorConfigurationKeys.DefaultE2ee)] = "false",
                [MirrorSettings.GetEnvironmentVariableName(MirrorConfigurationKeys.Tags)] = "env-tag,gpu",
            }))
        {
            ActiveProfile = "prod",
        };

        var merged = MirrorSettings.FromContext(envOverrideCtx, store);
        Assert.Equal("https://env-override.relay.example", merged.RelayUrl);
        Assert.Equal("env-node", merged.DefaultTarget);
        Assert.False(merged.DefaultE2ee);
        Assert.Equal(["env-tag", "gpu"], merged.Tags);
        // Non-overridden fields still fall back to profile settings
        Assert.Equal("prod-agent", merged.AgentId);
        Assert.True(merged.RequireE2ee);
    }

    [Fact]
    public async Task ZeroArgUpAndExecCommands_InheritProfileDefaultsDefaultE2eeAndOverrides()
    {
        var profileStore = new MirrorProfileSettingsStore();
        var identityStore = new DeviceIdentityStore();
        var trustStore = new TrustedDeviceStore();
        var joinCodeStore = new JoinCodeStore();
        var runtimeStore = new AgentRuntimeStateStore(isPidAlive: static _ => false);
        var controlPlane = new AgentControlPlane(runtimeStore, new AgentControlCommandStore(), trustStore, joinCodeStore);
        var agentWorkDir = Path.Combine(_tempRoot, "inherited-workdir");
        Directory.CreateDirectory(agentWorkDir);

        // 1. Zero-arg mirror up (foreground default) inherits profile relay, agentId, workDir, tags, exposeTools, requireE2ee
        var agentCtx = new FakeCommandContext(OutputFormat.Text, tempRoot: _tempRoot) { ActiveProfile = "zero-agent" };
        profileStore.Save(agentCtx.Paths.DataDirectory, "zero-agent", new MirrorProfileSettings
        {
            RelayUrl = "http://127.0.0.1:9191",
            AgentId = "inherited-agent",
            WorkDir = agentWorkDir,
            Tags = ["edge", "arm64"],
            ExposeTools = ["dotnet"],
            RequireE2ee = true,
            AllowCleartextSecretFallback = true,
        });

        AuthHelloPayload? capturedHello = null;
        var agentAuthed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var agentConnector = new FakeWebSocketConnector(async (uri, ct) =>
        {
            Assert.Equal("ws://127.0.0.1:9191/tunnel/v1", uri.ToString());
            var (clientWs, serverWs) = InMemoryWebSocket.CreatePair();
            _ = Task.Run(async () =>
            {
                await using var serverChannel = new MirrorWebSocketFrameChannel(serverWs);
                var hello = await serverChannel.ReceiveFrameAsync(ct);
                capturedHello = hello!.Value.DecodeJsonPayload<AuthHelloPayload>();
                await serverChannel.SendFrameAsync(
                    MirrorFrame.CreateJson(
                        MirrorFrameType.AuthChallenge,
                        0,
                        MirrorFrameFlags.Fin,
                        new AuthChallengePayload
                        {
                            ChallengeId = "tchl_abcdef0123456789abcdef01",
                            Nonce = "n1",
                            ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(30).ToString("O"),
                        }),
                    ct);
                _ = await serverChannel.ReceiveFrameAsync(ct);
                await serverChannel.SendFrameAsync(
                    MirrorFrame.CreateJson(
                        MirrorFrameType.AuthOk,
                        0,
                        MirrorFrameFlags.Fin,
                        new AuthOkPayload { AgentId = capturedHello.AgentId, Generation = 1, HeartbeatIntervalSec = 20, HeartbeatTimeoutSec = 10 }),
                    ct);
                agentAuthed.TrySetResult();
            }, CancellationToken.None);

            await Task.CompletedTask;
            return new MirrorWebSocketFrameChannel(clientWs);
        });

        using var httpClient = new HttpClient();
        using (var agentCts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
        {
            var upCmd = new MirrorUpCommand(
                new RelayHttpClient(httpClient),
                identityStore,
                profileStore,
                new MirrorAgentRunner(agentConnector, trustStore: trustStore, joinCodeStore: joinCodeStore, runtimeStateStore: runtimeStore),
                new ToolCapabilityProber(),
                controlPlane,
                runtimeStore,
                new AgentServiceManager(new SystemServiceProcessRunner(), new SystemServicePlatformProvider(new FakeEnvironmentVariableProvider()), controlPlane),
                joinCodeStore,
                CreateIsolatedWorkspaceResolver())
            {
                NoJoinCode = true,
                SkipProbe = true,
            };

            var runTask = upCmd.ExecuteAsync(agentCtx, agentCts.Token);
            await agentAuthed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            agentCts.Cancel();
            Assert.Equal(ExitCodes.Cancelled, await runTask);
        }

        Assert.NotNull(capturedHello);
        Assert.Equal("inherited-agent", capturedHello!.AgentId);
        Assert.Equal(agentWorkDir, capturedHello.WorkDir);
        Assert.Equal(["edge", "arm64"], capturedHello.Tags);
        Assert.True(capturedHello.Capabilities!.RequireE2ee);

        // 2. Zero-arg mirror exec inherits relayUrl, defaultTarget, and defaultE2ee=true; --no-e2ee & --detach override cleanly
        var execCtxBase = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot) { ActiveProfile = "zero-client" };
        profileStore.Save(execCtxBase.Paths.DataDirectory, "zero-client", new MirrorProfileSettings
        {
            RelayUrl = "http://127.0.0.1:9292",
            DefaultTarget = "inherited-agent",
            DefaultE2ee = true,
            AllowCleartextSecretFallback = true,
        });

        var agentKeyPair = Ed25519DeviceCrypto.GenerateKeyPair();
        var clientIdentity = identityStore.EnsureInitialized(
            execCtxBase.Paths.DataDirectory,
            execCtxBase.Secrets,
            new DeviceInitOptions { AllowCleartextFallback = true }).Identity;
        trustStore.SavePairedTarget(
            execCtxBase.Paths.DataDirectory,
            new PairedTargetRecord
            {
                AgentId = "inherited-agent",
                RelayUrl = "http://127.0.0.1:9292",
                GrantId = "grt_abcdef0123456789abcdef01",
                ClientDeviceId = clientIdentity.DeviceId,
                DeviceFingerprint = clientIdentity.Fingerprint,
                AgentDeviceId = "dev-inherited-agent",
                AgentPublicKey = agentKeyPair.PublicKeyBase64Url,
                AgentFingerprint = agentKeyPair.Fingerprint,
                PairedAt = DateTimeOffset.UtcNow.ToString("O"),
            });
        execCtxBase.Secrets.SetSecret(
            MirrorProtocolConstants.SecretStoreScope,
            MirrorSecretKeys.DeviceGrantTokenPrefix + "inherited-agent",
            "mdt_cached_grant_token_for_exec_test");

        var observedOpens = new List<ExecOpenPayload>();
        var execConnector = new FakeWebSocketConnector(async (uri, ct) =>
        {
            Assert.Equal("ws://127.0.0.1:9292/exec/v1?agent=inherited-agent", uri.ToString());
            var (clientWs, serverWs) = InMemoryWebSocket.CreatePair();
            _ = Task.Run(async () =>
            {
                await using var serverChannel = new MirrorWebSocketFrameChannel(serverWs);
                var openFrame = await serverChannel.ReceiveFrameAsync(ct);
                var open = openFrame!.Value.DecodeJsonPayload<ExecOpenPayload>();
                lock (observedOpens)
                {
                    observedOpens.Add(open);
                }

                E2eeHandshakePayload? agentE2ee = null;
                MirrorE2eeSession? agentE2eeSession = null;
                if (open.E2ee is not null)
                {
                    var agentEphemeral = MirrorE2eeSession.GenerateEphemeralKeyPair();
                    agentE2eeSession = MirrorE2eeSession.CreateForAgent(open.RequestId, agentEphemeral, open.E2ee);
                    agentE2ee = MirrorE2eeSession.SignAgentHandshake(
                        open.RequestId,
                        open.AgentId,
                        "dev-inherited-agent",
                        agentKeyPair.PublicKeyBase64Url,
                        agentKeyPair.SeedBase64Url,
                        open.E2ee.EphemeralPublicKey,
                        agentEphemeral.PublicKeyBase64Url);
                }

                await serverChannel.SendFrameAsync(
                    MirrorFrame.CreateJson(
                        MirrorFrameType.ExecStarted,
                        1,
                        MirrorFrameFlags.Fin,
                        new ExecStartedPayload
                        {
                            RequestId = open.RequestId,
                            Pid = 4242,
                            GrantId = "grt_abcdef0123456789abcdef01",
                            E2ee = agentE2ee,
                            JobId = open.Detach == true ? "job_0123456789abcdef" : null,
                        }),
                    ct);

                if (open.Detach != true)
                {
                    var stdoutBytes = Encoding.UTF8.GetBytes("hello-from-default-e2ee\n");
                    if (agentE2eeSession is not null)
                    {
                        await serverChannel.SendFrameAsync(
                            agentE2eeSession.EncryptFrame(MirrorFrameType.StdoutData, 1, stdoutBytes, true),
                            ct);
                    }
                    else
                    {
                        await serverChannel.SendFrameAsync(
                            MirrorFrame.CreateBinary(MirrorFrameType.StdoutData, 1, stdoutBytes, true),
                            ct);
                    }
                }

                await serverChannel.SendFrameAsync(
                    MirrorFrame.CreateJson(
                        MirrorFrameType.ExecExit,
                        1,
                        MirrorFrameFlags.Fin,
                        new ExecExitPayload
                        {
                            RequestId = open.RequestId,
                            ExitCode = 0,
                            DurationMs = 5,
                        }),
                    ct);
            }, CancellationToken.None);

            await Task.CompletedTask;
            return new MirrorWebSocketFrameChannel(clientWs);
        });

        var execRunner = new MirrorExecRunner(execConnector, new RelayHttpClient(httpClient));

        // 2a. Zero flags -> inherits relayUrl, defaultTarget, and defaultE2ee=true!
        var ctxDefaultE2ee = new FakeCommandContext(OutputFormat.Json, secretStore: execCtxBase.SecretStore, tempRoot: _tempRoot, isInputRedirected: false)
        {
            ActiveProfile = "zero-client",
            UnmatchedTokens = ["--", "echo", "hi"],
        };
        var execDefaultCmd = new MirrorExecCommand(execRunner, identityStore, trustStore);
        Assert.Equal(ExitCodes.Success, await execDefaultCmd.ExecuteAsync(ctxDefaultE2ee));
        Assert.NotNull(observedOpens[^1].E2ee);
        using (var doc = JsonDocument.Parse(ctxDefaultE2ee.OutputWriter.StdoutText))
        {
            Assert.Equal("hello-from-default-e2ee\n", doc.RootElement.GetProperty("stdout").GetString());
        }

        // 2b. --no-e2ee disables defaultE2ee for a single execution
        var ctxNoE2ee = new FakeCommandContext(OutputFormat.Json, secretStore: execCtxBase.SecretStore, tempRoot: _tempRoot, isInputRedirected: false)
        {
            ActiveProfile = "zero-client",
            UnmatchedTokens = ["--", "echo", "plain"],
        };
        var execNoE2eeCmd = new MirrorExecCommand(execRunner, identityStore, trustStore) { NoE2ee = true };
        Assert.Equal(ExitCodes.Success, await execNoE2eeCmd.ExecuteAsync(ctxNoE2ee));
        Assert.Null(observedOpens[^1].E2ee);

        // 2c. --detach does not conflict with profile defaultE2ee=true (automatically disables E2EE)
        var ctxDetach = new FakeCommandContext(OutputFormat.Json, secretStore: execCtxBase.SecretStore, tempRoot: _tempRoot, isInputRedirected: false)
        {
            ActiveProfile = "zero-client",
            UnmatchedTokens = ["--", "sleep", "5"],
        };
        var execDetachCmd = new MirrorExecCommand(execRunner, identityStore, trustStore) { Detach = true };
        Assert.Equal(ExitCodes.Success, await execDetachCmd.ExecuteAsync(ctxDetach));
        Assert.True(observedOpens[^1].Detach);
        Assert.Null(observedOpens[^1].E2ee);

        // 2d. Explicit --e2ee + --detach still throws CommandUsageException (exit 2)
        var execConflictDetach = new MirrorExecCommand(execRunner, identityStore, trustStore) { E2ee = true, Detach = true };
        await Assert.ThrowsAsync<CommandUsageException>(() => execConflictDetach.ExecuteAsync(ctxDetach));

        // 2e. Explicit --e2ee + --no-e2ee throws CommandUsageException (exit 2)
        var execConflictNoE2ee = new MirrorExecCommand(execRunner, identityStore, trustStore) { E2ee = true, NoE2ee = true };
        await Assert.ThrowsAsync<CommandUsageException>(() => execConflictNoE2ee.ExecuteAsync(ctxNoE2ee));
    }

    [Fact]
    public void ConfigShadowDetector_WhenEnvironmentVariableShadowsProfile_EmitsConfigShadowedWarnings_AndBundledHostConfigDoesNot()
    {
        // 1. Host IConfiguration (e.g. BundledDefault or legacy config.json) MUST NOT produce false config_shadowed warnings
        var hostOnlyCtx = new FakeCommandContext(
            OutputFormat.Json,
            configValues: new Dictionary<string, string?>
            {
                [MirrorConfigurationKeys.DefaultTarget] = "OLD-HOST-01",
                [MirrorConfigurationKeys.RelayUrl] = "https://bundled-relay.example.com",
            },
            tempRoot: _tempRoot)
        {
            ActiveProfile = "shadow-clean",
        };

        var cleanWarnings = MirrorConfigShadowDetector.DetectOverrides(
            hostOnlyCtx,
            "shadow-clean",
            savedRelayUrl: "https://new-relay.example.com",
            savedDefaultTarget: "NEW-HOST-02",
            savedAgentId: null);
        Assert.Empty(cleanWarnings);

        // 2. Explicit DOTRACK_MIRROR__* environment variables DO shadow profile and emit config_shadowed warnings
        var envShadowCtx = new FakeCommandContext(
            OutputFormat.Json,
            tempRoot: _tempRoot,
            envProvider: new FakeEnvironmentVariableProvider(new Dictionary<string, string?>
            {
                [MirrorSettings.GetEnvironmentVariableName(MirrorConfigurationKeys.DefaultTarget)] = "ENV-HOST-01",
                [MirrorSettings.GetEnvironmentVariableName(MirrorConfigurationKeys.RelayUrl)] = "https://env-relay.example.com",
            }))
        {
            ActiveProfile = "shadow-env",
        };

        var warnings = MirrorConfigShadowDetector.DetectOverrides(
            envShadowCtx,
            "shadow-env",
            savedRelayUrl: "https://new-relay.example.com",
            savedDefaultTarget: "NEW-HOST-02",
            savedAgentId: null);
        Assert.Equal(2, warnings.Count);
        Assert.Contains(warnings, static w => w.Contains("DOTRACK_MIRROR__DEFAULTTARGET", StringComparison.Ordinal) && w.Contains("ENV-HOST-01", StringComparison.Ordinal) && w.Contains("NEW-HOST-02", StringComparison.Ordinal));
        Assert.Contains(warnings, static w => w.Contains("DOTRACK_MIRROR__RELAYURL", StringComparison.Ordinal) && w.Contains("https://env-relay.example.com", StringComparison.Ordinal));
    }

    [Fact]
    public void FormatTargetErrorMessage_IncludesAgentIdForGenericOfflineMessage()
    {
        var formatted = MirrorErrorCodes.FormatTargetErrorMessage(
            MirrorErrorCodes.AgentOffline,
            "Target agent is not connected",
            "workstation-01");
        Assert.Equal("Target agent 'workstation-01' is not connected.", formatted);

        var alreadyNamed = MirrorErrorCodes.FormatTargetErrorMessage(
            MirrorErrorCodes.AgentOffline,
            "Target agent 'workstation-01' disconnected",
            "workstation-01");
        Assert.Equal("Target agent 'workstation-01' disconnected", alreadyNamed);

        var customReason = MirrorErrorCodes.FormatTargetErrorMessage(
            MirrorErrorCodes.AgentOffline,
            "Target agent is offline",
            "build-01");
        Assert.Equal("Target agent is offline (target: 'build-01').", customReason);
    }

    [Fact]
    public void MirrorSettings_ReturnsNullRelayUrlWhenUnconfigured_AndRespectsHostConfigOverride()
    {
        var freshCtx = new FakeCommandContext(tempRoot: _tempRoot) { ActiveProfile = "fresh-default" };
        var freshSettings = MirrorSettings.FromContext(freshCtx, new MirrorProfileSettingsStore());
        Assert.Null(freshSettings.RelayUrl);

        var usageEx = Assert.Throws<CommandUsageException>(() =>
            MirrorRelayEndpoint.ResolveBaseUri(null, freshSettings, "mirror up"));
        Assert.Contains("dotrack config set mirror:relayUrl", usageEx.Message, StringComparison.Ordinal);
        Assert.Contains("DOTRACK_MIRROR__RELAYURL", usageEx.Message, StringComparison.Ordinal);

        var hostConfigCtx = new FakeCommandContext(
            configValues: new Dictionary<string, string?>
            {
                [MirrorConfigurationKeys.RelayUrl] = "https://custom.relay.example",
            },
            tempRoot: _tempRoot)
        {
            ActiveProfile = "fresh-default",
        };
        var overridden = MirrorSettings.FromContext(hostConfigCtx, new MirrorProfileSettingsStore());
        Assert.Equal("https://custom.relay.example", overridden.RelayUrl);
    }

    [Fact]
    public async Task RelayHttpClient_IncludesInnerExceptionDetailInUnreachableErrorMessage()
    {
        using var handler = new ThrowingHttpMessageHandler(
            new HttpRequestException(
                "The SSL connection could not be established, see inner exception.",
                new System.Security.Authentication.AuthenticationException("The remote certificate is invalid.")));
        using var http = new HttpClient(handler);
        var client = new RelayHttpClient(http);

        var ex = await Assert.ThrowsAsync<RelayRequestException>(() =>
            client.GetHealthAsync(new Uri("https://relay.example.com")));
        Assert.Equal(MirrorErrorCodes.RelayUnreachable, ex.ErrorCode);
        Assert.Contains("The remote certificate is invalid.", ex.Message, StringComparison.Ordinal);
    }

    private MirrorWorkspaceResolver CreateIsolatedWorkspaceResolver() =>
        new(new FakeHomePlatformProvider(Path.Combine(_tempRoot, "fake-home")));

    private sealed class FakeHomePlatformProvider(string userHomeDirectory) : IServicePlatformProvider
    {
        public ServicePlatformKind Platform => ServicePlatformKind.Linux;

        public string UserHomeDirectory => userHomeDirectory;

        public string? XdgConfigHome => null;

        public string? LocalAppDataDirectory => null;

        public string? CurrentProcessPath => null;

        public string? DotrackHomeOverride => null;
    }

    private sealed class ThrowingHttpMessageHandler(Exception exception) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromException<HttpResponseMessage>(exception);
    }
}
