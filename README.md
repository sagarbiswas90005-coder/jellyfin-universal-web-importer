# Universal Web Importer — development repository

This repository contains the Jellyfin plugin project, tests, packaging script, and GitHub Actions release automation.

- Plugin project: `Jellyfin.Plugin.UniversalWebImporter/`
- Tests: `JellyfinUniversalWebImporter.Tests/`
- Release workflow: `.github/workflows/release.yml`
- Repository manifest publisher: `scripts/Publish-Manifest.ps1`

Read `Jellyfin.Plugin.UniversalWebImporter/README.md` for the feature scope and migration notes. Read `GITHUB_SETUP.md` for one-time online updates without local PowerShell.

The v0.4.0.0 archive is source-only and has not been compiled in the current environment because the .NET 10 SDK is unavailable here.

Public destination repository: https://github.com/sagarbiswas90005-coder/jellyfin-universal-web-importer. Initial source publishing is pending because the connected GitHub integration currently rejects repository writes; use GitHub Desktop or the GitHub web upload flow for the first push.
