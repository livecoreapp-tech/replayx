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

    public ClipsReviewWindow(List<ClipInfo> clips, string gameName, Action<ClipInfo> onDelete)
    {
        InitializeComponent();
        _onDelete = onDelete;
        foreach (var c in clips) _pending.Add(c);
        SubtitleText.Text = $"Je speelde {(string.IsNullOrEmpty(gameName) ? "een spel" : gameName)}. " +
                            "Bewaar de goede clips of gooi alles weg.";
        foreach (var c in _pending) RowsHost.Children.Add(BuildRow(c));
        UpdateCount();
    }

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
            SubtitleText.Text = _discarded > 0 && _kept == 0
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
