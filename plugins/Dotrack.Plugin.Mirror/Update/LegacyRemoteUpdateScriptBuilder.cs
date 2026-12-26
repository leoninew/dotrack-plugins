using System.Security;
using System.Text;

namespace Dotrack.Plugin.Mirror.Update;

/// <summary>
/// Parameters describing a legacy remote host upgrade performed via detached scripts
/// when the remote agent does not yet support <c>dotrack mirror update</c>.
/// </summary>
public sealed record LegacyRemoteUpdateScriptRequest
{
    /// <summary>Unique update identifier.</summary>
    public required string UpdateId { get; init; }

    /// <summary>Normalized remote OS (<c>windows</c>, <c>macos</c>, or <c>linux</c>).</summary>
    public required string Os { get; init; }

    /// <summary>Remote runtime identifier (for example <c>win-x64</c>, <c>osx-arm64</c>, or <c>linux-x64</c>).</summary>
    public required string Rid { get; init; }

    /// <summary>Target plugin version (without leading <c>v</c>).</summary>
    public required string TargetVersion { get; init; }

    /// <summary>Relative or absolute path to the pushed archive on the remote host.</summary>
    public required string RemoteArchivePath { get; init; }

    /// <summary>Expected lowercase SHA-256 hex digest of the pushed archive.</summary>
    public required string ExpectedSha256 { get; init; }

    /// <summary>Relative or absolute temporary staging directory on the remote host.</summary>
    public required string RemoteStageDir { get; init; }

    /// <summary>Remote host binary path (for example <c>dotrack.exe</c> or <c>/opt/dotrack/dotrack</c>).</summary>
    public string? HostBinaryPath { get; init; }

    /// <summary>Remote installation application directory.</summary>
    public string? AppDirectory { get; init; }

    /// <summary>Optional symlink path for versioned macOS/Linux installations.</summary>
    public string? SymlinkPath { get; init; }

    /// <summary>Optional version root directory holding sibling versioned directories.</summary>
    public string? VersionRootDirectory { get; init; }

    /// <summary>Remote installation kind (<c>bundled_fixed</c> or <c>bundled_versioned_symlink</c>).</summary>
    public string InstallKind { get; init; } = "bundled_fixed";

    /// <summary>Remote hosting mode (<c>service</c>, <c>detached</c>, <c>foreground</c>, or <c>none</c>).</summary>
    public string HostingMode { get; init; } = "none";

    /// <summary>Platform service/task/label name, when managed by a user service.</summary>
    public string? ServiceName { get; init; }

    /// <summary>Optional LaunchAgent <c>.plist</c> path on macOS.</summary>
    public string? ServiceDefinitionPath { get; init; }

    /// <summary>Optional active profile name used for detached restart.</summary>
    public string Profile { get; init; } = "default";

    /// <summary>Optional relay URL to persist to user base config before replacing <c>defaults/config.json</c>.</summary>
    public string? MigrateRelayUrl { get; init; }

    /// <summary>When <see langword="true"/>, replaces files without restarting the background service.</summary>
    public bool NoRestart { get; init; }

    /// <summary>When <see langword="true"/>, prunes older macOS versioned bundle directories beyond the latest two.</summary>
    public bool Prune { get; init; }
}

