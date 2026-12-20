using Avalonia.Controls;
using Avalonia.Threading;
using ConsiderItDone.Core;
using ConsiderItDone.Meerkat.ViewModels;
using ConsiderItDone.Meerkat.Views;
using Meerkat.Abstractions;
using Meerkat.Abstractions.Notes;

namespace ConsiderItDone.Meerkat;

/// <summary>
/// The surface of consider-it-done in Meerkat. It shows the runs, those started here and those
/// started at a terminal, tells the user when one waits for them, and starts runs: from its page
/// and from the menu of a note. Runs started here are worked inside Meerkat. When Meerkat ends,
/// they are interrupted, and they are resumed from the page where they stopped.
/// </summary>
public sealed class CidWidget : IOverlayWidget
{
    public const string WidgetId = "consider-it-done";

    private readonly IOverlayState _overlayState;
    private readonly IWidgetSettingsStore _settingsStore;
    private readonly IOverlayCommands _commands;
    private readonly IMeerkatApp _app;
    private readonly RunStore _store;
    private readonly RunHost _host;
    private readonly PageViewModel _page;
    private readonly Dictionary<string, DateTimeOffset> _waitingSince = [];
    private readonly Dictionary<string, DateTimeOffset> _failedSince = [];
    private readonly Dictionary<string, DateTimeOffset> _conflictsSince = [];
    private readonly Forges? _forges;
    /// <summary>The question to the hosts of the pull requests asked last; the next one is asked once it is answered.</summary>
    private Task _checking = Task.CompletedTask;
    private readonly List<IDisposable> _noteMenu = [];
    private CidSettings _settings = new();
    private DispatcherTimer? _timer;
    private CidView? _view;
    private int _ticks;
    private bool _reading;

    public CidWidget(IOverlayState overlayState, IWidgetSettingsStore settingsStore, IOverlayCommands commands, IMeerkatApp app)
        : this(overlayState, settingsStore, commands, app, new RunStore(), agents: null)
    {
    }

    /// <param name="agents">
    /// Makes the runner of the agents of a run. Where none is given, Claude Code, which keeps what it
    /// reports of the limits of the user's plan in the store, for the page to show.
    /// </param>
    /// <param name="forges">The tools that speak to the hosts of the pull requests of the runs; those installed where none are given.</param>
    /// <param name="http">What speaks to the queue: a played one in tests, the client of the process otherwise.</param>
    internal CidWidget(
        IOverlayState overlayState,
        IWidgetSettingsStore settingsStore,
        IOverlayCommands commands,
        IMeerkatApp app,
        RunStore store,
        Func<CidConfig, IAgentRunner>? agents,
        Forges? forges = null,
        HttpClient? http = null)
    {
        _overlayState = overlayState;
        _settingsStore = settingsStore;
        _commands = commands;
        _app = app;
        _store = store;
        _forges = forges;
        agents ??= config => new ClaudeCodeRunner(config, store.SaveUsage);
        _host = new RunHost(store, agents, action => Dispatcher.UIThread.Post(action), forges, http);
        _page = new PageViewModel(store, _host, commands.OpenUrl, http);
        _page.RunsChanged += UpdateStatus;
        _page.RepositoryChosen += RememberRepository;
        _page.IsWatched = () => _overlayState.IsPanelOpen && _view is { IsEffectivelyVisible: true };
    }

    public event EventHandler? StatusChanged;

    public string Id => WidgetId;

    public string Title => "Consider it done";

    /// <summary>Shown by Meerkat itself, so one of the code points of its own icon font: "Completed" in its list.</summary>
    public string Icon => "\uE930";

    public Control View => _view ??= new CidView { DataContext = _page, OpenSettings = _commands.OpenSettings };

    /// <summary>
    /// The run at work with its stages, kept in view below the status bar. The bar itself only
    /// names what is not fine, so a run that works quietly would not be seen at all without it.
    /// </summary>
    public WidgetStatusCard? StatusCard { get; private set; }

