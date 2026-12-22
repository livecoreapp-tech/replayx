using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using GamingApp.Hotkeys;
using GamingApp.Models;
using GamingApp.Services;

namespace GamingApp.Pages;

public partial class HotkeysPage : UserControl, IAppPage
{
    private sealed class Row
    {
        public HotkeyConfig Cfg;
        public ComboBox Action;
        public TextBox Name;
        public TextBox Combo;
        public CheckBox Enabled;
        public TextBlock Status;
        public Button Delete;
    }

    private readonly List<Row> _rows = new();

    public HotkeysPage()
    {
        InitializeComponent();
        Loaded += (_, _) => Load();
    }

    public void OnActivated() => Load();
    public void OnRefresh() => Load();

    private void Load()
    {
        HotkeyHost.Children.Clear();
        _rows.Clear();

        var actions = new List<string> { "clip", "record_toggle", "mute_mic" };
        try
        {
            foreach (var g in Database.Instance.GetGames())
            foreach (var ev in Database.Instance.GetEvents(g.Id))
            {
                var a = "event:" + ev.EventKey;
                if (!actions.Contains(a, StringComparer.OrdinalIgnoreCase)) actions.Add(a);
            }
        }
        catch { }

        try
        {
            foreach (var hk in Database.Instance.GetHotkeys())
                HotkeyHost.Children.Add(BuildRow(hk, actions));
        }
        catch (Exception ex) { App.Log("HOTKEYS", ex.ToString()); }

        if (_rows.Count == 0)
            HotkeyHost.Children.Add(new TextBlock
            {
                Text = "Geen hotkeys. Klik op Toevoegen.",
                Style = (Style)FindResource("Muted")
            });
    }

    private UIElement BuildRow(HotkeyConfig cfg, List<string> actions)
    {
        var grid = new Grid { Margin = new Thickness(0, 3, 0, 3) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(180) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(50) });

        var action = new ComboBox { Style = (Style)FindResource("Combo"), FontSize = 12, IsEditable = true };
        foreach (var a in actions) action.Items.Add(a);
        action.Text = cfg.Action;

        var name = new TextBox { Style = (Style)FindResource("Box"), FontSize = 12, Text = cfg.Name };
        var combo = new TextBox { Style = (Style)FindResource("Box"), FontSize = 13, Text = cfg.Combo,
            FontWeight = FontWeights.SemiBold };
        var enabled = new CheckBox
        {
            IsChecked = cfg.Enabled,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var status = new TextBlock
        {
            Text = "",
            Style = (Style)FindResource("Muted"),
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 11
        };
        var del = new Button
        {
            Content = "x",
            Style = (Style)FindResource("BtnDanger"),
            Padding = new Thickness(8, 3, 8, 3),
            FontSize = 11
        };

        var row = new Row { Cfg = cfg, Action = action, Name = name, Combo = combo, Enabled = enabled, Status = status, Delete = del };

        del.Click += (_, _) =>
        {
            if (cfg.Id > 0) Database.Instance.DeleteHotkey(cfg.Id);
            HotkeyHost.Children.Remove(grid);
            _rows.Remove(row);
            if (_rows.Count == 0) Load();
        };

        _rows.Add(row);
        Grid.SetColumn(action, 0);
        Grid.SetColumn(name, 1);
        Grid.SetColumn(combo, 2);
        Grid.SetColumn(enabled, 3);
        Grid.SetColumn(status, 4);
        Grid.SetColumn(del, 5);
        grid.Children.Add(action);
        grid.Children.Add(name);
        grid.Children.Add(combo);
        grid.Children.Add(enabled);
        grid.Children.Add(status);
        grid.Children.Add(del);
        return grid;
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        if (_rows.Count == 0) Load();
        HotkeyHost.Children.Add(BuildRow(new HotkeyConfig
        {
            Action = "clip",
            Name = "Nieuwe actie",
            Combo = "",
            Enabled = true
        }, new List<string> { "clip", "record_toggle", "mute_mic" }));
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var seen = new Dictionary<string, Row>(StringComparer.OrdinalIgnoreCase);
        int saved = 0;

        foreach (var row in _rows)
        {
            row.Cfg.Action = (row.Action.Text ?? "").Trim();
            row.Cfg.Name = (row.Name.Text ?? "").Trim();
            row.Cfg.Combo = HotkeyManager.Normalize(row.Combo.Text ?? "");
            row.Cfg.Enabled = row.Enabled.IsChecked == true;

            if (row.Cfg.Action.Length == 0)
            {
                row.Status.Text = "Actie ontbreekt";
                row.Status.Foreground = (Brush)FindResource("B.Danger");
                continue;
            }
            if (row.Cfg.Combo.Length == 0)
            {
                row.Status.Text = "Geen combinatie ingevuld";
                row.Status.Foreground = (Brush)FindResource("B.Muted");
                continue;
            }
            if (!HotkeyManager.TryParse(row.Cfg.Combo, out _, out _))
            {
                row.Status.Text = $"Ongeldige combinatie: {row.Cfg.Combo}";
                row.Status.Foreground = (Brush)FindResource("B.Danger");
                continue;
            }
            if (row.Cfg.Enabled && seen.TryGetValue(row.Cfg.Combo, out var other))
            {
                row.Status.Text = $"Conflicteert met {other.Cfg.Name}";
                row.Status.Foreground = (Brush)FindResource("B.Warn");
                other.Status.Text = $"Conflicteert met {row.Cfg.Name}";
                other.Status.Foreground = (Brush)FindResource("B.Warn");
                continue;
            }

            try
            {
                Database.Instance.SaveHotkey(row.Cfg);
                seen[row.Cfg.Combo] = row;
                row.Status.Text = "Opgeslagen en actief";
                row.Status.Foreground = (Brush)FindResource("B.Accent2");
                saved++;
            }
            catch (Exception ex)
            {
                row.Status.Text = "Fout: " + ex.Message;
                row.Status.Foreground = (Brush)FindResource("B.Danger");
            }
        }

        App.Runtime?.ReloadHotkeys();
        App.Runtime?.Notify($"{saved} hotkey(s) toegepast");
    }
}
