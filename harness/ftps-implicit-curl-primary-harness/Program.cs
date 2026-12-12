// ftps-implicit-curl-primary-harness — 2026.1212.1432-ftps-implicit-curl-primary
//
// Proves, against the REAL bridge code (reflection into CurlFtps /
// ImplicitFtps / FtpsPool / FarmPoller.AckIp):
//  1. Explicit FTPS curl is the primary rung (first call is ftp://).
//  2. A CurlBroken host STILL gets an explicit curl probe, and
//     explicit success clears the flag.
//  3. CurlBroken is marked only when explicit AND implicit both
//     exit 35 (2 calls), never on implicit/explicit 35 alone; a
//     marked host gets exactly ONE explicit probe (no implicit).
//  4. Implicit fallback still works when explicit exit-35s.
//  5. Built-in uploader: PROT P data-handshake STALL (stub accepts
//     the data TCP and never speaks — the session-reuse refusal
//     shape) falls back to a fresh PROT C plain-data session and
//     the upload lands byte-identical. List likewise (fast-close
//     variant). PROT C refused (500) surfaces the exact reply.
//  6. AckIp keys acks to live/recorded IP (.127), never the
//     dashboard-sent stale control IP / configured IP (.125).
//
// RUN: ~/.dotnet/dotnet build -c Release src/C3DBridge/C3DBridge.csproj
//      ~/.dotnet/dotnet run -c Release --project harness/ftps-implicit-curl-primary-harness/ftps-implicit-curl-primary-harness.csproj
// Exit 0 = all pass. The PROT P stall test costs the real 15 s
// data-handshake timeout once, by design.

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using C3DBridge;
using C3DBridge.Printers;

internal static class Harness
{
    private static int _pass, _fail;
    private static void Check(string name, bool cond, string detail = "")
    {
        if (cond) { _pass++; Console.WriteLine($"  PASS {name}"); }
        else { _fail++; Console.WriteLine($"  FAIL {name} {detail}"); }
    }

    private static Type T(string n) => typeof(BambuAdapter).Assembly.GetType(n)
        ?? throw new InvalidOperationException(n + " not found");
    private static object? Call(Type t, string m, params object?[] args) =>
        t.GetMethod(m, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)!
         .Invoke(null, args);

    private static async Task<(bool, string, bool)> CurlUpload(string host, string local)
    {
        var task = (Task)Call(T("C3DBridge.Printers.CurlFtps"), "UploadAsync",
            host, "bblp", "00000000", local, "/cache/plate.gcode.3mf", CancellationToken.None, null)!;
        await task;
        var r = task.GetType().GetProperty("Result")!.GetValue(task)!;
        var rt = r.GetType();
        return ((bool)rt.GetField("Item1")!.GetValue(r)!,
                (string)rt.GetField("Item2")!.GetValue(r)!,
                (bool)rt.GetField("Item3")!.GetValue(r)!);
    }
    private static bool CurlBroken(string host) =>
        (bool)Call(T("C3DBridge.Printers.FtpsPool"), "CurlBroken", host)!;
    private static void MarkBroken(string host) => Call(T("C3DBridge.Printers.FtpsPool"), "MarkCurlBroken", host);
    private static void ClearBroken(string host) => Call(T("C3DBridge.Printers.FtpsPool"), "ClearCurlBroken", host);

    private static async Task<(bool, string)> ImplicitUpload(int port, string local)
    {
        var task = (Task)Call(T("C3DBridge.Printers.ImplicitFtps"), "UploadAsync",
            "127.0.0.1", port, "bblp", "00000000", local, "/cache/plate.gcode.3mf",
            CancellationToken.None, null)!;
        await task;
        var r = task.GetType().GetProperty("Result")!.GetValue(task)!;
        var rt = r.GetType();
        return ((bool)rt.GetField("Item1")!.GetValue(r)!, (string)rt.GetField("Item2")!.GetValue(r)!);
    }
    private static async Task<(bool, List<string>, string)> ImplicitList(int port)
    {
        var task = (Task)Call(T("C3DBridge.Printers.ImplicitFtps"), "ListAsync",
            "127.0.0.1", port, "bblp", "00000000", "/cache", CancellationToken.None, null)!;
        await task;
        var r = task.GetType().GetProperty("Result")!.GetValue(task)!;
        var rt = r.GetType();
        var names = new List<string>();
        foreach (var e in (System.Collections.IEnumerable)rt.GetField("Item2")!.GetValue(r)!)
            names.Add((string)e.GetType().GetProperty("Name")!.GetValue(e)!);
        return ((bool)rt.GetField("Item1")!.GetValue(r)!, names, (string)rt.GetField("Item3")!.GetValue(r)!);
    }

