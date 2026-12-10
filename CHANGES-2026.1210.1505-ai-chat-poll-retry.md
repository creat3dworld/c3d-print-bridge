# Bridge 2026.1210.1505-ai-chat-poll-retry — AI chat poller recovers after a 404

Live failure, Dec 10, 2026: the 13:57 dashboard redeploy 404'd the
ai-chat route once, the poller's `_endpointMissing` latch set, and
the poller never polled again — the 1:57 PM and 2:23 PM turns were
never fetched. A bridge restart was the only thing that cleared it.

## What changed

- `AiChatPoller.cs` — the 404 latch is gone. The poller had two
  fields, `_endpointMissingLogged` and `_endpointMissing`; the
  second one made the first 404 ("not installed") stop polling
  until restart, forever. That field, its early return, and its
  assignment are deleted. Only `_endpointMissingLogged` remains:
  a 404 logs once and polling continues every tick, exactly like
  the sibling pollers (OcrPoller, LithophanePoller,
  ThermalPrintPoller, BlenderPoller), which never had the killing
  bool. The stale comment claiming this matched "the bed-snapshot
  missing-route rule" is corrected — that rule's latch expires
  after 10 minutes (Worker.cs), so it never was the same rule.
- `AiChatPoller.cs` — visible recovery: when a poll succeeds
  (non-null requests) after `_endpointMissingLogged` was set, the
  poller logs `[ai-chat] Poll resumed: dashboard AI chat
  endpoints are available again.` and resets the flag, so a
  future outage logs once again.
- `Program.cs` — version bumped to
  `2026.1210.1505-ai-chat-poll-retry`.

## What did NOT change

One turn at a time, the `_runningTask` gate, the report logic, and
the error mapping are all untouched. Normal polling, printing,
slicing, and the existing pollers are untouched — the poller only
keeps polling on the existing job-poll tick instead of dying on
the first transient 404.

## Verification (this VM)

- `dotnet build -c Release`: 0 errors; 5 pre-existing warnings
  only (SSH.NET NU1903 x2, FarmPoller CS8602) — none in the
  changed files.
- New focused harness `harness/ai-chat-poll-retry-harness/` drives
  the REAL built AiChatPoller against a stub dashboard on
  loopback: poll 1 gets 404 "not installed", poll 2 gets 200 with
  a pending turn, poll 3 gets 200 again. 10/10 checks pass: poll 2
  still called the dashboard after the 404, the turn was fetched
  and processed (ai-chat-report POST received — `ollama_down`,
  as expected with no Ollama in this VM), poll 3 still called the
  dashboard, the 404 logged exactly once, and the "Poll resumed"
  line was logged on the first successful poll.
- `grep` confirms no `_endpointMissing` (killing bool) reference
  remains anywhere in the repo source.

## Live test (deferred to after this build lands via Get updates)

No Ollama runs in this VM and the printers are unreachable from
it, so no live turn was possible here. After the update lands on
3d1PC: ask a turn from the AI Chat tab, then redeploy the
dashboard (or otherwise 404 the route once) and ask a second
turn — the second turn must still arrive and be answered without
a bridge restart, and the bridge log must show the "Poll resumed"
line.
