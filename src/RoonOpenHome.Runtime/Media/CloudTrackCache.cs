using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using RoonOpenHome.Config;
using RoonOpenHome.Logging;

namespace RoonOpenHome.Media;

internal sealed record CachedCloudFile(string FilePath, long ByteLength, string? ContentType);

/// <summary>
/// Full-track RAM/tmpfs staging cache for cloud streaming sources (Qobuz, TIDAL).
/// Materializes finite container files so OpenHome renderers receive an exact Content-Length
/// and full HTTP Range support, activating their onboard RAM memory cache.
/// </summary>
internal sealed class CloudTrackCache : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly string _cacheDir;
    private readonly long _maxBytes;
    private readonly ConcurrentDictionary<string, Task<CachedCloudFile?>> _inFlight = new(StringComparer.Ordinal);
    private readonly object _evictLock = new();
    private bool _disposed;

    public CloudTrackCache(OpenHomeConfig config)
    {
        var handler = new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = true,
            AutomaticDecompression = System.Net.DecompressionMethods.None
        };
        _httpClient = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("RoonOpenHome/1.0");

        _maxBytes = (long)config.CloudCacheMaxMb * 1024L * 1024L;
        _cacheDir = ResolveWritableCacheDir(config.CloudCacheDir);
        OpenHomeLog.Info($"CloudTrackCache initialized at '{_cacheDir}' (limit {config.CloudCacheMaxMb} MB)");
    }

    public Task<CachedCloudFile?> GetOrDownloadAsync(
        string cacheKey,
        Func<CancellationToken, Task<string?>> urlFactory,
        string fileExtension,
        CancellationToken ct)
    {
        string normalizedExt = string.IsNullOrWhiteSpace(fileExtension) ? ".flac" : fileExtension;
        string finalPath = Path.Combine(_cacheDir, ComputeSafeFileName(cacheKey) + normalizedExt);

        if (File.Exists(finalPath))
        {
            try
            {
                var info = new FileInfo(finalPath);
                if (info.Length > 0)
                {
                    File.SetLastAccessTimeUtc(finalPath, DateTime.UtcNow);
                    return Task.FromResult<CachedCloudFile?>(new CachedCloudFile(finalPath, info.Length, null));
                }
            }
            catch
            {
            }
        }

        Task<CachedCloudFile?> task = _inFlight.GetOrAdd(cacheKey, _ =>
            DownloadInternalAsync(cacheKey, finalPath, urlFactory));

        return task.WaitAsync(ct);
    }

    public void PrefetchInBackground(
        string cacheKey,
        Func<CancellationToken, Task<string?>> urlFactory,
        string fileExtension)
    {
        if (_disposed)
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await GetOrDownloadAsync(cacheKey, urlFactory, fileExtension, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                OpenHomeLog.Debug($"Background prefetch skipped for '{cacheKey}': {ex.Message}");
            }
        });
    }

    private async Task<CachedCloudFile?> DownloadInternalAsync(
        string cacheKey,
        string finalPath,
        Func<CancellationToken, Task<string?>> urlFactory)
    {
        string tmpPath = finalPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            string? upstreamUrl = await urlFactory(CancellationToken.None).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(upstreamUrl))
            {
                return null;
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, upstreamUrl);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*"));

            using HttpResponseMessage resp = await _httpClient
                .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, CancellationToken.None)
                .ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                OpenHomeLog.Warn($"Cloud download HTTP {(int)resp.StatusCode} for key '{cacheKey}'");
                return null;
            }

            // Do not buffer infinite/live radio streams into RAM cache.
            long? contentLength = resp.Content.Headers.ContentLength;
            if (contentLength.HasValue && contentLength.Value > _maxBytes)
            {
                OpenHomeLog.Warn($"Cloud track ({contentLength.Value} bytes) exceeds cache budget ({_maxBytes} bytes); streaming uncached.");
                return null;
            }

            string? contentType = resp.Content.Headers.ContentType?.MediaType;
            EnsureBudgetAvailable(contentLength ?? 64L * 1024L * 1024L);

            await using (Stream src = await resp.Content.ReadAsStreamAsync(CancellationToken.None).ConfigureAwait(false))
            await using (var dst = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 262144, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                await src.CopyToAsync(dst, 262144, CancellationToken.None).ConfigureAwait(false);
                await dst.FlushAsync(CancellationToken.None).ConfigureAwait(false);
            }

            long finalLength = new FileInfo(tmpPath).Length;
            if (finalLength <= 0)
            {
                TryDelete(tmpPath);
                return null;
            }

            File.Move(tmpPath, finalPath, overwrite: true);
            EnsureBudgetAvailable(0);
            OpenHomeLog.Debug($"Cached cloud track '{cacheKey}' -> '{finalPath}' ({finalLength:N0} bytes)");
            return new CachedCloudFile(finalPath, finalLength, contentType);
        }
        catch (Exception ex)
        {
            TryDelete(tmpPath);
            OpenHomeLog.Warn($"Cloud cache download failed for '{cacheKey}': {ex.Message}");
            return null;
        }
        finally
        {
            _inFlight.TryRemove(cacheKey, out _);
        }
    }

    private void EnsureBudgetAvailable(long incomingBytes)
    {
        lock (_evictLock)
        {
            try
            {
                var files = new DirectoryInfo(_cacheDir)
                    .EnumerateFiles()
                    .Where(f => !f.Name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(f => f.LastAccessTimeUtc)
                    .ToList();

                long total = files.Sum(f => f.Length);
                long target = Math.Max(0, _maxBytes - incomingBytes);

                foreach (FileInfo file in files)
                {
                    if (total <= target)
                    {
                        break;
                    }
                    long len = file.Length;
                    if (TryDelete(file.FullName))
                    {
                        total -= len;
                    }
                }
            }
            catch
            {
            }
        }
    }

    private static string ResolveWritableCacheDir(string preferred)
    {
        string[] candidates =
        {
            preferred,
            Path.Combine(Path.GetTempPath(), "roon-openhome-cache")
        };

        foreach (string dir in candidates)
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                continue;
            }
            try
            {
                Directory.CreateDirectory(dir);
                string probe = Path.Combine(dir, ".probe_" + Environment.ProcessId);
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
                return dir;
            }
            catch
            {
            }
        }

        return Path.GetTempPath();
    }

    private static string ComputeSafeFileName(string key)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return Convert.ToHexString(hash).ToLowerInvariant()[..24];
    }

    private static bool TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _httpClient.Dispose();
    }
}
