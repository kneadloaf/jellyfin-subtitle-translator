namespace Jellyfin.Plugin.SubtitleTranslator.Models;

/// <summary>
/// Provenance priority for glossary values: User > Wiki/Tmdb > Llm.
/// </summary>
public static class GlossaryProvenance
{
    public const string User = "user";
    public const string Wiki = "wiki";
    public const string Tmdb = "tmdb";
    public const string Llm = "llm";

    public static int Rank(string? provenance)
    {
        return (provenance ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            User => 100,
            Wiki => 60,
            Tmdb => 50,
            Llm => 20,
            _ => 0
        };
    }
}

/// <summary>
/// A named alias, short name, nickname, or honorific form belonging to a <see cref="GlossaryEntry"/>
/// (e.g. key "harry" -> "Harry" -> zh-HK "哈利", referenced as {{char:harry_potter.harry}}).
/// </summary>
public sealed class GlossaryForm
{
    /// <summary>
    /// Gets or sets the stable form slug used in placeholders (e.g. "harry", "potter", "duddykins").
    /// </summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the source-language alias/short form as spoken in dialogue.
    /// </summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets localized renderings keyed by target BCP-47 locale.
    /// </summary>
    public Dictionary<string, string> Values { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets provenance per target locale ("user", "wiki", "tmdb", "llm").
    /// </summary>
    public Dictionary<string, string> Provenance { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// A single entity in a series or movie-collection delta glossary (character, place, org, or in-universe term).
/// </summary>
public sealed class GlossaryEntry
{
    /// <summary>
    /// Gets or sets the stable slug used inside placeholders (e.g. "sarah_chen" -> {{char:sarah_chen}}).
    /// </summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the entity category: char, place, org, or term.
    /// </summary>
    public string Category { get; set; } = "char";

    /// <summary>
    /// Gets or sets the source-language canonical name.
    /// </summary>
    public string SourceName { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets optional plain aliases observed in dialogue.
    /// </summary>
    public List<string> Aliases { get; set; } = [];

    /// <summary>
    /// Gets or sets named alias/nickname/short-name forms with localized renderings (e.g. {{char:harry_potter.harry}}).
    /// </summary>
    public List<GlossaryForm> Forms { get; set; } = [];

    /// <summary>
    /// Gets or sets localized renderings keyed by target BCP-47 locale (e.g. "zh-HK", "zh-TW", "en-US").
    /// </summary>
    public Dictionary<string, string> Values { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets provenance per target locale ("user", "wiki", "tmdb", "llm").
    /// </summary>
    public Dictionary<string, string> Provenance { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Gets or sets brief register/relationship notes (e.g. "Detective, addressed formally by juniors").
    /// </summary>
    public string Notes { get; set; } = string.Empty;

    /// <summary>
    /// Gets the canonical placeholder token for this entry (e.g. {{char:sarah_chen}}).
    /// </summary>
    public string PlaceholderToken => $"{{{{{Category}:{Id}}}}}";

    /// <summary>
    /// Builds the placeholder token for a named alias form (e.g. {{char:harry_potter.harry}}).
    /// </summary>
    public string GetFormToken(string formKey) => $"{{{{{Category}:{Id}.{formKey}}}}}";
}

/// <summary>
/// Per-series (or movie collection) delta glossary stored under plugin data.
/// Never duplicates Jellyfin's core metadata; stores only localized entity mappings and style notes.
/// </summary>
public sealed class SeriesGlossary
{
    /// <summary>
    /// Gets or sets the deterministic glossary key (e.g. imdb_tt1234567, tmdb_col_42, jf_series_...).
    /// </summary>
    public string SeriesKey { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the display title cached for human readability in the Dashboard UI.
    /// </summary>
    public string DisplayTitle { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the monotonic revision counter incremented on every edit for cache invalidation.
    /// </summary>
    public long Version { get; set; } = 1;

    /// <summary>
    /// Gets or sets the UTC timestamp of the last update.
    /// </summary>
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Gets or sets accumulated series-level tone/register brief from Pass 1 runs.
    /// </summary>
    public string ToneNotes { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets the glossary entity entries.
    /// </summary>
    public List<GlossaryEntry> Entries { get; set; } = [];
}

/// <summary>
/// A global non-proper-noun regional term override (e.g. "strawberry" or "草莓" -> zh-HK: "士多啤梨", zh-TW: "草莓").
/// </summary>
public sealed class RegionalTermEntry
{
    public string Id { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets match patterns (exact substrings) that trigger replacement for target locales.
    /// </summary>
    public List<string> Matches { get; set; } = [];

    /// <summary>
    /// Gets or sets locale-specific replacements keyed by BCP-47 locale.
    /// </summary>
    public Dictionary<string, string> Replacements { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public string Notes { get; set; } = string.Empty;
}

/// <summary>
/// Container for the global user-editable Regional Term Table.
/// </summary>
public sealed class RegionalTermTable
{
    public long Version { get; set; } = 1;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public List<RegionalTermEntry> Terms { get; set; } = [];
}

/// <summary>
/// Per-series or per-item overrides stored under plugin data.
/// </summary>
public sealed class SeriesOverrideEntry
{
    public string ItemOrSeriesId { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets an optional forced source language code (e.g. "en", "ja").
    /// </summary>
    public string? ForcedSourceLanguage { get; set; }

    /// <summary>
    /// Gets or sets an optional forced source subtitle stream index.
    /// </summary>
    public int? ForcedSourceStreamIndex { get; set; }

    /// <summary>
    /// Gets or sets an optional linked glossary key (for linking movie sequels or franchise glossaries manually).
    /// </summary>
    public string? LinkedSeriesKey { get; set; }
}
