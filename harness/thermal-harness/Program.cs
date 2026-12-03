// Thermal harness — loads the REAL built C3DBridge.dll and
// exercises its pure logic by reflection. Never touches a
// printer: every check here runs on Linux. The
// Find4x6PaperSize end-to-end group is skipped (same as
// 2146): PrinterSettings.PaperSizes is backed by the
// Windows printing subsystem and cannot be constructed on
// Linux — both halves of its logic ARE tested directly
// (tolerance via IsWithinPercent, name via
// NormalizePaperName), and the resolution logic is tested
// with synthetic printer lists.
//
// Usage: dotnet run -- <path to C3DBridge.dll>
using System.Reflection;
using System.Text.Json;

var dllPath = args.Length > 0 ? args[0] : throw new ArgumentException("usage: ThermalHarness <C3DBridge.dll>");
var asm = Assembly.LoadFrom(Path.GetFullPath(dllPath));
var passes = 0;
var failures = 0;
void Check(bool cond, string name)
{
    if (cond) { passes++; Console.WriteLine($"PASS {name}"); }
    else { failures++; Console.WriteLine($"FAIL {name}"); }
}
Type MustType(string name) => asm.GetType("C3DBridge." + name) ?? throw new Exception("type not found: " + name);
MethodInfo MustMethod(Type t, string name, BindingFlags flags) =>
    t.GetMethod(name, flags) ?? throw new Exception($"method not found: {t.Name}.{name}");
object? Invoke(Type t, string name, BindingFlags flags, params object?[] a) =>
    MustMethod(t, name, flags).Invoke(null, a);

// --- 1. Version (public const => a field, not a property) ---
var program = MustType("Program");
var version = (string)program.GetField("Version", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
Check(version == "2026.1203.1790-install-slicers", $"Version is {version}");

// --- 2. SortableVersion / IsNewer (private) ---
var sortable = MustMethod(program, "SortableVersion", BindingFlags.NonPublic | BindingFlags.Static);
var isNewer = MustMethod(program, "IsNewer", BindingFlags.NonPublic | BindingFlags.Static);
string Sort(string v) => (string)sortable.Invoke(null, new object[] { v })!;
bool Newer(string cur, string run) => (bool)isNewer.Invoke(null, new object[] { cur, run })!;
Check(Sort("2026.1115.2147-printer-detection") == "2026.1115.2147", "SortableVersion strips the -word suffix");
Check(Newer("2026.1115.2147-printer-detection", "2026.1115.2146-100x150-size"), "IsNewer: 2147 > 2146");
Check(!Newer("2026.1115.2146-100x150-size", "2026.1115.2147-printer-detection"), "IsNewer: 2146 is not newer than 2147");
Check(!Newer("2026.1115.2147-printer-detection", "2026.1115.2147-printer-detection"), "IsNewer: same version is not newer");

// --- 3. BridgeConfig default thermal printer name ---
var bridgeConfig = MustType("BridgeConfig");
var cfg = Activator.CreateInstance(bridgeConfig)!;
var thermalName = (string)bridgeConfig.GetProperty("ThermalPrinterName")!.GetValue(cfg)!;
Check(thermalName == "Y43BT Label", "BridgeConfig.ThermalPrinterName defaults to Y43BT Label");

// --- 4. ThermalPaper helpers (internal static) ---
var thermalPaper = MustType("ThermalPaper");
bool Within(int v, int t, int p) => (bool)Invoke(thermalPaper, "IsWithinPercent", BindingFlags.Public | BindingFlags.Static, v, t, p)!;
string Norm(string? n) => (string)Invoke(thermalPaper, "NormalizePaperName", BindingFlags.Public | BindingFlags.Static, n)!;
Check(Within(394, 400, 2) && Within(591, 600, 2), "IsWithinPercent: 394/591 within 2% of 400/600");
Check(Within(392, 400, 2) && Within(408, 400, 2) && Within(588, 600, 2) && Within(612, 600, 2), "IsWithinPercent: boundary 392/408 and 588/612 pass");
Check(!Within(391, 400, 2) && !Within(409, 400, 2) && !Within(587, 600, 2) && !Within(613, 600, 2), "IsWithinPercent: 391/409 and 587/613 fail");
Check(!Within(100, 400, 2), "IsWithinPercent: wrong size fails");
Check(Norm("100mm x 150mm") == "100x150", "NormalizePaperName: 100mm x 150mm -> 100x150");
Check(Norm("100MM X 150MM") == "100x150", "NormalizePaperName: uppercase 100MM X 150MM -> 100x150");
Check(Norm("4 x 6") == "4x6", "NormalizePaperName: 4 x 6 -> 4x6");
Check(Norm("A4") == "a4", "NormalizePaperName: A4 -> a4 (no false match)");
Check(Norm(null) == "", "NormalizePaperName: null -> empty");

// --- 5. PNG validation (public static on ThermalPrintPoller) ---
var poller = MustType("ThermalPrintPoller");
byte[] MakePng(int w, int h)
{
    var b = new byte[33];
    b[0] = 0x89; b[1] = 0x50; b[2] = 0x4E; b[3] = 0x47; b[4] = 0x0D; b[5] = 0x0A; b[6] = 0x1A; b[7] = 0x0A;
    b[8] = 0; b[9] = 0; b[10] = 0; b[11] = 13;
    b[12] = (byte)'I'; b[13] = (byte)'H'; b[14] = (byte)'D'; b[15] = (byte)'R';
    b[16] = (byte)(w >> 24); b[17] = (byte)(w >> 16); b[18] = (byte)(w >> 8); b[19] = (byte)w;
    b[20] = (byte)(h >> 24); b[21] = (byte)(h >> 16); b[22] = (byte)(h >> 8); b[23] = (byte)h;
    b[24] = 8; b[25] = 2; b[26] = 0; b[27] = 0; b[28] = 0;
    return b;
}
string? Validate(byte[] bytes) => (string?)Invoke(poller, "ValidatePngDocument", BindingFlags.Public | BindingFlags.Static, (object)bytes);
Check(Validate(MakePng(812, 1218)) is null, "PNG 812x1218 accepted");
Check(Validate(MakePng(1200, 1800)) is null, "PNG 1200x1800 accepted");
Check(Validate(MakePng(800, 600)) is not null, "PNG 800x600 refused");
Check(Validate(MakePng(1218, 812)) is not null, "PNG landscape 1218x812 refused");
Check(Validate(MakePng(1, 1)) is not null, "PNG 1x1 refused");
Check(Validate(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21, 22, 23, 24, 25, 26, 27, 28, 29, 30, 31, 32, 33 }) is not null, "Non-PNG refused");
Check(Validate(new byte[10]) is not null, "Truncated PNG refused");
Check(Validate(Array.Empty<byte>()) is not null, "Empty document refused");
var noIhdr = MakePng(812, 1218); noIhdr[12] = (byte)'X';
Check(Validate(noIhdr) is not null, "PNG without IHDR first refused");

