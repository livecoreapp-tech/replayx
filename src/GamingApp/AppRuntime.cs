using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;
using GamingApp.Audio;
using GamingApp.Detection;
using GamingApp.Events;
using GamingApp.Hotkeys;
using GamingApp.Models;
using GamingApp.Recorder;
using GamingApp.Services;
using GamingApp.Services.Editor;

namespace GamingApp;

/// <summary>Composition root: builds and owns all long lived services.</summary>
public sealed class AppRuntime : IRecorderEnvironment
{
    public Database Db { get; private set; }
    public ApiClient Api { get; private set; }
    public ServerSync Sync { get; private set; }
    public AppSettings Settings { get; private set; }
    public AudioEngine Audio { get; private set; }
    public GameDetector Detector { get; private set; }
    public RecorderService Recorder { get; private set; }
    public AudioRingRecorder AudioRecorder { get; private set; }
    public ClipService Clips { get; private set; }
    public EventEngine Events { get; private set; }
    public HotkeyManager Hotkeys { get; private set; }
    public UpdateService Updates { get; private set; }
    public PresentMonService Fps { get; private set; }
    public SystemInfoService SystemInfo { get; private set; }

    /// <summary>Game waarvoor nu een sessie loopt; null als er geen sessie actief is.</summary>
    public GameInfo SessionGame { get { lock (_sessionLock) return _sessionGame; } }

    /// <summary>Starttijd van de huidige gamesessie (UTC).</summary>
    public DateTime SessionStartUtc { get { lock (_sessionLock) return _sessionStartUtc; } }

    /// <summary>Executable waarop de FPS-meting nu is gericht (leeg als er geen game actief is).</summary>
    public string ActiveExecutable => _fpsTargetExecutable;
    private FpsHudWindow FpsHud { get; set; }
    private BallFollowPreviewWindow _ballPreview;
    private DispatcherTimer _fpsOverlayTimer;
    private string _fpsTargetExecutable = "";

    public event Action<string> Notification;
    public event Action StateChanged;

    private bool _initialized;
    private GameInfo _sessionGame;
    private DateTime _sessionStartUtc;
    private Pages.ClipsReviewWindow _reviewWnd;
    private readonly object _sessionLock = new();
    private readonly object _captureLock = new();
    private bool _audioCaptureActive;
    private int _fpsTargetPid;
    private System.Threading.Timer _retentionTimer;
    private System.Threading.Timer _updateTimer;
    private int _updateCheckRunning;
    private int _updateInstalling;
    private int _lastUpdateStep = -1;
    private float[] _clipPcm;

    /// <summary>Voert iets uit op de UI-thread (voor vensters die vanuit services komen).</summary>
    private void OnUi(Action a)
    {
        try
        {
            var d = System.Windows.Application.Current?.Dispatcher;
            if (d == null || d.CheckAccess()) a();
            else d.InvokeAsync(a);
        }
        catch { }
    }

    /// <summary>Bal-volgen preview: alleen zichtbaar tijdens het opnemen van Rocket League.</summary>
    private void UpdateBallPreview()
    {
        try
        {
            if (_ballPreview == null) return;
            bool want = Recorder != null && Recorder.IsRecording &&
                        BallFollow.IsFollowedGame(Detector?.Current?.Name);
            if (want) _ballPreview.ShowPreview(Recorder.LiveCaptureInput());
            else _ballPreview.HidePreview();
        }
        catch (Exception ex) { App.Log("REC", "bal-preview: " + ex.Message); }
    }

