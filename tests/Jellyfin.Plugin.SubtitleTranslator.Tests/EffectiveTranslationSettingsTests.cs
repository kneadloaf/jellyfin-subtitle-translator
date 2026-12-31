using System.Text.Json;
using System.Xml.Serialization;
using Jellyfin.Plugin.SubtitleTranslator.Configuration;
using Jellyfin.Plugin.SubtitleTranslator.Models;
using Jellyfin.Plugin.SubtitleTranslator.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.SubtitleTranslator.Tests;

public class EffectiveTranslationSettingsTests
{
    [Fact]
    public void Resolve_CascadesBuiltInToGlobalToPerProfile()
    {
        var global = new PluginConfiguration
        {
            LlmBaseUrl = "http://global:11434/v1",
            LlmModel = "global-p2",
            Pass1Model = "global-p1",
            LlmTemperature = 0.3,
            SceneWindowSize = 45,
            SceneContextOverlap = 6,
            Pass1SampleLines = 180,
            Pass1GlossaryCap = 80,
            Pass2GlossaryCap = 35,
            Pass1SystemPrompt = "Global P1 for {Locale}.",
            Pass2SystemPrompt = string.Empty
        };

        var inheritingProfile = new TargetProfile
        {
            Id = "zh-hk-written",
            Locale = "zh-HK",
            Register = "written-subtitle",
            NamingPolicy = "hybrid",
            StyleNotes = "Concise HK written tone."
        };

        var resolvedDefault = EffectiveTranslationSettings.Resolve(global, inheritingProfile);
        Assert.Equal("http://global:11434/v1", resolvedDefault.Pass2BaseUrl);
        Assert.Equal("global-p2", resolvedDefault.Pass2Model);
        Assert.Equal("global-p1", resolvedDefault.Pass1Model);
        Assert.Equal(0.3, resolvedDefault.Temperature);
        Assert.Equal(45, resolvedDefault.SceneWindowSize);
        Assert.Equal(6, resolvedDefault.SceneContextOverlap);
        Assert.Equal(180, resolvedDefault.Pass1SampleLines);
        Assert.Equal(80, resolvedDefault.Pass1GlossaryCap);
        Assert.Equal(35, resolvedDefault.Pass2GlossaryCap);
        Assert.Contains("Global P1 for zh-HK.", resolvedDefault.Pass1SystemPromptBase);
        Assert.Contains("Concise HK written tone.", resolvedDefault.Pass1SystemPromptBase);
        // Blank global Pass2 prompt falls back to Tier 1 built-in default with token expansion.
        Assert.Contains("translating into zh-HK (written-subtitle)", resolvedDefault.Pass2SystemPromptBase);

        // Now add Tier 3 per-profile overrides.
        var customProfile = new TargetProfile
        {
            Id = "yue-hk-spoken",
            Locale = "yue-HK",
            Register = "colloquial-spoken",
            NamingPolicy = "hybrid",
            StyleNotes = "Natural HK Cantonese.",
            LlmBaseUrlOverride = "https://api.example.com/v1",
            LlmApiKeyOverride = "secret-override",
            LlmModelOverride = "cantonese-pro",
            Pass1ModelOverride = "cantonese-director",
            LlmTemperatureOverride = 0.45,
            SceneWindowSizeOverride = 30,
            SceneContextOverlapOverride = 10,
            Pass1SampleLinesOverride = 220,
            Pass1GlossaryCapOverride = 100,
            Pass2GlossaryCapOverride = 50,
            Pass2SystemPromptOverride = "Custom {Locale} prompt ({Register}). {StyleNotes}"
        };

        var resolvedCustom = EffectiveTranslationSettings.Resolve(global, customProfile);
        Assert.Equal("https://api.example.com/v1", resolvedCustom.Pass2BaseUrl);
        Assert.Equal("https://api.example.com/v1", resolvedCustom.Pass1BaseUrl); // Inherits profile Pass2 base URL
        Assert.Equal("secret-override", resolvedCustom.Pass1ApiKey);
        Assert.Equal("cantonese-pro", resolvedCustom.Pass2Model);
        Assert.Equal("cantonese-director", resolvedCustom.Pass1Model);
        Assert.Equal(0.45, resolvedCustom.Temperature);
        Assert.Equal(30, resolvedCustom.SceneWindowSize);
        Assert.Equal(10, resolvedCustom.SceneContextOverlap);
        Assert.Equal(220, resolvedCustom.Pass1SampleLines);
        Assert.Equal(100, resolvedCustom.Pass1GlossaryCap);
        Assert.Equal(50, resolvedCustom.Pass2GlossaryCap);
        Assert.Equal("Custom yue-HK prompt (colloquial-spoken). Style notes: Natural HK Cantonese.", resolvedCustom.Pass2SystemPromptBase);

        // Guardrail: Pass 1 and Pass 2 system prompt builders always append strict JSON and placeholder contracts.
        var fullPass1 = TranslationPipelineService.BuildPass1SystemPrompt(resolvedCustom);
        Assert.Contains("STRICT JSON", fullPass1);
        Assert.Contains("episodeBrief", fullPass1);
        Assert.Contains("forms", fullPass1);

        var fullPass2 = TranslationPipelineService.BuildPass2SystemPrompt(resolvedCustom, usePlaceholderMode: true);
        Assert.Contains("Custom yue-HK prompt", fullPass2);
        Assert.Contains("{{char:harry_potter.harry}}", fullPass2);
        Assert.Contains("STRICT JSON", fullPass2);
    }

