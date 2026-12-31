using System.Text;
using System.Xml.Serialization;
using Jellyfin.Plugin.SubtitleTranslator.Configuration;
using Jellyfin.Plugin.SubtitleTranslator.Models;
using Jellyfin.Plugin.SubtitleTranslator.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.SubtitleTranslator.Tests;

public class MaterializerAndNormalizerTests : IDisposable
{
    private readonly string _tempDir;

    public MaterializerAndNormalizerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "st-tests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public void Materializer_SwapGroupRendersDistinctRegionalVariantsAndRespectsUserOverride()
    {
        var store = new PluginDataStore(_tempDir, Path.Combine(_tempDir, "cache"), NullLogger<PluginDataStore>.Instance);
        var normalizer = new PostNormalizerService();
        var materializer = new SubtitleMaterializer(store, normalizer);

        var glossary = new SeriesGlossary
        {
            SeriesKey = "imdb_tt0000001",
            DisplayTitle = "Test Drama",
            Entries =
            [
                new GlossaryEntry
                {
                    Id = "sarah_chen",
                    Category = "char",
                    SourceName = "Sarah Chen",
                    Values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["zh-HK"] = "陳莎拉",
                        ["zh-TW"] = "陳莎拉"
                    },
                    Provenance = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["zh-HK"] = GlossaryProvenance.User,
                        ["zh-TW"] = GlossaryProvenance.Llm
                    }
                },
                new GlossaryEntry
                {
                    Id = "harbor_guild",
                    Category = "org",
                    SourceName = "Harbor Guild",
                    Values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["zh-HK"] = "海港公會",
                        ["zh-TW"] = "港灣公會"
                    },
                    Provenance = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["zh-HK"] = GlossaryProvenance.Wiki,
                        ["zh-TW"] = GlossaryProvenance.Wiki
                    }
                }
            ]
        };
        store.SaveGlossary(glossary);

        var regionalTerms = new RegionalTermTable
        {
            Terms =
            [
                new RegionalTermEntry
                {
                    Id = "t1",
                    Matches = ["草莓"],
                    Replacements = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["zh-HK"] = "士多啤梨",
                        ["zh-TW"] = "草莓"
                    }
                }
            ]
        };
        store.SaveRegionalTerms(regionalTerms);

        var ir = new CanonicalSubtitleIr
        {
            ItemId = Guid.NewGuid(),
            TemplateKey = "group_zh-written",
            SeriesKey = "imdb_tt0000001",
            Cues =
            [
                new CanonicalSubtitleCue
                {
                    Index = 1,
                    StartMs = 1000,
                    EndMs = 4000,
                    SourceText = "Sarah Chen brought strawberries to Harbor Guild.",
                    TokenizedText = "{{char:sarah_chen}}帶了草莓去{{org:harbor_guild}}。"
                }
            ]
        };
        store.SaveIr(ir);

        var presets = TargetProfile.CreateStarterPresets();
        var hk = presets.First(p => p.Id == "zh-hk-written");
        var tw = presets.First(p => p.Id == "zh-tw-written");

        // HK: User override wins for Sarah Chen even under hybrid policy; regional override turns 草莓 into 士多啤梨.
        var hkSrt = Encoding.UTF8.GetString(materializer.MaterializeBytes(ir, hk, "srt", enableDiskCache: true));
        Assert.Contains("陳莎拉帶了士多啤梨去海港公會。", hkSrt);

        // TW: Under hybrid policy, non-official LLM personal name stays Sarah Chen while org localizes to 港灣公會.
        var twSrt = Encoding.UTF8.GetString(materializer.MaterializeBytes(ir, tw, "srt", enableDiskCache: true));
        Assert.Contains("Sarah Chen帶了草莓去港灣公會。", twSrt);

        // Editing the glossary increments Version -> immediate re-materialization without stale cache.
        glossary.Entries[0].Values["zh-HK"] = "莎拉·陳";
        store.SaveGlossary(glossary);
        var hkUpdated = Encoding.UTF8.GetString(materializer.MaterializeBytes(ir, hk, "srt", enableDiskCache: true));
        Assert.Contains("莎拉·陳帶了士多啤梨去海港公會。", hkUpdated);
    }

    [Fact]
    public void PluginConfiguration_RoundTripsCleanlyWithXmlSerializer()
    {
        var original = new PluginConfiguration
        {
            Enabled = true,
            LlmBaseUrl = "http://127.0.0.1:11434/v1",
            LlmModel = "qwen3:14b",
            Pass1Model = "qwen3:32b",
            AutoTranslateTags = ["llm-translate", "drama"]
        };

        var serializer = new XmlSerializer(typeof(PluginConfiguration));
        using var sw = new StringWriter();
        serializer.Serialize(sw, original);

        using var sr = new StringReader(sw.ToString());
        var deserialized = (PluginConfiguration)serializer.Deserialize(sr)!;

        Assert.Equal(original.LlmBaseUrl, deserialized.LlmBaseUrl);
        Assert.Equal(original.Pass1Model, deserialized.Pass1Model);
        Assert.Equal(4, deserialized.TargetProfiles.Length);
        Assert.Equal(4, deserialized.PreferredSourceLanguages.Length);
        Assert.Equal(3, deserialized.TmdbFallbackLanguages.Length);
        Assert.Equal(2, deserialized.AutoTranslateTags.Length);
        Assert.Contains("llm-translate", deserialized.AutoTranslateTags);
    }

    [Fact]
    public void PostNormalizer_ChainedS2tPlusT2hkConvertsStraySimplifiedAndHkVariants()
    {
        var normalizer = new PostNormalizerService();
        var result = normalizer.Normalize("真是個又難聽又俗气的名字。我跟你说，這裡甚麼裏頭都有。", "opencc:s2t+t2hk", "zh-HK");

        Assert.Contains("俗氣的名字", result);
        Assert.Contains("我跟你説", result); // HK OpenCC maps 說 (U+8AAA) to HK variant 説 (U+8AAC)
        Assert.DoesNotContain("气", result);
        Assert.DoesNotContain("说", result);
        Assert.Contains("裡頭", result);
    }

    [Fact]
    public void Materializer_ResolvesNamedAliasFormsWithoutOverExpandingFullNames()
    {
        var store = new PluginDataStore(_tempDir, Path.Combine(_tempDir, "cache"), NullLogger<PluginDataStore>.Instance);
        var materializer = new SubtitleMaterializer(store, new PostNormalizerService());

        var glossary = new SeriesGlossary
        {
            SeriesKey = "drama_test",
            DisplayTitle = "Northgate Drama"
        };
        MetadataEnrichmentService.MergeEntryValue(glossary, "char", "Thomas Reed", "zh-HK", "湯瑪斯·列特", GlossaryProvenance.User);
        MetadataEnrichmentService.MergeEntryForm(glossary, "char", "Thomas Reed", "tom", "Tom", "zh-HK", "湯姆", GlossaryProvenance.User);
        MetadataEnrichmentService.MergeEntryForm(glossary, "char", "Thomas Reed", "reed", "Reed", "zh-HK", "列特", GlossaryProvenance.User);
        MetadataEnrichmentService.MergeEntryValue(glossary, "char", "Daniel Brooks", "zh-HK", "丹尼爾·布魯克斯", GlossaryProvenance.User);
        MetadataEnrichmentService.MergeEntryForm(glossary, "char", "Daniel Brooks", "danny", "Danny", "zh-HK", "丹丹", GlossaryProvenance.User);
        store.SaveGlossary(glossary);

        var ir = new CanonicalSubtitleIr
        {
            ItemId = Guid.NewGuid(),
            TemplateKey = "group_zh-written",
            SeriesKey = "drama_test",
            Cues =
            [
                new CanonicalSubtitleCue
                {
                    Index = 1,
                    StartMs = 1000,
                    EndMs = 4000,
                    SourceText = "Come on, Tom! Mr. Reed, meet Danny.",
                    TokenizedText = "快點，{{char:thomas_reed.tom}}！{{char:thomas_reed.reed}}先生，見見{{char:daniel_brooks.danny}}。"
                }
            ]
        };

        var hk = TargetProfile.CreateStarterPresets().First(p => p.Id == "zh-hk-written");
        hk.NamingPolicy = "localize-all";

        var srt = Encoding.UTF8.GetString(materializer.MaterializeBytes(ir, hk, "srt", enableDiskCache: false));
        Assert.Contains("快點，湯姆！列特先生，見見丹丹。", srt);
        Assert.DoesNotContain("湯瑪斯·列特先生", srt);

        // Spoken Cantonese (yue-HK, TmdbLanguage=zh-HK) automatically inherits zh-HK user/official glossary entries & forms.
        var yue = TargetProfile.CreateStarterPresets().First(p => p.Id == "yue-hk-spoken");
        var yueSrt = Encoding.UTF8.GetString(materializer.MaterializeBytes(ir, yue, "srt", enableDiskCache: false));
        Assert.Contains("快點，湯姆！列特先生，見見丹丹。", yueSrt);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
