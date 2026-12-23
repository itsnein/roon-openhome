using Base;
using RoonOpenHome.Logging;
using Roon.Broker;
using Roon.Broker.Api;
using Roon.Broker.Transport;
using RoonTransportTrack = Roon.Broker.Transport.TransportTrack;

namespace RoonOpenHome.Media;

internal enum ResolvedMediaKind
{
    LocalFile,
    CloudFiniteHttp,
    LiveStreamHttp
}

internal sealed record ResolvedMediaSource(
    ResolvedMediaKind Kind,
    string Location,
    string Extension,
    string MimeType,
    string ProtocolInfo,
    long? ByteLength);

/// <summary>
/// Resolves local filesystem paths and lazy cloud streaming URLs (Qobuz/TIDAL)
/// directly via Roon's State.PlaybackManager so CDN URLs never expire in deep queues.
/// </summary>
internal sealed class MediaSourceResolver
{
    private readonly State _state;

    public MediaSourceResolver(State state)
    {
        _state = state;
    }

    public async Task<ResolvedMediaSource?> ResolveAsync(
        Sooid zoneId,
        IPlayable? media,
        string? roonFileFormat,
        string? knownUrl,
        ProtocolInfoMatcher matcher,
        bool isLiveChannel,
        CancellationToken ct)
    {
        string? url = knownUrl;

        if (string.IsNullOrWhiteSpace(url) && media != null)
        {
            AudioPlaybackInfo? info = await GetPlaybackInfoAsync(zoneId, media, ct).ConfigureAwait(false);
            url = info?.MediaUrl;
        }

        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        if (IsHttpUrl(url))
        {
            string ext = ProtocolInfoMatcher.NormalizeExtension(ExtractPathFromUrl(url), roonFileFormat);
            var (mime, proto, normExt) = matcher.ResolveFormat(ext, roonFileFormat);
            ResolvedMediaKind kind = isLiveChannel ? ResolvedMediaKind.LiveStreamHttp : ResolvedMediaKind.CloudFiniteHttp;
            return new ResolvedMediaSource(kind, url, normExt, mime, proto, null);
        }

        string localPath = NormalizeLocalPath(url);
        if (!File.Exists(localPath))
        {
            OpenHomeLog.Warn($"Local audio file not found: '{localPath}'");
            return null;
        }

        long length = new FileInfo(localPath).Length;
        string detectedExt = ProtocolInfoMatcher.NormalizeExtension(localPath, roonFileFormat);
        var (localMime, localProto, finalExt) = matcher.ResolveFormat(detectedExt, roonFileFormat);
        return new ResolvedMediaSource(ResolvedMediaKind.LocalFile, localPath, finalExt, localMime, localProto, length);
    }

    public Task<AudioPlaybackInfo?> GetPlaybackInfoAsync(Sooid zoneId, IPlayable media, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<AudioPlaybackInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using CancellationTokenRegistration reg = ct.Register(() => tcs.TrySetCanceled(ct));

        try
        {
            _state.TransportThread.Post(() =>
            {
                try
                {
                    _state.PlaybackManager.GetPlaybackInfo(zoneId, media, media.MediaId, result =>
                    {
                        if (result.IsSuccess && result.Value != null)
                        {
                            tcs.TrySetResult(result.Value);
                        }
                        else
                        {
                            OpenHomeLog.Warn($"GetPlaybackInfo failed for mediaId={media.MediaId}: {result.Status}");
                            tcs.TrySetResult(null);
                        }
                    });
                }
                catch (Exception ex)
                {
                    OpenHomeLog.Warn($"GetPlaybackInfo threw for mediaId={media.MediaId}: {ex.Message}");
                    tcs.TrySetResult(null);
                }
            });
        }
        catch (Exception ex)
        {
            OpenHomeLog.Warn($"Failed to post GetPlaybackInfo to TransportThread: {ex.Message}");
            tcs.TrySetResult(null);
        }

        return tcs.Task;
    }

    public static bool IsHttpUrl(string value)
    {
        return value.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
               value.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
    }

    private static string NormalizeLocalPath(string value)
    {
        if (value.StartsWith("file://", StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(value, UriKind.Absolute, out Uri? uri))
        {
            return uri.LocalPath;
        }
        return value;
    }

    private static string? ExtractPathFromUrl(string url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ? uri.AbsolutePath : null;
    }
}
