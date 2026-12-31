using Jellyfin.Plugin.SubtitleTranslator.Configuration;

namespace Jellyfin.Plugin.SubtitleTranslator.Services;

/// <summary>
/// Built-in default values and prompt templates forming Tier 1 of the
/// Built-in Default -> Global Override -> Per-Profile Override cascade.
/// </summary>
public static class TranslationDefaults
{
    public const double Temperature = 0.25;
    public const int SceneWindowSize = 50;
    public const int SceneContextOverlap = 8;
    public const int Pass1SampleLines = 140;
    public const int Pass1GlossaryCap = 60;
    public const int Pass2GlossaryCap = 40;

    public const string Pass1SystemPrompt =
        "You are a senior drama subtitle localization director targeting {Locale} ({Register}, naming policy: {NamingPolicy}). " +
        "Analyze the episode metadata, existing glossary, and sampled script cues to identify the show's tone, era, speaker relationships, " +
        "and recurring proper nouns (characters, places, organizations, in-universe terms) across the entire episode—including secondary characters introduced later. " +
        "Follow ONE consistent regional translation canon for {Locale} (never mix regional variants such as Mainland vs Hong Kong/Taiwan franchise names). " +
        "For each character, group recurring short names, surnames, nicknames, and pet names under that character's `forms` list instead of creating duplicate entries. " +
        "When a recurring family, house, or clan surname is referenced collectively (e.g. 'a Weasley', 'the Malfoys', 'the Dursleys', 'a Longbottom'), also create a shared `term` entry for that surname (covering singular and plural) so collective family references stay tokenized and consistent across episodes. " +
        "{StyleNotes}";

    public const string Pass2SystemPrompt =
        "You are an expert drama subtitle translator translating into {Locale} ({Register}). " +
        "Use the story context, prior translated lines, and upcoming source lines to produce natural, idiomatic dialogue—never literal machine translation. " +
        "Use SDH/CC cues like [sighs], [scoffs], [SARAH] to understand speaker identity and emotion, and keep sung lyrics (♪ ... ♪) translated naturally. " +
        "Follow ONE consistent regional naming convention for {Locale} throughout—never mix different regional spellings for the same character or term. " +
        "When a source cue has two speakers separated by \\n (e.g. '- Line A\\n- Line B'), preserve \\n between the two '- ' speaker lines rather than merging them onto one line. " +
        "{StyleNotes}";
}

