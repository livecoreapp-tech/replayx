using System;
using System.Diagnostics;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using GamingApp.Services;
using GamingApp.Services.Editor;

namespace GamingApp;

/// <summary>
/// Live preview-venster voor "bal volgen": toont tijdens het opnemen (alleen Rocket League)
/// hoe de volgende uitsnijding eruitziet. Puur weergave — de opname zelf blijft volledig
/// beeld, zodat er nooit beeld verloren gaat als de detectie de bal even kwijtraakt.
/// </summary>
public sealed class BallFollowPreviewWindow : Window
{
    private const int SrcW = 640;              // weergaveresolutie van de live-stream
    private const int SrcH = 360;
    private const int DetW = 256;              // detectie (identiek aan de analyse in BallTracker)
    private const int DetH = 144;
    private const int StreamFps = 15;
    private const double CropFrac = EditorExporter.BallCropFrac;
    private const int CropW = (int)(SrcW * CropFrac);   // 480
    private const int CropH = (int)(SrcH * CropFrac);   // 270

    private readonly Image _image;
    private readonly TextBlock _status;
    private WriteableBitmap _bmp;
    private volatile bool _run;
    private string _input = "";
    private string _lastStatus = "";
    private Thread _thread;
    private Process _proc;
    private BallTracker.LiveDetector _det;
    private double _cx = 0.5, _cy = 0.5;   // genormaliseerde crop-positie (EMA)
    private bool _hasPos;
    private long _lastDetectTick;

