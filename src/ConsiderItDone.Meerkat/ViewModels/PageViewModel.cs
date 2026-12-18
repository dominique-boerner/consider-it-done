using System.Collections.ObjectModel;
using ConsiderItDone.Core;

namespace ConsiderItDone.Meerkat.ViewModels;

/// <summary>A repository runs can be started in, as the user entered it in the settings.</summary>
public sealed class RepositoryChoice(string path) : Observable
{
    private bool _isChosen;

    public string Path { get; } = path;

    public string Name { get; } = System.IO.Path.GetFileName(path.TrimEnd('\\', '/'));

    /// <summary>The one the next run is started in; the menu of the field marks it.</summary>
    public bool IsChosen
    {
        get => _isChosen;
        set => Set(ref _isChosen, value);
    }

    public override string ToString() => Name;
}

/// <summary>
/// The page of the widget. It shows one thing at a time, the one that counts now: the field for a
/// task, the run at work or its question, or what came of it. Earlier runs wait in a menu next to
/// the field for a task. It knows the runs of this Meerkat from the host and all others, such as
/// those started at a terminal, from disk.
/// </summary>
public sealed class PageViewModel : Observable
{
    private const int Shown = 30;

    private readonly RunStore _store;
    private readonly RunHost _host;
    private readonly Action<Uri> _openUrl;
    private IReadOnlyList<RunState> _onDisk = [];
    private RunViewModel? _selected;
    private RepositoryChoice? _repository;
    private string _taskText = "";
    private string _startMessage = "";
    private bool _starting;
    private bool _earlierOpen;
    private IReadOnlyList<RunViewModel> _earlier = [];

    public PageViewModel(RunStore store, RunHost host, Action<Uri> openUrl)
    {
        _store = store;
        _host = host;
        _openUrl = openUrl;
        Start = new Command(() => _ = StartFromPageAsync(), () => CanStart);
        _host.Changed += Merge;
    }

    /// <summary>Raised when the runs changed in a way the status bar may show.</summary>
    public event Action? RunsChanged;

    public ObservableCollection<RunViewModel> Runs { get; } = [];
    public ObservableCollection<RepositoryChoice> Repositories { get; } = [];
    public bool HasRepositories => Repositories.Count > 0;
    public bool HasRuns => Runs.Count > 0;

    /// <summary>The runs that ended, well or badly, and that the user has not looked at since.</summary>
    public HashSet<string> Unseen { get; } = [];

    /// <summary>
    /// Whether the user has the page before them right now. The run in view is chosen for them as
    /// often as by them, so that it is chosen does not mean that anybody saw how it ended.
    /// </summary>
    public Func<bool> IsWatched { get; set; } = () => false;

    /// <summary>Called when the user looks at the page: what the run in view came to is seen now.</summary>
    public void MarkSeen()
    {
        if (Selected is not null && Unseen.Remove(Selected.Id)) RunsChanged?.Invoke();
    }

    public RunViewModel? Selected
    {
        get => _selected;
        set
        {
            var previous = _selected;
            if (!Set(ref _selected, value)) return;
            if (previous is not null) previous.IsSelected = false;
            if (value is not null) value.IsSelected = true;
            Raise(nameof(HasSelected), nameof(IsComposing));
            IsEarlierOpen = false;
            RefreshEarlier();
            if (value is null) return;
            value.LoadDetails();
            if (IsWatched()) MarkSeen();
        }
    }

    public bool HasSelected => Selected is not null;

    /// <summary>True while no run is in view: the page asks what should be done.</summary>
    public bool IsComposing => Selected is null;

    /// <summary>The runs that are not in view, the newest first.</summary>
    public IReadOnlyList<RunViewModel> Earlier
    {
        get => _earlier;
        private set
        {
            if (Set(ref _earlier, value)) Raise(nameof(EarlierCount), nameof(ShowsEarlier));
        }
    }

    public int EarlierCount => Earlier.Count;

    /// <summary>Earlier runs are offered next to the field for a task, in a menu; a run in view has no use for them.</summary>
    public bool ShowsEarlier => IsComposing && Earlier.Count > 0;

