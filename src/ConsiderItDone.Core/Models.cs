using System.Text.Json;
using System.Text.Json.Serialization;

namespace ConsiderItDone.Core;

/// <summary>The steps of a run, in their order. A run without mutation testing has no <see cref="Mutation"/>.</summary>
public enum StageId { Analysis, Implementation, Mutation, Review, Report, Publish }

public enum StageStatus { Pending, Running, Waiting, Done, Failed, Skipped }

/// <summary>
/// How a run stands. <see cref="Interrupted"/> is a run whose process ended while it worked, as when
/// Meerkat exits: it is taken up again where it stopped, as is one that <see cref="Failed"/>. One the
/// user <see cref="Aborted"/> stays ended.
/// </summary>
public enum RunStatus { Running, Waiting, Done, Failed, Aborted, Interrupted }

/// <summary>A run that waits for the limit of the user's plan to start anew, and goes on by itself then.</summary>
/// <param name="Window">"session" for the five hours, "week" for the seven days, "plan" where Claude Code did not say which.</param>
/// <param name="Since">When the agent ran into it.</param>
/// <param name="GoesOnAt">When the run goes on: a minute after the window starts anew, or a quarter of an hour on where nobody said when.</param>
public sealed record LimitPause(string Window, DateTimeOffset Since, DateTimeOffset GoesOnAt);

/// <summary>What a stage that waits for the user waits for: what is asked again when the run is taken up.</summary>
public enum AskKind
{
    /// <summary>Answers to the questions of the analyst or the implementer.</summary>
    Questions,
    /// <summary>Whether the plan of the analyst is approved.</summary>
    Plan,
    /// <summary>What to do with the findings that stay after the last review round.</summary>
    Escalation,
    /// <summary>Whether the branch is pushed and the pull request opened.</summary>
    Publish,
    /// <summary>Leave for something the agent at work wants to do.</summary>
    Permission,
    /// <summary>
    /// Whether the lesson in a fault the user found after the end is kept as a rule of the
    /// repository. The lessons not decided yet are in <c>lessons.json</c> of the run.
    /// </summary>
    Rule,
}

/// <summary>One step of the pipeline, as every surface (TUI, plugin) shows it.</summary>
public sealed class StageState
{
    public StageId Id { get; set; }
    public StageStatus Status { get; set; }

    /// <summary>While the stage waits for the user: what for. Null otherwise.</summary>
    public AskKind? Asking { get; set; }

    /// <summary>Time the stage has worked, without the time it waited for the user.</summary>
    public double Seconds { get; set; }

    /// <summary>Set while the stage works; the time since then is not yet in <see cref="Seconds"/>.</summary>
    public DateTimeOffset? ActiveSince { get; set; }

    /// <summary>How often the stage has run. Implementation and review count up in the review loop.</summary>
    public int Round { get; set; }

    /// <summary>One line on where the stage stands: "waiting for your answers", "2 blocking findings".</summary>
    public string? Detail { get; set; }

    /// <summary>The last things the agent did, oldest first. Replaced as a whole, never changed in place.</summary>
    public string[] Activity { get; set; } = [];

    [JsonIgnore]
    public double Elapsed => Seconds + (ActiveSince is { } since ? (DateTimeOffset.UtcNow - since).TotalSeconds : 0);
}

/// <summary>The state of a run. Written to <c>run.json</c> on every change, so other surfaces can follow it.</summary>
public sealed class RunState
{
    public string Id { get; set; } = "";
    public string Task { get; set; } = "";
    public string RepoPath { get; set; } = "";
    public string WorktreePath { get; set; } = "";
    public string Branch { get; set; } = "";

    /// <summary>The branch the run started from; empty when HEAD was detached.</summary>
    public string BaseBranch { get; set; } = "";
    public string BaseCommit { get; set; } = "";

    /// <summary>
    /// The names of the images the user handed over with the task, in <see cref="RunStore.AttachmentsDir"/>.
    /// Empty without images, and in runs older than this.
    /// </summary>
    public List<string> Attachments { get; set; } = [];