    [Fact]
    public void XmlSerialization_PreservesNullAndNonNullProfileOverrides()
    {
        var config = new PluginConfiguration
        {
            Pass1SampleLines = 200,
            Pass1SystemPrompt = "Global P1",
            Pass2SystemPrompt = "Global P2"
        };

        // Leave profile 0 overrides null; set overrides on profile 2 (yue-hk-spoken).
        var yue = config.TargetProfiles.First(p => p.Id == "yue-hk-spoken");
        yue.LlmModelOverride = "yue-special";
        yue.LlmTemperatureOverride = 0.4;
        yue.SceneWindowSizeOverride = 35;
        yue.Pass2SystemPromptOverride = "Speak Cantonese.";

        var serializer = new XmlSerializer(typeof(PluginConfiguration));
        using var sw = new StringWriter();
        serializer.Serialize(sw, config);

        using var sr = new StringReader(sw.ToString());
        var roundTripped = (PluginConfiguration)serializer.Deserialize(sr)!;

        Assert.Equal(4, roundTripped.TargetProfiles.Length);
        Assert.Equal(200, roundTripped.Pass1SampleLines);
        Assert.Equal("Global P1", roundTripped.Pass1SystemPrompt);

        var hkOut = roundTripped.TargetProfiles.First(p => p.Id == "zh-hk-written");
        Assert.Null(hkOut.LlmModelOverride);
        Assert.Null(hkOut.LlmTemperatureOverride);
        Assert.Null(hkOut.SceneWindowSizeOverride);

        var yueOut = roundTripped.TargetProfiles.First(p => p.Id == "yue-hk-spoken");
        Assert.Equal("yue-special", yueOut.LlmModelOverride);
        Assert.Equal(0.4, yueOut.LlmTemperatureOverride);
        Assert.Equal(35, yueOut.SceneWindowSizeOverride);
        Assert.Equal("Speak Cantonese.", yueOut.Pass2SystemPromptOverride);
    }

