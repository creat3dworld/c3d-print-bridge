// C3D Print Bridge — supervisor core (Phase 1 of
// ROADMAP-PERFECT-BRIDGE.md, 2026.1211.2208-supervisor-core).
//
// Tonight's lesson (Dec 11, 2026): every outage was one stuck
// dependency freezing everything — Moonraker accepting TCP but
// never answering held the first tick (no heartbeat ~45 min),
// broken curl FTPS burned the Bambu's single FTPS slot, the
// updater hung unbounded. Phase 1 makes that shape impossible:
//
//   Bounded.RunAsync  — every operation gets a cancel time AND
//                       an abandon time. Work that ignores
//                       cancellation is abandoned, observed (no
//                       unobserved-exception), and reported as a
//                       timeout; the caller always moves on.
//   CircuitBreaker    — a dependency that keeps failing is
//                       backed off instead of hammered: N
//                       consecutive failures open the circuit for
//                       a cooldown (doubling to a cap), then ONE
//                       half-open probe decides close-or-reopen.
//   Supervisor        — registry of breakers by key
//                       ("printer:<name>", "dashboard", ...) with
//                       a snapshot for the health file, so the
//                       watchdog/dashboard see WHY, not just down.
//
// Local-only state: breaker names/states go in bridge-health.json
// (bridge <-> watchdog), never on the dashboard wire, so no
// CONTRACT.md entry is needed. Logging never throws (Program.Log
// rule); breaker transitions log once, not per skipped call.

using System.Collections.Concurrent;

namespace C3DBridge;

public enum CircuitState { Closed, Open, HalfOpen }

public sealed class CircuitBreaker
{
    private readonly object _gate = new();
    private readonly int _failureThreshold;
    private readonly TimeSpan _baseCooldown;
    private readonly TimeSpan _maxCooldown;
    private int _consecutiveFailures;
    private DateTime _openUntilUtc = DateTime.MinValue;
    private bool _probeInFlight;
    private string _lastError = "";

    public string Key { get; }

    public CircuitBreaker(string key, int failureThreshold = 3,
        TimeSpan? baseCooldown = null, TimeSpan? maxCooldown = null)
    {
        Key = key;
        _failureThreshold = Math.Max(1, failureThreshold);
        _baseCooldown = baseCooldown ?? TimeSpan.FromSeconds(60);
        _maxCooldown = maxCooldown ?? TimeSpan.FromSeconds(120);
    }

    public CircuitState State
    {
        get
        {
            lock (_gate)
            {
                if (_consecutiveFailures < _failureThreshold) return CircuitState.Closed;
                return DateTime.UtcNow >= _openUntilUtc ? CircuitState.HalfOpen : CircuitState.Open;
            }
        }
    }

    public int ConsecutiveFailures { get { lock (_gate) return _consecutiveFailures; } }
    public DateTime OpenUntilUtc { get { lock (_gate) return _openUntilUtc; } }
    public string LastError { get { lock (_gate) return _lastError; } }

    /// <summary>True when a call may proceed. Closed: always.
    /// Open: never (caller reports backed-off, does not hammer).
    /// Half-open: exactly one probe; concurrent callers skip.</summary>
    public bool TryAcquire()
    {
        lock (_gate)
        {
            if (_consecutiveFailures < _failureThreshold) return true;
            if (DateTime.UtcNow < _openUntilUtc) return false;
            if (_probeInFlight) return false;
            _probeInFlight = true;
            return true;
        }
    }

    public void RecordSuccess()
    {
        lock (_gate)
        {
            var wasOpen = _consecutiveFailures >= _failureThreshold;
            _consecutiveFailures = 0;
            _probeInFlight = false;
            _openUntilUtc = DateTime.MinValue;
            _lastError = "";
            if (wasOpen)
                Program.Log($"[supervisor] circuit '{Key}' closed — dependency answering again.");
        }
    }

