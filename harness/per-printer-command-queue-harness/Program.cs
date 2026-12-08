// per-printer-command-queue-harness — tests for the 2026.1207.2213-per-printer-command-queue bridge build.
//
// Marlena's rule (Dec 7, 2026 22:02 EST): the system must queue requests
// that have to wait for each other, never silently drop one. Within one
// poll tick the bridge used to run every farm control SEQUENTIALLY in a
// single foreach, so a slow command to one printer delayed a command to
// a different printer in the same tick. The fix groups the tick's
// controls by their RESOLVED printer (serial first, then name, then IP
// — the same identity order ResolveControlAdapter uses) and runs ONE
// task per printer group, awaiting all groups: same-printer commands
// still serialize IN ORDER inside their group; different-printer
// commands proceed in parallel and are never blocked by each other.
//
// This harness drives the REAL FarmPoller.PollControlsAsync (private,
// via reflection) against a stub dashboard (raw TcpListener, IPv6Any
// dual-mode — the VM loopback pattern) and two stub Moonraker printers
// (Snapmaker adapters pointed at localhost with per-printer ports).
// The queue logic is adapter-agnostic, so the Snapmaker stubs stand in
// for any two farm printers; `lights` / `lights_off` genuinely execute
// (SET_LED reaches the stub Moonraker and answers 2xx), `ams_dry_stop`
// exercises the real refusal path (Bambu-only, refused on a Snapmaker
// with a reason), and an unknown-printer intent exercises the
// no-matching-printer refusal. No real printer, no real dashboard.
//
// Pins:
//   * Two simultaneous `lights` to DIFFERENT printers: both SET_LEDs
//     arrive (both executed), both control-reports arrive ok=true,
//     and the two report POSTs overlap in flight (max concurrent
//     reports == 2) — the slow command to printer A never blocks
//     printer B. The SET_LEDs arrive within ~one delay of each other,
//     not one delay apart.
//   * Two commands to the SAME printer (`lights` then `lights_off`):
//     SET_LED WHITE=1 arrives before WHITE=0 (poll order kept), both
//     reports ok=true, and the reports never overlap (max concurrent
//     == 1) — same-printer commands serialize.
//   * Mixed identity, same printer (serial on one intent, name on the
//     other): both intents land in the ONE group for that printer —
//     order kept, reports never overlap. Serial-first resolution is
//     what groups them; a name-only grouping would have split them.
//   * Failing commands are logged AND reported with a reason, never
//     silent: `ams_dry_stop` on a non-Bambu adapter and a `lights`
//     for an unknown printer each produce an ok=false report carrying
//     the reason, and the bridge log carries the matching refusal
//     lines.
//   * `install_slicers` / `scan_now` still take the machine-level
//     background path: they are NOT grouped by printer and do not
//     block the printer groups (a scan_now in the same tick as two
//     lights does not delay either light).
//
// RUN (from the bridge-machine-update dir):
//   ~/.dotnet/dotnet build -c Release src/C3DBridge/C3DBridge.csproj
//   ~/.dotnet/dotnet run -c Release --project harness/per-printer-command-queue-harness/per-printer-command-queue-harness.csproj
// Exit code 0 = all pass. No printer, no dashboard, no network beyond loopback.

using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using C3DBridge;

internal static class PerPrinterCommandQueueHarness
{
    private static int _pass;
    private static int _fail;
    private static readonly List<string> _failures = new();

    private static void Check(bool ok, string name)
    {
        if (ok) { _pass++; Console.WriteLine($"  PASS {name}"); }
        else { _fail++; _failures.Add(name); Console.WriteLine($"  FAIL {name}"); }
    }

    // ---- stub dashboard (farm/controls GET + farm/control-report POST) ----
    private sealed class StubDashboard : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        public int Port { get; }
        public string ControlsJson = """{"controls":[]}""";
        public int ReportDelayMs = 600;
        public sealed record Report(string PrinterIp, string Command, bool Ok, string Detail, DateTimeOffset At);
        private readonly List<Report> _reports = new();
        private readonly object _gate = new();
        private int _inFlight;
        public int MaxInFlight { get; private set; }
        public int ControlsHits;

