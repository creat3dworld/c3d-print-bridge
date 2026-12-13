# 2026.1213.0220-ftps-health-key-aggregate (Dec 13, 2026)

FTPS health read 0 while x3 upload failures looped; key mismatch persisted after 2026.1213.0155-ftps-health-count-all-upload-failures. Root: failures noted under serial:/name: canonical keys, status push counted by IP only (unbound IP spelling resolves to itself); 0155 congestion exemption skipped counting when no wrapper had marked it; suppressed/exception exits never counted; dashboard duplicate stale/live rows — first name match read ftps 0; 'Bambu Lab X2D' name-key was 'labx2d'. NOT deployed — parent auto-deploys.

Bridge: FtpsHealth.CountsFor/LastFailureFor + FtpsPool.SilenceUntilFor aggregate every stored key resolving to the same printer plus bare/prefixed identity forms; status push counts by serial+name+IP; upload ladder snapshots failure count and guarantees exactly one count per failed dispatch (no double-count, exception/suppressed included); bind serial:/Bambu/Bambu Lab aliases; health persist via AtomicWriteShared (A/B symlink).
Dashboard: printer_name_key strips bambulab/lab; live_printer_row_for prefers the match with most FTPS evidence among duplicate serial/name rows; farm_printers merge name fallback uses name_key.

Checks: harness 36/36, PHP lint 226/226, dup-scan PASS, version-sync PASS, contract 51/51, dotnet Release 0 errors.
