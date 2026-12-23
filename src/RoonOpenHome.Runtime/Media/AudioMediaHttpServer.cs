using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using RoonOpenHome.Config;
using RoonOpenHome.Logging;

namespace RoonOpenHome.Media;

internal sealed class RegisteredMediaEntry
{
    public required string Token { get; init; }
    public required string Extension { get; init; }
    public required string CacheKey { get; init; }
    public required Func<CancellationToken, Task<ResolvedMediaSource?>> ResolveAsync { get; init; }
    public Action? OnAccessed { get; init; }
}

/// <summary>
/// Unthrottled HTTP/1.1 byte-range audio server for OpenHome renderers.
/// Serves finite container files (Content-Length + Accept-Ranges: bytes) at full LAN line rate
/// so renderers such as Auralic Aries can burst-fill their onboard RAM memory cache.
/// </summary>
internal sealed class AudioMediaHttpServer : IDisposable
{
    private const int StreamBufferSize = 262144; // 256 KB unthrottled TCP burst buffer

    private static readonly object SingletonLock = new();
    private static AudioMediaHttpServer? _sharedInstance;

    private readonly OpenHomeConfig _config;
    private readonly Lazy<CloudTrackCache> _cloudCache;
    private readonly HttpClient _relayHttpClient;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<string, RegisteredMediaEntry> _entries = new(StringComparer.Ordinal);
    private bool _disposed;

    public int BoundPort { get; }

    public static AudioMediaHttpServer GetShared()
    {
        if (_sharedInstance != null && !_sharedInstance._disposed)
        {
            return _sharedInstance;
        }
        lock (SingletonLock)
        {
            if (_sharedInstance == null || _sharedInstance._disposed)
            {
                _sharedInstance = new AudioMediaHttpServer(OpenHomeConfig.Current);
            }
            return _sharedInstance;
        }
    }

