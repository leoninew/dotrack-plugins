using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Dotrack.Plugin.Mirror.Aliases;
using Dotrack.Plugin.Mirror.Service;
using Dotrack.Plugin.Mirror.Shortcuts;
using Dotrack.Plugin.Mirror.Templates;
using Dotrack.Plugin.Mirror.Update;
using Xunit;

namespace Dotrack.Plugin.Mirror.Tests;

public sealed partial class EmbeddedTemplateRendererTests
{
    private static readonly string[] ExpectedAllTemplates =
    [
        "Dotrack.Plugin.Mirror.Aliases.Templates.alias-shim.cmd",
        "Dotrack.Plugin.Mirror.Aliases.Templates.alias-shim.sh",
        "Dotrack.Plugin.Mirror.Service.Templates.linux-agent.service",
        "Dotrack.Plugin.Mirror.Service.Templates.macos-agent.plist",
        "Dotrack.Plugin.Mirror.Service.Templates.windows-agent-launcher.cmd",
        "Dotrack.Plugin.Mirror.Service.Templates.windows-agent-task.xml",
        "Dotrack.Plugin.Mirror.Shortcuts.Templates.shortcut.cmd",
        "Dotrack.Plugin.Mirror.Shortcuts.Templates.shortcut.sh",
        "Dotrack.Plugin.Mirror.Update.Templates.legacy-posix-restart.sh",
        "Dotrack.Plugin.Mirror.Update.Templates.legacy-posix-update.sh",
        "Dotrack.Plugin.Mirror.Update.Templates.legacy-windows-restart.ps1",
        "Dotrack.Plugin.Mirror.Update.Templates.legacy-windows-update.ps1",
        "Dotrack.Plugin.Mirror.Update.Templates.linux-systemd-restart.sh",
        "Dotrack.Plugin.Mirror.Update.Templates.macos-launchd-restart.sh",
        "Dotrack.Plugin.Mirror.Update.Templates.posix-detached-launcher.sh",
        "Dotrack.Plugin.Mirror.Update.Templates.unix-detached-restart.sh",
        "Dotrack.Plugin.Mirror.Update.Templates.windows-self-update.ps1",
        "Dotrack.Plugin.Mirror.Update.Templates.windows-update-task.xml",
    ];

    private static readonly Regex ResidualTokenRegex = CreateResidualTokenRegex();

    [Fact]
    public void ListEmbeddedTemplates_ContainsAllEighteenTemplates()
    {
        var embedded = EmbeddedTemplateRenderer.ListEmbeddedTemplates();
        Assert.Equal(ExpectedAllTemplates.Length, embedded.Count);
        foreach (var expected in ExpectedAllTemplates)
        {
            Assert.Contains(expected, embedded);
        }
    }

    [Fact]
    public void Render_NormalizesInjectedCrLfInTokenValues()
    {
        var crlf = EmbeddedTemplateRenderer.Render(
            "Aliases/Templates/alias-shim.cmd",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["ALIAS_NAME"] = "line1\r\nline2",
            },
            TemplateLineEnding.CrLf);

        Assert.Contains("line1\r\nline2", crlf, StringComparison.Ordinal);
        Assert.DoesNotContain("\r\r\n", crlf, StringComparison.Ordinal);

