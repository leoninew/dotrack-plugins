using System.Text;
using System.Text.RegularExpressions;
using Dotrack.Abstractions.Commands;
using Dotrack.Plugin.Mirror.ControlPlane;
using Dotrack.Plugin.Mirror.Service;

namespace Dotrack.Plugin.Mirror.Shortcuts;

/// <summary>
/// Result of installing, uninstalling, or inspecting the cross-platform <c>dm</c>/<c>dm.cmd</c> shortcut shim.
/// </summary>
public sealed record MirrorShortcutResult
{
    /// <summary>JSON schema version (<see cref="ControlPlaneSchema.CurrentVersion"/>).</summary>
    public int SchemaVersion { get; init; } = ControlPlaneSchema.CurrentVersion;

    /// <summary>Whether the operation completed successfully.</summary>
    public bool Ok { get; init; } = true;

    /// <summary>Action name (<c>install</c>, <c>uninstall</c>, or <c>status</c>).</summary>
    public string Action { get; init; } = string.Empty;

    /// <summary>Shortcut command name (default: <c>dm</c>).</summary>
    public string Name { get; init; } = MirrorShortcutManager.DefaultShortcutName;

    /// <summary>Host platform name (<c>windows</c>, <c>linux</c>, or <c>macos</c>).</summary>
    public string Platform { get; init; } = string.Empty;

    /// <summary>Directory containing the shortcut shim.</summary>
    public string Directory { get; init; } = string.Empty;

    /// <summary>Absolute path to the platform shortcut shim (<c>dm.cmd</c> on Windows, <c>dm</c> on Unix).</summary>
    public string ShimPath { get; init; } = string.Empty;

    /// <summary>Resolved <c>dotrack</c> executable embedded in the shim.</summary>
    public string DotrackExecutable { get; init; } = string.Empty;

    /// <summary>Whether the shim exists on disk after the operation.</summary>
    public bool Installed { get; init; }

    /// <summary>Whether the existing file was created or updated by <c>install</c>.</summary>
    public bool Written { get; init; }

    /// <summary>Whether the existing file was removed by <c>uninstall</c>.</summary>
    public bool Removed { get; init; }

    /// <summary>Whether the existing file carries the Dotrack Mirror managed header marker.</summary>
    public bool ManagedByDotrack { get; init; }

    /// <summary>Optional error code when <see cref="Ok"/> is <see langword="false"/>.</summary>
    public string? ErrorCode { get; init; }

    /// <summary>Human-readable summary message.</summary>
    public string Message { get; init; } = string.Empty;
}

/// <summary>
/// Generates, installs, inspects, and uninstalls lightweight zero-dependency cross-platform
/// <c>dm</c> (Unix POSIX <c>sh</c>, pure LF, <c>0755</c>) and <c>dm.cmd</c> (Windows, CRLF) shortcut shims.
/// </summary>
public sealed partial class MirrorShortcutManager
{
    /// <summary>Default shortcut command name.</summary>
    public const string DefaultShortcutName = "dm";

    /// <summary>Managed file marker embedded in generated shim headers.</summary>
    public const string ManagedMarker = "Managed by Dotrack Mirror shortcut (schemaVersion=1)";

    /// <summary>Regular expression restricting shortcut names to safe single filename tokens.</summary>
    public const string ShortcutNamePattern = "^[A-Za-z0-9][A-Za-z0-9._-]{0,31}$";

    /// <summary>Complete set of mirror subcommands (and aliases) forwarded directly to <c>dotrack mirror &lt;args...&gt;</c>.</summary>
    public static readonly IReadOnlyList<string> KnownSubcommands =
    [
        "up", "join", "hosts", "ls", "use", "status", "disconnect",
        "cp", "push", "pull", "exec", "x", "ping", "invite",
        "trust", "device", "relay", "auth", "alias", "run",
        "targets", "capabilities", "caps", "jobs", "setup", "init",
        "service", "shortcut", "agent", "pair",
    ];

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly IServicePlatformProvider _platformProvider;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorShortcutManager"/> class.
    /// </summary>
    public MirrorShortcutManager(IServicePlatformProvider platformProvider)
    {
        _platformProvider = platformProvider ?? throw new ArgumentNullException(nameof(platformProvider));
    }

