using System.Text.Json;
using System.Text.Json.Serialization;

namespace ConsiderItDone.Core;

/// <summary>
/// What the runner on a developer's machine (<c>cid runner</c>) and the CID server say to each
/// other, over a connection the runner opens and keeps open. Each message is one text of JSON, as
/// <see cref="Json.Line"/> writes it, so that neither side depends on how the connection would
/// write an object.
/// </summary>
public static class RunnerProtocol
{
    /// <summary>The address of the hub on the server.</summary>
    public const string Path = "/runner";

    // What the runner says.
    /// <summary>Once connected, and whenever its repositories change: a <see cref="RunnerHello"/>.</summary>
    public const string Hello = "Hello";

    /// <summary>A run and how it gets on, whenever that changes: a <see cref="RunReport"/>.</summary>
    public const string Run = "Run";

    /// <summary>Entries of the conversation of a run the server watches: the run, the index of the first, and a list of <see cref="ChatEntry"/>.</summary>
    public const string Chat = "Chat";

    /// <summary>
    /// What the agents of a run the server watches wrote down on the way, all of it whenever it
    /// changed: the run and a list of <see cref="JournalEntry"/>. Their decisions, where they left
    /// the plan and what they left open are there, and not in the conversation.
    /// </summary>
    public const string Journal = "Journal";

    /// <summary>
    /// Runner to server, for a run that is watched: what the run changed against the commit it
    /// started from, as a <see cref="RunDiff"/>, whenever that changed since it was sent last.
    /// </summary>
    public const string Diff = "Diff";

    // What the server says.
    /// <summary>The tasks assigned to the developer of the runner, a list of <see cref="QueueTask"/>: it takes and starts them.</summary>
    public const string Assigned = "Assigned";

    /// <summary>Another runner of the same developer connected and took the place of this one, which stops.</summary>
    public const string Replaced = "Replaced";

    /// <summary>The id of a run whose conversation someone looks at: the runner sends it, and what is added to it.</summary>
    public const string Watch = "Watch";

    /// <summary>The answer to what a run asked, a <see cref="RunAnswer"/>; answered with what went wrong, or with nothing.</summary>
    public const string Answer = "Answer";

    /// <summary>Something to do with a run, a <see cref="RunCommand"/>; answered with what went wrong, or with nothing.</summary>
    public const string Command = "Command";

    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Json.Line);

    public static T? Read<T>(string json) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(json, Json.Line);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>What a runner says of itself when it connects.</summary>
public sealed class RunnerHello
{
    public string Machine { get; set; } = "";

    /// <summary>The version of cid on the machine.</summary>
    public string Version { get; set; } = "";

    /// <summary>The repositories the runner serves: the server shows its developer only these.</summary>
    public List<ServedRepository> Repositories { get; set; } = [];

    /// <summary>The runs the runner reports, by their ids: what the server knew beyond these is gone from the machine.</summary>
    public List<string> Runs { get; set; } = [];

    /// <summary>Whether the runner sends the diff of a run that is watched: one older than that does not, and the page says so.</summary>
    public bool Diffs { get; set; }
}

/// <summary>A repository on a developer's machine, as the server knows it.</summary>
public sealed class ServedRepository
{
    /// <summary>The name of its folder.</summary>
    public string Name { get; set; } = "";

    /// <summary>The address of its remote, made comparable with <see cref="Remotes.Normal"/>: what tasks of the queue are matched by.</summary>
    public string Remote { get; set; } = "";
}

/// <summary>A run on the machine and how it gets on.</summary>
public sealed class RunReport
{
    public RunState State { get; set; } = new();

    /// <summary>Whether the runner itself runs it, so that it can be answered and steered through the server; false for a run of a terminal or of Meerkat.</summary>
    public bool Hosted { get; set; }

    /// <summary>Whether it is at work in the runner at this moment.</summary>
    public bool Active { get; set; }

    /// <summary>Whether whatever worked on it is gone, so that it stands still until it is resumed. Only its machine can tell.</summary>
    public bool Interrupted { get; set; }

    /// <summary>What it waits for, with all that is needed to answer; null while it asks nothing.</summary>
    public RunPrompt? Prompt { get; set; }

    /// <summary>The repository it works in, by the name of its folder.</summary>
    public string Repository { get; set; } = "";

    /// <summary>What it came to, once it ended done: the server keeps it for its statistics. Null for every other run.</summary>
    public ReportedFigures? Figures { get; set; }
}

/// <summary>
/// The figures of a run that ended done, as <c>cid stats</c> counts them (<see cref="RunFigures"/>),
/// with the lines its change added and removed. Numbers only: nothing of the task or the code.
/// </summary>
public sealed class ReportedFigures
{
    public int Corrections { get; set; }
    public int Wishes { get; set; }

