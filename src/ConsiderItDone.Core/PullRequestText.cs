using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace ConsiderItDone.Core;

/// <summary>
/// The text of a pull request above the folded journal. Visible are only what changed, what a person
/// still has to try and what is wrong; below them, folded, what cid counts itself, each fold with its
/// result in numbers on its summary line, so that a bad result shows without unfolding anything.
/// Headings and summary lines are cid's own words, in English; what stands under them is the reporter's.
/// </summary>
public static partial class PullRequestText
{
    public const string ChangesHeading = "## Changes";
    public const string RetestHeading = "## Retest required";
    public const string KnownIssuesHeading = "## Known issues";

    /// <summary>How many changes are shown at most; the reporter is asked for no more.</summary>
    public const int MostChanges = 6;

    /// <summary>What Retest required says where the reporter left no step and said nothing instead.</summary>
    public const string NothingToRetest = "Nothing is left for a person to try.";

    /// <summary>What Known issues says of a criterion, a threat or a hot path the journal names no test for.</summary>
    public const string NoTestNamed = "the implementer named no test, and gave no reason";

    /// <param name="analysis">The analysis the run works by; null where there is none, as in an older run.</param>
    /// <param name="mutants">The faults mutation testing tried, as <c>mutation.json</c> keeps them.</param>
    /// <param name="pictures">The pictures to show; empty where the repository keeps them out of the pull request.</param>
    /// <returns>The text without the journal, which the caller puts below it; it ends without a line break.</returns>
    public static string Build(
        ReportResult report,
        AnalysisResult? analysis,
        IReadOnlyList<JournalEntry> journal,
        IReadOnlyList<Mutant> mutants,
        IReadOnlyList<KeptPicture> pictures)
    {
        var latest = Texts.LatestTestNotes(journal);
        var criteria = analysis is null ? [] : Criteria(analysis).Select(named => Proof(named, latest)).ToList();
        var hot = analysis is null ? [] : HotPaths(analysis).Select(named => Proof(named, latest)).ToList();
        var parts = new List<string>
        {
            Report(report, criteria.Concat(hot).Where(proof => !proof.Tested).ToList()),
            Acceptance(criteria),
            Performance(hot, journal),
            Checked(report, journal, mutants),
            Pictures.Section(pictures),
        };
        return string.Join("\n\n", parts.Where(part => part.Length > 0));
    }

    /// <summary>How many steps Retest required has: those that are not empty.</summary>
    public static int Steps(ReportResult report) => Items(report.Retest).Count;

    /// <summary>
    /// The text as GitHub shows it with every fold closed: each of cid's folds, one that begins a line,
    /// stands as its summary line. A fold quoted inside a line is the reporter's, and stays.
    /// </summary>
    public static string Visible(string text) =>
        Folded().Replace(text.ReplaceLineEndings("\n"), match => WebUtility.HtmlDecode(match.Groups[1].Value));

    [GeneratedRegex(@"^<details><summary>(.*?)</summary>.*?^</details>[ \t]*$", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex Folded();

    /// <summary>
    /// A fold of cid's: closed, it shows its summary line, which is taken as text and not as markup.
    /// The blank line after it is what makes GitHub render the Markdown inside.
    /// </summary>
    public static string Fold(string summary, string body)
    {
        // Only what could end the summary or open a tag is escaped: the rest stays readable where the text is shown raw.
        var line = $"<details><summary>{summary.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;")}</summary>";
        return body.Trim().Length == 0 ? $"{line}\n\n</details>" : $"{line}\n\n{body.Trim()}\n\n</details>";
    }

    // ---- What a host takes ----------------------------------------------------------------------

    /// <summary>How short an entry of the journal is cut at the shortest, before entries are left out instead.</summary>
    private const int ShortestEntry = 160;

