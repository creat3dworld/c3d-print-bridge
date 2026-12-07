// C3D Print Bridge — live camera relay (2026.1206.2219-live-feed,
// Marlena Dec 6, 2026 22:05: "Snapshots is a thing of the past").
//
// Replaces snapshots with a LIVE feed: a per-printer MJPEG relay on the
// slice-service listener (same plain-TCP listener, port 8092 — no new
// port, no elevation, no HttpListener). One relay session per printer,
// shared across viewers (refcounted); the producer stops when the last
// viewer disconnects, so an idle printer costs nothing.
//
// Sources:
//  - Bambu: ffmpeg run CONTINUOUSLY against the RTSPS URL (the same
//    ladder + access code the snapshot grab uses), its concatenated
//    JPEG stdout re-framed on SOI/EOI markers. ffmpeg resolves the
//    same way as the grab (C:\C3D_Bridge\tools\ffmpeg\bin\ffmpeg.exe,
//    else ffmpeg on PATH), with a C3D_BRIDGE_FFMPEG override for the
//    harness stub. The RTSP URL embeds the LAN access code: it is
//    built in memory only and NEVER logged, and ffmpeg's stderr is
//    drained but never logged either (it echoes the input URL).
//  - U1 / MJPEG: the go2rtc MJPEG proxy ({go2rtc-base}/api/stream.mjpeg
//    ?src={name}), or any plain MJPEG HTTP stream, re-framed from its
//    multipart parts (Content-Length when present, boundary scan when
//    not). The Worker probes the derived URL first and advertises no
//    relay when the probe fails — a relay that cannot stream is never
//    advertised.
//
// Auth: the dashboard builds the URL as
// {tunnel_base}{relay_path}?token={token}&exp={exp}; token is lowercase
// hex HMAC-SHA256 with key = bridge API key, message =
// "live:{printer-key}:{exp}", exp = unix seconds, valid 900 s. The
// bridge recomputes the HMAC, compares in constant time, and requires
// exp in the future and within 900 s. No token, no stream — the relay
// endpoint is never open.
//
// Frames are capped at CameraRelayFps (default 5, clamp 1-10): the
// ffmpeg source slices at that rate (-vf fps=N) and the MJPEG proxy
// path drops frames above it, so a 30 fps camera never floods the
// tunnel or the viewer.
//
// Wire contract: CONTRACT.md §LIVE-FEED (live_feed on the status push).

using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;

namespace C3DBridge;

/// <summary>One printer's relay source, resolved by the Worker from the
/// live adapter set by normalized serial key. The RTSP URLs embed the
/// LAN access code (Bambu) — they are built in memory only and must
/// never be logged, serialized, or sent to the dashboard.</summary>
public sealed record CameraRelaySource
{
    /// <summary>"ffmpeg-rtsp" (Bambu) or "mjpeg-http" (U1 go2rtc / MJPEG).</summary>
    public required string Kind { get; init; }
    /// <summary>ffmpeg-rtsp: RTSPS URLs to try in order (camera-host ladder).</summary>
    public IReadOnlyList<string> RtspUrls { get; init; } = Array.Empty<string>();
    /// <summary>mjpeg-http: the MJPEG stream URL (go2rtc proxy or plain MJPEG).</summary>
    public string MjpegUrl { get; init; } = "";
}

/// <summary>One viewer's handle on a relay session. Dispose (or await-
/// using) releases the viewer; the relay stops its producer when the
/// last viewer leaves.</summary>
public sealed class CameraRelayHandle : IAsyncDisposable
{
    private readonly CameraRelay _relay;
    private readonly CameraRelay.RelaySession _session;
    private bool _released;

    internal CameraRelayHandle(CameraRelay relay, CameraRelay.RelaySession session)
    {
        _relay = relay;
        _session = session;
    }

    /// <summary>Frames as they arrive (JPEG bytes, SOI..EOI). Ends when
    /// the producer stops (source ended / last viewer left / relay
    /// stopped) or the token cancels.</summary>
    public IAsyncEnumerable<byte[]> ReadFramesAsync(CancellationToken ct)
        => _session.Frames.Reader.ReadAllAsync(ct);

