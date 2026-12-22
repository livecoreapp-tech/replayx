# REPLAYX release-script (lokaal, zonder GitHub Actions)
#
# Gebruik:
#   powershell -ExecutionPolicy Bypass -File scripts\create-release.ps1
#   powershell -ExecutionPolicy Bypass -File scripts\create-release.ps1 -Version 1.0.12
#
# Wat het doet:
#   1. Bouwt de app (Release, win-x64, self-contained, single-file)
#   2. Maakt REPLAYX-<versie>.zip (voor de ingebouwde updater)
#   3. Berekenent de SHA-256
#   4. Bouwt REPLAYX-Setup-<versie>.exe (installer met het pakket erin ingebed)
#   5. Als `gh` CLI geinstalleerd en ingelogd is: maakt de release automatisch aan
#   6. Anders: print de exacte stappen om het handmatig te doen

param(
    [string]$Version = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot          # .../gamingapp
$csproj = Join-Path $root "src\GamingApp\GamingApp.csproj"
$setupProj = Join-Path $root "src\REPLAYXSetup\REPLAYXSetup.csproj"
$buildOut = Join-Path $root "build"

if (-not $Version) {
    # Versie uit het csproj lezen
    [xml]$xml = Get-Content $csproj
    $Version = $xml.Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
}

Write-Host "=== REPLAYX release $Version ===" -ForegroundColor Cyan

# 1. Build + publish (single-file: alles in REPLAYX.exe)
$publishDir = Join-Path $buildOut "REPLAYX-Preview-$Version"
if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
Write-Host "[1/5] App bouwen..." -ForegroundColor Yellow
dotnet publish $csproj -c Release -r win-x64 --self-contained true -o $publishDir
if ($LASTEXITCODE -ne 0) { throw "Build mislukt" }
if (-not (Test-Path (Join-Path $publishDir 'ffmpeg\ffmpeg.exe'))) {
    throw "ffmpeg.exe ontbreekt in de build - publicatie afgebroken"
}
if (-not (Test-Path (Join-Path $publishDir 'REPLAYX.exe'))) { throw "REPLAYX.exe ontbreekt in de build" }

# 2. Zip
$zip = Join-Path $buildOut "REPLAYX-$Version.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Write-Host "[2/5] Zip maken..." -ForegroundColor Yellow
Compress-Archive -Path (Join-Path $publishDir '*') -DestinationPath $zip -CompressionLevel Optimal

# 3. Hash
$hash = (Get-FileHash -Algorithm SHA256 -Path $zip).Hash.ToLowerInvariant()
$size = (Get-Item $zip).Length
Write-Host "[3/5] SHA256: $hash" -ForegroundColor Green
Write-Host "      Size:   $size bytes"

# 4. Installer (EEN zelfstandig bestand met het pakket erin)
Write-Host "[4/5] Installer bouwen..." -ForegroundColor Yellow
$setupOut = Join-Path $buildOut "REPLAYX-Setup-$Version"
if (Test-Path $setupOut) { Remove-Item $setupOut -Recurse -Force }
dotnet publish $setupProj -c Release -r win-x64 --self-contained true `
    "-p:PayloadZip=$zip" "-p:AppVersion=$Version" -o $setupOut
if ($LASTEXITCODE -ne 0) { throw "Installer-build mislukt" }
$setupFile = Join-Path $buildOut "REPLAYX-Setup-$Version.exe"
Copy-Item (Join-Path $setupOut "REPLAYX-Setup.exe") $setupFile -Force
$setupHash = (Get-FileHash -Algorithm SHA256 -Path $setupFile).Hash.ToLowerInvariant()
Write-Host "      Setup: $setupFile ($((Get-Item $setupFile).Length) bytes)"
Write-Host "      SHA256: $setupHash"

# 5. Release aanmaken
$notes = @"
REPLAYX $Version

**Installer:** REPLAYX-Setup-$Version.exe - dubbelklikken om te installeren (geen beheerdersrechten nodig).
**Update-pakket:** REPLAYX-$Version.zip - wordt gebruikt door de ingebouwde updater.

SHA256: $hash
Setup-SHA256: $setupHash
"@

$gh = Get-Command gh -ErrorAction SilentlyContinue
if ($gh) {
    Write-Host "[5/5] Release aanmaken via gh CLI..." -ForegroundColor Yellow
    $tag = "v$Version"
    # Tag bestaat al? dan overschrijven
    gh release view $tag 2>$null | Out-Null
    if ($LASTEXITCODE -eq 0) {
        gh release upload $tag $zip $setupFile --clobber
        gh release edit $tag --notes $notes
    } else {
        gh release create $tag $zip $setupFile --title "REPLAYX $Version" --notes $notes
    }
    Write-Host "Release klaar: https://github.com/livecoreapp-tech/replayx/releases/tag/$tag" -ForegroundColor Green
} else {
    Write-Host ""
    Write-Host "[5/5] gh CLI niet gevonden. Doe dit handmatig:" -ForegroundColor Yellow
    Write-Host "  1. Ga naar https://github.com/livecoreapp-tech/replayx/releases/new"
    Write-Host "  2. Tag: v$Version   (naam: REPLAYX $Version)"
    Write-Host "  3. Sleep deze bestanden erin:"
    Write-Host "       $zip"
    Write-Host "       $setupFile"
    Write-Host "  4. Plak in de release-tekst EXACT deze regel:"
    Write-Host "      SHA256: $hash" -ForegroundColor Green
    Write-Host "  5. Klik 'Publish release'"
}

Write-Host ""
Write-Host "Klaar." -ForegroundColor Cyan
