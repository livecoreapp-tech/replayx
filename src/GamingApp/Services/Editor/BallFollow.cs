using System;
using System.IO;
using System.Threading.Tasks;

namespace GamingApp.Services.Editor;

/// <summary>
/// Past de "bal volgen"-uitsnijding toe op net aangemaakte clips: alleen Rocket League
/// (oranje bal) en altijd automatisch. Faalt stil — bij twijfel blijft de clip rauw.
/// </summary>
public static class BallFollow
{
    /// <summary>Alleen Rocket League valt onder "bal volgen" (oranje bal).</summary>
    public static bool IsFollowedGame(string game) =>
        !string.IsNullOrEmpty(game) &&
        game.Contains("Rocket League", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Analyseert de clip en vervangt die door een versie waarin de uitsnijding (75%)
    /// de bal volgt, teruggeschaald naar de originele afmetingen. Retourneert true als
    /// de clip is vervangen; elk falen laat de originele clip ongemoeid.
    /// </summary>
    public static async Task<bool> ApplyToClipAsync(string path, int bitrateKbps, int fps, string encoder)
    {
        try
        {
            var ff = FFmpegLocator.Get();
            if (!ff.Available || string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            double dur = FFmpegLocator.ProbeDuration(path);
            if (dur < 1)
            {
                App.Log("CLIP", $"bal volgen overgeslagen: onbekende duur ({dur:0.###}s) van {Path.GetFileName(path)}");
                return false;
            }

            var track = await BallTracker.PrefetchAsync(path, 0, dur).ConfigureAwait(false);
            string follow = EditorExporter.BallFollowFilter(track, 0, 1);
            if (follow.Length == 0)
            {
                App.Log("CLIP", $"bal volgen overgeslagen: geen bruikbaar spoor " +
                                $"(dekking={(track?.Coverage ?? 0):P0}) in {Path.GetFileName(path)}");
                return false; // geen bruikbaar spoor → rauwe clip behouden
            }

            var (w, h) = FFmpegLocator.ProbeResolution(path);
            if (w < 16 || h < 16)
            {
                App.Log("CLIP", "bal volgen overgeslagen: onbekende resolutie");
                return false;
            }

            // crop = 75% van het beeld, weer opgeschaald naar de originele afmetingen (1.33x zoom)
            string vf = follow +
                        $",scale={w}:{h}:force_original_aspect_ratio=decrease,pad={w}:{h}:(ow-iw)/2:(oh-ih)/2:color=black";
            if (await ReencodeAsync(path, vf, bitrateKbps, fps, encoder).ConfigureAwait(false)) return true;

            // hardware-encoder faalt soms op deze tak → nog een keer met libx264
            if (!encoder.Equals("libx264", StringComparison.OrdinalIgnoreCase))
                return await ReencodeAsync(path, vf, bitrateKbps, fps, "libx264").ConfigureAwait(false);
            return false;
        }
        catch (Exception ex)
        {
            App.Log("CLIP", "bal volgen fout: " + ex.Message);
            return false;
        }
    }

    private static async Task<bool> ReencodeAsync(string path, string vf, int bitrateKbps, int fps, string encoder)
    {
        return await Task.Run(() =>
        {
            var ff = FFmpegLocator.Get();
            string tmp = path + ".follow.mp4";
            try
            {
                var (code, output) = ProcessHelper.Run(ff.FfmpegPath,
                    $"-y -hide_banner -loglevel error -i \"{path}\" -vf \"{vf}\" " +
                    $"{FFmpegLocator.EncodeArgs(encoder, bitrateKbps, fps)} " +
                    "-c:a copy -movflags +faststart -pix_fmt yuv420p " +
                    $"\"{tmp}\"",
                    300000);
                if (code != 0 || !File.Exists(tmp) || new FileInfo(tmp).Length < 1024)
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                    App.Log("CLIP", $"bal volgen {encoder} mislukt (rc={code}): {output.Trim()}");
                    return false;
                }
                File.Delete(path);
                File.Move(tmp, path);
                App.Log("CLIP", "bal volgen toegepast op " + Path.GetFileName(path));
                return true;
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                App.Log("CLIP", "bal volgen fout: " + ex.Message);
                return false;
            }
        }).ConfigureAwait(false);
    }
}
