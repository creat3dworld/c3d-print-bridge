// C3D Print Bridge — diagnostics bundle (2026.1207.1648,
// CONTRACT.md §F.22).
//
// Support is email-only, so triage needs a bundle the owner
// can attach to an email: one tray click zips the bridge log,
// the health file, the scrubbed config (NO key, NO secrets —
// see ConfigScrub), the last-known printer statuses, and the
// running version, into a dated zip on the Desktop. Never a
// modal dialog on a headless bridge: the tray click reports
// the saved path in the tray log + a balloon; a failure is
// logged the same way. Never throws.

using System.IO.Compression;
using System.Text.Json;

namespace C3DBridge;

public static class DiagnosticsBundle
{
    /// <summary>Build the bundle into outputDir (Desktop on
    /// the shop PC; the harness passes a temp dir). File:
    /// C3DBridge-diagnostics-&lt;yyyyMMdd-HHmmss&gt;.zip with
    /// bridge.log, bridge-health.json (when present),
    /// config-scrubbed.json, status.json, version.txt.
    /// Returns (ok, path, detail).</summary>
    public static (bool Ok, string Path, string Detail) Build(string appDir, BridgeConfig cfg,
        IReadOnlyList<PrinterStatus> lastStatuses, string version, string outputDir)
    {
        try
        {
            Directory.CreateDirectory(outputDir);
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var path = Path.Combine(outputDir, $"C3DBridge-diagnostics-{stamp}.zip");
            // Count entries ourselves: ZipArchive.Entries is
            // unreadable in Create mode (reading it throws
            // InvalidOperationException), which used to make
            // Build report failure for a zip that was written
            // correctly (harness 7.01b, Dec 7, 2026).
            var count = 0;
            using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
            var log = Path.Combine(appDir, "bridge.log");
            if (File.Exists(log))
            {
                // The log is copied REDACTED, never verbatim:
                // a secret ever written to the log must not
                // ship in a bundle that gets emailed (harness
                // probe 7.01d, Dec 7, 2026). Lines carrying a
                // secret marker are replaced whole — a partial
                // mask could still leave a key fragment.
                var logEntry = zip.CreateEntry("bridge.log");
                using (var w = new StreamWriter(logEntry.Open()))
                    foreach (var line in File.ReadLines(log))
                        w.WriteLine(RedactLogLine(line));
                count++;
            }
            var health = Path.Combine(appDir, "bridge-health.json");
            if (File.Exists(health)) { zip.CreateEntryFromFile(health, "bridge-health.json"); count++; }
            var configEntry = zip.CreateEntry("config-scrubbed.json");
            using (var w = new StreamWriter(configEntry.Open()))
                w.Write(ConfigScrub.ToScrubbedJson(cfg));
            count++;
            var statusEntry = zip.CreateEntry("status.json");
            using (var w = new StreamWriter(statusEntry.Open()))
            {
                w.Write(JsonSerializer.Serialize(lastStatuses.Select(s => new
                {
                    name = s.Name,
                    type = s.Type,
                    ip = s.Ip,
                    serial = s.Serial,
                    state = s.State,
                    detail = s.Detail,
                    progress_percent = s.ProgressPercent,
                    firmware_version = s.FirmwareVersion,
                }), new JsonSerializerOptions { WriteIndented = true }));
            }
            count++;
            var versionEntry = zip.CreateEntry("version.txt");
            using (var w = new StreamWriter(versionEntry.Open()))
            {
                w.WriteLine($"C3D Print Bridge {version}");
                w.WriteLine($"Built: {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC");
                w.WriteLine($"OS: {Environment.OSVersion}");
                w.WriteLine($"Machine: {Environment.MachineName}");
            }
            count++;
            return (true, path, $"Diagnostics bundle saved ({count} files).");
        }
        catch (Exception ex)
        {
            return (false, "", $"Diagnostics bundle failed: {ex.Message}");
        }
    }

    /// <summary>Redact one log line for the bundle: any line
    /// carrying a secret marker is replaced whole. The
    /// marker set matches the secrets ConfigBackup.Import
    /// refuses (dpapi: / bridge_key / access_code /
    /// password) plus api_key / secret spellings. A benign
    /// line that trips a marker is lost — that is the safe
    /// side; a leaked key is not recoverable.</summary>
    private static string RedactLogLine(string line)
    {
        if (string.IsNullOrEmpty(line)) return line;
        foreach (var marker in new[] { "dpapi:", "bridge_key", "access_code", "password", "api_key", "apikey", "api-key", "secret" })
            if (line.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return "[line redacted — possible secret]";
        return line;
    }
}
