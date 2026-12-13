// Modified by Muse Jr — 2026-12-12 — internal staged preview, simulated only.
namespace TscPreview;

// #37 Capability schema + verified-at handshake; #40 capability-off honesty.
public sealed record Capability(string Name, bool Proven, DateTimeOffset? VerifiedAt, string Version, string Note = "");
public sealed record BridgeProfile(string Bridge, string Platform, IReadOnlyList<Capability> Capabilities)
{
    public Capability? Get(string name) => Capabilities.FirstOrDefault(c => c.Name == name);
    public bool Proven(string name) => Get(name)?.Proven == true;
}
public static class Profiles
{
    private static Capability On(string n, DateTimeOffset at, string v) => new(n, true, at, v);
    private static Capability Off(string n, string note) => new(n, false, null, "", note);
    public static BridgeProfile Windows(DateTimeOffset at) => new("win-bridge", "Windows", new[]
    {
        On("dispatch", at, "sim"), On("slice_bambu", at, "sim"), On("thermal_print", at, "sim"),
        On("blender", at, "sim"), On("ocr", at, "sim"), Off("qwen_execute", "suggest-only")
    });
    public static BridgeProfile Mac(DateTimeOffset at) => new("mac-bridge", "Mac", new[]
    {
        On("dispatch", at, "preview"), Off("slice_bambu", "golden proof pending"),
        Off("thermal_print", "hardware unvalidated"), Off("blender", "capability-off"),
        Off("ocr", "capability-off"), Off("lithophane", "capability-off"), Off("qwen_execute", "suggest-only")
    });
    public static BridgeProfile Linux(DateTimeOffset at) => new("linux-bridge", "Linux", new[]
    {
        On("dispatch", at, "preview"), Off("slice_bambu", "golden proof pending"),
        Off("thermal_print", "CUPS unvalidated"), Off("blender", "capability-off"),
        Off("ocr", "capability-off"), Off("lithophane", "capability-off"), Off("qwen_execute", "suggest-only")
    });
    public static (bool Ok, string Error) Handshake(BridgeProfile p, string requiredSchema)
    {
        if (p.Capabilities.Any(c => c.Proven && c.VerifiedAt is null)) return (false, "capability_proven_without_verified_at");
        return requiredSchema == "cap-v1" ? (true, "") : (false, "capability_schema_mismatch");
    }
}

// #38 Dashboard routes only proven; #44 fallback routing Windows; #39 refusal both sides.
public sealed record RouteDecision(string? Bridge, string Reason);
public static class CapabilityRouter
{
    public static RouteDecision Route(string required, IReadOnlyList<BridgeProfile> fleet)
    {
        var proven = fleet.Where(b => b.Proven(required)).ToList();
        if (proven.Count == 0) return new(null, $"held_no_proven_{required}");
        var pick = proven.FirstOrDefault(b => b.Platform != "Windows") ?? proven[0];
        // Prefer proven non-Windows only if proven; otherwise Windows fallback is the proven one.
        return new(pick.Bridge, pick.Platform == "Windows" ? "fallback_windows_proven" : "proven");
    }
    public static (bool Accept, string Error) BridgeRefusal(BridgeProfile self, string required) =>
        self.Proven(required) ? (true, "") : (false, $"capability_unproven_{required}");
    public static (bool Accept, string Error) DashboardRefusal(BridgeProfile target, string required) =>
        target.Proven(required) ? (true, "") : (false, $"dashboard_hold_unproven_{required}");
}

// #41 Capability proof expiry after update/slicer change.
public static class ProofExpiry
{
    public static bool Expired(Capability c, DateTimeOffset now, TimeSpan maxAge, DateTimeOffset? changedAt)
    {
        if (!c.Proven || c.VerifiedAt is null) return true;
        if (now - c.VerifiedAt.Value > maxAge) return true;
        return changedAt is not null && changedAt.Value > c.VerifiedAt.Value;
    }
}

// #42 Fleet capability matrix model.
public static class FleetMatrix
{
    public static string Render(IReadOnlyList<BridgeProfile> fleet, IReadOnlyList<string> caps)
    {
        var lines = new List<string> { "bridge|platform|" + string.Join("|", caps) };
        foreach (var b in fleet)
            lines.Add($"{b.Bridge}|{b.Platform}|" + string.Join("|", caps.Select(c => b.Proven(c) ? "proven" : "off")));
        return string.Join("\n", lines);
    }
}

// #43 Job requirement declaration per SKU/file.
public sealed record JobRequirement(string Sku, string FileHash, string[] RequiredCapabilities, string Printer, string Material);
public static class JobRequirements
{
    public static (bool Ok, string Error) Validate(JobRequirement r)
    {
        if (string.IsNullOrWhiteSpace(r.Sku) || r.FileHash.Length < 8) return (false, "job_requirement_incomplete");
        if (r.RequiredCapabilities.Length == 0) return (false, "job_requirement_no_capabilities");
        if (string.IsNullOrWhiteSpace(r.Printer) || string.IsNullOrWhiteSpace(r.Material)) return (false, "job_requirement_printer_material_missing");
        return (true, "");
    }
    public static RouteDecision RouteJob(JobRequirement r, IReadOnlyList<BridgeProfile> fleet)
    {
        foreach (var cap in r.RequiredCapabilities)
        {
            var d = CapabilityRouter.Route(cap, fleet);
            if (d.Bridge is null) return d;
        }
        var all = fleet.FirstOrDefault(b => r.RequiredCapabilities.All(b.Proven));
        return all is null ? new(null, "held_no_single_bridge_all_capabilities") : new(all.Bridge, "all_capabilities_proven");
    }
}

// Claim registry: only live-verified claims, asterisk unproven (capability truth).
public sealed record Claim(string Text, bool LiveVerified);
public static class ClaimRegistry
{
    public static string Render(Claim c) => c.LiveVerified ? c.Text : c.Text + "*";
    public static bool Publishable(Claim c) => c.LiveVerified;
}