    [GeneratedRegex(ShortcutNamePattern, RegexOptions.CultureInvariant)]
    private static partial Regex ShortcutNameRegex();

    /// <summary>
    /// Validates a shortcut command name (forbidding path separators, <c>..</c>, or shell metacharacters)
    /// or throws <see cref="CommandUsageException"/> (exit code 2).
    /// </summary>
    public static string ValidateShortcutNameOrThrow(string? rawName, string commandName = "mirror shortcut", string optionName = "--name")
    {
        var effective = string.IsNullOrWhiteSpace(rawName) ? DefaultShortcutName : rawName.Trim();
        if (effective.Contains("..", StringComparison.Ordinal) ||
            effective.IndexOfAny(['/', '\\']) >= 0 ||
            !ShortcutNameRegex().IsMatch(effective))
        {
            throw new CommandUsageException(
                $"Invalid shortcut name '{rawName}'. Expected 1-32 characters matching {ShortcutNamePattern} without path separators or '..'.",
                commandName,
                optionName);
        }

        return effective;
    }

    /// <summary>
    /// Resolves the target bin directory: explicit <c>--dir</c> &gt; directory of current <c>dotrack</c> executable
    /// (when not running under <c>dotnet</c>/<c>testhost</c>) &gt; platform user bin directory.
    /// </summary>
    public string ResolveTargetDirectory(string? explicitDirectory)
    {
        if (!string.IsNullOrWhiteSpace(explicitDirectory))
        {
            return Path.GetFullPath(explicitDirectory.Trim());
        }

        var current = _platformProvider.CurrentProcessPath;
        if (!string.IsNullOrWhiteSpace(current))
        {
            var fileNameNoExt = Path.GetFileNameWithoutExtension(current);
            if (!string.Equals(fileNameNoExt, "dotnet", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(fileNameNoExt, "testhost", StringComparison.OrdinalIgnoreCase))
            {
                var dir = Path.GetDirectoryName(current);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    return Path.GetFullPath(dir);
                }
            }
        }

        if (_platformProvider.Platform == ServicePlatformKind.Windows)
        {
            if (!string.IsNullOrWhiteSpace(_platformProvider.LocalAppDataDirectory))
            {
                return Path.GetFullPath(Path.Combine(_platformProvider.LocalAppDataDirectory!, "Programs", "Dotrack", "bin"));
            }

            return Path.GetFullPath(Path.Combine(_platformProvider.UserHomeDirectory, ".local", "bin"));
        }

        return Path.GetFullPath(Path.Combine(_platformProvider.UserHomeDirectory, ".local", "bin"));
    }