    public RunStatus Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public List<StageState> Stages { get; set; } = [];
    public string? Error { get; set; }
    public string? PrTitle { get; set; }
    public string? PrUrl { get; set; }
    public double CostUsd { get; set; }

    /// <summary>How many commits the run has made on its branch, the last of them, and how many files they change.</summary>
    public int Commits { get; set; }
    public string HeadCommit { get; set; } = "";
    public int FilesChanged { get; set; }

    /// <summary>The process that works the run. A run that is not finished and whose process is gone was interrupted.</summary>
    public int OwnerPid { get; set; }

    /// <summary>
    /// The session of the analyst. A run interrupted in its analysis goes on in it, where the analyst
    /// still knows what it read; null before the analysis, and in runs older than this.
    /// </summary>
    public string? AnalystSession { get; set; }

    /// <summary>
    /// The session of the implementer. What the user asks for after the end goes to it, where it
    /// still knows what it did; null before the implementation, and in runs older than this.
    /// </summary>
    public string? ImplementerSession { get; set; }

    /// <summary>
    /// Whether the prompt that began the implementation held the part on tests of a user interface, which
    /// asks the implementer to break lines by hand. False where a text of the user's own has no such part,
    /// and in runs older than this.
    /// </summary>
    public bool InterfacePartGiven { get; set; }

    /// <summary>The user let the agents change the files of the worktree without asking, for the rest of the run.</summary>
    public bool EditsAllowed { get; set; }

    /// <summary>What the analyst answered, where the task asked for an answer rather than a change; null otherwise.</summary>
    public string? Answer { get; set; }

    /// <summary>
    /// The task of the queue this run works, which is told how the run ended; null for every run
    /// that did not come from the queue, and in runs older than this.
    /// </summary>
    public QueueLink? Queue { get; set; }

    /// <summary>
    /// How many steps the pull request leaves for a person to try by hand, as the reporter last wrote
    /// it: what the agents could not try themselves. Null before the report, in a run that answered
    /// its task, and in runs older than this.
    /// </summary>
    public int? RetestSteps { get; set; }

    /// <summary>
    /// Where the run waits for the limit of the user's plan to start anew. It keeps this while it waits,
    /// also where the process that worked it ends meanwhile: whoever works it next, Meerkat or
    /// <c>cid resume</c>, takes it up by itself once the time has come. Null otherwise.
    /// </summary>
    public LimitPause? Limit { get; set; }

    /// <summary>A run that answered its task and changed nothing: nothing to review, report or publish.</summary>
    [JsonIgnore]
    public bool IsAnswer => Answer is { Length: > 0 } && Commits == 0;

    [JsonIgnore]
    public bool IsActive => Status is RunStatus.Running or RunStatus.Waiting;

    /// <summary>
    /// A run that can be taken up again where it stopped: one that was interrupted, and one that
    /// failed. What is done stays done, and what the user aborted stays ended.
    /// </summary>
    [JsonIgnore]
    public bool CanResume => Status == RunStatus.Failed || IsInterrupted();

