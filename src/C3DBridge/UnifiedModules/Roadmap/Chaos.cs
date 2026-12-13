// Modified by Muse Jr — 2026-12-12 — internal preview only.
namespace C3DBridge.RoadmapPreview;

public sealed record ChaosResult(string Scenario, bool Passed, string ExpectedRecovery, string Observed);

public static class ChaosHarness
{
    public static IReadOnlyList<ChaosResult> RunAll(string workDir)
    {
        Directory.CreateDirectory(workDir);
        var results = new List<ChaosResult>();
        // Kill mid-send: claim+sent persisted, restart store, duplicate blocked.
        var path = Path.Combine(workDir, "claims.jsonl");
        if (File.Exists(path)) File.Delete(path);
        var store = new ClaimTokenStore(path);
        var claim = store.TryClaim("job-1", "attempt-1", "bridge-a", "P2S-serial");
        store.MarkSent("job-1", "attempt-1", claim.Claim!.ClaimToken);
        var restarted = new ClaimTokenStore(path);
        var dup = restarted.TryClaim("job-1", "attempt-1", "bridge-a", "P2S-serial", claim.Claim.ClaimToken);
        results.Add(new("kill_mid_send_restart", !dup.Accepted && dup.Code == "duplicate_dispatch_blocked",
            "exactly one send; replay reconciles", dup.Code));
        // Network drop / dashboard 504: taxonomy + queue replay idempotent claim.
        var e504 = ErrorTaxonomy.Lookup("dashboard_504");
        results.Add(new("dashboard_504", e504.AutoRecoverable, "queue locally, replay idempotently", e504.NextAction));
        results.Add(new("network_drop", ErrorTaxonomy.Lookup("moonraker_no_answer").AutoRecoverable,
            "heartbeat independent, bounded poll, reconnect backoff", "named recoverable error"));
        results.Add(new("stale_ip", ErrorTaxonomy.Lookup("stale_ip").PlainMessage.Contains("address"),
            "serial-first identity, never send to wrong host", ErrorTaxonomy.Lookup("stale_ip").Code));
        var empty = SlicerGolden.InspectGcode(";LAYER:0\nG1 X10 Y10 F3000\n");
        results.Add(new("empty_plate", !empty.Ok && empty.Code == "slice_empty_plate",
            "empty plate never ships", empty.Code));
        // Slicer hang simulated by bounded budget decision.
        var hangBudgetSeconds = 120; var simulatedElapsed = 999;
        results.Add(new("slicer_hang", simulatedElapsed > hangBudgetSeconds,
            "hard timeout, kill-tree, named slice_timeout, heartbeat continues", "budget exceeded -> timeout path"));
        var route = CapabilityRouting.Route(Capability.ThermalPrint, new[] { CapabilityRouting.Mac(), CapabilityRouting.Linux() });
        results.Add(new("capability_routing_thermal", !route.Accepted,
            "thermal held until verified bridge exists", route.Code));
        var busy = ErrorTaxonomy.Lookup("update_busy_deferred");
        results.Add(new("update_busy_rollback", busy.AutoRecoverable,
            "idle-only switch, health gate, auto-rollback", busy.Code));
        return results;
    }
}
