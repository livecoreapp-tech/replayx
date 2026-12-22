using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using GamingApp.Pages;

namespace GamingApp;

public partial class MainWindow : Window
{
    private readonly Dictionary<string, IAppPage> _pages = new();
    private IAppPage _current;
    private DispatcherTimer _timer;
    private DateTime _appStartUtc = DateTime.UtcNow;
    private DateTime _lastMaxClick = DateTime.MinValue;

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

        SourceInitialized += (_, _) => HookMinMaxInfo();
        StateChanged += (_, _) => OnWindowStateChanged();

        ShowPage("dashboard");

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
    }

    // ------------------------------------------------------------ vensterbediening

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            // Dubbelklik = maximaliseren/normaliseren (met minimum-interval tegen
            // drie kliks die als twee dubbelklikken worden geteld).
            if ((DateTime.UtcNow - _lastMaxClick).TotalMilliseconds < 400) return;
            _lastMaxClick = DateTime.UtcNow;
            WindowState = WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
            return;
        }

        if (WindowState == WindowState.Maximized) return;
        try { DragMove(); } catch { /* losse muis-release tijdens slepen */ }
    }

    private void Min_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Max_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void OnWindowStateChanged()
    {
        bool max = WindowState == WindowState.Maximized;
        RootBorder.CornerRadius = max ? new CornerRadius(0) : new CornerRadius(10);
        RootBorder.BorderThickness = max ? new Thickness(0) : new Thickness(1);
        MaxButton.Content = max ? "\u2B1C" : "\u25A1";
    }

    /// <summary>
    /// Zonder systeemkader maximaliseert een venster standaard over de taakbalk en
    /// buiten beeld. WM_GETMINMAXINFO begrenst tot het werkblad van de monitor.
    /// </summary>
    private void HookMinMaxInfo()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        var src = HwndSource.FromHwnd(hwnd);
        src?.AddHook(WndProc);
    }

    private static IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_GETMINMAXINFO = 0x0024;
        if (msg != WM_GETMINMAXINFO) return IntPtr.Zero;

        var mmi = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (monitor != IntPtr.Zero)
        {
            var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
            if (GetMonitorInfo(monitor, ref info))
            {
                mmi.MaxPosition.X = Math.Abs(info.Work.Left - info.Monitor.Left);
                mmi.MaxPosition.Y = Math.Abs(info.Work.Top - info.Monitor.Top);
                mmi.MaxSize.X = Math.Abs(info.Work.Right - info.Work.Left);
                mmi.MaxSize.Y = Math.Abs(info.Work.Bottom - info.Work.Top);
                mmi.MaxTrackSize.X = mmi.MaxSize.X;
                mmi.MaxTrackSize.Y = mmi.MaxSize.Y;
                Marshal.StructureToPtr(mmi, lParam, false);
                handled = true;
            }
        }
        return IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointL { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectL { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public PointL Reserved;
        public PointL MaxSize;
        public PointL MaxPosition;
        public PointL MinTrackSize;
        public PointL MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfo
    {
        public int Size;
        public RectL Monitor;
        public RectL Work;
        public int Flags;
    }

    private const int MONITOR_DEFAULTTONEAREST = 2;

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, int flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfo info);

    // ------------------------------------------------------------ navigatie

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

    // ------------------------------------------------------------ live status

    private void Tick()
    {
        var rt = App.Runtime;
        if (rt == null) return;
        try
        {
            var brush = (Brush)FindResource("B.Muted");
            var accent = (Brush)FindResource("B.Accent");
            var ok = (Brush)FindResource("B.Ok");
            var text = (Brush)FindResource("B.Text");

            bool rec = rt.Recorder.IsRecording;
            RecDot.Opacity = rec ? 1 : 0.35;
            RecDot.Fill = rec ? accent : brush;
            RecText.Text = rec ? "RECORDING ACTIVE" : "PAUSED";
            RecText.Foreground = rec ? accent : brush;

            double cap = Math.Max(1, rt.Settings.BufferMinutes * 60.0);
            if (rec)
            {
                var elapsed = (DateTime.UtcNow - rt.Recorder.SessionStartUtc).TotalSeconds;
                double buffered = Math.Min(elapsed, cap);
                BufferText.Text = $"{(int)Math.Round(buffered / cap * 100)}%";
                BufferText.Foreground = buffered / cap > 0.9 ? (Brush)FindResource("B.Warn") : text;
            }
            else
            {
                BufferText.Text = "0%";
                BufferText.Foreground = brush;
            }

            var mic = rt.Audio.State.Inputs.FirstOrDefault(x => x.Mode == GamingApp.Models.SourceMode.Microphone);
            bool micMonitor = mic != null && mic.MonitorVolume > 0 && !string.IsNullOrEmpty(mic.MonitorKey);
            MicText.Text = micMonitor ? "AAN" : "UIT";
            MicText.Foreground = micMonitor ? accent : brush;

            var game = rt.Detector.Current;
            GameText.Text = game?.Name ?? "Geen game";
            GameText.Foreground = game != null ? text : brush;
            SidebarGameText.Text = game != null ? $"Speelt nu: {game.Name}" : "Geen game gedetecteerd";
            SidebarGameText.Foreground = game != null ? (Brush)FindResource("B.Accent2") : brush;

            // Sessieduur van de huidige gamesessie.
            if (rt.SessionGame != null && rt.SessionStartUtc != default)
            {
                var span = DateTime.UtcNow - rt.SessionStartUtc;
                SessionText.Text = span.TotalHours >= 1
                    ? $"{(int)span.TotalHours:00}:{span.Minutes:00}:{span.Seconds:00}"
                    : $"{span.Minutes:00}:{span.Seconds:00}";
                SessionText.Foreground = text;
            }
            else
            {
                SessionText.Text = "--:--";
                SessionText.Foreground = brush;
            }

            // Auto-clips schakelaar (Dashboard + titelbalk delen dezelfde setting).
            bool autoClips = rt.Settings?.AutoClipsEnabled != false;
            AutoClipText.Text = autoClips ? "aan" : "uit";
            AutoClipText.Foreground = autoClips ? ok : brush;

            // FPS van de game die nu actief is (PresentMon), anders "--".
            string exe = rt.ActiveExecutable;
            double? fps = string.IsNullOrEmpty(exe) ? null : rt.Fps.GetFps(exe);
            FpsText.Text = fps.HasValue ? $"{fps.Value:0}" : "--";
            FpsText.Foreground = fps.HasValue ? text : brush;

            StatusDot.Fill = rec ? accent : brush;
        }
        catch (Exception ex)
        {
            App.Log("TICK", ex.ToString());
        }
    }
}
