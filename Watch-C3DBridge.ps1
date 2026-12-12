# Watch-C3DBridge.ps1 - external watchdog for the C3D Print Bridge.
#
# 2026.1204.1795-watchdog (Marlena, Dec 4, 2026): after the bridge
# stalled while heartbeating (thermal jobs Pending, X2D dispatch
# never confirmed - Dec 4, 2026, ~19:16-19:19 EST), the bridge
# alone cannot be trusted to notice it stopped working. This
# script is the outside check: a scheduled task ("C3D Bridge
# Watchdog") runs it every 5 minutes; it reads the bridge's
# bridge-health.json and restarts the bridge when no real work
# has happened.
#
# DELIVERY (Marlena, Dec 4, 2026: GitHub, not manual install):
# this file travels in the bridge repo (repo root, next to
# Restart-C3DBridge.ps1). The installer copies it to the install
# folder on every install/update and registers the scheduled
# task; the bridge itself re-ensures the task on every startup.
# Nothing here is ever installed by hand on 3d1PC.
#
# WHAT IT WATCHES (the health file, not the heartbeat): the
# bridge stamps bridge-health.json once per completed worker
# tick with per-section timestamps (last_tick_utc,
# last_job_poll_utc, last_thermal_poll_utc, ...). A live
# heartbeat does NOT prove work is happening - the Dec 4 stall
# proved that - so the heartbeat is deliberately never read
# here. The three failure shapes:
#   - bridge process missing -> start it (unless the owner
#     stopped it cleanly - see "stopped" below).
#   - loop dead: last_tick_utc stops advancing.
#   - loop alive but no work: last_tick_utc advances while a
#     section stamp goes stale.
#
# THRESHOLDS (FINAL - Dec 4, 2026: confirmed against the
# stall diagnosis from the live bridge, Dec 4, 19:36-19:52
# EST): StaleMinutes 10 (a healthy bridge completes a job
# poll every 30 s, so 10 min is 20 missed polls; it matches
# the dashboard's "heartbeat older than 10 min is stale"
# convention). Real poll intervals, from the bridge source
# (Models.cs defaults + the worker tick): job poll 30 s,
# heartbeat 60 s, farm poll every tick (~5 s + work time),
# status poll expected every 30 s. ActivePrintStaleMinutes 30
# (a print that is actively progressing - progress moved
# recently - gets more patience, because a restart mid-print
# loses monitoring state). MaxRestartsPerHour 3.
#
# WHAT A STALE SECTION MEANS: the diagnosis proved the loop
# can tick (last_tick_utc fresh, heartbeat fresh) while the
# job poll never completes - the dashboard rejected the API
# key and the job-poll block (jobs + thermal, same block) and
# the farm poll were skipped on every tick. So the watchdog
# restarts on a stale JOB or FARM stamp with a fresh tick,
# not only on a dead loop. last_thermal_poll_utc is stamped
# in the same block as the job poll, so the job-poll check
# covers thermal. last_status_poll_utc is deliberately NOT a
# trigger: per-printer status stalls (offline U1, Bambu FTP
# SEC_E_INVALID_TOKEN) persisted after the Dec 4 restart and
# are not fixed by one - the bridge's own [stall] warnings
# already report them. The health file also carries
# last_key_rejected_utc: when a restart is decided (or the
# loop guard trips) while the key is rejected, the reason
# names it and tells the operator to re-copy the key from
# the dashboard settings - a restart cannot fix a genuinely
# revoked/rotated key.
#
# SAFETY RULES:
# - Restart ONLY via schtasks /End + /Run on "C3D Print
#   Bridge" (the same procedure as Restart-C3DBridge.ps1).
#   The bridge exe is NEVER started directly: its API key is
#   DPAPI-encrypted under the Admin user, so a bridge started
#   by this script's user (or SYSTEM) could not unwrap it.
#   The scheduled task relaunches it as Admin.
# - A bridge the owner stopped cleanly (health status
#   "stopped", written only on tray Exit / Ctrl+C) is NEVER
#   restarted. A kill (schtasks /End, crash, power loss)
#   never writes "stopped", so a crashed bridge still reads
#   "running" and is restarted.
# - Restart-loop guard: at most MaxRestartsPerHour restarts
#   in any rolling hour. Past that, the script stops
#   restarting and writes bridge-watchdog-NEEDS-HUMAN.txt
#   (next to this script). It resumes automatically when a
#   later check finds the bridge healthy again (the marker
#   is cleared then), or when a human deletes the marker
#   after fixing the cause. It never loops forever.
# - While a bridge update/install is running (the
#   bridge-updating.lock file exists, written by the
#   installer and the updater), the script does NOTHING:
#   restarting a bridge mid-install would race the publish.
#   A lock older than 60 minutes is treated as stale (an
#   install never takes that long) and removed.
# - A bridge that writes no health file (an older version
#   than 2026.1204.1795-watchdog) is never restarted on
#   that basis: restarting the same old binary cannot fix
#   it, and the updater is what delivers the new binary.
#
# LOGGING: every run appends one line (decision + reason) to
# bridge-watchdog.log next to this script, plus detail lines
# for restarts. The log lives in the install folder (NOT the
# app folder), so a bridge reinstall - which wipes the app
# folder - never takes the watchdog's history with it.
#
# TESTING: dot-source this file to load only its functions
# (the main flow at the bottom does not run when
# dot-sourced), then call Test-ShouldRestart with synthetic
# inputs - see harness/watchdog-harness/
# Test-WatchdogDecisions.ps1. -DryRun runs the real decision
# against real files and logs what it WOULD do, without
# running schtasks or changing any state.
#
# Windows PowerShell 5.1 only: no ??, no ?:, no PS7-only
# syntax anywhere in this file.

