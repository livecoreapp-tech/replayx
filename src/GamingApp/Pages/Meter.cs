using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace GamingApp.Pages;

public static class Meter
{
    private static readonly LinearGradientBrush FillBrush;

    static Meter()
    {
        var b = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        b.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString("#00E5A0"), 0.0));
        b.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString("#00E5A0"), 0.55));
        b.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString("#FFB020"), 0.78));
        b.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString("#FF4D6D"), 0.95));
        b.Freeze();
        FillBrush = b;
    }

    public static Border Create(double height = 9)
    {        var host = new Border
        {
            Style = (Style)Application.Current.FindResource("MeterBar"),
            Height = height,
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Center
        };
        var fill = new Rectangle
        {
            Fill = FillBrush,
            Width = 1000,
            Height = height,
            HorizontalAlignment = HorizontalAlignment.Left,
            RenderTransformOrigin = new Point(0, 0.5),
            RenderTransform = new ScaleTransform(0, 1)
        };
        host.Child = fill;
        return host;
    }

    public static void Set(Border host, float linear)
    {
        if (host?.Child is not Rectangle r) return;
        double frac;
        if (linear <= 0.00001f) frac = 0;
        else
        {
            double db = 20.0 * Math.Log10(linear);
            frac = (db + 60.0) / 60.0;
            if (frac < 0) frac = 0;
            if (frac > 1) frac = 1;
        }
        r.RenderTransform = new ScaleTransform(frac, 1);
    }

    public static void SetColor(Border host, Color color)
    {
        if (host?.Child is not Rectangle r) return;
        r.Fill = new SolidColorBrush(color);
    }

    public static Border CreateVertical(double height = 150)
    {
        var host = new Border
        {
            Style = (Style)Application.Current.FindResource("MeterBar"),
            Width = 14,
            Height = height,
            ClipToBounds = true,
            VerticalAlignment = VerticalAlignment.Top
        };
        var fill = new Rectangle
        {
            Fill = FillBrush,
            Width = 14,
            Height = height,
            VerticalAlignment = VerticalAlignment.Bottom,
            RenderTransformOrigin = new Point(0.5, 1),
            RenderTransform = new ScaleTransform(1, 0)
        };
        host.Child = fill;
        return host;
    }

    public static void SetVertical(Border host, float linear)
    {
        if (host?.Child is not Rectangle r) return;
        double frac;
        if (linear <= 0.00001f) frac = 0;
        else
        {
            double db = 20.0 * Math.Log10(linear);
            frac = (db + 60.0) / 60.0;
            if (frac < 0) frac = 0;
            if (frac > 1) frac = 1;
        }
        r.RenderTransform = new ScaleTransform(1, frac);
    }
}
