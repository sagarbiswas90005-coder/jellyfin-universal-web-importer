using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.UniversalWebImporter.Configuration;
using MediaBrowser.Controller.Channels;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Channels;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UniversalWebImporter.Services;

/// <summary>
/// Presents enabled public catalogues as a browseable Jellyfin channel, including per-source people pages.
/// </summary>
public sealed class UniversalWebImporterChannel : IChannel
{
    private const string CategoryPrefix = "category:";
    private const string SourcePrefix = "source:";
    private const string PeoplePrefix = "people:";
    private const string PersonPrefix = "person:";
    private const string SeriesPrefix = "series:";
    private const string SeasonPrefix = "season:";
    private readonly ICatalogueAdapter _catalogueAdapter;
    private readonly StaticHtmlCatalogueAdapter _htmlCatalogueAdapter;
    private readonly M3uPlaylistAdapter _m3uPlaylistAdapter;
    private readonly TmdbMetadataAdapter _tmdbMetadataAdapter;
    private readonly ILogger<UniversalWebImporterChannel> _logger;

    public UniversalWebImporterChannel(
        ICatalogueAdapter catalogueAdapter,
        StaticHtmlCatalogueAdapter htmlCatalogueAdapter,
        M3uPlaylistAdapter m3uPlaylistAdapter,
        TmdbMetadataAdapter tmdbMetadataAdapter,
        ILogger<UniversalWebImporterChannel> logger)
    {
        _catalogueAdapter = catalogueAdapter;
        _htmlCatalogueAdapter = htmlCatalogueAdapter;
        _m3uPlaylistAdapter = m3uPlaylistAdapter;
        _tmdbMetadataAdapter = tmdbMetadataAdapter;
        _logger = logger;
    }

    public string Name => "Universal Web Importer";
    public string Description => "Browse media from configured, authorised public feeds.";
    public string DataVersion => BuildDataVersion();
    public string HomePageUrl => "https://jellyfin.org/";
    public ChannelParentalRating ParentalRating => ChannelParentalRating.GeneralAudience;

    public InternalChannelFeatures GetChannelFeatures() => new()
    {
        MediaTypes = [ChannelMediaType.Video],
        ContentTypes = [ChannelMediaContentType.Movie, ChannelMediaContentType.Episode, ChannelMediaContentType.Clip],
        MaxPageSize = 100,
        SupportsContentDownloading = false,
        SupportsSortOrderToggle = false
    };

    public bool IsEnabledFor(string userId) =>
        Plugin.Instance?.Configuration.Sources.Any(source => source.Enabled && !string.IsNullOrWhiteSpace(source.Url)) == true;

    public Task<DynamicImageResponse> GetChannelImage(ImageType type, CancellationToken cancellationToken) =>
        Task.FromResult(new DynamicImageResponse { HasImage = false });

    public IEnumerable<ImageType> GetSupportedChannelImages() => Array.Empty<ImageType>();