    public void Initialize()
    {
        if (_initialized) return;
        _initialized = true;

        AppPaths.Ensure();
        Db = Database.Instance;
        Settings = Db.LoadSettings();
        Fps = new PresentMonService();
        SystemInfo = new SystemInfoService();
        SystemInfo.Start();
        FpsHud = new FpsHudWindow();
        _fpsOverlayTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _fpsOverlayTimer.Tick += (_, _) => TickFpsOverlay();

        Api = new ApiClient
        {
            BaseUrl = Settings.ServerUrl,
            Token = Settings.ServerToken
        };

        // API client for GitHub version checks (public repo)
        var githubApi = new ApiClient
        {
            BaseUrl = "https://api.github.com", // base for absolute URLs; not used directly
            Token = "" // optional – public repos don't require auth for reading releases
        };
        Updates = new UpdateService(githubApi);
        Sync = new ServerSync(Api, () => Settings);

        Audio = new AudioEngine();
        Audio.EngineLog += m => { App.Log("AUD", m); Notify(m); };

        Detector = new GameDetector();
        Detector.GameChanged += OnGameChanged;

        Recorder = new RecorderService(this);
        Recorder.StatusChanged += _ => StateChanged?.Invoke();
        AudioRecorder = new AudioRingRecorder();

        Clips = new ClipService(Recorder, AudioRecorder, this);
        Clips.ClipCreated += c =>
        {
            string kind = c.Source == "manual" ? "CLIP OPGESLAGEN" : "AUTOMATISCHE CLIP";
            Notify($"{kind}: {c.Title}");
            PlayClipSound();
            if (Settings.SyncToServer) _ = Sync.PushClipAsync(c);
            StateChanged?.Invoke();
        };

        // Bal volgen: live preview tijdens het opnemen (alleen Rocket League).
        _ballPreview = new BallFollowPreviewWindow();
        Recorder.RecordingChanged += _ => OnUi(UpdateBallPreview);
        Detector.GameChanged += _ => OnUi(UpdateBallPreview);

        _ = Task.Run(() =>
        {
            try
            {
                _clipPcm = ClipSound.Load();
                if (_clipPcm != null && _clipPcm.Length > 0) Audio.SetSoundClip(_clipPcm);
            }
            catch { }
        });

        Events = new EventEngine(Detector, Audio, Clips, () => Settings?.AutoClipsEnabled ?? true);
        Events.Log += m => App.Log("EV", m);
        Events.AutoClipCreated += _ => StateChanged?.Invoke();

        Hotkeys = new HotkeyManager();
        Hotkeys.Triggered += OnHotkey;

        ReloadHotkeys();
        StartCore();
    }

    /// <summary>Plays the clip notification sound through the mixer's "Clip geluid" channel.</summary>
    public void PlayClipSound()
    {
        try { if (_clipPcm != null) Audio.PlayClipSound(); }
        catch (Exception ex) { App.Log("SND", ex.Message); }
    }

    // ------------------------------------------------------- game session popup
    private void OnGameChanged(GameInfo game)
    {
        List<ClipInfo> finished = null;
        lock (_sessionLock)
        {
            if (game == null)
            {
                if (_sessionGame != null) finished = DrainSessionLocked();
            }
            else if (_sessionGame == null || _sessionGame.Id != game.Id)
            {
                if (_sessionGame != null) finished = DrainSessionLocked();
                _sessionGame = game;
                _sessionStartUtc = DateTime.UtcNow;
            }
        }
        SetGameAudioBufferActive(game != null);
        if (game == null)
        {
            if (Recorder?.WantRecording == true) StopRecording();
        }
        else if (Settings?.AutoRecordOnStart == true &&
                 game.AutoRecordEnabled &&
                 Recorder?.WantRecording != true)
        {
            StartRecording();
        }
        else if (game != null && !game.AutoRecordEnabled)
        {
            // Per-game opname-uit schakelt automatisch opnemen uit; bestaande opname wordt gestopt.
            if (Recorder?.WantRecording == true) StopRecording();
        }

        StateChanged?.Invoke();
        if (finished != null && finished.Count > 0)
            ShowReview(finished, finished[0].GameName);
    }

    private void TickFpsOverlay()
    {
        if (Settings?.FpsOverlayEnabled != true || Detector?.Current == null)
        {
            StopFpsOverlaySession();
            return;
        }

        int pid = Detector.CurrentProcessId;
        IntPtr hwnd = Detector.WindowHandle;
        if (pid <= 0 || hwnd == IntPtr.Zero || FpsHudWindow.ForegroundProcessId() != (uint)pid)
        {
            StopFpsOverlaySession();
            return;
        }

        string executable;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            executable = process.ProcessName + ".exe";
        }
        catch
        {
            StopFpsOverlaySession();
            return;
        }

        if (_fpsTargetPid != pid || !string.Equals(_fpsTargetExecutable, executable, StringComparison.OrdinalIgnoreCase))
        {
            Fps.Stop();
            _fpsTargetPid = pid;
            _fpsTargetExecutable = executable;
            Fps.Start();
        }

