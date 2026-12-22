using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using GamingApp.Audio;
using GamingApp.Detection;
using GamingApp.Models;
using GamingApp.Recorder;
using GamingApp.Services;

namespace GamingApp.Events;

public sealed class EventSignal
{
    public string EventKey = "";
    public string Detail = "";
    public string Source = "";
    public DateTime TimestampUtc = DateTime.UtcNow;
}

public sealed class DetectionContext
{
    public GameInfo Game;
    public List<EventRule> Rules = new();
    public AudioEngine Audio;
    public Action<EventSignal> Emit;
    public Action<string> Log;
}

public interface IEventDetector : IDisposable
{
    string Kind { get; }
    void Start(DetectionContext ctx);
    void Stop();
}

// --------------------------------------------------------------------- log tail
public sealed class LogFileDetector : IEventDetector
{
    private sealed class FileState
    {
        public string Path;
        public long Pos;
        public string Leftover = "";
        public bool Started;
        public List<(EventRule Rule, Regex Rx)> Rules = new();
    }

    private readonly Dictionary<string, FileState> _files = new(StringComparer.OrdinalIgnoreCase);
    private DetectionContext _ctx;
    private Thread _thread;
    private volatile bool _run;

    public string Kind => "log";

    public void Start(DetectionContext ctx)
    {
        _ctx = ctx;
        foreach (var rule in ctx.Rules.Where(r => r.Source == "log" && !string.IsNullOrWhiteSpace(r.Pattern)))
        {
            var path = Database.ExpandPath(rule.Path);
            if (string.IsNullOrWhiteSpace(path)) continue;
            if (!_files.TryGetValue(path, out var st))
            {
                st = new FileState { Path = path };
                _files[path] = st;
            }
            Regex rx = null;
            try { rx = new Regex(rule.Pattern, RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(250)); }
            catch (Exception ex) { ctx.Log?.Invoke($"Regex fout ({rule.EventKey}): {ex.Message}"); }
            if (rx != null) st.Rules.Add((rule, rx));
        }
        if (_files.Count == 0) return;
        _run = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "log-detect" };
        _thread.Start();
    }

    private void Loop()
    {
        foreach (var st in _files.Values)
        {
            try
            {
                if (File.Exists(st.Path))
                    st.Pos = new FileInfo(st.Path).Length;
            }
            catch { st.Pos = 0; }
            st.Started = true;
        }

        while (_run)
        {
            foreach (var st in _files.Values)
            {
                try { ReadNew(st); }
                catch (Exception ex) { _ctx?.Log?.Invoke("Log detect: " + ex.Message); }
            }
            Thread.Sleep(500);
        }
    }

    private void ReadNew(FileState st)
    {
        if (!File.Exists(st.Path)) return;
        using var fs = new FileStream(st.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length < st.Pos) st.Pos = 0; // truncated or rotated
        if (fs.Length == st.Pos) return;
        fs.Seek(st.Pos, SeekOrigin.Begin);
        var buf = new byte[fs.Length - st.Pos];
        int read = fs.Read(buf, 0, buf.Length);
        st.Pos += read;
        string text = st.Leftover + Encoding.UTF8.GetString(buf, 0, read);
        int lastNl = text.LastIndexOf('\n');
        if (lastNl < 0)
        {
            st.Leftover = text;
            return;
        }
        st.Leftover = text[(lastNl + 1)..];
        var lines = text[..(lastNl + 1)].Split('\n');
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0) continue;
            foreach (var (rule, rx) in st.Rules)
            {
                if (!rule.Enabled) continue;
                try
                {
                    if (rx.IsMatch(line))
                        _ctx?.Emit?.Invoke(new EventSignal { EventKey = rule.EventKey, Source = "log", Detail = Trunc(line, 200), TimestampUtc = DateTime.UtcNow });
                }
                catch { }
            }
        }
    }

    private static string Trunc(string s, int n) => s.Length <= n ? s : s[..n];

    public void Stop()
    {
        _run = false;
        var t = _thread;
        if (t is { IsAlive: true }) t.Join(800);
    }

    public void Dispose() => Stop();
}

// ------------------------------------------------------------------ audio cues
public sealed class AudioEventDetector : IEventDetector
{
    private sealed class Rule
    {
        public EventRule Config;
        public double Threshold = 0.5;
        public double MinGap = 4;
        public int Channel = 1;
        public double Fast;
        public double Baseline = 0.02;
        public double QuietRatio = 0.5;
        public DateTime Last = DateTime.MinValue;
        public readonly List<(double T, double Rms)> Hist = new();
    }

