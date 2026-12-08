// C3D Print Bridge — calibration state persistence
// (2026.1207-calibration-controls).
//
// The last calibration outcome per printer (UTC epoch of
// the last successful run, and the plain reason of the
// last failed run) is persisted to a small JSON file
// beside bridge-config.json, so a bridge restart no
// longer resets last_calibration_unix to null and a
// failure reason is not lost. The dashboard is the
// store of record for the 14-day auto-calibration
// trigger — it keeps its own copy from the status
// pushes — but the bridge's own report must survive a
// restart too, or a restarted bridge would tell the
// dashboard "never calibrated" for a printer it
// calibrated an hour ago.
//
// Only the OUTCOME is persisted (last success time,
// last failure reason). An in-flight run is NOT
// persisted: after a restart the bridge cannot know
// whether the printer's run survived, so calibrating
// restores as false and the run is simply unobserved
// from then on — the dashboard keeps its maintenance
// note because last_calibration_unix is not fresh,
// and the operator re-queues if needed. A restart
// mid-calibration is an edge case, logged plainly
// here rather than papered over with a guessed state.
//
// Load is tolerant: a missing file, a corrupt file, an
// unknown version, or a record with no usable data all
// read as empty — never throws, never invents an
// outcome. Save is best-effort: a failure is logged,
// never fatal, and the in-memory outcome is
// unaffected. The FarmPoller owns the wiring (restore
// on poll, persist on change); this class only
// reads/writes the file. Path is a parameter so the
// harness can point it at a temp dir — the production
// path is Config.AppDir.

using System.Text.Json;

namespace C3DBridge;

/// <summary>One persisted calibration outcome: the UTC
/// epoch seconds of the last successful calibration
/// run (null when never), and the plain reason of the
/// last failed run ("" when none / when the last run
/// succeeded).</summary>
public sealed record CalibrationStateRecord(long? LastCalibrationUnix, string CalibrationError);

public static class CalibrationStateStore
{
    public const string FileName = "calibration-state.json";

    public const int CurrentVersion = 1;

    /// <summary>Production path: beside bridge-config.json.
    /// </summary>
    public static string DefaultPath => Path.Combine(Config.AppDir, FileName);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    private sealed record StoreFile(
        [property: System.Text.Json.Serialization.JsonPropertyName("version")] int Version,
        [property: System.Text.Json.Serialization.JsonPropertyName("printers")] Dictionary<string, CalibrationStateRecord>? Printers);

    /// <summary>Read the persisted outcomes. Missing file,
    /// corrupt JSON, wrong version, or a record with no
    /// usable data all read as "no record" for that
    /// printer — never throws, never invents an outcome.
    /// A record survives only when it carries a real
    /// success time (> 0) or a non-empty failure reason;
    /// anything else is dropped on read.</summary>
    public static Dictionary<string, CalibrationStateRecord> Load(string? path = null)
    {
        var file = path ?? DefaultPath;
        try
        {
            if (!File.Exists(file)) return new Dictionary<string, CalibrationStateRecord>(StringComparer.OrdinalIgnoreCase);
            var text = File.ReadAllText(file);
            var parsed = JsonSerializer.Deserialize<StoreFile>(text, JsonOptions);
            if (parsed is null || parsed.Version != CurrentVersion || parsed.Printers is null)
                return new Dictionary<string, CalibrationStateRecord>(StringComparer.OrdinalIgnoreCase);
            var out_ = new Dictionary<string, CalibrationStateRecord>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, rec) in parsed.Printers)
            {
                if (string.IsNullOrWhiteSpace(name)) continue;
                var unix = rec.LastCalibrationUnix is > 0 ? rec.LastCalibrationUnix : null;
                var error = (rec.CalibrationError ?? "").Trim();
                if (unix is null && error.Length == 0) continue;
                out_[name.Trim()] = new CalibrationStateRecord(unix, error);
            }
            return out_;
        }
        catch (Exception ex)
        {
            Program.Log($"[farm] Calibration state file '{file}' could not be read ({ex.Message}); starting with no persisted outcomes.");
            return new Dictionary<string, CalibrationStateRecord>(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>Write the outcomes. Only records with a
    /// real success time or a non-empty failure reason
    /// are written; anything else in the input is
    /// dropped. An empty input writes an empty printers
    /// object (the file stays valid, never deleted
    /// mid-run). Best-effort: a failure is logged,
    /// never thrown.</summary>
    public static void Save(IReadOnlyDictionary<string, CalibrationStateRecord> outcomes, string? path = null)
    {
        var file = path ?? DefaultPath;
        try
        {
            var printers = new Dictionary<string, CalibrationStateRecord>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, rec) in outcomes)
            {
                if (string.IsNullOrWhiteSpace(name)) continue;
                var unix = rec.LastCalibrationUnix is > 0 ? rec.LastCalibrationUnix : null;
                var error = (rec.CalibrationError ?? "").Trim();
                if (unix is null && error.Length == 0) continue;
                printers[name.Trim()] = new CalibrationStateRecord(unix, error);
            }
            var dir = Path.GetDirectoryName(file);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            var text = JsonSerializer.Serialize(new StoreFile(CurrentVersion, printers), JsonOptions);
            // Write-then-move so a crash mid-write never leaves
            // a half-written state file behind.
            var tmp = file + ".tmp";
            File.WriteAllText(tmp, text);
            File.Move(tmp, file, overwrite: true);
        }
        catch (Exception ex)
        {
            Program.Log($"[farm] Calibration state file '{file}' could not be saved ({ex.Message}); the in-memory outcome is unaffected.");
        }
    }
}
