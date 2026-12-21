using System.Globalization;
using System.Text.RegularExpressions;
using ConsiderItDone.Core;

namespace ConsiderItDone.Queue.Components;

/// <summary>One thing said in the conversation of a run, as the page shows it.</summary>
public abstract record TalkItem(DateTimeOffset Time);

/// <summary>What one agent said in one stretch of its work, and what it handed back at the end of it.</summary>
public sealed record AgentTalk(DateTimeOffset Time, string Agent) : TalkItem(Time)
{
    public List<string> Said { get; } = [];
    public string Result { get; set; } = "";
    public List<string> Captions { get; } = [];

    /// <summary>True for the bubble of the agent that works at this moment, with what it does: "Grep PluginAbilities".</summary>
    public bool Working { get; set; }
    public string Step { get; set; } = "";

    public string Name => Talk.NameOf(Agent);

    /// <summary>The name of the colour and the picture of the agent: analyst, implementer, mutation, reviewer, reporter.</summary>
    public string Role => Talk.RoleOf(Agent);

    /// <summary>What stands in the bubble: what the agent handed back, else the last thing it said.</summary>
    public string Text => Result.Length > 0 ? Result : Said.LastOrDefault() ?? "";

    /// <summary>What it said before that, folded away: it is on the way, not the point.</summary>
    public IReadOnlyList<string> Earlier => Result.Length > 0 ? Said : [.. Said.SkipLast(1)];

    /// <summary>A stretch of work ends with what the agent hands back; what it says after that is a new one.</summary>
    public bool TakesMore => Result.Length == 0;
}

/// <summary>A decision where it was taken: the user's at a card, or an agent's on its way, such as where it left the plan.</summary>
public sealed record DecisionTalk(DateTimeOffset Time, string Label, string Text, string? Agent) : TalkItem(Time)
{
    public bool Yours => Agent is null;
    public string Who => Agent is null ? "You" : Talk.NameOf(Agent);
}

/// <summary>Entries of one kind an agent wrote down one after the other, such as its assumptions: folded to a line.</summary>
public sealed record GroupTalk(DateTimeOffset Time, JournalKind Kind, StageId Stage) : TalkItem(Time)
{
    public List<string> Items { get; } = [];

    /// <summary>"3 assumptions of the implementer".</summary>
    public string Heading
    {
        get
        {
            var word = Kind == JournalKind.Assumption ? "assumption" : "note";
            var who = Talk.NameOf(Talk.AgentOf(Stage) ?? "");
            var of = Stage == StageId.Mutation ? " of mutation testing" : who.Length > 0 ? $" of the {who.ToLowerInvariant()}" : "";
            return $"{Items.Count} {word}{(Items.Count == 1 ? "" : "s")}{of}";
        }
    }
}

/// <summary>A finding of the review or of mutation testing, and what the implementer did about it.</summary>
public sealed class Found(string id, string text)
{
    public string Id { get; } = id;
    public string Text { get; } = text;

    /// <summary>"fixed", "not fixed", or nothing while nobody answered it.</summary>
    public string Outcome { get; set; } = "";
    public string Note { get; set; } = "";
}

/// <summary>What a round of the review or mutation testing found, folded to a line that counts it.</summary>
public sealed record FindingsTalk(DateTimeOffset Time, StageId Stage, string Round) : TalkItem(Time)
{
    public List<Found> Rows { get; } = [];

    /// <summary>"Review · 3 findings · 2 fixed · 1 not fixed".</summary>
    public string Heading
    {
        get
        {
            var what = Stage == StageId.Mutation
                ? $"Mutation testing · {Rows.Count} fault{(Rows.Count == 1 ? "" : "s")} the tests did not notice"
                : $"Review · {Rows.Count} finding{(Rows.Count == 1 ? "" : "s")}";
            var mended = Rows.Count(row => row.Outcome == "fixed");
            var rejected = Rows.Count(row => row.Outcome == "not fixed");
            return what + (mended > 0 ? $" · {mended} fixed" : "") + (rejected > 0 ? $" · {rejected} not fixed" : "");
        }
    }
}

/// <summary>A question an agent asked, once it was answered: the answer is the message after it.</summary>
public sealed record QuestionTalk(DateTimeOffset Time, string Agent, string Heading, string Question, string Why, IReadOnlyList<string> Options) : TalkItem(Time)
{
    public string Role => Talk.RoleOf(Agent);
}

/// <summary>What the user wrote or answered.</summary>
public sealed record YourTalk(DateTimeOffset Time, string Text) : TalkItem(Time)
{
    /// <summary>The names of the images that came with what was written.</summary>
    public IReadOnlyList<string> Images { get; init; } = [];
}

/// <summary>What the pipeline did by itself, such as pushing, or a step the user allowed or refused an agent.</summary>
public sealed record NoteTalk(DateTimeOffset Time, string Text) : TalkItem(Time);

