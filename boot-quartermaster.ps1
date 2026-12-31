param(
    [int]$NetworkWaitSeconds = 60
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$logDir = Join-Path $root "logs"
$logFile = Join-Path $logDir "boot.log"
$botOut = Join-Path $logDir "bot_stdout.log"
$botErr = Join-Path $logDir "bot_stderr.log"
$webOut = Join-Path $logDir "web_stdout.log"
$webErr = Join-Path $logDir "web_stderr.log"
$dotnetPath = "C:\Program Files\dotnet\dotnet.exe"
$botDll = Join-Path $root "Quartermaster.Bot\bin\Release\net10.0\Quartermaster.Bot.dll"
$webDll = Join-Path $root "Quartermaster.Web\bin\Release\net10.0\Quartermaster.Web.dll"

New-Item -ItemType Directory -Force -Path $logDir | Out-Null

function Write-BootLog([string]$msg) {
    $line = "[$(Get-Date -Format 'o')] $msg"
    Add-Content -Path $logFile -Value $line -Encoding UTF8
}

# Rotate boot.log if > 2 MB
try {
    if ((Test-Path $logFile) -and (Get-Item $logFile).Length -gt 2MB) {
        Move-Item -Path $logFile -Destination "$logFile.prev" -Force
    }
} catch {}

Write-BootLog "Quartermaster boot launcher started (user=$env:USERNAME, pid=$PID)"

# Wait briefly for outbound network (Discord gateway) on cold reboot
$deadline = (Get-Date).AddSeconds($NetworkWaitSeconds)
while ((Get-Date) -lt $deadline) {
    $up = Get-NetIPAddress -AddressFamily IPv4 -ErrorAction SilentlyContinue |
        Where-Object { $_.IPAddress -notlike '127.*' -and $_.IPAddress -notlike '169.254.*' -and $_.PrefixOrigin -ne 'WellKnown' } |
        Select-Object -First 1
    if ($up) {
        Write-BootLog "Network ready (ip=$($up.IPAddress))"
        break
    }
    Start-Sleep -Seconds 2
}

if (-not (Test-Path $dotnetPath)) { Write-BootLog "ERROR: dotnet missing at $dotnetPath"; exit 2 }
if (-not (Test-Path $botDll)) { Write-BootLog "ERROR: Quartermaster.Bot.dll missing at $botDll"; exit 3 }
if (-not (Test-Path $webDll)) { Write-BootLog "ERROR: Quartermaster.Web.dll missing at $webDll"; exit 4 }

function Get-RunningQuartermasterPid([string]$dllName) {
    $procs = Get-CimInstance Win32_Process -Filter "Name = 'dotnet.exe'" -ErrorAction SilentlyContinue |
        Where-Object { $_.CommandLine -like "*$dllName*" }
    if ($procs) { return ($procs | Select-Object -First 1).ProcessId }
    return $null
}

$botProc = $null
$webProc = $null

$existingBot = Get-RunningQuartermasterPid "Quartermaster.Bot.dll"
if ($existingBot) {
    Write-BootLog "Quartermaster.Bot already running (pid=$existingBot)"
    $botProc = Get-Process -Id $existingBot -ErrorAction SilentlyContinue
} else {
    Write-BootLog "Starting Quartermaster.Bot ($botDll)..."
    $botProc = Start-Process -FilePath $dotnetPath -ArgumentList "`"$botDll`"" -WorkingDirectory $root -WindowStyle Hidden -RedirectStandardOutput $botOut -RedirectStandardError $botErr -PassThru
    Write-BootLog "Quartermaster.Bot launched (pid=$($botProc.Id))"
}

$existingWeb = Get-RunningQuartermasterPid "Quartermaster.Web.dll"
if ($existingWeb) {
    Write-BootLog "Quartermaster.Web already running (pid=$existingWeb)"
    $webProc = Get-Process -Id $existingWeb -ErrorAction SilentlyContinue
} else {
    Write-BootLog "Starting Quartermaster.Web ($webDll)..."
    $webDir = Join-Path $root "Quartermaster.Web"
    $webProc = Start-Process -FilePath $dotnetPath -ArgumentList "`"$webDll`"" -WorkingDirectory $webDir -WindowStyle Hidden -RedirectStandardOutput $webOut -RedirectStandardError $webErr -PassThru
    Write-BootLog "Quartermaster.Web launched (pid=$($webProc.Id))"
}

# Quick health probe on Web UI (:3000)
$hDeadline = (Get-Date).AddSeconds(25)
$webOk = $false
while ((Get-Date) -lt $hDeadline -and $webProc -and -not $webProc.HasExited) {
    Start-Sleep -Milliseconds 800
    try {
        $r = Invoke-WebRequest -Uri "http://127.0.0.1:3000/" -TimeoutSec 3 -UseBasicParsing
        if ($r.StatusCode -ge 200 -and $r.StatusCode -lt 400) {
            Write-BootLog "Quartermaster.Web HEALTHY (HTTP $($r.StatusCode) on :3000)"
            $webOk = $true
            break
        }
    } catch {}
}
if (-not $webOk) { Write-BootLog "WARNING: Quartermaster.Web did not return 2xx/3xx on :3000 within 25s" }

# Stay attached to monitor both processes; exit non-zero on crash so Task Scheduler restarts us.
while ($true) {
    Start-Sleep -Seconds 5
    if ($botProc -and $botProc.HasExited) {
        Write-BootLog "ERROR: Quartermaster.Bot exited (code=$($botProc.ExitCode)); stopping launcher for restart"
        if ($webProc -and -not $webProc.HasExited) { Stop-Process -Id $webProc.Id -Force -ErrorAction SilentlyContinue }
        exit 10
    }
    if ($webProc -and $webProc.HasExited) {
        Write-BootLog "ERROR: Quartermaster.Web exited (code=$($webProc.ExitCode)); stopping launcher for restart"
        if ($botProc -and -not $botProc.HasExited) { Stop-Process -Id $botProc.Id -Force -ErrorAction SilentlyContinue }
        exit 11
    }
}
