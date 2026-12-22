using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace GamingApp.Controls;

/// <summary>
/// Cirkelvormige voortgangsring voor hardwaremetingen.
/// Alleen de echte waarde wordt getekend; nul wordt geen ring.
/// </summary>
public partial class MetricRing : UserControl
{
    private const double Box = 94;
    private const double Thickness = 7;
    private const double Radius = (Box - Thickness) / 2.0;
    private static readonly Point Center = new(Box / 2.0, Box / 2.0);

    public static readonly DependencyProperty ValueProperty =
        DependencyProperty.Register(nameof(Value), typeof(double), typeof(MetricRing),
            new PropertyMetadata(0.0, OnChanged));

    public static readonly DependencyProperty AccentProperty =
        DependencyProperty.Register(nameof(Accent), typeof(Brush), typeof(MetricRing),
            new PropertyMetadata(Brushes.White, OnChanged));

    public static readonly DependencyProperty ShowValueProperty =
        DependencyProperty.Register(nameof(ShowValue), typeof(bool), typeof(MetricRing),
            new PropertyMetadata(false));

    public MetricRing()
    {
        InitializeComponent();
        Loaded += (_, _) => Draw();
    }

    /// <summary>Waarde 0..100.</summary>
    public double Value
    {
        get => (double)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public Brush Accent
    {
        get => (Brush)GetValue(AccentProperty);
        set => SetValue(AccentProperty, value);
    }

    /// <summary>Toont de waarde in het midden van de ring.</summary>
    public bool ShowValue
    {
        get => (bool)GetValue(ShowValueProperty);
        set => SetValue(ShowValueProperty, value);
    }

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        => (d as MetricRing)?.Draw();

    private void Draw()
    {
        double v = Math.Clamp(Value, 0, 100);
        Arc.Stroke = Accent;
        ValueText.Text = $"{v:0}%";
        ValueText.Visibility = ShowValue ? Visibility.Visible : Visibility.Collapsed;

        if (v <= 0.5)
        {
            Arc.Data = null;
            return;
        }

        double angle = v / 100.0 * 360.0;
        if (angle >= 359.9)
        {
            // Volledige cirkel: ArcSegment kan geen 360°, dus twee halve.
            var geo = new PathGeometry();
            var fig = new PathFigure { StartPoint = Top, IsClosed = false };
            fig.Segments.Add(new ArcSegment(Bottom, new Size(Radius, Radius), 0,
                false, SweepDirection.Clockwise, true));
            fig.Segments.Add(new ArcSegment(Top, new Size(Radius, Radius), 0,
                false, SweepDirection.Clockwise, true));
            geo.Figures.Add(fig);
            Arc.Data = geo;
            return;
        }

        double rad = angle * Math.PI / 180.0;
        var end = new Point(
            Center.X + Radius * Math.Sin(rad),
            Center.Y - Radius * Math.Cos(rad));

        var g = new PathGeometry();
        var f = new PathFigure { StartPoint = Top, IsClosed = false };
        f.Segments.Add(new ArcSegment(end, new Size(Radius, Radius), 0,
            angle > 180, SweepDirection.Clockwise, true));
        g.Figures.Add(f);
        Arc.Data = g;
    }

    private static Point Top => new(Center.X, Center.Y - Radius);
    private static Point Bottom => new(Center.X, Center.Y + Radius);
}