    // A queue set or changed there is asked at once, and not only with the next round.
    public IWidgetSettings Settings => new CidSettingsPage(() => _settings, Save, _store, () => Dispatcher.UIThread.Post(() => _ = _page.Queue.RefreshAsync()));

    /// <summary>
    /// How often the page is brought up to date: the clocks of the stages each time, what is on disk every
    /// third time, GitHub every <see cref="PullRequestTicks"/>th. Tests make it shorter, so that they do
    /// not wait seconds for what a run wrote.
    /// </summary>
    internal TimeSpan Tick { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How often the queue is asked while somebody looks at the page.</summary>
    private static readonly TimeSpan QueueRound = TimeSpan.FromSeconds(30);

    public WidgetStatus? Status { get; private set; }

    public IReadOnlyList<WidgetAlert> Alerts { get; private set; } = [];

    internal PageViewModel Page => _page;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _settingsStore.Reloaded += OnSettingsReloaded;
        ApplySettings(_settingsStore.Load<CidSettings>(WidgetId));
        _page.ForgetPasted();

        // Made here and not with the widget: the timer belongs to the UI thread, which starts the widget.
        _timer ??= new DispatcherTimer(Tick, DispatcherPriority.Background, OnTick);
        _timer.Start();
        _ = ReadAsync();
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _timer?.Stop();
        _settingsStore.Reloaded -= OnSettingsReloaded;
        foreach (var entry in _noteMenu) entry.Dispose();
        _noteMenu.Clear();
        await _host.StopAsync();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        // A run that waits has to be told even while the panel is closed. Only when the user has
        // hidden Meerkat and nothing runs here there is nobody to tell.
        if (!_overlayState.IsVisible && !_host.AnyActive) return;
        if (_page.IsWatched())
        {
            _page.MarkSeen();

            // What others put into the queue or took from it meanwhile; nobody else needs to know.
            if (DateTimeOffset.UtcNow - _page.Queue.AskedAt >= QueueRound) _ = _page.Queue.RefreshAsync();
        }

        // The clocks of the stages move every second; the disk is read less often, and GitHub once a minute.
        if (++_ticks % 3 == 0) _ = ReadAsync();
        else if (_page.Runs.Any(run => run.IsActive)) _page.Apply(_lastRead);
        if (_ticks % PullRequestTicks == 2 && _checking.IsCompleted) _ = CheckPullRequestsAsync();
    }

    /// <summary>Every how many ticks GitHub or GitLab is asked how the pull requests of the runs stand: once a minute.</summary>
    private const int PullRequestTicks = 60;

    /// <summary>
    /// Asks GitHub or GitLab how the open pull requests of the runs that are done stand: once another pull
    /// request is merged, one of them can have conflicts, and the page and the status bar say so,
    /// with the way to resolve them. One question for each repository; where its tool cannot tell, as
    /// without it or a network, nothing changes.
    /// </summary>
    /// <remarks>
    /// Asked while a question is still out, it asks once that is answered: what it is asked for is how
    /// they stand now, which the answer to an earlier question need not say.
    /// </remarks>
    internal Task CheckPullRequestsAsync() => _checking = CheckAfterAsync(_checking);

    private async Task CheckAfterAsync(Task before)
    {
        await before.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        var repositories = _page.PullRequestRepositories();
        if (repositories.Count == 0) return;
        var asked = DateTimeOffset.Now;
        var open = await Task.Run(async () =>
        {
            var found = new Dictionary<string, IReadOnlyDictionary<string, Mergeable>>();
            foreach (var repository in repositories)
            {
                CidConfig config;
                try
                {
                    config = CidConfig.Load(_store, repository);
                }
                catch (Exception e) when (e is PipelineException or System.Text.Json.JsonException)
                {
                    // A configuration that cannot be read does not say where the repository is hosted.
                    continue;
                }

                if (await PullRequests.OpenAsync(repository, config, CancellationToken.None, _forges) is { } pulls) found[repository] = pulls;
            }

            return found;
        });
        _page.ApplyPullRequests(open, asked);
    }

