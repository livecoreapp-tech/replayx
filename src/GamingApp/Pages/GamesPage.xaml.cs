using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using GamingApp.Models;
using GamingApp.Services;

namespace GamingApp.Pages;

public partial class GamesPage : UserControl, IAppPage
{
    private GameInfo _selected;

    public GamesPage()
    {
        InitializeComponent();
        Loaded += (_, _) => Load();
    }

    public void OnActivated() => Load();
    public void OnRefresh() => Load();

    private void Load()
    {
        try
        {
            var games = Database.Instance.GetGames();
            var selectedId = _selected?.Id ?? 0;
            GameList.ItemsSource = games;
            GameList.DisplayMemberPath = nameof(GameInfo.Name);
            var match = games.FirstOrDefault(g => g.Id == selectedId);
            if (match != null) GameList.SelectedItem = match;
            else if (games.Count > 0) GameList.SelectedIndex = 0;
            UpdateDetectie();
        }
        catch (Exception ex) { App.Log("GAMES", ex.ToString()); }
    }

    private void UpdateDetectie()
    {
        var rt = App.Runtime;
        if (rt == null) return;
        var current = rt.Detector.Current;
        string txt = $"Huidige game: {(current?.Name ?? "geen")}   ·   " +
                     $"proces: {(rt.Detector.CurrentProcessId == 0 ? "-" : rt.Detector.CurrentProcessId.ToString())}   ·   " +
                     $"venster: {(string.IsNullOrWhiteSpace(rt.Detector.WindowTitle) ? "-" : rt.Detector.WindowTitle)}";
        if (rt.Detector.ManualOverride) txt += "   ·   HANDMATIG geselecteerd";
        DetectieText.Text = txt;
    }

    private void GameList_Changed(object sender, SelectionChangedEventArgs e)
    {
        _selected = GameList.SelectedItem as GameInfo;
        if (_selected == null) return;
        NameBox.Text = _selected.Name;
        CategoryBox.Text = _selected.Category;
        PriorityBox.Text = _selected.Priority.ToString();
        AutoRecordGameCheck.IsChecked = _selected.AutoRecordEnabled;
        AutoClipGameCheck.IsChecked = _selected.AutoClipsEnabled;
        LoadExes(_selected.Id);
        UpdateDetectie();
    }

    private void LoadExes(int gameId)
    {
        ExeList.Children.Clear();
        foreach (var exe in Database.Instance.GetExecutables(gameId))
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 0) };
            row.Children.Add(new TextBlock
            {
                Text = exe.ExeName,
                Foreground = (System.Windows.Media.Brush)FindResource("B.Text"),
                Width = 300,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 13
            });
            var del = new Button
            {
                Content = "x",
                Style = (Style)FindResource("BtnDanger"),
                Padding = new Thickness(8, 2, 8, 2),
                FontSize = 11
            };
            var id = exe.Id;
            del.Click += (_, _) =>
            {
                Database.Instance.RemoveExecutable(id);
                App.Runtime?.Detector.Reload();
                LoadExes(gameId);
            };
            row.Children.Add(del);
            ExeList.Children.Add(row);
        }
        if (ExeList.Children.Count == 0)
            ExeList.Children.Add(new TextBlock
            {
                Text = "Geen executables gekoppeld.",
                Style = (Style)FindResource("Muted")
            });
    }

    private void AddGame_Click(object sender, RoutedEventArgs e)
    {
        var name = NewGameName.Text.Trim();
        if (name.Length == 0)
        {
            MessageBox.Show("Vul een gamenaam in");
            return;
        }
        var cat = NewGameCat.Text.Trim();
        if (cat.Length == 0) cat = "Game";
        Database.Instance.AddGame(name, cat);
        NewGameName.Text = "";
        App.Runtime?.Detector.Reload();
        Load();
    }

    private void DeleteGame_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        if (MessageBox.Show($"'{_selected.Name}' verwijderen?", "Verwijderen",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        Database.Instance.DeleteGame(_selected.Id);
        _selected = null;
        App.Runtime?.Detector.Reload();
        Load();
    }

    private void AddExe_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        var exe = NewExeBox.Text.Trim();
        if (exe.Length == 0) return;
        if (!exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) exe += ".exe";
        Database.Instance.AddExecutable(_selected.Id, exe);
        NewExeBox.Text = "";
        App.Runtime?.Detector.Reload();
        LoadExes(_selected.Id);
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        _selected.Name = NameBox.Text.Trim();
        _selected.Category = CategoryBox.Text.Trim();
        if (int.TryParse(PriorityBox.Text, out var p)) _selected.Priority = p;
        _selected.AutoRecordEnabled = AutoRecordGameCheck.IsChecked == true;
        _selected.AutoClipsEnabled = AutoClipGameCheck.IsChecked == true;
        Database.Instance.UpdateGame(_selected);
        App.Runtime?.Detector.Reload();
        Load();
        App.Runtime?.Notify("Game opgeslagen");
    }

    private void Manual_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null) return;
        App.Runtime?.Detector.SetManual(_selected);
        UpdateDetectie();
        App.Runtime?.Notify($"Handmatig geselecteerd: {_selected.Name}");
    }

    private void Auto_Click(object sender, RoutedEventArgs e)
    {
        App.Runtime?.Detector.SetManual(null);
        UpdateDetectie();
        App.Runtime?.Notify("Auto detectie hervat");
    }
}
