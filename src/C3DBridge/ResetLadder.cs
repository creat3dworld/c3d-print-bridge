// C3D Print Bridge — drop-all & reset ladder
// (2026.1212.1101-drop-all-reset-ladder, Marlena Dec 12 2026:
// "Dashboard should be able to send a drop all and reset
// command" + approved bundle: reset ladder, auto-trigger,
// never drop printing/paused, drain countdown + last reset
// visible, bridge ack, queue preserved, health score).
//
// Ladder (per printer, auto-escalates if not cleared):
//   1 drop sends + FTPS reset (cancel in-flight send tokens,
//     dispose FTPS pool lease/queue, clear send gate, drain)
//   2 MQTT/connection reconnect (fresh live status fetch)
//   3 bridge restart (detached schtasks End+Run as Admin task)
//   4 printer reboot ONLY if idle (never printing/paused)
// Each step acks to the dashboard (control-report detail +
// status-push reset fields). Jobs are never failed/deleted:
// dropped sends return to queued dashboard-side with the
// exact reason and software redispatches after drain.

using System.Collections.Concurrent;
using System.Text.Json;

namespace C3DBridge;

/// <summary>In-flight send cancellation registry: every
/// background send registers its token source by printer+job
/// so drop-all can cancel it immediately (disposing FTPS
/// sockets via the upload's own cancellation paths).</summary>
internal static class SendRegistry
{
    private static readonly ConcurrentDictionary<string, (string Printer, CancellationTokenSource Cts)> Sends =
        new(StringComparer.OrdinalIgnoreCase);

    internal static void Register(string printer, string jobId, CancellationTokenSource cts) =>
        Sends[jobId] = (printer, cts);

    internal static void Unregister(string jobId) => Sends.TryRemove(jobId, out _);

    /// <summary>Cancel every in-flight send for one printer
    /// (null/empty = all printers). Returns dropped job ids.</summary>
    internal static List<string> DropAll(string? printer)
    {
        var dropped = new List<string>();
        foreach (var (jobId, entry) in Sends.ToList())
        {
            if (!string.IsNullOrWhiteSpace(printer)
                && !string.Equals(entry.Printer, printer, StringComparison.OrdinalIgnoreCase))
                continue;
            try { entry.Cts.Cancel(); } catch { /* already disposed */ }
            dropped.Add(jobId);
            Sends.TryRemove(jobId, out _);
        }
        return dropped;
    }