        FpsHud.Configure(Settings.FpsOverlayStyle, Settings.FpsOverlayPosition,
            Settings.FpsOverlayBackground, Settings.FpsOverlayShowCpu,
            Settings.FpsOverlayShowGpu, Settings.FpsOverlayShowRam);
        FpsHud.UpdateMetrics(SystemInfo?.CpuPercent, SystemInfo?.GpuPercent, SystemInfo?.RamPercent);
        var fps = Fps.GetFps(executable);
        if (fps.HasValue) FpsHud.ShowFps(fps.Value, hwnd);
        else FpsHud.HideHud();
    }

    private void StopFpsOverlaySession()
    {
        FpsHud?.HideHud();
        if (_fpsTargetPid == 0) return;
        Fps.Stop();
        _fpsTargetPid = 0;
        _fpsTargetExecutable = "";
    }

    private void SetGameAudioBufferActive(bool active)
    {
        lock (_captureLock)
        {
            if (_audioCaptureActive == active) return;
            if (active)
            {
                try
                {
                    Audio.Start();
                    if (Settings.ShareEnabled && Settings.ShareDeviceId.Length > 0)
                    {
                        if (!Audio.SetShare(true, Settings.ShareDeviceId)) AutoEnableShare();
                    }
                    else if (!Settings.ShareConfigured)
                    {
                        AutoEnableShare();
                    }
                    AudioRecorder.Start(10, new RecordingSettings { BufferMinutes = Settings.BufferMinutes });
                    Audio.RecordingTap += AudioRecorder.OnTap;
                    _audioCaptureActive = true;
                }
                catch (Exception ex) { App.Log("REC", "game audio start: " + ex.Message); }
            }
            else
            {
                try { Audio.RecordingTap -= AudioRecorder.OnTap; } catch { }
                try { AudioRecorder.Stop(); } catch { }
                try { Audio.Stop(); } catch { }
                _audioCaptureActive = false;
            }
        }
    }

    private List<ClipInfo> DrainSessionLocked()
    {
        var start = _sessionStartUtc;
        var name = _sessionGame?.Name ?? "";
        _sessionGame = null;
        try
        {
            return Db.GetClips()
                .Where(c => c.CreatedUtc >= start.AddSeconds(-3) &&
                            (name.Length == 0 || c.GameName == name))
                .OrderBy(c => c.CreatedUtc)
                .ToList();
        }
        catch { return new List<ClipInfo>(); }
    }

    private void ShowReview(List<ClipInfo> clips, string gameName)
    {
        try
        {
            var app = System.Windows.Application.Current;
            if (app == null) return;
            var summary = BuildMatchSummary(clips, gameName);
            app.Dispatcher.Invoke(() =>
            {
                try
                {
                    if (_reviewWnd != null)
                    {
                        try { _reviewWnd.Close(); } catch { }
                        _reviewWnd = null;
                    }
                    _reviewWnd = new Pages.ClipsReviewWindow(clips, gameName, c =>
                    {
                        Clips.DeleteClip(c);
                        StateChanged?.Invoke();
                    }, summary);
                    _reviewWnd.Closed += (_, _) => _reviewWnd = null;
                    _reviewWnd.Show();
                    _reviewWnd.Activate();
                }
                catch (Exception ex) { App.Log("APP", "review popup: " + ex.ToString()); }
            });
        }
        catch { }
    }

    private MatchSummary BuildMatchSummary(List<ClipInfo> clips, string gameName)
    {
        var recent = Events?.RecentEvents ?? new List<GameEventSignal>();
        var end = clips.Count > 0 ? clips.Max(c => c.CreatedUtc) : DateTime.UtcNow;
        var start = clips.Count > 0 ? clips.Min(c => c.CreatedUtc) : _sessionStartUtc;
        if (start == default) start = end.AddMinutes(-15);

        var summary = new MatchSummary
        {
            GameName = gameName,
            StartUtc = start,
            EndUtc = end,
            ClipCount = clips.Count
        };

        var sessionEvents = recent.Where(e => e.TimestampUtc >= start.AddSeconds(-3)
                                           && e.TimestampUtc <= end.AddSeconds(3)).ToList();
        bool victory = sessionEvents.Any(e => e.EventKey is "victory" or "win" or "win_match" or "match_win");
        summary.Result = victory ? "WIN / GEVICTORIEERD" : "MATCH AFGELOPEN";
        summary.ResultDetail = victory
            ? "Uitkomst gedetecteerd via een actieve game-eventregel"
            : "Geen win/loss-uitkomst gedetecteerd";

        // Tel alleen echte event-activiteit uit detectoren; geen scores worden verzonnen.
        var keys = sessionEvents
            .Where(e => !string.IsNullOrWhiteSpace(e.EventKey))
            .GroupBy(e => e.EventKey, StringComparer.OrdinalIgnoreCase)
            .Select(g => new { Key = g.Key, Count = g.Count() })
            .ToList();

        string gn = gameName.ToLowerInvariant();
        if (gn.Contains("rocket"))
        {
            AddMatchStat(summary, keys, "goal", "GOALS");
            AddMatchStat(summary, keys, "assist", "ASSISTS");
            AddMatchStat(summary, keys, "save", "REDDEEN");
            AddMatchStat(summary, keys, "demo", "DEMOLITIONS");
        }
        else if (gn.Contains("fortnite") || gn.Contains("warzone") || gn.Contains("battle royale"))
        {
            AddMatchStat(summary, keys, "kill", "ELIMINATIONS");
            AddMatchStat(summary, keys, "death", "FALLEN");
            AddMatchStat(summary, keys, "knock", "KNOCKS");
            AddMatchStat(summary, keys, "victory", "VICTORIES");
        }
        else
        {
            foreach (var k in keys.Take(6))
                AddMatchStat(summary, k.Key, k.Key.Replace('_', ' ').ToUpperInvariant(), k.Count);
        }

        return summary;
    }

    private static void AddMatchStat(MatchSummary summary, IEnumerable<dynamic> keys, string key, string label)
    {
        int value = 0;
        foreach (dynamic k in keys)
            if (string.Equals((string)k.Key, key, StringComparison.OrdinalIgnoreCase)) { value = (int)k.Count; break; }
        summary.Stats.Add(new MatchStat { Key = key, Label = label, Value = value });
    }

    private static void AddMatchStat(MatchSummary summary, string key, string label, int value)
    {
        summary.Stats.Add(new MatchStat { Key = key, Label = label, Value = value });
    }

    // -------------------------------------------------------------- retention
    private static double UnitMinutes(string unit) => unit switch
    {
        "minuten" => 1,
        "uren" => 60,
        "weken" => 10080,
        "maanden" => 43832,
        "jaren" => 525960,
        _ => 1440
    };

    /// <summary>Deletes non favorite clips older than the configured retention window.</summary>
    public int CleanupOldClips()
    {
        int amount = Settings.ClipRetentionAmount;
        if (amount <= 0) return 0;
        var cutoff = DateTime.UtcNow.AddMinutes(-amount * UnitMinutes(Settings.ClipRetentionUnit));
        int removed = 0;
        foreach (var c in Db.GetClips())
        {
            if (c.Favorite || c.CreatedUtc >= cutoff) continue;
            try { Clips.DeleteClip(c); removed++; }
            catch { }
        }
        if (removed > 0)
        {
            Notify($"{removed} oude clip(s) automatisch opgeruimd");
            StateChanged?.Invoke();
        }
        return removed;
    }

    public void ReloadHotkeys()
    {
        try { Hotkeys.Apply(Db.GetHotkeys()); }
        catch (Exception ex) { Notify("Hotkey fout: " + ex.Message); }
    }

    private void StartCore()
    {
        App.Log("APP", $"StartCore autoRecord={Settings.AutoRecordOnStart} buffer={Settings.BufferMinutes} capture={Settings.CaptureMode} encoder={Settings.Encoder}");
        // Start lightweight game detection first; audio/video capture is lazy-started per game.
        Detector.Start();
        _fpsOverlayTimer.Start();

        // Recording (video and audio ring buffer) is activated only after a game is detected.
        // This avoids continuously buffering desktop/microphone audio while idle.

        _retentionTimer = new System.Threading.Timer(_ =>
        {
            try { CleanupOldClips(); }
            catch (Exception ex) { App.Log("RET", ex.Message); }
        }, null, 60_000, 3_600_000);

        if (Settings.AutoCheckUpdates)
        {
            _ = Task.Run(() => CheckForUpdatesAndMaybeInstallAsync());
            // Periodieke controle: elke 4 uur (alleen als "automatisch controleren" aanstaat).
            _updateTimer = new System.Threading.Timer(
                _ => _ = Task.Run(() => CheckForUpdatesAndMaybeInstallAsync()),
                null, TimeSpan.FromHours(4), TimeSpan.FromHours(4));
        }

        if (Settings.SyncToServer)
        {
            _ = Task.Run(async () =>
            {
                await Sync.PushSettingsAsync();
                await Sync.PushHealthAsync(Recorder.IsRecording, Detector.Current?.Name ?? "", Database.Instance.GetClips().Count);
            });
        }
    }

    /// <summary>Controleert GitHub op een nieuwere versie en installeert die automatisch.
    /// Uitgesteld tijdens opname of een bezige clip; het pakket wordt gecontroleerd met SHA-256.</summary>
    private async Task CheckForUpdatesAndMaybeInstallAsync()
    {
        if (System.Threading.Interlocked.CompareExchange(ref _updateCheckRunning, 1, 0) != 0) return;
        try
        {
            var info = await Updates.CheckAsync();
            if (info == null || !Updates.UpdateAvailable || Updates.Latest == null) return;

            App.Log("UPT", $"update {info.Version} beschikbaar (huidig {Updates.CurrentVersion})");

            if (!Settings.AutoInstallUpdates)
            {
                Notify($"Update {info.Version} beschikbaar - installeer via de Updates-pagina");
                return;
            }

            if (Recorder.IsRecording || Clips.IsBusy)
            {
                App.Log("UPT", "auto-install overgeslagen: opname of clip bezig");
                return;
            }

            // Laat de app eerst openen en het opstarten afronden.
            await Task.Delay(TimeSpan.FromSeconds(45));
            if (Recorder.IsRecording || Clips.IsBusy) return;
            if (!Updates.UpdateAvailable || Updates.Latest == null) return;

            if (System.Threading.Interlocked.CompareExchange(ref _updateInstalling, 1, 0) != 0) return;
            try
            {
                string version = Updates.Latest.Version;
                Notify($"Update {version} wordt gedownload...");
                var dir = await Updates.DownloadAsync(new Progress<double>(p =>
                {
                    int step = (int)(p / 25);
                    if (step != _lastUpdateStep) { _lastUpdateStep = step; App.Log("UPT", $"download {p:0}%"); }
                }));
                App.Log("UPT", "update-pakket klaar: " + dir);

                if (Recorder.IsRecording || Clips.IsBusy)
                {
                    App.Log("UPT", "auto-install afgebroken: opname of clip gestart");
                    return;
                }

                Notify($"Update {version} wordt geinstalleerd - REPLAYX herstart...");
                Updates.InstallAndRestart(dir, () =>
                    System.Windows.Application.Current?.Dispatcher.Invoke(() =>
                        System.Windows.Application.Current.Shutdown()));
            }
            catch (Exception ex)
            {
                App.Log("UPT", "auto-install fout: " + ex.Message);
                Notify("Update installeren mislukt: " + ex.Message);
            }
            finally { System.Threading.Interlocked.Exchange(ref _updateInstalling, 0); }
        }
        catch (Exception ex)
        {
            App.Log("UPT", "update-check fout: " + ex.Message);
        }
        finally { System.Threading.Interlocked.Exchange(ref _updateCheckRunning, 0); }
    }

    /// <summary>Zet delen automatisch aan op een gevonden virtueel apparaat (bv. VB-CABLE).
    /// Probeert meerdere kabelkandidaten totdat er een opent.</summary>
    private void AutoEnableShare()
    {
        try
        {
            var rends = DeviceList.GetRenderDevices();
            var cands = rends
                .Where(d => d.Name.Contains("cable", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(d => d.Name.Contains("in", StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (cands.Count == 0)
                cands = rends.Where(d => d.Name.Contains("virtual", StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var d in cands)
            {
                if (!Audio.SetShare(true, d.Id)) continue;
                Settings.ShareEnabled = true;
                Settings.ShareDeviceId = d.Id;
                Db.SaveSettings(Settings);
                App.Log("SHARE", $"automatisch actief -> {d.Name}");
                Notify($"REPLAYX deelt nu naar {d.Name}");
                return;
            }
            App.Log("SHARE", cands.Count == 0
                ? "geen virtueel apparaat gevonden, delen blijft uit"
                : "geen kabel-apparaat te openen, delen blijft uit");
        }
        catch (Exception ex) { App.Log("SHARE", ex.Message); }
    }

    /// <summary>Deelt de REPLAYX-mix naar een (virtueel) uitvoerapparaat en bewaart de keuze.</summary>
    public void SetShare(bool enabled, string deviceId)
    {
        try
        {
            Settings.ShareConfigured = true;
            Settings.ShareEnabled = enabled;
            Settings.ShareDeviceId = enabled ? (deviceId ?? "") : "";
            Db.SaveSettings(Settings);
            bool ok = Audio.SetShare(enabled, Settings.ShareDeviceId);
            if (enabled)
            {
                var name = DeviceList.GetRenderDevices().FirstOrDefault(d => d.Id == Settings.ShareDeviceId)?.Name
                           ?? Settings.ShareDeviceId;
                Notify(ok ? $"Geluid gedeeld naar {name}" : "Delen mislukt: apparaat niet beschikbaar");
            }
            else Notify("Delen gestopt");
        }
        catch (Exception ex) { App.Log("SHARE", ex.Message); }
    }

    public void StartRecording()
    {
        if (Detector?.Current == null)
        {
            Notify("Start eerst een ondersteunde game om opname te gebruiken.");
            StateChanged?.Invoke();
            return;
        }
        if (Recorder.IsRecording) return;
        bool ok = Recorder.Start();
        App.Log("REC", $"StartRecording -> {ok} {Recorder.LastError}");
        StateChanged?.Invoke();
    }

    public void StopRecording()
    {
        Recorder.Stop();
        Notify("OPNAME GESTOPT");
        StateChanged?.Invoke();
    }

    public void ApplySettings(AppSettings settings)
    {
        Settings = settings;
        Db.SaveSettings(settings);
        Api.BaseUrl = settings.ServerUrl;
        Api.Token = settings.ServerToken;
        if (settings.SyncToServer) _ = Task.Run(() => Sync.PushSettingsAsync());
        StateChanged?.Invoke();
    }

    private void OnHotkey(HotkeyConfig cfg)
    {
        App.Log("HK", $"trigger {cfg.Action} ({cfg.Combo})");
        try
        {
            switch (cfg.Action)
            {
                case "clip":
                    ManualClip();
                    break;
                case "record_toggle":
                    if (Recorder.WantRecording) StopRecording(); else StartRecording();
                    break;
                case "mute_mic":
                {
                    var inputs = Audio.State.Inputs;
                    int mi = inputs.FindIndex(x => x.Mode == SourceMode.Microphone);
                    if (mi < 0 && inputs.Count > 0) mi = 0;
                    if (mi >= 0)
                    {
                        Audio.SetInput(mi, c => c.Mute = !c.Mute);
                        StateChanged?.Invoke();
                    }
                    break;
                }
                default:
                    if (cfg.Action.StartsWith("event:", StringComparison.OrdinalIgnoreCase))
                    {
                        var key = cfg.Action["event:".Length..];
                        Events.TriggerManual(key, "hotkey");
                    }
                    break;
            }
        }
        catch (Exception ex) { Notify("Hotkey fout: " + ex.Message); }
    }

    /// <summary>Saves exactly the configured number of seconds ending at the hotkey press.</summary>
    public ClipInfo ManualClip()
    {
        var gameInfo = Detector?.Current;
        if (gameInfo == null || !Recorder.IsRecording)
        {
            Notify("Start eerst een game en de opnamebuffer voordat je een clip opslaat.");
            return null;
        }

        var game = gameInfo.Name;
        var cfg = Database.Instance.GetEvents(gameInfo.Id).FirstOrDefault(e => e.Enabled);
        int requestedSeconds = Math.Clamp(Settings.ManualClipSeconds, 1, 900);
        var (bufferStart, bufferEnd) = Recorder.BufferRange();
        int availableSeconds = (int)Math.Floor(Math.Max(0, (bufferEnd - bufferStart).TotalSeconds));
        int seconds = Math.Min(requestedSeconds, availableSeconds);
        if (seconds < 1)
        {
            Notify("De opnamebuffer is nog leeg. Wacht even en probeer opnieuw.");
            return null;
        }
        var end = DateTime.UtcNow;
        var start = end.AddSeconds(-seconds);
        if (seconds < requestedSeconds)
            Notify($"Buffer bevat nog maar {seconds} seconden; die worden opgeslagen.");
        else
            Notify($"Clip van de laatste {seconds} seconden wordt gemaakt...");
        return Clips.CreateClip(start, end, game, "manual", "Handmatige clip", "manual",
            cfg?.StoragePath, $"{game} - {DateTime.Now:yyyy-MM-dd HH-mm-ss}");
    }

    public void Notify(string message)
    {
        Notification?.Invoke(message);
        if (string.IsNullOrWhiteSpace(message)) return;

        bool isClipToast = message.StartsWith("CLIP OPGESLAGEN:", StringComparison.OrdinalIgnoreCase) ||
                           message.StartsWith("AUTOMATISCHE CLIP:", StringComparison.OrdinalIgnoreCase) ||
                           message.StartsWith("Clip van de laatste", StringComparison.OrdinalIgnoreCase);

        // Clip-meldingen blijven actief als de FPS-overlay uit staat. De overige meldingen
        // gebruiken de bestaande overlay-setting.
        if (!isClipToast && Settings?.FpsOverlayEnabled != true) return;

        string title = "REPLAYX";
        string body = message;
        if (message.StartsWith("CLIP OPGESLAGEN:", StringComparison.OrdinalIgnoreCase))
        {
            title = "CLIP OPGESLAGEN";
            body = message["CLIP OPGESLAGEN:".Length..].Trim();
        }
        else if (message.StartsWith("AUTOMATISCHE CLIP:", StringComparison.OrdinalIgnoreCase))
        {
            title = "AUTOMATISCHE CLIP";
            body = message["AUTOMATISCHE CLIP:".Length..].Trim();
        }
        else if (message.StartsWith("Clip van de laatste", StringComparison.OrdinalIgnoreCase))
        {
            title = "CLIP WORDT GEMAAKT";
        }
        else if (message.Contains("mislukt", StringComparison.OrdinalIgnoreCase) ||
                 message.StartsWith("Clip fout", StringComparison.OrdinalIgnoreCase))
        {
            title = "CLIP MISLUKT";
        }
        else if (message.Contains("opname gamevenster gestart", StringComparison.OrdinalIgnoreCase))
        {
            title = "OPNAME GESTART";
            body = "REPLAYX neemt je gamevenster op.";
        }
        else if (message.Equals("OPNAME GESTOPT", StringComparison.OrdinalIgnoreCase))
        {
            title = "OPNAME OPGESLAGEN";
            body = "De gamebuffer is afgesloten.";
        }

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher == null) return;
        dispatcher.BeginInvoke(() =>
        {
            int pid = Detector?.CurrentProcessId ?? 0;
            IntPtr hwnd = Detector?.WindowHandle ?? IntPtr.Zero;
            if (pid > 0 && hwnd != IntPtr.Zero && FpsHudWindow.ForegroundProcessId() == (uint)pid)
                FpsHud?.ShowToast(title, body, hwnd);
        }, DispatcherPriority.Background);
    }

    AppSettings IRecorderEnvironment.Settings => Settings;
    IntPtr IRecorderEnvironment.GetCaptureWindowHandle() => Detector.WindowHandle;
    void IRecorderEnvironment.Notify(string message) => Notify(message);

    public void Shutdown()
    {
        try { _retentionTimer?.Dispose(); } catch { }
        try { _updateTimer?.Dispose(); } catch { }
        try { _fpsOverlayTimer?.Stop(); } catch { }
        try { StopFpsOverlaySession(); } catch { }
        try { Fps?.Dispose(); } catch { }
        try { FpsHud?.Close(); } catch { }
        try { SetGameAudioBufferActive(false); } catch { }
        try { Hotkeys?.Dispose(); } catch { }
        try { Events?.Dispose(); } catch { }
        try { SystemInfo?.Dispose(); } catch { }
        try { Detector?.Dispose(); } catch { }
        try { AudioRecorder?.Stop(); } catch { }
        try { Recorder?.Stop(); } catch { }
        try { Audio?.Stop(); } catch { }
        try { Db?.Dispose(); } catch { }
    }
}
