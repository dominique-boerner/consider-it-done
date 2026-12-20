namespace ConsiderItDone.Core;

/// <summary>Pushes the branch of a run and opens its pull request. Only ever called on the user's word.</summary>
public static class Publisher
{
    /// <summary>
    /// Publishes a run that was kept local when it ended, and writes down that it happened. A run
    /// of a task of the queue tells the queue the pull request it has now.
    /// </summary>
    /// <param name="queue">The queue to tell; the one the task came from where none is given.</param>
    /// <param name="forges">The tools that speak to the host; those installed where none are given.</param>
    /// <returns>The address of the pull request, and what the run wrote of telling the queue, null where it told it nothing.</returns>
    public static async Task<(string Url, string? QueueTold)> PublishLaterAsync(
        RunStore store, CidConfig config, RunState state, Action<string> onActivity, CancellationToken ct, QueueClient? queue = null,
        Forges? forges = null)
    {
        var url = await PublishAsync(store, config, state, onActivity, ct, forges);
        return (url, await PublishedAsync(store, config, state, url, queue));
    }

    /// <summary>
    /// Writes down that a run kept local when it ended was published with the pull request given;
    /// a run of a task of the queue tells the queue.
    /// </summary>
    /// <param name="queue">The queue to tell; the one the task came from where none is given.</param>
    /// <returns>What the run wrote of telling the queue; null where it told it nothing.</returns>
    public static async Task<string?> PublishedAsync(RunStore store, CidConfig config, RunState state, string prUrl, QueueClient? queue = null)
    {
        state.PrUrl = prUrl;
        var stage = state.Stage(StageId.Publish);
        stage.Status = StageStatus.Done;
        stage.Detail = state.PrUrl;
        store.Save(state);
        store.AppendJournal(state.Id, new JournalEntry
        {
            Time = DateTimeOffset.Now,
            Stage = StageId.Publish,
            Kind = JournalKind.Human,
            Text = $"{Texts.PushedAndOpened}{state.PrUrl}.",
        });
        return await QueueReport.TellAsync(store, config, state, queue);
    }

    /// <param name="forges">The tools that speak to the host; those installed where none are given.</param>
    /// <returns>The address of the pull request.</returns>
    public static async Task<string> PublishAsync(
        RunStore store, CidConfig config, RunState state, Action<string> onActivity, CancellationToken ct, Forges? forges = null)
    {
        var bodyPath = store.FilePath(state.Id, "pr.md");
        if (state.PrTitle is null || !File.Exists(bodyPath))
            throw new PipelineException("This run has no pull request text yet.");

        var directory = Directory.Exists(state.WorktreePath) ? state.WorktreePath : state.RepoPath;
        var git = new Git(directory);

        // Where the request cannot be opened for what the configuration says, that is said before anything is pushed.
        var forge = await (forges ?? Forges.Installed).OfRepositoryAsync(directory, config, ct);

        onActivity($"git push {config.Remote} {state.Branch}");
        await git.RunAsync(ct, "push", "-u", config.Remote, state.Branch);
        bodyPath = await WithPicturesAsync(store, config, state, git, bodyPath, onActivity, ct);

        var onRemote = state.BaseBranch.Length > 0
            && (await git.LineAsync(ct, "ls-remote", "--heads", config.Remote, state.BaseBranch)).Length > 0;
        var url = await forge.CreateAsync(state.Branch, onRemote ? state.BaseBranch : null, state.PrTitle, bodyPath, directory, onActivity, ct);

        // The request is open: its address is not lost to a run that is stopped while its worktree goes.
        await Worktrees.RemoveAsync(state, CancellationToken.None);
        return url;
    }

    /// <summary>
    /// The text of the pull request with the pictures shown in it, where the remote is on GitHub and
    /// they could be pushed; else the text as the report wrote it, which names them. A push that
    /// fails does not stop the pull request: it is said, and the pictures stay named.
    /// </summary>
    /// <returns>The file that holds the text to send.</returns>
    private static async Task<string> WithPicturesAsync(
        RunStore store, CidConfig config, RunState state, Git git, string bodyPath, Action<string> onActivity, CancellationToken ct)
    {
        var (pictures, _) = Pictures.Read(store, state.Id);
        var body = await File.ReadAllTextAsync(bodyPath, ct);

        // A text written before the pictures were folded names them under a heading of their own; they are shown there too.
        var named = new[] { Pictures.Section(pictures), Pictures.Unfolded(pictures) }
            .FirstOrDefault(section => section.Length > 0 && body.Contains(section, StringComparison.Ordinal)) ?? "";
        if (!config.PrPictures || named.Length == 0) return bodyPath;
        try
        {
            if (await Pictures.GitHubRepositoryAsync(git, config.Remote, ct) is not { } repository) return bodyPath;
            onActivity($"git push {config.Remote} {Pictures.Branch}");
            var addresses = await Pictures.PushAsync(git, config.Remote, repository, state.Id, pictures, ct);
            var sent = store.FilePath(state.Id, "pr-sent.md");
            await File.WriteAllTextAsync(sent, body.Replace(named, Pictures.Section(pictures, addresses), StringComparison.Ordinal), ct);
            return sent;
        }
        catch (PipelineException e)
        {
            onActivity(e.Message);
            return bodyPath;
        }
    }

    /// <summary>
    /// Pushes what a run added to a pull request that is open already, and gives the pull request
    /// the text written for it now. The user opened it; what they asked for since belongs in it.
    /// </summary>
    /// <param name="forges">The tools that speak to the host; those installed where none are given.</param>
    public static async Task UpdateAsync(
        RunStore store, CidConfig config, RunState state, Action<string> onActivity, CancellationToken ct, Forges? forges = null)
    {
        var bodyPath = store.FilePath(state.Id, "pr.md");
        var directory = Directory.Exists(state.WorktreePath) ? state.WorktreePath : state.RepoPath;
        var git = new Git(directory);

        onActivity($"git push {config.Remote} {state.Branch}");
        await git.RunAsync(ct, "push", config.Remote, state.Branch);

        if (state.PrUrl is null || state.PrTitle is null || !File.Exists(bodyPath)) return;
        bodyPath = await WithPicturesAsync(store, config, state, git, bodyPath, onActivity, ct);
        await (forges ?? Forges.Installed).OfUrl(state.PrUrl).UpdateAsync(state.PrUrl, state.PrTitle, bodyPath, directory, onActivity, ct);
    }
}
