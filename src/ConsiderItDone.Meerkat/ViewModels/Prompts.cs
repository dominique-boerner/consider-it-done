using ConsiderItDone.Core;

namespace ConsiderItDone.Meerkat.ViewModels;

// The points where a run needs its user, as the page shows them. Each one is answered once; the
// answer goes back to the pipeline, which has been waiting for it.

/// <summary>One of the answers the analyst suggests to a question.</summary>
public sealed class AnswerOption(string text, Action<string> pick) : Observable
{
    private bool _isPicked;

    public string Text { get; } = text;
    public Command Pick { get; } = new(() => pick(text));

    /// <summary>True for the option that is the answer right now.</summary>
    public bool IsPicked
    {
        get => _isPicked;
        set => Set(ref _isPicked, value);
    }
}

public sealed class QuestionItem : Observable
{
    private string _answer = "";
    private string _own = "";

    public QuestionItem(AnalysisQuestion question, Action changed)
    {
        Question = question.Question;
        Why = question.Why.Trim();
        Options = question.Options.Where(o => o.Trim().Length > 0).Distinct().Select(o => new AnswerOption(o, Pick)).ToList();
        Changed = changed;

        // The analyst puts its recommendation first. It is chosen, so that agreeing is one click;
        // nothing is answered before the user says so.
        if (Options.Count > 0) Pick(Options[0].Text);
    }

    /// <summary>An answer in the user's own words, which takes the place of any option.</summary>
    public string Own
    {
        get => _own;
        set
        {
            if (!Set(ref _own, value ?? "")) return;
            if (_own.Trim().Length > 0) Answer = _own;
            else if (Options.All(option => option.Text != Answer)) Answer = "";
        }
    }

    private void Pick(string text)
    {
        _own = "";
        Raise(nameof(Own));
        Answer = text;
    }

    public string Question { get; }
    public string Why { get; }
    public bool HasWhy => Why.Length > 0;
    public IReadOnlyList<AnswerOption> Options { get; }
    public bool HasOptions => Options.Count > 0;

    public string Answer
    {
        get => _answer;
        set
        {
            if (!Set(ref _answer, value ?? "")) return;
            foreach (var option in Options) option.IsPicked = option.Text == _answer;
            Changed?.Invoke();
        }
    }

    private Action? Changed { get; }
}

public sealed class QuestionsPrompt
{
    /// <param name="asker">Who asks: the analyst before anything is built, the implementer where the code and the task disagree.</param>
    public QuestionsPrompt(IReadOnlyList<AnalysisQuestion> questions, Action<IReadOnlyList<string>> answer, string asker = "analyst")
    {
        Asker = asker;
        Items = questions.Select(q => new QuestionItem(q, () => Submit?.Refresh())).ToList();
        Submit = new Command(
            () => answer(Items.Select(i => i.Answer.Trim()).ToList()),
            () => Items.All(i => i.Answer.Trim().Length > 0));
    }

    public string Asker { get; }
    public string Heading => Items.Count == 1 ? $"The {Asker} has a question" : $"The {Asker} has {Items.Count} questions";

    /// <summary>The line above the card: what kind of question it is, and that the run waits on it.</summary>
    public string Label => Asker == "implementer" ? "DEVIATION · BLOCKED" : "QUESTION · WAITS FOR YOU";

    /// <summary>One question is answered in the field below the conversation; several each get a field of their own.</summary>
    public bool HasSeveral => Items.Count > 1;
    public IReadOnlyList<QuestionItem> Items { get; }
    public Command Submit { get; }
}

public sealed class PlanPrompt : Observable
{
    private string _feedback = "";
    private bool _showsDetails;

