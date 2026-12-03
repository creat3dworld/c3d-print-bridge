C3DBridge 2026.1126.1768-wake-stale-recovery — PRINTER WAKE / STALE-STATUS AUTO-RECOVERY
====================================================================================
Built: Nov 26, 2026. Supersedes 2026.1126.1767-ftps-upload-retry (rollback).
Rollback = 1767.
BUILD ONLY — NOT deployed. DEPLOY ORDER: 1766 FIRST (already built and
verified), then 1767, then 1768. Do NOT bundle 1768 into 1767 (1767 is
already verified and zipped; rebuilding it invalidates that verification).
Parent deploys through the Action1 session on 3d1PC (the hard stop was
lifted Nov 26 17:48, so the deploy path is open again): verify zip SHA +
known-good installer first; confirm ZERO C3DBridge processes before the
install AND before the restart; install with -InstallDir 'D:\C3D-Tools\Bridge'
-SourceDir 'D:\C3D-Tools\Bridge-Update\2026.1126.1768-wake-stale-recovery';
restart ONLY via schtasks /End then /Run "C3D Print Bridge" as Admin.
NO print. This build starts no print, buys nothing, and touches no printer
state by itself — it only wakes a printer that is not live-reporting when a
job is waiting to dispatch on it, and only under the gates in the SPEC.
No live printer contact was made from this VM at any point in this build.

SPEC — DIAGNOSIS FIRST (full evidence: SPEC-2026.1126.1768-wake-stale-recovery.md)
------------------------------------------------------------------------------
BASELINE VERIFIED: the source tree matches the shipped 1767 source zip
(C3DBridge-2026.1126.1767-ftps-upload-retry-source.zip, SHA-256
f320796b46abf3651a58b83e71bf7f0a2cc11c6f02219100ccae71e41526f4c5)
exactly — diff exit 0 on src/ (bin/obj excluded) + CONTRACT.md — before
any 1768 change was made. This tree IS 1767 plus the changes below,
nothing else drifted.

PROBLEM (evidence, Nov 26, 2026 — the P2S, reported by Marlena 17:44):
a job for the P2S shows, dashboard-side, "Held: Ready — Assigned printer
P2S is not live-reporting (Printer is error, not idle.) — AutoPrint cannot
dispatch this job. AMS confirmed — ready to start." There is NO error on
the printer: it stopped live-reporting (asleep / stale MQTT feed), so the
bridge still shows the old ERROR from the print cancelled that morning
(HMS 0C00-0100-0002-001B, 0500-0300-0002-0013). The dispatch gate refused
the job silently (no hold reason, just `return`) and never re-probed the
printer, so the job sat and the printer sat idle.

KNOWN: the dispatch gate reads the Worker's last status tick and refuses
whenever the printer is not "idle"; the MQTT push watchdog (2140/1748)
already recovers a silent FEED but never touches the dispatch decision;
a fresh Bambu report after a cancelled print reads IDLE (FINISH -> idle),
so the P2S's error is a LATCHED old fault, and the bridge already has the
latch-clear command (clean_print_error, 1759 printer-controls), used
today only by the manual dashboard control; the two wake stimuli already
exist (chamber-light toggle, raw G-code send).

WHAT WAS BUILT (see the SPEC for the full design + safety gates):
- New PrinterWake (src/C3DBridge/PrinterWake.cs), owned by FarmPoller,
  called from the dispatch gate ONLY (never on a timer, never from the
  status loop). When a job's printer is not live-idle, it attempts ONE
  wake (throttled to one attempt per 10 minutes per printer) and
  re-evaluates the gate on the fresh status:
  1. Light wake first (no motion): toggle the chamber/cavity light,
     then fetch a fresh status. Idle with no fault -> the job proceeds
     through the normal gates on that fresh status.
  2. Bed jog second, narrow gate: ONLY if the light drew NO fresh
     report at all AND the printer's last-known state was confirmed
     "idle" AND no farm job is active on it: jog the bed 1 mm down
     and back up (G91, G1 Z1 F300, G1 Z-1 F300, G90 — down first, so
     the bed can never be driven into the nozzle). NEVER on an error,
     a print, an unknown state, or an active job.
  3. Latch clear third, narrow gate: ONLY if a fresh report shows the
     printer in error AND the fault signature (print_error + full HMS
     codes) is EXACTLY the same as before the wake (no new fault) AND
     no farm job is active on it: clean_print_error (Bambu only),
     then fetch a fresh status. If the error comes back, it is a REAL
     fault and the job stays held.
  4. Otherwise hold, with a "wake" hold reason on the job naming what
     was tried — never silent, never forced.
