using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GamingApp.Services;
using GamingApp.Services.Editor;

namespace GamingApp.Pages;

public partial class EditorPage : UserControl, IAppPage
{
    public static readonly List<string> Pending = new();

    private const double RulerH = 26;
    private const double TrackH = 44;
    private const int TrackVideo = 0, TrackOverlay = 1, TrackText = 2, TrackAudio = 3;

    private readonly EditorProject _proj = new();
    private readonly List<(object Obj, Border Bdl)> _blocks = new();
    private readonly Dictionary<string, BitmapImage> _imgCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _thumbTried = new(StringComparer.OrdinalIgnoreCase);

    private int _selSeg = -1;
    private TextElement _selText;
    private ImageOverlay _selImg;
    private AudioOverlay _selAud;
    private EditMedia _selMedia;

    private bool _building;
    private bool _exporting;
    private CancellationTokenSource _cts;

    // tijdlijn
    private double _pps = 26;
    private bool _snap = true;
    private System.Windows.Shapes.Rectangle _playheadLine;

    // slepen van blokken
    private object _dragObj;
    private Border _dragBlock;
    private string _dragMode = "";
    private double _dragX0, _dragOrigLeft, _dragOrigWidth;
    private double _dragOrigStart, _dragOrigIn, _dragOrigOut, _dragOrigDur, _dragOrigSpeed, _dragDx;
    private double _dragNewStart, _dragNewDur;
    private int _dragSegIdx, _dragTarget;

    // slepen in het beeld
    private object _ovDragObj;
    private double _ovOffX, _ovOffY;

    // preview/afspelen
    private double _playT;
    private bool _playing;
    private bool _seeking;
    private int _imgW = 1920, _imgH = 1080;
    private bool _previewBusy, _previewAgain;
    private DispatcherTimer _playTimer;
    private DispatcherTimer _debounce;

    // tabbladen
    private string _mediaTab = "media";
    private string _inspectorTab = "inspector";
    private string _bottomTab = "timeline";

    private static readonly (string Key, string Label)[] MediaTabs =
    {
        ("media", "Media"), ("audio", "Audio"), ("text", "Tekst"), ("effects", "Effects"),
        ("trans", "Overg."), ("filters", "Filters"), ("stickers", "Stickers")
    };

    public EditorPage()
    {
        InitializeComponent();
        BuildStaticCombos();
        BuildMediaTabButtons();
        BuildTrackHeaders();

        _debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            _ = RenderPreviewAsync();
        };
        _playTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _playTimer.Tick += (_, _) => PlayTick();

        OverlayCanvas.MouseMove += Overlay_DragMove;
        OverlayCanvas.MouseLeftButtonUp += Overlay_DragUp;

