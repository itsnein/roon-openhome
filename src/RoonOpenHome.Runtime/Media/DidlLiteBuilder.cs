using System.Globalization;
using System.Xml.Linq;
using RoonOpenHome.Config;
using Roon.Broker.Api;
using Roon.Broker.RoonApi;

namespace RoonOpenHome.Media;

internal sealed record DidlTrackMetadata(
    string ItemId,
    string Title,
    string Artist,
    string AlbumArtist,
    string AlbumTitle,
    string? Genre,
    int? TrackNumber,
    int? ReleaseYear,
    int? DurationSeconds,
    int? SampleRate,
    int? BitDepth,
    int? Channels,
    long? ByteSize,
    string? ArtworkUrl);

/// <summary>
/// Builds OpenHome / UPnP DIDL-Lite XML metadata sent to Playlist:1.Insert().
/// </summary>
internal static class DidlLiteBuilder
{
    private static readonly XNamespace DidlNs = "urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/";
    private static readonly XNamespace DcNs = "http://purl.org/dc/elements/1.1/";
    private static readonly XNamespace UpnpNs = "urn:schemas-upnp-org:metadata-1-0/upnp/";

    public static DidlTrackMetadata ExtractFromTrack(
        string itemId,
        TrackLite? track,
        long? byteSize,
        string? localIpAddress,
        int roonHttpPort)
    {
        if (track == null)
        {
            return new DidlTrackMetadata(
                itemId,
                "Roon Stream",
                string.Empty,
                string.Empty,
                string.Empty,
                null,
                null,
                null,
                null,
                null,
                null,
                2,
                byteSize,
                null);
        }

        string title = SafeText(track.Title, "Unknown Track");
        string albumTitle = SafeText(track.Album?.Title, string.Empty);
        string albumArtist = SafeText(track.Album?.PerformedBy, string.Empty);

        string artist = albumArtist;
        try
        {
            if (track.Credits != null)
            {
                var performers = track.Credits
                    .Where(c => c.Type == CreditType.MainPerformer || c.Type == CreditType.Ensemble)
                    .Select(c => c.Performer?.Name)
                    .Where(n => !string.IsNullOrWhiteSpace(n))
                    .Distinct()
                    .ToList();
                if (performers.Count > 0)
                {
                    artist = string.Join(", ", performers);
                }
            }
        }
        catch
        {
            // Keep albumArtist fallback if remote TrackLite credit graph is incomplete.
        }

        string? genre = null;
        try
        {
            genre = track.Album?.Genres?.FirstOrDefault(g => !string.IsNullOrWhiteSpace(g));
        }
        catch
        {
        }

        int? year = null;
        try
        {
            if (track.Album?.ReleaseDate != null && track.Album.ReleaseDate.Year > 0)
            {
                year = track.Album.ReleaseDate.Year;
            }
        }
        catch
        {
        }

        string? artUrl = null;
        OpenHomeConfig cfg = OpenHomeConfig.Current;
        if (cfg.IncludeArtworkInDidl && !string.IsNullOrWhiteSpace(localIpAddress) && roonHttpPort > 0)
        {
            try
            {
                string? imageKey = track.Album?.Image?.ToApiImageKey();
                if (!string.IsNullOrWhiteSpace(imageKey))
                {
                    int px = cfg.ArtworkSizePx;
                    artUrl = $"http://{localIpAddress}:{roonHttpPort}/api/image/{imageKey}?scale=fit&width={px}&height={px}&format=image%2Fjpeg";
                }
            }
            catch
            {
            }
        }

        return new DidlTrackMetadata(
            itemId,
            title,
            artist,
            albumArtist,
            albumTitle,
            genre,
            track.TrackNumber > 0 ? track.TrackNumber : null,
            year,
            track.LengthSeconds > 0 ? track.LengthSeconds : null,
            track.SampleRate,
            track.BitDepth,
            track.Channels ?? 2,
            byteSize,
            artUrl);
    }

