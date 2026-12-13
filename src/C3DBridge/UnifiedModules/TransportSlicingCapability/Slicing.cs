// Modified by Muse Jr — 2026-12-12 — internal staged preview, simulated only.
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace TscPreview;

public sealed record SliceKey(string Slicer, string Version, string Arch, string Printer, string Material);
public sealed record GoldenExpectation(int MinExtrusionMoves, double MinFilamentGrams, double MaxFilamentGrams, int MinMinutes, int MaxMinutes);
public sealed record SliceInspection(int ExtrusionMoves, double FilamentGrams, int Minutes, bool HasThumbnail, int Quantity, bool SupportOn, string[] Toolheads);

// #25/#36 Golden validation + fixture library; #26 empty plate; #31 thumbnail/quantity/support.
public static class GcodeInspect
{
    public static SliceInspection Inspect(string gcode)
    {
        var moves = Regex.Matches(gcode, @"^G1 .*E[0-9]", RegexOptions.Multiline).Count;
        double grams = MatchDouble(gcode, @"filament used \[g\] = ([0-9.]+)");
        int minutes = (int)MatchDouble(gcode, @"estimated printing time.*?= (?:(\d+)h )?(\d+)m", 2) + (int)MatchDouble(gcode, @"estimated printing time.*?= (\d+)h", 1) * 60;
        bool thumb = gcode.Contains("thumbnail begin", StringComparison.OrdinalIgnoreCase);
        int qty = (int)MatchDouble(gcode, @"; quantity = (\d+)", 1);
        bool support = Regex.IsMatch(gcode, @"support.*=.*(true|1|yes)", RegexOptions.IgnoreCase);
        var tools = Regex.Matches(gcode, @"; toolhead = (\S+)").Select(m => m.Groups[1].Value).Distinct().ToArray();
        return new(moves, grams, minutes, thumb, qty == 0 ? 1 : qty, support, tools);
    }
    private static double MatchDouble(string s, string pattern, int group = 1)
    {
        var m = Regex.Match(s, pattern, RegexOptions.IgnoreCase);
        return m.Success && double.TryParse(m.Groups[group].Value, out var v) ? v : 0;
    }
    public static (bool Ok, string Error) ValidateGolden(SliceInspection i, GoldenExpectation g, int expectedQuantity = 1, bool requireSupport = true, bool requireThumbnail = true)
    {
        if (i.ExtrusionMoves == 0) return (false, "slice_empty_plate");
        if (i.ExtrusionMoves < g.MinExtrusionMoves) return (false, "slice_too_few_moves");
        if (i.FilamentGrams < g.MinFilamentGrams || i.FilamentGrams > g.MaxFilamentGrams) return (false, "slice_filament_out_of_golden_range");
        if (i.Minutes < g.MinMinutes || i.Minutes > g.MaxMinutes) return (false, "slice_time_out_of_golden_range");
        if (requireThumbnail && !i.HasThumbnail) return (false, "slice_thumbnail_missing");
        if (i.Quantity != expectedQuantity) return (false, "slice_quantity_mismatch");
        if (requireSupport && !i.SupportOn) return (false, "slice_support_off");
        return (true, "");
    }
}

public sealed class GoldenMatrix
{
    private readonly Dictionary<SliceKey, GoldenExpectation> _golden = new();
    public void Register(SliceKey k, GoldenExpectation g) => _golden[k] = g;
    public bool Has(SliceKey k) => _golden.ContainsKey(k);
    public (bool Ok, string Error) Check(SliceKey k, SliceInspection i) =>
        _golden.TryGetValue(k, out var g) ? GcodeInspect.ValidateGolden(i, g) : (false, "slice_no_golden_for_combo");
}

// #27 Exact slicer version reporting, update triggers revalidation.
public sealed class SlicerVersionTracker
{
    private readonly Dictionary<string, string> _versions = new();
    public string Report(string slicer, string version)
    {
        if (_versions.TryGetValue(slicer, out var old))
        {
            _versions[slicer] = version;
            return old == version ? "same" : "revalidate_golden";
        }
        _versions[slicer] = version; return "recorded";
    }
}

// #28 Mac slicer CLI proof plan both archs (real proof blocked: needs Breandan Mac + slicer approvals).
public static class MacSlicerProofPlan
{
    public static string[] RequiredCombos() => new[] { "Bambu Studio", "OrcaSlicer", "Snapmaker Orca" }
        .SelectMany(s => new[] { "arm64", "x86_64" }.Select(a => $"{s}:{a}")).ToArray();
    public static (bool Pass, string Reason) Evaluate(IReadOnlyDictionary<string, bool> results)
    {
        var missing = RequiredCombos().Where(c => !results.TryGetValue(c, out var ok) || !ok).ToArray();
        return missing.Length == 0 ? (true, "simulated complete; real Mac proof still required")
                                   : (false, "missing: " + string.Join(",", missing));
    }
}

