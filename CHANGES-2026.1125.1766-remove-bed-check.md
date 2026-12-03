C3DBridge 2026.1125.1766-remove-bed-check — BRIDGE BED-GATE REMOVAL
====================================================================================
Built: Nov 25, 2026. Supersedes 2026.1125.1765-u1-tool-assignment (rollback).
Rollback = 1765.
BUILD ONLY — NOT deployed. Parent deploys through the still-signed-in
Action1 session on 3d1PC: verify zip SHA + known-good installer first;
confirm ZERO C3DBridge processes before the install AND before the
restart; install with -InstallDir 'D:\C3D-Tools\Bridge'
-SourceDir 'D:\C3D-Tools\Bridge-Update\2026.1125.1766-remove-bed-check';
restart ONLY via schtasks /End then /Run "C3D Print Bridge" as Admin.
NO print. This build starts no print, buys nothing, and touches no
printer state by itself — it only removes one condition from the
farm-job start gate. No live printer contact was made from this VM
at any point in this build.

SPEC — DIAGNOSIS FIRST (full evidence: SPEC-2026.1125.1766-remove-bed-check.md)
------------------------------------------------------------------------------
BASELINE VERIFIED: the source tree matches the shipped 1765 source zip
(C3DBridge-2026.1125.1765-u1-tool-assignment-source.zip, SHA-256
97a95fa576d844734b4d540658894e2590da41634cf5673987568c916fcc930f)
exactly — diff exit 0 on src/ (bin/obj excluded) — before any 1766
change was made. This tree IS 1765 plus the changes below, nothing
else drifted.

PROBLEM: Marlena (Nov 25 20:31): "Remove the empty bed check from
all printers, it seems to always fail." Dashboard 0279 removed the
gate dashboard-side (live Nov 25 20:55–20:58), but the bridge ALSO
enforces it, so U1 jobs still get held: a job starts only when
(bed_confirmed OR bedDelegated-to-Bambu) AND ams_confirmed. Bambu
jobs satisfy it via delegation; U1 jobs require bed_confirmed=true.
The 6-hangers U1 job (farm_1795641375_6040, PLA Black, T1 — target
tool CONFIRMED Nov 25 21:24 from the bridge log) and Bench-Car are
AMS-confirmed and held only by the bed half. The live-U1 #869 test
waits only on this build.

ROOT CAUSE (one gate, one place): FarmPoller.TryStartFarmJobAsync
held a job on "gates" unless bed_confirmed or (Bambu-delegated).
The evidence for removing it, not the theory: the X2D bed check
held the towel-holder job on a verified-clear bed — live camera
(Nov 25 20:31–20:33) showed no printed part, only a small flat
white strip along the back edge, yet the auto bed check scored
17.553 against the Nov 18 reference and held the job. A gate that
cannot tell a stale reference from an occupied bed is removed.

FIX: the start gate is AMS-only. New internal static
StartGateHoldReason(FarmJob) returns null when the job may proceed,
or the hold reason when AMS is unconfirmed (the reason names AMS
only — no bed half in the message). bed_confirmed / bed_check are
still read (no contract change) but never gate. Bambu delegation
("printer") is harmless: it no longer gates a start and only selects
the post-dispatch bed-watch monitor (the printer's own HMS
0300-8017 foreign-object detection), which fails a job only when
the printer itself refuses to start — never a hold.

CHANGES (3 source files + harnesses)
------------------------------------------------------------------------------
1. src/C3DBridge/Program.cs
   - Version 2026.1125.1765-u1-tool-assignment ->
     2026.1125.1766-remove-bed-check.
2. src/C3DBridge/FarmPoller.cs
   - New internal static StartGateHoldReason(FarmJob): AMS is the
     only dashboard-flag gate; bed fields read but never gating.
   - TryStartFarmJobAsync calls it instead of the inline two-flag
     condition. The "gates" hold now fires only for AMS, and
     ClearHold(job.JobId, "gates") still runs on pass — a job held
     under 1765 on "gates" for bed reasons has its hold cleared on
     the next 1766 poll once AMS is confirmed.
   - bedDelegated still computed, still feeds the post-dispatch
     bed-watch monitor (FarmActive.BedWatchPending) for delegated
     Bambu jobs — printer's own HMS 0300-8017 detection only.
   - Header comment updated: dashboard Start gates on
     AMS-confirmed + printer connected; the bed gate is gone
     both sides.
3. src/C3DBridge/Models.cs
   - BedConfirmed and BedCheck / BedCheckDelegatedToPrinter doc
     comments updated: read-only since 1766, never gating. The
     wire fields are UNCHANGED (no contract change).
