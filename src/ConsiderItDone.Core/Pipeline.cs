using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ConsiderItDone.Core;

/// <summary>
/// Works one task from the requirements to the pull request: analysis, implementation, review
/// (back to the implementer while something blocks), report, publish. Every agent is a process
/// of its own with a fresh context; what one hands to the next is a document, never a memory.
/// </summary>
public sealed class Pipeline
{
    private const int MaxQuestionRounds = 3;
    private static readonly string[] ReadOnlyTools = ["Read", "Grep", "Glob"];

    /// <summary>
    /// What every agent may do unasked, wherever it looks: search for files and in them. Inside the
    /// worktree Claude Code allows it anyway; outside, such as in the package cache or a project
    /// beside it, it would ask each time, and an agent that looks around asks a lot.
    /// </summary>
    private static readonly string[] AlwaysAllowed = ["Glob", "Grep"];

    private readonly RunStore _store;
    private readonly CidConfig _config;
    private readonly IAgentRunner _agent;

    /// <summary>The clock a run waits by for the limit of the plan; tests set it.</summary>
    private readonly TimeProvider _time;
    private readonly IRunInteraction _ui;
    private readonly RunState _state;
    private readonly Prompts _prompts;
    private readonly Git _git;
    private readonly ShellRunner _shell;
    private readonly Forges _forges;
    private readonly QueueClient? _queue;
    private DateTimeOffset _lastSave;

    /// <param name="shell">Runs the commands of the configuration; the shell of the system where none is given.</param>
    /// <param name="forges">The tools that speak to the host of the pull request; those installed where none are given.</param>
    /// <param name="queue">
    /// The queue a run of one of its tasks tells how it ended; where none is given, the one the
    /// task came from, with the token of the configuration.
    /// </param>
    public Pipeline(
        RunStore store, CidConfig config, IAgentRunner agent, IRunInteraction ui, RunState state, ShellRunner? shell = null, Forges? forges = null,
        QueueClient? queue = null, TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _shell = shell ?? Shell.RunAsync;
        _forges = forges ?? Forges.Installed;
        _queue = queue;
        _store = store;
        _config = config;
        _agent = agent;
        _ui = ui;
        _state = state;
        _prompts = new Prompts(store, state.RepoPath);
        _git = new Git(state.WorktreePath);
    }

    /// <summary>Raised on every change of the run, on whatever thread the change happened.</summary>
    public event Action<RunState>? Changed;

    /// <summary>
    /// Sets a run up: a branch in a worktree outside the repository, so the user's checkout stays
    /// as it is. The branch begins at <paramref name="from"/>, or where the checkout stands.
    /// Uncommitted changes are not part of the run.
    /// </summary>
    /// <param name="attachments">
    /// Images that come with the task, such as mockups. They are copied into the folder of the run,
    /// where the agents read them, and never into the worktree.
    /// </param>
    public static async Task<RunState> CreateRunAsync(
        RunStore store, CidConfig config, string directory, string task, CancellationToken ct, StartPoint? from = null,
        IReadOnlyList<string>? attachments = null)
    {
        // Said before anything is set up, and not as the end of a run that worked for an hour.
        var images = attachments ?? [];
        Attachments.Check(images);
        var mutation = config.Mutation.Trim().ToLowerInvariant();
        if (!MutationMode.IsKnown(mutation))
            throw new PipelineException($"\"mutation\" is \"{config.Mutation}\" in the configuration; it is \"off\", \"estimated\" or \"measured\".");
        if (mutation == MutationMode.Measured && config.MutationTest.Trim().Length == 0)
            throw new PipelineException(
                "\"mutation\" is \"measured\", which runs the tests, and \"mutation_test\" does not say how. "
                + "Set it to the command that runs one test, such as \"dotnet test {module} --filter {test}\", or set \"mutation\" to \"estimated\".");

        Forges.KindNamed(config.Forge);

        var here = new Git(directory);
        var root = Path.GetFullPath(await here.LineAsync(ct, "rev-parse", "--show-toplevel"));
        var git = new Git(root);
        var slug = Slug(task);
        var id = $"{DateTime.Now:yyyyMMdd-HHmmss}-{slug}";

        // The same task twice within a second, as a retry can be, would otherwise write over the first run.
        for (var again = 2; Directory.Exists(Path.Combine(store.RunsDir, id)); again++)
            id = $"{DateTime.Now:yyyyMMdd-HHmmss}-{slug}-{again}";

        var state = new RunState
        {
            Id = id,
            Task = task.Trim(),
            RepoPath = root,
            WorktreePath = Path.Combine(store.WorktreesDir, id),
            Branch = $"{config.BranchPrefix}{slug}-{Guid.NewGuid().ToString("N")[..4]}",
            BaseBranch = from?.BaseBranch ?? await git.LineAsync(ct, "branch", "--show-current"),
            BaseCommit = from?.Commit ?? await git.LineAsync(ct, "rev-parse", "HEAD"),
            Status = RunStatus.Running,
            OwnerPid = Environment.ProcessId,
            CreatedAt = DateTimeOffset.Now,
            Stages = Enum.GetValues<StageId>()
                .Where(stage => stage != StageId.Mutation || mutation != MutationMode.Off)
                .Select(stage => new StageState { Id = stage })
                .ToList(),
        };

        try
        {
            // Before the worktree, so that an image that cannot be copied leaves no branch behind.
            state.Attachments = Attachments.Keep(store, id, images);
            Directory.CreateDirectory(store.WorktreesDir);
            await git.RunAsync(ct, "worktree", "add", "--no-track", "-b", state.Branch, state.WorktreePath, state.BaseCommit);
        }
        catch (Exception) when (images.Count > 0)
        {
            // Nor are the images of a run that was never set up left behind.
            try
            {
                Directory.Delete(store.RunDir(id), recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }

            throw;
        }

        store.Write(id, "task.md", state.Task + "\n");
        store.Save(state);
        return state;
    }

    public Task RunAsync(CancellationToken ct) => WorkAsync(
        async () =>
        {
            _store.BeginChat(_state.Id);
            _subjects = await SubjectsAsync(ct);

            // Said once, at the start, so that the details of the pull request name them.
            if (_state.Attachments.Count > 0)
            {
                Journal(
                    StageId.Analysis,
                    JournalKind.Note,
                    $"The task came with {Count(_state.Attachments.Count, "image")}: {string.Join(", ", _state.Attachments)}.");
            }

            await FromAnalysisAsync(null, ct);
            _state.Status = RunStatus.Done;
        },
        ct);

    /// <summary>
    /// Says that the cancellation that comes next ends the process that works the run, and not the
    /// user's wish: the run is interrupted rather than aborted, and can be taken up again where it
    /// stopped with <see cref="ResumeAsync"/>.
    /// </summary>
    public void Interrupt() => _interrupting = true;

    private volatile bool _interrupting;

    /// <summary>
    /// Works a run and says how it ended: done, failed with its reason, aborted by the user, or
    /// interrupted with the process that worked it. A run of a task of the queue tells the queue
    /// as well, where it is done or was aborted.
    /// </summary>
    private async Task WorkAsync(Func<Task> work, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                try
                {
                    await work();
                    break;
                }
                catch (LimitReachedException hit) when (!ct.IsCancellationRequested)
                {
                    // No fault of the run: it waits for the plan to start anew, and goes on where it stopped,
                    // as after an interruption. An agent refused after Continue now has the run wait again.
                    _pastKnownLimit = false;
                    _continueAsked = false;
                    var pause = Pause(hit.Limit);
                    await WaitForLimitAsync(pause, ct);
                    work = () => ResumeWorkAsync(null, ct, pause);
                }
            }
        }
        catch (Exception e) when (_interrupting && e is not RunAbortedException && (e is OperationCanceledException || ct.IsCancellationRequested))
        {
            MarkInterrupted();
        }
        catch (Exception e) when (e is OperationCanceledException or RunAbortedException)
        {
            Stop(RunStatus.Aborted, null);
        }
        catch (Exception e)
        {
            Stop(RunStatus.Failed, e is PipelineException ? e.Message : $"{e.GetType().Name}: {e.Message}");
        }
        finally
        {
            HasEnded = true;
            Publish();
        }

