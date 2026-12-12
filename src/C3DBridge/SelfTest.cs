// C3D Print Bridge — self-test (BRIDGE-CONFIG HEALTH,
// 2026.1109.2139, CONTRACT.md §Q.3).
//
// Marlena, Nov 10, 2026: the bridge self-tests on connect
// (slicers present, printers reachable, /cache exists, MQTT
// push alive) and reports to the dashboard. Runs on startup
// (after the first heartbeat), on reconnect (heartbeat
// re-established after a failure), and when the machine
// config version changes. Each failed check also produces
// an error report (error_code self_test_failed) so the
// dashboard notifies, not just stores.
//
// Checks (contract words):
//   slicer_bambu_studio / slicer_snapmaker_orca /
//   slicer_orcaslicer — exe present and runnable: exists +
//   the process starts within a short timeout (hidden
//   window, killed afterwards — GUI apps may not exit;
//   "started and still running at timeout" counts as
//   runnable). A file version that cannot be read does
//   NOT fail the check (2026.1111.2141): orca-slicer.exe
//   is a launcher stub with no readable file version, and
//   the runnable test is the authority — the detail says
//   the version is unknown. A missing exe, or an exe that
//   cannot be started, still fails.
//   printer_reachable — TCP connect to a configured
//   printer (3s timeout; Bambu 8883, Moonraker 7125, or
//   the configured port when set).
//   ftp_cache — FTP /cache exists on a Bambu printer
//   (FTP LIST the root, look for `cache`; fail when
//   missing — this check NEVER creates it).
//   mqtt_push — a Bambu push arrived within the last 10
//   minutes; `skip` with a detail when there has been no
//   push window since connect.
//   firmware_version (2026.1205-farm-firmware) — read-only
//   MQTT get_version probe per Bambu printer; `pass` with
//   the ota sw_ver when the printer answers, `skip` (never
//   fail) when it does not report one. 2026.1205-0359:
//   the same check name now also covers the U1 (read-only
//   Moonraker GET /printer/info — software_version is the
//   running base firmware version) and the Bambu pass
//   detail names the raw module count.
//   firmware_config_page (2026.1205-farm-firmware) —
//   read-only GET probe of the U1's http://<ip>/
//   firmware-config page; 2026.1205-0359: it now runs the
//   adapter's SPA-guarded probe (api/status first, HTML
//   Status block second, Fluidd SPA fallback refused) and
//   `pass` names the Status fields found, `skip` (never
//   fail) when none is found. NEVER posts anything.
//   slice_service (2026.1128.1774) — the LAN slice-service
//   listener answers GET /health on 127.0.0.1 within 2 s;
//   `skip` when disabled in bridge-config.
//   ai_chat_relay (2026.1210-ai-chat-bridge-relay, CONTRACT.md
//   §Z) — GET /api/tags on 127.0.0.1:11434 proves the bridge can
//   reach Ollama; `pass` names the installed models, `fail`
//   when Ollama does not answer. It NEVER sends a chat turn:
//   a self-test must not spend a model invocation. A fresh
//   tags call, never the cached presence.
//
// BRIDGE PRIORITY (2026.1111.2142): a printer this bridge
// does not own (machine-config owned_printers) is
// DEFERRED — its printer_reachable, ftp_cache and
// mqtt_push checks all report `skip` with a detail naming
// the printer and saying it is deferred to the
// dashboard-assigned owner. Deferral is normal, never a
// failure: a "fail" here would create a dashboard bridge
// error for a printer this bridge is correctly standing
// aside from.
//
// result is "pass" / "fail" / "skip". overall is "pass"
// only when no check failed (skips do not fail it).

using System.Diagnostics;
using System.Net.Sockets;
using C3DBridge.Printers;

namespace C3DBridge;

/// <summary>One self-test check result, exactly the
/// contract's check object: { check, printer_ip,
/// printer_name, result, detail }.</summary>
public sealed record SelfTestCheck(string Check, string PrinterIp, string PrinterName, string Result, string Detail);

