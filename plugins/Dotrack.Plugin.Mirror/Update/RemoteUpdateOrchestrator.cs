using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dotrack.Abstractions.Commands;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.ControlPlane;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Relay;

namespace Dotrack.Plugin.Mirror.Update;

/// <summary>
/// Orchestrates remote single-host (<c>-t</c>) and fleet (<c>--all</c>) updates over the existing
/// <c>mirror</c> control plane with direct-pull preference, controller <c>mirror push</c> fallback,
/// legacy agent compatibility, bounded concurrency, and post-restart <c>generation</c> verification.
/// </summary>
public interface IRemoteUpdateOrchestrator
{
    /// <summary>
    /// Executes a remote update, check, or dry-run plan against one target host or the filtered fleet.
    /// </summary>
    Task<RemoteUpdateBatchResult> ExecuteAsync(
        RemoteUpdateRequest request,
        ICommandContext context,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Default implementation of <see cref="IRemoteUpdateOrchestrator"/>.
/// </summary>
public sealed partial class RemoteUpdateOrchestrator : IRemoteUpdateOrchestrator
{
    private const int MinConcurrency = 1;
    private const int MaxConcurrency = 8;
    private static readonly TimeSpan VerifyPollInterval = TimeSpan.FromSeconds(2);

    private static readonly HashSet<string> DirectPullFallbackErrorCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        MirrorErrorCodes.DownloadFailed,
        MirrorErrorCodes.RelayUnreachable,
        MirrorErrorCodes.UpdateSourceInvalid,
    };

    private static readonly Regex ArchiveRidRegex = CreateArchiveRidRegex();

    private readonly IRemoteUpdateTransport _transport;
    private readonly IMirrorBundleUpdateManager _bundleUpdateManager;
    private readonly IClientControlPlane _clientControlPlane;
    private readonly TrustedDeviceStore _trustStore;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly Func<DateTimeOffset> _utcNow;

    /// <summary>
    /// Initializes a new instance of the <see cref="RemoteUpdateOrchestrator"/> class.
    /// </summary>
    public RemoteUpdateOrchestrator(
        IRemoteUpdateTransport transport,
        IMirrorBundleUpdateManager bundleUpdateManager,
        IClientControlPlane clientControlPlane,
        TrustedDeviceStore trustStore)
        : this(transport, bundleUpdateManager, clientControlPlane, trustStore, null, null)
    {
    }

    internal RemoteUpdateOrchestrator(
        IRemoteUpdateTransport transport,
        IMirrorBundleUpdateManager bundleUpdateManager,
        IClientControlPlane clientControlPlane,
        TrustedDeviceStore trustStore,
        Func<TimeSpan, CancellationToken, Task>? delayAsync,
        Func<DateTimeOffset>? utcNow)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
        _bundleUpdateManager = bundleUpdateManager ?? throw new ArgumentNullException(nameof(bundleUpdateManager));
        _clientControlPlane = clientControlPlane ?? throw new ArgumentNullException(nameof(clientControlPlane));
        _trustStore = trustStore ?? throw new ArgumentNullException(nameof(trustStore));
        _delayAsync = delayAsync ?? (static (delay, ct) => Task.Delay(delay, ct));
        _utcNow = utcNow ?? (static () => DateTimeOffset.UtcNow);
    }

    /// <inheritdoc />
    public async Task<RemoteUpdateBatchResult> ExecuteAsync(
        RemoteUpdateRequest request,
        ICommandContext context,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);

        if (request.Concurrency < MinConcurrency || request.Concurrency > MaxConcurrency)
        {
            throw new CommandUsageException(
                $"Invalid --concurrency '{request.Concurrency}'. Expected an integer between {MinConcurrency} and {MaxConcurrency}.",
                "mirror update",
                "--concurrency");
        }

        if (request.VerifyTimeoutSeconds < 1 || request.VerifyTimeoutSeconds > 600)
        {
            throw new CommandUsageException(
                $"Invalid --verify-timeout '{request.VerifyTimeoutSeconds}'. Expected an integer between 1 and 600 seconds.",
                "mirror update",
                "--verify-timeout");
        }

        var settings = MirrorSettings.FromContext(context);
        var targets = ResolveTargets(request, context, settings);
        var mode = request.Check ? "check" : request.DryRun ? "dry_run" : "remote";

        if (targets.Count == 0)
        {
            return new RemoteUpdateBatchResult(
                SchemaVersion: MirrorUpdateConstants.StateSchemaVersion,
                Ok: true,
                Mode: mode,
                TargetVersion: IsExplicitSemVer(request.Version) ? MirrorBundleUpdateManager.NormalizeExplicitVersion(request.Version) : null,
                Summary: new RemoteUpdateSummary(0, 0, 0, 0, 0, 0, 0),
                Results: []);
        }

        var effectiveConcurrency = request.All ? request.Concurrency : 1;
        var versionCache = new ConcurrentDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var results = new RemoteHostUpdateResult[targets.Count];

        using var semaphore = new SemaphoreSlim(effectiveConcurrency, effectiveConcurrency);
        var tasks = targets.Select(async (target, index) =>
        {
            await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                results[index] = await ProcessSingleHostAsync(target, request, context, versionCache, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                results[index] = FailedResult(
                    target,
                    ex is MirrorUpdateException mue ? mue.ErrorCode : MirrorErrorCodes.UpdateFailed,
                    ex.Message);
            }
            finally
            {
                semaphore.Release();
            }
        }).ToArray();

        await Task.WhenAll(tasks).ConfigureAwait(false);

        var summary = BuildSummary(results);
        var overallOk = results.All(static r => r.Ok);
        var targetVersion = results
            .Select(static r => r.ToVersion)
            .FirstOrDefault(static v => !string.IsNullOrWhiteSpace(v))
            ?? (IsExplicitSemVer(request.Version) ? MirrorBundleUpdateManager.NormalizeExplicitVersion(request.Version) : null);

