# Bridge 2026.1130.1781-stale-error-clear — Changes

**Version:** `2026.1130.1781-stale-error-clear`
**Built:** Dec 1, 2026 (Nov 30 work, versioned Dec 1). **Build only — NOT deployed.** The live bridge was not touched, the dashboard was not touched, Action1 was not touched, no print job / order / label was touched, no printer access code was recorded anywhere.
**Baseline:** `src-1780` (`2026.1130.1780-ip-auto-fix`, live).
**Contract:** No change to `CONTRACT.md` or `CONTRACT.json` — no new wire names, no renamed fields. The `state`/`status` field keeps its existing values (`idle`/`printing`/`paused`/`error`/`offline`); only WHICH value a fault-free FAILED reports changes. Contract check: **PASS, 32/32**.

## What broke (Nov 30, 2026)

The P2S Bambu printer's physical screen shows NO errors, but the C3D Shipping Dashboard (v 2026.1130.0314, live) shows P2S in ERROR with HMS fault `0C00-0100-0002-001B, 0500-0300-0002-0013` (from a failed print at 10:17 AM Nov 30). The dashboard will not dispatch jobs to a printer it shows in ERROR, so 3 Ryobi collar jobs (2 Dawn Nazha, order 26-15464-61685, label printed; 1 Jermaine Hendrix, order 10-15497-59836, label exists USPS 9400136208192314538241 — ship by Dec 2) cannot print and the P2S sits idle. The bridge (1780, deployed, heartbeat fresh) sent an "auto-clear" intent after the failure, but the printer stayed in ERROR. The P2S camera snapshot is also stale (from 10:14 AM EST).

Marlena (Nov 30, 19:52): "No errors on the screen it shouldn't sit" — directed: "Build a fix there is no error."

## Root cause (read from the code, not guessed)

Two reinforcing defects let a cleared/on-screen-clear printer sit in `error` forever:

1. **The bridge reported the clear as a success without verifying it** (`FarmPoller.ExecBambuClearErrorAsync` → `BambuAdapter.ClearPrintErrorAsync` → `PublishCommandAsync`). The publish returns ok when the MQTT send succeeds — it NEVER re-read the printer to confirm it actually left the FAILED/error state. So a `clean_print_error` that the printer ignores (or that clears the fault codes but not the FAILED state word) was recorded as a successful clear. The dashboard's `confirm_control` recorded it as ok and removed the pending intent. The AutoPrint loop re-dispatched a new clear every ~10 min, but each one was again reported as a success on publish alone — the mechanism could "succeed" forever while the printer stayed in error. There was no verification anywhere in the loop.

2. **The bridge mapped a fault-free FAILED state to "error"** (`BambuAdapter.GetStatusAsync` state switch: `"FAILED" => "error"`, unconditional). `gcode_state` is the last job's outcome word; on a Bambu it can remain `"FAILED"` after the fault is cleared (by `clean_print_error` or by dismissing it on screen), because the word only resets when a new print starts. So even after the fault codes are gone, the bridge kept reporting `"error"` and the dashboard kept showing ERROR and refusing to dispatch. The bridge reported a latched outcome word, not the printer's live fault state.

What was ruled out (also read from the code):
- The dashboard is NOT latching a stale value on its own: the `/bridge/status` handler REPLACES the printers list on every push, and the status map passes `error` through. The dashboard faithfully shows what the bridge sends.
- The bridge IS getting fresh live reports (fresh temps, fresh heartbeat, AMS data present, so `IsLiveReport` passes). The live MQTT `print` object genuinely still says `gcode_state=FAILED` + the two HMS codes.
- The `clean_print_error` payload is correct (`{"print":{"command":"clean_print_error"}}`, pinned by the printer-controls harness and CONTRACT.md §F.1), the control resolves by name first then by configured-or-live IP (`ResolveControlAdapter`), and the publish tries the live IP first (1780 IP auto-fix). The command reaches the printer; the gap is that nothing verifies it took effect, and the state mapping never re-derives "idle" from the absence of a live fault.

