using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Update;

namespace Dotrack.Plugin.Mirror.Commands;

/// <summary>
/// Checks for available updates or performs local / remote (<c>-t</c>, <c>--all</c>) updates of
/// <c>dotrack-plugin-mirror</c> (auto-detecting <c>[bundled]</c> portable archives vs <c>[enabled]</c> plugins).
/// </summary>
[Command("update", Description = "Check for updates or update local or remote dotrack-plugin-mirror hosts.")]
public sealed class MirrorUpdateCommand(
    IMirrorBundleUpdateManager bundleUpdateManager,
    MirrorInstallInspector installInspector,
    IMirrorSelfUpdater selfUpdater,
    IRemoteUpdateOrchestrator remoteUpdateOrchestrator) : CommandBase<MirrorRootCommand>
{
    private const string CommandDisplayName = "mirror update";
    private const int DefaultConcurrency = 2;
    private const int DefaultVerifyTimeoutSeconds = 45;

    private readonly IMirrorBundleUpdateManager _bundleUpdateManager =
        bundleUpdateManager ?? throw new ArgumentNullException(nameof(bundleUpdateManager));
    private readonly MirrorInstallInspector _installInspector =
        installInspector ?? throw new ArgumentNullException(nameof(installInspector));
    private readonly IMirrorSelfUpdater _selfUpdater =
        selfUpdater ?? throw new ArgumentNullException(nameof(selfUpdater));
    private readonly IRemoteUpdateOrchestrator _remoteUpdateOrchestrator =
        remoteUpdateOrchestrator ?? throw new ArgumentNullException(nameof(remoteUpdateOrchestrator));

    [Option("--check", Description = "Check whether a newer version is available without modifying files or restarting services.")]
    public bool Check { get; set; }

    [Option("--local", Description = "Explicitly update the local host installation (default when neither -t nor --all is set).")]
    public bool Local { get; set; }

    [Option("-t|--target", Description = "Remote target host alias or agentId to update.")]
    public string? Target { get; set; }

    [Option("--all", Description = "Update all paired remote hosts (optionally filtered by --tag).")]
    public bool All { get; set; }

    [Option("--tag", Description = "Filter paired hosts by tag (requires --all).")]
    public string? Tag { get; set; }

    [Option("--dry-run", Description = "Preview planned remote update actions without modifying hosts or restarting agents.")]
    public bool DryRun { get; set; }

    [Option("--concurrency", Description = "Maximum concurrent remote host updates during --all (default: 2, range: 1-8).")]
    public int? Concurrency { get; set; }

    [Option("-r|--relay", Description = "Override relay URL when resolving remote target host(s) (requires -t or --all).")]
    public string? Relay { get; set; }

    [Option("--verify-timeout", Description = "Seconds to wait for a restarted remote host to reconnect with incremented generation (default: 45, range: 1-600).")]
    public int? VerifyTimeout { get; set; }

    [Option("--version", Description = "Target SemVer version to check or install (default: latest).")]
    public string? Version { get; set; }

    [Option("--source", Description = "Update source base URL or 'github' (overrides mirror:updateBaseUrl and DOTRACK_MIRROR__UPDATEBASEURL).")]
    public string? Source { get; set; }

    [Option("--archive", Description = "Path to a local offline archive (.zip, .tar.gz, .tgz, or .nupkg).")]
    public string? Archive { get; set; }

    [Option("--sha256", Description = "Optional expected SHA-256 hex digest for verifying a local --archive.")]
    public string? Sha256 { get; set; }

    [Option("--no-restart", Description = "Swap files without restarting a running background agent service.")]
    public bool NoRestart { get; set; }

    [Option("--allow-foreground-stop", Description = "Permit stopping an unmanaged foreground agent process (no background service is started).")]
    public bool AllowForegroundStop { get; set; }

    [Option("--allow-insecure-http", Description = "Permit plain http:// update source URLs (for local testing only).")]
    public bool AllowInsecureHttp { get; set; }

    [Option("--prune", Description = "Remove older macOS versioned bundle directories beyond the latest two.")]
    public bool Prune { get; set; }

    [Option("--force", Description = "Proceed with re-installing even if the target version matches the current version.")]
    public bool Force { get; set; }

    /// <inheritdoc />
    public override async Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);

        ValidateOptions();

        var settings = MirrorSettings.FromContext(context);
        var effectiveVersion = string.IsNullOrWhiteSpace(Version)
            ? MirrorUpdateConstants.LatestVersionKeyword
            : Version.Trim();
        var effectiveSource = ResolveEffectiveSource(Source, settings.UpdateBaseUrl);
        var isRemote = !string.IsNullOrWhiteSpace(Target) || All;
        var mode = Check ? "check" : DryRun ? "dry_run" : (isRemote ? "remote" : "local");

        try
        {
            if (isRemote)
            {
                return await ExecuteRemoteUpdateAsync(context, effectiveVersion, effectiveSource, cancellationToken)
                    .ConfigureAwait(false);
            }

            if (Check)
            {
                return await ExecuteCheckAsync(context, effectiveVersion, effectiveSource, cancellationToken)
                    .ConfigureAwait(false);
            }

            return await ExecuteLocalUpdateAsync(context, effectiveVersion, effectiveSource, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            context.Output.WriteError("Update cancelled.");
            return MirrorProtocolConstants.ExitCodeCancelled;
        }
        catch (MirrorUpdateException ex)
        {
            context.Output.WriteError($"[mirror:{ex.ErrorCode}] {ex.Message}");
            if (context.Format == OutputFormat.Json)
            {
                context.Output.WriteJson(new
                {
                    schemaVersion = MirrorUpdateConstants.StateSchemaVersion,
                    ok = false,
                    mode,
                    errorCode = ex.ErrorCode,
                    message = ex.Message,
                    results = Array.Empty<object>(),
                });
            }

            return MirrorProtocolConstants.ExitCodeTransportError;
        }
    }

    private void ValidateOptions()
    {
        var hasTarget = !string.IsNullOrWhiteSpace(Target);
        var isRemote = hasTarget || All;

        if (hasTarget && All)
        {
            throw new CommandUsageException(
                "--target and --all are mutually exclusive.",
                CommandDisplayName,
                "--target");
        }

        if (Local && hasTarget)
        {
            throw new CommandUsageException(
                "--local and --target are mutually exclusive.",
                CommandDisplayName,
                "--local");
        }

        if (Local && All)
        {
            throw new CommandUsageException(
                "--local and --all are mutually exclusive.",
                CommandDisplayName,
                "--local");
        }

        if (!string.IsNullOrWhiteSpace(Tag) && !All)
        {
            throw new CommandUsageException(
                "--tag can only be used together with --all.",
                CommandDisplayName,
                "--tag");
        }

        if (DryRun)
        {
            if (Local)
            {
                throw new CommandUsageException(
                    "--dry-run cannot be combined with --local.",
                    CommandDisplayName,
                    "--dry-run");
            }

            if (Check)
            {
                throw new CommandUsageException(
                    "--dry-run cannot be combined with --check.",
                    CommandDisplayName,
                    "--dry-run");
            }

            if (!isRemote)
            {
                throw new CommandUsageException(
                    "--dry-run requires --target or --all.",
                    CommandDisplayName,
                    "--dry-run");
            }
        }

        if (!string.IsNullOrWhiteSpace(Relay))
        {
            if (Local)
            {
                throw new CommandUsageException(
                    "--relay cannot be combined with --local.",
                    CommandDisplayName,
                    "--relay");
            }

            if (!isRemote)
            {
                throw new CommandUsageException(
                    "--relay requires --target or --all.",
                    CommandDisplayName,
                    "--relay");
            }
        }

        if (Concurrency.HasValue && Concurrency.Value is < 1 or > 8)
        {
            throw new CommandUsageException(
                $"Invalid --concurrency '{Concurrency.Value}'. Expected an integer between 1 and 8.",
                CommandDisplayName,
                "--concurrency");
        }

        if (VerifyTimeout.HasValue && VerifyTimeout.Value is < 1 or > 600)
        {
            throw new CommandUsageException(
                $"Invalid --verify-timeout '{VerifyTimeout.Value}'. Expected an integer between 1 and 600 seconds.",
                CommandDisplayName,
                "--verify-timeout");
        }

        if (!string.IsNullOrWhiteSpace(Sha256) && string.IsNullOrWhiteSpace(Archive))
        {
            throw new CommandUsageException(
                "--sha256 can only be used together with --archive.",
                CommandDisplayName,
                "--sha256");
        }

        if (!string.IsNullOrWhiteSpace(Archive) && !string.IsNullOrWhiteSpace(Source))
        {
            throw new CommandUsageException(
                "--archive and --source are mutually exclusive.",
                CommandDisplayName,
                "--archive");
        }

        if (Check)
        {
            var conflicting = new List<string>();
            if (!string.IsNullOrWhiteSpace(Archive))
            {
                conflicting.Add("--archive");
            }

            if (!string.IsNullOrWhiteSpace(Sha256))
            {
                conflicting.Add("--sha256");
            }

            if (NoRestart)
            {
                conflicting.Add("--no-restart");
            }

            if (AllowForegroundStop)
            {
                conflicting.Add("--allow-foreground-stop");
            }

            if (Prune)
            {
                conflicting.Add("--prune");
            }

            if (DryRun)
            {
                conflicting.Add("--dry-run");
            }

            if (conflicting.Count > 0)
            {
                throw new CommandUsageException(
                    $"--check cannot be combined with {string.Join(", ", conflicting)}.",
                    CommandDisplayName,
                    "--check");
            }
        }
    }

    private static string? ResolveEffectiveSource(string? cliSource, string? settingsUpdateBaseUrl)
    {
        if (!string.IsNullOrWhiteSpace(cliSource))
        {
            return cliSource.Trim();
        }

        if (!string.IsNullOrWhiteSpace(settingsUpdateBaseUrl))
        {
            return settingsUpdateBaseUrl.Trim();
        }

        return null;
    }

    private async Task<int> ExecuteRemoteUpdateAsync(
        ICommandContext context,
        string version,
        string? source,
        CancellationToken cancellationToken)
    {
        var batch = await _remoteUpdateOrchestrator
            .ExecuteAsync(
                new RemoteUpdateRequest
                {
                    TargetSelector = string.IsNullOrWhiteSpace(Target) ? null : Target.Trim(),
                    RelayOverride = string.IsNullOrWhiteSpace(Relay) ? null : Relay.Trim(),
                    All = All,
                    TagFilter = string.IsNullOrWhiteSpace(Tag) ? null : Tag.Trim(),
                    Check = Check,
                    DryRun = DryRun,
                    Concurrency = Concurrency ?? DefaultConcurrency,
                    VerifyTimeoutSeconds = VerifyTimeout ?? DefaultVerifyTimeoutSeconds,
                    Version = version,
                    Source = string.IsNullOrWhiteSpace(Archive) ? source : null,
                    ArchivePath = string.IsNullOrWhiteSpace(Archive) ? null : Archive.Trim(),
                    ExpectedSha256 = string.IsNullOrWhiteSpace(Sha256) ? null : Sha256.Trim(),
                    NoRestart = NoRestart,
                    AllowForegroundStop = AllowForegroundStop,
                    AllowInsecureHttp = AllowInsecureHttp,
                    Prune = Prune,
                    Force = Force,
                },
                context,
                cancellationToken)
            .ConfigureAwait(false);

        foreach (var item in batch.Results)
        {
            foreach (var warning in item.Warnings)
            {
                context.Output.WriteError($"[warning] {item.Target}: {warning}");
            }
        }

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(batch);
        }
        else
        {
            foreach (var item in batch.Results)
            {
                var versionPart = !string.IsNullOrWhiteSpace(item.FromVersion) || !string.IsNullOrWhiteSpace(item.ToVersion)
                    ? $"{item.FromVersion ?? "(unknown)"} -> {item.ToVersion ?? "(unknown)"}"
                    : "-";
                var ridPart = string.IsNullOrWhiteSpace(item.Rid) ? "-" : item.Rid;
                var distPart = string.IsNullOrWhiteSpace(item.DistributionMode) ? "-" : item.DistributionMode;
                var line = $"[{item.Status}] {item.Target} ({ridPart}) {versionPart} dist={distPart}";

                if (item.GenerationBefore.HasValue || item.GenerationAfter.HasValue)
                {
                    var genBefore = item.GenerationBefore?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-";
                    var genAfter = item.GenerationAfter?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "-";
                    line += $" gen={genBefore}->{genAfter}";
                }

                if (item.DoctorHealthy.HasValue)
                {
                    line += $" doctor={(item.DoctorHealthy.Value ? "healthy" : "unhealthy")}";
                }

                context.Output.WriteResultLine(line);

                if (!string.IsNullOrWhiteSpace(item.HostUpgradeHint))
                {
                    context.Output.WriteResultLine($"  Hint: {item.HostUpgradeHint}");
                }

                if (!item.Ok && (!string.IsNullOrWhiteSpace(item.ErrorCode) || !string.IsNullOrWhiteSpace(item.ErrorMessage)))
                {
                    var errCode = string.IsNullOrWhiteSpace(item.ErrorCode) ? MirrorErrorCodes.UpdateFailed : item.ErrorCode;
                    context.Output.WriteResultLine($"  Error: [mirror:{errCode}] {item.ErrorMessage ?? "Update failed."}");
                }
            }

            var s = batch.Summary;
            context.Output.WriteResultLine(
                $"Summary: total={s.Total} updated={s.Updated} skipped_offline={s.SkippedOffline} skipped_up_to_date={s.SkippedUpToDate} update_available={s.UpdateAvailable} dry_run={s.DryRun} failed={s.Failed}");
        }

        return batch.Ok ? ExitCodes.Success : MirrorProtocolConstants.ExitCodeTransportError;
    }

    private async Task<int> ExecuteCheckAsync(
        ICommandContext context,
        string version,
        string? source,
        CancellationToken cancellationToken)
    {
        var install = _installInspector.Inspect(context.Paths.DataDirectory, context.Paths.ConfigDirectory);
        var checkResult = await _bundleUpdateManager
            .CheckForUpdateAsync(
                new MirrorUpdateCheckRequest
                {
                    Version = version,
                    Source = source,
                    CurrentVersion = install.PluginVersion,
                    AllowInsecureHttp = AllowInsecureHttp,
                },
                cancellationToken)
            .ConfigureAwait(false);

        var warnings = new List<string>(install.Warnings);
        if (checkResult.Warnings is { Count: > 0 })
        {
            warnings.AddRange(checkResult.Warnings);
        }

        foreach (var warning in warnings)
        {
            context.Output.WriteError($"[warning] {warning}");
        }

        var installKind = install.InstallKind.ToWireName();
        var itemStatus = checkResult.UpdateAvailable ? "update_available" : "up_to_date";

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                schemaVersion = MirrorUpdateConstants.StateSchemaVersion,
                ok = true,
                mode = "check",
                targetVersion = checkResult.LatestVersion,
                installKind,
                currentVersion = install.PluginVersion,
                updateAvailable = checkResult.UpdateAvailable,
                rid = checkResult.Rid,
                assetName = checkResult.AssetName,
                expectedSha256 = checkResult.ExpectedSha256,
                sourceKind = checkResult.SourceKind,
                resolvedSourceUrl = checkResult.ResolvedSourceUrl,
                checksumsUrl = checkResult.ChecksumsUrl,
                releaseTag = checkResult.ReleaseTag,
                relayUrlNeedsMigration = install.RelayUrlNeedsMigration,
                shadowKind = install.ShadowKind.ToString(),
                warnings,
                results = new[]
                {
                    new
                    {
                        target = "local",
                        ok = true,
                        status = itemStatus,
                        fromVersion = install.PluginVersion,
                        toVersion = checkResult.LatestVersion,
                        installKind,
                        updateAvailable = checkResult.UpdateAvailable,
                        rid = checkResult.Rid,
                        assetName = checkResult.AssetName,
                        resolvedSourceUrl = checkResult.ResolvedSourceUrl,
                    },
                },
            });
        }
        else
        {
            context.Output.WriteResultLine($"Install kind: {installKind}");
            context.Output.WriteResultLine($"Current version: {install.PluginVersion ?? "(unknown)"}");
            context.Output.WriteResultLine($"Latest version: {checkResult.LatestVersion}");
            context.Output.WriteResultLine($"Update available: {(checkResult.UpdateAvailable ? "yes" : "no")}");
            context.Output.WriteResultLine($"Asset: {checkResult.AssetName} ({checkResult.Rid})");
            context.Output.WriteResultLine($"Source: {checkResult.SourceKind} ({checkResult.ResolvedSourceUrl})");
            if (!string.IsNullOrWhiteSpace(checkResult.ExpectedSha256))
            {
                context.Output.WriteResultLine($"SHA-256: {checkResult.ExpectedSha256}");
            }
        }

        return ExitCodes.Success;
    }

    private async Task<int> ExecuteLocalUpdateAsync(
        ICommandContext context,
        string version,
        string? source,
        CancellationToken cancellationToken)
    {
        var result = await _selfUpdater
            .UpdateAsync(
                new MirrorSelfUpdateRequest
                {
                    Version = version,
                    Source = string.IsNullOrWhiteSpace(Archive) ? source : null,
                    ArchivePath = string.IsNullOrWhiteSpace(Archive) ? null : Archive.Trim(),
                    ExpectedSha256 = string.IsNullOrWhiteSpace(Sha256) ? null : Sha256.Trim(),
                    NoRestart = NoRestart,
                    AllowForegroundStop = AllowForegroundStop,
                    AllowInsecureHttp = AllowInsecureHttp,
                    Prune = Prune,
                    Force = Force,
                },
                context.Paths.DataDirectory,
                context.Paths.ConfigDirectory,
                context.ActiveProfile,
                cancellationToken)
            .ConfigureAwait(false);

        foreach (var warning in result.Warnings)
        {
            context.Output.WriteError($"[warning] {warning}");
        }

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                schemaVersion = MirrorUpdateConstants.StateSchemaVersion,
                ok = true,
                mode = "local",
                targetVersion = result.ToVersion,
                installKind = result.InstallKind,
                updateId = result.UpdateId,
                status = result.Status,
                fromVersion = result.FromVersion,
                toVersion = result.ToVersion,
                changed = result.Changed,
                scheduledDetached = result.ScheduledDetached,
                relayUrlMigrated = result.RelayUrlMigrated,
                restartTriggered = result.RestartTriggered,
                rolledBack = result.RolledBack,
                hostBinaryPath = result.HostBinaryPath,
                symlinkPath = result.SymlinkPath,
                stateFilePath = result.StateFilePath,
                logFilePath = result.LogFilePath,
                hostUpgradeHint = result.HostUpgradeHint,
                message = result.Message,
                warnings = result.Warnings,
                results = new[]
                {
                    new
                    {
                        target = "local",
                        ok = true,
                        status = result.Status,
                        fromVersion = result.FromVersion,
                        toVersion = result.ToVersion,
                        installKind = result.InstallKind,
                        changed = result.Changed,
                        scheduledDetached = result.ScheduledDetached,
                        relayUrlMigrated = result.RelayUrlMigrated,
                        restartTriggered = result.RestartTriggered,
                        rolledBack = result.RolledBack,
                        hostUpgradeHint = result.HostUpgradeHint,
                        message = result.Message,
                    },
                },
            });
        }
        else
        {
            context.Output.WriteResultLine($"Status: {result.Status}");
            context.Output.WriteResultLine($"Install kind: {result.InstallKind}");
            context.Output.WriteResultLine($"Version: {result.FromVersion ?? "(unknown)"} -> {result.ToVersion ?? "(unknown)"}");
            if (result.RelayUrlMigrated)
            {
                context.Output.WriteResultLine("Config migrated: mirror:relayUrl persisted to user base configuration.");
            }

            if (!string.IsNullOrWhiteSpace(result.Message))
            {
                context.Output.WriteResultLine(result.Message);
            }

            if (!string.IsNullOrWhiteSpace(result.LogFilePath))
            {
                context.Output.WriteResultLine($"Log: {result.LogFilePath}");
            }

            if (!string.IsNullOrWhiteSpace(result.StateFilePath))
            {
                context.Output.WriteResultLine($"State: {result.StateFilePath}");
            }

            if (!string.IsNullOrWhiteSpace(result.HostUpgradeHint))
            {
                context.Output.WriteResultLine($"Hint: {result.HostUpgradeHint}");
            }
        }

        return ExitCodes.Success;
    }
}
