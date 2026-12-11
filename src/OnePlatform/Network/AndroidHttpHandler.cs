using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;

namespace OnePlatform.Network;

/// <summary>
/// An <see cref="HttpMessageHandler"/> over the Android activity's <c>HttpURLConnection</c> hooks. Each blocking Java call runs on a pool
/// thread; cancelling the token (or disposing the response) disconnects the request, which ends a call blocked on it. Redirects are followed
/// here, with the rules a browser and the runtime's own handler use: 301 and 302 turn a POST into a GET, 303 turns everything but HEAD into
/// a GET, 307 and 308 keep the method and send the body again, credentials do not follow to another host, and an https address never
/// redirects to http.
/// </summary>
internal sealed class AndroidHttpHandler : HttpMessageHandler
{
    private const int ReadChunk = 256 * 1024;
    private const int WriteChunk = 64 * 1024;
    private const int MaxHeadBytes = 1 << 20;

    private static readonly string[] s_systemHeaders = ["Host", "Connection", "Content-Length", "Transfer-Encoding"];

    private readonly AndroidActivityHost _host;
    private readonly bool _follow;
    private readonly int _maxRedirects;
    private readonly int _timeoutMs;

    public AndroidHttpHandler(AndroidActivityHost host, bool follow, int maxRedirects, int timeoutMs)
    {
        _host = host;
        _follow = follow;
        _maxRedirects = maxRedirects;
        _timeoutMs = timeoutMs;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var uri = request.RequestUri;
        if (uri is null || !uri.IsAbsoluteUri)
        {
            throw new InvalidOperationException("The request needs an absolute address.");
        }

        var method = request.Method;
        var content = request.Content;
        var headers = Collect(request);
        var redirects = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var response = await SendOnceAsync(request, method, uri, headers, content, cancellationToken).ConfigureAwait(false);
            var code = (int)response.StatusCode;
            if (!_follow || code is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location is not { } location || redirects >= _maxRedirects)
            {
                return response;
            }

            var next = location.IsAbsoluteUri ? location : new Uri(uri, location);
            if (next.Scheme is not ("http" or "https") || (uri.Scheme == "https" && next.Scheme == "http"))
            {
                return response; // Never leaves https for http, and never follows to another kind of address.
            }

            response.Dispose();
            redirects++;
            if ((code == 303 && method != HttpMethod.Head) || (code is 301 or 302 && method == HttpMethod.Post))
            {
                method = HttpMethod.Get;
                content = null;
                headers = headers.Where(h => !h.Name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase)).ToList();
            }

            if (!string.Equals(next.Authority, uri.Authority, StringComparison.OrdinalIgnoreCase))
            {
                headers = headers.Where(h => !h.Name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                    && !h.Name.Equals("Cookie", StringComparison.OrdinalIgnoreCase)).ToList();
            }

