CHANGES — C3D Bridge 2026.1204.1795-watchdog
====================================================
Date: 2026-12-04
Base: 2026.1203.1794-colormatch (src/C3DBridge tree at 1794)
Version bump: Program.cs 2026.1203.1794-colormatch -> 2026.1204.1795-watchdog
Deploy: HELD — do NOT deploy yet. The PowerShell decision
tests (Test-WatchdogDecisions.ps1) must run GREEN on 3d1PC
in Windows PowerShell 5.1 first (separate step, not this
build). No print started. No printer touched. No dashboard
contacted. No dashboard change of any kind.

AMENDMENT — stall diagnosis incorporated (Dec 4, 19:36-19:52
EST; same version — the build had not shipped yet)
------------------------------------------------------------
The restart task's diagnosis changed the design:
- PRIMARY CAUSE: the dashboard rejected the bridge API key
  all day Dec 4 (first 07:30:53, then ~every 10 min, last
  19:33:51 — "revoked or rotated"); job polling paused,
  heartbeat kept going. The loop TICKED; the job-poll
  block (jobs + thermal) and the farm poll were skipped on
  every tick. THE ORIGINAL DESIGN WOULD NOT HAVE CAUGHT
  THIS: it checked only last_tick_utc, which was fresh all
  day. Added the per-section tripwire: a stale
  last_job_poll_utc / last_farm_poll_utc with a fresh tick
  now restarts the bridge (decision steps 8-9), with the
  patient 30-min threshold applying while a print is
  actively progressing.
- New health fields: last_key_rejected_utc (stamped every
  tick while DashboardClient.KeyRejected is true — sticky
  within a session, cleared only by key rotation or a
  restart — and cleared the tick the key is accepted
  again) and has_api_key (a bridge with no key never runs
  the poll blocks by design, so the watchdog SKIPs it —
  run setup — instead of restart-looping it). When a
  restart (or NEEDS-HUMAN) is decided while the key is
  rejected, the reason names the key and tells the
  operator to re-copy it from the dashboard settings; a
  restart cannot fix a genuinely revoked/rotated key.
- Recovery confirmed by the diagnosis: the 19:36-19:37
  restart (PID 4200 -> 4260) cleared the rejection, farm
  polling resumed 19:40:27, both pending thermal jobs
  printed 19:40:21/19:40:23. A restart IS the recovery for
  the transient case; the loop guard (max 3/hour) +
  NEEDS-HUMAN marker is the right outcome for a genuinely
  revoked key.
- SECONDARY: status-poll stalls (151 s gaps, expected
  30 s) + Bambu FTP SEC_E_INVALID_TOKEN failures PERSIST
  after restart. last_status_poll_utc is recorded for
  diagnosis but is deliberately NOT a restart trigger.
- Thresholds are FINAL (job poll 30 s, heartbeat 60 s,
  farm poll every tick ~5 s, status poll expected 30 s;
  StaleMinutes 10, ActivePrintStaleMinutes 30).
- OUT OF SCOPE (noted, not fixed here): the 2-copy collar
  slice report-cap refusal (16,026,697-byte G-code refused
  as "over the 104857600 cap") and 2-copy arrange failures
  (slicer exit -21) — a separate multi-copy fix covers
  those.

THE FAILURE (Dec 4, 2026, ~19:16-19:19 EST)
---------------------------------------------
Bridge 2026.1203.1794-colormatch on 3d1PC was Connected with
a fresh heartbeat (19:18:30) but did NO work: two thermal
print jobs (shipping label + packing sheet for eBay order
15-15510-16341) sat Pending since 19:16 and never printed on
the Y43BT, and the X2D collar job farm_1796428574_9064 was
dispatched at 18:57:48 but the bridge never reported it
started, so the dashboard reverted it to queued at 19:02:55.
Marlena confirmed both printers physically idle. She asked
for auto-detection + auto-restart (Dec 4, 19:28), approved
building it (19:30), and directed that it ship in the repo
via the normal GitHub updater path, not hand-installed via
Action1 (19:32).

WHAT THIS BUILD CHANGES
------------------------
No behavior change to printing, slicing, thermal jobs, or
any dashboard interaction. The Worker gains health stamps
and the repo gains the watchdog that reads them.

- BridgeHealth.cs (new): BridgeHealthSnapshot +
  BridgeHealth.Write. One health stamp per completed worker
  tick into bridge-health.json (app dir, next to bridge.log),
  atomic (temp + move), never throws. Per-section stamps
  (status / job poll / heartbeat / thermal / farm) advance
  ONLY when their section completes; a throwing section
  leaves its stamp stale. Per-printer progress rows carry
  state + progress + when progress last MOVED. Status
  "stopped" is written only on a clean shutdown (tray Exit
  / Ctrl+C). Local only — never sent to the dashboard, no
  CONTRACT.md entry, no new wire name.
