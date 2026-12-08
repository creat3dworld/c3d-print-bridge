// C3D Print Bridge — U1 plate-slice harness (2026.1207).
//
// WHAT IT COVERS:
//   1. The converter (tools/3mf-to-stl.py, run through python3)
//      on a synthetic multi-plate 3MF fixture mirroring the real
//      Bambu structure (config plates + model_instance object_ids
//      + plate JSONs with local bboxes + build items at plate-cell
//      offsets, including an oversize-plate case):
//        - old (default) path merges every plate into one STL
//          wider/deeper than the 270 mm bed — the exit -50
//          condition ("Nothing to be sliced").
//        - --plate 1 / --plate 2 export only that plate's items,
//          recentered into the plate's own frame, fitting the bed.
//        - --plate 3 is 300 mm wide: --bed 270x270 fails with the
//          exact human-readable oversize error; without --bed it
//          exports at full width (the plate really is oversize).
//        - --plate 4 / --plate 0 fail with the plate-missing /
//          plate-number errors.
//        - a wipe_tower JSON entry sized to match a build item is
//          ignored when recovering the plate offset.
//   2. Single-plate no-regression: cube20.3mf converts identically
//      via the default path and --plate 1.
//   3. The real Fancy Ornaments file (guarded: skipped when the
//      workspace copy is absent): old path merges to 375.6 x 379.9
//      mm, --plate 1 is one 85 x 85 mm ornament that fits.
//   4. SliceEngine.TryBedMm (internal, via reflection): U1-style
//      printable_area -> "270x270", Bambu -> "256x256", array form,
//      garbage / missing / empty -> null (fail-open).
//   5. SliceEngine.ConverterError (internal, via reflection): the
//      converter's stderr JSON error -> plain words; non-JSON text
//      passes through unchanged.
//   6. PlateCache.Fingerprint conversion marker: "plate" keys apart
//      from "" (stale merged-STL plates never serve), "" keeps the
//      historical key exactly (Bambu / quantity / STL plates still
//      hit their cache), marker is case-insensitive.
//   7. Code-verified wiring anchors: SlicePoller + SliceService pass
//      plate + bed to Convert3mfToStlAsync; SliceEngine builds the
//      --plate / --bed arguments, parses the converter error JSON,
//      and names the predates-plate-selection case.
//
// Exit code 0 = all pass. No printer, no live dashboard, no 3d1PC,
// no Orca binary — the live end-to-end Orca run on the shop PC is
// still owed. Runs on Linux (net8.0-windows with
// EnableWindowsTargeting).
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using C3DBridge;

var passed = 0;
var failed = 0;
var failures = new List<string>();

void Check(string name, bool ok, string detail = "")
{
    if (ok) { passed++; Console.WriteLine($"  PASS {name}"); }
    else { failed++; failures.Add(name + (detail.Length > 0 ? " — " + detail : "")); Console.WriteLine($"  FAIL {name}{(detail.Length > 0 ? " — " + detail : "")}"); }
}

void Section(string name) => Console.WriteLine($"\n[{name}]");

var root = Path.Combine(Path.GetTempPath(), "u1-plate-harness-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(root);

// The repo root: walk up from the harness exe until the bridge
// tree (tools/3mf-to-stl.py + src/C3DBridge) is found.
string? FindRepoRoot()
{
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "tools", "3mf-to-stl.py"))
            && File.Exists(Path.Combine(dir.FullName, "src", "C3DBridge", "C3DBridge.csproj")))
            return dir.FullName;
        dir = dir.Parent;
    }
    return null;
}

var repoRoot = FindRepoRoot();
Check("repo root found (tools/3mf-to-stl.py + src/C3DBridge)", repoRoot is not null, repoRoot ?? "not found");
if (repoRoot is null) { Console.WriteLine($"\n{passed} passed, {failed} failed."); return 1; }
var converter = Path.Combine(repoRoot, "tools", "3mf-to-stl.py");

