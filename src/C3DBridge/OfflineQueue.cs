// C3D Print Bridge — offline-first queue + outbox
// (Bridge V2a, 2026.1207, CONTRACT.md §F.27).
//
// THE GAP (V1 report, Dec 7 2026): no local queue exists
// today — FarmPoller.PollAsync returns early when the poll
// fails, so a dashboard/site outage stops the farm cold
// even though the printers, the slicer and the files are
// all local. The only honest call at this scale is a
// persisted local queue: the bridge keeps working from
// the jobs it already fetched, and syncs results back
// when the site returns.
//
// WHAT THIS DOES, AND WHAT IT DOES NOT DO:
//  - On every successful farm poll the fetched jobs are
//    persisted (offline-queue.json next to
//    bridge-config.json), keyed by job id, with the raw
//    payload + the dispatch that was served with it.
//  - When a poll FAILS, the poller dispatches from the
//    stored jobs instead of returning early — but only
//    after the dashboard has been unreachable for 60
//    seconds (a blip never triggers local dispatch), only
//    for jobs stored < 24 hours ago, and never for a job
//    this bridge already started or is already tracking.
//    A locally-dispatched job whose dashboard record was
//    meanwhile cancelled is the known residual risk: the
//    60-second grace + 24-hour freshness bound it, and
//    the start is logged as a local-queue dispatch so it
//    is diagnosable. The bridge never invents a job: only
//    jobs the dashboard itself served, verbatim.
//  - Results the dashboard never received go to the
//    OUTBOX (same file): the endpoint + the exact JSON
//    payload. The outbox flushes in order when the site
//    returns; a transport failure stops the flush (the
//    rest stays queued); a 4xx refusal drops the entry
//    (the dashboard refuses it — retrying cannot help);
//    an entry that fails 10 times is dropped with a log
//    line, never retried forever. Heartbeats and status
//    pushes never enter the outbox — they are live-only
//    by design, and re-sending a stale status would lie.
//  - Never throws. A corrupt store file starts empty and
//    is rewritten on the next save.
using System.Text.Json;
using System.Text.Json.Serialization;

namespace C3DBridge;

/// <summary>One stored farm job: the raw payload the
/// dashboard served, verbatim, plus when it was fetched.
/// The payload is kept as JSON text so the store never
/// re-interprets a field the bridge does not model.</summary>
public sealed record OfflineQueuedJob
{
    [JsonPropertyName("job_id")] public string JobId { get; init; } = "";
    [JsonPropertyName("payload_json")] public string PayloadJson { get; init; } = "";
    [JsonPropertyName("fetched_unix")] public long FetchedUnix { get; init; }
    [JsonPropertyName("dispatch")] public string Dispatch { get; init; } = "";
}

/// <summary>One undelivered result: the endpoint path
/// (e.g. /wp-json/c3d-shipping/v1/farm/job-report) and
/// the exact JSON body that was POSTed. The flush
/// re-POSTs it verbatim — the dashboard dedupes by
/// job id + status, exactly as it does a live report.</summary>
public sealed record OfflineOutboxEntry
{
    [JsonPropertyName("endpoint")] public string Endpoint { get; init; } = "";
    [JsonPropertyName("payload_json")] public string PayloadJson { get; init; } = "";
    [JsonPropertyName("queued_unix")] public long QueuedUnix { get; init; }
    [JsonPropertyName("attempts")] public int Attempts { get; init; }
}

/// <summary>Persisted offline queue + outbox. Pure logic
/// except for the file load/save, which never throws.
/// All decisions take an explicit `now` so the harness
/// can drive the clocks.</summary>
public sealed class OfflineQueue
{
    /// <summary>A dashboard blip must last this long
    /// before the bridge dispatches from stored jobs.</summary>
    public static readonly TimeSpan OfflineGrace = TimeSpan.FromSeconds(60);

    /// <summary>A stored job older than this is never
    /// dispatched — the dashboard may have cancelled or
    /// changed it since.</summary>
    public static readonly TimeSpan MaxJobAge = TimeSpan.FromHours(24);

    /// <summary>An outbox entry is dropped after this
    /// many failed flush attempts.</summary>
    public const int MaxOutboxAttempts = 10;

