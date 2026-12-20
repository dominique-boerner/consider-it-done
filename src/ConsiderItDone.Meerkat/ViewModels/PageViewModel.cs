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

/// <summary>An image that comes with the next task, such as a mockup: a chip below the field, which × takes away again.</summary>
public sealed class AttachedImage
{
    public AttachedImage(string path, Action<AttachedImage> remove)
    {
        Path = path;
        Name = System.IO.Path.GetFileName(path);
        Remove = new Command(() => remove(this));
    }

    public string Path { get; }
    public string Name { get; }
    public Command Remove { get; }
}

/// <summary>
/// The runs at work in one repository, a part of the list of runs. Where the runs in the list work
/// in more than one repository, each part is under a heading with the name of its repository.
/// </summary>
public sealed class RunGroup(string path) : Observable
{
    private readonly string _folder = System.IO.Path.GetFileName(path.TrimEnd('\\', '/'));
    private string? _name;
    private IReadOnlyList<RunViewModel> _runs = [];
    private bool _showsHeading;

    /// <summary>The root of the repository its runs work in, as they name it; the tooltip of the heading.</summary>
    public string Path { get; } = path;

    /// <summary>
    /// The name of the repository's folder, as its runs name it. Where two parts of the list have
    /// the same, as two clones of one project would, the whole path tells them apart.
    /// </summary>
    public string Name => _name ?? _folder;

    /// <summary>Its runs at work, in the order of the list: the one that spoke last first.</summary>
    public IReadOnlyList<RunViewModel> Runs => _runs;

    /// <summary>How many rows the part has, next to its name: the runs at work in the repository that the search leaves.</summary>
    public int Count => _runs.Count;

    /// <summary>The heading with the name, where the runs in the list work in more than one repository.</summary>
    public bool ShowsHeading
    {
        get => _showsHeading;
        private set => Set(ref _showsHeading, value);
    }

    /// <summary>
    /// Takes the runs of the part and how it is headed. The runs are put anew only when they, or
    /// their order, changed: a list that is put anew draws its rows anew.
    /// </summary>
    internal void Update(IReadOnlyList<RunViewModel> runs, bool showsHeading, bool byPath)
    {
        if (!runs.SequenceEqual(_runs))
        {
            _runs = runs;
            Raise(nameof(Runs), nameof(Count));
        }

        ShowsHeading = showsHeading;
        var name = byPath ? Path : null;
        if (name == _name) return;
        _name = name;
        Raise(nameof(Name));
    }

    public override string ToString() => Name;
}

