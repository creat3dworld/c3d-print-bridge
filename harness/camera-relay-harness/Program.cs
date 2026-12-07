// camera-relay-harness — tests for the 2026.1206.2219-live-feed build.
//
// WHAT THIS BUILD ADDS (Marlena, Dec 6, 2026 22:05: "Snapshots is a thing
// of the past"): a live camera feed — a per-printer MJPEG relay on the
// slice-service listener (GET /cam/{key}/live.mjpeg, port 8092, same
// plain-TCP listener, no new port), token-authenticated with a lowercase
// hex HMAC-SHA256(bridge API key, "live:{key}:{exp}") valid 900 s; one
// relay session per printer shared across viewers (refcounted), stopping
// when the last viewer leaves; Bambu via ffmpeg continuously against
// the RTSPS URL (stdout re-framed on SOI/EOI), U1 via the go2rtc MJPEG
// proxy (multipart parts); live_feed advertised per printer on the
// status push (CONTRACT.md §LIVE-FEED).
//
// WHAT THIS HARNESS PROVES (exit code 0 = all pass; no printer, no
// dashboard, no network beyond loopback):
//   Token — the dashboard cross-check vector (key "test-bridge-key",
//   printer "lava", exp 1796500000) matches the known HMAC; a valid
//   token passes, an expired / too-far-future / wrong-key /
//   wrong-printer / tampered / missing token fails; printer-key
//   normalization (trim + lowercase, bad chars rejected).
//   go2rtc derivation — a stream.mjpeg URL keeps itself + its src; a
//   webrtc URL maps to the MJPEG proxy + src; a bare path segment
//   becomes the src; non-HTTP / unparseable URLs derive nothing.
//   Probe — a fake multipart MJPEG server probes true; a 404 path and
//   a closed port probe false.
//   Live relay (real SliceService on 127.0.0.1:18093) — a valid token
//   streams real JPEG frames through /cam/lava/live.mjpeg (fake MJPEG
//   source) and /cam/p2s/live.mjpeg (stub ffmpeg); two concurrent
//   viewers share ONE session; both disconnects stop the relay and
//   the stub ffmpeg process is killed; bad/expired/missing/wrong
//   tokens get 401, an unknown printer key gets 404; /health and
//   /version still answer, /version lists "cam_live".
//   Config — camera_relay_fps clamps 0 -> 5, 99 -> 10.
//   LiveFeedInfo — serializes with the exact §LIVE-FEED field names.
//
// BOUNDARY (what this harness does NOT prove): no real printer runs
// here, so the RTSPS URL is never really opened (the stub ffmpeg
// ignores its arguments) and the U1's go2rtc server is never really
// probed — the fake MJPEG server stands in for both. The fps DROP
// behavior (frames above the relay rate are dropped, never queued)
// is code, not a timing assertion. The first live view on 3d1PC after
// deploy is the verification for the real RTSPS + go2rtc paths (see
// the spec). WebRTC media/ICE through the Cloudflare Tunnel is
// untested by design — the MJPEG relay is the guaranteed live path.
//
// RUN (from the bridge-machine-update dir):
//   bash harness/camera-relay-harness/run.sh
// Exit code 0 = all pass.

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using C3DBridge;

var passed = 0;
var failed = 0;
var failures = new List<string>();
void Check(string name, bool cond, string detail = "")
{
    if (cond) { passed++; Console.WriteLine($"  PASS {name}"); }
    else { failed++; failures.Add(name + (detail.Length > 0 ? $" — {detail}" : "")); Console.WriteLine($"  FAIL {name}{(detail.Length > 0 ? $" — {detail}" : "")}"); }
}
void Section(string name) => Console.WriteLine($"\n== {name} ==");

