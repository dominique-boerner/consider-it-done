using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace ConsiderItDone.Meerkat.Views;

/// <summary>
/// Faint dots in a grid behind the page. Around the pointer they light up, the more the closer
/// they are, so the page answers the hand without anything on it moving.
/// </summary>
public sealed class DotGrid : Control
{
    /// <summary>From the center of one dot to the next, across and down.</summary>
    public const double Spacing = 24;

    /// <summary>How far from the pointer a dot still lights up.</summary>
    public const double Reach = 120;

    private const double DotRadius = 1;
    private const double LitRadius = 1.5;

    public static readonly StyledProperty<IBrush?> DotBrushProperty = AvaloniaProperty.Register<DotGrid, IBrush?>(nameof(DotBrush));

    /// <summary>Taken as it stands for the dots, less <see cref="DotOpacity"/>.</summary>
    public static readonly StyledProperty<double> DotOpacityProperty = AvaloniaProperty.Register<DotGrid, double>(nameof(DotOpacity), 0.45);

    /// <summary>What a dot right under the pointer turns to. Only its color counts.</summary>
    public static readonly StyledProperty<IBrush?> LitBrushProperty = AvaloniaProperty.Register<DotGrid, IBrush?>(nameof(LitBrush));

    /// <summary>Where the pointer is, in the coordinates of the grid; none where it is off the page.</summary>
    public static readonly StyledProperty<Point?> PointerProperty = AvaloniaProperty.Register<DotGrid, Point?>(nameof(Pointer));

    private StreamGeometry? _dots;
    private Size _dotsSize;

    static DotGrid()
    {
        AffectsRender<DotGrid>(DotBrushProperty, DotOpacityProperty, LitBrushProperty, PointerProperty);

        // The grid lies behind the page and is no part of it: what is pressed is what lies on it.
        IsHitTestVisibleProperty.OverrideDefaultValue<DotGrid>(false);
    }

    public IBrush? DotBrush
    {
        get => GetValue(DotBrushProperty);
        set => SetValue(DotBrushProperty, value);
    }

    public double DotOpacity
    {
        get => GetValue(DotOpacityProperty);
        set => SetValue(DotOpacityProperty, value);
    }

    public IBrush? LitBrush
    {
        get => GetValue(LitBrushProperty);
        set => SetValue(LitBrushProperty, value);
    }

    public Point? Pointer
    {
        get => GetValue(PointerProperty);
        set => SetValue(PointerProperty, value);
    }

    /// <summary>
    /// How much a dot lights up: 1 right under the pointer, 0 from <see cref="Reach"/> on, and an S
    /// between, so the light has no edge.
    /// </summary>
    public static double Light(Point dot, Point pointer)
    {
        var distance = Point.Distance(dot, pointer);
        if (distance >= Reach) return 0;
        var near = 1 - (distance / Reach);
        return near * near * (3 - (2 * near));
    }

    /// <summary>The center of the dot in a column and a row, counted from 0 at the top left.</summary>
    public static Point Center(int column, int row) => new((column + 0.5) * Spacing, (row + 0.5) * Spacing);

    public override void Render(DrawingContext context)
    {
        var size = Bounds.Size;
        if (DotBrush is { } dotBrush)
        {
            // The pointer moves often and the page seldom changes its size, so all the dots are one shape, made anew only then.
            if (_dots is null || _dotsSize != size)
            {
                _dots = Dots(size);
                _dotsSize = size;
            }

            using (context.PushOpacity(DotOpacity))
            {
                context.DrawGeometry(dotBrush, null, _dots);
            }
        }

        if (Pointer is not { } pointer || LitBrush is not ISolidColorBrush lit) return;

        // Only the dots within reach can light up; each is drawn once more, over itself.
        var columns = Count(size.Width);
        var rows = Count(size.Height);
        var firstColumn = Math.Max(0, (int)Math.Floor((pointer.X - Reach) / Spacing));
        var lastColumn = Math.Min(columns - 1, (int)Math.Ceiling((pointer.X + Reach) / Spacing));
        var firstRow = Math.Max(0, (int)Math.Floor((pointer.Y - Reach) / Spacing));
        var lastRow = Math.Min(rows - 1, (int)Math.Ceiling((pointer.Y + Reach) / Spacing));
        for (var row = firstRow; row <= lastRow; row++)
        {
            for (var column = firstColumn; column <= lastColumn; column++)
            {
                var center = Center(column, row);
                var light = Light(center, pointer);
                if (light <= 0) continue;

                var radius = DotRadius + ((LitRadius - DotRadius) * light);
                context.DrawEllipse(new ImmutableSolidColorBrush(lit.Color, lit.Opacity * light), null, center, radius, radius);
            }
        }
    }

    private static int Count(double length) => (int)Math.Ceiling(length / Spacing);

    private static StreamGeometry Dots(Size size)
    {
        var geometry = new StreamGeometry();
        using var context = geometry.Open();
        for (var row = 0; row < Count(size.Height); row++)
        {
            for (var column = 0; column < Count(size.Width); column++)
            {
                var center = Center(column, row);
                context.BeginFigure(new Point(center.X + DotRadius, center.Y), isFilled: true);
                context.ArcTo(new Point(center.X - DotRadius, center.Y), new Size(DotRadius, DotRadius), 0, isLargeArc: false, SweepDirection.Clockwise);
                context.ArcTo(new Point(center.X + DotRadius, center.Y), new Size(DotRadius, DotRadius), 0, isLargeArc: false, SweepDirection.Clockwise);
                context.EndFigure(isClosed: true);
            }
        }

        return geometry;
    }
}
