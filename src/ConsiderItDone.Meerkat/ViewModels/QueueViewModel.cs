using ConsiderItDone.Core;

namespace ConsiderItDone.Meerkat.ViewModels;

/// <summary>
/// An open task of the queue, as the section lists it, in the repository it is for. Its menu takes
/// it out of the queue, after asking.
/// </summary>
public sealed class QueueEntry : Observable
{
    private bool _taking;
    private bool _menuOpen;
    private bool _askingRemove;
    private bool _removing;

    /// <param name="canTake">Whether the section takes or removes anything now: one at a time.</param>
    public QueueEntry(
        QueueTask task, RepositoryChoice repository, Action<QueueEntry> take, Func<bool> canTake, Action<Uri> openUrl, Action<QueueEntry> remove)
    {
        Task = task;
        Repository = repository;
        Heading = task.Key.Length > 0 ? $"{task.Key}: {task.Title}" : task.Title;
        Preview = task.Text.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0) ?? "";
        Where = repository.Name;
        Take = new Command(() => take(this), canTake);
        var link = Uri.TryCreate(task.Link, UriKind.Absolute, out var address) && address.Scheme is "http" or "https" ? address : null;
        HasLink = link is not null;
        OpenLink = new Command(() => openUrl(link!), () => HasLink);
        AskRemove = new Command(() =>
        {
            IsMenuOpen = false;
            IsAskingRemove = true;
        }, canTake);
        Keep = new Command(() => IsAskingRemove = false);
        Remove = new Command(() => remove(this), canTake);
    }

    public QueueTask Task { get; }

    /// <summary>The repository of the settings it is for, by the address of its remote.</summary>
    public RepositoryChoice Repository { get; }

    public string Heading { get; }

    /// <summary>The first line of what is to be done.</summary>
    public string Preview { get; }

    public bool HasPreview => Preview.Length > 0;

    public string Where { get; }

    public bool HasLink { get; }

    /// <summary>Takes the task and starts a run with it: the only way a task of the queue is taken here.</summary>
    public Command Take { get; }

    /// <summary>Opens the link the sender gave the task, such as its issue.</summary>
    public Command OpenLink { get; }

    /// <summary>While this one is being taken and its run set up.</summary>
    public bool IsTaking
    {
        get => _taking;
        set => Set(ref _taking, value);
    }

    /// <summary>Whether its menu is open; the button that opens it and the menu itself both set it.</summary>
    public bool IsMenuOpen
    {
        get => _menuOpen;
        set => Set(ref _menuOpen, value);
    }

    /// <summary>Asks first: taking a task out of the queue is said twice, as it cannot be brought back.</summary>
    public Command AskRemove { get; }

    public Command Keep { get; }

    /// <summary>Takes it out of the queue for good.</summary>
    public Command Remove { get; }

    /// <summary>While it is asked whether the task is to go.</summary>
    public bool IsAskingRemove
    {
        get => _askingRemove;
        private set => Set(ref _askingRemove, value);
    }

    /// <summary>While this one is being taken out of the queue.</summary>
    public bool IsRemoving
    {
        get => _removing;
        set => Set(ref _removing, value);
    }

    /// <summary>Whether Take and Remove can be pressed: not while the section takes or removes another one.</summary>
    internal void RefreshCommands()
    {
        Take.Refresh();
        AskRemove.Refresh();
        Remove.Refresh();
    }
}

/// <summary>
/// The section "In the queue" below the runs: the open tasks of the queue of the user's
/// configuration for the repositories in the settings, matched by the address of their remote.
/// Nothing is taken until the user presses Take; then the task is taken, one at a time, and its run
/// joins the list as every other run does. A task that should not be worked is taken out of the
/// queue from its menu, after asking. Asked when the widget starts, when its repositories change,
/// and every half minute while the page is watched. Everything here is called on the UI thread.
/// </summary>
public sealed class QueueViewModel : Observable
{
    private readonly RunStore _store;
    private readonly HttpClient? _http;
    private readonly Func<string, string, QueueLink, IReadOnlyList<string>, Task> _start;
    private readonly Action<Uri> _openUrl;

    /// <summary>The normal address of the remote of each repository, read once: it does not change under a checkout.</summary>
    private readonly Dictionary<string, string?> _remotes = new(StringComparer.OrdinalIgnoreCase);

    private IReadOnlyList<RepositoryChoice> _repositories = [];
    private IReadOnlyList<QueueEntry> _tasks = [];
    private bool _set;
    private bool _busy;
    private bool _refreshing;
    private bool _again;
    private string _problem = "";
    private string _message = "";

