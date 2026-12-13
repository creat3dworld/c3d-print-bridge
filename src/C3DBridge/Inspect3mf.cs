// C3D Print Bridge — 3MF inspection before slicing
// (2026.1128.1774-bridge-slice-service).
//
// Our own code, written from the behavior described in
// ~/workspace/allmyprinters-research/code-analysis-2026-11-29.md
// §2.5 — NOT copied from the AllMyPrinters slicer (AGPL-3.0)
// or any other source. What it does: open a 3MF zip and read
// only what slicing needs — the chosen plate's objects and
// extruders, painted supports/colors, off-plate objects —
// so a bad file fails validation with a reason instead of
// queuing blind.
//
// HARD RULES:
//  - Size guard: a config entry whose declared size is over
//    8 MB is never read (the zip's stated size is
//    attacker-controlled and the read loads it into memory).
//  - Painted flags are found by STREAMING the .model XML in
//    1 MB chunks — never loading a 100 MB XML into memory.
//  - Only the chosen plate is counted. A project whose
//    plate 1 is PLA and plate 2 is PETG is single-color per
//    plate; counting the whole project would wrongly call
//    it multi-color.
//  - A bare model 3MF (no project configs, like most
//    downloaded models) is NOT a failure: it inspects as
//    one plate, extruder 1. Only "not a zip" and "no objects
//    on the chosen plate" fail. A malformed config falls
//    back to the bare-model read with a note, never a
//    refusal — the slicer is tolerant of the same files.
//  - Never throws. Every failure comes back as Error.

using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;

namespace C3DBridge;

public static class Inspect3mf
{
    /// <summary>Max bytes read from any one config entry.</summary>
    public const long MaxConfigBytes = 8L * 1024 * 1024;

    public sealed record Inspection(
        int PlateCount,
        int SelectedPlate,
        bool IsBareModel,
        string PrinterModel,
        bool? SupportsEnabled,
        // SUPPORTS (2026.1206.1803, Marlena Dec 6 10:13):
        // the file's own support definition, read from
        // Metadata/project_settings.config (same settings
        // dict as the filament lists): support_filament is
        // the 0-based filament index supports print with,
        // support_interface_filament the interface index,
        // filament_is_support the per-filament flags
        // ("1" = that filament IS a support filament).
        // Null / empty when the file defines none — never
        // guessed. The slice poller honors a file-defined
        // support type (it is the only automatic path to a
        // different support type); an explicit dashboard
        // choice overrides it; otherwise supports use the
        // model type.
        int? SupportFilament,
        int? SupportInterfaceFilament,
        IReadOnlyList<string> FilamentIsSupport,
        IReadOnlyList<string> FilamentTypes,
        IReadOnlyList<string> FilamentColours,
        IReadOnlyList<int> ExtrudersOnPlate,
        IReadOnlyList<int> AllPlateExtruders,
        IReadOnlyList<string> ObjectsOnPlate,
        IReadOnlyList<string> OffPlateObjects,
        bool PaintedSupports,
        bool PaintedColors,
        bool LayerToolchanges,
        int SkippedObjects,
        string ConfigParseNote,
        // MULTI-COPY SLICE (2026.1204.1796): the chosen
        // plate's instance count — every build item on the
        // plate, duplicates included (ObjectsOnPlate is
        // distinct NAMES and cannot count two same-named
        // items) — and the first plate item's model object
        // id, for single-instance STL extraction. The id is
        // "" when the plate's ids are not model object ids
        // (the Metadata/plate_N.json bbox fallback, whose
        // ids name bounding boxes, not objects).
        int PlateInstanceCount,
        string FirstPlateItemObjectId,
        // BRIDGE-ERRORS PERMANENT FIXES (2026.1210.2240, B3):
        // the selected plate's placed bounds in the plate's own
        // frame (mm), or null when they could not be determined
        // (then the pre-check is fail-open and the slicer stays
        // the arbiter). From Metadata/plate_N.json when present
        // (already plate-frame), else from 3dmodel.model
        // vertices + build-item transforms with the plate-grid
        // offset applied (same rule as bridge-tools/3mf-to-stl.py).
        (double MinX, double MaxX, double MinY, double MaxY)? PlacedBounds = null);

