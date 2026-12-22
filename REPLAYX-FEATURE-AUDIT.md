# REPLAYX — dekking van de aangeleverde screens

Status gecontroleerd op 22-12-2026. De huidige bronbuild is 1.0.12. Een schone compile slaagt; de installer en de app zijn op deze pc geinstalleerd en getest (stille installatie + verwijderen), maar nog niet door Bitdefender beoordeeld of in een livesessie met een game getest.

## Aanwezig in de huidige GamingApp-basis

- **Dashboard / clips / editor:** bestaande pagina's voor dashboard, clipbibliotheek, clip-review en video-editor. Editor ondersteunt tijdlijn, tekst en beeld-overlay-elementen op een canvas en export. De bibliotheek heeft zoeken, game/event/datum/type/favorietfilters, thumbnails, afspelen, favoriet, verwijderen, hernoemen, export en openen in Verkenner; clipkaarten tonen bron, resolutie en bestandsgrootte.
- **Opname / kwaliteit:** rolling videobuffer, handmatige clips, event-gedreven auto-clips, gamevensterdetectie, instellingen voor bitrate, resolutie, FPS en capturebron. Handmatige clipduur is instelbaar (15/30/45/60/90/120/custom) en de sneltoets migreert van F8 naar Ctrl+Shift+S; globale-hotkeyconflicten worden gemeld.
- **GPU-encoder:** FFmpeg wordt op de pc gedetecteerd; huidige selectie herkent H.264 NVENC/QSV/AMF en valt terug op x264. Nieuwe standaard is 1920x1080 en 60 FPS.
- **Games / events:** lokale gamelijst met exe-detectie, aanpasbare game-events en clipvensters; er zijn regels op basis van logs, audio en OCR.
- **Audio:** bestaande mixer, capture-bus en aparte opname van audio voor clips. Microfoon-monitoring wordt door een eenmalige database-migratie uitgeschakeld; de opnamebron blijft beschikbaar.
- **Lokale opslag:** SQLite-database en clipbestanden op de pc; bestaande `%APPDATA%\GamingApp`-database wordt bij de eerste REPLAYX-start meegenomen naar `%APPDATA%\REPLAYX`.
- **Branding:** REPLAYX-naam en aangeleverde `REPLAYX.ico` zijn gekoppeld aan het EXE-bestand en de hoofdvensterbranding.

## Gedeeltelijk aanwezig

- **Gameprofielen:** games en exe-namen zijn lokaal instelbaar en events zijn per game configureerbaar. Er is nog geen volledig apart opname-/overlay-profiel per game.
- **Updates:** de client leest nu automatisch de nieuwste GitHub-release van `livecoreapp-tech/replayx` uit (HTTPS + SHA-256 verplicht, hash wordt uit de release-tekst gelezen, download via GitHub asset-URL). Controle gebeurt bij starten en elke 4 uur; met "Updates automatisch installeren" (standaard aan) downloadt en installeert de app zichzelf zonder klik — nooit tijdens een opname of bezige clip. Publiceren gebeurt via `.github/workflows/release.yml` (tag pushen) of `scripts/create-release.ps1`. **Bewezen op release v1.0.12:** de SHA-256 in de release-tekst is onafhankelijk geverifieerd als exact de hash van de gepubliceerde zip (`REPLAYX-1.0.12.zip`, 213 691 615 bytes), én de regex van `UpdateService.CheckAsync` haalt precies die hash als eerste 64-hex uit de tekst (geen 64-hex vóór de SHA256-regel). De workflow zet en controleert de release-tekst nu expliciet ná het uploaden (stap "Zet en controleer de release-tekst") met een concurrency-guard per tag — zonder die stap bleef bij een bestaande release de OUDE hash staan terwijl de assets wel vernieuwd waren, waardoor de updater elk pakket zou afkeuren. Ook gefikst: "Setup-SHA256:" liet een losse "Setup-" in de changelog achter. Nog open: EXE is nog niet ondertekend, en een live in-app updatesessie (oud → nieuw versie) is nog niet gedraaid.
- **Installer:** `src/REPLAYXSetup` (WPF, Nederlandstalig, donker/neonrood) bouwt `REPLAYX-Setup-<versie>.exe` — EEN zelfstandig bestand waarin het hele installatiepakket is ingebed. Doelmap standaard `%LOCALAPPDATA%\Programs\REPLAYX` (geen admin nodig), opties voor bureaublad- en menu Start-snelkoppeling, voortgangsbalk, afgeronde-installatiescherm met "Start REPLAYX nu", en een verwijdermodus (`--uninstall`) die ook in Programma's en functies (HKCU-Uninstall-sleutel) staat. Stille modus: `--silent` / `--uninstall --silent`. Installatie wordt geblokkeerd als REPLAYX al uit die map draait. Getest op deze pc: installeren, snelkoppelingen, register, verwijderen en herinstalleren werken (exit 0).
- **Automatische opname:** start nu pas wanneer game-detectie een game vindt. Audio-/videobuffering stopt bij het einde van de gamesessie. Dit is compile-getest, niet runtime-getest in de huidige versie.
- **Audio monitor:** monitoring staat standaard uit en wordt gemigreerd uit bestaande database-instellingen. Windows' eigen optie “Luisteren naar dit apparaat” valt buiten deze instelling.
- **UI-stijl:** eigen REPLAYX rood/zwart thema, gegroepeerde navigatie en vernieuwd dashboard. Dit is niet een pixel-perfecte kopie van Medal; er is nog geen runtime-visuele acceptatietest uitgevoerd.
- **FPS-HUD:** PresentMon-meetcode en een click-through HUD zijn geïntegreerd. De HUD is alleen zichtbaar bij verse FPS-data terwijl het gedetecteerde spel het voorgrondvenster is; bij alt-tab wordt de meting gestopt. Clip-/opnamemeldingen kunnen in dezelfde game-HUD verschijnen. Runtime-validatie in een game ontbreekt nog.

