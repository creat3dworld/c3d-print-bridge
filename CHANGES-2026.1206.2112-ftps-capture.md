CHANGES — C3D Bridge 2026.1206.2112-ftps-capture
================================================
Date: 2026-12-06. On top of 2026.1206.1811-serial-matching.
Incident: Dec 6, 2026 — the P2S's alphabet-stamps job failed 3x
on FTPS upload (09:57, 10:45, 11:14 EST, curl exit 35,
schannel SEC_E_INVALID_TOKEN 0x80090308), then was cancelled
by an operator. The FTPS handshake fix was to be built from
the 1803 capture — but the trace pull (Action1 read-only,
Dec 6 20:24–20:31) found the stored trace lines THEMSELVES
truncated: every line ended at "* Trying 10.0.0.127:990...",
and no 'Upload args' line existed at all.

FORENSICS (proven from the evidence, not guessed)
--------------------------------------------------
1. THE DEC 6 FAILURES RAN ON PRE-1803 CODE. Three independent
   proofs: (a) the trace lines use the 1799 format
   "[CurlFtps] TLS trace (upload):" with NO char count — 1803
   logs "(upload, N chars):"; (b) exactly 3 trace lines exist,
   one per failure — final-attempt-only verbose, the 1799
   behavior (1803 logs two per failed upload, attempts 1 and
   3); (c) zero 'Upload args' lines — added in 1803. The PC's
   08:01 update installed 1802 (backup chain: 1800 -> 1802 ->
   1806 at 13:22); 1803 was committed 11:10 UTC but was not
   the running build during the failures. The parent's premise
   that the failures were "post-1803" was wrong, and is
   corrected here.
2. THE STORED LINES ARE NOT TRUNCATED BY CODE — they are
   MULTI-LINE log entries. Program.Log writes the whole
   message; the first physical line ends at curl's first
   stderr line ("* Trying 10.0.0.127:990..." — the "..." is
   curl's own output). The full stderr (299 chars — it fits
   the 300-char Reason cap by ONE char) and the built-in
   rung's staged reason continue on the following physical
   lines in bridge.log. The Action1 grep only fetched
   pattern-matching lines, so the continuation lines were
   never retrieved.
3. THE 1803 CAPTURE IS NOT BROKEN — it simply was not live
   during those failures. The current live bridge (1811)
   already contains the whole-trace capture + Upload-args
   logging. The next failure WILL be captured in full.
4. FULLEST TRACE OBTAINABLE NOW (dashboard reason, complete
   at 299 chars): TCP connect succeeded; schannel failed to
   receive the handshake; SEC_E_INVALID_TOKEN (0x80090308);
   no FTP command exchanged, no TLS version negotiated — a
   CONTROL-channel handshake failure. It does NOT
   discriminate the three sub-cases (printer closed / TLS
   alert / unparsable ServerHello) because schannel swallows
   the server's bytes.
