CHANGES — C3D Bridge 2026.1207.0137-ftps-upload-nonblocking
============================================================
Date: 2026-12-07. On top of 2026.1206.2307-ftps-handshake.
Incident: the bridge wedged THREE times in one night on the
same step — the christmas-bell FTPS upload — and nothing
could print. Each time the bridge logged the curl Upload args
for the 5,117,562-byte plate (farm_1796618441_4407,
plate1.gcode.3mf → ftps://10.0.0.127:990/cache/plate1.gcode.3mf)
and then logged NOTHING for 10–12 minutes: no upload result,
no further poll lines, no health tick, process alive, until
the watchdog killed it. Instances: PID 45588 (log silent
00:42:58→00:55:00), PID 40844 (00:57:56→~01:07:52), PID 5668
(01:25:26→, Farm tab DOWN again 01:34:43, heartbeat stuck at
01:24:17). The wedge also burned the watchdog's whole
3-restart/hour budget: at 01:09:59 and 01:14:59 the watchdog
logged NEEDS-HUMAN ("bridge has never completed a health tick
and 3 restart(s) already used in the last hour (max 3)") and
refused to restart, leaving the farm down with no automatic
recovery until a manual restart at 01:22:26. The restarted
bridge retried christmas-bell twice (attempt 2 on a stale
dispatch, attempt 3 on a fresh dispatch with the white mapping
verified) and wedged a third time on the same upload.

DIAGNOSIS (proven, not guessed)
--------------------------------
1. PIPE DEADLOCK (root cause 1, code-read + harness proof).
   UploadOnceAsync and ListOnceAsync both did sequential
   `await StandardOutput.ReadToEndAsync(ct)` THEN
   `ReadToEndAsync(stderr)` THEN `WaitForExitAsync(ct)`.
   A verbose curl (attempt 1 is verbose) that floods stderr
   past the pipe buffer blocks writing stderr while the
   parent waits on stdout EOF — neither side proceeds.
   `ct` is the worker shutdown token (never fires in normal
   operation). curl's --max-time 300 cannot fire while curl
   is blocked in a write() to a full pipe (the timeout is
   only checked in curl's transfer loop). The other pollers
   (BlenderPoller, OcrPoller, LithophanePoller) already use
   concurrent stdout/stderr tasks + a timeout; the FTPS code
   was the outlier. Harness section 17 reproduces it: the
   old code never returns against a flood-stderr-hang stub.
2. UNBOUNDED RETRY LADDER (root cause 2, code-read +
   harness proof). 3 attempts × 300 s + an explicit-FTPS
   retry + a built-in rung whose ReadReplyAsync had NO
   timeout and whose data-transfer loops awaited on the
   shutdown token only. The health tick stamps only after
   the whole worker tick completes (Worker.cs), so a stalled
   send blocks the tick past the watchdog's 10-min grace and
   the bridge is restarted mid-upload. Harness section 18
   reproduces both shapes: silent-after-login and stalled
   mid-upload never return on the old code.
3. /cache LISTING EXIT 78 (root cause 3, proven empirically
   in the VM against a throwaway implicit-FTPS stub).
   ListOnceAsync requested ftps://host:990/cache with NO
   trailing slash. curl treats a slash-less FTP URL as a
   FILE and sends SIZE + RETR; the printer 550s it ("The
   file does not exist") and curl exits 78 — the exact live
   error on both Bambus (00:55:38, 00:56:10, 00:57:56).
   With the slash curl sends CWD + LIST and the listing
   works (exit 0). The stub's LIST handler ignores the path,
   which is why the harness never caught this. Harness
   section 19 proves it with real curl, including a
   no-RETR check on the curl rung itself (the end-to-end
   check alone passed on the old code because the built-in
   rung's LIST masked the curl failure).
4. "NEVER COMPLETED A HEALTH TICK" IS THE WEDGE'S
   FINGERPRINT, NOT A WATCHDOG BUG. The watchdog reads
   bridge-health.json's last_tick_utc (not bridge.log time,
   not process start — except a 10-min grace for a freshly
   started process). The bridge writes the file at startup
   with last_tick_utc null ("starting") and stamps it only
   on a COMPLETED tick. A first tick that wedges on the
   upload never stamps, so the watchdog reads a file with
   last_tick_utc null and correctly reports "never completed
   a health tick". The watchdog behaved correctly; the wedge
   is the cause. (bridge-health.json itself was reported
   absent from the PC after the manual restart — the code
   writes it at startup and every tick to
   D:\C3D-Tools\Bridge\app\bridge-health.json, so an
   absence means the write failed — grep "[health] WARNING"
   in bridge.log — or the check missed it. This build adds
   a startup log line stating the exact health path so the
   next check is unambiguous.)
5. THE PAUSE DOES NOT STOP THE BRIDGE'S RETRIES (separate
   finding, same night — NOT fixed by this build, needs a
   dashboard change). The bridge re-fetches the job list
   fresh every poll and dispatches purely on dispatch=start
   + status queued/pending; there is no paused flag on the
   wire (FarmJob has none, the contract has none). The pause
   applied to christmas-bell was the dashboard's back-burner
   / item_paused flag, which AutoPrint honours but rest_jobs
   does NOT serve to the bridge — so the bridge never sees
   it, and the 'start' dispatch from Dec 6 23:59 was never
   cleared (nothing clears a 'start' dispatch except the
   bridge reporting started/failed). The bridge retried
   correctly per its contract. Fix required on the dashboard:
   clearing the 'start' dispatch (or serving the
   back-burner/item_paused flag) when a job is paused.
   Attempt 2's "old orange #FF8040" is the same class of
   finding: the bridge reads job.Color (the STORED colour,
   orange) while the white lives in filament_override —
   TryAutoRemap DOES apply the override, and its refusal
   text names BOTH ("your colour override says PETG White
   (file says PETG #FF8040 orange) — has no live AMS tray
   holding it"), so the refusal means no live tray held the
   effective (white) filament at that moment — most plausibly
   the freshly restarted instance's AMS state had not yet
   been populated by MQTT pushes. Not a code bug; needs the
   bridge log lines around 01:23 to confirm which trays
   were live.
6. TWO UPLOAD DESCRIPTIONS FOR ONE ATTEMPT (reconciled).
   The 01:25:26.136/.137 "library christmas-bell.3mf to
   ftps://10.0.0.127/1:/" lines match NO bridge code: the
   bridge has exactly one upload-args log line
   (BambuAdapter.cs, UploadOnceAsync), no code constructs a
   data\library local path or a "/1:/" remote path, and the
   only FTPS upload entry points are the two UploadFileAsync
   call sites (farm + legacy), both temp-path → /cache/.
   The read-back (temp plate file → /cache/) is the farm
   path and is the wedging upload. The library/1:/ lines
   did not come from the bridge's FTPS upload code; the
   exact raw lines are needed to identify their source.
   The fix covers the blocking path regardless: every FTPS
   upload in the bridge now runs under a hard budget, and
   the farm send runs off the poll loop entirely.

THE FIX
-------
CurlFtps (Printers/BambuAdapter.cs):
- New RunCurlProcessAsync helper: BOTH stdout and stderr
  are drained concurrently from the start, and the wait is
  bounded by a wall-clock timeout independent of curl's own
  --max-time. On expiry the process tree is killed and the
  attempt fails with exit-code sentinel -2 and a timeout
  reason. A cancelled caller token still propagates.
- UploadOnceAsync takes a per-attempt timeout (120 s);
  ListOnceAsync takes one (60 s). UploadAsync carries a
  total budget (240 s, harness-overridable); per-attempt
  timeout = min(120 s, remaining budget); the explicit-FTPS
  retry runs only while budget remains and only on exit 35.
  ListAsync carries a total budget (180 s, overridable),
  shared by the curl attempts and the built-in rung.
- Directory-listing URLs get a trailing slash (curl URL
  only — the built-in rung sends LIST {path} explicitly).
  This fixes the live /cache exit 78.
ImplicitFtps (Printers/BambuAdapter.cs):
- ReadReplyAsync: 60 s per-reply timeout (TimeoutException
  naming the stall). ConnectWithTimeoutAsync and the TLS
  handshake timeout now throw TimeoutException with a clear
  message instead of a bare OperationCanceledException.
- UploadAsync/ListAsync carry a total budget (240 s / 180 s,
  overridable) via a linked token; a budget expiry returns
  a timeout reason naming the stage, a shutdown propagates.
  ConnectAndLoginAsync rethrows cancellation so the outer
  methods can tell a budget expiry from a shutdown.
BambuAdapter.UploadFileAsync: overall 10-min bound across
all hosts (stop before a host once 9 min have passed).
FarmPoller.cs — the send is NON-BLOCKING:
- The cache-check → upload → start region now runs on a
  background task (SendFarmJobInBackgroundAsync); the poll
  loop returns at once and the health tick keeps stamping
  while a send is in flight. _activeFarm/_startedFarm are
  ConcurrentDictionary; _sendingFarm guards against a
  second send for the same job (checked at the top of
  TryStartFarmJobAsync, silent while in flight).
- The background task owns the cache check, upload, start,
  cleanup and started bookkeeping, never throws (every
  failure is logged + reported, the in-flight marker is
  always cleared), and re-validates the job against the
  dashboard just before StartPrint (must still be queued /
  pending with dispatch=start) so a pause/cancel that lands
  mid-send is honoured. A re-validation that cannot confirm
  aborts the start without a failure report; the job stays
  queued and the next poll retries.
- Worker.BeginSend/EndSend bracket the background send, so
  an update install still waits it out.
Worker.cs: one startup log line stating the exact
bridge-health.json path (diagnostic for finding 4).
Legacy path note: Worker.ExecuteReadyJobsAsync still uploads
inline (bounded rungs are now its backstop); backgrounding
it is a follow-up, not this build.

VERIFICATION
------------
- Harness ftps-retry-harness: 97 passed, 0 failed (88 baseline + 2 section 17 + 4 section 18 + 3 section 19).
  Reproduction run (unfixed build): 90 passed, 3 failed —
  exactly the three wedge checks (17, 18a, 18b); section 19
  passed on the old code only because the built-in rung
  masked the curl RETR (the new no-RETR check closes that).
- Contract check vs live dashboard tree
  c3d-shipping-dashboard-2026.1207.0026-queue-manager-stuck-list:
  33/33 PASS.
- Build Release: 0 errors.

DEPLOY
------
Commit + push to GitHub main (creat3dworld/C3d-print-bridge);
the bridge self-updates on its next restart (the update check
runs at startup, before any upload attempt). No Action1
install. No dashboard change. The watchdog's restart budget
has freed up (the 00:25 restart aged out of the rolling
hour), so the bridge will keep restarting ~every 15 min and
wedging on christmas-bell until this build lands — the
restarted instance's startup update check is the delivery
path.