// --- 6. MachineConfig reads thermal_printer_name ---
var machineConfig = MustType("MachineConfig");
Check(machineConfig.GetProperty("ThermalPrinterName") is not null, "MachineConfig has ThermalPrinterName");
var jsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
var mcJson = JsonSerializer.Deserialize("{\"machine_id\":\"3d1pc\",\"thermal_printer_name\":\"Y43BT Label\",\"machine_config_version\":7}", machineConfig, jsonOpts)!;
Check((string)machineConfig.GetProperty("ThermalPrinterName")!.GetValue(mcJson)! == "Y43BT Label", "MachineConfig deserializes thermal_printer_name");
var mcEmpty = JsonSerializer.Deserialize("{\"machine_id\":\"3d1pc\",\"machine_config_version\":7}", machineConfig, jsonOpts)!;
Check((string)machineConfig.GetProperty("ThermalPrinterName")!.GetValue(mcEmpty)! == "", "MachineConfig thermal_printer_name defaults to empty");

// --- 7. ResolveThermalPrinterName with synthetic lists ---
var machineInfo = MustType("MachineInfo");
// LocalPrinter / LocalPaperSize are nested in MachineInfo.
var localPrinter = asm.GetType("C3DBridge.MachineInfo+LocalPrinter") ?? throw new Exception("type not found: MachineInfo+LocalPrinter");
var localPaperSize = asm.GetType("C3DBridge.MachineInfo+LocalPaperSize") ?? throw new Exception("type not found: MachineInfo+LocalPaperSize");
System.Collections.IList MakeSizeList(params (string Name, int W, int H)[] sizes)
{
    var listType = typeof(List<>).MakeGenericType(localPaperSize);
    var list = (System.Collections.IList)Activator.CreateInstance(listType)!;
    foreach (var s in sizes)
        list.Add(Activator.CreateInstance(localPaperSize, s.Name, s.W, s.H));
    return list;
}
object MakePrinter(string name, bool isDefault, bool offers, params (string, int, int)[] sizes)
    => Activator.CreateInstance(localPrinter, name, isDefault, offers, MakeSizeList(sizes))!;