param(
    [switch]$EnsureTask,
    [switch]$DryRun,
    [string]$InstallDir = $PSScriptRoot,
    [int]$StaleMinutes = 10,
    [int]$ActivePrintStaleMinutes = 30,
    [int]$MaxRestartsPerHour = 3
)

$BridgeTaskName = 'C3D Print Bridge'
$WatchdogTaskName = 'C3D Bridge Watchdog'
$AppDir = Join-Path $InstallDir 'app'
$HealthPath = Join-Path $AppDir 'bridge-health.json'
$LogPath = Join-Path $InstallDir 'bridge-watchdog.log'
$StatePath = Join-Path $InstallDir 'bridge-watchdog-state.json'
$MarkerPath = Join-Path $InstallDir 'bridge-watchdog-NEEDS-HUMAN.txt'
$UpdateLockPath = Join-Path $InstallDir 'bridge-updating.lock'

function Write-WatchdogLog {
    param([string]$Message)
    $line = "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') $Message"
    try { Add-Content -Path $LogPath -Value $line -ErrorAction Stop } catch { }
    Write-Host $line
}

function ConvertFrom-IsoUtc {
    param([string]$Value)
    if ([string]::IsNullOrWhiteSpace($Value)) { return $null }
    try { return [datetimeoffset]::Parse($Value, [cultureinfo]::InvariantCulture).UtcDateTime }
    catch { return $null }
}

function ConvertTo-IsoUtc {
    param([datetime]$Value)
    return $Value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'")
}

function Get-Health {
    if (-not (Test-Path $HealthPath)) { return $null }
    try {
        $raw = Get-Content -Path $HealthPath -Raw -ErrorAction Stop
        return ConvertFrom-Json -InputObject $raw -ErrorAction Stop
    } catch {
        Write-WatchdogLog "WARNING: bridge-health.json could not be read ($($_.Exception.Message)); treating the bridge as unwatched this run."
        return $null
    }
}

function Get-BridgeProcess {
    $procs = @(Get-Process C3DBridge -ErrorAction SilentlyContinue)
    if ($procs.Count -eq 0) { return $null }
    return $procs[0]
}

