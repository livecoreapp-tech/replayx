using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using GamingApp.Models;
using GamingApp.Services;
using Path = System.IO.Path;

namespace GamingApp.Pages;

public partial class DashboardPage : UserControl, IAppPage
{
    private readonly DispatcherTimer _timer;
    private int _tick;
    private double? _peakCpu;
    private double? _peakGpu;
    private string _gpuDriver = "";
    private string _storageText = "";
    private string _networkText = "";
    private List<ClipInfo> _timelineClips = new();
    private DateTime _timelineStartUtc;
    private DateTime _timelineEndUtc;

    private static readonly Brush AutoBrush = MakeBrush("#35D07F");
    private static readonly Brush ManualBrush = MakeBrush("#F5263D");

    public DashboardPage()
    {
        InitializeComponent();
        TimelineCanvas.SizeChanged += (_, _) => LayoutTimeline();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _timer.Tick += (_, _) => UpdateLive();
        Loaded += (_, _) => _timer.Start();
        Unloaded += (_, _) => _timer.Stop();

        ReadSystemStatus();
        OnRefresh();
    }

    private static Brush MakeBrush(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    // ------------------------------------------------------------ live metingen

    private void UpdateLive()
    {
        var rt = App.Runtime;
        if (rt == null) return;
        try
        {
            var sys = rt.SystemInfo;

            SetMetric(CpuValue, CpuSub, CpuRing, sys?.CpuPercent, ref _peakCpu, "CPU");
            SetMetric(GpuValue, GpuSub, GpuRing, sys?.GpuPercent, ref _peakGpu, "GPU");

            if (sys?.RamPercent != null)
            {
                RamValue.Text = $"{sys.RamPercent:0}%";
                RamRing.Value = sys.RamPercent.Value;
                RamSub.Text = sys.RamTotalGb > 0
                    ? $"{sys.RamUsedGb:0.0} GB van {sys.RamTotalGb:0.0} GB"
                    : "Geen geheugeninfo";
            }
            else
            {
                RamValue.Text = "--";
                RamRing.Value = 0;
                RamSub.Text = "Niet beschikbaar";
            }

            // Opname-buffer: echt gevulde deel van de rolling buffer.
            double cap = Math.Max(1, rt.Settings.BufferMinutes * 60.0);
            bool rec = rt.Recorder.IsRecording;
            double buffered = 0;
            if (rec)
            {
                buffered = Math.Min((DateTime.UtcNow - rt.Recorder.SessionStartUtc).TotalSeconds, cap);
                BufValue.Text = $"{(int)Math.Round(buffered / cap * 100)}%";
                BufSub.Text = $"{(int)buffered / 60:00}:{(int)buffered % 60:00} van {rt.Settings.BufferMinutes} min";
            }
            else
            {
                BufValue.Text = "0%";
                BufSub.Text = "Recorder gestopt";
            }
            BufRing.Value = buffered / cap * 100.0;
            RecToggleButton.Content = rt.Recorder.WantRecording ? "STOP" : "RECORDER";

            var game = rt.Detector.Current;
            WelcomeSub.Text = game != null
                ? $"SESSIE ACTIEF  •  {game.Name} staat in je rolling buffer."
                : "Start een game; de capture-buffer start alleen tijdens het gamen.";

            bool autoClips = rt.Settings?.AutoClipsEnabled != false;
            AutoClipBadge.Text = autoClips ? "Auto-clip enabled" : "Auto-clip uit";
            AutoClipBadge.Foreground = autoClips ? (Brush)FindResource("B.Ok") : (Brush)FindResource("B.Muted");

            string exe = rt.ActiveExecutable;
            double? fps = string.IsNullOrEmpty(exe) ? null : rt.Fps.GetFps(exe);
            DashboardFpsText.Text = fps.HasValue ? $"FPS {fps.Value:0}" : "FPS --";
            DashboardFpsText.Foreground = fps.HasValue
                ? (Brush)FindResource("B.Accent2")
                : (Brush)FindResource("B.Muted");
            DashboardPresentMonText.Text = rt.Fps?.Status ?? "PresentMon niet beschikbaar";

            if (_tick % 4 == 0)
            {
                RefreshTimeline(rt);
                StatusPresentMon.Text = string.IsNullOrWhiteSpace(rt.Fps?.Status) ? "-" : rt.Fps.Status;
            }
            _tick++;
        }
        catch (Exception ex) { App.Log("DASH", ex.ToString()); }
    }

    private void SetMetric(TextBlock value, TextBlock sub, Controls.MetricRing ring,
        double? current, ref double? peak, string label)
    {
        if (current == null)
        {
            value.Text = "--";
            ring.Value = 0;
            sub.Text = "Niet beschikbaar";
            return;
        }

        double v = Math.Clamp(current.Value, 0, 100);
        if (peak == null || v > peak.Value) peak = v;
        value.Text = $"{v:0}%";
        ring.Value = v;
        sub.Text = $"{label} piek {peak.Value:0}%";
    }

    // ------------------------------------------------------------ verversing

    public void OnActivated()
    {
        // Piekwaarden horen bij één zichtsessie.
        _peakCpu = null;
        _peakGpu = null;
        ReadSystemStatus();
        OnRefresh();
    }

    public void OnRefresh()
    {
        try
        {
            ReadSystemStatus();
            BuildTriggers();
            BuildClips();
            RefreshTimeline(App.Runtime);
            StatusPresentMon.Text = string.IsNullOrWhiteSpace(App.Runtime?.Fps?.Status)
                ? "-" : App.Runtime.Fps.Status;
        }
        catch (Exception ex) { App.Log("DASH", ex.ToString()); }
    }

    private void ReadSystemStatus()
    {
        var rt = App.Runtime;
        try
        {
            string root = string.IsNullOrWhiteSpace(rt?.Settings?.ClipsRoot)
                ? AppPaths.DefaultClipsRoot()
                : rt.Settings.ClipsRoot;
            string full = Path.GetFullPath(root);
            string driveLetter = Path.GetPathRoot(full)?.TrimEnd('\\') ?? "";
            if (!string.IsNullOrEmpty(driveLetter))
            {
                var drive = new DriveInfo(driveLetter);
                double freeGb = drive.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                double totalGb = drive.TotalSize / (1024.0 * 1024.0 * 1024.0);
                _storageText = $"{driveLetter} · {freeGb:0} GB vrij / {totalGb:0} GB";
            }
        }
        catch { _storageText = "-"; }

        try
        {
            _networkText = NetworkInterface.GetIsNetworkAvailable() ? "Online" : "Offline";
        }
        catch { _networkText = "-"; }

        if (string.IsNullOrEmpty(_gpuDriver)) _gpuDriver = ReadGpuDriver() ?? "";

        StatusStorage.Text = string.IsNullOrEmpty(_storageText) ? "-" : _storageText;
        StatusNetwork.Text = _networkText;
        StatusDriver.Text = string.IsNullOrEmpty(_gpuDriver) ? "-" : _gpuDriver;
    }

    /// <summary>Leest de geïnstalleerde displaydriver uit het register (geen WMI-package nodig).</summary>
    private static string ReadGpuDriver()
    {
        const string path = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
        try
        {
            using var root = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(path);
            if (root == null) return "";
            foreach (string name in root.GetSubKeyNames())
            {
                if (string.Equals(name, "Properties", StringComparison.OrdinalIgnoreCase)) continue;
                using var sub = root.OpenSubKey(name);
                if (sub == null) continue;
                string desc = sub.GetValue("DriverDesc") as string ?? "";
                string ver = sub.GetValue("DriverVersion") as string ?? "";
                if (!string.IsNullOrWhiteSpace(desc) && !string.IsNullOrWhiteSpace(ver))
                    return $"{desc} · {ver}";
            }
        }
        catch { }
        return "";
    }

    // ------------------------------------------------------------ auto-clip triggers

    private void BuildTriggers()
    {
        TriggerRows.Children.Clear();
        var rt = App.Runtime;
        var game = rt?.Detector?.Current;
        if (game == null)
        {
            TriggerRows.Children.Add(EmptyRow("Geen game actief; triggers verschijnen zodra een game herkend wordt."));
            return;
        }

        var rules = Database.Instance.GetEvents(game.Id);
        if (rules.Count == 0)
        {
            TriggerRows.Children.Add(EmptyRow("Geen triggers ingesteld voor deze game."));
            return;
        }

        var clips = Database.Instance.GetClips();
        foreach (var rule in rules)
        {
            var hits = clips.Where(c => string.Equals(c.EventKey, rule.EventKey, StringComparison.OrdinalIgnoreCase)
                                        && c.GameName == game.Name).ToList();
            var last = hits.Count == 0 ? (DateTime?)null : hits.Max(c => c.CreatedUtc);

            var grid = new Grid { Margin = new Thickness(4, 0, 4, 0), Height = 34 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(54) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(72) });

            var name = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(rule.Name) ? rule.EventKey : rule.Name,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12.5,
                Foreground = (Brush)FindResource("B.Text"),
                TextTrimming = TextTrimming.CharacterEllipsis
            };

            var when = new TextBlock
            {
                Text = last == null ? "—" : LocalAgo(last.Value),
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 11.5,
                Foreground = (Brush)FindResource("B.Muted")
            };

            var count = new TextBlock
            {
                Text = hits.Count.ToString(),
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = (Brush)FindResource("B.Text")
            };

            var badge = new Border
            {
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 3, 8, 3),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Background = rule.Enabled ? (Brush)FindResource("B.Ok") : (Brush)FindResource("B.Panel2")
            };
            badge.Child = new TextBlock
            {
                Text = rule.Enabled ? "Actief" : "Inactief",
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = rule.Enabled ? Brushes.Black : (Brush)FindResource("B.Muted")
            };