    /// <summary>Whether the menu of earlier runs is open. Choosing one of them closes it.</summary>
    public bool IsEarlierOpen
    {
        get => _earlierOpen;
        set => Set(ref _earlierOpen, value);
    }

    /// <summary>Back to the field for a task. A run at work stays in view: it is the one thing that counts.</summary>
    public void NewRun()
    {
        if (Selected?.IsActive != true) Selected = null;
    }

    private void RefreshEarlier()
    {
        var earlier = Runs.Where(run => run != Selected).ToList();
        if (!earlier.SequenceEqual(Earlier)) Earlier = earlier;
        var others = earlier.Where(run => run.IsActive).OrderByDescending(run => run.IsWaiting).ToList();
        if (!others.SequenceEqual(Others))
        {
            Others = others;
            Raise(nameof(Others), nameof(HasOthers));
        }

        Raise(nameof(ShowsEarlier));
    }

    /// <summary>
    /// The runs that are at work or wait besides the one in view. The page shows one run at a time,
    /// so these are named above it: a run that waits for an answer must not wait unseen.
    /// </summary>
    public IReadOnlyList<RunViewModel> Others { get; private set; } = [];

    public bool HasOthers => Others.Count > 0;

    public RepositoryChoice? Repository
    {
        get => _repository;
        set
        {
            if (!Set(ref _repository, value)) return;
            foreach (var choice in Repositories) choice.IsChosen = choice == value;
            Start.Refresh();
        }
    }

    public string TaskText
    {
        get => _taskText;
        set
        {
            if (Set(ref _taskText, value ?? "")) Start.Refresh();
        }
    }

    public string StartMessage
    {
        get => _startMessage;
        private set
        {
            if (Set(ref _startMessage, value)) Raise(nameof(HasStartMessage));
        }
    }

    public bool HasStartMessage => StartMessage.Length > 0;

    /// <summary>
    /// While a run is set up: the repository is read and a worktree added, which takes a moment
    /// before the run can be shown. The field says meanwhile that something happens.
    /// </summary>
    public bool IsStarting
    {
        get => _starting;
        private set
        {
            if (Set(ref _starting, value)) Start.Refresh();
        }
    }

    public bool CanStart => !IsStarting && Repository is not null && (LookAtTheLight is not null || TaskText.Trim().Length > 0);

    // TEMPORARY, to look at the light round the field in Meerkat: a click turns it for this long and
    // starts no run. Set to null by the tests; to be taken out before this is committed.
    public static TimeSpan? LookAtTheLight { get; set; } = TimeSpan.FromSeconds(10);

    public Command Start { get; }

    public void SetRepositories(IReadOnlyList<string> paths)
    {
        var chosen = Repository?.Path;
        Repositories.Clear();
        foreach (var path in paths) Repositories.Add(new RepositoryChoice(path));
        Repository = Repositories.FirstOrDefault(r => r.Path == chosen) ?? Repositories.FirstOrDefault();
        Raise(nameof(HasRepositories));
    }

    /// <summary>Starts a run in this Meerkat and brings it into view. Throws with a reason for the user when it cannot.</summary>
    public async Task<RunViewModel> StartAsync(string repository, string task)
    {
        var state = await _host.StartAsync(repository, task);
        Merge();
        var run = Runs.First(r => r.Id == state.Id);
        Selected = run;
        return run;
    }

    /// <summary>Takes what is on disk right now. Called with what a background read found.</summary>
    public void Apply(IReadOnlyList<RunState> onDisk)
    {
        _onDisk = onDisk;
        Merge();
    }

    /// <summary>Reads the newest runs from disk. Safe on any thread.</summary>
    public static IReadOnlyList<RunState> Read(RunStore store)
    {
        if (!Directory.Exists(store.RunsDir)) return [];
        return Directory.GetDirectories(store.RunsDir)
            .Select(Path.GetFileName)
            .OfType<string>()
            .OrderByDescending(name => name, StringComparer.Ordinal) // the id starts with the time
            .Take(Shown)
            .Select(store.Load)
            .OfType<RunState>()
            .ToList();
    }

