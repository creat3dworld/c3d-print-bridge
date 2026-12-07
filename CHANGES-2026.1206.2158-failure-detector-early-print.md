CHANGES — C3D Bridge 2026.1206.2158-failure-detector-early-print
=============================================================
Date: 2026-12-06. On top of 2026.1206.2112-ftps-capture.
Incident: Dec 6, 2026, 21:41 EST — the U1's 6-hangers job
started printing (white PLA, after the colour override),
and minutes later the failure detector reported "print came
off the bed" (detached) at progress ~0.02% — literally line
3 of the print. Nothing was on the bed yet; the alert was a
false positive. Marlena: "False positive on print came off
the bed, its literally line 3 it hasnt even printed the
thing on the bed at this point."

FORENSICS (proven from the code, not guessed)
----------------------------------------------
1. WHICH CHECK FIRED: "detached". The detector's first frame
   for a print becomes the baseline unconditionally — at any
   progress, even 0%. At print start the frame contains no
   print at all, only the machine: the moving print head, the
   purge bin, the bed. On the U1 the head is four big dark
   toolheads across the top of the camera view, far above the
   20-pixel minimum baseline mass, so the head + bin became
   the "baseline silhouette". The head then moved away to
   print line 3, the baseline overlap collapsed below 0.5,
   and two consecutive frames confirmed "detached".
2. WHY THE GUARDS DID NOT PREVENT IT:
   (a) "No baseline = no alert" assumes the first frame shows
       the print. At 0% progress it shows the machine, not
       the print — so the guard armed the detector on the
       head instead of preventing the alert.
   (b) MinBaselineMass = 20 guards against a tiny baseline,
       not a wrong one: the head/bin foreground is hundreds
       of pixels.
   (c) Two-frame confirmation passed because the head stays
       away from its baseline position while it prints — both
       confirming frames agreed, and both were wrong in the
       same way.
3. PROGRESS WAS 0 THE WHOLE TIME. The Worker passes progress
   as an integer percent (Worker.CapturePrintSnapshotsAsync
   rounds the live progress), and the U1 reported 0.0218%
   three minutes after the start — so every frame the
   detector saw was at progress 0. A progress threshold
   alone distinguishes this alert from every legitimate
   detached detection in the harness (all baselined at
   progress 10).
4. THE HEAD PROBLEM DOES NOT END AT 2%. Even past the
   threshold, a baseline that includes the moving head can
   still read as detached when the head moves (the head is
   large in the U1 camera view). So the fix has two layers:
   the progress gate kills the reported case, and baseline
   arming — the baseline is only trusted once a later frame
   shows the same silhouette substantially still there —
   keeps a head-only baseline from ever producing a
   detached/air-printing alert at any progress.

CHANGED FILES
-------------
- src/C3DBridge/FailureDetector.cs
  - MinProgressPercent = 2: AnalyzeFrame ignores frames
    below 2% progress entirely — no baseline, no
    classification, no alert. Early-print frames (first
    lines/layers, near-zero progress) can never produce a
    detachment alert. Absent-from-start can never alert.
  - Arming: a new baseline is untrusted until a later frame
    shows at least half of its silhouette still present
    (ArmOverlapMin = 0.5) — the print was observed on the
    bed first. Until then, a frame whose overlap is below
    half discards the baseline and re-baselines from the
    current frame instead of counting a detached candidate.
    Detached / air-printing (and every other type, which
    only runs on an armed baseline) can only fire once the
    baseline was observed present. Reset() clears the armed
    flag with the rest of the state.
  - File header documents both new rules; the detached
    branch notes it only runs on an armed baseline.
  - No wire names change: FailureDetection, FailureDetectionEvent,
    the CONTRACT.md §U failure_type values (spaghetti |
    detached | layer_shift | air_printing) and the dashboard
    route are untouched — NO dashboard change is needed, and
    no contract check run is owed (nothing on the wire moved).
- src/C3DBridge/Printers/SnapmakerAdapter.cs
  (THERMALS FIX, same build — Marlena Dec 6, 21:56)
  - The dashboard Temperature table showed
    "Extruder_offset_calibration | Actual: Unknown" on the
    U1. Cause: QueryThermalsAsync discovered objects with
    StartsWith("extruder"), which catches Klipper's
    extruder_offset_calibration — a calibration object with
    no temperature field — and every queried object became a
    ThermalReading even with null actual/target.
  - Two layers: IsWantedThermalObject (new, internal
    static) matches exact heater names — `extruder`, or
    `extruder` + digits only (extruder1–3) — plus heater_bed
    and temperature_sensor*; ParseThermalStatus (new,
    internal static) parses the query `status` object and
    drops any object with no `temperature` number, so a
    non-thermal object can never become a reading even if
    discovery ever admits one. QueryThermalsAsync now uses
    both helpers; its behaviour for real heaters/sensors is
    unchanged (Worker U1NozzleTemp etc. look readings up by
    name and never saw the calibration object as a heater).
  - No wire names change (ThermalReading shape unchanged,
    only which objects become readings) — NO dashboard
    change is needed.
