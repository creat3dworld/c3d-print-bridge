# Bridge 2026.1210.1225-ai-chat-relay — Shop AI chat relay (bridge side)

Marlena, Dec 10, 2026: the AI Chat tab talked to the shop PC through a
Cloudflare tunnel that was never set up — and her Dec 8, 2026 standing
rule forbids third-party solutions, so the tunnel transport is retired.
The chat now rides the existing dashboard↔bridge channel: the dashboard
queues a turn, the bridge polls it, asks local Ollama on the PC, and
reports the reply back. No tunnel, no external service, no new inbound
connection to the PC. Contract §Z (CONTRACT.md, dashboard-owned);
dashboard side is built in parallel to the same section.

## What changed

- `OllamaClient.cs` (new) — the single place that talks to Ollama,
  localhost-only (`http://127.0.0.1:11434`, never any other host).
  `GetPresenceAsync()` reads `GET /api/tags` (5 s timeout, cached
  ~60 s) for the §Z.4 presence; `ChatAsync()` posts one turn to
  `POST /api/chat` with `{ model, messages, stream: false,
  think: false, options: { temperature: 0.7, num_ctx: 8192,
  num_predict: 1024 }, keep_alive: '5m' }` and a 300 s timeout, and
  returns `message.content` verbatim. Failure mapping is exactly
  §Z.2: unreachable Ollama → `ollama_down`, Ollama HTTP 404 →
  `model_missing`, no answer in 300 s → `timeout`, anything else →
  `bridge_error`. A timeout is distinguished from a cancelled caller
  token by elapsed time; only a caller cancellation rethrows (bridge
  shutting down). No exception from this class escapes into the
  Worker loop.
- `AiChatPoller.cs` (new) — copies the `OcrPoller` structure: polls
  `GET /wp-json/c3d-shipping/v1/bridge/ai-chat-requests` on the
  job-poll tick, one turn at a time, in the background, so a slow
  model never blocks status polls, heartbeats, or the job-poll tick
  itself. Never starts a print, never touches a printer. A 404 means
  the dashboard routes are not installed yet — logged once, polling
  stops until restart. If the tags check already says Ollama is down,
  the turn reports `ollama_down` at once instead of waiting. Reply
  text and request messages are never written to the bridge log (a
  shop AI answer can carry order / customer detail); only the request
  id, the outcome, and the error code are logged. A request reported
  once in this run is never reported again.
- `DashboardClient.cs` — `GetAiChatRequestsAsync()` /
  `ReportAiChatAsync()` follow the `GetAccessCodeVerifyRequestsAsync`
  / `ReportAccessCodeVerifyAsync` shape exactly (Bearer <redacted> auth,
  authorization-gate handling, 404 / 401 wording). `PushStatusAsync`
  and `HeartbeatAsync` both carry `ollama_online` (bool) +
  `ollama_models` (string array, `[]` when Ollama is down) from the
  cached tags call — a down Ollama never blocks or fails a push.
- `SelfTest.cs` — new `ai_chat_relay` entry: a fresh (never cached)
  `GET /api/tags` proves the bridge can reach Ollama; `pass` names
  the installed models, `fail` when Ollama does not answer. It NEVER
  sends a chat turn. Ollama up with no models installed is a pass
  with the detail saying so (the relay path works; the tab simply
  has nothing to pick).
- `Worker.cs` — the poller hooks into the job-poll tick after
  `_ocrPoller`, same tick as the slice / Blender / lithophane /
  thermal pollers.
- `Models.cs` — `AiChatRequest` (`request_id`, `model`, `messages`)
  + `AiChatMessage` (`role`, `content`), same record style as
  `AccessCodeVerifyRequest`.
- `CONTRACT.md` (bridge copy) synced to match the dashboard
  canonical copy exactly (it gains §Z).

## What did NOT change

Normal polling, printing, slicing, and the existing pollers are
untouched — the poller only adds one more poll on the existing
job-poll tick, and the status / heartbeat payloads only gain two
fields the dashboard already lists in CONTRACT.json.

## Live test (deferred to after this build lands via Get updates)

No Ollama runs in this VM and the printers are unreachable from it,
so no live turn was possible here. After the update lands on 3d1PC:
1. `C3DBridge --self-test` (or the tray self-test) shows
   `ai_chat_relay: pass` naming the installed models.
2. The AI Chat tab's model picker lists exactly the models from the
   bridge's status push (default `qwen4` when present).
3. One turn asked from the tab returns the model's reply; stop
   Ollama on the PC and ask again — the tab reports the model
   isn't running (`ollama_down`) instead of hanging.
