[CmdletBinding()]
param(
    [string]$Version = "0.2.0",
    [switch]$Force
)

$ErrorActionPreference = "Stop"
$pluginRoot = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot "..")).Path
$bootstrap = Join-Path $PSScriptRoot "bootstrap.ps1"
if ([string]::IsNullOrWhiteSpace($env:MIAO_CUA_HOME)) {
    $homeDir = Join-Path $env:LOCALAPPDATA "MiaoComputerUse"
}
else {
    $homeDir = $env:MIAO_CUA_HOME
}

$arguments = @(
    "-NoProfile",
    "-ExecutionPolicy", "Bypass",
    "-File", $bootstrap,
    "-PluginRoot", $pluginRoot,
    "-Version", $Version,
    "-HomeDir", $homeDir
)
if ($Force) {
    $arguments += "-Force"
}

& powershell.exe @arguments
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

$exePath = Join-Path $homeDir ("bin\v" + $Version + "\MiaoCua.exe")
Write-Host "MiaoCua is ready: $exePath"