// ---------- Fixture: synthetic 3-plate Bambu-style 3MF ----------
// Plate 1: 20 mm cube at (128, 128) — the plate-1 cell.
// Plate 2: 30 mm cube at (435.2, 128) — the plate-2 cell.
// Plate 3: 300 x 20 mm box at (128, -179.2) — oversize for a
// 270 mm bed. Config identify_ids (7001..7003) deliberately
// differ from the plate-JSON ids (9001..9003): the converter
// must match by bbox SIZE, never by id — exactly like the real
// files, where config identify_id 1477 and JSON id 1800 name
// the same Snowman Body.
string BoxMesh(double hx, double hy, double hz)
{
    // 8 vertices, 12 triangles; z sits on the bed (0..hz).
    var v = new (double, double, double)[]
    {
        (-hx, -hy, 0), (hx, -hy, 0), (hx, hy, 0), (-hx, hy, 0),
        (-hx, -hy, hz), (hx, -hy, hz), (hx, hy, hz), (-hx, hy, hz),
    };
    var t = new (int, int, int)[]
    {
        (0, 2, 1), (0, 3, 2), (4, 5, 6), (4, 6, 7),
        (0, 1, 5), (0, 5, 4), (3, 7, 6), (3, 6, 2),
        (1, 2, 6), (1, 6, 5), (0, 4, 7), (0, 7, 3),
    };
    var verts = string.Join("\n", v.Select(p =>
        $"          <vertex x=\"{p.Item1}\" y=\"{p.Item2}\" z=\"{p.Item3}\" />"));
    var tris = string.Join("\n", t.Select(p =>
        $"          <triangle v1=\"{p.Item1}\" v2=\"{p.Item2}\" v3=\"{p.Item3}\" />"));
    return $"        <vertices>\n{verts}\n        </vertices>\n        <triangles>\n{tris}\n        </triangles>\n";
}

string ModelXml() =>
    "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
    "<model unit=\"millimeter\">\n  <resources>\n" +
    $"    <object id=\"2\" type=\"model\"><mesh>\n{BoxMesh(10, 10, 20)}      </mesh></object>\n" +
    $"    <object id=\"4\" type=\"model\"><mesh>\n{BoxMesh(15, 15, 30)}      </mesh></object>\n" +
    $"    <object id=\"6\" type=\"model\"><mesh>\n{BoxMesh(150, 10, 20)}      </mesh></object>\n" +
    "  </resources>\n  <build>\n" +
    "    <item objectid=\"2\" transform=\"1 0 0 0 1 0 0 0 1 128 128 0\" />\n" +
    "    <item objectid=\"4\" transform=\"1 0 0 0 1 0 0 0 1 435.2 128 0\" />\n" +
    "    <item objectid=\"6\" transform=\"1 0 0 0 1 0 0 0 1 128 -179.2 0\" />\n" +
    "  </build>\n</model>\n";

string ConfigXml() =>
    "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<config>\n" +
    "  <plate>\n    <metadata key=\"plater_id\" value=\"1\"/>\n" +
    "    <model_instance><metadata key=\"object_id\" value=\"2\"/><metadata key=\"instance_id\" value=\"0\"/><metadata key=\"identify_id\" value=\"7001\"/></model_instance>\n  </plate>\n" +
    "  <plate>\n    <metadata key=\"plater_id\" value=\"2\"/>\n" +
    "    <model_instance><metadata key=\"object_id\" value=\"4\"/><metadata key=\"instance_id\" value=\"0\"/><metadata key=\"identify_id\" value=\"7002\"/></model_instance>\n  </plate>\n" +
    "  <plate>\n    <metadata key=\"plater_id\" value=\"3\"/>\n" +
    "    <model_instance><metadata key=\"object_id\" value=\"6\"/><metadata key=\"instance_id\" value=\"0\"/><metadata key=\"identify_id\" value=\"7003\"/></model_instance>\n  </plate>\n" +
    "</config>\n";

string PlateJson(double x0, double y0, double x1, double y1, string id, string name, bool wipeTowerDecoy = false)
{
    // The decoy is listed FIRST and sized to match the cube:
    // without the wipe-tower name skip the converter would
    // match it and recover a wrong (118, 118) offset.
    var decoy = wipeTowerDecoy
        ? "{\"id\": \"9999\", \"name\": \"wipe_tower\", \"bbox\": [0, 0, 20, 20]}, "
        : "";
    return "{\"bbox_all\": [" + x0 + ", " + y0 + ", " + x1 + ", " + y1 + "], \"bbox_objects\": [" + decoy + "{\"id\": \"" + id + "\", \"name\": \"" + name + "\", \"bbox\": [" + x0 + ", " + y0 + ", " + x1 + ", " + y1 + "]}]}";
}

