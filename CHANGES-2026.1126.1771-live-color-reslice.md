# CHANGES — Bridge 2026.1126.1771-live-color-reslice

## What changed

Live-color re-slice (Marlena, Nov 26 2026, 21:22): "Colors will change
head regularly, it should ask what the colors are and match it to that
head, if the slice isn't right it should run the slice to the right
head." The color on each toolhead changes regularly (she swaps
filaments), so the color-to-head mapping is never fixed. The system must
always read the CURRENT colors from the machine (live AMS/slot report)
and match the job to the head that currently has the right color (and
material). If the slice isn't for the right head, RE-SLICE it for the
right head automatically — do not block the job on a tool mismatch when
a re-slice to the correct head would fix it.

The case: Bench-Car farm_1795450401_8644 and 6-hangers
farm_1795641375_6040 (U1, PLA Black, plate1-193.gcode) are BLOCKED with
"File-tool mismatch: this file declares tool T0, but the job slot maps
to tool T2" — while the black PLA actually sits on T1. The file saying
T0 and the job saying T2 are both wrong; the right head is T1.

The live proof that the slice path itself must carry the tool (Nov 26
21:47–21:59, dashboard 0287 + bridge 1770): the Tall x5 white job
farm_1795732819_5468 was unblocked and re-sliced with "Re-slice even
where a slice already exists" forced. The bridge produced a NEW plate,
plate1-205.gcode — but it STILL declares T0, not T3, and the job
blocked again at 21:55:17 with the same T0/T3 mismatch. The dashboard's
Slice form has no tool choice and did not resolve the tool from the live
slots, so the slice job carried no target_tool and the slicer defaulted
to T0. The bridge half of the fix pins the other end (see SlicePoller
below); the dashboard 0288 half must carry the resolved target_tool in
the slice request end to end (dashboard → bridge → slicer).

- New shared lookup in `Safety.cs`: `LiveHeadForJob(material, color,
  live)` — the toolhead that RIGHT NOW holds the job's material+color,
  from the printer's live slot report. Never a stored mapping, never a
  fixed color-to-head table. Both material AND color must be known on
  the job side (the same rule as the dashboard's
  `target_tool_for_slice`); unknown on either side reads as null, never
  a guess. Material compares on the normalized base (1769:
  "PLA SnapSpeed" matches a job asking for "PLA", "PLA-CF" stays
  distinct); color compares name-vs-name / hex-vs-hex (a name versus a
  hex is incomparable and never matches). Slot ids are 0-based tool
  indices (contract §F.3) on every printer — U1 toolheads and Bambu AMS
  trays alike. First match wins; null when no live slot matches, the
  printer reports no slots, or a slot id is not an integer.
