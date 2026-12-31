using Jellyfin.Plugin.SubtitleTranslator.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubtitleTranslator.Services;

/// <summary>
/// Watches Jellyfin library item additions and automatically enqueues opted-in items
/// when <see cref="PluginConfiguration.AutoTranslateOnLibraryAdd"/> is enabled.
/// </summary>
public class LibraryAutoTranslateWatcher : IHostedService
{
    private readonly ILibraryManager _libraryManager;
    private readonly AutoTranslatePolicy _policy;
    private readonly TranslationJobQueueService _jobQueue;
    private readonly ILogger<LibraryAutoTranslateWatcher> _logger;
    private readonly Func<PluginConfiguration> _configProvider;

    public LibraryAutoTranslateWatcher(
        ILibraryManager libraryManager,
        AutoTranslatePolicy policy,
        TranslationJobQueueService jobQueue,
        ILogger<LibraryAutoTranslateWatcher> logger,
        Func<PluginConfiguration>? configProvider = null)
    {
        _libraryManager = libraryManager;
        _policy = policy;
        _jobQueue = jobQueue;
        _logger = logger;
        _configProvider = configProvider ?? (() => Plugin.Instance?.Configuration ?? new PluginConfiguration());
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded += OnItemAdded;
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        _libraryManager.ItemAdded -= OnItemAdded;
        return Task.CompletedTask;
    }

    private void OnItemAdded(object? sender, ItemChangeEventArgs e)
    {
        try
        {
            var config = _configProvider();
            if (!config.Enabled || !config.AutoTranslateOnLibraryAdd || e.Item is null)
            {
                return;
            }

            if (!_policy.IsItemOptedIn(e.Item, config))
            {
                return;
            }

            var pending = _policy.GetPendingProfilesForItem(e.Item, config);
            foreach (var profile in pending)
            {
                _jobQueue.EnqueueItem(e.Item, profile.Id, triggerSource: "library-add", priority: 1);
            }

            if (pending.Count > 0)
            {
                _logger.LogInformation(
                    "Auto-enqueued newly added item '{Item}' for {Count} profile(s).",
                    e.Item.Name,
                    pending.Count);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Library auto-translate handler skipped item {ItemId}", e.Item?.Id);
        }
    }
}
