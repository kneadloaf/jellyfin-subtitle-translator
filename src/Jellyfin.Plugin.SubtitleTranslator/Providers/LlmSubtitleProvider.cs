using System.Globalization;
using Jellyfin.Plugin.SubtitleTranslator.Configuration;
using Jellyfin.Plugin.SubtitleTranslator.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Controller.Subtitles;
using MediaBrowser.Model.Providers;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubtitleTranslator.Providers;

/// <summary>
/// Jellyfin ISubtitleProvider integrating Context-Aware Subtitle Translator into Jellyfin's built-in
/// Subtitle Search menu using fast-hit + background-queue behavior (never times out on LLM calls).
/// </summary>
public class LlmSubtitleProvider : ISubtitleProvider
{
    private readonly ILibraryManager _libraryManager;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly PluginDataStore _store;
    private readonly SubtitleMaterializer _materializer;
    private readonly TranslationJobQueueService _jobQueue;
    private readonly ILogger<LlmSubtitleProvider> _logger;
    private readonly Func<PluginConfiguration> _configProvider;

    public LlmSubtitleProvider(
        ILibraryManager libraryManager,
        IMediaSourceManager mediaSourceManager,
        PluginDataStore store,
        SubtitleMaterializer materializer,
        TranslationJobQueueService jobQueue,
        ILogger<LlmSubtitleProvider> logger,
        Func<PluginConfiguration>? configProvider = null)
    {
        _libraryManager = libraryManager;
        _mediaSourceManager = mediaSourceManager;
        _store = store;
        _materializer = materializer;
        _jobQueue = jobQueue;
        _logger = logger;
        _configProvider = configProvider ?? (() => Plugin.Instance?.Configuration ?? new PluginConfiguration());
    }

    /// <inheritdoc />
    public string Name => "Context-Aware LLM Subtitle Translator";

    /// <inheritdoc />
    public IEnumerable<VideoContentType> SupportedMediaTypes =>
    [
        VideoContentType.Episode,
        VideoContentType.Movie
    ];

    /// <inheritdoc />
    public Task<IEnumerable<RemoteSubtitleInfo>> Search(SubtitleSearchRequest request, CancellationToken cancellationToken)
    {
        var config = _configProvider();
        if (!config.Enabled || string.IsNullOrWhiteSpace(request.MediaPath))
        {
            return Task.FromResult<IEnumerable<RemoteSubtitleInfo>>([]);
        }

        var item = _libraryManager.FindByPath(request.MediaPath, isFolder: false);
        if (item is null)
        {
            return Task.FromResult<IEnumerable<RemoteSubtitleInfo>>([]);
        }

        var sources = _mediaSourceManager.GetStaticMediaSources(item, false);
        var hasTextSource = sources.Any(s => SourceTrackSelector.SelectBestSourceTrack(s.MediaStreams, config) is not null);
        if (!hasTextSource)
        {
            return Task.FromResult<IEnumerable<RemoteSubtitleInfo>>([]);
        }

        var requestedBase = SourceTrackSelector.NormalizeLanguageBase(request.Language);
        var results = new List<RemoteSubtitleInfo>();

        foreach (var profile in config.TargetProfiles.Where(p => p.Enabled))
        {
            var profileBase = SourceTrackSelector.NormalizeLanguageBase(profile.Locale);
            var matchesLanguage = string.IsNullOrWhiteSpace(requestedBase)
                || string.Equals(requestedBase, profileBase, StringComparison.OrdinalIgnoreCase)
                || (requestedBase == "zh" && profileBase == "yue")
                || (requestedBase == "yue" && profileBase == "zh");

            if (!matchesLanguage)
            {
                continue;
            }

            var isReady = _store.HasIr(item.Id, profile.GetTemplateKey());
            var statusTag = isReady
                ? "Ready — Instant Download"
                : "Queue Background Translation (Virtual Track)";

            results.Add(new RemoteSubtitleInfo
            {
                Id = EncodeId(item.Id, profile.Id),
                Name = $"{profile.DisplayName} ({profile.Locale}) — {statusTag}",
                ProviderName = Name,
                Format = "srt",
                ThreeLetterISOLanguageName = request.Language,
                Comment = isReady
                    ? "Canonical template already translated. Click download to materialize immediately."
                    : "Queues a context-aware background translation job. The virtual track appears automatically once finished.",
                IsHashMatch = isReady
            });
        }

        return Task.FromResult<IEnumerable<RemoteSubtitleInfo>>(results);
    }

    /// <inheritdoc />
    public Task<SubtitleResponse> GetSubtitles(string id, CancellationToken cancellationToken)
    {
        var (itemId, profileId) = DecodeId(id);
        var config = _configProvider();
        var profile = config.TargetProfiles.FirstOrDefault(p =>
            string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Target profile '{profileId}' was not found.");

        var ir = _store.LoadIr(itemId, profile.GetTemplateKey());
        if (ir is not null)
        {
            // Fast-hit: materialize immediately to SRT.
            var bytes = _materializer.MaterializeBytes(ir, profile, "srt", config.EnableDiskCache);
            return Task.FromResult(new SubtitleResponse
            {
                Format = "srt",
                Language = profile.Locale,
                Stream = new MemoryStream(bytes),
                IsForced = false
            });
        }

        // Not translated yet: enqueue high-priority background job without blocking the HTTP request.
        var item = _libraryManager.GetItemById(itemId)
            ?? throw new InvalidOperationException($"Item {itemId} was not found.");

        var job = _jobQueue.EnqueueItem(item, profile.Id, triggerSource: "subtitle-search", priority: 10);
        _logger.LogInformation(
            "Queued background translation job {JobId} via Subtitle Search for '{Item}' ({Profile}).",
            job.JobId,
            item.Name,
            profile.DisplayName);

        throw new InvalidOperationException(
            $"Translation queued in background (Job {job.JobId[..8]}). The virtual subtitle track '{profile.DisplayName}' will appear in your player once complete.");
    }

    internal static string EncodeId(Guid itemId, string profileId) =>
        $"{itemId.ToString("N", CultureInfo.InvariantCulture)}|{profileId}";

    internal static (Guid ItemId, string ProfileId) DecodeId(string id)
    {
        var parts = (id ?? string.Empty).Split('|', 2);
        if (parts.Length != 2 || !Guid.TryParse(parts[0], out var itemId))
        {
            throw new ArgumentException("Invalid subtitle translation identifier.", nameof(id));
        }

        return (itemId, parts[1]);
    }
}
