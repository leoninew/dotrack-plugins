using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Dotrack.Abstractions.Commands;
using Dotrack.Abstractions.Output;
using Dotrack.Plugin.Mirror.Agent;
using Dotrack.Plugin.Mirror.Commands;
using Dotrack.Plugin.Mirror.Configuration;
using Dotrack.Plugin.Mirror.ControlPlane;
using Dotrack.Plugin.Mirror.Device;
using Dotrack.Plugin.Mirror.Policy;
using Dotrack.Plugin.Mirror.Protocol;
using Dotrack.Plugin.Mirror.Relay;
using Dotrack.Plugin.Mirror.Security;
using Dotrack.Plugin.Mirror.Service;
using Dotrack.Plugin.Mirror.Shortcuts;
using Dotrack.Plugin.Mirror.Tests.TestHelpers;
using Dotrack.Plugin.Mirror.Workspace;
using Xunit;

namespace Dotrack.Plugin.Mirror.Tests;

public sealed class ServiceAndShortcutsTests : IDisposable
{
    private readonly string _tempRoot;

    public ServiceAndShortcutsTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "dotrack-mirror-p3-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public async Task AgentServiceManager_Windows_InstallsQueriesStopsAndUninstallsUserTaskWithGracefulControlPlaneStop()
    {
        var runtimeStore = new AgentRuntimeStateStore(isPidAlive: static _ => true);
        var controlStore = new AgentControlCommandStore();
        var controlPlane = new AgentControlPlane(runtimeStore, controlStore, new TrustedDeviceStore(), new JoinCodeStore());
        var profileStore = new MirrorProfileSettingsStore();

        var ctx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot) { ActiveProfile = "office" };
        var dataDir = ctx.Paths.DataDirectory;

        var calls = new List<(string FileName, IReadOnlyList<string> Args)>();
        var runner = new FakeServiceProcessRunner((file, args) =>
        {
            calls.Add((file, args.ToArray()));
            if (file == "schtasks" && args.Contains("/Run"))
            {
                runtimeStore.Write(dataDir, new AgentRuntimeState
                {
                    Pid = 9001,
                    InstanceNonce = "win-nonce-0001",
                    HostingMode = ControlPlaneSchema.HostingModeService,
                    AgentId = "win-office",
                    RelayUrl = "https://relay.example.com",
                    State = "connected",
                    Generation = 4,
                    StartedAt = DateTimeOffset.UtcNow.ToString("O"),
                });
            }

            if (file == "schtasks" && args.Contains("/Query"))
            {
                return new ServiceProcessResult(0, "TaskName: \\DotrackMirrorAgent-office\r\nStatus: Running\r\n", string.Empty);
            }

            return new ServiceProcessResult(0, "SUCCESS", string.Empty);
        });

        var platform = new FakeServicePlatformProvider
        {
            Platform = ServicePlatformKind.Windows,
            UserHomeDirectory = Path.Combine(_tempRoot, "win-home"),
            LocalAppDataDirectory = Path.Combine(_tempRoot, "win-appdata"),
            CurrentProcessPath = @"C:\Tools\Dotrack\dotrack.exe",
            DotrackHomeOverride = @"C:\Custom\DotrackHome",
            WindowsUserId = @"CORP\alice",
        };

        var manager = new AgentServiceManager(runner, platform, controlPlane);

        // 1. Install
        var installCmd = new MirrorServiceInstallCommand(manager, profileStore, new MirrorWorkspaceResolver(platform))
        {
            Relay = "https://relay.example.com",
            AgentId = "win-office",
        };
        Assert.Equal(ExitCodes.Success, await installCmd.ExecuteAsync(ctx));

