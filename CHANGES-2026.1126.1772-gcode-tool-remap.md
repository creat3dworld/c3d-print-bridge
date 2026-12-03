# CHANGES — Bridge 2026.1126.1772-gcode-tool-remap

## What changed

G-code tool remap (Marlena, Nov 26 2026, 22:04): "Yes, build the
remap" + "That would save on the number of slices we have to store."
At dispatch, instead of holding a single-tool U1 job on a file-tool
mismatch (and waiting for a re-slice that stores a new plate), the
bridge REWRITES the downloaded G-code's tool numbers to the live head
— on a temp file only, never stored — verifies the remapped file
declares the live head, and sends it. One stored slice serves any
head; that is the storage saving.

The case: the Tall x5 white job farm_1795732819_5468 was re-sliced to
plate1-205.gcode — still declaring T0, not T3 — and blocked again.
In 1771 the bridge could only name the re-slice for T3 and wait for a
new plate. In 1772 the same shape remaps at dispatch: the T0 file is
rewritten to T3 on a temp file, verified, and sent — no new slice
stored. A remap that still declares T0 is a FAIL.

- `GcodeParse.cs` — the streaming parser now also reads the slicer's
  per-tool / per-filament header lists, in the same single streaming
  pass (they are comment lines, already handled in the comment
  branch): `filament_map` (per-tool, 1-based filament indices, e.g.
  "2,1,1,1" means tool 0 uses filament 2), `filament_type`
  (per-filament materials), `filament_colour` (per-filament hex, '#'
  stripped, upper-cased), `nozzle_diameter` (per-tool diameters).
  New `GcodeDeclaration` fields (init-only, defaulted, additive):
  `FilamentMap` (List<int>), `FilamentTypes` (List<string>),
  `FilamentColours` (List<string>), `NozzleDiameters`
  (List<double?>). Missing line = empty list, never a default; an
  unparseable nozzle_diameter entry reads null, never guessed. No
  existing field's behavior changed — except one genuine bug the
  remap exposed (see below).
- New `GcodeToolRemap.cs` — the remap planner + streaming rewriter +
  verifier:
  - `TryPlan(decl, jobMaterial, jobColor, liveHead, liveNozzleMm,
    out mapping, out reason)`: exactly ONE distinct real tool
    (Bambu sentinels T65535/T65279 are never tools); zero or several
    is not remappable. A live head equal to the file's tool returns
    "already correct" — no remap needed, not a failure. Material:
    the file's filament_type for the tool's filament must base-match
    the job material (Safety.MaterialsMatch); the filament index
    comes from filament_map (1-based, per tool), or — with no map —
    the single-filament rule (exactly one type + one tool means that
    tool uses that filament; several types with no map is ambiguous).
    A missing type entry is never guessed. Nozzle is STRICT: the
    file's SlicedNozzleMm (profile label only) and the live head's
    nozzle must BOTH be known AND equal, or the plan refuses. Every
    refusal reason starts with the exact prefix "Tool remap
    refused: " (the dashboard matches on it), e.g. "Tool remap
    refused: file material PETG does not match job PLA." and "Tool
    remap refused: file sliced for 0.2 mm nozzle, head T3 is
    0.4 mm."
  - `RemapFileAsync(sourcePath, destPath, mapping, ct)`: streaming
    line-by-line (StreamReader → StreamWriter, "\n" endings; the
    file is never loaded whole, the source is never altered).
    Rewrites ONLY bare T commands (first token exactly "T<old>" on
    a non-comment line — M104 T0 ... is not one, a T inside a
    comment is not one, sentinels are never tools — trailing comment
    preserved) and the `; filament_map = ...` header line (the two
    entries swap, so the filament index follows the tool: "2,1,1,1"
    remapped T0→T3 becomes "1,1,1,2"). M104/M109 lines,
    filament_type / filament_colour (per-filament lists, unchanged),
    and nozzle_diameter (the per-tool MACHINE list — it describes
    the printer's heads, not the slice's nozzle) are left alone. No
    filament_map line means none is added. Returns the count of
    lines rewritten.
  - `VerifyRemappedAsync(path, expectedTool, ct)`: re-parses with
    the real GcodeFileParser and requires ParseOk AND FirstTool ==
    "T<expected>" AND every distinct real tool == expectedTool.
