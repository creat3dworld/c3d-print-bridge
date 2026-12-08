// CHAMBER CHECK FOR TRICKY MATERIALS (Bridge V2b, 2026.1207, CONTRACT.md §F.46).
//
// Before starting ABS / ASA, warn if the chamber is too cold.
// Warn ONLY — never block a print. The warning names the
// material, the live chamber temperature, and the file's own
// chamber target, and the print proceeds anyway.
//
// Thresholds come from the MATERIAL PROFILE, never hardcoded
// guesses: the file's own commanded chamber temperature — the
// M141 S value the slicer wrote from the ABS/ASA profile
// (GcodeDeclaration.ChamberTemp). When the file declares no
// chamber temperature, there is no threshold to compare
// against, so there is no warning. When the printer reports no
// live chamber temperature, the chamber cannot be measured, so
// there is no warning. Both gaps say so in the reason instead
// of warning on a guessed number.
//
// The warn rule (recorded): live chamber below the file's
// commanded chamber temperature at start. The chamber heats
// during the start sequence, so a cold chamber at dispatch is
// common — that is exactly what the warning is for: the
// operator sees the chamber is X °C against a Y °C target
// before the print commits to ABS/ASA, and can wait for it to
// heat or let the print run.
//
// Pure logic — the start-gate call and the dashboard report
// live in the FarmPoller.

namespace C3DBridge;

public static class ChamberCheck
{
    /// <summary>True when a material name is a chamber-sensitive
    /// one: ABS or ASA, including filled variants (ABS-GF,
    /// ASA-CF) and vendor-prefixed labels ("Bambu ABS"). The
    /// name is normalized (lowercase, split on space / dash /
    /// plus) and any token equal to "abs" or "asa" counts.</summary>
    public static bool IsTrickyMaterial(string? material)
    {
        if (string.IsNullOrWhiteSpace(material)) return false;
        var tokens = (material ?? "").ToLowerInvariant()
            .Split(new[] { ' ', '-', '_', '+' }, StringSplitOptions.RemoveEmptyEntries);
        return tokens.Any(t => t is "abs" or "asa");
    }

    /// <summary>Evaluate the chamber check for a start. Returns
    /// (warn, reason). Warns only when a tricky material is in
    /// the file AND the file commands a chamber temperature AND
    /// the live chamber temperature is known AND below that
    /// target. Every other case returns warn=false with a
    /// reason naming which piece was missing.</summary>
    public static (bool Warn, string Reason) Evaluate(
        IReadOnlyList<string>? materials, double? fileChamberTemp, double? liveChamberTemp)
    {
        var tricky = materials is not null
            ? materials.Where(m => IsTrickyMaterial(m)).Select(m => (m ?? "").Trim()).Where(m => m.Length > 0).ToList()
            : new List<string>();
        if (tricky.Count == 0)
            return (false, "No ABS/ASA in the file.");
        if (fileChamberTemp is not double target || target <= 0)
            return (false, $"Tricky material ({string.Join(", ", tricky)}) but the file commands no chamber temperature — no threshold to check against.");
        if (liveChamberTemp is not double live)
            return (false, $"Tricky material ({string.Join(", ", tricky)}) with a {target} °C chamber target, but the printer reports no live chamber temperature.");
        if (live >= target)
            return (false, $"Chamber {live} °C meets the file's {target} °C target for {string.Join(", ", tricky)}.");
        return (true, $"Chamber is {live} °C, below the file's {target} °C target for {string.Join(", ", tricky)} — print proceeds, watch for warping.");
    }
}
