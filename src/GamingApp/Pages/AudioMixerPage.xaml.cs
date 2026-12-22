using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using GamingApp.Audio;
using GamingApp.Models;
using GamingApp.Services;

namespace GamingApp.Pages;

public partial class AudioMixerPage : UserControl, IAppPage
{
    private sealed class Strip
    {
        public int Index;
        public ChannelKind Kind;
        public Slider Fader;
        public Border MeterHost;
        public ToggleButton Mute;
        public ToggleButton Solo;
        public ToggleButton Mono;
        public ComboBox Device;
        public ComboBox Mode;
        public TextBox ProcessBox;
        public TextBox NameBox;
        public TextBlock Status;
        public TextBlock VolumeLabel;
        public ToggleButton MonitorToggle;
        public ComboBox MonitorOut;
        public Slider MonitorVol;
        public TextBlock MonitorLabel;
    }

    private readonly List<Strip> _strips = new();
    private readonly DispatcherTimer _timer;
    private bool _building;
    private string _signature = "";
    private Brush _bText, _bMuted, _bWarn;

    public AudioMixerPage()
    {
        InitializeComponent();
        _bText = (Brush)FindResource("B.Text");
        _bMuted = (Brush)FindResource("B.Muted");
        _bWarn = (Brush)FindResource("B.Warn");
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) => UpdateMeters();
        Loaded += (_, _) => _timer.Start();
        Unloaded += (_, _) => _timer.Stop();
    }

    public void OnActivated()
    {
        if (Engine == null) return;
        try { Engine.SyncChannels(); } catch { }
        BuildAll();
    }

    public void OnRefresh()
    {
        if (Engine == null) return;
        if (ComputeSignature() != _signature) BuildAll();
    }

    private string ComputeSignature()
    {
        var e = Engine;
        if (e == null) return "";
        var sb = new System.Text.StringBuilder();
        foreach (var c in e.State.Inputs)
            sb.Append(c.Key).Append('|').Append(c.Name).Append('|').Append((int)c.Mode).Append('|')
              .Append(c.DeviceId).Append('|').Append(c.ProcessName).Append('|')
              .Append(c.Mute ? 1 : 0).Append(c.Solo ? 1 : 0).Append(c.Mono ? 1 : 0).Append(';');
        sb.Append('#');
        foreach (var c in e.State.Outputs)
            sb.Append(c.Key).Append('|').Append(c.Name).Append('|').Append(c.DeviceId).Append('|')
              .Append(c.Mute ? 1 : 0).Append(c.Solo ? 1 : 0).Append(c.Mono ? 1 : 0).Append(';');
        return sb.ToString();
    }

    private AudioEngine Engine => App.Runtime?.Audio;

    private void BuildAll()
    {
        if (Engine == null) return;
        _building = true;
        try
        {
            var caps = DeviceList.GetCaptureDevices();
            var rends = DeviceList.GetRenderDevices();
            BuildMatrix();
            BuildStrips(caps, rends);
            BuildShare(rends);
            int ni = Engine.State.Inputs.Count, no = Engine.State.Outputs.Count;
            InputHeader.Text = $"Invoer ({ni})";
            OutputHeader.Text = $"Uitvoer ({no})";
            EngineStatusText.Text = Engine.Running
                ? $"Engine actief · 48 kHz · {ni} in / {no} uit"
                : "Engine gestopt";
            _signature = ComputeSignature();
        }
        finally { _building = false; }
    }

    // ----------------------------------------------------------------- matrix
    private void BuildShare(List<AudioDeviceInfo> rends)
    {
        var s = App.Runtime?.Settings;
        var keywords = new[] { "cable", "virtual", "voicemeeter", "sonar", "loopback", "stereo mix" };
        var virt = rends.Where(d => keywords.Any(k => d.Name.IndexOf(k, StringComparison.OrdinalIgnoreCase) >= 0)).ToList();
        bool none = virt.Count == 0;
        var list = none ? rends : virt;

        ShareDeviceCombo.Items.Clear();
        foreach (var d in list) ShareDeviceCombo.Items.Add(new ComboItem(d.Name, d.Id));

        string stored = s?.ShareDeviceId ?? "";
        var match = ShareDeviceCombo.Items.Cast<ComboItem>().FirstOrDefault(c => (string)c.Value == stored);
        if (match == null && stored.Length > 0)
        {
            var dev = rends.FirstOrDefault(d => d.Id == stored);
            ShareDeviceCombo.Items.Insert(0, new ComboItem(dev?.Name ?? stored, stored));
            match = (ComboItem)ShareDeviceCombo.Items[0];
        }
        match ??= ShareDeviceCombo.Items.Cast<ComboItem>().FirstOrDefault();
        ShareDeviceCombo.SelectedItem = match;
        ShareCheck.IsChecked = s?.ShareEnabled == true;
        ShareHint.Visibility = none ? Visibility.Visible : Visibility.Collapsed;
        bool on = s?.ShareEnabled == true;
        var cur = ShareDeviceCombo.SelectedItem as ComboItem;
        ShareStatus.Text = on
            ? $"Delen actief: {cur?.Label ?? "apparaat"} — Windows: Systeem > Geluid > App-grootte mengtafel"
            : "Delen uit";
        ShareStatus.Foreground = on
            ? (System.Windows.Media.Brush)TryFindResource("B.BtnSuccess") ?? (System.Windows.Media.Brush)FindResource("B.Muted")
            : (System.Windows.Media.Brush)FindResource("B.Muted");
    }

    private void Share_Changed(object sender, RoutedEventArgs e)
    {
        if (_building) return;
        ApplyShare();
    }

    private void ShareDevice_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_building) return;
        ApplyShare();
    }

    private void ApplyShare()
    {
        bool on = ShareCheck.IsChecked == true;
        var item = ShareDeviceCombo.SelectedItem as ComboItem;
        string id = item?.Value as string ?? "";
        if (on && id.Length == 0)
        {
            App.Runtime?.Notify("Kies een apparaat om naar te delen");
            return;
        }
        App.Runtime?.SetShare(on, id);
    }
    private void BuildMatrix()
    {
        MatrixHost.Children.Clear();
        var engine = Engine;
        int nIn = engine.State.Inputs.Count;
        int nOut = engine.State.Outputs.Count;
        var grid = new Grid { Margin = new Thickness(0, 0, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(200) });
        for (int o = 0; o < nOut; o++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
        for (int i = 0; i <= nIn; i++) grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(36) });

        void Place(UIElement el, int r, int c)
        {
            Grid.SetRow(el, r);
            Grid.SetColumn(el, c);
            grid.Children.Add(el);
        }

        Place(new TextBlock
        {
            Text = "Invoer ↓   /   Uitvoer →",
            Style = (Style)FindResource("Muted"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0)
        }, 0, 0);

        for (int o = 0; o < nOut; o++)
        {
            Place(new TextBlock
            {
                Text = engine.State.Outputs[o].Name,
                Style = (Style)FindResource("Text"),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                ToolTip = engine.State.Outputs[o].Name
            }, 0, o + 1);
        }

        for (int i = 0; i < nIn; i++)
        {
            Place(new TextBlock
            {
                Text = engine.State.Inputs[i].Name,
                Style = (Style)FindResource("Text"),
                FontSize = 11,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 10, 0),
                ToolTip = engine.State.Inputs[i].Name
            }, i + 1, 0);

            for (int o = 0; o < nOut; o++)
            {
                int ii = i, oo = o;
                var cell = new ToggleButton
                {
                    Style = (Style)FindResource("Chip"),
                    IsChecked = engine.State.Routes[i, o],
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Width = 34,
                    Height = 24,
                    Padding = new Thickness(0),
                    Margin = new Thickness(3),
                    Content = engine.State.Routes[i, o] ? "●" : "○",
                    ToolTip = $"{engine.State.Inputs[i].Name} → {engine.State.Outputs[o].Name}"
                };
                cell.Checked += (_, _) =>
                {
                    if (_building) return;
                    cell.Content = "●";
                    Engine.SetRoute(ii, oo, true);
                };
                cell.Unchecked += (_, _) =>
                {
                    if (_building) return;
                    cell.Content = "○";
                    Engine.SetRoute(ii, oo, false);
                };
                Place(cell, i + 1, o + 1);
            }
        }
        MatrixHost.Children.Add(grid);
    }

    // ----------------------------------------------------------------- strips
    private void BuildStrips(List<AudioDeviceInfo> caps, List<AudioDeviceInfo> rends)
    {
        InputHost.Children.Clear();
        OutputHost.Children.Clear();
        _strips.Clear();

        int nIn = Engine.State.Inputs.Count;
        int nOut = Engine.State.Outputs.Count;
        InputHost.Columns = Math.Max(1, Math.Min(4, nIn));
        OutputHost.Columns = Math.Max(1, Math.Min(4, nOut));

        for (int i = 0; i < nIn; i++) InputHost.Children.Add(BuildStrip(ChannelKind.Input, i, caps, rends));
        for (int i = 0; i < nOut; i++) OutputHost.Children.Add(BuildStrip(ChannelKind.Output, i, caps, rends));
    }

    private UIElement BuildStrip(ChannelKind kind, int index, List<AudioDeviceInfo> caps, List<AudioDeviceInfo> rends)
    {
        var engine = Engine;
        var state = kind == ChannelKind.Input ? engine.State.Inputs[index] : engine.State.Outputs[index];

        var strip = new Strip { Index = index, Kind = kind };
        var card = new Border
        {
            Background = (Brush)FindResource("B.Panel2"),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(10),
            Margin = new Thickness(0, 0, 10, 10),
            BorderBrush = (Brush)FindResource("B.Line"),
            BorderThickness = new Thickness(1)
        };
        var root = new StackPanel();

        // ---- naam (hernoembaar) + verwijderen
        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
        var nameBox = new TextBox
        {
            Style = (Style)FindResource("Box"),
            Text = state.Name,
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            Padding = new Thickness(6, 4, 6, 4)
        };
        nameBox.LostFocus += (_, _) =>
        {
            if (_building) return;
            var newName = nameBox.Text.Trim();
            if (newName.Length == 0 || newName == state.Name) { nameBox.Text = state.Name; return; }
            if (kind == ChannelKind.Input) Engine.SetInput(index, c => c.Name = newName);
            else Engine.SetOutput(index, c => c.Name = newName);
            BuildAll();
        };
        strip.NameBox = nameBox;
        DockPanel.SetDock(nameBox, Dock.Left);
        head.Children.Add(nameBox);

        if (state.Removable)
        {
            var del = new Button
            {
                Content = "✕",
                Style = (Style)FindResource("BtnDanger"),
                Width = 30,
                Padding = new Thickness(0),
                Margin = new Thickness(6, 0, 0, 0),
                FontSize = 12,
                ToolTip = "Dit kanaal verwijderen"
            };
            del.Click += (_, _) =>
            {
                bool ok = kind == ChannelKind.Input
                    ? Engine.RemoveChannel(ChannelKind.Input, index)
                    : Engine.RemoveChannel(ChannelKind.Output, index);
                if (!ok) App.Runtime?.Notify("Dit kanaal kan niet verwijderd worden");
                BuildAll();
            };
            DockPanel.SetDock(del, Dock.Right);
            head.Children.Add(del);
        }
        root.Children.Add(head);

        // ---- bron (alleen invoer)
        if (kind == ChannelKind.Input)
        {
            var mode = new ComboBox
            {
                Style = (Style)FindResource("Combo"),
                Margin = new Thickness(0, 6, 0, 0),
                FontSize = 12
            };
            mode.Items.Add(new ComboItem("Microfoon", SourceMode.Microphone));
            mode.Items.Add(new ComboItem("Apparaat-lus (loopback)", SourceMode.DeviceLoopback));
            mode.Items.Add(new ComboItem("Proces-audio (per app)", SourceMode.Process));
            mode.Items.Add(new ComboItem("Mono mengsel (alle invoeren)", SourceMode.MonoMix));
            mode.Items.Add(new ComboItem("Clip geluid", SourceMode.Sound));
            mode.Items.Add(new ComboItem("Uit", SourceMode.None));
            mode.SelectedItem = mode.Items.Cast<ComboItem>().FirstOrDefault(c => (SourceMode)c.Value == state.Mode) ?? mode.Items[0];
            mode.SelectionChanged += (_, _) =>
            {
                if (_building || mode.SelectedItem is not ComboItem item) return;
                if ((SourceMode)item.Value == state.Mode) return;
                Engine.SetInput(index, c => c.Mode = (SourceMode)item.Value, applySource: true);
                BuildAll();
            };
            strip.Mode = mode;
            root.Children.Add(mode);

            if (state.Mode == SourceMode.Process)
            {
                var proc = new TextBox
                {
                    Style = (Style)FindResource("Box"),
                    Margin = new Thickness(0, 6, 0, 0),
                    Text = state.ProcessName,
                    FontSize = 12,
                    ToolTip = "Procesnamen, komma gescheiden (zonder .exe). Bijv: FortniteClient-Win64-Shipping,Discord"
                };
                proc.LostFocus += (_, _) =>
                {
                    if (_building) return;
                    if (proc.Text != state.ProcessName)
                        Engine.SetInput(index, c => c.ProcessName = proc.Text.Trim(), applySource: true);
                };
                strip.ProcessBox = proc;
                root.Children.Add(proc);
                root.Children.Add(new TextBlock
                {
                    Text = "bijv. FortniteClient-Win64-Shipping, Discord, Spotify",
                    Style = (Style)FindResource("Muted"),
                    FontSize = 10,
                    Margin = new Thickness(0, 3, 0, 0)
                });
            }
            else if (state.Mode == SourceMode.MonoMix)
            {
                root.Children.Add(new TextBlock
                {
                    Text = "Gemiddelde van alle andere invoeren (handig voor een game-mix).",
                    Style = (Style)FindResource("Muted"),
                    FontSize = 10,
                    Margin = new Thickness(0, 6, 0, 0)
                });
            }
            else if (state.Mode == SourceMode.Sound)
            {
                root.Children.Add(new TextBlock
                {
                    Text = "Speelt het clip-geluid af zodra er een clip wordt gemaakt.",
                    Style = (Style)FindResource("Muted"),
                    FontSize = 10,
                    Margin = new Thickness(0, 6, 0, 0)
                });
            }
            else
            {
                var device = new ComboBox
                {
                    Style = (Style)FindResource("Combo"),
                    Margin = new Thickness(0, 6, 0, 0),
                    FontSize = 11
                };
                var devices = state.Mode == SourceMode.DeviceLoopback ? rends : caps;
                device.Items.Add(new ComboItem(state.Mode == SourceMode.DeviceLoopback ? "Standaard apparaat" : "Standaard microfoon", ""));
                foreach (var d in devices) device.Items.Add(new ComboItem(d.Name, d.Id));
                var match = device.Items.Cast<ComboItem>().FirstOrDefault(c => (string)c.Value == state.DeviceId);
                device.SelectedItem = match ?? device.Items[0];
                device.SelectionChanged += (_, _) =>
                {
                    if (_building || device.SelectedItem is not ComboItem item) return;
                    if ((string)item.Value == state.DeviceId) return;
                    Engine.SetInput(index, c => c.DeviceId = (string)item.Value, applySource: true);
                };
                strip.Device = device;
                root.Children.Add(device);
            }

            // ---- hoor jezelf (monitoring)
            root.Children.Add(BuildMonitorSection(strip, index, state));
        }
        else
        {
            var device = new ComboBox
            {
                Style = (Style)FindResource("Combo"),
                Margin = new Thickness(0, 2, 0, 0),
                FontSize = 11
            };
            var devices = rends;
            device.Items.Add(new ComboItem("Standaard uitvoer", ""));
            foreach (var d in devices) device.Items.Add(new ComboItem(d.Name, d.Id));
            var match = device.Items.Cast<ComboItem>().FirstOrDefault(c => (string)c.Value == state.DeviceId);
            device.SelectedItem = match ?? device.Items[0];
            device.SelectionChanged += (_, _) =>
            {
                if (_building || device.SelectedItem is not ComboItem item) return;
                if ((string)item.Value == state.DeviceId) return;
                Engine.SetOutput(index, c => c.DeviceId = (string)item.Value, applyDevice: true);
            };
            strip.Device = device;
            root.Children.Add(device);
        }

        // ---- fader + meter + chips
        var area = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        area.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });
        area.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        area.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var fader = new Slider
        {
            Style = (Style)FindResource("Fader"),
            Value = state.Volume,
            Height = 150,
            VerticalAlignment = VerticalAlignment.Top
        };
        fader.ValueChanged += (_, _) =>
        {
            if (_building) return;
            if (kind == ChannelKind.Input) Engine.SetInput(index, c => c.Volume = fader.Value);
            else Engine.SetOutput(index, c => c.Volume = fader.Value);
            strip.VolumeLabel.Text = $"{fader.Value:P0}";
        };
        strip.Fader = fader;

        var meterHost = Meter.CreateVertical(150);
        strip.MeterHost = meterHost;

        var side = new StackPanel { Margin = new Thickness(4, 0, 0, 0) };
        var vol = new TextBlock
        {
            Text = $"{state.Volume:P0}",
            Style = (Style)FindResource("Muted"),
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        strip.VolumeLabel = vol;
        side.Children.Add(vol);

        ToggleButton MakeChip(string label, bool initial, Action<bool> apply, Style style)
        {
            var b = new ToggleButton
            {
                Content = label,
                Style = style,
                IsChecked = initial,
                Margin = new Thickness(0, 6, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(0, 4, 0, 4),
                ToolTip = label == "Dempen" ? "Dit kanaal stil" : label == "Solo" ? "Alleen dit kanaal klinkt" : "Dit kanaal mono maken"
            };
            b.Checked += (_, _) => { if (!_building) apply(true); };
            b.Unchecked += (_, _) => { if (!_building) apply(false); };
            return b;
        }

        strip.Mute = MakeChip("Dempen", state.Mute,
            v => { if (kind == ChannelKind.Input) Engine.SetInput(index, c => c.Mute = v); else Engine.SetOutput(index, c => c.Mute = v); },
            (Style)FindResource("ChipMute"));
        strip.Solo = MakeChip("Solo", state.Solo,
            v => { if (kind == ChannelKind.Input) Engine.SetInput(index, c => c.Solo = v); else Engine.SetOutput(index, c => c.Solo = v); },
            (Style)FindResource("ChipSolo"));
        strip.Mono = MakeChip("Mono", state.Mono,
            v => { if (kind == ChannelKind.Input) Engine.SetInput(index, c => c.Mono = v); else Engine.SetOutput(index, c => c.Mono = v); },
            (Style)FindResource("Chip"));

        side.Children.Add(strip.Mute);
        side.Children.Add(strip.Solo);
        side.Children.Add(strip.Mono);

        Grid.SetColumn(fader, 0);
        Grid.SetColumn(meterHost, 1);
        Grid.SetColumn(side, 2);
        area.Children.Add(fader);
        area.Children.Add(meterHost);
        area.Children.Add(side);
        root.Children.Add(area);

        var status = new TextBlock
        {
            Text = "",
            Style = (Style)FindResource("Muted"),
            FontSize = 10,
            Margin = new Thickness(0, 8, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        strip.Status = status;
        root.Children.Add(status);

        card.Child = root;
        _strips.Add(strip);
        return card;
    }

    private UIElement BuildMonitorSection(Strip strip, int index, AudioChannelState state)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };

        panel.Children.Add(new TextBlock
        {
            Text = "Microfoon-monitoring (standaard uit)",
            Style = (Style)FindResource("Muted"),
            FontSize = 11,
            Margin = new Thickness(0, 0, 0, 4)
        });

        var toggle = new ToggleButton
        {
            Content = "Ik wil mezelf in mijn uitvoer horen",
            Style = (Style)FindResource("Chip"),
            IsChecked = state.MonitorVolume > 0,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(0, 4, 0, 4),
            Margin = new Thickness(0),
            ToolTip = "Eigen microfoon direct horen in een uitvoer (monitor)"
        };
        strip.MonitorToggle = toggle;
        panel.Children.Add(toggle);
        if (state.Mode == SourceMode.Microphone)
        {
            panel.Children.Add(new TextBlock
            {
                Text = "Uit = je hoort jezelf niet terug. De microfoon kan wel in gameclips worden opgenomen.",
                Style = (Style)FindResource("Muted"),
                FontSize = 10,
                Margin = new Thickness(0, 5, 0, 0)
            });
        }

        var outCombo = new ComboBox
        {
            Style = (Style)FindResource("Combo"),
            Margin = new Thickness(0, 6, 0, 0),
            FontSize = 11,
            IsEnabled = state.MonitorVolume > 0
        };
        outCombo.Items.Add(new ComboItem("Kies uitvoer...", ""));
        foreach (var o in Engine.State.Outputs)
            outCombo.Items.Add(new ComboItem(o.Name, o.Key));
        var sel = outCombo.Items.Cast<ComboItem>().FirstOrDefault(c => (string)c.Value == state.MonitorKey);
        outCombo.SelectedItem = sel ?? outCombo.Items[0];
        strip.MonitorOut = outCombo;
        panel.Children.Add(outCombo);

        var testButton = new Button
        {
            Content = "🎤 Microfoon testen (8 sec)",
            Style = (Style)FindResource("Btn"),
            Margin = new Thickness(0, 8, 0, 0),
            Padding = new Thickness(12, 7, 12, 7),
            IsEnabled = state.Mode == SourceMode.Microphone
        };
        panel.Children.Add(testButton);

        var testStatus = new TextBlock
        {
            Text = "Test speelt tijdelijk naar je gekozen uitvoer; monitoring keert na 8 seconden terug.",
            Style = (Style)FindResource("Muted"),
            FontSize = 10,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 5, 0, 0)
        };
        panel.Children.Add(testStatus);
        var volRow = new DockPanel { Margin = new Thickness(0, 6, 0, 0), IsEnabled = state.MonitorVolume > 0 };
        var volLabel = new TextBlock
        {
            Text = $"{state.MonitorVolume:P0}",
            Style = (Style)FindResource("Muted"),
            FontSize = 11,
            Width = 44,
            VerticalAlignment = VerticalAlignment.Center
        };
        strip.MonitorLabel = volLabel;
        DockPanel.SetDock(volLabel, Dock.Right);
        volRow.Children.Add(volLabel);

        var slider = new Slider
        {
            Style = (Style)FindResource("FaderH"),
            Value = state.MonitorVolume,
            Minimum = 0,
            Maximum = 1.5,
            VerticalAlignment = VerticalAlignment.Center
        };
        strip.MonitorVol = slider;
        volRow.Children.Add(slider);
        panel.Children.Add(volRow);

        void Apply()
        {
            if (_building) return;
            double vol = toggle.IsChecked == true ? Math.Max(slider.Value, 0.01) : 0;
            string key = outCombo.SelectedItem is ComboItem ci ? (string)ci.Value : "";
            if (vol > 0 && key.Length == 0 && Engine.State.Outputs.Count > 0)
            {
                key = Engine.State.Outputs[0].Key;
                outCombo.SelectedItem = outCombo.Items.Cast<ComboItem>().First(c => (string)c.Value == key);
            }
            Engine.SetInput(index, c => { c.MonitorKey = key; c.MonitorVolume = vol; });
            volLabel.Text = $"{vol:P0}";
            outCombo.IsEnabled = vol > 0;
            volRow.IsEnabled = true;
        }

        toggle.Checked += (_, _) =>
        {
            if (_building) return;
            if (slider.Value <= 0) slider.Value = 0.8;
            Apply();
        };
        toggle.Unchecked += (_, _) =>
        {
            if (_building) return;
            Apply();
        };
        outCombo.SelectionChanged += (_, _) =>
        {
            if (_building) return;
            if (toggle.IsChecked == true) Apply();
        };
        slider.ValueChanged += (_, _) =>
        {
            if (_building) return;
            volLabel.Text = $"{slider.Value:P0}";
            if (toggle.IsChecked == true) Apply();
        };
        testButton.Click += (_, _) =>
        {
            if (_building) return;
            string originalKey = state.MonitorKey;
            double originalVol = state.MonitorVolume;
            string testKey = outCombo.SelectedItem is ComboItem ci ? (string)ci.Value : "";
            if (testKey.Length == 0 && Engine.State.Outputs.Count > 0)
            {
                testKey = Engine.State.Outputs[0].Key;
                var testOut = outCombo.Items.Cast<ComboItem>().FirstOrDefault(c => (string)c.Value == testKey);
                if (testOut != null) outCombo.SelectedItem = testOut;
            }
            if (testKey.Length == 0)
            {
                testStatus.Text = "Geen uitvoer gevonden om naar te testen.";
                return;
            }

            testButton.IsEnabled = false;
            testStatus.Text = "Test actief — spreek nu in je microfoon.";
            Engine.SetInput(index, c =>
            {
                c.MonitorKey = testKey;
                c.MonitorVolume = 0.8;
            });

            var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                Engine.SetInput(index, c =>
                {
                    c.MonitorKey = originalKey;
                    c.MonitorVolume = originalVol;
                });
                testButton.IsEnabled = true;
                testStatus.Text = "Test gestopt — monitoring keerde terug naar je vorige instelling.";
                _building = true;
                toggle.IsChecked = originalVol > 0;
                if (!string.IsNullOrWhiteSpace(originalKey))
                {
                    var originalOut = outCombo.Items.Cast<ComboItem>().FirstOrDefault(c => (string)c.Value == originalKey);
                    if (originalOut != null) outCombo.SelectedItem = originalOut;
                }
                slider.Value = originalVol;
                _building = false;
                Apply();
            };
            timer.Start();
        };

        return panel;
    }

    private void UpdateMeters()
    {
        var engine = Engine;
        if (engine == null) return;
        foreach (var s in _strips)
        {
            try
            {
                AudioChannelState ch;
                string st;
                if (s.Kind == ChannelKind.Input)
                {
                    if (s.Index >= engine.State.Inputs.Count) continue;
                    ch = engine.State.Inputs[s.Index];
                    st = engine.GetInputStatus(s.Index);
                    Meter.SetVertical(s.MeterHost, engine.GetInputPeak(s.Index));
                }
                else
                {
                    if (s.Index >= engine.State.Outputs.Count) continue;
                    ch = engine.State.Outputs[s.Index];
                    st = engine.GetOutputStatus(s.Index);
                    Meter.SetVertical(s.MeterHost, engine.GetOutputPeak(s.Index));
                }
                if (!string.Equals(s.Status.Text, st, StringComparison.Ordinal)) s.Status.Text = st;
                var want = ch.Solo ? _bWarn : ch.Mute ? _bMuted : _bText;
                if (!Equals(s.NameBox.Foreground, want)) s.NameBox.Foreground = want;
            }
            catch { }
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        Engine?.SaveAll();
        App.Runtime?.Notify("Audio instellingen opgeslagen");
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        var result = MessageBox.Show("Alle routing wissen en terug naar standaard?", "Resetten",
            MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (result != MessageBoxResult.Yes) return;
        var engine = Engine;
        if (engine == null) return;
        int nIn = engine.State.Inputs.Count, nOut = engine.State.Outputs.Count;
        int rec = engine.State.Outputs.FindIndex(o => o.Key == AudioEngine.RecordingKey);
        for (int i = 0; i < nIn; i++)
        for (int o = 0; o < nOut; o++)
            engine.SetRoute(i, o, false);
        for (int i = 0; i < nIn; i++)
        {
            var ch = engine.State.Inputs[i];
            if (ch.Mode == SourceMode.Microphone)
            {
                if (rec >= 0) engine.SetRoute(i, rec, true);
            }
            if (ch.Key == "in-sound" && nOut > 0) engine.SetRoute(i, 0, true);
        }
        BuildAll();
        App.Runtime?.Notify("Routing opnieuw ingesteld");
    }

    private void AddInput_Click(object sender, RoutedEventArgs e)
    {
        var ch = Engine?.AddChannel(ChannelKind.Input);
        if (ch == null) { App.Runtime?.Notify("Maximaal 12 invoerkanalen"); return; }
        BuildAll();
    }

    private void AddOutput_Click(object sender, RoutedEventArgs e)
    {
        var ch = Engine?.AddChannel(ChannelKind.Output);
        if (ch == null) { App.Runtime?.Notify("Maximaal 12 uitvoerkanalen"); return; }
        BuildAll();
    }

    private sealed class ComboItem
    {
        public string Label { get; }
        public object Value { get; }
        public ComboItem(string label, object value)
        {
            Label = label;
            Value = value;
        }
        public override string ToString() => Label;
    }
}