    /// <summary>
    /// The text as a host takes it that takes at most <paramref name="most"/> characters. Where it is
    /// longer, the entries of the folded journal are cut, the longest first, and where that is not
    /// enough the first of them are left out, which the fold says; what stands above the journal stays
    /// as it is. It is counted in bytes of UTF-8, which are never fewer than the characters a host counts.
    /// </summary>
    public static string Fit(string text, int most)
    {
        if (Size(text) <= most) return text;
        text = text.ReplaceLineEndings("\n");
        if (Size(text) <= most) return text;
        var start = text.IndexOf(Texts.RunDetailsStart, StringComparison.Ordinal);
        if (start < 0) return Cut(text, most);

        var above = text[..start];
        var lines = text[start..].Split('\n');
        var entries = lines.Where(Entry).ToList();
        if (entries.Count == 0) return Cut(text, most);
        bool Fits(int length, int left) => Size(above) + Size(Journal(lines, length, left)) <= most;

        // The longest length each entry may keep that fits; below the shortest, entries are left out instead.
        var (low, high) = (Math.Min(ShortestEntry, entries.Max(line => line.Length)), entries.Max(line => line.Length));
        if (Fits(low, 0))
        {
            while (low < high)
            {
                var length = (low + high + 1) / 2;
                if (Fits(length, 0)) low = length;
                else high = length - 1;
            }

            return above + Journal(lines, low, 0);
        }

        if (!Fits(low, entries.Count)) return Cut(text, most);
        var (fewest, all) = (1, entries.Count);
        while (fewest < all)
        {
            var left = (fewest + all) / 2;
            if (Fits(low, left)) all = left;
            else fewest = left + 1;
        }

        return above + Journal(lines, low, fewest);
    }

    private static int Size(string text) => Encoding.UTF8.GetByteCount(text);

    /// <summary>A line of the folded journal that holds an entry, as <see cref="Texts.RunDetails"/> writes it.</summary>
    private static bool Entry(string line) => line.StartsWith("- *", StringComparison.Ordinal);

    /// <summary>The folded journal with each entry cut to <paramref name="length"/> characters and the first <paramref name="left"/> left out.</summary>
    private static string Journal(string[] lines, int length, int left)
    {
        var said = $"*Shortened to what a pull request takes: each entry to at most {length} characters"
                   + (left > 0 ? $", and the first {left} {(left == 1 ? "entry" : "entries")} left out" : "")
                   + ". The whole journal stays with the run.*";
        var text = new StringBuilder(lines[0]).Append("\n\n").Append(said);
        var skipped = 0;
        foreach (var line in lines.Skip(1))
        {
            if (Entry(line) && skipped < left)
            {
                skipped++;
                continue;
            }

            text.Append('\n').Append(Entry(line) && line.Length > length ? Shortened(line, length) : line);
        }

        return text.ToString();
    }

    private static string Shortened(string line, int length)
    {
        var end = char.IsHighSurrogate(line[length - 1]) ? length - 1 : length;
        return line[..end] + "…";
    }

    /// <summary>A text without a journal to shorten, or too long above it: the lines that fit, and that it was cut.</summary>
    private static string Cut(string text, int most)
    {
        const string said = "\n\n*Cut to what a pull request takes. The whole text stays with the run.*";
        var kept = new StringBuilder();
        var size = Size(said);
        foreach (var line in text.Split('\n'))
        {
            size += Size(line) + 1;
            if (size > most) break;
            kept.Append(line).Append('\n');
        }

        return kept.ToString().TrimEnd() + said;
    }

    // ---- What is visible ------------------------------------------------------------------------

    /// <summary>The three sections, each item on a line of its own, so that nothing the reporter wrote becomes a table or a heading.</summary>
    private static string Report(ReportResult report, IReadOnlyList<Proven> untested)
    {
        var text = new StringBuilder();
        text.Append(ChangesHeading).Append("\n\n");
        foreach (var change in Items(report.Changes).Take(MostChanges)) text.Append("- ").Append(change).Append('\n');

        text.Append('\n').Append(RetestHeading).Append("\n\n");
        var steps = Items(report.Retest);
        for (var i = 0; i < steps.Count; i++) text.Append(Texts.Step(i, steps[i])).Append('\n');
        if (steps.Count == 0) text.Append(Inert(Texts.OneLine(report.NoRetest ?? "")) is { Length: > 0 } none ? none : NothingToRetest).Append('\n');

        var issues = Items(report.KnownIssues).Concat(untested.Select(proof => $"{proof.Named.Name} has no test ({proof.What}): {proof.Named.Text}")).ToList();
        if (issues.Count > 0)
        {
            text.Append('\n').Append(KnownIssuesHeading).Append("\n\n");
            foreach (var issue in issues) text.Append("- ").Append(issue).Append('\n');
        }

        // One line, so that what the task asks to stand in the text cannot make a table of its own.
        if (Items(report.Also) is { Count: > 0 } also) text.Append('\n').Append(Inert(string.Join(' ', also))).Append('\n');
        return text.ToString().TrimEnd();
    }