    private void Merge()
    {
        // What this Meerkat works itself is known first hand; the file on disk may be a moment behind.
        var hosted = _host.States.ToDictionary(state => state.Id);
        var states = hosted.Values
            .Concat(_onDisk.Where(state => !hosted.ContainsKey(state.Id)))
            .OrderByDescending(state => state.CreatedAt)
            .Take(Shown)
            .ToList();

        var changed = false;
        for (var i = 0; i < states.Count; i++)
        {
            var state = states[i];
            var run = Runs.FirstOrDefault(r => r.Id == state.Id);
            var known = run is not null;
            if (run is null)
            {
                run = new RunViewModel(
                    state, _store, r => Selected = r, r => _host.Abort(r.Id), r => _ = PublishAsync(r), _openUrl, r => _ = RetryAsync(r), NewRun);
                Runs.Insert(Math.Min(i, Runs.Count), run);
                changed = true;
            }

            var before = (run.Kind, run.StatusText);
            run.Update(state, hosted.ContainsKey(state.Id), _host.PromptOf(state.Id));
            if (before != (run.Kind, run.StatusText))
            {
                changed = true;

                // Seen to end just now, as opposed to found ended when Meerkat started.
                var ended = run.Kind is RunKind.Failed or RunKind.Done or RunKind.Interrupted;
                if (known && ended && before.Kind is RunKind.Running or RunKind.Waiting && !(run == Selected && IsWatched()))
                    Unseen.Add(run.Id);
            }
        }

        foreach (var gone in Runs.Where(run => states.All(state => state.Id != run.Id)).ToList())
        {
            Runs.Remove(gone);
            Unseen.Remove(gone.Id);
            changed = true;
        }

        // One run at a time: one that is at work, or waits, is what the page shows. What ended
        // stays in view until the user turns to something else; nothing that ended earlier is
        // brought up by itself.
        if (Selected is not null && !Runs.Contains(Selected)) Selected = null;
        if (Selected?.IsActive != true
            && Runs.Where(run => run.IsActive).OrderByDescending(run => run.IsWaiting).ThenByDescending(run => run.IsHosted).FirstOrDefault() is { } active)
        {
            Selected = active;
        }

        Selected?.LoadDetails();
        RefreshEarlier();
        Raise(nameof(HasRuns));
        if (changed) RunsChanged?.Invoke();
    }

    private async Task StartFromPageAsync()
    {
        if (Repository is null) return;
        IsStarting = true;
        if (LookAtTheLight is { } look)
        {
            await Task.Delay(look);
            IsStarting = false;
            return;
        }

        StartMessage = "";
        try
        {
            await StartAsync(Repository.Path, TaskText);
            TaskText = "";
        }
        catch (Exception e) when (e is PipelineException or IOException or UnauthorizedAccessException)
        {
            StartMessage = e.Message;
        }
        finally
        {
            IsStarting = false;
        }
    }

    /// <summary>Starts the task of a run that did not get to its end once more, where it was started.</summary>
    private async Task RetryAsync(RunViewModel run)
    {
        // Setting a run up takes a moment, in which the button is still there: a second click is no second run.
        if (IsStarting) return;
        IsStarting = true;
        try
        {
            await StartAsync(run.State.RepoPath, run.Task);
        }
        catch (Exception e) when (e is PipelineException or IOException or UnauthorizedAccessException)
        {
            run.PublishError = e.Message;
        }
        finally
        {
            IsStarting = false;
        }
    }

    private async Task PublishAsync(RunViewModel run)
    {
        run.PublishError = "";
        run.IsPublishing = true;
        try
        {
            var state = run.State;
            await System.Threading.Tasks.Task.Run(async () =>
            {
                var config = CidConfig.Load(_store, state.RepoPath);
                await Publisher.PublishLaterAsync(_store, config, state, _ => { }, CancellationToken.None);
            });
        }
        catch (PipelineException e)
        {
            run.PublishError = e.Message;
        }
        finally
        {
            run.IsPublishing = false;
            Merge();
        }
    }
}
