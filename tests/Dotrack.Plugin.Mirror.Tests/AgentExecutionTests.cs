using System.Diagnostics;
using System.Globalization;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Dotrack.Abstractions.Commands;
using Dotrack.Plugin.Mirror.Agent;
using Dotrack.Plugin.Mirror.ControlPlane;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Security;
using Dotrack.Plugin.Mirror.Tests.TestHelpers;
using Xunit;

namespace Dotrack.Plugin.Mirror.Tests;

public sealed class AgentExecutionTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "dotrack-mirror-agent-tests", Guid.NewGuid().ToString("N"));

    public AgentExecutionTests()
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
    public async Task RemoteProcessExecutor_RejectsUnauthenticatedAndRevokedDeviceRequests()
    {
        var (agentWs, relayWs) = InMemoryWebSocket.CreatePair();
        await using var agentChannel = new MirrorWebSocketFrameChannel(agentWs);
        await using var relayChannel = new MirrorWebSocketFrameChannel(relayWs);
        await using var sender = new PrioritizedFrameSender(agentChannel);
        using var diag = new StringWriter();

        var auth = TestDeviceAuthHelper.CreateAuthorizedDevice(_tempRoot, "node-auth-strict");

        await using var executor = new RemoteProcessExecutor(
            new AgentExecutionOptions
            {
                AgentId = "node-auth-strict",
                Generation = 1,
                DefaultWorkDir = _tempRoot,
                DeviceAuthService = auth.DeviceAuth,
            },
            sender,
            diag);

        // 1. Missing device auth token -> STREAM_RESET(device_not_trusted)
        executor.HandleExecOpen(1, new ExecOpenPayload
        {
            AgentId = "node-auth-strict",
            RequestId = "req_no_token",
            Argv = ["echo", "nope"],
            Shell = true,
        });
        var noTokenReset = await ReceiveWithTimeoutAsync(relayChannel);
        Assert.Equal(MirrorFrameType.StreamReset, noTokenReset.Type);
        Assert.Equal(MirrorErrorCodes.DeviceNotTrusted, noTokenReset.DecodeJsonPayload<StreamResetPayload>().Code);

        // 2. Revoked device token -> STREAM_RESET(device_revoked)
        auth.TrustStore.RevokeDevice(_tempRoot, auth.GrantId);
        executor.HandleExecOpen(2, new ExecOpenPayload
        {
            AgentId = "node-auth-strict",
            RequestId = "req_revoked",
            ClientDeviceId = auth.ClientDeviceId,
            DeviceAuthToken = auth.DeviceToken,
            Argv = ["echo", "nope"],
            Shell = true,
        });
        var revokedReset = await ReceiveWithTimeoutAsync(relayChannel);
        Assert.Equal(MirrorFrameType.StreamReset, revokedReset.Type);
        Assert.Equal(MirrorErrorCodes.DeviceRevoked, revokedReset.DecodeJsonPayload<StreamResetPayload>().Code);
    }

    [Fact]
    public async Task PrioritizedFrameSender_ControlFramesStrictlyPreemptQueuedDataFrames()
    {
        var gateWs = new GatedWebSocket();
        await using var channel = new MirrorWebSocketFrameChannel(gateWs);
        await using var sender = new PrioritizedFrameSender(channel, dataQueueCapacity: 64);

        // Enqueue first data frame and wait until writer blocks inside SendAsync
        await sender.EnqueueDataAsync(MirrorFrame.CreateBinary(MirrorFrameType.StdoutData, 1, "first"u8.ToArray()));
        await gateWs.WaitForFirstSendEnteredAsync();

        // While writer is blocked, enqueue 5 data frames THEN 2 control frames
        for (var i = 0; i < 5; i++)
        {
            await sender.EnqueueDataAsync(MirrorFrame.CreateBinary(MirrorFrameType.StdoutData, 1, Encoding.UTF8.GetBytes($"data-{i}")));
        }

        await sender.EnqueueControlAsync(MirrorFrame.Create(MirrorFrameType.Pong, 0, MirrorFrameFlags.Fin, "probe:1"u8.ToArray()));
        await sender.EnqueueControlAsync(MirrorFrame.CreateJson(MirrorFrameType.StreamWindow, 1, MirrorFrameFlags.None, new StreamWindowPayload { DeltaBytes = 262144 }));

        // Release gate and wait for all 8 frames to flush
        gateWs.ReleaseAll();
        await sender.CompleteAndDrainAsync();

        var types = gateWs.SentFrames.Select(static f => f.Type).ToArray();
        Assert.Equal(8, types.Length);
        Assert.Equal(MirrorFrameType.StdoutData, types[0]); // Already in flight before control arrived
        Assert.Equal(MirrorFrameType.Pong, types[1]);       // Control preempted remaining 5 data frames
        Assert.Equal(MirrorFrameType.StreamWindow, types[2]);
        Assert.All(types.Skip(3), static t => Assert.Equal(MirrorFrameType.StdoutData, t));
    }

    [Fact]
    public async Task MirrorAgentRunner_AuthErrorFailsFast_AndDisconnectReconnectsWithBackoffAndPingEcho()
    {
        // Verify deterministic exponential backoff + jitter bounds
        var d0Min = MirrorAgentRunner.ComputeReconnectDelay(0, 500, 30000, 0.0);
        var d0Max = MirrorAgentRunner.ComputeReconnectDelay(0, 500, 30000, 1.0);
        var d2Mid = MirrorAgentRunner.ComputeReconnectDelay(2, 500, 30000, 0.5);
        var d10Cap = MirrorAgentRunner.ComputeReconnectDelay(10, 500, 30000, 1.0);
        Assert.Equal(TimeSpan.FromMilliseconds(500), d0Min);
        Assert.Equal(TimeSpan.FromMilliseconds(625), d0Max);
        Assert.Equal(TimeSpan.FromMilliseconds(2000), d2Mid);
        Assert.Equal(TimeSpan.FromMilliseconds(30000), d10Cap);

        var agentKeys = Ed25519DeviceCrypto.GenerateKeyPair();
        const string agentDeviceId = "dev-agenttest0001";

        // 1. AUTH_ERROR returns 255 immediately without reconnecting
        var authAttempts = 0;
        var authRejectConnector = new FakeWebSocketConnector((_, _) =>
        {
            authAttempts++;
            var (clientWs, serverWs) = InMemoryWebSocket.CreatePair();
            _ = Task.Run(async () =>
            {
                await using var srv = new MirrorWebSocketFrameChannel(serverWs);
                var hello = await srv.ReceiveFrameAsync();
                Assert.Equal(MirrorFrameType.AuthHello, hello!.Value.Type);
                await srv.SendFrameAsync(MirrorFrame.CreateJson(
                    MirrorFrameType.AuthError,
                    0,
                    MirrorFrameFlags.Fin,
                    new AuthErrorPayload { Code = MirrorErrorCodes.AuthFailed, Message = "Unknown agent public key" }));
            });
            return Task.FromResult(new MirrorWebSocketFrameChannel(clientWs));
        });

        using var authStderr = new StringWriter();
        var authRunner = new MirrorAgentRunner(authRejectConnector, (_, _) => Task.CompletedTask, () => 0.5);
        var authExit = await authRunner.RunAsync(
            new AgentRunnerOptions
            {
                RelayBaseUri = new Uri("https://relay.example.com"),
                AgentId = "node-auth",
                AgentDeviceId = agentDeviceId,
                AgentPublicKey = agentKeys.PublicKeyBase64Url,
                AgentFingerprint = agentKeys.Fingerprint,
                AgentPrivateKeySeed = agentKeys.SeedBase64Url,
                WorkDir = _tempRoot,
                DataDirectory = _tempRoot,
            },
            authStderr);

        Assert.Equal(MirrorProtocolConstants.ExitCodeTransportError, authExit);
        Assert.Equal(1, authAttempts);
        Assert.Contains("[mirror:auth_failed]", authStderr.ToString(), StringComparison.Ordinal);

        // 2. Transient disconnect triggers reconnect; 3-step Ed25519 handshake succeeds; PING echoed verbatim as PONG
        var connectCount = 0;
        var recordedDelays = new List<TimeSpan>();
        using var stopCts = new CancellationTokenSource();

        var reconnectConnector = new FakeWebSocketConnector((_, _) =>
        {
            var currentAttempt = Interlocked.Increment(ref connectCount);
            var (clientWs, serverWs) = InMemoryWebSocket.CreatePair();

            _ = Task.Run(async () =>
            {
                await using var srv = new MirrorWebSocketFrameChannel(serverWs);
                var helloFrame = await srv.ReceiveFrameAsync();
                Assert.Equal(MirrorFrameType.AuthHello, helloFrame!.Value.Type);
                var hello = helloFrame.Value.DecodeJsonPayload<AuthHelloPayload>();
                Assert.Equal(agentDeviceId, hello.DeviceId);
                Assert.Equal(agentKeys.PublicKeyBase64Url, hello.PublicKey);

                var challengeId = $"tchl_{currentAttempt:d24}";
                const string nonce = "reconnect_test_nonce_0123456789abcdef01234";
                await srv.SendFrameAsync(MirrorFrame.CreateJson(
                    MirrorFrameType.AuthChallenge,
                    0,
                    MirrorFrameFlags.Fin,
                    new AuthChallengePayload { ChallengeId = challengeId, Nonce = nonce, ExpiresAt = "2026-12-17T09:20:00Z" }));

                var respFrame = await srv.ReceiveFrameAsync();
                Assert.NotNull(respFrame);
                Assert.Equal(MirrorFrameType.AuthResponse, respFrame.Value.Type);
                var authResp = respFrame.Value.DecodeJsonPayload<AuthResponsePayload>();
                Assert.Equal(challengeId, authResp.ChallengeId);
                var canonical = Ed25519DeviceCrypto.BuildTunnelAuthMessage(hello.AgentId, hello.DeviceId, hello.PublicKey, challengeId, nonce);
                Assert.True(Ed25519DeviceCrypto.VerifyBase64Url(hello.PublicKey, canonical, authResp.Signature));

                await srv.SendFrameAsync(MirrorFrame.CreateJson(
                    MirrorFrameType.AuthOk,
                    0,
                    MirrorFrameFlags.Fin,
                    new AuthOkPayload
                    {
                        AgentId = "node-reconn",
                        DeviceId = agentDeviceId,
                        Fingerprint = agentKeys.Fingerprint,
                        Generation = currentAttempt,
                    }));

                if (currentAttempt == 1)
                {
                    // Simulate relay restart / disconnect on first session
                    await srv.CloseGracefullyAsync(WebSocketCloseStatus.EndpointUnavailable, "relay restart");
                    return;
                }

                // Second session: verify empty heartbeat PING and opaque probe PING echo verbatim
                await srv.SendFrameAsync(MirrorFrame.Create(MirrorFrameType.Ping, 0, MirrorFrameFlags.Fin));
                var emptyPong = await srv.ReceiveFrameAsync();
                Assert.NotNull(emptyPong);
                Assert.Equal(MirrorFrameType.Pong, emptyPong.Value.Type);
                Assert.True(emptyPong.Value.Payload.IsEmpty);

                var probeBytes = "probe:42"u8.ToArray();
                await srv.SendFrameAsync(MirrorFrame.Create(MirrorFrameType.Ping, 0, MirrorFrameFlags.Fin, probeBytes));
                var probePong = await srv.ReceiveFrameAsync();
                Assert.NotNull(probePong);
                Assert.Equal(MirrorFrameType.Pong, probePong.Value.Type);
                Assert.Equal(probeBytes, probePong.Value.Payload.ToArray());

                await stopCts.CancelAsync();
            });

            return Task.FromResult(new MirrorWebSocketFrameChannel(clientWs));
        });

        using var reconnStderr = new StringWriter();
        var reconnRunner = new MirrorAgentRunner(
            reconnectConnector,
            (delay, _) =>
            {
                recordedDelays.Add(delay);
                return Task.CompletedTask;
            },
            () => 0.5);

        var reconnExit = await reconnRunner.RunAsync(
            new AgentRunnerOptions
            {
                RelayBaseUri = new Uri("http://127.0.0.1:8080"),
                AgentId = "node-reconn",
                AgentDeviceId = agentDeviceId,
                AgentPublicKey = agentKeys.PublicKeyBase64Url,
                AgentFingerprint = agentKeys.Fingerprint,
                AgentPrivateKeySeed = agentKeys.SeedBase64Url,
                WorkDir = _tempRoot,
                ReconnectMinMs = 500,
                ReconnectMaxMs = 4000,
                DataDirectory = _tempRoot,
            },
            reconnStderr,
            stopCts.Token);

        Assert.Equal(ExitCodes.Cancelled, reconnExit);
        Assert.Equal(2, connectCount);
        Assert.Single(recordedDelays);
        Assert.Equal(TimeSpan.FromMilliseconds(500), recordedDelays[0]);
    }

    [Fact]
    public async Task MirrorAgentRunner_TunnelHeartbeatWatchdog_DetectsSleepWakeAndHalfOpenSocketAndReconnects()
    {
        var agentKeys = Ed25519DeviceCrypto.GenerateKeyPair();
        const string agentDeviceId = "dev-agentwatchdog01";

        var currentUtc = new DateTimeOffset(2026, 12, 23, 0, 0, 0, TimeSpan.Zero);
        long currentUtcTicks = currentUtc.UtcTicks;
        DateTimeOffset ReadUtc() => new(Volatile.Read(ref currentUtcTicks), TimeSpan.Zero);
        void AdvanceUtc(TimeSpan delta) => Interlocked.Add(ref currentUtcTicks, delta.Ticks);

        var connectCount = 0;
        var activeProbePayloads = new List<string>();
        var events = new List<MirrorLifecycleEvent>();
        var gen1Connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gen1ProbeAnswered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gen2Connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stopCts = new CancellationTokenSource();

        var connector = new FakeWebSocketConnector((_, _) =>
        {
            var attempt = Interlocked.Increment(ref connectCount);
            var (clientWs, serverWs) = InMemoryWebSocket.CreatePair();

            _ = Task.Run(async () =>
            {
                await using var srv = new MirrorWebSocketFrameChannel(serverWs);
                var helloFrame = await srv.ReceiveFrameAsync();
                Assert.NotNull(helloFrame);
                Assert.Equal(MirrorFrameType.AuthHello, helloFrame.Value.Type);

                await srv.SendFrameAsync(MirrorFrame.CreateJson(
                    MirrorFrameType.AuthChallenge,
                    0,
                    MirrorFrameFlags.Fin,
                    new AuthChallengePayload
                    {
                        ChallengeId = $"tchl_wd_{attempt:d18}",
                        Nonce = "watchdog_test_nonce_0123456789abcdef01234",
                        ExpiresAt = "2026-12-23T01:00:00Z",
                    }));

                var authResp = await srv.ReceiveFrameAsync();
                Assert.NotNull(authResp);
                Assert.Equal(MirrorFrameType.AuthResponse, authResp.Value.Type);

                await srv.SendFrameAsync(MirrorFrame.CreateJson(
                    MirrorFrameType.AuthOk,
                    0,
                    MirrorFrameFlags.Fin,
                    new AuthOkPayload
                    {
                        AgentId = "node-watchdog",
                        DeviceId = agentDeviceId,
                        Fingerprint = agentKeys.Fingerprint,
                        Generation = attempt,
                        HeartbeatIntervalSec = 20,
                        HeartbeatTimeoutSec = 10,
                    }));

                if (attempt == 1)
                {
                    // Probe 1 (healthy tunnel after wall-clock forward jump): relay answers PONG -> must stay on gen=1
                    var firstPing = await ReceiveWithTimeoutAsync(srv, 10);
                    Assert.Equal(MirrorFrameType.Ping, firstPing.Type);
                    var firstPayload = Encoding.ASCII.GetString(firstPing.Payload.Span);
                    lock (activeProbePayloads)
                    {
                        activeProbePayloads.Add(firstPayload);
                    }

                    Assert.StartsWith("agent-hb:", firstPayload, StringComparison.Ordinal);
                    await srv.SendFrameAsync(MirrorFrame.Create(MirrorFrameType.Pong, 0, MirrorFrameFlags.Fin, firstPing.Payload.ToArray()));

                    // Synchronize over the single FIFO WebSocket so the client is guaranteed to have processed PONG
                    // and refreshed TunnelLivenessState before Phase 2 advances the fake wall clock.
                    var syncPayload = Encoding.ASCII.GetBytes("sync-after-probe-1");
                    await srv.SendFrameAsync(MirrorFrame.Create(MirrorFrameType.Ping, 0, MirrorFrameFlags.Fin, syncPayload));
                    var syncPong = await ReceiveWithTimeoutAsync(srv, 10);
                    Assert.Equal(MirrorFrameType.Pong, syncPong.Type);
                    Assert.Equal("sync-after-probe-1", Encoding.ASCII.GetString(syncPong.Payload.Span));
                    gen1ProbeAnswered.TrySetResult();

                    // Probe 2 (half-open zombie tunnel after laptop sleep): receive PING and deliberately do NOT reply or close!
                    var secondPing = await ReceiveWithTimeoutAsync(srv, 10);
                    Assert.Equal(MirrorFrameType.Ping, secondPing.Type);
                    lock (activeProbePayloads)
                    {
                        activeProbePayloads.Add(Encoding.ASCII.GetString(secondPing.Payload.Span));
                    }

                    // Hold server socket open silently until client watchdog times out and test shuts down
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, stopCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        // Expected when test completes.
                    }

                    return;
                }

                // Attempt 2: keep server socket open until test observes client-side tunnel_connected and cancels stopCts
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, stopCts.Token);
                }
                catch (OperationCanceledException)
                {
                    // Expected when test cancels after gen=2 connected.
                }
            });

            return Task.FromResult(new MirrorWebSocketFrameChannel(clientWs));
        });

        var runtimeStore = new AgentRuntimeStateStore(isPidAlive: static _ => true);
        using var stderr = new StringWriter();
        var runner = new MirrorAgentRunner(
            connector,
            delayAsync: static (_, _) => Task.CompletedTask,
            nextJitterSample: static () => 0.5,
            runtimeStateStore: runtimeStore,
            utcNowProvider: ReadUtc);

        var runTask = runner.RunAsync(
            new AgentRunnerOptions
            {
                RelayBaseUri = new Uri("https://relay.example.com"),
                AgentId = "node-watchdog",
                AgentDeviceId = agentDeviceId,
                AgentPublicKey = agentKeys.PublicKeyBase64Url,
                AgentFingerprint = agentKeys.Fingerprint,
                AgentPrivateKeySeed = agentKeys.SeedBase64Url,
                WorkDir = _tempRoot,
                DataDirectory = _tempRoot,
                ControlPollInterval = TimeSpan.FromMilliseconds(20),
                TunnelIdlePingInterval = TimeSpan.FromSeconds(30),
                TunnelPingTimeout = TimeSpan.FromMilliseconds(500),
                EventSink = new RecordingEventSink(e =>
                {
                    lock (events)
                    {
                        events.Add(e);
                    }

                    if (e.Event == "tunnel_connected")
                    {
                        if (e.Generation == 1)
                        {
                            gen1Connected.TrySetResult();
                        }
                        else if (e.Generation == 2)
                        {
                            gen2Connected.TrySetResult();
                        }
                    }
                }),
            },
            stderr,
            stopCts.Token);

        await gen1Connected.Task.WaitAsync(TimeSpan.FromSeconds(10));

        // Phase 1: simulate wall-clock jump (+10h) while relay is healthy -> PONG keeps gen=1 alive
        AdvanceUtc(TimeSpan.FromHours(10));
        await gen1ProbeAnswered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await Task.Delay(TimeSpan.FromMilliseconds(120));
        Assert.Equal(1, Volatile.Read(ref connectCount));

        // Phase 2: simulate another sleep (+10h) with half-open silent socket -> watchdog times out and reconnects to gen=2
        AdvanceUtc(TimeSpan.FromHours(10));
        await gen2Connected.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await stopCts.CancelAsync();

        var exitCode = await runTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(ExitCodes.Cancelled, exitCode);
        Assert.Equal(2, Volatile.Read(ref connectCount));
        Assert.Equal(["agent-hb:1", "agent-hb:2"], activeProbePayloads);
        Assert.Contains("Tunnel heartbeat timeout", stderr.ToString(), StringComparison.Ordinal);
        Assert.Contains(events, static e => e.Event == "tunnel_disconnected" && e.Reason == "heartbeat_timeout" && e.Generation == 1);
        Assert.Contains(events, static e => e.Event == "tunnel_connected" && e.Generation == 2);
    }

    private static async Task<MirrorFrame> ReceiveWithTimeoutAsync(MirrorWebSocketFrameChannel channel, int timeoutSeconds = 5)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        var frame = await channel.ReceiveFrameAsync(cts.Token);
        Assert.NotNull(frame);
        return frame.Value;
    }

    private sealed class GatedWebSocket : WebSocket
    {
        private readonly TaskCompletionSource<bool> _firstSendEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<MirrorFrame> _sentFrames = [];
        private int _sendCount;

        public IReadOnlyList<MirrorFrame> SentFrames => _sentFrames;

        public Task WaitForFirstSendEnteredAsync() => _firstSendEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        public void ReleaseAll() => _release.TrySetResult(true);

        public override WebSocketCloseStatus? CloseStatus => null;
        public override string? CloseStatusDescription => null;
        public override WebSocketState State => WebSocketState.Open;
        public override string? SubProtocol => null;
        public override void Abort() { }
        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) => Task.CompletedTask;
        public override void Dispose() { }
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            Task.FromResult(new WebSocketReceiveResult(0, WebSocketMessageType.Close, true));

        public override async Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken)
        {
            var frame = MirrorFrameCodec.Decode(buffer.AsSpan());
            _sentFrames.Add(frame);

            if (Interlocked.Increment(ref _sendCount) == 1)
            {
                _firstSendEntered.TrySetResult(true);
                await _release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private sealed class RecordingEventSink(Action<MirrorLifecycleEvent> onEvent) : IMirrorEventSink
    {
        public void Emit(MirrorLifecycleEvent evt) => onEvent(evt);
    }
}
