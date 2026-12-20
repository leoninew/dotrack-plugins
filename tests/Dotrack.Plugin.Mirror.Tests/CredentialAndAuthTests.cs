using System.Text.Json;
using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Plugin.Mirror.Commands;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Security;
using Dotrack.Plugin.Mirror.Tests.TestHelpers;
using Xunit;

namespace Dotrack.Plugin.Mirror.Tests;

public sealed class CredentialAndAuthTests
{
    [Fact]
    public void CredentialResolver_EnforcesStrictPriorityOrder()
    {
        var env = new FakeEnvironmentVariableProvider();
        var store = new InMemorySecretStore();
        var resolver = new MirrorCredentialResolver(env);

        // 1. Default secret in ISecretStore
        store.SetSecret(MirrorProtocolConstants.SecretStoreScope, MirrorSecretKeys.DefaultRelayApiTokenKey, "default-relay-token");
        var resolvedDefault = resolver.Resolve(store, MirrorSecretKind.RelayApiToken);
        Assert.Equal("default-relay-token", resolvedDefault.Value);
        Assert.Equal(SecretSource.SecretStoreDefault, resolvedDefault.Source);
        Assert.Equal(MirrorSecretKeys.DefaultRelayApiTokenKey, resolvedDefault.SourceIdentifier);

        // 2. Environment variable beats ISecretStore key
        env.Set(MirrorSecretKeys.EnvRelayApiToken, "env-relay-token");
        var resolvedEnv = resolver.Resolve(store, MirrorSecretKind.RelayApiToken);
        Assert.Equal("env-relay-token", resolvedEnv.Value);
        Assert.Equal(SecretSource.Environment, resolvedEnv.Source);
        Assert.Equal(MirrorSecretKeys.EnvRelayApiToken, resolvedEnv.SourceIdentifier);

        // 3. Explicit CLI override beats environment variable
        var resolvedCli = resolver.Resolve(store, MirrorSecretKind.RelayApiToken, explicitOverride: "cli-override");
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
        const string relayApiTokenPlaintext = "api_never_print_this_relay_token_654321";
        const string relayApiTokenUpdated = "api_never_print_this_relay_token_987654";

        var store = new InMemorySecretStore { RequireCleartextFallbackFlag = true };
        var env = new FakeEnvironmentVariableProvider();
        var resolver = new MirrorCredentialResolver(env);

        // 1. Without --allow-cleartext-fallback, headless SecretStoreException returns RuntimeError cleanly
        var failCtx = new FakeCommandContext(OutputFormat.Json, stdinText: relayApiTokenPlaintext + "\r\n", secretStore: store);
        var failSetCmd = new MirrorAuthSetCommand
        {
            Kind = "relay-api-token",
            TokenStdin = true,
            AllowCleartextFallback = false,
        };
        Assert.Equal(ExitCodes.RuntimeError, await failSetCmd.ExecuteAsync(failCtx));
        Assert.DoesNotContain(relayApiTokenPlaintext, failCtx.OutputWriter.StdoutText, StringComparison.Ordinal);
        Assert.DoesNotContain(relayApiTokenPlaintext, failCtx.OutputWriter.StderrText, StringComparison.Ordinal);

        // 2. With --allow-cleartext-fallback and --token-stdin (reads via ICommandStreams.StandardInput)
        var setStdinCtx = new FakeCommandContext(OutputFormat.Json, stdinText: relayApiTokenPlaintext + "\r\n", secretStore: store);
        var setStdinCmd = new MirrorAuthSetCommand
        {
            Kind = "relay-api-token",
            TokenStdin = true,
            AllowCleartextFallback = true,
        };
        Assert.Equal(ExitCodes.Success, await setStdinCmd.ExecuteAsync(setStdinCtx));
        Assert.Equal(relayApiTokenPlaintext, store.TryGetSecret(MirrorProtocolConstants.SecretStoreScope, MirrorSecretKeys.DefaultRelayApiTokenKey));
        Assert.True(store.LastSetOptions?.AllowClearTextFallback);
        Assert.DoesNotContain(relayApiTokenPlaintext, setStdinCtx.OutputWriter.StdoutText, StringComparison.Ordinal);

        // 3. Update relay-api-token via --value
        var setRelayCtx = new FakeCommandContext(OutputFormat.Text, secretStore: store);
        var setRelayCmd = new MirrorAuthSetCommand
        {
            Kind = "relay-api-token",
            Value = relayApiTokenUpdated,
            AllowCleartextFallback = true,
        };
        Assert.Equal(ExitCodes.Success, await setRelayCmd.ExecuteAsync(setRelayCtx));
        Assert.Equal(relayApiTokenUpdated, store.TryGetSecret(MirrorProtocolConstants.SecretStoreScope, MirrorSecretKeys.DefaultRelayApiTokenKey));

        // 4. Show in JSON and Text formats NEVER prints plaintext secrets and only lists relay-api-token
        var showJsonCtx = new FakeCommandContext(OutputFormat.Json, secretStore: store);
        var showCmd = new MirrorAuthShowCommand(resolver);
        Assert.Equal(ExitCodes.Success, await showCmd.ExecuteAsync(showJsonCtx));

        Assert.DoesNotContain(relayApiTokenUpdated, showJsonCtx.OutputWriter.StdoutText, StringComparison.Ordinal);
        Assert.DoesNotContain(relayApiTokenUpdated, showJsonCtx.OutputWriter.StderrText, StringComparison.Ordinal);

        using (var doc = JsonDocument.Parse(showJsonCtx.OutputWriter.StdoutText))
        {
            Assert.Equal(MirrorProtocolConstants.SecretStoreScope, doc.RootElement.GetProperty("scope").GetString());
            var keys = doc.RootElement.GetProperty("storedKeys").EnumerateArray().Select(static e => e.GetString()).ToArray();
            Assert.Contains("relay-api-token", keys);

            var effectiveKinds = doc.RootElement.GetProperty("effective")
                .EnumerateArray()
                .Select(static e => e.GetProperty("kind").GetString()!)
                .ToArray();
            Assert.Equal(["relay-api-token"], effectiveKinds);
        }

        var showTextCtx = new FakeCommandContext(OutputFormat.Text, secretStore: store);
        Assert.Equal(ExitCodes.Success, await showCmd.ExecuteAsync(showTextCtx));
        Assert.DoesNotContain(relayApiTokenUpdated, showTextCtx.OutputWriter.StdoutText, StringComparison.Ordinal);

        // 5. Clear specific key
        var clearOneCtx = new FakeCommandContext(OutputFormat.Json, secretStore: store);
        var clearOneCmd = new MirrorAuthClearCommand { Kind = "relay-api-token" };
        Assert.Equal(ExitCodes.Success, await clearOneCmd.ExecuteAsync(clearOneCtx));
        Assert.Null(store.TryGetSecret(MirrorProtocolConstants.SecretStoreScope, "relay-api-token"));

        // 6. Clear all
        Assert.Equal(ExitCodes.Success, await setRelayCmd.ExecuteAsync(new FakeCommandContext(OutputFormat.Text, secretStore: store)));
        var clearAllCtx = new FakeCommandContext(OutputFormat.Json, secretStore: store);
        var clearAllCmd = new MirrorAuthClearCommand { All = true };
        Assert.Equal(ExitCodes.Success, await clearAllCmd.ExecuteAsync(clearAllCtx));
        Assert.Empty(store.ListKeys(MirrorProtocolConstants.SecretStoreScope));
    }