var workRoot = Path.Combine(Path.GetTempPath(), "camera-relay-harness-" + Guid.NewGuid().ToString("N")[..8]);
Directory.CreateDirectory(workRoot);
var fixturesDir = FindDir("fixtures")!;
var frame1 = await File.ReadAllBytesAsync(Path.Combine(fixturesDir, "frame1.jpg"));
var frame2 = await File.ReadAllBytesAsync(Path.Combine(fixturesDir, "frame2.jpg"));
var stubFfmpeg = Path.Combine(fixturesDir, "stub-ffmpeg.sh");
try
{
    File.SetUnixFileMode(stubFfmpeg, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
        | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
}
catch { /* Windows or a read-only FS: run.sh already chmods it */ }
var stubPidFile = Path.Combine(workRoot, "stub-ffmpeg.pid");
Environment.SetEnvironmentVariable("C3D_BRIDGE_FFMPEG", stubFfmpeg);
Environment.SetEnvironmentVariable("C3D_RELAY_STUB_PID_FILE", stubPidFile);

string? FindDir(string name)
{
    foreach (var candidate in new[]
    {
        name,
        Path.Combine("harness", "camera-relay-harness", name),
        Path.Combine(AppContext.BaseDirectory, "..", "..", name),
        Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "harness", "camera-relay-harness", name),
    })
    {
        var full = Path.GetFullPath(candidate);
        if (Directory.Exists(full)) return full;
    }
    return null!;
}

// The sandbox redirects IPv6 TCP to its egress proxy, and .NET's
// default sockets are IPv6 dual-mode, so a plain HttpClient never
// reaches loopback here (curl/TcpClient use IPv4 and work). Force an
// explicit IPv4 socket per connect. On 3d1PC there is no such redirect;
// this is a harness-only workaround for this VM.
HttpClient NewIpv4Client() => new(new SocketsHttpHandler
{
    UseProxy = false,
    ConnectCallback = async (context, ct) =>
    {
        IPAddress ip;
        if (!IPAddress.TryParse(context.DnsEndPoint.Host, out ip!))
        {
            var addrs = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
            ip = addrs.First(a => a.AddressFamily == AddressFamily.InterNetwork);
        }
        var tcp = new TcpClient(AddressFamily.InterNetwork);
        await tcp.ConnectAsync(ip, context.DnsEndPoint.Port, ct);
        return tcp.GetStream();
    },
});

async Task<bool> WaitUntilAsync(Func<bool> cond, TimeSpan timeout)
{
    var deadline = DateTime.UtcNow + timeout;
    while (DateTime.UtcNow < deadline)
    {
        if (cond()) return true;
        await Task.Delay(100);
    }
    return cond();
}

static byte[]? ExtractJpeg(List<byte> buf)
{
    var soi = -1;
    for (var i = 0; i + 1 < buf.Count; i++)
        if (buf[i] == 0xFF && buf[i + 1] == 0xD8) { soi = i; break; }
    if (soi < 0) { buf.Clear(); return null; }
    if (soi > 0) buf.RemoveRange(0, soi);
    var eoi = -1;
    for (var i = 2; i + 1 < buf.Count; i++)
        if (buf[i] == 0xFF && buf[i + 1] == 0xD9) { eoi = i; break; }
    if (eoi < 0) return null;
    var frame = buf.GetRange(0, eoi + 2).ToArray();
    buf.RemoveRange(0, eoi + 2);
    return frame.Length >= 100 && frame.Length <= 2_000_000 ? frame : null;
}

static bool IsJpeg(byte[] b) => b.Length >= 100 && b[0] == 0xFF && b[1] == 0xD8 && b[^2] == 0xFF && b[^1] == 0xD9;

async Task<List<byte[]>> ReadFramesAsync(HttpResponseMessage res, int minFrames, TimeSpan timeout, CancellationToken ct)
{
    var frames = new List<byte[]>();
    // NOTE: the stream is deliberately NOT disposed here — the caller
    // owns the response lifetime (disposing the stream would close the
    // connection and drop the viewer from the relay). The caller
    // cancels its CTS + disposes the response when the viewer leaves.
    var stream = await res.Content.ReadAsStreamAsync(ct);
    var buf = new List<byte>();
    var deadline = DateTime.UtcNow + timeout;
    var chunk = new byte[8192];
    while (frames.Count < minFrames && DateTime.UtcNow < deadline)
    {
        while (frames.Count < minFrames)
        {
            var f = ExtractJpeg(buf);
            if (f is null) break;
            frames.Add(f);
        }
        if (frames.Count >= minFrames) break;
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        readCts.CancelAfter(TimeSpan.FromSeconds(2));
        int n;
        try { n = await stream.ReadAsync(chunk, 0, chunk.Length, readCts.Token); }
        catch (OperationCanceledException) { break; }
        if (n == 0) break;
        buf.AddRange(chunk.AsSpan(0, n).ToArray());
    }
    return frames;
}

