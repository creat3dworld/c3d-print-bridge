# Bridge 2026.1211.1646-prepare-state-ip-reconcile

Companion dashboard: 2026.1211.1646-collar-sku-autofill-prepare-ip.

- Bambu PREPARE/PREPARING gcode_state maps to printing
  (busy — heating/levelling before a print), never error,
  never idle. Detail: "Preparing to print (heating /
  levelling)."
- Printer status reports the live-verified address
  (`LiveIp ?? Ip`) instead of the stale configured address
  (P2S configured 10.0.0.125, live 10.0.0.127), so the
  dashboard heartbeat row, job matching, and controls all
  converge on .127.
- FarmPoller job→adapter matching accepts LiveIp as well
  as the configured IP (batch eligibility, bed-clean
  waiting checks), so a job assigned at the stale address
  still finds its printer.

Verification: dashboard harness source assertions 27/27
(shared harness), contract 50/50. Not compiled in the VM
(no dotnet) — build/verify on 3d1PC, self-test after
update. Install via GitHub Get updates / dashboard
release only, never Action1 install.
