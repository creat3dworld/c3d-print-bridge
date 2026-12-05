CHANGES — C3D Bridge 2026.1204.1795-watchdog
====================================================
Date: 2026-12-04
Base: 2026.1203.1794-colormatch (src/C3DBridge tree at 1794)
Version bump: Program.cs 2026.1203.1794-colormatch -> 2026.1204.1795-watchdog
Deploy: HELD — do NOT deploy yet. The stall diagnosis from
the live bridge (Dec 4 restart task) was still pending when
this build was written, and the thresholds/logic must be
re-checked against it before this ships (see SPEC). No print
started. No printer touched. No dashboard contacted. No
dashboard change of any kind.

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
  work has happened. Thresholds PROVISIONAL: 10 min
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
  deploy run can run it on the PC).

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
- Test-WatchdogDecisions.ps1 (12 decision cases + 2 dry-run
  end-to-end cases) — must run GREEN on 3d1PC in Windows
  PowerShell 5.1 BEFORE the bridge is restarted onto this
  build.
- The watchdog task exists after the update, the health file
  appears in the app dir within ~1 minute of the new bridge
  starting, and a -DryRun against the live install logs OK.
- A real stall recovery — must NOT be staged by hand; it is
  proven by the next real stall, or by a controlled stop of
  the bridge process with a stale health file, owner-present.
- The thresholds/logic against the live stall diagnosis
  (still pending) — see SPEC "Open: stall diagnosis". Do NOT
  ship on the provisional thresholds until that diagnosis is
  incorporated.

PRE-DEPLOY CHECKLIST (for the deploy run)
-----------------------------------------
1. Incorporate the stall diagnosis (see SPEC); adjust
   thresholds/logic if it says otherwise, rebuild, re-run
   the harness + contract check.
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