        using (var doc = JsonDocument.Parse(ctx.OutputWriter.StdoutText))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("windows", doc.RootElement.GetProperty("platform").GetString());
            Assert.Equal("DotrackMirrorAgent-office", doc.RootElement.GetProperty("serviceName").GetString());
            Assert.True(doc.RootElement.GetProperty("installed").GetBoolean());
            Assert.True(doc.RootElement.GetProperty("running").GetBoolean());
        }

        var spec = manager.ResolveSpec(dataDir, "office");
        var taskXmlPath = AgentServiceManager.ResolveWindowsTaskXmlPath(spec);
        Assert.True(File.Exists(spec.DefinitionPath));
        Assert.True(File.Exists(taskXmlPath));
        var cmdContent = File.ReadAllText(spec.DefinitionPath);
        Assert.Contains("\r\n", cmdContent, StringComparison.Ordinal);
        Assert.Contains("set \"DOTRACK_MIRROR_HOSTING_MODE=service\"", cmdContent, StringComparison.Ordinal);
        Assert.Contains("set \"DOTRACK_HOME=C:\\Custom\\DotrackHome\"", cmdContent, StringComparison.Ordinal);
        Assert.DoesNotContain("--foreground", cmdContent, StringComparison.Ordinal);
        Assert.Contains("\"C:\\Tools\\Dotrack\\dotrack.exe\" --profile office mirror up --no-join-code --skip-probe --relay https://relay.example.com --agent-id win-office", cmdContent, StringComparison.Ordinal);
        Assert.Contains(">> \"", cmdContent, StringComparison.Ordinal);

        // Verify UTF-16LE BOM + valid Task Scheduler 1.2 XML running conhost.exe --headless
        var rawXmlBytes = File.ReadAllBytes(taskXmlPath);
        Assert.True(rawXmlBytes.Length >= 2 && rawXmlBytes[0] == 0xFF && rawXmlBytes[1] == 0xFE, "Task Scheduler XML must be UTF-16LE with BOM.");
        var taskXmlText = File.ReadAllText(taskXmlPath, Encoding.Unicode);
        Assert.Contains("encoding=\"UTF-16\"", taskXmlText, StringComparison.Ordinal);
        var taskDoc = XDocument.Parse(taskXmlText);
        XNamespace taskNs = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        Assert.Equal("Task", taskDoc.Root?.Name.LocalName);
        Assert.Equal(@"CORP\alice", taskDoc.Root?.Element(taskNs + "Triggers")?.Element(taskNs + "LogonTrigger")?.Element(taskNs + "UserId")?.Value);
        var principal = taskDoc.Root?.Element(taskNs + "Principals")?.Element(taskNs + "Principal");
        Assert.Equal(@"CORP\alice", principal?.Element(taskNs + "UserId")?.Value);
        Assert.Equal("InteractiveToken", principal?.Element(taskNs + "LogonType")?.Value);
        Assert.Equal("LeastPrivilege", principal?.Element(taskNs + "RunLevel")?.Value);
        var settings = taskDoc.Root?.Element(taskNs + "Settings");
        Assert.Equal("true", settings?.Element(taskNs + "Hidden")?.Value);
        Assert.Equal("PT0S", settings?.Element(taskNs + "ExecutionTimeLimit")?.Value);
        Assert.Equal("false", settings?.Element(taskNs + "DisallowStartIfOnBatteries")?.Value);
        Assert.Equal("false", settings?.Element(taskNs + "StopIfGoingOnBatteries")?.Value);
        var exec = taskDoc.Root?.Element(taskNs + "Actions")?.Element(taskNs + "Exec");
        Assert.Equal("conhost.exe", exec?.Element(taskNs + "Command")?.Value);
        Assert.Equal($"--headless cmd.exe /d /c \"{spec.DefinitionPath}\"", exec?.Element(taskNs + "Arguments")?.Value);

        Assert.Equal(2, calls.Count);
        Assert.Equal("schtasks", calls[0].FileName);
        Assert.Equal(["/Create", "/F", "/TN", "DotrackMirrorAgent-office", "/XML", taskXmlPath], calls[0].Args);
        Assert.Equal("schtasks", calls[1].FileName);
        Assert.Equal(["/Run", "/TN", "DotrackMirrorAgent-office"], calls[1].Args);

        // 2. Status aggregates schtasks + runtime-state.json
        runtimeStore.Write(dataDir, new AgentRuntimeState
        {
            Pid = 9001,
            AgentId = "win-office",
            RelayUrl = "https://relay.example.com",
            State = "connected",
            Generation = 4,
            StartedAt = DateTimeOffset.UtcNow.ToString("O"),
        });

        var statusCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot) { ActiveProfile = "office" };
        Assert.Equal(ExitCodes.Success, await new MirrorServiceStatusCommand(manager).ExecuteAsync(statusCtx));
        using (var statusDoc = JsonDocument.Parse(statusCtx.OutputWriter.StdoutText))
        {
            Assert.Equal(1, statusDoc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.True(statusDoc.RootElement.GetProperty("installed").GetBoolean());
            Assert.True(statusDoc.RootElement.GetProperty("serviceRunning").GetBoolean());
            Assert.Equal("running", statusDoc.RootElement.GetProperty("serviceState").GetString());
            Assert.True(statusDoc.RootElement.GetProperty("agentAlive").GetBoolean());
        }

        // 3. Stop triggers graceful ControlPlane StopAgent AND schtasks /End
        calls.Clear();
        var stopCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot) { ActiveProfile = "office" };
        Assert.Equal(ExitCodes.Success, await new MirrorServiceStopCommand(manager).ExecuteAsync(stopCtx));
        var drained = controlStore.Drain(dataDir);
        Assert.Contains(drained, static c => c.Action == ControlPlaneSchema.ActionStopAgent);
        Assert.Single(calls);
        Assert.Contains("/End", calls[0].Args);

        // 4. Uninstall stops, deletes scheduled task, and deletes launcher .cmd + task XML
        calls.Clear();
        var uninstallCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot) { ActiveProfile = "office" };
        Assert.Equal(ExitCodes.Success, await new MirrorServiceUninstallCommand(manager).ExecuteAsync(uninstallCtx));
        Assert.False(File.Exists(spec.DefinitionPath));
        Assert.False(File.Exists(taskXmlPath));
        Assert.Contains(calls, static c => c.FileName == "schtasks" && c.Args.Contains("/Delete"));
    }

    [Fact]
    public void AgentServiceManager_RenderWindowsTaskXml_EscapesSpecialCharactersAndOmitsUserIdWhenUnset()
    {
        var spec = new AgentServiceSpec
        {
            Platform = ServicePlatformKind.Windows,
            Profile = "dev",
            ServiceName = "DotrackMirrorAgent-dev",
            DefinitionPath = @"C:\Users\A & B\dotrack data\run-agent-dev.cmd",
            LogFilePath = @"C:\Users\A & B\dotrack data\agent-dev.log",
            DotrackExecutable = @"C:\Tools\dotrack.exe",
        };

        var xmlText = AgentServiceManager.RenderWindowsTaskXml(spec, windowsUserId: null);
        var doc = XDocument.Parse(xmlText);
        XNamespace taskNs = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        Assert.Null(doc.Root?.Element(taskNs + "Triggers")?.Element(taskNs + "LogonTrigger")?.Element(taskNs + "UserId"));
        Assert.Null(doc.Root?.Element(taskNs + "Principals")?.Element(taskNs + "Principal")?.Element(taskNs + "UserId"));
        var exec = doc.Root?.Element(taskNs + "Actions")?.Element(taskNs + "Exec");
        Assert.Equal("conhost.exe", exec?.Element(taskNs + "Command")?.Value);
        Assert.Equal("--headless cmd.exe /d /c \"C:\\Users\\A & B\\dotrack data\\run-agent-dev.cmd\"", exec?.Element(taskNs + "Arguments")?.Value);
    }

    [Fact]
    public void AgentServiceManager_WindowsTaskRunningDetection_HandlesEnglishChineseAndOtherLocalesWithoutFalsePositives()
    {
        // Simplified Chinese schtasks /Query /FO LIST output (real Windows Server 2022 zh-CN)
        Assert.True(AgentServiceManager.IsWindowsScheduledTaskRunning(
            "文件夹: \\\r\n主机名:       win-srv-01\r\n任务名:       \\DotrackMirrorAgent-default\r\n下次运行时间: N/A\r\n模式:         正在运行\r\n登录状态:     只使用交互方式\r\n"));
        Assert.False(AgentServiceManager.IsWindowsScheduledTaskRunning(
            "文件夹: \\\r\n任务名:       \\DotrackMirrorAgent-default\r\n模式:         就绪\r\n"));

        // Full-width colon, Traditional Chinese, Japanese, Korean, German, French, English
        Assert.True(AgentServiceManager.IsWindowsScheduledTaskRunning("状态：正在运行\r\n"));
        Assert.True(AgentServiceManager.IsWindowsScheduledTaskRunning("狀態:         執行中\r\n"));
        Assert.True(AgentServiceManager.IsWindowsScheduledTaskRunning("状態:         実行中\r\n"));
        Assert.True(AgentServiceManager.IsWindowsScheduledTaskRunning("상태:         실행 중\r\n"));
        Assert.True(AgentServiceManager.IsWindowsScheduledTaskRunning("Status:        Wird ausgeführt\r\n"));
        Assert.True(AgentServiceManager.IsWindowsScheduledTaskRunning("Statut :       En cours d'exécution\r\n"));
        Assert.True(AgentServiceManager.IsWindowsScheduledTaskRunning("Status:        Running\r\n"));
        Assert.False(AgentServiceManager.IsWindowsScheduledTaskRunning("Status:        Ready\r\n"));

        // Must NOT false-positive when task name itself contains "Running"
        Assert.False(AgentServiceManager.IsWindowsScheduledTaskRunning(
            "TaskName:      \\DotrackMirrorAgent-Running\r\nStatus:        Ready\r\n"));

        // DecodeProcessOutput preserves valid UTF-8 (with or without BOM) and never throws on invalid UTF-8 bytes
        var utf8Chinese = Encoding.UTF8.GetBytes("模式:         正在运行\r\n");
        Assert.Equal("模式:         正在运行\r\n", SystemServiceProcessRunner.DecodeProcessOutput(utf8Chinese, isWindows: true));

        // Real GBK (CP936) bytes for "模式: 正在运行" -> verify MultiByteToWideChar CharSet.Unicode decoding on every Windows host
        byte[] gbkRunning = [0xC4, 0xA3, 0xCA, 0xBD, 0x3A, 0x20, 0xD5, 0xFD, 0xD4, 0xDA, 0xD4, 0xCB, 0xD0, 0xD0];
        var decoded = SystemServiceProcessRunner.DecodeProcessOutput(gbkRunning, isWindows: OperatingSystem.IsWindows());
        Assert.NotEmpty(decoded);
        if (OperatingSystem.IsWindows())
        {
            var cp936Decoded = SystemServiceProcessRunner.TryDecodeWindowsCodePage(936, gbkRunning, 0, gbkRunning.Length);
            Assert.Equal("模式: 正在运行", cp936Decoded);
            Assert.True(AgentServiceManager.IsWindowsScheduledTaskRunning(cp936Decoded));
        }
    }

    [Fact]
    public async Task AgentServiceManager_LinuxSystemdUser_GeneratesPureLfUnitAndInvokesSystemctlUser()
    {
        var dataDir = Path.Combine(_tempRoot, "linux-data");
        var runtimeStore = new AgentRuntimeStateStore(isPidAlive: static pid => pid == 6101);
        var controlPlane = new AgentControlPlane(runtimeStore, new AgentControlCommandStore(), new TrustedDeviceStore(), new JoinCodeStore());
        var calls = new List<(string FileName, IReadOnlyList<string> Args)>();
        var runner = new FakeServiceProcessRunner((file, args) =>
        {
            calls.Add((file, args.ToArray()));
            if (file == "systemctl" && args.Contains("--now"))
            {
                runtimeStore.Write(dataDir, new AgentRuntimeState
                {
                    Pid = 6101,
                    InstanceNonce = "linux-nonce-0001",
                    HostingMode = ControlPlaneSchema.HostingModeService,
                    AgentId = "linux-node-01",
                    RelayUrl = "https://relay.example.com",
                    State = "connecting",
                    Generation = 0,
                    StartedAt = DateTimeOffset.UtcNow.ToString("O"),
                });
            }

            if (file == "systemctl" && args.Contains("is-active"))
            {
                return new ServiceProcessResult(0, "active\n", string.Empty);
            }

            return new ServiceProcessResult(0, string.Empty, string.Empty);
        });

        var xdgConfig = Path.Combine(_tempRoot, "xdg-config");
        var platform = new FakeServicePlatformProvider
        {
            Platform = ServicePlatformKind.Linux,
            UserHomeDirectory = Path.Combine(_tempRoot, "linux-home"),
            XdgConfigHome = xdgConfig,
            CurrentProcessPath = "/usr/local/bin/dotrack",
            DotrackHomeOverride = "/srv/dotrack-home",
        };

        var manager = new AgentServiceManager(runner, platform, controlPlane);

        var installRes = await manager.InstallAsync(new AgentServiceInstallOptions
        {
            DataDirectory = dataDir,
            ProfileName = "prod",
            RelayUrl = "https://relay.example.com",
            AgentId = "linux-node-01",
            RequireE2ee = true,
            NoShell = true,
            Tags = ["gpu", "linux"],
            StartImmediately = true,
        });

        Assert.True(installRes.Ok);
        Assert.Equal("linux", installRes.Platform);
        Assert.Equal("dotrack-mirror-agent-prod.service", installRes.ServiceName);
        Assert.StartsWith(Path.GetFullPath(Path.Combine(xdgConfig, "systemd", "user")), installRes.DefinitionPath, StringComparison.OrdinalIgnoreCase);

        var unitText = File.ReadAllText(installRes.DefinitionPath);
        Assert.DoesNotContain("\r", unitText, StringComparison.Ordinal);
        Assert.Contains("[Unit]", unitText, StringComparison.Ordinal);
        Assert.Contains("Environment=\"DOTRACK_MIRROR_HOSTING_MODE=service\"", unitText, StringComparison.Ordinal);
        Assert.Contains("Environment=\"DOTRACK_HOME=/srv/dotrack-home\"", unitText, StringComparison.Ordinal);
        Assert.DoesNotContain("--foreground", unitText, StringComparison.Ordinal);
        Assert.Contains("ExecStart=\"/usr/local/bin/dotrack\" \"--profile\" \"prod\" \"mirror\" \"up\" \"--no-join-code\" \"--skip-probe\" \"--relay\" \"https://relay.example.com\" \"--agent-id\" \"linux-node-01\" \"--require-e2ee\" \"--no-shell\" \"--tag\" \"gpu\" \"--tag\" \"linux\"", unitText, StringComparison.Ordinal);
        Assert.Contains("WantedBy=default.target", unitText, StringComparison.Ordinal);

        Assert.Equal(2, calls.Count);
        Assert.Equal(["--user", "daemon-reload"], calls[0].Args);
        Assert.Equal(["--user", "enable", "--now", "dotrack-mirror-agent-prod.service"], calls[1].Args);

        var status = await manager.GetStatusAsync(dataDir, "prod");
        Assert.True(status.Installed);
        Assert.True(status.ServiceRunning);
        Assert.Equal("active", status.ServiceState);

        calls.Clear();
        var uninstall = await manager.UninstallAsync(dataDir, "prod");
        Assert.True(uninstall.Ok);
        Assert.False(File.Exists(installRes.DefinitionPath));
        Assert.Equal(["--user", "disable", "--now", "dotrack-mirror-agent-prod.service"], calls[0].Args);
        Assert.Equal(["--user", "daemon-reload"], calls[1].Args);
    }

    [Fact]
    public async Task AgentServiceManager_MacOsLaunchd_GeneratesValidPlistAndInvokesLaunchctl()
    {
        var dataDir = Path.Combine(_tempRoot, "mac-data");
        var runtimeStore = new AgentRuntimeStateStore(isPidAlive: static pid => pid == 4567);
        var controlPlane = new AgentControlPlane(runtimeStore, new AgentControlCommandStore(), new TrustedDeviceStore(), new JoinCodeStore());
        var calls = new List<(string FileName, IReadOnlyList<string> Args)>();
        var runner = new FakeServiceProcessRunner((file, args) =>
        {
            calls.Add((file, args.ToArray()));
            if (file == "launchctl" && args[0] == "load")
            {
                runtimeStore.Write(dataDir, new AgentRuntimeState
                {
                    Pid = 4567,
                    InstanceNonce = "mac-nonce-0001",
                    HostingMode = ControlPlaneSchema.HostingModeService,
                    AgentId = "mac-studio",
                    State = "connected",
                    Generation = 1,
                    StartedAt = DateTimeOffset.UtcNow.ToString("O"),
                });
            }

            if (file == "launchctl" && args[0] == "list")
            {
                return new ServiceProcessResult(0, "{\n  \"PID\" = 4567;\n};\n", string.Empty);
            }

            return new ServiceProcessResult(0, string.Empty, string.Empty);
        });

        var macHome = Path.Combine(_tempRoot, "mac-home");
        var platform = new FakeServicePlatformProvider
        {
            Platform = ServicePlatformKind.MacOS,
            UserHomeDirectory = macHome,
            CurrentProcessPath = "/opt/dotrack/dotrack",
        };

        var manager = new AgentServiceManager(runner, platform, controlPlane);

        var installRes = await manager.InstallAsync(new AgentServiceInstallOptions
        {
            DataDirectory = dataDir,
            ProfileName = "macbook",
            AgentId = "mac-studio",
        });

        Assert.True(installRes.Ok);
        Assert.Equal("macos", installRes.Platform);
        Assert.Equal("io.dotrack.mirror.agent.macbook", installRes.ServiceName);
        Assert.EndsWith("io.dotrack.mirror.agent.macbook.plist", installRes.DefinitionPath, StringComparison.Ordinal);

        var plistText = File.ReadAllText(installRes.DefinitionPath);
        Assert.DoesNotContain("\r", plistText, StringComparison.Ordinal);
        var xml = XDocument.Parse(plistText);
        Assert.Equal("plist", xml.Root?.Name.LocalName);
        Assert.Contains("io.dotrack.mirror.agent.macbook", plistText, StringComparison.Ordinal);
        Assert.Contains("/opt/dotrack/dotrack", plistText, StringComparison.Ordinal);
        Assert.Contains("<string>up</string>", plistText, StringComparison.Ordinal);
        Assert.DoesNotContain("<string>--foreground</string>", plistText, StringComparison.Ordinal);
        Assert.Contains("<key>DOTRACK_MIRROR_HOSTING_MODE</key>", plistText, StringComparison.Ordinal);
        Assert.Contains("<string>service</string>", plistText, StringComparison.Ordinal);
        Assert.Contains("<string>--no-join-code</string>", plistText, StringComparison.Ordinal);
        Assert.Contains("<string>--skip-probe</string>", plistText, StringComparison.Ordinal);
        Assert.Contains("<key>RunAtLoad</key>", plistText, StringComparison.Ordinal);

        Assert.Contains(calls, static c => c.FileName == "launchctl" && c.Args[0] == "load" && c.Args[1] == "-w");

        var status = await manager.GetStatusAsync(dataDir, "macbook");
        Assert.True(status.Installed);
        Assert.True(status.ServiceRunning);
        Assert.Equal("running", status.ServiceState);

        var uninstall = await manager.UninstallAsync(dataDir, "macbook");
        Assert.True(uninstall.Ok);
        Assert.False(File.Exists(installRes.DefinitionPath));
    }

    [Fact]
    public async Task MacOs_InstallNoStart_WritesPlistWithoutCallingLaunchctlUnload()
    {
        var dataDir = Path.Combine(_tempRoot, "mac-nostart-data");
        var calls = new List<(string FileName, IReadOnlyList<string> Args)>();
        var runner = new FakeServiceProcessRunner((file, args) =>
        {
            calls.Add((file, args.ToArray()));
            return new ServiceProcessResult(0, string.Empty, string.Empty);
        });
        var macHome = Path.Combine(_tempRoot, "mac-nostart-home");
        var platform = new FakeServicePlatformProvider
        {
            Platform = ServicePlatformKind.MacOS,
            UserHomeDirectory = macHome,
            CurrentProcessPath = "/opt/dotrack/dotrack",
        };
        var controlPlane = new AgentControlPlane(new AgentRuntimeStateStore(isPidAlive: static _ => false), new AgentControlCommandStore(), new TrustedDeviceStore(), new JoinCodeStore());
        var manager = new AgentServiceManager(runner, platform, controlPlane);

        var installRes = await manager.InstallAsync(new AgentServiceInstallOptions
        {
            DataDirectory = dataDir,
            ProfileName = "default",
            AgentId = "mac-agent",
            WorkDir = Path.Combine(macHome, ".dotrack", "workspace"),
            StartImmediately = false,
        });

        Assert.True(installRes.Ok);
        Assert.True(installRes.Installed);
        Assert.False(installRes.Running);
        Assert.True(File.Exists(installRes.DefinitionPath));
        Assert.Contains(Path.Combine(macHome, ".dotrack", "workspace"), File.ReadAllText(installRes.DefinitionPath), StringComparison.Ordinal);
        Assert.DoesNotContain(calls, static c => c.FileName == "launchctl");
    }

    [Fact]
    public async Task MirrorServiceLogsCommand_ReadsTailLinesWithSharedFileAccess()
    {
        var runtimeStore = new AgentRuntimeStateStore(isPidAlive: static _ => false);
        var controlPlane = new AgentControlPlane(runtimeStore, new AgentControlCommandStore(), new TrustedDeviceStore(), new JoinCodeStore());
        var platform = new FakeServicePlatformProvider
        {
            Platform = ServicePlatformKind.Linux,
            UserHomeDirectory = _tempRoot,
        };
        var manager = new AgentServiceManager(new FakeServiceProcessRunner((_, _) => new ServiceProcessResult(0, "", "")), platform, controlPlane);

        var ctx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        var spec = manager.ResolveSpec(ctx.Paths.DataDirectory, "default");
        Directory.CreateDirectory(Path.GetDirectoryName(spec.LogFilePath)!);

        // Keep an active write handle open (simulating a running background agent) while reading logs
        using var writerStream = new FileStream(spec.LogFilePath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        using var writer = new StreamWriter(writerStream, new UTF8Encoding(false)) { AutoFlush = true };
        for (var i = 1; i <= 10; i++)
        {
            writer.WriteLine($"log-line-{i}");
        }

        var logsCmd = new MirrorServiceLogsCommand(manager) { Lines = 3 };
        Assert.Equal(ExitCodes.Success, await logsCmd.ExecuteAsync(ctx));
        using var doc = JsonDocument.Parse(ctx.OutputWriter.StdoutText);
        Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.True(doc.RootElement.GetProperty("exists").GetBoolean());
        Assert.Equal(3, doc.RootElement.GetProperty("lineCount").GetInt32());
        var lines = doc.RootElement.GetProperty("lines").EnumerateArray().Select(static e => e.GetString()!).ToArray();
        Assert.Equal(["log-line-8", "log-line-9", "log-line-10"], lines);
    }

    [Fact]
    public async Task MirrorUpCommand_ExplicitBackgroundMode_InstallsServiceIssues15MinJoinTokenAndExitsImmediately_AndShowsForegroundTipOnFailure()
    {
        var servicePidAlive = false;
        var launchCounter = 0;
        var runtimeStore = new AgentRuntimeStateStore(isPidAlive: pid => servicePidAlive && pid == 4242);
        var controlStore = new AgentControlCommandStore();
        var trustStore = new TrustedDeviceStore();
        var joinCodeStore = new JoinCodeStore();
        var identityStore = new DeviceIdentityStore();
        var profileStore = new MirrorProfileSettingsStore();
        var controlPlane = new AgentControlPlane(runtimeStore, controlStore, trustStore, joinCodeStore);

        var ctx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot) { ActiveProfile = "bg-prof" };
        var dataDir = ctx.Paths.DataDirectory;

        var failServiceInstall = false;
        var serviceCalls = new List<(string FileName, IReadOnlyList<string> Args)>();
        var serviceRunner = new FakeServiceProcessRunner((file, args) =>
        {
            serviceCalls.Add((file, args.ToArray()));
            if (failServiceInstall)
            {
                return new ServiceProcessResult(1, string.Empty, "Permission denied creating unit symlink");
            }

            if (file == "systemctl" && args.Contains("--now"))
            {
                servicePidAlive = true;
                var launchNo = Interlocked.Increment(ref launchCounter);
                runtimeStore.Write(dataDir, new AgentRuntimeState
                {
                    Pid = 4242,
                    InstanceNonce = $"bg-nonce-{launchNo:d4}",
                    HostingMode = ControlPlaneSchema.HostingModeService,
                    AgentId = "bg-agent-01",
                    RelayUrl = "https://relay.example.com",
                    State = "connected",
                    Generation = launchNo,
                    StartedAt = DateTimeOffset.UtcNow.ToString("O"),
                });
            }

            return new ServiceProcessResult(0, "OK", string.Empty);
        });
        var platform = new FakeServicePlatformProvider
        {
            Platform = ServicePlatformKind.Linux,
            UserHomeDirectory = Path.Combine(_tempRoot, "bg-home"),
            XdgConfigHome = Path.Combine(_tempRoot, "bg-xdg"),
            CurrentProcessPath = "/opt/dotrack/dotrack",
        };
        var serviceManager = new AgentServiceManager(serviceRunner, platform, controlPlane);

        var foregroundConnectCalls = 0;
        var agentRunner = new MirrorAgentRunner(
            new FakeWebSocketConnector((_, _) =>
            {
                Interlocked.Increment(ref foregroundConnectCalls);
                throw new InvalidOperationException("Foreground runner must not be invoked in default background mode.");
            }),
            trustStore: trustStore,
            joinCodeStore: joinCodeStore,
            runtimeStateStore: runtimeStore,
            controlCommandStore: controlStore);

        var workspaceResolver = new MirrorWorkspaceResolver(platform);
        using var httpClient = new HttpClient();
        var cmd = new MirrorUpCommand(
            new RelayHttpClient(httpClient),
            identityStore,
            profileStore,
            agentRunner,
            new ToolCapabilityProber(),
            controlPlane,
            runtimeStore,
            serviceManager,
            joinCodeStore,
            workspaceResolver)
        {
            Relay = "https://relay.example.com",
            AgentId = "bg-agent-01",
            Background = true,
            SkipProbe = true,
            AllowCleartextFallback = true,
        };

        Assert.Equal(ExitCodes.Success, await cmd.ExecuteAsync(ctx));
        Assert.Equal(0, foregroundConnectCalls);
        Assert.Contains(serviceCalls, static c => c.FileName == "systemctl" && c.Args.Contains("enable") && c.Args.Contains("--now"));

        using (var doc = JsonDocument.Parse(ctx.OutputWriter.StdoutText))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.True(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal(MirrorUpCommand.ResolveCurrentPluginVersion(), doc.RootElement.GetProperty("version").GetString());
            Assert.True(doc.RootElement.GetProperty("background").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("alreadyRunning").GetBoolean());
            Assert.Equal(ControlPlaneSchema.HostingModeService, doc.RootElement.GetProperty("hostingMode").GetString());
            Assert.False(doc.RootElement.GetProperty("fallbackUsed").GetBoolean());
            Assert.Equal("dotrack-mirror-agent-bg-prof.service", doc.RootElement.GetProperty("serviceName").GetString());
            var token = doc.RootElement.GetProperty("joinToken").GetString();
            Assert.NotNull(token);
            Assert.True(JoinTokenCodec.TryParse(token, out var parsed, out _));
            Assert.Equal("bg-agent-01", parsed!.AgentId);
            Assert.Equal("https://relay.example.com", parsed.RelayUrl);
        }

        // Verify --no-join-code skips token issuance while still installing/starting background service
        servicePidAlive = false;
        var noCodeCtx = new FakeCommandContext(OutputFormat.Json, secretStore: ctx.SecretStore, tempRoot: _tempRoot) { ActiveProfile = "bg-prof" };
        var noCodeCmd = new MirrorUpCommand(
            new RelayHttpClient(httpClient),
            identityStore,
            profileStore,
            agentRunner,
            new ToolCapabilityProber(),
            controlPlane,
            runtimeStore,
            serviceManager,
            joinCodeStore,
            workspaceResolver)
        {
            Relay = "https://relay.example.com",
            AgentId = "bg-agent-01",
            Background = true,
            SkipProbe = true,
            NoJoinCode = true,
            AllowCleartextFallback = true,
        };
        Assert.Equal(ExitCodes.Success, await noCodeCmd.ExecuteAsync(noCodeCtx));
        using (var noCodeDoc = JsonDocument.Parse(noCodeCtx.OutputWriter.StdoutText))
        {
            Assert.True(noCodeDoc.RootElement.GetProperty("ok").GetBoolean());
            Assert.True(noCodeDoc.RootElement.GetProperty("background").GetBoolean());
            Assert.False(noCodeDoc.RootElement.TryGetProperty("joinToken", out var jt) && jt.ValueKind == JsonValueKind.String);
        }

        // Verify background service failure returns RuntimeError with actionable foreground default tip
        servicePidAlive = false;
        failServiceInstall = true;
        var failCtx = new FakeCommandContext(OutputFormat.Text, secretStore: ctx.SecretStore, tempRoot: _tempRoot) { ActiveProfile = "bg-prof" };
        var failCmd = new MirrorUpCommand(
            new RelayHttpClient(httpClient),
            identityStore,
            profileStore,
            agentRunner,
            new ToolCapabilityProber(),
            controlPlane,
            runtimeStore,
            serviceManager,
            joinCodeStore,
            workspaceResolver)
        {
            Relay = "https://relay.example.com",
            AgentId = "bg-agent-01",
            Background = true,
            SkipProbe = true,
            AllowCleartextFallback = true,
        };
        Assert.Equal(ExitCodes.RuntimeError, await failCmd.ExecuteAsync(failCtx));
        Assert.Contains("Tip: run 'dotrack mirror up' (foreground default)", failCtx.OutputWriter.StderrText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MirrorShortcutManager_ValidatesNamesAndGeneratesCrossPlatformShims()
    {
        // 0. KnownSubcommands exposes core mirror subcommands
        Assert.Contains("up", MirrorShortcutManager.KnownSubcommands);
        Assert.Contains("join", MirrorShortcutManager.KnownSubcommands);
        Assert.Contains("hosts", MirrorShortcutManager.KnownSubcommands);
        Assert.Contains("exec", MirrorShortcutManager.KnownSubcommands);
        Assert.Contains("cp", MirrorShortcutManager.KnownSubcommands);
        Assert.Contains("service", MirrorShortcutManager.KnownSubcommands);
        Assert.Contains("shortcut", MirrorShortcutManager.KnownSubcommands);

        // 1. Path traversal and invalid shortcut names rejected with CommandUsageException (exit 2)
        Assert.Throws<CommandUsageException>(() => MirrorShortcutManager.ValidateShortcutNameOrThrow("../evil"));
        Assert.Throws<CommandUsageException>(() => MirrorShortcutManager.ValidateShortcutNameOrThrow("sub/dm"));
        Assert.Throws<CommandUsageException>(() => MirrorShortcutManager.ValidateShortcutNameOrThrow("sub\\dm"));
        Assert.Throws<CommandUsageException>(() => MirrorShortcutManager.ValidateShortcutNameOrThrow("bad name"));

        // 2. Unix POSIX sh shim: pure LF, zero \r, safe single-quoted path with spaces, status & uninstall
        var unixDir = Path.Combine(_tempRoot, "unix-bin");
        var unixPlatform = new FakeServicePlatformProvider
        {
            Platform = ServicePlatformKind.Linux,
            UserHomeDirectory = _tempRoot,
            CurrentProcessPath = "/opt/my dotrack/dotrack",
        };
        var unixMgr = new MirrorShortcutManager(unixPlatform);
        var unixInstallCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        Assert.Equal(ExitCodes.Success, await new MirrorShortcutInstallCommand(unixMgr) { TargetDirectory = unixDir }.ExecuteAsync(unixInstallCtx));

        var unixShimPath = Path.Combine(unixDir, "dm");
        Assert.True(File.Exists(unixShimPath));
        var unixScript = File.ReadAllText(unixShimPath);
        Assert.DoesNotContain("\r", unixScript, StringComparison.Ordinal);
        Assert.StartsWith("#!/bin/sh\n", unixScript, StringComparison.Ordinal);
        Assert.Contains(MirrorShortcutManager.ManagedMarker, unixScript, StringComparison.Ordinal);
        Assert.Contains("DOTRACK_BIN='/opt/my dotrack/dotrack'", unixScript, StringComparison.Ordinal);
        Assert.Contains("target=\"${first#@}\"", unixScript, StringComparison.Ordinal);

        using (var unixDoc = JsonDocument.Parse(unixInstallCtx.OutputWriter.StdoutText))
        {
            Assert.Equal(1, unixDoc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.True(unixDoc.RootElement.GetProperty("installed").GetBoolean());
            Assert.True(unixDoc.RootElement.GetProperty("managedByDotrack").GetBoolean());
        }

        var unixStatusCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        Assert.Equal(ExitCodes.Success, await new MirrorShortcutStatusCommand(unixMgr) { TargetDirectory = unixDir }.ExecuteAsync(unixStatusCtx));
        using (var statusDoc = JsonDocument.Parse(unixStatusCtx.OutputWriter.StdoutText))
        {
            Assert.Equal(1, statusDoc.RootElement.GetProperty("schemaVersion").GetInt32());
            Assert.True(statusDoc.RootElement.GetProperty("installed").GetBoolean());
        }

        var unixUninstallCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot);
        Assert.Equal(ExitCodes.Success, await new MirrorShortcutUninstallCommand(unixMgr) { TargetDirectory = unixDir }.ExecuteAsync(unixUninstallCtx));
        Assert.False(File.Exists(unixShimPath));

        // 3. Windows dm.cmd shim: CRLF, unmanaged file protection without --force, real cmd.exe routing test
        var winDir = Path.Combine(_tempRoot, "win-bin");
        Directory.CreateDirectory(winDir);
        var fakeDotrackCmd = Path.Combine(winDir, "dotrack-fake.cmd");
        File.WriteAllText(fakeDotrackCmd, "@echo off\r\necho ARGS:%*\r\n", new UTF8Encoding(false));

        var winPlatform = new FakeServicePlatformProvider
        {
            Platform = ServicePlatformKind.Windows,
            UserHomeDirectory = _tempRoot,
            CurrentProcessPath = fakeDotrackCmd,
        };
        var winMgr = new MirrorShortcutManager(winPlatform);

        // Unmanaged file blocks install without --force
        var winShimPath = Path.Combine(winDir, "dm.cmd");
        File.WriteAllText(winShimPath, "@echo off\r\necho custom\r\n", new UTF8Encoding(false));
        var blocked = winMgr.Install(winDir, "dm", fakeDotrackCmd, force: false);
        Assert.False(blocked.Ok);
        Assert.Equal("shortcut_exists", blocked.ErrorCode);

        // --force overwrites and installs managed dm.cmd
        var installed = winMgr.Install(winDir, "dm", fakeDotrackCmd, force: true);
        Assert.True(installed.Ok);
        Assert.True(installed.ManagedByDotrack);
        var winScript = File.ReadAllText(winShimPath);
        Assert.Contains("\r\n", winScript, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task MirrorShortcutManager_WindowsCmdShim_RoutesArgumentsViaRealCmdProcess()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var winDir = Path.Combine(_tempRoot, "win-cmd-route");
        Directory.CreateDirectory(winDir);
        var fakeDotrackCmd = Path.Combine(winDir, "dotrack-fake.cmd");
        File.WriteAllText(fakeDotrackCmd, "@echo off\r\necho ARGS:%*\r\n", new UTF8Encoding(false));

        var winPlatform = new FakeServicePlatformProvider
        {
            Platform = ServicePlatformKind.Windows,
            UserHomeDirectory = _tempRoot,
            CurrentProcessPath = fakeDotrackCmd,
        };
        var winMgr = new MirrorShortcutManager(winPlatform);
        var installed = winMgr.Install(winDir, "dm", fakeDotrackCmd, force: true);
        Assert.True(installed.Ok);

        var winShimPath = Path.Combine(winDir, "dm.cmd");
        Assert.Equal("ARGS:mirror --help", await RunCmdAsync(winShimPath, string.Empty));
        Assert.Equal("ARGS:mirror hosts --probe", await RunCmdAsync(winShimPath, "hosts --probe"));
        Assert.Equal("ARGS:mirror cp ./a.txt win:a.txt", await RunCmdAsync(winShimPath, "cp ./a.txt win:a.txt"));
        Assert.Equal("ARGS:mirror exec -t \"win\" -- hostname -f", await RunCmdAsync(winShimPath, "@win hostname -f"));
        Assert.Equal("ARGS:mirror exec -- hostname", await RunCmdAsync(winShimPath, "hostname"));
    }

    [Fact]
    public void AgentRuntimeStateStore_IsAgentAlive_DetectsPidReuseAllowsMatchingStartTimeAndFallsBackWhenUnreadable()
    {
        var baseTime = new DateTimeOffset(2026, 12, 21, 8, 0, 0, TimeSpan.Zero);
        var recordedStart = baseTime.AddMinutes(-5);
        var state = new AgentRuntimeState
        {
            Pid = 5555,
            ProcessStartTimeUtc = recordedStart.ToString("O"),
            InstanceNonce = "0123456789abcdef0123456789abcdef",
            HostingMode = ControlPlaneSchema.HostingModeDetached,
            AgentId = "container-node",
            RelayUrl = "https://relay.example.com",
            State = "connected",
            UpdatedAt = baseTime.AddSeconds(-5).ToString("O"),
        };

        // Same PID, start time differs by > 2s -> PID reuse detected (false)
        var reusedStore = new AgentRuntimeStateStore(
            probeProcess: _ => new ProcessProbeResult(IsAlive: true, StartTimeUtc: recordedStart.AddSeconds(5)));
        Assert.False(reusedStore.IsAgentAlive(state, "container-node", baseTime));

        // Same PID, start time differs by exactly 2s (within tolerance) -> alive (true)
        var withinToleranceStore = new AgentRuntimeStateStore(
            probeProcess: _ => new ProcessProbeResult(IsAlive: true, StartTimeUtc: recordedStart.AddSeconds(2)));
        Assert.True(withinToleranceStore.IsAgentAlive(state, "container-node", baseTime));

        // Same PID, matching start time -> alive (true)
        var matchingStore = new AgentRuntimeStateStore(
            probeProcess: _ => new ProcessProbeResult(IsAlive: true, StartTimeUtc: recordedStart));
        Assert.True(matchingStore.IsAgentAlive(state, "container-node", baseTime));

        // Same PID, start time unreadable (permission restriction) -> falls back to alive + UpdatedAt window (true)
        var unreadableStore = new AgentRuntimeStateStore(
            probeProcess: _ => new ProcessProbeResult(IsAlive: true, StartTimeUtc: null));
        Assert.True(unreadableStore.IsAgentAlive(state, "container-node", baseTime));

        // Same PID, start time unreadable and heartbeat stale (> 60s) -> false
        Assert.False(unreadableStore.IsAgentAlive(state, "container-node", baseTime.AddSeconds(70)));

        // Legacy state without ProcessStartTimeUtc -> falls back to alive + UpdatedAt window (true)
        var legacyState = state with { ProcessStartTimeUtc = null };
        Assert.True(reusedStore.IsAgentAlive(legacyState, "container-node", baseTime));

        // Dead process -> false
        var deadStore = new AgentRuntimeStateStore(
            probeProcess: _ => new ProcessProbeResult(IsAlive: false, StartTimeUtc: null));
        Assert.False(deadStore.IsAgentAlive(state, "container-node", baseTime));
    }

    [Fact]
    public async Task AgentServiceManager_LinuxWithoutSystemdOrDBus_FallsBackToDetachedReportsHostingModeAndStopsGracefully()
    {
        var dataDir = Path.Combine(_tempRoot, "container-data");
        Directory.CreateDirectory(dataDir);

        var startUtc = DateTimeOffset.UtcNow.AddSeconds(-1);
        var alivePid = 7777;
        var runtimeStore = new AgentRuntimeStateStore(
            probeProcess: pid => pid == alivePid
                ? new ProcessProbeResult(IsAlive: true, StartTimeUtc: startUtc)
                : new ProcessProbeResult(IsAlive: false));
        var controlStore = new AgentControlCommandStore();
        var controlPlane = new AgentControlPlane(runtimeStore, controlStore, new TrustedDeviceStore(), new JoinCodeStore());

        var platform = new FakeServicePlatformProvider
        {
            Platform = ServicePlatformKind.Linux,
            UserHomeDirectory = Path.Combine(_tempRoot, "c-home"),
            XdgConfigHome = Path.Combine(_tempRoot, "c-xdg"),
            CurrentProcessPath = "/usr/local/bin/dotrack",
            DotrackHomeOverride = "/srv/dotrack",
        };

        var capturedRequests = new List<DetachedProcessRequest>();
        var serviceCalls = new List<(string FileName, IReadOnlyList<string> Args)>();
        var systemdResult = new ServiceProcessResult(127, string.Empty, "Executable 'systemctl' not found");
        var runner = new FakeServiceProcessRunner((file, args) =>
        {
            serviceCalls.Add((file, args.ToArray()));
            return systemdResult;
        });

        var manager = new AgentServiceManager(
            runner,
            platform,
            controlPlane,
            detachedLauncher: (req, _) =>
            {
                capturedRequests.Add(req);
                runtimeStore.Write(dataDir, new AgentRuntimeState
                {
                    Pid = alivePid,
                    ProcessStartTimeUtc = startUtc.ToString("O"),
                    InstanceNonce = "abcdef0123456789abcdef0123456789",
                    HostingMode = ControlPlaneSchema.HostingModeDetached,
                    AgentId = "k8s-pod-01",
                    RelayUrl = "https://relay.example.com",
                    State = "connected",
                    Generation = 1,
                    StartedAt = DateTimeOffset.UtcNow.ToString("O"),
                });
                return Task.FromResult(new DetachedProcessStartResult(Started: true, Pid: alivePid, ErrorMessage: null));
            },
            detachedReadyTimeout: TimeSpan.FromSeconds(2),
            detachedPollInterval: TimeSpan.FromMilliseconds(10),
            delayAsync: static (_, _) => Task.CompletedTask);

        // Case 1: systemctl missing (exit 127) -> auto-fallback to detached
        var install1 = await manager.InstallAsync(new AgentServiceInstallOptions
        {
            DataDirectory = dataDir,
            ProfileName = "pod",
            RelayUrl = "https://relay.example.com",
            AgentId = "k8s-pod-01",
            StartImmediately = true,
        });

        Assert.True(install1.Ok);
        Assert.True(install1.FallbackUsed);
        Assert.False(install1.Installed);
        Assert.True(install1.Running);
        Assert.Equal(ControlPlaneSchema.HostingModeDetached, install1.HostingMode);
        Assert.Equal(alivePid, install1.Pid);
        Assert.False(File.Exists(install1.DefinitionPath));
        Assert.Single(capturedRequests);
        Assert.Equal(ControlPlaneSchema.HostingModeDetached, capturedRequests[0].EnvironmentVariables[ControlPlaneSchema.HostingModeEnvVar]);
        Assert.Equal("/srv/dotrack", capturedRequests[0].EnvironmentVariables["DOTRACK_HOME"]);
        Assert.EndsWith("agent-pod.log", capturedRequests[0].LogFilePath, StringComparison.Ordinal);

        // Status surfaces hostingMode=detached without requiring systemctl
        serviceCalls.Clear();
        var status = await manager.GetStatusAsync(dataDir, "pod");
        Assert.False(status.Installed);
        Assert.False(status.ServiceRunning);
        Assert.Equal("detached", status.ServiceState);
        Assert.True(status.AgentAlive);
        Assert.Equal(ControlPlaneSchema.HostingModeDetached, status.HostingMode);
        Assert.Empty(serviceCalls);

        // StopAsync requests graceful ControlPlane stop and skips systemctl for detached agent
        var stopRes = await manager.StopAsync(dataDir, "pod");
        Assert.True(stopRes.Ok);
        Assert.True(stopRes.GracefulStopRequested);
        Assert.Equal(ControlPlaneSchema.HostingModeDetached, stopRes.HostingMode);
        Assert.Equal(alivePid, stopRes.Pid);
        Assert.Empty(serviceCalls);
        Assert.Contains(controlStore.Drain(dataDir), static c => c.Action == ControlPlaneSchema.ActionStopAgent);

        // Case 2: user D-Bus unavailable -> also falls back to detached
        systemdResult = new ServiceProcessResult(1, string.Empty, "Failed to connect to bus: No medium found");
        capturedRequests.Clear();
        var install2 = await manager.InstallAsync(new AgentServiceInstallOptions
        {
            DataDirectory = dataDir,
            ProfileName = "pod",
            RelayUrl = "https://relay.example.com",
            AgentId = "k8s-pod-01",
            StartImmediately = true,
        });
        Assert.True(install2.Ok);
        Assert.True(install2.FallbackUsed);
        Assert.Equal(ControlPlaneSchema.HostingModeDetached, install2.HostingMode);
        Assert.Single(capturedRequests);
    }

    [Fact]
    public async Task AgentServiceManager_StartDetachedFallbackAsync_IncludesLogTailOnEarlyExit()
    {
        var dataDir = Path.Combine(_tempRoot, "early-exit-data");
        var runtimeStore = new AgentRuntimeStateStore(isPidAlive: static _ => false);
        var controlPlane = new AgentControlPlane(runtimeStore, new AgentControlCommandStore(), new TrustedDeviceStore(), new JoinCodeStore());
        var platform = new FakeServicePlatformProvider
        {
            Platform = ServicePlatformKind.Linux,
            UserHomeDirectory = _tempRoot,
            CurrentProcessPath = "/usr/local/bin/dotrack",
        };

        var manager = new AgentServiceManager(
            new FakeServiceProcessRunner((_, _) => new ServiceProcessResult(127, "", "not found")),
            platform,
            controlPlane,
            detachedLauncher: (req, _) =>
            {
                File.WriteAllText(req.LogFilePath, "fatal: relay rejected identity\n");
                return Task.FromResult(new DetachedProcessStartResult(Started: true, Pid: 8888, ErrorMessage: null, HasExitedEarly: static () => true));
            },
            detachedReadyTimeout: TimeSpan.FromSeconds(1),
            detachedPollInterval: TimeSpan.FromMilliseconds(5),
            delayAsync: static (_, _) => Task.CompletedTask);

        var res = await manager.StartDetachedFallbackAsync(new AgentServiceInstallOptions
        {
            DataDirectory = dataDir,
            ProfileName = "failprof",
            RelayUrl = "https://relay.example.com",
        });

        Assert.False(res.Ok);
        Assert.True(res.FallbackUsed);
        Assert.Equal("service_start_failed", res.ErrorCode);
        Assert.Contains("fatal: relay rejected identity", res.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MirrorAgentRunner_ResolveHostingMode_AndStartTimeHelper_BehaveDeterministically()
    {
        Assert.Equal(ControlPlaneSchema.HostingModeForeground, MirrorAgentRunner.ResolveHostingMode(null, null));
        Assert.Equal(ControlPlaneSchema.HostingModeForeground, MirrorAgentRunner.ResolveHostingMode(null, "unknown"));
        Assert.Equal(ControlPlaneSchema.HostingModeService, MirrorAgentRunner.ResolveHostingMode(null, "service"));
        Assert.Equal(ControlPlaneSchema.HostingModeDetached, MirrorAgentRunner.ResolveHostingMode(null, "DETACHED"));
        Assert.Equal(ControlPlaneSchema.HostingModeService, MirrorAgentRunner.ResolveHostingMode("service", "detached"));

        var startTimeIso = MirrorAgentRunner.TryGetCurrentProcessStartTimeUtc();
        Assert.False(string.IsNullOrWhiteSpace(startTimeIso));
        Assert.True(DateTimeOffset.TryParse(startTimeIso, null, System.Globalization.DateTimeStyles.RoundtripKind, out var parsed));
        Assert.Equal(TimeSpan.Zero, parsed.Offset);

        // Detached launch script must use pure LF line endings even when built on Windows CRLF checkouts.
        Assert.DoesNotContain("\r", AgentServiceManager.DetachedLaunchScript, StringComparison.Ordinal);
        Assert.Contains("\n", AgentServiceManager.DetachedLaunchScript, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MirrorUpCommand_BackgroundDetachedFallback_ReportsHostingModeFallbackAndStopHint()
    {
        var startUtc = DateTimeOffset.UtcNow;
        const int detachedPid = 9191;
        var runtimeStore = new AgentRuntimeStateStore(
            probeProcess: pid => pid == detachedPid
                ? new ProcessProbeResult(IsAlive: true, StartTimeUtc: startUtc)
                : new ProcessProbeResult(IsAlive: false));
        var controlStore = new AgentControlCommandStore();
        var trustStore = new TrustedDeviceStore();
        var joinCodeStore = new JoinCodeStore();
        var identityStore = new DeviceIdentityStore();
        var profileStore = new MirrorProfileSettingsStore();
        var controlPlane = new AgentControlPlane(runtimeStore, controlStore, trustStore, joinCodeStore);

        var platform = new FakeServicePlatformProvider
        {
            Platform = ServicePlatformKind.Linux,
            UserHomeDirectory = Path.Combine(_tempRoot, "df-home"),
            XdgConfigHome = Path.Combine(_tempRoot, "df-xdg"),
            CurrentProcessPath = "/usr/local/bin/dotrack",
        };
        var ctx = new FakeCommandContext(OutputFormat.Text, tempRoot: _tempRoot) { ActiveProfile = "df-prof" };
        var dataDir = ctx.Paths.DataDirectory;

        var serviceManager = new AgentServiceManager(
            new FakeServiceProcessRunner((_, _) => new ServiceProcessResult(127, string.Empty, "Executable 'systemctl' not found")),
            platform,
            controlPlane,
            detachedLauncher: (_, _) =>
            {
                runtimeStore.Write(dataDir, new AgentRuntimeState
                {
                    Pid = detachedPid,
                    ProcessStartTimeUtc = startUtc.ToString("O"),
                    InstanceNonce = "fedcba9876543210fedcba9876543210",
                    HostingMode = ControlPlaneSchema.HostingModeDetached,
                    AgentId = "df-node",
                    RelayUrl = "https://relay.example.com",
                    State = "connected",
                    Generation = 1,
                    StartedAt = startUtc.ToString("O"),
                });
                return Task.FromResult(new DetachedProcessStartResult(Started: true, Pid: detachedPid, ErrorMessage: null));
            },
            detachedReadyTimeout: TimeSpan.FromSeconds(1),
            detachedPollInterval: TimeSpan.FromMilliseconds(5),
            delayAsync: static (_, _) => Task.CompletedTask);

        var agentRunner = new MirrorAgentRunner(
            new FakeWebSocketConnector((_, _) => throw new InvalidOperationException("Must not run foreground.")),
            trustStore: trustStore,
            joinCodeStore: joinCodeStore,
            runtimeStateStore: runtimeStore,
            controlCommandStore: controlStore);

        using var httpClient = new HttpClient();
        var cmd = new MirrorUpCommand(
            new RelayHttpClient(httpClient),
            identityStore,
            profileStore,
            agentRunner,
            new ToolCapabilityProber(),
            controlPlane,
            runtimeStore,
            serviceManager,
            joinCodeStore,
            new MirrorWorkspaceResolver(platform))
        {
            Relay = "https://relay.example.com",
            AgentId = "df-node",
            Background = true,
            SkipProbe = true,
            AllowCleartextFallback = true,
        };

        Assert.Equal(ExitCodes.Success, await cmd.ExecuteAsync(ctx));
        Assert.Contains("detached background mode", ctx.OutputWriter.StdoutText, StringComparison.Ordinal);
        Assert.Contains("hostingMode=detached", ctx.OutputWriter.StdoutText, StringComparison.Ordinal);
        Assert.Contains("pid=9191", ctx.OutputWriter.StdoutText, StringComparison.Ordinal);
        Assert.Contains("dotrack mirror disconnect --agent", ctx.OutputWriter.StdoutText, StringComparison.Ordinal);

        var statusCtx = new FakeCommandContext(OutputFormat.Text, secretStore: ctx.SecretStore, tempRoot: _tempRoot) { ActiveProfile = "df-prof" };
        Assert.Equal(ExitCodes.Success, await new MirrorServiceStatusCommand(serviceManager).ExecuteAsync(statusCtx));
        Assert.Contains("Hosting Mode : detached", statusCtx.OutputWriter.StdoutText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentServiceManager_PropagatesAllowlistedRuntimeEnvAndExcludesSecretsAcrossAllPlatforms()
    {
        var runtimeStore = new AgentRuntimeStateStore(isPidAlive: static _ => false);
        var controlPlane = new AgentControlPlane(runtimeStore, new AgentControlCommandStore(), new TrustedDeviceStore(), new JoinCodeStore());
        var noopRunner = new FakeServiceProcessRunner((_, _) => new ServiceProcessResult(0, string.Empty, string.Empty));

        // 1. Verify SystemServicePlatformProvider allowlists only non-secret runtime env vars and filters multiline values
        var fakeEnv = new DictionaryEnvProvider(new Dictionary<string, string?>
        {
            ["DOTRACK_HOME"] = "/srv/custom-home",
            ["DOTNET_ROOT"] = "/Users/dev/.vfox/sdks/dotnet",
            ["DOTNET_ROOT_ARM64"] = "/Users/dev/.vfox/sdks/dotnet-arm64",
            ["DOTNET_ROOT_X64"] = "/Users/dev/.vfox/sdks/dotnet-x64",
            ["DOTNET_ROOT(x86)"] = @"C:\dotnet\x86",
            ["PATH"] = "/Users/dev/.local/bin:/opt/homebrew/bin:/usr/bin:/bin",
            ["DOTRACK_MIRROR_JOIN_TOKEN"] = "dmj1_super_secret_token",
            ["GITHUB_TOKEN"] = "ghp_super_secret",
            ["AWS_SECRET_ACCESS_KEY"] = "aws_secret",
        });
        var sysPlatform = new SystemServicePlatformProvider(fakeEnv);
        var capturedSysEnv = sysPlatform.ServiceEnvironmentVariables;
        Assert.NotNull(capturedSysEnv);
        Assert.Equal("/Users/dev/.vfox/sdks/dotnet", capturedSysEnv["DOTNET_ROOT"]);
        Assert.Equal("/Users/dev/.vfox/sdks/dotnet-arm64", capturedSysEnv["DOTNET_ROOT_ARM64"]);
        Assert.Equal("/Users/dev/.vfox/sdks/dotnet-x64", capturedSysEnv["DOTNET_ROOT_X64"]);
        Assert.False(capturedSysEnv.ContainsKey("DOTRACK_MIRROR_JOIN_TOKEN"));
        Assert.False(capturedSysEnv.ContainsKey("GITHUB_TOKEN"));
        Assert.False(capturedSysEnv.ContainsKey("AWS_SECRET_ACCESS_KEY"));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal(@"C:\dotnet\x86", capturedSysEnv["DOTNET_ROOT(x86)"]);
            Assert.False(capturedSysEnv.ContainsKey("PATH"));
        }
        else
        {
            Assert.Equal("/Users/dev/.local/bin:/opt/homebrew/bin:/usr/bin:/bin", capturedSysEnv["PATH"]);
        }

        // Multiline env value must be rejected to prevent service definition injection
        var multilinePlatform = new SystemServicePlatformProvider(new DictionaryEnvProvider(new Dictionary<string, string?>
        {
            ["DOTNET_ROOT"] = "/valid/path\nExecStart=/evil",
        }));
        Assert.Null(multilinePlatform.ServiceEnvironmentVariables);

        // 2. macOS plist: includes DOTNET_ROOT*, PATH, XML-escapes special chars, excludes secrets & forbids overriding HOSTING_MODE/DOTRACK_HOME
        var macPlatform = new FakeServicePlatformProvider
        {
            Platform = ServicePlatformKind.MacOS,
            UserHomeDirectory = Path.Combine(_tempRoot, "env-mac-home"),
            CurrentProcessPath = "/Users/dev/.dotnet/tools/dotrack",
            DotrackHomeOverride = "/Users/dev/dotrack-home",
            ServiceEnvironmentVariables = new Dictionary<string, string>
            {
                ["DOTNET_ROOT"] = "/Users/dev/.vfox/sdks/dotnet",
                ["DOTNET_ROOT_ARM64"] = "/Users/dev/.vfox/sdks/dotnet & tools",
                ["PATH"] = "/Users/dev/.local/bin:/opt/homebrew/bin:/usr/bin:/bin",
                ["DOTRACK_MIRROR_HOSTING_MODE"] = "tampered",
                ["DOTRACK_HOME"] = "/tampered",
                ["DOTRACK_MIRROR_JOIN_TOKEN"] = "dmj1_secret_must_never_write",
                ["GITHUB_TOKEN"] = "ghp_must_never_write",
            },
        };
        var macManager = new AgentServiceManager(noopRunner, macPlatform, controlPlane);
        var macSpec = macManager.ResolveSpec(Path.Combine(_tempRoot, "env-mac-data"), "default");
        var plist = macManager.RenderDefinition(macSpec, new AgentServiceInstallOptions { DataDirectory = Path.Combine(_tempRoot, "env-mac-data") });
        var plistDoc = XDocument.Parse(plist);
        Assert.Equal("plist", plistDoc.Root?.Name.LocalName);
        Assert.Contains("<key>DOTRACK_MIRROR_HOSTING_MODE</key>\n    <string>service</string>", plist, StringComparison.Ordinal);
        Assert.Contains("<key>DOTRACK_HOME</key>\n    <string>/Users/dev/dotrack-home</string>", plist, StringComparison.Ordinal);
        Assert.Contains("<key>DOTNET_ROOT</key>\n    <string>/Users/dev/.vfox/sdks/dotnet</string>", plist, StringComparison.Ordinal);
        Assert.Contains("<key>DOTNET_ROOT_ARM64</key>\n    <string>/Users/dev/.vfox/sdks/dotnet &amp; tools</string>", plist, StringComparison.Ordinal);
        Assert.Contains("<key>PATH</key>\n    <string>/Users/dev/.local/bin:/opt/homebrew/bin:/usr/bin:/bin</string>", plist, StringComparison.Ordinal);
        Assert.DoesNotContain("tampered", plist, StringComparison.Ordinal);
        Assert.DoesNotContain("dmj1_secret_must_never_write", plist, StringComparison.Ordinal);
        Assert.DoesNotContain("GITHUB_TOKEN", plist, StringComparison.Ordinal);

        // 3. Linux systemd unit: escapes %, \, " and excludes secrets
        var linuxPlatform = new FakeServicePlatformProvider
        {
            Platform = ServicePlatformKind.Linux,
            UserHomeDirectory = Path.Combine(_tempRoot, "env-linux-home"),
            XdgConfigHome = Path.Combine(_tempRoot, "env-linux-xdg"),
            CurrentProcessPath = "/home/dev/.dotnet/tools/dotrack",
            ServiceEnvironmentVariables = new Dictionary<string, string>
            {
                ["DOTNET_ROOT"] = "/home/dev/.vfox/sdks/dotnet%10",
                ["PATH"] = "/home/dev/.local/bin:/usr/bin:/bin",
                ["DOTNET_ROOT(x86)"] = "/ignored-on-linux",
                ["SECRET_KEY"] = "never-written",
            },
        };
        var linuxManager = new AgentServiceManager(noopRunner, linuxPlatform, controlPlane);
        var linuxSpec = linuxManager.ResolveSpec(Path.Combine(_tempRoot, "env-linux-data"), "default");
        var unit = linuxManager.RenderDefinition(linuxSpec, new AgentServiceInstallOptions { DataDirectory = Path.Combine(_tempRoot, "env-linux-data") });
        Assert.Contains("Environment=\"DOTNET_ROOT=/home/dev/.vfox/sdks/dotnet%%10\"", unit, StringComparison.Ordinal);
        Assert.Contains("Environment=\"PATH=/home/dev/.local/bin:/usr/bin:/bin\"", unit, StringComparison.Ordinal);
        Assert.DoesNotContain("DOTNET_ROOT(x86)", unit, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_KEY", unit, StringComparison.Ordinal);

        // 4. Windows cmd launcher: includes DOTNET_ROOT*, escapes %, excludes PATH and secrets
        var winPlatform = new FakeServicePlatformProvider
        {
            Platform = ServicePlatformKind.Windows,
            UserHomeDirectory = Path.Combine(_tempRoot, "env-win-home"),
            CurrentProcessPath = @"C:\Users\dev\.dotnet\tools\dotrack.exe",
            ServiceEnvironmentVariables = new Dictionary<string, string>
            {
                ["DOTNET_ROOT"] = @"C:\sdks\dotnet%10",
                ["DOTNET_ROOT(x86)"] = @"C:\sdks\dotnet-x86",
                ["PATH"] = @"C:\Windows\System32",
                ["SECRET_TOKEN"] = "never-written",
            },
        };
        var winManager = new AgentServiceManager(noopRunner, winPlatform, controlPlane);
        var winSpec = winManager.ResolveSpec(Path.Combine(_tempRoot, "env-win-data"), "default");
        var cmd = winManager.RenderDefinition(winSpec, new AgentServiceInstallOptions { DataDirectory = Path.Combine(_tempRoot, "env-win-data") });
        Assert.Contains("set \"DOTNET_ROOT=C:\\sdks\\dotnet%%10\"", cmd, StringComparison.Ordinal);
        Assert.Contains("set \"DOTNET_ROOT(x86)=C:\\sdks\\dotnet-x86\"", cmd, StringComparison.Ordinal);
        Assert.DoesNotContain("set \"PATH=", cmd, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_TOKEN", cmd, StringComparison.Ordinal);

        // 5. MirrorServiceInstallCommand forwards profile AllowCleartextSecretFallback
        var profileStore = new MirrorProfileSettingsStore();
        var installCtx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot) { ActiveProfile = "headless" };
        profileStore.Update(installCtx.Paths.DataDirectory, "headless", static p => p with { AllowCleartextSecretFallback = true });
        var installCmd = new MirrorServiceInstallCommand(linuxManager, profileStore, new MirrorWorkspaceResolver(linuxPlatform)) { NoStart = true };
        Assert.Equal(ExitCodes.Success, await installCmd.ExecuteAsync(installCtx));
        var headlessSpec = linuxManager.ResolveSpec(installCtx.Paths.DataDirectory, "headless");
        Assert.Contains("--allow-cleartext-fallback", File.ReadAllText(headlessSpec.DefinitionPath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AgentServiceManager_ServiceStartupReadiness_FailsWithLogTailAndBlocksJoinTokenWhenServiceCrashes()
    {
        var runtimeStore = new AgentRuntimeStateStore(isPidAlive: static pid => pid == 7171);
        var controlStore = new AgentControlCommandStore();
        var trustStore = new TrustedDeviceStore();
        var joinCodeStore = new JoinCodeStore();
        var identityStore = new DeviceIdentityStore();
        var profileStore = new MirrorProfileSettingsStore();
        var controlPlane = new AgentControlPlane(runtimeStore, controlStore, trustStore, joinCodeStore);

        var platform = new FakeServicePlatformProvider
        {
            Platform = ServicePlatformKind.MacOS,
            UserHomeDirectory = Path.Combine(_tempRoot, "crash-mac-home"),
            CurrentProcessPath = "/Users/dev/.dotnet/tools/dotrack",
        };

        // Case 1: launchctl load returns 0, but launchd child immediately crashes with missing .NET runtime ->
        // InstallAsync must fail with log tail and MirrorUpCommand (-b) must NOT issue a dmj1_ join token.
        var ctx = new FakeCommandContext(OutputFormat.Json, tempRoot: _tempRoot) { ActiveProfile = "mac-crash" };
        var dataDir = ctx.Paths.DataDirectory;

        var crashRunner = new FakeServiceProcessRunner((file, args) =>
        {
            if (file == "launchctl" && args[0] == "load")
            {
                var logPath = Path.Combine(dataDir, "mirror", "logs", "agent-mac-crash.log");
                Directory.CreateDirectory(Path.GetDirectoryName(logPath)!);
                File.WriteAllText(
                    logPath,
                    "You must install .NET to run this application.\n.NET location: Not found\nDOTNET_ROOT = <not set>\n");
            }

            return new ServiceProcessResult(0, string.Empty, string.Empty);
        });

        var serviceManager = new AgentServiceManager(
            crashRunner,
            platform,
            controlPlane,
            detachedLauncher: null,
            detachedReadyTimeout: TimeSpan.FromMilliseconds(50),
            detachedPollInterval: TimeSpan.FromMilliseconds(5),
            delayAsync: static (_, _) => Task.CompletedTask,
            serviceReadyTimeout: TimeSpan.FromMilliseconds(30));

        var agentRunner = new MirrorAgentRunner(
            new FakeWebSocketConnector((_, _) => throw new InvalidOperationException("Must not connect foreground.")),
            trustStore: trustStore,
            joinCodeStore: joinCodeStore,
            runtimeStateStore: runtimeStore,
            controlCommandStore: controlStore);

        using var httpClient = new HttpClient();
        var upCmd = new MirrorUpCommand(
            new RelayHttpClient(httpClient),
            identityStore,
            profileStore,
            agentRunner,
            new ToolCapabilityProber(),
            controlPlane,
            runtimeStore,
            serviceManager,
            joinCodeStore,
            new MirrorWorkspaceResolver(platform))
        {
            Relay = "https://relay.example.com",
            AgentId = "mac-crash-node",
            Background = true,
            SkipProbe = true,
            AllowCleartextFallback = true,
        };

        Assert.Equal(ExitCodes.RuntimeError, await upCmd.ExecuteAsync(ctx));
        Assert.Contains("service_start_failed", ctx.OutputWriter.StderrText, StringComparison.Ordinal);
        Assert.Contains(".NET location: Not found", ctx.OutputWriter.StderrText, StringComparison.Ordinal);
        Assert.Contains("dotrack mirror service logs", ctx.OutputWriter.StderrText, StringComparison.Ordinal);
        Assert.Empty(joinCodeStore.ListActive(dataDir));

        using (var doc = JsonDocument.Parse(ctx.OutputWriter.StdoutText))
        {
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("service_start_failed", doc.RootElement.GetProperty("errorCode").GetString());
            Assert.False(doc.RootElement.TryGetProperty("joinToken", out _));
        }

        // Case 2: Fast-fail when a new agent instance immediately writes state=stopped (e.g. auth_failed)
        var fastFailRunner = new FakeServiceProcessRunner((file, args) =>
        {
            if (file == "launchctl" && args[0] == "load")
            {
                var logPath = Path.Combine(dataDir, "mirror", "logs", "agent-mac-crash.log");
                File.WriteAllText(logPath, "[mirror:auth_failed] Unknown agent public key\n");
                runtimeStore.Write(dataDir, new AgentRuntimeState
                {
                    Pid = 7172,
                    InstanceNonce = "fast-fail-nonce",
                    HostingMode = ControlPlaneSchema.HostingModeService,
                    AgentId = "mac-crash-node",
                    State = "stopped",
                    StartedAt = DateTimeOffset.UtcNow.ToString("O"),
                });
            }

            return new ServiceProcessResult(0, string.Empty, string.Empty);
        });
        var fastFailMgr = new AgentServiceManager(
            fastFailRunner,
            platform,
            controlPlane,
            detachedLauncher: null,
            serviceReadyTimeout: TimeSpan.FromSeconds(10),
            detachedPollInterval: TimeSpan.FromMilliseconds(5),
            delayAsync: static (_, _) => Task.CompletedTask);
        var fastFailStart = await fastFailMgr.StartAsync(dataDir, "mac-crash");
        Assert.False(fastFailStart.Ok);
        Assert.Equal("service_start_failed", fastFailStart.ErrorCode);
        Assert.Contains("exited immediately during startup", fastFailStart.Message, StringComparison.Ordinal);
        Assert.Contains("[mirror:auth_failed]", fastFailStart.Message, StringComparison.Ordinal);

        // Case 3: StartAsync succeeds and returns Pid once service reports healthy runtime
        var healthyRunner = new FakeServiceProcessRunner((file, args) =>
        {
            if (file == "launchctl" && args[0] == "load")
            {
                runtimeStore.Write(dataDir, new AgentRuntimeState
                {
                    Pid = 7171,
                    InstanceNonce = "healthy-nonce",
                    HostingMode = ControlPlaneSchema.HostingModeService,
                    AgentId = "mac-crash-node",
                    State = "connected",
                    Generation = 1,
                    StartedAt = DateTimeOffset.UtcNow.ToString("O"),
                });
            }

            return new ServiceProcessResult(0, string.Empty, string.Empty);
        });
        var healthyMgr = new AgentServiceManager(healthyRunner, platform, controlPlane);
        var healthyStart = await healthyMgr.StartAsync(dataDir, "mac-crash");
        Assert.True(healthyStart.Ok);
        Assert.True(healthyStart.Running);
        Assert.Equal(7171, healthyStart.Pid);
    }

    private static async Task<string> RunCmdAsync(string cmdPath, string rawArgs)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/d /s /c \"\"{cmdPath}\" {rawArgs}\"",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        using var proc = Process.Start(startInfo)!;
        var stdout = await proc.StandardOutput.ReadToEndAsync();
        await proc.WaitForExitAsync();
        Assert.Equal(0, proc.ExitCode);
        return stdout.Trim();
    }

    private sealed class FakeServiceProcessRunner(
        Func<string, IReadOnlyList<string>, ServiceProcessResult> handler) : IServiceProcessRunner
    {
        public Task<ServiceProcessResult> RunAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken = default)
        {
            _ = cancellationToken;
            return Task.FromResult(handler(fileName, arguments));
        }
    }

    private sealed class FakeServicePlatformProvider : IServicePlatformProvider
    {
        public ServicePlatformKind Platform { get; init; } = ServicePlatformKind.Linux;

        public string UserHomeDirectory { get; init; } = string.Empty;

        public string? XdgConfigHome { get; init; }

        public string? LocalAppDataDirectory { get; init; }

        public string? CurrentProcessPath { get; init; }

        public string? DotrackHomeOverride { get; init; }

        public string? WindowsUserId { get; init; }

        public IReadOnlyDictionary<string, string>? ServiceEnvironmentVariables { get; init; }
    }

    private sealed class DictionaryEnvProvider(IReadOnlyDictionary<string, string?> values) : IEnvironmentVariableProvider
    {
        public string? GetEnvironmentVariable(string name) =>
            values.TryGetValue(name, out var value) ? value : null;
    }
}
