using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ConsiderItDone.Core;

namespace ConsiderItDone.Tests;

/// <summary>Taking a run up again that was interrupted while it waited or worked.</summary>
public sealed class PipelineResumeTests : PipelineTestBase
{
    [Fact]
    public async Task A_run_interrupted_while_the_analyst_waits_for_answers_asks_them_again_and_goes_on_in_its_session()
    {
        var agent = new FakeAgent();
        var ui = new ScriptedUser();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        using var cancel = new CancellationTokenSource();
        var pipeline = new Pipeline(_store, new CidConfig(), agent, ui, state);
        ui.Instead[AskKind.Questions] = () => Interrupt(pipeline, cancel);

        await pipeline.RunAsync(cancel.Token);

        // Interrupted, not aborted: on disk the question still waits, as after a crash.
        var saved = _store.Load(state.Id)!;
        Assert.Equal(RunStatus.Interrupted, saved.Status);
        Assert.Null(saved.Error);
        Assert.True(saved.IsInterrupted());
        Assert.True(saved.CanResume);
        Assert.Equal((StageStatus.Waiting, AskKind.Questions), (saved.Stage(StageId.Analysis).Status, saved.Stage(StageId.Analysis).Asking));
        var first = Assert.Single(agent.Calls);
        Assert.Equal(first.SessionId, saved.AnalystSession);

        // Taken up from disk, as by another process: the same question again, and only then the
        // analyst, in the session it began, with the answer.
        var again = new ScriptedUser();
        await new Pipeline(_store, new CidConfig(), agent, again, saved).ResumeAsync(_ct);

        Assert.Null(saved.Error);
        Assert.Equal(RunStatus.Done, saved.Status);
        Assert.Equal(["Which greeting?"], again.Asked);
        var next = agent.Calls[1];
        Assert.Equal(("analysis", true, first.SessionId), (next.Name, next.Resume, next.SessionId));
        Assert.Contains("Q: Which greeting?", next.Prompt);
        Assert.Contains("A: hello", next.Prompt);
        Assert.Equal(["implementation", "review", "fix", "review", "fix", "report"], agent.Calls.Skip(2).Names());

        // It is the same run, said once in its history, and its analysis did not count twice.
        Assert.Equal(1, saved.Stage(StageId.Analysis).Round);
        Assert.Single(_store.ReadChat(state.Id), entry => entry is { Kind: ChatKind.Note, Stage: StageId.Analysis, Text: "Resumed after an interruption at the analysis." });
        Assert.Contains(_store.ReadJournal(state.Id), entry => entry is { Kind: JournalKind.Note, Text: "Resumed after an interruption at the analysis." });
        Assert.Single(Regex.Matches(File.ReadAllText(_store.FilePath(state.Id, "requirements.md")), "A: hello"));
    }

    [Fact]
    public async Task A_run_interrupted_while_the_plan_waits_shows_it_again_with_what_was_answered_before()
    {
        var agent = new FakeAgent();
        var ui = new ScriptedUser();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        using var cancel = new CancellationTokenSource();
        var pipeline = new Pipeline(_store, new CidConfig(), agent, ui, state);
        ui.Instead[AskKind.Plan] = () => Interrupt(pipeline, cancel);

        await pipeline.RunAsync(cancel.Token);

        var saved = _store.Load(state.Id)!;
        Assert.Equal((RunStatus.Interrupted, AskKind.Plan), (saved.Status, saved.Stage(StageId.Analysis).Asking));
        var before = agent.Calls.Count;

        // The plan again, and no question and no analyst before it; the answer given before is agreed still.
        var again = new ScriptedUser();
        await new Pipeline(_store, new CidConfig(), agent, again, saved).ResumeAsync(_ct);

        Assert.Equal(RunStatus.Done, saved.Status);
        Assert.Equal(1, again.Plans);
        Assert.Empty(again.Asked);
        Assert.Equal("implementation", agent.Calls[before].Name);
        Assert.Contains("A: hello", File.ReadAllText(_store.FilePath(state.Id, "requirements.md")));
        Assert.Contains("hello", agent.Calls[before].Prompt);
    }

