using System.Text.RegularExpressions;

namespace ConsiderItDone.Core;

/// <summary>
/// Whether a run changes a user interface, as its analysis says before the implementer starts: such a
/// run asks the implementer for tests that act as a user does, and for lines of the new code broken by hand.
/// </summary>
public static partial class UserInterface
{
    /// <summary>
    /// True where a file of the analysis is one of a user interface (a .razor, an .axaml or an .html file
    /// and the like), or where it lists criteria of accessibility. Its notes and plan are not read: they
    /// name files in passing. False without an analysis.
    /// </summary>
    public static bool Touched(AnalysisResult? analysis) =>
        analysis is not null
        && (analysis.Files.Any(file => file is not null && InterfaceFile().IsMatch(file)) || Texts.Accessibility(analysis).Count > 0);

    [GeneratedRegex(@"[\w./\\-]+\.(?:razor|cshtml|axaml|xaml|html?|tsx|jsx|vue|svelte)\b", RegexOptions.IgnoreCase)]
    private static partial Regex InterfaceFile();
}