// #29 Linux slicer resolver proof (simulated filesystem/PATH/AppImage).
public static class LinuxSlicerResolver
{
    public static string? Resolve(string slicer, IReadOnlyList<string> pathDirs, IReadOnlySet<string> existingFiles)
    {
        var names = slicer switch
        {
            "Bambu Studio" => new[] { "bambu-studio", "BambuStudio.AppImage" },
            "OrcaSlicer" => new[] { "orca-slicer", "OrcaSlicer.AppImage" },
            "Snapmaker Orca" => new[] { "snapmaker-orca", "SnapmakerOrca.AppImage" },
            _ => Array.Empty<string>()
        };
        foreach (var dir in pathDirs.Concat(new[] { "/opt", "/usr/local/bin" }))
            foreach (var n in names)
            {
                var p = $"{dir}/{n}";
                if (existingFiles.Contains(p)) return p;
            }
        return null;
    }
}

// #30 Slice fail-fast preflight model/plate/material/toolheads incl U1.
public sealed record SlicePreflight(string ModelExt, double PlateX, double PlateY, string Material, int ToolheadsNeeded, int ToolheadsAvailable, string Printer);
public static class SlicePreflightCheck
{
    public static (bool Ok, string Error) Check(SlicePreflight p)
    {
        if (p.ModelExt is not (".3mf" or ".stl")) return (false, "slice_model_format_unsupported");
        if (p.PlateX <= 0 || p.PlateY <= 0 || p.PlateX > 350 || p.PlateY > 350) return (false, "slice_plate_out_of_bounds");
        if (string.IsNullOrWhiteSpace(p.Material)) return (false, "slice_material_missing");
        if (p.ToolheadsNeeded > p.ToolheadsAvailable) return (false, "slice_toolheads_unavailable");
        if (p.Printer == "U1" && p.ToolheadsAvailable < 1) return (false, "u1_toolheads_unknown");
        return (true, "");
    }
}

// #32 Slice time/filament accuracy feedback loop (EMA learning).
public sealed class EstimateLearner
{
    public double TimeFactor { get; private set; } = 1.0;
    public double FilamentFactor { get; private set; } = 1.0;
    public void Observe(double estMinutes, double actualMinutes, double estGrams, double actualGrams)
    {
        if (estMinutes > 0) TimeFactor = 0.8 * TimeFactor + 0.2 * (actualMinutes / estMinutes);
        if (estGrams > 0) FilamentFactor = 0.8 * FilamentFactor + 0.2 * (actualGrams / estGrams);
    }
    public (double Minutes, double Grams) Adjust(double estMinutes, double estGrams) =>
        (estMinutes * TimeFactor, estGrams * FilamentFactor);
}

// #33 Preset/profile guard import + drift detection.
public static class ProfileGuard
{
    public static string Hash(string profileText) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(profileText)))).ToLowerInvariant();
    private static string Normalize(string s) => string.Join("\n",
        s.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith("#")).OrderBy(l => l));
    public static bool Drifted(string approvedHash, string currentText) => Hash(currentText) != approvedHash;
}

// #34 Slice cache hash-addressed, compatible-slice reuse.
public sealed class SliceCache
{
    private readonly Dictionary<string, SliceKey> _byHash = new();
    public static string Key(string modelHash, SliceKey k) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{modelHash}|{k.Slicer}|{k.Version}|{k.Arch}|{k.Printer}|{k.Material}"))).ToLowerInvariant();
    public void Store(string modelHash, SliceKey k) => _byHash[Key(modelHash, k)] = k;
    public bool TryReuse(string modelHash, SliceKey k) => _byHash.ContainsKey(Key(modelHash, k));
}

// #35 Slicer hang budget + kill-tree + named error (simulated process policy).
public sealed record HangDecision(bool Kill, string Error);
public static class SlicerHangPolicy
{
    public static HangDecision Evaluate(TimeSpan elapsed, TimeSpan budget, bool outputGrowing) =>
        elapsed > budget && !outputGrowing ? new(true, "slice_hang_budget_exceeded") : new(false, "");
    public static string[] KillTreePlan(int rootPid) => new[] { $"kill-tree:{rootPid}", "capture-tail-log", "mark-slice-failed" };
}

// #36 Golden fixture library CI manifest.
public sealed record FixtureEntry(string Name, string Sha256, string Expect);
public static class FixtureLibrary
{
    public static FixtureEntry Make(string name, string content, string expect) =>
        new(name, TransferVerify.Hash(Encoding.UTF8.GetBytes(content)), expect);
    public static bool Verify(FixtureEntry e, string content) => e.Sha256 == TransferVerify.Hash(Encoding.UTF8.GetBytes(content));
}