function Test-UpdateInProgress {
    if (-not (Test-Path $UpdateLockPath)) { return $false }
    try {
        $age = (Get-Date) - (Get-Item $UpdateLockPath).LastWriteTime
        if ($age.TotalMinutes -gt 12) {
            # UPDATE-TIMEOUT (2026.1211.2153): the updater and
            # installer touch this lock every few seconds
            # while alive, so 12 min untouched = hung update.
            # Recover instead of skipping for 60 min while
            # printers idle: kill stuck updater/installer,
            # roll back from app-rollback when present,
            # clear the lock, restart the bridge.
            Write-WatchdogLog "Update lock untouched for $([math]::Floor($age.TotalMinutes)) minutes (hung update); recovering."
            Recover-StuckUpdate
            return $false
        }
        return $true
    } catch {
        return $true
    }
}

function Recover-StuckUpdate {
    # Kill only processes whose command line names the
    # updater/installer scripts - never anything else.
    try {
        $stuck = @(Get-CimInstance Win32_Process -ErrorAction SilentlyContinue | Where-Object {
            $_.CommandLine -and ($_.CommandLine -match 'C3DBridge-update\.ps1' -or $_.CommandLine -match 'Install-C3DBridge\.ps1') -and $_.ProcessId -ne $PID
        })
        foreach ($s in $stuck) {
            Write-WatchdogLog "Killing stuck update process PID $($s.ProcessId)."
            & taskkill.exe /PID $s.ProcessId /T /F 2>$null | Out-Null
        }
    } catch {
        Write-WatchdogLog "WARNING: stuck-update process scan failed ($($_.Exception.Message))."
    }
    Start-Sleep -Seconds 3
    Get-Process C3DBridge -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 2
    $rollbackDir = Join-Path $InstallDir 'app-rollback'
    $markerPath = Join-Path $InstallDir 'bridge-update-pending.json'
    $rolledBack = $false
    if (Test-Path (Join-Path $rollbackDir 'C3DBridge.exe')) {
        try {
            if (Test-Path $AppDir) { Remove-Item $AppDir -Recurse -Force -ErrorAction Stop }
            New-Item -ItemType Directory -Path $AppDir -Force | Out-Null
            Copy-Item (Join-Path $rollbackDir '*') $AppDir -Recurse -Force -ErrorAction Stop
            Remove-Item $rollbackDir -Recurse -Force -ErrorAction SilentlyContinue
            $rolledBack = $true
            Write-WatchdogLog 'Rolled back to the pre-update bridge (app-rollback restored).'
        } catch {
            Write-WatchdogLog "WARNING: rollback restore failed ($($_.Exception.Message)); app-rollback kept at $rollbackDir."
        }
    }
    try {
        $status = if ($rolledBack) { 'rolled_back' } else { 'failed' }
        $detail = if ($rolledBack) { 'Watchdog: update hung (lock untouched 12+ min); killed updater and rolled back.' } else { 'Watchdog: update hung (lock untouched 12+ min); killed updater, no rollback copy present.' }
        $prev = $null
        if (Test-Path $markerPath) { try { $prev = Get-Content $markerPath -Raw | ConvertFrom-Json } catch { } }
        [ordered]@{
            target_version = if ($prev) { [string]$prev.target_version } else { '' }
            from_version = if ($prev) { [string]$prev.from_version } else { '' }
            command_id = if ($prev) { [string]$prev.command_id } else { '' }
            status = $status
            detail = $detail
            started_utc = if ($prev) { [string]$prev.started_utc } else { '' }
            updated_utc = (Get-Date).ToUniversalTime().ToString('o')
        } | ConvertTo-Json | Set-Content -Path $markerPath -Encoding ASCII
    } catch { }
    Remove-Item $UpdateLockPath -Force -ErrorAction SilentlyContinue
    $null = & schtasks.exe /Run /TN $BridgeTaskName 2>&1
    Write-WatchdogLog 'Stuck-update recovery done; bridge task restarted.'
}

function Test-ActivelyProgressing {
    param([object]$Health, [datetime]$Now, [int]$WindowMinutes)
    if ($null -eq $Health -or $null -eq $Health.printers) { return $false }
    foreach ($p in $Health.printers) {
        if ($p.state -eq 'printing') {
            $changed = ConvertFrom-IsoUtc $p.last_progress_change_utc
            if ($null -ne $changed -and ($Now - $changed).TotalMinutes -le $WindowMinutes) { return $true }
        }
    }
    return $false
}

