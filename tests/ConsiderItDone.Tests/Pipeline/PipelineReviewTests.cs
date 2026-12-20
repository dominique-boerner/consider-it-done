using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ConsiderItDone.Core;

namespace ConsiderItDone.Tests;

/// <summary>A run from the task to the pull request text, and the review: its rounds, the findings that stay, and the fixes after it passed.</summary>
public sealed class PipelineReviewTests : PipelineTestBase
{
    [Fact]
    public async Task A_run_goes_from_the_question_to_the_pull_request_text()
    {
        var agent = new FakeAgent();
        var ui = new ScriptedUser();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, ui, state).RunAsync(_ct);

        Assert.Null(state.Error);
        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal(StageStatus.Skipped, state.Stage(StageId.Publish).Status);
        Assert.All(state.Stages.Take(4), stage => Assert.Equal(StageStatus.Done, stage.Status));

        // The user was asked, and the plan was only approved after the answer.
        Assert.Equal(["Which greeting?"], ui.Asked);

        // The reviewer sent the change back once; the implementer fixed it in its own session.
        Assert.Equal(["analysis", "analysis", "implementation", "review", "fix", "review", "fix", "report"], agent.Calls.Names());
        var implementation = agent.Calls.Single(c => c.Name == "implementation");
        var fix = agent.Calls.First(c => c.Name == "fix");

        // What does not block goes to the implementer once the review has passed, and what it changes
        // for it is reviewed once more: the implementer is told so, and to run the whole suite. This
        // one only refuses, so there is nothing to review again, and the journal says so for the report.
        var afterwards = agent.Calls.Last(c => c.Name == "fix");
        Assert.Contains("R2-1", afterwards.Prompt);
        Assert.Contains("A last reviewer checks only what you change for these findings", afterwards.Prompt);
        Assert.Contains("build and run the whole test suite, not only the tests near your change", afterwards.Prompt);
        Assert.DoesNotContain("not only the tests near your change", fix.Prompt);
        Assert.Contains("The reviewer reads your reason in the next round", fix.Prompt);
        Assert.True(fix.Resume);
        Assert.Equal(implementation.SessionId, fix.SessionId);
        Assert.Contains("R1-1", fix.Prompt);

        // The implementer starts from what the analyst read, with a short list of tools: every
        // tool is described anew in every step it takes.
        Assert.Contains("README.md: says where such files go", implementation.Prompt);
        Assert.Contains("Edit", implementation.Tools!);
        Assert.DoesNotContain("Agent", implementation.Tools!);
        Assert.Equal(implementation.Tools!, fix.Tools!);

        // Reviewers start fresh, read only, and never see how the implementer reasoned.
        var reviews = agent.Calls.Where(c => c.Name == "review").ToList();
        Assert.NotEqual(reviews[0].SessionId, reviews[1].SessionId);
        Assert.All(reviews, review =>
        {
            Assert.False(review.Resume);
            Assert.Equal(["Read", "Grep", "Glob"], review.Tools!);
            Assert.DoesNotContain(FakeAgent.Reasoning, review.Prompt);
            Assert.Contains("hello", review.Prompt); // the answer of the user is part of the requirements
        });
        Assert.Contains("R1-1", reviews[1].Prompt);
        Assert.Contains("Implementer (fixed)", reviews[1].Prompt);

        // The journal holds what a human should know, and the reporter gets it.
        var journal = _store.ReadJournal(state.Id);
        Assert.Contains(journal, e => e is { Kind: JournalKind.Question, Text: "Which greeting?" });
        Assert.Contains(journal, e => e is { Kind: JournalKind.Answer, Text: "hello" });
        Assert.Contains(journal, e => e is { Kind: JournalKind.Assumption, Stage: StageId.Implementation });
        Assert.Contains(journal, e => e is { Kind: JournalKind.Finding, Ref: "R1-1" });
        Assert.Contains(journal, e => e is { Kind: JournalKind.Fixed, Ref: "R1-1" });
        Assert.Contains(journal, e => e is { Kind: JournalKind.Finding, Ref: "R2-1" });
        Assert.Contains(journal, e => e is { Kind: JournalKind.Rejected, Ref: "R2-1" });
        Assert.Contains(journal, e => e is { Kind: JournalKind.Note, Text: "The minor findings went to the implementer after the review had passed. It changed nothing for them, so there was nothing to review again." });
        Assert.DoesNotContain(journal, e => e.Text.Contains("not reviewed again"));
        var report = agent.Calls.Single(c => c.Name == "report");
        Assert.Contains("Implementation / Fixed (R1-1)", report.Prompt);