    /// <summary>The items that are not empty, each on one line.</summary>
    private static List<string> Items(IEnumerable<string>? items) =>
        (items ?? []).Select(item => Texts.OneLine(item ?? "")).Where(item => item.Length > 0).ToList();

    /// <summary>
    /// The reporter's text where it stands as a paragraph and not as an item of a list, which ends
    /// whatever its line opened: a tag of a fold, or the start of a comment, is written as text, so that
    /// it cannot open, close or hide one of cid's folds. A <c>List&lt;string&gt;</c> stays as it is.
    /// </summary>
    private static string Inert(string text) => FoldTag().Replace(text, "&lt;");

    [GeneratedRegex(@"<(?=/?(?:details|summary)\b|!--)", RegexOptions.IgnoreCase)]
    private static partial Regex FoldTag();

    // ---- The folds ------------------------------------------------------------------------------

    private static string Acceptance(IReadOnlyList<Proven> criteria)
    {
        if (criteria.Count == 0) return "";
        var body = string.Join('\n', criteria.Select(Line));
        return Fold($"Acceptance criteria: {criteria.Count(proof => proof.Tested)} of {criteria.Count} tested", body);
    }

    private static string Performance(IReadOnlyList<Proven> hot, IReadOnlyList<JournalEntry> journal)
    {
        if (hot.Count == 0) return "";
        var (n, k) = (hot.Count, hot.Count(proof => proof.Tested));
        var counted = k == n ? (n == 1 ? "counted by a test" : "each counted by a test")
            : k == 0 ? "none counted by a test"
            : $"{k} counted by a test";
        var measured = journal
            .Where(entry => entry.Kind == JournalKind.Note && entry.Text.StartsWith(Texts.MeasuredPrefix, StringComparison.Ordinal))
            .Select(entry => $"- {Texts.OneLine(entry.Text)}");
        return Fold($"Performance: {Texts.Counted(n, "hot path")}, {counted}", string.Join('\n', hot.Select(Line).Concat(measured)));
    }

    /// <summary>What was checked automatically: the suite as the reporter read it, the faults and the scanners as cid counts them.</summary>
    private static string Checked(ReportResult report, IReadOnlyList<JournalEntry> journal, IReadOnlyList<Mutant> mutants)
    {
        var parts = new List<string>();
        if (Texts.OneLine(report.Tests ?? "") is { Length: > 0 } tests) parts.Add(tests);
        if (Faults(journal, mutants) is { Length: > 0 } faults) parts.Add(faults);
        if (Scanners(journal) is { Length: > 0 } scanners) parts.Add(scanners);
        var body = Inert((report.Checked ?? "").Trim());
        if (parts.Count == 0 && body.Length == 0) return "";
        return Fold(parts.Count == 0 ? "Checked automatically" : $"Checked automatically: {string.Join(", ", parts)}", body);
    }

    /// <summary>"7 of 10 faults noticed": a fault counts as noticed where the tests noticed it, or notice it since the implementer's fix.</summary>
    private static string Faults(IReadOnlyList<JournalEntry> journal, IReadOnlyList<Mutant> mutants)
    {
        var tried = mutants.Where(mutant => mutant.Outcome != MutantOutcome.Invalid).ToList();
        if (tried.Count == 0) return "";
        var now = journal
            .Where(entry => entry is { Stage: StageId.Mutation, Kind: JournalKind.Note, Ref: not null } && entry.Text.StartsWith(Texts.NoticedNow, StringComparison.Ordinal))
            .Select(entry => entry.Ref!)
            .ToHashSet(StringComparer.Ordinal);
        var noticed = tried.Count(mutant => mutant.Outcome == MutantOutcome.Killed || now.Contains(mutant.Id));

        // Taken up again, mutation testing writes its file anew: what it last said goes with it.
        var basis = journal.LastOrDefault(entry =>
            entry is { Stage: StageId.Mutation, Kind: JournalKind.Note } && entry.Text.StartsWith(Texts.MutationTesting, StringComparison.Ordinal));
        var estimated = basis is not null && basis.Text.StartsWith(Texts.MutationTesting + Texts.MutationEstimated, StringComparison.Ordinal);
        return $"{noticed} of {tried.Count} {(tried.Count == 1 ? "fault" : "faults")} noticed" + (estimated ? ", estimated" : "");
    }

