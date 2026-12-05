CHANGES — C3D Bridge 2026.1204.1796-multi-copy
====================================================
Date: 2026-12-05
Base: 2026.1204.1795-watchdog (main at dcb2504)
Version bump: Program.cs 2026.1204.1795-watchdog -> 2026.1204.1796-multi-copy
Deploy: NOT deployed. Push to GitHub main, then install via
Get updates in the bridge tray (Marlena's rule, Dec 4, 20:17:
bridge installs go via GitHub only — NO Action1 install
step). Rollback: 2026.1203.1794-colormatch (live now;
1795-watchdog HOLDS, not deployed). No print started. No
printer touched. No dashboard contacted. No dashboard change
of any kind.

THE FAILURES (Dec 4, 2026)
---------------------------
Two failures blocked the same order — 2x Ryobi Stick Collar,
PETG Black, for the X2D. All collar slices on record were
1-copy; no 2-copy slice existed.

Bug 1 — the slice report never landed. Live 1794 log, Dec 4
19:51:29, slice_1796431452_9689: "sliced G-code is 16026697
bytes, over the 104857600 report cap. Failed; nothing
attached." The bridge then treated the refused report as a
transport failure, so the job stayed pending and the slicer
ran again, forever.

Bug 2 — the 2nd copy never arranged. U1 slice_1796430552_3426
+ P2S slice_1796430552_8893 failed "slicer exited with code
-21: Slic3r::CLI::run found error, exit" / "arrange failed:
ap.name input_2 ap.bed_idx 1, plate index 0".

WHAT THIS BUILD CHANGES
------------------------
Bug 1 — the real cause: the bridge cap (100 MiB raw) was
looser than the dashboard's real accepted size (64 MiB
decoded, CONTRACT.md §E.2). A slice of 64-100 MiB passed
the bridge check, was refused by the dashboard with 400
c3d_slice_too_large, and was retried forever. The quoted
16,026,697-byte log line is arithmetically impossible
against the 1794 source (16,026,697 < 104,857,600) — either
the transcription dropped a digit or the running binary
differed from committed 1794 source; the verbatim bridge.log
line from 3d1PC closes that question (open item in the
SPEC). The demonstrable bug does not depend on it.

