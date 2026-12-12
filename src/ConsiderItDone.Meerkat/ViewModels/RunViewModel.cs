using System.Globalization;
using System.Text.RegularExpressions;
using ConsiderItDone.Core;

namespace ConsiderItDone.Meerkat.ViewModels;

public enum RunKind { Running, Waiting, Done, Failed, Aborted, Interrupted }

/// <summary>One step of the pipeline as a tile of the page.</summary>
public sealed partial class StageRow : Observable
{
    private StageStatus _status;
    private string _duration = "";
    private string _detail = "";
    private bool _touched;

    public StageRow(StageId id) => Name = id == StageId.Publish ? "PR" : id.ToString();

    public string Name { get; }

    public string Duration
    {
        get => _duration;
        private set => Set(ref _duration, value);
    }

    public string Detail
    {
        get => _detail;
        private set => Set(ref _detail, value);
    }

    /// <summary>A glyph of the icon font of the theme. A stage at work shows a spinner instead.</summary>
    public string Icon => _status switch
    {
        StageStatus.Done => "",
        StageStatus.Waiting => "",
        StageStatus.Failed => "",
        StageStatus.Skipped => "",
        _ => "",
    };

    public bool HasIcon => Icon.Length > 0;
    public bool IsDone => _status == StageStatus.Done;
    public bool IsRunning => _status == StageStatus.Running;
    public bool IsWaiting => _status == StageStatus.Waiting;
    public bool IsFailed => _status == StageStatus.Failed;

    /// <summary>The stage the run is at, which the strip sets off from the others.</summary>
    public bool IsCurrent => _status is StageStatus.Running or StageStatus.Waiting;

    /// <summary>False for a stage the run has not reached yet, which is shown pale.</summary>
    public bool IsTouched
    {
        get => _touched;
        private set
        {
            if (Set(ref _touched, value)) Raise(nameof(IsAhead));
        }
    }

    public bool IsAhead => !IsTouched;

    public void Update(StageState stage, bool frozen)
    {
        // A run nobody works any more shows no stage as running.
        var stuck = frozen && stage.Status is StageStatus.Running or StageStatus.Waiting;
        var status = stuck ? StageStatus.Failed : stage.Status;
        if (Set(ref _status, status, nameof(Icon)))
            Raise(nameof(HasIcon), nameof(IsDone), nameof(IsRunning), nameof(IsWaiting), nameof(IsFailed), nameof(IsCurrent));

        IsTouched = stage.Round > 0;
        var duration = Durations.Text(frozen ? stage.Seconds : stage.Elapsed);
        Duration = stage.Round > 1 ? $"{duration}  ×{stage.Round}".Trim() : duration;

        // A tile is narrow: of the address of a pull request its number is enough.
        var detail = stuck ? "interrupted" : stage.Detail ?? "";
        Detail = PullRequestNumber().Match(detail) is { Success: true } pull ? $"#{pull.Groups[1].Value}" : detail;
    }

    [GeneratedRegex(@"^https?://\S+/(?:pull|merge_requests)/(\d+)/?$")]
    private static partial Regex PullRequestNumber();
}

public static class Durations
{
    public static string Text(double seconds) => seconds switch
    {
        < 0.5 => "",
        < 60 => string.Create(CultureInfo.InvariantCulture, $"{seconds:0}s"),
        _ => $"{(int)(seconds / 60)}m {(int)(seconds % 60):00}s",
    };
}

public sealed class JournalRow(JournalEntry entry)
{
    public JournalKind Entry { get; } = entry.Kind;
    public string Kind { get; } = entry.Kind.ToString().ToLowerInvariant() + (entry.Ref is null ? "" : $" {entry.Ref}");
    public string Text { get; } = entry.Text;
    public bool IsBad { get; } = entry.Kind is JournalKind.Finding or JournalKind.Rejected;
    public bool IsGood { get; } = entry.Kind == JournalKind.Fixed;

    /// <summary>What the user should read before merging: where the agents left the plan, what is open, what was refused.</summary>
    public bool IsNotable { get; } = entry.Kind is JournalKind.Deviation or JournalKind.Open or JournalKind.Rejected;
    public bool IsHuman { get; } = entry.Kind is JournalKind.Human or JournalKind.Answer;
}

/// <summary>How many entries of a kind a stage wrote: "7 assumptions".</summary>
public sealed record KindCount(string Text, bool IsNotable);

/// <summary>The entries of one stage, folded away until the user opens them.</summary>
public sealed class JournalGroup : Observable
{
    private bool _isOpen;

