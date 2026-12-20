param(
    [switch]$SkipFallback,
    [string]$OutputDir = "dist"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root "plugins\miao-computer-use\src\MiaoCua\MiaoCua.csproj"
$outputPath = Join-Path $root $OutputDir
$dll = Join-Path $outputPath "MiaoCua.dll"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"

function Invoke-PythonTest {
    param(
        [string]$Name,
        [string]$Script,
        [string[]]$ScriptArgs
    )

    Write-Host "==> $Name"
    & python $Script @ScriptArgs
    if ($LASTEXITCODE -ne 0) {
        throw "$Name failed (exit=$LASTEXITCODE)."
    }
}

Write-Host "==> Publish MiaoCua"
dotnet publish $project -c Release -r win-x64 --self-contained false -o $outputPath --nologo
if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

Invoke-PythonTest `
    -Name "MCP smoke (WGC/fallback capture)" `
    -Script (Join-Path $root "scripts\smoke_mcp.py") `
    -ScriptArgs @("--dll", $dll)

if (-not $SkipFallback) {
    $previous = $env:MIAO_CUA_DISABLE_WGC
    try {
        $env:MIAO_CUA_DISABLE_WGC = "1"
        Invoke-PythonTest `
            -Name "MCP smoke (forced PrintWindow)" `
            -Script (Join-Path $root "scripts\smoke_mcp.py") `
            -ScriptArgs @("--dll", $dll)
    }
    finally {
        if ($null -eq $previous) {
            Remove-Item Env:MIAO_CUA_DISABLE_WGC -ErrorAction SilentlyContinue
        }
        else {
            $env:MIAO_CUA_DISABLE_WGC = $previous
        }
    }
}

Invoke-PythonTest `
    -Name "Internal agent mock loop" `
    -Script (Join-Path $root "scripts\agent_mock_test.py") `
    -ScriptArgs @("--dll", $dll)

Invoke-PythonTest `
    -Name "Agent config-file provider" `
    -Script (Join-Path $root "scripts\agent_config_test.py") `
    -ScriptArgs @("--dll", $dll)

Invoke-PythonTest `
    -Name "Internal agent guardrails" `
    -Script (Join-Path $root "scripts\agent_guard_test.py") `
    -ScriptArgs @("--dll", $dll)

Invoke-PythonTest `
    -Name "Internal agent readiness and crop mapping" `
    -Script (Join-Path $root "scripts\agent_readiness_test.py") `
    -ScriptArgs @("--dll", $dll)

Invoke-PythonTest `
    -Name "Single-active lease" `
    -Script (Join-Path $root "scripts\lease_test.py") `
    -ScriptArgs @("--dll", $dll)

Invoke-PythonTest `
    -Name "Self-contained cold-start launcher" `
    -Script (Join-Path $root "scripts\launcher_test.py") `
    -ScriptArgs @()

$artifactRoot = Join-Path $root "artifacts\benchmarks"
$latest = @{
    smoke = Get-ChildItem -Directory -ErrorAction SilentlyContinue (Join-Path $artifactRoot "smoke-*") |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1
    agent_mock = Get-ChildItem -Directory -ErrorAction SilentlyContinue (Join-Path $artifactRoot "agent-mock-*") |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1
    agent_config = Get-ChildItem -Directory -ErrorAction SilentlyContinue (Join-Path $artifactRoot "agent-config-*") |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1
    agent_guard = Get-ChildItem -Directory -ErrorAction SilentlyContinue (Join-Path $artifactRoot "agent-guard-*") |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1
    agent_readiness = Get-ChildItem -Directory -ErrorAction SilentlyContinue (Join-Path $artifactRoot "agent-readiness-*") |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1
    lease = Get-ChildItem -Directory -ErrorAction SilentlyContinue (Join-Path $artifactRoot "lease-*") |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1
    launcher = Get-ChildItem -Directory -ErrorAction SilentlyContinue (Join-Path $artifactRoot "launcher-*") |
        Sort-Object LastWriteTime -Descending |
        Select-Object -First 1
}

[pscustomobject]@{
    status = "ok"
    dll = $dll
    forced_printwindow_checked = -not $SkipFallback
    latest_smoke_report = if ($latest.smoke) {
        Join-Path $latest.smoke.FullName "smoke_report.json"
    } else { $null }
    latest_agent_mock_report = if ($latest.agent_mock) {
        Join-Path $latest.agent_mock.FullName "agent_mock_report.json"
    } else { $null }
    latest_agent_config_report = if ($latest.agent_config) {
        Join-Path $latest.agent_config.FullName "agent_config_report.json"
    } else { $null }
    latest_agent_guard_report = if ($latest.agent_guard) {
        Join-Path $latest.agent_guard.FullName "agent_guard_report.json"
    } else { $null }
    latest_agent_readiness_report = if ($latest.agent_readiness) {
        Join-Path $latest.agent_readiness.FullName "agent_readiness_report.json"
    } else { $null }
    latest_lease_report = if ($latest.lease) {
        Join-Path $latest.lease.FullName "lease_report.json"
    } else { $null }
    latest_launcher_report = if ($latest.launcher) {
        Join-Path $latest.launcher.FullName "launcher_report.json"
    } else { $null }
} | ConvertTo-Json -Depth 4