static AmsState? TestAms(string _) => null;

const string testKey = "test-bridge-key";
var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
string TokenFor(string printerKey, long exp) => CameraRelay.ComputeLiveToken(testKey, printerKey, exp);

// ---- Fake multipart MJPEG server (stands in for go2rtc) ----
var fakeServer = new FakeMjpegServer(frame1, frame2);
fakeServer.Start();

try
{
    // ---- 1. Token ----
    Section("token (HMAC-SHA256, §LIVE-FEED)");
    const string expectedVector = "d6b7da8a0554ea40c87899a2e189087ac463ff0513c699c2bbdc85b6a19db93e";
    Check("cross-check vector key=test-bridge-key lava exp=1796500000",
        CameraRelay.ComputeLiveToken("test-bridge-key", "lava", 1796500000) == expectedVector,
        CameraRelay.ComputeLiveToken("test-bridge-key", "lava", 1796500000));
    Check("valid token passes (exp now+600)",
        CameraRelay.ValidateLiveToken(testKey, "lava", TokenFor("lava", nowUnix + 600), (nowUnix + 600).ToString()));
    Check("token at the 900 s boundary passes (exp now+900)",
        CameraRelay.ValidateLiveToken(testKey, "lava", TokenFor("lava", nowUnix + 900), (nowUnix + 900).ToString()));
    Check("token past the 900 s window fails (exp now+901)",
        !CameraRelay.ValidateLiveToken(testKey, "lava", TokenFor("lava", nowUnix + 901), (nowUnix + 901).ToString()));
    Check("expired token fails (exp now-10)",
        !CameraRelay.ValidateLiveToken(testKey, "lava", TokenFor("lava", nowUnix - 10), (nowUnix - 10).ToString()));
    Check("token expiring now fails (exp now)",
        !CameraRelay.ValidateLiveToken(testKey, "lava", TokenFor("lava", nowUnix), nowUnix.ToString()));
    Check("wrong API key fails",
        !CameraRelay.ValidateLiveToken("other-key", "lava", TokenFor("lava", nowUnix + 600), (nowUnix + 600).ToString()));
    Check("token for another printer fails",
        !CameraRelay.ValidateLiveToken(testKey, "lava", TokenFor("p2s", nowUnix + 600), (nowUnix + 600).ToString()));
    var good = TokenFor("lava", nowUnix + 600);
    var tampered = (good[0] == 'a' ? 'b' : 'a') + good[1..];
    Check("tampered token fails",
        !CameraRelay.ValidateLiveToken(testKey, "lava", tampered, (nowUnix + 600).ToString()));
    Check("missing token fails",
        !CameraRelay.ValidateLiveToken(testKey, "lava", null, (nowUnix + 600).ToString()));
    Check("non-numeric exp fails",
        !CameraRelay.ValidateLiveToken(testKey, "lava", good, "soon"));
    Check("empty API key fails",
        !CameraRelay.ValidateLiveToken("", "lava", good, (nowUnix + 600).ToString()));
    Check("uppercase hex token still validates (normalized to lowercase)",
        CameraRelay.ValidateLiveToken(testKey, "lava", good.ToUpperInvariant(), (nowUnix + 600).ToString()));
    Check("printer-key normalization trims + lowercases",
        CameraRelay.NormalizePrinterKey(" Lava ") == "lava");
    Check("printer-key normalization keeps dashes/digits",
        CameraRelay.NormalizePrinterKey("P2S-01") == "p2s-01");
    Check("printer-key normalization rejects slashes",
        CameraRelay.NormalizePrinterKey("bad/key") == "");
    Check("printer-key normalization rejects empty",
        CameraRelay.NormalizePrinterKey("   ") == "");

    // ---- 2. go2rtc derivation ----
    Section("go2rtc MJPEG derivation");
    var d1 = CameraRelay.DeriveGo2rtcMjpeg("http://10.0.0.231:1984/api/stream.mjpeg?src=camera");
    Check("stream.mjpeg URL keeps itself + src",
        d1.MjpegUrl == "http://10.0.0.231:1984/api/stream.mjpeg?src=camera" && d1.StreamName == "camera" && d1.Go2rtcBase == "http://10.0.0.231:1984",
        $"mjpeg={d1.MjpegUrl} src={d1.StreamName} base={d1.Go2rtcBase}");
    var d2 = CameraRelay.DeriveGo2rtcMjpeg("http://10.0.0.231:1984/api/webrtc?src=cam1");
    Check("webrtc URL maps to the MJPEG proxy + src",
        d2.MjpegUrl == "http://10.0.0.231:1984/api/stream.mjpeg?src=cam1" && d2.StreamName == "cam1" && d2.Go2rtcBase == "http://10.0.0.231:1984",
        $"mjpeg={d2.MjpegUrl} src={d2.StreamName}");
    var d3 = CameraRelay.DeriveGo2rtcMjpeg("http://10.0.0.231:1984/camera");
    Check("bare path segment becomes the src",
        d3.MjpegUrl == "http://10.0.0.231:1984/api/stream.mjpeg?src=camera" && d3.StreamName == "camera",
        $"mjpeg={d3.MjpegUrl} src={d3.StreamName}");
    var d4 = CameraRelay.DeriveGo2rtcMjpeg("https://10.0.0.231:1984/api/stream.mjpeg");
    Check("stream.mjpeg with no src keeps itself, empty src",
        d4.MjpegUrl == "https://10.0.0.231:1984/api/stream.mjpeg" && d4.StreamName == "",
        $"mjpeg={d4.MjpegUrl} src='{d4.StreamName}'");
    var d5 = CameraRelay.DeriveGo2rtcMjpeg("not a url");
    Check("unparseable URL derives nothing",
        d5.MjpegUrl is null && d5.StreamName is null && d5.Go2rtcBase is null);
    var d6 = CameraRelay.DeriveGo2rtcMjpeg(null);
    Check("null URL derives nothing",
        d6.MjpegUrl is null && d6.StreamName is null && d6.Go2rtcBase is null);
    var d7 = CameraRelay.DeriveGo2rtcMjpeg("rtsps://bblp:code@10.0.0.127:322/streaming/live/1");
    Check("non-HTTP URL derives nothing",
        d7.MjpegUrl is null && d7.StreamName is null && d7.Go2rtcBase is null);

    // ---- 3. Probe ----
    Section("MJPEG probe (fake go2rtc server)");
    var probeCfg = new BridgeConfig { CameraRelayFps = 5 };
    var probeRelay = new CameraRelay(() => probeCfg, () => testKey, _ => null);
    Check("probe of a real multipart MJPEG stream passes",
        await probeRelay.ProbeMjpegAsync($"http://127.0.0.1:{fakeServer.Port}/stream", CancellationToken.None));
    Check("probe of a 404 path fails",
        !await probeRelay.ProbeMjpegAsync($"http://127.0.0.1:{fakeServer.Port}/nope", CancellationToken.None));
    Check("probe of a closed port fails",
        !await probeRelay.ProbeMjpegAsync("http://127.0.0.1:1/stream", CancellationToken.None));
    Check("probe repeats (cached path) with the same answer",
        await probeRelay.ProbeMjpegAsync($"http://127.0.0.1:{fakeServer.Port}/stream", CancellationToken.None));

    // ---- 4. Live relay via the real SliceService ----
    Section("live relay (SliceService :18093, fake MJPEG + stub ffmpeg)");
    var testPort = 18093;
    var cfg = new BridgeConfig { SliceServicePort = testPort, SliceServiceBind = "loopback", CameraRelayFps = 5 };
    CameraRelaySource? ResolveSource(string key) => key switch
    {
        "lava" => new CameraRelaySource { Kind = "mjpeg-http", MjpegUrl = $"http://127.0.0.1:{fakeServer.Port}/stream" },
        "p2s" => new CameraRelaySource { Kind = "ffmpeg-rtsp", RtspUrls = new[] { "rtsps://bblp:fake@127.0.0.1:322/streaming/live/1" } },
        _ => null,
    };
    var relay = new CameraRelay(() => cfg, () => testKey, ResolveSource);
    var service = new SliceService(cfg, () => testKey, TestAms, null, relay);
    var jobRoot = Path.Combine(Config.TempDir, "slice-service");
    if (Directory.Exists(jobRoot)) Directory.Delete(jobRoot, recursive: true);
    service.Start();
    Check("service starts and reports running", service.Status == "running", service.Status);
    Check("service binds loopback only", service.BoundAddresses.Count == 1 && service.BoundAddresses[0] == "127.0.0.1",
        $"bound={string.Join(",", service.BoundAddresses)}");

    using var http = NewIpv4Client();
    string LiveUrl(string key, long exp) =>
        $"http://127.0.0.1:{testPort}/cam/{key}/live.mjpeg?token={CameraRelay.ComputeLiveToken(testKey, key, exp)}&exp={exp}";

    // Valid MJPEG stream (lava).
    var exp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 600;
    using var lavaCts = new CancellationTokenSource();
    var lavaRes = await http.GetAsync(LiveUrl("lava", exp), HttpCompletionOption.ResponseHeadersRead, lavaCts.Token);
    Check("valid token streams 200 multipart MJPEG (lava)",
        lavaRes.StatusCode == HttpStatusCode.OK
        && (lavaRes.Content.Headers.ContentType?.MediaType ?? "").Contains("multipart/x-mixed-replace"),
        $"status={(int)lavaRes.StatusCode} ct={lavaRes.Content.Headers.ContentType?.MediaType}");
    var lavaFrames = await ReadFramesAsync(lavaRes, 2, TimeSpan.FromSeconds(10), lavaCts.Token);
    Check("two JPEG frames arrive through the relay (lava)",
        lavaFrames.Count >= 2 && lavaFrames.All(IsJpeg), $"got={lavaFrames.Count}");
    Check("frames are distinct (fake server alternates frame1/frame2)",
        lavaFrames.Count >= 2 && lavaFrames[0].Length != lavaFrames[1].Length,
        lavaFrames.Count >= 2 ? $"lens={lavaFrames[0].Length},{lavaFrames[1].Length}" : "no frames");
    Check("one viewer is counted while streaming",
        relay.ActiveViewerCount == 1 && relay.IsProducing("lava"),
        $"viewers={relay.ActiveViewerCount} producing={relay.IsProducing("lava")}");

    // Second concurrent viewer shares the session.
    using var lavaCts2 = new CancellationTokenSource();
    var lavaRes2 = await http.GetAsync(LiveUrl("lava", exp), HttpCompletionOption.ResponseHeadersRead, lavaCts2.Token);
    Check("second viewer also streams 200", lavaRes2.StatusCode == HttpStatusCode.OK, $"status={(int)lavaRes2.StatusCode}");
    var lavaFrames2 = await ReadFramesAsync(lavaRes2, 1, TimeSpan.FromSeconds(10), lavaCts2.Token);
    Check("second viewer gets a frame", lavaFrames2.Count >= 1 && lavaFrames2.All(IsJpeg), $"got={lavaFrames2.Count}");
    Check("two viewers share ONE session (refcount 2, one key)",
        relay.ActiveViewerCount == 2 && relay.ActiveKeys.Count == 1 && relay.ActiveKeys[0] == "lava",
        $"viewers={relay.ActiveViewerCount} keys={string.Join(",", relay.ActiveKeys)}");

    // Both disconnect: the relay stops.
    var closedBefore = fakeServer.ConnectionsClosed;
    lavaCts.Cancel();
    lavaCts2.Cancel();
    lavaRes.Dispose();
    lavaRes2.Dispose();
    var stopped = await WaitUntilAsync(() => relay.ActiveViewerCount == 0 && !relay.IsProducing("lava"), TimeSpan.FromSeconds(5));
    Check("relay stops when the last viewer disconnects (lava)", stopped,
        $"viewers={relay.ActiveViewerCount} producing={relay.IsProducing("lava")}");
    var serverSawDisconnect = await WaitUntilAsync(() => fakeServer.ConnectionsClosed >= closedBefore + 1, TimeSpan.FromSeconds(5));
    Check("fake MJPEG server saw the viewer disconnect (one upstream connection per session)", serverSawDisconnect,
        $"closed={fakeServer.ConnectionsClosed} (was {closedBefore})");

    // Auth failures.
    var noToken = await http.GetAsync($"http://127.0.0.1:{testPort}/cam/lava/live.mjpeg", HttpCompletionOption.ResponseHeadersRead);
    Check("missing token gets 401", noToken.StatusCode == HttpStatusCode.Unauthorized, $"status={(int)noToken.StatusCode}");
    noToken.Dispose();
    var badToken = await http.GetAsync($"http://127.0.0.1:{testPort}/cam/lava/live.mjpeg?token=deadbeef&exp={exp}", HttpCompletionOption.ResponseHeadersRead);
    Check("bad token gets 401", badToken.StatusCode == HttpStatusCode.Unauthorized, $"status={(int)badToken.StatusCode}");
    badToken.Dispose();
    var expiredExp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 10;
    var expired = await http.GetAsync(LiveUrl("lava", expiredExp), HttpCompletionOption.ResponseHeadersRead);
    Check("expired token gets 401", expired.StatusCode == HttpStatusCode.Unauthorized, $"status={(int)expired.StatusCode}");
    expired.Dispose();
    var farExp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 3600;
    var far = await http.GetAsync(LiveUrl("lava", farExp), HttpCompletionOption.ResponseHeadersRead);
    Check("too-far-future token gets 401", far.StatusCode == HttpStatusCode.Unauthorized, $"status={(int)far.StatusCode}");
    far.Dispose();
    var wrongPrinter = await http.GetAsync(
        $"http://127.0.0.1:{testPort}/cam/lava/live.mjpeg?token={CameraRelay.ComputeLiveToken(testKey, "p2s", exp)}&exp={exp}",
        HttpCompletionOption.ResponseHeadersRead);
    Check("token for another printer gets 401", wrongPrinter.StatusCode == HttpStatusCode.Unauthorized, $"status={(int)wrongPrinter.StatusCode}");
    wrongPrinter.Dispose();
    var unknownExp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 600;
    var unknown = await http.GetAsync(LiveUrl("nope", unknownExp), HttpCompletionOption.ResponseHeadersRead);
    Check("unknown printer key gets 404 (valid token, no source)", unknown.StatusCode == HttpStatusCode.NotFound, $"status={(int)unknown.StatusCode}");
    unknown.Dispose();
    var badKeyChars = await http.GetAsync(
        $"http://127.0.0.1:{testPort}/cam/bad%2Fkey/live.mjpeg?token={CameraRelay.ComputeLiveToken(testKey, "bad/key", unknownExp)}&exp={unknownExp}",
        HttpCompletionOption.ResponseHeadersRead);
    Check("printer key with a slash gets 404", badKeyChars.StatusCode == HttpStatusCode.NotFound, $"status={(int)badKeyChars.StatusCode}");
    badKeyChars.Dispose();

    // ffmpeg path (p2s, stub ffmpeg).
    using var p2sCts = new CancellationTokenSource();
    var p2sExp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 600;
    var p2sRes = await http.GetAsync(LiveUrl("p2s", p2sExp), HttpCompletionOption.ResponseHeadersRead, p2sCts.Token);
    Check("valid token streams 200 multipart MJPEG (p2s, stub ffmpeg)",
        p2sRes.StatusCode == HttpStatusCode.OK
        && (p2sRes.Content.Headers.ContentType?.MediaType ?? "").Contains("multipart/x-mixed-replace"),
        $"status={(int)p2sRes.StatusCode}");
    var p2sFrames = await ReadFramesAsync(p2sRes, 2, TimeSpan.FromSeconds(15), p2sCts.Token);
    Check("two JPEG frames arrive through the ffmpeg path (p2s)",
        p2sFrames.Count >= 2 && p2sFrames.All(IsJpeg), $"got={p2sFrames.Count}");
    Check("ffmpeg relay is producing while viewed", relay.IsProducing("p2s") && relay.ActiveViewerCount == 1,
        $"producing={relay.IsProducing("p2s")} viewers={relay.ActiveViewerCount}");
    int? stubPid = null;
    if (File.Exists(stubPidFile) && int.TryParse(await File.ReadAllTextAsync(stubPidFile), out var pid)) stubPid = pid;
    Check("stub ffmpeg wrote its PID file", stubPid is not null, $"pid={stubPid}");
    p2sCts.Cancel();
    p2sRes.Dispose();
    var p2sStopped = await WaitUntilAsync(() => relay.ActiveViewerCount == 0 && !relay.IsProducing("p2s"), TimeSpan.FromSeconds(5));
    Check("ffmpeg relay stops when the last viewer disconnects (p2s)", p2sStopped,
        $"viewers={relay.ActiveViewerCount} producing={relay.IsProducing("p2s")}");
    var stubDead = stubPid is null || await WaitUntilAsync(() =>
    {
        try { using var p = Process.GetProcessById(stubPid.Value); return p.HasExited; }
        catch { return true; }
    }, TimeSpan.FromSeconds(5));
    Check("stub ffmpeg process is killed when the relay stops", stubDead, $"pid={stubPid}");

    // Service intact.
    var health = await http.GetAsync($"http://127.0.0.1:{testPort}/health");
    Check("/health still answers 200", health.StatusCode == HttpStatusCode.OK, $"status={(int)health.StatusCode}");
    health.Dispose();
    var version = await http.GetAsync($"http://127.0.0.1:{testPort}/version");
    var versionJson = version.StatusCode == HttpStatusCode.OK ? await version.Content.ReadAsStringAsync() : "";
    Check("/version lists cam_live in features",
        versionJson.Contains("cam_live"), versionJson.Length > 200 ? versionJson[..200] : versionJson);
    version.Dispose();
    service.Stop();

    // ---- 5. Config clamp ----
    Section("config (camera_relay_fps clamp)");
    var fps0 = new CameraRelay(() => new BridgeConfig { CameraRelayFps = 0 }, () => testKey, _ => null);
    Check("fps 0 clamps to the 5 default", fps0.RelayFps == 5, $"fps={fps0.RelayFps}");
    var fps99 = new CameraRelay(() => new BridgeConfig { CameraRelayFps = 99 }, () => testKey, _ => null);
    Check("fps 99 clamps to 10", fps99.RelayFps == 10, $"fps={fps99.RelayFps}");
    var fps3 = new CameraRelay(() => new BridgeConfig { CameraRelayFps = 3 }, () => testKey, _ => null);
    Check("fps 3 stays 3", fps3.RelayFps == 3, $"fps={fps3.RelayFps}");

    // ---- 6. LiveFeedInfo JSON shape ----
    Section("live_feed JSON shape (§LIVE-FEED)");
    var feed = new LiveFeedInfo
    {
        RelayPath = "/cam/lava/live.mjpeg",
        TunnelBase = "https://cam.creat3dworld.com",
        WebrtcUrl = "https://cam-u1.creat3dworld.com",
        WebrtcSrc = "camera",
        FeedType = "webrtc",
    };
    var feedJson = JsonSerializer.Serialize(feed);
    Check("live_feed serializes with the exact §LIVE-FEED field names",
        feedJson.Contains("\"relay_path\":\"/cam/lava/live.mjpeg\"")
        && feedJson.Contains("\"tunnel_base\":\"https://cam.creat3dworld.com\"")
        && feedJson.Contains("\"webrtc_url\":\"https://cam-u1.creat3dworld.com\"")
        && feedJson.Contains("\"webrtc_src\":\"camera\"")
        && feedJson.Contains("\"feed_type\":\"webrtc\""),
        feedJson);
    var emptyFeedJson = JsonSerializer.Serialize(new LiveFeedInfo());
    Check("default live_feed is all-empty with feed_type none",
        emptyFeedJson.Contains("\"relay_path\":\"\"") && emptyFeedJson.Contains("\"feed_type\":\"none\""),
        emptyFeedJson);
}
finally
{
    fakeServer.Dispose();
    try { Directory.Delete(workRoot, recursive: true); } catch { /* best effort */ }
}

