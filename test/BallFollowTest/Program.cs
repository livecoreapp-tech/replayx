using System;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using GamingApp.Services;
using GamingApp.Services.Editor;

namespace BallFollowTest
{
    /// <summary>
    /// Live test van "bal volgen" met de echte productcode en echte ffmpeg:
    /// 1. synthetische video met een oranje vierkant dat van positie wisselt (3 plateaus)
    /// 2. BallTracker bepaalt het baanpad en moet de 3 posities herkennen
    /// 3. export via EditorExporter met de animatie; de uitvoerframes moeten bewegen
    ///    zodat het vierkant centraaler komt te staan (crop volgt daadwerkelijk)
    /// 4. video zonder oranje → geen spoor, export werkt nog steeds (graceful fallback)
    /// 6. LiveDetector (preview-venster) volgt de bal frame voor frame
    /// 7. BallFollow past automatisch de volgende uitsnijding toe op clips (ClipService)
    /// </summary>
    internal static class Program
    {
        private static int _failures;

        private static void Check(bool ok, string label)
        {
            Console.WriteLine((ok ? "  [OK]   " : "  [FOUT] ") + label);
            if (!ok) _failures++;
        }

        private static (int Code, string Output) Ff(string args, int timeoutMs = 180000)
        {
            var ff = FFmpegLocator.Get();
            return ProcessHelper.Run(ff.FfmpegPath, args, timeoutMs);
        }

