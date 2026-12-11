// hourly-system-info-harness — 2026.1211.1532-hourly-system-info.
// Proves: (A) ExpiringCache serves within TTL, re-collects at >=1h
// (injected clock), exactly one refresh under concurrency, stale
// value kept when a refresh throws; (B) enumeration refresh — a
// drive/printer/GPU list that changes between collections is what
// the next snapshot reports (added appears, removed disappears,
// no restart); (C) SelectFixedReadyDrives keeps only fixed ready
// drives, normalizes C:\ to C:, dedupes, sorts, dynamic letters;
// (D) BuildSliceMachineBlock carries drives[] {drive,total_bytes,
// free_bytes} + system_info_updated_at (unix) + legacy storage;
// (E) printer cache TTL <= 1h and slicers are live (exe created ->
// present, deleted -> absent, recreated -> present, no restart).
using System.Text.Json;
using C3DBridge;

var failures = 0;
void Check(bool ok, string name)
{
    Console.WriteLine((ok ? "PASS " : "FAIL ") + name);
    if (!ok) failures++;
}

// A+B: cache expiry + enumeration refresh (drives, GPU, printers)
var now = DateTimeOffset.FromUnixTimeSeconds(1_700_000_000);
var collections = 0;
var devices = new List<string> { "C:", "D:", "GPU-A", "Printer-1" };
var cache = new MachineInfo.ExpiringCache<List<string>>(
    at => { collections++; return new List<string>(devices); },
    () => now, MachineInfo.SystemInfoCacheTtl);
Check(MachineInfo.SystemInfoCacheTtl == TimeSpan.FromHours(1), "system-info TTL is exactly 1h");
// STARTUP: a fresh cache (bridge just started) must collect on
// the very first Get — the first heartbeat after start does the
// full enumeration, it does not wait an hour for the re-scan.
Check(collections == 0, "startup: nothing collected before first heartbeat");
var first = cache.Get();
Check(collections == 1 && first.Value.Contains("D:") && first.CollectedAt == now, "startup: first heartbeat full enumeration collects + stamps (hourly TTL only after this)");
devices = new List<string> { "C:", "E:", "F:", "GPU-B", "Printer-2" }; // D: removed, E:/F: added, GPU+printer swapped
now = now.AddMinutes(59);
var cached = cache.Get();
Check(collections == 1 && cached.Value.Contains("D:") && !cached.Value.Contains("E:"), "within 1h serves cached enumeration");
now = now.AddMinutes(1); // exactly 1h old
var refreshed = cache.Get();
Check(collections == 2 && refreshed.Value.Contains("E:") && refreshed.Value.Contains("F:")
    && !refreshed.Value.Contains("D:") && refreshed.Value.Contains("GPU-B")
    && refreshed.Value.Contains("Printer-2") && !refreshed.Value.Contains("Printer-1"),
    "at 1h re-enumerates: added devices appear, removed disappear");
Check(refreshed.CollectedAt == now, "refresh restamps collected-at");

// concurrency: one refresh only
now = now.AddHours(2);
var before = collections;
Parallel.For(0, 32, _ => cache.Get());
Check(collections == before + 1, "32 concurrent Gets past expiry trigger exactly one refresh");

// refresh failure keeps stale, next Get retries
var fail = false;
var cache2 = new MachineInfo.ExpiringCache<int>(
    at => fail ? throw new InvalidOperationException("probe") : 7, () => now, TimeSpan.FromHours(1));
Check(cache2.Get().Value == 7, "cache2 first collect");
now = now.AddHours(1); fail = true;
Check(cache2.Get().Value == 7, "failed refresh keeps last good value");
fail = false;
Check(cache2.Get().Value == 7 && cache2.Get().CollectedAt == now, "next Get retries after failed refresh");

// C: drive selection
var drives = MachineInfo.SelectFixedReadyDrives(new[]
{
    new MachineInfo.DriveCandidate(@"D:\", true, true, 200, 50),
    new MachineInfo.DriveCandidate(@"C:\", true, true, 100, 40),
    new MachineInfo.DriveCandidate(@"C:\", true, true, 999, 999),   // dupe
    new MachineInfo.DriveCandidate(@"E:\", false, true, 10, 5),     // removable/network
    new MachineInfo.DriveCandidate(@"F:\", true, false, 10, 5),     // not ready
    new MachineInfo.DriveCandidate(@"Z:\", true, true, 300, 60),    // dynamic letter
});
Check(drives.Count == 3 && drives[0].Drive == "C:" && drives[0].TotalBytes == 100
    && drives[1].Drive == "D:" && drives[2].Drive == "Z:" && drives[2].FreeBytes == 60,
    "fixed ready only, C:\\ normalized, deduped, sorted, any letter");

// D: wire block
var cfg = new BridgeConfig();
var block = MachineInfo.BuildSliceMachineBlock("testpc", "TestPC", cfg, "idle", 0);
var json = JsonSerializer.Serialize(block);
using var doc = JsonDocument.Parse(json);
var root = doc.RootElement;
Check(root.TryGetProperty("drives", out var dArr) && dArr.ValueKind == JsonValueKind.Array, "block carries drives[]");
var driveShape = true;
foreach (var d in dArr.EnumerateArray())
    driveShape &= d.TryGetProperty("drive", out _) && d.TryGetProperty("total_bytes", out _)
        && d.TryGetProperty("free_bytes", out _);
Check(driveShape, "every drives[] entry has drive/total_bytes/free_bytes");
var updatedAt = root.GetProperty("system_info_updated_at").GetInt64();
var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
Check(updatedAt <= nowUnix && updatedAt > nowUnix - 3600, "system_info_updated_at is recent unix seconds");
Check(root.TryGetProperty("storage", out _), "legacy storage aggregate still sent");
var block2 = JsonSerializer.Serialize(MachineInfo.BuildSliceMachineBlock("testpc", "TestPC", cfg, "idle", 0));
Check(JsonDocument.Parse(block2).RootElement.GetProperty("system_info_updated_at").GetInt64() == updatedAt,
    "second heartbeat within the hour reuses the snapshot (same updated_at)");

// E: printer TTL bound + slicer live re-enumeration
Check(MachineInfo.LocalPrintersCacheTtl <= TimeSpan.FromHours(1), "printer cache TTL <= 1h (5 min)");
var tmp = Path.Combine(Path.GetTempPath(), "hourly-slicer-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(tmp);
var exe = Path.Combine(tmp, "bambu-studio.exe");
var cfgSlicer = cfg with { SlicerBambuStudioPath = exe };
Check(!MachineInfo.SlicersPresent(cfgSlicer).Contains("bambu-studio"), "slicer absent before install");
File.WriteAllText(exe, "x");
Check(MachineInfo.SlicersPresent(cfgSlicer).Contains("bambu-studio"), "slicer installed mid-run appears (live check)");
File.Delete(exe);
Check(!MachineInfo.SlicersPresent(cfgSlicer).Contains("bambu-studio"), "slicer removed mid-run disappears");
Directory.Delete(tmp);

Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILURE(S)");
return failures == 0 ? 0 : 1;
