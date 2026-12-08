// calibration-controls-harness — tests for the 2026.1207.2349-calibration-controls bridge build.
//
// Pins, against the REAL bridge code (internal statics via reflection,
// public records directly):
//   * Bambu calibration bitmask, CORRECTED: 2 bed-leveling · 4 vibration ·
//     8 MOTOR NOISE CANCELLATION (the 1759 comment said "8 flow" and was
//     wrong — bambulabs_api calibration() 1<<1/1<<2/1<<3, bambu-rs
//     Command::Calibration bits 1/2/3, Bambu's Printer Calibration Guide
//     all agree bit 3 is motor noise; flow dynamics is a separate routine).
//     Full run = 14; null option resolves to the full run; bits 1 / 16
//     refused; BuildCalibrateCommand(14) exact JSON.
//   * U1 calibration entry points (verified, never invented):
//     BED_MESH_CALIBRATE PROBE_COUNT=11,11 (Snapmaker Orca start G-code,
//     Snapmaker wiki) + SHAPER_CALIBRATE (triage #913 log), completion
//     markers from Klipper master (bed_mesh.py / resonance_tester.py),
//     gcode_store parse + marker scan (stale marker never counts, "!!"
//     error line reported verbatim), homed_axes / printer-info parses,
//     gcode-help probe parse.
//   * Calibration lifecycle reporting: PrinterStatus wire names
//     (calibrating / last_calibration_unix / calibration_error),
//     CalibrationStateStore round-trip + tolerant load, dashboard-served
//     settings parse (object-map + array forms, defaults 14 / disabled).
//   * Capabilities list still carries calibrate + home + unload_filament
//     and never `power` (home/unload already existed for both brands;
//     this build adds no new wire name for them).
//   * FarmControl deserializes calibrate with and without
//     calibration_option (null = full run).
//   * Refusal when printing is a FarmPoller live-state gate
//     (RequireStateAsync idle-only, covered by the printer-controls
//     harness's gate pins) — this harness pins the pieces that gate
//     feeds on: the resolved option and the tracker record defaults.

using System.Reflection;
using System.Text.Json;
using C3DBridge;
using C3DBridge.Printers;

internal static class Program
{
    private static int _pass;
    private static int _fail;
    private static readonly List<string> _failures = new();

    private static void Check(bool ok, string name)
    {
        if (ok) { _pass++; Console.WriteLine($"  PASS {name}"); }
        else { _fail++; _failures.Add(name); Console.WriteLine($"  FAIL {name}"); }
    }

    private static readonly BindingFlags NonPubStatic =
        BindingFlags.NonPublic | BindingFlags.Static;

    private static MethodInfo MustMethod(Type t, string name, BindingFlags flags) =>
        t.GetMethod(name, flags) ?? throw new Exception($"method not found: {t.Name}.{name}");

    private static object? Invoke(Type t, string name, BindingFlags flags, params object?[] a) =>
        MustMethod(t, name, flags).Invoke(null, a);

    private static string Json(object? o) => JsonSerializer.Serialize(o);

