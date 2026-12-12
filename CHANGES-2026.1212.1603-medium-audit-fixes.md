# 2026.1212.1603-medium-audit-fixes

Remaining medium audit fixes on 2026.1212.1556-critical-high-audit-fixes. Package only, NOT deployed.

## Dashboard
1. Whole-option RMW locking: new C3D_Option_Lock (per-option flock + $wpdb compare-and-swap on exact serialized old value, mutation re-applied on fresh value after CAS loss). Queue save/update/add/delete/move/order/AutoPrint fan-out, dispatch set/clear, and controls record/confirm/purge/expire all re-read and merge inside the lock — no stale whole-option overwrite.
2. Confirmed busy-printer shift: a queued AMS-confirmed not-started job behind a printing/paused/preparing printer is shift-eligible to an idle qualified candidate (candidate filament/slice/live gates + ping-pong cooldown unchanged); the printing job itself never moves.
3. Manual drop alias/serial match: drop_jobs_for_reset resolves the target row serial-first and matches jobs by name, IP-as-name, stored/second/live IP, or printer_serial, incl. stale-IP jobs resolving to the same row. Printing/paused/bridge-started untouched.
4. Pending control expiry + requeue: every control gets control_id/control_seq/expires_unix/attempt; expired controls are removed before serving, idempotent commands requeue fresh (new id/seq, max 3 attempts), dangerous commands expire as confirmed failures, never resurrect stale.
5. Same-second manual exemption: auto-reset OFF stores the cancelled control sequence; manual reset is fresh only when control_seq > cancelled_seq (legacy records strict set_unix >). Controls response carries auto_reset_cancelled_at/seq.
6. Control ack ID correlation: non-empty control_id acks exact-match only (unknown id = stale, consumes nothing), empty string = synthetic outcome ack consuming no pending control, absent = legacy FIFO. Contract updated both copies.

## Bridge
A. FTPS pool keyed by canonical printer (serial/name), aliases (name/IPs/serial) bound and folded into canonical state; ResetHost never replaces the gate (no concurrent session), drain never shortened.
B. End-to-end file-sized upload deadline shared across host loop, curl rung, inter-rung drain, built-in rung, stall retry (pool wait inside deadline); download deadline likewise.
C. Curl kill waits for actual process exit (10s bound, loud log if unconfirmed) before returning/cancelling.
D. Silence/curl-broken persistence atomic (temp+move resolving shared symlink) under lock; 421/425 detected as exact FTP reply codes, not substrings.
E. Download to unique .part temp, verify curl size_download + expected listing size, atomic move only on match; existing file preserved on failure.
F. FTP list parsing keeps names with spaces (unix long listing + bare NLST + symlink target strip), shared by curl and built-in.
G. Storage prune defers while a send is in flight for that printer and rechecks before each delete — no FTPS competition with sends.
H. Supervisor rollback quarantine: health/switch-failed exact version+SHA quarantined with 15m-doubling backoff (cap 6h); changed version/SHA bypasses immediately; cleared on success/up-to-date.
I. Drain clock starts at install-wanted (false->true / version change restamps), not at pending discovery.
J. Reset escalation runs as its own detached bounded section after controls, independent of job poll success/failure.
K. Health writes serialized under a lock, unique temp, atomic move, stale-tick guard.
L. Section claim race fixed: placeholder claim installed under lock before work starts; superseded/abandoned work cannot clear or overwrite its successor.
M. Control ack ID correlation threaded through all ack sites incl. firmware push and outbox payload; synthetic per-printer/escalation acks send empty id; sequence-aware fresh-manual filter mirrors dashboard.

## Checks
- Real-class harness harness-2026.1212.1603-medium-audit-fixes.php: 34/34.
- php lint 224/224 clean; dup-scan PASS; contract 50/50; version-sync PASS.
- dotnet build Release: 0 errors (pre-existing warnings only).

## Honest remaining
- Not deployed, not live-tested on printers/dashboard.
- flock is same-host; cross-host writers rely on the $wpdb CAS path. Any unnoticed stale whole-option writer outside queue/dispatch/controls could still overwrite.
- Control expiry runs on controls serve; stale controls may show in admin until next bridge poll.
- Requeued idempotent controls can re-execute if the original ran but its ack was lost (bounded 3 attempts, allowlist only).
- Legacy bridge ack without control_id keeps FIFO fallback; exact correlation needs this bridge.
- Canonical FTPS binding depends on adapter construction/live/recorded updates; a no-serial renamed printer could split identity by name.
- Quarantine delays retry of an exact health-failed package up to 6h; publishing a changed version/SHA is the escape.
- Firmware control_id keyed by printer IP; IP change mid-push could stale correlation (exact dashboard match limits harm).
