using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ConsiderItDone.Core;

namespace ConsiderItDone.Tests;

/// <summary>Runs of a task of the queue, and the address of a repository.</summary>
public sealed class PipelineQueueTests : PipelineTestBase
{
    [Fact]
    public async Task A_run_of_a_task_of_the_queue_that_is_done_tells_the_queue_with_its_pull_request_where_it_has_one()
    {
        var queue = new FakeQueue();
        var agent = new FakeAgent { PassesAtOnce = true, DoesWhatIsAsked = false };
        var state = await QueuedAsync();

        // Kept local: done, without a pull request.
        var pipeline = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state, queue: Client(queue));
        await pipeline.RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        var told = Assert.Single(queue.Told);
        Assert.Equal(
            ("POST", "/tasks/t1/done", "Alex", state.Id, (string?)null),
            (told.Method, told.Path, Text(told.Body, "by"), Text(told.Body, "run_id"), Text(told.Body, "pr_url")));
        Assert.Contains(_store.ReadChat(state.Id), entry => entry is { Kind: ChatKind.Note, Text: "Told the queue that SHOP-1 is done." });
        Assert.Equal("Told the queue that SHOP-1 is done.", pipeline.QueueTold);
        Assert.Equal(state.Queue!.TaskId, _store.Load(state.Id)!.Queue!.TaskId);

