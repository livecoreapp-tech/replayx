using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GamingApp.Models;
using GamingApp.Services;

namespace GamingApp.Pages;

public partial class GameEventsPage : UserControl, IAppPage
{
    private sealed class RuleRow
    {
        public EventRule Rule;
        public ComboBox Source;
        public ComboBox EventKey;
        public TextBox Path;
        public TextBox Pattern;
        public CheckBox Enabled;
    }

    private readonly List<RuleRow> _rows = new();
    private bool _building;
    private GameInfo _game;
    private EventConfig _selected;

    public GameEventsPage()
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
            _building = true;
            GameCombo.ItemsSource = games;
            GameCombo.DisplayMemberPath = nameof(GameInfo.Name);
            if (games.Count > 0)
            {
                var current = App.Runtime?.Detector.Current;
                var match = current != null ? games.FirstOrDefault(g => g.Id == current.Id) : null;
                GameCombo.SelectedItem = match ?? games[0];
            }
            _building = false;
            LoadSelected();
        }
        catch (Exception ex) { App.Log("EVENTS", ex.ToString()); }
    }

    private void GameCombo_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_building) return;
        LoadSelected();
    }

    private void LoadSelected()
    {
        _game = GameCombo.SelectedItem as GameInfo;
        _selected = null;
        EventList.Items.Clear();
        DetailPanel.Visibility = Visibility.Collapsed;
        EmptyHint.Visibility = Visibility.Visible;
        RulesHost.Children.Clear();
        _rows.Clear();
        if (_game == null) return;

        BuildEventList();
        BuildRuleRows();
    }

    private void BuildEventList()
    {
        EventList.Items.Clear();
        if (_game == null) return;
        var ruleKeys = new HashSet<string>(
            Database.Instance.GetRules(_game.Id).Where(r => r.Enabled).Select(r => r.EventKey),
            StringComparer.OrdinalIgnoreCase);
        _building = true;
        foreach (var ev in Database.Instance.GetEvents(_game.Id))
        {
            var cb = new CheckBox
            {
                IsChecked = ev.Enabled,
                Content = ev.Name,
                Tag = ev,
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = (Brush)FindResource("B.Text"),
                Margin = new Thickness(0, 2, 0, 2)
            };
            cb.Checked += EvToggle_Changed;
            cb.Unchecked += EvToggle_Changed;
            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            panel.Children.Add(cb);
            if (!ruleKeys.Contains(ev.EventKey))
                panel.Children.Add(new TextBlock
                {
                    Text = "  · hotkey",
                    Style = (Style)FindResource("Muted"),
                    VerticalAlignment = VerticalAlignment.Center
                });
            EventList.Items.Add(new ListBoxItem { Content = panel, Tag = ev, Padding = new Thickness(4, 2, 4, 2) });
        }
        _building = false;
    }

    private void EvToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_building) return;
        var cb = sender as CheckBox;
        var ev = cb?.Tag as EventConfig;
        if (ev == null) return;
        ev.Enabled = cb.IsChecked == true;
        Database.Instance.SaveEvent(ev);
        App.Runtime?.Events?.Reload();
        if (_selected != null && _selected.Id == ev.Id)
        {
            _building = true;
            EnabledCheck.IsChecked = ev.Enabled;
            _building = false;
        }
        App.Runtime?.Notify($"{ev.Name}: {(ev.Enabled ? "aan" : "uit")}");
    }

    private void AllEvents_Click(object sender, RoutedEventArgs e)
    {
        if (_game == null) return;
        bool on = ReferenceEquals(sender, AllOnBtn);
        foreach (var item in EventList.Items)
            if (item is ListBoxItem li && li.Tag is EventConfig ev && ev.Enabled != on)
            {
                ev.Enabled = on;
                Database.Instance.SaveEvent(ev);
            }
        App.Runtime?.Events?.Reload();
        int? keepId = _selected?.Id;
        BuildEventList();
        if (keepId.HasValue) SelectEvent(keepId.Value);
        App.Runtime?.Notify(on ? "Alle events aan" : "Alle events uit");
    }

    private void EventList_Changed(object sender, SelectionChangedEventArgs e)
    {
        _selected = (EventList.SelectedItem as ListBoxItem)?.Tag as EventConfig;
        if (_selected == null)
        {
            DetailPanel.Visibility = Visibility.Collapsed;
            EmptyHint.Visibility = Visibility.Visible;
            return;
        }
        _building = true;
        KeyBox.Text = _selected.EventKey;
        NameBox.Text = _selected.Name;
        EnabledCheck.IsChecked = _selected.Enabled;
        PreBox.Text = ((int)_selected.PreSeconds).ToString();
        PostBox.Text = ((int)_selected.PostSeconds).ToString();
        CooldownBox.Text = ((int)_selected.CooldownSeconds).ToString();
        MinBox.Text = ((int)_selected.MinIntervalSeconds).ToString();
        StorageBox.Text = _selected.StoragePath;
        _building = false;
        DetailPanel.Visibility = Visibility.Visible;
        EmptyHint.Visibility = Visibility.Collapsed;
    }

    private void SaveEvent_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null || _game == null) return;
        _selected.Name = NameBox.Text.Trim().Length > 0 ? NameBox.Text.Trim() : _selected.EventKey;
        _selected.Enabled = EnabledCheck.IsChecked == true;
        _selected.PreSeconds = ParseD(PreBox.Text, _selected.PreSeconds);
        _selected.PostSeconds = ParseD(PostBox.Text, _selected.PostSeconds);
        _selected.CooldownSeconds = ParseD(CooldownBox.Text, _selected.CooldownSeconds);
        _selected.MinIntervalSeconds = ParseD(MinBox.Text, _selected.MinIntervalSeconds);
        _selected.StoragePath = StorageBox.Text.Trim();
        Database.Instance.SaveEvent(_selected);
        App.Runtime?.Events?.Reload();
        App.Runtime?.Notify("Event opgeslagen");
        int keepId = _selected.Id;
        LoadSelected();
        SelectEvent(keepId);
    }

    private void AddEvent_Click(object sender, RoutedEventArgs e)
    {
        if (_game == null) return;
        var key = NewEventKey.Text.Trim().ToLowerInvariant().Replace(" ", "_");
        var name = NewEventName.Text.Trim();
        if (key.Length == 0)
        {
            MessageBox.Show("Vul een event sleutel in (bijv. kill, goal, crash)");
            return;
        }
        if (name.Length == 0) name = key;
        Database.Instance.AddEvent(_game.Id, key, name, 30, 15, 10, 5);
        NewEventKey.Text = "";
        NewEventName.Text = "";
        LoadSelected();
        App.Runtime?.Events?.Reload();
        App.Runtime?.Notify($"Event '{key}' toegevoegd");
    }

    private void DeleteEvent_Click(object sender, RoutedEventArgs e)
    {
        if (_selected == null || _game == null) return;
        if (MessageBox.Show($"Event '{_selected.Name}' verwijderen?", "Verwijderen",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        Database.Instance.DeleteEvent(_selected.Id);
        LoadSelected();
        App.Runtime?.Events?.Reload();
    }

    private void SelectEvent(int id)
    {
        for (int i = 0; i < EventList.Items.Count; i++)
            if (EventList.Items[i] is ListBoxItem li && li.Tag is EventConfig ev && ev.Id == id)
            {
                EventList.SelectedIndex = i;
                return;
            }
    }

    // ------------------------------------------------------------------ rules
    private void BuildRuleRows()
    {
        RulesHost.Children.Clear();
        _rows.Clear();
        if (_game == null) return;
        var events = Database.Instance.GetEvents(_game.Id);
        foreach (var rule in Database.Instance.GetRules(_game.Id))
            RulesHost.Children.Add(BuildRow(rule, events));
        if (_rows.Count == 0)
            RulesHost.Children.Add(new TextBlock
            {
                Text = "Geen regels. Zonder regels wordt dit event alleen handmatig (hotkey) gedetecteerd.",
                Style = (Style)FindResource("Muted"),
                Margin = new Thickness(0, 4, 0, 0)
            });
    }

    private UIElement BuildRow(EventRule rule, List<EventConfig> events)
    {
        var grid = new Grid { Margin = new Thickness(0, 3, 0, 3) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(90) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(230) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });

        var source = new ComboBox { Style = (Style)FindResource("Combo"), FontSize = 12 };
        source.Items.Add(new Item("log", "log"));
        source.Items.Add(new Item("audio", "audio"));
        source.Items.Add(new Item("ocr", "ocr"));
        source.SelectedItem = source.Items.Cast<Item>().FirstOrDefault(i => (string)i.Value == rule.Source)
                              ?? source.Items[0];

        var key = new ComboBox { Style = (Style)FindResource("Combo"), FontSize = 12 };
        foreach (var ev in events) key.Items.Add(new Item(ev.EventKey, ev.EventKey));
        if (!events.Any(e => e.EventKey == rule.EventKey)) key.Items.Add(new Item(rule.EventKey, rule.EventKey));
        key.SelectedItem = key.Items.Cast<Item>().FirstOrDefault(i => (string)i.Value == rule.EventKey)
                           ?? key.Items[0];

        var path = new TextBox { Style = (Style)FindResource("Box"), FontSize = 12, Text = rule.Path,
            ToolTip = "log: pad naar logbestand · audio: kanaal- of procesnaam · ocr: leeg = hele scherm" };
        var pattern = new TextBox { Style = (Style)FindResource("Box"), FontSize = 12, Text = rule.Pattern,
            ToolTip = "Regex, bijv. .*eliminated.*" };
        var enabled = new CheckBox
        {
            IsChecked = rule.Enabled,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var del = new Button
        {
            Content = "x",
            Style = (Style)FindResource("BtnDanger"),
            Padding = new Thickness(8, 3, 8, 3),
            FontSize = 11
        };

        var row = new RuleRow { Rule = rule, Source = source, EventKey = key, Path = path, Pattern = pattern, Enabled = enabled };
        del.Click += (_, _) =>
        {
            if (rule.Id > 0) Database.Instance.DeleteRule(rule.Id);
            BuildRuleRows();
            App.Runtime?.Events?.Reload();
        };
        _rows.Add(row);

        Grid.SetColumn(source, 0);
        Grid.SetColumn(key, 1);
        Grid.SetColumn(path, 2);
        Grid.SetColumn(pattern, 3);
        Grid.SetColumn(enabled, 4);
        Grid.SetColumn(del, 5);
        grid.Children.Add(source);
        grid.Children.Add(key);
        grid.Children.Add(path);
        grid.Children.Add(pattern);
        grid.Children.Add(enabled);
        grid.Children.Add(del);
        return grid;
    }

    private void AddRule_Click(object sender, RoutedEventArgs e)
    {
        if (_game == null) return;
        var events = Database.Instance.GetEvents(_game.Id);
        string evKey = _selected?.EventKey ?? events.FirstOrDefault()?.EventKey ?? "manual";
        Database.Instance.AddRule(new EventRule
        {
            GameId = _game.Id,
            EventKey = evKey,
            Source = "log",
            Path = "",
            Pattern = ".*",
            Enabled = true
        });
        BuildRuleRows();
        App.Runtime?.Events?.Reload();
    }

    private void SaveRules_Click(object sender, RoutedEventArgs e)
    {
        foreach (var row in _rows)
        {
            row.Rule.Source = ((Item)row.Source.SelectedItem).Value as string ?? row.Rule.Source;
            row.Rule.EventKey = ((Item)row.EventKey.SelectedItem).Value as string ?? row.Rule.EventKey;
            row.Rule.Path = row.Path.Text;
            row.Rule.Pattern = row.Pattern.Text;
            row.Rule.Enabled = row.Enabled.IsChecked == true;
            if (row.Rule.Id > 0) Database.Instance.SaveRule(row.Rule);
            else row.Rule.Id = (int)Database.Instance.AddRule(row.Rule);
        }
        BuildRuleRows();
        App.Runtime?.Events?.Reload();
        App.Runtime?.Notify("Regels opgeslagen");
    }

    private static double ParseD(string text, double fallback)
        => double.TryParse(text, out var v) && v >= 0 ? v : fallback;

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
