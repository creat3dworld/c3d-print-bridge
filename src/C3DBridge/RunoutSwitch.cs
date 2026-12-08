// C3D Print Bridge — runout mid-print switch (Bridge
// V2a, 2026.1207, CONTRACT.md §F.29).
//
// THE SITUATION: a spool runs out mid-print. The
// printer pauses (Bambu: AMS runout pause; U1: Klipper
// runout-sensor pause). The bridge must decide, from
// LIVE reports only, whether the print can continue on
// another spool — and never resume a print onto a spool
// that does not match, never resume onto an empty tray,
// never lose the job record.
//
// THE SWITCH ITSELF is the printer's own AMS backup
// behaviour: when a Bambu AMS spool runs out, the
// printer switches to another tray holding the SAME
// material + colour (Bambu's AMS filament backup) — the
// bridge cannot re-map a running print's filament
// positions (the ams_mapping is fixed at send time), so
// the bridge's job is the DECISION + the resume: verify
// a genuine match exists on another unit, then resume.
// When no genuine match exists the print stays paused
// and the bridge reports it HELD with the plain reason
// naming the missing material + colour — the operator
// loads a matching spool and resumes by hand.
//
// DETECTION (all three must hold, all from live data):
//   1. the printer is PAUSED and the job confirmed
//      printing (a pause before confirmation is a
//      start failure, not a runout — handled elsewhere);
//   2. the tray that fed the job now reports NO
//      filament (material empty on the live slot — the
//      same "empty" reading the AMS safety path uses);
//   3. the pause was not already handled (one decision
//      per pause episode — the caller dedupes by job +
//      pause time).
// MATCH RULE (same as auto-remap, Marlena Dec 3): same
// material (normalized) + same colour (shade-insensitive,
// by colour name — AutoRemap's matcher). The match must
// be on a DIFFERENT AMS unit than the empty tray when
// the printer has more than one unit; on a single-unit
// machine any other tray counts. A match on the SAME
// tray, or a tray whose material/colour is unknown, is
// never a match. The candidate tray must itself report
// filament present.
//
// Pure logic — the caller supplies the live slots and
// the job's feed, and executes the resume + reports.
using System.Text.Json;

namespace C3DBridge;

/// <summary>One live tray as the runout decision sees
/// it: global tray number, AMS unit, material, colour,
/// and whether the printer reports filament present.
/// Material/colour "" = unknown or empty — never
/// matched on.</summary>
public sealed record RunoutTray
{
    public required string Slot { get; init; }
    public required int AmsId { get; init; }
    public required string Material { get; init; }
    public required string Color { get; init; }
    public required bool HasFilament { get; init; }
}

/// <summary>The runout decision for one paused print.</summary>
public sealed record RunoutDecision
{
    /// <summary>"resume" (a genuine match — resume
    /// onto it), "hold" (no match — stay paused, report
    /// held), or "no_action" (this pause is not a
    /// runout — the caller leaves it alone).</summary>
    public required string Action { get; init; }
    public string? ToSlot { get; init; }
    public string? ToLabel { get; init; }
    public required string Reason { get; init; }
}

public static class RunoutSwitch
{
    /// <summary>Decide what a paused print does. `sourceSlot`
    /// is the global tray number that fed the job;
    /// `sourceMaterial`/`sourceColor` are the job's
    /// material + colour. `slots` are the printer's LIVE
    /// trays right now. Pure: no I/O, no printer calls.</summary>
    public static RunoutDecision Decide(
        bool printConfirmed,
        string sourceSlot, string sourceMaterial, string sourceColor,
        IReadOnlyList<RunoutTray> slots)
    {
        if (!printConfirmed)
            return new RunoutDecision { Action = "no_action", Reason = "Print never confirmed started; not a runout." };
        var source = slots.FirstOrDefault(s => string.Equals(s.Slot, sourceSlot, StringComparison.OrdinalIgnoreCase));
        if (source is null)
            return new RunoutDecision { Action = "no_action", Reason = $"Source tray {sourceSlot} is not in the printer's live tray report; cannot tell whether it ran out." };
        if (source.HasFilament)
            return new RunoutDecision { Action = "no_action", Reason = $"Source tray {sourceSlot} still reports filament; this pause is not a runout." };
        var material = (sourceMaterial ?? "").Trim();
        var color = (sourceColor ?? "").Trim();
        if (material.Length == 0 || color.Length == 0)
            return new RunoutDecision { Action = "hold", Reason = "Filament ran out mid-print, but the job's material or colour is not recorded, so no replacement spool can be matched. Load a spool and resume by hand." };
        RunoutTray? best = null;
        foreach (var tray in slots)
        {
            if (string.Equals(tray.Slot, sourceSlot, StringComparison.OrdinalIgnoreCase)) continue;
            if (!tray.HasFilament) continue;
            if (!Safety.MaterialsMatch(tray.Material, material)) continue;
            if (!AutoRemap.ColorsMatchForRemap(color, tray.Color)) continue;
            // Prefer another AMS unit (the V2 brief: switch
            // to another unit); a same-unit tray still counts
            // when no other-unit tray matches.
            if (best is null || (tray.AmsId != source.AmsId && best.AmsId == source.AmsId))
                best = tray;
        }
        if (best is null)
            return new RunoutDecision
            {
                Action = "hold",
                Reason = $"Filament ran out mid-print on tray {sourceSlot} ({material} {color}) and no other tray holds the same material and colour — the print is paused. Load a matching spool and resume by hand.",
            };
        var unitNote = best.AmsId != source.AmsId ? $" on AMS unit {best.AmsId + 1}" : "";
        return new RunoutDecision
        {
            Action = "resume",
            ToSlot = best.Slot,
            ToLabel = $"tray {best.Slot}{unitNote} ({best.Material} {best.Color})",
            Reason = $"Filament ran out on tray {sourceSlot} ({material} {color}); resuming on {best.Material} {best.Color} from tray {best.Slot}{unitNote} — same material and colour.",
        };
    }

    /// <summary>Normalizes a live AMS slot list into
    /// RunoutTray records. A slot counts as holding
    /// filament only when it names a material (an empty
    /// material is an empty tray — the AMS safety path's
    /// own rule). Stale slots (U1 duplicate-claim) never
    /// count: their material was cleared to "" already,
    /// so they fail the HasFilament test by construction.</summary>
    public static IReadOnlyList<RunoutTray> FromLiveSlots(IReadOnlyList<AmsSlot> slots) =>
        slots.Select(s => new RunoutTray
        {
            Slot = s.Slot ?? "",
            AmsId = s.AmsId,
            Material = s.Material ?? "",
            Color = s.Color ?? "",
            HasFilament = !string.IsNullOrWhiteSpace(s.Material),
        }).ToList();
}