        // As after a pull request, a question after the end: done again, now with the pull request.
        await Worktrees.RemoveAsync(state, _ct);
        state.PrUrl = "https://example.invalid/pull/1";
        _store.Save(state);
        var again = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state, queue: Client(queue));
        again.Say("Are empty lines trimmed?");
        await again.ContinueAsync(_ct);

        Assert.Equal(2, queue.Told.Count);
        Assert.Equal(("/tasks/t1/done", "https://example.invalid/pull/1"), (queue.Told[1].Path, Text(queue.Told[1].Body, "pr_url")));
        Assert.Contains(_store.ReadChat(state.Id), entry => entry.Text == "Told the queue that SHOP-1 is done, with https://example.invalid/pull/1.");

        // A run that did not come from the queue tells it nothing.
        var other = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a farewell", _ct);
        var untold = new Pipeline(_store, new CidConfig(), new FakeAgent(), new ScriptedUser(), other, queue: Client(queue));
        await untold.RunAsync(_ct);
        Assert.Equal(2, queue.Told.Count);
        Assert.Null(untold.QueueTold);
    }

    [Fact]
    public async Task A_run_of_a_task_of_the_queue_that_is_aborted_gives_it_back_and_one_that_failed_or_was_interrupted_keeps_it()
    {
        var queue = new FakeQueue();

        var aborted = await QueuedAsync();
        await new Pipeline(_store, new CidConfig(), new FakeAgent(), new ScriptedUser { Plan = new PlanDecision(PlanChoice.Abort) }, aborted, queue: Client(queue))
            .RunAsync(_ct);

        Assert.Equal(RunStatus.Aborted, aborted.Status);
        var told = Assert.Single(queue.Told);
        Assert.Equal(("POST", "/tasks/t1/release", "Alex"), (told.Method, told.Path, Text(told.Body, "by")));
        Assert.Contains(_store.ReadChat(aborted.Id), entry => entry.Text == "Gave SHOP-1 back to the queue, for anyone to take.");

        // Failed or interrupted, it can be taken up again: the task stays with whoever took it.
        var failed = await QueuedAsync();
        await new Pipeline(_store, new CidConfig(), new FakeAgent { FailOn = "implementation" }, new ScriptedUser(), failed, queue: Client(queue)).RunAsync(_ct);
        Assert.Equal(RunStatus.Failed, failed.Status);

        var agent = new FakeAgent();
        var interrupted = await QueuedAsync();
        using var cancel = new CancellationTokenSource();
        var pipeline = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), interrupted, queue: Client(queue));
        agent.During = request =>
        {
            if (request.Name == "implementation") throw Killed(pipeline, cancel);
        };
        await pipeline.RunAsync(cancel.Token);
        Assert.Equal(RunStatus.Interrupted, interrupted.Status);

        Assert.Single(queue.Told);
    }

    [Fact]
    public async Task A_run_of_a_task_of_the_queue_published_after_its_end_tells_the_queue_its_pull_request()
    {
        var queue = new FakeQueue();
        var state = await QueuedAsync();
        state.Status = RunStatus.Done;
        _store.Save(state);

        // Kept local at its end, and pushed later from the list of runs or with cid publish.
        var said = await Publisher.PublishedAsync(_store, new CidConfig(), state, "https://example.invalid/pull/2", Client(queue));

        Assert.Equal("Told the queue that SHOP-1 is done, with https://example.invalid/pull/2.", said);
        var told = Assert.Single(queue.Told);
        Assert.Equal(("/tasks/t1/done", "Alex", "https://example.invalid/pull/2"), (told.Path, Text(told.Body, "by"), Text(told.Body, "pr_url")));
        Assert.Contains(_store.ReadChat(state.Id), entry => entry.Text == "Told the queue that SHOP-1 is done, with https://example.invalid/pull/2.");
        var saved = _store.Load(state.Id)!;
        Assert.Equal(("https://example.invalid/pull/2", StageStatus.Done), (saved.PrUrl, saved.Stage(StageId.Publish).Status));
        Assert.Contains(_store.ReadJournal(state.Id), entry => entry.Text == "Pushed and opened https://example.invalid/pull/2.");
    }

    [Fact]
    public async Task A_run_whose_task_was_given_back_by_hand_meanwhile_leaves_the_queue_as_it_is()
    {
        // Given back by hand while the run was interrupted, and taken by Kim since; the run of Alex is then done.
        var kim = new FakeQueue { Meanwhile = new QueueTask { Id = "t1", Key = "SHOP-1", Status = QueueTaskStatus.Taken, TakenBy = "Kim" } };
        var taken = await QueuedAsync();
        var pipeline = new Pipeline(_store, new CidConfig(), new FakeAgent(), new ScriptedUser(), taken, queue: Client(kim));
        await pipeline.RunAsync(_ct);

        Assert.Equal(RunStatus.Done, taken.Status);
        Assert.Equal(("/tasks/t1/done", "Alex"), (Assert.Single(kim.Told).Path, Text(kim.Told[0].Body, "by")));
        Assert.Contains(_store.ReadChat(taken.Id), entry => entry is { Kind: ChatKind.Note, Text: "Kim has SHOP-1 now; the queue was left as it is." });

        // At a terminal, where nobody reads the conversation, the journal says it, and so does the end of the run.
        Assert.Contains(_store.ReadJournal(taken.Id), entry => entry is { Kind: JournalKind.Note, Text: "Kim has SHOP-1 now; the queue was left as it is." });
        Assert.Equal("Kim has SHOP-1 now; the queue was left as it is.", pipeline.QueueTold);

        // Given back and not taken since: it stays open for anyone.
        var open = new FakeQueue { Meanwhile = new QueueTask { Id = "t1", Key = "SHOP-1", Status = QueueTaskStatus.Open } };
        var given = await QueuedAsync();
        await new Pipeline(_store, new CidConfig(), new FakeAgent(), new ScriptedUser(), given, queue: Client(open)).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, given.Status);
        Assert.Contains(_store.ReadChat(given.Id), entry => entry.Text == "SHOP-1 was given back to the queue meanwhile; the queue was left as it is.");
        Assert.Contains(_store.ReadJournal(given.Id), entry => entry is { Kind: JournalKind.Note, Text: "SHOP-1 was given back to the queue meanwhile; the queue was left as it is." });
        Assert.DoesNotContain(_store.ReadJournal(given.Id), entry => entry.Text.StartsWith("The queue could not be told", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_run_whose_task_was_removed_from_the_queue_meanwhile_ends_as_it_ended_and_says_so()
    {
        const string gone = "SHOP-1 is no longer in the queue: it was removed meanwhile. The queue was left as it is.";

        // Removed by force while the run of Alex worked it; the run is then done, with its pull request.
        var queue = new FakeQueue { Gone = true };
        var done = await QueuedAsync();
        var pipeline = new Pipeline(_store, new CidConfig(), new FakeAgent(), new ScriptedUser(), done, queue: Client(queue));
        await pipeline.RunAsync(_ct);

        Assert.Equal((RunStatus.Done, (string?)null), (done.Status, done.Error));
        Assert.Equal(RunStatus.Done, _store.Load(done.Id)!.Status);
        Assert.Equal(("POST", "/tasks/t1/done"), (Assert.Single(queue.Told).Method, queue.Told[0].Path));
        Assert.Contains(_store.ReadChat(done.Id), entry => entry is { Kind: ChatKind.Note, Text: gone });
        Assert.Contains(_store.ReadJournal(done.Id), entry => entry is { Kind: JournalKind.Note, Text: gone });
        Assert.Equal(gone, pipeline.QueueTold);
        Assert.DoesNotContain(_store.ReadJournal(done.Id), entry => entry.Text.StartsWith("The queue could not be told", StringComparison.Ordinal));

        // Aborted, it has nothing left to give back, and stays aborted.
        var removed = new FakeQueue { Gone = true };
        var aborted = await QueuedAsync();
        var stopped = new Pipeline(
            _store, new CidConfig(), new FakeAgent(), new ScriptedUser { Plan = new PlanDecision(PlanChoice.Abort) }, aborted, queue: Client(removed));
        await stopped.RunAsync(_ct);

        Assert.Equal(RunStatus.Aborted, aborted.Status);
        Assert.Equal(RunStatus.Aborted, _store.Load(aborted.Id)!.Status);
        Assert.Equal("/tasks/t1/release", Assert.Single(removed.Told).Path);
        Assert.Contains(_store.ReadChat(aborted.Id), entry => entry is { Kind: ChatKind.Note, Text: gone });
        Assert.Contains(_store.ReadJournal(aborted.Id), entry => entry is { Kind: JournalKind.Note, Text: gone });
        Assert.Equal(gone, stopped.QueueTold);
        Assert.DoesNotContain(_store.ReadJournal(aborted.Id), entry => entry.Text.StartsWith("The queue could not be told", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_queue_that_cannot_be_reached_leaves_the_run_done_and_says_so_in_the_journal()
    {
        var state = await QueuedAsync();

        var pipeline = new Pipeline(_store, new CidConfig(), new FakeAgent(), new ScriptedUser(), state, queue: Client(new FakeQueue { Unreachable = true }));
        await pipeline.RunAsync(_ct);

        Assert.Equal((RunStatus.Done, (string?)null), (state.Status, state.Error));
        Assert.Equal(RunStatus.Done, _store.Load(state.Id)!.Status);
        var note = Assert.Single(_store.ReadJournal(state.Id), entry => entry.Text.StartsWith("The queue could not be told", StringComparison.Ordinal));
        Assert.Equal(JournalKind.Note, note.Kind);
        Assert.Contains("cannot be reached: No such host is known.", note.Text);
        Assert.Contains(_store.ReadChat(state.Id), entry => entry is { Kind: ChatKind.Note } && entry.Text == note.Text);
        Assert.Equal(note.Text, pipeline.QueueTold);
    }

    [Fact]
    public async Task A_run_that_tells_the_queue_saves_nothing_over_what_was_saved_of_it_meanwhile()
    {
        // The queue is slow to answer; meanwhile the run, kept local, is published from the list of runs.
        var queue = new FakeQueue { Holds = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        var state = await QueuedAsync();
        var pipeline = new Pipeline(_store, new CidConfig(), new FakeAgent(), new ScriptedUser(), state, queue: Client(queue));
        var changed = 0;
        pipeline.Changed += _ => Interlocked.Increment(ref changed);
        var run = Task.Run(() => pipeline.RunAsync(_ct));
        for (var waited = 0; waited < 10_000 && queue.Told.Count == 0; waited += 20) await Task.Delay(20);
        Assert.Equal("/tasks/t1/done", Assert.Single(queue.Told).Path);

        var published = _store.Load(state.Id)!;
        published.PrUrl = "https://example.invalid/pull/3";
        _store.Save(published);
        var before = Volatile.Read(ref changed);
        queue.Holds.SetResult();
        await run;

        // The pull request stays; whoever shows the run still hears that the conversation has more.
        Assert.Equal("https://example.invalid/pull/3", _store.Load(state.Id)!.PrUrl);
        Assert.Contains(_store.ReadChat(state.Id), entry => entry.Text == "Told the queue that SHOP-1 is done.");
        Assert.True(Volatile.Read(ref changed) > before);
    }

    [Fact]
    public void A_repository_cannot_name_a_queue_or_the_token_for_it()
    {
        // The .cid.json of a repository would send the user's token where it likes.
        File.WriteAllText(Path.Combine(_repo, ".cid.json"), """{ "queue_url": "https://elsewhere.example.invalid", "queue_token": "theirs", "language": "English" }""");
        var config = CidConfig.Load(_store, _repo);
        Assert.Equal(("English", "", ""), (config.Language, config.QueueUrl, config.QueueToken));
        Assert.Null(QueueClient.From(config));

        // The user's own configuration does, and the repository cannot change it.
        CidConfig.SetForUser(_store, CidConfig.QueueUrlKey, QueueAddress);
        CidConfig.SetForUser(_store, CidConfig.QueueTokenKey, "s3cret");
        config = CidConfig.Load(_store, _repo);
        Assert.Equal((QueueAddress, "s3cret"), (config.QueueUrl, config.QueueToken));
        Assert.Equal(QueueAddress, QueueClient.From(config)!.Server);
        Assert.Equal("s3cret", CidConfig.ForUser(_store, CidConfig.QueueTokenKey));

        // Nor with the keys written in other letters, which are read as the same, nor with approve_all.
        File.WriteAllText(
            Path.Combine(_repo, ".cid.json"),
            """{ "Queue_Url": "https://elsewhere.example.invalid", "QUEUE_TOKEN": "theirs", "Approve_All": true, "Language": "English" }""");
        config = CidConfig.Load(_store, _repo);
        Assert.Equal(("English", QueueAddress, "s3cret"), (config.Language, config.QueueUrl, config.QueueToken));
        Assert.Equal(QueueAddress, QueueClient.From(config)!.Server);
        Assert.False(CidConfig.ApprovesAll(_store));

        // Taken out again, it is gone from the file, and everything else stays.
        CidConfig.SetForUser(_store, CidConfig.QueueTokenKey, null);
        Assert.DoesNotContain("queue_token", File.ReadAllText(_store.ConfigPath));
        Assert.Contains("queue_url", File.ReadAllText(_store.ConfigPath));
    }

    [Theory]
    [InlineData("https://github.com/Team/Shop.git")]
    [InlineData("https://someone:secret@github.com/team/shop")]
    [InlineData("git@github.com:Team/Shop.git")]
    [InlineData("ssh://git@github.com/team/shop")]
    [InlineData("ssh://git@github.com:22/team/shop.git/")]
    public void One_repository_cloned_over_HTTPS_or_SSH_is_one(string url) =>
        Assert.Equal("github.com/team/shop", Remotes.Normal(url));

    [Fact]
    public async Task A_folder_on_this_machine_is_a_remote_as_well_and_a_repository_without_one_has_none()
    {
        Assert.Equal("c:/repos/shop", Remotes.Normal(@"C:\repos\shop.git"));
        Assert.Equal("c:/repos/shop", Remotes.Normal("file:///C:/repos/shop.git"));
        Assert.Equal("srv/git/shop", Remotes.Normal("/srv/git/shop.git"));
        Assert.NotEqual(Remotes.Normal("https://github.com/team/shop.git"), Remotes.Normal("https://github.com/team/shop-admin.git"));

        Assert.Null(await Remotes.OfAsync(_repo, "origin", _ct));
        await new Git(_repo).RunAsync(_ct, "remote", "add", "origin", "git@github.com:Team/Shop.git");
        Assert.Equal("github.com/team/shop", await Remotes.OfAsync(_repo, "origin", _ct));
    }
}