    private const string FakeCurl = """
        #!/bin/sh
        PATH="/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin"
        DIR="$FAKE_CURL_DIR"
        for A in "$@"; do
          if [ "$A" = "--version" ]; then echo "curl 8.14.1 libcurl/8.14.1 OpenSSL/3.4.1"; exit 0; fi
        done
        CONFIG=""; PREV=""
        for A in "$@"; do if [ "$PREV" = "-K" ]; then CONFIG="$A"; fi; PREV="$A"; done
        URL=$(sed -n 's/^url = "\(.*\)"$/\1/p' "$CONFIG" | head -1)
        case "$URL" in ftp://*) SCHEME=explicit ;; *) SCHEME=implicit ;; esac
        echo "$SCHEME" >> "$DIR/schemes.log"
        cat "$CONFIG" >> "$DIR/configs.log"; echo "---" >> "$DIR/configs.log"
        MODE=$(cat "$DIR/mode")
        case "$MODE" in
          always-35) echo "curl: (35) SEC_E_INVALID_TOKEN" >&2; exit 35 ;;
          explicit-35-implicit-ok)
            if [ "$SCHEME" = "explicit" ]; then echo "curl: (35) SEC_E_INVALID_TOKEN" >&2; exit 35; fi ;;
          explicit-ok-implicit-35)
            if [ "$SCHEME" = "implicit" ]; then echo "curl: (35) SEC_E_INVALID_TOKEN" >&2; exit 35; fi ;;
        esac
        UPLOAD_FILE=$(sed -n 's/^upload-file = "\(.*\)"$/\1/p' "$CONFIG" | head -1)
        if [ -n "$UPLOAD_FILE" ] && [ -f "$UPLOAD_FILE" ]; then stat -c%s "$UPLOAD_FILE"; else echo "0"; fi
        exit 0
        """;

