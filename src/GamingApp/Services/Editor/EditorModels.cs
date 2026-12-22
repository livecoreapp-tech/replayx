using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace GamingApp.Services.Editor;

public class EditMedia
{
    public string Path { get; set; } = "";
    public string Name { get; set; } = "";
    public double Duration { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool HasVideo { get; set; } = true;
    public bool HasAudio { get; set; } = true;
    public string Kind { get; set; } = "video"; // video | image | audio
    public string ThumbPath { get; set; } = "";
    public DateTime AddedUtc { get; set; } = DateTime.UtcNow;

    public bool IsImage => Kind == "image";
    public bool IsAudio => Kind == "audio";

    public string DurationText
    {
        get
        {
            if (IsImage) return "";
            int total = (int)Math.Round(Duration);
            return $"{total / 60:00}:{total % 60:00}";
        }
    }

    public string Info
    {
        get
        {
            if (IsImage) return $"{Width}x{Height} · afbeelding";
            if (IsAudio) return $"{DurationText} · audio";
            return $"{DurationText} · {Width}x{Height} · {(HasAudio ? "audio" : "geen audio")}";
        }
    }
}

public class EditSegment
{
    public string MediaPath { get; set; } = "";
    public double In { get; set; }
    public double Out { get; set; } = 10;
    public double Speed { get; set; } = 1;
    public double Volume { get; set; } = 1;
    public double Brightness { get; set; }
    public double Contrast { get; set; } = 1;
    public double Saturation { get; set; } = 1;
    public double Temperature { get; set; }
    public double Tint { get; set; }
    public double Highlights { get; set; }
    public double Shadows { get; set; }
    public double Blur { get; set; }
    public double FadeIn { get; set; }
    public double FadeOut { get; set; }
    public int Rotation { get; set; }
    public double Zoom { get; set; } = 1;
    public bool FlipH { get; set; }
    public bool FlipV { get; set; }
    public bool Grayscale { get; set; }
    public bool Vignette { get; set; }
    public string Effect { get; set; } = "";
    public string Text { get; set; } = "";
    public double TextStart { get; set; }
    public double TextDur { get; set; } = 3;
    public int TextSize { get; set; } = 44;
    public string TextColor { get; set; } = "white";
    public string TextPos { get; set; } = "onder";

    public double OutTime => Math.Max(In, Out);
    public double ClipDuration => Math.Max(0.05, Out - In);
    public double OutputDuration => ClipDuration / Math.Max(0.25, Speed);

    public EditSegment Clone() => (EditSegment)MemberwiseClone();
}

public class TextElement
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Text { get; set; } = "Titel";
    public double X { get; set; } = 0.5;
    public double Y { get; set; } = 0.5;
    public int FontSize { get; set; } = 72;
    public string Color { get; set; } = "white";
    public bool Bold { get; set; } = true;
    public bool Outline { get; set; } = true;
    public bool Box { get; set; }
    public double Start { get; set; }
    public double Duration { get; set; } = 4;

    public double End => Start + Math.Max(0.2, Duration);
    public TextElement Clone() => (TextElement)MemberwiseClone();
}

public class ImageOverlay
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Path { get; set; } = "";
    public double X { get; set; } = 0.5;
    public double Y { get; set; } = 0.5;
    public double WidthFrac { get; set; } = 0.3;
    public double Start { get; set; }
    public double Duration { get; set; } = 5;
    public double Opacity { get; set; } = 1;

    public double End => Start + Math.Max(0.2, Duration);
    public ImageOverlay Clone() => (ImageOverlay)MemberwiseClone();
}

public class AudioOverlay
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public string Path { get; set; } = "";
    public double Start { get; set; }
    public double Duration { get; set; }
    public double Volume { get; set; } = 0.8;

    public double End => Start + Math.Max(0.2, Duration);
    public AudioOverlay Clone() => (AudioOverlay)MemberwiseClone();
}

public enum EditorJoin
{
    Concat,
    Fade,
    Slide
}

public class EditorProject
{
    public List<EditMedia> Media { get; set; } = new();
    public List<EditSegment> Segments { get; set; } = new();
    public List<TextElement> Texts { get; set; } = new();
    public List<ImageOverlay> Overlays { get; set; } = new();
    public List<AudioOverlay> Audios { get; set; } = new();
    public EditorJoin Join { get; set; } = EditorJoin.Concat;

