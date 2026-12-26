using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.Service;

namespace Dotrack.Plugin.Mirror.Update;

/// <summary>
/// Inspects the local <c>dotrack</c> host layout, <c>dotrack-plugin-mirror</c> installation kind,
/// <c>plugins.json</c> shadowing/linking state, and <c>defaults/config.json</c> relay URL migration needs
/// without referencing any Dotrack host internal assemblies.
/// </summary>
public sealed partial class MirrorInstallInspector
{
    private static readonly Regex VersionedBundleDirRegex = CreateVersionedBundleDirRegex();

    private readonly IServicePlatformProvider _platformProvider;
    private readonly string? _appBaseDirectoryOverride;
    private readonly string? _loadedPluginPathOverride;
    private readonly Func<string, string?> _symlinkProbe;
    private readonly string? _currentHostVersionOverride;

    /// <summary>
    /// Initializes a new instance of the <see cref="MirrorInstallInspector"/> class.
    /// </summary>
    public MirrorInstallInspector(
        IServicePlatformProvider platformProvider,
        string? appBaseDirectory = null,
        string? loadedPluginPath = null,
        Func<string, string?>? symlinkProbe = null,
        string? currentHostVersion = null)
    {
        _platformProvider = platformProvider ?? throw new ArgumentNullException(nameof(platformProvider));
        _appBaseDirectoryOverride = string.IsNullOrWhiteSpace(appBaseDirectory) ? null : Path.GetFullPath(appBaseDirectory);
        _loadedPluginPathOverride = string.IsNullOrWhiteSpace(loadedPluginPath) ? null : Path.GetFullPath(loadedPluginPath);
        _symlinkProbe = symlinkProbe ?? DefaultProbeSymlink;
        _currentHostVersionOverride = string.IsNullOrWhiteSpace(currentHostVersion) ? null : currentHostVersion.Trim();
    }

    /// <summary>
    /// Produces a read-only inspection snapshot of the current installation.
    /// </summary>
    public MirrorInstallInfo Inspect(string dataDirectory, string configDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(configDirectory);

        var warnings = new List<string>();
        var hostBinaryPath = ResolveHostBinaryPath();
        var appDirectory = ResolveAppDirectory(hostBinaryPath);
        var loadedPluginPath = _loadedPluginPathOverride ?? GetCurrentPluginAssemblyLocation();

        var bundledPluginDir = Path.Combine(appDirectory, "bundled-plugins", MirrorUpdateConstants.PluginPackageId);
        var bundledManifestPath = Path.Combine(bundledPluginDir, "dotrack-plugin.json");
        var hasBundledPayload = File.Exists(bundledManifestPath);
        var bundledPluginVersion = hasBundledPayload ? ReadPluginVersionFromManifest(bundledManifestPath) : null;

        var pluginVersion = bundledPluginVersion
            ?? TryReadAdjacentPluginVersion(loadedPluginPath)
            ?? GetCurrentPluginAssemblyVersion();

        var pluginsJsonPath = Path.Combine(dataDirectory, "plugins.json");
        var userEntry = ReadMirrorPluginEntry(pluginsJsonPath);

        if (!hasBundledPayload && !string.IsNullOrWhiteSpace(userEntry?.Version))
        {
            pluginVersion = userEntry.Version;
        }

        var (shadowKind, shadowPath, shadowVersion) = EvaluateShadowState(
            hasBundledPayload,
            bundledPluginVersion,
            userEntry,
            warnings);

        string? symlinkPath = null;
        string? versionRootDirectory = null;
        MirrorInstallKind installKind;

        if (hasBundledPayload)
        {
            if (_platformProvider.Platform != ServicePlatformKind.Windows)
            {
                symlinkPath = FindPointingSymlink(appDirectory, hostBinaryPath);
            }

            if (symlinkPath is not null)
            {
                installKind = MirrorInstallKind.BundledVersionedSymlink;
                versionRootDirectory = Path.GetDirectoryName(appDirectory);
            }
            else if (_platformProvider.Platform != ServicePlatformKind.Windows &&
                     IsVersionedBundleDirectoryName(Path.GetFileName(appDirectory)))
            {
                installKind = MirrorInstallKind.BundledVersionedSymlink;
                versionRootDirectory = Path.GetDirectoryName(appDirectory);
            }
            else
            {
                installKind = MirrorInstallKind.BundledFixed;
            }
        }
        else
        {
            installKind = MirrorInstallKind.InstalledPlugin;
        }

        if (hasBundledPayload &&
            userEntry is not null &&
            userEntry.Enabled != false &&
            shadowKind == MirrorPluginShadowKind.EnabledShadow &&
            !string.IsNullOrWhiteSpace(userEntry.Version))
        {
            pluginVersion = userEntry.Version;
        }

        var defaultsConfigPath = Path.Combine(appDirectory, "defaults", "config.json");
        var defaultsRelayUrl = File.Exists(defaultsConfigPath)
            ? ReadRelayUrlFromConfigJson(defaultsConfigPath)
            : null;
        var userConfigPath = Path.Combine(configDirectory, "config.json");
        var userRelayUrl = File.Exists(userConfigPath)
            ? ReadRelayUrlFromConfigJson(userConfigPath)
            : null;
        var relayUrlNeedsMigration = !string.IsNullOrWhiteSpace(defaultsRelayUrl) &&
                                     string.IsNullOrWhiteSpace(userRelayUrl);

        if (relayUrlNeedsMigration)
        {
            warnings.Add(
                $"Effective '{MirrorConfigurationKeys.RelayUrl}' currently comes only from '{defaultsConfigPath}' and will be persisted to user base configuration before upgrading.");
        }

        return new MirrorInstallInfo(
            InstallKind: installKind,
            HostBinaryPath: hostBinaryPath,
            AppDirectory: appDirectory,
            SymlinkPath: symlinkPath,
            VersionRootDirectory: versionRootDirectory,
            HostVersion: ResolveCurrentHostVersion(),
            PluginVersion: pluginVersion,
            LoadedPluginPath: loadedPluginPath,
            BundledPluginDirectory: hasBundledPayload ? bundledPluginDir : null,
            BundledPluginVersion: bundledPluginVersion,
            DefaultsConfigPath: File.Exists(defaultsConfigPath) ? defaultsConfigPath : null,
            DefaultsRelayUrl: defaultsRelayUrl,
            RelayUrlNeedsMigration: relayUrlNeedsMigration,
            ShadowKind: shadowKind,
            ShadowPluginPath: shadowPath,
            ShadowPluginVersion: shadowVersion,
            Warnings: warnings);
    }

