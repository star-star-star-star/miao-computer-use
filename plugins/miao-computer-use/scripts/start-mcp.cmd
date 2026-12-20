@echo off
setlocal EnableExtensions

set "SCRIPT_DIR=%~dp0"
for %%I in ("%SCRIPT_DIR%..") do set "PLUGIN_ROOT=%%~fI"
set "MIAO_CUA_VERSION=0.2.0"

if not defined DOTNET_CLI_TELEMETRY_OPTOUT set "DOTNET_CLI_TELEMETRY_OPTOUT=1"
if not defined DOTNET_NOLOGO set "DOTNET_NOLOGO=1"

if defined MIAO_CUA_HOME goto have_home
if defined LOCALAPPDATA (
  set "MIAO_CUA_HOME=%LOCALAPPDATA%\MiaoComputerUse"
) else (
  set "MIAO_CUA_HOME=%PLUGIN_ROOT%\.cache"
)

:have_home
if not defined MIAO_CUA_ARTIFACTS_DIR set "MIAO_CUA_ARTIFACTS_DIR=%MIAO_CUA_HOME%\artifacts"
if not defined MIAO_CUA_SAVE_SCREENSHOTS set "MIAO_CUA_SAVE_SCREENSHOTS=0"
if not defined MIAO_CUA_LOG_TITLES set "MIAO_CUA_LOG_TITLES=0"

if defined MIAO_CUA_COMMAND goto use_override

set "MIAO_CUA_EXE=%MIAO_CUA_HOME%\bin\v%MIAO_CUA_VERSION%\MiaoCua.exe"
if exist "%MIAO_CUA_EXE%" goto run

powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%PLUGIN_ROOT%\scripts\bootstrap.ps1" -PluginRoot "%PLUGIN_ROOT%" -Version "%MIAO_CUA_VERSION%" -HomeDir "%MIAO_CUA_HOME%"
if errorlevel 1 exit /b %ERRORLEVEL%

:run
if not exist "%MIAO_CUA_EXE%" (
  echo Miao Computer Use could not find MiaoCua.exe after bootstrap. 1>&2
  exit /b 1
)
"%MIAO_CUA_EXE%" --mcp
exit /b %ERRORLEVEL%

:use_override
set "MIAO_CUA_EXE=%MIAO_CUA_COMMAND:"=%"
if not exist "%MIAO_CUA_EXE%" (
  echo MIAO_CUA_COMMAND does not point to an existing executable: "%MIAO_CUA_EXE%" 1>&2
  exit /b 1
)
goto run
