// C3D Print Bridge — slice quantity helpers (2026.1123.1763-slice-quantity).
//
// The dashboard half (0256) sends the order quantity on the slice job
// ("quantity", CONTRACT.md §E.1); this file is the bridge half: it
// arranges that many copies on the plate and VERIFIES the sliced
// output actually carries them before the slice is reported done.
// Quantity is never faked: a sliced plate that carries fewer copies
// than requested fails honestly instead of being reported as done.
//
// MECHANISM — verified on the real OrcaSlicer 2.5.1 binary on this VM
// (Nov 24, 2026; the exact version installed on 3d1PC):
//  - The slicers' own --repetitions flag does NOT work on the farm's
//    library files: it exits -2 (CLI_INVALID_PARAMS) on a bare STL or
//    a bare 3MF (no plate metadata), because the plate index is
//    validated against the plate count in the file. It only works on
//    a plate-carrying 3MF (a sliced .gcode.3mf). A two-step slice
//    (plain, then --repetitions on the plate) was proven to work but
//    doubles every multi-copy slice; it is NOT used.
//  - The mechanism used instead is the slicers' --load-assemble-list:
//    one STL file, `count: N`, `need_arrange: true`, NO
//    assemble_index. Proven on OrcaSlicer 2.5.1: count 2 on a 20 mm
//    cube STL slices 2 separate arranged objects (statistics,
//    plate model, plate bbox and G-code markers all agree: 2).
//    The assemble_index TRAP (proven the same night): giving the
//    single object an assemble_index merges the copies into one
//    composed model and only ONE copy prints — silently. The list
//    this code writes never carries assemble_index.
//  - A 3MF library file is converted to STL first with
//    the bridge's 3mf-to-stl.py (MULTI-COPY SLICE
//    2026.1204.1796: the converter parses the 3MF XML
//    directly — the old trimesh scene merge double-applied
//    nested component transforms and produced ghost copies
//    — and --item-object-id extracts ONE plate instance, so
//    the assemble list arranges N copies of one instance,
//    never N copies of a whole multi-instance plate). When
//    the chosen plate already carries exactly the requested
//    instances, the 3MF slices directly as-is instead
//    (SlicePlateAsIs). A multi-plate 3MF is no longer
//    refused for quantity > 1: as-is slices one plate, and
//    extraction takes one item from the chosen plate.
//  - --load-assemble-list takes STL paths only (proven: a 3MF path
//    is rejected with -2 on OrcaSlicer 2.5.1), so the conversion
//    above is what makes 3MF library files work on this path.
//  - Quantity 1 never touches this file's mechanism: no assemble
//    list, no conversion for Bambu/Orca, no count check. The
//    single-copy path is byte-for-byte the 1762 invocation.
//
// VERIFICATION — the sliced output's ACTUALLY-SLICED instance count
// (not the model's object count: a model whose objects do not fit
// the plate keeps them in the project file while slicing only the
// ones that fit — proven on the 39-letter file, which slices 2):
//  - OrcaSlicer: plate_N.statistics.json, top-level "objects" array
//    (one entry per sliced instance; --export-statistics is already
//    passed for orcaslicer). Proven shape on a real P2S PETG
//    statistics file from the workspace.
//  - Bambu Studio: Metadata/plate_N.json in the exported plate,
//    "bbox_objects" array (one entry per sliced object on that
//    plate; the same PlateBBoxData writer Orca uses — proven on
//    Orca exports, Bambu deploy-time check still owed).
//  - Snapmaker Orca: no statistics export, so the sliced G-code's
//    own Orca-style object markers are counted: distinct (id, copy)
//    pairs in `; printing object <name> id:<id> copy <n>` lines.
//    Proven on OrcaSlicer output; Snapmaker Orca 2.4.1 emitting the
//    same markers is a deploy-time check (it is Orca-based; Bambu
//    Studio uses a different marker format and is NOT counted here).
//  - A count below the requested quantity (the slicer's arrange
//    loop silently backs off to what fits — proven on two giant
//    letters, which stayed at 1 copy each under --repetitions 2)
//    fails the slice honestly with both numbers in the reason.
//    A count that cannot be read at all fails honestly too — never
//    "assume it worked".

