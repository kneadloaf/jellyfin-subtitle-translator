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
/// Deterministic mapping between a reserved virtual stream index (10000+) and an enabled TargetProfile.
/// </summary>
public sealed record VirtualProfileTrack(int VirtualIndex, TargetProfile Profile);

/// <summary>
/// Injects ready LLM-translated virtual tracks (using reserved indices 10000+ to coexist cleanly
/// with jellyfin-opencc) and materializes them dynamically from canonical IR on demand.
/// </summary>
public partial class VirtualSubtitleService
{
    private static readonly Regex DeliveryUrlFormatRegex = CreateDeliveryUrlFormatRegex();
    private static readonly string[] PreferredExternalTextFormats = ["srt", "vtt", "ass", "js"];

    private readonly PluginDataStore _store;
    private readonly SubtitleMaterializer _materializer;
    private readonly ILibraryManager _libraryManager;
    private readonly ILogger<VirtualSubtitleService> _logger;
    private readonly Func<PluginConfiguration> _configProvider;

    public VirtualSubtitleService(
        PluginDataStore store,
        SubtitleMaterializer materializer,
        ILibraryManager libraryManager,
        ILogger<VirtualSubtitleService> logger,
        Func<PluginConfiguration>? configProvider = null)
    {
        _store = store;
        _materializer = materializer;
        _libraryManager = libraryManager;
        _logger = logger;
        _configProvider = configProvider ?? (() => Plugin.Instance?.Configuration ?? new PluginConfiguration());
    }

    public PluginConfiguration Configuration => _configProvider();

    /// <summary>
    /// Returns true if <paramref name="subtitleStreamIndex"/> belongs to one of this plugin's ready virtual tracks.
    /// </summary>
    public bool IsVirtualIndexForItem(Guid itemId, int subtitleStreamIndex)
    {
        var config = Configuration;
        if (!config.Enabled || subtitleStreamIndex < SourceTrackSelector.VirtualIndexBase)
        {
            return false;
        }

        return ResolveProfileByVirtualIndex(itemId, subtitleStreamIndex, config) is not null;
    }

    /// <summary>
    /// Computes all ready virtual tracks for an item, suppressing any profile whose physical .llm.srt sidecar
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

