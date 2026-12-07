using System.Net;
using System.Net.Http.Headers;
using Jellyfin.Plugin.UniversalWebImporter.Services;
using Xunit;

namespace Jellyfin.Plugin.UniversalWebImporter.Tests;

public sealed class TmdbMetadataAdapterTests
{
    [Fact]
    public async Task EnrichAsync_MergesExactTitleMetadataWithoutReplacingSourceFields()
    {
        var handler = new TmdbResponseHandler();
        using var client = new HttpClient(handler);
        var adapter = new TmdbMetadataAdapter(client);
        var source = MakeItem("tmdb-exact-match-test", "Example Film", "Source description");

        var result = await adapter.EnrichAsync(source, "test-read-token", CancellationToken.None);

        Assert.Equal("Source description", result.Summary);
        Assert.NotNull(result.Image);
        Assert.Equal(7.8f, result.CommunityRating);
        Assert.Equal("tt1234567", result.ImdbId);
        Assert.Contains(result.People, person => person.Name == "TMDb Actor" && person.Role == "actor");
        Assert.Contains(result.People, person => person.Name == "TMDb Director" && person.Role == "director");
        Assert.Equal("https://www.youtube.com/watch?v=AbCd_123", result.Trailer?.AbsoluteUri);
        Assert.Equal(2, handler.RequestCount);
    }

    [Fact]
    public async Task EnrichAsync_RejectsNearTitleMatch()
    {
        using var client = new HttpClient(new NearMatchHandler());
        var adapter = new TmdbMetadataAdapter(client);
        var source = MakeItem("tmdb-near-match-test", "Example Film", null);

        var result = await adapter.EnrichAsync(source, "test-read-token", CancellationToken.None);

        Assert.Same(source, result);
    }


    [Fact]
    public async Task EnrichAsync_RejectsCandidateWhenReleaseYearIsMissing()
    {
        var handler = new MissingYearHandler();
        using var client = new HttpClient(handler);
        var adapter = new TmdbMetadataAdapter(client);
        var source = MakeItem("tmdb-missing-year-test", "Example Film", null);

        var result = await adapter.EnrichAsync(source, "test-read-token", CancellationToken.None);

        Assert.Same(source, result);
        Assert.Equal(1, handler.RequestCount);
    }

    [Fact]
    public async Task EnrichAsync_AnimeMultiSearchSupportsExactTvSeriesAndGenres()
    {
        var handler = new AnimeTvHandler();
        using var client = new HttpClient(handler);
        var adapter = new TmdbMetadataAdapter(client);
        var source = MakeItem("tmdb-anime-tv-test", "Example Anime Series", null) with { Category = "Anime" };

        var result = await adapter.EnrichAsync(source, "test-read-token", CancellationToken.None, "Anime");

        Assert.Equal("Series overview", result.Summary);
        Assert.Equal(8.2f, result.CommunityRating);
        Assert.Contains("Animation", result.Genres);
        Assert.Equal("tt7654321", result.ImdbId);
        Assert.Equal(2, handler.RequestCount);
    }

