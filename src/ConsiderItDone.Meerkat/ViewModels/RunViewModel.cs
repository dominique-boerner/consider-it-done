using System.Globalization;
using System.Text.RegularExpressions;
using ConsiderItDone.Core;

namespace ConsiderItDone.Meerkat.ViewModels;

public enum RunKind { Running, Waiting, Done, Failed, Aborted, Interrupted }

/// <summary>What the circle of a stage in the line of stages shows.</summary>
public enum StageMark { None, Check, Cross, Dash, Wait, Flask, Bubble, Pull, Search, Code, Doc, Dot, Question, Alert, Stop }

/// <summary>One step of the pipeline in the line of stages: a circle, a caption and the time it took.</summary>
public sealed partial class StageRow : Observable
{
    private readonly StageId _id;
    private StageStatus _status;
    private string _caption;
    private string _duration = "";
    private string _detail = "";
    private bool _touched;
    private bool _nextTouched;
    private int _left;
    private StageMark _mark;

    public StageRow(StageId id)
    {
        _id = id;
        Name = id == StageId.Publish ? "PR" : id.ToString();
        _caption = Name;
        IsFirst = id == StageId.Analysis;
        IsLast = id == StageId.Publish;
    }

    public string Name { get; }

    /// <summary>The name, how often the stage ran, and what it found in a word: "Implementation ×2", "Mutation · 3/10".</summary>
    public string Caption => _caption;

    /// <summary>True for the first and the last stage, which the line does not lead into or out of.</summary>
    public bool IsFirst { get; }
    public bool IsLast { get; }

    public string Duration => _duration;

    /// <summary>One line on where the stage stands, as the pipeline says it: "3 of 10 not noticed"; of a pull request its number.</summary>
    public string Detail => _detail;

    /// <summary>What the line of stages says of a stage on a look: what it found, and the time it took.</summary>
    public string Tip => string.Join(" · ", new[] { _detail, _duration }.Where(part => part.Length > 0)) is { Length: > 0 } tip ? tip : Name;

    public StageMark Mark => _mark;

    /// <summary>
    /// What the stage shows in the line at the head of the conversation: done is checked, the stage at
    /// work shows its agent, one that waits a question mark, and what is ahead nothing.
    /// </summary>
    public StageMark LineMark => _status switch
    {
        StageStatus.Done => StageMark.Check,
        StageStatus.Skipped => StageMark.Dash,
        StageStatus.Failed => StageMark.Cross,
        StageStatus.Waiting => StageMark.Question,
        StageStatus.Running => _id switch
        {
            StageId.Analysis => StageMark.Search,
            StageId.Implementation => StageMark.Code,
            StageId.Mutation => StageMark.Flask,
            StageId.Review => StageMark.Bubble,
            StageId.Report => StageMark.Doc,
            _ => StageMark.Pull,
        },
        _ => StageMark.None,
    };

    public bool HasLineMark => LineMark != StageMark.None;
    public bool IsPassed => _status is StageStatus.Done or StageStatus.Skipped;

    public bool IsDone => _status == StageStatus.Done;
    public bool IsRunning => _status == StageStatus.Running;
    public bool IsWaiting => _status == StageStatus.Waiting;
    public bool IsFailed => _status == StageStatus.Failed;
    public bool IsSkipped => _status == StageStatus.Skipped;

    /// <summary>The stage the run is at.</summary>
    public bool IsCurrent => _status is StageStatus.Running or StageStatus.Waiting;

    /// <summary>False for a stage the run has not reached yet, which is shown pale.</summary>
    public bool IsTouched => _touched;
    public bool IsAhead => !IsTouched;

    /// <summary>Whether the run got to the stage after this one, so that the line between the two is drawn as gone.</summary>
    public bool IsNextTouched
    {
        get => _nextTouched;
        set => Set(ref _nextTouched, value);
    }

    /// <summary>
    /// Done, and it left something to look at: faults the tests still miss, which is checked now, or
    /// findings of the review that are left open, which can wait. Either takes the place of the check mark.
    /// </summary>
    public bool IsWarned => IsWaiting || (IsDone && _id == StageId.Mutation && _left > 0);
    public bool IsNoted => IsDone && _id == StageId.Review && _left > 0;
    public bool IsGood => IsDone && !IsWarned && !IsNoted;

    public void Update(StageState stage, bool frozen)
    {
        // A run nobody works any more shows no stage as running.
        var stuck = frozen && stage.Status is StageStatus.Running or StageStatus.Waiting;
        var status = stuck ? StageStatus.Failed : stage.Status;
        var detail = stuck ? "interrupted" : stage.Detail ?? "";
        var (count, left) = Tally(_id, detail);
        var caption = Name + (stage.Round > 1 ? $" ×{stage.Round}" : "") + (count.Length > 0 ? $" · {count}" : "");
        left = status == StageStatus.Done ? left : 0;

        // Of the address of a pull request its number is enough.
        detail = PullRequestNumber().IsMatch(detail) ? PullRequests.Reference(detail) ?? detail : detail;
        var duration = Durations.Text(frozen ? stage.Seconds : stage.Elapsed);
        var mark = status switch
        {
            StageStatus.Done when _id == StageId.Mutation && left > 0 => StageMark.Flask,
            StageStatus.Done when _id == StageId.Review && left > 0 => StageMark.Bubble,
            StageStatus.Done when _id == StageId.Publish => StageMark.Pull,
            StageStatus.Done => StageMark.Check,
            StageStatus.Waiting => StageMark.Wait,
            StageStatus.Failed => StageMark.Cross,
            StageStatus.Skipped => StageMark.Dash,
            _ => StageMark.None,
        };

        if ((status, caption, duration, detail, stage.Round > 0, left, mark) == (_status, _caption, _duration, _detail, _touched, _left, _mark)) return;
        (_status, _caption, _duration, _detail, _touched, _left, _mark) = (status, caption, duration, detail, stage.Round > 0, left, mark);
        Raise(
            nameof(Caption), nameof(Duration), nameof(Detail), nameof(Tip), nameof(Mark), nameof(IsDone), nameof(IsRunning), nameof(IsWaiting), nameof(IsFailed),
            nameof(IsSkipped), nameof(IsCurrent), nameof(IsTouched), nameof(IsAhead), nameof(IsWarned), nameof(IsNoted), nameof(IsGood),
            nameof(LineMark), nameof(HasLineMark), nameof(IsPassed));
    }

    /// <summary>
    /// What a stage found, in a word for its caption, and how much of it still wants a look: the
    /// faults the tests missed less those they notice since the fix, or the findings of the review.
    /// </summary>
    private static (string Count, int Left) Tally(StageId id, string detail)
    {
        if (id == StageId.Mutation && MissedFaults().Match(detail) is { Success: true } missed)
        {
            var survived = int.Parse(missed.Groups[1].Value, CultureInfo.InvariantCulture);
            var noticed = NoticedSinceTheFix().Match(detail) is { Success: true } again ? int.Parse(again.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
            return ($"{survived}/{missed.Groups[2].Value}", Math.Max(survived - noticed, 0));
        }

        if (id == StageId.Review && Findings().Match(detail) is { Success: true } found)
            return (found.Groups[1].Value, int.Parse(found.Groups[1].Value, CultureInfo.InvariantCulture));

        return ("", 0);
    }

    [GeneratedRegex(@"^https?://\S+/(?:pull|merge_requests)/(\d+)/?$")]
    private static partial Regex PullRequestNumber();

    [GeneratedRegex(@"^(\d+) of (\d+) not noticed")]
    private static partial Regex MissedFaults();

    [GeneratedRegex(@"tried again: (\d+) of \d+ noticed now")]
    private static partial Regex NoticedSinceTheFix();

    [GeneratedRegex(@"^(\d+) (?:blocking |minor )?findings?\b")]
    private static partial Regex Findings();
}

public static class Durations
{
    public static string Text(double seconds) => seconds switch
    {
        < 0.5 => "",
        < 60 => string.Create(CultureInfo.InvariantCulture, $"{seconds:0}s"),
        _ => $"{(int)(seconds / 60)}m {(int)(seconds % 60):00}s",
    };

