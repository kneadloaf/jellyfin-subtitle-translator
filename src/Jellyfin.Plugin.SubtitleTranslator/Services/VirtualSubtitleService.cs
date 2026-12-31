using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.SubtitleTranslator.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.Net;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubtitleTranslator.Services;

/// <summary>
/// Result of fulfilling a virtual translated subtitle stream request.
/// </summary>
public sealed record VirtualSubtitleResponse(byte[] Content, string ContentType);

/// <summary>
/// Mapping between a virtual stream index and an enabled TargetProfile.
/// </summary>
public sealed record VirtualProfileTrack(int VirtualIndex, TargetProfile Profile);

/// <summary>
/// Injects ready LLM-translated virtual tracks with contiguous array-aligned indices (so jellyfin-web
/// and Jellyfin iOS clients that look up MediaStreams[DefaultSubtitleStreamIndex] find the track cleanly)
/// while coexisting with jellyfin-opencc and keeping legacy 10000+ index resolution as a fallback.
/// </summary>
public partial class VirtualSubtitleService
{
    private static readonly Regex DeliveryUrlDetailsRegex = CreateDeliveryUrlDetailsRegex();
    private static readonly string[] PreferredExternalTextFormats = ["vtt", "srt", "ass", "js"];

    private readonly PluginDataStore _store;
    private readonly SubtitleMaterializer _materializer;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<VirtualSubtitleService> _logger;
    private readonly Func<PluginConfiguration> _configProvider;
    private readonly SourceTimingResyncService? _resyncService;

    // Tracks the contiguous virtual indices assigned per (itemId, mediaSourceId) and per itemId
    // so incoming PlaybackInfo / GetSubtitle requests resolve unambiguously without colliding with OpenCC.
    private readonly ConcurrentDictionary<(Guid ItemId, string MediaSourceId), IReadOnlyDictionary<int, string>> _assignedByMediaSource = new();
    private readonly ConcurrentDictionary<Guid, IReadOnlyDictionary<int, string>> _assignedByItem = new();

    public VirtualSubtitleService(
        PluginDataStore store,
        SubtitleMaterializer materializer,
        ILibraryManager libraryManager,
        ILogger<VirtualSubtitleService> logger,
        Func<PluginConfiguration>? configProvider = null,
        SourceTimingResyncService? resyncService = null)
    {
        _store = store;
        _materializer = materializer;
        _libraryManager = libraryManager;
        _logger = logger;
        _configProvider = configProvider ?? (() => Plugin.Instance?.Configuration ?? new PluginConfiguration());
        _resyncService = resyncService;
    }

    public PluginConfiguration Configuration => _configProvider();

    /// <summary>
    /// Resolves the target profile ID if <paramref name="subtitleStreamIndex"/> belongs to one of this plugin's
    /// virtual tracks for the given item (checking both contiguous assigned indices and legacy 10000+ fallback).
    /// </summary>
    public string? TryResolveVirtualProfileId(Guid itemId, string? mediaSourceId, int subtitleStreamIndex)
    {
        var config = Configuration;
        if (!config.Enabled || itemId == Guid.Empty || subtitleStreamIndex < 0)
        {
            return null;
        }

        return ResolveProfileByVirtualIndex(itemId, mediaSourceId, subtitleStreamIndex, config)?.Id;
    }

    /// <summary>
    /// Returns true if <paramref name="subtitleStreamIndex"/> belongs to one of this plugin's ready virtual tracks.
    /// </summary>
    public bool IsVirtualIndexForItem(Guid itemId, int subtitleStreamIndex, string? mediaSourceId = null) =>
        TryResolveVirtualProfileId(itemId, mediaSourceId, subtitleStreamIndex) is not null;

    /// <summary>
    /// Computes all ready target profiles for an item, suppressing any profile whose physical .llm.srt sidecar
    /// is already present in Jellyfin's real stream list.
    /// </summary>
    public List<VirtualProfileTrack> GetReadyVirtualTracks(
        Guid itemId,
        IEnumerable<MediaStream>? existingStreams,
        PluginConfiguration config)
    {
        if (!config.Enabled || itemId == Guid.Empty || config.TargetProfiles.Length == 0)
        {
            return [];
        }

        var existingList = existingStreams?.ToList() ?? [];
        var tracks = new List<VirtualProfileTrack>();
        var nextIndex = ComputeNextContiguousIndex(existingList);

        for (var i = 0; i < config.TargetProfiles.Length; i++)
        {
            var profile = config.TargetProfiles[i];
            if (!profile.Enabled)
            {
                continue;
            }

            if (!_store.HasIr(itemId, profile.GetTemplateKey()))
            {
                continue;
            }

            if (HasMatchingExportedSidecar(existingList, profile))
            {
                continue;
            }

            tracks.Add(new VirtualProfileTrack(nextIndex++, profile));
        }

        return tracks;
    }