/// <summary>
/// Builds decoupled self-update scripts and Task Scheduler XML definitions for legacy remote agents
/// that do not yet expose <c>dotrack mirror update</c>. Enforces SHA-256 verification, isolated
/// <c>DOTRACK_HOME</c> precheck before stopping services, <c>relayUrl</c> migration, backup rollback,
/// and process-tree escape across Windows, macOS, and Linux.
/// </summary>
public static class LegacyRemoteUpdateScriptBuilder
{
    /// <summary>
    /// Generates a Windows PowerShell self-update script with SHA-256 check, isolated <c>DOTRACK_HOME</c>
    /// precheck, <c>relayUrl</c> migration, exclusive lock polling, backup/rollback, and task self-cleanup.
    /// </summary>
    public static string BuildWindowsUpdaterScript(
        LegacyRemoteUpdateScriptRequest request,
        string tempTaskName,
        string remoteScriptPath,
        string remoteXmlPath)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(tempTaskName);
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteScriptPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteXmlPath);

        var stopService = string.Equals(request.HostingMode, "service", StringComparison.OrdinalIgnoreCase);
        var restartService = stopService && !request.NoRestart;
        var serviceName = string.IsNullOrWhiteSpace(request.ServiceName)
            ? $"DotrackMirrorAgent-{request.Profile}"
            : request.ServiceName!;

        var sb = new StringBuilder();
        sb.Append("$ErrorActionPreference = 'Stop'\r\n");
        sb.Append("$PSNativeCommandUseErrorActionPreference = $false\r\n");
        sb.Append($"$updateId = '{PsEscape(request.UpdateId)}'\r\n");
        sb.Append($"$tempTaskName = '{PsEscape(tempTaskName)}'\r\n");
        sb.Append($"$scriptPath = '{PsEscape(remoteScriptPath)}'\r\n");
        sb.Append($"$xmlPath = '{PsEscape(remoteXmlPath)}'\r\n");
        sb.Append($"$archiveRaw = '{PsEscape(request.RemoteArchivePath)}'\r\n");
        sb.Append("$archivePath = if ([System.IO.Path]::IsPathRooted($archiveRaw)) { $archiveRaw } else { (Resolve-Path $archiveRaw).Path }\r\n");
        sb.Append($"$expectedSha = '{PsEscape(request.ExpectedSha256.ToLowerInvariant())}'\r\n");
        sb.Append($"$stageRoot = [System.IO.Path]::GetFullPath('{PsEscape(request.RemoteStageDir)}')\r\n");
        sb.Append($"$extractDir = Join-Path $stageRoot 'extracted'\r\n");
        sb.Append($"$precheckHome = Join-Path $stageRoot 'precheck-home'\r\n");
        sb.Append($"$backupDir = Join-Path $stageRoot 'backup'\r\n");
        sb.Append($"$logFile = Join-Path $stageRoot 'update.log'\r\n");
        sb.Append($"$targetVer = '{PsEscape(request.TargetVersion)}'\r\n");
        sb.Append($"$serviceName = '{PsEscape(serviceName)}'\r\n");
        sb.Append($"$stopService = {(stopService ? "$true" : "$false")}\r\n");
        sb.Append($"$restartService = {(restartService ? "$true" : "$false")}\r\n");
        sb.Append($"$migrateRelayUrl = '{PsEscape(request.MigrateRelayUrl ?? string.Empty)}'\r\n");
        sb.Append($"$hostBinHint = '{PsEscape(request.HostBinaryPath ?? string.Empty)}'\r\n");
        sb.Append($"$appDirHint = '{PsEscape(request.AppDirectory ?? string.Empty)}'\r\n");
        sb.Append($"$serviceDefPath = '{PsEscape(request.ServiceDefinitionPath ?? string.Empty)}'\r\n");
        sb.Append("\r\n");
        sb.Append("function Write-Log([string]$msg) {\r\n");
        sb.Append("  $line = ('[{0:o}] {1}' -f (Get-Date).ToUniversalTime(), $msg)\r\n");
        sb.Append("  Add-Content -Path $logFile -Value $line -Encoding UTF8\r\n");
        sb.Append("}\r\n");
        sb.Append("function Resolve-HostBin {\r\n");
        sb.Append("  if ($hostBinHint -and (Test-Path $hostBinHint)) { return [System.IO.Path]::GetFullPath($hostBinHint) }\r\n");
        sb.Append("  if ($serviceDefPath -and (Test-Path $serviceDefPath)) {\r\n");
        sb.Append("    try {\r\n");
        sb.Append("      $defRaw = Get-Content -Raw -Path $serviceDefPath\r\n");
        sb.Append("      $m = [regex]::Match($defRaw, '(?i)\"([^\"\\r\\n]+dotrack\\.exe)\"')\r\n");
        sb.Append("      if (-not $m.Success) { $m = [regex]::Match($defRaw, '(?i)([^\\s\"\\r\\n]+dotrack\\.exe)') }\r\n");
        sb.Append("      if ($m.Success -and (Test-Path $m.Groups[1].Value)) { return [System.IO.Path]::GetFullPath($m.Groups[1].Value) }\r\n");
        sb.Append("    } catch { }\r\n");
        sb.Append("  }\r\n");
        sb.Append("  $cmd = Get-Command dotrack.exe -ErrorAction SilentlyContinue\r\n");
        sb.Append("  if (-not $cmd) { $cmd = Get-Command dotrack -ErrorAction SilentlyContinue }\r\n");
        sb.Append("  if ($cmd) { return $cmd.Source }\r\n");
        sb.Append("  throw 'Could not locate existing dotrack.exe binary on remote host.'\r\n");
        sb.Append("}\r\n");
        sb.Append("function Wait-FileUnlocked([string]$path, [int]$timeoutSec) {\r\n");
        sb.Append("  $deadline = (Get-Date).AddSeconds($timeoutSec)\r\n");
        sb.Append("  while ((Get-Date) -lt $deadline) {\r\n");
        sb.Append("    if (-not (Test-Path $path)) { return }\r\n");
        sb.Append("    try { $fs = [System.IO.File]::Open($path, 'Open', 'ReadWrite', 'None'); $fs.Close(); return } catch { Start-Sleep -Milliseconds 300 }\r\n");
        sb.Append("  }\r\n");
        sb.Append("  throw \"Timed out waiting for lock release on '$path'.\"\r\n");
        sb.Append("}\r\n");
        sb.Append("function Restore-Backup([string]$appDir, [string]$hostBin) {\r\n");
        sb.Append("  if (Test-Path (Join-Path $backupDir 'dotrack.exe')) { Copy-Item -Path (Join-Path $backupDir 'dotrack.exe') -Destination $hostBin -Force }\r\n");
        sb.Append("  foreach ($sub in @('bundled-plugins', 'defaults')) {\r\n");
        sb.Append("    $src = Join-Path $backupDir $sub; $dst = Join-Path $appDir $sub\r\n");
        sb.Append("    if (Test-Path $src) { if (Test-Path $dst) { Remove-Item -Path $dst -Recurse -Force }; Copy-Item -Path $src -Destination $dst -Recurse -Force }\r\n");
        sb.Append("  }\r\n");
        sb.Append("}\r\n");
        sb.Append("\r\n");
        sb.Append("$swapped = $false\r\n");
        sb.Append("$completed = $false\r\n");
        sb.Append("$serviceStopped = $false\r\n");
        sb.Append("$appDir = ''\r\n");
        sb.Append("$hostBin = ''\r\n");
        sb.Append("try {\r\n");
        sb.Append("  Write-Log \"Starting legacy Windows update $updateId\"\r\n");
        sb.Append("  $actualSha = (Get-FileHash -Algorithm SHA256 -Path $archivePath).Hash.ToLowerInvariant()\r\n");
        sb.Append("  if ($actualSha -ne $expectedSha) { throw \"SHA-256 mismatch: expected $expectedSha, got $actualSha\" }\r\n");
        sb.Append("  if (Test-Path $extractDir) { Remove-Item -Path $extractDir -Recurse -Force }\r\n");
        sb.Append("  New-Item -ItemType Directory -Path $extractDir -Force | Out-Null\r\n");
        sb.Append("  Expand-Archive -Path $archivePath -DestinationPath $extractDir -Force\r\n");
        sb.Append("  $stagedBin = Get-ChildItem -Path $extractDir -Filter 'dotrack.exe' -Recurse | Select-Object -First 1\r\n");
        sb.Append("  if (-not $stagedBin) { throw 'Staged archive missing dotrack.exe.' }\r\n");
        sb.Append("  $stagedRoot = $stagedBin.Directory.FullName\r\n");
        sb.Append("  # Isolated DOTRACK_HOME precheck BEFORE stopping service\r\n");
        sb.Append("  if (Test-Path $precheckHome) { Remove-Item -Path $precheckHome -Recurse -Force }\r\n");
        sb.Append("  New-Item -ItemType Directory -Path $precheckHome -Force | Out-Null\r\n");
        sb.Append("  $oldDotrackHome = $env:DOTRACK_HOME\r\n");
        sb.Append("  try {\r\n");
        sb.Append("    $env:DOTRACK_HOME = $precheckHome\r\n");
        sb.Append("    $ErrorActionPreference = 'Continue'\r\n");
        sb.Append("    & $stagedBin.FullName --version 2>&1 | Out-Null\r\n");
        sb.Append("    $verExit = $LASTEXITCODE\r\n");
        sb.Append("    $listOut = (& $stagedBin.FullName plugin list --output json 2>&1 | Out-String)\r\n");
        sb.Append("    $listExit = $LASTEXITCODE\r\n");
        sb.Append("    $ErrorActionPreference = 'Stop'\r\n");
        sb.Append("    if ($verExit -ne 0) { throw \"Staged --version precheck exited with $verExit.\" }\r\n");
        sb.Append("    if ($listExit -ne 0) { throw \"Staged plugin list precheck exited with $listExit.\" }\r\n");
        sb.Append("    if ($listOut -notmatch 'dotrack-plugin-mirror' -or $listOut -match '\"degraded\"\\s*:\\s*true|\"status\"\\s*:\\s*\"degraded\"') { throw 'Staged plugin list precheck failed.' }\r\n");
        sb.Append("  } finally {\r\n");
        sb.Append("    $env:DOTRACK_HOME = $oldDotrackHome\r\n");
        sb.Append("    if (Test-Path $precheckHome) { Remove-Item -Path $precheckHome -Recurse -Force }\r\n");
        sb.Append("  }\r\n");
        sb.Append("  $hostBin = Resolve-HostBin\r\n");
        sb.Append("  $appDir = if ($appDirHint -and (Test-Path $appDirHint)) { [System.IO.Path]::GetFullPath($appDirHint) } else { Split-Path -Parent $hostBin }\r\n");
        sb.Append("  if (-not $migrateRelayUrl) {\r\n");
        sb.Append("    $defaultsCfgPath = Join-Path $appDir 'defaults\\config.json'\r\n");
        sb.Append("    if (Test-Path $defaultsCfgPath) {\r\n");
        sb.Append("      try {\r\n");
        sb.Append("        $defJson = Get-Content -Raw -Path $defaultsCfgPath | ConvertFrom-Json\r\n");
        sb.Append("        $defRelay = $null\r\n");
        sb.Append("        if ($defJson.PSObject.Properties['mirror:relayUrl'] -and $defJson.'mirror:relayUrl') {\r\n");
        sb.Append("          $defRelay = [string]$defJson.'mirror:relayUrl'\r\n");
        sb.Append("        } elseif ($defJson.PSObject.Properties['mirror'] -and $defJson.mirror -and $defJson.mirror.PSObject.Properties['relayUrl'] -and $defJson.mirror.relayUrl) {\r\n");
        sb.Append("          $defRelay = [string]$defJson.mirror.relayUrl\r\n");
        sb.Append("        }\r\n");
        sb.Append("        if ($defRelay -and -not [string]::IsNullOrWhiteSpace($defRelay)) {\r\n");
        sb.Append("          $existingRelay = (& $hostBin config get mirror:relayUrl 2>$null | Out-String).Trim()\r\n");
        sb.Append("          if ([string]::IsNullOrWhiteSpace($existingRelay) -or $existingRelay -eq $defRelay.Trim()) {\r\n");
        sb.Append("            $migrateRelayUrl = $defRelay.Trim()\r\n");
        sb.Append("          }\r\n");
        sb.Append("        }\r\n");
        sb.Append("      } catch { }\r\n");
        sb.Append("    }\r\n");
        sb.Append("  }\r\n");
        sb.Append("  if ($migrateRelayUrl) {\r\n");
        sb.Append("    Write-Log 'Persisting mirror:relayUrl to user base config.'\r\n");
        sb.Append("    & $hostBin config set mirror:relayUrl $migrateRelayUrl --base | Out-Null\r\n");
        sb.Append("    if ($LASTEXITCODE -ne 0) { throw \"Failed to persist mirror:relayUrl (exit $LASTEXITCODE).\" }\r\n");
        sb.Append("  }\r\n");
        sb.Append("  Start-Sleep -Seconds 2\r\n");
        sb.Append("  if ($stopService) {\r\n");
        sb.Append("    Write-Log \"Stopping service '$serviceName'.\"\r\n");
        sb.Append("    $ErrorActionPreference = 'Continue'\r\n");
        sb.Append("    try { & $hostBin mirror disconnect --agent 2>&1 | Out-Null } catch { }\r\n");
        sb.Append("    try { & schtasks /End /TN $serviceName 2>&1 | Out-Null } catch { }\r\n");
        sb.Append("    $ErrorActionPreference = 'Stop'\r\n");
        sb.Append("    $serviceStopped = $true\r\n");
        sb.Append("  }\r\n");
        sb.Append("  Wait-FileUnlocked $hostBin 60\r\n");
        sb.Append("  $bundledRoot = Join-Path $appDir 'bundled-plugins'\r\n");
        sb.Append("  if (Test-Path $bundledRoot) { Get-ChildItem -Path $bundledRoot -Recurse -Filter '*.dll' | ForEach-Object { Wait-FileUnlocked $_.FullName 30 } }\r\n");
        sb.Append("  New-Item -ItemType Directory -Path $backupDir -Force | Out-Null\r\n");
        sb.Append("  if (Test-Path $hostBin) { Copy-Item -Path $hostBin -Destination (Join-Path $backupDir 'dotrack.exe') -Force }\r\n");
        sb.Append("  foreach ($sub in @('bundled-plugins', 'defaults')) {\r\n");
        sb.Append("    $src = Join-Path $appDir $sub\r\n");
        sb.Append("    if (Test-Path $src) { Copy-Item -Path $src -Destination (Join-Path $backupDir $sub) -Recurse -Force }\r\n");
        sb.Append("  }\r\n");
        sb.Append("  $swapped = $true\r\n");
        sb.Append("  Copy-Item -Path $stagedBin.FullName -Destination $hostBin -Force\r\n");
        sb.Append("  foreach ($sub in @('bundled-plugins', 'defaults')) {\r\n");
        sb.Append("    $src = Join-Path $stagedRoot $sub; $dst = Join-Path $appDir $sub\r\n");
        sb.Append("    if (Test-Path $src) { if (Test-Path $dst) { Remove-Item -Path $dst -Recurse -Force }; Copy-Item -Path $src -Destination $dst -Recurse -Force }\r\n");
        sb.Append("  }\r\n");
        sb.Append("  if ($restartService) {\r\n");
        sb.Append("    Write-Log \"Restarting service '$serviceName'.\"\r\n");
        sb.Append("    $ErrorActionPreference = 'Continue'\r\n");
        sb.Append("    $runOut = (& schtasks /Run /TN $serviceName 2>&1 | Out-String)\r\n");
        sb.Append("    $ErrorActionPreference = 'Stop'\r\n");
        sb.Append("    if ($LASTEXITCODE -ne 0) { throw \"Failed to restart service '$serviceName' (exit $LASTEXITCODE): $($runOut.Trim())\" }\r\n");
        sb.Append("  }\r\n");
        sb.Append("  $completed = $true\r\n");
        sb.Append("  Write-Log 'Legacy Windows update completed.'\r\n");
        sb.Append("} catch {\r\n");
        sb.Append("  Write-Log \"Legacy Windows update failed: $($_.Exception.Message)\"\r\n");
        sb.Append("  if ($swapped) { try { Restore-Backup $appDir $hostBin; Write-Log 'Rollback restored.' } catch { Write-Log \"Rollback failed: $($_.Exception.Message)\" } }\r\n");
        sb.Append("  if ($serviceStopped) {\r\n");
        sb.Append("    try {\r\n");
        sb.Append("      $ErrorActionPreference = 'Continue'\r\n");
        sb.Append("      $reviveOut = (& schtasks /Run /TN $serviceName 2>&1 | Out-String)\r\n");
        sb.Append("      $ErrorActionPreference = 'Stop'\r\n");
        sb.Append("      if ($LASTEXITCODE -ne 0) { Write-Log \"Failed to revive service '$serviceName' after rollback (exit $LASTEXITCODE): $($reviveOut.Trim())\" }\r\n");
        sb.Append("    } catch {\r\n");
        sb.Append("      Write-Log \"Failed to revive service '$serviceName' after rollback: $($_.Exception.Message)\"\r\n");
        sb.Append("    }\r\n");
        sb.Append("  }\r\n");
        sb.Append("} finally {\r\n");
        sb.Append("  $ErrorActionPreference = 'Continue'\r\n");
        sb.Append("  try { & schtasks /Delete /F /TN $tempTaskName 2>&1 | Out-Null } catch { }\r\n");
        sb.Append("  try { if (Test-Path $xmlPath) { Remove-Item -Path $xmlPath -Force } } catch { }\r\n");
        sb.Append("  try { if (Test-Path $scriptPath) { Remove-Item -Path $scriptPath -Force } } catch { }\r\n");
        sb.Append("  if ($completed) { try { if (Test-Path $stageRoot) { Remove-Item -Path $stageRoot -Recurse -Force } } catch { } }\r\n");
        sb.Append("}\r\n");
        return sb.ToString();
    }

    /// <summary>
    /// Generates a UTF-16 Windows Task Scheduler 1.2 XML definition running the legacy updater script headlessly.
    /// </summary>
    public static string BuildWindowsTaskXml(
        string updateId,
        string remoteScriptPath,
        string? workingDirectory = null,
        string? powerShellExecutable = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(updateId);
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteScriptPath);

        var escapedId = SecurityElement.Escape(updateId) ?? updateId;
        var escapedScript = SecurityElement.Escape(remoteScriptPath) ?? remoteScriptPath;
        var escapedWorkDir = string.IsNullOrWhiteSpace(workingDirectory)
            ? null
            : SecurityElement.Escape(workingDirectory) ?? workingDirectory;
        var rawPsExe = string.IsNullOrWhiteSpace(powerShellExecutable) ? "powershell.exe" : powerShellExecutable.Trim();
        var escapedPsExe = SecurityElement.Escape(rawPsExe) ?? rawPsExe;

        var sb = new StringBuilder();
        sb.Append("<?xml version=\"1.0\" encoding=\"UTF-16\"?>\r\n");
        sb.Append("<Task version=\"1.2\" xmlns=\"http://schemas.microsoft.com/windows/2004/02/mit/task\">\r\n");
        sb.Append("  <RegistrationInfo>\r\n");
        sb.Append($"    <Description>Dotrack Mirror Legacy Update ({escapedId})</Description>\r\n");
        sb.Append("  </RegistrationInfo>\r\n");
        sb.Append("  <Principals>\r\n");
        sb.Append("    <Principal id=\"Author\">\r\n");
        sb.Append("      <LogonType>InteractiveToken</LogonType>\r\n");
        sb.Append("      <RunLevel>LeastPrivilege</RunLevel>\r\n");
        sb.Append("    </Principal>\r\n");
        sb.Append("  </Principals>\r\n");
        sb.Append("  <Settings>\r\n");
        sb.Append("    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>\r\n");
        sb.Append("    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>\r\n");
        sb.Append("    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>\r\n");
        sb.Append("    <AllowHardTerminate>true</AllowHardTerminate>\r\n");
        sb.Append("    <StartWhenAvailable>true</StartWhenAvailable>\r\n");
        sb.Append("    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>\r\n");
        sb.Append("    <AllowStartOnDemand>true</AllowStartOnDemand>\r\n");
        sb.Append("    <Enabled>true</Enabled>\r\n");
        sb.Append("    <Hidden>true</Hidden>\r\n");
        sb.Append("    <ExecutionTimeLimit>PT10M</ExecutionTimeLimit>\r\n");
        sb.Append("    <Priority>7</Priority>\r\n");
        sb.Append("  </Settings>\r\n");
        sb.Append("  <Actions Context=\"Author\">\r\n");
        sb.Append("    <Exec>\r\n");
        sb.Append("      <Command>conhost.exe</Command>\r\n");
        sb.Append($"      <Arguments>--headless {escapedPsExe} -NoProfile -NonInteractive -ExecutionPolicy Bypass -File &quot;{escapedScript}&quot;</Arguments>\r\n");
        if (!string.IsNullOrWhiteSpace(escapedWorkDir))
        {
            sb.Append($"      <WorkingDirectory>{escapedWorkDir}</WorkingDirectory>\r\n");
        }
        sb.Append("    </Exec>\r\n");
        sb.Append("  </Actions>\r\n");
        sb.Append("</Task>\r\n");
        return sb.ToString();
    }

    /// <summary>
    /// Generates a POSIX <c>sh</c> (pure LF) decoupled self-update script for legacy macOS or Linux hosts.
    /// Includes SHA-256 verification, isolated <c>DOTRACK_HOME</c> precheck, <c>relayUrl</c> migration,
    /// backup rollback, and service/detached restart.
    /// </summary>
    public static string BuildPosixUpdateScript(LegacyRemoteUpdateScriptRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var isMac = string.Equals(request.Os, "macos", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(request.Os, "darwin", StringComparison.OrdinalIgnoreCase);
        var isVersioned = string.Equals(request.InstallKind, "bundled_versioned_symlink", StringComparison.OrdinalIgnoreCase);
        var restartService = string.Equals(request.HostingMode, "service", StringComparison.OrdinalIgnoreCase) && !request.NoRestart;
        var restartDetached = string.Equals(request.HostingMode, "detached", StringComparison.OrdinalIgnoreCase) && !request.NoRestart;
        var serviceName = string.IsNullOrWhiteSpace(request.ServiceName)
            ? (isMac ? $"io.dotrack.mirror.agent.{request.Profile}" : $"dotrack-mirror-agent-{request.Profile}.service")
            : request.ServiceName!;
        var plistPath = request.ServiceDefinitionPath ?? string.Empty;

        var sb = new StringBuilder();
        sb.Append("#!/bin/sh\n");
        sb.Append("set -eu\n");
        sb.Append($"UPDATE_ID={ShQuote(request.UpdateId)}\n");
        sb.Append($"ARCHIVE={ShQuote(request.RemoteArchivePath)}\n");
        sb.Append($"EXPECTED_SHA={ShQuote(request.ExpectedSha256.ToLowerInvariant())}\n");
        sb.Append($"STAGE_DIR={ShQuote(request.RemoteStageDir)}\n");
        sb.Append($"TARGET_VER={ShQuote(request.TargetVersion)}\n");
        sb.Append($"RID={ShQuote(request.Rid)}\n");
        sb.Append($"HOST_BIN_HINT={ShQuote(request.HostBinaryPath ?? string.Empty)}\n");
        sb.Append($"APP_DIR_HINT={ShQuote(request.AppDirectory ?? string.Empty)}\n");
        sb.Append($"SYMLINK_PATH={ShQuote(request.SymlinkPath ?? string.Empty)}\n");
        sb.Append($"VERSION_ROOT={ShQuote(request.VersionRootDirectory ?? string.Empty)}\n");
        sb.Append($"MIGRATE_RELAY={ShQuote(request.MigrateRelayUrl ?? string.Empty)}\n");
        sb.Append($"SERVICE_NAME={ShQuote(serviceName)}\n");
        sb.Append($"PLIST_PATH={ShQuote(plistPath)}\n");
        sb.Append($"PROFILE={ShQuote(request.Profile)}\n");
        sb.Append($"RESTART_SERVICE={(restartService ? "1" : "0")}\n");
        sb.Append($"RESTART_DETACHED={(restartDetached ? "1" : "0")}\n");
        sb.Append($"IS_VERSIONED={(isVersioned ? "1" : "0")}\n");
        sb.Append($"PRUNE={(request.Prune ? "1" : "0")}\n");
        sb.Append("LOG=\"$STAGE_DIR/update.log\"\n");
        sb.Append("EXTRACT=\"$STAGE_DIR/extracted\"\n");
        sb.Append("PRECHECK_HOME=\"$STAGE_DIR/precheck-home\"\n");
        sb.Append("BACKUP=\"$STAGE_DIR/backup\"\n");
        sb.Append("log() { printf '[%s] %s\\n' \"$(date -u +%Y-%m-%dT%H:%M:%SZ)\" \"$1\" >>\"$LOG\"; }\n");
        sb.Append("log \"Starting legacy POSIX update $UPDATE_ID\"\n");
        sb.Append("if command -v sha256sum >/dev/null 2>&1; then\n");
        sb.Append("  ACTUAL_SHA=$(sha256sum \"$ARCHIVE\" | awk '{print tolower($1)}')\n");
        sb.Append("elif command -v shasum >/dev/null 2>&1; then\n");
        sb.Append("  ACTUAL_SHA=$(shasum -a 256 \"$ARCHIVE\" | awk '{print tolower($1)}')\n");
        sb.Append("else\n");
        sb.Append("  log 'Missing sha256sum/shasum tool'\n");
        sb.Append("  exit 1\n");
        sb.Append("fi\n");
        sb.Append("[ \"$ACTUAL_SHA\" = \"$EXPECTED_SHA\" ] || { log \"SHA-256 mismatch: $ACTUAL_SHA\"; exit 1; }\n");
        sb.Append("rm -rf \"$EXTRACT\" \"$PRECHECK_HOME\" \"$BACKUP\"\n");
        sb.Append("mkdir -p \"$EXTRACT\" \"$PRECHECK_HOME\"\n");
        sb.Append("tar -xzf \"$ARCHIVE\" -C \"$EXTRACT\"\n");
        sb.Append("STAGED_BIN=$(find \"$EXTRACT\" -maxdepth 3 -type f -name dotrack | head -n 1)\n");
        sb.Append("[ -n \"$STAGED_BIN\" ] || { log 'Staged archive missing dotrack binary'; exit 1; }\n");
        sb.Append("STAGED_ROOT=$(dirname \"$STAGED_BIN\")\n");
        sb.Append("chmod 0755 \"$STAGED_BIN\"\n");
        if (isMac)
        {
            sb.Append("xattr -dr com.apple.quarantine \"$STAGED_ROOT\" >>\"$LOG\" 2>&1 || true\n");
        }
        sb.Append("# Isolated DOTRACK_HOME precheck BEFORE stopping service\n");
        sb.Append("DOTRACK_HOME=\"$PRECHECK_HOME\" \"$STAGED_BIN\" --version >>\"$LOG\" 2>&1\n");
        sb.Append("LIST_OUT=$(DOTRACK_HOME=\"$PRECHECK_HOME\" \"$STAGED_BIN\" plugin list --output json 2>&1)\n");
        sb.Append("printf '%s' \"$LIST_OUT\" | grep -q 'dotrack-plugin-mirror' || { log 'Precheck missing dotrack-plugin-mirror'; exit 1; }\n");
        sb.Append("printf '%s' \"$LIST_OUT\" | grep -qi '\"degraded\"' && { log 'Precheck reported degraded plugin'; exit 1; }\n");
        sb.Append("rm -rf \"$PRECHECK_HOME\"\n");
        sb.Append("if [ -n \"$HOST_BIN_HINT\" ] && [ -e \"$HOST_BIN_HINT\" ]; then\n");
        sb.Append("  OLD_BIN=\"$HOST_BIN_HINT\"\n");
        sb.Append("else\n");
        sb.Append("  OLD_BIN=$(command -v dotrack || true)\n");
        sb.Append("fi\n");
        sb.Append("[ -n \"$OLD_BIN\" ] || { log 'Could not locate existing dotrack binary'; exit 1; }\n");
        sb.Append("REAL_OLD_BIN=\"$OLD_BIN\"\n");
        sb.Append("if command -v python3 >/dev/null 2>&1; then\n");
        sb.Append("  REAL_OLD_BIN=$(python3 -c 'import os,sys; print(os.path.realpath(sys.argv[1]))' \"$OLD_BIN\" 2>/dev/null || printf '%s' \"$OLD_BIN\")\n");
        sb.Append("elif readlink -f \"$OLD_BIN\" >/dev/null 2>&1; then\n");
        sb.Append("  REAL_OLD_BIN=$(readlink -f \"$OLD_BIN\")\n");
        sb.Append("elif command -v perl >/dev/null 2>&1; then\n");
        sb.Append("  REAL_OLD_BIN=$(perl -MCwd=abs_path -e 'my $p = abs_path(shift); print $p if defined $p;' \"$OLD_BIN\" 2>/dev/null || printf '%s' \"$OLD_BIN\")\n");
        sb.Append("fi\n");
        sb.Append("if [ -n \"$REAL_OLD_BIN\" ] && [ -e \"$REAL_OLD_BIN\" ]; then\n");
        sb.Append("  if [ -z \"$SYMLINK_PATH\" ] && [ -L \"$OLD_BIN\" ]; then\n");
        sb.Append("    SYMLINK_PATH=\"$OLD_BIN\"\n");
        sb.Append("  fi\n");
        sb.Append("  OLD_BIN=\"$REAL_OLD_BIN\"\n");
        sb.Append("fi\n");
        sb.Append("OLD_APP_DIR=${APP_DIR_HINT:-$(dirname \"$OLD_BIN\")}\n");
        sb.Append("if [ -z \"$MIGRATE_RELAY\" ] && [ -f \"$OLD_APP_DIR/defaults/config.json\" ]; then\n");
        sb.Append("  DEF_RELAY=\"\"\n");
        sb.Append("  if command -v python3 >/dev/null 2>&1; then\n");
        sb.Append("    DEF_RELAY=$(python3 -c 'import json,sys; d=json.load(open(sys.argv[1], encoding=\"utf-8\")); v=d.get(\"mirror:relayUrl\") or (d.get(\"mirror\") or {}).get(\"relayUrl\") or \"\"; print(v.strip() if isinstance(v,str) else \"\")' \"$OLD_APP_DIR/defaults/config.json\" 2>/dev/null || true)\n");
        sb.Append("  else\n");
        sb.Append("    DEF_RELAY=$(sed -n 's/.*\"mirror:relayUrl\"[[:space:]]*:[[:space:]]*\"\\([^\"]*\\)\".*/\\1/p; s/.*\"relayUrl\"[[:space:]]*:[[:space:]]*\"\\([^\"]*\\)\".*/\\1/p' \"$OLD_APP_DIR/defaults/config.json\" | head -n 1 || true)\n");
        sb.Append("  fi\n");
        sb.Append("  if [ -n \"$DEF_RELAY\" ]; then\n");
        sb.Append("    CUR_RELAY=$(\"$OLD_BIN\" config get mirror:relayUrl 2>/dev/null | head -n 1 | tr -d '\\r' || true)\n");
        sb.Append("    if [ -z \"$CUR_RELAY\" ] || [ \"$CUR_RELAY\" = \"$DEF_RELAY\" ]; then\n");
        sb.Append("      MIGRATE_RELAY=\"$DEF_RELAY\"\n");
        sb.Append("    fi\n");
        sb.Append("  fi\n");
        sb.Append("fi\n");
        sb.Append("if [ -n \"$MIGRATE_RELAY\" ]; then\n");
        sb.Append("  \"$OLD_BIN\" config set mirror:relayUrl \"$MIGRATE_RELAY\" --base >>\"$LOG\" 2>&1\n");
        sb.Append("fi\n");
        sb.Append("sleep 1\n");
        sb.Append("mkdir -p \"$BACKUP\"\n");
        sb.Append("TARGET_BIN=\"$OLD_BIN\"\n");
        sb.Append("NEW_DIR=\"\"\n");
        sb.Append("if [ \"$IS_VERSIONED\" = \"1\" ] && [ -n \"$VERSION_ROOT\" ]; then\n");
        sb.Append("  NEW_DIR=\"$VERSION_ROOT/dotrack-plugin-mirror-$TARGET_VER-$RID\"\n");
        sb.Append("fi\n");
        sb.Append("if [ \"$IS_VERSIONED\" = \"1\" ] && [ -n \"$NEW_DIR\" ] && [ \"$NEW_DIR\" != \"$OLD_APP_DIR\" ]; then\n");
        sb.Append("  rm -rf \"$NEW_DIR\"\n");
        sb.Append("  cp -R \"$STAGED_ROOT\" \"$NEW_DIR\"\n");
        sb.Append("  chmod 0755 \"$NEW_DIR/dotrack\"\n");
        sb.Append("  TARGET_BIN=\"$NEW_DIR/dotrack\"\n");
        if (isMac)
        {
            sb.Append("  xattr -dr com.apple.quarantine \"$NEW_DIR\" >>\"$LOG\" 2>&1 || true\n");
        }
        sb.Append("  if [ -n \"$SYMLINK_PATH\" ]; then\n");
        sb.Append("    ln -sfn \"$TARGET_BIN\" \"$SYMLINK_PATH\"\n");
        sb.Append("  fi\n");
        if (isMac)
        {
            sb.Append("  if [ -n \"$PLIST_PATH\" ] && [ -f \"$PLIST_PATH\" ]; then\n");
            sb.Append("    cp \"$PLIST_PATH\" \"$BACKUP/agent.plist\"\n");
            sb.Append("    sed \"s|$OLD_APP_DIR|$NEW_DIR|g\" \"$BACKUP/agent.plist\" >\"$PLIST_PATH.tmp\"\n");
            sb.Append("    if plutil -lint \"$PLIST_PATH.tmp\" >>\"$LOG\" 2>&1; then\n");
            sb.Append("      mv -f \"$PLIST_PATH.tmp\" \"$PLIST_PATH\"\n");
            sb.Append("    else\n");
            sb.Append("      rm -f \"$PLIST_PATH.tmp\"\n");
            sb.Append("      cp \"$BACKUP/agent.plist\" \"$PLIST_PATH\"\n");
            sb.Append("      [ -n \"$SYMLINK_PATH\" ] && ln -sfn \"$OLD_BIN\" \"$SYMLINK_PATH\" || true\n");
            sb.Append("      log 'plutil -lint failed; rolled back plist and symlink'\n");
            sb.Append("      exit 1\n");
            sb.Append("    fi\n");
            sb.Append("  fi\n");
        }
        else
        {
            sb.Append("  UNIT_PATH=\"$HOME/.config/systemd/user/$SERVICE_NAME\"\n");
            sb.Append("  if [ -n \"$SERVICE_NAME\" ] && [ -f \"$UNIT_PATH\" ] && [ \"$OLD_APP_DIR\" != \"$NEW_DIR\" ]; then\n");
            sb.Append("    cp \"$UNIT_PATH\" \"$BACKUP/agent.service\"\n");
            sb.Append("    sed \"s|$OLD_APP_DIR|$NEW_DIR|g\" \"$BACKUP/agent.service\" >\"$UNIT_PATH.tmp\"\n");
            sb.Append("    mv -f \"$UNIT_PATH.tmp\" \"$UNIT_PATH\"\n");
            sb.Append("    if ! systemctl --user daemon-reload >>\"$LOG\" 2>&1; then\n");
            sb.Append("      cp \"$BACKUP/agent.service\" \"$UNIT_PATH\" || true\n");
            sb.Append("      [ -n \"$SYMLINK_PATH\" ] && ln -sfn \"$OLD_BIN\" \"$SYMLINK_PATH\" || true\n");
            sb.Append("      systemctl --user daemon-reload >>\"$LOG\" 2>&1 || true\n");
            sb.Append("      log 'systemctl --user daemon-reload failed; rolled back unit and symlink'\n");
            sb.Append("      exit 1\n");
            sb.Append("    fi\n");
            sb.Append("  fi\n");
        }
        sb.Append("  if [ \"$PRUNE\" = \"1\" ] && [ -n \"$VERSION_ROOT\" ]; then\n");
        sb.Append("    KEEP_COUNT=0\n");
        sb.Append("    for d in $(ls -1dt \"$VERSION_ROOT\"/dotrack-plugin-mirror-*-\"$RID\" 2>/dev/null || true); do\n");
        sb.Append("      [ -d \"$d\" ] || continue\n");
        sb.Append("      KEEP_COUNT=$((KEEP_COUNT + 1))\n");
        sb.Append("      if [ \"$KEEP_COUNT\" -gt 2 ] && [ \"$d\" != \"$NEW_DIR\" ]; then\n");
        sb.Append("        rm -rf \"$d\" || true\n");
        sb.Append("      fi\n");
        sb.Append("    done\n");
        sb.Append("  fi\n");
        sb.Append("else\n");
        sb.Append("  cp -f \"$OLD_BIN\" \"$BACKUP/dotrack\"\n");
        sb.Append("  [ -d \"$OLD_APP_DIR/bundled-plugins\" ] && cp -R \"$OLD_APP_DIR/bundled-plugins\" \"$BACKUP/bundled-plugins\" || true\n");
        sb.Append("  [ -d \"$OLD_APP_DIR/defaults\" ] && cp -R \"$OLD_APP_DIR/defaults\" \"$BACKUP/defaults\" || true\n");
        sb.Append("  rollback() {\n");
        sb.Append("    log 'Swapping failed; restoring backup'\n");
        sb.Append("    [ -f \"$BACKUP/dotrack\" ] && cp -f \"$BACKUP/dotrack\" \"$OLD_BIN.rb\" && chmod 0755 \"$OLD_BIN.rb\" && mv -f \"$OLD_BIN.rb\" \"$OLD_BIN\" || true\n");
        sb.Append("    [ -d \"$BACKUP/bundled-plugins\" ] && rm -rf \"$OLD_APP_DIR/bundled-plugins\" && cp -R \"$BACKUP/bundled-plugins\" \"$OLD_APP_DIR/bundled-plugins\" || true\n");
        sb.Append("    [ -d \"$BACKUP/defaults\" ] && rm -rf \"$OLD_APP_DIR/defaults\" && cp -R \"$BACKUP/defaults\" \"$OLD_APP_DIR/defaults\" || true\n");
        sb.Append("  }\n");
        sb.Append("  do_swap() {\n");
        sb.Append("    cp -f \"$STAGED_BIN\" \"$OLD_BIN.new\" || return 1\n");
        sb.Append("    chmod 0755 \"$OLD_BIN.new\" || return 1\n");
        sb.Append("    mv -f \"$OLD_BIN.new\" \"$OLD_BIN\" || return 1\n");
        sb.Append("    for sub in bundled-plugins defaults; do\n");
        sb.Append("      if [ -d \"$STAGED_ROOT/$sub\" ]; then\n");
        sb.Append("        rm -rf \"$OLD_APP_DIR/.$sub.new\" || return 1\n");
        sb.Append("        cp -R \"$STAGED_ROOT/$sub\" \"$OLD_APP_DIR/.$sub.new\" || return 1\n");
        sb.Append("        rm -rf \"$OLD_APP_DIR/$sub\" || return 1\n");
        sb.Append("        mv \"$OLD_APP_DIR/.$sub.new\" \"$OLD_APP_DIR/$sub\" || return 1\n");
        sb.Append("      fi\n");
        sb.Append("    done\n");
        sb.Append("  }\n");
        sb.Append("  if ! do_swap; then\n");
        sb.Append("    rollback\n");
        sb.Append("    exit 1\n");
        sb.Append("  fi\n");
        sb.Append("fi\n");

        if (isMac)
        {
            sb.Append("if [ \"$RESTART_SERVICE\" = \"1\" ] && [ -n \"$PLIST_PATH\" ] && [ -f \"$PLIST_PATH\" ]; then\n");
            sb.Append("  UID_NUM=$(id -u)\n");
            sb.Append("  launchctl bootout \"gui/$UID_NUM\" \"$PLIST_PATH\" >>\"$LOG\" 2>&1 || true\n");
            sb.Append("  sleep 1\n");
            sb.Append("  if ! launchctl bootstrap \"gui/$UID_NUM\" \"$PLIST_PATH\" >>\"$LOG\" 2>&1; then\n");
            sb.Append("    launchctl unload -w \"$PLIST_PATH\" >>\"$LOG\" 2>&1 || true\n");
            sb.Append("    launchctl load -w \"$PLIST_PATH\" >>\"$LOG\" 2>&1 || true\n");
            sb.Append("  fi\n");
            sb.Append("  launchctl kickstart -k \"gui/$UID_NUM/$SERVICE_NAME\" >>\"$LOG\" 2>&1 || true\n");
            sb.Append("elif [ \"$RESTART_DETACHED\" = \"1\" ]; then\n");
            sb.Append("  \"$TARGET_BIN\" mirror disconnect --agent >>\"$LOG\" 2>&1 || true\n");
            sb.Append("  sleep 1\n");
            sb.Append("  \"$TARGET_BIN\" --profile \"$PROFILE\" mirror up -b --no-join-code --skip-probe >>\"$LOG\" 2>&1\n");
            sb.Append("fi\n");
        }
        else
        {
            sb.Append("if [ \"$RESTART_SERVICE\" = \"1\" ]; then\n");
            sb.Append("  systemctl --user restart \"$SERVICE_NAME\" >>\"$LOG\" 2>&1\n");
            sb.Append("elif [ \"$RESTART_DETACHED\" = \"1\" ]; then\n");
            sb.Append("  \"$TARGET_BIN\" mirror disconnect --agent >>\"$LOG\" 2>&1 || true\n");
            sb.Append("  sleep 1\n");
            sb.Append("  \"$TARGET_BIN\" --profile \"$PROFILE\" mirror up -b --no-join-code --skip-probe >>\"$LOG\" 2>&1\n");
            sb.Append("fi\n");
        }

        sb.Append("log 'Legacy POSIX update completed.'\n");
        sb.Append("rm -rf \"$STAGE_DIR\" || rm -f \"$0\" || true\n");
        return sb.ToString();
    }

    /// <summary>
    /// Generates a lightweight Windows PowerShell script that restarts a running agent service
    /// asynchronously in a detached scheduled task (used after legacy Route B plugin delegation).
    /// </summary>
    public static string BuildWindowsDetachedRestartScript(
        string updateId,
        string tempTaskName,
        string remoteScriptPath,
        string remoteXmlPath,
        string serviceName,
        string remoteStageDir,
        string? hostBinaryPath = null,
        string? serviceDefinitionPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(updateId);
        ArgumentException.ThrowIfNullOrWhiteSpace(tempTaskName);
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteScriptPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteXmlPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteStageDir);

        var sb = new StringBuilder();
        sb.Append("$ErrorActionPreference = 'Stop'\r\n");
        sb.Append("$PSNativeCommandUseErrorActionPreference = $false\r\n");
        sb.Append($"$tempTaskName = '{PsEscape(tempTaskName)}'\r\n");
        sb.Append($"$scriptPath = '{PsEscape(remoteScriptPath)}'\r\n");
        sb.Append($"$xmlPath = '{PsEscape(remoteXmlPath)}'\r\n");
        sb.Append($"$stageRoot = [System.IO.Path]::GetFullPath('{PsEscape(remoteStageDir)}')\r\n");
        sb.Append($"$serviceName = '{PsEscape(serviceName)}'\r\n");
        sb.Append($"$hostBinHint = '{PsEscape(hostBinaryPath ?? string.Empty)}'\r\n");
        sb.Append($"$serviceDefPath = '{PsEscape(serviceDefinitionPath ?? string.Empty)}'\r\n");
        sb.Append("$logFile = Join-Path $stageRoot 'restart.log'\r\n");
        sb.Append("function Write-Log([string]$msg) {\r\n");
        sb.Append("  Add-Content -Path $logFile -Value ('[{0:o}] {1}' -f (Get-Date).ToUniversalTime(), $msg) -Encoding UTF8\r\n");
        sb.Append("}\r\n");
        sb.Append("function Resolve-HostBin {\r\n");
        sb.Append("  if ($hostBinHint -and (Test-Path $hostBinHint)) { return [System.IO.Path]::GetFullPath($hostBinHint) }\r\n");
        sb.Append("  if ($serviceDefPath -and (Test-Path $serviceDefPath)) {\r\n");
        sb.Append("    try {\r\n");
        sb.Append("      $defRaw = Get-Content -Raw -Path $serviceDefPath\r\n");
        sb.Append("      $m = [regex]::Match($defRaw, '(?i)\"([^\"\\r\\n]+dotrack\\.exe)\"')\r\n");
        sb.Append("      if (-not $m.Success) { $m = [regex]::Match($defRaw, '(?i)([^\\s\"\\r\\n]+dotrack\\.exe)') }\r\n");
        sb.Append("      if ($m.Success -and (Test-Path $m.Groups[1].Value)) { return [System.IO.Path]::GetFullPath($m.Groups[1].Value) }\r\n");
        sb.Append("    } catch { }\r\n");
        sb.Append("  }\r\n");
        sb.Append("  $cmd = Get-Command dotrack.exe -ErrorAction SilentlyContinue\r\n");
        sb.Append("  if (-not $cmd) { $cmd = Get-Command dotrack -ErrorAction SilentlyContinue }\r\n");
        sb.Append("  if ($cmd) { return $cmd.Source }\r\n");
        sb.Append("  return $null\r\n");
        sb.Append("}\r\n");
        sb.Append("$completed = $false\r\n");
        sb.Append("try {\r\n");
        sb.Append($"  Write-Log 'Starting detached Windows service restart for update {PsEscape(updateId)}.'\r\n");
        sb.Append("  Start-Sleep -Seconds 2\r\n");
        sb.Append("  $hostBin = Resolve-HostBin\r\n");
        sb.Append("  $ErrorActionPreference = 'Continue'\r\n");
        sb.Append("  if ($hostBin) { try { & $hostBin mirror disconnect --agent 2>&1 | Out-Null } catch { } }\r\n");
        sb.Append("  try { & schtasks /End /TN $serviceName 2>&1 | Out-Null } catch { }\r\n");
        sb.Append("  Start-Sleep -Seconds 1\r\n");
        sb.Append("  $runOut = (& schtasks /Run /TN $serviceName 2>&1 | Out-String)\r\n");
        sb.Append("  $ErrorActionPreference = 'Stop'\r\n");
        sb.Append("  if ($LASTEXITCODE -ne 0) { throw \"Failed to restart service '$serviceName' (exit $LASTEXITCODE): $($runOut.Trim())\" }\r\n");
        sb.Append("  $completed = $true\r\n");
        sb.Append("  Write-Log 'Detached Windows service restart completed.'\r\n");
        sb.Append("} catch {\r\n");
        sb.Append("  Write-Log \"Detached Windows service restart failed: $($_.Exception.Message)\"\r\n");
        sb.Append("} finally {\r\n");
        sb.Append("  $ErrorActionPreference = 'Continue'\r\n");
        sb.Append("  try { & schtasks /Delete /F /TN $tempTaskName 2>&1 | Out-Null } catch { }\r\n");
        sb.Append("  try { if (Test-Path $xmlPath) { Remove-Item -Path $xmlPath -Force } } catch { }\r\n");
        sb.Append("  try { if (Test-Path $scriptPath) { Remove-Item -Path $scriptPath -Force } } catch { }\r\n");
        sb.Append("  if ($completed) { try { if (Test-Path $stageRoot) { Remove-Item -Path $stageRoot -Recurse -Force } } catch { } }\r\n");
        sb.Append("}\r\n");
        return sb.ToString();
    }

    /// <summary>
    /// Generates a pure-LF POSIX <c>sh</c> script that restarts a running agent service or detached process
    /// asynchronously in a detached session (used after legacy Route B plugin delegation).
    /// </summary>
    public static string BuildPosixDetachedRestartScript(
        string updateId,
        string os,
        string hostingMode,
        string? serviceName,
        string? serviceDefinitionPath,
        string profile,
        string remoteStageDir,
        string? hostBinaryPath = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(updateId);
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteStageDir);

        var isMac = string.Equals(os, "macos", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(os, "darwin", StringComparison.OrdinalIgnoreCase);
        var restartService = string.Equals(hostingMode, "service", StringComparison.OrdinalIgnoreCase);
        var restartDetached = string.Equals(hostingMode, "detached", StringComparison.OrdinalIgnoreCase);
        var effectiveServiceName = string.IsNullOrWhiteSpace(serviceName)
            ? (isMac ? $"io.dotrack.mirror.agent.{profile}" : $"dotrack-mirror-agent-{profile}.service")
            : serviceName!;

        var sb = new StringBuilder();
        sb.Append("#!/bin/sh\n");
        sb.Append("set -eu\n");
        sb.Append($"STAGE_DIR={ShQuote(remoteStageDir)}\n");
        sb.Append("case \"$STAGE_DIR\" in /*) ;; *) STAGE_DIR=$(cd \"$(dirname \"$0\")\" && pwd) ;; esac\n");
        sb.Append($"SERVICE_NAME={ShQuote(effectiveServiceName)}\n");
        sb.Append($"PLIST_PATH={ShQuote(serviceDefinitionPath ?? string.Empty)}\n");
        sb.Append($"PROFILE={ShQuote(string.IsNullOrWhiteSpace(profile) ? "default" : profile)}\n");
        sb.Append($"HOST_BIN_HINT={ShQuote(hostBinaryPath ?? string.Empty)}\n");
        sb.Append($"RESTART_SERVICE={(restartService ? "1" : "0")}\n");
        sb.Append($"RESTART_DETACHED={(restartDetached ? "1" : "0")}\n");
        sb.Append("LOG=\"$STAGE_DIR/restart.log\"\n");
        sb.Append("log() { printf '[%s] %s\\n' \"$(date -u +%Y-%m-%dT%H:%M:%SZ)\" \"$1\" >>\"$LOG\"; }\n");
        sb.Append($"log {ShQuote($"Starting detached POSIX agent restart for update {updateId}.")}\n");
        sb.Append("sleep 1\n");
        sb.Append("HOST_BIN=\"$HOST_BIN_HINT\"\n");
        sb.Append("if [ -z \"$HOST_BIN\" ] || [ ! -e \"$HOST_BIN\" ]; then HOST_BIN=$(command -v dotrack || true); fi\n");
        if (isMac)
        {
            sb.Append("if [ \"$RESTART_SERVICE\" = \"1\" ] && [ -n \"$PLIST_PATH\" ] && [ -f \"$PLIST_PATH\" ]; then\n");
            sb.Append("  UID_NUM=$(id -u)\n");
            sb.Append("  launchctl bootout \"gui/$UID_NUM\" \"$PLIST_PATH\" >>\"$LOG\" 2>&1 || true\n");
            sb.Append("  sleep 1\n");
            sb.Append("  if ! launchctl bootstrap \"gui/$UID_NUM\" \"$PLIST_PATH\" >>\"$LOG\" 2>&1; then\n");
            sb.Append("    launchctl unload -w \"$PLIST_PATH\" >>\"$LOG\" 2>&1 || true\n");
            sb.Append("    launchctl load -w \"$PLIST_PATH\" >>\"$LOG\" 2>&1 || true\n");
            sb.Append("  fi\n");
            sb.Append("  launchctl kickstart -k \"gui/$UID_NUM/$SERVICE_NAME\" >>\"$LOG\" 2>&1 || true\n");
            sb.Append("elif [ \"$RESTART_DETACHED\" = \"1\" ] && [ -n \"$HOST_BIN\" ]; then\n");
            sb.Append("  \"$HOST_BIN\" mirror disconnect --agent >>\"$LOG\" 2>&1 || true\n");
            sb.Append("  sleep 1\n");
            sb.Append("  \"$HOST_BIN\" --profile \"$PROFILE\" mirror up -b --no-join-code --skip-probe >>\"$LOG\" 2>&1\n");
            sb.Append("fi\n");
        }
        else
        {
            sb.Append("if [ \"$RESTART_SERVICE\" = \"1\" ]; then\n");
            sb.Append("  systemctl --user restart \"$SERVICE_NAME\" >>\"$LOG\" 2>&1\n");
            sb.Append("elif [ \"$RESTART_DETACHED\" = \"1\" ] && [ -n \"$HOST_BIN\" ]; then\n");
            sb.Append("  \"$HOST_BIN\" mirror disconnect --agent >>\"$LOG\" 2>&1 || true\n");
            sb.Append("  sleep 1\n");
            sb.Append("  \"$HOST_BIN\" --profile \"$PROFILE\" mirror up -b --no-join-code --skip-probe >>\"$LOG\" 2>&1\n");
            sb.Append("fi\n");
        }

        sb.Append("log 'Detached POSIX agent restart completed.'\n");
        sb.Append("rm -rf \"$STAGE_DIR\" || rm -f \"$0\" || true\n");
        return sb.ToString();
    }

    /// <summary>
    /// Returns the POSIX command arguments that launch <paramref name="remoteScriptPath"/> in a detached
    /// session using a 4-tier fallback (<c>setsid</c> -> <c>python3</c> -> <c>perl</c> -> <c>nohup</c>).
    /// </summary>
    public static IReadOnlyList<string> BuildPosixDetachedLaunchArgv(string remoteScriptPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(remoteScriptPath);
        var quoted = ShQuote(remoteScriptPath);
        var command =
            $"if command -v setsid >/dev/null 2>&1; then setsid /bin/sh {quoted} >/dev/null 2>&1 & " +
            $"elif command -v python3 >/dev/null 2>&1; then python3 -c \"import subprocess,sys; subprocess.Popen(['/bin/sh', sys.argv[1]], stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, start_new_session=True)\" {quoted}; " +
            $"elif command -v perl >/dev/null 2>&1; then perl -MPOSIX -e 'fork() and exit; POSIX::setsid(); open STDIN,\"</dev/null\"; open STDOUT,\">/dev/null\"; open STDERR,\">/dev/null\"; exec(\"/bin/sh\", $ARGV[0]);' {quoted}; " +
            $"else nohup /bin/sh {quoted} >/dev/null 2>&1 & fi";
        return ["/bin/sh", "-c", command];
    }

    private static string PsEscape(string value) => value.Replace("'", "''", StringComparison.Ordinal);

    private static string ShQuote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
}
