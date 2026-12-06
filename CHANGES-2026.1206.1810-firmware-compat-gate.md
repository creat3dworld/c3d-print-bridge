# Bridge 2026.1206.1810-firmware-compat-gate — Firmware-push compatibility gate (bridge half)

**Version:** `2026.1206.1810-firmware-compat-gate`
**Base:** `f7fbd49` (bridge 2026.1206.1809-firmware-push)
**Scope:** bridge half only. Builds only — nothing installed on 3d1PC, no running print touched. The parent deploys. A parallel merge builds the dashboard half (0381-merged). Marlena's order, Dec 6, 14:07 (compatibility gate) and Dec 6, 14:10 (rollback).

## The rule (Marlena, Dec 6, 14:07)

"It won't try to push incompatible firmware from the dashboard to machines even if brand matches." Brand match alone is NEVER enough. Before any push, the bridge re-verifies model + variant + channel + file, and refuses an incompatible push even if the dashboard asked for it. UNKNOWN = REFUSE with a plain reason, never attempted on a guess.

## What changed

### Gate 6 — execution-time compatibility check (`FirmwarePushService.cs`)

The push service already had Gates 1–5 (version parse, already-on-version, idle, SSH reachability, eligibility). Gate 6 runs after Gate 5 (eligibility) and before any transport (SSH or firmware-config POST) — so a refused push never touches the printer at all.

Gate 6 checks, in order:

1. **Model** — `firmware_model` (new wire field, see below) must be non-empty and exactly `snapmaker-u1`. A wrong model (`bambu-p2s`) or a missing model is refused. Brand match is never enough.
2. **Channel** — the control channel must be `stable`, `testing`, or `develop`. Anything else (`nightly`) is refused.
3. **File host** — the URL must be a Paxx releases download (`github.com/paxx12-snapmaker-u1/SnapmakerU1-Extended-Firmware/releases/download/...`). The same filename on another host is refused.
4. **File name** — the filename must parse as a Paxx U1 asset: `^U1_(extended(?:-afc|-multiace)?)_([0-9]+\.[0-9]+\.[0-9]+-paxx12-(?:[0-9]+|develop-[0-9a-f]+))_upgrade\.bin$`. An unparseable name is refused.
5. **Variant** — the parsed profile (`extended`, `extended-afc`, `extended-multiace`) must equal the control profile. An -afc file for a plain-extended printer (and the reverse) is refused.
6. **Version** — the parsed version must equal the target version. A file whose version differs from the asked target is refused.

Every refusal reports `firmware_failed` with a plain reason (`"Refused: firmware model 'bambu-p2s' is not 'snapmaker-u1' — …"`) and `Runs == 0` — the transport never runs. The helpers are `TryParsePaxxAssetName` and `IsPaxxReleaseUrl`, the same rules as the dashboard's `parse_paxx_asset_name` and release-URL check.

### New wire field — `firmware_model` (`Models.cs`, `FarmPoller.cs`)

- `FarmControl` gains `[JsonPropertyName("firmware_model")] public string FirmwareModel { get; init; } = "";`.
- `HandleFirmwarePushControl` passes `control.FirmwareModel ?? ""` into the `FirmwarePushRequest`.
- `FirmwarePushRequest` gains a trailing optional `string FirmwareModel = ""` (optional so older call sites compile; a request omitting it is refused by Gate 6, never defaulted to a guess).

### Version bump (`Program.cs`)

Version `2026.1206.1810-firmware-compat-gate`.

## Files changed

- `src/C3DBridge/FirmwarePushService.cs` — Gate 6 + `TryParsePaxxAssetName` + `IsPaxxReleaseUrl` + `using System.Text.RegularExpressions;`.
- `src/C3DBridge/Models.cs` — `FarmControl.FirmwareModel`.
- `src/C3DBridge/FarmPoller.cs` — `HandleFirmwarePushControl` passes `FirmwareModel` through.
- `src/C3DBridge/Program.cs` — Version `2026.1206.1810-firmware-compat-gate`.
- `harness/firmware-push-harness/Program.cs` — real Paxx rolling URL as `TargetUrl` (was a fake `example.invalid` URL); new `TargetAfcUrl`; `TestRequest` extended with `profile`/`channel`/`model`/`rollout` params (defaults now `develop` / `snapmaker-u1`, was the non-contract value `rolling`); parser + host helper checks; Gate 6 service tests G1–G9 (see below); header version bumped to 1810.
- `harness/update-notify-harness/Program.cs` — version fixtures mechanically bumped (A1 → `2026.1206.1811-x`, A3 → same-core `2026.1206.1810-other-slug`, A5 → `2026.1206.1810.1`).
- `harness/printer-controls-harness/Program.cs` — version assertion bumped to 1810; capabilities count 26 → 27 (the 1809 build added `firmware_push` to `BridgeCapabilities` without updating this assertion — pre-existing failure on main, fixed here) + `firmware_push` added to the Contains checks.
- `harness/failure-detection-harness/Program.cs` — C1 version assertion + comment bumped to 1810.