var fixturePath = Path.Combine(root, "three-plate.3mf");
using (var zip = ZipFile.Open(fixturePath, ZipArchiveMode.Create))
{
    void Add(string name, string text)
    {
        var e = zip.CreateEntry(name);
        using var w = new StreamWriter(e.Open());
        w.Write(text);
    }
    Add("3D/3dmodel.model", ModelXml());
    Add("Metadata/model_settings.config", ConfigXml());
    Add("Metadata/plate_1.json", PlateJson(118, 118, 138, 138, "9001", "cube-a.stl", wipeTowerDecoy: true));
    Add("Metadata/plate_2.json", PlateJson(113, 113, 143, 143, "9002", "cube-b.stl"));
    Add("Metadata/plate_3.json", PlateJson(-22, 118, 278, 138, "9003", "box-c.stl"));
}

// ---------- Converter runner + binary STL reader ----------
(int Exit, string StdOut, string StdErr) RunConverter(string input, string output, string extraArgs)
{
    var psi = new System.Diagnostics.ProcessStartInfo
    {
        FileName = "python3",
        Arguments = $"\"{converter}\" --in \"{input}\" --out \"{output}\"{extraArgs}",
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true,
    };
    using var proc = System.Diagnostics.Process.Start(psi)!;
    var stdout = proc.StandardOutput.ReadToEnd();
    var stderr = proc.StandardError.ReadToEnd();
    proc.WaitForExit();
    return (proc.ExitCode, stdout, stderr);
}

(bool Ok, int Triangles, double MinX, double MinY, double MaxX, double MaxY) ReadStl(string path)
{
    using var fs = File.OpenRead(path);
    using var br = new BinaryReader(fs);
    br.ReadBytes(80); // binary STL header
    var tris = br.ReadUInt32(); // triangle count at offset 80
    double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
    for (var i = 0; i < tris; i++)
    {
        br.ReadBytes(12); // normal
        for (var v = 0; v < 3; v++)
        {
            var x = br.ReadSingle(); var y = br.ReadSingle(); br.ReadSingle();
            minX = Math.Min(minX, x); maxX = Math.Max(maxX, x);
            minY = Math.Min(minY, y); maxY = Math.Max(maxY, y);
        }
        br.ReadUInt16();
    }
    return (true, (int)tris, minX, minY, maxX, maxY);
}

string? SummaryError(string stderr)
{
    // The converter reports failures as one JSON line on stderr.
    try
    {
        using var doc = JsonDocument.Parse(stderr.Trim());
        if (doc.RootElement.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String)
            return err.GetString();
    }
    catch { /* not JSON */ }
    return null;
}

bool Near(double a, double b, double tol = 0.01) => Math.Abs(a - b) <= tol;