    public void RecordFailure(string error)
    {
        lock (_gate)
        {
            _consecutiveFailures++;
            _probeInFlight = false;
            _lastError = error ?? "";
            if (_consecutiveFailures >= _failureThreshold)
            {
                // Cooldown doubles per failure past threshold, capped:
                // 60s, 120s, 120s... a wedged printer is probed at
                // most once a minute instead of eating a full poll
                // timeout every tick.
                var over = Math.Min(_consecutiveFailures - _failureThreshold, 4);
                var cooldown = TimeSpan.FromTicks(Math.Min(
                    _baseCooldown.Ticks << over, _maxCooldown.Ticks));
                _openUntilUtc = DateTime.UtcNow + cooldown;
                Program.Log($"[supervisor] circuit '{Key}' open after {_consecutiveFailures} consecutive failure(s) ({_lastError}); backing off {cooldown.TotalSeconds:F0}s, then one probe.");
            }
        }
    }

    public SupervisorCircuitSnapshot Snapshot() => new()
    {
        Key = Key,
        State = State.ToString().ToLowerInvariant(),
        ConsecutiveFailures = ConsecutiveFailures,
        OpenUntilUtc = OpenUntilUtc == DateTime.MinValue ? null : OpenUntilUtc,
        LastError = LastError,
    };
}

public sealed class SupervisorCircuitSnapshot
{
    public string Key { get; set; } = "";
    public string State { get; set; } = "closed";
    public int ConsecutiveFailures { get; set; }
    public DateTime? OpenUntilUtc { get; set; }
    public string LastError { get; set; } = "";
}

public static class Supervisor
{
    private static readonly ConcurrentDictionary<string, CircuitBreaker> Breakers =
        new(StringComparer.OrdinalIgnoreCase);

    public static CircuitBreaker For(string key, int failureThreshold = 3,
        TimeSpan? baseCooldown = null, TimeSpan? maxCooldown = null) =>
        Breakers.GetOrAdd(key, k => new CircuitBreaker(k, failureThreshold, baseCooldown, maxCooldown));

    public static List<SupervisorCircuitSnapshot> Snapshot() =>
        Breakers.Values.Select(b => b.Snapshot())
            .OrderBy(s => s.Key, StringComparer.OrdinalIgnoreCase).ToList();
}

/// <summary>Bounded execution: cancel at <paramref name="cancelAfter"/>,
/// abandon at <paramref name="abandonAfter"/> even if the work ignores
/// cancellation. Never throws for timeout/failure of the work itself;
/// only caller cancellation propagates.</summary>
public static class Bounded
{
    public sealed record Result<T>(bool Ok, T? Value, string Error, bool TimedOut, long ElapsedMs);

    public static async Task<Result<T>> RunAsync<T>(
        string name,
        Func<CancellationToken, Task<T>> work,
        TimeSpan cancelAfter,
        TimeSpan abandonAfter,
        CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(cancelAfter);
        Task<T> task;
        try { task = work(cts.Token); }
        catch (Exception ex)
        {
            return new Result<T>(false, default, ex.Message, false,
                (long)(DateTime.UtcNow - started).TotalMilliseconds);
        }
        try
        {
            var value = await task.WaitAsync(abandonAfter, ct);
            return new Result<T>(true, value, "", false,
                (long)(DateTime.UtcNow - started).TotalMilliseconds);
        }
        catch (TimeoutException)
        {
            // Abandoned: observe any later fault so it never surfaces
            // as an unobserved task exception, then move on.
            _ = task.ContinueWith(t => { _ = t.Exception; },
                TaskContinuationOptions.OnlyOnFaulted);
            Program.Log($"[supervisor] '{name}' abandoned after {abandonAfter.TotalSeconds:F0}s hard cap (work ignored cancellation).");
            return new Result<T>(false, default,
                $"timed out after {abandonAfter.TotalSeconds:F0}s (hard cap)", true,
                (long)(DateTime.UtcNow - started).TotalMilliseconds);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Program.Log($"[supervisor] '{name}' timed out after {cancelAfter.TotalSeconds:F0}s.");
            return new Result<T>(false, default,
                $"timed out after {cancelAfter.TotalSeconds:F0}s", true,
                (long)(DateTime.UtcNow - started).TotalMilliseconds);
        }
        catch (Exception ex)
        {
            return new Result<T>(false, default, ex.Message, false,
                (long)(DateTime.UtcNow - started).TotalMilliseconds);
        }
    }

