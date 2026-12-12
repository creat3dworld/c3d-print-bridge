// C3D Print Bridge — poll-loop health file (2026.1204.1795-watchdog).
//
// The bridge stamps one health snapshot per completed worker tick
// into bridge-health.json (next to bridge.log), so an EXTERNAL
// watchdog can tell the three failure shapes apart without
// guessing from the heartbeat:
//   - loop dead: last_tick_utc stops advancing (the worker loop
//     itself is hung — e.g. stuck in an await with no timeout).
//   - loop alive but no work: last_tick_utc advances while a
//     section stamp (last_job_poll_utc, last_thermal_poll_utc,
//     last_farm_poll_utc) goes stale — the Dec 4, 2026 failure,
//     diagnosed Dec 4, 19:36-19:52: the dashboard rejected the
//     bridge API key all day ("revoked or rotated"), the
//     job-poll block (jobs + thermal, same block) and the farm
//     poll were skipped on every tick, while the loop kept
//     ticking and the heartbeat stayed fresh. A restart
//     re-reading the key cleared it (PID 4200 -> 4260;
//     polling resumed 19:40:27; both pending thermal jobs
//     printed 19:40:21/19:40:23). The watchdog restarts on a
//     stale job/farm stamp with a fresh tick — that shape is
//     the tripwire, not the heartbeat.
//   - bridge down: no process at all (the health file is stale
//     or says "stopped").
//
// Each section stamps ONLY when it completes: a section that
// throws leaves its stamp stale, which is exactly the signal
// the watchdog reads. The heartbeat is deliberately NOT a
// health signal here — the Dec 4 stall proved a live
// heartbeat does not mean work is happening (same lesson as
// the 2026.1129.1777 stall resilience: the heartbeat is a
// different section of the same tick).
//
// The file is LOCAL ONLY (bridge <-> watchdog script). It is
// never sent to the dashboard, so it needs no CONTRACT.md
// entry and introduces no new dashboard wire name. The
// watchdog script (Watch-C3DBridge.ps1, repo root) is its
// only reader.
//
// The write is atomic (temp file + move) so the watchdog
// never reads a torn file, and it never throws: a health
// write must never crash the bridge (same rule as logging,
// 2026.1119.1756). A failed write is logged at most once
// per hour, not once per tick.

using System.Text.Json;

namespace C3DBridge;

public sealed class BridgeHealthPrinter
{
    public string Name { get; set; } = "";
    public string State { get; set; } = "unknown";
    public double? ProgressPercent { get; set; }
    public DateTime? LastProgressChangeUtc { get; set; }
}

public sealed class BridgeHealthSnapshot
{
    public string Version { get; set; } = Program.Version;
    public int Pid { get; set; } = Environment.ProcessId;
    // starting | running | stopped. "stopped" is written only
    // on a CLEAN shutdown (tray Exit / Ctrl+C): the watchdog
    // must never restart a bridge the owner stopped on
    // purpose. A kill (schtasks /End, crash, power loss)
    // never reaches the stopped write, so a restarted or
    // crashed bridge still reads "running".
    public string Status { get; set; } = "running";
    public DateTime StartedUtc { get; set; } = DateTime.UtcNow;
    public DateTime LastTickUtc { get; set; }
    public long TickCount { get; set; }
    public long LastTickMs { get; set; }
    public DateTime? LastStatusPollUtc { get; set; }
    public DateTime? LastJobPollUtc { get; set; }
    public DateTime? LastHeartbeatUtc { get; set; }
    public DateTime? LastThermalPollUtc { get; set; }
    // "" = the thermal poller has never run this session;
    // "ok" = the last run completed without throwing;
    // "error: ..." = the last run failed (stale stamp + this
    // reason is what the watchdog reads).
    public string LastThermalPoll { get; set; } = "";
    public DateTime? LastFarmPollUtc { get; set; }
    // 2026.1204.1795-watchdog, diagnosis amendment: whether
    // the bridge has an API key configured at all. A bridge
    // with NO key never runs the job/farm poll blocks by
    // design, so its section stamps stay null forever — the
    // watchdog must SKIP such a bridge (run setup; a restart
    // cannot help), never restart-loop it. The Worker sets
    // this from DashboardClient.HasKey on every health
    // write. Named HasApiKey (not HasKey) so the
    // duplicate-definition scan stays clean — DashboardClient
    // already owns a HasKey member.
    public bool HasApiKey { get; set; }
    // 2026.1204.1795-watchdog, diagnosis amendment: the most
    // recent tick on which the dashboard API key was
    // REJECTED (DashboardClient.KeyRejected — sticky within
    // a session: set on any plain 401, cleared only by a key
    // rotation adoption or a restart). Null = the key is not
    // currently rejected. The Worker stamps this on every
    // tick while rejected and clears it the tick the key is
    // accepted again, so the watchdog can tell the operator
    // the likely cause ("re-copy the key from the dashboard
    // settings") instead of restarting blind. A restart
    // re-reads the key and clears a TRANSIENT rejection
    // (Dec 4: restart cleared it, polling resumed); a
    // genuinely revoked/rotated key survives a restart, and
    // the watchdog's loop guard + NEEDS-HUMAN marker is the
    // right outcome there — never a restart loop.
    public DateTime? LastKeyRejectedUtc { get; set; }
    // 2026.1206.1805-update-notify: the version with a
    // verified update pending (null = none). Set by the
    // Worker from BridgeUpdateNotifier.PendingVersion on
    // every health write. Local-only, like the rest of
    // this file (never sent to the dashboard), so it
    // needs no CONTRACT.md entry.
    public string? PendingUpdateVersion { get; set; }
    public DateTime? PendingUpdateSinceUtc { get; set; }
    public bool UpdatePreempting { get; set; }
    public string? LastLoopError { get; set; }
    public DateTime? LastLoopErrorUtc { get; set; }
    public List<BridgeHealthPrinter> Printers { get; set; } = new();
    // 2026.1211.2208-supervisor-core (Phase 1): per-dependency
    // circuit-breaker states, local-only like the rest of this
    // file. An open circuit names the wedged dependency and its
    // backoff, so the watchdog/dashboard see why, not just down.
    public List<SupervisorCircuitSnapshot> Circuits { get; set; } = new();
    // 2026.1211.2227-tick-isolation (Phase 2): per-section
    // running/metrics, local-only. A section running far past
    // its budget + timeouts/skipped names the wedged section.
    public List<SectionSnapshot> Sections { get; set; } = new();
}

