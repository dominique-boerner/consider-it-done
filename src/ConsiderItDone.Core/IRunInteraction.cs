namespace ConsiderItDone.Core;

public enum PlanChoice { Approve, Revise, Abort }

/// <param name="Feedback">What the user wants changed, with <see cref="PlanChoice.Revise"/>.</param>
public sealed record PlanDecision(PlanChoice Choice, string? Feedback = null);

public enum EscalationChoice
{
    /// <summary>Go on to the report with the findings open; the pull request will say so.</summary>
    Accept,
    /// <summary>Give the implementer one more round.</summary>
    AnotherRound,
    Abort,
}

public enum PublishChoice { Publish, KeepLocal }

/// <summary>Something an agent wants to do and needs leave for: a file to change, a command to run.</summary>
/// <param name="Subject">One line: the file, or what the command is for.</param>
/// <param name="Detail">What exactly: the command, or what is written.</param>
public sealed record ToolCall(string Tool, string Subject, string Detail);

/// <param name="Agent">"implementation", "review" and so on.</param>
/// <param name="ChangesTheWorktree">
/// A change of a file in the worktree of the run, which the user may allow for the rest of the run
/// at once: the agent works on a branch of its own. A command, or a file elsewhere, is asked each time.
/// </param>
public sealed record PermissionQuestion(StageId Stage, string Agent, string Tool, string Subject, string Detail, bool ChangesTheWorktree = false)
{
    /// <summary>The tools of Claude Code that change a file.</summary>
    public static bool ChangesAFile(string tool) => tool is "Edit" or "Write" or "MultiEdit" or "NotebookEdit";
}

/// <param name="Reason">With a refusal: what the user says about it. The agent is told.</param>
/// <param name="ForTheRun">With leave for a change of the worktree: every further one of the run is allowed unasked.</param>
public sealed record PermissionAnswer(bool Allowed, string Reason = "", bool ForTheRun = false);

/// <param name="Keep">Whether the lesson is kept as a rule of the repository.</param>
/// <param name="Text">The rule in the user's words, where they changed those of the proposal; empty keeps the proposal as it is.</param>
public sealed record RuleDecision(bool Keep, string Text = "");

/// <summary>
/// The points where a run needs its user. The TUI answers them at the terminal; another surface,
/// such as a Meerkat widget, answers them in its own way. The pipeline waits for each answer.
/// </summary>
public interface IRunInteraction
{
    /// <summary>The analyst has questions. Returns one answer per question, in the same order.</summary>
    Task<IReadOnlyList<string>> AnswerQuestionsAsync(IReadOnlyList<AnalysisQuestion> questions, CancellationToken ct);

    /// <summary>The analyst says what it would do. Nothing is implemented before the user approves.</summary>
    Task<PlanDecision> ReviewPlanAsync(AnalysisResult analysis, CancellationToken ct);

    /// <summary>The review rounds are used up and blocking findings remain.</summary>
    Task<EscalationChoice> ResolveEscalationAsync(IReadOnlyList<Finding> open, int rounds, CancellationToken ct);

    /// <summary>The pull request text is ready. Nothing is pushed before the user says so.</summary>
    Task<PublishChoice> ConfirmPublishAsync(PrDraft draft, CancellationToken ct);

    /// <summary>
    /// An agent wants to do something it needs leave for. Only asked where the user set runs to
    /// ask; each question is one for the user to answer, and no surface answers in their place.
    /// </summary>
    Task<PermissionAnswer> AllowAsync(PermissionQuestion question, CancellationToken ct);

    /// <summary>
    /// The user found a fault after the run had ended, and the implementer fixed it and found the
    /// lesson in it: a rule for the repository, which later runs follow and their review checks.
    /// Nothing is kept before the user says so, and they may change its words first.
    /// </summary>
    /// <param name="rule">The lesson as the implementer put it.</param>
    Task<RuleDecision> ConfirmRuleAsync(string rule, CancellationToken ct);
}
