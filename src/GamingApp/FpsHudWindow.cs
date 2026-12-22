using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace GamingApp;

/// <summary>Click-through FPS HUD. It is only shown while its detected game owns foreground focus.</summary>
public sealed class FpsHudWindow : Window
{
    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x20;
    private const int WsExToolWindow = 0x80;
    private const int WsExNoActivate = 0x08000000;
    private static readonly IntPtr HwndTopmost = new(-1);
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private readonly Border _frame;
    private readonly TextBlock _value;
    private readonly TextBlock _notice;
    private readonly DispatcherTimer _noticeTimer;
    private IntPtr _lastGameWindow;
    private bool _hasFps;
    private string _hudStyle = "REPLAYX";
    private string _hudPosition = "Rechtsboven";
    private string _hudBackground = "Dark";
    private bool _showCpu = true;
    private bool _showGpu = true;
    private bool _showRam = true;
    private readonly TextBlock _metrics = new TextBlock
    {
        Visibility = Visibility.Collapsed,
        Foreground = Brushes.White,
        FontFamily = new FontFamily("Segoe UI"),
        FontSize = 10,
        FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(0, 5, 0, 0),
        IsHitTestVisible = false
    };

    public FpsHudWindow()
    {
        Title = "REPLAYX FPS HUD";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Focusable = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = -8000;
        Top = -8000;

        _value = new TextBlock
        {
            Text = "-- FPS",
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 28,
            FontWeight = FontWeights.Bold,
            Foreground = Brushes.White,
            IsHitTestVisible = false
        };
        _notice = new TextBlock
        {
            Visibility = Visibility.Collapsed,
            Foreground = Brushes.White,
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 330,
            Margin = new Thickness(0),
            IsHitTestVisible = false
        };
        var noticeIcon = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(Color.FromRgb(245, 38, 61)),
            IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Center
        };
        noticeIcon.Child = new TextBlock
        {
            Text = "▶",
            Foreground = Brushes.White,
            FontSize = 14,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };

        var noticeText = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) };
        noticeText.Children.Add(_notice);

        var toastRow = new StackPanel { Orientation = Orientation.Horizontal };
        toastRow.Children.Add(noticeIcon);
        toastRow.Children.Add(noticeText);

        var stack = new StackPanel();
        stack.Children.Add(_value);
        stack.Children.Add(_metrics);
        stack.Children.Add(toastRow);
        toastRow.Visibility = Visibility.Collapsed;

        _notice.Tag = toastRow;
        _frame = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(236, 12, 14, 18)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(245, 38, 61)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 8, 12, 8),
            Child = stack,
            IsHitTestVisible = false
        };
        Content = _frame;
        _noticeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        _noticeTimer.Tick += (_, _) =>
        {
            _noticeTimer.Stop();
            _notice.Visibility = Visibility.Collapsed;
            if (_notice.Tag is StackPanel toast) toast.Visibility = Visibility.Collapsed;
            if (!_hasFps) { HideHud(); return; }
            if (_lastGameWindow != IntPtr.Zero) PositionOnGame(_lastGameWindow);
        };
        SourceInitialized += (_, _) => SetClickThrough();
    }

    public void Configure(string style, string position, string background,
        bool showCpu, bool showGpu, bool showRam)
    {
        _hudStyle = string.IsNullOrWhiteSpace(style) ? "REPLAYX" : style;
        _hudPosition = string.IsNullOrWhiteSpace(position) ? "Rechtsboven" : position;
        _hudBackground = string.IsNullOrWhiteSpace(background) ? "Dark" : background;
        _showCpu = showCpu;
        _showGpu = showGpu;
        _showRam = showRam;

        _frame.BorderBrush = _hudStyle.Equals("NVIDIA GeForce", StringComparison.OrdinalIgnoreCase)
            ? new SolidColorBrush(Color.FromRgb(118, 185, 0))
            : new SolidColorBrush(Color.FromRgb(245, 38, 61));
        _frame.CornerRadius = _hudStyle.Equals("Minimal", StringComparison.OrdinalIgnoreCase)
            ? new CornerRadius(4)
            : new CornerRadius(10);

        _frame.Background = _hudBackground switch
        {
            "Transparent" => new SolidColorBrush(Color.FromArgb(105, 12, 14, 18)),
            "Green" => new SolidColorBrush(Color.FromArgb(220, 12, 35, 20)),
            "Red" => new SolidColorBrush(Color.FromArgb(220, 35, 12, 18)),
            _ => new SolidColorBrush(Color.FromArgb(236, 12, 14, 18))
        };
    }

    public void ShowFps(double fps, IntPtr gameWindow)
    {
        if (gameWindow == IntPtr.Zero || !double.IsFinite(fps) || fps <= 0)
        {
            HideHud();
            return;
        }

        _value.Text = $"{Math.Round(fps).ToString("0", CultureInfo.InvariantCulture)} FPS";
        _value.Foreground = _hudStyle.Equals("NVIDIA GeForce", StringComparison.OrdinalIgnoreCase)
            ? new SolidColorBrush(Color.FromRgb(118, 185, 0))
            : Brushes.White;
        _value.Visibility = Visibility.Visible;
        _hasFps = true;
        _lastGameWindow = gameWindow;
        if (!IsVisible) Show();
        UpdateLayout();
        PositionOnGame(gameWindow);
    }

    public void ShowToast(string title, string message, IntPtr gameWindow)
    {
        if (gameWindow == IntPtr.Zero) return;
        _lastGameWindow = gameWindow;
        if (!_hasFps) _value.Visibility = Visibility.Collapsed;
        _notice.Text = $"{title.ToUpperInvariant()}\n{message}";
        _notice.Visibility = Visibility.Visible;
        if (_notice.Tag is StackPanel toast) toast.Visibility = Visibility.Visible;
        _noticeTimer.Stop();
        _noticeTimer.Start();
        if (!IsVisible) Show();
        UpdateLayout();
        PositionOnGame(gameWindow);
    }

    public void UpdateMetrics(double? cpu, double? gpu, double? ram)
    {
        var parts = new System.Collections.Generic.List<string>();
        if (_showCpu && cpu.HasValue) parts.Add($"CPU {cpu.Value:0}%");
        if (_showGpu && gpu.HasValue) parts.Add($"GPU {gpu.Value:0}%");
        if (_showRam && ram.HasValue) parts.Add($"RAM {ram.Value:0}%");
        _metrics.Text = string.Join("   •   ", parts);
        _metrics.Visibility = parts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    public void HideHud()
    {
        _noticeTimer.Stop();
        _notice.Visibility = Visibility.Collapsed;
        _value.Visibility = Visibility.Visible;
        _value.Text = "-- FPS";
        _hasFps = false;
        _lastGameWindow = IntPtr.Zero;
        Hide();
    }

    private void PositionOnGame(IntPtr gameWindow)
    {
        if (!GetWindowRect(gameWindow, out var rect)) return;
        var source = PresentationSource.FromVisual(this);
        var transform = source?.CompositionTarget?.TransformFromDevice;
        var toDevice = source?.CompositionTarget?.TransformToDevice;
        if (transform == null || toDevice == null) return;

        double gameW = rect.Right - rect.Left;
        double gameH = rect.Bottom - rect.Top;
        double hudW = ActualWidth * toDevice.Value.M11;
        double hudH = ActualHeight * toDevice.Value.M22;

        double xDevice = rect.Right - hudW - 26;
        double yDevice = rect.Top + 26;
        switch (_hudPosition)
        {
            case "Linksboven": xDevice = rect.Left + 26; yDevice = rect.Top + 26; break;
            case "Linksonder": xDevice = rect.Left + 26; yDevice = rect.Bottom - hudH - 26; break;
            case "Rechtsonder": xDevice = rect.Right - hudW - 26; yDevice = rect.Bottom - hudH - 26; break;
            case "Boven midden": xDevice = rect.Left + (gameW - hudW) / 2.0; yDevice = rect.Top + 26; break;
            case "Midden": xDevice = rect.Left + (gameW - hudW) / 2.0; yDevice = rect.Top + (gameH - hudH) / 2.0; break;
        }
        var point = transform.Value.Transform(new Point(xDevice, yDevice));
        Left = point.X;
        Top = point.Y;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            SetWindowPos(hwnd, HwndTopmost, (int)Math.Round(xDevice), (int)Math.Round(yDevice), 0, 0,
                SwpNoSize | SwpNoActivate | SwpShowWindow);
    }

    private void SetClickThrough()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        int style = GetWindowLong(hwnd, GwlExStyle);
        SetWindowLong(hwnd, GwlExStyle, style | WsExTransparent | WsExToolWindow | WsExNoActivate);
    }

    public static uint ForegroundProcessId()
    {
        var hwnd = GetForegroundWindow();
        return hwnd == IntPtr.Zero ? 0 : GetWindowThreadProcessId(hwnd, out var pid) == 0 ? 0 : pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll", SetLastError = true)] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll", SetLastError = true)] private static extern int SetWindowLong(IntPtr hwnd, int index, int value);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
}