    [Fact]
    public void TokenUsageAndProviderStats_ParseUsageAndAutoResetOnProviderSwitch()
    {
        using var doc = JsonDocument.Parse("""
            {
              "usage": {
                "prompt_tokens": 120,
                "completion_tokens": 348,
                "total_tokens": 468,
                "completion_tokens_details": { "reasoning_tokens": 300 }
              }
            }
            """);

        var parsed = OpenAiCompatibleLlmClient.ParseTokenUsage(doc.RootElement);
        Assert.Equal(120, parsed.PromptTokens);
        Assert.Equal(348, parsed.CompletionTokens);
        Assert.Equal(300, parsed.ReasoningTokens);
        Assert.Equal(468, parsed.TotalTokens);
        Assert.Equal(1, parsed.LlmCalls);

        var tempDir = Path.Combine(Path.GetTempPath(), "st-usage-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new PluginDataStore(tempDir, Path.Combine(tempDir, "cache"), NullLogger<PluginDataStore>.Instance);
            store.RecordProviderUsage("https://api.z.ai/api/coding/paas/v4", parsed);
            store.RecordProviderUsage("https://api.z.ai/api/coding/paas/v4/", parsed);

            var zaiStats = store.GetProviderUsage("https://api.z.ai/api/coding/paas/v4");
            Assert.Equal(936, zaiStats.TotalTokens);
            Assert.Equal(2, zaiStats.LlmCalls);

            // Switching to a different provider returns zeroed stats immediately and clears on next record.
            var switched = store.GetProviderUsage("https://api.example.com/v1");
            Assert.Equal(0, switched.TotalTokens);
            Assert.Equal(0, switched.LlmCalls);

            var recordedNew = store.RecordProviderUsage("https://api.example.com/v1", new LlmTokenUsage { TotalTokens = 50, LlmCalls = 1 });
            Assert.Equal(50, recordedNew.TotalTokens);
            Assert.Equal(1, recordedNew.LlmCalls);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void ThinkingLevels_RespectCascadeLegacyFallbackAndPayloadSerialization()
    {
        // Legacy boolean compatibility.
        var legacyGlobal = new PluginConfiguration { DisablePass1Thinking = false, DisablePass2Thinking = true };
        var inherit = new TargetProfile { Id = "a", Locale = "zh-HK" };
        var overrideBackOn = new TargetProfile { Id = "b", Locale = "yue-HK", DisablePass2ThinkingOverride = false };

        var r1 = EffectiveTranslationSettings.Resolve(legacyGlobal, inherit);
        Assert.False(r1.DisablePass1Thinking);
        Assert.True(r1.DisablePass2Thinking);
        Assert.Equal("off", r1.Pass2ThinkingLevel);

        var r2 = EffectiveTranslationSettings.Resolve(legacyGlobal, overrideBackOn);
        Assert.False(r2.DisablePass2Thinking);
        Assert.Equal(string.Empty, r2.Pass2ThinkingLevel);

        // Explicit level cascade: Global -> Profile override.
        var leveledGlobal = new PluginConfiguration { Pass1ThinkingLevel = "high", Pass2ThinkingLevel = "medium" };
        var profileLow = new TargetProfile { Id = "c", Locale = "zh-HK", Pass2ThinkingLevelOverride = "low" };
        var profileDefault = new TargetProfile { Id = "d", Locale = "zh-HK", Pass2ThinkingLevelOverride = "default" };

        var r3 = EffectiveTranslationSettings.Resolve(leveledGlobal, inherit);
        Assert.Equal("high", r3.Pass1ThinkingLevel);
        Assert.Equal("medium", r3.Pass2ThinkingLevel);

        var r4 = EffectiveTranslationSettings.Resolve(leveledGlobal, profileLow);
        Assert.Equal("low", r4.Pass2ThinkingLevel);

        var r5 = EffectiveTranslationSettings.Resolve(leveledGlobal, profileDefault);
        Assert.Equal(string.Empty, r5.Pass2ThinkingLevel);

        // Payload serialization checks.
        var pDefault = OpenAiCompatibleLlmClient.BuildChatPayload("glm-5.3-flash", 0.25, "sys", "usr", "");
        Assert.False(pDefault.ContainsKey("thinking"));
        Assert.False(pDefault.ContainsKey("reasoning_effort"));

        var pOff = OpenAiCompatibleLlmClient.BuildChatPayload("glm-5.3-flash", 0.25, "sys", "usr", "off");
        Assert.True(pOff.ContainsKey("thinking"));
        Assert.False(pOff.ContainsKey("reasoning_effort"));

        var pMed = OpenAiCompatibleLlmClient.BuildChatPayload("glm-5.3-flash", 0.25, "sys", "usr", "medium");
        Assert.False(pMed.ContainsKey("thinking"));
        Assert.Equal("medium", pMed["reasoning_effort"]);
    }

    [Fact]
    public void DebugLogRotationAndCachePruning_KeepDiskUsageBounded()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "st-debug-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new PluginDataStore(tempDir, Path.Combine(tempDir, "cache"), NullLogger<PluginDataStore>.Instance);

            // Seed debug logs across 5 days and verify 3-day retention prunes the oldest 2.
            var day1 = new DateTime(2026, 12, 27, 10, 0, 0, DateTimeKind.Utc);
            store.AppendLlmDebugLog(new { seq = 1 }, retentionDays: 3, utcNowOverride: day1);
            store.AppendLlmDebugLog(new { seq = 2 }, retentionDays: 3, utcNowOverride: day1.AddDays(1));
            store.AppendLlmDebugLog(new { seq = 3 }, retentionDays: 3, utcNowOverride: day1.AddDays(2));
            store.AppendLlmDebugLog(new { seq = 4 }, retentionDays: 3, utcNowOverride: day1.AddDays(3));
            store.AppendLlmDebugLog(new { seq = 5 }, retentionDays: 3, utcNowOverride: day1.AddDays(4));

            var logFiles = Directory.GetFiles(store.LlmDebugDirectory, "llm-debug-*.jsonl")
                .Select(f => Path.GetFileName(f)!)
                .OrderBy(x => x)
                .ToArray();
            Assert.Equal(new[] { "llm-debug-2026-12-29.jsonl", "llm-debug-2026-12-30.jsonl", "llm-debug-2026-12-31.jsonl" }, logFiles);

            // Verify .sub disk cache pruning bounds file count cleanly.
            for (var i = 0; i < 12; i++)
            {
                store.WriteCachedSubtitle($"key-{i}", System.Text.Encoding.UTF8.GetBytes($"sub-{i}"));
            }

            var removed = store.PruneMaterializedCache(maxFiles: 8, targetFiles: 5);
            Assert.Equal(7, removed);
            Assert.Equal(5, Directory.GetFiles(store.CacheDirectory, "*.sub").Length);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void ListModelsHelpers_ParseOpenAiAndOllamaPayloadsAndBuildUrls()
    {
        Assert.Equal("https://api.z.ai/api/coding/paas/v4/models", OpenAiCompatibleLlmClient.BuildModelsUrl("https://api.z.ai/api/coding/paas/v4/"));
        Assert.Equal("https://api.z.ai/api/coding/paas/v4/models", OpenAiCompatibleLlmClient.BuildModelsUrl("https://api.z.ai/api/coding/paas/v4/chat/completions"));

        var openAi = OpenAiCompatibleLlmClient.ParseModelIds("""{"data":[{"id":"glm-5.4"},{"id":"glm-5.3-flash"},{"id":"glm-5.4"}]}""");
        Assert.Equal(new[] { "glm-5.3-flash", "glm-5.4" }, openAi);

        var ollama = OpenAiCompatibleLlmClient.ParseModelIds("""{"models":[{"name":"qwen3:14b"},{"id":"llama3.3"}]}""");
        Assert.Equal(new[] { "llama3.3", "qwen3:14b" }, ollama);
    }

    [Fact]
    public void PresetCatalog_ContainsUniqueRegionalAndDialectVariants()
    {
        var catalog = TargetProfile.CreatePresetCatalog();
        Assert.True(catalog.Count >= 18);
        Assert.Equal(catalog.Count, catalog.Select(p => p.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains(catalog, p => p.Id == "es-ar" && string.IsNullOrEmpty(p.SwapGroup));
        Assert.Contains(catalog, p => p.Id == "fr-ca" && string.IsNullOrEmpty(p.SwapGroup));
        Assert.Contains(catalog, p => p.Id == "zh-my-written" && p.SwapGroup == "zh-written");
        Assert.Contains(catalog, p => p.Id == "pt-br" && p.SwapGroup == "pt-written");
        Assert.Contains(catalog, p => p.Id == "pt-pt" && p.SwapGroup == "pt-written");
    }
}