function Get-RestartState {
    $state = @{ restarts = @() }
    if (Test-Path $StatePath) {
        try {
            $loaded = Get-Content -Path $StatePath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
            if ($null -ne $loaded.restarts) { $state.restarts = @($loaded.restarts) }
        } catch {
            Write-WatchdogLog "WARNING: bridge-watchdog-state.json could not be read; restart history starts empty this run."
        }
    }
    # Prune entries older than 60 minutes (rolling window).
    $cutoff = [datetime]::UtcNow.AddMinutes(-60)
    $kept = @()
    foreach ($entry in $state.restarts) {
        $when = ConvertFrom-IsoUtc ([string]$entry)
        if ($null -ne $when -and $when -ge $cutoff) { $kept += $entry }
    }
    $state.restarts = $kept
    return $state
}

function Save-RestartState {
    param([hashtable]$State)
    try {
        $json = @{ restarts = @($State.restarts) } | ConvertTo-Json -Compress
        Set-Content -Path $StatePath -Value $json -ErrorAction Stop
    } catch {
        Write-WatchdogLog "WARNING: could not save bridge-watchdog-state.json ($($_.Exception.Message)); the restart budget may be under-counted next run."
    }
}

# The decision, kept pure (no file or process access) so the
# harness can call it with synthetic inputs. Returns a
# hashtable: @{ Decision = 'ok'|'restart'|'needs-human'|'skip';
# Reason = '...' }.
function Test-ShouldRestart {
    param(
        [object]$Health,
        [bool]$BridgeRunning,
        [datetime]$Now,
        [int]$RestartsLastHour,
        [bool]$UpdateInProgress,
        [int]$StaleMinutes = 10,
        [int]$ActivePrintStaleMinutes = 30,
        [int]$MaxRestartsPerHour = 3,
        # Plain [datetime] with a MinValue sentinel, NOT
        # [Nullable[datetime]]: under Windows PowerShell 5.1
        # a Nullable[datetime] parameter bound with a
        # [datetime] arrives as a plain DateTime whose
        # .Value is empty, so ($Now - $x.Value) throws
        # "Cannot find an overload for op_Subtraction"
        # (proved on 3d1PC Dec 4, 21:08 - killed the very
        # first decision case). A $null start time passed
        # by the main flow coerces to MinValue, which the
        # guard below treats as "unknown".
        [datetime]$ProcessStartTime = [datetime]::MinValue
    )

    if ($UpdateInProgress) {
        return @{ Decision = 'skip'; Reason = 'bridge update/install in progress (lock file present)' }
    }

    if (-not $BridgeRunning) {
        if ($null -ne $Health -and $Health.status -eq 'stopped') {
            return @{ Decision = 'skip'; Reason = 'bridge was stopped cleanly by the owner; leaving it down' }
        }
        if ($RestartsLastHour -ge $MaxRestartsPerHour) {
            return @{ Decision = 'needs-human'; Reason = "bridge process is not running and $RestartsLastHour restart(s) already used in the last hour (max $MaxRestartsPerHour)" }
        }
        return @{ Decision = 'restart'; Reason = 'bridge process is not running' }
    }

    # The bridge is running. A process started within the
    # stale window gets grace: it may not have written its
    # first health tick yet.
    if ($ProcessStartTime -ne [datetime]::MinValue -and ($Now - $ProcessStartTime).TotalMinutes -le $StaleMinutes) {
        $age = [math]::Floor(($Now - $ProcessStartTime).TotalMinutes)
        return @{ Decision = 'ok'; Reason = "bridge started $age minute(s) ago, within the $StaleMinutes-minute grace period" }
    }

    if ($null -eq $Health) {
        return @{ Decision = 'skip'; Reason = 'bridge is running but writes no health file (older bridge version?) - the watchdog cannot judge it, so it will not restart it' }
    }

    $lastTick = ConvertFrom-IsoUtc $Health.last_tick_utc
    if ($null -eq $lastTick) {
        if ($RestartsLastHour -ge $MaxRestartsPerHour) {
            return @{ Decision = 'needs-human'; Reason = "bridge has never completed a health tick and $RestartsLastHour restart(s) already used in the last hour (max $MaxRestartsPerHour)" }
        }
        return @{ Decision = 'restart'; Reason = 'bridge has never completed a health tick' }
    }

    $stale = ($Now - $lastTick).TotalMinutes
    $threshold = $StaleMinutes
    $patient = Test-ActivelyProgressing -Health $Health -Now $Now -WindowMinutes $ActivePrintStaleMinutes
    if ($patient) { $threshold = $ActivePrintStaleMinutes }
    if ($stale -gt $threshold) {
        if ($RestartsLastHour -ge $MaxRestartsPerHour) {
            return @{ Decision = 'needs-human'; Reason = "no successful poll in $([math]::Floor($stale)) minute(s) (threshold $threshold minutes) and $RestartsLastHour restart(s) already used in the last hour (max $MaxRestartsPerHour)" }
        }
        return @{ Decision = 'restart'; Reason = "no successful poll in $([math]::Floor($stale)) minute(s) (threshold $threshold minutes)" }
    }

    # The tick is fresh. The Dec 4 stall proved that is not
    # enough: the loop ticked while the job poll never
    # completed - the dashboard rejected the API key, so the
    # job-poll block (jobs + thermal, same block) and the farm
    # poll were skipped on every tick, while the heartbeat
    # stayed fresh. A stale section stamp with a fresh tick
    # is the tripwire. last_thermal_poll_utc rides in the same
    # block as the job poll, so the job-poll check covers
    # thermal. last_status_poll_utc is NOT checked here on
    # purpose: per-printer status stalls (offline printer,
    # Bambu FTP failures) persist across restarts and are not
    # fixed by one; the bridge's own [stall] warnings report
    # them.
    $keyNote = ''
    $keyRejectedAt = ConvertFrom-IsoUtc $Health.last_key_rejected_utc
    if ($null -ne $keyRejectedAt -and ($Now - $keyRejectedAt).TotalMinutes -le $StaleMinutes) {
        $keyNote = '; the dashboard rejected the bridge API key - re-copy the key from the dashboard settings (see SETUP.md); a restart cannot fix a genuinely revoked/rotated key'
    }

    # A bridge with no API key configured never runs the
    # job/farm poll blocks by design, so its section stamps
    # stay null forever. Restarting it cannot help - the
    # owner must run bridge setup. (A health file from before
    # this field existed has no has_api_key at all; a missing
    # field is treated as "key present" and the bridge is
    # judged by its stamps.)
    if ($null -ne $Health.has_api_key -and $Health.has_api_key -eq $false) {
        return @{ Decision = 'skip'; Reason = 'bridge has no API key configured - run bridge setup; restarting cannot help' }
    }

    $lastJob = ConvertFrom-IsoUtc $Health.last_job_poll_utc
    if ($null -eq $lastJob) {
        if ($RestartsLastHour -ge $MaxRestartsPerHour) {
            return @{ Decision = 'needs-human'; Reason = "bridge has never completed a job poll and $RestartsLastHour restart(s) already used in the last hour (max $MaxRestartsPerHour)$keyNote" }
        }
        return @{ Decision = 'restart'; Reason = "bridge has never completed a job poll$keyNote" }
    }
    $jobStale = ($Now - $lastJob).TotalMinutes
    if ($jobStale -gt $threshold) {
        if ($RestartsLastHour -ge $MaxRestartsPerHour) {
            return @{ Decision = 'needs-human'; Reason = "no completed job poll in $([math]::Floor($jobStale)) minute(s) (threshold $threshold minutes) and $RestartsLastHour restart(s) already used in the last hour (max $MaxRestartsPerHour)$keyNote" }
        }
        return @{ Decision = 'restart'; Reason = "no completed job poll in $([math]::Floor($jobStale)) minute(s) (threshold $threshold minutes)$keyNote" }
    }

    # The farm poller runs on EVERY tick and is the single
    # starter for farm jobs: a dispatch the farm poller never
    # picks up never starts a print. A stale farm stamp with
    # a fresh tick and a fresh job poll means the farm poller
    # itself is throwing every tick.
    $lastFarm = ConvertFrom-IsoUtc $Health.last_farm_poll_utc
    if ($null -eq $lastFarm) {
        if ($RestartsLastHour -ge $MaxRestartsPerHour) {
            return @{ Decision = 'needs-human'; Reason = "bridge has never completed a farm poll and $RestartsLastHour restart(s) already used in the last hour (max $MaxRestartsPerHour)$keyNote" }
        }
        return @{ Decision = 'restart'; Reason = "bridge has never completed a farm poll$keyNote" }
    }
    $farmStale = ($Now - $lastFarm).TotalMinutes
    if ($farmStale -gt $threshold) {
        if ($RestartsLastHour -ge $MaxRestartsPerHour) {
            return @{ Decision = 'needs-human'; Reason = "no completed farm poll in $([math]::Floor($farmStale)) minute(s) (threshold $threshold minutes) and $RestartsLastHour restart(s) already used in the last hour (max $MaxRestartsPerHour)$keyNote" }
        }
        return @{ Decision = 'restart'; Reason = "no completed farm poll in $([math]::Floor($farmStale)) minute(s) (threshold $threshold minutes)$keyNote" }
    }

    $staleText = [math]::Floor($stale)
    if ($patient) {
        return @{ Decision = 'ok'; Reason = "last tick $staleText minute(s) ago (threshold $threshold minutes - a print is actively progressing, so the watchdog is more patient)" }
    }
    return @{ Decision = 'ok'; Reason = "last tick $staleText minute(s) ago (threshold $threshold minutes)" }
}

