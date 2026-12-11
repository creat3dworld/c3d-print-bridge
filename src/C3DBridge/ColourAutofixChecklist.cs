// C3D Print Bridge — colour-failure auto-fix checklist
// (2026.1211.1716-colour-autofix-checklist, Marlena Dec 11).
// Bridge half: when send-time remap cannot map a colour, the
// hold reason carries the checklist the bridge/dashboard ran:
// re-read AMS, shade/Any/duplicate remap, temp-shift to a
// printer holding the colour, reslice missing colour/type,
// declared-only material substitute, runout duplicate,
// stale-error/IP rediscover, bed visual recheck, plate-fit
// rotate/split, queue reorder, purge/prime in start sequence.
// Pure static, no I/O. Dashboard owns shifting/reslicing;
// bridge owns remap/runout/start. Never substitutes material
// unless declared, never mixes non-bonding types.
namespace C3DBridge;

public static class ColourAutofixChecklist
{
    public static string Describe(
        IReadOnlyList<AutoRemap.PlateFilament> needed,
        IReadOnlyList<AutoRemap.LiveTray> trays,
        string? missingDetail)
    {
        var needs = string.Join(", ", needed
            .Where(f => !string.IsNullOrWhiteSpace(f.Material) || !string.IsNullOrWhiteSpace(f.Color))
            .Select(f => $"{f.Material} {AutoRemap.DisplayColor(f.Color)}".Trim()));
        var duplicates = trays
            .Where(t => !string.IsNullOrWhiteSpace(t.Material))
            .GroupBy(t => $"{t.Material.Trim().ToUpperInvariant()}|{AutoRemap.DisplayColor(t.Color).ToUpperInvariant()}")
            .Where(g => g.Count() > 1)
            .Select(g => string.Join("+", g.Select(t => $"A{t.Tray + 1}")))
            .ToList();
        var dupText = duplicates.Count > 0
            ? $"duplicate/runout tray {string.Join("; ", duplicates)}"
            : "no duplicate runout tray";
        return "Colour auto-fix checklist: re-read AMS; shade-insensitive/Any/duplicate remap tried; " +
               $"temp-shift to printer holding {needs} checked by dashboard; reslice missing colour/material/type queued if slice is blocker; " +
               $"material substitute only if declared compatible (never guessed, never mix non-bonding); {dupText}; " +
               "stale-error clear/IP rediscover, bed visual recheck, plate-fit rotate/split, queue reorder so other jobs proceed; " +
               "purge/prime only in start sequence. " +
               (string.IsNullOrWhiteSpace(missingDetail) ? "" : $"Missing: {missingDetail}");
    }
}