- IPrinterAdapter gains four members (internal to the bridge, no wire
  change): LastLiveReportUtc (Bambu: LastLivePushUtc; U1: stamped on a
  successful Moonraker status query; Generic: MinValue), WakeLightAsync
  (Bambu: opposite of the printer-verified mode, ON when unknown; U1:
  toggle from the last-sent wake value, ON first), JogBedAsync (Bambu:
  one gcode_line publish per line; U1: one multi-line script), and
  ClearLatchedErrorAsync (Bambu clean_print_error; U1/Generic: not
  supported). GenericAdapter returns "not supported" for all three
  commands. A deferred Bambu printer is never woken (standing aside).
- FarmPoller: the live-idle gate now attempts the wake and, on a
  dispatchable outcome, proceeds on the FRESH status (so the AMS
  checks below read the fresh report, not the stale one). The "wake"
  hold key is cleared when the gate passes.
- No new wire/contract field: the dashboard learns the outcome through
  the resumed status push (fresh idle) and the existing "wake" hold
  reason. No config change. No dashboard deploy rides with this build.

VERIFICATION (all run Nov 26, 2026, on this VM — no printer, no network)
------------------------------------------------------------------------------
- dotnet build -c Release (via ~/.dotnet/dotnet 8.0.428): 0 warnings,
  0 errors.
- New wake-recovery harness (harness/wake-recovery-harness/, fake
  IPrinterAdapter with scripted replies + a real Deferred BambuAdapter):
  41 passed, 0 failed. Covers: the P2S shape (stale error + light wake
  -> fresh idle -> dispatchable, light only, no jog, no clear); same
  codes -> clear -> fresh idle -> dispatchable (light+clear-error);
  idle-with-fault also goes to the clear; real error (survives a
  clear) -> held, hold names a REAL fault; NEW fault codes -> clear
  NOT sent, held; light with no fresh report + last-known idle -> bed
  jog -> fresh idle -> dispatchable (light+bed-jog); bed jog NEVER
  attempted on error / printing / unknown / active job / when a report
  did arrive (6 cases), and the latch clear is also refused with an
  active job; no fresh report at all -> held with the jog failure in
  the reason; throttle (second attempt inside the window sends no
  commands, one after the window tries again); deferred Bambu never
  woken; bed-jog lines pinned exactly (G91 / G1 Z1 F300 / G1 Z-1 F300
  / G90, down first); fault signature canonical + order-insensitive;
  idle-with-fault is not idle-clear.
- Regressions (all re-run against the 1768 DLL): ftps-retry 17/17;
  slice-quantity 79/79; plate 147/148 (H15c pre-existing, unchanged
  since 1767 — Snapmaker no-URLs LastSnapshotError); printer-controls
  194/194; mqtt-recovery 98/98. The three harnesses that pin the
  version string (ftps-retry, plate, printer-controls) had their pins
  updated to 1768, per the standing convention (the slice-quantity
  header was updated the same way; it has no version check).
- Contract check vs dashboard 0284
  (c3d-shipping-dashboard-2026.1126.0284-candy8-shipping-cap):
  30 passed, 0 failed. RESULT: PASS.
