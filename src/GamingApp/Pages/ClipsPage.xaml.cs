using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GamingApp.Models;
using GamingApp.Services;

namespace GamingApp.Pages;

public partial class ClipsPage : UserControl, IAppPage
{
    private List<ClipInfo> _all = new();

    public ClipsPage()
    {
        InitializeComponent();
        DateFilter.ItemsSource = new[] { "Alle datums", "Vandaag", "Afgelopen week", "Afgelopen maand" };
        DateFilter.SelectedIndex = 0;
        SourceFilter.ItemsSource = new[] { "Alle types", "Handmatig", "Automatisch" };
        SourceFilter.SelectedIndex = 0;
        Loaded += (_, _) => LoadFilters();
    }

    public void OnActivated() => Load();

    public void OnRefresh() => Load();

    private void LoadFilters()
    {
        try
        {
            var games = _all.Select(c => c.GameName).Distinct().OrderBy(x => x).ToList();
            var current = GameFilter.SelectedItem as string;
            GameFilter.ItemsSource = new[] { "Alle games" }.Concat(games).ToList();
            if (current != null && games.Contains(current)) GameFilter.SelectedItem = current;
            else GameFilter.SelectedIndex = 0;

            var events = _all.Select(c => c.EventName).Where(x => !string.IsNullOrEmpty(x)).Distinct().OrderBy(x => x).ToList();
            var currentEv = EventFilter.SelectedItem as string;
            EventFilter.ItemsSource = new[] { "Alle events" }.Concat(events).ToList();
            if (currentEv != null && events.Contains(currentEv)) EventFilter.SelectedItem = currentEv;
            else EventFilter.SelectedIndex = 0;
        }
        catch { }
    }

    private void Load()
    {
        try
        {
            _all = Database.Instance.GetClips();
            LoadFilters();
            ApplyFilter();
        }
        catch (Exception ex) { App.Log("CLIPS", ex.ToString()); }
    }

    private void Filter_Changed(object sender, SelectionChangedEventArgs e) => ApplyFilter();
    private void Filter_Changed(object sender, TextChangedEventArgs e) => ApplyFilter();
    private void Filter_Changed(object sender, RoutedEventArgs e) => ApplyFilter();

