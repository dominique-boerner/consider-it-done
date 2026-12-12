using Avalonia;
using Avalonia.Controls;
using ConsiderItDone.Meerkat.ViewModels;

namespace ConsiderItDone.Meerkat.Views;

/// <summary>
/// Lays the stages of a run out in a line, each as wide as its share of the time. A stage that
/// took a moment only keeps a width one can see.
/// </summary>
public sealed class TimelinePanel : Panel
{
    private const double Gap = 3;
    private const double Least = 22;

    /// <summary>Bound to a value that changes with the shares, so that the line is laid out again.</summary>
    public static readonly StyledProperty<double> StampProperty = AvaloniaProperty.Register<TimelinePanel, double>(nameof(Stamp));

    static TimelinePanel() => AffectsArrange<TimelinePanel>(StampProperty);

    public double Stamp
    {
        get => GetValue(StampProperty);
        set => SetValue(StampProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        var height = 0d;
        foreach (var child in Children)
        {
            child.Measure(availableSize);
            height = Math.Max(height, child.DesiredSize.Height);
        }

        return new Size(double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var count = Children.Count;
        if (count == 0) return finalSize;

        var weights = Children.Select(child => child.DataContext is StageRow stage ? Math.Max(stage.Weight, 0) : 0).ToList();
        var sum = weights.Sum();
        var free = Math.Max(0, finalSize.Width - Gap * (count - 1) - Least * count);
        var x = 0d;
        for (var i = 0; i < count; i++)
        {
            var width = Least + (sum > 0 ? free * weights[i] / sum : free / count);
            Children[i].Arrange(new Rect(x, 0, width, finalSize.Height));
            x += width + Gap;
        }

        return finalSize;
    }
}
