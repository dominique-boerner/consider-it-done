using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ConsiderItDone.Core;

namespace ConsiderItDone.Tests;

/// <summary>Taking a run up again in the sessions of its agents, and which runs are not taken up.</summary>
public sealed class PipelineResumeSessionTests : PipelineTestBase
{
    [Fact]
    public async Task A_run_interrupted_while_the_findings_that_stay_wait_puts_them_again_without_another_review()
    {
        // All the review rounds there are, three, end with a finding that blocks.
        var agent = new FakeAgent { AlwaysBlocking = true };
        var config = new CidConfig();
        var ui = new ScriptedUser();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        using var cancel = new CancellationTokenSource();
        var pipeline = new Pipeline(_store, config, agent, ui, state);
        ui.Instead[AskKind.Escalation] = () => Interrupt(pipeline, cancel);

        await pipeline.RunAsync(cancel.Token);

        var saved = _store.Load(state.Id)!;
        Assert.Equal((RunStatus.Interrupted, AskKind.Escalation), (saved.Status, saved.Stage(StageId.Review).Asking));
        Assert.Equal(3, saved.Stage(StageId.Review).Round);
        var before = agent.Calls.Count;

        // Taken up, the rounds are used up still: the user is asked at once, as after the third round.
        var again = new ScriptedUser { Escalation = EscalationChoice.Accept };
        await new Pipeline(_store, config, agent, again, saved).ResumeAsync(_ct);

        Assert.Equal(RunStatus.Done, saved.Status);
        Assert.Equal(1, again.Escalations);
        Assert.Equal(["report"], agent.Calls.Skip(before).Names());
        Assert.Equal(3, saved.Stage(StageId.Review).Round);
        Assert.Contains(_store.ReadJournal(state.Id), e => e is { Kind: JournalKind.Human, Text: "Accepted the change with blocking findings open: R3-1." });
    }

