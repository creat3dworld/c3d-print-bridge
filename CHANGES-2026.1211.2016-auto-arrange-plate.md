# 2026.1211.2016-auto-arrange-plate

## Why objects centred at 0,0 never arranged themselves

The slicer CLIs do not auto-arrange a placed project. A
quantity-1 / plate-as-is 3MF was handed to Bambu Studio /
OrcaSlicer untouched (`--slice N`), and the CLI respects the
build-item transforms exactly as stored — a bare/downloaded
model centred on the origin (bounds -20..20 x -20..20) stays
half off the bed and the plate reads empty
(`slice_empty_plate`, 12x in the Dec 11 debug report).
Arrange only ever ran on the multi-copy path, where
`--load-assemble-list` carries `need_arrange: true` for N
copies of an extracted STL; quantity 1 never took that path.
The placed-bounds pre-check then refused the job and told a
human to move the object in Bambu Studio.

## Fix (software does it, automatically)

- New `AutoArrange.cs`, hooked in `SliceEngine.Start` so both
  front-ends (dashboard slice poller + local slice service)
  get it, for every single-plate slice (multi-copy already
  arranges via the assemble list):
  - 3MF off-plate but bed-sized: job-local copy with the
    selected plate's build-item transforms translated so the
    plate union is centred on the bed (centred in the
    aux-reachable area when `arrange_min_x_mm` gates it).
    Filaments, plate settings and relative layout untouched;
    original library file never modified.
    `Metadata/plate_N.json` bboxes shift with it.
  - STL (library STL or Snapmaker 3MF->STL conversion of a
    centred model): vertex bounds translated to bed centre,
    below-bed Z lifted onto the plate.
  - Already inside: input unchanged. Larger than the bed:
    unchanged (arrange cannot shrink; too-big refusal stands).
  - Arranged copy re-inspected and only used when its bounds
    verify inside; otherwise original input, slicer arbiter.
- `SlicePoller` placed-bounds pre-check: `slice_empty_plate`
  (off-plate, bed-sized) no longer refuses — it logs and the
  engine auto-arranges. `slice_plate_too_big` still refuses.
- Empty-plate wording no longer tells a human to move the
  model in Bambu Studio.

## Verification

- dotnet build Release: 0 errors.
- `harness/auto-arrange-harness`: 12/12 — centred 3MF
  -20..20 -> 108..148 both axes, original untouched, inside
  untouched, oversize untouched, plate JSON shifted, aux
  gate honoured, centred/below-bed STL centred + lifted.
- Not live-tested. Deploy: bridge Stable upload
  2026.1211.2016-auto-arrange-plate -> Update Bridge now ->
  re-queue a centred model, verify log line
  "auto-arranged onto plate" and slice completes.
