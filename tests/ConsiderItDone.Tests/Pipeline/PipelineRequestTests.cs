using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ConsiderItDone.Core;

namespace ConsiderItDone.Tests;

/// <summary>What the user writes while a run works and after its end, and the implementer's questions.</summary>
public sealed class PipelineRequestTests : PipelineTestBase
{
    [Fact]
    public async Task The_run_is_also_told_as_a_conversation()
    {
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), new FakeAgent(), new ScriptedUser(), state).RunAsync(_ct);

        var chat = _store.ReadChat(state.Id).ToList();
        var said = chat.Select(entry => (entry.Kind, entry.Agent, entry.Text)).ToList();

        // What each agent says while it works, by the name of its call.
        Assert.Contains((ChatKind.Said, "analysis", "Looking at analysis."), said);
        Assert.Contains((ChatKind.Said, "review", "Looking at review."), said);

        // The question with its choices, and the answer after it, in that order.
        var question = chat.Single(entry => entry.Kind == ChatKind.Question);
        Assert.Equal(("analysis", "Which greeting?\n\nIt is the content."), (question.Agent, question.Text));
        Assert.Equal(["hello", "hi"], question.Options!);
        Assert.Equal((ChatKind.You, "hello"), (chat[chat.IndexOf(question) + 1].Kind, chat[chat.IndexOf(question) + 1].Text));

        // The plan as the analyst would say it, and what the user said to it.
        var plan = chat.First(entry => entry is { Kind: ChatKind.Result, Agent: "analysis" });
        Assert.Equal("A file greeting.txt that says hello.\n\nDecisions:\n- One file for the greeting, not a line in README.md\n\n1. Write greeting.txt with the word hello", plan.Text);
        Assert.Equal("Approved the plan.", chat[chat.IndexOf(plan) + 1].Text);

        // What the agents hand back, in words, and the user's last word.
        Assert.Contains((ChatKind.Result, "implementation", FakeAgent.Reasoning), said);
        Assert.Contains((ChatKind.Result, "review", "Read it.\n\n1 blocking finding."), said);
        Assert.Contains((ChatKind.Result, "fix", "I fixed 1 finding."), said);
        Assert.Contains((ChatKind.Result, "report", "The pull request is written: Add greeting"), said);
        Assert.Equal((ChatKind.Decided, "Keep it local."), (chat[^1].Kind, chat[^1].Text));
        Assert.Equal(chat.OrderBy(entry => entry.Time).Select(entry => entry.Text), chat.Select(entry => entry.Text));
    }

    [Fact]
    public async Task What_the_user_writes_goes_to_the_implementer_at_work()
    {
        var agent = new FakeAgent();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        var pipeline = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state);
        var told = false;
        agent.During = request =>
        {
            if (request.Name != "implementation" || told) return;
            told = true;
            pipeline.Say("  Use a capital H.  ");
        };

        await pipeline.RunAsync(_ct);

        // It reads the letter while it works, and nothing else follows from it.
        Assert.Equal(["Use a capital H."], agent.Read);
        Assert.DoesNotContain(agent.Calls, call => call.Prompt.Contains("## What the user asks"));
        Assert.Equal(["analysis", "analysis", "implementation", "review", "fix", "review", "fix", "report"], agent.Calls.Names());

        // Only the analyst and the implementer take letters: the others cannot act on one.
        Assert.All(agent.Calls, call => Assert.Equal(call.Name is "analysis" or "implementation" or "fix", call.Inbox is not null));

        // The letter stands in the conversation and in the journal, where it was written.
        Assert.Contains(_store.ReadChat(state.Id), entry => entry is { Kind: ChatKind.You, Text: "Use a capital H.", Stage: StageId.Implementation });
        Assert.Contains(_store.ReadJournal(state.Id), entry => entry is { Kind: JournalKind.Human, Text: "Wrote to the run: Use a capital H." });
    }

    [Fact]
    public async Task What_the_user_writes_during_the_review_is_done_and_reviewed()
    {
        var agent = new FakeAgent { PassesAtOnce = true };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        var pipeline = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state);
        agent.During = request =>
        {
            if (request.Name == "review" && agent.Calls.Count(call => call.Name == "review") == 1) pipeline.Say("Trim the empty lines.");
        };

        await pipeline.RunAsync(_ct);

        // The reviewer cannot act on it: the implementer does it, in its own session, and the review follows again.
        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal(["analysis", "analysis", "implementation", "review", "fix", "review", "fix", "report"], agent.Calls.Names());
        var implementation = agent.Calls.Single(c => c.Name == "implementation");
        var request = agent.Calls.First(c => c.Name == "fix");
        Assert.Contains("- U1: Trim the empty lines.", request.Prompt);
        Assert.True(request.Resume);
        Assert.Equal(implementation.SessionId, request.SessionId);
        Assert.Contains("Asked for by the user:", agent.Calls.Where(c => c.Name == "review").Last().Prompt);

        // The implementer's answer is its reply in the conversation, and in the journal.
        Assert.Contains(_store.ReadChat(state.Id), entry => entry is { Kind: ChatKind.Result, Agent: "fix", Text: "Trimmed the empty lines." });
        Assert.Contains(_store.ReadJournal(state.Id), entry => entry is { Kind: JournalKind.Fixed, Ref: "U1" });
        Assert.Contains("asked for", File.ReadAllText(Path.Combine(state.WorktreePath, "greeting.txt")));

        // Written while the run worked, it is neither a correction nor a wish: the run had not said done yet.
        Assert.DoesNotContain(_store.ReadJournal(state.Id), entry => entry.Kind is JournalKind.Correction or JournalKind.Wish);
        var figures = RunFigures.Read(_store, state);
        Assert.Equal((0, 0, false), (figures.Corrections, figures.Wishes, figures.NotToldApart));
    }

    [Fact]
    public async Task What_the_user_writes_instead_of_deciding_on_the_pull_request_comes_first()
    {
        var agent = new FakeAgent { PassesAtOnce = true };
        var ui = new ScriptedUser();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        var pipeline = new Pipeline(_store, new CidConfig(), agent, ui, state);
        ui.AtPublish = () => pipeline.Say("Add a line at the end.");

        await pipeline.RunAsync(_ct);

        // The question is taken back; what was asked is done, reviewed and written up, and then the question comes again.
        Assert.Equal(2, ui.Publishes);
        Assert.Equal(
            ["analysis", "analysis", "implementation", "review", "fix", "review", "report", "fix", "review", "fix", "review", "report"],
            agent.Calls.Names());
        Assert.Contains("- U1: Add a line at the end.", agent.Calls.Where(call => call.Name != "review-failures").ElementAt(7).Prompt);
        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal(StageStatus.Skipped, state.Stage(StageId.Publish).Status);
    }

    [Fact]
    public async Task What_the_user_writes_instead_of_deciding_and_changes_nothing_is_answered_without_another_review()
    {
        var agent = new FakeAgent { PassesAtOnce = true, DoesWhatIsAsked = false };
        var ui = new ScriptedUser();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        var pipeline = new Pipeline(_store, new CidConfig(), agent, ui, state);
        ui.AtPublish = () => pipeline.Say("Is the last line trimmed?");

        await pipeline.RunAsync(_ct);

        // The change is the one that was reviewed: the answer goes to the report, and the question comes again.
        Assert.Equal(2, ui.Publishes);
        Assert.Equal(
            ["analysis", "analysis", "implementation", "review", "fix", "review", "report", "fix", "report"],
            agent.Calls.Names());
        Assert.Contains("- U1: Is the last line trimmed?", agent.Calls.Where(call => call.Name != "review-failures").ElementAt(7).Prompt);
        Assert.Equal(1, agent.Calls.Count(call => call.Name == "review-failures"));
        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal(StageStatus.Done, state.Stage(StageId.Review).Status);
    }

    [Fact]
    public async Task What_the_user_asks_after_the_end_is_done_reviewed_and_written_up()
    {
        // A reporter that leaves no step leaves nothing for a person.
        var agent = new FakeAgent { PassesAtOnce = true, RetestSteps = -1 };
        var ui = new ScriptedUser();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        await new Pipeline(_store, new CidConfig(), agent, ui, state).RunAsync(_ct);
        Assert.Equal(0, _store.Load(state.Id)!.RetestSteps);
        var before = agent.Calls.Count;
        var session = state.ImplementerSession;
        Assert.NotNull(session);

        // Taken up again from what is on disk, as after a restart.
        var loaded = _store.Load(state.Id)!;
        var again = new Pipeline(_store, new CidConfig(), agent, ui, loaded);
        again.Say("Trim the empty lines.");
        agent.RetestSteps = 2;
        await again.ContinueAsync(_ct);

        // The report written again counts the steps of the pull request as it stands now.
        Assert.Equal(2, _store.Load(state.Id)!.RetestSteps);
        Assert.Equal(RunStatus.Done, loaded.Status);
        Assert.Equal(["fix", "review", "fix", "review", "report"], agent.Calls.Skip(before).Names());
        var request = agent.Calls[before];
        Assert.Equal((session, true), (request.SessionId, request.Resume));
        Assert.Contains("- U1: Trim the empty lines.", request.Prompt);
        Assert.Equal(2, ui.Publishes);

        // The reviewer after the request is told what the rounds before the end found, and that stays on disk.
        var review = agent.Calls[before + 1].Prompt;
        Assert.Contains("Round 1:", review);
        Assert.Contains("Asked for by the user:", review);
        Assert.Contains("Round 1:", File.ReadAllText(_store.FilePath(state.Id, "history.md")));

        // The ids of what the user asks go on where they left off, and the report knows what was built.
        var third = new Pipeline(_store, new CidConfig(), agent, ui, _store.Load(state.Id)!);
        third.Say("And a final newline.");
        await third.ContinueAsync(_ct);
        Assert.Contains("- U2: And a final newline.", agent.Calls.Last(c => c.Prompt.Contains("## What the user asks")).Prompt);
        Assert.Contains(FakeAgent.Reasoning, agent.Calls.Last(c => c.Name == "report").Prompt);
    }

    [Fact]
    public async Task A_question_after_the_end_is_answered_and_nothing_else_happens()
    {
        // It gives a lesson with its answer all the same, which an answer that changed nothing has none of.
        var agent = new FakeAgent { PassesAtOnce = true, DoesWhatIsAsked = false, Lesson = Lesson, RequestKind = "correction" };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        // As after a pull request: the worktree is gone and the stages are done.
        await Worktrees.RemoveAsync(state, _ct);
        state.PrUrl = "https://example.invalid/pull/1";
        _store.Save(state);
        var before = agent.Calls.Count;
        var reviewRounds = state.Stage(StageId.Review).Round;

        var ui = new ScriptedUser();
        var again = new Pipeline(_store, new CidConfig(), agent, ui, state);
        again.Say("Are empty lines trimmed?");
        await again.ContinueAsync(_ct);

        // The implementer answers in its worktree, which is there again for that and gone after it. Nothing is proposed as a rule.
        Assert.Null(state.Error);
        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal(["fix"], agent.Calls.Skip(before).Names());
        Assert.Empty(ui.Proposed);
        Assert.Equal(reviewRounds, state.Stage(StageId.Review).Round);
        Assert.False(Directory.Exists(state.WorktreePath));
        Assert.Contains(_store.ReadChat(state.Id), entry => entry is { Kind: ChatKind.Result, Agent: "fix", Text: "It trims them already, in Tail()." });
    }

    [Fact]
    public void The_implementer_may_say_what_a_request_was_and_a_finding_needs_no_such_thing()
    {
        foreach (var schema in new[] { Schemas.Fix, Schemas.Implementer })
        {
            var json = JsonNode.Parse(schema)!;
            var fix = json["properties"]!["fix"] ?? json;
            var items = fix["properties"]!["responses"]!["items"]!;
            Assert.Equal(["correction", "wish"], items["properties"]!["kind"]!["enum"]!.AsArray().Select(value => value!.GetValue<string>()));
            Assert.DoesNotContain("kind", items["required"]!.AsArray().Select(value => value!.GetValue<string>()));
        }
    }

    [Fact]
    public async Task The_implementer_stops_to_ask_where_the_code_contradicts_the_task()
    {
        var agent = new FakeAgent { StopsToAsk = true };
        var ui = new ScriptedUser();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, ui, state).RunAsync(_ct);

        // Asked like the analyst's questions, and answered in the same session, where it goes on.
        Assert.Equal(["Which greeting?", "Bytes or lines?"], ui.Asked);
        var implementations = agent.Calls.Where(c => c.Name == "implementation").ToList();
        Assert.Equal(2, implementations.Count);
        Assert.Equal((implementations[0].SessionId, true), (implementations[1].SessionId, implementations[1].Resume));
        Assert.Contains("Q: Bytes or lines?\nA: hello", implementations[1].Prompt);

        // It stands in the journal and in the conversation as the implementer's question.
        Assert.Contains(_store.ReadJournal(state.Id), entry => entry is { Stage: StageId.Implementation, Kind: JournalKind.Question, Text: "Bytes or lines?" });
        var question = _store.ReadChat(state.Id).Single(entry => entry is { Kind: ChatKind.Question, Agent: "implementation" });
        Assert.Equal(["Lines", "Bytes"], question.Options!);
        Assert.Equal(RunStatus.Done, state.Status);
    }

    [Fact]
    public async Task A_letter_waits_in_the_mailbox_until_it_is_taken()
    {
        var mailbox = new Mailbox();
        var arrival = mailbox.Arrival;
        Assert.False(arrival.IsCompleted);

        mailbox.Post("one");
        mailbox.Post("two");
        Assert.True(arrival.IsCompleted);
        Assert.Equal(["one", "two"], mailbox.TakeAll());
        Assert.False(mailbox.HasMail);
        Assert.False(mailbox.Arrival.IsCompleted);

        // What could not be handed over goes back in front of what came since.
        mailbox.Post("three");
        mailbox.PutBack(["two"]);
        Assert.Equal(["two", "three"], mailbox.TakeAll());
        await Task.CompletedTask;
    }
}
