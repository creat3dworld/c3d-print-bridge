// C3D Print Bridge — spool tracking (Bridge V2a,
// 2026.1207, CONTRACT.md §F.28).
//
// THE GAP (V1 report, Dec 7 2026): the bridge knows what
// filament a job needs and what trays report, but never
// tracks how much is LEFT on a spool — so a job can start
// on a spool that cannot finish it.
//
// WHAT A SPOOL IS HERE: one AMS tray's spool, keyed by
// printer serial + global tray number + RFID tag UID when
// the tray reports one. A tag UID identifies the physical
// spool across tray moves; a tray with no tag is keyed by
// tray alone and its record is dropped when the tray's
// material/color changes (a different spool was loaded).
//
// STARTING AMOUNT — NEVER INVENTED: the bridge has no
// printer-reported remaining grams. Bambu's MQTT AMS tray
// object carries no grams figure (verified: the adapter
// parses tray_type / tray_color / tag_uid only — there is
// no `remain` grams field in the payload the bridge
// reads), and the dashboard does not serve a remaining
// figure on farm/jobs yet. So a spool's remaining starts
// UNKNOWN and stays unknown until a starting amount
// arrives from one of exactly two sources, in this
// order:
//   1. `spool_start_grams` in bridge-config.json — the
//      owner records the grams on a fresh spool (key
//      "serial:slot", slot = global tray number, e.g.
//      "22E...:3"). Dashboard follow-up: serve
//      spool_remaining_g per tray on farm/jobs and this
//      source goes away.
//   2. Nothing else. No default spool size (a "1 kg
//      spool" guess would be wrong for 250 g / 3 kg
//      spools), no percent-to-grams conversion.
// A spool with unknown remaining is reported as unknown
// (status push `remaining_known: false`) and NEVER
// blocks a start — blocking on unknown would halt the
// farm for every spool whose start was never recorded.
//
// DEDUCTION: when a print finishes, the grams the job
// used are deducted from every spool that fed it (one
// spool per filament position, from the job's tray map).
// Measured grams win (U1 Moonraker filament_used);
// otherwise the slicer's file total (basis recorded on
// the spool record). A failed print deducts the same way
// — the filament was used — except a print that never
// confirmed started deducts nothing (no filament moved).
//
// PRE-START WARN: before a start, when every feeding
// spool's remaining is known and any spool holds less
// than the job needs, the job HOLDS with the plain
// reason naming the spool (material + color + tray) and
// the shortfall in grams. When any feeding spool is
// unknown the job starts and the log says which spool
// is unknown — the warn fires only on a KNOWN
// shortfall, never on a guess.
using System.Text.Json;
using System.Text.Json.Serialization;

namespace C3DBridge;

/// <summary>One tracked spool. RemainingG is null when
/// unknown — never 0-by-default (0 means "empty", which
/// is a claim, not a default).</summary>
public sealed record SpoolState
{
    [JsonPropertyName("printer_serial")] public string PrinterSerial { get; init; } = "";
    [JsonPropertyName("slot")] public string Slot { get; init; } = "";
    [JsonPropertyName("tag_uid")] public string TagUid { get; init; } = "";
    [JsonPropertyName("material")] public string Material { get; init; } = "";
    [JsonPropertyName("color")] public string Color { get; init; } = "";
    [JsonPropertyName("remaining_g")] public double? RemainingG { get; init; }
    [JsonPropertyName("remaining_basis")] public string RemainingBasis { get; init; } = "";
    [JsonPropertyName("updated_unix")] public long UpdatedUnix { get; init; }
}

/// <summary>The pre-start verdict for one job.</summary>
public sealed record SpoolStartCheck
{
    public required bool CanStart { get; init; }
    public required string Reason { get; init; }
    /// <summary>Feeding spools whose remaining is
    /// unknown — named in the log, never blocking.</summary>
    public required IReadOnlyList<string> UnknownSpools { get; init; }
}