    public async Task<ChannelItemResult> GetChannelItems(
        InternalChannelItemQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var configuration = Plugin.Instance?.Configuration
            ?? throw new InvalidOperationException("The plugin configuration is not available.");
        var sources = configuration.Sources
            .Where(source => source.Enabled && !string.IsNullOrWhiteSpace(source.Url))
            .OrderBy(source => source.Slot)
            .ToArray();

        if (string.IsNullOrWhiteSpace(query.FolderId))
        {
            return FolderResult(
            [
                CreateFolder("category:Movies", "Movies"),
                CreateFolder("category:Anime", "Anime"),
                CreateFolder("category:LiveTV", "Live TV")
            ]);
        }

        if (query.FolderId.StartsWith("error:", StringComparison.Ordinal)) return FolderResult([]);

        if (query.FolderId.StartsWith(CategoryPrefix, StringComparison.Ordinal))
        {
            var category = query.FolderId[CategoryPrefix.Length..];
            var matching = sources.Where(source => string.Equals(source.Category, category, StringComparison.OrdinalIgnoreCase));
            return FolderResult(matching.Select(source => CreateFolder(
                $"{SourcePrefix}{source.Slot.ToString(CultureInfo.InvariantCulture)}",
                string.IsNullOrWhiteSpace(source.Name) ? $"Website {source.Slot}" : source.Name)).ToList());
        }

        if (TryGetSourceSlot(query.FolderId, SourcePrefix, out var slot) ||
            TryGetSourceSlot(query.FolderId, PeoplePrefix, out slot) ||
            TryGetPersonSlot(query.FolderId, out slot) ||
            TryGetNestedSlot(query.FolderId, SeriesPrefix, out slot) ||
            TryGetNestedSlot(query.FolderId, SeasonPrefix, out slot))
        {
            var source = sources.FirstOrDefault(candidate => candidate.Slot == slot);
            if (source is null) return FolderResult([]);

            IReadOnlyList<CatalogItem> entries;
            try
            {
                entries = await ReadSourceEntriesAsync(source, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Universal Web Importer could not read source slot {SourceSlot} ({SourceName}).", slot, source.Name);
                var error = CreateFolder($"error:{slot.ToString(CultureInfo.InvariantCulture)}", "Source unavailable");
                error.Overview = "This source could not be imported. Check the URL, format and server logs. The error details are recorded in the Jellyfin server log.";
                return FolderResult([error]);
            }

            IEnumerable<CatalogItem> selectedEntries = entries;
            List<ChannelItemInfo> channelItems;

            if (query.FolderId.StartsWith(SourcePrefix, StringComparison.Ordinal))
            {
                channelItems = BuildSourceItems(entries, source, slot);
            }
            else if (query.FolderId.StartsWith(SeriesPrefix, StringComparison.Ordinal))
            {
                var key = query.FolderId[(query.FolderId.IndexOf(':', SeriesPrefix.Length) + 1)..];
                var seriesEntries = entries.Where(entry => SeriesKey(entry.SeriesTitle) == key).ToList();
                channelItems = seriesEntries.Where(entry => entry.SeasonNumber.HasValue)
                    .Select(entry => entry.SeasonNumber!.Value).Distinct().Order()
                    .Select(season => CreateFolder($"{SeasonPrefix}{slot.ToString(CultureInfo.InvariantCulture)}:{key}:{season.ToString(CultureInfo.InvariantCulture)}", $"Season {season.ToString(CultureInfo.InvariantCulture)}"))
                    .ToList();
                channelItems.AddRange(seriesEntries.Where(entry => !entry.SeasonNumber.HasValue)
                    .Select(entry => CreateMediaItem(entry, source)));
            }
            else if (query.FolderId.StartsWith(SeasonPrefix, StringComparison.Ordinal))
            {
                var firstSeparator = query.FolderId.IndexOf(':', SeasonPrefix.Length);
                var secondSeparator = firstSeparator < 0 ? -1 : query.FolderId.IndexOf(':', firstSeparator + 1);
                if (firstSeparator < 0 || secondSeparator < 0 ||
                    !int.TryParse(query.FolderId[(secondSeparator + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var seasonNumber))
                    return FolderResult([]);
                var key = query.FolderId[(firstSeparator + 1)..secondSeparator];
                channelItems = entries.Where(entry => SeriesKey(entry.SeriesTitle) == key && entry.SeasonNumber == seasonNumber)
                    .OrderBy(entry => entry.EpisodeNumber ?? int.MaxValue)
                    .ThenBy(entry => entry.Title, StringComparer.OrdinalIgnoreCase)
                    .Select(entry => CreateMediaItem(entry, source)).ToList();
            }
            else if (query.FolderId.StartsWith(PeoplePrefix, StringComparison.Ordinal))
            {
                var people = entries.SelectMany(entry => entry.People)
                    .GroupBy(PersonKey, StringComparer.Ordinal)
                    .Select(group => group.First())
                    .ToList();
                if (configuration.EnableTmdbEnrichment && !string.IsNullOrWhiteSpace(configuration.TmdbReadAccessToken))
                {
                    var enrichedPeople = new List<CatalogPerson>(people.Count);
                    foreach (var person in people.Take(100))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        enrichedPeople.Add(await _tmdbMetadataAdapter.EnrichPersonAsync(person, configuration.TmdbReadAccessToken, cancellationToken).ConfigureAwait(false));
                    }
                    enrichedPeople.AddRange(people.Skip(100));
                    people = enrichedPeople;
                }
                channelItems = people.Select(person =>
                    {
                        var folder = CreateFolder($"{PersonPrefix}{slot.ToString(CultureInfo.InvariantCulture)}:{PersonKey(person)}", person.Name);
                        folder.ImageUrl = person.ImageUrl;
                        var biography = string.IsNullOrWhiteSpace(person.Biography) ? null : person.Biography.Trim();
                        var facts = new List<string>();
                        if (person.Birthday.HasValue) facts.Add($"Born: {person.Birthday.Value:yyyy-MM-dd}");
                        if (!string.IsNullOrWhiteSpace(person.PlaceOfBirth)) facts.Add($"Place of birth: {person.PlaceOfBirth}");
                        if (!string.IsNullOrWhiteSpace(person.KnownForDepartment)) facts.Add($"Known for: {person.KnownForDepartment}");
                        var filmography = person.Filmography is { Count: > 0 }
                            ? "TMDb filmography (reference):" + Environment.NewLine + string.Join(Environment.NewLine, person.Filmography)
                            : null;
                        folder.Overview = string.Join(Environment.NewLine + Environment.NewLine,
                            new[] { biography, facts.Count == 0 ? null : string.Join(Environment.NewLine, facts), filmography, $"Titles available from this website source featuring or crediting {person.Name} appear inside this folder." }
                                .Where(value => !string.IsNullOrWhiteSpace(value)));
                        return folder;
                    })
                    .OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
            else
            {
                var key = query.FolderId[(query.FolderId.LastIndexOf(':') + 1)..];
                selectedEntries = entries.Where(entry => entry.People.Any(person => PersonKey(person) == key));
                channelItems = selectedEntries.Select(entry => CreateMediaItem(entry, source)).ToList();
            }

            var startIndex = Math.Max(0, query.StartIndex ?? 0);
            var pageSize = Math.Clamp(query.Limit ?? 100, 1, 100);
            return new ChannelItemResult
            {
                Items = channelItems.Skip(startIndex).Take(pageSize).ToList(),
                TotalRecordCount = channelItems.Count
            };
        }

        return FolderResult([]);
    }

    private async Task<IReadOnlyList<CatalogItem>> ReadSourceEntriesAsync(WebsiteSourceConfiguration source, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(source.Url, UriKind.Absolute, out var sourceUri))
            throw new InvalidOperationException("The configured source URL is invalid.");

        if (string.Equals(source.Category, "LiveTV", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(source.Format, "M3U", StringComparison.OrdinalIgnoreCase))
        {
            return await _m3uPlaylistAdapter.ReadAsync(sourceUri, source.Name, cancellationToken).ConfigureAwait(false);
        }

        IReadOnlyList<CatalogItem> entries = [];
        if (!string.Equals(source.Format, "HTML", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                entries = await _catalogueAdapter.ReadAsync(sourceUri, source.Category, source.Name, cancellationToken).ConfigureAwait(false);
            }
            catch (NotSupportedException) when (string.Equals(source.Format, "Auto", StringComparison.OrdinalIgnoreCase))
            {
                entries = [];
            }
        }

        if (entries.Count == 0 &&
            (string.Equals(source.Format, "Auto", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(source.Format, "HTML", StringComparison.OrdinalIgnoreCase)))
        {
            entries = await _htmlCatalogueAdapter.ReadAsync(sourceUri, source.Category, source.Name, cancellationToken).ConfigureAwait(false);
        }

        var configuration = Plugin.Instance?.Configuration;
        if (configuration?.EnableTmdbEnrichment == true &&
            !string.IsNullOrWhiteSpace(configuration.TmdbReadAccessToken))
        {
            var enriched = new List<CatalogItem>(entries.Count);
            foreach (var entry in entries.Take(20))
            {
                cancellationToken.ThrowIfCancellationRequested();
                enriched.Add(await _tmdbMetadataAdapter.EnrichAsync(entry, configuration.TmdbReadAccessToken, cancellationToken, source.Category).ConfigureAwait(false));
            }
            enriched.AddRange(entries.Skip(20));
            return enriched;
        }

        return entries;
    }

    private static bool TryGetSourceSlot(string folderId, string prefix, out int slot)
    {
        slot = 0;
        return folderId.StartsWith(prefix, StringComparison.Ordinal) &&
            int.TryParse(folderId[prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out slot);
    }

    private static bool TryGetNestedSlot(string folderId, string prefix, out int slot)
    {
        slot = 0;
        if (!folderId.StartsWith(prefix, StringComparison.Ordinal)) return false;
        var separator = folderId.IndexOf(':', prefix.Length);
        return separator > prefix.Length &&
            int.TryParse(folderId[prefix.Length..separator], NumberStyles.None, CultureInfo.InvariantCulture, out slot);
    }

    private static List<ChannelItemInfo> BuildSourceItems(IReadOnlyList<CatalogItem> entries, WebsiteSourceConfiguration source, int slot)
    {
        var items = new List<ChannelItemInfo>();
        var grouped = entries.Where(entry => !entry.IsLiveStream && !string.IsNullOrWhiteSpace(entry.SeriesTitle))
            .GroupBy(entry => SeriesKey(entry.SeriesTitle), StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
        var groupedIds = grouped.Values.SelectMany(group => group).Select(entry => entry.StableId).ToHashSet(StringComparer.Ordinal);
        items.AddRange(entries.Where(entry => !groupedIds.Contains(entry.StableId)).Select(entry => CreateMediaItem(entry, source)));
        foreach (var group in grouped.OrderBy(pair => pair.Value[0].SeriesTitle, StringComparer.OrdinalIgnoreCase))
        {
            var folder = CreateFolder($"{SeriesPrefix}{slot.ToString(CultureInfo.InvariantCulture)}:{group.Key}", group.Value[0].SeriesTitle!);
            folder.ImageUrl = group.Value.Select(entry => entry.Image?.AbsoluteUri).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
            folder.Overview = group.Value.Select(entry => entry.Summary).FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
            items.Add(folder);
        }
        if (!string.Equals(source.Category, "LiveTV", StringComparison.OrdinalIgnoreCase))
            items.Insert(0, CreateFolder($"{PeoplePrefix}{slot.ToString(CultureInfo.InvariantCulture)}", "People"));
        return items;
    }

    private static string SeriesKey(string? title)
    {
        var normalized = (title ?? string.Empty).Trim().ToUpperInvariant();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)).AsSpan(0, 12)).ToLowerInvariant();
    }

    private static bool TryGetPersonSlot(string folderId, out int slot)
    {
        slot = 0;
        if (!folderId.StartsWith(PersonPrefix, StringComparison.Ordinal)) return false;
        var separator = folderId.IndexOf(':', PersonPrefix.Length);
        return separator > PersonPrefix.Length &&
            int.TryParse(folderId[PersonPrefix.Length..separator], NumberStyles.None, CultureInfo.InvariantCulture, out slot);
    }

    private static string PersonKey(CatalogPerson person)
    {
        var identity = !string.IsNullOrWhiteSpace(person.ImdbId)
            ? $"imdb:{person.ImdbId.Trim().ToLowerInvariant()}"
            : !string.IsNullOrWhiteSpace(person.ProfileUrl)
                ? $"url:{person.ProfileUrl.Trim().ToLowerInvariant()}"
                : $"name:{person.Name.Trim().ToUpperInvariant()}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)).AsSpan(0, 12)).ToLowerInvariant();
    }

    private static ChannelItemInfo CreateFolder(string id, string name) => new()
    {
        Id = id,
        Name = name,
        Type = ChannelItemType.Folder,
        FolderType = ChannelFolderType.Container
    };

    private static ChannelItemResult FolderResult(IReadOnlyList<ChannelItemInfo> folders) => new()
    {
        Items = folders,
        TotalRecordCount = folders.Count
    };

    private static ChannelItemInfo CreateMediaItem(CatalogItem entry, WebsiteSourceConfiguration source)
    {
        var externalId = $"{SourcePrefix}{source.Slot}:{entry.StableId}";
        var contentType = entry.IsLiveStream
            ? ChannelMediaContentType.Clip
            : entry.EpisodeNumber.HasValue || entry.SeasonNumber.HasValue || !string.IsNullOrWhiteSpace(entry.SeriesTitle)
                ? ChannelMediaContentType.Episode
                : string.Equals(source.Category, "Anime", StringComparison.OrdinalIgnoreCase)
                    ? ChannelMediaContentType.Clip
                    : ChannelMediaContentType.Movie;
        var container = entry.Container;
        MediaSourceInfo? mediaSource = null;
        if (entry.Media is not null)
        {
            mediaSource = new MediaSourceInfo
            {
                Id = externalId,
                Name = entry.Title,
                Path = entry.Media.AbsoluteUri,
                Protocol = MediaProtocol.Http,
                Type = MediaSourceType.Default,
                Container = string.IsNullOrWhiteSpace(container) ? (entry.IsLiveStream ? "ts" : "mp4") : container,
                IsInfiniteStream = entry.IsLiveStream,
                IsRemote = true,
                SupportsDirectPlay = true,
                SupportsDirectStream = true,
                SupportsTranscoding = true,
                SupportsProbing = true
            };
        }

        var item = new ChannelItemInfo
        {
            Id = externalId,
            Name = entry.Title,
            Type = ChannelItemType.Media,
            MediaType = ChannelMediaType.Video,
            ContentType = contentType,
            Overview = BuildMediaOverview(entry),
            ImageUrl = entry.Image?.AbsoluteUri,
            HomePageUrl = entry.ItemPage?.AbsoluteUri,
            PremiereDate = entry.PublishedAt?.UtcDateTime,
            DateCreated = entry.PublishedAt?.UtcDateTime,
            DateModified = DateTime.UtcNow,
            CommunityRating = entry.ImdbRating ?? entry.CommunityRating,
            Genres = entry.Genres.ToList(),
            People = entry.People.Select((person, index) => CreatePersonInfo(person, index)).ToList(),
            MediaSources = mediaSource is null ? [] : [mediaSource],
            IsLiveStream = entry.IsLiveStream
        };

        item.ProviderIds["UniversalWebImporter"] = externalId;
        if (!string.IsNullOrWhiteSpace(entry.ImdbId))
        {
            item.ProviderIds["Imdb"] = entry.ImdbId;
        }
        return item;
    }

    private static string? BuildMediaOverview(CatalogItem entry)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(entry.Summary)) parts.Add(entry.Summary.Trim());
        if (entry.Media is null && entry.ItemPage is not null) parts.Add("Open source page: " + entry.ItemPage.AbsoluteUri);
        if (!string.IsNullOrWhiteSpace(entry.SeriesTitle)) parts.Add("Series: " + entry.SeriesTitle.Trim());
        if (entry.SeasonNumber.HasValue) parts.Add("Season: " + entry.SeasonNumber.Value.ToString(CultureInfo.InvariantCulture));
        if (entry.EpisodeNumber.HasValue) parts.Add("Episode: " + entry.EpisodeNumber.Value.ToString(CultureInfo.InvariantCulture));

        // Only expose known official YouTube watch URLs as trailer references. This is a link,
        // not a promise that every Jellyfin client can embed or autoplay the trailer.
        if (entry.Trailer is { } trailer &&
            trailer.Scheme == Uri.UriSchemeHttps &&
            (string.Equals(trailer.Host, "youtube.com", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(trailer.Host, "www.youtube.com", StringComparison.OrdinalIgnoreCase)) &&
            trailer.AbsolutePath == "/watch" &&
            !string.IsNullOrWhiteSpace(trailer.Query) &&
            trailer.Query.Length <= 256)
        {
            parts.Add("Official trailer: " + trailer.AbsoluteUri);
        }

        return parts.Count == 0 ? null : string.Join(Environment.NewLine + Environment.NewLine, parts);
    }

    private static PersonInfo CreatePersonInfo(CatalogPerson person, int sortOrder)
    {
        var kindName = person.Role.Trim().ToLowerInvariant() switch
        {
            "director" => "Director",
            "producer" => "Producer",
            "writer" => "Writer",
            "composer" => "Composer",
            "cinematographer" => "DirectorOfPhotography",
            "editor" => "Editor",
            "production designer" => "ProductionDesigner",
            "actor" or "cast" => "Actor",
            _ => "Unknown"
        };
        // Enum.TryParse keeps this compatible with Jellyfin builds whose PersonKind enum may
        // not expose every specialised credit category. The source-provided Role is retained.
        var kind = Enum.TryParse<PersonKind>(kindName, ignoreCase: true, out var parsedKind)
            ? parsedKind
            : PersonKind.Actor;
        var stableValue = !string.IsNullOrWhiteSpace(person.ImdbId)
            ? person.ImdbId
            : $"{kind}:{person.Name.Trim().ToUpperInvariant()}";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(stableValue));
        var info = new PersonInfo
        {
            Id = new Guid(bytes.AsSpan(0, 16)),
            Name = person.Name,
            Role = person.Role,
            ImageUrl = person.ImageUrl,
            Type = kind,
            SortOrder = sortOrder
        };
        if (!string.IsNullOrWhiteSpace(person.ImdbId)) info.ProviderIds["Imdb"] = person.ImdbId;
        if (person.TmdbId.HasValue && person.TmdbId.Value > 0) info.ProviderIds["Tmdb"] = person.TmdbId.Value.ToString(CultureInfo.InvariantCulture);
        if (Uri.TryCreate(person.ProfileUrl, UriKind.Absolute, out var profileUri) &&
            profileUri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(profileUri.UserInfo))
        {
            info.ProviderIds["UniversalWebImporterPerson"] = profileUri.AbsoluteUri;
        }
        return info;
    }

    private static string BuildDataVersion()
    {
        var configuration = Plugin.Instance?.Configuration;
        var current = configuration?.Sources ?? new List<WebsiteSourceConfiguration>();
        var sourceFingerprint = string.Join("|", current
            .OrderBy(source => source.Slot)
            .Select(source => $"{source.Slot}:{source.Enabled}:{source.Name}:{source.Category}:{source.Format}:{source.Url}")) +
            $"|autorefresh:{configuration?.EnableAutoRefresh}|interval:{configuration?.ScanIntervalHours}|tmdb:{configuration?.EnableTmdbEnrichment}" +
            $"|tmdb-token:{(string.IsNullOrWhiteSpace(configuration?.TmdbReadAccessToken) ? string.Empty : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(configuration.TmdbReadAccessToken)).AsSpan(0, 8)))}";
        var sourceHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sourceFingerprint)).AsSpan(0, 8));
        var interval = Math.Clamp(configuration?.ScanIntervalHours ?? 24, 6, 168);
        var refreshBucket = configuration?.EnableAutoRefresh == true
            ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() / (interval * 60L * 60L)
            : 0L;
        return $"2-{sourceHash}-{refreshBucket.ToString(CultureInfo.InvariantCulture)}";
    }
}
