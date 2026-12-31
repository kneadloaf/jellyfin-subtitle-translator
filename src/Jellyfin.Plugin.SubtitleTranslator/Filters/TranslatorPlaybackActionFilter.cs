using System.Globalization;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.SubtitleTranslator.Services;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.MediaInfo;
using MediaBrowser.Model.Querying;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubtitleTranslator.Filters;

/// <summary>
/// Ordered global MVC action filter (Order = 100) that injects translated virtual subtitle tracks
/// (indices 10000+) into Jellyfin item/playback responses and serves materialized tracks on demand
/// without colliding with jellyfin-opencc.
/// </summary>
public partial class TranslatorPlaybackActionFilter : IAsyncActionFilter, IOrderedFilter
{
    private static readonly Regex AuthTokenRegex = CreateAuthTokenRegex();

    private readonly VirtualSubtitleService _virtualSubtitleService;
    private readonly ILogger<TranslatorPlaybackActionFilter> _logger;

    public TranslatorPlaybackActionFilter(
        VirtualSubtitleService virtualSubtitleService,
        ILogger<TranslatorPlaybackActionFilter> logger)
    {
        _virtualSubtitleService = virtualSubtitleService;
        _logger = logger;
    }

    /// <summary>
    /// Outer wrapper order (-100) so on incoming requests this filter intercepts its own assigned
    /// virtual indices before passing real/OpenCC indices through, and on outgoing responses it runs
    /// after jellyfin-opencc (Order 0/50) so contiguous virtual indices append cleanly after OpenCC.
    /// </summary>
    public int Order => -100;

    /// <inheritdoc />
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (!_virtualSubtitleService.Configuration.Enabled)
        {
            await next().ConfigureAwait(false);
            return;
        }

        var descriptor = context.ActionDescriptor as ControllerActionDescriptor;
        var controllerName = descriptor?.ControllerName ?? string.Empty;
        var actionName = descriptor?.ActionName ?? string.Empty;

        // 1. Intercept SubtitleController.GetSubtitle / GetSubtitleWithTicks for this plugin's virtual indices.
        if (string.Equals(controllerName, "Subtitle", StringComparison.OrdinalIgnoreCase)
            && (string.Equals(actionName, "GetSubtitle", StringComparison.OrdinalIgnoreCase)
                || string.Equals(actionName, "GetSubtitleWithTicks", StringComparison.OrdinalIgnoreCase)))
        {
            if (TryHandleVirtualSubtitleRequest(context))
            {
                return;
            }

            await next().ConfigureAwait(false);
            return;
        }

        // 2. Intercept MediaInfoController PlaybackInfo when client selects one of our virtual indices.
        int? requestedVirtualIndex = null;
        string? requestedProfileId = null;
        Guid playbackItemId = Guid.Empty;
        DeviceProfile? deviceProfile = null;

        var isPlaybackInfo = string.Equals(controllerName, "MediaInfo", StringComparison.OrdinalIgnoreCase)
            && (string.Equals(actionName, "GetPostedPlaybackInfo", StringComparison.OrdinalIgnoreCase)
                || string.Equals(actionName, "GetPlaybackInfo", StringComparison.OrdinalIgnoreCase));

        if (isPlaybackInfo)
        {
            playbackItemId = GetGuidArg(context, "itemId");
            var mediaSourceId = GetStringArg(context, "mediaSourceId");
            var playbackInfoDto = context.ActionArguments.TryGetValue("playbackInfoDto", out var dtoObj) ? dtoObj : null;
            mediaSourceId ??= GetDtoProperty<string>(playbackInfoDto, "MediaSourceId");
            deviceProfile = GetDtoProperty<DeviceProfile>(playbackInfoDto, "DeviceProfile");

            var subtitleStreamIndex = GetIntArg(context, "subtitleStreamIndex")
                ?? GetDtoNullableInt(playbackInfoDto, "SubtitleStreamIndex");

            if (playbackItemId != Guid.Empty && subtitleStreamIndex.HasValue)
            {
                var resolvedProfileId = _virtualSubtitleService.TryResolveVirtualProfileId(
                    playbackItemId,
                    mediaSourceId,
                    subtitleStreamIndex.Value);

                if (resolvedProfileId is not null)
                {
                    requestedVirtualIndex = subtitleStreamIndex.Value;
                    requestedProfileId = resolvedProfileId;
                    if (context.ActionArguments.ContainsKey("subtitleStreamIndex"))
                    {
                        context.ActionArguments["subtitleStreamIndex"] = -1;
                    }

                    SetDtoProperty(playbackInfoDto, "SubtitleStreamIndex", -1);
                }
            }
        }

        var executed = await next().ConfigureAwait(false);
        if ((executed.Exception is not null && !executed.ExceptionHandled)
            || executed.Result is not ObjectResult { Value: not null } objectResult)
        {
            return;
        }