    /// <summary>A stored job older than this is pruned
    /// from the file even when never dispatched (7 days:
    /// long past any dispatch window, kept only so a
    /// long outage's history is not lost instantly).</summary>
    public static readonly TimeSpan MaxStoredAge = TimeSpan.FromDays(7);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static string FilePathForAppDir(string appDir) => Path.Combine(appDir, "offline-queue.json");
    public static OfflineQueue ForAppDir(string appDir) => new(FilePathForAppDir(appDir));

    private sealed record StoreFile
    {
        [JsonPropertyName("jobs")] public List<OfflineQueuedJob> Jobs { get; init; } = new();
        [JsonPropertyName("outbox")] public List<OfflineOutboxEntry> Outbox { get; init; } = new();
    }

    private readonly string _path;
    private readonly Dictionary<string, OfflineQueuedJob> _jobs = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<OfflineOutboxEntry> _outbox = new();
    private bool _dirty;
    private DateTime _lastSaveUtc = DateTime.MinValue;
    private static readonly TimeSpan MinSaveInterval = TimeSpan.FromMinutes(1);

    public OfflineQueue(string path)
    {
        _path = path;
        try
        {
            if (File.Exists(_path))
            {
                var loaded = JsonSerializer.Deserialize<StoreFile>(File.ReadAllText(_path), JsonOptions);
                if (loaded is not null)
                {
                    foreach (var j in loaded.Jobs)
                        if (!string.IsNullOrWhiteSpace(j.JobId) && !_jobs.ContainsKey(j.JobId))
                            _jobs[j.JobId] = j;
                    _outbox.AddRange(loaded.Outbox);
                }
            }
        }
        catch { /* corrupt file: start empty, rewrite on save */ }
    }

    public int StoredJobCount => _jobs.Count;
    public int OutboxCount => _outbox.Count;
    public IReadOnlyList<OfflineOutboxEntry> OutboxEntries => _outbox.AsReadOnly();

    /// <summary>Replace the stored jobs with the fresh
    /// poll result (verbatim payloads). Jobs the
    /// dashboard no longer serves drop out of the store
    /// — a cancelled job must not linger for a later
    /// offline dispatch. The outbox is untouched.</summary>
    public void ReplaceJobs(IReadOnlyList<(string JobId, string PayloadJson, string Dispatch)> fetched, DateTime now)
    {
        var fetchedUnix = new DateTimeOffset(now).ToUnixTimeSeconds();
        var next = new Dictionary<string, OfflineQueuedJob>(StringComparer.OrdinalIgnoreCase);
        foreach (var (jobId, payload, dispatch) in fetched)
        {
            if (string.IsNullOrWhiteSpace(jobId) || string.IsNullOrWhiteSpace(payload)) continue;
            next[jobId] = new OfflineQueuedJob { JobId = jobId, PayloadJson = payload, Dispatch = dispatch ?? "", FetchedUnix = fetchedUnix };
        }
        _jobs.Clear();
        foreach (var kv in next) _jobs[kv.Key] = kv.Value;
        _dirty = true;
        SaveIfDue(now);
    }

    /// <summary>Jobs eligible for offline dispatch right
    /// now: stored, fresh (< 24 h), dispatch == "start",
    /// not already started/tracked by this bridge, and
    /// only once the dashboard has been unreachable
    /// longer than the grace. Anything else is left
    /// alone — a stale or non-start job is never
    /// dispatched from the store.</summary>
    public IReadOnlyList<OfflineQueuedJob> DispatchableJobs(
        DateTime now, DateTime dashboardUnreachableSinceUtc,
        IReadOnlySet<string> alreadyStartedJobIds)
    {
        if (now - dashboardUnreachableSinceUtc < OfflineGrace) return Array.Empty<OfflineQueuedJob>();
        var result = new List<OfflineQueuedJob>();
        foreach (var job in _jobs.Values)
        {
            if (!string.Equals((job.Dispatch ?? "").Trim(), "start", StringComparison.OrdinalIgnoreCase)) continue;
            if (alreadyStartedJobIds.Contains(job.JobId)) continue;
            if (now - DateTimeOffset.FromUnixTimeSeconds(job.FetchedUnix).UtcDateTime > MaxJobAge) continue;
            result.Add(job);
        }
        return result;
    }