    public ValueTask DisposeAsync()
    {
        if (!_released)
        {
            _released = true;
            _relay.ReleaseSession(_session);
        }
        return ValueTask.CompletedTask;
    }
}

public sealed class CameraRelay
{
    /// <summary>Token validity window, seconds (CONTRACT.md §LIVE-FEED).</summary>
    public const int TokenValiditySeconds = 900;
    private static readonly TimeSpan ProbeOkTtl = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ProbeFailTtl = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan FirstFrameTimeout = TimeSpan.FromSeconds(15);

    private readonly Func<BridgeConfig> _getConfig;
    private readonly Func<string?> _getApiKey;
    private readonly Func<string, CameraRelaySource?> _resolveSource;
    private readonly HttpClient _http;
    private readonly object _lock = new();
    private readonly Dictionary<string, RelaySession> _sessions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (bool Ok, DateTime Utc)> _probeCache = new(StringComparer.Ordinal);

    internal sealed class RelaySession
    {
        public required string Key { get; init; }
        public int RefCount;
        public Channel<byte[]> Frames = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(2)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
        });
        public CancellationTokenSource Cts = new();
        public Task? ProducerTask;
        public DateTime LastFrameUtc = DateTime.MinValue;
    }

    public CameraRelay(Func<BridgeConfig> getConfig, Func<string?> getApiKey, Func<string, CameraRelaySource?> resolveSource)
    {
        _getConfig = getConfig;
        _getApiKey = getApiKey;
        _resolveSource = resolveSource;
        _http = CreateHttpClient();
    }

    /// <summary>Frames per second the relay sends (config
    /// camera_relay_fps, default 5, clamped 1-10).</summary>
    public int RelayFps
    {
        get
        {
            var fps = _getConfig().CameraRelayFps;
            if (fps <= 0) fps = 5;
            return Math.Clamp(fps, 1, 10);
        }
    }

    /// <summary>Current viewer count across all sessions (diagnostics).</summary>
    public int ActiveViewerCount
    {
        get { lock (_lock) return _sessions.Values.Sum(s => s.RefCount); }
    }

    /// <summary>Printer keys with a live session (diagnostics).</summary>
    public IReadOnlyList<string> ActiveKeys
    {
        get { lock (_lock) return _sessions.Keys.ToList(); }
    }

    /// <summary>True while the session for this key has a running
    /// producer (diagnostics / harness).</summary>
    public bool IsProducing(string key)
    {
        lock (_lock)
            return _sessions.TryGetValue(key, out var s)
                && s.ProducerTask is not null && !s.ProducerTask.IsCompleted;
    }

    /// <summary>True when the resolver has a source for this key right
    /// now (the relay could stream it). Lets the HTTP layer answer
    /// 404 for an unknown / unstreamable printer instead of 503.</summary>
    public bool HasSource(string key)
    {
        try { return _resolveSource(key) is not null; }
        catch { return false; }
    }

    /// <summary>Stop every session (service shutdown / listener rebuild).
    /// Viewers already streaming see their channel complete.</summary>
    public void Stop()
    {
        List<RelaySession> sessions;
        lock (_lock)
        {
            sessions = _sessions.Values.ToList();
            _sessions.Clear();
        }
        foreach (var s in sessions)
        {
            try { s.Cts.Cancel(); } catch { /* best effort */ }
        }
    }

    // ---- Token (CONTRACT.md §LIVE-FEED) ----

    /// <summary>Lowercase hex HMAC-SHA256(apiKey, "live:{key}:{exp}").
    /// Pure function, so the harness pins the dashboard cross-check
    /// vector without a bridge running.</summary>
    public static string ComputeLiveToken(string apiKey, string printerKey, long expUnix)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(apiKey));
        var msg = Encoding.UTF8.GetBytes($"live:{printerKey}:{expUnix}");
        return Convert.ToHexString(hmac.ComputeHash(msg)).ToLowerInvariant();
    }

    /// <summary>Validate a live token: recompute the HMAC, compare in
    /// constant time, require exp in the future and within 900 s.
    /// Anything else fails with no detail (the caller answers 401).</summary>
    public static bool ValidateLiveToken(string apiKey, string printerKey, string? token, string? expText)
        => ValidateLiveToken(apiKey, printerKey, token, expText, DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    internal static bool ValidateLiveToken(string apiKey, string printerKey, string? token, string? expText, long nowUnix)
    {
        if (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(token) || string.IsNullOrWhiteSpace(expText))
            return false;
        if (!long.TryParse(expText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var exp))
            return false;
        if (exp <= nowUnix) return false;
        if (exp - nowUnix > TokenValiditySeconds) return false;
        var expected = ComputeLiveToken(apiKey, printerKey, exp);
        var a = Encoding.UTF8.GetBytes(token.Trim().ToLowerInvariant());
        var b = Encoding.UTF8.GetBytes(expected);
        if (a.Length != b.Length) return false;
        return CryptographicOperations.FixedTimeEquals(a, b);
    }

    /// <summary>Normalize a printer key for the /cam/{key}/live.mjpeg
    /// path: trim + lowercase (the dashboard's norm_serial form).
    /// "" when the key is empty, too long, or carries anything but
    /// [a-z0-9._-] — such a path never matches a printer.</summary>
    public static string NormalizePrinterKey(string? key)
    {
        var k = (key ?? "").Trim().ToLowerInvariant();
        if (k.Length == 0 || k.Length > 64) return "";
        foreach (var c in k)
            if (!(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_' or '.'))
                return "";
        return k;
    }

    // ---- go2rtc derivation ----

    /// <summary>Derive the go2rtc MJPEG proxy URL + stream name from a
    /// discovered stream URL (Moonraker webcam list). go2rtc serves
    /// MJPEG at {base}/api/stream.mjpeg?src={name}. The stream name
    /// comes from the query `src` first, else the last path segment.
    /// Returns (null, null, null) when the URL is not an absolute
    /// http(s) URL, and a null MjpegUrl when the stream cannot be
    /// named (a bare /api/stream.mjpeg with no src still returns
    /// itself as the MJPEG URL with an empty name). Pure function —
    /// the harness pins the derivation without a printer.</summary>
    public static (string? MjpegUrl, string? StreamName, string? Go2rtcBase) DeriveGo2rtcMjpeg(string? streamUrl)
    {
        if (string.IsNullOrWhiteSpace(streamUrl)) return (null, null, null);
        if (!Uri.TryCreate(streamUrl.Trim(), UriKind.Absolute, out var uri)) return (null, null, null);
        if (uri.Scheme is not ("http" or "https")) return (null, null, null);
        var go2rtcBase = $"{uri.Scheme}://{uri.Host}{(uri.IsDefaultPort ? "" : ":" + uri.Port)}";
        string? src = null;
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var name = eq >= 0 ? pair[..eq] : pair;
            if (string.Equals(name, "src", StringComparison.OrdinalIgnoreCase))
            {
                src = eq >= 0 ? Uri.UnescapeDataString(pair[(eq + 1)..]) : "";
                break;
            }
        }
        if (string.IsNullOrWhiteSpace(src))
        {
            var segs = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var last = segs.Length > 0 ? segs[^1] : "";
            // A bare endpoint name is not a stream name.
            src = last is "stream.mjpeg" or "webrtc" or "stream" or "mjpeg" or "api" ? "" : last;
        }
        var path = uri.AbsolutePath;
        if (path.EndsWith("/api/stream.mjpeg", StringComparison.OrdinalIgnoreCase))
            return (streamUrl.Trim(), src, go2rtcBase);
        if (string.IsNullOrWhiteSpace(src)) return (null, "", go2rtcBase);
        return ($"{go2rtcBase}/api/stream.mjpeg?src={Uri.EscapeDataString(src)}", src, go2rtcBase);
    }

    // ---- MJPEG probe ----

    /// <summary>Probe an MJPEG URL: GET it and confirm the first bytes
    /// are a real multipart MJPEG stream (multipart content-type, or
    /// a JPEG SOI in the first bytes). Cached 10 minutes on success,
    /// 2 minutes on failure (a sleeping U1 camera may wake right
    /// after a failed probe). Never throws, never logs the URL.</summary>
    public async Task<bool> ProbeMjpegAsync(string url, CancellationToken ct)
    {
        lock (_lock)
        {
            if (_probeCache.TryGetValue(url, out var hit))
            {
                var ttl = hit.Ok ? ProbeOkTtl : ProbeFailTtl;
                if (DateTime.UtcNow - hit.Utc < ttl) return hit.Ok;
            }
        }
        var ok = await ProbeMjpegUncachedAsync(url, ct);
        lock (_lock) { _probeCache[url] = (ok, DateTime.UtcNow); }
        return ok;
    }

    private async Task<bool> ProbeMjpegUncachedAsync(string url, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!res.IsSuccessStatusCode) return false;
            var mediaType = res.Content.Headers.ContentType?.MediaType ?? "";
            var isMultipart = mediaType.Contains("multipart/x-mixed-replace", StringComparison.OrdinalIgnoreCase);
            await using var stream = await res.Content.ReadAsStreamAsync(timeout.Token);
            var buf = new byte[8192];
            var read = 0;
            try { read = await stream.ReadAsync(buf, 0, buf.Length, timeout.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* first-bytes timeout */ }
            if (read <= 0) return false;
            var hasSoi = IndexOfPair(buf, read, 0xFF, 0xD8, 0) >= 0;
            return isMultipart || hasSoi;
        }
        catch
        {
            return false;
        }
    }

    // ---- Sessions ----

    /// <summary>Acquire a viewer handle for a printer key. Starts the
    /// producer on the first viewer and waits for its first frame (up
    /// to 15 s); null when the printer has no source or the source
    /// yields no frame — the caller answers 503, never an empty
    /// stream. The handle must be disposed (await-using) to release
    /// the viewer.</summary>
    public async Task<CameraRelayHandle?> AcquireAsync(string key, CancellationToken ct)
    {
        RelaySession? session;
        var isNew = false;
        CameraRelaySource? source = null;
        lock (_lock) { isNew = !_sessions.TryGetValue(key, out session); }
        if (isNew)
        {
            source = _resolveSource(key);
            if (source is null) return null;
            lock (_lock)
            {
                if (_sessions.TryGetValue(key, out var existing))
                {
                    session = existing;
                    isNew = false;
                }
                else
                {
                    session = new RelaySession { Key = key };
                    _sessions[key] = session;
                }
            }
        }
        lock (_lock) { session!.RefCount++; }
        if (isNew)
        {
            var started = await StartProducerAsync(session, source!, ct);
            if (!started)
            {
                ReleaseSession(session);
                return null;
            }
        }
        return new CameraRelayHandle(this, session);
    }

    internal void ReleaseSession(RelaySession session)
    {
        var stop = false;
        lock (_lock)
        {
            session.RefCount--;
            if (session.RefCount <= 0)
            {
                stop = true;
                if (_sessions.TryGetValue(session.Key, out var cur) && ReferenceEquals(cur, session))
                    _sessions.Remove(session.Key);
            }
        }
        if (stop)
        {
            try { session.Cts.Cancel(); } catch { /* best effort */ }
            Program.Log($"[camera-relay] Relay for '{session.Key}' stopped (last viewer left).");
        }
    }

    private async Task<bool> StartProducerAsync(RelaySession session, CameraRelaySource source, CancellationToken ct)
    {
        ICameraFrameSource producer;
        try { producer = CreateSource(source); }
        catch (Exception ex)
        {
            Program.Log($"[camera-relay] Relay for '{session.Key}' could not start ({ex.GetType().Name}).");
            return false;
        }
        session.ProducerTask = Task.Run(() => ProducerLoopAsync(session, producer, session.Cts.Token));
        // Wait for the first frame: a source that yields nothing in
        // 15 s is not a live relay — fail fast (503) instead of
        // holding a viewer on an empty stream.
        var deadline = DateTime.UtcNow + FirstFrameTimeout;
        while (DateTime.UtcNow < deadline)
        {
            if (session.LastFrameUtc != DateTime.MinValue) return true;
            if (session.ProducerTask.IsCompleted) return false;
            try { await Task.Delay(100, ct); }
            catch (OperationCanceledException) { return false; }
        }
        return false;
    }

    private ICameraFrameSource CreateSource(CameraRelaySource desc) => desc.Kind switch
    {
        "ffmpeg-rtsp" => new FfmpegFrameSource(desc.RtspUrls, ResolveFfmpegPath(), RelayFps),
        "mjpeg-http" => new MjpegHttpFrameSource(_http, desc.MjpegUrl),
        _ => throw new InvalidOperationException($"unknown camera source kind '{desc.Kind}'"),
    };

    private async Task ProducerLoopAsync(RelaySession session, ICameraFrameSource source, CancellationToken ct)
    {
        var minInterval = TimeSpan.FromSeconds(1.0 / RelayFps);
        var lastSent = DateTime.MinValue;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var frame = await source.ReadFrameAsync(ct);
                if (frame is null) break; // end of stream
                if (!IsJpeg(frame)) continue;
                var now = DateTime.UtcNow;
                if (now - lastSent < minInterval) continue; // fps cap: drop, never queue
                lastSent = now;
                session.LastFrameUtc = now;
                session.Frames.Writer.TryWrite(frame); // bounded, drop-oldest
            }
        }
        catch (OperationCanceledException) { /* stopping */ }
        catch (Exception ex)
        {
            Program.Log($"[camera-relay] Relay for '{session.Key}' stopped ({ex.GetType().Name}: {ex.Message}).");
        }
        finally
        {
            session.Frames.Writer.TryComplete();
            try { await source.DisposeAsync(); } catch { /* best effort */ }
        }
    }

    /// <summary>ffmpeg resolution, same rule as the Bambu snapshot
    /// grab (tools path, else PATH) — with a C3D_BRIDGE_FFMPEG
    /// override so the harness can point it at a stub script.</summary>
    public static string ResolveFfmpegPath()
    {
        var env = Environment.GetEnvironmentVariable("C3D_BRIDGE_FFMPEG");
        if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
        const string toolsPath = @"C:\C3D_Bridge\tools\ffmpeg\bin\ffmpeg.exe";
        if (File.Exists(toolsPath)) return toolsPath;
        return "ffmpeg";
    }

    /// <summary>HTTP client with an explicit-IPv4 connect (the VM
    /// .NET loopback quirk: dual-mode IPv6 sockets RST IPv4-mapped
    /// loopback; on the PC this is a plain IPv4 connect). No proxy:
    /// camera URLs are LAN addresses.</summary>
    internal static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectCallback = async (context, ct) =>
            {
                IPAddress? ip = null;
                if (!IPAddress.TryParse(context.DnsEndPoint.Host, out ip))
                {
                    var addrs = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, ct);
                    ip = addrs.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                }
                if (ip is null) throw new InvalidOperationException("no IPv4 address for camera host");
                var tcp = new TcpClient(AddressFamily.InterNetwork);
                try
                {
                    await tcp.ConnectAsync(ip, context.DnsEndPoint.Port, ct);
                    return tcp.GetStream();
                }
                catch
                {
                    tcp.Dispose();
                    throw;
                }
            },
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
    }

    internal static bool IsJpeg(byte[] bytes)
        => bytes.Length >= 100 && bytes.Length <= 2_000_000
            && bytes[0] == 0xFF && bytes[1] == 0xD8
            && bytes[^2] == 0xFF && bytes[^1] == 0xD9;

    internal static int IndexOfPair(byte[] buf, int length, byte first, byte second, int start)
    {
        for (var i = Math.Max(start, 0); i + 1 < length; i++)
            if (buf[i] == first && buf[i + 1] == second) return i;
        return -1;
    }
}

