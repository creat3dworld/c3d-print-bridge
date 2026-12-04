// C3D Print Bridge — send-time AMS auto-remap
// (2026.1203.1792-auto-remap, Marlena Dec 3, 2026).
//
// At send time the bridge matches each filament position
// (material + color) in the sliced file to the live AMS tray
// that actually has that material and color, and sends the job
// with that mapping. No re-slice, no manual tray picking. The
// file still says A1,A2; the send remaps to A3,A4. Only HOLDS
// when a needed color genuinely is not loaded. Multi-AMS: if
// AMS1 runs out of Red but AMS2 has Red (same type and color),
// it picks up from AMS2.
//
// This is an EXACT match, not a suggestion: material family
// AND color must match (see ColorsMatchForRemap). A
// nearest-but-wrong color is never sent — that is a hold, not
// a remap. It is the send-time half of auto-shift (which moves
// the job); auto-remap makes the job printable on the printer
// it lands on. It is NOT FilamentMapper: that file is the
// weighted nearest-color SUGGESTION that feeds the dashboard's
// ambiguity hold ("ask"), and it stays exactly as it is.
//
// Color matching uses ONLY the dashboard-published names
// (CONTRACT.md §F.3, C3D_Watchtower::filament_color_names —
// an 8-entry exact-hex table). The bridge never invents color
// names ad hoc: an unmapped hex stays its own hex, never a
// guessed name. A file red #FF0000 therefore does NOT match a
// tray red #F72323 (both unmapped, not equal) — the job holds
// and the hold names the missing color. The table grows as new
// spools are seen (the dashboard owns it); a hold is the
// honest behavior until then, never a wrong-color print.
//
// Pure static, fully harness-testable. No I/O, no logging,
// no dashboard calls: FarmPoller calls Remap with the plate's
// filament list and the printer's live trays and acts on the
// result.

using System.Globalization;

namespace C3DBridge;

public static class AutoRemap
{
    /// <summary>One filament the sliced file needs: the
    /// material + color of one filament position, in project
    /// order, as the plate's G-code header declares them
    /// (filament_type / filament_colour). "" on either side
    /// means the plate does not declare it — unknown, never
    /// guessed.</summary>
    public sealed record PlateFilament(string Material, string Color);

    /// <summary>One live AMS tray, as the printer reports
    /// it. Tray is the 0-based tool index (contract §F.3).
    /// AmsId is the AMS unit (0 = first unit) — the
    /// multi-AMS fallback scans trays in slot-index order,
    /// so the first unit wins and the second is the fallback.
    /// Material "" means the tray reports no filament.</summary>
    public sealed record LiveTray(int Tray, int AmsId, string Material, string Color);

    /// <summary>The remap outcome. Ok false always carries
    /// MissingDetail naming the first position that could not
    /// be mapped (material+color, or that the file does not
    /// declare it). TrayMap is one entry per file position
    /// (null where a position needs no tray); Changed is true
    /// when any used position's tray differs from its claim.
    /// Detail is the human mapping summary for the log.</summary>
    public sealed record RemapResult(
        bool Ok,
        int?[] TrayMap,
        bool Changed,
        string Detail,
        string? MissingDetail);

