# Bridge 2026.1206.1811-serial-matching — Serial matching for controls (bridge half)

**Version:** `2026.1206.1811-serial-matching`
**Base:** `6384033` (bridge 2026.1206.1810-firmware-compat-gate; HEAD `aac0f19` is a docs-only contract sync)
**Scope:** bridge half only. Builds only — nothing installed on 3d1PC, no running print touched. The parent deploys. A parallel merge builds the dashboard half (it must send `printer_serial` on the control record).

## The problem

A lights control for the U1 was refused. The dashboard sends name `U1`, but the bridge-config name for that printer is its IP, `10.0.0.231` — so name resolution missed, the intent fell to the IP-only path, and the `lights` branch refuses IP-only matches ("the IP alone does not identify a farm printer"). The dashboard HAS the right identity for the printer — its serial-key — but the bridge never looked at it for controls.

## What "serial" means here

The adapter's `SerialKey`, NOT a hardware factory serial. Bambu = config serial; Snapmaker = learned Moonraker hostname when learned, else config serial (`SnapmakerAdapter.SerialKey`, `Printers/SnapmakerAdapter.cs:199`). For the U1 that is `lava` when learned (learned from Moonraker `/printer/info` `hostname`, persisted to bridge-config `moonraker_hostname`). The U1's factory serial is NOT the system's serial and is introduced nowhere.

## What changed

### New wire field — `printer_serial` (`Models.cs`)

- `FarmControl` gains `[JsonPropertyName("printer_serial")] public string PrinterSerial { get; init; } = "";` (CONTRACT.md §F.1: string, the serial-key, `''` when the dashboard sent none — an older dashboard record, or a dashboard that has no serial; never guessed).

### Serial index (`PrinterRegistry.cs`)

- `PrinterRegistry` gains a second index, `_bySerial`, keyed on the adapter's `SerialKey`, plus `FindBySerial(string serial)`. Normalization is `NormSerialKey` — trim + lowercase, the exact form `Worker.NormSerial` uses for the access-code-verify match (Worker.cs:444, :954).
- Adapters whose SerialKey is empty are SKIPPED — an empty key never matches anything (an unlearned U1 hostname + empty config serial matches no serial). On a serial collision the first adapter wins; a duplicate serial is a config error, never a reason to pick the later printer.
- `Reload()` rebuilds the serial index too (the Bambu runtime-code snapshot is by name and is unchanged).

### Resolution order (`FarmPoller.cs`)

- `ResolveControlAdapter` takes the serial as a new parameter; order is now serial-first (non-empty only), then name, then IP / live-IP fallback. It returns whether the match came by identity (name OR serial) — the tuple field is renamed `ByName` → `ByIdentity`.
- The `lights` branch accepts a serial match exactly like a name match; IP-only is still refused for lights with the same plain reason. Every other command keeps the IP fallback, unchanged.
- Job dispatch (`ResolveAdapter(FarmJob)`) is NOT changed — jobs carry no serial; out of scope.

### Audit of the other control branches

Only the `lights` branch ever read the identity flag — no other branch shares the IP-only refusal pattern, so nothing else was changed. Note, not changed: `lights_off` has NO identity guard at all (it executes on an IP-only match today, unlike `lights`). That asymmetry predates this build; tightening `lights_off` would be a behaviour change beyond this fix and is left for a separate decision.

### Version bump (`Program.cs`)

Version `2026.1206.1811-serial-matching`.

## Harness results

`harness/printer-controls-harness/`: **244 passed, 0 failed** (was 224 — 20 new serial-match checks).

- `FindBySerial`: `lava` finds the U1 (Moonraker hostname is the serial-key); case-insensitive (`LAVA`); trims whitespace; finds the P2S by its config serial `22E8AJ5C0900458`; empty / blank serial matches nothing; unknown serial matches nothing (no substitution).
- `ResolveControlAdapter`: U1 case — intent name `U1` mismatches configured name `10.0.0.231` but serial `lava` resolves by identity (lights accepts); P2S case — stale-IP name `10.0.0.125` mismatches but serial `22E8AJ5C0900458` resolves by identity; serial is tried first (serial `lava` wins over a matching name `P2S`); empty serial falls back to name, then IP, exactly as before; unknown serial blocks neither the name match nor the IP fallback; unknown serial + unknown name + unknown IP → no adapter; an adapter with an empty SerialKey (X2D, no serial configured) never matches a serial.
- `Reload()`: same config keeps the serial match; dropping the U1 drops its serial while the P2S serial survives.
- Wire: `FarmControl` deserializes `printer_serial` `lava`; absent → `''`.

Mechanical version-pin bumps (same convention as the 1810 build): `failure-detection-harness` C1 → 1811; `firmware-push-harness` header → 1811; `update-notify-harness` fixtures re-pinned for the running version (A1 → `2026.1206.1812-x`, A3 → same-core `2026.1206.1811-other-slug`, A5 → `2026.1206.1811.1`; C1/C2/C6/C7/C8/C9 → 1812, C3 → 1813, C3b → 1814).

Regressions (all after the final build): **queue-clearing 104/104, u1-rfid-hardening 140/140, update-notify 49/49, failure-detection 39/39, firmware-push 108/108, slice-quantity 136/136, mqtt-recovery 98/98.**

Build: `dotnet build -c Release` — **0 errors**; 5 warnings (3 pre-existing SSH.NET NU1903 advisories + 1 pre-existing CS8602 at `FarmPoller.cs:1363`, a file line untouched by this build).

## Contract

New wire field `printer_serial` on the control record must be listed in the canonical `build/CONTRACT.json` (dashboard merge) and the bridge copy synced to match exactly — the parent reconciles the contract copies after both builds report. The dashboard half adds it to the `record_control` sender (the serial-key the dashboard already has for the printer). The bridge copy of CONTRACT.md/JSON in this repo is NOT touched by this build.

## Live checks owed (once deployed)

1. Send a lights control for the U1 from the dashboard (name `U1`, serial `lava`) — accepted and the chamber light toggles, where it was refused before.
2. Send a lights control for the P2S with a stale-IP name — accepted by serial.
3. Send a lights control with an unknown serial and an unknown name — refused, reported failed, no substitution.
4. Dashboard-side: confirm the control record actually carries `printer_serial` for every printer that has one, and `''` for printers without (older records).
