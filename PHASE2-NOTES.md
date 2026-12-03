# Phase 2 — items 9/10/11 bridge changes (2026.1202.0319-watchtower-phase2)

Build: dashboard `2026.1202.0319-watchtower-phase2` + this bridge change.
Contract: `CONTRACT.json` / `CONTRACT.md` (both copies) updated first —
`model` on `POST bridge/status`, `filament_used_g_basis` +
`finished_unix` on `POST farm/job-report`. Contract check passes
32/32; harness `build/verify-0319-watchtower-phase2/harness-0319-bridge.php`
passes 92/92. The bridge was NOT built as part of this change.

## Files changed (bridge only)

- `Models.cs` — `PrinterStatus` gains `Model` (string,
  `JsonPropertyName("model")`) and `FilamentUsedMm` (double?,
  `JsonPropertyName("filament_used_mm")`, U1 only; never sent on the
  status projection).
- `Printers/BambuAdapter.cs` — new `internal static ModelFromSerial(string?)`:
  serial prefix `20P` → `X2D`, `22E` → `P2S`, anything else → `""`
  (unknown, never guessed). Set as `Model = ModelFromSerial(_cfg.Serial)`
  at both `PrinterStatus` construction sites (live + `Offline()`).
- `Printers/SnapmakerAdapter.cs` — `GetStatusAsync` now reads Moonraker
  `print_stats.filament_used` (mm, ≥ 0 only) into `FilamentUsedMm` on the
  live status. New `public static FilamentGramsFromMm(double mm, string?
  material)`: mm → grams using the 1.75 mm cross-section (2.40528 mm²)
  and the material density table mirroring the dashboard
  (PLA 1.24, PETG 1.27, ABS 1.04, ASA 1.07, TPU 1.21, TPE 1.12,
  PA/nylon 1.14, PC 1.20, PVA 1.19, HIPS 1.04, PET 1.38 g/cm³),
  rounded to 0.1 g; null on negative mm or unknown material.
- `DashboardClient.cs` — `PushStatusAsync` projection gains
  `model = p.Model` (after `serial`). `ReportFarmJobAsync` gains optional
  params `filamentUsedGBasis = null, finishedUnix = null`; the payload
  gains `filament_used_g_basis` + `finished_unix`. `finished_unix` is
  auto-stamped to send time when status is `finished`/`failed` and no
  explicit value was passed, else null.
- `FarmPoller.cs` — new `MeasuredGrams(PrinterStatus live, FarmJob job,
  bool printConfirmed)` helper: returns `(grams, "moonraker_mm")` only
  when the print confirmed started AND a live extruded reading exists
  AND the material density is known. Wired into the terminal sites:
  reconcile finished, reconcile failed, stop finished, monitor
  idle-finished, monitor error-failed. Deliberately NOT wired:
  bed-watch failed, lost-contact failed, no-start failed, upload/start
  failures — the print never started there, so grams stay null.
  Poll cadence untouched (single 2 s `Task.Delay` unchanged).

## What the bridge can and cannot determine

- `model`: YES, for Bambu only, from the factory serial prefix
  (`20P…` → X2D, `22E…` → P2S — the two verified fleet serials). MQTT
  carries no model field, discovery is a TCP port probe only, and the
  config `Type` is the dashboard's own manual record (echoing it would
  defeat the item). The U1 sends `""` — Moonraker reports no model
  string. A future Bambu model needs a prefix entry before the bridge
  names it.
- Actual grams used: U1 only, from Moonraker `print_stats.filament_used`
  (mm) converted with the material density. Bambu has NO trustworthy
  measured source (MQTT has no filament-used field; progress × file
  total is an estimate and is never sent as `filament_used_g`), so
  Bambu always sends null. Grams attach only when the print confirmed
  started — a never-started job never inherits the previous print's
  stale figure.
- `finished_unix`: the Unix time of the poll tick that observed the
  terminal state. It measures the bridge→dashboard ingest leg only;
  printer-finish → bridge-detection is bounded by poll cadence and is
  NOT in this number.

## What to verify on 3d1PC (after the bridge is built + deployed)

1. Status push for the P2S carries `model: "P2S"`; for the X2D,
   `model: "X2D"`. The dashboard printer card then shows the bridge
   model (Bambu P2S / Bambu X2D) instead of the manual record's type.
2. U1 live status carries `filament_used_mm` while printing (grows
   during the print; holds the finished total until the next print
   starts).
3. A real U1 finish sends `filament_used_g` (a number) with
   `filament_used_g_basis: "moonraker_mm"` and a `finished_unix`
   within seconds of the finish; the dashboard job record stores all
   three, and the completion history event carries them.
4. A real Bambu finish sends `filament_used_g: null` with a
   `finished_unix`; the dashboard stores null grams (basis empty) and
   both timestamps.
5. A failed print that never started sends null grams (no stale figure
   from the previous print).

## Deliberately NOT built here

- Auto-deduct from measured grams and warn-before-print (Phase 3
  gating). The dashboard's `auto_deduct_filament` still reads
  `file_total_g`; the measured grams only unlock that work later.
- No bed gate, no AI failure detection / auto-pause, no auto-buy /
  auto-print / re-print, no poll-cadence change, no watts/energy
  figures (all fleet printers already have predefined watts:
  P2S 200 W, X2D 250 W, U1 200 W — nothing missing).
