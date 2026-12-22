using System;
using System.Runtime.InteropServices;
using System.Threading;
using NAudio.Wave;

namespace GamingApp.Audio;

/// <summary>
/// Per-process WASAPI loopback capture (Windows 10 2004+) using
/// ActivateAudioInterfaceAsync with the VAD\Process_Loopback virtual device.
/// </summary>
public sealed class ProcessLoopbackCapture : IDisposable
{
    private const string VirtualDevice = "VAD\\Process_Loopback";
    private const int AudclntStreamflagsLoopback = 0x00080000;
    private const int AudclntStreamflagsAutoConvertPcm = unchecked((int)0x80000000);
    private const int AudclntStreamflagsSrcDefaultQuality = 0x08000000;
    private const uint AudclntBufferflagSilence = 0x2;

    private static readonly Guid IidAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
    private static readonly Guid IidAudioCaptureClient = new("C8ADBD64-E71E-48a0-A4DE-185C395CD317");

    private IAudioClient _audioClient;
    private IAudioCaptureClient _captureClient;
    private Thread _thread;
    private volatile bool _running;
    private WaveFormat _format = WaveFormat.CreateIeeeFloatWaveFormat(SampleConvert.EngineRate, 2);
    private int _hr;

    public WaveFormat Format => _format;
    public bool IsRunning => _running;
    public int LastError => _hr;
    public static bool IsSupported => Environment.OSVersion.Version.Build >= 19041;

    public bool Start(uint processId, Action<byte[], int> onSamples)
    {
        if (!IsSupported) { _hr = -1; return false; }
        _hr = 0;

        int size = Marshal.SizeOf(typeof(AudioClientActivationParams));
        IntPtr paramsPtr = Marshal.AllocHGlobal(size);
        IntPtr pvPtr = IntPtr.Zero;
        try
        {
            var activation = new AudioClientActivationParams
            {
                ActivationType = 1, // AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK
                ProcessLoopbackParams = new AudioClientProcessLoopbackParams
                {
                    TargetProcessId = processId,
                    ProcessLoopbackMode = 0 // include target process tree
                }
            };
            Marshal.StructureToPtr(activation, paramsPtr, false);

            var pv = new PropVariantBlob { vt = 65 /*VT_BLOB*/, cbSize = (uint)size, pBlobData = paramsPtr };
            pvPtr = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(PropVariantBlob)));
            Marshal.StructureToPtr(pv, pvPtr, false);