    /// <param name="start">Starts a run in a repository with a task and the link to the task of the queue; throws with a reason where it cannot.</param>
    /// <param name="http">For tests; the client of the process otherwise.</param>
    public QueueViewModel(RunStore store, Func<string, string, QueueLink, IReadOnlyList<string>, Task> start, Action<Uri> openUrl, HttpClient? http = null)
    {
        _store = store;
        _start = start;
        _openUrl = openUrl;
        _http = http;
    }

    /// <summary>Whether the user's configuration names a queue. Without one the section is not shown.</summary>
    public bool IsSet
    {
        get => _set;
        private set
        {
            if (Set(ref _set, value)) Raise(nameof(IsEmpty));
        }
    }

    /// <summary>The open tasks for the repositories in the settings, the oldest first.</summary>
    public IReadOnlyList<QueueEntry> Tasks
    {
        get => _tasks;
        private set
        {
            if (!Set(ref _tasks, value)) return;
            Raise(nameof(HasTasks), nameof(IsEmpty), nameof(Count));
        }
    }

    public bool HasTasks => Tasks.Count > 0;

    public int Count => Tasks.Count;

    /// <summary>The queue answered, and holds nothing open for these repositories.</summary>
    public bool IsEmpty => IsSet && Tasks.Count == 0 && Problem.Length == 0;

    /// <summary>Why the queue could not be asked, such as that it cannot be reached; empty once it answers.</summary>
    public string Problem
    {
        get => _problem;
        private set
        {
            if (Set(ref _problem, value)) Raise(nameof(HasProblem), nameof(IsEmpty));
        }
    }

    public bool HasProblem => Problem.Length > 0;

    /// <summary>
    /// What came of the last Take where it did not start a run, or of the last Remove where the task
    /// stayed: someone else was faster, the run could not be set up, or the queue could not be reached.
    /// </summary>
    public string Message
    {
        get => _message;
        private set
        {
            if (Set(ref _message, value)) Raise(nameof(HasMessage));
        }
    }

    public bool HasMessage => Message.Length > 0;

    /// <summary>While a task is being taken or taken out of the queue. One at a time: the others wait meanwhile.</summary>
    public bool IsBusy
    {
        get => _busy;
        private set
        {
            if (!Set(ref _busy, value)) return;
            foreach (var entry in Tasks) entry.RefreshCommands();
        }
    }

    /// <summary>When the queue was asked last; the widget asks again after a while.</summary>
    public DateTimeOffset AskedAt { get; private set; } = DateTimeOffset.MinValue;

    /// <summary>The repositories of the settings, whose tasks are listed. The queue is asked anew for them.</summary>
    public void SetRepositories(IEnumerable<RepositoryChoice> repositories)
    {
        _repositories = repositories.ToList();
        _ = RefreshAsync();
    }

    /// <summary>Asks the queue for its open tasks. A call while it asks has it ask once more after.</summary>
    public async Task RefreshAsync()
    {
        if (_refreshing)
        {
            _again = true;
            return;
        }

        _refreshing = true;
        try
        {
            do
            {
                _again = false;
                AskedAt = DateTimeOffset.UtcNow;
                var repositories = _repositories;
                var read = await Task.Run(() => ReadAsync(repositories));
                IsSet = read.IsSet;
                Problem = read.Problem;

                // A list that is put anew draws its rows anew: only where the tasks in it, or what they say, changed.
                static object Shown(QueueTask task, RepositoryChoice repository) => (task.Id, task.Title, task.Text, task.Link, repository.Path);
                if (!read.Tasks.Select(found => Shown(found.Task, found.Repository)).SequenceEqual(Tasks.Select(entry => Shown(entry.Task, entry.Repository))))
                {
                    Tasks = read.Tasks
                        .Select(found => new QueueEntry(
                            found.Task, found.Repository, entry => _ = TakeAsync(entry), () => !IsBusy, _openUrl, entry => _ = RemoveAsync(entry)))
                        .ToList();
                }
            }
            while (_again);
        }
        finally
        {
            _refreshing = false;
        }
    }

    private sealed record Read(bool IsSet, string Problem, IReadOnlyList<(QueueTask Task, RepositoryChoice Repository)> Tasks);

