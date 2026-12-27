$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$updateId = '{{UPDATE_ID}}'
$tempTaskName = '{{TEMP_TASK_NAME}}'
$scriptPath = '{{SCRIPT_PATH}}'
$xmlPath = '{{XML_PATH}}'
$logFile = '{{LOG_FILE_PATH}}'
$stateFile = '{{STATE_FILE_PATH}}'
$appDir = '{{APP_DIR}}'
$hostBin = '{{HOST_BIN}}'
$stagedDir = '{{STAGED_DIR}}'
$stagingRoot = '{{STAGING_ROOT}}'
$backupDir = '{{BACKUP_DIR}}'
$serviceName = '{{SERVICE_NAME}}'
$stopService = {{STOP_SERVICE}}
$restartService = {{RESTART_SERVICE}}
$callerPid = {{CALLER_PID}}
{{DOTRACK_HOME_BLOCK}}$installKind = '{{INSTALL_KIND}}'
$fromHostVer = '{{FROM_HOST_VERSION}}'
$fromVer = '{{FROM_VERSION}}'
$toHostVer = '{{TO_HOST_VERSION}}'
$toVer = '{{TO_VERSION}}'
$startedAt = '{{STARTED_AT_UTC}}'

function Write-Log([string]$msg) {
  $line = ('[{0:o}] {1}' -f (Get-Date).ToUniversalTime(), $msg)
  $dir = Split-Path -Parent $logFile
  if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
  Add-Content -Path $logFile -Value $line -Encoding UTF8
}

function Write-State([string]$stage, [bool]$rolledBack, [string]$errorCode, [string]$errorMessage, [bool]$completed) {
  $obj = [ordered]@{
    schemaVersion = {{STATE_SCHEMA_VERSION}}
    updateId = $updateId
    fromHostVersion = if ($fromHostVer) { $fromHostVer } else { $null }
    fromVersion = if ($fromVer) { $fromVer } else { $null }
    toHostVersion = if ($toHostVer) { $toHostVer } else { $null }
    toVersion = $toVer
    installKind = $installKind
    stage = $stage
    rolledBack = $rolledBack
    errorCode = if ($errorCode) { $errorCode } else { $null }
    errorMessage = if ($errorMessage) { $errorMessage } else { $null }
    logFilePath = $logFile
    backupDirectory = $backupDir
    startedAtUtc = $startedAt
    updatedAtUtc = (Get-Date).ToUniversalTime().ToString('o')
    completedAtUtc = if ($completed) { (Get-Date).ToUniversalTime().ToString('o') } else { $null }
  }
  $dir = Split-Path -Parent $stateFile
  if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
  $tmp = "$stateFile.tmp"
  $json = ($obj | ConvertTo-Json -Depth 4)
  [System.IO.File]::WriteAllText($tmp, $json, (New-Object System.Text.UTF8Encoding($false)))
  Move-Item -Path $tmp -Destination $stateFile -Force
}

function Copy-DirectorySafe([string]$sourceDir, [string]$destDir) {
  if (-not (Test-Path $destDir)) { New-Item -ItemType Directory -Path $destDir -Force | Out-Null }
  $robocopy = Get-Command robocopy.exe -ErrorAction SilentlyContinue
  if ($robocopy) {
    $prevPref = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $rcOut = (& $robocopy.Source $sourceDir $destDir /E /NFL /NDL /NJH /NJS /NC /NS /NP 2>&1 | Out-String)
    $rcCode = $LASTEXITCODE
    $ErrorActionPreference = $prevPref
    if ($rcCode -ge 8) {
      throw "robocopy failed copying '$sourceDir' to '$destDir' (exit $rcCode): $($rcOut.Trim())"
    }
    return
  }
  Copy-Item -Path $sourceDir -Destination $destDir -Recurse -Force
}

function Wait-FileUnlocked([string]$path, [int]$timeoutSec) {
  $deadline = (Get-Date).AddSeconds($timeoutSec)
  while ((Get-Date) -lt $deadline) {
    if (-not (Test-Path $path)) { return }
    try {
      $fs = [System.IO.File]::Open($path, 'Open', 'ReadWrite', 'None')
      $fs.Close()
      return
    } catch {
      Start-Sleep -Milliseconds 300
    }
  }
  throw "Timed out waiting for exclusive lock release on '$path'."
}

function Restore-Backup {
  if (Test-Path (Join-Path $backupDir 'dotrack.exe')) {
    Copy-Item -Path (Join-Path $backupDir 'dotrack.exe') -Destination $hostBin -Force
  }
  foreach ($sub in @('bundled-plugins', 'defaults')) {
    $src = Join-Path $backupDir $sub
    $dst = Join-Path $appDir $sub
    if (Test-Path $src) {
      if (Test-Path $dst) { Remove-Item -Path $dst -Recurse -Force }
      Copy-DirectorySafe $src $dst
    }
  }
}

