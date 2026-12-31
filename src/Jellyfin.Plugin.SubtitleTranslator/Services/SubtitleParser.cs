using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.SubtitleTranslator.Models;

namespace Jellyfin.Plugin.SubtitleTranslator.Services;

/// <summary>
/// Deterministic subtitle parser for SRT, WebVTT, ASS/SSA, and Jellyfin JSON subtitles.
/// Preserves timing, italics, top-of-screen alignment, and SDH context cues while stripping
/// ASS vector drawings and karaoke animations.
/// </summary>
public static partial class SubtitleParser
{
    private static readonly Regex SrtTimeRegex = CreateSrtTimeRegex();
    private static readonly Regex VttTimeRegex = CreateVttTimeRegex();
    private static readonly Regex AssOverrideBlockRegex = CreateAssOverrideBlockRegex();
    private static readonly Regex AssDrawingTagRegex = CreateAssDrawingTagRegex();
    private static readonly Regex AssTopAlignTagRegex = CreateAssTopAlignTagRegex();
    private static readonly Regex AssItalicTagRegex = CreateAssItalicTagRegex();
    private static readonly Regex HtmlItalicRegex = CreateHtmlItalicRegex();
    private static readonly Regex HtmlTagRegex = CreateHtmlTagRegex();
    private static readonly Regex VttLinePercentRegex = CreateVttLinePercentRegex();
    private static readonly Regex SdhOnlyCueRegex = CreateSdhOnlyCueRegex();