- `SlicePoller.cs` — the slice now PROVES its head:
  - New `EffectiveTargetTool(slicer, targetTool)`: one rule for which
    tool a slice is for (snapmaker-orca honors target_tool, every other
    slicer reads T0), used by the invocation AND the output verification
    alike, so the two can never disagree.
  - New `TargetToolMismatchReason(decl, targetTool)`: after slicing for
    a nonzero target tool, the bridge parses the sliced G-code with the
    same `GcodeFileParser` the dispatch gate uses and requires it to
    declare the requested tool. A wrong-head, tool-less, or unreadable
    output fails the slice job honestly (work folder retained) instead
    of being reported 'done' and blocking the farm job again. T0 slices
    skip this entirely (today's behavior — the file-tool gate at
    dispatch is the backstop there, as before). Bambu plates never reach
    it (their effective tool is always T0).
  - New `SliceDoneReason(job, plate, quantity, effectiveTargetTool)`:
    the 'done' reason names the tool it sliced for ("Sliced for
    <model>, plate <n> (target tool T<n>)."), riding the existing
    free-text `reason` field (contract §E.2) — no new wire field. A T0
    slice reads byte-identical to 1770.
  - The 1765 invocation is unchanged: `--load-filament-ids` (quantity
    1) and the assemble-list `filaments` array (quantity > 1) still
    carry the target tool to Snapmaker Orca.
- `FarmPoller.cs` — the file-tool hold now names the fix:
  - New `LiveHeadNoteForFileTool(job, declared, slot, liveHead)`: the
    live-head sentence appended to a file-tool hold reason ("" when
    there is nothing to add). A third head means "re-slice for
    T<live>"; the live head equalling the declared tool means the file
    is already right and the job's slot is stale; the live head
    equalling the slot means the slot is right and the file needs the
    re-slice. The hold itself is unchanged — the job still waits, it
    has no slice for the live head yet. The bridge never queues that
    re-slice itself: slice jobs come from the dashboard
    (farm/slice-jobs), which resolves target_tool from the same live
    slots.
  - New `LiveResliceDiagnosisApplies(job)`: true only for a QUEUED farm
    job. A printing job is never re-sliced, and a
    bridge-confirmation-pending job is never re-sliced either (its start
    is already forwarded and awaiting print confirmation).
  - `SliceToolGateHoldReason` keeps its exact 1770 three-argument
    signature: older harnesses call it by reflection with three
    arguments, so a fourth parameter — even an optional one — would
    break them (caught by the gate-toggles harness during this build;
    the diagnosis rides the separate helper above instead).
  - The per-slot AMS holds (`ams-slot-material`, `ams-slot-color`) gain
    the same live-head note when the job's own slot contradicts the job
    but another live head holds the filament.
- `PreSendVerifier.cs` — tray refusals (`tray-missing`,
  `tray-material-mismatch`, `tray-color-mismatch`) gain the same
  live-head note via a private `LiveHeadNote` helper ("Live AMS trays
  hold <material> <color> on tray <n> — re-slice for that tray or
  correct the slot."). The refusal stands; only the reason gains the
  live head. Plate-integrity checks are untouched.
- `CONTRACT.md` (bridge copy): synced byte-identical to the dashboard
  0287 tree's copy. The bridge copy had drifted stale (it lacked the
  `gate_toggles` row in §A and the `target_tool` row in §E.1, among
  others); the dashboard owns all names, so the copy now matches
  exactly. No contract field was added or changed by this build.
- Version bump in `Program.cs` only.

## What did NOT change

- No new wire or contract field. `target_tool` (contract §E.1) and the
  existing slice/AMS fields are reused; the tool rides the existing
  free-text `reason` field on the slice report and the hold reason on
  the farm job report.
- Gate toggles (1770), wake (1768), FTPS retry (1767), slice quantity
  (1763), plate packaging, printer controls, MQTT recovery, and the 1769
  AMS material normalization are untouched except where the new
  slice-target code calls them.
- Safety: a re-slice never dispatches a job by itself — it only fixes
  the slice; the normal gates still decide dispatch. Never slices or
  dispatches a job that is currently printing or bridge-confirmation-
  pending. Never auto-shifts a job to a different printer.
- `EvaluateAmsMatch` (the AMS safety report) still verifies the job's
  OWN slot, not the live head: reporting "match" for a job whose slot
  is stale would mark AMS confirmed for a job that still cannot start.
  The file-tool / per-slot diagnosis names the live head instead, and
  the dashboard's slot correction clears everything together.
- The dashboard half is NOT in this build: queueing the re-slice with
  target_tool resolved from live slots, and correcting the job's slot
  when the file already declares the live head, belong to dashboard
  0288. Until it lands, a manual re-slice from the Slice form still
  cannot target a tool (proven live by plate1-205) — and a 1771 bridge
  will now fail such a wrong-head slice honestly instead of storing
  another T0 plate.

## Verification

- Baseline: local src/ diffed byte-identical against the shipped 1770
  zip (excluding bin/obj) before any change; CONTRACT.md also matched
  the zip's copy.
- dotnet build 0 warnings / 0 errors (`~/.dotnet/dotnet` 8.0.428).
- New harness `harness/live-color-reslice-harness/` **90/90**, including
  the Tall x5 regression: a T0 file + target T3 is a mismatch
  (plate1-205 must FAIL, never report done), a T3 file + target T3
  passes, the T3 slice reason names the tool, and the Tall x5 poller
  case (file T0, slot T3, white PLA SnapSpeed on T3) holds on file-tool
  naming the re-slice for T3. Cases (a)–(d) all covered: (a) T1 slice
  verified + reported, (b) color on NO head left alone (bare hold, no
  re-slice target), (c) printing / bridge-confirmation-pending jobs
  never re-sliced (helper + poller level), (d) regressions below.
- Regressions vs the 1771 DLL: wake-recovery **41/41**, ftps-retry
  **17/17**, slice-quantity **79/79**, plate **147/148** (H15c
  pre-existing, unchanged since 1767), printer-controls **194/194**,
  mqtt-recovery **98/98**, ams-material **38/38**, gate-toggles
  **78/78**. The version assertion in each regression harness was
  bumped to 1771 (the established convention — each build pins the
  harnesses to the DLL under test); thermal harness left as-is
  (pre-existing broken, pins version 2026.1115.2147).
- Contract check vs dashboard 0287: **30/30 PASS**.
- Duplicate scan clean (0 per-file duplicate definitions; each new
  1771 method defined exactly once); no TODOs added (the one "XXX"
  grep hit is the pre-existing HMS "XXXX-XXXX" format text).
- Harness-environment note: stock .NET HttpClient cannot complete a
  loopback request in this VM at all (it hangs until its timeout; raw
  sockets work fine — proven with a ConnectCallback test), so the
  poller-level file-tool tests use the Drive-for-Desktop fallback from
  a seeded local sync folder instead of a localhost file server. That
  is a harness-environment quirk, not a bridge bug: the bridge's
  HttpClient downloads farm files on 3d1PC every day.

## Ship

- Zip: `C3DBridge-2026.1126.1771-live-color-reslice-source.zip`
  (654,053 B, SHA-256
  `8d768c29be48c1ff4f7400b9bf12dc69da6507b2c5fb9dba39cbee6900722636`,
  MD5 `ff90cb01969c6cc7a3e365477b0b7edb`; top folder +
  src/C3DBridge + CONTRACT.md, 57 files, no .ps1, no bin/obj;
  extracted copy diffs byte-identical; file list identical to the 1770
  zip except the top folder name).
- Drive: uploaded to folder "source code 3d"
  (1eI61RraAXf_f-aCm6trOwDWk45c8GVot), file ID
  `10GUUQOHaxsM40re1xTkE3j6NtL-VJD9p`; Drive size 654053 + MD5
  `ff90cb01969c6cc7a3e365477b0b7edb` verified against local.
- Changed source files vs the 1770 baseline: exactly FarmPoller.cs,
  PreSendVerifier.cs, Program.cs, Safety.cs, SlicePoller.cs, plus
  CONTRACT.md (synced copy).
- NOT deployed. Do NOT touch the live bridge (1769, and 1770 which
  deployed Nov 26 21:40, PID 24504, self-test 10/10).
