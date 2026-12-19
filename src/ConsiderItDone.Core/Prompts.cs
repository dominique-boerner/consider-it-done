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
    /// </summary>
    public string Fill(string name, params (string Key, object Value)[] values)
    {
        var lookup = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in values) lookup.TryAdd(key, value.ToString() ?? "");
        return Placeholder().Replace(Load(name), match => lookup.TryGetValue(match.Groups[1].Value, out var value) ? value : match.Value).Trim();
    }

    [GeneratedRegex(@"\{\{(\w+)\}\}")]
    private static partial Regex Placeholder();

    /// <summary>Every instruction there is, by the name of its file, in the order the pipeline uses them.</summary>
    public static IReadOnlyList<string> Names { get; } = ["analysis", "implementation", "mutation", "review", "review-previous", "fix", "review-fixes", "requests", "catch-up", "report"];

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

        if (analysis.Plan.Count > 0)
        {
            text.AppendLine("### Plan").AppendLine();
            for (var i = 0; i < analysis.Plan.Count; i++) text.AppendLine(Step(i, analysis.Plan[i]));
            text.AppendLine();
        }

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

    /// <summary>What the analyst would do, as it says it to the user: what it understood and the steps.</summary>
    public static string Plan(AnalysisResult analysis)
    {
        var text = new StringBuilder(analysis.Understanding.Trim());
        if (analysis.Plan.Count > 0) text.Append("\n\n");
        for (var i = 0; i < analysis.Plan.Count; i++) text.Append(Step(i, analysis.Plan[i])).Append('\n');
        if (analysis.Overlaps.Count > 0)
            text.Append("\nMeets other runs at work:\n").Append(string.Join("", analysis.Overlaps.Select(overlap => $"- {overlap.Trim()}\n")));
        return text.ToString().Trim();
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

    /// <summary>
    /// What an agent is told when its session is taken up again: its work stopped before it handed
    /// back its result, because the program that ran it ended or, for a run that failed, for the
    /// reason given.
    /// </summary>
    public static string Interrupted(string? reason) =>
        (reason is { Length: > 0 } why && why.Trim().Length > 0
            ? $"Your work stopped before it was done: the run failed here. The reason: {why.Trim()}"
            : "Your work stopped before you returned your result: the program that ran you ended.")
        + "\n\nThe run has been taken up again where it stopped. What you changed so far is still in the worktree, "
        + "uncommitted; `git status` and `git diff` show it. Go on from where you stopped, and return your result when you are done.";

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

    public static string Requests(IEnumerable<Finding> requests) =>
        string.Join("\n", requests.Select(request => $"- {request.Id}: {request.Detail.Trim().ReplaceLineEndings("\n  ")}"));

    public static string PlanFeedback(string feedback) =>
        "The user read your analysis and wants it changed:\n\n" + feedback.Trim()
        + "\n\nReturn the updated analysis. Return no questions unless this change opened one.";

    public static string Findings(IEnumerable<Finding> findings)
    {
        var text = new StringBuilder();
        foreach (var finding in findings)
        {
            text.Append($"- {finding.Id} [{finding.Severity}]");
            if (finding.Location.Length > 0) text.Append($" {finding.Location}");
            text.AppendLine($": {finding.Title}");
            text.AppendLine($"  {finding.Detail.ReplaceLineEndings("\n  ")}");
            if (BrokenRule(finding) is { Length: > 0 } rule) text.AppendLine($"  {rule}");
        }

        return text.ToString().TrimEnd();
    }

    public static string Finding(Finding finding)
    {
        var location = finding.Location.Length > 0 ? $" {finding.Location}" : "";
        var rule = BrokenRule(finding) is { Length: > 0 } broken ? $" {broken}" : "";
        return $"[{finding.Severity}]{location}: {finding.Title}. {finding.Detail}{rule}";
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
         + "question, a new wish, a matter of taste, and for a lesson that one of the rules there are already states."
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

    private static string OneLine(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    /// <summary>The journal as the reporter reads it.</summary>
    public static string Journal(IEnumerable<JournalEntry> entries)
    {
        var text = new StringBuilder();
        foreach (var entry in entries)
        {
            var reference = entry.Ref is null ? "" : $" ({entry.Ref})";
            text.AppendLine($"- {entry.Stage} / {entry.Kind}{reference}: {entry.Text.ReplaceLineEndings(" ")}");
        }

        return text.Length == 0 ? "(empty)" : text.ToString().TrimEnd();
    }

    /// <summary>The line the folded journal begins with in a pull request text; what follows it is not the report.</summary>
    public const string RunDetailsStart = "<details><summary>Details of the run</summary>";

    /// <summary>The journal as the end of a pull request text, folded away, grouped by stage.</summary>
    public static string RunDetails(IReadOnlyList<JournalEntry> entries)
    {
        var text = new StringBuilder(RunDetailsStart).AppendLine().AppendLine();
        foreach (var stage in entries.GroupBy(entry => entry.Stage).OrderBy(stage => stage.Key))
        {
            text.AppendLine($"**{(stage.Key == StageId.Publish ? "Pull request" : stage.Key.ToString())}**").AppendLine();
            foreach (var entry in stage)
            {
                var reference = entry.Ref is null ? "" : $" {entry.Ref}";
                text.AppendLine($"- *{entry.Kind.ToString().ToLowerInvariant()}{reference}:* {entry.Text.ReplaceLineEndings(" ")}");
            }

            text.AppendLine();
        }

        return text.Append("</details>").AppendLine().ToString();
    }

    private static void Section(StringBuilder text, string title, IReadOnlyList<string> items)
    {
        if (items.Count == 0) return;
        text.AppendLine($"### {title}").AppendLine();
        foreach (var item in items) text.AppendLine($"- {item}");
        text.AppendLine();
    }
}