## Harness results

`harness/firmware-push-harness/`: **108 passed, 0 failed** (was 89 — 19 new: 10 parser/host helper checks + 9 Gate 6 service tests).

- Parser: valid `extended` / `extended-afc` / `extended-multiace` names parse; rejects unknown profile, non-`.bin`, non-U1 prefix, empty name. Host check: accepts the Paxx releases-download URL, rejects the same filename on another host and a tag page.
- Gate 6 service tests (all assert `Runs == 0`, transport never runs): G1 wrong model (`bambu-p2s`) refused; G2 missing model refused; G3 wrong variant (extended-afc asked, plain extended file) refused; G4 reverse variant (afc file, extended asked) refused; G5 unknown target (file version vs asked `2.0.0-paxx12-99`) refused; G6 unparseable filename refused; G7 same filename on another host refused; G8 unknown channel (`nightly`) refused; G9 matching afc variant proceeds to transport (Runs == 1, `firmware_done`).

Regressions (all after the final build): **queue-clearing 104/104, u1-rfid-hardening 140/140, update-notify 49/49, printer-controls 224/224, failure-detection 39/39, slice-quantity 136/136, mqtt-recovery 98/98.**

Build: `dotnet build -c Release` — **0 errors**; 5 warnings (3 pre-existing SSH.NET NU1903 advisories + 1 pre-existing CS8602 at `FarmPoller.cs:1363`, a file line untouched by this build).

## Pre-existing failures in the wider harness set (verified identical on pristine 1809 main — NOT caused by this build)

A pristine copy of `f7fbd49` was built and the same harnesses run there; every failure below reproduces identically on 1809 main:

- `gate-toggles-harness`: 73 passed, 5 failed — version pin `2026.1203.1790-install-slicers`; two aux-nozzle/enforceAms-OFF cases; two wake-ON-while-printing cases.
- `watchdog-harness`: 8 passed, 2 failed — version pin `2026.1204.1800-ftps-fix`; health-file fields.
- `g1-cache-reprint-harness`: crashes at `Main` line 163 (same crash on 1809 main).
- `update-while-printing-harness`: 30 passed, 1 failed — version pin `2026.1206.1806-update-while-printing`.
- `ams-material-harness`, `ftps-retry-harness`, `gcode-tool-remap-harness`, `live-color-reslice-harness`: stale version pins (1790 / 1800 / 1772).
- `install-slicers-harness`: `CONTRACT.json dashboard_version_audited is 0326` (stale).
- `bed-clear-recheck-harness`: does not compile — its DLL `HintPath` points at `C3DBridge-2026.1203.1794-colormatch/...`, a directory that does not exist in this checkout.

These are owed as separate cleanup, not part of this build. The harnesses are untracked files in the repo (not in git), which is why the pristine comparison needed them copied in.

## Contract

New wire field `firmware_model` on the control-report must be listed in the canonical `build/CONTRACT.json` (dashboard merge, 0381) and the bridge copy synced to match exactly. The dashboard half adds it to the `record_control` validation (must be `snapmaker-u1`) and the control-report sender.

## Environment note

`/tmp` (512M tmpfs) is 100% full with other agents' scratch (`paxx-review` 255M, `qty-repro` 91M, …). It broke a `git archive` extraction mid-task; the pristine comparison was done from `~/workspace/.tmp-bridge1809/` instead (removed after). Not cleaned — the contents belong to other agents' work.

## Live checks owed (once deployed)

1. Push a matching Paxx .bin to an idle U1 — proceeds (Gate 6 passes, transport runs).
2. Push an -afc .bin to a plain-extended U1 — refused at the bridge with a plain reason, printer untouched.
3. Push with a wrong/missing model — refused at the bridge, transport never runs.
4. Dashboard-side: incompatible options greyed out with the reason; confirm re-checks and blocks; rollback of an older compatible version proceeds through the same path.
