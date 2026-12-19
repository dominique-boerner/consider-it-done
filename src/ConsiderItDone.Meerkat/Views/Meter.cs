using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace ConsiderItDone.Meerkat.Views;

/// <summary>
/// A bar that shows how much of something is left: a rounded track, filled from the left as far as
/// <see cref="Value"/> says, with round ends. Its height is that of the bar; it takes the width it
/// is given.
/// </summary>
public sealed class Meter : Control
{
    /// <summary>How far it is filled, from 0 to 1.</summary>
    public static readonly StyledProperty<double> ValueProperty = AvaloniaProperty.Register<Meter, double>(nameof(Value));

    public static readonly StyledProperty<IBrush?> FillProperty = AvaloniaProperty.Register<Meter, IBrush?>(nameof(Fill));
    public static readonly StyledProperty<IBrush?> TrackProperty = AvaloniaProperty.Register<Meter, IBrush?>(nameof(Track));

    static Meter()
    {
        AffectsRender<Meter>(ValueProperty, FillProperty, TrackProperty);
        HeightProperty.OverrideDefaultValue<Meter>(6);
    }

    public double Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public IBrush? Fill
    {
        get => GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public IBrush? Track
    {
        get => GetValue(TrackProperty);
        set => SetValue(TrackProperty, value);
    }

    /// <summary>How wide the filled part is in a bar of a width and height. Anything filled at all is as wide as it is high, so it shows as a dot.</summary>
    public static double Filled(double value, double width, double height)
    {
        var part = double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;
        return part <= 0 ? 0 : Math.Min(width, Math.Max(height, part * width));
    }

    public override void Render(DrawingContext context)
    {
        var (width, height) = (Bounds.Width, Bounds.Height);
        if (width <= 0 || height <= 0) return;

        var radius = height / 2;
        if (Track is { } track) context.DrawRectangle(track, null, new RoundedRect(new Rect(0, 0, width, height), radius));

        var filled = Filled(Value, width, height);
        if (filled > 0 && Fill is { } fill) context.DrawRectangle(fill, null, new RoundedRect(new Rect(0, 0, filled, height), radius));
    }
}
