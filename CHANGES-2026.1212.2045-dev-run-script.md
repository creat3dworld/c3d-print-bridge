# 2026.1212.2045-dev-run-script (bridge)

Developer-mode Run Script, bridge half (CONTRACT.md §Z.6), reconciled with the dashboard half as one build. No deploy.

- New `DevRunScript.cs`: poller + runner + policy + audit.
  - Polls `GET bridge/dev-run-script/poll?machine_id=` ONLY after the dashboard
    reported `developer_mode = true` (heartbeat/status response or
    agent-commands envelope, ≤10 min old); envelope re-checked before claim.
    Poll answer is metadata only (`runs[]` with run_id/target_machine_id/
    script_language/script_sha256/timeout_seconds/destructive/
    destructive_reasons/approved/status/created_at/expires_at —
    dashboard-owned names, exact, no aliases).
  - Claims via `POST bridge/dev-run-script/claim {machine_id, run_id}` →
    `{developer_mode,authorization_status,machine_id,run:{...,script_text,
    script_sha256,approved,claim_token}}`; sha256 verified before run.
  - Runs one at a time (single-flight, background) through a one-time
    scheduled task (bridge user, Interactive, RunLevel Highest — Admin on
    3d1PC); generated wrapper verifies the elevated administrator token and
    aborts exit 126 without it. Direct-child fallback only when the task
    route fails AND the bridge itself is already elevated admin (wrapper
    check still applies). Task + run folder deleted after every run.
  - Timeout clamped 10–600 s (default 60, dashboard whitelist), process-tree kill on timeout;
    output file size-watched (16 MB kill cap), stdout/stderr reported capped
    32,768 chars head+tail, secret-redacted.
  - Destructive (dashboard flag OR bridge detector) requires `approved = true`
    else claimed + refused, never executed. Script cap 256 KB.
  - Result `POST bridge/dev-run-script/result` exactly {machine_id, run_id,
    claim_token, status completed|failed|timed_out|refused (internal
    done -> completed, timeout -> timed_out), exit_code, stdout, stderr,
    started_at, finished_at, duration_ms, error_message}; lost result re-sent
    from cache on re-serve (never re-run), transport failure also outboxed.
  - Audit JSONL `dev-run-script-audit.jsonl` (hash, reasons, route, user,
    exit, sizes; no script/output text).
- `DashboardClient`: `DeveloperModeReported` gate state (transition-logged),
  read from heartbeat/status + agent-commands + poll envelope;
  `PollDevRunScriptAsync` / `ClaimDevRunScriptAsync` /
  `ReportDevRunScriptResultAsync`.
- `Worker`: `poll:dev-run-script` section every tick (poller throttles 15 s),
  outside the farm job-poll block so a fix-it script does not wait on the
  jobs endpoint.
- Version bumped to 2026.1212.2045-dev-run-script.
- Harness: `harness/dev-run-script-harness` — 71 checks, all pass
  (gate, metadata/claim parse, destructive/sha validation, cap/decode,
  wrapper/register builders, exact result shape, poller claim/run/refuse/
  single-flight/re-send, audit). Generated wrapper + register PowerShell
  parse clean under pwsh's parser (0 errors).
- Dashboard side reconciled in the same build: heartbeat/status responses
  always serve `developer_mode` (true and false); poll/claim serve
  `approved`; result accepts completed/failed/timed_out/refused, parses
  ISO-8601 timestamps, and dedupes a duplicate terminal result by
  run_id + claim_token. Contract names are real (no *_pending) and both
  CONTRACT copies are identical. Checks: contract checker 51/51 (explicit
  bridge/dashboard paths, new §Z.6 section), dashboard harness 70/70,
  php lint 225/225, dup-scan PASS, version-sync PASS, dotnet 0 errors
  (7 pre-existing warnings). Package only, NOT deployed.
