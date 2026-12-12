# 2026.1211.2208-supervisor-core — Perfect Bridge Phase 1
On 2026.1211.2205-poll-hard-timeout-heartbeat-first. Roadmap: ROADMAP-PERFECT-BRIDGE.md

## Why
Dec 11, 2026: every outage was one stuck dependency freezing everything
(Moonraker wedge = no heartbeat ~45 min; FTPS slot burned; updater hung).
Phase 1 = supervisor core: nothing unbounded, nothing hammered, isolation.

## What
- New `Supervisor.cs`: `Bounded.RunAsync` (cancel + abandon hard caps,
  abandoned faults observed, never throws for work failure) and
  `CircuitBreaker` (3 consecutive failures → open 60s doubling to 120s
  cap → one half-open probe → close on success), registry + snapshot.
- Printer polls run through per-printer breakers: wedged printer backed
  off and reported offline with reason + probe countdown instead of
  eating a 10s timeout every tick; other printers/heartbeat unaffected.
  A returned status (even offline-by-report) closes the circuit; only
  timeouts/exceptions count.
- Startup bounded: camera discovery 20s/25s, access-code sync 30s/35s —
  neither can delay the loop.
- Health file: `circuits[]` (key/state/failures/open_until/last_error),
  local-only, no contract change.

## Verified
- dotnet Release 0 errors. Contract 50/50 explicit paths.
- Harness 13/13: breaker open/half-open/single-probe/reopen/close,
  wedged work abandoned fast, fast work passes, exceptions captured.
- Not live-tested. Deploy: dashboard label package + bridge Stable
  2026.1211.2208-main → Update Bridge now; verify heartbeat, log
  `[supervisor]` transitions, health circuits, Revolution dispatch.
