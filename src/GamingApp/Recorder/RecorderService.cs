using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using GamingApp.Models;
using GamingApp.Services;

namespace GamingApp.Recorder;

public sealed class MediaSegment
{
    public string Path = "";
    public DateTime StartUtc;
    public DateTime EndUtc;

    public double DurationSeconds => Math.Max(0, (EndUtc - StartUtc).TotalSeconds);
}

public interface IRecorderEnvironment
{
    AppSettings Settings { get; }
    /// <summary>Returns the native window handle of the game window that should be captured (0 = none).</summary>
    IntPtr GetCaptureWindowHandle();
    void Notify(string message);
}

/// <summary>Continuous rolling video buffer based on ffmpeg segment files (game window only by default).</summary>
public sealed class RecorderService : IDisposable
{
    private readonly IRecorderEnvironment _env;
    private readonly object _lock = new();
    private readonly List<MediaSegment> _segments = new();
    private Process _proc;
    private Thread _watcher;
    private Thread _supervisor;
    private volatile bool _run;
    private volatile bool _supRun;
    private DateTime _sessionStartUtc;
    private string _status = "Gestopt";
    private bool _forceLibx264;
    private int _segStart = 1;
    private DateTime _launchedUtc;
    private IntPtr _capturedHwnd;
    private readonly object _launchLock = new();

    public bool IsRecording { get; private set; }
    /// <summary>User intent: true between Start() and Stop(), also while waiting for a game window.</summary>
    public bool WantRecording { get; private set; }
    public DateTime SessionStartUtc => _sessionStartUtc;
    public string Status => _status;
    public string LastError { get; private set; } = "";
    public int SegmentSeconds { get; private set; } = 10;
    public event Action<string> StatusChanged;

    /// <summary>Gaat aan/uit als de opname start of stopt (o.a. voor het bal-volgen preview-venster).</summary>
    public event Action<bool> RecordingChanged;

    public RecorderService(IRecorderEnvironment env) => _env = env;

    private void SetStatus(string s)
    {
        if (string.Equals(_status, s, StringComparison.Ordinal)) return;
        _status = s;
        StatusChanged?.Invoke(s);
    }

    public bool Start()
    {
        var ff = FFmpegLocator.Get();
        if (!ff.Available)
        {
            LastError = "ffmpeg.exe niet gevonden (plaats ffmpeg naast REPLAYX.exe)";
            SetStatus("Fout: geen ffmpeg");
            App.Log("REC", LastError);
            return false;
        }

        WantRecording = true;
        if (IsRecording) return true;

        var s = _env.Settings;
        SegmentSeconds = Math.Clamp(s.BufferMinutes >= 1 ? 10 : 10, 5, 30);
        _sessionStartUtc = DateTime.UtcNow;
        ClearBuffer();
        _segStart = SegmentNaming.PickWritableStart(AppPaths.VideoBufferDir, "seg_{0:D5}.mp4", 1);
        _forceLibx264 = false;

        EnsureSupervisor();
        Attempt();
        App.Log("REC", $"Start -> want={WantRecording} recording={IsRecording} mode={_env.Settings.CaptureMode}");
        return true;
    }

    private void EnsureSupervisor()
    {
        _supRun = true;
        if (_supervisor is { IsAlive: true }) return;
        _supervisor = new Thread(Supervise) { IsBackground = true, Name = "rec-supervisor" };
        _supervisor.Start();
    }

    private void Supervise()
    {
        while (_supRun && WantRecording)
        {
            Thread.Sleep(750);
            if (!_supRun || !WantRecording) break;
            try
            {
                var s = _env.Settings;
                if (s.CaptureMode == "window")
                {
                    var hwnd = _env.GetCaptureWindowHandle();
                    if (IsRecording)
                    {
                        if (hwnd == IntPtr.Zero)
                        {
                            StopProcess();
                            SetStatus("Gamevenster weg - buffer gepauzeerd");
                        }
                        else if (hwnd != _capturedHwnd)
                        {
                            App.Log("REC", "gamevenster gewisseld -> herstart");
                            StopProcess();
                            Attempt();
                        }
                    }
                    else if (hwnd != IntPtr.Zero)
                    {
                        Attempt();
                    }
                    else
                    {
                        SetStatus("Wacht op gamevenster...");
                    }
                }
                else if (!IsRecording)
                {
                    Attempt();
                }
            }
            catch (Exception ex) { App.Log("REC", "supervisor: " + ex.Message); }
        }
    }

