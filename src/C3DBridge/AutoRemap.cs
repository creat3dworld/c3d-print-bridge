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
// Color matching uses the dashboard-published names
// (CONTRACT.md §F.3, C3D_Watchtower::filament_color_names —
// an 8-entry exact-hex table: Red, Blue, Black, White) and,
// since 2026.1203.1794-colormatch, a hue-derived fallback
// that resolves an UNMAPPED hex to one of those SAME four
// names when it falls clearly inside that color's hue /
// lightness range (a red is a red whatever the shade: the
// Gift Wrap Cutter job declared PLA #C12E1F and the live
// tray held PLA #FF0000 — both red, refused by 1792's
// exact-hex table, remapped by 1794). The vocabulary never
// grows here: hues outside it (green, yellow, orange,
// purple, pink) stay unmapped and match only an exactly
// equal hex — never a guessed name, never a nearest color.
// The table still wins over the hue rule wherever it
// speaks (its off-white / near-black entries are the
// canonical shades). Material still matches exactly and
// separately: PLA never serves PETG of the same color name.
//
// Match order is TIERED (Marlena Dec 3, 20:03): FIRST the
// exact shade (same material + same hex — the head the
// file specifies), THEN the same color name in any shade
// (the next best). A claimed tray wins among matches of
// its own tier, but an exact-shade tray elsewhere beats a
// same-name claim. NEVER a different color name, NEVER a
// different material.
//
// Pure static, fully harness-testable. No I/O, no logging,
// no dashboard calls: FarmPoller calls Remap with the plate's
// filament list and the printer's live trays and acts on the
// result.

