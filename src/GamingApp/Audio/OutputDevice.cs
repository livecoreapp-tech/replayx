using System;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace GamingApp.Audio;

public sealed class OutputWaveProvider : IWaveProvider
{
    private readonly FloatRing _ring;
    private readonly SampleConvert _converter = new();
    private float[] _src = new float[8192];
    private float[] _mapped = new float[8192];
    public WaveFormat WaveFormat { get; }

    public OutputWaveProvider(FloatRing ring, WaveFormat deviceFormat)
    {
        _ring = ring;
        WaveFormat = deviceFormat;
    }

    public int Read(byte[] buffer, int offset, int count)
    {
        int blockAlign = Math.Max(1, WaveFormat.BlockAlign);
        int frames = count / blockAlign;
        if (frames <= 0) return 0;

        if (_ring.AvailableFrames > _ring.MaxFrames / 2)
            _ring.DiscardOldest(_ring.AvailableFrames - _ring.MaxFrames / 4);

        double ratio = (double)SampleConvert.EngineRate / WaveFormat.SampleRate;
        int needed = (int)Math.Ceiling(frames * ratio) + 4;
        if (_src.Length < needed * 2) _src = new float[needed * 2];
        int got = _ring.Read(_src, needed);

        float[] data;
        int outFrames;
        if (WaveFormat.SampleRate == SampleConvert.EngineRate)
        {
            data = _src;
            outFrames = frames;
        }
        else
        {
            data = _converter.Resample(_src, got, SampleConvert.EngineRate, WaveFormat.SampleRate, out outFrames);
            if (outFrames > frames) outFrames = frames;
        }

        int dstCh = Math.Max(1, WaveFormat.Channels);
        if (_mapped.Length < frames * dstCh) _mapped = new float[frames * dstCh];

        int usable = Math.Min(outFrames, frames);
        for (int f = 0; f < usable; f++)
        {
            float l = f * 2 < data.Length ? data[f * 2] : 0f;
            float r = f * 2 + 1 < data.Length ? data[f * 2 + 1] : l;
            if (dstCh == 1)
            {
                _mapped[f] = (l + r) * 0.5f;
            }
            else
            {
                _mapped[f * dstCh] = l;
                _mapped[f * dstCh + 1] = r;
                for (int c = 2; c < dstCh; c++) _mapped[f * dstCh + c] = 0f;
            }
        }
        for (int f = usable; f < frames; f++)
        {
            if (dstCh == 1) _mapped[f] = 0f;
            else
            {
                for (int c = 0; c < dstCh; c++) _mapped[f * dstCh + c] = 0f;
            }
        }

        Encode(_mapped, frames * dstCh, buffer, offset, count);
        return frames * blockAlign;
    }

    private void Encode(float[] src, int samples, byte[] dst, int offset, int count)
    {
        if (WaveFormat.Encoding == WaveFormatEncoding.IeeeFloat)
        {
            Buffer.BlockCopy(src, 0, dst, offset, Math.Min(count, samples * 4));
            return;
        }
        if (WaveFormat.BitsPerSample == 16)
        {
            int n = Math.Min(samples, count / 2);
            for (int i = 0; i < n; i++)
            {
                float v = src[i];
                if (v > 1f) v = 1f; else if (v < -1f) v = -1f;
                short s = (short)(v * 32767f);
                dst[offset + i * 2] = (byte)(s & 0xFF);
                dst[offset + i * 2 + 1] = (byte)((s >> 8) & 0xFF);
            }
            return;
        }
        if (WaveFormat.BitsPerSample == 24)
        {
            int n = Math.Min(samples, count / 3);
            for (int i = 0; i < n; i++)
            {
                float v = src[i];
                if (v > 1f) v = 1f; else if (v < -1f) v = -1f;
                int s = (int)(v * 8388607f);
                dst[offset + i * 3] = (byte)(s & 0xFF);
                dst[offset + i * 3 + 1] = (byte)((s >> 8) & 0xFF);
                dst[offset + i * 3 + 2] = (byte)((s >> 16) & 0xFF);
            }
            return;
        }
        if (WaveFormat.BitsPerSample == 32)
        {
            int n = Math.Min(samples, count / 4);
            for (int i = 0; i < n; i++)
            {
                float v = src[i];
                if (v > 1f) v = 1f; else if (v < -1f) v = -1f;
                int s = (int)(v * 2147483647f);
                dst[offset + i * 4] = (byte)(s & 0xFF);
                dst[offset + i * 4 + 1] = (byte)((s >> 8) & 0xFF);
                dst[offset + i * 4 + 2] = (byte)((s >> 16) & 0xFF);
                dst[offset + i * 4 + 3] = (byte)((s >> 24) & 0xFF);
            }
            return;
        }
        Array.Clear(dst, offset, count);
    }
}

