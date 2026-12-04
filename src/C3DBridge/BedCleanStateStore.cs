// C3D Print Bridge — bed-clean state persistence
// (2026.1203.1793-bedstate-ip).
//
// The outstanding bed-clean hold (awaiting_confirm + the finish
// time it is measured from) is persisted to a small JSON file
// beside bridge-config.json, so a bridge restart no longer
// resets it to "unknown" and a pre-restart finish can never be
// auto-released again. The Dec 3 shape: the X2D finished
// CW-ECHO-SPOT-MOUNT on Dec 1, the bridge restarted several
// times on Dec 3 (1787/1789/1790/1791 deploys + the WiFi
// outage), and each restart wiped the in-memory hold — the
// re-check never engaged for it again, so the dashboard's
// "Awaiting bed clear" flag stuck for two days.
//
// Only awaiting_confirm is persisted, and only with a real
// finish time. A "confirmed" bed needs no record: the
// dashboard already holds the pass from the confirmed push,
// and the next finish re-marks awaiting_confirm. "unknown" is
// the absence of a record. The file is the bridge's own
// observation — the persisted time IS the finish time the
// bridge itself saw (MarkPrintFinished), never invented, never
// guessed from the dashboard (farm/jobs never serves done jobs
// or a finished time).
//
// Load is tolerant: a missing file, a corrupt file, an unknown
// version, or a record with no usable time all read as empty —
// never throws, never invents a state. Save is best-effort: a
// failure is logged, never fatal, and the in-memory hold is
// unaffected. The FarmPoller owns the wiring (restore on
// poll, persist on change); this class only reads/writes the
// file. Path is a parameter so the harness can point it at a
// temp dir — the production path is Config.AppDir.

using System.Text.Json;

namespace C3DBridge;

/// <summary>One persisted bed-clean hold: the printer name is
/// the dictionary key. Only "awaiting_confirm" is ever stored,
/// with the Unix seconds of the finish it is measured from.
/// </summary>
public sealed record BedCleanHoldRecord(string State, long AwaitingSinceUnix);

public static class BedCleanStateStore
{
    public const string FileName = "bed-clean-state.json";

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
        [property: System.Text.Json.Serialization.JsonPropertyName("printers")] Dictionary<string, BedCleanHoldRecord>? Printers);

    /// <summary>Read the persisted holds. Missing file, corrupt
    /// JSON, wrong version, or a record with no usable finish
    /// time all read as "no record" for that printer — never
    /// throws, never invents a hold. Only "awaiting_confirm"
    /// with awaiting_since_unix &gt; 0 survives; anything else is
    /// dropped on read.</summary>
    public static Dictionary<string, BedCleanHoldRecord> Load(string? path = null)
    {
        var file = path ?? DefaultPath;
        try
        {
            if (!File.Exists(file)) return new Dictionary<string, BedCleanHoldRecord>(StringComparer.OrdinalIgnoreCase);
            var text = File.ReadAllText(file);
            var parsed = JsonSerializer.Deserialize<StoreFile>(text, JsonOptions);
            if (parsed is null || parsed.Version != CurrentVersion || parsed.Printers is null)
                return new Dictionary<string, BedCleanHoldRecord>(StringComparer.OrdinalIgnoreCase);
            var out_ = new Dictionary<string, BedCleanHoldRecord>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, rec) in parsed.Printers)
            {
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (!string.Equals((rec.State ?? "").Trim(), "awaiting_confirm", StringComparison.OrdinalIgnoreCase)) continue;
                if (rec.AwaitingSinceUnix <= 0) continue;
                out_[name.Trim()] = new BedCleanHoldRecord("awaiting_confirm", rec.AwaitingSinceUnix);
            }
            return out_;
        }
        catch (Exception ex)
        {
            Program.Log($"[farm] Bed-clean state file '{file}' could not be read ({ex.Message}); starting with no persisted holds.");
            return new Dictionary<string, BedCleanHoldRecord>(StringComparer.OrdinalIgnoreCase);
        }
    }

    /// <summary>Write the outstanding holds. Only
    /// "awaiting_confirm" entries with a real finish time are
    /// written; anything else in the input is dropped. An
    /// empty input writes an empty printers object (the file
    /// stays valid, never deleted mid-run). Best-effort: a
    /// failure is logged, never thrown.</summary>
    public static void Save(IReadOnlyDictionary<string, BedCleanHoldRecord> holds, string? path = null)
    {
        var file = path ?? DefaultPath;
        try
        {
            var printers = new Dictionary<string, BedCleanHoldRecord>(StringComparer.OrdinalIgnoreCase);
            foreach (var (name, rec) in holds)
            {
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (!string.Equals((rec.State ?? "").Trim(), "awaiting_confirm", StringComparison.OrdinalIgnoreCase)) continue;
                if (rec.AwaitingSinceUnix <= 0) continue;
                printers[name.Trim()] = new BedCleanHoldRecord("awaiting_confirm", rec.AwaitingSinceUnix);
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
            Program.Log($"[farm] Bed-clean state file '{file}' could not be saved ({ex.Message}); the in-memory hold is unaffected.");
        }
    }
}