public sealed class SelfTestRunner
{
    private readonly DashboardClient _dashboard;
    private readonly ErrorReporter _errors;

    /// <summary>Last reported self-test state per check, by
    /// check identity ("check|printer_ip"). A failing check
    /// reports an error only when it TRANSITIONS into fail
    /// (2026.1111.2141): a check that keeps failing does not
    /// re-report on every self-test run (startup, reconnect,
    /// machine-config change) — the dashboard already has
    /// the alert. A recovery (pass/skip) clears the entry,
    /// so a later re-failure reports again. The self-test
    /// REPORT itself is still sent on every run; only the
    /// duplicate error reports are suppressed. In-memory
    /// only: a bridge restart re-reports a still-failing
    /// check once, which is correct (one fresh alert per
    /// restart, not one per self-test run).</summary>
    private readonly Dictionary<string, string> _lastSelfTestState = new(StringComparer.Ordinal);

    public SelfTestRunner(DashboardClient dashboard, ErrorReporter errors)
    {
        _dashboard = dashboard;
        _errors = errors;
    }

    /// <summary>Run the full self-test and report it. Never
    /// throws: a check that cannot run reports "skip" or
    /// "fail" with the reason, and a report that cannot
    /// reach the dashboard is logged, never fatal.
    /// `recordedBySerial` is the bridge's serial-keyed
    /// recorded printers (the dashboard's live-resolved
    /// address per serial, from MachineConfigSync) — the
    /// reachability check tries that address when the
    /// printer has moved (2026.1203.1793-bedstate-ip).
    /// Optional; without it the check falls back to the
    /// live + primary + second addresses only.</summary>
    public async Task RunAsync(BridgeConfig cfg, IReadOnlyList<IPrinterAdapter> adapters,
        DateTime startedUtc, CancellationToken ct, SliceService? sliceService = null,
        IReadOnlyDictionary<string, MachineConfigPrinter>? recordedBySerial = null,
        NetworkDiscovery? discovery = null)
    {
        var checks = new List<SelfTestCheck>();
        foreach (var slicer in MachineInfo.KnownSlicers)
            checks.Add(await CheckSlicerAsync(cfg, slicer, ct));
        // BRIDGE SLICE SERVICE (2026.1128.1774): the LAN
        // slice-service listener answers its own /health
        // on loopback. `skip` when disabled in config;
        // `fail` when it should be running and is not, or
        // when /health does not answer 200 in 2 s.
        checks.Add(await CheckSliceServiceAsync(cfg, sliceService, ct));
        // NETWORK DISCOVERY (2026.1207.1648, §F.18): the
        // scan entry. Runs a scan when none ran in the last
        // 10 minutes (the scan reports its own findings to
        // farm/printer-discovery); otherwise reports the
        // last scan's summary. `skip` when no discovery is
        // wired on this bridge.
        checks.Add(await CheckNetworkDiscoveryAsync(discovery, ct));
        // SHOP AI CHAT RELAY (2026.1210-ai-chat-bridge-relay,
        // CONTRACT.md §Z): the relay path — GET /api/tags on
        // 127.0.0.1:11434 proves the bridge can reach Ollama.
        // Never sends a chat turn.
        checks.Add(await CheckAiChatRelayAsync(ct));
        foreach (var adapter in adapters)
        {
            // BRIDGE PRIORITY (2026.1111.2142): a deferred
            // printer's checks are "skip", NEVER "fail".
            // Deferral is normal — the dashboard assigned
            // the printer to another bridge — and a failed
            // self-test creates a dashboard bridge error,
            // which deferral must never do. The detail names
            // the printer and says it is deferred to the
            // dashboard-assigned owner; no specific owner
            // machine is named because machine-config never
            // tells this bridge which bridge owns it.
            // Reachability, FTP /cache and MQTT push are all
            // skipped: none of them can be tested without
            // the MQTT connection deferral forbids, and the
            // owning bridge runs those checks itself.
            if (adapter is BambuAdapter deferred && deferred.Deferred)
            {
                var detail = $"Printer '{deferred.Name}' ({deferred.Ip}) is deferred to the dashboard-assigned owner — this bridge does not own it, so no connection is attempted.";
                checks.Add(new SelfTestCheck("printer_reachable", deferred.Ip, deferred.Name, "skip", detail));
                checks.Add(new SelfTestCheck("ftp_cache", deferred.Ip, deferred.Name, "skip", detail));
                checks.Add(new SelfTestCheck("mqtt_push", deferred.Ip, deferred.Name, "skip", detail));
                checks.Add(new SelfTestCheck("firmware_version", deferred.Ip, deferred.Name, "skip", detail));
                continue;
            }
            checks.Add(await CheckPrinterReachableAsync(cfg, adapter, ct, recordedBySerial));
            if (adapter is BambuAdapter bambu)
            {
                checks.Add(await CheckFtpCacheAsync(bambu, ct));
                checks.Add(CheckMqttPush(bambu, startedUtc));
                checks.Add(await CheckFirmwareVersionAsync(bambu, ct));
            }
            else if (adapter is SnapmakerAdapter snap)
            {
                checks.Add(await CheckU1FirmwareVersionAsync(snap, ct));
                checks.Add(await CheckFirmwareConfigPageAsync(snap, ct));
            }
        }
        var overall = checks.Any(c => c.Result == "fail") ? "fail" : "pass";
        Program.Log($"[self-test] Ran {checks.Count} checks: overall {overall} ({checks.Count(c => c.Result == "pass")} pass, {checks.Count(c => c.Result == "fail")} fail, {checks.Count(c => c.Result == "skip")} skip).");
        foreach (var failed in checks.Where(c => c.Result == "fail"))
            Program.Log($"[self-test] FAIL {failed.Check} ({failed.PrinterName}): {failed.Detail}");
        try
        {
            var sent = await _dashboard.ReportSelfTestAsync(checks, overall, ct);
            if (!sent) Program.Log("[self-test] The self-test report did not reach the dashboard.");
        }
        catch (Exception ex)
        {
            Program.Log($"[self-test] The self-test report failed to send: {ex.Message}");
        }
        // REPORT-ON-TRANSITION (2026.1111.2141): a failing
        // check reports an error only when it transitions
        // into fail. A check that keeps failing does not
        // re-report on every self-test run — the dashboard
        // already has the alert. A recovery clears the
        // entry, so a later re-failure reports again.
        foreach (var failed in checks.Where(c => c.Result == "fail"))
        {
            var key = failed.Check + "|" + failed.PrinterIp;
            if (_lastSelfTestState.TryGetValue(key, out var last) && last == "fail")
            {
                Program.Log($"[self-test] Still failing, already reported: {failed.Check} ({failed.PrinterName}) — no repeat error report.");
                continue;
            }
            _lastSelfTestState[key] = "fail";
            await _errors.ReportAsync("self_test_failed", "error", "self_test",
                $"Self-test failed: {failed.Check}" + (string.IsNullOrWhiteSpace(failed.PrinterName) ? "." : $" on '{failed.PrinterName}'."),
                failed.Detail, "", "", ct);
        }
        foreach (var recovered in checks.Where(c => c.Result != "fail"))
        {
            var key = recovered.Check + "|" + recovered.PrinterIp;
            if (_lastSelfTestState.Remove(key))
                Program.Log($"[self-test] Recovered: {recovered.Check} ({recovered.PrinterName}) is {recovered.Result} — a later failure will report again.");
        }
    }

