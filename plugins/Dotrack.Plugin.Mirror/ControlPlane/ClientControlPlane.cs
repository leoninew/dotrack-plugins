using System.Globalization;
using System.Net;
using Dotrack.Abstractions.Security;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Relay;
using Dotrack.Plugin.Mirror.Security;
using Microsoft.Extensions.DependencyInjection;

namespace Dotrack.Plugin.Mirror.ControlPlane;

/// <summary>
/// Default file-backed implementation of <see cref="IClientControlPlane"/> operating on
/// <c>paired-targets.json</c>, <see cref="MirrorProfileSettingsStore"/>, <see cref="ISecretStore"/>,
/// and <see cref="MirrorPingService"/>.
/// </summary>
public sealed class ClientControlPlane : IClientControlPlane
{
    private readonly TrustedDeviceStore _trustStore;
    private readonly MirrorProfileSettingsStore _profileStore;
    private readonly MirrorPingService _pingService;
    private readonly IRelayHttpClient? _relayHttpClient;
    private readonly DeviceIdentityStore? _identityStore;

    /// <summary>
    /// Initializes a new instance of the <see cref="ClientControlPlane"/> class for local-only operations.
    /// </summary>
    public ClientControlPlane(
        TrustedDeviceStore trustStore,
        MirrorProfileSettingsStore profileStore,
        MirrorPingService pingService)
        : this(trustStore, profileStore, pingService, relayHttpClient: null, identityStore: null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="ClientControlPlane"/> class with online self-revoke support.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public ClientControlPlane(
        TrustedDeviceStore trustStore,
        MirrorProfileSettingsStore profileStore,
        MirrorPingService pingService,
        IRelayHttpClient? relayHttpClient,
        DeviceIdentityStore? identityStore)
    {
        _trustStore = trustStore ?? throw new ArgumentNullException(nameof(trustStore));
        _profileStore = profileStore ?? throw new ArgumentNullException(nameof(profileStore));
        _pingService = pingService ?? throw new ArgumentNullException(nameof(pingService));
        _relayHttpClient = relayHttpClient;
        _identityStore = identityStore;
    }

    /// <inheritdoc />
    public IReadOnlyList<HostInventoryItem> ListHosts(
        string dataDirectory,
        string? defaultTargetAgentId,
        string? tagFilter = null)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory))
        {
            return [];
        }

        var targets = _trustStore.ListPairedTargets(dataDirectory);
        var trimmedDefault = string.IsNullOrWhiteSpace(defaultTargetAgentId) ? null : defaultTargetAgentId.Trim();
        var trimmedTag = string.IsNullOrWhiteSpace(tagFilter) ? null : tagFilter.Trim();

        var items = new List<HostInventoryItem>(targets.Count);
        foreach (var target in targets)
        {
            var tags = target.Tags ?? [];
            if (trimmedTag is not null &&
                !tags.Any(t => string.Equals(t, trimmedTag, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var isDefault = trimmedDefault is not null &&
                (string.Equals(target.AgentId, trimmedDefault, StringComparison.Ordinal) ||
                 (!string.IsNullOrWhiteSpace(target.Alias) &&
                  string.Equals(target.Alias, trimmedDefault, StringComparison.OrdinalIgnoreCase)));

            items.Add(new HostInventoryItem
            {
                AgentId = target.AgentId,
                Alias = target.Alias,
                RelayUrl = target.RelayUrl,
                GrantId = target.GrantId,
                AgentDeviceId = target.AgentDeviceId,
                AgentFingerprint = target.AgentFingerprint,
                Tags = tags,
                PairedAt = target.PairedAt,
                LastUsedAt = target.LastUsedAt,
                IsDefault = isDefault,
            });
        }

        return items;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<HostInventoryItem>> ProbeHostsAsync(
        IReadOnlyList<HostInventoryItem> hosts,
        int timeoutSeconds,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hosts);
        if (hosts.Count == 0)
        {
            return [];
        }

        var effectiveTimeout = Math.Clamp(timeoutSeconds, 1, 60);
        using var concurrency = new SemaphoreSlim(8, 8);

        var tasks = hosts.Select(async host =>
        {
            await concurrency.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (string.IsNullOrWhiteSpace(host.RelayUrl) ||
                    !Uri.TryCreate(host.RelayUrl, UriKind.Absolute, out var relayUri))
                {
                    return host with
                    {
                        Online = false,
                        ProbeErrorCode = MirrorErrorCodes.InvalidRequest,
                    };
                }

                var outcome = await _pingService
                    .ProbeAsync(relayUri, host.AgentId, effectiveTimeout, cancellationToken)
                    .ConfigureAwait(false);

                return host with
                {
                    Online = outcome.TransportOk,
                    EndToEndRttMs = outcome.TransportOk ? outcome.EndToEndRttMs : null,
                    RelayRttMs = outcome.TransportOk ? outcome.RelayRttMs : null,
                    ProbeErrorCode = outcome.TransportOk ? null : (outcome.ErrorCode ?? MirrorErrorCodes.AgentOffline),
                };
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                return host with
                {
                    Online = false,
                    ProbeErrorCode = MirrorErrorCodes.RelayUnreachable,
                };
            }
            finally
            {
                concurrency.Release();
            }
        });

        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public PairedTargetRecord SwitchDefaultHost(
        string dataDirectory,
        string? profileName,
        string selector)
    {
        var matched = _trustStore.ResolvePairedTarget(dataDirectory, selector)
            ?? throw new TrustStoreException(
                MirrorErrorCodes.DeviceNotTrusted,
                $"No paired host found matching '{selector}'. Run 'dotrack mirror hosts' to inspect paired hosts.");

        _profileStore.Update(dataDirectory, profileName, current => current with
        {
            DefaultTarget = matched.AgentId,
            RelayUrl = !string.IsNullOrWhiteSpace(matched.RelayUrl) ? matched.RelayUrl : current.RelayUrl,
        });

        return matched;
    }

    /// <inheritdoc />
    public PairedTargetRecord RenameHost(
        string dataDirectory,
        string selector,
        string newAlias)
    {
        return _trustStore.UpdateHostAlias(dataDirectory, selector, newAlias);
    }

    /// <inheritdoc />
    public HostDisconnectResult DisconnectHost(
        string dataDirectory,
        string? profileName,
        string selector,
        ISecretStore secrets)
    {
        ArgumentNullException.ThrowIfNull(secrets);

        var removed = _trustStore.RemovePairedTargetBySelector(dataDirectory, selector);
        if (removed is null)
        {
            return new HostDisconnectResult
            {
                SchemaVersion = ControlPlaneSchema.CurrentVersion,
                Removed = false,
            };
        }

        var tokenCleared = false;
        try
        {
            var tokenKey = MirrorSecretKeys.BuildDeviceGrantTokenKey(removed.AgentId);
            tokenCleared = secrets.DeleteSecret(MirrorProtocolConstants.SecretStoreScope, tokenKey);
        }
        catch
        {
            // Best-effort secret deletion.
        }

        var defaultCleared = false;
        var currentProfile = _profileStore.Load(dataDirectory, profileName);
        if (!string.IsNullOrWhiteSpace(currentProfile.DefaultTarget) &&
            (string.Equals(currentProfile.DefaultTarget, removed.AgentId, StringComparison.Ordinal) ||
             (!string.IsNullOrWhiteSpace(removed.Alias) &&
              string.Equals(currentProfile.DefaultTarget, removed.Alias, StringComparison.OrdinalIgnoreCase))))
        {
            _profileStore.Update(dataDirectory, profileName, current => current with
            {
                DefaultTarget = null,
            });
            defaultCleared = true;
        }

        return new HostDisconnectResult
        {
            SchemaVersion = ControlPlaneSchema.CurrentVersion,
            Removed = true,
            Host = removed,
            GrantTokenCleared = tokenCleared,
            DefaultTargetCleared = defaultCleared,
        };
    }

    /// <inheritdoc />
    public async Task<HostDisconnectResult> DisconnectHostWithRemoteRevokeAsync(
        string dataDirectory,
        string? profileName,
        string selector,
        ISecretStore secrets,
        int timeoutSeconds = 10,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(secrets);

        var target = _trustStore.ResolvePairedTarget(dataDirectory, selector);
        if (target is null)
        {
            return new HostDisconnectResult
            {
                SchemaVersion = ControlPlaneSchema.CurrentVersion,
                Removed = false,
            };
        }

        var (remoteRevoked, reason, note) = await TryRevokeRemoteAsync(
            dataDirectory,
            target,
            secrets,
            timeoutSeconds,
            cancellationToken).ConfigureAwait(false);

        var localResult = DisconnectHost(dataDirectory, profileName, target.AgentId, secrets);
        return localResult with
        {
            RemoteRevoked = remoteRevoked,
            RemoteRevokeReason = reason,
            RemoteRevokeMessage = note,
        };
    }

    private async Task<(bool RemoteRevoked, string? Reason, string? Message)> TryRevokeRemoteAsync(
        string dataDirectory,
        PairedTargetRecord target,
        ISecretStore secrets,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        var localIdentity = _identityStore?.TryGet(dataDirectory);
        var revokeSelector = !string.IsNullOrWhiteSpace(target.ClientDeviceId)
            ? target.ClientDeviceId
            : !string.IsNullOrWhiteSpace(localIdentity?.DeviceId)
                ? localIdentity.DeviceId
                : "<deviceId>";

        string BuildLocalOnlyNote(string reasonCode) =>
            $"Remote host unreachable ({reasonCode}); removed local entry only. If still trusted on the host, run 'dotrack mirror trust revoke {revokeSelector}'.";

        if (_relayHttpClient is null || _identityStore is null)
        {
            return (false, "local_only_client", BuildLocalOnlyNote("local_only_client"));
        }

        if (string.IsNullOrWhiteSpace(target.GrantId) ||
            string.IsNullOrWhiteSpace(target.RelayUrl) ||
            !Uri.TryCreate(target.RelayUrl, UriKind.Absolute, out var relayUri))
        {
            return (false, MirrorErrorCodes.InvalidRequest, BuildLocalOnlyNote(MirrorErrorCodes.InvalidRequest));
        }

        var identity = localIdentity;
        var privateKeySeed = _identityStore.TryGetPrivateKeySeed(secrets);
        if (identity is null || string.IsNullOrEmpty(privateKeySeed))
        {
            return (false, MirrorErrorCodes.InvalidDeviceAuth, BuildLocalOnlyNote(MirrorErrorCodes.InvalidDeviceAuth));
        }

        var timestamp = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var canonical = Ed25519DeviceCrypto.BuildSelfRevokeMessage(
            target.AgentId,
            identity.DeviceId,
            target.GrantId,
            timestamp);
        var signature = Ed25519DeviceCrypto.SignBase64Url(privateKeySeed, canonical);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(timeoutSeconds, 1, 120)));

        try
        {
            var response = await _relayHttpClient
                .RevokeSelfAsync(
                    relayUri,
                    new DeviceSelfRevokeRequest
                    {
                        AgentId = target.AgentId,
                        ClientDeviceId = identity.DeviceId,
                        GrantId = target.GrantId,
                        Timestamp = timestamp,
                        Signature = signature,
                    },
                    timeoutCts.Token)
                .ConfigureAwait(false);

            if (response.Ok && response.Revoked)
            {
                return (true, response.AlreadyRevoked ? "already_revoked" : null, null);
            }

            return (false, MirrorErrorCodes.InternalError, BuildLocalOnlyNote(MirrorErrorCodes.InternalError));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (false, MirrorErrorCodes.RelayUnreachable, BuildLocalOnlyNote(MirrorErrorCodes.RelayUnreachable));
        }
        catch (RelayRequestException ex)
        {
            if (string.Equals(ex.ErrorCode, MirrorErrorCodes.DeviceRevoked, StringComparison.Ordinal))
            {
                return (true, MirrorErrorCodes.DeviceRevoked, null);
            }

            var effectiveReason = ex.StatusCode == HttpStatusCode.NotFound &&
                string.Equals(ex.ErrorCode, MirrorErrorCodes.RelayUnreachable, StringComparison.Ordinal)
                ? "http_404"
                : ex.ErrorCode;
            return (false, effectiveReason, BuildLocalOnlyNote(effectiveReason));
        }
    }
}
