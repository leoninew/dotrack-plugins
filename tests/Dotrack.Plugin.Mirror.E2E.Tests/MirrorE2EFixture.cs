using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Dotrack.Abstractions.Commands;
using Xunit;

namespace Dotrack.Plugin.Mirror.E2E.Tests;

/// <summary>
/// Shared xUnit collection ensuring the real Go <c>mirror-relay</c> binary and dual-target
/// <c>Dotrack.Plugin.Mirror</c> package are built once per test target framework without pack contention.
/// </summary>
[CollectionDefinition("MirrorE2E")]
public sealed class MirrorE2ECollection : ICollectionFixture<MirrorE2EFixture>
{
}

/// <summary>
/// Shared class fixture that builds the real Go <c>dotrack-plugin-mirror-relay</c> binary, packs dual-target
/// <c>dotrack-plugin-mirror.&lt;ver&gt;.nupkg</c>, and resolves the real <c>Dotrack.Host</c> binary matching the active TFM.
/// </summary>
public sealed class MirrorE2EFixture : IAsyncLifetime
{
    private readonly string _workspaceRoot = Path.Combine(
        Path.GetTempPath(),
        $"dotrack-mirror-e2e-{Guid.NewGuid():N}");

    private string? _templateInstalledHome;

    public string RepoRoot { get; private set; } = string.Empty;

    public string RelayBinaryPath { get; private set; } = string.Empty;

    public string PluginNupkgPath { get; private set; } = string.Empty;

    public string DotrackHostDllPath { get; private set; } = string.Empty;

    public string? PortableBinaryPath { get; private set; }

    public bool IsPortableMode => !string.IsNullOrEmpty(PortableBinaryPath);

    public string PythonExecutable { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_workspaceRoot);

        RepoRoot = FindRepoRoot();
        PythonExecutable = ResolvePythonExecutable();

        var portableEnv = Environment.GetEnvironmentVariable("DOTRACK_E2E_PORTABLE_BIN");
        if (!string.IsNullOrWhiteSpace(portableEnv))
        {
            var resolved = Path.GetFullPath(portableEnv.Trim());
            if (!File.Exists(resolved))
            {
                throw new FileNotFoundException(
                    $"DOTRACK_E2E_PORTABLE_BIN points to a non-existent file: '{resolved}'.",
                    resolved);
            }

            PortableBinaryPath = resolved;
            var portableNupkgEnv = Environment.GetEnvironmentVariable("DOTRACK_E2E_PORTABLE_NUPKG");
            if (!string.IsNullOrWhiteSpace(portableNupkgEnv))
            {
                var resolvedNupkg = Path.GetFullPath(portableNupkgEnv.Trim());
                if (!File.Exists(resolvedNupkg))
                {
                    throw new FileNotFoundException(
                        $"DOTRACK_E2E_PORTABLE_NUPKG points to a non-existent file: '{resolvedNupkg}'.",
                        resolvedNupkg);
                }

                PluginNupkgPath = resolvedNupkg;
            }

            RelayBinaryPath = await BuildGoRelayBinaryAsync(RepoRoot, _workspaceRoot).ConfigureAwait(false);
            return;
        }

