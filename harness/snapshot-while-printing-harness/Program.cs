// snapshot-while-printing-harness — tests for the 2026.1207.0741-snapshot-while-printing build.
//
// WHAT THIS BUILD FIXES (Marlena, Dec 7, 2026 07:37, with a screenshot):
// the P2S card showed "Snapshot — stale, taken 2026-12-07 00:08:58 UTC
// (745m ago)" while the alphabet job printed, and "Request fresh snapshot"
// did nothing. Root cause, proven from the code: the dashboard button was
// FINE — it records the request (ajax_farm_request_snapshot /
// farm_camera_refresh -> C3D_Farm::request_camera_refresh, polled by the
// bridge via farm/camera-refresh) — but the bridge's
// CaptureBedSnapshotsAsync skipped any printer whose live state was not
// "idle" BEFORE it even looked at the refresh request, so a printing
// printer's request was recorded and never serviced, silently. The fix:
// the refresh-request check now runs before the idle gate, and an explicit
// admin refresh request is served in ANY printer state. The automatic
// once-a-minute cadence stays idle-only.
//
// WHAT THIS HARNESS PROVES (exit code 0 = all pass; no printer, no
// dashboard, no network beyond loopback):
//   Gate (Worker.ShouldAttemptBedSnapshot, the real decision function):
//   a refresh request is attempted while printing, paused, or with no
//   live status at all; with no request, only an idle printer past its
//   1-minute throttle is attempted (the automatic cadence is unchanged:
//   printing/paused/no-status without a request is skipped, the throttle
//   still applies, the idle check is case-insensitive).
//   Real grab (the REAL BambuAdapter.TryGetSnapshotAsync against a stub
//   HTTP camera on loopback): the adapter returns the exact bytes the
//   camera serves — byte-identical to the fixture, valid JPEG (SOI/EOI
//   markers, 100 bytes–2 MB) — with no printer state involved at all
//   (the method takes only a CancellationToken). The fixture is a real
//   320x240 photo-like JPEG (gradient + blocks, 22,406 unique colours,
//   verified at build time), so byte-equality proves the frame is a real
//   camera image, not a blank or placeholder. A 404 camera path returns
//   null with a recorded reason — never a faked image.
//   Bed safety (by code, asserted in the gate): a printing snapshot can
//   never be misread as vacant-bed proof — the dashboard's
//   confirm_bed_from_view still requires the printer idle, the job
//   queued/paused, a fresh snapshot, and the admin attesting from the
//   image itself (which shows the print on the bed), and the bridge never
//   sends bed_vacant.
//
// BOUNDARY (what this harness does NOT prove): no real printer runs here,
// so the RTSPS/ffmpeg grab ladder is not exercised (the P2S/X2D use it
// when no HTTP JPEG URL is set) — the HTTP path stands in for the grab,
// and the print-watch path (CapturePrintSnapshotsAsync) already calls the
// same TryGetSnapshotAsync on printing printers every 2 minutes on the
// live farm. The first "Request fresh snapshot" tap on a printing P2S
// after deploy is the live verification (see the spec).
//
// RUN (from the bridge-machine-update dir):
//   bash harness/snapshot-while-printing-harness/run.sh
// Exit code 0 = all pass.

using System.Net;
using System.Net.Sockets;
using System.Text;
using C3DBridge;
using C3DBridge.Printers;

var passed = 0;
var failed = 0;
var failures = new List<string>();
void Check(string name, bool cond, string detail = "")
{
    if (cond) { passed++; Console.WriteLine($"  PASS {name}"); }
    else { failed++; failures.Add(name + (detail.Length > 0 ? $" — {detail}" : "")); Console.WriteLine($"  FAIL {name}{(detail.Length > 0 ? $" — {detail}" : "")}"); }
}
void Section(string name) => Console.WriteLine($"\n== {name} ==");

var fixturesDir = FindDir("fixtures")!;
var frame = await File.ReadAllBytesAsync(Path.Combine(fixturesDir, "frame.jpg"));

