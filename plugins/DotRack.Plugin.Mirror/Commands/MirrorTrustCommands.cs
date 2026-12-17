using DotRack.Abstractions.Commands;
using DotRack.Abstractions.Output;
using DotRack.Plugin.Mirror.Device;

namespace DotRack.Plugin.Mirror.Commands;

/// <summary>
/// Command group for managing trusted client devices and pending pairing requests on an agent host (<c>dotrack mirror trust</c>).
/// </summary>
[Command("trust", Description = "List, approve, reject, or revoke trusted client devices on this agent host.")]
public sealed class MirrorTrustCommand : CommandBase<MirrorRootCommand>
{
}

/// <summary>
/// Lists trusted client devices from <c>&lt;DataDir&gt;/mirror/trusted-devices.json</c>.
/// </summary>
[Command("list", Description = "List trusted client devices authorized to execute commands on this agent.")]
public sealed class MirrorTrustListCommand(TrustedDeviceStore trustStore) : CommandBase<MirrorTrustCommand>
{
    private readonly TrustedDeviceStore _trustStore = trustStore ?? throw new ArgumentNullException(nameof(trustStore));

    [Option("--include-revoked", Description = "Include revoked client device grants in the output.")]
    public bool IncludeRevoked { get; set; }

    /// <inheritdoc />
    public override Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var devices = _trustStore.ListTrustedDevices(context.Paths.DataDirectory, IncludeRevoked);

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                Count = devices.Count,
                IncludeRevoked,
                Devices = devices,
            });
        }
        else if (devices.Count == 0)
        {
            context.Output.WriteResultLine("No trusted devices.");
        }
        else
        {
            foreach (var d in devices)
            {
                var status = d.Revoked ? $"revoked ({d.RevokedAt})" : "active";
                context.Output.WriteResultLine(
                    $"{d.DeviceId}\t{d.GrantId}\t{d.Fingerprint}\t{d.Label}\t{status}\tapproved={d.ApprovedAt}");
            }
        }

        return Task.FromResult(ExitCodes.Success);
    }
}

/// <summary>
/// Lists pending pairing requests awaiting operator confirmation on this agent host.
/// </summary>
[Command("pending", Description = "List pending device pairing requests awaiting confirmation.")]
public sealed class MirrorTrustPendingCommand(TrustedDeviceStore trustStore) : CommandBase<MirrorTrustCommand>
{
    private readonly TrustedDeviceStore _trustStore = trustStore ?? throw new ArgumentNullException(nameof(trustStore));

    [Option("--include-expired", Description = "Include expired pairing requests in the listing.")]
    public bool IncludeExpired { get; set; }

    /// <inheritdoc />
    public override Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        var pending = _trustStore.ListPendingPairings(context.Paths.DataDirectory, IncludeExpired);

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                Count = pending.Count,
                IncludeExpired,
                Pending = pending,
            });
        }
        else if (pending.Count == 0)
        {
            context.Output.WriteResultLine("No pending pairing requests.");
        }
        else
        {
            foreach (var p in pending)
            {
                context.Output.WriteResultLine(
                    $"code={p.ConfirmCode}\trequest={p.RequestId}\tdevice={p.ClientDeviceId}\tfingerprint={p.ClientFingerprint}\tlabel={p.DeviceLabel}\texpires={p.ExpiresAt}");
            }
        }

        return Task.FromResult(ExitCodes.Success);
    }
}

/// <summary>
/// Approves a pending pairing request by 6-digit confirmation code or request ID.
/// </summary>
[Command("approve", Description = "Approve a pending device pairing request by confirmation code or request ID.")]
public sealed class MirrorTrustApproveCommand(TrustedDeviceStore trustStore) : CommandBase<MirrorTrustCommand>
{
    private readonly TrustedDeviceStore _trustStore = trustStore ?? throw new ArgumentNullException(nameof(trustStore));

    [Argument(0, "codeOrRequestId", Description = "6-digit confirm code or pair_<hex> request ID.", Required = true)]
    public string CodeOrRequestId { get; set; } = string.Empty;

    /// <inheritdoc />
    public override Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (string.IsNullOrWhiteSpace(CodeOrRequestId))
        {
            throw new CommandUsageException("A confirmation code or pairing request ID is required.", "mirror trust approve", "codeOrRequestId");
        }

