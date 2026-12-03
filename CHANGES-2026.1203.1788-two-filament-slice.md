# 2026.1203.1788-two-filament-slice — Changes (bridge)

**Base:** live bridge source — the 1787 tree (which already contains
all of 1786). **Scope:** the Bambu slice path only — a two-filament
3MF now slices correctly instead of crashing Bambu Studio CLI.
Dashboard does NOT change (no new wire field, no dashboard code
touched); the live 0325 dashboard tree stays as-is.

**The crash this fixes (Dec 3, 2026, 08:22, from bridge.log + the
failed-slice folders on 3d1PC):** the Book of Mormon v3 3MF declares
TWO filaments (white PETG case on extruder 1, black PETG relief on
extruder 2, filament_maps "1 2 1 1", Auto For Flush, empty
filament_sequence.json) but the slice flow loaded exactly ONE
filament preset (the library entry's material) and passed
FilamentIds: null, so Bambu Studio CLI — after ~2.5 min of
import/prepare — crashed with 0xC0000005 (access violation) when it
needed filament 2's properties. The mesh is identical to v1 (104,784
triangles); v1 failed gracefully (-100) because its embedded
project_settings.config carried both filaments. Orca/U1 succeeded
because it sliced a merged STL (single material).

## What changed

- New `SliceFilamentResolver.cs` — pure static, never throws; a
  failure returns an Error string, never a guessed preset:
  `ResolvePresets(jobPresetPath, printerPresetPath, presetsDir,
  declaredMaterials)` — one slot or fewer reads as the job preset
  alone; slot 1 is always the job preset; a later slot with the same
  material family as the job preset repeats the job preset (the
  common multi-colour case: same material, different colours — colour
  never changes slice properties); a different family takes
  `FindPresetForMaterial`; no match fails honestly naming the
  material. `JobPresetFamily` flattens the job preset and reads
  `filament_type` (string or array-first). `FindPresetForMaterial`
  enumerates `*.json` in the presets folder, flattens each, matches
  the filament_type family; it prefers the filename containing the
  printer-model token (`PrinterModelToken`: "p2s-printer.json" →
  "p2s", "x2d-printer.json" → "x2d", "u1-printer.json" → "u1", else
  the stem); otherwise it takes a match only when exactly one preset
  carries that family; otherwise null (none or ambiguous).
  `QuantityRefusalReason(extruderCount, quantity)` — quantity > 1
  AND extruders > 1 refuses (the arrange path converts the 3MF to a
  single merged STL, silently dropping the second filament); every
  other combination passes.
- `SlicePoller.cs` — `StartSliceAsync`, for bambu-studio/orcaslicer
  + 3MF input: inspects the 3MF (`Inspect3mf.Inspect`) before
  slicing (failure fails honestly and retains the failed-slice
  dir); refuses multi-filament quantity > 1 before conversion; at
  quantity 1 builds the material list from the inspection
  (`FilamentTypes[extruder-1]`, unknown material fails honestly) and
  resolves the preset list through `SliceFilamentResolver`; the
  `SliceRequest` now carries `FilamentPresetPaths:
  filamentPresetPaths` (was a single hard-coded preset) and
  `FilamentIds` stays null for Bambu/Orca — the 3MF's own filament
  map assigns objects to slots, no `--load-filament-ids` forcing.
  The "slicing started" log line appends "(N filament presets:
  name1, name2)" when more than one is loaded.
- `Inspect3mf.cs` — two additions, plus a pre-existing plate bug
  found while testing (see below):
  - The `Inspection` record gains `AllPlateExtruders` (distinct
    extruders across ALL plates; a bare model reads [1]).
  - `ReadResourceObjects` now also collects `<base>` elements (name
    + displaycolor) from `<basematerials>` on the same streaming
    XmlReader pass; when the config filament_type/filament_colour
    lists are empty, the inspection fills them from basematerials
    (types via `FilamentMapper.MaterialFamily`, colours via
    displaycolor). A config list, when present, stays authoritative
    — it is never overridden by the bases.
  - **Plate-parsing fix:** the old code only read `<object>`
    descendants of `<plate>`, but real Bambu model_settings.config
    lists objects at root level and the plate lists
    `<model_instance>` elements with object_id. Without this fix,
    Inspect3mf fails the v3 file with "3MF plate 1 carries no
    objects" — which would have made the poller change refuse every
    real Bambu 3MF slice. The fix builds a rootObjects dict from
    `doc.Root.Elements("object")` (name + extruder) and, when the
    `<object>`-under-`<plate>` form yields nothing, resolves
    `<model_instance>` object_ids against it (id = object_id so
    off-plate matching works; extruder/name from the root object,
    else extruder 1 + object_id as name).
- `Program.cs` — Version →
  `2026.1203.1788-two-filament-slice`.
- The slice service needs NO code change: it already supports plural
  `FilamentPresets` and gates multi-filament files to "mapping"
  status; the basematerials fallback improves its mapping response
  for v3 from blank to PETG/#FFFFFF and PETG/#000000.

## The v3 file and the v4 rebuild

The bridge fix alone addresses the diagnosed crash cause (the
missing preset for filament 2). A second suspect was the v3 file's
own empty `filament_sequence.json` (`{"plate_1":{"sequence":[]}}`),
which contradicts the plate's filament map and could independently
cause the same crash — and the CLI cannot be run here to tell the
two apart. So BOTH were applied; each is independently correct and
harmless:

