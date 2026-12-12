using System.Globalization;
using ConsiderItDone.Core;

namespace ConsiderItDone.Meerkat.ViewModels;

public enum RunKind { Running, Waiting, Done, Failed, Aborted, Interrupted }

/// <summary>One step of the pipeline as a row of the page.</summary>
public sealed class StageRow : Observable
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

    /// <summary>A glyph of the icon font of the theme.</summary>
    public string Icon => _status switch
    {
        StageStatus.Done => "",
        StageStatus.Running => "",
        StageStatus.Waiting => "",
        StageStatus.Failed => "",
        StageStatus.Skipped => "",
        _ => "",
    };

    public bool IsDone => _status == StageStatus.Done;
    public bool IsRunning => _status == StageStatus.Running;
    public bool IsWaiting => _status == StageStatus.Waiting;
    public bool IsFailed => _status == StageStatus.Failed;

    /// <summary>False for a stage the run has not reached yet, which is shown pale.</summary>
    public bool IsTouched
    {
        get => _touched;
        private set => Set(ref _touched, value);
    }

    public void Update(StageState stage, bool frozen)
    {
        // A run nobody works any more shows no stage as running.
        var stuck = frozen && stage.Status is StageStatus.Running or StageStatus.Waiting;
        var status = stuck ? StageStatus.Failed : stage.Status;
        if (Set(ref _status, status, nameof(Icon))) Raise(nameof(IsDone), nameof(IsRunning), nameof(IsWaiting), nameof(IsFailed));

        IsTouched = stage.Round > 0;
        var seconds = frozen ? stage.Seconds : stage.Elapsed;
        var duration = seconds switch
        {
            < 0.05 => "",
            < 60 => string.Create(CultureInfo.InvariantCulture, $"{seconds:0}s"),
            _ => $"{(int)(seconds / 60)}m {(int)(seconds % 60):00}s",
        };
        Duration = stage.Round > 1 ? $"{duration}  ×{stage.Round}".Trim() : duration;
        Detail = stuck ? "interrupted" : stage.Detail ?? "";
    }
}

public sealed class JournalRow(JournalEntry entry)
{
    public string Kind { get; } = entry.Kind.ToString().ToLowerInvariant() + (entry.Ref is null ? "" : $" {entry.Ref}");
    public string Stage { get; } = entry.Stage == StageId.Publish ? "PR" : entry.Stage.ToString();
    public string Text { get; } = entry.Text;
    public bool IsBad { get; } = entry.Kind is JournalKind.Finding or JournalKind.Rejected;
    public bool IsGood { get; } = entry.Kind == JournalKind.Fixed;
    public bool IsNotable { get; } = entry.Kind is JournalKind.Assumption or JournalKind.Deviation or JournalKind.Open;
    public bool IsHuman { get; } = entry.Kind is JournalKind.Human or JournalKind.Answer;
}

/// <summary>A run as the page shows it: a row in the list and, when chosen, its pipeline, prompt, journal and pull request.</summary>
public sealed class RunViewModel : Observable
{
    private readonly RunStore _store;
    private RunState _state;
    private RunKind _kind;
    private bool _hosted;
    private string _statusText = "";
    private string _message = "";
    private bool _messageIsBad;
    private string _currentStage = "";
    private IReadOnlyList<string> _activity = [];
    private object? _prompt;
    private IReadOnlyList<JournalRow> _journal = [];
    private string _prTitle = "";
    private string _prBody = "";
    private string _prUrl = "";
    private string _cost = "";
    private bool _publishing;
    private string _publishError = "";
    private (DateTime Journal, DateTime Pr) _loaded;
    private bool _selected;

