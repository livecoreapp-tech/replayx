using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using GamingApp.Models;

namespace GamingApp.Services;

public sealed class UpdateService
{
    private readonly ApiClient _api;

    public VersionInfo Latest { get; private set; }
    public bool UpdateAvailable { get; private set; }
    public string LastError { get; private set; } = "";
    public string CurrentVersion { get; }
    private string _verifiedPackageDirectory = "";
    public event Action StateChanged;

    public UpdateService(ApiClient api)
    {
        _api = api;
        var v = Assembly.GetExecutingAssembly().GetName().Version;
        CurrentVersion = v == null ? "1.0.0" : $"{v.Major}.{v.Minor}.{v.Build}";
    }

    private static int[] ParseVer(string v)
    {
        var parts = (v ?? "0").Split('.');
        var result = new int[3];
        for (int i = 0; i < 3; i++)
            result[i] = i < parts.Length && int.TryParse(parts[i].Trim(), out var n) ? n : 0;
        return result;
    }

    public static bool IsNewer(string candidate, string current)
    {
        var a = ParseVer(candidate);
        var b = ParseVer(current);
        for (int i = 0; i < 3; i++)
        {
            if (a[i] > b[i]) return true;
            if (a[i] < b[i]) return false;
        }
        return false;
    }

    private bool IsHttpsDownload(string value)
        => Uri.TryCreate(value, UriKind.Absolute, out var absolute) &&
           absolute.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

    private static bool IsSha256(string value)
        => value != null && value.Length == 64 && value.All(Uri.IsHexDigit);

    // Model van de GitHub "latest release" API (veldnamen exact zoals GitHub ze teruggeeft)
    private sealed class GitHubAsset
    {
        public string Name { get; set; } = "";
        public string Browser_download_url { get; set; } = "";
        public long Size { get; set; }
    }

    private sealed class GitHubReleaseInfo
    {
        public string Tag_name { get; set; } = "";
        public string Body { get; set; } = "";
        public List<GitHubAsset> Assets { get; set; } = new();
    }

    public async Task<VersionInfo> CheckAsync()
    {
        try
        {
            // 1️⃣  Haal de nieuwste GitHub-release op (publieke repo, geen token nodig)
            var release = await _api.GetJsonAsync<GitHubReleaseInfo>(
                "repos/livecoreapp-tech/replayx/releases/latest");

            string tag = (release.Tag_name ?? "").Trim();
            string version = tag.StartsWith("v", StringComparison.OrdinalIgnoreCase)
                ? tag.Substring(1)
                : tag;

            // 2️⃣  Kies de update-zip (asset met .zip in de naam)
            var asset = (release.Assets ?? new List<GitHubAsset>())
                .FirstOrDefault(a => (a.Name ?? "").EndsWith(".zip", StringComparison.OrdinalIgnoreCase));
            if (asset == null)
                throw new InvalidOperationException("Update afgewezen: release bevat geen zip-bestand.");
            if (!IsHttpsDownload(asset.Browser_download_url))
                throw new InvalidOperationException("Update afgewezen: de download-URL gebruikt geen HTTPS.");

            // 3️⃣  SHA-256 staat als 64-hex-tekens in de release-tekst (changelog)
            string body = release.Body ?? "";
            var match = Regex.Match(body, "[0-9a-fA-F]{64}");
            if (!match.Success)
                throw new InvalidOperationException("Update afgewezen: release-tekst bevat geen geldige SHA-256.");
            string sha256 = match.Value.ToLowerInvariant();

            string changelog = Regex.Replace(body, "[0-9a-fA-F]{64}", "")
                // Setup-SHA256 vóór SHA256 afhandelen: "Setup-SHA256:" bevat "SHA256:",
                // anders blijft er een losse "Setup-" in de changelog staan.
                .Replace("Setup-SHA256:", "", StringComparison.OrdinalIgnoreCase)
                .Replace("SHA-256:", "", StringComparison.OrdinalIgnoreCase)
                .Replace("SHA256:", "", StringComparison.OrdinalIgnoreCase)
                .Trim();

            if (IsNewer(version, CurrentVersion))
            {
                Latest = new VersionInfo
                {
                    App = "replayx",
                    Version = version,
                    Changelog = changelog,
                    Url = asset.Browser_download_url,
                    Sha256 = sha256,
                    Size = asset.Size,
                };
                UpdateAvailable = true;
            }
            else
            {
                Latest = null;
                UpdateAvailable = false;
            }

            LastError = "";
        }
        catch (Exception ex)
        {
            UpdateAvailable = false;
            LastError = ex.Message;
            Latest = null;
        }
        finally
        {
            StateChanged?.Invoke();
        }

        return Latest;
    }

