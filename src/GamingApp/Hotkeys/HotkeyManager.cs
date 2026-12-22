using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using GamingApp.Models;

namespace GamingApp.Hotkeys;

public sealed class HotkeyManager : IDisposable
{
    private const int WmHotkey = 0x0312;
    private const uint ModAlt = 0x1;
    private const uint ModControl = 0x2;
    private const uint ModShift = 0x4;
    private const uint ModWin = 0x8;
    private const uint ModNoRepeat = 0x4000;

    private HwndSource _source;
    private readonly Dictionary<int, HotkeyConfig> _byId = new();
    private readonly List<int> _registered = new();
    private int _nextId = 100;

    public event Action<HotkeyConfig> Triggered;
    public bool Available => _source != null;
    public IReadOnlyDictionary<int, HotkeyConfig> Registered => _byId;

    public HotkeyManager()
    {
        try
        {
            var p = new HwndSourceParameters("GamingAppHotkeyWindow")
            {
                Width = 0,
                Height = 0,
                WindowStyle = unchecked((int)0x80000000), // WS_POPUP
                ParentWindow = IntPtr.Zero
            };
            _source = new HwndSource(p);
            _source.AddHook(WndProc);
        }
        catch
        {
            _source = null;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey)
        {
            int id = wParam.ToInt32();
            if (_byId.TryGetValue(id, out var cfg))
            {
                handled = true;
                Triggered?.Invoke(cfg);
            }
        }
        return IntPtr.Zero;
    }

    public static bool TryParse(string combo, out uint modifiers, out uint virtualKey)
    {
        modifiers = 0;
        virtualKey = 0;
        if (string.IsNullOrWhiteSpace(combo)) return false;
        var parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return false;

        for (int i = 0; i < parts.Length - 1; i++)
        {
            switch (parts[i].ToLowerInvariant())
            {
                case "ctrl": case "control": modifiers |= ModControl; break;
                case "alt": modifiers |= ModAlt; break;
                case "shift": modifiers |= ModShift; break;
                case "win": case "windows": case "meta": modifiers |= ModWin; break;
                default: return false;
            }
        }

        var keyPart = parts[^1];
        if (keyPart.Equals("ctrl", StringComparison.OrdinalIgnoreCase) ||
            keyPart.Equals("control", StringComparison.OrdinalIgnoreCase) ||
            keyPart.Equals("alt", StringComparison.OrdinalIgnoreCase) ||
            keyPart.Equals("shift", StringComparison.OrdinalIgnoreCase) ||
            keyPart.Equals("win", StringComparison.OrdinalIgnoreCase))
            return false;

        if (!Enum.TryParse(keyPart, true, out Key key) || key == Key.None) return false;
        virtualKey = (uint)KeyInterop.VirtualKeyFromKey(key);
        return virtualKey != 0;
    }

    public static string Normalize(string combo)
    {
        if (!TryParse(combo, out var mods, out var vk)) return combo;
        var parts = new List<string>();
        if ((mods & ModControl) != 0) parts.Add("Ctrl");
        if ((mods & ModAlt) != 0) parts.Add("Alt");
        if ((mods & ModShift) != 0) parts.Add("Shift");
        if ((mods & ModWin) != 0) parts.Add("Win");
        parts.Add(KeyInterop.KeyFromVirtualKey((int)vk).ToString());
        return string.Join("+", parts);
    }

    public void Apply(IEnumerable<HotkeyConfig> configs)
    {
        if (_source == null)
        {
            App.Log("HK", "geen HwndSource - hotkeys niet actief");
            return;
        }
        UnregisterAll();
        foreach (var cfg in configs.Where(c => c.Enabled && !string.IsNullOrWhiteSpace(c.Combo)))
        {
            if (!TryParse(cfg.Combo, out var mods, out var vk))
            {
                cfg.Conflict = true;
                App.Log("HK", $"ongeldige combo: '{cfg.Combo}' ({cfg.Action})");
                continue;
            }
            int id = _nextId++;
            bool ok = RegisterHotKey(_source.Handle, id, mods | ModNoRepeat, vk);
            cfg.Conflict = !ok;
            if (ok)
            {
                _byId[id] = cfg;
                _registered.Add(id);
            }
            else App.Log("HK", $"registratie mislukt (al in gebruik?): {cfg.Combo} ({cfg.Action})");
        }
        App.Log("HK", $"Apply: {_registered.Count} hotkeys actief");
    }

    public void UnregisterAll()
    {
        if (_source == null) return;
        foreach (var id in _registered)
            UnregisterHotKey(_source.Handle, id);
        _registered.Clear();
        _byId.Clear();
    }

    public void Dispose()
    {
        UnregisterAll();
        try
        {
            _source?.RemoveHook(WndProc);
            _source?.Dispose();
        }
        catch { }
        _source = null;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
