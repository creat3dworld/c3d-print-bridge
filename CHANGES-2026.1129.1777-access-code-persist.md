# Bridge 2026.1129.1777-access-code-persist — Changes

**Version:** `2026.1129.1777-access-code-persist`
**Built:** Nov 29, 2026 (evening EST). **Build only — NOT deployed.** The live bridge was not touched, the dashboard was not touched, Action1 was not touched.
**Baseline:** `src-1776` (`2026.1129.1776-reconciler-runtime-code`).
**Spec:** diagnosis `goals/shipping-dashboard-with-auto-rate-shopping/hidden_files/access-code-breakage-diagnosis-2026-11-29.md` (§7 fix sketch; §2–§3 file/line refs verified in code) + contract `CONTRACT.md` §R / §Q.4 (already updated by the coordinator — no wire names changed).

## What broke (from the diagnosis)

1. `PrinterRegistry.Reload()` rebuilt every adapter from the disk config, wiping a runtime-adopted dashboard code (all three call sites: `IpReconciler` ×2, `DeviceConfigSync`).
2. The adopted code was never written back to `bridge-config.json`, so every restart re-fetched and every Reload re-lost it.
3. The 15-minute re-fetch throttle then left a printer dark for up to 15 minutes after a Reload.
4. A rejected dashboard code was re-adopted on every restart — a one-way brick loop with no local fallback, no blocklist, and no `access_code_local_works` report.
5. No verify primitive existed for the dashboard's guided code flow (contract §R.4).
6. (Added Nov 29 17:39, from the live log timeline) The printer poll/re-fetch loop itself went quiet for 87 minutes while the bridge stayed alive on heartbeat — the loop needed stall resilience, not just the code fixes above.

## What this build does

