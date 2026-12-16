param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Debug",
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"

# Optional: add Visual Studio's bundled git to PATH if git is not already installed.
# (The solution also builds cleanly without git on PATH.)
if (-not (Get-Command git -ErrorAction SilentlyContinue)) {
    $vsGit = @(
        "C:\Program Files\Microsoft Visual Studio\2022\Community\Common7\IDE\CommonExtensions\Microsoft\TeamFoundation\Team Explorer\Git\cmd",
        "C:\Program Files\Microsoft Visual Studio\2022\Professional\Common7\IDE\CommonExtensions\Microsoft\TeamFoundation\Team Explorer\Git\cmd",
        "C:\Program Files\Microsoft Visual Studio\2022\Enterprise\Common7\IDE\CommonExtensions\Microsoft\TeamFoundation\Team Explorer\Git\cmd"
    ) | Where-Object { Test-Path (Join-Path $_ "git.exe") } | Select-Object -First 1
    if ($vsGit) {
        $env:PATH = "$vsGit;$env:PATH"
    }
}

Write-Host "Building FrostyToolsuite.sln ($Configuration)..."
dotnet build (Join-Path $PSScriptRoot "FrostyToolsuite.sln") -c $Configuration --nologo
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

if (-not $SkipTests) {
    Write-Host "Running unit tests ($Configuration)..."
    dotnet test (Join-Path $PSScriptRoot "FrostyToolsuite.sln") -c $Configuration --no-build --nologo
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

Write-Host "Done."
