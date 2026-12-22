using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GamingApp.Models;

namespace GamingApp.Pages;

public partial class ClipsReviewWindow : Window
{
    private readonly List<ClipInfo> _pending = new();
    private readonly Action<ClipInfo> _onDelete;
    private int _kept;
    private int _discarded;

    private MatchSummary _summary;

    public ClipsReviewWindow(List<ClipInfo> clips, string gameName, Action<ClipInfo> onDelete,
        MatchSummary summary = null)
    {
        InitializeComponent();
        _onDelete = onDelete;
        _summary = summary ?? new MatchSummary { GameName = gameName, ClipCount = clips?.Count ?? 0 };
        foreach (var c in clips ?? new List<ClipInfo>()) _pending.Add(c);

        GameTitleText.Text = string.IsNullOrWhiteSpace(_summary.GameName)
            ? "MATCH AFGELOPEN"
            : _summary.GameName.ToUpperInvariant();
        ResultBadgeText.Text = _summary.Result.ToUpperInvariant();
        ResultTitleText.Text = _summary.Result.Contains("WIN", StringComparison.OrdinalIgnoreCase)
            ? "Gevecht gewonnen"
            : "Gevecht voltooid";
        ResultDetailText.Text = _summary.ResultDetail;
        TotalClipsText.Text = _summary.ClipCount.ToString();

        BuildStats();
        foreach (var c in _pending) RowsHost.Children.Add(BuildRow(c));
        UpdateCount();
    }

    private void BuildStats()
    {
        StatsHost.Children.Clear();
        if (_summary.Stats.Count == 0)
        {
            AddStat("TIJD", FormatDuration(_summary.EndUtc - _summary.StartUtc));
            AddStat("CLIPS", _summary.ClipCount.ToString());
            AddStat("RESULTAAT", "—");
            AddStat("GAME", _summary.GameName.Length > 12 ? _summary.GameName[..12] : _summary.GameName);
            return;
        }

        foreach (var stat in _summary.Stats) AddStat(stat.Label, stat.Value.ToString());
        if (_summary.Stats.Count < 4)
        {
            AddStat("TIJD", FormatDuration(_summary.EndUtc - _summary.StartUtc));
            AddStat("CLIPS", _summary.ClipCount.ToString());
        }
        while (StatsHost.Children.Count < 4)
            AddStat("—", "0");
    }

    private void AddStat(string label, string value)
    {
        var card = new Border
        {
            Background = (Brush)FindResource("B.Panel2"),
            BorderBrush = (Brush)FindResource("B.Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 8, 8)
        };
        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = label,
            Style = (Style)FindResource("Muted"),
            FontSize = 9,
            FontWeight = FontWeights.Bold
        });
        stack.Children.Add(new TextBlock
        {
            Text = value,
            Style = (Style)FindResource("Text"),
            FontSize = 22,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 4, 0, 0)
        });
        card.Child = stack;
        StatsHost.Children.Add(card);
    }

    private static string FormatDuration(TimeSpan span)
        => span.TotalHours >= 1
            ? $"{(int)span.TotalHours:00}:{span.Minutes:00}:{span.Seconds:00}"
            : $"{span.Minutes:00}:{span.Seconds:00}";

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
    private UIElement BuildRow(ClipInfo clip)
    {
        var row = new Border
        {
            Background = (Brush)FindResource("B.Panel2"),
            BorderBrush = (Brush)FindResource("B.Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12),
            Margin = new Thickness(0, 0, 0, 10)
        };
        var dock = new DockPanel();

        var img = new Image { Width = 112, Height = 63, Stretch = Stretch.UniformToFill };
        try
        {
            if (!string.IsNullOrEmpty(clip.ThumbnailPath) && File.Exists(clip.ThumbnailPath))
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.UriSource = new Uri(clip.ThumbnailPath);
                bmp.EndInit();
                img.Source = bmp;
            }
        }
        catch { }
        img.VerticalAlignment = VerticalAlignment.Center;
        Border thumbBorder = new Border
        {
            Background = (Brush)FindResource("B.Panel"),
            CornerRadius = new CornerRadius(6),
            Child = img,
            VerticalAlignment = VerticalAlignment.Center
        };
        DockPanel.SetDock(thumbBorder, Dock.Left);
        dock.Children.Add(thumbBorder);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(buttons, Dock.Right);
        var keep = new Button { Content = "Behouden", Style = (Style)FindResource("BtnSuccess"), Margin = new Thickness(8, 0, 0, 0) };
        var discard = new Button { Content = "Weggooien", Style = (Style)FindResource("BtnDanger"), Margin = new Thickness(8, 0, 0, 0) };
        buttons.Children.Add(keep);
        buttons.Children.Add(discard);
        dock.Children.Add(buttons);

        var mid = new StackPanel
        {
            Margin = new Thickness(14, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        mid.Children.Add(new TextBlock
        {
            Text = string.IsNullOrEmpty(clip.Title) ? Path.GetFileName(clip.FilePath) : clip.Title,
            Style = (Style)FindResource("Text"),
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 300
        });
        mid.Children.Add(new TextBlock
        {
            Text = $"{clip.TimeText} · {clip.DurationText} · {clip.SizeText}",
            Style = (Style)FindResource("Muted"),
            Margin = new Thickness(0, 3, 0, 0)
        });
        DockPanel.SetDock(mid, Dock.Left);
        dock.Children.Add(mid);

        keep.Click += (_, _) =>
        {
            keep.IsEnabled = false;
            discard.IsEnabled = false;
            keep.Content = "✓ Bewaard";
            row.BorderBrush = (Brush)FindResource("B.Accent2");
            _pending.Remove(clip);
            _kept++;
            UpdateCount();
            FinishIfDone();
        };
        discard.Click += (_, _) =>
        {
            keep.IsEnabled = false;
            discard.IsEnabled = false;
            try { _onDelete?.Invoke(clip); } catch { }
            _pending.Remove(clip);
            _discarded++;
            RowsHost.Children.Remove(row);
            UpdateCount();
            FinishIfDone();
        };

        row.Child = dock;
        return row;
    }

    private void UpdateCount()
    {
        int rest = _pending.Count;
        CountText.Text = $"{_kept} bewaard · {_discarded} weggegooid · {rest} over";
    }

    private void FinishIfDone()
    {
        if (_pending.Count == 0)
        {
            ResultDetailText.Text = _discarded > 0 && _kept == 0
                ? "Alle clips van deze sessie zijn weggegooid."
                : "Klaar! Je clips staan in je clip-lijst.";
            Dispatcher.BeginInvoke(new Action(() => Close()), System.Windows.Threading.DispatcherPriority.Background);
        }
    }

    private void KeepAll_Click(object sender, RoutedEventArgs e)
    {
        _kept += _pending.Count;
        _pending.Clear();
        Close();
    }

    private void DiscardAll_Click(object sender, RoutedEventArgs e)
    {
        foreach (var c in new List<ClipInfo>(_pending))
        {
            try { _onDelete?.Invoke(c); } catch { }
            _discarded++;
        }
        _pending.Clear();
        Close();
    }
}
