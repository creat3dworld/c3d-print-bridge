# CHANGES — Bridge 2026.1126.1770-gate-toggles

## What changed

Per-gate debug toggles for the print farm (Marlena, Nov 26 2026 — she
needs to debug which gate is blocking a job). The dashboard (0287)
serves `gate_toggles` on GET farm/jobs; this bridge reads it and skips
the matching start-time check when a toggle is OFF, logging the exact
line `gate bypassed by dashboard toggle: <gate>` (once per job per
gate — see below). All four default ON: an absent `gate_toggles`
field, an absent key, or an explicit null all mean that gate ON.

- New model in `Models.cs`: `GateToggles` (keys `ams`, `slice`,
  `printer_live`, `wake`, each bool, default true). `FarmJob` gains
  `[JsonPropertyName("gate_toggles")] GateToggles?` plus a
  `[JsonIgnore] Gates` accessor that coalesces null to all-true —
  every gate site reads `job.Gates`, never the nullable property,
  so a missing field can never silently turn a gate off.
  `DashboardJob` gains a `[JsonIgnore] GateToggles` (all-true
  default): bridge/jobs serves no `gate_toggles`, so a Worker job
  always carries all gates ON in production — the farm path is
  where the toggles bite. No wire change on bridge/jobs (the
  contract checker confirms it).
