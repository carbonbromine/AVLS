[CmdletBinding()]
param(
    [string]$Dotnet = "",
    [string]$AvlsSource = "",
    [string]$ReportDirectory = "reports",
    [string]$Python = "",
    [switch]$Full,
    [switch]$Flow,
    [switch]$Offline
)
$ErrorActionPreference = "Stop"
Push-Location -LiteralPath $PSScriptRoot
$priorPath = $env:PATH
$priorUtf = $env:PYTHONUTF8
try {
    if (!$Dotnet) {
        $installed = Get-Command dotnet -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($installed -and (& $installed.Source --list-sdks | Select-String "^9\.0\.[2-9]\d\d")) {
            $Dotnet = $installed.Source
        } else {
            throw "Install the .NET 9 SDK (9.0.3xx) or pass -Dotnet path/to/dotnet."
        }
    }
    $tool = (Get-Command $Dotnet -CommandType Application | Select-Object -First 1).Source
    $env:PATH = (Split-Path -Parent $tool) + [IO.Path]::PathSeparator + $env:PATH
    $env:PYTHONUTF8 = "1"
    if (!$Python) {
        foreach ($name in @("python3", "python", "py")) {
            $candidate = Get-Command $name -CommandType Application -ErrorAction SilentlyContinue |
                Where-Object { $_.Source -notmatch "WindowsApps" } | Select-Object -First 1
            if ($candidate) {
                & $candidate.Source -c "import sys; sys.exit(sys.version_info < (3, 10))"
                if ($LASTEXITCODE -eq 0) {
                    $Python = $candidate.Source
                    break
                }
            }
        }
        if (!$Python) {
            throw "Install Python 3.10+ or pass -Python path/to/python."
        }
    }

    $arguments = @("tools/acceptance.py", "--output", $ReportDirectory)
    if ($AvlsSource) { $arguments += @("--avls-source", (Resolve-Path -LiteralPath $AvlsSource).Path) }
    if ($Full) { $arguments += "--full" }
    if ($Flow) { $arguments += "--flow-only" }
    if ($Offline) { $arguments += "--offline" } else { $arguments += "--prefer-cache" }
    & $Python @arguments
    if ($LASTEXITCODE -ne 0) { throw "Acceptance failed. Inspect the logs under $ReportDirectory for details." }
    if ($Flow) { Write-Host "Report: $ReportDirectory/work-injury.html" }
    else {
        Write-Host "Report: $ReportDirectory/index.html"
        Write-Host "Motivation: $ReportDirectory/motivation.html"
    }
} finally {
    $env:PATH = $priorPath
    $env:PYTHONUTF8 = $priorUtf
    Pop-Location
}