    [Fact]
    public async Task MirrorAuthSetAndClearCommands_RejectInvalidUsageAndRemovedCallerToken()
    {
        var ctx = new FakeCommandContext();

        var invalidSetKindCmd = new MirrorAuthSetCommand { Kind = "unknown-kind", Value = "abc" };
        await Assert.ThrowsAsync<CommandUsageException>(() => invalidSetKindCmd.ExecuteAsync(ctx));

        var removedCallerSetCmd = new MirrorAuthSetCommand { Kind = "caller-token", Value = "abc" };
        await Assert.ThrowsAsync<CommandUsageException>(() => removedCallerSetCmd.ExecuteAsync(ctx));

        var removedAgentSetCmd = new MirrorAuthSetCommand { Kind = "agent-secret", Value = "abc" };
        await Assert.ThrowsAsync<CommandUsageException>(() => removedAgentSetCmd.ExecuteAsync(ctx));

        var invalidClearKindCmd = new MirrorAuthClearCommand { Kind = "unknown-kind" };
        await Assert.ThrowsAsync<CommandUsageException>(() => invalidClearKindCmd.ExecuteAsync(ctx));

        var removedCallerClearCmd = new MirrorAuthClearCommand { Kind = "caller-token" };
        await Assert.ThrowsAsync<CommandUsageException>(() => removedCallerClearCmd.ExecuteAsync(ctx));

        var bothCmd = new MirrorAuthSetCommand { Kind = "relay-api-token", Value = "abc", TokenStdin = true };
        await Assert.ThrowsAsync<CommandUsageException>(() => bothCmd.ExecuteAsync(ctx));
    }
}
