// C3D Print Bridge — printer IP-change auto-detection
// (AUTO-START BUILD, owner requirement Oct 29, 2026:
// "there needs to be something the bridge or dashboard
// can detect" when a printer moves to a new DHCP address).
//
// HOW IT WORKS, WITHOUT GUESSING:
//  - The bridge LEARNS each Snapmaker printer's Moonraker
//    hostname (GET /printer/info, a documented Moonraker
//    endpoint) and saves it to the LOCAL config only, the
//    same way camera auto-discovery persists URLs locally.
//    A Bambu printer's serial is already in its config.
//  - When a configured printer is offline, the reconciler
//    (throttled: at most every 10 minutes, only while a
//    printer is offline) probes the LAN with the existing
//    Discovery TCP probe (ports 8883/7125) and IDENTIFIES
//    each candidate: a Moonraker candidate matches only
//    when its hostname equals the learned hostname; a
//    Bambu candidate matches only when it answers a pushall
//    report on the known printer's serial topic.
//  - On a match at a new IP: the local config is updated
//    (IP, plus any snapshot/stream URL whose host is
//    exactly the old IP — the Oct 29 manual move had to
//    rewrite those too), the registry is reloaded in
//    place (no process restart), the move is logged, and
//    the dashboard is told via farm/printer-moved so it
//    can update its manual record and post a notice.
//  - An open port that cannot be identified is NEVER
//    treated as the moved printer. A printer whose
//    hostname was never learned cannot be matched by
//    hostname — the reconciler logs that learning is
//    pending and moves on, rather than guessing.
//
// What this does NOT do: it never changes a printer's
// serial, access code, or credentials; it never touches
// a printer that is currently online; it never runs the
// full-subnet probe on every tick (throttle above).

using C3DBridge.Printers;

namespace C3DBridge;

public sealed class IpReconciler
{
    private readonly DashboardClient _dashboard;
    private readonly PrinterRegistry _printers;
    private DateTime _lastRun = DateTime.MinValue;
    /// <summary>§F.4 PROACTIVE RE-SCAN (2026.1129.1775):
    /// its own 10-minute throttle, separate from the
    /// offline reconciler's — the two scans cover opposite
    /// states (online vs offline) and must not starve each
    /// other.</summary>
    private DateTime _lastRescanUtc = DateTime.MinValue;
    private readonly HashSet<string> _hostnameLearnAttempted = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Detected moves whose dashboard report has
    /// not been confirmed yet. Retried on every flush
    /// until the dashboard answers — a move is never
    /// forgotten just because one report POST failed.</summary>
    private readonly List<(string Name, string Type, string OldIp, string NewIp, string Evidence, string Serial)> _pendingMoveReports = new();

    public IpReconciler(DashboardClient dashboard, PrinterRegistry printers)
    {
        _dashboard = dashboard;
        _printers = printers;
    }

    /// <summary>2026.1129.1776 — the effective LAN access
    /// code for a printer: the adapter's runtime-adopted
    /// code first, the local config value as fallback.
    /// The adopted code is the dashboard-stored code the
    /// bridge fetched at startup (Worker.
    /// FetchAndAdoptAccessCodeAsync) and keeps in memory
    /// only — it is never written to a local config file —
    /// and the dashboard is the authority for it (its code
    /// wins over a local one, 2026.1112.2143). A Bambu
    /// adapter's CurrentAccessCode already IS that
    /// effective code: the config value until adoption,
    /// the adopted value after. So the local config is
    /// never required to hold the code: a printer whose
    /// config entry has a null access_code still verifies
    /// by serial when the bridge holds the adopted code in
    /// memory (the live P2S case: serial
    /// 22E8AJ5C0900458, config access_code null, adopted
    /// code present). When the adapter holds nothing, the
    /// config value is used; when neither exists the
    /// result is blank and the caller keeps the existing
    /// "Not guessing." refusal. Non-Bambu adapters have
    /// no adopted code, so they read the config value
    /// exactly as before. Public so the harness can test
    /// the resolution directly, like
    /// PrinterAddressFallback.DecideMove.</summary>
    public static string? EffectiveAccessCode(IPrinterAdapter adapter, PrinterConfig cfg)
    {
        if (adapter is BambuAdapter bambu)
        {
            var adopted = bambu.CurrentAccessCode;
            if (!string.IsNullOrWhiteSpace(adopted)) return adopted;
        }
        return cfg.AccessCode;
    }

    /// <summary>Learn Moonraker hostnames for online
    /// Snapmaker printers that do not have one saved yet.
    /// Called on status ticks; each printer is attempted
    /// at most once per bridge run, and only while it is
    /// online — a failed attempt is simply retried on the
    /// next bridge run, never spun on.</summary>
    public async Task LearnHostnamesAsync(IReadOnlyDictionary<string, PrinterStatus> statuses, CancellationToken ct)
    {
        var (loaded, _) = Config.Load();
        if (loaded is null) return;
        var changed = false;
        var printers = loaded.Printers.ToList();
        foreach (var adapter in _printers.All)
        {
            if (adapter is not SnapmakerAdapter snap) continue;
            if (!statuses.TryGetValue(adapter.Name, out var live) ||
                string.Equals(live.State, "offline", StringComparison.OrdinalIgnoreCase))
                continue;
            var idx = printers.FindIndex(p => string.Equals(p.Name, adapter.Name, StringComparison.OrdinalIgnoreCase));
            if (idx < 0 || !string.IsNullOrWhiteSpace(printers[idx].MoonrakerHostname)) continue;
            if (!_hostnameLearnAttempted.Add(adapter.Name)) continue;
            var hostname = await snap.TryGetHostnameAsync(ct);
            if (string.IsNullOrWhiteSpace(hostname)) continue;
            printers[idx] = printers[idx] with { MoonrakerHostname = hostname };
            changed = true;
            Program.Log($"[discovery] Learned Moonraker hostname for '{adapter.Name}' for future IP-change matching.");
        }
        if (changed)
        {
            try { Config.Save(loaded with { Printers = printers }); }
            catch (Exception ex)
            {
                Program.Log($"[discovery] Could not save learned Moonraker hostnames locally ({ex.Message}). Learning retries on the next bridge run.");
            }
        }
    }

