C3DBridge 2026.1126.1767-ftps-upload-retry — BOUNDED FTPS UPLOAD RETRY
====================================================================================
Built: Nov 26, 2026. Supersedes 2026.1125.1766-remove-bed-check (rollback).
Rollback = 1766.
BUILD ONLY — NOT deployed. DEPLOY ORDER: 1766 FIRST (already built and
verified), then 1767. Do NOT bundle 1767 into 1766 (1766 is already
verified and zipped; rebuilding it invalidates that verification).
Parent deploys through the Action1 session on 3d1PC once the desktop
is back (remote screen was black as of Nov 26 08:26 — a cable was
unplugged; Marlena reconnected it 08:35): verify zip SHA + known-good
installer first; confirm ZERO C3DBridge processes before the install
AND before the restart; install with -InstallDir 'D:\C3D-Tools\Bridge'
-SourceDir 'D:\C3D-Tools\Bridge-Update\2026.1126.1767-ftps-upload-retry';
restart ONLY via schtasks /End then /Run "C3D Print Bridge" as Admin.
NO print. This build starts no print, buys nothing, and touches no
printer state by itself — it only retries a failed FTPS upload and
hardens the curl config. No live printer contact was made from this
VM at any point in this build.

SPEC — DIAGNOSIS FIRST (full evidence: SPEC-2026.1126.1767-ftps-upload-retry.md)
------------------------------------------------------------------------------
BASELINE VERIFIED: the source tree matches the shipped 1766 source zip
(C3DBridge-2026.1125.1766-remove-bed-check-source.zip, SHA-256
38779cbb14b031acc18911595269cc63ad4c82440d5eb2e499faa0b3b7649a9d)
exactly — diff exit 0 on src/ (bin/obj excluded) — before any 1767
change was made. This tree IS 1766 plus the changes below, nothing
else drifted.

PROBLEM (evidence, Nov 25–26, 2026 — FTPS diagnosis completed Nov 26
08:26 via Action1 Run Script, no bridge restart, no resend): both
Bambu printers' FTPS uploads failed the same way on Nov 25, and the
jobs failed with no re-queue.
- X2D (10.0.0.214), job farm_1795655884_4454 "Towel-Holder-Ribbed-155mm":
  20:20:01 plate filename repaired; 20:20:07 pre-send verification
  PASSED (plate valid: 5 filament(s), used [1], tray 0 PLA 161616);
  20:21:13 upload failed: curl FTPS upload failed (exit 28) /
  curl: (28) FTP response timeout.
- P2S (10.0.0.125), job farm_1795657732_5015 "Ryobi Stick Vacuum
  Mount": 20:58:59 plate repaired; 20:59:01 pre-send verification
  PASSED (plate valid: 4 filament(s), used [0], tray 2 PETG FFFFFF);
  21:00:02 upload failed with the same curl exit 28 / FTP response
  timeout.
- Pings from 3d1PC on Nov 26: both printers 4/4 replies, ~3 ms, 0% loss.
- (Timestamp correction: the dashboard's job_failed times 20:21:17 /
  21:00:06 are NOT the log lines; the log lines are 20:21:13 / 21:00:02.)

KNOWN: the files were fine and pre-send verification passed for both
jobs; both printers were reachable (ping clean at diagnosis time);
each upload failed ~60 s after verification passed (66 s X2D, 61 s
P2S) with curl's own exit 28 — curl exited by itself; the bridge did
NOT kill it (no CancelAfter / CreateLinkedTokenSource exists in
FarmPoller.cs, Worker.cs, or Program.cs, and a killed curl would have
produced an empty stderr, not the (28) message). The bridge attempted
the upload exactly ONCE (UploadFileAsync, BambuAdapter.cs ~1345: on
!curl.Ok it returns the failure immediately). No retry exists anywhere
in the upload path. The curl config sets NO timeout (user, insecure,
ftp-ssl, ftp-create-dirs, upload-file, url = ftps://host:990/...,
silent, show-error, write-out = %{size_upload}), so the ~60 s bound
is curl's own FTP response timeout firing on a stalled transfer.
curl CAN upload to these printers: proven live Nov 3, 2026 (90 MB via
curl succeeded where the built-in uploader failed). The "--ftp-ssl is
an insecure option" text is only a curl warning, not the cause.

NOT KNOWN (do not present as fact): why the transfer stalled on those
two occasions. The log gives no network, authentication, or file error
deeper than the timeout. Whether the stall was the printers' FTPS
service, the data connection (EPSV vs PASV), or the PC's network path.
Both printers failing the same way at different times points away from
a single-printer fault, but that is an inference, not proof.

