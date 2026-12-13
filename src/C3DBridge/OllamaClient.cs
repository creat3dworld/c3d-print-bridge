// C3D Print Bridge — local Ollama client (Shop AI chat relay,
// 2026.1210-ai-chat-bridge-relay, CONTRACT.md §Z).
//
// Ollama runs on this PC at http://127.0.0.1:11434, localhost-only,
// NEVER exposed. The bridge is the only thing that talks to it: this
// class is the single place that calls Ollama, and it calls no other
// host. No external API calls, no new inbound connection.
//
// Two calls, both guarded — no exception from here may escape into
// the Worker loop (the callers map failures to the contract §Z.2
// error words instead):
//   GET  /api/tags — presence: is Ollama up, and which models are
//        installed. 5 s timeout; a failure means Ollama is down,
//        never an error. Cached ~60 s so a status push (~30 s
//        cadence) never hammers Ollama.
//   POST /api/chat — one chat turn, stream off, think off,
//        temperature 0.7, num_ctx 8192, num_predict 1024,
//        keep_alive 5m, 300 s timeout (contract §Z.3). Returns
//        message.content verbatim.
//
// Error mapping (contract §Z.2): cannot reach Ollama at all
// (connection refused / DNS) -> ollama_down; Ollama HTTP 404 ->
// model_missing (the requested model is not installed); no answer
// within 300 s -> timeout; anything else -> bridge_error. A timeout
// is distinguished from a cancelled caller token by elapsed time:
// only a caller cancellation rethrows, and only while the bridge
// is shutting down.
//
// The optional baseUrl / timeoutOverride parameters are test seams
// ONLY: production callers always omit them, so production traffic
// goes to 127.0.0.1:11434 with the contract 300 s timeout. They
// exist so the error mapping can be exercised against a local stub
// without an Ollama install.

using System.Net;
using System.Text;
using System.Text.Json;

namespace C3DBridge;

public static class OllamaClient
{
    /// <summary>The only Ollama address production code ever uses:
    /// loopback on this PC.</summary>
    public const string DefaultBaseUrl = "http://127.0.0.1:11434";

    /// <summary>Contract §Z.3: one chat turn gets 300 s.</summary>
    public static readonly TimeSpan ChatTimeout = TimeSpan.FromSeconds(300);

    private static readonly TimeSpan TagsTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PresenceCacheTtl = TimeSpan.FromSeconds(60);

    private static readonly object PresenceLock = new();
    private static DateTime _presenceFetchedUtc = DateTime.MinValue;
    private static bool _presenceOnline;
    private static List<string> _presenceModels = new();

    /// <summary>Contract §Z.4 presence: (online, installed model
    /// names). Cached ~60 s; forceRefresh skips the cache (the
    /// self-test wants what Ollama does right now, not a minute
    /// ago). Never throws: a failure reads as offline with no
    /// models, never as an exception.</summary>
    public static async Task<(bool Online, List<string> Models)> GetPresenceAsync(
        bool forceRefresh = false, string? baseUrl = null, CancellationToken ct = default)
    {
        lock (PresenceLock)
        {
            if (!forceRefresh && DateTime.UtcNow - _presenceFetchedUtc < PresenceCacheTtl)
                return (_presenceOnline, new List<string>(_presenceModels));
        }
        var (online, models, _) = await GetTagsAsync(baseUrl, ct);
        lock (PresenceLock)
        {
            _presenceOnline = online;
            _presenceModels = models;
            _presenceFetchedUtc = DateTime.UtcNow;
        }
        return (online, new List<string>(models));
    }

