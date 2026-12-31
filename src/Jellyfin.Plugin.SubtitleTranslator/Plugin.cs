using Jellyfin.Plugin.SubtitleTranslator.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.SubtitleTranslator;

/// <summary>
/// Jellyfin plugin entry point for Context-Aware Subtitle Translator.
/// </summary>
public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    /// <summary>
    /// Initializes a new instance of the <see cref="Plugin"/> class.
    /// </summary>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
    }

    /// <summary>
    /// Gets the active plugin instance.
    /// </summary>
    public static Plugin? Instance { get; private set; }

    /// <inheritdoc />
    public override string Name => "Context-Aware Subtitle Translator";

    /// <inheritdoc />
    public override Guid Id => Guid.Parse("f4a2c8e1-7b39-4d56-9a14-6e8b2c7f3d90");

    /// <inheritdoc />
    public override string Description =>
        "Dialect- and language-agnostic context-aware LLM subtitle translator using per-series glossaries and canonical virtual tracks.";

    /// <inheritdoc />
    public IEnumerable<PluginPageInfo> GetPages()
    {
        return
        [
            new PluginPageInfo
            {
                Name = Name,
                EmbeddedResourcePath = $"{GetType().Namespace}.Configuration.configPage.html"
            }
        ];
    }
}
