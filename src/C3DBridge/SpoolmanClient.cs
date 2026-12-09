// C3D Print Bridge — Spoolman client (P3, 2026.1208,
// u1control-code-review §3 P3).
//
// PATTERN FROM U1 Control, bloodf/u1control, GPLv3 —
// REIMPLEMENTED, NOT COPIED. The pattern taken from its
// spoolman.py (read for the design only): prefer the
// printer's own Spoolman link — GET /server/spoolman/status
// and, when spoolman_connected, POST
// /server/spoolman/proxy (Moonraker forwards the call) —
// and only fall back to Spoolman's REST API directly;
// bind a spool to a toolhead by the spool's `location`
// ("<printer> T<n>"); exclude spools located on other
// printers; book grams used with PUT /spool/{id}/use.
// Every line below is our own C#, written from that
// description and from the Spoolman API research
// (hidden_files/spoolman-api-research-2026-12-08.md).
//
// WHAT THIS IS: the bridge-side half of the planned
// Spoolman Phase 1 (read-only pull) + Phase 2 (book grams
// on finish). Spoolman runs on 3d1PC, LAN-only
// (http://localhost:7912 by default); it is NEVER exposed
// publicly and the dashboard NEVER writes to it directly
// — the bridge is the only writer, and only for the
// grams-used booking. The bridge never auto-creates or
// deletes spools, and never invents a per-spool split:
// a multi-tray job books nothing, exactly like the
// local SpoolTracker deduction it writes through.
//
// CONFIG-GATED, OFF BY DEFAULT: `spoolman_enabled` in
// bridge-config.json (default false) + `spoolman_url`
// (default http://localhost:7912). When disabled every
// method below is inert (empty list / false) and the
// bridge behaves exactly as it did before this file
// existed. A Spoolman failure is logged and never throws
// out of a public method — a booking failure must never
// fail the local deduction or the job report.
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace C3DBridge;

/// <summary>One Spoolman spool, flattened for the bridge
/// and the dashboard filament tabs. RemainingWeight is
/// null when Spoolman has no figure for it — never
/// invented here either.</summary>
public sealed record SpoolmanSpool
{
    public required int Id { get; init; }
    public int? FilamentId { get; init; }
    public string Vendor { get; init; } = "";
    public string Material { get; init; } = "";
    public string ColorHex { get; init; } = "";
    public double? DiameterMm { get; init; }
    public double? RemainingWeight { get; init; }
    public double? InitialWeight { get; init; }
    public string Location { get; init; } = "";
    public string LastUsed { get; init; } = "";
    public bool Archived { get; init; }
}

/// <summary>One Spoolman filament catalogue entry
/// (material / colour / hex), for the dashboard filament
/// tabs. Spools carry the same fields nested; this is the
/// standalone list.</summary>
public sealed record SpoolmanFilament
{
    public required int Id { get; init; }
    public string Vendor { get; init; } = "";
    public string Material { get; init; } = "";
    public string ColorHex { get; init; } = "";
    public double? DiameterMm { get; init; }
}

public sealed class SpoolmanClient
{
    /// <summary>One Moonraker JSON call, supplied by the
    /// printer's own adapter (SnapmakerAdapter reuses its
    /// SendMoonrakerAsync, so address fallback and the
    /// Paxx login ride along). Returns the raw response
    /// body on success; never throws.</summary>
    public delegate Task<(bool Ok, string? Json, string? Error)> MoonrakerCall(
        string method, string path, string? bodyJson, CancellationToken ct);

    private static readonly TimeSpan DirectTimeout = TimeSpan.FromSeconds(5);
    private static readonly Regex LocationRegex =
        new(@"^(.*\S)\s+[tT](\d+)$", RegexOptions.Compiled);

    private readonly HttpClient _http;

    // PROXY PROBE CACHE (one entry): which Moonraker call
    // the cached answer belongs to, and whether that
    // printer reported a live Spoolman link. Keyed on the
    // delegate's target + method — not the delegate object
    // itself, because a method-group conversion builds a
    // fresh delegate every time it is evaluated. The farm
    // has one Moonraker printer, so one entry is enough;
    // a different printer re-probes.
    private object? _probedTarget;
    private System.Reflection.MethodInfo? _probedMethod;
    private bool _proxyWorks;

