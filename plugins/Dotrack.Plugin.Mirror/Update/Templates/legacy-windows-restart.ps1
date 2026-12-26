$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
$tempTaskName = '{{TEMP_TASK_NAME}}'
$scriptPath = '{{SCRIPT_PATH}}'
$xmlPath = '{{XML_PATH}}'
$stageRoot = [System.IO.Path]::GetFullPath('{{REMOTE_STAGE_DIR}}')
$serviceName = '{{SERVICE_NAME}}'
$hostBinHint = '{{HOST_BIN_HINT}}'
$serviceDefPath = '{{SERVICE_DEF_PATH}}'
$logFile = Join-Path $stageRoot 'restart.log'
function Write-Log([string]$msg) {
  Add-Content -Path $logFile -Value ('[{0:o}] {1}' -f (Get-Date).ToUniversalTime(), $msg) -Encoding UTF8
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
  return $null
}
$completed = $false
try {
  Write-Log 'Starting detached Windows service restart for update {{UPDATE_ID}}.'
  Start-Sleep -Seconds 2
  $hostBin = Resolve-HostBin
  $ErrorActionPreference = 'Continue'
  if ($hostBin) { try { & $hostBin mirror disconnect --agent 2>&1 | Out-Null } catch { } }
  try { & schtasks /End /TN $serviceName 2>&1 | Out-Null } catch { }
  Start-Sleep -Seconds 1
  $runOut = (& schtasks /Run /TN $serviceName 2>&1 | Out-String)
  $ErrorActionPreference = 'Stop'
  if ($LASTEXITCODE -ne 0) { throw "Failed to restart service '$serviceName' (exit $LASTEXITCODE): $($runOut.Trim())" }
  $completed = $true
  Write-Log 'Detached Windows service restart completed.'
} catch {
  Write-Log "Detached Windows service restart failed: $($_.Exception.Message)"
} finally {
  $ErrorActionPreference = 'Continue'
  try { & schtasks /Delete /F /TN $tempTaskName 2>&1 | Out-Null } catch { }
  try { if (Test-Path $xmlPath) { Remove-Item -Path $xmlPath -Force } } catch { }
  try { if (Test-Path $scriptPath) { Remove-Item -Path $scriptPath -Force } } catch { }
  if ($completed) { try { if (Test-Path $stageRoot) { Remove-Item -Path $stageRoot -Recurse -Force } } catch { } }
}