    /// <summary>
    /// Injects virtual translated subtitle tracks into a <see cref="MediaSourceInfo"/> using contiguous
    /// array-aligned indices so MediaStreams[stream.Index] == stream on jellyfin-web / Jellyfin iOS.
    /// </summary>
    public void InjectIntoMediaSource(
        MediaSourceInfo mediaSource,
        Guid itemId,
        DeviceProfile? deviceProfile = null,
        string? accessToken = null,
        int? requestedVirtualSubtitleIndex = null,
        string? requestedProfileId = null)
    {
        var config = Configuration;
        if (!config.Enabled || mediaSource.MediaStreams is null || itemId == Guid.Empty)
        {
            return;
        }

        var readyProfiles = GetReadyProfiles(itemId, mediaSource.MediaStreams, config);
        if (readyProfiles.Count == 0)
        {
            return;
        }

        var effectiveMediaSourceId = string.IsNullOrWhiteSpace(mediaSource.Id)
            ? itemId.ToString("N", CultureInfo.InvariantCulture)
            : mediaSource.Id;

        var updatedStreams = new List<MediaStream>(mediaSource.MediaStreams);
        var assignedMap = new Dictionary<int, string>();
        var nextIndex = ComputeNextContiguousIndex(updatedStreams);
        int? resolvedRequestedIndex = null;
        int? firstInjectedIndex = null;

        foreach (var profile in readyProfiles)
        {
            var expectedTitle = FormatTrackTitle(profile, config);
            var existingVirtual = updatedStreams.FirstOrDefault(s =>
                s.Type == MediaStreamType.Subtitle
                && s.IsExternal
                && string.Equals(s.Title, expectedTitle, StringComparison.Ordinal));

            int assignedIndex;
            if (existingVirtual is not null)
            {
                assignedIndex = existingVirtual.Index;
            }
            else
            {
                assignedIndex = nextIndex++;
                updatedStreams.Add(CreateVirtualMediaStream(
                    profile,
                    assignedIndex,
                    itemId,
                    effectiveMediaSourceId,
                    mediaSource.MediaStreams,
                    deviceProfile,
                    accessToken,
                    config));
            }

            assignedMap[assignedIndex] = profile.Id;
            firstInjectedIndex ??= assignedIndex;

            if ((!string.IsNullOrWhiteSpace(requestedProfileId)
                    && string.Equals(profile.Id, requestedProfileId, StringComparison.OrdinalIgnoreCase))
                || (requestedVirtualSubtitleIndex.HasValue && assignedIndex == requestedVirtualSubtitleIndex.Value))
            {
                resolvedRequestedIndex = assignedIndex;
            }
        }

        mediaSource.MediaStreams = updatedStreams;
        RecordAssignedIndices(itemId, effectiveMediaSourceId, assignedMap);

        if (resolvedRequestedIndex.HasValue)
        {
            mediaSource.DefaultSubtitleStreamIndex = resolvedRequestedIndex.Value;
        }
        else if (config.PreferTranslatedTrackAsDefault && !requestedVirtualSubtitleIndex.HasValue && string.IsNullOrWhiteSpace(requestedProfileId) && firstInjectedIndex.HasValue)
        {
            mediaSource.DefaultSubtitleStreamIndex = firstInjectedIndex.Value;
        }
    }

