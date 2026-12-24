using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using GamingApp.Models;
using GamingApp.Services;

namespace GamingApp.Audio;

/// <summary>
/// Dynamic mixer (max 12 inputs / 12 outputs) with routing matrix, per channel
/// volume, mute, solo, mono, self-monitoring, a key based recording bus,
/// VU metering and a recording tap.
/// </summary>
public sealed class AudioEngine : IDisposable
{
    public const int SampleRate = 48000;
    public const int TickFrames = 480;
    public const int MaxChannels = AudioState.MaxChannels;
    public const double TickMs = 10.0;
    public const string RecordingKey = "recording";

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint period);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint period);

    public AudioState State { get; private set; } = new();
    public bool Running { get; private set; }
    public string LastError { get; private set; } = "";

    private readonly FloatRing[] _inRings = new FloatRing[MaxChannels];
    private readonly FloatRing[] _outRings = new FloatRing[MaxChannels];
    private readonly IAudioSource[] _sources = new IAudioSource[MaxChannels];
    private readonly OutputDevice[] _devices = new OutputDevice[MaxChannels];
    private readonly float[][] _inBuf = new float[MaxChannels][];
    private readonly float[] _sum = new float[TickFrames * 2];
    private readonly float[] _outBuf = new float[TickFrames * 2];
    private readonly float[] _inPeak = new float[MaxChannels];
    private readonly float[] _outPeak = new float[MaxChannels];
    private readonly int[] _monOutByIn = Enumerable.Repeat(-1, MaxChannels).ToArray();
    private readonly object _mixLock = new();
    private Thread _thread;
    private volatile bool _run;
    private readonly Action<float[]>[] _inputTaps = new Action<float[]>[MaxChannels];
    private int _recIdx = 3;
    private System.Threading.Timer _saveTimer;
    private int _saveDirty;
    private int _saveRoutesPending;
    private FloatRing _shareRing;
    private OutputDevice _shareDev;
    private bool _shareOn;
    private string _shareDeviceId = "";
    private readonly float[] _shareBuf = new float[TickFrames * 2];
    private int _shareLogN;
    private bool _micTestActive;
    private int _micTestInput = -1;
    private int _micTestOutput = -1;
    private double _micTestVolume;

    public event Action<float[]> RecordingTap;
    public event Action<string> EngineLog;

    /// <summary>Subscribe to the post-fader signal of an input channel (used by event detectors).</summary>
    public void SetInputTap(int idx, Action<float[]> handler)
    {
        if (idx >= 0 && idx < MaxChannels) _inputTaps[idx] = handler;
    }

    public AudioEngine()
    {
        for (int i = 0; i < MaxChannels; i++)
        {
            _inRings[i] = new FloatRing(SampleRate * 3);
            _outRings[i] = new FloatRing(SampleRate);
            _inBuf[i] = new float[TickFrames * 2];
        }
        State = Database.Instance.LoadAudioState();
        // Monitoring naar een uitvoer is per definitie tijdelijk en wordt NOOIT uit
        // instellingen/database geactiveerd. Oude configs worden bij het laden uitgezet.
        foreach (var ch in State.Inputs)
        {
            ch.MonitorKey = "";
            ch.MonitorVolume = 0;
        }
        lock (_mixLock) RebuildCaches();
    }

    private void Log(string msg) => EngineLog?.Invoke(msg);

    public void Start()
    {
        if (Running) return;
        timeBeginPeriod(1);
        try { SyncChannels(); } catch (Exception ex) { LastError = ex.Message; }
        Running = true;
        _run = true;
        lock (_mixLock)
        {
            for (int i = 0; i < State.Inputs.Count; i++) ApplyInput(i);
            for (int i = 0; i < State.Outputs.Count; i++) ApplyOutput(i);
        }
        _thread = new Thread(Loop) { IsBackground = true, Name = "audio-mix", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
        Log("Audio engine gestart");
    }

    private void Loop()
    {
        var sw = Stopwatch.StartNew();
        long tick = 0;
        while (_run)
        {
            tick++;
            long due = (long)(tick * TickMs);
            long now = sw.ElapsedMilliseconds;
            if (due > now)
            {
                int sleep = (int)(due - now);
                if (sleep > 2) Thread.Sleep(sleep - 1);
                else Thread.Sleep(0);
            }
            else if (now - due > 500)
            {
                tick = now / (long)TickMs;
            }
            try { MixOnce(); }
            catch (Exception ex) { LastError = ex.Message; }
        }
    }

    private void MixOnce()
    {
        lock (_mixLock)
        {
            int nIn = State.Inputs.Count;
            int nOut = State.Outputs.Count;
            bool inputSolo = false, outputSolo = false;
            for (int i = 0; i < nIn; i++) if (State.Inputs[i].Solo) inputSolo = true;
            for (int o = 0; o < nOut; o++) if (State.Outputs[o].Solo) outputSolo = true;

            Span<bool> inActive = stackalloc bool[MaxChannels];
            Span<bool> outActive = stackalloc bool[MaxChannels];
            Span<bool> deferred = stackalloc bool[MaxChannels];

            for (int i = 0; i < nIn; i++)
            {
                var ch = State.Inputs[i];
                if (ch.Mode == SourceMode.MonoMix)
                {
                    deferred[i] = true;
                    continue;
                }
                ReadAndProcessInput(i, inActive, inputSolo);
            }

            // mono-mix inputs: average of every other input (post fader)
            for (int i = 0; i < nIn; i++)
            {
                if (!deferred[i]) continue;
                var buf = _inBuf[i];
                Array.Clear(buf, 0, TickFrames * 2);
                int others = 0;
                for (int j = 0; j < nIn; j++)
                {
                    if (deferred[j]) continue;
                    others++;
                    var src = _inBuf[j];
                    for (int s = 0; s < TickFrames * 2; s++) buf[s] += src[s];
                }
                if (others > 1)
                {
                    float inv = 1f / others;
                    for (int s = 0; s < TickFrames * 2; s++) buf[s] *= inv;
                }
                FinalizeInput(i, inActive, inputSolo);
            }

            for (int o = 0; o < nOut; o++)
            {
                var och = State.Outputs[o];
                outActive[o] = !och.Mute && (!outputSolo || och.Solo);
                Array.Clear(_sum, 0, TickFrames * 2);
                for (int i = 0; i < nIn; i++)
                {
                    if (!State.Routes[i, o] || !inActive[i]) continue;
                    var src = _inBuf[i];
                    for (int s = 0; s < TickFrames * 2; s++) _sum[s] += src[s];
                }

                // self-monitoring: inputs patched straight to this output
                for (int i = 0; i < nIn; i++)
                {
                    if (!inActive[i] || !_micTestActive || i != _micTestInput || _micTestOutput != o) continue;
                    double mv = _micTestVolume;
                    if (mv <= 0) continue;
                    var src = _inBuf[i];
                    for (int s = 0; s < TickFrames * 2; s++) _sum[s] += (float)(src[s] * mv);
                }

                if (och.Mono)
                {
                    for (int f = 0; f < TickFrames; f++)
                    {
                        float avg = (_sum[f * 2] + _sum[f * 2 + 1]) * 0.5f;
                        _sum[f * 2] = avg;
                        _sum[f * 2 + 1] = avg;
                    }
                }
                double ovol = och.Volume;
                if (ovol < 0) ovol = 0;
                if (Math.Abs(ovol - 1.0) > 0.0001)
                {
                    for (int s = 0; s < TickFrames * 2; s++) _sum[s] = (float)(_sum[s] * ovol);
                }

                if (o == _recIdx)
                {
                    var tap = RecordingTap;
                    if (tap != null)
                    {
                        var copy = new float[TickFrames * 2];
                        Array.Copy(_sum, copy, TickFrames * 2);
                        try { tap(copy); } catch { }
                    }
                    if (_shareOn && _shareRing != null)
                    {
                        Array.Copy(_sum, _shareBuf, TickFrames * 2);
                        try { _shareRing.Write(_shareBuf, 0, TickFrames); } catch { }
                        if (++_shareLogN >= 6000)
                        {
                            _shareLogN = 0;
                            float p = 0f;
                            for (int s = 0; s < TickFrames * 2; s++)
                            {
                                float a = _shareBuf[s] < 0 ? -_shareBuf[s] : _shareBuf[s];
                                if (a > p) p = a;
                            }
                            Log($"share ring={_shareRing.AvailableFrames} dev={(_shareDev?.IsRunning == true)} peak={p:0.0000}");
                        }
                    }
                }

                float peak = 0f;
                for (int s = 0; s < TickFrames * 2; s++)
                {
                    float a = _sum[s] < 0 ? -_sum[s] : _sum[s];
                    if (a > peak) peak = a;
                }
                _outPeak[o] = Decayed(_outPeak[o], outActive[o] ? peak : 0f);

                if (outActive[o])
                {
                    _outRings[o].Write(_sum, 0, TickFrames);
                }
                else
                {
                    Array.Clear(_outBuf, 0, TickFrames * 2);
                    _outRings[o].Write(_outBuf, 0, TickFrames);
                }
            }
        }
    }

    private void ReadAndProcessInput(int i, Span<bool> inActive, bool inputSolo)
    {
        var ch = State.Inputs[i];
        var ring = _inRings[i];
        int avail = ring.AvailableFrames;
        if (avail > TickFrames * 10)
            ring.DiscardOldest(avail - TickFrames * 2);
        ring.Read(_inBuf[i], TickFrames);
        FinalizeInput(i, inActive, inputSolo);
    }

    private void FinalizeInput(int i, Span<bool> inActive, bool inputSolo)
    {
        var ch = State.Inputs[i];
        var buf = _inBuf[i];
        if (ch.Mono)
        {
            for (int f = 0; f < TickFrames; f++)
            {
                float avg = (buf[f * 2] + buf[f * 2 + 1]) * 0.5f;
                buf[f * 2] = avg;
                buf[f * 2 + 1] = avg;
            }
        }
        inActive[i] = !ch.Mute && (!inputSolo || ch.Solo);
        if (!inActive[i])
        {
            Array.Clear(buf, 0, TickFrames * 2);
            _inPeak[i] = Decayed(_inPeak[i], 0f);
            return;
        }
        double vol = ch.Volume;
        if (vol < 0) vol = 0;
        if (Math.Abs(vol - 1.0) > 0.0001)
        {
            for (int s = 0; s < TickFrames * 2; s++) buf[s] = (float)(buf[s] * vol);
        }
        float peak = 0f;
        for (int s = 0; s < TickFrames * 2; s++)
        {
            float a = buf[s] < 0 ? -buf[s] : buf[s];
            if (a > peak) peak = a;
        }
        _inPeak[i] = Decayed(_inPeak[i], peak);

        var tap = _inputTaps[i];
        if (tap != null)
        {
            var copy = new float[TickFrames * 2];
            Array.Copy(buf, copy, TickFrames * 2);
            try { tap(copy); } catch { }
        }
    }

    private static float Decayed(float previous, float current)
    {
        float d = previous * 0.93f;
        return current > d ? current : d;
    }

    public float GetInputPeak(int i) => i >= 0 && i < MaxChannels ? _inPeak[i] : 0f;
    public float GetOutputPeak(int i) => i >= 0 && i < MaxChannels ? _outPeak[i] : 0f;

    public string GetInputStatus(int i)
    {
        if (i < 0 || i >= State.Inputs.Count) return "";
        return State.Inputs[i].Mode switch
        {
            SourceMode.MonoMix => "Gemengd van alle inputs",
            _ => _sources[i]?.Status ?? "Gestopt"
        };
    }

    public string GetOutputStatus(int i)
    {
        if (i < 0 || i >= State.Outputs.Count) return "";
        if (State.Outputs[i].Key == RecordingKey) return "Virtuele bus (opname, geen speakers)";
        return _devices[i]?.Status ?? "Gestopt";
    }

    public bool IsInputCapturing(int i) => _sources[i] is DeviceCaptureSource d && d.Status.Length > 0 && !d.Status.StartsWith("Fout") && !d.Status.Equals("Geen apparaat");
    public bool IsOutputPlaying(int i) => _devices[i]?.IsRunning ?? false;

    // --------------------------------------------------------------- channels
    /// <summary>
    /// Start alleen voor de microfoontest een tijdelijke monitoring-route.
    /// Na StopMicTest of bij Stop/Dispose is er nooit automatische monitoring.
    /// </summary>
    public bool StartMicTest(int inputIndex, string outputKey, double volume = 0.8)
    {
        lock (_mixLock)
        {
            if (inputIndex < 0 || inputIndex >= State.Inputs.Count) return false;
            int outputIndex = State.Outputs.FindIndex(x => x.Key == outputKey);
            if (outputIndex < 0) return false;
            _micTestActive = true;
            _micTestInput = inputIndex;
            _micTestOutput = outputIndex;
            _micTestVolume = Math.Clamp(volume, 0.05, 1.5);
            Log("Microfoontest actief (tijdelijk)");
            return true;
        }
    }

    public void StopMicTest()
    {
        lock (_mixLock)
        {
            _micTestActive = false;
            _micTestInput = -1;
            _micTestOutput = -1;
            _micTestVolume = 0;
        }
        Log("Microfoontest gestopt");
    }

    private void RebuildCaches()
    {
        for (int i = 0; i < MaxChannels; i++) _monOutByIn[i] = -1;
        // Geen persistente self-monitoring. `_monOutByIn` wordt bewust nooit uit
        // MonitorKey/MonitorVolume geladen; alleen StartMicTest mag een route zetten.
        for (int i = 0; i < State.Inputs.Count; i++)
            State.Inputs[i].MonitorVolume = 0;
        if (!_micTestActive)
            for (int i = 0; i < State.Inputs.Count; i++) State.Inputs[i].MonitorKey = "";
        int rec = State.Outputs.FindIndex(x => x.Key == RecordingKey);
        _recIdx = rec >= 0 ? rec : (State.Outputs.Count > 3 ? 3 : Math.Max(0, State.Outputs.Count - 1));

        for (int i = 0; i < State.Inputs.Count; i++)
            State.Inputs[i].Removable = !IsSystemKey(State.Inputs[i].Key);
        for (int o = 0; o < State.Outputs.Count; o++)
            State.Outputs[o].Removable = !IsSystemKey(State.Outputs[o].Key);
    }

    private static bool IsSystemKey(string k) =>
        k == RecordingKey || k == "in-mono" || k == "in-sound" || k == "out-mono";

    /// <summary>Makes room in a full list by evicting empty-device placeholder channels first.</summary>
    private void MakeRoom(System.Collections.Generic.List<AudioChannelState> list)
    {
        while (list.Count >= MaxChannels)
        {
            int victim = -1;
            for (int i = 0; i < list.Count; i++)
                if (!IsSystemKey(list[i].Key) && string.IsNullOrEmpty(list[i].DeviceId)) { victim = i; break; }
            if (victim < 0)
                for (int i = 0; i < list.Count; i++)
                    if (!IsSystemKey(list[i].Key)) { victim = i; break; }
            if (victim < 0) return;
            if (!RemoveChannel(list[victim].Kind, victim)) return;
        }
    }

    /// <summary>Adds one channel per present device plus the system channels (mono in, mono out, clip sound).</summary>
    public void SyncChannels()
    {
        var caps = DeviceList.GetCaptureDevices();
        var rends = DeviceList.GetRenderDevices();
        lock (_mixLock)
        {
            RebuildCaches();

            // recording bus always exists
            if (State.Outputs.All(o => o.Key != RecordingKey) && State.Outputs.Count < MaxChannels)
                AddChannelInternal(ChannelKind.Output, "recording", "Recording (opname)", SourceMode.None, removable: false);

            // legacy generic names -> real device names
            foreach (var ch in State.Inputs)
            {
                if (Regex.IsMatch(ch.Name ?? "", @"^Input \d+$"))
                {
                    if (ch.Mode == SourceMode.Microphone)
                        ch.Name = DeviceName(caps, ch.DeviceId);
                    else if (ch.Mode == SourceMode.DeviceLoopback)
                        ch.Name = DeviceName(rends, ch.DeviceId) + " (loopback)";
                }
            }
            foreach (var ch in State.Outputs)
            {
                if (Regex.IsMatch(ch.Name ?? "", @"^Output \d+$") && ch.Key != RecordingKey)
                    ch.Name = DeviceName(rends, ch.DeviceId);
            }

            // system channels first (always present, room is made when the list is full)
            if (State.Inputs.All(x => x.Key != "in-mono"))
            {
                MakeRoom(State.Inputs);
                if (State.Inputs.Count < MaxChannels)
                {
                    int idx = AddChannelInternal(ChannelKind.Input, "in-mono", "Mono invoer", SourceMode.MonoMix, removable: false);
                    RouteDefault(idx);
                }
            }
            if (State.Inputs.All(x => x.Key != "in-sound"))
            {
                MakeRoom(State.Inputs);
                if (State.Inputs.Count < MaxChannels)
                {
                    int idx = AddChannelInternal(ChannelKind.Input, "in-sound", "Clip geluid", SourceMode.Sound, removable: false);
                    if (State.Outputs.Count > 0) State.Routes[idx, 0] = true;
                }
            }
            if (State.Outputs.All(x => x.Key != "out-mono"))
            {
                MakeRoom(State.Outputs);
                if (State.Outputs.Count < MaxChannels)
                    AddChannelInternal(ChannelKind.Output, "out-mono", "Mono uitvoer", SourceMode.None, removable: false, mono: true);
            }

            // one input channel per capture device
            foreach (var d in caps)
            {
                if (State.Inputs.Count >= MaxChannels) break;
                bool exists = State.Inputs.Any(x =>
                    x.Mode == SourceMode.Microphone &&
                    (x.DeviceId == d.Id || (string.IsNullOrEmpty(x.DeviceId) && d.IsDefault)));
                if (exists) continue;
                int idx = AddChannelInternal(ChannelKind.Input, "in:" + d.Id, d.Name, SourceMode.Microphone, removable: true, d.Id);
                RouteDefault(idx);
            }

            // one output channel per render device
            foreach (var d in rends)
            {
                if (State.Outputs.Count >= MaxChannels) break;
                bool exists = State.Outputs.Any(x =>
                    x.Key != RecordingKey && x.Key != "out-mono" &&
                    (x.DeviceId == d.Id || (string.IsNullOrEmpty(x.DeviceId) && d.IsDefault)));
                if (exists) continue;
                AddChannelInternal(ChannelKind.Output, "out:" + d.Id, d.Name, SourceMode.None, removable: true, d.Id);
            }

            RebuildCaches();
        }

        if (Running)
        {
            lock (_mixLock)
            {
                for (int i = 0; i < State.Inputs.Count; i++)
                    if (_sources[i] == null) ApplyInput(i);
                for (int i = 0; i < State.Outputs.Count; i++)
                    if (_devices[i] == null) ApplyOutput(i);
            }
        }
        SaveState(routes: true);
    }

    private static string DeviceName(List<AudioDeviceInfo> devices, string id)
    {
        if (!string.IsNullOrEmpty(id))
        {
            var m = devices.FirstOrDefault(d => d.Id == id);
            if (m != null) return m.Name;
        }
        var def = devices.FirstOrDefault(d => d.IsDefault) ?? devices.FirstOrDefault();
        return def?.Name ?? "Standaard apparaat";
    }

    private void RouteDefault(int inputIdx)
    {
        if (_recIdx >= 0 && _recIdx < State.Outputs.Count && _recIdx != 0)
            State.Routes[inputIdx, _recIdx] = true;
    }

    private int AddChannelInternal(ChannelKind kind, string key, string name, SourceMode mode, bool removable, string deviceId = "", bool mono = false)
    {
        var list = kind == ChannelKind.Input ? State.Inputs : State.Outputs;
        var ch = new AudioChannelState
        {
            Kind = kind,
            Index = list.Count,
            Key = key,
            Name = name,
            DeviceId = deviceId,
            Mode = mode,
            Volume = 0.8,
            Mono = mono,
            Removable = removable
        };
        list.Add(ch);
        return ch.Index;
    }

    public AudioChannelState AddChannel(ChannelKind kind)
    {
        lock (_mixLock)
        {
            var list = kind == ChannelKind.Input ? State.Inputs : State.Outputs;
            if (list.Count >= MaxChannels) return null;
            int idx = AddChannelInternal(kind,
                (kind == ChannelKind.Input ? "in:" : "out:") + Guid.NewGuid().ToString("N")[..6],
                kind == ChannelKind.Input ? "Nieuwe invoer" : "Nieuwe uitvoer",
                kind == ChannelKind.Input ? SourceMode.Microphone : SourceMode.None,
                removable: true);
            if (kind == ChannelKind.Input) RouteDefault(idx);
            RebuildCaches();
            if (Running)
            {
                if (kind == ChannelKind.Input) ApplyInput(idx);
                else ApplyOutput(idx);
            }
        }
        SaveState(routes: true);
        return State.Inputs.Concat(State.Outputs).LastOrDefault(x => x.Kind == kind);
    }

    public bool RemoveChannel(ChannelKind kind, int idx)
    {
        lock (_mixLock)
        {
            var list = kind == ChannelKind.Input ? State.Inputs : State.Outputs;
            if (idx < 0 || idx >= list.Count || list.Count <= 1) return false;
            if (!list[idx].Removable) return false;
            try
            {
                if (kind == ChannelKind.Input)
                {
                    _sources[idx]?.Dispose();
                    _sources[idx] = null;
                    _inRings[idx].Clear();
                }
                else
                {
                    _devices[idx]?.Dispose();
                    _devices[idx] = null;
                }
            }
            catch { }
            list.RemoveAt(idx);
            for (int i = 0; i < list.Count; i++) list[i].Index = i;

            var nr = new bool[MaxChannels, MaxChannels];
            if (kind == ChannelKind.Input)
            {
                for (int r = 0; r < list.Count; r++)
                for (int c = 0; c < State.Outputs.Count; c++)
                    nr[r, c] = State.Routes[r < idx ? r : r + 1, c];
            }
            else
            {
                for (int r = 0; r < State.Inputs.Count; r++)
                for (int c = 0; c < list.Count; c++)
                    nr[r, c] = State.Routes[r, c < idx ? c : c + 1];
            }
            State.Routes = nr;
            RebuildCaches();
        }
        SaveState(routes: true);
        return true;
    }

    // --------------------------------------------------------------- config API
    public void ApplyInput(int idx)
    {
        lock (_mixLock)
        {
            if (idx >= State.Inputs.Count) return;
            var st = State.Inputs[idx];
            try { _sources[idx]?.Dispose(); } catch { }
            _inRings[idx].Clear();
            _sources[idx] = AudioSourceFactory.Create(st, _inRings[idx]);
            if (_sources[idx] is SoundSource ss && _soundPcm != null) ss.Load(_soundPcm);
            try { _sources[idx].Start(); } catch (Exception ex) { LastError = ex.Message; }
        }
    }

    public void ApplyOutput(int idx)
    {
        lock (_mixLock)
        {
            if (idx >= State.Outputs.Count) return;
            var st = State.Outputs[idx];
            _outRings[idx].Clear();
            // De recording-bus is virtueel: nooit een fysiek apparaat openen. Zonder dit
            // opent hij de standaard speakers en hoor je je eigen microfoon continu terug.
            OutputDevice dev = null;
            if (st.Key != RecordingKey)
            {
                dev = new OutputDevice(_outRings[idx]);
                dev.Open(st.DeviceId);
            }
            var old = _devices[idx];
            _devices[idx] = dev;
            try { old?.Dispose(); } catch { }
        }
    }

    public void SetInput(int idx, Action<AudioChannelState> mutate, bool applySource = false)
    {
        lock (_mixLock)
        {
            if (idx < 0 || idx >= State.Inputs.Count) return;
            mutate(State.Inputs[idx]);
            RebuildCaches();
        }
        if (applySource) ApplyInput(idx);
        SaveStateDebounced(routes: false);
    }

    public void SetOutput(int idx, Action<AudioChannelState> mutate, bool applyDevice = false)
    {
        lock (_mixLock)
        {
            if (idx < 0 || idx >= State.Outputs.Count) return;
            mutate(State.Outputs[idx]);
            RebuildCaches();
        }
        if (applyDevice) ApplyOutput(idx);
        SaveStateDebounced(routes: false);
    }

    public void SetRoute(int input, int output, bool enabled)
    {
        lock (_mixLock)
        {
            if (input < 0 || input >= State.Inputs.Count || output < 0 || output >= State.Outputs.Count) return;
            State.Routes[input, output] = enabled;
        }
        SaveStateDebounced(routes: true);
    }

    private float[] _soundPcm;

    /// <summary>Loads the decoded clip sound into every Sound channel (and remembers it for later channels).</summary>
    public void SetSoundClip(float[] pcm)
    {
        _soundPcm = pcm;
        lock (_mixLock)
        {
            for (int i = 0; i < State.Inputs.Count; i++)
                if (_sources[i] is SoundSource ss) ss.Load(pcm);
        }
    }

    /// <summary>Plays the loaded clip sound on all Sound channels.</summary>
    public void PlayClipSound()
    {
        lock (_mixLock)
        {
            for (int i = 0; i < State.Inputs.Count; i++)
                if (_sources[i] is SoundSource ss) ss.Play();
        }
    }

    /// <summary>Spiegelt de recording-mix naar een (virtueel) uitvoerapparaat, bv. VB-CABLE,
    /// zodat andere apps REPLAYX-geluid als microfoon/ invoer kunnen gebruiken.</summary>
    public bool SetShare(bool enabled, string deviceId)
    {
        lock (_mixLock)
        {
            _shareDeviceId = enabled ? (deviceId ?? "") : "";
            if (!enabled || string.IsNullOrEmpty(_shareDeviceId))
            {
                _shareOn = false;
                try { _shareDev?.Dispose(); } catch { }
                _shareDev = null;
                _shareRing?.Clear();
                return true;
            }
            try { _shareDev?.Dispose(); } catch { }
            var ring = new FloatRing(SampleRate);
            ring.Clear();
            var dev = new OutputDevice(ring);
            dev.Open(_shareDeviceId);
            if (dev.Status.StartsWith("Fout") || dev.Status == "Geen apparaat" || !dev.IsRunning)
            {
                try { dev.Dispose(); } catch { }
                _shareRing = null;
                _shareDev = null;
                _shareOn = false;
                Log($"Delen mislukt: {dev.Status}");
                return false;
            }
            _shareRing = ring;
            _shareDev = dev;
            _shareOn = true;
            Log($"Gedeeld naar: {dev.Status}");
            return true;
        }
    }

    public void SaveAll()
    {
        System.Threading.Interlocked.Exchange(ref _saveDirty, 1);
        System.Threading.Interlocked.Exchange(ref _saveRoutesPending, 1);
        FlushPendingSave();
    }

    /// <summary>Coalesces rapid state changes (faders, toggles) into one database write.</summary>
    private void SaveStateDebounced(bool routes)
    {
        System.Threading.Interlocked.Exchange(ref _saveDirty, 1);
        if (routes) System.Threading.Interlocked.Exchange(ref _saveRoutesPending, 1);
        try
        {
            _saveTimer ??= new System.Threading.Timer(_ => FlushPendingSave(), null,
                System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
            _saveTimer.Change(400, System.Threading.Timeout.Infinite);
        }
        catch { SaveState(routes); }
    }

    public void FlushPendingSave()
    {
        try { _saveTimer?.Change(System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite); } catch { }
        if (System.Threading.Interlocked.Exchange(ref _saveDirty, 0) == 0) return;
        bool routes = System.Threading.Interlocked.Exchange(ref _saveRoutesPending, 0) == 1;
        SaveState(routes);
    }

    private void SaveState(bool routes)
    {
        try { Database.Instance.SaveAudioState(State, routes); }
        catch (Exception ex) { LastError = ex.Message; }
    }

    public void Stop()
    {
        if (!Running) return;
        try { FlushPendingSave(); } catch { }
        _run = false;
        var t = _thread;
        if (t is { IsAlive: true }) t.Join(500);
        lock (_mixLock)
        {
            _micTestActive = false;
            _micTestInput = -1;
            _micTestOutput = -1;
            _micTestVolume = 0;
            _shareOn = false;
            try { _shareDev?.Dispose(); } catch { }
            _shareDev = null;
            _shareRing = null;
        }
        for (int i = 0; i < MaxChannels; i++)
        {
            try { _sources[i]?.Dispose(); } catch { }
            _sources[i] = null;
        }
        for (int i = 0; i < MaxChannels; i++)
        {
            try { _devices[i]?.Dispose(); } catch { }
            _devices[i] = null;
        }
        timeEndPeriod(1);
        Running = false;
        Log("Audio engine gestopt");
    }

    public void Dispose() => Stop();
}
