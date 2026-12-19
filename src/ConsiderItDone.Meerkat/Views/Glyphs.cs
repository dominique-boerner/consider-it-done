using Avalonia.Data.Converters;
using Avalonia.Media;
using ConsiderItDone.Meerkat.ViewModels;

namespace ConsiderItDone.Meerkat.Views;

/// <summary>
/// The icons of the page come from a font the plugin brings, as Meerkat's own icon font holds only
/// the glyphs Meerkat uses itself. <see cref="Icons"/> names its code points.
/// </summary>
public static class Glyphs
{
    /// <summary>The icon font of the plugin, built by tools/IconFont/generate.py and embedded in the plugin.</summary>
    public static FontFamily Font { get; } = new("avares://ConsiderItDone.Meerkat/Assets/Fonts#Consider It Done Icons");

    /// <summary>The mark of a stage, for the circle that stands for it.</summary>
    public static IValueConverter OfMark { get; } = new FuncValueConverter<StageMark, string?>(mark => mark switch
    {
        StageMark.Check => Icons.Check,
        StageMark.Cross => Icons.Cross,
        StageMark.Dash => Icons.Dash,
        StageMark.Wait => Icons.Wait,
        StageMark.Flask => Icons.Flask,
        StageMark.Bubble => Icons.Review,
        StageMark.Pull => Icons.PullRequest,
        StageMark.Search => Icons.Search,
        StageMark.Code => Icons.Code,
        StageMark.Doc => Icons.Doc,
        StageMark.Dot => Icons.Dot,
        StageMark.Question => Icons.Question,
        StageMark.Alert => Icons.Alert,
        StageMark.Stop => Icons.Stop,
        _ => null,
    });
}
