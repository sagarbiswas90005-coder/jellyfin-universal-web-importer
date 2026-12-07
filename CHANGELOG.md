# Changelog

## 0.4.0.0

- Register `UniversalWebImporterChannel` through `IPluginServiceRegistrator` so Jellyfin can discover the channel provider.
- Preserve the installed v0.3.0.0 plugin GUID and legacy source fields (`Name`, `Url`, `Category`, `Format`, `Enabled`) so existing configuration can migrate instead of starting blank.
- Add a visible Universal Web Importer entry to Jellyfin's main navigation.
- Add a cinematic discovery page with category browsing, poster rails, search, details overlay and play hand-off to the Jellyfin client.
- Retain the expanded catalogue adapters for RSS/Atom, supported static HTML metadata and M3U playlists.
- Retain series/season/episode and people browsing, and optional TMDb metadata enrichment.
- Add a GitHub Actions release workflow that builds, tests, packages and publishes a Jellyfin repository manifest.
- Compilation and live Jellyfin integration testing are pending; this source archive is not an installable DLL package.

- Use a bundled SVG resource for the Jellyfin main-menu icon so the menu can load the icon as an embedded resource.
- Fix legacy v0.3 source migration when a deserializer appends saved entries after constructor-created defaults; add regression coverage.