/// <summary>One camera frame source: reads JPEG frames until the end of
/// the stream (null). Dispose stops the underlying process / request.</summary>
internal interface ICameraFrameSource : IAsyncDisposable
{
    Task<byte[]?> ReadFrameAsync(CancellationToken ct);
}

/// <summary>Reads complete JPEG frames (SOI..EOI) from a byte stream
/// that concatenates them — ffmpeg's image2pipe stdout. Bytes before
/// the first SOI are discarded; a buffer that grows past 4 MB without
/// an EOI is dropped as corrupt and scanning restarts. A frame that
/// fails the size check (under 100 B / over 2 MB) is dropped and
/// scanning continues — it never ends the stream.</summary>
internal sealed class JpegStreamReader
{
    private readonly Stream _stream;
    private readonly List<byte> _buf = new();
    private bool _eof;

    public JpegStreamReader(Stream stream, byte[]? prefix = null)
    {
        _stream = stream;
        if (prefix is { Length: > 0 }) _buf.AddRange(prefix);
    }

    public async Task<byte[]?> ReadFrameAsync(CancellationToken ct)
    {
        while (true)
        {
            var frame = TryExtract();
            if (frame is not null) return frame;
            if (_eof) return null;
            if (_buf.Count > 4_000_000) _buf.Clear(); // corrupt-stream guard
            var chunk = new byte[8192];
            var n = await _stream.ReadAsync(chunk, 0, chunk.Length, ct);
            if (n == 0) { _eof = true; continue; }
            _buf.AddRange(chunk.AsSpan(0, n).ToArray());
        }
    }

