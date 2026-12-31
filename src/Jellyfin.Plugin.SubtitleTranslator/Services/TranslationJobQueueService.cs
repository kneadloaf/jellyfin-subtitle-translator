using System.Collections.Concurrent;
using Jellyfin.Plugin.SubtitleTranslator.Configuration;
using Jellyfin.Plugin.SubtitleTranslator.Models;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubtitleTranslator.Services;

/// <summary>
/// Persistent background translation job queue supporting sequential-by-series execution (default)
/// or optional parallel episodes, live window-by-window progress updates, retry, and cancel.
/// </summary>
public class TranslationJobQueueService : IHostedService, IDisposable
{
    private readonly PluginDataStore _store;
    private readonly TranslationPipelineService _pipeline;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<TranslationJobQueueService> _logger;
    private readonly Func<PluginConfiguration> _configProvider;

    private readonly object _queueLock = new();
    private readonly List<TranslationJob> _jobs = [];
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _runningCts = new(StringComparer.Ordinal);
    private readonly HashSet<Guid> _activeSeries = [];
    private readonly SemaphoreSlim _signal = new(0);

    private CancellationTokenSource? _hostCts;
    private Task? _workerLoop;

    public TranslationJobQueueService(
        PluginDataStore store,
        TranslationPipelineService pipeline,
        ILibraryManager libraryManager,
        ILogger<TranslationJobQueueService> logger,
        Func<PluginConfiguration>? configProvider = null)
    {
        _store = store;
        _pipeline = pipeline;
        _libraryManager = libraryManager;
        _logger = logger;
        _configProvider = configProvider ?? (() => Plugin.Instance?.Configuration ?? new PluginConfiguration());

        LoadInitialJobs();
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _hostCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _workerLoop = Task.Run(() => WorkerLoopAsync(_hostCts.Token), CancellationToken.None);
        _signal.Release();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_hostCts is not null)
        {
            await _hostCts.CancelAsync().ConfigureAwait(false);
        }