4. harness/printer-controls-harness/Program.cs + .csproj comment
   - New 1766 section (8 checks): the U1 6-hangers shape (AMS
     confirmed, bed NOT confirmed, manual bed_check) proceeds;
     AMS-confirmed + bed-confirmed proceeds; Bambu delegated +
     AMS-confirmed + bed unconfirmed proceeds; Bambu manual +
     AMS-confirmed + bed unconfirmed proceeds; AMS unconfirmed
     (bed confirmed or not, delegated or not) is held with an
     AMS-only reason; the wire fields still deserialize
     (bed_confirmed / bed_check / ams_confirmed round-trip,
     delegation detection intact).
   - Version assertion + header comment updated to 1766.
5. harness/plate-harness/Program.cs,
   harness/slice-quantity-harness/Program.cs + .csproj
   - Version pins updated to 1766 (banner / assertion / comment).
   No check logic changed.
6. CONTRACT.md: NOT re-synced (prose drift is two-way; the
   machine-readable CONTRACT.json is the authority). No contract
   change in this build — bed_confirmed / bed_check stay on the
   wire. The contract check runs against the dashboard 0280 tree
   and must pass before the ship.

VERIFICATION (all on this VM, no printer, no dashboard, no network)
------------------------------------------------------------------------------
- dotnet build -c Release src/C3DBridge/C3DBridge.csproj (SDK
  ~/.dotnet/dotnet 8.0.428 — the system /usr/bin/dotnet 8.0.134
  lacks the WindowsDesktop targets and fails with MSB4019; use
  ~/.dotnet/dotnet): Build succeeded. 0 Warning(s), 0 Error(s).
- slice-quantity-harness: 79 passed, 0 failed.
- plate-harness: 147 passed, 1 failed. The 1 failure is H15c
  (Snapmaker no URLs -> LastSnapshotError no_snapshot_source) —
  PRE-EXISTING staleness, also failing in 1763, 1764, and 1765.
- printer-controls-harness: ALL PASS (194 checks) — 186 baseline
  + 8 new 1766 gate checks. (One 1766 check failed on the first
  run: its reason assertion tripped on the job id itself
  containing "bed" — the job ids were renamed and the suite
  re-ran green; the reason text was never wrong.)
- mqtt-recovery-harness: 98 passed, 0 failed.
- Contract check vs dashboard 0280
  (c3d-shipping-dashboard-2026.1125.0280-backups-bulk):
  30 passed, 0 failed. RESULT: PASS.
- Duplicate scan: StartGateHoldReason appears exactly twice —
  one definition, one call site. No TODOs in the changed files.
  Changed source files vs the 1765 baseline: exactly
  FarmPoller.cs, Models.cs, Program.cs.
- No PHP changed (bridge-only build); no PHP lint needed. No
  placeholder text. No $variable edits.

FIRST-USE CHECK AFTER DEPLOY (parent runs this; do not run as part
of the build)
------------------------------------------------------------------------------
1. Deploy 1766 (see header: zero processes, Admin-only /End + /Run).
   Confirm the new bridge self-test 10/10 and the version string
   in the header.
2. The 6-hangers U1 job (farm_1795641375_6040, AMS-confirmed)
   should dispatch on the next poll — no bed hold. Confirm in the
   bridge log that the "gates" hold is gone and the job starts.
   Then run the live-U1 #869 test on it.
3. Bench-Car (farm_1795450401_8644) unblocks the same way — do NOT
   force-send it by hand; let the normal dispatch pick it up.
4. Regression: a job with AMS unconfirmed must still be held on
   "gates" with the AMS-only reason.
5. Regression: a delegated Bambu job whose printer reports HMS
   0300-8017 at start must still fail with the bed reason
   (printer's own detection) and never be reported started.

SHIP — ZIP + DRIVE + README (verified)
------------------------------------------------------------------------------
- Zip: C3DBridge-2026.1125.1766-remove-bed-check-source.zip, 634,929 B,
  SHA-256 38779cbb14b031acc18911595269cc63ad4c82440d5eb2e499faa0b3b7649a9d
  (56 files: top folder + src/C3DBridge + CONTRACT.md, no .ps1 files;
  extracted copy diffs byte-identical to src/ + CONTRACT.md).
- Drive: "source code 3d" (1eI61RraAXf_f-aCm6trOwDWk45c8GVot),
  file ID 1tWAN13q75ewauk2K-DemLnR-qsaUUDG6. Verified against the
  Drive record: size 634,929 + MD5 a44b75be12f3a365a81e62a67368cf90
  exact match to local. (Note: the Drive CLI files download returns
  only a download URI, never bytes, so verification was via the file
  record's size + MD5 — same method as the 1765 zip.)
- README: dashboard build README updated with the 1766 entry at the
  top and uploaded to Drive (file 1uf7w5dsxGXnn0dB5Wmg1hodSZiXw84HZ;
  verified: size 232,931 + MD5 c947f65120079796c7dd825a2e62778b exact
  match to local). The bridge zip is the companion to dashboard
  0279, which is already live — no dashboard deploy rides with it.
