using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.ControlPlane;
using Dotrack.Plugin.Mirror.Service;
using Dotrack.Plugin.Mirror.Workspace;
using Microsoft.Extensions.DependencyInjection;

namespace Dotrack.Plugin.Mirror.Commands;

/// <summary>
/// Inspects or cleans the Mirror default business workspace (<c>~/.dotrack/workspace</c>).
/// Running <c>dotrack mirror workspace</c> without a subcommand performs the same read-only check as <c>show</c>.
/// </summary>
[Command("workspace", Description = "Inspect or clean the Mirror workspace directory (~/.dotrack/workspace).")]
public sealed class MirrorWorkspaceCommand : CommandBase<MirrorRootCommand>
{
    private readonly MirrorWorkspaceResolver _workspaceResolver;
    private readonly MirrorProfileSettingsStore _profileStore;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorWorkspaceCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorWorkspaceCommand(
        MirrorWorkspaceResolver workspaceResolver,
        MirrorProfileSettingsStore profileStore)
    {
        _workspaceResolver = workspaceResolver ?? throw new ArgumentNullException(nameof(workspaceResolver));
        _profileStore = profileStore ?? throw new ArgumentNullException(nameof(profileStore));
    }

    /// <inheritdoc />
    public override Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Task.FromResult(MirrorWorkspaceCommandHelpers.ExecuteShow(
            context,
            _workspaceResolver,
            _profileStore,
            "mirror workspace"));
    }
}

/// <summary>
/// Read-only inspection subcommand (<c>dotrack mirror workspace show</c>).
/// </summary>
[Command("show", Description = "Show active workspace path, source, free disk space, sandbox setting, and cleanup candidates.")]
public sealed class MirrorWorkspaceShowCommand : CommandBase<MirrorWorkspaceCommand>
{
    private readonly MirrorWorkspaceResolver _workspaceResolver;
    private readonly MirrorProfileSettingsStore _profileStore;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorWorkspaceShowCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorWorkspaceShowCommand(
        MirrorWorkspaceResolver workspaceResolver,
        MirrorProfileSettingsStore profileStore)
    {
        _workspaceResolver = workspaceResolver ?? throw new ArgumentNullException(nameof(workspaceResolver));
        _profileStore = profileStore ?? throw new ArgumentNullException(nameof(profileStore));
    }

    /// <inheritdoc />
    public override Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Task.FromResult(MirrorWorkspaceCommandHelpers.ExecuteShow(
            context,
            _workspaceResolver,
            _profileStore,
            "mirror workspace show"));
    }
}

/// <summary>
/// Cleans stale <c>.dotrack-mirror-update-*</c> staging directories inside the workspace
/// (<c>dotrack mirror workspace clean [--dry-run]</c>).
/// </summary>
[Command("clean", Description = "Remove stale .dotrack-mirror-update-* staging directories inside the workspace.")]
public sealed class MirrorWorkspaceCleanCommand : CommandBase<MirrorWorkspaceCommand>
{
    private readonly MirrorWorkspaceResolver _workspaceResolver;
    private readonly MirrorProfileSettingsStore _profileStore;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorWorkspaceCleanCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorWorkspaceCleanCommand(
        MirrorWorkspaceResolver workspaceResolver,
        MirrorProfileSettingsStore profileStore)
    {
        _workspaceResolver = workspaceResolver ?? throw new ArgumentNullException(nameof(workspaceResolver));
        _profileStore = profileStore ?? throw new ArgumentNullException(nameof(profileStore));
    }

    [Option("--dry-run", Description = "Report matching stale update staging directories without deleting them.")]
    public bool DryRun { get; set; }

    /// <inheritdoc />
    public override Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Task.FromResult(MirrorWorkspaceCommandHelpers.ExecuteClean(
            context,
            _workspaceResolver,
            _profileStore,
            DryRun));
    }
}

internal static class MirrorWorkspaceCommandHelpers
{
    public static MirrorWorkspaceResolver ResolveEffectiveResolver(
        MirrorWorkspaceResolver? injected,
        ICommandContext context)
    {
        if (injected is not null)
        {
            return injected;
        }

        if (context.Services?.GetService(typeof(MirrorWorkspaceResolver)) is MirrorWorkspaceResolver fromDi)
        {
            return fromDi;
        }

        if (context.Services?.GetService(typeof(IServicePlatformProvider)) is IServicePlatformProvider platformProvider)
        {
            return new MirrorWorkspaceResolver(platformProvider);
        }

        return new MirrorWorkspaceResolver();
    }

    public static void EmitOverlapWarnings(
        ICommandContext context,
        MirrorWorkspaceResolver resolver,
        string workspacePath)
    {
        var warnings = resolver.DetectHostDirectoryOverlapWarnings(
            workspacePath,
            context.Paths.ConfigDirectory,
            context.Paths.DataDirectory);
        foreach (var warning in warnings)
        {
            context.Output.WriteDiagnostic($"[mirror:workspace_overlap] {warning}");
        }
    }