            tracks.Add(new VirtualProfileTrack(SourceTrackSelector.VirtualIndexBase + i, profile));
        }

        return tracks;
    }

    /// <summary>
    /// Injects virtual translated subtitle tracks into a <see cref="MediaSourceInfo"/>.
    /// </summary>
    public void InjectIntoMediaSource(
        MediaSourceInfo mediaSource,
        Guid itemId,
        DeviceProfile? deviceProfile = null,
        string? accessToken = null,
        int? requestedVirtualSubtitleIndex = null,
        long startPositionTicks = 0)
    {
        var config = Configuration;
        if (!config.Enabled || mediaSource.MediaStreams is null || itemId == Guid.Empty)
        {
            return;
        }

        var readyTracks = GetReadyVirtualTracks(itemId, mediaSource.MediaStreams, config);
        if (readyTracks.Count == 0)
        {
            return;
        }

        var existingIndices = mediaSource.MediaStreams.Select(s => s.Index).ToHashSet();
        var updatedStreams = new List<MediaStream>(mediaSource.MediaStreams);
        var hasRequestedVirtual = false;

        foreach (var track in readyTracks)
        {
            if (requestedVirtualSubtitleIndex.HasValue && track.VirtualIndex == requestedVirtualSubtitleIndex.Value)
            {
                hasRequestedVirtual = true;
            }

            if (existingIndices.Contains(track.VirtualIndex))
            {
                continue;
            }

            updatedStreams.Add(CreateVirtualMediaStream(
                track.Profile,
                track.VirtualIndex,
                itemId,
                mediaSource.Id,
                mediaSource.MediaStreams,
                deviceProfile,
                accessToken,
                startPositionTicks,
                config));
        }

        mediaSource.MediaStreams = updatedStreams;

        if (hasRequestedVirtual && requestedVirtualSubtitleIndex.HasValue)
        {
            mediaSource.DefaultSubtitleStreamIndex = requestedVirtualSubtitleIndex.Value;
        }
        else if (config.PreferTranslatedTrackAsDefault && !requestedVirtualSubtitleIndex.HasValue && readyTracks.Count > 0)
        {
            mediaSource.DefaultSubtitleStreamIndex = readyTracks[0].VirtualIndex;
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
            var readyTracks = GetReadyVirtualTracks(dto.Id, dto.MediaStreams, config);
            if (readyTracks.Count > 0)
            {
                var existingIndices = dto.MediaStreams.Select(s => s.Index).ToHashSet();
                var mediaSourceId = dto.MediaSources is { Length: > 0 }
                    ? dto.MediaSources[0].Id
                    : dto.Id.ToString("N", CultureInfo.InvariantCulture);

                var updated = new List<MediaStream>(dto.MediaStreams);
                foreach (var track in readyTracks)
                {
                    if (existingIndices.Contains(track.VirtualIndex))
                    {
                        continue;
                    }

                    updated.Add(CreateVirtualMediaStream(
                        track.Profile,
                        track.VirtualIndex,
                        dto.Id,
                        mediaSourceId,
                        dto.MediaStreams,
                        deviceProfile: null,
                        accessToken: null,
                        startPositionTicks: 0,
                        config));
                }

                dto.MediaStreams = updated.ToArray();
            }
        }
    }

    /// <summary>
    /// Fulfills a subtitle streaming / HLS request if <paramref name="requestedIndex"/> belongs to this plugin.
    /// </summary>
    public VirtualSubtitleResponse? TryGetVirtualSubtitle(
        Guid itemId,
        int requestedIndex,
        string? requestedFormat,
        long startPositionTicks,
        long? endPositionTicks,
        bool copyTimestamps,
        bool addVttTimeMap)
    {
        var config = Configuration;
        if (!config.Enabled || requestedIndex < SourceTrackSelector.VirtualIndexBase)
        {
            return null;
        }

        var profile = ResolveProfileByVirtualIndex(itemId, requestedIndex, config);
        if (profile is null)
        {
            return null;
        }

        var ir = _store.LoadIr(itemId, profile.GetTemplateKey());
        if (ir is null)
        {
            return null;
        }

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

    private TargetProfile? ResolveProfileByVirtualIndex(Guid itemId, int virtualIndex, PluginConfiguration config)
    {
        var slot = virtualIndex - SourceTrackSelector.VirtualIndexBase;
        if (slot < 0 || slot >= config.TargetProfiles.Length)
        {
            return null;
        }

        var profile = config.TargetProfiles[slot];
        if (!profile.Enabled)
        {
            return null;
        }

        return _store.HasIr(itemId, profile.GetTemplateKey()) ? profile : null;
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
        string? mediaSourceId,
        IReadOnlyList<MediaStream> existingStreams,
        DeviceProfile? deviceProfile,
        string? accessToken,
        long startPositionTicks,
        PluginConfiguration config)
    {
        var (deliveryMethod, deliveryFormat, codec) = ResolveDeliveryFormat(existingStreams, deviceProfile);
        var effectiveMediaSourceId = string.IsNullOrWhiteSpace(mediaSourceId)
            ? itemId.ToString("N", CultureInfo.InvariantCulture)
            : mediaSourceId;

        string? deliveryUrl = null;
        if (deliveryMethod == SubtitleDeliveryMethod.External)
        {
            deliveryUrl = string.Format(
                CultureInfo.InvariantCulture,
                "/Videos/{0}/{1}/Subtitles/{2}/{3}/Stream.{4}",
                itemId.ToString("N", CultureInfo.InvariantCulture),
                effectiveMediaSourceId,
                virtualIndex.ToString(CultureInfo.InvariantCulture),
                startPositionTicks.ToString(CultureInfo.InvariantCulture),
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

    private static (SubtitleDeliveryMethod Method, string DeliveryFormat, string Codec) ResolveDeliveryFormat(
        IReadOnlyList<MediaStream> existingStreams,
        DeviceProfile? deviceProfile)
    {
        var existingExternal = existingStreams.FirstOrDefault(s =>
            s.Type == MediaStreamType.Subtitle
            && s.DeliveryMethod == SubtitleDeliveryMethod.External
            && !string.IsNullOrWhiteSpace(s.DeliveryUrl));

        if (existingExternal is not null)
        {
            var match = DeliveryUrlFormatRegex.Match(existingExternal.DeliveryUrl!);
            if (match.Success)
            {
                var fmt = match.Groups[1].Value.ToLowerInvariant();
                if (fmt is "srt" or "vtt" or "ass" or "js")
                {
                    return (SubtitleDeliveryMethod.External, fmt, MapFormatToCodec(fmt));
                }
            }
        }

        if (existingStreams.Any(s => s.Type == MediaStreamType.Subtitle && s.DeliveryMethod == SubtitleDeliveryMethod.Hls))
        {
            return (SubtitleDeliveryMethod.Hls, "vtt", "vtt");
        }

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
                    return (SubtitleDeliveryMethod.External, candidate, MapFormatToCodec(candidate));
                }
            }

            if (profiles.Any(p => p.Method == SubtitleDeliveryMethod.Hls))
            {
                return (SubtitleDeliveryMethod.Hls, "vtt", "vtt");
            }
        }

        return (SubtitleDeliveryMethod.External, "srt", "subrip");
    }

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

    [GeneratedRegex(@"/Stream\.([a-zA-Z0-9]+)(?:\?|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreateDeliveryUrlFormatRegex();
}