public static class BridgeHealth
{
    public static string HealthPath => Path.Combine(Config.AppDir, "bridge-health.json");

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };
    private static DateTime _lastWriteFailureLogUtc = DateTime.MinValue;
    private static readonly object _failureGate = new();
    private static readonly object _writeGate = new();
    private static DateTime _lastStartedUtc;
    private static long _lastTickCount = -1;

    /// <summary>Write the snapshot atomically (temp + move).
    /// Never throws: a health write must never crash the
    /// bridge. pathOverride exists for the harness only.</summary>
    public static void Write(BridgeHealthSnapshot snap, string? pathOverride = null)
    {
        // Serialized: concurrent writers shared one .tmp and
        // could move a torn snapshot. Unique temp per write,
        // and a stale tick never overwrites a newer one
        // (stopped always writes).
        lock (_writeGate)
        {
        try
        {
            if (pathOverride is null && snap.Status != "stopped"
                && snap.StartedUtc == _lastStartedUtc && snap.TickCount < _lastTickCount)
                return;
            var path = pathOverride ?? HealthPath;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var json = JsonSerializer.Serialize(ToJson(snap), JsonOptions);
            var tmp = path + ".tmp-" + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N");
            File.WriteAllText(tmp, json);
            File.Move(tmp, path, overwrite: true);
            if (pathOverride is null)
            {
                _lastStartedUtc = snap.StartedUtc;
                _lastTickCount = Math.Max(_lastTickCount, snap.TickCount);
            }
        }
        catch (Exception ex)
        {
            lock (_failureGate)
            {
                if (DateTime.UtcNow - _lastWriteFailureLogUtc < TimeSpan.FromHours(1)) return;
                _lastWriteFailureLogUtc = DateTime.UtcNow;
            }
            Program.Log($"[health] WARNING: could not write bridge-health.json ({ex.Message}); the watchdog cannot judge this bridge until the write succeeds.");
        }
        }
    }

    private static Dictionary<string, object?> ToJson(BridgeHealthSnapshot s)
    {
        var printers = new List<Dictionary<string, object?>>();
        foreach (var p in s.Printers)
        {
            printers.Add(new Dictionary<string, object?>
            {
                ["name"] = p.Name,
                ["state"] = p.State,
                ["progress_percent"] = p.ProgressPercent,
                ["last_progress_change_utc"] = Iso(p.LastProgressChangeUtc),
            });
        }
        return new Dictionary<string, object?>
        {
            ["version"] = s.Version,
            ["pid"] = s.Pid,
            ["status"] = s.Status,
            ["started_utc"] = Iso(s.StartedUtc),
            ["last_tick_utc"] = Iso(s.LastTickUtc),
            ["tick_count"] = s.TickCount,
            ["last_tick_ms"] = s.LastTickMs,
            ["last_status_poll_utc"] = Iso(s.LastStatusPollUtc),
            ["last_job_poll_utc"] = Iso(s.LastJobPollUtc),
            ["last_heartbeat_utc"] = Iso(s.LastHeartbeatUtc),
            ["last_thermal_poll_utc"] = Iso(s.LastThermalPollUtc),
            ["last_thermal_poll"] = s.LastThermalPoll,
            ["last_farm_poll_utc"] = Iso(s.LastFarmPollUtc),
            ["has_api_key"] = s.HasApiKey,
            ["last_key_rejected_utc"] = Iso(s.LastKeyRejectedUtc),
            ["pending_update_version"] = s.PendingUpdateVersion,
            ["pending_update_since_utc"] = Iso(s.PendingUpdateSinceUtc),
            ["update_preempting"] = s.UpdatePreempting,
            ["last_loop_error"] = s.LastLoopError,
            ["last_loop_error_utc"] = Iso(s.LastLoopErrorUtc),
            ["printers"] = printers,
            ["sections"] = s.Sections.Select(x => new Dictionary<string, object?>
            {
                ["name"] = x.Name,
                ["running"] = x.Running,
                ["running_since_utc"] = Iso(x.RunningSinceUtc),
                ["last_completed_utc"] = Iso(x.LastCompletedUtc),
                ["last_duration_ms"] = x.LastDurationMs,
                ["runs"] = x.Runs,
                ["timeouts"] = x.Timeouts,
                ["skipped"] = x.Skipped,
                ["last_error"] = x.LastError,
            }).ToList(),
            ["circuits"] = s.Circuits.Select(c => new Dictionary<string, object?>
            {
                ["key"] = c.Key,
                ["state"] = c.State,
                ["consecutive_failures"] = c.ConsecutiveFailures,
                ["open_until_utc"] = Iso(c.OpenUntilUtc),
                ["last_error"] = c.LastError,
            }).ToList(),
        };
    }

    private static string? Iso(DateTime dt) => dt == DateTime.MinValue
        ? null
        : dt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'");

    private static string? Iso(DateTime? dt) => dt is null ? null : Iso(dt.Value);
}
