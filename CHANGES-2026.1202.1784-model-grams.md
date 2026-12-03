# Bridge 2026.1202.1784-model-grams

Phase 2 bridge changes (with dashboard 2026.1202.0319-watchtower-phase2).

- `model` on `POST bridge/status`: Bambu printers report their model from the
  factory serial prefix (20P → X2D, 22E → P2S); anything else sends ""
  (unknown, never guessed). The U1 sends "" — Moonraker reports no model.
- Actual grams used on job completion (U1 only): Moonraker
  `print_stats.filament_used` (mm) converted to grams by 1.75 mm
  cross-section + material density; sent as `filament_used_g` with
  `filament_used_g_basis: "moonraker_mm"` and `finished_unix`. Bambu sends
  null grams (no trustworthy measured source) with `finished_unix`.
- Grams attach only when the print confirmed started — a never-started job
  never inherits the previous print's stale figure.
- Contract updated first (CONTRACT.json / CONTRACT.md, both copies
  byte-identical); contract check 32/32. No bed gate, no auto-deduct,
  no warn-before-print (Phase 3), no poll-cadence change.

Full detail: PHASE2-NOTES.md.
