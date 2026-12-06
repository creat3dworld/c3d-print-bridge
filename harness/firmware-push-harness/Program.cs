// firmware-push-harness — tests for the bridge half of
// dashboard firmware push (2026.1206.1809-firmware-push,
// Marlena Dec 6, 2026). Contract:
// ~/workspace/goals/shipping-dashboard-with-auto-rate-shopping/
// hidden_files/firmware-push-contract-2026-12-06.md
//
// RUN (from the bridge-machine-update dir):
//   ~/.dotnet/dotnet build -c Release src/C3DBridge/C3DBridge.csproj
//   ~/.dotnet/dotnet run -c Release --project harness/firmware-push-harness/firmware-push-harness.csproj
// Exit code 0 = all pass (skips listed, never silent).
// No printer, no dashboard, no outside network: the U1 is a
// local stub Moonraker (port 17125) + stub firmware-config
// (port 80 — needs root to bind; when it cannot bind, the
// port-80 tests SKIP loudly and the rest still run). SSH is a
// fake session/factory; the POST transport is driven by
// scripted HttpResponseMessages.
//
// What is pinned here:
//   - gates: idle-only, mid-print refusal, paused refusal,
//     assigned-job refusal, bridge-mid-update refusal,
//     already-running refusal (and the refusal must NOT
//     clobber the in-flight push's state);
//   - eligibility: paxx only — stock firmware refused,
//     unknown version refused, never guessed;
//   - validation: URL shape, SHA-256 shape, size >= 50 MB,
//     size must equal firmware_size when given;
//   - POST transport (Paxx's own /api/upgrade/url): stop
//     token, ERROR line, stream ended without token,
//     connection lost before vs after the token, HEAD
//     size mismatch (blocks), HEAD failure (never blocks);
//   - SSH transport: unreachable, auth failure, host-key
//     mismatch (TOFU pin + refusal), download failure,
//     size mismatch, checksum mismatch, systemUpgrade
//     failure, dropped before vs after the token, and the
//     exact commands (curl to /userdata/fw_push.bin,
//     systemUpgrade.sh upgrade all ...);
//   - verify: done ONLY on version match after the reboot,
//     mismatch and never-comes-back both fail with the
//     actual version / plain words;
//   - probe: SSH reachability + error reported per printer,
//     cached 10 min, key mismatch reported plainly.
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using C3DBridge;
using C3DBridge.Printers;
using Renci.SshNet.Common;

internal static class FirmwarePushHarness
{
    private static int _passed;
    private static int _failed;
    private static int _skipped;
    private static readonly List<string> _failures = new();

    private static void Check(bool ok, string name, string detail = "")
    {
        if (ok) { _passed++; Console.WriteLine($"  PASS {name}"); }
        else { _failed++; _failures.Add(name + (detail.Length > 0 ? " — " + detail : "")); Console.WriteLine($"  FAIL {name}{(detail.Length > 0 ? " — " + detail : "")}"); }
    }

    private static void Skip(string name, string why)
    {
        _skipped++;
        Console.WriteLine($"  SKIP {name} — {why}");
    }

    // ---- reflection seams (internal statics, same pattern as
    // the queue-clearing harness) ----
    private static readonly Type Svc = typeof(FirmwarePushService);

    private static object? CallStatic(string name, params object?[] args)
    {
        var m = Svc.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            ?? throw new InvalidOperationException("no method " + name);
        return m.Invoke(null, args);
    }

