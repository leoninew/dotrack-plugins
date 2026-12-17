using System.Text.Json;
using DotRack.Abstractions.Commands;
using DotRack.Abstractions.Output;
using DotRack.Plugin.Mirror.Commands;
using DotRack.Plugin.Mirror.Protocol;
using DotRack.Plugin.Mirror.Security;
using DotRack.Plugin.Mirror.Tests.TestHelpers;
using Xunit;

namespace DotRack.Plugin.Mirror.Tests;

public sealed class CredentialAndAuthTests
{
    [Fact]
    public void CredentialResolver_EnforcesStrictPriorityOrder()
    {
        var env = new FakeEnvironmentVariableProvider();
        var store = new InMemorySecretStore();
        var resolver = new MirrorCredentialResolver(env);

        // 1. Default secret in ISecretStore
        store.SetSecret(MirrorProtocolConstants.SecretStoreScope, "agent-secret", "default-secret-val");
        var resolvedDefault = resolver.Resolve(store, MirrorSecretKind.AgentSecret, agentId: "node-01");
        Assert.Equal("default-secret-val", resolvedDefault.Value);
        Assert.Equal(SecretSource.SecretStoreDefault, resolvedDefault.Source);
        Assert.Equal("agent-secret", resolvedDefault.SourceIdentifier);

        // 2. Node-scoped secret beats default secret
        store.SetSecret(MirrorProtocolConstants.SecretStoreScope, "agent-secret:node-01", "node-secret-val");
        var resolvedNode = resolver.Resolve(store, MirrorSecretKind.AgentSecret, agentId: "node-01");
        Assert.Equal("node-secret-val", resolvedNode.Value);
        Assert.Equal(SecretSource.SecretStoreAgent, resolvedNode.Source);
        Assert.Equal("agent-secret:node-01", resolvedNode.SourceIdentifier);

        // Another agent falls back to default
        var resolvedOtherNode = resolver.Resolve(store, MirrorSecretKind.AgentSecret, agentId: "node-02");
        Assert.Equal("default-secret-val", resolvedOtherNode.Value);
        Assert.Equal(SecretSource.SecretStoreDefault, resolvedOtherNode.Source);

        // 3. Environment variable beats node-scoped ISecretStore key
        env.Set(MirrorSecretKeys.EnvAgentSecret, "env-secret-val");
        var resolvedEnv = resolver.Resolve(store, MirrorSecretKind.AgentSecret, agentId: "node-01");
        Assert.Equal("env-secret-val", resolvedEnv.Value);
        Assert.Equal(SecretSource.Environment, resolvedEnv.Source);
        Assert.Equal(MirrorSecretKeys.EnvAgentSecret, resolvedEnv.SourceIdentifier);

        // 4. Explicit CLI override beats environment variable
        var resolvedCli = resolver.Resolve(store, MirrorSecretKind.AgentSecret, agentId: "node-01", explicitOverride: "cli-override");
        Assert.Equal("cli-override", resolvedCli.Value);
        Assert.Equal(SecretSource.CommandLine, resolvedCli.Source);
    }

    [Fact]
    public void SecretHasher_ConstantTimeVerificationMatchesRawAndPrefixedDigests()
    {
        const string secret = "tok_super_secret_value_123456";
        var hex = MirrorSecretHasher.ComputeSha256Hex(secret);
        var prefixed = MirrorSecretHasher.ComputeSha256Prefixed(secret);

        Assert.Equal(64, hex.Length);
        Assert.Equal("sha256:" + hex, prefixed);
        Assert.True(MirrorSecretHasher.FixedTimeEqualsSecret(secret, secret));
        Assert.False(MirrorSecretHasher.FixedTimeEqualsSecret(secret, "different"));
        Assert.False(MirrorSecretHasher.FixedTimeEqualsSecret(secret, null));

        Assert.True(MirrorSecretHasher.FixedTimeVerifyAgainstHash(secret, hex));
        Assert.True(MirrorSecretHasher.FixedTimeVerifyAgainstHash(secret, prefixed));
        Assert.False(MirrorSecretHasher.FixedTimeVerifyAgainstHash("wrong", prefixed));
        Assert.False(MirrorSecretHasher.FixedTimeVerifyAgainstHash(secret, "sha256:not-valid-hex"));
    }