- BridgeWatchdog.cs (new): EnsureAsync — once per bridge
  run, fire-and-forget, never throws: checks the "C3D Bridge
  Watchdog" scheduled task exists (schtasks /Query) and, if
  missing, creates it by running Watch-C3DBridge.ps1
  -EnsureTask (in-process & form; the 2026.1125.1766 lesson).
  A failed ensure only logs a warning; the installer path
  is the guaranteed delivery.
- Worker.cs: health tracking fields; stamps at the end of
  the status block (with progress tracking), on heartbeat
  success, after the job-poll block (job + thermal stamps),
  after the farm poll, and one write per completed tick;
  error write in the loop catch (loop alive but erroring);
  clean-stop write after the loop.
- Program.cs: version bump only.
- Updater.cs: the generated update script creates
  bridge-updating.lock after self-elevation and removes it
  after the version verify (success and failure alike).
- Watch-C3DBridge.ps1 (new, repo root): the watchdog.
  Every 5 minutes it reads bridge-health.json and restarts
  the bridge (schtasks /End + /Run on "C3D Print Bridge"
  only — the exe is never started directly) when no real
  work has happened. Thresholds FINAL (see AMENDMENT): 10 min
  (30 min while a print is actively progressing). Loop
  guard: max 3 restarts per rolling hour, then a
  NEEDS-HUMAN marker and no more restarts until the bridge
  recovers or a human clears it. Never restarts a cleanly
  stopped bridge, never restarts a bridge that writes no
  health file, never acts while an update lock is present.
  Logs every run to bridge-watchdog.log (install folder).
  -DryRun logs what it would do without acting. -EnsureTask
  registers the scheduled task. Windows PowerShell 5.1 only.
- Install-C3DBridge.ps1: copies Watch-C3DBridge.ps1 to the
  install folder; creates bridge-updating.lock after the log
  backup and removes it before starting the bridge again;
  registers the watchdog task (section 4b, warn-and-continue
  — a failed registration never blocks the install).
- harness/watchdog-harness/ (new, NOT committed): C#
  harness for BridgeHealth + PowerShell decision tests
  (Test-WatchdogDecisions.ps1 — runs on 3d1PC, not in this
  VM; the file also ships inside the version tree so the
  deploy run can run it on the PC). Diagnosis amendment:
  20 decision cases + 3 reason assertions + 4 dry-run
  assertions, including the Dec 4 shape (fresh tick +
  stale job/farm poll + rejected key -> restart, reason
  names the key and the re-copy action) and the
  status-staleness-alone-is-ok case.

VERIFICATION (this build, Linux VM)
-----------------------------------
- dotnet build -c Release: 0 warnings, 0 errors (SDK 8.0.428,
  ~/.dotnet/dotnet; system dotnet cannot build, MSB4019).
- Harness harness/watchdog-harness/: 9 passed, 0 failed
  (health-file shape, ISO-8601 round-trip, atomic write,
  overwrite, null stamps, "stopped" status, never-throws,
  version + task-name constants).
- Contract check: 32 passed, 0 failed. RESULT: PASS.
- Duplicate-definition scan: BridgeHealth,
  BridgeHealthSnapshot, BridgeHealthPrinter, BridgeWatchdog
  each defined once; BuildHealthPrinters 1 definition + 3
  call sites; EnsureAsync 1 + 1.
- Placeholder scan: clean. PowerShell 5.1 scan: no ??, ?:,
  or ?. in the new/changed .ps1 files.
- Built DLL carries 2026.1204.1795-watchdog and the
  health/watchdog strings (verified via strings -e l).

NOT VERIFIED (needs the deploy, on 3d1PC)
-----------------------------------------
- Test-WatchdogDecisions.ps1 (20 decision cases + 3 reason
  assertions + 4 dry-run assertions) — must run GREEN on
  3d1PC in Windows PowerShell 5.1 BEFORE the bridge is
  restarted onto this build.
- The watchdog task exists after the update, the health file
  appears in the app dir within ~1 minute of the new bridge
  starting, and a -DryRun against the live install logs OK.
- A real stall recovery — must NOT be staged by hand; it is
  proven by the next real stall, or by a controlled stop of
  the bridge process with a stale health file, owner-present.
- The thresholds/logic against the live stall diagnosis —
  DONE (see AMENDMENT above); thresholds are FINAL.