/// <summary>
/// The page of the widget. Without a run in view it asks what should be done, and lists the runs
/// below as a list of chats: at the top those that need the user, because they wait for an answer,
/// were interrupted, have a pull request with conflicts, or ended while nobody looked; then those
/// at work. Where the runs in the list work in more than one repository, those at work are grouped by their repository, under its
/// name, and each of those that need the user names its own. What ended and was looked at waits in a menu
/// behind the clock next to the heading; what was aborted is not shown at all. Left of the clock, a
/// pill says how much of the limits of the user's Claude plan is left. Runs work side by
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
        Queue = new QueueViewModel(store, (repository, task, link, images) => StartAsync(repository, task, images, link), openUrl, http);
        Images.CollectionChanged += (_, _) => Raise(nameof(HasImages));
        Usage.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(UsageViewModel.IsKnown)) Raise(nameof(ShowsUsage));
        };
        _host.Changed += Merge;
    }

    /// <summary>The section below the runs with the open tasks of the queue for the repositories here.</summary>
    public QueueViewModel Queue { get; }

    /// <summary>
    /// How much of the limits of the user's Claude plan is left, as Claude Code last reported it with
    /// the steps of the agents of any run: a pill left of the clock, with a menu of its own.
    /// </summary>
    public UsageViewModel Usage { get; } = new();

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
            Raise(nameof(HasSelected), nameof(IsComposing), nameof(ShowsEarlier), nameof(ShowsUsage));
            IsEarlierOpen = false;
            Usage.IsOpen = false;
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

    /// <summary>
    /// Whether the runs in the list, those that need the user and those at work, work in more than
    /// one repository. Taken before the search, so that the list keeps its looks while the user types.
    /// </summary>
    public bool ShowsRepositories { get; private set; }

    /// <summary>
    /// The runs at work, by the repository they work in: the one whose run spoke last first, and in
    /// each the runs in the order of <see cref="Working" />. With one repository, one part without a heading.
    /// </summary>
    public IReadOnlyList<RunGroup> WorkingGroups { get; private set; } = [];

    /// <summary>Whether the list has runs at all: those at work, and those that need the user.</summary>
    public bool ShowsList { get; private set; }

    /// <summary>The search finds nothing.</summary>
    public bool HasNoMatch => ShowsList && Attention.Count == 0 && Working.Count == 0;

    /// <summary>The runs that ended, well or badly, and were looked at: in a menu behind the clock next to the heading, the newest first.</summary>
    public IReadOnlyList<RunViewModel> Earlier { get; private set; } = [];

    public int EarlierCount => Earlier.Count;

    /// <summary>The clock is next to the field for a task, where there are earlier runs; a run in view has no use for it.</summary>
    public bool ShowsEarlier => IsComposing && Earlier.Count > 0;

    /// <summary>
    /// Whether the menu of earlier runs is open. Choosing one of them closes it. Opened, it reads
    /// anew how many runs needed no correction (<see cref="CorrectionLine"/>).
    /// </summary>
    public bool IsEarlierOpen
    {
        get => _earlierOpen;
        set
        {
            if (Set(ref _earlierOpen, value) && value) _ = RefreshCorrectionsAsync();
        }
    }

    /// <summary>
    /// At the top of the menu of earlier runs: how many runs of every repository needed no
    /// correction after their end in the last 30 days, as cid stats says it. Empty while it is not
    /// read yet, and where no run counts.
    /// </summary>
    public string CorrectionLine
    {
        get => _correctionLine;
        private set
        {
            if (Set(ref _correctionLine, value)) Raise(nameof(ShowsCorrectionLine));
        }
    }

    public bool ShowsCorrectionLine => CorrectionLine.Length > 0;

    private string _correctionLine = "";
    private bool _readingCorrections;

    /// <summary>
    /// Reads the runs of the last 30 days for <see cref="CorrectionLine"/>, away from the screen: it
    /// reads the journal of each, so it is done when the menu opens, and not with every look at disk.
    /// </summary>
    internal async Task RefreshCorrectionsAsync()
    {
        if (_readingCorrections) return;
        _readingCorrections = true;
        try
        {
            var stats = await Task.Run(() => RunStats.Read(_store, DateTimeOffset.Now));
            CorrectionLine = stats.Sentence.Length > 0 ? stats.Sentence + "." : "";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The next time the menu opens reads again.
        }
        finally
        {
            _readingCorrections = false;
        }
    }

    /// <summary>The pill is next to the heading of the field for a task, once there is a report; a run in view has no use for it.</summary>
    public bool ShowsUsage => IsComposing && Usage.IsKnown;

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

        // Runs of more than one repository are told apart by it. Mostly there is one, and the list
        // looks as if there were no repositories at all.
        var showsRepositories = listed.Select(RepositoryOf).Distinct(PathComparer).Skip(1).Any();
        if (ShowsRepositories != showsRepositories)
        {
            ShowsRepositories = showsRepositories;
            Raise(nameof(ShowsRepositories));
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

        RefreshGroups(working, listed.Where(run => !run.NeedsYou));

        // What needs the user stays one part across all repositories, so each of its rows says which.
        foreach (var run in Runs) run.NamesRepository = ShowsRepositories && Attention.Contains(run);

        var others = Selected is null ? [] : Runs.Where(run => run != Selected && run.IsWaiting).ToList();
        if (!others.SequenceEqual(Others))
        {
            Others = others;
            Raise(nameof(Others), nameof(HasOthers));
        }
    }

    /// <param name="working">The runs at work that the search leaves, in the order of the list.</param>
    /// <param name="unsearched">The runs at work before the search, whose repositories may have the same name.</param>
    private void RefreshGroups(List<RunViewModel> working, IEnumerable<RunViewModel> unsearched)
    {
        // Two clones of one project have the same folder name, and only their paths tell them apart.
        // Taken before the search, so that a heading does not change while the user types.
        var clashing = unsearched
            .GroupBy(RepositoryOf, PathComparer)
            .GroupBy(part => part.First().Repository, PathComparer)
            .Where(name => name.Skip(1).Any())
            .Select(name => name.Key)
            .ToHashSet(PathComparer);

        // In the order of the runs, so that the repository whose run spoke last comes first. A part
        // is the same from one time to the next, and a repository the search leaves no run in has none.
        var groups = working
            .GroupBy(RepositoryOf, PathComparer)
            .Select(part =>
            {
                var group = WorkingGroups.FirstOrDefault(known => Same(known.Path, part.Key)) ?? new RunGroup(part.First().State.RepoPath);
                group.Update(part.ToList(), ShowsRepositories, clashing.Contains(part.First().Repository));
                return group;
            })
            .ToList();

        // Put anew only when the repositories, or their order, changed: the parts draw their rows anew.
        if (groups.SequenceEqual(WorkingGroups)) return;
        WorkingGroups = groups;
        Raise(nameof(WorkingGroups));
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
    /// The images that come with the next task, such as mockups: chosen with the button of the field,
    /// dropped on it or pasted into it. The agents look at them; the run keeps copies of them.
    /// </summary>
    public ObservableCollection<AttachedImage> Images { get; } = [];

    public bool HasImages => Images.Count > 0;

    /// <summary>
    /// Adds images for the next task. A file that is there already is not added twice. One the agents
    /// cannot look at as an image is refused, and the field says why. Nothing changes while a run is
    /// set up: what is sent is sent.
    /// </summary>
    public void Attach(IEnumerable<string> paths)
    {
        if (IsStarting) return;
        var refused = new List<string>();
        var added = false;
        foreach (var path in paths)
        {
            if (!Attachments.IsImage(path))
            {
                refused.Add(path);
                continue;
            }

            if (Images.Any(image => Same(image.Path, path))) continue;
            Images.Add(new AttachedImage(path, image =>
            {
                if (IsStarting) return;
                Images.Remove(image);
                Forget(image);
            }));
            added = true;
        }

        if (refused.Count == 1) StartMessage = Attachments.NotAnImage(refused[0]);
        else if (refused.Count > 1)
            StartMessage = $"{string.Join(", ", refused.Select(path => $"'{Path.GetFileName(path)}'"))} are not images the agents can look at: {Attachments.Kinds}.";
        else if (added) StartMessage = "";
    }

    /// <summary>
    /// Where a picture pasted into the field is saved, each in a folder of its own, until a run has its
    /// own copy: the folder is deleted when its chip is taken away or its run is started, and what is
    /// left of earlier sessions when Meerkat starts.
    /// </summary>
    internal string PastedDir { get; set; } = Path.Combine(Path.GetTempPath(), "consider-it-done", "pasted");

    /// <summary>A new place to save a pasted picture at.</summary>
    internal string NewPasted() =>
        Path.Combine(Directory.CreateDirectory(Path.Combine(PastedDir, Guid.NewGuid().ToString("N")[..8])).FullName, "pasted.png");

    /// <summary>Deletes the pasted pictures that no chip of the field holds: what earlier sessions left behind.</summary>
    internal void ForgetPasted()
    {
        try
        {
            if (!Directory.Exists(PastedDir)) return;
            foreach (var folder in Directory.GetDirectories(PastedDir))
                if (!Images.Any(image => Same(Path.GetDirectoryName(Path.GetFullPath(image.Path)) ?? "", Path.GetFullPath(folder)))) Delete(folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Deletes an image that was pasted, once nothing needs it any more; one the user chose stays where it is.</summary>
    private void Forget(AttachedImage image)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(image.Path));
        if (folder is not null && Same(Path.GetDirectoryName(folder) ?? "", Path.GetFullPath(PastedDir))) Delete(folder);
    }

    private static void Delete(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Open in another program: the next start of Meerkat deletes it.
        }
    }

    /// <summary>Opens an image of a run with what the system opens such a file with.</summary>
    public void OpenImage(string path) => _openUrl(new Uri(Path.GetFullPath(path)));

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

    /// <summary>Paths are one where the system takes them as one: on Windows whatever their case.</summary>
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private static bool Same(string path, string? other) =>
        other is not null && PathComparer.Equals(Path.TrimEndingDirectorySeparator(path), Path.TrimEndingDirectorySeparator(other));

    /// <summary>The repository a run works in, as the runs of one repository have it in common.</summary>
    private static string RepositoryOf(RunViewModel run) => Path.TrimEndingDirectorySeparator(run.State.RepoPath);

    /// <summary>
    /// Starts a run in this Meerkat. It joins the list like every other run and is not brought into
    /// view: the user opens it from its row. Throws with a reason for the user when it cannot.
    /// </summary>
    /// <param name="images">Images that come with the task, such as mockups.</param>
    /// <param name="queue">The task of the queue the run works, which is told how it ended; null for any other run.</param>
    public async Task<RunViewModel> StartAsync(string repository, string task, IReadOnlyList<string>? images = null, QueueLink? queue = null)
    {
        var state = await _host.StartAsync(repository, task, images, queue);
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
                    state, _store, r => Selected = r, r => _host.Abort(r.Id), r => _ = PublishAsync(r), _openUrl,
                    (r, task, images) => _ = StartFromAsync(r, task, images), NewRun,
                    (r, text, pictures) => _ = SayAsync(r, text, pictures), r => _ = ResumeAsync(r), r => _ = CatchUpAsync(r), r => _host.ContinueNow(r.Id));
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

            // One whose program ended while it waited for the limit of the plan is taken up here, without the
            // user: it waits on in this Meerkat until the time has come, and goes on by itself.
            if (state.Limit is not null && !hosted.ContainsKey(state.Id) && !run.IsResuming && state.IsInterrupted()) _ = ResumeAsync(run);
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
            // The field is the task and its images: both are sent, and both are empty for the next one; a start that fails keeps them.
            var sent = Images.ToList();
            await StartAsync(Repository.Path, TaskText, sent.Select(image => image.Path).ToList());
            TaskText = "";
            Images.Clear();

            // The run keeps copies of its own.
            foreach (var image in sent) Forget(image);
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
    /// given, with its images, or what it left open. A task of the queue started again goes on with
    /// the new run, which tells the queue how it ended; the old one, aborted or resumed later, no
    /// longer does. One whose run was aborted went back to the queue then, and is taken again first,
    /// as Take does: taken by someone else since, nothing starts. Once it is set up, the page goes
    /// back to the list, where the new run is at work; it is not brought into view. A start that
    /// fails leaves the run in view, which says why.
    /// </summary>
    private async Task StartFromAsync(RunViewModel run, string? task, IReadOnlyList<string>? images)
    {
        // Setting a run up takes a moment, in which the button is still there: a second click is no second run.
        if (IsStarting) return;
        IsStarting = true;
        (QueueClient Queue, QueueLink Link)? taken = null;
        var asked = false;
        try
        {
            // The run may still be ending, such as one that was interrupted and is aborted, which gives its
            // task back meanwhile while the list still shows it interrupted. Once that is through, the disk
            // says how it ended, and with which task of the queue.
            await _host.EndedAsync(run.Id);
            var ended = await Task.Run(() => _store.Load(run.Id)) ?? run.State;
            var queue = task is null ? ended.Queue : null;
            if (queue is not null && ended.Status == RunStatus.Aborted)
            {
                // Given back with the abort: it is taken again first.
                asked = true;
                taken = await TakeAgainAsync(run.Id, run.State.RepoPath, queue);
                queue = taken.Value.Link;
            }

            await StartAsync(run.State.RepoPath, task ?? run.State.Task, images, queue);

            // The new run works the task from here, and tells the queue how it ends.
            taken = null;
            if (queue is not null) Unlink(run);

            // Whoever turned to another run meanwhile stays with it.
            if (Selected == run) NewRun();
        }
        catch (Exception e) when (e is PipelineException or IOException or UnauthorizedAccessException)
        {
            run.PublishError = e.Message;

            // Taken again for a run that did not begin: nobody works it, so it goes back once more.
            if (taken is { } again)
            {
                try
                {
                    await again.Queue.ReleaseAsync(again.Link.TaskId, again.Link.TakenBy, CancellationToken.None);
                }
                catch (PipelineException)
                {
                    run.PublishError += $" {again.Link.Name} stays taken in the queue; give it back by hand.";
                }
            }
        }
        finally
        {
            IsStarting = false;

            // What was taken again, or given back once more, is so in the section below the runs as well.
            if (asked) _ = Queue.RefreshAsync();
        }
    }

    /// <summary>
    /// Takes the task of the queue an aborted run gave back, for the run that starts it anew. One
    /// that is still the user's goes on as it is, where giving it back did not reach the queue; not
    /// where the user took it again since for another run, which works it now.
    /// </summary>
    /// <param name="aborted">The run that gave it back.</param>
    /// <exception cref="PipelineException">Someone else took it since, another run works it, it is done, or the queue cannot be reached.</exception>
    private async Task<(QueueClient Queue, QueueLink Link)> TakeAgainAsync(string aborted, string repository, QueueLink link)
    {
        var (queue, by) = await Task.Run(async () =>
            (QueueClient.To(link.Server, CidConfig.Load(_store, repository), _http), await QueueViewModel.WhoAsync(repository)));
        var take = await queue.TakeAsync(link.TaskId, by, CancellationToken.None);
        if (!take.Accepted)
        {
            if (take.Task.Status == QueueTaskStatus.Done) throw new PipelineException($"{link.Name} is done already.");
            if (take.Task.Status != QueueTaskStatus.Taken || take.Task.TakenBy != by)
                throw new PipelineException($"{take.Task.TakenBy} has {link.Name} now; it was not started again.");

            // Still the user's by name: as two runs on one task would report on it each, only where no other run works it.
            var elsewhere = await Task.Run(() => _store.List().FirstOrDefault(other =>
                other.Id != aborted && other.Status != RunStatus.Aborted && other.Queue is { } held && held.Server == link.Server && held.TaskId == link.TaskId));
            if (elsewhere is not null) throw new PipelineException($"Another run works {link.Name} now; it was not started again.");
        }

        return (queue, new QueueLink { Server = link.Server, TaskId = link.TaskId, Key = link.Key, Link = link.Link, TakenBy = by });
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
    /// Brings the open pull request of a run that is done up to date with the branch it goes to, in
    /// this Meerkat: the implementer resolves the conflicts, and the pull request gets the new commits.
    /// The run stays where it is in the page, and says why where it cannot, as when its pull request
    /// was merged meanwhile.
    /// </summary>
    internal async Task CatchUpAsync(RunViewModel run)
    {
        // Asking GitHub takes a moment, in which the button is still there: a second click is no second run of it.
        if (run.IsCatchingUp) return;
        run.IsCatchingUp = true;
        run.PublishError = "";
        _caughtUp[run.Id] = DateTimeOffset.Now;
        try
        {
            await _host.UpdateAsync(run.State);

            // What GitHub said was of the pull request as it was; the next question is of what this makes of it.
            run.HasConflicts = false;
        }
        catch (Exception e) when (e is PipelineException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            run.PublishError = e.Message;
        }
        finally
        {
            run.IsCatchingUp = false;
        }

        Merge();
    }

    /// <summary>When the user last had the pull request of a run brought up to date: what GitHub said before is of the pull request as it was.</summary>
    private readonly Dictionary<string, DateTimeOffset> _caughtUp = [];

    /// <summary>The repositories of the runs that are done with a pull request open: where to ask GitHub whether any has conflicts.</summary>
    internal IReadOnlyList<string> PullRequestRepositories() => Runs
        .Where(run => run.IsPrOpen)
        .Select(run => run.State.RepoPath)
        .Distinct(PathComparer)
        .ToList();

    /// <summary>
    /// Takes what GitHub said of the open pull requests of each repository it was asked about: a run
    /// whose pull request has conflicts needs the user, until they are resolved. What a run said, or
    /// was set to, after the question was asked is newer than the answer, as when it was brought up
    /// to date meanwhile: the next question decides for it.
    /// </summary>
    /// <param name="open">By repository, its open pull requests; a repository gh could not tell of is left out.</param>
    /// <param name="asked">When GitHub was asked.</param>
    public void ApplyPullRequests(IReadOnlyDictionary<string, IReadOnlyDictionary<string, Mergeable>> open, DateTimeOffset asked)
    {
        var changed = false;
        foreach (var run in Runs.Where(run => run.IsPrOpen && run.LastTime <= asked))
        {
            if (_caughtUp.TryGetValue(run.Id, out var since) && since >= asked) continue;
            var pulls = open.FirstOrDefault(repository => Same(repository.Key, run.State.RepoPath)).Value;
            if (pulls is null) continue;
            var listed = pulls.TryGetValue(run.PrUrl, out var mergeable);

            // GitLab checks a merge request anew when it is asked, and says meanwhile that it is checking: what it said before holds until it knows.
            if (listed && mergeable == Mergeable.Unknown && PullRequests.KindOf(run.PrUrl) == ForgeKind.GitLab) continue;
            var conflicts = listed && mergeable == Mergeable.Conflicting;
            if (run.HasConflicts == conflicts) continue;
            run.HasConflicts = conflicts;
            changed = true;
        }

        if (!changed) return;
        RefreshList();
        RunsChanged?.Invoke();
    }

    /// <summary>
    /// What the user wrote to a run, where it belongs: as the answer to what the run asks right now,
    /// to the agent at work, or to a run that is done, which takes it up again.
    /// </summary>
    /// <param name="pictures">The pictures of the run it is about; they go to the agent where it is the agent this goes to.</param>
    internal async Task SayAsync(RunViewModel run, string text, IReadOnlyList<string>? pictures = null)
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

        if (_host.Say(run.Id, text, pictures)) return;
        if (run.Kind != RunKind.Done) return;

        run.PublishError = "";
        try
        {
            await _host.ContinueAsync(run.State, text, pictures);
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
                await Publisher.PublishLaterAsync(_store, config, state, _ => { }, CancellationToken.None, queue, _host.Forges);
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