    /// <summary>BRIDGE SLICE SERVICE (2026.1128.1774):
    /// the LAN slice-service listener answers GET /health
    /// on 127.0.0.1 within 2 s. `skip` when disabled in
    /// config; `fail` when it should be running and is
    /// not, or when /health does not answer 200. The port
    /// is the configured one (validated range, else the
    /// 8092 default the service itself falls back to).</summary>
    private static async Task<SelfTestCheck> CheckSliceServiceAsync(BridgeConfig cfg, SliceService? service, CancellationToken ct)
    {
        const string check = "slice_service";
        if (!cfg.SliceServiceEnabled)
            return new SelfTestCheck(check, "", "", "skip", "Slice service is disabled in bridge-config (slice_service_enabled=false).");
        if (service is null)
            return new SelfTestCheck(check, "", "", "fail", "Slice service is enabled in bridge-config but the worker did not construct it.");
        if (service.Status != "running")
            return new SelfTestCheck(check, "", "", "fail", $"Slice service is enabled but is not running ({service.Status}).");
        var port = cfg.SliceServicePort is >= 1 and <= 65535 ? cfg.SliceServicePort : 8092;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            using var response = await http.GetAsync($"http://127.0.0.1:{port}/health", ct);
            if (!response.IsSuccessStatusCode)
                return new SelfTestCheck(check, "", "", "fail", $"Slice service /health answered {(int)response.StatusCode} on 127.0.0.1:{port} instead of 200.");
            return new SelfTestCheck(check, "", "", "pass", $"Slice service answers /health on 127.0.0.1:{port} ({service.QueuedCount} queued).");
        }
        catch (Exception ex)
        {
            return new SelfTestCheck(check, "", "", "fail", $"Slice service /health on 127.0.0.1:{port} did not answer within 2 s ({ex.Message}).");
        }
    }

    /// <summary>NETWORK DISCOVERY (2026.1207.1648, §F.18):
    /// the `network_discovery` self-test entry. Runs a scan
    /// when none ran in the last 10 minutes (the scan reports
    /// its own findings to farm/printer-discovery); otherwise
    /// reports the last scan's summary. `skip` when no
    /// discovery is wired on this bridge. A scan that finds
    /// nothing is a pass — an empty LAN is not a failure.</summary>
    private static async Task<SelfTestCheck> CheckNetworkDiscoveryAsync(NetworkDiscovery? discovery, CancellationToken ct)
    {
        const string check = "network_discovery";
        if (discovery is null)
            return new SelfTestCheck(check, "", "", "skip", "Network discovery is not available on this bridge.");
        try
        {
            if (discovery.LastScan is not null &&
                DateTime.UtcNow - discovery.LastScanUtc < TimeSpan.FromMinutes(10))
            {
                var last = discovery.LastScan;
                return new SelfTestCheck(check, "", "", "pass",
                    $"Last scan ({last.Trigger}, {last.Finished:HH:mm} UTC) found {last.Discovered.Count} new printer(s) on {string.Join(", ", last.Subnets)}; {last.KnownSeen.Count} known printer(s) seen.");
            }
            var (result, throttled) = await discovery.ScanAsync("self_test", ct);
            if (throttled is not null)
                return new SelfTestCheck(check, "", "", "skip", $"Scan not run: {throttled}");
            if (result is null)
                return new SelfTestCheck(check, "", "", "fail", "Network scan did not run (no result, no reason).");
            return new SelfTestCheck(check, "", "", "pass",
                $"Scan found {result.Discovered.Count} new printer(s) on {string.Join(", ", result.Subnets)}; {result.KnownSeen.Count} known printer(s) seen.");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new SelfTestCheck(check, "", "", "fail", $"Network scan failed: {ex.Message}");
        }
    }

    /// <summary>SHOP AI CHAT RELAY (2026.1210-ai-chat-bridge-relay,
    /// CONTRACT.md §Z): the `ai_chat_relay` self-test entry. GET
    /// /api/tags on 127.0.0.1:11434 proves the bridge can reach
    /// Ollama. `pass` names the installed models; `fail` when
    /// Ollama does not answer (not running on this PC). It never
    /// sends a chat turn: a self-test must not spend a model
    /// invocation. A fresh tags call, never the cached presence —
    /// the self-test reports what Ollama does right now. Ollama
    /// up with no models installed is a pass with the detail
    /// saying so: the relay path works, the AI Chat tab simply
    /// has nothing to pick.</summary>
    private static async Task<SelfTestCheck> CheckAiChatRelayAsync(CancellationToken ct)
    {
        const string check = "ai_chat_relay";
        var (online, models, error) = await OllamaClient.GetTagsAsync(null, ct);
        if (!online)
            return new SelfTestCheck(check, "", "", "fail", $"Ollama did not answer GET /api/tags on 127.0.0.1:11434 ({error}). Start Ollama on this PC for the Shop AI chat relay.");
        var detail = models.Count == 0
            ? "Ollama answers /api/tags on 127.0.0.1:11434 but reports no installed models — the AI Chat tab has nothing to pick."
            : $"Ollama answers /api/tags on 127.0.0.1:11434 ({models.Count} model(s) installed: {string.Join(", ", models)}).";
        return new SelfTestCheck(check, "", "", "pass", detail);
    }

    private static async Task<SelfTestCheck> CheckSlicerAsync(BridgeConfig cfg, string slicer, CancellationToken ct)
    {
        var check = slicer switch
        {
            "bambu-studio" => "slicer_bambu_studio",
            "snapmaker-orca" => "slicer_snapmaker_orca",
            "orcaslicer" => "slicer_orcaslicer",
            _ => "slicer_" + slicer.Replace("-", "_", StringComparison.Ordinal),
        };
        var resolved = SlicerResolver.Resolve(slicer, cfg);
        var path = resolved.Path;
        if (path is null)
        {
            // Detection ran and found nothing. A configured
            // path that points at a missing file is a
            // different failure from nothing ever configured
            // — and neither detail names a path: the dashboard
            // does not need install locations (Marlena Dec 7,
            // 2026).
            var configured = (MachineInfo.ConfiguredPathFor(cfg, slicer) ?? "").Trim();
            var reason = configured.Length > 0
                ? $"Slicer '{slicer}' is configured but the executable was not found, and no install was detected."
                : $"Slicer '{slicer}' is not configured and no install was detected on this PC.";
            return new SelfTestCheck(check, "", "", "fail", reason);
        }
        // 2026.1111.2141 — an unreadable file version does
        // NOT fail the check. orca-slicer.exe is a launcher
        // stub with no readable file version, and the live
        // errors were all this exact failure ("exists at
        // ... but its file version could not be read") on an
        // exe that runs fine. The runnable test below is the
        // authority: if the exe starts, the check passes and
        // the detail says the version is unknown. A missing
        // exe, or one that cannot be started, still fails.
        string version;
        try { version = System.Diagnostics.FileVersionInfo.GetVersionInfo(path).FileVersion ?? ""; }
        catch (Exception ex) { Program.Log($"[self-test] Slicer '{slicer}': file version unreadable ({ex.Message}) — continuing to the runnable check."); version = ""; }
        var versionDisplay = string.IsNullOrWhiteSpace(version) ? "unknown (file version unreadable)" : version;
        // Runnable: start it hidden and watch briefly. GUI
        // slicers stay running (that counts as runnable);
        // one that exits at once must exit 0. Killed
        // afterwards either way — the test never leaves a
        // slicer window open.
        Process? proc;
        try
        {
            proc = Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            });
        }
        catch (Exception ex)
        {
            return new SelfTestCheck(check, "", "", "fail", $"Slicer '{slicer}' could not be started ({ex.Message}).");
        }
        if (proc is null)
            return new SelfTestCheck(check, "", "", "fail", $"Slicer '{slicer}' could not be started (no process).");
        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
            try
            {
                await proc.WaitForExitAsync(timeoutCts.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Still running at the 5s timeout: runnable.
                return new SelfTestCheck(check, "", "", "pass", $"Slicer '{slicer}' version {versionDisplay} started and was still running at the 5s timeout.");
            }
            if (proc.ExitCode == 0)
                return new SelfTestCheck(check, "", "", "pass", $"Slicer '{slicer}' version {versionDisplay} started and exited 0.");
            return new SelfTestCheck(check, "", "", "fail", $"Slicer '{slicer}' version {versionDisplay} started but exited with code {proc.ExitCode}.");
        }
        finally
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
            proc.Dispose();
        }
    }

    private static async Task<SelfTestCheck> CheckPrinterReachableAsync(BridgeConfig cfg, IPrinterAdapter adapter, CancellationToken ct,
        IReadOnlyDictionary<string, MachineConfigPrinter>? recordedBySerial = null)
    {
        var ip = adapter.Ip;
        var port = PortFor(cfg, adapter);
        if (port is null)
            return new SelfTestCheck("printer_reachable", ip, adapter.Name, "skip",
                $"No known probe port for printer type '{adapter.Type}' (no port configured); reachability was not tested.");
        // SECOND-ADDRESS FALLBACK (2026.1129.1775) + IP AUTO-FIX
        // (2026.1130.1780, §F.17) + RECORDED-ADDRESS PROBE
        // (2026.1203.1793-bedstate-ip): a printer reachable on
        // its live-verified host, its dashboard-recorded
        // address, or its recorded second address passes — it
        // is reachable, just not on its primary. The recorded
        // address is the machine-config printer_ip, matched
        // by serial: the live-resolved address the dashboard
        // last saw the printer on. Dec 3 the P2S moved by
        // DHCP (stored 10.0.0.127, last seen 10.0.0.125) and
        // the check kept probing the stale address — 93
        // failures while the printer showed IDLE. The check's
        // printer_ip stays the primary (contract field); the
        // detail names the address that answered.
        var printer = cfg.Printers.FirstOrDefault(p =>
            string.Equals(p.Name, adapter.Name, StringComparison.OrdinalIgnoreCase));
        var recordedIp = ResolveRecordedIp(adapter, recordedBySerial);
        var attempts = PrinterAddressFallback.AttemptAddresses(ip, port.Value, printer?.SecondAddress, adapter.LiveIp, recordedIp);
        string? firstError = null;
        foreach (var attempt in attempts)
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                using var client = new TcpClient();
                await client.ConnectAsync(attempt.Host, attempt.Port, timeoutCts.Token);
                return new SelfTestCheck("printer_reachable", ip, adapter.Name, "pass",
                    attempt.IsRecorded
                        ? $"TCP connect to {ip}:{port.Value} failed; reached via dashboard-recorded address {attempt.Host}:{attempt.Port}."
                        : attempt.IsSecond
                            ? $"TCP connect to {ip}:{port.Value} failed; reached via second address {attempt.Host}:{attempt.Port}."
                            : !string.Equals(attempt.Host, ip, StringComparison.OrdinalIgnoreCase)
                                ? $"TCP connect to {ip}:{port.Value} failed; reached via live address {attempt.Host}:{attempt.Port}."
                                : $"TCP connect to {ip}:{port.Value} succeeded.");
            }
            catch (Exception ex)
            {
                firstError ??= ex.Message;
            }
        }
        return new SelfTestCheck("printer_reachable", ip, adapter.Name, "fail",
            attempts.Count > 1
                ? $"TCP connect to {ip}:{port.Value} and {attempts.Count - 1} other address(es) ({string.Join(", ", attempts.Skip(1).Select(a => a.Host + ":" + a.Port))}) all failed ({firstError})."
                : $"TCP connect to {ip}:{port.Value} failed ({firstError}).");
    }

    /// <summary>2026.1203.1793-bedstate-ip: the dashboard's
    /// live-resolved address for this printer — the
    /// machine-config printer_ip, matched by the adapter's
    /// serial key (MachineConfigSync.RecordedPrinters is
    /// keyed by the dashboard printer's serial, case
    /// insensitive). Returns null when there is no recorded
    /// map, no serial, no matching serial, or no recorded
    /// IP — the caller then probes the live + primary +
    /// second addresses only. The recorded IP is a bare
    /// host; it takes the primary port at the call site.
    /// Public so the harness pins the serial match; pure,
    /// never throws.</summary>
    public static string? ResolveRecordedIp(IPrinterAdapter adapter, IReadOnlyDictionary<string, MachineConfigPrinter>? recordedBySerial)
    {
        if (recordedBySerial is null) return null;
        var serial = (adapter.SerialKey ?? "").Trim();
        if (serial.Length == 0) return null;
        if (!recordedBySerial.TryGetValue(serial, out var recorded)) return null;
        var ip = (recorded.PrinterIp ?? "").Trim();
        return ip.Length == 0 ? null : ip;
    }

    /// <summary>Probe port: the configured port when set
    /// (PrinterConfig.Port, matched by printer name),
    /// else the adapter port defaults — Bambu 8883,
    /// Snapmaker Moonraker 7125. Any other brand with no
    /// configured port has no known default: null, and
    /// the check skips instead of guessing a port.</summary>
    private static int? PortFor(BridgeConfig cfg, IPrinterAdapter adapter)
    {
        var printer = cfg.Printers.FirstOrDefault(p =>
            string.Equals(p.Name, adapter.Name, StringComparison.OrdinalIgnoreCase));
        if (printer?.Port is int configured) return configured;
        return adapter.Type switch
        {
            "bambu" => 8883,
            "snapmaker" => 7125,
            _ => null,
        };
    }

    private static async Task<SelfTestCheck> CheckFtpCacheAsync(BambuAdapter bambu, CancellationToken ct)
    {
        var (exists, detail) = await bambu.FtpCacheExistsAsync(ct);
        return new SelfTestCheck("ftp_cache", bambu.LiveIp ?? bambu.RecordedIp ?? bambu.Ip, bambu.Name,
            exists ? "pass" : "fail", detail);
    }

    private static SelfTestCheck CheckMqttPush(BambuAdapter bambu, DateTime startedUtc)
    {
        // MQTT-PUSH RECOVERY (2026.1119.1748): the check
        // reads the last LIVE report, not the last raw
        // message — a feed delivering only bare fragments
        // must fail this check, or the self-test would
        // pass while the dashboard starves (P2S, Nov 19,
        // 2026). Check name and result values are
        // unchanged (contract §Q.4).
        var last = bambu.LastLivePushUtc;
        if (last == DateTime.MinValue)
        {
            if (DateTime.UtcNow - startedUtc < TimeSpan.FromMinutes(10))
                return new SelfTestCheck("mqtt_push", bambu.Ip, bambu.Name, "skip",
                    "No live Bambu report received yet since connect (no push window yet).");
            return new SelfTestCheck("mqtt_push", bambu.Ip, bambu.Name, "fail",
                "No live Bambu report has arrived in the last 10 minutes.");
        }
        var age = DateTime.UtcNow - last;
        return age <= TimeSpan.FromMinutes(10)
            ? new SelfTestCheck("mqtt_push", bambu.Ip, bambu.Name, "pass",
                $"Last live Bambu report arrived {age.TotalSeconds:0}s ago.")
            : new SelfTestCheck("mqtt_push", bambu.Ip, bambu.Name, "fail",
                $"Last live Bambu report arrived {age.TotalMinutes:0} minutes ago (over 10 minutes).");
    }

    /// <summary>2026.1205-farm-firmware: read-only
    /// get_version probe per Bambu printer — the same
    /// query the status tick caches, run once here so
    /// the self-test names the installed version (or
    /// its absence). "Not reported" is a SKIP, never a
    /// fail: an unreported version is an unknown, not a
    /// fault, and a fail here would raise a dashboard
    /// bridge error on every run. Deferred printers
    /// skip (same rule as mqtt_push). Never throws.
    /// 2026.1205-0359-mixed-fleet-versions: the pass
    /// detail now also names how many raw modules the
    /// reply carried — the dashboard prefers the raw
    /// info.module[] array, so the self-test proves the
    /// array arrived, not just the parsed string.</summary>
    private static async Task<SelfTestCheck> CheckFirmwareVersionAsync(BambuAdapter bambu, CancellationToken ct)
    {
        if (bambu.Deferred)
            return new SelfTestCheck("firmware_version", bambu.Ip, bambu.Name, "skip",
                $"Printer '{bambu.Name}' ({bambu.Ip}) is deferred to the dashboard-assigned owner — this bridge does not own it, so no connection is attempted.");
        string version;
        try
        {
            version = await bambu.QueryFirmwareVersionAsync(ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new SelfTestCheck("firmware_version", bambu.Ip, bambu.Name, "skip",
                $"Firmware version probe failed ({ex.Message}); version not reported.");
        }
        return string.IsNullOrEmpty(version)
            ? new SelfTestCheck("firmware_version", bambu.Ip, bambu.Name, "skip",
                "Firmware version not reported (no ota module in the get_version reply).")
            : new SelfTestCheck("firmware_version", bambu.Ip, bambu.Name, "pass",
                $"Installed firmware version (ota sw_ver): {version} ({bambu.FirmwareModules.Count} module(s) in the get_version reply).");
    }

    /// <summary>2026.1205-0359-mixed-fleet-versions: the
    /// U1 half of the firmware_version check — the same
    /// check name, the U1's own live source. Read-only
    /// Moonraker GET /printer/info via the adapter's
    /// cached probe (software_version = running base
    /// firmware version; hostname = the U1's serial-key).
    /// "Not reported" is a SKIP, never a fail, same as
    /// the Bambu half. Never throws.</summary>
    private static async Task<SelfTestCheck> CheckU1FirmwareVersionAsync(SnapmakerAdapter snap, CancellationToken ct)
    {
        string sw;
        string host;
        try
        {
            (sw, host, _) = await snap.QueryU1FirmwareAsync(ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new SelfTestCheck("firmware_version", snap.Ip, snap.Name, "skip",
                $"Firmware version probe failed ({ex.Message}); version not reported.");
        }
        return string.IsNullOrEmpty(sw)
            ? new SelfTestCheck("firmware_version", snap.Ip, snap.Name, "skip",
                "Firmware version not reported (Moonraker /printer/info returned no software_version).")
            : new SelfTestCheck("firmware_version", snap.Ip, snap.Name, "pass",
                $"Installed firmware version (Moonraker software_version): {sw}" + (string.IsNullOrEmpty(host) ? "." : $" (hostname {host})."));
    }

    /// <summary>2026.1205-farm-firmware: read-only GET
    /// probe of the U1's firmware-config page
    /// (http://&lt;ip&gt;/firmware-config, port 80 — NOT
    /// Moonraker 7125). GET ONLY: never POST, never
    /// post a file URL, never trigger a flash. Any HTTP
    /// response is "reachable" — including 401 (the
    /// page exists, it wants auth) and a redirect (the
    /// status is recorded verbatim; redirects are NOT
    /// followed, so a login page is never mistaken for
    /// the config page). Only a timeout / connection
    /// failure is "not reachable". Both outcomes are
    /// pass-or-skip, never fail: a stock-firmware U1
    /// legitimately has no such page. Never throws.
    /// 2026.1205-0359-mixed-fleet-versions: the probe now
    /// runs through the adapter's SPA-guarded
    /// QueryFirmwareConfigAsync (api/status first, HTML
    /// Status block second, Fluidd SPA fallback refused)
    /// and reports WHAT the Status block carries — the
    /// base version and build tag when present — instead
    /// of only "reachable". The check name stays
    /// firmware_config_page.</summary>
    private static async Task<SelfTestCheck> CheckFirmwareConfigPageAsync(SnapmakerAdapter snap, CancellationToken ct)
    {
        IReadOnlyDictionary<string, string> found;
        try
        {
            found = await snap.QueryFirmwareConfigAsync(ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return new SelfTestCheck("firmware_config_page", snap.Ip, snap.Name, "skip",
                $"Firmware-config probe failed ({ex.Message}).");
        }
        if (found.Count == 0)
            return new SelfTestCheck("firmware_config_page", snap.Ip, snap.Name, "skip",
                "No firmware-config Status found (stock firmware, or the page did not answer).");
        var detail = $"Firmware-config Status found ({found.Count} field(s))";
        if (found.TryGetValue("base_firmware_version", out var bfv) && !string.IsNullOrEmpty(bfv))
            detail += $": base firmware version {bfv}";
        if (found.TryGetValue("build_version", out var bv) && !string.IsNullOrEmpty(bv))
            detail += $", build {bv}";
        return new SelfTestCheck("firmware_config_page", snap.Ip, snap.Name, "pass", detail + ".");
    }
}
