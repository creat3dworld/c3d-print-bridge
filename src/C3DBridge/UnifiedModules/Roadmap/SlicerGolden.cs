// Modified by Muse Jr — 2026-12-12 — internal preview only.
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace C3DBridge.RoadmapPreview;

public sealed record SlicerMatrixEntry(string Slicer, string Version, string Arch, string Printer, string Material, bool GoldenPassed, DateTimeOffset VerifiedUtc);
public sealed record PlateReport(bool Ok, string Code, int Objects, int Layers, double ExtrusionMm, string Message);
public sealed record GoldenExpectation(string Name, int MinObjects, int MinLayers, double MinExtrusionMm, double MaxExtrusionMm);

public static class SlicerGolden
{
    public static PlateReport InspectGcode(string text)
    {
        var objects = Regex.Matches(text, @"(?im)^;.*object").Count;
        var layers = Regex.Matches(text, @"(?im)^;LAYER[:_ ]").Count;
        double extrusion = 0; double lastE = 0; bool absoluteE = true;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("M82")) absoluteE = true;
            if (line.StartsWith("M83")) absoluteE = false;
            if (!Regex.IsMatch(line, @"^G[01]\b")) continue;
            var m = Regex.Match(line, @"\bE(-?[0-9]*\.?[0-9]+)");
            if (!m.Success) continue;
            var e = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            extrusion += absoluteE ? Math.Max(0, e - lastE) : Math.Max(0, e);
            if (absoluteE) lastE = e;
        }
        if (objects == 0 || layers == 0 || extrusion <= 0.01)
            return new(false, "slice_empty_plate", objects, layers, extrusion, "Empty plate blocked: no object/layer/extrusion proof.");
        return new(true, "slice_plate_verified", objects, layers, extrusion, "Plate has objects, layers, and extrusion.");
    }
    public static PlateReport Inspect3mf(string path)
    {
        using var zip = ZipFile.OpenRead(path);
        var gcode = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(".gcode", StringComparison.OrdinalIgnoreCase));
        if (gcode is null) return new(false, "slice_no_gcode_in_3mf", 0, 0, 0, "3MF has no sliced G-code plate.");
        using var reader = new StreamReader(gcode.Open());
        return InspectGcode(reader.ReadToEnd());
    }
    public static (bool Ok, string Code) CheckGolden(PlateReport report, GoldenExpectation expected)
    {
        if (!report.Ok) return (false, report.Code);
        if (report.Objects < expected.MinObjects) return (false, "golden_objects_below_expected");
        if (report.Layers < expected.MinLayers) return (false, "golden_layers_below_expected");
        if (report.ExtrusionMm < expected.MinExtrusionMm || report.ExtrusionMm > expected.MaxExtrusionMm)
            return (false, "golden_extrusion_out_of_range");
        return (true, "golden_passed");
    }
    public static string Sha256(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
}

public sealed class SlicerMatrixRecorder
{
    private readonly List<SlicerMatrixEntry> _entries = new();
    public void Record(SlicerMatrixEntry e) => _entries.Add(e);
    public bool IsProven(string slicer, string version, string arch, string printer, string material) =>
        _entries.Any(e => e.GoldenPassed && e.Slicer == slicer && e.Version == version && e.Arch == arch && e.Printer == printer && e.Material == material);
    public IReadOnlyList<SlicerMatrixEntry> Entries => _entries;
}