    public static string BuildXml(DidlTrackMetadata meta, string streamUrl, string protocolInfo)
    {
        var item = new XElement(
            DidlNs + "item",
            new XAttribute("id", meta.ItemId),
            new XAttribute("parentID", "0"),
            new XAttribute("restricted", "1"),
            new XElement(DcNs + "title", meta.Title),
            new XElement(UpnpNs + "class", "object.item.audioItem.musicTrack"));

        if (!string.IsNullOrWhiteSpace(meta.Artist))
        {
            item.Add(new XElement(UpnpNs + "artist", meta.Artist));
            item.Add(new XElement(DcNs + "creator", meta.Artist));
        }

        if (!string.IsNullOrWhiteSpace(meta.AlbumArtist))
        {
            item.Add(new XElement(UpnpNs + "artist", new XAttribute("role", "AlbumArtist"), meta.AlbumArtist));
        }

        if (!string.IsNullOrWhiteSpace(meta.AlbumTitle))
        {
            item.Add(new XElement(UpnpNs + "album", meta.AlbumTitle));
        }

        if (!string.IsNullOrWhiteSpace(meta.Genre))
        {
            item.Add(new XElement(UpnpNs + "genre", meta.Genre));
        }

        if (meta.TrackNumber.HasValue && meta.TrackNumber.Value > 0)
        {
            item.Add(new XElement(UpnpNs + "originalTrackNumber", meta.TrackNumber.Value.ToString(CultureInfo.InvariantCulture)));
        }

        if (meta.ReleaseYear.HasValue && meta.ReleaseYear.Value > 0)
        {
            item.Add(new XElement(DcNs + "date", $"{meta.ReleaseYear.Value:D4}-01-01"));
        }

        if (!string.IsNullOrWhiteSpace(meta.ArtworkUrl))
        {
            item.Add(new XElement(UpnpNs + "albumArtURI", meta.ArtworkUrl));
        }

        var res = new XElement(DidlNs + "res", new XAttribute("protocolInfo", protocolInfo), streamUrl);

        if (meta.DurationSeconds.HasValue && meta.DurationSeconds.Value > 0)
        {
            res.Add(new XAttribute("duration", FormatDuration(meta.DurationSeconds.Value)));
        }

        if (meta.ByteSize.HasValue && meta.ByteSize.Value > 0)
        {
            res.Add(new XAttribute("size", meta.ByteSize.Value.ToString(CultureInfo.InvariantCulture)));
        }

        if (meta.SampleRate.HasValue && meta.SampleRate.Value > 0)
        {
            res.Add(new XAttribute("sampleFrequency", meta.SampleRate.Value.ToString(CultureInfo.InvariantCulture)));
        }

        if (meta.BitDepth.HasValue && meta.BitDepth.Value > 0)
        {
            res.Add(new XAttribute("bitsPerSample", meta.BitDepth.Value.ToString(CultureInfo.InvariantCulture)));
        }

        if (meta.Channels.HasValue && meta.Channels.Value > 0)
        {
            res.Add(new XAttribute("nrAudioChannels", meta.Channels.Value.ToString(CultureInfo.InvariantCulture)));
        }

        item.Add(res);

        var root = new XElement(
            DidlNs + "DIDL-Lite",
            new XAttribute(XNamespace.Xmlns + "dc", DcNs.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "upnp", UpnpNs.NamespaceName),
            item);

        return root.ToString(SaveOptions.DisableFormatting);
    }

    private static string FormatDuration(int totalSeconds)
    {
        TimeSpan ts = TimeSpan.FromSeconds(totalSeconds);
        int hours = (int)ts.TotalHours;
        return string.Create(CultureInfo.InvariantCulture, $"{hours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}.000");
    }

    private static string SafeText(string? value, string fallback)
    {
        return string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();
    }
}
