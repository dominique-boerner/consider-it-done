using System.Collections.ObjectModel;
using ConsiderItDone.Core;

namespace ConsiderItDone.Meerkat.ViewModels;

/// <summary>A repository runs can be started in, as the user entered it in the settings.</summary>
public sealed record RepositoryChoice(string Path)
{
    public string Name { get; } = System.IO.Path.GetFileName(Path.TrimEnd('\\', '/'));

    public override string ToString() => Name;
}

/// <summary>
/// The page of the widget: start a run, the runs there are, and the one in view. It knows the runs
/// of this Meerkat from the host and all others, such as those started at a terminal, from disk.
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
            Raise(nameof(HasSelected));
            if (value is null) return;
            value.LoadDetails();
            if (IsWatched()) MarkSeen();
        }
    }

    public bool HasSelected => Selected is not null;

    public RepositoryChoice? Repository
    {
        get => _repository;
        set
        {
            if (Set(ref _repository, value)) Start.Refresh();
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

    public bool CanStart => !_starting && Repository is not null && TaskText.Trim().Length > 0;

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
                run = new RunViewModel(state, _store, r => Selected = r, r => _host.Abort(r.Id), r => _ = PublishAsync(r), _openUrl);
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

        if (Selected is null || !Runs.Contains(Selected))
            Selected = Runs.FirstOrDefault(run => run.IsActive) ?? Runs.FirstOrDefault();
        Selected?.LoadDetails();
        Raise(nameof(HasRuns));
        if (changed) RunsChanged?.Invoke();
    }

    private async Task StartFromPageAsync()
    {
        if (Repository is null) return;
        _starting = true;
        Start.Refresh();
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
            _starting = false;
            Start.Refresh();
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
