using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.UniversalWebImporter.Services;

/// <summary>
/// Reads simple public HTML catalogues where detail pages expose ordinary video/source tags or Schema.org VideoObject
/// contentUrl values. It never runs JavaScript or attempts to uncover protected/obfuscated player streams.
/// </summary>
public sealed class StaticHtmlCatalogueAdapter
{
    private const int MaxPageBytes = 2 * 1024 * 1024;
    private const int MaxDetailPages = 16;
    private const int MaxParallelRequests = 3;
    private static readonly Regex AnchorRegex = new("<a\\b(?<attrs>[^>]*)>(?<body>.*?)</a>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex MetaRegex = new("<meta\\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex ScriptRegex = new("<script\\b(?<attrs>[^>]*)>(?<body>.*?)</script>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex TagRegex = new("<[^>]+>", RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex AttributeRegex = new("(?<name>[a-zA-Z_:][-a-zA-Z0-9_:.]*)\\s*=\\s*(?:\"(?<double>[^\"]*)\"|'(?<single>[^']*)'|(?<bare>[^\\s>]+))", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private readonly HttpClient _httpClient;

    public StaticHtmlCatalogueAdapter(HttpClient httpClient) => _httpClient = httpClient;


    public async Task<IReadOnlyList<CatalogItem>> ReadAsync(
        Uri homeUri,
        string category,
        string sourceName,
        CancellationToken cancellationToken)
    {
        using var scanDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        scanDeadline.CancelAfter(TimeSpan.FromSeconds(90));
        var scanToken = scanDeadline.Token;
        await PublicHttpsAddress.ValidateAsync(homeUri.AbsoluteUri, scanToken).ConfigureAwait(false);
        var homeHtml = await FetchHtmlAsync(homeUri, scanToken).ConfigureAwait(false);
        var candidatePages = ExtractCandidatePages(homeUri, homeHtml)
            .Take(MaxDetailPages)
            .ToList();

        var results = new ConcurrentBag<CatalogItem>();
        foreach (var directItem in ExtractDirectMediaItems(homeUri, homeHtml, sourceName, category))
        {
            var safeDirectItem = await ValidateItemUrlsAsync(directItem, scanToken).ConfigureAwait(false);
            if (safeDirectItem is not null) results.Add(safeDirectItem);
        }

        // A configured URL may itself be a movie/detail page.
        var rootCandidate = BuildItem(homeUri, homeHtml, sourceName, sourceName, category);
        if (rootCandidate is not null)
        {
            var safeRoot = await ValidateItemUrlsAsync(rootCandidate, scanToken).ConfigureAwait(false);
            if (safeRoot is not null) results.Add(safeRoot);
        }

        using var semaphore = new SemaphoreSlim(MaxParallelRequests, MaxParallelRequests);
        var tasks = candidatePages.Select(async candidate =>
        {
            await semaphore.WaitAsync(scanToken).ConfigureAwait(false);
            try
            {
                var html = await FetchHtmlAsync(candidate.Uri, scanToken).ConfigureAwait(false);
                var item = BuildItem(candidate.Uri, html, sourceName, candidate.FallbackTitle, category);
                if (item is null) return;
                var safeItem = await ValidateItemUrlsAsync(item, scanToken).ConfigureAwait(false);
                if (safeItem is not null) results.Add(safeItem);
            }
            catch (Exception exception) when (exception is NotSupportedException or HttpRequestException or InvalidOperationException or ArgumentException)
            {
                // A navigation/category page, inaccessible page, or non-supported response is skipped.
            }
            catch (TaskCanceledException) when (!scanToken.IsCancellationRequested)
            {
                // Skip a detail page that times out; the rest of the catalogue can still be used.
            }
            finally
            {
                semaphore.Release();
            }
        });
        await Task.WhenAll(tasks).ConfigureAwait(false);

        return results
            .GroupBy(item => item.StableId, StringComparer.Ordinal)
            .Select(group => group.First())
            .Take(200)
            .ToArray();
    }

    private async Task<string> FetchHtmlAsync(Uri uri, CancellationToken cancellationToken)
    {
        var safeUri = await PublicHttpsAddress.ValidateAsync(uri.AbsoluteUri, cancellationToken).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, safeUri);
        request.Headers.UserAgent.ParseAdd("Jellyfin-Universal-Web-Importer");
        request.Headers.Accept.ParseAdd("text/html, application/xhtml+xml;q=0.9");
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if ((int)response.StatusCode >= 300 && (int)response.StatusCode < 400)
            throw new InvalidOperationException("The website redirected. Enter its final HTTPS URL directly.");
        response.EnsureSuccessStatusCode();
        var mediaType = response.Content.Headers.ContentType?.MediaType ?? string.Empty;
        if (!mediaType.Contains("html", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("The page is not a public HTML document.");
        if (response.Content.Headers.ContentLength is > MaxPageBytes)
            throw new InvalidOperationException("The HTML page exceeds the 2 MB safety limit.");

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (output.Length + read > MaxPageBytes)
                throw new InvalidOperationException("The HTML page exceeds the 2 MB safety limit.");
            await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        return Encoding.UTF8.GetString(output.ToArray()).TrimStart('\uFEFF');
    }


    private static IEnumerable<CatalogItem> ExtractDirectMediaItems(Uri homeUri, string html, string sourceName, string category)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in AnchorRegex.Matches(html))
        {
            var attributes = ReadAttributes(match.Groups["attrs"].Value);
            if (!attributes.TryGetValue("href", out var href) ||
                !TryDirectMedia(homeUri, href, null, out var mediaUri, out var container) ||
                !seen.Add(mediaUri.AbsoluteUri))
            {
                continue;
            }

            var title = attributes.GetValueOrDefault("title") ?? attributes.GetValueOrDefault("aria-label");
            if (string.IsNullOrWhiteSpace(title)) title = StripMarkup(match.Groups["body"].Value);
            if (string.IsNullOrWhiteSpace(title))
            {
                var imageTag = Regex.Match(match.Groups["body"].Value, "<img\\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                if (imageTag.Success) title = ReadAttributes(imageTag.Value).GetValueOrDefault("alt");
            }
            if (string.IsNullOrWhiteSpace(title)) title = Path.GetFileNameWithoutExtension(mediaUri.AbsolutePath);

            var imageUrl = attributes.GetValueOrDefault("data-poster") ?? attributes.GetValueOrDefault("data-thumbnail");
            if (string.IsNullOrWhiteSpace(imageUrl))
            {
                var imageTag = Regex.Match(match.Groups["body"].Value, "<img\\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                if (imageTag.Success) imageUrl = ReadAttributes(imageTag.Value).GetValueOrDefault("src");
            }
            Uri? image = null;
            if (!string.IsNullOrWhiteSpace(imageUrl)) image = ResolveUri(homeUri, imageUrl);
            var stableId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(mediaUri.AbsoluteUri))).ToLowerInvariant();
            yield return new CatalogItem(
                stableId,
                WebUtility.HtmlDecode(title.Trim()),
                null,
                null,
                image,
                mediaUri,
                container,
                null,
                category,
                sourceName,
                false,
                Array.Empty<CatalogPerson>(),
                Array.Empty<string>(),
                null,
                null,
                ExtractImdbId(mediaUri.AbsoluteUri),
                null);
        }
    }

    private static IEnumerable<(Uri Uri, string FallbackTitle)> ExtractCandidatePages(Uri homeUri, string html)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { homeUri.AbsoluteUri };
        foreach (Match match in AnchorRegex.Matches(html))
        {
            var attributes = ReadAttributes(match.Groups["attrs"].Value);
            if (!attributes.TryGetValue("href", out var href) || string.IsNullOrWhiteSpace(href)) continue;
            if (!Uri.TryCreate(homeUri, WebUtility.HtmlDecode(href), out var candidate) ||
                candidate.Scheme != Uri.UriSchemeHttps ||
                !string.IsNullOrEmpty(candidate.UserInfo) ||
                !candidate.Host.Equals(homeUri.Host, StringComparison.OrdinalIgnoreCase) ||
                candidate.Port != homeUri.Port)
            {
                continue;
            }

            if (!IsLikelyDetailPath(candidate.AbsolutePath) || !seen.Add(candidate.AbsoluteUri)) continue;
            var title = attributes.GetValueOrDefault("title") ?? attributes.GetValueOrDefault("aria-label");
            if (string.IsNullOrWhiteSpace(title))
            {
                title = StripMarkup(match.Groups["body"].Value);
            }
            if (string.IsNullOrWhiteSpace(title))
            {
                var imageMatch = Regex.Match(match.Groups["body"].Value, "<img\\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
                title = imageMatch.Success ? ReadAttributes(imageMatch.Value).GetValueOrDefault("alt") : null;
            }

            yield return (candidate, WebUtility.HtmlDecode(title ?? string.Empty).Trim());
        }
    }

    private static bool IsLikelyDetailPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path == "/") return false;
        var lower = path.ToLowerInvariant();
        string[] excluded = ["/login", "/register", "/search", "/category", "/categories", "/genre", "/tag/", "/page/", "/contact", "/about", "/privacy", "/terms"];
        return !excluded.Any(lower.Contains) && !Regex.IsMatch(lower, "\\.(?:jpg|jpeg|png|gif|webp|svg|css|js|pdf|zip|mp4|m3u8|ts)$", RegexOptions.CultureInvariant);
    }

