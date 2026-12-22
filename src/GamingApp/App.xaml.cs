using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Threading;

namespace GamingApp;

public partial class App : Application
{
    private System.Threading.Mutex _instanceMutex;
    public static AppRuntime Runtime { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        _instanceMutex = new System.Threading.Mutex(true, @"Local\REPLAYX.SingleInstance", out bool isFirstInstance);
        if (!isFirstInstance)
        {
            Shutdown();
            return;
        }
        DispatcherUnhandledException += OnUnhandled;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Log("FATAL", args.ExceptionObject?.ToString() ?? "unknown");

        try
        {
            Runtime = new AppRuntime();
            Runtime.Initialize();
        }
        catch (Exception ex)
        {
            Log("INIT", ex.ToString());
            MessageBox.Show("Initialisatie fout:\n" + ex.Message, "REPLAYX",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }

        if (e.Args.Any(a => a.Equals("--selftest-update", StringComparison.OrdinalIgnoreCase)))
        {
            _ = SelfTestUpdateAsync();
            return;
        }

        if (e.Args.Any(a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase)))
        {
            _ = SelfTestAsync();
            return;
        }

        var w = new MainWindow();
        MainWindow = w;
        w.Show();
    }

    /// <summary>Headless check of the update flow: manifest check + download + extract. Writes to the log.</summary>
    private async System.Threading.Tasks.Task SelfTestUpdateAsync()
    {
        try
        {
            var u = Runtime?.Updates;
            if (u == null)
            {
                Log("UPT", "selftest: runtime ontbreekt");
                Shutdown();
                return;
            }
            Log("UPT", $"selftest start server={Runtime.Settings.ServerUrl} current={u.CurrentVersion}");
            var info = await u.CheckAsync();
            if (info == null)
            {
                Log("UPT", "check mislukt: " + u.LastError);
            }
            else
            {
                string sha = string.IsNullOrEmpty(info.Sha256) ? "-" : info.Sha256[..Math.Min(16, info.Sha256.Length)];
                Log("UPT", $"manifest version={info.Version} updateAvailable={u.UpdateAvailable} size={info.Size} sha={sha}");
                if (u.UpdateAvailable)
                {
                    var dir = await u.DownloadAsync(new Progress<double>(p =>
                    {
                        if ((int)(p / 20) != _lastStep) { _lastStep = (int)(p / 20); Log("UPT", $"download {p:0}%"); }
                    }));
                    Log("UPT", "geextracteerd: " + dir);
                    Log("UPT", "REPLAYX.exe in pakket: " + File.Exists(Path.Combine(dir, "REPLAYX.exe")));
                }
            }
        }
        catch (Exception ex)
        {
            Log("UPT", "selftest fout: " + ex);
        }
        Shutdown();
    }

    private int _lastStep = -1;

