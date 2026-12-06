// C3D Print Bridge — multi-filament slice preset resolution
// (2026.1203.1788-two-filament-slice).
//
// A Bambu / Orca 3MF that declares more than one filament on
// the plate needs one loaded filament preset per filament —
// the CLI crashes with 0xC0000005 (access violation) when it
// needs a second filament's properties and only one preset
// was loaded (Book of Mormon v3, Dec 3, 2026: white PETG
// case on extruder 1, black PETG relief on extruder 2, and
// the slice flow loaded exactly one PETG preset). The 3MF's
// own filament map assigns objects to the loaded slots, so
// no --load-filament-ids forcing is sent — the presets are
// loaded in slot order and the map does the rest.
//
// Pure static, fully harness-testable. Never throws: every
// failure comes back as an Error string. No preset is ever
// guessed: a slot whose material cannot be matched to a real
// preset file fails honestly instead of slicing with the
// wrong filament's temperatures.

using System.Text.Json.Nodes;

namespace C3DBridge;

public static class SliceFilamentResolver
{
    /// <summary>Resolve the filament preset list for a Bambu /
    /// Orca 3MF slice. declaredMaterials is the material
    /// family per filament slot in use, in slot order (slot 1
    /// first), from the 3MF inspection — "" when a slot's
    /// material is not recorded. Slot 1 always takes the
    /// job's preset (the dashboard's authority). A later slot
    /// whose family matches the job preset's family repeats
    /// the job preset (the common multi-colour case: same
    /// material, different colours — the colour never
    /// changes the slice properties). A later slot with a
    /// different family takes a preset from the presets
    /// folder matching that family's filament_type, preferring
    /// the same printer's preset. One slot or fewer reads
    /// exactly as before: the single job preset. Returns
    /// (null, Error) when a slot cannot be matched — never a
    /// guessed preset.</summary>
    public static (IReadOnlyList<string>? PresetPaths, string? Error) ResolvePresets(
        string jobPresetPath,
        string printerPresetPath,
        string? presetsDir,
        IReadOnlyList<string> declaredMaterials)
    {
        if (declaredMaterials is null || declaredMaterials.Count <= 1)
            return (new[] { jobPresetPath }, null);
        // A slot with no recorded material cannot be matched
        // to a preset — refuse rather than guess.
        var families = new List<string>();
        for (var i = 0; i < declaredMaterials.Count; i++)
        {
            var family = FilamentMapper.MaterialFamily(declaredMaterials[i]);
            if (string.IsNullOrWhiteSpace(family))
                return (null, $"Filament {i + 1} on this plate has no recorded material, so the bridge cannot choose a preset for it.");
            families.Add(family);
        }
        var jobFamily = JobPresetFamily(jobPresetPath, presetsDir);
        var resolved = new List<string> { jobPresetPath };
        for (var i = 1; i < families.Count; i++)
        {
            var family = families[i];
            if (!string.IsNullOrEmpty(jobFamily)
                && string.Equals(family, jobFamily, StringComparison.OrdinalIgnoreCase))
            {
                resolved.Add(jobPresetPath);
                continue;
            }
            var found = FindPresetForMaterial(presetsDir, printerPresetPath, family);
            if (found is null)
                return (null, $"No '{family}' filament preset was found in the slicer presets folder for this printer, so filament {i + 1} ({declaredMaterials[i]}) cannot be sliced. Add a {family} preset for this printer and retry.");
            resolved.Add(found);
        }
        return (resolved, null);
    }

    /// <summary>Fill in unrecorded slot materials from the
    /// job preset's family (2026.1203.1790, Alphabet Stamps,
    /// MakerWorld 2019436). Many MakerWorld profiles record
    /// NO filament material at all — no filament_type, no
    /// basematerials, empty filament colours/ids — the file
    /// relies on the user to assign it. The dashboard
    /// already chose the material for this job (its preset),
    /// so an unrecorded slot takes the job preset's material
    /// family: the dashboard's explicit choice, NOT a guess.
    /// Recorded materials are kept verbatim; only blank
    /// slots are filled. Returns (materials, true) with the
    /// filled list, or (null, false) when a slot is
    /// unrecorded AND the job preset carries no usable
    /// family either — that refusal is unchanged: the
    /// material genuinely cannot be determined from either
    /// the 3MF or the job.</summary>
    public static (IReadOnlyList<string>? Materials, bool AllKnown) FillUnrecordedMaterials(
        IReadOnlyList<string> declaredMaterials, string? jobPresetFamily)
    {
        var materials = new List<string>();
        foreach (var declared in declaredMaterials)
        {
            if (!string.IsNullOrWhiteSpace(declared))
            {
                materials.Add(declared);
                continue;
            }
            if (string.IsNullOrWhiteSpace(jobPresetFamily))
                return (null, false);
            materials.Add(jobPresetFamily);
        }
        return (materials, true);
    }

