# Bridge 2026.1201.1783-contract-gaps — Changes

**Version:** `2026.1201.1783-contract-gaps`
**Built:** Dec 1, 2026 (late evening EST). **Build only — NOT deployed.** The live bridge was not touched, the dashboard was not touched, Action1 was not touched, no print job / order / label was touched, no printer access code was recorded anywhere.
**Baseline:** `src-1782` (`2026.1130.1782-auto-rescan`, deployed Nov 30).
**Contract:** No change to `CONTRACT.md` or `CONTRACT.json` — no new wire names, no renamed fields. This build implements the existing contract obligations the dashboard 0316 build reported as gaps. Contract check: **PASS, 32/32**.

## What the 0316 build reported (Dec 1, 2026)

The dashboard 2026.1201.0316-autoprint-fix build ran the contract check against the bridge source and failed on four bridge-side items. Investigation on this VM showed the failure was HALF a stale-tree artifact and HALF real:

- **Items 3 and 4 were ALREADY in the live code — the check was reading a stale tree.** The checker defaults to `src/C3DBridge`, which is frozen at 2026.1126.1771-live-color-reslice (11 builds behind). The live deployed bridge is `src-1782/C3DBridge` (2026.1130.1782-auto-rescan), and it already sends all six slice-report fields (`declared_tool`, `declared_filament_material`, `declared_filament_color`, `plate_type`, `thumbnail_png_base64`, `gram_plan` — `DashboardClient.cs:1112-1139`) and already implements `ReportAccessCodeVerifyAsync` (`DashboardClient.cs:723`) with the `AccessCodeVerifyRequest` model (`Models.cs:662`) and the verify-request poller (`Worker.cs:750`, called from `Worker.cs:1248`). Contract check against `src-1782` + the 0316 dashboard: **PASS, 32/32**. No code change was needed for items 3 and 4, and none was made. The 0316 waiver ("pre-existing, byte-identical against live 0315") was therefore wrong in a specific way: the failure was stale-tree, not pre-existing-live — the live bridge already passed.
- **Items 1 and 2 were genuinely missing in 1782 and are the real 1783 work** (below).

## Root cause — item 1: no `finished` report for jobs the bridge did not start