        DotrackHostDllPath = await ResolveDotrackHostDllAsync(RepoRoot, _workspaceRoot).ConfigureAwait(false);
        RelayBinaryPath = await BuildGoRelayBinaryAsync(RepoRoot, _workspaceRoot).ConfigureAwait(false);
        PluginNupkgPath = await ResolveOrPackMirrorPluginAsync(RepoRoot, _workspaceRoot).ConfigureAwait(false);
        _templateInstalledHome = await CreateFreshInstalledHomeCoreAsync(
            Path.Combine(_workspaceRoot, "template-installed-home")).ConfigureAwait(false);
    }

    public Task DisposeAsync()
    {
        if (Directory.Exists(_workspaceRoot))
        {
            try
            {
                Directory.Delete(_workspaceRoot, recursive: true);
            }
            catch
            {
                // Best-effort cleanup of temp workspace.
            }
        }

        return Task.CompletedTask;
    }

    public async Task<string> CreateIsolatedInstalledHomeAsync(bool freshInstall = false)
    {
        var home = Path.Combine(_workspaceRoot, $"home-{Guid.NewGuid():N}");
        Directory.CreateDirectory(home);

        if (IsPortableMode && string.IsNullOrEmpty(PluginNupkgPath))
        {
            // Portable bundles auto-discover bundled-plugins/ next to the executable.
            return home;
        }

        if (!freshInstall && !string.IsNullOrEmpty(_templateInstalledHome) && Directory.Exists(_templateInstalledHome))
        {
            CloneTemplateInstalledHome(_templateInstalledHome, home);
            return home;
        }

        return await CreateFreshInstalledHomeCoreAsync(home).ConfigureAwait(false);
    }

    private async Task<string> CreateFreshInstalledHomeCoreAsync(string home)
    {
        Directory.CreateDirectory(home);
        var install = await RunDotrackAsync(
            home,
            ["plugin", "install", PluginNupkgPath, "--output", "json"]).ConfigureAwait(false);

        Assert.True(
            install.ExitCode == ExitCodes.Success,
            $"Failed to install Dotrack.Plugin.Mirror into isolated DOTRACK_HOME:\nSTDOUT:\n{install.Stdout}\nSTDERR:\n{install.Stderr}");

        return home;
    }

    private static void CloneTemplateInstalledHome(string templateHome, string targetHome)
    {
        CopyDirectoryRecursive(templateHome, targetHome);

        var registryPath = Path.Combine(targetHome, "data", "plugins.json");
        if (!File.Exists(registryPath))
        {
            return;
        }

        var root = JsonNode.Parse(File.ReadAllText(registryPath, Encoding.UTF8));
        if (root?["plugins"] is JsonArray plugins)
        {
            var templatePrefix = Path.GetFullPath(templateHome);
            var targetPrefix = Path.GetFullPath(targetHome);
            foreach (var item in plugins)
            {
                if (item?["installPath"]?.GetValue<string>() is { Length: > 0 } installPath &&
                    installPath.StartsWith(templatePrefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                {
                    item["installPath"] = targetPrefix + installPath[templatePrefix.Length..];
                }
            }

            File.WriteAllText(
                registryPath,
                root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n",
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        }
    }

    private static void CopyDirectoryRecursive(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (var file in Directory.EnumerateFiles(sourceDir))
        {
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var subDir in Directory.EnumerateDirectories(sourceDir))
        {
            CopyDirectoryRecursive(subDir, Path.Combine(destDir, Path.GetFileName(subDir)));
        }
    }

    public async Task<SubprocessResult> RunDotrackAsync(
        string dotrackHome,
        IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string?>? extraEnv = null,
        byte[]? stdinBytes = null,
        TimeSpan? timeout = null)
    {
        var psi = CreateDotrackStartInfo(dotrackHome, args, extraEnv, redirectStdin: stdinBytes is not null);

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to launch Dotrack.Host subprocess.");

        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(45));

        var stdoutTask = ReadAllBytesAsync(process.StandardOutput.BaseStream, cts.Token);
        var stderrTask = ReadAllBytesAsync(process.StandardError.BaseStream, cts.Token);

        if (stdinBytes is not null)
        {
            if (stdinBytes.Length > 0)
            {
                await process.StandardInput.BaseStream.WriteAsync(stdinBytes, cts.Token).ConfigureAwait(false);
                await process.StandardInput.BaseStream.FlushAsync(cts.Token).ConfigureAwait(false);
            }

            process.StandardInput.Close();
        }

        try
        {
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            TryKillTree(process);
            throw new TimeoutException(
                $"Dotrack subprocess timed out running: dotrack {string.Join(' ', args)}",
                ex);
        }

        var stdoutBytes = await stdoutTask.ConfigureAwait(false);
        var stderrBytes = await stderrTask.ConfigureAwait(false);

        return new SubprocessResult(
            process.ExitCode,
            Encoding.UTF8.GetString(stdoutBytes),
            Encoding.UTF8.GetString(stderrBytes),
            stdoutBytes,
            stderrBytes);
    }

    public ManagedProcess StartDotrackBackground(
        string dotrackHome,
        IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string?>? extraEnv = null)
    {
        var psi = CreateDotrackStartInfo(dotrackHome, args, extraEnv, redirectStdin: false);
        return ManagedProcess.Start(psi);
    }

    public async Task<SubprocessResult> RunRelayCliAsync(
        IReadOnlyList<string> args,
        TimeSpan? timeout = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = RelayBinaryPath,
            WorkingDirectory = RepoRoot,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException("Failed to launch mirror-relay CLI subprocess.");

        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(15));
        var stdoutTask = ReadAllBytesAsync(process.StandardOutput.BaseStream, cts.Token);
        var stderrTask = ReadAllBytesAsync(process.StandardError.BaseStream, cts.Token);

        try
        {
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            TryKillTree(process);
            throw new TimeoutException(
                $"mirror-relay CLI timed out running: mirror-relay {string.Join(' ', args)}",
                ex);
        }

        var stdoutBytes = await stdoutTask.ConfigureAwait(false);
        var stderrBytes = await stderrTask.ConfigureAwait(false);

        return new SubprocessResult(
            process.ExitCode,
            Encoding.UTF8.GetString(stdoutBytes),
            Encoding.UTF8.GetString(stderrBytes),
            stdoutBytes,
            stderrBytes);
    }

    public async Task<RunningRelayProcess> StartRelayAsync(
        string listenAddr,
        string agentsFile,
        string? apiToken = null,
        bool autoRegister = true,
        IReadOnlyList<string>? extraArgs = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = RelayBinaryPath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        psi.ArgumentList.Add("serve");
        psi.ArgumentList.Add("--listen");
        psi.ArgumentList.Add(listenAddr);
        psi.ArgumentList.Add("--agents-file");
        psi.ArgumentList.Add(agentsFile);
        psi.ArgumentList.Add("--allow-insecure-http");
        psi.ArgumentList.Add(autoRegister ? "--auto-register=true" : "--auto-register=false");

        if (!string.IsNullOrEmpty(apiToken))
        {
            psi.ArgumentList.Add("--api-token");
            psi.ArgumentList.Add(apiToken);
        }

        if (extraArgs is not null)
        {
            foreach (var arg in extraArgs)
            {
                psi.ArgumentList.Add(arg);
            }
        }

        var managed = ManagedProcess.Start(psi);
        try
        {
            var listenLine = await managed.WaitForStderrMatchAsync(
                static line => line.Contains("dotrack-plugin-mirror-relay listening", StringComparison.Ordinal) &&
                               line.Contains("addr=", StringComparison.Ordinal),
                TimeSpan.FromSeconds(15)).ConfigureAwait(false);

            var match = Regex.Match(listenLine, @"addr=([^\s]+)");
            if (!match.Success)
            {
                throw new InvalidOperationException($"Could not parse listening address from relay stderr: {listenLine}");
            }

            var actualAddr = match.Groups[1].Value.Trim('"');
            return new RunningRelayProcess(managed, $"http://{actualAddr}", actualAddr);
        }
        catch
        {
            await managed.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public static int ReserveFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public string CreateTempDirectory(string prefix)
    {
        var dir = Path.Combine(_workspaceRoot, $"{prefix}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static string ExtractJoinToken(string text)
    {
        var match = Regex.Match(text, @"dmj1_[A-Za-z0-9_-]+");
        if (!match.Success)
        {
            throw new InvalidOperationException($"Could not extract dmj1_ join token from: '{text}'");
        }

        return match.Value;
    }

    /// <summary>
    /// Issues a fresh <c>dmj1_...</c> join token from an already-running local agent (smart reuse via <c>mirror up</c>)
    /// and pairs <paramref name="clientHome"/> using <c>mirror join</c>.
    /// </summary>
    public async Task<JsonDocument> IssueAndJoinAsync(
        string agentHome,
        string clientHome,
        string agentId,
        string? label = null,
        string? alias = null,
        bool noE2ee = false,
        bool forcePair = false,
        bool skipProbe = false)
    {
        // Wait briefly for runtime-state.json to report connected so `mirror up` smart-reuses cleanly.
        var statePath = Path.Combine(agentHome, "data", "mirror", "runtime-state.json");
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (File.Exists(statePath))
            {
                try
                {
                    var text = await File.ReadAllTextAsync(statePath).ConfigureAwait(false);
                    if (text.Contains("\"connected\"", StringComparison.Ordinal))
                    {
                        break;
                    }
                }
                catch (IOException)
                {
                    // Retry on concurrent atomic write.
                }
            }

            await Task.Delay(100).ConfigureAwait(false);
        }

        var upRes = await RunDotrackAsync(
            agentHome,
            ["mirror", "up", "-a", agentId, "--output", "json"]).ConfigureAwait(false);
        if (upRes.ExitCode != ExitCodes.Success)
        {
            throw new InvalidOperationException(
                $"Smart mirror up failed for '{agentId}' (exit {upRes.ExitCode}):\nSTDOUT:\n{upRes.Stdout}\nSTDERR:\n{upRes.Stderr}");
        }

        string joinToken;
        using (var upDoc = JsonDocument.Parse(upRes.Stdout))
        {
            joinToken = upDoc.RootElement.GetProperty("joinToken").GetString()
                ?? throw new InvalidOperationException($"mirror up did not emit joinToken:\n{upRes.Stdout}");
        }

        return await JoinWithTokenAsync(clientHome, joinToken, label, alias, noE2ee, forcePair, skipProbe).ConfigureAwait(false);
    }

    public async Task<JsonDocument> JoinWithTokenAsync(
        string clientHome,
        string joinToken,
        string? label = null,
        string? alias = null,
        bool noE2ee = false,
        bool forcePair = false,
        bool skipProbe = false)
    {
        var args = new List<string>
        {
            "mirror", "join", joinToken,
            "--allow-cleartext-fallback",
            "--timeout", "30",
            "--output", "json",
        };
        if (!string.IsNullOrWhiteSpace(label))
        {
            args.Add("--label");
            args.Add(label);
        }

        if (!string.IsNullOrWhiteSpace(alias))
        {
            args.Add("--as");
            args.Add(alias);
        }

        if (noE2ee)
        {
            args.Add("--no-e2ee");
        }

        if (forcePair)
        {
            args.Add("--force-pair");
        }

        if (skipProbe)
        {
            args.Add("--skip-probe");
        }

        var joinRes = await RunDotrackAsync(clientHome, args).ConfigureAwait(false);
        if (joinRes.ExitCode != ExitCodes.Success)
        {
            throw new InvalidOperationException(
                $"mirror join failed (exit {joinRes.ExitCode}):\nSTDOUT:\n{joinRes.Stdout}\nSTDERR:\n{joinRes.Stderr}");
        }

        return JsonDocument.Parse(joinRes.Stdout);
    }

    private ProcessStartInfo CreateDotrackStartInfo(
        string dotrackHome,
        IReadOnlyList<string> args,
        IReadOnlyDictionary<string, string?>? extraEnv,
        bool redirectStdin)
    {
        var psi = new ProcessStartInfo
        {
            FileName = IsPortableMode ? PortableBinaryPath! : "dotnet",
            WorkingDirectory = RepoRoot,
            UseShellExecute = false,
            RedirectStandardInput = redirectStdin,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        if (!IsPortableMode)
        {
            psi.ArgumentList.Add(DotrackHostDllPath);
        }

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        psi.Environment["DOTRACK_HOME"] = dotrackHome;
        if (IsPortableMode)
        {
            psi.Environment["DOTNET_ROOT"] = string.Empty;
        }
        // Clear any ambient mirror env vars so tests are strictly deterministic and isolated.
        psi.Environment.Remove("DOTRACK_MIRROR_AGENT_SECRET");
        psi.Environment.Remove("DOTRACK_MIRROR_RELAY_API_TOKEN");
        psi.Environment.Remove("DOTRACK_MIRROR_JOIN_TOKEN");

        if (extraEnv is not null)
        {
            foreach (var (key, value) in extraEnv)
            {
                if (value is null)
                {
                    psi.Environment.Remove(key);
                }
                else
                {
                    psi.Environment[key] = value;
                }
            }
        }

        return psi;
    }

    private static async Task<string> BuildGoRelayBinaryAsync(string repoRoot, string workspaceRoot)
    {
        var relayDir = Path.Combine(repoRoot, "relays", "dotrack-plugin-mirror-relay");
        var outDir = Path.Combine(workspaceRoot, "relay-bin");
        Directory.CreateDirectory(outDir);

        var binaryName = OperatingSystem.IsWindows() ? "dotrack-plugin-mirror-relay.exe" : "dotrack-plugin-mirror-relay";
        var outputPath = Path.Combine(outDir, binaryName);

        var (exitCode, output) = await RunSimpleProcessAsync(
            "go",
            ["build", "-ldflags=-X main.Version=0.1.0-e2e", "-o", outputPath, "./cmd/dotrack-plugin-mirror-relay"],
            relayDir,
            TimeSpan.FromMinutes(2)).ConfigureAwait(false);

        if (exitCode != 0 || !File.Exists(outputPath))
        {
            throw new InvalidOperationException($"Failed to build Go dotrack-plugin-mirror-relay binary (exit {exitCode}):\n{output}");
        }

        return outputPath;
    }

    private static Task<string> ResolveOrPackMirrorPluginAsync(string repoRoot, string workspaceRoot)
    {
        var prebuiltNupkg = Environment.GetEnvironmentVariable("DOTRACK_E2E_NUPKG");
        if (!string.IsNullOrWhiteSpace(prebuiltNupkg))
        {
            var trimmed = prebuiltNupkg.Trim();
            var resolved = Path.IsPathRooted(trimmed)
                ? Path.GetFullPath(trimmed)
                : File.Exists(Path.GetFullPath(trimmed))
                    ? Path.GetFullPath(trimmed)
                    : Path.GetFullPath(Path.Combine(repoRoot, trimmed));
            if (!File.Exists(resolved))
            {
                throw new FileNotFoundException(
                    $"DOTRACK_E2E_NUPKG points to a non-existent package: '{resolved}'.",
                    resolved);
            }

            return Task.FromResult(resolved);
        }

        return PackMirrorPluginAsync(repoRoot, workspaceRoot);
    }

    private static async Task<string> PackMirrorPluginAsync(string repoRoot, string workspaceRoot)
    {
        var pluginProj = Path.Combine(repoRoot, "plugins", "Dotrack.Plugin.Mirror", "Dotrack.Plugin.Mirror.csproj");
        var outDir = Path.Combine(workspaceRoot, "packages");
        Directory.CreateDirectory(outDir);

        var args = new List<string>
        {
            "pack",
            pluginProj,
            "-c",
            "Release",
            "-o",
            outDir,
            "-m:1",
            "-nr:false",
        };

        var binDir = Path.Combine(repoRoot, "plugins", "Dotrack.Plugin.Mirror", "bin", "Release");
        if (File.Exists(Path.Combine(binDir, "net8.0", "Dotrack.Plugin.Mirror.dll")) &&
            File.Exists(Path.Combine(binDir, "net10.0", "Dotrack.Plugin.Mirror.dll")))
        {
            args.Add("--no-build");
        }

        var localFeed = Path.Combine(repoRoot, "artifacts", "dotrack-feed");
        if (Directory.Exists(localFeed))
        {
            args.Add($"-p:RestoreAdditionalProjectSources={localFeed}");
        }

        // Serialize `dotnet pack` across parallel net8.0/net10.0 test hosts so MSBuild does not race on obj/Release/*.nuspec.
        var lockPath = Path.Combine(Path.GetTempPath(), "dotrack-mirror-e2e-pack.lock");
        await using var packLock = await AcquireCrossProcessLockAsync(lockPath, TimeSpan.FromMinutes(3)).ConfigureAwait(false);

        var (exitCode, output) = await RunSimpleProcessAsync(
            "dotnet",
            args,
            repoRoot,
            TimeSpan.FromMinutes(3)).ConfigureAwait(false);

        if (exitCode != 0)
        {
            throw new InvalidOperationException($"Failed to pack Dotrack.Plugin.Mirror (exit {exitCode}):\n{output}");
        }

        var nupkg = Directory.EnumerateFiles(outDir, "dotrack-plugin-mirror.*.nupkg", SearchOption.TopDirectoryOnly)
            .FirstOrDefault();

        if (string.IsNullOrEmpty(nupkg))
        {
            throw new FileNotFoundException($"Packed dotrack-plugin-mirror .nupkg not found in '{outDir}'.\n{output}");
        }

        return nupkg;
    }

    private static async Task<FileStream> AcquireCrossProcessLockAsync(string lockPath, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            try
            {
                return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTimeOffset.UtcNow < deadline)
            {
                await Task.Delay(150).ConfigureAwait(false);
            }
        }
    }

    private static Task<string> ResolveDotrackHostDllAsync(string repoRoot, string workspaceRoot)
    {
        var envPath = Environment.GetEnvironmentVariable("DOTRACK_HOST_DLL");
        if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath))
        {
            return Task.FromResult(Path.GetFullPath(envPath));
        }

        var tfm =
#if NET10_0_OR_GREATER
            "net10.0";
#else
            "net8.0";
#endif

        // Sibling dotrack repository build output
        var siblingRelease = Path.GetFullPath(
            Path.Combine(repoRoot, "..", "dotrack", "src", "Dotrack.Host", "bin", "Release", tfm, "Dotrack.Host.dll"));
        if (File.Exists(siblingRelease))
        {
            return Task.FromResult(siblingRelease);
        }

        // Fallback: extract Dotrack.Host.dll from local Dotrack.Host.*.nupkg tool package if present
        var localFeed = Path.Combine(repoRoot, "artifacts", "dotrack-feed");
        if (Directory.Exists(localFeed))
        {
            var hostNupkg = Directory.EnumerateFiles(localFeed, "Dotrack.Host.*.nupkg").FirstOrDefault();
            if (!string.IsNullOrEmpty(hostNupkg))
            {
                var extractDir = Path.Combine(workspaceRoot, "dotrack-host-extracted");
                System.IO.Compression.ZipFile.ExtractToDirectory(hostNupkg, extractDir, overwriteFiles: true);
                var extractedDll = Path.Combine(extractDir, "tools", tfm, "any", "Dotrack.Host.dll");
                if (File.Exists(extractedDll))
                {
                    return Task.FromResult(extractedDll);
                }
            }
        }

        throw new FileNotFoundException(
            $"Could not locate Dotrack.Host.dll for {tfm}. Set DOTRACK_HOST_DLL or build ../dotrack/Dotrack.sln in Release mode.");
    }

    private static string ResolvePythonExecutable()
    {
        foreach (var candidate in new[] { "python3", "python" })
        {
            try
            {
                using var proc = Process.Start(new ProcessStartInfo
                {
                    FileName = candidate,
                    ArgumentList = { "--version" },
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true,
                });
                if (proc is not null && proc.WaitForExit(3000) && proc.ExitCode == 0)
                {
                    return candidate;
                }
            }
            catch
            {
                // Try next candidate.
            }
        }

        throw new InvalidOperationException("Python 3 interpreter ('python3' or 'python') is required for cross-platform E2E workload scripts.");
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Dotrack.Plugins.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Dotrack.Plugins.sln.");
    }

    private static async Task<(int ExitCode, string Output)> RunSimpleProcessAsync(
        string fileName,
        IReadOnlyList<string> args,
        string workingDirectory,
        TimeSpan timeout)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using var process = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start '{fileName}'.");

        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();

        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            TryKillTree(process);
            throw new TimeoutException($"Timed out running {fileName} {string.Join(' ', args)}", ex);
        }

        var stdout = await stdoutTask.ConfigureAwait(false);
        var stderr = await stderrTask.ConfigureAwait(false);
        return (process.ExitCode, string.IsNullOrEmpty(stderr) ? stdout : $"{stdout}\n{stderr}");
    }

    private static async Task<byte[]> ReadAllBytesAsync(Stream stream, CancellationToken cancellationToken)
    {
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, cancellationToken).ConfigureAwait(false);
        return ms.ToArray();
    }

    internal static void TryKillTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
            // Already exited.
        }
    }
}