    /// <summary>Whether the run is left out of the share without a correction, as <see cref="RunFigures.IsLeftOut"/> says.</summary>
    public bool LeftOut { get; set; }

    public int PlanChanges { get; set; }
    public int ReviewRounds { get; set; }
    public int Blocking { get; set; }
    public int Minor { get; set; }
    public int FaultsTried { get; set; }
    public int FaultsNoticed { get; set; }

    /// <summary>Null in a run that does not keep them, which is not the same as none.</summary>
    public int? RetestSteps { get; set; }

    /// <summary>The lines of the change against the commit it began from; null where git could not tell any more.</summary>
    public int? LinesAdded { get; set; }
    public int? LinesRemoved { get; set; }

    public static ReportedFigures From(RunFigures figures, (int Added, int Removed)? lines) => new()
    {
        Corrections = figures.Corrections,
        Wishes = figures.Wishes,
        LeftOut = figures.IsLeftOut,
        PlanChanges = figures.PlanChanges,
        ReviewRounds = figures.ReviewRounds,
        Blocking = figures.Blocking,
        Minor = figures.Minor,
        FaultsTried = figures.FaultsTried,
        FaultsNoticed = figures.FaultsNoticed,
        RetestSteps = figures.RetestSteps,
        LinesAdded = lines?.Added,
        LinesRemoved = lines?.Removed,
    };
}

/// <summary>What a run asks its user.</summary>
public sealed class RunPrompt
{
    public const string Questions = "questions";
    public const string Plan = "plan";
    public const string Escalation = "escalation";
    public const string Publish = "publish";
    public const string Permission = "permission";
    public const string Rule = "rule";

    /// <summary>Names this one question: an answer to another is not taken.</summary>
    public string Id { get; set; } = "";

    /// <summary>One of the kinds above.</summary>
    public string Kind { get; set; } = "";

    /// <summary>
    /// What is asked: <see cref="QuestionsAsked"/>, an <see cref="AnalysisResult"/> with its plan,
    /// an <see cref="EscalationAsked"/>, a <see cref="PrDraft"/>, a <see cref="PermissionQuestion"/>
    /// or a <see cref="RuleAsked"/>.
    /// </summary>
    public JsonElement Payload { get; set; }

    public T? As<T>() where T : class
    {
        try
        {
            return Payload.Deserialize<T>(Json.Line);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

public sealed class QuestionsAsked
{
    public List<AnalysisQuestion> Questions { get; set; } = [];

    /// <summary>Who asks: "analyst" or "implementer".</summary>
    public string Asker { get; set; } = "";
}

public sealed class EscalationAsked
{
    public List<Finding> Open { get; set; } = [];
    public int Rounds { get; set; }
}

public sealed class RuleAsked
{
    public string Rule { get; set; } = "";
}

/// <summary>
/// The answer to a <see cref="RunPrompt"/>: a list of texts for questions, a <see cref="PlanDecision"/>,
/// an <see cref="EscalationChoice"/>, a <see cref="PublishChoice"/>, a <see cref="PermissionAnswer"/>
/// or a <see cref="RuleDecision"/>.
/// </summary>
public sealed class RunAnswer
{
    public string RunId { get; set; } = "";
    public string PromptId { get; set; } = "";
    public JsonElement Answer { get; set; }
}

/// <summary>Something the server asks the runner to do with a run.</summary>
public sealed class RunCommand
{
    /// <summary>Writes <see cref="Text"/> to the run: to the agent at work, or after its end as what is to be done next.</summary>
    public const string Say = "say";
    public const string Abort = "abort";

    /// <summary>Takes a run that was interrupted or failed up again where it stopped.</summary>
    public const string Resume = "resume";

    /// <summary>Starts the task of a run anew, as a run of its own.</summary>
    public const string Retry = "retry";

    /// <summary>Brings the pull request of a run up to date with what was merged since, resolving conflicts.</summary>
    public const string Update = "update";

    /// <summary>Pushes a run that was kept local and opens its pull request.</summary>
    public const string Publish = "publish";

    /// <summary>Lets a run that waits for the limit of the plan go on now.</summary>
    public const string Continue = "continue";

    public string RunId { get; set; } = "";
    public string Verb { get; set; } = "";
    public string? Text { get; set; }

    /// <summary>
    /// With <see cref="Say"/>: the images that come with the message. They are not in the command,
    /// which has to stay under what the hub takes: the runner fetches each from the server, by the
    /// name of the <see cref="Message"/> and its own, with its token.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<QueueImage>? Images { get; set; }

    /// <summary>The name under which the server holds the <see cref="Images"/> until the runner has answered.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; set; }
}
