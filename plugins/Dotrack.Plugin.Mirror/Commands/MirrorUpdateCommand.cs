using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Update;

namespace Dotrack.Plugin.Mirror.Commands;

/// <summary>
/// Checks for available updates or performs a local self-update of <c>dotrack-plugin-mirror</c>
/// (auto-detecting <c>[bundled]</c> portable archives vs <c>[enabled]</c> standalone user plugins).
/// </summary>
[Command("update", Description = "Check for updates or self-update the local dotrack-plugin-mirror installation.")]
public sealed class MirrorUpdateCommand(
    IMirrorBundleUpdateManager bundleUpdateManager,
    MirrorInstallInspector installInspector,
    IMirrorSelfUpdater selfUpdater) : CommandBase<MirrorRootCommand>
{
    private const string CommandDisplayName = "mirror update";

    private readonly IMirrorBundleUpdateManager _bundleUpdateManager =
        bundleUpdateManager ?? throw new ArgumentNullException(nameof(bundleUpdateManager));
    private readonly MirrorInstallInspector _installInspector =
        installInspector ?? throw new ArgumentNullException(nameof(installInspector));
    private readonly IMirrorSelfUpdater _selfUpdater =
        selfUpdater ?? throw new ArgumentNullException(nameof(selfUpdater));

    [Option("--check", Description = "Check whether a newer version is available without modifying files or restarting services.")]
    public bool Check { get; set; }

    [Option("--local", Description = "Explicitly update the local host installation (default in Phase 1).")]
    public bool Local { get; set; }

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
        var mode = Check ? "check" : "local";

        try
        {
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