        try
        {
            switch (objectResult.Value)
            {
                case PlaybackInfoResponse playbackInfo when playbackInfo.MediaSources is not null:
                    var accessToken = ExtractAccessToken(context.HttpContext);
                    foreach (var mediaSource in playbackInfo.MediaSources)
                    {
                        var effectiveItemId = playbackItemId != Guid.Empty
                            ? playbackItemId
                            : (Guid.TryParse(mediaSource.Id, out var parsed) ? parsed : Guid.Empty);

                        _virtualSubtitleService.InjectIntoMediaSource(
                            mediaSource,
                            effectiveItemId,
                            deviceProfile,
                            accessToken,
                            requestedVirtualIndex,
                            requestedProfileId);
                    }

                    break;

                case BaseItemDto itemDto:
                    _virtualSubtitleService.InjectIntoItemDto(itemDto);
                    break;

                case QueryResult<BaseItemDto> queryResult when queryResult.Items is not null:
                    foreach (var item in queryResult.Items)
                    {
                        if (item.MediaSources is { Length: > 0 } || item.MediaStreams is { Length: > 0 })
                        {
                            _virtualSubtitleService.InjectIntoItemDto(item);
                        }
                    }

                    break;

                case IEnumerable<BaseItemDto> itemList:
                    foreach (var item in itemList)
                    {
                        if (item.MediaSources is { Length: > 0 } || item.MediaStreams is { Length: > 0 })
                        {
                            _virtualSubtitleService.InjectIntoItemDto(item);
                        }
                    }

                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "SubtitleTranslator virtual track injection skipped on {Controller}.{Action}", controllerName, actionName);
        }
    }

    private bool TryHandleVirtualSubtitleRequest(ActionExecutingContext context)
    {
        var itemId = GetGuidArg(context, "itemId");
        if (itemId == Guid.Empty)
        {
            itemId = GetGuidArg(context, "routeItemId");
        }

        var index = GetIntArg(context, "index") ?? GetIntArg(context, "routeIndex");
        if (itemId == Guid.Empty || !index.HasValue || index.Value < 0)
        {
            return false;
        }

        var mediaSourceId = GetStringArg(context, "mediaSourceId") ?? GetStringArg(context, "routeMediaSourceId");
        var format = GetStringArg(context, "format") ?? GetStringArg(context, "routeFormat");
        var startPositionTicks = GetLongArg(context, "startPositionTicks") ?? GetLongArg(context, "routeStartPositionTicks") ?? 0;
        var endPositionTicks = GetLongArg(context, "endPositionTicks");
        var copyTimestamps = GetBoolArg(context, "copyTimestamps") ?? false;
        var addVttTimeMap = GetBoolArg(context, "addVttTimeMap") ?? false;

        var result = _virtualSubtitleService.TryGetVirtualSubtitle(
            itemId,
            index.Value,
            format,
            startPositionTicks,
            endPositionTicks,
            copyTimestamps,
            addVttTimeMap,
            mediaSourceId);

        if (result is null)
        {
            return false;
        }

        context.Result = new FileContentResult(result.Content, result.ContentType);
        return true;
    }

    internal static string? ExtractAccessToken(HttpContext httpContext)
    {
        if (httpContext.Request.Headers.TryGetValue("X-Emby-Token", out var embyToken) && !string.IsNullOrWhiteSpace(embyToken))
        {
            return embyToken.ToString();
        }

        if (httpContext.Request.Headers.TryGetValue("X-MediaBrowser-Token", out var mbToken) && !string.IsNullOrWhiteSpace(mbToken))
        {
            return mbToken.ToString();
        }

        foreach (var headerName in new[] { "Authorization", "X-Emby-Authorization" })
        {
            if (httpContext.Request.Headers.TryGetValue(headerName, out var authHeader))
            {
                var match = AuthTokenRegex.Match(authHeader.ToString());
                if (match.Success)
                {
                    return match.Groups[1].Value;
                }
            }
        }

        if (httpContext.Request.Query.TryGetValue("api_key", out var apiKey) && !string.IsNullOrWhiteSpace(apiKey))
        {
            return apiKey.ToString();
        }

        if (httpContext.Request.Query.TryGetValue("ApiKey", out var apiKeyPascal) && !string.IsNullOrWhiteSpace(apiKeyPascal))
        {
            return apiKeyPascal.ToString();
        }

        return null;
    }

    private static T? GetDtoProperty<T>(object? dto, string propertyName) where T : class =>
        dto?.GetType().GetProperty(propertyName)?.GetValue(dto) as T;

    private static int? GetDtoNullableInt(object? dto, string propertyName) =>
        dto?.GetType().GetProperty(propertyName)?.GetValue(dto) is int i ? i : null;

    private static void SetDtoProperty(object? dto, string propertyName, object? value)
    {
        var prop = dto?.GetType().GetProperty(propertyName);
        if (prop is not null && prop.CanWrite)
        {
            prop.SetValue(dto, value);
        }
    }

    private static Guid GetGuidArg(ActionExecutingContext context, string key)
    {
        if (!context.ActionArguments.TryGetValue(key, out var value) || value is null) return Guid.Empty;
        if (value is Guid g) return g;
        return Guid.TryParse(value.ToString(), out var parsed) ? parsed : Guid.Empty;
    }

    private static int? GetIntArg(ActionExecutingContext context, string key)
    {
        if (!context.ActionArguments.TryGetValue(key, out var value) || value is null) return null;
        if (value is int i) return i;
        return int.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }

    private static long? GetLongArg(ActionExecutingContext context, string key)
    {
        if (!context.ActionArguments.TryGetValue(key, out var value) || value is null) return null;
        if (value is long l) return l;
        return long.TryParse(value.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    }

    private static bool? GetBoolArg(ActionExecutingContext context, string key)
    {
        if (!context.ActionArguments.TryGetValue(key, out var value) || value is null) return null;
        if (value is bool b) return b;
        return bool.TryParse(value.ToString(), out var parsed) ? parsed : null;
    }

    private static string? GetStringArg(ActionExecutingContext context, string key)
    {
        if (!context.ActionArguments.TryGetValue(key, out var value) || value is null) return null;
        var str = value.ToString();
        return string.IsNullOrWhiteSpace(str) ? null : str;
    }

    [GeneratedRegex(@"Token=""([^""]+)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CreateAuthTokenRegex();
}