    private byte[]? TryExtract()
    {
        while (true)
        {
            var soi = IndexOfPair(_buf, 0xFF, 0xD8, 0);
            if (soi < 0) { _buf.Clear(); return null; }
            if (soi > 0) _buf.RemoveRange(0, soi);
            var eoi = IndexOfPair(_buf, 0xFF, 0xD9, 2);
            if (eoi < 0) return null;
            var frame = _buf.GetRange(0, eoi + 2).ToArray();
            _buf.RemoveRange(0, eoi + 2);
            if (frame.Length >= 100 && frame.Length <= 2_000_000) return frame;
            // Invalid size: drop it and keep scanning, never end the stream.
        }
    }

    private static int IndexOfPair(List<byte> buf, byte first, byte second, int start)
    {
        for (var i = Math.Max(start, 0); i + 1 < buf.Count; i++)
            if (buf[i] == first && buf[i + 1] == second) return i;
        return -1;
    }
}

/// <summary>ffmpeg run continuously against one RTSPS URL after another
/// (camera-host ladder): -vf fps=N slices the stream at the relay rate
/// and -f image2pipe emits concatenated JPEGs on stdout. A host that
/// yields no frame in 10 s is abandoned for the next host; a host that
/// yields a frame owns the stream until it ends. stderr is drained
/// but never logged (it echoes the input URL, which embeds the access
/// code).</summary>
internal sealed class FfmpegFrameSource : ICameraFrameSource
{
    private readonly IReadOnlyList<string> _rtspUrls;
    private readonly string _ffmpegPath;
    private readonly int _fps;
    private Process? _proc;
    private JpegStreamReader? _reader;
    private Task? _stderrDrain;
    private byte[]? _pendingFirst;
    private bool _started;