public sealed record SubprocessResult(
    int ExitCode,
    string Stdout,
    string Stderr,
    byte[] StdoutBytes,
    byte[] StderrBytes);

public sealed class ManagedProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly ConcurrentQueue<string> _stderrLines = new();
    private readonly ConcurrentQueue<string> _stdoutLines = new();
    private readonly SemaphoreSlim _stderrSignal = new(0);
    private readonly Task _stdoutPump;
    private readonly Task _stderrPump;
    private int _disposed;

    private ManagedProcess(Process process)
    {
        _process = process;
        _stdoutPump = PumpLinesAsync(process.StandardOutput, _stdoutLines, null);
        _stderrPump = PumpLinesAsync(process.StandardError, _stderrLines, _stderrSignal);
    }

    public int Pid => _process.Id;

    public bool HasExited => _process.HasExited;

    public int ExitCode => _process.ExitCode;

    public static ManagedProcess Start(ProcessStartInfo psi)
    {
        var proc = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start '{psi.FileName}'.");
        return new ManagedProcess(proc);
    }

    public string GetAllStderr() => string.Join(Environment.NewLine, _stderrLines);

    public string GetAllStdout() => string.Join(Environment.NewLine, _stdoutLines);

    public async Task<string> WaitForStderrMatchAsync(Func<string, bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;

        while (true)
        {
            foreach (var line in _stderrLines)
            {
                if (predicate(line))
                {
                    return line;
                }
            }

            if (_process.HasExited)
            {
                await Task.WhenAll(_stdoutPump, _stderrPump).ConfigureAwait(false);
                foreach (var line in _stderrLines)
                {
                    if (predicate(line))
                    {
                        return line;
                    }
                }

                throw new InvalidOperationException(
                    $"Process exited with code {_process.ExitCode} before matching stderr line appeared.\nSTDERR:\n{GetAllStderr()}\nSTDOUT:\n{GetAllStdout()}");
            }

            var remaining = deadline - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                throw new TimeoutException(
                    $"Timed out waiting for stderr pattern.\nSTDERR so far:\n{GetAllStderr()}\nSTDOUT so far:\n{GetAllStdout()}");
            }

            await _stderrSignal.WaitAsync(TimeSpan.FromMilliseconds(Math.Min(150, remaining.TotalMilliseconds))).ConfigureAwait(false);
        }
    }

    public async Task<int> WaitForExitAsync(TimeSpan timeout)
    {
        using var cts = new CancellationTokenSource(timeout);
        await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        await Task.WhenAll(_stdoutPump, _stderrPump).ConfigureAwait(false);
        return _process.ExitCode;
    }

    public async Task StopAsync()
    {
        MirrorE2EFixture.TryKillTree(_process);
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort exit wait.
        }

        try
        {
            await Task.WhenAll(_stdoutPump, _stderrPump).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            // Ignore stream teardown errors.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await StopAsync().ConfigureAwait(false);
        _process.Dispose();
        _stderrSignal.Dispose();
    }

    private static async Task PumpLinesAsync(
        StreamReader reader,
        ConcurrentQueue<string> sink,
        SemaphoreSlim? signal)
    {
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                sink.Enqueue(line);
                signal?.Release();
            }
        }
        catch
        {
            // Stream closed on process exit.
        }
    }
}

