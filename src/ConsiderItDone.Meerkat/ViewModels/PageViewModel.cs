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
/// The page of the widget. Without a run in view it asks what should be done, and lists the runs
/// below as a list of chats: at the top those that need the user, because they wait for an answer,
/// were interrupted, or ended while nobody looked; then those at work. What ended and was looked at waits in a menu
/// behind the clock next to the heading; what was aborted is not shown at all. Runs work side by
/// side; one of them is in view at a time, as a conversation, and back leads to the list. A run
/// that is started joins the list as well: no start opens it, so that the next task can be written
/// meanwhile. It knows the runs of this Meerkat from the host and all others, such as those started
/// at a terminal, from disk. Below the runs, where a queue is set, are the tasks waiting in it for
/// the repositories here (<see cref="Queue"/>).
/// </summary>
public sealed class PageViewModel : Observable
{
    private const int Shown = 30;

    private readonly RunStore _store;
    private readonly RunHost _host;
    private readonly Action<Uri> _openUrl;
    private readonly HttpClient? _http;
    private IReadOnlyList<RunState> _onDisk = [];
    private RunViewModel? _selected;
    private RepositoryChoice? _repository;
    private string _taskText = "";
    private string _startMessage = "";
    private bool _starting;
    private string _query = "";
    private bool _earlierOpen;

    /// <param name="http">For tests: what speaks to the queue. The client of the process otherwise.</param>
    public PageViewModel(RunStore store, RunHost host, Action<Uri> openUrl, HttpClient? http = null)
    {
        _store = store;
        _host = host;
        _openUrl = openUrl;
        _http = http;
        Start = new Command(() => _ = StartFromPageAsync(), () => CanStart);
        Queue = new QueueViewModel(store, (repository, task, link) => StartAsync(repository, task, link), openUrl, http);
        _host.Changed += Merge;
    }