- `FarmPoller.cs` — dispatch insertion after ParseAsync, before the
  file-tool gate, for non-Bambu plates only, with the `slice` gate ON
  only (OFF sends the file as-is — no remap), and for QUEUED jobs
  only (LiveResliceDiagnosisApplies — a printing or
  bridge-confirmation-pending job never remaps; the dispatch path
  already requires idle, and this is the dispatch-to-start method
  only). The live head comes from Safety.LiveHeadForJob (1771) and
  the live nozzle from PrinterStatus.NozzleDiameters. On success the
  remapped temp path becomes the file to send (startPath), the
  remapped declaration replaces the parsed one (and _lastParse), the
  file-tool gate is skipped as satisfied by the remap (logged), and
  the started report records "Remapped T<from>->T<to> at dispatch
  (live <material> <color> on T<to>); no new slice stored." on the
  existing free-text `reason` field (also Program.Logged). On a
  failed plan or verification the dispatch falls through to the
  existing file-tool gate unchanged (it holds with the file-tool
  reason + live-head note; the dashboard re-slices per 0288), and
  the refusal reason is logged. The remapped temp file is cleaned
  up on every exit path (CleanupStartFiles extended; the
  plate-package failure branch, which cleans tempPath directly,
  cleans it too). Bambu packaging, when it runs (Bambu adapter with
  a plain .gcode file), now packages the remapped bytes (startPath,
  not tempPath).
