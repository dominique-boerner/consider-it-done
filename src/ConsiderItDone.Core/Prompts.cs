using System.Text;

namespace ConsiderItDone.Core;

/// <summary>
/// The instructions of the agents. They ship inside the assembly; a file of the same name in
/// <c>.cid/prompts/</c> of the repository or in <c>prompts/</c> of the home folder replaces one.
/// </summary>
public sealed class Prompts(RunStore store, string repoRoot)
{
    public string Fill(string name, params (string Key, object Value)[] values)
    {
        var text = new StringBuilder(Load(name));
        foreach (var (key, value) in values) text.Replace("{{" + key + "}}", value.ToString());
        return text.ToString().Trim();
    }

    private string Load(string name)
    {
        string[] overrides =
        [
            Path.Combine(repoRoot, ".cid", "prompts", name + ".md"),
            Path.Combine(store.Home, "prompts", name + ".md"),
        ];
        foreach (var path in overrides)
        {
            if (File.Exists(path)) return File.ReadAllText(path);
        }

        using var stream = typeof(Prompts).Assembly.GetManifestResourceStream($"Prompts.{name}.md")
            ?? throw new InvalidOperationException($"There is no prompt named '{name}'.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}

/// <summary>The texts the pipeline builds itself from what the agents returned.</summary>
public static class Texts
{
    /// <summary>The requirements as agreed with the user: what the implementer and the reviewer both work from.</summary>
    public static string Requirements(
        string task,
        AnalysisResult analysis,
        IReadOnlyList<(string Question, string Answer)> clarifications,
        IReadOnlyList<AnalysisQuestion> unanswered)
    {
        var text = new StringBuilder();
        text.AppendLine("### Task, as the user wrote it").AppendLine().AppendLine(task.Trim()).AppendLine();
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

        text.AppendLine("### Plan").AppendLine();
        for (var i = 0; i < analysis.Plan.Count; i++) text.AppendLine($"{i + 1}. {analysis.Plan[i]}");
        text.AppendLine();

        Section(text, "Assumptions", analysis.Assumptions);
        Section(text, "Out of scope", analysis.OutOfScope);
        Section(
            text,
            "Not clarified (the implementer decides and records the decision)",
            unanswered.Select(q => q.Question).ToList());
        return text.ToString().TrimEnd() + "\n";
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
        }

        return text.ToString().TrimEnd();
    }

    public static string Finding(Finding finding)
    {
        var location = finding.Location.Length > 0 ? $" {finding.Location}" : "";
        return $"[{finding.Severity}]{location}: {finding.Title}. {finding.Detail}";
    }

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

    private static void Section(StringBuilder text, string title, IReadOnlyList<string> items)
    {
        if (items.Count == 0) return;
        text.AppendLine($"### {title}").AppendLine();
        foreach (var item in items) text.AppendLine($"- {item}");
        text.AppendLine();
    }
}