using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace C3DBridge;

internal static class SliceQuantity
{
    /// <summary>Normalize a slice-job quantity: 1 is the floor. A
    /// missing, zero or negative quantity reads as 1 (legacy jobs
    /// carry no quantity field at all).</summary>
    internal static int NormalizeQuantity(int quantity) => Math.Max(1, quantity);

    /// <summary>Plate-as-is decision (2026.1204.1796): a
    /// quantity-N 3MF job whose chosen plate already carries
    /// exactly N instances slices the 3MF directly — no
    /// conversion to STL, no assemble list, ArrangeCopies 1.
    /// The concrete case: a 2-instance collar plate asked for
    /// quantity 2. Quantity 1 never takes this path (it keeps
    /// today's behavior exactly), and a plate whose instance
    /// count differs from the quantity does not either — that
    /// case extracts one instance and arranges N copies of
    /// it instead. A plate instance count of 0 or below never
    /// slices as-is (the inspection already failed the job).</summary>
    internal static bool SlicePlateAsIs(int quantity, int plateInstanceCount)
    {
        var q = NormalizeQuantity(quantity);
        return q > 1 && plateInstanceCount == q;
    }

    /// <summary>True when a quantity needs one specific plate: the
    /// assemble-list path defines a single plate, so a job that
    /// slices all plates (plate 0) cannot carry a quantity.</summary>
    internal static bool RequiresSpecificPlate(int quantity, int plate)
        => NormalizeQuantity(quantity) > 1 && plate <= 0;

    /// <summary>Build the --load-assemble-list JSON for one STL file
    /// sliced N times on one plate. `filaments: [1]` is the job's
    /// single filament preset (position 1, 1-based — the bridge
    /// loads exactly one filament per slice job). `filamentIndex`
    /// is that 1-based position: the U1 tool assignment
    /// (2026.1125.1765) passes targetTool + 1, so the copies
    /// land on the requested toolhead — the assemble list is
    /// the quantity path's tool assignment, because
    /// --load-filament-ids is incompatible with
    /// --load-assemble-list (the two together exit -2, proven
    /// on real slices Nov 25, 2026). NO assemble_index: a
    /// single object given one is merged into one composed model
    /// and only ONE copy prints (proven on OrcaSlicer 2.5.1).
    /// need_arrange lets the slicer place the copies; the count
    /// check after slicing is what proves they all fit.</summary>
    internal static string BuildAssembleList(string stlPath, int quantity, int plate, int filamentIndex = 1)
    {
        var doc = new
        {
            plates = new[]
            {
                new
                {
                    plate_index = plate,
                    plate_name = $"plate_{plate}",
                    need_arrange = true,
                    objects = new[]
                    {
                        new
                        {
                            path = stlPath,
                            count = NormalizeQuantity(quantity),
                            filaments = new[] { Math.Clamp(filamentIndex, 1, 4) },
                        },
                    },
                },
            },
        };
        return JsonSerializer.Serialize(doc);
    }

