using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using GamingApp.Models;
using GamingApp.Services;

namespace GamingApp.Detection;

public sealed class GameDetector : IDisposable
{
    private readonly object _lock = new();
    private Thread _thread;
    private volatile bool _run;
    private GameInfo _current;
    private GameInfo _manual;
    private int _pid;
    private string _windowTitle = "";
    private readonly Dictionary<string, (int GameId, int Priority)> _exeMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, GameInfo> _games = new();

    public event Action<GameInfo> GameChanged;
    public bool ManualOverride => _manual != null;
    public GameInfo Current => _manual ?? _current;
    public int CurrentProcessId => _pid;
    public string WindowTitle => _windowTitle;
    public IntPtr WindowHandle { get; private set; }

    public GameDetector() => Reload();

    public void Reload()
    {
        var games = Database.Instance.GetGames();
        var execs = Database.Instance.GetExecutables();
        lock (_lock)
        {
            _games.Clear();
            _exeMap.Clear();
            foreach (var g in games)
            {
                _games[g.Id] = g;
                if (!g.Enabled) continue;
                foreach (var e in execs.Where(x => x.GameId == g.Id))
                {
                    if (!_exeMap.TryGetValue(e.ExeName, out var existing) || g.Priority > existing.Priority)
                        _exeMap[e.ExeName] = (g.Id, g.Priority);
                }
            }
        }
        RaiseIfChanged();
    }

    public void SetManual(GameInfo game)
    {
        _manual = game;
        RaiseIfChanged();
    }

    public void Start()
    {
        if (_run) return;
        _run = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "game-detect" };
        _thread.Start();
    }

    private void Loop()
    {
        while (_run)
        {
            try { Poll(); } catch { }
            Thread.Sleep(2000);
        }
    }

    private void Poll()
    {
        var matches = new List<(int GameId, int Priority, int Pid, string Exe)>();
        Process[] procs;
        try { procs = Process.GetProcesses(); }
        catch { return; }

        foreach (var p in procs)
        {
            try
            {
                string exe;
                try { exe = p.ProcessName; } catch { p.Dispose(); continue; }
                if (!_exeMap.ContainsKey(exe) && !_exeMap.ContainsKey(exe + ".exe")) { p.Dispose(); continue; }
                var key = _exeMap.ContainsKey(exe) ? exe : exe + ".exe";
                var info = _exeMap[key];
                matches.Add((info.GameId, info.Priority, p.Id, exe));
                p.Dispose();
            }
            catch { try { p.Dispose(); } catch { } }
        }

        GameInfo best = null;
        int bestPid = 0;
        string title = "";
        IntPtr hwnd = IntPtr.Zero;
        if (matches.Count > 0)
        {
            var top = matches.OrderByDescending(m => m.Priority).ThenBy(m => m.Pid).First();
            lock (_lock) _games.TryGetValue(top.GameId, out best);
            bestPid = top.Pid;
            try
            {
                using var proc = Process.GetProcessById(top.Pid);
                title = proc.MainWindowTitle ?? "";
                hwnd = proc.MainWindowHandle;
            }
            catch { }
        }

        bool changed;
        lock (_lock)
        {
            changed = !Equals(best?.Id, _current?.Id) || bestPid != _pid;
            _current = best;
            _pid = bestPid;
            _windowTitle = title;
            WindowHandle = hwnd;
        }
        if (changed) RaiseIfChanged();
    }

    private void RaiseIfChanged()
    {
        var cur = Current;
        GameChanged?.Invoke(cur);
    }

    public void Dispose()
    {
        _run = false;
        var t = _thread;
        if (t is { IsAlive: true }) t.Join(1000);
    }
}
