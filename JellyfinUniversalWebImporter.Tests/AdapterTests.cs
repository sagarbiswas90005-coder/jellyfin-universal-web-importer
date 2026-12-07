using System.Net;
using System.Net.Http.Headers;
using Jellyfin.Plugin.UniversalWebImporter.Configuration;
using Jellyfin.Plugin.UniversalWebImporter.Services;
using Xunit;

namespace Jellyfin.Plugin.UniversalWebImporter.Tests;

public sealed class AdapterTests
{
    [Fact]
    public void Normalize_AlwaysProducesFiveSafeSlots()
    {
        var configuration = new PluginConfiguration
        {
            ScanIntervalHours = 7,
            Sources =
            [
                new WebsiteSourceConfiguration { Slot = 1, Name = "My site", Url = "http://example.com", Category = "Movies", Enabled = true },
                new WebsiteSourceConfiguration { Slot = 2, Name = "Anime", Url = "https://example.com/feed", Category = "Anime", Enabled = true }
            ]
        };

        configuration.Normalize();

        Assert.Equal(5, configuration.Sources.Count);
        Assert.False(configuration.Sources[0].Enabled);
        Assert.Equal(string.Empty, configuration.Sources[0].Url);
        Assert.True(configuration.Sources[1].Enabled);
        Assert.Equal("Anime", configuration.Sources[1].Category);
        Assert.Equal(24, configuration.ScanIntervalHours);
    }

    [Fact]
    public void Normalize_MigratesLegacyV03SourceFieldsAndLiveTvCategory()
    {
        var configuration = new PluginConfiguration
        {
            // Simulate a deserializer appending old entries after a constructor's five default slots.
            Sources =
            [
                new WebsiteSourceConfiguration { Slot = 1, Name = "Website 1", Category = "Movies", Format = "Auto" },
                new WebsiteSourceConfiguration { Slot = 2, Name = "Website 2", Category = "Movies", Format = "Auto" },
                new WebsiteSourceConfiguration { Slot = 3, Name = "Website 3", Category = "Movies", Format = "Auto" },
                new WebsiteSourceConfiguration { Slot = 4, Name = "Website 4", Category = "Movies", Format = "Auto" },
                new WebsiteSourceConfiguration { Slot = 5, Name = "Website 5", Category = "Movies", Format = "Auto" },
                new WebsiteSourceConfiguration
                {
                    Name = "Business Standard Entertainment",
                    Url = "https://www.business-standard.com/rss/entertainment-193.rss",
                    Category = "Live TV",
                    Format = "M3U",
                    Enabled = true
                },
                new WebsiteSourceConfiguration { Name = "Source 2", Category = "Movies", Format = "Auto" },
                new WebsiteSourceConfiguration { Name = "Source 3", Category = "Movies", Format = "Auto" },
                new WebsiteSourceConfiguration { Name = "Source 4", Category = "Movies", Format = "Auto" },
                new WebsiteSourceConfiguration { Name = "Source 5", Category = "Movies", Format = "Auto" }
            ]
        };

        configuration.Normalize();

        var migrated = configuration.Sources[0];
        Assert.Equal(1, migrated.Slot);
        Assert.Equal("Business Standard Entertainment", migrated.Name);
        Assert.Equal("https://www.business-standard.com/rss/entertainment-193.rss", migrated.Url);
        Assert.Equal("LiveTV", migrated.Category);
        Assert.Equal("M3U", migrated.Format);
        Assert.True(migrated.Enabled);
        Assert.Equal(5, configuration.Sources.Count);
    }

    [Fact]
    public void Normalize_MigratesLegacyV03FiveItemList()
    {
        var configuration = new PluginConfiguration
        {
            Sources =
            [
                new WebsiteSourceConfiguration { Name = "Business Standard Entertainment", Url = "https://www.business-standard.com/rss/entertainment-193.rss", Category = "Movies", Format = "RSS", Enabled = true },
                new WebsiteSourceConfiguration { Name = "Source 2", Category = "Movies", Format = "Auto" },
                new WebsiteSourceConfiguration { Name = "Source 3", Category = "Movies", Format = "Auto" },
                new WebsiteSourceConfiguration { Name = "Source 4", Category = "Movies", Format = "Auto" },
                new WebsiteSourceConfiguration { Name = "Source 5", Category = "Movies", Format = "Auto" }
            ]
        };

        configuration.Normalize();

        Assert.Equal("Business Standard Entertainment", configuration.Sources[0].Name);
        Assert.Equal("https://www.business-standard.com/rss/entertainment-193.rss", configuration.Sources[0].Url);
        Assert.Equal("RSS", configuration.Sources[0].Format);
        Assert.True(configuration.Sources[0].Enabled);
        Assert.Equal(5, configuration.Sources.Count);
    }

