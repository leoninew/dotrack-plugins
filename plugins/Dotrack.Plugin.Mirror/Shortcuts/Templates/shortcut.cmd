@echo off
rem {{MANAGED_MARKER}}
setlocal EnableExtensions
set "DOTRACK_BIN={{DOTRACK_EXE}}"
if "%~1"=="" goto :show_help
if /I "%~1"=="-h" goto :show_help
if /I "%~1"=="--help" goto :show_help
for %%S in ({{SUBCOMMANDS}}) do (
  if /I "%~1"=="%%S" goto :subcmd
)
set "FIRST=%~1"
if "%FIRST:~0,1%"=="@" (
  if not "%FIRST:~1%"=="" goto :at_target
)
"%DOTRACK_BIN%" mirror exec -- %*
exit /b %ERRORLEVEL%

:show_help
"%DOTRACK_BIN%" mirror --help
exit /b %ERRORLEVEL%

:subcmd
"%DOTRACK_BIN%" mirror %*
exit /b %ERRORLEVEL%

:at_target
set "TARGET=%FIRST:~1%"
set "REST="
shift
:collect_rest
if "%~1"=="" goto :run_at_target
if defined REST (
  set "REST=%REST% %1"
) else (
  set "REST=%1"
)
shift
goto :collect_rest
:run_at_target
if defined REST (
  "%DOTRACK_BIN%" mirror exec -t "%TARGET%" -- %REST%
) else (
  "%DOTRACK_BIN%" mirror exec -t "%TARGET%"
)
exit /b %ERRORLEVEL%
