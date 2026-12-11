// C3D Print Bridge — filament compatibility (2026.1211.0103-tool-remap-autoslice-queue-filament,
// Marlena Dec 11, 2026, 01:02 EST).
//
// THE NO-MIX RULE (Marlena, Dec 11, 2026): never mix filament types that don't bond together
// within a single print — it will fail the job. The only exception is support vs. object:
// the support material CAN be a different type from the object (supports are meant to
// separate). A whole-job material change (the entire object in a different material, e.g.
// the whole Revolution ornament in PETG Green instead of PLA Green) is allowed — that is a
// job-level change, not a mix.
//
// This is the ONE statement of the rule on the bridge side. The dashboard mirrors it in
// PHP (C3D_Farm::filament_bonds_with / filament_whole_job_substitutes) so both sides can
// never disagree about a mix. The bridge is the last gate before plastic: AutoRemap.Remap
// refuses a resolved mix here, and FarmPoller.CrossTypeOverrideRefusal already refuses a
// cross-type override — the two together mean no mix ever ships, whichever path asked for it.

namespace C3DBridge;

public static class FilamentCompatibility
{
    /// <summary>True when two materials bond well enough to print
    /// together in one object. Same base always bonds (Safety.
    /// AmsMaterialBase normalises "PLA SnapSpeed" to PLA, so
    /// grades of one base bond). ABS and ASA bond (both
    /// styrenic). Every other cross-type pair does NOT bond:
    /// PLA/PETG, PLA/ABS, PETG/ABS, TPU with anything, and so
    /// on. Unknown/blank materials never bond — fail-closed:
    /// a material the bridge cannot name is never assumed to
    /// bond to anything.</summary>
    public static bool MaterialsBond(string? a, string? b)
    {
        var ba = Safety.AmsMaterialBase(a);
        var bb = Safety.AmsMaterialBase(b);
        if (string.IsNullOrWhiteSpace(ba) || string.IsNullOrWhiteSpace(bb))
            return false;
        if (string.Equals(ba, bb, StringComparison.OrdinalIgnoreCase))
            return true;
        // ABS <-> ASA: both styrenic, they bond.
        return (string.Equals(ba, "ABS", StringComparison.OrdinalIgnoreCase)
            && string.Equals(bb, "ASA", StringComparison.OrdinalIgnoreCase))
            || (string.Equals(ba, "ASA", StringComparison.OrdinalIgnoreCase)
            && string.Equals(bb, "ABS", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Whole-job substitutes for a material: the
    /// materials a WHOLE job (every object position together)
    /// may change to, same colour, when the job's own material
    /// is not loaded anywhere. PLA <-> PETG and ABS <-> ASA
    /// only. TPU, PC, PA/Nylon, HIPS, PVA, PVB, PP, PET and
    /// anything unknown have NO whole-job substitute — never
    /// auto-offered, never auto-applied. A substitute is an
    /// OFFER, not a silent swap: applying one needs a re-slice
    /// for the new material (different print temperatures), so
    /// the bridge names the offer in the hold reason and the
    /// dashboard applies it by re-slicing — the remap itself
    /// never swaps a job's material.</summary>
    public static IReadOnlyList<string> WholeJobSubstitutes(string? material)
    {
        var b = Safety.AmsMaterialBase(material);
        return b switch
        {
            "PLA" => new[] { "PETG" },
            "PETG" => new[] { "PLA" },
            "ABS" => new[] { "ASA" },
            "ASA" => new[] { "ABS" },
            _ => Array.Empty<string>(),
        };
    }

    /// <summary>The nearest whole-job substitute actually loaded
    /// right now: same colour (exact shade, else same colour
    /// name), substitute material, on a live tray. Returns the
    /// substitute material + tray, or null when no substitute
    /// is loaded anywhere. The colour must match — a
    /// different-colour substitute is never the "nearest"
    /// match for a product whose colour matters.</summary>
    public static (string Material, int Tray)? NearestWholeJobSubstitute(
        string? wantMaterial, string? wantColor, IReadOnlyList<AutoRemap.LiveTray> live)
    {
        if (string.IsNullOrWhiteSpace(wantMaterial) || string.IsNullOrWhiteSpace(wantColor))
            return null;
        foreach (var sub in WholeJobSubstitutes(wantMaterial))
        {
            foreach (var tray in live)
            {
                if (string.IsNullOrWhiteSpace(tray.Material))
                    continue;
                if (!Safety.MaterialsMatch(sub, tray.Material))
                    continue;
                if (!AutoRemap.ColorsMatchExact(wantColor, tray.Color)
                    && !AutoRemap.ColorsMatchByName(wantColor, tray.Color))
                    continue;
                return (sub, tray.Tray);
            }
        }
        return null;
    }
}
