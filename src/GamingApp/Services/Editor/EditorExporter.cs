using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace GamingApp.Services.Editor;

public static class EditorExporter
{
    private static readonly CultureInfo Ic = CultureInfo.InvariantCulture;
    private static HashSet<string> _encoders;
    private static readonly object _encLock = new();

    public static string F(double d) => d.ToString("0.######", Ic);

    public static EditMedia Probe(string path)
    {
        var m = new EditMedia
        {
            Path = path,
            Name = Path.GetFileName(path),
            Duration = Math.Max(0.1, FFmpegLocator.ProbeDuration(path))
        };
        var (w, h) = FFmpegLocator.ProbeResolution(path);
        m.Width = w;
        m.Height = h;
        m.HasVideo = w > 0 && h > 0;
        m.HasAudio = ProbeHasAudio(path);
        m.Kind = DetectKind(path, m);
        return m;
    }

    public static string DetectKind(string path, EditMedia m)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".png" or ".jpg" or ".jpeg" or ".bmp" or ".webp") return "image";
        if (ext is ".mp3" or ".wav" or ".m4a" or ".flac" or ".aac" or ".ogg" or ".wma") return "audio";
        return "video";
    }

    private static bool ProbeHasAudio(string path)
    {
        var ff = FFmpegLocator.Get();
        if (string.IsNullOrEmpty(ff.FfprobePath)) return true;
        try
        {
            var (code, output) = ProcessHelper.Run(ff.FfprobePath,
                $"-v error -select_streams a -show_entries stream=codec_type -of csv=p=0 \"{path}\"", 15000);
            return code == 0 && output.Contains("audio", StringComparison.OrdinalIgnoreCase);
        }
        catch { return true; }
    }

    public static List<string> AvailableEncoders()
    {
        lock (_encLock)
        {
            if (_encoders != null) return _encoders.OrderBy(x => x).ToList();
            _encoders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var ff = FFmpegLocator.Get();
            if (ff.Available)
            {
                try
                {
                    var (code, output) = ProcessHelper.Run(ff.FfmpegPath, "-hide_banner -encoders", 20000);
                    if (code == 0)
                    {
                        foreach (var line in output.Split('\n'))
                        {
                            if (line.Length == 0 || line[0] != ' ') continue;
                            var parts = line.Trim().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                            if (parts.Length < 2 || parts[0].Length < 5 || !parts[0].Contains('.')) continue;
                            char c0 = parts[0][0];
                            if (c0 != 'V' && c0 != 'A' && c0 != 'S') continue;
                            if (parts[1].Contains('=') || parts[1].Contains('-')) continue;
                            _encoders.Add(parts[1]);
                        }
                    }
                }
                catch { }
                foreach (var must in new[] { "libx264", "aac" })
                    if (ff.Available) _encoders.Add(must);
            }
            return _encoders.OrderBy(x => x).ToList();
        }
    }

    public static List<string> VideoCodecOptions(string format, bool hw)
    {
        var avail = AvailableEncoders();
        var wanted = format switch
        {
            "webm" => new[] { "libvpx-vp9", "libvpx" },
            "mkv" => new[] { "libx264", "libx265", "libaom-av1", "libvpx-vp9" },
            "gif" => Array.Empty<string>(),
            _ => new[] { "libx264", "libx265", "libaom-av1" }
        };
        var list = wanted.Where(avail.Contains).ToList();
        if (hw && format != "webm" && format != "gif")
        {
            if (avail.Contains("h264_nvenc")) list.Add("h264_nvenc");
            if (avail.Contains("hevc_nvenc")) list.Add("hevc_nvenc");
        }
        return list;
    }

    public static List<string> AudioCodecOptions(string format)
    {
        var avail = AvailableEncoders();
        var wanted = format switch
        {
            "webm" => new[] { "libopus", "libvorbis" },
            "mkv" => new[] { "aac", "libopus", "libmp3lame", "libvorbis" },
            "gif" => Array.Empty<string>(),
            _ => new[] { "aac", "libmp3lame" }
        };
        return wanted.Where(avail.Contains).ToList();
    }

    public static async Task<ExportResult> ExportAsync(ExportRequest req, Action<double> progress, CancellationToken ct)
    {
        try
        {
            // Bal volgen: bepaal vooraf waar de bal is (alleen video; stil bij falen).
            await BallTracker.PrefetchProjectAsync(req.Project, ct);
            string args = BuildCommand(req, out double est, out string err);
            if (args == null) return new ExportResult { Ok = false, Error = err };
            return await Task.Run(() => RunFfmpeg(args, est, progress, ct), ct);
        }
        catch (OperationCanceledException) { return new ExportResult { Ok = false, Error = "Geannuleerd" }; }
        catch (Exception ex) { return new ExportResult { Ok = false, Error = ex.Message }; }
    }

    /// <summary>Beeldketen van een segment (zonder trim/snelheid) — ook gebruikt voor het live voorbeeld.</summary>
    /// <param name="track">Baanpad van de bal voor "bal volgen" (altijd aan; null = geen uitsnijding).</param>
    /// <param name="followAtSrcTime">Voorbeeld-modus: statische uitsnijding op deze brontijd.</param>
    public static string BuildVisualChain(EditSegment s, int targetW, int targetH, int fps, bool includeTimeBased,
        BallTracker.Track track = null, double? followAtSrcTime = null)
    {
        var v = new StringBuilder();
        if (s.Rotation == 90) v.Append("transpose=1");
        else if (s.Rotation == 180) v.Append("hflip,vflip");
        else if (s.Rotation == 270) v.Append("transpose=2");
        if (s.Zoom > 1.01)
        {
            string cw = $"iw/{F(s.Zoom)}", chh = $"ih/{F(s.Zoom)}";
            if (v.Length > 0) v.Append(',');
            v.Append($"crop={cw}:{chh}:(iw-{cw})/2:(ih-{chh})/2");
        }
        if (s.FlipH) { if (v.Length > 0) v.Append(','); v.Append("hflip"); }
        if (s.FlipV) { if (v.Length > 0) v.Append(','); v.Append("vflip"); }

        // Bal volgen (altijd aan): uitsnijding die meebeweegt met de bal.
        // Bij rotatie slaan we over — de baankoördinaten zijn dan gedraaid.
        if (s.Rotation == 0)
        {
            string follow = followAtSrcTime.HasValue
                ? BallFollowAtTime(track, followAtSrcTime.Value, s.Zoom, s.FlipH, s.FlipV)
                : BallFollowFilter(track, s.In, s.Speed, s.Zoom, s.FlipH, s.FlipV);
            if (follow.Length > 0)
            {
                if (v.Length > 0) v.Append(',');
                v.Append(follow);
            }
        }

        if (targetW > 0 && targetH > 0)
        {
            if (v.Length > 0) v.Append(',');
            v.Append($"scale={targetW}:{targetH}:force_original_aspect_ratio=decrease,pad={targetW}:{targetH}:(ow-iw)/2:(oh-ih)/2:color=black,setsar=1");
        }
        if (fps > 0) { if (v.Length > 0) v.Append(','); v.Append($"fps={fps}"); }

        foreach (var f in AdjustFilters(s))
        {
            if (v.Length > 0) v.Append(',');
            v.Append(f);
        }
        if (s.Effect.Length > 0)
        {
            var eff = EffectChain(s.Effect);
            if (eff.Length > 0)
            {
                if (v.Length > 0) v.Append(',');
                v.Append(eff);
            }
        }
        if (s.Grayscale) { if (v.Length > 0) v.Append(','); v.Append("hue=s=0"); }
        if (s.Blur > 0) { if (v.Length > 0) v.Append(','); v.Append($"gblur=sigma={F(s.Blur)}"); }
        if (s.Vignette) { if (v.Length > 0) v.Append(','); v.Append("vignette=PI/4"); }

        if (includeTimeBased)
        {
            double d = s.OutputDuration;
            if (s.FadeIn > 0) { if (v.Length > 0) v.Append(','); v.Append($"fade=t=in:st=0:d={F(Math.Min(s.FadeIn, d / 2))}"); }
            if (s.FadeOut > 0) { if (v.Length > 0) v.Append(','); v.Append($"fade=t=out:st={F(Math.Max(0, d - Math.Min(s.FadeOut, d / 2)))}:d={F(Math.Min(s.FadeOut, d / 2))}"); }
            var draw = DrawText(s, d);
            if (draw != null) { if (v.Length > 0) v.Append(','); v.Append(draw); }
        }
        return v.ToString();
    }

    // ───────────────────── bal volgen (altijd aan) ─────────────────────

    /// <summary>Uitsnijding = 75% van het beeld (1.33x zoom) — genoeg om te volgen, niet te strak.</summary>
    public const double BallCropFrac = 0.75;

    /// <summary>
    /// Animeerde uitsnijding die de bal volgt (voor export). De tijd t loopt in de
    /// filterketen vanaf 0 ná trim/snelheid, dus brontijden worden naar outputtijd
    /// omgerekend. Posities worden getransformeerd door eventuele zoom/spiegeling.
    /// </summary>
    public static string BallFollowFilter(BallTracker.Track track, double inT, double speed,
        double zoom = 1, bool flipH = false, bool flipV = false)
    {
        if (track == null || !track.Usable) return "";
        speed = Math.Clamp(speed, 0.25, 4);
        double a = Math.Max(0, inT);

        var ot = new List<double>(track.T.Length);
        var ox = new List<double>(track.T.Length);
        var oy = new List<double>(track.T.Length);
        double prev = double.MinValue;
        for (int i = 0; i < track.T.Length; i++)
        {
            double tout = (track.T[i] - a) / speed;
            if (tout < 0 || tout <= prev) continue;
            prev = tout;
            double bx = track.X[i], by = track.Y[i];
            TransformFollow(ref bx, ref by, zoom, flipH, flipV);
            ot.Add(tout);
            ox.Add(bx);
            oy.Add(by);
        }
        if (ot.Count < 2) return "";

        // max ~80 sleutelpunten houdt de uitdrukking compact
        int stride = Math.Max(1, (int)Math.Ceiling(ot.Count / 80.0));
        if (stride > 1)
        {
            var it = new List<double>();
            var ix = new List<double>();
            var iy = new List<double>();
            for (int i = 0; i < ot.Count; i += stride) { it.Add(ot[i]); ix.Add(ox[i]); iy.Add(oy[i]); }
            if (it[^1] != ot[^1]) { it.Add(ot[^1]); ix.Add(ox[^1]); iy.Add(oy[^1]); }
            ot = it; ox = ix; oy = iy;
        }

        string ex = Piecewise(ot, ox);
        string ey = Piecewise(ot, oy);
        double c = BallCropFrac;
        // x = balpositie minus halve uitsnijding, binnen de randen geklemd
        // (ffmpeg kent geen clamp(); min/max wel)
        return $"crop=w=iw*{F(c)}:h=ih*{F(c)}:" +
               $"x=iw*min(max(({ex})-{F(c / 2)}\\,0)\\,{F(1 - c)}):" +
               $"y=ih*min(max(({ey})-{F(c / 2)}\\,0)\\,{F(1 - c)})";
    }

    /// <summary>Statische uitsnijding op één brontijd (voor het live voorbeeld tijdens scrubben).</summary>
    public static string BallFollowAtTime(BallTracker.Track track, double srcTime,
        double zoom = 1, bool flipH = false, bool flipV = false)
    {
        if (track == null || !track.Usable || track.T.Length == 0) return "";
        double t = Math.Clamp(srcTime, track.T[0], track.T[^1]);
        int i = 0;
        while (i + 1 < track.T.Length && track.T[i + 1] < t) i++;
        double bx = track.X[i], by = track.Y[i];
        if (i + 1 < track.T.Length)
        {
            double span = track.T[i + 1] - track.T[i];
            double f = span <= 1e-9 ? 0 : (t - track.T[i]) / span;
            bx += (track.X[i + 1] - track.X[i]) * f;
            by += (track.Y[i + 1] - track.Y[i]) * f;
        }
        TransformFollow(ref bx, ref by, zoom, flipH, flipV);
        double c = BallCropFrac;
        double ox = Math.Clamp(bx - c / 2, 0, 1 - c);
        double oy = Math.Clamp(by - c / 2, 0, 1 - c);
        return $"crop=w=iw*{F(c)}:h=ih*{F(c)}:x=iw*{F(ox)}:y=ih*{F(oy)}";
    }

    /// <summary>Baankoördinaat omrekenen naar de ruimte ná de gecentreerde zoom-crop en spiegelingen.</summary>
    private static void TransformFollow(ref double bx, ref double by, double zoom, bool flipH, bool flipV)
    {
        if (zoom > 1.01)
        {
            bx = (bx - 0.5) * zoom + 0.5;
            by = (by - 0.5) * zoom + 0.5;
        }
        if (flipH) bx = 1 - bx;
        if (flipV) by = 1 - by;
    }

    /// <summary>Stuksgewijs lineaire uitdrukking over t: if(lt(t\,t1)\,...\,laatste waarde).</summary>
    private static string Piecewise(List<double> t, List<double> v)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < t.Count - 1; i++)
        {
            double dt = t[i + 1] - t[i];
            double slope = Math.Abs(dt) < 1e-9 ? 0 : (v[i + 1] - v[i]) / dt;
            sb.Append($"if(lt(t\\,{F(t[i + 1])})\\,{F(v[i])}+(t-{F(t[i])})*{F(slope)}\\,");
        }
        sb.Append(F(v[^1]));
        sb.Append(new string(')', t.Count - 1));
        return sb.ToString();
    }

    private static IEnumerable<string> AdjustFilters(EditSegment s)
    {
        if (Math.Abs(s.Brightness) > 0.001 || Math.Abs(s.Contrast - 1) > 0.001 || Math.Abs(s.Saturation - 1) > 0.001)
            yield return $"eq=brightness={F(s.Brightness)}:contrast={F(s.Contrast)}:saturation={F(s.Saturation)}";

        double t = Math.Clamp(s.Temperature, -50, 50) / 50.0;
        double ti = Math.Clamp(s.Tint, -50, 50) / 50.0;
        if (Math.Abs(t) > 0.01 || Math.Abs(ti) > 0.01)
        {
            var cb = new List<string>();
            if (Math.Abs(t) > 0.01)
            {
                double a = 0.18 * t;
                cb.Add($"rs={F(a)}"); cb.Add($"rm={F(a * 0.7)}"); cb.Add($"rh={F(a * 0.8)}");
                cb.Add($"bs={F(-a)}"); cb.Add($"bm={F(-a * 0.7)}"); cb.Add($"bh={F(-a * 0.8)}");
            }
            if (Math.Abs(ti) > 0.01)
            {
                double g = 0.15 * ti;
                cb.Add($"gm={F(g)}"); cb.Add($"gs={F(g * 0.6)}"); cb.Add($"gh={F(g * 0.6)}");
            }
            yield return "colorbalance=" + string.Join(":", cb);
        }

        double sh = Math.Clamp(s.Shadows, -50, 50) / 50.0;
        double hi = Math.Clamp(s.Highlights, -50, 50) / 50.0;
        if (Math.Abs(sh) > 0.01 || Math.Abs(hi) > 0.01)
        {
            double y0 = Math.Clamp(Math.Max(0, sh) * 0.12, 0, 1);
            double y25 = Math.Clamp(0.25 + sh * 0.10, 0.001, 0.999);
            double y75 = Math.Clamp(0.75 + hi * 0.10, 0.001, 0.999);
            double y100 = Math.Clamp(1 + Math.Min(0, hi) * 0.15, 0, 1);
            yield return $"curves=all='0/{F(y0)}/0.25/{F(y25)}/0.75/{F(y75)}/1/{F(y100)}'";
        }
    }

    public static string EffectChain(string key) => key switch
    {
        "filmisch" => "eq=contrast=1.12:saturation=1.08:gamma=0.97,unsharp=5:5:0.6",
        "vhs" => "rgbashift=rh=-3:bh=3,noise=alls=7:allf=t",
        "glitch" => "rgbashift=rh=-9:bh=9:rvh=-3:bvh=3,noise=alls=14:allf=t+u",
        "warm" => "colorbalance=rh=0.15:rm=0.1:bh=-0.12:bm=-0.08",
        "koud" => "colorbalance=rh=-0.12:rm=-0.08:bh=0.15:bm=0.1",
        "neon" => "eq=saturation=1.6:contrast=1.25,rgbashift=rh=-2:bh=2",
        "nostalgie" => "eq=saturation=0.75:gamma=1.08,colorbalance=rm=0.06:bm=-0.05",
        _ => ""
    };

    public static string BuildCommand(ExportRequest req, out double estimatedDuration, out string error)
    {
        estimatedDuration = 0;
        error = "";
        var proj = req.Project;
        var segs = proj.Segments.Where(s => s.Out - s.In > 0.05).ToList();
        if (segs.Count == 0) { error = "Geen segmenten om te exporteren"; return null; }
        if (string.IsNullOrWhiteSpace(req.OutputPath)) { error = "Geen uitvoerpad"; return null; }

        var mediaByPath = proj.Media.ToDictionary(m => m.Path, StringComparer.OrdinalIgnoreCase);
        var used = new List<EditMedia>();
        foreach (var s in segs)
        {
            if (!mediaByPath.TryGetValue(s.MediaPath, out var m)) { error = "Media ontbreekt: " + s.MediaPath; return null; }
            if (!File.Exists(m.Path)) { error = "Bestand niet gevonden: " + m.Path; return null; }
            if (!used.Any(u => string.Equals(u.Path, m.Path, StringComparison.OrdinalIgnoreCase))) used.Add(m);
        }

        var ff = FFmpegLocator.Get();
        if (!ff.Available || !File.Exists(ff.FfmpegPath)) { error = "ffmpeg niet gevonden"; return null; }

        bool gif = req.Format == "gif";
        double totalDur = segs.Sum(s => (s.Out - s.In) / Math.Clamp(s.Speed, 0.25, 4));

        var inputs = new List<string>();
        var idxOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in used)
        {
            idxOf[m.Path] = inputs.Count;
            inputs.Add($"-i {Q(m.Path)}");
        }
        bool needSilence = segs.Any(s => !mediaByPath[s.MediaPath].HasAudio);
        int silenceIdx = -1;
        if (needSilence)
        {
            silenceIdx = inputs.Count;
            inputs.Add("-f lavfi -t 7200 -i \"anullsrc=channel_layout=stereo:sample_rate=48000\"");
        }

        var overlayInputs = new List<(ImageOverlay O, int Idx)>();
        foreach (var o in proj.Overlays.Where(x => File.Exists(x.Path) && x.End > 0.05).OrderBy(x => x.Start))
        {
            overlayInputs.Add((o, inputs.Count));
            inputs.Add($"-loop 1 -t {F(totalDur + 2)} -i {Q(o.Path)}");
        }

        var audioBeds = new List<(AudioOverlay A, int Idx)>();
        if (!gif)
        {
            foreach (var a in proj.Audios.Where(x => File.Exists(x.Path)).OrderBy(x => x.Start))
            {
                audioBeds.Add((a, inputs.Count));
                inputs.Add($"-i {Q(a.Path)}");
            }
        }

        double targetW = req.Width > 0 ? req.Width : 0;
        double targetH = req.Height > 0 ? req.Height : 0;
        var parts = new List<string>();
        var durations = new List<double>();

        for (int k = 0; k < segs.Count; k++)
        {
            var s = segs[k];
            var m = mediaByPath[s.MediaPath];
            double inT = Math.Clamp(s.In, 0, Math.Max(0, m.Duration - 0.05));
            double outT = Math.Clamp(s.Out, inT + 0.05, m.Duration);
            double speed = Math.Clamp(s.Speed, 0.25, 4);
            double d = (outT - inT) / speed;
            durations.Add(d);

            int i = idxOf[m.Path];
            var v = new StringBuilder();
            v.Append($"[{i}:v]trim=start={F(inT)}:end={F(outT)},setpts=(PTS-STARTPTS)");
            if (Math.Abs(speed - 1) > 0.001) v.Append($"/{F(speed)}");
            var chain = BuildVisualChain(s, (int)targetW, (int)targetH, req.Fps, true,
                BallTracker.TryGet(m.Path, s.In, s.Out));
            if (chain.Length > 0) v.Append(',').Append(chain);
            v.Append($"[v{k}]");
            parts.Add(v.ToString());

            int ai = m.HasAudio ? i : silenceIdx;
            var a = new StringBuilder();
            a.Append($"[{ai}:a]atrim=start={F(inT)}:end={F(outT)},asetpts=PTS-STARTPTS");
            var tempo = AtempoChain(speed);
            if (tempo.Length > 0) a.Append("," + tempo);
            a.Append(",aresample=48000,aformat=sample_fmts=fltp:channel_layouts=stereo");
            if (Math.Abs(s.Volume - 1) > 0.001) a.Append($",volume={F(s.Volume)}");
            if (s.FadeIn > 0) a.Append($",afade=t=in:st=0:d={F(Math.Min(s.FadeIn, d / 2))}");
            if (s.FadeOut > 0) a.Append($",afade=t=out:st={F(Math.Max(0, d - Math.Min(s.FadeOut, d / 2)))}:d={F(Math.Min(s.FadeOut, d / 2))}");
            a.Append($"[a{k}]");
            parts.Add(a.ToString());
        }

        string vLabel, aLabel;
        if (segs.Count == 1)
        {
            vLabel = "v0";
            aLabel = "a0";
        }
        else if (req.Project.Join == EditorJoin.Concat)
        {
            var cat = new StringBuilder();
            for (int k = 0; k < segs.Count; k++) cat.Append($"[v{k}][a{k}]");
            cat.Append($"concat=n={segs.Count}:v=1:a=1[vj][aj]");
            parts.Add(cat.ToString());
            vLabel = "vj";
            aLabel = "aj";
        }
        else
        {
            double minD = durations.Min();
            double dJoin = Math.Min(0.5, minD / 2);
            if (dJoin < 0.08)
            {
                var cat = new StringBuilder();
                for (int k = 0; k < segs.Count; k++) cat.Append($"[v{k}][a{k}]");
                cat.Append($"concat=n={segs.Count}:v=1:a=1[vj][aj]");
                parts.Add(cat.ToString());
                vLabel = "vj";
                aLabel = "aj";
            }
            else
            {
                string trans = req.Project.Join == EditorJoin.Slide ? "slideleft" : "fade";
                string cv = "v0", ca = "a0";
                double acc = durations[0];
                for (int k = 1; k < segs.Count; k++)
                {
                    double off = Math.Max(0, acc - dJoin);
                    string nv = "xv" + k, na = "xa" + k;
                    parts.Add($"[{cv}][v{k}]xfade=transition={trans}:duration={F(dJoin)}:offset={F(off)}[{nv}]");
                    parts.Add($"[{ca}][a{k}]acrossfade=d={F(dJoin)}[{na}]");
                    cv = nv;
                    ca = na;
                    acc = acc + durations[k] - dJoin;
                }
                vLabel = cv;
                aLabel = ca;
            }
        }

        // ---------------- post: afbeeldingen, tekst ----------------
        int baseW = req.Width > 0 ? req.Width : (used[0].Width > 0 ? used[0].Width : 1920);
        int baseH = req.Height > 0 ? req.Height : (used[0].Height > 0 ? used[0].Height : 1080);
        string cur = vLabel;
        int po = 0;

        foreach (var (o, idx) in overlayInputs)
        {
            double st = Math.Max(0, o.Start);
            double en = Math.Max(st + 0.2, o.End);
            int w = Math.Max(16, (int)(baseW * Math.Clamp(o.WidthFrac, 0.02, 4)));
            string ov = $"ovs{po}";
            var oc = new StringBuilder($"[{idx}:v]scale={w}:-2,format=rgba");
            if (o.Opacity < 0.999) oc.Append($",colorchannelmixer=aa={F(Math.Clamp(o.Opacity, 0, 1))}");
            oc.Append($"[{ov}]");
            parts.Add(oc.ToString());
            parts.Add($"[{cur}][{ov}]overlay=x=main_w*{F(o.X)}-overlay_w/2:y=main_h*{F(o.Y)}-overlay_h/2:enable=between(t\\,{F(st)}\\,{F(en)})[po{po}]");
            cur = $"po{po}";
            po++;
        }

        foreach (var t in proj.Texts.Where(x => !string.IsNullOrWhiteSpace(x.Text)).OrderBy(x => x.Start))
        {
            double st = Math.Max(0, t.Start);
            double en = Math.Max(st + 0.2, t.End);
            string font = HasEmoji(t.Text) ? EmojiFont() ?? FontFile(t.Bold) : FontFile(t.Bold);
            if (font == null) continue;
            int size = (int)Math.Round(t.FontSize * (baseH / 1080.0));
            size = Math.Clamp(size, 10, 500);
            var d = new StringBuilder($"[{cur}]drawtext=fontfile={font}:text={EscDrawtext(t.Text)}:fontcolor={ColorHex(t.Color)}:fontsize={size}");
            if (t.Outline) d.Append(":borderw=3:bordercolor=black");
            if (t.Box) d.Append(":box=1:boxcolor=black@0.45:boxborderw=12");
            d.Append($":x=w*{F(t.X)}-tw/2:y=h*{F(t.Y)}-text_h/2:enable=between(t\\,{F(st)}\\,{F(en)})[tx{po}]");
            parts.Add(d.ToString());
            cur = $"tx{po}";
            po++;
        }

        estimatedDuration = totalDur;

        // ---------------- audio-bed ----------------
        if (audioBeds.Count > 0)
        {
            var mixIn = new List<string> { $"[{aLabel}]" };
            int bi = 0;
            foreach (var (a, idx) in audioBeds)
            {
                double st = Math.Max(0, a.Start);
                int ms = (int)Math.Round(st * 1000);
                var b = new StringBuilder($"[{idx}:a]");
                if (a.Duration > 0.2) b.Append($"atrim=0:{F(a.Duration)},asetpts=PTS-STARTPTS,");
                b.Append($"volume={F(Math.Clamp(a.Volume, 0, 4))}");
                if (ms > 0) b.Append($",adelay={ms}|{ms}");
                b.Append($"[bd{bi}]");
                parts.Add(b.ToString());
                mixIn.Add($"[bd{bi}]");
                bi++;
            }
            parts.Add($"{string.Join("", mixIn)}amix=inputs={mixIn.Count}:duration=first:normalize=0,aresample=48000[aout]");
        }

        if (gif)
        {
            parts.Add($"[{cur}]split[gp1][gp2]");
            parts.Add("[gp1]palettegen=stats_mode=diff[pal]");
            parts.Add($"[gp2][pal]paletteuse=dither=sierra2_4a[vout]");
        }
        else
        {
            parts.Add($"[{cur}]null[vout]");
            if (audioBeds.Count == 0)
                parts.Add($"[{aLabel}]aresample=48000[aout]");
        }

        string vcodec = ResolveVideoCodec(req);
        string acodec = ResolveAudioCodec(req);
        if (vcodec == null) { error = "Codec niet beschikbaar voor dit formaat"; return null; }

        var sb = new StringBuilder();
        sb.Append("-y -hide_banner -loglevel error -progress pipe:1 -nostats ");
        foreach (var i in inputs) sb.Append(i).Append(' ');
        sb.Append("-filter_complex ").Append(Q(string.Join(";", parts))).Append(' ');
        sb.Append("-map \"[vout]\" ");
        if (!gif) sb.Append("-map \"[aout]\" ");
        sb.Append(VideoArgs(vcodec, req.Quality)).Append(' ');
        if (gif) sb.Append("-an ");
        else sb.Append(AudioArgs(acodec)).Append(' ');
        if (req.Format == "mp4" || req.Format == "mov") sb.Append("-movflags +faststart ");
        sb.Append("-shortest ");
        sb.Append(Q(req.OutputPath));
        return sb.ToString();
    }

    private static string FontFile(bool bold)
    {
        var files = bold
            ? new[] { "C:/Windows/Fonts/segoeuib.ttf", "C:/Windows/Fonts/arialbd.ttf", "C:/Windows/Fonts/segoeui.ttf", "C:/Windows/Fonts/arial.ttf" }
            : new[] { "C:/Windows/Fonts/segoeui.ttf", "C:/Windows/Fonts/arial.ttf", "C:/Windows/Fonts/consola.ttf" };
        var font = files.FirstOrDefault(File.Exists);
        return font == null ? null : font.Replace("\\", "/").Replace(":", @"\\:");
    }

    private static bool HasEmoji(string text)
    {
        foreach (var c in text)
        {
            if (c >= 0x1F000 && c <= 0x1FAFF) return true;
            if (c >= 0x2600 && c <= 0x27BF) return true;
            if (c == 0xFE0F || c == 0x200D || c == 0x2764) return true;
        }
        return false;
    }

    private static string EmojiFont()
    {
        const string path = "C:/Windows/Fonts/seguiemj.ttf";
        return File.Exists(path) ? path.Replace(":", @"\\:") : null;
    }

    private static string ColorHex(string c)
    {
        if (string.IsNullOrWhiteSpace(c)) return "white";
        if (c.StartsWith("#")) return "0x" + c.TrimStart('#');
        if (c.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) return c;
        return c;
    }

    private static string ResolveVideoCodec(ExportRequest req)
    {
        if (req.Format == "gif") return "";
        if (req.VideoCodec != null && !req.VideoCodec.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return req.VideoCodec;
        return req.Format switch
        {
            "webm" => "libvpx-vp9",
            _ => "libx264"
        };
    }

    private static string ResolveAudioCodec(ExportRequest req)
    {
        if (req.Format == "gif") return "";
        if (req.AudioCodec != null && !req.AudioCodec.Equals("auto", StringComparison.OrdinalIgnoreCase))
            return req.AudioCodec;
        return req.Format switch
        {
            "webm" => "libopus",
            _ => "aac"
        };
    }

    private static string VideoArgs(string codec, string quality)
    {
        string q = quality ?? "midden";
        return codec switch
        {
            "libx264" => "-c:v libx264 " + q switch
            {
                "hoog" => "-preset slow -crf 18",
                "snel" => "-preset veryfast -crf 25",
                _ => "-preset medium -crf 21"
            } + " -pix_fmt yuv420p",
            "libx265" => "-c:v libx265 " + q switch
            {
                "hoog" => "-preset slow -crf 20",
                "snel" => "-preset veryfast -crf 26",
                _ => "-preset medium -crf 23"
            } + " -pix_fmt yuv420p -tag:v hvc1",
            "libaom-av1" => "-c:v libaom-av1 " + q switch
            {
                "hoog" => "-cpu-used 4 -crf 28",
                "snel" => "-cpu-used 8 -crf 38",
                _ => "-cpu-used 6 -crf 32"
            } + " -row-mt 1 -pix_fmt yuv420p",
            "libvpx-vp9" => "-c:v libvpx-vp9 " + q switch
            {
                "hoog" => "-deadline good -cpu-used 2 -crf 30",
                "snel" => "-deadline good -cpu-used 8 -crf 40",
                _ => "-deadline good -cpu-used 4 -crf 34"
            } + " -b:v 0 -row-mt 1 -pix_fmt yuv420p",
            "libvpx" => "-c:v libvpx -b:v 3000k -deadline good -cpu-used 4 -pix_fmt yuv420p",
            "h264_nvenc" => "-c:v h264_nvenc " + q switch
            {
                "hoog" => "-preset p6 -cq 21",
                "snel" => "-preset p4 -cq 30",
                _ => "-preset p5 -cq 25"
            } + " -b:v 0 -pix_fmt yuv420p",
            "hevc_nvenc" => "-c:v hevc_nvenc " + q switch
            {
                "hoog" => "-preset p6 -cq 23",
                "snel" => "-preset p4 -cq 32",
                _ => "-preset p5 -cq 27"
            } + " -b:v 0 -pix_fmt yuv420p -tag:v hvc1",
            _ => "-c:v libx264 -preset medium -crf 21 -pix_fmt yuv420p"
        };
    }

    private static string AudioArgs(string codec)
    {
        return codec switch
        {
            "libopus" => "-c:a libopus -b:a 160k",
            "libvorbis" => "-c:a libvorbis -b:a 192k",
            "libmp3lame" => "-c:a libmp3lame -b:a 320k",
            "aac" => "-c:a aac -b:a 192k",
            _ => "-c:a aac -b:a 192k"
        };
    }

    private static string AtempoChain(double speed)
    {
        if (Math.Abs(speed - 1) < 0.001) return "";
        var factors = new List<double>();
        double v = speed;
        while (v > 2.0) { factors.Add(2); v /= 2; }
        while (v < 0.5) { factors.Add(0.5); v /= 0.5; }
        factors.Add(v);
        return string.Join(",", factors.Select(f => "atempo=" + F(f)));
    }

    private static string DrawText(EditSegment s, double segOutDur)
    {
        if (string.IsNullOrWhiteSpace(s.Text)) return null;
        string font = FontFile(false);
        if (font == null) return null;
        double st = Math.Clamp(s.TextStart, 0, Math.Max(0, segOutDur - 0.1));
        double en = Math.Clamp(s.TextStart + Math.Max(0.2, s.TextDur), st + 0.2, segOutDur);
        int size = Math.Clamp(s.TextSize, 12, 240);
        string text = EscDrawtext(s.Text);
        string y = (s.TextPos ?? "onder") switch
        {
            "midden" => "(h-text_h)/2",
            "boven" => "80",
            _ => $"h-{80 + size}"
        };
        return $"drawtext=fontfile={font}:text={text}:fontcolor={s.TextColor}:" +
               $"fontsize={size}:x=(w-text_w)/2:y={y}:" +
               $"enable=between(t\\,{F(st)}\\,{F(en)})";
    }

    private static string EscDrawtext(string raw)
    {
        var t = (raw ?? "").Replace("\r", " ").Replace("\n", " ");
        t = t.Replace("\\", "/");
        t = t.Replace("%", "\uFF05");
        t = t.Replace("\"", "'");
        t = t.Replace("'", @"\'");
        t = t.Replace(":", @"\\:");
        t = t.Replace(",", @"\,");
        t = t.Replace(";", @"\;");
        t = t.Replace("[", @"\[");
        t = t.Replace("]", @"\]");
        return t;
    }

    private static string Q(string value) => "\"" + (value ?? "").Replace("\"", "\\\"") + "\"";

    private static ExportResult RunFfmpeg(string args, double est, Action<double> progress, CancellationToken ct)
    {
        var ff = FFmpegLocator.Get();
        var psi = new ProcessStartInfo
        {
            FileName = ff.FfmpegPath,
            Arguments = args,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        var err = new Queue<string>();
        double lastOut = 0;
        var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
        p.ErrorDataReceived += (_, e) =>
        {
            if (string.IsNullOrWhiteSpace(e.Data)) return;
            lock (err)
            {
                if (err.Count >= 40) err.Dequeue();
                err.Enqueue(e.Data);
            }
        };
        p.OutputDataReceived += (_, e) =>
        {
            var line = e.Data;
            if (string.IsNullOrEmpty(line)) return;
            if (line.StartsWith("out_time_us=", StringComparison.Ordinal) ||
                line.StartsWith("out_time_ms=", StringComparison.Ordinal))
            {
                var raw = line.Substring(line.IndexOf('=') + 1);
                if (double.TryParse(raw, NumberStyles.Float, Ic, out var us))
                    lastOut = Math.Max(lastOut, us / 1_000_000.0);
            }
            else if (line.StartsWith("out_time=", StringComparison.Ordinal))
            {
                var raw = line.Substring(9);
                var parts = raw.Split(':');
                if (parts.Length == 3 &&
                    double.TryParse(parts[0], NumberStyles.Float, Ic, out var hh) &&
                    double.TryParse(parts[1], NumberStyles.Float, Ic, out var mm) &&
                    double.TryParse(parts[2], NumberStyles.Float, Ic, out var ss))
                    lastOut = Math.Max(lastOut, hh * 3600 + mm * 60 + ss);
            }
            if (est > 0)
                progress?.Invoke(Math.Clamp(lastOut / est * 100.0, 0, 99.5));
        };

        try
        {
            if (!p.Start()) return new ExportResult { Ok = false, Error = "ffmpeg kon niet starten" };
        }
        catch (Exception ex) { return new ExportResult { Ok = false, Error = ex.Message }; }

        p.BeginErrorReadLine();
        p.BeginOutputReadLine();

        using var reg = ct.Register(() => { try { p.Kill(true); } catch { } });
        p.WaitForExit();

        if (ct.IsCancellationRequested)
            return new ExportResult { Ok = false, Error = "Geannuleerd" };

        if (p.ExitCode == 0)
        {
            progress?.Invoke(100);
            return new ExportResult { Ok = true, Percent = 100 };
        }

        string tail;
        lock (err) tail = string.Join(Environment.NewLine, err.ToArray());
        return new ExportResult { Ok = false, Error = $"ffmpeg exit {p.ExitCode}: {tail}" };
    }
}