    public FfmpegFrameSource(IReadOnlyList<string> rtspUrls, string ffmpegPath, int fps)
    {
        _rtspUrls = rtspUrls;
        _ffmpegPath = ffmpegPath;
        _fps = fps;
    }

    public async Task<byte[]?> ReadFrameAsync(CancellationToken ct)
    {
        if (!_started)
        {
            _started = true;
            if (!await StartFirstWorkingHostAsync(ct)) return null;
            if (_pendingFirst is not null)
            {
                var first = _pendingFirst;
                _pendingFirst = null;
                return first;
            }
        }
        return await _reader!.ReadFrameAsync(ct);
    }

    private async Task<bool> StartFirstWorkingHostAsync(CancellationToken ct)
    {
        foreach (var url in _rtspUrls)
        {
            try
            {
                StartProcess(url);
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                try
                {
                    var first = await _reader!.ReadFrameAsync(timeout.Token);
                    if (first is not null)
                    {
                        _pendingFirst = first;
                        return true;
                    }
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    // No frame from this host in 10 s: try the next host.
                }
            }
            catch
            {
                // Spawn failed: try the next host.
            }
            StopProcess();
        }
        return false;
    }

    private void StartProcess(string url)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _ffmpegPath,
            Arguments = $"-nostats -loglevel error -tls_verify 0 -rtsp_transport tcp -i \"{url}\" -an -vf fps={_fps} -q:v 3 -f image2pipe pipe:1",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        _proc = Process.Start(psi) ?? throw new InvalidOperationException("ffmpeg did not start");
        _stderrDrain = Task.Run(async () =>
        {
            try { await _proc.StandardError.ReadToEndAsync(); } catch { /* drained, never logged */ }
        });
        _reader = new JpegStreamReader(_proc.StandardOutput.BaseStream);
    }

    private void StopProcess()
    {
        try
        {
            if (_proc is not null && !_proc.HasExited)
                _proc.Kill(entireProcessTree: true);
        }
        catch { /* best effort */ }
        try { _proc?.Dispose(); } catch { /* best effort */ }
        _proc = null;
        _reader = null;
    }

    public ValueTask DisposeAsync()
    {
        StopProcess();
        return ValueTask.CompletedTask;
    }
}