    /// <summary>Count the plates in a 3MF file: the larger of (a)
    /// the Metadata/plate_&lt;N&gt;.json sidecars (one per plate in a
    /// project/sliced 3MF) and (b) the &lt;plate&gt; blocks in
    /// Metadata/model_settings.config (the plate structure of a
    /// project 3MF). A bare model 3MF carries neither and counts
    /// as 1 plate. A sliced plate's Metadata/plate_N.statistics.json
    /// is NOT a plate (the sidecar pattern is plate_&lt;digits&gt;.json
    /// exactly). Returns (count, error): count -1 when the file
    /// cannot be read at all.</summary>
    internal static (int Count, string? Error) CountThreeMfPlates(string threeMfPath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(threeMfPath);
            var sidecars = 0;
            foreach (var entry in zip.Entries)
            {
                if (Regex.IsMatch(entry.FullName, @"^Metadata/plate_\d+\.json$", RegexOptions.IgnoreCase))
                    sidecars++;
            }
            var blocks = 0;
            var settings = zip.GetEntry("Metadata/model_settings.config");
            if (settings is not null)
            {
                using var stream = settings.Open();
                var doc = XDocument.Load(stream);
                foreach (var el in doc.Descendants())
                    if (el.Name.LocalName == "plate")
                        blocks++;
            }
            return (Math.Max(1, Math.Max(sidecars, blocks)), null);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    /// <summary>Count the object instances in an OrcaSlicer
    /// statistics file (plate_N.statistics.json): the length of the
    /// top-level "objects" array — one entry per object instance
    /// actually sliced on that plate. Returns (count, error);
    /// count -1 when the file cannot be read or carries no
    /// "objects" array.</summary>
    internal static (int Count, string? Error) CountStatisticsObjects(string statsJsonPath)
    {
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(statsJsonPath));
            if (!doc.RootElement.TryGetProperty("objects", out var objects)
                || objects.ValueKind != JsonValueKind.Array)
                return (-1, "the statistics file carries no \"objects\" array.");
            return (objects.GetArrayLength(), null);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    /// <summary>Count the objects actually sliced on one plate of a
    /// Bambu/Orca exported plate (.gcode.3mf): the length of the
    /// "bbox_objects" array in Metadata/plate_N.json — one entry
    /// per sliced object on that plate. This is the sliced count,
    /// not the model count: objects that did not fit the plate are
    /// absent here even though they stay in the project model.
    /// Returns (count, error); count -1 when the plate cannot be
    /// read or carries no bbox_objects array.</summary>
    internal static (int Count, string? Error) CountPlateBBoxObjects(string plate3mfPath, int plate)
    {
        try
        {
            using var zip = ZipFile.OpenRead(plate3mfPath);
            var entry = zip.GetEntry($"Metadata/plate_{plate}.json");
            if (entry is null)
                return (-1, $"the plate carries no Metadata/plate_{plate}.json entry.");
            using var stream = entry.Open();
            using var doc = JsonDocument.Parse(stream);
            if (!doc.RootElement.TryGetProperty("bbox_objects", out var objects)
                || objects.ValueKind != JsonValueKind.Array)
                return (-1, $"Metadata/plate_{plate}.json carries no \"bbox_objects\" array.");
            return (objects.GetArrayLength(), null);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    private static readonly Regex OrcaObjectMarker =
        new(@";\s*printing\s+object\s+[^:]*?id\s*:\s*(\d+)\s+copy\s+(\d+)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Count the object instances in a sliced G-code file
    /// from its Orca-style object markers: distinct (id, copy)
    /// pairs in `; printing object &lt;name&gt; id:&lt;id&gt; copy &lt;n&gt;`
    /// lines (one marker per instance per layer; the distinct
    /// pairs are the instances that actually printed). Bambu
    /// Studio writes a different marker format
    /// (`; start printing object, unique label id: N`) and is NOT
    /// counted here — this is the Snapmaker Orca check only.
    /// Returns (count, error): count 0 when the file carries no
    /// markers at all (unverifiable — the caller fails honestly);
    /// count -1 when the file cannot be read.</summary>
    internal static (int Count, string? Error) CountGcodeObjectMarkers(string gcodePath)
    {
        try
        {
            var seen = new HashSet<(string Id, string Copy)>();
            using var reader = new StreamReader(gcodePath);
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                var m = OrcaObjectMarker.Match(line);
                if (m.Success)
                    seen.Add((m.Groups[1].Value, m.Groups[2].Value));
            }
            return (seen.Count, null);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }

    /// <summary>Copy-count verdict: null when the sliced output
    /// carries exactly the expected instances, else the honest
    /// failure reason (both numbers, and where the count came
    /// from). `actual` -1 means the count could not be read at
    /// all; 0 means the source carried nothing countable. Either
    /// way the slice is not reported as done.</summary>
    internal static string? CopyCountMismatch(int actual, int expected, int quantity, string sourceDescription)
    {
        if (actual < 0)
            return $"could not count the object instances in the sliced output ({sourceDescription}); the slice is not verified, so nothing is reported as done.";
        if (actual == expected)
            return null;
        return $"sliced plate carries {actual} object instances, expected {expected} (quantity {quantity}); the copies do not all fit the plate, or the slicer reduced the count — this slice must not be reported as a {quantity}-copy slice. Count source: {sourceDescription}.";
    }
}
