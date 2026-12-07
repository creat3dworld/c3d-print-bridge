// C3D Print Bridge — plain-socket HTTP/1.1 transport for the slice service
// (2026.1129.1775-slice-service-no-elevation).
//
// Replaces the HttpListener transport the slice service shipped with in
// 2026.1128.1774. HttpListener needs a URL reservation (netsh http add
// urlacl) to bind as a non-elevated user, and on the shop PC a reservation
// for the Admin user still left Start() throwing "Access is denied" —
// proven by a direct bind test on 3d1PC, Nov 29, 2026. A plain
// TcpListener binds 127.0.0.1 / 0.0.0.0 with no elevation and no URL
// reservation at all, on any Windows account.
//
// Scope: transport only. The request/response types below deliberately
// mirror the HttpListener surface the handlers already use (Request.Url,
// Request.HttpMethod, Request.Headers, Request.InputStream,
// Response.StatusCode/ContentType/ContentLength64/OutputStream/AddHeader/
// Close) so no handler logic changes with the transport — only the type
// names do. The API surface, auth, JSON shapes, status strings and error
// bodies are unchanged.
//
// Notes:
//  - One request per connection; every response carries
//    `Connection: close` and the socket closes after it.
//  - Request bodies stream, never buffer whole: Content-Length bodies
//    read through a capped stream, chunked bodies through a chunk
//    decoder. `Expect: 100-continue` is answered as soon as the headers
//    are parsed, before the body is read.
//  - Response bodies stream too: headers flush on the first body write,
//    so WriteFileAsync copies a file straight to the socket.

using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

namespace C3DBridge;

/// <summary>Case-insensitive headers whose indexer
/// returns null for a missing header — the HttpListener
/// NameValueCollection behaviour the handlers rely on
/// (IsAuthorized indexes X-C3D-Api-Key directly).</summary>
public sealed class SliceHttpHeaders : Dictionary<string, string>
{
    public SliceHttpHeaders() : base(StringComparer.OrdinalIgnoreCase) { }

    public new string? this[string key]
    {
        get => TryGetValue(key, out var value) ? value : null;
        set { if (value is null) Remove(key); else base[key] = value; }
    }
}

/// <summary>One parsed HTTP request, on the HttpListener
/// surface the slice handlers already use.</summary>
public sealed class SliceHttpRequest
{
    public required string HttpMethod { get; init; }
    public required Uri Url { get; init; }
    public SliceHttpHeaders Headers { get; init; } = new();
    public required Stream InputStream { get; init; }
}

/// <summary>One HTTP response, on the HttpListener surface
/// the slice handlers already use. Headers flush on the
/// first body write; Close() is idempotent.</summary>
public sealed class SliceHttpResponse
{
    private static readonly Dictionary<int, string> Reasons = new()
    {
        [200] = "OK",
        [201] = "Created",
        [202] = "Accepted",
        [400] = "Bad Request",
        [401] = "Unauthorized",
        [403] = "Forbidden",
        [404] = "Not Found",
        [413] = "Content Too Large",
        [500] = "Internal Server Error",
    };

    private readonly NetworkStream _stream;
    private readonly TcpClient _client;
    private readonly Dictionary<string, string> _headers = new(StringComparer.OrdinalIgnoreCase);
    private bool _headersSent;
    private bool _closed;

    public SliceHttpResponse(NetworkStream stream, TcpClient client)
    {
        _stream = stream;
        _client = client;
        OutputStream = new ResponseBodyStream(this, stream);
    }

    public int StatusCode { get; set; } = 200;
    public string? ContentType { get; set; }
    public long ContentLength64 { get; set; } = -1;
    public Stream OutputStream { get; }

    public void AddHeader(string name, string value) => _headers[name] = value;

    internal void SendHeaders()
    {
        if (_headersSent)
            return;
        _headersSent = true;
        var sb = new StringBuilder();
        sb.Append("HTTP/1.1 ").Append(StatusCode).Append(' ')
            .Append(Reasons.TryGetValue(StatusCode, out var reason) ? reason : "Status")
            .Append("\r\n");
        if (!string.IsNullOrWhiteSpace(ContentType))
            sb.Append("Content-Type: ").Append(ContentType).Append("\r\n");
        if (ContentLength64 >= 0)
            sb.Append("Content-Length: ").Append(ContentLength64).Append("\r\n");
        foreach (var kv in _headers)
            sb.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
        sb.Append("Connection: close\r\n\r\n");
        var bytes = Encoding.ASCII.GetBytes(sb.ToString());
        _stream.Write(bytes, 0, bytes.Length);
        _stream.Flush();
    }

    public void Close()
    {
        if (_closed)
            return;
        _closed = true;
        try { SendHeaders(); } catch { /* the client is gone */ }
        try { _stream.Flush(); } catch { /* best effort */ }
        try { _client.Close(); } catch { /* best effort */ }
    }

