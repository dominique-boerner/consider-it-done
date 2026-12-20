using ConsiderItDone.Core;
using Microsoft.Extensions.Time.Testing;
using static ConsiderItDone.Tests.Waiting;

namespace ConsiderItDone.Tests;

/// <summary>A run that runs into the limit of the user's plan waits for it to start anew and goes on by itself.</summary>
public sealed class PipelineLimitTests : PipelineTestBase
{
    private static readonly DateTimeOffset Start = new(2026, 12, 19, 13, 12, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_run_that_runs_into_the_limit_of_the_plan_waits_until_it_starts_anew_and_goes_on_in_the_session_of_its_implementer()
    {
        var time = new FakeTimeProvider(Start);
        var resets = Start.AddHours(3);
        var agent = new FakeAgent { LimitOn = "implementation", LimitHit = new UsageLimit("session", resets) };
        var asked = new List<(string Name, DateTimeOffset At)>();
        agent.During = request =>
        {
            lock (asked) asked.Add((request.Name, time.GetUtcNow()));
        };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        var run = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state, time: time).RunAsync(_ct);

        await UntilAsync(() => state.Limit is not null, "the run to wait");

        // It waits, and says so; it is no fault of the run, which stays at work in this process, its clock standing still.
        var pause = new LimitPause("session", Start, resets.AddMinutes(1));
        Assert.Equal(pause, state.Limit);
        Assert.Equal(RunStatus.Running, state.Status);
        Assert.Null(state.Error);
        var implementation = state.Stage(StageId.Implementation);
        Assert.Equal((StageStatus.Running, null), (implementation.Status, implementation.ActiveSince));
        Assert.Equal(pause, _store.Load(state.Id)!.Limit);
        Assert.Contains(_store.ReadChat(state.Id), e => e is { Kind: ChatKind.Note } && e.Text.StartsWith("Stopped by the session limit of the plan at ", StringComparison.Ordinal) && e.Text.Contains("Goes on by itself at "));

        // Other runs learn of it, and do not run into it again.
        Assert.Equal(("session", resets), _store.LoadUsage()!.ReachedAt(Start));

        await AdvanceUntilAsync(time, () =>
        {
            lock (asked) return asked.Count(call => call.Name == "implementation") == 2;
        });
        await run;

        // Nothing was asked of the implementer before the limit had started anew. It went on in its session, told why it stopped.
        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Null(state.Limit);
        Assert.All(asked.Where(call => call.Name != "analysis").Skip(1), call => Assert.True(call.At >= pause.GoesOnAt, $"{call.Name} was asked at {call.At}"));
        var implementations = agent.Calls.Where(call => call.Name == "implementation").ToList();
        Assert.Equal((false, true), (implementations[0].Resume, implementations[1].Resume));
        Assert.Equal(implementations[0].SessionId, implementations[1].SessionId);
        Assert.Contains("You were stopped by the usage limit of the plan", implementations[1].Prompt);
        Assert.True(implementation.Seconds < 3600, $"The stage counted {implementation.Seconds} seconds.");

        var journal = _store.ReadJournal(state.Id);
        var note = Assert.Single(journal, e => e.Text.StartsWith("Stopped by the session limit of the plan at ", StringComparison.Ordinal));
        Assert.Equal((StageId.Implementation, JournalKind.Note), (note.Stage, note.Kind));
        Assert.Contains("; went on at ", note.Text);
        Assert.DoesNotContain(journal, e => e.Text.StartsWith("Resumed after", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_run_waits_without_asking_its_agent_while_the_limit_is_known_to_be_reached_and_then_asks_as_it_would_have()
    {
        var time = new FakeTimeProvider(Start);
        _store.SaveUsage(new PlanUsage(new UsageWindow(1, Start.AddHours(2)) { Reached = true }, new UsageWindow(0.2, Start.AddDays(3)), Start));
        var agent = new FakeAgent();
        var asked = new List<DateTimeOffset>();
        agent.During = _ => asked.Add(time.GetUtcNow());
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        var run = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state, time: time).RunAsync(_ct);

        await UntilAsync(() => state.Limit is not null, "the run to wait");
        Assert.Empty(agent.Calls);
        Assert.Equal(new LimitPause("session", Start, Start.AddHours(2).AddMinutes(1)), state.Limit);

        await AdvanceUntilAsync(time, () => agent.Calls.Count > 0);
        await run;

        Assert.Equal(RunStatus.Done, state.Status);
        Assert.All(asked, at => Assert.True(at >= Start.AddHours(2).AddMinutes(1)));

        // Nothing was asked yet, so the analyst begins as it would have, in a session of its own.
        Assert.False(agent.Calls[0].Resume);
        Assert.Equal("analysis", agent.Calls[0].Name);
        Assert.Contains(_store.ReadJournal(state.Id), e => e.Stage == StageId.Analysis && e.Text.StartsWith("Stopped by the session limit of the plan at ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_run_whose_process_ended_while_it_waited_for_the_limit_keeps_waiting_when_it_is_taken_up_and_goes_on_by_itself()
    {
        var time = new FakeTimeProvider(Start);
        var resets = Start.AddHours(1);
        var agent = new FakeAgent { LimitOn = "implementation", LimitHit = new UsageLimit("week", resets) };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        using var stop = new CancellationTokenSource();
        var first = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state, time: time);
        var run = first.RunAsync(stop.Token);
        await UntilAsync(() => state.Limit is not null, "the run to wait");

        // The process ends: the run is interrupted, and keeps what it waits for.
        first.Interrupt();
        await stop.CancelAsync();
        await run;
        var kept = _store.Load(state.Id)!;
        Assert.Equal(RunStatus.Interrupted, kept.Status);
        Assert.Equal(new LimitPause("week", Start, resets.AddMinutes(1)), kept.Limit);

        // Taken up before the time has come, it waits on, at work in the new process.
        var resumed = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), kept, time: time).ResumeAsync(_ct);
        await UntilAsync(() => kept.Status == RunStatus.Running, "the run to be taken up");
        Assert.Equal(new LimitPause("week", Start, resets.AddMinutes(1)), kept.Limit);
        Assert.Single(agent.Calls, call => call.Name == "implementation");

        await AdvanceUntilAsync(time, () => resumed.IsCompleted);
        await resumed;
        Assert.Equal(RunStatus.Done, kept.Status);
        Assert.Null(kept.Limit);
        var again = agent.Calls.Where(call => call.Name == "implementation").Last();
        Assert.True(again.Resume);
        Assert.Contains("You were stopped by the usage limit of the plan", again.Prompt);
        Assert.Contains(_store.ReadJournal(kept.Id), e => e.Text.StartsWith("Stopped by the weekly limit of the plan at ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Continue_now_goes_on_at_once_past_what_is_known_of_the_limit()
    {
        var time = new FakeTimeProvider(Start);
        var agent = new FakeAgent { LimitOn = "implementation", LimitHit = new UsageLimit("session", Start.AddHours(4)) };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        var pipeline = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state, time: time);
        var run = pipeline.RunAsync(_ct);
        await UntilAsync(() => state.Limit is not null, "the run to wait");

        // The user changed their plan: the run goes on now, though usage.json still says the limit is reached.
        pipeline.ContinueNow();
        await run;

        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal(Start, time.GetUtcNow());
        Assert.NotNull(_store.LoadUsage()!.ReachedAt(Start));
        Assert.Equal(2, agent.Calls.Count(call => call.Name == "implementation"));
    }

    [Fact]
    public async Task An_agent_refused_again_after_Continue_now_has_the_run_wait_again_rather_than_ask_it_on_and_on()
    {
        var time = new FakeTimeProvider(Start);
        var agent = new FakeAgent { LimitOn = "implementation", LimitHit = new UsageLimit("session", Start.AddHours(4)), Limits = 2 };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        var pipeline = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state, time: time);
        var run = pipeline.RunAsync(_ct);
        await UntilAsync(() => state.Limit is not null, "the run to wait");

        // Continued too early: the implementer is refused once more, and the run waits again.
        pipeline.ContinueNow();
        await UntilAsync(() => Asked(agent, "implementation") == 2, "the implementer to be asked again");
        await UntilAsync(() => state.Limit is not null, "the run to wait again");
        await Task.Delay(200);
        Assert.Equal(2, Asked(agent, "implementation"));
        Assert.Equal(RunStatus.Running, state.Status);

        await AdvanceUntilAsync(time, () => run.IsCompleted);
        await run;
        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal(3, agent.Calls.Count(call => call.Name == "implementation"));
    }

    [Fact]
    public async Task A_run_aborted_while_it_waits_for_the_limit_ends_and_waits_no_more()
    {
        var time = new FakeTimeProvider(Start);
        var agent = new FakeAgent { LimitOn = "implementation", LimitHit = new UsageLimit("session", Start.AddHours(4)) };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        using var abort = new CancellationTokenSource();
        var run = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state, time: time).RunAsync(abort.Token);
        await UntilAsync(() => state.Limit is not null, "the run to wait");

        await abort.CancelAsync();
        await run;

        Assert.Equal(RunStatus.Aborted, state.Status);
        Assert.Null(state.Limit);
        Assert.Null(_store.Load(state.Id)!.Limit);
    }

    /// <summary>How often the agent was asked for this, counted under the lock it adds a call under: the run asks it on a thread of its own.</summary>
    private static int Asked(FakeAgent agent, string name)
    {
        lock (agent.Calls) return agent.Calls.Count(call => call.Name == name);
    }

    /// <summary>
    /// Moves the clock on in steps until something happens: the run waits by it, and takes up its timer
    /// only some moments after it says it waits.
    /// </summary>
    private static async Task AdvanceUntilAsync(FakeTimeProvider time, Func<bool> happened)
    {
        var waiting = System.Diagnostics.Stopwatch.StartNew();
        while (!happened())
        {
            Assert.True(waiting.Elapsed < Waiting.AtMost, "The run did not go on.");
            time.Advance(TimeSpan.FromMinutes(5));
            await Task.Delay(10);
        }
    }
}
