# 2026.1212.1412-ftps-explicit-curl-shift (bridge)

Base: 2026.1212.1243-ladder-outcome-total-silence.

Root cause (live Dec 12 attempt 52): FtpsPool.CurlBroken was marked on
an implicit-curl exit 35 before the explicit retry ran, persisted 24h,
and UploadFileAsync then skipped curl entirely — leaving only the
built-in SslStream uploader, whose fresh data-channel TLS session Bambu
refuses (session reuse required, Nov 3). X2D power cycle cleared the
421; the upload still died on the built-in data-channel handshake
timeout.

Changes (Printers/BambuAdapter.cs, FarmPoller.cs, Program.cs):
- Explicit FTPS curl (ftp:// + ssl-reqd, AUTH TLS) is the primary rung
  for upload/download/delete/list; implicit curl is the fallback;
  built-in last. CurlBroken never skips explicit (marked host = one
  explicit probe per operation), any curl success clears the flag, and
  the flag is marked only when explicit AND implicit both exit 35.
  UploadFileAsync's CurlBroken built-in-only branch is deleted (stall
  retry kept on the built-in rung).
- Built-in PROT C plain-data fallback: if the PROT P data-channel TLS
  handshake fails/times out, one fresh session with PBSZ 0 + PROT C
  (control stays TLS, LAN only) uploads/lists over plain data —
  bypasses the session-reuse requirement. PROT C refusal returns the
  printer's exact reply. List failure reason now names its stage
  (it omitted it, which would have blocked the list fallback).
- Data-channel TLS handshake timeout 30s -> 15s (LAN handshake is
  milliseconds when accepted; the refusal shape is a stall; halves
  time to PROT C fallback). Control stays 30s.
- Ack keying: FarmPoller.AckIp/LiveHost — every control ack (generic
  controls, restart-bridge, reset ladder) keys to live IP, then
  recorded IP, then configured; never the dashboard-sent stale
  control.PrinterIp (P2S .125 vs live .127). Machine-level scan_now
  ack unchanged (no printer).
- Version 2026.1212.1412-ftps-explicit-curl-shift.

Checks: dotnet Release 0 errors; contract check 50/50 vs dashboard
2026.1212.1412 tree; harness/ftps-explicit-curl-shift-harness 16/16
(fake scheme-recording curl + greeting-first stub: PROT P data stall
-> PROT C upload byte-identical; PROT C list; PROT C refused exact
reason; CurlBroken probe/clear/mark rules; AckIp .127 over .125).
Not zipped/pushed/deployed (parent does).