## What this build does (bridge only — no dashboard change needed)

1. **Fault-free FAILED reads as idle** (`Printers/BambuAdapter.cs` — new `MapBambuState(gcodeState, printError)`). When `gcode_state == "FAILED"` but `print_error == 0`, the state is `"idle"`; only a non-zero `print_error` keeps it `"error"`. HMS codes alone do not decide the state (they are detail-only; some are informational and persist — e.g. `0C00-0100` on the P2S is the toolhead camera, not lidar). The raw word still survives in `NativeState`, and the `Detail` ("Printer reports a failed print…") is now shown only when the printer is actually in error, so an idle printer with a stale FAILED word reads as a normal idle printer. This is the core stale-state fix: the bridge reports the printer's LIVE fault state, not a latched outcome word.
2. **clear_error is verified** (`FarmPoller.cs` — `ExecBambuClearErrorAsync`). After `ClearPrintErrorAsync` publishes `clean_print_error`, the bridge waits 2 s and re-reads the printer's live state (`GetStatusAsync`). It reports ok=true ONLY if the printer is no longer in `"error"`. If still in error, it reports ok=false with the live state/fault ("The clear did not take effect"); if the printer does not answer the verification read, it reports ok=false ("the clear is unverified"). A clear that does not take effect is now visible and honestly reported, so the dashboard keeps re-dispatching instead of recording a false success. The verification read uses the fault-aware state mapping, so a cleared fault reads idle even while `gcode_state` is still FAILED.
3. **No dashboard change.** The dashboard already re-dispatches clears (AutoPrint loop, ~10 min throttle) and already replaces the printer row on every status push. Once the bridge reports the P2S as idle, the dashboard shows idle and jobs can dispatch. No new wire names, no contract change.

## Files changed (in `src-1781/C3DBridge/`)

- `Program.cs` — version string only (`2026.1130.1781-stale-error-clear`).
- `Printers/BambuAdapter.cs` — new `MapBambuState(gcodeState, printError)` (internal static, harness-tested); `GetStatusAsync` calls it instead of the inline switch; `Detail` for FAILED shown only when state is actually `"error"`.
- `FarmPoller.cs` — `ExecBambuClearErrorAsync` verifies the clear by re-reading live state after a 2 s delay; ok only if the printer left error.

## Files changed (harness, in `src-1781/regression-harnesses/printer-controls-harness/`)

- `Program.cs` — version assertion updated to `2026.1130.1781-stale-error-clear`; 6 new `MapBambuState` checks (FAILED+0→idle, FAILED+non-zero→error, FAILED+1→error, IDLE→idle, RUNNING→printing, PREPARE→error unchanged).

## Checks run

- `dotnet build C3DBridge.csproj -c Release` (src-1781): **succeeded, 0 warnings, 0 errors**.
- `printer-controls-harness`: **ALL PASS (200 checks)** — includes the 6 new `MapBambuState` checks and the `clean_print_error` payload pin (unchanged).
- `mqtt-recovery-harness`: **98 passed, 0 failed** (IsLiveReport/HasLiveTelemetry untouched).
- Contract check (`build/tools/check-contract.py --bridge-src src-1781/C3DBridge --dashboard-src …/c3d-shipping-dashboard-2026.1130.0314-timezone-chargeback-move`): **PASS, 32/32**. `CONTRACT.md` bridge copy and dashboard copy match (diff clean).
- No dashboard PHP changed, so no PHP lint was needed (bridge-only fix). The deferred 0315 dashboard cleanup scope was NOT bundled.

## Artifact

