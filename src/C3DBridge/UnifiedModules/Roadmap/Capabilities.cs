// Modified by Muse Jr — 2026-12-12 — internal preview only.
namespace C3DBridge.RoadmapPreview;

public enum Capability { Dispatch, BambuMqtt, BambuFtps, SnapmakerMoonraker, SliceBambu, SliceOrca, SliceSnapmakerOrca,
    ThermalPrint, Blender, Ocr, Lithophane, Camera, QwenSuggest, QwenExecute, UpdateAbi }
public sealed record CapabilityState(Capability Capability, bool Verified, string Evidence, string Version);
public sealed record BridgeProfile(string BridgeId, string Platform, string Version, IReadOnlyList<CapabilityState> Capabilities);
public sealed record RouteDecision(bool Accepted, string Code, string? BridgeId, string Message);

public static class CapabilityRouting
{
    public static BridgeProfile Windows(string id = "windows-preview") => Profile(id, "windows", verifiedAllExcept: new[] { Capability.QwenExecute });
    public static BridgeProfile Mac(string id = "mac-preview") => Profile(id, "macos-arm64", verifiedAllExcept: new[] {
        Capability.BambuFtps, Capability.ThermalPrint, Capability.Blender, Capability.Ocr, Capability.Lithophane, Capability.QwenExecute });
    public static BridgeProfile Linux(string id = "linux-preview") => Profile(id, "linux-x64", verifiedAllExcept: new[] {
        Capability.BambuFtps, Capability.ThermalPrint, Capability.Blender, Capability.Ocr, Capability.Lithophane, Capability.QwenExecute });
    private static BridgeProfile Profile(string id, string platform, Capability[] verifiedAllExcept) =>
        new(id, platform, "preview", Enum.GetValues<Capability>().Select(c =>
            new CapabilityState(c, !verifiedAllExcept.Contains(c),
                verifiedAllExcept.Contains(c) ? "unproven/capability-off" : "preview-evidence", "preview")).ToList());
    public static bool CanDo(BridgeProfile b, Capability c) =>
        b.Capabilities.Any(s => s.Capability == c && s.Verified);
    public static RouteDecision Route(Capability needed, IEnumerable<BridgeProfile> bridges)
    {
        var match = bridges.FirstOrDefault(b => CanDo(b, needed));
        return match is null
            ? new(false, "capability_unproven_no_route", null, $"No bridge has verified {needed}; work held, never routed on hope.")
            : new(true, "routed_to_verified_bridge", match.BridgeId, $"Routed {needed} to verified bridge {match.BridgeId}.");
    }
    public static string HonestReport(BridgeProfile b) =>
        b.BridgeId + " " + b.Platform + ": " + string.Join(", ", b.Capabilities.Select(c => $"{c.Capability}={(c.Verified ? "verified" : "off")}"));
}
