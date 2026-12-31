namespace Jellyfin.Plugin.SubtitleTranslator.Models;

/// <summary>
/// Lifecycle status of a background translation job.
/// </summary>
public enum TranslationJobStatus
{
    Queued = 0,
    Running = 1,
    Completed = 2,
    CompletedWithWarnings = 3,
    Failed = 4,
    Cancelled = 5
}

/// <summary>
/// Persistent job record for the background translation queue.
/// </summary>
public sealed class TranslationJob
{
    public string JobId { get; set; } = Guid.NewGuid().ToString("N");
    public Guid ItemId { get; set; }
    public Guid? SeriesId { get; set; }
    public int? SeasonNumber { get; set; }
    public int? EpisodeNumber { get; set; }
    public string ItemTitle { get; set; } = string.Empty;
    public string ProfileId { get; set; } = string.Empty;
    public string TriggerSource { get; set; } = "dashboard";
    public int Priority { get; set; }
    public TranslationJobStatus Status { get; set; } = TranslationJobStatus.Queued;
    public string Stage { get; set; } = "Queued";
    public int CompletedWindows { get; set; }
    public int TotalWindows { get; set; }
    public List<string> Warnings { get; set; } = [];
    public string? ErrorMessage { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? StartedAtUtc { get; set; }
    public DateTime? CompletedAtUtc { get; set; }
    public bool ForceRetranslate { get; set; }
    public LlmTokenUsage Usage { get; set; } = new();
}
