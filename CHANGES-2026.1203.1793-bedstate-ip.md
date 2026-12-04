# 2026.1203.1793-bedstate-ip — Changes (bridge)

**Base:** the live 1792-auto-remap tree (commit e88910c).
**Scope: two fixes** from the Dec 3 dashboard regression
evaluation (Marlena, Dec 3, 2026 — "Ye build the fix's"):
(1) restore bed-clean state across restarts, (2) the P2S
self-test probes the dashboard-recorded IP when the printer
has moved. **Bridge-only — no dashboard change, no wire
change, no renamed wire names.** **Stage only — do NOT
install on the PC while a print is running.** The bridge
grabs this version via its auto-updater / Get updates when
the printers are idle.

## The two problems (Dec 3 regression evaluation)

1. **The X2D "Awaiting bed clear" flag stuck for two days.**
   The bridge's bed-clean state is purely in-memory
   (`BambuAdapter._bedCleanState` starts `"unknown"`).
   The X2D finished CW-ECHO-SPOT-MOUNT on Dec 1, 23:33;
   the bridge then restarted several times on Dec 3 (1787,
   1789, 1790, 1791 deploys + the WiFi outage) and each
   restart reset the X2D's bed state to `"unknown"`.
   `MarkPrintFinished()` is never called for that finish
   again, the re-check never engages, and the 30-minute
   auto-release bound can never fire — `BedClearRecheck.
   DismissalFor()` says an undated hold "is never released
   by time alone."
2. **The P2S self-test failed 93 times on a stale IP.**
   `printer_reachable on '10.0.0.125' — TCP connect to
   10.0.0.127:8883 failed`, even though the P2S showed IDLE
   with a fresh camera snapshot. The P2S moved by DHCP
   (stored 10.0.0.127, last seen 10.0.0.125) and the check
   probed a stale address.

## What changed

### 1. Bed-clean state survives a restart — new `BedCleanStateStore.cs` + `BedCleanRestore.cs`, `BambuAdapter.RestoreBedCleanState`, `FarmPoller` wiring

- **Persisted store (`BedCleanStateStore.cs`, pure I/O).**
  The outstanding hold (`awaiting_confirm` + the finish
  time it is measured from) is written to
  `bed-clean-state.json` beside `bridge-config.json`
  (write-then-move, so a crash mid-write never leaves a
  half-written file). Only `awaiting_confirm` with a real
  finish time is ever stored. A `confirmed` bed writes
  nothing (the dashboard already holds the pass; the next
  finish re-marks `awaiting_confirm`). `"unknown"` is the
  absence of a record. Load is tolerant: a missing file,
  corrupt JSON, wrong version, or a record with no usable
  time all read as empty — never throws, never invents a
  hold. Save is best-effort: a failure is logged, never
  fatal.
- **Adapter restore (`BambuAdapter.RestoreBedCleanState`).**
  Accepts only `awaiting_confirm` with a real finish time;
  anything else (including a `MinValue` time) leaves the
  state untouched. A hold already awaiting keeps its
  ORIGINAL finish time, so a re-restore can never push the
  30-minute bound later. `"confirmed"` is never restored.
