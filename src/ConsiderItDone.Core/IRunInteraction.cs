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
public sealed record PermissionQuestion(StageId Stage, string Agent, string Tool, string Subject, string Detail);

/// <param name="Reason">With a refusal: what the user says about it. The agent is told.</param>
public sealed record PermissionAnswer(bool Allowed, string Reason = "");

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
}