    /// <summary>The same at a glance, for the list: "45s", "11m", "1h 05m".</summary>
    public static string Short(double seconds) => seconds switch
    {
        < 0.5 => "",
        < 60 => string.Create(CultureInfo.InvariantCulture, $"{seconds:0}s"),
        < 3600 => $"{(int)(seconds / 60)}m",
        _ => $"{(int)(seconds / 3600)}h {(int)(seconds % 3600 / 60):00}m",
    };

    /// <summary>When something was said, as a chat list says it: "14:32" today, then "Yesterday", the day of the week, the date.</summary>
    public static string When(DateTimeOffset time, DateTimeOffset now)
    {
        var day = time.ToLocalTime();
        var today = now.ToLocalTime().Date;
        if (day.Date == today) return day.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (day.Date == today.AddDays(-1)) return "Yesterday";
        return day.Date > today.AddDays(-7)
            ? day.ToString("ddd", CultureInfo.InvariantCulture)
            : day.ToString("d MMM", CultureInfo.InvariantCulture);
    }
}

/// <summary>Something the agent at work did, split so that the tool stands in a column of its own.</summary>
public sealed record ActivityRow(string Tool, string Subject, bool IsLatest)
{
    /// <summary>A sentence of the agent, or a step of the pipeline: what the calls below it belong to.</summary>
    public bool IsSaid => Tool.Length == 0;

    public bool IsCall => !IsSaid;

    private static readonly HashSet<string> Tools =
    [
        "Read", "Grep", "Glob", "Edit", "Write", "Bash", "PowerShell", "MultiEdit", "NotebookEdit",
        "Task", "Agent", "WebFetch", "WebSearch", "TodoWrite", "Skill", "ToolSearch",
    ];

    public static ActivityRow From(string line, bool isLatest)
    {
        var space = line.IndexOf(' ');
        var first = space < 0 ? line : line[..space];
        return Tools.Contains(first)
            ? new ActivityRow(first, space < 0 ? "" : line[(space + 1)..], isLatest)
            : new ActivityRow("", line, isLatest);
    }
}

/// <summary>Something left open after a run, with the way to have it done.</summary>
public sealed class OpenPoint(string text, Command act)
{
    public string Text { get; } = text;
    public Command Act { get; } = act;
}

/// <summary>A run as the page shows it: a row in the list and, when chosen, its result, what needs a look, and how it got there.</summary>
public sealed partial class RunViewModel : Observable
{
    private readonly RunStore _store;
    private RunState _state;
    private RunKind _kind;
    private bool _hosted;
    private string _statusText = "";
    private string _statusLabel = "";
    private string _totalDuration = "";
    private string _message = "";
    private bool _messageIsBad;
    private IReadOnlyList<ActivityRow> _activity = [];
    private string[] _activityLines = [];
    private object? _prompt;
    private IReadOnlyList<OpenPoint> _leftOpen = [];
    private int _deviations;
    private ChatFilter _filter;
    private string _chip = "";
    private string _prTitle = "";
    private string _prBody = "";
    private string _prUrl = "";
    private string _cost = "";
    private bool _publishing;
    private bool _abortAsked;
    private bool _selected;
    private bool _namesRepository;
    private string _publishError = "";
    private (DateTime Journal, DateTime Pr) _loaded;
    private readonly Action<RunViewModel, string, IReadOnlyList<string>?>? _say;
    private string _draft = "";
    private readonly Action<RunViewModel, string?, IReadOnlyList<string>?>? _startFrom;
    private (long Chat, long Journal, bool FromJournal)? _chatLoaded;
    private DateTimeOffset? _lastSaid;
    private string _outcomeMeta = "";
    private string _outcomeText = "";
    private bool _unseen;
    private Row _row = Row.Empty;
    private (long Length, ChatEntry? Entry) _tail = (-1, null);
    private (DateTime Stamp, int Count) _open;
    private readonly Action<RunViewModel>? _resume;
    private bool _resuming;
    private readonly Action<RunViewModel>? _catchUp;
    private bool _catchingUp;
    private bool _conflicts;

    /// <param name="startFrom">
    /// Starts a new run in the repository of this one, with the task and the images given: to retry
    /// it, with its own task where none is given and its images, or for what it left open, without them.
    /// </param>
    /// <param name="say">Takes what the user writes to the run; null where nobody can.</param>
    /// <param name="resume">Takes the run up again where it stopped, where it was interrupted or failed; null where nobody can.</param>
    /// <param name="catchUp">Brings its open pull request up to date, where that has conflicts; null where nobody can.</param>
    public RunViewModel(
        RunState state, RunStore store, Action<RunViewModel> select, Action<RunViewModel> abort, Action<RunViewModel> publish, Action<Uri> openUrl,
        Action<RunViewModel, string?, IReadOnlyList<string>?>? startFrom = null, Action? newRun = null, Action<RunViewModel, string, IReadOnlyList<string>?>? say = null,
        Action<RunViewModel>? resume = null, Action<RunViewModel>? catchUp = null, Action<RunViewModel>? continueNow = null)
    {
        _say = say;
        _startFrom = startFrom;
        _resume = resume;
        _catchUp = catchUp;
        CatchUp = new Command(
            () =>
            {
                if (CanCatchUp) _catchUp!(this);
            },
            () => CanCatchUp);
        Send = new Command(SendDraft, () => CanSend);
        Retry = new Command(() => startFrom?.Invoke(this, null, store.Attachments(state)), () => CanRetry);
        Resume = new Command(
            () =>
            {
                if (CanResume) _resume!(this);
            },
            () => CanResume);
        ContinueNow = new Command(
            () =>
            {
                if (CanContinueNow) continueNow!(this);
            },
            () => CanContinueNow && continueNow is not null);
        NewRun = new Command(() => newRun?.Invoke());
        ShowAll = new Command(() => Filter = ChatFilter.All);
        ShowDecisions = new Command(() => Filter = ChatFilter.Decisions);
        ShowOpen = new Command(() => Filter = ChatFilter.Open);
        _store = store;
        _state = state;
        Id = state.Id;
        Task = state.Task;
        var firstLine = state.Task.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        Title = firstLine.TrimStart('#', ' ');
        Repository = Path.GetFileName(state.RepoPath.TrimEnd('\\', '/'));
        Branch = state.Branch;
        Where = $"{Repository} · {state.Branch}";
        // The stages of this run, which are not those of every run: one without mutation testing has no such stage.
        Stages = state.Stages.Select(stage => new StageRow(stage.Id)).ToList();
        Select = new Command(() => select(this));

        // Aborting throws work away, so it is asked for and then confirmed.
        AskAbort = new Command(() => IsAbortAsked = true, () => CanAbort);
        KeepGoing = new Command(() => IsAbortAsked = false);
        Abort = new Command(
            () =>
            {
                IsAbortAsked = false;
                abort(this);
            },
            () => CanAbort);
        Publish = new Command(() => publish(this), () => CanPublish);
        OpenPr = new Command(() =>
        {
            if (Uri.TryCreate(PrUrl, UriKind.Absolute, out var url)) openUrl(url);
        });
    }

