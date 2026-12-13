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
//
// 2026.1212.2136-dispatch-stuck-parked-clear (audit fix):
// the fail-open above was the bug — a missing/unreadable
// printer preset (or one with no printable_area) silently
// skipped arrange, so an off-plate model sliced into an
// empty plate and looped. Now: a fallback printable area
// is resolved from the printer model / preset name /
// known bed (U1 270x270, Bambu 256x256, default 256x256),
// every skip/fallback carries a logged reason, a forced-
// centre mode exists for the empty-plate retry, and an
// arranged copy that still verifies off-plate is a fatal
// exact-bounds failure, never a silent original-file slice.

using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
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

    public sealed record ArrangeResult(
        string Path, string? Note, bool Arranged, bool VerifiedInside,
        (double MinX, double MaxX, double MinY, double MaxY)? Bounds,
        (double MinX, double MaxX, double MinY, double MaxY) Area,
        string AreaSource, string? FatalReason);

    /// <summary>True when bounds sit inside area (0.5mm tol).</summary>
    public static bool IsInside(
        (double MinX, double MaxX, double MinY, double MaxY) b,
        (double MinX, double MaxX, double MinY, double MaxY) area)
        => b.MinX >= area.MinX - Tol && b.MaxX <= area.MaxX + Tol
           && b.MinY >= area.MinY - Tol && b.MaxY <= area.MaxY + Tol;

    public static bool FitsSize(
        (double MinX, double MaxX, double MinY, double MaxY) b,
        (double MinX, double MaxX, double MinY, double MaxY) area)
        => b.MaxX - b.MinX <= area.MaxX - area.MinX + Tol
           && b.MaxY - b.MinY <= area.MaxY - area.MinY + Tol
           && b.MaxX > b.MinX && b.MaxY > b.MinY;

    /// <summary>Forced-centre shift (empty-plate retry): like
    /// CentreShift but shifts even when already inside, unless
    /// already centred. Null when oversize or already centred.</summary>
    public static (double Dx, double Dy)? ForceCentreShift(
        (double MinX, double MaxX, double MinY, double MaxY) b,
        (double MinX, double MaxX, double MinY, double MaxY) area)
    {
        if (!FitsSize(b, area)) return null;
        var dx = Math.Clamp((area.MinX + area.MaxX) / 2 - (b.MinX + b.MaxX) / 2,
            area.MinX - b.MinX, area.MaxX - b.MaxX);
        var dy = Math.Clamp((area.MinY + area.MaxY) / 2 - (b.MinY + b.MaxY) / 2,
            area.MinY - b.MinY, area.MaxY - b.MaxY);
        if (Math.Abs(dx) < 0.01 && Math.Abs(dy) < 0.01) return null;
        return (dx, dy);
    }

    private static readonly Regex ExplicitBed =
        new(@"(\d{2,3}(?:\.\d+)?)\s*[x×]\s*(\d{2,3}(?:\.\d+)?)",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Resolve the printable area, NEVER null: the
    /// preset's printable_area when readable, else a fallback
    /// from an explicit WxD in the model/preset name, a known
    /// model bed (Snapmaker U1 270x270; Bambu P1/X1/P2S/X2D/A1
    /// 256x256; A1 mini 180x180; H2D 350x320; H2S 340x320),
    /// the U1 flag, else the 256x256 default. Source names
    /// where the area came from so the caller can log it.
    /// Pure, harness-pinned.</summary>
    public static ((double MinX, double MaxX, double MinY, double MaxY) Area, string Source, bool IsFallback)
        ResolvePrintableArea(string? presetJson, string? printerModel, string? presetPathOrName, bool isU1 = false)
    {
        var fromPreset = AuxReach.TryReadPrintableArea(presetJson);
        if (fromPreset is not null)
            return (fromPreset.Value, "printer preset printable_area", false);
        // Model hints: explicit argument, then preset JSON
        // identity fields (a preset can name its printer even
        // when printable_area is missing), then preset name.
        var hints = new List<string>();
        if (!string.IsNullOrWhiteSpace(printerModel)) hints.Add(printerModel!);
        try
        {
            var root = JsonNode.Parse(presetJson ?? "")?.AsObject();
            foreach (var key in new[] { "printer_model", "name", "inherits", "printer_variant" })
                if (root?[key] is JsonValue v && v.TryGetValue<string>(out var text)
                    && !string.IsNullOrWhiteSpace(text))
                    hints.Add(text);
        }
        catch { /* identity hints are best-effort */ }
        if (!string.IsNullOrWhiteSpace(presetPathOrName))
            hints.Add(Path.GetFileName(presetPathOrName));
        foreach (var hint in hints)
        {
            var m = ExplicitBed.Match(hint);
            if (m.Success
                && double.TryParse(m.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var w)
                && double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
                && w is >= 50 and <= 600 && d is >= 50 and <= 600)
                return ((0, w, 0, d), $"explicit {Fmt(w)}x{Fmt(d)} mm bed in '{hint}'", true);
        }
        var joined = string.Join(" ", hints).ToLowerInvariant();
        (double W, double D, string Label)? known =
            joined.Contains("u1") || joined.Contains("snapmaker") ? (270, 270, "Snapmaker U1")
            : joined.Contains("a1 mini") || joined.Contains("a1mini") ? (180, 180, "Bambu A1 mini")
            : joined.Contains("h2d") ? (350, 320, "Bambu H2D")
            : joined.Contains("h2s") ? (340, 320, "Bambu H2S")
            : joined.Contains("x2d") || joined.Contains("p2s") || joined.Contains("x1")
              || joined.Contains("p1") || joined.Contains("a1") || joined.Contains("bambu")
                ? (256, 256, "Bambu")
            : isU1 ? (270, 270, "Snapmaker U1 (U1 target)")
            : null;
        if (known is not null)
            return ((0, known.Value.W, 0, known.Value.D),
                $"known {known.Value.Label} bed {Fmt(known.Value.W)}x{Fmt(known.Value.D)} mm", true);
        return ((0, 256, 0, 256), "default 256x256 mm bed", true);
    }

    /// <summary>Placed bounds of a slice input (3MF plate or
    /// STL vertices), or null when unreadable. Never throws.</summary>
    public static (double MinX, double MaxX, double MinY, double MaxY)? TryGetBounds(string inputPath, int plate)
    {
        try
        {
            var ext = Path.GetExtension(inputPath).ToLowerInvariant();
            if (ext == ".3mf")
            {
                var (ok, insp, _) = Inspect3mf.Inspect(inputPath, plate <= 0 ? 1 : plate);
                return ok ? insp?.PlacedBounds : null;
            }
            if (ext == ".stl") return StlBounds(inputPath)?.Bounds;
            return null;
        }
        catch { return null; }
    }

    private static ((double MinX, double MaxX, double MinY, double MaxY) Bounds, double MinZ)?
        StlBounds(string inputPath)
    {
        var info = new FileInfo(inputPath);
        if (info.Length == 0 || info.Length > 200L * 1024 * 1024) return null;
        var tris = ReadStlTriangles(File.ReadAllBytes(inputPath));
        if (tris is null || tris.Count == 0) return null;
        double minX = double.MaxValue, maxX = double.MinValue;
        double minY = double.MaxValue, maxY = double.MinValue, minZ = double.MaxValue;
        foreach (var t in tris)
            for (var v = 0; v < 3; v++)
            {
                minX = Math.Min(minX, t[3 + v * 3]); maxX = Math.Max(maxX, t[3 + v * 3]);
                minY = Math.Min(minY, t[4 + v * 3]); maxY = Math.Max(maxY, t[4 + v * 3]);
                minZ = Math.Min(minZ, t[5 + v * 3]);
            }
        return ((minX, maxX, minY, maxY), minZ);
    }

    /// <summary>Arrange one slice input onto the bed when it
    /// sits off-plate. Returns (PathToSlice, Note). Never
    /// silently skips: a missing preset falls back to a
    /// model/default printable area and the note says so.</summary>
    public static (string Path, string? Note) TryArrange(
        string inputPath, string workDir, int plate,
        string? printerPresetPath, double? arrangeMinXMm)
    {
        var r = TryArrangeDetailed(inputPath, workDir, plate, printerPresetPath, arrangeMinXMm);
        return (r.Path, r.FatalReason ?? r.Note);
    }

    public static ArrangeResult TryArrangeDetailed(
        string inputPath, string workDir, int plate,
        string? printerPresetPath, double? arrangeMinXMm,
        string? printerModel = null, bool isU1 = false, bool forceCentre = false)
    {
        var fallbackArea = ((0.0, 256.0, 0.0, 256.0));
        try
        {
            if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
                return new(inputPath, $"auto-arrange skipped: input '{inputPath}' does not exist",
                    false, false, null, fallbackArea, "default 256x256 mm bed", null);
            string? presetJson = null;
            string presetProblem;
            if (string.IsNullOrWhiteSpace(printerPresetPath))
                presetProblem = "no printer preset path was supplied";
            else if (!File.Exists(printerPresetPath))
                presetProblem = $"printer preset '{Path.GetFileName(printerPresetPath)}' is missing";
            else
            {
                try
                {
                    presetJson = File.ReadAllText(printerPresetPath);
                    presetProblem = "printer preset carries no readable printable_area";
                }
                catch (Exception ex) { presetProblem = $"printer preset could not be read ({ex.Message})"; }
            }
            var (area, source, isFallback) = ResolvePrintableArea(
                presetJson, printerModel, printerPresetPath, isU1);
            string? prefix = isFallback
                ? $"auto-arrange: {presetProblem}; using fallback printable area " +
                  $"{Fmt(area.MaxX - area.MinX)}x{Fmt(area.MaxY - area.MinY)} mm from {source}"
                : null;
            var a = area;
            var gate = AuxReach.EffectiveArrangeMinX(arrangeMinXMm);
            if (gate.HasValue && gate.Value > a.MinX)
                a = (gate.Value, a.MaxX, a.MinY, a.MaxY);
            if (a.MaxX <= a.MinX || a.MaxY <= a.MinY)
            {
                var bounds0 = TryGetBounds(inputPath, plate);
                var fatal = $"auto-arrange cannot place the model: printable area {FormatBounds(a)} " +
                    $"({source}) leaves no width after the arrange_min_x gate" +
                    (bounds0 is null ? "" : $"; placed bounds {FormatBounds(bounds0.Value)}") + ".";
                return new(inputPath, JoinNote(prefix, fatal), false, false, bounds0, a, source, fatal);
            }
            var ext = Path.GetExtension(inputPath).ToLowerInvariant();
            ArrangeResult result;
            if (ext == ".3mf")
                result = Arrange3mf(inputPath, workDir, plate <= 0 ? 1 : plate, a, source, forceCentre);
            else if (ext == ".stl")
                result = ArrangeStl(inputPath, workDir, a, source, forceCentre);
            else
                return new(inputPath,
                    JoinNote(prefix, $"auto-arrange skipped: '{ext}' input bounds cannot be verified; slicing the original file"),
                    false, false, null, a, source, null);
            return result with { Note = JoinNote(prefix, result.Note) };
        }
        catch (Exception ex)
        {
            var bounds = TryGetBounds(inputPath, plate);
            var offPlate = bounds is not null && !IsInside(bounds.Value, fallbackArea);
            var fatal = offPlate
                ? $"auto-arrange failed ({ex.GetType().Name}: {ex.Message}) and the model is off-plate " +
                  $"(placed bounds {FormatBounds(bounds!.Value)} vs printable area {FormatBounds(fallbackArea)}); not slicing it into an empty plate."
                : null;
            return new(inputPath,
                fatal ?? $"auto-arrange could not run ({ex.GetType().Name}: {ex.Message}); slicing the original file",
                false, bounds is not null && IsInside(bounds.Value, fallbackArea),
                bounds, fallbackArea, "default 256x256 mm bed", fatal);
        }
    }

    private static string? JoinNote(string? a, string? b)
        => a is null ? b : b is null ? a : a + "; " + b;

    private static ArrangeResult Arrange3mf(
        string inputPath, string workDir, int plate,
        (double MinX, double MaxX, double MinY, double MaxY) area,
        string areaSource, bool forceCentre)
    {
        var (ok, inspection, inspError) = Inspect3mf.Inspect(inputPath, plate);
        if (!ok || inspection?.PlacedBounds is null)
            return new(inputPath,
                $"auto-arrange could not verify placed bounds on plate {plate} " +
                $"({inspError ?? "no placed bounds read"}); slicing the original file — " +
                "an empty-plate result will force-arrange and then fail with exact bounds",
                false, false, null, area, areaSource, null);
        var b = inspection.PlacedBounds.Value;
        if (!FitsSize(b, area))
        {
            var fatal = $"model cannot be auto-arranged onto the plate: placed bounds {FormatBounds(b)} " +
                $"({Fmt(b.MaxX - b.MinX)}x{Fmt(b.MaxY - b.MinY)} mm) exceed the printable area {FormatBounds(area)} " +
                $"({Fmt(area.MaxX - area.MinX)}x{Fmt(area.MaxY - area.MinY)} mm, {areaSource}).";
            return new(inputPath, fatal, false, false, b, area, areaSource, fatal);
        }
        var shift = forceCentre ? ForceCentreShift(b, area) : CentreShift(b, area);
        if (shift is null)
            return new(inputPath,
                forceCentre
                    ? $"forced centre: placed bounds {FormatBounds(b)} are already centred inside printable area {FormatBounds(area)} ({areaSource}); no translation to apply"
                    : null,
                false, IsInside(b, area), b, area, areaSource, null);
        var (dx, dy) = shift.Value;
        var shiftedItems = 0;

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
                            shiftedItems++;
                        }
                    }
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
        // require its placed bounds inside the area. Still
        // off-plate is a FATAL exact-bounds failure — slicing
        // the original would only loop on empty_plate.
        var (vOk, vInsp, vError) = Inspect3mf.Inspect(outPath, plate);
        var after = vOk ? vInsp?.PlacedBounds : null;
        if (shiftedItems == 0 || after is null || !IsInside(after.Value, area))
        {
            try { File.Delete(outPath); } catch { /* best effort */ }
            var fatal = $"auto-arrange did not verify inside the printable area: placed bounds before {FormatBounds(b)}, " +
                $"after {(after is null ? $"unreadable ({vError ?? "no placed bounds"})" : FormatBounds(after.Value))}, " +
                $"printable area {FormatBounds(area)} ({areaSource}), shift {Fmt(dx)}, {Fmt(dy)} mm" +
                (shiftedItems == 0 ? ", and no build item on the selected plate could be translated" : "") +
                "; not slicing the original into an empty plate.";
            return new(inputPath, fatal, false, false, b, area, areaSource, fatal);
        }
        return new(outPath,
            $"auto-arranged onto plate {plate}: placed bounds {FormatBounds(b)} centred on the bed " +
            $"(shift {Fmt(dx)}, {Fmt(dy)} mm; verified bounds {FormatBounds(after.Value)} inside printable area {FormatBounds(area)}, {areaSource}) — " +
            "the slicer CLI does not arrange a placed project itself",
            true, true, after, area, areaSource, null);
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

    private static ArrangeResult ArrangeStl(
        string inputPath, string workDir,
        (double MinX, double MaxX, double MinY, double MaxY) area,
        string areaSource, bool forceCentre)
    {
        var measured = StlBounds(inputPath);
        if (measured is null)
            return new(inputPath,
                "auto-arrange could not verify STL bounds (unreadable or over the size cap); " +
                "slicing the original file — an empty-plate result will force-arrange and then fail with exact bounds",
                false, false, null, area, areaSource, null);
        var (b, minZ) = measured.Value;
        if (!FitsSize(b, area))
        {
            var fatal = $"model cannot be auto-arranged onto the plate: STL bounds {FormatBounds(b)} " +
                $"({Fmt(b.MaxX - b.MinX)}x{Fmt(b.MaxY - b.MinY)} mm) exceed the printable area {FormatBounds(area)} " +
                $"({Fmt(area.MaxX - area.MinX)}x{Fmt(area.MaxY - area.MinY)} mm, {areaSource}).";
            return new(inputPath, fatal, false, false, b, area, areaSource, fatal);
        }
        var shift = forceCentre ? ForceCentreShift(b, area) : CentreShift(b, area);
        var dz = minZ < -Tol ? -minZ : 0;
        if (shift is null && dz == 0)
            return new(inputPath,
                forceCentre
                    ? $"forced centre: STL bounds {FormatBounds(b)} are already centred inside printable area {FormatBounds(area)} ({areaSource}); no translation to apply"
                    : null,
                false, IsInside(b, area), b, area, areaSource, null);
        var (dx, dy) = shift ?? (0, 0);
        var tris = ReadStlTriangles(File.ReadAllBytes(inputPath))!;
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
                        v += (i - 3) % 3 == 0 ? dx : (i - 3) % 3 == 1 ? dy : dz;
                    bw.Write((float)v);
                }
                bw.Write((ushort)0);
            }
        }
        var after = StlBounds(outPath)?.Bounds;
        if (after is null || !IsInside(after.Value, area))
        {
            try { File.Delete(outPath); } catch { /* best effort */ }
            var fatal = $"auto-arrange did not verify inside the printable area: STL bounds before {FormatBounds(b)}, " +
                $"after {(after is null ? "unreadable" : FormatBounds(after.Value))}, printable area {FormatBounds(area)} ({areaSource}), " +
                $"shift {Fmt(dx)}, {Fmt(dy)}, {Fmt(dz)} mm; not slicing the original into an empty plate.";
            return new(inputPath, fatal, false, false, b, area, areaSource, fatal);
        }
        return new(outPath,
            $"auto-arranged onto the bed: STL bounds {FormatBounds(b)} centred (shift {Fmt(dx)}, {Fmt(dy)}, {Fmt(dz)} mm; " +
            $"verified bounds {FormatBounds(after.Value)} inside printable area {FormatBounds(area)}, {areaSource})",
            true, true, after, area, areaSource, null);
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
    public static string FormatBounds((double MinX, double MaxX, double MinY, double MaxY) b)
        => $"{Fmt(b.MinX)}–{Fmt(b.MaxX)} x {Fmt(b.MinY)}–{Fmt(b.MaxY)}";
}
