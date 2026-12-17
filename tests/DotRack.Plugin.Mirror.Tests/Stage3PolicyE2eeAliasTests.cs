using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using DotRack.Abstractions.Commands;
using DotRack.Abstractions.Output;
using DotRack.Plugin.Mirror.Aliases;
using DotRack.Plugin.Mirror.Commands;
using DotRack.Plugin.Mirror.Configuration;
using DotRack.Plugin.Mirror.Device;
using DotRack.Plugin.Mirror.Exec;
using DotRack.Plugin.Mirror.Policy;
using DotRack.Plugin.Mirror.Protocol;
using DotRack.Plugin.Mirror.Security;
using DotRack.Plugin.Mirror.Tests.TestHelpers;
using Xunit;

namespace DotRack.Plugin.Mirror.Tests;

public sealed class Stage3PolicyE2eeAliasTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "dotrack-mirror-stage3-tests", Guid.NewGuid().ToString("N"));

    public Stage3PolicyE2eeAliasTests()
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
    public void PolicyEvaluator_UnrestrictedDefault_AllowsArbitraryCommandShellAndEnv()
    {
        var evaluator = new AgentPolicyEvaluator(AgentPolicyConfig.Unrestricted);
        var open = new ExecOpenPayload
        {
            RequestId = "req-1",
            AgentId = "agent-01",
            Argv = ["echo", "hello"],
            Shell = true,
            Env = new Dictionary<string, string>
            {
                ["PATH"] = "/custom/bin",
                ["FOO"] = "bar",
            },
        };

        var result = evaluator.Evaluate(open, _tempRoot);
        Assert.True(result.Allowed);
        Assert.Null(result.ErrorCode);
    }

    [Fact]
    public void PolicyEvaluator_AllowlistMode_EnforcesCommandsDenyPriorityPathHijackAndShell()
    {
        var policy = new AgentPolicyConfig
        {
            AllowedCommands = ["git", "dotnet", "rm"],
            DeniedCommands = ["rm"],
        };

        var unixEvaluator = new AgentPolicyEvaluator(policy, isWindowsOverride: false);

        // Allowed bare command passes
        Assert.True(unixEvaluator.Evaluate(MakeOpen(["git", "status"]), _tempRoot).Allowed);
        Assert.True(unixEvaluator.Evaluate(MakeOpen(["dotnet", "--info"]), _tempRoot).Allowed);

        // Unlisted command denied
        var unlisted = unixEvaluator.Evaluate(MakeOpen(["curl", "https://example.com"]), _tempRoot);
        Assert.False(unlisted.Allowed);
        Assert.Equal(MirrorErrorCodes.PolicyDenied, unlisted.ErrorCode);

        // DeniedCommands takes strict priority over AllowedCommands (bare and path-qualified)
        var deniedBare = unixEvaluator.Evaluate(MakeOpen(["rm", "-rf", "/tmp/x"]), _tempRoot);
        Assert.False(deniedBare.Allowed);
        Assert.Equal(MirrorErrorCodes.PolicyDenied, deniedBare.ErrorCode);

        var deniedPath = unixEvaluator.Evaluate(MakeOpen(["/usr/bin/rm", "-f", "a"]), _tempRoot);
        Assert.False(deniedPath.Allowed);
        Assert.Equal(MirrorErrorCodes.PolicyDenied, deniedPath.ErrorCode);

        // Directory-qualified hijack blocked when allowlist only lists bare "git"
        var pathHijack = unixEvaluator.Evaluate(MakeOpen(["/tmp/evil/git", "status"]), _tempRoot);
        Assert.False(pathHijack.Allowed);
        Assert.Equal(MirrorErrorCodes.PolicyDenied, pathHijack.ErrorCode);

        // Path traversal blocked
        var traversal = unixEvaluator.Evaluate(MakeOpen(["../git", "status"]), _tempRoot);
        Assert.False(traversal.Allowed);
        Assert.Equal(MirrorErrorCodes.PolicyDenied, traversal.ErrorCode);

        // Shell disabled by default in allowlist mode
        var shellBlocked = unixEvaluator.Evaluate(MakeOpen(["git", "status"], shell: true), _tempRoot);
        Assert.False(shellBlocked.Allowed);
        Assert.Equal(MirrorErrorCodes.PolicyDenied, shellBlocked.ErrorCode);

        // Windows case-insensitive and .exe suffix normalization
        var winEvaluator = new AgentPolicyEvaluator(policy, isWindowsOverride: true);
        Assert.True(winEvaluator.Evaluate(MakeOpen(["GIT.EXE", "status"]), _tempRoot).Allowed);
        Assert.True(winEvaluator.Evaluate(MakeOpen(["DotNet", "test"]), _tempRoot).Allowed);
        Assert.False(winEvaluator.Evaluate(MakeOpen(["RM.EXE", "x"]), _tempRoot).Allowed);

        // Explicit AllowShell = true overrides default shell lock
        var shellEnabledEvaluator = new AgentPolicyEvaluator(policy with { AllowShell = true }, isWindowsOverride: false);
        Assert.True(shellEnabledEvaluator.Evaluate(MakeOpen(["git", "status"], shell: true), _tempRoot).Allowed);
    }

    [Fact]
    public void PolicyEvaluator_AllowedCwds_EnforcesCanonicalDirectoryBoundary()
    {
        var workspaceRoot = Path.Combine(_tempRoot, "workspace");
        var subDir = Path.Combine(workspaceRoot, "repo", "src");
        var siblingDir = Path.Combine(_tempRoot, "workspace-evil");
        var escapeDir = Path.Combine(workspaceRoot, "..", "outside");
        Directory.CreateDirectory(subDir);
        Directory.CreateDirectory(siblingDir);

        var evaluator = new AgentPolicyEvaluator(new AgentPolicyConfig
        {
            AllowedCwds = [workspaceRoot],
        });

        Assert.True(evaluator.Evaluate(MakeOpen(["git"]), workspaceRoot).Allowed);
        Assert.True(evaluator.Evaluate(MakeOpen(["git"]), subDir).Allowed);

        var siblingResult = evaluator.Evaluate(MakeOpen(["git"]), siblingDir);
        Assert.False(siblingResult.Allowed);
        Assert.Equal(MirrorErrorCodes.PolicyDenied, siblingResult.ErrorCode);

        var escapeResult = evaluator.Evaluate(MakeOpen(["git"]), escapeDir);
        Assert.False(escapeResult.Allowed);
        Assert.Equal(MirrorErrorCodes.PolicyDenied, escapeResult.ErrorCode);
    }

    [Theory]
    [InlineData("PATH")]
    [InlineData("LD_PRELOAD")]
    [InlineData("LD_LIBRARY_PATH")]
    [InlineData("DYLD_INSERT_LIBRARIES")]
    [InlineData("NODE_OPTIONS")]
    [InlineData("PYTHONSTARTUP")]
    [InlineData("PYTHONPATH")]
    [InlineData("DOTNET_STARTUP_HOOKS")]
    [InlineData("COMPLUS_StartupHooks")]
    public void PolicyEvaluator_AllowlistMode_BlocksDangerousEnvKeysUnlessExplicitlyAllowed(string dangerousKey)
    {
        var allowlistPolicy = new AgentPolicyConfig
        {
            AllowedCommands = ["git"],
        };
        var evaluator = new AgentPolicyEvaluator(allowlistPolicy);

        var blocked = evaluator.Evaluate(
            MakeOpen(["git"], env: new Dictionary<string, string> { [dangerousKey] = "malicious" }),
            _tempRoot);
        Assert.False(blocked.Allowed);
        Assert.Equal(MirrorErrorCodes.PolicyDenied, blocked.ErrorCode);

        // Safe env key passes when AllowedEnvKeys is unset
        var safeAllowed = evaluator.Evaluate(
            MakeOpen(["git"], env: new Dictionary<string, string> { ["GIT_AUTHOR_NAME"] = "bot" }),
            _tempRoot);
        Assert.True(safeAllowed.Allowed);

        // Explicit AllowedEnvKeys allows listed keys and rejects unlisted ones
        var explicitEnvEvaluator = new AgentPolicyEvaluator(allowlistPolicy with
        {
            AllowedEnvKeys = [dangerousKey, "APP_ENV"],
        });

        Assert.True(explicitEnvEvaluator.Evaluate(
            MakeOpen(["git"], env: new Dictionary<string, string> { [dangerousKey] = "approved", ["APP_ENV"] = "ci" }),
            _tempRoot).Allowed);

        var unlistedEnv = explicitEnvEvaluator.Evaluate(
            MakeOpen(["git"], env: new Dictionary<string, string> { ["OTHER_VAR"] = "1" }),
            _tempRoot);
        Assert.False(unlistedEnv.Allowed);
        Assert.Equal(MirrorErrorCodes.PolicyDenied, unlistedEnv.ErrorCode);
    }

    [Fact]
    public void PolicyEvaluator_RequireE2eeAndDevicePoliciesOverride_WorkCorrectly()
    {
        var basePolicy = new AgentPolicyConfig
        {
            AllowedCommands = ["git"],
            RequireE2ee = true,
            DevicePolicies = new Dictionary<string, DevicePolicyOverride>
            {
                ["dev-admin-01"] = new DevicePolicyOverride
                {
                    AllowedCommands = ["git", "dotnet"],
                    AllowShell = true,
                    RequireE2ee = false,
                },
            },
        };

        var evaluator = new AgentPolicyEvaluator(basePolicy);

        // Standard device without E2EE is rejected with e2ee_required
        var missingE2ee = evaluator.Evaluate(MakeOpen(["git"]), _tempRoot, "dev-regular-01");
        Assert.False(missingE2ee.Allowed);
        Assert.Equal(MirrorErrorCodes.E2eeRequired, missingE2ee.ErrorCode);

        // Unsupported E2EE algorithm rejected with e2ee_handshake_failed
        var badAlg = evaluator.Evaluate(
            MakeOpen(["git"], e2ee: new E2eeHandshakePayload { Algorithm = "rsa-oaep", EphemeralPublicKey = "abc" }),
            _tempRoot,
            "dev-regular-01");
        Assert.False(badAlg.Allowed);
        Assert.Equal(MirrorErrorCodes.E2eeHandshakeFailed, badAlg.ErrorCode);

        // Valid E2EE passes for regular device on git, denied on dotnet
        var validE2ee = new E2eeHandshakePayload
        {
            Algorithm = MirrorProtocolConstants.E2eeAlgorithmX25519Aes256Gcm,
            EphemeralPublicKey = MirrorE2eeSession.GenerateEphemeralKeyPair().PublicKeyBase64Url,
        };
        Assert.True(evaluator.Evaluate(MakeOpen(["git"], e2ee: validE2ee), _tempRoot, "dev-regular-01").Allowed);
        Assert.False(evaluator.Evaluate(MakeOpen(["dotnet"], e2ee: validE2ee), _tempRoot, "dev-regular-01").Allowed);

        // Device-specific override allows dotnet + shell without E2EE for dev-admin-01
        Assert.True(evaluator.Evaluate(MakeOpen(["dotnet", "test"], shell: true), _tempRoot, "dev-admin-01").Allowed);
    }

    [Fact]
    public void AgentPolicyFileLoader_LoadsValidJsonMergesCliAndRejectsMalformedFiles()
    {
        var policyPath = Path.Combine(_tempRoot, "policy.json");
        var json = """
        {
          "allowShell": false,
          "allowedCommands": ["git"],
          "deniedCommands": ["rm"],
          "allowedEnvKeys": ["CI"],
          "requireE2EE": true,
          "devicePolicies": {
            "dev-01": {
              "allowedCommands": ["git", "dotnet"]
            }
          }
        }
        """;
        File.WriteAllText(policyPath, json, Encoding.UTF8);

        var loaded = AgentPolicyFileLoader.LoadFromFile(policyPath);
        Assert.True(loaded.IsAllowlistMode);
        Assert.False(loaded.EffectiveAllowShell);
        Assert.True(loaded.RequireE2ee);
        Assert.Equal(["git"], loaded.AllowedCommands);
        Assert.Equal(["rm"], loaded.DeniedCommands);
        Assert.Equal(["CI"], loaded.AllowedEnvKeys);
        Assert.NotNull(loaded.DevicePolicies);
        Assert.True(loaded.DevicePolicies!.ContainsKey("dev-01"));

        var merged = AgentPolicyFileLoader.MergeCliOverrides(
            loaded,
            allowCommands: ["dotnet", "git"],
            exposeTools: ["git", "dotnet"]);
        Assert.Equal(["git", "dotnet"], merged.AllowedCommands);
        Assert.Equal(["git", "dotnet"], merged.ExposeTools);
        Assert.True(merged.RequireE2ee);

        // Missing file and invalid JSON throw CommandUsageException
        Assert.Throws<CommandUsageException>(() => AgentPolicyFileLoader.LoadFromFile(Path.Combine(_tempRoot, "missing.json")));

        var brokenPath = Path.Combine(_tempRoot, "broken.json");
        File.WriteAllText(brokenPath, "{ not-valid-json", Encoding.UTF8);
        Assert.Throws<CommandUsageException>(() => AgentPolicyFileLoader.LoadFromFile(brokenPath));
    }

    [Fact]
    public void ToolCapabilityProber_ProbesUnixAndWindowsPathsDeterministically()
    {
        var unixFiles = new HashSet<string>(StringComparer.Ordinal)
        {
            Path.Combine("/usr/bin", "git"),
            Path.Combine("/usr/local/bin", "dotnet"),
        };

        var unixProber = new ToolCapabilityProber(
            getPathEnv: () => "/usr/bin:/usr/local/bin",
            getPathExtEnv: () => null,
            fileExists: p => unixFiles.Contains(p),
            isWindowsOverride: false);

        var unixCaps = unixProber.BuildCapabilities(new AgentPolicyConfig
        {
            AllowedCommands = ["git", "dotnet", "missing-tool"],
            RequireE2ee = true,
        });

        Assert.Equal("allowlist", unixCaps.PolicyMode);
        Assert.False(unixCaps.AllowShell);
        Assert.True(unixCaps.SupportsE2ee);
        Assert.True(unixCaps.RequireE2ee);
        Assert.True(unixCaps.SupportsDetach);
        Assert.NotNull(unixCaps.ExposedTools);
        Assert.Equal(3, unixCaps.ExposedTools!.Count);
        Assert.True(unixCaps.ExposedTools[0].Available);
        Assert.Equal(Path.Combine("/usr/bin", "git"), unixCaps.ExposedTools[0].Path);
        Assert.True(unixCaps.ExposedTools[1].Available);
        Assert.Equal(Path.Combine("/usr/local/bin", "dotnet"), unixCaps.ExposedTools[1].Path);
        Assert.False(unixCaps.ExposedTools[2].Available);
        Assert.Null(unixCaps.ExposedTools[2].Path);

        // Windows probing appends PATHEXT (.exe / .cmd)
        var winFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.Combine(@"C:\Tools", "git.exe"),
            Path.Combine(@"C:\Scripts", "build.cmd"),
        };
        var winProber = new ToolCapabilityProber(
            getPathEnv: () => @"C:\Tools;C:\Scripts",
            getPathExtEnv: () => ".EXE;.CMD",
            fileExists: p => winFiles.Contains(p),
            isWindowsOverride: true);

        var winCaps = winProber.BuildCapabilities(new AgentPolicyConfig
        {
            ExposeTools = ["git", "build", "absent"],
        });

        Assert.Equal("unrestricted", winCaps.PolicyMode);
        Assert.True(winCaps.AllowShell);
        Assert.Equal(3, winCaps.ExposedTools!.Count);
        Assert.True(winCaps.ExposedTools[0].Available);
        Assert.EndsWith("git.exe", winCaps.ExposedTools[0].Path, StringComparison.OrdinalIgnoreCase);
        Assert.True(winCaps.ExposedTools[1].Available);
        Assert.EndsWith("build.cmd", winCaps.ExposedTools[1].Path, StringComparison.OrdinalIgnoreCase);
        Assert.False(winCaps.ExposedTools[2].Available);
    }

    [Fact]
    public void MirrorE2eeSession_LargeBidirectionalStreamingAndSecurityChecks()
    {
        var clientKeys = MirrorE2eeSession.GenerateEphemeralKeyPair();
        var agentKeys = MirrorE2eeSession.GenerateEphemeralKeyPair();
        var agentIdentity = Ed25519DeviceCrypto.GenerateKeyPair();
        const string agentId = "agent-e2ee-01";
        const string agentDeviceId = "dev-agente2ee0001";
        const string requestId = "req_e2ee_large_stream_01";

        var signedAgentHandshake = MirrorE2eeSession.SignAgentHandshake(
            requestId,
            agentId,
            agentDeviceId,
            agentIdentity.PublicKeyBase64Url,
            agentIdentity.SeedBase64Url,
            clientKeys.PublicKeyBase64Url,
            agentKeys.PublicKeyBase64Url);

        using var clientSession = MirrorE2eeSession.CreateForClient(
            requestId,
            agentId,
            clientKeys,
            signedAgentHandshake,
            pinnedAgentPublicKey: agentIdentity.PublicKeyBase64Url,
            pinnedAgentDeviceId: agentDeviceId);
        using var agentSession = MirrorE2eeSession.CreateForAgent(
            requestId,
            agentKeys,
            new E2eeHandshakePayload
            {
                Algorithm = MirrorProtocolConstants.E2eeAlgorithmX25519Aes256Gcm,
                EphemeralPublicKey = clientKeys.PublicKeyBase64Url,
            });

        // 256 KiB random data across STDIN, STDOUT, and STDERR using max E2EE chunk size (65512B) + empty FIN
        var stdinPlain = RandomNumberGenerator.GetBytes(256 * 1024 + 333);
        var stdoutPlain = RandomNumberGenerator.GetBytes(256 * 1024 + 777);
        var stderrPlain = RandomNumberGenerator.GetBytes(90 * 1024 + 19);

        var recoveredStdin = RoundTripLargeChannel(stdinPlain, MirrorFrameType.StdinData, 1, clientSession, agentSession);
        var recoveredStdout = RoundTripLargeChannel(stdoutPlain, MirrorFrameType.StdoutData, 1, agentSession, clientSession);
        var recoveredStderr = RoundTripLargeChannel(stderrPlain, MirrorFrameType.StderrData, 1, agentSession, clientSession);

        Assert.Equal(stdinPlain, recoveredStdin);
        Assert.Equal(stdoutPlain, recoveredStdout);
        Assert.Equal(stderrPlain, recoveredStderr);

        // Oversized chunk (> 65512) rejected
        var tooLarge = new byte[MirrorProtocolConstants.E2eeMaxPlaintextChunkBytes + 1];
        var oversizeEx = Assert.Throws<MirrorProtocolException>(() =>
            clientSession.EncryptFrame(MirrorFrameType.StdinData, 1, tooLarge, fin: false));
        Assert.Equal(MirrorErrorCodes.E2eeHandshakeFailed, oversizeEx.ErrorCode);

        // Wrong direction rejected (client encrypting stdout; agent decrypting stdout)
        var wrongDirEx = Assert.Throws<MirrorProtocolException>(() =>
            clientSession.EncryptFrame(MirrorFrameType.StdoutData, 1, "x"u8, fin: false));
        Assert.Equal(MirrorErrorCodes.E2eeHandshakeFailed, wrongDirEx.ErrorCode);

        // Disposed session throws ObjectDisposedException
        clientSession.Dispose();
        Assert.Throws<ObjectDisposedException>(() =>
            clientSession.EncryptFrame(MirrorFrameType.StdinData, 1, "x"u8, fin: false));
    }

    [Fact]
    public async Task AliasCommands_SetListShowRemoveExportShims_WorkInTextAndJson()
    {
        var store = new AliasStore();
        Func<FakeCommandContext> baseCtx = () => new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);

        // Invalid alias name rejected
        Assert.False(AliasNameValidator.IsValid(""));
        Assert.False(AliasNameValidator.IsValid("-bad"));
        Assert.False(AliasNameValidator.IsValid("bad/name"));
        Assert.True(AliasNameValidator.IsValid("rgit_1.0-prod"));

        // 1. Set two aliases
        var set1Ctx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot)
        {
            UnmatchedTokens = ["--", "git", "status"],
        };
        var set1Cmd = new MirrorAliasSetCommand(store)
        {
            Name = "rgit",
            Target = "build-linux-01",
            Relay = "https://relay.example.com/",
            Cwd = "/workspace/app",
            TimeoutSeconds = 90,
            Env = ["CI=true", "LANG=C.UTF-8"],
            AuthMode = "device",
            E2ee = true,
        };
        Assert.Equal(ExitCodes.Success, await set1Cmd.ExecuteAsync(set1Ctx));
        using (var doc = JsonDocument.Parse(set1Ctx.OutputWriter.StdoutText))
        {
            Assert.True(doc.RootElement.GetProperty("saved").GetBoolean());
            var alias = doc.RootElement.GetProperty("alias");
            Assert.Equal("rgit", alias.GetProperty("name").GetString());
            Assert.Equal("build-linux-01", alias.GetProperty("target").GetString());
            Assert.Equal("https://relay.example.com", alias.GetProperty("relayUrl").GetString());
            Assert.True(alias.GetProperty("e2ee").GetBoolean());
        }

        var set2Ctx = new FakeCommandContext(OutputFormat.Text, tempRoot: _tempRoot)
        {
            UnmatchedTokens = ["dotnet", "test"],
        };
        var set2Cmd = new MirrorAliasSetCommand(store)
        {
            Name = "rtest",
            Target = "build-win-02",
        };
        Assert.Equal(ExitCodes.Success, await set2Cmd.ExecuteAsync(set2Ctx));
        Assert.Contains("Saved alias 'rtest'", set2Ctx.OutputWriter.StdoutText);

        // 2. List all & filter by --target
        var listAllCtx = baseCtx();
        Assert.Equal(ExitCodes.Success, await new MirrorAliasListCommand(store).ExecuteAsync(listAllCtx));
        using (var doc = JsonDocument.Parse(listAllCtx.OutputWriter.StdoutText))
        {
            Assert.Equal(2, doc.RootElement.GetProperty("count").GetInt32());
        }

        var listFilteredCtx = baseCtx();
        var listFilteredCmd = new MirrorAliasListCommand(store) { Target = "build-linux-01" };
        Assert.Equal(ExitCodes.Success, await listFilteredCmd.ExecuteAsync(listFilteredCtx));
        using (var doc = JsonDocument.Parse(listFilteredCtx.OutputWriter.StdoutText))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
            Assert.Equal("rgit", doc.RootElement.GetProperty("aliases")[0].GetProperty("name").GetString());
        }

        // 3. Show existing & missing
        var showCtx = baseCtx();
        Assert.Equal(ExitCodes.Success, await new MirrorAliasShowCommand(store) { Name = "rgit" }.ExecuteAsync(showCtx));
        using (var doc = JsonDocument.Parse(showCtx.OutputWriter.StdoutText))
        {
            Assert.True(doc.RootElement.GetProperty("found").GetBoolean());
            Assert.Equal("/workspace/app", doc.RootElement.GetProperty("alias").GetProperty("cwd").GetString());
        }

        var missingShowCtx = baseCtx();
        Assert.Equal(ExitCodes.RuntimeError, await new MirrorAliasShowCommand(store) { Name = "no-such-alias" }.ExecuteAsync(missingShowCtx));
        Assert.Contains("[mirror:alias_not_found]", missingShowCtx.OutputWriter.StderrText);

        // 4. Export shims (write -> skip without --force -> overwrite with --force)
        var shimDir = Path.Combine(_tempRoot, "shims");
        var exportCtx1 = baseCtx();
        Assert.Equal(ExitCodes.Success, await new MirrorAliasExportShimsCommand(store) { OutputDirectory = shimDir }.ExecuteAsync(exportCtx1));
        using (var doc = JsonDocument.Parse(exportCtx1.OutputWriter.StdoutText))
        {
            Assert.Equal(4, doc.RootElement.GetProperty("writtenCount").GetInt32());
            Assert.Equal(0, doc.RootElement.GetProperty("skippedCount").GetInt32());
        }

        var posixShim = File.ReadAllText(Path.Combine(shimDir, "rgit"));
        Assert.Contains("#!/usr/bin/env sh", posixShim);
        Assert.Contains("exec dotrack mirror run \"rgit\" -- \"$@\"", posixShim);

        var cmdShim = File.ReadAllText(Path.Combine(shimDir, "rgit.cmd"));
        Assert.Contains("@echo off", cmdShim);
        Assert.Contains("dotrack mirror run \"rgit\" -- %*", cmdShim);

        var exportCtx2 = baseCtx();
        Assert.Equal(ExitCodes.Success, await new MirrorAliasExportShimsCommand(store) { OutputDirectory = shimDir, Force = false }.ExecuteAsync(exportCtx2));
        using (var doc = JsonDocument.Parse(exportCtx2.OutputWriter.StdoutText))
        {
            Assert.Equal(0, doc.RootElement.GetProperty("writtenCount").GetInt32());
            Assert.Equal(4, doc.RootElement.GetProperty("skippedCount").GetInt32());
        }

        var exportCtx3 = baseCtx();
        Assert.Equal(ExitCodes.Success, await new MirrorAliasExportShimsCommand(store) { OutputDirectory = shimDir, Force = true }.ExecuteAsync(exportCtx3));
        using (var doc = JsonDocument.Parse(exportCtx3.OutputWriter.StdoutText))
        {
            Assert.Equal(4, doc.RootElement.GetProperty("writtenCount").GetInt32());
            Assert.Equal(0, doc.RootElement.GetProperty("skippedCount").GetInt32());
        }

        // 5. Remove alias
        var rmCtx = baseCtx();
        Assert.Equal(ExitCodes.Success, await new MirrorAliasRemoveCommand(store) { Name = "rtest" }.ExecuteAsync(rmCtx));
        using (var doc = JsonDocument.Parse(rmCtx.OutputWriter.StdoutText))
        {
            Assert.True(doc.RootElement.GetProperty("removed").GetBoolean());
        }

        Assert.Null(store.TryGet(rmCtx.Paths.DataDirectory, "rtest"));
        Assert.Single(store.List(rmCtx.Paths.DataDirectory));
    }

    [Fact]
    public async Task MirrorRunCommand_MergesExtraArgsPropagatesExitCodeAndHandlesMissingAlias()
    {
        var aliasStore = new AliasStore();
        var identityStore = new DeviceIdentityStore();
        var trustStore = new TrustedDeviceStore();
        var resolver = new MirrorCredentialResolver(new FakeEnvironmentVariableProvider());

        var runCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot)
        {
            UnmatchedTokens = ["--", "status", "--short"],
        };
        runCtx.SecretStore.SetSecret(
            MirrorProtocolConstants.SecretStoreScope,
            MirrorSecretKeys.DefaultCallerTokenKey,
            "tok_alias_test");

        aliasStore.Set(
            runCtx.Paths.DataDirectory,
            new CommandAliasRecord
            {
                Name = "rgit",
                Target = "build-01",
                RelayUrl = "https://relay.example.com",
                Argv = ["git", "-C", "/repo"],
                Cwd = "/workspace",
                Env = new Dictionary<string, string> { ["GIT_PAGER"] = "cat" },
                TimeoutSeconds = 45,
                AuthMode = "token",
            });

        // 1. Execute alias with trailing arguments after '--'
        var (clientWs, serverWs) = InMemoryWebSocket.CreatePair();
        await using var serverChannel = new MirrorWebSocketFrameChannel(serverWs);

        ExecOpenPayload? capturedOpen = null;
        var serverTask = Task.Run(async () =>
        {
            var openFrame = await serverChannel.ReceiveFrameAsync();
            Assert.NotNull(openFrame);
            capturedOpen = openFrame.Value.DecodeJsonPayload<ExecOpenPayload>();

            await serverChannel.SendFrameAsync(MirrorFrame.CreateJson(
                MirrorFrameType.ExecStarted,
                1,
                MirrorFrameFlags.None,
                new ExecStartedPayload { RequestId = capturedOpen.RequestId, Pid = 2002, StartedAt = "2026-12-17T06:00:00Z" }));

            await serverChannel.SendFrameAsync(MirrorFrame.CreateBinary(
                MirrorFrameType.StdoutData,
                1,
                "On branch develop\n"u8.ToArray(),
                fin: true));

            await serverChannel.SendFrameAsync(MirrorFrame.CreateJson(
                MirrorFrameType.ExecExit,
                1,
                MirrorFrameFlags.Fin,
                new ExecExitPayload
                {
                    RequestId = capturedOpen.RequestId,
                    ExitCode = 42,
                    DurationMs = 12,
                }));
        });

        var connector = new FakeWebSocketConnector((_, _) => Task.FromResult(new MirrorWebSocketFrameChannel(clientWs)));
        var execRunner = new MirrorExecRunner(connector);

        var runCmd = new MirrorRunCommand(aliasStore, execRunner, resolver, identityStore, trustStore)
        {
            Name = "rgit",
        };

        var exitCode = await runCmd.ExecuteAsync(runCtx);
        await serverTask;

        Assert.Equal(42, exitCode);
        Assert.NotNull(capturedOpen);
        Assert.Equal("build-01", capturedOpen!.AgentId);
        Assert.Equal(["git", "-C", "/repo", "status", "--short"], capturedOpen.Argv);
        Assert.Equal("/workspace", capturedOpen.Cwd);
        Assert.Equal(45, capturedOpen.TimeoutSec);
        Assert.Equal("tok_alias_test", capturedOpen.CallerToken);
        Assert.NotNull(capturedOpen.Env);
        Assert.Equal("cat", capturedOpen.Env!["GIT_PAGER"]);

        using (var doc = JsonDocument.Parse(runCtx.OutputWriter.StdoutText))
        {
            Assert.True(doc.RootElement.GetProperty("transportOk").GetBoolean());
            Assert.Equal(42, doc.RootElement.GetProperty("remoteExitCode").GetInt32());
            Assert.Equal("On branch develop\n", doc.RootElement.GetProperty("stdout").GetString());
        }

        // 2. Missing alias returns ExitCodes.RuntimeError with [mirror:alias_not_found]
        var missingCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var missingCmd = new MirrorRunCommand(aliasStore, execRunner, resolver, identityStore, trustStore)
        {
            Name = "unknown-alias",
        };
        var missingExit = await missingCmd.ExecuteAsync(missingCtx);
        Assert.Equal(ExitCodes.RuntimeError, missingExit);
        Assert.Contains("[mirror:alias_not_found]", missingCtx.OutputWriter.StderrText);
    }

    private static ExecOpenPayload MakeOpen(
        IReadOnlyList<string> argv,
        bool shell = false,
        IReadOnlyDictionary<string, string>? env = null,
        E2eeHandshakePayload? e2ee = null) => new()
        {
            RequestId = "req-policy-test",
            AgentId = "agent-01",
            Argv = argv,
            Shell = shell,
            Env = env,
            E2ee = e2ee,
        };

    private static byte[] RoundTripLargeChannel(
        byte[] plaintext,
        MirrorFrameType frameType,
        uint streamId,
        MirrorE2eeSession sender,
        MirrorE2eeSession receiver)
    {
        using var output = new MemoryStream(plaintext.Length);
        var offset = 0;
        while (offset < plaintext.Length)
        {
            var chunkLen = Math.Min(MirrorProtocolConstants.E2eeMaxPlaintextChunkBytes, plaintext.Length - offset);
            var chunk = plaintext.AsSpan(offset, chunkLen);
            var encrypted = sender.EncryptFrame(frameType, streamId, chunk, fin: false);
            var wire = MirrorFrameCodec.Encode(encrypted);
            var decoded = MirrorFrameCodec.Decode(wire);
            var decrypted = receiver.DecryptFrame(decoded);
            output.Write(decrypted, 0, decrypted.Length);
            offset += chunkLen;
        }

        // Also send an encrypted empty FIN frame to verify empty-FIN encryption/decryption
        var emptyFinEncrypted = sender.EncryptFrame(frameType, streamId, ReadOnlySpan<byte>.Empty, fin: true);
        Assert.True(emptyFinEncrypted.IsFin);
        Assert.True(emptyFinEncrypted.IsEncrypted);
        Assert.Equal(MirrorProtocolConstants.E2eeFrameOverheadBytes, emptyFinEncrypted.Payload.Length);

        var decodedFin = MirrorFrameCodec.Decode(MirrorFrameCodec.Encode(emptyFinEncrypted));
        var decryptedFin = receiver.DecryptFrame(decodedFin);
        Assert.Empty(decryptedFin);

        return output.ToArray();
    }
}
