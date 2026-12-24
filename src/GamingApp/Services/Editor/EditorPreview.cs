using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace GamingApp.Services.Editor;

/// <summary>Rendert één voorbeeldframe met de volledige beeldketen (zichtbare aanpassingen).</summary>
public static class EditorPreview
{
    private static int _frame;

    public static string TempDir => Path.Combine(Path.GetTempPath(), "wolfcore_preview");

    /// <summary>Rendert de brontijd srcTime van het segment naar een JPEG; retourneert het pad of null.</summary>
    public static async Task<string> RenderFrameAsync(EditSegment seg, double srcTime, CancellationToken ct)
    {
        var ff = FFmpegLocator.Get();
        if (ff.Available == false || seg == null || !File.Exists(seg.MediaPath)) return null;

        try
        {
            Directory.CreateDirectory(TempDir);
            int n = Interlocked.Increment(ref _frame);
            string outPath = Path.Combine(TempDir, $"prev_{n % 4}.jpg");

            var track = BallTracker.TryGet(seg.MediaPath, seg.In, seg.Out);
            if (track == null && seg.Out - seg.In >= 0.5)
                _ = BallTracker.PrefetchAsync(seg.MediaPath, seg.In, seg.Out, lowPriority: true);

            var filters = EditorExporter.BuildVisualChain(seg, 0, 0, 0, false, track, srcTime);
            var parts = new System.Collections.Generic.List<string>();
            if (filters.Length > 0) parts.Add(filters);
            parts.Add("scale=1280:720:force_original_aspect_ratio=decrease");
            string vf = string.Join(",", parts);

            string args = $"-y -hide_banner -loglevel error -ss {EditorExporter.F(Math.Max(0, srcTime))} " +
                          $"-i \"{seg.MediaPath}\" -frames:v 1 -vf \"{vf}\" -q:v 3 \"{outPath}\"";

            var (code, _) = await Task.Run(() => ProcessHelper.Run(ff.FfmpegPath, args, 9000), ct);
            if (code == 0 && File.Exists(outPath)) return outPath;
            return null;
        }
        catch (OperationCanceledException) { return null; }
        catch { return null; }
    }

    /// <summary>Maakt een thumbnail voor de medbibliotheek (video's); afbeeldingen hoeven niet.</summary>
    public static string MakeThumbnail(string mediaPath, double duration)
    {
        try
        {
            var ff = FFmpegLocator.Get();
            if (ff.Available == false) return "";
            string dir = Path.Combine(Path.GetTempPath(), "wolfcore_thumbs");
            Directory.CreateDirectory(dir);
            string name = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(
                System.Text.Encoding.UTF8.GetBytes(mediaPath.ToLowerInvariant())))[..16] + ".jpg";
            string outPath = Path.Combine(dir, name);
            if (File.Exists(outPath)) return outPath;
            double ss = Math.Clamp(duration * 0.1, 0.1, 5);
            string args = $"-y -hide_banner -loglevel error -ss {EditorExporter.F(ss)} -i \"{mediaPath}\" " +
                          "-frames:v 1 -vf \"scale=320:-2\" -q:v 5 \"" + outPath + "\"";
            var (code, _) = ProcessHelper.Run(ff.FfmpegPath, args, 12000);
            return code == 0 && File.Exists(outPath) ? outPath : "";
        }
        catch { return ""; }
    }
}