// ---------- §1 Converter: synthetic fixture ----------
Section("converter — synthetic 3-plate fixture");
{
    var oldOut = Path.Combine(root, "old.stl");
    var r = RunConverter(fixturePath, oldOut, "");
    Check("old (default) path converts", r.Exit == 0, r.StdErr.Trim());
    var old = ReadStl(oldOut);
    Check("old path merges all plates wider than the 270 bed (the -50 condition)",
        old.MaxX - old.MinX > 270, $"width={old.MaxX - old.MinX:0.0} mm");
    Check("old path merges all plates deeper than the 270 bed",
        old.MaxY - old.MinY > 270, $"depth={old.MaxY - old.MinY:0.0} mm");
    Check("old path carries every triangle (12 x 3)", old.Triangles == 36, $"triangles={old.Triangles}");

    var p1Out = Path.Combine(root, "p1.stl");
    r = RunConverter(fixturePath, p1Out, " --plate 1");
    Check("--plate 1 converts", r.Exit == 0, r.StdErr.Trim());
    var p1 = ReadStl(p1Out);
    Check("--plate 1 bounds are the plate-1 cube in its own frame",
        Near(p1.MinX, 118) && Near(p1.MinY, 118) && Near(p1.MaxX, 138) && Near(p1.MaxY, 138),
        $"[{p1.MinX:0.00},{p1.MinY:0.00}]-[{p1.MaxX:0.00},{p1.MaxY:0.00}]");
    Check("--plate 1 carries only the plate-1 cube (12 triangles)", p1.Triangles == 12, $"triangles={p1.Triangles}");
    Check("--plate 1 fits the 270 bed", p1.MaxX - p1.MinX <= 270 && p1.MaxY - p1.MinY <= 270);

    var p1Bed = Path.Combine(root, "p1bed.stl");
    r = RunConverter(fixturePath, p1Bed, " --plate 1 --bed 270x270");
    Check("--plate 1 --bed 270x270 passes", r.Exit == 0, r.StdErr.Trim());

    var p2Out = Path.Combine(root, "p2.stl");
    r = RunConverter(fixturePath, p2Out, " --plate 2");
    Check("--plate 2 converts", r.Exit == 0, r.StdErr.Trim());
    var p2 = ReadStl(p2Out);
    Check("--plate 2 bounds are the plate-2 cube recentered (307.2 offset recovered by size)",
        Near(p2.MinX, 113) && Near(p2.MinY, 113) && Near(p2.MaxX, 143) && Near(p2.MaxY, 143),
        $"[{p2.MinX:0.00},{p2.MinY:0.00}]-[{p2.MaxX:0.00},{p2.MaxY:0.00}]");
    Check("--plate 2 carries only the plate-2 cube (12 triangles)", p2.Triangles == 12, $"triangles={p2.Triangles}");
    Check("--plate 2 fits the 270 bed", p2.MaxX - p2.MinX <= 270 && p2.MaxY - p2.MinY <= 270);

    var p3Out = Path.Combine(root, "p3.stl");
    r = RunConverter(fixturePath, p3Out, " --plate 3");
    Check("--plate 3 converts without a bed guard", r.Exit == 0, r.StdErr.Trim());
    var p3 = ReadStl(p3Out);
    Check("--plate 3 really is oversize (300 mm wide)",
        Near(p3.MaxX - p3.MinX, 300) && Near(p3.MaxY - p3.MinY, 20),
        $"[{p3.MinX:0.00},{p3.MinY:0.00}]-[{p3.MaxX:0.00},{p3.MaxY:0.00}]");

    var p3Bed = Path.Combine(root, "p3bed.stl");
    r = RunConverter(fixturePath, p3Bed, " --plate 3 --bed 270x270");
    var expectedOversize = "Plate 3 is 300.0 mm wide x 20.0 mm deep, but the bed is 270 x 270 mm -- the plate does not fit, so it was not sliced.";
    Check("--plate 3 --bed 270x270 fails", r.Exit != 0, $"exit={r.Exit}");
    Check("oversize error names the size vs the bed, exactly",
        SummaryError(r.StdErr) == expectedOversize, SummaryError(r.StdErr) ?? r.StdErr.Trim());
    Check("oversize run writes no STL", !File.Exists(p3Bed));

    var p4Out = Path.Combine(root, "p4.stl");
    r = RunConverter(fixturePath, p4Out, " --plate 4");
    Check("--plate 4 fails", r.Exit != 0, $"exit={r.Exit}");
    Check("--plate 4 error names the plate count",
        SummaryError(r.StdErr) == "3MF has 3 plate(s); plate 4 does not exist.", SummaryError(r.StdErr) ?? r.StdErr.Trim());

    var p0Out = Path.Combine(root, "p0.stl");
    r = RunConverter(fixturePath, p0Out, " --plate 0");
    Check("--plate 0 fails", r.Exit != 0, $"exit={r.Exit}");
    Check("--plate 0 error names plate numbering",
        SummaryError(r.StdErr) == "--plate numbers start at 1.", SummaryError(r.StdErr) ?? r.StdErr.Trim());

    var bothOut = Path.Combine(root, "both.stl");
    r = RunConverter(fixturePath, bothOut, " --plate 1 --item-object-id 2");
    Check("--plate + --item-object-id are mutually exclusive", r.Exit != 0, $"exit={r.Exit}");
}

// ---------- §2 Single-plate no-regression ----------
Section("converter — single-plate no-regression");
{
    var cube = Path.Combine(repoRoot, "harness", "slice-quantity-harness", "fixtures", "cube20.3mf");
    if (!File.Exists(cube))
    {
        Check("cube20 fixture present", false, cube);
    }
    else
    {
        var defOut = Path.Combine(root, "cube-def.stl");
        var p1Out = Path.Combine(root, "cube-p1.stl");
        var r1 = RunConverter(cube, defOut, "");
        var r2 = RunConverter(cube, p1Out, " --plate 1");
        Check("cube20 default path converts", r1.Exit == 0, r1.StdErr.Trim());
        Check("cube20 --plate 1 converts", r2.Exit == 0, r2.StdErr.Trim());
        Check("cube20 default output is byte-identical to --plate 1",
            File.Exists(defOut) && File.Exists(p1Out) && File.ReadAllBytes(defOut).SequenceEqual(File.ReadAllBytes(p1Out)));
    }
}