    private IReadOnlyList<RunState> _lastRead = [];

    private async Task ReadAsync()
    {
        if (_reading) return;
        _reading = true;
        try
        {
            // With the runs, what Claude Code last reported of the limits of the plan: any run, here or at a terminal, writes it.
            var (runs, usage) = await Task.Run(() => (PageViewModel.Read(_store), _store.LoadUsage()));
            _lastRead = runs;
            _page.Apply(runs);
            _page.Usage.Apply(usage, DateTimeOffset.Now);
        }
        finally
        {
            _reading = false;
        }
    }

    private void UpdateStatus()
    {
        var now = DateTimeOffset.Now;
        var active = _page.Runs.Where(run => run.IsActive).ToList();
        var waiting = active.Where(run => run.IsWaiting).ToList();
        var unseen = _page.Runs.Where(run => _page.Unseen.Contains(run.Id)).ToList();
        var failed = unseen.Where(run => run.IsBad).ToList();
        var finished = unseen.Where(run => run.IsDone).ToList();
        var conflicting = _page.Runs.Where(run => run.ShowsConflicts).ToList();

        Keep(_waitingSince, waiting, now);
        Keep(_failedSince, failed, now);
        Keep(_conflictsSince, conflicting, now);

        var alerts = new List<WidgetAlert>();
        foreach (var run in failed)
            alerts.Add(new WidgetAlert(WidgetSeverity.Error, $"A run failed: {Short(run.Title)}", run.Message, _failedSince[run.Id]));
        foreach (var run in waiting)
        {
            var asks = run.State.Current.Detail ?? "It needs an answer";
            var where = run.IsHosted ? "" : " (in the terminal it was started in)";
            alerts.Add(new WidgetAlert(
                WidgetSeverity.Warning,
                $"A run waits for you: {Short(run.Title)}",
                $"{Capitalise(asks)}{where}",
                _waitingSince[run.Id],
                Prominent: _settings.CardWhenWaiting));
        }

        foreach (var run in conflicting)
        {
            alerts.Add(new WidgetAlert(
                WidgetSeverity.Warning,
                $"A {PullRequests.Noun(run.PrUrl)} has conflicts: {Short(run.Heading)}",
                $"What was merged into {run.State.BaseBranch} since changes the same lines. Resolve conflicts in its run brings it up to date.",
                _conflictsSince[run.Id]));
        }

        // Nothing at work and nothing to tell: no entry in the status bar.
        Status = failed.Count > 0 ? new WidgetStatus("cid", "failed", WidgetSeverity.Error)
            : waiting.Count > 0 ? new WidgetStatus("cid", "waits for you", WidgetSeverity.Warning)
            : conflicting.Count > 0 && active.Count == 0 ? new WidgetStatus("cid", conflicting.Count == 1 ? "conflicts" : $"{conflicting.Count} with conflicts", WidgetSeverity.Warning)
            : active.Count == 1 ? new WidgetStatus("cid", active[0].StatusText, WidgetSeverity.Ok)
            : active.Count > 1 ? new WidgetStatus("cid", $"{active.Count} running", WidgetSeverity.Ok)
            : null;
        Alerts = alerts;

        // One card: the run that needs the user before the one that works, and that before one that is done.
        var shown = waiting.FirstOrDefault() ?? active.FirstOrDefault() ?? finished.FirstOrDefault();
        StatusCard = _settings.KeepRunInView && shown is not null ? Card(shown, active.Count + finished.Count - 1) : null;
        StatusChanged?.Invoke(this, EventArgs.Empty);
    }

