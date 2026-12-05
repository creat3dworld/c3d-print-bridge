CHANGES — C3D Bridge 2026.1204.1799-ftps-fix
=============================================
Date: 2026-12-05. On top of 2026.1204.1798-aux-reach.
Incident: Dec 4, 2026, 23:13:38 EST — job
farm_1796434948_3279 (x1 Ryobi Stick Collar, PETG Black,
order 15-15510-16341) FAILED with curl exit 35,
schannel SEC_E_INVALID_TOKEN, on the FTPS upload to the
X2D (10.0.0.214). Same failure as the all-day self-test
ftp_cache x2 failures. First time it killed a real
dispatch.

ROOT CAUSE (most likely, corroborated — see SPEC §3):
curl on Windows negotiates TLS 1.3 by default through
schannel, and schannel's TLS 1.3 handshake fails with
SEC_E_INVALID_TOKEN against the printers' embedded TLS
servers. Every other TLS path in the bridge pins TLS
1.2 and works (MQTT, ImplicitFtps); curl was the one
unpinned path. What flipped it on Dec 4 daytime is not
provable from the VM (no curl-version or firmware-update
record); the fix is the same either way. Ruled out with
evidence: access code (TLS precedes auth), the 1797
update (failures predate it), the 1767 ssl-reqd change
(FTPS worked after it), a changed file (hash verified),
cache poisoning (the bridge caches no FTPS sessions;
each curl call is a fresh process).

CHANGED FILES
-------------
- src/C3DBridge/Printers/BambuAdapter.cs
  - CurlFtps.UploadOnceAsync: config gains "tlsv1.2"
    and "tls-max = 1.2" (pin exactly TLS 1.2); new
    `bool verbose` parameter — "verbose" appended to
    the config when true; a failed verbose attempt logs
    the redacted TLS trace.
  - CurlFtps.UploadAsync: calls LogCurlVersionOnceAsync
    after finding curl; passes verbose=true on the final
    attempt when an earlier attempt failed.
  - CurlFtps.ListAsync: config gains the same TLS 1.2
    pin; new `bool verbose` parameter; on an exit-35
    failure with no trace yet, one diagnostic verbose
    re-run (exit 28 is NOT re-run); original reason
    still returned.
  - New helpers: LogCurlVersionOnceAsync (logs
    `curl --version` once per process, 5 s timeout,
    best effort) and LogTlsTrace (redacted trace, tail
    2000 chars).
- src/C3DBridge/Program.cs
  - Version = "2026.1204.1799-ftps-fix".

DELIBERATELY NOT DONE: falling back to ImplicitFtps on
curl failure — the 1767 spec forbade it on evidence
(built-in uploader fails on current firmware for large
files; Nov 3, 90 MB via curl succeeded where built-in
failed). Revisit only with live evidence if the pin
fails.

HARNESS (harness/ftps-retry-harness/Program.cs)
------------------------------------------------
- Header + version pin updated to 1799.
- Fake curl: new modes always-fail-35 and
  fail-35-twice-then-ok (schannel SEC_E_INVALID_TOKEN
  line, exit 35); --version answered first (before
  count/mode), recorded in persistent version-calls.log
  that ResetFake never clears; calls.log now records
  argv per call.
- ConfigHardened now requires tlsv1.2 + tls-max = 1.2.
- New sections 7-9: TLS pin in all configs, verbose
  only on the final attempt, TLS trace logged on final
  failure (upload + list), --version called exactly
  once, ListAsync diagnostic verbose re-run on exit 35.
- InvokeListAsync reflection call passes the new 6th
  verbose parameter explicitly.
- Version pins updated to 1799 in
  harness/printer-controls-harness/Program.cs and
  harness/watchdog-harness/Program.cs (the watchdog
  health-file check reads Program.Version, so its pin
  covers both failures).

VERIFICATION
------------
- dotnet build -c Release: 0 warnings, 0 errors.
- ftps-retry-harness: 32 passed, 0 failed (was 17).
- printer-controls-harness: 224/224.
- slice-quantity-harness: 136/136.
- mqtt-recovery-harness: 98/98.
- watchdog-harness: 10/10.
- Contract check vs dashboard 0353-aux-reach: 32/32
  PASS.
- Duplicate-definition scan: LogCurlVersionOnceAsync
  and LogTlsTrace each defined once; placeholder scan
  clean (only pre-existing "XXXX" HMS-code doc text);
  no .ps1 touched (ASCII/BOM rule unaffected).

DEPLOY
------
Via Get updates only (GitHub main). Rollback: 1798.
Live test: self-test ftp_cache must pass on both
Bambus; re-queue one 1-copy collar job on the X2D and
confirm a real upload + print start (order
15-15510-16341 has no printable job right now).
