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
//   - Plate union larger than the bed (Marlena, Dec 12
//     22:40: "plate too big should slice on printer's
//     model, software resize plate to that model"): the
//     plate is resized to the TARGET model bed (P2S/X2D
//     256x256, U1 270x270 — a preset printable_area that
//     mismatches the target model is resized to that bed,
//     in the arrange area and in the job-local printer
//     preset copy SliceEngine hands the slicer), and when
//     the individual objects fit, they are repacked
//     (shelf pack, 90-degree rotation when needed, spacing)
//     onto the target bed in a job-local 3MF and verified
//     inside before slicing. slice_plate_too_big is only
//     terminal after that repack fails. A single object
//     larger than the bed is NEVER silently scaled: the
//     refusal names its size, the scale % that would fit,
//     and any larger shop bed that fits it unscaled.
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
        string AreaSource, string? FatalReason,
        // Terminal failure code (SliceEngine.CodePlateTooBig
        // when the repack could not fit the plate) so the
        // caller reports the named code, not generic prose.
        string? FatalCode = null);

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

    /// <summary>The shop beds by target model: P2S/X2D
    /// 256x256, Snapmaker U1 270x270. Null when the model
    /// names neither (the preset area then governs, as
    /// before). An explicit model token wins over the U1
    /// flag. Pure, harness-pinned.</summary>
    public static (double W, double D, string Label)? TargetBed(string? printerModel, bool isU1 = false)
    {
        var m = (printerModel ?? "").ToLowerInvariant();
        if (m.Contains("x2d")) return (256, 256, "Bambu X2D");
        if (m.Contains("p2s")) return (256, 256, "Bambu P2S");
        if (m.Contains("u1") || m.Contains("snapmaker")) return (270, 270, "Snapmaker U1");
        if (isU1) return (270, 270, "Snapmaker U1");
        return null;
    }

    /// <summary>Resolve the printable area, NEVER null. A
    /// known target model (P2S/X2D/U1) VALIDATES the preset:
    /// a printable_area matching the target bed stands; one
    /// that mismatches (a bigger source plate's preset, a
    /// 256 preset on a 270 U1) is resized to the target bed
    /// and the source says so — slicing on the printer's own
    /// model, never on the source plate's size. No preset
    /// area falls back to the target bed. Unknown target:
    /// the preset's printable_area when readable, else a
    /// fallback from an explicit WxD in the model/preset
    /// name, a known model bed, else 256x256. Pure,
    /// harness-pinned.</summary>
    public static ((double MinX, double MaxX, double MinY, double MaxY) Area, string Source, bool IsFallback)
        ResolvePrintableArea(string? presetJson, string? printerModel, string? presetPathOrName, bool isU1 = false)
    {
        var fromPreset = AuxReach.TryReadPrintableArea(presetJson);
        var target = TargetBed(printerModel, isU1);
        if (target is not null)
        {
            var (tw, td, label) = target.Value;
            if (fromPreset is not null)
            {
                var pw = fromPreset.Value.MaxX - fromPreset.Value.MinX;
                var pd = fromPreset.Value.MaxY - fromPreset.Value.MinY;
                if (Math.Abs(pw - tw) <= 1 && Math.Abs(pd - td) <= 1)
                    return (fromPreset.Value,
                        $"printer preset printable_area (validated against the target {label} bed {Fmt(tw)}x{Fmt(td)} mm)", false);
                return ((0, tw, 0, td),
                    $"target {label} bed {Fmt(tw)}x{Fmt(td)} mm (preset printable_area {Fmt(pw)}x{Fmt(pd)} mm resized to the target model)", false);
            }
            return ((0, tw, 0, td), $"known target {label} bed {Fmt(tw)}x{Fmt(td)} mm", true);
        }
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
            : null;
        if (known is not null)
            return ((0, known.Value.W, 0, known.Value.D),
                $"known {known.Value.Label} bed {Fmt(known.Value.W)}x{Fmt(known.Value.D)} mm", true);
        return ((0, 256, 0, 256), "default 256x256 mm bed", true);
    }

    /// <summary>When the printer preset's printable_area
    /// must be resized to the target model bed before the
    /// slicer sees it (mismatched or missing area on a known
    /// target): the bed + a log note. Null when the preset
    /// already matches, the target is unknown, or the preset
    /// cannot be parsed (then the slicer remains the arbiter
    /// of that preset, as before). Pure.</summary>
    public static (double W, double D, string Note)? PresetResizeNeeded(
        string? presetJson, string? printerModel, bool isU1 = false)
    {
        var target = TargetBed(printerModel, isU1);
        if (target is null || string.IsNullOrWhiteSpace(presetJson)) return null;
        try
        {
            if (JsonNode.Parse(presetJson!)?.AsObject() is null) return null;
        }
        catch { return null; }
        var (tw, td, label) = target.Value;
        var fromPreset = AuxReach.TryReadPrintableArea(presetJson);
        if (fromPreset is not null)
        {
            var pw = fromPreset.Value.MaxX - fromPreset.Value.MinX;
            var pd = fromPreset.Value.MaxY - fromPreset.Value.MinY;
            if (Math.Abs(pw - tw) <= 1 && Math.Abs(pd - td) <= 1) return null;
            return (tw, td,
                $"printer preset printable_area {Fmt(pw)}x{Fmt(pd)} mm does not match the target {label} bed; " +
                $"resized to {Fmt(tw)}x{Fmt(td)} mm in the job-local preset copy");
        }
        return (tw, td,
            $"printer preset carries no printable_area; set to the target {label} bed {Fmt(tw)}x{Fmt(td)} mm in the job-local preset copy");
    }

    /// <summary>Rewrite a printer preset JSON with
    /// printable_area resized to W x D at the origin,
    /// preserving the entry form (strings stay "256x0",
    /// arrays stay [256, 0]; a missing area is added in
    /// string form). Every other key untouched. Null when
    /// the preset is not a JSON object. Pure.</summary>
    public static string? ResizePrintableArea(string presetJson, double w, double d)
    {
        try
        {
            var root = JsonNode.Parse(presetJson)?.AsObject();
            if (root is null) return null;
            var stringForm = true;
            if (root.TryGetPropertyValue("printable_area", out var existing)
                && existing is JsonArray arr && arr.Count > 0
                && arr[0] is JsonArray)
                stringForm = false;
            root["printable_area"] = stringForm
                ? new JsonArray($"0x0", $"{Fmt(w)}x0", $"{Fmt(w)}x{Fmt(d)}", $"0x{Fmt(d)}")
                : new JsonArray(
                    new JsonArray(JsonValue.Create(0.0), JsonValue.Create(0.0)),
                    new JsonArray(JsonValue.Create(w), JsonValue.Create(0.0)),
                    new JsonArray(JsonValue.Create(w), JsonValue.Create(d)),
                    new JsonArray(JsonValue.Create(0.0), JsonValue.Create(d)));
            return root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        }
        catch { return null; }
    }

    /// <summary>One shelf-pack placement: item index, its
    /// min corner in the area frame, whether it was rotated
    /// 90 degrees, and its placed footprint.</summary>
    public sealed record PackPlacement(int Index, double MinX, double MinY, bool Rotated, double W, double D);

    /// <summary>Shelf-pack footprints onto the area: rows
    /// left-to-right, tallest first, 90-degree rotation when
    /// an item fits a shelf/bed only rotated (or packs
    /// better rotated). Tries several orderings and spacings
    /// (largest spacing that still packs wins) and centres
    /// the packed block in the area. Null when no ordering
    /// packs every item — the caller then refuses with the
    /// exact sizes; nothing is ever scaled. Pure,
    /// harness-pinned.</summary>
    public static (List<PackPlacement> Placements, double Spacing)? TryShelfPack(
        IReadOnlyList<(double W, double D)> sizes,
        (double MinX, double MaxX, double MinY, double MaxY) area)
    {
        var bedW = area.MaxX - area.MinX;
        var bedD = area.MaxY - area.MinY;
        if (sizes.Count == 0 || bedW <= 0 || bedD <= 0) return null;
        foreach (var (w, d) in sizes)
        {
            if (w <= 0 || d <= 0) return null;
            var fits = (w <= bedW + Tol && d <= bedD + Tol)
                       || (d <= bedW + Tol && w <= bedD + Tol);
            if (!fits) return null;
        }
        var orderings = new List<int[]>
        {
            sizes.Select((s, i) => i).OrderByDescending(i => Math.Max(sizes[i].W, sizes[i].D)).ToArray(),
            sizes.Select((s, i) => i).OrderByDescending(i => sizes[i].W * sizes[i].D).ToArray(),
            sizes.Select((s, i) => i).OrderByDescending(i => sizes[i].D).ToArray(),
            sizes.Select((s, i) => i).OrderByDescending(i => sizes[i].W).ToArray(),
            sizes.Select((s, i) => i).ToArray(),
        };
        foreach (var spacing in new[] { 3.0, 2.0, 1.0, 0.5 })
        foreach (var order in orderings)
        foreach (var rotateFirst in new[] { false, true })
        {
            var placed = ShelfPackOnce(sizes, order, bedW, bedD, spacing, rotateFirst);
            if (placed is null) continue;
            // Centre the packed block in the area.
            var usedW = placed.Max(p => p.MinX + p.W);
            var usedD = placed.Max(p => p.MinY + p.D);
            var offX = area.MinX + Math.Max(0, (bedW - usedW) / 2);
            var offY = area.MinY + Math.Max(0, (bedD - usedD) / 2);
            return (placed.Select(p => p with { MinX = p.MinX + offX, MinY = p.MinY + offY }).ToList(), spacing);
        }
        return null;
    }

    private static List<PackPlacement>? ShelfPackOnce(
        IReadOnlyList<(double W, double D)> sizes, int[] order,
        double bedW, double bedD, double spacing, bool rotateFirst)
    {
        var placed = new List<PackPlacement>();
        double shelfY = 0, shelfH = 0, cursorX = 0;
        foreach (var i in order)
        {
            var (w, d) = sizes[i];
            // Orientation candidates in preference order; an
            // item that only fits the bed rotated must rotate.
            var candidates = new List<(double W, double D, bool Rot)>();
            var asIs = (W: w, D: d, Rot: false);
            var rot = (W: d, D: w, Rot: true);
            if (rotateFirst && w != d) { candidates.Add(rot); candidates.Add(asIs); }
            else { candidates.Add(asIs); if (w != d) candidates.Add(rot); }
            candidates = candidates
                .Where(c => c.W <= bedW + Tol && c.D <= bedD + Tol).ToList();
            if (candidates.Count == 0) return null;
            var done = false;
            foreach (var c in candidates)
            {
                if (cursorX + c.W <= bedW + Tol && shelfY + Math.Max(shelfH, c.D) <= bedD + Tol)
                {
                    placed.Add(new PackPlacement(i, cursorX, shelfY, c.Rot, c.W, c.D));
                    cursorX += c.W + spacing;
                    shelfH = Math.Max(shelfH, c.D);
                    done = true;
                    break;
                }
            }
            if (done) continue;
            // New shelf below the current one.
            var nextY = shelfY + shelfH + (shelfH > 0 ? spacing : 0);
            foreach (var c in candidates)
            {
                if (c.W <= bedW + Tol && nextY + c.D <= bedD + Tol)
                {
                    placed.Add(new PackPlacement(i, 0, nextY, c.Rot, c.W, c.D));
                    shelfY = nextY;
                    shelfH = c.D;
                    cursorX = c.W + spacing;
                    done = true;
                    break;
                }
            }
            if (!done) return null;
        }
        return placed;
    }

    /// <summary>The uniform scale % at which these footprints
    /// would shelf-pack onto the area (binary search on the
    /// packer; 100 when they already pack). Reported in the
    /// refusal only — never applied. Pure.</summary>
    public static double ScalePercentThatWouldPack(
        IReadOnlyList<(double W, double D)> sizes,
        (double MinX, double MaxX, double MinY, double MaxY) area)
    {
        if (TryShelfPack(sizes, area) is not null) return 100;
        double lo = 1, hi = 100;
        for (var i = 0; i < 24; i++)
        {
            var mid = (lo + hi) / 2;
            var scaled = sizes.Select(s => (s.W * mid / 100, s.D * mid / 100)).ToList();
            if (TryShelfPack(scaled, area) is not null) lo = mid;
            else hi = mid;
        }
        return lo;
    }

    /// <summary>Exact too-big wording shared by the 3MF/STL
    /// refusals: size vs bed, the scale % that would fit
    /// (never applied), and a larger shop bed that fits it
    /// unscaled when one exists. Pure.</summary>
    public static string TooBigDetail(
        double w, double d,
        (double MinX, double MaxX, double MinY, double MaxY) area, string areaSource)
    {
        var bedW = area.MaxX - area.MinX;
        var bedD = area.MaxY - area.MinY;
        var scale = Math.Max(
            Math.Min(bedW / w, bedD / d),
            Math.Min(bedW / d, bedD / w)) * 100;
        var shift = "";
        if ((bedW < 270 || bedD < 270)
            && ((w <= 270 + Tol && d <= 270 + Tol) || (d <= 270 + Tol && w <= 270 + Tol)))
            shift = " Shift candidate: the Snapmaker U1 (270x270 mm bed) fits it unscaled.";
        return $"{Fmt(w)}x{Fmt(d)} mm does not fit the {Fmt(bedW)}x{Fmt(bedD)} mm target bed ({areaSource}) " +
               $"in either orientation; scaling to {scale.ToString("0.#", CultureInfo.InvariantCulture)}% would fit, " +
               $"but the model is never silently scaled.{shift}";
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
                : source.Contains("resized to the target model")
                    ? $"auto-arrange: plate resized to the target model — {source}"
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
            if (ext == ".3mf" && plate <= 0)
            {
                // Slice-all (plate 0): arrange/repack EVERY
                // plate onto the target bed, chaining job-local
                // copies — resizing only plate 1 would leave
                // the rest at the source plate's size.
                var (countOk, countInsp, _) = Inspect3mf.Inspect(inputPath, 1);
                var plateCount = countOk && countInsp is not null ? countInsp.PlateCount : 1;
                if (plateCount <= 1)
                {
                    result = Arrange3mf(inputPath, workDir, 1, a, source, forceCentre);
                }
                else
                {
                    var current = inputPath;
                    string? notes = null;
                    ArrangeResult? last = null;
                    for (var pl = 1; pl <= plateCount; pl++)
                    {
                        last = Arrange3mf(current, Path.Combine(workDir, $"plate-{pl}"),
                            pl, a, source, forceCentre);
                        notes = JoinNote(notes, last.Note);
                        if (last.FatalReason is not null)
                            return last with { Note = JoinNote(prefix, notes) };
                        current = last.Path;
                    }
                    result = last! with
                    {
                        Path = current,
                        Note = JoinNote($"all {plateCount} plates arranged onto the target bed", notes),
                        Arranged = !string.Equals(current, inputPath, StringComparison.Ordinal),
                    };
                }
            }
            else if (ext == ".3mf")
                result = Arrange3mf(inputPath, workDir, plate, a, source, forceCentre);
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
            return Repack3mf(inputPath, workDir, plate, area, areaSource, b);
        var shift = forceCentre ? ForceCentreShift(b, area) : CentreShift(b, area);
        if (shift is null)
            return new(inputPath,
                forceCentre
                    ? $"forced centre: placed bounds {FormatBounds(b)} are already centred inside printable area {FormatBounds(area)} ({areaSource}); no translation to apply"
                    : null,
                false, IsInside(b, area), b, area, areaSource, null);
        var (dx, dy) = shift.Value;
        // Selected plate's build items (exact instance mapping
        // when the config names them; every item for a bare /
        // single plate). Translation is t[9]/t[10] in the 3MF
        // transform — t[3]/t[7] are shear terms.
        var (items, itemsError) = Inspect3mf.ReadBuildItemBounds(inputPath, plate);
        Dictionary<int, double[]> newTransforms;
        Dictionary<(string, int), double[]> assembleTransforms;
        if (items is not null && items.Count > 0)
        {
            newTransforms = items.ToDictionary(it => it.Index, it =>
            {
                var t = (double[])it.Transform.Clone();
                t[9] += dx; t[10] += dy;
                return t;
            });
            assembleTransforms = items
                .Where(it => it.InstanceId is not null)
                .GroupBy(it => (it.ObjectId, it.InstanceId!.Value))
                .ToDictionary(g => g.Key, g => newTransforms[g.First().Index]);
        }
        else
        {
            // Bounds verified from plate json but items not
            // identifiable (multi-plate, no instances): shift
            // every build item by the same delta — relative
            // plate layout is preserved, as before.
            var all = ReadAllBuildTransforms(inputPath);
            if (all is null || all.Count == 0)
            {
                var fatal = $"auto-arrange cannot translate plate {plate}: placed bounds {FormatBounds(b)} " +
                    $"vs printable area {FormatBounds(area)} ({areaSource}), and no build item could be read " +
                    $"({itemsError ?? "no build items"}); not slicing the original into an empty plate.";
                return new(inputPath, fatal, false, false, b, area, areaSource, fatal);
            }
            newTransforms = all.ToDictionary(kv => kv.Key, kv =>
            {
                var t = (double[])kv.Value.Clone();
                t[9] += dx; t[10] += dy;
                return t;
            });
            assembleTransforms = new Dictionary<(string, int), double[]>();
        }
        Directory.CreateDirectory(workDir);
        var outPath = Path.Combine(workDir, "auto-arranged.3mf");
        WriteTransformedCopy(inputPath, outPath, plate, newTransforms, assembleTransforms,
            plateJson => ShiftPlateJson(plateJson, dx, dy), resizeProjectArea: null);

        // Verify before trusting it: re-inspect the copy and
        // require its placed bounds inside the area. Still
        // off-plate is a FATAL exact-bounds failure — slicing
        // the original would only loop on empty_plate.
        var (vOk, vInsp, vError) = Inspect3mf.Inspect(outPath, plate);
        var after = vOk ? vInsp?.PlacedBounds : null;
        if (after is null || !IsInside(after.Value, area))
        {
            try { File.Delete(outPath); } catch { /* best effort */ }
            var fatal = $"auto-arrange did not verify inside the printable area: placed bounds before {FormatBounds(b)}, " +
                $"after {(after is null ? $"unreadable ({vError ?? "no placed bounds"})" : FormatBounds(after.Value))}, " +
                $"printable area {FormatBounds(area)} ({areaSource}), shift {Fmt(dx)}, {Fmt(dy)} mm; " +
                "not slicing the original into an empty plate.";
            return new(inputPath, fatal, false, false, b, area, areaSource, fatal);
        }
        return new(outPath,
            $"auto-arranged onto plate {plate}: placed bounds {FormatBounds(b)} centred on the bed " +
            $"(shift {Fmt(dx)}, {Fmt(dy)} mm; verified bounds {FormatBounds(after.Value)} inside printable area {FormatBounds(area)}, {areaSource}) — " +
            "the slicer CLI does not arrange a placed project itself",
            true, true, after, area, areaSource, null);
    }

    /// <summary>Plate union larger than the target bed: repack
    /// the individual build items onto the target bed (shelf
    /// pack, 90-degree rotation when needed) in a job-local
    /// copy, resize the file's project printable_area to the
    /// target bed, and verify every item inside before
    /// slicing. slice_plate_too_big is terminal ONLY here,
    /// after the repack fails, with the exact sizes, the
    /// scale % that would fit (never applied), and any larger
    /// shop bed that fits unscaled.</summary>
    private static ArrangeResult Repack3mf(
        string inputPath, string workDir, int plate,
        (double MinX, double MaxX, double MinY, double MaxY) area,
        string areaSource,
        (double MinX, double MaxX, double MinY, double MaxY) union)
    {
        var bedW = area.MaxX - area.MinX;
        var bedD = area.MaxY - area.MinY;
        ArrangeResult TooBig(string detail) =>
            new(inputPath, detail, false, false, union, area, areaSource, detail,
                FatalCode: SliceEngine.CodePlateTooBig);
        var unionW = union.MaxX - union.MinX;
        var unionD = union.MaxY - union.MinY;
        var (items, itemsError) = Inspect3mf.ReadBuildItemBounds(inputPath, plate);
        if (items is null || items.Count == 0)
            return TooBig(
                $"plate {plate} cannot be resized onto the target bed: placed union {FormatBounds(union)} " +
                $"({Fmt(unionW)}x{Fmt(unionD)} mm) exceeds the {Fmt(bedW)}x{Fmt(bedD)} mm target bed ({areaSource}), " +
                $"and its individual objects cannot be identified for repacking ({itemsError ?? "no build items read"}). " +
                TooBigDetail(unionW, unionD, area, areaSource));
        // Per-item footprints in the plate frame. World bounds
        // carry the plate-grid offset on plates past 1; derive
        // it from the model union vs the inspected (plate-
        // frame) union so repacked world positions land back
        // in the same plate cell.
        var modelMinX = items.Min(it => it.Bounds.MinX);
        var modelMinY = items.Min(it => it.Bounds.MinY);
        var offsetX = plate <= 1 ? 0 : modelMinX - union.MinX;
        var offsetY = plate <= 1 ? 0 : modelMinY - union.MinY;
        var sizes = items
            .Select(it => (W: it.Bounds.MaxX - it.Bounds.MinX, D: it.Bounds.MaxY - it.Bounds.MinY))
            .ToList();
        for (var i = 0; i < items.Count; i++)
        {
            var (w, d) = sizes[i];
            var fits = (w <= bedW + Tol && d <= bedD + Tol)
                       || (d <= bedW + Tol && w <= bedD + Tol);
            if (!fits)
                return TooBig(
                    $"plate {plate} cannot be resized onto the target bed: object {items[i].ObjectId} " +
                    $"(placed bounds {FormatBounds((items[i].Bounds.MinX - offsetX, items[i].Bounds.MaxX - offsetX, items[i].Bounds.MinY - offsetY, items[i].Bounds.MaxY - offsetY))}) " +
                    $"is a single object larger than the bed — {TooBigDetail(w, d, area, areaSource)} " +
                    $"Plate union was {Fmt(unionW)}x{Fmt(unionD)} mm across {items.Count} object(s).");
        }
        var pack = TryShelfPack(sizes, area);
        if (pack is null)
        {
            var scale = ScalePercentThatWouldPack(sizes, area);
            var sizeList = string.Join(", ", sizes.Take(8).Select(s => $"{Fmt(s.W)}x{Fmt(s.D)}"))
                + (sizes.Count > 8 ? $", … ({sizes.Count} objects)" : "");
            return TooBig(
                $"plate {plate} cannot be resized onto the target bed: its {items.Count} object(s) ({sizeList} mm; " +
                $"placed union {Fmt(unionW)}x{Fmt(unionD)} mm) do not shelf-pack onto the {Fmt(bedW)}x{Fmt(bedD)} mm " +
                $"target bed ({areaSource}) in either orientation; scaling every object to " +
                $"{scale.ToString("0.#", CultureInfo.InvariantCulture)}% would pack, but models are never silently scaled. " +
                "Split the plate or shift it to a larger-bed printer.");
        }
        var (placements, spacing) = pack.Value;
        var newTransforms = new Dictionary<int, double[]>();
        var placedBounds = new Dictionary<int, (double MinX, double MaxX, double MinY, double MaxY)>();
        var rotated = 0;
        foreach (var placement in placements)
        {
            var item = items[placement.Index];
            var t = (double[])item.Transform.Clone();
            if (placement.Rotated)
            {
                // Rotate 90 degrees about Z: new linear rows
                // are (-old row1, old row0, old row2). Z and
                // scale are untouched — footprint only.
                var r0 = new[] { -t[3], -t[4], -t[5] };
                var r1 = new[] { t[0], t[1], t[2] };
                t[0] = r0[0]; t[1] = r0[1]; t[2] = r0[2];
                t[3] = r1[0]; t[4] = r1[1]; t[5] = r1[2];
                rotated++;
            }
            // Object-local bounds under the (possibly rotated)
            // linear part: recover them from the placed bounds
            // by removing the old translation, rotating the
            // footprint, then set translation so the placed
            // min corner is the pack position (+ plate offset).
            // Exact for axis-aligned footprints, which is what
            // the packer placed; verification below re-reads
            // the real geometry from the written copy.
            t[9] = placement.MinX + offsetX - LocalMinX(item, placement.Rotated);
            t[10] = placement.MinY + offsetY - LocalMinY(item, placement.Rotated);
            newTransforms[item.Index] = t;
            placedBounds[item.Index] = (placement.MinX, placement.MinX + placement.W,
                placement.MinY, placement.MinY + placement.D);
        }
        var assembleTransforms = items
            .Where(it => it.InstanceId is not null)
            .GroupBy(it => (it.ObjectId, it.InstanceId!.Value))
            .ToDictionary(g => g.Key, g => newTransforms[g.First().Index]);
        Directory.CreateDirectory(workDir);
        var outPath = Path.Combine(workDir, "auto-arranged.3mf");
        WriteTransformedCopy(inputPath, outPath, plate, newTransforms, assembleTransforms,
            plateJson => RewritePlateJson(plateJson, items, placedBounds),
            resizeProjectArea: (area.MaxX, area.MaxY - area.MinY, area.MinY));

        // Verify from the written copy's real geometry (not
        // the rewritten plate json): every repacked item
        // inside the target area, union inside.
        var (vItems, vError) = Inspect3mf.ReadBuildItemBounds(outPath, plate);
        (double MinX, double MaxX, double MinY, double MaxY)? after = null;
        var verified = false;
        if (vItems is not null && vItems.Count == items.Count)
        {
            double minX = double.MaxValue, maxX = double.MinValue;
            double minY = double.MaxValue, maxY = double.MinValue;
            verified = true;
            foreach (var v in vItems)
            {
                var vb = (MinX: v.Bounds.MinX - offsetX, MaxX: v.Bounds.MaxX - offsetX,
                          MinY: v.Bounds.MinY - offsetY, MaxY: v.Bounds.MaxY - offsetY);
                if (!IsInside(vb, area)) verified = false;
                minX = Math.Min(minX, vb.MinX); maxX = Math.Max(maxX, vb.MaxX);
                minY = Math.Min(minY, vb.MinY); maxY = Math.Max(maxY, vb.MaxY);
            }
            after = (minX, maxX, minY, maxY);
            verified = verified && IsInside(after.Value, area);
        }
        if (!verified || after is null)
        {
            try { File.Delete(outPath); } catch { /* best effort */ }
            return TooBig(
                $"plate {plate} repack onto the {Fmt(bedW)}x{Fmt(bedD)} mm target bed ({areaSource}) did not verify inside: " +
                $"placed union before {FormatBounds(union)} ({Fmt(unionW)}x{Fmt(unionD)} mm), after " +
                $"{(after is null ? $"unreadable ({vError ?? "no build items"})" : FormatBounds(after.Value))}; " +
                "not slicing the oversize plate. " + TooBigDetail(unionW, unionD, area, areaSource));
        }
        return new(outPath,
            $"plate {plate} resized to the target model and repacked: placed union {FormatBounds(union)} " +
            $"({Fmt(unionW)}x{Fmt(unionD)} mm) exceeded the {Fmt(bedW)}x{Fmt(bedD)} mm target bed ({areaSource}); " +
            $"{items.Count} object(s) shelf-packed onto it ({Fmt(spacing)} mm spacing" +
            $"{(rotated > 0 ? $", {rotated} rotated 90 degrees" : "")}, no scaling; " +
            $"verified bounds {FormatBounds(after.Value)} inside printable area {FormatBounds(area)})",
            true, true, after, area, areaSource, null);
    }

    // Placed min corner of an item with its translation
    // removed (and footprint rotated when requested): the
    // value the new translation must offset from. Derived
    // from the item's placed bounds + old transform: with
    // translation zeroed, min = placedMin - oldTranslation
    // for the unrotated case; rotated, the footprint's min
    // corner maps (x, y) -> (-y, x), so the rotated local
    // min is (-localMaxY, localMinX) where local bounds are
    // placed bounds minus old translation. This holds when
    // the linear part is axis-aligned (identity/rotation/
    // scale — the placed-project norm); the post-write
    // verification re-reads real geometry and refuses the
    // copy if it does not verify inside.
    private static double LocalMinX(Inspect3mf.BuildItemBounds item, bool rotated)
    {
        var localMinX = item.Bounds.MinX - item.Transform[9];
        var localMaxY = item.Bounds.MaxY - item.Transform[10];
        return rotated ? -localMaxY : localMinX;
    }

    private static double LocalMinY(Inspect3mf.BuildItemBounds item, bool rotated)
    {
        var localMinX = item.Bounds.MinX - item.Transform[9];
        var localMinY = item.Bounds.MinY - item.Transform[10];
        return rotated ? localMinX : localMinY;
    }

    /// <summary>Every build item's transform by index, or
    /// null when the root model cannot be read.</summary>
    private static Dictionary<int, double[]>? ReadAllBuildTransforms(string inputPath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(inputPath);
            var entry = zip.GetEntry("3D/3dmodel.model");
            if (entry is null || entry.Length > 64L * 1024 * 1024) return null;
            using var stream = entry.Open();
            var doc = XDocument.Load(stream);
            XNamespace ns = doc.Root?.Name.Namespace ?? XNamespace.None;
            var build = doc.Root?.Element(ns + "build");
            if (build is null) return null;
            var result = new Dictionary<int, double[]>();
            var index = 0;
            foreach (var item in build.Elements(ns + "item"))
            {
                if ((item.Attribute("objectid")?.Value ?? "").Length == 0) continue;
                result[index++] = ParseTransform(item.Attribute("transform")?.Value)
                    ?? new[] { 1.0, 0, 0, 0, 1, 0, 0, 0, 1, 0, 0, 0 };
            }
            return result;
        }
        catch { return null; }
    }

    /// <summary>Write a job-local 3MF copy with new build-item
    /// transforms (by build index), matching assemble_item
    /// transforms in model_settings.config, the selected
    /// plate's plate_N.json rewritten by the caller, and —
    /// for a resized plate — the project printable_area set
    /// to the target bed. Everything else (meshes, filaments,
    /// plate settings, other plates) is copied byte for byte;
    /// the original library file is never modified.</summary>
    private static void WriteTransformedCopy(
        string inputPath, string outPath, int plate,
        Dictionary<int, double[]> newTransforms,
        Dictionary<(string ObjectId, int InstanceId), double[]> assembleTransforms,
        Func<string, string?> rewritePlateJson,
        (double W, double D, double MinY)? resizeProjectArea)
    {
        using var src = ZipFile.OpenRead(inputPath);
        using var dst = ZipFile.Open(outPath, ZipArchiveMode.Create);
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
                    var index = 0;
                    foreach (var item in build.Elements(ns + "item"))
                    {
                        if ((item.Attribute("objectid")?.Value ?? "").Length == 0) continue;
                        if (newTransforms.TryGetValue(index, out var t))
                            item.SetAttributeValue("transform", FormatTransform(t));
                        index++;
                    }
                }
                using var writer = new StreamWriter(outStream, new UTF8Encoding(false));
                doc.Save(writer);
            }
            else if (string.Equals(entry.FullName, "Metadata/model_settings.config",
                         StringComparison.OrdinalIgnoreCase)
                     && assembleTransforms.Count > 0
                     && entry.Length <= Inspect3mf.MaxConfigBytes)
            {
                var doc = XDocument.Load(inStream);
                foreach (var assemble in doc.Descendants("assemble_item"))
                {
                    // Instance items only; volume_id items are
                    // sub-parts in the object's own frame.
                    if (assemble.Attribute("volume_id") is not null) continue;
                    var objectId = assemble.Attribute("object_id")?.Value ?? "";
                    if (!int.TryParse(assemble.Attribute("instance_id")?.Value, out var instanceId))
                        continue;
                    if (assembleTransforms.TryGetValue((objectId, instanceId), out var t))
                        assemble.SetAttributeValue("transform", FormatTransform(t));
                }
                using var writer = new StreamWriter(outStream, new UTF8Encoding(false));
                doc.Save(writer);
            }
            else if (string.Equals(entry.FullName, $"Metadata/plate_{plate}.json",
                         StringComparison.OrdinalIgnoreCase))
            {
                using var reader = new StreamReader(inStream, Encoding.UTF8);
                var text = reader.ReadToEnd();
                var rewritten = rewritePlateJson(text) ?? text;
                var bytes = Encoding.UTF8.GetBytes(rewritten);
                outStream.Write(bytes, 0, bytes.Length);
            }
            else if (resizeProjectArea is not null
                     && string.Equals(entry.FullName, "Metadata/project_settings.config",
                         StringComparison.OrdinalIgnoreCase)
                     && entry.Length <= Inspect3mf.MaxConfigBytes)
            {
                using var reader = new StreamReader(inStream, Encoding.UTF8);
                var text = reader.ReadToEnd();
                var resized = ResizeProjectPrintableArea(text, resizeProjectArea.Value);
                var bytes = Encoding.UTF8.GetBytes(resized ?? text);
                outStream.Write(bytes, 0, bytes.Length);
            }
            else
            {
                inStream.CopyTo(outStream);
            }
        }
    }

    private static string FormatTransform(double[] t)
        => string.Join(" ", t.Select(v => v.ToString("R", CultureInfo.InvariantCulture)));

    /// <summary>Set a project_settings.config printable_area
    /// (when the file carries one) to the target bed, so the
    /// resized plate in the file matches the printer model
    /// being sliced for. Null when the config is not JSON or
    /// carries no printable_area (the printer preset then
    /// governs, as before).</summary>
    private static string? ResizeProjectPrintableArea(
        string text, (double W, double D, double MinY) bed)
    {
        try
        {
            var root = JsonNode.Parse(text)?.AsObject();
            if (root is null || !root.ContainsKey("printable_area")) return null;
            var maxY = bed.MinY + bed.D;
            root["printable_area"] = new JsonArray(
                $"0x{Fmt(bed.MinY)}", $"{Fmt(bed.W)}x{Fmt(bed.MinY)}",
                $"{Fmt(bed.W)}x{Fmt(maxY)}", $"0x{Fmt(maxY)}");
            return root.ToJsonString();
        }
        catch { return null; }
    }

    /// <summary>Rewrite plate_N.json after a repack: bbox_all
    /// is the repacked union; bbox_objects entries are matched
    /// to items by identify_id when present, else by order
    /// when the counts match, else dropped (stale per-object
    /// bounds must not survive; membership lives in
    /// model_settings).</summary>
    private static string? RewritePlateJson(
        string text, List<Inspect3mf.BuildItemBounds> items,
        Dictionary<int, (double MinX, double MaxX, double MinY, double MaxY)> placedBounds)
    {
        try
        {
            var root = JsonNode.Parse(text)?.AsObject();
            if (root is null) return null;
            var union = placedBounds.Values.Aggregate((a, b) => (
                Math.Min(a.MinX, b.MinX), Math.Max(a.MaxX, b.MaxX),
                Math.Min(a.MinY, b.MinY), Math.Max(a.MaxY, b.MaxY)));
            root["bbox_all"] = new JsonArray(union.MinX, union.MinY, union.MaxX, union.MaxY);
            if (root["bbox_objects"] is JsonArray objs)
            {
                var byIdentify = items
                    .Where(it => !string.IsNullOrWhiteSpace(it.IdentifyId))
                    .GroupBy(it => it.IdentifyId!)
                    .ToDictionary(g => g.Key, g => placedBounds[g.First().Index]);
                var rewritten = new JsonArray();
                var order = 0;
                foreach (var o in objs)
                {
                    if (o is not JsonObject obj) continue;
                    var id = obj["id"]?.ToString() ?? "";
                    (double MinX, double MaxX, double MinY, double MaxY)? bbox = null;
                    if (byIdentify.TryGetValue(id, out var byId)) bbox = byId;
                    else if (objs.Count == items.Count && order < items.Count)
                        bbox = placedBounds[items[order].Index];
                    order++;
                    if (bbox is null) continue;
                    obj["bbox"] = new JsonArray(bbox.Value.MinX, bbox.Value.MinY, bbox.Value.MaxX, bbox.Value.MaxY);
                    rewritten.Add(obj.DeepClone());
                }
                root["bbox_objects"] = rewritten;
            }
            return root.ToJsonString();
        }
        catch { return null; }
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
        var rotateStl = false;
        if (!FitsSize(b, area))
        {
            // A single STL mesh that fits only rotated 90
            // degrees is rotated (footprint only, no scaling)
            // and centred; anything larger is terminal here
            // with the exact scale/shift detail.
            var rotatedBounds = (-b.MaxY, -b.MinY, b.MinX, b.MaxX);
            if (FitsSize(rotatedBounds, area))
            {
                rotateStl = true;
                b = rotatedBounds;
            }
            else
            {
                var fatal = $"model cannot be resized onto the target bed: STL bounds {FormatBounds(b)} — " +
                    TooBigDetail(b.MaxX - b.MinX, b.MaxY - b.MinY, area, areaSource);
                return new(inputPath, fatal, false, false, b, area, areaSource, fatal,
                    FatalCode: SliceEngine.CodePlateTooBig);
            }
        }
        var shift = (forceCentre || rotateStl) ? ForceCentreShift(b, area) : CentreShift(b, area);
        var dz = minZ < -Tol ? -minZ : 0;
        if (shift is null && dz == 0 && !rotateStl)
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
                    if (rotateStl && i >= 3)
                    {
                        var axis = (i - 3) % 3;
                        var baseIdx = i - axis;
                        v = axis == 0 ? -t[baseIdx + 1] : axis == 1 ? t[baseIdx] : t[i];
                    }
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
            $"auto-arranged onto the bed: STL bounds {FormatBounds(b)} centred{(rotateStl ? " after a 90-degree rotation to fit the target bed (no scaling)" : "")} (shift {Fmt(dx)}, {Fmt(dy)}, {Fmt(dz)} mm; " +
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