    private static JsonElement Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    public static int Main()
    {
        var bambu = typeof(BambuAdapter);
        var snap = typeof(SnapmakerAdapter);

        // ---- version -----------------------------------------------
        var version = (string)typeof(C3DBridge.Program).GetField("Version", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
        Check(version == "2026.1207.2349-calibration-controls", $"version is 2026.1207.2349-calibration-controls (got {version})");

        // ---- Bambu bitmask (corrected: 8 = motor noise, NOT flow) ---
        Check((int)bambu.GetField("FullCalibrationOption", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)! == 14,
            "bambu FullCalibrationOption is 14 (2|4|8)");
        Check((bool)Invoke(bambu, "IsValidCalibrationOption", NonPubStatic, 2)!, "calibration option 2 valid");
        Check((bool)Invoke(bambu, "IsValidCalibrationOption", NonPubStatic, 4)!, "calibration option 4 valid");
        Check((bool)Invoke(bambu, "IsValidCalibrationOption", NonPubStatic, 8)!, "calibration option 8 valid (motor noise)");
        Check((bool)Invoke(bambu, "IsValidCalibrationOption", NonPubStatic, 14)!, "calibration option 14 (2|4|8) valid");
        Check((bool)Invoke(bambu, "IsValidCalibrationOption", NonPubStatic, 6)!, "calibration option 6 (2|4) valid");
        Check(!(bool)Invoke(bambu, "IsValidCalibrationOption", NonPubStatic, 0)!, "calibration option 0 refused");
        Check(!(bool)Invoke(bambu, "IsValidCalibrationOption", NonPubStatic, 1)!, "calibration option 1 refused (lidar bit, X1-only)");
        Check(!(bool)Invoke(bambu, "IsValidCalibrationOption", NonPubStatic, 15)!, "calibration option 15 refused (lidar bit smuggled in)");
        Check(!(bool)Invoke(bambu, "IsValidCalibrationOption", NonPubStatic, 16)!, "calibration option 16 refused (bad bit)");
        var resolvedNull = (ValueTuple<bool, int, string>)Invoke(bambu, "ResolveCalibrationOption", NonPubStatic, new object?[] { null })!;
        Check(resolvedNull.Item1 && resolvedNull.Item2 == 14, "calibration null option resolves to full run 14");
        var resolved6 = (ValueTuple<bool, int, string>)Invoke(bambu, "ResolveCalibrationOption", NonPubStatic, 6)!;
        Check(resolved6.Item1 && resolved6.Item2 == 6, "calibration option 6 resolves to 6");
        var resolved1 = (ValueTuple<bool, int, string>)Invoke(bambu, "ResolveCalibrationOption", NonPubStatic, 1)!;
        Check(!resolved1.Item1 && resolved1.Item3.Contains("motor noise"), "calibration option 1 refusal names motor noise, not flow");
        Check(Json(Invoke(bambu, "BuildCalibrateCommand", NonPubStatic, 14)) ==
            "{\"print\":{\"command\":\"calibration\",\"option\":14}}",
            "bambu BuildCalibrateCommand(14) exact JSON");
        Check((string)Invoke(bambu, "DescribeCalibrationOption", NonPubStatic, 14)! ==
            "bed leveling + vibration compensation + motor noise cancellation",
            "DescribeCalibrationOption(14) names all three routines");
        Check((string)Invoke(bambu, "DescribeCalibrationOption", NonPubStatic, 6)! ==
            "bed leveling + vibration compensation",
            "DescribeCalibrationOption(6) names bed + vibration");
        Check((string)Invoke(bambu, "DescribeCalibrationOption", NonPubStatic, 8)! ==
            "motor noise cancellation",
            "DescribeCalibrationOption(8) names motor noise alone");

        // ---- U1 entry points (verified strings, never invented) ----
        Check((string)snap.GetField("BedMeshCalibrateScript", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!
            == "BED_MESH_CALIBRATE PROBE_COUNT=11,11",
            "u1 bed mesh script is the vendor form BED_MESH_CALIBRATE PROBE_COUNT=11,11");
        Check((string)snap.GetField("ShaperCalibrateScript", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!
            == "SHAPER_CALIBRATE",
            "u1 shaper script is SHAPER_CALIBRATE");
        Check((string)snap.GetField("BedMeshCalibrateDoneMarker", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!
            == "Bed Mesh state has been saved to profile",
            "u1 bed mesh done marker is Klipper's saved-profile line");
        Check((string)snap.GetField("ShaperCalibrateDoneMarker", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!
            == "Shaper calibration data written to",
            "u1 shaper done marker is Klipper's data-written line");

        // ---- U1 gcode_store parse + marker scan ---------------------
        var storeJson = """
            {"result": {"gcode_store": [
              {"message": "BED_MESH_CALIBRATE PROBE_COUNT=11,11", "time": 100.0, "type": "command"},
              {"message": "Bed Mesh state has been saved to profile [default] for the current session.  The SAVE_CONFIG command will update the printer config", "time": 101.5, "type": "response"},
              {"message": "Shaper calibration data written to /userdata/gcodes/shaper_calibrate/calibration_data_x_20261119_231623.csv file", "time": 200.0, "type": "response"},
              {"message": "!! Must home axis first", "time": 300.0, "type": "response"}
            ]}}
            """;
        var entries = (List<SnapmakerAdapter.GcodeStoreEntry>)Invoke(snap, "ParseGcodeStore", NonPubStatic, Parse(storeJson))!;
        Check(entries.Count == 4, "gcode_store parses 4 entries");
        Check(entries[1].Message.Contains("Bed Mesh state has been saved"), "gcode_store keeps the mesh marker line");
        var foundMesh = (ValueTuple<bool, string?>)Invoke(snap, "FindStoreMarker", NonPubStatic, entries, 99.0, "Bed Mesh state has been saved to profile")!;
        Check(foundMesh.Item1 && foundMesh.Item2 is null, "marker scan finds the mesh marker after sinceTime");
        var staleMesh = (ValueTuple<bool, string?>)Invoke(snap, "FindStoreMarker", NonPubStatic, entries, 150.0, "Bed Mesh state has been saved to profile")!;
        Check(!staleMesh.Item1, "marker scan ignores a stale marker from an earlier run");
        var foundShaper = (ValueTuple<bool, string?>)Invoke(snap, "FindStoreMarker", NonPubStatic, entries, 150.0, "Shaper calibration data written to")!;
        Check(foundShaper.Item1, "marker scan finds the shaper marker after sinceTime");
        var errOnly = (ValueTuple<bool, string?>)Invoke(snap, "FindStoreMarker", NonPubStatic, entries, 250.0, "Bed Mesh state has been saved to profile")!;
        Check(!errOnly.Item1 && errOnly.Item2 is not null && errOnly.Item2.Contains("Must home axis first"),
            "marker scan reports the Klipper !! error line verbatim when no marker follows");
        var emptyStore = (List<SnapmakerAdapter.GcodeStoreEntry>)Invoke(snap, "ParseGcodeStore", NonPubStatic, Parse("{}"))!;
        Check(emptyStore.Count == 0, "gcode_store parse of a body without result is empty, never throws");

        // ---- U1 homed / ready parses --------------------------------
        Check((string)Invoke(snap, "ParseHomedAxes", NonPubStatic,
                Parse("{\"result\":{\"status\":{\"toolhead\":{\"homed_axes\":\"xyz\"}}}}"))! == "xyz",
            "homed_axes xyz parses");
        Check((string)Invoke(snap, "ParseHomedAxes", NonPubStatic,
                Parse("{\"result\":{\"status\":{\"toolhead\":{\"homed_axes\":\"xy\"}}}}"))! == "xy",
            "homed_axes xy (partial) parses as xy, not xyz");
        Check((string)Invoke(snap, "ParseHomedAxes", NonPubStatic, Parse("{}"))! == "",
            "homed_axes missing parses as empty");
        Check((string)Invoke(snap, "ParsePrinterInfoState", NonPubStatic,
                Parse("{\"result\":{\"state\":\"ready\"}}"))! == "ready",
            "printer/info state ready parses");
        Check((string)Invoke(snap, "ParsePrinterInfoState", NonPubStatic,
                Parse("{\"result\":{\"state\":\"error\"}}"))! == "error",
            "printer/info state error parses");

        // ---- U1 gcode-help probe parse ------------------------------
        var help = (HashSet<string>?)Invoke(snap, "ParseGcodeHelp", NonPubStatic,
            Parse("{\"result\":{\"BED_MESH_CALIBRATE\":{},\"SHAPER_CALIBRATE\":{},\"G28\":{},\"AUTO_FEEDING\":{}}}"))!;
        Check(help is not null && help.Contains("BED_MESH_CALIBRATE") && help.Contains("SHAPER_CALIBRATE"),
            "gcode-help parse lists both calibration commands");
        Check(help is not null && !help.Contains("CALIBRATE_TOOLHEAD_OFFSET"),
            "gcode-help parse does not invent a toolhead-offset macro");

        // ---- lifecycle wire names on PrinterStatus ------------------
        var st = new PrinterStatus { Name = "P2S", Calibrating = true, LastCalibrationUnix = 1796000000, CalibrationError = "" };
        var stJson = Json(st);
        Check(stJson.Contains("\"calibrating\":true"), "PrinterStatus serializes calibrating:true");
        Check(stJson.Contains("\"last_calibration_unix\":1796000000"), "PrinterStatus serializes last_calibration_unix");
        Check(stJson.Contains("\"calibration_error\":\"\""), "PrinterStatus serializes calibration_error empty");
        var stDefault = new PrinterStatus { Name = "X2D" };
        Check(!stDefault.Calibrating && stDefault.LastCalibrationUnix is null && stDefault.CalibrationError == "",
            "PrinterStatus calibration defaults are false / null / empty (unknown, never invented)");
        var stFailed = new PrinterStatus { Name = "U1", Calibrating = false, LastCalibrationUnix = 1795000000, CalibrationError = "Bed mesh calibration failed: boom" };
        Check(Json(stFailed).Contains("\"calibration_error\":\"Bed mesh calibration failed: boom\""),
            "PrinterStatus serializes a failure reason verbatim");

        // ---- CalibrationStateStore round-trip + tolerant load -------
        var tmpDir = Path.Combine(Path.GetTempPath(), "calib-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmpDir);
        var tmpFile = Path.Combine(tmpDir, "calibration-state.json");
        var outcomes = new Dictionary<string, CalibrationStateRecord>(StringComparer.OrdinalIgnoreCase)
        {
            ["P2S"] = new CalibrationStateRecord(1796000000, ""),
            ["U1"] = new CalibrationStateRecord(null, "Shaper step timed out"),
        };
        CalibrationStateStore.Save(outcomes, tmpFile);
        var loaded = CalibrationStateStore.Load(tmpFile);
        Check(loaded.TryGetValue("P2S", out var p2s) && p2s.LastCalibrationUnix == 1796000000 && p2s.CalibrationError == "",
            "calibration store round-trips a success record");
        Check(loaded.TryGetValue("U1", out var u1) && u1.LastCalibrationUnix is null && u1.CalibrationError == "Shaper step timed out",
            "calibration store round-trips a failure-only record");
        var emptyOutcomes = new Dictionary<string, CalibrationStateRecord>(StringComparer.OrdinalIgnoreCase)
        {
            ["X2D"] = new CalibrationStateRecord(null, ""),
        };
        CalibrationStateStore.Save(emptyOutcomes, tmpFile);
        Check(CalibrationStateStore.Load(tmpFile).Count == 0,
            "calibration store drops a record with no success time and no error");
        File.WriteAllText(tmpFile, "{ not json");
        Check(CalibrationStateStore.Load(tmpFile).Count == 0,
            "calibration store reads corrupt JSON as empty, never throws");
        Check(CalibrationStateStore.Load(Path.Combine(tmpDir, "missing.json")).Count == 0,
            "calibration store reads a missing file as empty");
        Directory.Delete(tmpDir, recursive: true);

        // ---- dashboard-served settings parse ------------------------
        var mapForm = Parse("{\"printers\":{\"P2S\":{\"auto_calibration_enabled\":true,\"auto_calibration_interval_days\":14,\"maintenance_mode\":true}}}");
        var mapParsed = (Dictionary<string, DashboardClient.CalibrationSettings>)Invoke(typeof(DashboardClient), "ParseCalibrationSettings", NonPubStatic, mapForm)!;
        Check(mapParsed.TryGetValue("P2S", out var p2sSettings) && p2sSettings.AutoCalibrationEnabled
            && p2sSettings.AutoCalibrationIntervalDays == 14 && p2sSettings.MaintenanceMode,
            "calibration settings parse object-map form (enabled, 14 days, maintenance)");
        var arrayForm = Parse("{\"printers\":[{\"printer_name\":\"U1\",\"auto_calibration_enabled\":false,\"maintenance_mode\":false}]}");
        var arrayParsed = (Dictionary<string, DashboardClient.CalibrationSettings>)Invoke(typeof(DashboardClient), "ParseCalibrationSettings", NonPubStatic, arrayForm)!;
        Check(arrayParsed.TryGetValue("U1", out var u1Settings) && !u1Settings.AutoCalibrationEnabled
            && u1Settings.AutoCalibrationIntervalDays == 14 && !u1Settings.MaintenanceMode,
            "calibration settings parse array form (interval defaults to 14 when absent)");
        var noPrinters = (Dictionary<string, DashboardClient.CalibrationSettings>)Invoke(typeof(DashboardClient), "ParseCalibrationSettings", NonPubStatic, Parse("{}"))!;
        Check(noPrinters.Count == 0, "calibration settings parse of a body without printers is empty");
        var badInterval = Parse("{\"printers\":{\"X2D\":{\"auto_calibration_enabled\":true,\"auto_calibration_interval_days\":0}}}");
        var badParsed = (Dictionary<string, DashboardClient.CalibrationSettings>)Invoke(typeof(DashboardClient), "ParseCalibrationSettings", NonPubStatic, badInterval)!;
        Check(badParsed.TryGetValue("X2D", out var x2dSettings) && x2dSettings.AutoCalibrationIntervalDays == 14,
            "calibration settings parse falls back to 14 days on an unusable interval");

        // ---- capabilities: calibrate + home + unload, never power ---
        var caps = (string[])typeof(DashboardClient).GetField("BridgeCapabilities", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        Check(caps.Contains("calibrate"), "capabilities list carries calibrate");
        Check(caps.Contains("calibrate_u1"), "capabilities list carries calibrate_u1 (U1 gate token, §F.47 — bare calibrate proves nothing about the U1)");
        Check(caps.Contains("home"), "capabilities list carries home");
        Check(caps.Contains("unload_filament"), "capabilities list carries unload_filament");
        Check(!caps.Contains("power"), "capabilities list never claims power");

        // ---- FarmControl deserializes calibrate ----------------------
        var fcFull = JsonSerializer.Deserialize<FarmControl>("{\"command\":\"calibrate\",\"printer_ip\":\"10.0.0.1\"}")!;
        Check(fcFull.CalibrationOption is null, "FarmControl calibrate without calibration_option deserializes null (full run)");
        var fcOpt = JsonSerializer.Deserialize<FarmControl>("{\"command\":\"calibrate\",\"printer_ip\":\"10.0.0.1\",\"calibration_option\":6}")!;
        Check(fcOpt.CalibrationOption == 6, "FarmControl calibrate with calibration_option 6 deserializes 6");

        Console.WriteLine($"TOTAL {_pass + _fail} checks, {_pass} passed, {_fail} failed");
        if (_fail > 0)
        {
            Console.WriteLine("FAILURES:");
            foreach (var f in _failures) Console.WriteLine($"  - {f}");
        }
        return _fail == 0 ? 0 : 1;
    }
}