    public double TotalDuration => Segments.Sum(s => s.OutputDuration);

    public List<double> SegmentStarts()
    {
        var starts = new List<double>();
        double t = 0;
        foreach (var s in Segments)
        {
            starts.Add(t);
            t += s.OutputDuration;
        }
        return starts;
    }

    /// <summary>Vindt het segment op een tijdlijstijd en de tijd in de bronaudio/-video.</summary>
    public (EditSegment Seg, int Index, double Elapsed) SegmentAt(double timelineT)
    {
        double t = 0;
        for (int i = 0; i < Segments.Count; i++)
        {
            var s = Segments[i];
            double d = s.OutputDuration;
            if (timelineT < t + d || i == Segments.Count - 1)
                return (s, i, Math.Clamp(timelineT - t, 0, d));
            t += d;
        }
        return (null, -1, 0);
    }

    public double SourceTimeAt(EditSegment seg, double elapsedInOutput)
        => seg.In + elapsedInOutput * Math.Clamp(seg.Speed, 0.25, 4);
}

public class ExportRequest
{
    public EditorProject Project { get; set; } = new();
    public string OutputPath { get; set; } = "";
    public string Format { get; set; } = "mp4";
    public int Width { get; set; } = 1920;
    public int Height { get; set; } = 1080;
    public int Fps { get; set; } = 60;
    public string Quality { get; set; } = "midden";
    public string VideoCodec { get; set; } = "auto";
    public string AudioCodec { get; set; } = "auto";
}

public class ExportResult
{
    public bool Ok { get; set; }
    public string Error { get; set; } = "";
    public string OutputPath { get; set; } = "";
    public double Percent { get; set; }
}

/// <summary>Vooraf ingestelde tekststijlen (klik in het tekstpaneel om toe te voegen).</summary>
public static class TextPresets
{
    public static readonly (string Name, string Text, int Size, string Color, bool Bold, bool Outline, bool Box, double Y)[] All =
    {
        ("Titel", "JOUW TITEL", 96, "white", true, true, false, 0.25),
        ("Subtitel", "ondertitel hier", 54, "white", false, true, false, 0.8),
        ("Highlight", "CHECK DIT!", 84, "yellow", true, true, false, 0.5),
        ("Kicker", "LEVEL UP", 64, "#00E5A0", true, false, false, 0.15),
        ("Bijschrift", "live commentaar", 44, "white", false, false, true, 0.88),
        ("Vintage", "RETRO VIBES", 76, "#FFB020", true, true, false, 0.7),
        ("Waarschuwing", "LET OP!", 88, "red", true, true, false, 0.45),
        ("Logo-tekst", "WOLFCORE", 68, "white", true, false, false, 0.1)
    };

    public static readonly string[] Stickers =
    {
        "🔥", "💀", "😂", "😮", "🏆", "🎮", "🐺", "⚡",
        "❤️", "👍", "👏", "💥", "🎯", "😱", "🤑", "🚀"
    };
}

public static class ColorPresets
{
    public static readonly (string Name, double Brightness, double Contrast, double Saturation, double Temperature, double Tint, double Highlights, double Shadows)[] All =
    {
        ("Normaal", 0, 1, 1, 0, 0, 0, 0),
        ("Warm", 0.02, 1.08, 1.1, 35, 5, 5, 8),
        ("Koud", 0, 1.05, 1.05, -35, -4, 6, 4),
        ("Filmisch", -0.02, 1.15, 0.92, 8, -6, -12, 14),
        ("Contrast+", 0, 1.3, 1.1, 0, 0, 4, -6),
        ("Vintage", 0.05, 0.95, 0.75, 25, 8, -10, 16),
        ("Neon", -0.03, 1.25, 1.6, -10, 12, 8, -4),
        ("Zwart-wit", 0, 1.15, 0, 0, 0, 0, 0)
    };
}

public static class Effects
{
    public static readonly (string Key, string Name)[] All =
    {
        ("", "Geen"),
        ("filmisch", "Filmisch"),
        ("vhs", "VHS"),
        ("glitch", "Glitch"),
        ("warm", "Warm"),
        ("koud", "Koud"),
        ("neon", "Neon"),
        ("nostalgie", "Nostalgie")
    };
}
