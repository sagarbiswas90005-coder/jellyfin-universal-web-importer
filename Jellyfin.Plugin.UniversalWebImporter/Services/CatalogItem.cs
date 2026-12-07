namespace Jellyfin.Plugin.UniversalWebImporter.Services;

/// <summary>A discovered title or live channel from an authorised public source.</summary>
public sealed record CatalogItem(
    string StableId,
    string Title,
    string? Summary,
    Uri? ItemPage,
    Uri? Image,
    Uri? Media,
    string Container,
    DateTimeOffset? PublishedAt,
    string Category,
    string SourceName,
    bool IsLiveStream,
    IReadOnlyList<CatalogPerson> People,
    IReadOnlyList<string> Genres,
    float? ImdbRating,
    float? CommunityRating,
    string? ImdbId,
    Uri? Trailer,
    string? SeriesTitle = null,
    int? SeasonNumber = null,
    int? EpisodeNumber = null);

/// <summary>A cast or crew member advertised by the source page/feed.</summary>
public sealed record CatalogPerson(
    string Name,
    string Role,
    string? ImageUrl = null,
    string? ImdbId = null,
    string? ProfileUrl = null,
    int? TmdbId = null,
    string? Biography = null,
    DateOnly? Birthday = null,
    string? PlaceOfBirth = null,
    string? KnownForDepartment = null,
    IReadOnlyList<string>? Filmography = null);
