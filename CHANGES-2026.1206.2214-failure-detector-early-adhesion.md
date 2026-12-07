CHANGES — C3D Bridge 2026.1206.2214-failure-detector-early-adhesion
=============================================================
Date: 2026-12-06. On top of 2026.1206.2158-failure-detector-early-print.
Incident, corrected: Dec 6, 2026, 21:51 EST — the U1's
6-hangers job reported "print came off the bed" (detached)
at progress ~0.02%, line 3. That alert was treated as a
false positive and drove the 2158 fix (a 2% progress gate
plus baseline arming). Marlena, Dec 6, 22:06: the print
genuinely failed — the hangers came off the bed and went
spaghetti. The alert was a TRUE positive, caught sooner
than the eye could see. Her lesson: wait for a few more
rows before calling a false positive. She cleaned the plate
and it is ready for a retry.

RE-EVALUATION (the 2% gate, against the corrected evidence)
-----------------------------------------------------------
1. UNDER 2158 THIS FAILURE IS MISSED BY THE DETACHED PATH.
   The hangers detached at line 3, progress ~0.02%. The
   2158 gate ignores every frame below 2% progress — no
   baseline, no classification, no alert. Progress crossed
   2% only around 21:53–54, ~12 minutes in, by which time
   the part had been off the bed for ~10 minutes and the
   observable state was spaghetti, not a print on the bed.
   The detached check needs a baseline that was observed
   on the bed first; under the gate no such baseline can
   ever exist for a part that detaches in the first layer.
   The only remaining catch is the spaghetti classifier
   firing on a spaghetti baseline (the tangle arming, then
   spreading beyond its own footprint) — late (6+ minutes
   after the 21:51 alert, likely more) and unreliable (it
   needs the tangle to grow and spread in a specific way;
   if the tangle stays compact or gets dragged around by
   the head, it never fires). Harness proof: new checks
   A20c and B17 replay the true failure (print on the bed
   at progress 0, then gone, at progress 0) — both FAIL on
   2158 (no alert, no report), 54 passed / 2 failed.
2. THE GATE IS REDUNDANT FOR THE FALSE POSITIVE. The 2158
   report itself said the arming layer is what actually
   fixes the head-as-baseline case, and the gate alone
   would only delay it. Arming is the mechanism: a baseline
   is trusted only once a later frame shows it still there
   (overlap >= 0.5). The head moves continuously while
   printing and frames arrive at most every 2 minutes
   (Worker.CapturePrintSnapshotsAsync), so a head baseline
   never survives to arm — the second frame shows the head
   moved and the baseline is discarded. Evidence: harness
   B16 (head-only frames at progress 10+, no report) passes
   by arming alone — the gate does not even apply at
   progress 10+. A17/B15 (head frames at progress 0) still
   pass with the gate removed, by arming alone.
3. THE GATE'S PROTECTION COVERS A SCENARIO THAT DOES NOT
   OCCUR. The only false positive arming alone cannot stop
   is a head that sits still for two consecutive frames (2+
   minutes apart) and then moves away. At print start the
   head is in continuous motion (purge is seconds, the
   first layer is continuous movement); a 2-minute dwell
   while the printer reports "printing" at progress < 2%
   is not part of a normal start sequence. And the gate
   never protected the mid-print parked-head case anyway
   (progress > 2% there) — that residual is unchanged.
4. A PROGRESS GATE IS THE WRONG SHAPE FOR THIS FAILURE
   CLASS, AT ANY THRESHOLD. The first layer is progress ~0%
   for every print, whatever its size. Any gate above 0
   blinds the detector to a part that detaches during the
   first layer; lowering the gate (1%, 0.5%) only narrows
   the blind window, it does not close it. Gating only the
   detached type does not help either — this failure IS the
   detached type. The gate has to go.

