// C3D Print Bridge — full debug mode (2026.1119.1754).
//
// Captures EVERY message the bridge gets (inbound: printer MQTT
// reports + Moonraker status replies) and sends (outbound:
// every dashboard HTTP call), for a bounded time window, plus
// traffic totals (counts + bytes per printer / per endpoint).
namespace C3DBridge;
//
// Off by default. A window is started by bridge-config.json
// debug_capture_minutes (> 0, read at bridge start) or by the
// dashboard via machine-config debug_capture_minutes (0221).
// A window never extends: starting while one is active is a
// no-op, and the window ends itself when the minutes run out —
// it can never be left on forever by accident.
//
// SECRETS: response bodies are NEVER logged (dashboard replies
// can carry printer LAN access codes). Request bodies are logged
// truncated — the bridge never sends a secret in a request body
// (the API key rides in the Authorization header, which is never
// logged). MQTT / Moonraker payloads are printer telemetry only.
// Every logged message is truncated at MaxMessageChars.
public static class DebugCapture
{
    public const int MaxMessageChars = 8000;
    private const int MaxMinutes = 60;

    private static readonly object _lock = new();
    private static DateTime _windowEndUtc = DateTime.MinValue;
    private static bool _summaryLogged;
    private static int _inboundMsgs;
    private static long _inboundBytes;
    private static int _outboundCalls;
    private static long _outboundBytes;
    private static readonly Dictionary<string, (int Msgs, long Bytes)> _inboundByPrinter = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, (int Calls, long Bytes)> _outboundByPath = new(StringComparer.OrdinalIgnoreCase);

    public static bool IsActive
    {
        get
        {
            lock (_lock)
            {
                CheckExpiryLocked();
                return DateTime.UtcNow < _windowEndUtc;
            }
        }
    }

    /// <summary>Start a capture window of <paramref name="minutes"/>
    /// minutes. No-op when minutes &lt;= 0 or when a window is
    /// already running (a running window is never extended, so a
    /// dashboard re-sending the same value on every machine-config
    /// sync cannot keep capture on forever).</summary>
    public static void Start(int minutes)
    {
        if (minutes <= 0) return;
        if (minutes > MaxMinutes) minutes = MaxMinutes;
        lock (_lock)
        {
            if (DateTime.UtcNow < _windowEndUtc) return;
            _windowEndUtc = DateTime.UtcNow.AddMinutes(minutes);
            _inboundMsgs = 0;
            _inboundBytes = 0;
            _outboundCalls = 0;
            _outboundBytes = 0;
            _inboundByPrinter.Clear();
            _outboundByPath.Clear();
            _summaryLogged = false;
        }
        Program.Log($"[debug] capture ON for {minutes} min — every inbound printer message and every outbound dashboard call will be logged (truncated at {MaxMessageChars} chars; response bodies never logged).");
    }

    /// <summary>Log one inbound message (printer -&gt; bridge).
    /// No-op while capture is off.</summary>
    public static void LogInbound(string printer, string ip, string raw)
    {
        if (raw is null) return;
        lock (_lock)
        {
            if (!CheckActiveLocked()) return;
            _inboundMsgs++;
            _inboundBytes += raw.Length;
            var key = $"{printer} ({ip})";
            var cur = _inboundByPrinter.TryGetValue(key, out var v) ? v : (Msgs: 0, Bytes: 0L);
            _inboundByPrinter[key] = (cur.Msgs + 1, cur.Bytes + raw.Length);
            Program.Log($"[debug-in] {key} {raw.Length}B {Truncate(raw)}");
        }
    }

    /// <summary>Log one outbound call (bridge -&gt; dashboard).
    /// The request body is logged truncated; the response is
    /// logged as status + byte count ONLY — response bodies are
    /// never logged (they can carry printer LAN access codes).
    /// No-op while capture is off.</summary>
    public static void LogOutbound(string method, string path, string? requestBody, int statusCode, long responseBytes)
    {
        lock (_lock)
        {
            if (!CheckActiveLocked()) return;
            _outboundCalls++;
            var reqBytes = requestBody?.Length ?? 0;
            _outboundBytes += reqBytes + responseBytes;
            var cur = _outboundByPath.TryGetValue(path, out var v) ? v : (Calls: 0, Bytes: 0L);
            _outboundByPath[path] = (cur.Calls + 1, cur.Bytes + reqBytes + responseBytes);
            var bodyShown = string.IsNullOrEmpty(requestBody) ? "(no body)" : Truncate(requestBody);
            Program.Log($"[debug-out] {method} {path} req={reqBytes}B res={statusCode}/{responseBytes}B {bodyShown}");
        }
    }

    private static bool CheckActiveLocked()
    {
        if (DateTime.UtcNow < _windowEndUtc) return true;
        CheckExpiryLocked();
        return false;
    }

    private static void CheckExpiryLocked()
    {
        if (_windowEndUtc == DateTime.MinValue || _summaryLogged) return;
        if (DateTime.UtcNow < _windowEndUtc) return;
        _summaryLogged = true;
        var inbound = string.Join(", ", _inboundByPrinter.Select(kv => $"{kv.Key}: {kv.Value.Msgs} msgs / {kv.Value.Bytes}B"));
        var outbound = string.Join(", ", _outboundByPath.Select(kv => $"{kv.Key}: {kv.Value.Calls} calls / {kv.Value.Bytes}B"));
        Program.Log($"[debug] capture window ended — inbound {_inboundMsgs} msgs / {_inboundBytes}B{(inbound.Length > 0 ? " (" + inbound + ")" : "")}; outbound {_outboundCalls} calls / {_outboundBytes}B{(outbound.Length > 0 ? " (" + outbound + ")" : "")}. Debug capture is now OFF.");
    }

    private static string Truncate(string s)
        => s.Length > MaxMessageChars
            ? s.Substring(0, MaxMessageChars) + "...[truncated, " + s.Length + " chars total]"
            : s;
}