public sealed class RunningRelayProcess(ManagedProcess process, string baseUrl, string listenAddress) : IAsyncDisposable
{
    public ManagedProcess Process { get; } = process;

    public string BaseUrl { get; } = baseUrl;

    public string ListenAddress { get; } = listenAddress;

    public ValueTask DisposeAsync() => Process.DisposeAsync();
}

/// <summary>
/// Minimal loopback HTTP/1.1 mock server for testing GitHub Releases binary download &amp; SHA-256 verification.
/// </summary>
public sealed class LoopbackFileServer : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly Func<string, (int Status, byte[] Body, string ContentType)> _handler;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _acceptLoop;

    public LoopbackFileServer(Func<string, (int Status, byte[] Body, string ContentType)> handler)
    {
        _handler = handler;
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        var port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        BaseUrl = $"http://127.0.0.1:{port}";
        _acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public string BaseUrl { get; }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
            }
            catch
            {
                break;
            }

            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                await using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);

                var requestLine = await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(requestLine))
                {
                    return;
                }

                // Consume request headers
                while (true)
                {
                    var headerLine = await reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                    if (string.IsNullOrEmpty(headerLine))
                    {
                        break;
                    }
                }

                var parts = requestLine.Split(' ', 3);
                var rawTarget = parts.Length >= 2 ? parts[1] : "/";
                var qIdx = rawTarget.IndexOf('?');
                var path = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;

                var (status, body, contentType) = _handler(path);
                var reason = status switch
                {
                    200 => "OK",
                    404 => "Not Found",
                    _ => "Error",
                };

                var headers = string.Create(
                    CultureInfo.InvariantCulture,
                    $"HTTP/1.1 {status} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n");

                var headerBytes = Encoding.ASCII.GetBytes(headers);
                await stream.WriteAsync(headerBytes, _cts.Token).ConfigureAwait(false);
                if (body.Length > 0)
                {
                    await stream.WriteAsync(body, _cts.Token).ConfigureAwait(false);
                }

                await stream.FlushAsync(_cts.Token).ConfigureAwait(false);
            }
            catch
            {
                // Ignore transient client disconnect.
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync().ConfigureAwait(false);
        _listener.Stop();
        try
        {
            await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
            // Ignore shutdown errors.
        }

        _cts.Dispose();
    }
}