// ---------- §3 Real file: Fancy Ornaments (guarded) ----------
Section("converter — real Fancy Ornaments file");
{
    var fancy = "/home/hatch/workspace/physical-prints/cubee-ornaments-2026-11-21/CW-CUBEE-FANCYORNAMENTS.3mf";
    if (!File.Exists(fancy))
    {
        Console.WriteLine("  SKIP real Fancy Ornaments file absent at " + fancy);
    }
    else
    {
        var oldOut = Path.Combine(root, "fancy-old.stl");
        var r = RunConverter(fancy, oldOut, "");
        Check("fancy old path converts", r.Exit == 0, r.StdErr.Trim());
        var old = ReadStl(oldOut);
        Check("fancy old path merges to 375.6 x 379.9 mm (the diagnosed -50 bounds)",
            Near(old.MaxX - old.MinX, 375.6, 0.1) && Near(old.MaxY - old.MinY, 379.9, 0.1),
            $"[{old.MinX:0.00},{old.MinY:0.00}]-[{old.MaxX:0.00},{old.MaxY:0.00}]");
        var p1Out = Path.Combine(root, "fancy-p1.stl");
        r = RunConverter(fancy, p1Out, " --plate 1");
        Check("fancy --plate 1 converts", r.Exit == 0, r.StdErr.Trim());
        var p1 = ReadStl(p1Out);
        Check("fancy --plate 1 is one 85 x 85 mm ornament, centred on the plate",
            Near(p1.MinX, 85.50, 0.05) && Near(p1.MinY, 85.50, 0.05) && Near(p1.MaxX, 170.50, 0.05) && Near(p1.MaxY, 170.50, 0.05),
            $"[{p1.MinX:0.00},{p1.MinY:0.00}]-[{p1.MaxX:0.00},{p1.MaxY:0.00}]");
        var p1Bed = Path.Combine(root, "fancy-p1bed.stl");
        r = RunConverter(fancy, p1Bed, " --plate 1 --bed 270x270");
        Check("fancy --plate 1 --bed 270x270 passes", r.Exit == 0, r.StdErr.Trim());
    }
}

// ---------- §4 SliceEngine.TryBedMm ----------
Section("SliceEngine.TryBedMm");
{
    var tryBed = typeof(SliceEngine).GetMethod("TryBedMm", BindingFlags.NonPublic | BindingFlags.Static);
    Check("TryBedMm exists (internal static)", tryBed is not null);
    string? Bed(string? presetPath) => tryBed is null ? null : (string?)tryBed.Invoke(null, new object?[] { presetPath });
    string PresetFile(string json)
    {
        var p = Path.Combine(root, "preset-" + Guid.NewGuid().ToString("N")[..6] + ".json");
        File.WriteAllText(p, json);
        return p;
    }
    Check("U1 printable_area -> 270x270",
        Bed(PresetFile("{\"printable_area\": [\"0x0\",\"270x0\",\"270x270\",\"0x270\"]}")) == "270x270");
    Check("Bambu printable_area -> 256x256",
        Bed(PresetFile("{\"printable_area\": [\"0x0\",\"256x0\",\"256x256\",\"0x256\"]}")) == "256x256");
    Check("[x, y] array form -> 270x270",
        Bed(PresetFile("{\"printable_area\": [[0,0],[270,0],[270,270],[0,270]]}")) == "270x270");
    Check("offset area uses width/depth, not max (21..256.5 -> 235.5x256.5)",
        Bed(PresetFile("{\"printable_area\": [\"21x0\",\"256.5x0\",\"256.5x256.5\",\"21x256.5\"]}")) == "235.5x256.5");
    Check("garbage printable_area -> null (fail-open)",
        Bed(PresetFile("{\"printable_area\": \"nope\"}")) is null);
    Check("no printable_area -> null (fail-open)",
        Bed(PresetFile("{}")) is null);
    Check("missing preset file -> null (fail-open)",
        Bed(Path.Combine(root, "no-such-preset.json")) is null);
    Check("null path -> null (fail-open)", Bed(null) is null);
}

