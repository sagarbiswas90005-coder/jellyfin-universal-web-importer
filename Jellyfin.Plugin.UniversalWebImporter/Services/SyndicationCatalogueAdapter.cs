using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Jellyfin.Plugin.UniversalWebImporter.Services;

/// <summary>
/// Discovers RSS/Atom feeds advertised by a public HTTPS website and reads entries with a direct MP4 enclosure.
/// It does not execute JavaScript, scrape player pages, or bypass access controls.
/// </summary>
public sealed class SyndicationCatalogueAdapter : ICatalogueAdapter
{
    private const int MaxDocumentBytes = 2 * 1024 * 1024;
    private const int MaxItems = 200;
    private static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";
    private static readonly XNamespace MediaRss = "http://search.yahoo.com/mrss/";
    private static readonly Regex FeedLinkRegex = new(
        "<link\\b(?=[^>]*\\brel\\s*=\\s*['\"](?:alternate|ALTERNATE)['\"])(?=[^>]*\\btype\\s*=\\s*['\"](?:application/rss\\+xml|application/atom\\+xml|application/xml)[^'\"]*['\"])[^>]*\\bhref\\s*=\\s*['\"](?<href>[^'\"]+)['\"][^>]*>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private readonly HttpClient _httpClient;

    public SyndicationCatalogueAdapter(HttpClient httpClient) => _httpClient = httpClient;


    public async Task<IReadOnlyList<CatalogItem>> ReadAsync(
        Uri catalogueUri,
        string category,
        string sourceName,
        CancellationToken cancellationToken)
    {
        var firstDocument = await FetchTextAsync(catalogueUri, cancellationToken).ConfigureAwait(false);
        string xmlText;
        Uri feedUri;

        if (IsXml(firstDocument.ContentType, firstDocument.Body))
        {
            xmlText = firstDocument.Body;
            feedUri = catalogueUri;
        }
        else if (firstDocument.ContentType.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) ||
                 firstDocument.Body.Contains("<html", StringComparison.OrdinalIgnoreCase) ||
                 firstDocument.Body.Contains("<head", StringComparison.OrdinalIgnoreCase))
        {
            var match = FeedLinkRegex.Match(firstDocument.Body);
            if (!match.Success || !Uri.TryCreate(catalogueUri, WebUtility.HtmlDecode(match.Groups["href"].Value), out var discoveredFeedUri))
            {
                throw new NotSupportedException("This website does not advertise an RSS or Atom feed.");
            }

            feedUri = await PublicHttpsAddress.ValidateAsync(discoveredFeedUri.AbsoluteUri, cancellationToken).ConfigureAwait(false);
            var feedDocument = await FetchTextAsync(feedUri, cancellationToken).ConfigureAwait(false);
            if (!IsXml(feedDocument.ContentType, feedDocument.Body))
            {
                throw new InvalidOperationException("The discovered feed URL did not return an XML RSS/Atom document.");
            }

            xmlText = feedDocument.Body;
        }
        else
        {
            throw new NotSupportedException("The URL is not an RSS/Atom feed and does not advertise one.");
        }

        using var stringReader = new StringReader(xmlText);
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxDocumentBytes,
            IgnoreComments = true
        };
        using var reader = XmlReader.Create(stringReader, settings);
        var document = XDocument.Load(reader);
        var entries = document.Descendants("item").Select(x => new FeedEntry(
                GetText(x.Element("title")),
                GetText(x.Element("description")),
                GetText(x.Element("guid")) ?? GetText(x.Element("link")),
                GetText(x.Element("link")),
                GetText(x.Element("pubDate")),
                GetAttribute(x.Element("enclosure"), "url") ?? GetAttribute(x.Element(MediaRss + "content"), "url"),
                GetAttribute(x.Element("enclosure"), "type") ?? GetAttribute(x.Element(MediaRss + "content"), "type"),
                GetAttribute(x.Element(MediaRss + "thumbnail"), "url"),
                ReadCredits(x),
                ReadGenres(x),
                ReadImdbRating(x),
                ReadCommunityRating(x)))
            .Concat(document.Descendants(Atom + "entry").Select(x => new FeedEntry(
                GetText(x.Element(Atom + "title")),
                GetText(x.Element(Atom + "summary")) ?? GetText(x.Element(Atom + "content")),
                GetText(x.Element(Atom + "id")),
                GetAttribute(x.Elements(Atom + "link").FirstOrDefault(e => (string?)e.Attribute("rel") != "enclosure"), "href"),
                GetText(x.Element(Atom + "published")) ?? GetText(x.Element(Atom + "updated")),
                GetAttribute(x.Elements(Atom + "link").FirstOrDefault(e => (string?)e.Attribute("rel") == "enclosure"), "href"),
                GetAttribute(x.Elements(Atom + "link").FirstOrDefault(e => (string?)e.Attribute("rel") == "enclosure"), "type"),
                GetAttribute(x.Element(MediaRss + "thumbnail"), "url"),
                ReadCredits(x),
                ReadGenres(x),
                ReadImdbRating(x),
                ReadCommunityRating(x))));