    /// <summary>Inspect a 3MF file. Plate is 1-based; plate
    /// 0 (slice all) inspects plate 1, the plate the poller
    /// reports. Returns (Ok, Record, Error).</summary>
    public static (bool Ok, Inspection? Record, string? Error) Inspect(string path, int plate = 1)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return (false, null, "3MF file does not exist.");
        ZipArchive zip;
        try
        {
            zip = ZipFile.OpenRead(path);
        }
        catch (Exception ex)
        {
            return (false, null, $"File is not a 3MF/ZIP archive ({ex.Message}).");
        }
        using (zip)
        {
            try
            {
                return InspectZip(zip, plate);
            }
            catch (Exception ex)
            {
                return (false, null, $"3MF inspection failed ({ex.Message}).");
            }
        }
    }

    private static (bool Ok, Inspection? Record, string? Error) InspectZip(ZipArchive zip, int plate)
    {
        var modelSettings = FindEntry(zip, "Metadata/model_settings.config");
        var projectSettings = FindEntry(zip, "Metadata/project_settings.config");
        var modelEntries = zip.Entries
            .Where(e => e.FullName.EndsWith(".model", StringComparison.OrdinalIgnoreCase))
            .ToList();

        string? modelSettingsText = null;
        string? projectSettingsText = null;
        var note = "";
        if (modelSettings is not null)
        {
            if (modelSettings.Length > MaxConfigBytes)
                note = "model_settings.config over the 8 MB read cap; treated as absent.";
            else
                modelSettingsText = ReadEntryText(modelSettings);
        }
        if (projectSettings is not null)
        {
            if (projectSettings.Length > MaxConfigBytes)
                note = AppendNote(note, "project_settings.config over the 8 MB read cap; treated as absent.");
            else
                projectSettingsText = ReadEntryText(projectSettings);
        }

        // Project settings: any element carrying key+value
        // attributes (covers <setting> and <metadata>
        // spellings). Keys are case-insensitive.
        var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var text in new[] { projectSettingsText, modelSettingsText })
        {
            if (text is null) continue;
            try
            {
                var doc = XDocument.Parse(text);
                foreach (var el in doc.Descendants())
                {
                    var key = el.Attribute("key")?.Value;
                    var value = el.Attribute("value")?.Value;
                    if (!string.IsNullOrWhiteSpace(key) && value is not null)
                        settings.TryAdd(key.Trim(), value.Trim());
                }
            }
            catch
            {
                // Malformed config XML: fall through to the
                // bare-model read below, with a note.
                note = AppendNote(note, "project config XML did not parse; treated as a bare model.");
            }
        }

        var printerModel = settings.TryGetValue("printer_model", out var pm) ? pm
            : settings.TryGetValue("printer_model_id", out var pmi) ? pmi : "";
        bool? supports = null;
        // Bambu/Orca configs write booleans as 1/0 as often
        // as true/false — "1" must read as enabled, or every
        // Bambu file reports supports as unknown. (The
        // alphabet file carries enable_support=1.)
        static bool? ParseConfigBool(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            var v = value.Trim();
            if (bool.TryParse(v, out var b)) return b;
            if (v == "1") return true;
            if (v == "0") return false;
            return null;
        }
        if (settings.TryGetValue("support_enable", out var se)) supports = ParseConfigBool(se);
        if (supports is null && settings.TryGetValue("enable_support", out var es)) supports = ParseConfigBool(es);
        // SUPPORTS (2026.1206.1803): the file's support
        // filament indices + per-filament support flags.
        // An unparsable index reads as no definition (the
        // caller falls back to the model type, never a
        // guessed index).
        int? supportFilament = null;
        if (settings.TryGetValue("support_filament", out var sf) &&
            int.TryParse(sf.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sfi))
            supportFilament = sfi;
        int? supportInterfaceFilament = null;
        if (settings.TryGetValue("support_interface_filament", out var sif) &&
            int.TryParse(sif.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var sifi))
            supportInterfaceFilament = sifi;
        var filamentIsSupport = SplitList(settings.TryGetValue("filament_is_support", out var fis) ? fis : "");
        var filamentTypes = SplitList(settings.TryGetValue("filament_type", out var ft) ? ft : "");
        var filamentColours = SplitList(settings.TryGetValue("filament_colour", out var fc) ? fc : "");

        // Model resources: object ids + names (streamed,
        // never loaded whole) for the off-plate check, and
        // the painted flags from a chunked text scan.
        // TWO-FILAMENT SLICE (2026.1203.1788): the declared
        // base materials (<basematerials> in the root
        // 3dmodel.model) are collected on the same pass —
        // a 3MF whose configs carry no filament_type /
        // filament_colour still declares its filaments
        // there (name = material + colour, displaycolor =
        // hex). First entry with bases wins.
        var resourceObjects = new List<(string Id, string Name)>();
        var baseMaterials = new List<(string Name, string Color)>();
        var paintedSupports = false;
        var paintedColors = false;
        var layerToolchanges = false;
        foreach (var entry in modelEntries)
        {
            try
            {
                using var stream = entry.Open();
                ScanPaintedFlags(stream, ref paintedSupports, ref paintedColors, ref layerToolchanges);
            }
            catch
            {
                // An unreadable mesh entry does not fail the
                // inspection; the slicer is the arbiter.
            }
            try
            {
                using var stream = entry.Open();
                ReadResourceObjects(stream, resourceObjects, baseMaterials);
            }
            catch
            {
                // Same tolerance as above.
            }
        }

        // TWO-FILAMENT SLICE (2026.1203.1788): fill the
        // filament type / colour lists from <basematerials>
        // when the configs gave nothing — the config list,
        // when present, stays authoritative and is never
        // overwritten by the bases.
        if (filamentTypes.Count == 0 && baseMaterials.Count > 0)
            filamentTypes = baseMaterials
                .Select(b => FilamentMapper.MaterialFamily(b.Name))
                .Where(m => m.Length > 0)
                .ToList();
        if (filamentColours.Count == 0 && baseMaterials.Count > 0)
            filamentColours = baseMaterials.Select(b => b.Color).ToList();

        // MULTI-COPY SLICE (2026.1204.1796): the root
        // 3dmodel.model's <build> item object ids, in order
        // — the printable instances of a bare model. A bare
        // model with components would otherwise count every
        // resource object (assemblies + their parts) as a
        // plate instance.
        var buildItemIds = new List<string>();
        var rootModel = FindEntry(zip, "3D/3dmodel.model");
        if (rootModel is not null)
        {
            try
            {
                using var stream = rootModel.Open();
                ReadBuildItems(stream, buildItemIds);
            }
            catch
            {
                // An unreadable root model leaves the list
                // empty; the bare-model path falls back to
                // resource objects, as before.
            }
        }

        // Plates from model_settings.config. Absent config =
        // a bare model: one plate, every resource object on
        // it, extruder 1.
        var plates = new List<List<(string Id, string Name, int Extruder)>>();
        var skipped = 0;
        if (modelSettingsText is not null)
        {
            try
            {
                var doc = XDocument.Parse(modelSettingsText);
                // Root-level <object> elements carry each
                // object's name and extruder (the real Bambu
                // format); the plate lists them by object_id
                // in <model_instance> elements.
                var rootObjects = new Dictionary<string, XElement>(StringComparer.Ordinal);
                if (doc.Root is not null)
                {
                    foreach (var objEl in doc.Root.Elements("object"))
                    {
                        var oid = objEl.Attribute("id")?.Value ?? "";
                        if (oid.Length > 0 && !rootObjects.ContainsKey(oid))
                            rootObjects[oid] = objEl;
                    }
                }
                foreach (var plateEl in doc.Descendants("plate"))
                {
                    var objects = new List<(string Id, string Name, int Extruder)>();
                    foreach (var objEl in plateEl.Descendants("object"))
                    {
                        var id = objEl.Attribute("identify_id")?.Value
                            ?? objEl.Attribute("id")?.Value ?? "";
                        var name = objEl.Attribute("name")?.Value
                            ?? MetadataValue(objEl, "name") ?? id;
                        var extruder = ObjectExtruder(objEl);
                        objects.Add((id, name, extruder));
                        if (HasSkipMetadata(objEl))
                            skipped++;
                    }
                    // Real Bambu format (Book of Mormon v3,
                    // Dec 3, 2026): the plate lists
                    // <model_instance> elements carrying
                    // object_id (+ identify_id); the object's
                    // name and extruder live on the
                    // root-level <object> of that id. Without
                    // this the plate reads empty and the whole
                    // inspection fails "plate carries no
                    // objects", even though the plate is fully
                    // described. Only used when the older
                    // <object>-under-<plate> form gave nothing.
                    if (objects.Count == 0)
                    {
                        foreach (var instEl in plateEl.Descendants("model_instance"))
                        {
                            var objectId = MetadataValue(instEl, "object_id")
                                ?? instEl.Attribute("object_id")?.Value ?? "";
                            if (objectId.Length == 0) continue;
                            string name;
                            int extruder;
                            if (rootObjects.TryGetValue(objectId, out var rootEl))
                            {
                                name = MetadataValue(rootEl, "name")
                                    ?? rootEl.Attribute("name")?.Value ?? objectId;
                                extruder = ObjectExtruder(rootEl);
                            }
                            else
                            {
                                name = objectId;
                                extruder = 1;
                            }
                            objects.Add((objectId, name, extruder));
                            if (HasSkipMetadata(instEl)
                                || (rootObjects.TryGetValue(objectId, out var r2) && HasSkipMetadata(r2)))
                                skipped++;
                        }
                    }
                    plates.Add(objects);
                }
            }
            catch
            {
                note = AppendNote(note, "model_settings.config did not parse; treated as a bare model.");
                plates.Clear();
            }
        }

        // Real Orca/Bambu 3MFs do not always list plate objects
        // in model_settings.config — the two-plate fixture's
        // plates carry metadata only (plater_id, plate_name).
        // The membership then lives in Metadata/plate_N.json
        // under bbox_objects. Fill any empty plate from its
        // plate_N.json before deciding the plate is empty;
        // extruder defaults to 1 there (the config carries no
        // per-object extruder for these files).
        for (var i = 0; i < plates.Count; i++)
        {
            if (plates[i].Count > 0) continue;
            var plateJson = FindEntry(zip, $"Metadata/plate_{i + 1}.json");
            if (plateJson is null) continue;
            try
            {
                using var doc = JsonDocument.Parse(ReadEntryText(plateJson));
                if (doc.RootElement.TryGetProperty("bbox_objects", out var objs)
                    && objs.ValueKind == JsonValueKind.Array)
                {
                    foreach (var o in objs.EnumerateArray())
                    {
                        var id = o.TryGetProperty("id", out var idEl) ? idEl.ToString() : "";
                        var name = o.TryGetProperty("name", out var nameEl)
                            && nameEl.ValueKind == JsonValueKind.String
                            ? nameEl.GetString()! : id;
                        if (string.IsNullOrWhiteSpace(id)) continue;
                        plates[i].Add((id, name, 1));
                    }
                }
            }
            catch { /* a bad plate json leaves the plate empty */ }
        }

        var isBareModel = plates.Count == 0;
        var plateCount = isBareModel ? 1 : plates.Count;
        var selected = plate <= 0 ? 1 : plate;
        // Plate-index fix: requested/default plate empty or out of range
        // but another plate has objects -> select first non-empty plate
        // instead of empty-plate / -100 failure.
        if (!isBareModel && (selected > plateCount || plates[selected - 1].Count == 0))
        {
            var firstNonEmpty = plates.FindIndex(p => p.Count > 0);
            if (firstNonEmpty >= 0)
            {
                note = AppendNote(note, $"plate {selected} empty/missing; selected plate {firstNonEmpty + 1} (first plate with objects).");
                selected = firstNonEmpty + 1;
            }
            else if (selected > plateCount)
                return (false, null, $"3MF has {plateCount} plate(s); plate {selected} does not exist and no plate carries objects.");
        }

        List<(string Id, string Name, int Extruder)> onPlate;
        if (isBareModel)
        {
            // MULTI-COPY SLICE (2026.1204.1796): a bare
            // model's plate is its <build> items — the
            // printable instances — not every resource
            // object (an assembly's parts are resources
            // too). No build items found keeps the old
            // resource-object read, as before.
            if (buildItemIds.Count > 0)
            {
                var names = resourceObjects.ToDictionary(
                    o => o.Id, o => o.Name, StringComparer.Ordinal);
                onPlate = buildItemIds.Select(id => (
                    Id: id,
                    Name: names.TryGetValue(id, out var n) ? n : id,
                    Extruder: 1)).ToList();
            }
            else
            {
                onPlate = resourceObjects.Select(o => (o.Id, o.Name, 1)).ToList();
            }
        }
        else
        {
            onPlate = plates[selected - 1];
        }
        if (onPlate.Count == 0)
            return (false, null, $"3MF plate {selected} carries no objects.");

        // MULTI-COPY SLICE (2026.1204.1796): the plate's
        // instance count is every item on it, duplicates
        // included; the first item's object id is usable
        // for single-instance extraction only when it names
        // a model resource object. The plate_N.json bbox
        // fallback ids (e.g. 164/165) match no resource and
        // come back "" — the caller must fail honestly
        // rather than extract the wrong object.
        var plateInstanceCount = onPlate.Count;
        var firstPlateItemObjectId = "";
        var resourceIds = resourceObjects.Select(o => o.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var item in onPlate)
        {
            if (resourceIds.Contains(item.Id))
            {
                firstPlateItemObjectId = item.Id;
                break;
            }
        }

        var extruders = onPlate.Select(o => o.Extruder).Distinct().OrderBy(v => v).ToList();
        var objectNames = onPlate.Select(o => o.Name).Distinct().ToList();

        // TWO-FILAMENT SLICE (2026.1203.1788): the distinct
        // extruders across ALL plates — a plate-0 (slice
        // all) job needs presets for the union, not just
        // plate 1's. A bare model uses extruder 1 only.
        var allPlateExtruders = isBareModel
            ? new List<int> { 1 }
            : plates.SelectMany(p => p).Select(o => o.Extruder).Distinct().OrderBy(v => v).ToList();

        // Off-plate objects: resource objects assigned to no
        // plate. The match is identify_id <-> resource id;
        // when NO plate id matches any resource id the two
        // numberings do not align, and the list is skipped
        // rather than reported wrong.
        var offPlate = new List<string>();
        if (!isBareModel && resourceObjects.Count > 0)
        {
            var assigned = plates.SelectMany(p => p).Select(o => o.Id).ToHashSet(StringComparer.Ordinal);
            if (assigned.Any(id => resourceObjects.Any(r => r.Id == id)))
            {
                offPlate = resourceObjects
                    .Where(r => !assigned.Contains(r.Id))
                    .Select(r => r.Name)
                    .Distinct()
                    .ToList();
            }
            else
            {
                note = AppendNote(note, "plate object ids do not match the model resource ids; off-plate list skipped.");
            }
        }

        // Layer toolchanges: mmu_segmentation in the model,
        // or any toolchange marker in the configs.
        if (!layerToolchanges)
        {
            var hay = (modelSettingsText ?? "") + "\n" + (projectSettingsText ?? "");
            layerToolchanges = hay.Contains("toolchange", StringComparison.OrdinalIgnoreCase);
        }

        var placedBounds = ComputePlacedBounds(zip, selected, onPlate.Select(o => o.Id).ToList(), isBareModel);
        var record = new Inspection(
            PlateCount: plateCount,
            SelectedPlate: selected,
            IsBareModel: isBareModel,
            PrinterModel: printerModel,
            SupportsEnabled: supports,
            SupportFilament: supportFilament,
            SupportInterfaceFilament: supportInterfaceFilament,
            FilamentIsSupport: filamentIsSupport,
            FilamentTypes: filamentTypes,
            FilamentColours: filamentColours,
            ExtrudersOnPlate: extruders,
            AllPlateExtruders: allPlateExtruders,
            ObjectsOnPlate: objectNames,
            OffPlateObjects: offPlate,
            PaintedSupports: paintedSupports,
            PaintedColors: paintedColors,
            LayerToolchanges: layerToolchanges,
            SkippedObjects: skipped,
            ConfigParseNote: note,
            PlateInstanceCount: plateInstanceCount,
            FirstPlateItemObjectId: firstPlateItemObjectId,
            PlacedBounds: placedBounds);
        return (true, record, null);
    }

    /// <summary>One selected-plate build item with its placed
    /// (world-frame) bounds: build index, object id, the raw
    /// 12-float transform, bounds, and the model_settings
    /// identify/instance ids when the config names them.</summary>
    public sealed record BuildItemBounds(
        int Index, string ObjectId, double[] Transform,
        (double MinX, double MaxX, double MinY, double MaxY, double MinZ, double MaxZ) Bounds,
        string? IdentifyId, int? InstanceId);

    /// <summary>Per-build-item placed bounds for the selected
    /// plate, resolving component objects in external
    /// 3D/Objects/*.model files (p:path) as well as the root
    /// model — a real Bambu project keeps its meshes there, so
    /// a root-only read sees no geometry at all. Plate
    /// membership comes from model_settings model_instance
    /// (object_id + instance_id = the instance_id-th build
    /// item of that object); a bare model / single plate with
    /// no instances selects every build item. A multi-plate
    /// project whose selected plate names no instances is an
    /// Error, never a guess (repacking another plate's objects
    /// onto this one would be a wrong print). Never throws.</summary>
    public static (List<BuildItemBounds>? Items, string? Error) ReadBuildItemBounds(string path, int plate)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                return (null, "3MF file does not exist.");
            using var zip = ZipFile.OpenRead(path);
            return ReadBuildItemBounds(zip, plate <= 0 ? 1 : plate);
        }
        catch (Exception ex)
        {
            return (null, $"build-item bounds could not be read ({ex.Message}).");
        }
    }

    internal static (List<BuildItemBounds>? Items, string? Error) ReadBuildItemBounds(ZipArchive zip, int plate)
    {
        try
        {
            var rootEntry = FindEntry(zip, "3D/3dmodel.model");
            if (rootEntry is null) return (null, "3MF carries no 3D/3dmodel.model.");
            // Parse every .model entry once: objects keyed by
            // (entry, id), each with vertex bounds + components.
            var modelEntries = zip.Entries
                .Where(e => e.FullName.EndsWith(".model", StringComparison.OrdinalIgnoreCase))
                .ToList();
            long totalBytes = 0;
            var objects = new Dictionary<(string File, string Id),
                ((double MinX, double MaxX, double MinY, double MaxY, double MinZ, double MaxZ)? Verts,
                 List<(string File, string Id, double[] T)> Comps)>();
            XDocument? rootDoc = null;
            foreach (var entry in modelEntries)
            {
                totalBytes += entry.Length;
                if (entry.Length > 128L * 1024 * 1024 || totalBytes > 256L * 1024 * 1024)
                    return (null, $"model XML in the 3MF is over the bounds-read cap ({entry.FullName} {entry.Length} bytes).");
                XDocument doc;
                using (var stream = entry.Open()) doc = XDocument.Load(stream);
                if (string.Equals(entry.FullName, rootEntry.FullName, StringComparison.OrdinalIgnoreCase))
                    rootDoc = doc;
                XNamespace ns = doc.Root?.Name.Namespace ?? XNamespace.None;
                foreach (var obj in doc.Descendants(ns + "object"))
                {
                    var id = obj.Attribute("id")?.Value ?? "";
                    if (id.Length == 0) continue;
                    double minX = double.MaxValue, maxX = double.MinValue;
                    double minY = double.MaxValue, maxY = double.MinValue;
                    double minZ = double.MaxValue, maxZ = double.MinValue;
                    var hasVerts = false;
                    // Direct mesh only: Descendants would also
                    // count a nested object's vertices twice.
                    var mesh = obj.Element(ns + "mesh");
                    if (mesh is not null)
                        foreach (var v in mesh.Descendants(ns + "vertex"))
                        {
                            if (!TryCoord(v.Attribute("x")?.Value, out var x)
                                || !TryCoord(v.Attribute("y")?.Value, out var y)
                                || !TryCoord(v.Attribute("z")?.Value, out var z)) continue;
                            hasVerts = true;
                            minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
                            minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
                            minZ = Math.Min(minZ, z); maxZ = Math.Max(maxZ, z);
                        }
                    var comps = new List<(string, string, double[])>();
                    var components = obj.Element(ns + "components");
                    if (components is not null)
                        foreach (var comp in components.Elements(ns + "component"))
                        {
                            var cid = comp.Attribute("objectid")?.Value ?? "";
                            if (cid.Length == 0) continue;
                            var pathAttr = comp.Attributes()
                                .FirstOrDefault(a => a.Name.LocalName == "path")?.Value;
                            var file = entry.FullName;
                            if (!string.IsNullOrWhiteSpace(pathAttr))
                            {
                                var wanted = pathAttr.Trim().TrimStart('/').Replace('\\', '/');
                                var match = modelEntries.FirstOrDefault(e =>
                                    string.Equals(e.FullName, wanted, StringComparison.OrdinalIgnoreCase))
                                    ?? modelEntries.FirstOrDefault(e =>
                                        e.FullName.EndsWith("/" + wanted, StringComparison.OrdinalIgnoreCase));
                                if (match is null)
                                    return (null, $"component object {cid} points at '{pathAttr}', which is not in the 3MF.");
                                file = match.FullName;
                            }
                            var t = ParseTransform(comp.Attribute("transform")?.Value)
                                ?? new[] { 1.0, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0 };
                            comps.Add((file, cid, t));
                        }
                    if (hasVerts || comps.Count > 0)
                        objects[(entry.FullName, id)] = (
                            hasVerts ? (minX, maxX, minY, maxY, minZ, maxZ) : null, comps);
                }
            }
            if (rootDoc?.Root is null) return (null, "3D/3dmodel.model did not parse.");
            XNamespace rns = rootDoc.Root.Name.Namespace;
            var build = rootDoc.Root.Element(rns + "build");
            if (build is null) return (null, "3D/3dmodel.model carries no <build> items.");
            var buildItems = new List<(string ObjectId, double[] Transform)>();
            foreach (var item in build.Elements(rns + "item"))
            {
                var oid = item.Attribute("objectid")?.Value ?? "";
                if (oid.Length == 0) continue;
                var t = ParseTransform(item.Attribute("transform")?.Value)
                    ?? new[] { 1.0, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0 };
                buildItems.Add((oid, t));
            }
            if (buildItems.Count == 0) return (null, "3D/3dmodel.model carries no <build> items.");

            (double MinX, double MaxX, double MinY, double MaxY, double MinZ, double MaxZ)?
                ObjectBounds(string file, string id, HashSet<(string, string)> seen, int depth)
            {
                if (depth > 8 || !seen.Add((file, id))
                    || !objects.TryGetValue((file, id), out var o)) return null;
                var acc = o.Verts;
                foreach (var (cFile, cId, t) in o.Comps)
                {
                    var child = ObjectBounds(cFile, cId, seen, depth + 1);
                    if (child is null) continue;
                    var tb = TransformBounds(child.Value, t);
                    acc = acc is null ? tb : (
                        Math.Min(acc.Value.MinX, tb.MinX), Math.Max(acc.Value.MaxX, tb.MaxX),
                        Math.Min(acc.Value.MinY, tb.MinY), Math.Max(acc.Value.MaxY, tb.MaxY),
                        Math.Min(acc.Value.MinZ, tb.MinZ), Math.Max(acc.Value.MaxZ, tb.MaxZ));
                }
                seen.Remove((file, id));
                return acc;
            }

            // Plate membership from model_settings.config.
            var selected = new List<(int Index, string? IdentifyId, int? InstanceId)>();
            var configEntry = FindEntry(zip, "Metadata/model_settings.config");
            var plateCount = 0;
            if (configEntry is not null && configEntry.Length <= MaxConfigBytes)
            {
                try
                {
                    XDocument config;
                    using (var stream = configEntry.Open()) config = XDocument.Load(stream);
                    var plates = config.Descendants("plate").ToList();
                    plateCount = plates.Count;
                    if (plate >= 1 && plate <= plates.Count)
                    {
                        foreach (var inst in plates[plate - 1].Descendants("model_instance"))
                        {
                            var objectId = MetadataValue(inst, "object_id")
                                ?? inst.Attribute("object_id")?.Value ?? "";
                            if (objectId.Length == 0) continue;
                            var instanceText = MetadataValue(inst, "instance_id")
                                ?? inst.Attribute("instance_id")?.Value;
                            var instanceId = int.TryParse(instanceText, out var iv) ? iv : (int?)null;
                            var identifyId = MetadataValue(inst, "identify_id")
                                ?? inst.Attribute("identify_id")?.Value;
                            // instance_id-th build item of this
                            // object (build order = instance order).
                            var occurrence = instanceId ?? 0;
                            var seenCount = -1;
                            var found = -1;
                            for (var i = 0; i < buildItems.Count; i++)
                            {
                                if (buildItems[i].ObjectId != objectId) continue;
                                seenCount++;
                                if (seenCount == occurrence) { found = i; break; }
                            }
                            if (found < 0)
                                return (null, $"plate {plate} instance {objectId}/{occurrence} has no matching build item.");
                            selected.Add((found, identifyId, instanceId));
                        }
                    }
                }
                catch { selected.Clear(); plateCount = 0; }
            }
            if (selected.Count == 0)
            {
                if (plateCount > 1)
                    return (null, $"plate {plate} of {plateCount} names no model instances in model_settings.config, so its objects cannot be identified for repacking.");
                selected = buildItems.Select((_, i) => (i, (string?)null, (int?)null)).ToList();
            }
            var items = new List<BuildItemBounds>();
            foreach (var (index, identifyId, instanceId) in selected)
            {
                var (oid, transform) = buildItems[index];
                var ob = ObjectBounds(rootEntry.FullName, oid,
                    new HashSet<(string, string)>(), 0);
                if (ob is null)
                    return (null, $"object {oid} on plate {plate} has no readable geometry bounds (mesh/components not found).");
                items.Add(new BuildItemBounds(index, oid, transform,
                    TransformBounds(ob.Value, transform), identifyId, instanceId));
            }
            return (items, null);
        }
        catch (Exception ex)
        {
            return (null, $"build-item bounds could not be read ({ex.Message}).");
        }
    }

    /// <summary>BRIDGE-ERRORS PERMANENT FIXES (2026.1210.2240,
    /// B3): the selected plate's placed bounds in the plate's
    /// own frame. First source: Metadata/plate_N.json (its
    /// bbox_objects are already plate-frame — AuxReach.
    /// ReadPlateBounds). Second: per-build-item bounds
    /// (ReadBuildItemBounds, external component files included)
    /// with the plate-grid offset (307.2 mm pitch, plate 1 at
    /// the origin) subtracted for plates past 1. Null when
    /// neither source yields bounds (fail-open). Never throws.</summary>
    public static (double MinX, double MaxX, double MinY, double MaxY)? ComputePlacedBounds(
        ZipArchive zip, int plate, List<string> onPlateIds, bool isBareModel)
    {
        try
        {
            var jsonBounds = AuxReach.ReadPlateBounds(zip, plate);
            if (jsonBounds is not null)
                return (jsonBounds.Value.MinX, jsonBounds.Value.MaxX, jsonBounds.Value.MinY, jsonBounds.Value.MaxY);
            var (items, _) = ReadBuildItemBounds(zip, plate <= 0 ? 1 : plate);
            if (items is null || items.Count == 0) return null;
            double minX = double.MaxValue, maxX = double.MinValue;
            double minY = double.MaxValue, maxY = double.MinValue;
            foreach (var item in items)
            {
                minX = Math.Min(minX, item.Bounds.MinX); maxX = Math.Max(maxX, item.Bounds.MaxX);
                minY = Math.Min(minY, item.Bounds.MinY); maxY = Math.Max(maxY, item.Bounds.MaxY);
            }
            var col = (plate - 1) % 2;
            var row = (plate - 1) / 2;
            var offX = plate <= 1 ? 0 : col * 307.2;
            var offY = plate <= 1 ? 0 : row * 307.2;
            return (minX - offX, maxX - offX, minY - offY, maxY - offY);
        }
        catch { return null; }
    }

    private static bool TryCoord(string? text, out double value)
        => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private static double[]? ParseTransform(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var parts = text!.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 12) return null;
        var t = new double[12];
        for (var i = 0; i < 12; i++)
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out t[i])) return null;
        return t;
    }

    private static (double MinX, double MaxX, double MinY, double MaxY, double MinZ, double MaxZ) TransformBounds(
        (double MinX, double MaxX, double MinY, double MaxY, double MinZ, double MaxZ) b, double[] t)
    {
        double minX = double.MaxValue, maxX = double.MinValue, minY = double.MaxValue, maxY = double.MinValue, minZ = double.MaxValue, maxZ = double.MinValue;
        foreach (var x in new[] { b.MinX, b.MaxX })
        foreach (var y in new[] { b.MinY, b.MaxY })
        foreach (var z in new[] { b.MinZ, b.MaxZ })
        {
            // 3MF transform: 12 floats, row-major 3x3 linear
            // part in t[0..8], translation in t[9..11] (the
            // same reading as tools/3mf-to-stl.py parse_transform,
            // proven on real Bambu files: identity + centre is
            // "1 0 0 0 1 0 0 0 1 128 128 z"). The old t[3]/t[7]
            // translation reading sheared every explicit-
            // transform file instead of moving it.
            var nx = t[0] * x + t[1] * y + t[2] * z + t[9];
            var ny = t[3] * x + t[4] * y + t[5] * z + t[10];
            var nz = t[6] * x + t[7] * y + t[8] * z + t[11];
            minX = Math.Min(minX, nx); maxX = Math.Max(maxX, nx);
            minY = Math.Min(minY, ny); maxY = Math.Max(maxY, ny);
            minZ = Math.Min(minZ, nz); maxZ = Math.Max(maxZ, nz);
        }
        return (minX, maxX, minY, maxY, minZ, maxZ);
    }

    /// <summary>BRIDGE-ERRORS PERMANENT FIXES (2026.1210.2240,
    /// B3): fail BEFORE the slicer when the selected plate's
    /// placed bounds are not fully inside the printer preset's
    /// printable_area (validated/resized to the target model
    /// bed). A plate wider/deeper than the bed reports
    /// slice_plate_too_big — the caller no longer refuses on
    /// it: SliceEngine repacks the plate's objects onto the
    /// target bed first and that code is only terminal after
    /// the repack fails. Anything else not fully inside
    /// reports slice_empty_plate (auto-arrange translates it).
    /// (true, null, null) when the bounds are inside, unknown
    /// (fail-open), or the preset has no usable area.</summary>
    public static (bool Ok, string? ErrorCode, string? Reason) CheckPlacedBounds(
        Inspection inspection, string? printerPresetJson, string fileName, bool isU1 = false)
    {
        if (inspection.PlacedBounds is null) return (true, null, null);
        // 2026.1212.2136: a missing preset / no printable_area
        // no longer fails open — the fallback area (model /
        // preset name / default 256x256, U1 270x270) is used
        // and named in the reason. fileName carries the target
        // model from the poller. The area is validated against
        // the TARGET model bed (P2S/X2D 256x256, U1 270x270):
        // a preset printable_area that mismatches the target
        // model is resized to that bed, never trusted blindly.
        var (resolvedArea, areaSource, _) = AutoArrange.ResolvePrintableArea(
            printerPresetJson, fileName, null,
            isU1: isU1 || (fileName ?? "").ToLowerInvariant().Contains("u1"));
        var area = ((double MinX, double MaxX, double MinY, double MaxY)?)resolvedArea;
        var b = inspection.PlacedBounds.Value;
        var bedW = area.Value.MaxX - area.Value.MinX;
        var bedD = area.Value.MaxY - area.Value.MinY;
        var w = b.MaxX - b.MinX;
        var d = b.MaxY - b.MinY;
        var plate = inspection.SelectedPlate;
        string F(double v) => AuxReach.FormatCoord(v);
        if (w > bedW + 0.5 || d > bedD + 0.5)
            return (false, SliceEngine.CodePlateTooBig,
                $"Plate {plate} of {fileName} is {F(w)} x {F(d)} mm (placed bounds {F(b.MinX)}–{F(b.MaxX)} × {F(b.MinY)}–{F(b.MaxY)}), larger than the {F(bedW)} x {F(bedD)} mm target bed ({areaSource}); the software resizes the plate to the target model and repacks the individual objects onto it before slicing, and only refuses if that repack fails (a single object larger than the bed is never silently scaled).");
        const double tol = 0.5;
        if (b.MinX < area.Value.MinX - tol || b.MaxX > area.Value.MaxX + tol
            || b.MinY < area.Value.MinY - tol || b.MaxY > area.Value.MaxY + tol)
            return (false, SliceEngine.CodeEmptyPlate,
                $"Plate {plate} of {fileName} has no object fully inside the {F(bedW)}×{F(bedD)} mm bed ({areaSource}; placed bounds {F(b.MinX)}–{F(b.MaxX)} × {F(b.MinY)}–{F(b.MaxY)}); the software auto-arranges it onto the plate before slicing.");
        return (true, null, null);
    }

    private static string AppendNote(string note, string extra)
        => string.IsNullOrWhiteSpace(note) ? extra : note + " " + extra;

    private static ZipArchiveEntry? FindEntry(ZipArchive zip, string name)
        => zip.Entries.FirstOrDefault(e => string.Equals(e.FullName, name, StringComparison.OrdinalIgnoreCase));

    private static string ReadEntryText(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static List<string> SplitList(string value)
    {
        var list = new List<string>();
        foreach (var part in value.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var s = part.Trim().Trim('"');
            if (s.Length > 0)
                list.Add(s);
        }
        return list;
    }

    private static string? MetadataValue(XElement objEl, string key)
    {
        foreach (var meta in objEl.Elements("metadata"))
        {
            if (string.Equals(meta.Attribute("key")?.Value, key, StringComparison.OrdinalIgnoreCase))
                return meta.Attribute("value")?.Value;
        }
        return null;
    }

    private static bool HasSkipMetadata(XElement objEl)
    {
        foreach (var meta in objEl.Descendants("metadata"))
        {
            var key = meta.Attribute("key")?.Value ?? "";
            if (!key.Contains("skip", StringComparison.OrdinalIgnoreCase))
                continue;
            var value = (meta.Attribute("value")?.Value ?? "").Trim().ToLowerInvariant();
            if (value is "1" or "true" or "yes")
                return true;
        }
        return false;
    }

    /// <summary>An object's extruder: a part with its own
    /// extruder wins, else the object's, default 1. A part
    /// list is the parts' extruders when any part names one;
    /// an object with no parts counts its own.</summary>
    private static int ObjectExtruder(XElement objEl)
    {
        var partExtruders = new List<int>();
        foreach (var part in objEl.Descendants("part"))
        {
            var v = MetadataValue(part, "extruder") ?? part.Attribute("extruder")?.Value;
            if (v is not null && int.TryParse(v, out var n) && n >= 1)
                partExtruders.Add(n);
        }
        if (partExtruders.Count > 0)
            return partExtruders.Min();
        var own = MetadataValue(objEl, "extruder") ?? objEl.Attribute("extruder")?.Value;
        if (own is not null && int.TryParse(own, out var o) && o >= 1)
            return o;
        return 1;
    }

    /// <summary>Stream one .model entry's raw text in 1 MB
    /// chunks looking for the painted flags
    /// (paint_supports= / paint_color= /
    /// mmu_segmentation=). The scan keeps a 64-char tail so
    /// a flag split across a chunk boundary is still found.
    /// Never loads the entry whole.</summary>
    private static void ScanPaintedFlags(Stream stream, ref bool paintedSupports, ref bool paintedColors, ref bool layerToolchanges)
    {
        var buffer = new char[1024 * 1024];
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 8192, leaveOpen: true);
        var tail = "";
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            var chunk = tail + new string(buffer, 0, read);
            if (chunk.Contains("paint_supports=", StringComparison.Ordinal)) paintedSupports = true;
            if (chunk.Contains("paint_color=", StringComparison.Ordinal)) paintedColors = true;
            if (chunk.Contains("mmu_segmentation=", StringComparison.Ordinal)) layerToolchanges = true;
            tail = chunk.Length > 64 ? chunk[^64..] : chunk;
        }
    }

    /// <summary>Stream the root 3dmodel.model with a
    /// forward-only XmlReader and collect the <build>
    /// <item> object ids in order. `<object>` elements are
    /// resources, not build items, and are skipped here
    /// (ReadResourceObjects collects those). Never loads the
    /// entry whole.</summary>
    private static void ReadBuildItems(Stream stream, List<string> buildItemIds)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            IgnoreComments = true,
            IgnoreWhitespace = true,
        };
        using var reader = XmlReader.Create(stream, settings);
        var inBuild = false;
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element && reader.Name == "build")
                inBuild = true;
            if (reader.NodeType == XmlNodeType.EndElement && reader.Name == "build")
                inBuild = false;
            if (!inBuild || reader.NodeType != XmlNodeType.Element || reader.Name != "item")
                continue;
            var id = reader.GetAttribute("objectid") ?? "";
            if (id.Length > 0)
                buildItemIds.Add(id);
        }
    }

    /// <summary>Stream one .model entry with a forward-only
    /// XmlReader and collect its resource object ids and
    /// names. `<item>` elements (build references) are not
    /// objects and are skipped. TWO-FILAMENT SLICE
    /// (2026.1203.1788): `<base>` elements under
    /// `<basematerials>` are collected too (name +
    /// displaycolor) — but only while the shared list is
    /// still empty, so the first entry carrying bases
    /// (the root 3dmodel.model) wins and object sub-models
    /// never overwrite it.</summary>
    private static void ReadResourceObjects(Stream stream, List<(string Id, string Name)> resourceObjects, List<(string Name, string Color)> baseMaterials)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            IgnoreComments = true,
            IgnoreWhitespace = true,
        };
        using var reader = XmlReader.Create(stream, settings);
        var collectBases = baseMaterials.Count == 0;
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element)
                continue;
            if (collectBases && reader.Name == "base")
            {
                var bname = reader.GetAttribute("name") ?? "";
                var bcolor = reader.GetAttribute("displaycolor") ?? "";
                if (bname.Length > 0)
                    baseMaterials.Add((bname, bcolor));
                continue;
            }
            if (reader.Name != "object")
                continue;
            var id = reader.GetAttribute("id") ?? "";
            var name = reader.GetAttribute("name") ?? id;
            if (id.Length > 0)
                resourceObjects.Add((id, name));
        }
    }
}
