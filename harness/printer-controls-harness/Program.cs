// printer-controls-harness — tests for the 2026.1126.1768-wake-stale-recovery bridge build (1765 u1-tool-assignment carried over).
// 1762 adds: live nozzle diameters on all three printers — U1 live
// extruder objects first (ParseLiveNozzleDiameters, proven by the Nov 23
// probe: T0 0.2 / T1–T3 0.4 as JSON numbers), configfile as a per-toolhead
// fallback only (ParseNozzleDiameters now accepts numeric strings —
// Klipper configfile values are strings, "0.400", which the 1761
// number-only check rejected into "unknown" for every toolhead), and
// Bambu diameters from the MQTT push report (ParseNozzleDiameters:
// print.nozzle_diameter on single-nozzle P2S, device.nozzle.info[]
// id/diameter on dual-nozzle X2D, pybambu form; the top-level key is
// never read on a dual-nozzle printer).
// 1761 adds: the raw G-code console validator (ValidateRawGcode —
// print-starting / homing-into-a-print / over-max-temp / M112 / M999
// refusals, U1 configfile max_temp + active-toolhead limits, Bambu
// 300/120/65 maxima), the FarmControl `gcode_line` carrier (extension
// data — the dashboard half serves it next build), `raw_gcode` in the
// capabilities list, and the per-toolhead nozzle-diameter parser
// (ParseNozzleDiameters — configfile extruder* sections, ground-truth
// shape T0 0.2 / T1–T3 0.4 as a parser fixture, never hardcoded).
// 1797 added: per-unit AMS dryer — ParseAms keeps one decoded dry block
// per unit (DryUnits) + tray_now (ActiveTrayNow); ResolveDryTray takes a
// target unit (prefers it, falls back to first match); DryStartGate is
// per-unit (refuses only when the print feeds from the target unit);
// FarmControl carries dry_ams_id; the status push sends dry_units and
// ams_id per slot.
// 1760 added: Bambu speed readback (spd_lvl / spd_mag), AMS dry-state decode
// (info bitfield + temp / humidity_raw / dry_time / dry_sf_reason),
// ResolveDryTray skipping code-less trays, the lights farm-list name
// check (ResolveControlAdapter), and the status-push capabilities list.
//
// Pins, against the REAL bridge code (internal statics via reflection,
// public records directly):
//   * Bambu payload shapes: print_speed param, skip_objects obj_list,
//     clean_print_error, calibration bitmask, gcode_line temp/fan forms
//     (with the trailing newline the P2S protocol doc shows).
//   * Bambu clamps/refusals: temp maxima (nozzle 300 / bed 120 /
//     chamber 65), fan percent -> S, calibration bitmask bits.
//   * Bambu telemetry parse: nozzle_temper / bed_temper /
//     chamber_temper (5 = no-sensor sentinel), cooling_fan_speed
//     0-15 -> percent.
//   * U1 filament parse (design §1c) from the LIVE Nov 22 probe
//     values: 4x PLA (blue/black/red/white), blank filament_detect
//     placeholders (no disagreement, print_task_config wins),
//     white-vs-empty via type/exist (never the color string),
//     single-slot Known=true, multi-slot Known=false with slots,
//     mismatched arrays -> Known=false, RFID disagreement logged
//     (print_task_config still wins).
//   * U1 script builders: AUTO_FEEDING EXTRUDER=n LOAD=1 / UNLOAD=1
//     (the LOAD_FILAMENT / UNLOAD_FILAMENT macros are gone),
//     SET_HEATER_TEMPERATURE, M220/M221 (50-150 clamp), M106/M107,
//     SET_GCODE_OFFSET (clamped ±0.2), SET_PRINT_FILAMENT_CONFIG
//     (hex color only), EXCLUDE_OBJECT name boundary.
//   * U1 helpers: heater max_temp parse, gcode-help parse, motion
//     parse (gcode_move + toolhead + fan / fan_generic fallback).
//   * Wire names: FarmControl deserializes every new field;
//     PrinterStatus serializes the new telemetry fields;
//     Program.Version is the build string; BridgeConfig defaults
//     home_power_allowed to true (A7 approved Nov 22 19:58 EST).
//   * 1797: ParseAms DryUnits (one decoded dry block per unit) +
//     ActiveTrayNow (tray_now); PrintingAmsUnit tray_now -> unit
//     (tray/4, 254/255 external = none); DryStartGate per-unit
//     (printing-from-target refuses, other-unit / external /
//     idle / error allows, unknown tray_now refuses);
//     ResolveDryTray target-unit preference + first-match
//     fallback; FarmControl dry_ams_id; AmsDryUnit wire names.
//   * 1760: ParseTelemetry spd_lvl/spd_mag; ParseDryBlock info
//     bitfield (state bits 4-7, sub-status bits 22-25) + temp /
//     humidity_raw / dry_time / dry_sf_reason; ParseAms carries the
//     decoded dry fields; ResolveDryTray skips a code-less match;
//     ResolveControlAdapter serial-first resolution (1811:
//     serial, then name, then IP; lights accepts a serial
//     match exactly like a name match and still refuses an
//     IP-only match); BridgeCapabilities lists every
//     executable command and never `power`.
// 1811 adds: serial matching for controls — the U1's
// bridge-config name is its IP ("10.0.0.231"), so a lights
// intent naming it "U1" fell to the IP-only path and was
// refused; the dashboard's serial-key ("lava", the learned
// Moonraker hostname) now resolves it by identity.
// FarmControl carries printer_serial; PrinterRegistry
// indexes by SerialKey (empty keys never match) and
// Reload() rebuilds that index too.
//
// RUN (from the bridge-machine-update dir):
//   ~/.dotnet/dotnet build -c Release src/C3DBridge/C3DBridge.csproj
//   ~/.dotnet/dotnet run -c Release --project harness/printer-controls-harness/printer-controls-harness.csproj
// Exit code 0 = all pass. No printer, no dashboard, no network.

using System.Reflection;
using System.Text.Json;
using C3DBridge;
using C3DBridge.Printers;

internal static class PrinterControlsHarness
{
    private static int _pass;
    private static int _fail;
    private static readonly List<string> _failures = new();

    private static void Check(bool ok, string name)
    {
        if (ok) { _pass++; Console.WriteLine($"  PASS {name}"); }
        else { _fail++; _failures.Add(name); Console.WriteLine($"  FAIL {name}"); }
    }

    private static MethodInfo MustMethod(Type t, string name, BindingFlags flags) =>
        t.GetMethod(name, flags) ?? throw new Exception($"method not found: {t.Name}.{name}");

    private static object? Invoke(Type t, string name, BindingFlags flags, params object?[] a) =>
        MustMethod(t, name, flags).Invoke(null, a);

    private static readonly BindingFlags NonPubStatic =
        BindingFlags.NonPublic | BindingFlags.Static;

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