/// <summary>MJPEG over HTTP (go2rtc proxy or plain MJPEG): one GET with
/// ResponseHeadersRead, then multipart parts. Parts carry
/// Content-Length (exact read) or end at the next boundary; a part
/// that is not a JPEG (go2rtc can interleave status parts) is skipped.
/// Without a boundary in the content-type the raw stream is read as
/// concatenated JPEGs (SOI/EOI scan). The URL is never logged.</summary>
internal sealed class MjpegHttpFrameSource : ICameraFrameSource
{
    private readonly HttpClient _http;
    private readonly string _url;
    private HttpResponseMessage? _res;
    private Stream? _stream;
    private MjpegPartReader? _partReader;
    private JpegStreamReader? _jpegReader;
    private bool _started;

    public MjpegHttpFrameSource(HttpClient http, string url)
    {
        _http = http;
        _url = url;
    }

    public async Task<byte[]?> ReadFrameAsync(CancellationToken ct)
    {
        if (!_started)
        {
            _started = true;
            var req = new HttpRequestMessage(HttpMethod.Get, _url);
            _res = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!_res.IsSuccessStatusCode) return null;
            _stream = await _res.Content.ReadAsStreamAsync(ct);
            var boundary = ParseBoundary(_res.Content.Headers.ContentType?.ToString());
            if (boundary is not null)
                _partReader = new MjpegPartReader(_stream, boundary);
            else
                _jpegReader = new JpegStreamReader(_stream);
        }
        if (_partReader is not null) return await _partReader.ReadPartAsync(ct);
        return await _jpegReader!.ReadFrameAsync(ct);
    }

    internal static string? ParseBoundary(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType)) return null;
        foreach (var part in contentType.Split(';'))
        {
            var p = part.Trim();
            if (!p.StartsWith("boundary=", StringComparison.OrdinalIgnoreCase)) continue;
            var value = p["boundary=".Length..].Trim().Trim('"');
            return value.Length > 0 ? value : null;
        }
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        try { _stream?.Dispose(); } catch { /* best effort */ }
        try { _res?.Dispose(); } catch { /* best effort */ }
        await ValueTask.CompletedTask;
    }
}

