using ConsiderItDone.Core;
using ConsiderItDone.Meerkat.ViewModels;

namespace ConsiderItDone.Meerkat;

/// <summary>
/// Works the runs that were started in Meerkat, inside Meerkat: the pipeline on background threads,
/// and the points where a run needs its user as prompts the page shows. Everything public is
/// called on the UI thread, and everything it raises is raised there.
/// </summary>
/// <param name="gh">Runs gh for the pull requests of the runs; gh as it is installed where none is given.</param>
public sealed class RunHost(RunStore store, Func<CidConfig, IAgentRunner> agents, Action<Action> post, GhRunner? gh = null)
{
    private readonly Dictionary<string, Hosted> _runs = [];

    /// <summary>Raised when a run of this host changed, or what it asks of the user.</summary>
    public event Action? Changed;

    public IEnumerable<RunState> States => _runs.Values.Select(run => run.State);

    public bool IsHosted(string id) => _runs.ContainsKey(id);

    /// <summary>What the run asks of the user right now, or null.</summary>
    public object? PromptOf(string id) => _runs.TryGetValue(id, out var run) ? run.Prompt : null;

    public bool AnyActive => _runs.Values.Any(run => !run.Work.IsCompleted);

    /// <param name="images">Images that come with the task, such as mockups; the run keeps copies of them.</param>
    public async Task<RunState> StartAsync(string repository, string task, IReadOnlyList<string>? images = null)
    {
        // Setting a run up reads the repository and adds a worktree; neither belongs on the UI thread.
        var (config, state) = await Task.Run(async () =>
        {
            // An image gone since it was attached is said before the remote is asked.
            Attachments.Check(images ?? []);
            var loaded = CidConfig.Load(store, repository);

            // From the newest state of the main branch where there is one: a run started here is not
            // tied to whatever the checkout happens to stand on.
            var points = await StartPoints.FindAsync(repository, loaded, CancellationToken.None);
            var from = points.Remote ?? points.Here;
            return (loaded, await Pipeline.CreateRunAsync(store, loaded, repository, task, CancellationToken.None, from, images));
        });

        var (pipeline, hosted) = Host(config, state);
        hosted.Work = Task.Run(() => pipeline.RunAsync(hosted.Cancel.Token));
        Changed?.Invoke();
        return state;
    }

    /// <summary>
    /// Tells a run this Meerkat works what the user wrote: the agent at work reads it at its next
    /// step, or a question it waits on gives way to it.
    /// </summary>
    public bool Say(string id, string text)
    {
        if (!_runs.TryGetValue(id, out var run) || run.Work.IsCompleted) return false;
        run.Pipeline!.Say(text);
        return true;
    }

    /// <summary>
    /// Takes a run that is done up again with what the user wrote: the implementer does it, and the
    /// review, the report and the pull request follow where it changed something.
    /// </summary>
    public async Task<RunState> ContinueAsync(RunState done, string text)
    {
        var (config, state) = await Task.Run(() =>
        {
            var loaded = CidConfig.Load(store, done.RepoPath);
            return (loaded, store.Load(done.Id) ?? done);
        });
        if (state.Status != RunStatus.Done) throw new InvalidOperationException("Only a run that is done can be taken up again.");

        var (pipeline, hosted) = Host(config, state);
        pipeline.Say(text);
        hosted.Work = Task.Run(() => pipeline.ContinueAsync(hosted.Cancel.Token));
        Changed?.Invoke();
        return state;
    }

    /// <summary>
    /// Takes a run up again where it stopped: one that was interrupted, as by the end of Meerkat,
    /// or one that failed. It goes on here, whichever surface worked it before.
    /// </summary>
    /// <exception cref="InvalidOperationException">The run is done, aborted, or at work.</exception>
    public async Task<RunState> ResumeAsync(RunState run)
    {
        var (config, state) = await Task.Run(() =>
        {
            var loaded = CidConfig.Load(store, run.RepoPath);
            return (loaded, store.Load(run.Id) ?? run);
        });
        if (!state.CanResume || (_runs.TryGetValue(state.Id, out var hosted) && !hosted.Work.IsCompleted))
            throw new InvalidOperationException("Only a run that was interrupted or failed can be resumed.");

        var (pipeline, resumed) = Host(config, state);
        resumed.Work = Task.Run(() => pipeline.ResumeAsync(resumed.Cancel.Token));
        Changed?.Invoke();
        return state;
    }

    /// <summary>
    /// Brings the open pull request of a run that is done up to date with the branch it goes to, here:
    /// what was merged there since is merged into it, the implementer resolves the conflicts, and the
    /// pull request gets the new commits.
    /// </summary>
    /// <exception cref="PipelineException">The pull request was merged or closed, or the run has none; the run stays as it was.</exception>
    /// <exception cref="InvalidOperationException">The run is at work.</exception>
    public async Task<RunState> UpdateAsync(RunState done)
    {
        var (config, state) = await Task.Run(async () =>
        {
            var loaded = CidConfig.Load(store, done.RepoPath);
            var current = store.Load(done.Id) ?? done;

            // What stands in the way is said before the run is shown at work.
            await Pipeline.CheckUpdateAsync(current, CancellationToken.None, gh);
            return (loaded, current);
        });
        if (_runs.TryGetValue(state.Id, out var hosted) && !hosted.Work.IsCompleted)
            throw new InvalidOperationException("This run is at work.");

        var (pipeline, updating) = Host(config, state);
        updating.Work = Task.Run(() => pipeline.UpdateAsync(updating.Cancel.Token));
        Changed?.Invoke();
        return state;
    }

