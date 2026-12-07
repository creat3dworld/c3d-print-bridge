# Bridge 2026.1206.2252-fan-active-toolhead

## What was wrong

Marlena (Dec 6, 2026, 22:48): the printer card shows Fan 0% even
while printing. The fan is the U1's part-cooling fan.

Cause: REPORTING, not a fan that isn't running. The U1 has FOUR
part-cooling fans (live Moonraker objects/list, captured Nov 23,
2026, `probe-evidence-u1-nozzle-2026-11-23/objects-list.json`):
`fan` (toolhead 0 / extruder) + `fan_generic e1_fan` / `e2_fan` /
`e3_fan` (toolheads 1–3). `SnapmakerAdapter.ParseMotion` read
`fan` whenever present and only fell back to a fan_generic when
`fan` was ABSENT. The U1 always has `fan`, so the fallback never
ran on the live printer: a print on T1–T3 reported T0's fan — 0
while T0 idles — and the card showed "Fan 0%" while the real
part fan ran. The 6-hangers print (Dec 6, 21:41–22:03) ran on T2
with its part fan going; the card stayed at Fan 0%.

Second fault in the same code: the old fallback took the FIRST
fan_generic in query order, which on the live U1 is `cavity_fan`
— a chamber fan, not a part fan.

## The fix

`ParseMotion` now reports the ACTIVE toolhead's part fan
(`fan` for extruder, `fan_generic e1_fan` / `e2_fan` / `e3_fan`
for extruder1–3). If that object is absent (or carries no
speed), it falls back to the first PART fan in toolhead order.
`cavity_fan` / `exhaust_fan` / `circulation_fan` are never part
fans and are never reported. A part fan that is genuinely off
(first layers) still reports 0 — 0 is a real value, not a
fallback trigger. Null = no part fan reported, never guessed.

No wire change: the same `fan_speed` field is sent, so no
contract change and no dashboard change is needed. The
dashboard already displays `fan_speed` as reported.

## Checks

- Bridge Release build: 0 errors.
- printer-controls harness: all checks pass, including the
  replay of the reported bug (active extruder2, fan 0,
  e2_fan 0.8 -> 80%) and the new fallback rules (cavity_fan
  skipped, non-part fan alone -> unknown, genuinely-off
  active fan still reports 0).
- Contract check: 33/33 vs the live dashboard tree
  (2026.1206.2228-live-feed-merge).

## Live verification (owed)

After the bridge updates to 2252 (Get updates on 3d1PC), start
a print on the U1 on a toolhead other than T0 and watch the
card: Fan should read the running part fan's percent (e.g.
~80–100% after the first layers), not 0%. A print on T0
should read T0's fan. First layers may still read 0% —
the slicer keeps the part fan off for layer 1–2 by design;
that 0% is genuine.
