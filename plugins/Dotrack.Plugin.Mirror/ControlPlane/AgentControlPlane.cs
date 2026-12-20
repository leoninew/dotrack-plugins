using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Security;

namespace Dotrack.Plugin.Mirror.ControlPlane;

/// <summary>
/// Default file-backed implementation of <see cref="IAgentControlPlane"/> operating on
/// <c>runtime-state.json</c>, <c>control-commands.json</c>, <c>trusted-devices.json</c>, and <c>join-codes.json</c>.
/// </summary>
public sealed class AgentControlPlane : IAgentControlPlane
{
    private readonly AgentRuntimeStateStore _runtimeStateStore;
    private readonly AgentControlCommandStore _controlCommandStore;
    private readonly TrustedDeviceStore _trustStore;
    private readonly JoinCodeStore _joinCodeStore;

    /// <summary>
    /// Initializes a new instance of the <see cref="AgentControlPlane"/> class.
    /// </summary>
    public AgentControlPlane(
        AgentRuntimeStateStore runtimeStateStore,
        AgentControlCommandStore controlCommandStore,
        TrustedDeviceStore trustStore,
        JoinCodeStore joinCodeStore)
    {
        _runtimeStateStore = runtimeStateStore ?? throw new ArgumentNullException(nameof(runtimeStateStore));
        _controlCommandStore = controlCommandStore ?? throw new ArgumentNullException(nameof(controlCommandStore));
        _trustStore = trustStore ?? throw new ArgumentNullException(nameof(trustStore));
        _joinCodeStore = joinCodeStore ?? throw new ArgumentNullException(nameof(joinCodeStore));
    }

    /// <inheritdoc />
    public AgentControlPlaneStatus GetStatus(string dataDirectory, DateTimeOffset? now = null)
    {
        var current = now ?? DateTimeOffset.UtcNow;
        var state = _runtimeStateStore.Read(dataDirectory);
        var isAlive = _runtimeStateStore.IsAgentAlive(state, expectedAgentId: null, now: current);

        var trustedCount = string.IsNullOrWhiteSpace(dataDirectory)
            ? 0
            : _trustStore.ListTrustedDevices(dataDirectory, includeRevoked: false).Count;
        var pendingCount = string.IsNullOrWhiteSpace(dataDirectory)
            ? 0
            : _trustStore.ListPendingPairings(dataDirectory, includeExpired: false, now: current).Count;
        var activeJoinCodeCount = string.IsNullOrWhiteSpace(dataDirectory)
            ? 0
            : _joinCodeStore.ListActive(dataDirectory, agentId: null, now: current).Count;

        return new AgentControlPlaneStatus
        {
            SchemaVersion = ControlPlaneSchema.CurrentVersion,
            IsAlive = isAlive,
            RuntimeState = state,
            TrustedDeviceCount = trustedCount,
            PendingPairingCount = pendingCount,
            ActiveJoinCodeCount = activeJoinCodeCount,
            ActiveSessions = isAlive && state?.ActiveSessions is not null ? state.ActiveSessions : [],
        };
    }

    /// <inheritdoc />
    public IssuedJoinTokenResult IssueJoinToken(
        string dataDirectory,
        string agentId,
        string relayUrl,
        int ttlSeconds,
        int maxUses,
        string? label = null,
        string? agentFingerprint = null)
    {
        var validatedAgentId = AgentIdValidator.ValidateOrThrow(agentId);
        var normalizedRelay = relayUrl.Trim().TrimEnd('/');
        var created = _joinCodeStore.Create(
            dataDirectory,
            validatedAgentId,
            ttlSeconds,
            maxUses,
            label);

        var joinToken = JoinTokenCodec.Encode(
            normalizedRelay,
            validatedAgentId,
            created.DisplayCode,
            agentFingerprint);

        return new IssuedJoinTokenResult
        {
            SchemaVersion = ControlPlaneSchema.CurrentVersion,
            AgentId = validatedAgentId,
            RelayUrl = normalizedRelay,
            AgentFingerprint = agentFingerprint,
            CodeId = created.Record.Id,
            JoinCode = created.DisplayCode,
            JoinToken = joinToken,
            JoinCommand = $"dotrack mirror join {joinToken}",
            MaxUses = created.Record.MaxUses,
            TtlSeconds = ttlSeconds,
            ExpiresAt = created.Record.ExpiresAt,
        };
    }

    /// <inheritdoc />
    public AgentControlActionResult DisconnectSession(string dataDirectory, uint streamId)
    {
        if (streamId == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(streamId), "Stream ID must be >= 1.");
        }

        var state = _runtimeStateStore.Read(dataDirectory);
        var isAlive = _runtimeStateStore.IsAgentAlive(state);
        var cmd = _controlCommandStore.Enqueue(dataDirectory, new AgentControlCommand
        {
            Action = ControlPlaneSchema.ActionDisconnectSession,
            StreamId = streamId,
        });

        return new AgentControlActionResult
        {
            SchemaVersion = ControlPlaneSchema.CurrentVersion,
            Ok = true,
            Action = ControlPlaneSchema.ActionDisconnectSession,
            Command = cmd,
            AgentWasAlive = isAlive,
            Message = isAlive
                ? $"Queued disconnect for active stream {streamId}."
                : $"Queued disconnect for stream {streamId} (note: no active local agent heartbeat detected).",
        };
    }

    /// <inheritdoc />
    public AgentControlActionResult DisconnectDevice(string dataDirectory, string deviceOrGrantId, bool revoke = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceOrGrantId);

        var selector = deviceOrGrantId.Trim();
        TrustRevokeResult? revokeResult = null;
        if (revoke)
        {
            revokeResult = _trustStore.RevokeDevice(dataDirectory, selector);
        }

        var state = _runtimeStateStore.Read(dataDirectory);
        var isAlive = _runtimeStateStore.IsAgentAlive(state);
        var cmd = _controlCommandStore.Enqueue(dataDirectory, new AgentControlCommand
        {
            Action = ControlPlaneSchema.ActionDisconnectDevice,
            DeviceOrGrantId = selector,
            Revoke = revoke,
        });

        var msg = revoke
            ? $"Revoked device/grant '{selector}' and queued immediate disconnect of active sessions."
            : $"Queued immediate disconnect of active sessions for '{selector}' (persistent trust preserved).";

        return new AgentControlActionResult
        {
            SchemaVersion = ControlPlaneSchema.CurrentVersion,
            Ok = true,
            Action = ControlPlaneSchema.ActionDisconnectDevice,
            Command = cmd,
            AgentWasAlive = isAlive,
            RevokeResult = revokeResult,
            Message = msg,
        };
    }

    /// <inheritdoc />
    public AgentControlActionResult StopAgent(string dataDirectory)
    {
        var state = _runtimeStateStore.Read(dataDirectory);
        var isAlive = _runtimeStateStore.IsAgentAlive(state);
        var cmd = _controlCommandStore.Enqueue(dataDirectory, new AgentControlCommand
        {
            Action = ControlPlaneSchema.ActionStopAgent,
        });

        return new AgentControlActionResult
        {
            SchemaVersion = ControlPlaneSchema.CurrentVersion,
            Ok = true,
            Action = ControlPlaneSchema.ActionStopAgent,
            Command = cmd,
            AgentWasAlive = isAlive,
            Message = isAlive
                ? $"Queued graceful stop for running agent '{state!.AgentId}' (pid={state.Pid})."
                : "Queued stop command (note: no active local agent heartbeat detected).",
        };
    }
}