    /// <summary>
    /// Injects virtual translated subtitle tracks into a <see cref="BaseItemDto"/> for pre-playback pickers.
    /// </summary>
    public void InjectIntoItemDto(BaseItemDto dto)
    {
        var config = Configuration;
        if (!config.Enabled || dto.Id == Guid.Empty)
        {
            return;
        }

        if (dto.MediaSources is { Length: > 0 })
        {
            foreach (var source in dto.MediaSources)
            {
                InjectIntoMediaSource(source, dto.Id);
            }
        }

        if (dto.MediaStreams is { Length: > 0 })
        {
            var readyProfiles = GetReadyProfiles(dto.Id, dto.MediaStreams, config);
            if (readyProfiles.Count > 0)
            {
                var mediaSourceId = dto.MediaSources is { Length: > 0 } && !string.IsNullOrWhiteSpace(dto.MediaSources[0].Id)
                    ? dto.MediaSources[0].Id
                    : dto.Id.ToString("N", CultureInfo.InvariantCulture);

                var updated = new List<MediaStream>(dto.MediaStreams);
                var assignedMap = new Dictionary<int, string>();
                var nextIndex = ComputeNextContiguousIndex(updated);

                foreach (var profile in readyProfiles)
                {
                    var expectedTitle = FormatTrackTitle(profile, config);
                    var existingVirtual = updated.FirstOrDefault(s =>
                        s.Type == MediaStreamType.Subtitle
                        && s.IsExternal
                        && string.Equals(s.Title, expectedTitle, StringComparison.Ordinal));

                    int assignedIndex;
                    if (existingVirtual is not null)
                    {
                        assignedIndex = existingVirtual.Index;
                    }
                    else
                    {
                        assignedIndex = nextIndex++;
                        updated.Add(CreateVirtualMediaStream(
                            profile,
                            assignedIndex,
                            dto.Id,
                            mediaSourceId,
                            dto.MediaStreams,
                            deviceProfile: null,
                            accessToken: null,
                            config));
                    }

                    assignedMap[assignedIndex] = profile.Id;
                }

                dto.MediaStreams = updated.ToArray();
                RecordAssignedIndices(dto.Id, mediaSourceId, assignedMap);
            }
        }
    }

    /// <summary>
    /// Fulfills a subtitle streaming request if <paramref name="requestedIndex"/> belongs to this plugin.
    /// </summary>
    public VirtualSubtitleResponse? TryGetVirtualSubtitle(
        Guid itemId,
        int requestedIndex,
        string? requestedFormat,
        long startPositionTicks,
        long? endPositionTicks,
        bool copyTimestamps,
        bool addVttTimeMap,
        string? mediaSourceId = null)
    {
        var config = Configuration;
        if (!config.Enabled || itemId == Guid.Empty || requestedIndex < 0)
        {
            return null;
        }

        var profile = ResolveProfileByVirtualIndex(itemId, mediaSourceId, requestedIndex, config);
        if (profile is null)
        {
            return null;
        }

        var ir = _store.LoadIr(itemId, profile.GetTemplateKey());
        if (ir is null)
        {
            return null;
        }

        _resyncService?.EnsureUpToDate(ir, config);

        var fmt = NormalizeFormat(requestedFormat);
        var bytes = _materializer.MaterializeBytes(
            ir,
            profile,
            fmt,
            config.EnableDiskCache,
            startPositionTicks,
            endPositionTicks ?? 0,
            copyTimestamps,
            addVttTimeMap);

        var mimeFormat = string.Equals(fmt, "js", StringComparison.OrdinalIgnoreCase) ? "json" : fmt;
        var contentType = MimeTypes.GetMimeType("file." + mimeFormat);

        _logger.LogDebug(
            "Served virtual translated subtitle Item={ItemId}, VirtualIndex={Index}, Profile={Profile}, Format={Format}",
            itemId,
            requestedIndex,
            profile.Id,
            fmt);

        return new VirtualSubtitleResponse(bytes, contentType);
    }

    internal static string FormatTrackTitle(TargetProfile profile, PluginConfiguration config)
    {
        var template = string.IsNullOrWhiteSpace(config.VirtualTrackLabelTemplate)
            ? "{DisplayName} (LLM)"
            : config.VirtualTrackLabelTemplate.Trim();

        var display = string.IsNullOrWhiteSpace(profile.DisplayName) ? profile.Locale : profile.DisplayName.Trim();
        return template
            .Replace("{DisplayName}", display, StringComparison.OrdinalIgnoreCase)
            .Replace("{Locale}", profile.Locale, StringComparison.OrdinalIgnoreCase);
    }

    private List<TargetProfile> GetReadyProfiles(
        Guid itemId,
        IEnumerable<MediaStream> existingStreams,
        PluginConfiguration config)
    {
        var existingList = existingStreams.ToList();
        var profiles = new List<TargetProfile>();

        foreach (var profile in config.TargetProfiles)
        {
            if (!profile.Enabled)
            {
                continue;
            }

            if (!_store.HasIr(itemId, profile.GetTemplateKey()))
            {
                continue;
            }

            if (HasMatchingExportedSidecar(existingList, profile))
            {
                continue;
            }

            profiles.Add(profile);
        }

        return profiles;
    }