- `Program.cs` — version bump only.
- `GcodeParse.cs` — BUG FOUND BY THIS BUILD (the remap's strict
  nozzle check exposed it): the shipped ProfileNozzle regex required
  "mm" before "nozzle" (`\s*mm?\s+nozzle` — the first `m` was
  mandatory), so it NEVER matched the real profile labels — Bambu
  and Snapmaker both write "<number> nozzle" with no "mm"
  ("Generic PLA @U1 0.4 nozzle", "Bambu PLA Basic @BBL X2D
  0.4 nozzle") — and SlicedNozzleMm was always null for real files,
  which would have refused EVERY remap as "file nozzle unknown".
  The "mm" is now optional: "0.4 nozzle", "0.4mm nozzle" and
  "0.4 mm nozzle" all read 0.4; the "mm" forms read exactly as
  before. The rule is unchanged — the nozzle still comes ONLY from
  the profile label, never from extrusion widths. The parser's own
  doc comment already named the "<number> nozzle" form.
- `CONTRACT.md` (bridge copy): already byte-identical to the
  dashboard 0288 tree's copy; no contract field was added or
  changed by this build (no new wire field — the remap rides the
  existing file_parsed / job-report reasons).

## What did NOT change

- No new wire or contract field. The remap rides the existing
  free-text `reason` field on the farm job report; refusals ride the
  existing hold reason (the dashboard matches on the "Tool remap
  refused: " prefix).
- The file-tool gate itself is unchanged (same three-argument
  signature, same hold text); a failed remap falls through to it
  exactly as before. The 1771 live-head note still rides the hold
  when the remap refuses.
- The stored slice is never altered: the remap writes only a temp
  file (tempPath + ".remap"), the source bytes are untouched, and no
  new plate is stored. The dashboard still owns re-slicing (0288).
- Bambu plates never remap (isBambuPlate → skip). A remap never
  crosses printers, never remaps a printing or
  bridge-confirmation-pending job, never remaps to a wrong color or
  a mismatched nozzle — those all fall back to the re-slice path.
- Gate toggles (1770), wake (1768), FTPS retry (1767), slice
  quantity (1763), plate packaging, printer controls, MQTT recovery,
  and the 1769 AMS material normalization are untouched except where
  the new dispatch code calls them.
- Known gap (by design, noted not hidden): a bed-delegated (Bambu)
  start reports "started" later from the monitor, so that later
  report carries no remap note — the remap itself is already in the
  bridge log. Bambu plates never remap anyway; only a Bambu adapter
  with a plain .gcode file + bed delegation could hit it.

## Verification

- Baseline: the working copy (src-1772/) was diffed byte-identical
  against src/C3DBridge (excluding bin/obj) before any change;
  CONTRACT.md also matched the dashboard 0288 tree's copy.
- dotnet build 0 warnings / 0 errors (`~/.dotnet/dotnet` 8.0.428).
- New harness `harness/gcode-tool-remap-harness/` **75/75**,
  including the Tall x5 regression: a T0 file + live T3 (PLA White,
  0.4 mm) remaps T0→T3; the remapped file re-parses with FirstTool
  "T3", every T command rewritten, filament_map rebuilt, original
  file bytes unchanged, and no stored plate created (remap writes
  only the temp path). A remap that still declares T0 is a FAIL.
  Filament_map rebuild "2,1,1,1" → "1,1,1,2" asserted exact.
  Nozzle mismatch (0.2 vs 0.4), nozzle unknown (profile names no
  nozzle / live nozzle unknown), multi-tool, no live head,
  unparseable (empty / binary garbage / no T commands / no
  filament_type), material mismatch (exact "Tool remap refused: "
  text), already-correct, sentinels-only, no-map single-filament
  (allowed) vs no-map multi-filament (ambiguous) all covered, plus
  poller-level Tall x5 (remap logged, gate satisfied, no file-tool
  hold, dispatch reaches the adapter), nozzle-mismatch fallback
  (refusal logged, gate holds with the 1771 re-slice note), slice
  toggle OFF (no remap, file sent as-is), and
  pending_bridge_confirmation (never remaps). Fixtures are
  SYNTHETIC Snapmaker Orca G-code modeled on the verified real
  header format — no real plate1-203/205 file exists locally.
- Regressions vs the 1772 DLL: wake-recovery **41/41**, ftps-retry
  **17/17**, slice-quantity **79/79**, plate **147/148** (H15c
  pre-existing, unchanged since 1767), printer-controls **194/194**,
  mqtt-recovery **98/98**, ams-material **38/38**, gate-toggles
  **78/78**, live-color-reslice **90/90** (the 1771 harness
  re-pointed at 1772). The version assertion in each regression
  harness copy was bumped to 1772 (the established convention);
  thermal harness left as-is (pre-existing broken, pins
  2026.1115.2147). Regression copies ran from a scratch dir under
  src-1772/ (the shared harnesses and src/ were never edited); the
  slice-quantity copy initially crashed on a cwd-relative fixture
  path — the same crash reproduces against the 1771 DLL from the
  same cwd, so it is a harness-invocation quirk (run it from
  bridge-machine-update/), not a 1772 regression; run from there it
  passes 79/79. The ProfileNozzle fix did not move the plate
  harness (still 147/148, same single H15c failure).
- Contract check vs dashboard 0288: **30/30 PASS**.
- Duplicate scan clean (each new method defined exactly once; the
  one other `FilamentMap` property is the pre-existing,
  unrelated BambuPlatePackager one on a different type); no TODOs
  added.
- Harness-environment note: stock .NET HttpClient cannot complete a
  loopback request in this VM at all (it hangs until its timeout;
  raw sockets work fine — proven with a ConnectCallback test), so
  the poller-level cases use the Drive-for-Desktop fallback from a
  seeded local sync folder instead of a localhost file server, and
  assert on the captured log up to the adapter boundary (the generic
  adapter refuses upload by design). That is a harness-environment
  quirk, not a bridge bug: the bridge's HttpClient downloads farm
  files on 3d1PC every day.

## Ship

- Zip: `C3DBridge-2026.1126.1772-gcode-tool-remap-source.zip`
  (661,673 B, SHA-256
  `e2c955eb66b5049d7cb2911167ed4b994c2cf5736a0f9f212f5237a60c1eabd6`,
  MD5 `5abab2353027050e0711796cc473e0a6`; top folder +
  src/C3DBridge + CONTRACT.md, 58 files — the 1771 zip's 57 plus
  the new GcodeToolRemap.cs, no .ps1, no bin/obj; extracted copy
  diffs byte-identical; file list identical to the 1771 zip except
  the top folder name and the one new file).
- Drive: uploaded to folder "source code 3d"
  (1eI61RraAXf_f-aCm6trOwDWk45c8GVot), file ID
  `1CD1in_au1Mn7XOE-6-xchnlUE-6B8EzY`; Drive size 661673 + MD5
  `5abab2353027050e0711796cc473e0a6` verified against local.
- Changed source files vs the 1771 baseline: exactly FarmPoller.cs,
  GcodeParse.cs, Program.cs, plus new GcodeToolRemap.cs.
  CONTRACT.md unchanged (already matched the 0288 tree).
- NOT deployed. Do NOT touch the live bridge (1770 is live).
  src/C3DBridge and the 1771 zip were never touched (src/ diffs
  byte-identical against the shipped 1771 zip; the 1771 zip's
  SHA-256 still matches its recorded value).
