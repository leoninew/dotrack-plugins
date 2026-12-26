$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$updateId = '{{UPDATE_ID}}'
$tempTaskName = '{{TEMP_TASK_NAME}}'
$scriptPath = '{{SCRIPT_PATH}}'
$xmlPath = '{{XML_PATH}}'
$archiveRaw = '{{REMOTE_ARCHIVE_PATH}}'
$archivePath = if ([System.IO.Path]::IsPathRooted($archiveRaw)) { $archiveRaw } else { (Resolve-Path $archiveRaw).Path }
$expectedSha = '{{EXPECTED_SHA256}}'
$stageRoot = [System.IO.Path]::GetFullPath('{{REMOTE_STAGE_DIR}}')
$extractDir = Join-Path $stageRoot 'extracted'
$precheckHome = Join-Path $stageRoot 'precheck-home'
$backupDir = Join-Path $stageRoot 'backup'
$logFile = Join-Path $stageRoot 'update.log'
$targetVer = '{{TARGET_VERSION}}'
$serviceName = '{{SERVICE_NAME}}'
$stopService = {{STOP_SERVICE}}
$restartService = {{RESTART_SERVICE}}
$migrateRelayUrl = '{{MIGRATE_RELAY_URL}}'
$hostBinHint = '{{HOST_BIN_HINT}}'
$appDirHint = '{{APP_DIR_HINT}}'
$serviceDefPath = '{{SERVICE_DEF_PATH}}'

function Write-Log([string]$msg) {
  $line = ('[{0:o}] {1}' -f (Get-Date).ToUniversalTime(), $msg)
  Add-Content -Path $logFile -Value $line -Encoding UTF8
}
function Resolve-HostBin {
  if ($hostBinHint -and (Test-Path $hostBinHint)) { return [System.IO.Path]::GetFullPath($hostBinHint) }
  if ($serviceDefPath -and (Test-Path $serviceDefPath)) {
    try {
      $defRaw = Get-Content -Raw -Path $serviceDefPath
      $m = [regex]::Match($defRaw, '(?i)"([^"\r\n]+dotrack\.exe)"')
      if (-not $m.Success) { $m = [regex]::Match($defRaw, '(?i)([^\s"\r\n]+dotrack\.exe)') }
      if ($m.Success -and (Test-Path $m.Groups[1].Value)) { return [System.IO.Path]::GetFullPath($m.Groups[1].Value) }
    } catch { }
  }
  $cmd = Get-Command dotrack.exe -ErrorAction SilentlyContinue
  if (-not $cmd) { $cmd = Get-Command dotrack -ErrorAction SilentlyContinue }
  if ($cmd) { return $cmd.Source }
  throw 'Could not locate existing dotrack.exe binary on remote host.'
}
function Wait-FileUnlocked([string]$path, [int]$timeoutSec) {
  $deadline = (Get-Date).AddSeconds($timeoutSec)
  while ((Get-Date) -lt $deadline) {
    if (-not (Test-Path $path)) { return }
    try { $fs = [System.IO.File]::Open($path, 'Open', 'ReadWrite', 'None'); $fs.Close(); return } catch { Start-Sleep -Milliseconds 300 }
  }
  throw "Timed out waiting for lock release on '$path'."
}
function Restore-Backup([string]$appDir, [string]$hostBin) {
  if (Test-Path (Join-Path $backupDir 'dotrack.exe')) { Copy-Item -Path (Join-Path $backupDir 'dotrack.exe') -Destination $hostBin -Force }
  foreach ($sub in @('bundled-plugins', 'defaults')) {
    $src = Join-Path $backupDir $sub; $dst = Join-Path $appDir $sub
    if (Test-Path $src) { if (Test-Path $dst) { Remove-Item -Path $dst -Recurse -Force }; Copy-Item -Path $src -Destination $dst -Recurse -Force }
  }
}