        Loaded += (_, _) => RefreshAll();
        Unloaded += (_, _) =>
        {
            Pause();
            _debounce?.Stop();
        };
    }

    public void OnActivated()
    {
        if (Pending.Count > 0)
        {
            var paths = Pending.ToList();
            Pending.Clear();
            AddPaths(paths);
        }
        RefreshAll();
    }

    public void OnRefresh() => RefreshAll();

    // ---------------------------------------------------------------- hulp

    private Style ST(string key) => (Style)FindResource(key);
    private Brush Br(string key) => (Brush)FindResource(key);

    private static string F(double v) => v.ToString("0.#", CultureInfo.InvariantCulture);

    private static Brush BrushFrom(string color)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(color)) return Brushes.White;
            var b = new BrushConverter().ConvertFromString(color) as Brush;
            if (b != null && b.CanFreeze) b.Freeze();
            return b ?? Brushes.White;
        }
        catch { return Brushes.White; }
    }

    private static ComboBoxItem CI(string label, object tag)
    {
        var item = new ComboBoxItem { Content = label, Tag = tag };
        item.Foreground = (Brush)Application.Current?.TryFindResource("B.Text") ?? Brushes.White;
        return item;
    }

    private static object TagOf(ComboBox c) => (c?.SelectedItem as ComboBoxItem)?.Tag;

    private static void SelectByTag(ComboBox c, string tag)
    {
        if (c == null) return;
        c.SelectedIndex = -1;
        foreach (ComboBoxItem i in c.Items)
            if ((string)i.Tag == tag) { i.IsSelected = true; return; }
        if (c.Items.Count > 0) c.SelectedIndex = 0;
    }

    private EditSegment SelSeg => _selSeg >= 0 && _selSeg < _proj.Segments.Count ? _proj.Segments[_selSeg] : null;

    private bool IsSelectedObj(object o) =>
        ReferenceEquals(o, _selText) || ReferenceEquals(o, _selImg) || ReferenceEquals(o, _selAud) ||
        (o is EditSegment s && SelSeg == s);

    private bool SeekSafe() => _dragObj == null && _ovDragObj == null;

    private void SelectSeg(int idx, bool seek = true)
    {
        bool changed = _selSeg != idx;
        _selSeg = idx;
        _selText = null; _selImg = null; _selAud = null;
        ApplySelectionVisuals();
        RenderInspector();
        if (seek && changed && idx >= 0)
        {
            var starts = _proj.SegmentStarts();
            if (idx < starts.Count) SetPlayTime(starts[idx]);
        }
    }

    private void SelectText(TextElement t)
    {
        bool changed = !ReferenceEquals(_selText, t);
        _selSeg = -1; _selText = t; _selImg = null; _selAud = null;
        ApplySelectionVisuals();
        UpdateOverlayVisuals();
        RenderInspector();
        if (SeekSafe() && changed) SetPlayTime(t.Start);
    }

    private void SelectImg(ImageOverlay o)
    {
        bool changed = !ReferenceEquals(_selImg, o);
        _selSeg = -1; _selText = null; _selImg = o; _selAud = null;
        ApplySelectionVisuals();
        UpdateOverlayVisuals();
        RenderInspector();
        if (SeekSafe() && changed) SetPlayTime(o.Start);
    }

    private void SelectAud(AudioOverlay a)
    {
        bool changed = !ReferenceEquals(_selAud, a);
        _selSeg = -1; _selText = null; _selImg = null; _selAud = a;
        ApplySelectionVisuals();
        RenderInspector();
        if (SeekSafe() && changed) SetPlayTime(a.Start);
    }

    private void DeselectAll()
    {
        _selSeg = -1; _selText = null; _selImg = null; _selAud = null;
        ApplySelectionVisuals();
        UpdateOverlayVisuals();
        RenderInspector();
    }

    private void ApplySelectionVisuals()
    {
        foreach (var (o, bdl) in _blocks)
            bdl.BorderBrush = IsSelectedObj(o) ? Br("B.Accent2") : Br("B.Line");
    }

    // ---------------------------------------------------------------- setup

    private void BuildStaticCombos()
    {
        OutFormatCombo.Items.Add(CI("MP4 (H.264)", "mp4"));
        OutFormatCombo.Items.Add(CI("MKV (alles)", "mkv"));
        OutFormatCombo.Items.Add(CI("WebM (VP9)", "webm"));
        OutFormatCombo.Items.Add(CI("MOV (QuickTime)", "mov"));
        OutFormatCombo.Items.Add(CI("GIF (animatie)", "gif"));
        OutFormatCombo.SelectedIndex = 0;

        OutResCombo.Items.Add(CI("Bron (origineel)", "source"));
        OutResCombo.Items.Add(CI("1280x720 (HD)", "1280x720"));
        OutResCombo.Items.Add(CI("1920x1080 (FHD)", "1920x1080"));
        OutResCombo.Items.Add(CI("2560x1440 (QHD)", "2560x1440"));
        OutResCombo.Items.Add(CI("3840x2160 (4K)", "3840x2160"));
        OutResCombo.Items.Add(CI("7680x4320 (8K)", "7680x4320"));
        OutResCombo.SelectedIndex = 2;

        OutFpsCombo.Items.Add(CI("Bron", "0"));
        OutFpsCombo.Items.Add(CI("24", "24"));
        OutFpsCombo.Items.Add(CI("25", "25"));
        OutFpsCombo.Items.Add(CI("30", "30"));
        OutFpsCombo.Items.Add(CI("50", "50"));
        OutFpsCombo.Items.Add(CI("60", "60"));
        OutFpsCombo.Items.Add(CI("120", "120"));
        OutFpsCombo.SelectedIndex = 5;

        PresetCombo.Items.Add(CI("1080p 60 fps (aanbevolen)", "fhd60"));
        PresetCombo.Items.Add(CI("720p 60 fps (snel)", "hd720"));
        PresetCombo.Items.Add(CI("1080p 30 fps (snel)", "snelp"));
        PresetCombo.Items.Add(CI("4K 30 fps (hoog)", "4k"));
        PresetCombo.Items.Add(CI("GIF (animatie)", "gif"));
        PresetCombo.Items.Add(CI("Eigen instellingen", "eigen"));
        _building = true;
        PresetCombo.SelectedIndex = 0;
        _building = false;

        OutQualityCombo.Items.Add(CI("Snel (sneller, grover)", "snel"));
        OutQualityCombo.Items.Add(CI("Midden (aanbevolen)", "midden"));
        OutQualityCombo.Items.Add(CI("Hoog (langzaam, fijn)", "hoog"));
        OutQualityCombo.SelectedIndex = 1;

        RebuildCodecCombos();
        UpdateProjectInfo();
    }

    private void RebuildCodecCombos()
    {
        string fmt = (string)(TagOf(OutFormatCombo) ?? "mp4");
        bool gif = fmt == "gif";

        string prevV = (string)(TagOf(OutVideoCodecCombo) ?? "auto");
        string prevA = (string)(TagOf(OutAudioCodecCombo) ?? "auto");

        var ff = FFmpegLocator.Get();
        bool hw = !string.IsNullOrEmpty(ff.HwEncoder);

        OutVideoCodecCombo.Items.Clear();
        OutVideoCodecCombo.Items.Add(CI("Automatisch", "auto"));
        foreach (var c in EditorExporter.VideoCodecOptions(fmt, hw))
            OutVideoCodecCombo.Items.Add(CI(CodeLabel(c), c));
        int vi = OutVideoCodecCombo.Items.Cast<ComboBoxItem>().ToList()
            .FindIndex(i => (string)i.Tag == prevV);
        OutVideoCodecCombo.SelectedIndex = vi >= 0 ? vi : 0;

        OutAudioCodecCombo.Items.Clear();
        OutAudioCodecCombo.Items.Add(CI("Automatisch", "auto"));
        foreach (var c in EditorExporter.AudioCodecOptions(fmt))
            OutAudioCodecCombo.Items.Add(CI(AudioLabel(c), c));
        int ai = OutAudioCodecCombo.Items.Cast<ComboBoxItem>().ToList()
            .FindIndex(i => (string)i.Tag == prevA);
        OutAudioCodecCombo.SelectedIndex = ai >= 0 ? ai : 0;

        OutVideoCodecCombo.IsEnabled = !gif;
        OutAudioCodecCombo.IsEnabled = !gif;
    }

    private static string CodeLabel(string c) => c switch
    {
        "libx264" => "libx264 (H.264 - aanbevolen)",
        "libx265" => "libx265 (H.265/HEVC)",
        "libaom-av1" => "libaom-av1 (AV1 - langzaam)",
        "libvpx-vp9" => "libvpx-vp9 (VP9)",
        "libvpx" => "libvpx (VP8)",
        "h264_nvenc" => "h264_nvenc (NVIDIA)",
        "hevc_nvenc" => "hevc_nvenc (NVIDIA HEVC)",
        _ => c
    };

    private static string AudioLabel(string c) => c switch
    {
        "aac" => "AAC (aanbevolen)",
        "libmp3lame" => "MP3",
        "libopus" => "Opus",
        "libvorbis" => "Vorbis",
        _ => c
    };

    private void Preset_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_building) return;
        string p = (string)(TagOf(PresetCombo) ?? "fhd60");
        if (p == "eigen") return;
        (string fmt, string res, string fps, string q) = p switch
        {
            "hd720" => ("mp4", "1280x720", "60", "snel"),
            "snelp" => ("mp4", "1920x1080", "30", "snel"),
            "4k" => ("mp4", "3840x2160", "30", "hoog"),
            "gif" => ("gif", "source", "25", "snel"),
            _ => ("mp4", "1920x1080", "60", "midden")
        };
        _building = true;
        try
        {
            SelectByTag(OutFormatCombo, fmt);
            SelectByTag(OutResCombo, res);
            SelectByTag(OutFpsCombo, fps);
            SelectByTag(OutQualityCombo, q);
        }
        finally { _building = false; }
        RebuildCodecCombos();
        UpdateProjectInfo();
    }

    private void Format_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_building || OutVideoCodecCombo == null) return;
        if (PresetCombo != null)
        {
            _building = true;
            try { SelectByTag(PresetCombo, "eigen"); }
            finally { _building = false; }
        }
        RebuildCodecCombos();
        UpdateProjectInfo();
    }

    private void ExportField_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_building || PresetCombo == null) return;
        _building = true;
        try { SelectByTag(PresetCombo, "eigen"); }
        finally { _building = false; }
        UpdateProjectInfo();
    }

    private void UpdateProjectInfo()
    {
        if (ProjectInfo == null) return;
        string res = (string)(TagOf(OutResCombo) ?? "1920x1080");
        string fpsTag = (string)(TagOf(OutFpsCombo) ?? "60");
        string fps = fpsTag == "0" ? "bron" : fpsTag;
        string fmt = (string)(TagOf(OutFormatCombo) ?? "mp4");
        ProjectInfo.Text = $"Project: REPLAYX_Project · FPS: {fps} · Resolutie: {res} · {F(_proj.TotalDuration)}s · {fmt.ToUpperInvariant()}";
    }

    private void UpdateStats()
    {
        if (SaveStateText == null) return;
        int total = _proj.Segments.Count + _proj.Texts.Count + _proj.Overlays.Count + _proj.Audios.Count;
        SaveStateText.Text = $"{_proj.Segments.Count} video · {_proj.Texts.Count} tekst · {_proj.Overlays.Count} beeld · {_proj.Audios.Count} audio"
                             + (total == 0 ? "" : $" · {F(_proj.TotalDuration)}s");
    }

    // -------------------------------------------------------------- refresh

    private void RefreshAll()
    {
        BuildMediaHost();
        RenderTimeline();
        RenderInspector();
        UpdateOverlayVisuals();
        UpdateStats();
        UpdateProjectInfo();
        if (TagOf(OutVideoCodecCombo) == null) RebuildCodecCombos();
        SchedulePreview();
    }

    // --------------------------------------------------------------- import

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Multiselect = true,
            Filter = "Alle media|*.mp4;*.mkv;*.mov;*.webm;*.avi;*.ts;*.m4v;*.wmv;*.gif;*.mpg;*.mpeg;" +
                     "*.png;*.jpg;*.jpeg;*.bmp;*.webp;*.mp3;*.wav;*.m4a;*.flac;*.aac;*.ogg;*.wma|" +
                     "Video's|*.mp4;*.mkv;*.mov;*.webm;*.avi;*.ts;*.m4v;*.wmv;*.gif;*.mpg;*.mpeg|" +
                     "Afbeeldingen|*.png;*.jpg;*.jpeg;*.bmp;*.webp|" +
                     "Audio|*.mp3;*.wav;*.m4a;*.flac;*.aac;*.ogg;*.wma|Alle bestanden (*.*)|*.*"
        };
        if (dlg.ShowDialog() != true) return;
        AddPaths(dlg.FileNames);
    }

    private void ImportClips_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var paths = Database.Instance.GetClips()
                .Select(c => c.FilePath)
                .Where(File.Exists)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (paths.Count == 0)
            {
                MediaStatus.Text = "Nog geen clips om toe te voegen.";
                return;
            }
            AddPaths(paths);
        }
        catch (Exception ex) { MediaStatus.Text = "Fout: " + ex.Message; }
    }

    private async void AddPaths(IEnumerable<string> paths)
    {
        var list = paths.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (list.Count == 0) return;
        MediaStatus.Text = "Importeren, even geduld...";
        try
        {
            var probed = await Task.Run(() =>
                list.Select(p =>
                {
                    try { return EditorExporter.Probe(p); }
                    catch { return null; }
                })
                .Where(m => m != null)
                .ToList());

            int added = 0;
            foreach (var m in probed)
            {
                if (_proj.Media.Any(x => string.Equals(x.Path, m.Path, StringComparison.OrdinalIgnoreCase))) continue;
                _proj.Media.Add(m);
                added++;
            }

            if (added == 0)
            {
                MediaStatus.Text = "Geen nieuwe bestanden gevonden.";
            }
            else
            {
                MediaStatus.Text = $"{_proj.Media.Count} bestand(en) in de bibliotheek";
                var firstVid = probed.FirstOrDefault(m => m.Kind == "video");
                if (_proj.Segments.Count == 0 && firstVid != null) AddSegmentFrom(firstVid);
                _ = BuildThumbsAsync();
            }
            RefreshAll();
        }
        catch (Exception ex) { MediaStatus.Text = "Fout: " + ex.Message; }
    }

    private async Task BuildThumbsAsync()
    {
        var todo = _proj.Media
            .Where(m => !m.IsImage && !m.IsAudio && m.ThumbPath.Length == 0 && !_thumbTried.Contains(m.Path))
            .ToList();
        if (todo.Count == 0) return;
        foreach (var m in todo) _thumbTried.Add(m.Path);
        await Task.Run(() =>
        {
            foreach (var m in todo)
                m.ThumbPath = EditorPreview.MakeThumbnail(m.Path, m.Duration);
        });
        try { Dispatcher.Invoke(BuildMediaHost); } catch { }
    }

    private void RemoveMedia_Click(object sender, RoutedEventArgs e)
    {
        var m = _selMedia;
        if (m == null) { MediaStatus.Text = "Selecteer eerst een bestand (klik)."; return; }
        _proj.Media.Remove(m);
        _proj.Segments.RemoveAll(s => string.Equals(s.MediaPath, m.Path, StringComparison.OrdinalIgnoreCase));
        _proj.Overlays.RemoveAll(o => string.Equals(o.Path, m.Path, StringComparison.OrdinalIgnoreCase));
        _proj.Audios.RemoveAll(a => string.Equals(a.Path, m.Path, StringComparison.OrdinalIgnoreCase));
        _selMedia = null;
        if (_selSeg >= _proj.Segments.Count) _selSeg = _proj.Segments.Count - 1;
        RefreshAll();
    }

    // ----------------------------------------------------------- mediapaneel

    private void BuildMediaTabButtons()
    {
        MediaTabHost.Children.Clear();
        foreach (var (key, label) in MediaTabs)
        {
            var b = new ToggleButton
            {
                Content = label,
                Style = ST("Chip"),
                Tag = key,
                IsChecked = key == _mediaTab,
                HorizontalContentAlignment = HorizontalAlignment.Center
            };
            b.Click += MediaTab_Click;
            MediaTabHost.Children.Add(b);
        }
    }

    private void MediaTab_Click(object sender, RoutedEventArgs e)
    {
        if (_building) return;
        if (sender is not ToggleButton b) return;
        b.IsChecked = true;
        _mediaTab = (string)b.Tag;
        foreach (var c in MediaTabHost.Children)
            if (c is ToggleButton tb && !ReferenceEquals(tb, b)) tb.IsChecked = false;
        BuildMediaHost();
    }

    private void BuildMediaHost()
    {
        if (MediaHost == null) return;
        MediaHost.Children.Clear();

        switch (_mediaTab)
        {
            case "media":
                foreach (var m in _proj.Media.Where(x => !x.IsAudio))
                    MediaHost.Children.Add(MediaCard(m));
                if (_proj.Media.Count(x => !x.IsAudio) == 0)
                    MediaHost.Children.Add(Hint("Nog geen media. Klik op Importeren."));
                break;

            case "audio":
                var auds = _proj.Media.Where(x => x.IsAudio).ToList();
                foreach (var m in auds) MediaHost.Children.Add(MediaCard(m));
                if (auds.Count == 0)
                    MediaHost.Children.Add(Hint("Importeer een mp3/wav als muziek. Dubbelklik om op de tijdlijn te zetten."));
                break;

            case "text":
                MediaHost.Children.Add(Hint("Klik op een stijl om tekst toe te voegen. Sleep de tekst daarna in het beeld of op de tijdlijn."));
                foreach (var p in TextPresets.All)
                {
                    var card = new Border
                    {
                        Background = Br("B.Panel2"),
                        BorderBrush = Br("B.Line"),
                        BorderThickness = new Thickness(1),
                        CornerRadius = new CornerRadius(8),
                        Padding = new Thickness(10, 8, 10, 8),
                        Margin = new Thickness(0, 0, 0, 6),
                        Cursor = Cursors.Hand
                    };
                    var sp = new StackPanel();
                    sp.Children.Add(new TextBlock { Text = p.Name, Style = ST("Muted"), FontSize = 11 });
                    sp.Children.Add(new TextBlock
                    {
                        Text = p.Text,
                        Foreground = BrushFrom(p.Color),
                        FontWeight = p.Bold ? FontWeights.Bold : FontWeights.Normal,
                        FontSize = 17,
                        TextTrimming = TextTrimming.CharacterEllipsis
                    });
                    card.Child = sp;
                    card.MouseLeftButtonUp += (_, _) => AddTextPreset(p);
                    MediaHost.Children.Add(card);
                }
                break;

            case "stickers":
                var grid = new UniformGrid { Columns = 4 };
                foreach (var s in TextPresets.Stickers)
                {
                    var b = new Button
                    {
                        Content = s,
                        FontSize = 26,
                        Padding = new Thickness(4),
                        Margin = new Thickness(0, 0, 6, 6),
                        Style = ST("Btn")
                    };
                    b.Click += (_, _) => AddSticker(s);
                    grid.Children.Add(b);
                }
                MediaHost.Children.Add(grid);
                MediaHost.Children.Add(Hint("Klik een sticker om hem als tekst toe te voegen."));
                break;

            case "effects":
                MediaHost.Children.Add(Hint("Klik een effect toe op het geselecteerde segment."));
                foreach (var (key, name) in Effects.All)
                {
                    var b = new ToggleButton
                    {
                        Content = name,
                        Style = ST("Chip"),
                        IsChecked = SelSeg != null && SelSeg.Effect == key,
                        Margin = new Thickness(0, 0, 6, 6),
                        HorizontalAlignment = HorizontalAlignment.Left
                    };
                    string k = key;
                    b.Click += (_, _) => ApplyEffect(k);
                    MediaHost.Children.Add(b);
                }
                break;

            case "filters":
                MediaHost.Children.Add(Hint("Kleurfilter op het geselecteerde segment."));
                foreach (var p in ColorPresets.All)
                {
                    var b = new Button
                    {
                        Content = p.Name,
                        Style = ST("Btn"),
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        Margin = new Thickness(0, 0, 0, 6)
                    };
                    b.Click += (_, _) => ApplyColorPreset(p);
                    MediaHost.Children.Add(b);
                }
                break;

            case "trans":
                MediaHost.Children.Add(Hint("Overgang tussen de segmenten."));
                foreach (var (label, join) in new[]
                         {
                             ("Geen (plakken)", EditorJoin.Concat),
                             ("Fade (0,5s)", EditorJoin.Fade),
                             ("Slide (0,5s)", EditorJoin.Slide)
                         })
                {
                    var b = new ToggleButton
                    {
                        Content = label,
                        Style = ST("Chip"),
                        IsChecked = _proj.Join == join,
                        Margin = new Thickness(0, 0, 6, 6),
                        HorizontalAlignment = HorizontalAlignment.Left
                    };
                    b.Click += (_, _) =>
                    {
                        _proj.Join = join;
                        BuildMediaHost();
                    };
                    MediaHost.Children.Add(b);
                }
                break;
        }
    }

    private Border MediaCard(EditMedia m)
    {
        bool sel = ReferenceEquals(_selMedia, m);
        var card = new Border
        {
            Background = Br(sel ? "B.Accent" : "B.Panel2"),
            BorderBrush = Br(sel ? "B.Accent2" : "B.Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8),
            Margin = new Thickness(0, 0, 0, 6),
            Cursor = Cursors.Hand
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal };

        var thumbBox = new Border
        {
            Width = 84,
            Height = 47,
            Background = Brushes.Black,
            CornerRadius = new CornerRadius(5),
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Center
        };
        string thumb = m.IsImage ? m.Path : m.ThumbPath;
        if (!m.IsAudio && thumb.Length > 0 && File.Exists(thumb))
        {
            thumbBox.Child = new Image { Source = LoadImg(thumb), Stretch = Stretch.Uniform };
        }
        else
        {
            thumbBox.Child = new TextBlock
            {
                Text = m.IsAudio ? "\u266B" : "\u25B6",
                Foreground = Br("B.Muted"),
                FontSize = 22,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }
        row.Children.Add(thumbBox);

        var info = new StackPanel
        {
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Width = 150
        };
        string name = m.Name;
        if (name.Length > 26) name = name[..23] + "...";
        info.Children.Add(new TextBlock
        {
            Text = name,
            Foreground = Brushes.White,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        info.Children.Add(new TextBlock
        {
            Text = m.Info,
            Style = ST("Muted"),
            FontSize = 11,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        row.Children.Add(info);
        card.Child = row;

        card.MouseLeftButtonUp += (_, e) =>
        {
            if (e.ClickCount >= 2) { AddFromMedia(m); e.Handled = true; return; }
            _selMedia = m;
            BuildMediaHost();
        };
        return card;
    }

    private TextBlock Hint(string text) => new TextBlock
    {
        Text = text,
        Style = ST("Muted"),
        Margin = new Thickness(0, 4, 0, 10)
    };

    // -------------------------------------------------------------- toevoegen

    private void AddFromMediaBtn_Click(object sender, RoutedEventArgs e)
    {
        var m = _selMedia ?? _proj.Media.FirstOrDefault(x => x.Kind == "video") ?? _proj.Media.FirstOrDefault();
        if (m == null) { MediaStatus.Text = "Importeer eerst media."; return; }
        AddFromMedia(m);
    }

    private void AddFromMedia(EditMedia m)
    {
        if (m.IsImage)
        {
            var o = new ImageOverlay
            {
                Path = m.Path,
                Start = Math.Min(_playT, Math.Max(0, _proj.TotalDuration - 0.5)),
                Duration = 5
            };
            _proj.Overlays.Add(o);
            SelectImg(o);
        }
        else if (m.IsAudio)
        {
            var a = new AudioOverlay
            {
                Path = m.Path,
                Start = Math.Min(_playT, Math.Max(0, _proj.TotalDuration - 0.5)),
                Duration = m.Duration
            };
            _proj.Audios.Add(a);
            SelectAud(a);
        }
        else
        {
            AddSegmentFrom(m);
            SelectSeg(_proj.Segments.Count - 1, seek: false);
        }
        RenderTimeline();
        UpdateStats();
        SchedulePreview();
        MediaStatus.Text = $"{m.Name} toegevoegd aan de tijdlijn.";
    }

    private void AddSegmentFrom(EditMedia m)
    {
        _proj.Segments.Add(new EditSegment
        {
            MediaPath = m.Path,
            In = 0,
            Out = Math.Min(m.Duration, 10)
        });
    }

    private void AddSegBtn_Click(object sender, RoutedEventArgs e)
    {
        var m = _selMedia ?? _proj.Media.FirstOrDefault(x => x.Kind == "video") ?? _proj.Media.FirstOrDefault();
        if (m == null) { TimelineHint.Text = "Importeer eerst een video."; return; }
        AddSegmentFrom(m);
        SelectSeg(_proj.Segments.Count - 1, seek: false);
        RenderTimeline();
        UpdateStats();
        SchedulePreview();
    }

    private void AddTextBtn_Click(object sender, RoutedEventArgs e) => AddTextPreset(TextPresets.All[0]);

    private void AddTextPreset((string Name, string Text, int Size, string Color, bool Bold, bool Outline, bool Box, double Y) p)
    {
        var te = new TextElement
        {
            Text = p.Text,
            FontSize = p.Size,
            Color = p.Color,
            Bold = p.Bold,
            Outline = p.Outline,
            Box = p.Box,
            X = 0.5,
            Y = p.Y,
            Start = Math.Min(_playT, Math.Max(0, _proj.TotalDuration - 0.5)),
            Duration = 4
        };
        _proj.Texts.Add(te);
        SelectText(te);
        RenderTimeline();
        UpdateStats();
        SchedulePreview();
    }

    private void AddSticker(string emoji)
    {
        var te = new TextElement
        {
            Text = emoji,
            FontSize = 160,
            Bold = false,
            Outline = false,
            X = 0.5,
            Y = 0.5,
            Start = Math.Min(_playT, Math.Max(0, _proj.TotalDuration - 0.5)),
            Duration = 3
        };
        _proj.Texts.Add(te);
        SelectText(te);
        RenderTimeline();
        UpdateStats();
        SchedulePreview();
    }

    private void ApplyEffect(string key)
    {
        var s = SelSeg;
        if (s == null) { TimelineHint.Text = "Selecteer eerst een segment op de tijdlijn."; return; }
        s.Effect = key;
        SchedulePreview();
        RenderInspector();
        BuildMediaHost();
    }

    private void ApplyColorPreset((string Name, double Brightness, double Contrast, double Saturation, double Temperature, double Tint, double Highlights, double Shadows) p)
    {
        var s = SelSeg;
        if (s == null) { TimelineHint.Text = "Selecteer eerst een segment op de tijdlijn."; return; }
        s.Brightness = p.Brightness;
        s.Contrast = p.Contrast;
        s.Saturation = p.Saturation;
        s.Temperature = p.Temperature;
        s.Tint = p.Tint;
        s.Highlights = p.Highlights;
        s.Shadows = p.Shadows;
        SchedulePreview();
        RenderInspector();
    }

    // -------------------------------------------------------------- tijdlijn

    private static double TrackY(int track) => RulerH + track * TrackH;

    private static readonly Dictionary<string, Brush> BandCache = new();

    private static Brush BrBand(string hex)
    {
        if (!BandCache.TryGetValue(hex, out var b))
        {
            try
            {
                b = new BrushConverter().ConvertFromString(hex) as Brush;
                if (b != null && b.CanFreeze) b.Freeze();
            }
            catch { b = null; }
            BandCache[hex] = b ?? Brushes.Transparent;
        }
        return BandCache[hex];
    }

    private void BuildTrackHeaders()
    {
        if (TrackHeaders == null) return;
        TrackHeaders.Children.Clear();
        TrackHeaders.Children.Add(new Border
        {
            Height = RulerH,
            Child = new TextBlock
            {
                Text = "TIJDLIJN",
                Style = ST("Muted"),
                FontSize = 10,
                Margin = new Thickness(8, 6, 0, 0)
            }
        });
        var rows = new (string Icon, string Name, int Count)[]
        {
            ("\u25B6", "Video", _proj.Segments.Count),
            ("\u25A3", "Beeld", _proj.Overlays.Count),
            ("T", "Tekst", _proj.Texts.Count),
            ("\u266B", "Audio", _proj.Audios.Count)
        };
        foreach (var (icon, name, count) in rows)
        {
            var sp = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            sp.Children.Add(new TextBlock
            {
                Text = icon,
                Foreground = Br("B.Accent2"),
                FontSize = 11,
                Margin = new Thickness(0, 0, 7, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            sp.Children.Add(new TextBlock
            {
                Text = name,
                Style = ST("Text"),
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center
            });
            if (count > 0)
                sp.Children.Add(new TextBlock
                {
                    Text = count.ToString(),
                    Style = ST("Muted"),
                    FontSize = 11,
                    Margin = new Thickness(7, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center
                });
            TrackHeaders.Children.Add(new Border
            {
                Height = TrackH,
                BorderBrush = Br("B.Line"),
                BorderThickness = new Thickness(0, 0, 0, 1),
                Child = sp,
                VerticalAlignment = VerticalAlignment.Top
            });
        }
    }

    private void RenderTimeline()
    {
        if (TimelineCanvas == null) return;
        BuildTrackHeaders();
        TimelineCanvas.Children.Clear();
        _blocks.Clear();
        _playheadLine = null;

        double total = _proj.TotalDuration;
        double width = Math.Max((total + 6) * _pps, 240);
        TimelineCanvas.Width = width;
        TimelineCanvas.Height = RulerH + 4 * TrackH;

        string[] bandFills = { "#14161F", "#111320", "#14161F", "#111320" };
        for (int t = 0; t < 4; t++)
        {
            var band = new System.Windows.Shapes.Rectangle
            {
                Width = width,
                Height = TrackH - 2,
                Fill = BrBand(bandFills[t])
            };
            TimelineCanvas.Children.Add(band);
            Canvas.SetTop(band, TrackY(t) + 1);
        }
        var ruler = new System.Windows.Shapes.Rectangle
        {
            Width = width,
            Height = RulerH,
            Fill = BrBand("#0E1017")
        };
        TimelineCanvas.Children.Add(ruler);

        double step = _pps >= 60 ? 1 : _pps >= 30 ? 2 : _pps >= 12 ? 5 : _pps >= 5 ? 10 : 30;
        for (double t = 0; t <= total + 6.0001; t += step)
        {
            double x = t * _pps;
            if (x > width) break;
            var tick = new System.Windows.Shapes.Rectangle
            {
                Width = 1,
                Height = RulerH - 6,
                Fill = Br("B.Line")
            };
            TimelineCanvas.Children.Add(tick);
            Canvas.SetLeft(tick, x);
            Canvas.SetTop(tick, 4);
            var lbl = new TextBlock
            {
                Text = TimeSpan.FromSeconds(t).ToString(@"hh\:mm\:ss"),
                Style = ST("Muted"),
                FontSize = 10,
                Margin = new Thickness(4, 6, 0, 0)
            };
            TimelineCanvas.Children.Add(lbl);
            Canvas.SetLeft(lbl, x);
        }

        var starts = _proj.SegmentStarts();
        for (int i = 0; i < _proj.Segments.Count; i++)
        {
            var s = _proj.Segments[i];
            double x = starts[i] * _pps;
            double w = Math.Max(8, s.OutputDuration * _pps);
            string name = Path.GetFileName(s.MediaPath);
            if (name.Length > 30) name = name[..27] + "...";
            bool sel = i == _selSeg;
            MakeBlock(s, TrackVideo, x, w, $"{i + 1}. {name}",
                $"{F(s.In)}\u2192{F(s.Out)}s · {F(s.Speed)}x · {F(s.OutputDuration)}s",
                sel ? "#4B3AA6" : "#2E3550");
        }

        foreach (var o in _proj.Overlays)
        {
            if (o.Start > total + 0.05) continue;
            double x = o.Start * _pps;
            double w = Math.Max(8, Math.Min(o.Duration, Math.Max(0.5, total - o.Start + 1)) * _pps);
            string name = Path.GetFileName(o.Path);
            if (name.Length > 26) name = name[..23] + "...";
            MakeBlock(o, TrackOverlay, x, w, "\u25A3 " + name, $"{F(o.Start)}s + {F(o.Duration)}s",
                ReferenceEquals(_selImg, o) ? "#0E6B5E" : "#14524A");
        }

        foreach (var t in _proj.Texts)
        {
            if (t.Start > total + 0.05) continue;
            double x = t.Start * _pps;
            double w = Math.Max(8, Math.Min(t.Duration, Math.Max(0.5, total - t.Start + 1)) * _pps);
            string txt = t.Text;
            if (txt.Length > 26) txt = txt[..23] + "...";
            MakeBlock(t, TrackText, x, w, "T " + txt, $"{F(t.Start)}s + {F(t.Duration)}s",
                ReferenceEquals(_selText, t) ? "#5F4BC0" : "#3B2E7A");
        }

        foreach (var a in _proj.Audios)
        {
            if (a.Start > total + 0.05) continue;
            double x = a.Start * _pps;
            double w = Math.Max(8, Math.Min(a.Duration, Math.Max(0.5, total - a.Start + 1)) * _pps);
            string name = Path.GetFileName(a.Path);
            if (name.Length > 26) name = name[..23] + "...";
            MakeBlock(a, TrackAudio, x, w, "\u266B " + name, $"{F(a.Start)}s · vol {F(a.Volume)}",
                ReferenceEquals(_selAud, a) ? "#2A6BA8" : "#1E4A6E");
        }

        var ph = new System.Windows.Shapes.Rectangle
        {
            Width = 2,
            Height = RulerH + 4 * TrackH,
            Fill = Br("B.Danger")
        };
        TimelineCanvas.Children.Add(ph);
        Canvas.SetTop(ph, 0);
        Canvas.SetLeft(ph, Math.Max(0, _playT * _pps));
        _playheadLine = ph;

        _seeking = true;
        try
        {
            SeekSlider.Maximum = Math.Max(1, total);
            SeekSlider.Value = Math.Clamp(_playT, 0, SeekSlider.Maximum);
        }
        finally { _seeking = false; }

        ApplySelectionVisuals();
        UpdateStats();
        UpdateProjectInfo();
    }

    private Border MakeBlock(object obj, int track, double x, double w, string label, string sub, string fill)
    {
        var b = new Border
        {
            Width = Math.Max(w, 6),
            Height = TrackH - 10,
            CornerRadius = new CornerRadius(6),
            Background = BrBand(fill),
            BorderThickness = new Thickness(1),
            BorderBrush = Br("B.Line"),
            Cursor = Cursors.Hand,
            Tag = obj,
            ToolTip = "Klik om te selecteren · sleep om te verplaatsen · sleep de randen om te knippen"
        };
        Canvas.SetLeft(b, Math.Max(0, x));
        Canvas.SetTop(b, TrackY(track) + 5);

        var sp = new StackPanel { Margin = new Thickness(7, 1, 7, 1) };
        sp.Children.Add(new TextBlock
        {
            Text = label,
            Foreground = Brushes.White,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        sp.Children.Add(new TextBlock
        {
            Text = sub,
            Foreground = Br("B.Muted"),
            FontSize = 10,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        b.Child = sp;

        b.MouseLeftButtonDown += Block_Down;
        b.MouseMove += Block_Move;
        b.MouseUp += Block_Up;

        TimelineCanvas.Children.Add(b);
        _blocks.Add((obj, b));
        return b;
    }

    private void TimelineCanvas_Down(object sender, MouseButtonEventArgs e)
    {
        if (_dragObj != null) return;
        var pos = e.GetPosition(TimelineCanvas);
        double total = Math.Max(0.01, _proj.TotalDuration);
        SetPlayTime(Math.Clamp(pos.X / _pps, 0, total));
        e.Handled = true;
    }

    private void SetPlayTime(double t)
    {
        _playT = Math.Clamp(t, 0, Math.Max(0, _proj.TotalDuration));
        if (_playheadLine != null) Canvas.SetLeft(_playheadLine, Math.Max(0, _playT * _pps));
        _seeking = true;
        try { SeekSlider.Value = Math.Clamp(_playT, 0, SeekSlider.Maximum); }
        finally { _seeking = false; }
        UpdateTimecode();
        SchedulePreview();
    }

    // ------------------------------------------------- slepen/knippen blokken

    private void Block_Down(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border b || b.Tag == null) return;
        object obj = b.Tag;

        if (obj is EditSegment seg) SelectSeg(_proj.Segments.IndexOf(seg));
        else if (obj is TextElement te) SelectText(te);
        else if (obj is ImageOverlay io) SelectImg(io);
        else if (obj is AudioOverlay ao) SelectAud(ao);

        var pos = e.GetPosition(b);
        _dragMode = pos.X < 8 ? "trimL" : pos.X > b.Width - 8 ? "trimR" : "move";

        _dragObj = obj;
        _dragBlock = b;
        _dragX0 = e.GetPosition(TimelineCanvas).X;
        _dragOrigLeft = Canvas.GetLeft(b);
        _dragOrigWidth = b.Width;
        _dragDx = 0;

        if (obj is EditSegment s)
        {
            _dragSegIdx = _proj.Segments.IndexOf(s);
            var starts = _proj.SegmentStarts();
            _dragOrigStart = _dragSegIdx >= 0 && _dragSegIdx < starts.Count ? starts[_dragSegIdx] : 0;
            _dragOrigIn = s.In;
            _dragOrigOut = s.Out;
            _dragOrigSpeed = s.Speed;
            _dragTarget = _dragSegIdx;
        }
        else if (obj is TextElement t2)
        {
            _dragOrigStart = t2.Start; _dragOrigDur = t2.Duration;
            _dragNewStart = t2.Start; _dragNewDur = t2.Duration;
        }
        else if (obj is ImageOverlay i2)
        {
            _dragOrigStart = i2.Start; _dragOrigDur = i2.Duration;
            _dragNewStart = i2.Start; _dragNewDur = i2.Duration;
        }
        else if (obj is AudioOverlay a2)
        {
            _dragOrigStart = a2.Start; _dragOrigDur = a2.Duration;
            _dragNewStart = a2.Start; _dragNewDur = a2.Duration;
        }

        b.CaptureMouse();
        e.Handled = true;
    }

    private void Block_Move(object sender, MouseEventArgs e)
    {
        if (_dragObj == null || _dragBlock == null) return;
        if (e.LeftButton != MouseButtonState.Pressed) return;
        var pos = e.GetPosition(TimelineCanvas);
        double dxPx = pos.X - _dragX0;
        double dx = dxPx / _pps;
        _dragDx = dx;

        switch (_dragObj)
        {
            case EditSegment s when _dragMode == "move":
                Canvas.SetLeft(_dragBlock, Math.Max(0, _dragOrigLeft + dxPx));
                _dragTarget = ComputeSegTarget(s, _dragOrigStart + dx);
                break;

            case EditSegment when _dragMode == "trimL":
            {
                double nl = _dragOrigLeft + dxPx;
                double nw = _dragOrigWidth - dxPx;
                if (nw < 10) { nw = 10; nl = _dragOrigLeft + _dragOrigWidth - 10; }
                Canvas.SetLeft(_dragBlock, Math.Max(0, nl));
                _dragBlock.Width = nw;
                break;
            }

            case EditSegment when _dragMode == "trimR":
                _dragBlock.Width = Math.Max(10, _dragOrigWidth + dxPx);
                break;

            case TextElement:
            case ImageOverlay:
            case AudioOverlay:
            {
                double newStart = _dragOrigStart;
                double newDur = _dragOrigDur;
                if (_dragMode == "move")
                    newStart = Math.Max(0, _dragOrigStart + dx);
                else if (_dragMode == "trimL")
                {
                    newStart = Math.Max(0, _dragOrigStart + dx);
                    newDur = Math.Max(0.2, _dragOrigDur - dx);
                }
                else
                    newDur = Math.Max(0.2, _dragOrigDur + dx);

                if (_dragMode != "trimR")
                    newStart = SnapTime(newStart, newDur, null, _dragObj);

                _dragNewStart = newStart;
                _dragNewDur = newDur;
                Canvas.SetLeft(_dragBlock, newStart * _pps);
                _dragBlock.Width = Math.Max(8, newDur * _pps);
                break;
            }
        }
    }

    private void Block_Up(object sender, MouseButtonEventArgs e)
    {
        if (_dragBlock != null && _dragBlock.IsMouseCaptured)
            _dragBlock.ReleaseMouseCapture();
        if (_dragObj == null) { _dragBlock = null; return; }

        double dx = _dragDx;
        switch (_dragObj)
        {
            case EditSegment s:
                if (_dragMode == "move" && _dragSegIdx >= 0 && _dragTarget >= 0 && _dragTarget != _dragSegIdx)
                {
                    _proj.Segments.RemoveAt(_dragSegIdx);
                    _proj.Segments.Insert(Math.Min(_dragTarget, _proj.Segments.Count), s);
                    _selSeg = _proj.Segments.IndexOf(s);
                }
                else if (_dragMode == "trimL")
                {
                    double speed = Math.Clamp(s.Speed, 0.25, 4);
                    s.In = Math.Clamp(_dragOrigIn + dx * speed, 0, Math.Max(0, _dragOrigOut - 0.05));
                }
                else if (_dragMode == "trimR")
                {
                    double speed = Math.Clamp(s.Speed, 0.25, 4);
                    double maxT = MediaDur(s.MediaPath, _dragOrigOut + 3600);
                    s.Out = Math.Clamp(_dragOrigOut + dx * speed, s.In + 0.05, Math.Max(s.In + 0.05, maxT));
                }
                break;

            case TextElement t:
                if (_dragMode == "move") t.Start = _dragNewStart;
                else if (_dragMode == "trimL") { t.Start = _dragNewStart; t.Duration = _dragNewDur; }
                else t.Duration = _dragNewDur;
                break;

            case ImageOverlay o:
                if (_dragMode == "move") o.Start = _dragNewStart;
                else if (_dragMode == "trimL") { o.Start = _dragNewStart; o.Duration = _dragNewDur; }
                else o.Duration = _dragNewDur;
                break;

            case AudioOverlay a:
                if (_dragMode == "move") a.Start = _dragNewStart;
                else if (_dragMode == "trimL") { a.Start = _dragNewStart; a.Duration = _dragNewDur; }
                else a.Duration = _dragNewDur;
                break;
        }

        _dragObj = null;
        _dragBlock = null;
        _dragMode = "";
        RenderTimeline();
        RenderInspector();
        UpdateOverlayVisuals();
        SchedulePreview();
    }

    private double MediaDur(string path, double fallback)
    {
        var m = _proj.Media.FirstOrDefault(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase));
        return m != null && m.Duration > 0.1 ? m.Duration : fallback;
    }

    private int ComputeSegTarget(EditSegment moving, double newStart)
    {
        int n = _proj.Segments.Count;
        double center = newStart + moving.OutputDuration / 2;
        int target = 0;
        double acc = 0;
        for (int i = 0; i < n; i++)
        {
            var s = _proj.Segments[i];
            if (ReferenceEquals(s, moving)) continue;
            if (center < acc + s.OutputDuration / 2) break;
            acc += s.OutputDuration;
            target++;
        }
        return target;
    }

    private double SnapTime(double t, double len, EditSegment ignoreSeg, object ignoreEl)
    {
        if (!_snap) return Math.Max(0, t);
        double tol = 9.0 / _pps;
        double best = Math.Max(0, t);
        double bestD = tol;

        void Test(double c)
        {
            double d1 = Math.Abs(t - c);
            if (d1 < bestD) { bestD = d1; best = c; }
            double d2 = Math.Abs(t + len - c);
            if (d2 < bestD) { bestD = d2; best = c - len; }
        }

        Test(0);
        Test(_playT);
        double acc = 0;
        for (int i = 0; i < _proj.Segments.Count; i++)
        {
            var s = _proj.Segments[i];
            if (!ReferenceEquals(s, ignoreSeg))
            {
                Test(acc);
                Test(acc + s.OutputDuration);
            }
            acc += s.OutputDuration;
        }
        foreach (var x in _proj.Texts) if (!ReferenceEquals(x, ignoreEl)) Test(x.Start);
        foreach (var x in _proj.Overlays) if (!ReferenceEquals(x, ignoreEl)) Test(x.Start);
        foreach (var x in _proj.Audios) if (!ReferenceEquals(x, ignoreEl)) Test(x.Start);
        return Math.Max(0, best);
    }

    private void SplitBtn_Click(object sender, RoutedEventArgs e)
    {
        var s = SelSeg;
        if (s == null) { TimelineHint.Text = "Selecteer eerst een segment om te splitsen."; return; }
        if (s.Out - s.In < 0.6) { TimelineHint.Text = "Segment te kort om te splitsen (min. 0,6s)."; return; }
        double mid = (s.In + s.Out) / 2;
        var copy = s.Clone();
        copy.In = mid;
        s.Out = mid;
        _proj.Segments.Insert(_selSeg + 1, copy);
        _selSeg = _selSeg + 1;
        TimelineHint.Text = "Segment gesplitst in twee delen.";
        RenderTimeline();
        RenderInspector();
        SchedulePreview();
    }

    private void DupBtn_Click(object sender, RoutedEventArgs e)
    {
        var s = SelSeg;
        if (s == null) { TimelineHint.Text = "Selecteer eerst een segment om te dupliceren."; return; }
        _proj.Segments.Insert(_selSeg + 1, s.Clone());
        _selSeg++;
        RenderTimeline();
        RenderInspector();
        SchedulePreview();
    }

    private void DelBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_selSeg >= 0 && _selSeg < _proj.Segments.Count)
        {
            _proj.Segments.RemoveAt(_selSeg);
            if (_selSeg >= _proj.Segments.Count) _selSeg = _proj.Segments.Count - 1;
        }
        else if (_selText != null) { _proj.Texts.Remove(_selText); _selText = null; }
        else if (_selImg != null) { _proj.Overlays.Remove(_selImg); _selImg = null; }
        else if (_selAud != null) { _proj.Audios.Remove(_selAud); _selAud = null; }
        else { TimelineHint.Text = "Niets geselecteerd om te verwijderen."; return; }
        RenderTimeline();
        RenderInspector();
        UpdateOverlayVisuals();
        SchedulePreview();
    }

    private void ZoomIn_Click(object sender, RoutedEventArgs e)
    {
        _pps = Math.Min(240, _pps * 1.5);
        RenderTimeline();
    }

    private void ZoomOut_Click(object sender, RoutedEventArgs e)
    {
        _pps = Math.Max(4, _pps / 1.5);
        RenderTimeline();
    }

    private void Snapping_Changed(object sender, RoutedEventArgs e)
    {
        if (SnappingBtn != null) _snap = SnappingBtn.IsChecked == true;
    }

    // ---------------------------------------------------------------- preview

    private BitmapImage LoadImg(string path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        if (_imgCache.TryGetValue(path, out var cached)) return cached;
        try
        {
            using var fs = File.OpenRead(path);
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.StreamSource = fs;
            bi.EndInit();
            bi.Freeze();
            _imgCache[path] = bi;
            return bi;
        }
        catch { return null; }
    }

    private void SchedulePreview()
    {
        if (_previewBusy) { _previewAgain = true; return; }
        if (_debounce == null) return;
        _debounce.Stop();
        _debounce.Interval = TimeSpan.FromMilliseconds(_playing ? 150 : 220);
        _debounce.Start();
    }

    private async Task RenderPreviewAsync()
    {
        if (_previewBusy) { _previewAgain = true; return; }
        _previewBusy = true;
        try
        {
            double total = _proj.TotalDuration;
            double t = Math.Clamp(_playT, 0, Math.Max(0, total - 0.01));
            var (seg, idx, elapsed) = _proj.SegmentAt(t);
            string frame = null;
            double src = 0;
            if (seg != null && File.Exists(seg.MediaPath))
            {
                src = _proj.SourceTimeAt(seg, elapsed);
                frame = await EditorPreview.RenderFrameAsync(seg, src, CancellationToken.None);
            }

            if (frame != null)
            {
                LoadPreviewFrame(frame);
                PreviewEmpty.Visibility = Visibility.Collapsed;
                PreviewSegInfo.Text = seg == null ? "" :
                    $"{Path.GetFileName(seg.MediaPath)} · bron {F(src)}s";
            }
            else
            {
                PreviewEmpty.Text = seg == null
                    ? "Importeer media en voeg een segment toe"
                    : "Geen beeld voor dit segment";
                PreviewEmpty.Visibility = Visibility.Visible;
                PreviewSegInfo.Text = "";
            }
            UpdateOverlayVisuals();
            UpdateTimecode();
        }
        catch { }
        finally
        {
            _previewBusy = false;
            if (_previewAgain)
            {
                _previewAgain = false;
                SchedulePreview();
            }
        }
    }

    private void LoadPreviewFrame(string path)
    {
        try
        {
            using var fs = File.OpenRead(path);
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.StreamSource = fs;
            bi.EndInit();
            bi.Freeze();
            PreviewImage.Source = bi;
            _imgW = bi.PixelWidth;
            _imgH = bi.PixelHeight;
            FitPreview();
        }
        catch { }
    }

    private void PreviewHost_SizeChanged(object sender, SizeChangedEventArgs e) => FitPreview();

    private void FitPreview()
    {
        if (PreviewHost == null || PreviewBox == null) return;
        double hw = PreviewHost.ActualWidth, hh = PreviewHost.ActualHeight;
        if (hw < 30 || hh < 30) return;
        int w = Math.Max(16, _imgW), h = Math.Max(9, _imgH);
        double scale = Math.Min(hw / w, hh / h);
        if (scale <= 0) return;
        PreviewBox.Width = Math.Max(64, w * scale);
        PreviewBox.Height = Math.Max(36, h * scale);
        if (PreviewZoomText != null) PreviewZoomText.Text = (int)Math.Round(scale * 100) + "%";
        UpdateOverlayVisuals();
    }

    private void UpdateTimecode()
    {
        if (PreviewTime == null) return;
        double total = _proj.TotalDuration;
        PreviewTime.Text = $"{TimeSpan.FromSeconds(_playT):hh\\:mm\\:ss} / {TimeSpan.FromSeconds(total):hh\\:mm\\:ss}";
    }

    private void Play_Click(object sender, RoutedEventArgs e)
    {
        if (_playing) { Pause(); return; }
        if (_proj.Segments.Count == 0) { TimelineHint.Text = "Importeer eerst een video."; return; }
        double total = _proj.TotalDuration;
        if (total <= 0) return;
        if (_playT >= total - 0.05) SetPlayTime(0);
        _playing = true;
        PlayBtn.Content = "\u23F8";
        _playTimer.Start();
    }

    private void Pause()
    {
        _playing = false;
        _playTimer?.Stop();
        if (PlayBtn != null) PlayBtn.Content = "\u25B6";
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        Pause();
        SetPlayTime(0);
    }

    private void PlayTick()
    {
        double total = _proj.TotalDuration;
        if (total <= 0) { Pause(); return; }
        _playT += 0.1;
        if (_playT >= total)
        {
            _playT = total;
            Pause();
        }
        if (_playheadLine != null) Canvas.SetLeft(_playheadLine, Math.Max(0, _playT * _pps));
        _seeking = true;
        try { SeekSlider.Value = Math.Clamp(_playT, 0, Math.Max(1, total)); }
        finally { _seeking = false; }
        UpdateTimecode();
        SchedulePreview();
    }

    private void Seek_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_seeking) return;
        _playT = Math.Clamp(SeekSlider.Value, 0, Math.Max(0, _proj.TotalDuration));
        if (_playheadLine != null) Canvas.SetLeft(_playheadLine, Math.Max(0, _playT * _pps));
        UpdateTimecode();
        SchedulePreview();
    }

    private void PreviewHost_Deselect(object sender, MouseButtonEventArgs e)
    {
        if (_ovDragObj != null) return;
        DeselectAll();
    }

    // ------------------------------------------------------- beeldoverlays

    private void UpdateOverlayVisuals()
    {
        if (OverlayCanvas == null) return;
        OverlayCanvas.Children.Clear();
        double w = PreviewBox?.ActualWidth ?? 0;
        double h = PreviewBox?.ActualHeight ?? 0;
        if (w < 20 || h < 20) return;
        double t = _playT;
        double scale = h / 1080.0;

        foreach (var te in _proj.Texts)
        {
            if (string.IsNullOrWhiteSpace(te.Text) || t < te.Start || t >= te.End) continue;
            bool sel = ReferenceEquals(te, _selText);
            var tb = new TextBlock
            {
                Text = te.Text,
                FontSize = Math.Max(8, te.FontSize * scale),
                FontWeight = te.Bold ? FontWeights.Bold : FontWeights.Normal,
                Foreground = BrushFrom(te.Color),
                TextAlignment = TextAlignment.Center,
                Effect = te.Outline ? new DropShadowEffect
                {
                    Color = Colors.Black,
                    BlurRadius = 4,
                    ShadowDepth = 0,
                    Opacity = 0.95
                } : null
            };
            var wrap = new Border
            {
                Tag = te,
                Child = tb,
                Padding = new Thickness(6, 2, 6, 2),
                Background = te.Box ? BrBand("#73000000") : Brushes.Transparent,
                BorderBrush = sel ? Br("B.Accent2") : Brushes.Transparent,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Cursor = Cursors.Hand,
                ToolTip = "Sleep om de tekst te verplaatsen"
            };
            wrap.MouseLeftButtonDown += OvChild_Down;
            OverlayCanvas.Children.Add(wrap);
            Center(wrap, te.X, te.Y, w, h);
        }

        foreach (var io in _proj.Overlays)
        {
            if (t < io.Start || t >= io.End) continue;
            var src = LoadImg(io.Path);
            if (src == null) continue;
            bool sel = ReferenceEquals(io, _selImg);
            var img = new Image
            {
                Source = src,
                Stretch = Stretch.Uniform,
                Width = Math.Max(16, io.WidthFrac * w),
                Opacity = Math.Clamp(io.Opacity, 0, 1)
            };
            var wrap = new Border
            {
                Tag = io,
                Child = img,
                BorderBrush = sel ? Br("B.Accent2") : Brushes.Transparent,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(3),
                Cursor = Cursors.Hand,
                ToolTip = "Sleep om de afbeelding te verplaatsen"
            };
            wrap.MouseLeftButtonDown += OvChild_Down;
            OverlayCanvas.Children.Add(wrap);
            Center(wrap, io.X, io.Y, w, h);
        }
    }

    private static void Center(FrameworkElement el, double x, double y, double w, double h)
    {
        el.RenderTransformOrigin = new Point(0.5, 0.5);
        el.RenderTransform = new TranslateTransform(x * w, y * h);
    }

    private void OvChild_Down(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.Tag == null) return;
        object obj = fe.Tag;
        if (obj is TextElement te) SelectText(te);
        else if (obj is ImageOverlay io) SelectImg(io);

        double w = PreviewBox.ActualWidth, h = PreviewBox.ActualHeight;
        if (w < 20 || h < 20) return;
        var pos = e.GetPosition(OverlayCanvas);
        double cx = obj is TextElement tt ? tt.X * w : ((ImageOverlay)obj).X * w;
        double cy = obj is TextElement tt2 ? tt2.Y * h : ((ImageOverlay)obj).Y * h;
        _ovOffX = cx - pos.X;
        _ovOffY = cy - pos.Y;
        _ovDragObj = obj;
        OverlayCanvas.CaptureMouse();
        e.Handled = true;
    }

    private void Overlay_DragMove(object sender, MouseEventArgs e)
    {
        if (_ovDragObj == null || e.LeftButton != MouseButtonState.Pressed) return;
        double w = PreviewBox.ActualWidth, h = PreviewBox.ActualHeight;
        if (w < 20 || h < 20) return;
        var pos = e.GetPosition(OverlayCanvas);
        double x = Math.Clamp((pos.X + _ovOffX) / w, 0.02, 0.98);
        double y = Math.Clamp((pos.Y + _ovOffY) / h, 0.02, 0.98);

        if (_ovDragObj is TextElement te) { te.X = x; te.Y = y; }
        else if (_ovDragObj is ImageOverlay io) { io.X = x; io.Y = y; }
        else return;

        foreach (var child in OverlayCanvas.Children)
            if (child is FrameworkElement fe && ReferenceEquals(fe.Tag, _ovDragObj))
                fe.RenderTransform = new TranslateTransform(x * w, y * h);
    }

    private void Overlay_DragUp(object sender, MouseButtonEventArgs e)
    {
        if (_ovDragObj == null) return;
        _ovDragObj = null;
        if (OverlayCanvas.IsMouseCaptured) OverlayCanvas.ReleaseMouseCapture();
        RenderInspector();
        SchedulePreview();
    }

    private void OverlayCanvas_Down(object sender, MouseButtonEventArgs e)
    {
        if (_ovDragObj != null) return;
        DeselectAll();
        e.Handled = true;
    }

    // -------------------------------------------------------------- inspector

    private void InspectorTab_Click(object sender, RoutedEventArgs e)
    {
        if (_building) return;
        if (sender is not ToggleButton b) return;
        b.IsChecked = true;
        _inspectorTab = (string)b.Tag;
        if (b.Parent is UniformGrid ug)
            foreach (var c in ug.Children)
                if (c is ToggleButton tb && !ReferenceEquals(tb, b)) tb.IsChecked = false;
        RenderInspector();
    }

    private void RenderInspector()
    {
        if (InspectorHost == null) return;
        InspectorHost.Children.Clear();

        if (_inspectorTab == "effects") { BuildEffectsTab(); return; }
        if (_inspectorTab == "anim") { BuildAnimTab(); return; }
        if (_inspectorTab == "mask") { BuildMaskTab(); return; }

        if (SelSeg != null) BuildSegmentInspector(SelSeg);
        else if (_selText != null) BuildTextInspector(_selText);
        else if (_selImg != null) BuildImageInspector(_selImg);
        else if (_selAud != null) BuildAudioInspector(_selAud);
        else InspectorHost.Children.Add(Hint("Selecteer iets op de tijdlijn of in het beeld om het aan te passen."));
    }

    private StackPanel Section(string title, params UIElement[] children)
    {
        var sp = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        sp.Children.Add(new TextBlock { Text = title, Style = ST("H2") });
        foreach (var c in children) sp.Children.Add(c);
        return sp;
    }

    private UIElement SliderRow(string label, double min, double max, double val, string fmt, Action<double> apply)
    {
        var g = new Grid { Margin = new Thickness(0, 2, 0, 4) };
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var l = new TextBlock { Text = label, Style = ST("Muted") };
        Grid.SetRow(l, 0); Grid.SetColumn(l, 0);
        var v = new TextBlock
        {
            Text = val.ToString(fmt, CultureInfo.CurrentCulture),
            Style = ST("Muted"),
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(8, 0, 0, 0)
        };
        Grid.SetRow(v, 0); Grid.SetColumn(v, 1);
        var s = new Slider
        {
            Style = ST("FaderH"),
            Minimum = min,
            Maximum = max,
            Value = Math.Clamp(val, min, max)
        };
        Grid.SetRow(s, 1); Grid.SetColumn(s, 0); Grid.SetColumnSpan(s, 2);
        s.ValueChanged += (_, _) =>
        {
            if (_building) return;
            v.Text = s.Value.ToString(fmt, CultureInfo.CurrentCulture);
            apply(s.Value);
        };
        g.Children.Add(l); g.Children.Add(v); g.Children.Add(s);
        return g;
    }

    private UIElement CheckRow(string label, bool val, Action<bool> apply)
    {
        var c = new CheckBox
        {
            Content = label,
            IsChecked = val,
            Foreground = Br("B.Text"),
            Margin = new Thickness(0, 2, 0, 4),
            FontSize = 13
        };
        c.Checked += (_, _) => { if (!_building) apply(true); };
        c.Unchecked += (_, _) => { if (!_building) apply(false); };
        return c;
    }

    private UIElement ComboRow(string label, string[] items, string cur, Action<string> apply)
    {
        var g = new Grid { Margin = new Thickness(0, 2, 0, 6) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        var l = new TextBlock { Text = label, Style = ST("Muted"), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(l, 0);
        var list = items.ToList();
        if (!string.IsNullOrEmpty(cur) && !list.Contains(cur)) list.Add(cur);
        var cb = new ComboBox
        {
            Style = ST("Combo"),
            ItemsSource = list,
            SelectedItem = list.Contains(cur) ? cur : list.FirstOrDefault(),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        Grid.SetColumn(cb, 1);
        cb.SelectionChanged += (_, _) =>
        {
            if (_building) return;
            if (cb.SelectedItem is string s) apply(s);
        };
        g.Children.Add(l); g.Children.Add(cb);
        return g;
    }

    private UIElement ButtonRow(params (string Label, Action Act)[] buttons)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 0) };
        foreach (var (label, act) in buttons)
        {
            var b = new Button { Content = label, Style = ST("Btn") };
            b.Click += (_, _) => act();
            sp.Children.Add(b);
        }
        return sp;
    }

    private void BuildSegmentInspector(EditSegment s)
    {
        var media = _proj.Media.FirstOrDefault(m => string.Equals(m.Path, s.MediaPath, StringComparison.OrdinalIgnoreCase));
        string src = media == null
            ? Path.GetFileName(s.MediaPath)
            : $"{Path.GetFileName(s.MediaPath)} · {media.Width}x{media.Height}" + (media.HasAudio ? "" : " · geen audio");

        InspectorHost.Children.Add(Section("BRON",
            new TextBlock { Text = src, Style = ST("Muted"), TextWrapping = TextWrapping.Wrap },
            new TextBlock
            {
                Text = $"Segment {_selSeg + 1}: {F(s.In)}s \u2192 {F(s.Out)}s = {F(s.ClipDuration)}s bron, {F(s.OutputDuration)}s uitvoer bij {F(s.Speed)}x",
                Style = ST("Muted"),
                Margin = new Thickness(0, 4, 0, 0)
            }));

        InspectorHost.Children.Add(Section("TRANSFORMEREN",
            ComboRow("Rotatie", new[] { "0", "90", "180", "270" }, s.Rotation.ToString(), v =>
            {
                s.Rotation = int.TryParse(v, out var r) ? r : 0;
                SchedulePreview();
            }),
            SliderRow("Zoom", 1, 4, s.Zoom, "0.00x", v => { s.Zoom = v; SchedulePreview(); }),
            CheckRow("Horizontaal spiegelen", s.FlipH, v => { s.FlipH = v; SchedulePreview(); }),
            CheckRow("Verticaal spiegelen", s.FlipV, v => { s.FlipV = v; SchedulePreview(); })));

        InspectorHost.Children.Add(Section("VIDEO AANPASSINGEN",
            SliderRow("Helderheid", -50, 50, s.Brightness * 100, "+0;-0", v => { s.Brightness = v / 100.0; SchedulePreview(); }),
            SliderRow("Contrast", 0.5, 2, Math.Clamp(s.Contrast, 0.5, 2), "0.00", v => { s.Contrast = v; SchedulePreview(); }),
            SliderRow("Verzadiging", 0, 2, Math.Clamp(s.Saturation, 0, 2), "0.00", v => { s.Saturation = v; SchedulePreview(); }),
            SliderRow("Temperatuur", -50, 50, s.Temperature, "+0;-0", v => { s.Temperature = v; SchedulePreview(); }),
            SliderRow("Tint", -50, 50, s.Tint, "+0;-0", v => { s.Tint = v; SchedulePreview(); }),
            SliderRow("Hoge lichten", -50, 50, s.Highlights, "+0;-0", v => { s.Highlights = v; SchedulePreview(); }),
            SliderRow("Schaduwen", -50, 50, s.Shadows, "+0;-0", v => { s.Shadows = v; SchedulePreview(); })));

        InspectorHost.Children.Add(Section("SNELHEID & AUDIO",
            SliderRow("Snelheid", 0.25, 4, s.Speed, "0.00x", v =>
            {
                s.Speed = v;
                RenderTimeline();
                SchedulePreview();
            }),
            SliderRow("Volume", 0, 4, s.Volume, "0.00", v => { s.Volume = v; SchedulePreview(); }),
            SliderRow("In-fade (s)", 0, Math.Min(10, s.OutputDuration / 2), s.FadeIn, "0.#", v => { s.FadeIn = v; SchedulePreview(); }),
            SliderRow("Uit-fade (s)", 0, Math.Min(10, s.OutputDuration / 2), s.FadeOut, "0.#", v => { s.FadeOut = v; SchedulePreview(); })));

        InspectorHost.Children.Add(Section("SEGMENT",
            ButtonRow(
                ("Knippen", SplitBtn_Click2),
                ("Dupliceren", DupBtn_Click2),
                ("Verwijderen", DelBtn_Click2))));
    }

    private void SplitBtn_Click2() => SplitBtn_Click(this, new RoutedEventArgs());
    private void DupBtn_Click2() => DupBtn_Click(this, new RoutedEventArgs());
    private void DelBtn_Click2() => DelBtn_Click(this, new RoutedEventArgs());

    private void BuildTextInspector(TextElement t)
    {
        var box = new TextBox
        {
            Style = ST("Box"),
            Text = t.Text,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8)
        };
        box.TextChanged += (_, _) =>
        {
            if (_building) return;
            t.Text = box.Text;
            UpdateOverlayVisuals();
            SchedulePreview();
        };

        InspectorHost.Children.Add(Section("TEKST", box,
            SliderRow("Grootte", 16, 220, t.FontSize, "0", v =>
            {
                t.FontSize = (int)Math.Round(v);
                UpdateOverlayVisuals();
                SchedulePreview();
            }),
            ComboRow("Kleur", new[]
            {
                "white", "yellow", "cyan", "green", "red", "orange", "blue", "black", "#00E5A0", "#FFB020"
            }, t.Color, v =>
            {
                t.Color = v;
                UpdateOverlayVisuals();
                SchedulePreview();
            }),
            CheckRow("Vet", t.Bold, v => { t.Bold = v; UpdateOverlayVisuals(); SchedulePreview(); }),
            CheckRow("Rand (outline)", t.Outline, v => { t.Outline = v; UpdateOverlayVisuals(); SchedulePreview(); }),
            CheckRow("Achtergrondkader", t.Box, v => { t.Box = v; UpdateOverlayVisuals(); SchedulePreview(); })));

        InspectorHost.Children.Add(Section("POSITIE (in het beeld)",
            SliderRow("Links-rechts", 0.02, 0.98, t.X, "0.00", v => { t.X = v; UpdateOverlayVisuals(); SchedulePreview(); }),
            SliderRow("Boven-onder", 0.02, 0.98, t.Y, "0.00", v => { t.Y = v; UpdateOverlayVisuals(); SchedulePreview(); })));

        double maxT = Math.Max(0.5, _proj.TotalDuration);
        InspectorHost.Children.Add(Section("TIJD",
            SliderRow("Start (s)", 0, maxT, Math.Min(t.Start, maxT), "0.#", v =>
            {
                t.Start = v;
                RenderTimeline();
                SchedulePreview();
            }),
            SliderRow("Duur (s)", 0.2, 30, t.Duration, "0.#", v =>
            {
                t.Duration = v;
                RenderTimeline();
                SchedulePreview();
            })));

        InspectorHost.Children.Add(Section("ACTIE",
            ButtonRow(("Verwijderen", DelBtn_Click2))));
    }

    private void BuildImageInspector(ImageOverlay o)
    {
        InspectorHost.Children.Add(Section("AFBEELDING",
            new TextBlock { Text = Path.GetFileName(o.Path), Style = ST("Muted"), TextWrapping = TextWrapping.Wrap },
            SliderRow("Breedte", 0.05, 1.5, o.WidthFrac, "0.00", v =>
            {
                o.WidthFrac = v;
                UpdateOverlayVisuals();
                SchedulePreview();
            }),
            SliderRow("Dekking", 0.1, 1, o.Opacity, "0.00", v =>
            {
                o.Opacity = v;
                UpdateOverlayVisuals();
                SchedulePreview();
            })));

        InspectorHost.Children.Add(Section("POSITIE (in het beeld)",
            SliderRow("Links-rechts", 0.02, 0.98, o.X, "0.00", v => { o.X = v; UpdateOverlayVisuals(); SchedulePreview(); }),
            SliderRow("Boven-onder", 0.02, 0.98, o.Y, "0.00", v => { o.Y = v; UpdateOverlayVisuals(); SchedulePreview(); })));

        double maxT = Math.Max(0.5, _proj.TotalDuration);
        InspectorHost.Children.Add(Section("TIJD",
            SliderRow("Start (s)", 0, maxT, Math.Min(o.Start, maxT), "0.#", v =>
            {
                o.Start = v;
                RenderTimeline();
                SchedulePreview();
            }),
            SliderRow("Duur (s)", 0.2, 30, o.Duration, "0.#", v =>
            {
                o.Duration = v;
                RenderTimeline();
                SchedulePreview();
            })));

        InspectorHost.Children.Add(Section("ACTIE",
            ButtonRow(("Verwijderen", DelBtn_Click2))));
    }

    private void BuildAudioInspector(AudioOverlay a)
    {
        InspectorHost.Children.Add(Section("AUDIO",
            new TextBlock { Text = Path.GetFileName(a.Path), Style = ST("Muted"), TextWrapping = TextWrapping.Wrap },
            SliderRow("Volume", 0, 2, a.Volume, "0.00", v => { a.Volume = v; SchedulePreview(); })));

        double maxT = Math.Max(0.5, _proj.TotalDuration);
        InspectorHost.Children.Add(Section("TIJD",
            SliderRow("Start (s)", 0, maxT, Math.Min(a.Start, maxT), "0.#", v =>
            {
                a.Start = v;
                RenderTimeline();
                SchedulePreview();
            }),
            SliderRow("Duur (s)", 0.5, 120, a.Duration, "0.#", v =>
            {
                a.Duration = v;
                RenderTimeline();
                SchedulePreview();
            })));

        InspectorHost.Children.Add(Section("ACTIE",
            ButtonRow(("Verwijderen", DelBtn_Click2))));
    }

    private void BuildEffectsTab()
    {
        var s = SelSeg;
        if (s == null) { InspectorHost.Children.Add(Hint("Selecteer eerst een segment op de tijdlijn.")); return; }
        InspectorHost.Children.Add(Hint("Kies een effect. Het voorbeeld en de export passen direct mee aan."));
        foreach (var (key, name) in Effects.All)
        {
            var b = new ToggleButton
            {
                Content = name,
                Style = ST("Chip"),
                IsChecked = s.Effect == key,
                Margin = new Thickness(0, 0, 6, 6),
                HorizontalAlignment = HorizontalAlignment.Left
            };
            string k = key;
            b.Click += (_, _) =>
            {
                s.Effect = k;
                SchedulePreview();
                RenderInspector();
            };
            InspectorHost.Children.Add(b);
        }
    }

    private void BuildAnimTab()
    {
        var s = SelSeg;
        if (s != null)
        {
            InspectorHost.Children.Add(Section("IN/UIT-FADES",
                SliderRow("Fade in (s)", 0, Math.Min(10, s.OutputDuration / 2), s.FadeIn, "0.#", v => { s.FadeIn = v; SchedulePreview(); }),
                SliderRow("Fade uit (s)", 0, Math.Min(10, s.OutputDuration / 2), s.FadeOut, "0.#", v => { s.FadeOut = v; SchedulePreview(); })));
            return;
        }
        if (_selText != null) { BuildTimeSection(_selText); return; }
        if (_selImg != null) { BuildTimeSection(_selImg); return; }
        if (_selAud != null) { BuildTimeSection(_selAud); return; }
        InspectorHost.Children.Add(Hint("Selecteer een segment (fades) of tekst/beeld/audio (start/duur)."));
    }

    private void BuildTimeSection(object el)
    {
        double start = el switch
        {
            TextElement t => t.Start,
            ImageOverlay o => o.Start,
            AudioOverlay a => a.Start,
            _ => 0
        };
        double dur = el switch
        {
            TextElement t => t.Duration,
            ImageOverlay o => o.Duration,
            AudioOverlay a => a.Duration,
            _ => 1
        };
        double maxT = Math.Max(0.5, _proj.TotalDuration);
        void ApplyStart(double v)
        {
            switch (el)
            {
                case TextElement t: t.Start = v; break;
                case ImageOverlay o: o.Start = v; break;
                case AudioOverlay a: a.Start = v; break;
            }
            RenderTimeline();
            SchedulePreview();
        }
        void ApplyDur(double v)
        {
            switch (el)
            {
                case TextElement t: t.Duration = v; break;
                case ImageOverlay o: o.Duration = v; break;
                case AudioOverlay a: a.Duration = v; break;
            }
            RenderTimeline();
            SchedulePreview();
        }
        InspectorHost.Children.Add(Section("TIJD",
            SliderRow("Start (s)", 0, maxT, Math.Min(start, maxT), "0.#", ApplyStart),
            SliderRow("Duur (s)", 0.2, 120, dur, "0.#", ApplyDur)));
    }

    private void BuildMaskTab()
    {
        var s = SelSeg;
        if (s == null) { InspectorHost.Children.Add(Hint("Selecteer eerst een segment op de tijdlijn.")); return; }
        InspectorHost.Children.Add(Section("MASKER & EFFECTEN",
            CheckRow("Vignette (donkere randen)", s.Vignette, v => { s.Vignette = v; SchedulePreview(); }),
            CheckRow("Zwart-wit", s.Grayscale, v => { s.Grayscale = v; SchedulePreview(); }),
            SliderRow("Blur", 0, 30, s.Blur, "0.#", v => { s.Blur = v; SchedulePreview(); })));
        InspectorHost.Children.Add(Hint("Meer maskers (vormen, chroma key) komen in een latere versie."));
    }

    // ----------------------------------------------------------- onderste tabs

    private void BottomTab_Click(object sender, RoutedEventArgs e)
    {
        if (_building) return;
        if (sender is not ToggleButton b) return;
        b.IsChecked = true;
        _bottomTab = (string)b.Tag;
        if (b.Parent is StackPanel sp)
            foreach (var c in sp.Children)
                if (c is ToggleButton tb && !ReferenceEquals(tb, b)) tb.IsChecked = false;
        BuildBottomStrip();
    }

    private void BuildBottomStrip()
    {
        if (BottomStrip == null || BottomStripHost == null) return;
        BottomStripHost.Children.Clear();
        if (_bottomTab == "timeline")
        {
            BottomStrip.Visibility = Visibility.Collapsed;
            return;
        }
        BottomStrip.Visibility = Visibility.Visible;

        switch (_bottomTab)
        {
            case "speed":
                BottomStripHost.Children.Add(new TextBlock
                {
                    Text = "Snelheid:",
                    Style = ST("Muted"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 10, 0)
                });
                foreach (double v in new[] { 0.25, 0.5, 1.0, 1.5, 2.0, 4.0 })
                {
                    double vv = v;
                    var s = SelSeg;
                    var b = new Button
                    {
                        Content = F(v) + "x",
                        Style = s != null && Math.Abs(s.Speed - vv) < 0.01 ? ST("BtnPrimary") : ST("Btn"),
                        Margin = new Thickness(0, 0, 6, 0)
                    };
                    b.Click += (_, _) =>
                    {
                        var seg = SelSeg;
                        if (seg == null) { return; }
                        seg.Speed = vv;
                        RenderTimeline();
                        BuildBottomStrip();
                        SchedulePreview();
                    };
                    BottomStripHost.Children.Add(b);
                }
                BottomStripHost.Children.Add(new TextBlock
                {
                    Text = SelSeg == null ? "Selecteer een segment" : $"Actief: {F(SelSeg.Speed)}x · {F(SelSeg.OutputDuration)}s",
                    Style = ST("Muted"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(10, 0, 0, 0)
                });
                break;

            case "color":
                BottomStripHost.Children.Add(new TextBlock
                {
                    Text = "Kleurpresets:",
                    Style = ST("Muted"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 10, 0)
                });
                foreach (var p in ColorPresets.All)
                {
                    var b = new Button { Content = p.Name, Style = ST("Btn"), Margin = new Thickness(0, 0, 6, 0) };
                    b.Click += (_, _) => ApplyColorPreset(p);
                    BottomStripHost.Children.Add(b);
                }
                break;

            case "audio":
            {
                var s = SelSeg;
                if (s == null)
                {
                    BottomStripHost.Children.Add(new TextBlock
                    {
                        Text = "Selecteer een segment om het volume aan te passen.",
                        Style = ST("Muted")
                    });
                    break;
                }
                var sl = new Slider
                {
                    Style = ST("FaderH"),
                    Minimum = 0,
                    Maximum = 4,
                    Value = Math.Clamp(s.Volume, 0, 4),
                    Width = 220,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var lbl = new TextBlock
                {
                    Text = $"Volume {F(s.Volume)}",
                    Style = ST("Muted"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(10, 0, 0, 0)
                };
                sl.ValueChanged += (_, _) =>
                {
                    if (_building) return;
                    s.Volume = sl.Value;
                    lbl.Text = $"Volume {F(sl.Value)}";
                    SchedulePreview();
                };
                BottomStripHost.Children.Add(sl);
                BottomStripHost.Children.Add(lbl);
                break;
            }

            case "keyframes":
                BottomStripHost.Children.Add(new TextBlock
                {
                    Text = "Keyframes: animaties per eigenschap over de tijd komen in een latere versie. Fades en snelheid werken nu al.",
                    Style = ST("Muted")
                });
                break;

            case "tracken":
                BottomStripHost.Children.Add(new TextBlock
                {
                    Text = "Tracken (bewegingsvolgen/autoknip) komt in een latere versie.",
                    Style = ST("Muted")
                });
                break;

            case "ai":
                BottomStripHost.Children.Add(new TextBlock
                {
                    Text = "AI Tools (automatisch knippen/ondertitelen) komen in een latere versie.",
                    Style = ST("Muted")
                });
                break;
        }
    }

    // ---------------------------------------------------------------- export

    private void ExportToggle_Click(object sender, RoutedEventArgs e)
    {
        if (ExportDrawer == null) return;
        ExportDrawer.Visibility = ExportDrawer.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        if (_exporting)
        {
            _cts?.Cancel();
            ExportStatus.Text = "Annuleren...";
            return;
        }

        var req = BuildRequest(out string error);
        if (req == null)
        {
            ExportStatus.Text = error;
            return;
        }

        string dir = ExportDir();
        Directory.CreateDirectory(dir);
        string name = OutNameBox.Text?.Trim();
        if (string.IsNullOrWhiteSpace(name))
            name = $"{Path.GetFileNameWithoutExtension(req.Project.Segments[0].MediaPath)}_{DateTime.Now:yyyyMMdd_HHmmss}";
        foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        string path = Path.Combine(dir, name + "." + req.Format);
        int n = 1;
        while (File.Exists(path))
            path = Path.Combine(dir, $"{name}_{n++}.{req.Format}");
        req.OutputPath = path;

        _exporting = true;
        _cts = new CancellationTokenSource();
        ExportBtn.Content = "Annuleren";
        ExportProgress.Value = 0;
        string capNote = req.Format == "gif" ? " (GIF beperkt tot 1080p/25fps)" : "";
        ExportStatus.Text = $"Exporteren naar {Path.GetFileName(path)}{capNote}...";
        OpenOutBtn.IsEnabled = false;

        try
        {
            var result = await EditorExporter.ExportAsync(
                req,
                p => Dispatcher.Invoke(() => ExportProgress.Value = p),
                _cts.Token);

            if (result.Ok)
            {
                ExportProgress.Value = 100;
                var fi = new FileInfo(path);
                ExportStatus.Text = $"Klaar: {fi.Name} ({fi.Length / (1024.0 * 1024.0):0.0} MB)";
                OpenOutBtn.Tag = path;
                OpenOutBtn.IsEnabled = true;
                App.Runtime?.Notify("Export klaar: " + fi.Name);
            }
            else
            {
                ExportStatus.Text = result.Error.Length > 500 ? result.Error[..500] + "..." : result.Error;
            }
        }
        catch (Exception ex) { ExportStatus.Text = "Fout: " + ex.Message; }
        finally
        {
            _exporting = false;
            ExportBtn.Content = "Exporteren";
            _cts?.Dispose();
            _cts = null;
        }
    }

    private ExportRequest BuildRequest(out string error)
    {
        error = "";
        var segs = _proj.Segments.Where(s => s.Out - s.In > 0.05).ToList();
        if (segs.Count == 0) { error = "Voeg eerst een segment toe aan de tijdlijn."; return null; }
        if (FFmpegLocator.Get().Available == false) { error = "ffmpeg niet gevonden."; return null; }

        string format = (string)(TagOf(OutFormatCombo) ?? "mp4");
        int w = 0, h = 0, fps = 0;
        string res = (string)(TagOf(OutResCombo) ?? "source");
        if (res != "source" && res.Contains('x'))
        {
            var p = res.Split('x');
            int.TryParse(p[0], out w);
            int.TryParse(p[1], out h);
        }
        int.TryParse((string)(TagOf(OutFpsCombo) ?? "0"), out fps);
        string quality = (string)(TagOf(OutQualityCombo) ?? "midden");

        if (format == "gif")
        {
            if (h == 0)
            {
                var m0 = _proj.Media.FirstOrDefault(x => string.Equals(x.Path, segs[0].MediaPath, StringComparison.OrdinalIgnoreCase));
                if (m0 != null && m0.Height > 1080) { w = 1920; h = 1080; }
            }
            else if (h > 1080) { w = 1920; h = 1080; }
            if (fps <= 0 || fps > 25) fps = 25;
        }

        return new ExportRequest
        {
            Project = _proj,
            Format = format,
            Width = w,
            Height = h,
            Fps = fps,
            Quality = quality,
            VideoCodec = (string)(TagOf(OutVideoCodecCombo) ?? "auto"),
            AudioCodec = (string)(TagOf(OutAudioCodecCombo) ?? "auto")
        };
    }

    private string ExportDir()
    {
        var rt = App.Runtime;
        string root = rt == null || string.IsNullOrWhiteSpace(rt.Settings.ClipsRoot)
            ? AppPaths.DefaultClipsRoot()
            : rt.Settings.ClipsRoot;
        return Path.Combine(root, "editor");
    }

    private void OpenOut_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (OpenOutBtn.Tag is not string path || !File.Exists(path)) return;
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = true });
        }
        catch { }
    }
}