    /// <summary>Void-work overload for startup sections that must
    /// never delay the loop (camera discovery, access-code sync).</summary>
    public static async Task<Result<bool>> RunAsync(
        string name,
        Func<CancellationToken, Task> work,
        TimeSpan cancelAfter,
        TimeSpan abandonAfter,
        CancellationToken ct) =>
        await RunAsync(name, async token => { await work(token); return true; },
            cancelAfter, abandonAfter, ct);
}

/// <summary>Phase 2 tick isolation (2026.1211.2227-tick-isolation).
/// Every tick section runs single-flight under a cancel+abandon
/// budget. A section that ignores cancellation is abandoned for
/// THIS tick (tick + heartbeat move on) but keeps its gate until
/// the underlying work truly finishes, so the next tick skips
/// that one section instead of starting a duplicate — critical
/// for dispatch sections, where a duplicate could double-send.
/// Other sections are unaffected. Metrics snapshot to health.</summary>
public sealed class SectionSnapshot
{
    public string Name { get; set; } = "";
    public bool Running { get; set; }
    public DateTime? RunningSinceUtc { get; set; }
    public DateTime? LastCompletedUtc { get; set; }
    public long LastDurationMs { get; set; }
    public long Runs { get; set; }
    public long Timeouts { get; set; }
    public long Skipped { get; set; }
    public string LastError { get; set; } = "";
}

public static class Sections
{
    private sealed class State
    {
        public Task? InFlight;
        public long ClaimId;
        public bool Claimed;
        public DateTime RunningSinceUtc;
        public TimeSpan AbandonAfter;
        public DateTime? LastCompletedUtc;
        public long LastDurationMs;
        public long Runs;
        public long Timeouts;
        public long Skipped;
        public string LastError = "";
        public DateTime LastSkipLogUtc = DateTime.MinValue;
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<string, State> States =
        new(StringComparer.OrdinalIgnoreCase);

    private static State For(string name)
    {
        lock (Gate)
        {
            if (!States.TryGetValue(name, out var s)) { s = new State(); States[name] = s; }
            return s;
        }
    }

