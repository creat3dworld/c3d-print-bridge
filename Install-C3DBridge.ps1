# C3D Print Bridge v1.1.0 - installer for the shop PC (Windows).
# If PowerShell says running scripts is disabled, first run:
#   Set-ExecutionPolicy -ExecutionPolicy RemoteSigned -Scope CurrentUser -Force
# (or double-click Enable-Scripts.bat, which does that for you).
#
# Run AFTER the code is on the PC (see SETUP.md for the one-paste
# command that fetches it). This script:
#   1. Makes sure the .NET 8 SDK is available. If it is missing,
#      installs it with winget and restarts this installer in a
#      fresh PowerShell window so the new .NET is picked up
#      (no manual close/reopen). Falls back to a user-local
#      install if winget is missing or fails. The SDK includes
#      the Windows Desktop Runtime the tray icon needs.
#   2. Stops any running bridge (tray or console) so its exe is
#      not locked, then builds the bridge from source and
#      publishes it to $InstallDir\app (default C:\C3D_Bridge\app, framework-dependent,
#      win-x64). Updating from v1.0.0 is safe: the existing
#      bridge-config.json and bridge-key.txt are never touched.
#   3. Creates bridge-config.json from the example file, if none
#      exists yet (or open the tray Configure window instead of
#      editing it by hand).
#   3b. Installs any missing slicer (Bambu Studio, Snapmaker Orca,
#      OrcaSlicer) from the official source into the dashboard
#      default location (bridge-setup.json slicer_default_locations)
#      or the C:\Program Files fallback, and writes its path into
#      bridge-config.json - a bridge must never land with slicer
#      paths unconfigured. A slicer whose download URL cannot be
#      verified fails honestly for that slicer only (logged).
#   4. Registers a Scheduled Task that starts the bridge at logon.
#   4b. Registers the watchdog task ("C3D Bridge Watchdog", every
#      5 minutes - 2026.1204.1795-watchdog) and copies
#      Watch-C3DBridge.ps1 to the install folder.
#   5. Runs the bridge self-test and prints the report.
#
# This script contains NO secrets and stores NO secrets. Printer
# access codes go in bridge-config.json (your PC only). The
# dashboard bridge API key is stored later with
# "C3DBridge.exe setup" (masked prompt) - never here.

param(
    [string]$InstallDir = "C:\C3D_Bridge",
    [string]$SourceDir = $PSScriptRoot,
    [switch]$DotnetRestarted,
    [switch]$FromUpdate,
    # 2026.1212.0758-ab-update-supervisor: build into an
    # inactive A/B slot only. No bridge stop, no task
    # changes, no slicers/firewall/start - the supervisor
    # switches slots after its health gate.
    [string]$SlotDir = ""
)

# Self-elevate: installing to C:\C3D_Bridge and registering the logon
# task need administrator rights, and the script must run with
# ExecutionPolicy Bypass (no permanent policy change).
if (-not ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $elevArgs = "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`" -InstallDir `"$InstallDir`" -SourceDir `"$SourceDir`""
    if ($DotnetRestarted) { $elevArgs += " -DotnetRestarted" }
    if ($FromUpdate) { $elevArgs += " -FromUpdate" }
    if ($SlotDir) { $elevArgs += " -SlotDir `"$SlotDir`"" }
    Start-Process powershell.exe -Verb RunAs -ArgumentList $elevArgs
    exit
}

$ErrorActionPreference = 'Stop'

Write-Host '=== C3D Print Bridge installer ===' -ForegroundColor Cyan
Write-Host "Source: $SourceDir"
Write-Host "Install folder: $InstallDir"

# --- 1. .NET 8 SDK ---------------------------------------------------
function Test-Dotnet8 {
    param([string]$Exe)
    if (-not $Exe) { return $false }
    try {
        $out = & $Exe --list-sdks 2>$null
        return ($out -match '8\.')
    } catch {
        return $false
    }
}

# Check the PATH copy first, then the standard install folders
# directly, so a fresh install is found even if PATH is stale.
$dotnet = $null
$candidates = @()
if (Get-Command dotnet -ErrorAction SilentlyContinue) { $candidates += 'dotnet' }
foreach ($path in @("$env:ProgramFiles\dotnet\dotnet.exe", "$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe")) {
    if (Test-Path $path) { $candidates += $path }
}
foreach ($candidate in $candidates) {
    if (Test-Dotnet8 $candidate) { $dotnet = $candidate; break }
}

# Missing .NET: install it with winget, then restart this installer
# in a fresh window so the new .NET is on the path. The
# -DotnetRestarted flag stops this from looping: after one restart,
# a still-missing .NET falls through to the user-local install below.
if (-not $dotnet -and -not $DotnetRestarted -and (Get-Command winget -ErrorAction SilentlyContinue)) {
    Write-Host '.NET 8 SDK not found - installing it with winget, then restarting this installer...' -ForegroundColor Yellow
    winget install --id Microsoft.DotNet.SDK.8 -e --accept-source-agreements --accept-package-agreements
    if ($LASTEXITCODE -eq 0) {
        Write-Host 'Restarting the installer so the new .NET is picked up...' -ForegroundColor Cyan
        $restartArgs = "-NoProfile -ExecutionPolicy Bypass -File `"$PSCommandPath`" -InstallDir `"$InstallDir`" -SourceDir `"$SourceDir`" -DotnetRestarted"
        Start-Process -FilePath 'powershell.exe' -ArgumentList $restartArgs
        return
    }
    Write-Host 'winget install did not succeed - falling back to the user-local install...' -ForegroundColor Yellow
}

if (-not $dotnet) {
    Write-Host '.NET 8 SDK not found - installing it user-locally (no admin needed)...' -ForegroundColor Yellow
    $dotnetDir = "$env:LOCALAPPDATA\Microsoft\dotnet"
    $installer = "$env:TEMP\dotnet-install.ps1"
    Invoke-WebRequest -Uri 'https://dot.net/v1/dotnet-install.ps1' -OutFile $installer -UseBasicParsing
    & $installer -Channel 8.0 -InstallDir $dotnetDir | Out-Null
    $env:PATH = "$dotnetDir;$env:PATH"
    $dotnet = "$dotnetDir\dotnet.exe"
    if (-not (Test-Path $dotnet)) { throw '.NET SDK install failed. See https://dotnet.microsoft.com/download/dotnet/8.0 and install the SDK, then re-run this installer.' }
    Write-Host '.NET 8 SDK installed.' -ForegroundColor Green
}