        public StubDashboard()
        {
            _listener = new TcpListener(IPAddress.IPv6Any, 0);
            _listener.Server.DualMode = true;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptLoopAsync);
        }

        public IReadOnlyList<Report> Reports
        {
            get { lock (_gate) { return _reports.ToList(); } }
        }

        public void Reset()
        {
            lock (_gate) { _reports.Clear(); }
            MaxInFlight = 0;
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch { return; }
                _ = Task.Run(() => HandleAsync(client));
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using var _ = client;
            try
            {
                using var stream = client.GetStream();
                var (method, path, body) = await ReadRequestAsync(stream);
                string reply;
                if (method == "GET" && path.Contains("farm/controls", StringComparison.Ordinal))
                {
                    Interlocked.Increment(ref ControlsHits);
                    reply = ControlsJson;
                }
                else if (method == "POST" && path.Contains("farm/control-report", StringComparison.Ordinal))
                {
                    var now = DateTimeOffset.UtcNow;
                    var inFlight = Interlocked.Increment(ref _inFlight);
                    lock (_gate) { if (inFlight > MaxInFlight) MaxInFlight = inFlight; }
                    try
                    {
                        using var doc = JsonDocument.Parse(body);
                        var root = doc.RootElement;
                        lock (_gate)
                        {
                            _reports.Add(new Report(
                                root.TryGetProperty("printer_ip", out var ip) ? ip.GetString() ?? "" : "",
                                root.TryGetProperty("command", out var cmd) ? cmd.GetString() ?? "" : "",
                                root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True,
                                root.TryGetProperty("detail", out var det) ? det.GetString() ?? "" : "",
                                now));
                        }
                        // The slow leg that used to serialize the whole
                        // tick: while this report is in flight, a second
                        // printer's group must be able to report too.
                        await Task.Delay(ReportDelayMs, _cts.Token);
                    }
                    finally { Interlocked.Decrement(ref _inFlight); }
                    reply = """{"ok":true}""";
                }
                else
                {
                    reply = """{"error":"not found"}""";
                    var notFound = Encoding.UTF8.GetBytes(reply);
                    await stream.WriteAsync(Encoding.ASCII.GetBytes(
                        "HTTP/1.1 404 Not Found\r\nContent-Type: application/json\r\nContent-Length: " +
                        notFound.Length + "\r\nConnection: close\r\n\r\n"), _cts.Token);
                    await stream.WriteAsync(notFound, _cts.Token);
                    return;
                }
                var bytes = Encoding.UTF8.GetBytes(reply);
                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                    bytes.Length + "\r\nConnection: close\r\n\r\n"), _cts.Token);
                await stream.WriteAsync(bytes, _cts.Token);
            }
            catch
            {
                // A stub failure is a test failure only if an assertion
                // observes it (missing hit / wrong value), never a crash.
            }
        }

        private async Task<(string Method, string Path, string Body)> ReadRequestAsync(NetworkStream stream)
        {
            var buf = new byte[8192];
            var sb = new StringBuilder();
            while (!sb.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
            {
                var n = await stream.ReadAsync(buf, _cts.Token);
                if (n == 0) return ("", "", "");
                sb.Append(Encoding.ASCII.GetString(buf, 0, n));
                if (sb.Length > 65536) return ("", "", "");
            }
            var text = sb.ToString();
            var headEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            var head = text[..headEnd];
            var firstLine = head.Split("\r\n", StringSplitOptions.None)[0].Split(' ');
            var method = firstLine.ElementAtOrDefault(0) ?? "";
            var path = firstLine.ElementAtOrDefault(1) ?? "";
            var contentLength = 0;
            foreach (var line in head.Split("\r\n", StringSplitOptions.None).Skip(1))
            {
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(line["Content-Length:".Length..].Trim(), out var len)) contentLength = len;
            }
            var bodyBytes = Encoding.ASCII.GetBytes(text[(headEnd + 4)..]);
            if (head.Contains("Expect: 100-continue", StringComparison.OrdinalIgnoreCase))
                await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n"), _cts.Token);
            var body = new List<byte>(bodyBytes);
            while (body.Count < contentLength)
            {
                var n = await stream.ReadAsync(buf, _cts.Token);
                if (n == 0) break;
                body.AddRange(buf.Take(n));
            }
            return (method, path, Encoding.UTF8.GetString(body.Take(contentLength).ToArray()));
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            _cts.Dispose();
        }
    }

    // ---- stub Moonraker (one per stub printer) ----
    private sealed class StubMoonraker : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        public int Port { get; }
        public int ScriptDelayMs = 600;
        public sealed record Script(string Body, DateTimeOffset At);
        private readonly List<Script> _scripts = new();
        private readonly object _gate = new();

        public StubMoonraker()
        {
            _listener = new TcpListener(IPAddress.IPv6Any, 0);
            _listener.Server.DualMode = true;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(AcceptLoopAsync);
        }

        public IReadOnlyList<Script> Scripts
        {
            get { lock (_gate) { return _scripts.ToList(); } }
        }

        public void Reset()
        {
            lock (_gate) { _scripts.Clear(); }
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
                catch { return; }
                _ = Task.Run(() => HandleAsync(client));
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using var _ = client;
            try
            {
                using var stream = client.GetStream();
                var buf = new byte[8192];
                var sb = new StringBuilder();
                while (!sb.ToString().Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    var n = await stream.ReadAsync(buf, _cts.Token);
                    if (n == 0) return;
                    sb.Append(Encoding.ASCII.GetString(buf, 0, n));
                    if (sb.Length > 65536) return;
                }
                var text = sb.ToString();
                var headEnd = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                var head = text[..headEnd];
                var firstLine = head.Split("\r\n", StringSplitOptions.None)[0].Split(' ');
                var method = firstLine.ElementAtOrDefault(0) ?? "";
                var path = firstLine.ElementAtOrDefault(1) ?? "";
                var contentLength = 0;
                foreach (var line in head.Split("\r\n", StringSplitOptions.None).Skip(1))
                {
                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(line["Content-Length:".Length..].Trim(), out var len)) contentLength = len;
                }
                var bodyBytes = Encoding.ASCII.GetBytes(text[(headEnd + 4)..]);
                if (head.Contains("Expect: 100-continue", StringComparison.OrdinalIgnoreCase))
                    await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n"), _cts.Token);
                var body = new List<byte>(bodyBytes);
                while (body.Count < contentLength)
                {
                    var n = await stream.ReadAsync(buf, _cts.Token);
                    if (n == 0) break;
                    body.AddRange(buf.Take(n));
                }
                var bodyText = Encoding.UTF8.GetString(body.Take(contentLength).ToArray());
                string reply;
                if (method == "POST" && path.Contains("/printer/gcode/script", StringComparison.Ordinal))
                {
                    lock (_gate) { _scripts.Add(new Script(bodyText, DateTimeOffset.UtcNow)); }
                    // The slow leg on the printer side: a second
                    // printer's group must not wait for this one.
                    await Task.Delay(ScriptDelayMs, _cts.Token);
                    reply = """{"result":"ok"}""";
                }
                else
                {
                    reply = """{"result":{}}""";
                }
                var bytes = Encoding.UTF8.GetBytes(reply);
                await stream.WriteAsync(Encoding.ASCII.GetBytes(
                    "HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                    bytes.Length + "\r\nConnection: close\r\n\r\n"), _cts.Token);
                await stream.WriteAsync(bytes, _cts.Token);
            }
            catch
            {
                // A stub failure is a test failure only if an assertion
                // observes it (missing hit / wrong value), never a crash.
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            _cts.Dispose();
        }
    }

    private static async Task<int> Main()
    {
        Console.WriteLine("per-printer-command-queue harness — 2026.1207.2213-per-printer-command-queue");
        var version = (string)typeof(Program).GetField("Version", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
        Check(version == "2026.1207.2213-per-printer-command-queue",
            $"version is 2026.1207.2213-per-printer-command-queue (got {version})");

        // The bridge log lands in this process's base directory
        // (Config.AppDir); start clean so the refusal lines below
        // are attributable to this run.
        try { if (File.Exists(Config.LogPath)) File.Delete(Config.LogPath); } catch { /* best effort */ }

        using var dashboard = new StubDashboard();
        using var moonA = new StubMoonraker();
        using var moonB = new StubMoonraker();
        var client = new DashboardClient($"http://localhost:{dashboard.Port}", "harness", "test-key");
        var registry = new PrinterRegistry(new[]
        {
            new PrinterConfig { Name = "StubA", Type = "snapmaker", Ip = "localhost", Port = moonA.Port, Serial = "STUB-A-SERIAL" },
            new PrinterConfig { Name = "StubB", Type = "snapmaker", Ip = "localhost", Port = moonB.Port, Serial = "STUB-B-SERIAL" },
        });
        var poller = new FarmPoller(client, registry, new BridgeConfig(), new ErrorReporter(client));
        var pollControls = typeof(FarmPoller).GetMethod("PollControlsAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;

        async Task RunTickAsync()
        {
            var task = (Task)pollControls.Invoke(poller, new object[] { CancellationToken.None })!;
            await task;
        }

        static string Controls(params string[] controls) =>
            "{\"controls\":[" + string.Join(",", controls) + "]}";
        static string Light(string name, string ip) =>
            $$"""{"printer_ip":"{{ip}}","printer_name":"{{name}}","command":"lights"}""";
        static string LightOff(string name, string ip) =>
            $$"""{"printer_ip":"{{ip}}","printer_name":"{{name}}","command":"lights_off"}""";

        // ---- 1. two simultaneous stops/lights to DIFFERENT printers ----
        Console.WriteLine("Different printers, one tick (both executed, in parallel):");
        dashboard.ControlsJson = Controls(Light("StubA", "10.0.0.201"), Light("StubB", "10.0.0.202"));
        dashboard.Reset(); moonA.Reset(); moonB.Reset();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await RunTickAsync();
        sw.Stop();
        Check(moonA.Scripts.Count == 1 && moonA.Scripts[0].Body.Contains("SET_LED LED=cavity_led WHITE=1"),
            "different printers: StubA got its SET_LED (WHITE=1)");
        Check(moonB.Scripts.Count == 1 && moonB.Scripts[0].Body.Contains("SET_LED LED=cavity_led WHITE=1"),
            "different printers: StubB got its SET_LED (WHITE=1)");
        Check(dashboard.Reports.Count == 2 && dashboard.Reports.All(r => r.Ok && r.Command == "lights"),
            "different printers: both controls reported ok=true");
        var scriptGap = Math.Abs((moonA.Scripts[0].At - moonB.Scripts[0].At).TotalMilliseconds);
        Check(scriptGap < 400,
            $"different printers: SET_LEDs arrived {scriptGap:F0}ms apart (< 400ms — parallel, not one delay apart)");
        Check(dashboard.MaxInFlight == 2,
            $"different printers: report POSTs overlapped in flight (max concurrent == 2, got {dashboard.MaxInFlight})");
        Check(sw.Elapsed < TimeSpan.FromSeconds(2.2),
            $"different printers: tick took {sw.Elapsed.TotalSeconds:F2}s (< 2.2s — a sequential tick would take ~2.4s)");

        // ---- 2. two commands to the SAME printer, in order ----
        Console.WriteLine("Same printer, one tick (serialized in poll order):");
        dashboard.ControlsJson = Controls(Light("StubA", "10.0.0.201"), LightOff("StubA", "10.0.0.201"));
        dashboard.Reset(); moonA.Reset(); moonB.Reset();
        await RunTickAsync();
        Check(moonA.Scripts.Count == 2 &&
            moonA.Scripts[0].Body.Contains("WHITE=1") && moonA.Scripts[1].Body.Contains("WHITE=0"),
            "same printer: WHITE=1 arrived before WHITE=0 (poll order kept)");
        Check(moonB.Scripts.Count == 0, "same printer: StubB got nothing");
        Check(dashboard.Reports.Count == 2 && dashboard.Reports.All(r => r.Ok) &&
            dashboard.Reports[0].Command == "lights" && dashboard.Reports[1].Command == "lights_off",
            "same printer: both reported ok=true, in order (lights, then lights_off)");
        Check(dashboard.MaxInFlight == 1,
            $"same printer: report POSTs never overlapped (max concurrent == 1, got {dashboard.MaxInFlight})");
        var sameGap = (moonA.Scripts[1].At - moonA.Scripts[0].At).TotalMilliseconds;
        Check(sameGap > 800,
            $"same printer: second SET_LED arrived {sameGap:F0}ms after the first (> 800ms — serialized behind the first command + its report)");

        // ---- 3. mixed identity, same printer (serial + name) ----
        Console.WriteLine("Mixed identity, same printer (serial + name -> one group):");
        dashboard.ControlsJson = Controls(
            """{"printer_ip":"10.0.0.99","printer_name":"WrongName","printer_serial":"STUB-A-SERIAL","command":"lights"}""",
            Light("StubA", "10.0.0.201").Replace("\"lights\"", "\"lights_off\""));
        dashboard.Reset(); moonA.Reset(); moonB.Reset();
        await RunTickAsync();
        Check(moonA.Scripts.Count == 2 &&
            moonA.Scripts[0].Body.Contains("WHITE=1") && moonA.Scripts[1].Body.Contains("WHITE=0"),
            "mixed identity: serial-resolved lights ran first, name-resolved lights_off second (one group, order kept)");
        Check(dashboard.Reports.Count == 2 && dashboard.Reports.All(r => r.Ok),
            "mixed identity: both reported ok=true (the serial intent was accepted by identity, not refused as IP-only)");
        Check(dashboard.MaxInFlight == 1,
            $"mixed identity: report POSTs never overlapped (max concurrent == 1, got {dashboard.MaxInFlight} — one group, not two)");

        // ---- 4. failing commands: logged AND reported, never silent ----
        Console.WriteLine("Failing commands (logged + reported with reason):");
        dashboard.ControlsJson = Controls(
            """{"printer_ip":"10.0.0.201","printer_name":"StubA","command":"ams_dry_stop"}""",
            Light("Ghost", "10.0.0.99"));
        dashboard.Reset(); moonA.Reset(); moonB.Reset();
        await RunTickAsync();
        Check(moonA.Scripts.Count == 0 && moonB.Scripts.Count == 0,
            "failing commands: no printer received a command (both refused before execution)");
        Check(dashboard.Reports.Count == 2 && dashboard.Reports.All(r => !r.Ok),
            "failing commands: both reported ok=false");
        var dryReport = dashboard.Reports.FirstOrDefault(r => r.Command == "ams_dry_stop");
        Check(dryReport is not null && dryReport.Detail.Contains("only supported on Bambu"),
            "failing commands: ams_dry_stop report carries the reason ('only supported on Bambu')");
        var ghostReport = dashboard.Reports.FirstOrDefault(r => r.Command == "lights");
        Check(ghostReport is not null && ghostReport.Detail == "No matching printer configured on this bridge.",
            "failing commands: unknown-printer lights report carries the reason ('No matching printer configured on this bridge.')");
        var log = File.Exists(Config.LogPath) ? await File.ReadAllTextAsync(Config.LogPath) : "";
        Check(log.Contains("[farm] Control 'ams_dry_stop' for StubA not executed: AMS drying is only supported on Bambu printers with a heated AMS."),
            "failing commands: bridge log carries the ams_dry_stop refusal line");
        Check(log.Contains("[farm] Control 'lights' for 'Ghost' / 10.0.0.99 has no matching printer on this bridge."),
            "failing commands: bridge log carries the unknown-printer refusal line");

        // ---- 5. machine-level commands do not block printer groups ----
        Console.WriteLine("Machine-level command in the same tick (scan_now does not block lights):");
        dashboard.ControlsJson = Controls(
            """{"printer_ip":"","printer_name":"","command":"scan_now"}""",
            Light("StubA", "10.0.0.201"), Light("StubB", "10.0.0.202"));
        dashboard.Reset(); moonA.Reset(); moonB.Reset();
        sw.Restart();
        await RunTickAsync();
        sw.Stop();
        Check(moonA.Scripts.Count == 1 && moonB.Scripts.Count == 1,
            "machine-level: both lights still executed with a scan_now in the same tick");
        Check(dashboard.Reports.Count(r => r.Command == "lights" && r.Ok) == 2,
            "machine-level: both lights reported ok=true (scan_now reports on its own background task — its 'discovery unavailable' report may also land, and is not counted here)");
        Check(sw.Elapsed < TimeSpan.FromSeconds(2.2),
            $"machine-level: tick took {sw.Elapsed.TotalSeconds:F2}s (< 2.2s — the ~10s scan never stalls the tick)");

        Console.WriteLine(_fail == 0 ? $"ALL {_pass} CHECKS PASSED" : $"{_fail} FAILURES:\n  - {string.Join("\n  - ", _failures)}");
        return _fail == 0 ? 0 : 1;
    }
}
