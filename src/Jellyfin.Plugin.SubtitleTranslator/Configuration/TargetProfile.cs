namespace Jellyfin.Plugin.SubtitleTranslator.Configuration;

/// <summary>
/// Data-driven, dialect-agnostic translation target profile.
/// </summary>
public class TargetProfile
{
    /// <summary>
    /// Gets or sets the stable profile slug used for storage and virtual track routing.
    /// </summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the human-readable display name shown in the Dashboard and subtitle picker.
    /// </summary>
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether this profile is active for translation and virtual tracks.
    /// </summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Gets or sets the target BCP-47 locale/region tag (e.g. zh-HK, zh-TW, yue-HK, en-US, es-AR).
    /// </summary>
    public string Locale { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the register or subtitle style (e.g. written-subtitle, colloquial-spoken, formal, period).
    /// </summary>
    public string Register { get; set; } = "written-subtitle";

    /// <summary>
    /// Gets or sets an optional grammar-compatible family key for sharing canonical tokenized templates.
    /// Leave empty for a standalone LLM rewrite (e.g. spoken Cantonese or voseo Spanish).
    /// </summary>
    public string SwapGroup { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the TMDb API language tag (e.g. zh-HK, zh-TW, en-US).
    /// </summary>
    public string TmdbLanguage { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the Wikidata sitelink key (e.g. zhwiki, enwiki, eswiki, jawiki).
    /// </summary>
    public string WikipediaSite { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets an optional MediaWiki language variant (e.g. zh-hk, zh-tw, zh-my, zh-sg).
    /// </summary>
    public string WikipediaVariant { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the proper-noun naming policy: hybrid, localize-all, or keep-source.
    /// </summary>
    public string NamingPolicy { get; set; } = "hybrid";

    /// <summary>
    /// Gets or sets an optional deterministic post-normalizer (e.g. opencc:t2hk, opencc:t2twp, opencc:t2s, none).
    /// </summary>
    public string PostNormalizer { get; set; } = "none";

    /// <summary>
    /// Gets or sets a value indicating whether to materialize Target stacked over Source at zero extra LLM cost.
    /// </summary>
    public bool Bilingual { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether to strip non-spoken bracketed SDH cues on output.
    /// </summary>
    public bool StripSdhCues { get; set; } = true;

    /// <summary>
    /// Gets or sets optional extra style guidance injected into LLM prompts for this profile.
    /// </summary>
    public string StyleNotes { get; set; } = string.Empty;

    // --- Optional Per-Profile Overrides (blank/null inherits Global -> Built-in Default) ---

    /// <summary>
    /// Gets or sets an optional per-profile Pass 2 / default LLM base URL override.
    /// </summary>
    public string? LlmBaseUrlOverride { get; set; }

    /// <summary>
    /// Gets or sets an optional per-profile Pass 2 / default LLM API key override.
    /// </summary>
    public string? LlmApiKeyOverride { get; set; }

    /// <summary>
    /// Gets or sets an optional per-profile Pass 2 / default LLM model ID override.
    /// </summary>
    public string? LlmModelOverride { get; set; }

    /// <summary>
    /// Gets or sets an optional per-profile Pass 1 LLM base URL override.
    /// </summary>
    public string? Pass1BaseUrlOverride { get; set; }

    /// <summary>
    /// Gets or sets an optional per-profile Pass 1 LLM API key override.
    /// </summary>
    public string? Pass1ApiKeyOverride { get; set; }

    /// <summary>
    /// Gets or sets an optional per-profile Pass 1 LLM model ID override.
    /// </summary>
    public string? Pass1ModelOverride { get; set; }

    /// <summary>
    /// Gets or sets an optional per-profile sampling temperature override.
    /// </summary>
    public double? LlmTemperatureOverride { get; set; }

    /// <summary>
    /// Gets or sets an optional per-profile Pass 2 scene window size override (20-80 cues).
    /// </summary>
    public int? SceneWindowSizeOverride { get; set; }

    /// <summary>
    /// Gets or sets an optional per-profile prior-translated / upcoming-source overlap override (0-15 cues).
    /// </summary>
    public int? SceneContextOverlapOverride { get; set; }

    /// <summary>
    /// Gets or sets an optional per-profile Pass 1 sampled script line budget override (20-500 cues).
    /// </summary>
    public int? Pass1SampleLinesOverride { get; set; }

    /// <summary>
    /// Gets or sets an optional per-profile Pass 1 existing glossary entry cap override (10-200).
    /// </summary>
    public int? Pass1GlossaryCapOverride { get; set; }

    /// <summary>
    /// Gets or sets an optional per-profile Pass 2 relevant glossary slice cap override (10-150).
    /// </summary>
    public int? Pass2GlossaryCapOverride { get; set; }

    /// <summary>
    /// Gets or sets an optional per-profile Pass 1 system prompt override (supports {Locale}, {Register}, {NamingPolicy}, {StyleNotes}).
    /// </summary>
    public string? Pass1SystemPromptOverride { get; set; }

    /// <summary>
    /// Gets or sets an optional per-profile Pass 2 system prompt override (supports {Locale}, {Register}, {NamingPolicy}, {StyleNotes}).
    /// </summary>
    public string? Pass2SystemPromptOverride { get; set; }

    /// <summary>
    /// Gets or sets an optional per-profile Pass 1 thinking level override ("default", "off", "minimal", "low", "medium", "high", "max").
    /// Blank/null inherits Global.
    /// </summary>
    public string? Pass1ThinkingLevelOverride { get; set; }

    /// <summary>
    /// Gets or sets an optional per-profile Pass 2 thinking level override ("default", "off", "minimal", "low", "medium", "high", "max").
    /// Blank/null inherits Global.
    /// </summary>
    public string? Pass2ThinkingLevelOverride { get; set; }

    /// <summary>
    /// Gets or sets a legacy per-profile override to disable reasoning/thinking on Pass 1 calls.
    /// </summary>
    public bool? DisablePass1ThinkingOverride { get; set; }

    /// <summary>
    /// Gets or sets a legacy per-profile override to disable reasoning/thinking on Pass 2 calls.
    /// </summary>
    public bool? DisablePass2ThinkingOverride { get; set; }

    /// <summary>
    /// Computes the canonical IR template key for this profile (shared swapGroup or standalone profile).
    /// </summary>
    public string GetTemplateKey()
    {
        if (!string.IsNullOrWhiteSpace(SwapGroup))
        {
            return "group_" + SanitizeKey(SwapGroup);
        }

        return "profile_" + SanitizeKey(string.IsNullOrWhiteSpace(Id) ? Locale : Id);
    }

    /// <summary>
    /// Returns the built-in starter target profiles.
    /// </summary>
    public static List<TargetProfile> CreateStarterPresets()
    {
        return
        [
            new TargetProfile
            {
                Id = "zh-hk-written",
                DisplayName = "繁體中文 (香港)",
                Enabled = true,
                Locale = "zh-HK",
                Register = "written-subtitle",
                SwapGroup = "zh-written",
                TmdbLanguage = "zh-HK",
                WikipediaSite = "zhwiki",
                WikipediaVariant = "zh-hk",
                NamingPolicy = "hybrid",
                PostNormalizer = "opencc:s2t+t2hk",
                Bilingual = false,
                StripSdhCues = true,
                StyleNotes = "Strictly Standard Written Chinese (書面語) with Hong Kong conventions — NEVER use spoken Cantonese characters or particles (no 佢/嘅/咗/唔/咩/喺/嗰/啲/係/咁/嚟/冇). Idiomatic phrasing, concise subtitle pacing, no literal machine-translation calques."
            },
            new TargetProfile
            {
                Id = "zh-tw-written",
                DisplayName = "繁體中文 (台灣)",
                Enabled = false,
                Locale = "zh-TW",
                Register = "written-subtitle",
                SwapGroup = "zh-written",
                TmdbLanguage = "zh-TW",
                WikipediaSite = "zhwiki",
                WikipediaVariant = "zh-tw",
                NamingPolicy = "hybrid",
                PostNormalizer = "opencc:s2t+t2twp",
                Bilingual = false,
                StripSdhCues = true,
                StyleNotes = "Natural Taiwanese written subtitle Chinese. Idiomatic phrasing and Taiwan lexical conventions."
            },
            new TargetProfile
            {
                Id = "yue-hk-spoken",
                DisplayName = "粵語 (香港)",
                Enabled = false,
                Locale = "yue-HK",
                Register = "colloquial-spoken",
                SwapGroup = string.Empty,
                TmdbLanguage = "zh-HK",
                WikipediaSite = "zhwiki",
                WikipediaVariant = "zh-hk",
                NamingPolicy = "hybrid",
                PostNormalizer = "opencc:s2t+t2hk",
                Bilingual = false,
                StripSdhCues = true,
                StyleNotes = "Authentic spoken Hong Kong Cantonese subtitles (粵語口語) with natural sentence-final particles matching speaker tone and register."
            },
            new TargetProfile
            {
                Id = "en-us",
                DisplayName = "English (US)",
                Enabled = false,
                Locale = "en-US",
                Register = "written-subtitle",
                SwapGroup = "en",
                TmdbLanguage = "en-US",
                WikipediaSite = "enwiki",
                WikipediaVariant = string.Empty,
                NamingPolicy = "localize-all",
                PostNormalizer = "none",
                Bilingual = false,
                StripSdhCues = true,
                StyleNotes = "Natural American English drama subtitles with idiomatic dialogue and clean subtitle pacing."
            }
        ];
    }

    /// <summary>
    /// Returns the full built-in catalog of dialect and regional language variant presets available in the Dashboard picker.
    /// </summary>
    public static List<TargetProfile> CreatePresetCatalog()
    {
        return
        [
            .. CreateStarterPresets(),
            new TargetProfile
            {
                Id = "zh-my-written",
                DisplayName = "简体中文 (马来西亚/新加坡)",
                Enabled = false,
                Locale = "zh-MY",
                Register = "written-subtitle",
                SwapGroup = "zh-written",
                TmdbLanguage = "zh-SG",
                WikipediaSite = "zhwiki",
                WikipediaVariant = "zh-my",
                NamingPolicy = "localize-all",
                PostNormalizer = "opencc:t2s",
                Bilingual = false,
                StripSdhCues = true,
                StyleNotes = "Natural Malaysian and Singaporean written Chinese subtitles (新马华语书面语) using local lexical conventions and concise pacing."
            },
            new TargetProfile
            {
                Id = "zh-cn-written",
                DisplayName = "简体中文 (中国大陆)",
                Enabled = false,
                Locale = "zh-CN",
                Register = "written-subtitle",
                SwapGroup = "zh-written",
                TmdbLanguage = "zh-CN",
                WikipediaSite = "zhwiki",
                WikipediaVariant = "zh-cn",
                NamingPolicy = "localize-all",
                PostNormalizer = "opencc:t2s",
                Bilingual = false,
                StripSdhCues = true,
                StyleNotes = "Natural Mainland Simplified Chinese subtitles with idiomatic dialogue and concise subtitle pacing."
            },
            new TargetProfile
            {
                Id = "zh-tw-colloquial",
                DisplayName = "繁體中文 (台灣口語)",
                Enabled = false,
                Locale = "zh-TW",
                Register = "colloquial-spoken",
                SwapGroup = string.Empty,
                TmdbLanguage = "zh-TW",
                WikipediaSite = "zhwiki",
                WikipediaVariant = "zh-tw",
                NamingPolicy = "localize-all",
                PostNormalizer = "opencc:s2t+t2twp",
                Bilingual = false,
                StripSdhCues = true,
                StyleNotes = "Natural colloquial Taiwanese Mandarin dialogue (台灣口語字幕) with authentic local phrasing, particles, and conversational rhythm."
            },
            new TargetProfile
            {
                Id = "en-gb",
                DisplayName = "English (UK)",
                Enabled = false,
                Locale = "en-GB",
                Register = "written-subtitle",
                SwapGroup = "en",
                TmdbLanguage = "en-GB",
                WikipediaSite = "enwiki",
                WikipediaVariant = string.Empty,
                NamingPolicy = "localize-all",
                PostNormalizer = "none",
                Bilingual = false,
                StripSdhCues = true,
                StyleNotes = "Natural British English subtitles using UK spelling and idiomatic phrasing."
            },
            new TargetProfile
            {
                Id = "es-es",
                DisplayName = "Español (España)",
                Enabled = false,
                Locale = "es-ES",
                Register = "written-subtitle",
                SwapGroup = "es-written",
                TmdbLanguage = "es-ES",
                WikipediaSite = "eswiki",
                WikipediaVariant = string.Empty,
                NamingPolicy = "hybrid",
                PostNormalizer = "none",
                Bilingual = false,
                StripSdhCues = true,
                StyleNotes = "Natural Castilian Spanish subtitles (España) using vosotros where appropriate and concise subtitle pacing."
            },
            new TargetProfile
            {
                Id = "es-mx",
                DisplayName = "Español (Latinoamérica)",
                Enabled = false,
                Locale = "es-MX",
                Register = "written-subtitle",
                SwapGroup = "es-written",
                TmdbLanguage = "es-MX",
                WikipediaSite = "eswiki",
                WikipediaVariant = string.Empty,
                NamingPolicy = "hybrid",
                PostNormalizer = "none",
                Bilingual = false,
                StripSdhCues = true,
                StyleNotes = "Natural Latin American Spanish subtitles using ustedes and neutral Mexican/LatAm phrasing."
            },
            new TargetProfile
            {
                Id = "es-ar",
                DisplayName = "Español (Argentina / Rioplatense)",
                Enabled = false,
                Locale = "es-AR",
                Register = "colloquial-spoken",
                SwapGroup = string.Empty,
                TmdbLanguage = "es-MX",
                WikipediaSite = "eswiki",
                WikipediaVariant = string.Empty,
                NamingPolicy = "hybrid",
                PostNormalizer = "none",
                Bilingual = false,
                StripSdhCues = true,
                StyleNotes = "Natural Rioplatense Argentine Spanish subtitles using authentic voseo verb forms (vos tenés, vení) and conversational phrasing."
            },
            new TargetProfile
            {
                Id = "pt-br",
                DisplayName = "Português (Brasil)",
                Enabled = false,
                Locale = "pt-BR",
                Register = "written-subtitle",
                SwapGroup = "pt-written",
                TmdbLanguage = "pt-BR",
                WikipediaSite = "ptwiki",
                WikipediaVariant = string.Empty,
                NamingPolicy = "hybrid",
                PostNormalizer = "none",
                Bilingual = false,
                StripSdhCues = true,
                StyleNotes = "Natural Brazilian Portuguese subtitles using você and natural Brazilian idioms."
            },
            new TargetProfile
            {
                Id = "pt-pt",
                DisplayName = "Português (Portugal)",
                Enabled = false,
                Locale = "pt-PT",
                Register = "written-subtitle",
                SwapGroup = "pt-written",
                TmdbLanguage = "pt-PT",
                WikipediaSite = "ptwiki",
                WikipediaVariant = string.Empty,
                NamingPolicy = "hybrid",
                PostNormalizer = "none",
                Bilingual = false,
                StripSdhCues = true,
                StyleNotes = "Natural European Portuguese subtitles (Portugal) using tu/você register and European vocabulary."
            },
            new TargetProfile
            {
                Id = "fr-fr",
                DisplayName = "Français (France)",
                Enabled = false,
                Locale = "fr-FR",
                Register = "written-subtitle",
                SwapGroup = "fr-written",
                TmdbLanguage = "fr-FR",
                WikipediaSite = "frwiki",
                WikipediaVariant = string.Empty,
                NamingPolicy = "hybrid",
                PostNormalizer = "none",
                Bilingual = false,
                StripSdhCues = true,
                StyleNotes = "Natural Metropolitan French subtitles matching speaker tu/vous register and concise reading speed."
            },
            new TargetProfile
            {
                Id = "fr-ca",
                DisplayName = "Français (Québec)",
                Enabled = false,
                Locale = "fr-CA",
                Register = "colloquial-spoken",
                SwapGroup = string.Empty,
                TmdbLanguage = "fr-CA",
                WikipediaSite = "frwiki",
                WikipediaVariant = string.Empty,
                NamingPolicy = "hybrid",
                PostNormalizer = "none",
                Bilingual = false,
                StripSdhCues = true,
                StyleNotes = "Natural Québécois French subtitles with authentic Canadian French vocabulary and conversational register."
            },
            new TargetProfile
            {
                Id = "de-de",
                DisplayName = "Deutsch (Deutschland)",
                Enabled = false,
                Locale = "de-DE",
                Register = "written-subtitle",
                SwapGroup = "de-written",
                TmdbLanguage = "de-DE",
                WikipediaSite = "dewiki",
                WikipediaVariant = string.Empty,
                NamingPolicy = "hybrid",
                PostNormalizer = "none",
                Bilingual = false,
                StripSdhCues = true,
                StyleNotes = "Natural Standard German subtitles preserving du/Sie formality and concise subtitle phrasing."
            },
            new TargetProfile
            {
                Id = "de-at",
                DisplayName = "Deutsch (Österreich)",
                Enabled = false,
                Locale = "de-AT",
                Register = "written-subtitle",
                SwapGroup = "de-written",
                TmdbLanguage = "de-DE",
                WikipediaSite = "dewiki",
                WikipediaVariant = string.Empty,
                NamingPolicy = "hybrid",
                PostNormalizer = "none",
                Bilingual = false,
                StripSdhCues = true,
                StyleNotes = "Natural Austrian German subtitles using Austrian standard vocabulary where idiomatic."
            },
            new TargetProfile
            {
                Id = "ja-jp",
                DisplayName = "日本語",
                Enabled = false,
                Locale = "ja-JP",
                Register = "written-subtitle",
                SwapGroup = string.Empty,
                TmdbLanguage = "ja-JP",
                WikipediaSite = "jawiki",
                WikipediaVariant = string.Empty,
                NamingPolicy = "localize-all",
                PostNormalizer = "none",
                Bilingual = false,
                StripSdhCues = true,
                StyleNotes = "Natural Japanese subtitles matching character speech levels, pronouns, and honorifics."
            },
            new TargetProfile
            {
                Id = "ko-kr",
                DisplayName = "한국어",
                Enabled = false,
                Locale = "ko-KR",
                Register = "written-subtitle",
                SwapGroup = string.Empty,
                TmdbLanguage = "ko-KR",
                WikipediaSite = "kowiki",
                WikipediaVariant = string.Empty,
                NamingPolicy = "localize-all",
                PostNormalizer = "none",
                Bilingual = false,
                StripSdhCues = true,
                StyleNotes = "Natural Korean subtitles matching speaker politeness levels (존댓말/반말) and concise subtitle pacing."
            }
        ];
    }

    internal static string SanitizeKey(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "default";
        }

        var chars = raw.Trim().ToLowerInvariant()
            .Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_')
            .ToArray();
        return new string(chars);
    }
}