## Nog niet compleet / gekoppeld

- **Volledige opnames:** de huidige recorder is een rolling buffer voor clips; er is nog geen aparte sessie-opname naar een permanent bestand met pauzeren/hervatten, veilige ruimtebewaking en finale mux.
- **FPS-HUD resterend:** per-game stijl/positie, FPS-geschiedenisgrafiek en maximale-FPS-sessiemelding zijn nog niet aangesloten. PresentMon kan ETW/admin-rechten vereisen; live runtime-validatie ontbreekt. De oude afzonderlijke `FpsOverlay`-map mist nog steeds zijn `.csproj`.
- **Live scene/compositie-editor:** geen live game-preview met browserbron, webcambron, gamepad/keyboard-statusbron, automatische invoerwissel of schaal-/crop-preview zoals in de referenties.
- **Cloud:** geen werkende cloudopslag, uploadservice, quota of premium-gating. De aparte PostgreSQL-database op `192.168.1.42` is nog niet gekoppeld aan deze client.
- **Accounts:** geen aanmeld-/registratieflow, wachtwoordhashing, sessiebeheer of account-herstel.
- **Discord:** geen werkende botbackend, server-/kanaalkeuze, auto-upload of handmatige “Send to Discord”-actie. De eerder gedeelde botcredentials moeten worden geroteerd; ze staan niet in deze clientbuild.
- **Abonnementen/betalingen:** geen betaalintegratie, abonnementsvalidatie of watermarkbeleid. Een bankoverschrijving zonder betaalprovider kan niet veilig automatisch worden bevestigd; hiervoor is een PSP/bank-API nodig.
- **Talen:** er is een taalveld in de data, maar geen volledige vertaalcatalogus of taalkeuzescherm voor alle aangevraagde talen.
- **Windows-start/achtergrond:** de installer stelt startup bewust NIET in (geen shell-aanpassing). Er is geen ondertekende opstartregistratie; niet activeren voordat de distributie is goedgekeurd.
- **Verkoopdistributie:** huidige preview en installer zijn niet Authenticode-ondertekend en niet Bitdefender-goedgekeurd. Er is nu wél een installer (eigen wizard, geen MSI), maar nog geen support-/privacy/terms-pakket.

## Huidige artifact

`D:\Documenten\Default Project\build\REPLAYX-Preview-1.0.12\REPLAYX.exe`

Self-contained mapbuild met FFmpeg naast de EXE. Compile: 0 warnings, 0 errors. Niet gestart of geïnstalleerd vanuit deze sessie; live recorder/FPS/clipgedrag is nog niet runtime-getest.