    /// <summary>Build the live-tray list from the printer's
    /// live AMS slots (PrinterStatus.Ams.Slots). Slot ids
    /// that are not integers are skipped — a tray the bridge
    /// cannot address is never a remap target. Returned in
    /// slot-index order (first AMS unit first).</summary>
    public static IReadOnlyList<LiveTray> LiveTraysFromSlots(IEnumerable<AmsSlot> slots)
    {
        var list = new List<LiveTray>();
        foreach (var slot in slots)
        {
            if (!int.TryParse((slot.Slot ?? "").Trim(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var tray))
                continue;
            list.Add(new LiveTray(tray, slot.AmsId, slot.Material ?? "", slot.Color ?? ""));
        }
        list.Sort((a, b) => a.Tray.CompareTo(b.Tray));
        return list;
    }

    /// <summary>The dashboard's hex→name table, verbatim
    /// mirror of CONTRACT.md §F.3 /
    /// C3D_Watchtower::filament_color_names() — exact hex
    /// only (uppercase, alpha stripped). Returns the color
    /// name, or null when the hex is unmapped. A non-hex
    /// value also returns null. The table is the ONLY color
    /// vocabulary the bridge may use; it grows on the
    /// dashboard side as new spools are seen.</summary>
    public static string? ColorNameForHex(string value)
    {
        var hex = TryHex(value);
        if (hex is null)
            return null;
        return hex switch
        {
            "1E88E5" => "Blue",
            "000000" => "Black",
            "E72F1D" => "Red",
            "E2DEDB" => "White",
            "FFFFFF" => "White",
            "161616" => "Black",
            "DE4343" => "Red",
            "0A2989" => "Blue",
            _ => null,
        };
    }

    /// <summary>The display form of a color for a hold
    /// reason or a log line: the table name when the hex
    /// resolves to one ("Black"), else the value as given
    /// (an unmapped hex stays its hex — never a guessed
    /// name; a name stays itself).</summary>
    public static string DisplayColor(string color)
    {
        var c = (color ?? "").Trim();
        if (c.Length == 0)
            return c;
        return ColorNameForHex(c) ?? c;
    }

    /// <summary>Color match for the remap: two colors match
    /// when they resolve to the SAME table name, or are
    /// exactly the same 6-digit hex (alpha stripped), or are
    /// the same name (case-insensitive), or one side is a
    /// name that resolves via Safety.ColorHexForName to the
    /// other side's hex (the 0221 rule, for the job's own
    /// color name). An empty side never matches. An unmapped
    /// hex matches only an exactly equal hex — never a
    /// nearest color, never a guessed name.</summary>
    public static bool ColorsMatchForRemap(string wanted, string actual)
    {
        var w = (wanted ?? "").Trim();
        var a = (actual ?? "").Trim();
        if (w.Length == 0 || a.Length == 0)
            return false;
        if (string.Equals(w, a, StringComparison.OrdinalIgnoreCase))
            return true;
        var wHex = TryHex(w);
        var aHex = TryHex(a);
        // Table names FIRST: two different hexes for the same
        // color (slicer black #000000 vs printer black 161616)
        // match on the name — an exact-hex check here would
        // refuse every black/white/red/blue remap before the
        // table is ever consulted.
        var wName = wHex is not null ? ColorNameForHex(wHex) : w;
        var aName = aHex is not null ? ColorNameForHex(aHex) : a;
        if (wName is not null && aName is not null &&
            string.Equals(wName, aName, StringComparison.OrdinalIgnoreCase))
            return true;
        if (wHex is not null && aHex is not null)
            return string.Equals(wHex, aHex, StringComparison.OrdinalIgnoreCase);
        if (wHex is not null && aHex is null)
        {
            var resolved = Safety.ColorHexForName(a);
            return resolved is not null &&
                string.Equals(wHex, resolved, StringComparison.OrdinalIgnoreCase);
        }
        if (wHex is null && aHex is not null)
        {
            var resolved = Safety.ColorHexForName(w);
            return resolved is not null &&
                string.Equals(aHex, resolved, StringComparison.OrdinalIgnoreCase);
        }
        return false;
    }

    /// <summary>Derive the tray map from the live AMS state.
    /// file is the plate's per-position filaments (project
    /// order); usedPositions are the plate's used filament
    /// positions (only used positions need a tray); claimed
    /// is the job's current tray map (from ams_slots, or the
    /// single ams_slot expanded to every used position) —
    /// null entries where the job claims nothing; live is the
    /// printer's live AMS trays in slot-index order.
    /// Per used position, in order: a claimed tray whose live
    /// material+color still match the file position is KEPT
    /// (explicit wins when correct); otherwise the first live
    /// tray matching the file position's material+color is
    /// picked (first unit first — that IS the multi-AMS
    /// fallback: AMS1 out of Red, AMS2 has Red, the job picks
    /// up from AMS2). A tray already assigned to an earlier
    /// position is reused only when that position wants the
    /// same filament — two positions on the same spool is
    /// valid; two different filaments never share a tray. A
    /// position whose file filament is unknown keeps its
    /// claim when it has one (the remap cannot prove it
    /// wrong) and fails the remap when it has none. The first
    /// position with no live tray fails the whole remap —
    /// MissingDetail names its material+color. Unused
    /// positions keep their claim (or null) unvalidated.</summary>
    public static RemapResult Remap(
        IReadOnlyList<PlateFilament> file,
        int[] usedPositions,
        int?[]? claimed,
        IReadOnlyList<LiveTray> live)
    {
        var count = file.Count;
        var size = Math.Max(count, 1);
        if (claimed is not null)
            size = Math.Max(size, claimed.Length);
        foreach (var p in usedPositions)
            if (p >= 0)
                size = Math.Max(size, p + 1);
        var map = new int?[size];
        if (claimed is not null)
            for (var i = 0; i < claimed.Length && i < map.Length; i++)
                map[i] = claimed[i];
        var taken = new Dictionary<int, (string Material, string Color)>();
        var changed = false;
        var lines = new List<string>();
        foreach (var pos in usedPositions.Distinct().OrderBy(p => p))
        {
            if (pos < 0 || pos >= count)
            {
                return new RemapResult(false, map, false, "",
                    $"filament position {pos} is used by the plate but the file declares only {count} filament(s) — no tray can be derived for it");
            }
            var want = file[pos];
            if (string.IsNullOrWhiteSpace(want.Material) || string.IsNullOrWhiteSpace(want.Color))
            {
                var keptTray = map[pos];
                if (keptTray is not null)
                {
                    lines.Add($"position {pos} (filament not declared by the plate): tray {keptTray.Value} kept (unverifiable)");
                    continue;
                }
                return new RemapResult(false, map, false, "",
                    $"filament position {pos} (material+color not declared by the plate) has no AMS tray — set its tray (ams_slots) and retry");
            }
            var claim = map[pos];
            if (claim is not null)
            {
                var liveClaim = live.FirstOrDefault(t => t.Tray == claim.Value);
                if (liveClaim is not null &&
                    Safety.MaterialsMatch(want.Material, liveClaim.Material) &&
                    ColorsMatchForRemap(want.Color, liveClaim.Color) &&
                    (!taken.TryGetValue(claim.Value, out var served) || SameFilament(served, want)))
                {
                    taken[claim.Value] = (want.Material, want.Color);
                    lines.Add($"position {pos} ({want.Material} {DisplayColor(want.Color)}): tray {claim.Value} kept (explicit, still correct)");
                    continue;
                }
            }
            LiveTray? pick = null;
            foreach (var tray in live)
            {
                if (string.IsNullOrWhiteSpace(tray.Material))
                    continue;
                if (!Safety.MaterialsMatch(want.Material, tray.Material))
                    continue;
                if (!ColorsMatchForRemap(want.Color, tray.Color))
                    continue;
                if (taken.TryGetValue(tray.Tray, out var served) && !SameFilament(served, want))
                    continue;
                pick = tray;
                break;
            }
            if (pick is null)
            {
                return new RemapResult(false, map, false, "",
                    $"filament position {pos} ({want.Material} {DisplayColor(want.Color)}) has no live AMS tray holding it — load {want.Material} {DisplayColor(want.Color)} or set the tray, job left queued");
            }
            map[pos] = pick.Tray;
            taken[pick.Tray] = (want.Material, want.Color);
            changed = true;
            var unit = pick.AmsId > 0 ? $" (AMS {Char.ConvertFromUtf32('A' + pick.AmsId)})" : "";
            lines.Add(claim is not null
                ? $"position {pos} ({want.Material} {DisplayColor(want.Color)}): tray {claim.Value} -> tray {pick.Tray}{unit} (claimed tray no longer holds it)"
                : $"position {pos} ({want.Material} {DisplayColor(want.Color)}): tray {pick.Tray}{unit} (no tray specified)");
        }
        var detail = "auto-remap: " + string.Join("; ", lines) + "; file still declares its original trays";
        return new RemapResult(true, map, changed, detail, null);
    }

    private static bool SameFilament((string Material, string Color) a, PlateFilament b) =>
        Safety.MaterialsMatch(a.Material, b.Material) &&
        ColorsMatchForRemap(a.Color, b.Color);

    /// <summary>6-digit RGB (uppercase, no '#') from a hex
    /// value, stripping an 8-digit RRGGBBAA alpha suffix —
    /// the same rule as Safety.TryHex. Null when the value
    /// is not a hex color.</summary>
    internal static string? TryHex(string value)
    {
        var v = (value ?? "").Trim().TrimStart('#');
        if (v.Length == 6 && v.All(Uri.IsHexDigit)) return v.ToUpperInvariant();
        if (v.Length == 8 && v.All(Uri.IsHexDigit)) return v[..6].ToUpperInvariant();
        return null;
    }
}
