using System;
using NAudio.Wave;

namespace GamingApp.Audio;

/// <summary>Converts arbitrary PCM payloads to engine format (float32, stereo, engine rate) with stateful resampling.</summary>
public sealed class SampleConvert
{
    public const int EngineRate = 48000;
    public const int EngineChannels = 2;

    private readonly object _lock = new();
    private float[] _carry = new float[8192];
    private int _carryFrames;
    private double _pos;
    private float[] _lastFrame = new float[2];

    public static float[] Decode(byte[] buffer, int offset, int bytes, WaveFormat fmt)
    {
        int block = fmt.BlockAlign;
        if (block <= 0) block = fmt.Channels * (fmt.BitsPerSample / 8);
        int frames = bytes / block;
        var dst = new float[frames * fmt.Channels];
        int ch = fmt.Channels;

        if (fmt.Encoding == WaveFormatEncoding.IeeeFloat)
        {
            int floats = bytes / 4;
            float[] tmp = new float[floats];
            Buffer.BlockCopy(buffer, offset, tmp, 0, floats * 4);
            Array.Copy(tmp, dst, Math.Min(floats, dst.Length));
        }
        else if (fmt.BitsPerSample == 16)
        {
            for (int i = 0; i < frames * ch; i++)
            {
                int b = offset + i * 2;
                short v = (short)(buffer[b] | (buffer[b + 1] << 8));
                dst[i] = v / 32768f;
            }
        }
        else if (fmt.BitsPerSample == 32 && fmt.Encoding == WaveFormatEncoding.Pcm)
        {
            for (int i = 0; i < frames * ch; i++)
            {
                int b = offset + i * 4;
                int v = buffer[b] | (buffer[b + 1] << 8) | (buffer[b + 2] << 16) | (buffer[b + 3] << 24);
                dst[i] = v / 2147483648f;
            }
        }
        else if (fmt.BitsPerSample == 24)
        {
            for (int i = 0; i < frames * ch; i++)
            {
                int b = offset + i * 3;
                int v = (buffer[b] << 8) | (buffer[b + 1] << 16) | (buffer[b + 2] << 24);
                dst[i] = (v >> 8) / 8388608f;
            }
        }
        else if (fmt.BitsPerSample == 8)
        {
            for (int i = 0; i < frames * ch; i++)
                dst[i] = (buffer[offset + i] - 128) / 128f;
        }
        return dst;
    }

    /// <summary>Stateful: decodes, maps channels to stereo and resamples to the engine rate.</summary>
    public float[] ToEngine(byte[] buffer, int offset, int bytes, WaveFormat fmt, out int frames)
    {
        var f = Decode(buffer, offset, bytes, fmt);
        int inFrames = f.Length / Math.Max(1, fmt.Channels);
        var stereo = ToStereo(f, inFrames, fmt.Channels);
        var res = Resample(stereo, inFrames, fmt.SampleRate, EngineRate, out frames);
        return res;
    }

    public static float[] ToStereo(float[] src, int frames, int channels)
    {
        if (channels == 2) return src;
        var dst = new float[frames * 2];
        if (channels == 1)
        {
            for (int i = 0; i < frames; i++)
            {
                dst[i * 2] = src[i];
                dst[i * 2 + 1] = src[i];
            }
        }
        else
        {
            for (int i = 0; i < frames; i++)
            {
                dst[i * 2] = src[i * channels];
                dst[i * 2 + 1] = channels > 1 ? src[i * channels + 1] : src[i * channels];
            }
        }
        return dst;
    }

    /// <summary>Stateful linear resampler for interleaved stereo data.</summary>
    public float[] Resample(float[] src, int srcFrames, int srcRate, int dstRate, out int outFrames)
    {
        if (srcRate == dstRate)
        {
            outFrames = srcFrames;
            return src;
        }

        lock (_lock)
        {
            int total = _carryFrames + srcFrames;
            if (_carry.Length < total * 2)
                Array.Resize(ref _carry, Math.Max(_carry.Length * 2, total * 2));
            Buffer.BlockCopy(src, 0, _carry, _carryFrames * 2, srcFrames * 2);
            int avail = total;

            double ratio = (double)srcRate / dstRate;
            int estimated = (int)((avail - _pos) / ratio) + 4;
            if (estimated < 0) estimated = 0;
            var output = new float[Math.Max(estimated, 1) * 2];
            int written = 0;

            while (_pos + ratio < avail - 1)
            {
                int i0 = (int)_pos;
                double frac = _pos - i0;
                if (i0 < 0) { i0 = 0; frac = 0; }
                float l0 = _carry[i0 * 2], r0 = _carry[i0 * 2 + 1];
                float l1 = _carry[i0 * 2 + 2], r1 = _carry[i0 * 2 + 3];
                output[written * 2] = (float)(l0 + (l1 - l0) * frac);
                output[written * 2 + 1] = (float)(r0 + (r1 - r0) * frac);
                written++;
                _pos += ratio;
            }

            int consumed = (int)_pos;
            if (consumed > 0)
            {
                int remain = avail - consumed;
                Buffer.BlockCopy(_carry, consumed * 2, _carry, 0, remain * 2);
                _carryFrames = remain;
                _pos -= consumed;
            }
            else
            {
                _carryFrames = avail;
            }

            outFrames = written;
            return output;
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _carryFrames = 0;
            _pos = 0;
        }
    }
}
