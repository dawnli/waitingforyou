<#
.SYNOPSIS
    Builds a clean Release distribution of WaitingForYou (App + Hook CLI) into ./publish/WaitingForYou.
#>
param(
    [switch]$SelfContained
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$outDir = Join-Path $repoRoot 'publish\WaitingForYou'

if (Test-Path $outDir) {
    Remove-Item -Recurse -Force $outDir
}

$scFlag = if ($SelfContained) { 'true' } else { 'false' }

Write-Host "Publishing WaitingForYou.App (SelfContained=$scFlag)..." -ForegroundColor Cyan
dotnet publish (Join-Path $repoRoot 'src\WaitingForYou.App\WaitingForYou.App.csproj') `
    -c Release `
    -r win-x64 `
    --self-contained $scFlag `
    -o $outDir
if ($LASTEXITCODE -ne 0) { throw "Failed to publish WaitingForYou.App (exit $LASTEXITCODE)" }

Write-Host "Publishing WaitingForYou.Hook (SelfContained=$scFlag)..." -ForegroundColor Cyan
dotnet publish (Join-Path $repoRoot 'src\WaitingForYou.Hook\WaitingForYou.Hook.csproj') `
    -c Release `
    -r win-x64 `
    --self-contained $scFlag `
    -o $outDir
if ($LASTEXITCODE -ne 0) { throw "Failed to publish WaitingForYou.Hook (exit $LASTEXITCODE)" }

Write-Host "`nRelease bundle ready at: $outDir" -ForegroundColor Green
Write-Host "Run: `"$outDir\WaitingForYou.App.exe`"" -ForegroundColor Gray
