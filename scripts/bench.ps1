param(
    [int]$Iterations = 25,
    [int]$ActionIterations = 12,
    [int]$Width = 640,
    [int]$Height = 420,
    [int]$QuietMs = 80,
    [int]$TimeoutMs = 1000,
    [string]$OutputDir = "dist"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root "plugins\miao-computer-use\src\MiaoCua\MiaoCua.csproj"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$outputPath = Join-Path $root $OutputDir

dotnet publish $project -c Release -r win-x64 --self-contained false -o $outputPath --nologo
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

python (Join-Path $root "scripts\bench_mcp.py") `
    --dll (Join-Path $outputPath "MiaoCua.dll") `
    --iterations $Iterations `
    --action-iterations $ActionIterations `
    --width $Width `
    --height $Height `
    --quiet-ms $QuietMs `
    --timeout-ms $TimeoutMs | Out-Null
if ($LASTEXITCODE -ne 0) {
    Write-Error "Benchmark failed."
    exit $LASTEXITCODE
}

$latest = Get-ChildItem -Directory (Join-Path $root "artifacts\benchmarks\bench-*") |
    Sort-Object LastWriteTime -Descending |
    Select-Object -First 1
$reportPath = Join-Path $latest.FullName "benchmark_report.json"
$report = Get-Content -Raw -LiteralPath $reportPath | ConvertFrom-Json

[pscustomobject]@{
    status = $report.status
    run_id = $report.run_id
    report_path = $reportPath
    cold_first_observation = $report.cold_first_observation
    list_windows_p50_ms = $report.cases.list_windows.client_roundtrip_ms.p50
    cached_jpeg_p50_ms = $report.cases.state_cached_jpeg.client_roundtrip_ms.p50
    uia_only_p50_ms = $report.cases.state_uia_only.client_roundtrip_ms.p50
    action_to_screenshot_p50_ms = $report.cases.action_coordinate_then_screenshot.action_to_settled_screenshot_ms.p50
} | ConvertTo-Json -Depth 6
