using System;
using System.Windows;
using System.Windows.Controls;
using GamingApp.Models;
using GamingApp.Services;

namespace GamingApp.Pages;

public partial class UpdatesPage : UserControl, IAppPage
{
    public UpdatesPage()
    {
        InitializeComponent();
        Loaded += (_, _) => Load();
    }

    public void OnActivated() => Load();
    public void OnRefresh() => Load();

    private void Load()
    {
        var rt = App.Runtime;
        if (rt == null) return;
        var u = rt.Updates;
        CurrentVersionText.Text = u.CurrentVersion;
        ServerVersionText.Text = u.Latest?.Version ?? "-";
        ServerInfoText.Text = $"Server: {rt.Settings.ServerUrl} · app: gamingapp";
        ApplyStatus();
        if (u.Latest != null && !string.IsNullOrWhiteSpace(u.Latest.Changelog))
            ChangelogText.Text = u.Latest.Changelog;
    }

    private void ApplyStatus()
    {
        var u = App.Runtime?.Updates;
        if (u == null) return;
        if (u.UpdateAvailable)
        {
            StatusText.Text = $"Update beschikbaar: {u.Latest.Version}";
            StatusText.Foreground = (System.Windows.Media.Brush)FindResource("B.Warn");
            InstallBtn.IsEnabled = true;
        }
        else if (!string.IsNullOrEmpty(u.LastError))
        {
            StatusText.Text = "Fout: " + u.LastError;
            StatusText.Foreground = (System.Windows.Media.Brush)FindResource("B.Danger");
            InstallBtn.IsEnabled = false;
        }
        else
        {
            StatusText.Text = "De nieuwste versie is geïnstalleerd";
            StatusText.Foreground = (System.Windows.Media.Brush)FindResource("B.Accent2");
            InstallBtn.IsEnabled = false;
        }
    }

    private async void Check_Click(object sender, RoutedEventArgs e)
    {
        var u = App.Runtime?.Updates;
        if (u == null) return;
        CheckBtn.IsEnabled = false;
        StatusText.Text = "Controleren...";
        StatusText.Foreground = (System.Windows.Media.Brush)FindResource("B.Muted");
        await u.CheckAsync();
        CheckBtn.IsEnabled = true;
        Load();
        App.Runtime?.Notify(u.UpdateAvailable
            ? $"Update {u.Latest.Version} beschikbaar"
            : "Geen update beschikbaar");
    }

    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        var rt = App.Runtime;
        if (rt == null || rt.Updates.Latest == null) return;
        InstallBtn.IsEnabled = false;
        CheckBtn.IsEnabled = false;
        Progress.Visibility = Visibility.Visible;
        Progress.Value = 0;
        try
        {
            ProgressText.Text = "Downloaden...";
            var progress = new Progress<double>(p =>
                Dispatcher.Invoke(() => Progress.Value = p));
            string dir = await rt.Updates.DownloadAsync(progress);

            if (rt.Updates.Latest.Mandatory ||
                MessageBox.Show($"Update {rt.Updates.Latest.Version} is gedownload. Nu installeren en herstarten?",
                    "Installeren", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            {
                ProgressText.Text = "Installeren en herstarten...";
                rt.Updates.InstallAndRestart(dir, () => Application.Current.Shutdown());
            }
            else
            {
                ProgressText.Text = $"Gedownload naar {dir} - je kunt later installeren.";
                InstallBtn.IsEnabled = true;
                CheckBtn.IsEnabled = true;
            }
        }
        catch (Exception ex)
        {
            ProgressText.Text = "Fout: " + ex.Message;
            ProgressText.Foreground = (System.Windows.Media.Brush)FindResource("B.Danger");
            InstallBtn.IsEnabled = true;
            CheckBtn.IsEnabled = true;
        }
    }
}
