// Internal preview module. Simulator only; never includes secrets.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
namespace C3DBridge.PrioritiesPreview;

public sealed record BridgeConfigSnapshot(string BridgeName, string Platform, string Version,
    IReadOnlyList<string> Printers, IReadOnlyList<string> SlicerPaths, IReadOnlyList<string> Capabilities);
public sealed record BackupBundle(string ManifestJson, string Sha256, IReadOnlyList<string> Checklist);
public sealed record RestoreResult(bool Ok, IReadOnlyList<string> Problems, BridgeConfigSnapshot? Restored);

public static class DrDrill
{
    private static readonly string[] SecretMarkers = { "key", "token", "password", "secret", "access_code", "api" };
    public static BackupBundle CreateBackup(BridgeConfigSnapshot cfg)
    {
        var manifest = JsonSerializer.Serialize(new
        {
            cfg.BridgeName, cfg.Platform, cfg.Version, cfg.Printers, cfg.SlicerPaths, cfg.Capabilities,
            secrets_included = false, created_for = "dr-drill-preview"
        });
        var scrubbed = manifest.Replace("secrets_included", "", StringComparison.OrdinalIgnoreCase);
        if (SecretMarkers.Any(m => scrubbed.Contains(m, StringComparison.OrdinalIgnoreCase) && m != "api"))
            throw new InvalidOperationException("Secret marker found in backup manifest.");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(manifest))).ToLowerInvariant();
        return new(manifest, hash, CloneChecklist());
    }
    public static RestoreResult Restore(BackupBundle bundle, string expectedSha256)
    {
        var problems = new List<string>();
        var actual = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(bundle.ManifestJson))).ToLowerInvariant();
        if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase)) problems.Add("Backup hash mismatch.");
        if (bundle.ManifestJson.Contains("secrets_included\":true")) problems.Add("Secrets must never be in backup.");
        BridgeConfigSnapshot? restored = null;
        try
        {
            using var doc = JsonDocument.Parse(bundle.ManifestJson); var r = doc.RootElement;
            restored = new(r.GetProperty("BridgeName").GetString()!, r.GetProperty("Platform").GetString()!,
                r.GetProperty("Version").GetString()!,
                r.GetProperty("Printers").EnumerateArray().Select(x => x.GetString()!).ToList(),
                r.GetProperty("SlicerPaths").EnumerateArray().Select(x => x.GetString()!).ToList(),
                r.GetProperty("Capabilities").EnumerateArray().Select(x => x.GetString()!).ToList());
            if (restored.Printers.Count == 0) problems.Add("No printers in restored config.");
            if (restored.Capabilities.Count == 0) problems.Add("No capabilities in restored config.");
        }
        catch (Exception ex) { problems.Add("Manifest parse failed: " + ex.Message); }
        return new(problems.Count == 0, problems, restored);
    }
    public static IReadOnlyList<string> CloneChecklist() => new[]
    {
        "Install bridge on replacement machine (same platform installer).",
        "Restore config snapshot (printers, slicer paths, capabilities); no secrets restored.",
        "Re-pair bridge and approve it in dashboard; revoke old bridge.",
        "Verify slicer versions and golden slice before production work.",
        "Verify printer identity by serial, material/AMS truth, and bed clear.",
        "Run heartbeat/capability check; capability-off anything unproven.",
        "Export redacted support bundle manifest if restore fails."
    };
    public static IReadOnlyList<string> SupportBundleManifest() => new[]
    {
        "version.txt", "capabilities.json", "health-summary.json", "logs-redacted-tail.txt",
        "config-snapshot-no-secrets.json", "updater-status.json", "README-support.txt"
    };
}
