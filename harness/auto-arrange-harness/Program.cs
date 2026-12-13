// auto-arrange-harness — 2026.1211.2016-auto-arrange-plate
// Proves: centred-at-0,0 3MF/STL auto-arrange onto bed centre,
// inside files untouched, oversize untouched, aux gate honoured.
using System.IO.Compression;
using C3DBridge;

var passed = 0; var failed = 0;
void Check(string name, bool cond, string detail = "")
{
    if (cond) { passed++; Console.WriteLine($"PASS {name}"); }
    else { failed++; Console.WriteLine($"FAIL {name} {detail}"); }
}

var tmp = Path.Combine(Path.GetTempPath(), "auto-arrange-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(tmp);
var preset = Path.Combine(tmp, "printer.json");
File.WriteAllText(preset, """{"printable_area": ["0x0", "256x0", "256x256", "0x256"]}""");

string Make3mf(string name, string modelXml, string? plateJson = null)
{
    var path = Path.Combine(tmp, name);
    using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
    var e = zip.CreateEntry("3D/3dmodel.model");
    using (var w = new StreamWriter(e.Open())) w.Write(modelXml);
    if (plateJson is not null)
    {
        var p = zip.CreateEntry("Metadata/plate_1.json");
        using var w = new StreamWriter(p.Open()); w.Write(plateJson);
    }
    return path;
}
string CubeModel(double x0, double x1, double y0, double y1) =>
    "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
    "<model xmlns=\"http://schemas.microsoft.com/3dmanufacturing/core/2015/02\" unit=\"millimeter\">\n" +
    "<resources><object id=\"1\" name=\"cube\" type=\"model\"><mesh><vertices>\n" +
    $"<vertex x=\"{x0}\" y=\"{y0}\" z=\"0\"/><vertex x=\"{x1}\" y=\"{y0}\" z=\"0\"/>" +
    $"<vertex x=\"{x1}\" y=\"{y1}\" z=\"0\"/><vertex x=\"{x0}\" y=\"{y1}\" z=\"0\"/>\n" +
    "</vertices><triangles><triangle v1=\"0\" v2=\"1\" v3=\"2\"/><triangle v1=\"0\" v2=\"2\" v3=\"3\"/></triangles></mesh></object></resources>\n" +
    "<build><item objectid=\"1\"/></build></model>";

// 1. Centred at 0,0 (-20..20) — the reported failure shape.
var centred = Make3mf("centred.3mf", CubeModel(-20, 20, -20, 20));
var (p1, n1) = AutoArrange.TryArrange(centred, Path.Combine(tmp, "w1"), 1, preset, null);
Check("centred 3MF arranged to a copy", p1 != centred && File.Exists(p1), n1 ?? "no note");
var (ok1, insp1, _) = Inspect3mf.Inspect(p1, 1);
Check("centred 3MF now bounds 108-148 x 108-148",
    ok1 && insp1!.PlacedBounds is { MinX: 108, MaxX: 148, MinY: 108, MaxY: 148 },
    insp1?.PlacedBounds?.ToString() ?? "null");
var (okOrig, inspOrig, _) = Inspect3mf.Inspect(centred, 1);
Check("original file untouched", okOrig && inspOrig!.PlacedBounds is { MinX: -20, MaxX: 20 });

// 2. Already inside — untouched.
var inside = Make3mf("inside.3mf", CubeModel(10, 50, 10, 50));
var (p2, n2) = AutoArrange.TryArrange(inside, Path.Combine(tmp, "w2"), 1, preset, null);
Check("inside 3MF untouched", p2 == inside && n2 is null);

// 3. Oversize — untouched (arrange cannot shrink).
var big = Make3mf("big.3mf", CubeModel(-150, 150, -20, 20));
var (p3, _) = AutoArrange.TryArrange(big, Path.Combine(tmp, "w3"), 1, preset, null);
Check("oversize 3MF untouched", p3 == big);

// 4. plate_1.json bounds shifted with the copy.
var withJson = Make3mf("json.3mf", CubeModel(-20, 20, -20, 20),
    """{"bbox_all": [-20, -20, 20, 20], "bbox_objects": [{"id": "1", "name": "cube", "bbox": [-20, -20, 20, 20]}]}""");
var (p4, _) = AutoArrange.TryArrange(withJson, Path.Combine(tmp, "w4"), 1, preset, null);
var (ok4, insp4, _) = Inspect3mf.Inspect(p4, 1);
Check("plate json bounds shifted too", ok4 && insp4!.PlacedBounds is { MinX: 108, MaxX: 148 },
    insp4?.PlacedBounds?.ToString() ?? "null");

// 5. Aux gate: centred in reachable area (minX >= 21), 40 wide -> 128.5..168.5 centre of 21..256 = 138.5
var (p5, _) = AutoArrange.TryArrange(centred, Path.Combine(tmp, "w5"), 1, preset, 21.0);
var (ok5, insp5, _) = Inspect3mf.Inspect(p5, 1);
Check("aux-gated arrange lands right of gate",
    ok5 && insp5!.PlacedBounds is { } b5 && b5.MinX >= 21 && Math.Abs(b5.MinX - 118.5) < 0.01,
    insp5?.PlacedBounds?.ToString() ?? "null");

// 6. STL centred at 0,0, below bed.
var stl = Path.Combine(tmp, "centred.stl");
using (var fs = File.Create(stl))
using (var bw = new BinaryWriter(fs))
{
    bw.Write(new byte[80]); bw.Write((uint)1);
    float[] tri = { 0, 0, 1, -20, -20, -5, 20, -20, -5, 20, 20, 10 };
    foreach (var f in tri) bw.Write(f);
    bw.Write((ushort)0);
}
var (p6, n6) = AutoArrange.TryArrange(stl, Path.Combine(tmp, "w6"), 1, preset, null);
Check("centred STL arranged", p6 != stl && File.Exists(p6), n6 ?? "no note");
var bytes = File.ReadAllBytes(p6);
float Vx(int i) => BitConverter.ToSingle(bytes, 84 + i * 4);
Check("STL vertices centred + lifted",
    Math.Abs(Vx(3) - 108) < 0.01 && Math.Abs(Vx(4) - 108) < 0.01 && Math.Abs(Vx(5)) < 0.01,
    $"{Vx(3)},{Vx(4)},{Vx(5)}");

// 7. Pure shift decision.
Check("CentreShift inside = null",
    AutoArrange.CentreShift((10, 50, 10, 50), (0, 256, 0, 256)) is null);
Check("CentreShift centred = +128,+128",
    AutoArrange.CentreShift((-20, 20, -20, 20), (0, 256, 0, 256)) is { Dx: 128, Dy: 128 });
Check("CentreShift oversize = null",
    AutoArrange.CentreShift((-150, 150, 0, 40), (0, 256, 0, 256)) is null);


// 8. Fallback printable area (2026.1212.2136): missing preset
// never silently skips arrange.
var (u1Area, u1Src, u1Fb) = AutoArrange.ResolvePrintableArea(null, "Snapmaker U1", null);
Check("fallback U1 = 270x270", u1Fb && u1Area.MaxX == 270 && u1Area.MaxY == 270, u1Src);
var (expArea, _, _) = AutoArrange.ResolvePrintableArea("""{"name":"x"}""", null, "printer-300x200.json");
Check("fallback explicit WxD in preset name", expArea.MaxX == 300 && expArea.MaxY == 200);
var (defArea, defSrc, defFb) = AutoArrange.ResolvePrintableArea(null, null, null);
Check("fallback default = 256x256", defFb && defArea.MaxX == 256 && defSrc.Contains("default"));
var (u1ResizedArea, u1ResizedSrc, presetFb) = AutoArrange.ResolvePrintableArea(
    """{"printable_area": ["0x0", "256x0", "256x256", "0x256"]}""", "Snapmaker U1", null);
Check("256 preset on U1 target resized to 270 bed, not fallback",
    !presetFb && u1ResizedArea.MaxX == 270 && u1ResizedSrc.Contains("resized to the target model"), u1ResizedSrc);
var missingPreset = Path.Combine(tmp, "Bambu Lab X2D.json"); // does not exist
var rMissing = AutoArrange.TryArrangeDetailed(centred, Path.Combine(tmp, "w8"), 1, missingPreset, null,
    printerModel: "Bambu Lab X2D");
Check("missing preset still arranges via fallback + logs reason",
    rMissing.Arranged && rMissing.VerifiedInside && rMissing.Note is not null
    && rMissing.Note.Contains("fallback printable area") && rMissing.Note.Contains("256x256"),
    rMissing.Note ?? "no note");
var rOver = AutoArrange.TryArrangeDetailed(big, Path.Combine(tmp, "w8b"), 1, preset, null);
Check("oversize = fatal exact bounds, not silent skip",
    rOver.FatalReason is not null && rOver.FatalReason.Contains("-150") && rOver.FatalReason.Contains("256")
    && rOver.FatalCode == SliceEngine.CodePlateTooBig,
    rOver.FatalReason ?? "no fatal");

// 9. Forced centre (empty-plate retry): inside-but-off-centre
// shifts; already centred does not.
var rForce = AutoArrange.TryArrangeDetailed(inside, Path.Combine(tmp, "w9"), 1, preset, null, forceCentre: true);
var (okF, inspF, _) = Inspect3mf.Inspect(rForce.Path, 1);
Check("forced centre moves inside model to centre",
    rForce.Arranged && okF && inspF!.PlacedBounds is { MinX: 108, MaxX: 148 },
    inspF?.PlacedBounds?.ToString() ?? "null");
var rCentred = AutoArrange.TryArrangeDetailed(rForce.Path, Path.Combine(tmp, "w9b"), 1, preset, null, forceCentre: true);
Check("forced centre already-centred = no translation, reason logged",
    !rCentred.Arranged && rCentred.Note is not null && rCentred.Note.Contains("already centred"),
    rCentred.Note ?? "no note");

// 10. Crash-retry alternate slicer decisions.
Check("alternate mapping bambu->orca", SliceEngine.AlternateSlicerFor("bambu-studio", false) == "orcaslicer");
Check("alternate mapping snapmaker->orca", SliceEngine.AlternateSlicerFor("snapmaker-orca", true) == "orcaslicer");
Check("alternate mapping U1 orca = none", SliceEngine.AlternateSlicerFor("orcaslicer", true) is null);
Check("crash exits", SliceEngine.IsSlicerCrashExit(-1073741819)
    && SliceEngine.IsSlicerCrashExit(-1073740791) && !SliceEngine.IsSlicerCrashExit(-100));

// 11. Fake-slicer integration: empty plate retries once with
// forced arrange + assemble-list need_arrange, then succeeds;
// always-empty fails terminally with exact bounds after 2 runs.
string FakeSlicer(string name, bool alwaysEmpty)
{
    var path = Path.Combine(tmp, name);
    File.WriteAllText(path, $$"""
        #!/bin/sh
        out=""
        prev=""
        for a in "$@"; do if [ "$prev" = "--outputdir" ]; then out="$a"; fi; prev="$a"; done
        mkdir -p "$out"
        count=0
        if [ -f "$HOME/count" ]; then count=$(cat "$HOME/count"); fi
        count=$((count+1)); echo "$count" > "$HOME/count"
        if [ "{{(alwaysEmpty ? "yes" : "no")}}" = "yes" ] || [ "$count" -eq 1 ]; then
          printf '{"message":"plate is empty","plate_index":1,"layer_height":0,"wall_loops":0}' > "$out/result.json"
          echo "plate is empty"
          exit 3
        fi
        i=0; : > "$out/plate_1.gcode"
        while [ $i -lt 200 ]; do echo "G1 X10 Y10 E1.0 ; move $i" >> "$out/plate_1.gcode"; i=$((i+1)); done
        exit 0
        """);
    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    return path;
}
var printerNoArea = Path.Combine(tmp, "printer-no-area.json");
File.WriteAllText(printerNoArea, """{"printer_model":"Bambu Lab P2S"}""");
var processPreset = Path.Combine(tmp, "process.json"); File.WriteAllText(processPreset, "{}");
var filamentPreset = Path.Combine(tmp, "filament.json"); File.WriteAllText(filamentPreset, "{}");
SliceEngine.SliceRequest Req(string exe, string work, string outDir, string input) => new(
    InputPath: input, Slicer: "orcaslicer", ExePath: exe,
    PrinterPresetPath: printerNoArea, ProcessPresetPath: processPreset,
    FilamentPresetPaths: new[] { filamentPreset }, FilamentIds: null,
    Plate: 1, Quantity: 1, TargetTool: 0, WorkDir: work, OutDir: outDir,
    Timeout: TimeSpan.FromMinutes(1), IsU1Target: false, ExpertSettings: null,
    JobLabel: "harness", TargetModel: "Bambu Lab P2S",
    AlternateSlicer: "bambu-studio", AlternateExePath: exe);
var (altOk, _) = SliceEngine.AlternateCrashRetry(Req(FakeSlicer("alt.sh", false), tmp, tmp, stl));
Check("alternate crash retry eligible single-filament", altOk);
var multiReq = Req(FakeSlicer("alt2.sh", false), tmp, tmp, stl) with
    { FilamentPresetPaths = new[] { filamentPreset, filamentPreset } };
Check("alternate crash retry refused multi-filament", !SliceEngine.AlternateCrashRetry(multiReq).Ok);

var work11 = Path.Combine(tmp, "w11"); var out11 = Path.Combine(tmp, "o11");
var (_, outcome11) = await SliceEngine.RunAsync(
    Req(FakeSlicer("fake.sh", false), work11, out11, stl), CancellationToken.None);
Check("empty-plate retry succeeds via forced arrange + need_arrange",
    outcome11.Ok && outcome11.GcodePath is not null, outcome11.Error ?? "");
var assemble11 = Path.Combine(work11, "empty-plate-retry", "assemble.json");
Check("assemble-list need_arrange written for STL retry",
    File.Exists(assemble11) && File.ReadAllText(assemble11).Contains("\"need_arrange\":true"),
    File.Exists(assemble11) ? File.ReadAllText(assemble11) : "missing");

var work12 = Path.Combine(tmp, "w12"); var out12 = Path.Combine(tmp, "o12");
var (_, outcome12) = await SliceEngine.RunAsync(
    Req(FakeSlicer("fake-always.sh", true), work12, out12, stl), CancellationToken.None);
var runs12 = File.ReadAllText(Path.Combine(work12, "count")).Trim();
Check("always-empty: exactly 2 runs, terminal exact bounds (no loop)",
    !outcome12.Ok && runs12 == "2" && outcome12.Error is not null
    && outcome12.Error.Contains("placed bounds") && outcome12.Error.Contains("forced arrange"),
    $"runs={runs12} err={outcome12.Error}");

// 12. PLATE RESIZE TO TARGET MODEL + REPACK (Marlena,
// Dec 12 22:40): preset area validated/resized to the
// target bed; oversize union repacked object-by-object;
// single too-big refused with scale % + shift candidate,
// never silently scaled.
Check("TargetBed P2S/X2D/U1",
    AutoArrange.TargetBed("Bambu Lab P2S") is { W: 256 }
    && AutoArrange.TargetBed("X2D") is { W: 256 }
    && AutoArrange.TargetBed("Snapmaker U1") is { W: 270 }
    && AutoArrange.TargetBed("something else") is null);
var (p2sArea, p2sSrc, _) = AutoArrange.ResolvePrintableArea(
    """{"printable_area": ["0x0", "350x0", "350x320", "0x320"]}""", "Bambu Lab P2S", null);
Check("350 preset on P2S resized to 256", p2sArea.MaxX == 256 && p2sArea.MaxY == 256
    && p2sSrc.Contains("resized"), p2sSrc);
var (matchArea, matchSrc, _) = AutoArrange.ResolvePrintableArea(
    """{"printable_area": ["0x0", "256x0", "256x256", "0x256"]}""", "Bambu Lab X2D", null);
Check("matching preset validated, stands", matchArea.MaxX == 256 && matchSrc.Contains("validated"), matchSrc);
Check("PresetResizeNeeded mismatch + missing, not match",
    AutoArrange.PresetResizeNeeded("""{"printable_area":["0x0","350x0","350x320","0x320"]}""", "P2S") is { W: 256 }
    && AutoArrange.PresetResizeNeeded("""{"name":"x"}""", "Snapmaker U1") is { W: 270 }
    && AutoArrange.PresetResizeNeeded("""{"printable_area":["0x0","256x0","256x256","0x256"]}""", "P2S") is null
    && AutoArrange.PresetResizeNeeded("""{"printable_area":["0x0","350x0","350x320","0x320"]}""", "unknown") is null);
var resizedPreset = AutoArrange.ResizePrintableArea(
    """{"printable_area":[[0,0],[350,0],[350,320],[0,320]],"other":1}""", 256, 256);
Check("ResizePrintableArea preserves array form + other keys",
    resizedPreset is not null && resizedPreset.Contains("256") && !resizedPreset.Contains("350")
    && resizedPreset.Contains("\"other\""), resizedPreset ?? "null");
var packRot = AutoArrange.TryShelfPack(
    new List<(double, double)> { (250, 100), (100, 250) }, (0, 256, 0, 256));
Check("shelf pack rotates when needed",
    packRot is not null && packRot.Value.Placements.Any(pl => pl.Rotated)
    && packRot.Value.Placements.All(pl => pl.MinX + pl.W <= 256.5 && pl.MinY + pl.D <= 256.5));
Check("shelf pack refuses unpackable, scale % reported",
    AutoArrange.TryShelfPack(new List<(double, double)> { (200, 200), (200, 200), (200, 200) }, (0, 256, 0, 256)) is null
    && AutoArrange.ScalePercentThatWouldPack(
        new List<(double, double)> { (200, 200), (200, 200), (200, 200) }, (0, 256, 0, 256)) is > 60 and < 66);

string CubeObj(int id, double w, double d) =>
    $"<object id=\"{id}\" name=\"c{id}\" type=\"model\"><mesh><vertices>" +
    $"<vertex x=\"0\" y=\"0\" z=\"0\"/><vertex x=\"{w}\" y=\"0\" z=\"0\"/>" +
    $"<vertex x=\"{w}\" y=\"{d}\" z=\"0\"/><vertex x=\"0\" y=\"{d}\" z=\"0\"/>" +
    "</vertices><triangles><triangle v1=\"0\" v2=\"1\" v3=\"2\"/></triangles></mesh></object>";
string MultiModel(string objects, string items) =>
    "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
    "<model xmlns=\"http://schemas.microsoft.com/3dmanufacturing/core/2015/02\" unit=\"millimeter\">\n" +
    $"<resources>{objects}</resources><build>{items}</build></model>";
string Item(int id, double tx, double ty) =>
    $"<item objectid=\"{id}\" transform=\"1 0 0 0 1 0 0 0 1 {tx} {ty} 0\"/>";
var preset350 = Path.Combine(tmp, "printer350.json");
File.WriteAllText(preset350, """{"printable_area": ["0x0", "350x0", "350x320", "0x320"]}""");

// Union 320 wide, two 100x100 objects: repacks onto P2S.
var twoCubes = Make3mf("two.3mf", MultiModel(CubeObj(1, 100, 100) + CubeObj(2, 100, 100),
    Item(1, 0, 0) + Item(2, 220, 0)));
var rRepack = AutoArrange.TryArrangeDetailed(twoCubes, Path.Combine(tmp, "w13"), 1, preset350, null,
    printerModel: "Bambu Lab P2S");
var (okR, inspR, _) = Inspect3mf.Inspect(rRepack.Path, 1);
Check("oversize union repacked onto target bed + verified inside",
    rRepack.Arranged && rRepack.VerifiedInside && rRepack.FatalReason is null
    && okR && inspR!.PlacedBounds is { } rb && rb.MinX >= 0 && rb.MaxX <= 256 && rb.MaxY <= 256
    && rRepack.Note is not null && rRepack.Note.Contains("repacked") && rRepack.Note.Contains("resized"),
    rRepack.Note ?? rRepack.FatalReason ?? "no note");
var (okTwoOrig, inspTwoOrig, _) = Inspect3mf.Inspect(twoCubes, 1);
Check("repack leaves original untouched",
    okTwoOrig && inspTwoOrig!.PlacedBounds is { MaxX: 320 });

// Rotation repack: 100x250 + 250x100 far apart.
var rotCubes = Make3mf("rot.3mf", MultiModel(CubeObj(1, 100, 250) + CubeObj(2, 250, 100),
    Item(1, 0, 0) + Item(2, 200, 200)));
var rRot = AutoArrange.TryArrangeDetailed(rotCubes, Path.Combine(tmp, "w14"), 1, preset, null,
    printerModel: "Bambu Lab X2D");
Check("repack rotates an object 90 degrees when needed",
    rRot.Arranged && rRot.VerifiedInside && rRot.Note is not null && rRot.Note.Contains("rotated"),
    rRot.Note ?? rRot.FatalReason ?? "no note");

// Single object 260x40 on P2S: exact refusal, no scaled copy.
var singleBig = Make3mf("single260.3mf", MultiModel(CubeObj(1, 260, 40), Item(1, 0, 0)));
var rSingle = AutoArrange.TryArrangeDetailed(singleBig, Path.Combine(tmp, "w15"), 1, preset, null,
    printerModel: "Bambu Lab P2S");
Check("single too-big: plate_too_big + scale % + U1 shift candidate, never scaled",
    rSingle.FatalCode == SliceEngine.CodePlateTooBig && rSingle.Path == singleBig && !rSingle.Arranged
    && rSingle.FatalReason is not null && rSingle.FatalReason.Contains("98.5%")
    && rSingle.FatalReason.Contains("Snapmaker U1") && rSingle.FatalReason.Contains("never silently scaled"),
    rSingle.FatalReason ?? "no fatal");
// Same object on the U1 fits unscaled (260 <= 270).
var rSingleU1 = AutoArrange.TryArrangeDetailed(singleBig, Path.Combine(tmp, "w15b"), 1, preset, null,
    printerModel: "Snapmaker U1", isU1: true);
Check("260 object slices on U1 model bed despite 256 preset",
    rSingleU1.FatalReason is null && rSingleU1.VerifiedInside,
    rSingleU1.Note ?? rSingleU1.FatalReason ?? "no note");

// Three 200x200: each fits, together they cannot pack.
var threeBig = Make3mf("three.3mf", MultiModel(
    CubeObj(1, 200, 200) + CubeObj(2, 200, 200) + CubeObj(3, 200, 200),
    Item(1, 0, 0) + Item(2, 210, 0) + Item(3, 420, 0)));
var rThree = AutoArrange.TryArrangeDetailed(threeBig, Path.Combine(tmp, "w16"), 1, preset, null,
    printerModel: "Bambu Lab P2S");
Check("unpackable plate: exact sizes + pack scale %, no scaling",
    rThree.FatalCode == SliceEngine.CodePlateTooBig && rThree.Path == threeBig
    && rThree.FatalReason is not null && rThree.FatalReason.Contains("200x200")
    && rThree.FatalReason.Contains("never silently scaled"),
    rThree.FatalReason ?? "no fatal");

// External component objects (real Bambu shape) + model
// settings instances/assemble + stale plate json.
var extPath = Path.Combine(tmp, "external.3mf");
using (var zip = ZipFile.Open(extPath, ZipArchiveMode.Create))
{
    void Add(string name, string text)
    {
        var e = zip.CreateEntry(name);
        using var w = new StreamWriter(e.Open()); w.Write(text);
    }
    Add("3D/3dmodel.model",
        "<?xml version=\"1.0\"?><model xmlns=\"http://schemas.microsoft.com/3dmanufacturing/core/2015/02\" " +
        "xmlns:p=\"http://schemas.microsoft.com/3dmanufacturing/production/2015/06\" unit=\"millimeter\">" +
        "<resources><object id=\"3\" type=\"model\"><components>" +
        "<component p:path=\"/3D/Objects/object_1.model\" objectid=\"1\" transform=\"1 0 0 0 1 0 0 0 1 0 0 0\"/>" +
        "</components></object></resources><build>" + Item(3, 0, 0) + Item(3, 220, 0) + "</build></model>");
    Add("3D/Objects/object_1.model", MultiModel(CubeObj(1, 100, 100), ""));
    Add("Metadata/model_settings.config",
        "<?xml version=\"1.0\"?><config><object id=\"3\"><metadata key=\"name\" value=\"cube\"/></object>" +
        "<plate><metadata key=\"plater_id\" value=\"1\"/>" +
        "<model_instance><metadata key=\"object_id\" value=\"3\"/><metadata key=\"instance_id\" value=\"0\"/><metadata key=\"identify_id\" value=\"75\"/></model_instance>" +
        "<model_instance><metadata key=\"object_id\" value=\"3\"/><metadata key=\"instance_id\" value=\"1\"/><metadata key=\"identify_id\" value=\"76\"/></model_instance></plate>" +
        "<assemble><assemble_item object_id=\"3\" instance_id=\"0\" transform=\"1 0 0 0 1 0 0 0 1 0 0 0\"/>" +
        "<assemble_item object_id=\"3\" instance_id=\"1\" transform=\"1 0 0 0 1 0 0 0 1 220 0 0\"/></assemble></config>");
    Add("Metadata/plate_1.json",
        """{"bbox_all":[0,0,320,100],"bbox_objects":[{"id":75,"name":"cube","bbox":[0,0,100,100]},{"id":76,"name":"cube","bbox":[220,0,320,100]}]}""");
    Add("Metadata/project_settings.config",
        """{"printable_area":["0x0","350x0","350x320","0x320"],"printer_model":"Bambu Lab H2D"}""");
}
var rExt = AutoArrange.TryArrangeDetailed(extPath, Path.Combine(tmp, "w17"), 1, preset350, null,
    printerModel: "Bambu Lab P2S");
Check("external-component plate repacked + verified",
    rExt.Arranged && rExt.VerifiedInside && rExt.FatalReason is null,
    rExt.Note ?? rExt.FatalReason ?? "no note");
string ReadEntry(string path, string name)
{
    using var zip = ZipFile.OpenRead(path);
    var e = zip.GetEntry(name);
    if (e is null) return "";
    using var r = new StreamReader(e.Open());
    return r.ReadToEnd();
}
Check("repack updates assemble transforms + plate json + project area",
    !ReadEntry(rExt.Path, "Metadata/model_settings.config").Contains("220 0 0")
    && !ReadEntry(rExt.Path, "Metadata/plate_1.json").Contains("320")
    && ReadEntry(rExt.Path, "Metadata/project_settings.config").Contains("256x256")
    && !ReadEntry(rExt.Path, "Metadata/project_settings.config").Contains("350"));

// Explicit-transform translate uses t[9]/t[10], not shear slots.
var explicitPath = Make3mf("explicit.3mf", MultiModel(CubeObj(1, 40, 40), Item(1, -20, -20)));
var rExplicit = AutoArrange.TryArrangeDetailed(explicitPath, Path.Combine(tmp, "w18"), 1, preset, null,
    printerModel: "Bambu Lab P2S");
Check("translate writes translation slots t[9]/t[10]",
    rExplicit.Arranged && ReadEntry(rExplicit.Path, "3D/3dmodel.model")
        .Contains("1 0 0 0 1 0 0 0 1 108 108 0"),
    ReadEntry(rExplicit.Path, "3D/3dmodel.model"));

// Engine: mismatched preset resized job-locally for the slicer.
string ArgSlicer(string name)
{
    var path = Path.Combine(tmp, name);
    File.WriteAllText(path, """
        #!/bin/sh
        echo "$@" > "$HOME/args"
        out=""; prev=""
        for a in "$@"; do if [ "$prev" = "--outputdir" ]; then out="$a"; fi; prev="$a"; done
        mkdir -p "$out"
        i=0; : > "$out/plate_1.gcode"
        while [ $i -lt 200 ]; do echo "G1 X10 Y10 E1.0 ; move $i" >> "$out/plate_1.gcode"; i=$((i+1)); done
        exit 0
        """);
    File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    return path;
}
var work19 = Path.Combine(tmp, "w19"); var out19 = Path.Combine(tmp, "o19");
var req19 = Req(ArgSlicer("arg.sh"), work19, out19, inside) with { PrinterPresetPath = preset350 };
var (_, outcome19) = await SliceEngine.RunAsync(req19, CancellationToken.None);
var args19 = File.Exists(Path.Combine(work19, "args")) ? File.ReadAllText(Path.Combine(work19, "args")) : "";
var targetPreset19 = Path.Combine(work19, "printer-target.json");
Check("engine hands slicer target-resized preset copy",
    outcome19.Ok && args19.Contains("printer-target.json")
    && File.Exists(targetPreset19) && File.ReadAllText(targetPreset19).Contains("256x256")
    && !File.ReadAllText(targetPreset19).Contains("350"),
    $"ok={outcome19.Ok} args={args19} err={outcome19.Error}");
// Engine: single too-big never reaches the slicer, named code.
var work20 = Path.Combine(tmp, "w20"); var out20 = Path.Combine(tmp, "o20");
var req20 = Req(ArgSlicer("arg2.sh"), work20, out20, singleBig);
var (_, outcome20) = await SliceEngine.RunAsync(req20, CancellationToken.None);
Check("engine plate_too_big only after repack fails, slicer not run",
    !outcome20.Ok && outcome20.ErrorCode == SliceEngine.CodePlateTooBig && outcome20.ErrorKind == "fit"
    && !File.Exists(Path.Combine(work20, "args")),
    $"code={outcome20.ErrorCode} kind={outcome20.ErrorKind} err={outcome20.Error}");


Console.WriteLine($"{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;