    /// <summary>
    /// "2 scanners found nothing", or "1 of 2 scanners reported something" and "1 of 2 scanners did not
    /// finish", for one cid stopped or could not start: the scanners of the last review round that ran
    /// them, each by its latest note in that round.
    /// </summary>
    private static string Scanners(IReadOnlyList<JournalEntry> journal)
    {
        var scans = journal
            .Where(entry => entry.Kind == JournalKind.Note && entry.Text.StartsWith(Texts.ScanPrefix, StringComparison.Ordinal))
            .Select(entry => Texts.ScanOf(entry.Text))
            .OfType<(string Command, int Round, int? Code)>()
            .ToList();
        if (scans.Count == 0) return "";

        // What the code was last checked with, whatever the repository names now: a scanner it took out
        // before a later round is not in that round, and one a run taken up in its report did not run again still is.
        var last = scans.Max(scan => scan.Round);
        var codes = new Dictionary<string, int?>(StringComparer.Ordinal);
        foreach (var scan in scans.Where(scan => scan.Round == last)) codes[scan.Command] = scan.Code;

        var all = Texts.Counted(codes.Count, "scanner");
        var reported = codes.Values.Count(code => code is not (null or 0));
        var unfinished = codes.Values.Count(code => code is null);
        if (reported == 0 && unfinished == 0) return $"{all} found nothing";
        var parts = new List<string>();
        if (reported > 0) parts.Add($"{reported} of {all} reported something");
        if (unfinished > 0) parts.Add($"{unfinished} of {all} did not finish");
        return string.Join(", ", parts);
    }

    // ---- Criteria and their tests ---------------------------------------------------------------

    /// <summary>A criterion, a threat or a hot path: its name, its line as the requirements name it, and what it is about.</summary>
    private sealed record Named(string Name, string Line, string Text);

    /// <summary>A named one with the latest word of the journal on it: the test, or why there is none.</summary>
    private sealed record Proven(Named Named, bool Tested, string What);

    /// <summary>The acceptance criteria, the threats and the criteria of accessibility, by the names the requirements give them.</summary>
    private static IEnumerable<Named> Criteria(AnalysisResult analysis)
    {
        var attacks = analysis.Threats.Where(threat => threat.Attack.Trim().Length > 0).Select(threat => Texts.OneLine(threat.Attack)).ToList();
        return Texts.Criteria(analysis).Select((line, i) => new Named($"A{i + 1}", line, Without(line)))
            .Concat(Texts.Threats(analysis).Select((line, i) => new Named($"T{i + 1}", line, attacks[i])))
            .Concat(Texts.Accessibility(analysis).Select((line, i) => new Named($"W{i + 1}", line, Without(line))));
    }

    private static IEnumerable<Named> HotPaths(AnalysisResult analysis) =>
        Texts.HotPaths(analysis).Select((line, i) => new Named($"H{i + 1}", line, Without(line)));

    /// <summary>A named line without its name: "When …, then …" of "A1. When …, then …".</summary>
    private static string Without(string line) => Texts.OneLine(line[(line.IndexOf(". ", StringComparison.Ordinal) + 2)..]);

    private static Proven Proof(Named named, IReadOnlyDictionary<string, string> latest)
    {
        if (!latest.TryGetValue(named.Name, out var said)) return new Proven(named, false, NoTestNamed);
        var rest = said.Split(' ', 2) is [_, var after] ? " " + after : "";
        return rest.StartsWith(Texts.IsTestedBy, StringComparison.Ordinal)
            ? new Proven(named, true, Texts.OneLine(rest[Texts.IsTestedBy.Length..]))
            : new Proven(named, false, Texts.OneLine(rest.StartsWith(Texts.HasNoTest, StringComparison.Ordinal) ? rest[Texts.HasNoTest.Length..] : rest));
    }

    private static string Line(Proven proof) =>
        $"- {Texts.OneLine(proof.Named.Line).TrimEnd('.')}: " + (proof.Tested ? $"tested by {proof.What}" : $"no test, {proof.What}");
}