    private void ApplyFilter()
    {
        if (!IsLoaded && ClipList == null) return;
        var query = _all.AsEnumerable();

        var search = SearchBox?.Text?.Trim() ?? "";
        if (search.Length > 0)
            query = query.Where(c =>
                (c.Title?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (c.GameName?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false) ||
                (c.EventName?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false));

        var game = GameFilter?.SelectedItem as string;
        if (!string.IsNullOrEmpty(game) && game != "Alle games")
            query = query.Where(c => c.GameName == game);

        var ev = EventFilter?.SelectedItem as string;
        if (!string.IsNullOrEmpty(ev) && ev != "Alle events")
            query = query.Where(c => c.EventName == ev);

        var source = SourceFilter?.SelectedItem as string;
        if (source == "Handmatig") query = query.Where(c => c.Source == "manual");
        else if (source == "Automatisch") query = query.Where(c => c.Source != "manual");

        var date = DateFilter?.SelectedItem as string;
        if (date == "Vandaag")
            query = query.Where(c => c.CreatedUtc >= DateTime.UtcNow.Date);
        else if (date == "Afgelopen week")
            query = query.Where(c => c.CreatedUtc >= DateTime.UtcNow.AddDays(-7));
        else if (date == "Afgelopen maand")
            query = query.Where(c => c.CreatedUtc >= DateTime.UtcNow.AddDays(-30));

        if (FavFilter?.IsChecked == true)
            query = query.Where(c => c.Favorite);

        var items = query.OrderByDescending(c => c.CreatedUtc).ToList();
        ClipList.Items.Clear();
        foreach (var c in items) ClipList.Items.Add(BuildCard(c));
        EmptyText.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        string clipHotkey = Database.Instance.GetHotkeys().FirstOrDefault(h => h.Action == "clip")?.Combo ?? "Ctrl+Shift+S";
        EmptyText.Text = _all.Count == 0
            ? $"Nog geen clips. Druk op {clipHotkey} of wacht op een ondersteund auto-clip-event."
            : "Geen clips die overeenkomen met de filters.";
    }

    private UIElement BuildCard(ClipInfo c)
    {
        var card = new Border
        {
            Width = 340,
            Margin = new Thickness(0, 0, 14, 14),
            Background = (Brush)FindResource("B.Panel"),
            BorderBrush = (Brush)FindResource("B.Line"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10)
        };

        var root = new StackPanel();

        var thumb = new Border
        {
            Height = 170,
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
                bi.DecodePixelWidth = 640;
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
                Text = "▶",
                FontSize = 34,
                Foreground = (Brush)FindResource("B.Muted"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }
        root.Children.Add(thumb);

        var title = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(c.Title) ? Path.GetFileName(c.FilePath) : c.Title,
            Foreground = (Brush)FindResource("B.Text"),
            FontWeight = FontWeights.SemiBold,
            FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 9, 0, 0)
        };
        root.Children.Add(title);

        root.Children.Add(new TextBlock
        {
            Text = $"{c.GameName} · {c.EventName}",
            Style = (Style)FindResource("Muted"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 3, 0, 0)
        });
        string sourceLabel = c.Source == "manual" ? "HANDMATIG" : "AUTO";
        string resolution = c.Width > 0 && c.Height > 0 ? $"{c.Width}×{c.Height}" : "resolutie onbekend";
        root.Children.Add(new TextBlock
        {
            Text = $"{sourceLabel}  ·  {c.DateText} {c.TimeText}  ·  {c.DurationText}  ·  {resolution}  ·  {c.SizeText}" +
                   (c.Favorite ? "  ★" : ""),
            Style = (Style)FindResource("Muted"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 2, 0, 0)
        });

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 10, 0, 0)
        };
        buttons.Children.Add(MakeBtn("Afspelen", (Brush)FindResource("B.Accent2"), () => Play(c)));
        buttons.Children.Add(MakeBtn("Bewerken", (Brush)FindResource("B.Accent"), () => Edit(c)));
        buttons.Children.Add(MakeBtn(c.Favorite ? "★" : "☆", (Brush)FindResource("B.Warn"), () => ToggleFav(c)));
        buttons.Children.Add(MakeBtn("Map", null, () => OpenFolder(c)));
        buttons.Children.Add(MakeBtn("Verwijderen", (Brush)FindResource("B.Danger"), () => Delete(c)));
        root.Children.Add(buttons);

        root.Children.Add(new TextBlock
        {
            Text = c.FilePath,
            Style = (Style)FindResource("Muted"),
            FontSize = 10,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 8, 0, 0),
            ToolTip = c.FilePath
        });

        card.Child = root;
        card.MouseLeftButtonUp += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Left && e.ClickCount == 2) Play(c);
        };

        var menu = new ContextMenu
        {
            Background = (Brush)FindResource("B.Panel2"),
            Foreground = (Brush)FindResource("B.Text")
        };
        menu.Items.Add(MenuItemFor("Afspelen", () => Play(c)));
        menu.Items.Add(MenuItemFor("Hernoemen", () => Rename(c)));
        menu.Items.Add(MenuItemFor("Exporteren...", () => Export(c)));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuItemFor("Openen in Verkenner", () => OpenFolder(c)));
        menu.Items.Add(MenuItemFor("Verwijderen", () => Delete(c)));
        card.ContextMenu = menu;
        return card;
    }

    private static MenuItem MenuItemFor(string label, Action action)
    {
        var item = new MenuItem { Header = label };
        item.Click += (_, _) => action();
        return item;
    }

    private void Rename(ClipInfo clip)
    {
        var input = new TextBox
        {
            Text = clip.Title,
            MinWidth = 340,
            Style = (Style)FindResource("Box"),
            Margin = new Thickness(0, 0, 0, 12)
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var save = new Button { Content = "Opslaan", Style = (Style)FindResource("BtnPrimary"), IsDefault = true };
        var cancel = new Button { Content = "Annuleren", Style = (Style)FindResource("Btn"), IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
        buttons.Children.Add(save);
        buttons.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = "Clipnaam", Style = (Style)FindResource("H2") });
        panel.Children.Add(input);
        panel.Children.Add(buttons);
        var dialog = new Window
        {
            Title = "Clip hernoemen",
            Owner = Window.GetWindow(this),
            Content = panel,
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Background = (Brush)FindResource("B.Panel"),
            Foreground = (Brush)FindResource("B.Text")
        };
        save.Click += (_, _) => dialog.DialogResult = true;
        if (dialog.ShowDialog() != true) return;
        string name = input.Text.Trim();
        if (name.Length == 0) return;
        clip.Title = name;
        Database.Instance.RenameClip(clip.Id, name);
        Load();
    }

    private void Export(ClipInfo clip)
    {
        if (!File.Exists(clip.FilePath))
        {
            App.Runtime?.Notify("Clipbestand niet gevonden.");
            return;
        }
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Clip exporteren",
            FileName = Path.GetFileName(clip.FilePath),
            DefaultExt = ".mp4",
            Filter = "MP4-video (*.mp4)|*.mp4|Alle bestanden (*.*)|*.*",
            AddExtension = true,
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        try
        {
            File.Copy(clip.FilePath, dialog.FileName, overwrite: true);
            App.Runtime?.Notify("Clip geëxporteerd.");
        }
        catch (Exception ex) { App.Runtime?.Notify("Exporteren mislukt: " + ex.Message); }
    }

    private Button MakeBtn(string text, Brush accent, Action onClick)
    {
        var b = new Button
        {
            Content = text,
            Style = (Style)FindResource("Btn"),
            Padding = new Thickness(10, 5, 10, 5),
            Margin = new Thickness(0, 0, 6, 0),
            FontSize = 12
        };
        if (accent != null) b.BorderBrush = accent;
        b.Click += (_, _) => onClick();
        return b;
    }

    private void Play(ClipInfo c)
    {
        try
        {
            if (!File.Exists(c.FilePath))
            {
                App.Runtime?.Notify("Clip niet gevonden: " + c.FilePath);
                return;
            }
            Process.Start(new ProcessStartInfo(c.FilePath) { UseShellExecute = true });
        }
        catch (Exception ex) { App.Runtime?.Notify("Afspelen mislukt: " + ex.Message); }
    }

    private void Edit(ClipInfo c)
    {
        try
        {
            if (!File.Exists(c.FilePath))
            {
                App.Runtime?.Notify("Clip niet gevonden: " + c.FilePath);
                return;
            }
            EditorPage.Pending.Add(c.FilePath);
            if (Window.GetWindow(this) is MainWindow mw) mw.NavigateTo("editor");
        }
        catch (Exception ex) { App.Runtime?.Notify("Openen editor mislukt: " + ex.Message); }
    }

    private void ToggleFav(ClipInfo c)
    {
        c.Favorite = !c.Favorite;
        Database.Instance.ToggleFavorite(c.Id, c.Favorite);
        ApplyFilter();
    }

    private void OpenFolder(ClipInfo c)
    {
        try
        {
            if (File.Exists(c.FilePath))
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{c.FilePath}\"") { UseShellExecute = true });
            else
            {
                var dir = Path.GetDirectoryName(c.FilePath);
                if (Directory.Exists(dir)) Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
            }
        }
        catch { }
    }

    private void Delete(ClipInfo c)
    {
        var result = MessageBox.Show($"Clip verwijderen?\n\n{Path.GetFileName(c.FilePath)}",
            "Verwijderen", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (result != MessageBoxResult.Yes) return;
        App.Runtime?.Clips.DeleteClip(c);
        Load();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => Load();

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        var rt = App.Runtime;
        if (rt == null) return;
        string root = string.IsNullOrWhiteSpace(rt.Settings.ClipsRoot) ? AppPaths.DefaultClipsRoot() : rt.Settings.ClipsRoot;
        Directory.CreateDirectory(root);
        Process.Start(new ProcessStartInfo(root) { UseShellExecute = true });
    }
}
