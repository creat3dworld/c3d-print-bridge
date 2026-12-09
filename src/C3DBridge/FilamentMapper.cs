// C3D Print Bridge — CIEDE2000 filament-to-slot auto-map
// (2026.1128.1774-bridge-slice-service; CIEDE2000 +
// global-best-first since 2026.1208).
//
// Our own code. The colour term is CIEDE2000, reimplemented
// here in C# from the published standard (Sharma, Wu and
// Dalal 2005) — NOT copied from any source. The two
// algorithmic patterns (a perceptually uniform colour
// distance, and assigning globally-best (filament, slot)
// pairs first so an early filament can't steal a later
// one's exact match) come from U1 Control, bloodf/u1control
// (GPLv3) — reimplemented, not copied — the same way this
// file's original weights were written from the behavior
// described in ~/workspace/allmyprinters-research/
// code-analysis-2026-11-29.md §2.4, NOT copied from the
// AllMyPrinters slicer (AGPL-3.0) or any other source.
// The "suggest" half: the dashboard's 0291 ambiguity hold
// is the "ask" half (hold the job and let Marlena pick a
// head with one tap); this is the suggestion that feeds
// it. The bridge suggests; the dashboard (or the caller)
// decides. Pure static, fully harness-testable.
//
// Scoring, per project filament, over every usable slot
// (material set, not locked):
//   CIEDE2000 colour distance (0 = same colour, ~100 =
//   white against black; a just-noticeable difference is
//   ~1), so a grey maps to black/white rather than to
//   blue, and a perceptually close colour (tomato red)
//   beats a redmean-close one (orange) for a red filament
//   + 150 when the material family differs — above the
//     largest real colour distance (~100), so a
//     same-material slot always beats a different-material
//     one on colour alone (old scale: 1000 > 765)
//   + 10 when the family matches but the exact material
//     spelling differs ("PLA" vs "PLA+"): exact type
//     first, then family, then colour — the small
//     same-material penalty from U1 Control's spoolman
//     match_score idea. No vendor penalty: our slot
//     records carry no vendor.
//   + 500 when the slot is already taken by another
//     filament in this mapping — above the worst free-slot
//     score (150 + 100 + 25 = 275), so a free slot always
//     beats a taken one (old scale: 3000 > 1000+765+200).
//     A slot is only doubled when slots run out.
//   + 25 when the slot reports empty — ~1/4 of the colour
//     scale, the same proportion as the old 200 on the
//     0–765 redmean scale, so an empty exact-colour slot
//     loses to a filled slot within ΔE 25 of it.
// Lowest score wins. A slot whose color is unknown scores
// 120 — above any real colour pair (~100 max), so a
// known-color slot always wins, but below the material
// penalty (150), so an unknown-colour same-material slot
// still beats a known-colour different-material one —
// the same ordering as the old scale (765 < 1000).
// Assignment is global-best-first: every (filament, slot)
// pair is scored, the pairs are sorted by score, and
// pairs are assigned in that order, each filament and
// each slot used at most once. When slots run out, the
// leftover filaments double the best slot (charged the
// taken penalty, as before). The returned list keeps one
// MapSuggestion per filament in filament order; the
// Alternatives are that filament's own ranking by base
// score (no taken penalty), and Ambiguous means its top
// two are within 10 ΔE of each other.

using System.Globalization;

namespace C3DBridge;

public static class FilamentMapper
{
    public const double MaterialMismatchPenalty = 150; // > max real ΔE (~100)
    public const double SameFamilySpellingPenalty = 10; // same family, "PLA" vs "PLA+"
    public const double TakenSlotPenalty = 500; // > worst free-slot score (150 + 100 + 25)
    public const double EmptySlotPenalty = 25;
    public const double UnknownColorDistance = 120; // > any real pair, < MaterialMismatchPenalty
    public const double AmbiguityMargin = 10; // top two within 10 ΔE = ambiguous

    /// <summary>One filament the file needs: material + color.</summary>
    public sealed record ProjectFilament(string Material, string ColorHex);

