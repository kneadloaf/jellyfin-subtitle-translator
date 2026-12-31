namespace Jellyfin.Plugin.SubtitleTranslator.Models;

/// <summary>
/// Normalized subtitle cue preserving timing, dialogue text, and essential display formatting.
/// </summary>
public sealed class SubtitleCue
{
    /// <summary>
    /// Gets or sets the 1-based sequential cue index.
    /// </summary>
    public int Index { get; set; }

    /// <summary>
    /// Gets or sets the cue start time in milliseconds.
    /// </summary>
    public long StartMs { get; set; }

    /// <summary>
    /// Gets or sets the cue end time in milliseconds.
    /// </summary>
    public long EndMs { get; set; }

    /// <summary>
    /// Gets or sets the normalized dialogue text (with internal newlines preserved as '\n').
    /// </summary>
    public string Text { get; set; } = string.Empty;

    /// <summary>
    /// Gets or sets a value indicating whether the cue is italicized (e.g. inner monologue, off-screen voice).
    /// </summary>
    public bool HasItalics { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the cue should be aligned at the top of the screen ({\an8} / WebVTT line:10%).
    /// </summary>
    public bool TopAligned { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether the cue consists exclusively of non-spoken SDH annotations (e.g. "[door slams]").
    /// </summary>
    public bool IsSdhOnly { get; set; }

    /// <summary>
    /// Gets or sets an optional WebVTT cue settings suffix when present on non-top cues.
    /// </summary>
    public string? VttSettings { get; set; }
}
