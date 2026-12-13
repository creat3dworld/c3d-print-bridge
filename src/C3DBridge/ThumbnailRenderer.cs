// C3D Print Bridge — toolpath thumbnail renderer (2026.1128.1774-bridge-slice-service).
//
// Our own code, written from the behavior described in
// ~/workspace/allmyprinters-research/code-analysis-2026-11-29.md
// §2.1 — NOT copied from the AllMyPrinters slicer (AGPL-3.0)
// or any other source. What it does: parse sliced G-code
// into a compact per-layer polyline preview (PSV3), render
// it with a Z-buffer rasterizer into a model picture
// (PNG + QOI), and inject the PNG into the G-code header
// as a `; thumbnail begin` block, the way OrcaSlicer does —
// so every slice carries an image of what it is, for the
// dashboard job card.
//
// Why hand-rolled encoders: the bridge targets
// net8.0-windows but the harness must run on Linux, where
// System.Drawing is not available. PNG (zlib via
// System.IO.Compression) and QOI (a deliberately tiny
// format) are both encodable by hand. JPG and WebP are
// explicitly OUT of v1: there is no hand-rolled JPEG or
// WebP encoder here, and a preset asking JPG gets PNG
// instead (the response says so).
//
// HARD RULES:
//  - Streaming parse, never load the whole file: a 40 MB
//    G-code file is read line by line. Total stored points
//    are capped (1,000,000) so a pathological file cannot
//    OOM the bridge; beyond the cap the preview is marked
//    Truncated and the render uses what it has.
//  - Never invent a color: per-tool colors come from the
//    file's own header (filament_colour via filament_map);
//    no header colour = default orange #FF6A14 (the
//    analysis's default), and the default is the renderer's
//    own, never presented as the file's color.
//  - The thumbnail block is comments only (`; `-prefixed),
//    so VerifyGcode and GcodeFileParser are unaffected.
//  - This file never starts a print, never touches a
//    printer, never calls the network.

using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace C3DBridge;

public static class ThumbnailRenderer
{
    public const int DefaultSize = 300;
    // U1 THUMBNAILS (2026.1211.2015): sizes the U1 /
    // Moonraker actually read — 32+300 for Moonraker
    // metadata, 48 for the U1 touchscreen. Always rendered
    // and injected, whatever the process preset lists:
    // a preset with no/partial "thumbnails" (or a plate-
    // cache hit with no process.json at all) used to yield
    // only the slicer's own 300 block, and the U1 showed
    // the generic file icon — no picture of the print.
    public static readonly int[] RequiredSizes = { 32, 48, 300 };
    public static List<ThumbnailSpec> RequiredSpecs()
        => RequiredSizes.Select(s => new ThumbnailSpec(s, "png")).ToList();
    public static List<ThumbnailSpec> WithRequired(IEnumerable<ThumbnailSpec> specs)
    {
        var outList = new List<ThumbnailSpec>();
        foreach (var s in specs.Concat(RequiredSpecs()))
            if (!outList.Any(o => o.Size == s.Size && o.Format == s.Format))
                outList.Add(s);
        return outList.Take(MaxThumbnailSpecs).ToList();
    }
    public const int MaxPoints = 1_000_000;
    public const int MaxThumbnailSpecs = 8;
    public const string FallbackColorHex = "FF6A14";

    /// <summary>Feature category of a toolpath run, from the
    /// slicer's `;TYPE:` / `; FEATURE:` comments. Only
    /// OuterWall and Solid are drawn — infill and supports
    /// are skipped for the picture.</summary>
    public enum FeatureCategory : byte
    {
        Other = 0,
        OuterWall = 1,
        InnerWall = 2,
        Support = 3,
        BrimSkirt = 4,
        Solid = 5,
        Infill = 6,
    }

    /// <summary>One run of connected extruding moves on one
    /// layer: the simplified points (model mm), the feature
    /// category, the filament (tool) index, the layer index,
    /// and the layer Z.</summary>
    public sealed record Polyline(
        IReadOnlyList<(float X, float Y)> Points,
        FeatureCategory Category, int Filament, int Layer, float Z);

    /// <summary>One layer of the preview: its Z and its
    /// polylines.</summary>
    public sealed record PreviewLayer(float Z, IReadOnlyList<Polyline> Polylines);

    /// <summary>The parsed preview: per-layer polylines plus
    /// the header/footer facts the parse saw (filament map,
    /// colors, types, nozzle, per-filament grams, totals).
    /// Truncated is true when the point cap stopped the
    /// parse early — the render uses what it has.</summary>
    public sealed record Preview(
        IReadOnlyList<PreviewLayer> Layers,
        IReadOnlyList<int> FilamentMap,
        IReadOnlyList<string> FilamentColours,
        IReadOnlyList<string> FilamentTypes,
        double? NozzleDiameter,
        IReadOnlyList<double> FilamentUsedGrams,
        double? TotalGrams,
        double? TotalMinutes,
        int? TotalLayers,
        bool Truncated);

    /// <summary>One requested thumbnail: size in px and
    /// format ("png" or "qoi" — a JPG ask falls back to
    /// PNG, see ThumbnailSpecsFromPreset).</summary>
    public sealed record ThumbnailSpec(int Size, string Format);

    /// <summary>One rendered thumbnail.</summary>
    public sealed record RenderedThumbnail(int Size, string Format, byte[] Bytes);

