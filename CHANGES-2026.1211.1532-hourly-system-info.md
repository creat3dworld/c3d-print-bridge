# Bridge 2026.1211.1532-hourly-system-info

Hourly system info in the `slice_machine` heartbeat/status block
(contract §D.4).

- Hardware is no longer probed once and cached forever (`Lazy`).
  A thread-safe expiring cache (`MachineInfo.ExpiringCache<T>`,
  injected clock + collector for tests) re-enumerates at most
  once an hour: CPU, GPU/display adapters (registry display
  class), RAM, OS, and ALL fixed ready drives present at that
  moment (`DriveInfo.GetDrives()`, dynamic — no hardcoded drive
  letters; a drive added/removed mid-run appears/disappears at
  the next refresh without a bridge restart).
- New `slice_machine` fields: `drives` — array of
  `{ drive, total_bytes, free_bytes }` (drive label as
  enumerated, e.g. `C:`) — and `system_info_updated_at`
  (Unix seconds, when the snapshot was collected). Legacy
  `storage` aggregate string is kept, derived from the same
  snapshot so the two never disagree.
- Every other device class already re-enumerates within the
  hour and is unchanged: local printers on their 5-minute
  background cache, slicers checked live on every heartbeat
  (`SlicersPresent` / `SlicerResolver`), so newly
  added/removed printers and slicers appear without a restart.
- A failed hourly refresh keeps the last good snapshot (its
  timestamp stays old, so the next heartbeat retries); one
  unreadable drive never hides the rest.
- CONTRACT.md §D.4 + CONTRACT.json `slice_machine_fields`
  updated (`drives`, `system_info_updated_at`; also
  `slicer_status`, already sent and already in the dashboard
  copy).

Verification: Release build clean (0 errors; pre-existing
NU1903/CS8602 warnings only);
`harness/hourly-system-info-harness` ALL PASS (cache expiry at
exactly 1h with injected clock, enumeration refresh
added/removed for drives/GPU/printer lists, one refresh under
32 concurrent Gets, stale-on-failure, drive filtering/
normalization, wire shape + timestamp, printer TTL ≤ 1h,
slicer live appear/disappear); contract check PASS against
the live bridge tree + dashboard
2026.1211.1532-hourly-system-info tree (incl. slice_machine
block). Not installed/restarted — ships via GitHub Get updates.