- `C3DBridge-2026.1130.1781-stale-error-clear-source.zip` (815,475 bytes, 71 files)
- SHA-256: `c5527e982986989807ce3c46d15ff16c0bdd33f0bf3f8a7056447b2fdd3a66d6`
- Layout (same as 1780): top-level `Install-C3DBridge.ps1`, `Restart-C3DBridge.ps1`, `CONTRACT.md`, plus `src/C3DBridge/` (full source, no bin/obj). Zip contents verified: `MapBambuState` + `"FAILED" => printError != 0 ? "error" : "idle"` present, verification strings present in `FarmPoller.cs`, version string present, no bin/obj entries.

## Deploy steps (for the parent agent / Marlena — NOT done by this build)

1. **Before the deploy, copy diagnostic evidence off 3d1PC first** — a bridge deploy truncates `bridge.log` and removes the failed-slices folders. (Per AGENTS.md: copy the old bridge.log and any failed-slices folders/result.json files still needed.)
2. **Upload the zip to 3d1PC via the Drive web UI in Edge** (signed in) — unauthenticated Drive direct-download URLs do not fetch bridge zips. Verify size + SHA-256 on the PC before installing (SHA-256 above).
3. **Stop the bridge FIRST and confirm ZERO C3DBridge processes** (`schtasks /End /TN "C3D Print Bridge"`, then verify 0 processes). Do NOT install over a running bridge.
4. **Install with the documented parameters, in-process** (per AGENTS.md Nov 26 lesson — `powershell -ExecutionPolicy Bypass -File Install-C3DBridge.ps1 -SourceDir ...` silently ignores `-SourceDir`): run `Install-C3DBridge.ps1` with `-InstallDir 'D:\C3D-Tools\Bridge' -SourceDir 'D:\C3D-Tools\Bridge-Update\1781'` (the extracted 1781 source dir) invoked with `&` after setting process-scope ExecutionPolicy Bypass.
5. **Restart via the scheduled task** (`schtasks /End` then `schtasks /Run /TN "C3D Print Bridge"` — `/Run` alone does nothing while the task is already running). Verify the new PID and the self-test (10/10) and the log line `[machine-config] This bridge is 2026.1130.1781-stale-error-clear`. A wrong version means `-SourceDir` was dropped — stop and re-install.
6. **Verify on the dashboard:** the P2S should read IDLE (not ERROR) once the bridge pushes its first fresh status after the restart — the fault is cleared on screen and `print_error` should read 0, so the fault-free FAILED word now maps to idle. If the P2S still shows ERROR, the bridge log will now say honestly whether the clear took effect (the verification reports failure instead of a false success) — do not re-queue until it reads idle.
7. **Re-queue the 3 collars once the P2S reads idle** (they are NOT in the queue — they failed out Nov 30 morning and were never re-queued): 2 Dawn Nazha (order 26-15464-61685) + 1 Jermaine Hendrix (order 10-15497-59836). Collars print PETG Black on the P2S. Ship by Dec 2. (This re-queue is a live action — not done by this build.)
8. **Also verify:** Echo Spot X2D black re-print still needs Marlena's physical check before shipping (label 9400136208192314255759, reuse — do NOT buy another). The U1 RED print in Ready-for-pickup is NOT to ship.

## Known limits / follow-ups (not in this fix)

- If the P2S's `print_error` is genuinely still non-zero after the deploy (i.e. the fault is real and `clean_print_error` cannot clear it), the printer will still correctly read ERROR — the fix makes the failure honest, it does not force a faulty printer to idle. In that case the fault needs hands-on attention at the machine.
- The 10:17 AM failure also cited "Unrecognized printer state 'PREPARE'" — PREPARE (a normal transient state) still maps to `"error"` by the `_ => "error"` default. That is a separate false-failure bug, intentionally left out of this fix to keep scope to stale-error clearing only.
- The P2S camera snapshot is stale (from 10:14 AM EST Nov 30). That is a snapshot/camera path issue, not the error state, and is not addressed here.
- The deferred 0315 dashboard cleanup (8 partials/fails) is still deferred and was NOT bundled.
