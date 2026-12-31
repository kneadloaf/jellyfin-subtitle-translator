using System.Text;
using Jellyfin.Plugin.SubtitleTranslator.Configuration;
using Jellyfin.Plugin.SubtitleTranslator.Filters;
using Jellyfin.Plugin.SubtitleTranslator.Models;
using Jellyfin.Plugin.SubtitleTranslator.Providers;
using Jellyfin.Plugin.SubtitleTranslator.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.SubtitleTranslator.Tests;

public class PipelineAndCoexistenceTests : IDisposable
{
    private readonly string _tempDir;

    public PipelineAndCoexistenceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "st-pipe-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [Fact]
    public async Task TranslationPipeline_RunsPass1Pass2WithThinkStrippingPriorContextAndFallbackWarning()
    {
        var store = new PluginDataStore(_tempDir, Path.Combine(_tempDir, "cache"), NullLogger<PluginDataStore>.Instance);
        var materializer = new SubtitleMaterializer(store, new PostNormalizerService());

        var movieId = Guid.NewGuid();
        var movie = new Movie
        {
            Id = movieId,
            Name = "Night Shift",
            OriginalTitle = "Night Shift",
            Overview = "Doctor Elena deals with an emergency.",
            ProductionYear = 2025
        };

        // Build 25 cues so windowing splits into 2 windows when SceneWindowSize = 20 (min 15).
        var srtBuilder = new StringBuilder();
        for (var i = 1; i <= 25; i++)
        {
            var start = TimeSpan.FromSeconds(i * 4);
            var end = start.Add(TimeSpan.FromSeconds(2));
            srtBuilder.AppendLine(i.ToString());
            srtBuilder.AppendLine($"{start:hh\\:mm\\:ss\\,fff} --> {end:hh\\:mm\\:ss\\,fff}");
            srtBuilder.AppendLine(i == 1 ? "[sighs] Elena, are you ready?" : $"Line {i} for Elena.");
            srtBuilder.AppendLine();
        }

        var libMock = new Mock<ILibraryManager>();
        libMock.Setup(l => l.GetItemById(movieId)).Returns(movie);
        libMock.Setup(l => l.GetPeople(It.IsAny<BaseItem>())).Returns([]);
        libMock.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([]);

        var sourceMock = new Mock<IMediaSourceManager>();
        sourceMock.Setup(m => m.GetStaticMediaSources(movie, false)).Returns(
        [
            new MediaSourceInfo
            {
                Id = movieId.ToString("N"),
                MediaStreams =
                [
                    new MediaStream { Type = MediaStreamType.Subtitle, Index = 2, Codec = "subrip", Language = "eng", IsHearingImpaired = true }
                ]
            }
        ]);

        var encoderMock = new Mock<ISubtitleEncoder>();
        encoderMock.Setup(e => e.GetSubtitles(
                movie, It.IsAny<string>(), 2, It.IsAny<string>(), 0, 0, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(Encoding.UTF8.GetBytes(srtBuilder.ToString())));

        var httpFactoryMock = new Mock<IHttpClientFactory>();
        httpFactoryMock.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(new HttpClient());

        var pass2Prompts = new List<string>();
        var llmMock = new Mock<ILlmChatClient>();
        llmMock.Setup(c => c.CompleteAsync(It.IsAny<EffectiveTranslationSettings>(), true, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LlmCompletionResult("""
                <think>Analyzing tone...</think>
                ```json
                {
                  "episodeBrief": "Tense hospital night shift drama.",
                  "toneNotes": "Concise medical drama tone.",
                  "entries": [
                    { "category": "char", "sourceName": "Elena", "localized": "艾蓮娜", "notes": "Lead doctor" }
                  ]
                }
                ```
                """, new LlmTokenUsage { PromptTokens = 200, CompletionTokens = 80, TotalTokens = 280, LlmCalls = 1 }));

        llmMock.Setup(c => c.CompleteAsync(It.IsAny<EffectiveTranslationSettings>(), false, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((EffectiveTranslationSettings _, bool _, string _, string userPrompt, CancellationToken _) =>
            {
                pass2Prompts.Add(userPrompt);
                // Extract requested cue ids from [TRANSLATE THESE CUES] section.
                var cues = new List<string>();
                var inSection = false;
                foreach (var line in userPrompt.Split('\n'))
                {
                    if (line.StartsWith("[TRANSLATE THESE CUES]", StringComparison.Ordinal))
                    {
                        inSection = true;
                        continue;
                    }

                    if (line.StartsWith("[READ-ONLY UPCOMING", StringComparison.Ordinal))
                    {
                        break;
                    }

                    if (inSection)
                    {
                        var colon = line.IndexOf(':');
                        if (colon > 0 && int.TryParse(line[..colon].Trim(), out var id))
                        {
                            cues.Add($"{{\"id\": {id}, \"text\": \"{{{{char:elena}}}}第{id}句\"}}");
                        }
                    }
                }

                return new LlmCompletionResult(
                    "<think>translating</think>{\"cues\":[" + string.Join(',', cues) + "]}",
                    new LlmTokenUsage { PromptTokens = 150, CompletionTokens = 90, ReasoningTokens = 20, TotalTokens = 240, LlmCalls = 1 });
            });

        var metadata = new MetadataEnrichmentService(libMock.Object, store, httpFactoryMock.Object, NullLogger<MetadataEnrichmentService>.Instance);
        var pipeline = new TranslationPipelineService(
            libMock.Object,
            sourceMock.Object,
            encoderMock.Object,
            metadata,
            llmMock.Object,
            store,
            materializer,
            NullLogger<TranslationPipelineService>.Instance);

        var config = new PluginConfiguration
        {
            EnableWikipediaLookup = false,
            SceneWindowSize = 20,
            SceneContextOverlap = 5
        };
        var hkProfile = config.TargetProfiles.First(p => p.Id == "zh-hk-written");

        var ir = await pipeline.TranslateItemAsync(movieId, hkProfile, config, forceRetranslate: false, onProgress: null, CancellationToken.None);

        Assert.Equal(25, ir.Cues.Count);
        Assert.Contains("{{char:elena}}", ir.Cues[0].TokenizedText);
        Assert.True(ir.Usage.TotalTokens >= 520);
        Assert.True(ir.Usage.LlmCalls >= 2);
        // Checkpoint should be cleaned up once complete.
        Assert.Null(store.LoadCheckpoint(movieId, hkProfile.GetTemplateKey()));
        // Second window prompt should receive prior translated lines from window 1 when >1 windows ran.
        if (pass2Prompts.Count > 1)
        {
            Assert.Contains("[READ-ONLY PRIOR TRANSLATED LINES", pass2Prompts[1]);
        }
    }

    [Fact]
    public void CrossCheckGuard_RejectsPoisonedProviderMetadata()
    {
        var context = new MediaStoryContext
        {
            ShowTitle = "Harbor Ward",
            OriginalTitle = "Harbor Ward",
            SeriesOverview = "Emergency room doctors at Harbor Ward including Dr. Martin Hayes.",
            CastRoles = [("Dr. Martin Hayes", "Jordan Ellis")]
        };

        // Completely unrelated show metadata should be rejected.
        Assert.False(MetadataEnrichmentService.PassesCrossCheckGuard(
            context,
            "Skyblade Chronicles",
            ["Kenji Sato", "Ren Takahashi", "Hana Mori"]));

        // Matching character/actor passes even if title is localized in CJK.
        Assert.True(MetadataEnrichmentService.PassesCrossCheckGuard(
            context,
            "海港急症室",
            ["Jordan Ellis", "Dr. Martin Hayes"]));
    }

    [Fact]
    public void VirtualSubtitleService_UsesContiguousArrayAlignedIndicesMirrorsZeroTicksAndCoexistsWithOpenCc()
    {
        var store = new PluginDataStore(_tempDir, Path.Combine(_tempDir, "cache"), NullLogger<PluginDataStore>.Instance);
        var materializer = new SubtitleMaterializer(store, new PostNormalizerService());
        var libMock = new Mock<ILibraryManager>();

        var config = new PluginConfiguration();
        var hkProfile = config.TargetProfiles.First(p => p.Id == "zh-hk-written");
        var itemId = Guid.NewGuid();
        var mediaSourceId = itemId.ToString("N");

        store.SaveIr(new CanonicalSubtitleIr
        {
            ItemId = itemId,
            TemplateKey = hkProfile.GetTemplateKey(),
            SeriesKey = "jf_item_test",
            Cues = [new CanonicalSubtitleCue { Index = 1, StartMs = 2_073_797, EndMs = 2_075_382, SourceText = "Are you really Thomas Reed?", TokenizedText = "你真的是湯瑪斯·列特？" }]
        });

        var svc = new VirtualSubtitleService(store, materializer, libMock.Object, NullLogger<VirtualSubtitleService>.Instance, () => config);
        var filter = new TranslatorPlaybackActionFilter(svc, NullLogger<TranslatorPlaybackActionFilter>.Instance);
        Assert.Equal(-100, filter.Order);

        var mediaSource = new MediaSourceInfo
        {
            Id = mediaSourceId,
            MediaStreams =
            [
                new MediaStream { Type = MediaStreamType.Video, Index = 0, Codec = "h264" },
                new MediaStream { Type = MediaStreamType.Audio, Index = 1, Codec = "aac", Language = "eng" },
                new MediaStream
                {
                    Type = MediaStreamType.Subtitle,
                    Index = 2,
                    Codec = "subrip",
                    Language = "eng",
                    DeliveryMethod = MediaBrowser.Model.Dlna.SubtitleDeliveryMethod.External,
                    DeliveryUrl = $"/Videos/{itemId:D}/{mediaSourceId}/Subtitles/2/0/Stream.vtt?ApiKey=tok"
                },
                new MediaStream
                {
                    Type = MediaStreamType.Subtitle,
                    Index = 3,
                    Codec = "vtt",
                    Language = "zh-Hant",
                    Title = "繁體 OpenCC",
                    DeliveryMethod = MediaBrowser.Model.Dlna.SubtitleDeliveryMethod.External,
                    DeliveryUrl = $"/Videos/{mediaSourceId}/{mediaSourceId}/Subtitles/3/20689000000/Stream.vtt?ApiKey=tok"
                }
            ]
        };

        svc.InjectIntoMediaSource(mediaSource, itemId, accessToken: "tok");

        // Contiguous index 4 matches array slot MediaStreams[4] so jellyfin-web / Jellyfin iOS lookup succeeds.
        Assert.Equal(5, mediaSource.MediaStreams.Count);
        var injected = mediaSource.MediaStreams[4];
        Assert.Equal(4, injected.Index);
        Assert.Equal("繁體中文 (香港) (LLM)", injected.Title);
        Assert.False(injected.IsDefault);
        // Must mirror real stream's /0/Stream.vtt (not OpenCC's buggy 20689000000 ticks) so resumed playback renders cues at real timestamps.
        Assert.Equal($"/Videos/{mediaSourceId}/{mediaSourceId}/Subtitles/4/0/Stream.vtt?ApiKey=tok", injected.DeliveryUrl);

        // OpenCC index 3 must NOT be claimed by SubtitleTranslator; contiguous index 4 MUST be claimed.
        Assert.False(svc.IsVirtualIndexForItem(itemId, 3, mediaSourceId));
        Assert.True(svc.IsVirtualIndexForItem(itemId, 4, mediaSourceId));

        // Stream.js at ticks=0 returns unescaped UTF-8 TrackEvents at the real 34m33s timestamp.
        var jsResponse = svc.TryGetVirtualSubtitle(itemId, 4, "js", 0, null, false, false, mediaSourceId);
        Assert.NotNull(jsResponse);
        Assert.Equal("application/json", jsResponse!.ContentType);
        var jsBody = Encoding.UTF8.GetString(jsResponse.Content);
        Assert.Contains("你真的是湯瑪斯·列特？", jsBody);
        Assert.Contains("\"StartPositionTicks\":20737970000", jsBody);

        // Legacy 10000+ index fallback remains supported.
        var legacyResponse = svc.TryGetVirtualSubtitle(itemId, 10_000, "srt", 0, null, false, false, mediaSourceId);
        Assert.NotNull(legacyResponse);
        Assert.Contains("你真的是湯瑪斯·列特？", Encoding.UTF8.GetString(legacyResponse!.Content));
    }

    [Fact]
    public void VirtualSubtitleService_PrefersExternalVttOverSrtAndHlsWhenDeviceProfileSupportsExternal()
    {
        var store = new PluginDataStore(_tempDir, Path.Combine(_tempDir, "cache"), NullLogger<PluginDataStore>.Instance);
        var materializer = new SubtitleMaterializer(store, new PostNormalizerService());
        var libMock = new Mock<ILibraryManager>();

        var config = new PluginConfiguration();
        var hkProfile = config.TargetProfiles.First(p => p.Id == "zh-hk-written");
        var itemId = Guid.NewGuid();
        var mediaSourceId = itemId.ToString("N");

        store.SaveIr(new CanonicalSubtitleIr
        {
            ItemId = itemId,
            TemplateKey = hkProfile.GetTemplateKey(),
            SeriesKey = "jf_item_ios",
            Cues = [new CanonicalSubtitleCue { Index = 1, StartMs = 1000, EndMs = 3000, SourceText = "Hello", TokenizedText = "你好" }]
        });

        var svc = new VirtualSubtitleService(store, materializer, libMock.Object, NullLogger<VirtualSubtitleService>.Instance, () => config);
        var deviceProfile = new MediaBrowser.Model.Dlna.DeviceProfile
        {
            SubtitleProfiles =
            [
                new MediaBrowser.Model.Dlna.SubtitleProfile { Format = "srt", Method = MediaBrowser.Model.Dlna.SubtitleDeliveryMethod.External },
                new MediaBrowser.Model.Dlna.SubtitleProfile { Format = "vtt", Method = MediaBrowser.Model.Dlna.SubtitleDeliveryMethod.External },
                new MediaBrowser.Model.Dlna.SubtitleProfile { Format = "vtt", Method = MediaBrowser.Model.Dlna.SubtitleDeliveryMethod.Hls }
            ]
        };

        var mediaSource = new MediaSourceInfo
        {
            Id = mediaSourceId,
            MediaStreams =
            [
                new MediaStream { Type = MediaStreamType.Video, Index = 0, Codec = "h264" },
                new MediaStream { Type = MediaStreamType.Subtitle, Index = 1, Codec = "subrip", DeliveryMethod = MediaBrowser.Model.Dlna.SubtitleDeliveryMethod.Hls }
            ]
        };

        svc.InjectIntoMediaSource(mediaSource, itemId, deviceProfile, accessToken: "tok");

        var injected = mediaSource.MediaStreams[2];
        Assert.Equal(2, injected.Index);
        Assert.Equal(MediaBrowser.Model.Dlna.SubtitleDeliveryMethod.External, injected.DeliveryMethod);
        Assert.Equal($"/Videos/{mediaSourceId}/{mediaSourceId}/Subtitles/2/0/Stream.vtt?ApiKey=tok", injected.DeliveryUrl);
    }

    [Fact]
    public async Task LlmSubtitleProvider_FastHitReturnsSrtAndMissEnqueuesBackgroundJob()
    {
        var store = new PluginDataStore(_tempDir, Path.Combine(_tempDir, "cache"), NullLogger<PluginDataStore>.Instance);
        var materializer = new SubtitleMaterializer(store, new PostNormalizerService());

        var readyId = Guid.NewGuid();
        var missingId = Guid.NewGuid();
        var missingMovie = new Movie { Id = missingId, Name = "Untranslated Film" };

        var config = new PluginConfiguration();
        var hkProfile = config.TargetProfiles.First(p => p.Id == "zh-hk-written");
        store.SaveIr(new CanonicalSubtitleIr
        {
            ItemId = readyId,
            TemplateKey = hkProfile.GetTemplateKey(),
            SeriesKey = "s1",
            Cues = [new CanonicalSubtitleCue { Index = 1, StartMs = 500, EndMs = 1500, SourceText = "Hello", TokenizedText = "哈囉" }]
        });

        var libMock = new Mock<ILibraryManager>();
        libMock.Setup(l => l.GetItemById(missingId)).Returns(missingMovie);
        var sourceMock = new Mock<IMediaSourceManager>();
        var encoderMock = new Mock<ISubtitleEncoder>();
        var httpFactoryMock = new Mock<IHttpClientFactory>();
        httpFactoryMock.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(new HttpClient());

        var metadata = new MetadataEnrichmentService(libMock.Object, store, httpFactoryMock.Object, NullLogger<MetadataEnrichmentService>.Instance);
        var pipeline = new TranslationPipelineService(
            libMock.Object, sourceMock.Object, encoderMock.Object, metadata,
            Mock.Of<ILlmChatClient>(), store, materializer, NullLogger<TranslationPipelineService>.Instance);

        using var queue = new TranslationJobQueueService(store, pipeline, libMock.Object, NullLogger<TranslationJobQueueService>.Instance, () => config);
        var provider = new LlmSubtitleProvider(libMock.Object, sourceMock.Object, store, materializer, queue, NullLogger<LlmSubtitleProvider>.Instance, () => config);

        // Fast-hit returns immediately.
        var hit = await provider.GetSubtitles(LlmSubtitleProvider.EncodeId(readyId, hkProfile.Id), CancellationToken.None);
        using var sr = new StreamReader(hit.Stream);
        Assert.Contains("哈囉", await sr.ReadToEndAsync());

        // Miss queues background job and throws user-friendly status without blocking.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            provider.GetSubtitles(LlmSubtitleProvider.EncodeId(missingId, hkProfile.Id), CancellationToken.None));
        Assert.Contains("queued in background", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(queue.GetJobs(), j => j.ItemId == missingId && j.TriggerSource == "subtitle-search");
    }

    [Fact]
    public async Task TranslationPipeline_SplitsOnValidationFailureAndFallsBackWithWarningOnBrokenPlaceholders()
    {
        var store = new PluginDataStore(_tempDir, Path.Combine(_tempDir, "cache"), NullLogger<PluginDataStore>.Instance);
        var materializer = new SubtitleMaterializer(store, new PostNormalizerService());

        var movieId = Guid.NewGuid();
        var movie = new Movie { Id = movieId, Name = "Stubborn Local Model Test" };
        var srt = new StringBuilder();
        for (var i = 1; i <= 14; i++)
        {
            var start = TimeSpan.FromSeconds(i * 3);
            var end = start.Add(TimeSpan.FromSeconds(2));
            srt.AppendLine(i.ToString());
            srt.AppendLine($"{start:hh\\:mm\\:ss\\,fff} --> {end:hh\\:mm\\:ss\\,fff}");
            srt.AppendLine($"Hello Elena line {i}");
            srt.AppendLine();
        }

        var libMock = new Mock<ILibraryManager>();
        libMock.Setup(l => l.GetItemById(movieId)).Returns(movie);
        libMock.Setup(l => l.GetPeople(It.IsAny<BaseItem>())).Returns([]);
        libMock.Setup(l => l.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([]);

        var sourceMock = new Mock<IMediaSourceManager>();
        sourceMock.Setup(m => m.GetStaticMediaSources(movie, false)).Returns(
        [
            new MediaSourceInfo
            {
                Id = movieId.ToString("N"),
                MediaStreams = [new MediaStream { Type = MediaStreamType.Subtitle, Index = 1, Codec = "subrip", Language = "eng" }]
            }
        ]);

        var encoderMock = new Mock<ISubtitleEncoder>();
        encoderMock.Setup(e => e.GetSubtitles(movie, It.IsAny<string>(), 1, It.IsAny<string>(), 0, 0, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(Encoding.UTF8.GetBytes(srt.ToString())));

        var httpFactoryMock = new Mock<IHttpClientFactory>();
        httpFactoryMock.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(new HttpClient());

        var llmMock = new Mock<ILlmChatClient>();
        llmMock.Setup(c => c.CompleteAsync(It.IsAny<EffectiveTranslationSettings>(), true, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LlmCompletionResult("{\"episodeBrief\":\"Brief\",\"toneNotes\":\"Tone\",\"entries\":[{\"category\":\"char\",\"sourceName\":\"Elena\",\"localized\":\"艾蓮娜\"}]}", new LlmTokenUsage { TotalTokens = 100, LlmCalls = 1 }));

        // Pass 2 emits an invented unknown placeholder {{char:unknown}} so validation splits and then accepts plain fallback with a warning.
        llmMock.Setup(c => c.CompleteAsync(It.IsAny<EffectiveTranslationSettings>(), false, It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((EffectiveTranslationSettings _, bool _, string _, string userPrompt, CancellationToken _) =>
            {
                var cues = new List<string>();
                var inSection = false;
                foreach (var line in userPrompt.Split('\n'))
                {
                    if (line.StartsWith("[TRANSLATE THESE CUES]", StringComparison.Ordinal)) { inSection = true; continue; }
                    if (line.StartsWith("[READ-ONLY UPCOMING", StringComparison.Ordinal)) break;
                    if (inSection)
                    {
                        var colon = line.IndexOf(':');
                        if (colon > 0 && int.TryParse(line[..colon].Trim(), out var id))
                        {
                            cues.Add($"{{\"id\": {id}, \"text\": \"{{{{char:unknown}}}}第{id}句\"}}");
                        }
                    }
                }

                return new LlmCompletionResult("{\"cues\":[" + string.Join(',', cues) + "]}", new LlmTokenUsage { TotalTokens = 120, LlmCalls = 1 });
            });

        var metadata = new MetadataEnrichmentService(libMock.Object, store, httpFactoryMock.Object, NullLogger<MetadataEnrichmentService>.Instance);
        var pipeline = new TranslationPipelineService(
            libMock.Object, sourceMock.Object, encoderMock.Object, metadata,
            llmMock.Object, store, materializer, NullLogger<TranslationPipelineService>.Instance);

        var config = new PluginConfiguration { EnableWikipediaLookup = false, SceneWindowSize = 20 };
        var hkProfile = config.TargetProfiles.First(p => p.Id == "zh-hk-written");

        var ir = await pipeline.TranslateItemAsync(movieId, hkProfile, config, forceRetranslate: false, onProgress: null, CancellationToken.None);

        Assert.Equal(14, ir.Cues.Count);
        Assert.NotEmpty(ir.Warnings);
        Assert.Contains(ir.Cues, c => c.HasFallbackWarning);
    }

    [Fact]
    public void ValidateChunkTranslations_DetectsMultiCueAlignmentSlipWithoutFalsePositives()
    {
        var window = new List<SubtitleCue>
        {
            new() { Index = 245, Text = "But why would it pick me, then?" },
            new() { Index = 246, Text = "I think we can expect great things from you, Mr. Reed." },
            new() { Index = 247, Text = "After all, the former director was brilliant." },
            new() { Index = 248, Text = "- I thought he was ruthless.\n- Does one preclude the other?" }
        };

        var shifted = new Dictionary<int, string>
        {
            [245] = "因為那把鑰匙的另一半",
            [246] = "還留在舊檔案室裡。",
            [247] = "那為甚麼會選中我？",
            [248] = "我想，湯瑪斯·列特先生，你將來必成大器。"
        };

        var (okShifted, _, reason) = TranslationPipelineService.ValidateChunkTranslations(window, shifted, new HashSet<string>());
        Assert.False(okShifted);
        Assert.Contains("slip", reason, StringComparison.OrdinalIgnoreCase);

        var aligned = new Dictionary<int, string>
        {
            [245] = "那為甚麼會選中我？",
            [246] = "列特先生，我想你將來必成大器。",
            [247] = "畢竟，前任主管也曾是個了不起的人物。",
            [248] = "- 我以為他冷酷無情。\n- 兩者互相排斥嗎？"
        };

        var (okAligned, _, _) = TranslationPipelineService.ValidateChunkTranslations(window, aligned, new HashSet<string>());
        Assert.True(okAligned);
    }

    [Fact]
    public void SourceTimingResyncService_AutoResyncsShiftedExternalSrtAndRejectsUnrelatedReplacement()
    {
        var store = new PluginDataStore(_tempDir, Path.Combine(_tempDir, "cache"), NullLogger<PluginDataStore>.Instance);
        var materializer = new SubtitleMaterializer(store, new PostNormalizerService());
        var libMock = new Mock<ILibraryManager>();
        var resync = new SourceTimingResyncService(store, materializer, libMock.Object, NullLogger<SourceTimingResyncService>.Instance);

        var config = new PluginConfiguration { EnableDiskCache = true };
        var hkProfile = config.TargetProfiles.First(p => p.Id == "zh-hk-written");
        var itemId = Guid.NewGuid();
        var mediaSourceId = itemId.ToString("N");

        var srtPath = Path.Combine(_tempDir, "episode.en.srt");
        File.WriteAllText(srtPath, """
            1
            00:00:10,000 --> 00:00:12,000
            Good morning, Tom.

            2
            00:00:15,000 --> 00:00:17,500
            Are you ready for the shift?
            """);
        var initialInfo = new FileInfo(srtPath);

        var ir = new CanonicalSubtitleIr
        {
            ItemId = itemId,
            MediaSourceId = mediaSourceId,
            TemplateKey = hkProfile.GetTemplateKey(),
            SeriesKey = "drama_resync",
            SourcePath = srtPath,
            SourceFormat = "srt",
            SourceLastWriteTicks = initialInfo.LastWriteTimeUtc.Ticks,
            SourceFileLength = initialInfo.Length,
            Cues =
            [
                new CanonicalSubtitleCue { Index = 1, StartMs = 10_000, EndMs = 12_000, SourceText = "Good morning, Tom.", TokenizedText = "早安，湯姆。" },
                new CanonicalSubtitleCue { Index = 2, StartMs = 15_000, EndMs = 17_500, SourceText = "Are you ready for the shift?", TokenizedText = "準備好值班了嗎？" }
            ]
        };
        store.SaveIr(ir);

        var svc = new VirtualSubtitleService(store, materializer, libMock.Object, NullLogger<VirtualSubtitleService>.Instance, () => config, resync);
        var before = Encoding.UTF8.GetString(svc.TryGetVirtualSubtitle(itemId, 10_000, "srt", 0, null, false, false, mediaSourceId)!.Content);
        Assert.Contains("00:00:10,000 --> 00:00:12,000", before);

        // Simulate Bazarr subsync shifting all cues forward by +2.5s on disk.
        File.WriteAllText(srtPath, """
            1
            00:00:12,500 --> 00:00:14,500
            Good morning, Tom.

            2
            00:00:17,500 --> 00:00:20,000
            Are you ready for the shift?
            """);
        File.SetLastWriteTimeUtc(srtPath, initialInfo.LastWriteTimeUtc.AddSeconds(5));

        // Next virtual subtitle request auto-resyncs timings and invalidates stale disk cache with 0 LLM calls.
        var after = Encoding.UTF8.GetString(svc.TryGetVirtualSubtitle(itemId, 10_000, "srt", 0, null, false, false, mediaSourceId)!.Content);
        Assert.Contains("00:00:12,500 --> 00:00:14,500", after);
        Assert.Contains("00:00:17,500 --> 00:00:20,000", after);
        Assert.Contains("早安，湯姆。", after);

        // Subsequent check with unchanged file fast-paths as unchanged.
        var reloaded = store.LoadIr(itemId, hkProfile.GetTemplateKey())!;
        var unchanged = resync.EnsureUpToDate(reloaded, config);
        Assert.Equal("unchanged", unchanged.Reason);
        Assert.Equal(12_500, reloaded.Cues[0].StartMs);

        // Safety guard: replacing the file with a completely unrelated script must NOT corrupt IR timings.
        File.WriteAllText(srtPath, """
            1
            00:05:00,000 --> 00:05:02,000
            Completely unrelated dialogue from another movie.

            2
            00:05:10,000 --> 00:05:12,000
            Nothing matches the original cues here.
            """);
        File.SetLastWriteTimeUtc(srtPath, initialInfo.LastWriteTimeUtc.AddSeconds(10));

        var rejected = resync.EnsureUpToDate(reloaded, config);
        Assert.False(rejected.Applied);
        Assert.Equal("match-below-threshold", rejected.Reason);
        Assert.Equal(12_500, reloaded.Cues[0].StartMs);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