    /// <summary>
    /// True for a run that was interrupted: its process ended while it worked, and said so, or it
    /// says it is at work while nobody works it any more, as after a crash.
    /// </summary>
    public bool IsInterrupted()
    {
        if (Status == RunStatus.Interrupted) return true;
        if (!IsActive || OwnerPid == 0 || OwnerPid == Environment.ProcessId) return false;
        try
        {
            using var owner = System.Diagnostics.Process.GetProcessById(OwnerPid);
            return owner.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    public StageState Stage(StageId id) => Stages.First(s => s.Id == id);

    /// <summary>The stage to show in detail: the one working or waiting, else the last one that did anything.</summary>
    [JsonIgnore]
    public StageState Current =>
        Stages.FirstOrDefault(s => s.Status is StageStatus.Running or StageStatus.Waiting)
        ?? Stages.LastOrDefault(s => s.Status != StageStatus.Pending)
        ?? Stages[0];
}

public enum JournalKind
{
    /// <summary>Something an agent took for granted because the requirements did not say.</summary>
    Assumption,
    /// <summary>A choice an agent made between alternatives.</summary>
    Decision,
    /// <summary>Where the implementation left the agreed plan, and why.</summary>
    Deviation,
    Question,
    Answer,
    /// <summary>Something the reviewer found.</summary>
    Finding,
    /// <summary>The implementer fixed a finding.</summary>
    Fixed,
    /// <summary>The implementer refused a finding, with a reason.</summary>
    Rejected,
    /// <summary>Something the user decided during the run.</summary>
    Human,
    /// <summary>What an agent could not do or left open.</summary>
    Open,
    Note,
    /// <summary>
    /// What the user wrote to the run after its end, where it fixed what the run did wrong or left
    /// out: told apart from a <see cref="Wish"/> by the implementer that worked it. Its ref is the
    /// request (U1, U2), its text the user's words.
    /// </summary>
    Correction,
    /// <summary>
    /// What the user wrote to the run after its end, where it asked for more than was agreed, or
    /// was a question that found nothing wrong: told apart from a <see cref="Correction"/> by the
    /// implementer that worked it. Its ref is the request, its text the user's words.
    /// </summary>
    Wish,
}

/// <summary>One line of <c>journal.jsonl</c>: what a human should know about how the result came to be.</summary>
public sealed class JournalEntry
{
    public DateTimeOffset Time { get; set; }
    public StageId Stage { get; set; }
    public JournalKind Kind { get; set; }
    public string Text { get; set; } = "";

    /// <summary>The finding an entry belongs to, where it has one.</summary>
    public string? Ref { get; set; }
}

public enum ChatKind
{
    /// <summary>What an agent says while it works.</summary>
    Said,
    /// <summary>What an agent hands back when its call ends, in words for the user.</summary>
    Result,
    /// <summary>What an agent asked the user, written once the user answered.</summary>
    Question,
    /// <summary>What the user wrote or answered.</summary>
    You,
    /// <summary>What the user decided at a card: approved the plan, gave another review round, kept the result local.</summary>
    Decided,
    /// <summary>What the user answered when an agent asked leave for a step: allowed or refused. A step of the run, not a decision.</summary>
    Permission,
    /// <summary>What the pipeline did by itself, such as pushing.</summary>
    Note,
}

/// <summary>
/// One line of <c>chat.jsonl</c>: the run as a conversation between its agents and its user.
/// The journal says how the result came to be; this is what was said on the way.
/// </summary>
public sealed class ChatEntry
{
    public DateTimeOffset Time { get; set; }
    public StageId Stage { get; set; }
    public ChatKind Kind { get; set; }

    /// <summary>The agent that speaks, by the name of its call ("analysis", "fix" and so on); null for the user and the pipeline.</summary>
    public string? Agent { get; set; }

    public string Text { get; set; } = "";

    /// <summary>With a question: the answers there were to choose from.</summary>
    public List<string>? Options { get; set; }

    /// <summary>
    /// The full paths of the images that came with what was said: with the task that opens the
    /// conversation, its images; with what the user wrote about a picture, that picture; with what
    /// the implementer handed back, the pictures it looked at since it last did.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Images { get; set; }

    /// <summary>For each of the <see cref="Images"/> of an agent, what it shows and what was checked on it.</summary>
    public List<string>? Captions { get; set; }
}

public static class Json
{
    public static readonly JsonSerializerOptions Indented = Create(indented: true);
    public static readonly JsonSerializerOptions Line = Create(indented: false);

    private static JsonSerializerOptions Create(bool indented) => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        WriteIndented = indented,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };
}

/// <summary>The user ended the run.</summary>
public sealed class RunAbortedException() : Exception("The run was aborted.");

/// <summary>The run cannot go on: an agent failed, git refused, a result was unusable.</summary>
public sealed class PipelineException(string message) : Exception(message);