            var handler = new CompletionHandler();
            var riid = IidAudioClient;
            int hr = Native.ActivateAudioInterfaceAsync(VirtualDevice, ref riid, pvPtr, handler, out _);
            if (hr < 0) { _hr = hr; return false; }
            if (!handler.Wait(5000)) { _hr = -1; return false; }
            if (handler.HResult < 0 || handler.AudioClient == null)
            {
                _hr = handler.HResult != 0 ? handler.HResult : -2;
                return false;
            }
            _audioClient = handler.AudioClient;
        }
        finally
        {
            if (pvPtr != IntPtr.Zero) Marshal.FreeHGlobal(pvPtr);
            Marshal.FreeHGlobal(paramsPtr);
        }

        _format = WaveFormat.CreateIeeeFloatWaveFormat(SampleConvert.EngineRate, 2);
        int hrInit = _audioClient.Initialize(0,
            AudclntStreamflagsLoopback | AudclntStreamflagsAutoConvertPcm | AudclntStreamflagsSrcDefaultQuality,
            0, 0, _format, IntPtr.Zero);
        if (hrInit < 0)
        {
            var fallback = new WaveFormat(44100, 16, 2);
            hrInit = _audioClient.Initialize(0,
                AudclntStreamflagsLoopback | AudclntStreamflagsAutoConvertPcm, 0, 0, fallback, IntPtr.Zero);
            if (hrInit < 0) { _hr = hrInit; Cleanup(); return false; }
            _format = fallback;
        }

        var iidCapture = IidAudioCaptureClient;
        int hrService = _audioClient.GetService(ref iidCapture, out IntPtr pCapture);
        if (hrService < 0 || pCapture == IntPtr.Zero) { _hr = hrService; Cleanup(); return false; }
        try
        {
            _captureClient = (IAudioCaptureClient)Marshal.GetObjectForIUnknown(pCapture);
        }
        finally
        {
            Marshal.Release(pCapture);
        }

        int hrStart = _audioClient.Start();
        if (hrStart < 0) { _hr = hrStart; Cleanup(); return false; }

        _running = true;
        _thread = new Thread(() => Pump(onSamples)) { IsBackground = true, Name = $"procloop-{processId}" };
        _thread.Start();
        return true;
    }

    private void Pump(Action<byte[], int> onSamples)
    {
        int block = _format.Channels * Math.Max(1, _format.BitsPerSample / 8);
        var scratch = new byte[48000 * 8];
        while (_running)
        {
            int hr = _captureClient.GetNextPacketSize(out uint packet);
            if (hr < 0) break;
            while (hr >= 0 && packet > 0)
            {
                hr = _captureClient.GetBuffer(out IntPtr data, out uint frames, out uint flags, out _, out _);
                if (hr < 0) break;
                int bytes = (int)(frames * (uint)block);
                if (data != IntPtr.Zero && bytes > 0 && bytes <= scratch.Length)
                {
                    Marshal.Copy(data, scratch, 0, bytes);
                    if ((flags & AudclntBufferflagSilence) != 0) Array.Clear(scratch, 0, bytes);
                    try { onSamples(scratch, bytes); } catch { }
                }
                _captureClient.ReleaseBuffer(frames);
                hr = _captureClient.GetNextPacketSize(out packet);
            }
            Thread.Sleep(10);
        }
    }

    private void Cleanup()
    {
        _running = false;
        if (_captureClient != null)
        {
            try { _audioClient?.Stop(); } catch { }
            try { Marshal.ReleaseComObject(_captureClient); } catch { }
            _captureClient = null;
        }
        if (_audioClient != null)
        {
            try { Marshal.ReleaseComObject(_audioClient); } catch { }
            _audioClient = null;
        }
    }

    public void Dispose()
    {
        _running = false;
        var t = _thread;
        if (t is { IsAlive: true }) t.Join(600);
        Cleanup();
    }

    // ---------------------------------------------------------------- COM glue
    private sealed class CompletionHandler : IActivateAudioInterfaceCompletionHandler
    {
        private readonly ManualResetEventSlim _done = new(false);
        public IAudioClient AudioClient;
        public int HResult;

        public bool Wait(int ms) => _done.Wait(ms);

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation operation)
        {
            int hr = operation.GetActivateResult(out int activateResult, out object obj);
            HResult = hr < 0 ? hr : activateResult;
            if (HResult >= 0) AudioClient = obj as IAudioClient;
            _done.Set();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientActivationParams
    {
        public int ActivationType;
        public AudioClientProcessLoopbackParams ProcessLoopbackParams;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientProcessLoopbackParams
    {
        public uint TargetProcessId;
        public int ProcessLoopbackMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariantBlob
    {
        public ushort vt;
        public ushort wReserved1;
        public ushort wReserved2;
        public ushort wReserved3;
        public uint cbSize;
        public IntPtr pBlobData;
    }

    [ComImport, Guid("49899C00-564C-4F4E-A302-A2B980BFC7C0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceCompletionHandler
    {
        void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
    }

    [ComImport, Guid("72AA3152-23D4-482D-A2C1-CAE19FB960D6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateAudioInterfaceAsyncOperation
    {
        int GetActivateResult(out int activateResult,
            [MarshalAs(UnmanagedType.Interface)] out object activatedInterface);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, int streamFlags, long bufferDuration, long periodicity,
            [In] WaveFormat format, IntPtr audioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint bufferFrameCount);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint numPaddingFrames);
        [PreserveSig] int IsFormatSupported(int shareMode, [In] WaveFormat format, out IntPtr closestMatch);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultDevicePeriod, out long minimumDevicePeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr eventHandle);
        [PreserveSig] int GetService(ref Guid riid, out IntPtr service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr buffer, out uint numFramesToRead, out uint flags,
            out long devicePosition, out long qpcPosition);
        [PreserveSig] int ReleaseBuffer(uint numFramesRead);
        [PreserveSig] int GetNextPacketSize(out uint numFramesInNextPacket);
    }

    private static class Native
    {
        [DllImport("mmdevapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        public static extern int ActivateAudioInterfaceAsync(
            string deviceInterfacePath,
            ref Guid riid,
            IntPtr activationParams,
            [MarshalAs(UnmanagedType.Interface)] IActivateAudioInterfaceCompletionHandler completionHandler,
            out IntPtr activationOperation);
    }
}