    private static CatalogItem? BuildItem(Uri pageUri, string html, string sourceName, string fallbackTitle, string category)
    {
        var schemaObjects = ReadSchemaObjects(html).ToArray();
        // Prefer a TVEpisode object over a related TVSeries object when both are present.
        // Otherwise a page can accidentally be represented as the whole series rather than
        // the playable episode advertised by its direct media URL.
        JsonElement? tvEpisode = schemaObjects.Where(IsTvEpisode).Select(item => (JsonElement?)item).FirstOrDefault();
        JsonElement? movie = schemaObjects.Where(IsMovieLike).Select(item => (JsonElement?)item).FirstOrDefault();
        JsonElement? videoObject = schemaObjects.Where(IsVideoObject).Select(item => (JsonElement?)item).FirstOrDefault();
        JsonElement? metadata = tvEpisode.HasValue ? tvEpisode : movie.HasValue ? movie : videoObject;
        var media = FindDirectMedia(pageUri, html, videoObject ?? metadata);
        if (media is null) return null;

        var title = GetJsonText(metadata, "name") ?? GetMeta(html, "og:title") ?? GetMeta(html, "twitter:title") ?? fallbackTitle;
        if (string.IsNullOrWhiteSpace(title)) return null;
        var summary = GetJsonText(metadata, "description") ?? GetMeta(html, "og:description") ?? GetMeta(html, "description");
        var image = GetJsonUri(metadata, "image", pageUri) ?? GetJsonUri(metadata, "thumbnailUrl", pageUri) ?? ResolveUri(pageUri, GetMeta(html, "og:image") ?? GetMeta(html, "twitter:image"));
        var published = GetJsonText(metadata, "datePublished") ?? GetMeta(html, "article:published_time");
        var people = ReadJsonPeople(metadata, pageUri).ToArray();
        var genres = ReadJsonStrings(metadata, "genre").ToArray();
        var communityRating = NormalizeRating(GetJsonNumber(GetJsonProperty(metadata, "aggregateRating"), "ratingValue"));
        var imdbRating = NormalizeRating(ParseFloat(GetMeta(html, "imdb:rating") ?? GetMeta(html, "imdbRating")));
        var imdbId = ExtractImdbId(pageUri.AbsoluteUri) ??
            ExtractImdbId(GetJsonText(metadata, "url")) ??
            ExtractImdbId(GetJsonText(metadata, "identifier"));
        var stableId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pageUri.AbsoluteUri))).ToLowerInvariant();

        return new CatalogItem(
            stableId,
            WebUtility.HtmlDecode(title.Trim()),
            summary is null ? null : StripMarkup(WebUtility.HtmlDecode(summary)),
            pageUri,
            image,
            media.Value.Uri,
            media.Value.Container,
            DateTimeOffset.TryParse(published, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date) ? date : null,
            category,
            sourceName,
            false,
            people,
            genres,
            imdbRating,
            communityRating,
            imdbId,
            GetTrailerUri(metadata, pageUri),
            IsTvEpisode(metadata) ? GetJsonText(GetJsonProperty(metadata, "partOfSeries"), "name") : null,
            IsTvEpisode(metadata) ? GetJsonInteger(GetJsonProperty(metadata, "partOfSeason"), "seasonNumber") : null,
            IsTvEpisode(metadata) ? GetJsonInteger(metadata, "episodeNumber") : null);
    }

    private async Task<CatalogItem?> ValidateItemUrlsAsync(CatalogItem item, CancellationToken cancellationToken)
    {
        try
        {
            if (item.Media is null) return null;
            await PublicHttpsAddress.ValidateAsync(item.Media.AbsoluteUri, cancellationToken).ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
            return null;
        }
        var image = item.Image;
        if (image is not null)
        {
            try { await PublicHttpsAddress.ValidateAsync(image.AbsoluteUri, cancellationToken).ConfigureAwait(false); }
            catch (ArgumentException) { image = null; }
        }

        var people = new List<CatalogPerson>(item.People.Count);
        foreach (var originalPerson in item.People)
        {
            var person = originalPerson;
            if (Uri.TryCreate(person.ImageUrl, UriKind.Absolute, out var personImage) &&
                personImage.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(personImage.UserInfo))
            {
                try
                {
                    await PublicHttpsAddress.ValidateAsync(personImage.AbsoluteUri, cancellationToken).ConfigureAwait(false);
                }
                catch (ArgumentException)
                {
                    person = person with { ImageUrl = null };
                }
            }
            else if (person.ImageUrl is not null)
            {
                person = person with { ImageUrl = null };
            }

            if (Uri.TryCreate(person.ProfileUrl, UriKind.Absolute, out var profileUri) &&
                profileUri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(profileUri.UserInfo))
            {
                try
                {
                    await PublicHttpsAddress.ValidateAsync(profileUri.AbsoluteUri, cancellationToken).ConfigureAwait(false);
                }
                catch (ArgumentException)
                {
                    person = person with { ProfileUrl = null };
                }
            }
            else if (person.ProfileUrl is not null)
            {
                person = person with { ProfileUrl = null };
            }

            people.Add(person);
        }

        return item with { Image = image, People = people };
    }

    private static (Uri Uri, string Container)? FindDirectMedia(Uri baseUri, string html, JsonElement? videoObject)
    {
        var candidates = new List<(string? Url, string? Mime)>();
        foreach (Match match in Regex.Matches(html, "<(?:video|source)\\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Singleline))
        {
            var attrs = ReadAttributes(match.Value);
            candidates.Add((attrs.GetValueOrDefault("src"), attrs.GetValueOrDefault("type")));
        }
        if (videoObject.HasValue)
        {
            candidates.Add((GetJsonText(videoObject, "contentUrl"), GetJsonText(videoObject, "encodingFormat")));
        }

        foreach (var candidate in candidates)
        {
            if (TryDirectMedia(baseUri, candidate.Url, candidate.Mime, out var uri, out var container))
                return (uri, container);
        }
        return null;
    }

    private static bool TryDirectMedia(Uri baseUri, string? url, string? mime, out Uri uri, out string container)
    {
        uri = null!;
        container = string.Empty;
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(baseUri, WebUtility.HtmlDecode(url), out var candidate) ||
            candidate.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(candidate.UserInfo)) return false;

        var path = candidate.AbsolutePath;
        if (path.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
            mime?.StartsWith("video/mp4", StringComparison.OrdinalIgnoreCase) == true)
        {
            container = "mp4";
        }
        else if (path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                 mime?.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) == true)
        {
            container = "m3u8";
        }
        else
        {
            return false;
        }

        uri = candidate;
        return true;
    }

    private static IEnumerable<JsonElement> ReadSchemaObjects(string html)
    {
        foreach (Match match in ScriptRegex.Matches(html))
        {
            var attributes = ReadAttributes(match.Groups["attrs"].Value);
            if (!attributes.TryGetValue("type", out var type) || !type.Contains("ld+json", StringComparison.OrdinalIgnoreCase)) continue;
            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(match.Groups["body"].Value);
            }
            catch (JsonException)
            {
                // Ignore malformed JSON-LD blocks and keep parsing the rest of the document.
                continue;
            }

            using (document)
            {
                foreach (var node in EnumerateObjects(document.RootElement)) yield return node.Clone();
            }
        }
    }

    private static IEnumerable<JsonElement> EnumerateObjects(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            yield return element;
            foreach (var property in element.EnumerateObject())
            {
                foreach (var child in EnumerateObjects(property.Value)) yield return child;
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in element.EnumerateArray())
            {
                foreach (var node in EnumerateObjects(child)) yield return node;
            }
        }
    }

    private static bool IsMovieLike(JsonElement element)
    {
        var type = GetJsonProperty(element, "@type");
        return type.HasValue && (JsonValueContains(type.Value, "Movie") || JsonValueContains(type.Value, "TVEpisode") || JsonValueContains(type.Value, "TVSeries"));
    }

    private static bool IsTvEpisode(JsonElement element) =>
    GetJsonProperty(element, "@type") is { } type && JsonValueContains(type, "TVEpisode");

