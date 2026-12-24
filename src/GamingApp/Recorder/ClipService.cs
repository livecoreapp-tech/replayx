using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using GamingApp.Models;
using GamingApp.Services;
using GamingApp.Services.Editor;

namespace GamingApp.Recorder;

public sealed class ClipService
{
    private readonly RecorderService _video;
    private readonly AudioRingRecorder _audio;
    private readonly IRecorderEnvironment _env;

    public event Action<ClipInfo> ClipCreated;
    public string LastError { get; private set; } = "";

    private int _busy;
    /// <summary>True zolang er een clip wordt gemaakt (gebruikt om updates niet te blokkeren).</summary>
    public bool IsBusy => System.Threading.Volatile.Read(ref _busy) > 0;

    public ClipService(RecorderService video, AudioRingRecorder audio, IRecorderEnvironment env)
    {
        _video = video;
        _audio = audio;
        _env = env;
    }

    public ClipInfo CreateClip(DateTime startUtc, DateTime endUtc, string game, string eventKey,
        string eventName, string source, string storagePath = null, string title = null)
    {
        System.Threading.Interlocked.Increment(ref _busy);
        try
        {
            var ff = FFmpegLocator.Get();
            if (!ff.Available) throw new Exception("ffmpeg niet gevonden");

            var (earliest, latest) = _video.BufferRange();
            if (endUtc > latest) endUtc = latest;
            if (startUtc < earliest) startUtc = earliest;
            if ((endUtc - startUtc).TotalSeconds < 0.5)
                startUtc = endUtc.AddSeconds(-0.5);
            if ((endUtc - startUtc).TotalSeconds < 0.5)
            {
                LastError = "Buffer te kort voor clip";
                App.Log("CLIP", LastError);
                return null;
            }

            var vsegs = _video.GetSegments(startUtc, endUtc);
            if (vsegs.Count == 0)
            {
                LastError = "Geen videodata in buffer voor dit tijdstip";
                App.Log("CLIP", $"{LastError} ({startUtc:O} - {endUtc:O})");
                return null;
            }
            var asegs = _audio.GetSegments(startUtc, endUtc);

            string work = Path.Combine(AppPaths.WorkDir, "clip_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(work);
            try
            {
                // stabilize the newest segment: it may still be written by the live recorder
                string lastPath = vsegs[^1].Path;
                string snap = Mp4Snapshot.CopyComplete(lastPath, work);
                if (!string.IsNullOrEmpty(snap))
                    vsegs[vsegs.Count - 1] = new MediaSegment
                    {
                        Path = snap,
                        StartUtc = vsegs[^1].StartUtc,
                        EndUtc = vsegs[^1].EndUtc
                    };
                else if (vsegs.Count > 1)
                    vsegs.RemoveAt(vsegs.Count - 1); // live segment has no complete fragment yet
                else
                {
                    LastError = "Buffer te kort: live segment bevat nog geen complete fragment";
                    App.Log("CLIP", LastError);
                    return null;
                }

                string joinedVideo = JoinVideo(vsegs, work);
                string joinedAudio = asegs.Count > 0 ? JoinAudio(asegs, work) : null;

                double vFirst = vsegs[0].StartUtc.TotalEpoch();
                double vOff = Math.Max(0, startUtc.TotalEpoch() - vFirst);
                double dur = (endUtc - startUtc).TotalSeconds;
                double lastVideoEnd = vsegs[^1].EndUtc.TotalEpoch();
                double maxDur = lastVideoEnd - startUtc.TotalEpoch();
                if (maxDur > 0 && dur > maxDur) dur = maxDur;
                if (dur < 0.5) dur = 0.5;

                // clamp to the flushed (readable) part of a live segment so we never read a torn tail
                try
                {
                    double readable = FFmpegLocator.ProbeDuration(vsegs[^1].Path);
                    if (readable > 0)
                    {
                        double joinedReadable =
                            (vsegs[^1].StartUtc - vsegs[0].StartUtc).TotalSeconds + readable;
                        if (vOff + dur > joinedReadable)
                            dur = Math.Max(0.5, joinedReadable - vOff);
                    }
                }
                catch { }

                double aOff = 0;
                if (joinedAudio != null && asegs.Count > 0)
                {
                    double aFirst = asegs[0].StartUtc.TotalEpoch();
                    aOff = Math.Max(0, startUtc.TotalEpoch() - aFirst);
                    double audioEnd = asegs[^1].EndUtc.TotalEpoch();
                    double aMax = audioEnd - startUtc.TotalEpoch();
                    if (aMax > 0 && aOff + dur > aMax) dur = Math.Max(0.5, aMax - aOff);
                }

                string rawOut = Path.Combine(work, "out.mp4");
                string encoder = _env.Settings.Encoder == "auto" ? ff.Encoder : _env.Settings.Encoder;
                App.Log("CLIP", $"mux in={joinedVideo} segs={vsegs.Count} vOff={vOff:0.###} dur={dur:0.###} enc={encoder}");
                int clipFps = Math.Clamp(_env.Settings.Fps, 10, 120);
                int clipBitrate = Math.Clamp(_env.Settings.VideoBitrateKbps, 500, 100000);
                string usedEncoder = encoder;
                var mux = RunMux(ff, joinedVideo, vOff, joinedAudio, aOff, dur, rawOut, encoder, clipBitrate, clipFps);
                if (mux.Code != 0)
                {
                    usedEncoder = "libx264";
                    mux = RunMux(ff, joinedVideo, vOff, joinedAudio, aOff, dur, rawOut, "libx264", clipBitrate, clipFps);
                }
                if (mux.Code != 0 || !File.Exists(rawOut) || new FileInfo(rawOut).Length < 1024)
                    throw new Exception($"Clip export mislukt (rc={mux.Code}): {mux.Output.Trim()}");

                // Bal volgen: alleen Rocket League, altijd automatisch. De uitsnijding volgt
                // de bal; faalt de detectie dan blijft de rauwe clip behouden.
                if (BallFollow.IsFollowedGame(game))
                    BallFollow.ApplyToClipAsync(rawOut, clipBitrate, clipFps, usedEncoder).GetAwaiter().GetResult();

                string thumb = Path.Combine(AppPaths.ThumbDir, Guid.NewGuid().ToString("N") + ".jpg");
                ProcessHelper.Run(ff.FfmpegPath,
                    $"-y -hide_banner -loglevel error -ss {Math.Min(1.0, dur / 2).ToString(CultureInfo.InvariantCulture)} -i \"{rawOut}\" -frames:v 1 -vf scale=480:-2 \"{thumb}\"",
                    30000);

                var (w, h) = FFmpegLocator.ProbeResolution(rawOut);
                double probe = FFmpegLocator.ProbeDuration(rawOut);
                double duration = probe > 0 ? probe : dur;

                string dir = ResolveClipDir(game, storagePath);
                Directory.CreateDirectory(dir);
                string stamp = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
                string baseName = $"{Sanitize(game)}_{Sanitize(string.IsNullOrEmpty(eventName) ? eventKey : eventName)}_{stamp}";
                string dest = Path.Combine(dir, baseName + ".mp4");
                int n = 1;
                while (File.Exists(dest)) dest = Path.Combine(dir, $"{baseName}_{n++}.mp4");

                File.Move(rawOut, dest);

                // App-vault: de platte MP4 wordt versleuteld en verwijderd.
                // Afspelen/exporteren gebeurt met een tijdelijk previewbestand dat
                // na gebruik wordt verwijderd.
                dest = ClipVault.EncryptAndReplace(dest);
                long size = new FileInfo(dest).Length;

                var clip = new ClipInfo
                {
                    GameName = game,
                    EventKey = eventKey ?? "",
                    EventName = eventName ?? "",
                    Title = string.IsNullOrEmpty(title) ? $"{game} - {eventName}" : title,
                    FilePath = dest,
                    ThumbnailPath = File.Exists(thumb) ? thumb : "",
                    CreatedUtc = DateTime.UtcNow,
                    DurationSeconds = duration,
                    FileSizeBytes = size,
                    Source = source ?? "manual",
                    Width = w,
                    Height = h
                };
                clip.Id = (int)Database.Instance.InsertClip(clip);
                App.Log("CLIP", $"created: {dest} ({duration:0.0}s, {size} bytes)");
                ClipCreated?.Invoke(clip);
                return clip;
            }
            finally
            {
                try { Directory.Delete(work, true); } catch { }
            }
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            App.Log("CLIP", "fout: " + ex);
            _env.Notify("Clip fout: " + ex.Message);
            return null;
        }
        finally
        {
            System.Threading.Interlocked.Decrement(ref _busy);
        }
    }

    private string JoinVideo(List<MediaSegment> segs, string work)
    {
        if (segs.Count == 1) return segs[0].Path;
        string list = Path.Combine(work, "vlist.txt");
        File.WriteAllLines(list, segs.Select(s => $"file '{s.Path.Replace("\\", "/")}'"));
        string joined = Path.Combine(work, "vjoined.mp4");
        var ff = FFmpegLocator.Get();
        var (code, output) = ProcessHelper.Run(ff.FfmpegPath,
            $"-y -hide_banner -loglevel error -f concat -safe 0 -i \"{list}\" -c copy \"{joined}\"", 60000);
        if (code != 0 || !File.Exists(joined))
            throw new Exception("Video concat mislukt: " + output);
        return joined;
    }

    private string JoinAudio(List<MediaSegment> segs, string work)
    {
        if (segs.Count == 1) return segs[0].Path;
        string list = Path.Combine(work, "alist.txt");
        File.WriteAllLines(list, segs.Select(s => $"file '{s.Path.Replace("\\", "/")}'"));
        string joined = Path.Combine(work, "ajoined.wav");
        var ff = FFmpegLocator.Get();
        var (code, output) = ProcessHelper.Run(ff.FfmpegPath,
            $"-y -hide_banner -loglevel error -f concat -safe 0 -i \"{list}\" -c copy \"{joined}\"", 60000);
        if (code != 0 || !File.Exists(joined))
        {
            // PCM concat fallback (re-encode)
            (code, output) = ProcessHelper.Run(ff.FfmpegPath,
                $"-y -hide_banner -loglevel error -f concat -safe 0 -i \"{list}\" -c:a pcm_s16le \"{joined}\"", 60000);
            if (code != 0 || !File.Exists(joined)) return null;
        }
        return joined;
    }

    private static (int Code, string Output) RunMux(FfmpegInfo ff, string video, double vOff, string audio, double aOff,
        double dur, string output, string encoder, int bitrateKbps, int fps)
    {
        var sb = new StringBuilder();
        sb.Append("-y -hide_banner -loglevel error ");
        sb.Append($"-ss {vOff.ToString(CultureInfo.InvariantCulture)} -t {dur.ToString(CultureInfo.InvariantCulture)} -err_detect ignore_err -i \"{video}\" ");
        if (!string.IsNullOrEmpty(audio) && File.Exists(audio))
            sb.Append($"-ss {aOff.ToString(CultureInfo.InvariantCulture)} -t {dur.ToString(CultureInfo.InvariantCulture)} -i \"{audio}\" ");
        sb.Append("-map 0:v:0 ");
        if (!string.IsNullOrEmpty(audio) && File.Exists(audio)) sb.Append("-map 1:a:0 ");
        sb.Append(FFmpegLocator.EncodeArgs(encoder, bitrateKbps, fps));
        sb.Append(" -c:a aac -b:a 192k -ar 48000 -movflags +faststart -pix_fmt yuv420p ");
        sb.Append($"\"{output}\"");
        return ProcessHelper.Run(ff.FfmpegPath, sb.ToString(), 180000);
    }

    public string ResolveClipDir(string game, string storagePath)
    {
        var settings = _env.Settings;
        string root = string.IsNullOrWhiteSpace(settings.ClipsRoot) ? AppPaths.DefaultClipsRoot() : settings.ClipsRoot;
        if (!string.IsNullOrWhiteSpace(storagePath))
        {
            string p = storagePath
                .Replace("{ClipsRoot}", root)
                .Replace("{Game}", Sanitize(game))
                .Replace("{Documents}", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
            if (Path.IsPathRooted(p)) return p;
            return Path.Combine(root, p);
        }
        string safeGame = Sanitize(string.IsNullOrWhiteSpace(game) ? "Other" : game);
        return Path.Combine(root, safeGame);
    }

    public static string Sanitize(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Other";
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var c in name)
            sb.Append(Array.IndexOf(invalid, c) >= 0 || c == ':' ? '_' : c);
        var result = sb.ToString().Replace(' ', '_').Trim();
        return result.Length == 0 ? "Other" : result;
    }

    public void EnsureThumbnail(ClipInfo clip)
    {
        if (clip == null || !string.IsNullOrEmpty(clip.ThumbnailPath) && File.Exists(clip.ThumbnailPath)) return;
        if (!File.Exists(clip.FilePath)) return;
        var ff = FFmpegLocator.Get();
        if (!ff.Available) return;
        string thumb = Path.Combine(AppPaths.ThumbDir, Guid.NewGuid().ToString("N") + ".jpg");
        string preview = "";
        try
        {
            preview = ClipVault.PreparePreview(clip.FilePath);
            ProcessHelper.Run(ff.FfmpegPath,
                $"-y -hide_banner -loglevel error -ss 1 -i \"{preview}\" -frames:v 1 -vf scale=480:-2 \"{thumb}\"", 30000);
        }
        finally
        {
            ClipVault.DeletePreview(preview);
        }
        if (File.Exists(thumb))
        {
            clip.ThumbnailPath = thumb;
        }
    }

    public void DeleteClip(ClipInfo clip)
    {
        try { if (File.Exists(clip.FilePath)) File.Delete(clip.FilePath); } catch { }
        try { if (!string.IsNullOrEmpty(clip.ThumbnailPath) && File.Exists(clip.ThumbnailPath)) File.Delete(clip.ThumbnailPath); } catch { }
        Database.Instance.DeleteClip(clip.Id);
    }
}

internal static class DateTimeEpochExt
{
    public static double TotalEpoch(this DateTime dt) => dt.Ticks / (double)TimeSpan.TicksPerSecond;
}
