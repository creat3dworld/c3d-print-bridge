// Modified by Muse Jr — 2026-12-12 — internal preview only.
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace C3DBridge.RoadmapPreview;

public enum ClaimState { Claimed, Sent, PrintingObserved, Completed, ReconcileRequired, Released }
public sealed record DispatchClaim(string JobId, string AttemptId, string ClaimToken, string BridgeId, string PrinterSerial, ClaimState State, DateTimeOffset UpdatedUtc);
public sealed record ClaimResult(bool Accepted, string Code, DispatchClaim? Claim);

/// <summary>
/// Bridge-side dedupe store. Invariant: one JobId+AttemptId can transition
/// Claimed -> Sent exactly once, across process restart, because the sent
/// marker is persisted before any printer send is reported successful.
/// Dashboard contract proposal is documented in CONTRACT-PROPOSAL.md.
/// </summary>
public sealed class ClaimTokenStore
{
    private readonly string _path;
    private readonly Dictionary<string, DispatchClaim> _claims = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    public ClaimTokenStore(string path) { _path = path; Load(); }
    private static string Key(string jobId, string attemptId) => jobId + "|" + attemptId;
    public static string NewToken(string jobId, string attemptId, string bridgeId)
    {
        var raw = $"{jobId}|{attemptId}|{bridgeId}|{Guid.NewGuid():N}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant()[..32];
    }
    public ClaimResult TryClaim(string jobId, string attemptId, string bridgeId, string printerSerial, string? presentedToken = null)
    {
        lock (_gate)
        {
            var key = Key(jobId, attemptId);
            if (_claims.TryGetValue(key, out var existing))
            {
                if (presentedToken is not null && presentedToken != existing.ClaimToken)
                    return new(false, "claim_token_mismatch", existing);
                return new(false, existing.State == ClaimState.Sent || existing.State == ClaimState.PrintingObserved
                    ? "duplicate_dispatch_blocked" : "already_claimed", existing);
            }
            var claim = new DispatchClaim(jobId, attemptId, presentedToken ?? NewToken(jobId, attemptId, bridgeId),
                bridgeId, printerSerial, ClaimState.Claimed, DateTimeOffset.UtcNow);
            _claims[key] = claim; Save();
            return new(true, "claimed", claim);
        }
    }
    public ClaimResult MarkSent(string jobId, string attemptId, string token)
    {
        lock (_gate)
        {
            var key = Key(jobId, attemptId);
            if (!_claims.TryGetValue(key, out var c)) return new(false, "claim_not_found", null);
            if (c.ClaimToken != token) return new(false, "claim_token_mismatch", c);
            if (c.State != ClaimState.Claimed) return new(false, "duplicate_send_blocked", c);
            var next = c with { State = ClaimState.Sent, UpdatedUtc = DateTimeOffset.UtcNow };
            _claims[key] = next; Save();
            return new(true, "sent_recorded", next);
        }
    }
    public ClaimResult ObservePrinting(string jobId, string attemptId, string token)
    {
        lock (_gate)
        {
            var key = Key(jobId, attemptId);
            if (!_claims.TryGetValue(key, out var c)) return new(false, "claim_not_found", null);
            if (c.ClaimToken != token) return new(false, "claim_token_mismatch", c);
            if (c.State == ClaimState.PrintingObserved) return new(true, "already_observed", c);
            if (c.State != ClaimState.Sent) return new(false, "reconcile_required", c with { State = ClaimState.ReconcileRequired });
            var next = c with { State = ClaimState.PrintingObserved, UpdatedUtc = DateTimeOffset.UtcNow };
            _claims[key] = next; Save();
            return new(true, "printing_observed", next);
        }
    }
    public IReadOnlyList<DispatchClaim> ReplayAfterRestart() =>
        _claims.Values.Where(c => c.State is ClaimState.Claimed or ClaimState.Sent).OrderBy(c => c.UpdatedUtc).ToList();
    private void Load()
    {
        if (!File.Exists(_path)) return;
        foreach (var line in File.ReadAllLines(_path).Where(l => !string.IsNullOrWhiteSpace(l)))
        {
            var c = JsonSerializer.Deserialize<DispatchClaim>(line);
            if (c is not null) _claims[Key(c.JobId, c.AttemptId)] = c;
        }
    }
    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        var tmp = _path + ".tmp";
        File.WriteAllLines(tmp, _claims.Values.OrderBy(c => c.UpdatedUtc).Select(c => JsonSerializer.Serialize(c)));
        File.Move(tmp, _path, true);
    }
}