- SlicePoller.cs: MaxReportBytes 100 MiB -> 64 MiB
  (67,108,864, the dashboard's cap). Both cap-failure paths
  now log raw AND base64 lengths (Base64Length helper) and
  name the dashboard's accepted size in the failure reason.
- DashboardClient.cs: ReportSliceAsync returns the HTTP
  status code as well (0 = never reached the dashboard).
- SlicePoller.cs: IsDashboardRefusal — 400/404/409/413/422
  fail the job honestly (report 'failed', work folder
  retained) instead of staying pending for a retry that can
  never succeed. 401/403 (auth), 408/429 (transient), 0 and
  5xx (transport/server) still stay pending and are retried.

Bug 2 — the real cause, two layers: (1) the 3MF->STL merge
double-applied nested component transforms (trimesh scene
loader), producing 2 ghost collar copies on top of the 2
real ones (85,744 tris, Z 0-90.65 mm, 234.6 g, 4,287,284
bytes — byte-identical to the parent's "Input STL"); (2) the
quantity path arranged N copies of the whole merged blob
instead of N instances, so 2 copies could not fit the bed
(exit -21). Reproduced exactly with OrcaSlicer 2.5.0 on
this VM.

- tools/3mf-to-stl.py (rewritten): parses the 3MF XML
  directly (ElementTree), applying every transform exactly
  once; whole-scene default, plus --item-object-id <id> to
  extract one build item. Units scaled to millimetres.
  Self-contained binary STL writer (normals computed from
  the winding); needs numpy only — trimesh/networkx no
  longer required. Pure ASCII. Collar whole scene now:
  21,436 tris, Z 0-79.24, 1,071,884 bytes; --item-object-id 3:
  10,718 tris, one collar.
- Inspect3mf.cs: Inspection gains PlateInstanceCount (every
  build item on the chosen plate, duplicates included) and
  FirstPlateItemObjectId ("" when the plate's ids are not
  model object ids, e.g. the plate_N.json bbox fallback).
  Bare models count their <build> items, not every resource
  object.
- SliceQuantity.cs: SlicePlateAsIs(quantity, plateInstances)
  — true exactly when quantity > 1 and the plate already
  carries that many instances.
- SlicePoller.cs: a plate sliced as-is needs no conversion
  and no assemble list (ArrangeCopies 1) and keeps every
  filament the plate declares (multi-filament refusal gated
  on as-is; two-filament preset resolution extended to
  as-is). Otherwise one instance is extracted and N copies
  arranged; an unidentifiable first item fails honestly.
  Snapmaker Orca is inspected too when quantity > 1.
  Multi-plate 3MF no longer refused for quantity > 1.
- SliceEngine.cs: SliceRequest gains ArrangeCopies (default
  0 = full quantity, clamped to 1..Quantity); Start() /
  BuildArguments() arrange on it; Convert3mfToStlAsync gains
  the item-object-id passthrough (with a clear failure when
  the local script predates the flag); ClassifyError maps
  "arrange failed" (from stdout/stderr AND the slicer's
  --logfile) to kind "fit" with copies + plate + bed size
  from the printer preset's printable_area.
- SliceService.cs: same as-is / extract decision from the
  stored job.Inspection; BuildSliceRequest passes
  ArrangeCopies; job JSON exposes plate_instance_count and
  first_plate_item_object_id; creation-time multi-plate
  quantity refusal removed.

NOT changed: no new wire names; the dashboard chunked
slice endpoint is NOT wired (not in CONTRACT.md, same
64 MiB ceiling, not needed for the ~14 MB collar slice);
no retry-count change, no job deletion.

FILES
-----
- src/C3DBridge/Program.cs (version bump only)
- src/C3DBridge/SlicePoller.cs
- src/C3DBridge/SliceEngine.cs
- src/C3DBridge/SliceQuantity.cs
- src/C3DBridge/Inspect3mf.cs
- src/C3DBridge/DashboardClient.cs
- src/C3DBridge/SliceService.cs
- tools/3mf-to-stl.py (rewritten)
- SPEC-2026.1204.1796-multi-copy.md (new)
- CHANGES-2026.1204.1796-multi-copy.md (this file, new)
- harness/slice-quantity-harness/Program.cs (1796 pins;
  harness/ is untracked by design, ships in the version
  tree only, never committed)
- C3DBridge-2026.1204.1796-multi-copy/harness-repro/proof-1796.py
  (real-Orca proof; version-tree scratch, never committed)

VERIFICATION (this VM, Dec 5, 2026)
--------------------------------------
- dotnet build -c Release: 0 warnings, 0 errors.
- slice-quantity-harness: 136 passed, 0 failed (56 new
  1796 pins).
- slice-service-harness: 129 passed, 0 failed.
  two-filament-slice-harness: 71 passed, 0 failed.
- Real OrcaSlicer 2.5.0 proof (proof-1796.py): 6/6 checks
  passed. As-is (3MF direct): exit 0, 2 objects, 101.8 g,
  350 layers, 13,725,171 bytes. Extract + arrange count 2:
  exit 0, 2 objects, 108.0 g, 396 layers, 14,398,578 bytes.
  Fixed whole-scene STL, 1 copy: exit 0, 1 object, 107.4 g
  (was 45.1 MB / 234.6 g with the ghost STL). Control (OLD
  ghost STL, count 2): exit 235 (-21), "arrange failed".
- Duplicate-definition scan: no new name defined twice.
  Placeholder scan: no matches in any changed file.
  py_compile on the new script: OK.
- Contract check: 32 passed, 0 failed (live bridge tree vs
  dashboard 0350-multi-copy).

OPEN ITEMS (see SPEC for detail)
---------------------------------
- Dashboard builder must update bridge-tools/3mf-to-stl.py
  to this build's script and bump the scripts version, or a
  later dashboard sync downgrades the bridge's script back
  to the ghost-producing version.
- Chunked slice delivery needs a CONTRACT §E.2 entry before
  the bridge wires /farm/slice-chunk.
- Verbatim bridge.log line for slice_1796431452_9689 (Dec 4
  19:51:29) from 3d1PC would close the Bug 1 transcription
  question.

AMENDMENT — Dec 4, 21:08 EST: watchdog Nullable[datetime] .Value runtime bug (shared script)
-----------------------------------------------------------------------------------------------
The 1796 tree ships Watch-C3DBridge.ps1 from the 1795 watchdog
build. The Dec 4, 20:37-21:08 test re-run on 3d1PC proved the
script's [Nullable[datetime]]$ProcessStartTime parameter plus
($Now - $ProcessStartTime.Value) throws "Cannot find an overload
for op_Subtraction" under Windows PowerShell 5.1 (the bound
value arrives as a plain DateTime whose .Value is empty) — a
real bug in the live watchdog path, not a test artifact. Fixed
in the same way as the 1795 tree (plain [datetime] parameter
with a [datetime]::MinValue sentinel; no .Value anywhere;
regression case 21 in the decision tests). This tree's
Watch-C3DBridge.ps1 is byte-identical to the fixed root copy.
New 1796 zip SHA:
7a6131b1a593a8321d556767e942ed8dc259ac312cca705f09525dba3115ae81
(2,754,681 bytes). Re-verified with this build: dotnet build
0 warnings / 0 errors; C# watchdog harness 10/10; contract
check 32/32 vs dashboard 0349; slice-quantity harness 136/136.

AMENDMENT — Dec 4, 21:16 EST: auto-remap refused a near-black file colour (shared remap code)
-----------------------------------------------------------------------------------------------
The live bridge (1794-colormatch) refused both 1-copy Ryobi Stick Collar jobs on the X2D
(farm_1796434948_3279, farm_1796435019_9092): "filament position 0 (PETG #080A0D) has no live
AMS tray" — while A1 held PETG Black. Root cause in AutoRemap.ColorNameByHue: #080A0D (RGB
8,10,13) has delta/max 5/13 = 0.38, so it read as chromatic, then fell under the lightness
floor (10.5 < 15) and resolved to NO name — neither remap tier could match it against the
live Black tray. Fix (src/C3DBridge/AutoRemap.cs only): a near-black hex by ABSOLUTE spread
(max <= 40 AND channel spread <= 12) is Black before the saturation test — the relative
delta/max ratio is meaningless this close to zero. Genuinely dark colours keep their names:
dark red #200000 (delta 32) is still Red, dark navy #0A0A28 (delta 30) is still Blue, dark
grey #333333 still does not match black. Tiered rule unchanged. Regression: 11 new cases in
harness/auto-remap-harness (section F), including the exact live case end-to-end (collar
plate PETG #080A0D vs X2D A1 PETG Black -> tray 0). This tree's AutoRemap.cs is
byte-identical to the fixed root copy. Re-verified with this build: dotnet build 0 warnings
/ 0 errors; auto-remap harness 85/85; contract check 32/32 vs dashboard 0349; C# watchdog
harness 10/10; slice-quantity harness 136/136. New 1796 zip SHA:
36d0b0f339909cb74138b92c93f7a9f599ff423be8266ebcd50b72d5856704df
(2,755,110 bytes). The same fix ships in the 1795 zip
(SHA 6bc8b2c329b67f77a0fcbd9bc9018779979e1ab7afb29ef5502085f8807f16b4).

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
slice-quantity harness 136/136; contract check 32/32 vs dashboard 0349. New 1796 zip SHA:
da553118ae9b3f986a49bd63bca3c1196885d88d8dcae158c389de5ed1ee3f0a
(2,756,008 bytes). The same fix ships in the 1795 zip
(SHA c1f5f8246549a3d5127dd244c81cad3a9299856511db011ad6dd7cd8b33be760).