        // It writes from that and from what the implementer said it did, not from reading the change.
        Assert.Contains(FakeAgent.Reasoning, report.Prompt);

        // What the implementer tried itself is in the journal, one note each, and so in what the
        // reporter reads: it is what the steps for a person leave out.
        var tried = journal.Where(e => e.Text.StartsWith("Tried in the worktree:", StringComparison.Ordinal)).ToList();
        Assert.All(tried, e => Assert.Equal((StageId.Implementation, JournalKind.Note), (e.Stage, e.Kind)));
        Assert.Equal(
            ["Tried in the worktree: Ran greeting.txt through cat: it says helo.", "Tried in the worktree: Ran wc -l on greeting.txt: 1 line."],
            tried.Select(e => e.Text));
        Assert.Contains("Implementation / Note: Tried in the worktree: Ran greeting.txt through cat: it says helo.", report.Prompt);
        Assert.Contains("Implementation / Note: Tried in the worktree: Ran wc -l on greeting.txt: 1 line.", report.Prompt);

        // The implementer has to say what it tried, and the reporter what it left for a person: a result
        // without them is refused, and not read as nothing tried or nothing left.
        Assert.Contains("tried", Required(implementation.JsonSchema, "implementation"));
        Assert.Contains("retest", Required(report.JsonSchema, null));

        // The steps for a retest come from the one who built it, and only those it could not try
        // itself. The report itself stays short: the pipeline folds the journal in below it, word for word.
        Assert.Contains("1. Open greeting.txt in the editor you use: it says hello. Needs a person: an app on a display.", report.Prompt);
        Assert.Contains("only a person can try", report.Prompt);
        var text = File.ReadAllText(_store.FilePath(state.Id, "pr.md"));
        Assert.StartsWith("## Changes\n\n- Adds a greeting.\n\n## Retest required\n\n1. ", text);
        Assert.Contains(Texts.RunDetailsStart, text);
        Assert.Contains("- *fixed R1-1:* Spelled it right.", text);
        Assert.EndsWith("</details>\n", text.ReplaceLineEndings("\n"));

        // The result is a branch with two commits and a pull request text; nothing was pushed,
        // and the checkout of the user is as it was.
        Assert.Equal("Add greeting", state.PrTitle);
        Assert.True(File.Exists(_store.FilePath(state.Id, "pr.md")));
        var git = new Git(_repo);
        var commits = await git.LineAsync(_ct, "rev-list", "--count", $"{state.BaseCommit}..{state.Branch}");
        Assert.Equal("2", commits);
        Assert.Equal("hello\n", await git.RunAsync(_ct, "show", $"{state.Branch}:greeting.txt"));
        Assert.False(File.Exists(Path.Combine(_repo, "greeting.txt")));
        Assert.Equal("main", await git.LineAsync(_ct, "branch", "--show-current"));