/// <summary>How a run ended, on the last card of its conversation.</summary>
public sealed record Outcome(string Title, string Kind, DateTimeOffset? At, string Line, string Text, IReadOnlyList<string> LeftOpen)
{
    /// <summary>"LEFT OPEN · 3 FOLLOW-UPS".</summary>
    public string LeftHeading => $"LEFT OPEN · {LeftOpen.Count} FOLLOW-UP{(LeftOpen.Count == 1 ? "" : "S")}";
}

/// <summary>
/// The conversation of a run as the page of Meerkat builds it: what was said (chat.jsonl), and where
/// it happened what the agents wrote down on the way (journal.jsonl), such as their decisions and
/// where they left the plan. Kept in step with <c>Conversation</c> of the plugin.
/// </summary>
public static partial class Talk
{
    /// <summary>
    /// What an agent writes down and what it says of it come a moment apart: within this, an entry
    /// of the journal stands after what was said, as the reviewer's findings after its words.
    /// </summary>
    private static readonly TimeSpan Together = TimeSpan.FromSeconds(2);

    public static string NameOf(string agent) => agent switch
    {
        "analysis" => "Analyst",
        "implementation" or "fix" => "Implementer",
        "mutation" => "Mutation",
        "review" => "Reviewer",
        "review-failures" => "Reviewer of failure paths",
        "report" => "Reporter",
        _ => agent,
    };

    public static string RoleOf(string agent) => agent switch
    {
        "analysis" => "analyst",
        "implementation" or "fix" => "implementer",
        "mutation" => "mutation",
        "review" or "review-failures" => "reviewer",
        "report" => "reporter",
        _ => "cid",
    };

    /// <summary>The picture of an agent, by its role.</summary>
    public static string MarkOf(string role) => role switch
    {
        "analyst" => RunLines.Search,
        "implementer" => RunLines.Code,
        "mutation" => RunLines.Flask,
        "reviewer" => RunLines.Review,
        "reporter" => RunLines.Doc,
        _ => RunLines.Dot,
    };

    /// <summary>The agent that works a stage, by the name of its first call; null for publishing, which no agent does.</summary>
    public static string? AgentOf(StageId stage) => stage switch
    {
        StageId.Analysis => "analysis",
        StageId.Implementation => "implementation",
        StageId.Mutation => "mutation",
        StageId.Review => "review",
        StageId.Report => "report",
        _ => null,
    };

    /// <summary>
    /// The conversation of a run. <paramref name="working"/> is the agent at work at this moment, by
    /// the name of its call, with what it does; it gets the last bubble, or one of its own.
    /// </summary>
    public static List<TalkItem> Of(IReadOnlyList<ChatEntry> chat, IReadOnlyList<JournalEntry> journal, string? working = null, string step = "")
    {
        List<TalkItem> items = [];
        foreach (var entry in Merge(chat, Written(journal)))
        {
            if (entry is ChatEntry said) Add(items, said);
            else Add(items, (JournalEntry)entry);
        }

        if (working is not null)
        {
            if (items.LastOrDefault() is not AgentTalk last || last.Name != NameOf(working) || !last.TakesMore)
            {
                last = new AgentTalk(DateTimeOffset.UtcNow, working);
                items.Add(last);
            }

            last.Working = true;
            last.Step = step;
        }

        return items;
    }

    /// <summary>
    /// The entries of the journal that are not in the chat already: questions, answers and the user's
    /// decisions are said there, and what is left open stands on the last card.
    /// </summary>
    private static List<JournalEntry> Written(IReadOnlyList<JournalEntry> journal) =>
        [.. journal
            .Where(entry => entry.Kind is JournalKind.Decision or JournalKind.Deviation or JournalKind.Rejected or JournalKind.Fixed
                or JournalKind.Assumption or JournalKind.Finding or JournalKind.Note)
            // The analyst's decisions are part of the plan the user approved, and stand there.
            .Where(entry => !(entry.Kind == JournalKind.Decision && entry.Stage == StageId.Analysis))];

    /// <summary>The entries of the journal among what was said, each after what was said up to its time.</summary>
    private static List<object> Merge(IReadOnlyList<ChatEntry> chat, List<JournalEntry> written)
    {
        var merged = new List<object>(chat.Count + written.Count);
        var next = 0;
        foreach (var said in chat)
        {
            while (next < written.Count && written[next].Time + Together < said.Time) merged.Add(written[next++]);
            merged.Add(said);
        }

        merged.AddRange(written.Skip(next));
        return merged;
    }