        foreach (var cts in _runningCts.Values)
        {
            try
            {
                await cts.CancelAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }

        if (_workerLoop is not null)
        {
            try
            {
                await _workerLoop.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    /// <summary>
    /// Enqueues an item (movie or episode) for a specific target profile. Returns the existing active job if already queued/running.
    /// </summary>
    public TranslationJob EnqueueItem(
        BaseItem item,
        string profileId,
        string triggerSource,
        int priority = 0,
        bool forceRetranslate = false)
    {
        lock (_queueLock)
        {
            var existing = _jobs.FirstOrDefault(j =>
                j.ItemId == item.Id
                && string.Equals(j.ProfileId, profileId, StringComparison.OrdinalIgnoreCase)
                && (j.Status == TranslationJobStatus.Queued || j.Status == TranslationJobStatus.Running));

            if (existing is not null)
            {
                if (priority > existing.Priority)
                {
                    existing.Priority = priority;
                }

                return CloneJob(existing);
            }

            Guid? seriesId = null;
            int? seasonNumber = null;
            int? episodeNumber = null;
            var title = item.Name ?? item.Id.ToString("N");

            if (item is Episode ep)
            {
                seriesId = ep.SeriesId != Guid.Empty ? ep.SeriesId : null;
                seasonNumber = ep.ParentIndexNumber;
                episodeNumber = ep.IndexNumber;
                var showName = string.IsNullOrWhiteSpace(ep.SeriesName) ? string.Empty : $"{ep.SeriesName} - ";
                title = $"{showName}S{seasonNumber ?? 0:00}E{episodeNumber ?? 0:00} - {ep.Name}";
            }

            var job = new TranslationJob
            {
                JobId = Guid.NewGuid().ToString("N"),
                ItemId = item.Id,
                SeriesId = seriesId,
                SeasonNumber = seasonNumber,
                EpisodeNumber = episodeNumber,
                ItemTitle = title,
                ProfileId = profileId,
                TriggerSource = triggerSource,
                Priority = priority,
                Status = TranslationJobStatus.Queued,
                Stage = "Queued",
                ForceRetranslate = forceRetranslate,
                CreatedAtUtc = DateTime.UtcNow
            };

            _jobs.Add(job);
            PersistLocked();
            _signal.Release();
            return CloneJob(job);
        }
    }

    /// <summary>
    /// Enqueues a single item, season, or entire series in deterministic episode order (S01E01 -> S01E02 -> ...).
    /// </summary>
    public List<TranslationJob> EnqueueItemOrContainer(
        Guid targetId,
        IEnumerable<string> profileIds,
        string triggerSource,
        int priority = 0,
        bool forceRetranslate = false)
    {
        var item = _libraryManager.GetItemById(targetId);
        if (item is null)
        {
            return [];
        }

        var itemsToQueue = ResolveTranslatableItems(item);
        var profileList = profileIds.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var enqueued = new List<TranslationJob>();

        foreach (var mediaItem in itemsToQueue)
        {
            foreach (var profileId in profileList)
            {
                enqueued.Add(EnqueueItem(mediaItem, profileId, triggerSource, priority, forceRetranslate));
            }
        }

        return enqueued;
    }

    /// <summary>
    /// Returns a snapshot of all jobs ordered by active first, then most recently created.
    /// </summary>
    public List<TranslationJob> GetJobs()
    {
        lock (_queueLock)
        {
            return _jobs
                .OrderBy(j => j.Status switch
                {
                    TranslationJobStatus.Running => 0,
                    TranslationJobStatus.Queued => 1,
                    TranslationJobStatus.Failed => 2,
                    TranslationJobStatus.CompletedWithWarnings => 3,
                    TranslationJobStatus.Completed => 4,
                    _ => 5
                })
                .ThenByDescending(j => j.Priority)
                .ThenBy(j => j.SeriesId)
                .ThenBy(j => j.SeasonNumber ?? int.MaxValue)
                .ThenBy(j => j.EpisodeNumber ?? int.MaxValue)
                .ThenByDescending(j => j.CreatedAtUtc)
                .Select(CloneJob)
                .ToList();
        }
    }

    public bool RetryJob(string jobId)
    {
        lock (_queueLock)
        {
            var job = _jobs.FirstOrDefault(j => string.Equals(j.JobId, jobId, StringComparison.OrdinalIgnoreCase));
            if (job is null || job.Status == TranslationJobStatus.Running)
            {
                return false;
            }

            job.Status = TranslationJobStatus.Queued;
            job.Stage = "Queued (retry)";
            job.ErrorMessage = null;
            job.CompletedAtUtc = null;
            PersistLocked();
            _signal.Release();
            return true;
        }
    }

    public bool CancelJob(string jobId)
    {
        lock (_queueLock)
        {
            var job = _jobs.FirstOrDefault(j => string.Equals(j.JobId, jobId, StringComparison.OrdinalIgnoreCase));
            if (job is null)
            {
                return false;
            }

            if (job.Status == TranslationJobStatus.Queued)
            {
                job.Status = TranslationJobStatus.Cancelled;
                job.Stage = "Cancelled";
                job.CompletedAtUtc = DateTime.UtcNow;
                PersistLocked();
                return true;
            }

            if (job.Status == TranslationJobStatus.Running && _runningCts.TryGetValue(job.JobId, out var cts))
            {
                cts.Cancel();
                return true;
            }

            return false;
        }
    }

    public int ClearFinishedJobs()
    {
        lock (_queueLock)
        {
            var removed = _jobs.RemoveAll(j =>
                j.Status is TranslationJobStatus.Completed
                or TranslationJobStatus.CompletedWithWarnings
                or TranslationJobStatus.Failed
                or TranslationJobStatus.Cancelled);

            if (removed > 0)
            {
                PersistLocked();
            }

            return removed;
        }
    }

    private async Task WorkerLoopAsync(CancellationToken hostToken)
    {
        var activeTasks = new List<Task>();

        while (!hostToken.IsCancellationRequested)
        {
            try
            {
                await _signal.WaitAsync(TimeSpan.FromSeconds(3), hostToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            activeTasks.RemoveAll(t => t.IsCompleted);

            var config = _configProvider();
            if (!config.Enabled)
            {
                continue;
            }

            var maxConcurrent = Math.Clamp(config.MaxConcurrentJobs, 1, 8);
            while (activeTasks.Count < maxConcurrent)
            {
                var nextJob = TryDequeueNextRunnableJob(config.AllowParallelSeriesEpisodes);
                if (nextJob is null)
                {
                    break;
                }

                var task = Task.Run(() => ExecuteJobAsync(nextJob, hostToken), CancellationToken.None);
                activeTasks.Add(task);
            }
        }

        if (activeTasks.Count > 0)
        {
            try
            {
                await Task.WhenAll(activeTasks).ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }

    private TranslationJob? TryDequeueNextRunnableJob(bool allowParallelSeriesEpisodes)
    {
        lock (_queueLock)
        {
            var ordered = _jobs
                .Where(j => j.Status == TranslationJobStatus.Queued)
                .OrderByDescending(j => j.Priority)
                .ThenBy(j => j.SeasonNumber ?? int.MaxValue)
                .ThenBy(j => j.EpisodeNumber ?? int.MaxValue)
                .ThenBy(j => j.CreatedAtUtc)
                .ToList();

            foreach (var candidate in ordered)
            {
                if (!allowParallelSeriesEpisodes && candidate.SeriesId is Guid sid && _activeSeries.Contains(sid))
                {
                    continue;
                }

                candidate.Status = TranslationJobStatus.Running;
                candidate.Stage = "Starting";
                candidate.StartedAtUtc = DateTime.UtcNow;
                candidate.ErrorMessage = null;
                if (candidate.SeriesId is Guid activeSid)
                {
                    _activeSeries.Add(activeSid);
                }

                PersistLocked();
                return candidate;
            }

            return null;
        }
    }

    private async Task ExecuteJobAsync(TranslationJob job, CancellationToken hostToken)
    {
        using var jobCts = CancellationTokenSource.CreateLinkedTokenSource(hostToken);
        _runningCts[job.JobId] = jobCts;

        try
        {
            var config = _configProvider();
            var profile = config.TargetProfiles.FirstOrDefault(p =>
                string.Equals(p.Id, job.ProfileId, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"Target profile '{job.ProfileId}' no longer exists.");

            var ir = await _pipeline.TranslateItemAsync(
                job.ItemId,
                profile,
                config,
                job.ForceRetranslate,
                (stage, completed, total, usage) =>
                {
                    lock (_queueLock)
                    {
                        job.Stage = stage;
                        job.CompletedWindows = completed;
                        job.TotalWindows = total;
                        if (usage is not null)
                        {
                            job.Usage = usage.Clone();
                        }
                    }
                },
                jobCts.Token).ConfigureAwait(false);

            lock (_queueLock)
            {
                job.Warnings = ir.Warnings.ToList();
                job.Usage = ir.Usage.Clone();
                job.Status = ir.Warnings.Count > 0
                    ? TranslationJobStatus.CompletedWithWarnings
                    : TranslationJobStatus.Completed;
                job.Stage = ir.Warnings.Count > 0
                    ? $"Completed ({ir.Warnings.Count} warning(s))"
                    : "Completed";
                job.CompletedAtUtc = DateTime.UtcNow;
                PersistLocked();
            }
        }
        catch (OperationCanceledException)
        {
            lock (_queueLock)
            {
                job.Status = hostToken.IsCancellationRequested ? TranslationJobStatus.Queued : TranslationJobStatus.Cancelled;
                job.Stage = hostToken.IsCancellationRequested ? "Paused (server shutdown)" : "Cancelled";
                if (!hostToken.IsCancellationRequested)
                {
                    job.CompletedAtUtc = DateTime.UtcNow;
                }

                PersistLocked();
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Translation job {JobId} failed for item {ItemId} ({ProfileId})", job.JobId, job.ItemId, job.ProfileId);
            lock (_queueLock)
            {
                job.Status = TranslationJobStatus.Failed;
                job.Stage = "Failed";
                job.ErrorMessage = ex.Message;
                job.CompletedAtUtc = DateTime.UtcNow;
                PersistLocked();
            }
        }
        finally
        {
            _runningCts.TryRemove(job.JobId, out _);
            lock (_queueLock)
            {
                if (job.SeriesId is Guid sid)
                {
                    _activeSeries.Remove(sid);
                }
            }

            _signal.Release();
        }
    }

    private List<BaseItem> ResolveTranslatableItems(BaseItem item)
    {
        if (item is Series series)
        {
            return _libraryManager.GetItemList(new InternalItemsQuery
            {
                AncestorIds = [series.Id],
                IncludeItemTypes = [Jellyfin.Data.Enums.BaseItemKind.Episode],
                Recursive = true
            })
            .OfType<Episode>()
            .OrderBy(e => e.ParentIndexNumber ?? int.MaxValue)
            .ThenBy(e => e.IndexNumber ?? int.MaxValue)
            .Cast<BaseItem>()
            .ToList();
        }

        if (item is Season season)
        {
            return _libraryManager.GetItemList(new InternalItemsQuery
            {
                ParentId = season.Id,
                IncludeItemTypes = [Jellyfin.Data.Enums.BaseItemKind.Episode],
                Recursive = true
            })
            .OfType<Episode>()
            .OrderBy(e => e.IndexNumber ?? int.MaxValue)
            .Cast<BaseItem>()
            .ToList();
        }

        if (item is Folder folder)
        {
            return _libraryManager.GetItemList(new InternalItemsQuery
            {
                AncestorIds = [folder.Id],
                IncludeItemTypes = [Jellyfin.Data.Enums.BaseItemKind.Movie, Jellyfin.Data.Enums.BaseItemKind.Episode],
                Recursive = true
            })
            .OrderBy(i => i is Episode ep ? ep.SeriesId : i.Id)
            .ThenBy(i => i is Episode ep ? (ep.ParentIndexNumber ?? int.MaxValue) : 0)
            .ThenBy(i => i is Episode ep ? (ep.IndexNumber ?? int.MaxValue) : 0)
            .ToList();
        }

        return [item];
    }

    private void LoadInitialJobs()
    {
        lock (_queueLock)
        {
            var loaded = _store.LoadJobs();
            foreach (var job in loaded)
            {
                // Recover jobs interrupted by a server restart so they resume from their checkpoint.
                if (job.Status == TranslationJobStatus.Running)
                {
                    job.Status = TranslationJobStatus.Queued;
                    job.Stage = "Queued (resuming)";
                }
            }

            // Cap retained history to the latest 300 jobs.
            _jobs.AddRange(loaded.TakeLast(300));
            PersistLocked();
        }
    }

    private void PersistLocked()
    {
        if (_jobs.Count > 300)
        {
            var excess = _jobs.Count - 300;
            var toRemove = _jobs
                .Where(j => j.Status is not (TranslationJobStatus.Queued or TranslationJobStatus.Running))
                .OrderBy(j => j.CreatedAtUtc)
                .Take(excess)
                .ToHashSet();

            _jobs.RemoveAll(j => toRemove.Contains(j));
        }

        _store.SaveJobs(_jobs);
    }

    private static TranslationJob CloneJob(TranslationJob j) => new()
    {
        JobId = j.JobId,
        ItemId = j.ItemId,
        SeriesId = j.SeriesId,
        SeasonNumber = j.SeasonNumber,
        EpisodeNumber = j.EpisodeNumber,
        ItemTitle = j.ItemTitle,
        ProfileId = j.ProfileId,
        TriggerSource = j.TriggerSource,
        Priority = j.Priority,
        Status = j.Status,
        Stage = j.Stage,
        CompletedWindows = j.CompletedWindows,
        TotalWindows = j.TotalWindows,
        Warnings = j.Warnings.ToList(),
        ErrorMessage = j.ErrorMessage,
        CreatedAtUtc = j.CreatedAtUtc,
        StartedAtUtc = j.StartedAtUtc,
        CompletedAtUtc = j.CompletedAtUtc,
        ForceRetranslate = j.ForceRetranslate,
        Usage = j.Usage.Clone()
    };

    public void Dispose()
    {
        _hostCts?.Dispose();
        _signal.Dispose();
    }
}
