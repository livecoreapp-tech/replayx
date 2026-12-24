using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using GamingApp.Models;
using GamingApp.Services;
using GamingApp.Services.Editor;

namespace GamingApp.Pages;

public partial class ClipPlaybackWindow : Window
{
    private readonly ClipInfo _clip;
    private readonly string _preview;
    private readonly DispatcherTimer _timer;
    private bool _seeking;

    public ClipPlaybackWindow(ClipInfo clip)
    {
        InitializeComponent();
        _clip = clip;
        _preview = ClipVault.PreparePreview(clip.FilePath);
        TitleText.Text = string.IsNullOrWhiteSpace(clip.Title) ? Path.GetFileName(clip.FilePath) : clip.Title;
        VaultText.Text = ClipVault.IsEncrypted(clip.FilePath)
            ? "VERSLEUTELD CLIPVAULT • TIJDELIJK AFSPEELBESTAND"
            : "REPLAYX APP-PREVIEW";

        Video.Source = new Uri(_preview, UriKind.Absolute);
        Video.Play();

        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) => UpdateTime();
        _timer.Start();
        Closed += (_, _) =>
        {
            _timer.Stop();
            Video.Stop();
            Video.Close();
            ClipVault.DeletePreview(_preview);
        };
    }

    private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed) try { DragMove(); } catch { }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        if (Video.Clock?.IsPaused == true)
        {
            Video.Play();
            PlayPauseButton.Content = "Ⅱ";
        }
        else
        {
            Video.Pause();
            PlayPauseButton.Content = "▶";
        }
    }

    private void Seek_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_seeking || Video.NaturalDuration.HasTimeSpan == false) return;
        var duration = Video.NaturalDuration.TimeSpan;
        Video.Position = TimeSpan.FromTicks((long)(duration.Ticks * Seek.Value / 1000.0));
    }

    private void UpdateTime()
    {
        if (Video.NaturalDuration.HasTimeSpan)
        {
            var duration = Video.NaturalDuration.TimeSpan;
            _seeking = true;
            Seek.Value = duration.TotalSeconds <= 0 ? 0 : Video.Position.Ticks / (double)duration.Ticks * 1000.0;
            _seeking = false;
            TimeText.Text = $"{Format(Video.Position)} / {Format(duration)}";
        }
    }

    private static string Format(TimeSpan t)
        => t.TotalHours >= 1 ? $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes:00}:{t.Seconds:00}";

    private void Video_MediaEnded(object sender, RoutedEventArgs e)
    {
        Video.Position = TimeSpan.Zero;
        PlayPauseButton.Content = "▶";
    }

    private async void Export_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Clip downloaden",
            FileName = (string.IsNullOrWhiteSpace(_clip.Title) ? Path.GetFileNameWithoutExtension(_preview) : _clip.Title) + "-REPLAYX.mp4",
            DefaultExt = ".mp4",
            Filter = "MP4-video (*.mp4)|*.mp4",
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            // Standaard export is watermarked. Een echte premium-licentie/betaalflow
            // is nog niet aanwezig, dus er wordt geen neppe premiumstatus ingesteld.
            var ff = FFmpegLocator.Get();
            if (!ff.Available) throw new InvalidOperationException("FFmpeg is niet beschikbaar.");

            // Bal volgen (altijd aan): analyseer waar de bal is; stil falen = gewoon exporteren.
            string follow = "";
            try
            {
                double dur = FFmpegLocator.ProbeDuration(_preview);
                if (dur > 0.5)
                {
                    var track = await BallTracker.PrefetchAsync(_preview, 0, dur);
                    follow = EditorExporter.BallFollowFilter(track, 0, 1);
                }
            }
            catch { }

            const string watermark = "drawtext=text='REPLAYX':fontcolor=white@0.72:fontsize=28:x=w-tw-28:y=h-th-28:box=1:boxcolor=0x000000@0.45:boxborderw=8";
            string chain = follow.Length > 0 ? follow + "," + watermark : watermark;
            var args = $"-y -hide_banner -loglevel error -i \"{_preview}\" -vf \"{chain}\" -c:v libx264 -preset veryfast -crf 20 -c:a aac -b:a 192k \"{dialog.FileName}\"";
            var (code, output) = await Task.Run(() => ProcessHelper.Run(ff.FfmpegPath, args, 600000));
            if (code != 0 || !File.Exists(dialog.FileName))
                throw new InvalidOperationException(output.Length > 500 ? output[..500] : output);
            App.Runtime?.Notify("Clip gedownload met REPLAYX-watermerk.");
        }
        catch (Exception ex)
        {
            App.Runtime?.Notify("Clip downloaden mislukt: " + ex.Message);
        }
    }
}