    /// <summary>Fresh GET /api/tags, no cache. Returns (online,
    /// models, error): online is true exactly when Ollama answered
    /// 2xx; models is the installed model-name list ([] when Ollama
    /// is down or its answer could not be read); error is the plain
    /// reason when offline, null when online. A caller cancellation
    /// rethrows (bridge shutting down); a 5 s timeout reads as
    /// offline, never as an exception.</summary>
    internal static async Task<(bool Online, List<string> Models, string? Error)> GetTagsAsync(
        string? baseUrl, CancellationToken ct = default)
    {
        try
        {
            using var http = new HttpClient { Timeout = TagsTimeout };
            using var res = await http.GetAsync((baseUrl ?? DefaultBaseUrl).TrimEnd('/') + "/api/tags", ct);
            if (!res.IsSuccessStatusCode)
                return (false, new List<string>(), $"Ollama /api/tags answered {(int)res.StatusCode}.");
            var body = await res.Content.ReadAsStringAsync(ct);
            return (true, ParseTagsModels(body), null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (false, new List<string>(), "Ollama /api/tags did not answer within 5 seconds.");
        }
        catch (Exception ex)
        {
            return (false, new List<string>(), ex.Message);
        }
    }

    /// <summary>Read the installed model names out of a /api/tags
    /// body ({ models: [{ name, ... }] }). An unreadable body still
    /// counts as Ollama-up (it answered 2xx) with no models named —
    /// never a crash, never a guessed model.</summary>
    internal static List<string> ParseTagsModels(string body)
    {
        var models = new List<string>();
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("models", out var arr) &&
                arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in arr.EnumerateArray())
                {
                    if (el.TryGetProperty("name", out var name) &&
                        name.ValueKind == JsonValueKind.String)
                    {
                        var model = name.GetString() ?? "";
                        if (!string.IsNullOrWhiteSpace(model)) models.Add(model);
                    }
                }
            }
        }
        catch { /* an unreadable tags body names no models */ }
        return models;
    }

    /// <summary>Contract §Z.3: POST one chat turn to Ollama and
    /// return (ok, reply, error). reply is message.content verbatim
    /// on ok; error is '' on ok, else one of the §Z.2 words
    /// (ollama_down / model_missing / timeout / bridge_error).
    /// A caller cancellation rethrows (bridge shutting down) —
    /// everything else is mapped, never thrown.</summary>
    public static async Task<(bool Ok, string Reply, string Error)> ChatAsync(
        string model, IReadOnlyList<AiChatMessage> messages, CancellationToken ct,
        string? baseUrl = null, TimeSpan? timeoutOverride = null,
        int numCtx = 8192, int numPredict = 1024)
    {
        if (messages is null || messages.Count == 0)
            return (false, "", "bridge_error");
        var timeout = timeoutOverride ?? ChatTimeout;
        var started = DateTime.UtcNow;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);
        try
        {
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            var body = new Dictionary<string, object?>
            {
                ["model"] = model,
                ["messages"] = messages.Select(m => new Dictionary<string, object?>
                {
                    ["role"] = m.Role,
                    ["content"] = m.Content,
                }).ToList(),
                ["stream"] = false,
                ["think"] = false,
                ["options"] = new Dictionary<string, object?>
                {
                    ["temperature"] = 0.7,
                    ["num_ctx"] = numCtx,
                    ["num_predict"] = numPredict,
                },
                ["keep_alive"] = "5m",
            };
            using var content = new StringContent(
                JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var res = await http.PostAsync(
                (baseUrl ?? DefaultBaseUrl).TrimEnd('/') + "/api/chat", content, timeoutCts.Token);
            if (res.StatusCode == HttpStatusCode.NotFound)
                return (false, "", "model_missing");
            if (!res.IsSuccessStatusCode)
                return (false, "", "bridge_error");
            var text = await res.Content.ReadAsStringAsync(timeoutCts.Token);
            return TryParseChatReply(text, out var reply)
                ? (true, reply, "")
                : (false, "", "bridge_error");
        }
        catch (OperationCanceledException)
        {
            // Timeout or caller cancel — elapsed time decides.
            // The 300 s timer firing is a timeout even if the
            // caller token was also cancelled in the same instant
            // (a shutdown that lands exactly at the deadline is
            // still a timeout for the turn). Anything short of the
            // deadline with the caller token cancelled is the
            // bridge shutting down: rethrow so the Worker stops.
            if (DateTime.UtcNow - started >= timeout - TimeSpan.FromSeconds(2))
                return (false, "", "timeout");
            if (ct.IsCancellationRequested) throw;
            return (false, "", "timeout");
        }
        catch (HttpRequestException)
        {
            // Connection refused / DNS: Ollama is not running.
            return (false, "", "ollama_down");
        }
        catch (Exception)
        {
            return (false, "", "bridge_error");
        }
    }

    /// <summary>Read message.content out of a /api/chat body
    /// ({ message: { role, content } }). False when the body is
    /// unreadable or carries no string content — the caller maps
    /// that to bridge_error, never to a guessed reply.</summary>
    internal static bool TryParseChatReply(string body, out string reply)
    {
        reply = "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("message", out var message) &&
                message.ValueKind == JsonValueKind.Object &&
                message.TryGetProperty("content", out var content) &&
                content.ValueKind == JsonValueKind.String)
            {
                reply = content.GetString() ?? "";
                return true;
            }
        }
        catch { /* an unreadable chat body carries no reply */ }
        return false;
    }

    private static int _visionPullStarted;
    /// <summary>2026.1211.1715-visual-bed-failure-ai: one bed
    /// photo to the local vision model. Auto-pulls the default
    /// vision model once in background when none installed;
    /// verdict uncertain until it lands — never clear.</summary>
    public const string FailurePrompt =
        "You are checking a 3D printer camera photo DURING a print. Reply ONLY JSON: {\"failure\":\"none|spaghetti|detached|nozzle_blob|layer_shift|air_printing\",\"confidence\":0-100,\"reason\":\"short\"}. " +
        "spaghetti=loose tangled filament strands; detached=part off the bed/tipped; nozzle_blob=filament blob on nozzle; layer_shift=part layers offset sideways; air_printing=no part growing on bed. When in doubt choose none.";
    public static async Task<(string? Type, int Confidence)> VisionFailureAsync(byte[] jpeg, CancellationToken ct)
    {
        try {
            var (online, models) = await GetPresenceAsync(false, null, ct);
            if (!online) return (null, 0);
            var model = BedVisualCheck.PickVisionModel(models);
            if (model is null) return (null, 0);
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(45));
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            var body = new Dictionary<string, object?> { ["model"]=model,
                ["messages"]=new List<Dictionary<string,object?>>{ new(){["role"]="user",["content"]=FailurePrompt,["images"]=new List<string>{Convert.ToBase64String(jpeg)}} },
                ["stream"]=false,["think"]=false,["format"]="json",
                ["options"]=new Dictionary<string,object?>{["temperature"]=0,["num_predict"]=200},["keep_alive"]="10m" };
            using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var res = await http.PostAsync(DefaultBaseUrl + "/api/chat", content, timeoutCts.Token);
            if (!res.IsSuccessStatusCode) return (null, 0);
            var text = await res.Content.ReadAsStringAsync(timeoutCts.Token);
            if (!TryParseChatReply(text, out var reply)) return (null, 0);
            var a = reply.IndexOf('{'); var b = reply.LastIndexOf('}');
            if (a < 0 || b <= a) return (null, 0);
            using var doc = JsonDocument.Parse(reply[a..(b+1)]);
            var t = doc.RootElement.TryGetProperty("failure", out var fv) ? (fv.GetString() ?? "") : "";
            var c = doc.RootElement.TryGetProperty("confidence", out var cv) && cv.ValueKind == JsonValueKind.Number ? (int)Math.Round(cv.GetDouble()) : 0;
            return t is "spaghetti" or "detached" or "nozzle_blob" or "layer_shift" or "air_printing" && c >= 70 ? (t, Math.Clamp(c,0,100)) : (null, c);
        } catch { return (null, 0); }
    }
    public static async Task<BedVisualVerdict> VisionBedAsync(byte[] jpeg, CancellationToken ct)
    {
        try
        {
            var (online, models) = await GetPresenceAsync(false, null, ct);
            if (!online) return BedVisualCheck.Uncertain("local AI (Ollama) not running");
            var model = BedVisualCheck.PickVisionModel(models);
            if (model is null)
            {
                if (Interlocked.Exchange(ref _visionPullStarted, 1) == 0)
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            using var http = new HttpClient { Timeout = TimeSpan.FromHours(2) };
                            using var content = new StringContent(
                                JsonSerializer.Serialize(new Dictionary<string, object?> { ["model"] = BedVisualCheck.DefaultVisionModel, ["stream"] = false }),
                                Encoding.UTF8, "application/json");
                            await http.PostAsync(DefaultBaseUrl + "/api/pull", content);
                            Program.Log("[bed-visual] Vision model pull finished; next check can judge the bed.");
                        }
                        catch (Exception ex) { Program.Log("[bed-visual] Vision model pull failed: " + ex.Message); }
                        finally { Interlocked.Exchange(ref _visionPullStarted, 0); }
                    });
                return BedVisualCheck.Uncertain("no vision model installed yet — pulling " + BedVisualCheck.DefaultVisionModel + " automatically");
            }
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(45)); // 2026.1212: two frames must fit the 120s dispatch section
            using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
            var body = new Dictionary<string, object?>
            {
                ["model"] = model,
                ["messages"] = new List<Dictionary<string, object?>>
                {
                    new() { ["role"] = "user", ["content"] = BedVisualCheck.Prompt,
                            ["images"] = new List<string> { Convert.ToBase64String(jpeg) } },
                },
                ["stream"] = false, ["think"] = false, ["format"] = "json",
                ["options"] = new Dictionary<string, object?> { ["temperature"] = 0, ["num_predict"] = 200 },
                ["keep_alive"] = "10m",
            };
            using var content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
            using var res = await http.PostAsync(DefaultBaseUrl + "/api/chat", content, timeoutCts.Token);
            if (!res.IsSuccessStatusCode) return BedVisualCheck.Uncertain("vision model answered " + (int)res.StatusCode, model);
            var text = await res.Content.ReadAsStringAsync(timeoutCts.Token);
            return TryParseChatReply(text, out var reply)
                ? BedVisualCheck.Parse(reply, model)
                : BedVisualCheck.Uncertain("vision reply unreadable", model);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { return BedVisualCheck.Uncertain("vision check failed: " + ex.Message); }
    }
}
