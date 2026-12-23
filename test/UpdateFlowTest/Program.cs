using System;
using System.IO;
using System.Threading.Tasks;
using GamingApp.Services;

// Stub van GamingApp.Models.VersionInfo (zelfde velden als het echte model;
// Models.cs zelf wordt niet meegenomen omdat die WPF-afhankelijkheden heeft).
namespace GamingApp.Models
{
    public class VersionInfo
    {
        public string App { get; set; } = "replayx";
        public string Version { get; set; } = "0.0.0";
        public string Changelog { get; set; } = "";
        public string Url { get; set; } = "";
        public string Sha256 { get; set; } = "";
        public long Size { get; set; }
        public bool Mandatory { get; set; }
        public DateTime? PublishedUtc { get; set; }
    }
}

namespace UpdateFlowTest
{
    /// <summary>
    /// Live test van de REPLAYX-updateflow met de echte productcode en de echte GitHub-API.
    ///
    /// Gebruik:
    ///   dotnet run -c Release                  -> algemene checks (toekomstbestendig)
    ///   dotnet run -c Release -- 1.0.16 afdd.. -> extra asserties op versie en hash
    ///
    /// Getest: CheckAsync (release ophalen, zip kiezen, SHA-256 uit body, IsNewer),
    /// DownloadAsync (downloaden, hash verifiëren, extracten, REPLAYX.exe controleren).
    /// Niet getest: InstallAndRestart (doodt het eigen proces — niet geschikt voor een test).
    /// </summary>
    internal static class Program
    {
        private static int _failures;

        private static void Check(bool ok, string label)
        {
            Console.WriteLine((ok ? "  [OK]   " : "  [FOUT] ") + label);
            if (!ok) _failures++;
        }

        private static async Task<int> Main(string[] args)
        {
            string expectVersion = args.Length > 0 ? args[0] : null;
            string expectSha = args.Length > 1 ? args[1] : null;

            Console.WriteLine("=== REPLAYX update-flow test (echte code, echte GitHub-API) ===\n");

            // ── Stap 1: CheckAsync zoals AppRuntime die aanmaakt ──────────
            Console.WriteLine("Stap 1: CheckAsync tegen releases/latest");
            var api = new ApiClient { BaseUrl = "https://api.github.com" };
            var svc = new UpdateService(api);

            Console.WriteLine($"  CurrentVersion (assembly): {svc.CurrentVersion}");
            Check(!string.IsNullOrEmpty(svc.CurrentVersion), "assembly-versie is uitgelezen");

            var latest = await svc.CheckAsync();
            if (!string.IsNullOrEmpty(svc.LastError)) Console.WriteLine("  LastError: " + svc.LastError);

            Check(string.IsNullOrEmpty(svc.LastError), "geen fout bij de check");
            Check(svc.UpdateAvailable, $"update beschikbaar ({svc.CurrentVersion} -> nieuwste release)");
            Check(latest != null, "Latest is gevuld");
            if (latest != null)
            {
                Console.WriteLine($"  Gevonden versie: {latest.Version}");
                Console.WriteLine($"  URL: {latest.Url}");
                Console.WriteLine($"  SHA256: {latest.Sha256}");
                Console.WriteLine($"  Size: {latest.Size}");
                Check(UpdateService.IsNewer(latest.Version, svc.CurrentVersion),
                    "gevonden versie is daadwerkelijk nieuwere dan huidige versie");
                Check(latest.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase), "download-URL is HTTPS");
                Check(latest.Sha256 != null && latest.Sha256.Length == 64, "SHA-256 is 64 tekens");
                Check(latest.Size > 0, "asset-grootte > 0");
                Check(!string.IsNullOrWhiteSpace(latest.Changelog), "changelog bevat tekst");
                if (expectVersion != null)
                    Check(latest.Version == expectVersion, $"versie is {expectVersion}");
                if (expectSha != null)
                    Check(latest.Sha256 == expectSha.ToLowerInvariant(), "SHA-256 komt overeen met de opgegeven waarde");
                Console.WriteLine("  Changelog (eerste 200 tekens): " +
                    (latest.Changelog ?? "").Replace("\r", "").Replace("\n", " ").Substring(0,
                    Math.Min(200, (latest.Changelog ?? "").Length)));
            }

            // ── Stap 2: IsNewer randgevallen ─────────────────────────────
            Console.WriteLine("\nStap 2: IsNewer");
            Check(UpdateService.IsNewer("1.0.16", "1.0.15"), "1.0.16 > 1.0.15");
            Check(!UpdateService.IsNewer("1.0.16", "1.0.16"), "1.0.16 == 1.0.16 is niet nieuwer");
            Check(!UpdateService.IsNewer("1.0.15", "1.0.16"), "1.0.15 < 1.0.16");
            Check(!UpdateService.IsNewer("1.0.9", "1.0.16"), "1.0.9 < 1.0.16 (numeriek, niet lexicaal)");
            Check(UpdateService.IsNewer("1.0.17", "1.0.16"), "1.0.17 > 1.0.16");
            Check(UpdateService.IsNewer("2.0.0", "1.9.9"), "2.0.0 > 1.9.9");

            // ── Stap 3: DownloadAsync + SHA-verificatie + extract (echte code) ──
            Console.WriteLine("\nStap 3: DownloadAsync (groot pakket) + hash-verificatie + extract");
            try
            {
                string extractDir = await svc.DownloadAsync(new Progress<double>());
                Console.WriteLine("  Extractmap: " + extractDir);
                Check(File.Exists(Path.Combine(extractDir, "REPLAYX.exe")), "REPLAYX.exe zit in het pakket");

                // Onafhankelijk de hash van de gedownloade zip controleren
                string zip = Path.Combine(AppPaths.UpdateDir, "REPLAYX-update.zip");
                Check(File.Exists(zip), "zip is bewaard voor hash-controle");
                if (File.Exists(zip) && latest != null)
                {
                    using var sha = System.Security.Cryptography.SHA256.Create();
                    using var fs = File.OpenRead(zip);
                    string h = Convert.ToHexString(await sha.ComputeHashAsync(fs)).ToLowerInvariant();
                    Check(h == latest.Sha256.Trim().ToLowerInvariant(),
                        "onafhankelijke hash van de gedownloade zip klopt met de release-hash");
                }

                // Opruimen zodat een echte update later een schone start heeft
                try { Directory.Delete(extractDir, true); } catch { }
                try { File.Delete(zip); } catch { }
                Console.WriteLine("  (tijdelijke updatebestanden opgeruimd)");
            }
            catch (Exception ex)
            {
                Check(false, "DownloadAsync mislukt: " + ex.Message);
            }

            Console.WriteLine("\n=== " + (_failures == 0 ? "ALLE TESTS GESLAAGD" : _failures + " TEST(S) MISLUKT") + " ===");
            return _failures == 0 ? 0 : 1;
        }
    }
}