    /// <summary>Builds the input/encoder args and launches ffmpeg (keeps the existing buffer intact).</summary>
    private void Attempt()
    {
        lock (_launchLock)
        {
            if (IsRecording || !WantRecording) return;
            var ff = FFmpegLocator.Get();
            if (!ff.Available) { SetStatus("Fout: geen ffmpeg"); return; }
            var s = _env.Settings;

            string input = BuildInput(s, out int fps);
            if (input == null)
            {
                SetStatus("Wacht op gamevenster...");
                return;
            }

            string encoder = _forceLibx264
                ? "libx264"
                : (s.Encoder == "auto" ? ff.Encoder : s.Encoder);
            if (!ff.HwEncoder.Equals(encoder, StringComparison.OrdinalIgnoreCase) &&
                !encoder.Equals("libx264", StringComparison.OrdinalIgnoreCase))
                encoder = _forceLibx264 ? "libx264" : ff.Encoder;

            _segStart = SegmentNaming.PickWritableStart(AppPaths.VideoBufferDir, "seg_{0:D5}.mp4",
                Math.Max(1, _segStart));
            string vf = ScaleFilter(s.Resolution);
            Func<string, string> buildArgs = enc =>
            {
                string outPattern = Path.Combine(Services.AppPaths.VideoBufferDir, "seg_%05d.mp4");
                return
                    $"-y -hide_banner -loglevel error -fflags +genpts {input} {vf}" +
                    $"{FFmpegLocator.EncodeArgs(enc, s.VideoBitrateKbps, fps)} -g {fps * 2} -pix_fmt yuv420p -r {fps} " +
                    $"-f segment -segment_time {SegmentSeconds} -segment_format mp4 " +
                    $"-segment_format_options movflags=+frag_keyframe+empty_moov+default_base_moof:frag_duration=1000000 " +
                    $"-reset_timestamps 1 " +
                    $"-segment_time_delta 0.05 -segment_start_number {_segStart} -force_key_frames \"expr:gte(t,n_forced*{SegmentSeconds})\" " +
                    $"\"{outPattern}\"";
            };

            Launch(buildArgs(encoder), encoder, buildArgs);
        }
    }

