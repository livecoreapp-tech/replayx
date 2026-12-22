using System;

namespace GamingApp.Audio;

public sealed class FloatRing
{
    private readonly float[] _buf;
    private readonly object _lock = new();
    private int _read;
    private int _count;
    public int MaxFrames { get; }

    public FloatRing(int maxFrames)
    {
        MaxFrames = maxFrames;
        _buf = new float[maxFrames * 2];
    }

    public int AvailableFrames { get { lock (_lock) return _count; } }

    public void Write(float[] src, int srcOffsetSamples, int frames)
    {
        if (frames <= 0) return;
        lock (_lock)
        {
            int free = MaxFrames - _count;
            if (frames > free)
            {
                int drop = frames - free;
                _read = (_read + drop * 2) % _buf.Length;
                _count -= drop;
            }
            int write = ((_read + _count * 2) % _buf.Length);
            for (int f = 0; f < frames; f++)
            {
                int w = write + f * 2;
                if (w >= _buf.Length) w -= _buf.Length;
                int s = srcOffsetSamples + f * 2;
                _buf[w] = src[s];
                _buf[w + 1] = src[s + 1];
            }
            _count += frames;
        }
    }

    public int Read(float[] dst, int frames)
    {
        lock (_lock)
        {
            int n = Math.Min(frames, _count);
            for (int f = 0; f < n; f++)
            {
                int r = _read + f * 2;
                if (r >= _buf.Length) r -= _buf.Length;
                dst[f * 2] = _buf[r];
                dst[f * 2 + 1] = _buf[r + 1];
            }
            _read = (_read + n * 2) % _buf.Length;
            _count -= n;
            for (int f = n; f < frames; f++)
            {
                dst[f * 2] = 0f;
                dst[f * 2 + 1] = 0f;
            }
            return n;
        }
    }

    public void DiscardOldest(int frames)
    {
        lock (_lock)
        {
            int n = Math.Min(frames, _count);
            _read = (_read + n * 2) % _buf.Length;
            _count -= n;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _read = 0;
            _count = 0;
        }
    }
}
