$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'Jellyfin.Plugin.UniversalWebImporter.csproj'
$testProject = Join-Path (Split-Path $PSScriptRoot -Parent) 'JellyfinUniversalWebImporter.Tests\JellyfinUniversalWebImporter.Tests.csproj'
$buildRoot = Join-Path $PSScriptRoot 'artifacts'
$publish = Join-Path $buildRoot 'publish'
$package = Join-Path $buildRoot 'package'

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw 'The .NET 10 SDK is required. Install it from https://dotnet.microsoft.com/download/dotnet/10.0'
}
$sdks = & dotnet --list-sdks
if (-not ($sdks | Where-Object { $_ -match '^10\.' })) {
    throw 'A .NET 10 SDK was not found. Install .NET 10 SDK before building.'
}
if (-not (Test-Path -LiteralPath $project)) { throw "Project file not found: $project" }

[xml]$projectXml = Get-Content -LiteralPath $project -Raw
$version = [string]($projectXml.Project.PropertyGroup.Version | Select-Object -First 1)
if ([string]::IsNullOrWhiteSpace($version)) { throw 'The project file does not declare a Version.' }
try { [void][version]::Parse($version) } catch { throw "Invalid plugin version in project file: $version" }
$zip = Join-Path $buildRoot "JellyfinUniversalWebImporter_$version.zip"

$changelog = "Universal Web Importer $version release."
$changelogFile = Join-Path (Split-Path $PSScriptRoot -Parent) 'CHANGELOG.md'
if (Test-Path -LiteralPath $changelogFile) {
    $text = Get-Content -LiteralPath $changelogFile -Raw
    $escapedVersion = [regex]::Escape($version)
    $match = [regex]::Match($text, "(?ms)^##\s+v?$escapedVersion\s*\r?\n(.*?)(?=^##\s+|\z)")
    if ($match.Success) { $changelog = ($match.Groups[1].Value.Trim() -replace '\r?\n', ' ') }
}

if (Test-Path $buildRoot) { Remove-Item $buildRoot -Recurse -Force }
New-Item -ItemType Directory -Force -Path $publish, $package | Out-Null

& dotnet restore $project
if ($LASTEXITCODE -ne 0) { throw 'dotnet restore failed.' }
if (Test-Path $testProject) {
    & dotnet test $testProject -c Release
    if ($LASTEXITCODE -ne 0) { throw 'The plugin test suite failed.' }
}
& dotnet publish $project -c Release -o $publish --no-restore
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }

$dll = Join-Path $publish 'Jellyfin.Plugin.UniversalWebImporter.dll'
if (-not (Test-Path $dll)) { throw 'The plugin DLL was not produced.' }
Copy-Item $dll $package

$manifest = [ordered]@{
    category = 'General'
    changelog = $changelog
    description = 'Browse authorised public media feeds and M3U channels inside Jellyfin.'
    guid = 'd6b7a6c4-8c2a-4e11-9f23-7b5a6c8d9012'
    name = 'Universal Web Importer'
    overview = 'Five configurable sources for RSS/Atom catalogues, supported static HTML pages and authorised M3U live-TV playlists.'
    owner = 'community'
    targetAbi = '12.4.0.0'
    timestamp = [DateTime]::UtcNow.ToString('o')
    version = $version
    status = 'Active'
    autoUpdate = $true
    assemblies = @('Jellyfin.Plugin.UniversalWebImporter.dll')
}
$manifest | ConvertTo-Json -Depth 5 | Set-Content -Path (Join-Path $package 'meta.json') -Encoding UTF8
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $package '*') -DestinationPath $zip -CompressionLevel Optimal
Write-Host "Package created: $zip"
Write-Host 'This is a distributable plugin package. A successful unit test/build does not replace a Windows Jellyfin runtime test.'
