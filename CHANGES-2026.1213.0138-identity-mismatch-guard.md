# 2026.1213.0138-identity-mismatch-guard (Dec 13, 2026)

Hard guard 2026.1213.0122-x2d-self-shift-hard-guard ineffective live: identity mismatch. Capture: EVIDENCE-2026.1213.0138-identity-mismatch-guard.txt. Root: no assignment path wrote job printer_serial (only quarantine restore), so serial was empty or stale from a previous printer; identity resolution is serial-first with exact-name veto, so 'Bambu X2D' vs row 'X2D' (or a stale serial) resolved no row / the wrong row and the guard FTPS check skipped or checked the wrong printer. Dashboard logic; bridge version-sync only. NOT deployed — parent auto-deploys.

1. printer_name_key(): normalized name identity (alnum, brand prefix stripped) in live_printer_row_for, printer_identity_key, same_printer_identity — 'Bambu X2D' == 'X2D', self-shift refusal included.
2. job_printer_row(): assigned name/IP row first, then serial row, then live IP owner. dispatch_hard_guard_reason uses it — stale serial cannot wrong-target or skip the FTPS check on existing live jobs.
3. Every assignment writes printer_serial (add_job, autoprint assign + own-printer dispatch, start-next, auto-shift); every unassign clears it (colour-autofix, slice requeue, aux-reach).

## Checks
- Harness harness-2026.1213.0138-identity-mismatch-guard.php (real traits): 31/31 — prior 22 plus brand-name/no-serial/stale-IP, unknown-name IP-owner fallback, unknown-serial fallback, brand-name self-shift refused, shift writes serial, stale-serial both directions.
- PHP lint 226/226, duplicate scan PASS, version-sync PASS, contract 51/51 explicit paths, dotnet Release 0 errors (7 pre-existing warnings).
- No deploy, no live test (parent auto-deploys).