public sealed class SpoolTracker
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly TimeSpan MinSaveInterval = TimeSpan.FromMinutes(5);

    public static string FilePathForAppDir(string appDir) => Path.Combine(appDir, "spool-state.json");
    public static SpoolTracker ForAppDir(string appDir) => new(FilePathForAppDir(appDir));

    private readonly string _path;
    private readonly Dictionary<string, SpoolState> _spools = new(StringComparer.OrdinalIgnoreCase);
    private bool _dirty;
    private DateTime _lastSaveUtc = DateTime.MinValue;

    public SpoolTracker(string path)
    {
        _path = path;
        try
        {
            if (File.Exists(_path))
            {
                var loaded = JsonSerializer.Deserialize<Dictionary<string, SpoolState>>(File.ReadAllText(_path), JsonOptions);
                if (loaded is not null)
                    foreach (var (k, v) in loaded) _spools[k] = v;
            }
        }
        catch { /* corrupt file: start empty, rewrite on save */ }
    }

    /// <summary>Store key: serial + global tray number.
    /// The tag UID rides inside the record, never in the
    /// key — a tray keeps its record when the spool is
    /// swapped only if the tag matches; see NoteTray.</summary>
    public static string Key(string printerSerial, string slot) => $"{printerSerial}:{slot}";

    public IReadOnlyDictionary<string, SpoolState> All => _spools;
    public SpoolState? Get(string printerSerial, string slot) =>
        _spools.TryGetValue(Key(printerSerial, slot), out var s) ? s : null;

    /// <summary>Record the operator's starting grams for
    /// a spool (bridge-config `spool_start_grams`, or a
    /// future dashboard-served figure). Overwrites any
    /// previous remaining for that tray — a fresh spool
    /// was loaded. The basis is recorded with it.</summary>
    public void SetStartingGrams(string printerSerial, string slot, string tagUid,
        string material, string color, double grams, string basis, DateTime now)
    {
        if (grams < 0) return;
        _spools[Key(printerSerial, slot)] = new SpoolState
        {
            PrinterSerial = printerSerial, Slot = slot, TagUid = tagUid ?? "",
            Material = material ?? "", Color = color ?? "",
            RemainingG = grams, RemainingBasis = basis,
            UpdatedUnix = new DateTimeOffset(now).ToUnixTimeSeconds(),
        };
        _dirty = true;
        SaveIfDue(now);
    }

    /// <summary>Note what a live tray reports right now.
    /// A tray whose tag UID changed (or whose material /
    /// color changed on an untagged tray) is a DIFFERENT
    /// spool: its remaining resets to unknown — the old
    /// spool's grams never carry over to a new spool.
    /// A tray reporting the same spool keeps its
    /// remaining untouched (only the identity fields
    /// refresh). Never invents a remaining.</summary>
    public void NoteTray(string printerSerial, string slot, string tagUid,
        string material, string color, DateTime now)
    {
        var key = Key(printerSerial, slot);
        var existing = _spools.TryGetValue(key, out var s) ? s : null;
        var tag = tagUid ?? "";
        var sameSpool = existing is not null
            && string.Equals(existing.TagUid, tag, StringComparison.OrdinalIgnoreCase)
            && (tag.Length > 0 && tag != "0000000000000000"
                || (string.Equals(existing.Material, material ?? "", StringComparison.OrdinalIgnoreCase)
                    && string.Equals(existing.Color, color ?? "", StringComparison.OrdinalIgnoreCase)));
        if (existing is null || !sameSpool)
        {
            _spools[key] = new SpoolState
            {
                PrinterSerial = printerSerial, Slot = slot, TagUid = tag,
                Material = material ?? "", Color = color ?? "",
                RemainingG = null, RemainingBasis = "",
                UpdatedUnix = new DateTimeOffset(now).ToUnixTimeSeconds(),
            };
            _dirty = true;
            SaveIfDue(now);
            return;
        }
        if (!string.Equals(existing.Material, material ?? "", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(existing.Color, color ?? "", StringComparison.OrdinalIgnoreCase))
        {
            _spools[key] = existing with
            {
                Material = material ?? "", Color = color ?? "",
                UpdatedUnix = new DateTimeOffset(now).ToUnixTimeSeconds(),
            };
            _dirty = true;
            SaveIfDue(now);
        }
    }

    /// <summary>Deduct grams used from one spool. A
    /// spool with unknown remaining stays unknown (a
    /// deduction from unknown is still unknown — the
    /// tracker never subtracts from a number it never
    /// had). Remaining never goes below 0; a deduction
    /// that would take it below 0 clamps at 0 and the
    /// caller names the shortfall, never a negative.</summary>
    public void Deduct(string printerSerial, string slot, double grams, string basis, DateTime now)
    {
        if (grams <= 0) return;
        var key = Key(printerSerial, slot);
        if (!_spools.TryGetValue(key, out var s)) return;
        if (s.RemainingG is null) return;
        _spools[key] = s with
        {
            RemainingG = Math.Max(0, s.RemainingG.Value - grams),
            RemainingBasis = basis,
            UpdatedUnix = new DateTimeOffset(now).ToUnixTimeSeconds(),
        };
        _dirty = true;
        SaveIfDue(now);
    }

    /// <summary>Pre-start check for one job. `feeds`
    /// is one entry per filament position the plate uses:
    /// (printer serial, global tray number, spool label
    /// for messages). `needGrams` is the job's total
    /// filament need (the slicer's file total); null when
    /// the file was never parsed — no need means no
    /// check, the job starts (a parse failure is its own
    /// hold elsewhere, never a spool verdict). A known
    /// shortfall HOLDS with the spool + shortfall named;
    /// unknown spools are listed, never blocking.</summary>
    public SpoolStartCheck CheckStart(
        IReadOnlyList<(string PrinterSerial, string Slot, string Label)> feeds,
        double? needGrams)
    {
        var unknown = new List<string>();
        if (needGrams is null or <= 0)
            return new SpoolStartCheck { CanStart = true, Reason = "", UnknownSpools = unknown };
        foreach (var (serial, slot, label) in feeds)
        {
            var spool = Get(serial, slot);
            if (spool?.RemainingG is null)
            {
                unknown.Add(label);
                continue;
            }
            if (spool.RemainingG.Value + 0.001 < needGrams.Value)
            {
                var shortfall = needGrams.Value - spool.RemainingG.Value;
                return new SpoolStartCheck
                {
                    CanStart = false,
                    Reason = $"Spool {label} has {spool.RemainingG.Value:0.#} g left but this print needs {needGrams.Value:0.#} g — short by {shortfall:0.#} g. Load a fuller spool of the same material and colour, or record the spool's starting grams.",
                    UnknownSpools = unknown,
                };
            }
        }
        return new SpoolStartCheck { CanStart = true, Reason = "", UnknownSpools = unknown };
    }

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
            File.WriteAllText(_path, JsonSerializer.Serialize(_spools, JsonOptions));
            _dirty = false;
            _lastSaveUtc = DateTime.UtcNow;
        }
        catch { /* never throws */ }
    }
}