Console.WriteLine($"\n{(failed == 0 ? "ALL PASS" : "FAILURES")}: {passed} passed, {failed} failed.");
if (failed > 0)
{
    Console.WriteLine("Failed checks:");
    foreach (var f in failures) Console.WriteLine($"  - {f}");
}
return failed == 0 ? 0 : 1;

// ---- Fake multipart MJPEG server (stands in for go2rtc) ----
sealed class FakeMjpegServer : IDisposable
{
    private readonly TcpListener _listener;
    private readonly byte[] _frame1;
    private readonly byte[] _frame2;
    private readonly CancellationTokenSource _cts = new();
    private Task? _acceptTask;
    public int Port { get; }
    public int ConnectionsAccepted;
    public int ConnectionsClosed;

    public FakeMjpegServer(byte[] frame1, byte[] frame2)
    {
        _frame1 = frame1;
        _frame2 = frame2;
        // Plain IPv4 loopback: the relay's HTTP client connects with an
        // explicit IPv4 socket (the VM loopback quirk — see
        // CameraRelay.CreateHttpClient), and an IPv6Any stub is
        // unreachable from an IPv4-forced client in this VM
        // (connection refused, proven by the first harness run).
        _listener = new TcpListener(IPAddress.Loopback, 0);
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
            catch { return; }
            Interlocked.Increment(ref ConnectionsAccepted);
            _ = HandleAsync(client);
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        try
        {
            using (client)
            {
                var stream = client.GetStream();
                var header = await ReadHeadersAsync(stream, _cts.Token);
                if (header is null) return;
                var path = header.Split("\r\n")[0].Split(' ').ElementAtOrDefault(1) ?? "/";
                if (path != "/stream")
                {
                    var notFound = Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(notFound, _cts.Token);
                    return;
                }
                var head = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: multipart/x-mixed-replace; boundary=fakeboundary\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(head, _cts.Token);
                var n = 0;
                while (!_cts.IsCancellationRequested)
                {
                    var frame = n % 2 == 0 ? _frame1 : _frame2;
                    n++;
                    var partHead = Encoding.ASCII.GetBytes($"--fakeboundary\r\nContent-Type: image/jpeg\r\nContent-Length: {frame.Length}\r\n\r\n");
                    await stream.WriteAsync(partHead, _cts.Token);
                    await stream.WriteAsync(frame, _cts.Token);
                    await stream.WriteAsync(new byte[] { (byte)'\r', (byte)'\n' }, _cts.Token);
                    await stream.FlushAsync(_cts.Token);
                    // One part every 300 ms: slower than the relay's
                    // 5 fps cap interval (200 ms), so consecutive
                    // frames pass the cap and alternate frame1/frame2.
                    await Task.Delay(300, _cts.Token);
                }
            }
        }
        catch { /* client went away or server stopping */ }
        finally { Interlocked.Increment(ref ConnectionsClosed); }
    }

    private async Task<string?> ReadHeadersAsync(NetworkStream stream, CancellationToken ct)
    {
        var bytes = new List<byte>(4096);
        var tail = new byte[4];
        var tailLen = 0;
        var one = new byte[1];
        while (true)
        {
            var read = await stream.ReadAsync(one, 0, 1, ct);
            if (read == 0) return null;
            bytes.Add(one[0]);
            if (bytes.Count > 64 * 1024) return null;
            if (tailLen < 4) tail[tailLen++] = one[0];
            else { tail[0] = tail[1]; tail[1] = tail[2]; tail[2] = tail[3]; tail[3] = one[0]; }
            if (tailLen == 4 && tail[0] == '\r' && tail[1] == '\n' && tail[2] == '\r' && tail[3] == '\n')
                break;
        }
        return Encoding.ASCII.GetString(bytes.ToArray());
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { /* best effort */ }
        try { _listener.Stop(); } catch { /* best effort */ }
        try { _acceptTask?.Wait(TimeSpan.FromSeconds(2)); } catch { /* best effort */ }
    }
}
