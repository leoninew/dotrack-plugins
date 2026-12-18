@echo off
setlocal EnableExtensions

rem DotRack Mirror Agent one-click Windows bootstrapper (PowerShell 7 / 5.1 auto-detect)
rem Downloads DotRack + dotrack-mirror-plugin, configures this machine as an agent using its
rem hostname (auto-issuing a 5-minute single-use join code), and starts listening.
rem
rem Usage:
rem   %~nx0 [agentId] [relayUrl]
rem Environment overrides:
rem   DOTRACK_AGENT_ID         Override agent ID (default: %COMPUTERNAME%)
rem   DOTRACK_RELAY_URL        Relay base URL (required if argument 2 is omitted)
rem   DOTRACK_INSTALL_DIR      Install directory (default: %LOCALAPPDATA%\Programs\DotRack\bin)
rem   DOTRACK_INSTALL_URL      Custom installer .ps1 URL (default: official DotRack install.ps1)
rem   DOTRACK_PS7_INSTALL_URL  Optional custom PS 7 bundle .ps1 URL
rem   DOTRACK_PS51_INSTALL_URL Optional custom PS 5.1 bundle .ps1 URL
rem   DOTRACK_FORCE_PS51=1     Force Windows PowerShell 5.1 path
rem   DOTRACK_NO_START=1       Configure and probe relay without starting the foreground agent
rem   DOTRACK_NO_PROMPT=1      Disable interactive prompts (for non-interactive automation)

set "DEFAULT_PS_URL=https://raw.githubusercontent.com/leoninew/dotrack/main/scripts/install.ps1"

set "AGENT_ID=%~1"
if "%AGENT_ID%"=="" set "AGENT_ID=%DOTRACK_AGENT_ID%"
if "%AGENT_ID%"=="" set "AGENT_ID=%COMPUTERNAME%"

set "RELAY_URL=%~2"
if "%RELAY_URL%"=="" set "RELAY_URL=%DOTRACK_RELAY_URL%"
if "%RELAY_URL%"=="" (
    if not "%DOTRACK_NO_PROMPT%"=="1" (
        set /p "RELAY_URL=Enter mirror-relay URL (e.g. https://relay.example.com): "
    )
)
if "%RELAY_URL%"=="" (
    echo [ERROR] Relay URL is required. Pass argument 2 or set DOTRACK_RELAY_URL.
    echo Usage: %~nx0 [agentId] ^<relayUrl^>
    exit /b 2
)

set "INSTALL_DIR=%DOTRACK_INSTALL_DIR%"
if "%INSTALL_DIR%"=="" set "INSTALL_DIR=%LOCALAPPDATA%\Programs\DotRack\bin"
set "DOTRACK_EXE=%INSTALL_DIR%\dotrack.exe"

set "PS7_URL=%DOTRACK_PS7_INSTALL_URL%"
if "%PS7_URL%"=="" set "PS7_URL=%DOTRACK_INSTALL_URL%"
set "PS51_URL=%DOTRACK_PS51_INSTALL_URL%"
if "%PS51_URL%"=="" set "PS51_URL=%DOTRACK_INSTALL_URL%"

set "USE_DEFAULT_INSTALLER=0"
if "%PS7_URL%"=="" (
    set "PS7_URL=%DEFAULT_PS_URL%"
    set "USE_DEFAULT_INSTALLER=1"
)
if "%PS51_URL%"=="" (
    set "PS51_URL=%DEFAULT_PS_URL%"
    set "USE_DEFAULT_INSTALLER=1"
)

echo ============================================================
echo  DotRack Mirror Agent Bootstrap (Windows)
echo  Host / Agent ID : %AGENT_ID%
echo  Relay URL       : %RELAY_URL%
echo  Install Dir     : %INSTALL_DIR%
echo ============================================================

if "%USE_DEFAULT_INSTALLER%"=="1" (
    if "%DOTRACK_WITH%"=="" set "DOTRACK_WITH=dotrack-mirror-plugin"
)

set "USE_PS7=0"
if not "%DOTRACK_FORCE_PS51%"=="1" (
    where pwsh.exe >nul 2>&1
    if not errorlevel 1 set "USE_PS7=1"
)

if "%USE_PS7%"=="1" (
    echo ==^> Detected PowerShell 7 ^(pwsh.exe^). Running installer...
    pwsh.exe -NoProfile -ExecutionPolicy Bypass -Command "Invoke-RestMethod -Uri $env:PS7_URL | Invoke-Expression"
) else (
    echo ==^> Detected Windows PowerShell 5.1 ^(powershell.exe^). Running installer...
    powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12; Invoke-RestMethod -UseBasicParsing -Uri $env:PS51_URL | Invoke-Expression"
)
if errorlevel 1 (
    echo [ERROR] DotRack installation failed with exit code %ERRORLEVEL%.
    exit /b %ERRORLEVEL%
)

if not exist "%DOTRACK_EXE%" (
    echo [ERROR] Expected binary not found at "%DOTRACK_EXE%".
    exit /b 1
)

set "PATH=%INSTALL_DIR%;%PATH%"

if "%DOTRACK_NO_START%"=="1" (
    echo ==^> Configuring mirror agent ^(without --start^)...
    "%DOTRACK_EXE%" mirror setup agent -r "%RELAY_URL%" -a "%AGENT_ID%" --label "%COMPUTERNAME%"
    exit /b %ERRORLEVEL%
)

echo ==^> Configuring and starting mirror agent '%AGENT_ID%'...
"%DOTRACK_EXE%" mirror setup agent -r "%RELAY_URL%" -a "%AGENT_ID%" --label "%COMPUTERNAME%" --start
exit /b %ERRORLEVEL%