    public string Id { get; }
    public string Task { get; }
    public string Title { get; }
    public string Repository { get; }
    public string Branch { get; }
    public string Where { get; }
    public IReadOnlyList<StageRow> Stages { get; }
    public RunState State => _state;

    /// <summary>
    /// The line of stages at the head of the conversation, in places for all six: a run without
    /// mutation testing has five, and its last place stays empty.
    /// </summary>
    public IReadOnlyList<StageRow?> Line => _line ??= Stages.Cast<StageRow?>().Concat(Enumerable.Repeat<StageRow?>(null, Math.Max(6 - Stages.Count, 0))).ToArray();

    private IReadOnlyList<StageRow?>? _line;

    /// <summary>The run as a conversation between its agents and its user. Only read for the run in view.</summary>
    public Conversation Conversation { get; } = new();

    /// <summary>What the user is writing to the run.</summary>
    public string Draft
    {
        get => _draft;
        set
        {
            if (Set(ref _draft, value)) Send.Refresh();
        }
    }

    /// <summary>
    /// Whether the user can write to the run: to one this Meerkat works, whose agent reads it or whose
    /// question it answers, or to one that is done, which takes it up again.
    /// </summary>
    public bool CanSay => _say is not null && (IsActive ? _hosted : Kind == RunKind.Done);

    public bool ShowsInput => CanSay;
    public Command Send { get; }

    /// <summary>What the field says before anything is written: what writing does at this moment.</summary>
    public string Placeholder => Prompt switch
    {
        QuestionsPrompt => "Or write your own answer …",
        PlanPrompt => "Or say what should be different in the plan …",
        PermissionPrompt => "Or say why not; the agent is told …",
        EscalationPrompt => "Or say what to do about the findings …",
        PublishPrompt => "Or ask for a change before anything is pushed …",
        RulePrompt => "What you write now is done once you have decided on the rule …",
        _ when IsActive => "Message or hint for the agent at work …",
        _ => "Ask something or ask for a change …",
    };

    /// <summary>
    /// What the conversation shows: all of it, only the decisions in it, or what is left open, which
    /// stands on its last card. The conversation is the history of the run: there is no other view of it.
    /// </summary>
    public ChatFilter Filter
    {
        get => _filter;
        private set
        {
            if (!Set(ref _filter, value)) return;
            Conversation.Show(value);
            Raise(nameof(IsAllChosen), nameof(IsDecisionsChosen), nameof(IsOpenChosen), nameof(ShowsOutcome));
        }
    }

    public bool IsAllChosen => Filter == ChatFilter.All;
    public bool IsDecisionsChosen => Filter == ChatFilter.Decisions;
    public bool IsOpenChosen => Filter == ChatFilter.Open;
    public Command ShowAll { get; }
    public Command ShowDecisions { get; }
    public Command ShowOpen { get; }

    public string AllLabel => $"All · {Conversation.Items.Count}";
    public string DecisionsLabel => $"Decisions · {Conversation.Decisions}";
    public string OpenLabel => $"Open · {LeftOpen.Count} follow-up{(LeftOpen.Count == 1 ? "" : "s")}";
    public bool HasDecisions => Conversation.Decisions > 0;

    /// <summary>What is left open counts once the run ended: until then the agents may still see to it.</summary>
    public bool HasOpen => IsEnded && LeftOpen.Count > 0;

    public bool HasFilters => HasDecisions || HasOpen;

    /// <summary>The last card of the conversation, once the run ended: how, and what there is to do with it.</summary>
    public bool HasOutcome => IsEnded;

    /// <summary>The last card, but not among the decisions alone.</summary>
    public bool ShowsOutcome => HasOutcome && Filter != ChatFilter.Decisions;

    /// <summary>What is left open after this run: open points, and findings the implementer did not fix.</summary>
    public IReadOnlyList<OpenPoint> LeftOpen
    {
        get => _leftOpen;
        private set
        {
            if (Set(ref _leftOpen, value)) Raise(nameof(HasLeftOpen), nameof(LeftOpenHeading), nameof(OpenLabel), nameof(HasOpen), nameof(HasFilters));
        }
    }

    public bool HasLeftOpen => LeftOpen.Count > 0;
    public string LeftOpenHeading => $"LEFT OPEN · {LeftOpen.Count} FOLLOW-UP{(LeftOpen.Count == 1 ? "" : "S")}";

    /// <summary>
    /// What a point left open leads to: a run that is done does it in a round of its own, one that
    /// did not get there starts a new run for it.
    /// </summary>
    public string OpenActLabel => CanSay ? "Do it" : "Start a run";

    public string OutcomeTitle => Kind switch
    {
        RunKind.Done when _state.IsAnswer => "Answered",
        RunKind.Done when ShowsConflicts => "Conflicts",
        RunKind.Done => "Done",
        RunKind.Aborted => "Aborted",
        RunKind.Interrupted => "Interrupted",
        _ => "Failed",
    };

    public string OutcomeTime => _lastSaid?.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture) ?? "";

    /// <summary>"PR #1 open · 7 files · 2 deviations".</summary>
    public string OutcomeMeta
    {
        get => _outcomeMeta;
        private set
        {
            if (Set(ref _outcomeMeta, value)) Raise(nameof(OutcomeLine));
        }
    }

    /// <summary>When it ended and what came of it, in one line beside the word for how it ended.</summary>
    public string OutcomeLine => string.Join(" · ", new[] { OutcomeTime, OutcomeMeta }.Where(part => part.Length > 0));

    public string OutcomeText
    {
        get => _outcomeText;
        private set => Set(ref _outcomeText, value);
    }

    private void SendDraft()
    {
        var text = Draft.Trim();
        if (text.Length == 0 || !CanSay) return;
        var pictures = Replying.Select(picture => picture.Path).ToList();
        Draft = "";
        Replying.Clear();
        Raise(nameof(IsReplying));
        _say!(this, text, pictures.Count > 0 ? pictures : null);
    }

    /// <summary>The pictures of the run what the user writes next is about: they go along with it.</summary>
    public System.Collections.ObjectModel.ObservableCollection<ImageFile> Replying { get; } = [];

    public bool IsReplying => Replying.Count > 0;

    /// <summary>Takes a picture an agent looked at along with what the user writes next.</summary>
    public void ReplyTo(ImageFile picture)
    {
        if (!CanSay || Replying.Any(kept => kept.Path == picture.Path)) return;
        Replying.Add(picture);
        Raise(nameof(IsReplying));
    }

    public void Forget(ImageFile picture)
    {
        if (Replying.Remove(picture)) Raise(nameof(IsReplying));
    }

    private bool CanSend => CanSay && Draft.Trim().Length > 0;