    private static readonly Regex CoordValue =
        new(@"([XYZEF])(-?\d+(?:\.\d+)?)", RegexOptions.Compiled);
    private static readonly Regex BareTool =
        new(@"^T(\d+)\s*(;.*)?$", RegexOptions.Compiled);
    private static readonly Regex ThumbnailBegin =
        new(@"^;\s*thumbnail\s+begin\s+(\d+)x(\d+)\s+(\d+)\s*$", RegexOptions.Compiled);
    private static readonly Regex ThumbnailEnd =
        new(@"^;\s*thumbnail\s+end\s*$", RegexOptions.Compiled);
    private static readonly Regex ThumbnailSpecText =
        new(@"^(\d+)x(\d+)\s*/\s*([A-Za-z0-9]+)\s*$", RegexOptions.Compiled);
    private static readonly Regex HeaderKv =
        new(@"^;\s*([a-z_]+)\s*=\s*(.+?)\s*$", RegexOptions.Compiled);
    private static readonly Regex FeatureComment =
        new(@"^;\s*(?:TYPE|FEATURE)\s*:\s*(.+?)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ZComment =
        new(@"^;\s*(?:Z|Z_HEIGHT)\s*:\s*(-?\d+(?:\.\d+)?)\s*$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // ---- Step 1: G-code -> preview (PSV3) ---------------------------

    /// <summary>Stream-parse a G-code file into the preview:
    /// per-layer polylines with feature category and filament
    /// index, plus the header/footer facts. Honors G90/G91
    /// (XYZ absolute/relative), M82/M83 (E absolute/relative),
    /// G92 resets, bare-T tool changes, and G2/G3 arcs
    /// (expanded to polylines, max 0.5 mm per segment, full
    /// circles per G-code rules). Bambu sentinels (T65535/
    /// T65279) are never tools. Comment lines never move.
    /// Each polyline is Douglas–Peucker simplified at
    /// 0.08 mm. Never throws on a bad file: an unreadable
    /// file returns an empty preview.</summary>
    public static async Task<Preview> ParsePreviewAsync(string path, CancellationToken ct)
    {
        var layers = new List<List<Polyline>>();
        var layerZs = new List<float>();
        var filamentMap = new List<int>();
        var filamentColours = new List<string>();
        var filamentTypes = new List<string>();
        double? nozzleDiameter = null;
        var filamentUsedGrams = new List<double>();
        double? totalGrams = null;
        double? totalMinutes = null;
        int? totalLayers = null;
        var truncated = false;
        var totalPoints = 0;

        double x = 0, y = 0, z = 0, e = 0;
        var absoluteXyz = true;
        var absoluteE = true;
        var tool = 0;
        var category = FeatureCategory.Other;
        float? commentLayerZ = null;
        int currentLayer = -1;
        float currentLayerZ = float.NaN;

        // The run being built: points of consecutive
        // extruding moves, plus the category/filament/layer
        // it belongs to. A travel move, tool change, category
        // change, or layer change closes it.
        var runPoints = new List<(float X, float Y)>();
        var runCategory = FeatureCategory.Other;
        var runFilament = 0;
        var runLayer = -1;
        var runZ = 0f;
        var runOpen = false;

        void CloseRun()
        {
            if (!runOpen || runPoints.Count < 2)
            {
                runPoints.Clear();
                runOpen = false;
                return;
            }
            var simplified = DouglasPeucker(runPoints, 0.08);
            if (totalPoints + simplified.Count > MaxPoints)
            {
                truncated = true;
                runPoints.Clear();
                runOpen = false;
                return;
            }
            totalPoints += simplified.Count;
            while (layers.Count <= runLayer)
            {
                layers.Add(new List<Polyline>());
                layerZs.Add(float.NaN);
            }
            layers[runLayer].Add(new Polyline(simplified, runCategory, runFilament, runLayer, runZ));
            runPoints.Clear();
            runOpen = false;
        }

        int OpenLayer(float zValue)
        {
            if (currentLayer >= 0 && Math.Abs(currentLayerZ - zValue) < 0.001f)
                return currentLayer;
            // A new layer starts at this Z. Reuse an existing
            // layer when the Z matches one already seen (the
            // slicer sometimes revisits a Z for a second
            // feature pass).
            for (var i = 0; i < layerZs.Count; i++)
                if (!float.IsNaN(layerZs[i]) && Math.Abs(layerZs[i] - zValue) < 0.001f)
                {
                    currentLayer = i;
                    currentLayerZ = layerZs[i];
                    return i;
                }
            currentLayer = layerZs.Count;
            currentLayerZ = zValue;
            layerZs.Add(zValue);
            layers.Add(new List<Polyline>());
            return currentLayer;
        }

        void AddExtrudingPoint(float px, float py, float pz, FeatureCategory cat, int fil)
        {
            var layer = OpenLayer(pz);
            if (!runOpen || runCategory != cat || runFilament != fil || runLayer != layer)
            {
                CloseRun();
                runCategory = cat;
                runFilament = fil;
                runLayer = layer;
                runZ = pz;
                runOpen = true;
                runPoints.Add(((float)x, (float)y));
            }
            runPoints.Add((px, py));
        }

        try
        {
            using var reader = new StreamReader(path);
            string? line;
            while ((line = await reader.ReadLineAsync(ct)) != null)
            {
                if (truncated)
                    break;
                var t = line.Trim();
                if (t.Length == 0)
                    continue;
                if (t[0] == ';')
                {
                    // Header/footer facts + feature/layer
                    // comments. These never move.
                    var fm = FeatureComment.Match(t);
                    if (fm.Success)
                    {
                        CloseRun();
                        category = ClassifyFeature(fm.Groups[1].Value);
                        continue;
                    }
                    var zm = ZComment.Match(t);
                    if (zm.Success && double.TryParse(zm.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var zv))
                    {
                        commentLayerZ = (float)zv;
                        continue;
                    }
                    var kv = HeaderKv.Match(t);
                    if (kv.Success)
                    {
                        var key = kv.Groups[1].Value.ToLowerInvariant();
                        var value = kv.Groups[2].Value.Trim();
                        switch (key)
                        {
                            case "filament_map":
                                filamentMap = ParseIntList(value);
                                break;
                            case "filament_colour":
                                filamentColours = ParseStringList(value);
                                break;
                            case "filament_type":
                                filamentTypes = ParseStringList(value);
                                break;
                            case "nozzle_diameter":
                                if (double.TryParse(value.Split(',')[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var nd))
                                    nozzleDiameter = nd;
                                break;
                        }
                    }
                    // Footer lines carry their unit in the text
                    // ("filament used [g] = 12.3, 4.5", "total
                    // filament used [g] = 16.8", "estimated
                    // printing time (normal mode) = 1h 23m 4s").
                    // They do NOT match the key=value regex
                    // above (spaces in the key), so they are
                    // matched on the raw line, independently.
                    if (t.StartsWith("; filament used [g]", StringComparison.OrdinalIgnoreCase))
                    {
                        var eq = t.IndexOf('=');
                        if (eq >= 0)
                            filamentUsedGrams = ParseDoubleList(t[(eq + 1)..]);
                    }
                    else if (t.StartsWith("; total filament used [g]", StringComparison.OrdinalIgnoreCase))
                    {
                        var eq = t.IndexOf('=');
                        if (eq >= 0 && double.TryParse(t[(eq + 1)..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var tg))
                            totalGrams = tg;
                    }
                    else if (t.StartsWith("; estimated printing time", StringComparison.OrdinalIgnoreCase))
                    {
                        var eq = t.IndexOf('=');
                        if (eq >= 0)
                            totalMinutes = ParseDurationMinutes(t[(eq + 1)..]);
                    }
                    else if (t.StartsWith("; total layers count", StringComparison.OrdinalIgnoreCase))
                    {
                        var eq = t.IndexOf('=');
                        if (eq >= 0 && int.TryParse(t[(eq + 1)..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var tl))
                            totalLayers = tl;
                    }
                    continue;
                }
                var semi = t.IndexOf(';');
                var code = semi >= 0 ? t[..semi].TrimEnd() : t;
                if (code.Length == 0)
                    continue;
                var head = code.Split(new[] { ' ', '\t' }, 2, StringSplitOptions.RemoveEmptyEntries);
                if (head.Length == 0)
                    continue;
                var cmd = head[0].ToUpperInvariant();
                if (cmd == "G90") { absoluteXyz = true; continue; }
                if (cmd == "G91") { absoluteXyz = false; continue; }
                if (cmd == "M82") { absoluteE = true; continue; }
                if (cmd == "M83") { absoluteE = false; continue; }
                var tm = BareTool.Match(code);
                if (tm.Success && int.TryParse(tm.Groups[1].Value, out var ti) && GcodeFileParser.IsRealToolIndex(ti))
                {
                    CloseRun();
                    tool = ti;
                    continue;
                }
                if (cmd == "G92")
                {
                    foreach (Match m in CoordValue.Matches(code))
                    {
                        if (!double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                            continue;
                        switch (m.Groups[1].Value)
                        {
                            case "X": x = v; break;
                            case "Y": y = v; break;
                            case "Z": z = v; break;
                            case "E": e = v; break;
                        }
                    }
                    continue;
                }
                if (cmd != "G0" && cmd != "G1" && cmd != "G2" && cmd != "G3")
                    continue;
                double? nx = null, ny = null, nz = null, ne = null, ni = null, nj = null, nr = null;
                foreach (Match m in CoordValue.Matches(code))
                {
                    if (!double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                        continue;
                    switch (m.Groups[1].Value)
                    {
                        case "X": nx = v; break;
                        case "Y": ny = v; break;
                        case "Z": nz = v; break;
                        case "E": ne = v; break;
                        case "F": break;
                        default: break;
                    }
                }
                // I/J/R are not XYZEF — read them separately.
                foreach (Match m in Regex.Matches(code, @"([IJR])(-?\d+(?:\.\d+)?)"))
                {
                    if (!double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                        continue;
                    switch (m.Groups[1].Value)
                    {
                        case "I": ni = v; break;
                        case "J": nj = v; break;
                        case "R": nr = v; break;
                    }
                }
                var tx = nx is null ? x : absoluteXyz ? nx.Value : x + nx.Value;
                var ty = ny is null ? y : absoluteXyz ? ny.Value : y + ny.Value;
                var tz = nz is null ? z : absoluteXyz ? nz.Value : z + nz.Value;
                var te = ne is null ? e : absoluteE ? ne.Value : e + ne.Value;
                var layerZ = commentLayerZ ?? (float)tz;
                var extruding = cmd != "G0" && te > e && (tx != x || ty != y);
                if (cmd is "G2" or "G3" && (tx != x || ty != y))
                {
                    // Arc: expand into short chords (max
                    // 0.5 mm each) so curves don't become
                    // chords in the picture.
                    var arcPoints = ExpandArc(x, y, tx, ty, ni, nj, nr, cmd == "G2");
                    if (extruding)
                    {
                        foreach (var (ax, ay) in arcPoints)
                            AddExtrudingPoint((float)ax, (float)ay, layerZ, category, tool);
                        // AddExtrudingPoint records the run
                        // start from the pre-arc position, so
                        // the arc's first point is the move
                        // start — correct. But the run's start
                        // point was captured as (x, y) before
                        // the arc; advance the position now.
                    }
                    else
                    {
                        CloseRun();
                    }
                }
                else if (extruding)
                {
                    AddExtrudingPoint((float)tx, (float)ty, layerZ, category, tool);
                }
                else
                {
                    // A travel move (or a retraction/prime with
                    // no XY change) closes the current run.
                    if (tx != x || ty != y)
                        CloseRun();
                }
                x = tx; y = ty; z = tz; e = te;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // An unreadable file parses to nothing, never throws.
            return new Preview(Array.Empty<PreviewLayer>(), filamentMap, filamentColours, filamentTypes,
                nozzleDiameter, filamentUsedGrams, totalGrams, totalMinutes, totalLayers, truncated);
        }
        CloseRun();
        if (totalGrams is null && filamentUsedGrams.Count > 0)
            totalGrams = filamentUsedGrams.Sum();
        var outLayers = new List<PreviewLayer>();
        for (var i = 0; i < layers.Count; i++)
            if (layers[i].Count > 0)
                outLayers.Add(new PreviewLayer(float.IsNaN(layerZs[i]) ? 0f : layerZs[i], layers[i]));
        return new Preview(outLayers, filamentMap, filamentColours, filamentTypes,
            nozzleDiameter, filamentUsedGrams, totalGrams, totalMinutes, totalLayers, truncated);
    }

    /// <summary>Classify a slicer feature comment into a
    /// category. Bambu/Orca (`Outer wall`), Prusa
    /// (`External perimeter`), and Cura (`WALL-OUTER`)
    /// spellings are all handled.</summary>
    public static FeatureCategory ClassifyFeature(string feature)
    {
        var f = feature.Trim().ToLowerInvariant();
        if (f.Contains("outer wall") || f.Contains("external perimeter") || f.Contains("wall-outer"))
            return FeatureCategory.OuterWall;
        if (f.Contains("inner wall") || f.Contains("wall-inner") || f.Contains("perimeter"))
            return FeatureCategory.InnerWall;
        if (f.Contains("support"))
            return FeatureCategory.Support;
        if (f.Contains("brim") || f.Contains("skirt"))
            return FeatureCategory.BrimSkirt;
        if (f.Contains("top surface") || f.Contains("bottom surface") || f.Contains("solid infill")
            || f.Contains("top solid") || f.Contains("bottom solid") || f.Contains("bridge")
            || f.Contains("ironing") || f.Contains("skin"))
            return FeatureCategory.Solid;
        if (f.Contains("infill"))
            return FeatureCategory.Infill;
        return FeatureCategory.Other;
    }

    /// <summary>Expand a G2/G3 arc into chord points (max
    /// 0.5 mm each). Center from I/J when present, else from
    /// R (positive R = arc ≤180°, negative R = arc >180°).
    /// A full circle (start == end) sweeps 2π. Returns the
    /// intermediate points plus the endpoint (the start
    /// point itself is the caller's current position).</summary>
    public static List<(double X, double Y)> ExpandArc(
        double x0, double y0, double x1, double y1,
        double? i, double? j, double? r, bool clockwise)
    {
        var points = new List<(double X, double Y)>();
        double cx, cy;
        if (i is not null || j is not null)
        {
            cx = x0 + (i ?? 0);
            cy = y0 + (j ?? 0);
        }
        else if (r is not null)
        {
            var mx = (x0 + x1) / 2;
            var my = (y0 + y1) / 2;
            var dx = x1 - x0;
            var dy = y1 - y0;
            var chord = Math.Sqrt(dx * dx + dy * dy);
            if (chord < 1e-9 || Math.Abs(r.Value) < chord / 2)
                return new List<(double, double)> { (x1, y1) };
            var h = Math.Sqrt(r.Value * r.Value - (chord / 2) * (chord / 2));
            // Two candidate centers; pick by the R sign rule.
            var ux = -dy / chord;
            var uy = dx / chord;
            var sign = r.Value > 0 ? 1.0 : -1.0;
            // For a clockwise arc the center is to the right
            // of travel; counterclockwise, to the left. The
            // sign of R flips between the ≤180° and >180°
            // cases; the cross product picks the consistent
            // one for the requested direction.
            var cross = dx * uy - dy * ux;
            var s = (clockwise ? 1.0 : -1.0) * sign * Math.Sign(cross == 0 ? 1 : cross);
            cx = mx + s * h * ux;
            cy = my + s * h * uy;
        }
        else
        {
            return new List<(double, double)> { (x1, y1) };
        }
        var radius = Math.Sqrt((x0 - cx) * (x0 - cx) + (y0 - cy) * (y0 - cy));
        if (radius < 1e-9)
            return new List<(double, double)> { (x1, y1) };
        var a0 = Math.Atan2(y0 - cy, x0 - cx);
        var a1 = Math.Atan2(y1 - cy, x1 - cx);
        double sweep;
        if (Math.Abs(x1 - x0) < 1e-9 && Math.Abs(y1 - y0) < 1e-9)
        {
            sweep = 2 * Math.PI;
        }
        else if (clockwise)
        {
            sweep = a0 - a1;
            while (sweep <= 0) sweep += 2 * Math.PI;
        }
        else
        {
            sweep = a1 - a0;
            while (sweep <= 0) sweep += 2 * Math.PI;
        }
        var arcLen = radius * sweep;
        var n = Math.Max(1, (int)Math.Ceiling(arcLen / 0.5));
        for (var k = 1; k <= n; k++)
        {
            var a = a0 + (clockwise ? -1 : 1) * sweep * k / n;
            points.Add((cx + radius * Math.Cos(a), cy + radius * Math.Sin(a)));
        }
        return points;
    }

    /// <summary>Douglas–Peucker simplification at the given
    /// epsilon (mm), iterative (no recursion depth risk on
    /// long polylines). First and last points are kept.</summary>
    public static List<(float X, float Y)> DouglasPeucker(IReadOnlyList<(float X, float Y)> points, double epsilon)
    {
        if (points.Count <= 2)
            return points.ToList();
        var keep = new bool[points.Count];
        keep[0] = true;
        keep[^1] = true;
        var stack = new Stack<(int Start, int End)>();
        stack.Push((0, points.Count - 1));
        while (stack.Count > 0)
        {
            var (s, e) = stack.Pop();
            if (e - s < 2)
                continue;
            var (ax, ay) = points[s];
            var (bx, by) = points[e];
            var dx = bx - ax;
            var dy = by - ay;
            var lenSq = dx * dx + dy * dy;
            var maxDist = 0.0;
            var maxIdx = -1;
            for (var i = s + 1; i < e; i++)
            {
                var (px, py) = points[i];
                double dist;
                if (lenSq < 1e-12)
                {
                    dist = Math.Sqrt((px - ax) * (px - ax) + (py - ay) * (py - ay));
                }
                else
                {
                    var t = ((px - ax) * dx + (py - ay) * dy) / lenSq;
                    t = Math.Clamp(t, 0, 1);
                    var qx = ax + t * dx;
                    var qy = ay + t * dy;
                    dist = Math.Sqrt((px - qx) * (px - qx) + (py - qy) * (py - qy));
                }
                if (dist > maxDist)
                {
                    maxDist = dist;
                    maxIdx = i;
                }
            }
            if (maxDist > epsilon && maxIdx > 0)
            {
                keep[maxIdx] = true;
                stack.Push((s, maxIdx));
                stack.Push((maxIdx, e));
            }
        }
        var outPoints = new List<(float X, float Y)>();
        for (var i = 0; i < points.Count; i++)
            if (keep[i])
                outPoints.Add(points[i]);
        return outPoints;
    }

    private static List<int> ParseIntList(string value)
    {
        var list = new List<int>();
        foreach (var part in value.Split(','))
            if (int.TryParse(part.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
                list.Add(v);
        return list;
    }

    private static List<double> ParseDoubleList(string value)
    {
        var list = new List<double>();
        foreach (var part in value.Split(','))
            if (double.TryParse(part.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v))
                list.Add(v);
        return list;
    }

    private static List<string> ParseStringList(string value)
    {
        var list = new List<string>();
        foreach (var part in value.Split(','))
        {
            var s = part.Trim().Trim('"');
            if (s.Length > 0)
                list.Add(s);
        }
        return list;
    }

    /// <summary>Parse a slicer duration ("1h 23m 4s", "83m",
    /// "5024s", "1h23m") into minutes.</summary>
    public static double? ParseDurationMinutes(string text)
    {
        var m = Regex.Match(text, @"(?:(\d+(?:\.\d+)?)\s*h)?\s*(?:(\d+(?:\.\d+)?)\s*m)?\s*(?:(\d+(?:\.\d+)?)\s*s)?");
        if (!m.Success)
            return null;
        double minutes = 0;
        var any = false;
        if (m.Groups[1].Success) { minutes += double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) * 60; any = true; }
        if (m.Groups[2].Success) { minutes += double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture); any = true; }
        if (m.Groups[3].Success) { minutes += double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture) / 60; any = true; }
        return any ? minutes : null;
    }

    // ---- PSV3 pack / unpack -----------------------------------------
    //
    // Byte layout (all little-endian; versioned by the magic):
    //   0..3    "PSV3"
    //   4..7    u32 layer count
    //   8..11   u32 polyline count
    //   12..15  f32 bed center X (mm)
    //   16..19  f32 bed center Y (mm)
    //   20..23  f32 max Z (mm)
    //   24      u8 bed polygon point count N
    //   25..    N x (f32 X, f32 Y) bed polygon (mm, bed coords)
    //   then    u8 color count C, then C x (u8 R, u8 G, u8 B)
    //   per layer:
    //     f32 Z
    //     u32 polyline count in layer
    //     per polyline:
    //       u8 (category << 4) | (filament index & 0x0F)
    //       u32 point count
    //       u16 X0, u16 Y0 — first point, 0.1 mm units from the
    //         bed min corner
    //       (point count - 1) x (i16 dX, i16 dY) — deltas,
    //         0.1 mm units, clamped to the int16 range
    //
    // A delta larger than ±3276.7 mm cannot occur on a real
    // bed (beds are ≤1000 mm); the clamp is a belt-and-braces
    // guard, not a normal path.

    /// <summary>Pack a preview into the PSV3 binary format.
    /// Bed polygon defaults to a 256×256 square when unknown;
    /// colors come from the preview's filament colours (hex,
    /// without '#').</summary>
    public static byte[] PackPsv3(Preview preview, IReadOnlyList<(float X, float Y)>? bedPolygon = null)
    {
        var polygon = bedPolygon is { Count: >= 3 }
            ? bedPolygon
            : new List<(float X, float Y)> { (0, 0), (256, 0), (256, 256), (0, 256) };
        var minX = polygon.Min(p => p.X);
        var minY = polygon.Min(p => p.Y);
        var maxX = polygon.Max(p => p.X);
        var maxY = polygon.Max(p => p.Y);
        var centerX = (minX + maxX) / 2;
        var centerY = (minY + maxY) / 2;
        var maxZ = preview.Layers.Count == 0 ? 0f : preview.Layers.Max(l => l.Z);
        var polylineCount = preview.Layers.Sum(l => l.Polylines.Count);
        var colors = preview.FilamentColours
            .Select(h => TryParseHex(h.Trim().TrimStart('#'), out var rgb) ? rgb : 0xFF6A14u)
            .ToList();
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(Encoding.ASCII.GetBytes("PSV3"));
        w.Write((uint)preview.Layers.Count);
        w.Write((uint)polylineCount);
        w.Write(centerX);
        w.Write(centerY);
        w.Write(maxZ);
        w.Write((byte)Math.Min(255, polygon.Count));
        foreach (var (px, py) in polygon.Take(255))
        {
            w.Write(px);
            w.Write(py);
        }
        w.Write((byte)Math.Min(255, colors.Count));
        foreach (var rgb in colors.Take(255))
        {
            w.Write((byte)((rgb >> 16) & 0xFF));
            w.Write((byte)((rgb >> 8) & 0xFF));
            w.Write((byte)(rgb & 0xFF));
        }
        foreach (var layer in preview.Layers)
        {
            w.Write(layer.Z);
            w.Write((uint)layer.Polylines.Count);
            foreach (var line in layer.Polylines)
            {
                w.Write((byte)(((byte)line.Category << 4) | (line.Filament & 0x0F)));
                w.Write((uint)line.Points.Count);
                if (line.Points.Count == 0)
                    continue;
                var (x0, y0) = line.Points[0];
                var qx = (int)Math.Round((x0 - minX) * 10);
                var qy = (int)Math.Round((y0 - minY) * 10);
                w.Write((ushort)Math.Clamp(qx, 0, 65535));
                w.Write((ushort)Math.Clamp(qy, 0, 65535));
                var prevX = qx;
                var prevY = qy;
                for (var i = 1; i < line.Points.Count; i++)
                {
                    var (px, py) = line.Points[i];
                    var cx = (int)Math.Round((px - minX) * 10);
                    var cy = (int)Math.Round((py - minY) * 10);
                    w.Write((short)Math.Clamp(cx - prevX, -32768, 32767));
                    w.Write((short)Math.Clamp(cy - prevY, -32768, 32767));
                    prevX = cx;
                    prevY = cy;
                }
            }
        }
        w.Flush();
        return ms.ToArray();
    }

    /// <summary>Unpack a PSV3 binary back into a preview
    /// (layers + polylines; header/footer facts are not
    /// stored in the format and come back empty). Used by
    /// the harness to prove the pack round-trips. Returns
    /// null when the bytes are not a PSV3 file.</summary>
    public static Preview? UnpackPsv3(byte[] data)
    {
        try
        {
            using var ms = new MemoryStream(data);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
            var magic = r.ReadBytes(4);
            if (magic.Length != 4 || Encoding.ASCII.GetString(magic) != "PSV3")
                return null;
            var layerCount = r.ReadUInt32();
            _ = r.ReadUInt32(); // polyline count
            var centerX = r.ReadSingle();
            var centerY = r.ReadSingle();
            _ = r.ReadSingle(); // max Z
            var polyN = r.ReadByte();
            var polygon = new List<(float X, float Y)>();
            for (var i = 0; i < polyN; i++)
                polygon.Add((r.ReadSingle(), r.ReadSingle()));
            var minX = polygon.Count == 0 ? 0 : polygon.Min(p => p.X);
            var minY = polygon.Count == 0 ? 0 : polygon.Min(p => p.Y);
            _ = centerX; _ = centerY;
            var colorN = r.ReadByte();
            var colors = new List<string>();
            for (var i = 0; i < colorN; i++)
            {
                var rr = r.ReadByte();
                var gg = r.ReadByte();
                var bb = r.ReadByte();
                colors.Add($"{rr:X2}{gg:X2}{bb:X2}");
            }
            var layers = new List<PreviewLayer>();
            for (var li = 0; li < layerCount; li++)
            {
                var z = r.ReadSingle();
                var lineCount = r.ReadUInt32();
                var lines = new List<Polyline>();
                for (var k = 0; k < lineCount; k++)
                {
                    var catFil = r.ReadByte();
                    var cat = (FeatureCategory)(catFil >> 4);
                    var fil = catFil & 0x0F;
                    var pointCount = r.ReadUInt32();
                    var points = new List<(float X, float Y)>();
                    if (pointCount > 0)
                    {
                        var qx = r.ReadUInt16();
                        var qy = r.ReadUInt16();
                        var fx = minX + qx / 10f;
                        var fy = minY + qy / 10f;
                        points.Add((fx, fy));
                        var px = (int)qx;
                        var py = (int)qy;
                        for (var i = 1; i < pointCount; i++)
                        {
                            px += r.ReadInt16();
                            py += r.ReadInt16();
                            points.Add((minX + px / 10f, minY + py / 10f));
                        }
                    }
                    lines.Add(new Polyline(points, cat, fil, li, z));
                }
                layers.Add(new PreviewLayer(z, lines));
            }
            return new Preview(layers, new List<int>(), colors, new List<string>(),
                null, new List<double>(), null, null, null, false);
        }
        catch
        {
            return null;
        }
    }

    // ---- Step 2: preview -> canvas (Z-buffer rasterizer) -----------
    //
    // View: rotated about the vertical axis by -32 degrees,
    // viewed from front-top at 30 degrees elevation.
    // Screen-Y = -(Z*cos30 + Yrot*sin30). Depth =
    // Yrot*cos(elev) - Z*sin(elev); nearer = smaller depth,
    // Z-buffer INF-initialized. Only outer walls and solid
    // (top/bottom) surfaces are drawn. Walls: a thick band
    // (half-width 0.45 mm) plus a vertical drop of one layer
    // height, so walls read as walls. Top surfaces: a wider
    // 4.5 mm band, shortened by the elevation angle
    // (half-width 2.25 mm * cos30), so they read as
    // surfaces. Light is fixed from front-left-top
    // (-0.55, -0.62, 0.56); walls are shaded by their
    // outward normal (floor 0.36 + 0.64*max(0, dot)), the
    // camera-facing side picked by normal sign; top
    // surfaces get a constant 0.36 + 0.64*Lz. Alternate
    // layers get a 0.94 brightness band. Final color =
    // filament color * intensity * 0.86 + 42*intensity.
    // Edges: after rasterizing, any pixel whose neighbor is
    // empty or whose depth jumps >2 mm is darkened to 62%.

    private const double ViewRotDeg = -32.0;
    private const double ViewElevDeg = 30.0;
    private const double WallHalfWidthMm = 0.45;
    private const double TopBandMm = 4.5;
    private const double EdgeDepthJumpMm = 2.0;

    /// <summary>Rasterize a preview into a size×size ARGB
    /// pixel buffer (0 = transparent background). Colors per
    /// filament from the preview's own color table (via
    /// filament_map); a missing color falls back to the
    /// default orange. A preview with no drawable segments
    /// renders a single centered dot so the icon is never
    /// blank.</summary>
    public static uint[] RenderIcon(Preview preview, int size)
    {
        var pixels = new uint[size * size];
        var zbuf = new float[size * size];
        Array.Fill(zbuf, float.PositiveInfinity);
        // Collect the drawable segments with their projected
        // endpoints, depth, layer, and wall/solid kind.
        var segments = new List<DrawSegment>();
        var cosR = Math.Cos(ViewRotDeg * Math.PI / 180);
        var sinR = Math.Sin(ViewRotDeg * Math.PI / 180);
        var cosE = Math.Cos(ViewElevDeg * Math.PI / 180);
        var sinE = Math.Sin(ViewElevDeg * Math.PI / 180);
        double minSx = double.MaxValue, minSy = double.MaxValue;
        double maxSx = double.MinValue, maxSy = double.MinValue;
        var layerHeights = new float[preview.Layers.Count];
        for (var i = 0; i < preview.Layers.Count; i++)
        {
            if (i + 1 < preview.Layers.Count)
                layerHeights[i] = Math.Max(0.05f, preview.Layers[i + 1].Z - preview.Layers[i].Z);
            else if (i > 0)
                layerHeights[i] = layerHeights[i - 1];
            else
                layerHeights[i] = 0.2f;
        }
        for (var li = 0; li < preview.Layers.Count; li++)
        {
            var layer = preview.Layers[li];
            var h = layerHeights[li];
            foreach (var line in layer.Polylines)
            {
                if (line.Category != FeatureCategory.OuterWall && line.Category != FeatureCategory.Solid)
                    continue;
                if (line.Points.Count < 2)
                    continue;
                var isWall = line.Category == FeatureCategory.OuterWall;
                for (var i = 0; i + 1 < line.Points.Count; i++)
                {
                    var (x0, y0) = line.Points[i];
                    var (x1, y1) = line.Points[i + 1];
                    if (x0 == x1 && y0 == y1)
                        continue;
                    Project(x0, y0, layer.Z, cosR, sinR, cosE, sinE, out var sx0, out var sy0, out var d0);
                    Project(x1, y1, layer.Z, cosR, sinR, cosE, sinE, out var sx1, out var sy1, out var d1);
                    segments.Add(new DrawSegment(sx0, sy0, sx1, sy1, d0, d1, isWall, h, line.Filament, li));
                    minSx = Math.Min(minSx, Math.Min(sx0, sx1));
                    maxSx = Math.Max(maxSx, Math.Max(sx0, sx1));
                    minSy = Math.Min(minSy, Math.Min(sy0, sy1));
                    maxSy = Math.Max(maxSy, Math.Max(sy0, sy1));
                    if (isWall)
                        maxSy = Math.Max(maxSy, Math.Max(sy0, sy1) + h * cosE);
                }
            }
        }
        if (segments.Count == 0)
        {
            var c = 0xFFFF6A14u;
            Stamp(pixels, size, size / 2, size / 2, c);
            return pixels;
        }
        var pad = 8.0;
        var bw = Math.Max(0.001, maxSx - minSx);
        var bh = Math.Max(0.001, maxSy - minSy);
        var scale = (size - 2 * pad) / Math.Max(bw, bh);
        var ox = pad - minSx * scale + ((size - 2 * pad) - bw * scale) / 2;
        var oy = pad - minSy * scale + ((size - 2 * pad) - bh * scale) / 2;
        var light = Normalize((-0.55, -0.62, 0.56));
        foreach (var s in segments)
        {
            var color = ColorForTool(s.Filament, preview.FilamentMap, preview.FilamentColours);
            var x0 = (float)(s.Sx0 * scale + ox);
            var y0 = (float)(s.Sy0 * scale + oy);
            var x1 = (float)(s.Sx1 * scale + ox);
            var y1 = (float)(s.Sy1 * scale + oy);
            var dx = x1 - x0;
            var dy = y1 - y0;
            var len = Math.Sqrt(dx * dx + dy * dy);
            if (len < 1e-6)
                continue;
            var nx = -dy / len;
            var ny = dx / len;
            double intensity;
            float drop;
            float halfWidth;
            if (s.IsWall)
            {
                halfWidth = (float)(WallHalfWidthMm * scale);
                drop = (float)(s.LayerHeight * cosE * scale);
                // The wall's outward normal, in rotated XY.
                // For a wall segment dz = 0, so the screen
                // delta gives the rotated delta back:
                // drx = dsx, dry = -dsy/sinE. The camera
                // sits at front (-Yrot), so the visible face
                // is the normal with a negative Y component.
                var drx = s.Sx1 - s.Sx0;
                var dry = -(s.Sy1 - s.Sy0) / sinE;
                var nLen = Math.Sqrt(drx * drx + dry * dry);
                double nrx, nry;
                if (nLen < 1e-9)
                {
                    nrx = 0; nry = -1;
                }
                else
                {
                    nrx = -dry / nLen;
                    nry = drx / nLen;
                    if (nry > 0) { nrx = -nrx; nry = -nry; }
                }
                var dot = nrx * light.X + nry * light.Y; // nz = 0
                intensity = 0.36 + 0.64 * Math.Max(0, dot);
            }
            else
            {
                halfWidth = (float)(TopBandMm / 2 * cosE * scale);
                drop = 0;
                intensity = 0.36 + 0.64 * light.Z;
            }
            if (s.Layer % 2 == 1)
                intensity *= 0.94;
            var shaded = Shade(color, intensity);
            // Quad corners: top edge thickened by halfWidth,
            // bottom edge = top edge dropped by one layer.
            var tl = (X: x0 - (float)(nx * halfWidth), Y: y0 - (float)(ny * halfWidth), D: (float)s.D0);
            var tr = (X: x1 - (float)(nx * halfWidth), Y: y1 - (float)(ny * halfWidth), D: (float)s.D1);
            var br = (X: x1 + (float)(nx * halfWidth), Y: y1 + (float)(ny * halfWidth) + drop, D: (float)(s.D1 + s.LayerHeight * sinE));
            var bl = (X: x0 + (float)(nx * halfWidth), Y: y0 + (float)(ny * halfWidth) + drop, D: (float)(s.D0 + s.LayerHeight * sinE));
            FillQuad(pixels, zbuf, size, tl, tr, br, bl, shaded);
        }
        // Edge pass: darken any pixel whose neighbor is
        // empty or whose depth jumps >2 mm — the outline
        // that makes the model read as a solid object.
        var darkened = new uint[pixels.Length];
        Array.Copy(pixels, darkened, pixels.Length);
        for (var row = 0; row < size; row++)
        {
            for (var col = 0; col < size; col++)
            {
                var idx = row * size + col;
                var p = pixels[idx];
                if ((p >> 24) == 0)
                    continue;
                var edge = false;
                var d = zbuf[idx];
                foreach (var (dc, dr) in new[] { (-1, 0), (1, 0), (0, -1), (0, 1) })
                {
                    var nc = col + dc;
                    var nr = row + dr;
                    if (nc < 0 || nc >= size || nr < 0 || nr >= size)
                    {
                        edge = true;
                        break;
                    }
                    var nIdx = nr * size + nc;
                    if ((pixels[nIdx] >> 24) == 0)
                    {
                        edge = true;
                        break;
                    }
                    if (Math.Abs(zbuf[nIdx] - d) > EdgeDepthJumpMm)
                    {
                        edge = true;
                        break;
                    }
                }
                if (edge)
                {
                    var r = (byte)(((p >> 16) & 0xFF) * 62 / 100);
                    var g = (byte)(((p >> 8) & 0xFF) * 62 / 100);
                    var b = (byte)((p & 0xFF) * 62 / 100);
                    darkened[idx] = 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
                }
            }
        }
        return darkened;
    }

    private readonly record struct DrawSegment(
        double Sx0, double Sy0, double Sx1, double Sy1,
        double D0, double D1, bool IsWall, float LayerHeight,
        int Filament, int Layer);

    private static void Project(double x, double y, double z,
        double cosR, double sinR, double cosE, double sinE,
        out double sx, out double sy, out double depth)
    {
        var xr = x * cosR - y * sinR;
        var yr = x * sinR + y * cosR;
        sx = xr;
        sy = -(z * cosE + yr * sinE);
        depth = yr * cosE - z * sinE;
    }

    private static (double X, double Y, double Z) Normalize((double X, double Y, double Z) v)
    {
        var len = Math.Sqrt(v.X * v.X + v.Y * v.Y + v.Z * v.Z);
        return len < 1e-9 ? (0, 0, 1) : (v.X / len, v.Y / len, v.Z / len);
    }

    /// <summary>Apply the shading formula: final = color *
    /// intensity * 0.86 + 42 * intensity, per channel.</summary>
    private static uint Shade(uint argb, double intensity)
    {
        var r = (int)Math.Round(((argb >> 16) & 0xFF) * intensity * 0.86 + 42 * intensity);
        var g = (int)Math.Round(((argb >> 8) & 0xFF) * intensity * 0.86 + 42 * intensity);
        var b = (int)Math.Round((argb & 0xFF) * intensity * 0.86 + 42 * intensity);
        return 0xFF000000u
            | ((uint)Math.Clamp(r, 0, 255) << 16)
            | ((uint)Math.Clamp(g, 0, 255) << 8)
            | (uint)Math.Clamp(b, 0, 255);
    }

    /// <summary>Fill a convex quad (a parallelogram in
    /// practice: the wall quad is the top edge dropped by
    /// one layer) with Z-testing; depth is bilinearly
    /// interpolated across the corners.</summary>
    private static void FillQuad(uint[] pixels, float[] zbuf, int size,
        (float X, float Y, float D) tl, (float X, float Y, float D) tr,
        (float X, float Y, float D) br, (float X, float Y, float D) bl,
        uint color)
    {
        var minY = (int)Math.Max(0, Math.Floor(Math.Min(Math.Min(tl.Y, tr.Y), Math.Min(bl.Y, br.Y))));
        var maxY = (int)Math.Min(size - 1, Math.Ceiling(Math.Max(Math.Max(tl.Y, tr.Y), Math.Max(bl.Y, br.Y))));
        var corners = new[] { tl, tr, br, bl };
        for (var row = minY; row <= maxY; row++)
        {
            var y = row + 0.5f;
            // Intersections of this scanline with the quad edges.
            double xMin = double.MaxValue, xMax = double.MinValue;
            double dAtMin = 0, dAtMax = 0;
            for (var e = 0; e < 4; e++)
            {
                var a = corners[e];
                var b = corners[(e + 1) % 4];
                if ((a.Y <= y && b.Y > y) || (b.Y <= y && a.Y > y))
                {
                    var t = (y - a.Y) / (b.Y - a.Y);
                    var ix = a.X + t * (b.X - a.X);
                    var id = a.D + t * (b.D - a.D);
                    if (ix < xMin) { xMin = ix; dAtMin = id; }
                    if (ix > xMax) { xMax = ix; dAtMax = id; }
                }
            }
            if (xMin == double.MaxValue)
                continue;
            var c0 = Math.Max(0, (int)Math.Ceiling(xMin - 0.5));
            var c1 = Math.Min(size - 1, (int)Math.Floor(xMax - 0.5));
            for (var col = c0; col <= c1; col++)
            {
                var span = Math.Max(1e-6, xMax - xMin);
                var f = Math.Clamp(((col + 0.5) - xMin) / span, 0, 1);
                var depth = (float)(dAtMin + f * (dAtMax - dAtMin));
                var idx = row * size + col;
                if (depth < zbuf[idx])
                {
                    zbuf[idx] = depth;
                    pixels[idx] = color;
                }
            }
        }
    }

    /// <summary>Resolve a tool's render color: the header
    /// filament_colour for the tool's filament (via
    /// filament_map), else the first header colour, else the
    /// default orange. Never throws on a bad hex.</summary>
    public static uint ColorForTool(int tool, IReadOnlyList<int> filamentMap, IReadOnlyList<string> filamentColours)
    {
        string? hex = null;
        if (filamentMap.Count > tool && tool >= 0)
        {
            var fi = filamentMap[tool] - 1;
            if (fi >= 0 && fi < filamentColours.Count)
                hex = filamentColours[fi];
        }
        if (hex is null && filamentColours.Count > 0)
            hex = filamentColours[0];
        if (hex is null || !TryParseHex(hex, out var rgb))
            return 0xFFFF6A14u;
        return 0xFF000000u | rgb;
    }

    /// <summary>RRGGBBAA -> RRGGBB (alpha dropped); anything
    /// else passes through for TryParseHex to judge.</summary>
    private static string NormalizeHex6(string? hex)
    {
        var h = (hex ?? "").Trim().TrimStart('#');
        return h.Length == 8 ? h[..6] : h;
    }

    private static bool TryParseHex(string hex, out uint rgb)
    {
        rgb = 0;
        hex = hex.Trim().TrimStart('#');
        if (hex.Length != 6)
            return false;
        return uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out rgb);
    }

    private static void Stamp(uint[] pixels, int size, int x, int y, uint color)
    {
        // 2x2 stamp so a 1-px dot reads at icon size.
        for (var dy = 0; dy < 2; dy++)
            for (var dx = 0; dx < 2; dx++)
            {
                var px = x + dx;
                var py = y + dy;
                if (px >= 0 && px < size && py >= 0 && py < size)
                    pixels[py * size + px] = color;
            }
    }

    /// <summary>Render every requested thumbnail spec from
    /// one preview (one parse, one raster per size). The
    /// largest spec is the one injected into the G-code
    /// header and served by the thumbnail endpoints.</summary>
    public static IReadOnlyList<RenderedThumbnail> RenderThumbnails(Preview preview, IReadOnlyList<ThumbnailSpec> specs)
    {
        var outList = new List<RenderedThumbnail>();
        foreach (var spec in specs.Take(MaxThumbnailSpecs))
        {
            var pixels = RenderIcon(preview, spec.Size);
            var bytes = spec.Format == "qoi"
                ? EncodeQoi(spec.Size, pixels)
                : EncodePng(spec.Size, pixels);
            outList.Add(new RenderedThumbnail(spec.Size, spec.Format, bytes));
        }
        return outList;
    }

    // ---- PNG (hand-rolled: signature, IHDR, IDAT via zlib, IEND) ----

    private static readonly uint[] CrcTable = BuildCrcTable();

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }

    private static uint Crc32(byte[] data, int offset, int length)
    {
        var c = 0xFFFFFFFFu;
        for (var i = offset; i < offset + length; i++)
            c = CrcTable[(c ^ data[i]) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }

    private static void WriteChunk(MemoryStream ms, string type, byte[] data)
    {
        var typeBytes = Encoding.ASCII.GetBytes(type);
        var len = new byte[4];
        len[0] = (byte)((data.Length >> 24) & 0xFF);
        len[1] = (byte)((data.Length >> 16) & 0xFF);
        len[2] = (byte)((data.Length >> 8) & 0xFF);
        len[3] = (byte)(data.Length & 0xFF);
        ms.Write(len, 0, 4);
        ms.Write(typeBytes, 0, 4);
        ms.Write(data, 0, data.Length);
        var crcData = new byte[4 + data.Length];
        Buffer.BlockCopy(typeBytes, 0, crcData, 0, 4);
        Buffer.BlockCopy(data, 0, crcData, 4, data.Length);
        var crc = Crc32(crcData, 0, crcData.Length);
        var crcBytes = new byte[4];
        crcBytes[0] = (byte)((crc >> 24) & 0xFF);
        crcBytes[1] = (byte)((crc >> 16) & 0xFF);
        crcBytes[2] = (byte)((crc >> 8) & 0xFF);
        crcBytes[3] = (byte)(crc & 0xFF);
        ms.Write(crcBytes, 0, 4);
    }

    /// <summary>Encode a size×size ARGB buffer as PNG (8-bit
    /// RGBA, filter 0). Pure managed code; no System.Drawing.</summary>
    public static byte[] EncodePng(int size, uint[] pixels) => EncodePngRect(size, size, pixels);

    /// <summary>Encode a width×height ARGB buffer as PNG
    /// (8-bit RGBA, filter 0) — plate previews are not
    /// always square. Pure managed code.</summary>
    public static byte[] EncodePngRect(int width, int height, uint[] pixels)
    {
        if (width <= 0 || height <= 0 || pixels.Length != width * height)
            throw new ArgumentException("Pixel buffer does not match the size.", nameof(pixels));
        using var ms = new MemoryStream();
        ms.Write(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, 0, 8);
        var ihdr = new byte[13];
        ihdr[0] = (byte)((width >> 24) & 0xFF);
        ihdr[1] = (byte)((width >> 16) & 0xFF);
        ihdr[2] = (byte)((width >> 8) & 0xFF);
        ihdr[3] = (byte)(width & 0xFF);
        ihdr[4] = (byte)((height >> 24) & 0xFF);
        ihdr[5] = (byte)((height >> 16) & 0xFF);
        ihdr[6] = (byte)((height >> 8) & 0xFF);
        ihdr[7] = (byte)(height & 0xFF);
        ihdr[8] = 8; // bit depth
        ihdr[9] = 6; // color type RGBA
        ihdr[10] = 0; ihdr[11] = 0; ihdr[12] = 0;
        WriteChunk(ms, "IHDR", ihdr);
        using var raw = new MemoryStream();
        for (var row = 0; row < height; row++)
        {
            raw.WriteByte(0); // filter: none
            for (var col = 0; col < width; col++)
            {
                var p = pixels[row * width + col];
                raw.WriteByte((byte)((p >> 16) & 0xFF)); // R
                raw.WriteByte((byte)((p >> 8) & 0xFF));  // G
                raw.WriteByte((byte)(p & 0xFF));         // B
                raw.WriteByte((byte)((p >> 24) & 0xFF)); // A
            }
        }
        raw.Position = 0;
        using var compressed = new MemoryStream();
        using (var zs = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            raw.CopyTo(zs);
        WriteChunk(ms, "IDAT", compressed.ToArray());
        WriteChunk(ms, "IEND", Array.Empty<byte>());
        return ms.ToArray();
    }

    // ---- Preview PNG recolour (2026.1213.1030-preview-thumb-sku-lookup) ----
    //
    // Live Dec 13: a PETG Black collar previewed GREEN on the
    // printer. The 2026.1213.0925 recolour rewrote only the
    // filament_colour header/config — the rendered preview
    // image itself (Metadata/plate_1.png / top_1.png and any
    // embedded `; thumbnail begin` block) was copied through
    // untouched, so the picture stayed the declared colour
    // (#00AE42 green) whatever the header said. This section
    // recolours the PIXELS: exact declared-colour pixels
    // first, then the SHADE FALLBACK — a slicer render shades
    // the model, so almost no pixel is exactly #00AE42; pixels
    // in the declared colour's hue family are remapped with
    // their shading (luminance ratio) preserved. When the
    // declared colour matches nothing at all (header already
    // recoloured by an earlier dispatch, or a render tinted
    // away from the declared hex), a single-mapping call
    // falls back to the image's dominant saturated hue — on a
    // single-filament plate that is the model — provided it
    // is not already the target hue family. Every skip
    // returns its reason in Detail; nothing here is silent
    // and nothing throws.

    /// <summary>One PNG recolour outcome: the new PNG bytes
    /// (null when nothing was recoloured — caller keeps the
    /// original), how many pixels changed, and a human
    /// detail naming exact/shade/dominant counts or the
    /// exact skip reason.</summary>
    public sealed record PngRecolourResult(byte[]? Png, int PixelsRecoloured, string Detail);

    /// <summary>Recolour a PNG from declared colour(s) to
    /// target colour(s). A null FromHex means "declared
    /// colour unknown" — dominant-hue fallback only. Never
    /// throws.</summary>
    public static PngRecolourResult TryRecolourPng(
        byte[] png, IReadOnlyList<(string? FromHex, string ToHex)> map)
    {
        try
        {
            var pairs = new List<((int R, int G, int B)? From, (int R, int G, int B) To, string FromLabel, string ToLabel)>();
            foreach (var (fromHex, toHex) in map)
            {
                if (!TryParseHex(NormalizeHex6(toHex), out var toRgb))
                    return new PngRecolourResult(null, 0, $"recolour skipped: target colour '{toHex}' is not a hex colour");
                (int, int, int)? from = null;
                if (fromHex is not null)
                {
                    if (!TryParseHex(NormalizeHex6(fromHex), out var fromRgb))
                        return new PngRecolourResult(null, 0, $"recolour skipped: declared colour '{fromHex}' is not a hex colour");
                    from = ((int)((fromRgb >> 16) & 0xFF), (int)((fromRgb >> 8) & 0xFF), (int)(fromRgb & 0xFF));
                    if (fromRgb == toRgb)
                        continue; // already the target colour
                }
                pairs.Add((from,
                    ((int)((toRgb >> 16) & 0xFF), (int)((toRgb >> 8) & 0xFF), (int)(toRgb & 0xFF)),
                    fromHex ?? "(unknown)", toHex));
            }
            if (pairs.Count == 0)
                return new PngRecolourResult(null, 0, "recolour skipped: declared colour already matches the job colour");

            var decoded = TryDecodePng(png, out var decodeDetail);
            if (decoded is null)
                return new PngRecolourResult(null, 0, $"recolour skipped: {decodeDetail}");
            var (width, height, pixels) = decoded.Value;

            var opaque = 0;
            var transparent = 0;
            foreach (var p in pixels)
                if (((p >> 24) & 0xFF) < 16) transparent++; else opaque++;
            var hasTransparency = pixels.Length > 0 && transparent > pixels.Length / 20;

            var exact = 0;
            var shade = 0;
            var notes = new List<string>();
            foreach (var (from, to, fromLabel, toLabel) in pairs)
            {
                if (from is null)
                {
                    notes.Add($"{fromLabel}->{toLabel}: declared colour unknown, dominant-hue fallback only");
                    continue;
                }
                var f = from.Value;
                var (fHue, fSat, _) = Hsv(f.R, f.G, f.B);
                var fLum = Luminance(f.R, f.G, f.B);
                var matchedHere = 0;
                for (var i = 0; i < pixels.Length; i++)
                {
                    var p = pixels[i];
                    var a = (int)((p >> 24) & 0xFF);
                    if (a < 16)
                        continue;
                    var r = (int)((p >> 16) & 0xFF);
                    var g = (int)((p >> 8) & 0xFF);
                    var b = (int)(p & 0xFF);
                    var isExact = Math.Abs(r - f.R) <= 12 && Math.Abs(g - f.G) <= 12 && Math.Abs(b - f.B) <= 12;
                    var isShade = false;
                    if (!isExact)
                    {
                        var (hue, sat, val) = Hsv(r, g, b);
                        if (fSat >= 0.25)
                            // Chromatic declared colour: same hue
                            // family, still visibly saturated.
                            // Anti-aliased edge pixels blend
                            // toward the background, hence the
                            // low saturation floor.
                            isShade = sat >= 0.15 && val >= 24 && HueDistance(hue, fHue) <= 40;
                        else if (hasTransparency)
                            // Achromatic declared colour (black /
                            // white / grey model): only safe
                            // when transparency separates the
                            // model from the background — on a
                            // fully opaque render the plate and
                            // shadows are the same greys.
                            isShade = sat < 0.12 && Luminance(r, g, b) is >= 16 and <= 240;
                    }
                    if (!isExact && !isShade)
                        continue;
                    pixels[i] = RecolouredPixel(a, r, g, b, fLum, to);
                    matchedHere++;
                    if (isExact) exact++; else shade++;
                }
                if (matchedHere == 0)
                    notes.Add(fSat < 0.25 && !hasTransparency
                        ? $"{fromLabel}->{toLabel}: no pixels recoloured (declared colour is achromatic and the PNG is opaque, so model greys cannot be told from plate/shadow greys)"
                        : $"{fromLabel}->{toLabel}: no exact or shade pixels matched the declared colour");
            }

            var dominant = 0;
            if (exact + shade == 0 && pairs.Count == 1)
            {
                // Shade fallback of last resort: the dominant
                // saturated hue is the model on a
                // single-filament plate. Only when it is a
                // real presence (>=1% of opaque pixels, >=200
                // px) and not already the target hue family
                // (an achromatic target — black/white/grey —
                // never matches a hue, so green->black lands
                // here whenever the declared match missed).
                var to = pairs[0].To;
                var (toHue, toSat, _) = Hsv(to.R, to.G, to.B);
                var buckets = new int[12];
                foreach (var p in pixels)
                {
                    if (((p >> 24) & 0xFF) < 16)
                        continue;
                    var (hue, sat, val) = Hsv((int)((p >> 16) & 0xFF), (int)((p >> 8) & 0xFF), (int)(p & 0xFF));
                    if (sat >= 0.3 && val >= 32)
                        buckets[Math.Min(11, (int)(hue / 30))]++;
                }
                var best = 0;
                for (var i = 1; i < buckets.Length; i++)
                    if (buckets[i] > buckets[best]) best = i;
                var bestHue = best * 30 + 15;
                if (buckets[best] >= 200 && buckets[best] * 100 >= opaque &&
                    (toSat < 0.25 || HueDistance(bestHue, toHue) > 40))
                {
                    // Reference luminance: the declared colour
                    // when known, else a mid render luminance.
                    var refLum = pairs[0].From is { } pf ? Luminance(pf.R, pf.G, pf.B) : 110.0;
                    for (var i = 0; i < pixels.Length; i++)
                    {
                        var p = pixels[i];
                        var a = (int)((p >> 24) & 0xFF);
                        if (a < 16)
                            continue;
                        var r = (int)((p >> 16) & 0xFF);
                        var g = (int)((p >> 8) & 0xFF);
                        var b = (int)(p & 0xFF);
                        var (hue, sat, val) = Hsv(r, g, b);
                        if (sat < 0.15 || val < 24 || HueDistance(hue, bestHue) > 40)
                            continue;
                        pixels[i] = RecolouredPixel(a, r, g, b, refLum, to);
                        dominant++;
                    }
                    if (dominant > 0)
                        notes.Add($"dominant-hue shade fallback (hue ~{bestHue}°) recoloured {dominant}px to {pairs[0].ToLabel}");
                }
                else if (buckets[best] > 0)
                    notes.Add($"dominant-hue fallback skipped: dominant hue ~{bestHue}° ({buckets[best]}px) is already the target colour family or too small to be the model");
            }

            var total = exact + shade + dominant;
            if (total == 0)
                return new PngRecolourResult(null, 0,
                    "recolour skipped: " + (notes.Count > 0 ? string.Join("; ", notes) : "no pixels matched"));
            var detail = $"{total}px recoloured ({exact} exact, {shade} shade" +
                (dominant > 0 ? $", {dominant} dominant-hue" : "") + ")" +
                (notes.Count > 0 ? "; " + string.Join("; ", notes) : "");
            return new PngRecolourResult(EncodePngRect(width, height, pixels), total, detail);
        }
        catch (Exception ex)
        {
            return new PngRecolourResult(null, 0, $"recolour skipped: {ex.Message}");
        }
    }

    /// <summary>One pixel remapped to the target colour with
    /// its render shading preserved: chromatic targets scale
    /// by the pixel's luminance ratio against the declared
    /// colour; a black target becomes shaded dark grey (flat
    /// #000000 would erase the model's shape) and a white
    /// target shaded near-white, for the same reason.</summary>
    private static uint RecolouredPixel(int a, int r, int g, int b, double fromLum, (int R, int G, int B) to)
    {
        var lum = Luminance(r, g, b);
        int nr, ng, nb;
        if (Math.Max(to.R, Math.Max(to.G, to.B)) <= 16)
        {
            var grey = Math.Clamp((int)Math.Round(lum * 0.62), 8, 150);
            nr = ng = nb = grey;
        }
        else if (Math.Min(to.R, Math.Min(to.G, to.B)) >= 240)
        {
            var grey = Math.Clamp((int)Math.Round(255 - (255 - lum) * 0.45), 170, 255);
            nr = ng = nb = grey;
        }
        else
        {
            var f = Math.Clamp(lum / Math.Max(24.0, fromLum), 0.12, 1.75);
            nr = Math.Clamp((int)Math.Round(to.R * f), 0, 255);
            ng = Math.Clamp((int)Math.Round(to.G * f), 0, 255);
            nb = Math.Clamp((int)Math.Round(to.B * f), 0, 255);
        }
        return ((uint)a << 24) | ((uint)nr << 16) | ((uint)ng << 8) | (uint)nb;
    }

    private static double Luminance(int r, int g, int b) => 0.2126 * r + 0.7152 * g + 0.0722 * b;

    private static (double Hue, double Sat, int Val) Hsv(int r, int g, int b)
    {
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var delta = max - min;
        var sat = max == 0 ? 0 : delta / (double)max;
        double hue = 0;
        if (delta > 0)
        {
            if (max == r) hue = 60 * (((g - b) / (double)delta) % 6);
            else if (max == g) hue = 60 * ((b - r) / (double)delta + 2);
            else hue = 60 * ((r - g) / (double)delta + 4);
            if (hue < 0) hue += 360;
        }
        return (hue, sat, max);
    }

    private static double HueDistance(double a, double b)
    {
        var d = Math.Abs(a - b) % 360;
        return d > 180 ? 360 - d : d;
    }

    /// <summary>Decode a PNG to ARGB pixels, hand-rolled
    /// (no System.Drawing on the Linux harness): colour
    /// types 0/2/3/4/6 at bit depth 8 or 16 (palette 8),
    /// non-interlaced, all five row filters. Anything else
    /// returns null with the reason — the caller logs the
    /// skip and keeps the original image.</summary>
    public static (int Width, int Height, uint[] Pixels)? TryDecodePng(byte[] png, out string detail)
    {
        detail = "";
        try
        {
            if (png.Length < 8 || png[0] != 0x89 || png[1] != (byte)'P' || png[2] != (byte)'N' || png[3] != (byte)'G')
            {
                detail = "not a PNG";
                return null;
            }
            int width = 0, height = 0, bitDepth = 0, colorType = -1, interlace = 0;
            byte[]? palette = null;
            byte[]? trns = null;
            using var idat = new MemoryStream();
            var pos = 8;
            while (pos + 12 <= png.Length)
            {
                var len = (png[pos] << 24) | (png[pos + 1] << 16) | (png[pos + 2] << 8) | png[pos + 3];
                if (len < 0 || pos + 12 + len > png.Length)
                {
                    detail = "truncated PNG chunk";
                    return null;
                }
                var type = Encoding.ASCII.GetString(png, pos + 4, 4);
                var dataAt = pos + 8;
                switch (type)
                {
                    case "IHDR":
                        width = (png[dataAt] << 24) | (png[dataAt + 1] << 16) | (png[dataAt + 2] << 8) | png[dataAt + 3];
                        height = (png[dataAt + 4] << 24) | (png[dataAt + 5] << 16) | (png[dataAt + 6] << 8) | png[dataAt + 7];
                        bitDepth = png[dataAt + 8];
                        colorType = png[dataAt + 9];
                        interlace = png[dataAt + 12];
                        break;
                    case "PLTE":
                        palette = png.AsSpan(dataAt, len).ToArray();
                        break;
                    case "tRNS":
                        trns = png.AsSpan(dataAt, len).ToArray();
                        break;
                    case "IDAT":
                        idat.Write(png, dataAt, len);
                        break;
                    case "IEND":
                        pos = png.Length;
                        break;
                }
                if (type == "IEND")
                    break;
                pos += 12 + len;
            }
            var channels = colorType switch { 0 => 1, 2 => 3, 3 => 1, 4 => 2, 6 => 4, _ => 0 };
            if (width <= 0 || height <= 0 || width > 8192 || height > 8192 || channels == 0)
            {
                detail = $"unsupported PNG ({width}x{height}, colour type {colorType})";
                return null;
            }
            if (interlace != 0)
            {
                detail = "interlaced PNG not supported";
                return null;
            }
            if (bitDepth != 8 && bitDepth != 16 || (colorType == 3 && bitDepth != 8))
            {
                detail = $"unsupported PNG bit depth {bitDepth} for colour type {colorType}";
                return null;
            }
            if (colorType == 3 && palette is null)
            {
                detail = "palette PNG without PLTE";
                return null;
            }
            var bytesPerSample = bitDepth / 8;
            var rowBytes = width * channels * bytesPerSample;
            var expected = height * (1 + rowBytes);
            idat.Position = 0;
            using var rawMs = new MemoryStream();
            using (var zs = new ZLibStream(idat, CompressionMode.Decompress, leaveOpen: true))
                zs.CopyTo(rawMs);
            var raw = rawMs.ToArray();
            if (raw.Length < expected)
            {
                detail = $"PNG pixel data short ({raw.Length} of {expected} bytes)";
                return null;
            }
            // Unfilter in place into rows, then expand to ARGB.
            var bpp = Math.Max(1, channels * bytesPerSample);
            var rows = new byte[height][];
            for (var y = 0; y < height; y++)
            {
                var filter = raw[y * (1 + rowBytes)];
                var row = new byte[rowBytes];
                Array.Copy(raw, y * (1 + rowBytes) + 1, row, 0, rowBytes);
                var prev = y > 0 ? rows[y - 1] : null;
                for (var x = 0; x < rowBytes; x++)
                {
                    var left = x >= bpp ? row[x - bpp] : 0;
                    var up = prev is not null ? prev[x] : 0;
                    var upLeft = prev is not null && x >= bpp ? prev[x - bpp] : 0;
                    var add = filter switch
                    {
                        0 => 0,
                        1 => left,
                        2 => up,
                        3 => (left + up) / 2,
                        4 => Paeth(left, up, upLeft),
                        _ => -1,
                    };
                    if (add < 0)
                    {
                        detail = $"unsupported PNG row filter {filter}";
                        return null;
                    }
                    row[x] = (byte)(row[x] + add);
                }
                rows[y] = row;
            }
            var pixels = new uint[width * height];
            for (var y = 0; y < height; y++)
            {
                var row = rows[y];
                for (var x = 0; x < width; x++)
                {
                    var at = x * channels * bytesPerSample;
                    int Sample(int c) => row[at + c * bytesPerSample]; // high byte at 16-bit
                    int r, g, b, a = 255;
                    switch (colorType)
                    {
                        case 0:
                            r = g = b = Sample(0);
                            if (trns is { Length: >= 2 } && bitDepth == 8 && Sample(0) == trns[1])
                                a = 0;
                            break;
                        case 2:
                            r = Sample(0); g = Sample(1); b = Sample(2);
                            break;
                        case 3:
                            var idx = Sample(0);
                            if (palette is null || idx * 3 + 2 >= palette.Length)
                            {
                                detail = "palette index out of range";
                                return null;
                            }
                            r = palette[idx * 3]; g = palette[idx * 3 + 1]; b = palette[idx * 3 + 2];
                            if (trns is not null && idx < trns.Length)
                                a = trns[idx];
                            break;
                        case 4:
                            r = g = b = Sample(0);
                            a = Sample(1);
                            break;
                        default: // 6 RGBA
                            r = Sample(0); g = Sample(1); b = Sample(2); a = Sample(3);
                            break;
                    }
                    pixels[y * width + x] = ((uint)a << 24) | ((uint)r << 16) | ((uint)g << 8) | (uint)b;
                }
            }
            return (width, height, pixels);
        }
        catch (Exception ex)
        {
            detail = $"PNG decode failed ({ex.Message})";
            return null;
        }
    }

    private static int Paeth(int left, int up, int upLeft)
    {
        var p = left + up - upLeft;
        var pa = Math.Abs(p - left);
        var pb = Math.Abs(p - up);
        var pc = Math.Abs(p - upLeft);
        return pa <= pb && pa <= pc ? left : pb <= pc ? up : upLeft;
    }

    /// <summary>Recolour every embedded `; thumbnail begin`
    /// PNG block in G-code text (the printer/dashboard
    /// preview inside a plate's plate_1.gcode). Blocks that
    /// do not decode or match nothing are kept byte-for-byte
    /// and named in Detail. Returns the (possibly unchanged)
    /// text, blocks recoloured, total pixels, and detail.
    /// Never throws.</summary>
    public static (string Text, int Blocks, int Pixels, string Detail) RecolourEmbeddedThumbnails(
        string gcode, IReadOnlyList<(string? FromHex, string ToHex)> map)
    {
        try
        {
            if (!gcode.Contains("thumbnail begin", StringComparison.OrdinalIgnoreCase))
                return (gcode, 0, 0, "no embedded thumbnail block");
            var lines = gcode.Split('\n');
            var outLines = new List<string>(lines.Length);
            var blocks = 0;
            var pixelsTotal = 0;
            var notes = new List<string>();
            var i = 0;
            while (i < lines.Length)
            {
                var m = ThumbnailBegin.Match(lines[i].Trim());
                if (!m.Success)
                {
                    outLines.Add(lines[i]);
                    i++;
                    continue;
                }
                var w = m.Groups[1].Value;
                var h = m.Groups[2].Value;
                var sb = new StringBuilder();
                var j = i + 1;
                while (j < lines.Length && !ThumbnailEnd.IsMatch(lines[j].Trim()))
                {
                    var t = lines[j].Trim();
                    if (t.StartsWith(";", StringComparison.Ordinal))
                        sb.Append(t[1..].Trim());
                    j++;
                }
                if (j >= lines.Length)
                {
                    // Unterminated block: keep the rest as-is.
                    notes.Add($"embedded thumbnail {w}x{h} skipped: unterminated block");
                    for (; i < lines.Length; i++)
                        outLines.Add(lines[i]);
                    break;
                }
                byte[]? png = null;
                try { png = Convert.FromBase64String(sb.ToString()); } catch { /* noted below */ }
                var result = png is null
                    ? new PngRecolourResult(null, 0, "recolour skipped: thumbnail base64 does not decode")
                    : TryRecolourPng(png, map);
                if (result.Png is null)
                {
                    notes.Add($"embedded thumbnail {w}x{h} {result.Detail}");
                    for (var k = i; k <= j; k++)
                        outLines.Add(lines[k]);
                }
                else
                {
                    var b64 = Convert.ToBase64String(result.Png);
                    outLines.Add($"; thumbnail begin {w}x{h} {result.Png.Length}");
                    for (var k = 0; k < b64.Length; k += 76)
                        outLines.Add("; " + b64.Substring(k, Math.Min(76, b64.Length - k)));
                    outLines.Add("; thumbnail end");
                    blocks++;
                    pixelsTotal += result.PixelsRecoloured;
                    notes.Add($"embedded thumbnail {w}x{h} {result.Detail}");
                }
                i = j + 1;
            }
            return (blocks > 0 ? string.Join('\n', outLines) : gcode, blocks, pixelsTotal,
                notes.Count > 0 ? string.Join("; ", notes) : "no embedded thumbnail block");
        }
        catch (Exception ex)
        {
            return (gcode, 0, 0, $"embedded thumbnail recolour skipped: {ex.Message}");
        }
    }

    // ---- QOI (hand-rolled: the format is designed to be tiny) ----

    /// <summary>Encode a size×size ARGB buffer as QOI
    /// (channels 4, colorspace 0). Ops used: INDEX, DIFF,
    /// LUMA, RUN, RGB, RGBA. A correct, compact encoder —
    /// every pixel is emitted exactly once, in order.</summary>
    public static byte[] EncodeQoi(int size, uint[] pixels)
    {
        if (pixels.Length != size * size)
            throw new ArgumentException("Pixel buffer does not match the size.", nameof(pixels));
        using var ms = new MemoryStream();
        ms.Write(Encoding.ASCII.GetBytes("qoif"), 0, 4);
        void Be32(uint v)
        {
            ms.WriteByte((byte)((v >> 24) & 0xFF));
            ms.WriteByte((byte)((v >> 16) & 0xFF));
            ms.WriteByte((byte)((v >> 8) & 0xFF));
            ms.WriteByte((byte)(v & 0xFF));
        }
        Be32((uint)size);
        Be32((uint)size);
        ms.WriteByte(4); // channels RGBA
        ms.WriteByte(0); // colorspace sRGB
        var index = new uint[64];
        uint prev = 0x00000000u; // QOI starts from transparent black
        var run = 0;
        void FlushRun()
        {
            if (run <= 0)
                return;
            ms.WriteByte((byte)(0xC0 | (run - 1)));
            run = 0;
        }
        foreach (var px in pixels)
        {
            if (px == prev)
            {
                run++;
                if (run == 62)
                    FlushRun();
                continue;
            }
            FlushRun();
            var pr = (byte)((prev >> 16) & 0xFF);
            var pg = (byte)((prev >> 8) & 0xFF);
            var pb = (byte)(prev & 0xFF);
            var pa = (byte)((prev >> 24) & 0xFF);
            var r = (byte)((px >> 16) & 0xFF);
            var g = (byte)((px >> 8) & 0xFF);
            var b = (byte)(px & 0xFF);
            var a = (byte)((px >> 24) & 0xFF);
            var hash = (r * 3 + g * 5 + b * 7 + a * 11) % 64;
            if (index[hash] == px)
            {
                ms.WriteByte((byte)hash); // QOI_OP_INDEX
            }
            else
            {
                index[hash] = px;
                if (a == pa)
                {
                    var dr = r - pr;
                    var dg = g - pg;
                    var db = b - pb;
                    var drDg = dr - dg;
                    var dbDg = db - dg;
                    if (dr is >= -2 and <= 1 && dg is >= -2 and <= 1 && db is >= -2 and <= 1)
                    {
                        ms.WriteByte((byte)(0x40 | ((dr + 2) << 4) | ((dg + 2) << 2) | (db + 2))); // DIFF
                    }
                    else if (dg is >= -32 and <= 31 && drDg is >= -8 and <= 7 && dbDg is >= -8 and <= 7)
                    {
                        ms.WriteByte((byte)(0x80 | (dg + 32))); // LUMA
                        ms.WriteByte((byte)(((drDg + 8) << 4) | (dbDg + 8)));
                    }
                    else
                    {
                        ms.WriteByte(0xFE); // QOI_OP_RGB
                        ms.WriteByte(r);
                        ms.WriteByte(g);
                        ms.WriteByte(b);
                    }
                }
                else
                {
                    ms.WriteByte(0xFF); // QOI_OP_RGBA
                    ms.WriteByte(r);
                    ms.WriteByte(g);
                    ms.WriteByte(b);
                    ms.WriteByte(a);
                }
            }
            prev = px;
        }
        FlushRun();
        ms.Write(new byte[] { 0, 0, 0, 0, 0, 0, 0, 1 }, 0, 8); // end marker
        return ms.ToArray();
    }

    // ---- G-code header thumbnail block ----

    /// <summary>Inject a PNG thumbnail into G-code as the
    /// OrcaSlicer block: `; THUMBNAIL_BLOCK_START`,
    /// `; thumbnail begin WxH <bytes>`, `; `-prefixed base64
    /// lines (78 chars each), `; thumbnail end`,
    /// `; THUMBNAIL_BLOCK_END`, inserted after
    /// `; HEADER_BLOCK_END` when the file has one, else
    /// immediately before the first non-comment line. An
    /// existing thumbnail block is left alone (the slicer's
    /// own block wins — never two blocks). Returns the file
    /// text unchanged when there is no line to anchor on.
    /// The caller writes the result via temp file + rename
    /// and verifies the new file is not smaller than the old
    /// one; this function is pure string work.</summary>

    /// <summary>U1 THUMBNAILS (2026.1211.2015): guarantee a
    /// plain-G-code file carries the required thumbnail
    /// blocks before it is uploaded to the U1. Files sliced
    /// before the required-size fix (or hand-sliced, or
    /// served from cache) may carry only the slicer's 300
    /// block or none at all. Returns (path to upload,
    /// injected): the original path when 48+300 are already
    /// present or nothing could be rendered (never blocks
    /// the print), else a temp copy with the missing blocks
    /// injected — caller deletes it when it differs.</summary>
    public static async Task<(string Path, bool Injected)> EnsureThumbnailsInGcodeAsync(string gcodePath, CancellationToken ct)
    {
        try
        {
            var present = new HashSet<int>();
            using (var reader = new StreamReader(gcodePath))
            {
                string? line; var scanned = 0;
                while ((line = await reader.ReadLineAsync(ct)) != null && scanned++ < 20000)
                {
                    var m = ThumbnailBegin.Match(line.Trim());
                    if (m.Success && int.TryParse(m.Groups[1].Value, out var w)) present.Add(w);
                    if (present.Contains(32) && present.Contains(48) && present.Contains(300)) break;
                }
            }
            if (present.Contains(32) && present.Contains(48) && present.Contains(300))
                return (gcodePath, false);
            var preview = await ParsePreviewAsync(gcodePath, ct);
            if (!preview.Layers.Any(l => l.Polylines.Count > 0))
                return (gcodePath, false);
            var rendered = RenderThumbnails(preview, RequiredSpecs());
            var text = await File.ReadAllTextAsync(gcodePath, ct);
            var injected = InjectMissingThumbnails(text, rendered);
            if (injected == text)
                return (gcodePath, false);
            var tmp = Path.Combine(Path.GetTempPath(), "c3d-u1-thumb-" + Guid.NewGuid().ToString("N") + ".gcode");
            await File.WriteAllTextAsync(tmp, injected, ct);
            return (tmp, true);
        }
        catch
        {
            return (gcodePath, false);
        }
    }

    /// <summary>U1 THUMBNAIL FIX (2026.1206.1804): inject every
    /// configured-size thumbnail block that is MISSING from the
    /// G-code. The old InjectThumbnail bailed out when ANY
    /// `; thumbnail begin` block existed ("slicer already wrote
    /// one") — but Snapmaker Orca writes only the 300x300 block
    /// though the config lists 48x48/PNG, 300x300/PNG, and the
    /// U1 touchscreen needs the 48x48 block too: without it the
    /// U1 shows the generic file icon (filename only, no image).
    /// This parses the sizes already present, renders nothing
    /// itself, and inserts one block per missing PNG size in
    /// ascending order, before the first existing block larger
    /// than it (so the file keeps config order, e.g. 48 ahead
    /// of the slicer's 300) or after the last block when none
    /// is larger — or at the header anchor when the file
    /// carries no block at all. The
    /// text is returned unchanged when nothing is missing, so
    /// callers can still detect "no injection happened" by
    /// equality. A missing-size injection never fails the
    /// slice: callers treat an unchanged text as "report the
    /// original".</summary>
    public static string InjectMissingThumbnails(string gcode, IReadOnlyList<RenderedThumbnail> rendered)
    {
        var missing = rendered
            .Where(r => string.Equals(r.Format, "png", StringComparison.OrdinalIgnoreCase) && r.Bytes.Length > 0)
            .GroupBy(r => r.Size)
            .Select(g => g.First())
            .OrderBy(r => r.Size)
            .ToList();
        if (missing.Count == 0)
            return gcode;
        var lines = gcode.Split('\n');
        // Collect the thumbnail block spans already in the file:
        // (size, start line, end line). The slicer writes its
        // blocks in config order, so the spans are ascending.
        var spans = new List<(int Size, int Start, int End)>();
        var present = new HashSet<int>();
        var pendingStart = -1;
        var pendingSize = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            var t = lines[i].Trim();
            if (t == "; THUMBNAIL_BLOCK_START")
            {
                pendingStart = i;
                continue;
            }
            var m = ThumbnailBegin.Match(t);
            if (m.Success && int.TryParse(m.Groups[1].Value, out var w) && int.TryParse(m.Groups[2].Value, out var h) && w == h)
            {
                present.Add(w);
                pendingSize = w;
                if (pendingStart < 0)
                    pendingStart = i;
                continue;
            }
            if ((t == "; THUMBNAIL_BLOCK_END" || ThumbnailEnd.IsMatch(t)) && pendingSize >= 0)
            {
                spans.Add((pendingSize, pendingStart, i));
                pendingStart = -1;
                pendingSize = -1;
            }
        }
        missing = missing.Where(r => !present.Contains(r.Size)).ToList();
        if (missing.Count == 0)
            return gcode;
        // Anchor: before the first existing block larger than the
        // smallest missing size (keeps the blocks in config order,
        // e.g. 48 ahead of the slicer's 300); after the last block
        // when none is larger; else the header anchor the old code
        // used when the file carries no block at all.
        var anchor = -1;
        foreach (var span in spans)
        {
            if (span.Size > missing[0].Size)
            {
                anchor = span.Start;
                break;
            }
        }
        if (anchor < 0 && spans.Count > 0)
            anchor = spans[^1].End + 1;
        if (anchor < 0)
        {
            for (var i = 0; i < lines.Length; i++)
            {
                var t = lines[i].Trim();
                if (t == "; HEADER_BLOCK_END")
                {
                    anchor = i + 1;
                    break;
                }
                if (t.Length == 0 || t[0] == ';')
                    continue;
                anchor = i;
                break;
            }
        }
        if (anchor < 0)
            return gcode;
        var sb = new StringBuilder();
        foreach (var r in missing)
        {
            var b64 = Convert.ToBase64String(r.Bytes);
            sb.Append("; THUMBNAIL_BLOCK_START\n");
            sb.Append("; thumbnail begin ").Append(r.Size).Append('x').Append(r.Size).Append(' ').Append(r.Bytes.Length).Append('\n');
            for (var i = 0; i < b64.Length; i += 76)
                sb.Append("; ").Append(b64, i, Math.Min(76, b64.Length - i)).Append('\n');
            sb.Append("; thumbnail end\n");
            sb.Append("; THUMBNAIL_BLOCK_END\n");
        }
        var outLines = new List<string>(lines.Length + sb.Length / 78 + 3);
        for (var i = 0; i < lines.Length; i++)
        {
            if (i == anchor)
                outLines.Add(sb.ToString().TrimEnd('\n'));
            outLines.Add(lines[i]);
        }
        return string.Join('\n', outLines);
    }

    /// <summary>Single-size wrapper kept for the existing
    /// callers: injects the one block when its size is
    /// missing, and leaves the text alone when it is already
    /// present. (Before 1804 this bailed out whenever ANY
    /// thumbnail block existed, so a file with only the
    /// 300x300 block never got its 48x48 — the U1 defect.)</summary>
    public static string InjectThumbnail(string gcode, byte[] png, int size)
    {
        if (png.Length == 0)
            return gcode;
        return InjectMissingThumbnails(gcode, new[] { new RenderedThumbnail(size, "png", png) });
    }


    public static (int W,int H)? PngSize(byte[] png)
    {
        if (png.Length < 24 || png[0]!=0x89 || png[1]!=(byte)'P' || png[2]!=(byte)'N' || png[3]!=(byte)'G') return null;
        int w=(png[16]<<24)|(png[17]<<16)|(png[18]<<8)|png[19];
        int h=(png[20]<<24)|(png[21]<<16)|(png[22]<<8)|png[23];
        return w>0&&h>0?(w,h):null;
    }
    public static byte[]? ExtractPlatePngFrom3mf(string? path,int plate=1)
    {
        if(string.IsNullOrWhiteSpace(path)||!File.Exists(path))return null;
        try{using var zip=ZipFile.OpenRead(path);
          foreach(var n in new[]{$"Metadata/plate_{Math.Max(1,plate)}.png",$"Metadata/top_{Math.Max(1,plate)}.png","Metadata/plate_1.png","Metadata/top_1.png"}){
            var e=zip.GetEntry(n); if(e is null)continue;
            using var ms=new MemoryStream(); e.Open().CopyTo(ms); var b=ms.ToArray();
            if(PngSize(b) is not null)return b;
          }}catch{}
        return null;
    }
    /// <summary>Inject a PNG at its truthful dimensions when
    /// no block of that width exists (source plate fallback).</summary>
    public static string InjectSizedPng(string gcode, byte[] png)
    {
        var size=PngSize(png); if(size is null)return gcode;
        if(Regex.IsMatch(gcode,$@"thumbnail\s+begin\s+{size.Value.W}x{size.Value.H}\s"))return gcode;
        var b64=Convert.ToBase64String(png); var sb=new StringBuilder();
        sb.Append("; THUMBNAIL_BLOCK_START\n");
        sb.Append($"; thumbnail begin {size.Value.W}x{size.Value.H} {png.Length}\n");
        for(var i=0;i<b64.Length;i+=76)sb.Append("; ").Append(b64,i,Math.Min(76,b64.Length-i)).Append('\n');
        sb.Append("; thumbnail end\n; THUMBNAIL_BLOCK_END\n");
        var lines=gcode.Split('\n'); var anchor=0;
        for(var i=0;i<lines.Length;i++){var tr=lines[i].Trim();
          if(tr=="; HEADER_BLOCK_END"){anchor=i+1;break;}
          if(tr.Length>0&&tr[0]!=';'){anchor=i;break;}}
        var outLines=new List<string>(lines);
        outLines.Insert(anchor,sb.ToString().TrimEnd('\n'));
        return string.Join('\n',outLines);
    }
    /// <summary>Verify required Moonraker blocks decode as PNG
    /// with matching IHDR dims + byte counts. Returns missing.</summary>
    public static IReadOnlyList<int> VerifyRequiredThumbnails(string gcode)
    {
        var found=new HashSet<int>(); var lines=gcode.Split('\n');
        for(var i=0;i<lines.Length;i++){
          var m=ThumbnailBegin.Match(lines[i].Trim()); if(!m.Success)continue;
          int w=int.Parse(m.Groups[1].Value),h=int.Parse(m.Groups[2].Value),bytes=int.Parse(m.Groups[3].Value);
          var sb=new StringBuilder();
          for(var j=i+1;j<lines.Length;j++){var tr=lines[j].Trim();
            if(ThumbnailEnd.IsMatch(tr))break;
            if(tr.StartsWith(";"))sb.Append(tr.TrimStart(';').Trim());}
          try{var png=Convert.FromBase64String(sb.ToString());
            if(png.Length==bytes&&PngSize(png) is { } s&&s.W==w&&s.H==h)found.Add(w);}catch{}
        }
        return RequiredSizes.Where(s=>!found.Contains(s)).ToList();
    }
    public static IReadOnlyList<int> VerifyRequiredThumbnailsInFile(string path)
    {
        try{using var fs=File.OpenRead(path);var buf=new byte[Math.Min(fs.Length,8*1024*1024)];
          var n=fs.Read(buf,0,buf.Length);return VerifyRequiredThumbnails(Encoding.UTF8.GetString(buf,0,n));}
        catch{return RequiredSizes.ToList();}
    }

    /// <summary>Read back a `; thumbnail begin` block: the
    /// size and the decoded PNG bytes. Null when the file
    /// carries no block or the block does not decode.</summary>
    public static (int Width, int Height, byte[] Png)? ExtractThumbnail(string gcode)
    {
        string? b64 = null;
        int w = 0, h = 0;
        var inBlock = false;
        var sb = new StringBuilder();
        foreach (var raw in gcode.Split('\n'))
        {
            var t = raw.Trim();
            if (!inBlock)
            {
                var m = ThumbnailBegin.Match(t);
                if (m.Success)
                {
                    w = int.Parse(m.Groups[1].Value);
                    h = int.Parse(m.Groups[2].Value);
                    inBlock = true;
                }
                continue;
            }
            if (ThumbnailEnd.IsMatch(t))
            {
                b64 = sb.ToString();
                break;
            }
            if (t.StartsWith("; ", StringComparison.Ordinal))
                sb.Append(t[2..].Trim());
            else if (t.StartsWith(";", StringComparison.Ordinal))
                sb.Append(t[1..].Trim());
        }
        if (b64 is null)
            return null;
        try
        {
            var png = Convert.FromBase64String(b64);
            return png.Length == 0 ? null : (w, h, png);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Read a process preset's thumbnail ask: the
    /// preset JSON's `thumbnails` value, e.g.
    /// "300x300/PNG" or "96x96/PNG, 300x300/PNG", or the
    /// `thumbnails_format` value when `thumbnails` carries
    /// no format. Returns up to 8 specs, sizes 8–1024 px,
    /// formats "png" or "qoi" — a JPG ask falls back to PNG
    /// (no JPEG encoder in v1) and the caller records the
    /// real format. Any missing/unparseable value returns
    /// the default single 300×300 PNG spec.</summary>
    public static IReadOnlyList<ThumbnailSpec> ThumbnailSpecsFromPreset(string presetJsonPath)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(presetJsonPath));
            string? raw = null;
            if (doc.RootElement.TryGetProperty("thumbnails", out var el) && el.ValueKind == System.Text.Json.JsonValueKind.String)
                raw = el.GetString();
            if (string.IsNullOrWhiteSpace(raw))
                return RequiredSpecs();
            var specs = new List<ThumbnailSpec>();
            foreach (var part in raw.Split(','))
            {
                var m = ThumbnailSpecText.Match(part.Trim());
                if (!m.Success)
                    continue;
                var size = int.Parse(m.Groups[1].Value);
                var format = m.Groups[3].Value.ToUpperInvariant() switch
                {
                    "QOI" => "qoi",
                    "JPG" or "JPEG" => "png",
                    _ => "png",
                };
                if (size < 8 || size > 1024)
                    continue;
                specs.Add(new ThumbnailSpec(size, format));
                if (specs.Count >= MaxThumbnailSpecs)
                    break;
            }
            return specs.Count == 0 ? RequiredSpecs() : WithRequired(specs);
        }
        catch
        {
            return RequiredSpecs();
        }
    }
}