    private static int ComputeNextContiguousIndex(IReadOnlyList<MediaStream> existingStreams)
    {
        if (existingStreams.Count == 0)
        {
            return 0;
        }

        var maxExistingIndex = existingStreams.Max(s => s.Index);
        return Math.Max(existingStreams.Count, maxExistingIndex + 1);
    }

    private void RecordAssignedIndices(Guid itemId, string mediaSourceId, IReadOnlyDictionary<int, string> map)
    {
        if (map.Count == 0)
        {
            return;
        }

        _assignedByMediaSource[(itemId, mediaSourceId)] = map;
        _assignedByItem[itemId] = map;
    }

    private TargetProfile? ResolveProfileByVirtualIndex(
        Guid itemId,
        string? mediaSourceId,
        int virtualIndex,
        PluginConfiguration config)
    {
        // 1. Check exact contiguous index assigned to this (itemId, mediaSourceId).
        if (!string.IsNullOrWhiteSpace(mediaSourceId)
            && _assignedByMediaSource.TryGetValue((itemId, mediaSourceId), out var sourceMap)
            && sourceMap.TryGetValue(virtualIndex, out var sourceProfileId))
        {
            return ResolveEnabledReadyProfileById(itemId, sourceProfileId, config);
        }

        // 2. Check item-level assigned contiguous index map.
        if (_assignedByItem.TryGetValue(itemId, out var itemMap)
            && itemMap.TryGetValue(virtualIndex, out var itemProfileId))
        {
            return ResolveEnabledReadyProfileById(itemId, itemProfileId, config);
        }

        // 3. Backward-compatible fallback for legacy 10000+ virtual stream indices.
        var slot = virtualIndex - SourceTrackSelector.VirtualIndexBase;
        if (slot >= 0 && slot < config.TargetProfiles.Length)
        {
            var profile = config.TargetProfiles[slot];
            if (profile.Enabled && _store.HasIr(itemId, profile.GetTemplateKey()))
            {
                return profile;
            }
        }

        return null;
    }

    private TargetProfile? ResolveEnabledReadyProfileById(Guid itemId, string profileId, PluginConfiguration config)
    {
        var profile = config.TargetProfiles.FirstOrDefault(p =>
            p.Enabled && string.Equals(p.Id, profileId, StringComparison.OrdinalIgnoreCase));

        return profile is not null && _store.HasIr(itemId, profile.GetTemplateKey()) ? profile : null;
    }

    private static bool HasMatchingExportedSidecar(List<MediaStream> existingStreams, TargetProfile profile)
    {
        var sanitizedLocale = PluginDataStore.SanitizeFileName(profile.Locale);
        var expectedSuffix = $".{sanitizedLocale}.llm.srt";

        return existingStreams.Any(s =>
            s.Type == MediaStreamType.Subtitle
            && s.Index < SourceTrackSelector.VirtualIndexBase
            && s.IsExternal
            && !string.IsNullOrWhiteSpace(s.Path)
            && s.Path.EndsWith(expectedSuffix, StringComparison.OrdinalIgnoreCase));
    }

    private static MediaStream CreateVirtualMediaStream(
        TargetProfile profile,
        int virtualIndex,
        Guid itemId,
        string effectiveMediaSourceId,
        IReadOnlyList<MediaStream> existingStreams,
        DeviceProfile? deviceProfile,
        string? accessToken,
        PluginConfiguration config)
    {
        var (deliveryMethod, deliveryFormat, codec, deliveryStartTicks) = ResolveDeliveryFormat(existingStreams, deviceProfile);

        string? deliveryUrl = null;
        if (deliveryMethod == SubtitleDeliveryMethod.External)
        {
            deliveryUrl = string.Format(
                CultureInfo.InvariantCulture,
                "/Videos/{0}/{1}/Subtitles/{2}/{3}/Stream.{4}",
                itemId.ToString("N", CultureInfo.InvariantCulture),
                effectiveMediaSourceId,
                virtualIndex.ToString(CultureInfo.InvariantCulture),
                deliveryStartTicks.ToString(CultureInfo.InvariantCulture),
                deliveryFormat);

            if (!string.IsNullOrEmpty(accessToken))
            {
                deliveryUrl += "?ApiKey=" + Uri.EscapeDataString(accessToken);
            }
        }

        return new MediaStream
        {
            Type = MediaStreamType.Subtitle,
            Index = virtualIndex,
            Codec = codec,
            Language = string.IsNullOrWhiteSpace(profile.Locale) ? "und" : profile.Locale.Trim(),
            Title = FormatTrackTitle(profile, config),
            IsExternal = true,
            SupportsExternalStream = true,
            IsDefault = config.PreferTranslatedTrackAsDefault,
            IsForced = false,
            IsHearingImpaired = !profile.StripSdhCues,
            DeliveryMethod = deliveryMethod,
            DeliveryUrl = deliveryUrl,
            IsExternalUrl = deliveryMethod == SubtitleDeliveryMethod.External ? false : null
        };
    }

