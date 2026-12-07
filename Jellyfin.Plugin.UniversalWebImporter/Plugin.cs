using System.Globalization;
using Jellyfin.Plugin.UniversalWebImporter.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.UniversalWebImporter;

/// <summary>Jellyfin entry point for Universal Web Importer.</summary>
public sealed class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    /// <summary>Initializes a new instance of the plugin.</summary>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
        Configuration.Normalize();
    }

    public static Plugin? Instance { get; private set; }
    public override string Name => "Universal Web Importer";
    public override string Description => "A cinematic discovery experience for authorised public movie, anime and live-TV sources.";

    // This GUID intentionally matches the installed v0.3.0.0 build. Do not change it for normal releases.
    public override Guid Id => Guid.Parse("d6b7a6c4-8c2a-4e11-9f23-7b5a6c8d9012");

    public override void UpdateConfiguration(BasePluginConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (configuration is PluginConfiguration incoming) incoming.Normalize();
        base.UpdateConfiguration(configuration);
    }

    public IEnumerable<PluginPageInfo> GetPages()
    {
        // Preserve the plugin's Settings action in Dashboard -> Plugins.
        yield return new PluginPageInfo
        {
            Name = Name,
            DisplayName = "Universal Web Importer Settings",
            EmbeddedResourcePath = string.Format(
                CultureInfo.InvariantCulture,
                "{0}.Pages.configPage.html",
                GetType().Namespace)
        };

        // Add a clearly visible entry in Jellyfin's main navigation for the catalogue UI.
        yield return new PluginPageInfo
        {
            Name = "UniversalWebImporterHome",
            DisplayName = "Universal Web Importer",
            EnableInMainMenu = true,
            MenuSection = "server",
            MenuIcon = string.Format(
                CultureInfo.InvariantCulture,
                "{0}.Images.universalwebimporter.svg",
                GetType().Namespace),
            EmbeddedResourcePath = string.Format(
                CultureInfo.InvariantCulture,
                "{0}.Pages.browsePage.html",
                GetType().Namespace)
        };
    }
}