        var lf = EmbeddedTemplateRenderer.Render(
            "Aliases/Templates/alias-shim.sh",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["ALIAS_NAME"] = "line1\r\nline2",
            },
            TemplateLineEnding.Lf);

        Assert.Contains("line1\nline2", lf, StringComparison.Ordinal);
        Assert.DoesNotContain('\r', lf);
    }

    [Fact]
    public void LoadRaw_MissingTemplate_ThrowsInvalidOperationException()
    {
        Assert.Throws<InvalidOperationException>(() =>
            EmbeddedTemplateRenderer.LoadRaw("Update/Templates/does-not-exist.sh"));
    }

    [Fact]
    public void Render_IsSinglePass_FailFastOnMissingTokens_AndEnforcesLineEndings()
    {
        // Single-pass: substituting {{LOG_PATH}} with a value containing {{SVC}} must NOT be re-expanded.
        var rendered = EmbeddedTemplateRenderer.Render(
            "Update/Templates/linux-systemd-restart.sh",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["LOG_PATH"] = "'{{SERVICE_NAME}}'",
                ["SERVICE_NAME"] = "'dotrack-mirror-agent-default.service'",
                ["SCRIPT_PATH"] = "'/tmp/restart.sh'",
                ["STATE_FILE_PATH"] = "'/tmp/state.json'",
            },
            TemplateLineEnding.Lf);

        Assert.Contains("LOG='{{SERVICE_NAME}}'", rendered, StringComparison.Ordinal);
        Assert.Contains("SVC='dotrack-mirror-agent-default.service'", rendered, StringComparison.Ordinal);
        Assert.DoesNotContain('\r', rendered);

        // CRLF enforcement
        var crlf = EmbeddedTemplateRenderer.Render(
            "Update/Templates/windows-update-task.xml",
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["DESCRIPTION"] = "Desc",
                ["USER_ID_BLOCK"] = string.Empty,
                ["PS_EXE"] = "powershell.exe",
                ["SCRIPT_PATH"] = @"C:\tmp\update.ps1",
                ["WORKING_DIRECTORY_BLOCK"] = string.Empty,
            },
            TemplateLineEnding.CrLf);
        Assert.Contains("\r\n", crlf, StringComparison.Ordinal);
        Assert.DoesNotContain("\r\r\n", crlf, StringComparison.Ordinal);
        Assert.DoesNotContain("\n\n", crlf.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);

        // Missing token fails fast
        Assert.Throws<InvalidOperationException>(() =>
            EmbeddedTemplateRenderer.Render(
                "Update/Templates/linux-systemd-restart.sh",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["LOG_PATH"] = "'/tmp/a.log'",
                },
                TemplateLineEnding.Lf));
    }

    [Fact]
    public void AllTenUpdateTemplates_RenderCleanlyWithoutResidualPlaceholders()
    {
        var spec = new AgentServiceSpec
        {
            Platform = ServicePlatformKind.MacOS,
            Profile = "default",
            ServiceName = "io.dotrack.mirror.agent.default",
            DefinitionPath = "/Users/u/Library/LaunchAgents/io.dotrack.mirror.agent.default.plist",
            LogFilePath = "/tmp/agent.log",
            DotrackExecutable = "/opt/dotrack/dotrack",
        };

        var winModel = new MirrorSelfUpdater.WindowsUpdaterScriptModel(
            UpdateId: "u1",
            TempTaskName: "DotrackMirrorSelfUpdate-u1",
            ScriptPath: @"C:\tmp\update-u1.ps1",
            XmlPath: @"C:\tmp\task-u1.xml",
            LogFilePath: @"C:\tmp\update-u1.log",
            StateFilePath: @"C:\tmp\update-state.json",
            InstallKind: "bundled_fixed",
            FromHostVersion: "0.0.3",
            FromVersion: "0.2.7",
            ToHostVersion: "0.0.4",
            ToVersion: "0.2.8",
            AppDirectory: @"C:\dotrack",
            HostBinaryPath: @"C:\dotrack\dotrack.exe",
            StagedBundleDirectory: @"C:\tmp\staged",
            StagingDirectory: @"C:\tmp\staging",
            BackupDirectory: @"C:\tmp\backup",
            ServiceName: "DotrackMirrorAgent-default",
            StopService: true,
            RestartService: true,
            CallerPid: 1234,
            DotrackHomeOverride: @"C:\custom-home",
            StartedAtUtc: DateTimeOffset.UtcNow);

        var legacyReq = new LegacyRemoteUpdateScriptRequest
        {
            UpdateId = "u1",
            Os = "windows",
            Rid = "win-x64",
            TargetVersion = "0.2.8",
            RemoteArchivePath = ".dotrack-mirror-update-u1/bundle.zip",
            ExpectedSha256 = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
            RemoteStageDir = ".dotrack-mirror-update-u1",
            HostingMode = "service",
            ServiceName = "DotrackMirrorAgent-default",
            ServiceDefinitionPath = @"C:\Users\u\run-agent-default.cmd",
        };

        var outputs = new Dictionary<string, string>
        {
            ["windows-self-update.ps1"] = MirrorSelfUpdater.RenderWindowsUpdaterScript(winModel),
            ["windows-update-task.xml (self)"] = MirrorSelfUpdater.RenderWindowsUpdaterTaskXml("u1", @"C:\tmp\u1.ps1", @"DOMAIN\user", "powershell.exe"),
            ["windows-update-task.xml (legacy)"] = LegacyRemoteUpdateScriptBuilder.BuildWindowsTaskXml("u1", @"C:\tmp\u1.ps1", @"C:\tmp", "pwsh.exe"),
            ["macos-launchd-restart.sh"] = MirrorSelfUpdater.RenderMacOsLaunchdRestartScript(spec, "/tmp/u.log", "/tmp/r.sh", "/tmp/s.json"),
            ["linux-systemd-restart.sh"] = MirrorSelfUpdater.RenderLinuxSystemdRestartScript("dotrack-mirror-agent-default.service", "/tmp/u.log", "/tmp/r.sh", "/tmp/s.json"),
            ["unix-detached-restart.sh"] = MirrorSelfUpdater.RenderUnixDetachedRestartScript("/opt/dotrack/dotrack", "default", 999, "/tmp/u.log", "/tmp/r.sh", "/tmp/s.json", "/tmp/home"),
            ["posix-detached-launcher.sh"] = EmbeddedTemplateRenderer.Render("Update/Templates/posix-detached-launcher.sh", new Dictionary<string, string>(), TemplateLineEnding.Lf),
            ["legacy-windows-update.ps1"] = LegacyRemoteUpdateScriptBuilder.BuildWindowsUpdaterScript(legacyReq, "DotrackMirrorLegacyUpdate-u1", @"C:\tmp\u1.ps1", @"C:\tmp\u1.xml"),
            ["legacy-windows-restart.ps1"] = LegacyRemoteUpdateScriptBuilder.BuildWindowsDetachedRestartScript("u1", "DotrackMirrorLegacyRestart-u1", @"C:\tmp\r1.ps1", @"C:\tmp\r1.xml", "DotrackMirrorAgent-default", @"C:\tmp"),
            ["legacy-posix-update.sh (mac)"] = LegacyRemoteUpdateScriptBuilder.BuildPosixUpdateScript(legacyReq with { Os = "macos", Rid = "osx-arm64", InstallKind = "bundled_versioned_symlink", Prune = true }),
            ["legacy-posix-update.sh (linux)"] = LegacyRemoteUpdateScriptBuilder.BuildPosixUpdateScript(legacyReq with { Os = "linux", Rid = "linux-x64" }),
            ["legacy-posix-restart.sh"] = LegacyRemoteUpdateScriptBuilder.BuildPosixDetachedRestartScript("u1", "linux", "service", "dotrack-mirror-agent-default.service", null, "default", ".dotrack-mirror-update-u1"),
        };

        foreach (var (name, content) in outputs)
        {
            Assert.False(ResidualTokenRegex.IsMatch(content), $"Residual template placeholder found in {name}: {ResidualTokenRegex.Match(content).Value}");
            if (name.Contains(".sh", StringComparison.Ordinal))
            {
                Assert.DoesNotContain('\r', content);
            }
            else
            {
                Assert.Contains("\r\n", content, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void AllEightServiceShortcutAliasTemplates_RenderCleanlyWithoutResidualPlaceholders()
    {
        var winSpec = new AgentServiceSpec
        {
            Platform = ServicePlatformKind.Windows,
            Profile = "ops",
            ServiceName = "DotrackMirrorAgent-ops",
            DefinitionPath = @"C:\ProgramData\dotrack\mirror\service\run-agent-ops.cmd",
            LogFilePath = @"C:\ProgramData\dotrack\mirror\logs\agent-ops.log",
            DotrackExecutable = @"C:\Program Files\Dotrack\dotrack.exe",
        };
        var linuxSpec = new AgentServiceSpec
        {
            Platform = ServicePlatformKind.Linux,
            Profile = "ops",
            ServiceName = "dotrack-mirror-agent-ops.service",
            DefinitionPath = "/home/u/.config/systemd/user/dotrack-mirror-agent-ops.service",
            LogFilePath = "/home/u/.local/share/dotrack/mirror/logs/agent-ops.log",
            DotrackExecutable = "/opt/dotrack/dotrack",
        };
        var macSpec = new AgentServiceSpec
        {
            Platform = ServicePlatformKind.MacOS,
            Profile = "ops",
            ServiceName = "io.dotrack.mirror.agent.ops",
            DefinitionPath = "/Users/u/Library/LaunchAgents/io.dotrack.mirror.agent.ops.plist",
            LogFilePath = "/Users/u/Library/Application Support/dotrack/mirror/logs/agent-ops.log",
            DotrackExecutable = "/opt/dotrack/dotrack",
        };

        var installOptions = new AgentServiceInstallOptions
        {
            DataDirectory = Path.GetTempPath(),
            ProfileName = "ops",
            RelayUrl = "https://relay.example.invalid",
            AllowCommands = ["echo", "git status"],
            Tags = ["dev"],
        };

        var serviceManager = new AgentServiceManager(
            new ThrowingServiceProcessRunner(),
            new StubServicePlatformProvider(ServicePlatformKind.Windows),
            new NullAgentControlPlane());

        var winTaskNoUser = AgentServiceManager.RenderWindowsTaskXml(winSpec, windowsUserId: null);
        var winTaskWithUser = AgentServiceManager.RenderWindowsTaskXml(winSpec, windowsUserId: @"DOMAIN\alice");
        var winLauncher = serviceManager.RenderDefinition(winSpec, installOptions);
        var linuxUnit = serviceManager.RenderDefinition(linuxSpec, installOptions);
        var macPlist = serviceManager.RenderDefinition(macSpec, installOptions);
        var shortcutCmd = MirrorShortcutManager.RenderWindowsCmdShim(@"C:\Program Files\Dotrack\dotrack.exe");
        var shortcutSh = MirrorShortcutManager.RenderPosixShShim("/opt/dotrack/with'quote/dotrack");

        var tempDir = Path.Combine(Path.GetTempPath(), $"dotrack-tpl-alias-{Guid.NewGuid():N}");
        string aliasCmd;
        string aliasSh;
        try
        {
            var dataDir = Path.Combine(tempDir, "data");
            var shimDir = Path.Combine(tempDir, "shims");
            var store = new AliasStore();
            store.Set(dataDir, new CommandAliasRecord
            {
                Name = "deploy-app",
                Target = "dev-target",
                Argv = ["echo", "ok"],
            });
            _ = store.ExportShims(dataDir, shimDir, force: true);
            aliasCmd = File.ReadAllText(Path.Combine(shimDir, "deploy-app.cmd"));
            aliasSh = File.ReadAllText(Path.Combine(shimDir, "deploy-app"));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }

        // Empty UserId must not leave blank lines in Windows task XML.
        Assert.DoesNotContain("<UserId>", winTaskNoUser, StringComparison.Ordinal);
        Assert.DoesNotContain("\n\n", winTaskNoUser.Replace("\r\n", "\n", StringComparison.Ordinal), StringComparison.Ordinal);
        Assert.Contains("<UserId>DOMAIN\\alice</UserId>", winTaskWithUser, StringComparison.Ordinal);

        // Windows launcher & Linux unit include env + args.
        Assert.Contains("if not exist ", winLauncher, StringComparison.Ordinal);
        Assert.Contains("\"git status\"", winLauncher, StringComparison.Ordinal);
        Assert.Contains("DOTRACK_MIRROR_HOSTING_MODE=service", winLauncher, StringComparison.Ordinal);
        Assert.Contains("Environment=\"DOTRACK_MIRROR_HOSTING_MODE=service\"", linuxUnit, StringComparison.Ordinal);
        Assert.Contains("ExecStart=\"/opt/dotrack/dotrack\"", linuxUnit, StringComparison.Ordinal);
        Assert.Contains("StandardOutput=append:", linuxUnit, StringComparison.Ordinal);
        Assert.Contains("<string>git status</string>", macPlist, StringComparison.Ordinal);
        Assert.Contains("<key>DOTRACK_MIRROR_HOSTING_MODE</key>", macPlist, StringComparison.Ordinal);

        // XML well-formedness.
        _ = XDocument.Parse(winTaskNoUser);
        _ = XDocument.Parse(winTaskWithUser);
        using (var reader = XmlReader.Create(new StringReader(macPlist), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore }))
        {
            _ = XDocument.Load(reader);
        }

        var crlfOutputs = new Dictionary<string, string>
        {
            ["windows-agent-task.xml (no user)"] = winTaskNoUser,
            ["windows-agent-task.xml (with user)"] = winTaskWithUser,
            ["windows-agent-launcher.cmd"] = winLauncher,
            ["shortcut.cmd"] = shortcutCmd,
            ["alias-shim.cmd"] = aliasCmd,
        };
        foreach (var (name, content) in crlfOutputs)
        {
            Assert.False(ResidualTokenRegex.IsMatch(content), $"Residual template placeholder found in {name}: {ResidualTokenRegex.Match(content).Value}");
            Assert.Contains("\r\n", content, StringComparison.Ordinal);
            Assert.DoesNotContain("\r\r\n", content, StringComparison.Ordinal);
            Assert.DoesNotContain('\n', content.Replace("\r\n", string.Empty, StringComparison.Ordinal));
        }

        var lfOutputs = new Dictionary<string, string>
        {
            ["linux-agent.service"] = linuxUnit,
            ["macos-agent.plist"] = macPlist,
            ["shortcut.sh"] = shortcutSh,
            ["alias-shim.sh"] = aliasSh,
        };
        foreach (var (name, content) in lfOutputs)
        {
            Assert.False(ResidualTokenRegex.IsMatch(content), $"Residual template placeholder found in {name}: {ResidualTokenRegex.Match(content).Value}");
            Assert.DoesNotContain('\r', content);
            Assert.Contains('\n', content);
        }
    }

    private sealed class ThrowingServiceProcessRunner : IServiceProcessRunner
    {
        public Task<ServiceProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("Unexpected process execution.");
    }

    private sealed class StubServicePlatformProvider(ServicePlatformKind platform) : IServicePlatformProvider
    {
        public ServicePlatformKind Platform { get; } = platform;

        public string UserHomeDirectory { get; } = Path.GetTempPath();

        public string? XdgConfigHome => null;

        public string? LocalAppDataDirectory => null;

        public string? CurrentProcessPath => null;

        public string? WindowsUserId => null;

        public string? DotrackHomeOverride => null;

        public IReadOnlyDictionary<string, string>? ServiceEnvironmentVariables { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["DOTNET_ROOT"] = @"C:\dotnet",
            ["PATH"] = "/usr/bin:/bin",
        };
    }

    private sealed class NullAgentControlPlane : Dotrack.Plugin.Mirror.ControlPlane.IAgentControlPlane
    {
        public Dotrack.Plugin.Mirror.ControlPlane.AgentControlPlaneStatus GetStatus(string dataDirectory, DateTimeOffset? now = null) =>
            new();

        public Dotrack.Plugin.Mirror.ControlPlane.IssuedJoinTokenResult IssueJoinToken(
            string dataDirectory,
            string agentId,
            string relayUrl,
            int ttlSeconds,
            int maxUses,
            string? label = null,
            string? agentFingerprint = null) =>
            throw new NotSupportedException();

        public Dotrack.Plugin.Mirror.ControlPlane.AgentControlActionResult DisconnectSession(string dataDirectory, uint streamId) =>
            throw new NotSupportedException();

        public Dotrack.Plugin.Mirror.ControlPlane.AgentControlActionResult DisconnectDevice(string dataDirectory, string deviceOrGrantId, bool revoke = false) =>
            throw new NotSupportedException();

        public Dotrack.Plugin.Mirror.ControlPlane.AgentControlActionResult StopAgent(string dataDirectory) =>
            throw new NotSupportedException();
    }

    [GeneratedRegex(@"\{\{[A-Z0-9_]+\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex CreateResidualTokenRegex();
}