System.Collections.IList MakePrinterList(params object[] printers)
{
    var listType = typeof(List<>).MakeGenericType(localPrinter);
    var list = (System.Collections.IList)Activator.CreateInstance(listType)!;
    foreach (var p in printers) list.Add(p);
    return list;
}
object NewCfg(string thermalName)
{
    var c = Activator.CreateInstance(bridgeConfig)!;
    bridgeConfig.GetProperty("ThermalPrinterName")!.SetValue(c, thermalName);
    return c;
}
(string? Name, string? Problem, bool AutoPicked) Resolve(object config, object? printers)
{
    var m = MustMethod(machineInfo, "ResolveThermalPrinterName", BindingFlags.Public | BindingFlags.Static);
    var tuple = m.Invoke(null, new object?[] { config, printers })!;
    var t = tuple.GetType();
    return ((string?)t.GetField("Item1")!.GetValue(tuple),
            (string?)t.GetField("Item2")!.GetValue(tuple),
            (bool)t.GetField("Item3")!.GetValue(tuple)!);
}
var y43 = MakePrinter("Y43BT Label", true, true, ("100mm x 150mm", 394, 591));
var pos80 = MakePrinter("POS-80", false, false, ("80mm", 315, 0));
var other4x6 = MakePrinter("Brother QL-1110NWB", false, true, ("4 x 6", 400, 600));

var r = Resolve(NewCfg("Y43BT Label"), MakePrinterList(y43, other4x6));
Check(r.Name == "Y43BT Label" && r.Problem is null && !r.AutoPicked, "Resolve: explicit selection wins over a second 4x6 printer");
r = Resolve(NewCfg("  "), MakePrinterList(y43, pos80));
Check(r.Name == "Y43BT Label" && r.Problem is null && r.AutoPicked, "Resolve: blank selection + exactly one 4x6 printer auto-picks it");
r = Resolve(NewCfg(""), MakePrinterList(y43, other4x6));
Check(r.Name is null && r.Problem is not null && r.Problem.Contains("More than one 4x6 printer"), "Resolve: two 4x6 printers + no selection fails honestly");
r = Resolve(NewCfg(""), MakePrinterList(pos80));
Check(r.Name is null && r.Problem is not null && r.Problem.Contains("No printer on this PC offers a 4x6"), "Resolve: no 4x6 printer + no selection fails honestly");
r = Resolve(NewCfg(""), MakePrinterList());
Check(r.Name == "Y43BT Label" && r.Problem is null && !r.AutoPicked, "Resolve: empty enumeration falls back to the Y43BT Label default");
r = Resolve(NewCfg("Custom Queue"), MakePrinterList());
Check(r.Name == "Custom Queue" && r.Problem is null, "Resolve: explicit selection wins even when enumeration is empty");

// --- 8. BuildSliceMachineBlock shape (Linux: enumeration is empty) ---
// 2026.1203.1790-multi-tray: BuildSliceMachineBlock now takes a
// 5th parameter (scriptsVersion); pass 0 (no scripts).
var block = Invoke(machineInfo, "BuildSliceMachineBlock", BindingFlags.Public | BindingFlags.Static, "3d1pc", "3d1PC", NewCfg(""), "idle", 0);
Check(block is not null, "BuildSliceMachineBlock returns a block");
var blockType = block!.GetType();
Check(blockType.GetProperty("local_printers") is not null, "slice_machine block has local_printers");
Check(blockType.GetProperty("thermal_printer_name") is not null, "slice_machine block has thermal_printer_name");
Check((string)blockType.GetProperty("thermal_printer_name")!.GetValue(block)! == "Y43BT Label", "slice_machine thermal_printer_name is the default on Linux (empty enumeration)");
var printersValue = blockType.GetProperty("local_printers")!.GetValue(block);
Check(printersValue is System.Collections.ICollection c && c.Count == 0, "slice_machine local_printers is an empty list on Linux");
var blockJson = JsonSerializer.Serialize(block);
Check(blockJson.Contains("\"local_printers\":[]"), "slice_machine JSON carries local_printers as an array");
Check(blockJson.Contains("\"thermal_printer_name\":\"Y43BT Label\""), "slice_machine JSON carries the effective thermal_printer_name");
Check(blockJson.Contains("\"slicer_config\":"), "slice_machine JSON still carries slicer_config");
var blockSel = Invoke(machineInfo, "BuildSliceMachineBlock", BindingFlags.Public | BindingFlags.Static, "3d1pc", "3d1PC", NewCfg("Y43BT Label"), "idle", 0);
Check((string)blockSel!.GetType().GetProperty("thermal_printer_name")!.GetValue(blockSel)! == "Y43BT Label", "slice_machine thermal_printer_name follows an explicit selection");

// --- 9. LocalPrinters() on Linux returns empty, fast ---
var sw = System.Diagnostics.Stopwatch.StartNew();
var local = Invoke(machineInfo, "LocalPrinters", BindingFlags.Public | BindingFlags.Static);
sw.Stop();
Check(local is System.Collections.ICollection lc && lc.Count == 0, "LocalPrinters() is empty on Linux");
Check(sw.Elapsed < TimeSpan.FromSeconds(5), $"LocalPrinters() returns fast on Linux ({sw.ElapsedMilliseconds} ms)");

Console.WriteLine($"\n{passes} passed, {failures} failed.");
return failures == 0 ? 0 : 1;