    internal static bool IsVersionedBundleDirectoryName(string? directoryName) =>
        !string.IsNullOrWhiteSpace(directoryName) && VersionedBundleDirRegex.IsMatch(directoryName);

    internal static string? ReadRelayUrlFromConfigJson(string jsonPath)
    {
        try
        {
            using var stream = File.OpenRead(jsonPath);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            // Support flat key: { "mirror:relayUrl": "https://..." }
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(prop.Name, MirrorConfigurationKeys.RelayUrl, StringComparison.OrdinalIgnoreCase) &&
                    prop.Value.ValueKind == JsonValueKind.String)
                {
                    var flat = prop.Value.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(flat))
                    {
                        return flat;
                    }
                }
            }

            // Support nested object: { "mirror": { "relayUrl": "https://..." } }
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(prop.Name, "mirror", StringComparison.OrdinalIgnoreCase) &&
                    prop.Value.ValueKind == JsonValueKind.Object)
                {
                    foreach (var child in prop.Value.EnumerateObject())
                    {
                        if (string.Equals(child.Name, "relayUrl", StringComparison.OrdinalIgnoreCase) &&
                            child.Value.ValueKind == JsonValueKind.String)
                        {
                            var nested = child.Value.GetString()?.Trim();
                            if (!string.IsNullOrEmpty(nested))
                            {
                                return nested;
                            }
                        }
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }

        return null;
    }

    private string ResolveHostBinaryPath()
    {
        var exeName = _platformProvider.Platform == ServicePlatformKind.Windows ? "dotrack.exe" : "dotrack";
        if (_appBaseDirectoryOverride is not null)
        {
            return Path.Combine(_appBaseDirectoryOverride, exeName);
        }

        var current = _platformProvider.CurrentProcessPath;
        if (!string.IsNullOrWhiteSpace(current))
        {
            return Path.GetFullPath(current);
        }

        return Path.Combine(AppContext.BaseDirectory, exeName);
    }

    private string ResolveAppDirectory(string hostBinaryPath)
    {
        if (_appBaseDirectoryOverride is not null)
        {
            return _appBaseDirectoryOverride;
        }

        var dir = Path.GetDirectoryName(hostBinaryPath);
        return string.IsNullOrWhiteSpace(dir) ? Path.GetFullPath(AppContext.BaseDirectory) : Path.GetFullPath(dir);
    }

    private string? ResolveCurrentHostVersion()
    {
        if (_currentHostVersionOverride is not null)
        {
            return _currentHostVersionOverride;
        }

        var entry = Assembly.GetEntryAssembly();
        if (entry is null)
        {
            return null;
        }

        var name = entry.GetName().Name ?? string.Empty;
        if (!name.Contains("dotrack", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("testhost", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var info = entry.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return StripBuildMetadata(info) ?? entry.GetName().Version?.ToString(3);
    }

    private static string? GetCurrentPluginAssemblyLocation()
    {
        var location = typeof(MirrorPlugin).Assembly.Location;
        return string.IsNullOrWhiteSpace(location) ? null : Path.GetFullPath(location);
    }

    private static string? GetCurrentPluginAssemblyVersion()
    {
        var assembly = typeof(MirrorPlugin).Assembly;
        var info = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        return StripBuildMetadata(info) ?? assembly.GetName().Version?.ToString(3);
    }

    private static string? TryReadAdjacentPluginVersion(string? loadedPluginPath)
    {
        if (string.IsNullOrWhiteSpace(loadedPluginPath))
        {
            return null;
        }

        var dir = Path.GetDirectoryName(loadedPluginPath);
        while (!string.IsNullOrEmpty(dir))
        {
            var manifest = Path.Combine(dir, "dotrack-plugin.json");
            if (File.Exists(manifest))
            {
                return ReadPluginVersionFromManifest(manifest);
            }

            var parent = Path.GetDirectoryName(dir);
            if (parent is null || string.Equals(parent, dir, StringComparison.Ordinal))
            {
                break;
            }

            dir = parent;
        }

        return null;
    }

    private static string? ReadPluginVersionFromManifest(string manifestPath)
    {
        try
        {
            using var stream = File.OpenRead(manifestPath);
            using var doc = JsonDocument.Parse(stream);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var version = GetStringPropertyIgnoreCase(doc.RootElement, "version");
            return StripBuildMetadata(version);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static PluginRegistryEntry? ReadMirrorPluginEntry(string pluginsJsonPath)
    {
        if (!File.Exists(pluginsJsonPath))
        {
            return null;
        }

        try
        {
            using var stream = File.OpenRead(pluginsJsonPath);
            using var doc = JsonDocument.Parse(stream);
            var root = doc.RootElement;

            if (root.ValueKind == JsonValueKind.Array)
            {
                return FindPluginInArray(root);
            }

            if (root.ValueKind == JsonValueKind.Object)
            {
                foreach (var containerName in new[] { "plugins", "items", "entries" })
                {
                    if (TryGetPropertyIgnoreCase(root, containerName, out var container))
                    {
                        if (container.ValueKind == JsonValueKind.Array)
                        {
                            return FindPluginInArray(container);
                        }

                        if (container.ValueKind == JsonValueKind.Object)
                        {
                            return FindPluginInDictionary(container);
                        }
                    }
                }

                return FindPluginInDictionary(root);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }

        return null;
    }

    private static PluginRegistryEntry? FindPluginInArray(JsonElement array)
    {
        foreach (var item in array.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var id = GetStringPropertyIgnoreCase(item, "id", "packageId", "name");
            if (string.Equals(id, MirrorUpdateConstants.PluginPackageId, StringComparison.OrdinalIgnoreCase))
            {
                return ParsePluginEntry(item);
            }
        }

        return null;
    }

    private static PluginRegistryEntry? FindPluginInDictionary(JsonElement obj)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (prop.Value.ValueKind == JsonValueKind.Object &&
                string.Equals(prop.Name, MirrorUpdateConstants.PluginPackageId, StringComparison.OrdinalIgnoreCase))
            {
                return ParsePluginEntry(prop.Value);
            }
        }

        return null;
    }

    private static PluginRegistryEntry ParsePluginEntry(JsonElement item)
    {
        var installKind = GetStringPropertyIgnoreCase(item, "installKind", "source", "kind");
        var version = StripBuildMetadata(GetStringPropertyIgnoreCase(item, "version"));
        var path = GetStringPropertyIgnoreCase(item, "path", "location", "installPath", "directory");
        bool? enabled = null;
        if (TryGetPropertyIgnoreCase(item, "enabled", out var enabledProp))
        {
            if (enabledProp.ValueKind == JsonValueKind.True)
            {
                enabled = true;
            }
            else if (enabledProp.ValueKind == JsonValueKind.False)
            {
                enabled = false;
            }
        }

        return new PluginRegistryEntry(installKind, version, path, enabled);
    }

    private static (MirrorPluginShadowKind Kind, string? Path, string? Version) EvaluateShadowState(
        bool hasBundledPayload,
        string? bundledVersion,
        PluginRegistryEntry? userEntry,
        List<string> warnings)
    {
        if (userEntry is null)
        {
            return (MirrorPluginShadowKind.None, null, null);
        }

        if (string.Equals(userEntry.InstallKind, "linked", StringComparison.OrdinalIgnoreCase))
        {
            warnings.Add(
                $"Plugin '{MirrorUpdateConstants.PluginPackageId}' is locally [linked] at '{userEntry.Path ?? "(unknown)"}'. Self-update will refuse to overwrite it.");
            return (MirrorPluginShadowKind.Linked, userEntry.Path, userEntry.Version);
        }

        if (userEntry.Enabled == false)
        {
            if (hasBundledPayload)
            {
                warnings.Add(
                    $"A [disabled] user plugin entry for '{MirrorUpdateConstants.PluginPackageId}' exists in plugins.json alongside the bundled payload.");
            }

            return (MirrorPluginShadowKind.DisabledShadow, userEntry.Path, userEntry.Version);
        }

        if (hasBundledPayload)
        {
            var shadowsBundled = true;
            if (MirrorSemVer.TryParse(userEntry.Version, out var userSemVer) &&
                MirrorSemVer.TryParse(bundledVersion, out var bundledSemVer))
            {
                shadowsBundled = userSemVer!.CompareTo(bundledSemVer) >= 0;
            }

            if (shadowsBundled)
            {
                warnings.Add(
                    $"An [enabled] user plugin '{MirrorUpdateConstants.PluginPackageId}' ({userEntry.Version ?? "unknown"}) shadows the bundled payload ({bundledVersion ?? "unknown"}).");
                return (MirrorPluginShadowKind.EnabledShadow, userEntry.Path, userEntry.Version);
            }

            warnings.Add(
                $"An older [enabled] user plugin entry '{MirrorUpdateConstants.PluginPackageId}' ({userEntry.Version ?? "unknown"}) exists alongside bundled payload ({bundledVersion ?? "unknown"}).");
        }

        return (MirrorPluginShadowKind.None, userEntry.Path, userEntry.Version);
    }

    private string? FindPointingSymlink(string appDirectory, string hostBinaryPath)
    {
        var candidates = new List<string>();
        var localBinCandidate = Path.Combine(_platformProvider.UserHomeDirectory, ".local", "bin", "dotrack");
        candidates.Add(localBinCandidate);

        if (_platformProvider.ServiceEnvironmentVariables is { } env &&
            env.TryGetValue("PATH", out var pathValue) &&
            !string.IsNullOrWhiteSpace(pathValue))
        {
            foreach (var dir in pathValue.Split(':', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var candidate = Path.Combine(dir, "dotrack");
                if (!candidates.Contains(candidate, StringComparer.Ordinal))
                {
                    candidates.Add(candidate);
                }
            }
        }

        var normalizedAppDir = TrimTrailingSeparators(Path.GetFullPath(appDirectory));
        var normalizedHostBinary = Path.GetFullPath(hostBinaryPath);

        foreach (var candidate in candidates)
        {
            var target = _symlinkProbe(candidate);
            if (string.IsNullOrWhiteSpace(target))
            {
                continue;
            }

            var fullTarget = Path.IsPathRooted(target)
                ? Path.GetFullPath(target)
                : Path.GetFullPath(Path.Combine(Path.GetDirectoryName(candidate) ?? ".", target));

            var targetDir = TrimTrailingSeparators(Path.GetDirectoryName(fullTarget) ?? string.Empty);
            if (string.Equals(fullTarget, normalizedHostBinary, StringComparison.Ordinal) ||
                string.Equals(targetDir, normalizedAppDir, StringComparison.Ordinal))
            {
                return candidate;
            }
        }

        return null;
    }

    private static string? DefaultProbeSymlink(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists && info.LinkTarget is null)
            {
                return null;
            }

            if (info.LinkTarget is null)
            {
                return null;
            }

            return info.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? info.LinkTarget;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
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

    private static string? GetStringPropertyIgnoreCase(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (TryGetPropertyIgnoreCase(obj, name, out var prop) && prop.ValueKind == JsonValueKind.String)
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

    private static string? StripBuildMetadata(string? version)
    {
        if (string.IsNullOrWhiteSpace(version))
        {
            return null;
        }

        var trimmed = version.Trim();
        if (trimmed.StartsWith('v') || trimmed.StartsWith('V'))
        {
            trimmed = trimmed[1..];
        }

        var plusIndex = trimmed.IndexOf('+', StringComparison.Ordinal);
        return plusIndex >= 0 ? trimmed[..plusIndex] : trimmed;
    }

    private static string TrimTrailingSeparators(string path) =>
        path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    [GeneratedRegex(@"^dotrack-plugin-mirror-\d+\.\d+\.\d+.*-(?:osx|linux|win)-(?:x64|arm64)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreateVersionedBundleDirRegex();

    private sealed record PluginRegistryEntry(
        string? InstallKind,
        string? Version,
        string? Path,
        bool? Enabled);
}