FIX: bounded retry + curl config hardening, in CurlFtps only.
------------------------------------------------------------------------------
1. src/C3DBridge/Printers/BambuAdapter.cs — CurlFtps.UploadAsync
   now retries up to 3 attempts (MaxUploadAttempts = 3), fresh curl
   process each time, 5 s pause between attempts (RetryDelaySeconds
   = 5). The single-attempt body moved unchanged into private
   UploadOnceAsync. Each attempt is verified by the existing
   %{size_upload} check, so a retry can never fake success — a
   partial upload fails the size check and is retried, not accepted.
   The job fails only after the last attempt, with the last attempt's
   reason (the dashboard-facing reason text is unchanged in shape).
   Every failed attempt is logged with its duration and reason
   ("[CurlFtps] Upload attempt N of 3 failed after Xs: <reason>");
   a success after a retry logs one line ("Upload succeeded on
   attempt N of 3 after Xs"). A first-attempt success logs nothing
   extra — the caller's "[Bambu] Uploaded ..." line already records
   it. curl-missing is NOT retried: it returns immediately and the
   caller falls back to ImplicitFtps once, as before.
2. Curl config hardening (UploadOnceAsync AND ListAsync): ssl-reqd
   instead of ftp-ssl (require TLS — correct for implicit FTPS on
   port 990; removes the insecure-option warning), plus explicit
   connect-timeout = 30 and max-time = 300, so a stall is bounded
   and diagnosable instead of depending on curl's internal default.
3. --disable-epsv DELIBERATELY NOT INCLUDED. It is a hypothesis only:
   embedded FTP servers commonly mishandle EPSV and stall the data
   connection, and Bambu's server is a minimal embedded one — but
   EPSV is proven to work live (Nov 3, 2026: 90 MB via curl) and
   PASV against these printers is untested, so forcing PASV could
   regress the upload. The spec requires evidence of non-regression
   before including it, and no such evidence exists from this VM.
   It stays a follow-up to test live after deploy: if uploads still
   stall after 1767, try --disable-epsv as its own build; if a live
   test shows a regression, drop it, do not defend it.
4. No other behavior change. The ImplicitFtps fallback stays exactly
   as it is (curl-missing only — it is known to fail on current
   firmware for large files, so it must NOT become a fallback on curl
   failure). No wire/contract change (the upload is internal to the
   bridge). No job re-queue is added here — FAILED jobs having no
   re-queue control is a separate dashboard gap, out of scope.
5. src/C3DBridge/Program.cs
   - Version 2026.1125.1766-remove-bed-check ->
     2026.1126.1767-ftps-upload-retry.
6. harness/ftps-retry-harness/ (NEW) + version pins in
   plate / printer-controls / slice-quantity harnesses updated to
   1767 (header, banner, and version assertion only — no check
   logic changed; the 1766 gate-section comment in
   printer-controls-harness keeps its 1766 reference as history).
   The new harness tests the REAL CurlFtps.UploadAsync / ListAsync
   against a FAKE curl.exe on PATH (a shell script driven by a mode
   file: it fails with exit 28, prints a wrong size, or succeeds by
   printing the upload size, and dumps the -K config file it was
   given), plus the REAL BambuAdapter.UploadFileAsync curl-missing
   fallback against 127.0.0.1 (refused instantly). 17 checks:
   retry succeeds on the 2nd attempt (the Nov 25 shape) with
   exactly 2 calls and 1 pause; fails honestly after 3 attempts
   (exit 28 in the reason, exactly 3 calls, 2 pauses, both failed
   attempts logged); size mismatch still fails after 3 calls;
   first-attempt success makes exactly 1 call; ListAsync works and
   its config is hardened; curl-missing returns immediately (no
   retry) and UploadFileAsync falls back to ImplicitFtps once (its
   own connect-refused error surfaces, not "curl.exe not found",
   fast, no retry pauses).
7. CONTRACT.md: NOT re-synced (prose drift is two-way; the
   machine-readable CONTRACT.json is the authority). No contract
   change in this build — the upload is internal to the bridge. The
   contract check runs against the dashboard 0284 tree and must
   pass before the ship.

VERIFICATION (all on this VM, no printer, no dashboard, no network)
------------------------------------------------------------------------------
- dotnet build -c Release src/C3DBridge/C3DBridge.csproj (SDK
  ~/.dotnet/dotnet 8.0.428 — the system /usr/bin/dotnet 8.0.134
  lacks the WindowsDesktop targets and fails with MSB4019; use
  ~/.dotnet/dotnet): Build succeeded. 0 Warning(s), 0 Error(s).
- ftps-retry-harness (NEW): 17 passed, 0 failed (third run; see the
  transient note below). The harness itself builds with no warnings
  (a CA1416 warning on File.SetUnixFileMode was silenced with a
  pragma pair + comment — the call runs on the Linux VM only).
- TRANSIENT NOTE (not a code issue): the FIRST ftps-retry run was
  16/17 — curl-missing-falls-back-once failed with elapsed 82.4 s
  and "Connection reset by peer" from the loopback connect to
  127.0.0.1:990 (something briefly accepted on 127.0.0.1:990 and
  reset during the TLS handshake). A 30 s probe loop afterwards
  (60 connects) refused 60/60, ss showed no listener on 990, and
  two full re-runs passed 17/17 (28.9 s and 28.6 s). Environmental
  noise in the shared VM, not the bridge code — the fallback path
  itself is unchanged in this build.
- slice-quantity-harness: 79 passed, 0 failed.
- plate-harness: 147 passed, 1 failed. The 1 failure is H15c
  (Snapmaker no URLs -> LastSnapshotError no_snapshot_source) —
  PRE-EXISTING staleness, also failing in 1763, 1764, 1765, and 1766.
- printer-controls-harness: ALL PASS (194 checks).
- mqtt-recovery-harness: 98 passed, 0 failed.
- Contract check vs dashboard 0284
  (c3d-shipping-dashboard-2026.1126.0284-candy8-shipping-cap):
  30 passed, 0 failed. RESULT: PASS.
- Duplicate scan: UploadOnceAsync appears exactly twice in code
  (one definition, one call site) plus one comment mention;
  MaxUploadAttempts: one definition + 4 uses; RetryDelaySeconds:
  one definition + 1 use. "ftp-ssl" appears nowhere in live config
  anymore — only 2 comment mentions explaining the change.
  "ssl-reqd" is in exactly 2 config lines (upload + list).
  No TODOs added (the only TODO/FIXME/XXX/placeholder hits in the
  changed files are pre-existing doc mentions: "a placeholder: mode
  0 stops the run" and the "XXXX-XXXX" HMS code format examples).
  Changed source files vs the 1766 baseline: exactly
  BambuAdapter.cs, Program.cs.
- No PHP changed (bridge-only build); no PHP lint needed.

FIRST-USE CHECK AFTER DEPLOY (parent runs this; do not run as part
of the build)
------------------------------------------------------------------------------
1. Deploy 1766 FIRST, then 1767 (see header: zero processes,
   Admin-only /End + /Run, installer -InstallDir / -SourceDir).
   Confirm the new bridge self-test 10/10 and the version string
   in the header.
2. LIVE PROOF (the retry + config are only proven live): a real FTPS
   upload to a printer must succeed. The next Bambu print sent
   through the bridge is the test — watch the bridge log for the
   "[Bambu] Uploaded ..." line, and for any "[CurlFtps] Upload
   attempt N of 3 failed" lines (a stall that succeeds on retry
   proves the fix; a stall that fails 3 times is now diagnosable
   from the log alone — duration + reason per attempt).
3. Regression: if uploads now fail where they worked before
   (ssl-reqd / timeouts regressing a printer), report it — do NOT
   defend the config; the fallback is 1766.
4. EPSV follow-up: if uploads still stall after 1767, try
   --disable-epsv as its own build (hypothesis, untested — see
   Fix §3 above).
5. Regression: a job whose upload fails 3 times must still fail
   honestly (no fake success, no partial file accepted) — the
   size check is what enforces that.

SHIP — ZIP + DRIVE + README (verified)
------------------------------------------------------------------------------
- Zip: C3DBridge-2026.1126.1767-ftps-upload-retry-source.zip, 636,043 B,
  SHA-256 f320796b46abf3651a58b83e71bf7f0a2cc11c6f02219100ccae71e41526f4c5
  (56 files: top folder + src/C3DBridge + CONTRACT.md, no .ps1 files,
  no bin/obj; extracted copy diffs byte-identical to src/ + CONTRACT.md).
- Drive: "source code 3d" (1eI61RraAXf_f-aCm6trOwDWk45c8GVot),
  file ID 1HTt1xiLQDqwZBPIGNBp9cFH14oZkUF75. Verified against the
  Drive record: size 636,043 + MD5 55e5fc199100e48e28369494b7c9292f
  exact match to local. (Note: the Drive CLI files download returns
  only a download URI, never bytes, so verification was via the file
  record's size + MD5 — same method as the 1765/1766 zips.)
- README: dashboard build README updated with the 1767 entry at the
  top and uploaded to Drive (file 1uf7w5dsxGXnn0dB5Wmg1hodSZiXw84HZ;
  verified: size 244,876 + MD5 14dcc9594daeaed3e0f11281d91f6c4a exact
  match to local).
  The bridge zip is the companion to dashboard 0284, which is already
  live — no dashboard deploy rides with it. DEPLOY IS SEPARATE AND
  BLOCKED on the 3d1PC desktop (Drive web UI in Edge): deploy 1766
  first, then 1767.