// ---------- §5 SliceEngine.ConverterError ----------
Section("SliceEngine.ConverterError");
{
    var convErr = typeof(SliceEngine).GetMethod("ConverterError", BindingFlags.NonPublic | BindingFlags.Static);
    Check("ConverterError exists (internal static)", convErr is not null);
    string Err(string reason) => convErr is null ? "" : (string)convErr.Invoke(null, new object[] { reason })!;
    Check("stderr JSON error -> plain words",
        Err("{\"ok\": false, \"error\": \"Plate 3 is 300.0 mm wide x 20.0 mm deep, but the bed is 270 x 270 mm -- the plate does not fit, so it was not sliced.\"}")
        == "Plate 3 is 300.0 mm wide x 20.0 mm deep, but the bed is 270 x 270 mm -- the plate does not fit, so it was not sliced.");
    Check("non-JSON text passes through unchanged", Err("boom") == "boom");
    Check("JSON without error passes through unchanged", Err("{\"ok\": true}") == "{\"ok\": true}");
}

// ---------- §6 PlateCache.Fingerprint conversion marker ----------
Section("PlateCache.Fingerprint conversion marker");
{
    string Key(string conversion) => PlateCache.Fingerprint(
        "aaa", "P2S", 1, "printer.json", "process.json", "filament.json",
        1, 0, null, "", "", false, conversion);
    var legacy = PlateCache.Fingerprint(
        "aaa", "P2S", 1, "printer.json", "process.json", "filament.json",
        1, 0, null, "", "", false);
    Check("\"plate\" keys apart from \"\" (stale merged-STL plate never serves)",
        Key("plate") != Key(""));
    Check("\"\" keeps the historical key exactly (Bambu/quantity/STL plates still hit)",
        Key("") == legacy);
    Check("marker is case-insensitive", Key("PLATE") == Key("plate"));
}

// ---------- §7 Wiring anchors (source) ----------
Section("wiring anchors — slice path passes plate + bed");
{
    string Src(string rel) => File.ReadAllText(Path.Combine(repoRoot, rel));
    var poller = Src(Path.Combine("src", "C3DBridge", "SlicePoller.cs"));
    var service = Src(Path.Combine("src", "C3DBridge", "SliceService.cs"));
    var engine = Src(Path.Combine("src", "C3DBridge", "SliceEngine.cs"));
    var script = Src(Path.Combine("tools", "3mf-to-stl.py"));
    Check("SlicePoller computes the plate arg for Snapmaker quantity-1",
        poller.Contains("isSnapmakerOrca && extractItemId is null ? (job.Plate <= 0 ? 1 : job.Plate) : 0"));
    Check("SlicePoller reads the bed from the printer preset",
        poller.Contains("SliceEngine.TryBedMm(printerJson)"));
    Check("SlicePoller passes plate + bed into the conversion",
        poller.Contains("Convert3mfToStlAsync(inputPath, stlPath, _config.LithophanePythonPath, _scripts, ct, extractItemId, plateArg, bedArg)"));
    Check("SlicePoller marks the cache key \"plate\" only for a plate-selected conversion",
        poller.Contains("isSnapmakerOrca && !isStl && !sliceAsIs && quantity == 1 ? \"plate\" : \"\""));
    Check("SliceService computes the plate arg for Snapmaker quantity-1",
        service.Contains("string.Equals(job.Slicer, \"snapmaker-orca\", StringComparison.OrdinalIgnoreCase) && extractItemId is null"));
    Check("SliceService reads the bed from the printer preset",
        service.Contains("SliceEngine.TryBedMm(Path.Combine(_config.SlicerPresetsDir"));
    Check("SliceService passes plate + bed into the conversion",
        service.Contains("Convert3mfToStlAsync(\n            job.InputPath, stlPath, _config.LithophanePythonPath, _scripts, ct, extractItemId, plateArg, bedArg)"));
    Check("SliceEngine builds the --plate argument",
        engine.Contains("plateArg = plate > 0 ? $\" --plate {plate}\" : \"\""));
    Check("SliceEngine builds the --bed argument",
        engine.Contains("bedArg = string.IsNullOrWhiteSpace(bedMm)"));
    Check("SliceEngine parses the converter error JSON",
        engine.Contains("ConverterError(reason)"));
    Check("SliceEngine names the predates-plate-selection case",
        engine.Contains("predates plate selection (--plate)"));
    Check("converter documents --plate and --bed",
        script.Contains("--plate") && script.Contains("--bed"));
    Check("converter oversize error names plate size vs bed",
        script.Contains("does not fit") && script.Contains("was not sliced"));
}

Console.WriteLine($"\n{passed} passed, {failed} failed.");
if (failed > 0)
{
    Console.WriteLine("Failures:");
    foreach (var f in failures) Console.WriteLine("  - " + f);
}
return failed == 0 ? 0 : 1;
