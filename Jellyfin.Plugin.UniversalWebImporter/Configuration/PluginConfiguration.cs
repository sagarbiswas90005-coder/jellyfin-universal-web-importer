using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.UniversalWebImporter.Configuration;

/// <summary>Persisted settings for Universal Web Importer. Keeps the v0.3 source field names for safe upgrades.</summary>
public sealed class PluginConfiguration : BasePluginConfiguration
{
    public PluginConfiguration()
    {
        // Start empty so XML deserialization of older v0.3 list entries cannot append behind
        // five pre-populated defaults and then be accidentally truncated during normalization.
        Sources = new List<WebsiteSourceConfiguration>();
        ScanIntervalHours = 24;
        EnableAutoRefresh = true;
        EnableTmdbEnrichment = false;
    }

    /// <summary>Gets or sets the five fixed website source slots.</summary>
    public List<WebsiteSourceConfiguration> Sources { get; set; }

    public int ScanIntervalHours { get; set; }
    public bool EnableAutoRefresh { get; set; } = true;
    public bool EnableTmdbEnrichment { get; set; }
    public string TmdbReadAccessToken { get; set; } = string.Empty;

    /// <summary>Normalizes both legacy v0.3 settings and current settings without discarding source names or URLs.</summary>
    public void Normalize()
    {
        var incoming = Sources ?? new List<WebsiteSourceConfiguration>();
        // Prefer explicitly numbered current-format records. Older v0.3 XML did not have
        // Slot and some serializers append the saved collection to constructor defaults.
        // In that case the final five zero-slot records are the saved source records.
        var legacySources = incoming.Where(item => item is not null && item.Slot <= 0).ToList();
        if (legacySources.Count > 5)
        {
            legacySources = legacySources.Skip(legacySources.Count - 5).Take(5).ToList();
        }

        var normalized = new List<WebsiteSourceConfiguration>(5);

        for (var slot = 1; slot <= 5; slot++)
        {
            var source = incoming.FirstOrDefault(item => item is not null && item.Slot == slot)
                ?? (legacySources.Count >= slot ? legacySources[slot - 1] : null)
                ?? new WebsiteSourceConfiguration();

            var rawCategory = (source.Category ?? "Movies").Trim();
            var category = rawCategory.Equals("Live TV", StringComparison.OrdinalIgnoreCase) ||
                           rawCategory.Equals("LiveTV", StringComparison.OrdinalIgnoreCase)
                ? "LiveTV"
                : rawCategory.Equals("Anime", StringComparison.OrdinalIgnoreCase) ? "Anime" : "Movies";

            var rawUrl = (source.Url ?? string.Empty).Trim();
            var safeUrl = rawUrl.Length <= 2048 && IsHttpsUrl(rawUrl) ? rawUrl : string.Empty;
            var rawName = (source.Name ?? string.Empty).Trim();
            var format = NormalizeFormat(source.Format);
            if (category == "LiveTV") format = "M3U";
            if (format == "M3U") category = "LiveTV";

            normalized.Add(new WebsiteSourceConfiguration
            {
                Slot = slot,
                Name = string.IsNullOrWhiteSpace(rawName) ? $"Website {slot}" : rawName[..Math.Min(rawName.Length, 80)],
                Url = safeUrl,
                Category = category,
                Format = format,
                Enabled = source.Enabled && safeUrl.Length > 0
            });
        }

        Sources = normalized;
        TmdbReadAccessToken = (TmdbReadAccessToken ?? string.Empty).Trim();
        if (TmdbReadAccessToken.Length > 4096) TmdbReadAccessToken = string.Empty;
        if (string.IsNullOrWhiteSpace(TmdbReadAccessToken)) EnableTmdbEnrichment = false;
        if (ScanIntervalHours is not (6 or 12 or 24 or 48 or 72 or 168)) ScanIntervalHours = 24;
    }


    private static string NormalizeFormat(string? value) => (value ?? "Auto").Trim().ToUpperInvariant() switch
    {
        "RSS" => "RSS",
        "ATOM" => "Atom",
        "HTML" => "HTML",
        "M3U" => "M3U",
        _ => "Auto"
    };

    private static bool IsHttpsUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        uri.Scheme == Uri.UriSchemeHttps &&
        string.IsNullOrEmpty(uri.UserInfo);
}

/// <summary>One configurable public HTTPS source. The legacy Name and Format properties are retained for v0.3 XML migration.</summary>
public sealed class WebsiteSourceConfiguration
{
    public int Slot { get; set; }
    public bool Enabled { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string Category { get; set; } = "Movies";
    public string Format { get; set; } = "Auto";
}