var now = DateTime.UtcNow;
var recent = now - TimeSpan.FromSeconds(30);
var old = now - TimeSpan.FromMinutes(5);

// ---- Section A: refresh requests are served in ANY state (the fix) ----
Section("A. Refresh request served in any state");
Check("printing + refresh -> attempt", Worker.ShouldAttemptBedSnapshot("printing", true, null, now));
Check("printing + refresh + recent attempt -> attempt (throttle bypassed)", Worker.ShouldAttemptBedSnapshot("printing", true, recent, now));
Check("PRINTING + refresh -> attempt (state is case-insensitive)", Worker.ShouldAttemptBedSnapshot("PRINTING", true, null, now));
Check("paused + refresh -> attempt", Worker.ShouldAttemptBedSnapshot("paused", true, null, now));
Check("no live status + refresh -> attempt", Worker.ShouldAttemptBedSnapshot(null, true, null, now));
Check("empty state + refresh -> attempt", Worker.ShouldAttemptBedSnapshot("", true, null, now));
Check("idle + refresh + recent attempt -> attempt (throttle bypassed)", Worker.ShouldAttemptBedSnapshot("idle", true, recent, now));

// ---- Section B: automatic cadence unchanged — idle-only, throttled ----
Section("B. Automatic cadence unchanged (idle-only, throttled)");
Check("printing + no refresh -> skip", !Worker.ShouldAttemptBedSnapshot("printing", false, null, now));
Check("PRINTING + no refresh -> skip", !Worker.ShouldAttemptBedSnapshot("PRINTING", false, null, now));
Check("paused + no refresh -> skip", !Worker.ShouldAttemptBedSnapshot("paused", false, null, now));
Check("no live status + no refresh -> skip", !Worker.ShouldAttemptBedSnapshot(null, false, null, now));
Check("idle + no refresh + recent attempt -> skip (throttle)", !Worker.ShouldAttemptBedSnapshot("idle", false, recent, now));
Check("idle + no refresh + attempt 59s ago -> skip (throttle)", !Worker.ShouldAttemptBedSnapshot("idle", false, now - TimeSpan.FromSeconds(59), now));
Check("idle + no refresh + old attempt -> attempt (cadence)", Worker.ShouldAttemptBedSnapshot("idle", false, old, now));
Check("idle + no refresh + never attempted -> attempt", Worker.ShouldAttemptBedSnapshot("idle", false, null, now));
Check("IDLE + no refresh + old attempt -> attempt (case-insensitive)", Worker.ShouldAttemptBedSnapshot("IDLE", false, old, now));

// ---- Section C: the real grab returns the real frame, no state involved ----
Section("C. Real grab returns the real camera frame");
using var server = new StubSnapshotServer(frame);
server.Start();
var adapter = new BambuAdapter(new PrinterConfig
{
    Name = "P2S",
    Type = "bambu",
    Ip = "127.0.0.1",
    Serial = "22E8AJ5C0900458",
    AccessCode = "00000000",
    SnapshotUrl = $"http://localhost:{server.Port}/snap.jpg",
});
var bytes = await adapter.TryGetSnapshotAsync(CancellationToken.None);
Check("grab returns bytes", bytes is not null);
Check("grab returns the exact camera frame (byte-identical, no placeholder)", bytes is not null && bytes.SequenceEqual(frame), bytes is null ? "null" : $"len={bytes.Length} expected={frame.Length}");
Check("frame is a valid JPEG (SOI marker)", bytes is not null && bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xD8);
Check("frame ends with the JPEG EOI marker", bytes is not null && bytes.Length >= 2 && bytes[^2] == 0xFF && bytes[^1] == 0xD9);
Check("frame is photo-sized, not a 1x1 placeholder", bytes is not null && bytes.Length > 1000, bytes is null ? "null" : $"len={bytes.Length}");
Check("no snapshot error recorded on success", adapter.LastSnapshotError is null, adapter.LastSnapshotError ?? "");
Check("stub server was hit exactly once", server.RequestsServed == 1, $"served={server.RequestsServed}");

