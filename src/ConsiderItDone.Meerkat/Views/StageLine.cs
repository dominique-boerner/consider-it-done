using Avalonia;
using Avalonia.Controls;

namespace ConsiderItDone.Meerkat.Views;

/// <summary>
/// The stages of a run in a line, each joined to the next by a link: its visible children are a
/// stage, a link, a stage and so on. The stages keep the width they want and the links share what
/// is left, each at least <see cref="Gap"/> wide. Where the line is too narrow for that, the widest
/// stages give up width first, so their captions are cut short, and no stage runs into the next.
/// </summary>
public sealed class StageLine : Panel
{
    public static readonly StyledProperty<double> GapProperty =
        AvaloniaProperty.Register<StageLine, double>(nameof(Gap), 28);

    /// <summary>The least width of a link, its margins included.</summary>
    public double Gap
    {
        get => GetValue(GapProperty);
        set => SetValue(GapProperty, value);
    }

    static StageLine() => AffectsMeasure<StageLine>(GapProperty);

    private double[] _widths = [];

    protected override Size MeasureOverride(Size availableSize)
    {
        var (stages, links) = Parts();
        var natural = new double[stages.Count];
        var height = 0.0;
        for (var i = 0; i < stages.Count; i++)
        {
            stages[i].Measure(new Size(double.PositiveInfinity, availableSize.Height));
            natural[i] = stages[i].DesiredSize.Width;
        }

        var gaps = links.Count * Gap;
        _widths = double.IsInfinity(availableSize.Width) ? natural : Fit(natural, availableSize.Width - gaps);
        for (var i = 0; i < stages.Count; i++)
        {
            if (_widths[i] < natural[i]) stages[i].Measure(new Size(_widths[i], availableSize.Height));
            height = Math.Max(height, stages[i].DesiredSize.Height);
        }

        foreach (var link in links)
        {
            link.Measure(new Size(Gap, availableSize.Height));
            height = Math.Max(height, link.DesiredSize.Height);
        }

        return new Size(_widths.Sum() + gaps, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var (stages, links) = Parts();
        if (_widths.Length != stages.Count) return finalSize;
        var link = links.Count == 0 ? 0 : Math.Max(Gap, (finalSize.Width - _widths.Sum()) / links.Count);
        var x = 0.0;
        for (var i = 0; i < stages.Count; i++)
        {
            stages[i].Arrange(new Rect(x, 0, _widths[i], finalSize.Height));
            x += _widths[i];
            if (i >= links.Count) continue;
            links[i].Arrange(new Rect(x, 0, link, finalSize.Height));
            x += link;
        }

        return finalSize;
    }

    /// <summary>
    /// The widths the stages get in <paramref name="room"/>: what they want where it fits, otherwise
    /// the same cap for all, so that those narrower than the cap keep their width and only the wider
    /// ones are cut.
    /// </summary>
    internal static double[] Fit(IReadOnlyList<double> wanted, double room)
    {
        if (wanted.Sum() <= room) return [.. wanted];
        var left = Math.Max(0, room);
        var cap = 0.0;
        var sorted = wanted.Order().ToArray();
        for (var i = 0; i < sorted.Length; i++)
        {
            var rest = sorted.Length - i;
            if (sorted[i] * rest >= left)
            {
                cap = left / rest;
                break;
            }

            left -= sorted[i];
        }

        return [.. wanted.Select(width => Math.Min(width, cap))];
    }

    private (List<Control> Stages, List<Control> Links) Parts()
    {
        var visible = Children.Where(child => child.IsVisible).ToList();
        return ([.. visible.Where((_, i) => i % 2 == 0)], [.. visible.Where((_, i) => i % 2 == 1)]);
    }
}
