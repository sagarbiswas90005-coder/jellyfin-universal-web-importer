using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Jellyfin.Plugin.UniversalWebImporter.Services;

/// <summary>Optional, read-only TMDb metadata enrichment. Only exact title matches are accepted.</summary>
public sealed class TmdbMetadataAdapter
{
    private const string ApiRoot = "https://api.themoviedb.org/3/";
    private const string ImageRoot = "https://image.tmdb.org/t/p/w500";
    private static readonly ConcurrentDictionary<string, (CatalogItem Item, DateTimeOffset Expires)> Cache = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, (CatalogPerson Person, DateTimeOffset Expires)> PersonCache = new(StringComparer.Ordinal);
    private const int MaximumMovieCacheEntries = 2_000;
    private const int MaximumPersonCacheEntries = 5_000;
    private static readonly SemaphoreSlim RequestGate = new(3, 3);
    private readonly HttpClient _httpClient;

    public TmdbMetadataAdapter(HttpClient httpClient) => _httpClient = httpClient;


    public async Task<CatalogItem> EnrichAsync(CatalogItem item, string bearerToken, CancellationToken cancellationToken, string sourceCategory = "Movies")
    {
        if (item.IsLiveStream || string.IsNullOrWhiteSpace(item.Title) || string.IsNullOrWhiteSpace(bearerToken)) return item;
        var cacheKey = BuildCacheKey(item.StableId, bearerToken);
        if (Cache.TryGetValue(cacheKey, out var cached) && cached.Expires > DateTimeOffset.UtcNow) return Merge(item, cached.Item);

        try
        {
            var year = item.PublishedAt?.Year;
            // Anime catalogues can contain both films and series, so use TMDb's multi-search
            // and then select only exact-title movie/TV results. Ordinary movie sources stay movie-only.
            var isAnime = string.Equals(sourceCategory, "Anime", StringComparison.OrdinalIgnoreCase);
            var searchPath = isAnime
                ? $"search/multi?query={Uri.EscapeDataString(item.Title)}&include_adult=false"
                : $"search/movie?query={Uri.EscapeDataString(item.Title)}&include_adult=false";
            if (year.HasValue && !isAnime)
                searchPath += $"&year={year.Value.ToString(CultureInfo.InvariantCulture)}";
            using var search = await SendJsonAsync(searchPath, bearerToken, cancellationToken).ConfigureAwait(false);
            if (!search.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array) return item;

            JsonElement? match = null;
            var matchedMediaType = "movie";
            foreach (var candidate in results.EnumerateArray().Take(15))
            {
                var mediaType = ReadString(candidate, "media_type") ?? "movie";
                if (mediaType is not ("movie" or "tv")) continue;
                var candidateTitle = ReadString(candidate, "title") ?? ReadString(candidate, "original_title") ??
                    ReadString(candidate, "name") ?? ReadString(candidate, "original_name");
                if (!SameTitle(item.Title, candidateTitle)) continue;
                var release = ReadString(candidate, mediaType == "tv" ? "first_air_date" : "release_date");
                if (year.HasValue && mediaType == "movie" &&
    (!DateTime.TryParse(release, CultureInfo.InvariantCulture, DateTimeStyles.None, out var releaseDate) || releaseDate.Year != year.Value))
    continue;
                match = candidate;
                matchedMediaType = mediaType;
                break;
            }
            if (match is null || !match.Value.TryGetProperty("id", out var idElement) || !idElement.TryGetInt32(out var tmdbId) || tmdbId <= 0) return item;

            var detailsPath = matchedMediaType == "tv" ? $"tv/{tmdbId}?append_to_response=credits,videos,external_ids" :
                $"movie/{tmdbId}?append_to_response=credits,videos,external_ids";
            using var details = await SendJsonAsync(detailsPath, bearerToken, cancellationToken).ConfigureAwait(false);
            var root = details.RootElement;
            var title = ReadString(root, "title") ?? ReadString(root, "name");
            if (!SameTitle(item.Title, title)) return item;
            var detailDate = ReadString(root, matchedMediaType == "tv" ? "first_air_date" : "release_date");
            if (year.HasValue && matchedMediaType == "movie" &&
    DateTime.TryParse(detailDate, CultureInfo.InvariantCulture, DateTimeStyles.None, out var detailReleaseDate) &&
    detailReleaseDate.Year != year.Value)
    return item;

            var people = new List<CatalogPerson>(item.People);
            AddCredits(root, "credits", people);
            var poster = ReadString(root, "poster_path");
            var image = IsSafeImagePath(poster) ? new Uri(ImageRoot + poster) : null;
            var overview = ReadString(root, "overview");
            var rating = ReadRating(root, "vote_average");
            var imdbId = ReadString(root, "imdb_id");
            if (string.IsNullOrWhiteSpace(imdbId) && root.TryGetProperty("external_ids", out var externalIds))
                imdbId = ReadString(externalIds, "imdb_id");
            var releaseDateText = detailDate;
            var published = DateTimeOffset.TryParse(releaseDateText, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsedDate)
                ? parsedDate : item.PublishedAt;
            var trailer = ReadTrailer(root) ?? item.Trailer;

            var enriched = item with
            {
                Summary = FirstNonEmpty(item.Summary, overview),
                Image = item.Image ?? image,
                PublishedAt = published,
                People = people.GroupBy(PersonIdentity, StringComparer.Ordinal).Select(group => group.First()).ToArray(),
                Genres = item.Genres.Concat(ReadGenres(root)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                CommunityRating = item.CommunityRating ?? rating,
                ImdbId = item.ImdbId ?? NormalizeImdbId(imdbId),
                Trailer = trailer
            };
            Cache[cacheKey] = (enriched, DateTimeOffset.UtcNow.AddHours(12));
            TrimExpiredAndBounded(Cache, MaximumMovieCacheEntries);
            return enriched;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Respect Jellyfin's cancellation request; do not turn a cancelled browse into a successful partial response.
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or UriFormatException)
        {
            // Enrichment is optional: an unavailable service must never hide source catalogue entries.
            return item;
        }
    }

    /// <summary>Loads a person's biography and basic profile fields using a TMDb person ID.</summary>
    public async Task<CatalogPerson> EnrichPersonAsync(CatalogPerson person, string bearerToken, CancellationToken cancellationToken)
    {
        var tmdbId = person.TmdbId ?? ExtractTmdbPersonId(person.ProfileUrl);
        if (!tmdbId.HasValue || tmdbId.Value <= 0 || string.IsNullOrWhiteSpace(bearerToken)) return person;
        var personCacheKey = BuildCacheKey(tmdbId.Value.ToString(CultureInfo.InvariantCulture), bearerToken);
        if (PersonCache.TryGetValue(personCacheKey, out var cached) && cached.Expires > DateTimeOffset.UtcNow)
            return MergePerson(person, cached.Person);

        try
        {
            using var details = await SendJsonAsync($"person/{tmdbId.Value}?append_to_response=combined_credits", bearerToken, cancellationToken).ConfigureAwait(false);
            var root = details.RootElement;
            var name = ReadString(root, "name");
            if (!SameTitle(person.Name, name)) return person;

            DateOnly? birthday = null;
            if (DateOnly.TryParse(ReadString(root, "birthday"), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedBirthday))
                birthday = parsedBirthday;

            var profilePath = ReadString(root, "profile_path");
            var enriched = person with
            {
                ImageUrl = person.ImageUrl ?? (IsSafeImagePath(profilePath) ? ImageRoot + profilePath : null),
                Biography = FirstNonEmpty(person.Biography, ReadString(root, "biography")),
                Birthday = person.Birthday ?? birthday,
                PlaceOfBirth = FirstNonEmpty(person.PlaceOfBirth, ReadString(root, "place_of_birth")),
                KnownForDepartment = FirstNonEmpty(person.KnownForDepartment, ReadString(root, "known_for_department")),
                Filmography = person.Filmography ?? ReadPersonFilmography(root),
                TmdbId = tmdbId,
                ProfileUrl = person.ProfileUrl ?? $"https://www.themoviedb.org/person/{tmdbId.Value}"
            };
            PersonCache[personCacheKey] = (enriched, DateTimeOffset.UtcNow.AddHours(12));
            TrimExpiredAndBounded(PersonCache, MaximumPersonCacheEntries);
            return enriched;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or UriFormatException)
        {
            return person;
        }
    }

    private static CatalogPerson MergePerson(CatalogPerson source, CatalogPerson enriched) => source with
    {
        ImageUrl = source.ImageUrl ?? enriched.ImageUrl,
        Biography = FirstNonEmpty(source.Biography, enriched.Biography),
        Birthday = source.Birthday ?? enriched.Birthday,
        PlaceOfBirth = FirstNonEmpty(source.PlaceOfBirth, enriched.PlaceOfBirth),
        KnownForDepartment = FirstNonEmpty(source.KnownForDepartment, enriched.KnownForDepartment),
        Filmography = source.Filmography ?? enriched.Filmography,
        TmdbId = source.TmdbId ?? enriched.TmdbId,
        ProfileUrl = source.ProfileUrl ?? enriched.ProfileUrl
    };

    private static IReadOnlyList<string>? ReadPersonFilmography(JsonElement root)
    {
        if (!root.TryGetProperty("combined_credits", out var credits)) return null;
        var titles = new List<(string Title, string Date)>();
        foreach (var section in new[] { "cast", "crew" })
        {
            if (!credits.TryGetProperty(section, out var entries) || entries.ValueKind != JsonValueKind.Array) continue;
            foreach (var entry in entries.EnumerateArray())
            {
                var title = ReadString(entry, "title") ?? ReadString(entry, "name");
                if (string.IsNullOrWhiteSpace(title)) continue;
                var date = ReadString(entry, "release_date") ?? ReadString(entry, "first_air_date") ?? string.Empty;
                var media = ReadString(entry, "media_type");
                var year = date.Length >= 4 && int.TryParse(date.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedYear)
                    ? parsedYear.ToString(CultureInfo.InvariantCulture) : string.Empty;
                var label = string.IsNullOrWhiteSpace(year) ? title : $"{title} ({year})";
                if (string.Equals(media, "tv", StringComparison.OrdinalIgnoreCase)) label += " [TV]";
                titles.Add((label, date));
            }
        }
        var result = titles.GroupBy(item => item.Title, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(item => item.Date, StringComparer.Ordinal).First())
            .OrderByDescending(item => item.Date, StringComparer.Ordinal)
            .Take(30)
            .Select(item => item.Title)
            .ToArray();
        return result.Length == 0 ? null : result;
    }

    private static int? ExtractTmdbPersonId(string? profileUrl)
    {
        if (!Uri.TryCreate(profileUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !string.Equals(uri.Host, "www.themoviedb.org", StringComparison.OrdinalIgnoreCase)) return null;
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length == 2 && segments[0] == "person" && int.TryParse(segments[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0
            ? id : null;
    }

    private async Task<JsonDocument> SendJsonAsync(string relativePath, string token, CancellationToken cancellationToken)
    {
        if (relativePath.StartsWith('/') || relativePath.Contains("..", StringComparison.Ordinal))
            throw new InvalidOperationException("Invalid TMDb API path.");
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(ApiRoot), relativePath));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        await RequestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // Keep the concurrency slot until the response body has been consumed and parsed.
            // Releasing immediately after SendAsync only limits header acquisition, not active requests.
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if ((int)response.StatusCode is 401 or 403 or 429 || (int)response.StatusCode >= 500)
                throw new HttpRequestException($"TMDb returned HTTP {(int)response.StatusCode}.");
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is > 2_000_000) throw new InvalidOperationException("TMDb response is too large.");
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > 2_000_000) throw new InvalidOperationException("TMDb response is too large.");
                await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
            buffer.Position = 0;
            return await JsonDocument.ParseAsync(buffer, new JsonDocumentOptions { MaxDepth = 32 }, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            RequestGate.Release();
        }
    }

