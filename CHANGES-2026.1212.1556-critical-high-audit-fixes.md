# 2026.1212.1556-critical-high-audit-fixes

Critical/high audit fixes on 2026.1212.1536-collar-cancel-ack-dispatch. Package only, NOT deployed.

## Dashboard
1. reset_job_to_queued clears bridge_started.
2. Per-printer reservation: a pending job reserves its printer IP; same-run dispatch (assignment pick + confirmed-job dispatch) never double-dispatches that printer.
3. Same-run dispatch respects recovery_next_at (guard in dispatch_confirmed_job_to_own_printer + same-run loop skip); drop and cancel clear recovery_attempt/recovery_next_at/recovery_signature.
4. Orphan pending (no start dispatch entry): first sighting stamps pending_orphan_seen_at (dispatch race guard), still orphaned after 60s reverts to queued.
7. Auto-reset OFF save when already OFF is a no-op: no re-drop, no duplicate cancel_reset_ladder (transition-only side effects + queue dedupe).
8. Stale cancel_reset_ladder ack with no pending cancel is ignored (no acked_at stamp, no confirmed record).
10. Same-run dispatch iterates order_queue_ready_first: ready order jobs before replenish/stock.

## Bridge
A. UpdateSupervisor.ParseManifest accepts the dashboard's /?rest_route= download_path form (exact route only), not just /wp-json/.
B. Update preempt blocks farm sends: TryStartFarmJobAsync entry + pre-claim recheck (hold update-preempting), ready jobs per-job recheck before and after download.
C. Cancellation propagates: curl download/delete/upload/list, MQTT publish (no next-address republish on cancel), FTPS upload host loop, farm cache check. OperationCanceledException with caller token cancelled rethrows; connect-timeout OCE remains a plain failure.
D. List ladder: no built-in rung after 421/congestion/timeout (noMoreRungs); explicit-FTPS fallback no longer triggers on exit 56 (56 is congestion, not TLS failure) on any ladder; congestion guard uses IsCongestion (exit-code aware).
E. Curl delete: explicit FTPS uses port 21; DELE path unescaped (FTP command, not URL).
F. Send gate released only after _activeFarm/_active set on success (failure releases in finally); _sendingFarm.TryAdd honored (duplicate launch releases gate, holds send-in-flight).
G. Reset-ladder state shared across A/B slots (symlinked, seeded) with atomic persist (temp+move resolving the symlink target) and mutations under the persist gate; FTPS silence/curl-broken state also shared. Health LastTickUtc/LastFarmPollUtc stamp only on Sec success. Install-ready guard resets on decline (no handler, tray busy/exiting), callback failure, and install-start failure so the next cycle retries.

## Checks
- Real-class harness harness-2026.1212.1556-critical-high-audit-fixes.php: 30/30. Prior 1536 harness: 29/29.
- php lint 223/223 clean; dup-scan PASS; contract 50/50; version-sync PASS.
- dotnet build Release: 0 errors (pre-existing warnings only).
