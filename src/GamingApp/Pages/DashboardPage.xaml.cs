using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GamingApp.Models;
using GamingApp.Services;

namespace GamingApp.Pages;

public partial class DashboardPage : UserControl, IAppPage
{
    private readonly List<Border> _meters = new();
    private readonly DispatcherTimer _timer;
    private string _clipCombo;

    public DashboardPage()
    {
        InitializeComponent();
        BuildInputRows();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        _timer.Tick += (_, _) => UpdateLive();
        Loaded += (_, _) => _timer.Start();
        Unloaded += (_, _) => _timer.Stop();
    }

    private void BuildInputRows()
    {
        var rt = App.Runtime;
        InputRows.Children.Clear();
        _meters.Clear();
        for (int i = 0; i < 5; i++)
        {
            var g = new Grid { Height = 26 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(54) });

            var name = new TextBlock
            {
                Text = rt?.Audio.State.Inputs[i].Name ?? $"Input {i + 1}",
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)FindResource("B.Text"),
                FontSize = 12
            };
            var meter = Meter.Create(8);
            var status = new TextBlock
            {
                Text = "",
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
                FontSize = 11,
                Foreground = (Brush)FindResource("B.Muted")
            };
            Grid.SetColumn(name, 0);
            Grid.SetColumn(meter, 1);
            Grid.SetColumn(status, 2);
            g.Children.Add(name);
            g.Children.Add(meter);
            g.Children.Add(status);
            InputRows.Children.Add(g);
            _meters.Add(meter);
            meter.Tag = status;
        }
    }

    private void UpdateLive()
    {
        var rt = App.Runtime;
        if (rt == null) return;
        try
        {
            var game = rt.Detector.Current;
            GameValue.Text = game?.Name ?? "-";
            GameSub.Text = game != null
                ? (string.IsNullOrWhiteSpace(rt.Detector.WindowTitle) ? "Game gedetecteerd" : rt.Detector.WindowTitle)
                : "Geen game gedetecteerd";
            WelcomeSub.Text = game != null
                ? $"SESSIE ACTIEF  •  {game.Name} wordt opgenomen in je rolling buffer."
                : "Start een game; de capture-buffer start alleen tijdens het gamen.";

            bool rec = rt.Recorder.IsRecording;
            RecIndicator.Opacity = rec ? 1 : 0.25;
            RecValue.Text = rec ? "ON" : "OFF";
            RecValue.Foreground = rec ? (Brush)FindResource("B.Text") : (Brush)FindResource("B.Muted");
            if (rec)
            {
                var elapsed = (DateTime.UtcNow - rt.Recorder.SessionStartUtc).TotalSeconds;
                double cap = rt.Settings.BufferMinutes * 60.0;
                double buffered = Math.Min(elapsed, cap);
                BufferValue.Text = $"{(int)buffered / 60:00}:{(int)buffered % 60:00}";
                BufferSub.Text = $"van {rt.Settings.BufferMinutes} min buffer";
            }
            else
            {
                BufferValue.Text = "--:--";
                BufferSub.Text = "Recorder gestopt";
            }

            if (_clipCombo != null) HotkeyValue.Text = _clipCombo;

            for (int i = 0; i < _meters.Count && i < 5; i++)
            {
                Meter.Set(_meters[i], rt.Audio.GetInputPeak(i));
                if (_meters[i].Tag is TextBlock status)
                {
                    var ch = rt.Audio.State.Inputs[i];
                    string s = ch.Mute ? "MUTE" : (ch.Solo ? "SOLO" : "ON");
                    status.Text = s;
                    status.Foreground = ch.Mute ? (Brush)FindResource("B.Danger")
                        : ch.Solo ? (Brush)FindResource("B.Warn")
                        : (Brush)FindResource("B.Accent2");
                }
            }
        }
        catch (Exception ex) { App.Log("DASH", ex.ToString()); }
    }

    public void OnActivated()
    {
        BuildInputRows();
        OnRefresh();
    }

    public void OnRefresh()
    {
        try
        {
            _clipCombo = Database.Instance.GetHotkeys().FirstOrDefault(h => h.Action == "clip")?.Combo
                         ?? HotkeyValue.Text;
            var clips = Database.Instance.GetClips().Take(6).ToList();
            RecentClips.Children.Clear();
            if (clips.Count == 0)
            {
                RecentClips.Children.Add(new TextBlock
                {
                    Text = "Nog geen clips. Druk op F8 of laat een game-event detecteren.",
                    Style = (Style)FindResource("Muted"),
                    Margin = new Thickness(0, 6, 0, 0)
                });
            }
            foreach (var c in clips) RecentClips.Children.Add(BuildClipRow(c));

            var events = App.Runtime?.Events?.RecentEvents?.Take(8).ToList() ?? new List<GameEventSignal>();
            EventList.Children.Clear();
            foreach (var e in events)
            {
                var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 0) };
                row.Children.Add(new TextBlock
                {
                    Text = e.TimestampUtc.ToLocalTime().ToString("HH:mm:ss"),
                    Foreground = (Brush)FindResource("B.Muted"),
                    FontSize = 11,
                    Width = 60
                });
                row.Children.Add(new TextBlock
                {
                    Text = $"{e.GameName}: {e.EventName}",
                    Foreground = (Brush)FindResource("B.Text"),
                    FontSize = 12
                });
                row.Children.Add(new TextBlock
                {
                    Text = $"  [{e.Source}]",
                    Foreground = (Brush)FindResource("B.Accent"),
                    FontSize = 11
                });
                EventList.Children.Add(row);
            }
            if (events.Count == 0)
                EventList.Children.Add(new TextBlock
                {
                    Text = "Nog geen events gedetecteerd.",
                    Style = (Style)FindResource("Muted")
                });
        }
        catch (Exception ex) { App.Log("DASH", ex.ToString()); }
    }

    private UIElement BuildClipRow(ClipInfo c)
    {
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var img = new Border
        {
            Width = 110,
            Height = 62,
            CornerRadius = new CornerRadius(8),
            Background = (Brush)FindResource("B.Panel2"),
            ClipToBounds = true
        };
        if (!string.IsNullOrEmpty(c.ThumbnailPath) && File.Exists(c.ThumbnailPath))
        {
            try
            {
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.UriSource = new Uri(c.ThumbnailPath);
                bi.EndInit();
                img.Child = new Image { Source = bi, Stretch = Stretch.UniformToFill };
            }
            catch { }
        }

        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
        info.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(c.Title) ? Path.GetFileName(c.FilePath) : c.Title,
            Foreground = (Brush)FindResource("B.Text"),
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        info.Children.Add(new TextBlock
        {
            Text = $"{c.GameName} · {c.EventName} · {c.DateText} {c.TimeText} · {c.DurationText} · {c.SizeText}",
            Style = (Style)FindResource("Muted"),
            FontSize = 11
        });

        var play = new Button
        {
            Content = "▶",
            Style = (Style)FindResource("Btn"),
            Margin = new Thickness(0),
            Padding = new Thickness(12, 6, 12, 6),
            VerticalAlignment = VerticalAlignment.Center
        };
        play.Click += (_, _) => Play(c);

        Grid.SetColumn(img, 0);
        Grid.SetColumn(info, 1);
        Grid.SetColumn(play, 2);
        grid.Children.Add(img);
        grid.Children.Add(info);
        grid.Children.Add(play);
        return grid;
    }

    private static void Play(ClipInfo c)
    {
        try
        {
            if (!File.Exists(c.FilePath)) return;
            Process.Start(new ProcessStartInfo(c.FilePath) { UseShellExecute = true });
        }
        catch (Exception ex) { App.Runtime?.Notify("Openen mislukt: " + ex.Message); }
    }

    private void Clip_Click(object sender, RoutedEventArgs e)
        => System.Threading.Tasks.Task.Run(() => App.Runtime?.ManualClip());

    private void RecToggle_Click(object sender, RoutedEventArgs e)
    {
        var rt = App.Runtime;
        if (rt == null) return;
        if (rt.Recorder.WantRecording) rt.StopRecording(); else rt.StartRecording();
        UpdateLive();
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var rt = App.Runtime;
        if (rt == null) return;
        string root = string.IsNullOrWhiteSpace(rt.Settings.ClipsRoot) ? Services.AppPaths.DefaultClipsRoot() : rt.Settings.ClipsRoot;
        Directory.CreateDirectory(root);
        Process.Start(new ProcessStartInfo(root) { UseShellExecute = true });
    }

    private void OpenMixer_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow mw)
            mw.NavigateTo("mixer");
    }

    private void AllClips_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow mw)
            mw.NavigateTo("clips");
    }
}
