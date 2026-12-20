using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Plugin.Mirror.Shortcuts;
using Microsoft.Extensions.DependencyInjection;

namespace Dotrack.Plugin.Mirror.Commands;

/// <summary>
/// Installs, inspects, and uninstalls lightweight cross-platform <c>dm</c>/<c>dm.cmd</c> shortcut shims
/// (<c>dotrack mirror shortcut</c>).
/// </summary>
[Command("shortcut", Description = "Install, inspect, or remove the cross-platform 'dm' shortcut shim for rapid mirror commands.")]
public sealed class MirrorShortcutCommand : CommandBase<MirrorRootCommand>
{
}

/// <summary>
/// Installs the <c>dm</c>/<c>dm.cmd</c> shortcut shim (<c>dotrack mirror shortcut install</c>).
/// </summary>
[Command("install", Description = "Generate and install the cross-platform 'dm' shortcut shim.")]
public sealed class MirrorShortcutInstallCommand : CommandBase<MirrorShortcutCommand>
{
    private readonly MirrorShortcutManager _shortcutManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorShortcutInstallCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorShortcutInstallCommand(MirrorShortcutManager shortcutManager)
    {
        _shortcutManager = shortcutManager ?? throw new ArgumentNullException(nameof(shortcutManager));
    }

    [Option("--dir", Description = "Target directory where the shortcut shim will be written (defaults to dotrack bin directory).")]
    public string? TargetDirectory { get; set; }

    [Option("--name", Description = "Shortcut command name matching ^[A-Za-z0-9][A-Za-z0-9._-]{0,31}$ (default: dm).")]
    public string Name { get; set; } = MirrorShortcutManager.DefaultShortcutName;

    [Option("--dotrack-path", Description = "Optional explicit path to the dotrack executable embedded in the shim.")]
    public string? DotrackPath { get; set; }

    [Option("--force", Description = "Overwrite an existing unmanaged file at the target shortcut path.")]
    public bool Force { get; set; }

    /// <inheritdoc />
    public override Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var result = _shortcutManager.Install(TargetDirectory, Name, DotrackPath, Force);
        return Task.FromResult(MirrorShortcutCommandOutput.Emit(context, result));
    }
}

/// <summary>
/// Uninstalls the <c>dm</c>/<c>dm.cmd</c> shortcut shim (<c>dotrack mirror shortcut uninstall</c>).
/// </summary>
[Command("uninstall", Description = "Remove an installed 'dm' shortcut shim.")]
public sealed class MirrorShortcutUninstallCommand : CommandBase<MirrorShortcutCommand>
{
    private readonly MirrorShortcutManager _shortcutManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorShortcutUninstallCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorShortcutUninstallCommand(MirrorShortcutManager shortcutManager)
    {
        _shortcutManager = shortcutManager ?? throw new ArgumentNullException(nameof(shortcutManager));
    }

    [Option("--dir", Description = "Directory containing the shortcut shim (defaults to dotrack bin directory).")]
    public string? TargetDirectory { get; set; }

    [Option("--name", Description = "Shortcut command name to remove (default: dm).")]
    public string Name { get; set; } = MirrorShortcutManager.DefaultShortcutName;

    [Option("--force", Description = "Remove the file even if it does not carry the Dotrack Mirror managed header.")]
    public bool Force { get; set; }

    /// <inheritdoc />
    public override Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var result = _shortcutManager.Uninstall(TargetDirectory, Name, Force);
        return Task.FromResult(MirrorShortcutCommandOutput.Emit(context, result));
    }
}

/// <summary>
/// Displays installation status of the <c>dm</c>/<c>dm.cmd</c> shortcut shim (<c>dotrack mirror shortcut status</c>).
/// </summary>
[Command("status", Description = "Show whether the 'dm' shortcut shim is installed and managed by Dotrack Mirror.")]
public sealed class MirrorShortcutStatusCommand : CommandBase<MirrorShortcutCommand>
{
    private readonly MirrorShortcutManager _shortcutManager;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorShortcutStatusCommand"/> class for DI activation.
    /// </summary>
    [ActivatorUtilitiesConstructor]
    public MirrorShortcutStatusCommand(MirrorShortcutManager shortcutManager)
    {
        _shortcutManager = shortcutManager ?? throw new ArgumentNullException(nameof(shortcutManager));
    }

    [Option("--dir", Description = "Directory to inspect (defaults to dotrack bin directory).")]
    public string? TargetDirectory { get; set; }

    [Option("--name", Description = "Shortcut command name to inspect (default: dm).")]
    public string Name { get; set; } = MirrorShortcutManager.DefaultShortcutName;

    /// <inheritdoc />
    public override Task<int> ExecuteAsync(ICommandContext context, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(context);
        var result = _shortcutManager.GetStatus(TargetDirectory, Name);
        return Task.FromResult(MirrorShortcutCommandOutput.Emit(context, result));
    }
}

internal static class MirrorShortcutCommandOutput
{
    public static int Emit(ICommandContext context, MirrorShortcutResult result)
    {
        if (!result.Ok)
        {
            context.Output.WriteError($"[mirror:{result.ErrorCode ?? "shortcut_error"}] {result.Message}");
        }

        if (context.Format == OutputFormat.Json)
        {
            context.Output.WriteJson(result);
        }
        else if (result.Ok)
        {
            context.Output.WriteResultLine(result.Message);
            context.Output.WriteResultLine($"  Shim Path : {result.ShimPath}");
            context.Output.WriteResultLine($"  Installed : {result.Installed.ToString().ToLowerInvariant()} (managed={result.ManagedByDotrack.ToString().ToLowerInvariant()})");
            if (result.Action == "install" && result.Installed)
            {
                context.Output.WriteResultLine($"Examples: {result.Name} hostname | {result.Name} @win hostname | {result.Name} hosts");
            }
        }

        return result.Ok ? ExitCodes.Success : ExitCodes.RuntimeError;
    }
}