    public static List<SectionSnapshot> Snapshot()
    {
        lock (Gate)
            return States.Select(kv => new SectionSnapshot
            {
                Name = kv.Key,
                Running = kv.Value.Claimed,
                RunningSinceUtc = kv.Value.Claimed ? kv.Value.RunningSinceUtc : null,
                LastCompletedUtc = kv.Value.LastCompletedUtc,
                LastDurationMs = kv.Value.LastDurationMs,
                Runs = kv.Value.Runs,
                Timeouts = kv.Value.Timeouts,
                Skipped = kv.Value.Skipped,
                LastError = kv.Value.LastError,
            }).OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    // Claim installs a placeholder task + claim id under
    // the lock BEFORE work starts: a concurrent RunAsync can
    // never also claim in the window before the real task is
    // assigned. Finish/metrics apply only to the current
    // claim, so force-released abandoned work cannot clear
    // or overwrite its successor.
    private static bool TryClaim(string name, State s, out long claimId)
    {
        lock (Gate)
        {
            claimId = 0;
            if (s.Claimed)
            {
                if (DateTime.UtcNow - s.RunningSinceUtc > s.AbandonAfter + TimeSpan.FromSeconds(180))
                {
                    Program.Log($"[section] '{name}' gate force-released: abandoned work still running since {s.RunningSinceUtc:HH:mm:ss}Z, past its lease. Section resumes; job-level guards prevent duplicates.");
                    s.Claimed = false;
                    s.InFlight = null;
                }
                else
                {
                    s.Skipped++;
                    if (DateTime.UtcNow - s.LastSkipLogUtc >= TimeSpan.FromMinutes(1))
                    {
                        s.LastSkipLogUtc = DateTime.UtcNow;
                        Program.Log($"[section] '{name}' still running since {s.RunningSinceUtc:HH:mm:ss}Z (abandoned earlier or long); skipping this tick, other sections continue.");
                    }
                    return false;
                }
            }
            claimId = ++s.ClaimId;
            s.Claimed = true;
            s.InFlight = new TaskCompletionSource().Task; // placeholder
            s.RunningSinceUtc = DateTime.UtcNow;
            s.Runs++;
            return true;
        }
    }

    private static void Finish(string name, State s, long claimId, DateTime started, string error, bool timedOut)
    {
        lock (Gate)
        {
            if (s.ClaimId != claimId || !s.Claimed) return; // superseded claim
            s.Claimed = false;
            s.InFlight = null;
            s.LastCompletedUtc = DateTime.UtcNow;
            s.LastDurationMs = (long)(DateTime.UtcNow - started).TotalMilliseconds;
            if (timedOut) s.Timeouts++;
            s.LastError = error ?? "";
        }
    }

    public static async Task<Bounded.Result<T>> RunAsync<T>(
        string name, Func<CancellationToken, Task<T>> work,
        TimeSpan cancelAfter, TimeSpan abandonAfter,
        CancellationToken ct, T fallback)
    {
        var s = For(name);
        lock (Gate) s.AbandonAfter = abandonAfter;
        if (!TryClaim(name, s, out var claimId))
            return new Bounded.Result<T>(false, fallback,
                "skipped: previous run still in flight", true, 0);
        var started = DateTime.UtcNow;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(cancelAfter);
        Task<T> task;
        try { task = work(cts.Token); }
        catch (Exception ex)
        {
            cts.Dispose(); Finish(name, s, claimId, started, ex.Message, false);
            return new Bounded.Result<T>(false, fallback, ex.Message, false,
                (long)(DateTime.UtcNow - started).TotalMilliseconds);
        }
        lock (Gate) { if (s.ClaimId == claimId && s.Claimed) s.InFlight = task; }
        try
        {
            var value = await task.WaitAsync(abandonAfter, ct);
            cts.Dispose(); Finish(name, s, claimId, started, "", false);
            return new Bounded.Result<T>(true, value, "", false,
                (long)(DateTime.UtcNow - started).TotalMilliseconds);
        }
        catch (TimeoutException)
        {
            // Abandon for this tick; gate stays held by the real
            // task until it finishes (no duplicate next tick).
            lock (Gate) { if (s.ClaimId == claimId) { s.Timeouts++; s.LastError = $"abandoned after {abandonAfter.TotalSeconds:F0}s hard cap"; } }
            Program.Log($"[section] '{name}' abandoned after {abandonAfter.TotalSeconds:F0}s hard cap; tick continues, section gate held until work finishes.");
            _ = task.ContinueWith(t =>
            {
                var err = t.IsFaulted ? (t.Exception?.GetBaseException().Message ?? "faulted") : "";
                Finish(name, s, claimId, started, err, false);
                if (err != "") Program.Log($"[section] '{name}' abandoned work later faulted ({err}).");
                else Program.Log($"[section] '{name}' abandoned work eventually completed; gate released.");
                cts.Dispose();
            }, TaskContinuationOptions.ExecuteSynchronously);
            return new Bounded.Result<T>(false, fallback,
                $"timed out after {abandonAfter.TotalSeconds:F0}s (hard cap)", true,
                (long)(DateTime.UtcNow - started).TotalMilliseconds);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            cts.Dispose(); Finish(name, s, claimId, started, $"timed out after {cancelAfter.TotalSeconds:F0}s", true);
            Program.Log($"[section] '{name}' timed out after {cancelAfter.TotalSeconds:F0}s; tick continues.");
            return new Bounded.Result<T>(false, fallback,
                $"timed out after {cancelAfter.TotalSeconds:F0}s", true,
                (long)(DateTime.UtcNow - started).TotalMilliseconds);
        }
        catch (Exception ex)
        {
            cts.Dispose(); Finish(name, s, claimId, started, ex.Message, false);
            return new Bounded.Result<T>(false, fallback, ex.Message, false,
                (long)(DateTime.UtcNow - started).TotalMilliseconds);
        }
    }

    public static async Task<bool> RunAsync(
        string name, Func<CancellationToken, Task> work,
        TimeSpan cancelAfter, TimeSpan abandonAfter, CancellationToken ct)
    {
        var r = await RunAsync(name, async token => { await work(token); return true; },
            cancelAfter, abandonAfter, ct, false);
        return r.Ok;
    }

    /// <summary>Detached but bounded + single-flight: replaces
    /// bare fire-and-forget (which could pile up unbounded).</summary>
    public static void StartDetached(string name, Func<CancellationToken, Task> work,
        TimeSpan cancelAfter, TimeSpan abandonAfter)
    {
        _ = RunAsync(name, work, cancelAfter, abandonAfter, CancellationToken.None);
    }
}