    public BallFollowPreviewWindow()
    {
        Title = "REPLAYX — Bal volgen (live)";
        Topmost = true;
        ShowInTaskbar = false;
        Width = 496;
        Height = 330;
        MinWidth = 320;
        MinHeight = 220;
        ResizeMode = ResizeMode.CanResize;
        WindowStartupLocation = WindowStartupLocation.Manual;

        _image = new Image
        {
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _status = new TextBlock
        {
            Text = "starten...",
            Foreground = Brushes.White,
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(8, 4, 8, 4),
            IsHitTestVisible = false
        };

        var grid = new Grid();
        grid.Children.Add(_image);
        grid.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(170, 0, 0, 0)),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Bottom,
            Child = _status
        });
        Content = grid;

        // rechtsonder in het werkgebied (buiten de HUD/boost-midden-zone van games)
        var wa = SystemParameters.WorkArea;
        Left = wa.Right - Width - 16;
        Top = wa.Bottom - Height - 16;
    }

    /// <summary>Toont het venster en (her)start de live-stream met de invoer van de recorder.</summary>
    public void ShowPreview(string input)
    {
        input ??= "";
        if (IsVisible && _run && input == _input) return;
        StopStream();
        _input = input;
        _det = new BallTracker.LiveDetector(DetW, DetH);
        _hasPos = false;
        _cx = _cy = 0.5;
        _lastStatus = "";
        _bmp = new WriteableBitmap(CropW, CropH, 96, 96, PixelFormats.Rgb24, null);
        _image.Source = _bmp;
        if (!IsVisible) Show();

        if (string.IsNullOrEmpty(_input))
        {
            SetStatus("geen gamevenster beschikbaar");
            return;
        }

        _run = true;
        _thread = new Thread(ReadLoop) { IsBackground = true, Name = "ball-preview" };
        _thread.Start();
    }

    /// <summary>Verbergt het venster en stopt de stream.</summary>
    public void HidePreview()
    {
        StopStream();
        try { if (IsVisible) Hide(); } catch { }
        _lastStatus = "";
    }

    /// <summary>Slim sluiten: het venster wordt herbruikbaar (verbergen i.p.v. sluiten).</summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        var app = System.Windows.Application.Current;
        if (app != null && !app.Dispatcher.HasShutdownStarted)
        {
            e.Cancel = true;
            StopStream();
            try { Hide(); } catch { }
            return;
        }
        base.OnClosing(e);
    }

    private void StopStream()
    {
        _run = false;
        var p = _proc;
        _proc = null;
        if (p != null)
        {
            try { if (!p.HasExited) p.Kill(entireProcessTree: true); } catch { }
            try { p.Dispose(); } catch { }
        }
        var t = _thread;
        _thread = null;
        if (t is { IsAlive: true }) t.Join(750);
    }

    // ─────────────────────────── live stream ───────────────────────────

    private void ReadLoop()
    {
        try
        {
            var ff = FFmpegLocator.Get();
            if (!ff.Available) { SetStatus("ffmpeg niet gevonden"); return; }

            int frameSize = SrcW * SrcH * 3;
            var psi = new ProcessStartInfo
            {
                FileName = ff.FfmpegPath,
                Arguments = $"-hide_banner -loglevel error {_input} " +
                            $"-vf fps={StreamFps},scale={SrcW}:{SrcH} -f rawvideo -pix_fmt rgb24 pipe:1",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            var p = Process.Start(psi);
            if (p == null) { SetStatus("ffmpeg start mislukt"); return; }
            _proc = p;
            p.ErrorDataReceived += (_, e) => { if (e.Data != null) { } };
            p.BeginErrorReadLine();

            var frame = new byte[frameSize];
            var det = new byte[DetW * DetH * 3];
            int stride = CropW * 3;
            var cropPx = new byte[stride * CropH];
            int cropW = CropW, cropH = CropH;

            using var s = p.StandardOutput.BaseStream;
            int off = 0, need = frameSize;
            while (_run)
            {
                int n = s.Read(frame, off, need);
                if (n <= 0) break;
                off += n;
                need -= n;
                if (need > 0) continue;
                off = 0;
                need = frameSize;

                // detectie op de vaste 256x144-analyseresolutie (zelfde drempels als de export)
                Downscale(frame, SrcW, SrcH, det, DetW, DetH);
                if (_det.Step(det, out double bx, out double by))
                {
                    _cx += (bx - _cx) * 0.3;   // EMA: rustige, vloeiende uitsnijding
                    _cy += (by - _cy) * 0.3;
                    _hasPos = true;
                    _lastDetectTick = Environment.TickCount64;
                }

                // crop-positie klemmen binnen de randen (zelfde formule als de export)
                double ox = Math.Clamp(_cx - CropFrac / 2, 0, 1 - CropFrac);
                double oy = Math.Clamp(_cy - CropFrac / 2, 0, 1 - CropFrac);
                int x0 = (int)(ox * SrcW), y0 = (int)(oy * SrcH);
                for (int y = 0; y < cropH; y++)
                {
                    int srcOff = ((y0 + y) * SrcW + x0) * 3;
                    Array.Copy(frame, srcOff, cropPx, y * stride, stride);
                }

                bool recent = Environment.TickCount64 - _lastDetectTick < 700;
                string txt = !_hasPos ? "bal zoeken..." : recent ? "bal volgen — live" : "bal even kwijt (laatste positie)";
                var bmp = _bmp;
                if (bmp == null) continue;
                try
                {
                    Dispatcher.Invoke(() =>
                    {
                        if (!_run || bmp == null) return;
                        bmp.WritePixels(new Int32Rect(0, 0, cropW, cropH), cropPx, stride, 0);
                        if (_status.Text != txt) _status.Text = txt;
                    }, DispatcherPriority.Render);
                }
                catch (InvalidOperationException) { break; } // dispatcher sluit af
            }
        }
        catch { /* stilletjes stoppen */ }
        finally
        {
            try { _proc?.Kill(true); } catch { }
        }
    }

    /// <summary>Frame verkleinen naar de vaste detectieresolutie (dichtstbijzijnde pixel).</summary>
    private static void Downscale(byte[] src, int sw, int sh, byte[] dst, int dw, int dh)
    {
        for (int y = 0, o = 0; y < dh; y++)
        {
            int row = (y * sh / dh) * sw * 3;
            for (int x = 0; x < dw; x++)
            {
                int si = row + (x * sw / dw) * 3;
                dst[o++] = src[si];
                dst[o++] = src[si + 1];
                dst[o++] = src[si + 2];
            }
        }
    }

    private void SetStatus(string text)
    {
        if (text == _lastStatus) return;
        _lastStatus = text;
        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_status.Text != text) _status.Text = text;
            }), DispatcherPriority.Background);
        }
        catch { }
    }
}
