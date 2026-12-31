using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.SubtitleTranslator.Services;

/// <summary>
/// A materialized subtitle cue ready to render into SRT, WebVTT, ASS, or Jellyfin JSON.
/// </summary>
public sealed record MaterializedCue(
    int Index,
    long StartMs,
    long EndMs,
    string TargetText,
    string SourceText,
    bool HasItalics,
    bool TopAligned,
    bool IsSdhOnly,
    string? VttSettings);

/// <summary>
/// Deterministic renderer for materialized cues supporting SRT, WebVTT (with HLS timestamp maps),
/// simplified ASS, Jellyfin JSON TrackEvents, SDH stripping, and zero-cost bilingual stacking.
/// </summary>
public static partial class SubtitleRenderer
{
    private static readonly Regex InlineBracketSdhRegex = CreateInlineBracketSdhRegex();
    private static readonly Regex LeadingAllCapsSpeakerRegex = CreateLeadingAllCapsSpeakerRegex();
    private static readonly Regex BareMusicOnlyRegex = CreateBareMusicOnlyRegex();
    private static readonly Regex CollapsedSpeakerTurnRegex = CreateCollapsedSpeakerTurnRegex();
    private static readonly Regex LeadingDashRegex = CreateLeadingDashRegex();

    /// <summary>
    /// Strips non-spoken SDH bracketed descriptions (e.g. "[sighs]", "（嘆氣）"), bare music-only symbols,
    /// and ALL-CAPS speaker prefixes while preserving sung lyrics inside ♪ ... ♪.
    /// </summary>
    public static string StripSdhAnnotations(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var outputLines = new List<string>();
        foreach (var rawLine in text.Split('\n'))
        {
            var line = InlineBracketSdhRegex.Replace(rawLine, string.Empty);
            line = LeadingAllCapsSpeakerRegex.Replace(line, "$1");
            line = line.Trim();

            if (string.IsNullOrWhiteSpace(line) || BareMusicOnlyRegex.IsMatch(line) || line is "-" or "—" or "–" or "－")
            {
                continue;
            }

            outputLines.Add(line);
        }

        return string.Join('\n', outputLines);
    }

    /// <summary>
    /// Restores clean two-line "- A\n- B" formatting when an LLM collapses two-speaker dialogue onto one line.
    /// </summary>
    public static string NormalizeSpeakerTurns(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        var split = CollapsedSpeakerTurnRegex.Replace(text, "$1\n- ");
        var lines = split.Split('\n')
            .Select(l => LeadingDashRegex.Replace(l.Trim(), "- "))
            .Where(l => !string.IsNullOrWhiteSpace(l))
            .ToList();

        return string.Join('\n', lines);
    }