PRE-DEPLOY CHECKLIST (for the deploy run)
-----------------------------------------
1. Incorporate the stall diagnosis — DONE (see AMENDMENT).
   Thresholds are FINAL; the per-section tripwire and the
   key-rejection field are in, harness + contract re-run.
2. Upload this source zip to Drive "source code 3d" (done by
   the build — see the build report for the Drive ID).
3. On 3d1PC, run Test-WatchdogDecisions.ps1 from the
   extracted version tree (Windows PowerShell 5.1); it must
   be GREEN before the bridge is restarted onto this build.
4. Deploy by the normal path (Get updates in the tray, or
   the manual install from the version tree). The installer
   copies the script, registers the watchdog task, and starts
   the new bridge.
5. Verify: schtasks /Query /TN "C3D Bridge Watchdog";
   bridge-health.json in the app dir, fresh (last tick
   seconds old); run the watchdog once with -DryRun against
   the live install and confirm it logs OK.
Rollback: 2026.1203.1794-colormatch (GitHub main before this
commit); the watchdog task removes with
schtasks /Delete /TN "C3D Bridge Watchdog" /F, and the old
bridge simply writes no health file.

AMENDMENT 2 — Dec 4, 20:35 EST: ASCII-only PowerShell
-----------------------------------------------------
The Dec 4, 20:30 test run on 3d1PC (PS 5.1.26100.10068) failed
at parse time — no test cases executed. Root cause: the .ps1
files contained em dashes (U+2014) and were saved as UTF-8
WITHOUT a BOM, which Windows PowerShell 5.1 misreads. Fix
(character-only, no logic change): all em dashes replaced with
plain hyphens, section signs (U+00A7) replaced with "Sec. ", and
UTF-8 BOMs stripped, in ALL 38 .ps1 files in the repo
(Watch-C3DBridge.ps1, Test-WatchdogDecisions.ps1, Install /
Restart / Uninstall scripts, and the frozen version-tree
copies). Byte-level check confirms zero non-ASCII bytes and zero
BOMs remain in any .ps1. Rule going forward: every .ps1 in this
repo must be pure ASCII, no BOM — PS 5.1 cannot be trusted with
UTF-8 without one. C# harness re-run: 10/10 pass. Contract check
vs dashboard 0349: 32/32 pass. Zip rebuilt + Drive refreshed
(see build report for the new SHA).

AMENDMENT 3 — Dec 4, 21:08 EST: Nullable[datetime] .Value runtime bug
----------------------------------------------------------------------
The Dec 4, 20:37-21:08 test re-run on 3d1PC (PS 5.1.26100.10068,
fixed zip SHA 4509ca68...) parsed clean (0 non-ASCII confirmed)
but died at RUNTIME on the very first decision case
("fresh tick is ok", Test-WatchdogDecisions.ps1 line 105):
  TEST_ERROR: Cannot find an overload for "op_Subtraction"
  at Test-ShouldRestart, Watch-C3DBridge.ps1: line 257
Root cause (verified on the PC, not inferred): the parameter
was [Nullable[datetime]]$ProcessStartTime and the decision
did ($Now - $ProcessStartTime.Value). Under Windows
PowerShell 5.1 a Nullable[datetime] parameter bound with a
[datetime] arrives as a plain System.DateTime whose .Value
is empty, so the subtraction always throws when the bridge
is running and a start time is supplied. This was a REAL
bug in the live watchdog path, not a test artifact — the
live restart decision would have thrown the same way.
Fix (logic identical, same thresholds): the parameter is
now a plain [datetime] with a [datetime]::MinValue
sentinel (a $null start time from the main flow coerces to
MinValue, which the guard treats as "unknown"); the grace
check uses the parameter directly, no .Value anywhere.
Regression case 21 added to Test-WatchdogDecisions.ps1
("running bridge with start time supplied does not throw"
- the exact inputs that failed). Re-verified: dotnet
build 0 warnings / 0 errors; C# watchdog harness 10/10
(the harness's two version-string expectations were stale
- they still said 1795 after the 1796 bump - updated to
2026.1204.1796-multi-copy; no bridge code changed);
contract check 32/32 vs dashboard 0349; slice-quantity
harness 136/136. Pure ASCII, no BOM, in every .ps1
repo-wide (42 files checked). New 1795 zip SHA:
8dbea0383514ae8539fe933c75dc932deb2b3d7ec7236a4423ddd7a1d92f045b
(937,613 bytes). The same fix ships in the 1796 zip
(SHA 7a6131b1a593a8321d556767e942ed8dc259ac312cca705f09525dba3115ae81).
DEPLOY STILL ON HOLD until the PS decision tests go GREEN
on 3d1PC with this fixed zip (separate step, not this build).

