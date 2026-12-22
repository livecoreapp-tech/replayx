using System;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using GamingApp.Models;
using GamingApp.Services;

namespace GamingApp.Pages;

public partial class SettingsPage : UserControl, IAppPage
{
    public SettingsPage()
    {
        InitializeComponent();
        Loaded += (_, _) => Load();
    }

    public void OnActivated() => Load();
    public void OnRefresh() => Load();

    private void Load()
    {
        var s = App.Runtime?.Settings;
        if (s == null) return;
        ServerUrlBox.Text = s.ServerUrl;
        TokenBox.Text = s.ServerToken;
        AutoUpdateCheck.IsChecked = s.AutoCheckUpdates;
        AutoInstallCheck.IsChecked = s.AutoInstallUpdates;
        FpsOverlayCheck.IsChecked = s.FpsOverlayEnabled;
        FpsOverlayStatus.Text = App.Runtime?.Fps?.Status ?? "FPS-bron wordt gecontroleerd.";
        if (FpsStyleCombo.Items.Count == 0)
        {
            FpsStyleCombo.ItemsSource = new[] { "REPLAYX", "NVIDIA GeForce", "Minimal", "Gaming" };
            FpsPositionCombo.ItemsSource = new[] { "Linksboven", "Rechtsboven", "Linksonder", "Rechtsonder", "Boven midden", "Midden" };
            FpsBackgroundCombo.ItemsSource = new[] { "Dark", "Transparent", "Green", "Red" };
        }
        FpsStyleCombo.SelectedItem = FpsStyleCombo.Items.Contains(s.FpsOverlayStyle) ? s.FpsOverlayStyle : "REPLAYX";
        FpsPositionCombo.SelectedItem = FpsPositionCombo.Items.Contains(s.FpsOverlayPosition) ? s.FpsOverlayPosition : "Rechtsboven";
        FpsBackgroundCombo.SelectedItem = FpsBackgroundCombo.Items.Contains(s.FpsOverlayBackground) ? s.FpsOverlayBackground : "Dark";
        FpsShowCpuCheck.IsChecked = s.FpsOverlayShowCpu;
        FpsShowGpuCheck.IsChecked = s.FpsOverlayShowGpu;
        FpsShowRamCheck.IsChecked = s.FpsOverlayShowRam;
        SyncCheck.IsChecked = s.SyncToServer;
        ClipsRootBox.Text = string.IsNullOrWhiteSpace(s.ClipsRoot)
            ? AppPaths.DefaultClipsRoot()
            : s.ClipsRoot;
        BufferBox.Text = s.BufferMinutes.ToString();
        FpsBox.Text = s.Fps.ToString();
        BitrateBox.Text = s.VideoBitrateKbps.ToString();
        if (ClipDurationCombo.Items.Count == 0)
        {
            foreach (var seconds in new[] { "15", "30", "45", "60", "90", "120", "Aangepast" })
                ClipDurationCombo.Items.Add(seconds);
        }
        string duration = s.ManualClipSeconds.ToString();
        ClipDurationCombo.SelectedItem = ClipDurationCombo.Items.Contains(duration) ? duration : "Aangepast";
        ClipDurationCustom.Text = duration;
        ClipDurationCustom.Visibility = ClipDurationCombo.SelectedItem as string == "Aangepast"
            ? Visibility.Visible : Visibility.Collapsed;
        AutoRecordCheck.IsChecked = s.AutoRecordOnStart;

        if (RetentionUnitCombo.Items.Count == 0)
            foreach (var u in new[] { "minuten", "uren", "dagen", "weken", "maanden", "jaren" })
                RetentionUnitCombo.Items.Add(u);
        RetentionAmountBox.Text = s.ClipRetentionAmount.ToString();
        RetentionUnitCombo.SelectedItem = s.ClipRetentionUnit;

        PathsText.Text = $"Data: {AppPaths.Root}";
        try
        {
            long size = 0;
            if (File.Exists(AppPaths.DbFile)) size = new FileInfo(AppPaths.DbFile).Length;
            int clips = Database.Instance.GetClips().Count;
            DbText.Text = $"Database: {clips} clips · {size / 1024.0 / 1024.0:0.0} MB · {AppPaths.DbFile}";
        }
        catch { DbText.Text = $"Database: {AppPaths.DbFile}"; }

        var ff = FFmpegLocator.Get();
        FfmpegText.Text = ff.Available
            ? $"ffmpeg: {ff.VersionLine} · encoder {ff.Encoder}"
            : "ffmpeg: NIET gevonden - plaats ffmpeg.exe naast REPLAYX.exe";
    }

