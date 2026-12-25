using System.Text.Json;
using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Plugin.Mirror.Commands;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Relay;
using Dotrack.Plugin.Mirror.Security;
using Dotrack.Plugin.Mirror.Tests.TestHelpers;
using Xunit;

namespace Dotrack.Plugin.Mirror.Tests;

public sealed class TargetsAndPingCommandTests
{
    [Fact]
    public async Task MirrorTargetsCommand_SendsBearerTokenAndFormatsJsonAndText()
    {
        const string expectedToken = "tok_relay_api_0123456789";
        string? capturedAuthHeader = null;

        using var mockHandler = new InMemoryHttpMessageHandler(req =>
        {
            if (req.Path == "/v1/agents")
            {
                req.Headers.TryGetValue("Authorization", out capturedAuthHeader);
                if (capturedAuthHeader != $"Bearer {expectedToken}")
                {
                    return MockHttpResponse.Json(401, """{"code":"unauthorized","message":"Missing or invalid bearer token"}""");
                }

                return MockHttpResponse.Json(
                    200,
                    """{"agents":[{"agentId":"build-linux-01","generation":3,"os":"linux","arch":"amd64","hostname":"dev-box","workDir":"/workspace","agentVersion":"0.1.0","connectedAt":"2026-12-17T05:00:00Z","lastHeartbeatAt":"2026-12-17T05:00:20Z","activeStreams":1}]}""");
            }

            return MockHttpResponse.Text(404, "not found");
        });

        using var httpClient = mockHandler.CreateHttpClient();
        var relayHttpClient = new RelayHttpClient(httpClient);
        var env = new FakeEnvironmentVariableProvider();
        var resolver = new MirrorCredentialResolver(env);
        var store = new InMemorySecretStore();
        store.SetSecret(MirrorProtocolConstants.SecretStoreScope, MirrorSecretKeys.DefaultRelayApiTokenKey, expectedToken);

        var config = new Dictionary<string, string?>
        {
            [MirrorConfigurationKeys.RelayUrl] = mockHandler.BaseUri.ToString(),
        };

        // 1. JSON output
        var jsonCtx = new FakeCommandContext(OutputFormat.Json, config, secretStore: store);
        var cmd = new MirrorTargetsCommand(relayHttpClient, resolver, new DeviceIdentityStore());
        Assert.Equal(ExitCodes.Success, await cmd.ExecuteAsync(jsonCtx));
        Assert.Equal($"Bearer {expectedToken}", capturedAuthHeader);

        using (var doc = JsonDocument.Parse(jsonCtx.OutputWriter.StdoutText))
        {
            Assert.True(doc.RootElement.GetProperty("transportOk").GetBoolean());
            Assert.Equal(1, doc.RootElement.GetProperty("count").GetInt32());
            var agent = doc.RootElement.GetProperty("agents")[0];
            Assert.Equal("build-linux-01", agent.GetProperty("agentId").GetString());
            Assert.Equal(3, agent.GetProperty("generation").GetInt64());
        }

        // 2. Text output
        var textCtx = new FakeCommandContext(OutputFormat.Text, config, secretStore: store);
        Assert.Equal(ExitCodes.Success, await cmd.ExecuteAsync(textCtx));
        Assert.Contains("build-linux-01", textCtx.OutputWriter.StdoutText, StringComparison.Ordinal);
        Assert.Contains("linux/amd64", textCtx.OutputWriter.StdoutText, StringComparison.Ordinal);

        // 3. Unauthorized returns ExitCodeTransportError (255) with structured JSON error
        var unauthStore = new InMemorySecretStore();
        var unauthCtx = new FakeCommandContext(OutputFormat.Json, config, secretStore: unauthStore);
        var unauthExit = await cmd.ExecuteAsync(unauthCtx);
        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, unauthExit);
        Assert.Contains("[mirror:unauthorized]", unauthCtx.OutputWriter.StderrText, StringComparison.Ordinal);
        using (var doc = JsonDocument.Parse(unauthCtx.OutputWriter.StdoutText))
        {
            Assert.False(doc.RootElement.GetProperty("transportOk").GetBoolean());
            Assert.Equal(MirrorErrorCodes.Unauthorized, doc.RootElement.GetProperty("errorCode").GetString());
        }
    }

    [Fact]
    public async Task MirrorPingCommand_SendsPingAndComputesEndToEndAndRelayRtt()
    {
        var (clientWs, serverWs) = InMemoryWebSocket.CreatePair();
        await using var serverChannel = new MirrorWebSocketFrameChannel(serverWs);

        var serverTask = Task.Run(async () =>
        {
            var received = await serverChannel.ReceiveFrameAsync();
            Assert.NotNull(received);
            Assert.Equal(MirrorFrameType.Ping, received.Value.Type);
            Assert.Equal(0u, received.Value.StreamId);
            var ping = received.Value.DecodeJsonPayload<PingPayload>();
            Assert.Equal("build-linux-01", ping.AgentId);

            var pongFrame = MirrorFrame.CreateJson(
                MirrorFrameType.Pong,
                streamId: 0,
                MirrorFrameFlags.Fin,
                new PongPayload
                {
                    AgentId = ping.AgentId,
                    AgentOnline = true,
                    Generation = 5,
                    RelayRttMs = 4,
                    ClientTsMs = ping.ClientTsMs,
                });
            await serverChannel.SendFrameAsync(pongFrame);
        });

        var connector = new FakeWebSocketConnector((_, _) =>
            Task.FromResult(new MirrorWebSocketFrameChannel(clientWs)));

        var config = new Dictionary<string, string?>
        {
            [MirrorConfigurationKeys.RelayUrl] = "https://relay.example.com/subpath",
            [MirrorConfigurationKeys.DefaultTarget] = "build-linux-01",
        };

        var ctx = new FakeCommandContext(OutputFormat.Json, config);
        var cmd = new MirrorPingCommand(new MirrorPingService(connector), new TrustedDeviceStore());

        var exitCode = await cmd.ExecuteAsync(ctx);
        await serverTask;

        Assert.Equal(ExitCodes.Success, exitCode);
        Assert.Equal("wss://relay.example.com/subpath/exec/v1?agent=build-linux-01", connector.LastConnectedUri?.ToString());

        using var doc = JsonDocument.Parse(ctx.OutputWriter.StdoutText);
        Assert.True(doc.RootElement.GetProperty("transportOk").GetBoolean());
        Assert.Equal("build-linux-01", doc.RootElement.GetProperty("agentId").GetString());
        Assert.True(doc.RootElement.GetProperty("agentOnline").GetBoolean());
        Assert.Equal(5, doc.RootElement.GetProperty("generation").GetInt64());
        Assert.Equal(4, doc.RootElement.GetProperty("relayRttMs").GetInt64());
        Assert.True(doc.RootElement.GetProperty("endToEndRttMs").GetInt64() >= 0);
    }

    [Fact]
    public async Task MirrorPingCommand_AgentOfflineStreamReset_Returns255WithStructuredError()
    {
        var (clientWs, serverWs) = InMemoryWebSocket.CreatePair();
        await using var serverChannel = new MirrorWebSocketFrameChannel(serverWs);

        var serverTask = Task.Run(async () =>
        {
            var received = await serverChannel.ReceiveFrameAsync();
            Assert.NotNull(received);
            var resetFrame = MirrorFrame.CreateJson(
                MirrorFrameType.StreamReset,
                streamId: 0,
                MirrorFrameFlags.Fin,
                new StreamResetPayload
                {
                    Code = MirrorErrorCodes.AgentOffline,
                    Reason = "Target agent 'build-linux-01' is not connected",
                });
            await serverChannel.SendFrameAsync(resetFrame);
        });

        var connector = new FakeWebSocketConnector((_, _) =>
            Task.FromResult(new MirrorWebSocketFrameChannel(clientWs)));

        var ctx = new FakeCommandContext(OutputFormat.Json);
        var cmd = new MirrorPingCommand(new MirrorPingService(connector), new TrustedDeviceStore())
        {
            Relay = "http://127.0.0.1:8080",
            TargetArgument = "build-linux-01",
        };

        var exitCode = await cmd.ExecuteAsync(ctx);
        await serverTask;

        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, exitCode);
        Assert.Contains("[mirror:agent_offline]", ctx.OutputWriter.StderrText, StringComparison.Ordinal);

        using var doc = JsonDocument.Parse(ctx.OutputWriter.StdoutText);
        Assert.False(doc.RootElement.GetProperty("transportOk").GetBoolean());
        Assert.Equal(MirrorErrorCodes.AgentOffline, doc.RootElement.GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task MirrorPingCommand_InvalidTargetOrInvalidRelay_ThrowsCommandUsageException()
    {
        var connector = new FakeWebSocketConnector((_, _) => throw new InvalidOperationException("Should not connect."));

        var pingService = new MirrorPingService(connector);
        var trustStore = new TrustedDeviceStore();

        Assert.Throws<CommandUsageException>(() => MirrorRelayEndpoint.ResolveBaseUri(null, new MirrorSettings(), "mirror ping"));

        var invalidRelayCtx = new FakeCommandContext();
        var invalidRelayCmd = new MirrorPingCommand(pingService, trustStore)
        {
            Relay = "not-a-valid-relay",
            TargetArgument = "build-linux-01",
        };
        await Assert.ThrowsAsync<CommandUsageException>(() => invalidRelayCmd.ExecuteAsync(invalidRelayCtx));

        var invalidTargetCtx = new FakeCommandContext();
        var invalidTargetCmd = new MirrorPingCommand(pingService, trustStore)
        {
            Relay = "https://relay.example.com",
            TargetArgument = "-bad-target",
        };
        await Assert.ThrowsAsync<CommandUsageException>(() => invalidTargetCmd.ExecuteAsync(invalidTargetCtx));
    }
}