    /// <summary>Headless end to end self test: engine, buffer, clip, hotkeys, server. Result in the log.</summary>
    private async System.Threading.Tasks.Task SelfTestAsync()
    {
        int pass = 0, fail = 0;
        void Result(string name, bool ok, string detail = "")
        {
            Log("TEST", $"{(ok ? "PASS" : "FAIL")} {name} {detail}");
            if (ok) pass++; else fail++;
        }

        string originalCapture = Runtime?.Settings?.CaptureMode ?? "window";
        try
        {
            var rt = Runtime;
            var ff = Services.FFmpegLocator.Get();
            Result("ffmpeg", ff.Available, $"{ff.VersionLine} encoder={ff.Encoder}");

            var games = Services.Database.Instance.GetGames();
            Result("database", games.Count > 0, $"{games.Count} games, {Services.Database.Instance.GetClips().Count} clips");

            // headless: forceer desktop-capture zodat de buffer ook zonder gamevenster draait
            if (originalCapture == "window") rt.Settings.CaptureMode = "desktop";

            Result("audio engine", rt.Audio.Running, rt.Audio.LastError);

            bool mixer = rt.Audio.State.Inputs.Count >= 3 &&
                         rt.Audio.State.Outputs.Any(o => o.Key == "recording") &&
                         rt.Audio.State.Inputs.Any(i => i.Key == "in-sound") &&
                         rt.Audio.State.Inputs.Any(i => i.Key == "in-mono");
            Result("mixer kanalen", mixer,
                $"{rt.Audio.State.Inputs.Count} in / {rt.Audio.State.Outputs.Count} uit");

            bool recOk = rt.Recorder.IsRecording;
            for (int i = 0; i < 10 && !recOk; i++)
            {
                await System.Threading.Tasks.Task.Delay(1000);
                recOk = rt.Recorder.IsRecording;
            }
            Result("recorder", recOk, rt.Recorder.Status);

            Result("capture venster", originalCapture == "window", $"mode={originalCapture}");

            var pcm = Services.ClipSound.Load();
            Result("clip geluid", pcm != null && pcm.Length > 1000,
                pcm == null ? "bron niet gevonden" : $"{pcm.Length / 2} frames @48kHz");

            Result("retentie", rt.Settings.ClipRetentionAmount >= 0 &&
                               !string.IsNullOrEmpty(rt.Settings.ClipRetentionUnit),
                $"{rt.Settings.ClipRetentionAmount} {rt.Settings.ClipRetentionUnit}");

            (DateTime Earliest, DateTime Latest) range = default;
            for (int i = 0; i < 30; i++)
            {
                await System.Threading.Tasks.Task.Delay(1000);
                range = rt.Recorder.BufferRange();
                if ((range.Latest - range.Earliest).TotalSeconds >= 6) break;
            }
            Result("rolling buffer", range.Latest > range.Earliest,
                $"{(range.Latest - range.Earliest).TotalSeconds:0.0}s beschikbaar");

            var clip = rt.ManualClip();
            await System.Threading.Tasks.Task.Delay(500);
            Result("clip maken", clip != null && File.Exists(clip.FilePath),
                clip == null ? rt.Clips.LastError : $"{clip.FilePath} ({clip.DurationSeconds:0.0}s, {clip.FileSizeBytes} bytes)");

            int hk = rt.Hotkeys.Registered.Count;
            Result("hotkeys", hk >= 3, $"{hk} geregistreerd");

            try
            {
                var health = await rt.Api.GetJsonAsync<System.Text.Json.JsonElement>("api/health");
                Result("server health", true, health.ToString());
            }
            catch (Exception ex) { Result("server health", false, ex.Message); }

            var info = await rt.Updates.CheckAsync();
            Result("update manifest", info != null,
                info == null ? rt.Updates.LastError : $"versie {info.Version} update={rt.Updates.UpdateAvailable}");

            try
            {
                string tdir = Path.Combine(Services.AppPaths.WorkDir, "editortest");
                Directory.CreateDirectory(tdir);
                string tsrc = Path.Combine(tdir, "editorfixture.mp4");
                string tout = Path.Combine(tdir, "uitvoer.mp4");
                if (File.Exists(tout)) File.Delete(tout);
                Services.ProcessHelper.Run(ff.FfmpegPath,
                    $"-y -loglevel error -f lavfi -i testsrc2=size=640x360:rate=30 -f lavfi -i sine=frequency=440:sample_rate=44100 -t 2 -c:v libx264 -pix_fmt yuv420p -c:a aac \"{tsrc}\"",
                    120000);
                var em = Services.Editor.EditorExporter.Probe(tsrc);
                var eproj = new Services.Editor.EditorProject();
                eproj.Media.Add(em);
                eproj.Segments.Add(new Services.Editor.EditSegment
                {
                    MediaPath = em.Path, In = 0, Out = em.Duration, Speed = 2,
                    Text = "REPLAYX", TextStart = 0, TextDur = 1
                });
                var eres = await Services.Editor.EditorExporter.ExportAsync(
                    new Services.Editor.ExportRequest
                    {
                        Project = eproj, OutputPath = tout, Format = "mp4",
                        Width = 1280, Height = 720, Fps = 30, Quality = "snel"
                    }, null, System.Threading.CancellationToken.None);
                double edur = eres.Ok ? Services.FFmpegLocator.ProbeDuration(tout) : -1;
                var (ew, eh) = eres.Ok ? Services.FFmpegLocator.ProbeResolution(tout) : (0, 0);
                Result("editor export", eres.Ok && Math.Abs(edur - em.Duration / 2) < 0.4 && ew == 1280 && eh == 720,
                    eres.Ok ? $"uitvoer {edur:0.00}s (verwacht ~{em.Duration / 2:0.00}s), {ew}x{eh}"
                            : eres.Error);

                string tout2 = Path.Combine(tdir, "uitvoer_fade.mp4");
                if (File.Exists(tout2)) File.Delete(tout2);
                var eproj2 = new Services.Editor.EditorProject
                {
                    Join = Services.Editor.EditorJoin.Fade
                };
                eproj2.Media.Add(em);
                eproj2.Segments.Add(new Services.Editor.EditSegment { MediaPath = em.Path, In = 0, Out = 1, Speed = 2 });
                eproj2.Segments.Add(new Services.Editor.EditSegment { MediaPath = em.Path, In = 1, Out = 2, Speed = 1 });
                var eres2 = await Services.Editor.EditorExporter.ExportAsync(
                    new Services.Editor.ExportRequest
                    {
                        Project = eproj2, OutputPath = tout2, Format = "mp4",
                        Width = 1280, Height = 720, Fps = 30, Quality = "snel"
                    }, null, System.Threading.CancellationToken.None);
                double edur2 = eres2.Ok ? Services.FFmpegLocator.ProbeDuration(tout2) : -1;
                Result("editor overgang", eres2.Ok && Math.Abs(edur2 - 1.0) < 0.4,
                    eres2.Ok ? $"uitvoer {edur2:0.00}s (verwacht ~1,00s = 0,5+1,0-xfade0,5)"
                             : eres2.Error);
            }
            catch (Exception ex) { Result("editor export", false, ex.Message); }
        }
        catch (Exception ex)
        {
            Log("TEST", "FAIL onverwachte fout: " + ex);
            fail++;
        }

        try { if (Runtime != null) Runtime.Settings.CaptureMode = originalCapture; } catch { }

        Log("TEST", $"RESULTAAT pass={pass} fail={fail}");
        Environment.ExitCode = fail == 0 ? 0 : 1;
        Shutdown();
    }