    internal static int InFlight(string? printer) => Sends.Values.Count(e =>
        string.IsNullOrWhiteSpace(printer)
        || string.Equals(e.Printer, printer, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Per-printer reset state shown on the dashboard:
/// last reset time/reason/result/step + drain countdown.</summary>
internal sealed record ResetState(
    string Printer, int Step, string Reason, string Result,
    DateTime AtUtc, DateTime DrainUntilUtc);

internal static class ResetLadderState
{
    private static readonly ConcurrentDictionary<string, ResetState> States =
        new(StringComparer.OrdinalIgnoreCase);
    // Escalation bookkeeping: when the current ladder started
    // and which step runs next if the fault has not cleared.
    // 2026.1212.1243: explicit record — ValueTuple JSON
    // serialization silently dropped pending escalation on
    // restart (step 3 restart killed step 4). StartedUtc is
    // the outcome baseline: ladder clears ONLY on FTPS
    // success / printing after StartedUtc, never on ack.
    internal sealed record PendingEntry(string Printer, int NextStep, DateTime DueUtc, string Reason, DateTime StartedUtc, long Generation = 0);
    private static readonly ConcurrentDictionary<string, PendingEntry> Pending =
        new(StringComparer.OrdinalIgnoreCase);

    internal static readonly TimeSpan EscalateAfter = TimeSpan.FromMinutes(3);
    internal static readonly TimeSpan DrainAfterReset = TimeSpan.FromSeconds(60);

    // 2026.1212.1151: ladder state + pending escalation are
    // PERSISTED. Step 3 restarts the bridge; in-memory Pending
    // died with the process, so step 4 (printer reboot) could
    // never fire and the ack vanished (Dec 12 11:39 reset, no
    // ack visible, X2D 421 persisted). File in AppDir beside
    // bridge-health.json; loaded once at first use.
    private static string StateFile => Path.Combine(Config.AppDir, "reset-ladder-state.json");
    private static bool _loaded;
    private static readonly object PersistGate = new();
    // Generation is PERSISTED (2026.1212.1630-final-reaudit-fixes):
    // it used to live only in memory, so after a bridge restart
    // _generation reset to 0 and every persisted pending entry
    // carrying generation > 0 was dropped as stale by
    // DueEscalations — step 4 after a step-3 restart never fired.
    private sealed record Persisted(List<ResetState> States, List<PendingEntry> Pending, DateTime LastBridgeRestartUtc = default, bool AutoResetOff = false, long CancelledAtUnix = 0, long CancelledSeq = 0, long Generation = 0);
    private static DateTime _lastBridgeRestartUtc;
    private static bool _autoResetOff;
    // 2026.1212.1617-reaudit-fixes: ladder generation. A
    // cancel (or ON transition) bumps it; a due entry removed
    // before the cancel carries the old generation and must
    // not execute/record/schedule after it.
    private static long _generation;
    internal static long Generation { get { EnsureLoaded(); lock (PersistGate) return _generation; } }
    private static long _cancelledAtUnix;
    private static long _cancelledSeq;
    private static void EnsureLoaded()
    {
        lock (PersistGate)
        {
            if (_loaded) return; _loaded = true;
            try
            {
                if (!File.Exists(StateFile)) return;
                var doc = JsonSerializer.Deserialize<Persisted>(File.ReadAllText(StateFile));
                if (doc is null) return;
                foreach (var st in doc.States) States[st.Printer] = st;
                _lastBridgeRestartUtc = doc.LastBridgeRestartUtc;
                _autoResetOff = doc.AutoResetOff; _cancelledAtUnix = doc.CancelledAtUnix; _cancelledSeq = doc.CancelledSeq;
                _generation = doc.Generation;
                foreach (var pe in doc.Pending)
                    if (pe.NextStep is >= 2 and <= 4 && !string.IsNullOrWhiteSpace(pe.Printer))
                    {
                        Pending[pe.Printer] = pe with { StartedUtc = pe.StartedUtc == default ? DateTime.UtcNow : pe.StartedUtc };
                        // Legacy state files (pre-generation-persist)
                        // carry pending entries with Generation > 0
                        // and no persisted generation: adopt the
                        // entries' generation instead of dropping
                        // them as stale on first load.
                        if (pe.Generation > _generation) _generation = pe.Generation;
                    }
            }
            catch { /* corrupt state never blocks the ladder */ }
        }
    }
    private static void Persist()
    {
        lock (PersistGate)
        {
            try
            {
                Directory.CreateDirectory(Config.AppDir);
                var doc = new Persisted(States.Values.ToList(), Pending.Values.ToList(), _lastBridgeRestartUtc, _autoResetOff, _cancelledAtUnix, _cancelledSeq, _generation);
                // (G) atomic persist: temp + move, so a kill
                // mid-write never leaves a torn state file.
                // Resolve the shared-state symlink first —
                // moving over the LINK would replace it with
                // a slot-local file and break A/B sharing.
                var target = StateFile;
                try
                {
                    var link = new FileInfo(StateFile).LinkTarget;
                    if (!string.IsNullOrWhiteSpace(link))
                        target = Path.IsPathRooted(link) ? link
                            : Path.GetFullPath(Path.Combine(Config.AppDir, link));
                }
                catch { }
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                var tmp = target + ".tmp-" + Environment.ProcessId;
                File.WriteAllText(tmp, JsonSerializer.Serialize(doc));
                File.Move(tmp, target, overwrite: true);
            }
            catch { }
        }
    }
    internal static void Record(string printer, int step, string reason, string result, TimeSpan drain)
    {
        lock (PersistGate)
        {
            EnsureLoaded();
            var now = DateTime.UtcNow;
            States[printer] = new ResetState(printer, step, reason, result, now, now + drain);
            Persist();
        }
    }

    internal static ResetState? For(string printer)
    { EnsureLoaded(); return States.TryGetValue(printer, out var s) ? s : null; }

    internal static IReadOnlyCollection<ResetState> All => States.Values.ToList();

    internal static PendingEntry? PendingFor(string printer)
    { EnsureLoaded(); return Pending.TryGetValue(printer, out var e) ? e : null; }
    // Never downgrade: a re-triggered step-1 reset (auto-reset
    // every ~5 min Dec 12) overwrote pending step 3/4 with
    // step 2, so the ladder never escalated. Scheduling a
    // step <= the pending step is a no-op keeping StartedUtc.
    internal static PendingEntry ScheduleEscalation(string printer, int nextStep, string reason, DateTime? dueUtc = null, DateTime? startedUtc = null)
    {
        EnsureLoaded();
        lock (PersistGate)
        {
            // 2026.1212.1527: OFF known = no ladder step is
            // ever scheduled (manual step 1 still runs; its
            // escalation does not).
            if (_autoResetOff) return new PendingEntry(printer, nextStep, DateTime.MaxValue, reason, startedUtc ?? DateTime.UtcNow, _generation);
            return ScheduleLocked(printer, nextStep, reason, dueUtc, startedUtc);
        }
    }
    // Caller must hold PersistGate and have checked OFF.
    // StartedUtc is the LADDER's start, preserved across every
    // deferral/reschedule (2026.1212.1630-final-reaudit-fixes):
    // DueEscalations removes the entry before the tick runs, so
    // a reschedule that only looked at Pending restarted the
    // clock every 5 minutes and the 2h bound never fired. The
    // tick passes entry.StartedUtc back in; an existing pending
    // entry's earlier start also wins.
    private static PendingEntry ScheduleLocked(string printer, int nextStep, string reason, DateTime? dueUtc, DateTime? startedUtc)
    {
        Pending.TryGetValue(printer, out var cur);
        if (cur is not null && cur.Generation != _generation) cur = null; // stale-generation pending never blocks a fresh ladder
        if (cur is not null && cur.NextStep >= nextStep) return cur;
        var started = startedUtc ?? DateTime.UtcNow;
        if (cur is not null && cur.StartedUtc < started) started = cur.StartedUtc;
        var entry = new PendingEntry(printer, nextStep, dueUtc ?? DateTime.UtcNow + EscalateAfter, reason, started, _generation);
        Pending[printer] = entry; Persist(); return entry;
    }
    /// <summary>Schedule only if the generation the caller
    /// started under is still current — checked atomically
    /// under PersistGate, so a cancel landing between the
    /// caller's Current() check and the schedule cannot
    /// resurrect a cancelled ladder. Preserves StartedUtc.</summary>
    internal static bool ScheduleEscalationIfCurrent(long generation, string printer, int nextStep, string reason, DateTime? dueUtc = null, DateTime? startedUtc = null)
    {
        EnsureLoaded();
        lock (PersistGate)
        {
            if (_autoResetOff || generation != _generation) return false;
            ScheduleLocked(printer, nextStep, reason, dueUtc, startedUtc);
            return true;
        }
    }
    internal static bool ScheduleEscalationIfCurrent(PendingEntry entry, int nextStep, string reason, DateTime? dueUtc = null) =>
        ScheduleEscalationIfCurrent(entry.Generation, entry.Printer, nextStep, reason, dueUtc, entry.StartedUtc);
    internal static bool OutcomeCleared(string host, DateTime startedUtc, string? state)
    {
        var st = (state ?? "").ToLowerInvariant();
        if (st.Contains("print")) return true;
        var ok = FtpsHealth.LastSuccessUtc(host);
        return ok is not null && ok > startedUtc;
    }
    // 2026.1212.1503-autoreset-off-clears-ladder: auto-reset
    // OFF saved 14:52 Dec 12 but the persisted ladder kept
    // restarting the bridge and the collar never dispatched
    // after 14:48. Cancel = wipe ALL pending + state,
    // persisted, so no step can fire after. Returns counts.
    internal static (int Pending, int States) ClearAll(long cancelledAtUnix = 0, long cancelledSeq = 0)
    {
        lock (PersistGate)
        {
            EnsureLoaded();
            var n = Pending.Count; var s = States.Count;
            Pending.Clear(); States.Clear();
            _generation++;
            _autoResetOff = true;
            if (cancelledAtUnix > 0) _cancelledAtUnix = Math.Max(_cancelledAtUnix, cancelledAtUnix);
            if (cancelledSeq > 0) _cancelledSeq = Math.Max(_cancelledSeq, cancelledSeq);
            Persist();
            return (n, s);
        }
    }
    internal static void NoteCancelledThreshold(long cancelledAtUnix, long cancelledSeq)
    {
        lock (PersistGate)
        {
            EnsureLoaded();
            var changed = false;
            if (cancelledAtUnix > _cancelledAtUnix) { _cancelledAtUnix = cancelledAtUnix; changed = true; }
            if (cancelledSeq > _cancelledSeq) { _cancelledSeq = cancelledSeq; changed = true; }
            if (changed) Persist();
        }
    }
    internal static long CancelledSeq { get { EnsureLoaded(); return _cancelledSeq; } }
    // Fresh manual tap after OFF: sequence decides same-
    // second order; legacy (no seq) needs strict >.
    internal static bool IsFreshManual(long controlSeq, long setUnix) =>
        controlSeq > 0 && CancelledSeq > 0
            ? controlSeq > CancelledSeq
            : setUnix > CancelledAtUnix;
    internal static bool AutoResetOff { get { EnsureLoaded(); return _autoResetOff; } }
    internal static long CancelledAtUnix { get { EnsureLoaded(); return _cancelledAtUnix; } }
    internal static void NoteAutoResetOn() { lock (PersistGate) { EnsureLoaded(); if (_autoResetOff) { _autoResetOff = false; _cancelledSeq = 0; _generation++; Persist(); } } }
    internal static bool IsCurrent(long generation)
    { lock (PersistGate) { EnsureLoaded(); return !_autoResetOff && generation == _generation; } }
    internal static bool RecordIfCurrent(string printer, int step, string reason, string result, TimeSpan drain, long generation)
    {
        if (!IsCurrent(generation)) return false;
        Record(printer, step, reason, result, drain);
        return IsCurrent(generation);
    }
    // Ladder bridge restart at most once per hour, persisted
    // across the restart itself. Claim only when firing.
    internal static bool TryClaimBridgeRestart(out DateTime nextAllowedUtc, out DateTime claimedUtc, out DateTime previousUtc)
    {
        lock (PersistGate)
        {
            EnsureLoaded();
            previousUtc = _lastBridgeRestartUtc;
            claimedUtc = default;
            nextAllowedUtc = _lastBridgeRestartUtc + TimeSpan.FromHours(1);
            if (_lastBridgeRestartUtc != default && DateTime.UtcNow < nextAllowedUtc) return false;
            _lastBridgeRestartUtc = DateTime.UtcNow; claimedUtc = _lastBridgeRestartUtc; Persist();
            nextAllowedUtc = _lastBridgeRestartUtc + TimeSpan.FromHours(1);
            return true;
        }
    }
    /// <summary>Give back a restart claim that never fired
    /// (send appeared / ladder cancelled at fire time): the
    /// claim used to be burned, deferring the retry a full
    /// hour for a restart that never happened. Only the exact
    /// claim holder can release, and only to its own previous
    /// value — a later claim is never rewound.</summary>
    internal static void ReleaseBridgeRestartClaim(DateTime claimedUtc, DateTime previousUtc)
    {
        lock (PersistGate)
        {
            EnsureLoaded();
            if (claimedUtc != default && _lastBridgeRestartUtc == claimedUtc)
            {
                _lastBridgeRestartUtc = previousUtc; Persist();
            }
        }
    }
    internal static DateTime LastBridgeRestartUtc { get { EnsureLoaded(); return _lastBridgeRestartUtc; } }
    internal static void ClearEscalation(string printer)
    { lock (PersistGate) { EnsureLoaded(); Pending.TryRemove(printer, out _); Persist(); } }

    /// <summary>Escalations due now (removed as returned).</summary>
    internal static List<PendingEntry> DueEscalations()
    {
        lock (PersistGate)
        {
            EnsureLoaded();
            if (_autoResetOff) { if (Pending.Count > 0) { Pending.Clear(); Persist(); } return new List<PendingEntry>(); }
            var due = new List<PendingEntry>();
            var removed = 0;
            foreach (var (printer, p) in Pending.ToList())
                if (p.DueUtc <= DateTime.UtcNow && Pending.TryRemove(printer, out _))
                {
                    removed++;
                    if (p.Generation == _generation) due.Add(p);
                }
            if (removed > 0) Persist();
            return due;
        }
    }

    /// <summary>Health score 0-100 from FTPS failures/stalls
    /// (last hour) + heartbeat age. 100 = clean. Auto-suggest
    /// reset below 60.</summary>
    internal static int HealthScore(int ftpsFailuresHour, int stallsHour, double heartbeatAgeSeconds)
    {
        var score = 100
            - Math.Min(50, ftpsFailuresHour * 10)
            - Math.Min(30, stallsHour * 15)
            - (heartbeatAgeSeconds > 180 ? 30 : heartbeatAgeSeconds > 90 ? 15 : heartbeatAgeSeconds > 45 ? 5 : 0);
        return Math.Clamp(score, 0, 100);
    }

    internal static bool SuggestReset(int score) => score < 60;
    /// <summary>2026.1212.1151: health must reflect printer
    /// state + upload failures — never 100 in error (P2S/X2D
    /// showed 100/100 Dec 12 with error + 421 upload failures,
    /// because counts were keyed by stale IP and state ignored).
    /// Error caps at 40, offline 20, any FTPS failure caps 85.</summary>
    internal static int HealthScoreForState(string? state, int failures, int stalls, double hbAge)
    {
        var score = HealthScore(failures, stalls, hbAge);
        var st = (state ?? "").Trim().ToLowerInvariant();
        if (st == "error" || st == "failed") score = Math.Min(score, 40);
        else if (st == "offline" || st == "unknown" || st == "") score = Math.Min(score, 20);
        if (failures > 0) score = Math.Min(score, 85 - Math.Min(45, (failures - 1) * 10));
        if (stalls > 0) score = Math.Min(score, 80);
        return Math.Clamp(score, 0, 100);
    }
}

/// <summary>FTPS failure/stall counters per host (rolling
/// hour) feeding the health score. 2026.1213.0052: persisted
/// to ftps-health.json — in-memory only meant every bridge
/// update restart wiped ftps_failures_hour to 0, so the
/// dashboard FTPS-blocked guard read a clean row post-land
/// and re-dispatched straight into the FTPS wall (the loop
/// persisting after 2026.1213.0036-ftps-loop-break-u1).</summary>
internal static class FtpsHealth
{
    private static string HealthFile => Path.Combine(AppContext.BaseDirectory, "ftps-health.json");
    private sealed class HealthState
    {
        public Dictionary<string, List<DateTime>> Failures { get; set; } = new();
        public Dictionary<string, List<DateTime>> Stalls { get; set; } = new();
        public Dictionary<string, DateTime> Successes { get; set; } = new();
    }
    static FtpsHealth()
    {
        try
        {
            if (!File.Exists(HealthFile)) return;
            var st = System.Text.Json.JsonSerializer.Deserialize<HealthState>(File.ReadAllText(HealthFile));
            if (st is null) return;
            foreach (var kv in st.Failures) { var l = kv.Value.Where(t => t > DateTime.UtcNow.AddHours(-1)).ToList(); if (l.Count > 0) Failures[kv.Key] = l; }
            foreach (var kv in st.Stalls) { var l = kv.Value.Where(t => t > DateTime.UtcNow.AddHours(-1)).ToList(); if (l.Count > 0) Stalls[kv.Key] = l; }
            foreach (var kv in st.Successes) Successes[kv.Key] = kv.Value;
        }
        catch { }
    }
    private static void Persist()
    {
        try
        {
            var st = new HealthState
            {
                Failures = Failures.ToDictionary(kv => kv.Key, kv => kv.Value.ToList()),
                Stalls = Stalls.ToDictionary(kv => kv.Key, kv => kv.Value.ToList()),
                Successes = Successes.ToDictionary(kv => kv.Key, kv => kv.Value),
            };
            C3DBridge.Printers.FtpsPool.AtomicWriteShared(HealthFile, System.Text.Json.JsonSerializer.Serialize(st));
        }
        catch { }
    }
    /// <summary>Fold alias-keyed counters into the canonical
    /// printer key on bind (persisted rows may predate binding).</summary>
    internal static void Migrate(string alias, string canon)
    {
        lock (Gate)
        {
            foreach (var map in new[] { Failures, Stalls })
                if (map.TryRemove(alias, out var l))
                {
                    var dst = map.GetOrAdd(canon, _ => new List<DateTime>());
                    dst.AddRange(l); Prune(dst);
                }
            if (Successes.TryRemove(alias, out var s))
                Successes.AddOrUpdate(canon, s, (_, old) => old > s ? old : s);
            Persist();
        }
    }
    /// <summary>2026.1213.1830-identity-sticky-live-ip: identity merge/promotion
    /// proves prior FTPS failures were against stale identity/address — clear
    /// them so live printer is not FTPS-blocked by its purged twin.</summary>
    internal static void ClearForIdentityChange(string canon)
    {
        lock (Gate)
        {
            Failures.TryRemove(canon, out _); Stalls.TryRemove(canon, out _);
            Persist();
        }
        Program.Log($"[identity] Cleared stale-identity FTPS failure history for {canon}.");
    }
    private static readonly ConcurrentDictionary<string, List<DateTime>> Failures =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, List<DateTime>> Stalls =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Gate = new();

    private static string Key(string host) => C3DBridge.Printers.FtpsPool.CanonicalKey(host);
    // 2026.1213.0220-ftps-health-key-aggregate: health read
    // 0 while 3 upload failures looped — failures were noted
    // under serial:/name: canonical keys (0155) while the
    // status push counted by p.Ip only, and any IP spelling
    // not bound as an alias resolved to itself. A read now
    // aggregates EVERY stored key that resolves to the same
    // canonical printer, plus the identity forms themselves
    // (bare serial/name/IP, serial:/name: prefixed), so no
    // key spelling can hide a failure from the dashboard.
    private static HashSet<string> IdentityKeys(params string?[] identities)
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var canons = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in identities)
        {
            var t = (id ?? "").Trim();
            if (t.Length == 0) continue;
            keys.Add(t); keys.Add("serial:" + t); keys.Add("name:" + t);
            canons.Add(Key(t)); canons.Add(Key("serial:" + t)); canons.Add(Key("name:" + t));
        }
        foreach (var c in canons) keys.Add(c);
        return keys;
    }
    private static bool KeyMatches(string stored, HashSet<string> keys, HashSet<string> canons) =>
        keys.Contains(stored) || canons.Contains(Key(stored));
    internal static (int Failures, int Stalls) CountsFor(params string?[] identities)
    {
        lock (Gate)
        {
            var keys = IdentityKeys(identities);
            var canons = new HashSet<string>(keys.Select(Key), StringComparer.OrdinalIgnoreCase);
            int Count(ConcurrentDictionary<string, List<DateTime>> map)
            {
                var total = 0;
                foreach (var kv in map)
                    if (KeyMatches(kv.Key, keys, canons)) { Prune(kv.Value); total += kv.Value.Count; }
                return total;
            }
            return (Count(Failures), Count(Stalls));
        }
    }
    internal static DateTime? LastFailureFor(params string?[] identities)
    {
        lock (Gate)
        {
            var keys = IdentityKeys(identities);
            var canons = new HashSet<string>(keys.Select(Key), StringComparer.OrdinalIgnoreCase);
            DateTime? best = null;
            foreach (var kv in Failures)
                if (KeyMatches(kv.Key, keys, canons) && kv.Value.Count > 0)
                { var m = kv.Value.Max(); if (best is null || m > best) best = m; }
            return best;
        }
    }
    private static void Add(ConcurrentDictionary<string, List<DateTime>> map, string host)
    {
        lock (Gate)
        {
            var list = map.GetOrAdd(Key(host), _ => new List<DateTime>());
            list.Add(DateTime.UtcNow);
            Prune(list);
            Persist();
        }
    }

    private static void Prune(List<DateTime> list) =>
        list.RemoveAll(t => t < DateTime.UtcNow.AddHours(-1));

    private static readonly ConcurrentDictionary<string, DateTime> Successes = new(StringComparer.OrdinalIgnoreCase);
    internal static void NoteSuccess(string host) { lock (Gate) { var k=Key(host); Successes[k]=DateTime.UtcNow; Failures.TryRemove(k,out _); Stalls.TryRemove(k,out _); Persist(); } } // 1940: success proves FTPS works; stale failures must not FTPS-block
    internal static DateTime? LastSuccessUtc(string host) =>
        Successes.TryGetValue(Key(host), out var s) ? s : null;
    internal static void NoteFailure(string host) => Add(Failures, host);
    internal static DateTime? LastFailureUtc(string host)
    {
        lock (Gate)
        {
            return Failures.TryGetValue(Key(host), out var l) && l.Count > 0 ? l.Max() : null;
        }
    }
    internal static void NoteStall(string host) => Add(Stalls, host);

    internal static (int Failures, int Stalls) Counts(string host) => CountsFor(host);
}
