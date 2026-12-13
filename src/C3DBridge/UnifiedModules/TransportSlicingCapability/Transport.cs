// Modified by Muse Jr — 2026-12-12 — internal staged preview, simulated only.
using System.Security.Cryptography;
using System.Text;

namespace TscPreview;

// #13 Native implicit-TLS FTPS interface; live switch approval-gated, S2 proof blocked.
public interface IImplicitTlsFtpsTransport
{
    Task<string> UploadAsync(string host, string remoteName, byte[] data, CancellationToken ct);
}
public sealed class SimulatedImplicitTlsFtps : IImplicitTlsFtpsTransport
{
    public bool LiveSwitchApproved => false;
    public string Mode => "implicit-tls-simulated";
    public Task<string> UploadAsync(string host, string remoteName, byte[] data, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(host) || data.Length == 0) throw new ArgumentException("ftps_bad_input");
        return Task.FromResult($"simulated:{remoteName}:{data.Length}:{Convert.ToHexString(SHA256.HashData(data))[..8]}");
    }
    public static bool PolicyAllows(string mechanism) => mechanism == "native-implicit-tls";
}

// #14 Per-printer FTPS session governor: one session, drain/QUIT, cooldown.
public sealed class FtpsSessionGovernor
{
    private readonly Dictionary<string, DateTimeOffset> _cooldownUntil = new();
    private readonly HashSet<string> _active = new();
    public TimeSpan Cooldown { get; init; } = TimeSpan.FromSeconds(5);
    public bool TryAcquire(string printerSerial, DateTimeOffset now, out string error)
    {
        if (_active.Contains(printerSerial)) { error = "ftps_session_busy"; return false; }
        if (_cooldownUntil.TryGetValue(printerSerial, out var until) && now < until) { error = "ftps_cooldown"; return false; }
        _active.Add(printerSerial); error = ""; return true;
    }
    public void Release(string printerSerial, DateTimeOffset now, bool quitClean)
    {
        _active.Remove(printerSerial);
        _cooldownUntil[printerSerial] = now + (quitClean ? Cooldown : Cooldown * 4);
    }
}

// #15 S2 proof plan evaluator (proof itself blocked: needs real P2S+X2D window).
public sealed record S2Attempt(string Printer, bool Ok, string Error);
public static class S2ProofPlan
{
    public static (bool Pass, string Reason) Evaluate(IReadOnlyList<S2Attempt> attempts)
    {
        foreach (var p in new[] { "P2S", "X2D" })
        {
            var mine = attempts.Where(a => a.Printer == p).ToList();
            if (mine.Count < 10) return (false, $"{p} needs 10 repeats, has {mine.Count}");
            if (mine.Any(a => !a.Ok)) return (false, $"{p} had failures");
        }
        return (true, "simulated plan satisfied; real S2 still required");
    }
}

// #16 MQTT session health, reconnect jitter, stale age.
public sealed class MqttHealth
{
    public DateTimeOffset? LastMessageAt { get; private set; }
    public int Reconnects { get; private set; }
    public void OnMessage(DateTimeOffset now) => LastMessageAt = now;
    public TimeSpan StaleAge(DateTimeOffset now) => LastMessageAt is null ? TimeSpan.MaxValue : now - LastMessageAt.Value;
    public bool IsStale(DateTimeOffset now, TimeSpan limit) => StaleAge(now) > limit;
    public TimeSpan NextBackoff(int attempt, int seed)
    {
        Reconnects++;
        var baseMs = Math.Min(30000, 500 * Math.Pow(2, Math.Min(attempt, 6)));
        var jitter = new Random(seed + attempt).Next(0, 500);
        return TimeSpan.FromMilliseconds(baseMs + jitter);
    }
}

// #17 Moonraker accept-no-answer hard timeout probe (simulated transport).
public static class MoonrakerProbe
{
    public static async Task<(bool Ok, string Error)> ProbeAsync(Func<CancellationToken, Task<string>> call, TimeSpan hardTimeout)
    {
        using var cts = new CancellationTokenSource(hardTimeout);
        try { var r = await call(cts.Token); return (r.Length > 0, r.Length > 0 ? "" : "moonraker_empty"); }
        catch (OperationCanceledException) { return (false, "moonraker_accept_no_answer"); }
    }
}

// #18 X2D protocol simulator: dual AMS 8 slots, dual nozzle, no TPU through aux.
public sealed record X2dState(int AmsUnits, int Slots, string MainMaterial, string AuxMaterial);
public static class X2dRules
{
    public static (bool Ok, string Error) Validate(X2dState s)
    {
        if (s.AmsUnits != 2 || s.Slots != 8) return (false, "x2d_ams_shape_unexpected");
        if (string.Equals(s.AuxMaterial, "TPU", StringComparison.OrdinalIgnoreCase)) return (false, "x2d_tpu_aux_forbidden");
        return (true, "");
    }
}

