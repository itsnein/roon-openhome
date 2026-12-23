using Roon.Audio;

namespace RoonOpenHome.Media;

/// <summary>
/// Negotiates container MIME types and protocolInfo strings against an OpenHome
/// renderer's Playlist:1.ProtocolInfo CSV advertisement.
/// </summary>
internal sealed class ProtocolInfoMatcher
{
    private readonly HashSet<string> _supportedMimes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _protocolInfoByMime = new(StringComparer.OrdinalIgnoreCase);

    public string RawProtocolInfo { get; }

    public bool SupportsDsd =>
        _supportedMimes.Contains("audio/dsf") ||
        _supportedMimes.Contains("audio/x-dsf") ||
        _supportedMimes.Contains("audio/dff") ||
        _supportedMimes.Contains("audio/x-dff") ||
        _supportedMimes.Contains("audio/dsd") ||
        _supportedMimes.Contains("audio/x-dsd");

    public ProtocolInfoMatcher(string? rawProtocolInfo)
    {
        RawProtocolInfo = rawProtocolInfo ?? string.Empty;
        if (string.IsNullOrWhiteSpace(rawProtocolInfo))
        {
            return;
        }

        foreach (string rawEntry in rawProtocolInfo.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string[] parts = rawEntry.Split(':');
            if (parts.Length < 3)
            {
                continue;
            }
            if (!parts[0].Equals("http-get", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            string mime = parts[2].Trim();
            if (string.IsNullOrEmpty(mime) || mime == "*")
            {
                continue;
            }
            _supportedMimes.Add(mime);
            _protocolInfoByMime.TryAdd(mime, $"http-get:*:{mime}:*");
        }
    }

    public (string MimeType, string ProtocolInfo, string Extension) ResolveFormat(string? fileExtension, string? roonFileFormat)
    {
        string ext = NormalizeExtension(fileExtension, roonFileFormat);
        string[] candidates = ext switch
        {
            ".flac" => new[] { "audio/flac", "audio/x-flac", "application/flac" },
            ".wav" => new[] { "audio/wav", "audio/x-wav", "audio/wave", "audio/L16" },
            ".aiff" or ".aif" => new[] { "audio/aiff", "audio/x-aiff" },
            ".m4a" or ".alac" => new[] { "audio/mp4", "audio/x-m4a", "audio/alac", "audio/x-alac", "audio/aac" },
            ".dsf" => new[] { "audio/x-dsf", "audio/dsf", "audio/dsd", "audio/x-dsd" },
            ".dff" => new[] { "audio/x-dff", "audio/dff", "audio/dsd", "audio/x-dsd" },
            ".mp3" => new[] { "audio/mpeg", "audio/mp3" },
            ".aac" => new[] { "audio/aac", "audio/mp4", "audio/x-aac" },
            ".ogg" => new[] { "audio/ogg", "application/ogg" },
            _ => new[] { "audio/flac", "audio/x-flac", "audio/mpeg" }
        };

        foreach (string mime in candidates)
        {
            if (_protocolInfoByMime.TryGetValue(mime, out string? proto))
            {
                return (mime, proto, ext);
            }
        }

        string fallbackMime = candidates[0];
        return (fallbackMime, $"http-get:*:{fallbackMime}:*", ext);
    }

    public IList<StreamFormat> BuildSupportedRoonFormats()
    {
        var formats = new List<StreamFormat>();
        int[] pcmRates = { 44100, 48000, 88200, 96000, 176400, 192000, 352800, 384000, 705600, 768000 };
        int[] pcmBits = { 16, 24, 32 };

        foreach (int bits in pcmBits)
        {
            foreach (int rate in pcmRates)
            {
                formats.Add(new StreamFormat(2, bits, rate));
            }
        }

        if (SupportsDsd)
        {
            formats.Add(new StreamFormat(2, 1, 2822400));  // DSD64
            formats.Add(new StreamFormat(2, 1, 5644800));  // DSD128
            formats.Add(new StreamFormat(2, 1, 11289600)); // DSD256
            formats.Add(new StreamFormat(2, 1, 22579200)); // DSD512
        }

        return formats;
    }

    public static string NormalizeExtension(string? pathOrExt, string? roonFileFormat)
    {
        if (!string.IsNullOrWhiteSpace(pathOrExt))
        {
            string ext = pathOrExt.StartsWith('.') ? pathOrExt : Path.GetExtension(pathOrExt);
            if (!string.IsNullOrWhiteSpace(ext))
            {
                string lower = ext.ToLowerInvariant();
                if (lower is ".flac" or ".wav" or ".aiff" or ".aif" or ".m4a" or ".alac" or ".dsf" or ".dff" or ".mp3" or ".aac" or ".ogg")
                {
                    return lower;
                }
            }
        }

        return (roonFileFormat ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "flac" or "qobuz" or "tidal" => ".flac",
            "wav" => ".wav",
            "aiff" => ".aiff",
            "alac" => ".m4a",
            "dsf" => ".dsf",
            "dff" => ".dff",
            "mp3" => ".mp3",
            "aac" => ".aac",
            "ogg" => ".ogg",
            _ => ".flac"
        };
    }

    public static string ToRoonSourceFormatName(string? extOrFormat)
    {
        string norm = (extOrFormat ?? string.Empty).Trim().TrimStart('.').ToLowerInvariant();
        return norm switch
        {
            "flac" or "qobuz" or "tidal" => "Flac",
            "wav" => "Wav",
            "aiff" or "aif" => "Aiff",
            "alac" or "m4a" => "Alac",
            "dsf" => "Dsf",
            "dff" => "Dff",
            "mp3" => "Mp3",
            "aac" => "Aac",
            "ogg" => "Ogg",
            _ => "Flac"
        };
    }
}
