using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ConsiderItDone.Core;

namespace ConsiderItDone.Tests;

/// <summary>Telling a correction after the end from a wish, and what counts against a run.</summary>
public sealed class PipelineCorrectionTests : PipelineTestBase
{
    [Fact]
    public async Task A_correction_after_the_end_is_kept_in_the_journal_and_counts_against_the_run()
    {
        var agent = new FakeAgent { PassesAtOnce = true, RequestKind = "correction" };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);
        Assert.False(RunFigures.Read(_store, _store.Load(state.Id)!).IsCorrected);

        var loaded = _store.Load(state.Id)!;
        var again = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), loaded);
        again.Say("The greeting is misspelt:\nit says helo.");
        await again.ContinueAsync(_ct);

        // The round of what the user asked wants to know what each request was.
        var asked = agent.Calls.Last(call => call.Prompt.Contains("## What the user asks")).Prompt;
        Assert.Contains("`kind`", asked);
        Assert.Contains("`correction`: it fixes something the run did wrong", asked);
        Assert.Contains("`wish`: it asks for something beyond what was agreed", asked);
        Assert.Contains("Where in doubt, it is a correction.", asked);

        // The implementer called it a correction: the journal keeps it under the request, with the user's words on one line.
        var told = Assert.Single(_store.ReadJournal(state.Id), entry => entry.Kind is JournalKind.Correction or JournalKind.Wish);
        Assert.Equal(
            (JournalKind.Correction, StageId.Implementation, "U1", "The greeting is misspelt: it says helo."),
            (told.Kind, told.Stage, told.Ref, told.Text));

        // And the run counts as one that needed a correction.
        var figures = RunFigures.Read(_store, _store.Load(state.Id)!);
        Assert.Equal((1, 0, true, false), (figures.Corrections, figures.Wishes, figures.IsCorrected, figures.IsLeftOut));
        var stats = RunStats.Read(_store, DateTimeOffset.Now, state.RepoPath);
        Assert.Equal("0 of 1 run needed no correction in the last 30 days", stats.Sentence);

        // That stays on the machine: neither the reporter nor the pull request written again after it is told.
        var report = agent.Calls.Last(call => call.Name == "report").Prompt;
        Assert.Contains("(U1)", report);
        Assert.DoesNotContain("Correction (U1)", report);
        var text = File.ReadAllText(_store.FilePath(state.Id, "pr.md"));
        Assert.Contains("U1:*", text);
        Assert.DoesNotContain("*correction U1:*", text);
    }

    [Fact]
    public async Task A_wish_after_the_end_does_not_count_against_the_run()
    {
        var agent = new FakeAgent { PassesAtOnce = true, RequestKind = "wish" };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        var loaded = _store.Load(state.Id)!;
        var again = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), loaded);
        again.Say("Also say goodbye.");
        await again.ContinueAsync(_ct);

        var told = Assert.Single(_store.ReadJournal(state.Id), entry => entry.Kind is JournalKind.Correction or JournalKind.Wish);
        Assert.Equal((JournalKind.Wish, "U1", "Also say goodbye."), (told.Kind, told.Ref, told.Text));

        // Told apart, it is no correction: the run needed none.
        var figures = RunFigures.Read(_store, _store.Load(state.Id)!);
        Assert.Equal((0, 1, false, false, false), (figures.Corrections, figures.Wishes, figures.NotToldApart, figures.IsCorrected, figures.IsLeftOut));
        var stats = RunStats.Read(_store, DateTimeOffset.Now, state.RepoPath);
        Assert.Equal("1 of 1 run needed no correction in the last 30 days", stats.Sentence);
    }

    [Fact]
    public async Task A_message_an_implementer_at_work_reads_after_the_end_leaves_the_run_out_of_the_share()
    {
        var agent = new FakeAgent { PassesAtOnce = true, RequestKind = "wish" };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        // While the implementer works on the first, the user writes a second: it reads that as it works.
        var again = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), _store.Load(state.Id)!);
        var written = false;
        agent.During = request =>
        {
            if (written || !request.Prompt.Contains("## What the user asks")) return;
            written = true;
            again.Say("And trim the empty lines.");
        };
        again.Say("Also say goodbye.");
        await again.ContinueAsync(_ct);

        // The first is a wish; of the second no request came, and nobody said what it was. Whether the
        // run needed a correction is not known, so it is not counted as one that did not.
        Assert.Equal(["And trim the empty lines."], agent.Read);
        var told = Assert.Single(_store.ReadJournal(state.Id), entry => entry.Kind is JournalKind.Correction or JournalKind.Wish);
        Assert.Equal((JournalKind.Wish, "U1"), (told.Kind, told.Ref));
        var figures = RunFigures.Read(_store, _store.Load(state.Id)!);
        Assert.Equal((true, true), (figures.NotToldApart, figures.IsLeftOut));
    }

    [Fact]
    public async Task A_request_after_the_end_that_the_implementer_does_not_tell_apart_leaves_the_run_out_of_the_share()
    {
        // As with an own copy of the prompt, which asks for no kind.
        var agent = new FakeAgent { PassesAtOnce = true, RequestKind = "" };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        var loaded = _store.Load(state.Id)!;
        var again = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), loaded);
        again.Say("Trim the empty lines.");
        await again.ContinueAsync(_ct);

        Assert.DoesNotContain(_store.ReadJournal(state.Id), entry => entry.Kind is JournalKind.Correction or JournalKind.Wish);
        var figures = RunFigures.Read(_store, _store.Load(state.Id)!);
        Assert.Equal((true, true), (figures.NotToldApart, figures.IsLeftOut));
        var stats = RunStats.Read(_store, DateTimeOffset.Now, state.RepoPath);
        Assert.Equal((1, 0, ""), (stats.LeftOut, stats.Counted, stats.Sentence));
    }

    [Fact]
    public async Task A_correction_after_the_end_that_was_cut_off_is_told_apart_once_the_run_is_taken_up_again()
    {
        var agent = new FakeAgent { PassesAtOnce = true, RequestKind = "correction" };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        // The process ends while the implementer works on what the user wrote after the end.
        using var cancel = new CancellationTokenSource();
        var loaded = _store.Load(state.Id)!;
        var again = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), loaded);
        agent.During = request =>
        {
            if (request.Prompt.Contains("## What the user asks")) throw Killed(again, cancel);
        };
        again.Say("The greeting is misspelt.");
        await again.ContinueAsync(cancel.Token);
        Assert.Equal(RunStatus.Interrupted, _store.Load(state.Id)!.Status);

        agent.During = null;
        var saved = _store.Load(state.Id)!;
        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), saved).ResumeAsync(_ct);

        // Taken up again, the implementer goes on with it in its session, and what it says it was is kept as before.
        Assert.Equal(RunStatus.Done, saved.Status);
        var told = Assert.Single(_store.ReadJournal(state.Id), entry => entry.Kind is JournalKind.Correction or JournalKind.Wish);
        Assert.Equal((JournalKind.Correction, "U1", "The greeting is misspelt."), (told.Kind, told.Ref, told.Text));
        Assert.True(RunFigures.Read(_store, saved).IsCorrected);
        Assert.False(RunFigures.Read(_store, saved).NotToldApart);

        // The requests of that round are answered now: nothing is kept of them for a later round.
        Assert.False(File.Exists(_store.FilePath(state.Id, "requests.json")));
    }

    [Fact]
    public async Task What_the_user_writes_after_a_cut_off_round_was_taken_up_again_gets_an_id_of_its_own()
    {
        var agent = new FakeAgent { PassesAtOnce = true, RequestKind = "correction" };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        using var cancel = new CancellationTokenSource();
        var again = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), _store.Load(state.Id)!);
        agent.During = request =>
        {
            if (request.Prompt.Contains("## What the user asks")) throw Killed(again, cancel);
        };
        again.Say("The greeting is misspelt.");
        await again.ContinueAsync(cancel.Token);

        // Taken up again, the user writes once more while the review runs: a request of its own, after U1.
        var saved = _store.Load(state.Id)!;
        var resumed = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), saved);
        var written = false;
        agent.During = request =>
        {
            if (written || request.Name != "review") return;
            written = true;
            resumed.Say("The farewell is missing too.");
        };
        await resumed.ResumeAsync(_ct);

        Assert.Equal(RunStatus.Done, saved.Status);
        Assert.Contains("- U2: The farewell is missing too.", agent.Calls.Last(call => call.Prompt.Contains("## What the user asks")).Prompt);
        var told = _store.ReadJournal(state.Id).Where(entry => entry.Kind is JournalKind.Correction or JournalKind.Wish).ToList();
        Assert.Equal([("U1", "The greeting is misspelt."), ("U2", "The farewell is missing too.")], told.Select(entry => (entry.Ref, entry.Text)));
        var figures = RunFigures.Read(_store, saved);
        Assert.Equal((2, false, true), (figures.Corrections, figures.NotToldApart, figures.IsCorrected));
    }

    [Fact]
    public async Task A_request_after_the_end_left_unanswered_when_the_run_is_taken_up_again_leaves_the_run_out_of_the_share()
    {
        var agent = new FakeAgent { PassesAtOnce = true, RequestKind = "correction", GoesOnWithoutAnswers = true };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        using var cancel = new CancellationTokenSource();
        var again = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), _store.Load(state.Id)!);
        agent.During = request =>
        {
            if (request.Prompt.Contains("## What the user asks")) throw Killed(again, cancel);
        };
        again.Say("The greeting is misspelt.");
        await again.ContinueAsync(cancel.Token);

        agent.During = null;
        var saved = _store.Load(state.Id)!;
        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), saved).ResumeAsync(_ct);

        // Taken up again, the implementer said nothing about the request: that is said, as in a round nothing cut off,
        // and whether the run needed a correction is not known.
        Assert.Equal(RunStatus.Done, saved.Status);
        Assert.Contains(_store.ReadJournal(state.Id), entry => entry is { Kind: JournalKind.Open, Ref: "U1", Text: "The implementer gave no answer to this request." });
        Assert.DoesNotContain(_store.ReadJournal(state.Id), entry => entry.Kind is JournalKind.Correction or JournalKind.Wish);
        var figures = RunFigures.Read(_store, saved);
        Assert.Equal((true, true), (figures.NotToldApart, figures.IsLeftOut));
        Assert.Contains("- U1: Implementer: no answer.", File.ReadAllText(_store.FilePath(state.Id, "history.md")));
    }
}
