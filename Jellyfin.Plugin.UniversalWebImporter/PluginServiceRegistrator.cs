using System.Net;
using Jellyfin.Plugin.UniversalWebImporter.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.UniversalWebImporter;

/// <summary>Registers catalogue adapters and the Jellyfin channel provider.</summary>
public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        ArgumentNullException.ThrowIfNull(serviceCollection);
        ArgumentNullException.ThrowIfNull(applicationHost);

        serviceCollection.AddHttpClient<SyndicationCatalogueAdapter>(ConfigureClient)
            .ConfigurePrimaryHttpMessageHandler(CreateRestrictedHandler);
        serviceCollection.AddHttpClient<StaticHtmlCatalogueAdapter>(ConfigureClient)
            .ConfigurePrimaryHttpMessageHandler(CreateRestrictedHandler);
        serviceCollection.AddHttpClient<M3uPlaylistAdapter>(ConfigureClient)
            .ConfigurePrimaryHttpMessageHandler(CreateRestrictedHandler);
        serviceCollection.AddHttpClient<TmdbMetadataAdapter>(ConfigureClient)
            .ConfigurePrimaryHttpMessageHandler(CreateRestrictedHandler);

        serviceCollection.AddSingleton<ICatalogueAdapter>(provider => provider.GetRequiredService<SyndicationCatalogueAdapter>());
        serviceCollection.AddSingleton<IChannel, UniversalWebImporterChannel>();
    }

    private static void ConfigureClient(HttpClient client)
    {
        client.Timeout = TimeSpan.FromSeconds(20);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Jellyfin-Universal-Web-Importer");
    }

    private static SocketsHttpHandler CreateRestrictedHandler() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
        ConnectTimeout = TimeSpan.FromSeconds(8),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectCallback = PublicHttpsAddress.ConnectPublicAsync
    };
}