        try
        {
            var result = _trustStore.ApprovePairing(context.Paths.DataDirectory, CodeOrRequestId);

            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    Ok = true,
                    Approved = true,
                    result.RequestId,
                    result.ConfirmCode,
                    result.Device.DeviceId,
                    result.Device.GrantId,
                    result.Device.Label,
                    result.Device.Fingerprint,
                    result.Device.ApprovedAt,
                });
            }
            else
            {
                context.Output.WriteResultLine(
                    $"Approved device '{result.Device.DeviceId}' (grant={result.Device.GrantId}, fingerprint={result.Device.Fingerprint}, label={result.Device.Label}).");
            }

            return Task.FromResult(ExitCodes.Success);
        }
        catch (TrustStoreException ex)
        {
            context.Output.WriteError($"[mirror:{ex.ErrorCode}] {ex.Message}");
            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    Ok = false,
                    Approved = false,
                    ex.ErrorCode,
                    ex.Message,
                });
            }

            return Task.FromResult(ExitCodes.RuntimeError);
        }
    }
}

/// <summary>
/// Rejects a pending pairing request by 6-digit confirmation code or request ID.
/// </summary>
[Command("reject", Description = "Reject a pending device pairing request by confirmation code or request ID.")]
public sealed class MirrorTrustRejectCommand(TrustedDeviceStore trustStore) : CommandBase<MirrorTrustCommand>
{
    private readonly TrustedDeviceStore _trustStore = trustStore ?? throw new ArgumentNullException(nameof(trustStore));

    [Argument(0, "codeOrRequestId", Description = "6-digit confirm code or pair_<hex> request ID.", Required = true)]
    public string CodeOrRequestId { get; set; } = string.Empty;

    [Option("--reason", Description = "Optional human-readable rejection reason.")]
    public string? Reason { get; set; }

    /// <inheritdoc />
    public override Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (string.IsNullOrWhiteSpace(CodeOrRequestId))
        {
            throw new CommandUsageException("A confirmation code or pairing request ID is required.", "mirror trust reject", "codeOrRequestId");
        }

        try
        {
            var result = _trustStore.RejectPairing(context.Paths.DataDirectory, CodeOrRequestId, Reason);

            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    Ok = true,
                    Rejected = true,
                    result.RequestId,
                    result.ConfirmCode,
                    result.ClientDeviceId,
                    result.Reason,
                });
            }
            else
            {
                context.Output.WriteResultLine(
                    $"Rejected pairing request '{result.RequestId}' for device '{result.ClientDeviceId}' ({result.Reason}).");
            }

            return Task.FromResult(ExitCodes.Success);
        }
        catch (TrustStoreException ex)
        {
            context.Output.WriteError($"[mirror:{ex.ErrorCode}] {ex.Message}");
            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    Ok = false,
                    Rejected = false,
                    ex.ErrorCode,
                    ex.Message,
                });
            }

            return Task.FromResult(ExitCodes.RuntimeError);
        }
    }
}

/// <summary>
/// Revokes a trusted client device grant by device ID or grant ID (effective both online and offline).
/// </summary>
[Command("revoke", Description = "Revoke a trusted client device by device ID or grant ID.")]
public sealed class MirrorTrustRevokeCommand(TrustedDeviceStore trustStore) : CommandBase<MirrorTrustCommand>
{
    private readonly TrustedDeviceStore _trustStore = trustStore ?? throw new ArgumentNullException(nameof(trustStore));

    [Argument(0, "deviceIdOrGrantId", Description = "Trusted client device ID or grant ID (grt_...) to revoke.", Required = true)]
    public string DeviceIdOrGrantId { get; set; } = string.Empty;

    /// <inheritdoc />
    public override Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (string.IsNullOrWhiteSpace(DeviceIdOrGrantId))
        {
            throw new CommandUsageException("A trusted device ID or grant ID is required.", "mirror trust revoke", "deviceIdOrGrantId");
        }

        try
        {
            var result = _trustStore.RevokeDevice(context.Paths.DataDirectory, DeviceIdOrGrantId);

            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    Ok = true,
                    Revoked = true,
                    result.AlreadyRevoked,
                    result.Device.DeviceId,
                    result.Device.GrantId,
                    result.Device.Label,
                    result.Device.Fingerprint,
                    result.Device.RevokedAt,
                });
            }
            else
            {
                var statusText = result.AlreadyRevoked ? "was already revoked" : "has been revoked";
                context.Output.WriteResultLine(
                    $"Device '{result.Device.DeviceId}' (grant={result.Device.GrantId}) {statusText}.");
            }

            return Task.FromResult(ExitCodes.Success);
        }
        catch (TrustStoreException ex)
        {
            context.Output.WriteError($"[mirror:{ex.ErrorCode}] {ex.Message}");
            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    Ok = false,
                    Revoked = false,
                    ex.ErrorCode,
                    ex.Message,
                });
            }

            return Task.FromResult(ExitCodes.RuntimeError);
        }
    }
}