CHANGED FILES
-------------
- src/C3DBridge/FailureDetector.cs
  - REMOVED: MinProgressPercent = 2 and the early return
    in AnalyzeFrame that ignored every frame below 2%
    progress. Frames at any progress are now baselined and
    classified; arming is the only thing that keeps the
    moving head from alerting. No other detector logic
    changed (MinBaselineMass, DetachedOverlapMax, the two-
    frame confirmation, and all four classifiers are
    untouched).
  - Header comments rewritten: the "no progress gate"
    rationale (the 6-hangers true positive, first-layer
    adhesion window) and the arming rationale (why the
    head never arms, the 2-minute cadence) now state the
    corrected design. The parked-head residual is recorded
    in the header.
- src/C3DBridge/Program.cs
  - Version 2026.1206.2158-failure-detector-early-print
    -> 2026.1206.2214-failure-detector-early-adhesion.
- harness/failure-detection-harness/Program.cs
  - NEW A20/A20b/A20c: the 6-hangers true positive replayed
    at progress 0 — print on the bed (baseline), a good
    frame arms it, then two consecutive gone frames (empty
    bed) must alert "detached". A20c is the discriminating
    check: it FAILS on 2158 (the gate) and passes with the
    gate removed.
  - NEW B17: the same failure end to end through the
    FailureWatch (new decode marker 8 = blank / empty bed)
    — it must report detached. Also FAILS on 2158.
  - A19 reworded: low-progress frames are now handled by
    arming, not by a gate; the checks themselves are
    unchanged in outcome and still pass.
  - C1 re-pinned to 2026.1206.2214.
- harness/printer-controls-harness/Program.cs,
  harness/update-while-printing-harness/Program.cs,
  harness/u1-thermals-harness/Program.cs,
  harness/ftps-retry-harness/Program.cs (untracked, disk
  only): version pins re-pinned to 2026.1206.2214.

VERIFICATION (run by me, on the Release build)
----------------------------------------------
- Bridge build: 0 errors (5 pre-existing warnings).
- failure-detection-harness: 56 passed, 0 failed.
  (Was 52/52 on 2158; +4 new checks A20/A20b/A20c/B17
  — A20c and B17 fail on 2158, 54/2, and pass with the
  gate removed. A17/B15/B16 — the head-only false-positive
  regressions — still pass with the gate removed, by arming
  alone.)
- printer-controls: 244 passed, 0 failed.
- u1-thermals: 17 passed, 0 failed.
- No dashboard change needed and no contract check run:
  no wire name changed (FailureDetection, the §U
  failure_type values, and the thermals shapes are
  untouched).

DEPLOY
------
Bridge only. No dashboard change. Deploy is via Get
updates on 3d1PC, per the rule — NOT installed here.
Note for the deploy: 2158 itself has not been installed
yet either (it was pushed Dec 6, 22:05, also awaiting Get
updates). This build supersedes 2158 — install 2214, not
2158; the 6-hangers retry Marlena is about to run is the
live test for it. Auto-pause stays OFF, as Marlena set it.

LIVE TESTS OWED AFTER DEPLOY
----------------------------
1. Confirm the bridge reports
   2026.1206.2214-failure-detector-early-adhesion with a
   fresh heartbeat.
2. The 6-hangers retry (plate cleaned, ready): watch for
   a detached alert ONLY if it genuinely comes off again
   — and no alert if it prints fine (the head-only false
   positive must not return).
3. A real early adhesion failure is the case this build
   exists for; the retry is the first chance to see it
   live. A genuine detachment test (a print that comes off
   the bed) is still owed before this detector is trusted
   for auto-pause.

HONEST RESIDUAL LIMIT (unchanged from 2158)
--------------------------------------------
The classical detector cannot tell a parked head from a
print: if the head sits in the same place for two
consecutive snapshots (parked/paused 4+ minutes) the
baseline arms on it, and the head then moving away reads
as detached. During active printing the head moves
constantly, so this needs a 4+ minute park to trigger. A
trained local model behind the IFailureDetector seam is
the real fix for that case — out of scope for this build.
