using Jellyfin.Plugin.SubtitleTranslator.Configuration;
using Jellyfin.Plugin.SubtitleTranslator.Models;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.SubtitleTranslator.Services;

/// <summary>
/// Deterministically selects the best text subtitle track as translation input, preferring SDH/CC
/// tracks for richer speaker/emotion context and respecting per-series overrides.
/// </summary>
public static class SourceTrackSelector
{
    /// <summary>
    /// Reserved virtual index threshold used by this plugin so it never collides with real or OpenCC tracks.
    /// </summary>
    public const int VirtualIndexBase = 10_000;

    private static readonly HashSet<string> TextSubtitleCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "subrip", "srt", "ass", "ssa", "vtt", "webvtt", "sub", "smi", "sami", "ttml", "dfxp", "mov_text", "tx3g", "text", "utf8"
    };

    private static readonly HashSet<string> ImageSubtitleCodecs = new(StringComparer.OrdinalIgnoreCase)
    {
        "pgssub", "pgs", "hdmv_pgs_subtitle", "dvdsub", "dvd_subtitle", "dvbsub", "dvb_subtitle", "vobsub", "xsub", "dvb_teletext"
    };

    private static readonly Dictionary<string, string> Iso6392ToIso6391 = new(StringComparer.OrdinalIgnoreCase)
    {
        ["eng"] = "en",
        ["jpn"] = "ja",
        ["kor"] = "ko",
        ["chi"] = "zh",
        ["zho"] = "zh",
        ["cmn"] = "zh",
        ["yue"] = "yue",
        ["fre"] = "fr",
        ["fra"] = "fr",
        ["spa"] = "es",
        ["ger"] = "de",
        ["deu"] = "de",
        ["ita"] = "it",
        ["por"] = "pt",
        ["rus"] = "ru",
        ["tha"] = "th",
        ["vie"] = "vi",
        ["ind"] = "id",
        ["msa"] = "ms",
        ["may"] = "ms",
        ["dut"] = "nl",
        ["nld"] = "nl",
        ["swe"] = "sv",
        ["nor"] = "no",
        ["dan"] = "da",
        ["fin"] = "fi",
        ["pol"] = "pl",
        ["tur"] = "tr",
        ["ara"] = "ar",
        ["hin"] = "hi"
    };

    /// <summary>
    /// Returns true if the stream is a real (non-virtual) text subtitle stream suitable for LLM translation.
    /// </summary>
    public static bool IsTranslatableSourceTrack(MediaStream stream)
    {
        if (stream.Type != MediaStreamType.Subtitle)
        {
            return false;
        }

        if (stream.Index >= VirtualIndexBase)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(stream.Title)
            && (stream.Title.Contains("OpenCC", StringComparison.OrdinalIgnoreCase)
                || stream.Title.Contains("(LLM)", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(stream.Codec))
        {
            if (ImageSubtitleCodecs.Contains(stream.Codec))
            {
                return false;
            }

            if (TextSubtitleCodecs.Contains(stream.Codec))
            {
                return true;
            }
        }

        return stream.IsTextSubtitleStream;
    }

    /// <summary>
    /// Returns true if the track appears to be an SDH / Closed Caption track.
    /// </summary>
    public static bool IsSdhTrack(MediaStream stream)
    {
        if (stream.IsHearingImpaired)
        {
            return true;
        }

        var meta = $"{stream.Title} {stream.Path}";
        return meta.Contains("sdh", StringComparison.OrdinalIgnoreCase)
            || meta.Contains("hearing", StringComparison.OrdinalIgnoreCase)
            || meta.Contains("closed caption", StringComparison.OrdinalIgnoreCase)
            || meta.Contains(".cc.", StringComparison.OrdinalIgnoreCase)
            || meta.Contains("[cc]", StringComparison.OrdinalIgnoreCase)
            || meta.Contains("(cc)", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Selects the optimal source subtitle track for an item's media streams.
    /// </summary>
    public static MediaStream? SelectBestSourceTrack(
        IEnumerable<MediaStream>? streams,
        PluginConfiguration config,
        SeriesOverrideEntry? seriesOverride = null)
    {
        if (streams is null)
        {
            return null;
        }

        var allStreams = streams.ToList();
        var textSubtitles = allStreams.Where(IsTranslatableSourceTrack).ToList();
        if (textSubtitles.Count == 0)
        {
            return null;
        }

        // 1. Explicit per-series stream index override.
        if (seriesOverride?.ForcedSourceStreamIndex is int forcedIdx)
        {
            var exact = textSubtitles.FirstOrDefault(s => s.Index == forcedIdx);
            if (exact is not null)
            {
                return exact;
            }
        }

        // 2. Build ordered language priority list.
        var languagePriority = new List<string>();
        if (!string.IsNullOrWhiteSpace(seriesOverride?.ForcedSourceLanguage))
        {
            languagePriority.Add(NormalizeLanguageBase(seriesOverride.ForcedSourceLanguage));
        }

        if (config.SourceSelectionMode == SourceSelectionMode.OriginalAudioFirst)
        {
            var audioStream = allStreams
                .Where(s => s.Type == MediaStreamType.Audio)
                .OrderByDescending(s => s.IsDefault)
                .ThenBy(s => s.Index)
                .FirstOrDefault();

            var audioLang = NormalizeLanguageBase(audioStream?.Language);
            if (!string.IsNullOrEmpty(audioLang) && audioLang != "und")
            {
                languagePriority.Add(audioLang);
            }
        }

        if (config.PreferredSourceLanguages is { Length: > 0 })
        {
            foreach (var lang in config.PreferredSourceLanguages)
            {
                var norm = NormalizeLanguageBase(lang);
                if (!string.IsNullOrEmpty(norm) && !languagePriority.Contains(norm, StringComparer.OrdinalIgnoreCase))
                {
                    languagePriority.Add(norm);
                }
            }
        }

        // 3. Pick highest-scoring track in the first matching language.
        foreach (var targetLang in languagePriority)
        {
            var matches = textSubtitles
                .Where(s => LanguageMatches(s.Language, targetLang))
                .ToList();

            if (matches.Count > 0)
            {
                return PickBestWithinLanguage(matches, config.PreferSdhInput);
            }
        }

        // 4. Fallback: best text subtitle track available.
        return PickBestWithinLanguage(textSubtitles, config.PreferSdhInput);
    }

    /// <summary>
    /// Checks whether a real subtitle track already exists for the target profile's locale/language.
    /// </summary>
    public static bool HasExistingTargetSubtitle(IEnumerable<MediaStream>? streams, TargetProfile profile)
    {
        if (streams is null || string.IsNullOrWhiteSpace(profile.Locale))
        {
            return false;
        }

        var targetLocale = profile.Locale.Trim().Replace('_', '-');
        var targetBase = NormalizeLanguageBase(targetLocale);
        var isTargetTraditional = targetLocale.Contains("HK", StringComparison.OrdinalIgnoreCase)
            || targetLocale.Contains("TW", StringComparison.OrdinalIgnoreCase)
            || targetLocale.Contains("Hant", StringComparison.OrdinalIgnoreCase)
            || targetBase.Equals("yue", StringComparison.OrdinalIgnoreCase);

        foreach (var s in streams)
        {
            if (!IsTranslatableSourceTrack(s) || s.IsForced)
            {
                continue;
            }

            var rawLang = (s.Language ?? string.Empty).Trim().Replace('_', '-');
            if (rawLang.Equals(targetLocale, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var streamBase = NormalizeLanguageBase(rawLang);
            if (!streamBase.Equals(targetBase, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // For Chinese variants, distinguish Traditional vs Simplified so a Simplified track doesn't block a Traditional profile.
            if (targetBase == "zh")
            {
                var meta = $"{rawLang} {s.Title} {s.Path}";
                var streamIsTraditional = meta.Contains("hant", StringComparison.OrdinalIgnoreCase)
                    || meta.Contains("zh-hk", StringComparison.OrdinalIgnoreCase)
                    || meta.Contains("zh-tw", StringComparison.OrdinalIgnoreCase)
                    || meta.Contains("cht", StringComparison.OrdinalIgnoreCase)
                    || meta.Contains("繁", StringComparison.Ordinal)
                    || meta.Contains("traditional", StringComparison.OrdinalIgnoreCase);
                var streamIsSimplified = meta.Contains("hans", StringComparison.OrdinalIgnoreCase)
                    || meta.Contains("zh-cn", StringComparison.OrdinalIgnoreCase)
                    || meta.Contains("chs", StringComparison.OrdinalIgnoreCase)
                    || meta.Contains("简", StringComparison.Ordinal)
                    || meta.Contains("簡", StringComparison.Ordinal)
                    || meta.Contains("simplified", StringComparison.OrdinalIgnoreCase);

                if (isTargetTraditional && streamIsTraditional)
                {
                    return true;
                }

                if (!isTargetTraditional && streamIsSimplified)
                {
                    return true;
                }

                continue;
            }

            return true;
        }

        return false;
    }

    /// <summary>
    /// Normalizes ISO-639-2 / BCP-47 tags to a lowercase base language code (e.g. "eng" -> "en", "zh-HK" -> "zh").
    /// </summary>
    public static string NormalizeLanguageBase(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
        {
            return string.Empty;
        }

        var cleaned = language.Trim().Replace('_', '-').ToLowerInvariant();
        var primary = cleaned.Split('-')[0];
        return Iso6392ToIso6391.TryGetValue(primary, out var mapped) ? mapped : primary;
    }

    private static bool LanguageMatches(string? streamLanguage, string normalizedTargetBase)
    {
        var streamBase = NormalizeLanguageBase(streamLanguage);
        return !string.IsNullOrEmpty(streamBase)
            && string.Equals(streamBase, normalizedTargetBase, StringComparison.OrdinalIgnoreCase);
    }

    private static MediaStream PickBestWithinLanguage(List<MediaStream> candidates, bool preferSdh)
    {
        return candidates
            .OrderByDescending(s => !s.IsForced) // Prefer full dialogue over forced/signs-only
            .ThenByDescending(s => preferSdh ? IsSdhTrack(s) : !IsSdhTrack(s))
            .ThenByDescending(s => s.IsExternal) // External SRTs often have clean metadata/zero extraction overhead
            .ThenBy(s => s.Index)
            .First();
    }
}
