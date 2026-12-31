using Jellyfin.Plugin.SubtitleTranslator.Services;
using Xunit;

namespace Jellyfin.Plugin.SubtitleTranslator.Tests;

public class SubtitleParserAndRendererTests
{
    [Fact]
    public void ParseSrt_PreservesTimingItalicsTopAlignmentAndSdhFlags()
    {
        const string srt = """
            1
            00:00:01,000 --> 00:00:03,500
            [door slams]

            2
            00:00:04,000 --> 00:00:06,200
            {\an8}<i>Previously on The Show...</i>

            3
            00:00:07,000 --> 00:00:09,000
            SARAH: [sighs] That's it!
            """;

        var cues = SubtitleParser.Parse(srt, "srt");

        Assert.Equal(3, cues.Count);
        Assert.True(cues[0].IsSdhOnly);
        Assert.Equal(1000, cues[0].StartMs);
        Assert.Equal(3500, cues[0].EndMs);

        Assert.True(cues[1].TopAligned);
        Assert.True(cues[1].HasItalics);
        Assert.False(cues[1].IsSdhOnly);
        Assert.Equal("Previously on The Show...", cues[1].Text);

        Assert.False(cues[2].IsSdhOnly);
        Assert.Equal("SARAH: [sighs] That's it!", cues[2].Text);
    }

    [Fact]
    public void ParseAss_SkipsVectorDrawingsAndStripsKaraokeWhileKeepingEssentialTags()
    {
        const string ass = """
            [Script Info]
            Title: Test

            [Events]
            Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
            Dialogue: 0,0:00:01.00,0:00:03.00,Default,,0,0,0,,{\p1}m 0 0 l 100 0 100 100{\p0}
            Dialogue: 0,0:00:04.00,0:00:06.50,Default,,0,0,0,,{\an8\i1}{\k20}Hello {\k30}world\NLine two
            """;

        var cues = SubtitleParser.Parse(ass, "ass");

        Assert.Single(cues);
        Assert.True(cues[0].TopAligned);
        Assert.True(cues[0].HasItalics);
        Assert.Equal("Hello world\nLine two", cues[0].Text);
    }

    [Fact]
    public void Render_SupportsSdhStrippingAndZeroCostBilingualStacking()
    {
        var cues = new List<MaterializedCue>
        {
            new(1, 1000, 2000, "（關門聲）", "[door slams]", false, false, true, null),
            new(2, 3000, 5000, "[嘆氣] 夠了！", "SARAH: [sighs] That's it!", true, true, false, null)
        };

        var srtSingleClean = SubtitleRenderer.Render(cues, "srt", bilingual: false, stripSdhCues: true);
        Assert.DoesNotContain("關門聲", srtSingleClean);
        Assert.DoesNotContain("[嘆氣]", srtSingleClean);
        Assert.Contains("{\\an8}<i>夠了！</i>", srtSingleClean);

        var vttBilingual = SubtitleRenderer.Render(cues, "vtt", bilingual: true, stripSdhCues: true, addVttTimeMap: true);
        Assert.Contains("WEBVTT", vttBilingual);
        Assert.Contains("X-TIMESTAMP-MAP=MPEGTS:900000,LOCAL:00:00:00.000", vttBilingual);
        Assert.Contains("line:10%", vttBilingual);
        Assert.Contains("夠了！\nThat's it!", vttBilingual);
    }

    [Fact]
    public void ParserAndRenderer_PreservesSungLyricsStripsBareMusicAndSplitsCollapsedSpeakerTurns()
    {
        const string srt = """
            1
            00:00:01,000 --> 00:00:03,000
            ♪

            2
            00:00:04,000 --> 00:00:07,000
            <i>♪ You might belong in Gryffindor ♪</i>
            """;

        var parsed = SubtitleParser.Parse(srt, "srt");
        Assert.Equal(2, parsed.Count);
        Assert.True(parsed[0].IsSdhOnly);
        Assert.False(parsed[1].IsSdhOnly);

        // Even if an older IR had IsSdhOnly = true stamped on sung lyrics, Render recovers it from SourceText.
        var materialized = new List<MaterializedCue>
        {
            new(1, 1000, 3000, "♪", "♪", false, false, true, null),
            new(2, 4000, 7000, "♪ 你或許屬於葛來分多 ♪", "♪ You might belong in Gryffindor ♪", true, false, true, null),
            new(3, 8000, 10000, "－快還給我！／－別碰我！", "- Give it!\n- Get off!", false, false, false, null)
        };

        var rendered = SubtitleRenderer.Render(materialized, "srt", bilingual: false, stripSdhCues: true);
        Assert.DoesNotContain("\n♪\n", rendered);
        Assert.Contains("<i>♪ 你或許屬於葛來分多 ♪</i>", rendered);
        Assert.Contains("- 快還給我！\n- 別碰我！", rendered);
    }
}
