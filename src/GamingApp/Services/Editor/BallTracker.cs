using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GamingApp.Services.Editor;

/// <summary>
/// Detecteert de Rocket League-bal in een video en levert een vloeiend baanpad
/// (genormaliseerde x,y tussen 0 en 1) voor de "bal volgen"-uitsnijding.
///
/// Werkwijze: ffmpeg levert 8 fps-frames op 256x144 (rawvideo), per frame wordt
/// het oranje/gele balgebied als samenhangend gebied gevonden met vormcontrole.
/// De vorige positie wordt meegenomen als voorspelling zodat auto's en boostpads
/// (kleiner/statief) de bal niet overnemen. Gaten worden opgevuld, daarna wordt
/// gesmoord en geresampled. Faalt stil: geen bruikbaar spoor → geen uitsnijding.
/// </summary>
public static class BallTracker
{
    /// <summary>Baanpad van de bal over een clip.</summary>
    public sealed class Track
    {
        public double[] T = Array.Empty<double>(); // brontijd in seconden
        public double[] X = Array.Empty<double>(); // 0..1 over de breedte
        public double[] Y = Array.Empty<double>(); // 0..1 over de hoogte
        public double Coverage;                    // fractie van de frames met detectie
        public bool Usable => T.Length >= 4 && Coverage >= 0.35;
    }

    private const int W = 256;           // analysebreedte: snel en ruw genoeg voor detectie
    private const int H = 144;
    private const int SampleFps = 8;
    private const int TimeoutMs = 90000;
    private const int MaxPoints = 80;
    private const int SmoothWindow = 3;  // 3 samples @ 8 fps ≈ 0,19 s smoothing

    private static readonly ConcurrentDictionary<string, Track> Cache = new();
    private static readonly ConcurrentDictionary<string, Task<Track>> Pending = new();
    private static long _lastLowPriorityKick;

    private static string F(double d) => d.ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>Segmentbereik: veilige, overal dezelfde in/out-tijden (bron van waarheid).</summary>
    public static (double In, double Out) Range(double inT, double outT)
    {
        double a = Math.Max(0, inT);
        double b = Math.Max(a + 0.2, outT);
        return (a, b);
    }

    private static string Key(string path, double inT, double outT)
    {
        var (a, b) = Range(inT, outT);
        return $"{path.ToLowerInvariant()}|{a.ToString("0.0", CultureInfo.InvariantCulture)}|{b.ToString("0.0", CultureInfo.InvariantCulture)}";
    }

    /// <summary>Geeft het al geanalyseerde spoor terug of null (nooit blokkerend).</summary>
    public static Track TryGet(string path, double inT, double outT)
    {
        if (string.IsNullOrEmpty(path)) return null;
        return Cache.TryGetValue(Key(path, inT, outT), out var t) ? t : null;
    }