- **Poll wiring (`FarmPoller.RestoreBedCleanStates` /
  `PersistBedCleanStates`, called in `PollAsync`).**
  Restore runs after the monitor and before the cadence,
  so a restored hold is re-checked on the same tick;
  persist runs last, after every state change that tick
  (monitor finishes, re-check dismissals, the `bed_clean`
  control), and writes only when the holds changed, so a
  steady state costs no disk write per poll.
  - **(a) The store first** — the true finish time the
    bridge itself observed before the restart. The
    re-check clock is seeded from the restored finish, so
    the post-finish trigger is due at once for an old
    finish: the stuck X2D flag clears on the first
    re-check after the 1793 bridge starts.
  - **(b) The live signature** (`BedCleanRestore.
    ShouldRestore`, pure decision) — for finishes that
    predate the store (e.g. the X2D's Dec 1 finish):
    the printer is live, its own native word is FINISH or
    FAILED, and a queued/pending job is waiting for it.
    The finish time is NOT on the wire (farm/jobs never
    serves done jobs or a `finished` field — a
    dashboard-side gap, a dashboard change would be
    needed to serve it), so the 30-minute bound is
    measured from the moment the hold is re-established
    (conservative: the true finish predates it, so the
    bound fires later than it would with the true time,
    never earlier) and logged plainly. The re-check still
    needs a real signal (`print_started` or the elapsed
    bound on a LIVE read) to dismiss it.
- **The confirm flow is unchanged.** Confirm-only +
  30-minute auto-release stays; nothing auto-clears a bed
  without the re-check actually running. One honest
  caveat, documented in `BedCleanRestore.cs` and the SPEC:
  a bed the operator already confirmed clear before the
  restart also still reads FINISH until a new print
  starts, so it matches the signature too and is re-held
  for at most 30 minutes (the bound), with the manual
  `bed_clean` confirm still available as the instant
  escape. That window is narrow (the confirm usually
  starts the waiting job at once), and the cost of NOT
  restoring is the current bug: a genuinely uncleared bed
  stuck forever.

### 2. Self-test probes the dashboard-recorded IP — `PrinterAddressFallback.AttemptAddresses` + `SelfTest.ResolveRecordedIp` + `Worker` wiring

- **Attempt order is now live, recorded, primary, second.**
  `AttemptAddresses` takes an optional `recordedHost`:
  the dashboard-recorded address (machine-config
  `printer_ip`, serial-matched — the live-resolved address
  the dashboard last saw the printer on). It is tried
  after the live host (live proof outranks a recorded
  address) and before the configured primary (the recorded
  address is the live-resolved one; the primary may be
  stale). A recorded address already covered by the live
  host, the primary, or the second adds no extra attempt;
  a host is still tried at most once. The new attempt is
  marked `IsRecorded` so the detail line says what
  actually happened ("reached via dashboard-recorded
  address ..."). The check's `printer_ip` stays the
  primary (contract field).
- **Resolution (`SelfTest.ResolveRecordedIp`, pure).**
  Looks up the adapter's serial key in
  `MachineConfigSync.RecordedPrinters` (keyed by the
  dashboard printer's serial, case-insensitive). Returns
  null when there is no recorded map, no serial, no
  matching serial, or no recorded IP — the check then
  probes the live + primary + second addresses only.
- **Wiring (`Worker.cs`, all three self-test call sites).**
  `RunAsync` takes an optional `recordedBySerial` and the
  Worker passes `_machineConfigSync.RecordedPrinters`.
  `RecordedPrinters` is populated by
  `FetchAndApplyAsync`, which runs before the self-test at
  every call site (config change, ownership refresh,
  heartbeat re-establish). The dashboard's address display
  is untouched (0327's "a stale report never moves the
  card's address" is display-only and stays).
- **Other `AttemptAddresses` callers are unchanged.**
  `BambuAdapter` and `SnapmakerAdapter` still call the
  4-argument form (live + primary + second) — the new
  parameter is defaulted, and only the self-test uses the
  recorded address.

## What did NOT change

- No wire field added, removed, or renamed. No dashboard
  change. The multi-tray dispatch (1790), explicit
  `ams_slots`, and auto-remap (1792) behavior are intact
  (auto-remap harness still 45/45).
- The bed-clean confirm flow, the re-check cadence (5 /
  60 / 15), the 30-minute bound, and the no-snapshot rule
  are all unchanged. `BedClearRecheck.cs` is untouched.
- The dashboard dedup-plate fix and the AutoPrint status
  display restore from the same evaluation are dashboard
  builds — NOT in this build.

## Verification

- `dotnet build -c Release` (live src + staged 1793 tree):
  **0 errors, 0 warnings.**
- Bed-clear harness (updated, +31 new cases): **92/92**
  (was 61/61 in 1787) — store round-trip + refusals,
  adapter restore rules, the restore decision table, the
  30-minute bound for a restored hold (old finish fires
  at once; measured-from-now fires at exactly 30:00, not
  29:59), the recorded-address attempt order, the serial
  resolution, and the new wiring pins. Two harness-caught
  issues fixed before shipping: a recorded address equal
  to the second address was dropped from BOTH lists (that
  host was never tried); one inverted assertion (lowercase
  `finish` restores — the implementation was right, the
  test was wrong).
- Plate harness: **164/164.** Updater harness: **38/38.**
  Auto-remap harness: **45/45.**
- Contract check vs dashboard 0328 (live bridge tree):
  **32/32 PASS.**
- Duplicate-definition scan: each new method/class defined
  exactly once. Placeholder scan: clean (hits are
  pre-existing comments).

## Deploy

**Stage only — do NOT install while a print is running.**
Deploy via the bridge's own Get updates when the printers
are idle (auto-update is ON by default; the updater
installs in place from the running bridge's own folder).
After the deploy, the stuck X2D flag should clear on the
first re-check (the store is empty on first start, so the
live-signature restore re-establishes the hold from the
X2D's FINISH word + the waiting job, and the 30-minute
bound fires 30 minutes later — or the operator confirms
bed clear at once). The P2S self-test should pass via the
recorded address (10.0.0.125) instead of failing on the
stale 10.0.0.127.