    /// <summary>The response body stream: the first write
    /// flushes the headers, then bytes go straight to the
    /// socket (files stream, they are never buffered).</summary>
    private sealed class ResponseBodyStream : Stream
    {
        private readonly SliceHttpResponse _response;
        private readonly NetworkStream _inner;

        public ResponseBodyStream(SliceHttpResponse response, NetworkStream inner)
        {
            _response = response;
            _inner = inner;
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            _response.SendHeaders();
            _inner.Write(buffer, offset, count);
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            _response.SendHeaders();
            await _inner.WriteAsync(buffer, offset, count, ct);
        }
    }
}

/// <summary>A request/response pair for one connection.</summary>
public sealed class SliceHttpContext
{
    public required SliceHttpRequest Request { get; init; }
    public required SliceHttpResponse Response { get; init; }
}

/// <summary>Minimal HTTP/1.1 request parsing over a raw
/// socket: request line + headers, Content-Length and
/// chunked bodies, `Expect: 100-continue`. Header bytes
/// are read one byte at a time so no body byte is ever
/// consumed ahead of the body stream.</summary>
public static class SliceHttpTransport
{
    private const int MaxHeaderBytes = 64 * 1024;

    public static async Task<SliceHttpContext?> ParseRequestAsync(TcpClient client, NetworkStream stream, CancellationToken ct)
    {
        var headerBytes = new List<byte>(4096);
        var tail = new byte[4];
        var tailLen = 0;
        var one = new byte[1];
        while (true)
        {
            var read = await stream.ReadAsync(one, 0, 1, ct);
            if (read == 0)
                return null; // client went away before a request
            headerBytes.Add(one[0]);
            if (headerBytes.Count > MaxHeaderBytes)
                return null;
            // Track the last 4 bytes for the \r\n\r\n terminator.
            if (tailLen < 4) tail[tailLen++] = one[0];
            else { tail[0] = tail[1]; tail[1] = tail[2]; tail[2] = tail[3]; tail[3] = one[0]; }
            if (tailLen == 4 && tail[0] == '\r' && tail[1] == '\n' && tail[2] == '\r' && tail[3] == '\n')
                break;
        }
        var headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
        var lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
        if (lines.Length == 0)
            return null;
        var requestLine = lines[0].Split(' ');
        if (requestLine.Length != 3)
            return null;
        var method = requestLine[0].ToUpperInvariant();
        var target = requestLine[1];
        var headers = new SliceHttpHeaders();
        for (var i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length == 0)
                break;
            var colon = line.IndexOf(':');
            if (colon <= 0)
                continue;
            var name = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim();
            headers[name] = headers.TryGetValue(name, out var prev) ? prev + ", " + value : value;
        }
        Uri url;
        try
        {
            url = target.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || target.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                ? new Uri(target)
                : new Uri("http://127.0.0.1" + target);
        }
        catch
        {
            return null;
        }
        if (headers.TryGetValue("Expect", out var expect)
            && string.Equals(expect, "100-continue", StringComparison.OrdinalIgnoreCase))
        {
            var cont = Encoding.ASCII.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
            await stream.WriteAsync(cont, 0, cont.Length, ct);
            await stream.FlushAsync(ct);
        }
        Stream body;
        if (headers.TryGetValue("Transfer-Encoding", out var te)
            && te.Contains("chunked", StringComparison.OrdinalIgnoreCase))
        {
            body = new ChunkedReadStream(stream);
        }
        else if (headers.TryGetValue("Content-Length", out var cl)
            && long.TryParse(cl, out var length) && length > 0)
        {
            body = new LimitedReadStream(stream, length);
        }
        else
        {
            body = Stream.Null;
        }
        var request = new SliceHttpRequest
        {
            HttpMethod = method,
            Url = url,
            Headers = headers,
            InputStream = body,
        };
        return new SliceHttpContext
        {
            Request = request,
            Response = new SliceHttpResponse(stream, client),
        };
    }

    /// <summary>A bare JSON error for a request that could
    /// not even be parsed (no context exists yet).</summary>
    public static async Task SendSimpleAsync(NetworkStream stream, int status, JsonObject obj)
    {
        try
        {
            var bytes = Encoding.UTF8.GetBytes(obj.ToJsonString());
            var head = Encoding.ASCII.GetBytes(
                $"HTTP/1.1 {status} {(status == 400 ? "Bad Request" : "Status")}\r\n" +
                "Content-Type: application/json\r\n" +
                $"Content-Length: {bytes.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(head, 0, head.Length);
            await stream.WriteAsync(bytes, 0, bytes.Length);
            await stream.FlushAsync();
        }
        catch { /* the client is gone */ }
    }

    /// <summary>Reads at most <paramref name="remaining"/>
    /// bytes from the socket, then EOF. The upload cap is
    /// enforced by the caller while it streams to disk.</summary>
    private sealed class LimitedReadStream : Stream
    {
        private readonly Stream _inner;
        private long _remaining;

        public LimitedReadStream(Stream inner, long length)
        {
            _inner = inner;
            _remaining = length;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_remaining <= 0) return 0;
            var n = _inner.Read(buffer, offset, (int)Math.Min(count, _remaining));
            if (n > 0) _remaining -= n;
            return n;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            if (_remaining <= 0) return 0;
            var n = await _inner.ReadAsync(buffer, offset, (int)Math.Min(count, _remaining), ct);
            if (n > 0) _remaining -= n;
            return n;
        }
    }

    /// <summary>Decodes a chunked request body (RFC 9112
    /// §7.1): hex chunk sizes, trailers after the final
    /// zero chunk, then EOF.</summary>
    private sealed class ChunkedReadStream : Stream
    {
        private readonly Stream _inner;
        private long _chunkRemaining;
        private bool _eof;
        private bool _chunkStarted;

        public ChunkedReadStream(Stream inner) => _inner = inner;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        private async Task<string?> ReadLineAsync(CancellationToken ct)
        {
            var bytes = new List<byte>(64);
            var one = new byte[1];
            while (true)
            {
                var read = await _inner.ReadAsync(one, 0, 1, ct);
                if (read == 0)
                    return bytes.Count == 0 ? null : Encoding.ASCII.GetString(bytes.ToArray());
                if (one[0] == (byte)'\n')
                    return Encoding.ASCII.GetString(bytes.ToArray()).TrimEnd('\r');
                bytes.Add(one[0]);
                if (bytes.Count > 8192)
                    throw new InvalidDataException("chunked line too long");
            }
        }

        private string? ReadLine()
        {
            var bytes = new List<byte>(64);
            var one = new byte[1];
            while (true)
            {
                var read = _inner.Read(one, 0, 1);
                if (read == 0)
                    return bytes.Count == 0 ? null : Encoding.ASCII.GetString(bytes.ToArray());
                if (one[0] == (byte)'\n')
                    return Encoding.ASCII.GetString(bytes.ToArray()).TrimEnd('\r');
                bytes.Add(one[0]);
                if (bytes.Count > 8192)
                    throw new InvalidDataException("chunked line too long");
            }
        }

        private async Task<bool> NextChunkAsync(CancellationToken ct)
        {
            if (_eof) return false;
            var line = await ReadLineAsync(ct);
            if (line is null)
            {
                _eof = true;
                return false;
            }
            var sizeText = line.Split(';')[0].Trim();
            if (!long.TryParse(sizeText, System.Globalization.NumberStyles.HexNumber, null, out var size) || size < 0)
                throw new InvalidDataException($"bad chunk size '{sizeText}'");
            if (size == 0)
            {
                // Trailers, up to the blank line.
                while (true)
                {
                    var trailer = await ReadLineAsync(ct);
                    if (trailer is null || trailer.Length == 0)
                        break;
                }
                _eof = true;
                return false;
            }
            _chunkRemaining = size;
            _chunkStarted = true;
            return true;
        }

        private bool NextChunk()
        {
            if (_eof) return false;
            var line = ReadLine();
            if (line is null)
            {
                _eof = true;
                return false;
            }
            var sizeText = line.Split(';')[0].Trim();
            if (!long.TryParse(sizeText, System.Globalization.NumberStyles.HexNumber, null, out var size) || size < 0)
                throw new InvalidDataException($"bad chunk size '{sizeText}'");
            if (size == 0)
            {
                while (true)
                {
                    var trailer = ReadLine();
                    if (trailer is null || trailer.Length == 0)
                        break;
                }
                _eof = true;
                return false;
            }
            _chunkRemaining = size;
            _chunkStarted = true;
            return true;
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            while (true)
            {
                if (_eof) return 0;
                if (_chunkRemaining == 0)
                {
                    if (_chunkStarted)
                    {
                        // Consume the CRLF after the previous chunk.
                        var crlf = await ReadLineAsync(ct);
                        _ = crlf;
                        _chunkStarted = false;
                    }
                    if (!await NextChunkAsync(ct))
                        return 0;
                    continue;
                }
                var n = await _inner.ReadAsync(buffer, offset, (int)Math.Min(count, _chunkRemaining), ct);
                if (n == 0)
                {
                    _eof = true;
                    return 0;
                }
                _chunkRemaining -= n;
                return n;
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            while (true)
            {
                if (_eof) return 0;
                if (_chunkRemaining == 0)
                {
                    if (_chunkStarted)
                    {
                        _ = ReadLine();
                        _chunkStarted = false;
                    }
                    if (!NextChunk())
                        return 0;
                    continue;
                }
                var n = _inner.Read(buffer, offset, (int)Math.Min(count, _chunkRemaining));
                if (n == 0)
                {
                    _eof = true;
                    return 0;
                }
                _chunkRemaining -= n;
                return n;
            }
        }
    }
}