    [Fact]
    public async Task EnrichAsync_PropagatesCallerCancellation()
    {
        using var client = new HttpClient(new CancellationHandler());
        var adapter = new TmdbMetadataAdapter(client);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            adapter.EnrichAsync(MakeItem("tmdb-cancel-test", "Example Film", null), "test-read-token", cancellation.Token));
    }

    [Fact]
    public async Task EnrichPersonAsync_LoadsBiographyAndProfileFactsFromTmdb()
    {
        using var client = new HttpClient(new PersonDetailsHandler());
        var adapter = new TmdbMetadataAdapter(client);
        var source = new CatalogPerson("Profile Test Actor", "actor", ProfileUrl: "https://www.themoviedb.org/person/876543");

        var result = await adapter.EnrichPersonAsync(source, "test-read-token", CancellationToken.None);

        Assert.Equal(876543, result.TmdbId);
        Assert.Equal("A source-provided biography.", result.Biography);
        Assert.Equal(new DateOnly(1980, 2, 3), result.Birthday);
        Assert.Equal("Kolkata, India", result.PlaceOfBirth);
        Assert.Equal("Acting", result.KnownForDepartment);
        Assert.Equal("https://image.tmdb.org/t/p/w500/profile.jpg", result.ImageUrl);
        Assert.Contains("Profile Film (2020)", result.Filmography!);
        Assert.Contains("Profile Series (2022) [TV]", result.Filmography!);
    }

    [Fact]
    public async Task EnrichPersonAsync_RejectsMismatchedPersonName()
    {
        using var client = new HttpClient(new MismatchedPersonHandler());
        var adapter = new TmdbMetadataAdapter(client);
        var source = new CatalogPerson("Expected Person", "actor", ProfileUrl: "https://www.themoviedb.org/person/876544");

        var result = await adapter.EnrichPersonAsync(source, "test-read-token", CancellationToken.None);

        Assert.Same(source, result);
    }

    private static CatalogItem MakeItem(string id, string title, string? summary) => new(
        id, title, summary, new Uri("https://example.org/movie"), null,
        new Uri("https://cdn.example.org/movie.mp4"), "mp4", new DateTimeOffset(2024, 1, 1, 0, 0, 0, TimeSpan.Zero),
        "Movies", "Test", false, Array.Empty<CatalogPerson>(), Array.Empty<string>(), null, null, null, null);

    private sealed class TmdbResponseHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            var body = request.RequestUri!.AbsolutePath.EndsWith("/search/movie", StringComparison.Ordinal)
                ? """{"results":[{"id":42,"title":"Example Film","release_date":"2024-03-01"}]}"""
                : """{"title":"Example Film","overview":"TMDb description","poster_path":"/poster.jpg","vote_average":7.8,"imdb_id":"tt1234567","credits":{"cast":[{"id":1,"name":"TMDb Actor","profile_path":"/actor.jpg"}],"crew":[{"id":2,"name":"TMDb Director","job":"Director"}]},"videos":{"results":[{"site":"YouTube","type":"Trailer","official":true,"key":"AbCd_123"}]}}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } }
            });
        }
    }

    private sealed class NearMatchHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"results":[{"id":42,"title":"Example Film 2","release_date":"2024-03-01"}]}""")
                { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } }
            });
    }
    private sealed class MissingYearHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"results":[{"id":42,"title":"Example Film","release_date":""}]}""")
                { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } }
            });
        }
    }

    private sealed class PersonDetailsHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("/3/person/876543", request.RequestUri!.AbsolutePath);
            Assert.Contains("combined_credits", request.RequestUri.Query, StringComparison.Ordinal);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":876543,"name":"Profile Test Actor","biography":"A source-provided biography.","birthday":"1980-02-03","place_of_birth":"Kolkata, India","known_for_department":"Acting","profile_path":"/profile.jpg","combined_credits":{"cast":[{"title":"Profile Film","release_date":"2020-01-01","media_type":"movie"},{"name":"Profile Series","first_air_date":"2022-01-01","media_type":"tv"}],"crew":[]}}""")
                { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } }
            });
        }
    }

    private sealed class MismatchedPersonHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"id":876544,"name":"A Different Person","biography":"Must not be used."}""")
                { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } }
            });
    }

    private sealed class AnimeTvHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            var body = request.RequestUri!.AbsolutePath.EndsWith("/search/multi", StringComparison.Ordinal)
                ? """{"results":[{"id":314,"media_type":"tv","name":"Example Anime Series","first_air_date":"2022-04-01"}]}"""
                : """{"name":"Example Anime Series","overview":"Series overview","first_air_date":"2022-04-01","poster_path":"/series.jpg","vote_average":8.2,"genres":[{"name":"Animation"}],"external_ids":{"imdb_id":"tt7654321"},"credits":{"cast":[],"crew":[]},"videos":{"results":[]}}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } }
            });
        }
    }

    private sealed class CancellationHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromCanceled<HttpResponseMessage>(cancellationToken);
    }

}