    [Fact]
    public async Task A_run_interrupted_in_its_first_implementation_goes_on_in_the_implementers_session_with_what_it_left()
    {
        var agent = new FakeAgent();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        using var cancel = new CancellationTokenSource();
        var pipeline = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state);
        agent.During = request =>
        {
            if (request.Name != "implementation") return;
            File.WriteAllText(Path.Combine(request.WorkingDirectory, "half.txt"), "begun\n");
            throw Killed(pipeline, cancel);
        };

        await pipeline.RunAsync(cancel.Token);

        // The stage it was in is still at work on disk, with its clock stopped; nothing was committed.
        var saved = _store.Load(state.Id)!;
        Assert.Equal(RunStatus.Interrupted, saved.Status);
        Assert.Null(saved.Error);
        Assert.Equal(StageStatus.Running, saved.Stage(StageId.Implementation).Status);
        Assert.Null(saved.Stage(StageId.Implementation).ActiveSince);
        Assert.Equal(StageStatus.Done, saved.Stage(StageId.Analysis).Status);
        Assert.Equal(state.BaseCommit, await new Git(state.WorktreePath).LineAsync(_ct, "rev-parse", "HEAD"));
        var first = agent.Calls.Single(c => c.Name == "implementation");
        var before = agent.Calls.Count;

