using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using GamingApp.Models;
using GamingApp.Services;

namespace GamingApp.Pages;

public partial class RecorderPage : UserControl, IAppPage
{
    private readonly DispatcherTimer _timer;
    private bool _building;

    public RecorderPage()
    {
        InitializeComponent();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _timer.Tick += (_, _) => UpdateState();
        Loaded += (_, _) => { Build(); _timer.Start(); };
        Unloaded += (_, _) => _timer.Stop();
    }

    public void OnActivated() => Build();
    public void OnRefresh() => Build();

    private AppSettings S => App.Runtime?.Settings;

    private void Build()
    {
        if (S == null) return;
        _building = true;
        try
        {
            if (BufferMinutesCombo.Items.Count == 0)
            {
                BufferMinutesCombo.ItemsSource = new[] { "1", "2", "3", "4", "5", "Custom" };
                FpsCombo.ItemsSource = new[] { "24", "30", "60", "120" };
                BitrateCombo.ItemsSource = new[] { "4000", "8000", "12000", "16000", "20000", "30000" };
                CaptureCombo.Items.Clear();
                CaptureCombo.Items.Add(new Item("Game venster (alleen spel)", "window"));
                CaptureCombo.Items.Add(new Item("Heel scherm (test)", "desktop"));
                ResolutionCombo.Items.Clear();
                ResolutionCombo.Items.Add(new Item("Bron (native)", "source"));
                ResolutionCombo.Items.Add(new Item("1280x720 (HD)", "1280x720"));
                ResolutionCombo.Items.Add(new Item("1920x1080 (FHD)", "1920x1080"));
                ResolutionCombo.Items.Add(new Item("2560x1440 (QHD)", "2560x1440"));
                ResolutionCombo.Items.Add(new Item("3840x2160 (4K)", "3840x2160"));
            }

            int bm = S.BufferMinutes;
            if (bm >= 1 && bm <= 5)
            {
                BufferMinutesCombo.SelectedItem = bm.ToString();
                BufferMinutesCustom.Visibility = Visibility.Collapsed;
            }
            else
            {
                BufferMinutesCombo.SelectedItem = "Custom";
                BufferMinutesCustom.Text = bm.ToString();
                BufferMinutesCustom.Visibility = Visibility.Visible;
            }
            FpsCombo.SelectedItem = S.Fps.ToString();
            BitrateCombo.SelectedItem = S.VideoBitrateKbps.ToString();
            CaptureCombo.SelectedItem = CaptureCombo.Items.Cast<Item>()
                .FirstOrDefault(i => (string)i.Value == S.CaptureMode)
                ?? CaptureCombo.Items.Cast<Item>().First(i => (string)i.Value == "window");
            ResolutionCombo.SelectedItem = ResolutionCombo.Items.Cast<Item>()
                .FirstOrDefault(i => (string)i.Value == S.Resolution) ?? ResolutionCombo.Items[0];
            MouseCheck.IsChecked = S.CaptureMouse;
            AutoRecordCheck.IsChecked = S.AutoRecordOnStart;

            var ff = FFmpegLocator.Get();
            EncoderCombo.Items.Clear();
            if (ff.Available)
            {
                if (!string.IsNullOrEmpty(ff.HwEncoder))
                    EncoderCombo.Items.Add(new Item($"{ff.HwEncoder} (hardware)", ff.HwEncoder));
                EncoderCombo.Items.Add(new Item("libx264 (software)", "libx264"));
                EncoderCombo.Items.Add(new Item("Automatisch", "auto"));
                EncoderCombo.SelectedItem = EncoderCombo.Items.Cast<Item>()
                    .FirstOrDefault(i => (string)i.Value == S.Encoder)
                    ?? EncoderCombo.Items.Cast<Item>().Last();
                FfmpegText.Text = ff.VersionLine.Length > 0 ? ff.VersionLine : "ffmpeg gevonden";
            }
            else
            {
                EncoderCombo.Items.Add(new Item("Automatisch (ffmpeg ontbreekt)", "auto"));
                EncoderCombo.SelectedIndex = 0;
                FfmpegText.Text = "ffmpeg.exe NIET gevonden - plaats ffmpeg naast REPLAYX.exe";
            }
            EncoderText.Text = ff.Available
                ? $"Encoder: {(S.Encoder == "auto" ? ff.Encoder : S.Encoder)}"
                : "Encoder: -";
        }
        finally { _building = false; }
        UpdateState();
    }

