namespace ConsiderItDone.Meerkat.ViewModels;

/// <summary>
/// The icons of the page, as code points of the font the plugin brings (Views/Glyphs.Font), which
/// tools/IconFont/generate.py builds from Fluent UI System Icons. Each is one line of its ICONS;
/// any other code point shows nothing in that font. To add one, add a line there, run the script,
/// and add the constant here.
/// </summary>
public static class Icons
{
    public const string Check = "\uE000";
    public const string Cross = "\uE001";
    public const string Dash = "\uE002";

    /// <summary>Three dots: a stage that waits.</summary>
    public const string Wait = "\uE003";

    /// <summary>A beaker: mutation testing.</summary>
    public const string Flask = "\uE004";

    /// <summary>A speech bubble: the review.</summary>
    public const string Review = "\uE005";

    public const string PullRequest = "\uE006";

    /// <summary>A branch off a line: where a run works.</summary>
    public const string Branch = "\uE007";

    public const string Back = "\uE008";

    /// <summary>A filled arrow: sends what the field holds.</summary>
    public const string Send = "\uE009";

    /// <summary>A clock whose ring runs back: what ran before.</summary>
    public const string History = "\uE00A";

    public const string CheckCircle = "\uE00B";

    /// <summary>A magnifier: the analyst, who reads before anything is built, and the search of the list.</summary>
    public const string Search = "\uE00C";

    /// <summary>Angle brackets: the implementer.</summary>
    public const string Code = "\uE00D";

    /// <summary>A page with lines: the reporter.</summary>
    public const string Doc = "\uE00E";

    /// <summary>A question mark in a circle: a stage that waits for an answer.</summary>
    public const string Question = "\uE00F";

    /// <summary>An exclamation mark: a run that failed.</summary>
    public const string Alert = "\uE010";

    /// <summary>A square: stop. What the button that ends a run shows.</summary>
    public const string Stop = "\uE011";

    public const string Folder = "\uE012";
    public const string ChevronRight = "\uE013";
    public const string ChevronDown = "\uE014";

    /// <summary>Three quarters of a ring, centred, to be turned: busy.</summary>
    public const string Spinner = "\uE015";

    /// <summary>A filled circle as large as the font size.</summary>
    public const string Dot = "\uE016";

    /// <summary>An empty circle as large as the font size.</summary>
    public const string Ring = "\uE017";

    /// <summary>A ring with a dot in it: the chosen one of several.</summary>
    public const string RadioOn = "\uE018";

    /// <summary>A run that is done. Fluent has no double check mark, so it is the single one.</summary>
    public const string DoubleCheck = "\uE019";

    /// <summary>A triangle with an exclamation mark: a run that waits for its user.</summary>
    public const string Warning = "\uE01A";

    /// <summary>A paperclip: images that come with a task.</summary>
    public const string Attach = "\uE01B";
}