    /// <summary>
    /// Renders materialized cues into the requested subtitle format.
    /// </summary>
    public static string Render(
        IReadOnlyList<MaterializedCue> cues,
        string? format,
        bool bilingual,
        bool stripSdhCues,
        long startPositionTicks = 0,
        long endPositionTicks = 0,
        bool copyTimestamps = false,
        bool addVttTimeMap = false)
    {
        var fmt = (format ?? "srt").Trim().TrimStart('.').ToLowerInvariant();
        if (fmt == "subrip") fmt = "srt";
        if (fmt == "js") fmt = "json";

        var startOffsetMs = startPositionTicks > 0 ? startPositionTicks / 10_000 : 0;
        var endLimitMs = endPositionTicks > 0 ? endPositionTicks / 10_000 : 0;

        var prepared = new List<(long StartMs, long EndMs, string Text, bool HasItalics, bool TopAligned, string? VttSettings)>();

        foreach (var cue in cues)
        {
            if (endLimitMs > 0 && cue.StartMs >= endLimitMs)
            {
                continue;
            }

            if (startOffsetMs > 0 && cue.EndMs <= startOffsetMs)
            {
                continue;
            }

            // Evaluate SDH-only dynamically from SourceText so existing IRs recover sung lyrics without re-translating.
            if (stripSdhCues && SubtitleParser.IsSdhOnlyText(cue.SourceText))
            {
                continue;
            }

            var target = stripSdhCues ? StripSdhAnnotations(cue.TargetText) : cue.TargetText.Trim();
            target = NormalizeSpeakerTurns(target);
            if (string.IsNullOrWhiteSpace(target))
            {
                continue;
            }

            string finalText;
            if (bilingual)
            {
                var source = stripSdhCues ? StripSdhAnnotations(cue.SourceText) : cue.SourceText.Trim();
                finalText = string.IsNullOrWhiteSpace(source) || string.Equals(source, target, StringComparison.Ordinal)
                    ? target
                    : $"{target}\n{source}";
            }
            else
            {
                finalText = target;
            }

            var adjustedStart = copyTimestamps ? cue.StartMs : Math.Max(0, cue.StartMs - startOffsetMs);
            var adjustedEnd = copyTimestamps ? cue.EndMs : Math.Max(adjustedStart + 100, cue.EndMs - startOffsetMs);

            prepared.Add((adjustedStart, adjustedEnd, finalText, cue.HasItalics, cue.TopAligned, cue.VttSettings));
        }

        return fmt switch
        {
            "vtt" or "webvtt" => RenderVtt(prepared, addVttTimeMap),
            "ass" or "ssa" => RenderAss(prepared),
            "json" => RenderJson(prepared),
            _ => RenderSrt(prepared)
        };
    }

    private static string RenderSrt(List<(long StartMs, long EndMs, string Text, bool HasItalics, bool TopAligned, string? VttSettings)> cues)
    {
        var sb = new StringBuilder(cues.Count * 96);
        for (var i = 0; i < cues.Count; i++)
        {
            var c = cues[i];
            sb.Append(i + 1).Append('\n');
            sb.Append(FormatSrtTime(c.StartMs)).Append(" --> ").Append(FormatSrtTime(c.EndMs)).Append('\n');

            var body = c.HasItalics ? $"<i>{c.Text}</i>" : c.Text;
            if (c.TopAligned)
            {
                body = "{\\an8}" + body;
            }

            sb.Append(body).Append("\n\n");
        }

        return sb.ToString();
    }

    private static string RenderVtt(List<(long StartMs, long EndMs, string Text, bool HasItalics, bool TopAligned, string? VttSettings)> cues, bool addVttTimeMap)
    {
        var sb = new StringBuilder(cues.Count * 96 + 64);
        sb.Append("WEBVTT\n");
        if (addVttTimeMap)
        {
            sb.Append("X-TIMESTAMP-MAP=MPEGTS:900000,LOCAL:00:00:00.000\n");
        }

        sb.Append('\n');

        for (var i = 0; i < cues.Count; i++)
        {
            var c = cues[i];
            sb.Append(FormatVttTime(c.StartMs)).Append(" --> ").Append(FormatVttTime(c.EndMs));
            if (c.TopAligned)
            {
                sb.Append(" line:10%");
            }
            else if (!string.IsNullOrWhiteSpace(c.VttSettings))
            {
                sb.Append(' ').Append(c.VttSettings);
            }

            sb.Append('\n');
            var body = c.HasItalics ? $"<i>{c.Text}</i>" : c.Text;
            sb.Append(body).Append("\n\n");
        }

        return sb.ToString();
    }