public sealed class OutputDevice : IDisposable
{
    private readonly FloatRing _ring;
    private WasapiOut _out;
    private WaveOutEvent _wo;
    private MMDevice _device;
    private string _winMmError = "";
    public string DeviceId { get; private set; } = "";
    public string Status { get; private set; } = "Gestopt";
    public bool IsRunning =>
        (_wo != null && _wo.PlaybackState == PlaybackState.Playing) ||
        (_out != null && _out.PlaybackState == PlaybackState.Playing);

    public OutputDevice(FloatRing ring) => _ring = ring;

    public void Open(string deviceId)
    {
        Close();
        _winMmError = "";
        try
        {
            _device = DeviceList.GetDevice(deviceId, DataFlow.Render);
            if (_device == null)
            {
                Status = "Geen apparaat";
                return;
            }
            DeviceId = _device.ID;

            if (TryOpenWinMm(_device.FriendlyName)) return;

            try
            {
                var fmt = _device.AudioClient.MixFormat;
                var provider = new OutputWaveProvider(_ring, fmt);
                _out = new WasapiOut(_device, AudioClientShareMode.Shared, false, 100);
                _out.Init(provider);
                _out.Play();
                Status = _device.FriendlyName;
            }
            catch (Exception ex)
            {
                Status = "Fout: WinMM[" + _winMmError + "] Wasapi[" + ex.Message + "]";
                Close();
            }
        }
        catch (Exception ex)
        {
            Status = "Fout: " + ex.Message;
            Close();
        }
    }

    private bool TryOpenWinMm(string friendlyName)
    {
        try
        {
            int idx = FindWaveOut(friendlyName);
            if (idx < 0) { _winMmError = "geen waveOut-match voor " + friendlyName; return false; }
            foreach (var wf in new[]
            {
                WaveFormat.CreateIeeeFloatWaveFormat(SampleConvert.EngineRate, 2),
                new WaveFormat(SampleConvert.EngineRate, 16, 2)
            })
            {
                try
                {
                    var provider = new OutputWaveProvider(_ring, wf);
                    var wo = new WaveOutEvent { DeviceNumber = idx, DesiredLatency = 80 };
                    wo.Init(provider);
                    wo.Play();
                    _wo = wo;
                    Status = friendlyName + " (WinMM)";
                    return true;
                }
                catch (Exception ex) { _winMmError = ex.Message; try { _wo?.Dispose(); } catch { } _wo = null; }
            }
            return false;
        }
        catch (Exception ex) { _winMmError = ex.Message; return false; }
    }

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    struct WinMmCaps
    {
        public ushort wMid, wPid;
        public uint vDriverVersion;
        [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szPname;
        public uint dwFormats;
        public ushort wChannels, wReserved1;
        public uint dwSupport;
    }

    [System.Runtime.InteropServices.DllImport("winmm.dll")]
    static extern uint waveOutGetNumDevs();
    [System.Runtime.InteropServices.DllImport("winmm.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern uint waveOutGetDevCaps(uint uDeviceID, ref WinMmCaps caps, uint cb);

    private static int FindWaveOut(string friendlyName)
    {
        if (string.IsNullOrEmpty(friendlyName)) return -1;
        string shortName = friendlyName.Split('(')[0].Trim();
        try
        {
            uint n = waveOutGetNumDevs();
            for (uint i = 0; i < n; i++)
            {
                var caps = new WinMmCaps();
                if (waveOutGetDevCaps(i, ref caps, (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(WinMmCaps))) != 0)
                    continue;
                string name = caps.szPname ?? "";
                if (name.IndexOf(friendlyName, StringComparison.OrdinalIgnoreCase) >= 0 ||
                    (shortName.Length > 3 && name.IndexOf(shortName, StringComparison.OrdinalIgnoreCase) >= 0))
                    return (int)i;
            }
        }
        catch { }
        return -1;
    }

    public void Close()
    {
        try { _wo?.Stop(); } catch { }
        try { _wo?.Dispose(); } catch { }
        _wo = null;
        try { _out?.Stop(); } catch { }
        try { _out?.Dispose(); } catch { }
        _out = null;
        try { _device?.Dispose(); } catch { }
        _device = null;
    }

    public void Dispose() => Close();
}
