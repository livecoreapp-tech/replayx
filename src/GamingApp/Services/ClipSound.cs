using System;
using System.IO;
using NAudio.Wave;

namespace GamingApp.Services;

/// <summary>Decodes the clip notification sound to a cached 48 kHz stereo float wav.</summary>
public static class ClipSound
{
    public static string WavPath => Path.Combine(AppPaths.Root, "sounds", "clip.wav");

    public static float[] Load()
    {
        try
        {
            if (!File.Exists(WavPath))
            {
                string src = FindSource();
                if (src == null) return null;
                var ff = FFmpegLocator.Get();
                if (!ff.Available) return null;
                Directory.CreateDirectory(Path.GetDirectoryName(WavPath));
                var (code, _) = ProcessHelper.Run(ff.FfmpegPath,
                    $"-y -i \"{src}\" -ar 48000 -ac 2 -c:a pcm_f32le \"{WavPath}\"", 30000);
                if (code != 0 || !File.Exists(WavPath)) return null;
            }
            return ReadWavFloat(WavPath);
        }
        catch { return null; }
    }

    private static string FindSource()
    {
        string downloads = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        string[] candidates =
        {
            Path.Combine(downloads, "medal-clip-sound.mp3"),
            Path.Combine(AppPaths.Root, "sounds", "medal-clip-sound.mp3"),
            Path.Combine(AppPaths.Root, "sounds", "clip.mp3")
        };
        foreach (var c in candidates)
            if (File.Exists(c)) return c;
        return null;
    }

    private static float[] ReadWavFloat(string path)
    {
        using var reader = new WaveFileReader(path);
        if (reader.WaveFormat.BitsPerSample != 32 ||
            reader.WaveFormat.Encoding != WaveFormatEncoding.IeeeFloat)
            return null;
        int bytes = (int)reader.Length;
        if (bytes <= 0 || bytes > 40_000_000) return null;
        var raw = new byte[bytes];
        int read = 0;
        while (read < bytes)
        {
            int n = reader.Read(raw, read, bytes - read);
            if (n <= 0) break;
            read += n;
        }
        int samples = read / 4;
        if (samples <= 0) return null;
        var pcm = new float[samples];
        Buffer.BlockCopy(raw, 0, pcm, 0, samples * 4);
        return pcm;
    }
}
