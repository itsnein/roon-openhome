using Roon.Audio;
using Roon.Broker;
using Roon.Broker.Api;
using Roon.Broker.Transport;
using RoonOpenHome.Media;
using RoonPlayFeedback = Roon.Audio.PlayFeedback;
using RoonPlayParameters = Roon.Broker.PlayParameters;
using RoonTransportTrack = Roon.Broker.Transport.TransportTrack;

namespace RoonOpenHome.Playback;

/// <summary>
/// Stable identity of a queue slot inside Roon's Zone.Queue (supports multi-track TransportItems).
/// </summary>
internal readonly record struct QueueTrackKey(long QueueItemId, int TrackIndex, long MediaId)
{
    public bool MatchesSameTrack(QueueTrackKey other)
    {
        if (QueueItemId != 0 && other.QueueItemId != 0)
        {
            return QueueItemId == other.QueueItemId && TrackIndex == other.TrackIndex && MediaId == other.MediaId;
        }
        return MediaId != 0 && MediaId == other.MediaId;
    }
}

/// <summary>
/// Thread-safe immutable snapshot of Roon TrackLite/IPlayable metadata captured synchronously
/// on Roon's TransportThread (so worker/HTTP/GENA threads never call SharedObject.Read() off-thread).
/// </summary>
internal sealed record TrackSnapshot(
    string? FileFormat,
    MediaSource? ContentSource,
    string CacheKey,
    DidlTrackMetadata DidlMeta)
{
    public static TrackSnapshot CaptureOnTransportThread(
        IPlayable? media,
        string itemId,
        string? localIpAddress,
        int roonHttpPort)
    {
        TrackLite? track = (media as RoonTransportTrack)?.Track;
        string? fileFormat = null;
        MediaSource? contentSource = null;
        string cacheKey = $"t_{itemId}";

        if (media != null)
        {
            try
            {
                cacheKey = $"m_{media.MediaId}_{media.LocationId:N}";
            }
            catch
            {
            }
        }

        if (track != null)
        {
            try { fileFormat = track.FileFormat; } catch { }
            try { contentSource = track.ContentSource; } catch { }
        }

        DidlTrackMetadata meta = DidlLiteBuilder.ExtractFromTrack(itemId, track, null, localIpAddress, roonHttpPort);
        return new TrackSnapshot(fileFormat, contentSource, cacheKey, meta);
    }
}

/// <summary>
/// Represents one track synchronized between Roon's Zone.Queue, AudioMediaHttpServer,
/// and the renderer's OpenHome Playlist:1 service.
/// </summary>
internal sealed class PlaylistQueueSlot
{
    public required string Token { get; init; }
    public required QueueTrackKey Key { get; init; }
    public required IPlayable? Media { get; init; }
    public required TrackSnapshot Snapshot { get; init; }
    public required Sooid ZoneId { get; init; }
    public required bool IsLiveChannel { get; init; }

    public string? DirectUrl { get; set; }
    public string? RoonTrackId { get; set; }
    public RoonPlayParameters? PlayParams { get; set; }
    public Action<RoonPlayFeedback>? FeedbackCallback { get; set; }

    public string HttpUrl { get; set; } = string.Empty;
    public string DidlXml { get; set; } = string.Empty;
    public string Extension { get; set; } = ".flac";
    public string ProtocolInfo { get; set; } = "http-get:*:audio/flac:*";
    public long? KnownByteLength { get; set; }
    public bool UsesDirectCloudUrl { get; set; }
    public DateTimeOffset CreatedAtUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset DirectUrlSetAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public bool IsDirectCloudUrlExpired =>
        UsesDirectCloudUrl && (DateTimeOffset.UtcNow - CreatedAtUtc) > TimeSpan.FromMinutes(25);

    /// <summary>
    /// Returns DirectUrl unless it is a signed cloud HTTP(S) URL older than 25 minutes
    /// (so lazy local-proxy resolution fetches a fresh CDN URL from Roon instead of reusing an expired one).
    /// </summary>
    public string? GetFreshDirectUrl()
    {
        if (string.IsNullOrWhiteSpace(DirectUrl))
        {
            return null;
        }
        if (!IsLiveChannel &&
            MediaSourceResolver.IsHttpUrl(DirectUrl) &&
            (DateTimeOffset.UtcNow - DirectUrlSetAtUtc) > TimeSpan.FromMinutes(25))
        {
            return null;
        }
        return DirectUrl;
    }

    /// <summary>
    /// 32-bit OpenHome Playlist:1 ID returned by SyncInsert(); 0 until inserted.
    /// </summary>
    public uint OhId { get; set; }

    public bool LengthReported { get; set; }
    public bool PlayingReported { get; set; }
    public bool TerminalFeedbackSent { get; set; }

    public string CacheKey => Snapshot.CacheKey;

    public void BindRoonPlayback(string roonTrackId, string? directUrl, RoonPlayParameters playParams, Action<RoonPlayFeedback> cbFeedback)
    {
        RoonTrackId = roonTrackId;
        if (!string.IsNullOrWhiteSpace(directUrl))
        {
            DirectUrl = directUrl;
            DirectUrlSetAtUtc = DateTimeOffset.UtcNow;
        }
        PlayParams = playParams;
        FeedbackCallback = cbFeedback;
    }
}
