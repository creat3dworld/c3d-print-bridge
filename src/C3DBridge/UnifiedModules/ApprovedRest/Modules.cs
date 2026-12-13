// Modified by Muse Jr — 2026-12-12 — internal staged preview only, never public-facing.
using System.Security.Cryptography;
using System.Text;

namespace ApprovedRest;

// 1. Unified A/B signed-manifest updater supervisor (Win/Mac/Linux)
public record UpdateManifest(string Version, string Sha256, bool SignatureValid, string Channel);
public record BridgeUpdateState(string Platform, string CurrentSlot, bool Busy, bool Pinned, bool Hold, bool HealthOk, string CurrentVersion);
public static class UpdaterSupervisor
{
    public static string Decide(BridgeUpdateState s, UpdateManifest m)
    {
        if (!m.SignatureValid) return "reject:bad-signature";
        if (m.Sha256.Length != 64) return "reject:bad-sha256";
        if (s.Pinned) return "hold:pinned";
        if (s.Hold) return "hold:operator-hold";
        if (s.Busy) return "pending:busy-idle-only";
        if (!s.HealthOk) return "rollback:health-gate";
        var next = s.CurrentSlot == "app-a" ? "app-b" : "app-a";
        return $"switch:{s.CurrentSlot}->{next}:{m.Version}";
    }
    public static IReadOnlyList<IReadOnlyList<string>> FleetWaves(IReadOnlyList<string> bridges)
    {
        if (bridges.Count == 0) return Array.Empty<IReadOnlyList<string>>();
        var waves = new List<IReadOnlyList<string>> { new[] { bridges[0] } };
        var rest = bridges.Skip(1).ToList();
        while (rest.Count > 0) { var take = rest.Take(2).ToList(); waves.Add(take); rest = rest.Skip(2).ToList(); }
        return waves;
    }
}

// 2. Secrets migration: DPAPI / Keychain / Secret Service behind one interface
public interface ISecretStore { string Backend { get; } void Put(string name, string value); string? Get(string name); bool Delete(string name); }
public sealed class InMemorySecretStore(string backend) : ISecretStore
{
    private readonly Dictionary<string,string> _d = new();
    public string Backend { get; } = backend;
    public void Put(string n,string v)=>_d[n]=v;
    public string? Get(string n)=>_d.TryGetValue(n,out var v)?v:null;
    public bool Delete(string n)=>_d.Remove(n);
}
public static class SecretsMigration
{
    public static string BackendFor(string platform) => platform switch {
        "windows" => "DPAPI", "macos" => "Keychain", "linux" => "Secret Service", _ => "unknown" };
    public static IReadOnlyList<string> Plan(bool verifiedInNewStore, bool backupTaken, bool rollbackTested)
    {
        var steps = new List<string>{"inventory-names-only","copy-to-new-store","verify-readback-hash","switch-reads-to-new-store"};
        if (verifiedInNewStore && backupTaken && rollbackTested) steps.Add("delete-plain-fallback");
        else steps.Add("keep-plain-fallback:blocked-until-verify-backup-rollback");
        steps.Add("redaction-canary-scan-logs");
        return steps;
    }
    public static bool RedactCanary(string log, string canary) => !log.Contains(canary);
    public static string Hash(string v)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(v)));
}

// 3. Native implicit-TLS FTPS replace (simulator; S2 printer proof still required)
public sealed class FtpsSessionGovernor
{
    private readonly HashSet<string> _active = new();
    public int Port => 990; public bool ImplicitTls => true; public bool CurlAllowed => false;
    public bool TryAcquire(string host)=>_active.Add(host);
    public void Release(string host)=>_active.Remove(host);
    public static TimeSpan Backoff(int congestionEvents)=>TimeSpan.FromSeconds(Math.Min(300, Math.Pow(2, Math.Min(congestionEvents,8))*5));
    public static IReadOnlyList<string> CurlRemovalPlan()=>new[]{
        "native-implicit-tls-primary","single-session-per-printer","proper-quit-tls-close",
        "congestion-backoff-no-explicit-rung","s2-proof-p2s-x2d","delete-curl-ladder-after-proof"};
}

// 4. Multi-shop tenancy isolation
public record TenantUser(string TenantId, string Role);
public static class MultiShop
{
    public static bool CanAccess(TenantUser u, string resourceTenantId, string action)
    {
        if (u.TenantId != resourceTenantId) return false;
        return u.Role switch { "owner" => true, "operator" => action != "billing", "viewer" => action == "read", _ => false };
    }
    public static string RouteKey(string tenantId, string bridgeId)=>$"{tenantId}/{bridgeId}";
}

// 5. Firmware campaigns: idle-window, one-printer-first
public record PrinterFw(string Id, bool Idle, bool LanDevOk);
public static class FirmwareCampaign
{
    public static IReadOnlyList<string> Plan(IReadOnlyList<PrinterFw> printers, bool firstSucceeded)
    {
        var eligible = printers.Where(p=>p.Idle && p.LanDevOk).Select(p=>p.Id).ToList();
        if (eligible.Count==0) return new[]{"hold:no-idle-printer"};
        if (!firstSucceeded) return new[]{$"stage:{eligible[0]}","halt:await-first-result","recheck-lan-dev-mode"};
        return eligible.Select(id=>$"stage:{id}").Append("recheck-lan-dev-mode").ToList();
    }
}

// 6. Customer-safe status links: hashed token, expiry/revoke, whitelist payload
public sealed class CustomerLink
{
    public required string TokenHash { get; init; }
    public required DateTimeOffset Expires { get; init; }
    public bool Revoked { get; set; }
    public static CustomerLink Issue(string rawToken, DateTimeOffset now, TimeSpan ttl)=>
        new(){ TokenHash = SecretsMigration.Hash(rawToken), Expires = now+ttl };
    public bool Valid(string rawToken, DateTimeOffset now)=>
        !Revoked && now < Expires && SecretsMigration.Hash(rawToken)==TokenHash;
    public static IReadOnlyDictionary<string,string> SafePayload(string status,string eta)=>
        new Dictionary<string,string>{{"status",status},{"eta",eta}};
    public static bool PayloadSafe(IReadOnlyDictionary<string,string> p)=>
        p.Keys.All(k=>k is "status" or "eta");
}

// 7. Signing/notarization preparation (purchase explicitly pending)
public static class SigningPrep
{
    public static IReadOnlyList<string> Checklist()=>new[]{
        "developer-id-application-cert","hardened-runtime","entitlements-allow-jit-if-needed",
        "sign-inside-out","notarize","staple","spctl-verify","dmg-drag-install-v1",
        "pkg-only-if-fleet-mdm","purchase-pending:breandan-named-approval-required"};
    public static bool ReadyToShip(bool signed,bool notarized,bool stapled,bool purchaseApproved)=>
        signed && notarized && stapled && purchaseApproved;
}