    /// <summary>
    /// Parses raw subtitle text into normalized cues.
    /// </summary>
    public static List<SubtitleCue> Parse(string content, string? format)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return [];
        }

        var normalized = content.TrimStart('\uFEFF').Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var fmt = (format ?? string.Empty).Trim().TrimStart('.').ToLowerInvariant();

        if (fmt is "json" or "js" || normalized.TrimStart().StartsWith('{'))
        {
            return ParseJellyfinJson(normalized);
        }

        if (fmt is "ass" or "ssa" || normalized.Contains("[Events]", StringComparison.OrdinalIgnoreCase))
        {
            return ParseAss(normalized);
        }

        if (fmt is "vtt" or "webvtt" || normalized.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase))
        {
            return ParseVtt(normalized);
        }

        return ParseSrt(normalized);
    }

    private static List<SubtitleCue> ParseSrt(string content)
    {
        var cues = new List<SubtitleCue>();
        var blocks = Regex.Split(content, @"\n{2,}");
        var index = 1;

        foreach (var rawBlock in blocks)
        {
            var lines = rawBlock.Split('\n')
                .Select(l => l.TrimEnd())
                .Where(l => !string.IsNullOrWhiteSpace(l))
                .ToList();

            if (lines.Count < 2)
            {
                continue;
            }

            var timeLineIdx = -1;
            Match? timeMatch = null;
            for (var i = 0; i < Math.Min(lines.Count, 2); i++)
            {
                var m = SrtTimeRegex.Match(lines[i]);
                if (m.Success)
                {
                    timeLineIdx = i;
                    timeMatch = m;
                    break;
                }
            }

            if (timeLineIdx < 0 || timeMatch is null)
            {
                continue;
            }

            var startMs = ParseTimestampMs(timeMatch.Groups["sh"].Value, timeMatch.Groups["sm"].Value, timeMatch.Groups["ss"].Value, timeMatch.Groups["sms"].Value);
            var endMs = ParseTimestampMs(timeMatch.Groups["eh"].Value, timeMatch.Groups["em"].Value, timeMatch.Groups["es"].Value, timeMatch.Groups["ems"].Value);

            var rawText = string.Join('\n', lines.Skip(timeLineIdx + 1));
            var cue = BuildNormalizedCue(index, startMs, endMs, rawText, vttSettings: null, topFromSettings: false);
            if (cue is not null)
            {
                cues.Add(cue);
                index++;
            }
        }

        return cues;
    }

    private static List<SubtitleCue> ParseVtt(string content)
    {
        var cues = new List<SubtitleCue>();
        var blocks = Regex.Split(content, @"\n{2,}");
        var index = 1;

        foreach (var rawBlock in blocks)
        {
            var trimmed = rawBlock.Trim();
            if (string.IsNullOrEmpty(trimmed)
                || trimmed.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("NOTE", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("STYLE", StringComparison.OrdinalIgnoreCase)
                || trimmed.StartsWith("REGION", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var lines = trimmed.Split('\n').Select(l => l.TrimEnd()).ToList();
            var timeLineIdx = -1;
            Match? timeMatch = null;
            for (var i = 0; i < Math.Min(lines.Count, 2); i++)
            {
                var m = VttTimeRegex.Match(lines[i]);
                if (m.Success)
                {
                    timeLineIdx = i;
                    timeMatch = m;
                    break;
                }
            }

            if (timeLineIdx < 0 || timeMatch is null)
            {
                continue;
            }

            var startMs = ParseTimestampMs(timeMatch.Groups["sh"].Value, timeMatch.Groups["sm"].Value, timeMatch.Groups["ss"].Value, timeMatch.Groups["sms"].Value);
            var endMs = ParseTimestampMs(timeMatch.Groups["eh"].Value, timeMatch.Groups["em"].Value, timeMatch.Groups["es"].Value, timeMatch.Groups["ems"].Value);
            var settings = timeMatch.Groups["settings"].Value.Trim();

            var topFromSettings = false;
            var lineMatch = VttLinePercentRegex.Match(settings);
            if (lineMatch.Success && int.TryParse(lineMatch.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pct))
            {
                topFromSettings = pct <= 25;
            }

            var rawText = string.Join('\n', lines.Skip(timeLineIdx + 1));
            var cue = BuildNormalizedCue(
                index,
                startMs,
                endMs,
                rawText,
                string.IsNullOrWhiteSpace(settings) ? null : settings,
                topFromSettings);
            if (cue is not null)
            {
                cues.Add(cue);
                index++;
            }
        }

        return cues;
    }

    private static List<SubtitleCue> ParseAss(string content)
    {
        var cues = new List<SubtitleCue>();
        var lines = content.Split('\n');
        var inEvents = false;
        var startIdx = 1;
        var endIdx = 2;
        var textIdx = 9;
        var fieldCount = 10;
        var cueIndex = 1;

        foreach (var rawLine in lines)
        {
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line))
            {
                continue;
            }

            if (line.StartsWith('[') && line.EndsWith(']'))
            {
                inEvents = line.Equals("[Events]", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inEvents)
            {
                continue;
            }

            if (line.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
            {
                var cols = line["Format:".Length..].Split(',').Select(c => c.Trim().ToLowerInvariant()).ToArray();
                fieldCount = cols.Length;
                for (var i = 0; i < cols.Length; i++)
                {
                    if (cols[i] == "start") startIdx = i;
                    else if (cols[i] == "end") endIdx = i;
                    else if (cols[i] == "text") textIdx = i;
                }

                continue;
            }

            if (!line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var payload = line["Dialogue:".Length..].TrimStart();
            var parts = SplitAssFields(payload, fieldCount);
            if (parts.Length <= Math.Max(textIdx, Math.Max(startIdx, endIdx)))
            {
                continue;
            }

            var rawText = parts[textIdx];

            // Skip vector drawings (\p1 .. \p9) so coordinate blobs never enter LLM prompts.
            if (AssDrawingTagRegex.IsMatch(rawText))
            {
                continue;
            }

            var startMs = ParseAssTimeMs(parts[startIdx]);
            var endMs = ParseAssTimeMs(parts[endIdx]);

            rawText = rawText.Replace(@"\N", "\n", StringComparison.Ordinal)
                .Replace(@"\n", "\n", StringComparison.Ordinal)
                .Replace(@"\h", " ", StringComparison.Ordinal);

            var cue = BuildNormalizedCue(cueIndex, startMs, endMs, rawText, vttSettings: null, topFromSettings: false);
            if (cue is not null)
            {
                cues.Add(cue);
                cueIndex++;
            }
        }

        return cues;
    }

    private static List<SubtitleCue> ParseJellyfinJson(string content)
    {
        var cues = new List<SubtitleCue>();
        using var doc = JsonDocument.Parse(content);
        if (!doc.RootElement.TryGetProperty("TrackEvents", out var events) || events.ValueKind != JsonValueKind.Array)
        {
            return cues;
        }

        var index = 1;
        foreach (var ev in events.EnumerateArray())
        {
            var startTicks = ev.TryGetProperty("StartPositionTicks", out var sp) && sp.TryGetInt64(out var s) ? s : 0;
            var endTicks = ev.TryGetProperty("EndPositionTicks", out var ep) && ep.TryGetInt64(out var e) ? e : 0;
            var text = ev.TryGetProperty("Text", out var tx) ? tx.GetString() ?? string.Empty : string.Empty;

            var cue = BuildNormalizedCue(index, startTicks / 10_000, endTicks / 10_000, text, vttSettings: null, topFromSettings: false);
            if (cue is not null)
            {
                cues.Add(cue);
                index++;
            }
        }

        return cues;
    }

    private static SubtitleCue? BuildNormalizedCue(
        int index,
        long startMs,
        long endMs,
        string rawText,
        string? vttSettings,
        bool topFromSettings)
    {
        var topAligned = topFromSettings || AssTopAlignTagRegex.IsMatch(rawText);
        var hasItalics = AssItalicTagRegex.IsMatch(rawText) || HtmlItalicRegex.IsMatch(rawText);

        // Strip ASS override blocks (karaoke \k, colors, positioning, etc.) and HTML tags while keeping plain dialogue text.
        var clean = AssOverrideBlockRegex.Replace(rawText, string.Empty);
        clean = HtmlTagRegex.Replace(clean, string.Empty);
        clean = System.Net.WebUtility.HtmlDecode(clean);

        var cleanedLines = clean.Split('\n')
            .Select(l => l.Trim())
            .Where(l => !string.IsNullOrEmpty(l))
            .ToList();

        if (cleanedLines.Count == 0)
        {
            return null;
        }

        var joined = string.Join('\n', cleanedLines);
        return new SubtitleCue
        {
            Index = index,
            StartMs = Math.Max(0, startMs),
            EndMs = Math.Max(startMs, endMs),
            Text = joined,
            HasItalics = hasItalics,
            TopAligned = topAligned,
            IsSdhOnly = IsSdhOnlyText(joined),
            VttSettings = vttSettings
        };
    }

    /// <summary>
    /// Determines whether a cue consists exclusively of non-spoken SDH sound/music annotations.
    /// </summary>
    public static bool IsSdhOnlyText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return true;
        }

        var lines = text.Split('\n').Select(l => l.Trim()).Where(l => !string.IsNullOrEmpty(l)).ToList();
        return lines.Count > 0 && lines.All(l => SdhOnlyCueRegex.IsMatch(l));
    }

    private static string[] SplitAssFields(string payload, int fieldCount)
    {
        var result = new string[fieldCount];
        var currentPos = 0;
        for (var i = 0; i < fieldCount - 1; i++)
        {
            var comma = payload.IndexOf(',', currentPos);
            if (comma < 0)
            {
                result[i] = payload[currentPos..].Trim();
                for (var j = i + 1; j < fieldCount; j++)
                {
                    result[j] = string.Empty;
                }

                return result;
            }

            result[i] = payload[currentPos..comma].Trim();
            currentPos = comma + 1;
        }

        result[fieldCount - 1] = payload[currentPos..];
        return result;
    }

    private static long ParseTimestampMs(string hoursStr, string minutesStr, string secondsStr, string millisStr)
    {
        var hours = string.IsNullOrEmpty(hoursStr) ? 0 : int.Parse(hoursStr, CultureInfo.InvariantCulture);
        var minutes = int.Parse(minutesStr, CultureInfo.InvariantCulture);
        var seconds = int.Parse(secondsStr, CultureInfo.InvariantCulture);
        var millisPadded = millisStr.PadRight(3, '0')[..3];
        var millis = int.Parse(millisPadded, CultureInfo.InvariantCulture);
        return (((hours * 60L) + minutes) * 60L + seconds) * 1000L + millis;
    }

    private static long ParseAssTimeMs(string value)
    {
        var parts = value.Trim().Split(':');
        if (parts.Length != 3)
        {
            return 0;
        }

        var secParts = parts[2].Split('.', ',');
        var hours = int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var h) ? h : 0;
        var minutes = int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) ? m : 0;
        var seconds = int.TryParse(secParts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s : 0;
        var centis = secParts.Length > 1 && int.TryParse(secParts[1].PadRight(2, '0')[..2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var cs) ? cs : 0;
        return (((hours * 60L) + minutes) * 60L + seconds) * 1000L + (centis * 10L);
    }

    [GeneratedRegex(@"^(?<sh>\d{1,2}):(?<sm>\d{2}):(?<ss>\d{2})[,.](?<sms>\d{1,3})\s*-->\s*(?<eh>\d{1,2}):(?<em>\d{2}):(?<es>\d{2})[,.](?<ems>\d{1,3})", RegexOptions.CultureInvariant)]
    private static partial Regex CreateSrtTimeRegex();

    [GeneratedRegex(@"^(?:(?<sh>\d{1,2}):)?(?<sm>\d{2}):(?<ss>\d{2})\.(?<sms>\d{1,3})\s*-->\s*(?:(?<eh>\d{1,2}):)?(?<em>\d{2}):(?<es>\d{2})\.(?<ems>\d{1,3})(?<settings>.*)$", RegexOptions.CultureInvariant)]
    private static partial Regex CreateVttTimeRegex();

    [GeneratedRegex(@"\{[^}]*\}", RegexOptions.CultureInvariant)]
    private static partial Regex CreateAssOverrideBlockRegex();

    [GeneratedRegex(@"\{[^}]*\\p[1-9][^}]*\}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreateAssDrawingTagRegex();

    [GeneratedRegex(@"\{[^}]*\\an[789][^}]*\}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreateAssTopAlignTagRegex();

    [GeneratedRegex(@"\{[^}]*\\i1[^}]*\}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreateAssItalicTagRegex();

    [GeneratedRegex(@"<\s*i\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreateHtmlItalicRegex();

    [GeneratedRegex(@"</?[a-zA-Z][^>]*>", RegexOptions.CultureInvariant)]
    private static partial Regex CreateHtmlTagRegex();

    [GeneratedRegex(@"\bline:(\d{1,2})%", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreateVttLinePercentRegex();

    [GeneratedRegex(@"^(?:[\(\[\{（【][^)\]}）】]+[\)\]}）】]\s*|[♪♫\s]+)+$", RegexOptions.CultureInvariant)]
    private static partial Regex CreateSdhOnlyCueRegex();
}
