# 2026.1211.2227-tick-isolation — Perfect Bridge Phase 2
On 2026.1211.2208-supervisor-core. Roadmap: ROADMAP-PERFECT-BRIDGE.md

## Why
Heartbeat stuck after 1 tick: heartbeat lived inside the tick;
one success set _heartbeatPostPending, which only cleared late
in the tick — any wedged section froze every later heartbeat.
Every other tick await was likewise unbounded (status overlays,
dashboard reports, discovery, config, job poll, pollers, farm,
camera): one stuck dependency froze the whole loop.

## What
- Heartbeat on its OWN loop task: first send immediate, then
  every heartbeat interval, bounded 10s cancel / 12s abandon.
  Post-steps (self-test/config) stay in the tick; a stuck
  post-step can no longer block heartbeats.
- New `Sections` in Supervisor.cs: every tick section runs
  single-flight under a cancel+abandon budget. Abandoned work
  keeps its gate until it truly finishes — next tick skips that
  one section (no duplicate dispatch) while all others proceed.
  Fire-and-forget replaced with detached bounded single-flight.
- Budgets: printer queries 8/10s, dashboard 10-15/12-18s,
  discovery/config/pollers/camera/monitor 20-30/25-35s,
  self-test 60/70s, config apply 90/100s, dispatch (ExecuteReady
  + FarmPoller share ONE gate, never overlap a send) 120/135s.
  Composite methods inherit the section token, so inner calls
  are cancelled/abandoned with their section.
- Health file: `sections[]` (name/running/since/last duration/
  runs/timeouts/skipped/last error), local-only, no wire change.

## Verified
- dotnet Release 0 errors. Contract 50/50 explicit paths.
- Harness 8/8: wedged section abandoned fast, duplicate skipped
  gate-held, other section unaffected, snapshot metrics, gate
  releases on completion, cancel-timeout re-runs, exception
  fallback, detached single-flight.
- Not live-tested. Deploy: dashboard label package + bridge
  Stable 2026.1211.2227-main -> Update Bridge now; verify
  heartbeat advances every interval even with a section wedged,
  tick_count advances, health sections[], Revolution dispatch.