/// <summary>Multipart MJPEG part reader: skips to the next boundary,
/// reads the part headers (Content-Length when present), reads the
/// part body, and returns its JPEG (SOI..EOI slice). A non-JPEG part
/// is skipped. The trailing "--boundary--" line ends the stream.</summary>
internal sealed class MjpegPartReader
{
    private const int MaxPartBytes = 2_000_000;
    private readonly Stream _stream;
    private readonly string _boundary;
    private readonly List<byte> _buf = new();
    private bool _eof;

    public MjpegPartReader(Stream stream, string boundary)
    {
        _stream = stream;
        _boundary = boundary;
    }

    public async Task<byte[]?> ReadPartAsync(CancellationToken ct)
    {
        while (true)
        {
            var line = await ReadLineAsync(ct);
            if (line is null) return null;
            var trimmed = line.Trim();
            if (trimmed == "--" + _boundary + "--") return null; // end marker
            if (trimmed != "--" + _boundary) continue; // preamble / stray line
            long? contentLength = null;
            while (true)
            {
                var h = await ReadLineAsync(ct);
                if (h is null) return null;
                if (h.Length == 0) break;
                var colon = h.IndexOf(':');
                if (colon > 0 && h[..colon].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                    && long.TryParse(h[(colon + 1)..].Trim(), out var n))
                    contentLength = n;
            }
            byte[]? body;
            if (contentLength is > 0 and <= MaxPartBytes)
            {
                body = await ReadExactAsync((int)contentLength.Value, ct);
                if (body is null) return null;
            }
            else
            {
                body = await ReadUntilBoundaryAsync(ct);
                if (body is null) return null;
            }
            var frame = ExtractJpeg(body);
            if (frame is not null) return frame;
            // Not a JPEG part — skip to the next part.
        }
    }

