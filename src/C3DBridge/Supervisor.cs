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
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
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