        var result = new List<CatalogItem>();
        var seenItems = new HashSet<string>(StringComparer.Ordinal);
        var validatedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries.Take(MaxItems))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(entry.Title))
            {
                continue;
            }

            var hasDirectMedia = TryPublicMedia(entry.EnclosureUrl, entry.EnclosureType, feedUri, out var mediaUri, out var container);
            var pageUri = ResolveHttps(entry.ItemUrl, feedUri);
            // Metadata-only RSS/Atom entries are valid catalogue items when they link to a source page.
            // Only expose playback when the feed provides a supported, public direct media enclosure.
            if (!hasDirectMedia && pageUri is null)
            {
                continue;
            }

            if (hasDirectMedia && validatedHosts.Add(mediaUri.DnsSafeHost))
            {
                await PublicHttpsAddress.ValidateAsync(mediaUri.AbsoluteUri, cancellationToken).ConfigureAwait(false);
            }

            var imageUri = ResolveHttps(entry.ImageUrl, feedUri);
            if (imageUri is not null && !string.IsNullOrEmpty(imageUri.UserInfo)) imageUri = null;
            if (imageUri is not null && validatedHosts.Add(imageUri.DnsSafeHost))
            {
                try
                {
                    await PublicHttpsAddress.ValidateAsync(imageUri.AbsoluteUri, cancellationToken).ConfigureAwait(false);
                }
                catch (ArgumentException)
                {
                    imageUri = null;
                }
            }

            var stableSource = !string.IsNullOrWhiteSpace(entry.StableId)
                ? entry.StableId
                : pageUri?.AbsoluteUri ?? mediaUri.AbsoluteUri;
            var stableId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stableSource))).ToLowerInvariant();
            if (!seenItems.Add(stableId)) continue;

            var people = new List<CatalogPerson>(entry.People.Count);
            foreach (var person in entry.People)
            {
                var personImage = ResolveHttps(person.ImageUrl, feedUri);
                if (personImage is not null && validatedHosts.Add(personImage.DnsSafeHost))
                {
                    try
                    {
                        await PublicHttpsAddress.ValidateAsync(personImage.AbsoluteUri, cancellationToken).ConfigureAwait(false);
                    }
                    catch (ArgumentException)
                    {
                        personImage = null;
                    }
                }
                var profileUri = ResolveHttps(person.ProfileUrl, feedUri);
                if (profileUri is not null && validatedHosts.Add(profileUri.DnsSafeHost))
                {
                    try
                    {
                        await PublicHttpsAddress.ValidateAsync(profileUri.AbsoluteUri, cancellationToken).ConfigureAwait(false);
                    }
                    catch (ArgumentException)
                    {
                        profileUri = null;
                    }
                }
                people.Add(person with { ImageUrl = personImage?.AbsoluteUri, ProfileUrl = profileUri?.AbsoluteUri });
            }

            result.Add(new CatalogItem(
                stableId,
                WebUtility.HtmlDecode(entry.Title.Trim()),
                entry.Summary is null ? null : StripMarkup(WebUtility.HtmlDecode(entry.Summary.Trim())),
                pageUri,
                imageUri,
                hasDirectMedia ? mediaUri : null,
                hasDirectMedia ? container : string.Empty,
                DateTimeOffset.TryParse(entry.PublishedAt, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal, out var date) ? date : null,
                category,
                sourceName,
                false,
                people,
                entry.Genres,
                entry.ImdbRating,
                entry.CommunityRating,
                ExtractImdbId(entry.StableId) ?? ExtractImdbId(entry.ItemUrl),
                null));
        }

        return result;
    }

    private async Task<(string ContentType, string Body)> FetchTextAsync(Uri uri, CancellationToken cancellationToken)
    {
        var safeUri = await PublicHttpsAddress.ValidateAsync(uri.AbsoluteUri, cancellationToken).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, safeUri);
        request.Headers.UserAgent.ParseAdd("Jellyfin-Universal-Web-Importer");
        request.Headers.Accept.ParseAdd("application/rss+xml, application/atom+xml, application/xml, text/xml, text/html;q=0.8");
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if ((int)response.StatusCode >= 300 && (int)response.StatusCode < 400)
        {
            throw new InvalidOperationException("The website redirected. Enter its final HTTPS URL directly.");
        }
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > MaxDocumentBytes)
        {
            throw new InvalidOperationException("The website document exceeds the 2 MB safety limit.");
        }

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var bounded = new MemoryStream();
        var buffer = new byte[8192];
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (bounded.Length + read > MaxDocumentBytes)
            {
                throw new InvalidOperationException("The website document exceeds the 2 MB safety limit.");
            }
            await bounded.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
        var body = Encoding.UTF8.GetString(bounded.ToArray());
        return (response.Content.Headers.ContentType?.MediaType ?? string.Empty, body);
    }

    private static bool IsXml(string contentType, string body) =>
        contentType.Contains("xml", StringComparison.OrdinalIgnoreCase) ||
        body.TrimStart().StartsWith("<?xml", StringComparison.OrdinalIgnoreCase) ||
        body.TrimStart().StartsWith("<rss", StringComparison.OrdinalIgnoreCase) ||
        body.TrimStart().StartsWith("<feed", StringComparison.OrdinalIgnoreCase);

    private static bool TryPublicMedia(string? url, string? contentType, Uri baseUri, out Uri mediaUri, out string container)
    {
        mediaUri = null!;
        container = string.Empty;
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(baseUri, url, out var candidate) ||
            candidate.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(candidate.UserInfo))
        {
            return false;
        }

        if (candidate.AbsolutePath.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ||
            contentType?.StartsWith("video/mp4", StringComparison.OrdinalIgnoreCase) == true)
        {
            container = "mp4";
        }
        else if (candidate.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) ||
                 contentType?.Contains("mpegurl", StringComparison.OrdinalIgnoreCase) == true)
        {
            container = "m3u8";
        }
        else
        {
            return false;
        }

        mediaUri = candidate;
        return true;
    }

    private static Uri? ResolveHttps(string? value, Uri baseUri)
    {
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(baseUri, value, out var uri)) return null;
        return uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo) ? uri : null;
    }

    private static string? GetText(XElement? element) => element?.Value;
    private static string? GetAttribute(XElement? element, string name) => (string?)element?.Attribute(name);

    private static IReadOnlyList<CatalogPerson> ReadCredits(XElement element) => element
        .Elements(MediaRss + "credit")
        .Select(credit => new CatalogPerson(
            credit.Value.Trim(),
            GetAttribute(credit, "role") ?? string.Empty,
            GetAttribute(credit, "image"),
            ExtractImdbId(GetAttribute(credit, "url") ?? GetAttribute(credit, "id")),
            GetAttribute(credit, "url")))
        .Where(person => !string.IsNullOrWhiteSpace(person.Name) &&
            (person.Role.Equals("actor", StringComparison.OrdinalIgnoreCase) ||
             person.Role.Equals("cast", StringComparison.OrdinalIgnoreCase) ||
             person.Role.Equals("director", StringComparison.OrdinalIgnoreCase) ||
             person.Role.Equals("producer", StringComparison.OrdinalIgnoreCase) ||
             person.Role.Equals("writer", StringComparison.OrdinalIgnoreCase) ||
             person.Role.Equals("composer", StringComparison.OrdinalIgnoreCase) ||
             person.Role.Equals("cinematographer", StringComparison.OrdinalIgnoreCase) ||
             person.Role.Equals("editor", StringComparison.OrdinalIgnoreCase) ||
             person.Role.Equals("creator", StringComparison.OrdinalIgnoreCase)))
        .Take(40)
        .ToArray();

    private static IReadOnlyList<string> ReadGenres(XElement element) => element
        .Elements("category")
        .Concat(element.Elements(Atom + "category"))
        .Concat(element.Elements(MediaRss + "category"))
        .Select(category => GetAttribute(category, "term") ?? category.Value.Trim())
        .Where(value => !string.IsNullOrWhiteSpace(value))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .Take(20)
        .ToArray();

    private static float? ReadImdbRating(XElement element)
    {
        var rating = element.Element(MediaRss + "rating");
        var scheme = GetAttribute(rating, "scheme") ?? string.Empty;
        return scheme.Contains("imdb", StringComparison.OrdinalIgnoreCase) &&
               float.TryParse(rating?.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    private static float? ReadCommunityRating(XElement element)
    {
        var rating = element.Element(MediaRss + "rating");
        return float.TryParse(rating?.Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    private static string? ExtractImdbId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var match = Regex.Match(value, "tt[0-9]{7,}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return match.Success ? match.Value.ToLowerInvariant() : null;
    }

    private static string StripMarkup(string value) => Regex.Replace(value, "<[^>]+>", " ", RegexOptions.CultureInvariant).Trim();

    private sealed record FeedEntry(
        string? Title,
        string? Summary,
        string? StableId,
        string? ItemUrl,
        string? PublishedAt,
        string? EnclosureUrl,
        string? EnclosureType,
        string? ImageUrl,
        IReadOnlyList<CatalogPerson> People,
        IReadOnlyList<string> Genres,
        float? ImdbRating,
        float? CommunityRating);
}
