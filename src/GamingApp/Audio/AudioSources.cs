using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using GamingApp.Models;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace GamingApp.Audio;

public interface IAudioSource : IDisposable
{
    string Status { get; }
    void Start();
    void Stop();
}

public sealed class NullAudioSource : IAudioSource
{
    public string Status => "Uit";
    public void Start() { }
    public void Stop() { }
    public void Dispose() { }
}

/// <summary>Captures a real capture device (microphone) or the loopback of a render device.</summary>
public sealed class DeviceCaptureSource : IAudioSource
{
    private readonly FloatRing _ring;
    private readonly object _lock = new();
    private string _deviceId;
    private readonly bool _loopback;
    private WasapiCapture _cap;
    private WaveFormat _format;
    private SampleConvert _conv = new();
    private Thread _watchdog;
    private volatile bool _run;
    private string _status = "Gestopt";

    public string Status => _status;

    public DeviceCaptureSource(FloatRing ring, string deviceId, bool loopback)
    {
        _ring = ring;
        _deviceId = deviceId;
        _loopback = loopback;
    }

    public void Start()
    {
        if (_run) return;
        _run = true;
        TryOpen();
        _watchdog = new Thread(Watch) { IsBackground = true, Name = "audio-src-watch" };
        _watchdog.Start();
    }

    private void TryOpen()
    {
        lock (_lock)
        {
            try
            {
                CloseCap();
                var flow = _loopback ? DataFlow.Render : DataFlow.Capture;
                var dev = DeviceList.GetDevice(_deviceId, flow);
                if (dev == null)
                {
                    _status = "Geen apparaat";
                    return;
                }
                if (_loopback)
                {
                    _cap = new WasapiLoopbackCapture(dev);
                }
                else
                {
                    _cap = new WasapiCapture(dev, true, 100);
                }
                _format = _cap.WaveFormat;
                _conv = new SampleConvert();
                _cap.DataAvailable += OnData;
                _cap.RecordingStopped += OnStopped;
                _cap.StartRecording();
                _status = dev.FriendlyName + (_loopback ? " (loopback)" : "");
            }
            catch (Exception ex)
            {
                _status = "Fout: " + ex.Message;
                CloseCap();
            }
        }
    }

    private void OnData(object sender, WaveInEventArgs e)
    {
        try
        {
            var fmt = _cap?.WaveFormat ?? _format;
            var data = _conv.ToEngine(e.Buffer, 0, e.BytesRecorded, fmt, out int frames);
            if (frames > 0) _ring.Write(data, 0, frames);
        }
        catch { }
    }

    private void OnStopped(object sender, StoppedEventArgs e)
    {
        if (_run) _status = "Onderbroken - herstart...";
    }

    private void Watch()
    {
        while (_run)
        {
            Thread.Sleep(3000);
            if (!_run) break;
            bool ok;
            lock (_lock) ok = _cap != null && _cap.CaptureState == CaptureState.Capturing;
            if (!ok && _run) TryOpen();
        }
    }

    private void CloseCap()
    {
        if (_cap != null)
        {
            try { _cap.DataAvailable -= OnData; } catch { }
            try { _cap.RecordingStopped -= OnStopped; } catch { }
            try { _cap.StopRecording(); } catch { }
            try { _cap.Dispose(); } catch { }
            _cap = null;
        }
    }

    public void Stop()
    {
        _run = false;
        lock (_lock) CloseCap();
        _status = "Gestopt";
    }

    public void Dispose() => Stop();
}

/// <summary>Captures the audio rendered by one or more processes (per-process WASAPI loopback).</summary>
public sealed class ProcessLoopbackSource : IAudioSource
{
    private readonly FloatRing _ring;
    private readonly object _lock = new();
    private string _processNames = "";
    private readonly Dictionary<uint, ProcessLoopbackCapture> _streams = new();
    private Thread _supervisor;
    private volatile bool _run;
    private string _status = "Gestopt";
    private SampleConvert _conv = new();

    public string Status => _status;
    public bool Supported => ProcessLoopbackCapture.IsSupported;

    public ProcessLoopbackSource(FloatRing ring, string processNames)
    {
        _ring = ring;
        _processNames = processNames ?? "";
    }

    public void Start()
    {
        if (_run) return;
        _run = true;
        if (!ProcessLoopbackCapture.IsSupported)
        {
            _status = "Process-audio niet ondersteund op deze Windows";
            return;
        }
        _supervisor = new Thread(Supervise) { IsBackground = true, Name = "procloop-super" };
        _supervisor.Start();
    }

    private void Supervise()
    {
        while (_run)
        {
            try { Refresh(); } catch { }
            Thread.Sleep(2000);
        }
        lock (_lock)
        {
            foreach (var s in _streams.Values) { try { s.Dispose(); } catch { } }
            _streams.Clear();
        }
    }