/// <summary>
/// Resolved effective settings for a specific (Global, TargetProfile) translation run
/// following the 3-tier cascade: Built-in Default -> Global Override -> Per-Profile Override.
/// </summary>
public sealed record EffectiveTranslationSettings(
    string Pass1BaseUrl,
    string Pass1ApiKey,
    string Pass1Model,
    string Pass2BaseUrl,
    string Pass2ApiKey,
    string Pass2Model,
    double Temperature,
    int TimeoutSeconds,
    int SceneWindowSize,
    int SceneContextOverlap,
    int Pass1SampleLines,
    int Pass1GlossaryCap,
    int Pass2GlossaryCap,
    string Pass1SystemPromptBase,
    string Pass2SystemPromptBase,
    string Pass1ThinkingLevel = "",
    string Pass2ThinkingLevel = "",
    bool EnableLlmDebugLog = false,
    int LlmDebugLogRetentionDays = 3)
{
    /// <summary>
    /// Gets a value indicating whether Pass 1 thinking is explicitly disabled ("off").
    /// </summary>
    public bool DisablePass1Thinking => string.Equals(Pass1ThinkingLevel, "off", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Gets a value indicating whether Pass 2 thinking is explicitly disabled ("off").
    /// </summary>
    public bool DisablePass2Thinking => string.Equals(Pass2ThinkingLevel, "off", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Normalizes a thinking level setting to one of: "" (provider default), "off", "minimal", "low", "medium", "high", or "max".
    /// </summary>
    public static string NormalizeThinkingLevel(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        return raw.Trim().ToLowerInvariant() switch
        {
            "default" or "inherit" or "auto" => string.Empty,
            "off" or "disabled" or "disable" => "off",
            "none" => "none",
            "minimal" => "minimal",
            "low" => "low",
            "medium" => "medium",
            "high" => "high",
            "max" => "max",
            _ => string.Empty
        };
    }

    private static string ResolveThinkingLevel(
        string? profileLevelOverride,
        bool? profileLegacyDisable,
        string? globalLevel,
        bool globalLegacyDisable)
    {
        if (!string.IsNullOrWhiteSpace(profileLevelOverride))
        {
            return NormalizeThinkingLevel(profileLevelOverride);
        }

        if (profileLegacyDisable.HasValue)
        {
            return profileLegacyDisable.Value ? "off" : string.Empty;
        }

        if (!string.IsNullOrWhiteSpace(globalLevel))
        {
            return NormalizeThinkingLevel(globalLevel);
        }

        return globalLegacyDisable ? "off" : string.Empty;
    }
    /// <summary>
    /// Resolves effective settings from Built-in Defaults -> Global Configuration -> Per-Profile Overrides.
    /// </summary>
    public static EffectiveTranslationSettings Resolve(PluginConfiguration global, TargetProfile? profile)
    {
        var pass2BaseUrl = FirstNonEmpty(profile?.LlmBaseUrlOverride, global.LlmBaseUrl);
        var pass2ApiKey = FirstNonEmpty(profile?.LlmApiKeyOverride, global.LlmApiKey);
        var pass2Model = FirstNonEmpty(profile?.LlmModelOverride, global.LlmModel);

        // Pass 1 inherits: Profile Pass1 override -> Profile Pass2 override -> Global Pass1 -> Global Pass2.
        var pass1BaseUrl = FirstNonEmpty(profile?.Pass1BaseUrlOverride, profile?.LlmBaseUrlOverride, global.Pass1BaseUrl, global.LlmBaseUrl);
        var pass1ApiKey = FirstNonEmpty(profile?.Pass1ApiKeyOverride, profile?.LlmApiKeyOverride, global.Pass1ApiKey, global.LlmApiKey);
        var pass1Model = FirstNonEmpty(profile?.Pass1ModelOverride, profile?.LlmModelOverride, global.Pass1Model, global.LlmModel);

        var temp = Math.Clamp(
            profile?.LlmTemperatureOverride ?? global.LlmTemperature,
            0.0,
            1.5);

        var timeout = Math.Clamp(global.LlmTimeoutSeconds, 15, 900);

        var windowSize = Math.Clamp(
            FirstPositive(profile?.SceneWindowSizeOverride, global.SceneWindowSize, TranslationDefaults.SceneWindowSize),
            20,
            80);

        var overlap = Math.Clamp(
            profile?.SceneContextOverlapOverride ?? global.SceneContextOverlap,
            0,
            15);

        var pass1Sample = Math.Clamp(
            FirstPositive(profile?.Pass1SampleLinesOverride, global.Pass1SampleLines, TranslationDefaults.Pass1SampleLines),
            20,
            500);

        var pass1GlossaryCap = Math.Clamp(
            FirstPositive(profile?.Pass1GlossaryCapOverride, global.Pass1GlossaryCap, TranslationDefaults.Pass1GlossaryCap),
            10,
            200);

        var pass2GlossaryCap = Math.Clamp(
            FirstPositive(profile?.Pass2GlossaryCapOverride, global.Pass2GlossaryCap, TranslationDefaults.Pass2GlossaryCap),
            10,
            150);

        var rawPass1Prompt = FirstNonEmpty(profile?.Pass1SystemPromptOverride, global.Pass1SystemPrompt, TranslationDefaults.Pass1SystemPrompt);
        var rawPass2Prompt = FirstNonEmpty(profile?.Pass2SystemPromptOverride, global.Pass2SystemPrompt, TranslationDefaults.Pass2SystemPrompt);
        var pass1ThinkingLevel = ResolveThinkingLevel(
            profile?.Pass1ThinkingLevelOverride,
            profile?.DisablePass1ThinkingOverride,
            global.Pass1ThinkingLevel,
            global.DisablePass1Thinking);
        var pass2ThinkingLevel = ResolveThinkingLevel(
            profile?.Pass2ThinkingLevelOverride,
            profile?.DisablePass2ThinkingOverride,
            global.Pass2ThinkingLevel,
            global.DisablePass2Thinking);
        var debugRetention = Math.Clamp(global.LlmDebugLogRetentionDays, 1, 30);

        return new EffectiveTranslationSettings(
            pass1BaseUrl,
            pass1ApiKey,
            pass1Model,
            pass2BaseUrl,
            pass2ApiKey,
            pass2Model,
            temp,
            timeout,
            windowSize,
            overlap,
            pass1Sample,
            pass1GlossaryCap,
            pass2GlossaryCap,
            ExpandPromptTokens(rawPass1Prompt, profile),
            ExpandPromptTokens(rawPass2Prompt, profile),
            pass1ThinkingLevel,
            pass2ThinkingLevel,
            global.EnableLlmDebugLog,
            debugRetention);
    }

    internal static string ExpandPromptTokens(string template, TargetProfile? profile)
    {
        if (string.IsNullOrWhiteSpace(template) || profile is null)
        {
            return template?.Trim() ?? string.Empty;
        }

        var styleClause = string.IsNullOrWhiteSpace(profile.StyleNotes)
            ? string.Empty
            : "Style notes: " + profile.StyleNotes.Trim();

        var expanded = template
            .Replace("{Locale}", profile.Locale ?? string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("{Register}", profile.Register ?? string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("{NamingPolicy}", profile.NamingPolicy ?? string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("{StyleNotes}", styleClause, StringComparison.OrdinalIgnoreCase)
            .Trim();

        // If a custom prompt omitted {StyleNotes} but the profile defines StyleNotes, append them cleanly.
        if (!string.IsNullOrWhiteSpace(styleClause)
            && !template.Contains("{StyleNotes}", StringComparison.OrdinalIgnoreCase)
            && !expanded.Contains(profile.StyleNotes.Trim(), StringComparison.Ordinal))
        {
            expanded = expanded + "\n" + styleClause;
        }

        return expanded;
    }

    private static string FirstNonEmpty(params string?[] candidates)
    {
        foreach (var c in candidates)
        {
            if (!string.IsNullOrWhiteSpace(c))
            {
                return c.Trim();
            }
        }

        return string.Empty;
    }

    private static int FirstPositive(int? first, int second, int fallback)
    {
        if (first.HasValue && first.Value > 0)
        {
            return first.Value;
        }

        return second > 0 ? second : fallback;
    }
}
