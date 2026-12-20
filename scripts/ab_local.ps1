param(
    [int]$Repetitions = 3,
    [int]$BaselineFixedWaitMs = 300,
    [string]$OutputDir = "dist-ab"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root "plugins\miao-computer-use\src\MiaoCua\MiaoCua.csproj"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$outputPath = Join-Path $root $OutputDir

dotnet publish $project `
    -c Release `
    -r win-x64 `
    --self-contained false `
    -o $outputPath `
    --nologo
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

python (Join-Path $root "scripts\ab_local.py") `
    --dll (Join-Path $outputPath "MiaoCua.dll") `
    --repetitions $Repetitions `
    --baseline-fixed-wait-ms $BaselineFixedWaitMs
exit $LASTEXITCODE