    private AudioMediaHttpServer(OpenHomeConfig config)
    {
        _config = config;
        _cloudCache = new Lazy<CloudTrackCache>(() => new CloudTrackCache(config), LazyThreadSafetyMode.ExecutionAndPublication);
        _relayHttpClient = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        })
        {
            Timeout = TimeSpan.FromHours(12)
        };

        IPAddress bindIp = IPAddress.TryParse(config.HttpBindAddress, out IPAddress? parsed)
            ? parsed
            : IPAddress.Any;

        _listener = new TcpListener(bindIp, config.HttpPort);
        _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Start(backlog: 64);
        BoundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;

        OpenHomeLog.Info($"AudioMediaHttpServer listening on {bindIp}:{BoundPort}");
        _ = Task.Run(AcceptLoopAsync);
    }

    public CloudTrackCache CloudCache => _cloudCache.Value;

    public string RegisterEntry(RegisteredMediaEntry entry, string? fallbackLocalIp)
    {
        _entries[entry.Token] = entry;
        string host = !string.IsNullOrWhiteSpace(_config.AdvertisedHost)
            ? _config.AdvertisedHost
            : (!string.IsNullOrWhiteSpace(fallbackLocalIp) ? fallbackLocalIp : "127.0.0.1");

        string ext = entry.Extension.StartsWith('.') ? entry.Extension : "." + entry.Extension;
        return $"http://{host}:{BoundPort}/oh/{entry.Token}{ext}";
    }

    public void UnregisterToken(string token)
    {
        _entries.TryRemove(token, out _);
    }

    public void UnregisterTokens(IEnumerable<string> tokens)
    {
        foreach (string token in tokens)
        {
            _entries.TryRemove(token, out _);
        }
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                TcpClient client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                client.NoDelay = true;
                client.SendBufferSize = StreamBufferSize;
                _ = Task.Run(() => HandleClientAsync(client));
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                OpenHomeLog.Warn($"AudioMediaHttpServer accept error: {ex.Message}");
                await Task.Delay(100).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        using (client)
        await using (NetworkStream netStream = client.GetStream())
        {
            try
            {
                using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
                HttpRequestInfo? request = await ReadHttpRequestAsync(netStream, reqCts.Token).ConfigureAwait(false);
                if (request == null)
                {
                    return;
                }

                if (!request.Method.Equals("GET", StringComparison.OrdinalIgnoreCase) &&
                    !request.Method.Equals("HEAD", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteSimpleResponseAsync(netStream, 405, "Method Not Allowed", "Allow: GET, HEAD\r\n", reqCts.Token).ConfigureAwait(false);
                    return;
                }

                string? token = ExtractTokenFromPath(request.Path);
                if (token == null || !_entries.TryGetValue(token, out RegisteredMediaEntry? entry))
                {
                    await WriteSimpleResponseAsync(netStream, 404, "Not Found", string.Empty, reqCts.Token).ConfigureAwait(false);
                    return;
                }

                entry.OnAccessed?.Invoke();

                ResolvedMediaSource? source = await entry.ResolveAsync(reqCts.Token).ConfigureAwait(false);
                if (source == null)
                {
                    await WriteSimpleResponseAsync(netStream, 502, "Bad Gateway", string.Empty, reqCts.Token).ConfigureAwait(false);
                    return;
                }

                bool headOnly = request.Method.Equals("HEAD", StringComparison.OrdinalIgnoreCase);

                switch (source.Kind)
                {
                    case ResolvedMediaKind.LocalFile:
                        await ServeFileAsync(netStream, source.Location, source.MimeType, request.RangeHeader, headOnly, reqCts.Token).ConfigureAwait(false);
                        break;

                    case ResolvedMediaKind.CloudFiniteHttp:
                        await ServeCloudTrackAsync(netStream, entry, source, request.RangeHeader, headOnly, reqCts.Token).ConfigureAwait(false);
                        break;

                    case ResolvedMediaKind.LiveStreamHttp:
                        await RelayLiveStreamAsync(netStream, source.Location, source.MimeType, headOnly, reqCts.Token).ConfigureAwait(false);
                        break;
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (IOException)
            {
                // Renderer closed connection early (normal during skip/seek/probe).
            }
            catch (SocketException)
            {
            }
            catch (Exception ex)
            {
                OpenHomeLog.Warn($"AudioMediaHttpServer request error: {ex.Message}");
            }
        }
    }

    private async Task ServeCloudTrackAsync(
        NetworkStream netStream,
        RegisteredMediaEntry entry,
        ResolvedMediaSource source,
        string? rangeHeader,
        bool headOnly,
        CancellationToken ct)
    {
        string mode = OpenHomeConfig.Current.CloudDeliveryMode;
        if (mode is "direct_redirect" or "direct_url")
        {
            string cdnHost = Uri.TryCreate(source.Location, UriKind.Absolute, out Uri? u) ? u.Host : "cdn";
            OpenHomeLog.Info($"HTTP 302 redirect '{entry.Token}' -> {cdnHost} (mode={mode})");
            string headers = $"Location: {source.Location}\r\nCache-Control: no-store\r\n";
            await WriteSimpleResponseAsync(netStream, 302, "Found", headers, ct).ConfigureAwait(false);
            return;
        }

        CachedCloudFile? cached = await _cloudCache.Value.GetOrDownloadAsync(
            entry.CacheKey,
            _ => Task.FromResult<string?>(source.Location),
            source.Extension,
            ct).ConfigureAwait(false);

        if (cached != null && File.Exists(cached.FilePath))
        {
            string mime = !string.IsNullOrWhiteSpace(cached.ContentType) && cached.ContentType.StartsWith("audio/", StringComparison.OrdinalIgnoreCase)
                ? cached.ContentType
                : source.MimeType;
            await ServeFileAsync(netStream, cached.FilePath, mime, rangeHeader, headOnly, ct).ConfigureAwait(false);
            return;
        }

        // Fallback: direct unthrottled HTTP relay if cache budget was exceeded.
        await RelayLiveStreamAsync(netStream, source.Location, source.MimeType, headOnly, ct).ConfigureAwait(false);
    }

    private static async Task ServeFileAsync(
        NetworkStream netStream,
        string filePath,
        string mimeType,
        string? rangeHeader,
        bool headOnly,
        CancellationToken ct)
    {
        if (!File.Exists(filePath))
        {
            await WriteSimpleResponseAsync(netStream, 404, "Not Found", string.Empty, ct).ConfigureAwait(false);
            return;
        }

        long totalLength = new FileInfo(filePath).Length;
        long start = 0;
        long end = totalLength - 1;
        bool isPartial = false;

        if (!string.IsNullOrWhiteSpace(rangeHeader))
        {
            if (!TryParseByteRange(rangeHeader, totalLength, out start, out end))
            {
                string extra = $"Content-Range: bytes */{totalLength}\r\n";
                await WriteSimpleResponseAsync(netStream, 416, "Range Not Satisfiable", extra, ct).ConfigureAwait(false);
                return;
            }
            isPartial = true;
        }

        long contentLength = totalLength == 0 ? 0 : (end - start + 1);
        var sb = new StringBuilder(256);
        sb.Append(isPartial ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
        sb.Append("Content-Type: ").Append(mimeType).Append("\r\n");
        sb.Append("Accept-Ranges: bytes\r\n");
        sb.Append("Content-Length: ").Append(contentLength.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        if (isPartial)
        {
            sb.Append("Content-Range: bytes ")
              .Append(start.ToString(CultureInfo.InvariantCulture))
              .Append('-')
              .Append(end.ToString(CultureInfo.InvariantCulture))
              .Append('/')
              .Append(totalLength.ToString(CultureInfo.InvariantCulture))
              .Append("\r\n");
        }
        sb.Append("transferMode.dlna.org: Streaming\r\n");
        sb.Append("Connection: close\r\n\r\n");

        byte[] headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await netStream.WriteAsync(headerBytes, ct).ConfigureAwait(false);

        if (headOnly || contentLength == 0)
        {
            await netStream.FlushAsync(ct).ConfigureAwait(false);
            return;
        }

        await using var fs = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            StreamBufferSize,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        if (start > 0)
        {
            fs.Seek(start, SeekOrigin.Begin);
        }

        string fileName = Path.GetFileName(filePath);
        long t0 = Environment.TickCount64;
        OpenHomeLog.Info($"HTTP GET '{fileName}' ({contentLength / (1024.0 * 1024.0):F2} MB{(isPartial ? $", bytes {start}-{end}" : "")}) -> streaming to renderer RAM");

        byte[] buffer = new byte[StreamBufferSize];
        long remaining = contentLength;
        long sent = 0;
        while (remaining > 0)
        {
            int toRead = (int)Math.Min(buffer.Length, remaining);
            int read = await fs.ReadAsync(buffer.AsMemory(0, toRead), ct).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }
            await netStream.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            remaining -= read;
            sent += read;
        }

        await netStream.FlushAsync(ct).ConfigureAwait(false);
        double secs = Math.Max(0.001, (Environment.TickCount64 - t0) / 1000.0);
        OpenHomeLog.Info($"HTTP DONE '{fileName}': {sent / (1024.0 * 1024.0):F2} MB in {secs:F1}s ({sent / (1024.0 * 1024.0) / secs:F2} MB/s)");
    }

    private async Task RelayLiveStreamAsync(
        NetworkStream netStream,
        string upstreamUrl,
        string fallbackMime,
        bool headOnly,
        CancellationToken ct)
    {
        using var req = new HttpRequestMessage(headOnly ? HttpMethod.Head : HttpMethod.Get, upstreamUrl);
        using HttpResponseMessage resp = await _relayHttpClient
            .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
            .ConfigureAwait(false);

        if (!resp.IsSuccessStatusCode)
        {
            await WriteSimpleResponseAsync(netStream, (int)resp.StatusCode, resp.ReasonPhrase ?? "Upstream Error", string.Empty, ct).ConfigureAwait(false);
            return;
        }

        string mime = resp.Content.Headers.ContentType?.MediaType ?? fallbackMime;
        long? contentLength = resp.Content.Headers.ContentLength;

        var sb = new StringBuilder(256);
        sb.Append("HTTP/1.1 200 OK\r\n");
        sb.Append("Content-Type: ").Append(mime).Append("\r\n");
        if (contentLength.HasValue)
        {
            sb.Append("Content-Length: ").Append(contentLength.Value.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        }
        sb.Append("transferMode.dlna.org: Streaming\r\n");
        sb.Append("Connection: close\r\n\r\n");

        await netStream.WriteAsync(Encoding.ASCII.GetBytes(sb.ToString()), ct).ConfigureAwait(false);
        if (headOnly)
        {
            await netStream.FlushAsync(ct).ConfigureAwait(false);
            return;
        }

        await using Stream src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await src.CopyToAsync(netStream, 65536, ct).ConfigureAwait(false);
        await netStream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task WriteSimpleResponseAsync(
        NetworkStream netStream,
        int statusCode,
        string reason,
        string extraHeaders,
        CancellationToken ct)
    {
        string text = $"HTTP/1.1 {statusCode} {reason}\r\n{extraHeaders}Content-Length: 0\r\nConnection: close\r\n\r\n";
        await netStream.WriteAsync(Encoding.ASCII.GetBytes(text), ct).ConfigureAwait(false);
        await netStream.FlushAsync(ct).ConfigureAwait(false);
    }

    private sealed record HttpRequestInfo(string Method, string Path, string? RangeHeader);

    private static async Task<HttpRequestInfo?> ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        byte[] headerBuf = new byte[16384];
        int filled = 0;
        int headerEnd = -1;

        while (filled < headerBuf.Length)
        {
            int n = await stream.ReadAsync(headerBuf.AsMemory(filled, headerBuf.Length - filled), ct).ConfigureAwait(false);
            if (n <= 0)
            {
                return null;
            }
            filled += n;
            headerEnd = FindHeaderTerminator(headerBuf, filled);
            if (headerEnd >= 0)
            {
                break;
            }
        }

        if (headerEnd < 0)
        {
            return null;
        }

        string raw = Encoding.ASCII.GetString(headerBuf, 0, headerEnd);
        string[] lines = raw.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0)
        {
            return null;
        }

        string[] requestLine = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (requestLine.Length < 2)
        {
            return null;
        }

        string? rangeHeader = null;
        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }
            string key = lines[i][..colon].Trim();
            if (key.Equals("Range", StringComparison.OrdinalIgnoreCase))
            {
                rangeHeader = lines[i][(colon + 1)..].Trim();
                break;
            }
        }

        return new HttpRequestInfo(requestLine[0], requestLine[1], rangeHeader);
    }

    private static int FindHeaderTerminator(byte[] buf, int length)
    {
        for (int i = 0; i <= length - 4; i++)
        {
            if (buf[i] == '\r' && buf[i + 1] == '\n' && buf[i + 2] == '\r' && buf[i + 3] == '\n')
            {
                return i;
            }
        }
        return -1;
    }

    private static string? ExtractTokenFromPath(string rawPath)
    {
        int q = rawPath.IndexOf('?');
        string path = q >= 0 ? rawPath[..q] : rawPath;
        if (!path.StartsWith("/oh/", StringComparison.Ordinal))
        {
            return null;
        }
        string tail = path[4..];
        int dot = tail.LastIndexOf('.');
        string token = dot > 0 ? tail[..dot] : tail;
        return string.IsNullOrWhiteSpace(token) ? null : token;
    }

    private static bool TryParseByteRange(string rangeHeader, long totalLength, out long start, out long end)
    {
        start = 0;
        end = totalLength - 1;
        if (totalLength <= 0 || !rangeHeader.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string spec = rangeHeader[6..].Trim();
        int comma = spec.IndexOf(',');
        if (comma >= 0)
        {
            spec = spec[..comma].Trim();
        }

        int dash = spec.IndexOf('-');
        if (dash < 0)
        {
            return false;
        }

        string startStr = spec[..dash].Trim();
        string endStr = spec[(dash + 1)..].Trim();

        if (string.IsNullOrEmpty(startStr))
        {
            // Suffix range: bytes=-500
            if (!long.TryParse(endStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long suffix) || suffix <= 0)
            {
                return false;
            }
            start = Math.Max(0, totalLength - suffix);
            end = totalLength - 1;
            return true;
        }

        if (!long.TryParse(startStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out start) || start < 0 || start >= totalLength)
        {
            return false;
        }

        if (string.IsNullOrEmpty(endStr))
        {
            end = totalLength - 1;
            return true;
        }

        if (!long.TryParse(endStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out end) || end < start)
        {
            return false;
        }

        if (end >= totalLength)
        {
            end = totalLength - 1;
        }

        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _cts.Cancel();
        try { _listener.Stop(); } catch { }
        _relayHttpClient.Dispose();
        if (_cloudCache.IsValueCreated)
        {
            _cloudCache.Value.Dispose();
        }
        _cts.Dispose();
    }
}
