# 2026.1212.0752-update-check-unwedge (Dec 12, 2026)

On 2026.1212.0728-dispatch-send-token. Fixes deploy blockers seen
07:32-07:51 EST: dashboard header still read old version, bridge
update report stuck 'checking' 16+ min, bridge stayed
2026.1211.2319-invoke-bounded-exitcode.

Root causes (code evidence):
1. Dashboard: plugin header Version bumped to
   2026.1212.0728-dispatch-send-token but C3D_SHIPPING_VERSION
   define left at 2026.1211.2249-backup-nonblocking. Both bumped
   now; build/tools/check-version-sync.py fails build on mismatch.
2. Bridge update check could sit on 'checking' with no outcome:
   - CheckForDashboardUpdateAsync rethrew HttpClient's own 15s
     timeout (TaskCanceledException, ct not cancelled): no GitHub
     fallback, no failed report, every cycle silently re-failed.
   - RunGhAsync had no timeout: hung gh held update-notify
     section gate forever on 2026.1211.2319 (no gate lease;
     lease landed in 2026.1212.0728 Supervisor).
   - Verified update waiting at install gate (slice/transfer
     running, slicer backlog) never reported: last report stayed
     'checking' with no reason.
Fixes: dashboard timeout = failed check + fallback; gh 15s
kill-tree; whole verify bounded 50s with failed report + 2-min
retry floor; gate-wait reports 'pending' with reason (dashboard
accepts pending); section gate lease kept from 2026.1212.0728.
All 2026.1212.0728-dispatch-send-token fixes kept.

Checks: dotnet Release 0 errors, PHP lint 222 clean, contract
50/50 explicit paths, version-sync PASS (fails old tree).
Not live-tested. NOTE: landing still rides the running
2026.1211.2319 updater — if it is gate-waiting on slicing it
lands when slicing idles or the 60-min stale-transfer bound
opens; this build prevents recurrence, it cannot unstick the
running process by itself.