    /// <summary>
    /// Analyseert (of wacht op) het spoortje voor een clip. lowPriority = preview:
    /// die wordt gedempt zodat slepen aan In/Out niet tientallen ffmpeg-processen start.
    /// </summary>
    public static Task<Track> PrefetchAsync(string path, double inT, double outT, bool lowPriority = false)
    {
        if (string.IsNullOrEmpty(path)) return Task.FromResult<Track>(null);
        var (a, b) = Range(inT, outT);
        string key = Key(path, a, b);
        if (Cache.TryGetValue(key, out var hit)) return Task.FromResult(hit);

        if (lowPriority)
        {
            long now = Environment.TickCount64;
            long prev = Interlocked.Read(ref _lastLowPriorityKick);
            if (now - prev < 750) return Task.FromResult<Track>(null);
            Interlocked.CompareExchange(ref _lastLowPriorityKick, now, prev);
        }

        var task = Pending.GetOrAdd(key, _ => AnalyzeAsync(path, a, b));
        _ = task.ContinueWith(t =>
        {
            Pending.TryRemove(key, out _);
            if (t.Status == TaskStatus.RanToCompletion && t.Result != null) Cache[key] = t.Result;
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    /// <summary>Analyseert vooraf alle segmenten van een project (tijdens export).</summary>
    public static async Task PrefetchProjectAsync(EditorProject proj, CancellationToken ct)
    {
        if (proj?.Segments == null) return;
        foreach (var s in proj.Segments)
        {
            ct.ThrowIfCancellationRequested();
            if (string.IsNullOrEmpty(s.MediaPath)) continue;
            var m = FindMedia(proj, s.MediaPath);
            if (m == null || !m.HasVideo || m.Kind != "video") continue;
            var (a, b) = Range(s.In, s.Out);
            if (b - a < 0.5) continue;
            await PrefetchAsync(s.MediaPath, a, b).WaitAsync(ct).ConfigureAwait(false);
        }
    }

    private static EditMedia FindMedia(EditorProject proj, string path)
    {
        foreach (var m in proj.Media)
            if (string.Equals(m.Path, path, StringComparison.OrdinalIgnoreCase))
                return m;
        return null;
    }

    private static async Task<Track> AnalyzeAsync(string path, double inT, double outT)
    {
        try
        {
            return await Task.Run(() => Analyze(path, inT, outT)).ConfigureAwait(false);
        }
        catch
        {
            return null; // nooit laten fouten: export moet altijd doorgaan
        }
    }

    // ─────────────────────────── analyse ───────────────────────────

    private sealed class Cand
    {
        public double X, Y, Area, Score;
    }

    private sealed class FollowState
    {
        public double Px, Py, Ppx, Ppy, LastArea;
        public bool HasPrev, HasPPrev;
        public int MissStreak;
    }

    private static Track Analyze(string path, double inT, double outT)
    {
        try
        {
            var ff = FFmpegLocator.Get();
            if (!ff.Available || !File.Exists(path)) return null;

            var (a, b) = Range(inT, outT);
            double mediaDur = FFmpegLocator.ProbeDuration(path);
            if (mediaDur > 0.2) b = Math.Min(b, mediaDur - 0.05);
            double dur = b - a;
            if (dur < 0.5) return null;

            var psi = new ProcessStartInfo
            {
                FileName = ff.FfmpegPath,
                Arguments = $"-hide_banner -loglevel error -ss {F(a)} -t {F(dur)} -i \"{path}\" " +
                            $"-vf \"fps={SampleFps},scale={W}:{H}\" -f rawvideo -pix_fmt rgb24 pipe:1",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };

            using var p = Process.Start(psi);
            if (p == null) return null;

            // stderr blijft uitlezen anders blokkeert ffmpeg op een volle pipe
            p.ErrorDataReceived += (_, e) => { if (e.Data != null) { } };
            p.BeginErrorReadLine();

            int frameSize = W * H * 3;
            var buf = new byte[frameSize];
            var mask = new bool[W * H];
            var visited = new bool[W * H];
            var stack = new int[W * H];
            var cands = new List<Cand>(32);
            var st = new FollowState();
            var found = new List<(double T, double X, double Y)>();
            int frames = 0;

            using (var s = p.StandardOutput.BaseStream)
            {
                int off = 0, need = frameSize;
                double t = 0;
                while (true)
                {
                    int n = s.Read(buf, off, need);
                    if (n <= 0) break;
                    off += n;
                    need -= n;
                    if (need > 0) continue;

                    frames++;
                    if (DetectStep(buf, W, H, st, mask, visited, stack, cands, out double cx, out double cy))
                        found.Add((a + t, cx, cy));
                    t += 1.0 / SampleFps;
                    off = 0;
                    need = frameSize;
                }
            }

            if (!p.WaitForExit(TimeoutMs))
            {
                try { p.Kill(true); } catch { }
                return null;
            }

            if (frames < 8 || found.Count < 4) return null;
            double coverage = found.Count / (double)frames;
            if (coverage < 0.35) return null;

            var dense = Fill(found, frames, a);
            var smooth = Smooth(dense, SmoothWindow);
            var (tt, xx, yy) = Resample(smooth, MaxPoints);
            if (tt.Length < 4) return null;
            return new Track { T = tt, X = xx, Y = yy, Coverage = coverage };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Detecteert de bal in één frame met voorspelling; bijwerken van de staat.</summary>
    private static bool DetectStep(byte[] rgb, int w, int h, FollowState st, bool[] mask, bool[] visited,
        int[] stack, List<Cand> cands, out double x, out double y)
    {
        x = y = 0;
        FindCandidates(rgb, w, h, mask, visited, stack, cands);
        if (cands.Count == 0) { st.MissStreak++; return false; }

        Cand pick = null;
        if (st.HasPrev)
        {
            double vx = st.HasPPrev ? st.Px - st.Ppx : 0;
            double vy = st.HasPPrev ? st.Py - st.Ppy : 0;
            double prx = st.Px + vx, pry = st.Py + vy;

            Cand near = null;
            double nearD = double.MaxValue;
            foreach (var c in cands)
            {
                double dx = c.X - prx, dy = c.Y - pry;
                double d = Math.Sqrt(dx * dx + dy * dy);
                if (d <= 0.28 && d < nearD) { nearD = d; near = c; }
            }

            if (near != null)
            {
                pick = near;
            }
            else if (st.MissStreak >= 12)
            {
                pick = Best(cands);            // lang weg (bv. replay): opnieuw vergrendelen
            }
            else if (st.MissStreak >= 4 && st.LastArea > 0)
            {
                foreach (var c in cands)       // terug na occlusie: alleen als de maat klopt
                    if (SizeOk(c.Area, st.LastArea) && (pick == null || c.Score > pick.Score))
                        pick = c;
            }
        }
        else
        {
            pick = Best(cands);
        }

        if (pick == null) { st.MissStreak++; return false; }

        st.MissStreak = 0;
        st.Ppx = st.Px; st.Ppy = st.Py; st.HasPPrev = st.HasPrev;
        st.Px = pick.X; st.Py = pick.Y; st.HasPrev = true;
        st.LastArea = st.LastArea <= 0 ? pick.Area : st.LastArea * 0.7 + pick.Area * 0.3;
        x = pick.X;
        y = pick.Y;
        return true;
    }

    private static Cand Best(List<Cand> cands)
    {
        Cand best = null;
        foreach (var c in cands)
            if (best == null || c.Score > best.Score)
                best = c;
        return best;
    }

    private static bool SizeOk(double area, double lastArea)
        => lastArea > 0 && area >= lastArea * 0.2 && area <= lastArea * 5;

    /// <summary>Vindt samenhangende oranje/gele gebieden (de bal) met vormcontrole.</summary>
    private static void FindCandidates(byte[] rgb, int w, int h, bool[] mask, bool[] visited, int[] stack, List<Cand> outCands)
    {
        outCands.Clear();
        int n = w * h;
        for (int i = 0, o = 0; i < n; i++, o += 3)
            mask[i] = IsBallColor(rgb[o], rgb[o + 1], rgb[o + 2]);

        Array.Clear(visited, 0, n);
        for (int i = 0; i < n; i++)
        {
            if (!mask[i] || visited[i]) continue;

            int sp = 0;
            stack[sp++] = i;
            visited[i] = true;
            long area = 0, sx = 0, sy = 0;
            int minX = w, maxX = 0, minY = h, maxY = 0;
            while (sp > 0)
            {
                int idx = stack[--sp];
                int px = idx % w, py = idx / w;
                area++; sx += px; sy += py;
                if (px < minX) minX = px;
                if (px > maxX) maxX = px;
                if (py < minY) minY = py;
                if (py > maxY) maxY = py;

                if (px > 0 && mask[idx - 1] && !visited[idx - 1]) { visited[idx - 1] = true; stack[sp++] = idx - 1; }
                if (px < w - 1 && mask[idx + 1] && !visited[idx + 1]) { visited[idx + 1] = true; stack[sp++] = idx + 1; }
                if (py > 0 && mask[idx - w] && !visited[idx - w]) { visited[idx - w] = true; stack[sp++] = idx - w; }
                if (py < h - 1 && mask[idx + w] && !visited[idx + w]) { visited[idx + w] = true; stack[sp++] = idx + w; }
            }

            int bw = maxX - minX + 1, bh = maxY - minY + 1;
            double fill = area / (double)(bw * bh);
            double aspect = Math.Max(bw, bh) / (double)Math.Max(1, Math.Min(bw, bh));
            if (area < 6 || area > 0.12 * n) continue;  // te klein / te groot (doel, muur, muur-doel)
            if (fill < 0.42 || aspect > 2.4) continue;   // niet rond genoeg (auto, boostpad-rand)
            outCands.Add(new Cand
            {
                X = (sx / (double)area) / w,
                Y = (sy / (double)area) / h,
                Area = area,
                Score = area * fill
            });
        }
    }

    /// <summary>Oranje tot geel-oranje, voldoende verzadigd en licht — de RL-bal.</summary>
    private static bool IsBallColor(int r, int g, int b)
    {
        int mx = Math.Max(r, Math.Max(g, b));
        int mn = Math.Min(r, Math.Min(g, b));
        if (mx < 90 || mx == mn) return false;
        double sat = (mx - mn) / (double)mx;
        if (sat < 0.35) return false;
        int d = mx - mn;
        double hue;
        if (mx == r) hue = 60 * (((g - b) / (double)d) % 6);
        else if (mx == g) hue = 60 * (((b - r) / (double)d) + 2);
        else hue = 60 * (((r - g) / (double)d) + 4);
        if (hue < 0) hue += 360;
        return hue >= 8 && hue <= 62;
    }

    // ─────────────────────── nabewerking ───────────────────────

    /// <summary>Dichte 8 fps-reeks: gaten lineair opvullen, kop/staart vasthouden.</summary>
    private static List<(double T, double X, double Y)> Fill(List<(double T, double X, double Y)> found, int frames, double a)
    {
        var dense = new List<(double T, double X, double Y)>(frames);
        if (found.Count == 0) return dense;
        int k = 0;
        for (int i = 0; i < frames; i++)
        {
            double t = a + i / (double)SampleFps;
            if (t <= found[0].T) { dense.Add(found[0]); continue; }
            if (t >= found[^1].T) { dense.Add(found[^1]); continue; }
            while (k < found.Count - 1 && found[k + 1].T <= t) k++;
            var p0 = found[k];
            var p1 = found[Math.Min(k + 1, found.Count - 1)];
            double span = p1.T - p0.T;
            double f = span <= 1e-9 ? 0 : (t - p0.T) / span;
            dense.Add((t, p0.X + (p1.X - p0.X) * f, p0.Y + (p1.Y - p0.Y) * f));
        }
        return dense;
    }

    /// <summary>Glijdend gemiddelde zodat de uitsnijding soepel meebeweegt.</summary>
    private static List<(double T, double X, double Y)> Smooth(List<(double T, double X, double Y)> pts, int window)
    {
        if (pts.Count < 3 || window < 3) return pts;
        int half = window / 2;
        var res = new List<(double T, double X, double Y)>(pts.Count);
        for (int i = 0; i < pts.Count; i++)
        {
            int from = Math.Max(0, i - half), to = Math.Min(pts.Count - 1, i + half);
            double sx = 0, sy = 0;
            int c = 0;
            for (int j = from; j <= to; j++) { sx += pts[j].X; sy += pts[j].Y; c++; }
            res.Add((pts[i].T, sx / c, sy / c));
        }
        return res;
    }

    /// <summary>Hooguit max punten; altijd het eerste en laatste punt.</summary>
    private static (double[] T, double[] X, double[] Y) Resample(List<(double T, double X, double Y)> pts, int max)
    {
        int stride = Math.Max(1, (int)Math.Ceiling(pts.Count / (double)max));
        var idx = new List<int>();
        for (int i = 0; i < pts.Count; i += stride) idx.Add(i);
        if (idx.Count == 0) idx.Add(0);
        if (idx[^1] != pts.Count - 1) idx.Add(pts.Count - 1);

        var t = new double[idx.Count];
        var x = new double[idx.Count];
        var y = new double[idx.Count];
        for (int i = 0; i < idx.Count; i++)
        {
            t[i] = pts[idx[i]].T;
            x[i] = pts[idx[i]].X;
            y[i] = pts[idx[i]].Y;
        }
        return (t, x, y);
    }

    /// <summary>
    /// Openbare enkelvoudige detectie (voor tests): balpositie in één RGB24-frame,
    /// genormaliseerd 0..1. Geen staat → geen voorspelling, hoogste score wint.
    /// </summary>
    public static bool DetectBall(byte[] rgb24, int width, int height, out double x, out double y)
    {
        x = y = 0;
        if (rgb24 == null || width < 8 || height < 8 || rgb24.Length < width * height * 3) return false;
        var mask = new bool[width * height];
        var visited = new bool[width * height];
        var stack = new int[width * height];
        var cands = new List<Cand>();
        FindCandidates(rgb24, width, height, mask, visited, stack, cands);
        var best = Best(cands);
        if (best == null) return false;
        x = best.X;
        y = best.Y;
        return true;
    }

    /// <summary>
    /// Stateful detector voor het live preview-venster: dezelfde logica als de analyse
    /// (voorspelling, occlusie-handling), maar per frame met eigen staat en buffers.
    /// </summary>
    public sealed class LiveDetector
    {
        private readonly FollowState _st = new();
        private readonly bool[] _mask;
        private readonly bool[] _visited;
        private readonly int[] _stack;
        private readonly List<Cand> _cands = new(32);
        private readonly int _w;
        private readonly int _h;

        public LiveDetector(int width, int height)
        {
            _w = Math.Max(8, width);
            _h = Math.Max(8, height);
            _mask = new bool[_w * _h];
            _visited = new bool[_w * _h];
            _stack = new int[_w * _h];
        }

        /// <summary>Verwerkt één RGB24-frame en retourneert de genormaliseerde balpositie 0..1.</summary>
        public bool Step(byte[] rgb24, out double x, out double y)
        {
            x = y = 0;
            if (rgb24 == null || rgb24.Length < _w * _h * 3) return false;
            return DetectStep(rgb24, _w, _h, _st, _mask, _visited, _stack, _cands, out x, out y);
        }
    }
}