    [Fact]
    public async Task MirrorAuthCommands_SetShowClear_UseSecretStoreAndNeverLeakPlaintext()
    {
        const string agentSecretPlaintext = "sec_never_print_this_agent_secret_987654";
        const string callerTokenPlaintext = "tok_never_print_this_caller_token_654321";

        var store = new InMemorySecretStore { RequireCleartextFallbackFlag = true };
        var env = new FakeEnvironmentVariableProvider();
        var resolver = new MirrorCredentialResolver(env);

        // 1. Without --allow-cleartext-fallback, headless SecretStoreException returns RuntimeError cleanly
        var failCtx = new FakeCommandContext(OutputFormat.Json, stdinText: agentSecretPlaintext + "\r\n", secretStore: store);
        var failSetCmd = new MirrorAuthSetCommand
        {
            Kind = "agent-secret",
            AgentId = "build-linux-01",
            TokenStdin = true,
            AllowCleartextFallback = false,
        };
        Assert.Equal(ExitCodes.RuntimeError, await failSetCmd.ExecuteAsync(failCtx));
        Assert.DoesNotContain(agentSecretPlaintext, failCtx.OutputWriter.StdoutText, StringComparison.Ordinal);
        Assert.DoesNotContain(agentSecretPlaintext, failCtx.OutputWriter.StderrText, StringComparison.Ordinal);

        // 2. With --allow-cleartext-fallback and --token-stdin (reads via ICommandStreams.StandardInput)
        var setAgentCtx = new FakeCommandContext(OutputFormat.Json, stdinText: agentSecretPlaintext + "\r\n", secretStore: store);
        var setAgentCmd = new MirrorAuthSetCommand
        {
            Kind = "agent-secret",
            AgentId = "build-linux-01",
            TokenStdin = true,
            AllowCleartextFallback = true,
        };
        Assert.Equal(ExitCodes.Success, await setAgentCmd.ExecuteAsync(setAgentCtx));
        Assert.Equal(agentSecretPlaintext, store.TryGetSecret(MirrorProtocolConstants.SecretStoreScope, "agent-secret:build-linux-01"));
        Assert.True(store.LastSetOptions?.AllowClearTextFallback);
        Assert.DoesNotContain(agentSecretPlaintext, setAgentCtx.OutputWriter.StdoutText, StringComparison.Ordinal);

        // 3. Set caller-token via --value
        var setCallerCtx = new FakeCommandContext(OutputFormat.Text, secretStore: store);
        var setCallerCmd = new MirrorAuthSetCommand
        {
            Kind = "caller-token",
            Value = callerTokenPlaintext,
            AllowCleartextFallback = true,
        };
        Assert.Equal(ExitCodes.Success, await setCallerCmd.ExecuteAsync(setCallerCtx));
        Assert.Equal(callerTokenPlaintext, store.TryGetSecret(MirrorProtocolConstants.SecretStoreScope, "caller-token"));

        // 4. Show in JSON and Text formats NEVER prints plaintext secrets
        var showJsonCtx = new FakeCommandContext(OutputFormat.Json, secretStore: store);
        var showCmd = new MirrorAuthShowCommand(resolver) { AgentId = "build-linux-01" };
        Assert.Equal(ExitCodes.Success, await showCmd.ExecuteAsync(showJsonCtx));

        Assert.DoesNotContain(agentSecretPlaintext, showJsonCtx.OutputWriter.StdoutText, StringComparison.Ordinal);
        Assert.DoesNotContain(callerTokenPlaintext, showJsonCtx.OutputWriter.StdoutText, StringComparison.Ordinal);
        Assert.DoesNotContain(agentSecretPlaintext, showJsonCtx.OutputWriter.StderrText, StringComparison.Ordinal);

        using (var doc = JsonDocument.Parse(showJsonCtx.OutputWriter.StdoutText))
        {
            Assert.Equal(MirrorProtocolConstants.SecretStoreScope, doc.RootElement.GetProperty("scope").GetString());
            var keys = doc.RootElement.GetProperty("storedKeys").EnumerateArray().Select(static e => e.GetString()).ToArray();
            Assert.Contains("agent-secret:build-linux-01", keys);
            Assert.Contains("caller-token", keys);
        }

        var showTextCtx = new FakeCommandContext(OutputFormat.Text, secretStore: store);
        Assert.Equal(ExitCodes.Success, await showCmd.ExecuteAsync(showTextCtx));
        Assert.DoesNotContain(agentSecretPlaintext, showTextCtx.OutputWriter.StdoutText, StringComparison.Ordinal);
        Assert.DoesNotContain(callerTokenPlaintext, showTextCtx.OutputWriter.StdoutText, StringComparison.Ordinal);

        // 5. Clear specific key
        var clearOneCtx = new FakeCommandContext(OutputFormat.Json, secretStore: store);
        var clearOneCmd = new MirrorAuthClearCommand { Kind = "caller-token" };
        Assert.Equal(ExitCodes.Success, await clearOneCmd.ExecuteAsync(clearOneCtx));
        Assert.Null(store.TryGetSecret(MirrorProtocolConstants.SecretStoreScope, "caller-token"));
        Assert.NotNull(store.TryGetSecret(MirrorProtocolConstants.SecretStoreScope, "agent-secret:build-linux-01"));

        // 6. Clear all
        var clearAllCtx = new FakeCommandContext(OutputFormat.Json, secretStore: store);
        var clearAllCmd = new MirrorAuthClearCommand { All = true };
        Assert.Equal(ExitCodes.Success, await clearAllCmd.ExecuteAsync(clearAllCtx));
        Assert.Empty(store.ListKeys(MirrorProtocolConstants.SecretStoreScope));
    }

    [Fact]
    public async Task MirrorAuthSetCommand_RejectsInvalidUsage()
    {
        var ctx = new FakeCommandContext();

        var bothCmd = new MirrorAuthSetCommand { Kind = "agent-secret", Value = "abc", TokenStdin = true };
        await Assert.ThrowsAsync<CommandUsageException>(() => bothCmd.ExecuteAsync(ctx));

        var relayWithAgentCmd = new MirrorAuthSetCommand { Kind = "relay-api-token", AgentId = "node-01", Value = "abc" };
        await Assert.ThrowsAsync<CommandUsageException>(() => relayWithAgentCmd.ExecuteAsync(ctx));
    }
}
