# 2026.1212.0758-ab-update-supervisor (Dec 12, 2026)

Marlena approved: consistent updates = read-only update API
(bridge pulls), A/B slots, separate supervisor. Farm API
stays read/write. On 2026.1212.0752-update-check-unwedge.

Dashboard:
- GET /bridge/update/manifest?channel= — signed desired-state
  manifest {manifest_version, channel, desired_version,
  sha256, size, download_path, auto_update,
  supervisor_protocol, published_at, notes,
  signing_public_key, signature}, ETag/304 cheap poll.
  ECDSA P-256 DER signature over canonical field lines;
  keypair generated once into encrypted secrets store.
- GET /bridge/update/manifest/download — repeatable Bearer
  download of current desired version only (no token burn).
- POST /bridge/update/status — write-only status
  (slot/desired/current added; pending + up_to_date statuses).
  Answer carries no instruction.
- Heartbeat/status extra bridge_desired_version.
- "Update now" = publish desired version; rollback =
  publish older (history rollback button). Legacy §Y
  check/command/report kept for pre-migration bridges.

Bridge:
- UpdateSupervisor.cs: pinned separate process
  (--update-supervisor), 5-min task, single-flight lock
  (15-min stale), manifest pull 15s, signature + TOFU pin
  verify, desired-state decision (any difference installs;
  busy/auto-off = pending with exact reason), download
  180s + size/SHA-256 verify, inactive slot build via
  installer -SlotDir while bridge runs, busy re-check,
  junction switch, 2-min health gate (version+tick+
  heartbeat), auto-rollback to previous slot on failure.
  Every step bounded + reported; status write best-effort.
- Installer: -SlotDir slot-only build (no stop/tasks/
  slicers/firewall/start); step 4c migration on normal
  install (state/ shared symlinks, supervisor pin,
  update-state.json, supervisor task).
- Legacy notifier never installs once update-state.json
  exists (supervisor owns installs).

Contract §Y.2 in CONTRACT.md + CONTRACT.json, both copies.
Checks: dotnet 0 errors, PHP lint 222 clean, contract
50/50 explicit paths, version-sync PASS, harness
ab-update-supervisor 22/22 incl. PHP-signed manifest
verifying in C#. Not live-tested; migration + first
supervisor switch still owed live proof.