    [Fact]
    public async Task An_agent_that_failed_is_taken_up_in_its_session_and_told_why_it_stopped()
    {
        var agent = new FakeAgent { FailOn = "implementation", FailsOnce = true };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        var saved = _store.Load(state.Id)!;
        Assert.Equal(RunStatus.Failed, saved.Status);
        Assert.Equal("The implementation agent failed: boom", saved.Error);
        Assert.Equal(StageStatus.Failed, saved.Stage(StageId.Implementation).Status);
        Assert.True(saved.CanResume);
        var first = agent.Calls.Single(c => c.Name == "implementation");
        var before = agent.Calls.Count;

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), saved).ResumeAsync(_ct);

        Assert.Null(saved.Error);
        Assert.Equal(RunStatus.Done, saved.Status);
        var resumed = agent.Calls[before];
        Assert.Equal(("implementation", true, first.SessionId), (resumed.Name, resumed.Resume, resumed.SessionId));
        Assert.Contains("the run failed here. The reason: The implementation agent failed: boom", resumed.Prompt);
        Assert.Equal(StageStatus.Done, saved.Stage(StageId.Implementation).Status);
        Assert.Contains(_store.ReadChat(state.Id), entry => entry is { Kind: ChatKind.Note }
            && entry.Text == "Resumed after it failed at the implementation: The implementation agent failed: boom");
    }

    [Fact]
    public async Task An_analyst_cut_off_after_the_answers_goes_on_in_its_session_with_them()
    {
        var agent = new FakeAgent();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        using var cancel = new CancellationTokenSource();
        var pipeline = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state);
        agent.During = request =>
        {
            // The analyst at work on the answers, after the question was answered.
            if (request is { Name: "analysis", Resume: true }) throw Killed(pipeline, cancel);
        };

        await pipeline.RunAsync(cancel.Token);

        var saved = _store.Load(state.Id)!;
        Assert.Equal((RunStatus.Interrupted, StageStatus.Running, (AskKind?)null), (saved.Status, saved.Stage(StageId.Analysis).Status, saved.Stage(StageId.Analysis).Asking));
        var session = agent.Calls[0].SessionId;
        var before = agent.Calls.Count;

        // It goes on in its session, and is asked nothing again: what was answered stays agreed.
        agent.During = null;
        var again = new ScriptedUser();
        await new Pipeline(_store, new CidConfig(), agent, again, saved).ResumeAsync(_ct);

        Assert.Equal(RunStatus.Done, saved.Status);
        Assert.Empty(again.Asked);
        Assert.Equal(1, again.Plans);
        var resumed = agent.Calls[before];
        Assert.Equal(("analysis", true, session), (resumed.Name, resumed.Resume, resumed.SessionId));
        Assert.Contains("the program that ran you ended", resumed.Prompt);
        Assert.Equal(["analysis", "implementation", "review", "fix", "review", "fix", "report"], agent.Calls.Skip(before).Names());
        var requirements = File.ReadAllText(_store.FilePath(state.Id, "requirements.md"));
        Assert.Contains("Q: Which greeting?", requirements);
        Assert.Contains("A: hello", requirements);
    }

    [Fact]
    public async Task A_run_interrupted_while_the_implementers_question_waits_asks_it_again_and_goes_on_with_the_answer()
    {
        var agent = new FakeAgent { StopsToAsk = true };
        var ui = new ScriptedUser();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        using var cancel = new CancellationTokenSource();
        var pipeline = new Pipeline(_store, new CidConfig(), agent, ui, state);
        agent.During = request =>
        {
            // The analyst's question is answered; the one the implementer asks is where the run stops.
            if (request.Name == "implementation") ui.Instead[AskKind.Questions] = () => Interrupt(pipeline, cancel);
        };

        await pipeline.RunAsync(cancel.Token);

        var saved = _store.Load(state.Id)!;
        Assert.Equal(RunStatus.Interrupted, saved.Status);
        Assert.Equal((StageStatus.Waiting, AskKind.Questions), (saved.Stage(StageId.Implementation).Status, saved.Stage(StageId.Implementation).Asking));
        var session = agent.Calls.Single(c => c.Name == "implementation").SessionId;
        var before = agent.Calls.Count;

        // The same question again, without calling the implementer first; then it goes on with the answer.
        agent.During = null;
        var again = new ScriptedUser();
        await new Pipeline(_store, new CidConfig(), agent, again, saved).ResumeAsync(_ct);

        Assert.Null(saved.Error);
        Assert.Equal(RunStatus.Done, saved.Status);
        Assert.Equal(["Bytes or lines?"], again.Asked);
        var answered = agent.Calls[before];
        Assert.Equal(("implementation", true, session), (answered.Name, answered.Resume, answered.SessionId));
        Assert.Contains("Q: Bytes or lines?", answered.Prompt);
        Assert.Contains("A: hello", answered.Prompt);
        Assert.Equal(["implementation", "review", "fix", "review", "fix", "report"], agent.Calls.Skip(before).Names());
    }

    [Fact]
    public async Task An_implementer_whose_session_is_gone_starts_a_new_one_that_is_told_of_the_earlier_attempt()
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

        var saved = _store.Load(state.Id)!;
        var lost = agent.Calls.Single(c => c.Name == "implementation").SessionId;
        agent.Forgotten.Add(lost);
        agent.During = null;
        var before = agent.Calls.Count;

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), saved).ResumeAsync(_ct);

        // Taking the session up fails; a new one gets the task again, and is told what may be in the worktree.
        Assert.Null(saved.Error);
        Assert.Equal(RunStatus.Done, saved.Status);
        var calls = agent.Calls.Skip(before).ToList();
        Assert.Equal(("implementation", true, lost), (calls[0].Name, calls[0].Resume, calls[0].SessionId));
        Assert.Equal(("implementation", false), (calls[1].Name, calls[1].Resume));
        Assert.NotEqual(lost, calls[1].SessionId);
        Assert.Contains("## An earlier attempt", calls[1].Prompt);
        Assert.Contains("Write greeting.txt", calls[1].Prompt);
        Assert.Equal(calls[1].SessionId, saved.ImplementerSession);

        // The rounds after it go on in the new session, and what the earlier one began is committed with the rest.
        Assert.All(calls.Where(c => c.Name == "fix"), fix => Assert.Equal((calls[1].SessionId, true), (fix.SessionId, fix.Resume)));
        Assert.Equal("begun\n", await new Git(_repo).RunAsync(_ct, "show", $"{state.Branch}:half.txt"));
    }

    [Fact]
    public async Task A_run_interrupted_while_the_report_was_written_has_it_written_again_without_another_review()
    {
        var agent = new FakeAgent();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        using var cancel = new CancellationTokenSource();
        var pipeline = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state);
        agent.During = request =>
        {
            if (request.Name == "report") throw Killed(pipeline, cancel);
        };

        await pipeline.RunAsync(cancel.Token);

        var saved = _store.Load(state.Id)!;
        Assert.Equal((RunStatus.Interrupted, StageStatus.Running), (saved.Status, saved.Stage(StageId.Report).Status));
        Assert.Equal((StageStatus.Done, 2), (saved.Stage(StageId.Review).Status, saved.Stage(StageId.Review).Round));
        var before = agent.Calls.Count;

        agent.During = null;
        var again = new ScriptedUser();
        await new Pipeline(_store, new CidConfig(), agent, again, saved).ResumeAsync(_ct);

        Assert.Equal(RunStatus.Done, saved.Status);
        Assert.Equal(["report"], agent.Calls.Skip(before).Names());
        Assert.Equal(2, saved.Stage(StageId.Review).Round);
        Assert.Equal(1, again.Publishes);
        Assert.Equal("Add greeting", saved.PrTitle);
        Assert.Contains(_store.ReadChat(state.Id), entry => entry is { Kind: ChatKind.Note, Text: "Resumed after an interruption at the report." });
    }

    [Fact]
    public async Task A_review_cut_off_is_done_again_under_its_number_with_the_faults_the_tests_missed()
    {
        var agent = new FakeAgent { WritesCode = true, Mutants = TwoMutants() };
        var config = Measuring();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        using var cancel = new CancellationTokenSource();
        var pipeline = new Pipeline(_store, config, agent, new ScriptedUser(), state, TestRuns([]));
        agent.During = request =>
        {
            if (request.Name == "review") throw Killed(pipeline, cancel);
        };

        await pipeline.RunAsync(cancel.Token);

        var saved = _store.Load(state.Id)!;
        Assert.Equal(RunStatus.Interrupted, saved.Status);
        Assert.Equal((StageStatus.Running, 1), (saved.Stage(StageId.Review).Status, saved.Stage(StageId.Review).Round));
        var before = agent.Calls.Count;

        agent.During = null;
        await new Pipeline(_store, config, agent, new ScriptedUser(), saved, TestRuns([])).ResumeAsync(_ct);

        // The first round, again, with mutation testing where that was cut off beside it: the implementer
        // gets what mutation testing found with the findings of the review, in the one fix round after both.
        Assert.Null(saved.Error);
        Assert.Equal(RunStatus.Done, saved.Status);
        var after = agent.Calls.Skip(before).ToList();
        Assert.Equal("review", after.First(call => call.Name != "mutation").Name);
        Assert.InRange(after.Count(call => call.Name == "mutation"), 0, 1);
        var fix = after.First(call => call.Name is not ("review" or "review-failures" or "mutation"));
        Assert.Equal("fix", fix.Name);
        Assert.Contains("R1-1", fix.Prompt);
        Assert.Contains("- M2 [minor]", fix.Prompt);

        // Counted once: two rounds in all.
        Assert.Equal(2, saved.Stage(StageId.Review).Round);
    }

    [Fact]
    public async Task A_run_interrupted_while_the_answers_to_the_faults_were_tried_again_goes_on_with_the_review()
    {
        var agent = new FakeAgent { WritesCode = true, Mutants = TwoMutants() };
        var config = Measuring();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        using var cancel = new CancellationTokenSource();
        Pipeline? pipeline = null;
        var commands = new List<string>();
        var runs = TestRuns(commands);
        pipeline = new Pipeline(_store, config, agent, new ScriptedUser(), state, (line, directory, ct) =>
        {
            // The first measurement runs six commands; the seventh begins to try the implementer's answer again.
            if (commands.Count == 6) throw Killed(pipeline!, cancel);
            return runs(line, directory, ct);
        });

        await pipeline.RunAsync(cancel.Token);

        var saved = _store.Load(state.Id)!;
        Assert.Equal((RunStatus.Interrupted, StageStatus.Running), (saved.Status, saved.Stage(StageId.Mutation).Status));
        Assert.Equal(1, saved.Stage(StageId.Review).Round);
        var before = agent.Calls.Count;

        var after = new List<string>();
        await new Pipeline(_store, config, agent, new ScriptedUser(), saved, TestRuns(after)).ResumeAsync(_ct);

        // Not tried again: the journal says so for the report, and the next review follows.
        Assert.Null(saved.Error);
        Assert.Equal(RunStatus.Done, saved.Status);
        Assert.Empty(after);
        Assert.Equal("review", agent.Calls[before].Name);
        Assert.DoesNotContain(agent.Calls.Skip(before), call => call.Name == "mutation");
        Assert.Equal((StageStatus.Done, "1 of 2 not noticed"), (saved.Stage(StageId.Mutation).Status, saved.Stage(StageId.Mutation).Detail));
        Assert.Contains(_store.ReadJournal(state.Id), entry => entry is { Kind: JournalKind.Open, Stage: StageId.Mutation }
            && entry.Text == "The implementer's answers to the faults the tests did not notice were being tried again when the run stopped. That was not done again.");
        Assert.Equal(CodeAsWritten, await new Git(_repo).RunAsync(_ct, "show", $"{state.Branch}:greeting.cs"));
        Assert.Equal("", (await new Git(state.WorktreePath).RunAsync(_ct, "status", "--porcelain")).Trim());
    }

    [Fact]
    public async Task A_run_that_is_done_or_was_aborted_is_not_taken_up_again()
    {
        var done = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        await new Pipeline(_store, new CidConfig(), new FakeAgent(), new ScriptedUser(), done).RunAsync(_ct);
        var refused = await Assert.ThrowsAsync<PipelineException>(() =>
            new Pipeline(_store, new CidConfig(), new FakeAgent(), new ScriptedUser(), _store.Load(done.Id)!).ResumeAsync(_ct));
        Assert.Contains("done", refused.Message);
        Assert.Equal(RunStatus.Done, _store.Load(done.Id)!.Status);

        var aborted = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a farewell", _ct);
        await new Pipeline(_store, new CidConfig(), new FakeAgent(), new ScriptedUser { Plan = new PlanDecision(PlanChoice.Abort) }, aborted).RunAsync(_ct);
        Assert.False(_store.Load(aborted.Id)!.CanResume);
        await Assert.ThrowsAsync<PipelineException>(() =>
            new Pipeline(_store, new CidConfig(), new FakeAgent(), new ScriptedUser(), _store.Load(aborted.Id)!).ResumeAsync(_ct));
        Assert.Equal(RunStatus.Aborted, _store.Load(aborted.Id)!.Status);

        // One that was interrupted and is then aborted, with nothing at work on it, stays ended as well.
        var agent = new FakeAgent();
        var interrupted = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add thanks", _ct);
        using var cancel = new CancellationTokenSource();
        var pipeline = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), interrupted);
        agent.During = request =>
        {
            if (request.Name == "implementation") throw Killed(pipeline, cancel);
        };
        await pipeline.RunAsync(cancel.Token);
        Pipeline.Abandon(_store, _store.Load(interrupted.Id)!);

        var ended = _store.Load(interrupted.Id)!;
        Assert.Equal(RunStatus.Aborted, ended.Status);
        Assert.Equal((StageStatus.Failed, "aborted"), (ended.Stage(StageId.Implementation).Status, ended.Stage(StageId.Implementation).Detail));
        Assert.Equal((ChatKind.Decided, "Abort the run."), (_store.ReadChat(ended.Id)[^1].Kind, _store.ReadChat(ended.Id)[^1].Text));
        Assert.False(ended.CanResume);
        await Assert.ThrowsAsync<PipelineException>(() =>
            new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), ended).ResumeAsync(_ct));
    }
}
