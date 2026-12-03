# Bridge 2026.1130.1782-auto-rescan — Changes

**Version:** `2026.1130.1782-auto-rescan`
**Built:** Dec 1, 2026 (Nov 30 work, versioned Dec 1). **Build only — NOT deployed.** The live bridge was not touched, the dashboard was not touched, Action1 was not touched, no print job / order / label was touched, no printer access code was recorded anywhere.
**Baseline:** `src-1781` (`2026.1130.1781-stale-error-clear`, deployed Nov 30).
**Contract:** No change to `CONTRACT.md` or `CONTRACT.json` — no new wire names, no renamed fields. This build implements the existing §F.4 obligation ("the bridge MUST re-discover by serial before declaring the printer offline" + "the proactive re-scan when a stored address goes unanswered, instead of waiting for a move to be noticed") through the existing §F.2 `printer-moved` fields. Contract check: **PASS, 32/32**.

## What broke (Nov 30, 2026)

The X2D went idle → offline at 20:24:35 EST after a power cycle ("Could not reach printer '10.0.0.214' at 10.0.0.214:8883 (MQTT)") and stayed offline. The printer had power-cycled and moved to a new DHCP address; the bridge kept knocking on the dead configured address and waited for someone to intervene.

Marlena (Nov 30, 20:26): "When a printer goes offline it needs to trigger a auto rescan for it." "Like a friend you have to reach out when their lost to help them get home." "Home is the dashboard in this scenario."

## Root cause (read from the code, not guessed)

Three gaps let a printer sit offline after a power cycle:

1. **`IpReconciler.ReconcileAsync` only runs on the job-poll tick and is throttled to every 10 minutes** — a printer that goes offline waits up to ~10 min before the LAN is probed for it at a new IP.
2. **The per-tick status poll only retries KNOWN addresses** (`BambuAdapter.GetStatusAsync` → 6s pushall tries live / configured / second address). A printer that moved DHCP after a power cycle is unreachable at all of them.
3. **`MqttPushWatchdog` only recovers the push feed at known addresses** (20s pushall, after 5 min printing / 10 min idle of silence); it never triggers a LAN rescan. After 3 failed attempts it only logs that reconciliation is the escalation path.

Nothing in the bridge reached out onto the LAN the moment a printer was seen offline. The 1780 IP auto-fix already knew how to re-resolve an IP by serial — but nothing invoked it on the offline transition.

## What this build does (bridge only — no dashboard change needed)

