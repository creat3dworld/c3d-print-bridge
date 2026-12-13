// Internal preview modules. Dummy data only; no live contact.
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
namespace C3DBridge.Next10Preview;

// 1. Master #5 Offline queue + idempotent replay
public sealed record QueuedEvent(string Id, string Kind, string PayloadHash, DateTimeOffset EnqueuedAt, int Attempts = 0);
public sealed class OfflineQueue(int maxAttempts = 5)
{
    private readonly List<QueuedEvent> _q = new();
    public IReadOnlyList<QueuedEvent> Pending => _q;
    public List<QueuedEvent> DeadLetters { get; } = new();
    public bool Enqueue(QueuedEvent e)
    {
        if (_q.Any(x => x.Id == e.Id) || DeadLetters.Any(x => x.Id == e.Id)) return false;
        _q.Add(e); return true;
    }
    public int Replay(Func<QueuedEvent, bool> send)
    {
        var sent = 0;
        foreach (var e in _q.ToList())
        {
            if (send(e)) { _q.Remove(e); sent++; }
            else
            {
                var bumped = e with { Attempts = e.Attempts + 1 };
                var idx = _q.IndexOf(e);
                if (bumped.Attempts >= maxAttempts) { _q.RemoveAt(idx); DeadLetters.Add(bumped); }
                else _q[idx] = bumped; // keep position: order preserved
                break; // stop at first failure
            }
        }
        return sent;
    }
}

// 2. Master #8 Printer-observed print verification
public sealed record PrintObservation(string ExpectedHash, string? ObservedHash, string State, double ProgressPercent, TimeSpan ObservationAge);
public sealed record Verdict(bool Ok, string Reason);
public static class PrintVerification
{
    public static Verdict Evaluate(PrintObservation o)
    {
        if (o.ObservationAge > TimeSpan.FromMinutes(2)) return new(false, "stale printer observation");
        if (string.IsNullOrWhiteSpace(o.ObservedHash)) return new(false, "printer has not reported a file yet");
        if (!string.Equals(o.ExpectedHash, o.ObservedHash, StringComparison.OrdinalIgnoreCase)) return new(false, "printer file hash mismatch");
        if (o.State is not ("printing" or "paused")) return new(false, $"printer state is {o.State}, not printing");
        if (o.ProgressPercent <= 0) return new(false, "no print progress observed yet");
        return new(true, "printer observed printing the dispatched file");
    }
}

// 3. Master #20 Serial-is-identity, IP drift reconciliation
public sealed class SerialIdentityRegistry
{
    private readonly Dictionary<string, string> _bySerial = new(StringComparer.OrdinalIgnoreCase);
    public string Observe(string serial, string ip)
    {
        if (_bySerial.Any(kv => kv.Value == ip && !string.Equals(kv.Key, serial, StringComparison.OrdinalIgnoreCase)))
            return "ip-conflict";
        if (!_bySerial.TryGetValue(serial, out var old)) { _bySerial[serial] = ip; return "new"; }
        if (old == ip) return "same";
        _bySerial[serial] = ip; return "ip-drift";
    }
    public string? IpFor(string serial) => _bySerial.TryGetValue(serial, out var ip) ? ip : null;
}

// 4. Master #27 Exact slicer version reporting, update triggers revalidation
public sealed record SlicerProof(string Slicer, string Version, string Arch, string Printer, string Material);
public static class SlicerVersionGuard
{
    public static Verdict Check(SlicerProof? proof, SlicerProof current)
    {
        if (proof is null) return new(false, "no golden proof for this slicer combination");
        if (proof.Slicer != current.Slicer || proof.Arch != current.Arch || proof.Printer != current.Printer || proof.Material != current.Material)
            return new(false, "golden proof is for a different combination");
        if (proof.Version != current.Version)
            return new(false, $"slicer updated {proof.Version} -> {current.Version}; golden revalidation required");
        return new(true, "slicer version matches golden proof");
    }
}

// 5. Master #41 Capability proof expiry after update/slicer change
public sealed record CapabilityProof(string Capability, string BridgeVersion, string SlicerVersion, DateTimeOffset ProvenAt, TimeSpan Ttl);
public static class CapabilityProofExpiry
{
    public static Verdict Evaluate(CapabilityProof p, string bridgeVersion, string slicerVersion, DateTimeOffset now)
    {
        if (p.BridgeVersion != bridgeVersion) return new(false, "bridge updated since capability proof");
        if (p.SlicerVersion != slicerVersion) return new(false, "slicer changed since capability proof");
        if (now - p.ProvenAt > p.Ttl) return new(false, "capability proof expired");
        return new(true, "capability proof current");
    }
}