    public SpoolmanClient(bool enabled, string spoolmanUrl, HttpClient? http = null)
    {
        Enabled = enabled;
        SpoolmanUrl = NormalizeUrl(spoolmanUrl);
        _http = http ?? new HttpClient();
    }

    /// <summary>Config gate (bridge-config
    /// `spoolman_enabled`). False = inert: every method
    /// below returns empty / false without touching the
    /// network.</summary>
    public bool Enabled { get; }

    /// <summary>Direct Spoolman base URL (bridge-config
    /// `spoolman_url`, default http://localhost:7912).
    /// Empty when the configured value is not an http(s)
    /// URL — direct REST is then unavailable and only the
    /// Moonraker proxy can serve calls.</summary>
    public string SpoolmanUrl { get; }

    // ----------------------------------------------------------
    // Reads (Phase 1)
    // ----------------------------------------------------------

    /// <summary>All non-archived spools Spoolman knows,
    /// most-recently-used first. Empty when disabled, when
    /// Spoolman cannot be reached, or when it refuses.
    /// Never throws.</summary>
    public async Task<IReadOnlyList<SpoolmanSpool>> ListSpoolsAsync(
        MoonrakerCall? proxy, CancellationToken ct)
    {
        if (!Enabled) return Array.Empty<SpoolmanSpool>();
        var payload = await CallAsync("GET", "/v1/spool",
            "allow_archived=false&sort=last_used:desc", null, proxy, ct);
        if (payload is null || payload.Value.ValueKind != JsonValueKind.Array)
            return Array.Empty<SpoolmanSpool>();
        var list = new List<SpoolmanSpool>();
        foreach (var item in payload.Value.EnumerateArray())
        {
            var spool = ParseSpool(item);
            if (spool is not null) list.Add(spool);
        }
        return list;
    }

    /// <summary>One spool by id, or null when disabled /
    /// unreachable / not found. Never throws.</summary>
    public async Task<SpoolmanSpool?> GetSpoolAsync(
        int spoolId, MoonrakerCall? proxy, CancellationToken ct)
    {
        if (!Enabled) return null;
        var payload = await CallAsync("GET", $"/v1/spool/{spoolId}",
            null, null, proxy, ct);
        if (payload is null || payload.Value.ValueKind != JsonValueKind.Object)
            return null;
        return ParseSpool(payload.Value);
    }

    /// <summary>All filament catalogue entries (vendor /
    /// material / colour hex / diameter), for the
    /// dashboard filament tabs. Empty when disabled or
    /// unreachable. Never throws.</summary>
    public async Task<IReadOnlyList<SpoolmanFilament>> ListFilamentsAsync(
        MoonrakerCall? proxy, CancellationToken ct)
    {
        if (!Enabled) return Array.Empty<SpoolmanFilament>();
        var payload = await CallAsync("GET", "/v1/filament",
            null, null, proxy, ct);
        if (payload is null || payload.Value.ValueKind != JsonValueKind.Array)
            return Array.Empty<SpoolmanFilament>();
        var list = new List<SpoolmanFilament>();
        foreach (var item in payload.Value.EnumerateArray())
        {
            var filament = ParseFilament(item);
            if (filament is not null) list.Add(filament);
        }
        return list;
    }

    /// <summary>PHASE 1 SNAPSHOT: the spools the dashboard
    /// filament tabs can offer as in stock — non-archived
    /// with remaining_weight &gt; 0, each with vendor /
    /// material / colour hex / diameter / remaining weight
    /// / location. No per-spool split is invented here:
    /// the figures are Spoolman's own. Empty when disabled
    /// or unreachable. Never throws.</summary>
    public async Task<IReadOnlyList<SpoolmanSpool>> GetInventorySnapshotAsync(
        MoonrakerCall? proxy, CancellationToken ct)
    {
        if (!Enabled) return Array.Empty<SpoolmanSpool>();
        var spools = await ListSpoolsAsync(proxy, ct);
        return spools
            .Where(s => !s.Archived
                && s.RemainingWeight is > 0)
            .ToList();
    }