    private void ClipDuration_Changed(object sender, SelectionChangedEventArgs e)
    {
        ClipDurationCustom.Visibility = ClipDurationCombo.SelectedItem as string == "Aangepast"
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var rt = App.Runtime;
        if (rt == null) return;
        var s = rt.Settings;
        s.ServerUrl = ServerUrlBox.Text.Trim().TrimEnd('/');
        s.ServerToken = TokenBox.Text.Trim();
        s.AutoCheckUpdates = AutoUpdateCheck.IsChecked == true;
        s.AutoInstallUpdates = AutoInstallCheck.IsChecked == true;
        s.FpsOverlayEnabled = FpsOverlayCheck.IsChecked == true;
        s.FpsOverlayStyle = FpsStyleCombo.SelectedItem as string ?? "REPLAYX";
        s.FpsOverlayPosition = FpsPositionCombo.SelectedItem as string ?? "Rechtsboven";
        s.FpsOverlayBackground = FpsBackgroundCombo.SelectedItem as string ?? "Dark";
        s.FpsOverlayShowCpu = FpsShowCpuCheck.IsChecked == true;
        s.FpsOverlayShowGpu = FpsShowGpuCheck.IsChecked == true;
        s.FpsOverlayShowRam = FpsShowRamCheck.IsChecked == true;
        s.SyncToServer = SyncCheck.IsChecked == true;
        s.ClipsRoot = ClipsRootBox.Text.Trim();
        if (int.TryParse(BufferBox.Text, out var bm)) s.BufferMinutes = Math.Clamp(bm, 1, 120);
        if (ClipDurationCombo.SelectedItem is string preset && preset != "Aangepast" && int.TryParse(preset, out var presetSeconds))
            s.ManualClipSeconds = presetSeconds;
        else if (ClipDurationCombo.SelectedItem as string == "Aangepast" &&
                 int.TryParse(ClipDurationCustom.Text, out var customSeconds))
            s.ManualClipSeconds = Math.Clamp(customSeconds, 1, 900);
        if (int.TryParse(FpsBox.Text, out var fps)) s.Fps = Math.Clamp(fps, 10, 240);
        if (int.TryParse(BitrateBox.Text, out var br)) s.VideoBitrateKbps = Math.Clamp(br, 500, 100000);
        s.AutoRecordOnStart = AutoRecordCheck.IsChecked == true;
        if (int.TryParse(RetentionAmountBox.Text, out var ra)) s.ClipRetentionAmount = Math.Clamp(ra, 0, 3650);
        if (RetentionUnitCombo.SelectedItem is string unit) s.ClipRetentionUnit = unit;
        rt.ApplySettings(s);
        rt.Notify("Instellingen opgeslagen");
        try { rt.CleanupOldClips(); } catch { }
        Load();
    }

    private async void Test_Click(object sender, RoutedEventArgs e)
    {
        TestResult.Text = "Testen...";
        TestResult.Foreground = (System.Windows.Media.Brush)FindResource("B.Muted");
        try
        {
            var api = new ApiClient
            {
                BaseUrl = ServerUrlBox.Text.Trim().TrimEnd('/'),
                Token = TokenBox.Text.Trim()
            };
            var health = await api.GetJsonAsync<System.Text.Json.JsonElement>("api/health");
            TestResult.Text = "Verbinding OK: " + health.ToString();
            TestResult.Foreground = (System.Windows.Media.Brush)FindResource("B.Accent2");
        }
        catch (Exception ex)
        {
            TestResult.Text = "Mislukt: " + ex.Message;
            TestResult.Foreground = (System.Windows.Media.Brush)FindResource("B.Danger");
        }
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog { Title = "Kies de clip map" };
        if (dlg.ShowDialog() == true) ClipsRootBox.Text = dlg.FolderName;
    }

    private void OpenClips_Click(object sender, RoutedEventArgs e)
        => OpenPath(ClipsRootBox.Text, true);

    private void OpenLogs_Click(object sender, RoutedEventArgs e) => OpenPath(AppPaths.LogDir, true);

    private void OpenBuffer_Click(object sender, RoutedEventArgs e) => OpenPath(AppPaths.BufferDir, true);

    private static void OpenPath(string path, bool create)
    {
        try
        {
            if (create) Directory.CreateDirectory(path);
            if (!Directory.Exists(path)) return;
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) { App.Runtime?.Notify("Openen mislukt: " + ex.Message); }
    }
}