    private static void Add(List<TalkItem> items, ChatEntry entry)
    {
        switch (entry.Kind)
        {
            case ChatKind.Said or ChatKind.Result:
                var agent = entry.Agent ?? AgentOf(entry.Stage) ?? "";
                if (items.LastOrDefault() is not AgentTalk message || message.Name != NameOf(agent) || !message.TakesMore)
                {
                    message = new AgentTalk(entry.Time, agent);
                    items.Add(message);
                }

                if (entry.Kind == ChatKind.Result) message.Result = entry.Text;
                else message.Said.Add(entry.Text);
                if (entry.Captions is { Count: > 0 } captions) message.Captions.AddRange(captions);
                break;
            case ChatKind.Question:
                var asker = entry.Agent ?? AgentOf(entry.Stage) ?? "analysis";
                var heading = entry.Text.StartsWith(Texts.RuleQuestion, StringComparison.Ordinal) ? "Question · a rule for this repository"
                    : asker is "implementation" or "fix" ? "Question · the code and the task disagree"
                    : $"Question of the {NameOf(asker).ToLowerInvariant()}";
                var parts = entry.Text.Split("\n\n", 2, StringSplitOptions.TrimEntries);
                items.Add(new QuestionTalk(entry.Time, asker, heading, parts[0], parts.Length > 1 ? parts[1] : "", entry.Options ?? []));
                break;
            case ChatKind.You:
                // The paths are those of the machine; the page says the names.
                items.Add(new YourTalk(entry.Time, entry.Text) { Images = [.. (entry.Images ?? []).Select(path => path.Replace('\\', '/')).Select(path => path[(path.LastIndexOf('/') + 1)..])] });
                break;
            case ChatKind.Permission or ChatKind.Decided when IsPermission(entry):
                // A step allowed or refused is part of the history of the run, as a line, and no decision.
                items.Add(new NoteTalk(entry.Time, entry.Text));
                break;
            case ChatKind.Decided:
                items.Add(new DecisionTalk(entry.Time, "DECISION", entry.Text, null));
                break;
            default:
                items.Add(new NoteTalk(entry.Time, entry.Text));
                break;
        }
    }

    private static bool IsPermission(ChatEntry entry) =>
        entry.Kind == ChatKind.Permission
        || entry.Kind == ChatKind.Decided
           && (entry.Text.StartsWith("Allowed the ", StringComparison.Ordinal) || entry.Text.StartsWith("Did not allow the ", StringComparison.Ordinal));

    private static void Add(List<TalkItem> items, JournalEntry entry)
    {
        var agent = AgentOf(entry.Stage) ?? "implementation";
        switch (entry.Kind)
        {
            case JournalKind.Decision:
                items.Add(new DecisionTalk(entry.Time, "DECISION", entry.Text, agent));
                break;
            case JournalKind.Deviation:
                items.Add(new DecisionTalk(entry.Time, "DEVIATION FROM THE PLAN", entry.Text, agent));
                break;
            case JournalKind.Rejected:
                Answer(items, entry, mended: false);
                items.Add(new DecisionTalk(entry.Time, entry.Ref is { } id ? $"FINDING {id} NOT FIXED" : "FINDING NOT FIXED", entry.Text, agent));
                break;
            case JournalKind.Fixed:
                Answer(items, entry, mended: true);
                break;
            case JournalKind.Finding:
                var round = RoundOf(entry.Stage, entry.Ref);
                if (items.LastOrDefault() is not FindingsTalk findings || findings.Stage != entry.Stage || findings.Round != round)
                {
                    findings = new FindingsTalk(entry.Time, entry.Stage, round);
                    items.Add(findings);
                }

                findings.Rows.Add(new Found(entry.Ref ?? "", entry.Text));
                break;
            default:
                if (items.LastOrDefault() is not GroupTalk group || group.Kind != entry.Kind || group.Stage != entry.Stage)
                {
                    group = new GroupTalk(entry.Time, entry.Kind, entry.Stage);
                    items.Add(group);
                }

                group.Items.Add(entry.Text);
                break;
        }
    }

    /// <summary>Marks a finding with what the implementer did about it, where it is in the conversation.</summary>
    private static void Answer(List<TalkItem> items, JournalEntry entry, bool mended)
    {
        if (entry.Ref is not { } id) return;
        foreach (var findings in items.OfType<FindingsTalk>().Reverse())
        {
            if (findings.Rows.LastOrDefault(row => row.Id == id) is not { } row) continue;
            (row.Outcome, row.Note) = (mended ? "fixed" : "not fixed", entry.Text);
            return;
        }
    }

    /// <summary>"R1" of "R1-2"; the faults of mutation testing are one group, whatever their number.</summary>
    private static string RoundOf(StageId stage, string? id)
    {
        if (stage == StageId.Mutation || id is null) return stage == StageId.Mutation ? "M" : "";
        var dash = id.IndexOf('-');
        return dash > 0 ? id[..dash] : id;
    }

    // ---- The head of a run ----------------------------------------------------------------------