    public JournalGroup(StageId stage, IReadOnlyList<JournalRow> rows, bool isOpen, Action<StageId, bool> remember)
    {
        Stage = stage == StageId.Publish ? "PR" : stage.ToString();
        Rows = rows;
        _isOpen = isOpen;
        Kinds = rows
            .GroupBy(row => row.Entry)
            .Select(kind => new KindCount($"{kind.Count()} {Word(kind.Key, kind.Count())}", kind.First().IsNotable))
            .ToList();
        Toggle = new Command(() =>
        {
            IsOpen = !IsOpen;
            remember(stage, IsOpen);
        });
    }

    public string Stage { get; }
    public IReadOnlyList<JournalRow> Rows { get; }
    public IReadOnlyList<KindCount> Kinds { get; }
    public int Count => Rows.Count;
    public Command Toggle { get; }

    public bool IsOpen
    {
        get => _isOpen;
        private set
        {
            if (Set(ref _isOpen, value)) Raise(nameof(Arrow));
        }
    }

    public string Arrow => IsOpen ? "▾" : "▸";

    private static string Word(JournalKind kind, int count)
    {
        var word = kind.ToString().ToLowerInvariant();
        return count == 1 || kind is JournalKind.Human or JournalKind.Open or JournalKind.Fixed or JournalKind.Rejected ? word : word + "s";
    }
}

/// <summary>Something the agent at work did, split so that the tool stands in a column of its own.</summary>
public sealed record ActivityRow(string Tool, string Subject, bool IsLatest)
{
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

/// <summary>A run as the page shows it: a row in the list and, when chosen, its result, what needs a look, and how it got there.</summary>
public sealed partial class RunViewModel : Observable
{
    private readonly RunStore _store;
    private readonly Dictionary<StageId, bool> _openGroups = [];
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
    private IReadOnlyList<JournalRow> _attention = [];
    private IReadOnlyList<JournalGroup> _journal = [];
    private int _journalCount;
    private string _prTitle = "";
    private string _prBody = "";
    private string _prUrl = "";
    private string _prMeta = "";
    private string _cost = "";
    private bool _publishing;
    private bool _abortAsked;
    private bool _showPrText;
    private bool _selected;
    private string _publishError = "";
    private (DateTime Journal, DateTime Pr) _loaded;

    public RunViewModel(
        RunState state, RunStore store, Action<RunViewModel> select, Action<RunViewModel> abort, Action<RunViewModel> publish, Action<Uri> openUrl)
    {
        _store = store;
        _state = state;
        Id = state.Id;
        Task = state.Task;
        var firstLine = state.Task.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        Title = firstLine.TrimStart('#', ' ');
        Repository = Path.GetFileName(state.RepoPath.TrimEnd('\\', '/'));
        Where = $"{Repository} · {state.Branch}";
        Stages = Enum.GetValues<StageId>().Select(id => new StageRow(id)).ToList();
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
        TogglePrText = new Command(() => ShowPrText = !ShowPrText);
    }

    public string Id { get; }
    public string Task { get; }
    public string Title { get; }
    public string Repository { get; }
    public string Where { get; }
    public IReadOnlyList<StageRow> Stages { get; }
    public RunState State => _state;

    public RunKind Kind
    {
        get => _kind;
        private set
        {
            if (Set(ref _kind, value))
                Raise(nameof(IsRunning), nameof(IsWaiting), nameof(IsDone), nameof(IsBad), nameof(IsIdle), nameof(Icon));
        }
    }

    public bool IsRunning => Kind == RunKind.Running;
    public bool IsWaiting => Kind == RunKind.Waiting;
    public bool IsDone => Kind == RunKind.Done;
    public bool IsBad => Kind is RunKind.Failed or RunKind.Interrupted;
    public bool IsActive => Kind is RunKind.Running or RunKind.Waiting;

    /// <summary>True for everything but a run at work, which shows a spinner where the others show an icon.</summary>
    public bool IsIdle => !IsRunning;

    public string Icon => Kind switch
    {
        RunKind.Waiting => "",
        RunKind.Done => "",
        RunKind.Aborted => "",
        RunKind.Running => "",
        _ => "",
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
            if (Set(ref _message, value)) Raise(nameof(HasMessage));
        }
    }

    public bool HasMessage => Message.Length > 0;

