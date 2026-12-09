# Bridge 2026.1208.2247-u1control-p0-p6 — U1 Control findings, reimplemented in our own code

Marlena, Dec 8, 2026, 22:32 EST: "Okay build all that in our way." Implements the
prioritised P0–P6 findings from the U1 Control (bloodf/u1control v0.36.0, GPLv3)
code review (`~/workspace/goals/shipping-dashboard-with-auto-rate-shopping/hidden_files/u1control-code-review-2026-12-08.md`)
as PATTERNS reimplemented in our own C#. No U1 Control code was copied and none of
its files were vendored. Skip items from the review were NOT built: multiACE
preflight (no hardware), Orca plugin UI, pressure-advance matrix, remote screen,
time-lapse management.

## P0 — U1 e-stop fallback chain (SAFETY-CRITICAL)
`Printers/SnapmakerAdapter.cs` `EmergencyStopAsync` now tries, in order:
1. HTTP POST `/printer/emergency_stop` (previous behaviour, kept first so nothing
   changes if HTTP works),
2. one-shot WebSocket JSON-RPC `printer.emergency_stop` (new `WsCallAsync`),
3. M112 via `/printer/gcode/script` as a last resort.
The chain logs which step answered, so the first live e-stop shows which path
fired. LIVE TEST BLOCKED: the U1 (10.0.0.231:7125) and every printer are
unreachable from this VM, so no live e-stop test was possible here. Per Marlena's
Dec 8, 2026, 22:34 EST rule ("if you get stuck on anything skip it to the end
of the line"), the live test is deferred to after this build lands via Get
updates: test on an IDLE U1 only, never mid-print, and confirm the response.

## P1 — U1 time-left (RemainingSeconds)
`SnapmakerAdapter.cs` `GetStatusAsync` now reads `virtual_sdcard.file_path`,
`print_duration`, and `display_status.progress`. New `GetRemainingSecondsAsync`
fetches `/server/files/metadata` once per filename (cached; dropped when the
print ends or the file changes) and sets
`RemainingSeconds = ceil(estimated_time x (1 - file_progress) / 60) x 60`,
with fallbacks to M73 progress, then `print_duration x (1-p)/p`. No dashboard
change needed — the Farm tab already renders the field
(`DashboardClient.cs:914`, `FarmPoller.cs:946` already consume it). Verify on
the live Farm tab after the bridge update lands.

## P2 — Filament matching: CIEDE2000 + global-best-first
`FilamentMapper.cs` rewritten (164 → ~330 lines; `Suggest()` signature and
`MapSuggestion` shape unchanged, so `SliceService.cs`, `SliceFilamentResolver.cs`,
`Inspect3mf.cs`, `AutoRemap.cs` callers are unaffected):
- Weighted-RGB distance replaced with a from-the-standard C# reimplementation of
  CIEDE2000 (`ToLab()` sRGB → CIELAB D65, `DeltaE()`, `Ciede2000()` per Sharma,
  Wu and Dalal 2005, kL=kC=kH=1). Written from the standard's definition, not
  pasted from U1 Control's Python. Old saturation term gone — CIEDE2000's chroma
  handling covers it.
- `Suggest()` now scores all (filament, slot) pairs, sorts by score (filament
  index, then slot order break ties), assigns in that order, each filament and
  slot used at most once. An early filament can no longer steal a later one's
  exact match. Unassigned filaments (slots ran out) double their best slot,
  charged the taken penalty (old doubling rule preserved).
- Small same-family spelling penalty (+10 when families match but exact material
  strings differ, e.g. "PLA" vs "PLA+"), so exact type wins a colour tie.
- Penalties re-scaled to the CIEDE2000 0–~100 scale (white vs black = 100):
  MaterialMismatch 150, SameFamilySpelling 10, TakenSlot 500, EmptySlot 25,
  UnknownColorDistance 120, AmbiguityMargin 10 (same order as U1 Control's
  DELTA_E_NEAR = 15). Reasoning documented in the file header.
- Dashboard name-based matching untouched (bridge-side only).

## P3 — Spoolman via Moonraker proxy (bridge side)
New `SpoolmanClient.cs` (~640 lines, pure C#, no new packages):
- Proxy-first (`GET /server/spoolman/status` → `POST /server/spoolman/proxy`),
  direct REST fallback to `http://localhost:7912`.
- Binds by spool location `"<printer> T<n>"`; excludes other printers' spools.
- Books grams on finish via `PUT /spool/{id}/use`.
- `GetInventorySnapshotAsync` for Phase 1 read.
- `Models.cs` `BridgeConfig` gains `spoolman_enabled` (default false) and
  `spoolman_url` (default `http://localhost:7912`). `SnapmakerAdapter.cs` gains
  public `MoonrakerJsonAsync`. `Worker.cs` builds one client and assigns
  `_farmPoller.Spoolman`. `FarmPoller.cs` gains `Spoolman` property,
  `NoteTerminalUse` now async, `BookSpoolmanUseAsync`,
  `GetSpoolmanInventoryAsync`. `SpoolTracker.cs` untouched.
- OFF by default. No live Spoolman/U1 here to test against — first live run with
  `spoolman_enabled: true` should be watched in the bridge log for `[spoolman]`
  lines. Spoolman itself is NOT installed or exposed by this build; the
  dashboard does not write directly to Spoolman.

## P4 — Camera: stale-first-picture guard + unchanged-frame dedup
- `SnapmakerAdapter.cs`: `_monitorSessionStartedUtc` stamped when the keepalive
  WebSocket (re)connects; `TryGetSnapshotAsync` skips `monitor.jpg` within 20 s
  of (re)connect.
- `Worker.cs`: SHA-256 of the bed snapshot; skip `PushBedSnapshotAsync` when
  identical to the last pushed frame for that printer. Refresh requests still
  force a push; a skip is silent, not a failure.

## P6 — Small hardening (partial)
- API-key sanitisation (`SanitizeApiKey` strips whitespace/control chars, used
  in `AddAuthAsync` and `TryGetMoonrakerHostnameAsync`).
- No-redirect transport (`_http` now uses `HttpClientHandler
  { AllowAutoRedirect = false }`).
- DEFERRED, not built: `:80 → :7125` port fallback — it changes
  `PrinterAddressFallback.AttemptAddresses`, a shared harness-pinned helper used
  by many callers, and the U1 is on the standard 7125 port, so value is low vs
  regression risk. Slice thumbnail injection already uses temp+move (atomic);
  command-list gating already exists (`QueryGcodeHelpAsync`); the rest noted as
  already-covered or deferred.

## Verification
- `dotnet build -c Release`: 0 errors (4 pre-existing SSH.NET NU1903 warnings).
- Slice-service harness: 147 passed, 1 failed. The 1 failure is PRE-EXISTING
  and unrelated: "the engine gate is one slice at a time" (§6, SliceEngine) —
  the test expects a 1-slot gate but `SliceEngine.cs:48` as found is
  `new SemaphoreSlim(2, 2)`. `SliceEngine.cs` was NOT touched. Either the gate
  was widened to 2 deliberately and the test is stale, or the gate should be 1.
  Flagged for a follow-up decision; not changed in this build.
- All 21/21 FilamentMapper harness assertions pass, including ΔE pins
  (white-vs-black = 100, identical = 0), CIEDE2000-vs-redmean (red `#FF0000`
  picks tomato `#FF6347` ΔE 10.2 over orange `#FF8000` ΔE 21.2), the
  global-best steal case, doubling, spelling penalty, and all pre-existing
  checks.
- Contract check: 48/48 PASS (bridge vs dashboard 2026.1208.2241 tree).

## Companion dashboard build
P5 (warning-ID binding for the ambiguity hold) shipped as dashboard
`2026.1208.2241-ambiguity-warning-ids` (built, verified, uploaded to Drive;
deploy is a browser step). The valid-3MF auto-list gate and the
STL/G-code-to-3MF on-upload conversion (Marlena, Dec 8, 2026, 22:46 EST) are
being folded into that same dashboard build as one new version — see the
dashboard build README/CHANGES for that version when it lands.

## Install
Via GitHub Get updates only, never Action1. The UAC/Get-updates tap is Marlena's.