        private static bool SetupFfmpeg()
        {
            var candidates = new[]
            {
                Environment.ExpandEnvironmentVariables(@"%LOCALAPPDATA%\Programs\REPLAYX\ffmpeg"),
                Path.Combine(AppContext.BaseDirectory, "ffmpeg"),
                Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, @"..\..\..\..\..\ffmpeg2")),
                @"C:\ffmpeg\bin"
            };
            foreach (var d in candidates)
            {
                if (!string.IsNullOrEmpty(d) && File.Exists(Path.Combine(d, "ffmpeg.exe")))
                {
                    Environment.SetEnvironmentVariable("PATH", d + Path.PathSeparator +
                        (Environment.GetEnvironmentVariable("PATH") ?? ""));
                    break;
                }
            }
            var ff = FFmpegLocator.Get();
            if (!ff.Available)
            {
                Console.WriteLine("ffmpeg niet gevonden — test kan niet draaien.");
                return false;
            }
            Console.WriteLine("ffmpeg: " + ff.FfmpegPath);
            return true;
        }

        /// <summary>Genormaliseerde balpositie op een brontijd (lineair geïnterpoleerd).</summary>
        private static (double X, double Y) At(BallTracker.Track tr, double t)
        {
            t = Math.Clamp(t, tr.T[0], tr.T[^1]);
            int i = 0;
            while (i + 1 < tr.T.Length && tr.T[i + 1] < t) i++;
            double bx = tr.X[i], by = tr.Y[i];
            if (i + 1 < tr.T.Length)
            {
                double span = tr.T[i + 1] - tr.T[i];
                double f = span <= 1e-9 ? 0 : (t - tr.T[i]) / span;
                bx += (tr.X[i + 1] - tr.X[i]) * f;
                by += (tr.Y[i + 1] - tr.Y[i]) * f;
            }
            return (bx, by);
        }

        private static bool ExtractFrameRgb(string video, double t, string rawPath)
        {
            string args = $"-y -hide_banner -loglevel error -ss {EditorExporter.F(t)} -i \"{video}\" " +
                          "-frames:v 1 -vf scale=256:144 -f rawvideo -pix_fmt rgb24 \"" + rawPath + "\"";
            var (code, _) = Ff(args, 60000);
            return code == 0 && File.Exists(rawPath) && new FileInfo(rawPath).Length >= 256 * 144 * 3;
        }

        /// <summary>Debug-modus: analyseer een echte video en toon het gevonden spoor.</summary>
        private static async Task<int> Smoke(string path, double inT, double outT)
        {
            Console.WriteLine($"=== Bal-volgen smoke-test: {path} [{inT:0.##}-{outT:0.##}s] ===");
            if (!File.Exists(path)) { Console.WriteLine("bestand niet gevonden"); return 1; }
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var track = await BallTracker.PrefetchAsync(path, inT, outT);
            sw.Stop();
            if (track == null || !track.Usable)
            {
                Console.WriteLine($"geen bruikbaar spoor (dekking={(track?.Coverage ?? 0):P0}) — analyse {sw.ElapsedMilliseconds} ms");
                return 2;
            }
            Console.WriteLine($"spoor: dekking={track.Coverage:P0}, {track.T.Length} punten, analyse {sw.ElapsedMilliseconds} ms");
            for (double t = track.T[0]; t <= track.T[^1]; t += 2)
            {
                var (x, y) = At(track, t);
                Console.WriteLine($"  t={t,5:0.0}s  x={x:0.000}  y={y:0.000}");
            }
            return 0;
        }

        private static async Task<int> Main(string[] args)
        {
            if (args.Length >= 1)
            {
                if (!SetupFfmpeg()) return 1;
                double inT = args.Length > 1 && double.TryParse(args[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var a) ? a : 0;
                double outT = args.Length > 2 && double.TryParse(args[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var b) ? b : 15;
                return await Smoke(args[0], inT, outT);
            }

            Console.WriteLine("=== REPLAYX bal-volgen test (echte code, echte ffmpeg) ===\n");
            if (!SetupFfmpeg()) return 1;

            string dir = Path.Combine(Path.GetTempPath(), "replayx_ballfollow_test");
            Directory.CreateDirectory(dir);
            string ball = Path.Combine(dir, "ball.mp4");
            string noBall = Path.Combine(dir, "noball.mp4");
            string outBall = Path.Combine(dir, "out_ball.mp4");
            string outNoBall = Path.Combine(dir, "out_noball.mp4");

            // ── 1. synthetische testvideo's ────────────────────────────────
            Console.WriteLine("Stap 1: testvideo's maken");
            string box(int x, string color, string from, string to) =>
                $"drawbox=x={x}:y=320:w=80:h=80:color={color}:t=fill:enable=between(t\\,{from}\\,{to})";

            var gen = Ff($"-y -hide_banner -loglevel error -f lavfi -i \"color=c=0x102038:s=1280x720:d=6:r=30\" " +
                         $"-vf \"{box(200, "0xFF8000", "0", "2")},{box(500, "0xFF8000", "2", "4")},{box(800, "0xFF8000", "4", "6.1")}\" " +
                         "-c:v libx264 -preset veryfast -pix_fmt yuv420p \"" + ball + "\"");
            Check(gen.Code == 0 && File.Exists(ball), "oranje-balsimulatie gemaakt (3 posities)");
            if (gen.Code != 0) Console.WriteLine("       " + gen.Output);

            var gen2 = Ff($"-y -hide_banner -loglevel error -f lavfi -i \"color=c=0x102038:s=1280x720:d=6:r=30\" " +
                          $"-vf \"{box(500, "0x4080FF", "0", "6.1")}\" " +
                          "-c:v libx264 -preset veryfast -pix_fmt yuv420p \"" + noBall + "\"");
            Check(gen2.Code == 0 && File.Exists(noBall), "controlevideo zonder oranje gemaakt");

            // ── 2. traject ─────────────────────────────────────────────────
            Console.WriteLine("\nStap 2: BallTracker bepaalt het baanpad");
            var track = await BallTracker.PrefetchAsync(ball, 0, 6);
            Check(track != null, "spoor gevonden");
            if (track != null)
            {
                Check(track.Usable, "spoor bruikbaar");
                Console.WriteLine($"       dekking={track.Coverage:P0} punten={track.T.Length}");
                Check(track.Coverage >= 0.8, "dekking >= 80%");

                // posities: centrum vierkant = (x+40)/1280, y = (320+40)/720 = 0.5
                foreach (var (t, expX) in new[] { (1.0, 240.0 / 1280), (3.0, 540.0 / 1280), (5.0, 840.0 / 1280) })
                {
                    var (px, py) = At(track, t);
                    Check(Math.Abs(px - expX) < 0.07 && Math.Abs(py - 0.5) < 0.07,
                        $"t={t}s gevolgd: x={px:0.000} (verwacht {expX:0.000}), y={py:0.000} (verwacht 0.500)");
                }
            }

            // ── 3. keten-sanity ────────────────────────────────────────────
            Console.WriteLine("\nStap 3: filterketen");
            var seg = new EditSegment { MediaPath = ball, In = 0, Out = 6 };
            string withChain = EditorExporter.BuildVisualChain(seg, 1280, 720, 30, true, track);
            Check(withChain.Contains("crop=w=iw*0.75"), "keten bevat bal-crop");
            Check(withChain.Contains("min(max("), "uitdrukking klemt binnen de randen");
            string noChain = EditorExporter.BuildVisualChain(seg, 1280, 720, 30, true, null);
            Check(!noChain.Contains("crop=w=iw*0.75"), "geen crop zonder spoor");
            string previewChain = EditorExporter.BuildVisualChain(seg, 0, 0, 0, false, track, 3.0);
            Check(previewChain.Contains("crop=w=iw*0.75"), "voorbeeld toont statische crop op t=3");

            // ── 4. export met bal volgen + verificatie van de uitvoer ──────
            Console.WriteLine("\nStap 4: export volgt de bal echt (uitsnijding beweegt mee)");
            var proj = new EditorProject();
            proj.Media.Add(new EditMedia
            {
                Path = ball, Name = "ball.mp4", Duration = 6,
                Width = 1280, Height = 720, HasVideo = true, HasAudio = false, Kind = "video"
            });
            proj.Segments.Add(new EditSegment { MediaPath = ball, In = 0, Out = 6 });
            var req = new ExportRequest
            {
                Project = proj, OutputPath = outBall, Format = "mp4",
                Width = 1280, Height = 720, Fps = 30
            };
            var res = await EditorExporter.ExportAsync(req, _ => { }, CancellationToken.None);
            Check(res.Ok, "export geslaagd" + (res.Ok ? "" : ": " + res.Error));

            if (res.Ok)
            {
                // Verwachte positie in de uitvoer: uitsnijding van 75% die op de bal is uitgelijnd.
                // t=1: links geklemd (ox=0) → 0.1875/0.75 = 0.250
                // t=3: gecentreerd → 0.500
                // t=5: rechts geklemd (ox=0.25) → (0.65625-0.25)/0.75 = 0.542
                foreach (var (t, expX) in new[] { (1.0, 0.250), (3.0, 0.500), (5.0, 0.542) })
                {
                    string raw = Path.Combine(dir, $"f_{t}.raw");
                    if (!ExtractFrameRgb(outBall, t, raw))
                    {
                        Check(false, $"frame t={t}s uit uitvoer lezen");
                        continue;
                    }
                    var rgb = File.ReadAllBytes(raw);
                    bool found = BallTracker.DetectBall(rgb, 256, 144, out double ox, out double oy);
                    Check(found && Math.Abs(ox - expX) < 0.10 && Math.Abs(oy - 0.5) < 0.10,
                        found
                            ? $"t={t}s uitvoer volgt bal: x={ox:0.000} (verwacht {expX:0.000}), y={oy:0.000}"
                            : $"t={t}s bal niet herkend in uitvoer");
                }

                // Bewijs dat het NIET om een toevallige statische crop gaat: de uitvoerpositie
                // moet over de tijd veranderen (statische middencrop zou ~0.08/0.40/0.71 geven).
                Console.WriteLine("       (statische middencrop zou 0.083 / 0.396 / 0.708 geven)");
            }

            // ── 5. fallback zonder bal ─────────────────────────────────────
            Console.WriteLine("\nStap 5: video zonder oranje bal (graceful fallback)");
            var trackNone = await BallTracker.PrefetchAsync(noBall, 0, 6);
            Check(trackNone == null || !trackNone.Usable, "geen bruikbaar spoor zonder bal");

            var proj2 = new EditorProject();
            proj2.Media.Add(new EditMedia
            {
                Path = noBall, Name = "noball.mp4", Duration = 6,
                Width = 1280, Height = 720, HasVideo = true, HasAudio = false, Kind = "video"
            });
            proj2.Segments.Add(new EditSegment { MediaPath = noBall, In = 0, Out = 6 });
            var res2 = await EditorExporter.ExportAsync(new ExportRequest
            {
                Project = proj2, OutputPath = outNoBall, Format = "mp4",
                Width = 1280, Height = 720, Fps = 30
            }, _ => { }, CancellationToken.None);
            Check(res2.Ok, "export zonder bal geslaagd" + (res2.Ok ? "" : ": " + res2.Error));

            // ── 6. live-detector (zoals het preview-venster die gebruikt) ──
            Console.WriteLine("\nStap 6: live-detector volgt de bal frame voor frame");
            {
                string allRaw = Path.Combine(dir, "all8.raw");
                var genAll = Ff($"-y -hide_banner -loglevel error -i \"{ball}\" -vf fps=8,scale=256:144 -f rawvideo -pix_fmt rgb24 \"{allRaw}\"");
                Check(genAll.Code == 0 && File.Exists(allRaw), "8 fps-reeks gemaakt");
                var bytes = File.ReadAllBytes(allRaw);
                int fs = 256 * 144 * 3;
                int frames = bytes.Length / fs;
                var live = new BallTracker.LiveDetector(256, 144);
                var buf = new byte[fs];
                int hits = 0, n1 = 0, n3 = 0;
                double sx1 = 0, sx3 = 0;
                for (int i = 0; i < frames; i++)
                {
                    Array.Copy(bytes, (long)i * fs, buf, 0, fs);
                    if (!live.Step(buf, out double x, out double y)) continue;
                    hits++;
                    double t = i / 8.0;
                    if (t >= 0.75 && t <= 1.5) { sx1 += x; n1++; }
                    else if (t >= 2.75 && t <= 3.5) { sx3 += x; n3++; }
                }
                Check(frames >= 40, $"frames gelezen: {frames}");
                Check(hits >= frames * 0.8,
                    $"live-dekking {hits}/{frames} ({100.0 * hits / Math.Max(1, frames):0}%)");
                Check(n1 > 0 && Math.Abs(sx1 / n1 - 240.0 / 1280) < 0.10,
                    n1 > 0 ? $"t≈1s live: x={sx1 / n1:0.000} (verwacht 0.188)" : "geen detecties rond t=1s");
                Check(n3 > 0 && Math.Abs(sx3 / n3 - 540.0 / 1280) < 0.10,
                    n3 > 0 ? $"t≈3s live: x={sx3 / n3:0.000} (verwacht 0.422)" : "geen detecties rond t=3s");
            }

            // ── 7. auto-clip krijgt automatisch de volgende uitsnijding ─────
            Console.WriteLine("\nStap 7: auto-clip volgt de bal (zoals ClipService het toepast)");
            Check(BallFollow.IsFollowedGame("Rocket League"), "Rocket League valt onder bal volgen");
            Check(!BallFollow.IsFollowedGame("Counter-Strike 2"), "andere games vallen er niet onder");
            Check(!BallFollow.IsFollowedGame(null), "lege gamenaam valt er niet onder");

            string clipRl = Path.Combine(dir, "clip_rl.mp4");
            File.Copy(ball, clipRl, true);
            var (cw0, ch0) = FFmpegLocator.ProbeResolution(clipRl);
            bool applied = await BallFollow.ApplyToClipAsync(clipRl, 12000, 60, "libx264");
            Check(applied, "clip bijgewerkt met bal volgen");
            if (applied)
            {
                var (cw1, ch1) = FFmpegLocator.ProbeResolution(clipRl);
                Check(cw0 == cw1 && ch0 == ch1, $"resolutie behouden ({cw1}x{ch1})");
                string rawClip = Path.Combine(dir, "f_clip.raw");
                if (ExtractFrameRgb(clipRl, 3, rawClip))
                {
                    var rgb = File.ReadAllBytes(rawClip);
                    bool found = BallTracker.DetectBall(rgb, 256, 144, out double cx, out double cy);
                    Check(found && Math.Abs(cx - 0.5) < 0.12 && Math.Abs(cy - 0.5) < 0.12,
                        found ? $"clip t=3s gecentreerd op bal: x={cx:0.000}, y={cy:0.000}"
                              : "clip t=3s bal niet herkend");
                }
                else Check(false, "frame uit de bijgewerkte clip lezen");
            }

            string clipNo = Path.Combine(dir, "clip_noball.mp4");
            File.Copy(noBall, clipNo, true);
            long sizeBefore = new FileInfo(clipNo).Length;
            bool appliedNone = await BallFollow.ApplyToClipAsync(clipNo, 12000, 60, "libx264");
            Check(!appliedNone && new FileInfo(clipNo).Length == sizeBefore,
                "clip zonder bal blijft ongewijzigd");

            Console.WriteLine("\n=== " + (_failures == 0 ? "ALLE TESTS GESLAAGD" : _failures + " TEST(S) MISLUKT") + " ===");
            Console.WriteLine("Testbestanden: " + dir);
            return _failures == 0 ? 0 : 1;
        }
    }
}