    public RunKind Kind
    {
        get => _kind;
        private set
        {
            if (Set(ref _kind, value))
                Raise(
                    nameof(IsRunning), nameof(IsWaiting), nameof(IsDone), nameof(IsBad), nameof(IsIdle), nameof(Icon), nameof(IsEnded), nameof(IsStopped), nameof(CanRetry),
                    nameof(CanResume), nameof(IsPrOpen), nameof(CanSay), nameof(ShowsInput), nameof(Placeholder), nameof(HasOutcome), nameof(OutcomeTitle), nameof(ShowsNote),
                    nameof(ShowsError), nameof(ShowsConflicts), nameof(CanCatchUp), nameof(IsGood), nameof(IsAsking));
        }
    }

    public bool IsRunning => Kind == RunKind.Running;
    public bool IsWaiting => Kind == RunKind.Waiting;
    public bool IsDone => Kind == RunKind.Done;
    public bool IsBad => Kind is RunKind.Failed or RunKind.Interrupted;
    public bool IsActive => Kind is RunKind.Running or RunKind.Waiting;
    public bool IsEnded => !IsActive;

    /// <summary>Stopped by the user: neither good nor bad, so it is shown grey.</summary>
    public bool IsStopped => Kind == RunKind.Aborted;

    /// <summary>A run that did not get to its end can be started again with the same task.</summary>
    public bool CanRetry => Kind is RunKind.Failed or RunKind.Aborted or RunKind.Interrupted;

    /// <summary>
    /// A run that was interrupted or failed can be taken up again where it stopped, as the same run;
    /// not while that is being set up.
    /// </summary>
    public bool CanResume => _resume is not null && Kind is (RunKind.Failed or RunKind.Interrupted) && !IsResuming;

    /// <summary>While the run is being taken up again: a second click is no second resume.</summary>
    public bool IsResuming
    {
        get => _resuming;
        set
        {
            if (Set(ref _resuming, value)) RefreshCommands();
        }
    }

    /// <summary>
    /// Whether GitHub said that the pull request has conflicts: what was merged into the branch it
    /// goes to since it was opened changes the same lines. The page asks GitHub from time to time.
    /// </summary>
    public bool HasConflicts
    {
        get => _conflicts;
        set
        {
            if (!Set(ref _conflicts, value)) return;
            Raise(nameof(ShowsConflicts), nameof(IsGood), nameof(IsAsking), nameof(OutcomeTitle));
            Refresh();
        }
    }

    /// <summary>A run that is done whose pull request has conflicts: it needs the user, until they are resolved.</summary>
    public bool ShowsConflicts => IsPrOpen && HasConflicts;

    /// <summary>The conflicts of the pull request can be resolved, by bringing it up to date; not while that is being set up.</summary>
    public bool CanCatchUp => _catchUp is not null && ShowsConflicts && !IsCatchingUp;

    /// <summary>While bringing the pull request up to date is being set up: a second click is no second one.</summary>
    public bool IsCatchingUp
    {
        get => _catchingUp;
        set
        {
            if (Set(ref _catchingUp, value)) RefreshCommands();
        }
    }

    /// <summary>The state in the head is good: done, and nothing about its pull request needs the user.</summary>
    public bool IsGood => IsDone && !ShowsConflicts;

    /// <summary>The state in the head asks for the user: an answer, or the conflicts of its pull request.</summary>
    public bool IsAsking => IsWaiting || ShowsConflicts;

    /// <summary>What the page calls the run: the task, until the pull request has a better name for it.</summary>
    public string Heading => PrTitle.Length > 0 ? PrTitle : Title;

    /// <summary>The state in the head of the run: "Analysis · 3s", "Waits for you · Analysis", "PR #336 open".</summary>
    public string Chip
    {
        get => _chip;
        private set => Set(ref _chip, value);
    }

    /// <summary>A run whose pull request is open: its state is the way to it.</summary>
    public bool IsPrOpen => IsDone && HasPrUrl;
    public bool IsPrNotOpen => !IsPrOpen;

    /// <summary>True for everything but a run at work, which shows a spinner where the others show an icon.</summary>
    public bool IsIdle => !IsRunning;

    /// <summary>How a run ended, or that it waits, for the menu of earlier runs; a run at work shows none.</summary>
    public string Icon => Kind switch
    {
        RunKind.Waiting => Icons.Warning,
        RunKind.Done => Icons.Check,
        RunKind.Aborted => Icons.Dash,
        RunKind.Running => "",
        _ => Icons.Cross,
    };

    /// <summary>The state in a word or two, for the row in the list: "analysis", "pull request open".</summary>
    public string StatusText
    {
        get => _statusText;
        private set => Set(ref _statusText, value);
    }

    /// <summary>The same for the head of the run, written out: "Pull request open".</summary>
    public string StatusLabel
    {
        get => _statusLabel;
        private set => Set(ref _statusLabel, value);
    }

    /// <summary>The time the stages worked, added up.</summary>
    public string TotalDuration
    {
        get => _totalDuration;
        private set => Set(ref _totalDuration, value);
    }

    /// <summary>True for a run this Meerkat works itself, and so can answer for and abort.</summary>
    public bool IsHosted => _hosted;

    /// <summary>What there is to say about the run as a whole: why it failed, or where it waits.</summary>
    public string Message
    {
        get => _message;
        private set
        {
            if (Set(ref _message, value)) Raise(nameof(HasMessage), nameof(HasError), nameof(HasNote), nameof(ShowsNote), nameof(ShowsError));
        }
    }

    public bool HasMessage => Message.Length > 0;

    public bool MessageIsBad
    {
        get => _messageIsBad;
        private set
        {
            if (Set(ref _messageIsBad, value)) Raise(nameof(HasError), nameof(HasNote), nameof(ShowsNote), nameof(ShowsError));
        }
    }

    /// <summary>Why the run stopped, which stands out; as opposed to a remark such as where it waits.</summary>
    public bool HasError => HasMessage && MessageIsBad;
    public bool HasNote => HasMessage && !MessageIsBad;

    /// <summary>A remark in the conversation, while the run is at work: once it ended, its last card says it.</summary>
    public bool ShowsNote => HasNote && !IsEnded;

    /// <summary>Why something went wrong, on a card of its own; why a run failed is said on its last card instead.</summary>
    public bool ShowsError => HasError && Kind is not (RunKind.Failed or RunKind.Interrupted);

    /// <summary>What the agent at work did last, the newest at the end.</summary>
    public IReadOnlyList<ActivityRow> Activity
    {
        get => _activity;
        private set
        {
            if (Set(ref _activity, value)) Raise(nameof(HasActivity));
        }
    }

    public bool HasActivity => Activity.Count > 0;

    public object? Prompt
    {
        get => _prompt;
        private set
        {
            if (Set(ref _prompt, value)) Raise(nameof(HasPrompt), nameof(Placeholder));
        }
    }

    public bool HasPrompt => Prompt is not null;

    public string PrTitle
    {
        get => _prTitle;
        private set
        {
            if (Set(ref _prTitle, value)) Raise(nameof(Heading));
        }
    }

    /// <summary>The whole text of the pull request, as Markdown.</summary>
    public string PrBody
    {
        get => _prBody;
        private set
        {
            if (Set(ref _prBody, value)) Raise(nameof(HasPr), nameof(Report));
        }
    }

    public bool HasPr => PrBody.Length > 0;

    /// <summary>Title and text as Markdown, for the clipboard: to paste into a ticket or a message.</summary>
    public string PrText => PrTitle.Length > 0 ? $"# {PrTitle}\n\n{Report}\n" : Report + "\n";