        // The implementer goes on in its session and finds what it began.
        var found = false;
        agent.During = request => found |= request.Name == "implementation" && File.Exists(Path.Combine(request.WorkingDirectory, "half.txt"));
        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), saved).ResumeAsync(_ct);

        Assert.Null(saved.Error);
        Assert.Equal(RunStatus.Done, saved.Status);
        var resumed = agent.Calls[before];
        Assert.Equal(("implementation", true, first.SessionId), (resumed.Name, resumed.Resume, resumed.SessionId));
        Assert.Contains("the program that ran you ended", resumed.Prompt);
        Assert.Contains("Return what is described above as `implementation`", resumed.Prompt);
        Assert.True(found);
        Assert.Equal(["implementation", "review", "fix", "review", "fix", "report"], agent.Calls.Skip(before).Names());
        Assert.Equal("begun\n", await new Git(_repo).RunAsync(_ct, "show", $"{state.Branch}:half.txt"));
        Assert.Equal(StageStatus.Skipped, saved.Stage(StageId.Publish).Status);
    }

    [Fact]
    public async Task A_run_whose_process_died_without_a_word_is_taken_up_the_same_way()
    {
        var agent = new FakeAgent();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        using var cancel = new CancellationTokenSource();
        var pipeline = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state);
        agent.During = request =>
        {
            if (request.Name == "implementation") throw Killed(pipeline, cancel);
        };
        await pipeline.RunAsync(cancel.Token);

        // As a crash leaves it: at work by what it says, with its clock running, and its process gone.
        var crashed = _store.Load(state.Id)!;
        crashed.Status = RunStatus.Running;
        crashed.OwnerPid = int.MaxValue;
        crashed.Stage(StageId.Implementation).ActiveSince = DateTimeOffset.UtcNow.AddHours(-2);
        _store.Save(crashed);
        var loaded = _store.Load(state.Id)!;
        Assert.True(loaded.IsInterrupted());
        Assert.True(loaded.CanResume);
        var session = agent.Calls.Single(c => c.Name == "implementation").SessionId;
        var before = agent.Calls.Count;

        agent.During = null;
        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), loaded).ResumeAsync(_ct);

        Assert.Equal(RunStatus.Done, loaded.Status);
        Assert.Equal(("implementation", true, session), (agent.Calls[before].Name, agent.Calls[before].Resume, agent.Calls[before].SessionId));

        // The two hours nobody worked it are not counted as work.
        Assert.True(loaded.Stage(StageId.Implementation).Seconds < 3600);
    }

    [Fact]
    public async Task A_run_interrupted_while_the_pull_request_waits_asks_again_and_calls_no_agent()
    {
        var agent = new FakeAgent();
        var ui = new ScriptedUser();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        using var cancel = new CancellationTokenSource();
        var pipeline = new Pipeline(_store, new CidConfig(), agent, ui, state);
        ui.AtPublish = () => Interrupt(pipeline, cancel);

        await pipeline.RunAsync(cancel.Token);

        var saved = _store.Load(state.Id)!;
        Assert.Equal(RunStatus.Interrupted, saved.Status);
        Assert.Equal((StageStatus.Waiting, AskKind.Publish), (saved.Stage(StageId.Publish).Status, saved.Stage(StageId.Publish).Asking));
        var before = agent.Calls.Count;

        var again = new ScriptedUser();
        await new Pipeline(_store, new CidConfig(), agent, again, saved).ResumeAsync(_ct);

        Assert.Equal(RunStatus.Done, saved.Status);
        Assert.Equal(1, again.Publishes);
        Assert.Equal(before, agent.Calls.Count);
        Assert.Equal((StageStatus.Skipped, "kept local"), (saved.Stage(StageId.Publish).Status, saved.Stage(StageId.Publish).Detail));
        Assert.Equal((ChatKind.Decided, "Keep it local."), (_store.ReadChat(state.Id)[^1].Kind, _store.ReadChat(state.Id)[^1].Text));
    }

    [Fact]
    public async Task A_run_interrupted_during_a_fix_tells_the_next_reviewer_what_the_rounds_before_it_found()
    {
        var agent = new FakeAgent();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        using var cancel = new CancellationTokenSource();
        var pipeline = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state);
        var fixes = 0;
        agent.During = request =>
        {
            // The second round of fixes, after the first was reviewed.
            if (request.Name == "fix" && ++fixes == 2) throw Killed(pipeline, cancel);
        };

        await pipeline.RunAsync(cancel.Token);

        var saved = _store.Load(state.Id)!;
        Assert.Equal(RunStatus.Interrupted, saved.Status);
        Assert.Equal(StageStatus.Running, saved.Stage(StageId.Implementation).Status);
        Assert.Contains("Round 1:", File.ReadAllText(_store.FilePath(state.Id, "history.md")));
        var session = agent.Calls.Single(c => c.Name == "implementation").SessionId;
        var before = agent.Calls.Count;

        agent.During = null;
        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), saved).ResumeAsync(_ct);

        // The implementer goes on in its session; what it answers is kept, and the review follows.
        Assert.Equal(RunStatus.Done, saved.Status);
        var resumed = agent.Calls[before];
        Assert.Equal(("fix", true, session), (resumed.Name, resumed.Resume, resumed.SessionId));
        Assert.Contains("Return what is described above as `fix`", resumed.Prompt);
        Assert.Equal("review", agent.Calls[before + 1].Name);

        // That reviewer is told what the first round found and what became of it, from before the interruption.
        var review = agent.Calls[before + 1].Prompt;
        Assert.Contains("This is review round 3.", review);
        Assert.Contains("Round 1:", review);
        Assert.Contains("R1-1", review);
        Assert.Contains("Taken up again after an interruption:", review);
        Assert.Contains(_store.ReadChat(state.Id), entry => entry is { Kind: ChatKind.Note, Text: "Resumed after an interruption at the implementation." });
    }

    [Fact]
    public async Task A_fault_left_in_place_by_a_killed_mutation_run_is_taken_out_before_it_runs_again()
    {
        var agent = new FakeAgent { WritesCode = true, Mutants = TwoMutants() };
        var config = Measuring();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        using var cancel = new CancellationTokenSource();
        var pipeline = new Pipeline(_store, config, agent, new ScriptedUser(), state, TestRuns([]));
        agent.During = request =>
        {
            if (request.Name == "mutation") throw Killed(pipeline, cancel);
        };

        await pipeline.RunAsync(cancel.Token);

        var saved = _store.Load(state.Id)!;
        Assert.Equal((RunStatus.Interrupted, StageStatus.Running), (saved.Status, saved.Stage(StageId.Mutation).Status));

        // A hard kill skips the step that takes a fault out again: one stays in the committed code.
        File.WriteAllText(Path.Combine(state.WorktreePath, "greeting.cs"), "return \"bye\";\nreturn word.Trim();\n");

        // It worked beside the first round of the review, in a second worktree, which the kill left behind as well.
        Assert.Equal(1, saved.Stage(StageId.Review).Round);
        var second = state.WorktreePath.TrimEnd('/', '\\') + "-mutation";
        await new Git(state.WorktreePath).RunAsync(_ct, "worktree", "add", "--quiet", "--detach", second, "HEAD");
        var seen = new List<string>();
        var commands = new List<string>();
        var runs = TestRuns(commands);
        agent.During = null;
        await new Pipeline(_store, config, agent, new ScriptedUser(), saved, (line, directory, ct) =>
        {
            seen.Add(File.ReadAllText(Path.Combine(directory, "greeting.cs")));
            return runs(line, directory, ct);
        }).ResumeAsync(_ct);

        // The tests ran first on the code as it was committed, so each fault told what it would have.
        // Git writes the file out again as its settings say, which may change the line endings alone.
        Assert.Equal(RunStatus.Done, saved.Status);
        Assert.Equal(CodeAsWritten, seen[0].ReplaceLineEndings("\n"));
        var mutants = JsonSerializer.Deserialize<List<Mutant>>(File.ReadAllText(_store.FilePath(state.Id, "mutation.json")), Json.Indented)!;
        Assert.Equal([("M1", "killed"), ("M2", "survived")], mutants.Select(mutant => (mutant.Id, mutant.Outcome)));
        Assert.Contains(_store.ReadChat(state.Id), entry => entry is { Kind: ChatKind.Note, Text: "Resumed after an interruption at mutation testing." });

        // The round of the review it stopped in came again as the first, and the second worktree is gone.
        Assert.True(File.Exists(_store.FilePath(state.Id, "review-1.json")));
        Assert.False(Directory.Exists(second));

        // No fault stayed, in what was committed or in the worktree.
        Assert.Equal(CodeAsWritten, await new Git(_repo).RunAsync(_ct, "show", $"{state.Branch}:greeting.cs"));
        Assert.Equal(CodeAsWritten, File.ReadAllText(Path.Combine(state.WorktreePath, "greeting.cs")).ReplaceLineEndings("\n"));
        Assert.Equal("", (await new Git(state.WorktreePath).RunAsync(_ct, "status", "--porcelain")).Trim());
    }

    [Fact]
    public async Task A_merge_cut_off_while_the_branch_was_brought_up_to_date_is_undone_and_done_again()
    {
        var git = await WithRemoteAsync();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        var start = state.BaseCommit;
        var tip = await PushToMainAsync(git, "greeting.txt", "hallo\n", "Greet in German");
        using var cancel = new CancellationTokenSource();
        Pipeline? pipeline = null;
        var catchUps = 0;
        var agent = new FakeAgent
        {
            CatchesUp = worktree =>
            {
                if (++catchUps == 1) throw Killed(pipeline!, cancel);
                File.WriteAllText(Path.Combine(worktree, "greeting.txt"), "hello\n");
            },
        };
        pipeline = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state);

        await pipeline.RunAsync(cancel.Token);

        // Cut off in the middle of the merge: the conflict is in the worktree, and the commit the run
        // starts from was moved on to what came in.
        var saved = _store.Load(state.Id)!;
        Assert.Equal(RunStatus.Interrupted, saved.Status);
        Assert.Equal(tip, saved.BaseCommit);
        Assert.NotNull(await new Git(state.WorktreePath).TryLineAsync(_ct, "rev-parse", "--quiet", "--verify", "MERGE_HEAD"));

        var resumed = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), saved);
        var starts = new List<string>();
        resumed.Changed += changed => starts.Add(changed.BaseCommit);
        await resumed.ResumeAsync(_ct);

        // The merge was undone and the commit put back to where the branch began, then it was brought up to date again.
        Assert.Null(saved.Error);
        Assert.Equal(RunStatus.Done, saved.Status);
        Assert.Equal(2, catchUps);
        Assert.Contains(start, starts);
        Assert.Equal(tip, saved.BaseCommit);
        Assert.Equal("1", await git.LineAsync(_ct, "rev-list", "--merges", "--count", $"{tip}..{state.Branch}"));
        Assert.Equal("hello", (await git.LineAsync(_ct, "show", $"{state.Branch}:greeting.txt")).Trim());
        Assert.Contains(_store.ReadJournal(state.Id), entry => entry.Text.StartsWith("Bringing the branch up to date was cut off halfway", StringComparison.Ordinal));
        Assert.Contains(_store.ReadJournal(state.Id), entry => entry.Text
            == "Brought the branch up to date: 1 commit came in on origin/main. Merging it left conflicts in greeting.txt, which the implementer resolved.");
    }
}