function Restart-Bridge {
    param([string]$Reason, [switch]$DryRun)
    if ($DryRun) {
        Write-WatchdogLog "DRY RUN: would restart the bridge ($Reason). No action taken."
        return @{ Success = $true; OldPid = $null; NewPid = $null }
    }
    $old = Get-Process C3DBridge -ErrorAction SilentlyContinue
    $oldPid = $null
    if ($old) { $oldPid = ($old | Select-Object -First 1).Id }
    Write-WatchdogLog "Restarting the bridge ($Reason)..."
    if ($old) {
        $null = & schtasks.exe /End /TN $BridgeTaskName 2>&1
        $deadline = (Get-Date).AddSeconds(15)
        while ((Get-Date) -lt $deadline) {
            if (-not (Get-Process C3DBridge -ErrorAction SilentlyContinue)) { break }
            Start-Sleep -Seconds 1
        }
        $left = @(Get-Process C3DBridge -ErrorAction SilentlyContinue)
        if ($left.Count -gt 0) {
            Write-WatchdogLog "Bridge did not stop on schtasks /End; force-stopping $($left.Count) process(es) (PIDs: $($left.Id -join ', '))."
            $left | Stop-Process -Force -ErrorAction SilentlyContinue
            Start-Sleep -Seconds 3
            $left = @(Get-Process C3DBridge -ErrorAction SilentlyContinue)
            if ($left.Count -gt 0) {
                Write-WatchdogLog "RESTART FAILED: $($left.Count) C3DBridge process(es) still running after force-stop. Not starting a new bridge over a running one."
                return @{ Success = $false; OldPid = $oldPid; NewPid = $null }
            }
        }
        Write-WatchdogLog 'Bridge stopped (0 C3DBridge processes).'
    }
    $null = & schtasks.exe /Run /TN $BridgeTaskName 2>&1
    Start-Sleep -Seconds 30
    $new = @(Get-Process C3DBridge -ErrorAction SilentlyContinue)
    if ($new.Count -eq 0) {
        Write-WatchdogLog "RESTART FAILED: no C3DBridge process running 30 seconds after schtasks /Run. Check bridge.log in $AppDir."
        return @{ Success = $false; OldPid = $oldPid; NewPid = $null }
    }
    $newPid = $new[0].Id
    Write-WatchdogLog "Bridge restarted (PID $oldPid -> $newPid)."
    return @{ Success = $true; OldPid = $oldPid; NewPid = $newPid }
}

