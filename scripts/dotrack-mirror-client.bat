@echo off
setlocal EnableExtensions

rem DotRack Mirror Client one-click Windows bootstrapper (PowerShell 7 / 5.1 auto-detect)
rem Downloads DotRack + dotrack-mirror-plugin, configures this machine as a client,
rem and pairs with the target agent (zero-approval via --join-code or 6-digit manual approval).
rem
rem Usage:
rem   %~nx0 [targetAgentId] [joinCode] [relayUrl]
rem Environment overrides:
rem   DOTRACK_TARGET           Target agent ID
rem   DOTRACK_JOIN_CODE        One-time join code XXXX-XXXX (leave empty for 6-digit manual approval)
rem   DOTRACK_RELAY_URL        Relay base URL (required if argument 3 is omitted)
rem   DOTRACK_INSTALL_DIR      Install directory (default: %LOCALAPPDATA%\Programs\DotRack\bin)
rem   DOTRACK_INSTALL_URL      Custom installer .ps1 URL (default: official DotRack install.ps1)
rem   DOTRACK_PS7_INSTALL_URL  Optional custom PS 7 bundle .ps1 URL
rem   DOTRACK_PS51_INSTALL_URL Optional custom PS 5.1 bundle .ps1 URL
rem   DOTRACK_NO_PAIR=1        Save profile without pairing
rem   DOTRACK_NO_PROMPT=1      Disable interactive prompts (for non-interactive automation)
rem   DOTRACK_FORCE_PS51=1     Force Windows PowerShell 5.1 path

set "DEFAULT_PS_URL=https://raw.githubusercontent.com/leoninew/dotrack/main/scripts/install.ps1"

set "TARGET_AGENT=%~1"
if "%TARGET_AGENT%"=="" set "TARGET_AGENT=%DOTRACK_TARGET%"

set "JOIN_CODE=%~2"
if "%JOIN_CODE%"=="" set "JOIN_CODE=%DOTRACK_JOIN_CODE%"

set "RELAY_URL=%~3"
if "%RELAY_URL%"=="" set "RELAY_URL=%DOTRACK_RELAY_URL%"

if "%RELAY_URL%"=="" (
    if not "%DOTRACK_NO_PROMPT%"=="1" (
        set /p "RELAY_URL=Enter mirror-relay URL (e.g. https://relay.example.com): "
    )
)
if "%RELAY_URL%"=="" (
    echo [ERROR] Relay URL is required. Pass argument 3 or set DOTRACK_RELAY_URL.
    echo Usage: %~nx0 [targetAgentId] [joinCode] ^<relayUrl^>
    exit /b 2
)

if "%TARGET_AGENT%"=="" (
    if not "%DOTRACK_NO_PROMPT%"=="1" (
        set /p "TARGET_AGENT=Enter target Agent ID (press Enter to configure relay only): "
    )
)

if not "%TARGET_AGENT%"=="" (
    if "%JOIN_CODE%"=="" (
        if not "%DOTRACK_NO_PAIR%"=="1" (
            if not "%DOTRACK_NO_PROMPT%"=="1" (
                set /p "JOIN_CODE=Enter one-time Join Code XXXX-XXXX (press Enter for 6-digit manual approval): "
            )
        )
    )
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
echo  DotRack Mirror Client Bootstrap (Windows)
echo  Client Host     : %COMPUTERNAME%
echo  Target Agent ID : %TARGET_AGENT%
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

if "%TARGET_AGENT%"=="" (
    echo ==^> Configuring mirror client profile ^(relay only, no pairing^)...
    "%DOTRACK_EXE%" mirror setup client -r "%RELAY_URL%" --label "%COMPUTERNAME%" --no-pair
    exit /b %ERRORLEVEL%
)

if "%DOTRACK_NO_PAIR%"=="1" (
    echo ==^> Configuring mirror client for target '%TARGET_AGENT%' ^(without pairing^)...
    "%DOTRACK_EXE%" mirror setup client -r "%RELAY_URL%" -t "%TARGET_AGENT%" --label "%COMPUTERNAME%" --no-pair
    exit /b %ERRORLEVEL%
)

if not "%JOIN_CODE%"=="" (
    echo ==^> Configuring mirror client and auto-pairing with '%TARGET_AGENT%' via join code...
    "%DOTRACK_EXE%" mirror setup client -r "%RELAY_URL%" -t "%TARGET_AGENT%" --join-code "%JOIN_CODE%" --label "%COMPUTERNAME%"
    exit /b %ERRORLEVEL%
)

echo ==^> Configuring mirror client and pairing with '%TARGET_AGENT%'...
"%DOTRACK_EXE%" mirror setup client -r "%RELAY_URL%" -t "%TARGET_AGENT%" --label "%COMPUTERNAME%"
exit /b %ERRORLEVEL%
