using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GamingApp.Models;
using GamingApp.Services;

namespace GamingApp.Pages;

public partial class ClipsPage : UserControl, IAppPage
{
    private List<ClipInfo> _all = new();
    private string _gameTab = "Alle games";
    private string _eventTabKey = "";
    private string _eventTabName = "Alle clip-types";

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
            var games = _all.Select(c => c.GameName).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct()
                .OrderBy(x => x).ToList();
            if (games.Count == 0)
                games = Database.Instance.GetGames().Select(g => g.Name).Distinct().ToList();

            GameTabs.Children.Clear();
            BuildGameTab("Alle games");
            foreach (var game in games) BuildGameTab(game);

            BuildEventTabs();

            // Vroegere dropdownvarianten blijven intern beschikbaar voor codecompatibiliteit.
            GameFilter.ItemsSource = new[] { "Alle games" }.Concat(games).ToList();
            EventFilter.ItemsSource = new[] { "Alle events" }.Concat(
                _all.Select(c => c.EventName).Where(x => !string.IsNullOrEmpty(x)).Distinct()).ToList();
        }
        catch (Exception ex) { App.Log("CLIPS", ex.ToString()); }
    }

    private void BuildGameTab(string name)
    {
        var tab = new ToggleButton
        {
            Content = name,
            Style = (Style)FindResource("Chip"),
            Margin = new Thickness(0, 0, 7, 0),
            IsChecked = string.Equals(_gameTab, name, StringComparison.OrdinalIgnoreCase)
        };
        tab.Checked += (_, _) =>
        {
            _gameTab = name;
            foreach (var child in GameTabs.Children)
                if (child is ToggleButton other && !ReferenceEquals(other, tab)) other.IsChecked = false;
            _eventTabKey = "";
            _eventTabName = "Alle clip-types";
            BuildEventTabs();
            ApplyFilter();
        };
        GameTabs.Children.Add(tab);
    }

    private void BuildEventTabs()
    {
        EventTabs.Children.Clear();

        var allTab = new ToggleButton
        {
            Content = "Alle clip-types",
            Style = (Style)FindResource("Chip"),
            Margin = new Thickness(0, 0, 7, 0),
            IsChecked = string.IsNullOrEmpty(_eventTabKey)
        };
        allTab.Checked += (_, _) =>
        {
            foreach (var child in EventTabs.Children)
                if (child is ToggleButton other && !ReferenceEquals(other, allTab)) other.IsChecked = false;
            _eventTabKey = "";
            _eventTabName = "Alle clip-types";
            ApplyFilter();
        };
        EventTabs.Children.Add(allTab);

        IEnumerable<EventConfig> events;
        if (!string.Equals(_gameTab, "Alle games", StringComparison.OrdinalIgnoreCase))
        {
            var game = Database.Instance.GetGames().FirstOrDefault(g =>
                string.Equals(g.Name, _gameTab, StringComparison.OrdinalIgnoreCase));
            events = game == null ? Array.Empty<EventConfig>() : Database.Instance.GetEvents(game.Id);
        }
        else
        {
            events = _all
                .Where(c => !string.IsNullOrWhiteSpace(c.EventKey))
                .GroupBy(c => c.EventKey, StringComparer.OrdinalIgnoreCase)
                .Select(g => new EventConfig
                {
                    EventKey = g.Key,
                    Name = g.Select(c => c.EventName).FirstOrDefault(x => !string.IsNullOrWhiteSpace(x))
                           ?? g.Key.Replace('_', ' ')
                });
        }

        foreach (var ev in events.Where(e => e.Enabled).DistinctBy(e => e.EventKey, StringComparer.OrdinalIgnoreCase)
                                .OrderBy(e => e.Name))
        {
            var tab = new ToggleButton
            {
                Content = ev.Name,
                Style = (Style)FindResource("Chip"),
                Margin = new Thickness(0, 0, 7, 0),
                IsChecked = string.Equals(_eventTabKey, ev.EventKey, StringComparison.OrdinalIgnoreCase)
            };
            tab.Checked += (_, _) =>
            {
                foreach (var child in EventTabs.Children)
                    if (child is ToggleButton other && !ReferenceEquals(other, tab)) other.IsChecked = false;
                _eventTabKey = ev.EventKey;
                _eventTabName = ev.Name;
                ApplyFilter();
            };
            EventTabs.Children.Add(tab);
        }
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

        if (!string.Equals(_gameTab, "Alle games", StringComparison.OrdinalIgnoreCase))
            query = query.Where(c => string.Equals(c.GameName, _gameTab, StringComparison.OrdinalIgnoreCase));

        if (!string.IsNullOrEmpty(_eventTabKey))
            query = query.Where(c => string.Equals(c.EventKey, _eventTabKey, StringComparison.OrdinalIgnoreCase));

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
        var thumbGrid = new Grid();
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
                thumbGrid.Children.Add(new Image { Source = bi, Stretch = Stretch.UniformToFill });
            }
            catch { }
        }
        else
        {
            thumbGrid.Children.Add(new TextBlock
            {
                Text = "▶",
                FontSize = 34,
                Foreground = (Brush)FindResource("B.Muted"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        // Favoriet-stertje: rechtsonder óver de clip-afbeelding (klikbaar, zonder afspelen).
        var starChip = new Border
        {
            Width = 30,
            Height = 30,
            CornerRadius = new CornerRadius(15),
            Background = new SolidColorBrush(Color.FromArgb(175, 0, 0, 0)),
            BorderBrush = (Brush)FindResource("B.Line"),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 8, 8),
            Cursor = Cursors.Hand,
            Child = new TextBlock
            {
                Text = c.Favorite ? "★" : "☆",
                FontSize = 15,
                FontWeight = FontWeights.Bold,
                Foreground = (Brush)FindResource(c.Favorite ? "B.Warn" : "B.Text"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        starChip.MouseLeftButtonDown += (_, e) => e.Handled = true; // geen sleep/dubbelklik op de kaart
        starChip.MouseLeftButtonUp += (_, e) => { e.Handled = true; ToggleFav(c); };
        starChip.ToolTip = c.Favorite ? "Uit favorieten halen" : "Aan favorieten toevoegen";
        thumbGrid.Children.Add(starChip);
        thumb.Child = thumbGrid;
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
            Text = $"{sourceLabel}  ·  {c.DateText} {c.TimeText}  ·  {c.DurationText}  ·  {resolution}  ·  {c.SizeText}",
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
        buttons.Children.Add(MakeBtn("Vault", null, () => App.Runtime?.Notify("Clip beschermd in de app-vault.")));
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
        card.Cursor = Cursors.Hand;

        // Klik op de kaart (enkel) = afspelen. Guards: niet vanaf een knop, niet na een sleep.
        Point downPos = default;
        long downTick = 0;
        card.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ChangedButton == MouseButton.Left)
            {
                downPos = e.GetPosition(card);
                downTick = Environment.TickCount64;
            }
        };
        card.MouseLeftButtonUp += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Left || e.ClickCount != 1) return;
            if (OverInteractive(e.OriginalSource as DependencyObject, card)) return;
            var p = e.GetPosition(card);
            if (Environment.TickCount64 - downTick > 600 ||
                Math.Abs(p.X - downPos.X) > 4 || Math.Abs(p.Y - downPos.Y) > 4) return;
            Play(c);
        };

        var menu = new ContextMenu
        {
            Background = (Brush)FindResource("B.Panel2"),
            Foreground = (Brush)FindResource("B.Text")
        };
        menu.Items.Add(MenuItemFor("Afspelen", () => Play(c)));
        menu.Items.Add(MenuItemFor("Bewerken", () => Edit(c)));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuItemFor(c.Favorite ? "★ Favoriet verwijderen" : "☆ Favoriet toevoegen", () => ToggleFav(c)));
        menu.Items.Add(MenuItemFor("Hernoemen", () => Rename(c)));
        menu.Items.Add(MenuItemFor("Exporteren...", () => Export(c)));
        menu.Items.Add(MenuItemFor("Map openen in Verkenner", () => OpenFolder(c)));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuItemFor("Vault-beveiliging", () => App.Runtime?.Notify("Clip is versleuteld en alleen in REPLAYX afspeelbaar.")));
        menu.Items.Add(MenuItemFor("Verwijderen", () => Delete(c)));
        card.ContextMenu = menu;
        return card;
    }

    /// <summary>True als de klik op een knop/menu-achtig element binnen de kaart viel.</summary>
    private static bool OverInteractive(DependencyObject source, DependencyObject boundary)
    {
        DependencyObject d = source;
        while (d != null)
        {
            if (d is ButtonBase) return true;
            if (ReferenceEquals(d, boundary)) return false;
            DependencyObject next = null;
            if (d is Visual) next = VisualTreeHelper.GetParent(d);
            else if (d is FrameworkContentElement fce) next = fce.Parent;
            d = next;
        }
        return false;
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
            var player = new ClipPlaybackWindow(c) { Owner = Window.GetWindow(this) };
            player.Show();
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
        App.Runtime?.Notify("De clipvault is alleen toegankelijk via REPLAYX, niet via Verkenner.");
    }
}