    /// <summary>
    /// The pull request as GitHub shows it with its folds closed: the report, and of each fold its
    /// summary line. The journal the pipeline folds in last is left out: that is the history.
    /// </summary>
    public string Report
    {
        get
        {
            var body = PrBody.ReplaceLineEndings("\n");
            var details = body.IndexOf(Texts.RunDetailsStart, StringComparison.Ordinal);
            return PullRequestText.Visible(details < 0 ? body : body[..details]).Trim();
        }
    }

    public string PrUrl
    {
        get => _prUrl;
        private set
        {
            if (Set(ref _prUrl, value)) Raise(nameof(HasPrUrl), nameof(PrLink), nameof(IsPrOpen), nameof(IsPrNotOpen), nameof(OpenPrLabel));
        }
    }

    public bool HasPrUrl => PrUrl.Length > 0;

    /// <summary>What the buttons that open the request say: "Open PR", or "Open MR" on GitLab.</summary>
    public string OpenPrLabel => $"Open {PullRequests.Short(PrUrl)}";

    public string PrLink => PrUrl.Replace("https://", "", StringComparison.Ordinal);

    public string Cost
    {
        get => _cost;
        private set => Set(ref _cost, value);
    }

    public bool IsPublishing
    {
        get => _publishing;
        set
        {
            if (Set(ref _publishing, value)) RefreshCommands();
        }
    }

    /// <summary>Why pushing or opening the pull request did not work, when it was asked for from the page.</summary>
    public string PublishError
    {
        get => _publishError;
        set
        {
            if (Set(ref _publishError, value)) Refresh();
        }
    }

    /// <summary>A run this Meerkat works, and one that was interrupted, which nothing works on: aborting ends it for good.</summary>
    public bool CanAbort => (_hosted && IsActive) || (Kind == RunKind.Interrupted && !IsResuming);

    public bool IsAbortAsked
    {
        get => _abortAsked;
        private set
        {
            if (Set(ref _abortAsked, value)) Raise(nameof(ShowsAbort));
        }
    }

    /// <summary>The quiet "Abort …", until it was pressed and the question stands in its place.</summary>
    public bool ShowsAbort => CanAbort && !IsAbortAsked;

    /// <summary>A run that ended with a pull request text that was never pushed.</summary>
    public bool CanPublish => Kind == RunKind.Done && HasPr && !HasPrUrl && !IsPublishing;

    /// <summary>True for the run the page shows in detail.</summary>
    public bool IsSelected
    {
        get => _selected;
        set => Set(ref _selected, value);
    }

    /// <summary>
    /// The row names the repository the run works in. The page says so for the runs that need the user
    /// while the list holds runs of more than one repository: those are not grouped by it, as the runs at work are.
    /// </summary>
    public bool NamesRepository
    {
        get => _namesRepository;
        set => Set(ref _namesRepository, value);
    }

    public Command Select { get; }
    public Command AskAbort { get; }
    public Command KeepGoing { get; }
    public Command Abort { get; }
    public Command Publish { get; }
    public Command OpenPr { get; }
    public Command Retry { get; }

    /// <summary>Takes the run up again where it stopped, as the same run.</summary>
    public Command Resume { get; }

    /// <summary>Lets a run that waits for the limit of the plan go on now, as for a user who changed their plan or added credit.</summary>
    public Command ContinueNow { get; }

    /// <summary>The run waits for the limit of the user's plan to start anew, and goes on by itself then: it does not need the user.</summary>
    public bool WaitsForLimit => _state.Limit is not null && Kind is RunKind.Running or RunKind.Interrupted;

    /// <summary>Continue now is for a run this Meerkat works; one that waits in a terminal goes on there.</summary>
    public bool CanContinueNow => WaitsForLimit && Kind == RunKind.Running && _hosted;

    /// <summary>Resolves the conflicts of the pull request: brings it up to date with the branch it goes to.</summary>
    public Command CatchUp { get; }

    /// <summary>Back from the run to the list of all runs and the field for a task.</summary>
    public Command NewRun { get; }

    // ---- The row in the list of runs --------------------------------------------------------

    /// <summary>How much of the end of the conversation is read for the last thing said in it: more than one entry ever takes.</summary>
    private const int TailBytes = 64 * 1024;

    /// <summary>What the row of the run in the list says, taken together so that a change is told once.</summary>
    private sealed record Row(
        RunKind Kind, string Speaker, string Preview, StageMark Mark, string? Agent, int Badge, DateTimeOffset Last, string Time, string Elapsed, bool NeedsYou)
    {
        public static readonly Row Empty = new(RunKind.Running, "", "", StageMark.None, null, 0, default, "", "", false);
    }

    /// <summary>Ended while nobody looked, and not looked at since: such a run, done or failed, calls for the user in the list.</summary>
    public bool IsUnseen
    {
        get => _unseen;
        set
        {
            if (Set(ref _unseen, value)) RefreshRow();
        }
    }

    /// <summary>What the list puts first: a run that waits for an answer, and one that ended, done or failed, while nobody looked.</summary>
    public bool NeedsYou => _row.NeedsYou;

    /// <summary>A row that waits for an answer, set off in the color of waiting.</summary>
    public bool RowAsks => NeedsYou && IsAsking;

    /// <summary>A row of a run that failed unseen, set off in the color of failing.</summary>
    public bool RowFailed => NeedsYou && IsBad;

    /// <summary>A row of a run that was done unseen, set off in the color of success, to be looked at once.</summary>
    public bool RowDone => NeedsYou && IsGood;

    /// <summary>Who has the last word in the row: the agent at work or asking, the user, or how the run ended.</summary>
    public string Speaker => _row.Speaker;

    public bool HasSpeaker => Speaker.Length > 0;

    /// <summary>The last word of the run in a line: what its agent does or asks, why it failed, what came of it.</summary>
    public string Preview => _row.Preview;

    /// <summary>The mark of the row: the agent at work or asking, or how the run ended.</summary>
    public StageMark RowMark => _row.Mark;

    /// <summary>How many things the run waits on the user for: questions, or what a run that failed unseen left open.</summary>
    public int Badge => _row.Badge;

    public bool HasBadge => Badge > 0;

    /// <summary>When the run last had something to say. The list is in this order, as a list of chats is.</summary>
    public DateTimeOffset LastTime => _row.Last;

    public string TimeText => _row.Time;

    /// <summary>How long a run at work has been at it, at a glance.</summary>
    public string Elapsed => _row.Elapsed;

    /// <summary>The agent at work, whose color the row takes while it works, as in the conversation.</summary>
    public bool RowIsAnalyst => _row.Agent == "analysis";
    public bool RowIsImplementer => _row.Agent is "implementation" or "fix";
    public bool RowIsMutation => _row.Agent == "mutation";
    public bool RowIsReviewer => _row.Agent == "review";
    public bool RowIsReporter => _row.Agent == "report";

    /// <summary>Whether the run is one of those searched for: by its name, its task, its repository or its branch.</summary>
    public bool Matches(string query) =>
        query.Length == 0 || new[] { Heading, Task, Repository, Branch }.Any(text => text.Contains(query, StringComparison.OrdinalIgnoreCase));

