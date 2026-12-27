using Dotrack.Abstractions.Commands;
using Dotrack.Plugin.Mirror.Agent;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.Policy;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Service;
using Dotrack.Plugin.Mirror.Tests.TestHelpers;
using Dotrack.Plugin.Mirror.Workspace;
using Xunit;

namespace Dotrack.Plugin.Mirror.Tests;

public sealed class MirrorWorkspaceResolverTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(),
        "dotrack-mirror-workspace-tests",
        Guid.NewGuid().ToString("N"));

    private readonly string _fakeHome;

    public MirrorWorkspaceResolverTests()
    {
        _fakeHome = Path.Combine(_tempRoot, "home");
        Directory.CreateDirectory(_fakeHome);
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
    public void Resolve_UsesDefaultDotrackWorkspace_AndEnsureReadyCreatesIt()
    {
        var resolver = new MirrorWorkspaceResolver(new FakePlatformProvider(_fakeHome));
        var expected = Path.GetFullPath(Path.Combine(_fakeHome, ".dotrack", "workspace"));

        Assert.Equal(expected, resolver.GetDefaultWorkspacePath());
        Assert.False(Directory.Exists(expected));

        var resolved = resolver.Resolve(
            cliWorkDir: null,
            envWorkDir: null,
            profileWorkDir: null,
            configWorkDir: null);

        Assert.Equal(expected, resolved.Path);
        Assert.Equal(MirrorWorkspaceResolver.SourceDefault, resolved.Source);
        Assert.True(resolved.IsDefault);

        var readyPath = resolver.EnsureReady(resolved, "mirror up");
        Assert.Equal(expected, readyPath);
        Assert.True(Directory.Exists(expected));
    }

    [Fact]
    public void Resolve_RespectsStrictLayeredPrecedence_AndAttributesEnvProperly()
    {
        var resolver = new MirrorWorkspaceResolver(new FakePlatformProvider(_fakeHome));
        var cliDir = Path.Combine(_tempRoot, "cli");
        var envDir = Path.Combine(_tempRoot, "env");
        var profileDir = Path.Combine(_tempRoot, "profile");
        var configDir = Path.Combine(_tempRoot, "config");

        Assert.Equal(
            new ResolvedWorkspaceInfo(Path.GetFullPath(cliDir), MirrorWorkspaceResolver.SourceCli, false, cliDir),
            resolver.Resolve(cliDir, envDir, profileDir, configDir));
        Assert.Equal(
            new ResolvedWorkspaceInfo(Path.GetFullPath(envDir), MirrorWorkspaceResolver.SourceEnv, false, envDir),
            resolver.Resolve(null, envDir, profileDir, configDir));
        Assert.Equal(
            new ResolvedWorkspaceInfo(Path.GetFullPath(profileDir), MirrorWorkspaceResolver.SourceProfile, false, profileDir),
            resolver.Resolve(null, null, profileDir, configDir));
        Assert.Equal(
            new ResolvedWorkspaceInfo(Path.GetFullPath(configDir), MirrorWorkspaceResolver.SourceConfig, false, configDir),
            resolver.Resolve(null, null, null, configDir));

        // Context overload must check DOTRACK_MIRROR__WORKDIR before IConfiguration so env is not misattributed as "config".
        var envVarName = MirrorSettings.GetEnvironmentVariableName(MirrorConfigurationKeys.WorkDir);
        var envProvider = new FakeEnvironmentVariableProvider(new Dictionary<string, string?>
        {
            [envVarName] = "~/env-ws",
        });
        var context = new FakeCommandContext(
            configValues: new Dictionary<string, string?>
            {
                [MirrorConfigurationKeys.WorkDir] = configDir,
            },
            tempRoot: Path.Combine(_tempRoot, "host"),
            envProvider: envProvider);
        var profileStore = new MirrorProfileSettingsStore();
        profileStore.Save(context.Paths.DataDirectory, context.ActiveProfile, new MirrorProfileSettings
        {
            WorkDir = profileDir,
        });

        var fromEnv = resolver.Resolve(context, cliWorkDir: null, profileStore, envProvider);
        Assert.Equal(MirrorWorkspaceResolver.SourceEnv, fromEnv.Source);
        Assert.False(fromEnv.IsDefault);
        Assert.Equal(Path.GetFullPath(Path.Combine(_fakeHome, "env-ws")), fromEnv.Path);

        var fromCli = resolver.Resolve(context, cliWorkDir: "~/cli-ws", profileStore, envProvider);
        Assert.Equal(MirrorWorkspaceResolver.SourceCli, fromCli.Source);
        Assert.Equal(Path.GetFullPath(Path.Combine(_fakeHome, "cli-ws")), fromCli.Path);

        var noEnvContext = new FakeCommandContext(
            configValues: new Dictionary<string, string?>
            {
                [MirrorConfigurationKeys.WorkDir] = configDir,
            },
            tempRoot: Path.Combine(_tempRoot, "host"),
            envProvider: new FakeEnvironmentVariableProvider());
        var fromProfile = resolver.Resolve(noEnvContext, cliWorkDir: null, profileStore, noEnvContext.EnvironmentProvider);
        Assert.Equal(MirrorWorkspaceResolver.SourceProfile, fromProfile.Source);
        Assert.Equal(Path.GetFullPath(profileDir), fromProfile.Path);

        var emptyProfileStore = new MirrorProfileSettingsStore();
        var configOnlyContext = new FakeCommandContext(
            configValues: new Dictionary<string, string?>
            {
                [MirrorConfigurationKeys.WorkDir] = configDir,
            },
            tempRoot: Path.Combine(_tempRoot, "host-config-only"),
            envProvider: new FakeEnvironmentVariableProvider());
        var fromConfig = resolver.Resolve(configOnlyContext, cliWorkDir: null, emptyProfileStore, configOnlyContext.EnvironmentProvider);
        Assert.Equal(MirrorWorkspaceResolver.SourceConfig, fromConfig.Source);
        Assert.Equal(Path.GetFullPath(configDir), fromConfig.Path);
    }

    [Theory]
    [InlineData(MirrorWorkspaceResolver.SourceCli, "--workdir")]
    [InlineData(MirrorWorkspaceResolver.SourceEnv, "DOTRACK_MIRROR__WORKDIR")]
    [InlineData(MirrorWorkspaceResolver.SourceProfile, "profile workDir")]
    [InlineData(MirrorWorkspaceResolver.SourceConfig, MirrorConfigurationKeys.WorkDir)]
    public void EnsureReady_ThrowsCommandUsageException_WhenNonDefaultDirectoryDoesNotExist(string source, string expectedText)
    {
        var resolver = new MirrorWorkspaceResolver(new FakePlatformProvider(_fakeHome));
        var missingPath = Path.Combine(_tempRoot, $"missing-{source}");
        var resolved = new ResolvedWorkspaceInfo(missingPath, source, IsDefault: false, RawValue: missingPath);

        var ex = Assert.Throws<CommandUsageException>(() => resolver.EnsureReady(resolved, "mirror up"));
        Assert.Equal("mirror up", ex.CommandName);
        Assert.Contains(expectedText, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExpandUserHome_HandlesCurrentUserForms_AndDoesNotExpandOtherUsers()
    {
        Assert.Equal(_fakeHome, MirrorWorkspaceResolver.ExpandUserHome("~", _fakeHome));
        Assert.Equal(_fakeHome, MirrorWorkspaceResolver.ExpandUserHome(" ~ ", _fakeHome));
        Assert.Equal(_fakeHome, MirrorWorkspaceResolver.ExpandUserHome("~/", _fakeHome));
        Assert.Equal(_fakeHome, MirrorWorkspaceResolver.ExpandUserHome("~\\", _fakeHome));
        Assert.Equal(
            Path.Combine(_fakeHome, "sub", "dir"),
            MirrorWorkspaceResolver.ExpandUserHome("~/sub/dir", _fakeHome));
        Assert.Equal(
            Path.Combine(_fakeHome, "sub", "dir"),
            MirrorWorkspaceResolver.ExpandUserHome(@"~\sub\dir", _fakeHome));
        Assert.Equal(
            Path.Combine(_fakeHome, "etc", "passwd"),
            MirrorWorkspaceResolver.ExpandUserHome("~//etc/passwd", _fakeHome));
        Assert.Equal("~otheruser", MirrorWorkspaceResolver.ExpandUserHome("~otheruser", _fakeHome));
        Assert.Equal("~otheruser/projects", MirrorWorkspaceResolver.ExpandUserHome("~otheruser/projects", _fakeHome));
        Assert.Equal(@"~otheruser\projects", MirrorWorkspaceResolver.ExpandUserHome(@"~otheruser\projects", _fakeHome));
    }

    [Fact]
    public void MirrorSettings_RestrictToWorkspace_RespectsEnvProfileConfigDefaultPrecedence()
    {
        var profileStore = new MirrorProfileSettingsStore();
        var envKey = MirrorSettings.GetEnvironmentVariableName(MirrorConfigurationKeys.RestrictToWorkspace);

        var defaultCtx = new FakeCommandContext(tempRoot: Path.Combine(_tempRoot, "cfg-default"));
        Assert.False(MirrorSettings.FromContext(defaultCtx, profileStore, defaultCtx.EnvironmentProvider).RestrictToWorkspace);

        var cfgCtx = new FakeCommandContext(
            configValues: new Dictionary<string, string?> { [MirrorConfigurationKeys.RestrictToWorkspace] = "true" },
            tempRoot: Path.Combine(_tempRoot, "cfg-only"));
        Assert.True(MirrorSettings.FromContext(cfgCtx, profileStore, cfgCtx.EnvironmentProvider).RestrictToWorkspace);

        profileStore.Save(cfgCtx.Paths.DataDirectory, cfgCtx.ActiveProfile, new MirrorProfileSettings
        {
            RestrictToWorkspace = false,
        });
        Assert.False(MirrorSettings.FromContext(cfgCtx, profileStore, cfgCtx.EnvironmentProvider).RestrictToWorkspace);

        var envProvider = new FakeEnvironmentVariableProvider(new Dictionary<string, string?>
        {
            [envKey] = "true",
        });
        Assert.True(MirrorSettings.FromContext(cfgCtx, profileStore, envProvider).RestrictToWorkspace);
    }

    [Fact]
    public void DetectHostDirectoryOverlapWarnings_FlagsIdenticalNestedAndContainingDirs_ButAllowsSiblings()
    {
        var resolver = new MirrorWorkspaceResolver(new FakePlatformProvider(_fakeHome));
        var dotrackRoot = Path.Combine(_fakeHome, ".dotrack");
        var workspaceDir = Path.Combine(dotrackRoot, "workspace");
        var configDir = Path.Combine(dotrackRoot, "config");
        var dataDir = Path.Combine(dotrackRoot, "data");
        Directory.CreateDirectory(workspaceDir);
        Directory.CreateDirectory(configDir);
        Directory.CreateDirectory(dataDir);

        Assert.Empty(resolver.DetectHostDirectoryOverlapWarnings(workspaceDir, configDir, dataDir));

        // Identical
        Assert.Single(resolver.DetectHostDirectoryOverlapWarnings(configDir, configDir, dataDir));
        // Workspace inside data dir
        var nestedInData = Path.Combine(dataDir, "ws");
        Directory.CreateDirectory(nestedInData);
        Assert.Single(resolver.DetectHostDirectoryOverlapWarnings(nestedInData, configDir, dataDir));
        // Workspace contains both config and data dirs
        Assert.Equal(2, resolver.DetectHostDirectoryOverlapWarnings(dotrackRoot, configDir, dataDir).Count);

        // Symlink alias to config directory
        var symlinkToConfig = Path.Combine(_tempRoot, "ws-link-config");
        if (TryCreateDirectorySymlink(symlinkToConfig, configDir))
        {
            Assert.Single(resolver.DetectHostDirectoryOverlapWarnings(symlinkToConfig, configDir, dataDir));
        }
    }

    [Fact]
    public void ApplyWorkspaceSandbox_ConstrainsRoots_RejectsConflicts_AndPreventsEmptyDeviceOverrideBypass()
    {
        var resolver = new MirrorWorkspaceResolver(new FakePlatformProvider(_fakeHome));
        var workspace = Path.Combine(_tempRoot, "ws");
        var insideSub = Path.Combine(workspace, "sub");
        var outside = Path.Combine(_tempRoot, "outside");
        Directory.CreateDirectory(insideSub);
        Directory.CreateDirectory(outside);

        // Disabled -> returns original policy untouched
        var unrestricted = AgentPolicyConfig.Unrestricted;
        Assert.Same(unrestricted, resolver.ApplyWorkspaceSandbox(unrestricted, workspace, restrictToWorkspace: false));

        // Empty base policy -> locks AllowedCwds (and EffectiveAllowedTransferRoots) to workspace
        var sandboxed = resolver.ApplyWorkspaceSandbox(unrestricted, workspace, restrictToWorkspace: true);
        Assert.NotNull(sandboxed.AllowedCwds);
        Assert.Single(sandboxed.AllowedCwds!);
        Assert.Equal(AgentPolicyEvaluator.ResolvePathWithSymlinks(Path.GetFullPath(workspace)), sandboxed.AllowedCwds[0]);
        Assert.Equal(sandboxed.AllowedCwds, sandboxed.EffectiveAllowedTransferRoots);

        // Narrower subpaths + empty DevicePolicies arrays (must normalize to null to prevent bypass)
        var withDeviceEmptyLists = new AgentPolicyConfig
        {
            AllowedCwds = [insideSub],
            AllowedTransferRoots = [insideSub],
            DevicePolicies = new Dictionary<string, DevicePolicyOverride>(StringComparer.Ordinal)
            {
                ["dev-empty"] = new DevicePolicyOverride
                {
                    AllowedCwds = [],
                    AllowedTransferRoots = [],
                    AllowShell = false,
                },
                ["dev-whitespace"] = new DevicePolicyOverride
                {
                    AllowedCwds = ["   "],
                    AllowedTransferRoots = [""],
                },
            },
        };
        var normalized = resolver.ApplyWorkspaceSandbox(withDeviceEmptyLists, workspace, restrictToWorkspace: true);
        Assert.NotNull(normalized.DevicePolicies);
        Assert.Null(normalized.DevicePolicies!["dev-empty"].AllowedCwds);
        Assert.Null(normalized.DevicePolicies["dev-empty"].AllowedTransferRoots);
        Assert.False(normalized.DevicePolicies["dev-empty"].AllowShell);
        Assert.Null(normalized.DevicePolicies["dev-whitespace"].AllowedCwds);
        Assert.Null(normalized.DevicePolicies["dev-whitespace"].AllowedTransferRoots);

        var resolvedForDev = normalized.ResolveForDevice("dev-empty");
        var canonicalInsideSub = AgentPolicyEvaluator.ResolvePathWithSymlinks(Path.GetFullPath(insideSub));
        Assert.Equal([canonicalInsideSub], resolvedForDev.AllowedCwds);
        Assert.Equal([canonicalInsideSub], resolvedForDev.EffectiveAllowedTransferRoots);

        // Base AllowedCwds outside workspace -> rejected
        Assert.Throws<CommandUsageException>(() =>
            resolver.ApplyWorkspaceSandbox(
                new AgentPolicyConfig { AllowedCwds = [outside] },
                workspace,
                restrictToWorkspace: true));

        // Base AllowedTransferRoots outside workspace -> rejected
        Assert.Throws<CommandUsageException>(() =>
            resolver.ApplyWorkspaceSandbox(
                new AgentPolicyConfig { AllowedTransferRoots = [outside] },
                workspace,
                restrictToWorkspace: true));

        // DevicePolicies AllowedCwds outside workspace -> rejected
        Assert.Throws<CommandUsageException>(() =>
            resolver.ApplyWorkspaceSandbox(
                new AgentPolicyConfig
                {
                    DevicePolicies = new Dictionary<string, DevicePolicyOverride>(StringComparer.Ordinal)
                    {
                        ["dev-escape"] = new DevicePolicyOverride { AllowedCwds = [outside] },
                    },
                },
                workspace,
                restrictToWorkspace: true));

        // DevicePolicies AllowedTransferRoots outside workspace -> rejected
        Assert.Throws<CommandUsageException>(() =>
            resolver.ApplyWorkspaceSandbox(
                new AgentPolicyConfig
                {
                    DevicePolicies = new Dictionary<string, DevicePolicyOverride>(StringComparer.Ordinal)
                    {
                        ["dev-escape"] = new DevicePolicyOverride { AllowedTransferRoots = [outside] },
                    },
                },
                workspace,
                restrictToWorkspace: true));

        // Symlink inside workspace pointing outside -> rejected
        var escapeLink = Path.Combine(workspace, "escape-link");
        if (TryCreateDirectorySymlink(escapeLink, outside))
        {
            Assert.Throws<CommandUsageException>(() =>
                resolver.ApplyWorkspaceSandbox(
                    new AgentPolicyConfig { AllowedCwds = [escapeLink] },
                    workspace,
                    restrictToWorkspace: true));
        }
    }

    [Fact]
    public void AgentPolicyEvaluator_ExpandsUserHome_AndBlocksSymlinkEscapeInAllowedCwdsAndFileTransfers()
    {
        var workspace = Path.Combine(_fakeHome, "ws");
        var insideSub = Path.Combine(workspace, "sub");
        var outside = Path.Combine(_tempRoot, "outside");
        Directory.CreateDirectory(insideSub);
        Directory.CreateDirectory(outside);

        // Verify source compatibility of existing 2-arg constructor overload.
        var compatEvaluator = new AgentPolicyEvaluator(AgentPolicyConfig.Unrestricted, isWindowsOverride: null);
        Assert.NotNull(compatEvaluator.BasePolicy);

        var evaluator = new AgentPolicyEvaluator(
            new AgentPolicyConfig
            {
                AllowedCwds = ["~/ws"],
            },
            isWindowsOverride: null,
            userHomeDirectoryOverride: _fakeHome);

        // File transfer: ~/ws/sub/a.txt allowed
        var insideRes = evaluator.EvaluateFileTransfer(
            new FileOpenPayload
            {
                AgentId = "a",
                RequestId = "r1",
                Direction = MirrorProtocolConstants.FileDirectionUpload,
                RemotePath = "~/ws/sub/a.txt",
            },
            workspace,
            out var insideResolved);
        Assert.True(insideRes.Allowed, insideRes.Reason);
        Assert.Equal(AgentPolicyEvaluator.ResolvePathWithSymlinks(Path.GetFullPath(Path.Combine(insideSub, "a.txt"))), insideResolved);

        // File transfer: ~\ws\sub\b.txt allowed
        var backslashRes = evaluator.EvaluateFileTransfer(
            new FileOpenPayload
            {
                AgentId = "a",
                RequestId = "r2",
                Direction = MirrorProtocolConstants.FileDirectionDownload,
                RemotePath = @"~\ws\sub\b.txt",
            },
            workspace,
            out var backslashResolved);
        Assert.True(backslashRes.Allowed, backslashRes.Reason);
        Assert.Equal(AgentPolicyEvaluator.ResolvePathWithSymlinks(Path.GetFullPath(Path.Combine(insideSub, "b.txt"))), backslashResolved);

        // File transfer: ~/outside/secret.txt denied
        var outsideRes = evaluator.EvaluateFileTransfer(
            new FileOpenPayload
            {
                AgentId = "a",
                RequestId = "r3",
                Direction = MirrorProtocolConstants.FileDirectionDownload,
                RemotePath = "~/../outside/secret.txt",
            },
            workspace,
            out _);
        Assert.False(outsideRes.Allowed);
        Assert.Equal(MirrorErrorCodes.PathDenied, outsideRes.ErrorCode);

        // File transfer: ~otheruser/secret.txt is NOT expanded to _fakeHome (stays relative under workspace)
        var otherUserRes = evaluator.EvaluateFileTransfer(
            new FileOpenPayload
            {
                AgentId = "a",
                RequestId = "r4",
                Direction = MirrorProtocolConstants.FileDirectionUpload,
                RemotePath = "~otheruser/file.txt",
            },
            workspace,
            out var otherUserResolved);
        Assert.True(otherUserRes.Allowed, otherUserRes.Reason);
        Assert.Equal(AgentPolicyEvaluator.ResolvePathWithSymlinks(Path.GetFullPath(Path.Combine(workspace, "~otheruser", "file.txt"))), otherUserResolved);

        // Exec CWD: ~/ws/sub allowed, ~/outside denied
        Assert.True(evaluator.Evaluate(new ExecOpenPayload { AgentId = "a", RequestId = "e1", Argv = ["echo"] }, "~/ws/sub").Allowed);
        var outsideExec = evaluator.Evaluate(new ExecOpenPayload { AgentId = "a", RequestId = "e2", Argv = ["echo"] }, "~/../outside");
        Assert.False(outsideExec.Allowed);
        Assert.Equal(MirrorErrorCodes.PolicyDenied, outsideExec.ErrorCode);

        // Exec CWD symlink escape blocked by ResolvePathWithSymlinks in IsWithinAllowedCwds
        var cwdEscapeLink = Path.Combine(workspace, "cwd-escape");
        if (TryCreateDirectorySymlink(cwdEscapeLink, outside))
        {
            var escapeResult = evaluator.Evaluate(
                new ExecOpenPayload { AgentId = "a", RequestId = "e3", Argv = ["echo"] },
                cwdEscapeLink);
            Assert.False(escapeResult.Allowed);
            Assert.Equal(MirrorErrorCodes.PolicyDenied, escapeResult.ErrorCode);
        }
    }

    [Fact]
    public async Task RemoteProcessExecutor_ExpandsRemoteTildeCwd_BeforePolicyAndDirectoryChecks()
    {
        var workspace = Path.Combine(_fakeHome, "ws");
        Directory.CreateDirectory(workspace);

        var (agentWs, relayWs) = InMemoryWebSocket.CreatePair();
        await using var agentChannel = new MirrorWebSocketFrameChannel(agentWs);
        await using var relayChannel = new MirrorWebSocketFrameChannel(relayWs);
        await using var sender = new PrioritizedFrameSender(agentChannel);
        using var diag = new StringWriter();

        var auth = TestDeviceAuthHelper.CreateAuthorizedDevice(_tempRoot, "node-tilde-test");
        var policyEvaluator = new AgentPolicyEvaluator(
            new AgentPolicyConfig { AllowedCwds = [workspace] },
            isWindowsOverride: null,
            userHomeDirectoryOverride: _fakeHome);

        await using var executor = new RemoteProcessExecutor(
            new AgentExecutionOptions
            {
                AgentId = "node-tilde-test",
                Generation = 1,
                DefaultWorkDir = workspace,
                DeviceAuthService = auth.DeviceAuth,
                PolicyEvaluator = policyEvaluator,
                UserHomeDirectoryOverride = _fakeHome,
            },
            sender,
            diag);

        // 1. Inside workspace but missing directory -> fails Directory.Exists AFTER expanding ~ to fake home
        executor.HandleExecOpen(1, new ExecOpenPayload
        {
            AgentId = "node-tilde-test",
            RequestId = "req_tilde_missing",
            ClientDeviceId = auth.ClientDeviceId,
            DeviceAuthToken = auth.DeviceToken,
            Argv = ["echo", "hi"],
            Cwd = "~/ws/nonexistent",
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var missingFrame = await relayChannel.ReceiveFrameAsync(cts.Token);
        Assert.NotNull(missingFrame);
        Assert.Equal(MirrorFrameType.StreamReset, missingFrame.Value.Type);
        var missingPayload = missingFrame.Value.DecodeJsonPayload<StreamResetPayload>();
        Assert.Equal(MirrorErrorCodes.ExecStartFailed, missingPayload.Code);
        Assert.Contains(Path.Combine(_fakeHome, "ws", "nonexistent"), missingPayload.Reason, StringComparison.Ordinal);

        // 2. Outside workspace -> blocked by PolicyEvaluator AFTER expanding ~ to fake home
        executor.HandleExecOpen(2, new ExecOpenPayload
        {
            AgentId = "node-tilde-test",
            RequestId = "req_tilde_denied",
            ClientDeviceId = auth.ClientDeviceId,
            DeviceAuthToken = auth.DeviceToken,
            Argv = ["echo", "no"],
            Cwd = "~/outside",
        });
        var deniedFrame = await relayChannel.ReceiveFrameAsync(cts.Token);
        Assert.NotNull(deniedFrame);
        Assert.Equal(MirrorFrameType.StreamReset, deniedFrame.Value.Type);
        var deniedPayload = deniedFrame.Value.DecodeJsonPayload<StreamResetPayload>();
        Assert.Equal(MirrorErrorCodes.PolicyDenied, deniedPayload.Code);
        Assert.Contains(Path.Combine(_fakeHome, "outside"), deniedPayload.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void CleanStaleUpdateDirectories_HandlesDryRun_AndOnlyRemovesDirectNonSymlinkUpdateDirs()
    {
        var resolver = new MirrorWorkspaceResolver(new FakePlatformProvider(_fakeHome));
        var workspace = Path.Combine(_tempRoot, "clean-ws");
        var stale1 = Path.Combine(workspace, ".dotrack-mirror-update-111");
        var stale2 = Path.Combine(workspace, ".dotrack-mirror-update-222");
        var userDir = Path.Combine(workspace, "my-project");
        var nestedStale = Path.Combine(userDir, ".dotrack-mirror-update-nested");
        var outsideTarget = Path.Combine(_tempRoot, "outside-keep");
        Directory.CreateDirectory(stale1);
        Directory.CreateDirectory(stale2);
        Directory.CreateDirectory(nestedStale);
        Directory.CreateDirectory(outsideTarget);

        var file1 = Path.Combine(stale1, "a.bin");
        var file2 = Path.Combine(stale2, "b.bin");
        var userFile = Path.Combine(userDir, "keep.txt");
        var outsideFile = Path.Combine(outsideTarget, "important.txt");
        File.WriteAllBytes(file1, new byte[120]);
        File.WriteAllBytes(file2, new byte[80]);
        File.WriteAllText(userFile, "keep");
        File.WriteAllText(outsideFile, "do-not-delete");

        var symlinkStale = Path.Combine(workspace, ".dotrack-mirror-update-symlink");
        var createdSymlink = TryCreateDirectorySymlink(symlinkStale, outsideTarget);

        var dryRun = resolver.CleanStaleUpdateDirectories(workspace, dryRun: true);
        Assert.True(dryRun.DryRun);
        Assert.Equal(2, dryRun.Candidates.Count);
        Assert.Equal(0, dryRun.DeletedCount);
        Assert.Equal(0, dryRun.ReclaimedBytes);
        Assert.True(Directory.Exists(stale1));
        Assert.True(Directory.Exists(stale2));

        var actual = resolver.CleanStaleUpdateDirectories(workspace, dryRun: false);
        Assert.False(actual.DryRun);
        Assert.Equal(2, actual.DeletedCount);
        Assert.Equal(200, actual.ReclaimedBytes);
        Assert.Empty(actual.Errors);
        Assert.False(Directory.Exists(stale1));
        Assert.False(Directory.Exists(stale2));
        Assert.True(Directory.Exists(userDir));
        Assert.True(File.Exists(userFile));
        Assert.True(Directory.Exists(nestedStale));
        Assert.True(Directory.Exists(outsideTarget));
        Assert.True(File.Exists(outsideFile));
        if (createdSymlink)
        {
            Assert.True(Directory.Exists(symlinkStale));
        }
    }

    private static bool TryCreateDirectorySymlink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private sealed class FakePlatformProvider(string userHomeDirectory) : IServicePlatformProvider
    {
        public ServicePlatformKind Platform => ServicePlatformKind.Linux;

        public string UserHomeDirectory => userHomeDirectory;

        public string? XdgConfigHome => null;

        public string? LocalAppDataDirectory => null;

        public string? CurrentProcessPath => null;

        public string? DotrackHomeOverride => null;
    }
}