        // What is on disk is what another surface would read, with how many steps the pull request
        // leaves for a person, so that it can be followed from run to run.
        var saved = _store.Load(state.Id)!;
        Assert.Equal(RunStatus.Done, saved.Status);
        Assert.Equal(2, saved.Stage(StageId.Review).Round);
        Assert.Equal(1, state.RetestSteps);
        Assert.Equal(1, saved.RetestSteps);
        Assert.Contains("\"retest_steps\": 1", File.ReadAllText(_store.FilePath(state.Id, "run.json")));
    }

    [Fact]
    public async Task Findings_that_stay_go_to_the_user_and_can_be_accepted()
    {
        var agent = new FakeAgent { AlwaysBlocking = true };
        var ui = new ScriptedUser { Escalation = EscalationChoice.Accept };
        var config = new CidConfig { MaxReviewRounds = 1 };
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);

        await new Pipeline(_store, config, agent, ui, state).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal(1, ui.Escalations);
        Assert.DoesNotContain(agent.Calls, c => c.Name == "fix");
        Assert.Contains(
            _store.ReadJournal(state.Id),
            e => e.Kind == JournalKind.Human && e.Text.Contains("R1-1"));
    }

    [Fact]
    public async Task What_the_implementer_changes_after_the_review_passed_is_reviewed_on_its_own()
    {
        var agent = new FakeAgent { PassesAtOnce = true };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Null(state.Error);
        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal(["analysis", "analysis", "implementation", "review", "fix", "review", "report"], agent.Calls.Names());

        // The implementer is told that a last reviewer follows, and to run the whole suite.
        var fix = agent.Calls.Single(c => c.Name == "fix").Prompt;
        Assert.Contains("A last reviewer checks only what you change for these findings", fix);
        Assert.Contains("When you are done, build and run the whole test suite, not only the tests near your change", fix);

        // The last reviewer reads only the fix, with the finding it answers and the answer; not the
        // earlier rounds, as a whole round does. It starts fresh and reads only, as every reviewer.
        var last = agent.Calls.Last(c => c.Name == "review");
        Assert.Contains(FakeAgent.ReviewOfTheFixes, last.Prompt);
        Assert.Contains("- R1-1 [minor] greeting.txt: No test", last.Prompt);
        Assert.Contains("Implementer (fixed): Spelled it right.", last.Prompt);
        Assert.DoesNotContain("## Earlier rounds", last.Prompt);
        Assert.DoesNotContain(FakeAgent.Reasoning, last.Prompt);
        Assert.False(last.Resume);
        Assert.Equal(["Read", "Grep", "Glob"], last.Tools!);
        Assert.Contains(_store.FilePath(state.Id, "review-2.diff"), last.Prompt);
        var diff = File.ReadAllText(_store.FilePath(state.Id, "review-2.diff"));
        Assert.Contains("-helo", diff);
        Assert.Contains("+hello", diff);
        Assert.DoesNotContain("new file", diff);
        Assert.True(File.Exists(_store.FilePath(state.Id, "review-2.json")));

        // What it found that does not block is not handed on, and goes to the pull request.
        var journal = _store.ReadJournal(state.Id);
        Assert.Contains(journal, e => e is { Kind: JournalKind.Note }
            && e.Text == "The minor findings went to the implementer after the review had passed. What it changed for them is reviewed once more, on its own.");
        Assert.Contains(journal, e => e is { Kind: JournalKind.Note }
            && e.Text == "The fixes after the review were reviewed in round 2: nothing blocks; 1 minor finding left for the pull request. Read the fixes.");
        Assert.Contains(journal, e => e is { Kind: JournalKind.Finding, Ref: "R2-1" });
        // Each says what it keeps open, as it is read without the finding where a point left open is handed on.
        Assert.Contains(journal, e => e is { Kind: JournalKind.Open, Ref: "R2-1" }
            && e.Text == "Left for the pull request by the review of the fixes after the review, not handed to the implementer: "
            + "[minor] greeting.txt: Short of its finding. The test checks only the first line.");
        Assert.DoesNotContain(journal, e => e is { Kind: JournalKind.Fixed or JournalKind.Rejected, Ref: "R2-1" });
        Assert.DoesNotContain(journal, e => e.Text.Contains("not reviewed again"));
        Assert.Contains("Review / Open (R2-1)", agent.Calls.Single(c => c.Name == "report").Prompt);

        // The count comes first in what the stage says, where Meerkat reads how many findings are left open.
        Assert.Equal(
            (StageStatus.Done, "1 minor finding in the fixes after the review, for the pull request", 2),
            (state.Stage(StageId.Review).Status, state.Stage(StageId.Review).Detail, state.Stage(StageId.Review).Round));
    }

    [Fact]
    public async Task A_fix_after_the_review_that_breaks_something_goes_back_to_the_implementer()
    {
        var agent = new FakeAgent { PassesAtOnce = true, FixBreaksOnce = true };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Null(state.Error);
        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal(
            ["analysis", "analysis", "implementation", "review", "fix", "review", "fix", "review", "report"],
            agent.Calls.Names());

        // It goes back as the findings of any round do, and the whole suite is asked for again.
        var back = agent.Calls.Where(c => c.Name == "fix").Last();
        Assert.Contains("- R2-1 [blocking] greeting.txt:1: Breaks the greeting", back.Prompt);
        Assert.Contains("The reviewer reads your reason in the next round", back.Prompt);
        Assert.Contains("the whole test suite, not only the tests near your change", back.Prompt);
        Assert.Equal((state.ImplementerSession, true), (back.SessionId, back.Resume));

        // The review after it is one of the fixes since the review passed again: both of them, with their answers.
        var last = agent.Calls.Last(c => c.Name == "review");
        Assert.Contains(FakeAgent.ReviewOfTheFixes, last.Prompt);
        Assert.Contains("- R1-1 [minor]", last.Prompt);
        Assert.Contains("- R2-1 [blocking]", last.Prompt);
        Assert.Contains("Implementer (fixed): Put the last line back.", last.Prompt);
        var diff = File.ReadAllText(_store.FilePath(state.Id, "review-3.diff"));
        Assert.Contains("+hello", diff);
        Assert.Contains("+and welcome", diff);
        Assert.DoesNotContain("new file", diff);

        var journal = _store.ReadJournal(state.Id);
        Assert.Contains(journal, e => e is { Kind: JournalKind.Fixed, Ref: "R2-1" });
        Assert.Contains(journal, e => e.Text == "Verification after round 2: Ran the whole test suite: it passes.");
        Assert.Contains(journal, e => e.Text.StartsWith("The fixes after the review were reviewed in round 3: nothing blocks;"));
        Assert.Contains(journal, e => e is { Kind: JournalKind.Open, Ref: "R3-1" });
        Assert.Equal("hello\nand welcome\n", (await new Git(_repo).RunAsync(_ct, "show", $"{state.Branch}:greeting.txt")).ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task A_review_of_the_fixes_after_the_review_counts_against_the_rounds()
    {
        var agent = new FakeAgent { PassesAtOnce = true, FixBreaksOnce = true };
        var ui = new ScriptedUser { Escalation = EscalationChoice.Accept };
        var config = new CidConfig { MaxReviewRounds = 1 };
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);

        await new Pipeline(_store, config, agent, ui, state).RunAsync(_ct);

        // The one round was the one that passed: what the review of the fixes finds that blocks goes to the user.
        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal(1, ui.Escalations);
        Assert.Equal(["analysis", "analysis", "implementation", "review", "fix", "review", "report"], agent.Calls.Names());
        Assert.Contains(_store.ReadJournal(state.Id), e => e is { Kind: JournalKind.Human, Text: "Accepted the change with blocking findings open: R2-1." });
        Assert.Equal((StageStatus.Done, "1 finding left open"), (state.Stage(StageId.Review).Status, state.Stage(StageId.Review).Detail));
    }

    [Fact]
    public async Task Where_nothing_goes_to_the_implementer_after_the_review_nothing_is_reviewed_again()
    {
        var agent = new FakeAgent { PassesAtOnce = true };
        var config = new CidConfig { FixMinorFindings = false };
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);

        await new Pipeline(_store, config, agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal(["analysis", "analysis", "implementation", "review", "report"], agent.Calls.Names());
        Assert.DoesNotContain(_store.ReadJournal(state.Id), e => e.Text.Contains("after the review"));
        Assert.Equal(
            (StageStatus.Done, "1 minor finding", 1),
            (state.Stage(StageId.Review).Status, state.Stage(StageId.Review).Detail, state.Stage(StageId.Review).Round));
    }

    [Fact]
    public async Task What_the_user_writes_during_the_review_of_the_fixes_gets_a_whole_round()
    {
        var agent = new FakeAgent { PassesAtOnce = true };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        var pipeline = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state);
        var told = false;
        (StageStatus, string?)? stood = null;
        agent.During = request =>
        {
            // How the review stands while what was asked is done.
            if (request.Prompt.Contains("## What the user asks")) stood = (state.Stage(StageId.Review).Status, state.Stage(StageId.Review).Detail);
            if (request.Name != "review" || !request.Prompt.Contains(FakeAgent.ReviewOfTheFixes) || told) return;
            told = true;
            pipeline.Say("Trim the empty lines.");
        };

        await pipeline.RunAsync(_ct);

        // What was asked changed the code: the review after it is a whole one, and what it leaves is reviewed on its own again.
        Assert.Null(state.Error);
        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal(
            ["analysis", "analysis", "implementation", "review", "fix", "review", "fix", "review", "fix", "review", "report"],
            agent.Calls.Names());
        var reviews = agent.Calls.Where(c => c.Name == "review").ToList();
        Assert.Equal([false, true, false, true], reviews.Select(review => review.Prompt.Contains(FakeAgent.ReviewOfTheFixes)));
        Assert.Contains("## Earlier rounds", reviews[2].Prompt);
        Assert.Contains("Asked for by the user:", reviews[2].Prompt);

        // The review is not over while what was asked is done: it goes on after it.
        Assert.Equal((StageStatus.Pending, "1 minor finding in the fixes after the review; you asked for more"), stood);

        // The last review is told only what went to the implementer after the review passed the second
        // time, not the rounds and the request before it.
        Assert.Contains("- R3-1 [minor] greeting.txt: No test", reviews[3].Prompt);
        Assert.DoesNotContain("R1-1", reviews[3].Prompt);
        Assert.DoesNotContain("Asked for by the user:", reviews[3].Prompt);
    }

    [Fact]
    public async Task Where_only_the_faults_went_to_the_implementer_after_the_review_the_journal_names_only_them()
    {
        var agent = new FakeAgent
        {
            WritesCode = true,
            Mutants = TwoMutants(),
            PassesAtOnce = true,
            MutantTests = [new MutantTest { File = "tests/SpaceTests.cs", Selector = "SpaceTests" }],
        };
        var config = Measuring();
        config.FixMinorFindings = false;
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);

        await new Pipeline(_store, config, agent, new ScriptedUser(), state, TestRuns([])).RunAsync(_ct);

        // The minor finding of the review stays where it is; the fault goes, and what the implementer changed for it is reviewed.
        Assert.Equal(RunStatus.Done, state.Status);
        var fix = Assert.Single(agent.Calls, call => call.Name == "fix").Prompt;
        Assert.Contains("- M2 [", fix);
        Assert.DoesNotContain("R1-1", fix);
        var last = agent.Calls.Last(call => call.Name == "review").Prompt;
        Assert.Contains(FakeAgent.ReviewOfTheFixes, last);
        Assert.Contains("- M2 [minor]", last);
        Assert.Contains(_store.ReadJournal(state.Id), e => e is { Kind: JournalKind.Note }
            && e.Text == "The faults the tests did not notice went to the implementer after the review had passed. What it changed for them is reviewed once more, on its own.");
    }

    [Fact]
    public async Task Nothing_is_implemented_when_the_user_turns_the_plan_down()
    {
        var agent = new FakeAgent();
        var ui = new ScriptedUser { Plan = new PlanDecision(PlanChoice.Abort) };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, ui, state).RunAsync(_ct);

        Assert.Equal(RunStatus.Aborted, state.Status);
        Assert.DoesNotContain(agent.Calls, c => c.Name == "implementation");
    }

    [Fact]
    public async Task A_failing_agent_fails_the_run_with_its_reason()
    {
        var agent = new FakeAgent { FailOn = "implementation" };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Equal(RunStatus.Failed, state.Status);
        Assert.Contains("boom", state.Error);
        Assert.Equal(StageStatus.Failed, state.Stage(StageId.Implementation).Status);
    }

    [Fact]
    public async Task The_reviewer_of_failure_paths_reviews_each_round_beside_the_other_and_its_findings_reach_the_implementer_with_their_scenario()
    {
        var agent = new FakeAgent
        {
            PassesAtOnce = true,
            FailureFindings =
            [
                new Finding
                {
                    Severity = "blocking", File = "greeting.txt", Line = 1, Title = "Written before it is checked", Detail = "Check the word first.",
                    Scenario = "The write fails half way. The file is left empty. The next run reads an empty greeting.",
                },
                new Finding { Severity = "minor", File = "greeting.txt", Title = "Could race", Detail = "Two could write it.", Scenario = " " },
            ],
        };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);

        // After the general reviewer, in each round of the whole change, read only and in a session of its own.
        var names = agent.Calls.Select(call => call.Name).ToList();
        Assert.Equal(["analysis", "analysis", "implementation", "review", "review-failures", "fix", "review", "review-failures", "fix", "report"], names);
        var first = agent.Calls.First(call => call.Name == "review-failures");
        Assert.DoesNotContain("Edit", first.Tools!);
        Assert.NotEqual(agent.Calls.First(call => call.Name == "review").SessionId, first.SessionId);
        Assert.Contains("You ask only", first.Prompt);
        Assert.Contains("review-1.diff", first.Prompt);
        Assert.Contains("Which greeting?", first.Prompt);
        Assert.Contains("\"scenario\"", first.JsonSchema);
        Assert.EndsWith(Path.Combine("logs", "review-1-failures.jsonl"), first.LogPath);

        // Its finding goes on with the round's, numbered after them and with its scenario; the one without one is a guess, and dropped.
        var fix = agent.Calls.First(call => call.Name == "fix");
        Assert.Contains("- R1-2 [blocking] greeting.txt:1: Written before it is checked", fix.Prompt);
        Assert.Contains("  Scenario: The write fails half way. The file is left empty. The next run reads an empty greeting.", fix.Prompt);
        Assert.DoesNotContain("Could race", fix.Prompt);
        var kept = JsonSerializer.Deserialize<ReviewResult>(File.ReadAllText(_store.FilePath(state.Id, "review-1.json")), Json.Indented)!;
        Assert.Equal(["R1-1", "R1-2"], kept.Findings.Select(finding => finding.Id));
        var journal = _store.ReadJournal(state.Id).Select(entry => entry.Text).ToList();
        Assert.Contains(journal, text => text.StartsWith("[blocking] greeting.txt:1: Written before it is checked. Check the word first. Scenario: The write fails", StringComparison.Ordinal));
        Assert.Contains("The reviewer of failure paths, races and stale state named 1 finding without a scenario; left out as a guess.", journal);
        Assert.Contains(_store.ReadChat(state.Id), entry => entry.Agent == "review-failures" && entry.Text.StartsWith("A write that fails half way.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_repository_that_turns_the_reviewer_of_failure_paths_off_is_reviewed_by_the_other_alone()
    {
        File.WriteAllText(Path.Combine(_repo, ".cid.json"), "{ \"failure_review\": false }");
        await new Git(_repo).RunAsync(_ct, "add", ".cid.json");
        await new Git(_repo).RunAsync(_ct, "commit", "-q", "-m", "No failure review");
        var config = CidConfig.Load(_store, _repo);
        Assert.False(config.FailureReview);
        var agent = new FakeAgent();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);

        await new Pipeline(_store, config, agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        Assert.DoesNotContain(agent.Calls, call => call.Name == "review-failures");
        Assert.True(new CidConfig().FailureReview);
    }

    [Fact]
    public void The_reviewer_of_failure_paths_asks_for_a_scenario_and_says_quickly_where_there_is_nothing_of_the_kind()
    {
        var prompt = Regex.Replace(Prompts.BuiltIn("review-failures"), @"\s+", " ");
        foreach (var asked in new[] { "fails half way", "Two at once", "go stale", "which one wins", "Retries, timeouts and cancellation" })
            Assert.Contains(asked, prompt);
        Assert.Contains("say \"Nothing of this kind here.\" and return no findings", prompt);
        Assert.Contains("A finding without a scenario you can write down is a guess: leave it out.", prompt);
        Assert.Contains("A slow or unreachable network, a remote service that answers late, a process the user ends, a click while something is still on its way, and two windows or terminals of the same user are normal use", prompt);
        Assert.Contains("review-failures", Prompts.Names);
    }
}
