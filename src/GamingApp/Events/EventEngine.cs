using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GamingApp.Audio;
using GamingApp.Detection;
using GamingApp.Models;
using GamingApp.Recorder;
using GamingApp.Services;

namespace GamingApp.Events;

/// <summary>
/// Manages the active detectors for the current game, validates signals against the
/// per event configuration (cooldown / minimum interval) and schedules automatic clips.
/// </summary>
public sealed class EventEngine : IDisposable
{
    private readonly GameDetector _detector;
    private readonly AudioEngine _audio;
    private readonly ClipService _clips;
    private readonly Func<bool> _autoClipsAllowed;
    private readonly List<IEventDetector> _active = new();
    private readonly Dictionary<string, DateTime> _lastSignal = new();
    private readonly Dictionary<string, DateTime> _lastClip = new();
    private readonly SemaphoreSlim _clipLock = new(1, 1);
    private readonly object _lock = new();
    private GameInfo _game;
    private List<EventConfig> _configs = new();

    public event Action<GameEventSignal> EventRaised;
    public event Action<ClipInfo> AutoClipCreated;
    public event Action<string> Log;
    public List<GameEventSignal> RecentEvents { get; } = new();
    public GameInfo CurrentGame => _game;

    /// <param name="autoClipsAllowed">
    /// Master switch voor automatische clips. Events blijven altijd in de activity-feed
    /// komen; zonder deze schakelaar wordt alleen het clippen zelf overgeslagen.
    /// </param>
    public EventEngine(GameDetector detector, AudioEngine audio, ClipService clips, Func<bool> autoClipsAllowed = null)
    {
        _detector = detector;
        _audio = audio;
        _clips = clips;
        _autoClipsAllowed = autoClipsAllowed;
        _clips.ClipCreated += c => { if (c.Source == "auto") AutoClipCreated?.Invoke(c); };
        _detector.GameChanged += OnGameChanged;
        OnGameChanged(_detector.Current);
    }

    private void OnGameChanged(GameInfo game)
    {
        lock (_lock)
        {
            StopDetectorsLocked();
            _game = game;
            _configs = game != null ? Database.Instance.GetEvents(game.Id) : new List<EventConfig>();
            if (game == null) return;
            var rules = Database.Instance.GetRules(game.Id).Where(r => r.Enabled).ToList();
            if (rules.Count == 0) return;

            var ctx = new DetectionContext
            {
                Game = game,
                Rules = rules,
                Audio = _audio,
                Emit = OnSignal,
                Log = m => Log?.Invoke(m)
            };
            foreach (var kind in rules.Select(r => r.Source).Distinct())
            {
                IEventDetector det = kind switch
                {
                    "log" => new LogFileDetector(),
                    "audio" => new AudioEventDetector(),
                    "ocr" => new OcrDetector(),
                    _ => null
                };
                if (det == null) continue;
                try
                {
                    det.Start(ctx);
                    _active.Add(det);
                }
                catch (Exception ex) { Log?.Invoke($"Detector {kind} fout: {ex.Message}"); }
            }
            Log?.Invoke($"Detectors gestart voor {game.Name}: {string.Join(", ", rules.Select(r => r.Source).Distinct())}");
        }
    }

    private void StopDetectorsLocked()
    {
        foreach (var d in _active)
        {
            try { d.Stop(); } catch { }
            try { d.Dispose(); } catch { }
        }
        _active.Clear();
    }

    private EventConfig FindConfig(int gameId, string eventKey)
        => _configs.FirstOrDefault(c => c.EventKey.Equals(eventKey, StringComparison.OrdinalIgnoreCase));

    public void OnSignal(EventSignal signal) => Raise(new GameEventSignal
    {
        GameName = _game?.Name ?? "Other",
        EventKey = signal.EventKey,
        EventName = FindConfig(_game?.Id ?? 0, signal.EventKey)?.Name ?? signal.EventKey,
        TimestampUtc = signal.TimestampUtc,
        Source = signal.Source,
        Detail = signal.Detail
    });