using System.Globalization;
using System.Text.Json;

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
    /// Detail is the human mapping summary for the log.
    /// FailedPosition is the used position that failed, when
    /// the failure is attributable to one position (null on
    /// success) — the caller uses it to name a per-job colour
    /// override when that position carries one
    /// (2026.1206.1802-filament-override).</summary>
    public sealed record RemapResult(
        bool Ok,
        int?[] TrayMap,
        bool Changed,
        string Detail,
        string? MissingDetail,
        int? FailedPosition = null);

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
            // U1 STALE-RFID HARDENING (2026.1206.1808-
            // u1-rfid-hardening): a stale slot is never a
            // remap target — the send-time remap cannot
            // send a job to a toolhead whose filament is
            // unknown. A position needing its filament
            // fails the remap with a MissingDetail naming
            // the missing filament, and holds.
            if (slot.Stale)
                continue;
            list.Add(new LiveTray(tray, slot.AmsId, slot.Material ?? "", slot.Color ?? ""));
        }
        list.Sort((a, b) => a.Tray.CompareTo(b.Tray));
        return list;
    }

    /// <summary>The dashboard's hex→name table, verbatim
    /// mirror of CONTRACT.md §F.3 /
    /// C3D_Watchtower::filament_color_names() — exact hex
    /// only (uppercase, alpha stripped) — checked FIRST;
    /// then, since 2026.1203.1794-colormatch, a hue-derived
    /// fallback (ColorNameByHue) that resolves an unmapped
    /// hex to one of the table names when it falls clearly
    /// inside that color's hue / lightness range. Returns
    /// the color name, or null when the hex is unmapped AND
    /// outside every table color's range. A non-hex value
    /// also returns null. The hue rule only resolves MORE
    /// hexes into the table's names, it never invents a name
    /// outside the vocabulary the dashboard already uses
    /// for jobs (Red/Blue/Black/White, plus Green since
    /// 2026.1206.1803 item 4 — the U1's live green PETG).</summary>
    public static string? ColorNameForHex(string value)
    {
        var hex = TryHex(value);
        if (hex is null)
            return null;
        var table = hex switch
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
        return table ?? ColorNameByHue(hex);
    }

    /// <summary>Hue-derived color name for a hex the exact
    /// table does not cover (2026.1203.1794-colormatch).
    /// Maps ONLY into the dashboard table's four names —
    /// Red, Blue, Black, White — and returns null for
    /// everything else, so a green / yellow / orange /
    /// purple / pink hex stays unmapped (exact-hex match
    /// only) until the dashboard publishes a name for it.
    /// Boundaries are deliberately conservative, so a
    /// shade on the edge stays unmapped rather than
    /// matching the wrong color:
    /// - Near-black by absolute spread (2026.1204.1797-
    ///   remap-black): max channel &lt;= 40 AND channel
    ///   spread &lt;= 12 is Black, whatever the relative
    ///   saturation says. The relative delta/max ratio is
    ///   meaningless this close to zero — a black
    ///   filament's reported hex with a slight cast
    ///   (#080A0D, RGB 8,10,13: delta 5 on a max of 13,
    ///   ratio 0.38) read as "chromatic" and then fell
    ///   under the lightness floor, so it resolved to NO
    ///   name and the remap refused it against a live
    ///   Black tray. A spread of 12 or less on a max of
    ///   40 is tint, not a color; a genuinely dark color
    ///   (a dark red at delta 32, a dark navy at delta
    ///   30) keeps its hue name or stays unmapped exactly
    ///   as before.
    /// - Achromatic (HSV saturation &lt; 0.35): max channel
    ///   &lt;= 40 is Black, lightness &gt;= 225 is White,
    ///   anything between is a grey — unmapped.
    /// - Chromatic (saturation &gt;= 0.35, lightness 15–200):
    ///   hue &lt;= 15° or &gt;= 345° is Red, 200–260° is Blue.
    ///   A pale red (lightness &gt; 200) is pink, not red;
    ///   a near-black red (lightness &lt; 15) is black in
    ///   all but name — both stay unmapped.</summary>
    internal static string? ColorNameByHue(string hex)
    {
        var r = Convert.ToInt32(hex[..2], 16);
        var g = Convert.ToInt32(hex.Substring(2, 2), 16);
        var b = Convert.ToInt32(hex.Substring(4, 2), 16);
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;
        // Near-black by absolute spread (2026.1204.1797-
        // remap-black): this dark AND this close to grey
        // is black — the relative delta/max ratio below
        // cannot be trusted this close to zero (a 5-unit
        // spread on a 13-unit max is tint, not a hue).
        // Checked FIRST so a tinted near-black never
        // reaches the chromatic lightness floor.
        if (max <= 40 && delta <= 12)
            return "Black";
        // Achromatic (grey scale): saturation too low for a
        // hue to mean anything. Black / White by lightness
        // only; mid greys are unmapped (no "Grey" in the
        // dashboard vocabulary).
        if (max == 0 || delta / (double)max < 0.35)
        {
            if (max <= 40)
                return "Black";
            if ((max + min) / 2.0 >= 225)
                return "White";
            return "Grey";
        }
        // Chromatic: a hue this pale or this dark is not a
        // color the table would name — pink at the top,
        // near-black at the bottom.
        var lightness = (max + min) / 2.0;
        if (lightness < 15 || lightness > 240)
            return null;
        double hue;
        if (max == r)
        {
            hue = 60 * (((g - b) / (double)delta) % 6);
            if (hue < 0)
                hue += 360;
        }
        else if (max == g)
            hue = 60 * (((b - r) / (double)delta) + 2);
        else
            hue = 60 * (((r - g) / (double)delta) + 4);
        if (hue <= 15 || hue >= 345)
            return "Red";
        if (hue >= 200 && hue <= 260)
            return "Blue";
        // QUEUE-CLEARING (2026.1206.1803, item 4): nearest-
        // colour naming — the green sector. Until this build
        // a green hue fell through to null, so a green hex
        // had NO name anywhere: the U1's live PETG #1B5E20
        // (hue ~124) read as nameless, and a job wanting
        // green PETG could match nothing. "Green" is a colour
        // name the dashboard already uses (stocked product
        // colours, order colours); the bridge adopts it for
        // matching only — the table gains one hue sector, not
        // an exact-hex entry, so ANY green hex names Green
        // (nearest-colour by hue, not a per-hex lookup).
        // Yellow (35-70), orange (15-35), purple (260-345)
        // stay unmapped, exactly as before — no other sector
        // is added without a live case for it.
        if (hue > 15 && hue <= 45) return "Orange";
        if (hue > 45 && hue < 70) return "Yellow";
        if (hue >= 70 && hue <= 170)
            return "Green";
        if (hue > 170 && hue < 200) return "Teal";
        if (hue > 260 && hue <= 320) return "Purple";
        if (hue > 320 && hue < 345) return "Pink";
        return null;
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

    /// <summary>Color match for the remap, either tier:
    /// exact shade (ColorsMatchExact) OR same color name
    /// (ColorsMatchByName). The remap itself prefers the
    /// tiers in order — this predicate only says the two
    /// colors are comparable at all. An empty side never
    /// matches. An unmapped hex (a hue outside the table's
    /// four colors) matches only an exactly equal hex —
    /// never a nearest color, never a guessed name.</summary>
    public static bool ColorsMatchForRemap(string wanted, string actual) =>
        ColorsMatchExact(wanted, actual) || ColorsMatchByName(wanted, actual);

    /// <summary>Tier 1 — exact shade (Marlena Dec 3, 20:03):
    /// the two colors are the same color in the strong
    /// sense: the same 6-digit hex (alpha stripped, '#'
    /// tolerated), the same name (case-insensitive), or
    /// one side a name that resolves via
    /// Safety.ColorHexForName to the other side's hex (the
    /// 0221 rule, for the job's own color name). Two
    /// different hexes that share only a color NAME
    /// (slicer black #000000 vs printer black 161616) are
    /// NOT exact — that is tier 2. An empty side never
    /// matches.</summary>
    public static bool ColorsMatchExact(string wanted, string actual)
    {
        var w = (wanted ?? "").Trim();
        var a = (actual ?? "").Trim();
        if (w.Length == 0 || a.Length == 0)
            return false;
        if (string.Equals(w, a, StringComparison.OrdinalIgnoreCase))
            return true;
        var wHex = TryHex(w);
        var aHex = TryHex(a);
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

    /// <summary>Tier 2 — same color name (Marlena Dec 3,
    /// 20:03): both sides resolve to the SAME color name —
    /// the exact table name, or the hue-derived name (1794:
    /// two reds of different shades match on "Red"). A side
    /// that is itself a name counts as that name; a hex
    /// counts as the name ColorNameForHex gives it (null
    /// when unmapped). An empty side never matches; an
    /// unmapped hex never matches by name.</summary>
    public static bool ColorsMatchByName(string wanted, string actual)
    {
        var w = (wanted ?? "").Trim();
        var a = (actual ?? "").Trim();
        if (w.Length == 0 || a.Length == 0)
            return false;
        var wHex = TryHex(w);
        var aHex = TryHex(a);
        var wName = wHex is not null ? ColorNameForHex(wHex) : StripShade(w);
        var aName = aHex is not null ? ColorNameForHex(aHex) : StripShade(a);
        return wName is not null && aName is not null &&
            string.Equals(wName, aName, StringComparison.OrdinalIgnoreCase);
    }

    private static string StripShade(string name)
    {
        var n = name.Trim();
        foreach (var q in new[] { "Light ", "Dark ", "Bright ", "Deep ", "Pale " })
            if (n.StartsWith(q, StringComparison.OrdinalIgnoreCase)) return n[q.Length..].Trim();
        return n.Equals("Gray", StringComparison.OrdinalIgnoreCase) ? "Grey" : n;
    }

    /// <summary>True when a plate filament position is an
    /// "any" position (2026.1206.1803-queue-clearing): its
    /// wanted colour is the literal "any" AND its material is
    /// known. A blank material is never an "any" — the remap
    /// cannot match a material it does not know, so that
    /// position takes the unknown-filament path instead.</summary>
    internal static bool IsAnyPosition(IReadOnlyList<PlateFilament> file, int pos) =>
        pos >= 0 && pos < file.Count &&
        !string.IsNullOrWhiteSpace(file[pos].Material) &&
        IsAnyColour(file[pos].Color);

    /// <summary>Derive the tray map from the live AMS state.
    /// file is the plate's per-position filaments (project
    /// order); usedPositions are the plate's used filament
    /// positions (only used positions need a tray); claimed
    /// is the job's current tray map (from ams_slots, or the
    /// single ams_slot expanded to every used position) —
    /// null entries where the job claims nothing; live is the
    /// printer's live AMS trays in slot-index order.
    /// Per used position, in order, TWO passes (Marlena Dec
    /// 3, 20:03 — tiered, not flat):
    /// Pass 1 — exact shade: the head the file specifies.
    /// The claimed tray wins among exact matches (explicit);
    /// otherwise the first live tray holding the exact shade
    /// (same material + same hex).
    /// Pass 2 — same color name, any shade: the next best.
    /// The claimed tray wins among same-name matches;
    /// otherwise the first live tray holding the same
    /// material in the same color name (first unit first —
    /// that IS the multi-AMS fallback: AMS1 out of Red,
    /// AMS2 has Red, the job picks up from AMS2). An
    /// exact-shade tray elsewhere BEATS a same-name claim.
    /// NEVER a different color name, NEVER a different
    /// material. A tray already assigned to an earlier
    /// position is reused only when that position wants the
    /// same filament — two positions on the same spool is
    /// valid; two different filaments never share a tray. A
    /// position whose file filament is unknown keeps its
    /// claim when it has one (the remap cannot prove it
    /// wrong) and fails the remap when it has none. The first
    /// position with no live tray fails the whole remap —
    /// MissingDetail names its material+color. Unused
    /// positions keep their claim (or null) unvalidated.
    /// "ANY" (2026.1206.1803-queue-clearing, Marlena Dec 6
    /// 2026): a position whose wanted colour is the literal
    /// "any" (material required) is resolved in a SECOND pass,
    /// after the named positions — named colours claim their
    /// trays first, "any" positions second, against the trays
    /// left. Each "any" resolves RANDOMLY among the still-free
    /// live trays of its material whose colour is not already
    /// claimed by another position in the job (distinct
    /// COLOURS, not just distinct trays — two trays can hold
    /// the same colour); the operator's claimed tray wins when
    /// it is still eligible, then the cached pick for this job
    /// (cachedAnyPicks — FarmPoller caches the pick per job id
    /// so it is stable across polls and re-resolves only when
    /// the picked tray is no longer available), then a fresh
    /// random pick. All still-eligible claims and cached picks
    /// are restored BEFORE any fresh random pick happens, so
    /// one position's re-resolution can never steal another
    /// position's still-valid cached tray. No free tray of the
    /// material fails the remap with a MissingDetail naming
    /// the missing material, never a colour. The Detail line
    /// for an "any" pick is exactly "position {pos} (any
    /// {Material}): tray A{n} ({Material} {Colour})" — the
    /// dashboard's remap_resolved_from_reason reads it out of
    /// the started-report reason.</summary>
    public static RemapResult Remap(
        IReadOnlyList<PlateFilament> file,
        int[] usedPositions,
        int?[]? claimed,
        IReadOnlyList<LiveTray> live,
        IReadOnlyDictionary<int, int>? cachedAnyPicks = null,
        IReadOnlyCollection<int>? supportPositions = null)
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
        // "ANY" (2026.1206.1803-queue-clearing): the colour
        // names already claimed by the named pass (the actual
        // colours of the trays the named positions took) are
        // what an "any" pick must differ from — distinct
        // colours, not just distinct trays.
        var claimedColourKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var orderedUsed = usedPositions.Distinct().OrderBy(p => p).ToArray();
        // NUMBERING (2026.1206.1803, contract rule — Marlena
        // Dec 6): wire positions are 0-based; every HUMAN-
        // facing label is 1-based on both sides. The
        // MissingDetail strings below are human hold text, so
        // they name position pos+1 ("filament position 2" for
        // wire position 1 — the live "filament position 1
        // (PETG Red)" was wire position 1 and read as the
        // first filament). The `lines` entries are the
        // structured remap token the dashboard parses
        // (position N (any ...): tray ...), a machine token —
        // those stay 0-based, exactly as the dashboard's
        // remap_resolved_from_reason expects. FailedPosition
        // stays the 0-based wire position (callers add 1
        // when they render it).
        foreach (var pos in orderedUsed)
        {
            if (pos < 0 || pos >= count)
            {
                return new RemapResult(false, map, false, "",
                    $"filament position {pos + 1} is used by the plate but the file declares only {count} filament(s) — no tray can be derived for it",
                    pos);
            }
        }
        // Pass 1 — named positions, in position order (the
        // tiered matching as before; "any" positions are
        // skipped here and resolved in pass 2).
        foreach (var pos in orderedUsed)
        {
            if (IsAnyPosition(file, pos))
                continue;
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
                    $"filament position {pos + 1} (material+color not declared by the plate) has no AMS tray — set its tray (ams_slots) and retry",
                    pos);
            }
            var claim = map[pos];
            // Two passes, tiered (Marlena Dec 3, 20:03):
            // exact shade first, same color name second.
            // Within a pass the claimed tray wins (explicit);
            // an exact-shade tray elsewhere beats a
            // same-name claim.
            LiveTray? ClaimIf(Func<string, string, bool> colorMatch)
            {
                if (claim is null)
                    return null;
                var liveClaim = live.FirstOrDefault(t => t.Tray == claim.Value);
                if (liveClaim is null || string.IsNullOrWhiteSpace(liveClaim.Material))
                    return null;
                if (!Safety.MaterialsMatch(want.Material, liveClaim.Material))
                    return null;
                if (!colorMatch(want.Color, liveClaim.Color))
                    return null;
                if (taken.TryGetValue(claim.Value, out var served) && !SameFilament(served, want))
                    return null;
                return liveClaim;
            }

            LiveTray? ScanFor(Func<string, string, bool> colorMatch)
            {
                // LESS PURGE WASTE (2026.1211.0103, Marlena Dec
                // 11 01:02): among the trays that match at this
                // tier, prefer one on an AMS unit this job
                // already uses — fewer unit switches, fewer
                // purges. The tier still decides first (an
                // exact shade on another unit beats a same-name
                // tray on this one); the unit is only the
                // tie-break inside one tier.
                var usedUnits = new HashSet<int>();
                foreach (var takenTray in taken.Keys)
                {
                    var takenLive = live.FirstOrDefault(t => t.Tray == takenTray);
                    if (takenLive is not null)
                        usedUnits.Add(takenLive.AmsId);
                }
                LiveTray? first = null;
                foreach (var tray in live)
                {
                    if (string.IsNullOrWhiteSpace(tray.Material))
                        continue;
                    if (!Safety.MaterialsMatch(want.Material, tray.Material))
                        continue;
                    if (!colorMatch(want.Color, tray.Color))
                        continue;
                    if (taken.TryGetValue(tray.Tray, out var served) && !SameFilament(served, want))
                        continue;
                    first ??= tray;
                    if (usedUnits.Contains(tray.AmsId))
                        return tray;
                }
                return first;
            }

            var pick = ClaimIf(ColorsMatchExact) ?? ScanFor(ColorsMatchExact);
            var pickKind = "exact shade";
            if (pick is null)
            {
                pick = ClaimIf(ColorsMatchByName) ?? ScanFor(ColorsMatchByName);
                pickKind = "same color name";
            }
            if (pick is null)
            {
                // Human hold text: 1-based (see the numbering
                // comment above). `want` is the EFFECTIVE
                // position — the file's filament with the whole
                // (material, colour) pair replaced when an
                // override applies, never field-merged — so
                // the material and the colour always come from
                // ONE source: the file, or the override. The
                // live "PETG Red" read as a mix because the
                // plate itself disagrees with the library file
                // (plate header PETG from the slice presets,
                // library project_settings PLA) — the bridge
                // reports the plate header, the dashboard the
                // library file; the file_parsed report now
                // carries the plate's filaments so the
                // dashboard can flag the disagreement.
                // CLOSEST MATCH (2026.1211.0103, Marlena Dec
                // 11 01:02): when the exact filament is not
                // loaded, name the nearest whole-job
                // substitute that IS loaded (same colour,
                // substitute material — the whole job would
                // print in it, never a mix). An offer only:
                // applying it needs a re-slice for the new
                // material, so the bridge never swaps the
                // material here.
                var holdDetail = $"filament position {pos + 1} ({want.Material} {DisplayColor(want.Color)}) has no live AMS tray holding it — load {want.Material} {DisplayColor(want.Color)} or set the tray, job left queued";
                var offer = FilamentCompatibility.NearestWholeJobSubstitute(want.Material, want.Color, live);
                if (offer is not null)
                    holdDetail += $" Closest match loaded: {offer.Value.Material} {DisplayColor(want.Color)} on tray A{offer.Value.Tray + 1} — the whole job could print in {offer.Value.Material} {DisplayColor(want.Color)} instead (a whole-job change, not a mix; it needs a re-slice for {offer.Value.Material}).";
                holdDetail += " " + ColourAutofixChecklist.Describe(file, live, holdDetail);
                return new RemapResult(false, map, false, "", holdDetail, pos);
            }
            var kept = claim is not null && pick.Tray == claim.Value;
            map[pos] = pick.Tray;
            taken[pick.Tray] = (want.Material, want.Color);
            claimedColourKeys.Add(ColorKeyForRemap(pick.Color));
            if (!kept)
                changed = true;
            var unit = pick.AmsId > 0 ? $" (AMS {Char.ConvertFromUtf32('A' + pick.AmsId)})" : "";
            lines.Add(kept
                ? $"position {pos} ({want.Material} {DisplayColor(want.Color)}): tray {claim!.Value} kept (explicit, {pickKind})"
                : claim is not null
                    ? $"position {pos} ({want.Material} {DisplayColor(want.Color)}): tray {claim.Value} -> tray {pick.Tray}{unit} (claimed tray no longer holds it; {pickKind})"
                    : $"position {pos} ({want.Material} {DisplayColor(want.Color)}): tray {pick.Tray}{unit} ({pickKind})");
        }
        // Pass 2 — "any" positions (2026.1206.1803-queue-
        // clearing): each resolves to a RANDOM live tray of
        // its material whose colour is not already claimed by
        // another position in this job — distinct colours, not
        // just distinct trays. Two sub-passes, in order:
        // (2a) every "any" position whose operator claim or
        // cached pick is still eligible takes it — the cached
        // picks are ALL restored before any fresh random pick
        // happens, so one position's re-resolution can never
        // steal another position's still-valid cached tray
        // (a re-randomised position 0 once took the tray
        // position 1 had cached, and position 1's stable pick
        // moved for no reason); (2b) the positions still
        // unresolved pick randomly among the still-free
        // trays. A tray already assigned to another position
        // is never reused: two "any" positions on one tray
        // would print one colour. No free tray of the
        // material holds the job, naming the missing
        // MATERIAL plainly, never a colour.
        var anyPositions = orderedUsed.Where(p => IsAnyPosition(file, p)).ToList();
        void TakeAnyPick(int pos, LiveTray pick)
        {
            var claim = map[pos];
            var kept = claim is not null && pick.Tray == claim.Value;
            map[pos] = pick.Tray;
            taken[pick.Tray] = (file[pos].Material, pick.Color);
            claimedColourKeys.Add(ColorKeyForRemap(pick.Color));
            if (!kept)
                changed = true;
            // The line shape is the dashboard's contract
            // (0373 remap_resolved_from_reason): one line per
            // resolved "any" position, 0-based, exactly
            // "position {pos} (any {Material}): tray A{n}
            // ({Material} {Colour})" — the started-report
            // reason carries it and the job card reads the
            // parenthesised "Material Colour" back out of it.
            // Nothing else is appended to this line.
            lines.Add($"position {pos} (any {file[pos].Material}): tray A{pick.Tray + 1} ({file[pos].Material} {DisplayColor(pick.Color)})");
        }
        LiveTray? AnyTrayIfEligible(int trayIdx, string material)
        {
            var tray = live.FirstOrDefault(t => t.Tray == trayIdx);
            if (tray is null || string.IsNullOrWhiteSpace(tray.Material))
                return null;
            if (!Safety.MaterialsMatch(material, tray.Material))
                return null;
            if (taken.ContainsKey(tray.Tray))
                return null;
            if (claimedColourKeys.Contains(ColorKeyForRemap(tray.Color)))
                return null;
            return tray;
        }
        var unresolvedAny = new List<int>();
        foreach (var pos in anyPositions)
        {
            var want = file[pos];
            var claim = map[pos];
            LiveTray? pick = null;
            if (claim is not null)
                pick = AnyTrayIfEligible(claim.Value, want.Material);
            if (pick is null && cachedAnyPicks is not null &&
                cachedAnyPicks.TryGetValue(pos, out var cachedTray))
                pick = AnyTrayIfEligible(cachedTray, want.Material);
            if (pick is null)
                unresolvedAny.Add(pos);
            else
                TakeAnyPick(pos, pick);
        }
        foreach (var pos in unresolvedAny)
        {
            var want = file[pos];
            var eligible = live.Where(t =>
                !string.IsNullOrWhiteSpace(t.Material) &&
                Safety.MaterialsMatch(want.Material, t.Material) &&
                !taken.ContainsKey(t.Tray) &&
                !claimedColourKeys.Contains(ColorKeyForRemap(t.Color))).ToList();
            if (eligible.Count == 0)
            {
                // Human hold text: 1-based (see the numbering
                // comment in pass 1). The material only — never
                // a colour — because an "any" position has no
                // colour to name.
                return new RemapResult(false, map, false, "",
                    $"filament position {pos + 1} (any {want.Material}) has no free {want.Material} tray. " + ColourAutofixChecklist.Describe(file, live, $"any {want.Material}"),
                    pos);
            }
            TakeAnyPick(pos, eligible[Random.Shared.Next(eligible.Count)]);
        }
        // NO-MIX GATE (2026.1211.0103, Marlena Dec 11 01:02):
        // the resolved materials across the OBJECT positions
        // must all bond together — a mix would fail the print.
        // Support positions are exempt (supports are meant to
        // separate, so a support material may be a different
        // type). A mix fails with a plain-words reason naming
        // both positions and the fix; the job never ships
        // mixed. A whole-job change is NOT a mix: when every
        // object position resolves to the SAME substitute
        // material, the gate passes (the substitution itself
        // is decided upstream — an override or a re-slice —
        // never here).
        var mixRefusal = CheckObjectCompatibility(file, usedPositions, map, live, supportPositions);
        if (mixRefusal is not null)
            return mixRefusal;
        var detail = "auto-remap: " + string.Join("; ", lines) + "; file still declares its original trays";
        return new RemapResult(true, map, changed, detail, null);
    }

    /// <summary>NO-MIX GATE (2026.1211.0103): the resolved
    /// material per used OBJECT position must bond with every
    /// other object position's resolved material
    /// (FilamentCompatibility.MaterialsBond). Support positions
    /// are exempt. Returns a failed RemapResult naming the
    /// mix in plain words, or null when the job is uniform
    /// (or uniformly substituted). The resolved material is
    /// the live tray's material for the position's mapped
    /// tray, falling back to the file's declared material
    /// when the tray is not in the live list.</summary>
    internal static RemapResult? CheckObjectCompatibility(
        IReadOnlyList<PlateFilament> file,
        int[] usedPositions,
        int?[] map,
        IReadOnlyList<LiveTray> live,
        IReadOnlyCollection<int>? supportPositions)
    {
        string? ResolvedMaterial(int pos)
        {
            if (pos >= 0 && pos < map.Length && map[pos] is int trayIdx)
            {
                var tray = live.FirstOrDefault(t => t.Tray == trayIdx);
                if (tray is not null && !string.IsNullOrWhiteSpace(tray.Material))
                    return tray.Material;
            }
            return pos >= 0 && pos < file.Count ? file[pos].Material : null;
        }
        var objectPositions = usedPositions
            .Where(p => p >= 0 && p < file.Count)
            .Where(p => supportPositions is null || !supportPositions.Contains(p))
            .ToArray();
        for (var i = 0; i < objectPositions.Length; i++)
        {
            for (var j = i + 1; j < objectPositions.Length; j++)
            {
                var a = objectPositions[i];
                var b = objectPositions[j];
                var ma = ResolvedMaterial(a);
                var mb = ResolvedMaterial(b);
                if (string.IsNullOrWhiteSpace(ma) || string.IsNullOrWhiteSpace(mb))
                    continue;
                if (FilamentCompatibility.MaterialsBond(ma, mb))
                    continue;
                return new RemapResult(false, map, false, "",
                    $"filament position {b + 1} resolved to {mb} but filament position {a + 1} is {ma} — {ma} and {mb} do not bond together, so the print would fail. Load matching filament for all object positions, or change the whole job to one material (support material may differ).",
                    b);
            }
        }
        return null;
    }

    private static bool SameFilament((string Material, string Color) a, PlateFilament b) =>
        Safety.MaterialsMatch(a.Material, b.Material) &&
        ColorsMatchForRemap(a.Color, b.Color);

    /// <summary>One per-job colour override entry: the material
    /// + colour the printer should actually use for one filament
    /// position (2026.1206.1802-filament-override, Route B —
    /// "tricks the printer into thinking red is white"). Colour
    /// is a hex (#RRGGBB, with or without '#') or a colour name
    /// ("White") — matched against live trays with the same
    /// tiered matching as the remap itself.</summary>
    public sealed record FilamentOverride(string Material, string Colour);

    /// <summary>Parse the contract `filament_override` field
    /// ({ position: { material, colour } }, positions 0-based
    /// in project order) from a job's extension data. The inner
    /// colour key is `colour` per the contract; `color` is
    /// accepted as an alias (the dashboard spells the field
    /// `color` everywhere else). Entries that are malformed —
    /// a non-numeric position, a position below 0, a missing or
    /// blank material or colour — are skipped, never guessed: a
    /// skipped entry behaves as no override for that position.
    /// A non-object value parses as no overrides. Pure static,
    /// fully harness-testable. The dictionary overload is the
    /// same parse over the named FarmJob.FilamentOverrideJson
    /// property (2026.1206.1803-queue-clearing); the JsonElement
    /// overload is the extension-data path and delegates to
    /// it.</summary>
    public static IReadOnlyDictionary<int, FilamentOverride> ParseOverrides(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return new Dictionary<int, FilamentOverride>();
        var entries = new Dictionary<string, JsonElement>();
        foreach (var prop in element.EnumerateObject())
            entries[prop.Name] = prop.Value;
        return ParseOverrides(entries);
    }

    /// <summary>The same parse over an already-split entry
    /// map (position key => entry object), as carried by the
    /// named FarmJob.FilamentOverrideJson property. See the
    /// JsonElement overload for the malformed-entry rules.</summary>
    public static IReadOnlyDictionary<int, FilamentOverride> ParseOverrides(IReadOnlyDictionary<string, JsonElement> entries)
    {
        var map = new Dictionary<int, FilamentOverride>();
        if (entries is null)
            return map;
        foreach (var (name, entry) in entries)
        {
            if (!int.TryParse(name.Trim(), NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var pos) || pos < 0)
                continue;
            if (entry.ValueKind != JsonValueKind.Object)
                continue;
            string? material = null;
            string? colour = null;
            foreach (var field in entry.EnumerateObject())
            {
                if (field.Value.ValueKind != JsonValueKind.String)
                    continue;
                if (string.Equals(field.Name, "material", StringComparison.OrdinalIgnoreCase))
                    material = field.Value.GetString();
                else if (string.Equals(field.Name, "colour", StringComparison.OrdinalIgnoreCase))
                    colour = field.Value.GetString();
                else if (string.Equals(field.Name, "color", StringComparison.OrdinalIgnoreCase) && colour is null)
                    colour = field.Value.GetString();
            }
            if (string.IsNullOrWhiteSpace(material) || string.IsNullOrWhiteSpace(colour))
                continue;
            map[pos] = new FilamentOverride(material.Trim(), colour.Trim());
        }
        return map;
    }

    /// <summary>True when an override colour is the "any"
    /// sentinel (2026.1206.1803-queue-clearing, Marlena Dec 6
    /// 2026): the literal string "any" (case-insensitive) in
    /// a filament_override entry's colour, with a material
    /// REQUIRED — the position resolves at send time to a
    /// random live tray of that material. Never a real colour
    /// name: no filament is ever called "any".</summary>
    public static bool IsAnyColour(string? colour) =>
        string.Equals((colour ?? "").Trim(), "any", StringComparison.OrdinalIgnoreCase);

    /// <summary>The distinctness key of a colour for the
    /// "any" pass: the colour NAME when the value resolves to
    /// one (a hex through ColorNameForHex, a table name
    /// itself), else the value as given, lowercased — an
    /// unmapped hex is its own colour, so two trays holding
    /// the same unmapped hex count as the same colour and two
    /// different unmapped hexes count as different colours.
    /// Two values with the same key are the same colour for
    /// "any" purposes, whatever their shade.</summary>
    internal static string ColorKeyForRemap(string color)
    {
        var c = (color ?? "").Trim();
        if (c.Length == 0)
            return "";
        return ColorNameForHex(c)?.ToLowerInvariant() ?? c.ToLowerInvariant();
    }

    /// <summary>The override application outcome. Effective is
    /// the file's filament list with every overridden USED
    /// position replaced by the override's material+colour;
    /// Overridden is the set of positions replaced; Note names
    /// each replacement in plain words ("colour override:
    /// position 2 file PETG Red → PETG White (your
    /// override)" — positions in the Note are 1-based,
    /// human labels; the wire positions stay 0-based),
    /// "" when nothing was replaced. The file itself is never
    /// touched — the replacement lives only in this in-memory
    /// list, so the override can never leak onto the file or
    /// another job. Overrides for positions the plate does not
    /// use, or beyond the file's declared filaments, are
    /// ignored.</summary>
    public sealed record OverrideApplication(
        IReadOnlyList<PlateFilament> Effective,
        IReadOnlySet<int> Overridden,
        string Note);

    /// <summary>Apply a job's colour overrides to the file's
    /// filament list, in memory only. The override wins over
    /// the file's declaration for that position; every other
    /// position keeps the file's filament, and a job with no
    /// overrides gets the file's list back unchanged (today's
    /// behaviour). Pure static, fully harness-testable.</summary>
    public static OverrideApplication ApplyOverrides(
        IReadOnlyList<PlateFilament> file,
        IReadOnlyCollection<int> usedPositions,
        IReadOnlyDictionary<int, FilamentOverride>? overrides)
    {
        var effective = file.ToList();
        var overridden = new HashSet<int>();
        var lines = new List<string>();
        if (overrides is not null)
        {
            foreach (var pos in usedPositions.Distinct().OrderBy(p => p))
            {
                if (pos < 0 || pos >= effective.Count)
                    continue;
                if (!overrides.TryGetValue(pos, out var ov))
                    continue;
                var declared = effective[pos];
                effective[pos] = new PlateFilament(ov.Material, ov.Colour);
                overridden.Add(pos);
                // Human-facing note line: 1-based (numbering
                // rule). The replacement is the whole pair,
                // never field-merged, so the line always names
                // one source per side (file vs override).
                lines.Add($"position {pos + 1} file {declared.Material} {DisplayColor(declared.Color)} → {ov.Material} {DisplayColor(ov.Colour)} (your override)");
            }
        }
        var note = lines.Count == 0 ? "" : "colour override: " + string.Join("; ", lines);
        return new OverrideApplication(effective, overridden, note);
    }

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