    private void UpdateState()
    {
        var rt = App.Runtime;
        if (rt == null) return;
        bool rec = rt.Recorder.IsRecording;
        bool want = rt.Recorder.WantRecording;
        StateDot.Opacity = rec ? 1 : want ? 0.7 : 0.3;
        StateText.Text = rec ? "OPNAME ACTIEF" : want ? "WACHT OP GAMEVENSTER" : "Gestopt";
        StateText.Foreground = rec ? (System.Windows.Media.Brush)FindResource("B.Accent2")
            : want ? (System.Windows.Media.Brush)FindResource("B.Warn")
            : (System.Windows.Media.Brush)FindResource("B.Muted");
        ToggleBtn.Content = want ? "Opname stoppen" : "Opname starten";
        if (!string.IsNullOrEmpty(rt.Recorder.Status))
            StateText.ToolTip = rt.Recorder.Status;

        try
        {
            var (earliest, latest) = rt.Recorder.BufferRange();
            if (latest > earliest)
            {
                double secs = (latest - earliest).TotalSeconds;
                BufferRangeText.Text =
                    $"Buffer: {(int)secs / 60:00}:{(int)secs % 60:00} beschikbaar " +
                    $"({earliest.ToLocalTime():HH:mm:ss} - {latest.ToLocalTime():HH:mm:ss})";
            }
            else BufferRangeText.Text = "Buffer: leeg";
        }
        catch { }

        var ff = FFmpegLocator.Get();
        if (ff.Available) EncoderText.Text = $"Encoder: {(S.Encoder == "auto" ? ff.Encoder : S.Encoder)}";
    }

    private void Toggle_Click(object sender, RoutedEventArgs e)
    {
        var rt = App.Runtime;
        if (rt == null) return;
        if (rt.Recorder.WantRecording) rt.StopRecording(); else rt.StartRecording();
        UpdateState();
    }

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        App.Runtime?.Recorder.ClearBuffer();
        App.Runtime?.Notify("Buffer geleegd");
        UpdateState();
    }

    private void Setting_Changed(object sender, RoutedEventArgs e) => Save();
    private void Setting_Changed(object sender, SelectionChangedEventArgs e) => Save();

    private void Save()
    {
        if (_building) return;
        var rt = App.Runtime;
        if (rt == null) return;
        try
        {
            var s = rt.Settings;
            if (BufferMinutesCombo.SelectedItem is string bm)
            {
                if (bm == "Custom")
                {
                    BufferMinutesCustom.Visibility = Visibility.Visible;
                    if (int.TryParse(BufferMinutesCustom.Text, out var custom))
                        s.BufferMinutes = Math.Clamp(custom, 1, 120);
                }
                else
                {
                    BufferMinutesCustom.Visibility = Visibility.Collapsed;
                    s.BufferMinutes = int.Parse(bm);
                }
            }
            if (FpsCombo.SelectedItem is string fps && int.TryParse(fps, out var f)) s.Fps = f;
            if (BitrateCombo.SelectedItem is string br && int.TryParse(br, out var b)) s.VideoBitrateKbps = b;
            if (CaptureCombo.SelectedItem is Item cm) s.CaptureMode = (string)cm.Value;
            if (ResolutionCombo.SelectedItem is Item rm) s.Resolution = (string)rm.Value;
            if (EncoderCombo.SelectedItem is Item em) s.Encoder = (string)em.Value;
            s.CaptureMouse = MouseCheck.IsChecked == true;
            s.AutoRecordOnStart = AutoRecordCheck.IsChecked == true;
            rt.ApplySettings(s);
            SaveHint.Text = "Opgeslagen " + DateTime.Now.ToString("HH:mm:ss");
        }
        catch (Exception ex) { SaveHint.Text = "Fout: " + ex.Message; }
    }

    private sealed class Item
    {
        public string Label { get; }
        public object Value { get; }
        public Item(string label, object value)
        {
            Label = label;
            Value = value;
        }
        public override string ToString() => Label;
    }
}
