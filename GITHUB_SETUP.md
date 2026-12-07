# One-time online update setup (no local PowerShell)

This is the only account-side setup needed before normal updates can be delivered through Jellyfin.

1. Create a **public** GitHub repository for the plugin. Jellyfin must be able to read the repository manifest and download release assets without a private GitHub login.
2. Upload the extracted contents of this source ZIP to the repository's default branch. Keep the `.github/workflows/release.yml` path intact.
3. In GitHub, open **Settings → Actions → General → Workflow permissions** and allow **Read and write permissions** for `GITHUB_TOKEN`.
4. Open **Actions → Build and publish Jellyfin plugin release → Run workflow**. Enter `0.4.0.0` and run it. GitHub will restore .NET 10, run tests, build the plugin ZIP, create release `v0.4.0.0`, and publish a repository manifest on branch `metadata`.
5. Copy the manifest URL shown in the successful workflow log:

   `https://raw.githubusercontent.com/sagarbiswas90005-coder/jellyfin-universal-web-importer/metadata/manifest.json`

6. In Jellyfin, open **Dashboard → Plugins → Repositories**, add a repository with that URL, refresh the catalog, and use Jellyfin's **Update** action for Universal Web Importer when version 0.4.0.0 appears.

For later releases, update the project version in the `.csproj`, update `CHANGELOG.md`, commit the change, then use **Actions → Run workflow** with the new version (or push a matching `vX.Y.Z.W` tag). GitHub does the build/package/manifest work. Normal plugin updates happen from Jellyfin's UI; no local PowerShell or DLL copying is involved.

Keep the existing Jellyfin plugin configuration XML during the first update. The plugin GUID remains the same as v0.3.0.0, and the new configuration model keeps the old source field names for migration.