$swapped = $false
$completed = $false
$serviceStopped = $false
$appDir = ''
$hostBin = ''
try {
  Write-Log "Starting legacy Windows update $updateId"
  $actualSha = (Get-FileHash -Algorithm SHA256 -Path $archivePath).Hash.ToLowerInvariant()
  if ($actualSha -ne $expectedSha) { throw "SHA-256 mismatch: expected $expectedSha, got $actualSha" }
  if (Test-Path $extractDir) { Remove-Item -Path $extractDir -Recurse -Force }
  New-Item -ItemType Directory -Path $extractDir -Force | Out-Null
  Expand-Archive -Path $archivePath -DestinationPath $extractDir -Force
  $stagedBin = Get-ChildItem -Path $extractDir -Filter 'dotrack.exe' -Recurse | Select-Object -First 1
  if (-not $stagedBin) { throw 'Staged archive missing dotrack.exe.' }
  $stagedRoot = $stagedBin.Directory.FullName
  # Isolated DOTRACK_HOME precheck BEFORE stopping service
  if (Test-Path $precheckHome) { Remove-Item -Path $precheckHome -Recurse -Force }
  New-Item -ItemType Directory -Path $precheckHome -Force | Out-Null
  $oldDotrackHome = $env:DOTRACK_HOME
  try {
    $env:DOTRACK_HOME = $precheckHome
    $ErrorActionPreference = 'Continue'
    & $stagedBin.FullName --version 2>&1 | Out-Null
    $verExit = $LASTEXITCODE
    $listOut = (& $stagedBin.FullName plugin list --output json 2>&1 | Out-String)
    $listExit = $LASTEXITCODE
    $ErrorActionPreference = 'Stop'
    if ($verExit -ne 0) { throw "Staged --version precheck exited with $verExit." }
    if ($listExit -ne 0) { throw "Staged plugin list precheck exited with $listExit." }
    if ($listOut -notmatch 'dotrack-plugin-mirror' -or $listOut -match '"degraded"\s*:\s*true|"status"\s*:\s*"degraded"') { throw 'Staged plugin list precheck failed.' }
  } finally {
    $env:DOTRACK_HOME = $oldDotrackHome
    if (Test-Path $precheckHome) { Remove-Item -Path $precheckHome -Recurse -Force }
  }
  $hostBin = Resolve-HostBin
  $appDir = if ($appDirHint -and (Test-Path $appDirHint)) { [System.IO.Path]::GetFullPath($appDirHint) } else { Split-Path -Parent $hostBin }
  if (-not $migrateRelayUrl) {
    $defaultsCfgPath = Join-Path $appDir 'defaults\config.json'
    if (Test-Path $defaultsCfgPath) {
      try {
        $defJson = Get-Content -Raw -Path $defaultsCfgPath | ConvertFrom-Json
        $defRelay = $null
        if ($defJson.PSObject.Properties['mirror:relayUrl'] -and $defJson.'mirror:relayUrl') {
          $defRelay = [string]$defJson.'mirror:relayUrl'
        } elseif ($defJson.PSObject.Properties['mirror'] -and $defJson.mirror -and $defJson.mirror.PSObject.Properties['relayUrl'] -and $defJson.mirror.relayUrl) {
          $defRelay = [string]$defJson.mirror.relayUrl
        }
        if ($defRelay -and -not [string]::IsNullOrWhiteSpace($defRelay)) {
          $existingRelay = (& $hostBin config get mirror:relayUrl 2>$null | Out-String).Trim()
          if ([string]::IsNullOrWhiteSpace($existingRelay) -or $existingRelay -eq $defRelay.Trim()) {
            $migrateRelayUrl = $defRelay.Trim()
          }
        }
      } catch { }
    }
  }
  if ($migrateRelayUrl) {
    Write-Log 'Persisting mirror:relayUrl to user base config.'
    & $hostBin config set mirror:relayUrl $migrateRelayUrl --base | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Failed to persist mirror:relayUrl (exit $LASTEXITCODE)." }
  }
  Start-Sleep -Seconds 2
  if ($stopService) {
    Write-Log "Stopping service '$serviceName'."
    $ErrorActionPreference = 'Continue'
    try { & $hostBin mirror disconnect --agent 2>&1 | Out-Null } catch { }
    try { & schtasks /End /TN $serviceName 2>&1 | Out-Null } catch { }
    $ErrorActionPreference = 'Stop'
    $serviceStopped = $true
  }
  Wait-FileUnlocked $hostBin 60
  $bundledRoot = Join-Path $appDir 'bundled-plugins'
  if (Test-Path $bundledRoot) { Get-ChildItem -Path $bundledRoot -Recurse -Filter '*.dll' | ForEach-Object { Wait-FileUnlocked $_.FullName 30 } }
  New-Item -ItemType Directory -Path $backupDir -Force | Out-Null
  if (Test-Path $hostBin) { Copy-Item -Path $hostBin -Destination (Join-Path $backupDir 'dotrack.exe') -Force }
  foreach ($sub in @('bundled-plugins', 'defaults')) {
    $src = Join-Path $appDir $sub
    if (Test-Path $src) { Copy-Item -Path $src -Destination (Join-Path $backupDir $sub) -Recurse -Force }
  }
  $swapped = $true
  Copy-Item -Path $stagedBin.FullName -Destination $hostBin -Force
  foreach ($sub in @('bundled-plugins', 'defaults')) {
    $src = Join-Path $stagedRoot $sub; $dst = Join-Path $appDir $sub
    if (Test-Path $src) { if (Test-Path $dst) { Remove-Item -Path $dst -Recurse -Force }; Copy-Item -Path $src -Destination $dst -Recurse -Force }
  }
  if ($restartService) {
    Write-Log "Restarting service '$serviceName'."
    $ErrorActionPreference = 'Continue'
    $runOut = (& schtasks /Run /TN $serviceName 2>&1 | Out-String)
    $ErrorActionPreference = 'Stop'
    if ($LASTEXITCODE -ne 0) { throw "Failed to restart service '$serviceName' (exit $LASTEXITCODE): $($runOut.Trim())" }
  }
  $completed = $true
  Write-Log 'Legacy Windows update completed.'
} catch {
  Write-Log "Legacy Windows update failed: $($_.Exception.Message)"
  if ($swapped) { try { Restore-Backup $appDir $hostBin; Write-Log 'Rollback restored.' } catch { Write-Log "Rollback failed: $($_.Exception.Message)" } }
  if ($serviceStopped) {
    try {
      $ErrorActionPreference = 'Continue'
      $reviveOut = (& schtasks /Run /TN $serviceName 2>&1 | Out-String)
      $ErrorActionPreference = 'Stop'
      if ($LASTEXITCODE -ne 0) { Write-Log "Failed to revive service '$serviceName' after rollback (exit $LASTEXITCODE): $($reviveOut.Trim())" }
    } catch {
      Write-Log "Failed to revive service '$serviceName' after rollback: $($_.Exception.Message)"
    }
  }
} finally {
  $ErrorActionPreference = 'Continue'
  try { & schtasks /Delete /F /TN $tempTaskName 2>&1 | Out-Null } catch { }
  try { if (Test-Path $xmlPath) { Remove-Item -Path $xmlPath -Force } } catch { }
  try { if (Test-Path $scriptPath) { Remove-Item -Path $scriptPath -Force } } catch { }
  if ($completed) { try { if (Test-Path $stageRoot) { Remove-Item -Path $stageRoot -Recurse -Force } } catch { } }
}
