[CmdletBinding()]
param(
    [string]$PluginRoot = "",
    [string]$Version = "0.2.0",
    [string]$HomeDir = "",
    [switch]$Force
)

$ErrorActionPreference = "Stop"

function Write-Stderr {
    param([string]$Message)
    [Console]::Error.WriteLine($Message)
}

if ([string]::IsNullOrWhiteSpace($PluginRoot)) {
    $PluginRoot = Join-Path $PSScriptRoot ".."
}
$PluginRoot = (Resolve-Path -LiteralPath $PluginRoot).Path

if ([string]::IsNullOrWhiteSpace($HomeDir)) {
    if (-not [string]::IsNullOrWhiteSpace($env:MIAO_CUA_HOME)) {
        $HomeDir = $env:MIAO_CUA_HOME
    }
    elseif (-not [string]::IsNullOrWhiteSpace($env:LOCALAPPDATA)) {
        $HomeDir = Join-Path $env:LOCALAPPDATA "MiaoComputerUse"
    }
    else {
        $HomeDir = Join-Path $PluginRoot ".cache"
    }
}
$HomeDir = [IO.Path]::GetFullPath($HomeDir)

$binRoot = Join-Path $HomeDir "bin"
$target = Join-Path $binRoot ("v" + $Version)
$exePath = Join-Path $target "MiaoCua.exe"
if (-not $Force -and (Test-Path -LiteralPath $exePath -PathType Leaf)) {
    exit 0
}

$project = Join-Path $PluginRoot "src\MiaoCua\MiaoCua.csproj"
if (-not (Test-Path -LiteralPath $project -PathType Leaf)) {
    Write-Stderr "Miao Computer Use could not find the MiaoCua project at $project."
    exit 2
}

$dotnetCommand = Get-Command dotnet -ErrorAction SilentlyContinue
if ($null -eq $dotnetCommand) {
    Write-Stderr "Miao Computer Use needs the .NET 8 SDK on first run. Install it from https://dotnet.microsoft.com/download/dotnet/8.0, or download a prebuilt MiaoCua package from GitHub Releases and set MIAO_CUA_COMMAND."
    exit 127
}

New-Item -ItemType Directory -Path $binRoot -Force | Out-Null
$runId = [Guid]::NewGuid().ToString("N")
$temp = Join-Path $binRoot (".tmp-v{0}-{1}" -f $Version, $runId)
New-Item -ItemType Directory -Path $temp -Force | Out-Null

try {
    $publishArgs = @(
        "publish",
        $project,
        "-c", "Release",
        "-r", "win-x64",
        "--self-contained", "false",
        "-o", $temp,
        "--nologo",
        "-v:minimal"
    )

    $previousErrorAction = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    $publishOutput = & $dotnetCommand.Source @publishArgs 2>&1
    $exitCode = $LASTEXITCODE
    $ErrorActionPreference = $previousErrorAction

    if ($exitCode -ne 0) {
        Write-Stderr "MiaoCua build failed (exit=$exitCode). Last output lines:"
        $publishOutput | Select-Object -Last 40 | ForEach-Object {
            Write-Stderr ("  " + $_.ToString())
        }
        exit $exitCode
    }

    $builtExe = Join-Path $temp "MiaoCua.exe"
    if (-not (Test-Path -LiteralPath $builtExe -PathType Leaf)) {
        Write-Stderr "MiaoCua publish completed without producing $builtExe."
        exit 3
    }

    $targetExists = Test-Path -LiteralPath $target
    if ($targetExists -and -not $Force) {
        exit 0
    }

    if (-not $targetExists) {
        try {
            Move-Item -LiteralPath $temp -Destination $target
        }
        catch {
            if (Test-Path -LiteralPath $exePath -PathType Leaf) {
                exit 0
            }
            throw
        }
        exit 0
    }

    $backup = Join-Path $binRoot (".old-v{0}-{1}" -f $Version, $runId)
    try {
        Move-Item -LiteralPath $target -Destination $backup
    }
    catch {
        Write-Stderr ("Unable to replace the existing MiaoCua cache at $target. Close any running MiaoCua process and retry: " + $_.Exception.Message)
        exit 4
    }

    try {
        Move-Item -LiteralPath $temp -Destination $target
    }
    catch {
        if (-not (Test-Path -LiteralPath $target) -and (Test-Path -LiteralPath $backup)) {
            try {
                Move-Item -LiteralPath $backup -Destination $target
            }
            catch {
            }
        }
        throw
    }

    try {
        Remove-Item -LiteralPath $backup -Recurse -Force -ErrorAction Stop
    }
    catch {
        Write-Stderr ("Installed the new MiaoCua build, but could not remove the previous cache at $backup (it may still be in use).")
    }
    exit 0
}
catch {
    Write-Stderr ("MiaoCua build failed: " + $_.Exception.Message)
    exit 1
}
finally {
    if (-not [string]::IsNullOrWhiteSpace($temp)) {
        $fullTemp = [IO.Path]::GetFullPath($temp)
        $fullBinRoot = [IO.Path]::GetFullPath($binRoot).TrimEnd('\', '/') + [IO.Path]::DirectorySeparatorChar
        $leaf = [IO.Path]::GetFileName($fullTemp)
        if (
            $fullTemp.StartsWith($fullBinRoot, [StringComparison]::OrdinalIgnoreCase) -and
            $leaf.StartsWith(".tmp-v" + $Version + "-", [StringComparison]::OrdinalIgnoreCase) -and
            (Test-Path -LiteralPath $fullTemp)
        ) {
            Remove-Item -LiteralPath $fullTemp -Recurse -Force -ErrorAction SilentlyContinue
        }
    }
}