    private void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log("UI", e.Exception.ToString());
        e.Handled = true;
    }

    private static string _logPath;
    private static readonly object _logLock = new();

    private static string ResolveLogPath()
    {
        string dir = Services.AppPaths.LogDir;
        string stamp = DateTime.Now.ToString("yyyyMMdd");
        foreach (var name in new[]
        {
            $"app_{stamp}.log",
            $"app_{stamp}_{DateTime.Now:HHmm}.log",
            $"gamingapp_{Environment.ProcessId}.log"
        })
        {
            string path = Path.Combine(dir, name);
            try
            {
                using (File.Open(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read)) { }
                return path;
            }
            catch { }
        }
        return null;
    }

    public static void Log(string tag, string message)
    {
        try
        {
            Directory.CreateDirectory(Services.AppPaths.LogDir);
            string line = $"[{DateTime.Now:HH:mm:ss}] [{tag}] {message}\r\n";
            lock (_logLock)
            {
                if (_logPath == null) _logPath = ResolveLogPath();
                try
                {
                    if (_logPath != null) File.AppendAllText(_logPath, line);
                }
                catch
                {
                    _logPath = ResolveLogPath();
                    if (_logPath != null) File.AppendAllText(_logPath, line);
                }
            }
        }
        catch { }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { Runtime?.Shutdown(); } catch { }
        try { _instanceMutex?.ReleaseMutex(); } catch { }
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
