$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$updateId = '{{UPDATE_ID}}'
$tempTaskName = '{{TEMP_TASK_NAME}}'
$scriptPath = '{{SCRIPT_PATH}}'
$xmlPath = '{{XML_PATH}}'
$logFile = '{{LOG_FILE_PATH}}'
$stateFile = '{{STATE_FILE_PATH}}'
$hostBin = '{{HOST_BIN}}'
$profileName = '{{PROFILE}}'
$serviceName = '{{SERVICE_NAME}}'
$callerPid = {{CALLER_PID}}
$agentPid = {{AGENT_PID}}
{{DOTRACK_HOME_BLOCK}}$installKind = '{{INSTALL_KIND}}'
$fromHostVer = '{{FROM_HOST_VERSION}}'
$fromVer = '{{FROM_VERSION}}'
$toVer = '{{TO_VERSION}}'
$startedAt = '{{STARTED_AT_UTC}}'

function Write-Log([string]$msg) {
  $line = ('[{0:o}] {1}' -f (Get-Date).ToUniversalTime(), $msg)
  $dir = Split-Path -Parent $logFile
  if (-not (Test-Path $dir)) { New-Item -ItemType Directory -Path $dir -Force | Out-Null }
  Add-Content -Path $logFile -Value $line -Encoding UTF8
}

function Write-State([string]$stage, [string]$errorCode, [string]$errorMessage, [bool]$completed) {
  $obj = [ordered]@{
    schemaVersion = {{STATE_SCHEMA_VERSION}}
    updateId = $updateId
    fromHostVersion = if ($fromHostVer) { $fromHostVer } else { $null }
    fromVersion = if ($fromVer) { $fromVer } else { $null }
    toVersion = if ($toVer) { $toVer } else { $null }
    installKind = $installKind
    stage = $stage
    rolledBack = $false
    errorCode = if ($errorCode) { $errorCode } else { $null }
    errorMessage = if ($errorMessage) { $errorMessage } else { $null }
    logFilePath = $logFile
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

try {
  Write-Log "Starting detached Windows service restart for update $updateId (callerPid=$callerPid, agentPid=$agentPid, service=$serviceName)."
  Start-Sleep -Seconds 2
  $callerDeadline = (Get-Date).AddSeconds(30)
  while ((Get-Date) -lt $callerDeadline) {
    if (-not (Get-Process -Id $callerPid -ErrorAction SilentlyContinue)) { break }
    Start-Sleep -Milliseconds 300
  }
  Write-State 'restarting' $null $null $false
  Write-Log "Stopping running mirror agent and service '$serviceName'."
  $ErrorActionPreference = 'Continue'
  try { & $hostBin --profile $profileName mirror disconnect --agent 2>&1 | Out-Null } catch { }
  try { & schtasks /End /TN $serviceName 2>&1 | Out-Null } catch { }
  $ErrorActionPreference = 'Stop'
  if ($agentPid -gt 0) {
    $agentDeadline = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $agentDeadline) {
      if (-not (Get-Process -Id $agentPid -ErrorAction SilentlyContinue)) { break }
      Start-Sleep -Milliseconds 300
    }
    if (Get-Process -Id $agentPid -ErrorAction SilentlyContinue) {
      Write-Log "Agent process $agentPid did not exit gracefully within 15s; forcing termination."
      try { Stop-Process -Id $agentPid -Force -ErrorAction SilentlyContinue } catch { }
      Start-Sleep -Seconds 1
    }
  }
  Write-Log "Starting service '$serviceName'."
  $ErrorActionPreference = 'Continue'
  $runOut = (& schtasks /Run /TN $serviceName 2>&1 | Out-String)
  $runCode = $LASTEXITCODE
  $ErrorActionPreference = 'Stop'
  if ($runCode -ne 0) {
    throw "Failed to start service '$serviceName' (exit $runCode): $($runOut.Trim())"
  }
  Write-State 'completed' $null $null $true
  Write-Log 'Detached Windows service restart completed successfully.'
} catch {
  $errMsg = $_.Exception.Message
  Write-Log "Detached Windows service restart failed: $errMsg"
  Write-State 'failed' 'update_failed' $errMsg $true
} finally {
  $ErrorActionPreference = 'Continue'
  try { & schtasks /Delete /F /TN $tempTaskName 2>&1 | Out-Null } catch { }
  try { if (Test-Path $xmlPath) { Remove-Item -Path $xmlPath -Force } } catch { }
  try { if (Test-Path $scriptPath) { Remove-Item -Path $scriptPath -Force } } catch { }
}