- `ams` OFF skips, in `FarmPoller.cs`: the `ams_confirmed` flag
  gate (`StartGateHoldReason` is now gate-aware), the aggregate
  live-AMS check, the per-slot gate, the Bambu slot-unknown hold
  (tray stays null → the start carries a null tray, i.e. the
  printer's default tray), and the AMS safety report
  (`ReportAmsSafetyAsync` returns before evaluating). In
  `Safety.cs`, `InterlockRefusal` skips the AMS material/color
  refusals; in `PreSendVerifier.cs`, `Verify(..., enforceAms:
  false)` skips the aux-feed checks (2c) and the mapped-tray
  checks (4) while the plate-integrity checks (1, 2a, 2b, 3)
  still run — a bypassed tray is reported as "tray checks
  bypassed by dashboard toggle", never as verified.
- `slice` OFF skips the sliced-file gates (unsliced / not-gcode /
  sliced-for / file-tool — extracted into the testable helpers
  `SliceFileGateHoldReason` and `SliceToolGateHoldReason`) and the
  whole pre-send plate verification for Bambu jobs.
- `printer_live` OFF skips the live-idle start-time check: the job
  proceeds on the last-known status, or a synthesized idle status
  (no live data = no live contradiction for the AMS checks below)
  when the bridge has no status at all.
- `wake` OFF skips the wake attempt entirely (no light toggle, no
  bed jog, no latch clear) and the job holds with a "no wake
  attempted" reason — it never proceeds on a stale status it did
  not try to refresh. With `wake` ON, wake behaves exactly as in
  1768.
- Bypass logging: every gate site that skips because its toggle is
  OFF calls `FarmPoller.LogGateBypass`, which emits the exact
  contract line `gate bypassed by dashboard toggle: <gate>` once
  per job+gate per bridge run (the `_loggedGateBypass` set — the
  same once-per-job convention as `_loggedHold` /
  `_loggedDispatch`: the dispatch loop re-evaluates a queued job
  every poll, so logging every skip would spam one line per gate
  per poll for a held job). `InterlockRefusal` logs the same exact
  line directly (it runs at most once per start attempt, so no
  dedup set is needed there).
- `CONTRACT.md` (bridge copy, §A): `gate_toggles` row added.
- Version bump in `Program.cs` only.

Changed source files vs the 1769 baseline, exactly:
FarmPoller.cs, Models.cs, PreSendVerifier.cs, Program.cs,
Safety.cs; CONTRACT.md (doc row only). New harness
`harness/gate-toggles-harness/` (78 checks). Version pins in
the wake-recovery, ftps-retry, plate, printer-controls, and
ams-material harnesses updated to 1770 per convention (header
comments keep their origin build).

NEVER TOGGLED (deliberate): the no-file gate (a bypass cannot
conjure a file), the download/SHA-256 check, the G-code
readability parse, plate packaging, and the dashboard verdict
check in `InterlockRefusal` ("ready" — a job the dashboard did
not clear never starts). Unchanged from 1769/1768/1767: the AMS
material normalization (`Safety.AmsMaterialBase` /
`MaterialsMatch` — `EvaluateAmsMatch` still proves and
contradicts exactly as in 1769), the wake logic, and the FTPS
upload retry.

## Why

Marlena asked (Nov 26 19:16) for an on/off toggle per farm gate so
she can debug which gate is blocking a job, with the dashboard
owning the toggles (0287, Settings > Farm) and the bridge skipping
the corresponding start-time check when a toggle is OFF. The bed
gate is already gone (1766); auto-shift already has its own
toggle. The toggles are debug-only: the dashboard shows a
prominent warning when any gate is OFF, and every bypass is in
the bridge log.

## Verification (all on this VM, no printer, no network)

- Baseline verified first: src/ matched the shipped 1769 zip
  exactly (diff exit 0) before any change.
- `dotnet build` (via ~/.dotnet/dotnet 8.0.428): **0 warnings,
  0 errors**.
- New harness `harness/gate-toggles-harness/`: **78/78** —
  parsing/defaults (absent field, absent key, explicit null,
  empty object, all-off); `StartGateHoldReason` gate-aware;
  `EvaluateAmsMatch` unchanged; `InterlockRefusal` gate-aware
  (AMS refusal skipped + exact line; idle refusal skipped +
  exact line; verdict "held" still refused with all toggles
  OFF); slice helpers (unsliced / not-gcode / sliced-for /
  file-tool + unknown-side passes); `LogGateBypass` exact line
  + once-per-job+gate dedup; `PreSendVerifier` `enforceAms`
  (tray material/color, null tray, no live AMS, aux unfed,
  aux material — each refuses ON and passes OFF — while plain
  G-code still refuses plate-not-zip with enforceAms OFF);
  poller-level dispatch via reflection on a real FarmPoller
  (generic adapter, dead-URL dashboard): ams OFF reaches the
  no-file hold + line, missing field defaults ON (holds on
  "AMS is not confirmed"), printer_live OFF proceeds on a
  printing printer with no `[wake]` log, wake OFF holds on "no
  wake attempted" with no `[wake]` log, wake ON attempts the
  wake (bed-jog refusal), slice OFF reaches the download hold,
  slice ON holds on unsliced, safety report skipped when OFF
  and still evaluated when ON.
- Regressions vs the 1770 DLL: wake-recovery **41/41**,
  ftps-retry **17/17**, slice-quantity **79/79**, plate
  **147/148** (H15c pre-existing, unchanged since 1767),
  printer-controls **194/194**, mqtt-recovery **98/98**,
  ams-material **38/38**.
- Contract check vs dashboard 0287: **30/30 PASS**.
- Duplicate scan clean (one definition each of GateToggles,
  LogGateBypass, SliceFileGateHoldReason,
  SliceToolGateHoldReason); no TODOs added.

## Ship

- Zip: `C3DBridge-2026.1126.1770-gate-toggles-source.zip`
  (648,035 B, SHA-256
  `61adbd0dc011c3575a7303a1a60080f833b8e3c0893d4ee935118700db930465`,
  MD5 `ba7106441729999d6a6fc04cf18c806a`; top folder +
  src/C3DBridge + CONTRACT.md, 57 files, no .ps1, no bin/obj;
  extracted copy diffs byte-identical).
- NOT deployed. Do NOT upload to Drive, do NOT edit README.md —
  the coordinator does Drive + README after both builds.
