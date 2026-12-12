// C3D Print Bridge — AUTO-ARRANGE ONTO PLATE
// (2026.1211.2016-auto-arrange-plate).
//
// WHY OBJECTS CENTRED AT 0,0 NEVER ARRANGED THEMSELVES:
// the slicer CLIs do NOT auto-arrange a placed project.
// A quantity-1 / plate-as-is 3MF was handed to
// Bambu Studio / OrcaSlicer untouched ("--slice N"), and
// the CLI respects the build-item transforms exactly as
// stored — a bare/downloaded model centred on the origin
// (bounds -20..20 x -20..20) stays half off the bed and
// the plate reads empty. Arrange only ever ran on the
// multi-copy path, where --load-assemble-list carries
// need_arrange:true for N copies of an extracted STL.
// Quantity 1 never took that path, and the placed-bounds
// pre-check then refused the job and told a human to move
// the object in Bambu Studio. Software must do it.
//
// WHAT THIS DOES, in SliceEngine.Start so BOTH front-ends
// (dashboard slice poller + local slice service) get it,
// for every single-plate slice (arrange copies <= 1; the
// assemble-list arranger already places multi-copy jobs):
//   - 3MF: if the selected plate's placed bounds are not
//     fully inside the printer preset's printable_area
//     (or left of the aux-reach arrange_min_x gate) but
//     the plate SIZE fits, write a job-local copy with the
//     selected plate's build-item transforms translated
//     so the plate union is centred on the bed (centred
//     in the aux-reachable area when gated). Filaments,
//     plate settings and relative object layout are
//     untouched — only X/Y translation changes. The
//     original library file is never modified.
//     Metadata/plate_N.json bboxes are shifted with it so
//     no stale bounds survive in the copy.
//   - STL (library STL, or the Snapmaker 3MF->STL
//     conversion of a centred model): same check on the
//     vertex bounds; translate XY to bed centre and lift
//     a below-bed Z so min Z sits on the plate.
//   - Already inside: input returned unchanged (a placed
//     project that fits is never re-arranged).
//   - Larger than the bed: unchanged — arranging cannot
//     shrink a model; the existing too-big refusal stands.
//   - The arranged copy is re-inspected / re-measured and
//     only used when its bounds verify inside; otherwise
//     the original input is used and the slicer remains
//     the arbiter. Never throws.

using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;

namespace C3DBridge;

public static class AutoArrange
{
    private const double Tol = 0.5;

    /// <summary>Pure shift decision, harness-pinned: null
    /// when bounds already sit inside [minX..maxX]x[minY..maxY]
    /// or the size cannot fit; else the (dx, dy) that centres
    /// the bounds in the area.</summary>
    public static (double Dx, double Dy)? CentreShift(
        (double MinX, double MaxX, double MinY, double MaxY) b,
        (double MinX, double MaxX, double MinY, double MaxY) area)
    {
        var w = b.MaxX - b.MinX;
        var d = b.MaxY - b.MinY;
        if (w <= 0 || d <= 0) return null;
        if (w > area.MaxX - area.MinX + Tol || d > area.MaxY - area.MinY + Tol) return null;
        if (b.MinX >= area.MinX - Tol && b.MaxX <= area.MaxX + Tol
            && b.MinY >= area.MinY - Tol && b.MaxY <= area.MaxY + Tol)
            return null;
        var dx = (area.MinX + area.MaxX) / 2 - (b.MinX + b.MaxX) / 2;
        var dy = (area.MinY + area.MaxY) / 2 - (b.MinY + b.MaxY) / 2;
        // Clamp so a near-bed-size plate never centres its
        // way past an edge on rounding.
        dx = Math.Clamp(dx, area.MinX - b.MinX, area.MaxX - b.MaxX);
        dy = Math.Clamp(dy, area.MinY - b.MinY, area.MaxY - b.MaxY);
        if (Math.Abs(dx) < 0.001 && Math.Abs(dy) < 0.001) return null;
        return (dx, dy);
    }