    private readonly List<Rule> _rules = new();
    private DetectionContext _ctx;
    private volatile bool _run;

    public string Kind => "audio";

    public void Start(DetectionContext ctx)
    {
        _ctx = ctx;
        foreach (var r in ctx.Rules.Where(r => r.Source == "audio" && r.Enabled))
        {
            var rule = new Rule { Config = r };
            try
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(r.Options) ? "{}" : r.Options);
                if (doc.RootElement.TryGetProperty("threshold", out var t)) rule.Threshold = t.GetDouble();
                if (doc.RootElement.TryGetProperty("min_gap", out var g)) rule.MinGap = g.GetDouble();
                if (doc.RootElement.TryGetProperty("channel", out var c)) rule.Channel = c.GetInt32();
                if (doc.RootElement.TryGetProperty("quiet_ratio", out var q)) rule.QuietRatio = q.GetDouble();
            }
            catch { }
            _rules.Add(rule);
        }
        if (_rules.Count == 0) return;
        _run = true;
        int ch = Math.Clamp(_rules[0].Channel, 0, 4);
        _ctx.Audio?.SetInputTap(ch, OnTap);
        if (_rules.Any(r => r.Channel != ch))
        {
            foreach (var grp in _rules.GroupBy(r => r.Channel))
            {
                if (grp.Key == ch) continue;
                _ctx.Audio?.SetInputTap(grp.Key, OnTap);
            }
        }
    }

    private void OnTap(float[] samples)
    {
        if (!_run || samples == null || samples.Length == 0) return;
        double sum = 0;
        for (int i = 0; i < samples.Length; i++) sum += samples[i] * samples[i];
        double rms = Math.Sqrt(sum / samples.Length);
        var now = DateTime.UtcNow;
        double nowS = now.Ticks / 1e7;

        Rule best = null;
        double bestSpec = -1;
        foreach (var r in _rules)
        {
            r.Fast = Math.Max(rms, r.Fast * 0.86);
            r.Baseline = r.Baseline * 0.998 + rms * 0.002;
            r.Hist.Add((nowS, rms));
            while (r.Hist.Count > 0 && nowS - r.Hist[0].T > 2.0) r.Hist.RemoveAt(0);

            if (r.Fast < r.Threshold) continue;
            if (r.Fast < r.Baseline * 1.5) continue;
            if ((now - r.Last).TotalSeconds < r.MinGap) continue;
            if (!QuietBefore(r, nowS)) continue;
            // meest specifieke match wint (hoogste threshold) zodat luide piek
            // het bijzondere event krijgt en niet alle events tegelijk vuren
            if (r.Threshold > bestSpec)
            {
                bestSpec = r.Threshold;
                best = r;
            }
        }
        if (best == null) return;
        double sterkte = best.Fast / best.Threshold;
        best.Last = now;
        best.Fast = 0;
        _ctx?.Emit?.Invoke(new EventSignal
        {
            EventKey = best.Config.EventKey,
            Source = "audio",
            Detail = $"rms={rms:F3} sterkte={sterkte:F2}",
            TimestampUtc = now
        });
    }

    /// <summary>Eist dat het geluid vlak voor de piek rustig was; filters continue
    /// muziek/praat/lawaai waardoor alleen een knal uit rustigere omgeving telt.</summary>
    private static bool QuietBefore(Rule r, double nowS)
    {
        double lo = nowS - 1.5, hi = nowS - 0.5;
        double sum = 0;
        int n = 0;
        foreach (var (t, v) in r.Hist)
        {
            if (t < lo || t > hi) continue;
            sum += v;
            n++;
        }
        if (n < 5) return true;
        return sum / n < r.Threshold * r.QuietRatio;
    }

    public void Stop()
    {
        _run = false;
        _ctx?.Audio?.SetInputTap(0, null);
        _ctx?.Audio?.SetInputTap(1, null);
        _ctx?.Audio?.SetInputTap(2, null);
        _ctx?.Audio?.SetInputTap(3, null);
        _ctx?.Audio?.SetInputTap(4, null);
    }

    public void Dispose() => Stop();
}

// --------------------------------------------------------------------- OCR
public sealed class OcrDetector : IEventDetector
{
    private sealed class Rule
    {
        public EventRule Config;
        public Regex Rx;
        public double Interval = 1.5;
        public Rectangle Region = Rectangle.Empty;
    }

    private readonly List<Rule> _rules = new();
    private DetectionContext _ctx;
    private Thread _thread;
    private volatile bool _run;

    public string Kind => "ocr";

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    private static int GetScreenW() => GetSystemMetrics(0);
    private static int GetScreenH() => GetSystemMetrics(1);

