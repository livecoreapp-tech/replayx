using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace GamingApp.Services;

public static class ProcessHelper
{
    public static (int ExitCode, string Output) Run(string fileName, string arguments,
        int timeoutMs = 60000, string stdin = null, string workingDir = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            Arguments = arguments,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = stdin != null,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = workingDir ?? Environment.CurrentDirectory
        };
        var sb = new StringBuilder();
        using var p = Process.Start(psi);
        if (p == null) return (-1, "kon proces niet starten");
        p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (sb) sb.AppendLine(e.Data); };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        if (stdin != null)
        {
            p.StandardInput.Write(stdin);
            p.StandardInput.Close();
        }
        bool finished = p.WaitForExit(timeoutMs);
        if (!finished)
        {
            try { p.Kill(entireProcessTree: true); } catch { }
            return (-1, "timeout");
        }
        p.WaitForExit(2000);
        lock (sb) return (p.ExitCode, sb.ToString());
    }
}

public sealed class FfmpegInfo
{
    public string FfmpegPath = "";
    public string FfprobePath = "";
    public string Encoder = "libx264";
    public string HwEncoder = "";
    public bool Available => !string.IsNullOrEmpty(FfmpegPath);
    public string VersionLine = "";
}

public static class FFmpegLocator
{
    private static FfmpegInfo _cached;

    public static FfmpegInfo Get()
    {
        if (_cached != null) return _cached;
        _cached = Locate();
        return _cached;
    }

    public static void Reset() => _cached = null;

    private static FfmpegInfo Locate()
    {
        var info = new FfmpegInfo();
        foreach (var dir in CandidateDirs())
        {
            var exe = Path.Combine(dir, "ffmpeg.exe");
            if (File.Exists(exe))
            {
                info.FfmpegPath = exe;
                break;
            }
        }
        if (string.IsNullOrEmpty(info.FfmpegPath))
        {
            var fromPath = FindInPath("ffmpeg.exe");
            if (fromPath != null) info.FfmpegPath = fromPath;
        }

        if (!info.Available) return info;

        foreach (var dir in CandidateDirs())
        {
            var exe = Path.Combine(dir, "ffprobe.exe");
            if (File.Exists(exe)) { info.FfprobePath = exe; break; }
        }
        // let op: FfprobePath is standaard "" (niet null) — ??= zou FindInPath overslaan
        if (string.IsNullOrEmpty(info.FfprobePath))
            info.FfprobePath = FindInPath("ffprobe.exe") ?? "";

        try
        {
            var (code, output) = ProcessHelper.Run(info.FfmpegPath, "-hide_banner -version", 15000);
            info.VersionLine = output.Split('\n')[0].Trim();
            var (_, enc) = ProcessHelper.Run(info.FfmpegPath, "-hide_banner -encoders", 20000);
            foreach (var hw in new[] { "h264_nvenc", "h264_qsv", "h264_amf", "h264_videotoolbox" })
            {
                if (!enc.Contains(hw)) continue;
                if (!CanEncode(info.FfmpegPath, hw)) continue;
                info.HwEncoder = hw;
                break;
            }
            info.Encoder = string.IsNullOrEmpty(info.HwEncoder) ? "libx264" : info.HwEncoder;
        }
        catch { }
        return info;
    }

    /// <summary>Verifies an encoder actually produces packets (nvenc can be listed but fail at runtime).</summary>
    private static bool CanEncode(string ffmpeg, string encoder)
    {
        try
        {
            var (code, _) = ProcessHelper.Run(ffmpeg,
                $"-hide_banner -loglevel error -f lavfi -i \"color=c=black:s=128x72:r=10:d=0.5\" " +
                $"-c:v {encoder} -frames:v 6 -f null -", 15000);
            return code == 0;
        }
        catch { return false; }
    }

    private static IEnumerable<string> CandidateDirs()
    {
        var baseDir = AppContext.BaseDirectory;
        yield return Path.Combine(baseDir, "ffmpeg");
        yield return baseDir;
        yield return Path.Combine(baseDir, "tools");
        yield return @"C:\ffmpeg\bin";
        yield return @"C:\tools\ffmpeg\bin";
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ffmpeg", "bin");
    }

    private static string FindInPath(string fileName)
    {
        try
        {
            var path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    var p = Path.Combine(dir.Trim(), fileName);
                    if (File.Exists(p)) return p;
                }
                catch { }
            }
        }
        catch { }
        return null;
    }

    public static string EncodeArgs(string encoder, int bitrateKbps, int fps)
    {
        return encoder switch
        {
            "h264_nvenc" => $"-c:v h264_nvenc -preset p4 -tune hq -rc vbr -b:v {bitrateKbps}k -maxrate {bitrateKbps * 2}k -bufsize {bitrateKbps * 2}k",
            "h264_qsv" => $"-c:v h264_qsv -b:v {bitrateKbps}k -maxrate {bitrateKbps * 2}k",
            "h264_amf" => $"-c:v h264_amf -usage lowlatency -b:v {bitrateKbps}k -maxrate {bitrateKbps * 2}k",
            "h264_videotoolbox" => $"-c:v h264_videotoolbox -b:v {bitrateKbps}k",
            _ => $"-c:v libx264 -preset veryfast -crf {QualityFromBitrate(bitrateKbps, fps)}",
        };
    }

    private static int QualityFromBitrate(int kbps, int fps)
    {
        if (kbps >= 20000) return 17;
        if (kbps >= 12000) return 19;
        if (kbps >= 8000) return 21;
        if (kbps >= 4000) return 23;
        return 26;
    }

    public static double ProbeDuration(string mediaFile)
    {
        var info = Get();
        if (string.IsNullOrEmpty(info.FfprobePath)) return -1;
        var (code, output) = ProcessHelper.Run(info.FfprobePath,
            $"-v error -show_entries format=duration -of default=noprint_wrappers=1:nokey=1 \"{mediaFile}\"", 15000);
        if (code == 0 && double.TryParse(output.Trim(),
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var d))
            return d;
        return -1;
    }

    public static (int W, int H) ProbeResolution(string mediaFile)
    {
        var info = Get();
        if (string.IsNullOrEmpty(info.FfprobePath)) return (0, 0);
        var (code, output) = ProcessHelper.Run(info.FfprobePath,
            $"-v error -select_streams v:0 -show_entries stream=width,height -of csv=s=x:p=0 \"{mediaFile}\"", 15000);
        if (code == 0)
        {
            var parts = output.Trim().Split('x');
            if (parts.Length == 2 && int.TryParse(parts[0], out var w) && int.TryParse(parts[1], out var h))
                return (w, h);
        }
        return (0, 0);
    }
}