    // ----------------------------------------------------------
    // Write (Phase 2)
    // ----------------------------------------------------------

    /// <summary>Book grams used from one spool (PUT
    /// /spool/{id}/use). The write-through of the local
    /// SpoolTracker deduction on a finished print. Returns
    /// (false, reason) when disabled, unreachable, or
    /// refused — the caller logs it and carries on; a
    /// booking failure NEVER fails the local deduction or
    /// the job report. Never throws.</summary>
    public async Task<(bool Ok, string Error)> BookGramsAsync(
        int spoolId, double grams, MoonrakerCall? proxy, CancellationToken ct)
    {
        if (!Enabled) return (false, "Spoolman is disabled (spoolman_enabled is off).");
        if (grams <= 0) return (false, "no grams to book.");
        var body = JsonSerializer.Serialize(new
        {
            use_weight = Math.Round(grams, 2),
        });
        var payload = await CallAsync("PUT", $"/v1/spool/{spoolId}/use",
            null, body, proxy, ct);
        if (payload is null)
            return (false, "Spoolman did not confirm the booking.");
        return (true, "");
    }

    // ----------------------------------------------------------
    // Location binding
    // ----------------------------------------------------------

    /// <summary>Collapse whitespace and lowercase, for
    /// comparing printer names across Spoolman locations
    /// and bridge adapter names ("Snapmaker  U1" ==
    /// "snapmaker u1").</summary>
    public static string NormalizeName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";
        return string.Join(" ", name.Split(
            (char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .ToLowerInvariant();
    }

    /// <summary>Parse a Spoolman location of the form
    /// "&lt;printer&gt; T&lt;n&gt;" (e.g. "Snapmaker U1 T2").
    /// Returns the printer name (as written) and the
    /// 1-based toolhead number. False for any other
    /// location (a shelf name, empty, or malformed) —
    /// such a spool simply has no toolhead binding.</summary>
    public static bool TryParseLocation(string? location,
        out string printerName, out int toolhead)
    {
        printerName = "";
        toolhead = 0;
        if (string.IsNullOrWhiteSpace(location)) return false;
        var match = LocationRegex.Match(location.Trim());
        if (!match.Success) return false;
        if (!int.TryParse(match.Groups[2].Value,
                System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture,
                out toolhead))
            return false;
        printerName = match.Groups[1].Value.Trim();
        return toolhead >= 1;
    }

    /// <summary>True when the location names a toolhead
    /// slot of one of `otherPrinterNames` — a spool
    /// located on another printer. Such a spool must never
    /// be offered for this printer (the rule that stops
    /// one printer stealing another printer's spool).</summary>
    public static bool IsOnOtherPrinter(string? location,
        IEnumerable<string> otherPrinterNames)
    {
        if (!TryParseLocation(location, out var name, out _))
            return false;
        var key = NormalizeName(name);
        if (key.Length == 0) return false;
        foreach (var other in otherPrinterNames)
            if (key == NormalizeName(other))
                return true;
        return false;
    }

    /// <summary>How surely a Spoolman location binds
    /// toolhead `toolheadZeroBased` (0-based) of this
    /// printer — the same rule U1 Control's
    /// bindings_from_locations uses: 2 for an exact
    /// printer-name match ("Snapmaker U1 T2"), 1 for a
    /// name that only ends in the word "U1" (the old
    /// "U1 T2" locations) unless it is exactly one of the
    /// other known printers, 0 for anything else. A
    /// location for a different toolhead scores 0.</summary>
    public static int LocationScore(string? location, string printerName,
        int toolheadZeroBased, IEnumerable<string> otherPrinterNames)
    {
        if (!TryParseLocation(location, out var name, out var toolhead))
            return 0;
        if (toolhead != toolheadZeroBased + 1) return 0;
        var key = NormalizeName(name);
        if (key == NormalizeName(printerName)) return 2;
        foreach (var other in otherPrinterNames)
            if (key == NormalizeName(other))
                return 0;
        return Regex.IsMatch(key, @"(?:^|\s)u1$") ? 1 : 0;
    }

    /// <summary>{0-based toolhead: spool id} for this
    /// printer, resolved from spool locations. Archived
    /// spools never bind; this printer's exact name beats
    /// a name that only ends in "U1"; another known
    /// printer's name never binds; between equal scores
    /// the spool used last wins. Empty when disabled or
    /// unreachable. Never throws.</summary>
    public async Task<IReadOnlyDictionary<int, int>> GetBindingsAsync(
        string printerName, IReadOnlyList<string> otherPrinterNames,
        MoonrakerCall? proxy, CancellationToken ct)
    {
        if (!Enabled) return new Dictionary<int, int>();
        var spools = await ListSpoolsAsync(proxy, ct);
        return BindingsFromSpools(spools, printerName, otherPrinterNames);
    }

    /// <summary>The spool bound to one toolhead of this
    /// printer (toolheadOneBased = the T number, 1-based),
    /// or null when no spool is bound there. Spools
    /// located on other printers are excluded before any
    /// match is considered. Null is normal — it means no
    /// spool has been bound to that toolhead in Spoolman
    /// yet, not an error. Never throws.</summary>
    public async Task<SpoolmanSpool?> FindBoundSpoolAsync(
        string printerName, int toolheadOneBased,
        IReadOnlyList<string> otherPrinterNames,
        MoonrakerCall? proxy, CancellationToken ct)
    {
        if (!Enabled) return null;
        if (toolheadOneBased < 1) return null;
        var spools = await ListSpoolsAsync(proxy, ct);
        var bindings = BindingsFromSpools(spools, printerName, otherPrinterNames);
        if (!bindings.TryGetValue(toolheadOneBased - 1, out var spoolId))
            return null;
        return spools.FirstOrDefault(s => s.Id == spoolId);
    }

    internal static IReadOnlyDictionary<int, int> BindingsFromSpools(
        IReadOnlyList<SpoolmanSpool> spools, string printerName,
        IReadOnlyList<string> otherPrinterNames)
    {
        var best = new Dictionary<int, (int Score, DateTimeOffset LastUsed, int SpoolId)>();
        foreach (var spool in spools)
        {
            if (spool.Archived) continue;
            if (!TryParseLocation(spool.Location, out _, out var toolhead))
                continue;
            var toolheadZeroBased = toolhead - 1;
            var score = LocationScore(spool.Location, printerName,
                toolheadZeroBased, otherPrinterNames);
            if (score == 0) continue;
            var lastUsed = DateTimeOffset.TryParse(spool.LastUsed,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal,
                out var parsed)
                ? parsed : DateTimeOffset.MinValue;
            if (!best.TryGetValue(toolheadZeroBased, out var current)
                || score > current.Score
                || (score == current.Score && lastUsed > current.LastUsed))
            {
                best[toolheadZeroBased] = (score, lastUsed, spool.Id);
            }
        }
        return best.ToDictionary(
            kv => kv.Key, kv => kv.Value.SpoolId);
    }

    // ----------------------------------------------------------
    // Transport: Moonraker proxy first, direct REST second
    // ----------------------------------------------------------

    /// <summary>Decide the transport for this printer:
    /// ask its Moonraker whether it has a Spoolman link
    /// (GET /server/spoolman/status). spoolman_connected
    /// means the proxy; anything else — a clear "no"
    /// (404 / spoolman_connected false) or no answer at
    /// all (offline, timeout) — means direct REST. The
    /// answer is cached per printer for the run, so the
    /// probe is not repeated on every call. Never throws
    /// (a failed probe is just "no proxy").</summary>
    private async Task<bool> UseProxyAsync(MoonrakerCall? proxy, CancellationToken ct)
    {
        if (proxy is null) return false;
        if (ReferenceEquals(_probedTarget, proxy.Target)
            && Equals(_probedMethod, proxy.Method))
            return _proxyWorks;
        var works = false;
        try
        {
            var (ok, json, _) = await proxy("GET", "/server/spoolman/status", null, ct);
            if (ok && json is not null)
            {
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("result", out var result)
                    && result.ValueKind == JsonValueKind.Object
                    && result.TryGetProperty("spoolman_connected", out var connected)
                    && connected.ValueKind == JsonValueKind.True)
                    works = true;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Program.Log($"[spoolman] Moonraker spoolman status probe failed ({ex.Message}) — using direct REST.");
        }
        _probedTarget = proxy.Target;
        _probedMethod = proxy.Method;
        _proxyWorks = works;
        return works;
    }

    /// <summary>One Spoolman API call (apiPath is the
    /// /v1/... path, without the /api prefix). Proxy first
    /// when the printer has a Spoolman link, direct REST
    /// second. A GET whose proxy transport fails falls
    /// back to direct; a PUT never retries over direct
    /// after a proxy attempt — the booking may already
    /// have landed and a retry could book twice. A
    /// Spoolman refusal (an error payload, either way) is
    /// authoritative and is never retried. Returns the
    /// parsed payload, or null when Spoolman could not be
    /// reached or refused. Never throws (except on
    /// cancellation).</summary>
    private async Task<JsonElement?> CallAsync(string method, string apiPath,
        string? query, string? bodyJson, MoonrakerCall? proxy, CancellationToken ct)
    {
        var isGet = string.Equals(method, "GET", StringComparison.OrdinalIgnoreCase);
        if (await UseProxyAsync(proxy, ct))
        {
            var (payload, transportFailed) = await CallViaProxyAsync(
                method, apiPath, query, bodyJson, proxy!, ct);
            if (payload is not null) return payload;
            if (!transportFailed) return null;
            if (!isGet) return null;
            Program.Log("[spoolman] Moonraker proxy transport failed; falling back to direct REST for this read.");
        }
        return await CallDirectAsync(method, apiPath, query, bodyJson, ct);
    }

    private async Task<(JsonElement? Payload, bool TransportFailed)> CallViaProxyAsync(
        string method, string apiPath, string? query, string? bodyJson,
        MoonrakerCall proxy, CancellationToken ct)
    {
        try
        {
            using var bodyDoc = bodyJson is null
                ? null : JsonDocument.Parse(bodyJson);
            var envelope = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["use_v2_response"] = true,
                ["request_method"] = method,
                ["path"] = "/api" + apiPath,
                ["query"] = query ?? "",
                ["body"] = bodyDoc?.RootElement.Clone(),
            });
            var (ok, json, error) = await proxy(
                "POST", "/server/spoolman/proxy", envelope, ct);
            if (!ok || json is null)
            {
                Program.Log($"[spoolman] Moonraker proxy call failed: {error}");
                return (null, true);
            }
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (!root.TryGetProperty("result", out var result))
            {
                Program.Log("[spoolman] Moonraker proxy answered without a result object.");
                return (null, true);
            }
            if (result.ValueKind == JsonValueKind.Object
                && result.TryGetProperty("error", out var err))
            {
                Program.Log($"[spoolman] Spoolman refused {method} {apiPath} via proxy: {err}");
                return (null, false);
            }
            if (result.ValueKind == JsonValueKind.Object
                && result.TryGetProperty("response_code", out var code)
                && code.ValueKind == JsonValueKind.Number
                && (code.GetInt32() < 200 || code.GetInt32() >= 300))
            {
                Program.Log($"[spoolman] Spoolman refused {method} {apiPath} via proxy: HTTP {code.GetInt32()}.");
                return (null, false);
            }
            if (result.ValueKind == JsonValueKind.Object
                && result.TryGetProperty("response", out var response))
                return (response.Clone(), false);
            // Non-v2 shape: the result itself is the payload.
            return (result.Clone(), false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Program.Log($"[spoolman] Moonraker proxy call failed: {ex.Message}");
            return (null, true);
        }
    }

    private async Task<JsonElement?> CallDirectAsync(string method, string apiPath,
        string? query, string? bodyJson, CancellationToken ct)
    {
        if (SpoolmanUrl.Length == 0)
        {
            Program.Log("[spoolman] No direct Spoolman URL configured (spoolman_url) — direct REST unavailable.");
            return null;
        }
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(DirectTimeout);
            var url = SpoolmanUrl + "/api" + apiPath
                + (string.IsNullOrEmpty(query) ? "" : "?" + query);
            using var req = new HttpRequestMessage(new HttpMethod(method), url);
            req.Headers.Accept.ParseAdd("application/json");
            if (bodyJson is not null)
                req.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");
            using var res = await _http.SendAsync(req, timeout.Token);
            var body = await res.Content.ReadAsStringAsync(timeout.Token);
            if (!res.IsSuccessStatusCode)
            {
                Program.Log($"[spoolman] Direct {method} {apiPath} refused: HTTP {(int)res.StatusCode}.");
                return null;
            }
            if (string.IsNullOrWhiteSpace(body)) return null;
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.Clone();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Program.Log($"[spoolman] Direct {method} {apiPath} failed: {ex.Message}");
            return null;
        }
    }