    /// <summary>Reconcile offline printers against LAN
    /// candidates. Throttled to every 10 minutes and only
    /// while at least one configured printer is offline.</summary>
    public async Task ReconcileAsync(IReadOnlyDictionary<string, PrinterStatus> statuses, CancellationToken ct)
    {
        if (DateTime.UtcNow - _lastRun < TimeSpan.FromMinutes(10)) return;
        var offline = _printers.All.Where(a =>
            !statuses.TryGetValue(a.Name, out var live) ||
            string.Equals(live.State, "offline", StringComparison.OrdinalIgnoreCase)).ToList();
        if (offline.Count == 0) return;
        _lastRun = DateTime.UtcNow;

        var (loaded, loadError) = Config.Load();
        if (loaded is null)
        {
            Program.Log($"[discovery] IP reconciliation skipped: could not reload the local config ({loadError}).");
            return;
        }
        var candidates = await Discovery.ProbeCandidatesAsync();
        if (candidates.Count == 0)
        {
            Program.Log("[discovery] IP reconciliation: no LAN printer candidates found for the offline printers.");
            return;
        }
        var printers = loaded.Printers.ToList();
        var configChanged = false;
        var moves = new List<(string Name, string Type, string OldIp, string NewIp, string Evidence, string Serial)>();
        foreach (var adapter in offline)
        {
            var idx = printers.FindIndex(p => string.Equals(p.Name, adapter.Name, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) continue;
            var cfg = printers[idx];
            // One identification path for every offline
            // match (see TryMatchOfflinePrinterAsync): the
            // reconciler and the immediate offline rescan
            // share it, so the two can never drift apart.
            if (await TryMatchOfflinePrinterAsync(adapter, cfg, candidates, printers, idx, moves, VerifyCandidateAsync, "", true, ct))
                configChanged = true;
        }
        if (configChanged)
        {
            var updated = loaded with { Printers = printers };
            try
            {
                Config.Save(updated);
                _printers.Reload(printers);
                Program.Log("[discovery] Local bridge config updated and registry reloaded in place (no restart needed).");
            }
            catch (Exception ex)
            {
                Program.Log($"[discovery] Detected printer move(s) but could not save the local config ({ex.Message}). The dashboard is still notified; fix the config and restart the bridge.");
            }
        }
        foreach (var move in moves)
            _pendingMoveReports.Add(move);
        await FlushMoveReportsAsync(ct);
    }

    /// <summary>One printer's offline auto-rescan episode: opened the first time the printer is seen offline, closed when it comes live again or when a rescan finds it at a new IP. Single-threaded (the Worker loop is sequential), so no locking: this state is only ever touched from RescanOfflineAsync.</summary>
    private sealed class OfflineEpisode
    {
        // When the printer was first seen offline in this episode. MinValue = no episode open.
        public DateTime OfflineSinceUtc = DateTime.MinValue;
        // Last LAN probe for this printer in this episode. MinValue = never probed.
        public DateTime LastRescanUtc = DateTime.MinValue;
        // Probes completed in this episode (drives the backoff).
        public int RescanAttempts;
        // "Cannot match yet" logged once per episode.
        public bool UnmatchableLogged;
        // "Alive at its configured address, still booting" logged once per episode.
        public bool BootingLogged;
    }

    private readonly Dictionary<string, OfflineEpisode> _offlineEpisodes = new(StringComparer.OrdinalIgnoreCase);

    private OfflineEpisode GetOfflineEpisode(string name)
    {
        if (!_offlineEpisodes.TryGetValue(name, out var episode))
        {
            episode = new OfflineEpisode();
            _offlineEpisodes[name] = episode;
        }
        return episode;
    }

    private static void ResetOfflineEpisode(OfflineEpisode episode)
    {
        episode.OfflineSinceUtc = DateTime.MinValue;
        episode.LastRescanUtc = DateTime.MinValue;
        episode.RescanAttempts = 0;
        episode.UnmatchableLogged = false;
        episode.BootingLogged = false;
    }

    /// <summary>Backoff between offline auto-rescans for a printer that stays offline: 1 minute after the first probe, 2 after the second, 5 after the third, then every 10 minutes (the reconciler's cycle — the two converge, so a dark printer is never probed more often than the existing 10-minute rhythm). The FIRST rescan of an episode is immediate (attempts == 0, no wait) — the reach-out happens the moment the printer is seen offline, not after a delay. Public so the harness can pin the schedule directly, like EffectiveAccessCode.</summary>
    public static TimeSpan OfflineRescanBackoff(int rescanAttempts) => rescanAttempts switch
    {
        0 => TimeSpan.Zero,
        1 => TimeSpan.FromMinutes(1),
        2 => TimeSpan.FromMinutes(2),
        3 => TimeSpan.FromMinutes(5),
        _ => TimeSpan.FromMinutes(10),
    };

    /// <summary>Identity check for one offline-rescan candidate: Bambu = a pushall report on the printer's serial topic at that address; Snapmaker = the Moonraker hostname at that address. Returns (verified, matchDetail): matchDetail is the hostname for a Snapmaker match (it names the evidence), null for Bambu. An open port alone never counts. This is the one identity implementation the offline paths share — VerifyAtAddressAsync (the online re-scan, §F.4) delegates to it, so the two scans can never drift apart.</summary>
    internal static async Task<(bool Verified, string? MatchDetail)> VerifyCandidateAsync(
        IPrinterAdapter adapter, PrinterConfig cfg, string address, CancellationToken ct)
    {
        if (string.Equals(adapter.Type, "bambu", StringComparison.OrdinalIgnoreCase))
        {
            var code = EffectiveAccessCode(adapter, cfg);
            if (string.IsNullOrWhiteSpace(cfg.Serial) || string.IsNullOrWhiteSpace(code)) return (false, null);
            var port = cfg.Port ?? 8883;
            return (await BambuAdapter.TryIdentifyAsync(address, port, cfg.Serial, code, ct), null);
        }
        if (string.Equals(adapter.Type, "snapmaker", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(cfg.MoonrakerHostname)) return (false, null);
            var host = await SnapmakerAdapter.TryGetMoonrakerHostnameAsync(address, cfg.PaxxUser, cfg.PaxxPassword, cfg.AccessCode, ct);
            return (string.Equals(host, cfg.MoonrakerHostname, StringComparison.OrdinalIgnoreCase), host);
        }
        return (false, null);
    }

    /// <summary>One offline printer against the LAN candidates — the single identification path shared by the 10-minute offline reconciler and the immediate offline rescan, so the two can never drift apart. A match is a VERIFIED identity at a NEW address only: Bambu by serial (a pushall report on the printer's serial topic), Snapmaker by the learned Moonraker hostname. An open port alone is never an identity, and a candidate at the configured address is never a move. On a match, ApplyMove rewrites the in-memory config entry and the move tuple is appended to moves (the caller saves the config, reloads the registry, and reports it). Returns true when a move was applied. evidenceSuffix names the trigger in the move report: "" for the reconciler, " (offline auto-rescan)" for the immediate rescan. logUnmatchable: the reconciler logs "cannot match yet" on every run; the immediate rescan pre-filters unidentifiable printers, so this only fires as defense-in-depth there.</summary>
    private async Task<bool> TryMatchOfflinePrinterAsync(
        IPrinterAdapter adapter,
        PrinterConfig cfg,
        List<Candidate> candidates,
        List<PrinterConfig> printers,
        int idx,
        List<(string Name, string Type, string OldIp, string NewIp, string Evidence, string Serial)> moves,
        Func<IPrinterAdapter, PrinterConfig, string, CancellationToken, Task<(bool Verified, string? MatchDetail)>> verifyCandidate,
        string evidenceSuffix,
        bool logUnmatchable,
        CancellationToken ct)
    {
        if (string.Equals(adapter.Type, "snapmaker", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(cfg.MoonrakerHostname))
            {
                if (logUnmatchable)
                    Program.Log($"[discovery] Cannot match '{adapter.Name}' by hostname yet: no Moonraker hostname was ever learned for it (it must be online once for learning). Not guessing.");
                return false;
            }
            foreach (var cand in candidates.Where(c => c.Port == 7125))
            {
                if (string.Equals(cand.Ip, cfg.Ip, StringComparison.OrdinalIgnoreCase)) continue;
                var (verified, host) = await verifyCandidate(adapter, cfg, cand.Ip, ct);
                if (verified)
                {
                    moves.Add(ApplyMove(printers, idx, cand.Ip, "Moonraker hostname '" + (host ?? cfg.MoonrakerHostname) + "'" + evidenceSuffix));
                    return true;
                }
            }
            return false;
        }
        if (string.Equals(adapter.Type, "bambu", StringComparison.OrdinalIgnoreCase))
        {
            // BRIDGE PRIORITY (2026.1111.2142): a
            // deferred printer is not probed. It shows
            // offline here precisely because this bridge
            // does not own it — but identifying it on a
            // new IP would still open an MQTT session to
            // its broker and fight the owning bridge.
            // The owning bridge reconciles its own
            // printers; this one stands aside.
            if (adapter is BambuAdapter deferredBambu && deferredBambu.Deferred)
            {
                Program.Log($"[discovery] Skipping IP reconciliation for '{adapter.Name}': deferred to the dashboard-assigned owner (this bridge does not own it).");
                return false;
            }
            if (string.IsNullOrWhiteSpace(cfg.Serial) || string.IsNullOrWhiteSpace(EffectiveAccessCode(adapter, cfg)))
            {
                if (logUnmatchable)
                    Program.Log($"[discovery] Cannot match '{adapter.Name}' by serial yet: no serial/access code is configured for it. Not guessing.");
                return false;
            }
            var port = cfg.Port ?? 8883;
            foreach (var cand in candidates.Where(c => c.Port == 8883))
            {
                if (string.Equals(cand.Ip, cfg.Ip, StringComparison.OrdinalIgnoreCase)) continue;
                var (verified, _) = await verifyCandidate(adapter, cfg, cand.Ip, ct);
                if (verified)
                {
                    moves.Add(ApplyMove(printers, idx, cand.Ip, "Bambu serial match" + evidenceSuffix));
                    return true;
                }
            }
            return false;
        }
        Program.Log($"[discovery] IP reconciliation does not cover printer type '{adapter.Type}' for '{adapter.Name}': no verified identification path exists for it.");
        return false;
    }

    /// <summary>AUTO-RESCAN ON OFFLINE (2026.1130.1782, CONTRACT.md §F.4 — Marlena, Nov 30, 2026: "When a printer goes offline it needs to trigger a auto rescan for it" — "Like a friend you have to reach out when their lost to help them get home", home = the dashboard).
    ///
    /// THE GAP: the offline reconciler above only runs on the job-poll tick and is throttled to every 10 minutes, and the per-tick status poll only retries the KNOWN addresses (live / configured / second). A printer that goes offline — most often a power cycle, which also re-does DHCP — can therefore sit offline for up to ~10 minutes even though it is alive at a new IP: the bridge keeps knocking on a dead address and waits for the reconciler's next cycle. The live case: the X2D went idle -> offline at 2026-11-30 20:24:35 EST after a power cycle ("Could not reach printer '10.0.0.214' at 10.0.0.214:8883 (MQTT)") and stayed offline; the P2S cleared in the same minute, so the farm had one idle printer and one lost one, and nothing reached out for the lost one.
    ///
    /// WHAT THIS DOES: called from the Worker loop on EVERY tick, right after the status poll, with that tick's statuses. It is a cheap no-op when nothing is due (one dictionary scan). When a printer is first seen offline it reaches out IMMEDIATELY — one subnet probe, shared by every printer due a rescan on that tick — and matches candidates by verified identity (Bambu serial / Snapmaker hostname, the same single identification path as the reconciler). A verified match at a new IP takes the same move path as the reconciler (config update, registry reload in place, printer-moved report through the existing §F.2 fields, flushed at once so the dashboard learns the new address immediately). A printer that stays offline is re-scanned on backoff (1 min, 2 min, 5 min, then every 10 min — converging with the reconciler's cycle, so a dark printer is never probed more often than the existing rhythm). A printer that comes live closes its episode. A printer found answering TCP at its CONFIGURED address but not its broker yet is logged once as still booting — the per-tick status poll picks it up when it answers; the rescan does not move it (same address, no move).
    ///
    /// WHAT IT NEVER DOES: it never touches a deferred printer (owned by another bridge); it never matches by IP alone or by an open port alone; it never creates a second record for a known serial; it never touches an online printer; it never probes when nothing can be identified (a printer with no serial/code or no learned hostname backs off quietly, its "cannot match yet" logged once per episode, and no subnet scan is wasted on it alone). The 10-minute offline reconciler stays as the backstop for printers that were already offline when the bridge started (no episode opens for them here — the bridge can only reach out for a printer it SAW go lost) and for anything this scan misses.
    ///
    /// probeCandidates / verifyCandidate are injectable for the harness — the production defaults are the real LAN probe (Discovery.ProbeCandidatesAsync) and the real identity check (VerifyCandidateAsync). Never throws: a failed probe or identify is a missed rescan (the episode backs off and retries), and the Worker guards the call so a fault never aborts the tick.</summary>
    public async Task RescanOfflineAsync(
        IReadOnlyDictionary<string, PrinterStatus> statuses,
        CancellationToken ct,
        Func<CancellationToken, Task<List<Candidate>>>? probeCandidates = null,
        Func<IPrinterAdapter, PrinterConfig, string, CancellationToken, Task<(bool Verified, string? MatchDetail)>>? verifyCandidate = null)
    {
        var now = DateTime.UtcNow;
        // 1. Which offline printers are due a rescan right now?
        var due = new List<(IPrinterAdapter Adapter, OfflineEpisode Episode)>();
        foreach (var adapter in _printers.All)
        {
            // Deferred: owned by another bridge — never touched.
            if (adapter is BambuAdapter deferredBambu && deferredBambu.Deferred) continue;
            // Only Bambu + Snapmaker have a verified identification path (serial / hostname). A generic printer can never be matched — the reconciler already logs that every 10-minute cycle; the immediate rescan adds nothing for it.
            if (!string.Equals(adapter.Type, "bambu", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(adapter.Type, "snapmaker", StringComparison.OrdinalIgnoreCase)) continue;
            var isOffline = !statuses.TryGetValue(adapter.Name, out var live) ||
                string.Equals(live.State, "offline", StringComparison.OrdinalIgnoreCase);
            var episode = GetOfflineEpisode(adapter.Name);
            if (!isOffline)
            {
                // Live again — close the episode (one log line when it was open).
                if (episode.OfflineSinceUtc != DateTime.MinValue)
                {
                    Program.Log($"[discovery] Printer '{adapter.Name}' is live again after {(int)(now - episode.OfflineSinceUtc).TotalMinutes} min offline — closing its offline auto-rescan episode.");
                    ResetOfflineEpisode(episode);
                }
                continue;
            }
            // Offline.
            if (episode.OfflineSinceUtc == DateTime.MinValue)
            {
                // First seen offline this episode — reach out NOW, not on the reconciler's next 10-minute cycle.
                episode.OfflineSinceUtc = now;
                Program.Log($"[discovery] Printer '{adapter.Name}' went offline — reaching out (offline auto-rescan).");
                due.Add((adapter, episode));
                continue;
            }
            // Still offline — rescan again only when the backoff has elapsed.
            if (now - episode.LastRescanUtc >= OfflineRescanBackoff(episode.RescanAttempts))
                due.Add((adapter, episode));
        }
        if (due.Count == 0) return;

        // 2. Load the config (once) — identification needs serial / code / hostname.
        var (loaded, loadError) = Config.Load();
        if (loaded is null)
        {
            Program.Log($"[discovery] Offline auto-rescan skipped: could not reload the local config ({loadError}).");
            // Back off anyway, so a broken config does not re-log every tick — the next attempt comes on the backoff schedule.
            foreach (var (_, episode) in due) { episode.LastRescanUtc = now; episode.RescanAttempts++; }
            return;
        }
        var printers = loaded.Printers.ToList();
        // Partition: only an identifiable printer can be matched. An unidentifiable one never triggers a probe on its own (a subnet scan for a printer that cannot be proven is wasted work) — it backs off quietly, its "cannot match yet" logged once per episode.
        var identifiable = new List<(IPrinterAdapter Adapter, OfflineEpisode Episode, PrinterConfig Cfg, int Idx)>();
        foreach (var (adapter, episode) in due)
        {
            var idx = printers.FindIndex(p => string.Equals(p.Name, adapter.Name, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) continue;
            var cfg = printers[idx];
            var canIdentify = string.Equals(adapter.Type, "snapmaker", StringComparison.OrdinalIgnoreCase)
                ? !string.IsNullOrWhiteSpace(cfg.MoonrakerHostname)
                : !string.IsNullOrWhiteSpace(cfg.Serial) && !string.IsNullOrWhiteSpace(EffectiveAccessCode(adapter, cfg));
            if (canIdentify)
            {
                identifiable.Add((adapter, episode, cfg, idx));
                continue;
            }
            if (!episode.UnmatchableLogged)
            {
                episode.UnmatchableLogged = true;
                var why = string.Equals(adapter.Type, "snapmaker", StringComparison.OrdinalIgnoreCase)
                    ? "no Moonraker hostname was ever learned for it (it must be online once for learning)"
                    : "no serial/access code is configured for it";
                var by = string.Equals(adapter.Type, "snapmaker", StringComparison.OrdinalIgnoreCase) ? "hostname" : "serial";
                Program.Log($"[discovery] Cannot match '{adapter.Name}' by {by} yet: {why}. Not guessing.");
            }
            episode.LastRescanUtc = now;
            episode.RescanAttempts++;
        }
        if (identifiable.Count == 0) return;

        // 3. One subnet probe, shared by every due printer.
        // (ProbeCandidatesAsync takes no token, so the
        // default is a lambda, not the method group.)
        Func<CancellationToken, Task<List<Candidate>>> probe = probeCandidates ?? (_ => Discovery.ProbeCandidatesAsync());
        var candidates = await probe(ct);
        if (candidates.Count == 0)
        {
            Program.Log("[discovery] Offline auto-rescan: no LAN printer candidates found for the offline printers.");
            foreach (var (_, episode, _, _) in identifiable) { episode.LastRescanUtc = now; episode.RescanAttempts++; }
            return;
        }
        var verify = verifyCandidate ?? VerifyCandidateAsync;
        var configChanged = false;
        var moves = new List<(string Name, string Type, string OldIp, string NewIp, string Evidence, string Serial)>();
        var moved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (adapter, episode, cfg, idx) in identifiable)
        {
            if (await TryMatchOfflinePrinterAsync(adapter, cfg, candidates, printers, idx, moves, verify, " (offline auto-rescan)", true, ct))
            {
                configChanged = true;
                moved.Add(adapter.Name);
            }
            else
            {
                // No move — but if the printer's configured address is answering TCP, it is alive there and still booting (its broker is not up yet). The per-tick status poll picks it up when it answers; log it once so the operator can tell "coming back" from "gone".
                var port = string.Equals(adapter.Type, "snapmaker", StringComparison.OrdinalIgnoreCase) ? 7125 : (cfg.Port ?? 8883);
                if (!episode.BootingLogged && candidates.Any(c => c.Port == port && string.Equals(c.Ip, cfg.Ip, StringComparison.OrdinalIgnoreCase)))
                {
                    episode.BootingLogged = true;
                    var broker = string.Equals(adapter.Type, "snapmaker", StringComparison.OrdinalIgnoreCase) ? "Moonraker" : "MQTT broker";
                    Program.Log($"[discovery] Offline auto-rescan: '{adapter.Name}' is answering TCP at its configured address {cfg.Ip}:{port} but its {broker} is not answering yet — still booting; the status poll will pick it up when it answers.");
                }
            }
            episode.LastRescanUtc = now;
            episode.RescanAttempts++;
        }
        // A printer that moved is found — close its episode (the next status poll should show it live at the new address; if it does not, a fresh episode opens and reaches out again).
        foreach (var name in moved)
            ResetOfflineEpisode(GetOfflineEpisode(name));
        if (configChanged)
        {
            var updated = loaded with { Printers = printers };
            try
            {
                Config.Save(updated);
                _printers.Reload(printers);
                Program.Log("[discovery] Local bridge config updated and registry reloaded in place (no restart needed).");
            }
            catch (Exception ex)
            {
                Program.Log($"[discovery] Detected printer move(s) but could not save the local config ({ex.Message}). The dashboard is still notified; fix the config and restart the bridge.");
            }
        }
        foreach (var move in moves)
            _pendingMoveReports.Add(move);
        await FlushMoveReportsAsync(ct);
    }

    /// <summary>§F.4 PROACTIVE RE-SCAN (2026.1129.1775).
    /// The offline reconciler above only fires for a
    /// printer the bridge already sees as offline. It never
    /// fires when a printer is ONLINE at a new address
    /// while the dashboard's recorded address is stale —
    /// the P2S case (serial 22E8AJ5C0900458 actually at
    /// 10.0.0.127 while the dashboard record says
    /// 10.0.0.125): the bridge is connected and reporting,
    /// so nothing looks offline, and the move flag never
    /// fires. This scan closes that gap: throttled to
    /// every 10 minutes, it compares the dashboard-recorded
    /// address per serial (recordedBySerial, from the
    /// machine-config pull — MachineConfigSync.
    /// RecordedPrinters) against the address where the
    /// bridge is actually reaching the printer (the
    /// adapter's live IP), and when they differ AND the
    /// printer verifies by serial at the live address, it
    /// reports the move via the EXISTING F.2 endpoint
    /// (same fields, same pending-report retry). An open
    /// port alone is NEVER an identity (the serial /
    /// hostname check must pass at the live address); a
    /// printer with no dashboard record for its serial is
    /// skipped (never invented); a deferred printer is
    /// never touched. A printer reachable on its second
    /// address reports no move: its live IP is still the
    /// configured primary, so recorded and live agree.
    /// verifyAtAddress is the identity check, injectable
    /// for the harness — the production default verifies
    /// against the real printer (Bambu serial identify /
    /// Moonraker hostname). 2026.1129.1776: the Bambu
    /// serial check uses the effective access code
    /// (EffectiveAccessCode) — the runtime-adopted
    /// dashboard code when the bridge holds it, the local
    /// config value as fallback — so a printer whose
    /// config access_code is null still verifies when the
    /// code was adopted at startup. 2026.1130.1780 (§F.17):
    /// the "live address" is the adapter's LiveIp — where the
    /// printer's reports actually come from — not the
    /// configured address: 1775 verified "at the live address"
    /// but read that address from the config, so a moved-but-
    /// online printer verified at its dead old address and
    /// never reported. And when the dashboard record already
    /// agrees with the live address but the LOCAL config is
    /// stale, the scan promotes the local config onto the
    /// verified live address (old = the stale local address)
    /// and reports that move, instead of skipping as "agree".
    /// 2026.1206.1801, serial-camera-fix: `force` bypasses the
    /// 10-minute throttle — the Worker's prompt re-scan on a
    /// live report from a new address calls with force so the
    /// config corrects itself the same poll cycle the move is
    /// noticed, instead of waiting out the throttle. A forced
    /// run still stamps _lastRescanUtc, so the regular tick
    /// does not re-run it right after.</summary>
    public async Task RescanOnlineAsync(
        IReadOnlyDictionary<string, PrinterStatus> statuses,
        IReadOnlyDictionary<string, MachineConfigPrinter> recordedBySerial,
        CancellationToken ct,
        bool force = false,
        Func<IPrinterAdapter, PrinterConfig, string, CancellationToken, Task<bool>>? verifyAtAddress = null)
    {
        if (!force && DateTime.UtcNow - _lastRescanUtc < TimeSpan.FromMinutes(10)) return;
        _lastRescanUtc = DateTime.UtcNow; // 2026.1211.1929: run even with no dashboard record — serial-verified live vs stored still promotes

        var (loaded, loadError) = Config.Load();
        if (loaded is null)
        {
            Program.Log($"[discovery] Proactive re-scan skipped: could not reload the local config ({loadError}).");
            return;
        }
        var printers = loaded.Printers.ToList();
        var configChanged = false;
        var moves = new List<(string Name, string Type, string OldIp, string NewIp, string Evidence, string Serial)>();
        var verify = verifyAtAddress ?? VerifyAtAddressAsync;
        foreach (var adapter in _printers.All)
        {
            // Online only: an offline printer is the
            // offline reconciler's job, not this scan's.
            if (!statuses.TryGetValue(adapter.Name, out var live) ||
                string.Equals(live.State, "offline", StringComparison.OrdinalIgnoreCase))
                continue;
            var identity = adapter.SerialKey;
            if (string.IsNullOrWhiteSpace(identity)) continue;
            // STORED-CONFIG IP RECONCILE (2026.1211.1929):
            // match the stored config row by SERIAL first (name
            // is display text and can drift/duplicate), name only
            // as fallback for rows with no serial stored.
            var idx = printers.FindIndex(p => !string.IsNullOrWhiteSpace(p.Serial) &&
                string.Equals(p.Serial!.Trim(), identity.Trim(), StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
                idx = printers.FindIndex(p => string.Equals(p.Name, adapter.Name, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) continue;
            var cfg = printers[idx];
            recordedBySerial.TryGetValue(identity, out var recorded);
            var recordedIp = recorded?.PrinterIp;
            // IP AUTO-FIX (2026.1130.1780, §F.17): the "live
            // address" is where the printer's reports actually
            // come from (adapter.LiveIp — serial-verified), NOT
            // the configured address. 1775 compared the
            // dashboard record against adapter.Ip, which IS the
            // configured address — so a printer that moved while
            // staying online (the P2S: config .125, live .127)
            // verified "at .125", failed, and never reported.
            // With no live report yet this run, LiveIp is null
            // and the live address falls back to the configured
            // one — exactly the old behavior. hasLiveReport marks
            // the genuine case: a promotion (below) fires ONLY on
            // a real live report, never on the fallback — a
            // registry/config mismatch with no live proof is not
            // a move.
            var liveIp = adapter.LiveIp ?? adapter.Ip;
            var hasLiveReport = adapter.LiveIp is not null;
            if (string.IsNullOrWhiteSpace(recordedIp) &&
                (!hasLiveReport || string.Equals(liveIp.Trim(), cfg.Ip.Trim(), StringComparison.OrdinalIgnoreCase)))
                continue;
            // Skip only when everything agrees, or when the
            // record and the (fallback) live address agree with
            // no live proof behind them: the dashboard record,
            // the live address, AND the local config all point
            // at the same address — or the record agrees with
            // the configured address and nothing live says
            // otherwise (the 1775 second-address case: reachable
            // on its second address, live address still the
            // configured primary). When the record and the live
            // address agree but a REAL live report says the
            // printer is elsewhere than the LOCAL config
            // (recorded .127, live .127, config .125), the scan
            // must still run: the local config is the stale
            // side, and the promotion below fixes it.
            if (!string.IsNullOrWhiteSpace(recordedIp) &&
                string.Equals(recordedIp.Trim(), liveIp.Trim(), StringComparison.OrdinalIgnoreCase) &&
                (!hasLiveReport || string.Equals(liveIp.Trim(), cfg.Ip.Trim(), StringComparison.OrdinalIgnoreCase)))
                continue;
            // BRIDGE PRIORITY (2026.1111.2142): same rule as
            // the offline reconciler — a deferred printer is
            // owned by another bridge; this one stands aside.
            if (adapter is BambuAdapter deferredBambu && deferredBambu.Deferred)
            {
                Program.Log($"[discovery] Skipping proactive re-scan for '{adapter.Name}': deferred to the dashboard-assigned owner (this bridge does not own it).");
                continue;
            }
            string evidence;
            if (string.Equals(adapter.Type, "bambu", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(cfg.Serial) || string.IsNullOrWhiteSpace(EffectiveAccessCode(adapter, cfg)))
                {
                    Program.Log($"[discovery] Cannot re-scan '{adapter.Name}' by serial yet: no serial/access code is configured for it. Not guessing.");
                    continue;
                }
                evidence = "Bambu serial match (proactive re-scan)";
            }
            else if (string.Equals(adapter.Type, "snapmaker", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(cfg.MoonrakerHostname))
                {
                    Program.Log($"[discovery] Cannot re-scan '{adapter.Name}' by hostname yet: no Moonraker hostname was ever learned for it (it must be online once for learning). Not guessing.");
                    continue;
                }
                evidence = "Moonraker hostname '" + cfg.MoonrakerHostname + "' (proactive re-scan)";
            }
            else
            {
                Program.Log($"[discovery] Proactive re-scan does not cover printer type '{adapter.Type}' for '{adapter.Name}': no verified identification path exists for it.");
                continue;
            }
            var verified = await verify(adapter, cfg, liveIp, ct);
            var move = PrinterAddressFallback.DecideMove(
                recordedIp, liveIp, ReportSerial(cfg), verified, evidence);
            if (move is null && verified && hasLiveReport &&
                !string.Equals(liveIp.Trim(), cfg.Ip.Trim(), StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrWhiteSpace(recordedIp) ||
                 string.Equals(recordedIp.Trim(), liveIp.Trim(), StringComparison.OrdinalIgnoreCase)))
            {
                // IP AUTO-FIX (2026.1130.1780, §F.17): the
                // dashboard record already converged on the
                // live address, but the LOCAL config is still
                // stale (the P2S case: recorded .127, live .127,
                // local .125). DecideMove says "no move" because
                // recorded and live agree — but the move that
                // matters here is the local config's: promote it
                // onto the verified live address and report it
                // (old = the stale local address) so the
                // dashboard records the move too. The identity
                // was just verified at the live address, so this
                // is proven, not guessed.
                move = (cfg.Ip, liveIp, ReportSerial(cfg), evidence);
            }
            if (move is null)
            {
                Program.Log($"[discovery] Proactive re-scan: '{adapter.Name}' did not verify by serial at {liveIp}; the dashboard record ({recordedIp}) is left alone — not guessing.");
                continue;
            }
            // The local config already points at the live
            // address (case a: recorded differed, local already
            // live) — ApplyMove's IP set is a no-op then, but
            // its URL rewrite still moves any snapshot / stream
            // URL whose host is the stale recorded address onto
            // the live one. In case (b) above the local config
            // is stale and ApplyMove promotes it. Only a real
            // change is saved; the move report goes out either
            // way (the dashboard record is stale even when the
            // local config needs no change — the P2S case).
            // reportOldIp is the move tuple's old address:
            // the dashboard-recorded address in case (a), the
            // stale local address in the promotion case (b) —
            // ApplyMove rewrites snapshot/stream URL hosts
            // matching EITHER, and the report names the true
            // before-address.
            var before = printers[idx];
            moves.Add(ApplyMove(printers, idx, liveIp, evidence, reportOldIp: move.Value.OldIp));
            if (!printers[idx].Equals(before)) configChanged = true;
        }
        if (configChanged)
        {
            var updated = loaded with { Printers = printers };
            try
            {
                Config.Save(updated);
                _printers.Reload(printers);
                Program.Log("[discovery] Local bridge config updated and registry reloaded in place (no restart needed).");
            }
            catch (Exception ex)
            {
                Program.Log($"[discovery] Detected printer move(s) but could not save the local config ({ex.Message}). The dashboard is still notified; fix the config and restart the bridge.");
            }
        }
        foreach (var move in moves)
            _pendingMoveReports.Add(move);
        await FlushMoveReportsAsync(ct);
    }

    /// <summary>NETWORK DISCOVERY (2026.1207.1648, §F.18):
    /// apply ONE scan-found move: a printer this bridge knows
    /// by serial was heard at a new IP. Verifies the serial at
    /// the new address (Bambu pushall on the serial topic,
    /// Snapmaker Moonraker hostname) and, on proof, promotes
    /// the local config onto it and reports printer-moved
    /// (§F.2). Returns false when nothing was applied — not
    /// in config, already there, deferred to another bridge,
    /// PRINTING (a printing printer is never MQTT-probed for
    /// a move), or not verified. Never throws.</summary>
    public async Task<bool> ApplyKnownMoveAsync(string serial, string newIp, string evidence,
        IReadOnlyDictionary<string, PrinterStatus>? statuses, CancellationToken ct)
    {
        try
        {
            var (loaded, loadError) = Config.Load();
            if (loaded is null)
            {
                Program.Log($"[discovery] Scan-found move for {serial} -> {newIp} skipped: could not reload the local config ({loadError}).");
                return false;
            }
            var printers = loaded.Printers.ToList();
            var idx = printers.FindIndex(p =>
            {
                var key = string.Equals(p.Type, "snapmaker", StringComparison.OrdinalIgnoreCase)
                    ? (!string.IsNullOrWhiteSpace(p.MoonrakerHostname) ? p.MoonrakerHostname : (p.Serial ?? ""))
                    : (p.Serial ?? "");
                return string.Equals(key, serial, StringComparison.OrdinalIgnoreCase);
            });
            if (idx < 0)
            {
                Program.Log($"[discovery] Scan-found move for {serial} -> {newIp} skipped: no such printer in the local config (it is a new printer, not a move).");
                return false;
            }
            var cfg = printers[idx];
            if (string.Equals(cfg.Ip, newIp, StringComparison.OrdinalIgnoreCase)) return false;
            var adapter = _printers.All.FirstOrDefault(a =>
                string.Equals(a.Name, cfg.Name, StringComparison.OrdinalIgnoreCase));
            if (adapter is null)
            {
                Program.Log($"[discovery] Scan-found move for '{cfg.Name}' ({serial}) -> {newIp} skipped: no live adapter for it.");
                return false;
            }
            if (adapter is BambuAdapter deferredBambu && deferredBambu.Deferred)
            {
                Program.Log($"[discovery] Scan-found move for '{cfg.Name}' skipped: deferred to the dashboard-assigned owner.");
                return false;
            }
            if (statuses is not null && statuses.TryGetValue(adapter.Name, out var live) &&
                string.Equals(live.State, "printing", StringComparison.OrdinalIgnoreCase))
            {
                Program.Log($"[discovery] Scan-found move for '{cfg.Name}' ({serial}) -> {newIp} deferred: the printer is printing — a move is never probed or applied mid-print.");
                return false;
            }
            if (string.Equals(adapter.Type, "bambu", StringComparison.OrdinalIgnoreCase) &&
                (string.IsNullOrWhiteSpace(cfg.Serial) || string.IsNullOrWhiteSpace(EffectiveAccessCode(adapter, cfg))))
            {
                Program.Log($"[discovery] Scan-found move for '{cfg.Name}' skipped: no serial/access code to verify it by.");
                return false;
            }
            if (string.Equals(adapter.Type, "snapmaker", StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrWhiteSpace(cfg.MoonrakerHostname) &&
                !string.Equals(cfg.MoonrakerHostname, serial, StringComparison.OrdinalIgnoreCase))
            {
                Program.Log($"[discovery] Scan-found move for '{cfg.Name}' skipped: no Moonraker hostname was ever learned for it.");
                return false;
            }
            var (verified, _) = await VerifyCandidateAsync(adapter, cfg, newIp, ct);
            if (!verified)
            {
                Program.Log($"[discovery] Scan-found move for '{cfg.Name}' ({serial}) -> {newIp} did not verify by serial; left alone — not guessing.");
                return false;
            }
            var before = printers[idx];
            var move = ApplyMove(printers, idx, newIp, evidence);
            if (!printers[idx].Equals(before))
            {
                try
                {
                    Config.Save(loaded with { Printers = printers });
                    _printers.Reload(printers);
                    Program.Log("[discovery] Local bridge config updated and registry reloaded in place (no restart needed).");
                }
                catch (Exception ex)
                {
                    Program.Log($"[discovery] Move verified for '{cfg.Name}' but the local config could not be saved ({ex.Message}). The dashboard is still notified.");
                }
            }
            _pendingMoveReports.Add(move);
            await FlushMoveReportsAsync(ct);
            return true;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            Program.Log($"[discovery] Scan-found move for {serial} -> {newIp} failed ({ex.Message}); left alone.");
            return false;
        }
    }

    /// <summary>§F.4 identity check at one address (the
    /// production default for RescanOnlineAsync): Bambu =
    /// a pushall report on the printer's serial topic at
    /// that address; Snapmaker = the Moonraker hostname
    /// at that address equals the learned hostname. An
    /// open port alone never counts — both paths demand
    /// the identity proof.</summary>
    private static async Task<bool> VerifyAtAddressAsync(
        IPrinterAdapter adapter, PrinterConfig cfg, string liveIp, CancellationToken ct)
        // One identity implementation: the online re-scan
        // (§F.4) and the offline paths share
        // VerifyCandidateAsync, so the two scans can never
        // drift apart.
        => (await VerifyCandidateAsync(adapter, cfg, liveIp, ct)).Verified;

    /// <summary>Send every pending move report, keeping
    /// any that fail for the next flush. Called on every
    /// job-poll tick so a failed report is retried within
    /// ~30 seconds, not on the next 10-minute
    /// reconciliation run.</summary>
    public async Task FlushMoveReportsAsync(CancellationToken ct)
    {
        foreach (var move in _pendingMoveReports.ToList())
        {
            var sent = await _dashboard.ReportPrinterMovedAsync(move.Name, move.Type, move.OldIp, move.NewIp, move.Evidence, move.Serial, ct);
            if (sent)
            {
                _pendingMoveReports.Remove(move);
                Program.Log($"[discovery] Dashboard notified: '{move.Name}' moved {move.OldIp} -> {move.NewIp}.");
            }
            else
            {
                Program.Log($"[discovery] Move report for '{move.Name}' ({move.OldIp} -> {move.NewIp}) did not reach the dashboard; it stays pending and retries on the next poll.");
            }
        }
    }

    /// <summary>Apply one detected move to the in-memory
    /// config list and return its report tuple. The caller
    /// saves the config and sends the dashboard report.
    /// reportOldIp (§F.4 proactive re-scan only): the
    /// dashboard-recorded address the report names as the
    /// old IP, when it differs from the local config's IP
    /// (the local config already points at the live
    /// address). Snapshot/stream URL hosts matching EITHER
    /// the local IP or the recorded IP are rewritten onto
    /// the new address; null (the offline reconciler) keeps
    /// the old behavior exactly.</summary>
    private static (string Name, string Type, string OldIp, string NewIp, string Evidence, string Serial) ApplyMove(
        List<PrinterConfig> printers, int idx, string newIp, string evidence, string? reportOldIp = null)
    {
        var old = printers[idx];
        var oldIp = reportOldIp ?? old.Ip;
        // Rewrite snapshot/stream URL hosts ONLY when the
        // host is exactly the old IP — a URL pointing
        // elsewhere (or a hostname) is left alone. The
        // re-scan also rewrites hosts matching the stale
        // recorded address (the Oct 29 manual move had to
        // rewrite those too).
        string? RewriteUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return url;
            try
            {
                var uri = new Uri(url);
                if (string.Equals(uri.Host, old.Ip, StringComparison.OrdinalIgnoreCase) ||
                    (reportOldIp is not null && string.Equals(uri.Host, reportOldIp, StringComparison.OrdinalIgnoreCase)))
                {
                    var b = new UriBuilder(uri) { Host = newIp };
                    return b.Uri.ToString();
                }
            }
            catch { /* not a URL: leave it */ }
            return url;
        }
        printers[idx] = old with
        {
            Ip = newIp,
            SnapshotUrl = RewriteUrl(old.SnapshotUrl),
            StreamUrl = RewriteUrl(old.StreamUrl),
            SnapmakerSnapshotUrl = RewriteUrl(old.SnapmakerSnapshotUrl),
            SnapmakerStreamUrl = RewriteUrl(old.SnapmakerStreamUrl),
        };
        Program.Log($"[discovery] Printer '{old.Name}' moved {oldIp} -> {newIp} (matched by {evidence}).");
        return (old.Name, old.Type, oldIp, newIp, evidence, ReportSerial(old));
    }

    /// <summary>The serial identity key a move report
    /// carries (2026.1030.1511-farm-dedupe): Bambu = factory
    /// serial; Snapmaker = learned Moonraker hostname, else
    /// the configured serial.</summary>
    private static string ReportSerial(PrinterConfig cfg) =>
        string.Equals(cfg.Type, "snapmaker", StringComparison.OrdinalIgnoreCase)
            ? (!string.IsNullOrWhiteSpace(cfg.MoonrakerHostname) ? cfg.MoonrakerHostname : (cfg.Serial ?? ""))
            : (cfg.Serial ?? "");
}
