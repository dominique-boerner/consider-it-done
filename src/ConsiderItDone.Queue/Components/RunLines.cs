using ConsiderItDone.Core;

namespace ConsiderItDone.Queue.Components;

/// <summary>Where a run is listed: at the top what needs its user, then what is at work, then what ended.</summary>
public enum RunGroup { NeedsYou, Working, Done }

/// <summary>How a run is put into words and pictures on the pages, as the page of Meerkat does it.</summary>
public static class RunLines
{
    // The glyphs of the font CidIcons, as CidIcons.codepoints.txt lists them.
    public const string Check = "\uE000", Cross = "\uE001", Dash = "\uE002", Wait = "\uE003", Flask = "\uE004", Review = "\uE005",
        PullRequest = "\uE006", Branch = "\uE007", Back = "\uE008", Send = "\uE009", History = "\uE00A", CheckCircle = "\uE00B",
        Search = "\uE00C", Code = "\uE00D", Doc = "\uE00E", Question = "\uE00F", Alert = "\uE010", Stop = "\uE011", Folder = "\uE012",
        ChevronRight = "\uE013", ChevronDown = "\uE014", Spinner = "\uE015", Dot = "\uE016", Ring = "\uE017", Warning = "\uE01A", Attach = "\uE01B";

    public static RunGroup Group(RunReport run) => run switch
    {
        { Prompt: not null } or { Interrupted: true } => RunGroup.NeedsYou,
        { State.Status: RunStatus.Failed or RunStatus.Interrupted } => RunGroup.NeedsYou,
        // Waits for the limit of the plan to start anew: it goes on by itself.
        { State: { Status: RunStatus.Waiting, Limit: not null } } => RunGroup.Working,
        { State.Status: RunStatus.Waiting } => RunGroup.NeedsYou,
        { State.Status: RunStatus.Running } => RunGroup.Working,
        _ => RunGroup.Done,
    };

    public static string Name(RunGroup group) => group switch
    {
        RunGroup.NeedsYou => "Needs you",
        RunGroup.Working => "Working",
        _ => "Done",
    };

    /// <summary>The key of the task of the queue a run works on; empty for a task written by hand.</summary>
    public static string Key(RunState state) => state.Queue?.Key ?? "";

    /// <summary>The first line of the task, without the heading mark and the key it may begin with.</summary>
    public static string Title(RunState state)
    {
        var line = state.Task.AsSpan().TrimStart();
        var end = line.IndexOfAny('\r', '\n');
        var title = (end < 0 ? line : line[..end]).TrimStart('#').Trim().ToString();
        if (Key(state) is { Length: > 0 } key && title.StartsWith(key + ":", StringComparison.OrdinalIgnoreCase)) title = title[(key.Length + 1)..].Trim();
        return title.Length > 0 ? title : state.Id;
    }

    /// <summary>The agent of the stage a run is at, as a name of its colour: analyst, implementer, mutation, reviewer, reporter.</summary>
    public static string Agent(StageId stage) => stage switch
    {
        StageId.Analysis => "analyst",
        StageId.Implementation => "implementer",
        StageId.Mutation => "mutation",
        StageId.Review => "reviewer",
        StageId.Report => "reporter",
        _ => "publisher",
    };

    public static string StageName(StageId stage) => stage == StageId.Publish ? "PR" : stage.ToString();

    private static string Asker(RunReport run) => run.State.Stages.Count == 0 || run.State.Current.Id == StageId.Analysis ? "Analyst" : "Implementer";

    /// <summary>The picture of a run in the list.</summary>
    public static string Icon(RunReport run) => run switch
    {
        { Prompt.Kind: RunPrompt.Plan } => Doc,
        { Prompt.Kind: RunPrompt.Publish } => PullRequest,
        { Prompt.Kind: RunPrompt.Escalation } => Review,
        { Prompt: not null } => Question,
        { Interrupted: true } or { State.Status: RunStatus.Interrupted } => Stop,
        { State.Status: RunStatus.Failed } => Alert,
        { State.Status: RunStatus.Waiting } => Wait,
        { State.Status: RunStatus.Running } => Spinner,
        { State.Status: RunStatus.Aborted } => Dash,
        { State.PrUrl: { Length: > 0 } } => PullRequest,
        _ => Check,
    };

    /// <summary>
    /// Where a run stands, as the list says it: the agent it is with, by the name of its colour and
    /// as it is called, and what that agent does or wants: "Implementer", "Question for you".
    /// An agent is named where the line begins with one; the rest is said without.
    /// </summary>
    public static (string Role, string Who, string What) Says(RunReport run)
    {
        var line = Line(run);
        var colon = line.IndexOf(": ", StringComparison.Ordinal);
        var who = colon > 0 ? line[..colon] : "";
        var role = who switch
        {
            "Analyst" => "analyst",
            "Implementer" => "implementer",
            "Mutation" => "mutation",
            "Reviewer" => "reviewer",
            "Reporter" => "reporter",
            _ => "",
        };
        return role.Length > 0 ? (role, who, line[(colon + 2)..]) : ("cid", "", line);
    }

