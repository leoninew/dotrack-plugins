using Dotrack.Plugin.Mirror.Agent;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Security;

namespace Dotrack.Plugin.Mirror.Tests.TestHelpers;

internal sealed record TestAuthorizedDeviceFixture(
    DeviceAuthService DeviceAuth,
    TrustedDeviceStore TrustStore,
    Ed25519DeviceKeyPair AgentKeys,
    Ed25519DeviceKeyPair ClientKeys,
    string AgentDeviceId,
    string ClientDeviceId,
    string GrantId,
    string DeviceToken);

internal static class TestDeviceAuthHelper
{
    public static TestAuthorizedDeviceFixture CreateAuthorizedDevice(
        string dataDirectory,
        string agentId,
        string clientDeviceId = "dev-testclient0001",
        string agentDeviceId = "dev-testagent00001",
        TrustedDeviceStore? trustStore = null,
        JoinCodeStore? joinCodeStore = null,
        Ed25519DeviceKeyPair? agentKeys = null,
        Ed25519DeviceKeyPair? clientKeys = null)
    {
        var effectiveTrustStore = trustStore ?? new TrustedDeviceStore();
        var effectiveAgentKeys = agentKeys ?? Ed25519DeviceCrypto.GenerateKeyPair();
        var effectiveClientKeys = clientKeys ?? Ed25519DeviceCrypto.GenerateKeyPair();

        var approved = effectiveTrustStore.ApproveDirect(
            dataDirectory,
            clientDeviceId: clientDeviceId,
            deviceLabel: "test-client",
            keyAlgorithm: MirrorProtocolConstants.DeviceKeyAlgorithmEd25519,
            clientPublicKey: effectiveClientKeys.PublicKeyBase64Url,
            clientFingerprint: effectiveClientKeys.Fingerprint);

        var deviceAuth = new DeviceAuthService(
            effectiveTrustStore,
            dataDirectory,
            agentId,
            agentDeviceId: agentDeviceId,
            agentPublicKey: effectiveAgentKeys.PublicKeyBase64Url,
            agentFingerprint: effectiveAgentKeys.Fingerprint,
            joinCodeStore: joinCodeStore);

        var challenge = deviceAuth.HandleChallenge(new DeviceAuthChallengePayload
        {
            RequestId = "req_test_chl_" + Guid.NewGuid().ToString("N")[..12],
            AgentId = agentId,
            ClientDeviceId = clientDeviceId,
        });

        if (!challenge.Ok || string.IsNullOrEmpty(challenge.ChallengeId) || string.IsNullOrEmpty(challenge.Nonce))
        {
            throw new InvalidOperationException($"Failed to mint test device challenge: {challenge.ErrorCode}");
        }

        var canonical = Ed25519DeviceCrypto.BuildDeviceAuthMessage(
            agentId,
            clientDeviceId,
            challenge.ChallengeId,
            challenge.Nonce);
        var signature = Ed25519DeviceCrypto.SignBase64Url(effectiveClientKeys.SeedBase64Url, canonical);

        var exchange = deviceAuth.HandleExchange(new DeviceAuthExchangePayload
        {
            RequestId = "req_test_ex_" + Guid.NewGuid().ToString("N")[..12],
            AgentId = agentId,
            ChallengeId = challenge.ChallengeId,
            ClientDeviceId = clientDeviceId,
            Signature = signature,
        });

        if (!exchange.Ok || string.IsNullOrEmpty(exchange.DeviceToken))
        {
            throw new InvalidOperationException($"Failed to mint test device token: {exchange.ErrorCode}");
        }

        return new TestAuthorizedDeviceFixture(
            deviceAuth,
            effectiveTrustStore,
            effectiveAgentKeys,
            effectiveClientKeys,
            agentDeviceId,
            clientDeviceId,
            approved.GrantId,
            exchange.DeviceToken);
    }

    public static (DeviceIdentity Identity, string CachedToken) SeedClientIdentity(
        FakeCommandContext ctx,
        DeviceIdentityStore identityStore,
        TrustedDeviceStore trustStore,
        string targetAgentId,
        string relayUrl,
        string cachedToken = "mdt_test_cached_grant_token",
        Ed25519DeviceKeyPair? pinnedAgentKeys = null,
        string? pinnedAgentDeviceId = null)
    {
        var identity = identityStore.EnsureInitialized(
            ctx.Paths.DataDirectory,
            ctx.Secrets,
            new DeviceInitOptions { AllowCleartextFallback = true }).Identity;

        ctx.Secrets.SetSecret(
            MirrorProtocolConstants.SecretStoreScope,
            MirrorSecretKeys.DeviceGrantTokenPrefix + targetAgentId,
            cachedToken);

        if (pinnedAgentKeys is not null)
        {
            trustStore.SavePairedTarget(
                ctx.Paths.DataDirectory,
                new PairedTargetRecord
                {
                    AgentId = targetAgentId,
                    RelayUrl = relayUrl,
                    GrantId = "grt_0123456789abcdef01234567",
                    ClientDeviceId = identity.DeviceId,
                    DeviceFingerprint = identity.Fingerprint,
                    AgentDeviceId = pinnedAgentDeviceId ?? "dev-pinned-agent-01",
                    AgentPublicKey = pinnedAgentKeys.PublicKeyBase64Url,
                    AgentFingerprint = pinnedAgentKeys.Fingerprint,
                    PairedAt = DateTimeOffset.UtcNow.ToString("O"),
                });
        }

        return (identity, cachedToken);
    }
}
