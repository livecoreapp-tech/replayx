using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;

namespace REPLAYXSetup;

public partial class SetupWindow : Window
{
    private const string PayloadResource = "payload.zip";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\REPLAYX";

    private readonly bool _uninstallMode;
    private string _installedDir = "";

    private sealed class Result
    {
        public int Code;
        public string Error = "";
    }

    public SetupWindow(bool uninstall)
    {
        InitializeComponent();
        _uninstallMode = uninstall;

        string version = TrimVersion(Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "?");
        VersionText.Text = $"Versie {version} · installer voor Windows (x64)";
        WelcomeSizeText.Text = "Pakket: " + PackageSizeText();

        string dir = DefaultInstallDir();
        InstallDirBox.Text = dir;
        RemoveInfoText.Text = "Map: " + dir;

        SetStage(_uninstallMode ? "remove" : "welcome");
    }

    // ---------------------------------------------------------- stappen

    private void SetStage(string stage)
    {
        WelcomePanel.Visibility = stage == "welcome" ? Visibility.Visible : Visibility.Collapsed;
        RemovePanel.Visibility = stage == "remove" ? Visibility.Visible : Visibility.Collapsed;
        ProgressPanel.Visibility = stage == "progress" ? Visibility.Visible : Visibility.Collapsed;
        DonePanel.Visibility = stage == "done" ? Visibility.Visible : Visibility.Collapsed;

        CancelBtn.Visibility = stage == "welcome" || stage == "remove" ? Visibility.Visible : Visibility.Collapsed;
        InstallBtn.Visibility = stage == "welcome" ? Visibility.Visible : Visibility.Collapsed;
        RemoveBtn.Visibility = stage == "remove" ? Visibility.Visible : Visibility.Collapsed;
        FinishBtn.Visibility = stage == "done" ? Visibility.Visible : Visibility.Collapsed;

        CloseBtn.IsEnabled = stage != "progress";
    }

    private static string TrimVersion(string v)
    {
        var parts = v.Split('.');
        return parts.Length > 3 ? string.Join(".", parts.Take(3)) : v;
    }

    private static string DefaultInstallDir() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Programs", "REPLAYX");

    private string PackageSizeText()
    {
        try
        {
            using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(PayloadResource);
            if (s == null) return "niet beschikbaar (dev-build)";
            double mb = s.Length / (1024.0 * 1024.0);
            return $"{mb:0} MB";
        }
        catch
        {
            return "onbekend";
        }
    }