    private static void TrimExpiredAndBounded<TKey, TValue>(ConcurrentDictionary<TKey, (TValue Value, DateTimeOffset Expires)> cache, int maximumEntries)
        where TKey : notnull
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var entry in cache)
        {
            if (entry.Value.Expires <= now)
                cache.TryRemove(entry.Key, out _);
        }

        var excess = cache.Count - maximumEntries;
        if (excess <= 0) return;
        foreach (var entry in cache.OrderBy(pair => pair.Value.Expires).Take(excess))
            cache.TryRemove(entry.Key, out _);
    }

    private static void AddCredits(JsonElement root, string property, List<CatalogPerson> people)
    {
        if (!root.TryGetProperty(property, out var credits) || !credits.TryGetProperty("cast", out var cast) || cast.ValueKind != JsonValueKind.Array) return;
        foreach (var person in cast.EnumerateArray().Take(30))
        {
            AddPerson(person, "actor", people);
        }
        if (credits.TryGetProperty("crew", out var crew) && crew.ValueKind == JsonValueKind.Array)
        {
            foreach (var person in crew.EnumerateArray().Take(30))
            {
                var job = ReadString(person, "job");
                var role = job?.ToLowerInvariant() switch
                {
                    "director" => "director",
                    "writer" or "screenplay" or "story" => "writer",
                    "producer" or "executive producer" => "producer",
                    "original music composer" or "composer" => "composer",
                    "director of photography" => "cinematographer",
                    "film editor" or "editor" => "editor",
                    _ => string.Empty
                };
                if (role.Length > 0) AddPerson(person, role, people);
            }
        }
    }

    private static void AddPerson(JsonElement person, string role, List<CatalogPerson> people)
    {
        var name = ReadString(person, "name");
        if (string.IsNullOrWhiteSpace(name)) return;
        var profile = ReadString(person, "profile_path");
        var image = IsSafeImagePath(profile) ? ImageRoot + profile : null;
        var id = person.TryGetProperty("id", out var idElement) && idElement.TryGetInt32(out var numericId) ? numericId : 0;
        people.Add(new CatalogPerson(name, role, image, null, id > 0 ? $"https://www.themoviedb.org/person/{id}" : null, id > 0 ? id : null));
    }

    private static IEnumerable<string> ReadGenres(JsonElement root)
    {
        if (!root.TryGetProperty("genres", out var genres) || genres.ValueKind != JsonValueKind.Array) yield break;
        foreach (var genre in genres.EnumerateArray().Take(20))
        {
            var name = ReadString(genre, "name");
            if (!string.IsNullOrWhiteSpace(name) && name.Length <= 60) yield return name.Trim();
        }
    }

    private static Uri? ReadTrailer(JsonElement root)
    {
        if (!root.TryGetProperty("videos", out var videos) || !videos.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array) return null;
        foreach (var video in results.EnumerateArray())
        {
            if (!string.Equals(ReadString(video, "site"), "YouTube", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(ReadString(video, "type"), "Trailer", StringComparison.OrdinalIgnoreCase) ||
                !video.TryGetProperty("official", out var official) || official.ValueKind != JsonValueKind.True) continue;
            var key = ReadString(video, "key");
            if (!string.IsNullOrWhiteSpace(key) && key.Length <= 64 && key.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_'))
                return new Uri("https://www.youtube.com/watch?v=" + key);
        }
        return null;
    }

    private static float? ReadRating(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var value) || !value.TryGetSingle(out var rating) || rating < 0 || rating > 10) return null;
        return rating;
    }

    private static string? ReadString(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() : null;

    private static bool IsSafeImagePath(string? path) =>
        !string.IsNullOrWhiteSpace(path) && path.StartsWith("/", StringComparison.Ordinal) &&
        !path.StartsWith("//", StringComparison.Ordinal) && !path.Contains("..", StringComparison.Ordinal) && path.Length <= 300;

    private static bool SameTitle(string expected, string? actual) =>
        !string.IsNullOrWhiteSpace(actual) && NormalizeTitle(expected) == NormalizeTitle(actual);

    private static string NormalizeTitle(string value) =>
        new(value.Normalize().Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    private static string BuildCacheKey(string stableId, string bearerToken)
    {
        // Do not retain the credential itself in the cache key; scope cached results to the token identity.
        var tokenHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(bearerToken)));
        return stableId + ":" + tokenHash;
    }

    private static string PersonIdentity(CatalogPerson person) =>
        !string.IsNullOrWhiteSpace(person.ImdbId) ? "imdb:" + person.ImdbId :
        !string.IsNullOrWhiteSpace(person.ProfileUrl) ? "url:" + person.ProfileUrl : "name:" + person.Name.ToUpperInvariant();

    private static string? NormalizeImdbId(string? value) =>
        !string.IsNullOrWhiteSpace(value) && System.Text.RegularExpressions.Regex.IsMatch(value, "^tt[0-9]{7,10}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant)
            ? value : null;

    private static string? FirstNonEmpty(string? first, string? second) =>
        !string.IsNullOrWhiteSpace(first) ? first : second;

    private static CatalogItem Merge(CatalogItem source, CatalogItem enrichment) => source with
    {
        Summary = FirstNonEmpty(source.Summary, enrichment.Summary),
        Image = source.Image ?? enrichment.Image,
        PublishedAt = source.PublishedAt ?? enrichment.PublishedAt,
        People = source.People.Concat(enrichment.People).GroupBy(PersonIdentity, StringComparer.Ordinal).Select(group => group.First()).ToArray(),
        CommunityRating = source.CommunityRating ?? enrichment.CommunityRating,
        ImdbId = source.ImdbId ?? enrichment.ImdbId,
        Trailer = source.Trailer ?? enrichment.Trailer
    };
}