    private bool Launch(string args, string encoder, Func<string, string> buildArgs)
    {
        var ff = FFmpegLocator.Get();
        var s = _env.Settings;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ff.FfmpegPath,
                Arguments = args,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            _proc = Process.Start(psi);
            if (_proc == null) throw new Exception("ffmpeg start mislukt");
            _proc.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data))
                {
                    LastError = e.Data.Trim();
                }
            };
            _proc.BeginErrorReadLine();
            _proc.EnableRaisingEvents = true;
            _proc.Exited += (_, _) => OnExited(encoder);
            _launchedUtc = DateTime.UtcNow;
            _capturedHwnd = s.CaptureMode == "window" ? _env.GetCaptureWindowHandle() : IntPtr.Zero;
            SetRecording(true);
            _run = true;
            if (_watcher is not { IsAlive: true })
            {
                _watcher = new Thread(Watch) { IsBackground = true, Name = "rec-buffer" };
                _watcher.Start();
            }
            SetStatus($"Opname actief ({encoder}, {s.Fps} fps, buffer {s.BufferMinutes} min)");
            App.Log("REC", "started (" + encoder + "): " + args);
            if (s.CaptureMode == "window")
                _env.Notify("Opname gamevenster gestart");
            else
                _env.Notify("Rolling buffer gestart");
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            SetStatus("Fout: " + ex.Message);
            App.Log("REC", "start failed: " + ex);
            SetRecording(false);
            return false;
        }
    }

    private void OnExited(string encoder)
    {
        if (!_run) return;
        SetRecording(false);
        if (!encoder.Equals("libx264", StringComparison.OrdinalIgnoreCase) && !_forceLibx264)
        {
            _forceLibx264 = true;
            App.Log("REC", $"encoder {encoder} gefaald ({LastError}) -> fallback libx264");
        }
        else
        {
            App.Log("REC", "ffmpeg exited: " + LastError);
        }
        if (WantRecording) SetStatus("Herstarten...");
    }

    private static string ScaleFilter(string res)
    {
        if (string.IsNullOrEmpty(res) || res == "source") return "";
        var parts = res.Split('x');
        if (parts.Length != 2 || !int.TryParse(parts[0], out int w) || !int.TryParse(parts[1], out int h) ||
            w < 160 || h < 90 || w > 7680 || h > 4320)
            return "";
        return $"-vf \"scale={w}:{h}:force_original_aspect_ratio=decrease,pad={w}:{h}:(ow-iw)/2:(oh-ih)/2:color=black\" ";
    }

    private string BuildInput(AppSettings s, out int fps)
    {
        fps = Math.Clamp(s.Fps, 10, 120);
        if (s.CaptureMode == "window")
        {
            var hwnd = _env.GetCaptureWindowHandle();
            if (hwnd == IntPtr.Zero) return null; // wacht op gamevenster, nooit desktop
            return $"-f gdigrab -framerate {fps} -draw_mouse {(s.CaptureMouse ? 1 : 0)} -i \"hwnd={(long)hwnd}\"";
        }
        return $"-f gdigrab -framerate {fps} -draw_mouse {(s.CaptureMouse ? 1 : 0)} -i desktop";
    }

    /// <summary>De ffmpeg-invoer die de recorder gebruikt (hetzelfde gamevenster of bureau­blad).</summary>
    public string LiveCaptureInput() => BuildInput(_env.Settings, out _);

    private void SetRecording(bool value)
    {
        if (IsRecording == value) return;
        IsRecording = value;
        try { RecordingChanged?.Invoke(value); } catch { }
    }

    private void Watch()
    {
        var lastKnown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        while (_run)
        {
            try { Tick(lastKnown); } catch { }
            Thread.Sleep(300);
        }
    }

    private void Tick(HashSet<string> lastKnown)
    {
        var files = Directory.GetFiles(Services.AppPaths.VideoBufferDir, "seg_*.mp4")
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        lock (_lock)
        {
            foreach (var f in files)
            {
                if (lastKnown.Contains(f)) continue;
                lastKnown.Add(f);
                DateTime created;
                try { created = File.GetCreationTimeUtc(f); }
                catch { created = DateTime.UtcNow; }
                if (created < _sessionStartUtc.AddSeconds(-2)) created = _sessionStartUtc;
                _segments.Add(new MediaSegment { Path = f, StartUtc = created, EndUtc = created.AddSeconds(SegmentSeconds) });
            }
            // refresh boundaries
            for (int i = 0; i < _segments.Count; i++)
            {
                if (i + 1 < _segments.Count) _segments[i].EndUtc = _segments[i + 1].StartUtc;
                else _segments[i].EndUtc = DateTime.UtcNow;
            }
            PruneLocked();
        }
        // remove deleted files from tracking
        lock (_lock)
        {
            for (int i = _segments.Count - 1; i >= 0; i--)
            {
                if (!File.Exists(_segments[i].Path))
                {
                    lastKnown.Remove(_segments[i].Path);
                    _segments.RemoveAt(i);
                }
            }
        }
    }

    private void PruneLocked()
    {
        var s = _env.Settings;
        double keep = s.BufferMinutes * 60.0 + SegmentSeconds * 3;
        DateTime minKeep = DateTime.UtcNow.AddSeconds(-keep);
        for (int i = _segments.Count - 1; i >= 0; i--)
        {
            var seg = _segments[i];
            if (seg.EndUtc < minKeep)
            {
                try { File.Delete(seg.Path); } catch { }
                _segments.RemoveAt(i);
            }
        }
        // never keep unbounded
        int maxSegs = (int)Math.Ceiling(keep / SegmentSeconds) + 4;
        while (_segments.Count > maxSegs)
        {
            try { File.Delete(_segments[0].Path); } catch { }
            _segments.RemoveAt(0);
        }
    }

    public List<MediaSegment> GetSegments(DateTime fromUtc, DateTime toUtc)
    {
        lock (_lock)
        {
            return _segments
                .Where(s => s.EndUtc > fromUtc && s.StartUtc < toUtc)
                .OrderBy(s => s.StartUtc)
                .ToList();
        }
    }

    public (DateTime Earliest, DateTime Latest) BufferRange()
    {
        lock (_lock)
        {
            if (_segments.Count == 0) return (DateTime.UtcNow, DateTime.UtcNow);
            return (_segments[0].StartUtc, _segments[^1].EndUtc);
        }
    }

    public void ClearBuffer()
    {
        try
        {
            foreach (var f in Directory.GetFiles(Services.AppPaths.VideoBufferDir, "seg_*.mp4"))
                try { File.Delete(f); } catch { }
            foreach (var f in Directory.GetFiles(Services.AppPaths.WorkDir, "*"))
                try { File.Delete(f); } catch { }
        }
        catch { }
        lock (_lock) _segments.Clear();
    }

    public void Stop()
    {
        WantRecording = false;
        _supRun = false;
        StopProcess();
        SetStatus("Gestopt");
    }

    private void StopProcess()
    {
        _run = false;
        try
        {
            if (_proc != null && !_proc.HasExited)
            {
                try
                {
                    _proc.StandardInput.Write("q");
                    _proc.StandardInput.Flush();
                }
                catch { }
                if (!_proc.WaitForExit(3000))
                {
                    try { _proc.Kill(entireProcessTree: true); } catch { }
                }
            }
        }
        catch { }
        try { _proc?.Dispose(); } catch { }
        _proc = null;
        var t = _watcher;
        if (t is { IsAlive: true }) t.Join(1000);
        SetRecording(false);
    }

    public void Dispose() => Stop();
}
