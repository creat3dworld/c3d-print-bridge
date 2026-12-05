# Restart-C3DBridge.ps1 - restart the bridge WITHOUT losing the log.
#
# 2026.1127.1773-optimizations (Marlena, Nov 26 2026): a bridge
# restart is schtasks /End + /Run, and the bridge itself never
# truncates its log (it only appends; an oversized log rotates into
# the backup dir on startup). This script is the deploy runbook for
# a restart: it backs up bridge.log + failed-slices FIRST (the old
# bridge's own --backup-log, PowerShell copy+verify fallback) and
# FAILS LOUDLY if the backup fails - the restart does not run
# without a verified backup. Then it stops the bridge, verifies
# ZERO C3DBridge processes remain, restarts the scheduled task,
# and verifies a new bridge process is running.
#
# ALWAYS invoke in-process with & after setting process-scope
# ExecutionPolicy Bypass (the same rule as Install-C3DBridge.ps1:
# `powershell -File Restart-C3DBridge.ps1` silently drops
# parameters on this machine). Run as the Admin user - the bridge
# runs as Admin and its API key is DPAPI-encrypted under Admin,
# so a bridge started as SYSTEM cannot unwrap the key.
#
#   powershell -ExecutionPolicy Bypass -Command "& 'D:\C3D-Tools\Bridge-Update\2026.1127.1773-optimizations\Restart-C3DBridge.ps1' -InstallDir 'D:\C3D-Tools\Bridge'"

param(
    [string]$InstallDir = "D:\C3D-Tools\Bridge"
)

$ErrorActionPreference = 'Stop'

$appDir = Join-Path $InstallDir 'app'
$backupRoot = Join-Path (Split-Path $InstallDir -Parent) 'Bridge-Backup'
$taskName = 'C3D Print Bridge'
$oldExe = Join-Path $appDir 'C3DBridge.exe'

Write-Host '=== C3D Print Bridge restart ===' -ForegroundColor Cyan
Write-Host "Install folder: $InstallDir"

# 1. Back up the log + failed slices BEFORE touching the bridge.
#    Same two routes as the installer: the bridge's own
#    --backup-log first, PowerShell copy+verify fallback second.
#    Both failing aborts the restart - nothing is stopped.
if (Test-Path $oldExe) {
    $backedUp = $false
    try {
        & $oldExe --backup-log --backup-root $backupRoot
        if ($LASTEXITCODE -eq 0) { $backedUp = $true }
        else { Write-Host "Old bridge --backup-log exited $LASTEXITCODE; trying the PowerShell fallback..." -ForegroundColor Yellow }
    } catch {
        Write-Host "Old bridge --backup-log could not run ($($_.Exception.Message)); trying the PowerShell fallback..." -ForegroundColor Yellow
    }
    if (-not $backedUp) {
        $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
        $dest = Join-Path $backupRoot "pre-restart-$stamp"
        try {
            New-Item -ItemType Directory -Force -Path $dest | Out-Null
            $log = Join-Path $appDir 'bridge.log'
            if (Test-Path $log) { Copy-Item $log (Join-Path $dest 'bridge.log') -Force }
            $failed = Join-Path $appDir 'failed-slices'
            if (Test-Path $failed) { Copy-Item $failed (Join-Path $dest 'failed-slices') -Recurse -Force }
            $logOk = (-not (Test-Path $log)) -or ((Test-Path (Join-Path $dest 'bridge.log')) -and (Get-Item $log).Length -eq (Get-Item (Join-Path $dest 'bridge.log')).Length)
            if (-not $logOk) { throw "backup verification failed for $dest" }
            $backedUp = $true
        } catch {
            if (Test-Path $dest) { Remove-Item $dest -Recurse -Force -ErrorAction SilentlyContinue }
            throw "BRIDGE LOG BACKUP FAILED ($($_.Exception.Message)). Restart aborted - the bridge was NOT stopped."
        }
    }
    Write-Host 'Bridge log + failed-slices backed up.' -ForegroundColor Green
} else {
    Write-Host 'No bridge exe found - nothing to back up; stopping/starting the task anyway.' -ForegroundColor Yellow
}

# 2. Stop, then verify ZERO bridge processes before restarting.
#    (Nov 19 2026: installing/restarting over a running bridge
#    hangs it on the single-instance check.)
Stop-ScheduledTask -TaskName $taskName -ErrorAction SilentlyContinue
Get-Process C3DBridge -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 3
$left = @(Get-Process C3DBridge -ErrorAction SilentlyContinue)
if ($left.Count -gt 0) {
    throw "Restart aborted: $($left.Count) C3DBridge process(es) still running after stop (PIDs: $($left.Id -join ', ')). Do NOT restart over a running bridge - report it."
}
Write-Host 'Bridge stopped (0 C3DBridge processes).' -ForegroundColor Green

# 3. Restart via the scheduled task, so it relaunches as Admin
#    (the DPAPI-encrypted API key only unwraps under Admin).
Start-ScheduledTask -TaskName $taskName -ErrorAction Stop
Start-Sleep -Seconds 5
$running = @(Get-Process C3DBridge -ErrorAction SilentlyContinue)
if ($running.Count -eq 0) {
    throw "Restart FAILED: no C3DBridge process running 5 seconds after Start-ScheduledTask. Check bridge.log in $appDir."
}
Write-Host "Bridge restarted (PID $($running[0].Id))." -ForegroundColor Green
Write-Host '=== Restart finished ===' -ForegroundColor Cyan
