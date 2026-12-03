// C3D Print Bridge — weighted filament-to-slot auto-map
// (2026.1128.1774-bridge-slice-service).
//
// Our own code, written from the behavior described in
// ~/workspace/allmyprinters-research/code-analysis-2026-11-29.md
// §2.4 — NOT copied from the AllMyPrinters slicer (AGPL-3.0)
// or any other source. The "suggest" half: the dashboard's
// 0291 ambiguity hold is the "ask" half (hold the job and let
// Marlena pick a head with one tap); this is the suggestion
// that feeds it. The bridge suggests; the dashboard (or the
// caller) decides. Pure static, fully harness-testable.
//
// Scoring, per project filament, over every usable slot
// (material set, not locked):
//   weighted RGB distance sqrt(2*dR^2 + 4*dG^2 + 3*dB^2)
//   + |saturation difference| (max-min per color), so a grey
//     maps to black/white rather than to blue
//   + 1000 when the material family differs
//   + 3000 when the slot is already taken by an earlier
//     filament in this mapping (a slot is only doubled when
//     slots run out)
//   + 200 when the slot reports empty
// Lowest score wins. A slot whose color is unknown scores
// the maximum color distance (765) — unknown color is no
// evidence of a match, so a known-color slot always wins.
// A slot with no material set is not usable and is never
// suggested. Assignment is greedy in project-filament order.

using System.Globalization;

namespace C3DBridge;

public static class FilamentMapper
{
    public const double MaterialMismatchPenalty = 1000;
    public const double TakenSlotPenalty = 3000;
    public const double EmptySlotPenalty = 200;
    public const double UnknownColorDistance = 765; // sqrt(2+4+3) * 255
    public const double AmbiguityMargin = 50; // best vs second-best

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
    /// empty alternatives list — never a guessed slot.</summary>
    public static IReadOnlyList<MapSuggestion> Suggest(
        IReadOnlyList<ProjectFilament> project,
        IReadOnlyList<SlotCandidate> slots)
    {
        var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var outList = new List<MapSuggestion>();
        for (var i = 0; i < project.Count; i++)
        {
            var fil = project[i];
            var scored = new List<(string Slot, double Score)>();
            foreach (var slot in slots)
            {
                if (string.IsNullOrWhiteSpace(slot.Material) || slot.IsLocked)
                    continue;
                var score = Score(fil, slot, taken.Contains(slot.Slot));
                scored.Add((slot.Slot, score));
            }
            scored.Sort((a, b) => a.Score.CompareTo(b.Score));
            if (scored.Count == 0)
            {
                outList.Add(new MapSuggestion(i, fil.Material, fil.ColorHex, null, 0,
                    Array.Empty<(string, double)>(), false));
                continue;
            }
            var best = scored[0];
            taken.Add(best.Slot);
            var ambiguous = scored.Count > 1 && scored[1].Score - best.Score < AmbiguityMargin;
            outList.Add(new MapSuggestion(i, fil.Material, fil.ColorHex, best.Slot, best.Score,
                scored.Take(3).ToList(), ambiguous));
        }
        return outList;
    }

    /// <summary>Score one filament against one slot. Public
    /// so the harness pins the weights.</summary>
    public static double Score(ProjectFilament fil, SlotCandidate slot, bool taken)
    {
        double score;
        if (TryParseHex(fil.ColorHex, out var fr, out var fg, out var fb)
            && TryParseHex(slot.ColorHex, out var sr, out var sg, out var sb))
        {
            var dr = fr - sr;
            var dg = fg - sg;
            var db = fb - sb;
            score = Math.Sqrt(2 * dr * dr + 4 * dg * dg + 3 * db * db);
            var satFil = Math.Max(Math.Max(fr, fg), fb) - Math.Min(Math.Min(fr, fg), fb);
            var satSlot = Math.Max(Math.Max(sr, sg), sb) - Math.Min(Math.Min(sr, sg), sb);
            score += Math.Abs(satFil - satSlot);
        }
        else
        {
            score = UnknownColorDistance;
        }
        if (!string.Equals(MaterialFamily(fil.Material), MaterialFamily(slot.Material), StringComparison.OrdinalIgnoreCase))
            score += MaterialMismatchPenalty;
        if (taken)
            score += TakenSlotPenalty;
        if (slot.IsEmpty)
            score += EmptySlotPenalty;
        return score;
    }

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