    [Fact]
    public async Task PublicHttpsAddress_RejectsLoopback()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            PublicHttpsAddress.ValidateAsync("https://127.0.0.1/private", CancellationToken.None));
    }

    [Fact]
    public async Task PublicHttpsAddress_RejectsPrivateAndDocumentationAddresses()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            PublicHttpsAddress.ValidateAsync("https://10.0.0.8/private", CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            PublicHttpsAddress.ValidateAsync("https://[2001:db8::1]/documentation", CancellationToken.None));
    }

    [Fact]
    public async Task M3uAdapter_ParsesPublicLiveChannel()
    {
        const string playlist = """
            #EXTM3U
            #EXTINF:-1 tvg-id="news.one" tvg-name="News One" group-title="News" tvg-logo="https://1.1.1.1/news.png",News One HD
            https://1.1.1.1/live.m3u8
            """;
        using var client = new HttpClient(new StaticResponseHandler(playlist, "audio/x-mpegurl"));
        var adapter = new M3uPlaylistAdapter(client);

        var items = await adapter.ReadAsync(
            new Uri("https://8.8.8.8/list.m3u"), "Test IPTV", CancellationToken.None);

        var item = Assert.Single(items);
        Assert.Equal("News One HD", item.Title);
        Assert.Equal("m3u8", item.Container);
        Assert.True(item.IsLiveStream);
        Assert.Equal("News", item.Summary);
    }

    [Fact]
    public async Task SyndicationAdapter_ParsesMp4AndMediaRssCredits()
    {
        const string feed = """
            <?xml version="1.0" encoding="utf-8"?>
            <rss version="2.0" xmlns:media="http://search.yahoo.com/mrss/">
              <channel>
                <item>
                  <title>Sample Film</title>
                  <description>A sample description</description>
                  <guid>https://www.imdb.com/title/tt1234567/</guid>
                  <link>https://8.8.8.8/film/sample</link>
                  <enclosure url="https://1.1.1.1/sample.mp4" type="video/mp4" />
                  <media:credit role="director">A Director</media:credit>
                  <media:credit role="actor" url="https://8.8.8.8/people/an-actor">An Actor</media:credit>
                  <media:credit role="writer">A Writer</media:credit>
                  <media:credit role="composer">A Composer</media:credit>
                  <media:rating scheme="https://www.imdb.com/">7.8</media:rating>
                </item>
              </channel>
            </rss>
            """;
        using var client = new HttpClient(new StaticResponseHandler(feed, "application/rss+xml"));
        var adapter = new SyndicationCatalogueAdapter(client);

        var items = await adapter.ReadAsync(
            new Uri("https://8.8.8.8/feed.xml"), "Movies", "Test Movies", CancellationToken.None);

        var item = Assert.Single(items);
        Assert.Equal("Sample Film", item.Title);
        Assert.Equal("mp4", item.Container);
        Assert.Equal("tt1234567", item.ImdbId);
        Assert.Equal(7.8f, item.ImdbRating);
        Assert.Contains(item.People, person => person.Role == "director" && person.Name == "A Director");
        Assert.Contains(item.People, person => person.Role == "actor" && person.Name == "An Actor" &&
            person.ProfileUrl == "https://8.8.8.8/people/an-actor");
        Assert.Contains(item.People, person => person.Role == "writer" && person.Name == "A Writer");
        Assert.Contains(item.People, person => person.Role == "composer" && person.Name == "A Composer");
    }

    [Fact]
    public async Task SyndicationAdapter_ImportsMetadataOnlyFeedEntriesWithSourceLinks()
    {
        const string feed = """
            <rss version="2.0"><channel><item>
              <title>Entertainment article</title>
              <description>Article summary</description>
              <link>https://8.8.8.8/entertainment/article</link>
              <pubDate>Mon, 07 Dec 2026 12:00:00 GMT</pubDate>
            </item></channel></rss>
            """;
        using var client = new HttpClient(new StaticResponseHandler(feed, "application/rss+xml"));
        var adapter = new SyndicationCatalogueAdapter(client);

        var item = Assert.Single(await adapter.ReadAsync(
            new Uri("https://8.8.8.8/feed.xml"), "Movies", "Test source", CancellationToken.None));

        Assert.Equal("Entertainment article", item.Title);
        Assert.Equal("Article summary", item.Summary);
        Assert.Equal("https://8.8.8.8/entertainment/article", item.ItemPage?.AbsoluteUri);
        Assert.Null(item.Media);
    }

    [Fact]
    public async Task SyndicationAdapter_AcceptsDirectHlsEnclosure()
    {
        const string feed = """
            <rss version="2.0"><channel><item>
              <title>Live event</title>
              <enclosure url="https://1.1.1.1/event.m3u8" type="application/vnd.apple.mpegurl" />
            </item></channel></rss>
            """;
        using var client = new HttpClient(new StaticResponseHandler(feed, "application/rss+xml"));
        var adapter = new SyndicationCatalogueAdapter(client);

        var item = Assert.Single(await adapter.ReadAsync(
            new Uri("https://8.8.8.8/feed.xml"), "Movies", "Test source", CancellationToken.None));

        Assert.Equal("m3u8", item.Container);
        Assert.EndsWith("event.m3u8", item.Media!.AbsoluteUri);
    }

    [Fact]
    public async Task HtmlAdapter_UsesVideoObjectWhenMovieTypeIsAbsent()
    {
        const string html = """
            <html><head><script type="application/ld+json">
            {"@context":"https://schema.org","@type":"VideoObject","name":"Video title",
             "description":"Video description","contentUrl":"https://1.1.1.1/video.mp4",
             "thumbnailUrl":"https://1.1.1.1/poster.jpg"}
            </script></head><body></body></html>
            """;
        using var client = new HttpClient(new StaticResponseHandler(html, "text/html"));
        var adapter = new StaticHtmlCatalogueAdapter(client);

        var item = Assert.Single(await adapter.ReadAsync(
            new Uri("https://8.8.8.8/video-page"), "Movies", "Test source", CancellationToken.None));

        Assert.Equal("Video title", item.Title);
        Assert.Equal("Video description", item.Summary);
        Assert.Equal("mp4", item.Container);
        Assert.NotNull(item.Image);
    }

    [Fact]
    public async Task HtmlAdapter_ExtractsTvEpisodeMetadataAndPrefersEpisodeOverSeries()
    {
        const string html = """
            <html><head><script type="application/ld+json">
            {"@context":"https://schema.org","@graph":[
              {"@type":"TVSeries","name":"Example Series"},
              {"@type":"TVEpisode","name":"The First Test","episodeNumber":3,
               "partOfSeason":{"@type":"TVSeason","seasonNumber":2},
               "partOfSeries":{"@type":"TVSeries","name":"Example Series"},
               "description":"Episode description","contentUrl":"https://1.1.1.1/episode.mp4"}
            ]}
            </script></head><body></body></html>
            """;
        using var client = new HttpClient(new StaticResponseHandler(html, "text/html"));
        var adapter = new StaticHtmlCatalogueAdapter(client);

        var item = Assert.Single(await adapter.ReadAsync(
            new Uri("https://8.8.8.8/episode-page"), "Anime", "Test source", CancellationToken.None));

        Assert.Equal("The First Test", item.Title);
        Assert.Equal("Example Series", item.SeriesTitle);
        Assert.Equal(2, item.SeasonNumber);
        Assert.Equal(3, item.EpisodeNumber);
        Assert.Equal("Episode description", item.Summary);
    }

    [Fact]
    public async Task HtmlAdapter_ExtractsExtendedSchemaCrewCredits()
    {
        const string html = """
            <html><head><script type="application/ld+json">
            {"@context":"https://schema.org","@type":"Movie","name":"Crew test",
             "actor":{"@type":"Person","name":"Lead Actor","sameAs":["https://www.imdb.com/name/nm1234567/","https://8.8.8.8/people/lead-actor"]},
             "writer":[{"@type":"Person","name":"Screen Writer"}],
             "musicBy":{"@type":"Person","name":"Composer"},
             "directorOfPhotography":{"@type":"Person","name":"Cinematographer"},
             "editor":{"@type":"Person","name":"Film Editor"}}
            </script></head><body><video src="https://1.1.1.1/crew.mp4"></video></body></html>
            """;
        using var client = new HttpClient(new StaticResponseHandler(html, "text/html"));
        var adapter = new StaticHtmlCatalogueAdapter(client);

        var item = Assert.Single(await adapter.ReadAsync(
            new Uri("https://8.8.8.8/crew-page"), "Movies", "Test source", CancellationToken.None));

        Assert.Contains(item.People, person => person.Name == "Lead Actor" && person.Role == "actor" &&
            person.ImdbId == "nm1234567" && person.ProfileUrl == "https://8.8.8.8/people/lead-actor");
        Assert.Contains(item.People, person => person.Name == "Screen Writer" && person.Role == "writer");
        Assert.Contains(item.People, person => person.Name == "Composer" && person.Role == "composer");
        Assert.Contains(item.People, person => person.Name == "Cinematographer" && person.Role == "cinematographer");
        Assert.Contains(item.People, person => person.Name == "Film Editor" && person.Role == "editor");
    }

    [Fact]
    public async Task HtmlAdapter_DropsPrivatePersonProfileUrls()
    {
        const string html = """
            <html><head><script type="application/ld+json">
            {"@context":"https://schema.org","@type":"Movie","name":"Private profile test",
             "actor":{"@type":"Person","name":"Actor","url":"https://10.0.0.5/private-profile"}}
            </script></head><body><video src="https://1.1.1.1/private-profile-test.mp4"></video></body></html>
            """;
        using var client = new HttpClient(new StaticResponseHandler(html, "text/html"));
        var adapter = new StaticHtmlCatalogueAdapter(client);

        var item = Assert.Single(await adapter.ReadAsync(
            new Uri("https://8.8.8.8/private-profile-test"), "Movies", "Test source", CancellationToken.None));

        var person = Assert.Single(item.People);
        Assert.Equal("Actor", person.Name);
        Assert.Null(person.ProfileUrl);
    }

    [Fact]
    public async Task HtmlAdapter_UsesStaticVideoAndSchemaMetadata()
    {
        const string home = "<html><body><a href=\"/movie/sample\">Sample Movie</a></body></html>";
        const string detail = """
            <html><head>
              <meta property="og:image" content="https://1.1.1.1/poster.jpg" />
              <script type="application/ld+json">
              {
                "@context":"https://schema.org",
                "@type":"Movie",
                "name":"Sample Movie",
                "description":"An example movie",
                "datePublished":"2024-01-01",
                "genre":["Drama"],
                "actor":[{"@type":"Person","name":"Sample Actor","image":"https://1.1.1.1/actor.jpg","sameAs":"https://www.imdb.com/name/nm1234567/"}],
                "director":{"@type":"Person","name":"Sample Director"},
                "aggregateRating":{"@type":"AggregateRating","ratingValue":"8.2"}
              }
              </script>
            </head><body><video><source src="https://1.1.1.1/sample.mp4" type="video/mp4" /></video></body></html>
            """;
        using var client = new HttpClient(new RoutingResponseHandler(new Dictionary<string, (string Body, string Type)>
        {
            ["/home"] = (home, "text/html"),
            ["/movie/sample"] = (detail, "text/html")
        }));
        var adapter = new StaticHtmlCatalogueAdapter(client);

        var items = await adapter.ReadAsync(
            new Uri("https://8.8.8.8/home"), "Movies", "Test site", CancellationToken.None);

        var item = Assert.Single(items);
        Assert.Equal("Sample Movie", item.Title);
        Assert.Equal("mp4", item.Container);
        Assert.Equal(8.2f, item.CommunityRating);
        Assert.Contains("Drama", item.Genres);
        Assert.Contains(item.People, person => person.Name == "Sample Actor" && person.ImdbId == "nm1234567");
        Assert.NotNull(item.Image);
    }


    [Fact]
    public async Task HtmlAdapter_IgnoresOutOfRangeAndNonNumericRatings()
    {
        const string html = """
            <html><head>
              <meta name="imdb:rating" content="99" />
              <script type="application/ld+json">
              {"@context":"https://schema.org","@type":"Movie","name":"Rating test",
               "aggregateRating":{"@type":"AggregateRating","ratingValue":"not-a-rating"}}
              </script>
            </head><body><video src="https://1.1.1.1/rating.mp4"></video></body></html>
            """;
        using var client = new HttpClient(new StaticResponseHandler(html, "text/html"));
        var adapter = new StaticHtmlCatalogueAdapter(client);

        var item = Assert.Single(await adapter.ReadAsync(
            new Uri("https://8.8.8.8/rating-page"), "Movies", "Test source", CancellationToken.None));

        Assert.Null(item.ImdbRating);
        Assert.Null(item.CommunityRating);
    }

    [Fact]
    public async Task HtmlAdapter_PreservesValidZeroToTenRating()
    {
        const string html = """
            <html><head>
              <meta name="imdb:rating" content="8.7" />
              <script type="application/ld+json">
              {"@context":"https://schema.org","@type":"Movie","name":"Rating boundary",
               "aggregateRating":{"@type":"AggregateRating","ratingValue":10}}
              </script>
            </head><body><video src="https://1.1.1.1/rating.mp4"></video></body></html>
            """;
        using var client = new HttpClient(new StaticResponseHandler(html, "text/html"));
        var adapter = new StaticHtmlCatalogueAdapter(client);

        var item = Assert.Single(await adapter.ReadAsync(
            new Uri("https://8.8.8.8/rating-page"), "Movies", "Test source", CancellationToken.None));

        Assert.Equal(8.7f, item.ImdbRating);
        Assert.Equal(10f, item.CommunityRating);
    }

    private sealed class StaticResponseHandler(string body, string mediaType) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(CreateResponse(body, mediaType));
        }
    }

    private sealed class RoutingResponseHandler(IReadOnlyDictionary<string, (string Body, string Type)> pages) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (!pages.TryGetValue(path, out var page))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            return Task.FromResult(CreateResponse(page.Body, page.Type));
        }
    }

    private static HttpResponseMessage CreateResponse(string body, string mediaType) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body)
        {
            Headers = { ContentType = new MediaTypeHeaderValue(mediaType) }
        }
    };
}
