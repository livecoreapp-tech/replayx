using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using GamingApp.Models;
using GamingApp.Services;

namespace GamingApp.Recorder;

/// <summary>Rolling WAV buffer fed by the recording bus of the audio engine.</summary>
public sealed class AudioRingRecorder : IDisposable
{
    public const int Rate = 48000;
    public const int Channels = 2;

    private readonly object _lock = new();
    private readonly List<MediaSegment> _segments = new();
    private FileStream _stream;
    private long _dataBytes;
    private int _framesInFile;
    private int _segmentFrames = Rate * 10;
    private long _index;
    private long _indexBase;
    private DateTime _sessionStartUtc;
    private volatile bool _running;
    private readonly float[] _pending = new float[16384];
    private int _pendingCount;
    private RecordingSettings _settings;

    public bool IsRunning => _running;
    public DateTime SessionStartUtc => _sessionStartUtc;
    public string LastError { get; private set; } = "";

    public void Start(int segmentSeconds = 10, RecordingSettings settings = null)
    {
        Stop();
        _settings = settings ?? new RecordingSettings();
        _segmentFrames = Rate * Math.Clamp(segmentSeconds, 5, 60);
        _sessionStartUtc = DateTime.UtcNow;
        _indexBase = SegmentNaming.PickWritableStart(AppPaths.AudioBufferDir, "aseg_{0:D5}.wav", 1);
        _index = _indexBase;
        _framesInFile = 0;
        _dataBytes = 0;
        _pendingCount = 0;
        lock (_lock) _segments.Clear();
        ClearDir();
        _running = true;
        OpenNext();
    }

    private void ClearDir()
    {
        try
        {
            foreach (var f in Directory.GetFiles(AppPaths.AudioBufferDir, "aseg_*.wav"))
                try { File.Delete(f); } catch { }
        }
        catch { }
    }

    private void OpenNext()
    {
        try
        {
            string path = Path.Combine(AppPaths.AudioBufferDir, $"aseg_{_index:D5}.wav");
            _stream = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.Read);
            WriteHeader(_stream, 0);
            long pos = _index - _indexBase;
            var seg = new MediaSegment
            {
                Path = path,
                StartUtc = _sessionStartUtc.AddSeconds(pos * (_segmentFrames / (double)Rate)),
                EndUtc = _sessionStartUtc.AddSeconds((pos + 1) * (_segmentFrames / (double)Rate))
            };
            lock (_lock) _segments.Add(seg);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            _stream = null;
        }
    }

    /// <summary>Called from the audio engine mix thread with float32 stereo frames.</summary>
    public void OnTap(float[] samples)
    {
        if (!_running || samples == null || samples.Length < 2) return;
        int frames = samples.Length / 2;
        try
        {
            if (_pendingCount + frames * 2 > _pending.Length)
                Flush();
            Array.Copy(samples, 0, _pending, _pendingCount, frames * 2);
            _pendingCount += frames * 2;
            if (_pendingCount >= Rate / 2) Flush();
        }
        catch (Exception ex) { LastError = ex.Message; }
    }

    private void Flush()
    {
        if (_pendingCount == 0) return;
        var buf = new byte[_pendingCount * 2];
        for (int i = 0; i < _pendingCount; i++)
        {
            float v = _pending[i];
            if (v > 1f) v = 1f; else if (v < -1f) v = -1f;
            short s = (short)(v * 32767f);
            buf[i * 2] = (byte)(s & 0xFF);
            buf[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
        }
        _pendingCount = 0;

        lock (_lock)
        {
            if (_stream == null) return;
            try
            {
                _stream.Write(buf, 0, buf.Length);
                _dataBytes += buf.Length;
                WriteHeader(_stream, _dataBytes);
                int newFrames = buf.Length / 4;
                _framesInFile += newFrames;
                if (_framesInFile >= _segmentFrames)
                {
                    FinalizeCurrent();
                    _index++;
                    OpenNext();
                }
                PruneLocked();
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
            }
        }
    }

    private void FinalizeCurrent()
    {
        if (_stream == null) return;
        try
        {
            WriteHeader(_stream, _dataBytes);
            _stream.Flush();
            _stream.Dispose();
        }
        catch { }
        _stream = null;
        _framesInFile = 0;
        _dataBytes = 0;
    }

    private static void WriteHeader(Stream s, long dataBytes)
    {
        long riffSize = 36 + dataBytes;
        var h = new byte[44];
        void W(int off, string txt) { for (int i = 0; i < txt.Length; i++) h[off + i] = (byte)txt[i]; }
        void U32(int off, long v)
        {
            h[off] = (byte)(v & 0xFF); h[off + 1] = (byte)((v >> 8) & 0xFF);
            h[off + 2] = (byte)((v >> 16) & 0xFF); h[off + 3] = (byte)((v >> 24) & 0xFF);
        }
        W(0, "RIFF"); U32(4, riffSize); W(8, "WAVE");
        W(12, "fmt "); U32(16, 16);
        h[20] = 1; h[21] = 0;              // PCM
        h[22] = (byte)Channels; h[23] = 0; // channels
        U32(24, Rate);                     // sample rate
        U32(28, Rate * Channels * 2);      // byte rate
        h[32] = (byte)(Channels * 2); h[33] = 0;
        h[34] = 16; h[35] = 0;
        W(36, "data"); U32(40, dataBytes);
        long pos = s.Position;
        s.Position = 0;
        s.Write(h, 0, h.Length);
        s.Position = Math.Max(44, pos);
    }

    private void PruneLocked()
    {
        double keep = (_settings?.BufferMinutes ?? 3) * 60.0 + _segmentFrames / (double)Rate * 3;
        DateTime minKeep = DateTime.UtcNow.AddSeconds(-keep);
        for (int i = _segments.Count - 1; i >= 0; i--)
        {
            if (_segments[i].EndUtc < minKeep)
            {
                try { File.Delete(_segments[i].Path); } catch { }
                _segments.RemoveAt(i);
            }
        }
        int maxSegs = (int)Math.Ceiling(keep / (_segmentFrames / (double)Rate)) + 4;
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
                .Where(s => File.Exists(s.Path) && s.EndUtc > fromUtc && s.StartUtc < toUtc)
                .OrderBy(s => s.StartUtc)
                .ToList();
        }
    }

    public void Stop()
    {
        if (!_running) return;
        _running = false;
        try { Flush(); } catch { }
        lock (_lock)
        {
            FinalizeCurrent();
            _segments.Clear();
        }
    }

    public void Dispose() => Stop();
}