- `book-of-mormon-case-cover-relief-v4.3mf` (1,001,693 B, 8 entries)
  — built by `~/workspace/book-of-mormon-case/rebuild-relief-v4.py`
  from v3, changing ONLY filament_sequence.json to
  `{"plate_1":{"sequence":[0,1]}}` (0-based indices; filament_maps
  "1 2 1 1" 1-based → [0,1]); every other entry is byte-identical
  to v3 and the geometry is identical (104,782 triangles in the root
  model). v1, v2 and v3 are left intact.
- **v4 still has to replace v3 in the dashboard library
  (lib_1796275211_8921) before the re-slice test** — a browser step,
  not done here. The re-slice test is the live proof: v4 on the P2S
  after this bridge deploys.

## Verification

- New harness `harness/two-filament-slice-harness`: **71 passed, 0
  failed** — Inspect3mf on the REAL v3 file (PETG/PETG,
  #FFFFFF/#000000, extruders [1,2], plate count 1, 3 objects on the
  plate); v4 inspects identically and its sequence reads [0,1]
  while v3's reads empty; v1 inspects as a bare model with extruder
  1 only and no filament types (no regression); config-wins
  (PLA/PETG from the config beats ABS/TPU bases); three-filament
  file (PETG/PETG/PLA, extruders [1,2,3]); a JSON preset is not a
  3MF; resolver helpers (printer tokens, family from string/array
  nodes, broken preset reads as no family); ResolvePresets
  (single → job preset; PETG+PETG repeats it — the Book of Mormon
  case; PETG+PLA takes the same printer's PLA preset; three slots;
  array-form ABS; single unambiguous cross-printer TPU; X2D token
  wins over a generic ABS; deterministic first-alphabetical choice
  among two same-printer PETG presets; ambiguous ABS fails; missing
  PA fails naming the material; unrecorded material fails; broken
  job preset still resolves later slots); quantity refusal (2×2 and
  3×5 refuse; 1×2, 2×1, 1×1 pass); SliceEngine.BuildArguments with
  two presets (`--load-filaments "p1;p2"`, NO `--load-filament-ids`
  for Bambu) and with one preset (today's args unchanged) and with a
  supplied filament_ids (flag still emitted — the service path);
  wiring pins (poller inspects, resolves, carries the list, refuses
  quantity; inspection reads model_instance + root objects;
  AllPlateExtruders exposed); `Program.Version`.
- `dotnet build -c Release` 0 warnings / 0 errors (the build is the
  authoritative duplicate check for C# — a true duplicate type or
  method in the same namespace fails it; the new names are defined
  once each, verified by grep: SliceFilamentResolver,
  ResolvePresets, JobPresetFamily, MaterialFamilyFromNode,
  FindPresetForMaterial, PrinterModelToken, QuantityRefusalReason
  each 1 definition; AllPlateExtruders declared once in the
  Inspection record). Placeholder scan clean for the new/changed
  files (no TODO/FIXME/XXX/placeholder). No PHP changed, so no PHP
  lint applies.
- Contract check 32/32 PASS vs the live 0325 dashboard tree and this
  tree (run against the live 1788 tree, per the Dec 1 lesson).
  CONTRACT.json/CONTRACT.md audited versions updated to bridge
  1788 (dashboard stays 0325); the canonical copies and the bridge
  copies (root + this tree's CONTRACT.md) are byte-identical — the
  bridge copies were stale (dashboard 0321 / bridge 1785, literal
  em-dashes vs the canonical `\u2014` escapes) and are now synced.
- NOT verified here (needs the live slicer on 3d1PC after deploy):
  the actual Bambu Studio CLI slice of the v4 file on the P2S — the
  re-slice test after deploy, with v4 in the library, is the live
  proof.

## Rebase note — read before deploying

This build was made on a fresh copy of the 1787 tree, so **1788
contains all of 1787 (and therefore all of 1786)**. Deploying 1788
also deploys 1787 — the 1787 deploy, if it happens first, becomes a
no-op for content; if 1787 deploys after 1788, it would REGRESS the
two-filament fix. Deploy 1788 once and retire 1787. The live
`src/C3DBridge` tree has been synced forward to this 1788 tree
(excluding bin/obj).

## Deploy steps (when approved — NOT done here)

Back up bridge.log + failed-slices first (deploy truncates them);
download the zip from Drive "source code 3d" in Edge on 3d1PC and
verify size + SHA-256 on the PC; stop via schtasks /End, confirm
ZERO C3DBridge processes, install in-process with -InstallDir
'D:\C3D-Tools\Bridge' -SourceDir
'D:\C3D-Tools\Bridge-Update\2026.1203.1788-two-filament-slice';
restart only via schtasks /End + /Run as Admin; verify the log line
"[machine-config] This bridge is
2026.1203.1788-two-filament-slice" and the self-test. Replace v3
with v4 in the dashboard library (lib_1796275211_8921) first, then
re-slice the Book of Mormon case on the P2S as the live proof.

## Staging

- Source zip uploaded to Drive folder "source code 3d"; dashboard
  build README top entry added (local + Drive copy). STAGED, not
  deployed.