    /// <summary>The name of a stage, how often it ran, and what it found in a word: "Implementation ×2", "Mutation ×2 · 5/10".</summary>
    public static string Caption(StageState stage)
    {
        var detail = stage.Detail ?? "";
        var count = "";
        if (stage.Id == StageId.Mutation && MissedFaults().Match(detail) is { Success: true } missed) count = $"{missed.Groups[1].Value}/{missed.Groups[2].Value}";
        else if (stage.Id == StageId.Review && Findings().Match(detail) is { Success: true } found) count = found.Groups[1].Value;
        return RunLines.StageName(stage.Id) + (stage.Round > 1 ? $" ×{stage.Round}" : "") + (count.Length > 0 ? $" · {count}" : "");
    }

    /// <summary>A length of time as the head of a run says it: "45s", "123m 08s".</summary>
    public static string Lasted(double seconds) => seconds switch
    {
        < 0.5 => "",
        < 60 => string.Create(CultureInfo.InvariantCulture, $"{seconds:0}s"),
        _ => $"{(int)(seconds / 60)}m {(int)(seconds % 60):00}s",
    };

    // ---- The last card ---------------------------------------------------------------------------

    /// <summary>How a run that is not at work ended, for the last card of its conversation; null while it works or waits.</summary>
    public static Outcome? OutcomeOf(RunReport run, IReadOnlyList<ChatEntry> chat, IReadOnlyList<JournalEntry> journal)
    {
        var state = run.State;
        if (run.Active || run.Prompt is not null) return null;
        var interrupted = run.Interrupted || state.Status == RunStatus.Interrupted;
        if (!interrupted && state.Status is RunStatus.Running or RunStatus.Waiting) return null;

        var (title, kind) = interrupted ? ("Interrupted", "warned")
            : state.Status switch
            {
                RunStatus.Done when state.IsAnswer => ("Answered", "good"),
                RunStatus.Done => ("Done", "good"),
                RunStatus.Aborted => ("Aborted", "quiet"),
                _ => ("Failed", "bad"),
            };

        var done = state.Status == RunStatus.Done && !interrupted;
        var pull = RunLines.PullRequestName(state.PrUrl);
        IReadOnlyList<string> open = done
            ? [.. journal.Where(entry => entry.Kind is JournalKind.Open or JournalKind.Rejected).Select(entry => entry.Text.Trim())]
            : [];

        List<string> facts = [];
        if (done)
        {
            facts.Add(pull is not null ? $"{pull} open" : state.IsAnswer ? "nothing changed" : "kept local");
            if (state.FilesChanged > 0) facts.Add($"{state.FilesChanged} file{(state.FilesChanged == 1 ? "" : "s")}");
            if (journal.Count(entry => entry.Kind == JournalKind.Deviation) is > 0 and var deviations) facts.Add($"{deviations} deviation{(deviations == 1 ? "" : "s")}");
            if (open.Count > 0) facts.Add($"{open.Count} left open");
        }

        var text = interrupted ? "Nothing works on this run any more. Resume takes it up where it stopped."
            : state.Status switch
            {
                RunStatus.Done when state.IsAnswer => "The answer is above. Write below to have something of it done.",
                RunStatus.Done => Summary(state, pull),
                RunStatus.Aborted => $"The run was aborted. Its branch {state.Branch} keeps what was committed.",
                _ => state.Error?.Trim() ?? "",
            };
        return new Outcome(title, kind, chat.LastOrDefault()?.Time, string.Join(" · ", facts), text, open);
    }

    /// <summary>What came out of a run that is done, in a sentence: what the checks found, and where the result is.</summary>
    private static string Summary(RunState state, string? pull)
    {
        List<string> parts = [];
        if (state.Stages.FirstOrDefault(stage => stage.Id == StageId.Mutation) is { Status: StageStatus.Done, Detail: { Length: > 0 } mutation }) parts.Add($"mutation testing: {mutation}");
        if (state.Stages.FirstOrDefault(stage => stage.Id == StageId.Review) is { Detail: { Length: > 0 } review }) parts.Add($"review: {review}");
        parts.Add(pull is null ? $"kept local on {state.Branch}"
            : pull.StartsWith("PR #", StringComparison.Ordinal) ? $"pull request {pull[3..]} is open"
            : pull.StartsWith("MR !", StringComparison.Ordinal) ? $"merge request {pull[3..]} is open"
            : "the pull request is open");
        var text = string.Join("; ", parts);
        return char.ToUpperInvariant(text[0]) + text[1..] + ".";
    }

    [GeneratedRegex(@"^(\d+) of (\d+) not noticed")]
    private static partial Regex MissedFaults();

    [GeneratedRegex(@"^(\d+) (?:blocking |minor )?findings?\b")]
    private static partial Regex Findings();
}