5. NO HANDSHAKE FIX IS BUILT IN THIS RELEASE. Building one
   from this evidence would be a guess, and the standing
   diagnosis rule forbids it. The harness header's "fault is
   in curl's Schannel backend" claim is NOT proven for these
   failures: it rests on Dec 4–5 listing failures, and the
   built-in rung's verdict — which would confirm or refute
   it — is still unfetched (it sits in the log's continuation
   lines). Two pieces of evidence are still owed before a
   handshake fix: (a) the ~10 lines after each both-rung line
   in bridge.log (the built-in rung's stage), via one
   follow-up Action1 pull; (b) whether listing (identical TLS
   config) succeeds live — self-test ftp_cache live test,
   still owed.

CHANGED FILES
-------------
- src/C3DBridge/Printers/BambuAdapter.cs
  - CurlFtps.OneLine (new, internal): flattens a multi-line
    string to ONE log line (newlines -> " | ", the convention
    the Upload-args line already uses). Used by LogTlsTrace,
    both failure Reasons, both catch paths, the both-rung
    combined reason, and the list combined log line.
  - LogTlsTrace: the trace is now flattened to one line, so
    the whole trace is retrievable by one pattern grep — the
    exact retrieval that failed on Dec 6. Whole-when-short
    (8 KiB) / tail-2000 rule and char count unchanged.
  - UploadOnceAsync + ListAsync failure Reasons: cap raised
    300 -> 2000 chars. The Dec 6 stderr was 299 chars — it
    fit by one char, and the SEC_E_INVALID_TOKEN suffix lives
    at the end; any longer failure lost its diagnostic tail.
    The dashboard stores the reason verbatim
    (c3d_bridge_errors option, no cap — verified in the 0382
    dashboard tree), so NO dashboard change is needed.
  - UploadFileAsync (BambuAdapter): the both-rung combined
    reason and the per-host log line are flattened, so the
    built-in rung's staged reason can never again hide on a
    continuation line.
- src/C3DBridge/Program.cs — version 2026.1206.2112-ftps-capture.
- harness/ftps-retry-harness/Program.cs (never committed):
  new section 14 (7 checks) + 3 new fake-curl modes
  (fail-35-multiline, fail-35-long, fail-35-longtrace) +
  OneLogLineContains helper + version pin updated (was
  stale at 1802 — the ftps harness's one failure in 1803).
- harness/printer-controls-harness/Program.cs,
  harness/failure-detection-harness/Program.cs (never
  committed): version pins updated to this build.
- harness/update-notify-harness/Program.cs (never
  committed): the "newer" fixtures (1812/1813/1814) are now
  DERIVED from the running version instead of hardcoded.
  This build found the staleness: with the running version
  at 2040, all 20 checks that advertised 1812/1813/1814 as
  "newer" failed, because 1812 sorts OLDER than 2040. Under
  the date+time version rule the running core moves on every
  build, so hardcoded fixtures go stale on the next build;
  deriving them (core HHMM +1/+2/+3, same-minute .1) means
  no future build has to re-pin them. 49 passed, 0 failed.
- harness/update-while-printing-harness/Program.cs (never
  committed): E1 version pin updated to this build (was
  stale at 1806). 31 passed, 0 failed.

HARNESS (harness/ftps-retry-harness/Program.cs)
------------------------------------------------
- 57 passed, 0 failed (was 49/1 in 1803 — the 1 was the
  stale version pin, fixed here). New section 14:
  multiline trace is one line (whole 5-line stderr on one
  console line with " | " separators); multiline reason is
  one line (no embedded newline, full text kept); long
  stderr (~1650 chars) keeps its tail past the old 300 cap;
  long trace (>8 KiB, multi-line) still tail-truncates with
  the marker, still one line, tail still holds the token;
  both-rung log line is one line (curl + built-in stage +
  "no more addresses" tail on the same line); both-rung
  returned reason is one line.
- NEGATIVE CONTROL (stash the BambuAdapter change, rebuild,
  run): 51 passed, 6 failed — all 6 section-14 flattening/
  cap checks fail on the old code (multiline trace, multiline
  reason, long-reason tail, longtrace, both-rung line,
  both-rung reason). The checks genuinely discriminate.
  Negative-control lesson recorded: the first pass of the
  longtrace + both-rung checks used SINGLE-LINE inputs and
  passed on old code too — the inputs were reworked to
  multi-line before the control was accepted. (Also recorded:
  this harness references the bridge DLL directly, NOT a
  ProjectReference — `dotnet run` alone does NOT rebuild the
  bridge; build src/C3DBridge Release FIRST, or the harness
  silently tests a stale DLL. That cost one confusing run.)
- Full regression suite: see regression-2112.log (failure
  set compared against the 1803 pre-existing set).
- Contract check (0382 dashboard tree, live bridge tree):
  33 passed, 0 failed.

LIVE TEST (owed after deploy — parent's Pass 3 + GitHub
Get updates only; NOT done in this build)
--------------------------------------------------------
1. Deploy via Get updates; confirm the bridge reports
   2026.1206.2112-ftps-capture with a fresh heartbeat.
2. Run a FRESH small job on the P2S (online, idle) — do
   NOT re-send the cancelled alphabet jobs (operator-
   cancelled; re-send needs Marlena's explicit go-ahead).
   The X2D is in maintenance + offline — do not use it.
3. Whether the upload succeeds or fails, pull the log and
   confirm: the TLS trace line is ONE line carrying the
   whole trace, the both-rung line is ONE line naming both
   rungs, and the dashboard reason is single-line and
   complete. If it fails again, the trace now carries the
   control-vs-data distinction, and the handshake fix is
   built from THAT trace.
4. ALSO OWED (separate Action1 pull, any time): the ~10
   lines after each Dec 6 both-rung line in bridge.log —
   the built-in rung's stage for the 09:57/10:45/11:14
   failures. That is the best unfetched discriminator for
   the handshake fix itself.