    private void ShowWelcomeError(string message)
    {
        WelcomeErrorText.Text = message;
        WelcomeErrorText.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowRemoveError(string message)
    {
        RemoveErrorText.Text = message;
        RemoveErrorText.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    // ---------------------------------------------------------- titelbalk

    private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        try { DragMove(); } catch { }
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e)
    {
        if (CloseBtn.IsEnabled) Application.Current.Shutdown();
    }

    private void CancelBtn_Click(object sender, RoutedEventArgs e) => CloseBtn_Click(sender, e);

    // ---------------------------------------------------------- installeren

    private void BrowseBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dlg = new OpenFolderDialog
            {
                Title = "Kies de installatiemap",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                Multiselect = false
            };
            if (dlg.ShowDialog(this) == true)
                InstallDirBox.Text = dlg.FolderName;
        }
        catch (Exception ex)
        {
            ShowWelcomeError("Kiezen van een map mislukt: " + ex.Message);
        }
    }

    private async void InstallBtn_Click(object sender, RoutedEventArgs e)
    {
        string dir = (InstallDirBox.Text ?? "").Trim().Trim('"');
        if (dir.Length == 0) { ShowWelcomeError("Kies een installatiemap."); return; }
        if (dir.StartsWith(@"\\", StringComparison.Ordinal))
        {
            ShowWelcomeError("Kies een map op deze pc, geen netwerkmap.");
            return;
        }

        ShowWelcomeError("");
        SetStage("progress");
        ProgressTitle.Text = "REPLAYX installeren";
        StatusText.Text = "Voorbereiden...";
        Bar.Value = 0;
        PercentText.Text = "0 %";

        bool desktop = DesktopChk.IsChecked == true;
        bool startMenu = StartMenuChk.IsChecked == true;
        var status = new Progress<string>(s => StatusText.Text = s);
        var progress = new Progress<double>(p =>
        {
            Bar.Value = p;
            PercentText.Text = $"{p:0} %";
        });

        Result res;
        try
        {
            res = await Task.Run(() => DoInstall(dir, desktop, startMenu, status, progress));
        }
        catch (Exception ex)
        {
            res = new Result { Code = 1, Error = ex.Message };
        }

        if (res.Code != 0)
        {
            SetStage("welcome");
            ShowWelcomeError(res.Error);
            return;
        }

        _installedDir = dir;
        DoneTitle.Text = "Installatie voltooid";
        DoneText.Text = "REPLAYX is geïnstalleerd in:\n" + dir;
        LaunchPanel.Visibility = Visibility.Visible;
        SetStage("done");
    }

    private void FinishBtn_Click(object sender, RoutedEventArgs e)
    {
        if (LaunchPanel.Visibility == Visibility.Visible &&
            LaunchChk.IsChecked == true &&
            !string.IsNullOrEmpty(_installedDir))
        {
            string exe = Path.Combine(_installedDir, "REPLAYX.exe");
            try
            {
                if (File.Exists(exe))
                    Process.Start(new ProcessStartInfo(exe) { WorkingDirectory = _installedDir });
            }
            catch { }
        }
        Application.Current.Shutdown();
    }

    // ---------------------------------------------------------- verwijderen

    private async void RemoveBtn_Click(object sender, RoutedEventArgs e)
    {
        ShowRemoveError("");
        SetStage("progress");
        ProgressTitle.Text = "REPLAYX verwijderen";
        StatusText.Text = "Voorbereiden...";
        Bar.Value = 0;
        PercentText.Text = "0 %";

        string dir = DefaultInstallDir();
        var status = new Progress<string>(s => StatusText.Text = s);

        Result res;
        try
        {
            res = await Task.Run(() => DoUninstall(dir, status));
        }
        catch (Exception ex)
        {
            res = new Result { Code = 1, Error = ex.Message };
        }

        if (res.Code != 0)
        {
            SetStage("remove");
            ShowRemoveError(res.Error);
            return;
        }

        _installedDir = "";
        DoneTitle.Text = "REPLAYX is verwijderd";
        DoneText.Text = "Het programma is van deze pc verwijderd. Je clips en instellingen zijn bewaard.";
        LaunchPanel.Visibility = Visibility.Collapsed;
        SetStage("done");
    }

    // ---------------------------------------------------------- kern (installatie)

    private static Result Fail(string message) => new Result { Code = 1, Error = message };

    /// <summary>Blokkeert alleen als er een REPLAYX uit de doelmap draait (dat bestand kan dan niet vervangen worden).</summary>
    private static bool TargetInUse(string dir)
    {
        string root;
        try { root = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar); }
        catch { return true; }

        foreach (var proc in Process.GetProcessesByName("REPLAYX"))
        {
            try
            {
                string exe = proc.MainModule?.FileName;
                if (string.IsNullOrEmpty(exe)) continue;   // niet uit te lezen -> niet blokkeren
                string full = Path.GetFullPath(exe);
                if (full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Path.GetDirectoryName(full), root, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch { }
        }
        return false;
    }

    private static Result DoInstall(string dir, bool desktop, bool startMenu,
        IProgress<string> status, IProgress<double> progress)
    {
        if (TargetInUse(dir))
            return Fail("REPLAYX draait al uit deze map. Sluit het programma eerst en probeer opnieuw.");

        try
        {
            status?.Report("Bestanden uitpakken...");

            string root = Path.GetFullPath(dir);
            Directory.CreateDirectory(root);

            using (var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(PayloadResource))
            {
                if (stream == null)
                    return Fail("Deze installer bevat het installatiepakket niet. Download hem opnieuw.");

                using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
                var entries = zip.Entries
                    .Where(en => !string.IsNullOrEmpty(en.FullName) && !en.FullName.EndsWith("/"))
                    .ToList();
                if (entries.Count == 0)
                    return Fail("Het installatiepakket is leeg.");

                int done = 0;
                foreach (var entry in entries)
                {
                    string rel = entry.FullName.Replace('\\', '/');
                    string dest = Path.GetFullPath(Path.Combine(root,
                        rel.Replace('/', Path.DirectorySeparatorChar)));
                    if (!dest.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        return Fail("Het pakket bevat een ongeldige map: " + rel);

                    Directory.CreateDirectory(Path.GetDirectoryName(dest));
                    entry.ExtractToFile(dest, overwrite: true);

                    done++;
                    if (done % 2 == 0 || done == entries.Count)
                    {
                        double p = done * 100.0 / entries.Count;
                        progress?.Report(p);
                        status?.Report($"Bestanden uitpakken... ({done}/{entries.Count})");
                    }
                }
            }

            string exe = Path.Combine(root, "REPLAYX.exe");
            if (!File.Exists(exe))
                return Fail("Het pakket bevat geen REPLAYX.exe.");

            if (startMenu)
            {
                status?.Report("Snelkoppeling in het menu Start maken...");
                CreateShortcut(Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                    "REPLAYX", "REPLAYX.lnk"), exe, root, "REPLAYX - Game Recorder");
            }

            if (desktop)
            {
                status?.Report("Snelkoppeling op het bureaublad maken...");
                CreateShortcut(Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    "REPLAYX.lnk"), exe, root, "REPLAYX - Game Recorder");
            }

            status?.Report("Programma registreren...");
            WriteUninstallEntry(root, exe);

            progress?.Report(100);
            status?.Report("Klaar");
            return new Result { Code = 0 };
        }
        catch (Exception ex)
        {
            return Fail("Installatie mislukt: " + ex.Message);
        }
    }

    private static Result DoUninstall(string dir, IProgress<string> status)
    {
        if (TargetInUse(dir))
            return Fail("REPLAYX draait nog uit deze map. Sluit het programma eerst.");

        try
        {
            if (Directory.Exists(dir) && !File.Exists(Path.Combine(dir, "REPLAYX.exe")))
                return Fail("Deze map bevat geen REPLAYX-installatie: " + dir);

            status?.Report("Snelkoppelingen verwijderen...");
            TryDeleteFile(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "REPLAYX.lnk"));
            string startMenuDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Programs), "REPLAYX");
            TryDeleteFile(Path.Combine(startMenuDir, "REPLAYX.lnk"));
            try { if (Directory.Exists(startMenuDir)) Directory.Delete(startMenuDir, false); } catch { }

            status?.Report("Registratie verwijderen...");
            try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }

            if (Directory.Exists(dir))
            {
                status?.Report("Bestanden verwijderen...");
                try
                {
                    Directory.Delete(dir, true);
                }
                catch (Exception ex)
                {
                    return Fail("De installatiemap kon niet volledig verwijderd worden: " + ex.Message +
                                "\nSluit eventueel open programma's uit die map en probeer opnieuw.");
                }
            }

            status?.Report("Klaar");
            return new Result { Code = 0 };
        }
        catch (Exception ex)
        {
            return Fail("Verwijderen mislukt: " + ex.Message);
        }
    }

    // ---------------------------------------------------------- hulpjes

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void CreateShortcut(string lnkPath, string target, string workDir, string description)
    {
        string dir = Path.GetDirectoryName(lnkPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        Type shellType = Type.GetTypeFromProgID("WScript.Shell")
            ?? throw new InvalidOperationException("Snelkoppelingen worden niet ondersteund op dit systeem.");
        object shell = Activator.CreateInstance(shellType);
        object lnk = shellType.InvokeMember("CreateShortcut",
            BindingFlags.InvokeMethod | BindingFlags.Public | BindingFlags.Instance,
            null, shell, new object[] { lnkPath });

        Type lnkType = lnk.GetType();
        lnkType.InvokeMember("TargetPath",
            BindingFlags.SetProperty | BindingFlags.Public | BindingFlags.Instance, null, lnk, new object[] { target });
        lnkType.InvokeMember("WorkingDirectory",
            BindingFlags.SetProperty | BindingFlags.Public | BindingFlags.Instance, null, lnk, new object[] { workDir });
        lnkType.InvokeMember("Description",
            BindingFlags.SetProperty | BindingFlags.Public | BindingFlags.Instance, null, lnk, new object[] { description });
        lnkType.InvokeMember("IconLocation",
            BindingFlags.SetProperty | BindingFlags.Public | BindingFlags.Instance, null, lnk, new object[] { target + ",0" });
        lnkType.InvokeMember("Save",
            BindingFlags.InvokeMethod | BindingFlags.Public | BindingFlags.Instance, null, lnk, null);
    }

    private static void WriteUninstallEntry(string dir, string exe)
    {
        long bytes = 0;
        try
        {
            bytes = new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);
        }
        catch { }

        using var key = Registry.CurrentUser.CreateSubKey(UninstallKey);
        if (key == null)
            throw new InvalidOperationException("De registratie kon niet bijgewerkt worden.");

        string fileVersion = FileVersionInfo.GetVersionInfo(exe).FileVersion ?? "1.0";
        string setup = Environment.ProcessPath ?? "";

        key.SetValue("DisplayName", "REPLAYX");
        key.SetValue("DisplayVersion", fileVersion);
        key.SetValue("Publisher", "REPLAYX");
        key.SetValue("DisplayIcon", exe);
        key.SetValue("InstallLocation", dir);
        if (!string.IsNullOrEmpty(setup))
        {
            key.SetValue("UninstallString", $"\"{setup}\" --uninstall");
            key.SetValue("QuietUninstallString", $"\"{setup}\" --uninstall --silent");
        }
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        key.SetValue("EstimatedSize", (int)Math.Min(int.MaxValue, bytes / 1024), RegistryValueKind.DWord);
    }

    // ---------------------------------------------------------- stille modus

    /// <summary>Installatie of verwijdering zonder venster (voor scripts/automatisering).</summary>
    public static int RunSilent(bool uninstall)
    {
        try
        {
            string dir = DefaultInstallDir();

            if (uninstall)
            {
                var res = DoUninstall(dir, null);
                if (res.Code != 0)
                {
                    MessageBox.Show(res.Error, "REPLAYX Setup", MessageBoxButton.OK, MessageBoxImage.Error);
                    return res.Code;
                }
                return 0;
            }

            var install = DoInstall(dir, true, true, null, null);
            if (install.Code != 0)
            {
                MessageBox.Show(install.Error, "REPLAYX Setup", MessageBoxButton.OK, MessageBoxImage.Error);
                return install.Code;
            }
            return 0;
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "REPLAYX Setup", MessageBoxButton.OK, MessageBoxImage.Error);
            return 1;
        }
    }
}
