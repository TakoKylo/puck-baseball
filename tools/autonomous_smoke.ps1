param(
    [switch]$NoBuild,
    [switch]$KeepServer,
    [string]$Scenario = "all",
    [int]$TimeoutSeconds = 90,
    [string]$ServerExe = "C:\Program Files (x86)\Steam\steamapps\common\Puck Dedicated Server\Puck.exe",
    [string]$ServerLog = "C:\Program Files (x86)\Steam\steamapps\common\Puck Dedicated Server\Logs\Puck.log",
    [string]$DiagnosticsDir = ""
)

$ErrorActionPreference = "Stop"

$Root = Split-Path -Parent $PSScriptRoot
if ([string]::IsNullOrWhiteSpace($DiagnosticsDir)) {
    $DiagnosticsDir = [System.IO.Path]::GetFullPath((Join-Path $env:LOCALAPPDATA "..\LocalLow\NS7\Puck\puck_baseball_diagnostics"))
}

$RequestPath = Join-Path $DiagnosticsDir "request.txt"
$ResponsePath = Join-Path $DiagnosticsDir "response.json"
$HeartbeatPath = Join-Path $DiagnosticsDir "heartbeat.txt"
$StartedServer = $null

function Write-Step($message) {
    Write-Host "[smoke] $message" -ForegroundColor Cyan
}

function Fail-Smoke($message) {
    Write-Host "[smoke] FAIL: $message" -ForegroundColor Red
    exit 1
}

function Stop-ExistingServer {
    $serverFullPath = [System.IO.Path]::GetFullPath($ServerExe)
    $matches = Get-Process Puck -ErrorAction SilentlyContinue |
        Where-Object {
            try { $_.Path -and ([System.IO.Path]::GetFullPath($_.Path) -eq $serverFullPath) }
            catch { $false }
        }

    foreach ($proc in $matches) {
        Write-Step "stopping existing dedicated server pid=$($proc.Id)"
        Stop-Process -Id $proc.Id -Force
    }
}

function Wait-ForCondition($name, [scriptblock]$condition) {
    $deadline = (Get-Date).AddSeconds($TimeoutSeconds)
    while ((Get-Date) -lt $deadline) {
        if (& $condition) { return $true }
        Start-Sleep -Milliseconds 500
    }
    Fail-Smoke "timed out waiting for $name"
}

function Get-LogText {
    if (!(Test-Path -LiteralPath $ServerLog)) { return "" }
    return (Get-Content -LiteralPath $ServerLog -Tail 2000) -join "`n"
}

function Assert-LogClean {
    $text = Get-LogText
    if ($text -match "(?i)(NullReferenceException|InvalidOperationException|IndexOutOfRangeException|CRITICAL|Harmony patch error)") {
        Fail-Smoke "server log contains exception/error marker"
    }
    if ($text -match "\[puck-baseball\] \[diag\].*FAIL") {
        Fail-Smoke "server log contains diagnostic failure"
    }
}

try {
    Push-Location $Root

    if (!(Test-Path -LiteralPath $ServerExe)) {
        Fail-Smoke "server executable not found: $ServerExe"
    }

    # The diagnostics only run while baseball is played.
    $ServerConfig = Join-Path (Split-Path -Parent $ServerExe) "server_config.json"
    $GameMode = if (Test-Path -LiteralPath $ServerConfig) { (Get-Content -LiteralPath $ServerConfig -Raw | ConvertFrom-Json).gameMode }
    if ($GameMode -ne "baseball") {
        Fail-Smoke "set ""gameMode"": ""baseball"" in $ServerConfig (now: '$GameMode')"
    }

    if (!$NoBuild) {
        Write-Step "building and deploying mod"
        & dotnet build puck-baseball.csproj --verbosity quiet
        if ($LASTEXITCODE -ne 0) {
            Fail-Smoke "dotnet build failed with exit code $LASTEXITCODE"
        }
    }

    Stop-ExistingServer

    if (Test-Path -LiteralPath $ServerLog) {
        Clear-Content -LiteralPath $ServerLog -ErrorAction SilentlyContinue
    }

    New-Item -ItemType Directory -Force -Path $DiagnosticsDir | Out-Null
    Remove-Item -LiteralPath $RequestPath, $ResponsePath, $HeartbeatPath -Force -ErrorAction SilentlyContinue

    Write-Step "starting dedicated server"
    $StartedServer = Start-Process -FilePath $ServerExe `
        -WorkingDirectory (Split-Path -Parent $ServerExe) `
        -PassThru `
        -WindowStyle Hidden

    Wait-ForCondition "puck-baseball startup" {
        $text = Get-LogText
        $text -match "\[puck-baseball\] Enabled\."
    } | Out-Null

    Wait-ForCondition "diagnostics heartbeat" {
        Test-Path -LiteralPath $HeartbeatPath
    } | Out-Null

    Write-Step "requesting diagnostic scenario '$Scenario'"
    $tmpRequest = "$RequestPath.tmp"
    Set-Content -LiteralPath $tmpRequest -Value $Scenario -NoNewline
    Move-Item -LiteralPath $tmpRequest -Destination $RequestPath -Force

    Wait-ForCondition "diagnostic response" {
        Test-Path -LiteralPath $ResponsePath
    } | Out-Null

    $response = Get-Content -LiteralPath $ResponsePath -Raw | ConvertFrom-Json
    if ($response.success -ne $true) {
        Fail-Smoke "diagnostic '$($response.scenario)' failed: $($response.message)"
    }

    Assert-LogClean
    Write-Host "[smoke] PASS: $($response.message)" -ForegroundColor Green
    exit 0
}
finally {
    Pop-Location
    if ($StartedServer -and !$KeepServer) {
        try {
            Write-Step "stopping dedicated server pid=$($StartedServer.Id)"
            Stop-Process -Id $StartedServer.Id -Force -ErrorAction SilentlyContinue
        } catch { }
    }
}
