# Universal Web Importer for Jellyfin

**Version:** 0.4.0.0 (source release)  
**Target:** Jellyfin Server 12.4.x / .NET 10  
**Existing installation identity:** `d6b7a6c4-8c2a-4e11-9f23-7b5a6c8d9012`

## What this update fixes

The v0.3 source had an `IChannel` implementation and feed-reader classes, but it did not register the channel provider through Jellyfin's `IPluginServiceRegistrator`. As a result, the server could load the plugin assembly and show the plugin as Active while its channel discovery endpoint returned no channels. Version 0.4 adds `PluginServiceRegistrator` and registers `UniversalWebImporterChannel` as an `IChannel`.

The original v0.3 GUID is intentionally retained. The configuration model also retains the old source property names (`Name`, `Url`, `Category`, `Format`, `Enabled`) and normalizes the old five-slot list into the newer source model, so an update does not deliberately discard the saved feed settings.

## Jellyfin UI

The plugin now registers two pages:

- **Universal Web Importer** appears as a main-menu entry with a recognizable video icon. It provides a dark, cinematic discovery page inspired by streaming-service layouts: featured title, category navigation, horizontal poster rails, search, a detail overlay and playback hand-off to Jellyfin.
- **Universal Web Importer Settings** remains available from the plugin's settings action in Dashboard → Plugins. It contains five source slots, format/category selection, refresh settings and optional TMDb enrichment.

The custom discovery page is a Jellyfin Web client page. It does not replace the native Home screen and cannot be assumed to appear as a custom page in every third-party Jellyfin TV/mobile app. Channel items themselves are exposed through Jellyfin's native Channel API for clients that support channel browsing.

## Catalogue support included in source

- RSS and Atom feed reading and feed discovery from supported public HTTPS pages. Entries that only contain a story/page URL still appear as metadata cards; they are not playable unless a supported media enclosure is present.
- Static HTML pages that expose supported metadata or direct media links (including Schema.org video metadata).
- Standard M3U playlists for Live TV.
- Metadata parsing for titles, overviews, dates, categories/genres, artwork, ratings and available cast/crew credits.
- Series → Season → Episode channel folder browsing when source metadata provides the required identifiers.
- People browsing for people explicitly provided by the source, plus optional TMDb enrichment when a user supplies their own Read Access Token.
- Direct media URL hand-off to Jellyfin for compatible public MP4/HLS streams. Actual playback still depends on the URL, remote server, Jellyfin/FFmpeg and the client.

This is not a universal website extractor. The plugin does not execute JavaScript, inspect proprietary video players, bypass logins, paywalls, DRM, geo-restrictions or anti-bot controls. Use only sources you own or are authorized to access.

**HLS security note:** the plugin validates the configured HTTPS source and the initial media URL, but the remote HLS manifest may itself reference additional URLs that Jellyfin/FFmpeg fetches. Only enable HLS sources from providers you trust. A production-grade HLS relay that validates every nested playlist and segment is not included in this release.

## Build and test locally (one-time development task)

Requires the .NET 10 SDK. From the `Jellyfin.Plugin.UniversalWebImporter` folder on Windows:

```powershell
.\package.ps1
```

The script restores, runs the test project, publishes the DLL and creates an installable plugin ZIP under `artifacts`. The ZIP is **not included in this source archive**, because this environment does not have the .NET SDK and no compiled binary has been verified here.

Before updating the running server, back up the current plugin folder and its configuration. Test the package on the Windows Jellyfin server first. Do not install it on TrueNAS until the Windows test succeeds.

## Online updates (one-time GitHub setup)

A release workflow is included at `.github/workflows/release.yml`:

1. Put this project in a **public** GitHub repository you control (Jellyfin must read the manifest and download packages anonymously).
2. Keep Actions enabled and allow the workflow's `GITHUB_TOKEN` to write repository contents.
3. Push a version tag matching the project version, such as `v0.4.0.0`.
4. GitHub Actions restores the .NET SDK, runs tests, builds the plugin ZIP, creates a GitHub Release, and publishes/updates `manifest.json` on the `metadata` branch.
5. Add this repository manifest URL once in Jellyfin → Dashboard → Plugins → Repositories:

   `https://raw.githubusercontent.com/OWNER/REPOSITORY/metadata/manifest.json`

   Replace `OWNER` and `REPOSITORY` with your GitHub owner and repository name.

After that one-time repository registration, future releases are discovered in Jellyfin's plugin catalogue, where you can click **Update** and restart Jellyfin when requested. No repeated PowerShell/DLL copying is intended for normal releases. The public GitHub destination has been created at `https://github.com/sagarbiswas90005-coder/jellyfin-universal-web-importer`. Initial source publishing and the first successful Actions run are still pending.

Jellyfin plugin repositories use a JSON manifest with versioned release download URLs and checksums. See the official [Jellyfin plugin documentation](https://jellyfin.org/docs/general/server/plugins/) and [plugin repository overview](https://jellyfin.org/posts/plugin-updates/).

## Current verification status

- Source-level root cause found: the v0.3 source did not register its `IChannel` provider.
- Source-level fix added: `IPluginServiceRegistrator` registers the adapters and `IChannel` provider.
- Main-menu page and settings page source added.
- Legacy v0.3 source-property compatibility added in the configuration model.
- GitHub Actions release and repository-manifest automation added.
- Regression test source added for legacy source-field migration.
- **Not yet compiled or tested against a running Jellyfin 12.4 server in this environment.** The available environment does not have the .NET 10 SDK. Do not treat this ZIP as a verified installable release until the build and Windows Jellyfin test have succeeded.