    private void RefreshRow()
    {
        var row = MakeRow(DateTimeOffset.Now);
        if (row == _row) return;
        _row = row;
        Raise(
            nameof(NeedsYou), nameof(RowAsks), nameof(RowFailed), nameof(RowDone), nameof(Speaker), nameof(HasSpeaker), nameof(Preview), nameof(RowMark), nameof(Badge), nameof(HasBadge),
            nameof(LastTime), nameof(TimeText), nameof(Elapsed), nameof(RowIsAnalyst), nameof(RowIsImplementer), nameof(RowIsMutation), nameof(RowIsReviewer), nameof(RowIsReporter));
    }

    private Row MakeRow(DateTimeOffset now)
    {
        var current = _state.Current;
        var last = LastSaid();
        var at = AgentMessage.AgentOf(current.Id);
        (string Speaker, string Text, StageMark Mark, string? Agent, int Badge) said = Kind switch
        {
            _ when _state.Limit is { } pause && WaitsForLimit => ("", Texts.WaitingForLimit(pause, now), StageMark.Wait, null, 0),
            RunKind.Running => (
                at is null ? "" : AgentMessage.NameOf(at),
                current.Activity.LastOrDefault() is { Length: > 0 } step ? step : "At work …",
                AtWork(current.Id),
                at,
                0),
            RunKind.Waiting => Asked(current),
            RunKind.Failed or RunKind.Interrupted => Failed(),
            RunKind.Aborted => (
                "Aborted",
                _state.Commits > 0 ? $"{Plural(_state.Commits, "commit")} kept on its branch" : "Nothing was committed",
                StageMark.Stop,
                null,
                0),
            _ when ShowsConflicts => (
                Capitalised(PullRequests.Noun(PrUrl)),
                $"{PrName()} has conflicts with {_state.BaseBranch} · Resolve conflicts brings it up to date",
                StageMark.Alert,
                null,
                0),
            _ => Finished(last),
        };

        var when = new[] { _state.CreatedAt, last?.Time ?? default, current.ActiveSince ?? default }.Max();
        var elapsed = IsRunning ? Durations.Short(_state.Stages.Sum(stage => stage.Elapsed)) : "";

        // One that was interrupted waits for the user to resume or abort it, seen or not.
        // So does a pull request with conflicts, until they are resolved: it cannot be merged as it stands.
        // One that waits for the limit of the plan goes on by itself.
        var needsYou = IsWaiting || (Kind == RunKind.Interrupted && !WaitsForLimit) || ShowsConflicts || (IsUnseen && (IsDone || IsBad));
        return new Row(Kind, said.Speaker, FirstLine(said.Text), said.Mark, said.Agent, said.Badge, when, Durations.When(when, now), elapsed, needsYou);
    }

    /// <summary>What a run that waits asks for, by whom, and how many answers it waits for.</summary>
    private (string, string, StageMark, string?, int) Asked(StageState current)
    {
        var mark = AtWork(current.Id);
        var asker = AgentMessage.AgentOf(current.Id) is { } agent ? AgentMessage.NameOf(agent) : "";
        return Prompt switch
        {
            QuestionsPrompt questions => (Capitalised(questions.Asker), questions.Items.FirstOrDefault()?.Question ?? questions.Heading, mark, null, Math.Max(questions.Items.Count, 1)),
            PlanPrompt => ("Analyst", "The plan is ready for you.", mark, null, 1),
            PermissionPrompt permission => (asker, $"Asks first: {permission.Tool} {permission.Subject}", mark, null, 1),
            EscalationPrompt escalation => ("Reviewer", escalation.Heading, mark, null, Math.Max(escalation.Findings.Count, 1)),
            PublishPrompt publish => ("Reporter", $"The pull request is written: {publish.Title}", mark, null, 1),
            RulePrompt => ("Implementer", Texts.RuleQuestion, mark, null, 1),

            // Not asked here, or not yet: what the pipeline says the run waits for.
            _ => (asker, Waits(current.Detail), mark, null, LeadingCount().Match(current.Detail ?? "") is { Success: true } count ? int.Parse(count.Value, CultureInfo.InvariantCulture) : 1),
        };
    }

    private string Waits(string? detail)
    {
        var text = Capitalised(detail is { Length: > 0 } ? detail : "it needs an answer");
        return _hosted ? text : $"{text} · in its terminal";
    }

    /// <summary>Why a run stopped, how it goes on, and what it left open; that is what the user is to look at, if they have not.</summary>
    private (string, string, StageMark, string?, int) Failed()
    {
        var open = LeftOpenCount();
        var reason = Kind == RunKind.Interrupted
            ? $"The program that worked it ended at {Texts.StageName(_state.Current.Id)} · Resume takes it up there"
            : $"{FirstLine(_state.Error ?? "The run failed")} · Resume tries it again";
        var text = open > 0 ? $"{reason} · {Plural(open, "follow-up")} open" : reason;
        return (Kind == RunKind.Interrupted ? "Interrupted" : "Failed", text, StageMark.Alert, null, IsUnseen ? open : 0);
    }

    /// <summary>
    /// What Resume does for a run that failed, as a sentence: it tries the stage it failed in again,
    /// or, where it failed outside any stage, takes it up where it stopped.
    /// </summary>
    private string ResumeTries() =>
        _state.Stages.FirstOrDefault(stage => stage.Status is StageStatus.Failed or StageStatus.Running or StageStatus.Waiting) is { } stage
            ? $"Resume tries {Texts.StageName(stage.Id)} again."
            : "Resume takes it up where it stopped.";

    /// <summary>A text as a sentence, with the stop it may lack.</summary>
    private static string Sentence(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Length == 0 || trimmed[^1] is '.' or '!' or '?' or '…' ? trimmed : trimmed + ".";
    }

    /// <summary>What came of a run that is done: its last word, where that was said, and where the result is.</summary>
    private (string, string, StageMark, string?, int) Finished(ChatEntry? last)
    {
        var facts = PullRequests.Name(PrUrl) is { } pull ? $"{pull} open"
            : _state.IsAnswer ? "nothing changed"
            : "kept local";
        if (_state.FilesChanged > 0) facts += $" · {Plural(_state.FilesChanged, "file")}";
        return last is { Kind: ChatKind.You or ChatKind.Said or ChatKind.Result, Text.Length: > 0 }
            ? (Who(last), $"{FirstLine(last.Text)} · {facts}", StageMark.Check, null, 0)
            : (_state.IsAnswer ? "Answered" : "Done", facts, StageMark.Check, null, 0);
    }

    private static string Who(ChatEntry entry) => entry.Kind == ChatKind.You ? "You" : entry.Agent is { } agent ? AgentMessage.NameOf(agent) : "";

    /// <summary>The mark of the agent that works a stage, as the line of stages shows it.</summary>
    private static StageMark AtWork(StageId stage) => stage switch
    {
        StageId.Analysis => StageMark.Search,
        StageId.Implementation => StageMark.Code,
        StageId.Mutation => StageMark.Flask,
        StageId.Review => StageMark.Bubble,
        StageId.Report => StageMark.Doc,
        _ => StageMark.Pull,
    };