    private static string RenderAss(List<(long StartMs, long EndMs, string Text, bool HasItalics, bool TopAligned, string? VttSettings)> cues)
    {
        var sb = new StringBuilder(cues.Count * 110 + 512);
        sb.AppendLine("[Script Info]");
        sb.AppendLine("ScriptType: v4.00+");
        sb.AppendLine("PlayResX: 1920");
        sb.AppendLine("PlayResY: 1080");
        sb.AppendLine();
        sb.AppendLine("[V4+ Styles]");
        sb.AppendLine("Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding");
        sb.AppendLine("Style: Default,Arial,58,&H00FFFFFF,&H000000FF,&H00000000,&H64000000,0,0,0,0,100,100,0,0,1,2.2,1.2,2,40,40,45,1");
        sb.AppendLine();
        sb.AppendLine("[Events]");
        sb.AppendLine("Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text");

        foreach (var c in cues)
        {
            var prefix = string.Empty;
            if (c.TopAligned && c.HasItalics) prefix = "{\\an8\\i1}";
            else if (c.TopAligned) prefix = "{\\an8}";
            else if (c.HasItalics) prefix = "{\\i1}";

            var text = c.Text.Replace("\n", "\\N", StringComparison.Ordinal);
            sb.Append("Dialogue: 0,")
                .Append(FormatAssTime(c.StartMs))
                .Append(',')
                .Append(FormatAssTime(c.EndMs))
                .Append(",Default,,0,0,0,,")
                .Append(prefix)
                .AppendLine(text);
        }

        return sb.ToString();
    }

    private static readonly JsonSerializerOptions JsonSubtitleOptions = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static string RenderJson(List<(long StartMs, long EndMs, string Text, bool HasItalics, bool TopAligned, string? VttSettings)> cues)
    {
        var trackEvents = cues.Select((c, idx) => new
        {
            Id = (idx + 1).ToString(CultureInfo.InvariantCulture),
            Text = c.Text,
            StartPositionTicks = c.StartMs * 10_000L,
            EndPositionTicks = c.EndMs * 10_000L
        });

        return JsonSerializer.Serialize(new { TrackEvents = trackEvents }, JsonSubtitleOptions);
    }

    private static string FormatSrtTime(long totalMs)
    {
        var ts = TimeSpan.FromMilliseconds(Math.Max(0, totalMs));
        return string.Format(
            CultureInfo.InvariantCulture,
            "{0:00}:{1:00}:{2:00},{3:000}",
            (int)ts.TotalHours,
            ts.Minutes,
            ts.Seconds,
            ts.Milliseconds);
    }

    private static string FormatVttTime(long totalMs)
    {
        var ts = TimeSpan.FromMilliseconds(Math.Max(0, totalMs));
        return string.Format(
            CultureInfo.InvariantCulture,
            "{0:00}:{1:00}:{2:00}.{3:000}",
            (int)ts.TotalHours,
            ts.Minutes,
            ts.Seconds,
            ts.Milliseconds);
    }

    private static string FormatAssTime(long totalMs)
    {
        var ts = TimeSpan.FromMilliseconds(Math.Max(0, totalMs));
        return string.Format(
            CultureInfo.InvariantCulture,
            "{0}:{1:00}:{2:00}.{3:00}",
            (int)ts.TotalHours,
            ts.Minutes,
            ts.Seconds,
            ts.Milliseconds / 10);
    }

    [GeneratedRegex(@"(?:\[[^\[\]]+\]|【[^【】]+】|\((?:[^()]{1,40})\)|（(?:[^（）]{1,30})）)\s*", RegexOptions.CultureInvariant)]
    private static partial Regex CreateInlineBracketSdhRegex();

    [GeneratedRegex(@"^(-\s*)?[A-Z][A-Z0-9\s\.'-]{1,24}:\s+", RegexOptions.CultureInvariant)]
    private static partial Regex CreateLeadingAllCapsSpeakerRegex();

    [GeneratedRegex(@"^[♪♫\s]+$", RegexOptions.CultureInvariant)]
    private static partial Regex CreateBareMusicOnlyRegex();

    [GeneratedRegex(@"([。！？!?…\.\""」』])\s*[／/]?\s*(?:--|——|－|-)\s*(?=\S)", RegexOptions.CultureInvariant)]
    private static partial Regex CreateCollapsedSpeakerTurnRegex();

    [GeneratedRegex(@"^(?:——|--|－|-)\s*", RegexOptions.CultureInvariant)]
    private static partial Regex CreateLeadingDashRegex();
}
