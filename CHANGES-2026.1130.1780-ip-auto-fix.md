# Bridge 2026.1130.1780-ip-auto-fix — Changes

**Version:** `2026.1130.1780-ip-auto-fix`
**Built:** Nov 30, 2026. **Build only — NOT deployed.** The live bridge was not touched, the dashboard was not touched, Action1 was not touched, no print job / order / label was touched, no printer access code was recorded anywhere.
**Baseline:** `src-1779` (`2026.1129.1779-slice-config-complete`, live).
**Spec:** `SPEC-2026.1130.1780-ip-auto-fix.md`. Companion: dashboard `2026.1130.0312-ip-auto-fix` (staged alongside, not deployed).
**Contract:** §F.17 added to `CONTRACT.md` (both copies match). No new wire names — every change reuses existing §F.2 / §Q.1 / §K.3 / §F.12 fields, so `CONTRACT.json` is unchanged. Contract check: **PASS, 32/32**.

## What broke (Nov 29–30, 2026)

The P2S moved from 10.0.0.125 to 10.0.0.127 on Nov 29, 2026 15:50:34 (Bambu serial `22E8AJ5C0900458`; the dashboard's 0292 serial refind already knows it is at .127). The bridge's FTPS upload still targeted 10.0.0.125 and timed out (curl exit 28, "server response timeout"), so the 3-collar job for Dawn (eBay 26-15464-61685, ship by Dec 2) cannot print. The slice is ready (plate1.gcode-247.3mf, 3 copies, 64g, 98 min). The P2S is ONLINE, IDLE, at .127, with PETG Black in slot 0. The same FTPS failure recurred Nov 24, 25, and 10.

Marlena's rule (Nov 30, 07:25): "The bridge and dashboard should auto fix it when that device hops ip to the new ip seamlessly."

Root cause: the bridge resolved a printer's address from its own local config for every operation, including the FTPS upload. Nothing in the upload path ever asked where the printer's reports actually come from. The 1775 re-scan compared the dashboard record against the configured address (`adapter.Ip`) — which IS the configured address — so a printer that moved while staying online verified "at .125", failed, and never reported the move.

## What this build does

1. **A printer's live address is a first-class fact (`IPrinterAdapter.LiveIp`).** "Live host" = the host the printer's own serial-proven reports actually came from: the Bambu MQTT pushall host (`_lastReportAddress`), the Snapmaker Moonraker base host (`_lastMoonrakerBase`). Null until a real report proves one — never guessed. `GenericAdapter.LiveIp` is null.
2. **FTPS upload targets the live address first (`BambuAdapter.UploadFileAsync`).** New `PrinterAddressFallback.UploadAddresses(primaryIp, secondAddress, liveHost, ftpsPort=990)` yields live → primary → second, deduped, all on port 990. A `:port` suffix on a second/live address names the MQTT/Moonraker port, never FTPS, so it is stripped (`HostPart()`). The upload iterates the list with the existing per-host curl retry (3 attempts, ImplicitFtps fallback per host when curl is missing); on total failure it reports the first host's reason. `FtpCacheExistsAsync` uses the first upload address. `FetchReportWithWaitAsync` and `PublishCommandAsync` pass `LiveIp` into `AttemptAddresses` (which now also takes `liveHost`, live first, deduped, keeping the `IsSecond` flag truthful so the "via second address" log stays accurate).
3. **Snapmaker resolves by live address too.** `SnapmakerAdapter.AttemptBases`, `AttemptHostsDescription`, and `SendMoonrakerAsync` pass `LiveIp` (its upload already used second-address fallback through `SendMoonrakerAsync`).
4. **The re-scan compares the record against the LIVE address (`IpReconciler.RescanOnlineAsync`).** Live = `adapter.LiveIp ?? adapter.Ip`. The old skip (recorded == configured) never fired for a moved-but-online printer. New skip: the record and the live address agree AND either there is no live proof or the live address also equals the local config — the 1775 second-address case (reachable on its second address, live address still the configured primary) still reports no move. New promotion case: when a real live report proves the printer is elsewhere than the local config while the record already agrees with the live address (recorded .127, live .127, config .125), the scan promotes the local config onto the verified live address and reports the move with old = stale local address. The promotion fires ONLY on a genuine live report (`hasLiveReport` guard) — a registry/config mismatch with no live proof is not a move. That guard was added after the copied 1775 harness test 3i caught the fallback firing on a split-brain fixture.
5. **The dashboard's recorded IP is learned as second address, never as primary.** `MachineConfigSync`: a serial-matched remote IP differing from the local primary is learned as second address. `DeviceConfigSync`: same for the pulled device-config row's `ip` (in addition to its `second_address`, as before). Local primary changes only after the re-scan verifies by serial.
6. **Ownership and job/control resolution accept the live address.** `Worker.ApplyOwnership`: a printer is owned when EITHER its configured address OR its live address is in the owned set, so a moved printer is not deferred. `FarmPoller` (AMS safety path, dispatch path, `ResolveAdapter`, `ResolveControlAdapter`): IP-fallback matches also accept `a.LiveIp`, so a job queued against the stale address still finds its printer. `SelfTest.CheckPrinterReachableAsync` passes `adapter.LiveIp`; the pass detail names the live address when the answering host differs; the fail detail lists all tried addresses.
7. **No new wire names.** The F.2 move tuple, §Q.1 machine-config `printer_ip`, §K.3 device-config rows, and §F.12 second address carry everything. `ApplyMove` uses `reportOldIp: move.Value.OldIp` (recorded address in the classic case, stale local address in the promotion case).

## Files changed (in `src-1780/C3DBridge/`)

- `Program.cs` — version string only.
- `PrinterAddressFallback.cs` — `UploadAddresses()` + `HostPart()`; `AttemptAddresses(..., liveHost=null)`.
- `Printers/IPrinterAdapter.cs` — `string? LiveIp { get; }` with doc comment.
- `Printers/BambuAdapter.cs` — `LiveIp` from `_lastReportAddress`; `UploadFileAsync` rewritten over `UploadAddresses`; `FtpCacheExistsAsync`, `FetchReportWithWaitAsync`, `PublishCommandAsync` pass `LiveIp`.
- `Printers/SnapmakerAdapter.cs` — `LiveIp` from `_lastMoonrakerBase`; `AttemptBases`, `AttemptHostsDescription`, `SendMoonrakerAsync` pass `LiveIp`.
- `Printers/GenericAdapter.cs` — `LiveIp => null`.
- `IpReconciler.cs` — live-address comparison, promotion case, `hasLiveReport` guard, `reportOldIp` fix, doc comment.
- `MachineConfigSync.cs` — serial-matched remote IP learned as second address.
- `DeviceConfigSync.cs` — loop restructured; pulled row `ip` learned as second address when serial-matched and differing.
- `FarmPoller.cs` — IP-fallback matches accept `LiveIp` (AMS safety, dispatch, `ResolveAdapter`, `ResolveControlAdapter`).
- `Worker.cs` — `ApplyOwnership` accepts the live address.
- `SelfTest.cs` — reachability check passes `LiveIp`; details name the answering host / list tried addresses.

## Harness results

- **New `ip-auto-fix-harness`: 38 passed, 0 failed.** Covers: `UploadAddresses` order + port stripping + dedupe; `AttemptAddresses` with live host; real `UploadFileAsync` targeting .127 in exactly 1 curl call and never touching .125; fall-through to second address (4 calls: 3× exit 28 on .125, then success on .127); all-fail honest failure (6 calls); rescan promotion (config .125 → .127, exact F.2 tuple old .125 new .127, verify called at .127); stale-record move; unverified = no move + config untouched; no-move-when-agree; `ResolveControlAdapter` by stale IP, by live IP only after a report, by name first.
- **Full regression suite (`run-all-harnesses.sh`, 14 harnesses): 907 passed, 1 failed.** The one failure is `H15c Snapmaker no URLs -> LastSnapshotError no_snapshot_source` in plate-harness — **pre-existing**: it fails identically on the 1779 baseline (147 passed, 1 failed there), on a Snapmaker snapshot-URL path this build does not touch. Not a regression; left as-is for a separate fix.
- Regression-harness maintenance in this build (copied harnesses, not product code): the two fake adapters that implement `IPrinterAdapter` gained the new member (`wake-recovery-harness` `FakeAdapter.LiveIp`, `access-code-persist-harness` `ThrowingAdapter.LiveIp` — the latter did not compile until fixed); the stale `2026.1129.1779` version assertions in the copied harnesses were updated to 1780 (historical feature comments, e.g. plate-harness "1779: ReadPlateMetadata", left alone). The ftps-retry-harness sed-pattern caution from the build notes is resolved: re-run passes 17/17.
- **dotnet build (Release, `~/.dotnet/dotnet` 8.0.428): 0 warnings, 0 errors.**

## Deploy notes (for the deployer, not done here)

Standard bridge deploy: stop via `schtasks /End`, confirm 0 `C3DBridge` processes before installing, install in-process with `&` plus `-InstallDir`/`-SourceDir`, restart via `schtasks /End` + `/Run` (scheduled task "C3D Print Bridge", as Admin — never as SYSTEM, DPAPI key), and verify the installed version from the self-test header / the log line `[machine-config] This bridge is 2026.1130.1780-ip-auto-fix`. **Before deploying, copy the old bridge.log and any failed-slices folders off the PC first** — a deploy wipes both. Needs dashboard 0312 (staged alongside) for the dashboard side of the convergence; the bridge side works standalone (live-first upload + promotion) but the stored addresses only converge end-to-end with 0312 serving the live IP.