    /// <summary>Downloadt het updatepakket en extraheert het. Retourneert de extractmap.</summary>
    public async Task<string> DownloadAsync(IProgress<double> progress)
    {
        if (Latest == null) throw new Exception("Geen update informatie");
        string url = Latest.Url;
        if (!IsHttpsDownload(url)) throw new InvalidOperationException("Update afgewezen: HTTPS is verplicht.");
        if (!IsSha256(Latest.Sha256)) throw new InvalidOperationException("Update afgewezen: geldige SHA-256 ontbreekt.");

        string zip = Path.Combine(AppPaths.UpdateDir, "REPLAYX-update.zip");
        if (File.Exists(zip)) File.Delete(zip);
        await _api.DownloadAsync(url, zip, progress);

        using (var sha = SHA256.Create())
        using (var fs = File.OpenRead(zip))
        {
            var hash = Convert.ToHexString(await sha.ComputeHashAsync(fs)).ToLowerInvariant();
            if (!hash.Equals(Latest.Sha256.Trim().ToLowerInvariant(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("SHA256-controle mislukt; update niet geïnstalleerd.");
        }

        string extractDir = Path.Combine(AppPaths.UpdateDir, "extracted");
        if (Directory.Exists(extractDir)) Directory.Delete(extractDir, true);
        Directory.CreateDirectory(extractDir);
        ZipFile.ExtractToDirectory(zip, extractDir, overwriteFiles: true);
        if (!File.Exists(Path.Combine(extractDir, "REPLAYX.exe")))
            throw new InvalidOperationException("Updatepakket mist REPLAYX.exe.");
        _verifiedPackageDirectory = Path.GetFullPath(extractDir);
        return _verifiedPackageDirectory;
    }

    /// <summary>Schrijft een updater-script, start het en sluit de app af.</summary>
    public void InstallAndRestart(string extractDir, Action shutdown)
    {
        string expected = Path.GetFullPath(Path.Combine(AppPaths.UpdateDir, "extracted"));
        string supplied = Path.GetFullPath(extractDir ?? "");
        if (string.IsNullOrEmpty(_verifiedPackageDirectory) ||
            !supplied.Equals(expected, StringComparison.OrdinalIgnoreCase) ||
            !supplied.Equals(_verifiedPackageDirectory, StringComparison.OrdinalIgnoreCase) ||
            !File.Exists(Path.Combine(supplied, "REPLAYX.exe")))
            throw new InvalidOperationException("Updatepakket is niet door REPLAYX geverifieerd.");

        string appDir = AppContext.BaseDirectory;
        string exeName = "REPLAYX.exe";
        string pid = Environment.ProcessId.ToString();
        string script = Path.Combine(AppPaths.UpdateDir, "apply_update.cmd");

        var sb = new StringBuilder();
        sb.AppendLine("@echo off");
        sb.AppendLine("chcp 65001 >nul");
        sb.AppendLine("setlocal");
        sb.AppendLine(":wait");
        sb.AppendLine($"tasklist /FI \"PID eq {pid}\" 2>nul | findstr /I \"{pid}\" >nul");
        sb.AppendLine("if not errorlevel 1 (");
        sb.AppendLine("  timeout /t 1 /nobreak >nul");
        sb.AppendLine("  goto wait");
        sb.AppendLine(")");
        sb.AppendLine($"xcopy /E /Y /I \"{extractDir}\\*\" \"{appDir}\" >nul");
        sb.AppendLine($"start \"\" \"{Path.Combine(appDir, exeName)}\"");
        sb.AppendLine("del \"%~f0\"");
        File.WriteAllText(script, sb.ToString(), new UTF8Encoding(false));

        var psi = new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c \"{script}\"",
            UseShellExecute = true,
            CreateNoWindow = false,
            WorkingDirectory = AppPaths.UpdateDir
        };
        Process.Start(psi);
        StateChanged?.Invoke();
        shutdown?.Invoke();
    }
}