    /// <summary>The queue and the remotes of the repositories, off the UI thread.</summary>
    private async Task<Read> ReadAsync(IReadOnlyList<RepositoryChoice> repositories)
    {
        QueueClient? queue;
        try
        {
            queue = QueueClient.From(CidConfig.Load(_store, null), _http);
        }
        catch (PipelineException e)
        {
            return new Read(false, e.Message, []);
        }

        if (queue is null) return new Read(false, "", []);

        var mine = new List<(string Remote, RepositoryChoice Repository)>();
        foreach (var repository in repositories)
        {
            if (await RemoteAsync(repository.Path) is { } remote) mine.Add((remote, repository));
        }

        try
        {
            var open = await queue.ListAsync(CancellationToken.None, QueueTaskStatus.Open);
            var found = open
                .Select(task => (Task: task, Remote: Remotes.Normal(task.Repository)))
                .SelectMany(task => mine.Where(own => own.Remote == task.Remote).Take(1).Select(own => (task.Task, own.Repository)))
                .ToList();
            return new Read(true, "", found);
        }
        catch (PipelineException e)
        {
            return new Read(true, e.Message, []);
        }
    }

    private async Task<string?> RemoteAsync(string path)
    {
        lock (_remotes)
        {
            if (_remotes.TryGetValue(path, out var known)) return known;
        }

        string? remote;
        try
        {
            remote = Directory.Exists(path) ? await Remotes.OfAsync(path, CidConfig.Load(_store, path).Remote, CancellationToken.None) : null;
        }
        catch (PipelineException)
        {
            remote = null;
        }

        lock (_remotes)
        {
            _remotes[path] = remote;
        }

        return remote;
    }

    /// <summary>
    /// Takes a task on the user's word and starts its run. Taken by someone else meanwhile, it says
    /// by whom and starts nothing; a run that cannot be set up gives the task back.
    /// </summary>
    internal async Task TakeAsync(QueueEntry entry)
    {
        if (IsBusy) return;
        IsBusy = true;
        entry.IsTaking = true;
        Message = "";
        var name = entry.Task.Name;
        try
        {
            var (queue, by) = await Task.Run(async () =>
                (QueueClient.From(CidConfig.Load(_store, entry.Repository.Path), _http), await WhoAsync(entry.Repository.Path)));
            if (queue is null) return;

            var take = await queue.TakeAsync(entry.Task.Id, by, CancellationToken.None);
            if (!take.Accepted)
            {
                Message = take.Task.Status == QueueTaskStatus.Done ? $"{name} is done already." : $"{take.Task.TakenBy} took {name} meanwhile.";
                return;
            }

            var link = new QueueLink { Server = queue.Server, TaskId = entry.Task.Id, Key = entry.Task.Key, Link = entry.Task.Link, TakenBy = by };
            try
            {
                // The images its developer attached to it on the pages come with it.
                using var images = await queue.FetchImagesAsync(take.Task, CancellationToken.None);
                await _start(entry.Repository.Path, entry.Task.RunTask(), link, images.Paths);
            }
            catch (Exception e) when (e is PipelineException or IOException or UnauthorizedAccessException)
            {
                // Nobody works it: it goes back for someone else.
                Message = $"{name} could not be started: {e.Message}";
                try
                {
                    await queue.ReleaseAsync(entry.Task.Id, by, CancellationToken.None);
                }
                catch (PipelineException)
                {
                    Message += " It stays taken in the queue; give it back by hand.";
                }
            }
        }
        catch (PipelineException e)
        {
            Message = e.Message;
        }
        finally
        {
            entry.IsTaking = false;
            IsBusy = false;
            await RefreshAsync();
        }
    }

    /// <summary>
    /// Takes a task out of the queue on the user's word, after they were asked. The section lists
    /// only open tasks, so it never takes out one that someone has: taken meanwhile, it stays, and
    /// who has it is said. Gone already, it leaves the section all the same.
    /// </summary>
    internal async Task RemoveAsync(QueueEntry entry)
    {
        if (IsBusy) return;
        IsBusy = true;
        entry.IsRemoving = true;
        Message = "";
        var name = entry.Task.Name;
        try
        {
            var queue = await Task.Run(() => QueueClient.From(CidConfig.Load(_store, entry.Repository.Path), _http));
            if (queue is null) return;

            if (await queue.RemoveAsync(entry.Task.Id, force: false, CancellationToken.None) is { Accepted: false } kept)
                Message = $"{kept.Task.TakenBy} took {name} meanwhile; it stays in the queue.";
        }
        catch (PipelineException e)
        {
            Message = e.Message;
        }
        finally
        {
            entry.IsRemoving = false;
            IsBusy = false;
            await RefreshAsync();
        }
    }

    /// <summary>Who takes a task, as the queue names them: by user.name of git in the repository, or else by the user of the system.</summary>
    internal static async Task<string> WhoAsync(string repository)
    {
        var user = await new Git(repository).TryLineAsync(CancellationToken.None, "config", "user.name");
        return user is { Length: > 0 } ? user : Environment.UserName;
    }
}