            Grid.SetColumn(name, 0);
            Grid.SetColumn(when, 1);
            Grid.SetColumn(count, 2);
            Grid.SetColumn(badge, 3);
            grid.Children.Add(name);
            grid.Children.Add(when);
            grid.Children.Add(count);
            grid.Children.Add(badge);

            var rowHost = new Border
            {
                BorderBrush = (Brush)FindResource("B.Line"),
                BorderThickness = new Thickness(0, 0, 0, 1)
            };
            rowHost.Child = grid;
            TriggerRows.Children.Add(rowHost);
        }
    }

    private UIElement EmptyRow(string message) => new TextBlock
    {
        Text = message,
        Style = (Style)FindResource("Muted"),
        FontSize = 12,
        Margin = new Thickness(4, 6, 4, 6)
    };

    private static string LocalAgo(DateTime utc)
    {
        var local = utc.ToLocalTime();
        var diff = DateTime.Now - local;
        if (diff.TotalMinutes < 1) return "zojuist";
        if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes} min";
        if (diff.TotalHours < 24) return $"{(int)diff.TotalHours} u";
        return local.ToString("dd-MM");
    }

    // ------------------------------------------------------------ clipbibliotheek

    private void BuildClips()
    {
        var all = Database.Instance.GetClips();
        var recent = all.Take(3).ToList();

        ClipCountText.Text = all.Count == 1 ? "1 clip" : $"{all.Count} clips";
        ClipCards.Children.Clear();

        if (recent.Count == 0)
        {
            var empty = new Border
            {
                CornerRadius = new CornerRadius(10),
                Background = (Brush)FindResource("B.Track"),
                BorderBrush = (Brush)FindResource("B.Line"),
                BorderThickness = new Thickness(1),
                Height = 190
            };
            empty.Child = new TextBlock
            {
                Text = "Nog geen clips. Druk op Ctrl+Shift+S of laat een game-event detecteren.",
                Style = (Style)FindResource("Muted"),
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(16),
                VerticalAlignment = VerticalAlignment.Center
            };
            ClipCards.Children.Add(empty);
            return;
        }

        foreach (var c in recent) ClipCards.Children.Add(BuildClipCard(c));
    }

    private UIElement BuildClipCard(ClipInfo c)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(10),
            Background = (Brush)FindResource("B.Panel2"),
            BorderBrush = (Brush)FindResource("B.Line"),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(0, 0, 14, 0),
            ClipToBounds = true
        };

        var root = new StackPanel();

        var thumb = new Border
        {
            Height = 116,
            Background = (Brush)FindResource("B.Track"),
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
                thumb.Child = new Image { Source = bi, Stretch = Stretch.UniformToFill };
            }
            catch { }
        }
        else
        {
            thumb.Child = new TextBlock
            {
                Text = "GEEN THUMBNAIL",
                FontSize = 10,
                FontWeight = FontWeights.Bold,
                Foreground = (Brush)FindResource("B.Muted"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        // Duur-badge over de thumbnail.
        var duration = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0xD0, 0x0C, 0x0D, 0x10)),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(7, 2, 7, 2),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 8, 8)
        };
        duration.Child = new TextBlock
        {
            Text = c.DurationText,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("B.Text")
        };
        var thumbHost = new Grid();
        thumbHost.Children.Add(thumb);
        thumbHost.Children.Add(duration);
        root.Children.Add(thumbHost);

        var info = new StackPanel { Margin = new Thickness(12, 10, 12, 12) };
        info.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(c.Title) ? Path.GetFileName(c.FilePath) : c.Title,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("B.Text"),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        info.Children.Add(new TextBlock
        {
            Text = $"{c.GameName} · {c.EventName}",
            Style = (Style)FindResource("Muted"),
            FontSize = 11.5,
            Margin = new Thickness(0, 3, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        info.Children.Add(new TextBlock
        {
            Text = $"{c.TimeText} · {c.SizeText}",
            Style = (Style)FindResource("Muted"),
            FontSize = 11,
            Margin = new Thickness(0, 2, 0, 0)
        });

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 9, 0, 0)
        };
        var play = new Button
        {
            Content = "Afspelen",
            Style = (Style)FindResource("BtnPrimary"),
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(0),
            FontSize = 12
        };
        play.Click += (_, _) => Play(c);
        actions.Children.Add(play);

        var open = new Button
        {
            Content = "Map",
            Style = (Style)FindResource("Btn"),
            Padding = new Thickness(12, 5, 12, 5),
            Margin = new Thickness(8, 0, 0, 0),
            FontSize = 12
        };
        open.Click += (_, _) => OpenClipFolder(c);
        actions.Children.Add(open);
        info.Children.Add(actions);

        root.Children.Add(info);
        card.Child = root;
        return card;
    }

    // ------------------------------------------------------------ tijdlijn

    private void RefreshTimeline(AppRuntime rt)
    {
        if (rt == null) return;

        var clips = Database.Instance.GetClips();
        var now = DateTime.UtcNow;

        DateTime start;
        if (rt.SessionGame != null && rt.SessionStartUtc != default && rt.SessionStartUtc < now)
            start = rt.SessionStartUtc;
        else
            start = now - TimeSpan.FromMinutes(Math.Max(15, rt.Settings?.BufferMinutes ?? 15));

        // Minimale vensterbreedte van5 minuten, zodat de tijdlijn altijd leesbaar is.
        if (now - start < TimeSpan.FromMinutes(5)) start = now - TimeSpan.FromMinutes(5);

        // Neem clips uit de laatste uur mee, ook als de sessie net begonnen is.
        if (clips.Count > 0)
        {
            var earliest = clips.Min(c => c.CreatedUtc);
            if (earliest >= now - TimeSpan.FromHours(1) && earliest < start) start = earliest;
        }

        _timelineStartUtc = start;
        _timelineEndUtc = now;
        _timelineClips = clips.Where(c => c.CreatedUtc >= start && c.CreatedUtc <= now).ToList();

        var sessionClips = rt.SessionGame == null
            ? 0
            : clips.Count(c => c.GameName == rt.SessionGame.Name && c.CreatedUtc >= start);

        ClipRateBadge.Text = sessionClips == 1 ? "1 clip / sessie" : $"{sessionClips} clips / sessie";
        TimelineSub.Text = rt.SessionGame == null
            ? $"Laatste {(int)(now - start).TotalMinutes} min · {_timelineClips.Count} clip(s)"
            : $"{rt.SessionGame.Name} · sessie sinds {start.ToLocalTime():HH:mm} · {_timelineClips.Count} clip(s)";

        LayoutTimeline();
    }

    private void LayoutTimeline()
    {
        TimelineCanvas.Children.Clear();
        double width = TimelineCanvas.ActualWidth;
        if (width <= 1 || _timelineEndUtc <= _timelineStartUtc) return;

        double totalMs = (_timelineEndUtc - _timelineStartUtc).TotalMilliseconds;
        const double barHeight = 26;
        double top = (TimelineCanvas.ActualHeight - barHeight) / 2.0;

        // Schaalverdeling: kies een tussenafstand die op de breedte past.
        double[] steps =
        {
            5_000, 10_000, 15_000, 30_000, 60_000, 2 * 60_000, 5 * 60_000, 10 * 60_000,
            15 * 60_000, 30 * 60_000, 60 * 60_000, 120 * 60_000, 360 * 60_000
        };
        double step = steps[^1];
        foreach (var s in steps)
        {
            if (totalMs / s <= 12) { step = s; break; }
        }

        for (double m = step; m < totalMs; m += step)
        {
            var line = new Rectangle
            {
                Width = 1,
                Height = barHeight,
                Fill = (Brush)FindResource("B.Line"),
                Opacity = 0.8
            };
            Canvas.SetLeft(line, m / totalMs * width);
            Canvas.SetTop(line, top);
            TimelineCanvas.Children.Add(line);
        }

        foreach (var c in _timelineClips)
        {
            double x = (c.CreatedUtc - _timelineStartUtc).TotalMilliseconds / totalMs * width;
            double w = Math.Max(8, c.DurationSeconds * 1000.0 / totalMs * width);
            if (x + w > width) w = Math.Max(8, width - x);

            var block = new Rectangle
            {
                Width = w,
                Height = barHeight,
                RadiusX = 4,
                RadiusY = 4,
                Fill = string.Equals(c.Source, "auto", StringComparison.OrdinalIgnoreCase)
                    ? AutoBrush
                    : ManualBrush,
                ToolTip = $"{c.EventName} · {c.TimeText} · {c.DurationText}"
            };
            Canvas.SetLeft(block, x);
            Canvas.SetTop(block, top);
            TimelineCanvas.Children.Add(block);
        }
    }

    // ------------------------------------------------------------ acties

    private static void Play(ClipInfo c)
    {
        try
        {
            if (!File.Exists(c.FilePath)) return;
            var player = new ClipPlaybackWindow(c);
            player.Show();
        }
        catch (Exception ex) { App.Runtime?.Notify("Openen mislukt: " + ex.Message); }
    }

    private static void OpenClipFolder(ClipInfo c)
    {
        try
        {
            string dir = Path.GetDirectoryName(c.FilePath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            App.Runtime?.Notify("Clip opgeslagen in de versleutelde app-vault.");
        }
        catch (Exception ex) { App.Runtime?.Notify("Map openen mislukt: " + ex.Message); }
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
        App.Runtime?.Notify("De clipvault is alleen toegankelijk via REPLAYX.");
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow mw) mw.NavigateTo("settings");
    }

    private void OpenEvents_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow mw) mw.NavigateTo("events");
    }

    private void AllClips_Click(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow mw) mw.NavigateTo("clips");
    }
}