$swapped = $false
$serviceStopped = $false
try {
  Write-Log "Starting detached Windows self-update $updateId (pid=$callerPid, stopService=$stopService, restartService=$restartService)."
  Start-Sleep -Seconds 2
  if ($stopService) {
    Write-State 'stopping' $false $null $null $false
    Write-Log "Stopping service '$serviceName'."
    $serviceStopped = $true
    $ErrorActionPreference = 'Continue'
    try { & $hostBin mirror disconnect --agent 2>&1 | Out-Null } catch { }
    try { & schtasks /End /TN $serviceName 2>&1 | Out-Null } catch { }
    $ErrorActionPreference = 'Stop'
  }
  $pidDeadline = (Get-Date).AddSeconds(60)
  while ((Get-Date) -lt $pidDeadline) {
    if (-not (Get-Process -Id $callerPid -ErrorAction SilentlyContinue)) { break }
    Start-Sleep -Milliseconds 300
  }
  Wait-FileUnlocked $hostBin 60
  $bundledRoot = Join-Path $appDir 'bundled-plugins'
  if (Test-Path $bundledRoot) {
    Get-ChildItem -Path $bundledRoot -Recurse -Filter '*.dll' | ForEach-Object { Wait-FileUnlocked $_.FullName 30 }
  }
  Write-State 'swapping' $false $null $null $false
  New-Item -ItemType Directory -Path $backupDir -Force | Out-Null
  if (Test-Path $hostBin) { Copy-Item -Path $hostBin -Destination (Join-Path $backupDir 'dotrack.exe') -Force }
  foreach ($sub in @('bundled-plugins', 'defaults')) {
    $src = Join-Path $appDir $sub
    if (Test-Path $src) { Copy-DirectorySafe $src (Join-Path $backupDir $sub) }
  }
  $swapped = $true
  Copy-Item -Path (Join-Path $stagedDir 'dotrack.exe') -Destination $hostBin -Force
  foreach ($sub in @('bundled-plugins', 'defaults')) {
    $src = Join-Path $stagedDir $sub
    $dst = Join-Path $appDir $sub
    if (Test-Path $src) {
      if (Test-Path $dst) { Remove-Item -Path $dst -Recurse -Force }
      Copy-DirectorySafe $src $dst
    }
  }
  if ($restartService) {
    Write-State 'restarting' $false $null $null $false
    Write-Log "Restarting service '$serviceName'."
    $ErrorActionPreference = 'Continue'
    $runOut = (& schtasks /Run /TN $serviceName 2>&1 | Out-String)
    $runCode = $LASTEXITCODE
    $ErrorActionPreference = 'Stop'
    if ($runCode -ne 0) {
      throw "Failed to restart service '$serviceName' (exit $runCode): $($runOut.Trim())"
    }
  }
  Write-State 'completed' $false $null $null $true
  Write-Log 'Self-update completed successfully.'
  try { if (Test-Path $stagingRoot) { Remove-Item -Path $stagingRoot -Recurse -Force } } catch { }
} catch {
  $errMsg = $_.Exception.Message
  Write-Log "Self-update failed: $errMsg"
  if ($swapped) {
    try {
      Restore-Backup
      if ($serviceStopped) {
        $ErrorActionPreference = 'Continue'
        $rbOut = (& schtasks /Run /TN $serviceName 2>&1 | Out-String)
        $rbCode = $LASTEXITCODE
        $ErrorActionPreference = 'Stop'
        if ($rbCode -ne 0) {
          throw "Failed to revive service '$serviceName' during rollback (exit $rbCode): $($rbOut.Trim())"
        }
      }
      Write-State 'rolled_back' $true 'update_failed' $errMsg $true
      Write-Log 'Rollback completed.'
    } catch {
      Write-State 'failed' $false 'update_rollback_failed' $_.Exception.Message $true
      Write-Log "Rollback failed: $($_.Exception.Message)"
    }
  } else {
    if ($serviceStopped) {
      Write-Log "Restoring service '$serviceName' after pre-swap failure."
      try {
        $ErrorActionPreference = 'Continue'
        $preOut = (& schtasks /Run /TN $serviceName 2>&1 | Out-String)
        $preCode = $LASTEXITCODE
        $ErrorActionPreference = 'Stop'
        if ($preCode -ne 0) { Write-Log "Warning: restoring service '$serviceName' exited ${preCode}: $($preOut.Trim())" }
      } catch { }
    }
    Write-State 'failed' $false 'update_failed' $errMsg $true
  }
} finally {
  $ErrorActionPreference = 'Continue'
  try { & schtasks /Delete /F /TN $tempTaskName 2>&1 | Out-Null } catch { }
  try { if (Test-Path $xmlPath) { Remove-Item -Path $xmlPath -Force } } catch { }
  try { if (Test-Path $scriptPath) { Remove-Item -Path $scriptPath -Force } } catch { }
}
