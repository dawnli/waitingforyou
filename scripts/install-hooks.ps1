<#
.SYNOPSIS
    Installs or uninstalls WaitingForYou lifecycle hooks for Antigravity (~/.gemini/config/hooks.json)
    and optionally Codex (~/.codex/hooks.json), preserving all existing user hooks.
#>
param(
    [string]$HookExePath,
    [switch]$IncludeCodex,
    [switch]$Uninstall
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot

if (-not $HookExePath) {
    $candidates = @(
        (Join-Path $repoRoot 'publish\WaitingForYou\WaitingForYou.Hook.exe'),
        (Join-Path $repoRoot 'src\WaitingForYou.App\bin\Release\net9.0-windows\WaitingForYou.Hook.exe'),
        (Join-Path $repoRoot 'src\WaitingForYou.App\bin\Debug\net9.0-windows\WaitingForYou.Hook.exe')
    )
    $HookExePath = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
}

if (-not $Uninstall -and (-not $HookExePath -or -not (Test-Path $HookExePath))) {
    throw "WaitingForYou.Hook.exe not found. Run scripts/build-release.ps1 or 'dotnet build' first."
}

function Update-AntigravityHooks {
    $cfgDir = Join-Path $env:USERPROFILE '.gemini\config'
    $hooksPath = Join-Path $cfgDir 'hooks.json'
    New-Item -ItemType Directory -Force -Path $cfgDir | Out-Null

    $root = [ordered]@{}
    if (Test-Path $hooksPath) {
        $raw = Get-Content -Raw -Encoding UTF8 $hooksPath
        if (-not [string]::IsNullOrWhiteSpace($raw)) {
            $parsed = $raw | ConvertFrom-Json -AsHashtable
            foreach ($k in $parsed.Keys) { $root[$k] = $parsed[$k] }
        }
    }

    if ($Uninstall) {
        $null = $root.Remove('waitingforyou')
        Write-Host "Removed 'waitingforyou' from $hooksPath" -ForegroundColor Yellow
    } else {
        $cmd = "`"$HookExePath`" --agent antigravity"
        $root['waitingforyou'] = [ordered]@{
            enabled       = $true
            PreInvocation = @(@{ type = 'command'; command = $cmd; timeout = 5 })
            PreToolUse    = @(@{ matcher = 'ask_question|request_user_input'; hooks = @(@{ type = 'command'; command = $cmd; timeout = 5 }) })
            PostToolUse   = @(@{ matcher = 'ask_question|request_user_input'; hooks = @(@{ type = 'command'; command = $cmd; timeout = 5 }) })
            Stop          = @(@{ type = 'command'; command = $cmd; timeout = 5 })
        }
        Write-Host "Installed Antigravity hook -> $hooksPath" -ForegroundColor Green
    }

    ($root | ConvertTo-Json -Depth 10) | Set-Content -Encoding UTF8 -Path $hooksPath
}

function Update-CodexHooks {
    $codexDir = if ($env:CODEX_HOME) { $env:CODEX_HOME } else { Join-Path $env:USERPROFILE '.codex' }
    $hooksPath = Join-Path $codexDir 'hooks.json'
    New-Item -ItemType Directory -Force -Path $codexDir | Out-Null

    $root = [ordered]@{}
    if (Test-Path $hooksPath) {
        $raw = Get-Content -Raw -Encoding UTF8 $hooksPath
        if (-not [string]::IsNullOrWhiteSpace($raw)) {
            $parsed = $raw | ConvertFrom-Json -AsHashtable
            foreach ($k in $parsed.Keys) { $root[$k] = $parsed[$k] }
        }
    }

    if (-not $root.Contains('hooks') -or $null -eq $root['hooks']) {
        $root['hooks'] = [ordered]@{}
    }

    $cmd = "`"$HookExePath`" --agent codex"
    foreach ($ev in @('UserPromptSubmit', 'PermissionRequest', 'Stop', 'Interrupt')) {
        $existing = @()
        if ($root['hooks'].Contains($ev) -and $null -ne $root['hooks'][$ev]) {
            $existing = @($root['hooks'][$ev] | Where-Object {
                ($_ | ConvertTo-Json -Compress -Depth 6) -notmatch 'WaitingForYou\.Hook'
            })
        }

        if (-not $Uninstall) {
            $existing += @{
                hooks = @(@{ type = 'command'; command = $cmd })
            }
        }

        $root['hooks'][$ev] = $existing
    }

    ($root | ConvertTo-Json -Depth 10) | Set-Content -Encoding UTF8 -Path $hooksPath
    if ($Uninstall) {
        Write-Host "Removed WaitingForYou entries from $hooksPath" -ForegroundColor Yellow
    } else {
        Write-Host "Installed Codex hooks -> $hooksPath (review/trust via /hooks in Codex)" -ForegroundColor Green
    }
}

Update-AntigravityHooks
if ($IncludeCodex) {
    Update-CodexHooks
}