- Duplicate scan: WakeLightAsync / JogBedAsync /
  ClearLatchedErrorAsync each have exactly one interface declaration
  + three implementations (Bambu / Snapmaker / Generic); LastLiveReportUtc
  one declaration + three implementations + one use; TryWakeForDispatchAsync
  one definition + one call site (FarmPoller); BedJogLines / FaultSignature
  / SameFaultSignature / IsIdleClear each one definition. No TODOs added
  (the only TODO/FIXME/XXX/placeholder hits in the changed files are
  pre-existing doc mentions: "XXXX-XXXX" HMS format examples, "never a
  placeholder" wording).
  Changed source files vs the 1767 baseline: exactly FarmPoller.cs,
  PrinterWake.cs (new), Printers/BambuAdapter.cs,
  Printers/GenericAdapter.cs, Printers/IPrinterAdapter.cs,
  Printers/SnapmakerAdapter.cs, Program.cs (plus the three harness
  version pins).
- NOT run (pre-existing, out of scope for this build): the thermal
  harness crashes before its first group finishes — it pins version
  2026.1115.2147 and calls BuildSliceMachineBlock with 4 args, but the
  method has taken 5 args (scriptsVersion added) since a later build;
  MachineInfo.cs is byte-identical to the 1767 baseline, so this is a
  stale harness, not a regression from 1768. The u1-tool-slice
  run-proof.py (real OrcaSlicer CLI, slow) was not re-run — 1768 does
  not touch slicing or tool parsing.
- No PHP changed (bridge-only build); no PHP lint needed.

FIRST-USE CHECK AFTER DEPLOY (parent runs this; do not run as part
of the build)
------------------------------------------------------------------------------
1. Deploy 1766 FIRST, then 1767, then 1768 (see header: zero processes,
   Admin-only /End + /Run, installer -InstallDir / -SourceDir).
   Confirm the new bridge self-test 10/10 and the version string
   in the header.
2. LIVE PROOF (the wake is only proven live): the P2S job that is held
   on the stale error should dispatch on the next poll — watch the
   bridge log for the "[wake]" attempt + a fresh idle report, and for
   the "wake" hold clearing. A printer with a REAL error must stay
   held — the log must show the error surviving the clear (or new
   codes refusing the clear), never a forced dispatch.
3. Regression: a job whose printer is printing/paused must never be
   woken into a jog or a clear (the wake only runs at the dispatch
   gate for a non-idle printer, and the jog/clear gates refuse a
   printing/paused/active printer — the harness proves the gates, but
   the live log is the proof on the real printers).
4. Regression: if the wake ever dispatches a job onto a printer that
   then fails to start, report it — do NOT defend the wake; the
   fallback is 1767 (which never wakes) and the manual clear_error
   control.

SHIP — ZIP + DRIVE + README (verified)
------------------------------------------------------------------------------
- Zip: C3DBridge-2026.1126.1768-wake-stale-recovery-source.zip, 643,927 B,
  SHA-256 6e7b06bad49631507a2777b3871415f9cd447945e7b51f38bc47401a06364af5
  (57 files: top folder + src/C3DBridge + CONTRACT.md, no .ps1 files,
  no bin/obj; extracted copy diffs byte-identical to src/ + CONTRACT.md).
- Drive: "source code 3d" (1eI61RraAXf_f-aCm6trOwDWk45c8GVot),
  file ID 1KU0-Qv29ulfzcr97XFaPeN_f0VOpR9qW. Verified against the Drive
  record: size 643927 + MD5 5878fc4776f453e81e61bbdd2b51640d exact match
  to local. (Note: the Drive CLI files download returns only a download
  URI, never bytes, so verification was via the file record's size +
  MD5 — same method as the 1765/1766/1767 zips.)
- README: dashboard build README updated with the 1768 entry at the
  top and uploaded to Drive (file 1uf7w5dsxGXnn0dB5Wmg1hodSZiXw84HZ;
  verified: size 246874 + MD5 c55c93f1d30042d810364966895b4e41 exact match
  to local).
  The bridge zip is the companion to dashboard 0284, which is already
  live — no dashboard deploy rides with it. DEPLOY IS SEPARATE:
  deploy 1766 first, then 1767, then 1768.