    /// <summary>Drop one stored job (it was dispatched
    /// locally, or the dashboard's next poll superseded
    /// it). Never throws.</summary>
    public void RemoveJob(string jobId)
    {
        if (string.IsNullOrWhiteSpace(jobId)) return;
        if (_jobs.Remove(jobId)) _dirty = true;
    }

    /// <summary>Prune stored jobs older than 7 days.
    /// Returns how many were dropped.</summary>
    public int PruneStaleJobs(DateTime now)
    {
        var before = _jobs.Count;
        var stale = _jobs.Values
            .Where(j => now - DateTimeOffset.FromUnixTimeSeconds(j.FetchedUnix).UtcDateTime > MaxStoredAge)
            .Select(j => j.JobId).ToList();
        foreach (var id in stale) _jobs.Remove(id);
        if (stale.Count > 0) _dirty = true;
        return before - _jobs.Count;
    }

    /// <summary>Queue one undelivered result. The same
    /// endpoint + payload is never queued twice (a
    /// report that failed twice in a row is one entry,
    /// not two).</summary>
    public void EnqueueOutbox(string endpoint, string payloadJson, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(payloadJson)) return;
        if (_outbox.Any(e => string.Equals(e.Endpoint, endpoint, StringComparison.OrdinalIgnoreCase)
            && string.Equals(e.PayloadJson, payloadJson, StringComparison.Ordinal))) return;
        _outbox.Add(new OfflineOutboxEntry
        {
            Endpoint = endpoint,
            PayloadJson = payloadJson,
            QueuedUnix = new DateTimeOffset(now).ToUnixTimeSeconds(),
            Attempts = 0,
        });
        _dirty = true;
        SaveIfDue(now);
    }

    /// <summary>The next outbox entry to flush (oldest
    /// first), or null when the outbox is empty.</summary>
    public OfflineOutboxEntry? PeekOutbox() => _outbox.Count == 0 ? null : _outbox[0];

    /// <summary>Mark the head entry delivered (2xx) —
    /// drop it. Returns true when an entry was dropped.</summary>
    public bool DropHeadDelivered(DateTime now)
    {
        if (_outbox.Count == 0) return false;
        _outbox.RemoveAt(0);
        _dirty = true;
        SaveIfDue(now);
        return true;
    }

    /// <summary>Mark the head entry refused (4xx — the
    /// dashboard refuses it, retrying cannot help) or
    /// exhausted (10 failed attempts) — drop it with the
    /// caller's reason in the log. Returns true when an
    /// entry was dropped.</summary>
    public bool DropHeadRefused(DateTime now)
    {
        if (_outbox.Count == 0) return false;
        _outbox.RemoveAt(0);
        _dirty = true;
        SaveIfDue(now);
        return true;
    }

    /// <summary>Mark the head entry's flush attempt as a
    /// transport failure: attempts + 1, and when the
    /// attempts hit the cap the entry is dropped (an
    /// entry that cannot be delivered in 10 tries is
    /// stale — the job's live state has moved on).
    /// Returns true when the entry was dropped as
    /// exhausted, false when it stays queued.</summary>
    public bool NoteHeadTransportFailure(DateTime now)
    {
        if (_outbox.Count == 0) return false;
        var head = _outbox[0];
        var next = head with { Attempts = head.Attempts + 1 };
        if (next.Attempts >= MaxOutboxAttempts)
        {
            _outbox.RemoveAt(0);
            _dirty = true;
            SaveIfDue(now);
            return true;
        }
        _outbox[0] = next;
        _dirty = true;
        SaveIfDue(now);
        return false;
    }

    /// <summary>Force a save (e.g. before an update or
    /// a clean shutdown). Never throws.</summary>
    public void SaveNow() => Save(force: true);

    private void SaveIfDue(DateTime now)
    {
        if (!_dirty) return;
        if (now - _lastSaveUtc < MinSaveInterval) return;
        Save(force: true);
    }

    private void Save(bool force)
    {
        if (!_dirty && !force) return;
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var file = new StoreFile { Jobs = _jobs.Values.ToList(), Outbox = _outbox.ToList() };
            File.WriteAllText(_path, JsonSerializer.Serialize(file, JsonOptions));
            _dirty = false;
            _lastSaveUtc = DateTime.UtcNow;
        }
        catch { /* a store that cannot be written is a log line at the call site, never a crash */ }
    }
}
