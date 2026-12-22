using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using GamingApp.Pages;

namespace GamingApp;

public partial class MainWindow : Window
{
    private readonly Dictionary<string, IAppPage> _pages = new();
    private IAppPage _current;
    private DispatcherTimer _timer;

    public MainWindow()
    {
        InitializeComponent();
        var rt = App.Runtime;
        if (rt != null)
        {
            VersionText.Text = "v" + rt.Updates.CurrentVersion;
            rt.Notification += msg => Dispatcher.Invoke(() =>
            {
                NotifyText.Text = $"{DateTime.Now:HH:mm:ss}  {msg}";
            });
            rt.StateChanged += () => Dispatcher.Invoke(RefreshCurrent);
            rt.Updates.StateChanged += () => Dispatcher.Invoke(UpdateUpdateBadge);
            UpdateUpdateBadge();
        }

        ShowPage("dashboard");

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
    }

    public void NavigateTo(string tag)
    {
        switch (tag)
        {
            case "clips": NavClips.IsChecked = true; break;
            case "editor": NavEditor.IsChecked = true; break;
            case "recorder": NavRecorder.IsChecked = true; break;
            case "mixer": NavMixer.IsChecked = true; break;
            case "games": NavGames.IsChecked = true; break;
            case "events": NavEvents.IsChecked = true; break;
            case "hotkeys": NavHotkeys.IsChecked = true; break;
            case "settings": NavSettings.IsChecked = true; break;
            case "updates": NavUpdates.IsChecked = true; break;
            default: NavDashboard.IsChecked = true; break;
        }
        ShowPage(tag);
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb && rb.Tag is string tag)
            ShowPage(tag);
    }

    private void ShowPage(string tag)
    {
        if (!_pages.TryGetValue(tag, out var page))
        {
            page = tag switch
            {
                "clips" => new ClipsPage(),
                "editor" => new EditorPage(),
                "recorder" => new RecorderPage(),
                "mixer" => new AudioMixerPage(),
                "games" => new GamesPage(),
                "events" => new GameEventsPage(),
                "hotkeys" => new HotkeysPage(),
                "settings" => new SettingsPage(),
                "updates" => new UpdatesPage(),
                _ => new DashboardPage()
            };
            _pages[tag] = page;
        }
        _current = page;
        PageHost.Content = (FrameworkElement)page;
        try { page.OnActivated(); } catch (Exception ex) { App.Log("PAGE", ex.ToString()); }
    }

    private void RefreshCurrent()
    {
        try { _current?.OnRefresh(); } catch (Exception ex) { App.Log("PAGE", ex.ToString()); }
        UpdateUpdateBadge();
    }

    private void UpdateUpdateBadge()
    {
        var rt = App.Runtime;
        if (rt == null) return;
        bool available = rt.Updates.UpdateAvailable;
        UpdateDot.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        UpdateButton.Visibility = available ? Visibility.Visible : Visibility.Collapsed;
        UpdateButton.Content = $"Update nu ({rt.Updates.Latest?.Version})";
    }

    private void Update_Click(object sender, RoutedEventArgs e)
    {
        NavUpdates.IsChecked = true;
        ShowPage("updates");
    }

    private void Tick()
    {
        var rt = App.Runtime;
        if (rt == null) return;
        try
        {
            bool rec = rt.Recorder.IsRecording;
            RecDot.Opacity = rec ? 1 : 0.25;
            if (rec)
            {
                var elapsed = (DateTime.UtcNow - rt.Recorder.SessionStartUtc).TotalSeconds;
                double cap = rt.Settings.BufferMinutes * 60.0;
                if (elapsed > cap) elapsed = cap;
                RecText.Text = "Recording: ON";
                RecText.Foreground = Brushes.White;
                BufferText.Text = $"{(int)elapsed / 60:00}:{(int)elapsed % 60:00} / {rt.Settings.BufferMinutes:00}:00";
            }
            else
            {
                RecText.Text = "Recording: OFF";
                RecText.Foreground = (Brush)FindResource("B.Muted");
                BufferText.Text = "--:--";
            }

            var mic = rt.Audio.State.Inputs.FirstOrDefault(x => x.Mode == GamingApp.Models.SourceMode.Microphone);
            bool micMonitor = mic != null && mic.MonitorVolume > 0 && !string.IsNullOrEmpty(mic.MonitorKey);
            MicText.Text = micMonitor ? "AAN" : "UIT";
            MicText.Foreground = micMonitor ? (Brush)FindResource("B.Danger") : (Brush)FindResource("B.Muted");

            var game = rt.Detector.Current;
            string gameName = game?.Name ?? "Geen game";
            GameText.Text = gameName;
            SidebarGameText.Text = game != null ? $"Speelt nu: {gameName}" : "Geen game gedetecteerd";
            SidebarGameText.Foreground = game != null ? (Brush)FindResource("B.Accent2") : (Brush)FindResource("B.Muted");
        }
        catch (Exception ex)
        {
            App.Log("TICK", ex.ToString());
        }
    }
}