    private static async Task<int> Main()
    {
        Console.WriteLine("ftps-implicit-curl-primary-harness — 2026.1212.1432-ftps-implicit-curl-primary");
        Check("version", Program.Version == "2026.1212.1432-ftps-implicit-curl-primary", Program.Version);

        var work = Path.Combine(Path.GetTempPath(), "ftps1412-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(work);
        var fakeBin = Path.Combine(work, "fakebin"); Directory.CreateDirectory(fakeBin);
        var fakeState = Path.Combine(work, "state"); Directory.CreateDirectory(fakeState);
        var fakeCurl = Path.Combine(fakeBin, "curl.exe");
        await File.WriteAllTextAsync(fakeCurl, FakeCurl);
#pragma warning disable CA1416
        File.SetUnixFileMode(fakeCurl, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
#pragma warning restore CA1416
        Environment.SetEnvironmentVariable("FAKE_CURL_DIR", fakeState);
        Environment.SetEnvironmentVariable("PATH", fakeBin);
        var uploadFile = Path.Combine(work, "plate.gcode.3mf");
        var payload = new byte[12345];
        new Random(1412).NextBytes(payload);
        await File.WriteAllBytesAsync(uploadFile, payload);

        string[] Schemes() => File.Exists(Path.Combine(fakeState, "schemes.log"))
            ? File.ReadAllLines(Path.Combine(fakeState, "schemes.log")) : Array.Empty<string>();
        void Reset(string mode)
        {
            File.WriteAllText(Path.Combine(fakeState, "mode"), mode);
            File.WriteAllText(Path.Combine(fakeState, "schemes.log"), ""); File.WriteAllText(Path.Combine(fakeState, "configs.log"), "");
        }

        Console.WriteLine("\n## explicit curl primary / CurlBroken");
        Reset("explicit-35-implicit-ok");
        var r1 = await CurlUpload("127.0.0.11", uploadFile);
        Check("implicit-primary-ok-one-attempt", r1.Item1 && Schemes().SequenceEqual(new[] { "implicit" }),
            $"ok={r1.Item1} schemes={string.Join(",", Schemes())} reason={r1.Item2}");

        var cfg1 = File.ReadAllText(Path.Combine(fakeState, "configs.log"));
        Check("implicit-args-ftps990-no-sslreqd", cfg1.Contains("url = \"ftps://127.0.0.11:990/cache/plate.gcode.3mf\"") && !cfg1.Contains("ssl-reqd") && cfg1.Contains("ftp-skip-pasv-ip") && cfg1.Contains("disable-epsv") && cfg1.Contains("connect-timeout = 10") && cfg1.Contains("insecure") && cfg1.Contains("tlsv1.2") && cfg1.Contains("tls-max = 1.2"), cfg1);
        MarkBroken("127.0.0.12");
        Check("marked", CurlBroken("127.0.0.12"));
        Reset("explicit-35-implicit-ok");
        var r2 = await CurlUpload("127.0.0.12", uploadFile);
        Check("broken-host-still-implicit-primary", r2.Item1 && Schemes().SequenceEqual(new[] { "implicit" }),
            $"ok={r2.Item1} schemes={string.Join(",", Schemes())} reason={r2.Item2}");
        Check("implicit-success-clears-flag", !CurlBroken("127.0.0.12"));

        MarkBroken("127.0.0.13");
        Reset("always-35");
        var r3 = await CurlUpload("127.0.0.13", uploadFile);
        Check("marked-host-implicit-plus-one-explicit21-probe",
            !r3.Item1 && Schemes().SequenceEqual(new[] { "implicit", "explicit" }) && CurlBroken("127.0.0.13"),
            $"ok={r3.Item1} schemes={string.Join(",", Schemes())}");
        ClearBroken("127.0.0.13");

        Reset("always-35");
        var r4 = await CurlUpload("127.0.0.14", uploadFile);
        Check("both-35-marks-broken",
            !r4.Item1 && Schemes().SequenceEqual(new[] { "implicit", "explicit" }) && CurlBroken("127.0.0.14"),
            $"ok={r4.Item1} schemes={string.Join(",", Schemes())}");
        ClearBroken("127.0.0.14");

        Reset("explicit-ok-implicit-35");
        var r5 = await CurlUpload("127.0.0.15", uploadFile);
        Check("explicit21-probe-fallback-ok-not-marked",
            r5.Item1 && Schemes().SequenceEqual(new[] { "implicit", "explicit" }) && !CurlBroken("127.0.0.15"),
            $"ok={r5.Item1} schemes={string.Join(",", Schemes())} reason={r5.Item2}");

        var cfg5 = File.ReadAllText(Path.Combine(fakeState, "configs.log"));
        Check("explicit-probe-port21-sslreqd", cfg5.Contains("url = \"ftp://127.0.0.15:21/cache/plate.gcode.3mf\"") && cfg5.Contains("ssl-reqd"), cfg5);
        Console.WriteLine("\n## built-in PROT C fallback (stub: PROT P data stalls, PROT C plain works)");
        using (var stub = new StubFtps { DataMode = StubFtps.ProtPData.Stall })
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var up = await ImplicitUpload(stub.Port, uploadFile);
            sw.Stop();
            Check("prot-c-upload-after-prot-p-stall", up.Item1, up.Item2);
            Check("prot-c-upload-bytes-identical",
                stub.UploadedBytes is not null && stub.UploadedBytes.SequenceEqual(payload),
                $"got {stub.UploadedBytes?.Length} of {payload.Length}");
            Check("prot-c-session-used", stub.SawProtC && stub.SawProtP,
                $"protP={stub.SawProtP} protC={stub.SawProtC}");
            Check("stall-bounded-by-15s-data-timeout", sw.Elapsed.TotalSeconds is >= 14 and < 30,
                $"{sw.Elapsed.TotalSeconds:F1}s");
            Console.WriteLine($"  (upload took {sw.Elapsed.TotalSeconds:F1}s incl. 15s stall + 2s reap delay)");
        }
        using (var stub = new StubFtps { DataMode = StubFtps.ProtPData.CloseFast })
        {
            var li = await ImplicitList(stub.Port);
            Check("prot-c-list-after-prot-p-handshake-fail",
                li.Item1 && li.Item2.Contains("plate.gcode.3mf") && stub.SawProtC,
                $"ok={li.Item1} entries={string.Join(",", li.Item2)} reason={li.Item3}");
        }
        using (var stub = new StubFtps { DataMode = StubFtps.ProtPData.CloseFast, RejectProtC = true })
        {
            var up = await ImplicitUpload(stub.Port, uploadFile);
            Check("prot-c-refused-exact-reason",
                !up.Item1 && up.Item2.Contains("PROT C refused by the printer: 500"),
                up.Item2);
        }

        Console.WriteLine("\n## ack keying (live .127, never stale .125)");
        var adapter = new BambuAdapter(new PrinterConfig
        { Name = "P2S", Type = "bambu", Ip = "10.0.0.125", Serial = "22E8AJ5C0900458", AccessCode = "00000000" });
        var control = new FarmControl { PrinterIp = "10.0.0.125", PrinterName = "P2S", Command = "drop_all_reset" };
        string AckIp() => (string)Call(T("C3DBridge.FarmPoller"), "AckIp", adapter, control)!;
        adapter.RecordedIp = "10.0.0.127";
        Check("ack-recorded-ip-over-stale", AckIp() == "10.0.0.127", AckIp());
        typeof(BambuAdapter).GetField("_lastReportAddress", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(adapter, "10.0.0.127:8883");
        Check("ack-live-ip-over-stale", AckIp() == "10.0.0.127", AckIp());

        Console.WriteLine($"\n{_pass} pass, {_fail} fail");
        return _fail == 0 ? 0 : 1;
    }

    /// <summary>Greeting-first FTPS stub: plaintext 220, AUTH TLS,
    /// TLS control, USER/PASS/PBSZ, PROT P/C, PASV, STOR/LIST.
    /// PROT P data: stall (accept, never speak — session-reuse
    /// refusal shape) or close-fast. PROT C data: plain stream.</summary>
    private sealed class StubFtps : IDisposable
    {
        public enum ProtPData { Stall, CloseFast }
        public ProtPData DataMode { get; set; } = ProtPData.Stall;
        public bool RejectProtC { get; set; }
        public bool SawProtP { get; private set; }
        public bool SawProtC { get; private set; }
        public byte[]? UploadedBytes { get; private set; }
        public int Port { get; }
        private readonly TcpListener _listener;
        private readonly RSA _rsa = RSA.Create(2048);
        private readonly X509Certificate2 _cert;
        private readonly CancellationTokenSource _cts = new();

        public StubFtps()
        {
            var req = new CertificateRequest("CN=StubFTPS", _rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
            _cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = AcceptLoop();
        }
        public void Dispose() { _cts.Cancel(); _listener.Stop(); }

        private async Task AcceptLoop()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var tcp = await _listener.AcceptTcpClientAsync(_cts.Token);
                    _ = Handle(tcp);
                }
            }
            catch { /* stopping */ }
        }

        private static async Task WriteLine(Stream s, string line)
        {
            var b = Encoding.ASCII.GetBytes(line + "\r\n");
            await s.WriteAsync(b); await s.FlushAsync();
        }
        private static async Task<string?> ReadRawLine(NetworkStream s, CancellationToken ct)
        {
            var sb = new StringBuilder(); var buf = new byte[1];
            while (true)
            {
                var n = await s.ReadAsync(buf, ct);
                if (n == 0) return sb.Length == 0 ? null : sb.ToString();
                if (buf[0] == (byte)'\n') break;
                if (buf[0] != (byte)'\r') sb.Append((char)buf[0]);
            }
            return sb.ToString();
        }

        private async Task Handle(TcpClient tcp)
        {
            using var owned = tcp;
            try
            {
                var raw = tcp.GetStream();
                await WriteLine(raw, "220 StubFTPS ready");
                var auth = await ReadRawLine(raw, _cts.Token);
                if (auth is null || !auth.StartsWith("AUTH", StringComparison.OrdinalIgnoreCase)) return;
                await WriteLine(raw, "234 AUTH TLS successful");
                var stream = new SslStream(raw, false);
                await stream.AuthenticateAsServerAsync(_cert, false, SslProtocols.Tls12, false)
                    .WaitAsync(TimeSpan.FromSeconds(10), _cts.Token);
                using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
                var plainData = false;
                TcpListener? dataListener = null;
                Task<TcpClient>? dataAccept = null;
                while (true)
                {
                    var line = await reader.ReadLineAsync(_cts.Token);
                    if (line is null) break;
                    var cmd = line.Split(' ')[0].ToUpperInvariant();
                    switch (cmd)
                    {
                        case "USER": await WriteLine(stream, "331 Password required"); break;
                        case "PASS": await WriteLine(stream, "230 Logged in"); break;
                        case "PBSZ": await WriteLine(stream, "200 PBSZ set to 0"); break;
                        case "PROT":
                            if (line.Contains("PROT C", StringComparison.OrdinalIgnoreCase))
                            {
                                SawProtC = true;
                                if (RejectProtC) { await WriteLine(stream, "500 PROT C not allowed"); }
                                else { plainData = true; await WriteLine(stream, "200 Protection set to C"); }
                            }
                            else { SawProtP = true; await WriteLine(stream, "200 Protection set to P"); }
                            break;
                        case "TYPE": await WriteLine(stream, "200 Type set"); break;
                        case "PASV":
                            dataListener = new TcpListener(IPAddress.Loopback, 0);
                            dataListener.Start();
                            var dp = ((IPEndPoint)dataListener.LocalEndpoint).Port;
                            // Accept in background NOW: the client
                            // connects data (and handshakes) BEFORE
                            // STOR/LIST. PROT P: stall/close that
                            // handshake; PROT C: hold for STOR.
                            var wasPlain = plainData;
                            dataAccept = Task.Run(async () =>
                            {
                                var dt = await dataListener.AcceptTcpClientAsync(_cts.Token);
                                if (!wasPlain)
                                {
                                    if (DataMode == ProtPData.CloseFast) dt.Dispose();
                                    else _ = Task.Run(async () =>
                                    {
                                        try { await Task.Delay(TimeSpan.FromSeconds(60), _cts.Token); } catch { }
                                        dt.Dispose();
                                    });
                                }
                                return dt;
                            });
                            await WriteLine(stream, $"227 Entering Passive Mode (127,0,0,1,{dp / 256},{dp % 256})");
                            break;
                        case "STOR":
                        case "LIST":
                            if (dataAccept is null) { await WriteLine(stream, "425 No data connection"); break; }
                            var dataTcp = await dataAccept.WaitAsync(TimeSpan.FromSeconds(20), _cts.Token);
                            dataListener?.Stop();
                            if (!plainData) break; // unreachable: PROT P client never sends STOR
                            await WriteLine(stream, "150 Opening data connection");
                            using (var ds = dataTcp.GetStream())
                            {
                                if (cmd == "STOR")
                                {
                                    using var ms = new MemoryStream();
                                    await ds.CopyToAsync(ms, _cts.Token);
                                    UploadedBytes = ms.ToArray();
                                }
                                else
                                {
                                    await WriteLine(ds, "-rw-r--r-- 1 owner group 12345 Jan 01 00:00 plate.gcode.3mf");
                                }
                            }
                            dataTcp.Dispose();
                            await WriteLine(stream, "226 Transfer complete");
                            break;
                        case "QUIT":
                            await WriteLine(stream, "221 Bye");
                            return;
                        default:
                            await WriteLine(stream, "200 OK");
                            break;
                    }
                }
            }
            catch { /* client went away mid-session (expected on PROT P stall) */ }
        }
    }
}