# --- 2. Build + publish ----------------------------------------------
$appDir = if ($SlotDir) { $SlotDir } else { Join-Path $InstallDir 'app' }
# Project check FIRST, before stopping the old bridge or clearing its
# files. A failed check here leaves the previous install intact.
$projCheck = Join-Path $SourceDir 'src\C3DBridge\C3DBridge.csproj'
if (-not (Test-Path $projCheck)) {
    $projFound = Get-ChildItem -Path $SourceDir -Recurse -Filter 'C3DBridge.csproj' -ErrorAction SilentlyContinue | Select-Object -First 1
    if (-not $projFound) {
        throw "Build failed - project file not found under $SourceDir. Extract ALL files (including src) and run Setup-Bridge.bat from inside that extracted folder."
    }
}
New-Item -ItemType Directory -Force -Path $appDir | Out-Null
# --- 1b. BACK UP THE BRIDGE LOG + FAILED SLICES -----------------------
# 2026.1127.1773-optimizations (Marlena, Nov 26 2026): a deploy
# truncates bridge.log and removes the failed-slices folders, and
# copying the evidence off the PC first was a MANUAL step - the
# step that gets skipped under pressure. The backup is now part of
# the install, BEFORE the bridge is stopped or any file is
# replaced. NON-BLOCKING (2026.1211.2249-backup-nonblocking):
# a failed backup WARNS and the install CONTINUES - aborting
# here looped updates forever when the backup failure was
# deterministic (exact-size verify vs the live appending log).
# Runs AFTER the project
# check above (a failed check leaves the install intact and needs
# no backup) and BEFORE the stop/clear below. Backup root is the
# "Bridge-Backup" sibling of the install dir (D:\C3D-Tools\
# Bridge-Backup on the shop PC), never inside the app dir the
# deploy clears; each backup is pre-<new-version>-<stamp>\.
# Two routes, in order: (1) the OLD bridge's own --backup-log
# command - the same verified C# code the harness tests, and it
# copies a locked log with ReadWrite sharing while the bridge
# still runs; (2) a PowerShell copy+verify fallback, for an old
# bridge too broken to run --backup-log. If BOTH fail, warn
# loudly and continue anyway (backup is non-blocking).
function Backup-BridgeEvidencePs {
    param([string]$AppDir, [string]$BackupRoot, [string]$Version)
    $stamp = Get-Date -Format 'yyyyMMdd-HHmmss'
    $dest = Join-Path $BackupRoot "pre-$Version-$stamp"
    try {
        New-Item -ItemType Directory -Force -Path $dest | Out-Null
        $copied = @()
        # Shared-read copy: bridge.log is LIVE (append-only) while
        # the old bridge runs - Copy-Item can fail on the lock and
        # exact-size verify vs the growing source always fails.
        # Copy a snapshot via ReadWrite sharing and verify the
        # backup holds at least the snapshot bytes copied.
        function Copy-Snapshot($src, $dst) {
            $parent = Split-Path $dst -Parent
            if ($parent) { New-Item -ItemType Directory -Force -Path $parent | Out-Null }
            $in = New-Object System.IO.FileStream($src, [System.IO.FileMode]::Open, [System.IO.FileAccess]::Read, ([System.IO.FileShare]::ReadWrite -bor [System.IO.FileShare]::Delete))
            try {
                $out = New-Object System.IO.FileStream($dst, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write, [System.IO.FileShare]::None)
                try { $in.CopyTo($out); $out.Flush(); return $out.Length } finally { $out.Dispose() }
            } finally { $in.Dispose() }
        }
        $log = Join-Path $AppDir 'bridge.log'
        if (Test-Path $log) {
            $dst = Join-Path $dest 'bridge.log'
            $copied += @{ Src = $log; Dst = $dst; Bytes = (Copy-Snapshot $log $dst) }
        }
        $failed = Join-Path $AppDir 'failed-slices'
        if (Test-Path $failed) {
            foreach ($f in Get-ChildItem $failed -Recurse -File -ErrorAction SilentlyContinue) {
                $rel = [System.IO.Path]::GetRelativePath($failed, $f.FullName)
                $dst = Join-Path (Join-Path $dest 'failed-slices') $rel
                try { $copied += @{ Src = $f.FullName; Dst = $dst; Bytes = (Copy-Snapshot $f.FullName $dst) } }
                catch { Write-Host "Backup skipped $($f.FullName) ($($_.Exception.Message)) - continuing." -ForegroundColor Yellow }
            }
        }
        foreach ($c in $copied) {
            if (-not (Test-Path $c.Dst)) { throw "backup is missing $($c.Dst)" }
            if ((Get-Item $c.Dst).Length -lt $c.Bytes) { throw "backup truncated for $($c.Dst)" }
        }
        return $dest
    } catch {
        if (Test-Path $dest) { Remove-Item $dest -Recurse -Force -ErrorAction SilentlyContinue }
        throw
    }
}
$backupRoot = Join-Path (Split-Path $InstallDir -Parent) 'Bridge-Backup'
$oldExe = Join-Path $appDir 'C3DBridge.exe'
if (-not $SlotDir -and (Test-Path $oldExe)) {
    $backedUp = $null
    try {
        # The old bridge's own backup command. Its exit code is
        # the verdict: 0 = every file copied and verified.
        & $oldExe --backup-log --backup-root $backupRoot
        if ($LASTEXITCODE -eq 0) { $backedUp = 'old bridge --backup-log' }
        else { Write-Host "Old bridge --backup-log exited $LASTEXITCODE; trying the PowerShell fallback..." -ForegroundColor Yellow }
    } catch {
        Write-Host "Old bridge --backup-log could not run ($($_.Exception.Message)); trying the PowerShell fallback..." -ForegroundColor Yellow
    }
    if (-not $backedUp) {
        try {
            # QUEUE-CLEARING (2026.1206.1803, item 3): the
            # fallback backup dir used to be named with a
            # hardcoded 2026.1129.1775 version - read the
            # version being installed from the source
            # Program.cs instead, so the backup dir names
            # the build it actually backs up. The old
            # literal survives only as the fallback when
            # the source cannot be read.
            $fallbackVersion = '2026.1129.1775-slice-service-no-elevation'
            $sourceProgram = Join-Path $SourceDir 'src\C3DBridge\Program.cs'
            if (Test-Path $sourceProgram) {
                $m = Select-String -Path $sourceProgram -Pattern 'Version\s*=\s*"([^"]+)"' | Select-Object -First 1
                if ($m -and $m.Matches.Count -gt 0) { $fallbackVersion = $m.Matches[0].Groups[1].Value }
            }
            $fallbackDir = Backup-BridgeEvidencePs -AppDir $appDir -BackupRoot $backupRoot -Version $fallbackVersion
            $backedUp = "PowerShell fallback ($fallbackDir)"
        } catch {
            # NON-BLOCKING: never abort an install/update over the
            # diagnostic-evidence copy again.
            Write-Host "WARNING: BRIDGE LOG BACKUP FAILED ($($_.Exception.Message)). Continuing the install anyway - backup is non-blocking (2026.1211.2249-backup-nonblocking)." -ForegroundColor Yellow
            $backedUp = 'FAILED - continued without backup (non-blocking)'
        }
    }
    Write-Host "Bridge log + failed-slices backed up ($backedUp)." -ForegroundColor Green
} else {
    Write-Host 'No previous bridge installed - nothing to back up (fresh install).' -ForegroundColor Green
}
# --- 1c. UPDATE LOCK (2026.1204.1795-watchdog) ------------------------
# While this install runs, the watchdog must NOT restart the
# bridge: it would race the publish (the exe is replaced
# below). The lock file tells Watch-C3DBridge.ps1 to do
# nothing while it exists. It is removed at the end of this
# installer (before the bridge is started again); a lock left
# behind by a failed install is treated as stale by the
# watchdog after 60 minutes and removed. The updater creates
# the same lock before it runs this installer, so the whole
# update window is covered.
$updateLock = Join-Path $InstallDir 'bridge-updating.lock'
if ($SlotDir) { Write-Host 'Slot build: running bridge untouched, no update lock.' -ForegroundColor Green }
try { if (-not $SlotDir) { New-Item -ItemType File -Force -Path $updateLock | Out-Null } } catch {
    Write-Host "WARNING: could not create the update lock ($($_.Exception.Message)). The watchdog may restart the bridge mid-install; the install continues." -ForegroundColor Yellow
}
# Stop a running bridge first (v1.0.0 console or v1.1.0 tray),
# otherwise Windows locks the exe and publish cannot replace it.
# Best effort only: a missing task/process is not a failure.
if (-not $SlotDir) {
    Stop-ScheduledTask -TaskName 'C3D Print Bridge' -ErrorAction SilentlyContinue
    Get-Process C3DBridge -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 2
}
Write-Host 'Building the bridge (this takes a minute or two the first time)...'
# Overwrite an existing install cleanly: keep config/key, clear the old
# app files (so stale files never linger), publish, then restore.
$preserveDir = Join-Path $env:TEMP 'C3DBridge-preserve'
$preserveApp = Join-Path $env:TEMP 'C3DBridge-preserve-app'
if ($SlotDir -and (Test-Path $appDir)) {
    # Inactive slot rebuild: clear it outright. Shared
    # state lives outside the slot and is re-linked by
    # the supervisor; nothing here is the running bridge.
    Get-ChildItem $appDir -Force | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
}
if (-not $SlotDir -and (Test-Path $appDir)) {
    if (Test-Path $preserveApp) { Remove-Item $preserveApp -Recurse -Force -ErrorAction SilentlyContinue }
    Copy-Item $appDir $preserveApp -Recurse -Force -ErrorAction SilentlyContinue

    New-Item -ItemType Directory -Force -Path $preserveDir | Out-Null
    Copy-Item (Join-Path $appDir 'bridge-config.json') $preserveDir -Force -ErrorAction SilentlyContinue
    Copy-Item (Join-Path $appDir 'bridge-key.txt') $preserveDir -Force -ErrorAction SilentlyContinue
    # Validation: move files that are not part of a clean publish into
    # "Outdated or Unknown Files" instead of deleting them, so stale
    # files cannot cause future bugs, and nothing is lost silently.
    $expected = @('C3DBridge.exe','C3DBridge.dll','C3DBridge.deps.json','C3DBridge.runtimeconfig.json','C3DBridge.pdb','MQTTnet.dll','bridge-config.json','bridge-key.txt')
    $outdated = Join-Path $appDir 'Outdated or Unknown Files'
    foreach ($f in Get-ChildItem $appDir -Force -File -ErrorAction SilentlyContinue) {
        if ($expected -notcontains $f.Name) {
            New-Item -ItemType Directory -Force -Path $outdated | Out-Null
            Move-Item $f.FullName $outdated -Force -ErrorAction SilentlyContinue
        }
    }
    Get-ChildItem $appDir -Force | Remove-Item -Recurse -Force -ErrorAction SilentlyContinue
}
$projectPath = Join-Path $SourceDir 'src\C3DBridge'
$projectFile = Join-Path $projectPath 'C3DBridge.csproj'
if (-not (Test-Path $projectFile)) {
    # Fallback: the user may have extracted the zip into a nested folder,
    # or Drive may have synced src at a different depth. Search for it.
    $found = Get-ChildItem -Path $SourceDir -Recurse -Filter 'C3DBridge.csproj' -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($found) { $projectPath = $found.Directory.FullName; $projectFile = $found.FullName; Write-Host "Found project at: $projectFile" -ForegroundColor Green }
}
if (-not (Test-Path $projectFile)) {
    Write-Host 'Checked:' -ForegroundColor Yellow
    Write-Host "  $projectFile" -ForegroundColor Yellow
    Write-Host "  (recursive search under $SourceDir found nothing)" -ForegroundColor Yellow
    Write-Host 'Fix: extract ALL files from the version folder / zip, including the src subfolder, and run Setup-Bridge.bat from inside that extracted folder - not from inside the zip, and not from a folder with only the .ps1/.bat files.' -ForegroundColor Yellow
    # Never leave the user with no app after a failed update:
    # this check runs AFTER the old app files were cleared, so
    # restore the preserved app before throwing, instead of
    # deleting the folder and not reinstalling (the failure
    # reported on updates to 2043, even without Repair).
    if (Test-Path $preserveApp) {
        if (Test-Path $appDir) { Remove-Item $appDir -Recurse -Force -ErrorAction SilentlyContinue }
        Copy-Item $preserveApp $appDir -Recurse -Force -ErrorAction SilentlyContinue
        Write-Host 'Previous app restored after failed project check.' -ForegroundColor Yellow
    }
    throw "Build failed - project file not found. See the fix above."
}
$dotnetVersion = $null
try { $dotnetVersion = & $dotnet --version } catch { $dotnetVersion = 'unknown' }
Write-Host "Using .NET: $dotnetVersion"
Write-Host "Project: $projectFile"
$buildLog = Join-Path $env:TEMP 'C3DBridge-build.log'
Write-Host "Build log: $buildLog"
$publishProc = Start-Process -FilePath $dotnet -ArgumentList @('publish', $projectPath, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'false', '-o', $appDir) -PassThru -NoNewWindow -RedirectStandardOutput $buildLog -RedirectStandardError "$buildLog.err"
# 2026.1211.2319-invoke-bounded-exitcode: cache the handle while publish runs, or ExitCode can read $null after a fast exit (same bug that aborted updates at the backup step).
$null = $publishProc.Handle
$publishDeadline = (Get-Date).AddSeconds(420)
while (-not $publishProc.HasExited) {
    if ((Get-Date) -gt $publishDeadline) {
        Write-Host 'dotnet publish timed out after 420s - killing it; previous app will be restored.' -ForegroundColor Red
        & taskkill.exe /PID $publishProc.Id /T /F 2>$null | Out-Null
        break
    }
    try { (Get-Item $updateLock).LastWriteTime = Get-Date } catch { }
    Start-Sleep -Seconds 5
    $publishProc.Refresh()
}
if (Test-Path "$buildLog.err") { Get-Content "$buildLog.err" | Add-Content $buildLog -ErrorAction SilentlyContinue }
if (Test-Path $buildLog) { Get-Content $buildLog | ForEach-Object { Write-Host $_ } }
if ($publishProc.HasExited) { $publishProc.WaitForExit() }
$publishExit = if ($publishProc.HasExited -and $null -ne $publishProc.ExitCode) { [int]$publishProc.ExitCode } elseif ($publishProc.HasExited) { 127 } else { 124 }
if (Test-Path $preserveDir) {
    $hadKey = Test-Path (Join-Path $preserveDir 'bridge-key.txt')
    $hadCfg = Test-Path (Join-Path $preserveDir 'bridge-config.json')
    Copy-Item (Join-Path $preserveDir 'bridge-config.json') $appDir -Force -ErrorAction SilentlyContinue
    Copy-Item (Join-Path $preserveDir 'bridge-key.txt') $appDir -Force -ErrorAction SilentlyContinue
    $keyRestored = (-not $hadKey) -or (Test-Path (Join-Path $appDir 'bridge-key.txt'))
    $cfgRestored = (-not $hadCfg) -or (Test-Path (Join-Path $appDir 'bridge-config.json'))
    if ($keyRestored -and $cfgRestored) {
        Remove-Item $preserveDir -Recurse -Force -ErrorAction SilentlyContinue
    } else {
        Write-Host 'WARNING: Config/key restore did not verify. The preserved copies were left in place so nothing is silently lost. Re-enter the key in Configure if the bridge reports no key stored.' -ForegroundColor Yellow
    }
}
if ($publishExit -ne 0 -or -not (Test-Path (Join-Path $appDir 'C3DBridge.exe'))) {
    if (Test-Path $preserveApp) {
        Write-Host 'Build failed - restoring the previous app files so you are not left broken.' -ForegroundColor Yellow
        if (Test-Path $appDir) { Remove-Item $appDir -Recurse -Force -ErrorAction SilentlyContinue }
        Copy-Item $preserveApp $appDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    Write-Host '--- Last 30 lines of the build log ---' -ForegroundColor Yellow
    if (Test-Path $buildLog) { Get-Content $buildLog -Tail 30 | ForEach-Object { Write-Host $_ } }
    throw "Build failed (dotnet publish exit $publishExit) - C3DBridge.exe was not produced. Full log: $buildLog"
}
if (Test-Path $preserveApp) {
    # QUEUE-CLEARING (2026.1206.1803, item 3): restore the
    # diagnostic evidence the publish just cleared - the
    # failed-slices folders and bridge.log - from the
    # preserved app copy, so an update never destroys the
    # only record of a slicer crash. The Bridge-Backup copy
    # made in step 1b above is the durable copy; this
    # restore keeps the live evidence in place too (the new
    # bridge appends to the restored log). Restores only
    # after a successful publish - a failed publish
    # restores the whole app above instead.
    $preservedLog = Join-Path $preserveApp 'bridge.log'
    if (Test-Path $preservedLog) { Copy-Item $preservedLog $appDir -Force -ErrorAction SilentlyContinue }
    $preservedFailed = Join-Path $preserveApp 'failed-slices'
    if (Test-Path $preservedFailed) { Copy-Item $preservedFailed $appDir -Recurse -Force -ErrorAction SilentlyContinue }
    Write-Host 'Diagnostic evidence restored (bridge.log + failed-slices).' -ForegroundColor Green
    Remove-Item $preserveApp -Recurse -Force -ErrorAction SilentlyContinue
}
Write-Host 'Build OK.' -ForegroundColor Green

# Reference docs next to the app, for later reading.
Copy-Item (Join-Path $SourceDir 'SETUP.md') $InstallDir -Force -ErrorAction SilentlyContinue
Copy-Item (Join-Path $SourceDir 'README.md') $InstallDir -Force -ErrorAction SilentlyContinue
Copy-Item (Join-Path $SourceDir 'Uninstall-C3DBridge.ps1') $InstallDir -Force -ErrorAction SilentlyContinue
Copy-Item (Join-Path $SourceDir 'Uninstall-Repair-Reinstall.ps1') $InstallDir -Force -ErrorAction SilentlyContinue
# 2026.1204.1795-watchdog: the watchdog script travels with the
# install (repo root, next to this installer). A source tree
# older than the watchdog build has no copy - warn, do not fail:
# the bridge's startup ensure reports the same gap.
$watchdogSrc = Join-Path $SourceDir 'Watch-C3DBridge.ps1'
if (Test-Path $watchdogSrc) {
    Copy-Item $watchdogSrc $InstallDir -Force -ErrorAction SilentlyContinue
    Write-Host 'Watchdog script copied to the install folder.' -ForegroundColor Green
} else {
    Write-Host 'WARNING: Watch-C3DBridge.ps1 was not in the source, so the watchdog was not installed. It arrives with the next full bridge update.' -ForegroundColor Yellow
}

# --- 2b. Helper scripts (tools) ----------------------------------------
# QUICK FIX (2026.1116.0210): the bridge's helper scripts
# (tools\3mf-to-stl.py, tools\lithophane-mesh.py,
# tools\blender\*.py) live in the source tree under tools/
# and must be copied into the app folder after publish.
# The publish above clears the app folder (stale files are
# removed so they never linger), so without this step the
# tools folder is wiped on EVERY deploy and U1 3MF slicing
# breaks ("3MF-to-STL script is missing"). The long-term
# fix is the dashboard scripts endpoint (contract Sec. T):
# the bridge re-fetches scripts from the dashboard on
# startup, so even a wiped tools folder heals itself.
# This installer step is the belt: the tools land with
# the install, and the dashboard pull is the braces.
$toolsSrc = Join-Path $SourceDir 'tools'
$toolsDst = Join-Path $appDir 'tools'
if (Test-Path $toolsSrc) {
    New-Item -ItemType Directory -Force -Path $toolsDst | Out-Null
    Copy-Item (Join-Path $toolsSrc '*') $toolsDst -Recurse -Force
    $copied = @(Get-ChildItem $toolsDst -Recurse -File).Count
    Write-Host "Helper scripts copied to $toolsDst ($copied file(s))." -ForegroundColor Green
} else {
    Write-Host 'WARNING: no tools folder found in the source - helper scripts were NOT installed. U1 3MF slicing will fail until tools/ is restored (the dashboard scripts endpoint heals this on the next bridge start).' -ForegroundColor Yellow
}

# --- 3. Config (example only - never overwrites a real config) ------
# Migration to C:\C3D_Bridge: if this install has no config/key yet,
# pull them from a previous install location instead of starting blank.
foreach ($oldApp in @("$env:USERPROFILE\C3DBridge\app", "$env:LOCALAPPDATA\C3DBridge\app")) {
    if ($oldApp -ne $appDir -and (Test-Path $oldApp)) {
        Copy-Item (Join-Path $oldApp 'bridge-config.json') $appDir -Force -ErrorAction SilentlyContinue
        Copy-Item (Join-Path $oldApp 'bridge-key.txt') $appDir -Force -ErrorAction SilentlyContinue
        # Shield surviving copies: once migrated into the encrypted
        # config/key files, delete the old location credential files
        # so no extra plain/old copy survives the reinstall.
        if (Test-Path (Join-Path $appDir 'bridge-config.json')) { Remove-Item (Join-Path $oldApp 'bridge-config.json') -Force -ErrorAction SilentlyContinue }
        if (Test-Path (Join-Path $appDir 'bridge-key.txt')) { Remove-Item (Join-Path $oldApp 'bridge-key.txt') -Force -ErrorAction SilentlyContinue }
    }
}
$configPath = Join-Path $appDir 'bridge-config.json'
if (-not (Test-Path $configPath)) {
    Copy-Item (Join-Path $SourceDir 'config\bridge-config.example.json') $configPath
    Write-Host "Created $configPath from the example." -ForegroundColor Yellow
    Write-Host 'EDIT IT NOW with your printers: names, IPs, Bambu serials + LAN access codes. See SETUP.md.' -ForegroundColor Yellow
} else {
    Write-Host 'Existing bridge-config.json kept (not overwritten).' -ForegroundColor Green
}

# --- 3b. Slicers: install any missing slicer -------------------------
# BRIDGE-CONFIG HEALTH (2026.1109.2139): a bridge must never land
# with slicer paths unconfigured (Marlena, Nov 10, 2026 - the Nov 2-6
# slice failures, 22 jobs, "not configured (no executable path)").
# For each of the three slicers, when no exe is found at the dashboard
# default location (bridge-setup.json slicer_default_locations, when
# the prepackaged installer dropped one) or the C:\Program Files
# fallback, download the slicer from the official source and
# silent-install it to the default location, then write its path into
# bridge-config.json. A slicer already present is left alone - its
# working path is never overwritten.
#
# Download URLs are NOT hardcoded: release file names change with
# every version, and a pinned URL goes stale or 404s. The installer
# resolves the CURRENT latest release from the official GitHub repo
# at install time (api.github.com .../releases/latest) and takes the
# Windows installer asset by name pattern. Only a URL on github.com
# is ever downloaded; anything else fails honestly for that slicer
# (logged, install continues - the bridge's own SlicerSetup +
# self-test surface the missing slicer instead of a silent gap).
# Verified Nov 10, 2026 against the official release pages:
#   Bambu Studio  - bambulab/BambuStudio, asset Bambu_Studio_win-*.exe
#                   (latest stable 2.9.1.70, Nov 3, 2026)
#   OrcaSlicer    - OrcaSlicer/OrcaSlicer, asset
#                   OrcaSlicer_Windows_Installer_V*_x64.exe
#                   (latest stable 2.5.0, Nov 7, 2026; exact asset
#                   OrcaSlicer_Windows_Installer_V2.5.0_x64.exe)
#   Snapmaker Orca - Snapmaker/OrcaSlicer, asset
#                   Snapmaker_Orca_Windows_Installer_*.exe
#                   (latest stable 2.4.1, Oct 28, 2026; the pattern
#                   comes from the 2.4.0 installer name on the
#                   official forum - the exact 2.4.1 asset file name
#                   was NOT visible on the releases-page crawl, so
#                   this one resolves by pattern and fails honestly
#                   if the pattern matches nothing)
# winget is NOT used: it does not work as SYSTEM, and this installer
# may run in that context. All three installers are NSIS, so the
# silent form is /S with /D=<dir> as the last argument.
try {
    if ($SlotDir) { throw 'slot build - slicer step skipped (supervisor switch only)' }
    function Get-GitHubLatestInstallerUrl {
        param([string]$Repo, [string]$AssetPattern)
        try {
            $release = Invoke-RestMethod -Uri "https://api.github.com/repos/$Repo/releases/latest" -Headers @{ 'User-Agent' = 'C3DBridge-Installer' } -TimeoutSec 60
            $asset = @($release.assets) | Where-Object { $_.name -like $AssetPattern } | Select-Object -First 1
            if (-not $asset) { return $null }
            $url = [string]$asset.browser_download_url
            if ($url -notmatch '^https://github\.com/') { return $null }
            return $url
        } catch {
            return $null
        }
    }

    function Find-SlicerExe {
        param([string]$DefaultDir, [string[]]$ExeNames, [string]$Key, [string]$Display)
        $dirs = @($DefaultDir, (Join-Path $DefaultDir $Key), (Join-Path $DefaultDir $Display))
        foreach ($dir in $dirs) {
            foreach ($exe in $ExeNames) {
                $candidate = Join-Path $dir $exe
                if (Test-Path $candidate) { return $candidate }
            }
        }
        return $null
    }

    # Dashboard default locations, when the prepackaged setup file
    # is present (next to the app, or next to this installer).
    $setupDefaults = @{}
    foreach ($setupFile in @((Join-Path $appDir 'bridge-setup.json'), (Join-Path $SourceDir 'bridge-setup.json'))) {
        if (Test-Path $setupFile) {
            try {
                $setupJson = Get-Content $setupFile -Raw | ConvertFrom-Json
                if ($setupJson.slicer_default_locations) {
                    foreach ($prop in $setupJson.slicer_default_locations.PSObject.Properties) {
                        if ($prop.Value) { $setupDefaults[$prop.Name] = [string]$prop.Value }
                    }
                }
            } catch {
                Write-Host "WARNING: bridge-setup.json could not be read ($($_.Exception.Message)); slicer defaults fall back to C:\Program Files." -ForegroundColor Yellow
            }
            break
        }
    }

    $slicers = @(
        @{ Key = 'bambu-studio'; ConfigKey = 'slicer_bambu_studio_path'; ExeNames = @('bambu-studio.exe'); Display = 'Bambu Studio'; Repo = 'bambulab/BambuStudio'; Pattern = 'Bambu_Studio_win-*.exe' },
        @{ Key = 'snapmaker-orca'; ConfigKey = 'slicer_snapmaker_orca_path'; ExeNames = @('snapmaker-orca.exe', 'Snapmaker Orca.exe'); Display = 'Snapmaker Orca'; Repo = 'Snapmaker/OrcaSlicer'; Pattern = 'Snapmaker_Orca_Windows_Installer_*.exe' },
        @{ Key = 'orcaslicer'; ConfigKey = 'slicer_orcaslicer_path'; ExeNames = @('orcaslicer.exe'); Display = 'OrcaSlicer'; Repo = 'OrcaSlicer/OrcaSlicer'; Pattern = 'OrcaSlicer_Windows_Installer_V*_x64.exe' }
    )

    foreach ($slicer in $slicers) {
        $defaultDir = $setupDefaults[$slicer.Key]
        if (-not $defaultDir) { $defaultDir = Join-Path $env:ProgramFiles $slicer.Display }
        $pfDir = Join-Path $env:ProgramFiles $slicer.Display
        $found = Find-SlicerExe -DefaultDir $defaultDir -ExeNames $slicer.ExeNames -Key $slicer.Key -Display $slicer.Display
        if (-not $found -and $pfDir -ne $defaultDir) {
            $found = Find-SlicerExe -DefaultDir $pfDir -ExeNames $slicer.ExeNames -Key $slicer.Key -Display $slicer.Display
        }
        if ($found) {
            Write-Host "Slicer $($slicer.Key): found at $found" -ForegroundColor Green
        } elseif ($FromUpdate) {
            # UPDATE-TIMEOUT (2026.1211.2153): an update must
            # never download/install slicers - false-negative
            # detection re-downloaded ~439MB per slicer while
            # the bridge sat stopped and the watchdog was
            # locked out. Fresh installs still install them;
            # updates only record what is already present.
            Write-Host "Slicer $($slicer.Key): not found at default locations; skipping download during bridge update (bridge SlicerSetup/self-test will surface it)." -ForegroundColor Yellow
            continue
        } else {
            Write-Host "Slicer $($slicer.Key): not found at the default location or C:\Program Files - downloading the latest release from $($slicer.Repo)..." -ForegroundColor Yellow
            $url = Get-GitHubLatestInstallerUrl -Repo $slicer.Repo -AssetPattern $slicer.Pattern
            if (-not $url) {
                # Honest failure for this slicer only: no verified
                # download URL, so nothing is downloaded from an
                # unverified source. The bridge's SlicerSetup and
                # self-test will surface the missing slicer.
                Write-Host "FAILED for slicer $($slicer.Key): could not verify a download URL from the official $($slicer.Repo) latest release (no asset matching '$($slicer.Pattern)'). Nothing downloaded. Install it by hand from https://github.com/$($slicer.Repo)/releases and re-run this installer." -ForegroundColor Red
                continue
            }
            $fileName = [System.IO.Path]::GetFileName(([uri]$url).AbsolutePath)
            $installerPath = Join-Path $env:TEMP $fileName
            try {
                Invoke-WebRequest -Uri $url -OutFile $installerPath -UseBasicParsing -TimeoutSec 600
            } catch {
                Write-Host "FAILED for slicer $($slicer.Key): download from $url failed ($($_.Exception.Message)). Nothing installed." -ForegroundColor Red
                continue
            }
            if (-not (Test-Path $installerPath) -or (Get-Item $installerPath).Length -lt 1MB) {
                Write-Host "FAILED for slicer $($slicer.Key): the downloaded installer is missing or suspiciously small. Nothing installed." -ForegroundColor Red
                continue
            }
            Write-Host "Installing $($slicer.Key) silently to $defaultDir (NSIS /S)..." -ForegroundColor Cyan
            try {
                # /D must be the last argument and is left unquoted
                # even when the path contains spaces (NSIS rule).
                $proc = Start-Process -FilePath $installerPath -ArgumentList "/S /D=$defaultDir" -PassThru -ErrorAction Stop
                if (-not $proc.WaitForExit(300000)) {
                    & taskkill.exe /PID $proc.Id /T /F 2>$null | Out-Null
                    Write-Host "FAILED for slicer $($slicer.Key): installer timed out after 300s and was killed." -ForegroundColor Red
                    continue
                }
                if ($proc.ExitCode -ne 0) {
                    Write-Host "FAILED for slicer $($slicer.Key): the installer exited with code $($proc.ExitCode). Nothing recorded in bridge-config.json." -ForegroundColor Red
                    continue
                }
            } catch {
                Write-Host "FAILED for slicer $($slicer.Key): the installer could not run ($($_.Exception.Message))." -ForegroundColor Red
                continue
            }
            $found = Find-SlicerExe -DefaultDir $defaultDir -ExeNames $slicer.ExeNames -Key $slicer.Key -Display $slicer.Display
            if (-not $found -and $pfDir -ne $defaultDir) {
                $found = Find-SlicerExe -DefaultDir $pfDir -ExeNames $slicer.ExeNames -Key $slicer.Key -Display $slicer.Display
            }
            if ($found) {
                Write-Host "Slicer $($slicer.Key): installed, exe at $found" -ForegroundColor Green
            } else {
                Write-Host "FAILED for slicer $($slicer.Key): the installer ran but no $($slicer.ExeNames -join ' / ') was found afterwards at $defaultDir or $pfDir. Nothing recorded in bridge-config.json." -ForegroundColor Red
                continue
            }
        }
        # Record the path in bridge-config.json (only when the
        # configured path is blank or points at a missing exe -
        # a working local path is never overwritten).
        try {
            $cfgJson = Get-Content $configPath -Raw | ConvertFrom-Json
            $current = $cfgJson.($slicer.ConfigKey)
            $currentWorks = $current -and (Test-Path $current)
            if (-not $currentWorks) {
                $cfgJson | Add-Member -NotePropertyName $slicer.ConfigKey -NotePropertyValue $found -Force
                $cfgJson | ConvertTo-Json -Depth 10 | Set-Content $configPath -Encoding UTF8
                Write-Host "Slicer $($slicer.Key): path written to bridge-config.json." -ForegroundColor Green
            }
        } catch {
            Write-Host "WARNING: slicer $($slicer.Key) is at $found but its path could not be written to bridge-config.json ($($_.Exception.Message)). The bridge's SlicerSetup will discover it on first start." -ForegroundColor Yellow
        }
    }
} catch {
    Write-Host "WARNING: the slicer install step failed ($($_.Exception.Message)). The bridge install continues; the bridge's SlicerSetup and self-test will surface any missing slicer on first start." -ForegroundColor Yellow
}

# --- 3c. Firewall: slice service port (Private profile) -------------
# BRIDGE SLICE SERVICE (2026.1128.1774): the LAN slice-service
# listener binds the configured slice port (default 8092) on
# the LAN interfaces, so the Windows Firewall must allow
# inbound TCP to the bridge exe on that port - Private
# profile only (the shop LAN), never Public. The rule is
# per-exe, so a stale rule for a moved exe is replaced.
# Warn-and-continue: a failed rule never blocks the
# install - the service still answers on loopback, and the
# self-test's slice_service check will say so.
try {
    if ($SlotDir) { throw 'slot build - firewall step skipped (rule already points at app junction)' }
    $sliceEnabled = $true
    $slicePort = 8092
    try {
        $cfgJson = Get-Content $configPath -Raw | ConvertFrom-Json
        if ($null -ne $cfgJson.slice_service_enabled) { $sliceEnabled = [bool]$cfgJson.slice_service_enabled }
        if ($null -ne $cfgJson.slice_service_port -and $cfgJson.slice_service_port -is [int] -and $cfgJson.slice_service_port -ge 1 -and $cfgJson.slice_service_port -le 65535) { $slicePort = $cfgJson.slice_service_port }
    } catch {
        Write-Host "WARNING: could not read slice service settings from bridge-config.json ($($_.Exception.Message)); using port 8092." -ForegroundColor Yellow
    }
    if (-not $sliceEnabled) {
        Write-Host 'Slice service is disabled in bridge-config; no firewall rule added.' -ForegroundColor Green
    } else {
        $exePath = Join-Path $appDir 'C3DBridge.exe'
        $ruleName = 'C3D Bridge Slice Service'
        Get-NetFirewallRule -DisplayName $ruleName -ErrorAction SilentlyContinue | Remove-NetFirewallRule -ErrorAction SilentlyContinue
        New-NetFirewallRule -DisplayName $ruleName -Direction Inbound -Program $exePath -Protocol TCP -LocalPort $slicePort -Profile Private -Action Allow | Out-Null
        Write-Host "Firewall rule '$ruleName' added: inbound TCP $slicePort to $exePath (Private profile)." -ForegroundColor Green
    }
} catch {
    Write-Host "WARNING: could not add the slice-service firewall rule ($($_.Exception.Message)). The slice service still answers on loopback; add the rule by hand in Windows Defender Firewall if LAN callers cannot reach it." -ForegroundColor Yellow
}

# --- 4. Start at logon (Scheduled Task, current user) ------------------
$taskName = 'C3D Print Bridge'
try {
    if ($SlotDir) { throw 'slot build - scheduled task unchanged (app junction)' }
    $action = New-ScheduledTaskAction -Execute (Join-Path $appDir 'C3DBridge.exe') -WorkingDirectory $appDir
    $trigger = New-ScheduledTaskTrigger -AtLogOn -User $env:USERNAME
    $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 1) -StartWhenAvailable
    # PROMPT-FREE UPDATES (2026.1206.1806): run ELEVATED (RunLevel
    # Highest). Without this the task runs with a filtered token
    # and the bridge is non-elevated — then every update script
    # has to self-elevate with -Verb RunAs and Windows pops a
    # UAC prompt the bridge waits on (Dec 6 04:15: the 1802
    # update sat unclicked until 07:57 because the task had no
    # RunLevel — the Nov 29, 2026 slice-service finding). The
    # task stays Interactive (tray icon needs the user session);
    # Highest only gives it the full admin token. The installer
    # itself runs elevated, so registering a Highest task works
    # here; -Force re-registers the existing task, so an update
    # repairs an older non-elevated registration in place.
    $principal = New-ScheduledTaskPrincipal -UserId $env:USERNAME -LogonType Interactive -RunLevel Highest
    Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Settings $settings -Principal $principal -Force | Out-Null
    Write-Host 'Scheduled Task "C3D Print Bridge" registered: the bridge starts when you sign in, elevated (RunLevel Highest) so updates install without a UAC prompt.' -ForegroundColor Green
    Write-Host 'Note: it runs while you are signed in. If the PC restarts and nobody signs in, it does not run until sign-in.'
} catch {
    Write-Host "Could not register the Scheduled Task ($($_.Exception.Message))." -ForegroundColor Yellow
    Write-Host "Fallback: double-click $appDir\C3DBridge.exe whenever you want the bridge running, or re-run this installer."
}

