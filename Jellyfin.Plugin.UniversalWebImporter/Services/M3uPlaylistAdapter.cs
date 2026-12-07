using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.UniversalWebImporter.Services;

/// <summary>Reads standard M3U channel playlists from public HTTPS sources.</summary>
public sealed class M3uPlaylistAdapter
{
    private const int MaxPlaylistBytes = 2 * 1024 * 1024;
    private const int MaxChannels = 500;
    private static readonly Regex AttributeRegex = new(
        "(?<name>[a-zA-Z_:][-a-zA-Z0-9_:.]*)\\s*=\\s*(?:\"(?<double>[^\"]*)\"|'(?<single>[^']*)'|(?<bare>[^\\s>]+))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private readonly HttpClient _httpClient;

    public M3uPlaylistAdapter(HttpClient httpClient) => _httpClient = httpClient;


    public async Task<IReadOnlyList<CatalogItem>> ReadAsync(
        Uri playlistUri,
        string sourceName,
        CancellationToken cancellationToken)
    {
        var safeUri = await PublicHttpsAddress.ValidateAsync(playlistUri.AbsoluteUri, cancellationToken).ConfigureAwait(false);
        using var request = new HttpRequestMessage(HttpMethod.Get, safeUri);
        request.Headers.UserAgent.ParseAdd("Jellyfin-Universal-Web-Importer");
        request.Headers.Accept.ParseAdd("application/vnd.apple.mpegurl, audio/x-mpegurl, text/plain, */*;q=0.1");
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if ((int)response.StatusCode >= 300 && (int)response.StatusCode < 400)
            throw new InvalidOperationException("The playlist redirected. Enter its final HTTPS URL directly.");
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > MaxPlaylistBytes)
            throw new InvalidOperationException("The M3U playlist exceeds the 2 MB safety limit.");

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int count;
        while ((count = await input.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + count > MaxPlaylistBytes)
                throw new InvalidOperationException("The M3U playlist exceeds the 2 MB safety limit.");
            await buffer.WriteAsync(chunk.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
        }

        var text = Encoding.UTF8.GetString(buffer.ToArray()).TrimStart('\uFEFF');
        if (!text.TrimStart().StartsWith("#EXTM3U", StringComparison.OrdinalIgnoreCase))
            throw new NotSupportedException("The URL is not a standard M3U channel playlist.");

        var items = new List<CatalogItem>();
        var seenChannels = new HashSet<string>(StringComparer.Ordinal);
        var validatedHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? pendingExtInf = null;

        foreach (var rawLine in text.Split('\n'))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = rawLine.Trim().TrimEnd('\r');
            if (line.Length == 0) continue;
            if (line.StartsWith("#EXTINF:", StringComparison.OrdinalIgnoreCase))
            {
                pendingExtInf = line;
                continue;
            }
            if (line.StartsWith('#') || pendingExtInf is null) continue;

            if (!Uri.TryCreate(safeUri, line, out var mediaUri) ||
                mediaUri.Scheme != Uri.UriSchemeHttps ||
                !string.IsNullOrEmpty(mediaUri.UserInfo))
            {
                pendingExtInf = null;
                continue;
            }

            if (validatedHosts.Add(mediaUri.DnsSafeHost))
                await PublicHttpsAddress.ValidateAsync(mediaUri.AbsoluteUri, cancellationToken).ConfigureAwait(false);

            var name = ExtractTitle(pendingExtInf);
            if (string.IsNullOrWhiteSpace(name)) name = GetAttribute(pendingExtInf, "tvg-name") ?? mediaUri.Host;
            var tvgId = GetAttribute(pendingExtInf, "tvg-id");
            var group = GetAttribute(pendingExtInf, "group-title");
            var logo = GetAttribute(pendingExtInf, "tvg-logo");
            Uri? image = null;
            if (!string.IsNullOrWhiteSpace(logo) &&
                Uri.TryCreate(safeUri, WebUtility.HtmlDecode(logo), out var imageCandidate) &&
                imageCandidate.Scheme == Uri.UriSchemeHttps &&
                string.IsNullOrEmpty(imageCandidate.UserInfo))
            {
                if (validatedHosts.Add(imageCandidate.DnsSafeHost))
                {
                    try
                    {
                        image = await PublicHttpsAddress.ValidateAsync(imageCandidate.AbsoluteUri, cancellationToken).ConfigureAwait(false);
                    }
                    catch (ArgumentException)
                    {
                        image = null;
                    }
                }
                else
                {
                    image = imageCandidate;
                }
            }

            var stableValue = string.Join('|', tvgId ?? string.Empty, group ?? string.Empty, name, mediaUri.AbsoluteUri);
            var stableId = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(stableValue))).ToLowerInvariant();
            if (seenChannels.Add(stableId))
            {
                var container = mediaUri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase)
                    ? "m3u8"
                    : Path.GetExtension(mediaUri.AbsolutePath).TrimStart('.');
                if (string.IsNullOrWhiteSpace(container)) container = "ts";
                items.Add(new CatalogItem(
                    stableId,
                    WebUtility.HtmlDecode(name),
                    group,
                    null,
                    image,
                    mediaUri,
                    container,
                    null,
                    "LiveTV",
                    sourceName,
                    true,
                    Array.Empty<CatalogPerson>(),
                    Array.Empty<string>(),
                    null,
                    null,
                    null,
                    null));
            }

            pendingExtInf = null;
            if (items.Count >= MaxChannels) break;
        }

        return items;
    }

    private static string? GetAttribute(string input, string name)
    {
        foreach (Match match in AttributeRegex.Matches(input))
        {
            if (!match.Groups["name"].Value.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            if (match.Groups["double"].Success) return WebUtility.HtmlDecode(match.Groups["double"].Value);
            if (match.Groups["single"].Success) return WebUtility.HtmlDecode(match.Groups["single"].Value);
            return WebUtility.HtmlDecode(match.Groups["bare"].Value);
        }
        return null;
    }

    private static string ExtractTitle(string extinf)
    {
        var comma = extinf.LastIndexOf(',');
        return comma >= 0 && comma < extinf.Length - 1 ? extinf[(comma + 1)..].Trim() : string.Empty;
    }
}