    private (Pipeline Pipeline, Hosted Hosted) Host(CidConfig config, RunState state)
    {
        var pipeline = new Pipeline(store, config, agents(config), new Interaction(this, state.Id, post), state, gh: gh);
        pipeline.Changed += _ => post(() => Changed?.Invoke());
        var hosted = new Hosted(state, new CancellationTokenSource()) { Pipeline = pipeline };
        _runs[state.Id] = hosted;
        return (pipeline, hosted);
    }

    /// <summary>
    /// Aborts a run: one at work here is cancelled, and one that was interrupted, which nothing
    /// works on, is ended for good.
    /// </summary>
    public void Abort(string id)
    {
        if (_runs.TryGetValue(id, out var run) && !run.Work.IsCompleted)
        {
            run.Cancel.Cancel();
            return;
        }

        _ = AbandonAsync(id, run?.State);
    }

    private async Task AbandonAsync(string id, RunState? known)
    {
        var state = await Task.Run(() =>
        {
            var loaded = store.Load(id) ?? known;
            if (loaded is null || !loaded.IsInterrupted()) return null;
            Pipeline.Abandon(store, loaded);
            return loaded;
        });
        if (state is null) return;

        // Known first hand from here on: the list does not wait for the next look at the disk.
        _runs[id] = new Hosted(state, new CancellationTokenSource());
        Changed?.Invoke();
    }

    /// <summary>
    /// Interrupts every run that is still at work: a run cannot outlive the process that works it,
    /// but it can be resumed where it stopped once Meerkat runs again.
    /// </summary>
    public async Task StopAsync()
    {
        foreach (var run in _runs.Values)
        {
            run.Pipeline?.Interrupt();
            run.Cancel.Cancel();
        }

        await Task.WhenAny(Task.WhenAll(_runs.Values.Select(run => run.Work)), Task.Delay(TimeSpan.FromSeconds(3)));
    }

    /// <summary>Who asks a question of the run: the implementer once the analysis is behind it.</summary>
    private string Asker(string id) =>
        _runs.TryGetValue(id, out var run) && run.State.Current.Id != StageId.Analysis ? "implementer" : "analyst";

    private void SetPrompt(string id, object? prompt)
    {
        if (!_runs.TryGetValue(id, out var run)) return;
        run.Prompt = prompt;
        Changed?.Invoke();
    }

    private sealed class Hosted(RunState state, CancellationTokenSource cancel)
    {
        public RunState State { get; } = state;
        public CancellationTokenSource Cancel { get; } = cancel;
        public Task Work { get; set; } = Task.CompletedTask;
        public object? Prompt { get; set; }
        public Pipeline? Pipeline { get; init; }
    }

    /// <summary>Answers for one run by showing a prompt and waiting until the user has dealt with it.</summary>
    private sealed class Interaction(RunHost host, string id, Action<Action> post) : IRunInteraction
    {
        public Task<IReadOnlyList<string>> AnswerQuestionsAsync(IReadOnlyList<AnalysisQuestion> questions, CancellationToken ct) =>
            Ask<IReadOnlyList<string>>(answer => new QuestionsPrompt(questions, answer, host.Asker(id)), ct);

        public Task<PlanDecision> ReviewPlanAsync(AnalysisResult analysis, CancellationToken ct) =>
            Ask<PlanDecision>(answer => new PlanPrompt(analysis, answer), ct);

        public Task<EscalationChoice> ResolveEscalationAsync(IReadOnlyList<Finding> open, int rounds, CancellationToken ct) =>
            Ask<EscalationChoice>(answer => new EscalationPrompt(open, rounds, answer), ct);

        public Task<PublishChoice> ConfirmPublishAsync(PrDraft draft, CancellationToken ct) =>
            Ask<PublishChoice>(answer => new PublishPrompt(draft, answer), ct);

        public Task<PermissionAnswer> AllowAsync(PermissionQuestion question, CancellationToken ct) =>
            Ask<PermissionAnswer>(answer => new PermissionPrompt(question, answer), ct);

        private async Task<T> Ask<T>(Func<Action<T>, object> prompt, CancellationToken ct)
        {
            var answer = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            await using var aborted = ct.Register(() => answer.TrySetCanceled(ct));
            post(() => host.SetPrompt(id, prompt(value => answer.TrySetResult(value))));
            try
            {
                return await answer.Task;
            }
            finally
            {
                post(() => host.SetPrompt(id, null));
            }
        }
    }
}