        // After the end is saved: the queue can only learn of it, never change it. What it answered is in
        // the conversation and the journal alone, so the run is not saved again: meanwhile, while the queue
        // was slow, the run may have been published, and its pull request would be written over.
        QueueTold = await QueueReport.TellAsync(_store, _config, _state, _queue);
        if (QueueTold is not null) Changed?.Invoke(_state);
    }

    /// <summary>
    /// What the run wrote of telling the queue at its last end: that it was told, that it was left
    /// as it is and why, or that it could not be told. Null for a run that is not of a task of the
    /// queue, or one that told it nothing.
    /// </summary>
    public string? QueueTold { get; private set; }

    /// <summary>The run from its analysis to its end. Taken up again, the analysis goes on where it stopped.</summary>
    private async Task FromAnalysisAsync(Stopped? stopped, CancellationToken ct)
    {
        var requirements = await AnalyseAsync(ct, stopped);
        _requirements = requirements;
        if (_state.Answer is not null)
        {
            // A task that asked for an answer has it: there is nothing to build, check or publish.
            foreach (var stage in _state.Stages.Where(stage => stage.Id != StageId.Analysis))
                End(stage.Id, StageStatus.Skipped, "nothing to change");
            return;
        }

        await FromImplementationAsync(requirements, null, ct);
    }

    /// <summary>The run from its implementation to its end. Taken up again, the implementer goes on where it stopped.</summary>
    private async Task FromImplementationAsync(string requirements, Stopped? stopped, CancellationToken ct)
    {
        await ImplementAsync(requirements, ct, stopped);

        // Mutation testing works beside the first round of the review, on the change as it is
        // once the branch was brought up to date: neither needs what the other finds.
        _mutateBeside = true;
        await FinishAsync(requirements, [], ct);
    }

    /// <summary>Whether mutation testing is still to come, beside the first round that reviews the whole change.</summary>
    private bool _mutateBeside;

    /// <summary>
    /// A round of the whole review with mutation testing beside it. Where the review fails or is
    /// stopped, mutation testing is stopped with it, and both come again when the run goes on.
    /// </summary>
    private async Task<(ReviewResult Review, List<Finding> Unnoticed)> ReviewBesideMutationAsync(string requirements, int round, CancellationToken ct)
    {
        _mutateBeside = false;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var mutation = MutateAsync(requirements, stop.Token, beside: true);
        ReviewResult review;
        try
        {
            review = await ReviewRoundAsync(requirements, round, [], ct);
        }
        catch
        {
            await stop.CancelAsync();
            try
            {
                await mutation;
            }
            catch (Exception)
            {
                // What stopped the review is what the run stops for.
            }

            throw;
        }

        return (review, await mutation);
    }

    /// <summary>The second worktree of the run, in which faults are tried while the review reads the first.</summary>
    private string MutationWorktree => _state.WorktreePath.TrimEnd('/', '\\') + "-mutation";

    /// <summary>Removes the second worktree, whatever state it was left in. A folder that cannot be removed now is removed by the next tidying.</summary>
    private async Task RemoveMutationWorktreeAsync()
    {
        var path = MutationWorktree;
        if (!Directory.Exists(path)) return;
        await _git.TryRunAsync(CancellationToken.None, "worktree", "remove", "--force", path);
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A build server may still hold a file in it.
        }

        await _git.TryRunAsync(CancellationToken.None, "worktree", "prune");
    }

    /// <summary>What the user writes to the run while it works.</summary>
    public Mailbox Inbox { get; } = new();

    /// <summary>
    /// Whether the run ended here. What is written to it from then on is read by nobody in this
    /// pipeline, though it may still be telling the queue: it is for a round of its own.
    /// </summary>
    public bool HasEnded
    {
        get => _ended;
        private set => _ended = value;
    }

    private volatile bool _ended;

    /// <summary>
    /// Takes what the user writes to the run. The analyst or implementer at work reads it before
    /// its next step. Written while another agent works, or after the end, it goes to the
    /// implementer as a request of its own, and the review and the report follow again.
    /// </summary>
    /// <param name="pictures">The pictures of the run it is about, which the agent is told to look at again.</param>
    /// <param name="attached">Images the user attached to what they wrote, kept in the folder of the attachments of the run.</param>
    public void Say(string text, IReadOnlyList<string>? pictures = null, IReadOnlyList<string>? attached = null)
    {
        text = text.Trim();
        if (text.Length == 0) return;
        var stage = _state.Current.Id;
        var about = (pictures is { Count: > 0 } ? Texts.AboutPictures(pictures) : "") + (attached is { Count: > 0 } ? Texts.AboutAttached(attached) : "");
        Chat(stage, ChatKind.You, text, images: attached is { Count: > 0 } ? [.. pictures ?? [], .. attached] : pictures);
        Journal(stage, JournalKind.Human, Texts.WroteToTheRun + text + about);
        Inbox.Post(text + about);
    }

    /// <summary>
    /// Works what the user wrote after the run ended: the implementer does it, in its own session
    /// where that is still there, and where it changed something the review and the report follow
    /// again, and the pull request gets the new commits. What it only answered ends there.
    /// </summary>
    public Task ContinueAsync(CancellationToken ct) => WorkAsync(
        async () =>
        {
            _afterEnd = true;
            _state.Status = RunStatus.Running;
            _state.Error = null;
            _state.OwnerPid = Environment.ProcessId;
            Publish();

            await Worktrees.RestoreAsync(_state, ct);
            _subjects = await SubjectsAsync(ct);
            var requirements = _requirements = ReadRequirements();
            LoadImplementation();

            // What the reviewers of the rounds before the end found goes on; without it, the next
            // round would write over it in history.md.
            LoadHistory();

            if (await RequestsAsync(ct))
            {
                ReopenTheEnd();
                await FinishAsync(requirements, [], ct);
            }

            // What was published before stays published; a worktree is only there while a run works.
            if (_state.PrUrl is not null) await Worktrees.RemoveAsync(_state, CancellationToken.None);
            _state.Status = RunStatus.Done;
        },
        ct);

    /// <summary>Review, report and publish are to come again: what the implementer changed after them is not in them.</summary>
    private void ReopenTheEnd()
    {
        foreach (var stage in _state.Stages.Where(s => s.Id is StageId.Review or StageId.Report or StageId.Publish))
        {
            stage.Status = StageStatus.Pending;
            stage.Detail = null;
            stage.Asking = null;
        }

        Publish();
    }

    // ---- Bringing an open pull request up to date --------------------------------------------

    /// <summary>
    /// Brings the pull request of a run that is done up to date with the branch it goes to, which
    /// moved on since it was opened, as it does whenever another pull request is merged: one that
    /// now has conflicts cannot be merged as it stands. What came in is merged as before the review,
    /// and the implementer resolves the conflicts, builds and runs the tests. Where that changed the
    /// change, it is reviewed and written up again. Then the new commits go to the pull request,
    /// which the user opened, as what they ask for after the end does.
    /// </summary>
    /// <exception cref="PipelineException">
    /// The run has no pull request, is not done, or its pull request was merged or closed. Nothing
    /// of the run changes then.
    /// </exception>
    public async Task UpdateAsync(CancellationToken ct)
    {
        await CheckUpdateAsync(_state, ct, _forges);
        await WorkAsync(() => UpdateWorkAsync(ct), ct);
    }

    /// <summary>
    /// Says why the pull request of a run cannot be brought up to date, where it cannot: a surface
    /// asks before it shows the run at work.
    /// </summary>
    /// <exception cref="PipelineException">The run has no pull request, is not done, or its pull request was merged or closed.</exception>
    public static async Task CheckUpdateAsync(RunState state, CancellationToken ct, Forges? forges = null)
    {
        if (state.PrUrl is null) throw new PipelineException("This run has no pull request to bring up to date.");
        if (state.Status != RunStatus.Done)
        {
            throw new PipelineException(state.Status switch
            {
                RunStatus.Aborted => "This run was aborted, and an aborted run stays ended.",
                RunStatus.Failed or RunStatus.Interrupted => "This run stopped before its end: Resume takes it up, and it brings its branch up to date before it pushes.",
                _ => "This run is at work: it brings its branch up to date itself before it pushes.",
            });
        }

        // A pull request that was merged or closed is past changing. Where its host cannot be asked, the push says.
        if (await PullRequests.StatusAsync(state.PrUrl, state.RepoPath, ct, forges) is { IsOpen: false } status)
            throw new PipelineException($"The {PullRequests.Noun(state.PrUrl)} was {status.State.ToLowerInvariant()}: there is nothing to bring up to date.");
    }

    private async Task UpdateWorkAsync(CancellationToken ct)
    {
        _afterEnd = true;
        _state.Status = RunStatus.Running;
        _state.Error = null;
        _state.OwnerPid = Environment.ProcessId;
        Publish();

        await Worktrees.RestoreAsync(_state, ct);
        _subjects = await SubjectsAsync(ct);
        var requirements = _requirements = ReadRequirements();
        LoadImplementation();
        LoadHistory();

        var caughtUp = await CatchUpAsync(ct);

        // What the user wrote meanwhile is done as it is after the end.
        var asked = await RequestsAsync(ct);
        if (asked) _resolved = null;
        if (caughtUp == CatchUp.Changed || asked)
        {
            ReopenTheEnd();
            await FinishAsync(requirements, [], ct, FinishFrom.Review);
        }
        else if (caughtUp == CatchUp.Clean)
        {
            // What came in fit, and the implementer changed nothing for it: the change is the one
            // reviewed, and the pull request only lacks the merge. Where more came in meanwhile that
            // changed the change after all, it is reviewed and written up first.
            if (!await PublishAsync(Drafted() ?? new PrDraft(), ct)) await FinishAsync(requirements, [], ct, FinishFrom.Review);
        }
        else
        {
            var target = $"{_config.Remote}/{_state.BaseBranch}";
            Chat(
                StageId.Publish,
                ChatKind.Note,
                _fetchProblem is { Length: > 0 } problem
                    ? $"Could not ask {_config.Remote} for the newest state of {_state.BaseBranch}, so the pull request was not brought up to date: {problem}"
                    : $"Nothing came in on {target} that the pull request lacks: it is up to date.");
        }

        await EndAsync();
    }

    // ---- Resuming ---------------------------------------------------------------------------

    /// <summary>
    /// Where a run that is taken up again stopped: the stage, what it waited for if it waited, and
    /// why the run failed if it did.
    /// </summary>
    private sealed record Stopped(StageState Stage, AskKind? Asking, string? Reason)
    {
        public bool Waits(AskKind kind) => Asking == kind;
    }

    /// <summary>
    /// Takes a run up again where it stopped: one that was interrupted, because the process that
    /// worked it ended, and one that failed. It stays the same run, on its branch and in its
    /// worktree, and what was agreed and committed stays. The step that was cut off or failed is
    /// done again: the analyst and the implementer go on in their sessions, and a question that
    /// waited for the user is asked again.
    /// </summary>
    /// <exception cref="PipelineException">The run is done, aborted, or at work in another process.</exception>
    public async Task ResumeAsync(CancellationToken ct)
    {
        if (!_state.CanResume)
        {
            throw new PipelineException(_state.Status switch
            {
                RunStatus.Done => "This run is done: there is nothing to take up again.",
                RunStatus.Aborted => "This run was aborted, and an aborted run stays ended.",
                _ => "This run is at work in another process.",
            });
        }

        var reason = _state.Status == RunStatus.Failed ? _state.Error ?? "" : null;
        var pause = _state.Limit;
        await WorkAsync(
            async () =>
            {
                // It waited for the limit of the plan when its process ended: it waits on, where the time has not come.
                if (pause is not null) await WaitForLimitAsync(pause, ct);
                await ResumeWorkAsync(pause is null ? reason : null, ct, pause);
            },
            ct);
    }

    /// <summary>
    /// Lets the run go on now where it waits for the limit of the plan, as for a user who changed their
    /// plan or added credit. It asks the agent again rather than what is known of the limit; should the
    /// agent still be refused, the run waits again. Nothing happens for a run that does not wait.
    /// </summary>
    public void ContinueNow()
    {
        _pastKnownLimit = true;
        _continueAsked = true;
        try
        {
            _continue?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private volatile CancellationTokenSource? _continue;

    /// <summary>The user let the run go on past what usage.json says of the limit: only an agent's refusal stops it now.</summary>
    private volatile bool _pastKnownLimit;

    /// <summary>Continue now came while no wait could hear it yet: the next wait ends at once.</summary>
    private volatile bool _continueAsked;

    /// <summary>An agent ran into the limit of the plan, or would have: the run waits for it to start anew.</summary>
    private sealed class LimitReachedException(UsageLimit limit) : Exception("The limit of the plan is reached.")
    {
        public UsageLimit Limit { get; } = limit;
    }

    /// <summary>
    /// When a run goes on after the limit of the plan: a minute after its window starts anew, for the
    /// clocks to agree, and a quarter of an hour on where nobody said when.
    /// </summary>
    private LimitPause Pause(UsageLimit limit)
    {
        var now = _time.GetUtcNow();
        var goesOn = limit.ResetsAt is { } resets && resets > now ? resets.AddMinutes(1) : now.AddMinutes(15);
        return new LimitPause(limit.Window ?? "plan", now, goesOn);
    }

    /// <summary>
    /// Waits until the run goes on after the limit of the plan, or the user lets it go on now. The run
    /// stays at work in this process meanwhile, and says what it waits for; its clocks stand still. Where
    /// the process ends, the run keeps <see cref="RunState.Limit"/>, and whoever works it next waits on.
    /// </summary>
    private async Task WaitForLimitAsync(LimitPause pause, CancellationToken ct)
    {
        foreach (var stage in _state.Stages.Where(s => s.Status == StageStatus.Running)) StopClock(stage);
        var told = _state.Limit != pause;
        _state.Limit = pause;
        _state.Status = RunStatus.Running;
        _state.Error = null;
        _state.OwnerPid = Environment.ProcessId;
        if (told) Chat(_state.Current.Id, ChatKind.Note, Texts.WaitsForLimit(pause));
        Publish();

        var left = pause.GoesOnAt - _time.GetUtcNow();
        if (left <= TimeSpan.Zero) return;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _continue = wait;
        try
        {
            // Asked before the wait could be cancelled, Continue now is heard here.
            if (!_continueAsked) await Task.Delay(left, _time, wait.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // The user let it go on now.
        }
        finally
        {
            _continue = null;
            _continueAsked = false;
        }
    }

    /// <summary>The run goes on in the step it waited in: its clocks run again, and the journal says how long it waited.</summary>
    private void WentOn(LimitPause pause)
    {
        _state.Limit = null;
        foreach (var stage in _state.Stages.Where(s => s.Status == StageStatus.Running)) stage.ActiveSince ??= DateTimeOffset.UtcNow;
        var note = Texts.WentOnAfterLimit(pause, _time.GetUtcNow());
        Journal(_state.Current.Id, JournalKind.Note, note);
        Chat(_state.Current.Id, ChatKind.Note, note);
    }

    /// <summary>
    /// The limit an agent ran into, with when it starts anew from what is known of it where the agent did
    /// not say, as when it was refused before it reported anything. Where it says, others learn of it.
    /// </summary>
    private UsageLimit Known(UsageLimit hit)
    {
        var now = _time.GetUtcNow();
        if (hit is { Window: { } window, ResetsAt: { } resets })
        {
            var reached = new UsageWindow(1, resets) { Reached = true };
            _store.SaveUsage(new PlanUsage(window == "session" ? reached : null, window == "week" ? reached : null, now));
            return hit;
        }

        return hit.ResetsAt is null && _store.LoadUsage()?.ReachedAt(now) is { } known ? new UsageLimit(hit.Window ?? known.Name, known.ResetsAt) : hit;
    }

    /// <param name="reason">Why the run failed; null for one that was interrupted.</param>
    /// <param name="pause">The limit of the plan it waited for; null where it did not.</param>
    private async Task ResumeWorkAsync(string? reason, CancellationToken ct, LimitPause? pause = null)
    {
        // Where it stopped, read before anything changes: the first stage at work, waiting or failed,
        // and where there is none, the first one still ahead.
        var at = _state.Stages.FirstOrDefault(s => s.Status is StageStatus.Running or StageStatus.Waiting or StageStatus.Failed)
                 ?? _state.Stages.FirstOrDefault(s => s.Status == StageStatus.Pending);
        var stopped = at is null ? null : new Stopped(at, at.Status == StageStatus.Waiting ? at.Asking : null, pause is null ? reason : Texts.StoppedByLimit);
        foreach (var other in _state.Stages)
        {
            // A process that died left its clock running; the time since is no work. A later stage
            // that was at work as well, as the pull request is while the branch is brought up to
            // date, comes again from the start.
            other.ActiveSince = null;
            if (other != at && other.Status is StageStatus.Running or StageStatus.Waiting or StageStatus.Failed)
            {
                other.Status = StageStatus.Pending;
                other.Detail = null;
                other.Asking = null;
            }
        }

        _state.Status = RunStatus.Running;
        _state.Error = null;
        _state.OwnerPid = Environment.ProcessId;
        _state.Limit = null;
        var where = at is null ? "" : $" at {Texts.StageName(at.Id)}";
        var note = pause is not null
            ? Texts.WentOnAfterLimit(pause, _time.GetUtcNow())
            : reason is null
                ? $"Resumed after an interruption{where}."
                : reason.Trim().Length > 0 ? $"Resumed after it failed{where}: {reason.Trim()}" : $"Resumed after it failed{where}.";
        var noted = at?.Id ?? _state.Current.Id;
        Journal(noted, JournalKind.Note, note);
        Chat(noted, ChatKind.Note, note);

        await Worktrees.RestoreAsync(_state, ct);
        var (undone, repaired) = await TidyAsync(ct);
        _subjects = await SubjectsAsync(ct);
        var requirements = _requirements = ReadRequirements();
        LoadImplementation();
        LoadMutants();
        LoadHistory();

        // A run that came to its end once before was taken up after it: what the user wrote then
        // is told apart as it is in a round after the end that nothing cut off.
        _afterEnd = _store.ReadJournal(_state.Id).Any(Texts.EndsTheRun);

        if (stopped is null)
        {
            // Every stage is behind it: there is nothing left to do again.
            await EndAsync();
            return;
        }

        var stage = stopped.Stage;
        switch (stage.Id)
        {
            case StageId.Analysis:
                await FromAnalysisAsync(stopped, ct);
                break;

            case StageId.Implementation when stopped.Waits(AskKind.Rule) || File.Exists(_store.FilePath(_state.Id, LessonsFile)):
            {
                // What the user asked for after the end is done and committed; the lessons not decided
                // yet are put to them again: where the run waited for their word, and where it stopped
                // or failed while it kept one. Then the fix, and any rule kept, are reviewed, written up
                // and pushed, as they would have been.
                _afterEnd = true;
                Begin(StageId.Implementation, "a rule for this repository", resumed: true);
                await ProposeRulesAsync(ReadJson<List<ProposedRule>>(LessonsFile) ?? [], ct);
                End(StageId.Implementation, StageStatus.Done);
                if (_state.Stages.Where(s => s.Id is StageId.Review or StageId.Report or StageId.Publish).All(s => s.Status is StageStatus.Done or StageStatus.Skipped))
                    ReopenTheEnd();
                await FinishAsync(requirements, [], ct);
                break;
            }

            case StageId.Implementation when stage.Round <= 1 && _state.Answer is null:
                // Its first implementation; one that never began begins as it would have.
                await FromImplementationAsync(requirements, stage.Round == 0 ? null : stopped, ct);
                break;

            case StageId.Implementation when undone:
                // It was bringing the branch up to date, and the merge is undone: that comes again.
                End(StageId.Implementation, StageStatus.Done);
                await FinishAsync(requirements, [], ct);
                break;

            case StageId.Implementation:
            {
                var changed = await GoOnAsync(reason, ct);
                var end = _state.Stages.Where(s => s.Id is StageId.Review or StageId.Report or StageId.Publish).ToList();
                if (end.All(s => s.Status is StageStatus.Done or StageStatus.Skipped))
                {
                    // It worked on what the user asked after the end. What it only answered ends there.
                    if (!changed) break;
                    ReopenTheEnd();
                }

                await FinishAsync(requirements, [], ct, repaired ? FinishFrom.CatchingUp : FinishFrom.Review);
                break;
            }

            case StageId.Mutation when _state.Stage(StageId.Review).Round == 0 || !File.Exists(_store.FilePath(_state.Id, "mutation.json")):
            {
                // Stopped while it worked beside the first round of the review, that round comes again as well.
                var review = _state.Stage(StageId.Review);
                review.Round = 0;
                review.Status = StageStatus.Pending;
                // A fault may still be in place, where the process was killed while the tests ran
                // with it. Everything of the implementer is committed by now.
                await _git.RunAsync(ct, "reset", "--quiet", "--hard", "HEAD");
                var unnoticed = await MutateAsync(requirements, ct, resumed: true);
                await FinishAsync(requirements, unnoticed, ct);
                break;
            }

            case StageId.Mutation:
                // It was trying the implementer's answers to the faults again; the faults went to
                // the implementer once, and do not again.
                await _git.RunAsync(ct, "reset", "--quiet", "--hard", "HEAD");
                End(StageId.Mutation, StageStatus.Done, _mutants.Count > 0 ? MutationDetail(_mutants, _measured) : null);
                Journal(
                    StageId.Mutation,
                    JournalKind.Open,
                    "The implementer's answers to the faults the tests did not notice were being tried again when the run stopped. That was not done again.");
                await FinishAsync(requirements, [], ct, FinishFrom.Review);
                break;

            case StageId.Review when stopped.Waits(AskKind.Escalation)
                                     && ReadJson<ReviewResult>($"review-{stage.Round}.json") is { } open
                                     && open.Findings.Any(finding => finding.IsBlocking):
                // The findings that stay are put to the user again, without another review.
                await FinishAsync(requirements, stage.Round <= 1 ? Unnoticed() : [], ct, FinishFrom.Review, escalated: open);
                break;

            case StageId.Review:
                // The round that was cut off is done again under its number; before the first round
                // ends, what mutation testing found goes along, as it would have.
                if (stage.Status != StageStatus.Pending) stage.Round = Math.Max(0, stage.Round - 1);
                stage.Status = StageStatus.Pending;
                stage.Detail = null;
                stage.Asking = null;
                Publish();
                await FinishAsync(requirements, stage.Round == 0 ? Unnoticed() : [], ct);
                break;

            case StageId.Report:
                await FinishAsync(requirements, [], ct, FinishFrom.Report);
                break;

            default:
                // The pull request as it was written, asked about again; without its text, written again.
                if (Drafted() is { } draft) await FinishAsync(requirements, [], ct, FinishFrom.Publish, drafted: draft);
                else await FinishAsync(requirements, [], ct, FinishFrom.Report);
                break;
        }

        await EndAsync();
    }

    /// <summary>The run is done. What was published before stays published; a worktree is only there while a run works.</summary>
    private async Task EndAsync()
    {
        if (_state.PrUrl is not null) await Worktrees.RemoveAsync(_state, CancellationToken.None);
        _state.Status = RunStatus.Done;
    }

    /// <summary>
    /// Leaves the worktree so that a step can begin in it: a merge or a rebase that was cut off is
    /// undone, and where the commit the run starts from is not on its branch any more, as when
    /// bringing it up to date stopped halfway, it is put back to where the two meet.
    /// </summary>
    /// <returns>Whether a merge or rebase was undone, and whether the commit the run starts from was put back.</returns>
    private async Task<(bool Undone, bool Repaired)> TidyAsync(CancellationToken ct)
    {
        await RemoveMutationWorktreeAsync();
        var undone = false;
        foreach (var folder in new[] { "rebase-merge", "rebase-apply" })
        {
            if (await _git.TryLineAsync(ct, "rev-parse", "--git-path", folder) is not { Length: > 0 } path
                || !Directory.Exists(Path.GetFullPath(Path.Combine(_state.WorktreePath, path))))
                continue;

            await _git.RunAsync(ct, "rebase", "--abort");
            undone = true;
            break;
        }

        if (await _git.TryLineAsync(ct, "rev-parse", "--quiet", "--verify", "MERGE_HEAD") is not null)
        {
            await _git.RunAsync(ct, "merge", "--abort");
            undone = true;
        }

        var repaired = false;
        if (_state.BaseCommit.Length > 0
            && (await _git.TryRunAsync(ct, "merge-base", "--is-ancestor", _state.BaseCommit, "HEAD")).Code != 0
            && await _git.TryLineAsync(ct, "merge-base", "HEAD", _state.BaseCommit) is { Length: > 0 } fork)
        {
            _state.BaseCommit = fork;
            repaired = true;
        }

        if (undone)
        {
            Journal(
                StageId.Implementation,
                JournalKind.Note,
                "Bringing the branch up to date was cut off halfway; what it had begun was undone, and it is done again.");
        }

        return (undone, repaired);
    }

    /// <summary>
    /// The implementer, taken up again after its first implementation: in a round of fixes, with
    /// what the user asked for, or bringing the branch up to date. It goes on in its session, and
    /// what it answers is kept as an answer to a round of fixes is.
    /// </summary>
    /// <returns>Whether it changed anything.</returns>
    private async Task<bool> GoOnAsync(string? reason, CancellationToken ct)
    {
        Begin(StageId.Implementation, "going on where it stopped", resumed: true);
        var before = await _git.LineAsync(ct, "rev-parse", "HEAD");
        var fix = await ImplementerCallAsync(Texts.Interrupted(reason), ct);

        var responses = fix.Responses.Where(response => response.FindingId.Trim().Length > 0).ToList();

        // What the user asked in a round after the end that was cut off: for their words beside what
        // it was, and so that a request it gives no answer to is said, as in a round nothing cut off.
        var asked = _afterEnd ? ReadJson<List<Finding>>(AskedFile) ?? [] : [];
        var unanswered = asked.Where(request => responses.All(response => response.FindingId.Trim() != request.Id)).ToList();
        if (responses.Count > 0 || unanswered.Count > 0)
        {
            _history.AppendLine("Taken up again after an interruption:");
            foreach (var response in responses)
            {
                var rejected = Rejected(response);
                var id = response.FindingId.Trim();
                KeepWhatItWas(response, asked.FirstOrDefault(request => request.Id == id)?.Detail ?? response.Note);
                Journal(StageId.Implementation, rejected ? JournalKind.Rejected : JournalKind.Fixed, response.Note, id);
                _history.AppendLine($"- {response.FindingId.Trim()}: Implementer ({(rejected ? "rejected" : "fixed")}): {response.Note.ReplaceLineEndings(" ")}");
            }

            foreach (var request in unanswered)
            {
                Journal(StageId.Implementation, JournalKind.Open, "The implementer gave no answer to this request.", request.Id);
                _history.AppendLine($"- {request.Id}: Implementer: no answer.");
            }

            _history.AppendLine();
            KeepHistory();
        }

        // The ids of that round are in the journal only now: what the user writes next takes the next one.
        _requests = Math.Max(_requests, CountRequests());
        ForgetAsked();

        var reply = string.Join("\n\n", fix.Responses.Select(response => response.Note.Trim()).Where(note => note.Length > 0));
        Chat(StageId.Implementation, ChatKind.Result, reply.Length > 0 ? reply : "I went on from where I stopped.", "fix");
        JournalAll(StageId.Implementation, JournalKind.Assumption, fix.Assumptions);
        JournalAll(StageId.Implementation, JournalKind.Note, fix.AcceptanceTests.Where(test => test.Criterion.Trim().Length > 0).Select(Texts.AcceptanceNote));
        JournalAll(StageId.Implementation, JournalKind.Note, fix.Measurements.Where(measurement => measurement.What.Trim().Length > 0).Select(Texts.Measured));
        if (fix.Verification.Trim().Length > 0)
            Journal(StageId.Implementation, JournalKind.Note, $"Verification after going on where it stopped: {fix.Verification.Trim()}");
        await _git.CommitAllAsync(Message(fix.CommitMessage, "Go on after an interruption"), ct);
        await MeasureAsync(ct);
        End(StageId.Implementation, StageStatus.Done);
        return await _git.LineAsync(ct, "rev-parse", "HEAD") != before;
    }

    /// <summary>The faults the tests did not notice, as findings, from what mutation testing kept.</summary>
    private List<Finding> Unnoticed() =>
        _mutants.Where(mutant => mutant.Survived).Select(mutant => Texts.Unnoticed(mutant, _measured)).ToList();

    /// <summary>The pull request as the reporter wrote it, from what is kept of it; null where it is not.</summary>
    private PrDraft? Drafted()
    {
        var path = _store.FilePath(_state.Id, "pr.md");
        return _state.PrTitle is { Length: > 0 } title && File.Exists(path)
            ? new PrDraft { Title = title, Body = RunStore.ReadShared(path) }
            : null;
    }

    /// <summary>
    /// The process that works the run ends: the clocks of the stages at work stop, and what each
    /// did or waited for stays as it was, as after a crash, so that the run is taken up there.
    /// </summary>
    private void MarkInterrupted()
    {
        foreach (var stage in _state.Stages.Where(s => s.Status is StageStatus.Running or StageStatus.Waiting)) StopClock(stage);
        _state.Status = RunStatus.Interrupted;
        _state.Error = null;
    }

    /// <summary>
    /// Ends a run that was interrupted, and that nothing works on, for good: as aborting it while it
    /// worked would have. A run that failed needs no such thing; it has ended already.
    /// </summary>
    /// <exception cref="PipelineException">The run was not interrupted.</exception>
    public static void Abandon(RunStore store, RunState state)
    {
        if (!state.IsInterrupted()) throw new PipelineException("Only a run that was interrupted can be ended this way.");
        var at = state.Current.Id;
        foreach (var stage in state.Stages.Where(s => s.Status is StageStatus.Running or StageStatus.Waiting))
        {
            // A clock left running by a process that died counts no work.
            stage.ActiveSince = null;
            stage.Status = StageStatus.Failed;
            stage.Detail = "aborted";
            stage.Asking = null;
        }

        state.Status = RunStatus.Aborted;
        state.Error = null;
        store.AppendChat(state.Id, new ChatEntry { Time = DateTimeOffset.Now, Stage = at, Kind = ChatKind.Decided, Text = "Abort the run." });
        store.Save(state);
    }

    /// <summary>Where <see cref="FinishAsync"/> begins: a run taken up again goes on where it stopped.</summary>
    private enum FinishFrom { CatchingUp, Review, Report, Publish }

    /// <summary>
    /// Review, report and publish, and back to the implementer whenever the user writes meanwhile:
    /// what they ask for is done and reviewed before anything is published.
    /// </summary>
    /// <param name="escalated">With <see cref="FinishFrom.Review"/>: the last review, whose findings that stay wait for the user.</param>
    /// <param name="drafted">With <see cref="FinishFrom.Publish"/>: the pull request as it was written.</param>
    private async Task FinishAsync(
        string requirements, List<Finding> unnoticed, CancellationToken ct,
        FinishFrom from = FinishFrom.CatchingUp, ReviewResult? escalated = null, PrDraft? drafted = null)
    {
        while (true)
        {
            // Other runs and other people push while this one works: the review sees the change as
            // it would be merged now.
            // What the user wrote once the review had ended is done first. Where the implementer changed
            // nothing for it, such as for a question or for a change to the text of the pull request,
            // the change is still the one that was reviewed: it is not reviewed again.
            var asIs = false;
            if (from == FinishFrom.CatchingUp && Inbox.HasMail && _state.Stage(StageId.Review).Status == StageStatus.Done)
            {
                if (await RequestsAsync(ct)) ReopenTheEnd();
                else asIs = true;
            }

            if (from == FinishFrom.CatchingUp) await CatchUpAsync(ct);
            if (from <= FinishFrom.Review && !(asIs && _resolved is null && !Inbox.HasMail))
            {
                await ReviewAsync(requirements, unnoticed, ct, escalated);
                unnoticed = [];
                escalated = null;
                if (Inbox.HasMail)
                {
                    from = FinishFrom.CatchingUp;
                    continue;
                }
            }

            // The whole suite, once, run by the pipeline itself: what fails goes back as a round of its own.
            if (from <= FinishFrom.Report && _config.TestCommand.Trim().Length > 0)
            {
                for (var failed = 0; !Inbox.HasMail && await SuiteAsync(ct) is { } failing; failed++)
                {
                    var head = await _git.LineAsync(ct, "rev-parse", "HEAD");
                    await ReviewAsync(requirements, [], ct, broken: failing, first: 1 + 2 * failed);

                    // Accepted as it is by the user, or nothing was changed for it: it is not run again.
                    if (await _git.LineAsync(ct, "rev-parse", "HEAD") == head) break;
                }

                if (Inbox.HasMail)
                {
                    from = FinishFrom.CatchingUp;
                    continue;
                }
            }

            var draft = from == FinishFrom.Publish && drafted is not null ? drafted : await ReportAsync(requirements, ct);
            from = FinishFrom.CatchingUp;
            if (Inbox.HasMail) continue;
            if (await PublishAsync(draft, ct)) return;
        }
    }

    // ---- Analysis ---------------------------------------------------------------------------

    /// <param name="stopped">
    /// Where a run taken up again stopped in its analysis. Questions or a plan that waited for the
    /// user are put to the user again as the analyst left them; an analyst that was at work goes on
    /// in its session. Without its session or its last analysis, the analysis begins again.
    /// </param>
    private async Task<string> AnalyseAsync(CancellationToken ct, Stopped? stopped = null)
    {
        Begin(StageId.Analysis, resumed: stopped is not null);
        var clarifications = new List<(string Question, string Answer)>();
        var questionRounds = 0;
        string session;
        AnalysisResult analysis;
        if (stopped is not null
            && _state.AnalystSession is { Length: > 0 } known
            && ReadJson<AnalysisResult>("analysis.json") is { } left)
        {
            // What the user answered before stays agreed; the limit of question rounds counts anew.
            session = known;
            clarifications.AddRange(Clarifications());
            analysis = left;
            if (stopped.Waits(AskKind.Plan))
            {
                // The plan was shown with questions left only once the rounds for them were used up.
                if (analysis.Questions.Count > 0) questionRounds = MaxQuestionRounds;
            }
            else if (!stopped.Waits(AskKind.Questions))
            {
                analysis = await CallAsync<AnalysisResult>(
                    StageId.Analysis,
                    ReadOnly("analysis", "analysis", Texts.Interrupted(stopped.Reason), Schemas.Analysis, session, resume: true),
                    ct);
            }
        }
        else
        {
            session = _state.AnalystSession = Guid.NewGuid().ToString();
            Publish();
            analysis = await CallAsync<AnalysisResult>(
                StageId.Analysis,
                ReadOnly(
                    "analysis",
                    "analysis",
                    _prompts.Fill(
                        "analysis",
                        ("task", _state.Task + Texts.Images(Images())),
                        ("others", await OthersAsync(ct)),
                        ("growth", Texts.Grown(await Growth.MostAsync(_git, _state.BaseCommit, 10, ct)))),
                    Schemas.Analysis,
                    session),
                ct);
        }

        string requirements;
        while (true)
        {
            // Kept for the analysts of runs that start beside this one.
            _store.Write(_state.Id, "analysis.json", JsonSerializer.Serialize(analysis, Json.Indented));
            if (analysis.Questions.Count > 0 && questionRounds < MaxQuestionRounds)
            {
                questionRounds++;
                var questions = analysis.Questions;
                var asked = DateTimeOffset.Now;
                var answers = await AskAsync(
                    StageId.Analysis,
                    AskKind.Questions,
                    questions.Count == 1 ? "1 question for you" : $"{questions.Count} questions for you",
                    () => _ui.AnswerQuestionsAsync(questions, ct));
                if (answers.Count != questions.Count)
                    throw new PipelineException("The number of answers does not match the number of questions.");

                for (var i = 0; i < questions.Count; i++)
                {
                    Journal(StageId.Analysis, JournalKind.Question, questions[i].Question);
                    Journal(StageId.Analysis, JournalKind.Answer, answers[i]);
                    Asked(StageId.Analysis, "analysis", questions[i], answers[i], asked);
                    clarifications.Add((questions[i].Question, answers[i]));
                }

                analysis = await CallAsync<AnalysisResult>(
                    StageId.Analysis,
                    ReadOnly("analysis", "analysis", Texts.Answers(questions, answers), Schemas.Analysis, session, resume: true),
                    ct);
                continue;
            }

            // Questions left after the last round are not asked again; the implementer decides them.
            requirements = Texts.Requirements(_state.Task, analysis, clarifications, analysis.Questions, Images());
            _store.Write(_state.Id, "requirements.md", requirements);

            // An answer is no plan to approve: it is what the user asked for. What they want done
            // with it, they write below it, and the implementer does that.
            if (analysis.Answer.Trim().Length > 0)
            {
                _state.Answer = analysis.Answer.Trim();
                Chat(StageId.Analysis, ChatKind.Result, _state.Answer, "analysis");
                Journal(StageId.Analysis, JournalKind.Note, Texts.Answered);
                End(StageId.Analysis, StageStatus.Done, "answered");
                return requirements;
            }

            var shown = analysis;
            var decision = await AskAsync(
                StageId.Analysis, AskKind.Plan, "the plan is ready for you", () => _ui.ReviewPlanAsync(shown, ct));
            Chat(StageId.Analysis, ChatKind.Result, Texts.Plan(shown), "analysis");
            if (decision.Choice == PlanChoice.Abort)
            {
                Chat(StageId.Analysis, ChatKind.Decided, "Abort the run.");
                throw new RunAbortedException();
            }

            if (decision.Choice == PlanChoice.Approve)
            {
                Chat(StageId.Analysis, ChatKind.Decided, "Approved the plan.");
                break;
            }

            var feedback = decision.Feedback?.Trim() ?? "";
            Chat(StageId.Analysis, ChatKind.You, feedback);
            Journal(StageId.Analysis, JournalKind.Human, Texts.PlanChange + feedback);
            analysis = await CallAsync<AnalysisResult>(
                StageId.Analysis,
                ReadOnly("analysis", "analysis", Texts.PlanFeedback(feedback), Schemas.Analysis, session, resume: true),
                ct);
        }

        if (analysis.Blocker.Trim().Length > 0)
            Journal(StageId.Analysis, JournalKind.Open, $"The analyst saw a reason not to go on: {analysis.Blocker.Trim()}");
        JournalAll(StageId.Analysis, JournalKind.Decision, analysis.Decisions);
        JournalAll(StageId.Analysis, JournalKind.Assumption, analysis.Assumptions);
        JournalAll(StageId.Analysis, JournalKind.Note, analysis.Patterns.Select(pattern => $"Follows a pattern: {pattern.Trim()}"));
        JournalAll(StageId.Analysis, JournalKind.Note, analysis.Structure.Select(place => $"Code that has outgrown its place: {place.Trim()}"));
        JournalAll(StageId.Analysis, JournalKind.Note, analysis.Overlaps.Select(overlap => $"Meets another run at work: {overlap.Trim()}"));
        foreach (var question in analysis.Questions)
            Journal(StageId.Analysis, JournalKind.Open, $"Not clarified, left to the implementer: {question.Question}");
        Journal(StageId.Analysis, JournalKind.Human, "Approved the plan.");
        End(StageId.Analysis, StageStatus.Done, Count(analysis.Plan.Count, "step"));
        return requirements;
    }

    /// <summary>
    /// The other runs at work in this repository, for the analyst to compare with: what each plans,
    /// as far as its analyst got, and what it changed so far.
    /// </summary>
    private async Task<string> OthersAsync(CancellationToken ct)
    {
        var others = new List<(RunState, AnalysisResult?, IReadOnlyList<string>)>();
        var repository = new Git(_state.RepoPath);
        foreach (var run in _store.List())
        {
            if (run.Id == _state.Id || !run.IsActive || run.IsInterrupted()
                || !string.Equals(Path.GetFullPath(run.RepoPath), Path.GetFullPath(_state.RepoPath), StringComparison.OrdinalIgnoreCase))
                continue;

            AnalysisResult? analysis = null;
            var path = _store.FilePath(run.Id, "analysis.json");
            try
            {
                if (File.Exists(path)) analysis = JsonSerializer.Deserialize<AnalysisResult>(RunStore.ReadShared(path), Json.Indented);
            }
            catch (Exception e) when (e is JsonException or IOException)
            {
            }

            var changed = run.BaseCommit.Length > 0
                ? Lines(await repository.TryLineAsync(ct, "diff", "--name-only", run.BaseCommit, run.Branch) ?? "")
                : [];
            others.Add((run, analysis, changed));
            if (others.Count == 8) break;
        }

        return Texts.Others(others);
    }

    // ---- Implementation ---------------------------------------------------------------------

    /// <summary>Has the implementer build the task, in a session that every later round of it continues.</summary>
    /// <param name="stopped">
    /// Where a run taken up again stopped in its first implementation. A question that waited for
    /// the user is asked again; otherwise the implementer goes on in its session.
    /// </param>
    private async Task ImplementAsync(string requirements, CancellationToken ct, Stopped? stopped = null)
    {
        Begin(StageId.Implementation, resumed: stopped is not null);
        ImplementationResult result;
        if (stopped is not null
            && stopped.Waits(AskKind.Questions)
            && _state.ImplementerSession is { Length: > 0 }
            && ReadJson<ImplementationResult>("implementation.json") is { Question.Question.Length: > 0 } asking)
        {
            result = asking;
        }
        else if (stopped is not null)
        {
            result = await GoOnImplementingAsync(requirements, stopped.Reason, ct);
        }
        else
        {
            var prompt = NewImplementerSession(requirements);
            result = await CallAsync<ImplementationResult>(
                StageId.Implementation,
                Writing("implementation", prompt, "implementation", _state.ImplementerSession),
                ct);
        }

        // It stops where the code contradicts the requirements and nothing settles it; the user does.
        var session = _state.ImplementerSession!;
        for (var asked = 0; result.Question is { } question && question.Question.Trim().Length > 0 && asked < MaxQuestionRounds; asked++)
        {
            // Kept so that the question is asked again where the run is taken up while it waits.
            _store.Write(_state.Id, "implementation.json", JsonSerializer.Serialize(result, Json.Indented));
            var when = DateTimeOffset.Now;
            var answers = await AskAsync(StageId.Implementation, AskKind.Questions, "a question for you", () => _ui.AnswerQuestionsAsync([question], ct));
            var answer = answers.Count > 0 ? answers[0] : "";
            Journal(StageId.Implementation, JournalKind.Question, question.Question);
            Journal(StageId.Implementation, JournalKind.Answer, answer);
            Asked(StageId.Implementation, "implementation", question, answer, when);
            result = await CallAsync<ImplementationResult>(
                StageId.Implementation,
                Writing("implementation", Texts.Answer(question, answer), "implementation", session, resume: true),
                ct);
        }

        // What it leaves open without saying why it could not settle it, it is asked once to settle:
        // a known issue should be what the run could not do, not what it chose not to.
        // One that changed nothing has said why in its summary; there is nothing to settle.
        if (result.Question is not { Question.Length: > 0 }
            && Texts.WithoutReason(result.OpenIssues) is { Count: > 0 } unsettled
            && (await _git.LineAsync(ct, "status", "--porcelain")).Length > 0)
        {
            var again = await CallAsync<ImplementationResult>(
                StageId.Implementation,
                Writing("implementation", Texts.LeftOpenWithoutReason(unsettled), "implementation", session, resume: true),
                ct);
            result = Settled(result, again);
        }

        _implementationSummary = result.Summary.Trim();
        _howToTest = result.HowToTest;
        _store.Write(_state.Id, "implementation.json", JsonSerializer.Serialize(result, Json.Indented));
        Chat(StageId.Implementation, ChatKind.Result, _implementationSummary, "implementation");
        JournalAll(StageId.Implementation, JournalKind.Assumption, result.Assumptions);
        JournalAll(StageId.Implementation, JournalKind.Decision, result.Decisions);
        JournalAll(StageId.Implementation, JournalKind.Deviation, result.Deviations);
        JournalAll(StageId.Implementation, JournalKind.Open, result.OpenIssues);
        if (result.Verification.Trim().Length > 0)
            Journal(StageId.Implementation, JournalKind.Note, $"Verification: {result.Verification.Trim()}");

        JournalAll(StageId.Implementation, JournalKind.Note, result.AcceptanceTests.Where(test => test.Criterion.Trim().Length > 0).Select(Texts.AcceptanceNote));
        JournalAll(StageId.Implementation, JournalKind.Note, result.Measurements.Where(measurement => measurement.What.Trim().Length > 0).Select(Texts.Measured));

        // What it tried as a user would is what the reporter leaves out of the steps for a person.
        JournalAll(
            StageId.Implementation,
            JournalKind.Note,
            result.Tried.Where(tried => tried.Trim().Length > 0).Select(tried => $"Tried in the worktree: {tried.Trim()}"));

        // The lines of a user interface it broke by hand reach the folded details of the pull request, each
        // once: a run taken up again after a failure below passes here again.
        var journaled = _store.ReadJournal(_state.Id).Select(entry => entry.Text).ToHashSet(StringComparer.Ordinal);
        JournalAll(
            StageId.Implementation,
            JournalKind.Note,
            result.BrokenByHand.Where(line => line is not null && line.Trim().Length > 0).Select(line => BrokenByHandPrefix + line.Trim()).Distinct().Where(note => !journaled.Contains(note)));

        await _git.CommitAllAsync(Message(result.CommitMessage, "Implement the task"), ct);
        await MeasureAsync(ct);
        if (await _git.LineAsync(ct, "rev-parse", "HEAD") == _state.BaseCommit)
        {
            // Its reason is worth more than the fact: it usually found that the task cannot be done
            // here. Its summary says why it stopped; what it left open is about something else.
            var reason = Opening(result.Summary) is { Length: > 0 } said ? said : Opening(result.OpenIssues.FirstOrDefault() ?? "");
            throw new PipelineException(
                reason.Length == 0 ? "The implementer changed nothing." : $"The implementer changed nothing. It says: {reason}");
        }

        End(StageId.Implementation, StageStatus.Done);
    }

    /// <summary>
    /// The result of the implementer after it was asked to settle what it left open: what it says now,
    /// on top of what it said before, which it may leave out of its second answer.
    /// </summary>
    private static ImplementationResult Settled(ImplementationResult before, ImplementationResult now)
    {
        static List<string> Both(List<string> first, List<string> then) => [.. first.Concat(then).Where(line => line.Trim().Length > 0).Distinct()];
        static string Newer(string first, string then) => then.Trim().Length > 0 ? then : first;
        return new ImplementationResult
        {
            Summary = Newer(before.Summary, now.Summary),
            CommitMessage = Newer(before.CommitMessage, now.CommitMessage),
            Assumptions = Both(before.Assumptions, now.Assumptions),
            Decisions = Both(before.Decisions, now.Decisions),
            Deviations = Both(before.Deviations, now.Deviations),
            Verification = Newer(before.Verification, now.Verification),
            AcceptanceTests = [.. before.AcceptanceTests.Where(test => now.AcceptanceTests.All(other => other.Criterion != test.Criterion)), .. now.AcceptanceTests],
            Measurements = now.Measurements.Count > 0 ? now.Measurements : before.Measurements,
            Tried = Both(before.Tried, now.Tried),
            BrokenByHand = Both(before.BrokenByHand, now.BrokenByHand),
            HowToTest = now.HowToTest.Count > 0 ? now.HowToTest : before.HowToTest,
            OpenIssues = now.OpenIssues,
        };
    }

    /// <summary>
    /// The first implementation, taken up again: in the implementer's session where that is still
    /// there, and otherwise in a new one, which is told that an earlier attempt may have left work.
    /// </summary>
    private async Task<ImplementationResult> GoOnImplementingAsync(string requirements, string? reason, CancellationToken ct)
    {
        if (_state.ImplementerSession is { Length: > 0 } session)
        {
            try
            {
                return await CallAsync<ImplementationResult>(
                    StageId.Implementation,
                    Writing("implementation", Texts.Interrupted(reason), "implementation", session, resume: true),
                    ct);
            }
            catch (PipelineException e) when (e.Message.Contains("No conversation found", StringComparison.OrdinalIgnoreCase))
            {
            }
        }

        var prompt = NewImplementerSession(requirements)
                     + "\n\n## An earlier attempt\n\nAn earlier session worked on this task and stopped before it was done. "
                     + "The worktree may hold what it changed, uncommitted: `git status` and `git diff` show it. "
                     + "Build on what is sound in it.";
        return await CallAsync<ImplementationResult>(
            StageId.Implementation,
            Writing("implementation", prompt, "implementation", _state.ImplementerSession),
            ct);
    }

    // ---- Mutation ---------------------------------------------------------------------------

    private static readonly HashSet<string> NotCode = new(StringComparer.OrdinalIgnoreCase)
    {
        "", ".md", ".txt", ".rst", ".adoc", ".png", ".jpg", ".jpeg", ".gif", ".svg", ".ico", ".pdf", ".lock",
        ".json", ".yml", ".yaml", ".toml", ".xml", ".csv", ".gitignore", ".editorconfig",
    };

    /// <summary>
    /// Looks for faults in the changed code that the tests would not notice. An agent proposes them;
    /// whether the tests notice is its estimate or, where the configuration says how to run a test,
    /// measured: the pipeline puts each fault in place and runs the tests named for it.
    /// </summary>
    /// <param name="resumed">Done again in a run taken up where it stopped in it: the round stays.</param>
    /// <returns>What the tests did not notice, as findings for the implementer.</returns>
    /// <param name="beside">The review reads the worktree of the run meanwhile: faults are tried in a second one.</param>
    private async Task<List<Finding>> MutateAsync(string requirements, CancellationToken ct, bool resumed = false, bool beside = false)
    {
        var mode = _config.Mutation.Trim().ToLowerInvariant();
        if (mode == MutationMode.Off || _state.Stages.All(stage => stage.Id != StageId.Mutation)) return [];

        Begin(StageId.Mutation, resumed: resumed);
        var changed = (await _git.RunAsync(ct, "diff", "--name-only", _state.BaseCommit, "HEAD"))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (!changed.Any(file => !NotCode.Contains(Path.GetExtension(file))))
        {
            Journal(StageId.Mutation, JournalKind.Note, "No mutation testing: the run changed no code.");
            End(StageId.Mutation, StageStatus.Skipped, "no code changed");
            return [];
        }

        var measured = _measured = mode == MutationMode.Measured;
        var limit = Math.Max(1, _config.MutationLimit);
        _store.Write(_state.Id, "mutation.diff", await _git.RunAsync(ct, "diff", _state.BaseCommit, "HEAD"));
        _mutatedAt = await _git.LineAsync(ct, "rev-parse", "HEAD");
        _store.Write(_state.Id, "mutation.head", _mutatedAt + "\n");
        var prompt = _prompts.Fill(
            "mutation",
            ("requirements", requirements),
            ("diff_path", _store.FilePath(_state.Id, "mutation.diff")),
            ("limit", limit),
            ("selector", measured
                ? $"The tests are run with this command, in which {{test}} is replaced by the selector, {{file}} by the file and {{module}} by the folder of its module: `{_config.MutationTest.Trim()}`. Give the selector so that the command runs the tests of that class or file and no others."
                : "The selector is the name by which the test runner of this repository runs that test alone, such as the full name of its class."),
            ("judgement", measured
                ? "your estimate of whether one of these tests fails with the fault in place, and in `reason` the test that would, or what no test looks at. The pipeline runs the tests after you and goes by what they say."
                : "whether one of these tests fails with the fault in place. Nothing is run after you, so your word is the result: read each test you name down to what it asserts before you say `caught`. In `reason` name the test and what in it fails, or say what no test looks at. Where you are not sure, it is not caught."));

        var request = ReadOnly("mutation", "mutation", prompt, MutationSchema.Proposal, Guid.NewGuid().ToString()) with
        {
            ExtraDirectories = [_store.RunDir(_state.Id)],
        };
        var mutants = (await CallAsync<MutationProposal>(StageId.Mutation, request, ct)).Mutants.Take(limit).ToList();
        for (var i = 0; i < mutants.Count; i++) mutants[i].Id = $"M{i + 1}";
        if (mutants.Count == 0)
        {
            Journal(StageId.Mutation, JournalKind.Note, "Mutation testing: the agent proposed no fault worth trying.");
            End(StageId.Mutation, StageStatus.Done, "nothing to try");
            return [];
        }

        if (measured)
        {
            var logs = Path.GetDirectoryName(_store.FilePath(_state.Id, Path.Combine("logs", "mutation.jsonl")))!;
            Directory.CreateDirectory(logs);
            var root = _state.WorktreePath;
            if (beside)
            {
                // The review must never read a file with a fault in it.
                await RemoveMutationWorktreeAsync();
                root = MutationWorktree;
                await _git.RunAsync(ct, "worktree", "add", "--quiet", "--detach", root, "HEAD");
            }

            try
            {
                var runner = new MutationRunner(
                    root,
                    _config,
                    _shell,
                    line => Activity(StageId.Mutation, line),
                    (id, text) => File.AppendAllText(Path.Combine(logs, $"mutation-{id}.log"), text));
                await runner.RunAsync(mutants, ct);
            }
            finally
            {
                if (beside) await RemoveMutationWorktreeAsync();
            }
        }
        else
        {
            foreach (var mutant in mutants)
            {
                mutant.Outcome = mutant.Caught ? MutantOutcome.Killed : MutantOutcome.Survived;
                mutant.OutcomeNote = mutant.Reason.Trim();
            }
        }

        _store.Write(_state.Id, "mutation.json", JsonSerializer.Serialize(mutants, Json.Indented));
        _mutants = mutants;
        var survived = mutants.Where(mutant => mutant.Survived).ToList();
        var invalid = mutants.Count(mutant => mutant.Outcome == MutantOutcome.Invalid);
        var killed = mutants.Count - survived.Count - invalid;
        var basis = measured ? Texts.MutationMeasured : Texts.MutationEstimated;
        Journal(
            StageId.Mutation,
            JournalKind.Note,
            $"{Texts.MutationTesting}{basis}): {Count(mutants.Count, "fault")} tried, {killed} noticed by the tests, {survived.Count} not noticed"
            + (invalid > 0 ? $", {invalid} told nothing" : "") + ".");
        foreach (var mutant in mutants.Where(mutant => mutant.Outcome == MutantOutcome.Invalid))
            Journal(StageId.Mutation, JournalKind.Note, $"Told nothing: {Texts.Mutant(mutant)} {mutant.OutcomeNote}", mutant.Id);

        var findings = survived.Select(mutant => Texts.Unnoticed(mutant, measured)).ToList();
        foreach (var finding in findings)
            Journal(StageId.Mutation, JournalKind.Finding, Texts.Finding(finding), finding.Id);

        var tried = mutants.Count - invalid;
        Chat(
            StageId.Mutation,
            ChatKind.Result,
            survived.Count == 0
                ? $"I tried {Count(tried, "fault")} in the changed code; the tests noticed every one" + (measured ? "." : ", as far as I can tell from reading them.")
                : $"I tried {Count(tried, "fault")} in the changed code; the tests did not notice {survived.Count}" + (measured ? "" : ", as far as I can tell from reading them") + ". They go to the implementer.",
            "mutation");
        End(StageId.Mutation, StageStatus.Done, MutationDetail(mutants, measured));
        return findings;
    }

    /// <summary>What mutation testing came to, in a line for its stage: "1 of 2 not noticed", "2 of 2 noticed, estimated".</summary>
    private static string MutationDetail(IReadOnlyList<Mutant> mutants, bool measured)
    {
        var survived = mutants.Count(mutant => mutant.Survived);
        var tried = mutants.Count - mutants.Count(mutant => mutant.Outcome == MutantOutcome.Invalid);
        return (survived == 0 ? $"{tried - survived} of {tried} noticed" : $"{survived} of {tried} not noticed") + (measured ? "" : ", estimated");
    }

    /// <summary>Whether the implementer refused a finding. Every other answer counts as fixed, in the journal and for trying a fault again.</summary>
    private static bool Rejected(FindingResponse response) => response.Action.Trim().Equals("rejected", StringComparison.OrdinalIgnoreCase);

    /// <summary>The faults of this run as they were first judged, and whether the tests were run for that.</summary>
    private List<Mutant> _mutants = [];
    private bool _measured;

    /// <summary>The commit the faults were first tried on; empty for a run that began before it was kept.</summary>
    private string _mutatedAt = "";

    /// <summary>
    /// Checks what the implementer answered to the faults the tests did not notice. Where the tests are
    /// run, every fault it says it fixed is put in place again, on the code as it stands now, and run
    /// against the tests named for it before and those the implementer names. A fault it rejected or
    /// did not answer is not tried again. Whatever comes out, nothing goes to the implementer again.
    /// </summary>
    /// <param name="faults">The findings of mutation testing that were handed to the implementer in this round.</param>
    private async Task CheckAnswersAsync(FixResult fix, IReadOnlyList<Finding> faults, CancellationToken ct)
    {
        var again = new List<Mutant>();
        var named = new Dictionary<string, List<string>>();
        foreach (var fault in faults)
        {
            var response = fix.Responses.FirstOrDefault(r => r.FindingId == fault.Id);
            var mutant = _mutants.FirstOrDefault(m => m.Id == fault.Id);
            if (response is null || mutant is null || Rejected(response)) continue;

            // A copy: what the first measurement said stays as it was.
            var added = (response.Tests ?? []).Where(test => test.File.Trim().Length > 0 && test.Selector.Trim().Length > 0).ToList();
            named[mutant.Id] = added.Select(test => test.Selector.Trim()).Distinct().ToList();
            again.Add(new Mutant
            {
                Id = mutant.Id,
                File = mutant.File,
                Line = mutant.Line,
                Original = mutant.Original,
                Replacement = mutant.Replacement,
                Breaks = mutant.Breaks,
                Caught = mutant.Caught,
                Reason = mutant.Reason,
                Tests = mutant.Tests.Concat(added)
                    .Select(test => new MutantTest { File = test.File.Trim(), Selector = test.Selector.Trim() })
                    .DistinctBy(test => (test.File.Replace('\\', '/'), test.Selector))
                    .ToList(),
            });
        }

        if (again.Count == 0) return;
        if (!_measured)
        {
            foreach (var mutant in again)
            {
                Journal(
                    StageId.Mutation,
                    JournalKind.Note,
                    "Mutation testing: the implementer's answer to this fault was not checked; with \"estimated\" nothing is run, "
                    + "so whether a test notices it now is not known.",
                    mutant.Id);
            }

            return;
        }

        var stage = _state.Stage(StageId.Mutation);
        var (status, detail) = (stage.Status, stage.Detail);
        Begin(StageId.Mutation, "trying the answers again");
        var logs = Path.GetDirectoryName(_store.FilePath(_state.Id, Path.Combine("logs", "mutation.jsonl")))!;
        Directory.CreateDirectory(logs);

        // Where the fix moved or reworded the code of a fault, the mutation tester is asked once to place
        // the same fault where that code is now. The copy takes the place of the fault under its id.
        var root = _state.WorktreePath;
        var moved = new Dictionary<string, MutantMove>();
        foreach (var first in again.Where(mutant => !MutationRunner.Places(root, mutant)).ToList())
        {
            if (moved.Count == 0)
                _store.Write(_state.Id, "mutation-anew.diff", await _git.RunAsync(ct, "diff", _mutatedAt.Length > 0 ? _mutatedAt : _state.BaseCommit, "HEAD"));
            MutantMove move;
            try
            {
                move = new MutantMove(first, await PlaceAnewAsync(first, ct));
            }
            catch (PipelineException e)
            {
                move = new MutantMove(first, null, e.Message);
            }

            moved[first.Id] = move;
            again[again.IndexOf(first)] = move.Fault;
        }

        // A runner of its own: the tests are run with nothing changed once more, on the code as it is now.
        // A fault that cannot be put in place is not handed to it, and tells nothing.
        var runner = new MutationRunner(
            root,
            _config,
            _shell,
            line => Activity(StageId.Mutation, line),
            (id, text) => File.AppendAllText(Path.Combine(logs, $"mutation-retry-{id}.log"), text));
        var tried = again.Where(mutant => !moved.TryGetValue(mutant.Id, out var move) || move.Tried(root)).ToList();
        await runner.RunAsync(tried, ct);
        foreach (var mutant in again.Except(tried))
        {
            mutant.Outcome = MutantOutcome.Invalid;
            mutant.OutcomeNote = moved[mutant.Id].Note(root);
        }

        _store.Write(_state.Id, "mutation-retry.json", JsonSerializer.Serialize(again, Json.Indented));

        foreach (var mutant in again)
        {
            // A fault placed anew is said with both places: where it was first, and where it was placed now.
            var move = moved.GetValueOrDefault(mutant.Id);
            var first = move?.First ?? mutant;
            var anew = first == mutant ? ""
                : tried.Contains(mutant) ? $" Placed anew where the fix moved its code: {Texts.Mutant(mutant)}"
                : $" Placed anew: {Texts.Mutant(mutant)}";
            if (move is { Gone: true })
            {
                Journal(StageId.Mutation, JournalKind.Open, mutant.OutcomeNote, mutant.Id);
                continue;
            }

            switch (mutant.Outcome)
            {
                case MutantOutcome.Killed:
                    Journal(
                        StageId.Mutation,
                        JournalKind.Note,
                        $"{Texts.NoticedNow} {mutant.OutcomeNote}{anew}",
                        mutant.Id);
                    break;
                case MutantOutcome.Survived:
                    // One the implementer named and that did not run says nothing about its fix.
                    var notRun = mutant.NotRun.Select(test => test.Selector).Where(named[mutant.Id].Contains).Distinct().ToList();
                    Journal(
                        StageId.Mutation,
                        JournalKind.Open,
                        $"Tried again after the implementer's fix: the tests still do not notice it. {Texts.Mutant(first)} {mutant.OutcomeNote}"
                        + (notRun.Count > 0
                            ? $" Named by the implementer and not run: {string.Join(", ", notRun)} (does not pass with nothing changed, or is not there)."
                            : "")
                        + anew,
                        mutant.Id);
                    break;
                default:
                    Journal(
                        StageId.Mutation,
                        JournalKind.Open,
                        $"Could not be tried again after the implementer's fix: {mutant.OutcomeNote} {Texts.Mutant(first)}{anew}",
                        mutant.Id);
                    break;
            }
        }

        var noticed = again.Count(mutant => mutant.Outcome == MutantOutcome.Killed);
        var said = $"tried again: {noticed} of {again.Count} noticed now";
        End(StageId.Mutation, status, string.IsNullOrEmpty(detail) ? said : $"{detail}; {said}");
    }

    /// <summary>
    /// Asks the mutation tester, in a session of its own, where the same fault goes in the code as the
    /// implementer's fix left it, or whether that code is gone. What changed since the faults were
    /// first tried is in <c>mutation-anew.diff</c> of the run. Where the limit of the plan refuses the
    /// call, it waits here for the plan to start anew and asks again.
    /// </summary>
    private async Task<MutantPlacement> PlaceAnewAsync(Mutant mutant, CancellationToken ct)
    {
        Activity(StageId.Mutation, $"{mutant.Id}: placing it anew");
        var path = Path.GetFullPath(Path.Combine(_state.WorktreePath, mutant.File));
        var prompt = _prompts.Fill(
            "mutation-anew",
            ("breaks", Texts.OneLine(mutant.Breaks)),
            ("file", mutant.File),
            ("line", mutant.Line),
            ("original", mutant.Original),
            ("replacement", mutant.Replacement),
            ("now", MutationRunner.Inside(_state.WorktreePath, mutant.File) && File.Exists(path)
                ? $"The file as it is now: `{path}`"
                : $"The file `{mutant.File}` is not there any more; the diff shows where its code went."),
            ("diff_path", _store.FilePath(_state.Id, "mutation-anew.diff")));
        while (true)
        {
            var request = ReadOnly("mutation", "mutation", prompt, MutationSchema.Placement, Guid.NewGuid().ToString()) with
            {
                ExtraDirectories = [_store.RunDir(_state.Id)],
            };
            try
            {
                return await CallAsync<MutantPlacement>(StageId.Mutation, request, ct);
            }
            catch (LimitReachedException hit) when (!ct.IsCancellationRequested)
            {
                // The call gave no answer, so it is still the one attempt. Left to the run, the limit would
                // cost the retry of every fault handed back, those still in place too: a run taken up in
                // this stage does not try them again.
                _pastKnownLimit = false;
                _continueAsked = false;
                var pause = Pause(hit.Limit);
                await WaitForLimitAsync(pause, ct);
                WentOn(pause);
            }
        }
    }

    // ---- Review -----------------------------------------------------------------------------

    /// <summary>
    /// What the reviewer of a later round is told of the earlier ones, and of what the user asked for:
    /// one history for the run. Kept in <c>history.md</c> as it grows, for a run taken up again.
    /// </summary>
    private readonly StringBuilder _history = new();

    private void KeepHistory() => _store.Write(_state.Id, "history.md", _history.ToString());

    private void LoadHistory()
    {
        var path = _store.FilePath(_state.Id, "history.md");
        if (File.Exists(path)) _history.Clear().Append(RunStore.ReadShared(path));
    }

    /// <param name="unnoticed">What mutation testing found the tests to miss. It goes to the implementer with the first findings that do.</param>
    /// <param name="escalated">
    /// In a run taken up again where the findings that stay after the last round waited for the
    /// user: that review, whose findings are put to the user again without another review.
    /// </param>
    /// <param name="broken">The whole test suite failed once the review had ended: that goes to the implementer as a round of its own, and its fix is reviewed.</param>
    /// <param name="first">The number this call begins to count its rounds at: the rounds a failing suite took before count on.</param>
    private async Task ReviewAsync(
        string requirements, List<Finding> unnoticed, CancellationToken ct, ReviewResult? escalated = null, Finding? broken = null, int first = 1)
    {
        var maxRounds = Math.Max(1, _config.MaxReviewRounds);

        // Once the review has passed and what it left went to the implementer: the commit it passed
        // at, and where the history of what went after it begins. While it is set, a round reviews
        // only what changed since, against what was handed on.
        string? passedAt = null;
        var handedFrom = 0;

        // Where bringing the branch up to date changed a change that was reviewed already, only what
        // that changed is reviewed: first against the merge, and what the implementer fixes for it as
        // the fixes after a review are. A fresh review of the whole would find new things each time.
        var resolution = escalated is null ? _resolved : null;
        _resolved = null;
        var merged = resolution?.Target;
        if (resolution is not null)
        {
            passedAt = await _git.LineAsync(ct, "rev-parse", "HEAD");
            handedFrom = _history.Length;
        }

        if (broken is not null)
        {
            passedAt = await _git.LineAsync(ct, "rev-parse", "HEAD");
            handedFrom = _history.Length;
            resolution = null;
            merged = null;
        }

        for (var rounds = first; ; rounds++)
        {
            int round;
            ReviewResult review;
            var again = escalated is not null;
            if (escalated is not null)
            {
                round = _state.Stage(StageId.Review).Round;
                review = escalated;
                escalated = null;
                maxRounds = rounds;
            }
            else
            {
                // What the user asked for meanwhile is done before the review, so that the review sees it.
                // A round the user asked for does not count against the rounds the findings get, and
                // is a whole one: it covers the fixes after the review as well.
                if (Inbox.HasMail && await RequestsAsync(ct))
                {
                    maxRounds = Math.Max(maxRounds, rounds + 1);
                    passedAt = null;
                    resolution = null;
                    merged = null;
                }

                round = _state.Stage(StageId.Review).Round + 1;
                if (broken is not null && passedAt is not null)
                {
                    // No reviewer found this: the suite did. It is a round like any other, with one finding.
                    Begin(StageId.Review, "the whole test suite fails");
                    review = new ReviewResult { Summary = "The whole test suite fails.", Findings = [broken] };
                    Keep(round, review);
                }
                else if (passedAt is null && _mutateBeside)
                {
                    (review, unnoticed) = await ReviewBesideMutationAsync(requirements, round, ct);
                }
                else review = passedAt is null
                    ? await ReviewRoundAsync(requirements, round, unnoticed, ct)
                    : resolution is not null
                        ? await ReviewMergeAsync(requirements, round, resolution, ct)
                        : await ReviewFixesAsync(requirements, round, passedAt, _history.ToString()[Math.Min(handedFrom, _history.Length)..], ct);
                resolution = null;
                broken = null;
            }

            var blocking = review.Findings.Where(f => f.IsBlocking).ToList();
            if (blocking.Count == 0 && passedAt is not null)
            {
                // The fixes after the review hold. What this review leaves is not handed on again,
                // so that it ends: it goes to the pull request.
                var left = review.Findings.Count;
                Journal(
                    StageId.Review,
                    JournalKind.Note,
                    (merged is null
                        ? $"The fixes after the review were reviewed in round {round}: "
                        : $"What bringing the branch up to date with {merged} changed was reviewed in round {round}, and not the whole change again: ")
                    + (left == 0 ? "nothing found." : $"nothing blocks; {Count(left, "minor finding")} left for the pull request.")
                    + $" {review.Summary.Trim()}".TrimEnd());
                // Each says what it keeps open: it is read without the finding it refers to, as a
                // point left open that can be handed on from Meerkat.
                foreach (var finding in review.Findings)
                {
                    Journal(
                        StageId.Review,
                        JournalKind.Open,
                        (merged is null
                            ? "Left for the pull request by the review of the fixes after the review, not handed to the implementer: "
                            : "Left for the pull request by the review of what bringing the branch up to date changed, not handed to the implementer: ")
                        + Texts.Finding(finding),
                        finding.Id);
                }

                // The count comes first, where Meerkat reads how many findings the review left open.
                var found = (left == 0 ? "no findings" : Count(left, "minor finding"))
                    + (merged is null ? " in the fixes after the review" : " in what bringing the branch up to date changed");
                if (Inbox.HasMail)
                {
                    End(StageId.Review, StageStatus.Pending, $"{found}; you asked for more");
                    continue;
                }

                End(StageId.Review, StageStatus.Done, left == 0 ? found : $"{found}, for the pull request");
                return;
            }

            if (blocking.Count == 0)
            {
                Journal(
                    StageId.Review,
                    JournalKind.Note,
                    $"Review passed in round {round} with no blocking findings. {review.Summary.Trim()}".TrimEnd());
                var minor = review.Findings.Count;
                var said = minor == 0 ? "no findings" : Count(minor, "minor finding");
                if (Inbox.HasMail)
                {
                    // The user asked for more while the review ran: that comes first, and it is reviewed too.
                    End(StageId.Review, StageStatus.Pending, $"{said}; you asked for more");
                    continue;
                }

                List<Finding> handed = [.. _config.FixMinorFindings ? review.Findings : [], .. unnoticed];
                if (handed.Count == 0)
                {
                    End(StageId.Review, StageStatus.Done, said);
                    return;
                }

                // Nothing blocks, but what was found has a remedy: better fixed now than handed on.
                // What the implementer changes for it is reviewed once more, on its own: whether each
                // change does what its finding asked, and whether it breaks anything around it.
                End(StageId.Review, StageStatus.Pending, $"{said}, to the implementer");
                var faults = unnoticed;
                var withFaults = faults.Count > 0;
                var what = (handed.Count > faults.Count, withFaults) switch
                {
                    (true, true) => "The minor findings and the faults the tests did not notice",
                    (false, true) => "The faults the tests did not notice",
                    _ => "The minor findings",
                };
                unnoticed = [];
                var before = await _git.LineAsync(ct, "rev-parse", "HEAD");
                var start = _history.Length;
                var answers = await FixAsync(round, handed, Fixing.AfterPassing, ct);
                if (withFaults) await CheckAnswersAsync(answers, faults, ct);
                if (await _git.LineAsync(ct, "rev-parse", "HEAD") == before)
                {
                    Journal(
                        StageId.Review,
                        JournalKind.Note,
                        $"{what} went to the implementer after the review had passed. It changed nothing for them, so there was nothing to review again.");
                    End(StageId.Review, StageStatus.Done, $"{said}, to the implementer");
                    return;
                }

                Journal(
                    StageId.Review,
                    JournalKind.Note,
                    $"{what} went to the implementer after the review had passed. What it changed for them is reviewed once more, on its own.");
                passedAt = before;
                handedFrom = start;
                continue;
            }

            if (rounds >= maxRounds)
            {
                // Asked again, it says what it said the first time.
                var asked = again ? Math.Max(round, 1) : rounds;
                var choice = await AskOrHearAsync(
                    StageId.Review,
                    AskKind.Escalation,
                    $"{Count(blocking.Count, "blocking finding")} after {Count(asked, "round")}",
                    heard => _ui.ResolveEscalationAsync(blocking, asked, heard),
                    ct);
                if (choice == EscalationChoice.Abort)
                {
                    Chat(StageId.Review, ChatKind.Decided, "Abort the run.");
                    throw new RunAbortedException();
                }

                if (choice == EscalationChoice.Accept)
                {
                    Chat(StageId.Review, ChatKind.Decided, "Accept the change with the findings open.");
                    Journal(
                        StageId.Review,
                        JournalKind.Human,
                        $"Accepted the change with blocking findings open: {string.Join(", ", blocking.Select(f => f.Id))}.");
                    if (unnoticed.Count > 0)
                    {
                        Journal(
                            StageId.Review,
                            JournalKind.Open,
                            $"The faults the tests did not notice were not handed to the implementer: {string.Join(", ", unnoticed.Select(f => f.Id))}.");
                    }

                    End(StageId.Review, StageStatus.Done, $"{Count(blocking.Count, "finding")} left open");
                    return;
                }

                if (choice == EscalationChoice.AnotherRound)
                {
                    Chat(StageId.Review, ChatKind.Decided, "Give the implementer another round.");
                    Journal(StageId.Review, JournalKind.Human, "Allowed another review round.");
                }

                // Where the user wrote instead of choosing, the findings go to the implementer, and
                // what they wrote with them, before the next review.
                maxRounds = rounds + 1;
            }

            // A round of the review of the fixes after the review hands on what it found like any
            // round, and the next one reviews the fixes since the review passed again.
            End(StageId.Review, StageStatus.Pending, $"{Count(blocking.Count, "blocking finding")}, back to the implementer");
            List<Finding> all = [.. review.Findings, .. unnoticed];
            var handedFaults = unnoticed;
            unnoticed = [];
            var fixes = await FixAsync(round, all, passedAt is null ? Fixing.Round : merged is null ? Fixing.AfterLastReview : Fixing.AfterCatchingUp, ct);

            // Once, right after the answer and before the next review. What comes out is for the report:
            // the faults do not go to the implementer a second time.
            if (handedFaults.Count > 0) await CheckAnswersAsync(fixes, handedFaults, ct);
        }
    }

    /// <summary>One round of review of the change as a whole, against the requirements and what the earlier rounds found.</summary>
    private async Task<ReviewResult> ReviewRoundAsync(string requirements, int round, List<Finding> unnoticed, CancellationToken ct)
    {
        Begin(StageId.Review);
        _resolved = null;
        var diffName = $"review-{round}.diff";
        _store.Write(_state.Id, diffName, await _git.RunAsync(ct, "diff", _state.BaseCommit, "HEAD"));

        var previous = _history.Length == 0
            ? ""
            : _prompts.Fill("review-previous", ("round", round), ("history", _history.ToString().TrimEnd()));

        // The reviewer judges the tests too, so it reads what they were found to miss. It is not its
        // finding to make again: these go to the implementer either way.
        if (unnoticed.Count > 0)
        {
            previous = (previous + "\n\n## Faults the tests do not notice\n\n"
                + "Mutation testing came before you. These faults in the changed code would pass the tests. They go to "
                + "the implementer after your review, so do not report them again; weigh what they say about the tests.\n\n"
                + Texts.Findings(unnoticed)).Trim();
        }

        // What the scanners of the repository say goes to the reviewer, and what ran to the pull request.
        var scans = new List<(string, ProcResult)>();
        foreach (var command in _config.SecurityCommands.Select(command => command.Trim()).Where(command => command.Length > 0))
        {
            Activity(StageId.Review, $"running {command}");
            var result = await ScanAsync(command, ct);
            scans.Add((command, result));
            Journal(StageId.Review, JournalKind.Note, Texts.Scanned(command, result, round));
        }

        // The diff the reviewer reads goes up to HEAD, so the lines with the change are counted there.
        var files = (await _git.RunAsync(ct, "diff", "--name-only", "-z", "--no-renames", _state.BaseCommit, "HEAD")).Split('\0', StringSplitOptions.RemoveEmptyEntries);

        // The rules as the branch has them now: one kept after the end, or brought in by catching up, counts.
        var prompt = WithRules(
            "review",
            ("requirements", requirements),
            ("diff_path", _store.FilePath(_state.Id, diffName)),
            ("growth", Texts.Grown(await Growth.OfAsync(_git, _state.BaseCommit, files, ct), await Growth.LinesAsync(_git, "HEAD", files, ct))),
            ("previous", previous),
            ("acceptance_tests", Texts.AcceptanceTests(ReadJson<AnalysisResult>("analysis.json"), _store.ReadJournal(_state.Id))),
            ("security", Texts.Scans(scans)));
        if (!_config.FailureReview) return await ReviewerAsync(round, prompt, ct);

        // Both are asked before anything of the round is kept, so that a run taken up between the
        // two asks both again rather than keeping the findings of the first twice.
        // Side by side: both only read, neither needs what the other finds, and the round takes as long
        // as the slower of the two. Where one fails or runs into the limit, the round is asked again as a whole.
        _state.Stage(StageId.Review).Detail = "reviewing, and failure paths, races and stale state beside it";
        Publish();
        var asked = AskReviewerAsync("review", round, prompt, Schemas.Review, ct);
        var beside = AskReviewerAsync(
            "review-failures",
            round,
            _prompts.Fill("review-failures", ("requirements", requirements), ("diff_path", _store.FilePath(_state.Id, diffName)), ("previous", previous)),
            Schemas.FailureReview,
            ct);
        await Task.WhenAll(asked, beside);
        var review = await asked;
        var failures = await beside;

        // A finding without the scenario that proves it is a guess, and raises no work.
        var guesses = failures.Findings.RemoveAll(finding => finding.Scenario.Trim().Length == 0);
        _store.Write(_state.Id, $"review-{round}-failures.json", JsonSerializer.Serialize(failures, Json.Indented));
        if (guesses > 0)
            Journal(StageId.Review, JournalKind.Note, $"The reviewer of failure paths, races and stale state named {Count(guesses, "finding")} without a scenario; left out as a guess.");
        var whole = new ReviewResult { Summary = review.Summary, Findings = [.. review.Findings, .. failures.Findings] };
        Keep(round, whole);
        Chat(StageId.Review, ChatKind.Result, Said(review), "review");
        Chat(StageId.Review, ChatKind.Result, Said(failures), "review-failures");
        return whole;
    }

    /// <summary>
    /// The review of what the implementer changed after the review had passed, for what was handed
    /// to it then: only that diff, against the findings and faults it answers. The change as a whole
    /// passed already, so it is not reviewed again.
    /// </summary>
    /// <param name="since">The commit at which the review passed.</param>
    /// <param name="handed">What went to the implementer since, with its answers, as the history holds it.</param>
    private async Task<ReviewResult> ReviewFixesAsync(string requirements, int round, string since, string handed, CancellationToken ct)
    {
        Begin(StageId.Review, "reviewing the fixes after the review");
        var diffName = $"review-{round}.diff";
        _store.Write(_state.Id, diffName, await _git.RunAsync(ct, "diff", since, "HEAD"));
        // A fix after the review can break a rule as well, so this reviewer checks them too.
        var prompt = WithRules(
            "review-fixes",
            ("requirements", requirements),
            ("diff_path", _store.FilePath(_state.Id, diffName)),
            ("handed", handed.Trim()));
        return await ReviewerAsync(round, prompt, ct);
    }

    /// <summary>
    /// The review of what bringing the branch up to date changed in a change that was reviewed
    /// before: the merge against both its sides, for the files that had conflicts, and what the
    /// implementer changed after it. The change as a whole is not reviewed again.
    /// </summary>
    private async Task<ReviewResult> ReviewMergeAsync(string requirements, int round, Resolution resolution, CancellationToken ct)
    {
        Begin(StageId.Review, "reviewing what bringing the branch up to date changed");
        var diff = new StringBuilder();
        if (resolution.Merge is { } merge && await _git.TryLineAsync(ct, "rev-parse", "--verify", "--quiet", merge + "^2") is not null)
        {
            diff.AppendLine($"# The merge of {resolution.Target}, against both sides at once (git show --cc): only where it is like neither").AppendLine()
                .AppendLine((await _git.RunAsync(ct, "show", "--cc", "--format=", merge)).TrimEnd()).AppendLine();
            if (resolution.Conflicts.Count > 0)
            {
                diff.AppendLine("# The files that had conflicts, as merged, against this change as it was before (git diff <merge>^1 <merge>)").AppendLine()
                    .AppendLine((await _git.RunAsync(ct, ["diff", merge + "^1", merge, "--", .. resolution.Conflicts])).TrimEnd()).AppendLine();
                diff.AppendLine($"# The same files, as merged, against {resolution.Target} (git diff <merge>^2 <merge>)").AppendLine()
                    .AppendLine((await _git.RunAsync(ct, ["diff", merge + "^2", merge, "--", .. resolution.Conflicts])).TrimEnd()).AppendLine();
            }
        }

        var after = (await _git.RunAsync(ct, "diff", resolution.After, "HEAD")).TrimEnd();
        if (after.Length > 0)
            diff.AppendLine($"# What the implementer changed once {resolution.Target} was in the branch (git diff)").AppendLine().AppendLine(after);

        var diffName = $"review-{round}.diff";
        _store.Write(_state.Id, diffName, diff.ToString());

        // The resolution can break a rule as well, so this reviewer checks them too.
        var prompt = WithRules(
            "review-merge",
            ("requirements", requirements),
            ("target", resolution.Target),
            ("resolution", resolution.Note),
            ("diff_path", _store.FilePath(_state.Id, diffName)));
        return await ReviewerAsync(round, prompt, ct);
    }

    /// <summary>The commit the whole suite last passed at: it is not run again for the same code.</summary>
    private string? _suitePassedAt;

    /// <summary>
    /// Runs the whole test suite of the repository in the worktree, as <c>test_command</c> says, and
    /// keeps what it wrote in suite.log. One that fails is run once more: a test that fails once and
    /// passes then is flaky, which is said and stops nothing.
    /// </summary>
    /// <returns>Null where it passed; otherwise the finding that goes to the implementer.</returns>
    private async Task<Finding?> SuiteAsync(CancellationToken ct)
    {
        var command = _config.TestCommand.Trim();
        var head = await _git.LineAsync(ct, "rev-parse", "HEAD");
        if (head == _suitePassedAt) return null;

        // The time of the suite is counted with the report, which waits for it: the journal says how long each run of it took.
        Begin(StageId.Report, "running the whole test suite", resumed: true);
        Activity(StageId.Report, $"running {command}");
        var began = _time.GetTimestamp();
        var run = await SuiteRunAsync(command, ct);
        var took = Lasted(_time.GetElapsedTime(began));
        var log = $"$ {command}\n{run.Out}\n{run.Err}".TrimEnd() + $"\n(exit code {run.Code}, {took})\n";
        _store.Write(_state.Id, "suite.log", log);
        if (run.Code == 0)
        {
            _suitePassedAt = head;
            Journal(StageId.Review, JournalKind.Note, $"Verification by cid after the last review: the whole test suite passed (`{command}`, {took}). Its output ends: {Texts.OneLine(Tail(run, 3))}");
            End(StageId.Report, StageStatus.Pending);
            return null;
        }

        // Only what failed, where the repository says how: the whole suite a second time costs as much as the first.
        var (again, failed) = Again(run);
        var whole = failed.Count == 0;
        Activity(StageId.Report, whole ? $"it failed; running {command} once more" : $"it failed; running what failed once more: {again}");
        began = _time.GetTimestamp();
        var second = await SuiteRunAsync(again, ct);
        var tookAgain = Lasted(_time.GetElapsedTime(began));
        _store.Write(_state.Id, "suite.log", log + $"\n$ {again} (once more)\n{second.Out}\n{second.Err}".TrimEnd() + $"\n(exit code {second.Code}, {tookAgain})\n");
        End(StageId.Report, StageStatus.Pending);
        var names = string.Join(", ", failed);
        if (second.Code == 0)
        {
            _suitePassedAt = head;
            Journal(StageId.Review, JournalKind.Note, whole
                ? $"Verification by cid after the last review: the whole test suite passed when run a second time (`{command}`, {took} and {tookAgain}). Its output ends: {Texts.OneLine(Tail(second, 3))}"
                : $"Verification by cid after the last review: the whole test suite failed (`{command}`, {took}), and what failed in it passed when run again on its own (`{again}`, {tookAgain}). Its output ends: {Texts.OneLine(Tail(second, 3))}");
            Journal(
                StageId.Review,
                JournalKind.Open,
                whole
                    ? $"The whole test suite failed once and passed when run again without a change, so a test in it is flaky. The run that failed ended: {Texts.OneLine(Tail(run, 12))}"
                    : $"The whole test suite failed once, and what failed passed when run again on its own without a change, so it is flaky: {names}. The run that failed ended: {Texts.OneLine(Tail(run, 12))}");
            return null;
        }

        return new Finding
        {
            Severity = "blocking",
            Title = "The whole test suite fails",
            Detail = (whole
                    ? $"`{command}` failed twice in the worktree, run by the pipeline once the review had ended. "
                    : $"`{command}` failed in the worktree, run by the pipeline once the review had ended, and what failed in it failed again when run on its own (`{again}`): {names}. ")
                + "Fix what fails, or the test where the test is wrong. "
                + $"The whole output is in {_store.FilePath(_state.Id, "suite.log")}. It ends:\n\n{Tail(second, 60)}",
        };
    }

    /// <summary>What a name of a test is made of. A name goes into a line for the shell, so one with anything else in it is not put there.</summary>
    private static readonly Regex NameOfATest = new("^[A-Za-z0-9_.+`-]+$", RegexOptions.CultureInvariant);

    /// <summary>
    /// The command for the second try of a suite that failed, and the tests it runs: only those that
    /// failed, where <c>test_failed</c> finds them in what the suite wrote and <c>test_again</c> says
    /// how they are run. Otherwise the whole suite again, and no names: where nothing is set, no
    /// test is found (as when the build failed), a name is none, or there are more than fifty.
    /// </summary>
    private (string Command, IReadOnlyList<string> Failed) Again(ProcResult run)
    {
        var whole = (_config.TestCommand.Trim(), (IReadOnlyList<string>)[]);
        var (pattern, again) = (_config.TestFailed.Trim(), _config.TestAgain.Trim());
        if (pattern.Length == 0 || !again.Contains("{tests}", StringComparison.Ordinal)) return whole;
        List<string> names;
        try
        {
            names = [.. Regex.Matches($"{run.Out}\n{run.Err}", pattern, RegexOptions.Multiline | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(5))
                .Select(match => match.Groups[1].Value.Trim())
                .Where(name => name.Length > 0)
                .Distinct(StringComparer.Ordinal)];
        }
        catch (Exception e) when (e is ArgumentException or RegexMatchTimeoutException)
        {
            return whole;
        }

        if (names.Count is 0 or > 50 || names.Any(name => !NameOfATest.IsMatch(name))) return whole;
        return (again.Replace("{tests}", string.Join(_config.TestAgainJoin, names), StringComparison.Ordinal), names);
    }

    /// <summary>How long something took, as "6 m 30 s" or "12 s".</summary>
    private static string Lasted(TimeSpan time) =>
        time.TotalMinutes >= 1 ? $"{(int)time.TotalMinutes} m {time.Seconds} s" : $"{(int)time.TotalSeconds} s";

    /// <summary>The last lines a command wrote that are not empty.</summary>
    private static string Tail(ProcResult run, int lines) =>
        string.Join('\n', $"{run.Out}\n{run.Err}".Split('\n').Select(line => line.TrimEnd()).Where(line => line.Length > 0).TakeLast(lines));

    /// <summary>The whole suite, for at most an hour: one that hangs fails, and says so.</summary>
    private async Task<ProcResult> SuiteRunAsync(string command, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromHours(1));
        try
        {
            return await _shell(command, _state.WorktreePath, limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ProcResult(-1, "", "It ran for an hour and was stopped.");
        }
        catch (Exception e) when (e is PipelineException or System.ComponentModel.Win32Exception or IOException)
        {
            return new ProcResult(-1, "", $"It could not be run: {e.Message}");
        }
    }

    /// <summary>
    /// One scanner of the repository in the worktree, for at most ten minutes. One that cannot be
    /// started or takes longer says so in its result, and the review goes on without it.
    /// </summary>
    private async Task<ProcResult> ScanAsync(string command, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(10));
        try
        {
            return await _shell(command, _state.WorktreePath, limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ProcResult(Texts.ScanUnfinished, "", Texts.ScanStopped);
        }
        catch (Exception e) when (e is PipelineException or System.ComponentModel.Win32Exception or IOException)
        {
            return new ProcResult(Texts.ScanUnfinished, "", $"{Texts.ScanNotRun}{e.Message}");
        }
    }

    /// <summary>A reviewer in a session of its own, kept in the files of the run, the journal and the conversation.</summary>
    private async Task<ReviewResult> ReviewerAsync(int round, string prompt, CancellationToken ct)
    {
        var review = await AskReviewerAsync("review", round, prompt, Schemas.Review, ct);
        Keep(round, review);
        Chat(StageId.Review, ChatKind.Result, Said(review), "review");
        return review;
    }

    /// <summary>A reviewer in a session of its own, its log kept with the run under its name.</summary>
    private async Task<ReviewResult> AskReviewerAsync(string name, int round, string prompt, string schema, CancellationToken ct)
    {
        // A new session every round: the reviewer must not inherit a view of the change.
        var log = name == "review" ? $"review-{round}.jsonl" : $"review-{round}-{name["review-".Length..]}.jsonl";
        var request = ReadOnly(name, "review", prompt, schema, Guid.NewGuid().ToString()) with
        {
            ExtraDirectories = [_store.RunDir(_state.Id)],
            LogPath = _store.FilePath(_state.Id, Path.Combine("logs", log)),
        };
        return await CallAsync<ReviewResult>(StageId.Review, request, ct);
    }

    /// <summary>The findings of a round, numbered R1-1, R1-2 and so on, kept with the run and in the journal.</summary>
    private void Keep(int round, ReviewResult review)
    {
        for (var i = 0; i < review.Findings.Count; i++) review.Findings[i].Id = $"R{round}-{i + 1}";
        _store.Write(_state.Id, $"review-{round}.json", JsonSerializer.Serialize(review, Json.Indented));
        foreach (var finding in review.Findings)
            Journal(StageId.Review, JournalKind.Finding, Texts.Finding(finding), finding.Id);
    }

    /// <summary>What the reviewer says of a round, in its words and with what it found.</summary>
    private static string Said(ReviewResult review)
    {
        var blocking = review.Findings.Count(f => f.IsBlocking);
        var minor = review.Findings.Count - blocking;
        var found = blocking > 0
            ? Count(blocking, "blocking finding") + (minor > 0 ? $" and {Count(minor, "minor one")}" : "")
            : minor > 0 ? Count(minor, "minor finding") : "no findings";
        return $"{review.Summary.Trim()}\n\n{char.ToUpperInvariant(found[0])}{found[1..]}.".Trim();
    }

    /// <summary>What a round of fixes answers, which decides what the implementer is told of what comes after it.</summary>
    private enum Fixing
    {
        /// <summary>The findings of a round that sends the change back.</summary>
        Round,

        /// <summary>What the review left once it had passed: its minor findings and the faults the tests did not notice.</summary>
        AfterPassing,

        /// <summary>The findings of the review of the fixes after the review that send them back.</summary>
        AfterLastReview,

        /// <summary>The findings of the review of what bringing the branch up to date changed that send it back.</summary>
        AfterCatchingUp,
    }

    /// <summary>Hands the findings of a round to the implementer, in its own session, and commits what it did about them.</summary>
    /// <returns>What the implementer answered.</returns>
    private async Task<FixResult> FixAsync(int round, IReadOnlyList<Finding> findings, Fixing fixing, CancellationToken ct)
    {
        Begin(
            StageId.Implementation,
            fixing switch
            {
                Fixing.AfterPassing => "fixing minor findings",
                Fixing.AfterLastReview => "fixing findings of the review of the fixes",
                Fixing.AfterCatchingUp => "fixing findings of the review of the merge",
                _ => $"fixing findings of review round {round}",
            });
        var after = fixing == Fixing.AfterPassing
            ? "The review has passed. A last reviewer checks only what you change for these findings: whether each change does "
              + "what its finding asks, and whether it breaks anything around it. What you refuse goes to the pull request with "
              + "your reason. Keep each fix as small as the finding, and leave alone what no finding names."
            : "The reviewer reads your reason in the next round and decides whether it holds.";
        var again = _measured && findings.Any(finding => _mutants.Any(mutant => mutant.Id == finding.Id))
            ? "\n\n" + Texts.TriedAgain(_config.MutationTest.Trim())
            : "";

        // Once the review has passed, nothing reviews the change as a whole again: the whole suite
        // stands in for that. Said below the findings, as it holds for the round and not for a refusal.
        var whole = _config.TestCommand.Trim().Length == 0;
        var suite = fixing == Fixing.Round || !whole
            ? ""
            : "\n\nWhen you are done, build and run the whole test suite, not only the tests near your change, "
              + "and say in `verification` what ran and with what result.";
        var prompt = _prompts.Fill("fix", ("round", round), ("findings", Texts.Findings(findings) + again + suite), ("after", after), ("pictures", PicturesDir()),
            ("suite", whole), ("near", !whole));
        var fix = await ImplementerCallAsync(prompt, ct);

        _history.AppendLine($"Round {round}:");
        foreach (var finding in findings)
        {
            var response = fix.Responses.FirstOrDefault(r => r.FindingId == finding.Id);
            _history.AppendLine(Texts.Findings([finding]));
            if (response is null)
            {
                Journal(StageId.Implementation, JournalKind.Open, "The implementer gave no answer to this finding.", finding.Id);
                _history.AppendLine("  Implementer: no answer.");
                continue;
            }

            var rejected = Rejected(response);
            Journal(StageId.Implementation, rejected ? JournalKind.Rejected : JournalKind.Fixed, response.Note, finding.Id);
            _history.AppendLine($"  Implementer ({(rejected ? "rejected" : "fixed")}): {response.Note.ReplaceLineEndings(" ")}");
        }

        _history.AppendLine();
        KeepHistory();
        var fixedCount = fix.Responses.Count(response => !Rejected(response));
        var rejectedCount = fix.Responses.Count - fixedCount;
        Chat(
            StageId.Implementation,
            ChatKind.Result,
            fix.Responses.Count == 0
                ? "I gave no answer to the findings."
                : $"I fixed {Count(fixedCount, "finding")}" + (rejectedCount > 0 ? $" and rejected {rejectedCount}, with my reasons." : "."),
            "fix");
        JournalAll(StageId.Implementation, JournalKind.Assumption, fix.Assumptions);
        JournalAll(StageId.Implementation, JournalKind.Note, fix.AcceptanceTests.Where(test => test.Criterion.Trim().Length > 0).Select(Texts.AcceptanceNote));
        JournalAll(StageId.Implementation, JournalKind.Note, fix.Measurements.Where(measurement => measurement.What.Trim().Length > 0).Select(Texts.Measured));
        if (fix.Verification.Trim().Length > 0)
            Journal(StageId.Implementation, JournalKind.Note, $"Verification after round {round}: {fix.Verification.Trim()}");
        await _git.CommitAllAsync(Message(fix.CommitMessage, $"Address findings of review round {round}"), ct);
        await MeasureAsync(ct);
        End(StageId.Implementation, StageStatus.Done);
        return fix;
    }

    /// <summary>
    /// Hands what the user asked for to the implementer, in its session, and commits what it
    /// changed. Its replies go to the chat: the user asked there, and reads the answer there.
    /// </summary>
    /// <returns>Whether it changed anything.</returns>
    private async Task<bool> RequestsAsync(CancellationToken ct)
    {
        var letters = Inbox.TakeAll();
        if (letters.Count == 0) return false;

        // What the user asks for now was not there when they said to publish: they see it before it goes out.
        _publishAllowed = false;

        var requests = letters
            .Select(text => new Finding { Id = $"U{++_requests}", Severity = "blocking", Title = "Asked for by the user", Detail = text.Trim() })
            .ToList();
        Begin(StageId.Implementation, requests.Count == 1 ? "doing what you asked" : $"doing {requests.Count} things you asked");
        var before = await _git.LineAsync(ct, "rev-parse", "HEAD");

        // Kept so that a round cut off after the end still has the user's words once it is taken up again.
        if (_afterEnd) _store.Write(_state.Id, AskedFile, JsonSerializer.Serialize(requests, Json.Indented));

        // Only what is found after the end is asked for its lesson: before it, the run is still at work on its own change.
        // A new session has the rules in its context already, which comes first; a text of the user's own without a
        // place for the lesson gets it at its end.
        var rules = _afterEnd ? Rules.ForAgents(_store, _state.WorktreePath) : "";
        var fix = await ImplementerCallAsync(
            context =>
            {
                var lesson = _afterEnd ? Texts.Lesson(rules, above: context.Length > 0) : "";
                var prompt = _prompts.Fill("requests", ("context", context), ("requests", Texts.Requests(requests)), ("lesson", lesson), ("pictures", PicturesDir()));
                return lesson.Length == 0 || prompt.Contains(lesson, StringComparison.Ordinal) ? prompt : prompt + "\n\n" + lesson;
            },
            ct);

        _history.AppendLine("Asked for by the user:");
        foreach (var request in requests)
        {
            var response = fix.Responses.FirstOrDefault(r => r.FindingId == request.Id);
            _history.AppendLine($"- {request.Id}: {request.Detail.ReplaceLineEndings(" ")}");
            if (response is null)
            {
                Journal(StageId.Implementation, JournalKind.Open, "The implementer gave no answer to this request.", request.Id);
                _history.AppendLine("  Implementer: no answer.");
                continue;
            }

            var rejected = Rejected(response);
            KeepWhatItWas(response, request.Detail);
            Journal(StageId.Implementation, rejected ? JournalKind.Rejected : JournalKind.Fixed, response.Note, request.Id);
            _history.AppendLine($"  Implementer ({(rejected ? "did not do it" : "did it")}): {response.Note.ReplaceLineEndings(" ")}");
        }

        ForgetAsked();

        _history.AppendLine();
        KeepHistory();
        var reply = string.Join("\n\n", fix.Responses.Select(response => response.Note.Trim()).Where(note => note.Length > 0));
        Chat(StageId.Implementation, ChatKind.Result, reply.Length > 0 ? reply : "I gave no answer to what you asked.", "fix");
        JournalAll(StageId.Implementation, JournalKind.Assumption, fix.Assumptions);
        JournalAll(StageId.Implementation, JournalKind.Note, fix.AcceptanceTests.Where(test => test.Criterion.Trim().Length > 0).Select(Texts.AcceptanceNote));
        JournalAll(StageId.Implementation, JournalKind.Note, fix.Measurements.Where(measurement => measurement.What.Trim().Length > 0).Select(Texts.Measured));
        if (fix.Verification.Trim().Length > 0)
            Journal(StageId.Implementation, JournalKind.Note, $"Verification after what the user asked for: {fix.Verification.Trim()}");
        await _git.CommitAllAsync(Message(fix.CommitMessage, "Do what the user asked for"), ct);
        await MeasureAsync(ct);
        var changed = await _git.LineAsync(ct, "rev-parse", "HEAD") != before;

        // What the user found after the end should not be found again: the lesson in a fault that was
        // fixed is put to them, to keep as a rule that the next runs follow. A question, a wish, or what
        // was not done, has none; where the kind is not said, it counts as a correction, as in doubt.
        if (_afterEnd && changed)
        {
            var lessons = fix.Responses
                .Where(response => !Rejected(response) && requests.Any(request => request.Id == response.FindingId.Trim()))
                .Where(response => !string.Equals(response.Kind.Trim(), "wish", StringComparison.OrdinalIgnoreCase))
                .Select(response => new ProposedRule { Text = (response.Lesson ?? "").Trim(), CommitMessage = (response.LessonCommitMessage ?? "").Trim() })
                .Where(lesson => lesson.Text.Length > 0)
                .DistinctBy(lesson => lesson.Text)
                .ToList();
            await ProposeRulesAsync(lessons, ct);
        }

        End(StageId.Implementation, StageStatus.Done);
        return changed;
    }

    /// <summary>The lessons that wait for the user's word, in the folder of the run: asked again where the run is taken up meanwhile.</summary>
    private const string LessonsFile = "lessons.json";

    /// <summary>
    /// Puts the lessons the implementer found in what the user found after the end to the user, one
    /// after the other. Each the user keeps goes into <c>.cid/rules.md</c> on the branch of the run,
    /// in a commit of its own, and comes with its pull request; nothing is kept without their word.
    /// </summary>
    private async Task ProposeRulesAsync(IReadOnlyList<ProposedRule> lessons, CancellationToken ct)
    {
        for (var i = 0; i < lessons.Count; i++)
        {
            _store.Write(_state.Id, LessonsFile, JsonSerializer.Serialize(lessons.Skip(i).ToList(), Json.Indented));
            await ProposeRuleAsync(lessons[i], ct);
        }

        try
        {
            File.Delete(_store.FilePath(_state.Id, LessonsFile));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Asked again after an interruption, a lesson that was decided on is asked once more; nothing is kept twice.
        }
    }

    /// <summary>
    /// Asks the user whether a lesson is kept as a rule of the repository, in their words where they
    /// change it, and keeps it where they say so. What they declined leaves the repository as it was.
    /// </summary>
    private async Task ProposeRuleAsync(ProposedRule proposed, CancellationToken ct)
    {
        var lesson = proposed.Text;
        var asked = DateTimeOffset.Now;
        var decision = await AskAsync(StageId.Implementation, AskKind.Rule, "keep a rule for this repository?", () => _ui.ConfirmRuleAsync(lesson, ct));
        Chat(StageId.Implementation, ChatKind.Question, $"{Texts.RuleQuestion}\n\n{lesson}", "fix", time: asked);
        var text = decision.Text.Trim().Length > 0 ? decision.Text.Trim() : lesson;

        // Everything else of the round is committed already, so a change to the rules not committed yet was
        // written for this lesson before the run was cut off or its commit failed: it is put back, and what
        // the user says now counts.
        var file = Path.GetRelativePath(_state.WorktreePath, Rules.RepositoryPath(_state.WorktreePath)).Replace('\\', '/');
        await PutBackRulesAsync(file, ct);
        if (!decision.Keep)
        {
            Chat(StageId.Implementation, ChatKind.Decided, "Do not keep it as a rule.");
            return;
        }

        Chat(StageId.Implementation, ChatKind.Decided, $"Keep it as a rule for this repository: {text}");
        if (!Rules.Keep(_state.WorktreePath, text))
        {
            Chat(StageId.Implementation, ChatKind.Note, "This rule stands in .cid/rules.md already: nothing was changed.");
            return;
        }

        // Only the rules, forced, as a repository may ignore .cid; with the implementer's message, as every commit of the run.
        var first = text.ReplaceLineEndings("\n").Split('\n')[0].Trim();
        await _git.RunAsync(ct, "add", "--force", "--", file);
        await _git.RunAsync(ct, "commit", "-m", Message(proposed.CommitMessage, $"Keep as a rule for this repository: {first}"), "--", file);
        await MeasureAsync(ct);

        // The pull request says why .cid/rules.md changed, and so does the history the next reviewer reads.
        var kept = $"Kept as a rule for this repository, in .cid/rules.md: {text.ReplaceLineEndings(" ")}";
        Journal(StageId.Implementation, JournalKind.Human, kept);
        _history.AppendLine($"{kept} (the user's word, after what they asked for)").AppendLine();
        KeepHistory();
    }

    /// <summary>
    /// Puts <c>.cid/rules.md</c> back as the branch has it where it was written and not committed. Git
    /// decides what differs, so that line endings it converts count as nothing, whether the repository
    /// ignores <c>.cid</c> or not.
    /// </summary>
    private async Task PutBackRulesAsync(string file, CancellationToken ct)
    {
        if ((await _git.LineAsync(ct, "status", "--porcelain", "--ignored", "--untracked-files=all", "--", file)).Length == 0) return;
        if (await _git.TryLineAsync(ct, "rev-parse", "--verify", "--quiet", $"HEAD:{file}") is not null)
        {
            await _git.RunAsync(ct, "checkout", "HEAD", "--", file);
            return;
        }

        // Not on the branch yet: gone from the index, where it was added, and from the worktree.
        await _git.RunAsync(ct, "rm", "--cached", "--force", "--quiet", "--ignore-unmatch", "--", file);
        var path = Rules.RepositoryPath(_state.WorktreePath);
        File.Delete(path);
        var folder = Path.GetDirectoryName(path)!;
        if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
    }

    /// <summary>
    /// Fills an instruction of the implementer or the reviewer with the rules of the repository and
    /// of the user, read anew. A text of the user's own that has no <c>{{rules}}</c> gets them at its end,
    /// so that an older copy of an instruction does not leave them out.
    /// </summary>
    private string WithRules(string name, params (string Key, object Value)[] values)
    {
        var rules = Rules.ForAgents(_store, _state.WorktreePath);
        var prompt = _prompts.Fill(name, [.. values, ("rules", rules)]);
        return rules.Length == 0 || prompt.Contains(rules, StringComparison.Ordinal) ? prompt : prompt + "\n\n" + rules;
    }

    /// <summary>
    /// Begins a new session of the implementer and returns what it is told first, with the part on tests of
    /// a user interface where the analysis names one. Whether the prompt held that part is kept with the run.
    /// </summary>
    private string NewImplementerSession(string requirements)
    {
        var userInterface = UserInterface.Touched(ReadJson<AnalysisResult>("analysis.json"));
        _state.ImplementerSession = Guid.NewGuid().ToString();
        _state.InterfacePartGiven = userInterface && _prompts.HasSection("implementation", "interface");
        Publish();
        return WithRules(
            "implementation",
            ("requirements", requirements),
            ("pictures", PicturesDir()),
            ("base", _state.BaseCommit),
            ("interface", userInterface));
    }

    private const string BrokenByHandPrefix = "Broken by hand: ";
    private const string NoneBrokenByHand = "The implementer was asked to break three lines of the new interface code by hand, and named none.";

    /// <summary>
    /// Says in the journal, once, that the implementer named no line it broke by hand where its prompt asked
    /// for them. Decided before the report, when no pass of the implementation can name one any more.
    /// </summary>
    private void NoteNoneBrokenByHand()
    {
        if (!_state.InterfacePartGiven) return;
        if (_store.ReadJournal(_state.Id).Any(entry => entry.Stage == StageId.Implementation
                && (entry.Text.StartsWith(BrokenByHandPrefix, StringComparison.Ordinal) || entry.Text == NoneBrokenByHand)))
            return;
        Journal(StageId.Implementation, JournalKind.Note, NoneBrokenByHand);
    }

    private Task<FixResult> ImplementerCallAsync(string prompt, CancellationToken ct) => ImplementerCallAsync(_ => prompt, ct);

    /// <summary>
    /// A round of the implementer in its own session. Where that is gone, as it is in a run older
    /// than its session or once Claude Code forgot it, a new one is told what it works on.
    /// </summary>
    /// <param name="prompt">The prompt, given what a new session needs to be told first; empty for its own session.</param>
    private async Task<FixResult> ImplementerCallAsync(Func<string, string> prompt, CancellationToken ct)
    {
        if (_state.ImplementerSession is { Length: > 0 } session)
        {
            try
            {
                return await CallAsync<FixResult>(StageId.Implementation, Writing("fix", prompt(""), "fix", session, resume: true), ct);
            }
            catch (PipelineException e) when (e.Message.Contains("No conversation found", StringComparison.OrdinalIgnoreCase))
            {
            }
        }

        _state.ImplementerSession = Guid.NewGuid().ToString();
        var context = (_state.IsAnswer
                          ? "You are the implementer of this task. The analyst answered it and nothing was built yet; "
                            + "what the user asks for now is the first change on the branch of this worktree."
                          : "You are the implementer of this task. Your earlier work is committed on the branch of this worktree; "
                            + $"`git log {_state.BaseCommit}..HEAD` and `git diff {_state.BaseCommit}` show it.")
                      + $"\n\n## Requirements\n\n{_requirements.Trim()}"
                      + (Rules.ForAgents(_store, _state.WorktreePath) is { Length: > 0 } rules ? $"\n\n{rules}" : "");
        var fresh = prompt(context);
        if (!fresh.Contains(context, StringComparison.Ordinal)) fresh = context + "\n\n" + fresh;
        return await CallAsync<FixResult>(StageId.Implementation, Writing("fix", fresh, "fix", _state.ImplementerSession), ct);
    }

    /// <summary>What the user asked for after the analysis, counted for the ids U1, U2 and so on.</summary>
    private int _requests;

    /// <summary>
    /// Whether this round of the run began after its end: what the user writes now is a correction
    /// or a wish, and cid stats counts the corrections against the run. Where the implementer fixes a
    /// correction, the lesson in it is put to the user as a rule for the repository.
    /// </summary>
    private bool _afterEnd;

    /// <summary>What the user asked in a round after the end, while the implementer works on it.</summary>
    private const string AskedFile = "requests.json";

    /// <summary>
    /// The round of what the user asked is answered: its requests are in the journal now, and a later
    /// round that is cut off must not take them for its own.
    /// </summary>
    private void ForgetAsked()
    {
        try
        {
            File.Delete(_store.FilePath(_state.Id, AskedFile));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>
    /// Keeps in the journal what a request the user wrote after the end of the run was, as the
    /// implementer told it apart: a correction or a wish, under the id of the request and with the
    /// user's words. Nothing before the end, and nothing where the implementer did not say: cid
    /// stats then leaves the run out, as one whose corrections cannot be counted.
    /// </summary>
    private void KeepWhatItWas(FindingResponse response, string words)
    {
        var id = response.FindingId.Trim();
        if (!_afterEnd || !Texts.IsRequest(id)) return;
        JournalKind? kind = (response.Kind ?? "").Trim().ToLowerInvariant() switch
        {
            "correction" => JournalKind.Correction,
            "wish" => JournalKind.Wish,
            _ => null,
        };
        if (kind is { } told) Journal(StageId.Implementation, told, Texts.OneLine(words), id);
    }

    // ---- Catching up ------------------------------------------------------------------------

    /// <summary>What bringing the branch up to date came to.</summary>
    private enum CatchUp
    {
        /// <summary>Nothing came in, or there is nothing to compare with.</summary>
        None,

        /// <summary>What came in fits, and the implementer changed nothing for it: the change is the one reviewed.</summary>
        Clean,

        /// <summary>The implementer resolved conflicts or fixed what the two broke together: the change is not the one reviewed.</summary>
        Changed,
    }

    /// <summary>
    /// What bringing the branch up to date changed in a change that was reviewed already, for the
    /// review of that alone.
    /// </summary>
    /// <param name="Target">The branch that was taken in, as the remote names it.</param>
    /// <param name="Merge">The commit of the merge; null where the branch was rebased.</param>
    /// <param name="After">The commit the branch was at once what came in was in it, before the implementer changed anything more.</param>
    /// <param name="Conflicts">The files the merge left conflicts in.</param>
    /// <param name="Note">What the journal says of it.</param>
    private sealed record Resolution(string Target, string? Merge, string After, IReadOnlyList<string> Conflicts, string Note);

    /// <summary>
    /// What the last catch-up changed in a change whose review had ended, until it is reviewed. Kept in
    /// memory only: a run taken up again in between reviews the whole change, as it did before.
    /// </summary>
    private Resolution? _resolved;

    /// <summary>
    /// Brings the branch up to date with the branch its pull request goes to, as the remote has it
    /// now: other runs and other people push there while this one works, and a pull request that
    /// cannot be merged is work left to the user. A branch nobody has seen yet is rebased where
    /// that goes without a conflict, so its history stays a line; otherwise what came in is merged,
    /// which a pushed branch needs, and the implementer resolves the conflicts, as it knows its own
    /// change best. Either way it builds and runs the tests on what came of it, as two changes
    /// that each pass can fail together.
    /// </summary>
    private async Task<CatchUp> CatchUpAsync(CancellationToken ct)
    {
        if (_state.BaseBranch.Length == 0 || await _git.TryLineAsync(ct, "remote", "get-url", _config.Remote) is null)
            return CatchUp.None;

        var target = $"{_config.Remote}/{_state.BaseBranch}";
        _fetchProblem = await FetchAsync(ct);
        if (_fetchProblem is { } problem)
        {
            if (problem.Length > 0 && !_fetchFailedSaid)
            {
                _fetchFailedSaid = true;
                Journal(StageId.Implementation, JournalKind.Note, $"Could not ask {_config.Remote} for the newest state of {_state.BaseBranch}, so the branch was not brought up to date with it: {problem}");
            }

            return CatchUp.None;
        }

        var tip = await _git.TryLineAsync(ct, "rev-parse", "--verify", "--quiet", target + "^{commit}");
        if (tip is null || (await _git.TryRunAsync(ct, "merge-base", "--is-ancestor", tip, "HEAD")).Code == 0)
            return CatchUp.None;

        var count = int.TryParse(await _git.LineAsync(ct, "rev-list", "--count", $"HEAD..{tip}"), out var n) ? n : 0;
        var commits = Head((await _git.RunAsync(ct, "log", "--format=- %h %s", $"HEAD..{tip}")).Trim(), 30);
        // Whether the change as a whole was reviewed before this came in: then only what this changes is.
        var reviewed = _state.Stage(StageId.Review).Status == StageStatus.Done;
        Begin(StageId.Implementation, $"bringing the branch up to date with {target}");

        // A history of its own is rewritten only while nobody else has it, and only where that goes through.
        var rebased = false;
        if (_state.PrUrl is null && await _git.LineAsync(ct, "rev-list", "--merges", "--count", $"{_state.BaseCommit}..HEAD") == "0")
        {
            Activity(StageId.Implementation, $"git rebase {target}");
            rebased = (await _git.TryRunAsync(ct, "rebase", "--quiet", tip)).Code == 0;
            if (!rebased) await _git.TryRunAsync(ct, "rebase", "--abort");
        }

        List<string> conflicts = [];
        if (!rebased)
        {
            Activity(StageId.Implementation, $"git merge {target}");
            var merge = await _git.TryRunAsync(ct, "merge", "--no-edit", target);
            if (merge.Code != 0)
            {
                conflicts = Lines(await _git.RunAsync(ct, "diff", "--name-only", "--diff-filter=U"));
                if (conflicts.Count == 0)
                {
                    await _git.TryRunAsync(ct, "merge", "--abort");
                    var said = merge.Err.Trim().Length > 0 ? merge.Err.Trim() : merge.Out.Trim();
                    throw new PipelineException($"git merge {target} failed: {said}");
                }
            }
        }

        _state.BaseCommit = tip;
        var caughtUp = await _git.LineAsync(ct, "rev-parse", "HEAD");

        // Without a conflict there is nothing for the implementer to resolve: where the repository
        // names the command of its whole suite, the pipeline runs it itself, and asks the implementer
        // only where the two changes fail together.
        if (conflicts.Count == 0 && _config.TestCommand.Trim() is { Length: > 0 } command)
        {
            Activity(StageId.Implementation, $"running {command}");
            var suite = await SuiteRunAsync(command, ct);
            _store.Write(_state.Id, "suite.log", $"$ {command}\n{suite.Out}\n{suite.Err}".TrimEnd() + $"\n(exit code {suite.Code})\n");
            if (suite.Code == 0)
            {
                _suitePassedAt = caughtUp;
                var fit = $"Brought the branch up to date: {(count == 1 ? $"1 commit came in on {target}" : $"{count} commits came in on {target}")}, and "
                    + $"{(rebased ? "the branch was rebased onto it" : "it was merged")} without a conflict. The whole test suite passed on what came of it (`{command}`), run by cid.";
                Journal(StageId.Implementation, JournalKind.Note, fit);
                Chat(StageId.Implementation, ChatKind.Note, fit);
                if (_state.Stage(StageId.Review).Round > 0)
                {
                    _history.AppendLine(fit).AppendLine();
                    KeepHistory();
                }

                await MeasureAsync(ct);
                End(StageId.Implementation, StageStatus.Done);
                if (rebased) _resolved = null;
                return CatchUp.Clean;
            }
        }
        var fix = await ImplementerCallAsync(
            context => _prompts.Fill(
                "catch-up",
                ("context", context),
                ("target", target),
                ("commits", commits),
                ("conflicts", Texts.Conflicts(target, conflicts))),
            ct);

        // Its resolution ends the merge. What else it changed is a commit of its own.
        var left = conflicts.Where(file => Texts.HasConflictMarkers(Path.Combine(_state.WorktreePath, file))).ToList();
        if (left.Count > 0)
            throw new PipelineException($"The implementer left conflict markers in {string.Join(", ", left)} after merging {target}.");
        if (await _git.TryLineAsync(ct, "rev-parse", "--quiet", "--verify", "MERGE_HEAD") is not null)
        {
            await _git.RunAsync(ct, "add", "-A");
            await _git.RunAsync(ct, "commit", "--no-edit");
            caughtUp = await _git.LineAsync(ct, "rev-parse", "HEAD");
        }

        await _git.CommitAllAsync(Message(fix.CommitMessage, $"Fit the change to what came in on {target}"), ct);
        if ((await _git.TryRunAsync(ct, "merge-base", "--is-ancestor", tip, "HEAD")).Code != 0)
            throw new PipelineException($"The branch could not be brought up to date with {target}: the implementer undid the merge.");

        var came = count == 1 ? $"1 commit came in on {target}" : $"{count} commits came in on {target}";
        var note = conflicts.Count == 0
            ? $"Brought the branch up to date: {came}, and {(rebased ? "the branch was rebased onto it" : "it was merged")} without a conflict."
            : $"Brought the branch up to date: {came}. Merging it left conflicts in {string.Join(", ", conflicts)}, which the implementer resolved.";
        Journal(StageId.Implementation, JournalKind.Note, note);
        Chat(StageId.Implementation, ChatKind.Note, note);
        if (fix.Verification.Trim().Length > 0)
        {
            Journal(StageId.Implementation, JournalKind.Note, $"Verification after bringing the branch up to date: {fix.Verification.Trim()}");
            Chat(StageId.Implementation, ChatKind.Result, fix.Verification.Trim(), "fix");
        }

        JournalAll(StageId.Implementation, JournalKind.Assumption, fix.Assumptions);
        JournalAll(StageId.Implementation, JournalKind.Note, fix.AcceptanceTests.Where(test => test.Criterion.Trim().Length > 0).Select(Texts.AcceptanceNote));
        JournalAll(StageId.Implementation, JournalKind.Note, fix.Measurements.Where(measurement => measurement.What.Trim().Length > 0).Select(Texts.Measured));

        // A later reviewer reads why the change grew; the first one sees it in the change itself.
        if (_state.Stage(StageId.Review).Round > 0)
        {
            _history.AppendLine(note).AppendLine();
            KeepHistory();
        }

        await MeasureAsync(ct);
        End(StageId.Implementation, StageStatus.Done);
        var changed = conflicts.Count > 0 || await _git.LineAsync(ct, "rev-parse", "HEAD") != caughtUp;

        // One resolution is reviewed on its own. Where more came in before the last one was reviewed
        // and changed the change again, or rewrote its commits, the whole change is reviewed instead.
        var waiting = _resolved;
        _resolved = changed
            ? reviewed && waiting is null ? new Resolution(target, rebased ? null : caughtUp, caughtUp, conflicts, note) : null
            : rebased ? null : waiting;
        return changed ? CatchUp.Changed : CatchUp.Clean;
    }

    /// <summary>
    /// Asks the remote for the newest state of the branch the pull request goes to. Runs of one
    /// repository share its references, and two that ask at once can find them locked: that is
    /// tried again.
    /// </summary>
    /// <returns>Null when it worked; empty where the remote has no such branch; otherwise what went wrong.</returns>
    private async Task<string?> FetchAsync(CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var result = await _git.TryRunAsync(ct, "fetch", "--quiet", _config.Remote, _state.BaseBranch);
            if (result.Code == 0) return null;
            var said = (result.Err.Trim().Length > 0 ? result.Err : result.Out).Trim();
            if (said.Contains("couldn't find remote ref", StringComparison.OrdinalIgnoreCase)) return "";
            if (attempt == 3) return said;
            await Task.Delay(TimeSpan.FromMilliseconds(400 * attempt), ct);
        }
    }

    private static List<string> Lines(string text) =>
        text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    /// <summary>Whether the journal already says that the remote could not be asked: once a run is enough.</summary>
    private bool _fetchFailedSaid;

    /// <summary>What went wrong when the remote was last asked: empty where it has no such branch, null where it answered.</summary>
    private string? _fetchProblem;

    /// <summary>Whether the user said to push and open the pull request: where the change has to be reviewed again before, it is not asked again.</summary>
    private bool _publishAllowed;

    /// <summary>The requirements the run works by, for a session of the implementer that does not know them yet.</summary>
    private string _requirements = "";

    // ---- Report -----------------------------------------------------------------------------

    private async Task<PrDraft> ReportAsync(string requirements, CancellationToken ct)
    {
        Begin(StageId.Report);
        NoteNoneBrokenByHand();
        var prompt = _prompts.Fill(
            "report",
            ("task", _state.Task),
            ("requirements", requirements),
            ("journal", Texts.Journal(_store.ReadJournal(_state.Id))),
            ("summary", _implementationSummary.Length > 0 ? _implementationSummary : "(nothing)"),
            ("how_to_test", _howToTest.Count > 0 ? string.Join('\n', _howToTest.Select((step, i) => $"{i + 1}. {step.ReplaceLineEndings(" ")}")) : "(nothing)"),
            ("commits", Head((await _git.RunAsync(ct, "log", "--oneline", $"{_state.BaseCommit}..HEAD")).Trim(), 40)),
            ("stat", Head((await _git.RunAsync(ct, "diff", "--stat", _state.BaseCommit, "HEAD")).Trim(), 120)),
            ("pictures", Pictures.Read(_store, _state.Id).Kept is { Count: > 0 } looked
                ? string.Join('\n', looked.Select(picture => $"- `{picture.Name}`: {picture.Caption}"))
                : "(none)"));

        var report = await CallAsync<ReportResult>(
            StageId.Report,
            ReadOnly("report", "report", prompt, Schemas.Report, Guid.NewGuid().ToString()),
            ct);
        if (report.Title.Trim().Length == 0 || !(report.Changes ?? []).Any(change => !string.IsNullOrWhiteSpace(change)))
            throw new PipelineException("The reporter returned an empty pull request text.");

        // The report is short on purpose: what cid counts itself is folded below it, and how the result
        // came to be below that, each entry of the journal by its first sentence, so that no agent had to retell it.
        var journal = _store.ReadJournal(_state.Id);
        var pictures = _config.PrPictures ? Pictures.Read(_store, _state.Id).Kept : [];
        var text = PullRequestText.Build(report, ReadJson<AnalysisResult>("analysis.json"), journal, ReadJson<List<Mutant>>("mutation.json") ?? [], pictures);
        var draft = new PrDraft { Title = report.Title.Trim(), Body = text + "\n\n" + Texts.RunDetails(journal, _state.Id), RetestSteps = PullRequestText.Steps(report) };
        _state.PrTitle = draft.Title;

        // Kept with the run so that it can be followed from run to run; a report written again counts anew.
        _state.RetestSteps = draft.RetestSteps;
        _store.Write(_state.Id, "pr.md", draft.Body);
        Chat(StageId.Report, ChatKind.Result, $"The pull request is written: {draft.Title}", "report");
        End(StageId.Report, StageStatus.Done);
        return draft;
    }

    // ---- Publish ----------------------------------------------------------------------------

    /// <returns>
    /// False where the user wrote instead of deciding: what they wrote comes first. False as well
    /// where what came in on the remote meanwhile changed the change: it is reviewed again first.
    /// </returns>
    private async Task<bool> PublishAsync(PrDraft draft, CancellationToken ct)
    {
        Begin(StageId.Publish);
        if (_state.PrUrl is not null)
        {
            // The pull request was opened on the user's word before; what they asked for since belongs in it.
            if (await CatchUpAsync(ct) == CatchUp.Changed) return ReviewAgain();
            await Publisher.UpdateAsync(_store, _config, _state, line => Activity(StageId.Publish, line), ct, _forges);
            Journal(StageId.Publish, JournalKind.Note, $"Pushed the new commits to {_state.PrUrl} and updated its text.");
            Chat(StageId.Publish, ChatKind.Note, $"Pushed the new commits to the {PullRequests.Noun(_state.PrUrl)} and updated its text.");
            End(StageId.Publish, StageStatus.Done, _state.PrUrl);
            return true;
        }

        var choice = _publishAllowed
            ? PublishChoice.Publish
            : await AskOrHearAsync(
                StageId.Publish, AskKind.Publish, "push and open the pull request?", heard => _ui.ConfirmPublishAsync(draft, heard), ct);
        if (choice is null)
        {
            End(StageId.Publish, StageStatus.Pending);
            return false;
        }

        if (choice == PublishChoice.KeepLocal)
        {
            Chat(StageId.Publish, ChatKind.Decided, "Keep it local.");
            Journal(StageId.Publish, JournalKind.Human, Texts.KeptLocal);
            End(StageId.Publish, StageStatus.Skipped, "kept local");
            return true;
        }

        if (!_publishAllowed) Chat(StageId.Publish, ChatKind.Decided, "Push and open the pull request.");
        _publishAllowed = true;

        // The user may have taken a while to decide, and the remote moved on meanwhile.
        if (await CatchUpAsync(ct) == CatchUp.Changed) return ReviewAgain();
        _state.PrUrl = await Publisher.PublishAsync(_store, _config, _state, line => Activity(StageId.Publish, line), ct, _forges);
        Journal(StageId.Publish, JournalKind.Human, $"{Texts.PushedAndOpened}{_state.PrUrl}.");
        Chat(StageId.Publish, ChatKind.Note, $"Pushed and opened {_state.PrUrl}.");
        End(StageId.Publish, StageStatus.Done, _state.PrUrl);
        return true;
    }

    /// <summary>
    /// What came in changed the change: it is reviewed and written up again, and then published
    /// as the user said, without asking again.
    /// </summary>
    private bool ReviewAgain()
    {
        foreach (var stage in _state.Stages.Where(s => s.Id is StageId.Review or StageId.Report or StageId.Publish))
        {
            stage.Status = StageStatus.Pending;
            stage.Detail = null;
        }

        Publish();
        return false;
    }

    // ---- Agents -----------------------------------------------------------------------------

    /// <summary>The subjects of the newest commits the run starts from: what language the repository is written in.</summary>
    private string[] _subjects = [];

    /// <summary>
    /// A prompt with the language to write in, said last so that it holds against what the prompt says
    /// about language. The language the user set, and without one that of the repository: what a run
    /// writes should fit where it ends up, whatever language the task or the user's Claude Code is in.
    /// </summary>
    private string InLanguage(string prompt)
    {
        var language = _config.Language.Trim();
        if (language.Length == 0 && _subjects.Length == 0) return prompt;
        var which = language.Length > 0
            ? language
            : "the language this repository is written in, which its newest commits show:\n\n"
              + string.Join('\n', _subjects.Select(subject => $"    {subject}")) + "\n\nIn that language";
        return prompt.TrimEnd() + $"""


            ## Language

            Write everything a person reads in {which}: questions and their choices, the plan,
            assumptions, findings, notes, and the pull request with its title.
            This holds against anything said about language above, against the language of the
            task, and against the language you are set to answer in. Two things stay as they are:
            commit messages, which follow the commit history of this repository, and code,
            identifiers, file names and quoted text.
            """.ReplaceLineEndings("\n") + "\n";
    }

    /// <summary>The full paths of the images that came with the task; empty without them.</summary>
    private IReadOnlyList<string> Images() => _store.Attachments(_state);

    /// <summary>
    /// The folders an agent may read outside the worktree without asking: that of the images that
    /// came with the task, where there are any. The review and mutation testing have the whole folder
    /// of the run instead, which holds it.
    /// </summary>
    /// <summary>The folder the implementer puts the pictures it looked at into, made where it is not there yet.</summary>
    private string PicturesDir() => Directory.CreateDirectory(Pictures.Dir(_store, _state.Id)).FullName;

    /// <summary>
    /// The pictures the implementer looked at since it last handed something back, each kept in the
    /// journal once, with what it shows; and once each, what was left out and why.
    /// </summary>
    private IReadOnlyList<KeptPicture> LookedAt()
    {
        var (kept, left) = Pictures.Read(_store, _state.Id);
        if (kept.Count == 0 && left.Count == 0) return [];
        var journal = _store.ReadJournal(_state.Id);
        var said = journal.Where(entry => entry.Kind == JournalKind.Note && entry.Ref is not null).Select(entry => entry.Ref!).ToHashSet(StringComparer.Ordinal);
        foreach (var reason in left.Where(reason => !said.Contains("picture-left:" + reason)))
            Journal(StageId.Implementation, JournalKind.Note, $"A picture was left out: {reason.TrimEnd('.')}.", "picture-left:" + reason);
        var fresh = kept.Where(picture => !said.Contains("picture:" + picture.Name)).ToList();
        foreach (var picture in fresh)
            Journal(StageId.Implementation, JournalKind.Note, $"{Texts.LookedAtPrefix}{picture.Name}: {picture.Caption}", "picture:" + picture.Name);
        return fresh;
    }

    /// <summary>What the agents may read outside the worktree: the folder of the attachments, once anything is in it, came it with the task or with a message.</summary>
    private string[] Readable() =>
        _store.AttachmentsDir(_state.Id) is var folder && Directory.Exists(folder) && Directory.EnumerateFiles(folder).Any() ? [folder] : [];

    private AgentRequest ReadOnly(string name, string modelKey, string prompt, string schema, string session, bool resume = false) => new()
    {
        Name = name,
        Prompt = InLanguage(prompt),
        WorkingDirectory = _state.WorktreePath,
        ExtraDirectories = Readable(),
        JsonSchema = schema,
        SessionId = session,
        Resume = resume,
        Tools = ReadOnlyTools,
        AllowedTools = AlwaysAllowed,
        Permission = Asking(name),
        Model = _config.ModelFor(modelKey),
        LogPath = _store.FilePath(_state.Id, Path.Combine("logs", name + ".jsonl")),
    };

    private string _implementationSummary = "";

    /// <summary>Whether the conversation of this run already says that approve all is on.</summary>
    private bool _approvedAllSaid;
    private IReadOnlyList<string> _howToTest = [];

    /// <summary>The first lines of a list and its last, which for git is the line that sums it up. A list can be far longer than it is worth.</summary>
    private static string Head(string text, int lines)
    {
        var all = text.Split('\n');
        return all.Length <= lines + 1
            ? text
            : string.Join('\n', all.Take(lines).Append($"… ({all.Length - lines - 1} more)").Append(all[^1]));
    }

    /// <param name="result">Which of the two results of the implementer this call returns: "implementation" or "fix".</param>
    private AgentRequest Writing(string name, string prompt, string result, string session, bool resume = false) => new()
    {
        Name = name,
        Prompt = InLanguage(
            prompt
            + $"\n\n## Where the result goes\n\nThe structured output has two objects, `implementation` and `fix`. "
            + $"Return what is described above as `{result}`, and leave the other one out."),
        WorkingDirectory = _state.WorktreePath,
        ExtraDirectories = [.. Readable(), PicturesDir()],
        JsonSchema = Schemas.Implementer,
        ResultProperty = result,
        SessionId = session,
        Resume = resume,
        // No permission mode is set here: which edits and commands run unasked is for the settings
        // of Claude Code to say, and what they leave open is asked of the user.
        Tools = _config.ImplementerTools.Count > 0 ? [.. _config.ImplementerTools] : null,
        AllowedTools = [.. AlwaysAllowed.Union(_config.ImplementerAllowedTools)],
        Permission = Asking(name),
        DeniedTools = [.. _config.ImplementerDeniedTools],
        Model = _config.ModelFor("implementation"),
        LogPath = _store.FilePath(_state.Id, Path.Combine("logs", "implementation.jsonl")),
    };

    /// <summary>Every agent has the user to ask, for what the settings of Claude Code do not let it do unasked.</summary>
    private Func<ToolCall, CancellationToken, Task<PermissionAnswer>> Asking(string agent) =>
        (call, ct) => PermitAsync(agent, call, ct);

    /// <summary>
    /// Asks the user whether the agent may do what it needs leave for. The stage waits meanwhile,
    /// as it does for every answer. What was refused is kept in the journal, with what the user said.
    /// </summary>
    private async Task<PermissionAnswer> PermitAsync(string agent, ToolCall call, CancellationToken ct)
    {
        // Where the user lets cid allow everything, nothing is a question. The conversation says so
        // once a run, and the log of the agent keeps each call.
        if (CidConfig.ApprovesAll(_store))
        {
            if (!_approvedAllSaid)
            {
                _approvedAllSaid = true;
                var at = _state.Stages.FirstOrDefault(s => s.Status == StageStatus.Running)?.Id ?? StageId.Implementation;
                Chat(at, ChatKind.Note, $"Approve all is on: what the agents ask leave for is allowed without asking you, from {call.Tool}: {call.Subject} on.");
                Publish();
            }

            return new PermissionAnswer(true);
        }

        // Where the user allowed changes of the worktree for the run, those are no question any more.
        var changesTheWorktree = PermissionQuestion.ChangesAFile(call.Tool) && InWorktree(call.Subject);
        if (changesTheWorktree && _state.EditsAllowed) return new PermissionAnswer(true);

        var stage = _state.Stages.FirstOrDefault(s => s.Status == StageStatus.Running) ?? _state.Stage(StageId.Implementation);
        var before = stage.Detail;
        var question = new PermissionQuestion(stage.Id, agent, call.Tool, call.Subject, call.Detail, changesTheWorktree);
        var answer = await AskAsync(stage.Id, AskKind.Permission, $"may it use {call.Tool}: {call.Subject}", () => _ui.AllowAsync(question, ct));
        stage.Detail = before;
        var forTheRun = answer is { Allowed: true, ForTheRun: true } && changesTheWorktree;
        if (forTheRun) _state.EditsAllowed = true;
        Publish();

        // A step of the run, not a decision: those are the user's answers to the plan, the review and publishing.
        Chat(
            stage.Id,
            ChatKind.Permission,
            answer.Allowed
                ? $"Allowed the {agent} agent to use {call.Tool}: {call.Subject}" + (forTheRun ? ", and to change files from now on without asking." : "")
                : $"Did not allow the {agent} agent to use {call.Tool}: {call.Subject}" + (answer.Reason.Trim() is { Length: > 0 } why ? $"\n\n{why}" : ""));

        if (forTheRun)
            Journal(stage.Id, JournalKind.Human, $"Allowed the {agent} agent to change the files of the worktree without asking, for the rest of the run.");

        if (!answer.Allowed)
        {
            var reason = answer.Reason.Trim();
            Journal(
                stage.Id,
                JournalKind.Human,
                $"Did not allow the {agent} agent to use {call.Tool}: {call.Subject}." + (reason.Length > 0 ? $" Said why: {reason}" : ""));
        }

        return answer;
    }

    /// <summary>The first paragraph of what an agent said, cut at a sentence where it runs long.</summary>
    private static string Opening(string text)
    {
        var paragraph = text.Trim().ReplaceLineEndings("\n").Split("\n\n")[0].ReplaceLineEndings(" ").Trim();
        if (paragraph.Length <= 300) return paragraph;
        var end = paragraph.LastIndexOf(". ", 300, StringComparison.Ordinal);
        return end > 80 ? paragraph[..(end + 1)] : paragraph[..300].TrimEnd() + " …";
    }

    /// <summary>Whether a file an agent names lies in the worktree of the run: those are named relative to it.</summary>
    private bool InWorktree(string file)
    {
        if (_state.WorktreePath.Length == 0) return false;
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_state.WorktreePath)) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.IsPathRooted(file) ? file : Path.Combine(root, file));
        return full.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    /// <summary>
    /// Takes the result of the call out of an output that has room for more than one. An output
    /// that holds only the other result is none; one that is the result itself is taken as it is.
    /// </summary>
    private static AgentResult Picked(AgentResult result, AgentRequest request)
    {
        if (request.ResultProperty is not { } property || result.Structured is not { ValueKind: JsonValueKind.Object } output) return result;
        if (output.TryGetProperty(property, out var picked) && picked.ValueKind == JsonValueKind.Object)
            return result with { Structured = picked.Clone() };

        var other = property == "fix" ? "implementation" : "fix";
        return output.TryGetProperty(other, out _) ? result with { Structured = null } : result;
    }

    private async Task<T> CallAsync<T>(StageId stage, AgentRequest request, CancellationToken ct) where T : class
    {
        // The analyst and the implementer read what the user writes while they work; the others
        // cannot act on it, and it waits for the next round of the implementer.
        request = request with
        {
            Said = words => Chat(stage, ChatKind.Said, words, request.Name),
            Inbox = request.Name is "analysis" or "implementation" or "fix" ? Inbox : null,
        };

        // Another run, or an agent of this one, found the limit of the plan reached: this one does not run
        // into it again. Nothing was asked of the agent yet, so the call is made as it was, once the limit
        // has started anew.
        // Two agents may begin side by side: one of them waits and says so, and the other goes on with it.
        await _limitGate.WaitAsync(ct);
        try
        {
            while (!_pastKnownLimit && _store.LoadUsage()?.ReachedAt(_time.GetUtcNow()) is { } known)
            {
                var pause = Pause(new UsageLimit(known.Name, known.ResetsAt));
                await WaitForLimitAsync(pause, ct);
                WentOn(pause);
            }
        }
        finally
        {
            _limitGate.Release();
        }

        var result = Picked(await _agent.RunAsync(request, line => Activity(stage, line), ct), request);
        AddCost(result.CostUsd);
        if (result.Limit is { } hit) throw new LimitReachedException(Known(hit));

        if (result is { Ok: true, Structured: null })
        {
            // The agent did its work and stopped without the result. Its session still has it.
            Activity(stage, "asking again for the result");
            var again = request with
            {
                Resume = true,
                Prompt = request.ResultProperty is { } property
                    ? $"You ended without the structured result. Return it now, as `{property}`; do no further work."
                    : "You ended without the structured result. Return it now; do no further work.",
            };
            result = Picked(await _agent.RunAsync(again, line => Activity(stage, line), ct), request);
            AddCost(result.CostUsd);
            if (result.Limit is { } refused) throw new LimitReachedException(Known(refused));
        }

        if (!result.Ok) throw new PipelineException($"The {request.Name} agent failed: {result.Error}");
        if (result.Structured is not { } json) throw new PipelineException($"The {request.Name} agent returned no result.");
        try
        {
            return json.Deserialize<T>(Json.Indented)
                ?? throw new PipelineException($"The {request.Name} agent returned an empty result.");
        }
        catch (JsonException e)
        {
            throw new PipelineException($"The result of the {request.Name} agent could not be read: {e.Message}");
        }
    }

    private readonly Lock _costs = new();
    private readonly SemaphoreSlim _limitGate = new(1, 1);

    /// <summary>What a call cost, added under a lock: two reviewers end side by side.</summary>
    private void AddCost(double cost)
    {
        lock (_costs) _state.CostUsd += cost;
    }

    // ---- State ------------------------------------------------------------------------------

    /// <summary>Notes how large the work on the branch is, for whoever shows the run.</summary>
    private async Task MeasureAsync(CancellationToken ct)
    {
        _state.Commits = int.TryParse(await _git.LineAsync(ct, "rev-list", "--count", $"{_state.BaseCommit}..HEAD"), out var commits) ? commits : 0;
        _state.HeadCommit = await _git.LineAsync(ct, "rev-parse", "--short", "HEAD");
        _state.FilesChanged = (await _git.RunAsync(ct, "diff", "--name-only", _state.BaseCommit, "HEAD"))
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Length;
    }

    /// <param name="resumed">
    /// The stage is taken up again where it stopped: it is the same round, and counts as one, unless
    /// it never began.
    /// </param>
    private void Begin(StageId id, string? detail = null, bool resumed = false)
    {
        var stage = _state.Stage(id);
        stage.Status = StageStatus.Running;
        stage.ActiveSince = DateTimeOffset.UtcNow;
        if (!resumed || stage.Round == 0) stage.Round++;
        stage.Detail = detail;
        stage.Asking = null;
        stage.Activity = [];
        _state.Status = RunStatus.Running;
        Publish();
    }

    private void End(StageId id, StageStatus status, string? detail = null)
    {
        var stage = _state.Stage(id);
        StopClock(stage);
        stage.Status = status;
        stage.Detail = detail;
        stage.Asking = null;
        Publish();
    }

    /// <summary>
    /// Hands the run to the user and takes it back. The clock of the stage does not run meanwhile, and
    /// the stage says what it waits for, so that it is asked again where the run is taken up meanwhile.
    /// </summary>
    private async Task<T> AskAsync<T>(StageId id, AskKind kind, string detail, Func<Task<T>> ask)
    {
        var stage = _state.Stage(id);
        StopClock(stage);
        stage.Status = StageStatus.Waiting;
        stage.Asking = kind;
        stage.Detail = detail;
        _state.Status = RunStatus.Waiting;
        Publish();

        var answer = await ask();

        TakeBack(stage);
        return answer;
    }

    private void TakeBack(StageState stage)
    {
        stage.Status = StageStatus.Running;
        stage.ActiveSince = DateTimeOffset.UtcNow;
        stage.Detail = null;
        stage.Asking = null;
        _state.Status = RunStatus.Running;
        Publish();
    }

    /// <summary>
    /// Asks like <see cref="AskAsync"/>, unless the user writes to the run instead: then the question is
    /// taken back, and null says that what they wrote comes first.
    /// </summary>
    private async Task<T?> AskOrHearAsync<T>(StageId id, AskKind kind, string detail, Func<CancellationToken, Task<T>> ask, CancellationToken ct) where T : struct
    {
        using var heard = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var question = AskAsync(id, kind, detail, () => ask(heard.Token));
        if (await Task.WhenAny(question, Inbox.Arrival) == question) return await question;

        heard.Cancel();
        try
        {
            // The user may have answered in the same moment; then the answer holds.
            return await question;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TakeBack(_state.Stage(id));
            return null;
        }
    }

    private void Stop(RunStatus status, string? error)
    {
        foreach (var stage in _state.Stages.Where(s => s.Status is StageStatus.Running or StageStatus.Waiting))
        {
            StopClock(stage);
            stage.Status = StageStatus.Failed;
            stage.Detail = status == RunStatus.Aborted ? "aborted" : error;
        }

        _state.Status = status;
        _state.Error = error;
        _state.Limit = null;
    }

    private static void StopClock(StageState stage)
    {
        if (stage.ActiveSince is not { } since) return;
        stage.Seconds += (DateTimeOffset.UtcNow - since).TotalSeconds;
        stage.ActiveSince = null;
    }

    private void Activity(StageId id, string line)
    {
        var stage = _state.Stage(id);
        stage.Activity = [.. stage.Activity.TakeLast(7), line];
        Publish(throttled: true);
    }

    private void Publish(bool throttled = false)
    {
        var now = DateTimeOffset.UtcNow;
        if (!throttled || now - _lastSave > TimeSpan.FromSeconds(1))
        {
            _store.Save(_state);
            _lastSave = now;
        }

        Changed?.Invoke(_state);
    }

    private void Journal(StageId stage, JournalKind kind, string text, string? reference = null)
    {
        if (text.Trim().Length == 0) return;
        _store.AppendJournal(
            _state.Id,
            new JournalEntry { Time = DateTimeOffset.Now, Stage = stage, Kind = kind, Text = text.Trim(), Ref = reference });
    }

    private void JournalAll(StageId stage, JournalKind kind, IEnumerable<string> texts)
    {
        foreach (var text in texts) Journal(stage, kind, text);
    }

    private void Chat(StageId stage, ChatKind kind, string text, string? agent = null, List<string>? options = null, DateTimeOffset? time = null, IReadOnlyList<string>? images = null)
    {
        if (text.Trim().Length == 0) return;

        // What the implementer hands back comes with the pictures it looked at since it last did.
        var pictures = kind == ChatKind.Result && agent is "implementation" or "fix" ? LookedAt() : [];
        _store.AppendChat(
            _state.Id,
            new ChatEntry
            {
                Time = time ?? DateTimeOffset.Now, Stage = stage, Kind = kind, Agent = agent, Text = text.Trim(), Options = options,
                Images = pictures.Count > 0 ? [.. pictures.Select(picture => picture.Path)] : images is { Count: > 0 } ? [.. images] : null,
                Captions = pictures.Count > 0 ? [.. pictures.Select(picture => picture.Caption)] : null,
            });
        Publish(throttled: kind == ChatKind.Said);
    }

    /// <summary>A question of an agent and the user's answer, written once it is answered: while it waits, the question is a prompt.</summary>
    private void Asked(StageId stage, string agent, AnalysisQuestion question, string answer, DateTimeOffset asked)
    {
        var text = question.Why.Trim().Length > 0 ? $"{question.Question.Trim()}\n\n{question.Why.Trim()}" : question.Question;
        Chat(stage, ChatKind.Question, text, agent, question.Options.Count > 0 ? [.. question.Options] : null, asked);
        Chat(stage, ChatKind.You, answer);
    }

    /// <summary>What the implementation said of itself, for the report of a run taken up again after its end.</summary>
    private void LoadImplementation()
    {
        var path = _store.FilePath(_state.Id, "implementation.json");
        if (File.Exists(path))
        {
            try
            {
                if (JsonSerializer.Deserialize<ImplementationResult>(RunStore.ReadShared(path), Json.Indented) is { } result)
                {
                    _implementationSummary = result.Summary.Trim();
                    _howToTest = result.HowToTest;
                }
            }
            catch (JsonException)
            {
                // The report then goes by the journal and the commits alone.
            }
        }

        _requests = CountRequests();
    }

    /// <summary>How many requests of the user the journal has an id for, U1, U2 and so on.</summary>
    private int CountRequests() =>
        _store.ReadJournal(_state.Id)
            .Select(entry => entry.Ref)
            .Where(Texts.IsRequest)
            .Distinct()
            .Count();

    /// <summary>The faults of this run as they were first judged, for a run taken up again after its mutation testing.</summary>
    private void LoadMutants()
    {
        _measured = _config.Mutation.Trim().ToLowerInvariant() == MutationMode.Measured;
        _mutants = ReadJson<List<Mutant>>("mutation.json") ?? [];
        var head = _store.FilePath(_state.Id, "mutation.head");
        _mutatedAt = File.Exists(head) ? RunStore.ReadShared(head).Trim() : "";
    }

    /// <summary>What the user answered the analyst, from the journal: for a run taken up again in its analysis.</summary>
    private List<(string Question, string Answer)> Clarifications()
    {
        var clarifications = new List<(string, string)>();
        string? question = null;
        foreach (var entry in _store.ReadJournal(_state.Id).Where(entry => entry.Stage == StageId.Analysis))
        {
            if (entry.Kind == JournalKind.Question)
            {
                question = entry.Text;
            }
            else if (entry.Kind == JournalKind.Answer && question is not null)
            {
                clarifications.Add((question, entry.Text));
                question = null;
            }
        }

        return clarifications;
    }

    /// <summary>A file of the run as it was written; null where it is not there or cannot be read.</summary>
    private T? ReadJson<T>(string name) where T : class
    {
        var path = _store.FilePath(_state.Id, name);
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(RunStore.ReadShared(path), Json.Indented) : null;
        }
        catch (Exception e) when (e is JsonException or IOException)
        {
            return null;
        }
    }

    /// <summary>The requirements as agreed; for a run that got no further than its task, the task.</summary>
    private string ReadRequirements()
    {
        var path = _store.FilePath(_state.Id, "requirements.md");
        return File.Exists(path) ? RunStore.ReadShared(path) : _state.Task + Texts.Images(Images());
    }

    private async Task<string[]> SubjectsAsync(CancellationToken ct) =>
        (await _git.RunAsync(ct, "log", "-8", "--format=%s", _state.BaseCommit))
        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static string Message(string proposed, string fallback) =>
        proposed.Trim().Length > 0 ? proposed.Trim() : fallback;

    private static string Count(int count, string noun) => count == 1 ? $"1 {noun}" : $"{count} {noun}s";

    /// <summary>A short name for the branch and the folder of a run, from the first words of the task.</summary>
    public static string Slug(string task)
    {
        var slug = new StringBuilder();
        var cutShort = false;
        foreach (var raw in task.Trim().ToLowerInvariant())
        {
            if (slug.Length >= 32)
            {
                cutShort = true;
                break;
            }

            var replacement = raw switch
            {
                'ä' => "ae",
                'ö' => "oe",
                'ü' => "ue",
                'ß' => "ss",
                >= 'a' and <= 'z' or >= '0' and <= '9' => raw.ToString(),
                _ => "-",
            };
            if (replacement == "-" && (slug.Length == 0 || slug[^1] == '-')) continue;
            slug.Append(replacement);
        }

        // Cut short in the middle of a word: end at the word before it.
        var result = slug.ToString();
        if (cutShort && !result.EndsWith('-') && result.LastIndexOf('-') is > 12 and var cut) result = result[..cut];
        result = result.Trim('-');
        return result.Length == 0 ? "task" : result;
    }
}

public static class Worktrees
{
    /// <summary>Gives a run its worktree back, on its branch as it was left, for work after its end.</summary>
    public static async Task RestoreAsync(RunState state, CancellationToken ct)
    {
        if (Directory.Exists(state.WorktreePath)) return;
        var git = new Git(state.RepoPath);
        await git.RunAsync(ct, "worktree", "prune");
        await git.RunAsync(ct, "worktree", "add", state.WorktreePath, state.Branch);
    }

    /// <summary>Removes the worktree of a run. Its branch and its record stay.</summary>
    public static async Task<bool> RemoveAsync(RunState state, CancellationToken ct)
    {
        if (!Directory.Exists(state.WorktreePath)) return false;
        try
        {
            await new Git(state.RepoPath).RunAsync(ct, "worktree", "remove", "--force", state.WorktreePath);
            return true;
        }
        catch (PipelineException)
        {
            return false;
        }
    }
}
