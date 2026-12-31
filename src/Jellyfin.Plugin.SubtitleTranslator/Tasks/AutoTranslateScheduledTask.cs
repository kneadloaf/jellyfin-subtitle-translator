using Jellyfin.Data.Enums;
using Jellyfin.Plugin.SubtitleTranslator.Configuration;
using Jellyfin.Plugin.SubtitleTranslator.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubtitleTranslator.Tasks;

/// <summary>
/// Jellyfin Scheduled Task that scans opted-in libraries, series, and tags to enqueue missing
/// LLM subtitle translations while honoring skip-if-exists and max-episodes-per-run guardrails.
/// </summary>
public class AutoTranslateScheduledTask : IScheduledTask
{
    private readonly ILibraryManager _libraryManager;
    private readonly AutoTranslatePolicy _policy;
    private readonly TranslationJobQueueService _jobQueue;
    private readonly ILogger<AutoTranslateScheduledTask> _logger;
    private readonly Func<PluginConfiguration> _configProvider;

    public AutoTranslateScheduledTask(
        ILibraryManager libraryManager,
        AutoTranslatePolicy policy,
        TranslationJobQueueService jobQueue,
        ILogger<AutoTranslateScheduledTask> logger,
        Func<PluginConfiguration>? configProvider = null)
    {
        _libraryManager = libraryManager;
        _policy = policy;
        _jobQueue = jobQueue;
        _logger = logger;
        _configProvider = configProvider ?? (() => Plugin.Instance?.Configuration ?? new PluginConfiguration());
    }

    /// <inheritdoc />
    public string Name => "Translate Opted-In Subtitles (LLM)";

    /// <inheritdoc />
    public string Key => "SubtitleTranslatorAutoTranslateTask";

    /// <inheritdoc />
    public string Description =>
        "Scans opted-in libraries, series, and tagged items and queues context-aware LLM subtitle translations.";

    /// <inheritdoc />
    public string Category => "Subtitles";

    /// <inheritdoc />
    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers()
    {
        return
        [
            new TaskTriggerInfo
            {
                Type = TaskTriggerInfoType.DailyTrigger,
                TimeOfDayTicks = TimeSpan.FromHours(3).Ticks
            }
        ];
    }

    /// <inheritdoc />
    public Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var config = _configProvider();
        if (!config.Enabled)
        {
            progress.Report(100);
            return Task.CompletedTask;
        }

        var items = _libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Movie, BaseItemKind.Episode],
            Recursive = true
        })
        .OrderBy(i => i is Episode ep ? ep.SeriesId : i.Id)
        .ThenBy(i => i is Episode ep ? (ep.ParentIndexNumber ?? int.MaxValue) : 0)
        .ThenBy(i => i is Episode ep ? (ep.IndexNumber ?? int.MaxValue) : 0)
        .ToList();

        var cap = config.MaxEpisodesPerScheduledRun;
        var enqueuedItems = 0;

        for (var i = 0; i < items.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (cap > 0 && enqueuedItems >= cap)
            {
                break;
            }

            var item = items[i];
            if (_policy.IsItemOptedIn(item, config))
            {
                var pendingProfiles = _policy.GetPendingProfilesForItem(item, config);
                if (pendingProfiles.Count > 0)
                {
                    foreach (var profile in pendingProfiles)
                    {
                        _jobQueue.EnqueueItem(item, profile.Id, triggerSource: "scheduled-task", priority: 0);
                    }

                    enqueuedItems++;
                }
            }

            if (items.Count > 0)
            {
                progress.Report((double)(i + 1) / items.Count * 100.0);
            }
        }

        _logger.LogInformation("Scheduled subtitle translation task queued {Count} opted-in item(s).", enqueuedItems);
        progress.Report(100);
        return Task.CompletedTask;
    }
}