        return new RemoteUpdateBatchResult(
            SchemaVersion: MirrorUpdateConstants.StateSchemaVersion,
            Ok: overallOk,
            Mode: mode,
            TargetVersion: targetVersion,
            Summary: summary,
            Results: results);
    }

    private List<RemoteTargetDescriptor> ResolveTargets(
        RemoteUpdateRequest request,
        ICommandContext context,
        MirrorSettings settings)
    {
        if (!request.All)
        {
            var resolved = MirrorTargetResolver.Resolve(
                context,
                settings,
                _trustStore,
                request.TargetSelector,
                request.RelayOverride,
                "mirror update",
                touchLastUsed: false);

            return
            [
                new RemoteTargetDescriptor(
                    AgentId: resolved.AgentId,
                    Alias: resolved.PairedTarget?.Alias,
                    RelayBaseUri: resolved.RelayBaseUri,
                    PairedTarget: resolved.PairedTarget,
                    Tags: resolved.PairedTarget?.Tags ?? []),
            ];
        }

        var inventory = _clientControlPlane.ListHosts(
            context.Paths.DataDirectory,
            settings.DefaultTarget,
            request.TagFilter);

        var descriptors = new List<RemoteTargetDescriptor>(inventory.Count);
        foreach (var item in inventory)
        {
            var paired = _trustStore.TryGetPairedTarget(context.Paths.DataDirectory, item.AgentId);
            var relayUri = !string.IsNullOrWhiteSpace(request.RelayOverride)
                ? MirrorRelayEndpoint.ParseBaseUri(request.RelayOverride.Trim(), "mirror update")
                : MirrorRelayEndpoint.ParseBaseUri(item.RelayUrl, "mirror update");

            descriptors.Add(new RemoteTargetDescriptor(
                AgentId: item.AgentId,
                Alias: item.Alias ?? paired?.Alias,
                RelayBaseUri: relayUri,
                PairedTarget: paired,
                Tags: item.Tags));
        }

        return descriptors;
    }

    private async Task<RemoteHostUpdateResult> ProcessSingleHostAsync(
        RemoteTargetDescriptor target,
        RemoteUpdateRequest request,
        ICommandContext context,
        ConcurrentDictionary<string, string> versionCache,
        CancellationToken cancellationToken)
    {
        var display = GetTargetDisplayName(target);
        var warnings = new List<string>();

        // 1. Ping to check reachability and capture generationBefore
        var ping = await _transport.PingAsync(target, timeoutSeconds: 10, cancellationToken).ConfigureAwait(false);
        if (!ping.TransportOk || !ping.Online)
        {
            var errorCode = string.IsNullOrWhiteSpace(ping.ErrorCode) ? MirrorErrorCodes.AgentOffline : ping.ErrorCode!;
            var errorMsg = string.IsNullOrWhiteSpace(ping.ErrorMessage)
                ? $"Target agent '{display}' is offline."
                : ping.ErrorMessage!;

            if (request.All)
            {
                return new RemoteHostUpdateResult
                {
                    Target = display,
                    AgentId = target.AgentId,
                    Alias = target.Alias,
                    Ok = true,
                    Status = "skipped_offline",
                    ErrorCode = errorCode,
                    ErrorMessage = errorMsg,
                    Message = $"Skipped offline host '{display}'.",
                    Warnings = warnings,
                };
            }

            return FailedResult(target, errorCode, errorMsg);
        }

        // 2. Zero-shell lightweight remote probe
        var (probe, probeFailure) = await ProbeRemoteHostAsync(target, context, ping.Generation, warnings, cancellationToken)
            .ConfigureAwait(false);
        if (probeFailure is not null || probe is null)
        {
            return probeFailure!;
        }

        if (probe.ShadowKind == MirrorPluginShadowKind.Linked)
        {
            return FailedResult(
                target,
                MirrorErrorCodes.LinkedPluginBlocked,
                $"Remote plugin '{MirrorUpdateConstants.PluginPackageId}' on '{display}' is locally [linked] and will not be overwritten.",
                probe);
        }

        // 3. Determine target version (explicit / archive / latest cached per RID)
        string targetVersion;
        try
        {
            targetVersion = await ResolveTargetVersionAsync(request, probe.Rid, probe.PluginVersion, versionCache, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (MirrorUpdateException ex)
        {
            return FailedResult(target, ex.ErrorCode, ex.Message, probe);
        }

        var updateAvailable = IsUpdateAvailable(probe.PluginVersion, targetVersion);

        // 4. Check mode (zero writes)
        if (request.Check)
        {
            return new RemoteHostUpdateResult
            {
                Target = display,
                AgentId = target.AgentId,
                Alias = target.Alias,
                Ok = true,
                Status = updateAvailable ? "update_available" : "up_to_date",
                Rid = probe.Rid,
                FromVersion = probe.PluginVersion,
                ToVersion = targetVersion,
                FromHostVersion = probe.HostVersion,
                InstallKind = probe.InstallKind,
                SupportsMirrorUpdate = probe.SupportsMirrorUpdate,
                DistributionMode = "none",
                Changed = false,
                GenerationBefore = probe.GenerationBefore,
                Message = updateAvailable
                    ? $"Update available: {probe.PluginVersion ?? "(unknown)"} -> {targetVersion}."
                    : $"Already at version {targetVersion}.",
                Warnings = warnings,
            };
        }

        // 5. Same-version skip unless --force
        if (!request.Force && !updateAvailable)
        {
            return new RemoteHostUpdateResult
            {
                Target = display,
                AgentId = target.AgentId,
                Alias = target.Alias,
                Ok = true,
                Status = "skipped_up_to_date",
                Rid = probe.Rid,
                FromVersion = probe.PluginVersion,
                ToVersion = targetVersion,
                FromHostVersion = probe.HostVersion,
                InstallKind = probe.InstallKind,
                SupportsMirrorUpdate = probe.SupportsMirrorUpdate,
                DistributionMode = "none",
                Changed = false,
                GenerationBefore = probe.GenerationBefore,
                Message = $"Already at target version {targetVersion}.",
                Warnings = warnings,
            };
        }

        var isOfflineArchive = !string.IsNullOrWhiteSpace(request.ArchivePath);
        var isLegacyInstalledPlugin = !probe.SupportsMirrorUpdate &&
                                      string.Equals(probe.InstallKind, "installed_plugin", StringComparison.OrdinalIgnoreCase);
        var plannedDistribution = isLegacyInstalledPlugin
            ? (isOfflineArchive ? "legacy_push" : "direct_pull")
            : isOfflineArchive
                ? (probe.SupportsMirrorUpdate ? "controller_push" : "legacy_push")
                : (probe.SupportsMirrorUpdate ? "direct_pull" : "legacy_push");

        // 6. Dry-run mode (zero writes)
        if (request.DryRun)
        {
            return new RemoteHostUpdateResult
            {
                Target = display,
                AgentId = target.AgentId,
                Alias = target.Alias,
                Ok = true,
                Status = "dry_run",
                Rid = probe.Rid,
                FromVersion = probe.PluginVersion,
                ToVersion = targetVersion,
                FromHostVersion = probe.HostVersion,
                InstallKind = probe.InstallKind,
                SupportsMirrorUpdate = probe.SupportsMirrorUpdate,
                DistributionMode = plannedDistribution,
                Changed = false,
                GenerationBefore = probe.GenerationBefore,
                Message = $"Would update '{display}' ({probe.Rid}, {probe.PluginVersion ?? "unknown"} -> {targetVersion}) via {plannedDistribution}.",
                Warnings = warnings,
            };
        }

        // 7. Foreground protection before mutating remote host
        if (string.Equals(probe.HostingMode, "foreground", StringComparison.OrdinalIgnoreCase) &&
            probe.AgentAlive &&
            !request.AllowForegroundStop)
        {
            return FailedResult(
                target,
                MirrorErrorCodes.ForegroundAgentRunning,
                $"Remote host '{display}' is running an unmanaged foreground agent. Stop it first or pass --allow-foreground-stop.",
                probe);
        }

        var updateId = $"{_utcNow():yyyyMMddHHmmss}-{Guid.NewGuid().ToString("N")[..8]}";
        var remoteStageDir = $".dotrack-mirror-update-{updateId}";
        var remoteDirCreated = false;
        var deferRemoteStageCleanup = false;
        var distributionUsed = plannedDistribution;
        var restartExpected = !request.NoRestart &&
                              (string.Equals(probe.HostingMode, "service", StringComparison.OrdinalIgnoreCase) ||
                               string.Equals(probe.HostingMode, "detached", StringComparison.OrdinalIgnoreCase));
        var status = "scheduled";
        string? hostUpgradeHint = null;
        string? triggerMessage = null;
        string? remoteUpdateId = null;
        bool rolledBack = false;

        try
        {
            var dispatched = false;

            // Path 0: Legacy Route B (installed_plugin without 'mirror update') — delegate ONLY plugin layer, never overwrite standalone host!
            if (isLegacyInstalledPlugin)
            {
                var localTempRoot = Path.Combine(context.Paths.DataDirectory, "mirror", "update", "controller-staging", updateId);
                try
                {
                    IReadOnlyList<string> delegateArgv;
                    if (isOfflineArchive)
                    {
                        var fullArchive = Path.GetFullPath(request.ArchivePath!);
                        if (!File.Exists(fullArchive))
                        {
                            return FailedResult(target, MirrorErrorCodes.FileNotFound, $"Local archive '{fullArchive}' not found.", probe, warnings);
                        }

                        var archiveKind = MirrorBundleUpdateManager.DetectArchiveKind(fullArchive);
                        var assetName = Path.GetFileName(fullArchive);
                        if (archiveKind != MirrorUpdateArchiveKind.Nupkg)
                        {
                            return FailedResult(
                                target,
                                MirrorErrorCodes.ArchiveInvalid,
                                $"Remote host '{display}' uses an installed plugin layout ('installed_plugin'); offline bundle archive '{assetName}' is not supported. Supply a '.nupkg' package or omit --archive to upgrade online.",
                                probe,
                                warnings);
                        }

                        if (!string.IsNullOrWhiteSpace(request.ExpectedSha256))
                        {
                            var sha256 = await RelayChecksumParser.ComputeFileSha256HexAsync(fullArchive, cancellationToken).ConfigureAwait(false);
                            var expected = request.ExpectedSha256.Trim().ToLowerInvariant();
                            if (!RelayChecksumParser.FixedTimeEqualsHex(expected, sha256))
                            {
                                return FailedResult(
                                    target,
                                    MirrorErrorCodes.ChecksumMismatch,
                                    $"Local archive SHA-256 mismatch for '{assetName}'.",
                                    probe,
                                    warnings);
                            }
                        }

                        var remoteNupkgPath = $"{remoteStageDir}/{assetName}";
                        var pushResult = await _transport
                            .PushFileAsync(target, context, fullArchive, remoteNupkgPath, overwrite: true, cancellationToken)
                            .ConfigureAwait(false);

                        if (!pushResult.TransportOk)
                        {
                            return FailedResult(
                                target,
                                pushResult.ErrorCode ?? MirrorErrorCodes.TransferAborted,
                                FormatPolicyOrTransportError(pushResult.ErrorCode, pushResult.ErrorMessage, $"push '{assetName}' to '{remoteNupkgPath}'"),
                                probe,
                                warnings);
                        }

                        remoteDirCreated = true;
                        var effectiveNupkgPath = !string.IsNullOrWhiteSpace(pushResult.RemotePath)
                            ? pushResult.RemotePath!
                            : remoteNupkgPath;
                        delegateArgv = ["dotrack", "plugin", "install", effectiveNupkgPath];
                        distributionUsed = "legacy_push";
                    }
                    else
                    {
                        delegateArgv = ["dotrack", "plugin", "upgrade", MirrorUpdateConstants.PluginPackageId, "--version", targetVersion];
                        distributionUsed = "direct_pull";
                    }

                    var delegateRes = await _transport
                        .ExecAsync(target, context, delegateArgv, timeoutSeconds: 180, cancellationToken: cancellationToken)
                        .ConfigureAwait(false);

                    if (!delegateRes.TransportOk || delegateRes.RemoteExitCode != 0)
                    {
                        var detail = !delegateRes.TransportOk
                            ? FormatPolicyOrTransportError(delegateRes.ErrorCode, delegateRes.ErrorMessage, string.Join(' ', delegateArgv))
                            : (string.IsNullOrWhiteSpace(delegateRes.Stderr)
                                ? $"Remote '{string.Join(' ', delegateArgv)}' exited with code {delegateRes.RemoteExitCode}."
                                : delegateRes.Stderr.Trim());
                        return FailedResult(
                            target,
                            delegateRes.ErrorCode ?? MirrorErrorCodes.UpdateFailed,
                            detail,
                            probe,
                            warnings);
                    }

                    status = "delegated";
                    hostUpgradeHint = "To upgrade the standalone Dotrack host itself, run 'dotnet tool update -g Dotrack.Host' or install the latest release binary manually.";
                    triggerMessage = $"Delegated legacy installed-plugin update via '{string.Join(' ', delegateArgv)}'.";

                    if (restartExpected && !request.NoRestart)
                    {
                        remoteDirCreated = true;
                        var restartRes = await TriggerLegacyDetachedRestartAsync(
                            target,
                            context,
                            probe,
                            updateId,
                            remoteStageDir,
                            localTempRoot,
                            cancellationToken).ConfigureAwait(false);

                        if (!restartRes.Ok)
                        {
                            return FailedResult(
                                target,
                                restartRes.ErrorCode ?? MirrorErrorCodes.UpdateFailed,
                                restartRes.ErrorMessage ?? "Failed to schedule detached agent restart after plugin upgrade.",
                                probe,
                                warnings);
                        }
                    }

                    dispatched = true;
                }
                finally
                {
                    if (Directory.Exists(localTempRoot))
                    {
                        TryDeleteDirectory(localTempRoot);
                    }
                }
            }

            // Path 1: Direct pull on modern remote agents when no local --archive is specified
            if (!dispatched && !isOfflineArchive && probe.SupportsMirrorUpdate)
            {
                var directArgs = BuildRemoteMirrorUpdateArgv(request, targetVersion, remoteArchivePath: null, sha256: null);
                var directOutcome = await _transport
                    .ExecAsync(target, context, directArgs, timeoutSeconds: 180, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);

                if (!directOutcome.TransportOk)
                {
                    if (IsDirectPullFallbackEligible(directOutcome.ErrorCode))
                    {
                        warnings.Add($"Direct pull failed with '{directOutcome.ErrorCode}'; falling back to controller push.");
                    }
                    else
                    {
                        return FailedResult(
                            target,
                            directOutcome.ErrorCode ?? MirrorErrorCodes.UpdateFailed,
                            FormatPolicyOrTransportError(directOutcome.ErrorCode, directOutcome.ErrorMessage, "remote direct pull"),
                            probe,
                            warnings);
                    }
                }
                else
                {
                    var parsedDirect = ParseRemoteUpdateCommandResult(directOutcome.Stdout, directOutcome.Stderr);
                    if (parsedDirect.Ok)
                    {
                        status = parsedDirect.Status ?? "scheduled";
                        hostUpgradeHint = parsedDirect.HostUpgradeHint;
                        triggerMessage = parsedDirect.Message;
                        remoteUpdateId = parsedDirect.UpdateId;
                        restartExpected = parsedDirect.RestartTriggered && !request.NoRestart;
                        distributionUsed = "direct_pull";
                        dispatched = true;
                    }
                    else if (IsDirectPullFallbackEligible(parsedDirect.ErrorCode))
                    {
                        warnings.Add($"Remote direct pull returned '{parsedDirect.ErrorCode}'; falling back to controller push.");
                    }
                    else
                    {
                        return FailedResult(
                            target,
                            parsedDirect.ErrorCode ?? MirrorErrorCodes.UpdateFailed,
                            parsedDirect.Message ?? $"Remote direct pull failed (exit {directOutcome.RemoteExitCode}).",
                            probe,
                            warnings);
                    }
                }
            }

            // Path 2: Controller staging + relative-path push (offline --archive, direct-pull fallback, or legacy agent)
            if (!dispatched)
            {
                var localTempRoot = Path.Combine(context.Paths.DataDirectory, "mirror", "update", "controller-staging", updateId);
                string? stagedDirToClean = null;

                try
                {
                    string localArchivePath;
                    string assetName;
                    string sha256;

                    if (isOfflineArchive)
                    {
                        var fullArchive = Path.GetFullPath(request.ArchivePath!);
                        if (!File.Exists(fullArchive))
                        {
                            return FailedResult(target, MirrorErrorCodes.FileNotFound, $"Local archive '{fullArchive}' not found.", probe, warnings);
                        }

                        var archiveKind = MirrorBundleUpdateManager.DetectArchiveKind(fullArchive);
                        assetName = Path.GetFileName(fullArchive);

                        if (archiveKind != MirrorUpdateArchiveKind.Nupkg &&
                            !ArchiveMatchesRid(assetName, probe.Rid))
                        {
                            return FailedResult(
                                target,
                                MirrorErrorCodes.ArchiveInvalid,
                                $"Archive '{assetName}' does not match remote RID '{probe.Rid}'.",
                                probe,
                                warnings);
                        }

                        sha256 = await RelayChecksumParser.ComputeFileSha256HexAsync(fullArchive, cancellationToken).ConfigureAwait(false);
                        if (!string.IsNullOrWhiteSpace(request.ExpectedSha256))
                        {
                            var expected = request.ExpectedSha256.Trim().ToLowerInvariant();
                            if (!RelayChecksumParser.FixedTimeEqualsHex(expected, sha256))
                            {
                                return FailedResult(
                                    target,
                                    MirrorErrorCodes.ChecksumMismatch,
                                    $"Local archive SHA-256 mismatch for '{assetName}'.",
                                    probe,
                                    warnings);
                            }
                        }

                        localArchivePath = fullArchive;
                    }
                    else
                    {
                        // CRITICAL: SkipPrecheck = true when staging a cross-RID bundle on the controller!
                        var staged = await _bundleUpdateManager
                            .StageAndVerifyAsync(new MirrorBundleStageRequest
                            {
                                StagingRootDirectory = localTempRoot,
                                Version = targetVersion,
                                Source = request.Source,
                                RidOverride = probe.Rid,
                                AllowInsecureHttp = request.AllowInsecureHttp,
                                SkipPrecheck = true,
                            }, cancellationToken)
                            .ConfigureAwait(false);

                        stagedDirToClean = localTempRoot;
                        localArchivePath = staged.ArchivePath;
                        assetName = staged.AssetName;
                        sha256 = staged.Sha256;
                    }

                    var remoteArchivePath = $"{remoteStageDir}/{assetName}";
                    var pushResult = await _transport
                        .PushFileAsync(target, context, localArchivePath, remoteArchivePath, overwrite: true, cancellationToken)
                        .ConfigureAwait(false);

                    if (!pushResult.TransportOk)
                    {
                        return FailedResult(
                            target,
                            pushResult.ErrorCode ?? MirrorErrorCodes.TransferAborted,
                            FormatPolicyOrTransportError(pushResult.ErrorCode, pushResult.ErrorMessage, $"push '{assetName}' to '{remoteArchivePath}'"),
                            probe,
                            warnings);
                    }

                    remoteDirCreated = true;

                    var effectiveRemoteArchivePath = !string.IsNullOrWhiteSpace(pushResult.RemotePath)
                        ? pushResult.RemotePath!
                        : remoteArchivePath;
                    var effectiveRemoteStageDir = !string.IsNullOrWhiteSpace(pushResult.RemotePath)
                        ? (GetRemoteParentDirectory(pushResult.RemotePath, probe.Os) ?? remoteStageDir)
                        : remoteStageDir;

                    if (probe.SupportsMirrorUpdate)
                    {
                        distributionUsed = "controller_push";
                        var execArgs = BuildRemoteMirrorUpdateArgv(request, targetVersion, effectiveRemoteArchivePath, sha256);
                        var execOutcome = await _transport
                            .ExecAsync(target, context, execArgs, timeoutSeconds: 180, cancellationToken: cancellationToken)
                            .ConfigureAwait(false);

                        if (!execOutcome.TransportOk)
                        {
                            return FailedResult(
                                target,
                                execOutcome.ErrorCode ?? MirrorErrorCodes.UpdateFailed,
                                FormatPolicyOrTransportError(execOutcome.ErrorCode, execOutcome.ErrorMessage, "remote mirror update"),
                                probe,
                                warnings);
                        }

                        var parsed = ParseRemoteUpdateCommandResult(execOutcome.Stdout, execOutcome.Stderr);
                        if (!parsed.Ok)
                        {
                            return FailedResult(
                                target,
                                parsed.ErrorCode ?? MirrorErrorCodes.UpdateFailed,
                                parsed.Message ?? $"Remote mirror update failed (exit {execOutcome.RemoteExitCode}).",
                                probe,
                                warnings);
                        }

                        status = parsed.Status ?? "scheduled";
                        hostUpgradeHint = parsed.HostUpgradeHint;
                        triggerMessage = parsed.Message;
                        remoteUpdateId = parsed.UpdateId;
                        restartExpected = parsed.RestartTriggered && !request.NoRestart;
                    }
                    else
                    {
                        distributionUsed = "legacy_push";
                        var legacyResult = await TriggerLegacyRemoteUpdateAsync(
                            target,
                            context,
                            probe,
                            updateId,
                            targetVersion,
                            remoteStageDir,
                            effectiveRemoteStageDir,
                            effectiveRemoteArchivePath,
                            sha256,
                            request,
                            localTempRoot,
                            cancellationToken).ConfigureAwait(false);

                        if (!legacyResult.Ok)
                        {
                            return FailedResult(
                                target,
                                legacyResult.ErrorCode ?? MirrorErrorCodes.UpdateFailed,
                                legacyResult.ErrorMessage ?? "Legacy remote update trigger failed.",
                                probe,
                                warnings);
                        }

                        status = "scheduled";
                        triggerMessage = legacyResult.Message;
                        if (!restartExpected || request.NoRestart)
                        {
                            // Detached legacy script executes asynchronously after return and self-cleans upon completion.
                            deferRemoteStageCleanup = true;
                        }
                    }
                }
                finally
                {
                    if (stagedDirToClean is not null || Directory.Exists(localTempRoot))
                    {
                        TryDeleteDirectory(localTempRoot);
                    }
                }
            }

            // 8. Closed-loop verification when a restart is expected
            long? generationAfter = null;
            string? toHostVersion = null;
            string? verifiedPluginVersion = targetVersion;
            bool? doctorHealthy = null;

            if (restartExpected && !request.NoRestart)
            {
                var reconnect = await WaitForGenerationIncrementAsync(
                    target,
                    probe.GenerationBefore,
                    TimeSpan.FromSeconds(request.VerifyTimeoutSeconds),
                    cancellationToken).ConfigureAwait(false);

                if (reconnect is null)
                {
                    // Best-effort read of remote update-state.json to enrich diagnostics
                    var remoteState = await TryReadRemoteUpdateStateAsync(target, context, probe.Os, cancellationToken)
                        .ConfigureAwait(false);
                    rolledBack = remoteState?.RolledBack == true;

                    var detail = rolledBack
                        ? $"Remote host '{display}' rolled back after failing update ({remoteState?.ErrorMessage ?? "unknown error"})."
                        : $"Remote host '{display}' did not reconnect with generation > {probe.GenerationBefore} within {request.VerifyTimeoutSeconds}s.";

                    return new RemoteHostUpdateResult
                    {
                        Target = display,
                        AgentId = target.AgentId,
                        Alias = target.Alias,
                        Ok = false,
                        Status = "failed",
                        Rid = probe.Rid,
                        FromVersion = probe.PluginVersion,
                        ToVersion = targetVersion,
                        FromHostVersion = probe.HostVersion,
                        InstallKind = probe.InstallKind,
                        SupportsMirrorUpdate = probe.SupportsMirrorUpdate,
                        DistributionMode = distributionUsed,
                        Changed = true,
                        RestartTriggered = true,
                        RolledBack = rolledBack,
                        GenerationBefore = probe.GenerationBefore,
                        ErrorCode = MirrorErrorCodes.UpdateVerifyTimeout,
                        ErrorMessage = detail,
                        Warnings = warnings,
                    };
                }

                generationAfter = reconnect.Generation;

                // Inspect remote update-state.json even after reconnect: a rollback also restarts
                // the service and increments generation, which would otherwise mask a failed --force update.
                var postState = await TryReadRemoteUpdateStateAsync(target, context, probe.Os, cancellationToken)
                    .ConfigureAwait(false);
                if (postState is not null &&
                    (string.IsNullOrWhiteSpace(remoteUpdateId) ||
                     string.Equals(postState.UpdateId, remoteUpdateId, StringComparison.Ordinal)) &&
                    (postState.RolledBack ||
                     string.Equals(postState.Stage, "rolled_back", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(postState.Stage, "failed", StringComparison.OrdinalIgnoreCase)))
                {
                    rolledBack = postState.RolledBack ||
                        string.Equals(postState.Stage, "rolled_back", StringComparison.OrdinalIgnoreCase);
                    var stateErrCode = postState.ErrorCode ?? MirrorErrorCodes.UpdateFailed;
                    var stateErrMsg = rolledBack
                        ? $"Remote host '{display}' rolled back after failing update ({postState.ErrorMessage ?? "unknown error"})."
                        : $"Remote host '{display}' reported failed update state ({postState.ErrorMessage ?? "unknown error"}).";

                    return new RemoteHostUpdateResult
                    {
                        Target = display,
                        AgentId = target.AgentId,
                        Alias = target.Alias,
                        Ok = false,
                        Status = "failed",
                        Rid = probe.Rid,
                        FromVersion = probe.PluginVersion,
                        ToVersion = probe.PluginVersion ?? targetVersion,
                        FromHostVersion = probe.HostVersion,
                        InstallKind = probe.InstallKind,
                        SupportsMirrorUpdate = probe.SupportsMirrorUpdate,
                        DistributionMode = distributionUsed,
                        Changed = false,
                        RestartTriggered = true,
                        RolledBack = rolledBack,
                        GenerationBefore = probe.GenerationBefore,
                        GenerationAfter = generationAfter,
                        ErrorCode = stateErrCode,
                        ErrorMessage = stateErrMsg,
                        Warnings = warnings,
                    };
                }

                var verifyOutcome = await VerifyPostUpdateHealthAsync(
                    target,
                    context,
                    targetVersion,
                    warnings,
                    cancellationToken).ConfigureAwait(false);

                toHostVersion = verifyOutcome.HostVersion;
                verifiedPluginVersion = verifyOutcome.PluginVersion ?? targetVersion;
                doctorHealthy = verifyOutcome.DoctorHealthy;

                if (!verifyOutcome.Ok)
                {
                    return new RemoteHostUpdateResult
                    {
                        Target = display,
                        AgentId = target.AgentId,
                        Alias = target.Alias,
                        Ok = false,
                        Status = "failed",
                        Rid = probe.Rid,
                        FromVersion = probe.PluginVersion,
                        ToVersion = verifiedPluginVersion,
                        FromHostVersion = probe.HostVersion,
                        ToHostVersion = toHostVersion,
                        InstallKind = probe.InstallKind,
                        SupportsMirrorUpdate = probe.SupportsMirrorUpdate,
                        DistributionMode = distributionUsed,
                        Changed = true,
                        RestartTriggered = true,
                        GenerationBefore = probe.GenerationBefore,
                        GenerationAfter = generationAfter,
                        DoctorHealthy = doctorHealthy,
                        ErrorCode = verifyOutcome.ErrorCode ?? MirrorErrorCodes.UpdateFailed,
                        ErrorMessage = verifyOutcome.ErrorMessage,
                        Warnings = warnings,
                    };
                }

                status = "updated";
            }

            return new RemoteHostUpdateResult
            {
                Target = display,
                AgentId = target.AgentId,
                Alias = target.Alias,
                Ok = true,
                Status = status,
                Rid = probe.Rid,
                FromVersion = probe.PluginVersion,
                ToVersion = verifiedPluginVersion,
                FromHostVersion = probe.HostVersion,
                ToHostVersion = toHostVersion,
                InstallKind = probe.InstallKind,
                SupportsMirrorUpdate = probe.SupportsMirrorUpdate,
                DistributionMode = distributionUsed,
                Changed = true,
                RestartTriggered = restartExpected && !request.NoRestart,
                RolledBack = false,
                GenerationBefore = probe.GenerationBefore,
                GenerationAfter = generationAfter,
                DoctorHealthy = doctorHealthy,
                HostUpgradeHint = hostUpgradeHint,
                Message = triggerMessage ?? $"Updated '{display}' to {verifiedPluginVersion}.",
                Warnings = warnings,
            };
        }
        finally
        {
            if (remoteDirCreated && !deferRemoteStageCleanup)
            {
                await TryCleanupRemoteStageDirAsync(target, context, probe.Os, remoteStageDir, warnings, cancellationToken)
                    .ConfigureAwait(false);
            }
        }
    }

    private async Task<(RemoteProbeInfo? Probe, RemoteHostUpdateResult? Failure)> ProbeRemoteHostAsync(
        RemoteTargetDescriptor target,
        ICommandContext context,
        long generationBefore,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        // 1. dotrack --version
        var versionRes = await _transport.ExecAsync(target, context, ["dotrack", "--version"], timeoutSeconds: 20, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!versionRes.TransportOk)
        {
            return (null, FailedResult(target, versionRes.ErrorCode ?? MirrorErrorCodes.InternalError, FormatPolicyOrTransportError(versionRes.ErrorCode, versionRes.ErrorMessage, "dotrack --version")));
        }

        var hostVersion = ExtractFirstLine(versionRes.Stdout) ?? ExtractFirstLine(versionRes.Stderr);

        // 2. dotrack plugin list --output json
        var pluginListRes = await _transport.ExecAsync(target, context, ["dotrack", "plugin", "list", "--output", "json"], timeoutSeconds: 20, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!pluginListRes.TransportOk)
        {
            return (null, FailedResult(target, pluginListRes.ErrorCode ?? MirrorErrorCodes.InternalError, FormatPolicyOrTransportError(pluginListRes.ErrorCode, pluginListRes.ErrorMessage, "dotrack plugin list")));
        }

        var (pluginVersion, installKind, shadowKind) = ParseRemotePluginList(pluginListRes.Stdout, warnings);

        // 3. dotrack mirror service status --output json
        var serviceRes = await _transport.ExecAsync(target, context, ["dotrack", "mirror", "service", "status", "--output", "json"], timeoutSeconds: 20, cancellationToken: cancellationToken).ConfigureAwait(false);
        var osFromService = string.Empty;
        var hostingMode = "none";
        var agentAlive = true;
        var serviceInstalled = false;
        var serviceRunning = false;
        string? serviceName = null;
        string? serviceDefinitionPath = null;
        string? hostBinaryPath = null;

        if (serviceRes.TransportOk && serviceRes.RemoteExitCode == 0)
        {
            ParseRemoteServiceStatus(
                serviceRes.Stdout,
                out osFromService,
                out hostingMode,
                out agentAlive,
                out serviceInstalled,
                out serviceRunning,
                out serviceName,
                out serviceDefinitionPath,
                out hostBinaryPath);
        }
        else if (!serviceRes.TransportOk && IsPolicyError(serviceRes.ErrorCode))
        {
            return (null, FailedResult(target, serviceRes.ErrorCode!, FormatPolicyOrTransportError(serviceRes.ErrorCode, serviceRes.ErrorMessage, "dotrack mirror service status")));
        }

        // 4. dotrack mirror update --help (detect capability)
        var updateHelpRes = await _transport.ExecAsync(target, context, ["dotrack", "mirror", "update", "--help"], timeoutSeconds: 20, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!updateHelpRes.TransportOk && IsPolicyError(updateHelpRes.ErrorCode))
        {
            return (null, FailedResult(target, updateHelpRes.ErrorCode!, FormatPolicyOrTransportError(updateHelpRes.ErrorCode, updateHelpRes.ErrorMessage, "dotrack mirror update --help")));
        }

        var supportsMirrorUpdate = ParseSupportsMirrorUpdateHelp(updateHelpRes);

        // 5. Architecture probe (Windows powershell vs Unix uname -sm)
        var isWindowsHint = string.Equals(osFromService, "windows", StringComparison.OrdinalIgnoreCase);
        string detectedOs;
        string? detectedArch;
        string? windowsPowerShellExe = null;

        if (isWindowsHint)
        {
            detectedOs = "windows";
            var (psRes, psExe) = await ExecWindowsPowerShellAsync(
                target,
                context,
                "[System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture",
                timeoutSeconds: 20,
                cancellationToken).ConfigureAwait(false);
            if (!psRes.TransportOk && IsPolicyError(psRes.ErrorCode))
            {
                return (null, FailedResult(target, psRes.ErrorCode!, FormatPolicyOrTransportError(psRes.ErrorCode, psRes.ErrorMessage, "PowerShell OSArchitecture probe")));
            }

            detectedArch = NormalizeArch(psRes.Stdout);
            windowsPowerShellExe = psExe;
        }
        else
        {
            var unameRes = await _transport.ExecAsync(target, context, ["uname", "-sm"], timeoutSeconds: 20, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!unameRes.TransportOk && IsPolicyError(unameRes.ErrorCode))
            {
                return (null, FailedResult(target, unameRes.ErrorCode!, FormatPolicyOrTransportError(unameRes.ErrorCode, unameRes.ErrorMessage, "uname -sm")));
            }

            if (unameRes.TransportOk && unameRes.RemoteExitCode == 0)
            {
                (detectedOs, detectedArch) = ParseUnameOutput(unameRes.Stdout);
            }
            else
            {
                // Fallback if service status omitted platform and uname is unavailable (likely Windows)
                var (psRes, psExe) = await ExecWindowsPowerShellAsync(
                    target,
                    context,
                    "[System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture",
                    timeoutSeconds: 20,
                    cancellationToken).ConfigureAwait(false);
                if (psRes.TransportOk && psRes.RemoteExitCode == 0)
                {
                    detectedOs = "windows";
                    detectedArch = NormalizeArch(psRes.Stdout);
                    windowsPowerShellExe = psExe;
                }
                else
                {
                    return (null, FailedResult(target, MirrorErrorCodes.UnsupportedPlatform, "Could not determine remote OS/architecture via 'uname -sm' or PowerShell."));
                }
            }
        }

        var rid = BuildRid(detectedOs, detectedArch);
        if (rid is null)
        {
            return (null, FailedResult(target, MirrorErrorCodes.UnsupportedPlatform, $"Unsupported remote platform '{detectedOs}/{detectedArch ?? "unknown"}'."));
        }

        var appDir = GetRemoteParentDirectory(hostBinaryPath, detectedOs);
        return (new RemoteProbeInfo(
            Rid: rid,
            Os: detectedOs,
            Arch: detectedArch,
            HostVersion: hostVersion,
            PluginVersion: pluginVersion,
            InstallKind: installKind,
            HostingMode: hostingMode,
            AgentAlive: agentAlive,
            ServiceInstalled: serviceInstalled,
            ServiceRunning: serviceRunning,
            ServiceName: serviceName,
            ServiceDefinitionPath: serviceDefinitionPath,
            HostBinaryPath: hostBinaryPath,
            AppDirectory: appDir,
            SymlinkPath: null,
            VersionRootDirectory: null,
            DefaultsRelayUrl: null,
            RelayUrlNeedsMigration: false,
            SupportsMirrorUpdate: supportsMirrorUpdate,
            ShadowKind: shadowKind,
            GenerationBefore: generationBefore,
            Warnings: warnings,
            WindowsPowerShellExecutable: windowsPowerShellExe), null);
    }

    private async Task<string> ResolveTargetVersionAsync(
        RemoteUpdateRequest request,
        string rid,
        string? currentPluginVersion,
        ConcurrentDictionary<string, string> versionCache,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(request.ArchivePath))
        {
            if (IsExplicitSemVer(request.Version))
            {
                return MirrorBundleUpdateManager.NormalizeExplicitVersion(request.Version);
            }

            var fileName = Path.GetFileName(request.ArchivePath);
            var match = ArchiveRidRegex.Match(fileName);
            if (match.Success && MirrorSemVer.TryParse(match.Groups["version"].Value, out var inferred))
            {
                return inferred!.ToCoreString();
            }

            var nupkgMatch = Regex.Match(fileName, @"^dotrack-plugin-mirror\.(?<version>.+)\.nupkg$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
            if (nupkgMatch.Success && MirrorSemVer.TryParse(nupkgMatch.Groups["version"].Value, out var nupkgVer))
            {
                return nupkgVer!.ToCoreString();
            }

            throw new MirrorUpdateException(
                MirrorErrorCodes.UpdateVersionInvalid,
                $"Could not infer target version from local archive '{fileName}'. Pass --version explicitly.");
        }

        if (IsExplicitSemVer(request.Version))
        {
            return MirrorBundleUpdateManager.NormalizeExplicitVersion(request.Version);
        }

        var cacheKey = $"{request.Source ?? "github"}|{rid}";
        if (versionCache.TryGetValue(cacheKey, out var cached))
        {
            return cached;
        }

        var check = await _bundleUpdateManager
            .CheckForUpdateAsync(new MirrorUpdateCheckRequest
            {
                Version = MirrorUpdateConstants.LatestVersionKeyword,
                Source = request.Source,
                RidOverride = rid,
                CurrentVersion = currentPluginVersion,
                AllowInsecureHttp = request.AllowInsecureHttp,
            }, cancellationToken)
            .ConfigureAwait(false);

        versionCache[cacheKey] = check.LatestVersion;
        return check.LatestVersion;
    }

    private async Task<LegacyTriggerResult> TriggerLegacyDetachedRestartAsync(
        RemoteTargetDescriptor target,
        ICommandContext context,
        RemoteProbeInfo probe,
        string updateId,
        string remoteStageDirRelative,
        string localTempRoot,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(localTempRoot);

        if (string.Equals(probe.Os, "windows", StringComparison.OrdinalIgnoreCase))
        {
            var tempTaskName = $"DotrackMirrorLegacyRestart-{updateId}";
            var serviceName = string.IsNullOrWhiteSpace(probe.ServiceName)
                ? $"DotrackMirrorAgent-{context.ActiveProfile}"
                : probe.ServiceName!;
            var relativeScriptPath = $"{remoteStageDirRelative}/restart-{updateId}.ps1";
            var relativeXmlPath = $"{remoteStageDirRelative}/task-restart-{updateId}.xml";
            var localScriptPath = Path.Combine(localTempRoot, $"restart-{updateId}.ps1");
            var localXmlPath = Path.Combine(localTempRoot, $"task-restart-{updateId}.xml");

            // Push a bootstrap placeholder first or push script -> derive canonical remote stage dir -> overwrite with absolute paths!
            File.WriteAllText(
                localScriptPath,
                LegacyRemoteUpdateScriptBuilder.BuildWindowsDetachedRestartScript(
                    updateId,
                    tempTaskName,
                    relativeScriptPath,
                    relativeXmlPath,
                    serviceName,
                    remoteStageDirRelative,
                    probe.HostBinaryPath,
                    probe.ServiceDefinitionPath),
                new UTF8Encoding(true));

            var pushScript = await _transport.PushFileAsync(target, context, localScriptPath, relativeScriptPath, overwrite: true, cancellationToken).ConfigureAwait(false);
            if (!pushScript.TransportOk)
            {
                return new LegacyTriggerResult(false, pushScript.ErrorCode, pushScript.ErrorMessage, null);
            }

            var canonicalScriptPath = !string.IsNullOrWhiteSpace(pushScript.RemotePath) ? pushScript.RemotePath! : relativeScriptPath;
            var canonicalStageDir = GetRemoteParentDirectory(canonicalScriptPath, "windows") ?? remoteStageDirRelative;
            var canonicalXmlPath = CombineRemotePath(canonicalStageDir, $"task-restart-{updateId}.xml", "windows");

            if (!string.Equals(canonicalScriptPath, relativeScriptPath, StringComparison.Ordinal))
            {
                File.WriteAllText(
                    localScriptPath,
                    LegacyRemoteUpdateScriptBuilder.BuildWindowsDetachedRestartScript(
                        updateId,
                        tempTaskName,
                        canonicalScriptPath,
                        canonicalXmlPath,
                        serviceName,
                        canonicalStageDir,
                        probe.HostBinaryPath,
                        probe.ServiceDefinitionPath),
                    new UTF8Encoding(true));

                pushScript = await _transport.PushFileAsync(target, context, localScriptPath, relativeScriptPath, overwrite: true, cancellationToken).ConfigureAwait(false);
                if (!pushScript.TransportOk)
                {
                    return new LegacyTriggerResult(false, pushScript.ErrorCode, pushScript.ErrorMessage, null);
                }
            }

            File.WriteAllText(
                localXmlPath,
                LegacyRemoteUpdateScriptBuilder.BuildWindowsTaskXml(updateId, canonicalScriptPath, canonicalStageDir, probe.WindowsPowerShellExecutable),
                Encoding.Unicode);

            var pushXml = await _transport.PushFileAsync(target, context, localXmlPath, relativeXmlPath, overwrite: true, cancellationToken).ConfigureAwait(false);
            if (!pushXml.TransportOk)
            {
                return new LegacyTriggerResult(false, pushXml.ErrorCode, pushXml.ErrorMessage, null);
            }

            var xmlArgPath = !string.IsNullOrWhiteSpace(pushXml.RemotePath) ? pushXml.RemotePath! : canonicalXmlPath;
            var createRes = await _transport.ExecAsync(target, context, ["schtasks", "/Create", "/F", "/TN", tempTaskName, "/XML", xmlArgPath], timeoutSeconds: 30, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!createRes.TransportOk || createRes.RemoteExitCode != 0)
            {
                return new LegacyTriggerResult(false, createRes.ErrorCode ?? MirrorErrorCodes.UpdateFailed, createRes.ErrorMessage ?? createRes.Stderr, null);
            }

            var runRes = await _transport.ExecAsync(target, context, ["schtasks", "/Run", "/TN", tempTaskName], timeoutSeconds: 30, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!runRes.TransportOk || runRes.RemoteExitCode != 0)
            {
                return new LegacyTriggerResult(false, runRes.ErrorCode ?? MirrorErrorCodes.UpdateFailed, runRes.ErrorMessage ?? runRes.Stderr, null);
            }

            return new LegacyTriggerResult(true, null, null, $"Triggered detached Windows restart task '{tempTaskName}'.");
        }
        else
        {
            var relativeScriptPath = $"{remoteStageDirRelative}/restart-{updateId}.sh";
            var localScriptPath = Path.Combine(localTempRoot, $"restart-{updateId}.sh");
            var content = LegacyRemoteUpdateScriptBuilder.BuildPosixDetachedRestartScript(
                updateId,
                probe.Os,
                probe.HostingMode ?? "none",
                probe.ServiceName,
                probe.ServiceDefinitionPath,
                context.ActiveProfile,
                remoteStageDirRelative,
                probe.HostBinaryPath).Replace("\r\n", "\n", StringComparison.Ordinal);
            File.WriteAllText(localScriptPath, content, new UTF8Encoding(false));

            var pushScript = await _transport.PushFileAsync(target, context, localScriptPath, relativeScriptPath, overwrite: true, cancellationToken).ConfigureAwait(false);
            if (!pushScript.TransportOk)
            {
                return new LegacyTriggerResult(false, pushScript.ErrorCode, pushScript.ErrorMessage, null);
            }

            var scriptArgPath = !string.IsNullOrWhiteSpace(pushScript.RemotePath) ? pushScript.RemotePath! : relativeScriptPath;
            var launchArgv = LegacyRemoteUpdateScriptBuilder.BuildPosixDetachedLaunchArgv(scriptArgPath);
            var launchRes = await _transport.ExecAsync(target, context, launchArgv, timeoutSeconds: 30, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!launchRes.TransportOk || launchRes.RemoteExitCode != 0)
            {
                return new LegacyTriggerResult(false, launchRes.ErrorCode ?? MirrorErrorCodes.UpdateFailed, launchRes.ErrorMessage ?? launchRes.Stderr, null);
            }

            return new LegacyTriggerResult(true, null, null, "Triggered detached POSIX agent restart script.");
        }
    }

    private async Task<LegacyTriggerResult> TriggerLegacyRemoteUpdateAsync(
        RemoteTargetDescriptor target,
        ICommandContext context,
        RemoteProbeInfo probe,
        string updateId,
        string targetVersion,
        string remoteStageDirRelative,
        string effectiveRemoteStageDir,
        string effectiveRemoteArchivePath,
        string sha256,
        RemoteUpdateRequest request,
        string localTempRoot,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(localTempRoot);
        var scriptRequest = new LegacyRemoteUpdateScriptRequest
        {
            UpdateId = updateId,
            Os = probe.Os,
            Rid = probe.Rid,
            TargetVersion = targetVersion,
            RemoteArchivePath = effectiveRemoteArchivePath,
            ExpectedSha256 = sha256,
            RemoteStageDir = effectiveRemoteStageDir,
            HostBinaryPath = probe.HostBinaryPath,
            AppDirectory = probe.AppDirectory,
            SymlinkPath = probe.SymlinkPath,
            VersionRootDirectory = probe.VersionRootDirectory,
            InstallKind = probe.InstallKind,
            HostingMode = probe.HostingMode ?? "none",
            ServiceName = probe.ServiceName,
            ServiceDefinitionPath = probe.ServiceDefinitionPath,
            Profile = context.ActiveProfile,
            MigrateRelayUrl = probe.DefaultsRelayUrl,
            NoRestart = request.NoRestart,
            Prune = request.Prune,
        };

        if (string.Equals(probe.Os, "windows", StringComparison.OrdinalIgnoreCase))
        {
            var tempTaskName = $"DotrackMirrorLegacyUpdate-{updateId}";
            var relativeScriptPath = $"{remoteStageDirRelative}/update-{updateId}.ps1";
            var relativeXmlPath = $"{remoteStageDirRelative}/task-update-{updateId}.xml";
            var canonicalScriptPath = CombineRemotePath(effectiveRemoteStageDir, $"update-{updateId}.ps1", "windows");
            var canonicalXmlPath = CombineRemotePath(effectiveRemoteStageDir, $"task-update-{updateId}.xml", "windows");
            var localScriptPath = Path.Combine(localTempRoot, $"update-{updateId}.ps1");
            var localXmlPath = Path.Combine(localTempRoot, $"task-update-{updateId}.xml");

            File.WriteAllText(localScriptPath, LegacyRemoteUpdateScriptBuilder.BuildWindowsUpdaterScript(scriptRequest, tempTaskName, canonicalScriptPath, canonicalXmlPath), new UTF8Encoding(true));
            File.WriteAllText(localXmlPath, LegacyRemoteUpdateScriptBuilder.BuildWindowsTaskXml(updateId, canonicalScriptPath, effectiveRemoteStageDir, probe.WindowsPowerShellExecutable), Encoding.Unicode);

            var pushScript = await _transport.PushFileAsync(target, context, localScriptPath, relativeScriptPath, overwrite: true, cancellationToken).ConfigureAwait(false);
            if (!pushScript.TransportOk)
            {
                return new LegacyTriggerResult(false, pushScript.ErrorCode, pushScript.ErrorMessage, null);
            }

            var pushXml = await _transport.PushFileAsync(target, context, localXmlPath, relativeXmlPath, overwrite: true, cancellationToken).ConfigureAwait(false);
            if (!pushXml.TransportOk)
            {
                return new LegacyTriggerResult(false, pushXml.ErrorCode, pushXml.ErrorMessage, null);
            }

            var xmlArgPath = !string.IsNullOrWhiteSpace(pushXml.RemotePath) ? pushXml.RemotePath! : canonicalXmlPath;
            var createRes = await _transport.ExecAsync(target, context, ["schtasks", "/Create", "/F", "/TN", tempTaskName, "/XML", xmlArgPath], timeoutSeconds: 30, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!createRes.TransportOk || createRes.RemoteExitCode != 0)
            {
                return new LegacyTriggerResult(false, createRes.ErrorCode ?? MirrorErrorCodes.UpdateFailed, createRes.ErrorMessage ?? createRes.Stderr, null);
            }

            var runRes = await _transport.ExecAsync(target, context, ["schtasks", "/Run", "/TN", tempTaskName], timeoutSeconds: 30, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!runRes.TransportOk || runRes.RemoteExitCode != 0)
            {
                return new LegacyTriggerResult(false, runRes.ErrorCode ?? MirrorErrorCodes.UpdateFailed, runRes.ErrorMessage ?? runRes.Stderr, null);
            }

            return new LegacyTriggerResult(true, null, null, $"Triggered legacy Windows update task '{tempTaskName}'.");
        }
        else
        {
            var relativeScriptPath = $"{remoteStageDirRelative}/update-{updateId}.sh";
            var canonicalScriptPath = CombineRemotePath(effectiveRemoteStageDir, $"update-{updateId}.sh", probe.Os);
            var localScriptPath = Path.Combine(localTempRoot, $"update-{updateId}.sh");
            var content = LegacyRemoteUpdateScriptBuilder.BuildPosixUpdateScript(scriptRequest)
                .Replace("\r\n", "\n", StringComparison.Ordinal);
            File.WriteAllText(localScriptPath, content, new UTF8Encoding(false));

            var pushScript = await _transport.PushFileAsync(target, context, localScriptPath, relativeScriptPath, overwrite: true, cancellationToken).ConfigureAwait(false);
            if (!pushScript.TransportOk)
            {
                return new LegacyTriggerResult(false, pushScript.ErrorCode, pushScript.ErrorMessage, null);
            }

            var scriptArgPath = !string.IsNullOrWhiteSpace(pushScript.RemotePath) ? pushScript.RemotePath! : canonicalScriptPath;
            var launchArgv = LegacyRemoteUpdateScriptBuilder.BuildPosixDetachedLaunchArgv(scriptArgPath);
            var launchRes = await _transport.ExecAsync(target, context, launchArgv, timeoutSeconds: 30, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (!launchRes.TransportOk || launchRes.RemoteExitCode != 0)
            {
                return new LegacyTriggerResult(false, launchRes.ErrorCode ?? MirrorErrorCodes.UpdateFailed, launchRes.ErrorMessage ?? launchRes.Stderr, null);
            }

            return new LegacyTriggerResult(true, null, null, "Triggered legacy detached POSIX self-update script.");
        }
    }

    private async Task<RemotePingOutcome?> WaitForGenerationIncrementAsync(
        RemoteTargetDescriptor target,
        long generationBefore,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        var deadline = _utcNow() + timeout;
        while (true)
        {
            var ping = await _transport.PingAsync(target, timeoutSeconds: 10, cancellationToken).ConfigureAwait(false);
            if (ping.TransportOk && ping.Online && ping.Generation > generationBefore)
            {
                return ping;
            }

            if (_utcNow() >= deadline)
            {
                return null;
            }

            await _delayAsync(VerifyPollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<PostVerifyOutcome> VerifyPostUpdateHealthAsync(
        RemoteTargetDescriptor target,
        ICommandContext context,
        string expectedVersion,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        var versionRes = await _transport.ExecAsync(target, context, ["dotrack", "--version"], timeoutSeconds: 20, cancellationToken: cancellationToken).ConfigureAwait(false);
        var hostVersion = versionRes.TransportOk ? ExtractFirstLine(versionRes.Stdout) : null;

        var pluginRes = await _transport.ExecAsync(target, context, ["dotrack", "plugin", "list", "--output", "json"], timeoutSeconds: 20, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (!pluginRes.TransportOk || pluginRes.RemoteExitCode != 0)
        {
            return new PostVerifyOutcome(false, hostVersion, null, null, pluginRes.ErrorCode ?? MirrorErrorCodes.UpdatePrecheckFailed, "Post-update 'dotrack plugin list' failed.");
        }

        var (actualPluginVersion, _, _) = ParseRemotePluginList(pluginRes.Stdout, warnings);
        if (pluginRes.Stdout.Contains("\"degraded\":true", StringComparison.OrdinalIgnoreCase) ||
            pluginRes.Stdout.Contains("\"status\":\"degraded\"", StringComparison.OrdinalIgnoreCase) ||
            pluginRes.Stdout.Contains("\"degraded\": true", StringComparison.OrdinalIgnoreCase))
        {
            return new PostVerifyOutcome(false, hostVersion, actualPluginVersion, null, MirrorErrorCodes.UpdatePrecheckFailed, "Post-update plugin reported degraded status.");
        }

        if (!string.IsNullOrWhiteSpace(actualPluginVersion) && !VersionsEqual(actualPluginVersion, expectedVersion))
        {
            return new PostVerifyOutcome(
                false,
                hostVersion,
                actualPluginVersion,
                null,
                MirrorErrorCodes.UpdatePrecheckFailed,
                $"Post-update plugin version mismatch: expected '{expectedVersion}', got '{actualPluginVersion}'.");
        }

        bool? doctorHealthy = null;
        var doctorRes = await _transport.ExecAsync(target, context, ["dotrack", "doctor", "--skip-network", "--output", "json"], timeoutSeconds: 30, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (doctorRes.TransportOk)
        {
            doctorHealthy = ParseDoctorHealthy(doctorRes.Stdout, doctorRes.RemoteExitCode);
            if (doctorHealthy == false)
            {
                return new PostVerifyOutcome(false, hostVersion, actualPluginVersion, false, MirrorErrorCodes.UpdateFailed, "Post-update 'dotrack doctor --skip-network' reported unhealthy state.");
            }
        }
        else
        {
            warnings.Add($"Post-update doctor check could not complete: {doctorRes.ErrorMessage}");
        }

        var statusRes = await _transport.ExecAsync(target, context, ["dotrack", "mirror", "service", "status", "--output", "json"], timeoutSeconds: 20, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (statusRes.TransportOk && statusRes.RemoteExitCode == 0)
        {
            ParseRemoteServiceStatus(statusRes.Stdout, out _, out _, out var alive, out _, out _, out _, out _, out _);
            if (!alive)
            {
                warnings.Add("Post-update 'mirror service status' reported agentAlive=false.");
            }
        }

        return new PostVerifyOutcome(true, hostVersion, actualPluginVersion ?? expectedVersion, doctorHealthy, null, null);
    }

    private async Task<(RemoteExecOutcome Outcome, string ShellExecutable)> ExecWindowsPowerShellAsync(
        RemoteTargetDescriptor target,
        ICommandContext context,
        string command,
        int timeoutSeconds,
        CancellationToken cancellationToken)
    {
        var winPs = await _transport.ExecAsync(
            target,
            context,
            ["powershell.exe", "-NoProfile", "-NonInteractive", "-Command", command],
            timeoutSeconds,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if ((winPs.TransportOk && winPs.RemoteExitCode == 0) ||
            (!winPs.TransportOk && IsPolicyError(winPs.ErrorCode)))
        {
            return (winPs, "powershell.exe");
        }

        // Fall back to PowerShell 7.x (pwsh.exe) when Windows PowerShell 5.1 is unavailable.
        var pwsh = await _transport.ExecAsync(
            target,
            context,
            ["pwsh.exe", "-NoProfile", "-NonInteractive", "-Command", command],
            timeoutSeconds,
            cancellationToken: cancellationToken).ConfigureAwait(false);

        return pwsh.TransportOk && pwsh.RemoteExitCode == 0
            ? (pwsh, "pwsh.exe")
            : (winPs, "powershell.exe");
    }

    private async Task<MirrorUpdateStateRecord?> TryReadRemoteUpdateStateAsync(
        RemoteTargetDescriptor target,
        ICommandContext context,
        string os,
        CancellationToken cancellationToken)
    {
        try
        {
            RemoteExecOutcome res;
            if (string.Equals(os, "windows", StringComparison.OrdinalIgnoreCase))
            {
                const string psCommand =
                    "$cands = @(); if ($env:DOTRACK_HOME) { $cands += (Join-Path $env:DOTRACK_HOME 'data\\mirror\\update-state.json') }; if ($env:LOCALAPPDATA) { $cands += (Join-Path $env:LOCALAPPDATA 'dotrack\\data\\mirror\\update-state.json') }; foreach ($p in $cands) { if (Test-Path $p) { Get-Content -Raw -Path $p; break } }";
                (res, _) = await ExecWindowsPowerShellAsync(target, context, psCommand, timeoutSeconds: 15, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                IReadOnlyList<string> argv =
                [
                    "/bin/sh",
                    "-c",
                    "for p in \"${DOTRACK_HOME:+$DOTRACK_HOME/data/mirror/update-state.json}\" \"$HOME/Library/Application Support/dotrack/data/mirror/update-state.json\" \"${XDG_DATA_HOME:-$HOME/.local/share}/dotrack/mirror/update-state.json\"; do [ -n \"$p\" ] && [ -f \"$p\" ] && { cat \"$p\"; break; }; done",
                ];
                res = await _transport.ExecAsync(target, context, argv, timeoutSeconds: 15, cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            if (res.TransportOk && !string.IsNullOrWhiteSpace(res.Stdout))
            {
                var json = res.Stdout.Trim().TrimStart('\uFEFF');
                return JsonSerializer.Deserialize<MirrorUpdateStateRecord>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web)
                {
                    PropertyNameCaseInsensitive = true,
                });
            }
        }
        catch
        {
            // Best-effort diagnostics only.
        }

        return null;
    }

    private async Task TryCleanupRemoteStageDirAsync(
        RemoteTargetDescriptor target,
        ICommandContext context,
        string os,
        string remoteStageDir,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        try
        {
            RemoteExecOutcome cleanup;
            if (string.Equals(os, "windows", StringComparison.OrdinalIgnoreCase))
            {
                var escaped = remoteStageDir.Replace("'", "''", StringComparison.Ordinal);
                var psCommand = $"if (Test-Path '{escaped}') {{ Remove-Item -Recurse -Force '{escaped}' }}";
                (cleanup, _) = await ExecWindowsPowerShellAsync(target, context, psCommand, timeoutSeconds: 20, cancellationToken)
                    .ConfigureAwait(false);
            }
            else
            {
                cleanup = await _transport.ExecAsync(target, context, ["rm", "-rf", remoteStageDir], timeoutSeconds: 20, cancellationToken: cancellationToken).ConfigureAwait(false);
            }

            if (!cleanup.TransportOk || cleanup.RemoteExitCode != 0)
            {
                warnings.Add($"Could not clean up remote temp directory '{remoteStageDir}'.");
            }
        }
        catch
        {
            warnings.Add($"Could not clean up remote temp directory '{remoteStageDir}'.");
        }
    }

    private static List<string> BuildRemoteMirrorUpdateArgv(
        RemoteUpdateRequest request,
        string targetVersion,
        string? remoteArchivePath,
        string? sha256)
    {
        var argv = new List<string> { "dotrack", "mirror", "update", "--local" };
        if (!string.IsNullOrWhiteSpace(remoteArchivePath))
        {
            argv.Add("--archive");
            argv.Add(remoteArchivePath);
            if (!string.IsNullOrWhiteSpace(sha256))
            {
                argv.Add("--sha256");
                argv.Add(sha256);
            }
        }
        else
        {
            argv.Add("--version");
            argv.Add(targetVersion);
            if (!string.IsNullOrWhiteSpace(request.Source))
            {
                argv.Add("--source");
                argv.Add(request.Source);
            }
        }

        if (request.AllowInsecureHttp)
        {
            argv.Add("--allow-insecure-http");
        }

        if (request.NoRestart)
        {
            argv.Add("--no-restart");
        }

        if (request.AllowForegroundStop)
        {
            argv.Add("--allow-foreground-stop");
        }

        if (request.Prune)
        {
            argv.Add("--prune");
        }

        if (request.Force)
        {
            argv.Add("--force");
        }

        argv.Add("--output");
        argv.Add("json");
        return argv;
    }

    private static RemoteUpdateCommandOutput ParseRemoteUpdateCommandResult(string stdout, string stderr)
    {
        var trimmed = stdout?.Trim() ?? string.Empty;
        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var root = doc.RootElement;
                var ok = TryGetBool(root, "ok") ?? false;
                return new RemoteUpdateCommandOutput(
                    Ok: ok,
                    Status: GetString(root, "status"),
                    UpdateId: GetString(root, "updateId"),
                    RestartTriggered: TryGetBool(root, "restartTriggered") ?? false,
                    HostUpgradeHint: GetString(root, "hostUpgradeHint"),
                    ErrorCode: GetString(root, "errorCode"),
                    Message: GetString(root, "message"));
            }
            catch (JsonException)
            {
                // Fall back to stderr parsing below.
            }
        }

        var errorCode = TryExtractMirrorErrorCode(stderr);
        return new RemoteUpdateCommandOutput(
            Ok: false,
            Status: null,
            UpdateId: null,
            RestartTriggered: false,
            HostUpgradeHint: null,
            ErrorCode: errorCode,
            Message: string.IsNullOrWhiteSpace(stderr) ? trimmed : stderr.Trim());
    }

    private static (string? PluginVersion, string InstallKind, MirrorPluginShadowKind ShadowKind) ParseRemotePluginList(
        string stdout,
        List<string> warnings)
    {
        var trimmed = stdout?.Trim() ?? string.Empty;
        if (trimmed.StartsWith('{') || trimmed.StartsWith('['))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var items = doc.RootElement.ValueKind == JsonValueKind.Array
                    ? doc.RootElement
                    : (TryGetProperty(doc.RootElement, "plugins", out var p) && p.ValueKind == JsonValueKind.Array ? p : default);

                if (items.ValueKind == JsonValueKind.Array)
                {
                    foreach (var entry in items.EnumerateArray())
                    {
                        if (entry.ValueKind != JsonValueKind.Object)
                        {
                            continue;
                        }

                        var id = GetString(entry, "id", "packageId", "name");
                        if (!string.Equals(id, MirrorUpdateConstants.PluginPackageId, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        var version = GetString(entry, "version");
                        var source = GetString(entry, "installKind", "source", "kind");
                        var enabled = TryGetBool(entry, "enabled");

                        var shadow = string.Equals(source, "linked", StringComparison.OrdinalIgnoreCase)
                            ? MirrorPluginShadowKind.Linked
                            : (enabled == false ? MirrorPluginShadowKind.DisabledShadow : MirrorPluginShadowKind.None);

                        var installKind = string.Equals(source, "bundled", StringComparison.OrdinalIgnoreCase)
                            ? "bundled_fixed"
                            : "installed_plugin";

                        return (NormalizeVersionOrNull(version), installKind, shadow);
                    }
                }
            }
            catch (JsonException)
            {
                // Fall back to text parsing below.
            }
        }

        // Text fallback for older hosts
        foreach (var line in trimmed.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!line.Contains(MirrorUpdateConstants.PluginPackageId, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var verMatch = Regex.Match(line, @"\b(\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?)\b");
            var version = verMatch.Success ? verMatch.Groups[1].Value : null;
            var shadow = line.Contains("[linked]", StringComparison.OrdinalIgnoreCase)
                ? MirrorPluginShadowKind.Linked
                : (line.Contains("[disabled]", StringComparison.OrdinalIgnoreCase) ? MirrorPluginShadowKind.DisabledShadow : MirrorPluginShadowKind.None);
            var installKind = line.Contains("[bundled]", StringComparison.OrdinalIgnoreCase) ? "bundled_fixed" : "installed_plugin";
            warnings.Add("Parsed plain-text 'plugin list' fallback from remote host.");
            return (version, installKind, shadow);
        }

        return (null, "unknown", MirrorPluginShadowKind.None);
    }

    private static void ParseRemoteServiceStatus(
        string stdout,
        out string os,
        out string hostingMode,
        out bool agentAlive,
        out bool serviceInstalled,
        out bool serviceRunning,
        out string? serviceName,
        out string? serviceDefinitionPath,
        out string? hostBinaryPath)
    {
        os = string.Empty;
        hostingMode = "none";
        agentAlive = false;
        serviceInstalled = false;
        serviceRunning = false;
        serviceName = null;
        serviceDefinitionPath = null;
        hostBinaryPath = null;

        var trimmed = stdout?.Trim() ?? string.Empty;
        if (!trimmed.StartsWith('{'))
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var root = doc.RootElement;
            os = GetString(root, "platform") ?? string.Empty;
            hostingMode = GetString(root, "hostingMode") ?? "none";
            agentAlive = TryGetBool(root, "agentAlive") ?? false;
            serviceInstalled = TryGetBool(root, "installed") ?? false;
            serviceRunning = TryGetBool(root, "serviceRunning") ?? false;
            serviceName = GetString(root, "serviceName");
            serviceDefinitionPath = GetString(root, "definitionPath");
            hostBinaryPath = GetString(root, "dotrackExecutable");
        }
        catch (JsonException)
        {
            // Ignore malformed status payload.
        }
    }

    private static bool? ParseDoctorHealthy(string stdout, int? exitCode)
    {
        var trimmed = stdout?.Trim() ?? string.Empty;
        if (trimmed.StartsWith('{'))
        {
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                var healthy = TryGetBool(doc.RootElement, "healthy") ?? TryGetBool(doc.RootElement, "ok");
                if (healthy.HasValue)
                {
                    return healthy.Value;
                }
            }
            catch (JsonException)
            {
                // Fall back to exit code below.
            }
        }

        return exitCode.HasValue ? exitCode.Value == 0 : null;
    }

    internal static bool ParseSupportsMirrorUpdateHelp(RemoteExecOutcome outcome)
    {
        if (!outcome.TransportOk || outcome.RemoteExitCode != 0)
        {
            return false;
        }

        var stdout = outcome.Stdout ?? string.Empty;
        return stdout.Contains("mirror update", StringComparison.OrdinalIgnoreCase) ||
               (stdout.Contains("--local", StringComparison.OrdinalIgnoreCase) &&
                stdout.Contains("--archive", StringComparison.OrdinalIgnoreCase));
    }

    internal static string? GetRemoteParentDirectory(string? path, string os)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (string.Equals(os, "windows", StringComparison.OrdinalIgnoreCase))
        {
            var trimmed = path.Trim().TrimEnd('\\', '/');
            var idx = trimmed.LastIndexOfAny(['\\', '/']);
            if (idx <= 0)
            {
                return null;
            }

            var parent = trimmed[..idx];
            return parent.Length == 2 && parent[1] == ':' ? parent + "\\" : parent;
        }
        else
        {
            var trimmed = path.Trim().TrimEnd('/');
            var idx = trimmed.LastIndexOf('/');
            if (idx < 0)
            {
                return null;
            }

            return idx == 0 ? "/" : trimmed[..idx];
        }
    }

    internal static string CombineRemotePath(string directory, string child, string os)
    {
        if (string.Equals(os, "windows", StringComparison.OrdinalIgnoreCase))
        {
            return $"{directory.TrimEnd('\\', '/')}\\{child.TrimStart('\\', '/')}";
        }

        return $"{directory.TrimEnd('/')}/{child.TrimStart('/')}";
    }

    private static (string Os, string? Arch) ParseUnameOutput(string stdout)
    {
        var parts = (stdout ?? string.Empty)
            .Trim()
            .Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return ("linux", null);
        }

        var rawOs = parts[0].ToLowerInvariant();
        var os = rawOs switch
        {
            "darwin" => "macos",
            "linux" => "linux",
            var other when other.StartsWith("mingw", StringComparison.Ordinal) || other.StartsWith("msys", StringComparison.Ordinal) || other.StartsWith("cygwin", StringComparison.Ordinal) => "windows",
            _ => rawOs,
        };
        var arch = parts.Length > 1 ? NormalizeArch(parts[1]) : null;
        return (os, arch);
    }

    private static string? NormalizeArch(string? raw)
    {
        var token = (raw ?? string.Empty).Trim().ToLowerInvariant();
        return token switch
        {
            "x86_64" or "amd64" or "x64" => "x64",
            "aarch64" or "arm64" => "arm64",
            _ => null,
        };
    }

    private static string? BuildRid(string os, string? arch)
    {
        if (string.IsNullOrWhiteSpace(arch))
        {
            return null;
        }

        return os switch
        {
            "windows" => $"win-{arch}",
            "macos" => $"osx-{arch}",
            "linux" => $"linux-{arch}",
            _ => null,
        };
    }

    private static bool ArchiveMatchesRid(string fileName, string rid)
    {
        var match = ArchiveRidRegex.Match(fileName);
        if (!match.Success)
        {
            return true; // Non-standard offline name: allow user override.
        }

        return string.Equals(match.Groups["rid"].Value, rid, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsDirectPullFallbackEligible(string? errorCode) =>
        errorCode is not null && DirectPullFallbackErrorCodes.Contains(errorCode);

    private static bool IsPolicyError(string? errorCode) =>
        string.Equals(errorCode, MirrorErrorCodes.PolicyDenied, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(errorCode, MirrorErrorCodes.PathDenied, StringComparison.OrdinalIgnoreCase);

    private static string FormatPolicyOrTransportError(string? errorCode, string? message, string action)
    {
        var detail = string.IsNullOrWhiteSpace(message) ? "unknown error" : message.Trim();
        if (string.Equals(errorCode, MirrorErrorCodes.PolicyDenied, StringComparison.OrdinalIgnoreCase))
        {
            return $"Remote execution policy denied '{action}': {detail}. Ensure the remote agent allows the required command/arguments.";
        }

        if (string.Equals(errorCode, MirrorErrorCodes.PathDenied, StringComparison.OrdinalIgnoreCase))
        {
            return $"Remote transfer policy denied '{action}': {detail}. Ensure remote agent 'allowedTransferRoots' permits the working directory and 'allowFileUpload' is true.";
        }

        return detail;
    }

    private static RemoteUpdateSummary BuildSummary(IReadOnlyList<RemoteHostUpdateResult> results)
    {
        var updated = 0;
        var skippedOffline = 0;
        var skippedUpToDate = 0;
        var updateAvailable = 0;
        var dryRun = 0;
        var failed = 0;

        foreach (var item in results)
        {
            switch (item.Status)
            {
                case "updated":
                case "scheduled":
                case "delegated":
                    updated++;
                    break;
                case "skipped_offline":
                    skippedOffline++;
                    break;
                case "skipped_up_to_date":
                case "up_to_date":
                    skippedUpToDate++;
                    break;
                case "update_available":
                    updateAvailable++;
                    break;
                case "dry_run":
                    dryRun++;
                    break;
                default:
                    failed++;
                    break;
            }
        }

        return new RemoteUpdateSummary(
            Total: results.Count,
            Updated: updated,
            SkippedOffline: skippedOffline,
            SkippedUpToDate: skippedUpToDate,
            UpdateAvailable: updateAvailable,
            DryRun: dryRun,
            Failed: failed);
    }

    private static RemoteHostUpdateResult FailedResult(
        RemoteTargetDescriptor target,
        string errorCode,
        string errorMessage,
        RemoteProbeInfo? probe = null,
        IReadOnlyList<string>? warnings = null) =>
        new()
        {
            Target = GetTargetDisplayName(target),
            AgentId = target.AgentId,
            Alias = target.Alias,
            Ok = false,
            Status = "failed",
            Rid = probe?.Rid,
            FromVersion = probe?.PluginVersion,
            FromHostVersion = probe?.HostVersion,
            InstallKind = probe?.InstallKind,
            SupportsMirrorUpdate = probe?.SupportsMirrorUpdate ?? false,
            GenerationBefore = probe?.GenerationBefore,
            ErrorCode = errorCode,
            ErrorMessage = errorMessage,
            Message = errorMessage,
            Warnings = warnings ?? [],
        };

    private static string GetTargetDisplayName(RemoteTargetDescriptor target) =>
        !string.IsNullOrWhiteSpace(target.Alias) ? target.Alias! : target.AgentId;

    private static bool IsExplicitSemVer(string? raw) =>
        !string.IsNullOrWhiteSpace(raw) &&
        !string.Equals(raw.Trim(), MirrorUpdateConstants.LatestVersionKeyword, StringComparison.OrdinalIgnoreCase) &&
        MirrorSemVer.TryParse(raw, out _);

    private static bool IsUpdateAvailable(string? current, string target)
    {
        if (string.IsNullOrWhiteSpace(current))
        {
            return true;
        }

        if (MirrorSemVer.TryParse(current, out var c) && MirrorSemVer.TryParse(target, out var t))
        {
            return t!.CompareTo(c) > 0;
        }

        return !string.Equals(current.Trim().TrimStart('v', 'V'), target.Trim().TrimStart('v', 'V'), StringComparison.OrdinalIgnoreCase);
    }

    private static bool VersionsEqual(string left, string right)
    {
        if (MirrorSemVer.TryParse(left, out var l) && MirrorSemVer.TryParse(right, out var r))
        {
            return l!.CompareTo(r) == 0;
        }

        return string.Equals(left.Trim().TrimStart('v', 'V'), right.Trim().TrimStart('v', 'V'), StringComparison.OrdinalIgnoreCase);
    }

    private static string? NormalizeVersionOrNull(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return MirrorSemVer.TryParse(raw, out var semVer)
            ? semVer!.ToCoreString()
            : raw.Trim().TrimStart('v', 'V');
    }

    private static string? ExtractFirstLine(string? text) =>
        string.IsNullOrWhiteSpace(text)
            ? null
            : text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();

    private static string? TryExtractMirrorErrorCode(string? stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr))
        {
            return null;
        }

        var match = Regex.Match(stderr, @"\[mirror:(?<code>[a-z0-9_]+)\]", RegexOptions.IgnoreCase);
        return match.Success ? match.Groups["code"].Value : null;
    }

    private static bool TryGetProperty(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? GetString(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (TryGetProperty(obj, name, out var prop) && prop.ValueKind == JsonValueKind.String)
            {
                var value = prop.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value.Trim();
                }
            }
        }

        return null;
    }

    private static bool? TryGetBool(JsonElement obj, string name)
    {
        if (!TryGetProperty(obj, name, out var prop))
        {
            return null;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null,
        };
    }

    private static void TryDeleteDirectory(string path)
    {
        if (!Directory.Exists(path))
        {
            return;
        }

        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort cleanup.
        }
        catch (UnauthorizedAccessException)
        {
            // Best-effort cleanup.
        }
    }

    [GeneratedRegex(@"^dotrack-plugin-mirror-(?<version>.+)-(?<rid>win-x64|win-arm64|linux-x64|linux-arm64|osx-arm64|osx-x64)\.(?:zip|tar\.gz|tgz)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreateArchiveRidRegex();

    private sealed record RemoteUpdateCommandOutput(
        bool Ok,
        string? Status,
        string? UpdateId,
        bool RestartTriggered,
        string? HostUpgradeHint,
        string? ErrorCode,
        string? Message);

    private sealed record LegacyTriggerResult(
        bool Ok,
        string? ErrorCode,
        string? ErrorMessage,
        string? Message);

    private sealed record PostVerifyOutcome(
        bool Ok,
        string? HostVersion,
        string? PluginVersion,
        bool? DoctorHealthy,
        string? ErrorCode,
        string? ErrorMessage);
}