1. **Persist-on-proof (coordinator decision — deviates from the literal §7 item 1, see SPEC).** An adopted dashboard code is persisted to `bridge-config.json` via the existing `Config.Save()` path (DPAPI-protected on save, unprotected on load) **only after it first authenticates** (a live MQTT report arrives with it). Until then it lives in memory only, so a never-proven code can never overwrite the last proven disk code. The dashboard remains the authority for changes: a fetched code that differs still wins, then is persisted after it proves itself. This self-heals the X2D case (stale local disk code overwritten by the good adopted code on first proof).
2. **Reload is code-preserving.** `PrinterRegistry.Reload()` snapshots each adapter's runtime code + `LastAuthDenied` verdict by name before the rebuild and re-applies them after via `RestoreAdoptedCode()`. A deliberately changed disk code still wins over a stale adopted code; a cleared disk code keeps the runtime code. The false "adapters are stateless" comment is corrected. A `ReloadGeneration` counter records each rebuild.
3. **Throttle bypass after Reload.** `RequestAccessCodesAsync()` treats a tick after any Reload as force-eligible, bypassing the 15-minute throttle for exactly that tick. The throttle still spaces attempts — it never suppresses them indefinitely: it ages out after 15 minutes, and a failed fetch counts as the ask and is re-attempted once the throttle ages out (harness c5/c6).
4. **NotAuthorized fallback + blocklist (rotation-tolerant).** On a refused adopted code, the bridge retries the local disk code once if it differs; if it works, it keeps using it and reports `access_code_local_works` (source `printer`) with the detail: "The dashboard code was rejected and the local code works — the dashboard stored value is wrong. Read the CURRENT code off the printer's screen and re-enter it through the dashboard's guided flow, which verifies the new code before serving it. The bridge keeps using the local code and will not re-adopt the rejected dashboard value." (Copy aligned with the dashboard notice per the 0309 implementer's report; same error_code, same semantics.) A `rejected_dashboard_codes` map (serial → code) in `bridge-config.json`, DPAPI-protected on save, blocklists the exact rejected value across restarts; a CHANGED dashboard value is adopted normally. One `access_code_rejected` report per episode (serial + refused code value); the fallback test runs once per exact triple (serial|dashboard-code|disk-code).
5. **Verify primitive (contract §R.4).** On the status tick (every `status_interval_seconds`, default 30 s), the bridge polls `GET …/bridge/access-code-verify-requests?machine_id=…` and tests each pending candidate with the outcome-discriminating `BambuAdapter.TryIdentifyDetailedAsync` (`verified` / `rejected` / `unreachable` / `error`) **without adopting it** — a passed test does not adopt, a failed test does not change the adapter code (adoption happens only through the normal §R.1 path after the dashboard marks it verified). Reports via `POST …/bridge/access-code-verify-report` (`verify_id`, `serial`, `ok`, `result`, `detail`); `ok` is true exactly when `result` is `verified`. A verify request is consumed by its test whether or not the report POST lands — a failed POST is logged, never re-tested by re-queueing (the dashboard expires the request after 15 min; the owner re-saving queues a fresh `verify_id`). A refused TCP connect (closed port) maps to `unreachable`, not `error`: MQTTnet wraps it in `MqttCommunicationException` (and it can surface as a bare `SocketException`/`IOException`), which the original catch missed.
6. **Poll-loop stall resilience (Nov 29 17:39 timeline).** The status fan-out is extracted into `PollPrinterStatusesAsync()` (per-printer try/catch preserved; each attempt is stamped per printer before it runs). The interval clock (`lastStatus`) now advances only on a completed status cycle, so a tick that throws mid-cycle retries on the next loop iteration (~5 s) instead of going quiet for a full interval. The Snapmaker overlay loops and `LearnHostnamesAsync` each have a per-adapter try/catch so one adapter's fault cannot abort the tick for every printer. `CheckPollStall()` runs every tick, outside the interval gate: it warns (at most once per 5 min per printer) when a printer has had no status attempt for more than twice the status interval (60 s at the 30 s default). An empty registry warns the same way. The heartbeat is deliberately not consulted — a live heartbeat does not prove polling is running. `ApplyOwnership()` logs a once-per-episode WARNING when **all** Bambu printers are deferred to the dashboard-assigned owner (standing aside: no MQTT, no code adoption, no watchdog recovery).
7. **No other behaviour changes.**

## Files changed (in `src-1777/C3DBridge/`)

- `Program.cs` — version string only.
- `Config.cs` — persist-after-proof rule comment (replaces "a fetched code is never written back"); `Load()` unprotects / `Save()` DPAPI-protects `RejectedDashboardCodes`.
- `Models.cs` — `BridgeConfig.RejectedDashboardCodes` (`rejected_dashboard_codes`); new `AccessCodeVerifyRequest` record (`verify_id`, `serial`, `printer_ip`, `access_code`).
- `PrinterRegistry.cs` — `Reload()` snapshot/re-apply via `RestoreAdoptedCode()`; `ReloadGeneration` counter; corrected stateless comment.
- `Printers/BambuAdapter.cs` — `ConfigAccessCode`, `LastAuthDenied`, `MqttPort`, `RestoreAdoptedCode()` (does not clear a denial, unlike `UpdateAccessCode`); `TryIdentifyDetailedAsync` + `TryIdentifyAsync` as a thin wrapper; transport-failure → `unreachable` mapping.
- `DashboardClient.cs` — `GetAccessCodeVerifyRequestsAsync`, `ReportAccessCodeVerifyAsync`.
- `Worker.cs` — pending-persist set, blocklist, fallback, verify poller, throttle bypass, episode-deduped rejected report, stall-resilience fields and methods (`PollPrinterStatusesAsync`, `CheckPollStall`, `WarnStallOnce`, all-deferred warning).
- `regression-harnesses/access-code-persist-harness/` — **new** harness (74 checks, sections A–G; see SPEC §Harness).

## Gates (all run Nov 29, 2026, ~23:20 EST, dotnet 8.0.428)

- **Bridge build:** 0 warnings / 0 errors.
- **New harness:** **74 passed, 0 failed** (A Reload 14, B persist-on-proof 5, C throttle bypass 10, D fallback+blocklist 9, D2 failed-fallback 6, E verify 12, F identify primitive 5, G stall resilience 13).
- **Slice harness:** **79 passed, 0 failed** — identical in the 1776 and 1777 trees. (The brief's "129/129" figure does not match either tree; measured 79 in both. No regression.)
- **Rescan-fallback harness:** **56 passed, 0 failed**.
- **Full regression suite (10 pre-existing harnesses, same cases in both trees):**
  - 1776 measured just now: **838 passed / 1 failed** (839 cases; the 1 failure is pre-existing plate H15c). The brief's "967 passed" baseline does not match the trees as they exist; measured 838.
  - 1777 measured just now: **831 passed / 8 failed** (same 839 cases) + new harness 74/0. The 7 extra failures are **all the same version-string assertion** — each harness hard-codes the 1776 version (`version is 2026.1129.1776-reconciler-runtime-code got 2026.1129.1777-access-code-persist`); that assertion flips on any version bump and is not a behaviour change. The 8th is the pre-existing H15c. **No behaviour regression.**
- **Contract check** (`check-contract.py`, dashboard 0308 tree — the 0309 tree does not exist yet): **17/17 SEND checks passed**, then the checker aborts on the 0309-only `access_code_verify_report` dashboard handler (missing from 0308 by design). The 12 SERVE checks (including `access-code-verify-requests`) never ran. The bridge side of both new endpoints is complete (`ReportAccessCodeVerifyAsync` + `AccessCodeVerifyRequest` model with `verify_id`/`serial`/`printer_ip`/`access_code`). **The coordinator runs the final check against the 0309 tree.**
- **Duplicate-definition scan:** clean — the 7 new methods are each defined exactly once (compiler CS0111 would fail the build; build is 0/0). **Placeholder scan:** clean — no TODO/FIXME/placeholder values in the new code (the only hits are pre-existing comments/docs: the example-config note, HMS-code format docs).
- **CONTRACT.md:** canonical copy byte-identical at `~/workspace/bridge-machine-update/CONTRACT.md` (verified with `cmp`).

## Harness environment note (harness only, not production)

This VM transparently redirects IPv6 TCP to its egress proxy, and .NET's default dual-mode sockets route even a `127.0.0.1` target through IPv6 — a plain .NET client "connects" to the proxy instead of the loopback stub (the listener sees nothing queued; reads die with RST). The new harness applies the same workaround the rescan-fallback harness already documents: `AppContext.SetSwitch("System.Net.DisableIPv6", true)` + clearing the ambient proxy vars in `Main()` before any socket or `HttpClient` exists. Production code is untouched — on the real PC there is no such proxy. Diagnosing this cost several runs (40 passed / 34 failed before the fix, all network-dependent checks).

## Zip

- `C3DBridge-2026.1129.1777-access-code-persist-source.zip` — **788,884 bytes**, SHA-256 `60f3c004ed22d2f5082495e222167b0ba26b3dd3b9435863ee5831fb2f3c6e58`.
- Contents mirror the 1776 zip exactly (same file list): `src/C3DBridge/` source only (no `bin/`/`obj/`) + top-level `CONTRACT.md` + `Install-C3DBridge.ps1` + `Restart-C3DBridge.ps1`. The regression harnesses are not in the zip (same as 1776); they live in `src-1777/regression-harnesses/`.
- Uploaded to Drive folder "source code 3d" — file ID `1MmOsWx8isM5nd1XShGdBGX8PS9OEhMXC`, size verified 788,884 bytes on Drive. `build/README.md` and any Drive README were not touched (coordinator handles README entries).

## Open items (for the coordinator)

- Contract check against the 0309 dashboard tree (does not exist yet) — the final gate for the two new verify endpoints.
- Whether the live 16:12 stall was the all-deferred state: check `bridge.log` for `[machine-config] … deferred` lines around 16:12 and the `owned_printers` list the dashboard served then. Note: the live bridge was restarted 17:55–17:56 and came back online with the dashboard's codes authenticating (no `NotAuthorized` after restart), which argues the codes did NOT regenerate and the restart fixed the stalled loop.
- Deploy is a separate step — this build only.
