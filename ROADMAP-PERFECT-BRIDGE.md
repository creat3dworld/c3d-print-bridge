# Perfect Bridge Roadmap — C3D Print Bridge
Marlena, Dec 11, 2026: "Make the bridge perfect the best you can, show me your road map for it"

## The one-sentence goal
**Printers never sit idle because of software.** Every failure is detected in seconds,
contained to the one thing that failed, retried/recovered automatically, and reported
with evidence — a human is only ever asked for a genuinely physical act (load filament,
clear a bed, reseat a cover), named exactly.

## Why it isn't perfect yet (evidence, Dec 11, 2026)
Every outage tonight was the same shape — **one stuck dependency froze everything**:
- Moonraker (U1, 10.0.0.231:7125) accepted TCP, never answered → first tick never
  completed → no heartbeat for ~45 min, all 3 printers idle. Restarts didn't help.
- Curl FTPS (deterministically broken TLS) burned the Bambu's single FTPS slot →
  "421 too many connections" → Revolution ornament retry-looped, X2D idle.
- Updater re-downloaded ~439 MB slicers with unbounded steps + a modal dialog →
  update hung, bridge down.
- P2S clear-error sent 81× to a stale IP with no backoff/escalation.
- Christmas Tree jobs parked: PLA Green/Red loaded nowhere (physical — software's
  job is to say exactly that, instantly, and dispatch the second it's loaded).

Fixed already Dec 11: FTPS single-pool + drain + QUIT (2026.1211.2105-ftps-single-pool),
skip broken curl rung (2026.1211.2125-dispatch-unblock), bounded update + watchdog
rollback (2026.1211.2153-update-timeout-rollback), poll hard-cap + heartbeat-first
(2026.1211.2205-poll-hard-timeout-heartbeat-first), failure-recovery cycle
(2026.1211.2044-failure-recovery-cycle), auto-arrange always
(2026.1211.2016-auto-arrange-plate), U1 thumbnails (2026.1211.2017-u1-thumbnails).

## Design rules (non-negotiable, every phase)
1. **Nothing unbounded.** Every network call, process, file op, and tick section has
   a cancel time AND an abandon time. Abandoned work is observed, never leaked silently.
2. **Isolation.** One printer/section/dependency failing never blocks another.
   Heartbeat first, always.
3. **Circuit breakers.** A dependency that keeps failing is backed off (not hammered),
   probed half-open, and closed on first success. State visible in health + dashboard.
4. **Idempotent + persisted.** Job/dispatch state survives restart/reboot/power loss;
   retries never double-print, double-send, or double-buy. Exactly-once by job key.
5. **Evidence before claims.** Raw payloads captured before fixes; "printing" only
   when the printer says so; every auto-fix logs cause → action → verified result.
6. **No modal, no manual.** Headless-safe: never a dialog, never "click Start".
   Software dispatches; humans only do physical acts, named exactly.
7. **Dashboard owns names** (contract check gates every build); bridge compiles
   before push; updates via dashboard/GitHub only, health-gated with rollback.
8. **Suggest-only AI.** Qwen proposes fixes with evidence/checklist/verify; it
   executes nothing until proven (≥10 verdicts, ≥90%, Wilson ≥70%) — and even then
   approval-gated for anything irreversible.

## Phases

### Phase 1 — Supervisor core: never hang, never hammer  ← BUILDING NOW
- `Supervisor.cs`: bounded execution (cancel + abandon), per-dependency circuit
  breakers (3 failures → open 60s, doubling to cap, half-open probe, close on success).
- Printer polls through breakers: a wedged Moonraker/Bambu is skipped fast and
  reported offline-with-reason instead of eating 10s every tick and starving others.
- Startup bounded: camera discovery + access-code sync can no longer delay the loop.
- Health file carries circuit states so the watchdog/dashboard see *why*, not just *down*.
- Gate: kill/hang any one dependency → heartbeat + other printers unaffected, proven
  in harness + live.

### Phase 2 — Tick isolation + observability  ← CORE BUILT 2026.1211.2227-tick-isolation (heartbeat own loop, all tick sections single-flight bounded, health sections[]; structured-log/SLO/offline-queue remainder)
- Every tick section (status, farm, slice, thermal, AI, camera, discovery) runs
  under its own budget; a slow section is abandoned that tick, stamped stale in
  health, and the watchdog restarts only on true wedge shapes.
- Structured log (section, duration, outcome), per-section metrics, diagnostics
  bundle one-click; SLOs tracked: idle-printer-minutes, dispatch latency p95,
  recovery time. Debug pipeline auto-files + Qwen suggests from real evidence.
- Offline queue: dashboard down → work queues locally, replays exactly-once.

### Phase 3 — Transport perfection
- Bambu: MQTT push primary, poll fallback; FTPS single-pool (done) + congestion
  AIMD backoff; serial-verified IP identity (IP changes self-heal, stale-IP sends
  impossible); access-code lifecycle automatic.
- Moonraker/U1: websocket status, HTTP only for commands; thumbnail 32/48/300 (done).
- All transports: timeouts, breakers, raw-payload capture on first failure shape.

### Phase 4 — Job engine: dispatch → verify → recover, fully automatic
- Persisted job state machine; claim leases (multi-bridge safe); dispatch only to
  verified-ready printer (AMS colour/material live match, remap shade-insensitive,
  multi-AMS, aux-reach check, visual bed AI clear, support rules honoured).
- Colour failure checklist always: re-read AMS → remap → temp-shift to printer
  holding colour → reslice missing colour/type (compatible file first) → hold
  naming the exact missing filament. Any-colour per declared material only.
- Verify printing (state + progress movement + snapshot); failure-recovery cycle
  (done) with backoff, shift/reslice/remap, escalate physical-only; started-print
  failure AI (spaghetti/detach/blob) with auto-pause.
- Gate: order in → printing with zero human touches, or one exact physical ask.

### Phase 5 — Slicer perfection
- Always auto-arrange (done); preset/material validation before slice; plate cache;
  parallel slice workers with CPU/RAM caps; slice queue fairness (orders before
  backfill); thumbnails every slice; empty-plate/too-big auto-fix or exact reason.
- Gate: no slice job waits >5 min unclaimed; no empty plate reaches a printer.

### Phase 6 — Update/install perfection
- Built 2026.1212.0758-ab-update-supervisor (Dec 12, 2026, Marlena): read-only signed manifest pull, pinned supervisor, A/B slots + junction switch, health-gated activation + auto-rollback, write-only status. Delta updates not built. Live migration + first switch proof owed.
- A/B install slots, signed packages, health-gated activation (new version must
  heartbeat + tick within 2 min or auto-rollback), delta updates, no slicer
  downloads on update (done), installer never clears a working exe (build-first,
  swap-last), watchdog hung-update rollback (done).
- Gate: update during printing, update with dashboard down, kill mid-update — all
  end with a working bridge, no human, no lost jobs.

### Phase 7 — Self-healing playbooks + chaos proof
- Playbook per known failure shape (FTPS 421, Moonraker wedge, stale IP, AMS
  mismatch, bed occupied, key rejected, DB 503, slicer crash, PC reboot): detect →
  classify → fix → verify → learn (training pair for Qwen, suggest-only).
- Chaos suite run before every release: hang each dependency, drop network,
  change printer IP, swap AMS, fill disk, kill bridge mid-dispatch/mid-update.
  A release that fails chaos does not ship.
- Weekly Monday audit feeds new shapes into playbooks.

### Phase 8 — Fleet scale
- Multi-bridge: leader/claim leases so 3d1PC + 3d2PC + future PCs share slicing
  and dispatch without double-grabbing; per-bridge capability routing (GPU slicer
  first); cross-platform (Windows/Linux/Mac) from one codebase; printer-adapter
  SDK so new brands are a plugin, not surgery. Own tunnel/hub in dashboard —
  no third party in the path.

### Phase 9 — Security + trust
- DPAPI secrets, least-privilege scheduled task, signed updates, audit log,
  secret rotation without downtime, privacy: camera/AI local-only (Ollama
  localhost), memory files read-only suggest-only, buyer bridges never receive
  owner data. Retention/recovery rules honoured end to end.

## Order + why
1 → 2 → 4 → 3 → 5 → 6 → 7 → 8 → 9, except 6's health-gate rides with 2.
Supervisor first because tonight proved hangs, not features, idle the farm.
Job engine before transport polish because dispatch-to-printing is the money path.
Chaos gate (7) starts as a checklist in Phase 1 and becomes automated by Phase 6.

## Definition of perfect (acceptance)
- 30 days: zero idle-printer-minutes caused by software; every failure either
  auto-recovered or escalated as one exact physical act within 2 minutes.
- Any single dependency hung/killed: heartbeat + remaining printers unaffected.
- Update, reboot, dashboard outage, IP change: jobs resume, nothing double-prints.
- Marlena never has to ask "why is nothing printing?" — the dashboard already
  answered, with evidence, and the fix is already running.
