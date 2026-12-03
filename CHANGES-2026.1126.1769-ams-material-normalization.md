# CHANGES — Bridge 2026.1126.1769-ams-material-normalization

## What changed

AMS material comparison now normalizes variant suffixes the same way
the dashboard does (0285, `C3D_Farm::ams_material_base()`), so the
bridge and the dashboard can no longer disagree about a material
and the AMS gate stops flapping end-to-end.

- New shared helper in `Safety.cs` (the existing home of the
  material/color comparisons):
  - `Safety.AmsMaterialBase(string?)` — mirrors the dashboard rule
    exactly: trim; first whitespace-separated token, lowercased;
    known base → canonical name (PLA, PETG, ABS, ASA, TPU, PC, PA,
    Nylon, HIPS, PVA, PVB, PP, PET); otherwise the trimmed original
    unchanged — unknown materials are never guessed. "PLA SnapSpeed"
    / "PLA Matte" → "PLA", "PETG HF" → "PETG", "ASA Aero" → "ASA",
    "TPU 95A" → "TPU"; "PLA-CF" stays "PLA-CF" (distinct from PLA).
  - `Safety.MaterialsMatch(string?, string?)` — true when the two
    bases compare equal case-insensitively.
- The helper is now the one comparison at all six material gates:
  `FarmPoller.EvaluateAmsMatch` (the safety-report verdict — the
  un-confirming site), the aggregate start-time check, the per-slot
  gate, `Safety.InterlockRefusal` (Worker start interlock), and
  `PreSendVerifier`'s aux-feed and tray checks. Color matching is
  unchanged (exact by name).
- Version bump in `Program.cs` only.

Changed source files vs the 1768 baseline, exactly:
FarmPoller.cs, PreSendVerifier.cs, Program.cs, Safety.cs.
New harness `harness/ams-material-harness/` (38 checks). Version
pins in the wake-recovery, ftps-retry, plate, and printer-controls
harnesses updated to 1769 per convention (header comments keep
their origin build).

## Why

Dashboard 0285 confirmed the U1 white job (slots report
"PLA SnapSpeed", job asks "PLA") but the bridge still compared
with plain equality and reported ams_match=false — un-confirming
a job the dashboard just confirmed, and holding it again at its
own start-time gates. Fixing only EvaluateAmsMatch would have
left the same flap in the aggregate start check, the per-slot
gate, the Worker interlock, and the pre-send tray check (which
runs inside the farm start flow), so all six use the one helper.

## Verification (all on this VM, no printer, no network)

- `dotnet build` (via ~/.dotnet/dotnet 8.0.428): **0 warnings,
  0 errors** (one CS8600 on the first build — the `(char[])null`
  cast in AmsMaterialBase — fixed with a `(char[]?)null` cast
  and rebuilt clean).
- New harness `harness/ams-material-harness/`: run against the
  1768 DLL FIRST — **9 passed, 29 failed**, reproducing the bug
  (slot "PLA SnapSpeed" vs job "PLA" returns false; the helper
  methods are absent). Against the 1769 DLL — **38/38**: "PLA
  SnapSpeed" vs "PLA" MATCH; "PETG HF" vs "PETG" MATCH; "PLA-CF"
  vs "PLA" must NOT match; a real material mismatch still
  refuses; unknown materials unchanged; empty/blank handling;
  version pinned.
- Regressions vs the 1769 DLL: wake-recovery **41/41**,
  ftps-retry **17/17**, slice-quantity **79/79**, plate
  **147/148** (H15c pre-existing, unchanged since 1767),
  printer-controls **194/194**, mqtt-recovery **98/98**.
- Contract check vs dashboard 0285: **30/30 PASS**.
- Duplicate scan clean (one definition each of AmsMaterialBase
  and MaterialsMatch); no TODOs added. Baseline verified first:
  src/ matched the shipped 1768 zip exactly (diff exit 0)
  before any change.

## Ship

- Zip: `C3DBridge-2026.1126.1769-ams-material-normalization-source.zip`
  (645,720 B, SHA-256
  `939970a43529c8d0632729d454139eb1e08a245f647a36805d6c9d69ef8c0b0e`,
  MD5 `68c1277df10f0034a0da73bdc5f19bff`; top folder +
  src/C3DBridge + CONTRACT.md, 57 files, no .ps1, no bin/obj;
  extracted copy diffs byte-identical).
- Drive "source code 3d": file ID `1_P2yQ76sRHNy2Cyll76rGCK0fNh24fyu`
  — verified size 645720 + MD5 `68c1277df10f0034a0da73bdc5f19bff`
  exact match.
- README updated with the 1769 entry at the top and uploaded
  (Drive file `1uf7w5dsxGXnn0dB5Wmg1hodSZiXw84HZ`; size 248587 +
  MD5 `2b16dd2f00a2933106b2c00d265f0802` exact match).
- NOT deployed. Deploy order: 1766 → 1767 → 1768 → 1769.
  Live proof still owed after deploy: the U1 white job (slots
  "PLA SnapSpeed", job "PLA") should confirm AMS and dispatch;
  a "PLA-CF" tray against a "PLA" job must still hold.