    public PlanPrompt(AnalysisResult analysis, Action<PlanDecision> answer)
    {
        Blocker = analysis.Blocker.Trim();
        Understanding = analysis.Understanding.Trim();
        Decisions = analysis.Decisions;
        Plan = analysis.Plan.Select((step, i) => Texts.Step(i, step)).ToList();
        Acceptance = Texts.Criteria(analysis);
        Threats = Texts.Threats(analysis);
        Accessibility = Texts.Accessibility(analysis);
        HotPaths = Texts.HotPaths(analysis);
        Notes = analysis.Notes.Select((note, i) => Texts.Step(i, note)).ToList();
        Files = analysis.Files;
        ToggleDetails = new Command(() => ShowsDetails = !ShowsDetails);
        Assumptions = analysis.Assumptions;
        OutOfScope = analysis.OutOfScope;
        Patterns = analysis.Patterns;
        Structure = analysis.Structure;
        Overlaps = analysis.Overlaps;
        Unclear = analysis.Questions.Select(q => q.Question).ToList();
        Approve = new Command(() => answer(new PlanDecision(PlanChoice.Approve)));
        Revise = new Command(() => answer(new PlanDecision(PlanChoice.Revise, Feedback.Trim())), () => Feedback.Trim().Length > 0);
        Abort = new Command(() => answer(new PlanDecision(PlanChoice.Abort)));
    }

    /// <summary>Why the analyst would rather not go on, if it sees a reason.</summary>
    public string Blocker { get; }
    public bool HasBlocker => Blocker.Length > 0;
    public string Understanding { get; }

    /// <summary>The choices where another way was possible, each with the alternative.</summary>
    public IReadOnlyList<string> Decisions { get; }
    public bool HasDecisions => Decisions.Count > 0;
    public IReadOnlyList<string> Plan { get; }

    /// <summary>The analyst's notes for the implementer: how to go about each step. Folded away until the user opens them.</summary>
    public IReadOnlyList<string> Notes { get; }

    /// <summary>The files the analyst named for the implementer, shown with the notes.</summary>
    public IReadOnlyList<string> Files { get; }
    public bool HasDetails => Notes.Count > 0 || Files.Count > 0;
    public bool HasFiles => Files.Count > 0;

    /// <summary>"Details for the implementer · 9 notes, 4 files".</summary>
    public string DetailsHeading =>
        "Details for the implementer · " + string.Join(", ", new[] { (Notes.Count, "note"), (Files.Count, "file") }
            .Where(part => part.Item1 > 0)
            .Select(part => $"{part.Item1} {part.Item2}{(part.Item1 == 1 ? "" : "s")}"));

    /// <summary>The notes as one numbered list, as the page shows it.</summary>
    public string NotesText => string.Join('\n', Notes);

    public bool ShowsDetails
    {
        get => _showsDetails;
        private set
        {
            if (Set(ref _showsDetails, value)) Raise(nameof(DetailsArrow));
        }
    }

    public string DetailsArrow => ShowsDetails ? Icons.ChevronDown : Icons.ChevronRight;
    public Command ToggleDetails { get; }

    /// <summary>The requirements as criteria a test proves each: "A1. When …, then …".</summary>
    public IReadOnlyList<string> Acceptance { get; }
    public bool HasAcceptance => Acceptance.Count > 0;

    /// <summary>What someone from outside could do with the change: "T1. …, through …, against …. Protection: …. Test: …".</summary>
    public IReadOnlyList<string> Threats { get; }
    public bool HasThreats => Threats.Count > 0;

    /// <summary>The criteria of WCAG 2.1 AA the change affects, "W1. 1.4.3 Contrast: …", each with how it is checked.</summary>
    public IReadOnlyList<string> Accessibility { get; }

    public bool HasAccessibility => Accessibility.Count > 0;

    /// <summary>Code the change touches that runs often or on much data, "H1. …", each with how often or on how much.</summary>
    public IReadOnlyList<string> HotPaths { get; }

    public bool HasHotPaths => HotPaths.Count > 0;

    /// <summary>The steps as one numbered list, as the page shows it.</summary>
    public string PlanText => string.Join('\n', Plan);
    public IReadOnlyList<string> Assumptions { get; }
    public bool HasAssumptions => Assumptions.Count > 0;
    public IReadOnlyList<string> OutOfScope { get; }
    public bool HasOutOfScope => OutOfScope.Count > 0;

    /// <summary>The existing patterns the plan follows, and whether each still fits.</summary>
    public IReadOnlyList<string> Patterns { get; }
    public bool HasPatterns => Patterns.Count > 0;

    /// <summary>Where the plan extends code that has outgrown its place, and what the analyst proposes.</summary>
    public IReadOnlyList<string> Structure { get; }
    public bool HasStructure => Structure.Count > 0;

    /// <summary>Where the plan meets another run at work in the repository, and what follows for the order.</summary>
    public IReadOnlyList<string> Overlaps { get; }
    public bool HasOverlaps => Overlaps.Count > 0;
    public IReadOnlyList<string> Unclear { get; }
    public bool HasUnclear => Unclear.Count > 0;