    private static void SetStatic(string name, object value)
    {
        var f = Svc.GetField(name, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            ?? throw new InvalidOperationException("no field " + name);
        f.SetValue(null, value);
    }

    private static bool CallBool(string name, params object?[] args) => (bool)CallStatic(name, args)!;
    private static string CallString(string name, params object?[] args) => (string)CallStatic(name, args)!;

    // ---- fakes ----

    /// <summary>A scripted transport: returns the canned
    /// result, records the phases it was told to report and
    /// whether it ran at all. An optional hook runs inside
    /// RunAsync (e.g. to flip the stub printer's version, as
    /// a reboot into the new firmware would).</summary>
    private sealed class FakeTransport : IFirmwarePushTransport
    {
        public PushRunResult Result;
        public List<string> Phases = new();
        public int Runs;
        public Func<Task>? Hook;
        public FakeTransport(PushRunResult result) => Result = result;
        public async Task<PushRunResult> RunAsync(string firmwareUrl, long? expectedSize, string? expectedSha256, Func<string, Task> onPhase, CancellationToken ct)
        {
            Runs++;
            if (Hook is not null) await Hook();
            // The real transports call onPhase per phase; the
            // fake reports the phase the canned result implies
            // so the service's phase handling is exercised.
            if (Result.Outcome == PushOutcome.Installed)
            {
                await onPhase("downloading");
                Phases.Add("downloading");
                await onPhase("installing");
                Phases.Add("installing");
            }
            return Result;
        }
    }

    private sealed class FakeSshSession : ISshSession
    {
        public List<string> Commands = new();
        public Func<string, (int ExitCode, string Stdout, string Stderr)>? CommandScript;
        public Func<string, Action<string>, (int ExitCode, bool ConnectionDropped)>? StreamScript;
        public void Dispose() { }
        public Task<(int ExitCode, string Stdout, string Stderr)> RunCommandAsync(string command, CancellationToken ct)
        {
            Commands.Add(command);
            var r = CommandScript is not null ? CommandScript(command) : (0, "", "");
            return Task.FromResult(r);
        }
        public Task<(int ExitCode, bool ConnectionDropped)> RunStreamingAsync(string command, Action<string> onLine, CancellationToken ct)
        {
            Commands.Add(command);
            var r = StreamScript is not null ? StreamScript(command, onLine) : (0, false);
            return Task.FromResult(r);
        }
    }

    private sealed class FakeSshFactory : ISshSessionFactory
    {
        public FakeSshSession Session = new();
        public Exception? ThrowOnConnect;
        public string Fingerprint = "SHA256:fake-fingerprint-1";
        public int ConnectCalls;
        public List<string> PasswordsSeen = new();
        public ISshSession Connect(string host, int port, string username, string password, TimeSpan connectTimeout, Func<string, bool> hostKeyReceived, CancellationToken ct)
        {
            ConnectCalls++;
            PasswordsSeen.Add(password);
            if (ThrowOnConnect is not null) throw ThrowOnConnect;
            if (!hostKeyReceived(Fingerprint))
                throw new SshConnectionException("Host key verification failed.");
            return Session;
        }
    }

    /// <summary>A stream that yields its prefix bytes, then
    /// throws IOException — a connection lost mid-stream.</summary>
    private sealed class ThrowingStream : Stream
    {
        private readonly byte[] _prefix;
        private int _pos;
        private bool _thrown;
        public ThrowingStream(string prefix) => _prefix = Encoding.UTF8.GetBytes(prefix);
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos < _prefix.Length)
            {
                int n = Math.Min(count, _prefix.Length - _pos);
                Array.Copy(_prefix, _pos, buffer, offset, n);
                _pos += n;
                return n;
            }
            if (_thrown) return 0;
            _thrown = true;
            throw new IOException("simulated connection drop");
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static HttpResponseMessage StreamResponse(string text)
        => new(HttpStatusCode.OK) { Content = new StringContent(text) };

    private static HttpResponseMessage ThrowingResponse(string prefix)
        => new(HttpStatusCode.OK) { Content = new StreamContent(new ThrowingStream(prefix)) };

    // ---- stub printer (Moonraker on 17125, firmware-config on 80) ----
    //
    // Raw TcpListener, dual-mode on IPv6Any: the VM RSTs
    // IPv4-mapped IPv6 loopback on .NET HttpClient, so the
    // stub listens dual-mode and the adapter points at the
    // literal 127.0.0.1 (see AGENTS.md "VM .NET loopback
    // quirk"). One request per connection (Connection: close).

    private sealed record StubRequest(string Method, string Path, Dictionary<string, string> Headers, string Body);

    private sealed class StubServer
    {
        private readonly int _port;
        private readonly Func<StubRequest, (int Status, string ContentType, string Body)> _handler;
        private TcpListener? _listener;
        private CancellationTokenSource? _cts;
        public List<StubRequest> Requests = new();
        public bool Started { get; private set; }
        public StubServer(int port, Func<StubRequest, (int, string, string)> handler) { _port = port; _handler = handler; }
        public bool Start()
        {
            try
            {
                _listener = new TcpListener(IPAddress.IPv6Any, _port);
                _listener.Server.DualMode = true;
                _listener.Start();
                _cts = new CancellationTokenSource();
                _ = AcceptLoopAsync(_cts.Token);
                Started = true;
                return true;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"  (stub on :{_port} did not start: {ex.Message})");
                return false;
            }
        }
        public void Stop()
        {
            try { _cts?.Cancel(); } catch { }
            try { _listener?.Stop(); } catch { }
            Started = false;
        }
        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener!.AcceptTcpClientAsync(ct); }
                catch { return; }
                _ = HandleAsync(client, ct);
            }
        }
        private async Task HandleAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            using (var stream = client.GetStream())
            using (var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true))
            {
                string? line = await reader.ReadLineAsync(ct);
                if (line is null) return;
                var parts = line.Split(' ');
                if (parts.Length < 2) return;
                var method = parts[0];
                var path = parts[1];
                var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                string? h;
                while ((h = await reader.ReadLineAsync(ct)) is not null && h.Length > 0)
                {
                    int colon = h.IndexOf(':');
                    if (colon > 0) headers[h[..colon].Trim()] = h[(colon + 1)..].Trim();
                }
                string body = "";
                if (headers.TryGetValue("Content-Length", out var cl) && int.TryParse(cl, out var len) && len > 0)
                {
                    var buf = new char[len];
                    int read = 0;
                    while (read < len)
                    {
                        int n = await reader.ReadAsync(buf.AsMemory(read, len - read), ct);
                        if (n == 0) break;
                        read += n;
                    }
                    body = new string(buf, 0, read);
                }
                var req = new StubRequest(method, path, headers, body);
                lock (Requests) Requests.Add(req);
                (int status, string contentType, string respBody) = _handler(req);
                var bytes = Encoding.UTF8.GetBytes(respBody);
                string reason = status switch { 200 => "OK", 401 => "Unauthorized", 404 => "Not Found", _ => "OK" };
                var head = Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 {status} {reason}\r\nContent-Type: {contentType}\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(head, ct);
                await stream.WriteAsync(bytes, ct);
                await stream.FlushAsync(ct);
            }
        }
    }

    // The stub printer's mutable state: what Moonraker and the
    // firmware-config service report. Tests flip these to
    // simulate printing / a new firmware / a reboot.
    private sealed class StubPrinter
    {
        public string MoonrakerState = "standby";
        public string SoftwareVersion = "2.1.2.159_20260101";
        public string BuildVersion = "2.1.2-paxx12-develop-8e851cf";
        public string BaseVersion = "2.1.2";
        public bool FirmwareConfigSectionsJson; // true = real Paxx shape (sections), forces the HTML fallback
        public bool FirmwareConfigDown; // true = /api/status + page 404 (version unreadable)
        public int UpgradeStatus = 200;
        public string UpgradeBody = "=== Upgrade Started ===\nDownloading upgrade...\nStarting upgrade (244 MB)...\nupgrade soc finish, prepare to reboot\n\nSUCCESS: Completed successfully.\n";
    }

    private const string TargetVersion = "2.1.2-paxx12-develop-8e851cf";
    private const string TargetUrl = "https://github.com/paxx12-snapmaker-u1/SnapmakerU1-Extended-Firmware/releases/download/rolling/U1_extended_2.1.2-paxx12-develop-8e851cf_upgrade.bin";
    private const string TargetAfcUrl = "https://github.com/paxx12-snapmaker-u1/SnapmakerU1-Extended-Firmware/releases/download/rolling/U1_extended-afc_2.1.2-paxx12-develop-8e851cf_upgrade.bin";
    private const string TargetSha = "2b82a0712b03b11009a29c1e1625af2d48acf68a0b2e7d481fdef93328cd0605";
    private const long TargetSize = 256363050;

    private static BridgeConfig TestConfig(string? hostKey = null) => new()
    {
        DashboardBaseUrl = "https://example.invalid",
        BridgeName = "firmware-push-harness",
        Printers = new List<PrinterConfig>
        {
            // Ip "localhost" (not the literal 127.0.0.1): the
            // VM RSTs IPv4-mapped IPv6 loopback on .NET
            // HttpClient, so the adapter must resolve ::1 and
            // reach the dual-mode stub (AGENTS.md quirk).
            new() { Name = "U1", Type = "snapmaker", Ip = "localhost", Port = 17125, FirmwareSshHostKey = hostKey },
        },
    };

    private static SnapmakerAdapter TestAdapter() =>
        new(new PrinterConfig { Name = "U1", Type = "snapmaker", Ip = "localhost", Port = 17125 });

    private static FirmwarePushRequest TestRequest(string url = TargetUrl, string version = TargetVersion, string? sha = TargetSha, long? size = TargetSize, string profile = "extended", string channel = "develop", string model = "snapmaker-u1", string rollout = "rollout-1") =>
        new("127.0.0.1", "U1", url, version, sha, size, profile, channel, rollout, model);

    private sealed class ReportSink
    {
        public List<(string Ip, string Status, string Detail, string? RolloutId)> Reports = new();
        public Task Handle(string ip, string status, string detail, string? rolloutId, CancellationToken ct)
        {
            Reports.Add((ip, status, detail, rolloutId));
            return Task.CompletedTask;
        }
        public bool Saw(string status) => Reports.Any(r => r.Status == status);
        public string? DetailOf(string status) => Reports.FirstOrDefault(r => r.Status == status).Detail;
    }

    private static FirmwarePushService ServiceFor(ReportSink sink, FakeSshFactory ssh, Func<string, string, string?>? assigned = null, Func<bool>? updating = null,
        Func<SnapmakerAdapter, FirmwarePushRequest, IFirmwarePushTransport>? post = null,
        Func<SnapmakerAdapter, FirmwarePushRequest, IFirmwarePushTransport>? sshT = null, BridgeConfig? config = null) =>
        new(config ?? TestConfig(), sink.Handle, assigned ?? ((_, _) => null), updating ?? (() => false), ssh, post, sshT);

    // ---- pure helpers ----
    private static void TestHelpers()
    {
        Console.WriteLine("helpers");
        Check(CallString("ShellQuote", "plain") == "'plain'", "ShellQuote wraps plain");
        Check(CallString("ShellQuote", "a'b") == "'a'\\''b'", "ShellQuote escapes a quote", CallString("ShellQuote", "a'b"));
        Check(CallBool("IsValidFirmwareUrl", TargetUrl), "IsValidFirmwareUrl accepts https .bin");
        Check(CallBool("IsValidFirmwareUrl", "http://10.0.0.5/fw.bin"), "IsValidFirmwareUrl accepts http");
        Check(!CallBool("IsValidFirmwareUrl", "ftp://x/fw.bin"), "IsValidFirmwareUrl rejects ftp");
        Check(!CallBool("IsValidFirmwareUrl", "fw.bin"), "IsValidFirmwareUrl rejects relative");
        Check(!CallBool("IsValidFirmwareUrl", ""), "IsValidFirmwareUrl rejects empty");
        Check(CallBool("IsValidSha256", TargetSha), "IsValidSha256 accepts 64 hex");
        Check(CallBool("IsValidSha256", TargetSha.ToUpperInvariant()), "IsValidSha256 accepts uppercase hex");
        Check(!CallBool("IsValidSha256", TargetSha[..63]), "IsValidSha256 rejects 63 chars");
        Check(!CallBool("IsValidSha256", new string('g', 64)), "IsValidSha256 rejects non-hex");
        Check(!CallBool("IsValidSha256", ""), "IsValidSha256 rejects empty");
        object?[] sizeArgs = { "256363050\n", null };
        Check((bool)CallStatic("TryParseSize", sizeArgs)! && (long)sizeArgs[1]! == 256363050, "TryParseSize parses a size line");
        object?[] badSize = { "not a number\n", null };
        Check(!(bool)CallStatic("TryParseSize", badSize)!, "TryParseSize rejects garbage");
        object?[] shaArgs = { TargetSha + "  /userdata/fw_push.bin\n", null };
        Check((bool)CallStatic("TryParseSha256", shaArgs)! && (string)shaArgs[1]! == TargetSha, "TryParseSha256 parses a sha256sum line");
        object?[] badSha = { "garbage\n", null };
        Check(!(bool)CallStatic("TryParseSha256", badSha)!, "TryParseSha256 rejects garbage");
        var paxx = new Dictionary<string, string> { ["build_version"] = TargetVersion };
        var (known1, isPaxx1) = ((bool, bool))CallStatic("ClassifyFirmware", "2.1.2.159_20260101", paxx)!;
        Check(known1 && isPaxx1, "ClassifyFirmware: paxx build_version is known + paxx");
        var (known2, isPaxx2) = ((bool, bool))CallStatic("ClassifyFirmware", "1.2.0.106_20260323113459", new Dictionary<string, string>())!;
        Check(known2 && !isPaxx2, "ClassifyFirmware: stock software_version is known + not paxx");
        var (known3, isPaxx3) = ((bool, bool))CallStatic("ClassifyFirmware", "", new Dictionary<string, string>())!;
        Check(!known3 && !isPaxx3, "ClassifyFirmware: nothing read is unknown");
        var (known4, isPaxx4) = ((bool, bool))CallStatic("ClassifyFirmware", "", new Dictionary<string, string> { ["build_version"] = "2.1.2-PAXX12-DEV" })!;
        Check(known4 && isPaxx4, "ClassifyFirmware: paxx match is case-insensitive");
        Check(CallString("VersionMatch", TargetVersion, "2.1.2.159_20260101", paxx) == TargetVersion, "VersionMatch: exact on build_version");
        Check(CallString("VersionMatch", "2.1.2.159_20260101", "2.1.2.159_20260101", new Dictionary<string, string>()) == "2.1.2.159_20260101", "VersionMatch: exact on software_version");
        var containing = new Dictionary<string, string> { ["note"] = "running 2.1.2-paxx12-develop-8e851cf now" };
        Check(CallString("VersionMatch", TargetVersion, "2.1.2.159_20260101", containing) == "running 2.1.2-paxx12-develop-8e851cf now", "VersionMatch: contains-match on a config value");
        Check(CallString("VersionMatch", TargetVersion, "2.1.2.159_20260101", new Dictionary<string, string>()) == "", "VersionMatch: no match is empty");
        Check(CallString("Trim", new string('x', 400)).Length == 300, "Trim caps at 300");
        Check(CallString("Tail", "abcdef", 3) == "def", "Tail keeps the last N chars");
        // 2026.1206.1810-firmware-compat-gate: the asset-name
        // parser (the file's own evidence about model /
        // profile / version) and the release-host check.
        object?[] asset1 = { "U1_extended_2.1.2-paxx12-develop-8e851cf_upgrade.bin", null, null };
        Check((bool)CallStatic("TryParsePaxxAssetName", asset1)! && (string)asset1[1]! == "extended" && (string)asset1[2]! == "2.1.2-paxx12-develop-8e851cf", "TryParsePaxxAssetName parses a develop extended asset");
        object?[] asset2 = { "U1_extended-afc_2.0.0-paxx12-24_upgrade.bin", null, null };
        Check((bool)CallStatic("TryParsePaxxAssetName", asset2)! && (string)asset2[1]! == "extended-afc" && (string)asset2[2]! == "2.0.0-paxx12-24", "TryParsePaxxAssetName parses a stable afc asset");
        object?[] asset3 = { "U1_extended-multiace_2.0.0-paxx12-24_upgrade.bin", null, null };
        Check((bool)CallStatic("TryParsePaxxAssetName", asset3)! && (string)asset3[1]! == "extended-multiace", "TryParsePaxxAssetName parses a multiace asset");
        object?[] assetBad1 = { "U1_custom_2.0.0-paxx12-24_upgrade.bin", null, null };
        Check(!(bool)CallStatic("TryParsePaxxAssetName", assetBad1)!, "TryParsePaxxAssetName rejects an unknown profile");
        object?[] assetBad2 = { "U1_extended_2.0.0-paxx12-24_upgrade.zip", null, null };
        Check(!(bool)CallStatic("TryParsePaxxAssetName", assetBad2)!, "TryParsePaxxAssetName rejects a non-.bin file");
        object?[] assetBad3 = { "X1_extended_2.0.0-paxx12-24_upgrade.bin", null, null };
        Check(!(bool)CallStatic("TryParsePaxxAssetName", assetBad3)!, "TryParsePaxxAssetName rejects a non-U1 model prefix");
        object?[] assetBad4 = { "", null, null };
        Check(!(bool)CallStatic("TryParsePaxxAssetName", assetBad4)!, "TryParsePaxxAssetName rejects an empty name");
        Check(CallBool("IsPaxxReleaseUrl", TargetUrl), "IsPaxxReleaseUrl accepts a Paxx release download");
        Check(!CallBool("IsPaxxReleaseUrl", "https://example.invalid/fw/U1_extended_2.1.2-paxx12-develop-8e851cf_upgrade.bin"), "IsPaxxReleaseUrl rejects another host with the same file name");
        Check(!CallBool("IsPaxxReleaseUrl", "https://github.com/paxx12-snapmaker-u1/SnapmakerU1-Extended-Firmware/releases/tag/rolling"), "IsPaxxReleaseUrl rejects a tag page (not a download)");
    }

    // ---- firmware-config POST transport (direct) ----
    private static async Task TestPostTransport()
    {
        Console.WriteLine("POST transport");
        const string url = TargetUrl;
        Func<string, Task> noop = _ => Task.CompletedTask;
        var phases = new List<string>();
        Func<string, Task> record = p => { phases.Add(p); return Task.CompletedTask; };

        // Stop token in the stream -> Installed, phases in order.
        var t1 = new FirmwareConfigPostTransport(
            (_, _) => Task.FromResult<(bool, string?, HttpResponseMessage?)>((true, null, StreamResponse(
                "=== Upgrade Started ===\nDownloading upgrade...\nStarting upgrade (244 MB)...\nupgrade soc finish, prepare to reboot\n\nSUCCESS: Completed successfully.\n"))),
            (_, _) => Task.FromResult<long?>(null));
        var r1 = await t1.RunAsync(url, TargetSize, TargetSha, record, CancellationToken.None);
        Check(r1.Outcome == PushOutcome.Installed, "POST: stop token -> Installed", r1.Detail);
        Check(phases.SequenceEqual(new[] { "downloading", "installing" }), "POST: phases downloading then installing", string.Join(",", phases));

        // ERROR line -> Failed, transport NOT unavailable (the
        // URL/payload is at fault, not the transport).
        var t2 = new FirmwareConfigPostTransport(
            (_, _) => Task.FromResult<(bool, string?, HttpResponseMessage?)>((true, null, StreamResponse("Downloading upgrade...\nERROR: download failed (404)\n"))),
            (_, _) => Task.FromResult<long?>(null));
        var r2 = await t2.RunAsync(url, TargetSize, TargetSha, noop, CancellationToken.None);
        Check(r2.Outcome == PushOutcome.Failed && !r2.TransportUnavailable && r2.Detail.Contains("download failed"), "POST: ERROR line -> Failed, not transport-unavailable", r2.Detail);

        // SUCCESS but no token -> EndedWithoutToken.
        var t3 = new FirmwareConfigPostTransport(
            (_, _) => Task.FromResult<(bool, string?, HttpResponseMessage?)>((true, null, StreamResponse("Downloading upgrade...\nSUCCESS: Completed successfully.\n"))),
            (_, _) => Task.FromResult<long?>(null));
        var r3 = await t3.RunAsync(url, TargetSize, TargetSha, noop, CancellationToken.None);
        Check(r3.Outcome == PushOutcome.EndedWithoutToken, "POST: SUCCESS without token -> EndedWithoutToken", r3.Detail);

        // Connection lost BEFORE the token -> failure.
        var t4 = new FirmwareConfigPostTransport(
            (_, _) => Task.FromResult<(bool, string?, HttpResponseMessage?)>((true, null, ThrowingResponse("Downloading upgrade...\n"))),
            (_, _) => Task.FromResult<long?>(null));
        var r4 = await t4.RunAsync(url, TargetSize, TargetSha, noop, CancellationToken.None);
        Check(r4.Outcome == PushOutcome.Failed && r4.Detail.Contains("connection lost during install"), "POST: dropped before token -> Failed", r4.Detail);

        // Connection lost AFTER the token -> Installed (the
        // printer rebooted under the stream, as expected).
        var t5 = new FirmwareConfigPostTransport(
            (_, _) => Task.FromResult<(bool, string?, HttpResponseMessage?)>((true, null, ThrowingResponse("Starting upgrade (244 MB)...\nupgrade soc finish, prepare to reboot\n"))),
            (_, _) => Task.FromResult<long?>(null));
        var r5 = await t5.RunAsync(url, TargetSize, TargetSha, noop, CancellationToken.None);
        Check(r5.Outcome == PushOutcome.Installed, "POST: dropped after token -> Installed", r5.Detail);

        // Endpoint unusable (404) -> Failed + unavailable (SSH fallback may run).
        var t6 = new FirmwareConfigPostTransport(
            (_, _) => Task.FromResult<(bool, string?, HttpResponseMessage?)>((false, "404 Not Found", null)),
            (_, _) => Task.FromResult<long?>(null));
        var r6 = await t6.RunAsync(url, TargetSize, TargetSha, noop, CancellationToken.None);
        Check(r6.Outcome == PushOutcome.Failed && r6.TransportUnavailable, "POST: 404 -> Failed + transport-unavailable", r6.Detail);

        // HEAD says a different size -> refused before POST.
        int postCalls = 0;
        var t7 = new FirmwareConfigPostTransport(
            (_, _) => { postCalls++; return Task.FromResult<(bool, string?, HttpResponseMessage?)>((true, null, StreamResponse("upgrade soc finish, prepare to reboot\n"))); },
            (_, _) => Task.FromResult<long?>(100L));
        var r7 = await t7.RunAsync(url, TargetSize, TargetSha, noop, CancellationToken.None);
        Check(r7.Outcome == PushOutcome.Failed && !r7.TransportUnavailable && postCalls == 0 && r7.Detail.Contains("100"), "POST: HEAD size mismatch blocks the POST", r7.Detail);

        // HEAD fails / no length -> never blocks.
        var t8 = new FirmwareConfigPostTransport(
            (_, _) => Task.FromResult<(bool, string?, HttpResponseMessage?)>((true, null, StreamResponse("upgrade soc finish, prepare to reboot\n"))),
            (_, _) => Task.FromResult<long?>(null));
        var r8 = await t8.RunAsync(url, TargetSize, TargetSha, noop, CancellationToken.None);
        Check(r8.Outcome == PushOutcome.Installed, "POST: failed HEAD never blocks", r8.Detail);

        // HEAD agrees -> proceeds.
        var t9 = new FirmwareConfigPostTransport(
            (_, _) => Task.FromResult<(bool, string?, HttpResponseMessage?)>((true, null, StreamResponse("upgrade soc finish, prepare to reboot\n"))),
            (_, _) => Task.FromResult<long?>(TargetSize));
        var r9 = await t9.RunAsync(url, TargetSize, TargetSha, noop, CancellationToken.None);
        Check(r9.Outcome == PushOutcome.Installed, "POST: matching HEAD proceeds", r9.Detail);
    }

    // ---- SSH transport (direct, fake session) ----
    private static SshPushTransport SshTransport(FakeSshFactory factory, string? pin, Action<string>? onSave)
        => new(factory, "127.0.0.1", "snapmaker", () => pin, fp => onSave?.Invoke(fp));

    private static FakeSshSession DownloadOkSession(long size = TargetSize, string? sha = TargetSha)
    {
        var s = new FakeSshSession();
        s.CommandScript = cmd =>
        {
            if (cmd.Contains("curl")) return (0, "", "");
            if (cmd.Contains("stat -c")) return (0, size.ToString(), "");
            if (cmd.Contains("sha256sum")) return (0, sha + "  /userdata/fw_push.bin\n", "");
            return (0, "", "");
        };
        s.StreamScript = (cmd, onLine) =>
        {
            onLine("Starting upgrade (244 MB)...");
            onLine("upgrade soc finish, prepare to reboot");
            return (0, true);
        };
        return s;
    }

    private static async Task TestSshTransport()
    {
        Console.WriteLine("SSH transport");
        const string url = TargetUrl;
        Func<string, Task> noop = _ => Task.CompletedTask;
        var phases = new List<string>();
        Func<string, Task> record = p => { phases.Add(p); return Task.CompletedTask; };

        // Unreachable.
        var f1 = new FakeSshFactory { ThrowOnConnect = new SocketException((int)SocketError.ConnectionRefused) };
        var r1 = await SshTransport(f1, null, null).RunAsync(url, TargetSize, TargetSha, noop, CancellationToken.None);
        Check(r1.Outcome == PushOutcome.Failed && r1.TransportUnavailable && r1.Detail.Contains("unreachable"), "SSH: refused -> Failed + unavailable", r1.Detail);

        // Auth failure.
        var f2 = new FakeSshFactory { ThrowOnConnect = new SshAuthenticationException("Authentication failed") };
        var r2 = await SshTransport(f2, null, null).RunAsync(url, TargetSize, TargetSha, noop, CancellationToken.None);
        Check(r2.Outcome == PushOutcome.Failed && r2.TransportUnavailable && r2.Detail.Contains("authentication failed"), "SSH: auth failure -> Failed + unavailable", r2.Detail);

        // Host key mismatch: the factory offers a fingerprint
        // the pin does not match -> refusal, never a blind trust.
        var f3 = new FakeSshFactory { Fingerprint = "SHA256:someone-elses-key" };
        var r3 = await SshTransport(f3, "SHA256:fake-fingerprint-1", null).RunAsync(url, TargetSize, TargetSha, noop, CancellationToken.None);
        Check(r3.Outcome == PushOutcome.Failed && r3.TransportUnavailable && r3.Detail.Contains("host key changed"), "SSH: key mismatch -> Failed + unavailable", r3.Detail);

        // TOFU: no pin yet -> the offered fingerprint is saved.
        string? saved = null;
        var f4 = new FakeSshFactory { Session = DownloadOkSession() };
        var r4 = await SshTransport(f4, null, fp => saved = fp).RunAsync(url, TargetSize, TargetSha, record, CancellationToken.None);
        Check(r4.Outcome == PushOutcome.Installed && saved == "SHA256:fake-fingerprint-1", "SSH: first connect pins the key", saved ?? "(none)");
        Check(phases.SequenceEqual(new[] { "downloading", "verifying", "installing" }), "SSH: phases downloading, verifying, installing", string.Join(",", phases));
        Check(f4.PasswordsSeen.Count == 1 && f4.PasswordsSeen[0] == "snapmaker", "SSH: default password used (never leaves the PC in a payload)");

        // The exact commands: curl to /userdata/fw_push.bin
        // with the URL shell-quoted, then the upgrade call.
        var curl = f4.Session.Commands.FirstOrDefault(c => c.Contains("curl"));
        Check(curl is not null && curl.Contains("curl") && curl.Contains("/userdata/fw_push.bin") && curl.Contains("'" + url + "'"),
            "SSH: curl downloads the URL to /userdata/fw_push.bin", curl ?? "(none)");
        var upgrade = f4.Session.Commands.FirstOrDefault(c => c.Contains("systemUpgrade.sh"));
        Check(upgrade is not null && upgrade.Contains("/home/lava/bin/systemUpgrade.sh upgrade all /userdata/fw_push.bin"),
            "SSH: install runs systemUpgrade.sh upgrade all", upgrade ?? "(none)");

        // A URL with a quote is escaped, never interpolated raw.
        var f5 = new FakeSshFactory { Session = DownloadOkSession() };
        var tricky = "https://example.invalid/fw/a'b.bin";
        var r5 = await SshTransport(f5, null, null).RunAsync(tricky, TargetSize, TargetSha, noop, CancellationToken.None);
        var curl5 = f5.Session.Commands.FirstOrDefault(c => c.Contains("curl"));
        Check(r5.Outcome == PushOutcome.Installed && curl5 is not null && curl5.Contains("a'\\''b"),
            "SSH: a quote in the URL is shell-escaped", curl5 ?? "(none)");

        // Download failure (curl exit 1).
        var f6 = new FakeSshFactory { Session = new FakeSshSession { CommandScript = cmd => cmd.Contains("curl") ? (1, "", "curl: (6) Could not resolve host") : (0, "", "") } };
        var r6 = await SshTransport(f6, null, null).RunAsync(url, TargetSize, TargetSha, noop, CancellationToken.None);
        Check(r6.Outcome == PushOutcome.Failed && !r6.TransportUnavailable && r6.Detail.Contains("could not download"), "SSH: curl failure -> Failed", r6.Detail);

        // Too small (under 50 MB, no expected size given).
        var f7 = new FakeSshFactory { Session = DownloadOkSession(size: 40_000_000) };
        var r7 = await SshTransport(f7, null, null).RunAsync(url, null, null, noop, CancellationToken.None);
        Check(r7.Outcome == PushOutcome.Failed && r7.Detail.Contains("at least 50 MB"), "SSH: under-50MB file refused", r7.Detail);

        // Size mismatch against firmware_size (over 50 MB, but
        // not the expected size).
        var f8 = new FakeSshFactory { Session = DownloadOkSession(size: 200_000_000) };
        var r8 = await SshTransport(f8, null, null).RunAsync(url, TargetSize, TargetSha, noop, CancellationToken.None);
        Check(r8.Outcome == PushOutcome.Failed && r8.Detail.Contains("but the push expects"), "SSH: size mismatch -> Failed", r8.Detail);

        // Checksum mismatch.
        var f9 = new FakeSshFactory { Session = DownloadOkSession(sha: new string('a', 64)) };
        var r9 = await SshTransport(f9, null, null).RunAsync(url, TargetSize, TargetSha, noop, CancellationToken.None);
        Check(r9.Outcome == PushOutcome.Failed && r9.Detail.Contains("SHA256 does not match"), "SSH: checksum mismatch -> Failed", r9.Detail);

        // Install exit 1, no token.
        var f10 = new FakeSshFactory { Session = DownloadOkSession() };
        f10.Session.StreamScript = (_, _) => (1, false);
        var r10 = await SshTransport(f10, null, null).RunAsync(url, TargetSize, TargetSha, noop, CancellationToken.None);
        Check(r10.Outcome == PushOutcome.Failed && r10.Detail.Contains("exit 1"), "SSH: systemUpgrade exit 1 -> Failed", r10.Detail);

        // Install exit 0, no token -> EndedWithoutToken.
        var f11 = new FakeSshFactory { Session = DownloadOkSession() };
        f11.Session.StreamScript = (cmd, onLine) => { onLine("upgrade done"); return (0, false); };
        var r11 = await SshTransport(f11, null, null).RunAsync(url, TargetSize, TargetSha, noop, CancellationToken.None);
        Check(r11.Outcome == PushOutcome.EndedWithoutToken, "SSH: exit 0 without token -> EndedWithoutToken", r11.Detail);

        // Dropped before the token.
        var f12 = new FakeSshFactory { Session = DownloadOkSession() };
        f12.Session.StreamScript = (cmd, onLine) => { onLine("Starting upgrade (244 MB)..."); return (0, true); };
        var r12 = await SshTransport(f12, null, null).RunAsync(url, TargetSize, TargetSha, noop, CancellationToken.None);
        Check(r12.Outcome == PushOutcome.Failed && r12.Detail.Contains("connection lost during install"), "SSH: dropped before token -> Failed", r12.Detail);

        // Dropped after the token -> Installed.
        var f13 = new FakeSshFactory { Session = DownloadOkSession() };
        var r13 = await SshTransport(f13, null, null).RunAsync(url, TargetSize, TargetSha, noop, CancellationToken.None);
        Check(r13.Outcome == PushOutcome.Installed, "SSH: dropped after token -> Installed", r13.Detail);
    }

    // ---- stub handlers ----
    private static (int, string, string) MoonrakerHandler(StubPrinter p, StubRequest req)
    {
        if (req.Path.StartsWith("/printer/objects/query", StringComparison.Ordinal))
        {
            var json = "{\"result\":{\"status\":{"
                + "\"print_stats\":{\"state\":\"" + p.MoonrakerState + "\",\"filename\":\"\",\"total_duration\":0,\"print_duration\":0},"
                + "\"virtual_sdcard\":{\"progress\":0.0},"
                + "\"display_status\":{\"progress\":0.0,\"message\":\"\"},"
                + "\"print_task_config\":{},\"filament_detect\":{}}}}";
            return (200, "application/json", json);
        }
        if (req.Path == "/printer/info")
            return (200, "application/json", "{\"result\":{\"software_version\":\"" + p.SoftwareVersion + "\",\"hostname\":\"lava\"}}");
        if (req.Path == "/access/login" && req.Method == "POST")
            return (200, "application/json", "{\"result\":{\"token\":\"test-token\"}}");
        return (404, "text/plain", "not found");
    }

    private static (int, string, string) FirmwareConfigHandler(StubPrinter p, StubRequest req)
    {
        if (req.Path == "/firmware-config/api/status")
        {
            if (p.FirmwareConfigDown) return (404, "text/plain", "not found");
            if (p.FirmwareConfigSectionsJson)
            {
                // The real Paxx shape: sections with items, not
                // flat fields — the adapter's JSON path yields
                // nothing and it must fall to the HTML scrape.
                return (200, "application/json",
                    "{\"Status\":{\"System\":[{\"label\":\"Build version\",\"value\":\"" + p.BuildVersion + "\"},{\"label\":\"Base firmware version\",\"value\":\"" + p.BaseVersion + "\"}]}}");
            }
            return (200, "application/json",
                "{\"build_version\":\"" + p.BuildVersion + "\",\"base_firmware_version\":\"" + p.BaseVersion + "\"}");
        }
        if (req.Path == "/firmware-config/")
        {
            if (p.FirmwareConfigDown) return (404, "text/plain", "not found");
            var html = "<html><body><div>Status</div><div>Base firmware version: " + p.BaseVersion
                + "</div><div>Build version: " + p.BuildVersion + "</div></body></html>";
            return (200, "text/html", html);
        }
        if (req.Path == "/firmware-config/api/upgrade/url" && req.Method == "POST")
            return (p.UpgradeStatus, "text/plain", p.UpgradeStatus == 200 ? p.UpgradeBody : "unauthorized");
        return (404, "text/plain", "not found");
    }

    // ---- adapter (real code against the stubs) ----
    private static async Task TestAdapter(StubPrinter printer, StubServer moonraker, StubServer fwcfg)
    {
        Console.WriteLine("adapter (stub Moonraker + stub firmware-config)");
        // Idle / printing / paused states.
        printer.MoonrakerState = "standby";
        var a1 = TestAdapter();
        var s1 = await a1.GetStatusAsync(CancellationToken.None);
        Check(s1.State == "idle" && s1.NativeState == "standby", "adapter: standby reads idle", $"State={s1.State} Native={s1.NativeState} Detail={s1.Detail}");
        printer.MoonrakerState = "printing";
        var a2 = TestAdapter();
        var s2 = await a2.GetStatusAsync(CancellationToken.None);
        Check(s2.State == "printing", "adapter: printing reads printing", $"State={s2.State}");
        printer.MoonrakerState = "paused";
        var a3 = TestAdapter();
        var s3 = await a3.GetStatusAsync(CancellationToken.None);
        Check(s3.State == "paused", "adapter: paused reads paused", $"State={s3.State}");
        printer.MoonrakerState = "standby";

        // Firmware version: flat JSON primary path.
        printer.FirmwareConfigSectionsJson = false;
        var a4 = TestAdapter();
        var fw1 = await a4.QueryU1FirmwareAsync(CancellationToken.None);
        string? bv1 = null;
        Check(fw1.SoftwareVersion == printer.SoftwareVersion && fw1.FirmwareConfig.TryGetValue("build_version", out bv1) && bv1 == TargetVersion,
            "adapter: flat /api/status gives build_version", $"sw={fw1.SoftwareVersion} build={bv1 ?? "(none)"}");

        // Sections JSON -> HTML scrape fallback.
        printer.FirmwareConfigSectionsJson = true;
        var a5 = TestAdapter();
        var fw2 = await a5.QueryU1FirmwareAsync(CancellationToken.None);
        string? bv2 = null;
        Check(fw2.FirmwareConfig.TryGetValue("build_version", out bv2) && bv2 == TargetVersion,
            "adapter: sections JSON falls back to the HTML scrape", $"build={bv2 ?? "(none)"}");
        printer.FirmwareConfigSectionsJson = false;

        // POST /api/upgrade/url: no auth, JSON url, token in stream.
        fwcfg.Requests.Clear();
        var a6 = TestAdapter();
        var (ok6, err6, resp6) = await a6.PostFirmwareConfigUpgradeAsync(TargetUrl, CancellationToken.None);
        string body6 = resp6 is null ? "" : await resp6.Content.ReadAsStringAsync();
        var postReq = fwcfg.Requests.FirstOrDefault(r => r.Path == "/firmware-config/api/upgrade/url");
        Check(ok6 && body6.Contains(FirmwarePushService.StopToken), "adapter: POST upgrade returns the stream with the stop token", err6 ?? body6);
        Check(postReq is not null && postReq.Body.Contains(TargetUrl), "adapter: POST body carries the firmware url", postReq?.Body ?? "(no request)");
        Check(postReq is not null && !postReq.Headers.ContainsKey("Authorization") && !postReq.Headers.ContainsKey("X-Api-Key"),
            "adapter: no credentials configured means no auth header");

        // X-Api-Key when an access code is configured.
        fwcfg.Requests.Clear();
        var a7 = new SnapmakerAdapter(new PrinterConfig { Name = "U1", Type = "snapmaker", Ip = "localhost", Port = 17125, AccessCode = "test-code" });
        var (ok7, _, _) = await a7.PostFirmwareConfigUpgradeAsync(TargetUrl, CancellationToken.None);
        var postReq7 = fwcfg.Requests.FirstOrDefault(r => r.Path == "/firmware-config/api/upgrade/url");
        string? key7 = null;
        Check(ok7 && postReq7 is not null && postReq7.Headers.TryGetValue("X-Api-Key", out key7) && key7 == "test-code",
            "adapter: AccessCode sends X-Api-Key", postReq7 is null ? "(no request)" : key7 ?? "(no header)");

        // Paxx login -> Bearer token.
        fwcfg.Requests.Clear();
        var a8 = new SnapmakerAdapter(new PrinterConfig { Name = "U1", Type = "snapmaker", Ip = "localhost", Port = 17125, PaxxUser = "lava", PaxxPassword = "snapmaker" });
        var (ok8, _, _) = await a8.PostFirmwareConfigUpgradeAsync(TargetUrl, CancellationToken.None);
        var postReq8 = fwcfg.Requests.FirstOrDefault(r => r.Path == "/firmware-config/api/upgrade/url");
        string? auth8 = null;
        Check(ok8 && postReq8 is not null && postReq8.Headers.TryGetValue("Authorization", out auth8) && auth8 == "Bearer test-token",
            "adapter: Paxx login sends Bearer token", postReq8 is null ? "(no request)" : auth8 ?? "(no header)");

        // 401 from the endpoint.
        printer.UpgradeStatus = 401;
        var a9 = TestAdapter();
        var (ok9, err9, _) = await a9.PostFirmwareConfigUpgradeAsync(TargetUrl, CancellationToken.None);
        Check(!ok9 && err9 is not null && err9.Contains("401"), "adapter: 401 is a clean failure, not a hang", err9 ?? "(no error)");
        printer.UpgradeStatus = 200;
    }

    // ---- service orchestration (gates, transport choice, verify) ----
    private static async Task TestService(StubPrinter printer, StubServer moonraker, StubServer fwcfg)
    {
        Console.WriteLine("service (gates + transport choice + verify)");
        printer.MoonrakerState = "standby";
        printer.SoftwareVersion = "2.1.2.159_20260101";
        printer.BuildVersion = "2.0.0-paxx12-24";
        printer.BaseVersion = "2.0.0";

        // Happy path: idle + paxx + POST Installed, and the
        // fake transport flips the stub to the target version
        // (a reboot into the new firmware) before returning.
        var sink1 = new ReportSink();
        var post1 = new FakeTransport(new PushRunResult(PushOutcome.Installed, "firmware-config POST accepted the upgrade", false));
        post1.Hook = () => { printer.BuildVersion = TargetVersion; printer.SoftwareVersion = TargetVersion; return Task.CompletedTask; };
        var svc1 = ServiceFor(sink1, new FakeSshFactory(), post: (_, _) => post1);
        await svc1.ExecutePushAsync(TestRequest(), TestAdapter(), CancellationToken.None);
        Check(sink1.Saw("firmware_done") && post1.Runs == 1, "service: happy path reports firmware_done via POST", sink1.DetailOf("firmware_done") ?? "(no done)");
        Check(sink1.Reports.Any(r => r.Status == "firmware_done" && r.RolloutId == "rollout-1"),
            "service: the done report carries the rollout id as its own field");
        Check((sink1.DetailOf("firmware_done") ?? "").Contains("firmware-config POST") && (sink1.DetailOf("firmware_done") ?? "").Contains(TargetVersion),
            "service: done detail names the transport and target", sink1.DetailOf("firmware_done") ?? "(no done)");
        var rep1 = await svc1.GetReportAsync(TestAdapter(), CancellationToken.None);
        Check(rep1.PushState == "done", "service: push state is done afterwards", rep1.PushState);

        // Mid-print refusal: the transport never runs.
        printer.MoonrakerState = "printing";
        var sink2 = new ReportSink();
        var post2 = new FakeTransport(new PushRunResult(PushOutcome.Installed, "should not run", false));
        var svc2 = ServiceFor(sink2, new FakeSshFactory(), post: (_, _) => post2);
        await svc2.ExecutePushAsync(TestRequest(), TestAdapter(), CancellationToken.None);
        Check(sink2.Saw("firmware_failed") && (sink2.DetailOf("firmware_failed") ?? "").Contains("printing") && post2.Runs == 0,
            "service: mid-print refused, transport never runs", sink2.DetailOf("firmware_failed") ?? "(no report)");
        printer.MoonrakerState = "standby";

        // Paused refusal.
        printer.MoonrakerState = "paused";
        var sink3 = new ReportSink();
        var svc3 = ServiceFor(sink3, new FakeSshFactory(), post: (_, _) => new FakeTransport(new PushRunResult(PushOutcome.Installed, "x", false)));
        await svc3.ExecutePushAsync(TestRequest(), TestAdapter(), CancellationToken.None);
        Check(sink3.Saw("firmware_failed") && (sink3.DetailOf("firmware_failed") ?? "").Contains("paused"),
            "service: paused refused", sink3.DetailOf("firmware_failed") ?? "(no report)");
        printer.MoonrakerState = "standby";

        // Assigned-job refusal names the job.
        var sink4 = new ReportSink();
        var svc4 = ServiceFor(sink4, new FakeSshFactory(), assigned: (_, _) => "Order 123 — Red Cutter",
            post: (_, _) => new FakeTransport(new PushRunResult(PushOutcome.Installed, "x", false)));
        await svc4.ExecutePushAsync(TestRequest(), TestAdapter(), CancellationToken.None);
        Check(sink4.Saw("firmware_failed") && (sink4.DetailOf("firmware_failed") ?? "").Contains("Order 123"),
            "service: assigned job refused and named", sink4.DetailOf("firmware_failed") ?? "(no report)");

        // Bridge-mid-update refusal.
        var sink5 = new ReportSink();
        var svc5 = ServiceFor(sink5, new FakeSshFactory(), updating: () => true,
            post: (_, _) => new FakeTransport(new PushRunResult(PushOutcome.Installed, "x", false)));
        await svc5.ExecutePushAsync(TestRequest(), TestAdapter(), CancellationToken.None);
        Check(sink5.Saw("firmware_failed") && (sink5.DetailOf("firmware_failed") ?? "").Contains("updating itself"),
            "service: bridge-mid-update refused", sink5.DetailOf("firmware_failed") ?? "(no report)");

        // Already running: the second push is refused and must
        // NOT clobber the first push's final state.
        var gate = new TaskCompletionSource();
        var sink6 = new ReportSink();
        var post6 = new FakeTransport(new PushRunResult(PushOutcome.Installed, "first push done", false));
        post6.Hook = () => gate.Task;
        var svc6 = ServiceFor(sink6, new FakeSshFactory(), post: (_, _) => post6);
        var first = svc6.ExecutePushAsync(TestRequest(), TestAdapter(), CancellationToken.None);
        await Task.Delay(500); // let the first push enter the transport
        await svc6.ExecutePushAsync(TestRequest(), TestAdapter(), CancellationToken.None);
        gate.TrySetResult();
        await first;
        Check(sink6.Reports.Any(r => r.Status == "firmware_failed" && r.Detail.Contains("already running")),
            "service: second concurrent push refused as already running");
        Check(sink6.Saw("firmware_done"), "service: the first push still completes done");
        var rep6 = await svc6.GetReportAsync(TestAdapter(), CancellationToken.None);
        Check(rep6.PushState == "done", "service: the refusal did not clobber the in-flight state", rep6.PushState);

        // Stock firmware: not eligible, USB install only.
        printer.SoftwareVersion = "1.2.0.106_20260323113459";
        printer.BuildVersion = "1.2.0";
        printer.BaseVersion = "1.2.0";
        var sink7 = new ReportSink();
        var post7 = new FakeTransport(new PushRunResult(PushOutcome.Installed, "x", false));
        var svc7 = ServiceFor(sink7, new FakeSshFactory(), post: (_, _) => post7);
        await svc7.ExecutePushAsync(TestRequest(), TestAdapter(), CancellationToken.None);
        Check(sink7.Saw("firmware_failed") && (sink7.DetailOf("firmware_failed") ?? "").Contains("stock firmware") && post7.Runs == 0,
            "service: stock firmware refused", sink7.DetailOf("firmware_failed") ?? "(no report)");

        // Unknown version (Moonraker answers, but no version
        // anywhere): refused, never guessed. The stub reports
        // an empty software_version and the firmware-config
        // service is down, so QueryU1FirmwareAsync reads
        // nothing at all.
        printer.SoftwareVersion = "";
        printer.FirmwareConfigDown = true;
        var sink8 = new ReportSink();
        var svc8 = ServiceFor(sink8, new FakeSshFactory(), post: (_, _) => new FakeTransport(new PushRunResult(PushOutcome.Installed, "x", false)));
        await svc8.ExecutePushAsync(TestRequest(), TestAdapter(), CancellationToken.None);
        Check(sink8.Saw("firmware_failed") && (sink8.DetailOf("firmware_failed") ?? "").Contains("could not read"),
            "service: unknown version refused", sink8.DetailOf("firmware_failed") ?? "(no report)");
        printer.SoftwareVersion = "2.1.2.159_20260101";
        printer.FirmwareConfigDown = false;
        printer.BuildVersion = "2.0.0-paxx12-24";
        printer.BaseVersion = "2.0.0";

        // Bad URL / bad SHA refused before any transport.
        var sink9 = new ReportSink();
        var svc9 = ServiceFor(sink9, new FakeSshFactory(), post: (_, _) => new FakeTransport(new PushRunResult(PushOutcome.Installed, "x", false)));
        await svc9.ExecutePushAsync(TestRequest(url: "ftp://x/fw.bin"), TestAdapter(), CancellationToken.None);
        Check(sink9.Saw("firmware_failed") && (sink9.DetailOf("firmware_failed") ?? "").Contains("valid"),
            "service: bad URL refused", sink9.DetailOf("firmware_failed") ?? "(no report)");
        var sink10 = new ReportSink();
        var svc10 = ServiceFor(sink10, new FakeSshFactory(), post: (_, _) => new FakeTransport(new PushRunResult(PushOutcome.Installed, "x", false)));
        await svc10.ExecutePushAsync(TestRequest(sha: "xyz"), TestAdapter(), CancellationToken.None);
        Check(sink10.Saw("firmware_failed") && (sink10.DetailOf("firmware_failed") ?? "").Contains("SHA256"),
            "service: bad SHA refused", sink10.DetailOf("firmware_failed") ?? "(no report)");

        // Gate 6 — compatibility, re-verified at execution
        // (2026.1206.1810-firmware-compat-gate). The printer
        // is idle on Paxx here (BuildVersion 2.0.0-paxx12-24
        // from the reset above); every refusal below must
        // leave the transport untouched (Runs == 0), proving
        // the refusal happened at the gate, not mid-install.
        var sinkG1 = new ReportSink();
        var postG1 = new FakeTransport(new PushRunResult(PushOutcome.Installed, "x", false));
        var svcG1 = ServiceFor(sinkG1, new FakeSshFactory(), post: (_, _) => postG1);
        await svcG1.ExecutePushAsync(TestRequest(model: "bambu-p2s"), TestAdapter(), CancellationToken.None);
        Check(sinkG1.Saw("firmware_failed") && (sinkG1.DetailOf("firmware_failed") ?? "").Contains("only supports the Snapmaker U1") && postG1.Runs == 0,
            "gate6: wrong model refused, transport never runs", sinkG1.DetailOf("firmware_failed") ?? "(no report)");
        var sinkG2 = new ReportSink();
        var postG2 = new FakeTransport(new PushRunResult(PushOutcome.Installed, "x", false));
        var svcG2 = ServiceFor(sinkG2, new FakeSshFactory(), post: (_, _) => postG2);
        await svcG2.ExecutePushAsync(TestRequest(model: ""), TestAdapter(), CancellationToken.None);
        Check(sinkG2.Saw("firmware_failed") && (sinkG2.DetailOf("firmware_failed") ?? "").Contains("no target printer model") && postG2.Runs == 0,
            "gate6: missing model refused (unknown = refuse)", sinkG2.DetailOf("firmware_failed") ?? "(no report)");
        var sinkG3 = new ReportSink();
        var postG3 = new FakeTransport(new PushRunResult(PushOutcome.Installed, "x", false));
        var svcG3 = ServiceFor(sinkG3, new FakeSshFactory(), post: (_, _) => postG3);
        await svcG3.ExecutePushAsync(TestRequest(profile: "extended-afc"), TestAdapter(), CancellationToken.None);
        Check(sinkG3.Saw("firmware_failed") && (sinkG3.DetailOf("firmware_failed") ?? "").Contains("is the extended build, but the push asks for extended-afc") && postG3.Runs == 0,
            "gate6: wrong variant (-afc asked, plain extended file) refused", sinkG3.DetailOf("firmware_failed") ?? "(no report)");
        var sinkG4 = new ReportSink();
        var postG4 = new FakeTransport(new PushRunResult(PushOutcome.Installed, "x", false));
        var svcG4 = ServiceFor(sinkG4, new FakeSshFactory(), post: (_, _) => postG4);
        await svcG4.ExecutePushAsync(TestRequest(url: TargetAfcUrl, profile: "extended"), TestAdapter(), CancellationToken.None);
        Check(sinkG4.Saw("firmware_failed") && (sinkG4.DetailOf("firmware_failed") ?? "").Contains("is the extended-afc build, but the push asks for extended") && postG4.Runs == 0,
            "gate6: wrong variant (afc file, plain extended asked) refused", sinkG4.DetailOf("firmware_failed") ?? "(no report)");
        var sinkG5 = new ReportSink();
        var postG5 = new FakeTransport(new PushRunResult(PushOutcome.Installed, "x", false));
        var svcG5 = ServiceFor(sinkG5, new FakeSshFactory(), post: (_, _) => postG5);
        await svcG5.ExecutePushAsync(TestRequest(version: "2.0.0-paxx12-99"), TestAdapter(), CancellationToken.None);
        Check(sinkG5.Saw("firmware_failed") && (sinkG5.DetailOf("firmware_failed") ?? "").Contains("the firmware file is version 2.1.2-paxx12-develop-8e851cf, but the push asks for 2.0.0-paxx12-99") && postG5.Runs == 0,
            "gate6: unknown firmware target (file version disagrees) refused", sinkG5.DetailOf("firmware_failed") ?? "(no report)");
        var sinkG6 = new ReportSink();
        var postG6 = new FakeTransport(new PushRunResult(PushOutcome.Installed, "x", false));
        var svcG6 = ServiceFor(sinkG6, new FakeSshFactory(), post: (_, _) => postG6);
        await svcG6.ExecutePushAsync(TestRequest(url: "https://github.com/paxx12-snapmaker-u1/SnapmakerU1-Extended-Firmware/releases/download/v2.0.0-paxx12-24/something-else.bin"), TestAdapter(), CancellationToken.None);
        Check(sinkG6.Saw("firmware_failed") && (sinkG6.DetailOf("firmware_failed") ?? "").Contains("does not match the expected Paxx U1 release format") && postG6.Runs == 0,
            "gate6: unparseable file name refused", sinkG6.DetailOf("firmware_failed") ?? "(no report)");
        var sinkG7 = new ReportSink();
        var postG7 = new FakeTransport(new PushRunResult(PushOutcome.Installed, "x", false));
        var svcG7 = ServiceFor(sinkG7, new FakeSshFactory(), post: (_, _) => postG7);
        await svcG7.ExecutePushAsync(TestRequest(url: "https://example.invalid/fw/U1_extended_2.1.2-paxx12-develop-8e851cf_upgrade.bin"), TestAdapter(), CancellationToken.None);
        Check(sinkG7.Saw("firmware_failed") && (sinkG7.DetailOf("firmware_failed") ?? "").Contains("not a Paxx GitHub release download") && postG7.Runs == 0,
            "gate6: same file name on another host refused", sinkG7.DetailOf("firmware_failed") ?? "(no report)");
        var sinkG8 = new ReportSink();
        var postG8 = new FakeTransport(new PushRunResult(PushOutcome.Installed, "x", false));
        var svcG8 = ServiceFor(sinkG8, new FakeSshFactory(), post: (_, _) => postG8);
        await svcG8.ExecutePushAsync(TestRequest(channel: "nightly"), TestAdapter(), CancellationToken.None);
        Check(sinkG8.Saw("firmware_failed") && (sinkG8.DetailOf("firmware_failed") ?? "").Contains("no known release channel") && postG8.Runs == 0,
            "gate6: unknown channel refused", sinkG8.DetailOf("firmware_failed") ?? "(no report)");
        // A matching variant proceeds: the afc file with the
        // afc profile reaches the transport.
        var sinkG9 = new ReportSink();
        var postG9 = new FakeTransport(new PushRunResult(PushOutcome.Installed, "installed", false));
        postG9.Hook = () => { printer.BuildVersion = TargetVersion; printer.SoftwareVersion = TargetVersion; return Task.CompletedTask; };
        var svcG9 = ServiceFor(sinkG9, new FakeSshFactory(), post: (_, _) => postG9);
        await svcG9.ExecutePushAsync(TestRequest(url: TargetAfcUrl, profile: "extended-afc"), TestAdapter(), CancellationToken.None);
        Check(sinkG9.Saw("firmware_done") && postG9.Runs == 1,
            "gate6: matching variant proceeds to the transport", sinkG9.DetailOf("firmware_failed") ?? sinkG9.DetailOf("firmware_done") ?? "(no report)");
        printer.BuildVersion = "2.0.0-paxx12-24";
        printer.SoftwareVersion = "2.1.2.159_20260101";

        // POST unavailable -> SSH fallback runs and succeeds.
        var sink11 = new ReportSink();
        var sshFactory11 = new FakeSshFactory { Session = DownloadOkSession() };
        var post11 = new FakeTransport(new PushRunResult(PushOutcome.Failed, "404 Not Found", true));
        post11.Hook = () => { printer.BuildVersion = TargetVersion; printer.SoftwareVersion = TargetVersion; return Task.CompletedTask; };
        var svc11 = ServiceFor(sink11, sshFactory11, post: (_, _) => post11,
            sshT: (_, _) => new SshPushTransport(sshFactory11, "127.0.0.1", "snapmaker", () => null, _ => { }));
        await svc11.ExecutePushAsync(TestRequest(), TestAdapter(), CancellationToken.None);
        Check(sink11.Saw("firmware_done") && sshFactory11.ConnectCalls == 1,
            "service: POST unavailable falls back to SSH and finishes", sink11.DetailOf("firmware_done") ?? "(no done)");
        printer.BuildVersion = "2.0.0-paxx12-24";
        printer.SoftwareVersion = "2.1.2.159_20260101";

        // POST connected-failure (ERROR line) -> failed, SSH
        // NOT attempted: the failure is in the URL/payload.
        var sink12 = new ReportSink();
        var sshFactory12 = new FakeSshFactory { Session = DownloadOkSession() };
        var post12 = new FakeTransport(new PushRunResult(PushOutcome.Failed, "download failed (404)", false));
        var svc12 = ServiceFor(sink12, sshFactory12, post: (_, _) => post12,
            sshT: (_, _) => new SshPushTransport(sshFactory12, "127.0.0.1", "snapmaker", () => null, _ => { }));
        await svc12.ExecutePushAsync(TestRequest(), TestAdapter(), CancellationToken.None);
        Check(sink12.Saw("firmware_failed") && sshFactory12.ConnectCalls == 0,
            "service: POST connected-failure does NOT retry over SSH", sink12.DetailOf("firmware_failed") ?? "(no report)");

        // Version mismatch after the reboot: the stub stays on
        // the old paxx version, so verify fails with the actual.
        var sink13 = new ReportSink();
        var post13 = new FakeTransport(new PushRunResult(PushOutcome.Installed, "installed", false));
        var svc13 = ServiceFor(sink13, new FakeSshFactory(), post: (_, _) => post13);
        await svc13.ExecutePushAsync(TestRequest(), TestAdapter(), CancellationToken.None);
        Check(sink13.Saw("firmware_failed") && (sink13.DetailOf("firmware_failed") ?? "").Contains("2.0.0-paxx12-24"),
            "service: version mismatch after reboot fails with the actual version", sink13.DetailOf("firmware_failed") ?? "(no report)");

        // Printer never comes back after the reboot. This is
        // LAST: both stubs are stopped and not restarted (a
        // rebind right after Stop can fail with the port
        // still held; nothing after this test needs them).
        // Both must stop: Moonraker alone is not "down" —
        // the firmware-config service on :80 still answers
        // with the old version, and the service correctly
        // reports that as "came back, wrong version".
        var sink14 = new ReportSink();
        var post14 = new FakeTransport(new PushRunResult(PushOutcome.Installed, "installed", false));
        post14.Hook = () => { moonraker.Stop(); fwcfg.Stop(); return Task.CompletedTask; };
        var svc14 = ServiceFor(sink14, new FakeSshFactory(), post: (_, _) => post14);
        await svc14.ExecutePushAsync(TestRequest(), TestAdapter(), CancellationToken.None);
        Check(sink14.Saw("firmware_failed") && (sink14.DetailOf("firmware_failed") ?? "").Contains("did not come back"),
            "service: printer never comes back fails plainly", sink14.DetailOf("firmware_failed") ?? "(no report)");
    }

    // ---- SSH probe (status payload) ----
    private static async Task TestProbe()
    {
        Console.WriteLine("probe");
        var adapter = TestAdapter();

        var f1 = new FakeSshFactory { Session = DownloadOkSession() };
        var svc1 = ServiceFor(new ReportSink(), f1);
        var r1 = await svc1.GetReportAsync(adapter, CancellationToken.None);
        Check(r1.SshReachable == true && r1.SshError == "", "probe: reachable SSH reports true + no error", r1.SshError);
        Check(r1.PushState == "none", "probe: no push yet reports state none", r1.PushState);

        // Second call inside the TTL: no second connect.
        _ = await svc1.GetReportAsync(adapter, CancellationToken.None);
        Check(f1.ConnectCalls == 1, "probe: second call inside the TTL is cached", $"connects={f1.ConnectCalls}");

        var f2 = new FakeSshFactory { ThrowOnConnect = new SocketException((int)SocketError.ConnectionRefused) };
        var svc2 = ServiceFor(new ReportSink(), f2);
        var r2 = await svc2.GetReportAsync(adapter, CancellationToken.None);
        Check(r2.SshReachable == false && r2.SshError.Contains("unreachable"), "probe: refused SSH reports false + why", r2.SshError);

        var f3 = new FakeSshFactory { ThrowOnConnect = new SshAuthenticationException("Authentication failed") };
        var svc3 = ServiceFor(new ReportSink(), f3);
        var r3 = await svc3.GetReportAsync(adapter, CancellationToken.None);
        Check(r3.SshReachable == false && r3.SshError.Contains("authentication failed"), "probe: auth failure reports false + why", r3.SshError);

        // Key mismatch: a pin is already stored (from the
        // printer config) and the offered key differs -> the
        // probe refuses and says why. (With NO pin stored,
        // the first connect pins whatever is offered — that
        // is TOFU by design, not a mismatch.)
        var f4 = new FakeSshFactory { Fingerprint = "SHA256:someone-elses-key" };
        var svc4 = ServiceFor(new ReportSink(), f4, config: TestConfig(hostKey: "SHA256:fake-fingerprint-1"));
        var r4 = await svc4.GetReportAsync(adapter, CancellationToken.None);
        Check(r4.SshReachable == false && r4.SshError.Contains("host key changed"), "probe: key mismatch reports false + why", r4.SshError);
    }

    private static async Task<int> Main()
    {
        Console.WriteLine("firmware-push-harness — 2026.1206.1810-firmware-compat-gate");
        // Shorten the reboot poll so the mismatch /
        // never-comes-back tests do not wait 10 minutes.
        SetStatic("RebootPollTimeout", TimeSpan.FromSeconds(3));
        SetStatic("RebootPollInterval", TimeSpan.FromMilliseconds(100));

        TestHelpers();
        await TestPostTransport();
        await TestSshTransport();

        var printer = new StubPrinter();
        var moonraker = new StubServer(17125, req => MoonrakerHandler(printer, req));
        var fwcfg = new StubServer(80, req => FirmwareConfigHandler(printer, req));
        bool moonOk = moonraker.Start();
        bool fwOk = fwcfg.Start();
        if (moonOk && fwOk)
        {
            await TestAdapter(printer, moonraker, fwcfg);
            await TestService(printer, moonraker, fwcfg);
            await TestProbe();
        }
        else
        {
            Skip("adapter tests (stub Moonraker + firmware-config)", moonOk ? "port 80 did not bind (needs root)" : "port 17125 did not bind");
            Skip("service tests (gates + transport choice + verify)", "stub servers unavailable");
            Skip("probe tests", "stub servers unavailable");
        }
        moonraker.Stop();
        fwcfg.Stop();

        Console.WriteLine();
        Console.WriteLine($"firmware-push-harness: {_passed} passed, {_failed} failed, {_skipped} skipped.");
        foreach (var f in _failures) Console.WriteLine("  FAILED: " + f);
        return _failed == 0 ? 0 : 1;
    }
}