    internal static byte[]? ExtractJpeg(byte[] body)
    {
        var soi = CameraRelay.IndexOfPair(body, body.Length, 0xFF, 0xD8, 0);
        if (soi < 0) return null;
        var eoi = CameraRelay.IndexOfPair(body, body.Length, 0xFF, 0xD9, soi + 2);
        if (eoi < 0) return null;
        var len = eoi + 2 - soi;
        if (len < 100 || len > MaxPartBytes) return null;
        return body.AsSpan(soi, len).ToArray();
    }

    private async Task<string?> ReadLineAsync(CancellationToken ct)
    {
        while (true)
        {
            for (var i = 0; i < _buf.Count; i++)
            {
                if (_buf[i] != (byte)'\n') continue;
                var line = Encoding.ASCII.GetString(_buf.GetRange(0, i).ToArray()).TrimEnd('\r');
                _buf.RemoveRange(0, i + 1);
                return line;
            }
            if (_eof)
            {
                if (_buf.Count == 0) return null;
                var tail = Encoding.ASCII.GetString(_buf.ToArray()).TrimEnd('\r');
                _buf.Clear();
                return tail;
            }
            var chunk = new byte[8192];
            var n = await _stream.ReadAsync(chunk, 0, chunk.Length, ct);
            if (n == 0) { _eof = true; continue; }
            _buf.AddRange(chunk.AsSpan(0, n).ToArray());
        }
    }

    private async Task<byte[]?> ReadExactAsync(int count, CancellationToken ct)
    {
        while (_buf.Count < count)
        {
            if (_eof) return null;
            var chunk = new byte[8192];
            var n = await _stream.ReadAsync(chunk, 0, chunk.Length, ct);
            if (n == 0) { _eof = true; continue; }
            _buf.AddRange(chunk.AsSpan(0, n).ToArray());
        }
        var bytes = _buf.GetRange(0, count).ToArray();
        _buf.RemoveRange(0, count);
        return bytes;
    }

    private async Task<byte[]?> ReadUntilBoundaryAsync(CancellationToken ct)
    {
        var marker = Encoding.ASCII.GetBytes("\n--" + _boundary);
        while (true)
        {
            var at = IndexOfSequence(_buf, marker);
            if (at >= 0)
            {
                var body = _buf.GetRange(0, at).ToArray();
                _buf.RemoveRange(0, at + 1); // keep the boundary line for ReadLineAsync
                return body;
            }
            if (_eof)
            {
                if (_buf.Count == 0) return null;
                var tail = _buf.ToArray();
                _buf.Clear();
                return tail;
            }
            if (_buf.Count > MaxPartBytes) return null;
            var chunk = new byte[8192];
            var n = await _stream.ReadAsync(chunk, 0, chunk.Length, ct);
            if (n == 0) { _eof = true; continue; }
            _buf.AddRange(chunk.AsSpan(0, n).ToArray());
        }
    }

    private static int IndexOfSequence(List<byte> buf, byte[] seq)
    {
        for (var i = 0; i + seq.Length <= buf.Count; i++)
        {
            var match = true;
            for (var j = 0; j < seq.Length; j++)
            {
                if (buf[i + j] != seq[j]) { match = false; break; }
            }
            if (match) return i;
        }
        return -1;
    }
}
