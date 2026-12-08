# Bridge 2026.1207.2213-per-printer-command-queue

Marlena's rule (Dec 7, 2026, 22:02 EST): the system must queue requests
that have to wait for each other, never silently drop one.

## The incident

Marlena tapped "End AMS heater" on BOTH printers (P2S + X2D) at the same
time from the dashboard, ~20:10 EST Dec 7, 2026. The bridge log shows
exactly ONE stop (P2S, 20:10:05). The X2D tap vanished upstream — the
bridge never saw it (X2D has ZERO dry/heater/AMS lines in the whole
log). The bridge is NOT the drop for this incident: `PollFarmControlsAsync`
returns all pending controls and `PollControlsAsync` iterated them and
reported every outcome, refusals included. The drop was dashboard-side
(the dashboard never stored the X2D intent), fixed by a separate
dashboard change. What the bridge still owed: within one poll tick,
commands ran SEQUENTIALLY in a single foreach, so a slow command to one
printer delayed a command to a different printer in the same tick.

## The fix (FarmPoller.cs only, no wire change)

- `PollControlsAsync` now groups the tick's controls by their RESOLVED
  printer — serial first, then name, then IP, the same identity order
  `ResolveControlAdapter` uses — and runs ONE task per printer group,
  awaiting all groups (`Task.WhenAll`). Same-printer commands still
  serialize IN ORDER inside their group; different-printer commands
  proceed in parallel and are never blocked by each other.
- The per-control body moved verbatim into `ExecuteControlAsync`
  (each branch now `return`s instead of `continue`ing the old loop).
  Every branch keeps its logging, its live-state gates, its refusal
  paths, and its per-command `ReportControlAsync` with ok/detail.
- Machine-level commands (`install_slicers`, `scan_now`) keep their
  existing handling: background tasks, before adapter resolution.
- Controls naming no printer this bridge serves are still logged AND
  reported as failed inline (no printer I/O, so nothing waits on them).
- New belt-and-braces in `ExecuteControlGroupAsync`: a control that
  throws unexpectedly (the Exec helpers return (ok, reason) tuples and
  are not expected to throw) is logged AND reported as failed with the
  reason, and the group's remaining controls still run. A failure is
  never silent and never stops the queue behind it. Cancellation still
  propagates.
- `_lightStates` changed from `Dictionary` to `ConcurrentDictionary`:
  the lights / lights_off branches write it, and printer groups now run
  in parallel. (ErrorReporter already locks; `Program.Log` already
  locks; `DashboardClient` is HttpClient-based and thread-safe.)
- No wire change: same `farm/controls` record shape (CONTRACT.md §F.1),
  same control-report. CONTRACT.json untouched.

## Immediate status refresh after a control? Considered, NOT built

After a successful control (e.g. an AMS heater stop), the dashboard
board still showed the old state until the next status cycle. The
bridge already sends the outcome immediately: the control-report goes
out synchronously in the same branch. Fresh printer state (including
dry_state) reaches the dashboard on the next status refresh — statuses
are re-fetched every `StatusIntervalSeconds` (default 30 s) via a fresh
pushall fetch per printer, and pushed every ~5 s Worker tick — so at
most ~30 s after a control completes, typically sooner. The stale board
in the incident was the dashboard not applying the confirmed
control-report to its stored drying state (fixed dashboard-side), not a
bridge reporting lag. A FarmPoller-driven immediate push would duplicate
the Worker's status-enrichment pipeline (light-state overlay, toolhead
corrections, nozzle/firmware enrichment) and risk an unenriched partial
push overwriting stored status. No speculative refresh built.

## Verification

- New harness `harness/per-printer-command-queue-harness/`: drives the
  real `FarmPoller.PollControlsAsync` against a stub dashboard and two
  stub Moonraker printers. 24 checks, all passing:
  - two simultaneous `lights` to different printers: both executed,
    both reported ok, report POSTs overlap in flight (max concurrent 2);
  - two commands to the same printer: order kept (WHITE=1 before
    WHITE=0), reports never overlap (max concurrent 1);
  - mixed identity (serial + name) to one printer: one group, order
    kept, never overlapping;
  - failing commands (`ams_dry_stop` on a non-Bambu adapter, `lights`
    for an unknown printer): both logged AND reported ok=false with
    the reason;
  - `scan_now` in the same tick as two lights: neither light delayed.
- Regressions (all run against the final build):
  - printer-controls 247/249 — the 2 failures are PRE-EXISTING, proven
    by running the same harness against the pre-change tree (identical
    2 failures): the harness's version pin still expects
    2026.1206.2252-fan-active-toolhead, and its capabilities check still
    expects 27 entries while BridgeCapabilities has grown to 42
    (scan_now, firmware_push, V2a/V2b entries). Neither is touched by
    this change (DashboardClient.cs unchanged).
  - slice-quantity 136/136, mqtt-recovery 98/98.
  - slice-service 135/136 — the 1 failure ("the engine gate is one
    slice at a time") is PRE-EXISTING, proven the same way (identical
    failure on the pre-change tree). The slice engine is untouched by
    this change.
- Contract check (`check-contract.py` against the staged 1946 dashboard
  tree): 48/48 PASS — bridge and dashboard agree with CONTRACT.json.