    /// <summary>Arrange one slice input onto the bed when it
    /// sits off-plate. Returns (PathToSlice, Note): the
    /// arranged job-local copy, or the original path with a
    /// null note when no arrange was needed/possible.</summary>
    public static (string Path, string? Note) TryArrange(
        string inputPath, string workDir, int plate,
        string? printerPresetPath, double? arrangeMinXMm)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
                return (inputPath, null);
            string? presetJson = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(printerPresetPath) && File.Exists(printerPresetPath))
                    presetJson = File.ReadAllText(printerPresetPath);
            }
            catch { /* fail-open below */ }
            var area = AuxReach.TryReadPrintableArea(presetJson);
            if (area is null) return (inputPath, null);
            var a = area.Value;
            // Aux-reach gate: arrange into the reachable area,
            // not merely onto the bed.
            var gate = AuxReach.EffectiveArrangeMinX(arrangeMinXMm);
            if (gate.HasValue && gate.Value > a.MinX)
                a = (gate.Value, a.MaxX, a.MinY, a.MaxY);
            if (a.MaxX <= a.MinX || a.MaxY <= a.MinY) return (inputPath, null);

            var ext = Path.GetExtension(inputPath).ToLowerInvariant();
            if (ext == ".3mf") return Arrange3mf(inputPath, workDir, plate <= 0 ? 1 : plate, a);
            if (ext == ".stl") return ArrangeStl(inputPath, workDir, a);
            return (inputPath, null);
        }
        catch
        {
            return (inputPath, null);
        }
    }

    private static (string, string?) Arrange3mf(
        string inputPath, string workDir, int plate,
        (double MinX, double MaxX, double MinY, double MaxY) area)
    {
        var (ok, inspection, _) = Inspect3mf.Inspect(inputPath, plate);
        if (!ok || inspection?.PlacedBounds is null) return (inputPath, null);
        var b = inspection.PlacedBounds.Value;
        var shift = CentreShift(b, area);
        if (shift is null) return (inputPath, null);
        var (dx, dy) = shift.Value;

        Directory.CreateDirectory(workDir);
        var outPath = Path.Combine(workDir, "auto-arranged.3mf");
        using (var src = ZipFile.OpenRead(inputPath))
        using (var dst = ZipFile.Open(outPath, ZipArchiveMode.Create))
        {
            var shiftIds = SelectedPlateObjectIds(src, plate);
            foreach (var entry in src.Entries)
            {
                var copy = dst.CreateEntry(entry.FullName, CompressionLevel.Optimal);
                using var inStream = entry.Open();
                using var outStream = copy.Open();
                if (string.Equals(entry.FullName, "3D/3dmodel.model", StringComparison.OrdinalIgnoreCase)
                    && entry.Length <= 64L * 1024 * 1024)
                {
                    var doc = XDocument.Load(inStream);
                    XNamespace ns = doc.Root?.Name.Namespace ?? XNamespace.None;
                    var build = doc.Root?.Element(ns + "build");
                    var shifted = 0;
                    if (build is not null)
                    {
                        foreach (var item in build.Elements(ns + "item"))
                        {
                            var oid = item.Attribute("objectid")?.Value ?? "";
                            // Selected plate's items only when the
                            // config names them; otherwise every
                            // build item (bare model / single
                            // plate — the centred-at-origin case).
                            if (shiftIds.Count > 0 && !shiftIds.Contains(oid)) continue;
                            var t = ParseTransform(item.Attribute("transform")?.Value)
                                ?? new[] { 1.0, 0, 0, 0, 0, 1.0, 0, 0, 0, 0, 1.0, 0 };
                            t[3] += dx;
                            t[7] += dy;
                            item.SetAttributeValue("transform", string.Join(" ",
                                t.Select(v => v.ToString("R", CultureInfo.InvariantCulture))));
                            shifted++;
                        }
                    }
                    if (shifted == 0) return (inputPath, null);
                    using var writer = new StreamWriter(outStream, new UTF8Encoding(false));
                    doc.Save(writer);
                }
                else if (string.Equals(entry.FullName, $"Metadata/plate_{plate}.json",
                             StringComparison.OrdinalIgnoreCase))
                {
                    using var reader = new StreamReader(inStream, Encoding.UTF8);
                    var text = reader.ReadToEnd();
                    var shiftedText = ShiftPlateJson(text, dx, dy) ?? text;
                    var bytes = Encoding.UTF8.GetBytes(shiftedText);
                    outStream.Write(bytes, 0, bytes.Length);
                }
                else
                {
                    inStream.CopyTo(outStream);
                }
            }
        }

        // Verify before trusting it: re-inspect the copy and
        // require its placed bounds inside the area.
        var (vOk, vInsp, _) = Inspect3mf.Inspect(outPath, plate);
        if (!vOk || vInsp?.PlacedBounds is null
            || CentreShift(vInsp.PlacedBounds.Value, area) is not null)
        {
            try { File.Delete(outPath); } catch { /* best effort */ }
            return (inputPath,
                $"auto-arrange copy did not verify inside the bed (bounds {Fmt(b)}); slicing the original file");
        }
        return (outPath,
            $"auto-arranged onto plate {plate}: placed bounds {Fmt(b)} centred on the bed " +
            $"(shift {Fmt(dx)}, {Fmt(dy)} mm) — the slicer CLI does not arrange a placed project itself");
    }

    /// <summary>Object ids the project config assigns to the
    /// selected plate (model_instance object_id, or the older
    /// object identify_id form). Empty when the config names
    /// none — the caller then shifts every build item.</summary>
    private static HashSet<string> SelectedPlateObjectIds(ZipArchive zip, int plate)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var entry = zip.GetEntry("Metadata/model_settings.config");
            if (entry is null || entry.Length > Inspect3mf.MaxConfigBytes) return ids;
            using var stream = entry.Open();
            var doc = XDocument.Load(stream);
            var plates = doc.Descendants("plate").ToList();
            if (plate < 1 || plate > plates.Count) return ids;
            foreach (var inst in plates[plate - 1].Descendants("model_instance"))
            {
                var id = inst.Elements("metadata")
                    .FirstOrDefault(m => string.Equals(
                        m.Attribute("key")?.Value, "object_id", StringComparison.OrdinalIgnoreCase))
                    ?.Attribute("value")?.Value
                    ?? inst.Attribute("object_id")?.Value;
                if (!string.IsNullOrWhiteSpace(id)) ids.Add(id.Trim());
            }
            if (ids.Count == 0)
            {
                foreach (var obj in plates[plate - 1].Descendants("object"))
                {
                    var id = obj.Attribute("identify_id")?.Value ?? obj.Attribute("id")?.Value;
                    if (!string.IsNullOrWhiteSpace(id)) ids.Add(id.Trim());
                }
            }
        }
        catch { ids.Clear(); }
        return ids;
    }

    private static string? ShiftPlateJson(string text, double dx, double dy)
    {
        try
        {
            var root = JsonNode.Parse(text)?.AsObject();
            if (root is null) return null;
            void ShiftBox(JsonArray? box)
            {
                if (box is null || box.Count < 4) return;
                for (var i = 0; i < 4; i++)
                {
                    if (box[i] is JsonValue v && v.TryGetValue<double>(out var n))
                        box[i] = n + (i % 2 == 0 ? dx : dy);
                }
            }
            ShiftBox(root["bbox_all"] as JsonArray);
            if (root["bbox_objects"] is JsonArray objs)
                foreach (var o in objs)
                    ShiftBox(o?["bbox"] as JsonArray);
            return root.ToJsonString();
        }
        catch { return null; }
    }

    private static (string, string?) ArrangeStl(
        string inputPath, string workDir,
        (double MinX, double MaxX, double MinY, double MaxY) area)
    {
        var info = new FileInfo(inputPath);
        if (info.Length == 0 || info.Length > 200L * 1024 * 1024) return (inputPath, null);
        var bytes = File.ReadAllBytes(inputPath);
        var tris = ReadStlTriangles(bytes);
        if (tris is null || tris.Count == 0) return (inputPath, null);
        double minX = double.MaxValue, maxX = double.MinValue;
        double minY = double.MaxValue, maxY = double.MinValue;
        double minZ = double.MaxValue;
        foreach (var t in tris)
            for (var v = 0; v < 3; v++)
            {
                minX = Math.Min(minX, t[3 + v * 3]); maxX = Math.Max(maxX, t[3 + v * 3]);
                minY = Math.Min(minY, t[4 + v * 3]); maxY = Math.Max(maxY, t[4 + v * 3]);
                minZ = Math.Min(minZ, t[5 + v * 3]);
            }
        var shift = CentreShift((minX, maxX, minY, maxY), area);
        var dz = minZ < -Tol ? -minZ : 0;
        if (shift is null && dz == 0) return (inputPath, null);
        var (dx, dy) = shift ?? (0, 0);

        Directory.CreateDirectory(workDir);
        var outPath = Path.Combine(workDir, "auto-arranged.stl");
        using (var fs = File.Create(outPath))
        using (var bw = new BinaryWriter(fs))
        {
            bw.Write(new byte[80]);
            bw.Write((uint)tris.Count);
            foreach (var t in tris)
            {
                for (var i = 0; i < 12; i++)
                {
                    var v = t[i];
                    if (i >= 3)
                    {
                        v += (i - 3) % 3 == 0 ? dx : (i - 3) % 3 == 1 ? dy : dz;
                    }
                    bw.Write((float)v);
                }
                bw.Write((ushort)0);
            }
        }
        return (outPath,
            $"auto-arranged onto the bed: STL bounds {Fmt(minX)}–{Fmt(maxX)} x {Fmt(minY)}–{Fmt(maxY)} " +
            $"centred (shift {Fmt(dx)}, {Fmt(dy)}, {Fmt(dz)} mm)");
    }

    /// <summary>Triangles as 12 doubles (normal + 3 vertices),
    /// binary or ASCII STL. Null when unreadable.</summary>
    private static List<double[]>? ReadStlTriangles(byte[] bytes)
    {
        try
        {
            if (bytes.Length >= 84)
            {
                var n = BitConverter.ToUInt32(bytes, 80);
                if (n > 0 && bytes.Length == 84L + 50L * n)
                {
                    var tris = new List<double[]>((int)n);
                    for (var i = 0; i < n; i++)
                    {
                        var t = new double[12];
                        for (var k = 0; k < 12; k++)
                            t[k] = BitConverter.ToSingle(bytes, 84 + i * 50 + k * 4);
                        tris.Add(t);
                    }
                    return tris;
                }
            }
            var text = Encoding.ASCII.GetString(bytes);
            if (!text.Contains("vertex", StringComparison.OrdinalIgnoreCase)) return null;
            var verts = new List<double[]>();
            foreach (var line in text.Split('\n'))
            {
                var parts = line.Trim().Split(new[] { ' ', '\t' },
                    StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 4 && parts[0].Equals("vertex", StringComparison.OrdinalIgnoreCase)
                    && double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
                    && double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var y)
                    && double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var z))
                    verts.Add(new[] { x, y, z });
            }
            if (verts.Count == 0 || verts.Count % 3 != 0) return null;
            var ascii = new List<double[]>();
            for (var i = 0; i < verts.Count; i += 3)
            {
                var t = new double[12];
                for (var v = 0; v < 3; v++)
                {
                    t[3 + v * 3] = verts[i + v][0];
                    t[4 + v * 3] = verts[i + v][1];
                    t[5 + v * 3] = verts[i + v][2];
                }
                ascii.Add(t);
            }
            return ascii;
        }
        catch { return null; }
    }

    private static double[]? ParseTransform(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var parts = text.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 12) return null;
        var t = new double[12];
        for (var i = 0; i < 12; i++)
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out t[i]))
                return null;
        return t;
    }

    private static string Fmt(double v) => AuxReach.FormatCoord(v);
    private static string Fmt((double MinX, double MaxX, double MinY, double MaxY) b)
        => $"{Fmt(b.MinX)}–{Fmt(b.MaxX)} x {Fmt(b.MinY)}–{Fmt(b.MaxY)}";
}
