# Bridge 2026.1206.1803-queue-clearing — CHANGES

## What was asked

The queue-clearing fix job (fix plan:
`goals/shipping-dashboard-with-auto-rate-shopping/hidden_files/queue-clearing-fix-plan-2026-12-06.md`,
bridge diagnosis under "IMPLEMENTATION — PIVOT"): six bridge bugs
blocking the stuck alphabet-stamps job (farm_1796524934_4081) plus
the "Any color" contract, the P2S camera code fix, and the
filament_override promotion to a named property. The scope grew
in flight from live evidence on Dec 6: the 0372 picker test
(10:05) proved the override works and moved the blocker to FTPS;
Marlena's 10:06/10:10/10:11/10:12/10:13 rules added never-mix-types,
supports, the other plate as the any/any case, and the U1 RFID
duplicate-claim fix; the FTPS/schannel exit-35 failure was then
elevated to the TOP blocker ("get the P2S printing / idle printers
= lost money"). Dashboard 0373 lands in parallel; the bridge side
is this build. Do NOT deploy from this doc — the parent
commits/pushes after the contract check passes, and Marlena
deploys via Get updates.

## The fixes (bridge only, no dashboard change)

### 1. AMS gate — REVERTED, left exactly as 1802 (live evidence)

The plan's B1 said FarmPoller.cs:1221-1226 hard-returns before
TryAutoRemap, so a genuinely-mismatched job can never be
AMS-confirmed and never reaches the remap/override step. The
Dec 6, 10:05 live evidence refutes that: setting the override on
the alphabet job cleared the auto-remap hold, file_parsed landed
09:57:46, and the bridge attempted dispatch 09:57:58. The
dashboard's `ams_confirmed` is set by its own live-slots verdict
and a confirmation once made stands on later pushes even when
the match later breaks, and the job reached the remap step 9+
times in 1802 (every auto-remap refusal is AFTER the gate). The
gate never blocked this job. The deferral fix built in the first
pass was REMOVED: the gate call site is restored to the original
else-if chain with a comment recording why it stands, and the
`ShouldDeferAmsGateHold` static is gone. Harness section A now
pins the gate UNCHANGED (A1 unconfirmed + gate ON holds, A2
confirmed passes, A3 gate OFF passes, A4 the deferral method
does not exist). Do not re-"fix" B1 without new live evidence
that the gate blocks a job.

### 2. LiveHeadForJob + nearest-colour naming (item 2 / B2, item 4)

`Safety.LiveHeadForJob` resolved colours through a fixed table
only (White→FFFFFF), so the U1's live white E2DEDB and the U1
toolhead 2's PETG #1B5E20 (dark green, hue ~124°) both read as
"no name anywhere" and a job wanting them matched nothing. Fix:
`AutoRemap.ColorNameForHex` is the fallback (same table the
dashboard uses), and `ColorNameByHue` now names a green hue
sector (70–170° → "Green") — nearest-colour BY HUE, not a
per-hex table entry, so ANY green hex names Green. "Green" is a
colour name the dashboard already uses (stocked product colours,
order colours); the bridge adopts it for matching only. Yellow
(35–70), orange (15–35) and purple (260–345) stay unmapped —
no other sector without a live case. Scoping (unchanged): the
name fallback applies to 6-digit hexes only; 8-digit RRGGBBAA
stays incomparable for name-vs-hex (the 1771 pin), while
hex-vs-hex still ignores alpha. `Safety.ColorNameForValue`
gains `"green" => "Green"` so a job wanting Green counts as
Green. Harness B1–B9 (E2DEDB white + 8-digit pin) and new
B10–B13 (#1B5E20 → Green; green job matches the green tray;
green does not take a red tray; yellow still unmapped).
Interdependency: bridge-side Green naming only unblocks a green
job if the dashboard ALSO names #1B5E20 Green for its own
verdict — the dashboard half runs in parallel; the coordinator
must confirm it lands.

### 3. Slicer access-violation retry + evidence preservation (item 3)

`SliceEngine.TryCompleteAsync` retries once when the slicer
exits -1073741819 (0xC0000005, `AccessViolationExitCode`) on
attempt 1, and `ClassifyError` names it. The installer restores
`failed-slices` + `bridge.log` from `$preserveApp` after a
successful publish, and the updater gains a pre-stop
`--backup-log` step that aborts the update if the backup fails;
the installer's fallback backup version is now parsed from the
source Program.cs. The full crash-retry path cannot be driven
on Linux (a process cannot exit with -1073741819 here); the
harness pins the retry predicate + ClassifyError naming
instead (section C).

### 4. "Tool remap refused:" reaches the dashboard (item 4)

`FarmPoller.cs:1678-1680` logged `planReason` only. The
`planReason` is now captured into `toolRemapRefusal`, and the
file-tool hold reason is composed by the new testable static
`ComposeFileToolHoldReason` (tool-gate reason + live-head note
+ refusal appended). `GcodeToolRemap.RefusalPrefix =
"Tool remap refused: "`. Harness section D.

### 5. Per-toolhead nozzle merge (item 5)

A partial nozzle map overwrote the full map wholesale. Fix:
`SnapmakerAdapter.MergeNozzleDiameters` (used by
`QueryNozzleDiametersAsync` cache update and
`LogNozzleChanges`) and the Worker overlay
(Worker.cs:1268-1270) merge per toolhead. An empty fresh map
still returns empty (preserves "unknown when unreadable").
Ground truth (Marlena, Nov 23 — NOT hardcoded): T0 0.2mm,
T1–T3 0.4mm. Harness section E. B5 is NOT the same root as the
RFID stale read (item 12): the filament cache replaces
wholesale (`KeepFilament` assigns, never merges), so the stale
identity comes from the printer's own report, not from a
bridge-side merge.

### 6. Unknown sliced_for holds (item 6)

A file with a blank `sliced_for` was dispatched cross-brand
anyway. New testable statics `InferSlicedFileBrand(decl)`
(slicer contains "snapmaker"/"bambu"; else PrinterModel brand
words or whole-token model match: U1/J1/A250/A350/A150 →
snapmaker; P2S/X2D/X1C/X1/P1S/P1P/A1/A1Mini → bambu; plain
OrcaSlicer with no model → null) and
`UnknownSlicedForHoldReason(job, decl, printerType)` (hold key
`sliced-for-unknown`, only when `sliced_for` is blank, the
origin is inferable, the target brand is bambu/snapmaker, and
origin ≠ target), called after the file-tool gate,
`!isBambuPlate && gates.Slice`. Harness section F.

### 7. filament_override is a named FarmJob property (item 7)

`Models.cs`: `[JsonPropertyName("filament_override")]
public Dictionary<string, JsonElement>? FilamentOverrideJson`.
`FilamentOverrides` reads the named property first, extension
data second (older payloads still work); `HasFilamentOverrideField`
counts the named property only when non-empty. Consequence: the
contract check FAILS with exactly one problem for this field
until the parent adds `filament_override` to `bridge_reads` in
the dashboard CONTRACT.json — `dashboard_serves` already lists
it and 0373 serves it. Harness section I (named property +
extension-data fallback + end-to-end map [2,0] on the alphabet
plate).

### 8. "Any color" (item 8)

Random picks, matching type, more than two allowed, all
different colours, stable once made for a dispatch (Marlena,
Dec 6, 09:31). `AutoRemap.Remap` is two passes: named positions
first with the existing tiered matching (recording claimed
colour keys from the picked trays' ACTUAL colours), then "any"
positions in two sub-passes — (2a) every "any" position whose
operator claim or cached pick is still eligible takes it (all
still-eligible claims/cached picks restored BEFORE any fresh
random pick, so one position's re-resolution can never steal
another position's still-valid cached tray — found by harness
G9), (2b) still-unresolved positions pick randomly among the
still-free trays. Eligibility: material match, tray not already
taken, colour key not already claimed. Distinctness by colour
key = `ColorNameForHex` name when resolvable, else the raw
value lowercased. Failure text names the material only:
`filament position {pos} (any {Material}) has no free
{Material} tray` (positions 1-based in human text — see the
numbering rule below). Stability cache: static
`Dictionary<string, Dictionary<int,int>>` in FarmPoller keyed
by job id with a lock and 128-entry cap, consulted via an
OPTIONAL 5th `Remap` parameter `cachedAnyPicks`, updated from
`result.TrayMap` on success inside `TryAutoRemap`. The reason
line format is EXACTLY the dashboard's (parent correction Dec 6,
09:34, supersedes the brief's example): `position 0 (any PETG):
tray A3 (PETG White)`, one line per resolved "any" position,
positions 0-based — a machine token, already built and
harness-proven in the 0373 dashboard; do NOT change it. The
dashboard parses ONLY the started-report reason
(`remap_resolved_from_reason`) and renders it 1-based on the job
card. `ReportFileParseAsync` sends NO `reason` field. The
non-delegated started reason carries `autoRemapNote`; the
bed-watch monitor's started report used a FIXED reason with no
remap note, so bed-delegated Bambu jobs would never record
their resolution — fixed: `FarmActive` gained optional
`StartedNote` (precedent: `PrintedFromCache`), set at
registration from the remap note + autoRemapNote and prepended
in the monitor started report. Harness G1–G14 (4-position
distinct colours, named-first, dashboard-regex lines with
captured groups, stability across polls, re-resolve when a
picked tray vanishes, material-named hold, alphabet any/any,
capitalised "Any") and new O1–O2 (each "any" position resolves
within its OWN type on a mixed plate; distinctness still
applies across it).

### 9. P2S camera code fix (item 9)

`PrinterAddressFallback.CameraHosts` gains optional
`recordedHost` (order live, recorded, primary, second —
mirroring `AttemptAddresses`); `BambuAdapter.RecordedIp` is a
settable property fed into `CameraHosts()`; Worker sets it from
`MachineConfigSync.RecordedPrinters` via
`SelfTestRunner.ResolveRecordedIp` at both snapshot entry
points (`CaptureBedSnapshotsAsync` loop and `TrySnapshotAsync`
via a `SetRecordedIp` helper); the camera-host ladder is logged
(hosts only, never the access code) at the start of
`TryGrabRtspFrameAsync`. Source finding: `_cfg.Camera` is read
in exactly ONE place per adapter (`CameraAvailable = _cfg.Camera`)
and does NOT gate `CaptureBedSnapshotsAsync` or
`TryGetSnapshotAsync` / the RTSP grab — so the diagnosis's claim
(a) "camera=false means the Bed View path never runs for the
P2S" is NOT supported by the source; the flag only feeds
`camera_available`. The only "Bed View:" log lines are the
light-not-verified warning and route-missing warning, so "0 Bed
View lines" does not prove zero attempts. The real code
asymmetry: `CameraHosts` had 3 rungs while `AttemptAddresses`
(MQTT/FTPS/self-test) has 4 — it omitted the dashboard-recorded
address. RTSP URL: `rtsps://bblp:<code>@<host>:322/streaming/live/1`;
per-host 30s timeout; 10-min backoff after all hosts fail; HTTP
JPEG probe `http://<host>:6000/recording/JPG/snapshot.jpg`
(expected absent on P2S/X2D). Harness section H.

**Config change needed (separate, NOT made by this build):**
in `D:\C3D-Tools\Bridge\app\bridge-config.json` on 3d1PC, set
the P2S printer entry's `camera` to `true` (it is `false`;
the X2D's is `true`). That change needs Marlena's yes.

### 10. FTPS/schannel exit-35 — TOP blocker, raw capture (item B7)

Live evidence Dec 6: the alphabet dispatch at 09:57:58 failed
at the FTPS upload to the P2S — "curl FTPS upload failed (exit
35): schannel: next InitializeSecurityContext failed:
SEC_E_INVALID_TOKEN (0x80090308)". The IDENTICAL error has hit
many jobs on BOTH Bambus since Nov 25 (Towel-Holder X2D Nov 25,
Ryobi Collar P2S Nov 30, Ryobi Collar X2D Dec 4 23:13). Farm
success rate 21.8% (12 finished / 43 failed). Bridge 1800's
FTPS fix (IPv4-only sockets) covered the /cache LISTING, not
the upload path. The fresh alphabet job attempted live as a
second data point never materialised (Dec 6, 10:24: both create
routes broken on live 0372 — reprint nonce expired, the add-job
form has no submit button; no fresh job exists) — so the
second data point is still pending.

What this build does — capture, not a handshake fix (no fix is
justified until the capture shows which handshake dies):

SECOND DATA POINT (Dec 6, 10:48 — live, cloud-2 run): the fresh
alphabet job farm_1796571042_7751 was created 10:30:42, override
Red → PETG White set, AMS manually confirmed, dispatched
manually 10:44:54 (the bridge did not auto-dispatch for ~7 min
even fully green + AutoPrint ON — dispatch latency, noted for
the coordinator), file parsed 10:45:07, and the upload failed
10:45:18 with the IDENTICAL schannel SEC_E_INVALID_TOKEN exit
35. New job FAILED; P2S still IDLE; farm success rate now 21.4%
(12 finished / 44 failed). The failure is deterministic and
job-independent — the whole chain works except the FTPS upload.
The 10:45:18 failure ran on bridge 1802, which lacks this
build's capture; the NEXT failure will carry the raw trace.
Two corrections from the same run: the Add-job form is NOT
broken (Steps 4–6 and the Queue button appear once the library
file, colour AND both AMS trays are picked — the earlier run had
left filament 2 unpicked); only the Reprint-confirm nonce route
is broken. New dashboard-side bug for the coordinator: a
`pending_stale_revert` fired 2 seconds after job_sent claiming
the start was dispatched "300 minutes ago" — a bogus revert.

- `CurlFtps.UploadAsync`: verbose now on attempt 1 AND the
  final attempt (was final only), so the handshake trace exists
  even if the retry loop is interrupted.
- `UploadOnceAsync` gains a `logArgs` parameter (true on
  attempt 1); logs the redacted effective curl config as one
  pipe-joined line — redaction is a targeted replace on the
  user line only (password → `****`), NOT a blanket replace
  (a blanket replace could corrupt the log if the password
  collided with config text like "1.2").
- `ImplicitFtps.UploadAsync`: a `stage` variable is updated
  before each post-login step (TYPE I, PASV, data-channel TCP
  connect, data-channel TLS handshake, STOR, data transfer,
  upload completion reply); the catch now returns `FTPS upload
  via built-in uploader failed at {stage} ({Type}: {Message})`.
- `UploadFileAsync`: `firstReason` now appends the built-in
  rung's reason to the curl reason (`curl.Reason + ";
  built-in uploader: " + implicitResult.Reason`); the
  curl-missing branch is unchanged (returns the implicit
  reason alone).
- `LogTlsTrace`: the trace is logged WHOLE when it fits
  (8 KiB) — a failed handshake trace is short, and the
  control-vs-data distinction lives in the EARLY lines
  (connection markers, FTP command sequence), which a
  tail-only log would cut. Only a long trace is tail-truncated
  (last 2000 chars, marked).

Source-level upload-vs-list comparison (read line by line,
documented in the `UploadFileAsync` doc comment): the "different
curl handle/config" hypothesis does NOT hold. Both paths call
`SelectCurlExeAsync` fresh (same binary/backend selection,
OpenSSL preferred, Schannel fallback), both set insecure +
ssl-reqd + tlsv1.2 + tls-max 1.2 + connect-timeout 30 +
max-time 300 + silent + show-error, both invoke curl with -K
and a temp config file. The IPv4-only setting (1800) is a .NET
TcpClient setting — it cannot apply to curl at all. No client
cert is configured on either path, so a missing-cert theory
fails too (the listing works without one). The ONLY curl-side
differences are the operation: the upload adds
ftp-create-dirs + upload-file + write-out and a
`/cache/<file>` URL; the list has neither and lists / or
/cache. The built-in rung is the same story: same
`ConnectAndLoginAsync`, then TYPE I + STOR (write) vs TYPE A +
LIST (read), same data-channel TLS setup. So when the listing
works and the upload fails with exit 35, the fault is in a
handshake the upload performs that the listing does not reach —
the verbose trace shows which one by its connection markers: a
failure before any FTP command is the CONTROL handshake; a
failure after PASV is the DATA handshake (curl reuses the
control session for it). 0x80090308 means the token the server
sent was invalid to schannel — read the trace for which of the
three it is: (a) the printer closed the connection (trace ends
with a receive failure / 0 bytes, no ServerHello); (b) the
printer sent a TLS alert (trace names the alert); (c) the
printer sent a handshake message schannel cannot parse (a
ServerHello is present but the next InitializeSecurityContext
fails on it). The live failure names the Schannel backend, so
no OpenSSL curl was found on the PC (`SelectCurlExeAsync`
probes PATH + System32 + Git dirs) — that alone is a finding
the trace's backend line confirms.

Harness: ftps-retry section 13 (new) — the built-in rung names
the data-channel TLS stage against the stub's
`FailDataHandshake` fault injection; a control-connect failure
names its stage; the adapter's returned reason names BOTH rungs
(curl exit 35 + built-in stage). Four older ftps-retry checks
were updated for the intentional B7 behavior (verbose on
attempts 1 and 3, not final-only; the trace line carries its
char count and is logged twice per failed upload).

### 11. Position numbering — DECIDED (consolidated scope, item 3/4)

Wire positions are 0-based; every HUMAN-facing label is 1-based
on both sides. The structured remap token
`position N (any PETG): tray A3 (PETG White)` STAYS 0-based —
it is a machine token, already built and harness-proven in the
0373 dashboard; do NOT change it, the dashboard renders it
1-based. But the bridge's human error/hold text MUST use
1-based (live "filament position 1 (PETG Red)" becomes
"filament position 2"). Converted: `AutoRemap.Remap`
MissingDetail strings (out-of-range position, undeclared
position, no-tray hold, any no-free-tray hold); the FarmPoller
override-failure hold lines; `CrossTypeOverrideRefusal`;
`BambuAdapter.BuildH2MappingMulti` refusals (missing tray,
out-of-range tray); the `ApplyOverrides` note line. Machine
tokens stay 0-based (`Remap` `lines`, the remap reason lines).
`RemapResult.FailedPosition` stays the 0-based wire position
(callers add 1 when they render it). Message construction names
ONE consistent source: the bridge NEVER field-merges override
material with file colour — `ApplyOverrides` replaces the WHOLE
(material, colour) pair, and `ParseOverrides` requires BOTH
material and colour non-blank or the entry is skipped entirely.
The live "PETG Red" read as a mix because the PLATE itself
disagrees with the LIBRARY file (see item 12), not because the
bridge mixed sources; the FarmPoller hold names both sources
explicitly ("your colour override says X (file says Y)").
Harness J1–J6; the auto-remap harness B8/B9/B20 and the
filament-override harness B2/B8/C2 expectations were updated to
the new 1-based human text (machine-token assertions unchanged).

### 12. Source of truth for filament types + file_parsed filaments (item 1a/1b)

Verified from source (corrects the parent's "bridge reads
basematerials" framing): the bridge NEVER reads basematerials
as a primary source (grep: zero hits for "basematerials" in
bridge source except the inspection fallback below). The bridge
reads filament types from:
- Slice inspection (`Inspect3mf`): `project_settings.config`
  `filament_type` (authoritative) → `model_settings.config` →
  `<basematerials>` in the root 3dmodel.model ONLY when the
  configs gave nothing ("the config list, when present, stays
  authoritative and is never overwritten by the bases").
- Dispatch remap (`ReadPlateFilaments`): the sliced plate's
  G-code header `filament_type` / `filament_colour`
  (Metadata/plate_1.gcode), written by the slicer from the
  slice presets.
- Nozzle mapping: `project_settings.config` `filament_map` /
  `physical_extruder_map` only — never `filament_type`.

The alphabet job's PLA-vs-PETG disagreement is exactly this:
the library file's basematerials say PETG White/Black while its
project_settings says PLA/PLA (the Dec 3 fix updated
basematerials but never project_settings) — the dashboard reads
project_settings (PLA), the bridge reads the plate header the
slicer wrote from PETG presets (PETG). Neither side is "wrong"
about its own read; the file is internally inconsistent, and
the repair (Route A to PETG White/Black, rewriting all three
places consistently) is a live step, not a code change. Note
the slice-time consequence: `ResolvePresets` gives slot 1 the
job's preset regardless of the recorded type, and a later slot
whose recorded family differs from the job preset's family gets
a preset from the presets folder matching that family — so a
fresh slice of the current alphabet file would put a PLA preset
on slot 2 (or fail honestly if no PLA preset exists); the live
plate's PETG/PETG header is inconsistent with a fresh slice of
the current file, so the plate predates something or was sliced
by another route (not determinable from bridge source).

New: `ReportFileParseAsync` now sends `file_filaments` (one
"Material #HEX" entry per position in file order, e.g. "PETG
#FFFFFF, PETG #000000", "" when none declared) plus
`file_filaments_source` ("G-code header
filament_type/filament_colour, in file order"), formatted by
the new internal static `DashboardClient.FormatFileFilaments`
(harness-pinned, section L). The dashboard half (read the two
new keys, compare with the library file's project_settings,
flag the disagreement) is the coordinator's 0373 side. Contract
addition needed (parent's): the two keys on POST farm/job-report
+ the dashboard handler `rest_job_report` must read them.

### 13. Never mix filament types (Marlena Dec 6, 10:10/10:11)

Model positions in one plate/job must never end up mixed types
(never one PETG + one PLA). "Any" is COLOUR-ONLY within the
position's declared (file) type — resolution filters by type
first, then picks a random colour; an "Any" position's type is
not user-changeable to a different type (harness O1–O2: each
"any" position on a mixed plate resolves within its OWN type;
distinctness still applies across the plate). An override to a
different type is REFUSED at remap/send — the bridge is the
last gate before plastic. New testable static
`FarmPoller.CrossTypeOverrideRefusal(declaredFile,
usedPositions, overrides)`, called in `TryAutoRemap` before
`ApplyOverrides`: compared on the material BASE via
`Safety.MaterialsMatch` (so "PLA SnapSpeed" vs "PLA" is the
same type), per USED position only, and only where the file
declares a material — a blank file material cannot prove a
change, so it is not refused here (the remap's own type filter
still applies). "Any" overrides are checked too: an "any" whose
material differs from the file's is a type change, refused with
the same reason instead of failing later as "no free tray"
(which would misname the problem). The refusal names the
position 1-based and both sources. Route A (a file change,
whole-plate uniform) is the only path to change a plate's type.
Harness K1–K7.

### 14. Supports — the only exception, only when intentional (Marlena Dec 6, 10:11/10:12/10:13)

A support structure may use a different filament type ONLY if
(a) the FILE defines it, or (b) the user deliberately selects
it (explicit flag on the job). Never automatic, never by
default, never by auto-remap, never by an Any pick, never by
fallback. If neither, supports use the model's type.

- File-defined: `Inspect3mf.Inspection` now carries
  `SupportFilament` (0-based index), `SupportInterfaceFilament`
  and `FilamentIsSupport` (per-filament flags), read from
  Metadata/project_settings.config (same settings dict as the
  filament lists). Verified readable in the alphabet file:
  support_filament=0, support_interface_filament=0,
  filament_is_support 0,0, enable_support=1 — supports use
  filament 0, the model type; nothing different is defined.
  Side fix found while wiring this: `enable_support` parses as
  a boolean now accepting the Bambu 1/0 spelling as well as
  true/false — before, `bool.TryParse("1")` returned false and
  every Bambu file reported supports as unknown.
- Wire (slice jobs): `SliceJob` gains `support_material`,
  `support_color` ('any' allowed) and `support_explicit`
  (bool), named `[JsonPropertyName]` properties. Contract
  addition needed (parent's): the three keys on GET
  farm/slice-jobs (the dashboard must serve them).
- Slice-time honoring: new testable static
  `SliceFilamentResolver.EffectiveSupportMaterial` — explicit
  choice first (a blank explicit material fails honestly,
  never guessed), then the file's support type (the material
  at the file's support_filament index — NEVER flattened back
  to the model type), otherwise the model type (the job
  preset's family). `SlicePoller` applies it after
  `FillUnrecordedMaterials` and before `ResolvePresets`: the
  file-defined type is ALREADY in the materials list (a
  recorded support slot keeps its own material, and
  `ResolvePresets` resolves a preset for it), so only an
  EXPLICIT choice rewrites a slot here, and only when that
  support slot is on this plate (an explicit choice for a
  support slot not on this plate is logged and ignored). The
  effective support material + source are logged. The slice
  service path (`SliceService`) takes explicit preset lists
  from its caller and does not go through this resolution —
  noted as a follow-up, not wired here.
- `support_color` never changes a slice preset (colour never
  changes slice properties) — it is carried on the slice job
  for the dispatch-time tray match. The dispatch-time 'any'
  for a support position needs a farm-job wire field the
  parent has not specified; the slice job carries the value
  and logs it, but no farm-job mechanism is invented here.
- Auto-map already maps each used position by its own
  material (type-first), so a support position in the plate is
  mapped like any other used position once the slice honors
  its type. Harness M1–M11 (resolution precedence, wire
  round-trip, inspection read of both the alphabet file and a
  PLA-support file, end-to-end flow into the resolution).

### 15. U1 RFID duplicate claim (Marlena Dec 6, 10:06 — Nov 29 plan, never built)

Rule, using the RFID tag UID, not just material+colour — with
one hard data limit: **the bridge does NOT have tag UIDs.**
`SnapmakerAdapter.ParseU1Filament` reads `print_task_config`
(filament_type, filament_color_rgba, filament_exist,
filament_sub_type, filament_vendor) and `filament_detect.info[]`
(RFID cross-check: MAIN_TYPE + RGB_1 ONLY). NO tag UID is parsed
anywhere for the U1; `AmsSlot.TagUid` is never set on the U1
path. No Nov 29 RFID plan file and no filament_detect payload
captures exist in the workspace — whether Moonraker's
`filament_detect.info[]` even HAS a UID field is unknown from
source and needs a live payload capture on the PC. Bambu AMS
trays DO carry TagUid (Models.cs, DashboardClient.cs sends
`tag_uid` per tray) — the dashboard already carries tag_uid per
slot IF the bridge sends it; the U1 path sends none.

What IS implemented, on tag PRESENCE (the only signal in
source): in `ParseU1Filament`, per-channel tag presence from
`filament_detect.info[].MAIN_TYPE` ("NONE"/blank = no tag). For
each pair of loaded slots with the same material+colour, if
EXACTLY ONE is tagged → duplicate conflict: the untagged head
inherited the tagged head's identity (a stale RFID read) — one
physical spool cannot be in two heads. Both tagged with the
same identity, and both untagged with the same identity, are
genuine duplicates and NEVER hold (different spools of the same
filament are normal — same as the Dec 5 AMS duplicate rule).
The conflict rides in `AmsState.Detail` (which the status push
sends to the dashboard as `ams.detail`, so the dashboard can
hold on it naming both toolheads) AND as the returned
disagreement when no per-channel disagreement exists (so it is
logged through the existing cross-check channel). The slots are
still reported as the printer states them — a conflict is a
report, not a refusal. Live case verified in harness: U1 T2
(slot 3, red generic PLA, no tag) vs T3 (slot 4, white RFID
Snapmaker spool), both reporting "PLA SnapSpeed White" →
conflict naming slots 3 and 4 + "stale RFID". Harness N1–N7
(live case, detail carries it, slots still reported, both
untagged / both tagged / different colours / no filament_detect
all fail open). The power-cycle remains the on-site clearing
step; the fix only stops the system believing the lie in the
meantime. Split (dashboard hold vs bridge serve) is the
coordinator's call once both sides report what data exists —
the bridge now SERVES the conflict in `ams.detail`; the
dashboard half (hold on it) is the coordinator's 0373 side.

## Other plate = any/any case (Marlena Dec 6, 10:10)

Plate 1 (farm_1796524934_4081, holder) tests the override path
and was retrying live with the white override. The OTHER plate
of the same alphabet-stamps model tests the any/any path. Its
job ID is NOT in any workspace record — the parent supplies it
from the live board. Do not guess an ID; treat it as the
any/any verification case once identified. Harness G13 covers
the alphabet any/any resolution (two different PETG colours)
on the plate fixture.

## Deviations from the plan (with reasons)

- **B1 reverted** (see §1): live evidence Dec 6, 10:05 proves
  the override path already works through the gate.
- **B2 is nearest-colour naming, not a table extension** (see
  §2): the live #1B5E20 case has no table entry by design; the
  green hue sector names any green hex.
- **Numbering changed mid-build** (see §11): the parent's
  consolidated decision — wire 0-based, human 1-based, remap
  token 0-based — supersedes the brief's 0-based hold text.
  Harness expectations in auto-remap (B8/B9/B20/D7) and
  filament-override (B2/B8/C2) were updated to the new human
  text; machine-token assertions are untouched.
- **B7 is capture, not a handshake fix** (see §10): no fix is
  justified until the capture shows which handshake dies; the
  source-level upload-vs-list comparison refutes the "different
  handle/config" hypothesis.
- **file_parsed carries the plate header's filaments** (see
  §12): the parent asked whether the report carries filament
  types — it did not; it now does (two new keys). The bridge's
  source of truth is the plate G-code header, not basematerials.
- **Supports: slice-time only for the explicit/file paths**
  (see §14): `support_color` is carried, not applied at slice
  time (colour never changes a preset); the dispatch-time 'any'
  for supports needs a farm-job wire field not yet specified.
  The slice service path is not wired (it takes explicit preset
  lists from its caller).
- **RFID: tag presence, not UID** (see §15): no UID exists in
  the data the bridge reads; the "same UID on two heads" half
  of the rule cannot be built until a live payload capture
  shows whether Moonraker exposes a UID field.

## Verification

- Build clean: `dotnet build -c Release` succeeds, 0 errors,
  1 pre-existing warning (CS8602 at FarmPoller.cs:1280, an
  untouched original line).
- New harness `harness/queue-clearing-harness/`: **104 passed,
  0 failed** (sections A–O: gate pinned unchanged; E2DEDB white
  + Green naming; AV-retry predicate; refusal in the hold
  reason; nozzle merge; unknown-sliced_for; "any" random/distinct/
  stable/re-resolve/material-named holds + dashboard-regex lines;
  camera ladder; named filament_override; 1-based human numbering
  + 0-based machine token; cross-type refusal; file_parsed
  filaments; supports resolution + inspection read; RFID duplicate
  claim; "any" never mixes types).
- ftps-retry harness: **49 passed, 1 failed** (version pin
  only) — includes the new section 13 (B7 stage capture + both
  rungs in the returned reason).
- Full regression suite (`regression-1803.log`): **1816 passed,
  26 failed**. Per harness: ams-material 37/1, auto-remap 85/0,
  bed-clear-recheck NO FOOTER exit=1, farm-firmware 22/0,
  filament-override 32/1, ftps-retry 49/1, g1 NO FOOTER exit=134,
  g4 39/0, g7 27/0 (4 skipped), gate-toggles 73/5, gcode-tool-remap
  74/1, install-slicers 116/3, live-color-reslice 89/1,
  manual-filament-sync 26/1, mqtt-recovery 98/0, optimizations
  49/1, plate 162/2, printer-controls 223/1 (its footer reads
  "FAILURES: 1 of 224" — the runner reports NO FOOTER because
  the footer format differs; the harness itself completed),
  queue-clearing 104/0, serial-camera-fix 41/1, slice-quantity
  136/0, slice-service 129/0, thermal 43/1, two-filament-slice
  70/1, updater-install-location 36/2, wake-recovery 48/1,
  watchdog 8/2. All 26 failures are version pins or the
  stash-verified pre-existing set from the first 1803 pass
  (gate-toggles 4 non-pin + plate D14 verified identical on the
  stashed 1802 tree then; the per-harness counts are identical
  to that pass, so the set is unchanged — no re-verification
  run, per Marlena's "verify once" rule). Zero regressions from
  1803 changes. bed-clear-recheck's build failure is structural
  (its csproj HintPath points at the frozen
  C3DBridge-2026.1203.1794-colormatch DLL, which no longer
  exists on disk — do NOT touch frozen-DLL pins); g1 crashes
  the same way it did in 1802.
- Contract check (against the 0373 dashboard tree, live bridge
  source): **29 passed, 3 failed** — exactly the three
  parent-owned additions: (1) `filament_override` →
  `bridge_reads` for GET farm/jobs; (2) `file_filaments` +
  `file_filaments_source` on POST farm/job-report (+ the
  dashboard handler `rest_job_report` must read them);
  (3) `support_material` + `support_color` + `support_explicit`
  on GET farm/slice-jobs. The check must NOT be re-run against
  the default (stale 0163) dashboard tree — it crashes on a
  missing file; always pass `--bridge-src` and
  `--dashboard-src` explicitly.

## Files changed

- `src/C3DBridge/Program.cs` — version `2026.1206.1803-queue-clearing`.
- `src/C3DBridge/AutoRemap.cs` — Green hue sector; `ColorNameForValue`
  green; 1-based MissingDetail + override note; two-pass "any"
  (from the first pass).
- `src/C3DBridge/FarmPoller.cs` — gate restored (B1 revert);
  `CrossTypeOverrideRefusal` + call site; 1-based hold lines.
- `src/C3DBridge/Models.cs` — named `FilamentOverrideJson`;
  `SliceJob` support_material/support_color/support_explicit.
- `src/C3DBridge/Safety.cs` — Green in `ColorNameForValue`
  (from the first pass).
- `src/C3DBridge/DashboardClient.cs` — `file_filaments` /
  `file_filaments_source` in `ReportFileParseAsync` +
  `FormatFileFilaments` static.
- `src/C3DBridge/Inspect3mf.cs` — support fields on
  `Inspection`; enable_support accepts the Bambu 1/0 spelling.
- `src/C3DBridge/SliceFilamentResolver.cs` —
  `EffectiveSupportMaterial`.
- `src/C3DBridge/SlicePoller.cs` — effective-support wiring
  (explicit > file > model) before `ResolvePresets`.
- `src/C3DBridge/PrinterAddressFallback.cs` — `CameraHosts`
  recorded rung (first pass).
- `src/C3DBridge/Printers/BambuAdapter.cs` — B7 capture
  (verbose attempt 1, redacted args log, whole-trace log,
  built-in stage naming, both-rungs reason, upload-vs-list doc);
  `RecordedIp`; 1-based H2 refusals.
- `src/C3DBridge/Printers/SnapmakerAdapter.cs` — per-toolhead
  nozzle merge; RFID duplicate-claim detection in
  `ParseU1Filament`.
- `src/C3DBridge/SliceEngine.cs` — AV retry (first pass).
- `src/C3DBridge/Updater.cs` — log backup before stop (first pass).
- `src/C3DBridge/Worker.cs` — nozzle overlay; recorded-IP feed
  (first pass).
- `Install-C3DBridge.ps1` — preserve failed-slices + log
  (first pass).
- Harness (not committed): `harness/queue-clearing-harness/`
  (new, sections A–O), `harness/ftps-retry-harness/` (section 13
  + 4 updated B7 expectations), `harness/auto-remap-harness/`
  (B8/B9/B20/D7 expectations updated), `harness/filament-override-harness/`
  (B2/B8/C2 expectations updated).
- Pre-existing uncommitted changes folded in from before this
  build (per the fix plan): `M CONTRACT.md` (0372 prose
  updates) and `M harness/thermal-harness/Program.cs` (version
  pin) — the parent's call at commit time, not this build's.

## What could NOT be verified without the live PC

- The full AV crash-retry path (a Linux process cannot exit
  with -1073741819); only the predicate + naming are pinned.
- Live camera addresses (the recorded rung needs the live
  dashboard record + the P2S config change).
- Live alphabet-job behaviour (the override path, the any/any
  other plate once its job ID is known, the FTPS handshake
  after the B7 capture lands).
- Whether Moonraker exposes a U1 tag UID (needs a live
  `filament_detect.info[]` payload capture).
- The second FTPS data point HAS arrived (Dec 6, 10:48,
  farm_1796571042_7751, identical exit 35 at 10:45:18) and
  confirms the failure is deterministic — but it ran on bridge
  1802, which lacks the B7 capture, so the WHICH-handshake
  question still awaits the first failure on 1803.
