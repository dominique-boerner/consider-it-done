using System.Text.Json;
using System.Text.Json.Nodes;

namespace ConsiderItDone.Core;

/// <summary>How the runner says something to the server. False where it is not connected: what was to be said is said again once it is.</summary>
public interface IRunnerLink
{
    Task<bool> SendAsync(string method, params object?[] arguments);
}

/// <summary>
/// Hosts runs on a developer's machine without a screen, steered by the CID server: the third host
/// of a run, next to the terminal and Meerkat. It starts the tasks its developer took in the
/// browser, tells the server the runs of the repositories it serves and how they get on, and takes
/// the answers to what they ask from there. How the two are connected is not its matter
/// (<see cref="IRunnerLink"/>); <c>cid runner</c> connects them.
/// </summary>
public sealed class RunnerHost(
    RunStore store,
    Func<CidConfig, IAgentRunner> agents,
    IRunnerLink link,
    string version,
    QueueClient? queue = null,
    string by = "",
    Forges? forges = null,
    HttpClient? http = null,
    TimeProvider? time = null)
{
    /// <summary>The key of the user's configuration the folders of the served repositories are listed under.</summary>
    public const string RepositoriesKey = "repositories";

    /// <summary>How many runs the server is told of: the newest of the served repositories.</summary>
    public const int MostRuns = 60;

    private const int ChatBatch = 40;

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly object _gate = new();
    private readonly Dictionary<string, Hosted> _runs = [];
    private readonly Dictionary<string, (DateTime Written, RunState State)> _read = [];
    private readonly Dictionary<string, string> _sentRuns = [];
    private readonly Dictionary<string, int> _watched = [];
    private readonly Dictionary<string, string> _sentJournals = [];
    private readonly Dictionary<string, string> _sentDiffs = [];
    private readonly Dictionary<string, DateTimeOffset> _diffsRead = [];
    private readonly HashSet<string> _diffsAtRest = [];

    /// <summary>How often the diff of a watched run is read while the run is at work.</summary>
    public static readonly TimeSpan DiffEvery = TimeSpan.FromSeconds(5);
    private readonly Dictionary<string, (DateTimeOffset At, string? Remote)> _remotes = new(PathComparer);
    private readonly HashSet<string> _taking = [];
    private readonly SemaphoreSlim _sync = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, 1);
    private string _sentHello = "";

    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    /// <summary>Called with a line worth showing at the terminal of the runner: what it started, and what it could not do.</summary>
    public event Action<string>? Said;

    // ---- The repositories it serves -----------------------------------------------------------

    /// <summary>The folders of the repositories the runner of this user serves, as their configuration lists them.</summary>
    public static IReadOnlyList<string> Repositories(RunStore store) =>
        [.. CidConfig.ListForUser(store, RepositoriesKey).Select(path => path.Trim()).Where(path => path.Length > 0).Distinct(PathComparer)];

    /// <summary>Adds a folder to the served repositories; false where it is among them already.</summary>
    public static bool Add(RunStore store, string path)
    {
        var folders = Repositories(store);
        if (folders.Contains(path, PathComparer)) return false;
        Save(store, [.. folders, path]);
        return true;
    }

    /// <summary>Takes a folder out of the served repositories; false where it is not among them.</summary>
    public static bool Remove(RunStore store, string path)
    {
        var folders = Repositories(store);
        if (!folders.Contains(path, PathComparer)) return false;
        Save(store, [.. folders.Where(folder => !PathComparer.Equals(folder, path))]);
        return true;
    }

    private static void Save(RunStore store, IEnumerable<string> folders) =>
        CidConfig.SetForUser(store, RepositoriesKey, new JsonArray([.. folders.Select(folder => (JsonNode)JsonValue.Create(folder)!)]));

    /// <summary>The served repositories with the addresses of their remotes; a folder that is no repository with a remote is left out.</summary>
    private async Task<List<(string Path, ServedRepository Repository)>> ServedAsync()
    {
        var served = new List<(string, ServedRepository)>();
        foreach (var path in Repositories(store))
        {
            (DateTimeOffset At, string? Remote) known;
            lock (_gate) _remotes.TryGetValue(path, out known);
            if (known.At == default || _time.GetUtcNow() - known.At > TimeSpan.FromMinutes(1))
            {
                string? remote = null;
                try
                {
                    if (Directory.Exists(path)) remote = await Remotes.OfAsync(path, CidConfig.Load(store, path).Remote, CancellationToken.None);
                }
                catch (PipelineException)
                {
                    // A configuration that cannot be read: the repository is not served until it can.
                }

                known = (_time.GetUtcNow(), remote);
                lock (_gate) _remotes[path] = known;
            }

            if (known.Remote is { Length: > 0 } address)
                served.Add((path, new ServedRepository { Name = Path.GetFileName(Path.TrimEndingDirectorySeparator(path)), Remote = address }));
        }

        return served;
    }

    // ---- What the server is told --------------------------------------------------------------

    /// <summary>Tells the server everything anew: after the connection was made, or made again.</summary>
    public Task ConnectedAsync()
    {
        lock (_gate)
        {
            _sentHello = "";
            _sentRuns.Clear();
            _sentJournals.Clear();
            _sentDiffs.Clear();
            _diffsRead.Clear();
            _diffsAtRest.Clear();
            foreach (var id in _watched.Keys.ToList()) _watched[id] = 0;
        }

        return SyncAsync();
    }

    /// <summary>Tells the server what changed, until it is stopped: at once where a run of the runner says so, and with a look at the disk every second.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await SyncAsync();
            try
            {
                await _wake.WaitAsync(TimeSpan.FromSeconds(1), ct);
                // What changes in a burst is told once.
                await Task.Delay(TimeSpan.FromMilliseconds(100), ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private void Wake()
    {
        try
        {
            _wake.Release();
        }
        catch (SemaphoreFullException)
        {
            // It is awake already.
        }
    }

    /// <summary>Tells the server what it does not know yet: the repositories, each run that changed, and what was added to the conversations it watches.</summary>
    public async Task SyncAsync()
    {
        await _sync.WaitAsync();
        try
        {
            var served = await ServedAsync();
            var reports = Reports(served);
            await FiguresAsync(reports);
            var hello = RunnerProtocol.Write(new RunnerHello
            {
                Machine = Environment.MachineName,
                Version = version,
                Repositories = [.. served.Select(repository => repository.Repository)],
                Runs = [.. reports.Select(report => report.State.Id)],
                Diffs = true,
            });
            if (hello != _sentHello)
            {
                if (!await link.SendAsync(RunnerProtocol.Hello, hello)) return;
                _sentHello = hello;
            }

            foreach (var report in reports)
            {
                string json;
                try
                {
                    json = RunnerProtocol.Write(report);
                }
                catch (InvalidOperationException)
                {
                    continue; // The run changed while it was written; the next look has it whole.
                }

                if (_sentRuns.GetValueOrDefault(report.State.Id) == json) continue;
                if (!await link.SendAsync(RunnerProtocol.Run, json)) return;
                _sentRuns[report.State.Id] = json;
            }

            foreach (var gone in _sentRuns.Keys.Except(reports.Select(report => report.State.Id)).ToList()) _sentRuns.Remove(gone);

            List<string> watched;
            lock (_gate) watched = [.. _watched.Keys];
            foreach (var id in watched)
            {
                // The journal first: what it holds belongs among what is said, and is put there once both are known.
                var journal = RunnerProtocol.Write(store.ReadJournal(id));
                bool told;
                lock (_gate) told = _sentJournals.GetValueOrDefault(id) == journal;
                if (!told)
                {
                    if (!await link.SendAsync(RunnerProtocol.Journal, id, journal)) return;
                    lock (_gate) _sentJournals[id] = journal;
                }

                var chat = store.ReadChat(id);
                int from;
                lock (_gate) from = _watched.GetValueOrDefault(id);
                // Also an empty conversation is told once, so that the server knows it has all of it.
                while (from < chat.Count || from == 0)
                {
                    var entries = chat.Skip(from).Take(ChatBatch).ToList();
                    if (!await link.SendAsync(RunnerProtocol.Chat, id, from, RunnerProtocol.Write(entries))) return;
                    from += Math.Max(entries.Count, 1);
                    lock (_gate) _watched[id] = Math.Max(Math.Min(from, chat.Count), chat.Count == 0 ? 1 : 0);
                    if (entries.Count == 0) break;
                }

                if (reports.FirstOrDefault(report => report.State.Id == id) is { } watchedRun && !await DiffAsync(watchedRun)) return;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            Said?.Invoke($"Could not tell the server how the runs get on: {e.Message}");
        }
        finally
        {
            _sync.Release();
        }
    }

    /// <summary>The newest runs of the served repositories: those the runner hosts as they are in memory, the others as the disk has them.</summary>
    private List<RunReport> Reports(List<(string Path, ServedRepository Repository)> served)
    {
        var names = served.ToDictionary(repository => Path.GetFullPath(repository.Path), repository => repository.Repository.Name, PathComparer);
        var reports = new List<RunReport>();
        if (!Directory.Exists(store.RunsDir)) return reports;
        foreach (var folder in Directory.GetDirectories(store.RunsDir).OrderByDescending(Path.GetFileName, StringComparer.Ordinal))
        {
            if (reports.Count >= MostRuns) break;
            var id = Path.GetFileName(folder);
            Hosted? hosted;
            lock (_gate) _runs.TryGetValue(id, out hosted);
            var state = hosted?.State ?? Read(id);
            if (state is null || state.RepoPath.Length == 0 || !names.TryGetValue(Path.GetFullPath(state.RepoPath), out var name)) continue;
            reports.Add(new RunReport
            {
                State = state,
                Hosted = hosted?.Pipeline is not null,
                Active = hosted is { Work.IsCompleted: false },
                Interrupted = hosted is not { Work.IsCompleted: false } && state.IsInterrupted(),
                Prompt = hosted?.Prompt?.Asked,
                Repository = name,
            });
        }

        return reports;
    }

    /// <summary>The figures of the runs that ended done, read again only when the run or its journal was written since.</summary>
    private readonly Dictionary<string, (DateTime Written, ReportedFigures Figures)> _figures = [];

    private async Task FiguresAsync(List<RunReport> reports)
    {
        foreach (var report in reports.Where(report => report.State.Status == RunStatus.Done))
        {
            var state = report.State;
            var written = new[] { "run.json", "journal.jsonl" }.Max(name => File.GetLastWriteTimeUtc(store.FilePath(state.Id, name)));
            if (!_figures.TryGetValue(state.Id, out var known) || known.Written != written)
            {
                known = (written, ReportedFigures.From(RunFigures.Read(store, state), await LinesAsync(state)));
                _figures[state.Id] = known;
            }

            report.Figures = known.Figures;
        }

        foreach (var gone in _figures.Keys.Except(reports.Select(report => report.State.Id)).ToList()) _figures.Remove(gone);
    }

    /// <summary>The lines the change of a run added and removed, against the commit it began from; null where git cannot tell.</summary>
    private static async Task<(int Added, int Removed)?> LinesAsync(RunState state)
    {
        if (state.BaseCommit.Length == 0 || state.Branch.Length == 0 || !Directory.Exists(state.RepoPath)) return null;
        var git = new Git(state.RepoPath);
        foreach (var tip in new[] { state.HeadCommit, state.Branch }.Where(tip => tip.Length > 0))
        {
            var said = await git.TryRunAsync(CancellationToken.None, "diff", "--shortstat", state.BaseCommit, tip, "--");
            if (said.Code != 0) continue;
            int Count(string word) => System.Text.RegularExpressions.Regex.Match(said.Out, @"(\d+) " + word) is { Success: true } match ? int.Parse(match.Groups[1].Value) : 0;
            return (Count("insertion"), Count("deletion"));
        }

        return null;
    }

    /// <summary>A run as the disk has it, read again only when its file was written since.</summary>
    private RunState? Read(string id)
    {
        var file = store.FilePath(id, "run.json");
        var written = File.GetLastWriteTimeUtc(file);
        if (_read.TryGetValue(id, out var known) && known.Written == written) return known.State;
        if (store.Load(id) is not { } state) return null;
        _read[id] = (written, state);
        return state;
    }

    /// <summary>
    /// Tells the server the diff of a watched run where it changed since it was told last. Git is
    /// asked at most every <see cref="DiffEvery"/> while the run is at work, and once more when it
    /// stops; a run at rest is not read again until it is watched anew.
    /// </summary>
    /// <returns>False where the server could not be told.</returns>
    private async Task<bool> DiffAsync(RunReport run)
    {
        var id = run.State.Id;
        var now = _time.GetUtcNow();
        lock (_gate)
        {
            // At work here, or at a terminal or in Meerkat: its files change.
            var working = run.Active || run.State.Status is RunStatus.Running or RunStatus.Waiting;
            if (working) _diffsAtRest.Remove(id);
            var never = !_diffsRead.TryGetValue(id, out var read);
            var due = never || (working ? now - read >= DiffEvery : _diffsAtRest.Add(id));
            if (!due) return true;
            _diffsRead[id] = now;
            if (!working) _diffsAtRest.Add(id);
        }

        RunDiff? diff;
        try
        {
            diff = await Diffs.ReadAsync(run.State, CancellationToken.None);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return true; // Git is not there, or the worktree changes under it: the next look has it.
        }

        var json = RunnerProtocol.Write(diff ?? new RunDiff());
        lock (_gate)
        {
            if (_sentDiffs.GetValueOrDefault(id) == json) return true;
        }

        if (!await link.SendAsync(RunnerProtocol.Diff, id, json)) return false;
        lock (_gate) _sentDiffs[id] = json;
        return true;
    }

    // ---- What the server asks for -------------------------------------------------------------

    /// <summary>The server looks at the conversation of a run: it is sent from its beginning, and what is added to it from then on.</summary>
    public void Watch(string runId)
    {
        lock (_gate)
        {
            _watched[runId] = 0;
            _sentJournals.Remove(runId);
            _sentDiffs.Remove(runId);
            _diffsRead.Remove(runId);
            _diffsAtRest.Remove(runId);
        }

        Wake();
    }

    /// <summary>
    /// The tasks assigned to the developer of this machine: each is taken, the atomic way, so that
    /// only one machine gets it, and its run is started in the clone its remote names. A task of a
    /// repository that is not served stays assigned.
    /// </summary>
    public async Task AssignedAsync(string json)
    {
        if (queue is null || RunnerProtocol.Read<List<QueueTask>>(json) is not { } tasks) return;
        var served = await ServedAsync();
        foreach (var announced in tasks)
        {
            var task = announced;
            lock (_gate)
            {
                if (!_taking.Add(task.Id)) continue;
            }

            try
            {
                // Only what was assigned: the runner takes no task its developer did not take or write.
                if (task.Status != QueueTaskStatus.Assigned)
                {
                    Said?.Invoke($"Refused {task.Name}: it is not assigned.");
                    continue;
                }

                var remote = Remotes.Normal(task.Repository);
                if (served.FirstOrDefault(repository => repository.Repository.Remote == remote) is not { Path: { } path })
                {
                    Said?.Invoke($"{task.Name} is for {task.Repository}, which this runner does not serve: it stays assigned. Add its clone with cid repos add.");
                    continue;
                }

                // The queue decides whose it is: it gives the task only to whom it is assigned.
                var taken = await queue.TakeAsync(task.Id, by, CancellationToken.None);
                if (!taken.Accepted) continue; // Taken meanwhile, by this machine or another.

                // Worked as the queue has it, not as the message said it.
                task = taken.Task;
                if (Remotes.Normal(task.Repository) != remote)
                {
                    Said?.Invoke($"Refused {task.Name}: the queue has it for another repository than it was announced for.");
                    await queue.ReleaseAsync(task.Id, taken.Task.TakenBy, CancellationToken.None);
                    continue;
                }

                var link = new QueueLink { Server = queue.Server, TaskId = task.Id, Key = task.Key, Link = task.Link, TakenBy = taken.Task.TakenBy ?? by };
                try
                {
                    // Its images come with it: where one cannot be fetched, no run starts, and the task goes back.
                    using var images = await queue.FetchImagesAsync(task, CancellationToken.None);
                    var state = await StartAsync(path, task.RunTask(), link, images.Paths);
                    Said?.Invoke($"Started {state.Id} for {task.Name} in {path}.");
                }
                catch (Exception e) when (e is PipelineException or InvalidOperationException or IOException)
                {
                    Said?.Invoke($"{task.Name} could not be started and goes back to the queue: {e.Message}");
                    await queue.ReleaseAsync(task.Id, link.TakenBy, CancellationToken.None);
                }
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or PipelineException)
            {
                Said?.Invoke($"{task.Name} could not be taken: {e.Message}");
            }
            finally
            {
                lock (_gate) _taking.Remove(announced.Id);
            }
        }
    }

    /// <summary>The answer to what a run asked. What went wrong, or null.</summary>
    public string? Answer(string json)
    {
        if (RunnerProtocol.Read<RunAnswer>(json) is not { } answer) return "That is no answer.";
        Asking? asking;
        lock (_gate) asking = _runs.GetValueOrDefault(answer.RunId)?.Prompt;
        if (asking is null || asking.Asked.Id != answer.PromptId) return "The run does not ask that any more.";
        return asking.Take(answer.Answer) ? null : "That is not an answer to what the run asked.";
    }

    /// <summary>Something to do with a run. What went wrong, or null.</summary>
    public async Task<string?> CommandAsync(string json)
    {
        if (RunnerProtocol.Read<RunCommand>(json) is not { } command) return "That is no command.";
        Hosted? hosted;
        lock (_gate) hosted = _runs.GetValueOrDefault(command.RunId);
        var state = hosted?.State ?? store.Load(command.RunId);
        if (state is null) return "This machine has no such run.";
        // Only runs of the repositories the runner serves are steered from the server.
        if (!(await ServedAsync()).Any(repository => PathComparer.Equals(Path.GetFullPath(repository.Path), Path.GetFullPath(state.RepoPath))))
            return "That run is in a repository this runner does not serve.";
        var active = hosted is { Work.IsCompleted: false };
        try
        {
            switch (command.Verb)
            {
                case RunCommand.Say:
                    if (command.Text?.Trim() is not { Length: > 0 } text) return "There is nothing to say.";
                    if (active && hosted!.Pipeline is { HasEnded: true }) return "The run is ending; write once it has.";
                    // Its images are fetched first: where one cannot be, nothing is said, and the answer names it.
                    var attached = await AttachedAsync(state, command);
                    if (active) hosted!.Pipeline!.Say(text, attached: attached);
                    else await ContinueAsync(state, text, attached);
                    return null;

                case RunCommand.Abort:
                    if (active) hosted!.Cancel.Cancel();
                    else await AbandonAsync(state);
                    return null;

                case RunCommand.Resume:
                    if (active) return "This run is at work.";
                    await ResumeAsync(state);
                    return null;

                case RunCommand.Retry:
                    if (active) return "This run is at work.";
                    // A run that failed or was interrupted still holds its task of the queue: the new run goes on
                    // with it, under its key, and the old one, resumed later, tells the queue nothing.
                    var held = state.Status == RunStatus.Aborted ? null : state.Queue;
                    await StartAsync(state.RepoPath, state.Task, held, store.Attachments(state));
                    if (held is not null && store.Load(state.Id) is { } old)
                    {
                        old.Queue = null;
                        store.Save(old);
                    }

                    return null;

                case RunCommand.Update:
                    if (active) return "This run is at work.";
                    await UpdateAsync(state);
                    return null;

                case RunCommand.Publish:
                    if (active) return "This run is at work.";
                    await PublishAsync(state);
                    return null;

                case RunCommand.Continue:
                    hosted?.Pipeline?.ContinueNow();
                    return null;

                default:
                    return $"This runner does not know '{command.Verb}'. It may be older than the server.";
            }
        }
        catch (Exception e) when (e is PipelineException or InvalidOperationException or IOException)
        {
            return e.Message;
        }
        finally
        {
            Wake();
        }
    }

    // ---- Hosting ------------------------------------------------------------------------------

    /// <summary>Starts a run for a task in a repository, from the newest state of its main branch where there is one.</summary>
    public async Task<RunState> StartAsync(string repository, string task, QueueLink? from = null, IReadOnlyList<string>? images = null)
    {
        Attachments.Check(images ?? []);
        var config = CidConfig.Load(store, repository);
        var points = await StartPoints.FindAsync(repository, config, CancellationToken.None);
        var state = await Pipeline.CreateRunAsync(store, config, repository, task, CancellationToken.None, points.Remote ?? points.Here, images);
        if (from is not null)
        {
            // Saved before the pipeline begins, so that whoever takes the run up tells the queue how it ended.
            state.Queue = from;
            store.Save(state);
        }

        var (pipeline, hosted) = Host(config, state);
        hosted.Work = Ended(Task.Run(() => pipeline.RunAsync(hosted.Cancel.Token)));
        Wake();
        return state;
    }

    /// <summary>
    /// The images of a message, fetched from the server and kept with the attachments of the run,
    /// where the agents may read. Null for a message without any.
    /// </summary>
    private async Task<IReadOnlyList<string>?> AttachedAsync(RunState state, RunCommand command)
    {
        if (command.Images is not { Count: > 0 } images) return null;
        if (queue is null || command.Message is not { Length: > 0 } message)
            throw new PipelineException("The message came with images, and this runner knows no server to fetch them from.");

        using var fetched = await queue.FetchMessageImagesAsync(message, images, CancellationToken.None);
        var folder = store.AttachmentsDir(state.Id);
        return [.. Attachments.Keep(store, state.Id, fetched.Paths).Select(name => Path.Combine(folder, name))];
    }

    private async Task ContinueAsync(RunState done, string text, IReadOnlyList<string>? attached = null)
    {
        Task before;
        lock (_gate) before = _runs.GetValueOrDefault(done.Id)?.Work ?? Task.CompletedTask;
        var config = CidConfig.Load(store, done.RepoPath);
        var state = store.Load(done.Id) ?? done;
        if (state.Status != RunStatus.Done) throw new InvalidOperationException("Only a run that is done can be taken up again with a message.");

        var (pipeline, hosted) = Host(config, state);
        pipeline.Say(text, attached: attached);
        hosted.Work = Ended(Task.Run(async () =>
        {
            await before.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await pipeline.ContinueAsync(hosted.Cancel.Token);
        }));
    }

    private Task ResumeAsync(RunState run)
    {
        var config = CidConfig.Load(store, run.RepoPath);
        var state = store.Load(run.Id) ?? run;
        if (!state.CanResume) throw new InvalidOperationException("Only a run that was interrupted or failed can be resumed.");
        var (pipeline, hosted) = Host(config, state);
        hosted.Work = Ended(Task.Run(() => pipeline.ResumeAsync(hosted.Cancel.Token)));
        return Task.CompletedTask;
    }

    private async Task UpdateAsync(RunState done)
    {
        var config = CidConfig.Load(store, done.RepoPath);
        var state = store.Load(done.Id) ?? done;
        // What stands in the way is said before the run is shown at work.
        await Pipeline.CheckUpdateAsync(state, CancellationToken.None, forges);
        var (pipeline, hosted) = Host(config, state);
        hosted.Work = Ended(Task.Run(() => pipeline.UpdateAsync(hosted.Cancel.Token)));
    }

    private async Task PublishAsync(RunState kept)
    {
        var config = CidConfig.Load(store, kept.RepoPath);
        var state = store.Load(kept.Id) ?? kept;
        await Publisher.PublishLaterAsync(store, config, state, _ => { }, CancellationToken.None, Queue(config, state), forges);
        lock (_gate) _runs.Remove(state.Id); // The disk has it as it is now.
    }

    /// <summary>Ends a run that nothing works on: only one that was interrupted, as any other has ended already.</summary>
    private async Task AbandonAsync(RunState known)
    {
        var state = store.Load(known.Id) ?? known;
        if (!state.IsInterrupted()) throw new InvalidOperationException("This run is not at work, and has ended.");
        Pipeline.Abandon(store, state);
        if (state.Queue is not null)
        {
            CidConfig config;
            try
            {
                config = CidConfig.Load(store, state.RepoPath);
            }
            catch (PipelineException)
            {
                config = new CidConfig();
            }

            await QueueReport.TellAsync(store, config, state, Queue(config, state));
        }

        lock (_gate) _runs.Remove(state.Id);
    }

    private QueueClient? Queue(CidConfig config, RunState state) =>
        state.Queue is { } link ? QueueClient.To(link.Server, config, http) : null;

    private (Pipeline Pipeline, Hosted Hosted) Host(CidConfig config, RunState state)
    {
        var hosted = new Hosted(state);
        var pipeline = new Pipeline(store, config, agents(config), new Interaction(this, hosted), state, forges: forges, queue: Queue(config, state));
        pipeline.Changed += _ => Wake();
        hosted.Pipeline = pipeline;
        lock (_gate) _runs[state.Id] = hosted;
        return (pipeline, hosted);
    }

    /// <summary>The work of a run, which tells the server once more when it is over, however it ended.</summary>
    private async Task Ended(Task work)
    {
        try
        {
            await work;
        }
        catch (Exception e) when (e is OperationCanceledException or PipelineException)
        {
            // How it ended is in its state.
        }
        finally
        {
            Wake();
        }
    }

    /// <summary>Whether a run of the runner is at work.</summary>
    public bool AnyActive
    {
        get
        {
            lock (_gate) return _runs.Values.Any(run => !run.Work.IsCompleted);
        }
    }

    /// <summary>Waits until the run is no longer at work; at once where the runner does not host it.</summary>
    public Task EndedAsync(string runId)
    {
        lock (_gate) return _runs.GetValueOrDefault(runId)?.Work ?? Task.CompletedTask;
    }

    /// <summary>Interrupts the runs at work, so that they can be resumed, and waits a moment for them.</summary>
    public async Task StopAsync()
    {
        List<Hosted> runs;
        lock (_gate) runs = [.. _runs.Values];
        foreach (var run in runs.Where(run => !run.Work.IsCompleted))
        {
            run.Pipeline?.Interrupt();
            run.Cancel.Cancel();
        }

        await Task.WhenAny(Task.WhenAll(runs.Select(run => run.Work)), Task.Delay(TimeSpan.FromSeconds(3)));
        await SyncAsync();
    }

    private sealed class Hosted(RunState state)
    {
        public RunState State { get; } = state;
        public CancellationTokenSource Cancel { get; } = new();
        public Task Work { get; set; } = Task.CompletedTask;
        public Pipeline? Pipeline { get; set; }
        public Asking? Prompt { get; set; }
    }

    /// <summary>What a run asks at this moment, and how an answer of the server is taken for it.</summary>
    private sealed class Asking(RunPrompt asked, Func<JsonElement, bool> take)
    {
        public RunPrompt Asked { get; } = asked;

        public bool Take(JsonElement answer) => take(answer);
    }

    /// <summary>Sends what a run asks to the server, and waits for the answer from there.</summary>
    private sealed class Interaction(RunnerHost host, Hosted hosted) : IRunInteraction
    {
        public Task<IReadOnlyList<string>> AnswerQuestionsAsync(IReadOnlyList<AnalysisQuestion> questions, CancellationToken ct) =>
            Ask<IReadOnlyList<string>, List<string>>(RunPrompt.Questions,
                new QuestionsAsked { Questions = [.. questions], Asker = hosted.State.Current.Id != StageId.Analysis ? "implementer" : "analyst" },
                answers => answers.Count == questions.Count ? answers : null, ct);

        public Task<PlanDecision> ReviewPlanAsync(AnalysisResult analysis, CancellationToken ct) =>
            Ask<PlanDecision, PlanDecision>(RunPrompt.Plan, analysis, decision => Enum.IsDefined(decision.Choice) ? decision : null, ct);

        public async Task<EscalationChoice> ResolveEscalationAsync(IReadOnlyList<Finding> open, int rounds, CancellationToken ct) =>
            (await Ask<Chosen<EscalationChoice>, Chosen<EscalationChoice>>(RunPrompt.Escalation, new EscalationAsked { Open = [.. open], Rounds = rounds },
                chosen => Enum.IsDefined(chosen.Choice) ? chosen : null, ct)).Choice;

        public async Task<PublishChoice> ConfirmPublishAsync(PrDraft draft, CancellationToken ct) =>
            (await Ask<Chosen<PublishChoice>, Chosen<PublishChoice>>(RunPrompt.Publish, draft, chosen => Enum.IsDefined(chosen.Choice) ? chosen : null, ct)).Choice;

        public Task<PermissionAnswer> AllowAsync(PermissionQuestion question, CancellationToken ct) =>
            Ask<PermissionAnswer, PermissionAnswer>(RunPrompt.Permission, question, answer => answer, ct);

        public Task<RuleDecision> ConfirmRuleAsync(string rule, CancellationToken ct) =>
            Ask<RuleDecision, RuleDecision>(RunPrompt.Rule, new RuleAsked { Rule = rule }, decision => decision, ct);

        private async Task<T> Ask<T, TRead>(string kind, object payload, Func<TRead, T?> accept, CancellationToken ct) where T : class where TRead : class
        {
            var answer = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var aborted = ct.Register(() => answer.TrySetCanceled(ct));
            var asked = new RunPrompt { Id = Guid.NewGuid().ToString("N")[..12], Kind = kind, Payload = JsonSerializer.SerializeToElement(payload, payload.GetType(), Json.Line) };
            hosted.Prompt = new Asking(asked, given =>
            {
                try
                {
                    return given.Deserialize<TRead>(Json.Line) is { } read && accept(read) is { } accepted && answer.TrySetResult(accepted);
                }
                catch (JsonException)
                {
                    return false;
                }
            });
            host.Wake();
            try
            {
                return await answer.Task;
            }
            finally
            {
                hosted.Prompt = null;
                host.Wake();
            }
        }
    }
}

/// <summary>One of several choices, as the answer to an escalation or to the publish: <c>{"choice": "publish"}</c>.</summary>
public sealed record Chosen<T>(T Choice) where T : struct, Enum;