    private void Refresh()
    {
        var wanted = new List<uint>();
        foreach (var raw in _processNames.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var name = raw.Trim();
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
            if (name.Length == 0) continue;
            try
            {
                foreach (var p in Process.GetProcessesByName(name))
                {
                    try { wanted.Add((uint)p.Id); } finally { p.Dispose(); }
                    if (wanted.Count >= 4) break;
                }
            }
            catch { }
            if (wanted.Count >= 4) break;
        }

        lock (_lock)
        {
            foreach (var pid in wanted)
            {
                if (_streams.ContainsKey(pid)) continue;
                var cap = new ProcessLoopbackCapture();
                bool ok = cap.Start(pid, OnSamples);
                if (ok) _streams[pid] = cap;
                else cap.Dispose();
            }
            foreach (var kv in _streams.ToList())
            {
                bool alive = wanted.Contains(kv.Key);
                if (!alive || !kv.Value.IsRunning)
                {
                    try { kv.Value.Dispose(); } catch { }
                    _streams.Remove(kv.Key);
                }
            }
            _status = _streams.Count == 0
                ? (_processNames.Length > 0 ? $"Wacht op process: {_processNames}" : "Geen proces ingesteld")
                : $"{_streams.Count} stream(s): {_processNames}";
        }
    }

    private void OnSamples(byte[] buffer, int bytes)
    {
        try
        {
            WaveFormat fmt;
            lock (_lock)
            {
                var any = _streams.Values.FirstOrDefault(s => s.IsRunning);
                fmt = any?.Format ?? WaveFormat.CreateIeeeFloatWaveFormat(SampleConvert.EngineRate, 2);
            }
            var data = _conv.ToEngine(buffer, 0, bytes, fmt, out int frames);
            if (frames > 0) _ring.Write(data, 0, frames);
        }
        catch { }
    }

    public void Stop()
    {
        _run = false;
        var t = _supervisor;
        if (t is { IsAlive: true }) t.Join(1500);
        _status = "Gestopt";
    }

    public void Dispose() => Stop();
}

/// <summary>Plays a decoded pcm clip (e.g. the clip notification sound) into the engine at realtime pace.</summary>
public sealed class SoundSource : IAudioSource
{
    private readonly FloatRing _ring;
    private readonly object _lock = new();
    private float[] _pcm = Array.Empty<float>();
    private int _pos;
    private bool _playing;
    private Thread _thread;
    private volatile bool _run;

    public SoundSource(FloatRing ring) { _ring = ring; }

    public string Status => _playing ? "Speelt clipgeluid" : (_pcm.Length > 0 ? "Klaar (staat stil)" : "Geen geluid geladen");

    public void Load(float[] pcm)
    {
        lock (_lock)
        {
            _pcm = pcm ?? Array.Empty<float>();
            _pos = 0;
            _playing = false;
        }
    }

    public void Play()
    {
        lock (_lock)
        {
            if (_pcm.Length == 0) return;
            _pos = 0;
            _playing = true;
        }
        _ring.Clear();
    }

    public void Start()
    {
        if (_run) return;
        _run = true;
        _thread = new Thread(Pump) { IsBackground = true, Name = "sound-src" };
        _thread.Start();
    }

    private void Pump()
    {
        var chunk = new float[960 * 2];
        while (_run)
        {
            Thread.Sleep(20);
            bool wrote = false;
            lock (_lock)
            {
                if (_playing)
                {
                    int remaining = (_pcm.Length >> 1) - _pos;
                    int frames = Math.Min(960, remaining);
                    if (frames <= 0)
                    {
                        _playing = false;
                    }
                    else
                    {
                        Array.Copy(_pcm, _pos * 2, chunk, 0, frames * 2);
                        _ring.Write(chunk, 0, frames);
                        _pos += frames;
                        wrote = true;
                    }
                }
            }
            if (!wrote)
            {
                int avail = _ring.AvailableFrames;
                if (avail > TickFrames)
                    _ring.DiscardOldest(avail - TickFrames);
            }
        }
    }

    private const int TickFrames = 480;

    public void Stop()
    {
        _run = false;
        var t = _thread;
        if (t is { IsAlive: true }) t.Join(400);
    }

    public void Dispose() => Stop();
}

public static class AudioSourceFactory
{
    public static IAudioSource Create(AudioChannelState state, FloatRing ring)
    {
        switch (state.Mode)
        {
            case SourceMode.Microphone:
                return new DeviceCaptureSource(ring, state.DeviceId, loopback: false);
            case SourceMode.DeviceLoopback:
                return new DeviceCaptureSource(ring, state.DeviceId, loopback: true);
            case SourceMode.Process:
                if (!ProcessLoopbackCapture.IsSupported)
                    return new DeviceCaptureSource(ring, "", loopback: true);
                return new ProcessLoopbackSource(ring, state.ProcessName);
            case SourceMode.MonoMix:
                return new NullAudioSource();
            case SourceMode.Sound:
                return new SoundSource(ring);
            default:
                return new NullAudioSource();
        }
    }
}