# --- 4b. Bridge watchdog (Scheduled Task, every 5 minutes) -------------
# 2026.1204.1795-watchdog (Marlena, Dec 4, 2026: the watchdog
# ships in the repo via the normal updater path, never
# hand-installed): Watch-C3DBridge.ps1 (copied to $InstallDir
# above) reads the bridge's bridge-health.json every 5 minutes
# and restarts the bridge (schtasks /End + /Run) when no real
# work has happened in ~10 minutes. The task runs as the
# installing user - Register-ScheduledTask for the current user
# from this elevated installer stores no password - and only
# while that user is signed in, the same session scope as the
# bridge itself. Warn-and-continue: a failed watchdog task
# never blocks the install - the bridge ensures it again on
# its next startup (BridgeWatchdog.EnsureAsync), and the next
# update re-registers it. The script is invoked in-process
# with & (the 2026.1125.1766 lesson: `powershell -File
# <script> -NamedParam ...` can silently drop parameters on
# this machine).
try {
    if ($SlotDir) { throw 'slot build - watchdog task unchanged' }
    $watchdogScript = Join-Path $InstallDir 'Watch-C3DBridge.ps1'
    if (Test-Path $watchdogScript) {
        & $watchdogScript -EnsureTask
        if ($LASTEXITCODE -eq 0) {
            Write-Host 'Watchdog task "C3D Bridge Watchdog" registered: the bridge is checked every 5 minutes and restarted when it stops doing work.' -ForegroundColor Green
        } else {
            Write-Host "WARNING: the watchdog task could not be registered (exit $LASTEXITCODE). The bridge will try again on its next startup." -ForegroundColor Yellow
        }
    } else {
        Write-Host 'WARNING: Watch-C3DBridge.ps1 is not in the install folder, so the watchdog task was not registered. It arrives with the next full bridge update.' -ForegroundColor Yellow
    }
} catch {
    Write-Host "WARNING: the watchdog task could not be registered ($($_.Exception.Message)). The bridge will try again on its next startup." -ForegroundColor Yellow
}