    public bool MessageIsBad
    {
        get => _messageIsBad;
        private set => Set(ref _messageIsBad, value);
    }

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
            if (Set(ref _prompt, value)) Raise(nameof(HasPrompt));
        }
    }

    public bool HasPrompt => Prompt is not null;

    /// <summary>The entries of the journal that are worth reading before anything else.</summary>
    public IReadOnlyList<JournalRow> Attention
    {
        get => _attention;
        private set
        {
            if (Set(ref _attention, value)) Raise(nameof(HasAttention), nameof(AttentionHeading));
        }
    }

    public bool HasAttention => Attention.Count > 0;
    public string AttentionHeading => $"Needs a look · {Attention.Count}";

    /// <summary>The journal, by stage.</summary>
    public IReadOnlyList<JournalGroup> Journal
    {
        get => _journal;
        private set
        {
            if (Set(ref _journal, value)) Raise(nameof(HasJournal), nameof(JournalCount));
        }
    }

    public bool HasJournal => Journal.Count > 0;
    public string JournalCount => _journalCount == 1 ? "1 entry" : $"{_journalCount} entries";

    public string PrTitle
    {
        get => _prTitle;
        private set => Set(ref _prTitle, value);
    }

    /// <summary>The whole text of the pull request, as Markdown.</summary>
    public string PrBody
    {
        get => _prBody;
        private set
        {
            if (Set(ref _prBody, value)) Raise(nameof(HasPr), nameof(PrSummary));
        }
    }

    public bool HasPr => PrBody.Length > 0;

    /// <summary>Title and text as Markdown, for the clipboard: to paste into a ticket or a message.</summary>
    public string PrText => PrTitle.Length > 0 ? $"# {PrTitle}\n\n{Report}\n" : Report + "\n";

    /// <summary>What the reporter wrote, without the journal the pipeline folds in below it.</summary>
    private string Report
    {
        get
        {
            var body = PrBody.ReplaceLineEndings("\n");
            var details = body.IndexOf(Texts.RunDetailsStart, StringComparison.Ordinal);
            return (details < 0 ? body : body[..details]).Trim();
        }
    }

    /// <summary>What the pull request does, in its own first words: the first paragraph below its first heading.</summary>
    public string PrSummary
    {
        get
        {
            var paragraphs = Report.Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var first = paragraphs
                .Select(paragraph => paragraph.Split('\n').Where(line => !line.StartsWith('#')).Select(line => line.Trim()).ToList())
                .FirstOrDefault(lines => lines.Count > 0);
            if (first is null) return "";

            // A list reads as its first entries, set apart; a paragraph as it is.
            return first[0].StartsWith("- ", StringComparison.Ordinal)
                ? string.Join("  ·  ", first.Where(line => line.StartsWith("- ", StringComparison.Ordinal)).Take(3).Select(line => line[2..]))
                : string.Join(' ', first);
        }
    }

    /// <summary>What the pull request closes and how large it is: "Closes #332 · 1 commit d1ac1ae · 713 changed files".</summary>
    public string PrMeta
    {
        get => _prMeta;
        private set
        {
            if (Set(ref _prMeta, value)) Raise(nameof(HasPrMeta));
        }
    }

    public bool HasPrMeta => PrMeta.Length > 0;

    public string PrUrl
    {
        get => _prUrl;
        private set
        {
            if (Set(ref _prUrl, value)) Raise(nameof(HasPrUrl), nameof(PrLink));
        }
    }

    public bool HasPrUrl => PrUrl.Length > 0;
    public string PrLink => PrUrl.Replace("https://", "", StringComparison.Ordinal);

    /// <summary>Whether the whole text of the pull request is unfolded. It is what gets pushed, so it can always be read.</summary>
    public bool ShowPrText
    {
        get => _showPrText;
        private set
        {
            if (Set(ref _showPrText, value)) Raise(nameof(PrTextToggle));
        }
    }

    public string PrTextToggle => ShowPrText ? "Hide the whole text" : "Show the whole text";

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

    public bool CanAbort => _hosted && IsActive;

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

    public Command Select { get; }
    public Command AskAbort { get; }
    public Command KeepGoing { get; }
    public Command Abort { get; }
    public Command Publish { get; }
    public Command OpenPr { get; }
    public Command TogglePrText { get; }

    public void Update(RunState state, bool hosted, object? prompt)
    {
        _state = state;
        _hosted = hosted;

        // The text that is about to be pushed is read before it is, so the question for it opens it.
        if (prompt is PublishPrompt && Prompt is not PublishPrompt) ShowPrText = true;
        Prompt = prompt;
        Refresh();
    }

    /// <summary>Reads the journal and the pull request text, if they changed. Only done for the run in view.</summary>
    public void LoadDetails()
    {
        var journalPath = _store.FilePath(Id, "journal.jsonl");
        var prPath = _store.FilePath(Id, "pr.md");
        var stamp = (Stamp(journalPath), Stamp(prPath));
        if (stamp == _loaded) return;

        try
        {
            var rows = _store.ReadJournal(Id).Select(entry => (entry.Stage, Row: new JournalRow(entry))).ToList();
            _journalCount = rows.Count;
            Attention = rows.Where(row => row.Row.IsNotable).Select(row => row.Row).ToList();
            Journal = rows
                .GroupBy(row => row.Stage)
                .OrderBy(group => group.Key)
                .Select(group => new JournalGroup(
                    group.Key,
                    group.Select(row => row.Row).ToList(),
                    _openGroups.GetValueOrDefault(group.Key),
                    (stage, open) => _openGroups[stage] = open))
                .ToList();
            Raise(nameof(JournalCount));
            PrBody = File.Exists(prPath) ? RunStore.ReadShared(prPath).Trim() : "";
            _loaded = stamp;
        }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException)
        {
            // Written at this moment; the next look reads it.
        }

        // Not the whole state: a run worked here changes under our hands, and only Update may
        // take that in, since the page compares before and after it to tell the widget.
        PrMeta = Meta();
        RefreshCommands();
    }

    private void Refresh()
    {
        var interrupted = !_hosted && _state.IsInterrupted();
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

        var current = _state.Current;
        var currentName = current.Id == StageId.Publish ? "PR" : current.Id.ToString();
        foreach (var (row, stage) in Stages.Zip(_state.Stages)) row.Update(stage, frozen: !IsActive);
        TotalDuration = Durations.Text(_state.Stages.Sum(stage => IsActive ? stage.Elapsed : stage.Seconds));

        // While the run waits, what the agent did last is no longer what is going on.
        var lines = Kind == RunKind.Running ? current.Activity.TakeLast(6).ToArray() : [];
        if (!lines.SequenceEqual(_activityLines))
        {
            _activityLines = lines;
            Activity = lines.Select((line, i) => ActivityRow.From(line, i == lines.Length - 1)).ToList();
        }

        PrTitle = _state.PrTitle ?? "";
        PrUrl = _state.PrUrl ?? "";
        PrMeta = Meta();
        Cost = _state.CostUsd > 0 ? string.Create(CultureInfo.InvariantCulture, $"${_state.CostUsd:0.00}") : "";

        StatusLabel = Kind switch
        {
            RunKind.Running => currentName,
            RunKind.Waiting => "Waits for you",
            RunKind.Done => HasPrUrl ? "Pull request open" : "Done",
            RunKind.Aborted => "Aborted",
            RunKind.Interrupted => "Interrupted",
            _ => "Failed",
        };
        StatusText = StatusLabel.ToLowerInvariant();

        (Message, MessageIsBad) = Kind switch
        {
            _ when PublishError.Length > 0 => (PublishError, true),
            RunKind.Failed => (_state.Error ?? "The run failed.", true),
            RunKind.Interrupted => ("The program that worked this run has ended. Start the task again to go on.", true),
            RunKind.Waiting when !_hosted => ($"Waits for you in the terminal it was started in: {current.Detail}", false),
            RunKind.Done when !HasPrUrl => ($"Nothing was pushed. The work is on the branch {_state.Branch}.", false),
            _ => ("", false),
        };

        if (!CanAbort) IsAbortAsked = false;
        RefreshCommands();
    }

    private string Meta()
    {
        var parts = new List<string>();
        if (Closes().Match(PrBody) is { Success: true } closes) parts.Add($"{closes.Groups[1].Value} #{closes.Groups[2].Value}");
        if (_state.Commits > 0)
            parts.Add($"{_state.Commits} commit{(_state.Commits == 1 ? "" : "s")} {_state.HeadCommit}".TrimEnd());
        if (_state.FilesChanged > 0)
            parts.Add($"{_state.FilesChanged} changed file{(_state.FilesChanged == 1 ? "" : "s")}");
        return string.Join("  ·  ", parts);
    }

    private void RefreshCommands()
    {
        Raise(nameof(CanAbort), nameof(ShowsAbort), nameof(CanPublish), nameof(IsActive), nameof(IsHosted));
        AskAbort.Refresh();
        Abort.Refresh();
        Publish.Refresh();
    }

    private static DateTime Stamp(string path) => File.Exists(path) ? File.GetLastWriteTimeUtc(path) : default;

    [GeneratedRegex(@"\b(Closes|Fixes|Resolves) #(\d+)", RegexOptions.IgnoreCase)]
    private static partial Regex Closes();
}
