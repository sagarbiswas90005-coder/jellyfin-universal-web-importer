param(
    [Parameter(Mandatory = $true)][string]$Version,
    [Parameter(Mandatory = $true)][string]$AssetUrl,
    [Parameter(Mandatory = $true)][string]$PackagePath,
    [Parameter(Mandatory = $true)][string]$Owner,
    [string]$Changelog = 'Universal Web Importer update.'
)

$ErrorActionPreference = 'Stop'
$pluginGuid = 'd6b7a6c4-8c2a-4e11-9f23-7b5a6c8d9012'
$targetAbi = '12.4.0.0'
if (-not (Test-Path -LiteralPath $PackagePath)) { throw "Package not found: $PackagePath" }
$parsedAssetUrl = $null
if (-not [uri]::TryCreate($AssetUrl, [UriKind]::Absolute, [ref]$parsedAssetUrl) -or $parsedAssetUrl.Scheme -ne [Uri]::UriSchemeHttps) {
    throw 'Release asset URL must be an absolute HTTPS URL.'
}

$manifestPath = Join-Path (Get-Location) 'manifest.json'
$manifest = @()
if (Test-Path -LiteralPath $manifestPath) {
    $existingText = Get-Content -LiteralPath $manifestPath -Raw
    if (-not [string]::IsNullOrWhiteSpace($existingText)) { $manifest = @($existingText | ConvertFrom-Json) }
}

$checksum = (Get-FileHash -LiteralPath $PackagePath -Algorithm MD5).Hash.ToLowerInvariant()
$versionEntry = [ordered]@{
    version = $Version
    targetAbi = $targetAbi
    sourceUrl = $AssetUrl
    checksum = $checksum
    timestamp = [DateTime]::UtcNow.ToString('o')
    changelog = $Changelog
}

$plugin = $manifest | Where-Object { $_.guid -eq $pluginGuid } | Select-Object -First 1
if ($null -eq $plugin) {
    $plugin = [ordered]@{
        guid = $pluginGuid
        name = 'Universal Web Importer'
        overview = 'Cinematic discovery for authorised public movie, anime and live-TV sources inside Jellyfin.'
        description = 'RSS/Atom, supported static HTML and M3U catalogue browsing with metadata enrichment and direct-source playback where supported.'
        owner = $Owner
        category = 'General'
        versions = @()
    }
    $manifest = @($manifest) + @($plugin)
}

$remaining = @($plugin.versions | Where-Object { $_.version -ne $Version })
$plugin.versions = @($versionEntry) + $remaining
$plugin.versions = @($plugin.versions | Sort-Object { [version]$_.version } -Descending)
$manifest | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $manifestPath -Encoding utf8
Write-Host "Updated Jellyfin repository manifest: $manifestPath"
Write-Host "Plugin: $pluginGuid / $Version"
Write-Host "MD5: $checksum"
