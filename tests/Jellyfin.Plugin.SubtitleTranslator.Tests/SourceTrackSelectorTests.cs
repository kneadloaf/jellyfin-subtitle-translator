using Jellyfin.Plugin.SubtitleTranslator.Configuration;
using Jellyfin.Plugin.SubtitleTranslator.Models;
using Jellyfin.Plugin.SubtitleTranslator.Services;
using MediaBrowser.Model.Entities;
using Xunit;

namespace Jellyfin.Plugin.SubtitleTranslator.Tests;

public class SourceTrackSelectorTests
{
    [Fact]
    public void SelectBestSourceTrack_OriginalAudioFirst_PrefersSdhInAudioLanguage()
    {
        var streams = new List<MediaStream>
        {
            new() { Type = MediaStreamType.Audio, Index = 1, Language = "jpn", IsDefault = true },
            new() { Type = MediaStreamType.Subtitle, Index = 2, Codec = "subrip", Language = "eng", IsHearingImpaired = true, Title = "English SDH" },
            new() { Type = MediaStreamType.Subtitle, Index = 3, Codec = "subrip", Language = "jpn", IsHearingImpaired = false, Title = "Japanese" },
            new() { Type = MediaStreamType.Subtitle, Index = 4, Codec = "subrip", Language = "jpn", IsHearingImpaired = true, Title = "Japanese CC" },
            new() { Type = MediaStreamType.Subtitle, Index = 5, Codec = "pgssub", Language = "jpn", IsHearingImpaired = true }
        };

        var config = new PluginConfiguration
        {
            SourceSelectionMode = SourceSelectionMode.OriginalAudioFirst,
            PreferredSourceLanguages = ["en", "ja"],
            PreferSdhInput = true
        };

        var picked = SourceTrackSelector.SelectBestSourceTrack(streams, config);
        Assert.NotNull(picked);
        Assert.Equal(4, picked!.Index);
    }

    [Fact]
    public void SelectBestSourceTrack_FixedPriorityList_IgnoresAudioLanguageAndSkipsVirtualTracks()
    {
        var streams = new List<MediaStream>
        {
            new() { Type = MediaStreamType.Audio, Index = 1, Language = "jpn", IsDefault = true },
            new() { Type = MediaStreamType.Subtitle, Index = 2, Codec = "subrip", Language = "eng", Title = "English" },
            new() { Type = MediaStreamType.Subtitle, Index = 3, Codec = "subrip", Language = "jpn", Title = "Japanese" },
            new() { Type = MediaStreamType.Subtitle, Index = 10000, Codec = "subrip", Language = "zh-HK", Title = "繁體中文 (香港) (LLM)" }
        };

        var config = new PluginConfiguration
        {
            SourceSelectionMode = SourceSelectionMode.FixedPriorityList,
            PreferredSourceLanguages = ["en", "ja"]
        };

        var picked = SourceTrackSelector.SelectBestSourceTrack(streams, config);
        Assert.NotNull(picked);
        Assert.Equal(2, picked!.Index);
    }

    [Fact]
    public void SelectBestSourceTrack_RespectsPerSeriesOverride()
    {
        var streams = new List<MediaStream>
        {
            new() { Type = MediaStreamType.Subtitle, Index = 2, Codec = "subrip", Language = "eng" },
            new() { Type = MediaStreamType.Subtitle, Index = 3, Codec = "subrip", Language = "kor" }
        };

        var picked = SourceTrackSelector.SelectBestSourceTrack(
            streams,
            new PluginConfiguration(),
            new SeriesOverrideEntry { ItemOrSeriesId = "s1", ForcedSourceLanguage = "ko" });

        Assert.NotNull(picked);
        Assert.Equal(3, picked!.Index);
    }

    [Fact]
    public void HasExistingTargetSubtitle_DistinguishesSimplifiedAndTraditionalChinese()
    {
        var simplifiedOnly = new List<MediaStream>
        {
            new() { Type = MediaStreamType.Subtitle, Index = 2, Codec = "subrip", Language = "zh-CN", Title = "简体中文" }
        };

        var hkProfile = TargetProfile.CreateStarterPresets().First(p => p.Id == "zh-hk-written");
        Assert.False(SourceTrackSelector.HasExistingTargetSubtitle(simplifiedOnly, hkProfile));

        var withTraditional = new List<MediaStream>(simplifiedOnly)
        {
            new() { Type = MediaStreamType.Subtitle, Index = 3, Codec = "subrip", Language = "chi", Title = "繁體中文" }
        };
        Assert.True(SourceTrackSelector.HasExistingTargetSubtitle(withTraditional, hkProfile));
    }
}