    /// <summary>One live slot as the printer reports it.
    /// Slot is the printer's own slot id (e.g. "T2").
    /// Material "" = unset (not usable). IsEmpty = the slot
    /// reports no spool / no grams left. IsLocked = the
    /// printer says the slot cannot be used.</summary>
    public sealed record SlotCandidate(string Slot, string Material, string ColorHex, bool IsEmpty, bool IsLocked);

    /// <summary>The suggestion for one project filament: the
    /// best slot, its score, the ranked alternatives, and
    /// whether the top two are close enough to call it
    /// ambiguous (within AmbiguityMargin — the dashboard
    /// hold is the arbiter, this flag is only a hint).</summary>
    public sealed record MapSuggestion(
        int FilamentIndex,
        string FilamentMaterial,
        string FilamentColor,
        string? Slot,
        double Score,
        IReadOnlyList<(string Slot, double Score)> Alternatives,
        bool Ambiguous);

    /// <summary>Suggest a slot for each project filament.
    /// Returns one suggestion per filament, in order. A
    /// filament with no usable slot gets Slot = null and an
    /// empty alternatives list — never a guessed slot.
    /// Global-best-first: all (filament, slot) pairs are
    /// scored and sorted, then assigned in that order, so
    /// an early filament can't steal a later one's exact
    /// match. A slot is only doubled when slots run out.</summary>
    public static IReadOnlyList<MapSuggestion> Suggest(
        IReadOnlyList<ProjectFilament> project,
        IReadOnlyList<SlotCandidate> slots)
    {
        var usable = new List<SlotCandidate>();
        foreach (var slot in slots)
        {
            if (!string.IsNullOrWhiteSpace(slot.Material) && !slot.IsLocked)
                usable.Add(slot);
        }

        // Each filament's own ranking by base score (no taken
        // penalty): the Alternatives list and the Ambiguous
        // flag come from this, not from the assignment.
        var ranked = new List<List<(SlotCandidate Slot, double Score)>>();
        foreach (var fil in project)
        {
            var scored = new List<(SlotCandidate Slot, double Score)>();
            foreach (var slot in usable)
                scored.Add((slot, Score(fil, slot, taken: false)));
            scored.Sort((a, b) => a.Score.CompareTo(b.Score));
            ranked.Add(scored);
        }

        // Global-best-first: every pair, sorted by score
        // (filament index, then slot order break ties, so
        // the result is deterministic).
        var pairs = new List<(double Score, int Filament, int SlotOrder, string Slot)>();
        for (var i = 0; i < project.Count; i++)
        {
            for (var j = 0; j < ranked[i].Count; j++)
                pairs.Add((ranked[i][j].Score, i, j, ranked[i][j].Slot.Slot));
        }
        pairs.Sort((a, b) =>
        {
            var c = a.Score.CompareTo(b.Score);
            if (c != 0) return c;
            c = a.Filament.CompareTo(b.Filament);
            return c != 0 ? c : a.SlotOrder.CompareTo(b.SlotOrder);
        });

        var assigned = new string?[project.Count];
        var assignedScore = new double[project.Count];
        var takenSlots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (score, fi, _, slot) in pairs)
        {
            if (assigned[fi] is not null || takenSlots.Contains(slot))
                continue;
            assigned[fi] = slot;
            assignedScore[fi] = score;
            takenSlots.Add(slot);
        }

        // Slots ran out: the filaments still unassigned double
        // their best slot, charged the taken penalty — the
        // same rule as before, only reached when there is no
        // free slot left.
        for (var i = 0; i < project.Count; i++)
        {
            if (assigned[i] is not null || ranked[i].Count == 0)
                continue;
            var best = ranked[i][0];
            assigned[i] = best.Slot.Slot;
            assignedScore[i] = Score(project[i], best.Slot, taken: true);
        }

