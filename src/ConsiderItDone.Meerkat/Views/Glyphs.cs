using Avalonia.Data.Converters;
using Avalonia.Media;
using ConsiderItDone.Meerkat.ViewModels;

namespace ConsiderItDone.Meerkat.Views;

/// <summary>
/// The marks in the circles of the stages and the glyphs around them, drawn on a square of 16 to be
/// stroked: the icon font of Meerkat holds only the glyphs Meerkat uses itself.
/// </summary>
public static class Glyphs
{
    public static Geometry Check { get; } = StreamGeometry.Parse("M3.5,8.5 L6.5,11.5 L12.5,5");
    public static Geometry Cross { get; } = StreamGeometry.Parse("M4.5,4.5 L11.5,11.5 M11.5,4.5 L4.5,11.5");
    public static Geometry Dash { get; } = StreamGeometry.Parse("M4.5,8 L11.5,8");
    public static Geometry Wait { get; } = StreamGeometry.Parse("M3.4,8 A0.6,0.6 0 1 1 4.6,8 A0.6,0.6 0 1 1 3.4,8 M7.4,8 A0.6,0.6 0 1 1 8.6,8 A0.6,0.6 0 1 1 7.4,8 M11.4,8 A0.6,0.6 0 1 1 12.6,8 A0.6,0.6 0 1 1 11.4,8");
    public static Geometry Flask { get; } = StreamGeometry.Parse("M6.2,2.5 L9.8,2.5 M6.8,2.5 L6.8,6.3 L3.4,12.6 Q3,13.5 4,13.5 L12,13.5 Q13,13.5 12.6,12.6 L9.2,6.3 L9.2,2.5 M5,10 L11,10");
    public static Geometry Bubble { get; } = StreamGeometry.Parse("M3,3.5 L13,3.5 Q13.5,3.5 13.5,4 L13.5,10 Q13.5,10.5 13,10.5 L8,10.5 L5,13 L5,10.5 L3,10.5 Q2.5,10.5 2.5,10 L2.5,4 Q2.5,3.5 3,3.5 Z");
    public static Geometry PullRequest { get; } = StreamGeometry.Parse(
        "M4.5,2 A1.5,1.5 0 1 1 4.5,5 A1.5,1.5 0 1 1 4.5,2 M4.5,5 L4.5,11 M4.5,11 A1.5,1.5 0 1 1 4.5,14 A1.5,1.5 0 1 1 4.5,11 "
        + "M11.5,11 A1.5,1.5 0 1 1 11.5,14 A1.5,1.5 0 1 1 11.5,11 M11.5,11 L11.5,6.5 Q11.5,4.5 9.5,4.5 L7.5,4.5 M9,3 L7.5,4.5 L9,6");

    /// <summary>A branch off a line: where a run works.</summary>
    public static Geometry Branch { get; } = StreamGeometry.Parse(
        "M5,2.5 L5,13.5 M11,2.6 A1.7,1.7 0 1 1 11,6 A1.7,1.7 0 1 1 11,2.6 M11,6 C11,9.5 5,9 5,12");

    public static Geometry Back { get; } = StreamGeometry.Parse("M13,8 L3,8 M7.5,3.5 L3,8 L7.5,12.5");
    public static Geometry Chevron { get; } = StreamGeometry.Parse("M6,3.5 L10.5,8 L6,12.5");

    /// <summary>A sheet with lines: what to check.</summary>
    public static Geometry List { get; } = StreamGeometry.Parse("M3.5,2.5 L12.5,2.5 L12.5,13.5 L3.5,13.5 Z M6,6 L10,6 M6,8.5 L10,8.5 M6,11 L8.5,11");

    public static Geometry CheckCircle { get; } = StreamGeometry.Parse("M8,1.8 A6.2,6.2 0 1 1 8,14.2 A6.2,6.2 0 1 1 8,1.8 M5.3,8.2 L7.2,10.1 L10.8,6.3");

    /// <summary>A magnifier: the analyst, who reads before anything is built.</summary>
    public static Geometry Search { get; } = StreamGeometry.Parse("M7,2.5 A4.5,4.5 0 1 1 7,11.5 A4.5,4.5 0 1 1 7,2.5 M10.3,10.3 L13.5,13.5");

    /// <summary>Angle brackets: the implementer.</summary>
    public static Geometry Code { get; } = StreamGeometry.Parse("M5.5,4.5 L2,8 L5.5,11.5 M10.5,4.5 L14,8 L10.5,11.5");

    /// <summary>A page with a folded corner: the reporter.</summary>
    public static Geometry Doc { get; } = StreamGeometry.Parse("M4,2.5 L9.5,2.5 L12.5,5.5 L12.5,13.5 L4,13.5 Z M9.5,2.5 L9.5,5.5 L12.5,5.5 M6.5,8.5 L10,8.5 M6.5,11 L10,11");

    public static Geometry Dot { get; } = StreamGeometry.Parse("M8,6 A2,2 0 1 1 8,10 A2,2 0 1 1 8,6");

    /// <summary>A question mark in a circle: a stage that waits for an answer.</summary>
    public static Geometry Question { get; } = StreamGeometry.Parse("M8,1.8 A6.2,6.2 0 1 1 8,14.2 A6.2,6.2 0 1 1 8,1.8 M6.2,6.4 Q6.2,4.6 8,4.6 Q9.8,4.6 9.8,6.2 Q9.8,7.4 8,8 L8,9.2 M8,11.2 L8,11.4");

    /// <summary>A square: stop. What the button that ends a run shows.</summary>
    public static Geometry Stop { get; } = StreamGeometry.Parse("M4.5,4.5 L11.5,4.5 L11.5,11.5 L4.5,11.5 Z");

    /// <summary>An exclamation mark: a run that failed.</summary>
    public static Geometry Alert { get; } = StreamGeometry.Parse("M8,3.5 L8,9.5 M8,12.4 L8,12.6");

    /// <summary>Two checks, one behind the other: a run that is done, as a message that arrived and was read.</summary>
    public static Geometry DoubleCheck { get; } = StreamGeometry.Parse("M1.5,8.5 L4.5,11.5 L10.5,5 M7.5,11 L8,11.5 L14,5");

    /// <summary>A paperclip: images that come with a task.</summary>
    public static Geometry Attach { get; } = StreamGeometry.Parse("M11,5 L11,11.5 A3,3 0 0 1 5,11.5 L5,4 A2,2 0 0 1 9,4 L9,11 A1,1 0 0 1 7,11 L7,6");

    /// <summary>The mark of a stage, for the circle that stands for it.</summary>
    public static IValueConverter OfMark { get; } = new FuncValueConverter<StageMark, Geometry?>(mark => mark switch
    {
        StageMark.Check => Check,
        StageMark.Cross => Cross,
        StageMark.Dash => Dash,
        StageMark.Wait => Wait,
        StageMark.Flask => Flask,
        StageMark.Bubble => Bubble,
        StageMark.Pull => PullRequest,
        StageMark.Search => Search,
        StageMark.Code => Code,
        StageMark.Doc => Doc,
        StageMark.Dot => Dot,
        StageMark.Question => Question,
        StageMark.Alert => Alert,
        StageMark.Stop => Stop,
        _ => null,
    });
}