- src/C3DBridge/Program.cs — version
  2026.1206.2158-failure-detector-early-print.
- harness/u1-thermals-harness/ (NEW, tracked): 17 checks
  via reflection on the two new internal statics — version
  pin; discovery (extruder/extruder1–3/heater_bed/sensors
  wanted; extruder_offset_calibration, extruder_stepper,
  heater_generic, empty name not wanted); parse on a U1-like
  status reply (calibration absent, exactly 7 readings, all
  with an actual, names/targets correct); calibration-only
  status yields zero readings; a temperature-less heater is
  dropped. Negative control (helpers reverted to the old
  prefix rule + no null-actual skip): 10 passed, 7 failed —
  D3, D4, P1, P2, P3, P7, P8 — the checks genuinely
  discriminate.
- harness/failure-detection-harness/Program.cs:
  version pin re-pinned; A7/A8 updated to the armed
  sequence (a good frame arms the baseline before the moved
  frames — the old sequence alerted on a baseline that was
  never confirmed present, which is exactly the bug); new
  head-frame helpers (HeadFrame / HeadMovedFrame) modelling
  the U1 camera view; new A17 (the reported false positive
  replayed at progress 0 — all three frames null), A18 (a
  baseline that vanishes immediately re-baselines, never
  alerts), A19 (the progress gate — sub-threshold frames
  never set a baseline); new DecodeMarker 6/7 and watch
  tests B15 (head frames at progress 0 through the watch —
  no report) and B16 (head frames at progress 10+ — transient
  baseline re-baselines, no report).
- harness/printer-controls-harness/Program.cs,
  harness/ftps-retry-harness/Program.cs,
  harness/update-while-printing-harness/Program.cs:
  version pins re-pinned to this build (mechanical).

HARNESS (all run by me on the Release build)
----------------------------------------------
- failure-detection: 52 passed, 0 failed (was 39 checks
  before this build: +13 new — A7b, A17/A17b/A17c, A18/A18b,
  A19/A19b/A19c/A19d/A19e, B15, B16 — plus the A7/A8 arming
  update). NEGATIVE CONTROL (detector fix stashed, harness
  kept): 46 passed, 6 failed — A17c, A18b, A19c, A19e, B15,
  B16 — the new checks fail on the old code and only there.
- u1-thermals (new): 17 passed, 0 failed. NEGATIVE CONTROL
  (helpers reverted to the old prefix rule + no null-actual
  skip): 10 passed, 7 failed.
- printer-controls: ALL PASS (244 checks).
- ftps-retry: 57 passed, 0 failed.
- update-while-printing: 31 passed, 0 failed.
- update-notify: 49 passed, 0 failed.
- Contract check: not run — no wire names changed in
  either fix (FailureDetection / FailureDetectionEvent /
  ThermalReading shapes and the §U failure_type values are
  untouched); nothing on the wire moved, so there is nothing
  for the checker to catch. Dashboard change needed: none
  (both fixes are bridge-only).

RESIDUAL LIMIT (honest)
-----------------------
The classical detector cannot tell a parked head from a
print: if the head happens to sit in the same place for two
consecutive snapshots (parked or paused for 4+ minutes) the
baseline arms on it, and the head then moving away reads as
detached. During active printing the head moves constantly,
so this needs a 4+ minute park to trigger; a genuinely
detached print is still caught once armed. A trained local
model behind the IFailureDetector seam is the real fix for
that case — out of scope for this build.

LIVE TEST (owed after deploy — parent's Pass 3 + GitHub
Get updates only; NOT done in this build)
--------------------------------------------------------
1. Deploy via Get updates; confirm the bridge reports
   2026.1206.2158-failure-detector-early-print with a fresh
   heartbeat.
2. The 6-hangers job is already printing on the U1 — watch
   for NO further detached alert on it while it prints.
   (Its earlier alert is the false positive fixed here; the
   job itself was never in danger.)
3. A real detachment test (a print that genuinely comes off
   the bed) is still owed before this detector is trusted
   for auto-pause — auto-pause stays OFF, as Marlena set it.