    public static int ExecuteShow(
        ICommandContext context,
        MirrorWorkspaceResolver injectedResolver,
        MirrorProfileSettingsStore profileStore,
        string commandName)
    {
        var resolver = ResolveEffectiveResolver(injectedResolver, context);
        var resolved = resolver.Resolve(context, cliWorkDir: null, profileStore, commandName: commandName);
        var settings = MirrorSettings.FromContext(context, profileStore);
        var exists = Directory.Exists(resolved.Path);
        var freeSpaceBytes = TryGetAvailableFreeSpaceBytes(resolved.Path);
        var overlapWarnings = resolver.DetectHostDirectoryOverlapWarnings(
            resolved.Path,
            context.Paths.ConfigDirectory,
            context.Paths.DataDirectory);
        var candidates = resolver.InspectCleanupCandidates(resolved.Path);

        foreach (var warning in overlapWarnings)
        {
            context.Output.WriteDiagnostic($"[mirror:workspace_overlap] {warning}");
        }

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                SchemaVersion = ControlPlaneSchema.CurrentVersion,
                Ok = true,
                Action = "show",
                resolved.Path,
                resolved.Source,
                Exists = exists,
                resolved.IsDefault,
                FreeSpaceBytes = freeSpaceBytes,
                settings.RestrictToWorkspace,
                OverlapWarnings = overlapWarnings,
                CleanupCandidateCount = candidates.Count,
                CleanupCandidates = candidates,
            });
            return ExitCodes.Success;
        }

        context.Output.WriteResultLine("Mirror workspace:");
        context.Output.WriteResultLine($"  Path                : {resolved.Path}");
        context.Output.WriteResultLine($"  Source              : {resolved.Source}");
        context.Output.WriteResultLine($"  Exists              : {exists.ToString().ToLowerInvariant()}");
        context.Output.WriteResultLine($"  Is Default          : {resolved.IsDefault.ToString().ToLowerInvariant()}");
        context.Output.WriteResultLine(
            $"  Free Space          : {(freeSpaceBytes.HasValue ? $"{FormatByteCount(freeSpaceBytes.Value)} ({freeSpaceBytes.Value} bytes)" : "unknown")}");
        context.Output.WriteResultLine($"  RestrictToWorkspace : {settings.RestrictToWorkspace.ToString().ToLowerInvariant()}");
        if (overlapWarnings.Count > 0)
        {
            context.Output.WriteResultLine($"  Overlap Warnings    : {overlapWarnings.Count}");
            foreach (var warning in overlapWarnings)
            {
                context.Output.WriteResultLine($"    - {warning}");
            }
        }

        context.Output.WriteResultLine($"  Stale Update Dirs   : {candidates.Count}");
        foreach (var candidate in candidates)
        {
            context.Output.WriteResultLine(
                $"    - {candidate.Name}  size={FormatByteCount(candidate.SizeBytes)} ({candidate.SizeBytes} bytes)  modified={candidate.LastWriteTimeUtc:O}");
        }

        return ExitCodes.Success;
    }

    public static int ExecuteClean(
        ICommandContext context,
        MirrorWorkspaceResolver injectedResolver,
        MirrorProfileSettingsStore profileStore,
        bool dryRun)
    {
        var resolver = ResolveEffectiveResolver(injectedResolver, context);
        var resolved = resolver.Resolve(context, cliWorkDir: null, profileStore, commandName: "mirror workspace clean");
        EmitOverlapWarnings(context, resolver, resolved.Path);

        var result = resolver.CleanStaleUpdateDirectories(resolved.Path, dryRun);
        foreach (var error in result.Errors)
        {
            context.Output.WriteError($"[mirror:workspace_clean_error] {error}");
        }

        var ok = result.Errors.Count == 0;
        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(new
            {
                SchemaVersion = ControlPlaneSchema.CurrentVersion,
                Ok = ok,
                Action = "clean",
                result.WorkspacePath,
                resolved.Source,
                result.DryRun,
                result.Candidates,
                result.DeletedCount,
                result.ReclaimedBytes,
                result.Errors,
            });
            return ok ? ExitCodes.Success : ExitCodes.RuntimeError;
        }

        if (result.Candidates.Count == 0)
        {
            context.Output.WriteResultLine($"No stale update staging directories found in '{result.WorkspacePath}'.");
            return ExitCodes.Success;
        }

        if (result.DryRun)
        {
            long candidateBytes = 0;
            context.Output.WriteResultLine($"Dry run: found {result.Candidates.Count} stale update staging director{(result.Candidates.Count == 1 ? "y" : "ies")} in '{result.WorkspacePath}':");
            foreach (var candidate in result.Candidates)
            {
                candidateBytes += candidate.SizeBytes;
                context.Output.WriteResultLine(
                    $"  - {candidate.Name}  size={FormatByteCount(candidate.SizeBytes)} ({candidate.SizeBytes} bytes)  modified={candidate.LastWriteTimeUtc:O}");
            }

            context.Output.WriteResultLine($"Would reclaim {FormatByteCount(candidateBytes)} ({candidateBytes} bytes).");
        }
        else
        {
            context.Output.WriteResultLine(
                $"Cleaned {result.DeletedCount} of {result.Candidates.Count} stale update staging director{(result.Candidates.Count == 1 ? "y" : "ies")} in '{result.WorkspacePath}', reclaiming {FormatByteCount(result.ReclaimedBytes)} ({result.ReclaimedBytes} bytes).");
        }

        return ok ? ExitCodes.Success : ExitCodes.RuntimeError;
    }

    internal static long? TryGetAvailableFreeSpaceBytes(string workspacePath)
    {
        try
        {
            var probe = Path.GetFullPath(workspacePath);
            while (!string.IsNullOrEmpty(probe) && !Directory.Exists(probe))
            {
                var parent = Path.GetDirectoryName(probe);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, probe, StringComparison.Ordinal))
                {
                    break;
                }

                probe = parent;
            }

            var root = Path.GetPathRoot(probe);
            if (string.IsNullOrEmpty(root))
            {
                return null;
            }

            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch
        {
            return null;
        }
    }

    private static string FormatByteCount(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }

        double value = bytes;
        string[] units = ["KiB", "MiB", "GiB", "TiB"];
        var unitIndex = -1;
        while (value >= 1024 && unitIndex < units.Length - 1)
        {
            value /= 1024;
            unitIndex++;
        }

        return $"{value:0.##} {units[unitIndex]}";
    }
}