    /// <summary>The agent that works a stage, as it is called; publishing is the reporter's last step.</summary>
    private static string Worker(StageId stage) => stage switch
    {
        StageId.Analysis => "Analyst",
        StageId.Implementation => "Implementer",
        StageId.Mutation => "Mutation",
        StageId.Review => "Reviewer",
        _ => "Reporter",
    };

    /// <summary>One line on where a run stands, in the words of the page of Meerkat.</summary>
    public static string Line(RunReport run)
    {
        var state = run.State;
        if (run.Prompt is { } prompt)
        {
            return prompt.Kind switch
            {
                RunPrompt.Questions => $"{Asker(run)}: Question for you",
                RunPrompt.Plan => "Analyst: Plan to approve",
                RunPrompt.Escalation => "Reviewer: Findings left open",
                RunPrompt.Publish => "Reporter: Ready to publish",
                RunPrompt.Permission => prompt.As<PermissionQuestion>() is { } leave ? $"{Capital(leave.Agent)}: Asks leave for {leave.Tool}" : "Asks leave for a step",
                RunPrompt.Rule => "Implementer: Proposes a rule",
                _ => "Waits for you",
            };
        }

        if (run.Interrupted || state.Status == RunStatus.Interrupted) return "Interrupted · can be resumed";
        if (state.Stages.Count == 0) return state.Status.ToString();
        var stage = state.Current;
        return state.Status switch
        {
            RunStatus.Failed => "Failed" + (FirstLine(state.Error) is { Length: > 0 } error ? $": {error}" : ""),
            RunStatus.Aborted => "Aborted",
            RunStatus.Done => PullRequestName(state.PrUrl) is { } pr ? $"Reporter: Done · {pr}" : "Reporter: Done · kept local",
            RunStatus.Waiting when state.Limit is { } limit => $"Waits for the usage limit · goes on at {limit.GoesOnAt.ToLocalTime():HH:mm}",
            RunStatus.Waiting => $"{StageName(stage.Id)}: waits at its terminal" + (stage.Detail is { Length: > 0 } what ? $" · {what}" : ""),
            // At work: the agent, and the step it is at as far as it said one.
            _ => $"{Worker(stage.Id)}: " + (stage.Activity.LastOrDefault(step => step.Trim().Length > 0)?.Trim() is { } step ? FirstLine(step)
                : stage.Detail is { Length: > 0 } detail ? detail
                : StageName(stage.Id) + (stage.Round > 1 ? $" ×{stage.Round}" : "")),
        };
    }

    /// <summary>"PR #53" for the address of a pull request, "MR !7" for a merge request; null where there is none.</summary>
    public static string? PullRequestName(string? url)
    {
        if (url is not { Length: > 0 }) return null;
        var number = url.TrimEnd('/')[(url.TrimEnd('/').LastIndexOf('/') + 1)..];
        if (!number.All(char.IsAsciiDigit) || number.Length == 0) return "Pull request";
        return url.Contains("/merge_requests/", StringComparison.Ordinal) ? $"MR !{number}" : $"PR #{number}";
    }

    /// <summary>An address that is safe to link to: http or https, and nothing else.</summary>
    public static string? Link(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var address) && (address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp) ? address.ToString() : null;

    /// <summary>Host and path of a clone address, without its scheme, its user and ".git".</summary>
    public static string From(string remote)
    {
        var from = remote.Trim();
        var scheme = from.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0) from = from[(scheme + 3)..];
        var user = from.IndexOf('@');
        if (user >= 0 && (from.IndexOf('/') is var slash && (slash < 0 || user < slash))) from = from[(user + 1)..];
        if (from.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) from = from[..^4];
        return from.TrimEnd('/');
    }

    /// <summary>How long ago, in a few letters: "now", "5m", "2h", "3d".</summary>
    public static string Ago(DateTimeOffset when, DateTimeOffset now)
    {
        var since = now - when;
        if (since < TimeSpan.FromMinutes(1)) return "now";
        if (since < TimeSpan.FromHours(1)) return $"{(int)since.TotalMinutes}m";
        if (since < TimeSpan.FromDays(1)) return $"{(int)since.TotalHours}h";
        return $"{(int)since.TotalDays}d";
    }

    /// <summary>A length of time as the head of a run shows it: "42s", "7m 05s", "1h 12m".</summary>
    public static string Lasted(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Max(seconds, 0));
        if (time < TimeSpan.FromMinutes(1)) return $"{time.Seconds}s";
        return time < TimeSpan.FromHours(1) ? $"{time.Minutes}m {time.Seconds:00}s" : $"{(int)time.TotalHours}h {time.Minutes:00}m";
    }

    public static string Capital(string word) => word.Length == 0 ? word : char.ToUpperInvariant(word[0]) + word[1..];

    private static string FirstLine(string? text)
    {
        var line = (text ?? "").Trim();
        var end = line.IndexOfAny(['\r', '\n']);
        line = end < 0 ? line : line[..end];
        return line.Length > 90 ? line[..89] + "…" : line;
    }
}
