using Avalonia;
using Avalonia.Automation.Peers;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;

namespace ConsiderItDone.Meerkat.Tests;

/// <summary>
/// What WCAG 2.1 AA asks of a page that a program can check: that every control one can use has a
/// name for screen readers (4.1.2), and that text keeps its contrast against what lies behind it
/// (1.4.3). Contrast is computed from the colours as they are rendered, not judged from a picture.
/// </summary>
internal static class Accessibility
{
    /// <summary>Every visible control one can use whose name, as a screen reader hears it, is empty or only an icon.</summary>
    public static IEnumerable<string> Unnamed(Visual root) =>
        root.GetVisualDescendants()
            .OfType<Control>()
            .Where(control => control is Button or ToggleButton or TextBox or ComboBox or CheckBox)
            .Where(control => control.IsEffectivelyVisible && control.IsEffectivelyEnabled && control.Bounds.Width > 0)
            // The parts of a scroll bar are not reached by Tab, and a screen reader scrolls by itself.
            .Where(control => control.FindAncestorOfType<ScrollBar>() is null)
            .Where(control => Words(ControlAutomationPeer.CreatePeerForElement(control).GetName()).Length == 0)
            .Select(Describe);

    /// <summary>Every visible text whose contrast against what lies behind it is below what WCAG asks, with the ratio.</summary>
    public static IEnumerable<string> Faint(Visual root, ThemeVariant look)
    {
        foreach (var text in root.GetVisualDescendants().OfType<TextBlock>())
        {
            if (!text.IsEffectivelyVisible || !text.IsEffectivelyEnabled || text.Bounds.Width <= 0 || string.IsNullOrWhiteSpace(text.Text)) continue;
            if (text.Foreground is not ISolidColorBrush foreground) continue;
            var behind = Behind(text, look);
            var shown = Over(Faded(foreground.Color, foreground.Opacity * Opacity(text)), behind);
            var ratio = Contrast(shown, behind);
            var icon = Words(text.Text).Length == 0;
            var large = text.FontSize >= 24 || (text.FontSize >= 18.66 && text.FontWeight >= FontWeight.Bold);
            var least = icon || large ? 3.0 : 4.5;
            if (ratio < least - 0.005)
                yield return $"{(icon ? "icon" : $"'{Shorten(text.Text)}'")} {foreground.Color} on {behind}: {ratio:0.00}:1, needs {least}:1 ({Describe(text)})";
        }
    }

    /// <summary>The text without the marks of the icon font, which a screen reader cannot say.</summary>
    private static string Words(string? text) =>
        new string((text ?? "").Where(c => c is < '\uE000' or > '\uF8FF').ToArray()).Trim();

    /// <summary>The colour behind a control: the backgrounds of it and its ancestors, laid over one another.</summary>
    private static Color Behind(Visual visual, ThemeVariant look)
    {
        var layers = new List<Color>();
        for (var at = visual; at is not null; at = at.GetVisualParent())
        {
            var brush = at switch
            {
                Border border => border.Background,
                Panel panel => panel.Background,
                ContentPresenter presenter => presenter.Background,
                TemplatedControl templated => templated.Background,
                TextBlock block => block.Background,
                _ => null,
            };
            if (brush is not ISolidColorBrush solid) continue;
            var color = Faded(solid.Color, solid.Opacity * Opacity(at));
            if (color.A == 0) continue;
            layers.Add(color);
            if (color.A == 255) break;
        }

        var under = look == ThemeVariant.Light ? Colors.White : Color.FromRgb(0x11, 0x13, 0x17);
        for (var i = layers.Count - 1; i >= 0; i--) under = Over(layers[i], under);
        return under;
    }

    private static double Opacity(Visual visual)
    {
        var opacity = 1.0;
        for (var at = visual; at is not null; at = at.GetVisualParent()) opacity *= at.Opacity;
        return opacity;
    }

    private static Color Faded(Color color, double opacity) => Color.FromArgb((byte)Math.Round(color.A * opacity), color.R, color.G, color.B);

    private static Color Over(Color top, Color under)
    {
        var a = top.A / 255.0;
        byte Mix(byte t, byte u) => (byte)Math.Round(a * t + (1 - a) * u);
        return Color.FromRgb(Mix(top.R, under.R), Mix(top.G, under.G), Mix(top.B, under.B));
    }

    /// <summary>The contrast of two colours as WCAG 2.1 defines it, from 1 to 21.</summary>
    public static double Contrast(Color a, Color b)
    {
        static double Channel(byte value)
        {
            var c = value / 255.0;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        static double Luminance(Color c) => 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
        var (x, y) = (Luminance(a), Luminance(b));
        return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
    }

    private static string Shorten(string text)
    {
        var line = text.ReplaceLineEndings(" ");
        return line.Length > 40 ? line[..40] + "…" : line;
    }

    private static string Describe(Visual visual)
    {
        var path = visual.GetSelfAndVisualAncestors().OfType<Control>().Where(c => c.Name is { Length: > 0 }).Select(c => c.Name).Take(3);
        var classes = visual is StyledElement styled ? string.Join(".", styled.Classes) : "";
        return $"{visual.GetType().Name}{(classes.Length > 0 ? "." + classes : "")} in {string.Join(" < ", path)}";
    }
}
