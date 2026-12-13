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
var (_, _, presetFb) = AutoArrange.ResolvePrintableArea(
    """{"printable_area": ["0x0", "256x0", "256x256", "0x256"]}""", "Snapmaker U1", null);
Check("preset printable_area wins, not fallback", !presetFb);
var missingPreset = Path.Combine(tmp, "Bambu Lab X2D.json"); // does not exist
var rMissing = AutoArrange.TryArrangeDetailed(centred, Path.Combine(tmp, "w8"), 1, missingPreset, null,
    printerModel: "Bambu Lab X2D");
Check("missing preset still arranges via fallback + logs reason",
    rMissing.Arranged && rMissing.VerifiedInside && rMissing.Note is not null
    && rMissing.Note.Contains("fallback printable area") && rMissing.Note.Contains("256x256"),
    rMissing.Note ?? "no note");
var rOver = AutoArrange.TryArrangeDetailed(big, Path.Combine(tmp, "w8b"), 1, preset, null);
Check("oversize = fatal exact bounds, not silent skip",
    rOver.FatalReason is not null && rOver.FatalReason.Contains("-150") && rOver.FatalReason.Contains("256"),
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

Console.WriteLine($"{passed} passed, {failed} failed");
return failed == 0 ? 0 : 1;
