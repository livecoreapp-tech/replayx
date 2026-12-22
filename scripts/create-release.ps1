# REPLAYX release-script (lokaal, zonder GitHub Actions)
#
# Gebruik:
#   powershell -ExecutionPolicy Bypass -File scripts\create-release.ps1
#   powershell -ExecutionPolicy Bypass -File scripts\create-release.ps1 -Version 1.0.11
#
# Wat het doet:
#   1. Bouwt de app (Release, win-x64, self-contained)
#   2. Maakt REPLAYX-<versie>.zip
#   3. Berekenent de SHA-256
#   4. Als `gh` CLI geinstalleerd en ingelogd is: maakt de release automatisch aan
#   5. Anders: print de exacte stappen om het handmatig te doen

param(
    [string]$Version = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot          # .../gamingapp
$csproj = Join-Path $root "src\GamingApp\GamingApp.csproj"
$buildOut = Join-Path $root "build"

if (-not $Version) {
    # Versie uit het csproj lezen
    [xml]$xml = Get-Content $csproj
    $Version = $xml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
}

Write-Host "=== REPLAYX release $Version ===" -ForegroundColor Cyan

# 1. Build + publish
$publishDir = Join-Path $buildOut "REPLAYX-Preview-$Version"
if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
Write-Host "[1/4] Bouwen..." -ForegroundColor Yellow
dotnet publish $csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=false -o $publishDir
if ($LASTEXITCODE -ne 0) { throw "Build mislukt" }

# 2. Zip
$zip = Join-Path $buildOut "REPLAYX-$Version.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Write-Host "[2/4] Zip maken..." -ForegroundColor Yellow
Compress-Archive -Path (Join-Path $publishDir '*') -DestinationPath $zip -CompressionLevel Optimal

# 3. Hash
$hash = (Get-FileHash -Algorithm SHA256 -Path $zip).Hash.ToLowerInvariant()
$size = (Get-Item $zip).Length
Write-Host "[3/4] SHA256: $hash" -ForegroundColor Green
Write-Host "      Size:   $size bytes"

# 4. Release aanmaken
$gh = Get-Command gh -ErrorAction SilentlyContinue
if ($gh) {
    Write-Host "[4/4] Release aanmaken via gh CLI..." -ForegroundColor Yellow
    $tag = "v$Version"
    # Tag bestaat al? dan overschrijven
    gh release view $tag 2>$null | Out-Null
    if ($LASTEXITCODE -eq 0) {
        gh release upload $tag $zip --clobber
        gh release edit $tag --notes "SHA256: $hash"
    } else {
        gh release create $tag $zip --title "REPLAYX $Version" --notes "SHA256: $hash"
    }
    Write-Host "Release klaar: https://github.com/livecoreapp-tech/replayx/releases/tag/$tag" -ForegroundColor Green
} else {
    Write-Host ""
    Write-Host "[4/4] gh CLI niet gevonden. Doe dit handmatig:" -ForegroundColor Yellow
    Write-Host "  1. Ga naar https://github.com/livecoreapp-tech/replayx/releases/new"
    Write-Host "  2. Tag: v$Version   (naam: REPLAYX $Version)"
    Write-Host "  3. Sleep deze zip erin: $zip"
    Write-Host "  4. Plak in de release-tekst EXACT deze regel:"
    Write-Host "      SHA256: $hash" -ForegroundColor Green
    Write-Host "  5. Klik 'Publish release'"
}

Write-Host ""
Write-Host "Klaar." -ForegroundColor Cyan