        var outList = new List<MapSuggestion>();
        for (var i = 0; i < project.Count; i++)
        {
            var alternatives = ranked[i].Take(3)
                .Select(p => (p.Slot.Slot, p.Score)).ToList();
            var ambiguous = ranked[i].Count > 1
                && ranked[i][1].Score - ranked[i][0].Score < AmbiguityMargin;
            outList.Add(new MapSuggestion(i, project[i].Material, project[i].ColorHex,
                assigned[i], assigned[i] is null ? 0 : assignedScore[i],
                alternatives, ambiguous));
        }
        return outList;
    }

    /// <summary>Score one filament against one slot. Public
    /// so the harness pins the weights.</summary>
    public static double Score(ProjectFilament fil, SlotCandidate slot, bool taken)
    {
        var score = DeltaE(fil.ColorHex, slot.ColorHex);
        var filFamily = MaterialFamily(fil.Material);
        var slotFamily = MaterialFamily(slot.Material);
        if (!string.Equals(filFamily, slotFamily, StringComparison.OrdinalIgnoreCase))
        {
            score += MaterialMismatchPenalty;
        }
        else if (!string.Equals((fil.Material ?? "").Trim(), (slot.Material ?? "").Trim(),
            StringComparison.OrdinalIgnoreCase))
        {
            // Same family, different exact material ("PLA"
            // vs "PLA+"): a small penalty, so the exact
            // material wins a colour tie.
            score += SameFamilySpellingPenalty;
        }
        if (taken)
            score += TakenSlotPenalty;
        if (slot.IsEmpty)
            score += EmptySlotPenalty;
        return score;
    }

    /// <summary>CIEDE2000 colour difference of two hex sRGB
    /// colours (0 = the same, ~1 = barely visible, ~100 =
    /// white against black). UnknownColorDistance when
    /// either is not a colour. Public so the harness pins
    /// the metric against the published standard.</summary>
    public static double DeltaE(string hexA, string hexB)
    {
        var labA = ToLab(hexA);
        var labB = ToLab(hexB);
        if (labA is null || labB is null)
            return UnknownColorDistance;
        return Ciede2000(labA.Value, labB.Value);
    }

    /// <summary>CIELAB (D65) of a hex sRGB colour, or null
    /// when it is not a colour.</summary>
    public static (double L, double A, double B)? ToLab(string hex)
    {
        if (!TryParseHex(hex, out var r, out var g, out var b))
            return null;
        double Linear(int c)
        {
            var v = c / 255.0;
            return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }
        var rl = Linear(r);
        var gl = Linear(g);
        var bl = Linear(b);
        var x = (0.4124564 * rl + 0.3575761 * gl + 0.1804375 * bl) / 0.95047;
        var y = 0.2126729 * rl + 0.7151522 * gl + 0.0721750 * bl;
        var z = (0.0193339 * rl + 0.1191920 * gl + 0.9503041 * bl) / 1.08883;
        double F(double t) => t > 216.0 / 24389.0
            ? Math.Pow(t, 1.0 / 3.0)
            : (24389.0 / 27.0 * t + 16) / 116.0;
        var fx = F(x);
        var fy = F(y);
        var fz = F(z);
        return (116 * fy - 16, 500 * (fx - fy), 200 * (fy - fz));
    }

    /// <summary>CIEDE2000 (kL = kC = kH = 1) of two CIELAB
    /// colours, from the published standard (Sharma, Wu
    /// and Dalal 2005). Written here from the standard's
    /// definition, not from any implementation.</summary>
    private static double Ciede2000((double L, double A, double B) lab1, (double L, double A, double B) lab2)
    {
        var (l1, a1, b1) = lab1;
        var (l2, a2, b2) = lab2;
        if (!double.IsFinite(l1) || !double.IsFinite(a1) || !double.IsFinite(b1)
            || !double.IsFinite(l2) || !double.IsFinite(a2) || !double.IsFinite(b2))
            return UnknownColorDistance;
        var c1 = Hypot(a1, b1);
        var c2 = Hypot(a2, b2);
        var cBar = (c1 + c2) / 2;
        var cBar7 = Math.Pow(cBar, 7);
        var g = 0.5 * (1 - Math.Sqrt(cBar7 / (cBar7 + Math.Pow(25, 7))));
        var a1p = a1 * (1 + g);
        var a2p = a2 * (1 + g);
        var c1p = Hypot(a1p, b1);
        var c2p = Hypot(a2p, b2);
        var h1p = c1p == 0 ? 0 : Mod360(Math.Atan2(b1, a1p) * 180 / Math.PI);
        var h2p = c2p == 0 ? 0 : Mod360(Math.Atan2(b2, a2p) * 180 / Math.PI);
        var dLp = l2 - l1;
        var dCp = c2p - c1p;
        var dhp = 0.0;
        if (c1p * c2p != 0)
        {
            dhp = h2p - h1p;
            if (dhp > 180) dhp -= 360;
            else if (dhp < -180) dhp += 360;
        }
        var dHp = 2 * Math.Sqrt(c1p * c2p) * Math.Sin(DegreesToRadians(dhp) / 2);
        var lBar = (l1 + l2) / 2;
        var cBarp = (c1p + c2p) / 2;
        double hBarp;
        if (c1p * c2p == 0)
        {
            hBarp = h1p + h2p;
        }
        else if (Math.Abs(h1p - h2p) <= 180)
        {
            hBarp = (h1p + h2p) / 2;
        }
        else if (h1p + h2p < 360)
        {
            hBarp = (h1p + h2p + 360) / 2;
        }
        else
        {
            hBarp = (h1p + h2p - 360) / 2;
        }
        var t = 1 - 0.17 * Math.Cos(DegreesToRadians(hBarp - 30))
            + 0.24 * Math.Cos(DegreesToRadians(2 * hBarp))
            + 0.32 * Math.Cos(DegreesToRadians(3 * hBarp + 6))
            - 0.20 * Math.Cos(DegreesToRadians(4 * hBarp - 63));
        var lBarDelta = lBar - 50;
        var sL = 1 + 0.015 * lBarDelta * lBarDelta / Math.Sqrt(20 + lBarDelta * lBarDelta);
        var sC = 1 + 0.045 * cBarp;
        var sH = 1 + 0.015 * cBarp * t;
        var cBarp7 = Math.Pow(cBarp, 7);
        var rT = -2 * Math.Sqrt(cBarp7 / (cBarp7 + Math.Pow(25, 7)))
            * Math.Sin(DegreesToRadians(60 * Math.Exp(-Math.Pow((hBarp - 275) / 25, 2))));
        var dLTerm = dLp / sL;
        var dCTerm = dCp / sC;
        var dHTerm = dHp / sH;
        return Math.Sqrt(dLTerm * dLTerm + dCTerm * dCTerm + dHTerm * dHTerm
            + rT * dCTerm * dHTerm);
    }

    private static double Mod360(double degrees) => degrees - 360 * Math.Floor(degrees / 360);

    private static double DegreesToRadians(double degrees) => degrees * Math.PI / 180;

    // .NET has no Math.Hypot; sqrt(x² + y²) is exact enough here.
    private static double Hypot(double x, double y) => Math.Sqrt(x * x + y * y);

    /// <summary>Normalize a material name to its family:
    /// PLA, PETG, ABS, ASA, TPU, PC, PA (nylon counts as
    /// PA). Anything else keeps its upper-cased first token.
    /// "" stays "" (never matches a real family).</summary>
    public static string MaterialFamily(string material)
    {
        var m = (material ?? "").Trim().ToUpperInvariant();
        if (m.Length == 0)
            return "";
        if (m.StartsWith("PLA", StringComparison.Ordinal)) return "PLA";
        if (m.StartsWith("PETG", StringComparison.Ordinal)) return "PETG";
        if (m.StartsWith("ABS", StringComparison.Ordinal)) return "ABS";
        if (m.StartsWith("ASA", StringComparison.Ordinal)) return "ASA";
        if (m.StartsWith("TPU", StringComparison.Ordinal)) return "TPU";
        if (m.StartsWith("PC", StringComparison.Ordinal)) return "PC";
        if (m.StartsWith("PA", StringComparison.Ordinal) || m.StartsWith("NYLON", StringComparison.Ordinal)) return "PA";
        var token = m.Split(new[] { ' ', '-', '_' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        return token;
    }

    private static bool TryParseHex(string hex, out int r, out int g, out int b)
    {
        r = g = b = 0;
        if (string.IsNullOrWhiteSpace(hex))
            return false;
        hex = hex.Trim().TrimStart('#');
        if (hex.Length != 6)
            return false;
        if (!int.TryParse(hex[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r)) return false;
        if (!int.TryParse(hex[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g)) return false;
        if (!int.TryParse(hex[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b)) return false;
        return true;
    }
}