    public RunViewModel(
        RunState state, RunStore store, Action<RunViewModel> select, Action<RunViewModel> abort, Action<RunViewModel> publish, Action<Uri> openUrl)
    {
        Select = new Command(() => select(this));
        _store = store;
        _state = state;
        Id = state.Id;
        Task = state.Task;
        var firstLine = state.Task.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        Title = firstLine.TrimStart('#', ' ');
        Repository = Path.GetFileName(state.RepoPath.TrimEnd('\\', '/'));
        Where = $"{Repository} · {state.Branch}";
        Stages = Enum.GetValues<StageId>().Select(id => new StageRow(id)).ToList();
        Abort = new Command(() => abort(this), () => CanAbort);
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
    public string Where { get; }
    public IReadOnlyList<StageRow> Stages { get; }
    public RunState State => _state;

    public RunKind Kind
    {
        get => _kind;
        private set
        {
            if (Set(ref _kind, value)) Raise(nameof(IsRunning), nameof(IsWaiting), nameof(IsDone), nameof(IsBad), nameof(Icon));
        }
    }

    public bool IsRunning => Kind == RunKind.Running;
    public bool IsWaiting => Kind == RunKind.Waiting;
    public bool IsDone => Kind == RunKind.Done;
    public bool IsBad => Kind is RunKind.Failed or RunKind.Interrupted;
    public bool IsActive => Kind is RunKind.Running or RunKind.Waiting;

    public string Icon => Kind switch
    {
        RunKind.Running => "",
        RunKind.Waiting => "",
        RunKind.Done => "",
        RunKind.Aborted => "",
        _ => "",
    };

    public string StatusText
    {
        get => _statusText;
        private set => Set(ref _statusText, value);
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

    public string CurrentStage
    {
        get => _currentStage;
        private set => Set(ref _currentStage, value);
    }

    public IReadOnlyList<string> Activity
    {
        get => _activity;
        private set
        {
            if (_activity.SequenceEqual(value)) return;
            _activity = value;
            Raise(nameof(Activity), nameof(HasActivity));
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

    public IReadOnlyList<JournalRow> Journal
    {
        get => _journal;
        private set
        {
            if (Set(ref _journal, value)) Raise(nameof(HasJournal));
        }
    }

    public bool HasJournal => Journal.Count > 0;

    public string PrTitle
    {
        get => _prTitle;
        private set => Set(ref _prTitle, value);
    }

    public string PrBody
    {
        get => _prBody;
        private set
        {
            if (Set(ref _prBody, value)) Raise(nameof(HasPr));
        }
    }

    public bool HasPr => PrBody.Length > 0;

    public string PrUrl
    {
        get => _prUrl;
        private set
        {
            if (Set(ref _prUrl, value)) Raise(nameof(HasPrUrl));
        }
    }

    public bool HasPrUrl => PrUrl.Length > 0;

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

    /// <summary>A run that ended with a pull request text that was never pushed.</summary>
    public bool CanPublish => Kind == RunKind.Done && HasPr && !HasPrUrl && !IsPublishing;

    /// <summary>True for the run the page shows in detail.</summary>
    public bool IsSelected
    {
        get => _selected;
        set => Set(ref _selected, value);
    }

    public Command Select { get; }
    public Command Abort { get; }
    public Command Publish { get; }
    public Command OpenPr { get; }

    public void Update(RunState state, bool hosted, object? prompt)
    {
        _state = state;
        _hosted = hosted;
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
            Journal = _store.ReadJournal(Id).Select(entry => new JournalRow(entry)).ToList();
            PrBody = File.Exists(prPath) ? RunStore.ReadShared(prPath).Trim() : "";
            _loaded = stamp;
        }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException)
        {
            // Written at this moment; the next look reads it.
        }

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
        CurrentStage = current.Id == StageId.Publish ? "PR" : current.Id.ToString();
        foreach (var (row, stage) in Stages.Zip(_state.Stages)) row.Update(stage, frozen: !IsActive);
        // While the run waits, what the agent did last is no longer what is going on.
        Activity = Kind == RunKind.Running ? current.Activity : [];

        StatusText = Kind switch
        {
            RunKind.Running => CurrentStage.ToLowerInvariant(),
            RunKind.Waiting => "waits for you",
            RunKind.Done => HasPrUrl || _state.PrUrl is not null ? "pull request open" : "done",
            RunKind.Aborted => "aborted",
            RunKind.Interrupted => "interrupted",
            _ => "failed",
        };

        PrTitle = _state.PrTitle ?? "";
        PrUrl = _state.PrUrl ?? "";
        Cost = _state.CostUsd > 0 ? string.Create(CultureInfo.InvariantCulture, $"${_state.CostUsd:0.00}") : "";

        (Message, MessageIsBad) = Kind switch
        {
            _ when PublishError.Length > 0 => (PublishError, true),
            RunKind.Failed => (_state.Error ?? "The run failed.", true),
            RunKind.Interrupted => ("The program that worked this run has ended. Start the task again to go on.", true),
            RunKind.Waiting when !_hosted => ($"Waits for you in the terminal it was started in: {current.Detail}", false),
            RunKind.Done when !HasPrUrl => ($"Nothing was pushed. The work is on the branch {_state.Branch}.", false),
            _ => ("", false),
        };

        RefreshCommands();
    }

    private void RefreshCommands()
    {
        Raise(nameof(CanAbort), nameof(CanPublish), nameof(IsActive), nameof(IsHosted));
        Abort.Refresh();
        Publish.Refresh();
    }

    private static DateTime Stamp(string path) => File.Exists(path) ? File.GetLastWriteTimeUtc(path) : default;
}