    /// <summary>The last thing said in the run, read from the end of its conversation whenever that grew.</summary>
    private ChatEntry? LastSaid()
    {
        var path = _store.FilePath(Id, "chat.jsonl");
        var file = new FileInfo(path);
        var length = file.Exists ? file.Length : 0;
        if (length == _tail.Length) return _tail.Entry;

        try
        {
            ChatEntry? entry = null;
            if (length > 0)
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var start = Math.Max(0, stream.Length - TailBytes);
                stream.Seek(start, SeekOrigin.Begin);
                using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
                var lines = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

                // Where the read began in the middle of the file, its first line is the end of one.
                for (var i = lines.Length - 1; i >= (start > 0 ? 1 : 0) && entry is null; i--)
                {
                    try
                    {
                        entry = System.Text.Json.JsonSerializer.Deserialize<ChatEntry>(lines[i], Json.Line);
                    }
                    catch (System.Text.Json.JsonException)
                    {
                        // The last line, caught while it was being written; the one before it counts until then.
                    }
                }
            }

            _tail = (length, entry);
        }
        catch (IOException)
        {
            // Written at this moment; the next look reads it.
        }

        return _tail.Entry;
    }

    /// <summary>How many points the run left open, from its journal, read again only when that changed.</summary>
    private int LeftOpenCount()
    {
        var stamp = Stamp(_store.FilePath(Id, "journal.jsonl"));
        if (stamp == _open.Stamp) return _open.Count;
        try
        {
            _open = (stamp, _store.ReadJournal(Id).Count(entry => entry.Kind is JournalKind.Open or JournalKind.Rejected));
        }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException)
        {
            // Written at this moment; the next look reads it.
        }

        return _open.Count;
    }

    /// <summary>The first line of what was said, without the marks of Markdown: a row has room for a line, and shows no formatting.</summary>
    private static string FirstLine(string text)
    {
        var line = text.Split('\n').Select(part => part.Trim()).FirstOrDefault(part => part.Length > 0) ?? "";
        return line.TrimStart('#', '>', '*', ' ').Replace("**", "", StringComparison.Ordinal).Replace("`", "", StringComparison.Ordinal);
    }

    private static string Plural(int count, string word) => $"{count} {word}{(count == 1 ? "" : "s")}";

    private static string Capitalised(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

    [GeneratedRegex(@"^\d+")]
    private static partial Regex LeadingCount();

    public void Update(RunState state, bool hosted, object? prompt)
    {
        _state = state;
        _hosted = hosted;

        Prompt = prompt;
        Refresh();
    }

    /// <summary>Reads the conversation, the journal and the pull request text, if they changed. Only done for the run in view.</summary>
    public void LoadDetails()
    {
        var journalPath = _store.FilePath(Id, "journal.jsonl");
        var prPath = _store.FilePath(Id, "pr.md");
        IReadOnlyList<JournalEntry>? journal = null;
        var stamp = (Stamp(journalPath), Stamp(prPath));
        if (stamp != _loaded)
        {
            try
            {
                journal = _store.ReadJournal(Id);
                _deviations = journal.Count(entry => entry.Kind == JournalKind.Deviation);
                LeftOpen = journal
                    .Where(entry => entry.Kind is JournalKind.Open or JournalKind.Rejected)
                    .Select(entry => Point(entry.Text))
                    .ToList();
                PrBody = File.Exists(prPath) ? RunStore.ReadShared(prPath).Trim() : "";
                _loaded = stamp;
            }
            catch (Exception e) when (e is IOException or System.Text.Json.JsonException)
            {
                // Written at this moment; the next look reads it.
                journal = null;
            }
        }

        LoadChat(journal);

        // Not the whole state: a run worked here changes under our hands, and only Update may
        // take that in, since the page compares before and after it to tell the widget.
        Conversation.Attach(Report, Meta(), PrText);
        OutcomeMeta = IsEnded ? OutcomeFacts() : "";
        RefreshCommands();
    }

    /// <summary>A point left open, and the way to it: a round of its own where the run takes one, else a new run.</summary>
    private OpenPoint Point(string text)
    {
        var plain = text.Trim();
        return new OpenPoint(plain, new Command(() =>
        {
            if (CanSay) _say?.Invoke(this, plain, null);
            else _startFrom?.Invoke(this, plain, null);
        }));
    }

    /// <summary>
    /// Reads what was said since the last look, with what the agents wrote down on the way; for a run
    /// older than the chat, what its journal holds of it.
    /// </summary>
    private void LoadChat(IReadOnlyList<JournalEntry>? journal)
    {
        var chatPath = _store.FilePath(Id, "chat.jsonl");
        var journalPath = _store.FilePath(Id, "journal.jsonl");
        var fromJournal = !File.Exists(chatPath);
        var chatFile = new FileInfo(chatPath);
        var journalFile = new FileInfo(journalPath);
        var lengths = (chatFile.Exists ? chatFile.Length : 0, journalFile.Exists ? journalFile.Length : 0, fromJournal);
        if (_chatLoaded == lengths)
        {
            Working();
            return;
        }

        try
        {
            journal ??= _store.ReadJournal(Id);

            // The task opens the conversation, as the user put it, with the images that came with it.
            var images = _store.Attachments(_state);
            List<ChatEntry> entries =
            [
                new ChatEntry { Time = _state.CreatedAt, Kind = ChatKind.You, Text = Task, Images = images.Count > 0 ? [.. images] : null },
            ];
            entries.AddRange(fromJournal ? Conversation.FromJournal(journal) : _store.ReadChat(Id));
            Conversation.Take(entries, journal);
            Conversation.Show(Filter);
            _lastSaid = entries.Count > 0 ? entries[^1].Time : null;
            _chatLoaded = lengths;
            Raise(nameof(OutcomeTime), nameof(OutcomeLine), nameof(AllLabel), nameof(DecisionsLabel), nameof(HasDecisions), nameof(HasFilters));
        }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException)
        {
            // Written at this moment; the next look reads it.
        }

        Working();
    }

    /// <summary>Shows the agent at work in the conversation, with what it does right now.</summary>
    private void Working()
    {
        if (_chatLoaded is null) return;
        var current = _state.Current;
        // While it waits for the limit of the plan, no agent is at work.
        var agent = Kind == RunKind.Running && _state.Limit is null ? AgentMessage.AgentOf(current.Id) : null;
        Conversation.Working(agent, agent is null ? "" : current.Activity.LastOrDefault() ?? "");
    }

    /// <summary>"PR #1 open · 7 files · 2 deviations": what the result is, in a line.</summary>
    private string OutcomeFacts()
    {
        var parts = new List<string>();
        if (PullRequests.Name(PrUrl) is { } pull) parts.Add($"{pull} open");
        else if (Kind == RunKind.Done) parts.Add(_state.IsAnswer ? "nothing changed" : "kept local");
        if (_state.FilesChanged > 0) parts.Add($"{_state.FilesChanged} file{(_state.FilesChanged == 1 ? "" : "s")}");
        if (_deviations > 0) parts.Add($"{_deviations} deviation{(_deviations == 1 ? "" : "s")}");
        if (LeftOpen.Count > 0) parts.Add($"{LeftOpen.Count} left open");
        return string.Join(" · ", parts);
    }

    /// <summary>What came out of a run that is done, in a sentence: what the checks found, and where the result is.</summary>
    /// <summary>"PR #7", "MR !7" on GitLab, or "The pull request" where its address has no number.</summary>
    private string PrName() => PullRequests.Name(PrUrl) ?? $"The {PullRequests.Noun(PrUrl)}";

    private string Summary()
    {
        var parts = new List<string>();
        if (_state.Stages.FirstOrDefault(stage => stage.Id == StageId.Mutation) is { Status: StageStatus.Done, Detail: { Length: > 0 } mutation })
            parts.Add($"mutation testing: {mutation}");
        if (_state.Stages.FirstOrDefault(stage => stage.Id == StageId.Review) is { Detail: { Length: > 0 } review })
            parts.Add($"review: {review}");
        parts.Add(PullRequests.Reference(PrUrl) is { } pull ? $"{PullRequests.Noun(PrUrl)} {pull} is open" : $"kept local on {_state.Branch}");
        var text = string.Join("; ", parts);
        return char.ToUpperInvariant(text[0]) + text[1..] + ".";
    }

    private void Refresh()
    {
        // Interrupted as it said when its process ended, or at work by what it says while its process is gone.
        var interrupted = _state.Status == RunStatus.Interrupted || (!_hosted && _state.IsInterrupted());
        Kind = interrupted
            ? RunKind.Interrupted
            : _state.Status switch
            {
                RunStatus.Running => RunKind.Running,
                RunStatus.Waiting => RunKind.Waiting,
                RunStatus.Done => RunKind.Done,
                RunStatus.Aborted => RunKind.Aborted,
                _ => RunKind.Failed,
            };

        // A run at work again, as one that brings its pull request up to date, has changed it since
        // GitHub was asked: the next question says whether conflicts are left.
        if (IsActive && _conflicts)
        {
            _conflicts = false;
            Raise(nameof(HasConflicts), nameof(ShowsConflicts), nameof(IsGood), nameof(IsAsking), nameof(OutcomeTitle));
        }

        var current = _state.Current;
        var currentName = current.Id == StageId.Publish ? "PR" : current.Id.ToString();
        foreach (var (row, stage) in Stages.Zip(_state.Stages)) row.Update(stage, frozen: !IsActive);
        for (var i = 0; i < Stages.Count; i++) Stages[i].IsNextTouched = i + 1 < Stages.Count && Stages[i + 1].IsTouched;
        TotalDuration = Durations.Text(_state.Stages.Sum(stage => IsActive ? stage.Elapsed : stage.Seconds));

        // While the run waits, what the agent did last is no longer what is going on.
        var lines = Kind == RunKind.Running && _state.Limit is null ? current.Activity.TakeLast(6).ToArray() : [];
        if (!lines.SequenceEqual(_activityLines))
        {
            _activityLines = lines;
            Activity = lines.Select((line, i) => ActivityRow.From(line, i == lines.Length - 1)).ToList();
        }

        Working();
        PrTitle = _state.PrTitle ?? "";
        PrUrl = _state.PrUrl ?? "";
        Cost = _state.CostUsd > 0 ? string.Create(CultureInfo.InvariantCulture, $"${_state.CostUsd:0.00}") : "";

        StatusLabel = Kind switch
        {
            _ when WaitsForLimit => "Waiting for the usage limit",
            RunKind.Running => currentName,
            RunKind.Waiting => "Waits for you",
            RunKind.Done => HasPrUrl ? $"{Capitalised(PullRequests.Noun(PrUrl))} open" : _state.IsAnswer ? "Answered" : "Done",
            RunKind.Aborted => "Aborted",
            RunKind.Interrupted => "Interrupted",
            _ => "Failed",
        };
        StatusText = StatusLabel.ToLowerInvariant();
        Chip = Kind switch
        {
            _ when _state.Limit is { } pause && WaitsForLimit => Texts.WaitingForLimit(pause, DateTimeOffset.Now),
            RunKind.Running when _state.Stages.IndexOf(current) is >= 0 and var at => Stages[at].Caption,
            RunKind.Waiting => $"Waits for you · {currentName}",
            RunKind.Done when ShowsConflicts => $"{PrName()} · conflicts",
            RunKind.Done when PullRequests.Name(PrUrl) is { } pull => $"Done · {pull}",
            RunKind.Running or RunKind.Done => StatusLabel,
            _ => StatusText,
        };

        (Message, MessageIsBad) = Kind switch
        {
            _ when PublishError.Length > 0 => (PublishError, true),
            // The conversation says why it waits and until when; one of a terminal goes on there.
            _ when WaitsForLimit && Kind == RunKind.Running => (_hosted ? "" : "It waits in the terminal it was started in, and goes on there by itself.", false),
            RunKind.Failed => ($"{Sentence(_state.Error ?? "The run failed")} {ResumeTries()}", true),
            RunKind.Interrupted => ($"The program that worked this run ended at {Texts.StageName(current.Id)}. Resume takes it up there.", true),
            RunKind.Waiting when !_hosted => ($"Waits for you in the terminal it was started in: {current.Detail}", false),
            RunKind.Done when !HasPrUrl && !_state.IsAnswer => ($"Nothing was pushed. The work is on the branch {_state.Branch}.", false),
            _ => ("", false),
        };

        OutcomeMeta = IsEnded ? OutcomeFacts() : "";
        OutcomeText = Kind switch
        {
            RunKind.Done when _state.IsAnswer => "The answer is above. Write below to have something of it done.",
            RunKind.Done when ShowsConflicts =>
                $"{PrName()} has conflicts with {_state.BaseBranch}: what was merged there since it was opened changes the same lines, "
                + "so it cannot be merged as it stands. Resolve conflicts has the implementer merge that in and resolve them; where that "
                + $"changes the change, the review and the report follow again, and the {PullRequests.Noun(PrUrl)} gets the new commits.\n\n{Summary()}",
            RunKind.Done => Summary(),
            RunKind.Aborted => $"The run was aborted. Its branch {_state.Branch} keeps what was committed.",
            RunKind.Failed or RunKind.Interrupted when MessageIsBad => Message,
            _ => "",
        };

        if (!CanAbort) IsAbortAsked = false;
        RefreshCommands();
        RefreshRow();
    }

    /// <summary>What the pull request closes and how large it is: "#336 · Closes #332 · 1 commit d1ac1ae · 713 changed files".</summary>
    private string Meta()
    {
        var parts = new List<string>();
        if (PullRequests.Reference(PrUrl) is { } pull) parts.Add(pull);
        if (Closes().Match(PrBody) is { Success: true } closes) parts.Add($"{closes.Groups[1].Value} #{closes.Groups[2].Value}");
        if (_state.Commits > 0)
            parts.Add($"{_state.Commits} commit{(_state.Commits == 1 ? "" : "s")} {_state.HeadCommit}".TrimEnd());
        if (_state.FilesChanged > 0)
            parts.Add($"{_state.FilesChanged} changed file{(_state.FilesChanged == 1 ? "" : "s")}");
        return string.Join("  ·  ", parts);
    }

    private void RefreshCommands()
    {
        Raise(nameof(CanAbort), nameof(ShowsAbort), nameof(CanPublish), nameof(IsActive), nameof(IsEnded), nameof(IsHosted), nameof(CanRetry), nameof(CanResume), nameof(CanSay), nameof(ShowsInput), nameof(OpenActLabel), nameof(HasOpen), nameof(HasFilters), nameof(HasOutcome), nameof(ShowsOutcome), nameof(CanCatchUp), nameof(WaitsForLimit), nameof(CanContinueNow));
        Retry.Refresh();
        Resume.Refresh();
        ContinueNow.Refresh();
        CatchUp.Refresh();
        Send.Refresh();
        AskAbort.Refresh();
        Abort.Refresh();
        Publish.Refresh();
    }

    private static DateTime Stamp(string path) => File.Exists(path) ? File.GetLastWriteTimeUtc(path) : default;

    [GeneratedRegex(@"\b(Closes|Fixes|Resolves) #(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex Closes();
}