    public string Feedback
    {
        get => _feedback;
        set
        {
            if (Set(ref _feedback, value ?? "")) Revise.Refresh();
        }
    }

    public Command Approve { get; }
    public Command Revise { get; }
    public Command Abort { get; }
}

public sealed class FindingRow(Finding finding)
{
    public string Id { get; } = finding.Id;
    public string Severity { get; } = finding.Severity;
    public bool IsBlocking { get; } = finding.IsBlocking;
    public string Title { get; } = finding.Title;
    public string Location { get; } = finding.Location;
    public string Detail { get; } = finding.Detail.Trim();

    /// <summary>"Breaks the rule: …", for a finding that names a rule of the repository or of the user; empty for any other.</summary>
    public string Rule { get; } = Texts.BrokenRule(finding);
    public bool HasRule => Rule.Length > 0;
}

public sealed class EscalationPrompt(IReadOnlyList<Finding> open, int rounds, Action<EscalationChoice> answer)
{
    public string Heading { get; } = $"Still blocking after {rounds} review round{(rounds == 1 ? "" : "s")}";
    public IReadOnlyList<FindingRow> Findings { get; } = open.Select(f => new FindingRow(f)).ToList();
    public Command AnotherRound { get; } = new(() => answer(EscalationChoice.AnotherRound));
    public Command Accept { get; } = new(() => answer(EscalationChoice.Accept));
    public Command Abort { get; } = new(() => answer(EscalationChoice.Abort));
}

/// <summary>
/// An agent wants to change a file or run a command and asks first. Each one is the user's to
/// answer. Only changes of the worktree can be allowed for the rest of the run at once: the agent
/// works on a branch of its own there, and a command can reach anything.
/// </summary>
public sealed class PermissionPrompt(PermissionQuestion question, Action<PermissionAnswer> answer) : Observable
{
    private string _reason = "";

    public string Heading { get; } = $"The {question.Agent} agent asks before it goes on";
    public string Tool { get; } = question.Tool;
    public string Subject { get; } = question.Subject;
    public string Detail { get; } = question.Detail.Trim();
    public bool HasDetail => Detail.Length > 0 && Detail != Subject;

    /// <summary>What the user says about a refusal. The agent is told, and the journal keeps it.</summary>
    public string Reason
    {
        get => _reason;
        set => Set(ref _reason, value ?? "");
    }

    public Command Allow { get; } = new(() => answer(new PermissionAnswer(true)));

    /// <summary>Whether this is a change of the worktree, which can be allowed for the rest of the run.</summary>
    public bool CanAllowEdits { get; } = question.ChangesTheWorktree;

    public Command AllowEdits { get; } = new(() => answer(new PermissionAnswer(true, ForTheRun: true)));
    public Command Deny => _deny ??= new Command(() => answer(new PermissionAnswer(false, Reason.Trim())));
    private Command? _deny;
}

public sealed class PublishPrompt(PrDraft draft, Action<PublishChoice> answer)
{
    public string Title { get; } = draft.Title;
    public Command Publish { get; } = new(() => answer(PublishChoice.Publish));
    public Command KeepLocal { get; } = new(() => answer(PublishChoice.KeepLocal));
}

/// <summary>
/// The implementer fixed what the user found after the run had ended, and proposes the lesson in it
/// as a rule for the repository. Nothing is kept before the user says so; they may change its words.
/// </summary>
public sealed class RulePrompt : Observable
{
    private string _text;

    public RulePrompt(string proposal, Action<RuleDecision> answer)
    {
        Proposal = proposal.Trim();
        _text = Proposal;
        Keep = new Command(() => answer(new RuleDecision(true, Text.Trim())), () => Text.Trim().Length > 0);
        Decline = new Command(() => answer(new RuleDecision(false)));
    }

    /// <summary>The lesson as the implementer put it.</summary>
    public string Proposal { get; }

    /// <summary>The rule as it would be kept: the proposal, until the user changes its words.</summary>
    public string Text
    {
        get => _text;
        set
        {
            if (Set(ref _text, value ?? "")) Keep.Refresh();
        }
    }

    public Command Keep { get; }
    public Command Decline { get; }
}
