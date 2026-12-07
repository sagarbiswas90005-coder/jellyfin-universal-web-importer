namespace Jellyfin.Plugin.UniversalWebImporter.Services;

/// <summary>Reads media catalogue metadata from a public feed the server operator is authorised to use.</summary>
public interface ICatalogueAdapter
{
    Task<IReadOnlyList<CatalogItem>> ReadAsync(
        Uri catalogueUri,
        string category,
        string sourceName,
        CancellationToken cancellationToken);
}