function New-WatchdogTask {
    try {
        $scriptPath = Join-Path $InstallDir 'Watch-C3DBridge.ps1'
        if (-not (Test-Path $scriptPath)) {
            Write-WatchdogLog "Cannot register the watchdog task: $scriptPath not found."
            return $false
        }
        $action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument "-NoProfile -ExecutionPolicy Bypass -File `"$scriptPath`"" -WorkingDirectory $InstallDir
        $trigger = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) -RepetitionInterval (New-TimeSpan -Minutes 5) -RepetitionDuration (New-TimeSpan -Days 3650)
        $settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -StartWhenAvailable
        Register-ScheduledTask -TaskName $WatchdogTaskName -Action $action -Trigger $trigger -Settings $settings -Force | Out-Null
        Write-WatchdogLog "Watchdog task '$WatchdogTaskName' registered (every 5 minutes, as the current user)."
        return $true
    } catch {
        Write-WatchdogLog "Could not register the watchdog task ($($_.Exception.Message))."
        return $false
    }
}

# Main flow. Guarded so dot-sourcing this file (for the
# harness) loads only the functions above.
if ($MyInvocation.InvocationName -ne '.') {
    if ($EnsureTask) {
        if (New-WatchdogTask) { exit 0 } else { exit 1 }
    }

    $now = [datetime]::UtcNow
    $state = Get-RestartState
    $health = Get-Health
    $proc = Get-BridgeProcess
    $bridgeRunning = $null -ne $proc
    $updateInProgress = Test-UpdateInProgress

    $started = $null
    if ($null -ne $health) { $started = ConvertFrom-IsoUtc $health.started_utc }
    if ($null -eq $started -and $null -ne $proc) {
        try { $started = $proc.StartTime.ToUniversalTime() } catch { $started = $null }
    }

    $restartsLastHour = @($state.restarts).Count
    $decision = Test-ShouldRestart -Health $health -BridgeRunning $bridgeRunning -Now $now `
        -RestartsLastHour $restartsLastHour -UpdateInProgress $updateInProgress `
        -StaleMinutes $StaleMinutes -ActivePrintStaleMinutes $ActivePrintStaleMinutes `
        -MaxRestartsPerHour $MaxRestartsPerHour -ProcessStartTime $started

    if ($decision.Decision -eq 'ok') {
        Write-WatchdogLog "OK: $($decision.Reason)"
        if (-not $DryRun -and (Test-Path $MarkerPath)) {
            Remove-Item $MarkerPath -Force -ErrorAction SilentlyContinue
            Write-WatchdogLog 'Bridge healthy again; NEEDS-HUMAN marker cleared.'
        }
    } elseif ($decision.Decision -eq 'skip') {
        Write-WatchdogLog "SKIP: $($decision.Reason)"
    } elseif ($decision.Decision -eq 'restart') {
        $result = Restart-Bridge -Reason $decision.Reason -DryRun:$DryRun
        if ($result.Success -and -not $DryRun) {
            $state.restarts += (ConvertTo-IsoUtc ([datetime]::UtcNow))
            Save-RestartState -State $state
        }
    } else {
        Write-WatchdogLog "NEEDS HUMAN: $($decision.Reason)"
        if ($DryRun) {
            Write-WatchdogLog 'DRY RUN: would write the NEEDS-HUMAN marker. No action taken.'
        } elseif (-not (Test-Path $MarkerPath)) {
            $markerText = @(
                'C3D Bridge Watchdog - NEEDS HUMAN',
                "Time (UTC): $(ConvertTo-IsoUtc ([datetime]::UtcNow))",
                "Reason: $($decision.Reason)",
                '',
                "The watchdog restarted the bridge $MaxRestartsPerHour times in the last hour and it is still not doing work, so it stopped restarting it.",
                'What to do: read bridge.log in the app folder for the error, fix the cause, then delete this file.',
                'The watchdog resumes automatically once a later check finds the bridge healthy again (it clears this file itself then).'
            ) -join "`r`n"
            try { Set-Content -Path $MarkerPath -Value $markerText -ErrorAction Stop } catch {
                Write-WatchdogLog "WARNING: could not write the NEEDS-HUMAN marker ($($_.Exception.Message))."
            }
            Write-WatchdogLog "NEEDS-HUMAN marker written to $MarkerPath."
        }
    }
}