1. **Immediate offline auto-rescan** (`IpReconciler.cs` — new `RescanOfflineAsync`, called every Worker tick after `CheckPollStall`). The first time a printer is seen offline, its episode opens and the bridge immediately runs one shared subnet probe for all due offline printers. A verified match at a NEW IP takes the reconciler's move path: config saved to disk, registry reloaded in place (no restart), `printer-moved` report queued with the existing §F.2 fields and evidence `"Bambu serial match (offline auto-rescan)"` / `"Moonraker hostname 'lava' (offline auto-rescan)"`, flushed immediately; the report stays pending and retries on the next poll if the dashboard is unreachable.
2. **One identification path, shared** (new `TryMatchOfflinePrinterAsync`, used by both `ReconcileAsync` and `RescanOfflineAsync`, so the two can never drift apart). A match is a VERIFIED identity at a NEW address only: Bambu by serial (a pushall report on the printer's serial topic), Snapmaker by the learned Moonraker hostname. An open port alone is never an identity, and a candidate at the configured address is never a move. `VerifyCandidateAsync` (the production identity check) is shared by the online re-scan too — `VerifyAtAddressAsync` now delegates to it.
3. **Retries with backoff, per offline episode** (`OfflineEpisode`: OfflineSinceUtc, LastRescanUtc, RescanAttempts). Backoff schedule (public, harness-pinned): first rescan immediate, then 1 min, 2 min, 5 min, then every 10 min (converging with the reconciler's cycle, so a dark printer is never probed more often than the existing 10-minute rhythm). The episode closes when the printer comes live again or moves; going offline again opens a fresh episode and reaches out immediately.
4. **Guards, so the rescan never makes things worse.** Unidentifiable printers (no serial / no access code for Bambu, no hostname for Snapmaker) never trigger a probe alone — "cannot match yet" is logged once per episode. Deferred printers (owned by another bridge) are never touched. Generic types are excluded (no identification path). A "still booting" diagnostic is logged once when the configured address answers TCP but its broker doesn't yet. `RescanOfflineAsync` never throws: a failed probe or identify is a missed rescan (the episode backs off and retries), and the Worker guards the call so a fault never aborts the tick.
5. **No dashboard change.** The dashboard already handles `printer-moved` reports (config + registry update on the bridge side, move event on the dashboard side). Once the bridge reports the printer at its new address, the dashboard shows it live and jobs can dispatch. No new wire names, no contract change.

**Known limit:** the immediate rescan only fires for a printer the bridge SAW go offline (the episode opens on first-seen offline). A printer already offline when the bridge starts is left to the 10-minute reconciler (existing behavior).

## Files changed (in `src-1782/C3DBridge/`)

- `Program.cs` — version string only (`2026.1130.1782-auto-rescan`).
- `IpReconciler.cs` — new `RescanOfflineAsync` + `OfflineEpisode` state + `OfflineRescanBackoff` (public static, harness-pinned); new shared `TryMatchOfflinePrinterAsync` (Bambu serial / Snapmaker hostname, open port never an identity, configured-IP candidate never a move); new `VerifyCandidateAsync` (internal static, returns `(Verified, MatchDetail)` — hostname for Snapmaker evidence); `ReconcileAsync` rewired to call the shared matcher with evidence suffix `""` and `logUnmatchable: true` (behavior-preserving); `VerifyAtAddressAsync` (online re-scan) refactored to delegate to `VerifyCandidateAsync`.
- `Worker.cs` — hook after `CheckPollStall(now)`: `await _ipReconciler.RescanOfflineAsync(statuses, ct)` inside a try/catch that rethrows `OperationCanceledException` and logs anything else, so a fault never aborts the tick.

## Files changed (harness, in `src-1782/regression-harnesses/`)

- `rescan-fallback-harness/Program.cs` — new Section 6 (23 checks) for `RescanOfflineAsync`: 6a the X2D acceptance case (offline → probe finds it at 10.0.0.215 → exact F.2 tuple, config on disk updated, registry reloaded, report stays pending after a failed flush); 6b serial mismatch → no move + backoff gate (second immediate call does not probe again); 6c live printer → no probe; 6d deferred printer offline → no probe; 6e U1 hostname match at a new IP → move tuple with hostname evidence; 6f unidentifiable Bambu (no serial) → no probe; 6g episode closes on live, fresh episode probes again on re-offline; 6h `OfflineRescanBackoff` schedule (0, 1, 2, 5, 10 min). All probe/verify delegates are scripted (no real LAN, no real MQTT); the dashboard client points at a dead loopback port.
- All 12 harnesses — version-string assertions updated to `2026.1130.1782-auto-rescan` (the one historical comment, "Stale-error fix (2026.1130.1781)", is preserved as written).
- `access-code-persist-harness/Program.cs` — a0b updated: the structural assertion now expects 3 `_printers.Reload(` call sites in `IpReconciler.cs` (was 2) — the offline auto-rescan added its own save + reload block, funnelling through the same Reload, so the adopted access code is preserved there exactly as in the other two paths.

## Checks run and their results

- `dotnet build -c Release` (bridge, `~/.dotnet/dotnet` 8.0.428): **succeeded, 0 warnings, 0 errors.** Two build errors were fixed during the work: the probe-default delegate needed an explicit `Func<CancellationToken, Task<List<Candidate>>>` type (the method group alone did not convert), and `Discovery.ProbeCandidatesAsync` takes no `CancellationToken`, so the default is a lambda `(_ => Discovery.ProbeCandidatesAsync())`; `OfflineRescanBackoff` was made `public` (like `EffectiveAccessCode`) so the harness can pin the schedule — an `internal` member is invisible to the separate harness assembly.
- `run-all-harnesses.sh` (all 13 harnesses): **932 passed, 1 failed.** The single failure is `H15c Snapmaker no URLs -> LastSnapshotError no_snapshot_source` in the plate harness — **pre-existing, verified failing on the 1781 baseline too** (1781 plate harness: 146 passed, 2 failed — H15c + its own version string). The 1782 change touches no snapshot code. Everything else is green, including the rescan-fallback harness (81/81), printer-controls (200/200, incl. the 1781 stale-error checks), mqtt-recovery, and wake-recovery.
- Contract check (`build/tools/check-contract.py`, bridge `src-1782/C3DBridge` vs dashboard `2026.1130.0314-timezone-chargeback-move`): **PASS, 32/32** — bridge and dashboard agree with `CONTRACT.json`.
- Zip verified: `Program.cs` inside the zip carries `2026.1130.1782-auto-rescan`; `IpReconciler.cs` and `Worker.cs` contain the rescan code; 71 files, no `bin/` or `obj/`.

## Artifact

- **Zip:** `C3DBridge-2026.1130.1782-auto-rescan-source.zip` (818,790 bytes) in `~/workspace/bridge-machine-update/`
- **SHA-256:** `e6d77b3040cf33ed0ae8884ea96c219a19a2029406d2ffb9eb38040718a7492e`
- **Layout:** top-level `Install-C3DBridge.ps1`, `Restart-C3DBridge.ps1`, `CONTRACT.md` (byte-identical to the canonical dashboard copy), plus `src/C3DBridge/` (no `bin/`/`obj/`). Same layout as 1781.

## Deploy steps (same route as 1781 — parent handles deploy; NOT done here)

1. **Before the deploy, copy the diagnostic evidence off the PC first** — a bridge deploy truncates `bridge.log` and removes the failed-slices folders. Copy `D:\C3D-Tools\Bridge\app\bridge.log` and any `failed-slices` folders you still need.
2. Upload the zip to the Drive folder "source code 3d" (Marlena's rule: the dashboard/bridge source is always kept updated there) and download it onto 3d1PC via the Drive web UI in Edge (unauthenticated curl gets a sign-in page). Verify size + SHA-256 on the PC before installing.
3. On 3d1PC, stop the bridge via `schtasks /End /TN "C3D Print Bridge"` and **confirm ZERO `C3DBridge` processes** before installing. Never install over a running bridge.
4. Install IN-PROCESS (never `powershell -File` — it silently ignores `-SourceDir`): set process-scope `ExecutionPolicy Bypass`, then `& <path>\Install-C3DBridge.ps1 -InstallDir 'D:\C3D-Tools\Bridge' -SourceDir 'D:\C3D-Tools\Bridge-Update\2026.1130.1782-auto-rescan'` (unzip the source zip there first). Verify the installed version from the log line `[machine-config] This bridge is 2026.1130.1782-auto-rescan` — a wrong version means `-SourceDir` was dropped; stop and re-install.
5. Restart ONLY via the scheduled task: `schtasks /End /TN "C3D Print Bridge"` then `schtasks /Run /TN "C3D Print Bridge"` (runs as Admin — never SYSTEM, or the DPAPI-encrypted API key will not unwrap). Verify the new PID and a fresh heartbeat on the dashboard.
6. Verify live: power-cycle or confirm the X2D (or any offline printer) is reached out to and comes home on its own — the dashboard Farm tab should show it live at its new IP with a `printer-moved` event whose evidence ends in `(offline auto-rescan)`. Leave the Action1 session signed in.