`FarmPoller` only ever reports `finished` for jobs in `_activeFarm`, and `_activeFarm` is populated only when THIS bridge starts a job (`FarmPoller.cs:1278`). A job started manually on the printer, started by another bridge, or running across a bridge restart never enters `_activeFarm`, so its finish is never reported — the dashboard leaves it `printing` forever (or until its progress-based sweep fires, which cannot fire when the printer's message lacks `mc_percent`). The monitor already knew how to finish a job (printing → idle = finished, error = failed, 10 min offline = failed, idle + unconfirmed + 2 min = failed) — it just never saw these jobs.

## Root cause — item 2: `current_job_key` always null

`DashboardClient.cs:405` sends `p.CurrentJobKey`, but nothing ever assigned it — the `PrinterStatus.CurrentJobKey` property existed and the projection sent it, yet it was always null. The dashboard's `reconcile_for_job` (`class-c3d-farm.php:545`) needs a non-empty live key matching the sent record's job_id/job_title/file_title to return `same`; an empty key returns `unknown`. `record_last_sent` is written at dispatch (lines 7850, 13839), storing job_id = the farm job id — so the correct value is the farm job's JobId.

## What this build does (bridge only — no dashboard change needed)

1. **Reconcile unstarted farm jobs every poll** (`FarmPoller.cs` — new `ReconcileUnstartedAsync`, called in `PollAsync` before `MonitorFarmActiveAsync`). Two halves, both gated on exactly one `printing` farm job matching the printer by IP or name — the dashboard's own one-print-at-a-time rule, mirrored here, so a finish is never attributed to the wrong job:
   - (a) **Adopt while printing** — a printer live-printing with no active entry and exactly one matching `printing` job is adopted into `_activeFarm` with `PrintConfirmed=true` (the print is already live, so there is nothing to confirm and no 2-minute no-start clock) and added to `_startedFarm` (so a later `dispatch=start` for the same job cannot start it twice). No `started` report is sent — the dashboard already has the job printing. The existing monitor then reports the finish live. `BedWatchPending=false`: adoption is not a delegated start, so no bed-watch report is held.
   - (b) **Finish already-idle** — a printer idle with no active entry and exactly one matching `printing` job gets its finish from the printer's own finish word: NativeState `FINISH` (Bambu) or `complete` (Snapmaker) reports `finished`; `FAILED` reports `failed` with the same fault detail the monitor's error branch builds; `cancelled`, a bare idle word, or any other word reports nothing — the bridge never guesses a finish. This half exists because the finish word survives in bare MQTT fragments that lack `mc_percent`, where the dashboard's progress-based sweep cannot fire. A failed report retries on the next poll (the job stays `printing` dashboard-side); a successful one ends the job, so the next poll has no candidate. The dashboard's `finished` handler is idempotent (already-done stamps only, already-failed+cancelled never resurrects), so a duplicate or late report is safe.
   - Jobs with a pause/stop dispatch in flight this tick are skipped — the dispatch path owns them right now and the reconcile picks them up on the next tick once the outcome is known. A start dispatch on a `printing` job is a no-op in the dispatch path (the start gate only fires for queued jobs), so it does not block adoption. Deferred printers never reach the reconcile: the Worker never polls their status, so no live row exists to reconcile against — adoption is inherently ownership-scoped.
2. **Populate `current_job_key`** (`FarmPoller.cs` — new `CurrentJobKeyFor(printerName)`, returning the active farm job's JobId, started or adopted, or null when no job is active; `Worker.cs` — overlay onto the status projection before `PushStatusAsync`, same pattern as the light/parse overlays, so a stale key never survives a finished job). A null key is never invented — an unmonitored printer reports no key, never a guess.
3. **No dashboard change.** Items 3 and 4 needed none (already in 1782); items 1 and 2 are satisfied by the bridge sending reports and keys the dashboard already consumes (`rest_job_report` `finished`/`failed`, `reconcile_for_job`). No new wire names, no contract change.

**Known limit:** the reconcile adopts only while the printer is live-printing or already idle with a finish word. A printer that finished AND went offline (or was powered off) before the next poll leaves its job `printing` until it comes back online — the dashboard sweep and the 10-minute offline-fail path remain the backstop for that case.

## Files changed (in `src-1783/C3DBridge/`)

- `Program.cs` — version string only (`2026.1201.1783-contract-gaps`).
- `FarmPoller.cs` — new `ReconcileUnstartedAsync` + call in `PollAsync` before `MonitorFarmActiveAsync`; new `CurrentJobKeyFor` accessor; file header documents the reconcile.
- `Worker.cs` — `CurrentJobKey` overlay onto the status projection before `PushStatusAsync` (same pattern as the light/parse overlays).

## Files changed (harness, in `src-1783/regression-harnesses/`)

- `contract-gaps-harness/` — NEW (29 checks): the REAL `FarmPoller` against a REAL `DashboardClient` pointed at a loopback TCP stub serving canned farm/jobs and recording farm/job-report POSTs, with a REAL `PrinterRegistry` holding one GenericAdapter (never contacted — `PollAsync` takes statuses as input, so the adapter is only ever resolved by name, never polled). Sections: adopt-while-printing then finish live via the monitor (reason proves the monitor, not the reconcile, reported it); idle FINISH reconciles a finish; idle FAILED reconciles a failure with the printer detail; bare IDLE and CANCELLED words report nothing; Snapmaker lowercase `complete` reconciles a finish; two printing jobs / no job / foreign printer → no adoption; IP match adopts despite a stale name; name match adopts despite a stale IP; start dispatch on a printing job adopts with no started/failed report; pause dispatch in flight is not adopted and never finished by the reconcile.
- All 13 harnesses — version-string assertions updated to `2026.1201.1783-contract-gaps` (historical comments naming older builds are preserved as written).

## VM quirk found while building the harness (2026.12.01 — record for future harness work)

.NET `HttpClient` opens dual-mode (IPv6) sockets, and this VM RSTs an IPv4-mapped IPv6 loopback connection outright — the connection never arrives (`Connection reset by peer` in `InitialFillAsync`), while an explicit-IPv4 socket and curl connect fine, and even a dual-mode listener never sees the mapped connection. An `HttpListener` stub never answered at all (every poll timed out). The working combination, verified: a raw-`TcpListener` stub listening **dual-mode on `IPv6Any`**, with the client pointed at **`http://localhost:<port>`** (`localhost` resolves to `::1` first here, so the client reaches the stub over pure IPv6). The contract-gaps harness documents this in its `DashboardStub` comment. The rescan harness's IPv4-loopback MoonrakerStub was NOT affected in this run (81/81) — its Snapmaker path evidently does not trip the same mapped-connection path — but any future HTTP harness stub on this VM should use the dual-mode + `localhost` pattern.

## Checks run and their results

- `dotnet build -c Release` (bridge, `~/.dotnet/dotnet` 8.0.428): **succeeded, 0 warnings, 0 errors.** Two build errors were fixed during the work: the reconcile's FAILED branch first used `FaultFields`' second element as a string (it is `uint?` — the branch now mirrors the monitor's error-branch construction with `FaultSummary` + `Detail` and passes the fault tuple positionally) and called `ErrorReporter.ReportAsync` with the wrong arity (it takes errorCode, severity, source, message, detail, jobId, sliceJobId, ct).
- `run-all-harnesses.sh` (all 14 harnesses, incl. the new contract-gaps harness): **961 passed, 1 failed.** The single failure is `H15c Snapmaker no URLs -> LastSnapshotError no_snapshot_source` in the plate harness — **pre-existing, identical to the 1782 baseline** (1782: 932 passed, 1 failed, same H15c). The 1783 change touches no snapshot code. Everything else is green, including the new contract-gaps harness (29/29) and rescan-fallback (81/81).
- Contract check (`build/tools/check-contract.py`, bridge `src-1783/C3DBridge` vs dashboard `2026.1201.0316-autoprint-fix`): **PASS, 32/32** — bridge and dashboard agree with `CONTRACT.json`.
- Contract check against the live 1782 bridge + 0316 dashboard (before any 1783 code change): **PASS, 32/32** — this is what proved items 3 and 4 were a stale-tree artifact, not a live gap.
- `src/C3DBridge` (the stale 1771 tree the checker defaults to) was synced forward to the 1783 code, so the default-path contract check now passes too — see below.
- Zip verified: `Program.cs` inside the zip carries `2026.1201.1783-contract-gaps`; `FarmPoller.cs` inside contains `ReconcileUnstartedAsync` + `CurrentJobKeyFor`; `CONTRACT.md` inside is byte-identical to the canonical dashboard copy; 71 files, no `bin/` or `obj/`.

## Artifact

- **Zip:** `C3DBridge-2026.1201.1783-contract-gaps-source.zip` (821,369 bytes) in `~/workspace/bridge-machine-update/`
- **SHA-256:** `5f9fa8c9adc5dfcf726876c7453cfc6d57b12fce95e3f6c46cf0540b4f736ecc`
- **Layout:** top-level `Install-C3DBridge.ps1`, `Restart-C3DBridge.ps1`, `CONTRACT.md` (byte-identical to the canonical dashboard copy), plus `src/C3DBridge/` (no `bin/`/`obj/`). Same layout as 1782.

## Deploy steps (same route as 1782 — parent handles deploy; NOT done here)

1. **Before the deploy, copy the diagnostic evidence off the PC first** — a bridge deploy truncates `bridge.log` and removes the failed-slices folders. Copy `D:\C3D-Tools\Bridge\app\bridge.log` and any `failed-slices` folders you still need.
2. Upload the zip to the Drive folder "source code 3d" (Marlena's rule: the dashboard/bridge source is always kept updated there) and download it onto 3d1PC via the Drive web UI in Edge (unauthenticated curl gets a sign-in page). Verify size + SHA-256 on the PC before installing.
3. On 3d1PC, stop the bridge via `schtasks /End /TN "C3D Print Bridge"` and **confirm ZERO `C3DBridge` processes** before installing. Never install over a running bridge.
4. Install IN-PROCESS (never `powershell -File` — it silently ignores `-SourceDir`): set process-scope `ExecutionPolicy Bypass`, then `& <path>\Install-C3DBridge.ps1 -InstallDir 'D:\C3D-Tools\Bridge' -SourceDir 'D:\C3D-Tools\Bridge-Update\2026.1201.1783-contract-gaps'` (unzip the source zip there first). Verify the installed version from the log line `[machine-config] This bridge is 2026.1201.1783-contract-gaps` — a wrong version means `-SourceDir` was dropped; stop and re-install.
5. Restart ONLY via the scheduled task: `schtasks /End /TN "C3D Print Bridge"` then `schtasks /Run /TN "C3D Print Bridge"` (runs as Admin — never SYSTEM, or the DPAPI-encrypted API key will not unwrap). Verify the new PID and a fresh heartbeat on the dashboard.
6. Verify live: start a print manually on a printer (or let a job run across a bridge restart) and confirm the dashboard flips the job to done with a `finished` report whose reason names the reconcile or the monitor — and that the Farm card's live job key reconciles as `same`, not `unknown`. Leave the Action1 session signed in.
