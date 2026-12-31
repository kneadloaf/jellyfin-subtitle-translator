using System.Globalization;
using Jellyfin.Plugin.SubtitleTranslator.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.SubtitleTranslator.Services;

/// <summary>
/// Shared opt-in evaluation rules for Scheduled Task and Library Auto-Translate Watcher
/// (explicit opt-in by library, series, or Jellyfin tag + skip-if-target-exists guardrail).
/// </summary>
public class AutoTranslatePolicy
{
    private readonly ILibraryManager _libraryManager;
    private readonly IMediaSourceManager _mediaSourceManager;
    private readonly PluginDataStore _store;

    public AutoTranslatePolicy(
        ILibraryManager libraryManager,
        IMediaSourceManager mediaSourceManager,
        PluginDataStore store)
    {
        _libraryManager = libraryManager;
        _mediaSourceManager = mediaSourceManager;
        _store = store;
    }

    /// <summary>
    /// Returns true if the movie or episode is opted in via library ID, series ID, or Jellyfin tag.
    /// </summary>
    public bool IsItemOptedIn(BaseItem item, PluginConfiguration config)
    {
        if (item is not Movie and not Episode)
        {
            return false;
        }

        var hasAnyOptIn = config.AutoTranslateLibraryIds.Length > 0
            || config.AutoTranslateSeriesIds.Length > 0
            || config.AutoTranslateTags.Length > 0;

        if (!hasAnyOptIn)
        {
            return false;
        }

        // 1. Check opted-in Series IDs.
        if (item is Episode ep && ep.SeriesId != Guid.Empty && config.AutoTranslateSeriesIds.Length > 0)
        {
            var sidStr = ep.SeriesId.ToString("N", CultureInfo.InvariantCulture);
            var sidDash = ep.SeriesId.ToString("D", CultureInfo.InvariantCulture);
            if (config.AutoTranslateSeriesIds.Any(id =>
                string.Equals(id, sidStr, StringComparison.OrdinalIgnoreCase)
                || string.Equals(id, sidDash, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        // 2. Check opted-in Jellyfin tags on the item or its parent series.
        if (config.AutoTranslateTags.Length > 0)
        {
            var tagSet = config.AutoTranslateTags
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => t.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (item.Tags is { Length: > 0 } && item.Tags.Any(t => tagSet.Contains(t)))
            {
                return true;
            }

            if (item is Episode episode && episode.Series?.Tags is { Length: > 0 } seriesTags && seriesTags.Any(t => tagSet.Contains(t)))
            {
                return true;
            }
        }

        // 3. Check opted-in Library (CollectionFolder) IDs.
        if (config.AutoTranslateLibraryIds.Length > 0)
        {
            var topParent = _libraryManager.GetCollectionFolders(item);
            foreach (var folder in topParent)
            {
                var fidStr = folder.Id.ToString("N", CultureInfo.InvariantCulture);
                var fidDash = folder.Id.ToString("D", CultureInfo.InvariantCulture);
                if (config.AutoTranslateLibraryIds.Any(id =>
                    string.Equals(id, fidStr, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(id, fidDash, StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Returns the list of enabled target profiles that still need translation for <paramref name="item"/>.
    /// </summary>
    public List<TargetProfile> GetPendingProfilesForItem(BaseItem item, PluginConfiguration config)
    {
        var enabledProfiles = config.TargetProfiles.Where(p => p.Enabled).ToList();
        if (enabledProfiles.Count == 0)
        {
            return [];
        }

        var sources = _mediaSourceManager.GetStaticMediaSources(item, false);
        var primary = sources.FirstOrDefault();
        if (primary is null)
        {
            return [];
        }

        if (SourceTrackSelector.SelectBestSourceTrack(primary.MediaStreams, config) is null)
        {
            return [];
        }

        var pending = new List<TargetProfile>();
        var coveredTemplates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var profile in enabledProfiles)
        {
            var templateKey = profile.GetTemplateKey();
            if (_store.HasIr(item.Id, templateKey) || coveredTemplates.Contains(templateKey))
            {
                continue;
            }

            if (config.SkipIfTargetSubtitleExists
                && SourceTrackSelector.HasExistingTargetSubtitle(primary.MediaStreams, profile))
            {
                continue;
            }

            pending.Add(profile);
            coveredTemplates.Add(templateKey);
        }

        return pending;
    }
}