AMENDMENT — Dec 4, 21:16 EST: auto-remap refused a near-black file colour (shared remap code)
-----------------------------------------------------------------------------------------------
The live bridge (1794-colormatch) refused both 1-copy Ryobi Stick Collar jobs on the X2D
(farm_1796434948_3279, farm_1796435019_9092): "filament position 0 (PETG #080A0D) has no live
AMS tray" — while A1 held PETG Black. Root cause in AutoRemap.ColorNameByHue: #080A0D (RGB
8,10,13) has delta/max 5/13 = 0.38, so it read as chromatic, then fell under the lightness
floor (10.5 < 15) and resolved to NO name — neither remap tier could match it against the
live Black tray. Fix (src/C3DBridge/AutoRemap.cs only): a near-black hex by ABSOLUTE spread
(max <= 40 AND channel spread <= 12) is Black before the saturation test — the relative
delta/max ratio is meaningless this close to zero (a 5-unit spread on a 13-unit max is tint,
not a hue). Genuinely dark colours keep their names: dark red #200000 (delta 32) is still
Red, dark navy #0A0A28 (delta 30) is still Blue, dark grey #333333 still does not match
black. Tiered rule unchanged (exact shade first, same colour name second; never a different
name or material). Regression: 11 new cases in harness/auto-remap-harness (section F),
including the exact live case end-to-end (collar plate PETG #080A0D vs X2D A1 PETG Black ->
tray 0). Re-verified with this build: dotnet build 0 warnings / 0 errors; auto-remap
harness 85/85; contract check 32/32 vs dashboard 0349; C# watchdog harness 10/10;
slice-quantity harness 136/136. New 1795 zip SHA:
6bc8b2c329b67f77a0fcbd9bc9018779979e1ab7afb29ef5502085f8807f16b4
(938,042 bytes). The same fix ships in the 1796 zip
(SHA 36d0b0f339909cb74138b92c93f7a9f599ff423be8266ebcd50b72d5856704df).
DEPLOY STILL ON HOLD until the PS decision tests go GREEN on 3d1PC.

AMENDMENT — Dec 4, 21:29 EST: wake turned the P2S chamber light off mid-print (shared wake code)
-----------------------------------------------------------------------------------------------
Marlena, Dec 4 ~21:20 EST: the P2S light is on, a print starts, the light turns off; turned on
manually, it turns itself off again. Root cause in the wake (PrinterWake, 2026.1126.1768): the
dispatch gate attempts a wake whenever a queued job's printer is not live-idle, and step 1 of
every wake TOGGLES the chamber light to the opposite of the printer-verified mode. A queued P2S
job (alphabet stamps) kept the gate attempting wakes — throttled to one per 10 minutes — while
the P2S printed a manual print, so every wake turned the light off precisely because it was on;
her manual on just re-armed the next wake. Bambu's own firmware does the opposite (light turns
ON at print start), so this was our code, not the printer. The dashboard's auto-lights never
repaired it: its light_state comes from the bridge's control-derived record (set only when a
lights control executes), not from the printer's own lights_report, so it kept believing the
light was already on. Fix (two layers): (1) PrinterWake never wakes a printing/paused printer
at all — it is provably alive and busy; the job holds as busy and no wake budget is consumed.
(2) WakeLightAsync only ever turns the light ON, never off: Bambu returns ok with no publish
when the printer-verified mode is already "on"; U1 returns ok with no publish when its own
record already says on. The fresh report the wake wants is fetched anyway by the GetStatusAsync
pushall request that follows, so the toggle bought nothing. Regression: 8 new checks in
harness/wake-recovery-harness (sections 11-12), including the exact live shape (printing ->
no wake, no light call; verified mode "on" -> WakeLightAsync ok with no publish). This tree's
changed files are byte-identical to the fixed root copy. Re-verified with this build: dotnet
build 0 warnings / 0 errors; wake harness 49/49; printer-controls harness 194/194 (one stale
version literal updated to 1796 — test maintenance only); C# watchdog harness 10/10;
slice-quantity harness 136/136; contract check 32/32 vs dashboard 0349. New 1795 zip SHA:
c1f5f8246549a3d5127dd244c81cad3a9299856511db011ad6dd7cd8b33be760
(938,940 bytes). The same fix ships in the 1796 zip
(SHA da553118ae9b3f986a49bd63bca3c1196885d88d8dcae158c389de5ed1ee3f0a).
DEPLOY STILL ON HOLD until the PS decision tests go GREEN on 3d1PC.