private static bool IsTvEpisode(JsonElement? element) =>
    element.HasValue && IsTvEpisode(element.Value);

    private static int? GetJsonInteger(JsonElement? element, string propertyName)
    {
        var value = GetJsonProperty(element, propertyName);
        if (!value.HasValue) return null;
        if (value.Value.ValueKind == JsonValueKind.Number && value.Value.TryGetInt32(out var number) && number >= 0) return number;
        return int.TryParse(value.Value.ValueKind == JsonValueKind.String ? value.Value.GetString() : null,
            NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0 ? parsed : null;
    }

    private static bool IsVideoObject(JsonElement element) =>
        GetJsonProperty(element, "@type") is { } type && JsonValueContains(type, "VideoObject");

    private static bool JsonValueContains(JsonElement value, string token) =>
        value.ValueKind == JsonValueKind.String && value.GetString()?.Contains(token, StringComparison.OrdinalIgnoreCase) == true ||
        value.ValueKind == JsonValueKind.Array && value.EnumerateArray().Any(item => JsonValueContains(item, token));

    private static JsonElement? GetJsonProperty(JsonElement? element, string propertyName)
    {
        if (!element.HasValue || element.Value.ValueKind != JsonValueKind.Object) return null;
        return element.Value.TryGetProperty(propertyName, out var value) ? value : null;
    }

    private static string? GetJsonText(JsonElement? element, string propertyName)
    {
        var value = GetJsonProperty(element, propertyName);
        if (!value.HasValue) return null;
        if (value.Value.ValueKind == JsonValueKind.String) return value.Value.GetString();
        if (value.Value.ValueKind == JsonValueKind.Object)
            return GetJsonText(value, "name") ?? GetJsonText(value, "url") ?? GetJsonText(value, "value");
        return null;
    }

    private static float? GetJsonNumber(JsonElement? element, string propertyName)
    {
        var value = GetJsonProperty(element, propertyName);
        if (!value.HasValue) return null;
        if (value.Value.ValueKind == JsonValueKind.Number && value.Value.TryGetSingle(out var number)) return number;
        return ParseFloat(value.Value.ValueKind == JsonValueKind.String ? value.Value.GetString() : null);
    }

    private static float? ParseFloat(string? value) =>
        float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result) ? result : null;

    // Jellyfin ratings are represented on a 0-10 scale. Ignore malformed, non-finite,
    // negative, or out-of-range source values instead of displaying misleading metadata.
    private static float? NormalizeRating(float? value) =>
        value.HasValue && float.IsFinite(value.Value) && value.Value >= 0f && value.Value <= 10f
            ? value
            : null;

    private static Uri? GetJsonUri(JsonElement? element, string propertyName, Uri? baseUri)
    {
        var value = GetJsonProperty(element, propertyName);
        if (!value.HasValue) return null;
        if (value.Value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.Value.EnumerateArray())
            {
                var result = ResolveUri(baseUri, item.ValueKind == JsonValueKind.String ? item.GetString() : GetJsonText(item, "url"));
                if (result is not null) return result;
            }
            return null;
        }
        var text = value.Value.ValueKind == JsonValueKind.String ? value.Value.GetString() : GetJsonText(value, "url");
        return ResolveUri(baseUri, text);
    }

    private static IEnumerable<string> ReadJsonStrings(JsonElement? element, string propertyName)
    {
        var value = GetJsonProperty(element, propertyName);
        if (!value.HasValue) yield break;
        if (value.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.Value.GetString()))
            yield return value.Value.GetString()!;
        else if (value.Value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.Value.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    yield return item.GetString()!;
            }
        }
    }

    private static IEnumerable<CatalogPerson> ReadJsonPeople(JsonElement? movie, Uri pageUri)
    {
        // Keep the source's declared credit type. Do not infer a person's job from their name or page layout.
        var roles = new[]
        {
            (Property: "actor", Role: "actor"),
            (Property: "director", Role: "director"),
            (Property: "producer", Role: "producer"),
            (Property: "creator", Role: "creator"),
            (Property: "author", Role: "writer"),
            (Property: "writer", Role: "writer"),
            (Property: "musicBy", Role: "composer"),
            (Property: "directorOfPhotography", Role: "cinematographer"),
            (Property: "editor", Role: "editor"),
            (Property: "productionDesigner", Role: "production designer"),
        };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var role in roles)
        {
            var value = GetJsonProperty(movie, role.Property);
            if (!value.HasValue) continue;
            JsonElement[] people = value.Value.ValueKind == JsonValueKind.Array
                ? value.Value.EnumerateArray().ToArray()
                : new[] { value.Value };
            foreach (var person in people)
            {
                var name = person.ValueKind == JsonValueKind.String ? person.GetString() : GetJsonText(person, "name");
                if (string.IsNullOrWhiteSpace(name)) continue;
                var image = person.ValueKind == JsonValueKind.Object
                    ? GetJsonUri(person, "image", pageUri)?.AbsoluteUri
                    : null;
                var sameAs = person.ValueKind == JsonValueKind.Object
                    ? ReadJsonStrings(person, "sameAs").Concat(ReadJsonStrings(person, "url"))
                    : Enumerable.Empty<string>();
                var identifiers = sameAs.ToArray();
                var imdbId = identifiers.Select(ExtractImdbPersonId).FirstOrDefault(id => id is not null);
                var profileUrl = identifiers
                    .Where(value => ExtractImdbPersonId(value) is null)
                    .Select(value => ResolveUri(pageUri, value)?.AbsoluteUri)
                    .FirstOrDefault(value => value is not null);
                var key = $"{role.Role}:{name.Trim()}:{imdbId}:{profileUrl}";
                if (seen.Add(key)) yield return new CatalogPerson(name.Trim(), role.Role, image, imdbId, profileUrl);
                if (seen.Count >= 60) yield break;
            }
        }
    }

    private static Uri? GetTrailerUri(JsonElement? movie, Uri pageUri)
    {
        var trailer = GetJsonProperty(movie, "trailer");
        if (!trailer.HasValue) return null;
        var raw = GetJsonText(trailer, "contentUrl") ?? GetJsonText(trailer, "url");
        return ResolveUri(pageUri, raw);
    }

    private static Uri? ResolveUri(Uri? baseUri, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!Uri.TryCreate(baseUri, WebUtility.HtmlDecode(value), out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo)) return null;
        return uri;
    }

    private static string? ExtractImdbPersonId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var match = Regex.Match(value, "nm[0-9]{7,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success ? match.Value.ToLowerInvariant() : null;
    }

    private static string? ExtractImdbId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var match = Regex.Match(value, "tt[0-9]{7,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success ? match.Value.ToLowerInvariant() : null;
    }

    private static string? GetMeta(string html, string key)
    {
        foreach (Match match in MetaRegex.Matches(html))
        {
            var attrs = ReadAttributes(match.Value);
            var candidate = attrs.GetValueOrDefault("property") ?? attrs.GetValueOrDefault("name") ?? attrs.GetValueOrDefault("itemprop");
            if (candidate?.Equals(key, StringComparison.OrdinalIgnoreCase) == true)
                return attrs.GetValueOrDefault("content");
        }
        return null;
    }

    private static Dictionary<string, string> ReadAttributes(string tag)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in AttributeRegex.Matches(tag))
        {
            var name = match.Groups["name"].Value;
            var value = match.Groups["double"].Success ? match.Groups["double"].Value
                : match.Groups["single"].Success ? match.Groups["single"].Value
                : match.Groups["bare"].Value;
            result[name] = WebUtility.HtmlDecode(value);
        }
        return result;
    }

    private static string StripMarkup(string value) => WebUtility.HtmlDecode(TagRegex.Replace(value, " ")).Trim();
}
