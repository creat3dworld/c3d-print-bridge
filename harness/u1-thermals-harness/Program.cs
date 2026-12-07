// u1-thermals-harness — unit tests for the C3D bridge U1
// thermals fix (2026.1206.2158-failure-detector-early-print,
// Marlena Dec 6, 2026).
//
// RUN (from the bridge-machine-update dir):
//   ~/.dotnet/dotnet build -c Release src/C3DBridge/C3DBridge.csproj
//   ~/.dotnet/dotnet run -c Release --project harness/u1-thermals-harness/u1-thermals-harness.csproj
// Exit code 0 = all pass. No printer, no dashboard, no network:
// every test runs on fixture JSON. IsWantedThermalObject and
// ParseThermalStatus are internal static, reached by
// reflection like the u1-rfid harness.
//
// THE BUG (Dec 6, 21:56): the dashboard Temperature table
// showed "Extruder_offset_calibration | Actual: Unknown" on
// the U1. Cause: QueryThermalsAsync discovered objects with
// StartsWith("extruder"), which catches Klipper's
// extruder_offset_calibration — a calibration object with no
// temperature field — and every queried object became a
// ThermalReading, even with null actual/target. The fix has
// two layers: discovery matches exact heater names
// (extruder, extruder + digits only), and the parse drops
// any object with no temperature number. Both layers are
// pinned here.

using System.Reflection;
using System.Text.Json;
using C3DBridge;
using C3DBridge.Printers;

internal static class U1ThermalsHarness
{
    private static int _pass;
    private static int _fail;
    private static readonly List<string> Failures = new();

    private static void Check(string name, bool cond, string detail = "")
    {
        if (cond)
        {
            _pass++;
            Console.WriteLine($"  PASS {name}");
        }
        else
        {
            _fail++;
            Failures.Add(name);
            Console.WriteLine($"  FAIL {name} {detail}");
        }
    }

    private static bool IsWanted(string name)
    {
        var method = typeof(SnapmakerAdapter).GetMethod("IsWantedThermalObject",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        return (bool)method.Invoke(null, new object?[] { name })!;
    }

    private static List<ThermalReading> Parse(string statusJson)
    {
        var method = typeof(SnapmakerAdapter).GetMethod("ParseThermalStatus",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        using var doc = JsonDocument.Parse(statusJson);
        return (List<ThermalReading>)method.Invoke(null, new object?[] { doc.RootElement })!;
    }

    // A U1 objects/query `status` reply, modelled on the live
    // one: four real heaters, the bed, two cavity sensors —
    // plus the calibration object that used to leak through.
    private const string U1Status = """
        {
          "extruder": {"temperature": 215.4, "target": 220.0},
          "extruder1": {"temperature": 24.1, "target": 0.0},
          "extruder2": {"temperature": 23.8, "target": 0.0},
          "extruder3": {"temperature": 24.0, "target": 0.0},
          "extruder_offset_calibration": {"offset": 0.12},
          "heater_bed": {"temperature": 60.2, "target": 60.0},
          "temperature_sensor chamber": {"temperature": 29.5},
          "temperature_sensor Cavity": {"temperature": 29.5}
        }
        """;

    private static int Main()
    {
        Console.WriteLine("## Version");
        Check("V1 version is 2026.1206.2214-failure-detector-early-adhesion",
            Program.Version == "2026.1206.2214-failure-detector-early-adhesion", Program.Version);

        Console.WriteLine("\n## Discovery (IsWantedThermalObject)");
        Check("D1 extruder is wanted", IsWanted("extruder"));
        Check("D2 extruder1-3 are wanted",
            IsWanted("extruder1") && IsWanted("extruder2") && IsWanted("extruder3"));
        Check("D3 extruder_offset_calibration is NOT wanted (the bug)",
            !IsWanted("extruder_offset_calibration"));
        Check("D4 extruder_stepper is NOT wanted",
            !IsWanted("extruder_stepper"));
        Check("D5 heater_bed is wanted", IsWanted("heater_bed"));
        Check("D6 temperature_sensor names are wanted",
            IsWanted("temperature_sensor chamber") && IsWanted("temperature_sensor Cavity"));
        Check("D7 heater_generic is NOT wanted (out of scope, never queried)",
            !IsWanted("heater_generic chamber"));
        Check("D8 empty name is NOT wanted", !IsWanted(""));

        Console.WriteLine("\n## Parse (ParseThermalStatus)");
        var readings = Parse(U1Status);
        Check("P1 calibration object is absent — no Extruder_offset_calibration reading",
            readings.All(r => r.Name != "Extruder_offset_calibration"),
            string.Join(",", readings.Select(r => r.Name)));
        Check("P2 exactly the 7 temperature-bearing objects are present",
            readings.Count == 7, $"count={readings.Count}");
        Check("P3 every reading has an actual temperature (nothing renders Unknown)",
            readings.All(r => r.Actual is not null));
        var extruder = readings.FirstOrDefault(r => r.Name == "Extruder");
        Check("P4 extruder reads 215.4 actual / 220.0 target",
            extruder is not null && extruder.Actual == 215.4 && extruder.Target == 220.0,
            extruder is null ? "missing" : $"{extruder.Actual}/{extruder.Target}");
        var bed = readings.FirstOrDefault(r => r.Name == "Heater Bed");
        Check("P5 heater_bed displays as Heater Bed, 60.2 / 60.0",
            bed is not null && bed.Actual == 60.2 && bed.Target == 60.0,
            bed is null ? "missing" : $"{bed.Actual}/{bed.Target}");
        var chamber = readings.FirstOrDefault(r => r.Name == "chamber");
        Check("P6 temperature_sensor chamber keeps its sensor name, target null (sensors have none)",
            chamber is not null && chamber.Actual == 29.5 && chamber.Target is null,
            chamber is null ? "missing" : $"{chamber.Actual}/{chamber.Target}");

        // A status reply carrying ONLY the calibration object
        // must yield an empty list — the "Unknown" row can
        // never be produced, even if discovery ever admits it.
        var onlyCalibration = Parse("""{"extruder_offset_calibration": {"offset": 0.12}}""");
        Check("P7 calibration-only status yields zero readings",
            onlyCalibration.Count == 0, $"count={onlyCalibration.Count}");

        // A heater that reports a target but no temperature is
        // broken data, not a reading — also dropped.
        var noTemp = Parse("""{"extruder": {"target": 220.0}}""");
        Check("P8 temperature-less heater is dropped, not rendered Unknown",
            noTemp.Count == 0, $"count={noTemp.Count}");

        Console.WriteLine($"\n{_pass} passed, {_fail} failed.");
        if (_fail > 0)
        {
            Console.WriteLine("Failures: " + string.Join(", ", Failures));
            return 1;
        }
        return 0;
    }
}
