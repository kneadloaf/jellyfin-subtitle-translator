using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.SubtitleTranslator.Configuration;

/// <summary>
/// How the plugin selects a source subtitle track when multiple text tracks exist.
/// </summary>
public enum SourceSelectionMode
{
    /// <summary>
    /// Prefer a text track matching the item's original audio language, falling back to <see cref="PluginConfiguration.PreferredSourceLanguages"/>.
    /// </summary>
    OriginalAudioFirst = 0,

    /// <summary>
    /// Always pick using <see cref="PluginConfiguration.PreferredSourceLanguages"/> regardless of audio language.
    /// </summary>
    FixedPriorityList = 1
}

/// <summary>
/// Persistent XML-serializable configuration for the Context-Aware Subtitle Translator plugin.
/// </summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Gets or sets a value indicating whether virtual track injection and background processing are enabled.
    /// </summary>
    public bool Enabled { get; set; } = true;

    // --- LLM Endpoint Configuration (OpenAI-compatible, tool-free) ---

    /// <summary>
    /// Gets or sets the base URL of the OpenAI-compatible API endpoint (e.g. http://localhost:11434/v1 or https://api.openai.com/v1).
    /// </summary>
    public string LlmBaseUrl { get; set; } = "http://localhost:11434/v1";

    /// <summary>
    /// Gets or sets the optional Bearer API key for the primary LLM endpoint.
    /// </summary>
    public string LlmApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the default model ID used for Pass 2 scene-window translation (and Pass 1 when split Pass 1 is unset).
    /// </summary>
    public string LlmModel { get; set; } = "qwen3:14b";

    /// <summary>
    /// Gets or sets an optional separate base URL for Pass 1 (Story Bible &amp; Glossary extraction). Blank reuses <see cref="LlmBaseUrl"/>.
    /// </summary>
    public string Pass1BaseUrl { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets an optional separate API key for Pass 1. Blank reuses <see cref="LlmApiKey"/>.
    /// </summary>
    public string Pass1ApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets an optional separate model ID for Pass 1. Blank reuses <see cref="LlmModel"/>.
    /// </summary>
    public string Pass1Model { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the sampling temperature for translation requests.
    /// </summary>
    public double LlmTemperature { get; set; } = 0.25;

    /// <summary>
    /// Gets or sets the per-request HTTP timeout in seconds for LLM calls.
    /// </summary>
    public int LlmTimeoutSeconds { get; set; } = 180;

    /// <summary>
    /// Gets or sets the reasoning/thinking level for Pass 1 (Story Bible &amp; Glossary):
    /// blank/"default" (provider default), "off" (thinking.type=disabled), or "minimal"/"low"/"medium"/"high"/"max" (reasoning_effort).
    /// </summary>
    public string Pass1ThinkingLevel { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the reasoning/thinking level for Pass 2 (scene-window translation):
    /// blank/"default" (provider default), "off" (thinking.type=disabled), or "minimal"/"low"/"medium"/"high"/"max" (reasoning_effort).
    /// </summary>
    public string Pass2ThinkingLevel { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a legacy flag indicating whether to disable thinking on Pass 1 when <see cref="Pass1ThinkingLevel"/> is blank.
    /// </summary>
    public bool DisablePass1Thinking { get; set; }

    /// <summary>
    /// Gets or sets a legacy flag indicating whether to disable thinking on Pass 2 when <see cref="Pass2ThinkingLevel"/> is blank.
    /// </summary>
    public bool DisablePass2Thinking { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether to log verbatim LLM prompts, reasoning_content, responses, latency, and tokens
    /// to daily-rotated JSONL files under &lt;CachePath&gt;/subtitle-translator/llm-debug/ for debugging. Off by default.
    /// </summary>
    public bool EnableLlmDebugLog { get; set; }

    /// <summary>
    /// Gets or sets how many days of daily-rotated LLM debug JSONL files to retain before automatic pruning (1-30).
    /// </summary>
    public int LlmDebugLogRetentionDays { get; set; } = 3;

    /// <summary>
    /// Gets or sets the number of cues per Pass 2 scene window (typically 40-60).
    /// </summary>
    public int SceneWindowSize { get; set; } = 50;

    /// <summary>
    /// Gets or sets the number of prior translated cues and upcoming source cues supplied as read-only window context.
    /// </summary>
    public int SceneContextOverlap { get; set; } = 8;

    /// <summary>
    /// Gets or sets the maximum number of sampled script lines sent to Pass 1 (20-500, built-in default 140).
    /// </summary>
    public int Pass1SampleLines { get; set; } = 140;

    /// <summary>
    /// Gets or sets the maximum number of existing glossary entries sent to Pass 1 (10-200, built-in default 60).
    /// </summary>
    public int Pass1GlossaryCap { get; set; } = 60;

    /// <summary>
    /// Gets or sets the maximum number of relevant glossary entries sent per Pass 2 scene window (10-150, built-in default 40).
    /// </summary>
    public int Pass2GlossaryCap { get; set; } = 40;

    /// <summary>
    /// Gets or sets an optional global Pass 1 system prompt override. Blank inherits the built-in default.
    /// Supports {Locale}, {Register}, {NamingPolicy}, and {StyleNotes}.
    /// </summary>
    public string Pass1SystemPrompt { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets an optional global Pass 2 system prompt override. Blank inherits the built-in default.
    /// Supports {Locale}, {Register}, {NamingPolicy}, and {StyleNotes}.
    /// </summary>
    public string Pass2SystemPrompt { get; set; } = string.Empty;

    // --- Metadata Sources (v1: Jellyfin + Wikidata/Wikipedia + TMDb) ---

    /// <summary>
    /// Gets or sets a value indicating whether Wikidata/Wikipedia cast lookup is enabled.
    /// </summary>
    public bool EnableWikipediaLookup { get; set; } = true;

    /// <summary>
    /// Gets or sets an optional TMDb API v3 key (or v4 Bearer token) for localized titles, collections, and credits.
    /// </summary>
    public string TmdbApiKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets fallback language codes for TMDb lookups when the target locale has no localized entry.
    /// </summary>
    public string[] TmdbFallbackLanguages { get; set; } = ["zh-TW", "zh-CN", "en-US"];

    // --- Source Track Selection ---

    /// <summary>
    /// Gets or sets the source track selection strategy.
    /// </summary>
    public SourceSelectionMode SourceSelectionMode { get; set; } = SourceSelectionMode.OriginalAudioFirst;

    /// <summary>
    /// Gets or sets the ordered fallback language priority list when selecting source text tracks.
    /// </summary>
    public string[] PreferredSourceLanguages { get; set; } = ["en", "ja", "ko", "zh"];

    /// <summary>
    /// Gets or sets a value indicating whether SDH / Closed Caption tracks are preferred over clean tracks as translation input.
    /// </summary>
    public bool PreferSdhInput { get; set; } = true;

    // --- Virtual Track Display & Coexistence ---

    /// <summary>
    /// Gets or sets the virtual track display label template. Supports {DisplayName} and {Locale}.
    /// </summary>
    public string VirtualTrackLabelTemplate { get; set; } = "{DisplayName} (LLM)";

    /// <summary>
    /// Gets or sets a value indicating whether translated virtual tracks should set IsDefault = true.
    /// </summary>
    public bool PreferTranslatedTrackAsDefault { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether materialized subtitles should also be cached on disk.
    /// </summary>
    public bool EnableDiskCache { get; set; } = true;

    // --- Auto-Translation & Queue Controls ---

    /// <summary>
    /// Gets or sets a value indicating whether newly added items in opted-in libraries/series/tags enqueue automatically.
    /// </summary>
    public bool AutoTranslateOnLibraryAdd { get; set; }

    /// <summary>
    /// Gets or sets Jellyfin library (collection folder) IDs opted in for automatic/scheduled translation.
    /// </summary>
    public string[] AutoTranslateLibraryIds { get; set; } = [];

    /// <summary>
    /// Gets or sets Jellyfin series IDs opted in for automatic/scheduled translation.
    /// </summary>
    public string[] AutoTranslateSeriesIds { get; set; } = [];

    /// <summary>
    /// Gets or sets Jellyfin item/series tags opted in for automatic/scheduled translation (e.g. "llm-translate").
    /// </summary>
    public string[] AutoTranslateTags { get; set; } = [];

    /// <summary>
    /// Gets or sets a value indicating whether auto/scheduled runs skip items that already have a subtitle in the target language.
    /// </summary>
    public bool SkipIfTargetSubtitleExists { get; set; } = true;

    /// <summary>
    /// Gets or sets the maximum number of episodes enqueued per scheduled task run (0 = unlimited).
    /// </summary>
    public int MaxEpisodesPerScheduledRun { get; set; } = 20;

    /// <summary>
    /// Gets or sets a value indicating whether batch jobs for a TV series may translate episodes in parallel instead of sequentially.
    /// Default false (sequential Ep 1 -> Ep 2 -> ... for cross-episode glossary propagation).
    /// </summary>
    public bool AllowParallelSeriesEpisodes { get; set; }

    /// <summary>
    /// Gets or sets the maximum concurrent translation jobs across different series/movies (or within a series when parallel is enabled).
    /// </summary>
    public int MaxConcurrentJobs { get; set; } = 1;

    // --- Target Profiles ---

    /// <summary>
    /// Gets or sets the configured dialect-agnostic target profiles.
    /// </summary>
    public TargetProfile[] TargetProfiles { get; set; } = TargetProfile.CreateStarterPresets().ToArray();
}