# --- 4c. A/B update supervisor migration -------------------------------
# 2026.1212.0758-ab-update-supervisor (Marlena, Dec 12 2026):
# read-only manifest pull, A/B slots, separate supervisor.
# This normal install is the ONE migration step: shared state
# moves to state\ (symlinked back into app\), the supervisor
# exe is pinned under supervisor\ (copied only when absent -
# it rarely changes), update-state.json names the active
# slot, and a 5-minute task runs the supervisor pass. Later
# updates never run this installer against the live app; the
# supervisor builds the inactive slot (-SlotDir) and switches
# the app junction after a health gate. Warn-and-continue: a
# migration failure leaves the legacy updater working.
if (-not $SlotDir) {
    try {
        $stateDir = Join-Path $InstallDir 'state'
        New-Item -ItemType Directory -Force -Path $stateDir | Out-Null
        foreach ($shared in @('bridge-config.json','bridge-key.txt','bridge.log')) {
            $inApp = Join-Path $appDir $shared
            $inState = Join-Path $stateDir $shared
            $isLink = (Test-Path $inApp) -and ((Get-Item $inApp -Force).LinkType)
            if ((Test-Path $inApp) -and -not $isLink -and -not (Test-Path $inState)) {
                Move-Item $inApp $inState -Force
            } elseif ((Test-Path $inApp) -and -not $isLink -and (Test-Path $inState)) {
                Remove-Item $inApp -Force
            }
            if ((Test-Path $inState) -and -not (Test-Path $inApp)) {
                try { New-Item -ItemType SymbolicLink -Path $inApp -Target $inState | Out-Null }
                catch { Copy-Item $inState $inApp -Force }
            }
        }
        $failedState = Join-Path $stateDir 'failed-slices'
        $failedApp = Join-Path $appDir 'failed-slices'
        New-Item -ItemType Directory -Force -Path $failedState | Out-Null
        if ((Test-Path $failedApp) -and -not (Get-Item $failedApp -Force).LinkType) {
            Get-ChildItem $failedApp -Force -ErrorAction SilentlyContinue | Move-Item -Destination $failedState -Force -ErrorAction SilentlyContinue
            Remove-Item $failedApp -Recurse -Force -ErrorAction SilentlyContinue
        }
        if (-not (Test-Path $failedApp)) {
            try { New-Item -ItemType SymbolicLink -Path $failedApp -Target $failedState | Out-Null }
            catch { New-Item -ItemType Directory -Force -Path $failedApp | Out-Null }
        }
        $supervisorDir = Join-Path $InstallDir 'supervisor'
        New-Item -ItemType Directory -Force -Path $supervisorDir | Out-Null
        # 2026.1212.0938-supervisor-reconcile: ALWAYS refresh
        # the pinned supervisor from the just-installed app.
        # Copy-only-when-absent meant the pinned supervisor
        # never received new code (incl. restart-on-switch-
        # failure), and stale update-state looped it every
        # 5 minutes Dec 12 2026. Locked files rename aside.
        $verOut = & (Join-Path $appDir 'C3DBridge.exe') --version 2>$null
        $ver = ''
        if ($verOut -match '(\d+\.\d+\.\d+(?:-[A-Za-z0-9._-]*)?)') { $ver = $Matches[1] }
        foreach ($srcFile in (Get-ChildItem $appDir -File -Force -ErrorAction SilentlyContinue)) {
            if ($srcFile.Name -in @('bridge-config.json','bridge-key.txt','bridge.log','bridge-health.json')) { continue }
            $destFile = Join-Path $supervisorDir $srcFile.Name
            try { Copy-Item $srcFile.FullName $destFile -Force -ErrorAction Stop }
            catch {
                try { Move-Item $destFile ($destFile + '.aside-' + (Get-Date -Format 'yyyyMMddHHmmss')) -Force -ErrorAction Stop } catch { }
                Copy-Item $srcFile.FullName $destFile -Force
            }
        }
        if ($ver) { Set-Content (Join-Path $supervisorDir 'supervisor-version.txt') $ver -Encoding UTF8 }
        Write-Host "Update supervisor refreshed under supervisor\ ($ver)." -ForegroundColor Green
        # Reconcile update-state.json to the installed app on
        # EVERY normal install (in-place self-update is the
        # divergence source). Preserve previous slot/version;
        # clear the manifest ETag when the version changed.
        $stateFile = Join-Path $InstallDir 'update-state.json'
        $prevSlot = ''; $prevVer = ''
        if (Test-Path $stateFile) {
            try {
                $oldState = Get-Content $stateFile -Raw | ConvertFrom-Json
                $prevSlot = [string]$oldState.previous_slot
                $prevVer = [string]$oldState.previous_version
            } catch { }
        }
        $appItem = Get-Item $appDir -Force -ErrorAction SilentlyContinue
        $activeSlot = 'app'
        if ($appItem -and $appItem.LinkType -and $appItem.Target) {
            $targetName = Split-Path ([string]$appItem.Target) -Leaf
            if ($targetName -in @('app-a','app-b')) { $activeSlot = $targetName }
        }
        $slotState = [ordered]@{
            active_slot = $activeSlot; active_version = $ver
            previous_slot = $prevSlot; previous_version = $prevVer
            manifest_etag = ''; last_result = 'reconciled'
            last_reason = 'installer reconciled state to installed app'; updated_utc = ''
        }
        $slotState | ConvertTo-Json | Set-Content $stateFile -Encoding UTF8
        Write-Host "A/B update state reconciled (active slot $activeSlot, $ver)." -ForegroundColor Green
        $supAction = New-ScheduledTaskAction -Execute (Join-Path $supervisorDir 'C3DBridge.exe') -Argument "--update-supervisor --install-dir `"$InstallDir`"" -WorkingDirectory $supervisorDir
        $supTrigger = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(2) -RepetitionInterval (New-TimeSpan -Minutes 5)
        $supSettings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable -MultipleInstances IgnoreNew
        $supPrincipal = New-ScheduledTaskPrincipal -UserId $env:USERNAME -LogonType Interactive -RunLevel Highest
        # Respect a deliberately disabled supervisor task:
        # Register -Force re-enabled it Dec 12 2026 and the
        # loop resumed. Preserve Disabled across installs.
        $supWasDisabled = $false
        try { $existingSup = Get-ScheduledTask -TaskName 'C3D Bridge Update Supervisor' -ErrorAction Stop; if ($existingSup.State -eq 'Disabled') { $supWasDisabled = $true } } catch { }
        Register-ScheduledTask -TaskName 'C3D Bridge Update Supervisor' -Action $supAction -Trigger $supTrigger -Settings $supSettings -Principal $supPrincipal -Force | Out-Null
        if ($supWasDisabled) { Disable-ScheduledTask -TaskName 'C3D Bridge Update Supervisor' | Out-Null; Write-Host 'Update supervisor task was Disabled and stays Disabled (deliberate state preserved).' -ForegroundColor Yellow }
        else { Write-Host 'Scheduled Task "C3D Bridge Update Supervisor" registered: read-only manifest pull every 5 minutes.' -ForegroundColor Green }
    } catch {
        Write-Host "WARNING: A/B supervisor migration failed ($($_.Exception.Message)). Legacy updater still works; migration retries on the next install." -ForegroundColor Yellow
    }
}

# --- 5. Self-test ------------------------------------------------------
Write-Host ''
Write-Host '--- Self-test ---' -ForegroundColor Cyan
if ($FromUpdate) {
    # A hung self-test (ftp_cache) must not hold an update
    # open; the running bridge self-tests on its own cycle.
    Write-Host 'Skipped during bridge update (bridge runs its own self-test after start).'
} else {
    $stProc = Start-Process -FilePath (Join-Path $appDir 'C3DBridge.exe') -ArgumentList '--self-test' -PassThru -NoNewWindow
    if (-not $stProc.WaitForExit(120000)) {
        Write-Host 'Self-test timed out after 120s - killing it; install continues.' -ForegroundColor Yellow
        & taskkill.exe /PID $stProc.Id /T /F 2>$null | Out-Null
    }
}
Write-Host ''
Write-Host '=== Installer finished ===' -ForegroundColor Cyan
Write-Host "App folder: $appDir"
if (-not (Test-Path (Join-Path $appDir 'bridge-key.txt'))) {
    Write-Host 'Bridge API key: NOT stored yet. After the dashboard plugin update ships the "Bridge key" page, run:' -ForegroundColor Yellow
    Write-Host "  $appDir\C3DBridge.exe setup" -ForegroundColor Yellow
    Write-Host 'and paste the key when asked (input is hidden). Until then the bridge reports local printer status only.'
}
# Start after install: a git update was already checked for on purpose,
# so it starts without asking. A fresh install asks first (safety check).
# Always start the bridge after install: that is the point of the
# software. No prompt, fresh or update. Exit from the tray if needed.
# 2026.1204.1795-watchdog: remove the update lock first, so the
# watchdog (which runs every 5 minutes) can judge the freshly
# started bridge on its next run.
if ($SlotDir) {
    Write-Host "Slot built at $appDir - supervisor owns the switch." -ForegroundColor Green
    return
}
Remove-Item $updateLock -Force -ErrorAction SilentlyContinue
Start-ScheduledTask -TaskName 'C3D Print Bridge' -ErrorAction SilentlyContinue
Write-Host 'Bridge started.' -ForegroundColor Green
Write-Host '  - or just double-click C3DBridge.exe in the app folder. Either way, it shows as a tray icon by the clock.'
Write-Host 'Right-click the tray icon for Configure (printer list, Scan, access codes, dashboard key), Self-test, Get updates, and Exit.'
