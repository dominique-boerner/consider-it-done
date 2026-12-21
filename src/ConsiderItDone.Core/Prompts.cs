using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace ConsiderItDone.Core;

/// <summary>
/// The instructions of the agents. They ship inside the assembly; a file of the same name in
/// <c>.cid/prompts/</c> of the repository or in <c>prompts/</c> of the home folder replaces one.
/// </summary>
public sealed partial class Prompts(RunStore store, string repoRoot)
{
    /// <summary>
    /// The instruction with each <c>{{key}}</c> given replaced by its value, all in one pass: what is
    /// filled in is never searched again, so requirements or a history that quote a placeholder,
    /// as tasks on cid itself do, come through as they were written. A placeholder without a value stays.
    /// The lines between a line <c>{{#key}}</c> and a line <c>{{/key}}</c> stay, without those two, only
    /// where <c>key</c> is given the value <c>true</c>; otherwise they go with them.
    /// </summary>
    public string Fill(string name, params (string Key, object Value)[] values)
    {
        var lookup = new Dictionary<string, string>(StringComparer.Ordinal);
        var kept = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, value) in values)
        {
            if (value is bool keep)
            {
                if (keep) kept.Add(key);
            }
            else
            {
                lookup.TryAdd(key, value.ToString() ?? "");
            }
        }

        // Sections first, on the text as it was loaded, so that a value quoting their markers is never searched.
        var template = Section().Replace(Load(name), match => kept.Contains(match.Groups[1].Value) ? match.Groups[2].Value : "");
        return Placeholder().Replace(template, match => lookup.TryGetValue(match.Groups[1].Value, out var value) ? value : match.Value).Trim();
    }

    /// <summary>Whether the instruction as it is loaded has text between a line <c>{{#key}}</c> and a line <c>{{/key}}</c>: a text of the user's own may have none.</summary>
    public bool HasSection(string name, string key) =>
        Section().Matches(Load(name)).Any(match => match.Groups[1].Value == key && match.Groups[2].Value.Trim().Length > 0);

    [GeneratedRegex(@"\{\{(\w+)\}\}")]
    private static partial Regex Placeholder();

    [GeneratedRegex(@"^\{\{#(\w+)\}\}[ \t]*\r?\n(.*?)^\{\{/\1\}\}[ \t]*(?:\r?\n|\z)", RegexOptions.Multiline | RegexOptions.Singleline)]
    private static partial Regex Section();

    /// <summary>Every instruction there is, by the name of its file, in the order the pipeline uses them.</summary>
    public static IReadOnlyList<string> Names { get; } = ["analysis", "implementation", "mutation", "review", "review-failures", "review-previous", "fix", "mutation-anew", "review-fixes", "requests", "catch-up", "review-merge", "report"];

    /// <summary>Where the user's own text for an instruction lies, if there is one; it holds for every repository.</summary>
    public static string HomePath(RunStore store, string name) => Path.Combine(store.Home, "prompts", name + ".md");

    private string Load(string name)
    {
        string[] overrides =
        [
            Path.Combine(repoRoot, ".cid", "prompts", name + ".md"),
            HomePath(store, name),
        ];
        foreach (var path in overrides)
        {
            if (File.Exists(path)) return File.ReadAllText(path);
        }

        return BuiltIn(name);
    }

    /// <summary>The text that ships with the program.</summary>
    public static string BuiltIn(string name)
    {
        using var stream = typeof(Prompts).Assembly.GetManifestResourceStream($"Prompts.{name}.md")
            ?? throw new InvalidOperationException($"There is no prompt named '{name}'.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}

/// <summary>The texts the pipeline builds itself from what the agents returned.</summary>
public static partial class Texts
{
    /// <summary>The requirements as agreed with the user: what the implementer and the reviewer both work from.</summary>
    /// <param name="images">The full paths of the images that came with the task; they follow it.</param>
    public static string Requirements(
        string task,
        AnalysisResult analysis,
        IReadOnlyList<(string Question, string Answer)> clarifications,
        IReadOnlyList<AnalysisQuestion> unanswered,
        IReadOnlyList<string>? images = null)
    {
        var text = new StringBuilder();
        text.AppendLine("### Task, as the user wrote it").AppendLine().AppendLine(task.Trim()).AppendLine();
        if (Images(images ?? []) is { Length: > 0 } attached) text.AppendLine(attached.Trim().ReplaceLineEndings()).AppendLine();
        text.AppendLine("### Understanding").AppendLine().AppendLine(analysis.Understanding.Trim()).AppendLine();

        if (clarifications.Count > 0)
        {
            text.AppendLine("### Clarified with the user").AppendLine();
            foreach (var (question, answer) in clarifications)
                text.AppendLine($"- Q: {question}").AppendLine($"  A: {answer}");
            text.AppendLine();
        }

        if (analysis.Blocker.Trim().Length > 0)
            text.AppendLine("### Reason not to go on, as the analyst saw it").AppendLine().AppendLine(analysis.Blocker.Trim()).AppendLine();

        if (analysis.Answer.Trim().Length > 0)
            text.AppendLine("### Answer, as the analyst gave it").AppendLine().AppendLine(analysis.Answer.Trim()).AppendLine();

        Section(text, "Decisions the user approved", analysis.Decisions);
        if (analysis.Plan.Count > 0)
        {
            text.AppendLine("### Plan").AppendLine();
            for (var i = 0; i < analysis.Plan.Count; i++) text.AppendLine(Step(i, analysis.Plan[i]));
            text.AppendLine();
        }

        if (analysis.Acceptance.Count > 0)
        {
            text.AppendLine("### Acceptance criteria").AppendLine();
            foreach (var criterion in Criteria(analysis)) text.AppendLine(criterion);
            text.AppendLine();
        }

        if (analysis.Threats.Count > 0)
        {
            text.AppendLine("### Threats, each with its protection and the test that shows it holds").AppendLine();
            foreach (var threat in Threats(analysis)) text.AppendLine(threat);
            text.AppendLine();
        }

        if (HotPaths(analysis) is { Count: > 0 } hot)
        {
            text.AppendLine("### Hot paths, each with what its work grows with").AppendLine();
            foreach (var path in hot) text.AppendLine(path);
            text.AppendLine();
        }

        if (Accessibility(analysis) is { Count: > 0 } accessibility)
        {
            text.AppendLine("### Accessibility (WCAG 2.1 AA), each criterion with how it is checked").AppendLine();
            foreach (var criterion in accessibility) text.AppendLine(criterion);
            text.AppendLine();
        }

        Section(text, "How to go about it (the analyst's notes for you)", analysis.Notes);
        Section(text, "Patterns the plan follows, as the analyst judged them", analysis.Patterns);
        Section(text, "Code that has outgrown its place, and what the analyst proposes", analysis.Structure);
        Section(text, "Where to look (read by the analyst)", analysis.Files);
        Section(text, "Other runs at work that change the same code", analysis.Overlaps);
        Section(text, "Assumptions", analysis.Assumptions);
        Section(text, "Out of scope", analysis.OutOfScope);
        Section(
            text,
            "Not clarified (the implementer decides and records the decision)",
            unanswered.Select(q => q.Question).ToList());
        return text.ToString().TrimEnd() + "\n";
    }

    /// <summary>
    /// The images that came with the task, as an agent reads them below it: where they are, and that
    /// it looks at each. Empty without images. They are read on demand, so that they cost only where
    /// they are looked at, and stay there for every later session.
    /// </summary>
    public static string Images(IReadOnlyList<string> paths)
    {
        if (paths.Count == 0) return "";
        var text = new StringBuilder("\n\n### Images attached to the task\n\n");
        text.AppendLine(
            "The user attached these images, such as mockups of what is wanted. Look at each with the Read tool: "
            + "they are part of the task. They lie outside the repository and are not part of the change, so do not "
            + "copy them into it unless the task asks for that.").AppendLine();
        foreach (var path in paths) text.AppendLine($"- {path}");
        return text.ToString().ReplaceLineEndings("\n").TrimEnd() + "\n";
    }

    public static string Answers(IReadOnlyList<AnalysisQuestion> questions, IReadOnlyList<string> answers)
    {
        var text = new StringBuilder("The user answered your questions:\n\n");
        for (var i = 0; i < questions.Count; i++)
            text.AppendLine($"Q: {questions[i].Question}").AppendLine($"A: {answers[i]}").AppendLine();
        text.Append(
            "Return the updated analysis. Ask again only if an answer opened a question that changes what "
            + "gets built; otherwise return no questions.");
        return text.ToString();
    }

    /// <summary>
    /// What the analyst would do, as it says it to the user: what it understood, what it chose and the
    /// steps. The notes for the implementer are not part of it.
    /// </summary>
    public static string Plan(AnalysisResult analysis)
    {
        var text = new StringBuilder(analysis.Understanding.Trim());
        if (analysis.Decisions.Count > 0) text.Append("\n\nDecisions:\n").Append(string.Join("", analysis.Decisions.Select(item => $"- {item.Trim()}\n")));
        if (analysis.Plan.Count > 0) text.Append(analysis.Decisions.Count > 0 ? "\n" : "\n\n");
        for (var i = 0; i < analysis.Plan.Count; i++) text.Append(Step(i, analysis.Plan[i])).Append('\n');
        if (analysis.Acceptance.Count > 0) text.Append("\nAcceptance criteria:\n").Append(string.Join("", Criteria(analysis).Select(line => line + "\n")));
        if (analysis.Threats.Count > 0) text.Append("\nThreats:\n").Append(string.Join("", Threats(analysis).Select(line => line + "\n")));
        if (HotPaths(analysis) is { Count: > 0 } hot) text.Append("\nHot paths:\n").Append(string.Join("", hot.Select(line => line + "\n")));
        if (Accessibility(analysis) is { Count: > 0 } accessibility) text.Append("\nAccessibility:\n").Append(string.Join("", accessibility.Select(line => line + "\n")));
        foreach (var (title, items) in new[]
                 {
                     ("Follows these patterns", analysis.Patterns),
                     ("Code that has outgrown its place", analysis.Structure),
                     ("Meets other runs at work", analysis.Overlaps),
                 })
        {
            if (items.Count > 0) text.Append($"\n{title}:\n").Append(string.Join("", items.Select(item => $"- {item.Trim()}\n")));
        }

        return text.ToString().Trim();
    }

    /// <summary>The acceptance criteria with their names, "A1. When …, then …", as the implementer, the reviewer and the user read them.</summary>
    public static IReadOnlyList<string> Criteria(AnalysisResult analysis) =>
        analysis.Acceptance.Where(criterion => criterion.Trim().Length > 0).Select((criterion, i) => $"A{i + 1}. {criterion.Trim()}").ToList();

    /// <summary>The threats with their names, "T1. …", each with what it is against, its protection and its test.</summary>
    public static IReadOnlyList<string> Threats(AnalysisResult analysis) =>
        analysis.Threats
            .Where(threat => threat.Attack.Trim().Length > 0)
            .Select((threat, i) =>
                $"T{i + 1}. {OneLine(threat.Attack)}, through {OneLine(threat.Entry)}, against {OneLine(threat.Asset)}. "
                + $"Protection: {OneLine(threat.Protection)}. Test: {OneLine(threat.Test)}")
            .ToList();

    /// <summary>The hot paths with their names, "H1. …", each with what its work grows with.</summary>
    public static IReadOnlyList<string> HotPaths(AnalysisResult analysis) =>
        analysis.HotPaths.Where(path => path.Trim().Length > 0).Select((path, i) => $"H{i + 1}. {OneLine(path)}").ToList();

    /// <summary>The note the journal keeps of a time measured on a hot path: what the reporter puts under Performance.</summary>
    public static string Measured(Measurement measurement) =>
        $"{MeasuredPrefix}{OneLine(measurement.What)}: {OneLine(measurement.Before)} before, {OneLine(measurement.After)} after"
        + (measurement.How.Trim().Length > 0 ? $" ({OneLine(measurement.How)})" : "");

    public const string MeasuredPrefix = "Measured ";

    /// <summary>The criteria of accessibility with their names, "W1. 1.4.3 Contrast: …", each with how it is checked.</summary>
    public static IReadOnlyList<string> Accessibility(AnalysisResult analysis) =>
        analysis.Accessibility.Where(criterion => criterion.Trim().Length > 0).Select((criterion, i) => $"W{i + 1}. {OneLine(criterion)}").ToList();

    /// <summary>The note the journal keeps of how an acceptance criterion, a threat or a criterion of accessibility is tested: what the reviewer and the reporter go by.</summary>
    public static string AcceptanceNote(AcceptanceTest test)
    {
        var name = test.Criterion.Trim();
        var prefix = char.ToUpperInvariant(name.FirstOrDefault()) switch
        {
            'T' => ThreatPrefix,
            'W' => AccessibilityPrefix,
            'H' => HotPathPrefix,
            _ => AcceptancePrefix,
        };
        return test.Test.Trim().Length > 0
            ? $"{prefix}{name}{IsTestedBy}{test.Test.Trim()}"
            : $"{prefix}{name}{HasNoTest}{(test.Untested.Trim().Length > 0 ? test.Untested.Trim() : "the implementer gave no reason")}";
    }

    public const string AcceptancePrefix = "Acceptance criterion ";
    public const string ThreatPrefix = "Threat ";
    public const string AccessibilityPrefix = "Accessibility criterion ";
    public const string HotPathPrefix = "Hot path ";

    /// <summary>What stands after the name in a note of <see cref="AcceptanceNote"/>, before the test or the reason.</summary>
    internal const string IsTestedBy = " is tested by ";

    internal const string HasNoTest = " has no test: ";

    /// <summary>
    /// The latest word of the journal on each criterion, threat, criterion of accessibility and hot
    /// path, by its name, as a later round may have added a test: "A1 is tested by …", "A2 has no test: …".
    /// </summary>
    internal static Dictionary<string, string> LatestTestNotes(IEnumerable<JournalEntry> journal)
    {
        var latest = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in journal.Where(entry => entry.Kind == JournalKind.Note))
        {
            var prefix = entry.Text.StartsWith(AcceptancePrefix, StringComparison.Ordinal) ? AcceptancePrefix
                : entry.Text.StartsWith(ThreatPrefix, StringComparison.Ordinal) ? ThreatPrefix
                : entry.Text.StartsWith(AccessibilityPrefix, StringComparison.Ordinal) ? AccessibilityPrefix
                : entry.Text.StartsWith(HotPathPrefix, StringComparison.Ordinal) ? HotPathPrefix
                : null;
            if (prefix is null) continue;
            var rest = entry.Text[prefix.Length..];
            latest[rest.Split(' ', 2)[0]] = rest;
        }

        return latest;
    }

    /// <summary>
    /// How the implementer says each acceptance criterion is proven, for the reviewer: the latest word
    /// of the journal on each. Empty where the requirements have no criteria.
    /// </summary>
    public static string AcceptanceTests(AnalysisResult? analysis, IReadOnlyList<JournalEntry> journal)
    {
        if (analysis is null || (analysis.Acceptance.Count == 0 && analysis.Threats.Count == 0 && analysis.Accessibility.Count == 0 && analysis.HotPaths.Count == 0)) return "";
        var latest = LatestTestNotes(journal);

        var what = new List<string> { "acceptance criterion" };
        if (analysis.Threats.Count > 0) what.Add("threat");
        if (analysis.Accessibility.Count > 0) what.Add("criterion of accessibility");
        if (analysis.HotPaths.Count > 0) what.Add("hot path");
        var text = new StringBuilder($"## How the implementer says each {string.Join(" and each ", what)} is tested\n\n");
        var names = Enumerable.Range(1, analysis.Acceptance.Count).Select(i => $"A{i}")
            .Concat(Enumerable.Range(1, analysis.Threats.Count).Select(i => $"T{i}"))
            .Concat(Enumerable.Range(1, Accessibility(analysis).Count).Select(i => $"W{i}"))
            .Concat(Enumerable.Range(1, HotPaths(analysis).Count).Select(i => $"H{i}"));
        foreach (var name in names)
            text.AppendLine(latest.TryGetValue(name, out var said) ? $"- {said}" : $"- {name}: the implementer named no test, and gave no reason.");
        return text.ToString().TrimEnd();
    }

    /// <summary>What the scanners of the repository said in a round, for the reviewer; empty where none is set.</summary>
    public static string Scans(IReadOnlyList<(string Command, ProcResult Result)> scans)
    {
        if (scans.Count == 0) return "";
        var text = new StringBuilder("## What the scanners of the repository say\n\n");
        text.AppendLine("Weigh what they report about the code and the packages this change touches. A vulnerable package")
            .AppendLine("this change adds or raises is a finding; one that was there before is not, as a task of its own updates it.")
            .AppendLine();
        foreach (var (command, result) in scans)
        {
            text.AppendLine($"### `{command}` (exit code {result.Code})").AppendLine();
            var said = (result.Out + "\n" + result.Err).Trim();
            text.AppendLine("```").AppendLine(said.Length > 0 ? Tail(said, 200) : "(nothing)").AppendLine("```").AppendLine();
        }

        return text.ToString().TrimEnd();
    }

    /// <summary>The journal's note on a scanner: what ran, how it ended, and the first lines it said.</summary>
    public static string Scanned(string command, ProcResult result, int round)
    {
        var lines = (result.Out + "\n" + result.Err).Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToList();
        var first = lines.Count == 0 ? "it said nothing" : string.Join(" / ", lines.Take(5)) + (lines.Count > 5 ? $" / … ({lines.Count} lines)" : "");
        return $"{ScanPrefix}`{command}` ran before review round {round}: exit code {result.Code}; {first}";
    }

    public const string ScanPrefix = "Security scan ";

    /// <summary>The exit code cid gives a scanner it stopped or could not start: it got no result.</summary>
    public const int ScanUnfinished = -1;

    /// <summary>What cid says of a scanner it stopped after ten minutes.</summary>
    public const string ScanStopped = "It ran for ten minutes and was stopped.";

    /// <summary>How cid says that a scanner could not be started, before why.</summary>
    public const string ScanNotRun = "It could not be run: ";

    /// <summary>
    /// The command, the review round and the exit code of a note of <see cref="Scanned"/>; the code is
    /// null where cid stopped the scanner or could not start it. Null for any other text.
    /// </summary>
    internal static (string Command, int Round, int? Code)? ScanOf(string note)
    {
        if (ScanNote().Match(note) is not { Success: true } match
            || !int.TryParse(match.Groups[2].Value, CultureInfo.InvariantCulture, out var round)
            || !int.TryParse(match.Groups[3].Value, CultureInfo.InvariantCulture, out var code)) return null;
        var said = match.Groups[4].Value;
        var unfinished = code == ScanUnfinished && (said.StartsWith(ScanStopped, StringComparison.Ordinal) || said.StartsWith(ScanNotRun, StringComparison.Ordinal));
        return (match.Groups[1].Value, round, unfinished ? null : (int?)code);
    }

    [GeneratedRegex(@"^Security scan `(.+?)` ran before review round (\d+): exit code (-?\d+); (.*)")]
    private static partial Regex ScanNote();

    /// <summary>The journal's note on a picture the implementer looked at: "Looked at the picture usage-light.png: …".</summary>
    public const string LookedAtPrefix = "Looked at the picture ";

    /// <summary>What an agent is told of the pictures the user wrote about: their paths, to look at them again.</summary>
    public static string AboutPictures(IReadOnlyList<string> pictures) =>
        "\n\nThis is about these pictures you looked at; look at them again with the Read tool:\n"
        + string.Join('\n', pictures.Select(picture => $"- {picture}"));

    /// <summary>What an agent is told of the images the user attached to what they wrote: their paths, to look at them.</summary>
    public static string AboutAttached(IReadOnlyList<string> images) =>
        "\n\nThe user attached these images to this message; look at them with the Read tool:\n"
        + string.Join('\n', images.Select(image => $"- {image}"));

    /// <summary>The last lines of a text, with how many were left out before them.</summary>
    private static string Tail(string text, int lines)
    {
        var all = text.ReplaceLineEndings("\n").Split('\n');
        return all.Length <= lines ? string.Join('\n', all) : $"({all.Length - lines} lines before these left out)\n" + string.Join('\n', all[^lines..]);
    }

    /// <summary>
    /// A step of the plan with its number. One that brings its own keeps it: an analyst that
    /// numbers its steps refers to them by those numbers, and a second one would stand beside it.
    /// </summary>
    public static string Step(int index, string step)
    {
        var text = step.Trim();
        return OwnNumber().IsMatch(text) ? text : $"{index + 1}. {text}";
    }

    [GeneratedRegex(@"^\d+[.)]\s")]
    private static partial Regex OwnNumber();

    /// <summary>A letter of the user to the agent at work, as the agent reads it.</summary>
    public static string Interjection(string text) =>
        "The user writes to you while you work:\n\n" + text.Trim()
        + "\n\nTake it into account from here on. Where it changes what you return, return what fits it; "
        + "where you do not follow it, say why in what you return.";

    /// <summary>What the user answered to the question the implementer stopped for.</summary>
    public static string Answer(AnalysisQuestion question, string answer) =>
        $"The user answered your question.\n\nQ: {question.Question}\nA: {answer}\n\n"
        + "Go on from where you stopped, and return the result when you are done. Ask again only if the answer opened a question of the same weight.";

    /// <summary>A stage in words, as a sentence names it: "the analysis", "mutation testing", "the pull request".</summary>
    public static string StageName(StageId stage) => stage switch
    {
        StageId.Analysis => "the analysis",
        StageId.Implementation => "the implementation",
        StageId.Mutation => "mutation testing",
        StageId.Review => "the review",
        StageId.Report => "the report",
        _ => "the pull request",
    };

    /// <summary>Why a run stopped where it waited for the limit of the user's plan: its agent is told so when it goes on.</summary>
    public const string StoppedByLimit = "the usage limit of the plan";

    /// <summary>The limit of the plan as a run names it: of the session, of the week, or of the plan where Claude Code did not say.</summary>
    public static string LimitName(string window) => window switch
    {
        "session" => "the session limit of the plan",
        "week" => "the weekly limit of the plan",
        _ => "the usage limit of the plan",
    };

    /// <summary>A time as the user reads it: the hour where it is on the day of <paramref name="from"/>, with the day otherwise.</summary>
    public static string At(DateTimeOffset time, DateTimeOffset from)
    {
        var local = time.ToLocalTime();
        return local.Date == from.ToLocalTime().Date
            ? local.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture)
            : local.ToString("ddd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>What a run that waits for the limit of the plan shows in a line: in Meerkat and at the terminal.</summary>
    public static string WaitingForLimit(LimitPause pause, DateTimeOffset now) => $"Waiting for the usage limit · goes on at {At(pause.GoesOnAt, now)}";

    /// <summary>What a run says when it begins to wait for the limit of the plan.</summary>
    public static string WaitsForLimit(LimitPause pause) =>
        $"Stopped by {LimitName(pause.Window)} at {At(pause.Since, pause.Since)}. Goes on by itself at {At(pause.GoesOnAt, pause.Since)}.";

    /// <summary>What the journal keeps once a run went on after the limit of the plan: the pull request shows it.</summary>
    public static string WentOnAfterLimit(LimitPause pause, DateTimeOffset now) =>
        $"Stopped by {LimitName(pause.Window)} at {At(pause.Since, pause.Since)}; went on at {At(now, pause.Since)}.";

    /// <summary>
    /// What an agent is told when its session is taken up again: its work stopped before it handed
    /// back its result, because the program that ran it ended or, for a run that failed, for the
    /// reason given.
    /// </summary>
    public static string Interrupted(string? reason) =>
        (reason == StoppedByLimit
            ? "You were stopped by the usage limit of the plan, which has started anew since."
            : reason is { Length: > 0 } why && why.Trim().Length > 0
                ? $"Your work stopped before it was done: the run failed here. The reason: {why.Trim()}"
                : "Your work stopped before you returned your result: the program that ran you ended.")
        + "\n\nThe run has been taken up again where it stopped. What you changed so far is still in the worktree, "
        + "uncommitted; `git status` and `git diff` show it. Go on from where you stopped, and return your result when you are done.";

    /// <summary>
    /// The reasons a point the implementer leaves open may have, each at the start of its entry and in
    /// English whatever language it writes in: what has none of them, it could have settled itself.
    /// </summary>
    public static readonly string[] OpenReasons = ["[outside the task]", "[needs a decision]", "[could not be done]"];

    /// <summary>The points left open that begin with none of <see cref="OpenReasons"/>.</summary>
    public static List<string> WithoutReason(IEnumerable<string> open) =>
        [.. open.Where(point => point.Trim().Length > 0)
            .Where(point => !OpenReasons.Any(reason => point.TrimStart(' ', '-', '*').StartsWith(reason, StringComparison.OrdinalIgnoreCase)))];

    /// <summary>What the implementer is told of the points it left open without a reason, once.</summary>
    public static string LeftOpenWithoutReason(IReadOnlyList<string> points) =>
        "You left these points open without saying why:\n\n"
        + string.Join('\n', points.Select(point => $"- {OneLine(point)}"))
        + "\n\nWhat of them is inside the task and can be fixed, fix and test now, as you would have before answering. "
        + "Leave open only what is outside the task, needs a decision of the user, or could not be done, and begin each such entry with "
        + string.Join(", ", OpenReasons.Select(reason => $"`{reason}`"))
        + ". Then return your whole result again: what you did before and what you did now, with `open_issues` as it stands now.";

    /// <summary>What the user asked for after the implementation, as the implementer reads it.</summary>
    public static string Conflicts(string target, IReadOnlyList<string> files) =>
        files.Count == 0
            ? $"It went in without a conflict. That each change passes on its own does not mean they work together."
            : $"## Conflicts\n\nMerging {target} into your branch left conflicts in these files; they hold conflict markers now:\n\n"
              + string.Join('\n', files.Select(file => $"- {file}"));

    /// <summary>Whether a file still holds the markers git leaves where a merge could not decide.</summary>
    public static bool HasConflictMarkers(string path) =>
        File.Exists(path) && ConflictMarker().IsMatch(File.ReadAllText(path));

    [GeneratedRegex(@"^(<{7}|>{7})( |\r?$)", RegexOptions.Multiline)]
    private static partial Regex ConflictMarker();

    /// <summary>
    /// The other runs at work in the same repository, as the analyst reads them: each with its task,
    /// what its analyst planned and the files it changed so far. Empty where there are none.
    /// </summary>
    public static string Others(IReadOnlyList<(RunState Run, AnalysisResult? Analysis, IReadOnlyList<string> Changed)> others)
    {
        if (others.Count == 0) return "";
        var text = new StringBuilder("## Other runs at work in this repository\n\n");
        text.AppendLine("Each works on a branch of its own beside this run, from much the same state of the code. Where two change the same code, the second pull request has to be fitted to the first.").AppendLine();
        foreach (var (run, analysis, changed) in others)
        {
            var task = run.Task.ReplaceLineEndings(" ").Trim();
            text.AppendLine($"### {(task.Length > 160 ? task[..159] + "…" : task)}").AppendLine();
            text.AppendLine($"Branch `{run.Branch}`.");
            if (analysis is not null)
            {
                foreach (var (heading, lines) in new[] { ("Its plan", analysis.Plan), ("The files its analyst named", analysis.Files) })
                {
                    if (lines.Count == 0) continue;
                    text.AppendLine().AppendLine($"{heading}:");
                    foreach (var line in lines.Take(12))
                    {
                        var one = line.ReplaceLineEndings(" ").Trim();
                        text.AppendLine($"- {(one.Length > 200 ? one[..199] + "…" : one)}");
                    }
                }
            }

            if (changed.Count > 0)
                text.AppendLine().AppendLine("The files it changed so far:").AppendLine(string.Join('\n', changed.Take(30).Select(file => $"- {file}")));
            text.AppendLine();
        }

        return text.ToString().ReplaceLineEndings("\n").TrimEnd() + "\n";
    }

    /// <summary>
    /// How files grew, as the analyst or the reviewer reads it, under a heading of its own. Empty where
    /// there is nothing to show.
    /// </summary>
    /// <param name="files">Counted up to the commit the run starts from. Null where git could not say how they grew: then there is nothing to show.</param>
    /// <param name="withChange">
    /// For the reviewer: the lines of each file of the change with the change, by path. A file here that
    /// <paramref name="files"/> lacks is new in the change; one in <paramref name="files"/> that is not here
    /// is deleted by it. Without it, the files are the ones that grew most.
    /// </param>
    public static string Grown(IReadOnlyList<FileGrowth>? files, IReadOnlyDictionary<string, int>? withChange = null)
    {
        var text = new StringBuilder();
        if (files is null) return "";
        if (withChange is null)
        {
            if (files.Count == 0) return "";
            text.AppendLine($"## The files that grew most in the last {Growth.Days} days").AppendLine();
            text.AppendLine(
                $"Each with its lines now, its lines {Growth.Days} days before the commit this run starts from or when it was added "
                + "where that was later, and the commits to it since, merges left out.").AppendLine();
            foreach (var file in files) text.AppendLine($"- {file.Path}: {Counted(file.Lines, "line")}; {Since(file)}");
        }
        else
        {
            var before = files.DistinctBy(file => file.Path).ToDictionary(file => file.Path, StringComparer.Ordinal);
            var paths = before.Keys.Union(withChange.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            if (paths.Count == 0) return "";
            text.AppendLine("## How the files of the change grew").AppendLine();
            text.AppendLine(
                $"Each with its lines with the change and before it, its lines {Growth.Days} days before the commit the change "
                + "starts from or when it was added where that was later, and the commits to it from then until the change, "
                + "merges left out.").AppendLine();
            foreach (var path in paths)
            {
                text.AppendLine(
                    !before.TryGetValue(path, out var file) ? $"- {path}: new in this change, {Counted(withChange[path], "line")}"
                    : !withChange.TryGetValue(path, out var lines) ? $"- {path}: deleted by this change"
                    : $"- {path}: {Counted(lines, "line")} with the change, {file.Lines} before it; {Since(file)}");
            }
        }

        return text.ToString().ReplaceLineEndings("\n").TrimEnd() + "\n";
    }

    private static string Since(FileGrowth file) =>
        file.AddedAt is { } added
            ? $"{Counted(file.Before, "line")} when it was added on {added.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}; {Counted(file.Commits, "commit")} since"
            : $"{Counted(file.Before, "line")} {Growth.Days} days ago; {Counted(file.Commits, "commit")} in those {Growth.Days} days";

    internal static string Counted(int count, string thing) => count == 1 ? $"1 {thing}" : $"{count} {thing}s";

    public static string Requests(IEnumerable<Finding> requests) =>
        string.Join("\n", requests.Select(request => $"- {request.Id}: {request.Detail.Trim().ReplaceLineEndings("\n  ")}"));

    /// <summary>Whether a ref of the journal names what the user asked for: U1, U2 and so on.</summary>
    public static bool IsRequest(string? reference) => reference is ['U', _, ..] && reference[1..].All(char.IsAsciiDigit);

    // The journal texts cid stats reads back. Writer and reader share them, so that they cannot drift apart.

    /// <summary>How the journal begins the user's feedback on the plan.</summary>
    public const string PlanChange = "Asked for a change to the plan: ";

    /// <summary>How the journal begins what the user wrote to the run, whoever read it: the agent at work, or the implementer as a request.</summary>
    public const string WroteToTheRun = "Wrote to the run: ";

    /// <summary>The journal at the end of a run the user kept local.</summary>
    public const string KeptLocal = "Kept the result local; nothing was pushed.";

    /// <summary>How the journal begins the end of a run that was published, before the address of its pull request.</summary>
    public const string PushedAndOpened = "Pushed and opened ";

    /// <summary>The journal at the end of a run whose task asked for an answer.</summary>
    public const string Answered = "The task asked for an answer, not for a change: the analyst answered it, and nothing was built.";

    /// <summary>How the journal begins what mutation testing came to, before what it rests on.</summary>
    public const string MutationTesting = "Mutation testing (";

    /// <summary>What mutation testing rests on where the tests were run.</summary>
    public const string MutationMeasured = "measured: the tests were run with each in place";

    /// <summary>What mutation testing rests on where an agent only read the tests.</summary>
    public const string MutationEstimated = "estimated by an agent that read the tests; nothing was run";

    /// <summary>How the journal begins what it says of a fault the implementer fixed, where the tests notice it when it is tried again.</summary>
    public const string NoticedNow = "Tried again after the implementer's fix: the tests notice it now.";

    /// <summary>
    /// Whether an entry of the journal marks the end of the run, as the pipeline has always written
    /// it: the user kept the result local, the pull request was opened, or the task was answered.
    /// </summary>
    public static bool EndsTheRun(JournalEntry entry) => entry switch
    {
        { Stage: StageId.Publish, Kind: JournalKind.Human } =>
            entry.Text == KeptLocal || entry.Text.StartsWith(PushedAndOpened, StringComparison.Ordinal),
        { Stage: StageId.Analysis, Kind: JournalKind.Note } => entry.Text == Answered,
        _ => false,
    };

    public static string PlanFeedback(string feedback) =>
        "The user read your analysis and wants it changed:\n\n" + feedback.Trim()
        + "\n\nReturn the updated analysis, both parts: what the user approves and your notes for the implementer. "
        + "Return no questions unless this change opened one.";

    public static string Findings(IEnumerable<Finding> findings)
    {
        var text = new StringBuilder();
        foreach (var finding in findings)
        {
            text.Append($"- {finding.Id} [{finding.Severity}]");
            if (finding.Location.Length > 0) text.Append($" {finding.Location}");
            text.AppendLine($": {finding.Title}");
            text.AppendLine($"  {finding.Detail.ReplaceLineEndings("\n  ")}");
            if (finding.Scenario.Trim() is { Length: > 0 } scenario) text.AppendLine($"  Scenario: {scenario.ReplaceLineEndings("\n  ")}");
            if (BrokenRule(finding) is { Length: > 0 } rule) text.AppendLine($"  {rule}");
        }

        return text.ToString().TrimEnd();
    }

    public static string Finding(Finding finding)
    {
        var location = finding.Location.Length > 0 ? $" {finding.Location}" : "";
        var rule = BrokenRule(finding) is { Length: > 0 } broken ? $" {broken}" : "";
        var scenario = finding.Scenario.Trim() is { Length: > 0 } happens ? $" Scenario: {happens}" : "";
        return $"[{finding.Severity}]{location}: {finding.Title}. {finding.Detail}{scenario}{rule}";
    }

    /// <summary>"Breaks the rule: …", for a finding that names a rule of the repository or of the user; empty for any other.</summary>
    public static string BrokenRule(Finding finding) =>
        finding.Rule?.Trim() is { Length: > 0 } rule ? $"Breaks the rule: {OneLine(rule)}" : "";

    /// <summary>The question the user is asked about a lesson, as the conversation keeps it.</summary>
    public const string RuleQuestion = "Keep this as a rule for this repository?";

    /// <summary>
    /// What the implementer is told below what the user asks after the run ended: where it fixes a
    /// fault the user found in what the run built, it says the lesson in it, which the user may keep
    /// as a rule of the repository. The rules there are already follow, so that none is proposed twice.
    /// </summary>
    /// <param name="rules">The rules of the repository and of the user, as <see cref="Rules.ForAgents"/> gives them; empty where there are none.</param>
    /// <param name="above">
    /// The prompt names the rules already, above this section, as it does for a new session of the
    /// implementer: they are referred to there and not listed again.
    /// </param>
    public static string Lesson(string rules, bool above = false) =>
        ("## The lesson in it\n\n"
         + "The run had ended when the user wrote this. Where a request names a fault in what this run built, and you fixed it, "
         + "put the lesson in it in `lesson` of that response: one or two lines, general enough to hold for other changes in this "
         + "repository, said as what to do. For example: \"Change state held in memory only after it was written; a write that "
         + "fails leaves both as they were.\" The user decides whether it is kept as a rule of this repository, in `.cid/rules.md`, "
         + "which the implementer and the reviewer of every later run are given. With it, put in `lesson_commit_message` the "
         + "message of the commit that keeps it there, in the style of this repository's history.\n\n"
         + "Write it in the language of `.cid/rules.md`, or of the commit history where there is none. Leave `lesson` empty for a "
         + "request whose `kind` is `wish`, a question, a matter of taste, and for a lesson that one of the rules there are already states."
         + (rules.Trim().Length == 0 ? "\n\nThere are no rules yet."
             : above ? "\n\nThe rules there are stand above, under \"Rules of this repository\"."
             : "\n\n" + rules.Trim()))
        .ReplaceLineEndings("\n");

    /// <summary>A mutant in a line: where, and what was changed to what.</summary>
    public static string Mutant(Mutant mutant) =>
        $"{mutant.File}:{mutant.Line}, `{OneLine(mutant.Original)}` changed to `{OneLine(mutant.Replacement)}`.";

    /// <summary>A fault the tests did not notice, as a finding the implementer answers like one of the reviewer.</summary>
    public static Finding Unnoticed(Mutant mutant, bool measured)
    {
        var tests = string.Join(", ", mutant.Tests.Select(test => test.Selector).Distinct());
        var basis = measured
            ? $"With this fault in place, these tests were run and passed: {tests}."
            : $"An agent that read the tests expects them to pass with this fault in place; nothing was run. Its reason: {OneLine(mutant.Reason)}";
        return new Finding
        {
            Id = mutant.Id,
            Severity = "minor",
            File = mutant.File,
            Line = mutant.Line,
            Title = "A fault the tests do not notice",
            Detail =
                $"From mutation testing, not from the reviewer. The fault: `{OneLine(mutant.Original)}` changed to `{OneLine(mutant.Replacement)}`. "
                + $"What is wrong then: {OneLine(mutant.Breaks)} {basis} "
                + "Add or sharpen a test that fails with this fault, and leave the code as it is. Reject it where the fault "
                + "changes nothing a user or caller could tell, or where the case cannot occur, and say why.",
        };
    }

    /// <summary>
    /// What the implementer is told below findings that hold faults the tests are run for: its answer is tried.
    /// Said to it alone, and not in the finding, which the reviewer and the pull request show as well.
    /// </summary>
    public static string TriedAgain(string testCommand) =>
        "For the faults from mutation testing among these: where you answer `fixed`, the pipeline puts the fault in place "
        + "again after you and runs the tests named for it above and those you name in `tests` of your response; the report "
        + $"says whether they notice it then. A selector there is what stands for {{test}} in `{testCommand}`.";

    internal static string OneLine(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>
    /// Whether an entry stays on the machine and out of the pull request: what the implementer said
    /// a request after the end was is for cid stats. The user's words are in the journal already.
    /// </summary>
    private static bool StaysLocal(JournalEntry entry) => entry.Kind is JournalKind.Correction or JournalKind.Wish;

    /// <summary>The journal as the reporter reads it.</summary>
    public static string Journal(IEnumerable<JournalEntry> entries)
    {
        var text = new StringBuilder();
        foreach (var entry in entries.Where(entry => !StaysLocal(entry)))
        {
            var reference = entry.Ref is null ? "" : $" ({entry.Ref})";
            text.AppendLine($"- {entry.Stage} / {entry.Kind}{reference}: {entry.Text.ReplaceLineEndings(" ")}");
        }

        return text.Length == 0 ? "(empty)" : text.ToString().TrimEnd();
    }

    /// <summary>The line the folded journal begins with in a pull request text; what follows it is not the report.</summary>
    public const string RunDetailsStart = "<details><summary>Details of the run</summary>";

    /// <summary>The most characters the folded journal of a pull request has, from its first line to its last.</summary>
    public const int MostRunDetails = 20_000;

    /// <summary>The most characters of an entry's first sentence the folded journal shows.</summary>
    private const int MostFirstSentence = 300;

    /// <summary>
    /// The journal as the end of a pull request text, folded away and grouped by stage: each entry on
    /// one line, as its first sentence, and as many as fit in <see cref="MostRunDetails"/> characters.
    /// Its last sentence says where the whole journal is.
    /// </summary>
    /// <param name="runId">The run, which <c>cid show</c> is given to show the whole journal.</param>
    public static string RunDetails(IReadOnlyList<JournalEntry> entries, string runId)
    {
        var told = entries.Where(entry => !StaysLocal(entry)).GroupBy(entry => entry.Stage).OrderBy(stage => stage.Key).SelectMany(stage => stage).ToList();
        string End(int left) => $"\n{WholeJournal(runId, left)}\n\n</details>\n";
        var room = MostRunDetails - Math.Max(End(0).Length, End(told.Count).Length);

        var text = new StringBuilder(RunDetailsStart).Append("\n\n");
        var shown = 0;
        foreach (var entry in told)
        {
            var heading = shown > 0 && told[shown - 1].Stage == entry.Stage
                ? ""
                : $"{(shown > 0 ? "\n" : "")}**{(entry.Stage == StageId.Publish ? "Pull request" : entry.Stage.ToString())}**\n\n";
            var reference = entry.Ref is null ? "" : $" {entry.Ref}";
            var line = $"{heading}- *{entry.Kind.ToString().ToLowerInvariant()}{reference}:* {FirstSentence(entry.Text)}\n";
            if (text.Length + line.Length > room) break;
            text.Append(line);
            shown++;
        }

        return text.Append(End(told.Count - shown)).ToString();
    }

    /// <summary>The last sentence of the folded journal: that it shows first sentences, what it leaves out, and where all of it is.</summary>
    private static string WholeJournal(string runId, int left) =>
        "*Each entry stands here with its first sentence"
        + (left switch { 0 => "", 1 => ", and the last one is left out to keep this short", _ => $", and the last {left} are left out to keep this short" })
        + $". The whole journal is in `cid show {runId}` and in journal.jsonl in the folder of the run.*";

    /// <summary>The first sentence of a text, on one line: up to the first stop with a space after it.</summary>
    internal static string FirstSentence(string text)
    {
        var line = OneLine(text);
        var first = SentenceEnd().Match(line) is { Success: true } stop ? line[..(stop.Index + 1)] : line;
        if (first.Length <= MostFirstSentence) return first;
        var end = char.IsHighSurrogate(first[MostFirstSentence - 1]) ? MostFirstSentence - 1 : MostFirstSentence;
        return first[..end] + "…";
    }

    [GeneratedRegex(@"[.!?](?=\s)")]
    private static partial Regex SentenceEnd();

    private static void Section(StringBuilder text, string title, IReadOnlyList<string> items)
    {
        if (items.Count == 0) return;
        text.AppendLine($"### {title}").AppendLine();
        foreach (var item in items) text.AppendLine($"- {item}");
        text.AppendLine();
    }
}