// #19 U1 :8100 vs Moonraker API shape verification (simulated payloads).
public static class U1ApiShape
{
    public static string Classify(IReadOnlyDictionary<string, object?> payload)
    {
        if (payload.ContainsKey("result") && payload.ContainsKey("id")) return "moonraker-jsonrpc";
        if (payload.ContainsKey("state") && payload.ContainsKey("toolheads")) return "u1-8100";
        return "unknown";
    }
    public static int Toolheads(IReadOnlyDictionary<string, object?> payload) =>
        payload.TryGetValue("toolheads", out var v) && v is int n ? n : 0;
}

// #20 Serial-is-identity, IP drift reconciliation.
public sealed record PrinterIdentity(string Serial, string Ip, DateTimeOffset SeenAt);
public sealed class IdentityRegistry
{
    private readonly Dictionary<string, PrinterIdentity> _bySerial = new();
    public string Observe(string serial, string ip, DateTimeOffset now)
    {
        if (_bySerial.TryGetValue(serial, out var old))
        {
            _bySerial[serial] = new(serial, ip, now);
            return old.Ip == ip ? "same" : $"ip_drift:{old.Ip}->{ip}";
        }
        _bySerial[serial] = new(serial, ip, now); return "new";
    }
    public bool IpBelongsToOther(string serial, string ip) =>
        _bySerial.Values.Any(p => p.Ip == ip && p.Serial != serial);
}

// #21 Discovery hints scoring, never trust IP alone.
public sealed record DiscoveryHint(string Source, string Serial, string Ip, int Signal);
public static class DiscoveryScoring
{
    public static int Score(DiscoveryHint h) => h.Source switch
    {
        "ssdp" => 50 + Math.Min(20, h.Signal),
        "mdns" => 40,
        "arp" => 10,
        _ => 0
    } + (string.IsNullOrWhiteSpace(h.Serial) ? -100 : 30);
    public static bool Trustworthy(DiscoveryHint h) => !string.IsNullOrWhiteSpace(h.Serial) && Score(h) >= 70;
}

// #22 Transport error taxonomy.
public static class TransportErrors
{
    private static readonly Dictionary<string, (string Plain, string Next)> Map = new()
    {
        ["ftps_421"] = ("Printer file service is busy or exhausted.", "Wait for cooldown, retry once, check no other upload is running."),
        ["ftps_cooldown"] = ("Printer file service is cooling down.", "Wait, then retry automatically."),
        ["mqtt_stale"] = ("Printer status is stale.", "Reconnect MQTT, do not dispatch on stale state."),
        ["moonraker_accept_no_answer"] = ("U1 accepted connection but never answered.", "Hard-timeout, probe again, check Moonraker service."),
        ["ip_drift"] = ("Printer address changed.", "Trust serial identity, update address, re-probe."),
    };
    public static (string Plain, string Next) Describe(string code) =>
        Map.TryGetValue(code, out var v) ? v : ("Unknown transport error.", "Capture logs, do not retry blindly.");
}

// #23 File transfer resume/checksum/size verification.
public sealed record TransferManifest(string Name, long Size, string Sha256, long BytesReceived);
public static class TransferVerify
{
    public static string Hash(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
    public static (bool Ok, string Error, long ResumeFrom) Verify(TransferManifest m, byte[]? completeData)
    {
        if (m.BytesReceived < m.Size) return (false, "transfer_incomplete", m.BytesReceived);
        if (completeData is null || completeData.Length != m.Size) return (false, "transfer_size_mismatch", 0);
        return Hash(completeData) == m.Sha256 ? (true, "", m.Size) : (false, "transfer_checksum_mismatch", 0);
    }
}

// #24 Bandwidth/congestion backpressure per printer (token bucket).
public sealed class Backpressure
{
    private readonly Dictionary<string, (double Tokens, DateTimeOffset At)> _buckets = new();
    public double BytesPerSecond { get; init; } = 1_000_000;
    public bool TryConsume(string printer, long bytes, DateTimeOffset now)
    {
        var (tokens, at) = _buckets.TryGetValue(printer, out var b) ? b : (BytesPerSecond, now);
        tokens = Math.Min(BytesPerSecond, tokens + (now - at).TotalSeconds * BytesPerSecond);
        if (bytes > tokens) { _buckets[printer] = (tokens, now); return false; }
        _buckets[printer] = (tokens - bytes, now); return true;
    }
    public static TimeSpan CongestionBackoff(int failures) =>
        TimeSpan.FromSeconds(Math.Min(120, Math.Pow(2, Math.Min(failures, 7))));
}
