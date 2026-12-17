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
        store.SetSecret(MirrorProtocolConstants.SecretStoreScope, "caller-token", "default-token-val");
        var resolvedDefault = resolver.Resolve(store, MirrorSecretKind.CallerToken, agentId: "node-01");
        Assert.Equal("default-token-val", resolvedDefault.Value);
        Assert.Equal(SecretSource.SecretStoreDefault, resolvedDefault.Source);
        Assert.Equal("caller-token", resolvedDefault.SourceIdentifier);

        // 2. Node-scoped secret beats default secret
        store.SetSecret(MirrorProtocolConstants.SecretStoreScope, "caller-token:node-01", "node-token-val");
        var resolvedNode = resolver.Resolve(store, MirrorSecretKind.CallerToken, agentId: "node-01");
        Assert.Equal("node-token-val", resolvedNode.Value);
        Assert.Equal(SecretSource.SecretStoreAgent, resolvedNode.Source);
        Assert.Equal("caller-token:node-01", resolvedNode.SourceIdentifier);

        // Another agent falls back to default
        var resolvedOtherNode = resolver.Resolve(store, MirrorSecretKind.CallerToken, agentId: "node-02");
        Assert.Equal("default-token-val", resolvedOtherNode.Value);
        Assert.Equal(SecretSource.SecretStoreDefault, resolvedOtherNode.Source);

        // 3. Environment variable beats node-scoped ISecretStore key
        env.Set(MirrorSecretKeys.EnvCallerToken, "env-token-val");
        var resolvedEnv = resolver.Resolve(store, MirrorSecretKind.CallerToken, agentId: "node-01");
        Assert.Equal("env-token-val", resolvedEnv.Value);
        Assert.Equal(SecretSource.Environment, resolvedEnv.Source);
        Assert.Equal(MirrorSecretKeys.EnvCallerToken, resolvedEnv.SourceIdentifier);

        // 4. Explicit CLI override beats environment variable
        var resolvedCli = resolver.Resolve(store, MirrorSecretKind.CallerToken, agentId: "node-01", explicitOverride: "cli-override");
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
        const string nodeCallerTokenPlaintext = "tok_never_print_this_node_caller_987654";
        const string relayApiTokenPlaintext = "api_never_print_this_relay_token_654321";

        var store = new InMemorySecretStore { RequireCleartextFallbackFlag = true };
        var env = new FakeEnvironmentVariableProvider();
        var resolver = new MirrorCredentialResolver(env);

        // 1. Without --allow-cleartext-fallback, headless SecretStoreException returns RuntimeError cleanly
        var failCtx = new FakeCommandContext(OutputFormat.Json, stdinText: nodeCallerTokenPlaintext + "\r\n", secretStore: store);
        var failSetCmd = new MirrorAuthSetCommand
        {
            Kind = "caller-token",
            AgentId = "build-linux-01",
            TokenStdin = true,
            AllowCleartextFallback = false,
        };
        Assert.Equal(ExitCodes.RuntimeError, await failSetCmd.ExecuteAsync(failCtx));
        Assert.DoesNotContain(nodeCallerTokenPlaintext, failCtx.OutputWriter.StdoutText, StringComparison.Ordinal);
        Assert.DoesNotContain(nodeCallerTokenPlaintext, failCtx.OutputWriter.StderrText, StringComparison.Ordinal);

        // 2. With --allow-cleartext-fallback and --token-stdin (reads via ICommandStreams.StandardInput)
        var setCallerNodeCtx = new FakeCommandContext(OutputFormat.Json, stdinText: nodeCallerTokenPlaintext + "\r\n", secretStore: store);
        var setCallerNodeCmd = new MirrorAuthSetCommand
        {
            Kind = "caller-token",
            AgentId = "build-linux-01",
            TokenStdin = true,
            AllowCleartextFallback = true,
        };
        Assert.Equal(ExitCodes.Success, await setCallerNodeCmd.ExecuteAsync(setCallerNodeCtx));
        Assert.Equal(nodeCallerTokenPlaintext, store.TryGetSecret(MirrorProtocolConstants.SecretStoreScope, "caller-token:build-linux-01"));
        Assert.True(store.LastSetOptions?.AllowClearTextFallback);
        Assert.DoesNotContain(nodeCallerTokenPlaintext, setCallerNodeCtx.OutputWriter.StdoutText, StringComparison.Ordinal);

        // 3. Set relay-api-token via --value
        var setRelayCtx = new FakeCommandContext(OutputFormat.Text, secretStore: store);
        var setRelayCmd = new MirrorAuthSetCommand
        {
            Kind = "relay-api-token",
            Value = relayApiTokenPlaintext,
            AllowCleartextFallback = true,
        };
        Assert.Equal(ExitCodes.Success, await setRelayCmd.ExecuteAsync(setRelayCtx));
        Assert.Equal(relayApiTokenPlaintext, store.TryGetSecret(MirrorProtocolConstants.SecretStoreScope, "relay-api-token"));

        // 4. Show in JSON and Text formats NEVER prints plaintext secrets and only lists caller-token + relay-api-token
        var showJsonCtx = new FakeCommandContext(OutputFormat.Json, secretStore: store);
        var showCmd = new MirrorAuthShowCommand(resolver) { AgentId = "build-linux-01" };
        Assert.Equal(ExitCodes.Success, await showCmd.ExecuteAsync(showJsonCtx));

        Assert.DoesNotContain(nodeCallerTokenPlaintext, showJsonCtx.OutputWriter.StdoutText, StringComparison.Ordinal);
        Assert.DoesNotContain(relayApiTokenPlaintext, showJsonCtx.OutputWriter.StdoutText, StringComparison.Ordinal);
        Assert.DoesNotContain(nodeCallerTokenPlaintext, showJsonCtx.OutputWriter.StderrText, StringComparison.Ordinal);

        using (var doc = JsonDocument.Parse(showJsonCtx.OutputWriter.StdoutText))
        {
            Assert.Equal(MirrorProtocolConstants.SecretStoreScope, doc.RootElement.GetProperty("scope").GetString());
            var keys = doc.RootElement.GetProperty("storedKeys").EnumerateArray().Select(static e => e.GetString()).ToArray();
            Assert.Contains("caller-token:build-linux-01", keys);
            Assert.Contains("relay-api-token", keys);

            var effectiveKinds = doc.RootElement.GetProperty("effective")
                .EnumerateArray()
                .Select(static e => e.GetProperty("kind").GetString()!)
                .ToArray();
            Assert.Equal(["caller-token", "relay-api-token"], effectiveKinds);
        }

        var showTextCtx = new FakeCommandContext(OutputFormat.Text, secretStore: store);
        Assert.Equal(ExitCodes.Success, await showCmd.ExecuteAsync(showTextCtx));
        Assert.DoesNotContain(nodeCallerTokenPlaintext, showTextCtx.OutputWriter.StdoutText, StringComparison.Ordinal);
        Assert.DoesNotContain(relayApiTokenPlaintext, showTextCtx.OutputWriter.StdoutText, StringComparison.Ordinal);

        // 5. Clear specific key
        var clearOneCtx = new FakeCommandContext(OutputFormat.Json, secretStore: store);
        var clearOneCmd = new MirrorAuthClearCommand { Kind = "relay-api-token" };
        Assert.Equal(ExitCodes.Success, await clearOneCmd.ExecuteAsync(clearOneCtx));
        Assert.Null(store.TryGetSecret(MirrorProtocolConstants.SecretStoreScope, "relay-api-token"));
        Assert.NotNull(store.TryGetSecret(MirrorProtocolConstants.SecretStoreScope, "caller-token:build-linux-01"));

        // 6. Clear all
        var clearAllCtx = new FakeCommandContext(OutputFormat.Json, secretStore: store);
        var clearAllCmd = new MirrorAuthClearCommand { All = true };
        Assert.Equal(ExitCodes.Success, await clearAllCmd.ExecuteAsync(clearAllCtx));
        Assert.Empty(store.ListKeys(MirrorProtocolConstants.SecretStoreScope));
    }

    [Fact]
    public async Task MirrorAuthSetAndClearCommands_RejectRemovedAgentSecretAndInvalidUsage()
    {
        var ctx = new FakeCommandContext();

        // Removed legacy kind 'agent-secret' must throw CommandUsageException (exit 2)
        var removedSetCmd = new MirrorAuthSetCommand { Kind = "agent-secret", Value = "abc" };
        await Assert.ThrowsAsync<CommandUsageException>(() => removedSetCmd.ExecuteAsync(ctx));

        var removedClearCmd = new MirrorAuthClearCommand { Kind = "agent-secret" };
        await Assert.ThrowsAsync<CommandUsageException>(() => removedClearCmd.ExecuteAsync(ctx));

        var bothCmd = new MirrorAuthSetCommand { Kind = "caller-token", Value = "abc", TokenStdin = true };
        await Assert.ThrowsAsync<CommandUsageException>(() => bothCmd.ExecuteAsync(ctx));

        var relayWithAgentCmd = new MirrorAuthSetCommand { Kind = "relay-api-token", AgentId = "node-01", Value = "abc" };
        await Assert.ThrowsAsync<CommandUsageException>(() => relayWithAgentCmd.ExecuteAsync(ctx));
    }
}