            uri = next;
        }
    }

    private async Task<HttpResponseMessage> SendOnceAsync(HttpRequestMessage request, HttpMethod method, Uri uri, List<(string Name, string Value)> headers, HttpContent? content, CancellationToken ct)
    {
        if (uri.Scheme is not ("http" or "https"))
        {
            throw new HttpRequestException("Only http and https addresses can be fetched, not " + uri.Scheme + ".");
        }

        if (content is not null && (method.Method is "GET" or "HEAD"))
        {
            throw new HttpRequestException(method.Method + " requests cannot carry a body on Android.");
        }

        long bodyLength = -2;
        if (content is not null)
        {
            bodyLength = content.Headers.ContentLength ?? -1;
        }

        var call = new Call(_host);
        using var cancel = ct.Register(static state => ((Call)state!).Close(), call);
        var ok = false;
        try
        {
            var text = new StringBuilder();
            foreach (var (name, value) in headers)
            {
                text.Append(name).Append(": ").Append(value).Append('\n');
            }

            Check(await Task.Run(() => _host.HttpOpen(call.Id, method.Method, uri.AbsoluteUri, text.ToString().TrimEnd('\n'), _timeoutMs, bodyLength), CancellationToken.None).ConfigureAwait(false), ct);
            if (content is not null)
            {
                await using var body = new BodyStream(call);
                await content.CopyToAsync(body, ct).ConfigureAwait(false);
            }

            var head = await Task.Run(() => _host.HttpResponse(call.Id), CancellationToken.None).ConfigureAwait(false);
            Check(head, ct);
            var response = Build(request, head, call);
            ok = true;
            return response;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        finally
        {
            if (!ok)
            {
                call.Close();
            }
        }
    }

    // A reply starting with "!" is a failure the Java side described; when the token fired, the disconnect is what failed it.
    private static void Check(string reply, CancellationToken ct)
    {
        if (reply.StartsWith('!'))
        {
            ct.ThrowIfCancellationRequested();
            throw new HttpRequestException(reply[1..]);
        }
    }

    private static List<(string Name, string Value)> Collect(HttpRequestMessage request)
    {
        var list = new List<(string, string)>();
        Add(list, request.Headers);
        if (request.Content is { } c)
        {
            Add(list, c.Headers);
        }

        return list;

        static void Add(List<(string, string)> into, HttpHeaders from)
        {
            foreach (var h in from)
            {
                if (Array.Exists(s_systemHeaders, s => s.Equals(h.Key, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                // A line break in a name or value would start another header: refuse it rather than send it.
                var value = string.Join(h.Key.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ? "; " : ", ", h.Value);
                if (h.Key.AsSpan().ContainsAny('\r', '\n', ':') || value.AsSpan().ContainsAny('\r', '\n'))
                {
                    throw new HttpRequestException("The header " + h.Key + " has a character that is not allowed in a header.");
                }

                into.Add((h.Key, value));
            }
        }
    }

    private static HttpResponseMessage Build(HttpRequestMessage request, string head, Call call)
    {
        if (head.Length > MaxHeadBytes)
        {
            throw new HttpRequestException("The response head is too large.");
        }

        var lines = head.Split('\n');
        if (!int.TryParse(lines[0], NumberStyles.None, CultureInfo.InvariantCulture, out var code) || code is < 100 or > 999)
        {
            throw new HttpRequestException("The system returned a status line that is not a number.");
        }

        var response = new HttpResponseMessage((HttpStatusCode)code) { RequestMessage = request, Version = HttpVersion.Version11 };
        var content = new StreamContent(new ResponseStream(call));
        response.Content = content;
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            var name = line[..colon];
            var value = line[(colon + 1)..].TrimStart();
            if (!response.Headers.TryAddWithoutValidation(name, value))
            {
                content.Headers.TryAddWithoutValidation(name, value);
            }
        }

        return response;
    }

    // One Java request: closes once, from any thread, whichever of cancellation, failure or disposing the response comes first.
    private sealed class Call(AndroidActivityHost host)
    {
        private int _closed;

        public AndroidActivityHost Host { get; } = host;

        public int Id { get; } = AndroidActivityHost.NextHttpId();

        public void Close()
        {
            if (Interlocked.Exchange(ref _closed, 1) == 0)
            {
                Host.HttpClose(Id);
            }
        }
    }

    private sealed class BodyStream(Call call) : Stream
    {
        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            while (!buffer.IsEmpty)
            {
                var piece = buffer[..Math.Min(buffer.Length, WriteChunk)];
                var reply = call.Host.HttpWrite(call.Id, piece);
                if (reply.StartsWith('!'))
                {
                    throw new IOException(reply[1..]);
                }

                buffer = buffer[piece.Length..];
            }
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var copy = buffer; // the caller may reuse its buffer once the task completes; the work finishes before that
            await Task.Run(() => Write(copy.Span), CancellationToken.None).ConfigureAwait(false);
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    }

    private sealed class ResponseStream(Call call) : Stream
    {
        private byte[] _pending = [];
        private int _at;
        private bool _ended;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty || _ended)
            {
                return 0;
            }

            if (_at >= _pending.Length)
            {
                var chunk = call.Host.HttpRead(call.Id, ReadChunk);
                if (chunk is null)
                {
                    var why = call.Host.HttpError(call.Id);
                    call.Close();
                    throw new IOException(why.Length > 0 && !why.StartsWith('!') ? why : "The response ended early.");
                }

                if (chunk.Length == 0)
                {
                    _ended = true;
                    call.Close();
                    return 0;
                }

                _pending = chunk;
                _at = 0;
            }

            var n = Math.Min(buffer.Length, _pending.Length - _at);
            _pending.AsSpan(_at, n).CopyTo(buffer);
            _at += n;
            return n;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (buffer.IsEmpty || _ended)
            {
                return 0;
            }

            if (_at < _pending.Length)
            {
                return Read(buffer.Span);
            }

            using var cancel = cancellationToken.Register(static state => ((Call)state!).Close(), call);
            try
            {
                var chunk = await Task.Run(() => call.Host.HttpRead(call.Id, ReadChunk), CancellationToken.None).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (chunk is null)
                {
                    var why = call.Host.HttpError(call.Id);
                    call.Close();
                    throw new IOException(why.Length > 0 && !why.StartsWith('!') ? why : "The response ended early.");
                }

                if (chunk.Length == 0)
                {
                    _ended = true;
                    call.Close();
                    return 0;
                }

                _pending = chunk;
                _at = 0;
                return Read(buffer.Span);
            }
            catch (IOException) when (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(cancellationToken);
            }
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        protected override void Dispose(bool disposing)
        {
            call.Close();
            base.Dispose(disposing);
        }
    }
}