    private static (SubtitleDeliveryMethod Method, string DeliveryFormat, string Codec, long DeliveryStartTicks) ResolveDeliveryFormat(
        IReadOnlyList<MediaStream> existingStreams,
        DeviceProfile? deviceProfile)
    {
        // Prefer mirroring a real (non-virtual) Jellyfin external subtitle's DeliveryUrl so both
        // format (vtt/srt/ass/js) and startPositionTicks (0 for DirectPlay/HLS VOD) match Jellyfin's MediaInfoHelper.
        var existingExternal = existingStreams.FirstOrDefault(s =>
                s.Type == MediaStreamType.Subtitle
                && s.DeliveryMethod == SubtitleDeliveryMethod.External
                && !string.IsNullOrWhiteSpace(s.DeliveryUrl)
                && !IsOtherPluginVirtualTrack(s))
            ?? existingStreams.FirstOrDefault(s =>
                s.Type == MediaStreamType.Subtitle
                && s.DeliveryMethod == SubtitleDeliveryMethod.External
                && !string.IsNullOrWhiteSpace(s.DeliveryUrl));

        if (existingExternal is not null)
        {
            var match = DeliveryUrlDetailsRegex.Match(existingExternal.DeliveryUrl!);
            if (match.Success)
            {
                var fmt = match.Groups[2].Value.ToLowerInvariant();
                if (fmt is "srt" or "vtt" or "ass" or "js")
                {
                    var mirroredTicks = !IsOtherPluginVirtualTrack(existingExternal)
                        && long.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedTicks)
                            ? parsedTicks
                            : 0;
                    return (SubtitleDeliveryMethod.External, fmt, MapFormatToCodec(fmt), mirroredTicks);
                }
            }
        }

        // Check DeviceProfile for External delivery before falling back to HLS, because virtual tracks
        // are delivered via SubtitleController URLs rather than master.m3u8 media playlists.
        if (deviceProfile?.SubtitleProfiles is { Length: > 0 } profiles)
        {
            var externalFormats = profiles
                .Where(p => p.Method == SubtitleDeliveryMethod.External && !string.IsNullOrWhiteSpace(p.Format))
                .Select(p => p.Format.Trim().ToLowerInvariant())
                .ToList();

            foreach (var candidate in PreferredExternalTextFormats)
            {
                if (externalFormats.Contains(candidate, StringComparer.OrdinalIgnoreCase))
                {
                    return (SubtitleDeliveryMethod.External, candidate, MapFormatToCodec(candidate), 0);
                }
            }

            if (profiles.Any(p => p.Method == SubtitleDeliveryMethod.Hls))
            {
                return (SubtitleDeliveryMethod.Hls, "vtt", "vtt", 0);
            }
        }

        if (existingStreams.Any(s => s.Type == MediaStreamType.Subtitle && s.DeliveryMethod == SubtitleDeliveryMethod.Hls))
        {
            return (SubtitleDeliveryMethod.Hls, "vtt", "vtt", 0);
        }

        return (SubtitleDeliveryMethod.External, "srt", "subrip", 0);
    }

    private static bool IsOtherPluginVirtualTrack(MediaStream stream) =>
        !string.IsNullOrWhiteSpace(stream.Title)
        && (stream.Title.Contains("OpenCC", StringComparison.OrdinalIgnoreCase)
            || stream.Title.Contains("(LLM)", StringComparison.OrdinalIgnoreCase));

    private static string MapFormatToCodec(string format) => format.ToLowerInvariant() switch
    {
        "vtt" => "vtt",
        "ass" => "ass",
        _ => "subrip"
    };

    private static string NormalizeFormat(string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested))
        {
            return "srt";
        }

        var fmt = requested.Trim().TrimStart('.').ToLowerInvariant();
        return fmt == "subrip" ? "srt" : fmt;
    }

    [GeneratedRegex(@"/Subtitles/\d+/(\d+)/Stream\.([a-zA-Z0-9]+)(?:\?|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreateDeliveryUrlDetailsRegex();
}