    /// <summary>The effective support material for a slice
    /// (2026.1206.1803, Marlena Dec 6 10:11/10:13): the
    /// material supports print with, and its source. The
    /// precedence is the rule, in order: (1) an EXPLICIT
    /// dashboard choice (support_explicit true) wins — the
    /// user deliberately selected it; a blank explicit
    /// material is malformed and fails here, never guessed.
    /// (2) The FILE's own support definition — the material
    /// at the file's support_filament index in the
    /// inspection's filament list — wins over the model
    /// type: a file-defined different support type is NEVER
    /// flattened back to the model type. An out-of-range
    /// index, or a blank material at that index, means the
    /// file defines no support type (falls through).
    /// (3) Otherwise supports use the MODEL type (the job
    /// preset's family). Nothing is ever invented: the
    /// caller passes the model family in, and an empty
    /// model family with no file/explicit definition returns
    /// "" with no error (the caller then slices supports
    /// with the job preset as before). Pure static,
    /// harness-testable. The colour is NOT resolved here:
    /// colour never changes a slice preset, so
    /// support_color is a dispatch-time concern (which tray
    /// holds the support colour), carried on the slice job
    /// for the record.</summary>
    public static (string Material, string Source, string? Error) EffectiveSupportMaterial(
        string? explicitMaterial, bool explicitChoice,
        int? fileSupportFilament, IReadOnlyList<string>? fileFilamentTypes,
        string? modelFamily)
    {
        if (explicitChoice)
        {
            if (string.IsNullOrWhiteSpace(explicitMaterial))
                return ("", "explicit", "Support material was explicitly chosen but no support material was sent; refusing rather than guessing one.");
            return (explicitMaterial.Trim(), "explicit", null);
        }
        if (fileSupportFilament is int idx && fileFilamentTypes is not null &&
            idx >= 0 && idx < fileFilamentTypes.Count &&
            !string.IsNullOrWhiteSpace(fileFilamentTypes[idx]))
            return (fileFilamentTypes[idx].Trim(), "file", null);
        return (modelFamily?.Trim() ?? "", "model", null);
    }

    /// <summary>The job preset's material family, from its
    /// flattened filament_type (a string, or the first entry
    /// of an array). "" when the preset carries no usable
    /// filament_type — the caller then resolves later slots
    /// from the presets folder instead of repeating.</summary>
    public static string JobPresetFamily(string jobPresetPath, string? presetsDir)
    {
        try
        {
            var flat = SlicerProfiles.FlattenPreset(jobPresetPath, presetsDir);
            return MaterialFamilyFromNode(flat["filament_type"]);
        }
        catch
        {
            return "";
        }
    }

    /// <summary>Material family from a preset's filament_type
    /// node: a plain string, or the first non-blank entry of
    /// an array. "" when the node carries no usable value.</summary>
    public static string MaterialFamilyFromNode(JsonNode? node)
    {
        if (node is null)
            return "";
        if (node is JsonValue v
            && v.TryGetValue<string>(out var s)
            && !string.IsNullOrWhiteSpace(s))
            return FilamentMapper.MaterialFamily(s);
        if (node is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is JsonValue iv
                    && iv.TryGetValue<string>(out var s2)
                    && !string.IsNullOrWhiteSpace(s2))
                    return FilamentMapper.MaterialFamily(s2);
            }
        }
        return "";
    }

    /// <summary>Find a filament preset in the presets folder
    /// whose flattened filament_type matches the family.
    /// Prefer a preset for the same printer (its file name
    /// contains the printer-model token from the printer
    /// preset name, e.g. "p2s" from "p2s-printer.json");
    /// otherwise take the match only when exactly one preset
    /// in the folder carries that family. Null when no preset
    /// matches, or when several match and none is the same
    /// printer's — an ambiguous choice is never guessed.</summary>
    public static string? FindPresetForMaterial(string? presetsDir, string printerPresetPath, string family)
    {
        if (string.IsNullOrWhiteSpace(presetsDir) || string.IsNullOrWhiteSpace(family))
            return null;
        List<string> files;
        try
        {
            if (!Directory.Exists(presetsDir))
                return null;
            files = Directory.EnumerateFiles(presetsDir, "*.json", SearchOption.TopDirectoryOnly).ToList();
        }
        catch
        {
            return null;
        }
        var matches = new List<string>();
        foreach (var file in files)
        {
            try
            {
                var flat = SlicerProfiles.FlattenPreset(file, presetsDir);
                var fam = MaterialFamilyFromNode(flat["filament_type"]);
                if (string.Equals(fam, family, StringComparison.OrdinalIgnoreCase))
                    matches.Add(file);
            }
            catch
            {
                // One bad preset never fails the lookup.
            }
        }
        if (matches.Count == 0)
            return null;
        var token = PrinterModelToken(printerPresetPath);
        if (!string.IsNullOrEmpty(token))
        {
            var samePrinter = matches
                .Where(f => Path.GetFileName(f).Contains(token, StringComparison.OrdinalIgnoreCase))
                .OrderBy(f => Path.GetFileName(f), StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (samePrinter.Count > 0)
                return samePrinter[0];
        }
        if (matches.Count == 1)
            return matches[0];
        return null;
    }

    /// <summary>Printer-model token from a printer preset
    /// file name: "p2s-printer.json" -> "p2s",
    /// "x2d-printer.json" -> "x2d", "u1-printer.json" ->
    /// "u1". A name without the "-printer.json" suffix
    /// keeps its stem.</summary>
    public static string PrinterModelToken(string printerPresetPath)
    {
        var name = Path.GetFileName(printerPresetPath ?? "");
        if (name.EndsWith("-printer.json", StringComparison.OrdinalIgnoreCase))
            return name[..^"-printer.json".Length];
        if (name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            return name[..^".json".Length];
        return name;
    }

    /// <summary>Refusal reason when a multi-filament plate
    /// cannot be arranged at a quantity above 1: the arrange
    /// path converts the 3MF to a single merged STL, which
    /// silently drops every filament but the first. Null
    /// when the quantity / filament count needs no refusal.</summary>
    public static string? QuantityRefusalReason(int extruderCount, int quantity)
    {
        if (quantity > 1 && extruderCount > 1)
            return $"This plate uses {extruderCount} filaments, but a quantity above 1 merges the model to a single material, so the other filament(s) would be lost. Slice one copy at a time.";
        return null;
    }
}