    public void Start(DetectionContext ctx)
    {
        _ctx = ctx;
        foreach (var r in ctx.Rules.Where(r => r.Source == "ocr" && r.Enabled && !string.IsNullOrWhiteSpace(r.Pattern)))
        {
            var rule = new Rule { Config = r };
            try { rule.Rx = new Regex(r.Pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(300)); }
            catch { continue; }
            try
            {
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(r.Options) ? "{}" : r.Options);
                if (doc.RootElement.TryGetProperty("interval", out var iv)) rule.Interval = Math.Max(0.5, iv.GetDouble());
                if (doc.RootElement.TryGetProperty("region", out var reg))
                {
                    var parts = reg.GetString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    if (parts.Length == 4)
                        rule.Region = new Rectangle(int.Parse(parts[0]), int.Parse(parts[1]), int.Parse(parts[2]), int.Parse(parts[3]));
                }
            }
            catch { }
            if (rule.Region.Width <= 0)
                rule.Region = new Rectangle(0, 0, GetScreenW(),
                    GetScreenH());
            _rules.Add(rule);
        }
        if (_rules.Count == 0) return;
        _run = true;
        _thread = new Thread(Loop) { IsBackground = true, Name = "ocr-detect" };
        _thread.Start();
    }

    private async void Loop()
    {
        Windows.Media.Ocr.OcrEngine engine = null;
        try
        {
            engine = Windows.Media.Ocr.OcrEngine.TryCreateFromUserProfileLanguages();
        }
        catch (Exception ex)
        {
            _ctx?.Log?.Invoke("OCR niet beschikbaar: " + ex.Message);
        }
        if (engine == null)
        {
            _run = false;
            _ctx?.Log?.Invoke("OCR engine niet beschikbaar (taalpakket ontbreekt?)");
            return;
        }

        while (_run)
        {
            foreach (var r in _rules)
            {
                if (!_run) break;
                try
                {
                    var text = await RecognizeAsync(engine, r.Region);
                    if (string.IsNullOrEmpty(text)) continue;
                    foreach (var line in text.Split('\n'))
                    {
                        if (r.Rx.IsMatch(line))
                        {
                            _ctx?.Emit?.Invoke(new EventSignal
                            {
                                EventKey = r.Config.EventKey,
                                Source = "ocr",
                                Detail = line.Trim(),
                                TimestampUtc = DateTime.UtcNow
                            });
                        }
                    }
                }
                catch (Exception ex) { _ctx?.Log?.Invoke("OCR fout: " + ex.Message); }
                await System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(r.Interval));
            }
            if (_rules.Count == 0) break;
            await System.Threading.Tasks.Task.Delay(200);
        }
    }

    private static async System.Threading.Tasks.Task<string> RecognizeAsync(
        Windows.Media.Ocr.OcrEngine engine, Rectangle region)
    {
        int w = Math.Max(32, region.Width);
        int h = Math.Max(32, region.Height);
        if (w > Windows.Media.Ocr.OcrEngine.MaxImageDimension || h > Windows.Media.Ocr.OcrEngine.MaxImageDimension)
        {
            double scale = Math.Min((double)Windows.Media.Ocr.OcrEngine.MaxImageDimension / w, (double)Windows.Media.Ocr.OcrEngine.MaxImageDimension / h);
            w = (int)(w * scale);
            h = (int)(h * scale);
        }

        using var bmp = new Bitmap(w, h);
        using (var g = Graphics.FromImage(bmp))
        {
            g.CopyFromScreen(region.X, region.Y, 0, 0, new Size(w, h), CopyPixelOperation.SourceCopy);
        }

        var data = bmp.LockBits(new Rectangle(0, 0, w, h), System.Drawing.Imaging.ImageLockMode.ReadOnly,
            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        var pixels = new byte[Math.Abs(data.Stride) * h];
        System.Runtime.InteropServices.Marshal.Copy(data.Scan0, pixels, 0, pixels.Length);
        bmp.UnlockBits(data);

        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(
            Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Bgra8,
            Windows.Graphics.Imaging.BitmapAlphaMode.Premultiplied, (uint)w, (uint)h, 96, 96, pixels);
        await encoder.FlushAsync();
        stream.Seek(0);
        var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream);
        var software = await decoder.GetSoftwareBitmapAsync();
        var result = await engine.RecognizeAsync(software);
        return result?.Text ?? "";
    }

    public void Stop()
    {
        _run = false;
        var t = _thread;
        if (t is { IsAlive: true }) t.Join(1500);
    }

    public void Dispose() => Stop();
}