    private static WidgetStatusCard Card(RunViewModel run, int others)
    {
        var lines = new List<WidgetStatusCardLine>();
        foreach (var stage in run.Stages.Where(stage => stage.IsTouched || run.IsActive))
        {
            var text = stage.IsWaiting ? $"{stage.Name}: {(run.IsHosted ? "waits for you" : "waits for you in its terminal")}"
                : stage.IsRunning ? $"{stage.Name} …"
                : !stage.IsDone && stage.IsTouched && stage.Detail.Length > 0 ? $"{stage.Name}: {stage.Detail}"
                : stage.Name;
            lines.Add(new WidgetStatusCardLine(text, stage.IsDone));
        }

        if (run.IsDone) lines.Add(new WidgetStatusCardLine(run.HasPrUrl ? $"The {PullRequests.Noun(run.PrUrl)} is open" : "Done; nothing was pushed"));
        var title = run.IsDone ? $"Done: {Short(run.Title)}" : Short(run.Title);
        return new WidgetStatusCard(others > 0 ? $"{title} (+{others} more)" : title, lines);
    }

    private static void Keep(Dictionary<string, DateTimeOffset> since, List<RunViewModel> runs, DateTimeOffset now)
    {
        foreach (var gone in since.Keys.Where(id => runs.All(run => run.Id != id)).ToList()) since.Remove(gone);
        foreach (var run in runs) since.TryAdd(run.Id, now);
    }

    private void Save(CidSettings settings)
    {
        _settingsStore.Save(WidgetId, settings);
        ApplySettings(settings);
    }

    // Only the choice is written: what is in the settings otherwise stays as it is, and the page has it already.
    private void RememberRepository(string path)
    {
        var settings = _settingsStore.Load<CidSettings>(WidgetId);
        if (settings.LastRepository == path) return;
        settings.LastRepository = path;
        _settings = settings;
        _settingsStore.Save(WidgetId, settings);
    }

    private void OnSettingsReloaded(object? sender, EventArgs e) => ApplySettings(_settingsStore.Load<CidSettings>(WidgetId));

    private void ApplySettings(CidSettings settings)
    {
        _settings = settings;
        _page.SetRepositories(settings.Repositories, settings.LastRepository);

        // One entry per repository in the menu of a note: the note is the task.
        foreach (var entry in _noteMenu) entry.Dispose();
        _noteMenu.Clear();
        foreach (var repository in settings.Repositories)
        {
            var choice = new RepositoryChoice(repository);
            _noteMenu.Add(_app.Notes.NoteMenu.Add(new Contribution<NoteContext>
            {
                Id = $"consider-it-done:{repository.ToLowerInvariant()}",
                Label = $"Consider it done in {choice.Name}",
                Run = (note, cancellationToken) => StartFromNoteAsync(choice, note, cancellationToken),
            }));
        }

        UpdateStatus();
    }

    private async Task<WidgetActionResult> StartFromNoteAsync(RepositoryChoice repository, NoteContext note, CancellationToken cancellationToken)
    {
        string text;
        try
        {
            text = (await File.ReadAllTextAsync(note.FilePath, cancellationToken)).Trim();
        }
        catch (IOException e)
        {
            return WidgetActionResult.Failure("The note could not be read", e.Message);
        }

        if (text.Length == 0) return WidgetActionResult.Failure("The note is empty", "Write into it what should be done.");

        // The title of a note often says what the text leaves out.
        var task = text.Contains(note.Title, StringComparison.OrdinalIgnoreCase) ? text : $"# {note.Title}\n\n{text}";
        try
        {
            if (Dispatcher.UIThread.CheckAccess()) await StartInTheList();
            else await Dispatcher.UIThread.InvokeAsync(() => StartInTheList());
        }
        catch (Exception e) when (e is PipelineException or IOException or UnauthorizedAccessException)
        {
            return WidgetActionResult.Failure("The run could not be started", e.Message);
        }

        _commands.ShowWidget(WidgetId);
        return WidgetActionResult.Success($"Started in {repository.Name}. The analyst reads the code and may ask you something.");

        // The widget opens on the list, where the run is at work among the others, and not on a run
        // that happened to be in view.
        async Task StartInTheList()
        {
            await _page.StartAsync(repository.Path, task);
            _page.NewRun();
        }
    }

    private static string Short(string text) => text.Length <= 60 ? text : text[..59] + "…";

    private static string Capitalise(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
}