    /// <summary>Entry point for every event (detectors + manual hotkeys).</summary>
    public void Raise(GameEventSignal sig)
    {
        if (sig == null || string.IsNullOrEmpty(sig.EventKey)) return;
        var gameName = sig.GameName;
        if (string.IsNullOrEmpty(gameName)) gameName = _game?.Name ?? "Other";

        lock (_lock)
        {
            if (_configs.Count == 0) return;
            var cfg = FindConfig(_game?.Id ?? 0, sig.EventKey);
            if (cfg == null || !cfg.Enabled) return;

            string sigKey = $"{gameName}:{cfg.EventKey}";
            if (_lastSignal.TryGetValue(sigKey, out var last) &&
                (sig.TimestampUtc - last).TotalSeconds < cfg.CooldownSeconds) return;
            _lastSignal[sigKey] = sig.TimestampUtc;

            if (_lastClip.TryGetValue(sigKey, out var lastClip) &&
                (sig.TimestampUtc - lastClip).TotalSeconds < cfg.MinIntervalSeconds)
            {
                // signal registered but no new clip allowed yet
                AddRecent(sig, cfg, false);
                EventRaised?.Invoke(sig);
                return;
            }
            _lastClip[sigKey] = sig.TimestampUtc;
            AddRecent(sig, cfg, true);
            Log?.Invoke($"[EV] {cfg.EventKey} via {sig.Source} -> clip over {cfg.PreSeconds + cfg.PostSeconds:0}s ({sig.Detail})");
        }

        EventRaised?.Invoke(sig);
        bool gameAutoClips = _game?.AutoClipsEnabled != false;
        if (gameAutoClips && _autoClipsAllowed?.Invoke() != false) ScheduleClip(sig, gameName);
    }

    private void AddRecent(GameEventSignal sig, EventConfig cfg, bool willClip)
    {
        sig.EventName = cfg.Name;
        RecentEvents.Insert(0, sig);
        while (RecentEvents.Count > 30) RecentEvents.RemoveAt(RecentEvents.Count - 1);
    }

    private void ScheduleClip(GameEventSignal sig, string gameName)
    {
        var cfg = FindConfig(_game?.Id ?? 0, sig.EventKey);
        if (cfg == null) return;

        Task.Run(async () =>
        {
            try
            {
                double pre = cfg.PreSeconds;
                double post = cfg.PostSeconds;
                var settings = Database.Instance.LoadSettings();
                double maxWindow = Math.Max(10, settings.BufferMinutes * 60.0 - 10);
                if (pre + post > maxWindow)
                {
                    pre = Math.Max(5, maxWindow - post);
                    if (pre + post > maxWindow) post = Math.Max(2, maxWindow - pre);
                    Log?.Invoke($"Clipvenster ingekort tot {pre + post:0}s (buffer {settings.BufferMinutes} min)");
                }

                var end = sig.TimestampUtc.AddSeconds(post);
                var delay = end - DateTime.UtcNow;
                if (delay > TimeSpan.Zero)
                    await Task.Delay(delay);

                await _clipLock.WaitAsync();
                try
                {
                    var start = sig.TimestampUtc.AddSeconds(-pre);
                    var clip = _clips.CreateClip(start, DateTime.UtcNow, gameName, cfg.EventKey, cfg.Name,
                        "auto", cfg.StoragePath);
                    if (clip != null) Log?.Invoke($"Auto clip: {clip.FilePath}");
                }
                finally { _clipLock.Release(); }
            }
            catch (Exception ex) { Log?.Invoke("Auto clip fout: " + ex.Message); }
        });
    }

    public void TriggerManual(string eventKey, string detail = "")
    {
        Raise(new GameEventSignal
        {
            GameName = _game?.Name ?? "Other",
            EventKey = eventKey,
            Source = "manual",
            Detail = detail,
            TimestampUtc = DateTime.UtcNow
        });
    }

    public List<EventConfig> CurrentEvents => _configs;

    /// <summary>Re-applies configs and restarts detectors for the current game.</summary>
    public void Reload() => OnGameChanged(_game);

    public void Dispose()
    {
        lock (_lock) StopDetectorsLocked();
        _detector.GameChanged -= OnGameChanged;
    }
}
