using Jellyfin.Plugin.SubtitleTranslator.Filters;
using Jellyfin.Plugin.SubtitleTranslator.Providers;
using Jellyfin.Plugin.SubtitleTranslator.Services;
using Jellyfin.Plugin.SubtitleTranslator.Tasks;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Subtitles;
using MediaBrowser.Model.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.SubtitleTranslator;

/// <summary>
/// Registers all Subtitle Translator services, background queue worker, library watcher,
/// ISubtitleProvider, IScheduledTask, and ordered MVC playback filter.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddHttpClient("SubtitleTranslator.Llm", client =>
        {
            // Per-request CancellationTokenSource enforces LlmTimeoutSeconds (up to 900s) for thinking/local models.
            client.Timeout = Timeout.InfiniteTimeSpan;
        });

        serviceCollection.AddSingleton<PostNormalizerService>();
        serviceCollection.AddSingleton(sp =>
        {
            var appPaths = sp.GetRequiredService<IApplicationPaths>();
            var logger = sp.GetRequiredService<ILogger<PluginDataStore>>();
            return new PluginDataStore(appPaths.DataPath, appPaths.CachePath, logger);
        });

        serviceCollection.AddSingleton<SubtitleMaterializer>();
        serviceCollection.AddSingleton<SourceTimingResyncService>();
        serviceCollection.AddSingleton<MetadataEnrichmentService>();
        serviceCollection.AddSingleton<ILlmChatClient, OpenAiCompatibleLlmClient>();
        serviceCollection.AddSingleton<TranslationPipelineService>();
        serviceCollection.AddSingleton<AutoTranslatePolicy>();

        serviceCollection.AddSingleton<TranslationJobQueueService>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<TranslationJobQueueService>());
        serviceCollection.AddHostedService<LibraryAutoTranslateWatcher>();

        serviceCollection.AddSingleton<VirtualSubtitleService>(sp => new VirtualSubtitleService(
            sp.GetRequiredService<PluginDataStore>(),
            sp.GetRequiredService<SubtitleMaterializer>(),
            sp.GetRequiredService<MediaBrowser.Controller.Library.ILibraryManager>(),
            sp.GetRequiredService<ILogger<VirtualSubtitleService>>(),
            configProvider: null,
            resyncService: sp.GetRequiredService<SourceTimingResyncService>()));
        serviceCollection.AddScoped<TranslatorPlaybackActionFilter>();

        serviceCollection.AddSingleton<ISubtitleProvider, LlmSubtitleProvider>();
        serviceCollection.AddSingleton<IScheduledTask, AutoTranslateScheduledTask>();

        serviceCollection.Configure<MvcOptions>(options =>
        {
            // Negative order (-100) makes this filter an outer wrapper around lower-priority/default-order
            // filters (such as jellyfin-opencc at Order 0/50): on outgoing responses OpenCC appends first
            // and this plugin appends contiguous virtual indices immediately after; on incoming requests
            // this plugin intercepts only its own assigned indices and passes OpenCC/real indices through.
            options.Filters.AddService<TranslatorPlaybackActionFilter>(order: -100);
        });
    }
}
