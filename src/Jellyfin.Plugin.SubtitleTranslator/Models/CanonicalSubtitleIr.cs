namespace Jellyfin.Plugin.SubtitleTranslator.Models;

/// <summary>
/// One cue inside a canonical tokenized subtitle template (*.ir.json).
/// Stores both source text (for zero-cost bilingual output) and tokenized target text with placeholders.
/// </summary>
public sealed class CanonicalSubtitleCue
{
    public int Index { get; set; }
    public long StartMs { get; set; }
    public long EndMs { get; set; }
    public string SourceText { get; set; } = string.Empty;
    public string TokenizedText { get; set; } = string.Empty;
    public bool HasItalics { get; set; }
    public bool TopAligned { get; set; }
    public bool IsSdhOnly { get; set; }
    public string? VttSettings { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether this cue came from a plain-text fallback chunk (missing placeholders).
    /// </summary>
    public bool HasFallbackWarning { get; set; }
}

/// <summary>
/// Canonical tokenized translation intermediate representation (*.ir.json) stored per (itemId, templateKey).
/// </summary>
public sealed class CanonicalSubtitleIr
{
    public int SchemaVersion { get; set; } = 1;
    public Guid ItemId { get; set; }
    public string MediaSourceId { get; set; } = string.Empty;
    public string TemplateKey { get; set; } = string.Empty;
    public string AnchorProfileId { get; set; } = string.Empty;
    public string AnchorLocale { get; set; } = string.Empty;
    public string SeriesKey { get; set; } = string.Empty;
    public int SourceStreamIndex { get; set; }
    public string SourceLanguage { get; set; } = string.Empty;
    public bool SourceWasSdh { get; set; }
    public string SourcePath { get; set; } = string.Empty;
    public string SourceFormat { get; set; } = string.Empty;
    public long SourceLastWriteTicks { get; set; }
    public long SourceFileLength { get; set; }
    public string EpisodeBrief { get; set; } = string.Empty;
    public string ContentHash { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public List<string> Warnings { get; set; } = [];
    public LlmTokenUsage Usage { get; set; } = new();
    public string Pass1ModelUsed { get; set; } = string.Empty;
    public string Pass2ModelUsed { get; set; } = string.Empty;
    public List<CanonicalSubtitleCue> Cues { get; set; } = [];
}

/// <summary>
/// Per-window Pass 2 checkpoint stored while an episode is actively translating so failures resume seamlessly.
/// </summary>
public sealed class TranslationCheckpoint
{
    public Guid ItemId { get; set; }
    public string TemplateKey { get; set; } = string.Empty;
    public string SeriesKey { get; set; } = string.Empty;
    public string AnchorProfileId { get; set; } = string.Empty;
    public string SourceFingerprint { get; set; } = string.Empty;
    public string EpisodeBrief { get; set; } = string.Empty;
    public int TotalWindows { get; set; }
    public int CompletedWindows { get; set; }
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public List<string> Warnings { get; set; } = [];
    public Dictionary<int, string> TranslatedCueTexts { get; set; } = [];
    public HashSet<int> FallbackCueIndices { get; set; } = [];
}
