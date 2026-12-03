# CHANGES — Bridge 2026.1128.1774-bridge-slice-service

## What changed

A slice service inside the bridge (Marlena, Nov 28, 2026: "let's not use
theirs but match its features to a minimum. Build what we're missing and
icons as well."). An HTTP slice API on the LAN, behind the bridge's existing
API-key auth — upload STL/3MF/G-code, slice through the bridge's own slicer
CLIs, get G-code + a rendered model thumbnail + a per-slot gram plan back.
Our own code throughout: the AllMyPrinters slicer (AGPL-3.0) was studied for
behavior only (see `~/workspace/allmyprinters-research/code-analysis-2026-11-29.md`);
nothing was copied. The bridge keeps everything it already does — queue/
dispatch, AMS matching, G-code remap, real Bambu `.gcode.3mf` plates, U1
Moonraker flow. The slice service sits alongside, not replacing it.

### 1. New files

- **`SliceService.cs`** — HttpListener on LAN port **8092** by default
  (8090 is the AllMyPrinters agent, 8080 its slicer). Binds explicit IPs
  only (127.0.0.1 + primary LAN IPv4s, re-checked every 5 min for DHCP
  moves — no URL ACL needed). Auth is `X-C3D-Api-Key`, constant-time
  compared to the bridge's dashboard API key; no key stored → the service
  does not start and the bridge keeps running. Job store under
  `temp/slice-service/<svc-id>/`; oldest queued job first; one slicer at a
  time (shared gate with the dashboard poller); jobs deleted after 24 h
  (sweep every 10 min; a job left `slicing` at startup is marked
  `error: interrupted`).
- **`SliceEngine.cs`** — the shared slice execution core, extracted from
  `SlicePoller`: CLI args, process start, timeout, output verification.
  Both front-ends (dashboard poller + service) now slice through it, so
  the invocation can no longer drift apart. Retry ladder: invocation
  hygiene + out-of-range clamp (one retry, parsed from the slicer log)
  + U1 zero-temperature plate fill (below). `--skip-modified-gcodes` is
  passed on the Orca-family CLIs only (Bambu Studio excluded) — see the
  deploy note.
- **`ThumbnailRenderer.cs`** — G-code → compact per-layer polyline preview
  (PSV3) → Z-buffer rasterizer (front-top oblique view, −32° rotation,
  30° elevation, per-filament colors, directional light from
  front-left-top, edge darkening to 62%) → PNG + hand-rolled QOI encoders
  (no System.Drawing). The largest profile-spec PNG is injected into the
  plain G-code header in Orca format (`; thumbnail begin WxH <bytes>`,
  after `; HEADER_BLOCK_END`); a Bambu plate's bytes are never touched.
  Empty preview renders a centered dot, never a blank image. Default
  fallback color #FF6A14.
- **`FilamentMapper.cs`** — weighted auto-map of project filaments to live
  slots: weighted RGB distance sqrt(2ΔR² + 4ΔG² + 3ΔB²) + saturation
  penalty + **+1000** material-family mismatch + **+3000** slot already
  taken + **+200** empty slot; unknown color = max distance 765; a slot
  with no material is never suggested; ambiguity margin 50 (two scores
  within 50 → ambiguous, no slot picked — the "suggest" half to the
  dashboard's ambiguity-hold).
- **`Inspect3mf.cs`** — 3MF inspection before slicing: chosen plate only,
  objects + per-object/part extruders (part wins, default 1), painted
  supports/colors found by streaming the `.model` XML in 1 MB chunks,
  off-plate objects listed, 8 MB cap on config entries. A bare model 3MF
  (no configs) inspects as one plate, extruder 1 — not a failure. Only
  "not a zip" and "no objects on the chosen plate" fail. Real Orca/Bambu
  3MFs do not always list plate objects in `model_settings.config` — the
  membership then lives in `Metadata/plate_N.json` (`bbox_objects`), and
  the inspector reads that as a fallback (found by the harness against
  the real two-plate fixture).
- **`SlicerProfiles.cs`** — profile flattening via the `inherits` chain,
  bed dims / nozzles / pause-G-code from machine profiles, U1
  zero-temperature plate fill (fills the missing plate temp from the
  other PEI plate on a job-local copy, never a plate switch — 42 of 93 U1
  filaments in Orca 2.5.0 hit the 0 °C trap), expert-settings validation
  (unknown keys dropped + reported).

### 2. Endpoints (LAN only; `/health` and `/version` need no auth, the rest need the key)

- `GET /health` — version + queue depth only. `GET /version` —
  `{name, api: 1, version, features: [...], slicers: {configured}}`.
- `GET /machines`, `GET /printer-info?model=`, `GET /xdef?vendor=&machine=`
  — discovery from the bridge's configured presets dir (a missing presets
  dir is an empty list, never an error).
- `POST /slice-jobs` — raw body = model file (STL/3MF/G-code), settings as
  query params; 202 with an `svc-` id. Fail-fast 400 validation (unknown
  slicer, bad plate/quantity/target_tool, empty body, multi-tool G-code
  `gcode_multi`, printer mismatch naming both printers). A multi-filament
  3MF with no `filament_ids` waits in status `mapping` with the
  inspection's filament list.
- `POST /slice-jobs/{id}/map` — body `{"filament_ids":...}`, only in
  `mapping` status, printer must match. `GET /slice-jobs/{id}/suggest-map?printer=<name>`
  — weighted suggestion + ranked alternatives from live AMS state.
- `GET /slice-jobs`, `GET /slice-jobs/{id}` (status, plan, inspection,
  `x_dropped`, `plate_temp_filled`, thumbnail info), `GET /slice-jobs/{id}/gcode`
  (streams from disk), `GET /slice-jobs/{id}/thumbnail.png` +
  `/thumbnail.qoi`, `GET /slice-jobs/{id}/preview` (gzipped PSV3 binary).
  `DELETE /slice-jobs/{id}` — cancel, kills the slicer.
- Config: `slice_service_enabled` (default true), `slice_service_port`
  (default 8092), `slice_service_bind` (`loopback`|`lan`, default `lan`).

### 3. Gram plan + dashboard slice report

- The gram plan is parsed from the G-code footer (`filament used [g]` per
  extruder, falling back to the total on the first slot; 0 g entries
  dropped; same slot used by two filaments summed) — new
  `GcodeFileParser.BuildGramPlan`, in `GcodeParse.cs`.
- After a successful dashboard slice job, `SlicePoller` now renders the
  thumbnail, injects it into the reported G-code (plain G-code only;
  Bambu plates get the report field only, plate bytes untouched), and
  sends two new wire fields on the slice report (contract §E.2):
  `thumbnail_png_base64` (largest profile-spec PNG, capped at 1 MB —
  null over the cap) and `gram_plan` (list of
  `{slot, tool, grams, material, color}`).
- New contract §E.5 in the BRIDGE copy of CONTRACT.md defines the LAN API
  names. The dashboard build dir's CONTRACT.md/CONTRACT.json were NOT
  touched — the dashboard-side merge (reading the two new fields) is a
  later dashboard build.

### 4. SlicePoller refactor + Worker + self-test + installer

- `SlicePoller` now slices through `SliceEngine` (its slice-execution
  helpers are thin delegating wrappers so the existing harnesses keep
  compiling). Behavior changes, all intended per spec: per-job
  HOME/TMPDIR, U1 plate-temp fill for U1 targets, `--skip-modified-gcodes`
  on Orca-family CLIs.
- `Worker` constructs the service after the poller, starts it on the
  first loop tick (never throws), reports "busy" while either front-end
  slices, and rebuilds the service on config change only when it is not
  slicing.
- Self-test gains a slice-service check (live `GET /health` probe on
  127.0.0.1:{port}, 2 s timeout) — the live self-test grows by one check.
- Installer §3c adds a Windows Firewall rule for the slice port (Private
  profile, TCP inbound, the bridge exe; warn-and-continue on failure —
  the service still answers on loopback).

### 5. What is explicitly out of scope (unchanged from the spec)

No AllMyPrinters code; no JPEG/WebP encoders (JPG asks get PNG, the
response says so); no layer-slider 3D preview (the bridge returns PSV3
binary; the dashboard viewer is P3/P8); no model search/library/print log
(P8); no Obico/spaghetti detection; no Docker; no remote relay; no phone
pairing; no prime-tower spot retry (needs preset tower-position key
names, unverifiable in this VM — verify on 3d1PC first); no
scale-it-yourself; no 3MF→STL geometry fallback; no /ha bridge-API
redesign; no mock printer fleet; no P4 spool-ledger follow-up deltas; no
P7 fit check; no plate packager changes.

**Known gap, recorded not fixed:** `BambuPlatePackager` writes plate
JSON/config/MD5/G-code but NO plate PNGs (`plate_1.png`, `top_1.png`,
`pick_1.png`, `plate_1_small.png`, `thumbnail_file`/`top_file`/`pick_file`/
`pattern_bbox_file` entries) vs the code-analysis §2.1 step 3 reference
list — follow-up, do NOT change the packager in this build (farm-wide).

## Verification (Nov 29, 2026)

- **dotnet build: 0 warnings / 0 errors** (Release, net8.0-windows, SDK 8.0.428).
- **New harness `harness/slice-service-harness/`: 122/122 passed.** PSV3
  pack/unpack round-trip, non-blank 300×300 PNG + QOI round-trip through a
  test-only decoder, Z-buffer edge darkening, per-filament colors, header
  injection round-trip + existing-block-left-alone, auto-map cases (grey→
  black/white never blue; material beats exact-color mismatch; taken/empty
  penalties; unknown color = 765; no-material slot → null; ambiguity),
  3MF inspection (bare model, two-plate, non-zip fails, multi-filament),
  profile flattening + U1 fill on a copy with the shared preset untouched,
  gram plan cases, engine cases, and live HTTP end-to-end through a stub
  slicer (STL slice → done with `plate_temp_filled` true + gram plan
  12.5 g + PNG thumbnail + served G-code carrying the injected block;
  T2 target slice; G-code passthrough with 2-entry gram plan; two-phase
  mapping → suggest → bad map 400 → valid map → queued → done; DELETE
  cancels; retention sweep via reflection; auth 401s; validation 400s).
- **First harness run caught 2 real bugs, both fixed in the build:**
  (1) `Inspect3mf` failed real Orca 3MFs whose plates carry no `<object>`
  elements in `model_settings.config` — plate membership is in
  `Metadata/plate_N.json` (`bbox_objects`); the inspector now falls back
  to it. (2) `FinishSliceAsync` called the thumbnail injection BEFORE
  rendering thumbnails, so `thumbnail.png` did not exist yet and every
  slice silently served raw G-code; the order is now render-then-inject
  (the passthrough path already had the right order, and now also falls
  back to the raw input when injection returns null). The remaining
  first-run failures were harness expectations, corrected against the
  source: grey IS ambiguous (exactly equidistant from black and white —
  the hold working as designed), PSV3/gram-plan colors are bare hex
  (`FF0000`, no `#`), and the no-split gram fallback applies when there
  is NO split line, not when the split is all zeros.
- **Sandbox quirk found while testing (harness-only, not the service):**
  this VM redirects IPv6 TCP to its egress proxy, and .NET's default
  sockets are IPv6 dual-mode, so a plain `HttpClient` never reaches
  loopback here (curl/TcpClient use IPv4 and work). The harness client
  forces an explicit IPv4 socket per connect. On 3d1PC there is no such
  redirect.
- **Regressions vs the 1774 DLL:** gcode-tool-remap 74/75,
  live-color-reslice 89/90, ams-material 37/38, slice-quantity 79/79,
  optimizations 49/50. The four single failures are all the same pinned
  version-string expectation (`version is 2026.11xx… got
  2026.1128.1774-bridge-slice-service`) — expected, the version changed
  by design. (Two harnesses needed workspace-tree copies to run, since
  they resolve fixture/source paths relative to the repo tree; the
  checked-in harnesses were not edited.)
- **Contract check: 29/30 vs staged dashboard
  2026.1129.0298-phone-first-cards** — the single failure is
  `POST /wp-json/c3d-shipping/v1/farm/slice-report`, exactly the two
  expected keys (`thumbnail_png_base64`, `gram_plan`) the dashboard merge
  has not landed yet. Any other failure would have blocked the ship.
- **Dup scan clean** (no duplicate type declarations; no duplicate
  members within a file — the SlicePoller→SliceEngine delegation is
  intended, 15 call sites). **No TODOs / placeholders** in the new files.

## Deploy notes (for the parent / deploy step)

- **Code only — NOT deployed.** Bambu printers have long jobs running and
  the U1 is in maintenance mode (powered off for a head swap); nothing
  restarts the bridge. Deploy only on Marlena's word in a later turn.
- **First live slice on 3d1PC verifies `--skip-modified-gcodes`** for both
  front-ends: it is passed on Orca-family CLIs per the code analysis but
  is NOT yet proven against installed OrcaSlicer 2.5.1 / Snapmaker Orca
  2.4.1. If a slicer rejects it, the slice fails honestly with the
  slicer's own "unknown option" text and the fix is a one-line removal.
  **Back up the bridge log + failed-slices folders before the deploy**
  (the deploy wipes them).
- **Live test case after deploy:** `GET http://127.0.0.1:8092/health`
  answers 200 with the service running; a service slice of a real 3MF
  returns G-code + thumbnail + gram plan; the self-test gains one check
  (was 10/10 live). The installer adds the Private-profile firewall rule
  for port 8092; if it warns, the service still answers on loopback.
- **Dashboard merge owed (later dashboard build):** read
  `thumbnail_png_base64` + `gram_plan` on `farm/slice-report` — until
  then the contract check fails on exactly those two keys, by design.
- **Next bridge build after this one (sequencing, Nov 28):** the §F.4
  proactive re-scan by serial — the P2S moved flag needs the bridge to
  report the P2S serial at its new address (10.0.0.127); dashboard 0292
  is live but the flag does not appear yet because the bridge has not
  reported it.