// 6. Master #47/#73 Structured logs, correlation IDs, secret redaction canary
public sealed record LogEvent(string CorrelationId, string Level, string Message);
public static class StructuredLog
{
    private static readonly Regex SecretRx = new(@"(?i)(api[_-]?key|bridge[_-]?key|access[_-]?code|token|password|secret)\s*[:=]\s*\S+", RegexOptions.Compiled);
    public static string Redact(string message) => SecretRx.Replace(message, "$1=[redacted]");
    public static LogEvent Create(string correlationId, string level, string message) =>
        new(string.IsNullOrWhiteSpace(correlationId) ? Guid.NewGuid().ToString("N")[..12] : correlationId, level, Redact(message));
    public static bool CanaryClean(IEnumerable<string> lines) => lines.All(l => !SecretRx.IsMatch(l) || l.Contains("[redacted]"));
    public static string Sha256(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s))).ToLowerInvariant();
}

// 7. Master #89 Bed-clear verification confidence
public sealed record BedObservation(double CameraConfidence, bool ObjectDetected, bool LastJobFinished, double BedTempC, bool HumanConfirmed);
public static class BedClear
{
    public static (bool Clear, int Score, string Reason) Evaluate(BedObservation o)
    {
        if (o.ObjectDetected && !o.HumanConfirmed) return (false, 0, "object still detected on bed");
        if (!o.LastJobFinished) return (false, 10, "last job not finished");
        var score = (int)Math.Round(o.CameraConfidence * 70) + (o.BedTempC < 45 ? 15 : 0) + (o.HumanConfirmed ? 15 : 0);
        if (o.CameraConfidence < 0.80 && !o.HumanConfirmed) return (false, score, "camera confidence too low without human confirm");
        return score >= 80 ? (true, score, "bed clear") : (false, score, "bed-clear evidence below threshold");
    }
}

// 8. Master #125 Wrong-label/wrong-item packing scan verification
public sealed record PackingScan(string ExpectedOrder, string ScannedOrder, string ExpectedItem, string ScannedItem, IReadOnlyList<string> Sequence);
public static class PackingVerification
{
    private static readonly string[] Required = { "label", "packing-sheet", "item" };
    public static Verdict Evaluate(PackingScan s)
    {
        if (s.ExpectedOrder != s.ScannedOrder) return new(false, "label belongs to a different order");
        if (s.ExpectedItem != s.ScannedItem) return new(false, "item does not match order");
        if (!Required.SequenceEqual(s.Sequence)) return new(false, "print sequence must be label, packing-sheet, item");
        return new(true, "label, packing sheet and item verified");
    }
}

// 9. Master #137 Offline bridge job reroute rules
public sealed record BridgeNode(string Name, bool Online, DateTimeOffset LastSeen, IReadOnlySet<string> Capabilities, int HealthScore);
public static class OfflineReroute
{
    public static (string? Bridge, string Reason) Choose(IEnumerable<BridgeNode> bridges, IReadOnlySet<string> required, DateTimeOffset now)
    {
        var eligible = bridges
            .Where(b => b.Online && now - b.LastSeen <= TimeSpan.FromMinutes(2))
            .Where(b => required.IsSubsetOf(b.Capabilities))
            .OrderByDescending(b => b.HealthScore).ToList();
        return eligible.Count == 0
            ? (null, "hold job: no online bridge has proven required capabilities")
            : (eligible[0].Name, "routed to healthiest online capable bridge");
    }
}

// 10. Master #141 Sleep/lid/power assertion policy while printing/slicing
public sealed record PowerState(bool Printing, bool Slicing, bool OnBattery, bool LidClosed, int BatteryPercent);
public static class PowerAssertionPolicy
{
    public static (bool Assert, string Reason) Evaluate(PowerState s)
    {
        if (s.Printing || s.Slicing)
        {
            if (s.LidClosed) return (true, "assert wakefulness and warn: lid closed during work");
            if (s.OnBattery && s.BatteryPercent < 25) return (true, "assert wakefulness and warn: low battery during work");
            return (true, "assert wakefulness while printing/slicing");
        }
        return (false, "idle: release power assertion");
    }
}