        // ---- version + A7 flag default -------------------------------
        var version = (string)typeof(Program).GetField("Version", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
        Check(version == "2026.1206.2252-fan-active-toolhead", $"version is 2026.1206.2252-fan-active-toolhead (got {version})");
        Check(new BridgeConfig().HomePowerAllowed, "BridgeConfig defaults home_power_allowed=true (A7 approved Nov 22 19:58 EST)");

        // ---- Bambu payload shapes ------------------------------------
        Check(Json(Invoke(bambu, "BuildPrintSpeedCommand", NonPubStatic, 2)) ==
            """{"print":{"sequence_id":"1","command":"print_speed","param":"2"}}""",
            "bambu print_speed preset 2 payload");
        Check(Json(Invoke(bambu, "BuildSkipObjectsCommand", NonPubStatic, new List<int> { 3, 5 })) ==
            """{"print":{"command":"skip_objects","obj_list":[3,5]}}""",
            "bambu skip_objects obj_list [3,5] payload");
        Check(Json(Invoke(bambu, "BuildClearPrintErrorCommand", NonPubStatic)) ==
            """{"print":{"command":"clean_print_error"}}""",
            "bambu clean_print_error payload");
        Check(Json(Invoke(bambu, "BuildCalibrateCommand", NonPubStatic, 6)) ==
            """{"print":{"command":"calibration","option":6}}""",
            "bambu calibration option 6 payload");

        // ---- Bambu temp gcode (design form, trailing newline) --------
        CheckTemp(bambu, "nozzle", 220, true, "M104 S220\n", "bambu nozzle 220 -> M104 S220\\n");
        CheckTemp(bambu, "bed", 60, true, "M140 S60\n", "bambu bed 60 -> M140 S60\\n");
        CheckTemp(bambu, "chamber", 60, true, "M141 S60\n", "bambu chamber 60 -> M141 S60\\n");
        CheckTemp(bambu, "nozzle", 0, true, "M104 S0\n", "bambu nozzle 0 (heater off) allowed");
        CheckTemp(bambu, "nozzle", 301, false, "", "bambu nozzle 301 refused (>300)");
        CheckTemp(bambu, "bed", 121, false, "", "bambu bed 121 refused (>120)");
        CheckTemp(bambu, "chamber", 66, false, "", "bambu chamber 66 refused (>65)");
        CheckTemp(bambu, "extruder", 220, false, "", "bambu heater 'extruder' refused (nozzle/bed/chamber only)");
        CheckTemp(bambu, "nozzle", null, false, "", "bambu missing target refused");

        // ---- Bambu fan ------------------------------------------------
        Check((int)Invoke(bambu, "FanPercentToS", NonPubStatic, 50)! == 128, "bambu fan 50% -> S128");
        Check((int)Invoke(bambu, "FanPercentToS", NonPubStatic, 0)! == 0, "bambu fan 0% -> S0");
        Check((int)Invoke(bambu, "FanPercentToS", NonPubStatic, 100)! == 255, "bambu fan 100% -> S255");
        Check((string)Invoke(bambu, "BuildFanGcode", NonPubStatic, 0)! == "M107\n", "bambu fan 0% -> M107");
        Check((string)Invoke(bambu, "BuildFanGcode", NonPubStatic, 50)! == "M106 S128\n", "bambu fan 50% -> M106 S128");
        Check((string)Invoke(bambu, "BuildFanGcode", NonPubStatic, 150)! == "M106 S255\n", "bambu fan 150% clamped to M106 S255");

        // ---- Bambu calibration bitmask ---------------------------------
        Check((bool)Invoke(bambu, "IsValidCalibrationOption", NonPubStatic, 2)!, "calibration option 2 valid");
        Check((bool)Invoke(bambu, "IsValidCalibrationOption", NonPubStatic, 14)!, "calibration option 14 (2|4|8) valid");
        Check(!(bool)Invoke(bambu, "IsValidCalibrationOption", NonPubStatic, 0)!, "calibration option 0 refused");
        Check(!(bool)Invoke(bambu, "IsValidCalibrationOption", NonPubStatic, 1)!, "calibration option 1 refused (bad bit)");
        Check(!(bool)Invoke(bambu, "IsValidCalibrationOption", NonPubStatic, 16)!, "calibration option 16 refused (bad bit)");

        // ---- Bambu telemetry parse --------------------------------------
        var tele = (ValueTuple<double?, double?, double?, double?, int?, int?, double?, ValueTuple<double?>>)Invoke(bambu, "ParseTelemetry", NonPubStatic,
            Parse("""{"gcode_state":"RUNNING","nozzle_temper":215.5,"bed_temper":60.0,"chamber_temper":32,"cooling_fan_speed":"15"}"""))!;
        Check(tele.Item1 == 215.5 && tele.Item2 == 60.0 && tele.Item3 == 32 && tele.Item4 == 100 &&
            tele.Item5 is null && tele.Item6 is null,
            "bambu telemetry full report (fan 15 -> 100%, no speed keys -> null)");
        var tele2 = (ValueTuple<double?, double?, double?, double?, int?, int?, double?, ValueTuple<double?>>)Invoke(bambu, "ParseTelemetry", NonPubStatic,
            Parse("""{"nozzle_temper":200,"cooling_fan_speed":"8","chamber_temper":5}"""))!;
        Check(tele2.Item1 == 200 && tele2.Item2 is null && tele2.Item3 is null && tele2.Item4 == 53 &&
            tele2.Item5 is null && tele2.Item6 is null,
            "bambu telemetry: fan 8 -> 53%, chamber 5 sentinel -> null, bed absent -> null, no speed -> null");
        var tele3 = (ValueTuple<double?, double?, double?, double?, int?, int?, double?, ValueTuple<double?>>)Invoke(bambu, "ParseTelemetry", NonPubStatic,
            Parse("""{"gcode_state":"IDLE"}"""))!;
        Check(tele3.Item1 is null && tele3.Item2 is null && tele3.Item3 is null && tele3.Item4 is null &&
            tele3.Item5 is null && tele3.Item6 is null,
            "bambu telemetry empty report -> all null");
        // ---- Bambu speed readback (1760: spd_lvl / spd_mag) --------------
        var tele4 = (ValueTuple<double?, double?, double?, double?, int?, int?, double?, ValueTuple<double?>>)Invoke(bambu, "ParseTelemetry", NonPubStatic,
            Parse("""{"gcode_state":"RUNNING","spd_lvl":3,"spd_mag":"124"}"""))!;
        Check(tele4.Item5 == 3 && tele4.Item6 == 124,
            "bambu speed readback: spd_lvl 3 (sport), spd_mag string 124 -> 124");
        var tele5 = (ValueTuple<double?, double?, double?, double?, int?, int?, double?, ValueTuple<double?>>)Invoke(bambu, "ParseTelemetry", NonPubStatic,
            Parse("""{"spd_lvl":"2","spd_mag":166}"""))!;
        Check(tele5.Item5 == 2 && tele5.Item6 == 166,
            "bambu speed readback: spd_lvl string 2 -> 2, spd_mag 166 (ludicrous)");
        var tele6 = (ValueTuple<double?, double?, double?, double?, int?, int?, double?, ValueTuple<double?>>)Invoke(bambu, "ParseTelemetry", NonPubStatic,
            Parse("""{"spd_lvl":9,"spd_mag":-5}"""))!;
        Check(tele6.Item5 is null && tele6.Item6 is null,
            "bambu speed readback: preset 9 and magnitude -5 are out of range -> null, never clamped");

        // ---- U1 filament parse: live probe fixture -----------------------
        const string livePtc = """{"filament_vendor":["Snapmaker","Generic","Snapmaker","Snapmaker"],"filament_type":["PLA","PLA","PLA","PLA"],"filament_sub_type":["Matte","","SnapSpeed","SnapSpeed"],"filament_color_rgba":["1E88E5FF","000000FF","E72F1DFF","E2DEDBFF"],"filament_exist":[true,true,true,true],"filament_official":[true,true,true,true]}""";
        const string blankFd = """{"info":[{"VENDOR":"NONE","MAIN_TYPE":"NONE","SUB_TYPE":"NONE","RGB_1":0,"ALPHA":0,"OFFICIAL":false},{"VENDOR":"NONE","MAIN_TYPE":"NONE","SUB_TYPE":"NONE","RGB_1":0,"ALPHA":0,"OFFICIAL":false},{"VENDOR":"NONE","MAIN_TYPE":"NONE","SUB_TYPE":"NONE","RGB_1":0,"ALPHA":0,"OFFICIAL":false},{"VENDOR":"NONE","MAIN_TYPE":"NONE","SUB_TYPE":"NONE","RGB_1":0,"ALPHA":0,"OFFICIAL":false}],"state":[1,1,1,1]}""";
        var live = ParseFilament(snap, livePtc, blankFd);
        Check(!live.State.Known && live.State.Slots.Count == 4, "u1 live probe: 4 populated slots, Known=false (no single filament)");
        Check(live.State.Slots[0].Slot == "0" && live.State.Slots[0].Material == "PLA Matte" && live.State.Slots[0].Color == "1E88E5",
            "u1 live probe slot 1 (wire id \"0\" = tool T0): PLA Matte #1E88E5 (blue)");
        Check(live.State.Slots[1].Slot == "1" && live.State.Slots[1].Material == "PLA" && live.State.Slots[1].Color == "000000",
            "u1 live probe slot 2 (wire id \"1\" = tool T1): PLA #000000 (black)");
        Check(live.State.Slots[2].Slot == "2" && live.State.Slots[2].Material == "PLA SnapSpeed" && live.State.Slots[2].Color == "E72F1D",
            "u1 live probe slot 3 (wire id \"2\" = tool T2): PLA SnapSpeed #E72F1D (red)");
        Check(live.State.Slots[3].Slot == "3" && live.State.Slots[3].Material == "PLA SnapSpeed" && live.State.Slots[3].Color == "E2DEDB",
            "u1 live probe slot 4 (wire id \"3\" = tool T3): PLA SnapSpeed #E2DEDB (white)");
        Check(live.State.Material == "" && live.State.Color == "", "u1 live probe: top-level material/color empty with 4 slots");
        Check(live.Disagreement is null, "u1 live probe: blank filament_detect placeholders cause no disagreement");

        // ---- U1 filament: single slot / white-vs-empty -------------------
        var single = ParseFilament(snap,
            """{"filament_type":["PLA","NONE","NONE","NONE"],"filament_color_rgba":["1E88E5FF","FFFFFFFF","FFFFFFFF","FFFFFFFF"],"filament_exist":[true,false,false,false]}""",
            null);
        Check(single.State.Known && single.State.Material == "PLA" && single.State.Color == "1E88E5" && single.State.Slots.Count == 1,
            "u1 single slot: Known=true, PLA #1E88E5");
        var white = ParseFilament(snap,
            """{"filament_type":["PLA","NONE"],"filament_color_rgba":["FFFFFFFF","FFFFFFFF"],"filament_exist":[true,false]}""",
            null);
        Check(white.State.Known && white.State.Color == "FFFFFF" && white.State.Slots.Count == 1,
            "u1 white vs empty: FFFFFFFF + PLA + exist = white #FFFFFF, FFFFFFFF + NONE = empty");
        var existFalse = ParseFilament(snap,
            """{"filament_type":["PLA"],"filament_color_rgba":["1E88E5FF"],"filament_exist":[false]}""",
            null);
        Check(!existFalse.State.Known && existFalse.State.Slots.Count == 0,
            "u1 exist=false with PLA type = empty slot");
        var mismatch = ParseFilament(snap,
            """{"filament_type":["PLA","PLA"],"filament_color_rgba":["1E88E5FF","000000FF"],"filament_exist":[true]}""",
            null);
        Check(!mismatch.State.Known && mismatch.State.Slots.Count == 0,
            "u1 mismatched array lengths -> Known=false, no slots");
        var noArrays = ParseFilament(snap, """{}""", null);
        Check(!noArrays.State.Known, "u1 missing filament arrays -> Known=false");

        // ---- U1 filament: RFID cross-check -------------------------------
        var disagreeType = ParseFilament(snap,
            """{"filament_type":["PLA"],"filament_color_rgba":["1E88E5FF"],"filament_exist":[true]}""",
            """{"info":[{"VENDOR":"Snapmaker","MAIN_TYPE":"PETG","SUB_TYPE":"Basic","RGB_1":1978685,"ALPHA":255,"OFFICIAL":true}]}""");
        Check(disagreeType.Disagreement is not null && disagreeType.Disagreement.Contains("slot 1") && disagreeType.State.Material == "PLA",
            "u1 cross-check: tag PETG vs print_task_config PLA disagrees, print_task_config wins");
        var disagreeColor = ParseFilament(snap,
            """{"filament_type":["PLA"],"filament_color_rgba":["1E88E5FF"],"filament_exist":[true]}""",
            """{"info":[{"VENDOR":"Snapmaker","MAIN_TYPE":"PLA","SUB_TYPE":"Basic","RGB_1":16711680,"ALPHA":255,"OFFICIAL":true}]}""");
        Check(disagreeColor.Disagreement is not null && disagreeColor.Disagreement.Contains("FF0000"),
            "u1 cross-check: tag color #FF0000 vs #1E88E5 disagrees");
        var agreeTag = ParseFilament(snap,
            """{"filament_type":["PLA"],"filament_color_rgba":["3366CCFF"],"filament_exist":[true]}""",
            """{"info":[{"VENDOR":"Generic","MAIN_TYPE":"PLA","SUB_TYPE":"Basic","RGB_1":3368652,"ALPHA":255,"OFFICIAL":true}]}""");
        Check(agreeTag.Disagreement is null, "u1 cross-check: matching tag (3368652 = 0x3366CC) agrees");

        // ---- U1 RgbaToRgb --------------------------------------------------
        Check((string)Invoke(snap, "RgbaToRgb", NonPubStatic, "3366CC80")! == "3366CC", "u1 rgba 3366CC80 -> 3366CC");
        Check((string)Invoke(snap, "RgbaToRgb", NonPubStatic, "FFFFFF")! == "FFFFFF", "u1 rgba FFFFFF -> FFFFFF");
        Check((string)Invoke(snap, "RgbaToRgb", NonPubStatic, "ZZZ")! == "", "u1 rgba garbage -> empty, not guessed");

        // ---- U1 script builders ----------------------------------------------
        Check((string)Invoke(snap, "BuildAutoFeedingScript", NonPubStatic, 1, true)! == "AUTO_FEEDING EXTRUDER=1 LOAD=1",
            "u1 load script: AUTO_FEEDING EXTRUDER=1 LOAD=1");
        Check((string)Invoke(snap, "BuildAutoFeedingScript", NonPubStatic, 3, false)! == "AUTO_FEEDING EXTRUDER=3 UNLOAD=1",
            "u1 unload script: AUTO_FEEDING EXTRUDER=3 UNLOAD=1 (no LOAD_FILAMENT macro)");
        Check((string)Invoke(snap, "BuildTempScript", NonPubStatic, "extruder1", 220)! == "SET_HEATER_TEMPERATURE HEATER=extruder1 TARGET=220",
            "u1 temp script: SET_HEATER_TEMPERATURE HEATER=extruder1 TARGET=220");
        Check((string)Invoke(snap, "BuildSpeedScript", NonPubStatic, 200)! == "M220 S150", "u1 speed 200 clamped to M220 S150");
        Check((string)Invoke(snap, "BuildSpeedScript", NonPubStatic, 20)! == "M220 S50", "u1 speed 20 clamped to M220 S50");
        Check((string)Invoke(snap, "BuildSpeedScript", NonPubStatic, 120)! == "M220 S120", "u1 speed 120 -> M220 S120");
        Check((string)Invoke(snap, "BuildFlowScript", NonPubStatic, 90)! == "M221 S90", "u1 flow 90 -> M221 S90");
        Check((string)Invoke(snap, "BuildZOffsetScript", NonPubStatic, 0.5)! == "SET_GCODE_OFFSET Z_ADJUST=0.2 MOVE=1", "u1 Z 0.5 clamped to 0.2");
        Check((string)Invoke(snap, "BuildZOffsetScript", NonPubStatic, -0.05)! == "SET_GCODE_OFFSET Z_ADJUST=-0.05 MOVE=1", "u1 Z -0.05 -> SET_GCODE_OFFSET Z_ADJUST=-0.05 MOVE=1");
        Check((string)Invoke(snap, "BuildFilamentRecordScript", NonPubStatic, 0, "PLA", "E2DEDBFF", false)! ==
            "SET_PRINT_FILAMENT_CONFIG CONFIG_EXTRUDER=0 FILAMENT_TYPE=PLA FILAMENT_COLOR_RGBA=E2DEDBFF",
            "u1 filament record script");
        Check((string?)typeof(SnapmakerAdapter).GetField("EmergencyStopPath", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null) == "/printer/emergency_stop",
            "u1 emergency stop endpoint is POST /printer/emergency_stop (never M112)");
        Check((string?)typeof(SnapmakerAdapter).GetField("RestartPath", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null) == "/printer/restart",
            "u1 restart endpoint is POST /printer/restart");
        Check((string?)typeof(SnapmakerAdapter).GetField("FirmwareRestartPath", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null) == "/printer/firmware_restart",
            "u1 firmware restart endpoint is POST /printer/firmware_restart");

        // ---- U1 color hex boundary --------------------------------------------
        CheckColorToRgba(snap, "E2DEDB", true, "E2DEDBFF", "u1 record color E2DEDB -> E2DEDBFF");
        CheckColorToRgba(snap, "#1e88e5", true, "1E88E5FF", "u1 record color #1e88e5 -> 1E88E5FF");
        CheckColorToRgba(snap, "1E88E5FF", true, "1E88E5FF", "u1 record color 1E88E5FF passes through");
        CheckColorToRgba(snap, "Black", false, "", "u1 record color name 'Black' refused (hex only)");
        CheckColorToRgba(snap, "FFF", false, "", "u1 record color 'FFF' refused");

        // ---- U1 object-name boundary -------------------------------------------
        CheckName(snap, "Cube", true, "u1 object name 'Cube' safe");
        CheckName(snap, "Cube 1", false, "u1 object name with space refused");
        CheckName(snap, "A;B", false, "u1 object name with ; refused");
        CheckName(snap, "A=B", false, "u1 object name with = refused");
        CheckName(snap, "", false, "u1 empty object name refused");

        // ---- U1 heater max_temp parse -------------------------------------------
        var maxTemps = (Dictionary<string, double>)Invoke(snap, "ParseHeaterMaxTemps", NonPubStatic,
            Parse("""{"config":{"extruder":{"max_temp":300},"extruder1":{"max_temp":300},"extruder2":{},"heater_bed":{"max_temp":120}}}"""))!;
        Check(maxTemps.TryGetValue("extruder", out var m0) && m0 == 300, "u1 max_temp extruder 300");
        Check(maxTemps.TryGetValue("heater_bed", out var mb) && mb == 120, "u1 max_temp heater_bed 120");
        Check(!maxTemps.ContainsKey("extruder2"), "u1 heater without max_temp absent (never guessed)");

        // ---- U1 gcode-help parse --------------------------------------------------
        var help = (HashSet<string>?)Invoke(snap, "ParseGcodeHelp", NonPubStatic,
            Parse("""{"result":{"G28":"Home","AUTO_FEEDING":"Auto feed","EXCLUDE_OBJECT":"Exclude","M104":"Set temp"}}"""));
        Check(help is not null && help.Contains("AUTO_FEEDING") && help.Contains("EXCLUDE_OBJECT"),
            "u1 gcode help lists AUTO_FEEDING + EXCLUDE_OBJECT");
        var help2 = (HashSet<string>?)Invoke(snap, "ParseGcodeHelp", NonPubStatic,
            Parse("""{"result":{"G28":"Home"}}"""));
        Check(help2 is not null && !help2.Contains("EXCLUDE_OBJECT"),
            "u1 gcode help without EXCLUDE_OBJECT -> absent (control refused)");
        Check(Invoke(snap, "ParseGcodeHelp", NonPubStatic, Parse("""{"error":"nope"}""")) is null,
            "u1 gcode help unfamiliar shape -> null (unknown, probe failure proceeds)");

        // ---- U1 motion parse --------------------------------------------------------
        var motion = (SnapmakerAdapter.U1Motion)Invoke(snap, "ParseMotion", NonPubStatic,
            Parse("""{"gcode_move":{"speed_factor":1.5,"extrude_factor":0.9},"toolhead":{"extruder":"extruder1"},"fan":{"speed":0.5}}"""))!;
        Check(motion.SpeedFactor == 1.5 && motion.ExtrudeFactor == 0.9 && motion.FanPercent == 50 && motion.ActiveExtruder == "extruder1",
            "u1 motion: speed 1.5, extrude 0.9, fan 0.5 -> 50%, active extruder1");
        var motion2 = (SnapmakerAdapter.U1Motion)Invoke(snap, "ParseMotion", NonPubStatic,
            Parse("""{"gcode_move":{"speed_factor":1.0,"extrude_factor":1.0},"toolhead":{"extruder":"extruder"},"fan_generic cavity_fan":{"speed":0.25},"fan_generic e1_fan":{"speed":0.6}}"""))!;
        Check(motion2.FanPercent == 60 && motion2.ActiveExtruder == "extruder",
            "u1 motion: fallback skips cavity_fan (chamber fan, never a part fan) and takes first part fan e1_fan 0.6 -> 60%");
        var motion2b = (SnapmakerAdapter.U1Motion)Invoke(snap, "ParseMotion", NonPubStatic,
            Parse("""{"gcode_move":{"speed_factor":1.0,"extrude_factor":1.0},"toolhead":{"extruder":"extruder"},"fan_generic cavity_fan":{"speed":0.25}}"""))!;
        Check(motion2b.FanPercent is null && motion2b.ActiveExtruder == "extruder",
            "u1 motion: only a non-part fan (cavity_fan) present -> fan unknown, never reported");
        // 2026.1206.2252-fan-active-toolhead — REPLAY of the
        // Dec 6, 2026 report ("Fan 0% even while printing"):
        // the 6-hangers print ran on T2 (extruder2) with
        // its part fan going; the old code read `fan`
        // (T0's fan, 0 while T0 idles) and the card showed
        // Fan 0%. The live U1 objects/list (Nov 23, 2026)
        // has `fan` + fan_generic e1_fan / e2_fan / e3_fan.
        var motionFanT2 = (SnapmakerAdapter.U1Motion)Invoke(snap, "ParseMotion", NonPubStatic,
            Parse("""{"gcode_move":{"speed_factor":1.0,"extrude_factor":1.0},"toolhead":{"extruder":"extruder2"},"fan":{"speed":0},"fan_generic e2_fan":{"speed":0.8}}"""))!;
        Check(motionFanT2.FanPercent == 80 && motionFanT2.ActiveExtruder == "extruder2",
            "u1 motion REPLAY: active extruder2, fan 0, e2_fan 0.8 -> 80% (was 0% before the fix)");
        var motionFanT3 = (SnapmakerAdapter.U1Motion)Invoke(snap, "ParseMotion", NonPubStatic,
            Parse("""{"gcode_move":{"speed_factor":1.0,"extrude_factor":1.0},"toolhead":{"extruder":"extruder3"},"fan":{"speed":0},"fan_generic e3_fan":{"speed":1.0}}"""))!;
        Check(motionFanT3.FanPercent == 100 && motionFanT3.ActiveExtruder == "extruder3",
            "u1 motion: active extruder3, fan 0, e3_fan 1.0 -> 100%");
        var motionFanT2Fallback = (SnapmakerAdapter.U1Motion)Invoke(snap, "ParseMotion", NonPubStatic,
            Parse("""{"gcode_move":{"speed_factor":1.0,"extrude_factor":1.0},"toolhead":{"extruder":"extruder2"},"fan":{"speed":0.3}}"""))!;
        Check(motionFanT2Fallback.FanPercent == 30 && motionFanT2Fallback.ActiveExtruder == "extruder2",
            "u1 motion: active extruder2, e2_fan absent, fan 0.3 -> 30% (fallback to the first part fan)");
        var motionFanT0Off = (SnapmakerAdapter.U1Motion)Invoke(snap, "ParseMotion", NonPubStatic,
            Parse("""{"gcode_move":{"speed_factor":1.0,"extrude_factor":1.0},"toolhead":{"extruder":"extruder"},"fan":{"speed":0},"fan_generic e1_fan":{"speed":0.9}}"""))!;
        Check(motionFanT0Off.FanPercent == 0 && motionFanT0Off.ActiveExtruder == "extruder",
            "u1 motion: active extruder's own fan genuinely off (first layers) reports 0 even while another toolhead's fan runs");
        var motion3 = (SnapmakerAdapter.U1Motion)Invoke(snap, "ParseMotion", NonPubStatic, Parse("""{}"""))!;
        Check(motion3.SpeedFactor is null && motion3.FanPercent is null && motion3.ActiveExtruder == "",
            "u1 motion empty -> all unknown");

        // ---- Bambu dry decode (1760: info bitfield + siblings) -----------
        // info 0x20: bits 4-7 = 2 DRYING, bits 22-25 = 0 OFF. temp as a
        // string, humidity_raw as a string, dry_time 180, [6] = running.
        var dryDrying = ParseDry(bambu,
            """{"id":0,"info":"0x00000020","temp":"45.5","humidity":"3","humidity_raw":"22","dry_time":180,"dry_sf_reason":[6]}""");
        Check(dryDrying is not null && dryDrying.Value.State == "drying" && dryDrying.Value.SubStatus == "off" &&
            dryDrying.Value.Temp == 45.5 && dryDrying.Value.Humidity == 22 &&
            dryDrying.Value.RemainingMinutes == 180 && dryDrying.Value.Refusals is { Count: 1 } &&
            dryDrying.Value.Refusals[0] == 6,
            "bambu dry decode: info 0x20 -> drying/off, temp 45.5, humidity 22%, 180 min left, refusals [6] (running)");
        // info 0x400020: state DRYING + sub-status HEATING (bits 22-25 = 1);
        // temp/humidity as numbers; dry_sf_reason [] = a dry can start.
        var dryHeating = ParseDry(bambu,
            """{"id":0,"info":"0x400020","temp":65,"humidity":2,"humidity_raw":15,"dry_time":0,"dry_sf_reason":[]}""");
        Check(dryHeating is not null && dryHeating.Value.State == "drying" && dryHeating.Value.SubStatus == "heating" &&
            dryHeating.Value.Temp == 65 && dryHeating.Value.Humidity == 15 &&
            dryHeating.Value.RemainingMinutes == 0 && dryHeating.Value.Refusals is { Count: 0 },
            "bambu dry decode: info 0x400020 -> drying/heating, temp 65, humidity 15%, 0 min, refusals [] (can start)");
        // info 0x0: OFF/OFF; bare hex without 0x; number kind; unmapped state.
        var dryOff = ParseDry(bambu, """{"info":"0x00000000","temp":24.0}""");
        Check(dryOff is not null && dryOff.Value.State == "off" && dryOff.Value.SubStatus == "off" && dryOff.Value.Temp == 24.0,
            "bambu dry decode: info 0x0 -> off/off, temp 24");
        var dryBareHex = ParseDry(bambu, """{"info":"20"}""");
        Check(dryBareHex is not null && dryBareHex.Value.State == "drying",
            "bambu dry decode: bare hex info '20' -> drying (0x20)");
        var dryNumber = ParseDry(bambu, """{"info":32}""");
        Check(dryNumber is not null && dryNumber.Value.State == "drying",
            "bambu dry decode: numeric info 32 -> drying");
        var dryUnknownState = ParseDry(bambu, """{"info":"0x000000F0"}""");
        Check(dryUnknownState is not null && dryUnknownState.Value.State == "" && dryUnknownState.Value.SubStatus == "off",
            "bambu dry decode: unmapped state value 15 -> '' (never invented)");
        var dryTempOnly = ParseDry(bambu, """{"temp":24.0}""");
        Check(dryTempOnly is not null && dryTempOnly.Value.State == "" && dryTempOnly.Value.Temp == 24.0,
            "bambu dry decode: temp alone IS a datum (state '' when no info, temp 24 reported)");
        Check(ParseDry(bambu, """{"tray":[]}""") is null,
            "bambu dry decode: unit with no drying datum at all -> null (try next unit)");
        Check(ParseDry(bambu, """{"info":"ZZZ"}""") is null,
            "bambu dry decode: unparsable info + nothing else -> null");
        // info-bits helper directly.
        Check((uint?)Invoke(bambu, "TryParseInfoBits", NonPubStatic, Parse("""{"info":"0x00000020"}""")) == 0x20,
            "bambu info bits: 0x00000020 -> 0x20");
        Check((uint?)Invoke(bambu, "TryParseInfoBits", NonPubStatic, Parse("""{"info":"20"}""")) == 0x20,
            "bambu info bits: bare '20' -> 0x20");
        Check((uint?)Invoke(bambu, "TryParseInfoBits", NonPubStatic, Parse("""{}""")) is null,
            "bambu info bits: absent -> null");
        // ---- Bambu dry decode through ParseAms (verbatim kept) ------------
        var amsDry = (AmsState)Invoke(bambu, "ParseAms", NonPubStatic,
            Parse("""{"ams":{"ams":[{"id":0,"info":"0x00000020","temp":"45.5","humidity":"3","humidity_raw":"22","dry_time":180,"dry_sf_reason":[6],"tray":[{"id":"0","tray_type":"PETG","tray_color":"000000FF","tray_info_idx":"GFG99"}]}]}}"""))!;
        Check(amsDry.DryStatus == "0x00000020" && amsDry.DryState == "drying" && amsDry.DryTemp == 45.5 &&
            amsDry.DryHumidity == 22 && amsDry.DryRemainingMinutes == 180 &&
            amsDry.DryRefusals is { Count: 1 } && amsDry.Slots.Count == 1,
            "bambu ParseAms: dry_status stays verbatim AND decoded dry fields ride the same state");
        var amsNoDry = (AmsState)Invoke(bambu, "ParseAms", NonPubStatic,
            Parse("""{"ams":{"ams":[{"id":0,"tray":[{"id":"0","tray_type":"PLA","tray_color":"FFFFFF00","tray_info_idx":"GFA01"}]}]}}"""))!;
        Check(amsNoDry.DryStatus == "" && amsNoDry.DryState == "" && amsNoDry.DryTemp is null &&
            amsNoDry.DryRemainingMinutes is null && amsNoDry.DryRefusals is null,
            "bambu ParseAms: unit with no drying datum -> dry fields empty/null, never guessed");
        var amsSecondUnit = (AmsState)Invoke(bambu, "ParseAms", NonPubStatic,
            Parse("""{"ams":{"ams":[{"id":0,"tray":[]},{"id":1,"info":"0x00000020","temp":50,"humidity_raw":30,"dry_time":60,"dry_sf_reason":[],"tray":[{"id":"4","tray_type":"PLA","tray_color":"FFFFFF00","tray_info_idx":"GFA01"}]}]}}"""))!;
        Check(amsSecondUnit.DryState == "drying" && amsSecondUnit.DryTemp == 50 && amsSecondUnit.DryRemainingMinutes == 60,
            "bambu ParseAms: first unit with a drying datum wins (unit 1 when unit 0 reports none)");

        // ---- ResolveDryTray skips a code-less match (1760) -----------------
        var dryTrayState = new AmsState
        {
            Slots = new List<AmsSlot>
            {
                new() { Slot = "0", Material = "PETG", Color = "000000", TrayInfoIdx = "", AmsId = 0 },
                new() { Slot = "1", Material = "PETG", Color = "FFFFFF", TrayInfoIdx = "GFG99", AmsId = 0 },
            },
        };
        var dryTray = (ValueTuple<int, string>?)Invoke(bambu, "ResolveDryTray", NonPubStatic, dryTrayState, "PETG", (int?)null);
        Check(dryTray is not null && dryTray.Value.Item1 == 0 && dryTray.Value.Item2 == "GFG99",
            "dry tray resolve: code-less PETG tray skipped, later PETG tray with code wins");
        var dryTrayNone = new AmsState
        {
            Slots = new List<AmsSlot> { new() { Slot = "0", Material = "PETG", Color = "000000", TrayInfoIdx = "", AmsId = 0 } },
        };
        Check(Invoke(bambu, "ResolveDryTray", NonPubStatic, dryTrayNone, "PETG", (int?)null) is null,
            "dry tray resolve: only a code-less match -> null (refused honestly)");
        Check(Invoke(bambu, "ResolveDryTray", NonPubStatic, dryTrayState, "ABS", (int?)null) is null,
            "dry tray resolve: no tray matches the material -> null");
        var dryTrayStop = (ValueTuple<int, string>?)Invoke(bambu, "ResolveDryTray", NonPubStatic, dryTrayState, null, (int?)null);
        Check(dryTrayStop is not null && dryTrayStop.Value.Item2 == "GFG99",
            "dry tray resolve (stop): first populated tray WITH a code, code-less first tray skipped");

        // ---- Per-unit dryer (1797) -----------------------------------------
        // Two units drying at once (X2D AMS-A + AMS-B): unit 0 drying
        // 45.5C / 180 min left, unit 1 drying/heating 65C / 60 min left,
        // tray_now "5" (AMS 1, tray 1) feeding the print.
        var amsTwoDry = (AmsState)Invoke(bambu, "ParseAms", NonPubStatic,
            Parse("""{"ams":{"tray_now":"5","ams":[{"id":0,"info":"0x00000020","temp":"45.5","humidity":"3","humidity_raw":"22","dry_time":180,"dry_sf_reason":[6],"tray":[{"id":"0","tray_type":"PETG","tray_color":"000000FF","tray_info_idx":"GFG99"}]},{"id":1,"info":"0x400020","temp":65,"humidity_raw":15,"dry_time":60,"dry_sf_reason":[],"tray":[{"id":"4","tray_type":"PLA","tray_color":"FFFFFF00","tray_info_idx":"GFA01"}]}]}}"""))!;
        Check(amsTwoDry.DryUnits.Count == 2 &&
            amsTwoDry.DryUnits[0].AmsId == 0 && amsTwoDry.DryUnits[0].State == "drying" &&
            amsTwoDry.DryUnits[0].SubStatus == "off" && amsTwoDry.DryUnits[0].Temp == 45.5 &&
            amsTwoDry.DryUnits[0].RemainingMinutes == 180 && amsTwoDry.DryUnits[0].Refusals is { Count: 1 } &&
            amsTwoDry.DryUnits[1].AmsId == 1 && amsTwoDry.DryUnits[1].State == "drying" &&
            amsTwoDry.DryUnits[1].SubStatus == "heating" && amsTwoDry.DryUnits[1].Temp == 65 &&
            amsTwoDry.DryUnits[1].Humidity == 15 && amsTwoDry.DryUnits[1].RemainingMinutes == 60 &&
            amsTwoDry.DryUnits[1].Refusals is { Count: 0 },
            "per-unit dryer ParseAms: TWO dry blocks kept, one per unit (0 drying 45.5C/180min, 1 drying/heating 65C/60min)");
        Check(amsTwoDry.DryState == "drying" && amsTwoDry.DryTemp == 45.5 && amsTwoDry.DryRemainingMinutes == 180,
            "per-unit dryer ParseAms: flat dry fields stay first-unit-with-data (unit 0) for old-dashboard compat");
        Check(amsTwoDry.ActiveTrayNow == 5 && amsTwoDry.Slots.Count == 2 &&
            amsTwoDry.Slots[0].AmsId == 0 && amsTwoDry.Slots[1].AmsId == 1,
            "per-unit dryer ParseAms: tray_now '5' parsed; slots carry their unit ids (0 and 1)");
        // A unit with no drying datum is absent from DryUnits, never invented.
        var amsOneDry = (AmsState)Invoke(bambu, "ParseAms", NonPubStatic,
            Parse("""{"ams":{"ams":[{"id":0,"tray":[{"id":"0","tray_type":"PETG","tray_color":"000000FF","tray_info_idx":"GFG99"}]},{"id":1,"info":"0x00000020","temp":50,"humidity_raw":30,"dry_time":60,"dry_sf_reason":[],"tray":[{"id":"4","tray_type":"PLA","tray_color":"FFFFFF00","tray_info_idx":"GFA01"}]}]}}"""))!;
        Check(amsOneDry.DryUnits.Count == 1 && amsOneDry.DryUnits[0].AmsId == 1 &&
            amsOneDry.DryUnits[0].State == "drying" && amsOneDry.ActiveTrayNow is null,
            "per-unit dryer ParseAms: unit with no datum is absent from DryUnits (only unit 1); no tray_now -> null");
        var amsTrayNowNum = (AmsState)Invoke(bambu, "ParseAms", NonPubStatic,
            Parse("""{"ams":{"tray_now":255,"ams":[{"id":0,"tray":[]}]}}"""))!;
        Check(amsTrayNowNum.ActiveTrayNow == 255,
            "per-unit dryer ParseAms: numeric tray_now 255 (external / none) parsed");

        // ---- PrintingAmsUnit: tray_now -> feeding unit ----------------------
        static int? UnitOf(Type bambu, int? trayNow) =>
            (int?)Invoke(bambu, "PrintingAmsUnit", NonPubStatic, new AmsState { ActiveTrayNow = trayNow });
        Check(UnitOf(bambu, 5) == 1, "per-unit dryer: tray_now 5 -> AMS 1 (tray 1)");
        Check(UnitOf(bambu, 1) == 0, "per-unit dryer: tray_now 1 -> AMS 0 (tray 1)");
        Check(UnitOf(bambu, 0) == 0, "per-unit dryer: tray_now 0 -> AMS 0 (tray 0)");
        Check(UnitOf(bambu, 255) is null, "per-unit dryer: tray_now 255 (external / none) -> no AMS unit");
        Check(UnitOf(bambu, 254) is null, "per-unit dryer: tray_now 254 (external spool) -> no AMS unit");
        Check(UnitOf(bambu, null) is null, "per-unit dryer: no tray_now -> unknown (null, never guessed)");
        Check(UnitOf(bambu, 128) == 128, "per-unit dryer: tray_now 128 (AMS-HT unit id) -> 128");

        // ---- DryStartGate: per-unit, fail closed on unknown -----------------
        static (bool, string) DryGate(Type bambu, string? state, int? trayNow, int target) =>
            (ValueTuple<bool, string>)Invoke(bambu, "DryStartGate", NonPubStatic, state, new AmsState { ActiveTrayNow = trayNow }, target)!;
        Check(!DryGate(bambu, "printing", 5, 1).Item1,
            "per-unit dryer gate: printing from AMS 1 (tray_now 5) + target 1 -> REFUSED");
        Check(DryGate(bambu, "printing", 5, 0).Item1,
            "per-unit dryer gate: printing from AMS 1 (tray_now 5) + target 0 -> ALLOWED (other unit)");
        Check(!DryGate(bambu, "printing", 1, 0).Item1,
            "per-unit dryer gate: printing from AMS 0 (tray_now 1) + target 0 -> REFUSED");
        Check(!DryGate(bambu, "printing", null, 0).Item1,
            "per-unit dryer gate: printing + no tray_now -> REFUSED (feeding unit unknown, fail closed)");
        Check(DryGate(bambu, "printing", 255, 0).Item1,
            "per-unit dryer gate: printing from external spool (tray_now 255) + target 0 -> ALLOWED");
        Check(DryGate(bambu, "printing", 254, 1).Item1,
            "per-unit dryer gate: printing from external spool (tray_now 254) + target 1 -> ALLOWED");
        Check(!DryGate(bambu, "printing", -1, 0).Item1,
            "per-unit dryer gate: printing + unrecognized tray_now -1 -> REFUSED");
        Check(!DryGate(bambu, "paused", 0, 0).Item1,
            "per-unit dryer gate: paused from AMS 0 (tray_now 0) + target 0 -> REFUSED (pause still holds the feed)");
        Check(DryGate(bambu, "idle", null, 0).Item1,
            "per-unit dryer gate: idle + no tray_now -> ALLOWED");
        Check(DryGate(bambu, "error", 0, 0).Item1,
            "per-unit dryer gate: error + tray_now 0 -> ALLOWED (no live print feeds any tray)");

        // ---- ResolveDryTray: target-unit preference + fallback --------------
        var twoUnitState = new AmsState
        {
            Slots = new List<AmsSlot>
            {
                new() { Slot = "0", Material = "PETG", Color = "000000", TrayInfoIdx = "GFG99", AmsId = 0 },
                new() { Slot = "4", Material = "PETG", Color = "FFFFFF", TrayInfoIdx = "GFG99", AmsId = 1 },
            },
        };
        var preferUnit1 = (ValueTuple<int, string>?)Invoke(bambu, "ResolveDryTray", NonPubStatic, twoUnitState, "PETG", (int?)1);
        Check(preferUnit1 is not null && preferUnit1.Value.Item1 == 1,
            "dry tray resolve (1797): target unit 1 preferred over unit 0 when both hold PETG");
        var preferUnit0 = (ValueTuple<int, string>?)Invoke(bambu, "ResolveDryTray", NonPubStatic, twoUnitState, "PETG", (int?)0);
        Check(preferUnit0 is not null && preferUnit0.Value.Item1 == 0,
            "dry tray resolve (1797): target unit 0 wins when asked");
        var onlyUnit0 = new AmsState
        {
            Slots = new List<AmsSlot>
            {
                new() { Slot = "0", Material = "PETG", Color = "000000", TrayInfoIdx = "GFG99", AmsId = 0 },
            },
        };
        var fallback = (ValueTuple<int, string>?)Invoke(bambu, "ResolveDryTray", NonPubStatic, onlyUnit0, "PETG", (int?)1);
        Check(fallback is not null && fallback.Value.Item1 == 0,
            "dry tray resolve (1797): requested unit has no PETG -> first-match fallback to unit 0");
        var codeLessTarget = new AmsState
        {
            Slots = new List<AmsSlot>
            {
                new() { Slot = "0", Material = "PETG", Color = "000000", TrayInfoIdx = "GFG99", AmsId = 0 },
                new() { Slot = "4", Material = "PETG", Color = "FFFFFF", TrayInfoIdx = "", AmsId = 1 },
            },
        };
        var fallbackCodeLess = (ValueTuple<int, string>?)Invoke(bambu, "ResolveDryTray", NonPubStatic, codeLessTarget, "PETG", (int?)1);
        Check(fallbackCodeLess is not null && fallbackCodeLess.Value.Item1 == 0,
            "dry tray resolve (1797): code-less PETG on target unit 1 skipped, falls back to coded unit 0");
        var stopTarget = (ValueTuple<int, string>?)Invoke(bambu, "ResolveDryTray", NonPubStatic, twoUnitState, null, (int?)1);
        Check(stopTarget is not null && stopTarget.Value.Item1 == 1,
            "dry tray resolve (1797, stop): target unit 1 names a tray on unit 1");

        // ---- Wire names: dry_ams_id + dry_units -----------------------------
        var dryControl = JsonSerializer.Deserialize<FarmControl>(
            """{"printer_ip":"10.0.0.10","printer_name":"X2D","command":"ams_dry_start","dry_material":"PETG","dry_duration_hours":4,"dry_rotate":true,"dry_ams_id":1}""")!;
        Check(dryControl.DryMaterial == "PETG" && dryControl.DryDurationHours == 4 && dryControl.DryRotate &&
            dryControl.DryAmsId == 1,
            "FarmControl deserializes dry_ams_id 1 with ams_dry_start");
        var dryControlNoUnit = JsonSerializer.Deserialize<FarmControl>(
            """{"command":"ams_dry_start","dry_material":"PLA"}""")!;
        Check(dryControlNoUnit.DryAmsId is null,
            "FarmControl deserializes dry_ams_id null when the dashboard sends none (older record)");
        var dryUnitsJson = JsonSerializer.Serialize(new AmsState
        {
            DryUnits = new List<AmsDryUnit>
            {
                new() { AmsId = 1, State = "drying", SubStatus = "heating", Temp = 65, Humidity = 15,
                    RemainingMinutes = 60, Refusals = new List<int>() },
            },
        });
        Check(dryUnitsJson.Contains("\"dry_units\":[{\"ams_id\":1,\"state\":\"drying\",\"sub_status\":\"heating\",\"temp\":65,\"humidity\":15,\"remaining_minutes\":60,\"refusals\":[]}]"),
            "AmsState serializes dry_units under the dashboard-read names (ams_id/state/sub_status/temp/humidity/remaining_minutes/refusals)");

        // ---- Lights farm-list name check (1760) ----------------------------
        var registry = new PrinterRegistry(new[]
        {
            new PrinterConfig { Name = "X2D", Type = "bambu", Ip = "10.0.0.10" },
            new PrinterConfig { Name = "P2S", Type = "bambu", Ip = "10.0.0.11" },
        });
        var resName = (ValueTuple<IPrinterAdapter?, bool>)Invoke(typeof(FarmPoller), "ResolveControlAdapter", NonPubStatic, registry, "X2D", "10.0.0.99", "")!;
        Check(resName.Item1 is not null && resName.Item2,
            "lights resolve: known name wins even with a stale IP (byName=true)");
        var resIpOnly = (ValueTuple<IPrinterAdapter?, bool>)Invoke(typeof(FarmPoller), "ResolveControlAdapter", NonPubStatic, registry, "Unknown", "10.0.0.11", "")!;
        Check(resIpOnly.Item1 is not null && resIpOnly.Item1.Name == "P2S" && !resIpOnly.Item2,
            "lights resolve: unknown name + known IP resolves the adapter but byName=false (lights refuses)");
        var resNone = (ValueTuple<IPrinterAdapter?, bool>)Invoke(typeof(FarmPoller), "ResolveControlAdapter", NonPubStatic, registry, "Unknown", "10.0.0.99", "")!;
        Check(resNone.Item1 is null && !resNone.Item2,
            "lights resolve: unknown name + unknown IP -> no adapter (refused)");
        var resCase = (ValueTuple<IPrinterAdapter?, bool>)Invoke(typeof(FarmPoller), "ResolveControlAdapter", NonPubStatic, registry, "x2d", "10.0.0.10", "")!;
        Check(resCase.Item1 is not null && resCase.Item2,
            "lights resolve: name match is case-insensitive (byName=true)");

        // ---- Serial matching (1811) -----------------------------------------
        // The U1's bridge-config name is its IP, not "U1": a lights
        // intent naming it "U1" fell to the IP-only path and was
        // refused. Its serial-key is the learned Moonraker
        // hostname "lava". The P2S keeps a config serial.
        // The X2D here has NO serial configured (empty SerialKey)
        // and must never match any serial.
        var serialRegistry = new PrinterRegistry(new[]
        {
            new PrinterConfig { Name = "10.0.0.231", Type = "snapmaker", Ip = "10.0.0.231", MoonrakerHostname = "lava" },
            new PrinterConfig { Name = "P2S", Type = "bambu", Ip = "10.0.0.125", Serial = "22E8AJ5C0900458" },
            new PrinterConfig { Name = "X2D", Type = "bambu", Ip = "10.0.0.10" },
        });
        Check(serialRegistry.FindBySerial("lava")?.Name == "10.0.0.231",
            "serial index: FindBySerial('lava') finds the U1 (Moonraker hostname is the serial-key)");
        Check(serialRegistry.FindBySerial("LAVA")?.Name == "10.0.0.231",
            "serial index: FindBySerial is case-insensitive ('LAVA' matches 'lava')");
        Check(serialRegistry.FindBySerial("  lava  ")?.Name == "10.0.0.231",
            "serial index: FindBySerial trims surrounding whitespace");
        Check(serialRegistry.FindBySerial("22E8AJ5C0900458")?.Name == "P2S",
            "serial index: FindBySerial finds the P2S by its config serial");
        Check(serialRegistry.FindBySerial("") is null && serialRegistry.FindBySerial("   ") is null,
            "serial index: empty / blank serial matches nothing");
        Check(serialRegistry.FindBySerial("no-such-serial") is null,
            "serial index: unknown serial matches nothing (no substitution)");
        var resU1Serial = (ValueTuple<IPrinterAdapter?, bool>)Invoke(typeof(FarmPoller), "ResolveControlAdapter", NonPubStatic, serialRegistry, "U1", "10.0.0.231", "lava")!;
        Check(resU1Serial.Item1 is not null && resU1Serial.Item1.Name == "10.0.0.231" && resU1Serial.Item2,
            "lights resolve (1811, U1 case): intent name 'U1' mismatches the configured name '10.0.0.231' but serial 'lava' resolves by identity (lights accepts)");
        var resU1SerialCase = (ValueTuple<IPrinterAdapter?, bool>)Invoke(typeof(FarmPoller), "ResolveControlAdapter", NonPubStatic, serialRegistry, "U1", "10.0.0.231", "LAVA")!;
        Check(resU1SerialCase.Item1 is not null && resU1SerialCase.Item1.Name == "10.0.0.231" && resU1SerialCase.Item2,
            "lights resolve (1811): serial match is case-insensitive");
        var resP2sStaleName = (ValueTuple<IPrinterAdapter?, bool>)Invoke(typeof(FarmPoller), "ResolveControlAdapter", NonPubStatic, serialRegistry, "10.0.0.125", "10.0.0.125", "22E8AJ5C0900458")!;
        Check(resP2sStaleName.Item1 is not null && resP2sStaleName.Item1.Name == "P2S" && resP2sStaleName.Item2,
            "lights resolve (1811, P2S case): stale-IP name '10.0.0.125' mismatches but serial resolves by identity (lights accepts)");
        var resEmptySerialName = (ValueTuple<IPrinterAdapter?, bool>)Invoke(typeof(FarmPoller), "ResolveControlAdapter", NonPubStatic, serialRegistry, "P2S", "10.0.0.99", "")!;
        Check(resEmptySerialName.Item1 is not null && resEmptySerialName.Item1.Name == "P2S" && resEmptySerialName.Item2,
            "lights resolve (1811): empty serial falls back to the name match exactly as before");
        var resEmptySerialIp = (ValueTuple<IPrinterAdapter?, bool>)Invoke(typeof(FarmPoller), "ResolveControlAdapter", NonPubStatic, serialRegistry, "Unknown", "10.0.0.125", "")!;
        Check(resEmptySerialIp.Item1 is not null && resEmptySerialIp.Item1.Name == "P2S" && !resEmptySerialIp.Item2,
            "lights resolve (1811): empty serial falls back to the IP match exactly as before (byIdentity=false, lights refuses)");
        var resUnknownSerial = (ValueTuple<IPrinterAdapter?, bool>)Invoke(typeof(FarmPoller), "ResolveControlAdapter", NonPubStatic, serialRegistry, "Unknown", "10.0.0.99", "no-such-serial")!;
        Check(resUnknownSerial.Item1 is null && !resUnknownSerial.Item2,
            "lights resolve (1811): unknown serial + unknown name + unknown IP -> no adapter (no substitution, reported failed)");
        var resUnknownSerialName = (ValueTuple<IPrinterAdapter?, bool>)Invoke(typeof(FarmPoller), "ResolveControlAdapter", NonPubStatic, serialRegistry, "P2S", "10.0.0.99", "no-such-serial")!;
        Check(resUnknownSerialName.Item1 is not null && resUnknownSerialName.Item1.Name == "P2S" && resUnknownSerialName.Item2,
            "lights resolve (1811): unknown serial does not block the name match");
        var resUnknownSerialIp = (ValueTuple<IPrinterAdapter?, bool>)Invoke(typeof(FarmPoller), "ResolveControlAdapter", NonPubStatic, serialRegistry, "Unknown", "10.0.0.125", "no-such-serial")!;
        Check(resUnknownSerialIp.Item1 is not null && resUnknownSerialIp.Item1.Name == "P2S" && !resUnknownSerialIp.Item2,
            "lights resolve (1811): unknown serial does not block the IP fallback (byIdentity=false)");
        var resEmptyKeySerial = (ValueTuple<IPrinterAdapter?, bool>)Invoke(typeof(FarmPoller), "ResolveControlAdapter", NonPubStatic, serialRegistry, "Unknown", "10.0.0.99", "x2d-serial")!;
        Check(resEmptyKeySerial.Item1 is null && !resEmptyKeySerial.Item2,
            "lights resolve (1811): an adapter with an empty SerialKey never matches a serial (X2D has no serial configured)");
        var resSerialBeatsName = (ValueTuple<IPrinterAdapter?, bool>)Invoke(typeof(FarmPoller), "ResolveControlAdapter", NonPubStatic, serialRegistry, "P2S", "10.0.0.99", "lava")!;
        Check(resSerialBeatsName.Item1 is not null && resSerialBeatsName.Item1.Name == "10.0.0.231" && resSerialBeatsName.Item2,
            "lights resolve (1811): serial is tried first — serial 'lava' wins over a matching name 'P2S'");
        // Reload() must rebuild the serial index too: same config
        // keeps the serial match; dropping the U1 drops it.
        serialRegistry.Reload(new[]
        {
            new PrinterConfig { Name = "10.0.0.231", Type = "snapmaker", Ip = "10.0.0.231", MoonrakerHostname = "lava" },
            new PrinterConfig { Name = "P2S", Type = "bambu", Ip = "10.0.0.125", Serial = "22E8AJ5C0900458" },
            new PrinterConfig { Name = "X2D", Type = "bambu", Ip = "10.0.0.10" },
        });
        Check(serialRegistry.FindBySerial("lava")?.Name == "10.0.0.231",
            "serial index: Reload() with the same config keeps the serial match");
        serialRegistry.Reload(new[]
        {
            new PrinterConfig { Name = "P2S", Type = "bambu", Ip = "10.0.0.125", Serial = "22E8AJ5C0900458" },
        });
        Check(serialRegistry.FindBySerial("lava") is null && serialRegistry.FindBySerial("22E8AJ5C0900458")?.Name == "P2S",
            "serial index: Reload() dropping the U1 drops its serial; the P2S serial survives");

        // ---- Wire names: printer_serial (1811) ------------------------------
        var serialControl = JsonSerializer.Deserialize<FarmControl>(
            """{"printer_ip":"10.0.0.231","printer_name":"U1","command":"lights","printer_serial":"lava"}""")!;
        Check(serialControl.PrinterSerial == "lava" && serialControl.PrinterName == "U1",
            "FarmControl deserializes printer_serial 'lava' with a lights intent");
        var serialControlNone = JsonSerializer.Deserialize<FarmControl>(
            """{"printer_ip":"10.0.0.231","printer_name":"U1","command":"lights"}""")!;
        Check(serialControlNone.PrinterSerial == "",
            "FarmControl deserializes printer_serial '' when the dashboard sends none (older record)");

        // ---- Capabilities list (1760) ---------------------------------------
        var caps = (string[])typeof(DashboardClient).GetField("BridgeCapabilities", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        Check(caps.Contains("ams_dry_start") && caps.Contains("ams_dry_stop") && caps.Contains("set_speed") &&
            caps.Contains("lights") && caps.Contains("lights_off") && caps.Contains("home") &&
            caps.Contains("set_filament_record") && caps.Contains("raw_gcode") && caps.Contains("install_slicers") && caps.Contains("firmware_push") && caps.Length == 27,
            "capabilities: lists the 27 executable commands (incl. ams_dry_start/stop, home, raw_gcode, install_slicers, firmware_push)");
        Check(!caps.Contains("power"),
            "capabilities: never claims `power` (no verified power path on any brand)");

        // ---- Wire names: FarmControl + PrinterStatus -------------------------------
        var control = JsonSerializer.Deserialize<FarmControl>(
            """{"printer_ip":"10.0.0.231","printer_name":"U1","command":"set_temp","heater":"extruder1","target_temp":220,"fan_percent":50,"speed_preset":2,"speed_percent":120,"flow_percent":90,"obj_list":[3,5],"object_name":"Cube","calibration_option":6,"z_adjust":0.1,"tray_index":1,"material":"PLA","color":"E2DEDBFF","gcode_line":"M106 S128"}""")!;
        Check(control.Heater == "extruder1" && control.TargetTemp == 220 && control.FanPercent == 50 &&
            control.SpeedPreset == 2 && control.SpeedPercent == 120 && control.FlowPercent == 90 &&
            control.ObjList is { Count: 2 } && control.ObjList[0] == 3 && control.ObjectName == "Cube" &&
            control.CalibrationOption == 6 && control.ZAdjust == 0.1 && control.TrayIndex == 1 &&
            control.RawGcodeLine == "M106 S128",
            "FarmControl deserializes every new 0257 field + raw_gcode gcode_line (extension data)");
        var statusJson = JsonSerializer.Serialize(new PrinterStatus
        {
            Name = "X2D", State = "printing", NozzleTemp = 215.5, BedTemp = 60, ChamberTemp = 31,
            FanSpeed = 50, SpeedFactor = 1.5, ExtrudeFactor = 0.9, SpeedPreset = 3, SpeedPercent = 124,
            NozzleDiameters = new Dictionary<string, double> { ["0"] = 0.2, ["1"] = 0.4 },
            Ams = new AmsState { Known = true, Material = "PETG", Color = "000000", DryStatus = "0x00000020",
                DryState = "drying", DrySubStatus = "off", DryTemp = 45.5, DryHumidity = 22,
                DryRemainingMinutes = 180, DryRefusals = new List<int> { 6 } },
        });
        Check(statusJson.Contains("\"nozzle_temp\":215.5") && statusJson.Contains("\"bed_temp\":60") &&
            statusJson.Contains("\"chamber_temp\":31") && statusJson.Contains("\"fan_speed\":50") &&
            statusJson.Contains("\"speed_factor\":1.5") && statusJson.Contains("\"extrude_factor\":0.9") &&
            statusJson.Contains("\"speed_preset\":3") && statusJson.Contains("\"speed_percent\":124") &&
            statusJson.Contains("\"nozzle_diameters\":{\"0\":0.2,\"1\":0.4}") &&
            statusJson.Contains("\"dry_state\":\"drying\"") && statusJson.Contains("\"dry_temp\":45.5") &&
            statusJson.Contains("\"dry_humidity\":22") && statusJson.Contains("\"dry_remaining_minutes\":180") &&
            statusJson.Contains("\"dry_refusals\":[6]"),
            "PrinterStatus serializes the 1760 telemetry + dry fields + per-toolhead nozzle_diameters under the dashboard-read names");

        // ---- Raw G-code console validator (1761) ---------------------------
        // Fixture: the U1's configfile max_temp map (heater -> C).
        var u1Max = new Dictionary<string, double>
        {
            ["extruder"] = 300, ["extruder1"] = 300, ["extruder2"] = 300, ["extruder3"] = 300,
            ["heater_bed"] = 120,
        };
        // Refusals: no line / print-starting / dangerous / motion-into-print.
        CheckRaw(null, "bambu", "idle", true, null, null, false, "raw: null line refused");
        CheckRaw("", "bambu", "idle", true, null, null, false, "raw: empty line refused");
        CheckRaw("M24", "bambu", "printing", true, null, null, false, "raw: M24 print-start refused");
        CheckRaw("M32", "bambu", "idle", true, null, null, false, "raw: M32 print-start refused");
        CheckRaw("M23 test.gcode", "bambu", "idle", true, null, null, false, "raw: M23 file-select refused");
        CheckRaw("M600", "bambu", "idle", true, null, null, false, "raw: M600 filament-change refused (load/unload owns it)");
        CheckRaw("M109 S200", "bambu", "idle", true, null, null, false, "raw: M109 blocking-wait heat refused");
        CheckRaw("M190 S60", "bambu", "idle", true, null, null, false, "raw: M190 blocking-wait heat refused");
        CheckRaw("M112", "snapmaker", "idle", true, u1Max, "extruder", false, "raw: M112 refused (use emergency_stop / Cancel)");
        CheckRaw("M999", "snapmaker", "idle", true, u1Max, "extruder", false, "raw: M999 refused (use restart control)");
        CheckRaw("M303 E0 S200", "bambu", "idle", true, null, null, false, "raw: M303 PID autotune refused");
        CheckRaw("M500", "bambu", "idle", true, null, null, false, "raw: M500 config-write refused");
        CheckRaw("SET_HEATER_TEMPERATURE HEATER=extruder TARGET=200", "snapmaker", "idle", true, u1Max, "extruder", false, "raw: SET_* refused (typed set_temp owns it)");
        CheckRaw("AUTO_FEEDING EXTRUDER=0 LOAD=1", "snapmaker", "idle", true, u1Max, "extruder", false, "raw: AUTO_FEEDING refused (load/unload owns it)");
        CheckRaw("SAVE_CONFIG", "snapmaker", "idle", true, u1Max, "extruder", false, "raw: SAVE_CONFIG refused");
        CheckRaw("G28", "bambu", "printing", true, null, null, false, "raw: G28 homing into a print refused");
        CheckRaw("G1 X10 Y10", "bambu", "printing", true, null, null, false, "raw: G1 motion into a print refused");
        CheckRaw("M84", "bambu", "printing", true, null, null, false, "raw: M84 motors-off under a print refused");
        CheckRaw("T1", "snapmaker", "idle", true, u1Max, "extruder", false, "raw: bare tool change refused");
        CheckRaw("G92 E0", "bambu", "idle", true, null, null, false, "raw: G92 position-set refused");
        CheckRaw("M82", "bambu", "idle", true, null, null, false, "raw: M82 extrusion-mode change refused");
        CheckRaw("M104 S200\nM140 S60", "bambu", "idle", true, null, null, false, "raw: multi-line block refused");
        CheckRaw("; just a comment", "bambu", "idle", true, null, null, false, "raw: comment-only line refused");
        CheckRaw("M220 S200", "bambu", "idle", true, null, null, false, "raw: M220 S200 refused (outside 50-150 clamp)");
        CheckRaw("G28", "bambu", "idle", false, null, null, false, "raw: G28 refused while home_power_allowed is off");
        CheckRaw("M104 S200", "bambu", "error", true, null, null, false, "raw: error state refused");
        CheckRaw("M106 S128", "bambu", "paused", true, null, null, false, "raw: paused state refused");
        // Refusals: over-max temperatures, both brands.
        CheckRaw("M104 S301", "bambu", "idle", true, null, null, false, "raw: bambu M104 S301 refused (>300)");
        CheckRaw("M140 S121", "bambu", "idle", true, null, null, false, "raw: bambu M140 S121 refused (>120)");
        CheckRaw("M141 S66", "bambu", "idle", true, null, null, false, "raw: bambu M141 S66 refused (>65)");
        CheckRaw("M104", "bambu", "idle", true, null, null, false, "raw: bambu M104 with no S refused");
        CheckRaw("M106 S300", "bambu", "idle", true, null, null, false, "raw: M106 S300 refused (>255)");
        CheckRaw("M104 S301", "snapmaker", "idle", true, u1Max, "extruder", false, "raw: U1 M104 S301 refused (>300 max_temp)");
        CheckRaw("M104 S200", "snapmaker", "idle", true, null, "extruder", false, "raw: U1 M104 refused when no max_temp map is known");
        CheckRaw("M104 S200", "snapmaker", "idle", true, u1Max, "", false, "raw: U1 M104 refused when the active toolhead is unknown");
        CheckRaw("M141 S30", "snapmaker", "idle", true, u1Max, "extruder", false, "raw: U1 M141 refused (chamber heater HELD)");
        CheckRaw("M140 S130", "snapmaker", "idle", true, u1Max, "extruder", false, "raw: U1 M140 S130 refused (>120 heater_bed max)");
        CheckRaw("M104 T5 S200", "snapmaker", "idle", true, u1Max, "extruder", false, "raw: U1 M104 T5 refused (outside T0-T3)");
        CheckRaw("M104 T1 S200", "bambu", "idle", true, null, null, false, "raw: bambu M104 with T refused (one nozzle)");
        // Allows: the clean line is what gets sent.
        CheckRaw("M106 S128", "bambu", "idle", true, null, null, true, "M106 S128", "raw: M106 S128 allowed (idle)");
        CheckRaw("M117 Hello", "bambu", "idle", true, null, null, true, "M117 Hello", "raw: M117 message allowed");
        CheckRaw("M104 S200", "bambu", "idle", true, null, null, true, "M104 S200", "raw: bambu M104 S200 allowed");
        CheckRaw("M104 S300", "bambu", "idle", true, null, null, true, "M104 S300", "raw: bambu M104 S300 allowed (at max)");
        CheckRaw("M104S200", "bambu", "idle", true, null, null, true, "M104S200", "raw: M104S200 attached param still checked (allowed at 200)");
        CheckRaw("M104S301", "bambu", "idle", true, null, null, false, "raw: M104S301 attached param still checked (refused >300)");
        CheckRaw("M104 S200 ; heat the nozzle", "bambu", "idle", true, null, null, true, "M104 S200", "raw: trailing comment stripped, code sent");
        CheckRaw("G28", "bambu", "idle", true, null, null, true, "G28", "raw: G28 allowed idle with home allowed");
        CheckRaw("G1 X10", "bambu", "idle", true, null, null, true, "G1 X10", "raw: G1 allowed idle");
        CheckRaw("M84", "bambu", "idle", true, null, null, true, "M84", "raw: M84 allowed idle");
        CheckRaw("M107", "bambu", "printing", true, null, null, true, "M107", "raw: M107 allowed printing");
        CheckRaw("M106 S128", "bambu", "printing", true, null, null, true, "M106 S128", "raw: M106 allowed printing");
        CheckRaw("M104 S200", "snapmaker", "idle", true, u1Max, "extruder1", true, "M104 S200", "raw: U1 M104 S200 allowed on active extruder1");
        CheckRaw("M104 T2 S200", "snapmaker", "idle", true, u1Max, "extruder", true, "M104 T2 S200", "raw: U1 M104 T2 S200 allowed (toolhead max looked up)");
        CheckRaw("M140 S60", "snapmaker", "idle", true, u1Max, "extruder", true, "M140 S60", "raw: U1 M140 S60 allowed (heater_bed max)");
        CheckRaw("M220 S120", "bambu", "idle", true, null, null, true, "M220 S120", "raw: M220 S120 allowed (inside 50-150 clamp)");
        CheckRaw("M221 S90", "bambu", "printing", true, null, null, true, "M221 S90", "raw: M221 S90 allowed printing");

        // ---- Nozzle diameters per toolhead (1761) --------------------------
        // Fixture shape: the configfile `config` wrapper with the
        // ground-truth diameters (Marlena, Nov 23: T0 0.2, T1–T3
        // 0.4) — this pins the PARSER against the truth; the
        // bridge never hardcodes these values.
        var groundTruth = ParseNozzle(Parse(
            """{"config":{"extruder":{"nozzle_diameter":0.2},"extruder1":{"nozzle_diameter":0.4},"extruder2":{"nozzle_diameter":0.4},"extruder3":{"nozzle_diameter":0.4}}}"""));
        Check(groundTruth.Count == 4 && groundTruth["0"] == 0.2 && groundTruth["1"] == 0.4 &&
            groundTruth["2"] == 0.4 && groundTruth["3"] == 0.4,
            "nozzle: ground-truth configfile (T0 0.2 / T1-T3 0.4) parses to the per-toolhead map");
        var flatShape = ParseNozzle(Parse(
            """{"extruder":{"nozzle_diameter":0.4},"heater_bed":{"max_temp":120}}"""));
        Check(flatShape.Count == 1 && flatShape["0"] == 0.4,
            "nozzle: flat configfile shape (no config wrapper) also parses; non-extruder sections ignored");
        var missing = ParseNozzle(Parse("""{"config":{"heater_bed":{"max_temp":120}}}"""));
        Check(missing.Count == 0,
            "nozzle: no extruder sections -> empty map (unknown, never guessed)");
        var nonNumeric = ParseNozzle(Parse("""{"config":{"extruder":{"nozzle_diameter":"abc"},"extruder1":{"nozzle_diameter":"0.4"}}}"""));
        Check(nonNumeric.Count == 1 && nonNumeric["1"] == 0.4,
            "nozzle: genuinely non-numeric nozzle_diameter skipped, numeric sibling kept (unknown, never guessed)");
        var nonPositive = ParseNozzle(Parse("""{"config":{"extruder":{"nozzle_diameter":0},"extruder1":{"nozzle_diameter":-0.4}}}"""));
        Check(nonPositive.Count == 0,
            "nozzle: zero / negative diameters skipped (only positive numbers kept)");

        // ---- Nozzle diameters per toolhead (1762) --------------------------
        // 1762 CORRECTS 1761: Klipper configfile values are STRINGS
        // ("0.400" — the Nov 23 probe's configfile.json), so a numeric
        // string parses; the 1761 number-only check is what made the
        // bridge report "unknown" for every toolhead. The LIVE U1
        // source is the extruder objects (ParseLiveNozzleDiameters),
        // proven by the probe's extruders-toolhead-ptc.json: T0 0.2 /
        // T1–T3 0.4 as JSON numbers. Bambu: print.nozzle_diameter
        // (single) / print.device.nozzle.info[] (dual, pybambu form).
        var stringCfg = ParseNozzle(Parse(
            """{"config":{"extruder":{"nozzle_diameter":"0.2"},"extruder1":{"nozzle_diameter":"0.4"},"extruder2":{"nozzle_diameter":"0.4"},"extruder3":{"nozzle_diameter":"0.4"}}}"""));
        Check(stringCfg.Count == 4 && stringCfg["0"] == 0.2 && stringCfg["1"] == 0.4 &&
            stringCfg["2"] == 0.4 && stringCfg["3"] == 0.4,
            "nozzle: string configfile values (\"0.2\"/\"0.4\", the probe's real form) parse to the per-toolhead map");
        var liveU1 = ParseLiveNozzle(Parse(
            """{"extruder":{"nozzle_diameter":0.2},"extruder1":{"nozzle_diameter":0.4},"extruder2":{"nozzle_diameter":0.4},"extruder3":{"nozzle_diameter":0.4}}"""));
        Check(liveU1.Count == 4 && liveU1["0"] == 0.2 && liveU1["1"] == 0.4 &&
            liveU1["2"] == 0.4 && liveU1["3"] == 0.4,
            "nozzle: live U1 extruder objects (probe T0 0.2 / T1-T3 0.4) parse to the per-toolhead map");
        var livePartial = ParseLiveNozzle(Parse(
            """{"extruder":{"nozzle_diameter":0.2},"extruder2":{"nozzle_diameter":"0.4"}}"""));
        Check(livePartial.Count == 2 && livePartial["0"] == 0.2 && livePartial["2"] == 0.4,
            "nozzle: live U1 partial (missing toolheads stay out; the configfile fallback fills them, never guessed)");
        var liveEmpty = ParseLiveNozzle(Parse("""{"toolhead":{"extruder":"extruder"}}"""));
        Check(liveEmpty.Count == 0,
            "nozzle: live U1 with no extruder objects -> empty map (unknown, never guessed)");
        var bambuSingle = ParseBambuNozzle(Parse("""{"nozzle_diameter":"0.4","nozzle_temper":29.0}"""), false);
        Check(bambuSingle.Count == 1 && bambuSingle["0"] == 0.4,
            "nozzle: Bambu single (P2S) print.nozzle_diameter \"0.4\" -> {\"0\":0.4}");
        var bambuSingleNum = ParseBambuNozzle(Parse("""{"nozzle_diameter":0.6}"""), false);
        Check(bambuSingleNum.Count == 1 && bambuSingleNum["0"] == 0.6,
            "nozzle: Bambu single numeric nozzle_diameter also parses");
        var bambuSingleAbsent = ParseBambuNozzle(Parse("""{"nozzle_temper":29.0}"""), false);
        Check(bambuSingleAbsent.Count == 0,
            "nozzle: Bambu single without nozzle_diameter -> empty map (unknown, never guessed)");
        var bambuDual = ParseBambuNozzle(Parse(
            """{"device":{"nozzle":{"info":[{"id":0,"diameter":"0.4","type":"HS01"},{"id":1,"diameter":"0.6","type":"HS01"}]}}}"""), true);
        Check(bambuDual.Count == 2 && bambuDual["0"] == 0.4 && bambuDual["1"] == 0.6,
            "nozzle: Bambu dual (X2D) device.nozzle.info[] id/diameter -> per-nozzle map");
        var bambuDualIgnoresTop = ParseBambuNozzle(Parse(
            """{"nozzle_diameter":"0.8","device":{"nozzle":{"info":[{"id":0,"diameter":"0.4","type":"HS01"},{"id":1,"diameter":"0.4","type":"HS01"}]}}}"""), true);
        Check(bambuDualIgnoresTop.Count == 2 && bambuDualIgnoresTop["0"] == 0.4 && bambuDualIgnoresTop["1"] == 0.4,
            "nozzle: Bambu dual NEVER reads top-level nozzle_diameter (active-nozzle value would stomp the wrong nozzle)");
        var bambuDualPartial = ParseBambuNozzle(Parse(
            """{"device":{"nozzle":{"info":[{"id":0,"diameter":"0.4","type":"HS01"},{"id":1,"type":"HS01"}]}}}"""), true);
        Check(bambuDualPartial.Count == 1 && bambuDualPartial["0"] == 0.4,
            "nozzle: Bambu dual entry without a diameter stays out (unknown, never guessed)");
        var bambuDualBadId = ParseBambuNozzle(Parse(
            """{"device":{"nozzle":{"info":[{"id":2,"diameter":"0.4","type":"HS01"}]}}}"""), true);
        Check(bambuDualBadId.Count == 0,
            "nozzle: Bambu dual entry with id outside 0/1 ignored");
        CheckDiameter("0.4", true, 0.4, "nozzle: TryParseDiameter accepts a JSON number");
        CheckDiameter("\"0.2\"", true, 0.2, "nozzle: TryParseDiameter accepts a numeric string");
        CheckDiameter("0", false, 0, "nozzle: TryParseDiameter rejects zero");
        CheckDiameter("-0.4", false, 0, "nozzle: TryParseDiameter rejects negative");
        CheckDiameter("\"abc\"", false, 0, "nozzle: TryParseDiameter rejects a non-numeric string");

        // ---- 1766 farm start gate: bed check removed -----------------------
        // 2026.1125.1766-remove-bed-check (Marlena, Nov 25 2026; dashboard
        // half is 0279): the automatic empty-bed gate is gone on ALL
        // printers. The only dashboard-flag gate on a farm-job start is
        // AMS (StartGateHoldReason). bed_confirmed / bed_check are still
        // read (no contract change) but never gate; Bambu delegation
        // ("printer") only selects the post-dispatch bed-watch monitor
        // (the printer's own HMS 0300-8017 detection), never a hold.
        string? Gate(FarmJob job) => (string?)Invoke(typeof(FarmPoller), "StartGateHoldReason", NonPubStatic, job);
        var u1HeldShape = new FarmJob { JobId = "farm_1795641375_6040", Printer = "U1", AmsConfirmed = true, BedConfirmed = false, BedCheck = "" };
        Check(Gate(u1HeldShape) is null,
            "1766 gate: U1 job, AMS confirmed, bed NOT confirmed, manual bed_check -> proceeds (the 6-hangers shape that was held)");
        var u1BedOk = new FarmJob { JobId = "u1-bed-ok", Printer = "U1", AmsConfirmed = true, BedConfirmed = true, BedCheck = "" };
        Check(Gate(u1BedOk) is null,
            "1766 gate: U1 job, AMS confirmed, bed confirmed -> proceeds");
        var bambuDelegated = new FarmJob { JobId = "bambu-delegated", Printer = "P2S", AmsConfirmed = true, BedConfirmed = false, BedCheck = "printer" };
        Check(Gate(bambuDelegated) is null,
            "1766 gate: Bambu job, AMS confirmed, bed NOT confirmed, bed_check printer -> proceeds (delegation harmless)");
        var bambuManual = new FarmJob { JobId = "bambu-manual", Printer = "X2D", AmsConfirmed = true, BedConfirmed = false, BedCheck = "" };
        Check(Gate(bambuManual) is null,
            "1766 gate: Bambu job, AMS confirmed, bed NOT confirmed, manual bed_check -> proceeds (bed never gates, delegation or not)");
        var amsNoBedOk = new FarmJob { JobId = "ams-unconfirmed-1", Printer = "U1", AmsConfirmed = false, BedConfirmed = true, BedCheck = "" };
        var amsNoReason = Gate(amsNoBedOk);
        Check(amsNoReason is not null && amsNoReason.Contains("AMS") && !amsNoReason.Contains("bed"),
            "1766 gate: AMS NOT confirmed, bed confirmed -> held, reason names AMS only (no bed half in the message)");
        var amsNoBedNo = new FarmJob { JobId = "ams-unconfirmed-2", Printer = "P2S", AmsConfirmed = false, BedConfirmed = false, BedCheck = "printer" };
        Check(Gate(amsNoBedNo) is not null,
            "1766 gate: AMS NOT confirmed, bed NOT confirmed, delegated -> still held (AMS is the gate)");
        var wireJob = JsonSerializer.Deserialize<FarmJob>(
            """{"job_id":"wire","printer":"U1","bed_confirmed":false,"bed_check":"printer","ams_confirmed":true}""")!;
        Check(!wireJob.BedConfirmed && wireJob.BedCheck == "printer" && wireJob.AmsConfirmed && wireJob.BedCheckDelegatedToPrinter,
            "1766 wire: bed_confirmed / bed_check / ams_confirmed still deserialize (no contract change); delegation detection intact for the bed-watch monitor");
        Check(Gate(wireJob) is null,
            "1766 wire: the deserialized delegated U1-shape job proceeds on AMS alone");

        Console.WriteLine();
        Console.WriteLine(_fail == 0
            ? $"ALL PASS ({_pass} checks)"
            : $"FAILURES: {_fail} of {_pass + _fail} — {string.Join("; ", _failures)}");
        return _fail == 0 ? 0 : 1;
    }

    private static void CheckRaw(string? line, string brand, string state, bool home,
        IReadOnlyDictionary<string, double>? maxTemps, string? active, bool expectOk, string name)
    {
        var r = (ValueTuple<bool, string, string>)Invoke(typeof(FarmPoller), "ValidateRawGcode", NonPubStatic,
            line, brand, state, home, maxTemps, active)!;
        Check(r.Item1 == expectOk, name + (r.Item1 != expectOk ? $" (ok={r.Item1}, reason='{r.Item2}')" : ""));
    }

    private static void CheckRaw(string? line, string brand, string state, bool home,
        IReadOnlyDictionary<string, double>? maxTemps, string? active, bool expectOk, string expectClean, string name)
    {
        var r = (ValueTuple<bool, string, string>)Invoke(typeof(FarmPoller), "ValidateRawGcode", NonPubStatic,
            line, brand, state, home, maxTemps, active)!;
        Check(r.Item1 == expectOk && r.Item3 == expectClean,
            name + (r.Item1 != expectOk ? $" (ok={r.Item1}, reason='{r.Item2}')" : "") + (r.Item3 != expectClean ? $" (clean='{r.Item3}')" : ""));
    }

    private static Dictionary<string, double> ParseNozzle(JsonElement configfile)
        => (Dictionary<string, double>)Invoke(typeof(SnapmakerAdapter), "ParseNozzleDiameters", NonPubStatic, configfile)!;

    private static Dictionary<string, double> ParseLiveNozzle(JsonElement status)
        => (Dictionary<string, double>)Invoke(typeof(SnapmakerAdapter), "ParseLiveNozzleDiameters", NonPubStatic, status)!;

    private static Dictionary<string, double> ParseBambuNozzle(JsonElement print, bool isDualNozzle)
        => (Dictionary<string, double>)Invoke(typeof(BambuAdapter), "ParseNozzleDiameters", NonPubStatic, print, isDualNozzle)!;

    private static void CheckDiameter(string json, bool expectOk, double expectMm, string name)
    {
        var args = new object?[] { Parse(json), 0.0 };
        var ok = (bool)Invoke(typeof(SnapmakerAdapter), "TryParseDiameter", NonPubStatic, args)!;
        Check(ok == expectOk && (double)args[1]! == expectMm,
            name + (ok != expectOk ? $" (ok={ok})" : "") + ((double)args[1]! != expectMm ? $" (mm={args[1]})" : ""));
    }

    private static void CheckTemp(Type bambu, string? heater, int? target, bool expectOk, string expectGcode, string name)
    {
        var args = new object?[] { heater, target, "", "" };
        var ok = (bool)Invoke(bambu, "TryBuildTempGcode", NonPubStatic, args)!;
        var gcode = (string)args[2]!;
        Check(ok == expectOk && gcode == expectGcode, name + (ok != expectOk ? $" (ok={ok})" : "") + (gcode != expectGcode ? $" (gcode='{gcode}')" : ""));
    }

    private static (string State, string SubStatus, double? Temp, int? Humidity, int? RemainingMinutes, List<int>? Refusals)? ParseDry(Type bambu, string unitJson)
    {
        var el = Parse(unitJson);
        return (ValueTuple<string, string, double?, int?, int?, List<int>?>?)Invoke(bambu, "ParseDryBlock", NonPubStatic, el);
    }

    private static (AmsState State, string? Disagreement) ParseFilament(Type snap, string ptcJson, string? fdJson)
    {
        using var ptcDoc = JsonDocument.Parse(ptcJson);
        JsonElement? fd = null;
        using var fdDoc = fdJson is null ? null : JsonDocument.Parse(fdJson);
        if (fdDoc is not null) fd = fdDoc.RootElement.Clone();
        var result = ((ValueTuple<AmsState, string?>)Invoke(snap, "ParseU1Filament", NonPubStatic, ptcDoc.RootElement.Clone(), fd))!;
        return result;
    }

    private static void CheckColorToRgba(Type snap, string? color, bool expectOk, string expectRgba, string name)
    {
        var args = new object?[] { color, "" };
        var ok = (bool)Invoke(snap, "TryColorToRgba", NonPubStatic, args)!;
        Check(ok == expectOk && (string)args[1]! == expectRgba, name);
    }

    private static void CheckName(Type snap, string? name, bool expectOk, string label)
    {
        var args = new object?[] { name, "" };
        var ok = (bool)Invoke(snap, "IsSafeObjectName", NonPubStatic, args)!;
        Check(ok == expectOk, label);
    }
}