    /// <summary>The section below the runs with the open tasks of the queue for the repositories here.</summary>
    public QueueViewModel Queue { get; }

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
        if (Selected is null || !Unseen.Remove(Selected.Id)) return;
        Selected.IsUnseen = false;
        RefreshList();
        RunsChanged?.Invoke();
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
            Raise(nameof(HasSelected), nameof(IsComposing), nameof(ShowsEarlier));
            IsEarlierOpen = false;
            RefreshList();
            if (value is null) return;
            value.LoadDetails();
            if (IsWatched()) MarkSeen();
        }
    }

    public bool HasSelected => Selected is not null;

    /// <summary>True while no run is in view: the page asks what should be done, and lists the runs.</summary>
    public bool IsComposing => Selected is null;

    /// <summary>Back to the field for a task and the list of runs. A run at work goes on meanwhile.</summary>
    public void NewRun() => Selected = null;

    // ---- The list of runs --------------------------------------------------------------------

    /// <summary>What the list is narrowed to: a part of the name, the task, the repository or the branch of a run.</summary>
    public string Query
    {
        get => _query;
        set
        {
            if (Set(ref _query, value ?? "")) RefreshList();
        }
    }

    /// <summary>
    /// At the top of the list: the runs that wait for an answer, then those that ended, done or
    /// failed, while nobody looked, so that each is looked at once. The newest first.
    /// </summary>
    public IReadOnlyList<RunViewModel> Attention { get; private set; } = [];

    /// <summary>The runs at work, below those that need the user, the one that spoke last first.</summary>
    public IReadOnlyList<RunViewModel> Working { get; private set; } = [];

    /// <summary>A heading between the two, where both have runs in them.</summary>
    public bool ShowsWorkingHeading => Attention.Count > 0 && Working.Count > 0;

    /// <summary>Whether the list has runs at all: those at work, and those that need the user.</summary>
    public bool ShowsList { get; private set; }

    /// <summary>The search finds nothing.</summary>
    public bool HasNoMatch => ShowsList && Attention.Count == 0 && Working.Count == 0;

    /// <summary>The runs that ended, well or badly, and were looked at: in a menu behind the clock next to the heading, the newest first.</summary>
    public IReadOnlyList<RunViewModel> Earlier { get; private set; } = [];

    public int EarlierCount => Earlier.Count;

    /// <summary>The clock is next to the field for a task, where there are earlier runs; a run in view has no use for it.</summary>
    public bool ShowsEarlier => IsComposing && Earlier.Count > 0;

    /// <summary>Whether the menu of earlier runs is open. Choosing one of them closes it.</summary>
    public bool IsEarlierOpen
    {
        get => _earlierOpen;
        set => Set(ref _earlierOpen, value);
    }

    /// <summary>
    /// The runs that wait for an answer besides the one in view. Only one run is in view, so these
    /// are named above it: a run that waits for an answer must not wait unseen.
    /// </summary>
    public IReadOnlyList<RunViewModel> Others { get; private set; } = [];

    public bool HasOthers => Others.Count > 0;

    private void RefreshList()
    {
        // A run that was aborted is left out, here and behind the clock: whoever aborted it is done
        // with it. Of the others, the list holds those at work and those that need the user, as a
        // list of chats; what ended and was looked at is behind the clock.
        var kept = Runs.Where(run => !run.IsStopped).ToList();
        var listed = kept.Where(run => run.IsActive || run.NeedsYou).ToList();
        var earlier = kept.Except(listed).OrderByDescending(run => run.LastTime).ToList();
        if (!earlier.SequenceEqual(Earlier))
        {
            Earlier = earlier;
            Raise(nameof(Earlier), nameof(EarlierCount), nameof(ShowsEarlier));
        }

        if (ShowsList != listed.Count > 0)
        {
            ShowsList = listed.Count > 0;
            Raise(nameof(ShowsList), nameof(HasNoMatch));
        }

        // What waits for an answer holds the work up, so it comes before what is only to be looked at.
        var query = Query.Trim();
        var found = listed.Where(run => run.Matches(query)).ToList();
        var attention = found
            .Where(run => run.NeedsYou)
            .OrderByDescending(run => run.IsWaiting)
            .ThenByDescending(run => run.LastTime)
            .ToList();
        var working = found.Where(run => !run.NeedsYou).OrderByDescending(run => run.LastTime).ToList();

        // A list that is put anew draws its rows anew: only when the runs in it, or their order, changed.
        var listChanged = false;
        if (!attention.SequenceEqual(Attention))
        {
            Attention = attention;
            listChanged = true;
            Raise(nameof(Attention));
        }

        if (!working.SequenceEqual(Working))
        {
            Working = working;
            listChanged = true;
            Raise(nameof(Working));
        }

        if (listChanged) Raise(nameof(ShowsWorkingHeading), nameof(HasNoMatch));

        var others = Selected is null ? [] : Runs.Where(run => run != Selected && run.IsWaiting).ToList();
        if (!others.SequenceEqual(Others))
        {
            Others = others;
            Raise(nameof(Others), nameof(HasOthers));
        }
    }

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
    /// before the run is in the list. The field says meanwhile that something happens.
    /// </summary>
    public bool IsStarting
    {
        get => _starting;
        private set
        {
            if (Set(ref _starting, value)) Start.Refresh();
        }
    }

    public bool CanStart => !IsStarting && Repository is not null && TaskText.Trim().Length > 0;

    public Command Start { get; }

    /// <summary>Says which repository the user chose in the menu, so that it is still chosen when Meerkat starts again.</summary>
    public event Action<string>? RepositoryChosen;

    /// <summary>The repository the user chose in the menu.</summary>
    public void Choose(RepositoryChoice choice)
    {
        Repository = choice;
        RepositoryChosen?.Invoke(choice.Path);
    }

    /// <param name="last">The repository chosen last time, which is chosen again while it is among them.</param>
    public void SetRepositories(IReadOnlyList<string> paths, string? last = null)
    {
        var chosen = Repository?.Path ?? last;
        Repositories.Clear();
        foreach (var path in paths) Repositories.Add(new RepositoryChoice(path));
        Repository = Repositories.FirstOrDefault(r => Same(r.Path, chosen)) ?? Repositories.FirstOrDefault();
        Raise(nameof(HasRepositories));
        Queue.SetRepositories(Repositories);
    }

    private static bool Same(string path, string? other) =>
        other is not null && string.Equals(
            Path.TrimEndingDirectorySeparator(path), Path.TrimEndingDirectorySeparator(other),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>
    /// Starts a run in this Meerkat. It joins the list like every other run and is not brought into
    /// view: the user opens it from its row. Throws with a reason for the user when it cannot.
    /// </summary>
    /// <param name="queue">The task of the queue the run works, which is told how it ended; null for any other run.</param>
    public async Task<RunViewModel> StartAsync(string repository, string task, QueueLink? queue = null)
    {
        var state = await _host.StartAsync(repository, task, queue);
        Merge();
        return Runs.First(r => r.Id == state.Id);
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
                    state, _store, r => Selected = r, r => _host.Abort(r.Id), r => _ = PublishAsync(r), _openUrl, (r, task) => _ = StartFromAsync(r, task), NewRun,
                    (r, text) => _ = SayAsync(r, text), r => _ = ResumeAsync(r));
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

            // What ended while nobody looked calls for the user in the list until it is looked at.
            run.IsUnseen = Unseen.Contains(run.Id);
        }

        foreach (var gone in Runs.Where(run => states.All(state => state.Id != run.Id)).ToList())
        {
            Runs.Remove(gone);
            Unseen.Remove(gone.Id);
            changed = true;
        }

        // Runs work side by side, and none is brought into view by itself: what needs the user
        // stands at the top of the list, and the status bar says so.
        if (Selected is not null && !Runs.Contains(Selected)) Selected = null;
        Selected?.LoadDetails();
        RefreshList();
        Raise(nameof(HasRuns));
        if (changed) RunsChanged?.Invoke();
    }

    private async Task StartFromPageAsync()
    {
        if (Repository is null) return;
        IsStarting = true;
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

    /// <summary>
    /// Starts a new run in the repository of the one given: its own task again where no task is
    /// given, or what it left open. A task of the queue started again goes on with the new run,
    /// which tells the queue how it ended; the old one, aborted or resumed later, no longer does.
    /// Once it is set up, the page goes back to the list, where the new run is at work; it is not
    /// brought into view. A start that fails leaves the run in view, which says why.
    /// </summary>
    private async Task StartFromAsync(RunViewModel run, string? task)
    {
        // Setting a run up takes a moment, in which the button is still there: a second click is no second run.
        if (IsStarting) return;
        IsStarting = true;
        try
        {
            var queue = task is null ? run.State.Queue : null;
            await StartAsync(run.State.RepoPath, task ?? run.State.Task, queue);
            if (queue is not null) Unlink(run);

            // Whoever turned to another run meanwhile stays with it.
            if (Selected == run) NewRun();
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

    /// <summary>Takes the task of the queue from a run whose task another run works now.</summary>
    private void Unlink(RunViewModel run)
    {
        run.State.Queue = null;
        if (_store.Load(run.Id) is { Queue: not null } saved)
        {
            saved.Queue = null;
            _store.Save(saved);
        }
    }

    /// <summary>
    /// Takes a run that was interrupted or failed up again where it stopped, in this Meerkat. It
    /// stays where it is in the page; what it asks comes there as it would have.
    /// </summary>
    internal async Task ResumeAsync(RunViewModel run)
    {
        // Setting it up reads the disk, in which the button is still there: a second click is no second resume.
        if (run.IsResuming) return;
        run.IsResuming = true;
        run.PublishError = "";
        try
        {
            await _host.ResumeAsync(run.State);
        }
        catch (Exception e) when (e is PipelineException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            run.PublishError = e.Message;
        }
        finally
        {
            run.IsResuming = false;
        }

        Merge();
    }

    /// <summary>
    /// What the user wrote to a run, where it belongs: as the answer to what the run asks right now,
    /// to the agent at work, or to a run that is done, which takes it up again.
    /// </summary>
    internal async Task SayAsync(RunViewModel run, string text)
    {
        switch (run.Prompt)
        {
            case QuestionsPrompt questions:
                // An answer in the user's own words, to the first question not yet answered in them;
                // with the last of them, all are answered.
                var open = questions.Items.Where(item => item.Own.Trim().Length == 0).ToList();
                if (open.Count > 0) open[0].Own = text;
                if (open.Count <= 1 && questions.Submit.CanExecute(null)) questions.Submit.Execute(null);
                return;
            case PlanPrompt plan:
                plan.Feedback = text;
                plan.Revise.Execute(null);
                return;
            case PermissionPrompt permission:
                permission.Reason = text;
                permission.Deny.Execute(null);
                return;
        }

        if (_host.Say(run.Id, text)) return;
        if (run.Kind != RunKind.Done) return;

        run.PublishError = "";
        try
        {
            await _host.ContinueAsync(run.State, text);
        }
        catch (Exception e) when (e is PipelineException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            run.PublishError = e.Message;
        }

        Merge();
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
                var queue = state.Queue is { } link ? QueueClient.To(link.Server, config, _http) : null;
                await Publisher.PublishLaterAsync(_store, config, state, _ => { }, CancellationToken.None, queue);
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