    /// <summary>
    /// Resolves the <c>dotrack</c> executable path embedded inside generated shortcut shims.
    /// </summary>
    public string ResolveDotrackExecutable(string? explicitOverride = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitOverride))
        {
            return explicitOverride.Trim();
        }

        var current = _platformProvider.CurrentProcessPath;
        if (!string.IsNullOrWhiteSpace(current))
        {
            var fileNameNoExt = Path.GetFileNameWithoutExtension(current);
            if (!string.Equals(fileNameNoExt, "dotnet", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(fileNameNoExt, "testhost", StringComparison.OrdinalIgnoreCase))
            {
                return current;
            }
        }

        return _platformProvider.Platform == ServicePlatformKind.Windows ? "dotrack.exe" : "dotrack";
    }

    /// <summary>
    /// Resolves the safe absolute shim file path inside <paramref name="targetDirectory"/>, enforcing strict directory containment.
    /// </summary>
    public string ResolveShimPath(string targetDirectory, string validatedName)
    {
        var fullDir = Path.GetFullPath(targetDirectory);
        var fileName = _platformProvider.Platform == ServicePlatformKind.Windows
            ? $"{validatedName}.cmd"
            : validatedName;
        var fullShim = Path.GetFullPath(Path.Combine(fullDir, fileName));

        var prefix = fullDir.EndsWith(Path.DirectorySeparatorChar)
            ? fullDir
            : fullDir + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!fullShim.StartsWith(prefix, comparison))
        {
            throw new CommandUsageException($"Resolved shortcut path '{fullShim}' escapes target directory '{fullDir}'.");
        }

        return fullShim;
    }

    /// <summary>
    /// Renders the Windows <c>.cmd</c> shortcut shim (CRLF line endings).
    /// </summary>
    public static string RenderWindowsCmdShim(string dotrackExecutable)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dotrackExecutable);
        var escapedExe = dotrackExecutable.Replace("\"", "\"\"", StringComparison.Ordinal);
        var subcommands = string.Join(' ', KnownSubcommands);

        var sb = new StringBuilder();
        sb.Append("@echo off\r\n");
        sb.Append($"rem {ManagedMarker}\r\n");
        sb.Append("setlocal EnableExtensions\r\n");
        sb.Append($"set \"DOTRACK_BIN={escapedExe}\"\r\n");
        sb.Append("if \"%~1\"==\"\" goto :show_help\r\n");
        sb.Append("if /I \"%~1\"==\"-h\" goto :show_help\r\n");
        sb.Append("if /I \"%~1\"==\"--help\" goto :show_help\r\n");
        sb.Append($"for %%S in ({subcommands}) do (\r\n");
        sb.Append("  if /I \"%~1\"==\"%%S\" goto :subcmd\r\n");
        sb.Append(")\r\n");
        sb.Append("set \"FIRST=%~1\"\r\n");
        sb.Append("if \"%FIRST:~0,1%\"==\"@\" (\r\n");
        sb.Append("  if not \"%FIRST:~1%\"==\"\" goto :at_target\r\n");
        sb.Append(")\r\n");
        sb.Append("\"%DOTRACK_BIN%\" mirror exec -- %*\r\n");
        sb.Append("exit /b %ERRORLEVEL%\r\n");
        sb.Append("\r\n");
        sb.Append(":show_help\r\n");
        sb.Append("\"%DOTRACK_BIN%\" mirror --help\r\n");
        sb.Append("exit /b %ERRORLEVEL%\r\n");
        sb.Append("\r\n");
        sb.Append(":subcmd\r\n");
        sb.Append("\"%DOTRACK_BIN%\" mirror %*\r\n");
        sb.Append("exit /b %ERRORLEVEL%\r\n");
        sb.Append("\r\n");
        sb.Append(":at_target\r\n");
        sb.Append("set \"TARGET=%FIRST:~1%\"\r\n");
        sb.Append("set \"REST=\"\r\n");
        sb.Append("shift\r\n");
        sb.Append(":collect_rest\r\n");
        sb.Append("if \"%~1\"==\"\" goto :run_at_target\r\n");
        sb.Append("if defined REST (\r\n");
        sb.Append("  set \"REST=%REST% %1\"\r\n");
        sb.Append(") else (\r\n");
        sb.Append("  set \"REST=%1\"\r\n");
        sb.Append(")\r\n");
        sb.Append("shift\r\n");
        sb.Append("goto :collect_rest\r\n");
        sb.Append(":run_at_target\r\n");
        sb.Append("if defined REST (\r\n");
        sb.Append("  \"%DOTRACK_BIN%\" mirror exec -t \"%TARGET%\" -- %REST%\r\n");
        sb.Append(") else (\r\n");
        sb.Append("  \"%DOTRACK_BIN%\" mirror exec -t \"%TARGET%\"\r\n");
        sb.Append(")\r\n");
        sb.Append("exit /b %ERRORLEVEL%\r\n");
        return sb.ToString();
    }

    /// <summary>
    /// Renders the Unix POSIX <c>sh</c> shortcut shim (pure LF line endings).
    /// </summary>
    public static string RenderPosixShShim(string dotrackExecutable)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dotrackExecutable);
        var singleQuotedExe = "'" + dotrackExecutable.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        var subcommandsPattern = string.Join('|', KnownSubcommands);

        var sb = new StringBuilder();
        sb.Append("#!/bin/sh\n");
        sb.Append($"# {ManagedMarker}\n");
        sb.Append("set -eu\n");
        sb.Append($"DOTRACK_BIN={singleQuotedExe}\n");
        sb.Append("if [ \"$#\" -eq 0 ] || [ \"$1\" = \"-h\" ] || [ \"$1\" = \"--help\" ]; then\n");
        sb.Append("  exec \"$DOTRACK_BIN\" mirror --help\n");
        sb.Append("fi\n");
        sb.Append("first=\"$1\"\n");
        sb.Append("case \"$first\" in\n");
        sb.Append($"  {subcommandsPattern})\n");
        sb.Append("    exec \"$DOTRACK_BIN\" mirror \"$@\"\n");
        sb.Append("    ;;\n");
        sb.Append("  @?*)\n");
        sb.Append("    target=\"${first#@}\"\n");
        sb.Append("    shift\n");
        sb.Append("    if [ \"$#\" -eq 0 ]; then\n");
        sb.Append("      exec \"$DOTRACK_BIN\" mirror exec -t \"$target\"\n");
        sb.Append("    else\n");
        sb.Append("      exec \"$DOTRACK_BIN\" mirror exec -t \"$target\" -- \"$@\"\n");
        sb.Append("    fi\n");
        sb.Append("    ;;\n");
        sb.Append("  *)\n");
        sb.Append("    exec \"$DOTRACK_BIN\" mirror exec -- \"$@\"\n");
        sb.Append("    ;;\n");
        sb.Append("esac\n");
        return sb.ToString();
    }

    /// <summary>
    /// Installs the cross-platform shortcut shim (<c>dm.cmd</c> on Windows, <c>dm</c> with <c>0755</c> on Unix).
    /// </summary>
    public MirrorShortcutResult Install(
        string? explicitDirectory = null,
        string? rawName = null,
        string? dotrackExecutableOverride = null,
        bool force = false)
    {
        var name = ValidateShortcutNameOrThrow(rawName, "mirror shortcut install", "--name");
        var dir = ResolveTargetDirectory(explicitDirectory);
        var shimPath = ResolveShimPath(dir, name);
        var dotrackExe = ResolveDotrackExecutable(dotrackExecutableOverride);
        var platformName = GetPlatformName(_platformProvider.Platform);

        if (File.Exists(shimPath))
        {
            var isManaged = IsManagedShimFile(shimPath);
            if (!force && !isManaged)
            {
                return new MirrorShortcutResult
                {
                    SchemaVersion = ControlPlaneSchema.CurrentVersion,
                    Ok = false,
                    Action = "install",
                    Name = name,
                    Platform = platformName,
                    Directory = dir,
                    ShimPath = shimPath,
                    DotrackExecutable = dotrackExe,
                    Installed = true,
                    Written = false,
                    ManagedByDotrack = false,
                    ErrorCode = "shortcut_exists",
                    Message = $"File '{shimPath}' already exists and is not managed by Dotrack Mirror. Pass --force to overwrite.",
                };
            }
        }

        Directory.CreateDirectory(dir);
        var content = _platformProvider.Platform == ServicePlatformKind.Windows
            ? RenderWindowsCmdShim(dotrackExe)
            : RenderPosixShShim(dotrackExe);

        WriteAtomic(shimPath, content);

        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(
                    shimPath,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                    UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                    UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }
            catch
            {
                // Ignore on filesystems without POSIX mode support.
            }
        }

        return new MirrorShortcutResult
        {
            SchemaVersion = ControlPlaneSchema.CurrentVersion,
            Ok = true,
            Action = "install",
            Name = name,
            Platform = platformName,
            Directory = dir,
            ShimPath = shimPath,
            DotrackExecutable = dotrackExe,
            Installed = true,
            Written = true,
            ManagedByDotrack = true,
            Message = $"Installed shortcut '{name}' at '{shimPath}'.",
        };
    }

    /// <summary>
    /// Removes the installed shortcut shim from the target directory.
    /// </summary>
    public MirrorShortcutResult Uninstall(
        string? explicitDirectory = null,
        string? rawName = null,
        bool force = false)
    {
        var name = ValidateShortcutNameOrThrow(rawName, "mirror shortcut uninstall", "--name");
        var dir = ResolveTargetDirectory(explicitDirectory);
        var shimPath = ResolveShimPath(dir, name);
        var dotrackExe = ResolveDotrackExecutable();
        var platformName = GetPlatformName(_platformProvider.Platform);

        if (!File.Exists(shimPath))
        {
            return new MirrorShortcutResult
            {
                SchemaVersion = ControlPlaneSchema.CurrentVersion,
                Ok = true,
                Action = "uninstall",
                Name = name,
                Platform = platformName,
                Directory = dir,
                ShimPath = shimPath,
                DotrackExecutable = dotrackExe,
                Installed = false,
                Removed = false,
                ManagedByDotrack = false,
                Message = $"Shortcut '{name}' was not found at '{shimPath}'.",
            };
        }

        var isManaged = IsManagedShimFile(shimPath);
        if (!force && !isManaged)
        {
            return new MirrorShortcutResult
            {
                SchemaVersion = ControlPlaneSchema.CurrentVersion,
                Ok = false,
                Action = "uninstall",
                Name = name,
                Platform = platformName,
                Directory = dir,
                ShimPath = shimPath,
                DotrackExecutable = dotrackExe,
                Installed = true,
                Removed = false,
                ManagedByDotrack = false,
                ErrorCode = "shortcut_unmanaged",
                Message = $"Refusing to delete unmanaged file '{shimPath}'. Pass --force to remove it.",
            };
        }

        File.Delete(shimPath);
        return new MirrorShortcutResult
        {
            SchemaVersion = ControlPlaneSchema.CurrentVersion,
            Ok = true,
            Action = "uninstall",
            Name = name,
            Platform = platformName,
            Directory = dir,
            ShimPath = shimPath,
            DotrackExecutable = dotrackExe,
            Installed = false,
            Removed = true,
            ManagedByDotrack = isManaged,
            Message = $"Removed shortcut '{name}' from '{shimPath}'.",
        };
    }

    /// <summary>
    /// Inspects whether the shortcut shim is installed and managed by Dotrack Mirror.
    /// </summary>
    public MirrorShortcutResult GetStatus(
        string? explicitDirectory = null,
        string? rawName = null)
    {
        var name = ValidateShortcutNameOrThrow(rawName, "mirror shortcut status", "--name");
        var dir = ResolveTargetDirectory(explicitDirectory);
        var shimPath = ResolveShimPath(dir, name);
        var dotrackExe = ResolveDotrackExecutable();
        var platformName = GetPlatformName(_platformProvider.Platform);
        var exists = File.Exists(shimPath);
        var managed = exists && IsManagedShimFile(shimPath);

        return new MirrorShortcutResult
        {
            SchemaVersion = ControlPlaneSchema.CurrentVersion,
            Ok = true,
            Action = "status",
            Name = name,
            Platform = platformName,
            Directory = dir,
            ShimPath = shimPath,
            DotrackExecutable = dotrackExe,
            Installed = exists,
            ManagedByDotrack = managed,
            Message = exists
                ? $"Shortcut '{name}' is installed at '{shimPath}'."
                : $"Shortcut '{name}' is not installed in '{dir}'.",
        };
    }

    private static bool IsManagedShimFile(string path)
    {
        try
        {
            var text = File.ReadAllText(path, Utf8NoBom);
            return text.Contains(ManagedMarker, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static void WriteAtomic(string path, string content)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            File.WriteAllText(tmp, content, Utf8NoBom);
            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp))
            {
                try
                {
                    File.Delete(tmp);
                }
                catch
                {
                    // Best-effort temp cleanup.
                }
            }
        }
    }

    private static string GetPlatformName(ServicePlatformKind platform) => platform switch
    {
        ServicePlatformKind.Windows => "windows",
        ServicePlatformKind.MacOS => "macos",
        _ => "linux",
    };
}
