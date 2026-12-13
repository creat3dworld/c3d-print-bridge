// Modified by Muse Jr — 2026-12-12 — internal staged preview.
// Breandan 2026-12-12 23:32 EST: "Approved for the rest".
// Approval covers staged build of previously gated items. Live switch/deploy
// still pending baseline rebase, proof, backup/rollback, deploy-time confirmation.
namespace TscPreview;

public sealed record ApprovalRecord(string Item, string ApprovedBy, string At, bool LiveSwitchAllowed, string Pending);
public static class Approvals
{
    public static ApprovalRecord[] All() => new[]
    {
        "native-ftps-replacement", "updater-switch", "secrets-migration",
        "multi-shop", "firmware-campaigns", "customer-links", "signing-design"
    }.Select(i => new ApprovalRecord(i, "Breandan", "2026-12-12 23:32 EST", false,
        "baseline rebase + proof + backup/rollback + deploy-time confirmation")).ToArray();
}

// Updater switch: A/B idle-only health-gated rollback state machine (staged).
public sealed class UpdaterSwitch
{
    public string CurrentSlot { get; private set; } = "app-a";
    public string? PendingSlot { get; private set; }
    public string Stage(bool idle, bool manifestSigned, bool shaOk)
    {
        if (!idle) return "update_deferred_busy";
        if (!manifestSigned || !shaOk) return "update_rejected_unverified";
        PendingSlot = CurrentSlot == "app-a" ? "app-b" : "app-a";
        return "staged";
    }
    public string HealthGate(bool healthy)
    {
        if (PendingSlot is null) return "no_pending";
        if (!healthy) { PendingSlot = null; return "rolled_back"; }
        CurrentSlot = PendingSlot; PendingSlot = null; return "switched";
    }
}

// Secrets migration: DPAPI/Keychain/Secret Service interface, plain fallback deletion plan.
public interface ISecretStore { void Set(string k, string v); string? Get(string k); string Backend { get; } }
public sealed class SimulatedSecretStore(string backend) : ISecretStore
{
    private readonly Dictionary<string, string> _d = new();
    public string Backend => backend;
    public void Set(string k, string v) => _d[k] = v;
    public string? Get(string k) => _d.TryGetValue(k, out var v) ? v : null;
}
public static class SecretsMigration
{
    public static string[] Plan(string platform) => new[]
    {
        $"inventory plain secrets ({platform})", "copy to " + platform switch
        {
            "Windows" => "DPAPI", "Mac" => "Keychain", "Linux" => "Secret Service", _ => "unknown"
        },
        "verify readback", "delete plain fallback", "audit no secret in logs"
    };
    public static bool PlainFallbackAllowedAfterMigration => false;
}

// Multi-shop tenancy model: shop isolation, no cross-shop routing.
public sealed record Shop(string Id, string[] BridgeIds);
public static class MultiShop
{
    public static bool CanRoute(Shop shop, string bridgeId) => shop.BridgeIds.Contains(bridgeId);
    public static string Route(Shop shop, string bridgeId) =>
        CanRoute(shop, bridgeId) ? "routed" : "held_cross_shop_forbidden";
}

// Firmware campaigns: idle-window staged rollout, one printer first, rollback notes.
public sealed record FirmwareCampaign(string Version, string[] Printers, int WaveSize);
public static class FirmwareCampaigns
{
    public static string[] NextWave(FirmwareCampaign c, IReadOnlySet<string> idlePrinters, IReadOnlySet<string> done)
    {
        var eligible = c.Printers.Where(p => idlePrinters.Contains(p) && !done.Contains(p)).ToArray();
        return done.Count == 0 ? eligible.Take(1).ToArray() : eligible.Take(c.WaveSize).ToArray();
    }
    public static bool LanDevModeRecheckRequired(string step) => step == "post-firmware";
}

// Customer links: customer-safe status, no internal leak, expiring token model.
public sealed record CustomerStatus(string OrderRef, string PublicState, DateTimeOffset ExpiresAt);
public static class CustomerLinks
{
    public static CustomerStatus Make(string orderRef, string internalState, DateTimeOffset now) => new(
        orderRef,
        internalState switch
        {
            "printing" => "Being made", "packed" => "Packed", "carrier_scanned" => "On its way",
            "delivered" => "Delivered", _ => "In progress"
        },
        now.AddDays(30));
    public static bool LeaksInternal(CustomerStatus s) =>
        s.PublicState.Contains("bridge") || s.PublicState.Contains("FTPS") || s.OrderRef.Contains("@");
}