    // ----------------------------------------------------------
    // Parsing (Spoolman shapes, defensive — a missing or
    // wrong-typed field is null/empty, never an exception)
    // ----------------------------------------------------------

    private static string NormalizeUrl(string? url)
    {
        var value = (url ?? "").Trim().TrimEnd('/');
        if (value.Length == 0) return "";
        if (!value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            && !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return "";
        return value;
    }

    private static SpoolmanSpool? ParseSpool(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        if (!el.TryGetProperty("id", out var idEl)
            || idEl.ValueKind != JsonValueKind.Number)
            return null;
        var filament = el.TryGetProperty("filament", out var f)
            && f.ValueKind == JsonValueKind.Object ? f : (JsonElement?)null;
        return new SpoolmanSpool
        {
            Id = idEl.GetInt32(),
            FilamentId = filament is not null
                && filament.Value.TryGetProperty("id", out var fid)
                && fid.ValueKind == JsonValueKind.Number
                ? fid.GetInt32() : null,
            Vendor = VendorName(filament),
            Material = Str(filament, "material"),
            ColorHex = Str(filament, "color_hex"),
            DiameterMm = Num(filament, "diameter"),
            RemainingWeight = Num(el, "remaining_weight"),
            InitialWeight = Num(el, "initial_weight"),
            Location = Str(el, "location"),
            LastUsed = Str(el, "last_used"),
            Archived = el.TryGetProperty("archived", out var arch)
                && arch.ValueKind == JsonValueKind.True,
        };
    }

    private static SpoolmanFilament? ParseFilament(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object) return null;
        if (!el.TryGetProperty("id", out var idEl)
            || idEl.ValueKind != JsonValueKind.Number)
            return null;
        return new SpoolmanFilament
        {
            Id = idEl.GetInt32(),
            Vendor = VendorName(el),
            Material = Str(el, "material"),
            ColorHex = Str(el, "color_hex"),
            DiameterMm = Num(el, "diameter"),
        };
    }

    /// <summary>Spoolman's vendor is an object with a
    /// `name`, or plain text in older payloads.</summary>
    private static string VendorName(JsonElement? filament)
    {
        if (filament is null) return "";
        if (!filament.Value.TryGetProperty("vendor", out var vendor))
            return "";
        if (vendor.ValueKind == JsonValueKind.String)
            return vendor.GetString() ?? "";
        if (vendor.ValueKind == JsonValueKind.Object)
            return Str(vendor, "name");
        return "";
    }

    private static string Str(JsonElement? el, string name)
    {
        if (el is null) return "";
        if (!el.Value.TryGetProperty(name, out var value)) return "";
        return value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? "" : "";
    }

    private static double? Num(JsonElement? el, string name)
    {
        if (el is null) return null;
        if (!el.Value.TryGetProperty(name, out var value)) return null;
        return value.ValueKind == JsonValueKind.Number
            ? value.GetDouble() : null;
    }
}