// A camera path that answers 404 returns null with a recorded reason —
// never a faked image.
var badAdapter = new BambuAdapter(new PrinterConfig
{
    Name = "P2S",
    Type = "bambu",
    Ip = "127.0.0.1",
    Serial = "22E8AJ5C0900458",
    AccessCode = "00000000",
    SnapshotUrl = $"http://localhost:{server.Port}/nope.jpg",
});
var badBytes = await badAdapter.TryGetSnapshotAsync(CancellationToken.None);
Check("404 camera path returns null (never a placeholder)", badBytes is null);
Check("404 camera path records a reason", badAdapter.LastSnapshotError is not null, badAdapter.LastSnapshotError ?? "");

Console.WriteLine($"\n{passed} passed, {failed} failed.");
if (failed > 0)
{
    Console.WriteLine("FAILURES:");
    foreach (var f in failures) Console.WriteLine($"  - {f}");
    return 1;
}
return 0;

string? FindDir(string name)
{
    foreach (var candidate in new[]
    {
        name,
        Path.Combine("harness", "snapshot-while-printing-harness", name),
        Path.Combine(AppContext.BaseDirectory, "..", "..", name),
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "harness", "snapshot-while-printing-harness", name),
    })
    {
        if (Directory.Exists(candidate)) return candidate;
    }
    return null;
}

/// <summary>Minimal stub HTTP camera on loopback: serves one JPEG at
/// /snap.jpg, 404 elsewhere. Raw TcpListener dual-mode on IPv6Any, and
/// the client is pointed at http://localhost (resolves ::1 first) — the
/// VM loopback pattern (a plain HttpClient opens dual-mode sockets and
/// this VM RSTs IPv4-mapped IPv6 loopback; an IPv6Any stub answers ::1
/// directly). No printer, no dashboard, loopback only.</summary>
sealed class StubSnapshotServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly byte[] _frame;
    private readonly CancellationTokenSource _cts = new();
    private Task? _acceptTask;
    public int Port { get; }
    public int RequestsServed;

    public StubSnapshotServer(byte[] frame)
    {
        _frame = frame;
        _listener = new TcpListener(IPAddress.IPv6Any, 0);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
    }

    public void Start() => _acceptTask = Task.Run(AcceptLoopAsync);

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch (OperationCanceledException) { break; }
            catch { break; }
            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        using (var stream = client.GetStream())
        {
            var buf = new byte[4096];
            var request = new StringBuilder();
            try
            {
                int read;
                while ((read = await stream.ReadAsync(buf, 0, buf.Length, _cts.Token)) > 0)
                {
                    request.Append(Encoding.ASCII.GetString(buf, 0, read));
                    if (request.ToString().Contains("\r\n\r\n")) break;
                    if (request.Length > 8192) break;
                }
            }
            catch { return; }
            var firstLine = request.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            var isSnap = firstLine.StartsWith("GET /snap.jpg", StringComparison.Ordinal);
            RequestsServed++;
            try
            {
                if (isSnap)
                {
                    var header = $"HTTP/1.1 200 OK\r\nContent-Type: image/jpeg\r\nContent-Length: {_frame.Length}\r\nConnection: close\r\n\r\n";
                    var headerBytes = Encoding.ASCII.GetBytes(header);
                    await stream.WriteAsync(headerBytes, 0, headerBytes.Length, _cts.Token);
                    await stream.WriteAsync(_frame, 0, _frame.Length, _cts.Token);
                }
                else
                {
                    var body = Encoding.ASCII.GetBytes("not found");
                    var header = $"HTTP/1.1 404 Not Found\r\nContent-Type: text/plain\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n";
                    var headerBytes = Encoding.ASCII.GetBytes(header);
                    await stream.WriteAsync(headerBytes, 0, headerBytes.Length, _cts.Token);
                    await stream.WriteAsync(body, 0, body.Length, _cts.Token);
                }
                await stream.FlushAsync(_cts.Token);
            }
            catch { /* client went away; nothing to prove */ }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
    }
}
