using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ConsiderItDone.Core;

namespace ConsiderItDone.Tests;

public sealed class PipelineTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cid-tests", Guid.NewGuid().ToString("N")[..8]);
    private readonly string _repo;
    private readonly RunStore _store;
    private readonly CancellationToken _ct = CancellationToken.None;

    public PipelineTests()
    {
        _repo = Path.Combine(_root, "repo");
        _store = new RunStore(Path.Combine(_root, "home"));
        Directory.CreateDirectory(_repo);
        var git = new Git(_repo);
        git.RunAsync(_ct, "init", "-q", "-b", "main").Wait();
        git.RunAsync(_ct, "config", "user.name", "Test").Wait();
        git.RunAsync(_ct, "config", "user.email", "test@example.invalid").Wait();
        git.RunAsync(_ct, "config", "commit.gpgsign", "false").Wait();
        File.WriteAllText(Path.Combine(_repo, "README.md"), "# Test\n");
        git.CommitAllAsync("Initial commit", _ct).Wait();
    }

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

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
        Assert.Equal(["analysis", "analysis", "implementation", "review", "fix", "review", "fix", "report"], agent.Calls.Select(c => c.Name));
        var implementation = agent.Calls.Single(c => c.Name == "implementation");
        var fix = agent.Calls.First(c => c.Name == "fix");

        // What does not block goes to the implementer once the review has passed, and what it changes
        // for it is reviewed once more: the implementer is told so, and to run the whole suite. This
        // one only refuses, so there is nothing to review again, and the journal says so for the report.
        var afterwards = agent.Calls.Last(c => c.Name == "fix");
        Assert.Contains("R2-1", afterwards.Prompt);
        Assert.Contains("A last reviewer checks only what you change for these findings", afterwards.Prompt);
        Assert.Contains("build and run the whole test suite, not only the tests near your change", afterwards.Prompt);
        Assert.DoesNotContain("the whole test suite", fix.Prompt);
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

        // The implementer has to say what it tried, and the reporter how many steps it left: a result
        // without them is refused, and not read as nothing tried or nothing left.
        Assert.Contains("tried", Required(implementation.JsonSchema, "implementation"));
        Assert.Contains("retest_steps", Required(report.JsonSchema, null));

        // The steps for a retest come from the one who built it, and only those it could not try
        // itself. The report itself stays short: the pipeline folds the journal in below it, word for word.
        Assert.Contains("1. Open greeting.txt in the editor you use: it says hello. Needs a person: an app on a display.", report.Prompt);
        Assert.Contains("only a person can try", report.Prompt);
        var text = File.ReadAllText(_store.FilePath(state.Id, "pr.md"));
        Assert.StartsWith("## Summary", text);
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

    /// <summary>What a schema an agent was given requires of its result: of the object named, where the result is inside one.</summary>
    private static List<string?> Required(string schema, string? property)
    {
        var root = JsonDocument.Parse(schema).RootElement;
        var result = property is null ? root : root.GetProperty("properties").GetProperty(property);
        return result.GetProperty("required").EnumerateArray().Select(name => name.GetString()).ToList();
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
        Assert.Equal(["analysis", "analysis", "implementation", "review", "fix", "review", "report"], agent.Calls.Select(c => c.Name));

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
            agent.Calls.Select(c => c.Name));

        // It goes back as the findings of any round do, and the whole suite is asked for again.
        var back = agent.Calls.Where(c => c.Name == "fix").Last();
        Assert.Contains("- R2-1 [blocking] greeting.txt:1: Breaks the greeting", back.Prompt);
        Assert.Contains("The reviewer reads your reason in the next round", back.Prompt);
        Assert.Contains("the whole test suite", back.Prompt);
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
        Assert.Equal(["analysis", "analysis", "implementation", "review", "fix", "review", "report"], agent.Calls.Select(c => c.Name));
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
        Assert.Equal(["analysis", "analysis", "implementation", "review", "report"], agent.Calls.Select(c => c.Name));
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
            agent.Calls.Select(c => c.Name));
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
    public async Task A_checkout_that_is_behind_can_start_from_the_main_branch_of_the_remote()
    {
        // A remote whose main branch has a commit this checkout lacks, as after a colleague pushed.
        var remote = Path.Combine(_root, "remote.git");
        var git = new Git(_repo);
        await git.RunAsync(_ct, "clone", "-q", "--bare", _repo, remote);
        await git.RunAsync(_ct, "remote", "add", "origin", remote);
        await git.RunAsync(_ct, "fetch", "-q", "origin");
        File.WriteAllText(Path.Combine(_repo, "newer.txt"), "newer\n");
        await git.CommitAllAsync("Newer work", _ct);
        await git.RunAsync(_ct, "push", "-q", "origin", "main");
        await git.RunAsync(_ct, "reset", "-q", "--hard", "HEAD~1");
        await git.RunAsync(_ct, "switch", "-q", "-c", "old-branch");

        var points = await StartPoints.FindAsync(_repo, new CidConfig(), _ct);

        Assert.False(points.Agree);
        Assert.Equal(1, points.Behind);
        Assert.Equal("old-branch", points.Here.BaseBranch);
        Assert.Equal("origin/main", points.Remote!.Ref);
        Assert.Equal("main", points.Remote.BaseBranch);

        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct, points.Remote);

        Assert.Equal("main", state.BaseBranch);
        Assert.True(File.Exists(Path.Combine(state.WorktreePath, "newer.txt")));
        Assert.False(File.Exists(Path.Combine(_repo, "newer.txt")));
    }

    /// <summary>Gives the repository a remote with its main branch, as GitHub would be.</summary>
    private async Task<Git> WithRemoteAsync()
    {
        var git = new Git(_repo);
        await git.RunAsync(_ct, "clone", "-q", "--bare", _repo, Path.Combine(_root, "remote.git"));
        await git.RunAsync(_ct, "remote", "add", "origin", Path.Combine(_root, "remote.git"));
        await git.RunAsync(_ct, "fetch", "-q", "origin");
        return git;
    }

    /// <summary>What another run or a colleague pushes to the main branch meanwhile.</summary>
    private async Task<string> PushToMainAsync(Git git, string file, string content, string subject)
    {
        File.WriteAllText(Path.Combine(_repo, file), content);
        await git.CommitAllAsync(subject, _ct);
        await git.RunAsync(_ct, "push", "-q", "origin", "main");
        return await git.LineAsync(_ct, "rev-parse", "HEAD");
    }

    [Fact]
    public async Task What_came_in_on_the_main_branch_meanwhile_is_taken_in_before_the_review()
    {
        var git = await WithRemoteAsync();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        var tip = await PushToMainAsync(git, "other.txt", "other\n", "Add another file");
        var agent = new FakeAgent();

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Null(state.Error);
        Assert.Equal(RunStatus.Done, state.Status);

        // The implementer is told what came in, builds and tests it with its change, and the review comes after.
        var names = agent.Calls.Select(c => c.Prompt.Contains("## What came in on") ? "catch-up" : c.Name).ToList();
        Assert.Equal(["analysis", "analysis", "implementation", "catch-up", "review", "fix", "review", "fix", "report"], names);
        var catchUp = agent.Calls.Single(c => c.Prompt.Contains("## What came in on"));
        Assert.Contains("Add another file", catchUp.Prompt);
        Assert.Contains("It went in without a conflict.", catchUp.Prompt);
        Assert.True(catchUp.Resume);
        Assert.Equal(agent.Calls.Single(c => c.Name == "implementation").SessionId, catchUp.SessionId);

        // Nobody had the branch yet, so it was rebased: a line on top of what came in.
        Assert.Equal(tip, state.BaseCommit);
        Assert.Equal("0", await git.LineAsync(_ct, "rev-list", "--merges", "--count", $"{tip}..{state.Branch}"));
        Assert.Equal(0, (await git.TryRunAsync(_ct, "merge-base", "--is-ancestor", tip, state.Branch)).Code);

        // The reviewer sees the change of the run alone, against what is on the main branch now.
        Assert.DoesNotContain("other.txt", File.ReadAllText(_store.FilePath(state.Id, "review-1.diff")));
        Assert.Contains(_store.ReadChat(state.Id), entry => entry is { Kind: ChatKind.Note }
            && entry.Text == "Brought the branch up to date: 1 commit came in on origin/main, and the branch was rebased onto it without a conflict.");
        Assert.Contains(_store.ReadJournal(state.Id), entry => entry.Text == "Verification after bringing the branch up to date: Built it and ran the tests: they pass.");
    }

    [Fact]
    public async Task A_conflict_with_what_came_in_is_merged_and_resolved_by_the_implementer()
    {
        var git = await WithRemoteAsync();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        var tip = await PushToMainAsync(git, "greeting.txt", "hallo\n", "Greet in German");
        var resolved = false;
        var agent = new FakeAgent
        {
            CatchesUp = worktree =>
            {
                resolved = Texts.HasConflictMarkers(Path.Combine(worktree, "greeting.txt"));
                File.WriteAllText(Path.Combine(worktree, "greeting.txt"), "hello\n");
            },
        };

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Null(state.Error);
        Assert.Equal(RunStatus.Done, state.Status);
        Assert.True(resolved);
        var catchUp = agent.Calls.Single(c => c.Prompt.Contains("## What came in on"));
        Assert.Contains("## Conflicts", catchUp.Prompt);
        Assert.Contains("- greeting.txt", catchUp.Prompt);

        // A rebase would have stopped at the conflict: what came in was merged, and its resolution ends the merge.
        Assert.Equal(tip, state.BaseCommit);
        Assert.Equal("1", await git.LineAsync(_ct, "rev-list", "--merges", "--count", $"{tip}..{state.Branch}"));
        Assert.Equal("hello", (await git.LineAsync(_ct, "show", $"{state.Branch}:greeting.txt")).Trim());
        Assert.Contains(_store.ReadJournal(state.Id), entry => entry.Text
            == "Brought the branch up to date: 1 commit came in on origin/main. Merging it left conflicts in greeting.txt, which the implementer resolved.");
    }

    [Fact]
    public async Task A_conflict_left_unresolved_ends_the_run()
    {
        var git = await WithRemoteAsync();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        await PushToMainAsync(git, "greeting.txt", "hallo\n", "Greet in German");

        await new Pipeline(_store, new CidConfig(), new FakeAgent(), new ScriptedUser(), state).RunAsync(_ct);

        Assert.Equal(RunStatus.Failed, state.Status);
        Assert.Equal("The implementer left conflict markers in greeting.txt after merging origin/main.", state.Error);
    }

    [Fact]
    public async Task What_came_in_while_the_user_decided_is_taken_in_and_reviewed_before_the_push()
    {
        var git = await WithRemoteAsync();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        var reports = 0;
        var agent = new FakeAgent
        {
            PassesAtOnce = true,
            CatchesUp = worktree => File.WriteAllText(Path.Combine(worktree, "greeting.txt"), "hello\n"),
            During = request =>
            {
                if (request.Name != "report") return;

                // While the user reads the pull request, a colleague pushes; the second report is as far as this test goes.
                if (++reports == 1) PushToMainAsync(git, "greeting.txt", "hallo\n", "Greet in German").GetAwaiter().GetResult();
                else throw new OperationCanceledException();
            },
        };
        var ui = new ScriptedUser { Publishing = PublishChoice.Publish };

        await new Pipeline(_store, new CidConfig(), agent, ui, state).RunAsync(_ct);

        // Asked once: the change came back to the review and the report, and would then be pushed as the user said.
        Assert.Equal(RunStatus.Aborted, state.Status);
        Assert.Equal(1, ui.Publishes);
        var names = agent.Calls.Select(c => c.Prompt.Contains("## What came in on") ? "catch-up" : c.Name).ToList();
        Assert.Equal(["report", "catch-up", "review"], names.Skip(names.IndexOf("report")).Take(3));
        Assert.Equal(2, names.Count(name => name == "report"));
        Assert.Single(_store.ReadChat(state.Id), entry => entry is { Kind: ChatKind.Decided, Text: "Push and open the pull request." });
        Assert.Equal("", await git.LineAsync(_ct, "ls-remote", "--heads", "origin", state.Branch));
    }

    private const string PrUrl = "https://github.com/example/repo/pull/1";

    /// <summary>A run that is done, whose branch was pushed and its pull request opened, as on the user's word.</summary>
    private async Task<RunState> PublishedAsync(Git git, FakeAgent agent)
    {
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);
        Assert.Equal(RunStatus.Done, state.Status);
        await git.RunAsync(_ct, "push", "-q", "origin", state.Branch);
        await Worktrees.RemoveAsync(state, _ct);
        state.PrUrl = PrUrl;
        state.Stage(StageId.Publish).Status = StageStatus.Done;
        state.Stage(StageId.Publish).Detail = PrUrl;
        _store.Save(state);
        return state;
    }

    /// <summary>The branch of a run as the remote has it, which is what the pull request shows.</summary>
    private Git Remote() => new(Path.Combine(_root, "remote.git"));

    [Fact]
    public async Task A_pull_request_with_conflicts_with_what_was_merged_since_is_brought_up_to_date_reviewed_and_pushed()
    {
        var git = await WithRemoteAsync();
        var agent = new FakeAgent
        {
            PassesAtOnce = true,
            CatchesUp = worktree => File.WriteAllText(Path.Combine(worktree, "greeting.txt"), "hello\n"),
        };
        var published = await PublishedAsync(git, agent);

        // Another pull request is merged meanwhile, and it wrote the same file.
        var tip = await PushToMainAsync(git, "greeting.txt", "hallo\n", "Greet in German");
        var before = agent.Calls.Count;
        var gh = new FakeGh();
        var run = _store.Load(published.Id)!;

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), run, gh: gh.RunAsync).UpdateAsync(_ct);

        Assert.Null(run.Error);
        Assert.Equal(RunStatus.Done, run.Status);

        // The implementer resolved the conflicts in its session; as that changed the change, it was
        // reviewed and written up again, and nobody was asked before the push: the pull request is open.
        var names = agent.Calls.Skip(before).Select(c => c.Prompt.Contains("## What came in on") ? "catch-up" : c.Name).ToList();
        Assert.Equal(["catch-up", "review", "fix", "report"], names);
        Assert.Contains("- greeting.txt", agent.Calls[before].Prompt);
        Assert.Equal((published.ImplementerSession, true), (agent.Calls[before].SessionId, agent.Calls[before].Resume));

        // The pull request has what came in, merged, with the conflict resolved, and its new text.
        Assert.Equal(tip, run.BaseCommit);
        Assert.Equal(0, (await Remote().TryRunAsync(_ct, "merge-base", "--is-ancestor", tip, run.Branch)).Code);
        Assert.Equal("hello", (await Remote().LineAsync(_ct, "show", $"{run.Branch}:greeting.txt")).Trim());
        Assert.Equal(["pr view", "pr edit"], gh.Calls);
        Assert.Contains(_store.ReadJournal(run.Id), entry => entry.Text
            == "Brought the branch up to date: 1 commit came in on origin/main. Merging it left conflicts in greeting.txt, which the implementer resolved.");
        Assert.Contains(_store.ReadJournal(run.Id), entry => entry.Text == $"Pushed the new commits to {PrUrl} and updated its text.");
        Assert.Equal((StageStatus.Done, PrUrl), (run.Stage(StageId.Publish).Status, run.Stage(StageId.Publish).Detail));
        Assert.False(Directory.Exists(run.WorktreePath));
    }

    [Fact]
    public async Task What_the_user_writes_while_the_pull_request_is_brought_up_to_date_is_told_apart_as_after_the_end()
    {
        var git = await WithRemoteAsync();
        var agent = new FakeAgent { PassesAtOnce = true, RequestKind = "correction" };
        var published = await PublishedAsync(git, agent);
        var run = _store.Load(published.Id)!;
        var pipeline = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), run, gh: new FakeGh().RunAsync);

        // Nothing came in, so no implementer is at work to read it: it is a request of its own.
        pipeline.Say("The greeting is misspelt.");
        await pipeline.UpdateAsync(_ct);

        // The run was done before: what the implementer calls a correction counts against it.
        Assert.Null(run.Error);
        Assert.Equal(RunStatus.Done, run.Status);
        var told = Assert.Single(_store.ReadJournal(run.Id), entry => entry.Kind is JournalKind.Correction or JournalKind.Wish);
        Assert.Equal((JournalKind.Correction, "U1", "The greeting is misspelt."), (told.Kind, told.Ref, told.Text));
        Assert.True(RunFigures.Read(_store, run).IsCorrected);
    }

    [Fact]
    public async Task What_was_merged_since_without_a_conflict_is_pushed_to_the_pull_request_without_another_review()
    {
        var git = await WithRemoteAsync();
        var agent = new FakeAgent { PassesAtOnce = true };
        var published = await PublishedAsync(git, agent);
        var pushed = await Remote().LineAsync(_ct, "rev-parse", published.Branch);
        var tip = await PushToMainAsync(git, "other.txt", "other\n", "Add another file");
        var before = agent.Calls.Count;
        var gh = new FakeGh();
        var run = _store.Load(published.Id)!;

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), run, gh: gh.RunAsync).UpdateAsync(_ct);

        // The implementer built and tested the two together and changed nothing: the change is the one reviewed.
        Assert.Null(run.Error);
        Assert.Equal(RunStatus.Done, run.Status);
        Assert.Equal(["catch-up"], agent.Calls.Skip(before).Select(c => c.Prompt.Contains("## What came in on") ? "catch-up" : c.Name));
        Assert.Equal(0, (await Remote().TryRunAsync(_ct, "merge-base", "--is-ancestor", tip, run.Branch)).Code);

        // What was pushed before stays: the branch of a pull request is merged into, not rebased.
        Assert.Equal(0, (await Remote().TryRunAsync(_ct, "merge-base", "--is-ancestor", pushed, run.Branch)).Code);
        Assert.Equal("1", await Remote().LineAsync(_ct, "rev-list", "--merges", "--count", $"{tip}..{run.Branch}"));
        Assert.Equal(["pr view", "pr edit"], gh.Calls);
        Assert.Contains(_store.ReadChat(run.Id), entry => entry is { Kind: ChatKind.Note }
            && entry.Text == "Brought the branch up to date: 1 commit came in on origin/main, and it was merged without a conflict.");
        Assert.False(Directory.Exists(run.WorktreePath));
    }

    [Fact]
    public async Task What_came_in_while_the_pull_request_was_brought_up_to_date_and_changed_it_is_reviewed_before_the_push()
    {
        var git = await WithRemoteAsync();
        var catchUps = 0;
        string? later = null;
        var agent = new FakeAgent
        {
            PassesAtOnce = true,

            // The second time, the two together need a change of the implementer's.
            CatchesUp = worktree =>
            {
                if (++catchUps == 2) File.WriteAllText(Path.Combine(worktree, "fit.txt"), "fit\n");
            },
        };
        var published = await PublishedAsync(git, agent);
        await PushToMainAsync(git, "other.txt", "other\n", "Add another file");
        agent.During = request =>
        {
            // While the implementer builds what came in, a colleague merges one more pull request.
            if (request.Prompt.Contains("## What came in on") && catchUps == 0)
                later = PushToMainAsync(git, "more.txt", "more\n", "Add one more file").GetAwaiter().GetResult();
        };
        var before = agent.Calls.Count;
        var gh = new FakeGh();
        var run = _store.Load(published.Id)!;

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), run, gh: gh.RunAsync).UpdateAsync(_ct);

        // The first merge fit as it was; the second did not, so the change was reviewed and written up before it went out.
        Assert.Null(run.Error);
        Assert.Equal(RunStatus.Done, run.Status);
        var names = agent.Calls.Skip(before).Select(c => c.Prompt.Contains("## What came in on") ? "catch-up" : c.Name).ToList();
        Assert.Equal(["catch-up", "catch-up", "review", "fix", "report"], names);
        Assert.All(run.Stages, stage => Assert.Equal(StageStatus.Done, stage.Status));
        Assert.Equal(0, (await Remote().TryRunAsync(_ct, "merge-base", "--is-ancestor", later!, run.Branch)).Code);
        Assert.Equal("fit", (await Remote().LineAsync(_ct, "show", $"{run.Branch}:fit.txt")).Trim());
        Assert.Single(gh.Calls, call => call == "pr edit");
    }

    [Fact]
    public async Task A_pull_request_that_lacks_nothing_of_the_main_branch_is_left_as_it_is()
    {
        var git = await WithRemoteAsync();
        var agent = new FakeAgent { PassesAtOnce = true };
        var published = await PublishedAsync(git, agent);
        var pushed = await Remote().LineAsync(_ct, "rev-parse", published.Branch);
        var before = agent.Calls.Count;
        var gh = new FakeGh();
        var run = _store.Load(published.Id)!;

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), run, gh: gh.RunAsync).UpdateAsync(_ct);

        Assert.Equal(RunStatus.Done, run.Status);
        Assert.Equal(before, agent.Calls.Count);
        Assert.Equal(pushed, await Remote().LineAsync(_ct, "rev-parse", run.Branch));
        Assert.Equal(["pr view"], gh.Calls);
        Assert.Contains(_store.ReadChat(run.Id), entry => entry is { Kind: ChatKind.Note }
            && entry.Text == "Nothing came in on origin/main that the pull request lacks: it is up to date.");
        Assert.False(Directory.Exists(run.WorktreePath));
    }

    [Fact]
    public async Task Bringing_a_pull_request_up_to_date_that_failed_is_taken_up_by_resume_and_pushed()
    {
        var git = await WithRemoteAsync();
        var catchUps = 0;
        var agent = new FakeAgent
        {
            PassesAtOnce = true,

            // The first time it leaves the conflict as it is.
            CatchesUp = worktree =>
            {
                if (++catchUps > 1) File.WriteAllText(Path.Combine(worktree, "greeting.txt"), "hello\n");
            },
        };
        var published = await PublishedAsync(git, agent);
        var pushed = await Remote().LineAsync(_ct, "rev-parse", published.Branch);
        var tip = await PushToMainAsync(git, "greeting.txt", "hallo\n", "Greet in German");
        var gh = new FakeGh();
        var run = _store.Load(published.Id)!;

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), run, gh: gh.RunAsync).UpdateAsync(_ct);

        // It failed, and nothing went to the pull request.
        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal("The implementer left conflict markers in greeting.txt after merging origin/main.", run.Error);
        Assert.Equal(pushed, await Remote().LineAsync(_ct, "rev-parse", run.Branch));

        var saved = _store.Load(run.Id)!;
        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), saved, gh: gh.RunAsync).ResumeAsync(_ct);

        // The merge left halfway was undone and done again, and what came of it went to the pull request.
        Assert.Null(saved.Error);
        Assert.Equal(RunStatus.Done, saved.Status);
        Assert.Equal(2, catchUps);
        Assert.Equal(0, (await Remote().TryRunAsync(_ct, "merge-base", "--is-ancestor", tip, saved.Branch)).Code);
        Assert.Equal("hello", (await Remote().LineAsync(_ct, "show", $"{saved.Branch}:greeting.txt")).Trim());
        Assert.Equal("pr edit", gh.Calls.Last());
        Assert.False(Directory.Exists(saved.WorktreePath));
    }

    [Theory]
    [InlineData("MERGED", "The pull request was merged: there is nothing to bring up to date.")]
    [InlineData("CLOSED", "The pull request was closed: there is nothing to bring up to date.")]
    public async Task A_pull_request_that_was_merged_or_closed_is_not_brought_up_to_date(string state, string said)
    {
        var git = await WithRemoteAsync();
        var agent = new FakeAgent { PassesAtOnce = true };
        var published = await PublishedAsync(git, agent);
        await PushToMainAsync(git, "greeting.txt", "hallo\n", "Greet in German");
        var before = agent.Calls.Count;
        var run = _store.Load(published.Id)!;

        var refused = await Assert.ThrowsAsync<PipelineException>(
            () => new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), run, gh: new FakeGh { State = state }.RunAsync).UpdateAsync(_ct));

        // Nothing of the run changed: it is done as it was, and nothing was asked of an agent.
        Assert.Equal(said, refused.Message);
        Assert.Equal(before, agent.Calls.Count);
        Assert.Equal(RunStatus.Done, _store.Load(run.Id)!.Status);
        Assert.False(Directory.Exists(run.WorktreePath));
    }

    [Fact]
    public async Task A_run_without_a_pull_request_or_not_done_is_not_brought_up_to_date()
    {
        var agent = new FakeAgent { PassesAtOnce = true };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        var kept = await Assert.ThrowsAsync<PipelineException>(() => new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).UpdateAsync(_ct));
        Assert.Equal("This run has no pull request to bring up to date.", kept.Message);

        state.PrUrl = PrUrl;
        state.Status = RunStatus.Failed;
        var failed = await Assert.ThrowsAsync<PipelineException>(() => new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).UpdateAsync(_ct));
        Assert.Equal("This run stopped before its end: Resume takes it up, and it brings its branch up to date before it pushes.", failed.Message);
    }

    [Fact]
    public async Task The_open_pull_requests_of_a_repository_are_read_with_whether_they_have_conflicts()
    {
        GhRunner gh = (args, _, _) => Task.FromResult(new ProcResult(
            0,
            """[{"url":"https://github.com/o/r/pull/1","mergeable":"CONFLICTING"},{"url":"https://github.com/o/r/pull/2","mergeable":"MERGEABLE"},{"url":"https://github.com/o/r/pull/3","mergeable":"UNKNOWN"}]""",
            ""));
        var open = await PullRequests.OpenAsync(_repo, _ct, gh);

        Assert.NotNull(open);
        Assert.Equal(Mergeable.Conflicting, open["https://github.com/o/r/pull/1"]);
        Assert.Equal(Mergeable.Yes, open["https://github.com/o/r/pull/2"]);
        Assert.Equal(Mergeable.Unknown, open["https://github.com/o/r/pull/3"]);

        // Without gh, or where it fails, nothing is known, and nothing is taken for a conflict.
        Assert.Null(await PullRequests.OpenAsync(_repo, _ct, (_, _, _) => throw new PipelineException("'gh' was not found. Is it installed and on the PATH?")));
        Assert.Null(await PullRequests.OpenAsync(_repo, _ct, (_, _, _) => Task.FromResult(new ProcResult(1, "", "not logged in"))));
        Assert.Null(await PullRequests.StatusAsync(PrUrl, _repo, _ct, (_, _, _) => Task.FromResult(new ProcResult(1, "", "not logged in"))));
    }

    [Fact]
    public async Task The_analyst_compares_with_the_other_runs_at_work_in_the_repository()
    {
        // A run at work beside this one, its analysis written and a file changed on its branch.
        var other = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Say farewell", _ct);
        _store.Write(other.Id, "analysis.json", JsonSerializer.Serialize(
            new AnalysisResult { Understanding = "A farewell.", Plan = ["Write farewell.txt"], Files = ["greeting.txt: where the words are"] }, Json.Indented));
        File.WriteAllText(Path.Combine(other.WorktreePath, "farewell.txt"), "bye\n");
        await new Git(other.WorktreePath).CommitAllAsync("Say farewell", _ct);

        // One that ended is no longer at work.
        var ended = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Say thanks", _ct);
        ended.Status = RunStatus.Done;
        _store.Save(ended);

        var agent = new FakeAgent { Overlaps = ["Say farewell: both change greeting.txt; merge that one first."] };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        var analysis = agent.Calls.First(c => c.Name == "analysis").Prompt;
        Assert.Contains("## Other runs at work in this repository", analysis);
        Assert.Contains("### Say farewell", analysis);
        Assert.Contains("- Write farewell.txt", analysis);
        Assert.Contains("- greeting.txt: where the words are", analysis);
        Assert.Contains("The files it changed so far:\n- farewell.txt", analysis);
        Assert.DoesNotContain("Say thanks", analysis);

        // What the analyst saw goes into the requirements, the plan in the conversation and the journal.
        Assert.Contains("### Other runs at work that change the same code", File.ReadAllText(_store.FilePath(state.Id, "requirements.md")));
        Assert.Contains(_store.ReadChat(state.Id), entry => entry.Kind == ChatKind.Result && entry.Text.Contains("Meets other runs at work:\n- Say farewell"));
        Assert.Contains(_store.ReadJournal(state.Id), entry => entry.Text == "Meets another run at work: Say farewell: both change greeting.txt; merge that one first.");

        // Without others at work, the analyst is told nothing about them.
        var alone = new FakeAgent();
        other.Status = RunStatus.Done;
        _store.Save(other);
        var second = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        await new Pipeline(_store, new CidConfig(), alone, new ScriptedUser(), second).RunAsync(_ct);
        Assert.DoesNotContain("Other runs at work", alone.Calls.First(c => c.Name == "analysis").Prompt);
    }

    [Fact]
    public async Task Growth_names_the_files_that_grew_most_in_the_30_days_before_a_commit()
    {
        // Later than the first commit, which git dated now; git keeps whole seconds.
        var t0 = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        // Before the window: what the window starts from.
        string[] locks = ["yarn.lock", "package-lock.json", "packages.lock.json", "pnpm-lock.yaml"];
        WriteLines("old.cs", 10);
        WriteLines("shrinks.cs", 20);
        WriteLines("gone.cs", 5);
        WriteLines("a-once.cs", 10);
        WriteLines("z-often.cs", 10);
        File.WriteAllBytes(Path.Combine(_repo, "picture.png"), [0, 1, 2, 0]);
        CommitAt(t0.AddDays(1), "Before the window");

        // Within it: one file grows, one is added and grows, one shrinks, one goes, two grow alike in one
        // commit and in two, one is added, deleted and added again, and a binary and lock files change.
        WriteLines("old.cs", 25);
        WriteLines("new.cs", 5);
        WriteLines("shrinks.cs", 12);
        WriteLines("a-once.cs", 30);
        WriteLines("z-often.cs", 20);
        WriteLines("back.cs", 5);
        foreach (var name in locks) WriteLines(name, 10);
        File.WriteAllBytes(Path.Combine(_repo, "picture.png"), [0, 1, 2, 3, 4, 0]);
        CommitAt(t0.AddDays(35), "Add new.cs");
        WriteLines("old.cs", 40);
        WriteLines("new.cs", 30);
        WriteLines("z-often.cs", 30);
        foreach (var name in locks) WriteLines(name, 100);
        File.Delete(Path.Combine(_repo, "gone.cs"));
        File.Delete(Path.Combine(_repo, "back.cs"));
        CommitAt(t0.AddDays(40), "Grow both");
        WriteLines("new.cs", 50);
        WriteLines("back.cs", 20);
        CommitAt(t0.AddDays(45), "Grow new.cs");

        var git = new Git(_repo);
        var head = await git.LineAsync(_ct, "rev-parse", "HEAD");
        var most = await Growth.MostAsync(git, head, 10, _ct);

        // Most growth first, and of two that grew alike the one with more commits. Only what grew: neither the
        // binary file, the lock files, what shrank, nor what is gone. A file added again counts from its first addition.
        Assert.Equal(
            [
                new FileGrowth("new.cs", 50, 5, t0.AddDays(35), 3),
                new FileGrowth("old.cs", 40, 10, null, 2),
                new FileGrowth("z-often.cs", 30, 10, null, 2),
                new FileGrowth("a-once.cs", 30, 10, null, 1),
                new FileGrowth("back.cs", 20, 5, t0.AddDays(35), 3),
            ],
            most);
        Assert.Equal(["new.cs"], (await Growth.MostAsync(git, head, 1, _ct)).Select(file => file.Path));
        Assert.All(locks, name => Assert.True(Growth.IsLock("web/" + name), name));
        Assert.False(Growth.IsLock("src/Locks.cs"));

        // Given files keep their order; one not there or binary is left out, and one the window did not touch has no commits in it.
        Assert.Equal(
            [new FileGrowth("old.cs", 40, 10, null, 2), new FileGrowth("README.md", 1, 1, null, 0)],
            await Growth.OfAsync(git, head, ["old.cs", "README.md", "picture.png", "gone.cs", "missing.cs", "old.cs"], _ct));
        var lines = await Growth.LinesAsync(git, head, ["new.cs", "picture.png", "gone.cs"], _ct);
        Assert.Equal(["new.cs"], lines.Keys);
        Assert.Equal(50, lines["new.cs"]);

        // As the analyst reads it.
        var text = Texts.Grown(most);
        Assert.StartsWith("## The files that grew most in the last 30 days\n", text);
        Assert.Contains($"- new.cs: 50 lines; 5 lines when it was added on {t0.AddDays(35):yyyy-MM-dd}; 3 commits since\n", text);
        Assert.Contains("- old.cs: 40 lines; 10 lines 30 days ago; 2 commits in those 30 days\n", text);
        Assert.Equal("", Texts.Grown([]));
        Assert.Equal("", Texts.Grown([], new Dictionary<string, int>()));

        // In a shallow clone nobody can tell what came within the window, or what was there before a change:
        // nothing is said, rather than every file of a change being called new.
        var shallow = Path.Combine(_root, "shallow");
        await git.RunAsync(_ct, "clone", "-q", "--depth", "1", new Uri(_repo).AbsoluteUri, shallow);
        Assert.Empty(await Growth.MostAsync(new Git(shallow), "HEAD", 10, _ct));
        Assert.Null(await Growth.OfAsync(new Git(shallow), "HEAD", ["new.cs", "old.cs"], _ct));
        Assert.Equal("", Texts.Grown(null, new Dictionary<string, int> { ["new.cs"] = 51, ["old.cs"] = 40 }));
    }

    private void WriteLines(string name, int count) =>
        File.WriteAllText(Path.Combine(_repo, name), string.Concat(Enumerable.Range(1, count).Select(i => $"line {i}\n")));

    /// <summary>Commits everything at the given time. <see cref="Git"/> cannot date a commit, and git log --since goes by that date.</summary>
    private void CommitAt(DateTimeOffset when, string message)
    {
        new Git(_repo).RunAsync(_ct, "add", "-A").Wait();
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = _repo,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var arg in new[] { "commit", "-q", "-m", message }) info.ArgumentList.Add(arg);
        info.Environment["GIT_AUTHOR_DATE"] = info.Environment["GIT_COMMITTER_DATE"] = $"{when.ToUnixTimeSeconds()} +0000";
        using var process = Process.Start(info)!;
        var said = process.StandardError.ReadToEndAsync();
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, said.Result);
    }

    [Fact]
    public async Task The_analyst_and_the_reviewer_see_how_the_files_grew_and_the_plan_says_which_patterns_it_follows()
    {
        // The README grew after it was added, as did ten files more, each by less; and a file is there for the change to delete.
        var git = new Git(_repo);
        var grew = Enumerable.Range(1, 10).Select(i => Path.Combine(_repo, $"grew-{i:00}.txt")).ToList();
        File.WriteAllText(Path.Combine(_repo, "README.md"), "# Test\n\nGreetings go into greeting.txt.\n");
        File.WriteAllText(Path.Combine(_repo, "old.txt"), "old\n");
        grew.ForEach(file => File.WriteAllText(file, "one\n"));
        await git.CommitAllAsync("Say where greetings go", _ct);
        grew.ForEach(file => File.AppendAllText(file, "two\n"));
        await git.CommitAllAsync("Grow them", _ct);

        var agent = new FakeAgent
        {
            Patterns = ["One file per greeting, as README.md says: it still fits."],
            Structure = ["README.md lists every file: a task of its own to stop that."],
            AlsoChanges = worktree =>
            {
                File.AppendAllText(Path.Combine(worktree, "README.md"), "Farewells too.\n");
                File.Delete(Path.Combine(worktree, "old.txt"));
            },
        };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Null(state.Error);

        // The analyst sees the files that grew most when it starts; what it is told later in its session adds none.
        var analyses = agent.Calls.Where(c => c.Name == "analysis").ToList();
        Assert.Contains("## The files that grew most in the last 30 days", analyses[0].Prompt);
        Assert.Matches(@"\n- README\.md: 3 lines; 1 line when it was added on \d{4}-\d{2}-\d{2}; 2 commits since\n", analyses[0].Prompt);
        Assert.Matches(@"\n- grew-09\.txt: 2 lines; 1 line when it was added on \d{4}-\d{2}-\d{2}; 2 commits since\n", analyses[0].Prompt);
        Assert.DoesNotContain("old.txt", analyses[0].Prompt);

        // Ten of them: the eleventh file that grew is left out.
        Assert.DoesNotContain("grew-10.txt", analyses[0].Prompt);
        Assert.All(analyses.Skip(1), call => Assert.DoesNotContain("## The files that grew most", call.Prompt));

        // The reviewer sees every file of the diff: one that grew before and with the change, one it adds, one it deletes.
        var review = agent.Calls.First(c => c.Name == "review").Prompt;
        Assert.Contains("## How the files of the change grew", review);
        Assert.Matches(@"\n- README\.md: 4 lines with the change, 3 before it; 1 line when it was added on \d{4}-\d{2}-\d{2}; 2 commits since\n", review);
        Assert.Contains("\n- greeting.txt: new in this change, 1 line\n", review);
        Assert.Contains("\n- old.txt: deleted by this change", review);

        // What the analyst says of patterns and structure goes into the requirements, the plan in the conversation and the journal.
        var requirements = File.ReadAllText(_store.FilePath(state.Id, "requirements.md")).ReplaceLineEndings("\n");
        Assert.Contains("### Patterns the plan follows, as the analyst judged them\n\n- One file per greeting, as README.md says: it still fits.", requirements);
        Assert.Contains("### Code that has outgrown its place, and what the analyst proposes\n\n- README.md lists every file: a task of its own to stop that.", requirements);
        Assert.Contains(_store.ReadChat(state.Id), entry => entry.Kind == ChatKind.Result
            && entry.Text.Contains("Follows these patterns:\n- One file per greeting")
            && entry.Text.Contains("Code that has outgrown its place:\n- README.md lists every file"));
        var journal = _store.ReadJournal(state.Id);
        Assert.Contains(journal, entry => entry is { Kind: JournalKind.Note, Text: "Follows a pattern: One file per greeting, as README.md says: it still fits." });
        Assert.Contains(journal, entry => entry is { Kind: JournalKind.Note, Text: "Code that has outgrown its place: README.md lists every file: a task of its own to stop that." });

        // In the plan they stand after the steps and before the other runs at work.
        Assert.Equal(
            "A file.\n\n1. Read\n\nFollows these patterns:\n- P\n\nCode that has outgrown its place:\n- S\n\nMeets other runs at work:\n- O",
            Texts.Plan(new AnalysisResult { Understanding = "A file.", Plan = ["Read"], Patterns = ["P"], Structure = ["S"], Overlaps = ["O"] }));
    }

    [Fact]
    public async Task In_a_shallow_clone_the_reviewer_is_told_nothing_of_how_the_files_grew_rather_than_that_they_are_new()
    {
        // A clone with one commit, whose README grew before: nobody can tell from it what was there before.
        File.WriteAllText(Path.Combine(_repo, "README.md"), "# Test\n\nGreetings go into greeting.txt.\n");
        await new Git(_repo).CommitAllAsync("Say where greetings go", _ct);
        var shallow = Path.Combine(_root, "shallow");
        await new Git(_root).RunAsync(_ct, "clone", "-q", "--depth", "1", new Uri(_repo).AbsoluteUri, shallow);
        var clone = new Git(shallow);
        await clone.RunAsync(_ct, "remote", "remove", "origin");
        await clone.RunAsync(_ct, "config", "user.name", "Test");
        await clone.RunAsync(_ct, "config", "user.email", "test@example.invalid");
        await clone.RunAsync(_ct, "config", "commit.gpgsign", "false");

        var agent = new FakeAgent { AlsoChanges = worktree => File.AppendAllText(Path.Combine(worktree, "README.md"), "Farewells too.\n") };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), shallow, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        // The run goes on; neither the analyst nor the reviewer gets numbers, and no file the change only changed is called new.
        Assert.Null(state.Error);
        Assert.DoesNotContain("## The files that grew most", agent.Calls.First(c => c.Name == "analysis").Prompt);
        var review = agent.Calls.First(c => c.Name == "review").Prompt;
        Assert.DoesNotContain("## How the files of the change grew", review);
        Assert.DoesNotContain("new in this change", review);
    }

    [Fact]
    public void The_implementer_and_the_reviewer_are_given_the_same_rules_that_hold_in_every_codebase()
    {
        static string Rules(string prompt)
        {
            var start = prompt.IndexOf("## Rules that hold in every codebase", StringComparison.Ordinal);
            Assert.True(start >= 0, "The rules are missing.");
            return Regex.Replace(prompt[start..prompt.IndexOf("Do not copy it.", start, StringComparison.Ordinal)], @"\s+", " ");
        }

        var implementation = Rules(Prompts.BuiltIn("implementation"));
        Assert.Contains(
            "A summary or doc comment says what something is for and what its callers must know. It does not list everything the thing does. "
            + "Adding a feature adds no line to a summary unless the purpose of the thing changed.",
            implementation);
        Assert.Contains("Code marked as a workaround (a `HACK`, a `WORKAROUND`, a \"temporary\", a `TODO` with a reason) is no model.", implementation);
        Assert.Equal(implementation, Rules(Prompts.BuiltIn("review")));
    }

    [Fact]
    public async Task A_file_written_anew_with_other_line_endings_alone_is_nothing_to_commit()
    {
        var git = new Git(_repo);
        await git.RunAsync(_ct, "config", "core.autocrlf", "true");
        File.WriteAllText(Path.Combine(_repo, "greeting.txt"), "hello\r\n");
        Assert.True(await git.CommitAllAsync("Add greeting", _ct));

        // As an agent writes it, with line endings of its own: git calls it changed until it is added.
        File.WriteAllText(Path.Combine(_repo, "greeting.txt"), "hello\n");
        Assert.True(await git.IsDirtyAsync(_ct));

        Assert.False(await git.CommitAllAsync("Nothing", _ct));
        Assert.Equal("Add greeting", await git.LineAsync(_ct, "log", "-1", "--format=%s"));
    }

    [Fact]
    public async Task Without_a_remote_a_run_starts_where_the_checkout_stands()
    {
        var points = await StartPoints.FindAsync(_repo, new CidConfig(), _ct);

        Assert.True(points.Agree);
        Assert.Null(points.Remote);
        Assert.Equal("main", points.Here.BaseBranch);
    }

    [Fact]
    public async Task An_implementer_that_changes_nothing_fails_the_run_with_its_reason()
    {
        var agent = new FakeAgent { ImplementsNothing = true };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        // Its summary says why it stopped; what it left open is about something else.
        Assert.Equal(RunStatus.Failed, state.Status);
        Assert.Equal("The implementer changed nothing. It says: Nothing done: the code this builds on is not here.", state.Error);
    }

    [Fact]
    public async Task A_task_that_asks_for_an_answer_ends_with_it_and_what_is_asked_after_it_is_built()
    {
        // Were the plan put to the user, this one would abort the run.
        var agent = new FakeAgent { PassesAtOnce = true, Answer = "`Prompts.Fill` replaces one key after the other." };
        var ui = new ScriptedUser { Plan = new PlanDecision(PlanChoice.Abort) };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Analyse the code", _ct);

        await new Pipeline(_store, new CidConfig(), agent, ui, state).RunAsync(_ct);

        // The answer is the result: nothing is built, checked or published.
        Assert.Equal(RunStatus.Done, state.Status);
        Assert.True(_store.Load(state.Id)!.IsAnswer);
        Assert.Equal(["analysis"], agent.Calls.Select(call => call.Name));
        Assert.All(state.Stages.Where(stage => stage.Id != StageId.Analysis), stage => Assert.Equal(StageStatus.Skipped, stage.Status));
        Assert.Contains(_store.ReadChat(state.Id), entry => entry is { Kind: ChatKind.Result, Agent: "analysis" } && entry.Text == agent.Answer);
        Assert.Contains("### Answer, as the analyst gave it", File.ReadAllText(_store.FilePath(state.Id, "requirements.md")));

        // Without a pull request, nothing is left for a person to try, nor is it counted.
        Assert.Null(_store.Load(state.Id)!.RetestSteps);

        // What the user wants done with it goes to an implementer that is told nothing was built yet.
        var loaded = _store.Load(state.Id)!;
        var again = new Pipeline(_store, new CidConfig(), agent, ui, loaded);
        again.Say("Fill each placeholder in one pass.");
        await again.ContinueAsync(_ct);

        Assert.Equal(RunStatus.Done, loaded.Status);
        Assert.False(loaded.IsAnswer);
        var request = agent.Calls.First(call => call.Name == "fix");
        Assert.False(request.Resume);
        Assert.Contains("nothing was built yet", request.Prompt);
        Assert.Contains(agent.Answer!, request.Prompt);
        Assert.Contains("review", agent.Calls.Select(call => call.Name));
        Assert.Contains("report", agent.Calls.Select(call => call.Name));
        Assert.Equal(1, _store.Load(state.Id)!.RetestSteps);
    }

    [Fact]
    public void A_step_of_the_plan_is_numbered_once()
    {
        Assert.Equal("1. Read the code", Texts.Step(0, " Read the code "));
        Assert.Equal("0. Nothing is changed", Texts.Step(0, "0. Nothing is changed"));
        Assert.Equal("3) Write it", Texts.Step(4, "3) Write it"));
        Assert.Equal("A file.\n\n0. Nothing\n1. Read", Texts.Plan(new AnalysisResult { Understanding = "A file.", Plan = ["0. Nothing", "1. Read"] }));
    }

    [Fact]
    public void The_terminal_can_be_pointed_to_the_cid_a_plugin_brought()
    {
        // A cid of its own in the bin folder, as install.ps1 leaves it, and one that came with a plugin.
        var bin = Terminal.BinDirectory(_store);
        var cli = Path.Combine(_root, "plugin", "cli");
        Directory.CreateDirectory(bin);
        Directory.CreateDirectory(cli);
        File.WriteAllText(Terminal.ProgramIn(bin), "old");
        File.WriteAllText(Path.Combine(bin, "consider-it-done.dll"), "old");
        File.WriteAllText(Terminal.ProgramIn(cli), "new");
        Assert.Equal(TerminalLink.Elsewhere, Terminal.State(_store, cli));

        Terminal.Link(_store, cli, addToPath: false);

        // Only the two starters are left, and they start the copy of the plugin.
        Assert.Equal(TerminalLink.Here, Terminal.State(_store, cli));
        var left = Directory.EnumerateFiles(bin).Select(Path.GetFileNameWithoutExtension).Order().ToList();
        Assert.Equal(["cid", "consider-it-done"], left);
        Assert.All(Directory.EnumerateFiles(bin), starter => Assert.Contains(Terminal.ProgramIn(cli), File.ReadAllText(starter)));
        Assert.Equal(TerminalLink.Elsewhere, Terminal.State(_store, Path.Combine(_root, "another", "cli")));

        // A release of the plugin brings a cid without a program file, for every system: dotnet starts it.
        var portable = Path.Combine(_root, "released", "cli");
        Directory.CreateDirectory(portable);
        File.WriteAllText(Path.Combine(portable, "consider-it-done.dll"), "new");
        Terminal.Link(_store, portable, addToPath: false);
        Assert.Equal(TerminalLink.Here, Terminal.State(_store, portable));
        Assert.All(
            Directory.EnumerateFiles(bin),
            starter => Assert.Contains($"dotnet \"{Path.Combine(portable, "consider-it-done.dll")}\"", File.ReadAllText(starter)));

        // Nothing to point to, and the bin folder itself, are refused.
        Assert.Throws<PipelineException>(() => Terminal.Link(_store, Path.Combine(_root, "nothing"), addToPath: false));
        File.WriteAllText(Terminal.ProgramIn(bin), "own");
        Assert.Throws<PipelineException>(() => Terminal.Link(_store, bin, addToPath: false));
    }

    [Fact]
    public void A_stage_nobody_named_runs_on_its_default_model()
    {
        var untouched = new CidConfig();
        Assert.Equal("opus", untouched.ModelFor("analysis"));
        Assert.Equal("sonnet", untouched.ModelFor("report"));
        Assert.Null(untouched.ModelFor("implementation"));
        Assert.Null(untouched.ModelFor("review"));

        // Naming one stage leaves the others as they were; an empty name asks for Claude Code's own default.
        Directory.CreateDirectory(Path.GetDirectoryName(_store.ConfigPath)!);
        File.WriteAllText(_store.ConfigPath, """{ "models": { "review": "opus", "analysis": "" } }""");
        var set = CidConfig.Load(_store, null);
        Assert.Equal("opus", set.ModelFor("review"));
        Assert.Null(set.ModelFor("analysis"));
        Assert.Equal("sonnet", set.ModelFor("report"));
    }

    [Fact]
    public async Task Every_agent_is_told_the_language_the_user_set()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_store.ConfigPath)!);
        File.WriteAllText(_store.ConfigPath, """{ "language": "German" }""");
        var config = CidConfig.Load(_store, null);
        var agent = new FakeAgent();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);

        await new Pipeline(_store, config, agent, new ScriptedUser(), state).RunAsync(_ct);

        // Said last, so that it holds against what a prompt says about language itself.
        Assert.All(agent.Calls, call => Assert.Contains("Write everything a person reads in German", call.Prompt[call.Prompt.LastIndexOf("\n## ", StringComparison.Ordinal)..]));
    }

    [Fact]
    public async Task Without_a_language_every_agent_writes_in_that_of_the_repository()
    {
        var agent = new FakeAgent();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Füge eine Begrüßung hinzu", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        // Neither the language of the task nor that of the user's Claude Code decides: the commits do.
        Assert.All(agent.Calls, call =>
        {
            var said = call.Prompt[call.Prompt.LastIndexOf("\n## Language", StringComparison.Ordinal)..];
            Assert.Contains("the language this repository is written in, which its newest commits show:", said);
            Assert.Contains("    Initial commit", said);
            Assert.Contains("and against the language you are set to answer in", said);
        });
    }

    [Fact]
    public async Task What_Claude_Code_would_ask_at_a_terminal_is_asked_of_the_user_and_a_refusal_is_kept()
    {
        var config = new CidConfig();
        var agent = new FakeAgent { Asks = true };
        var user = new ScriptedUser { Permit = _ => new PermissionAnswer(false, "Not on this machine.") };
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);

        await new Pipeline(_store, config, agent, user, state).RunAsync(_ct);

        // Every agent has someone to ask. No mode is set, and nothing is allowed ahead but to search
        // for files and in them, wherever: the rest is for the settings of Claude Code. What
        // publishing needs stays refused.
        Assert.All(agent.Calls, call =>
        {
            Assert.NotNull(call.Permission);
            Assert.Null(call.PermissionMode);
            Assert.Equal(["Glob", "Grep"], call.AllowedTools);
        });
        var implementer = agent.Calls.First(call => call.Name == "implementation");
        Assert.NotEmpty(implementer.DeniedTools);
        Assert.All(agent.Calls.Where(call => call.DeniedTools.Length == 0), call => Assert.DoesNotContain("Edit", call.Tools!));

        var asked = Assert.Single(user.Permissions);
        Assert.Equal(
            (StageId.Implementation, "implementation", "Bash", "Run the tests", "dotnet test"),
            (asked.Stage, asked.Agent, asked.Tool, asked.Subject, asked.Detail));
        Assert.Equal(new PermissionAnswer(false, "Not on this machine."), Assert.Single(agent.Answers));
        Assert.Contains(
            _store.ReadJournal(state.Id),
            entry => entry is { Stage: StageId.Implementation, Kind: JournalKind.Human }
                     && entry.Text == "Did not allow the implementation agent to use Bash: Run the tests. Said why: Not on this machine.");

        // In the conversation the refusal is a step of the run, with what the user said, and no decision.
        var refused = Assert.Single(_store.ReadChat(state.Id), entry => entry.Kind == ChatKind.Permission);
        Assert.StartsWith("Did not allow the implementation agent to use Bash: Run the tests", refused.Text);
        Assert.Contains("Not on this machine.", refused.Text);
        Assert.Equal(StageId.Implementation, refused.Stage);

        // The stage went on after the answer and is none that still waits.
        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal(StageStatus.Done, state.Stage(StageId.Implementation).Status);
    }

    [Fact]
    public async Task Changes_of_the_worktree_allowed_for_the_run_are_not_asked_again_and_commands_still_are()
    {
        var config = new CidConfig();
        var outside = Path.Combine(_root, "elsewhere.txt");
        var agent = new FakeAgent
        {
            AsksFor =
            [
                new ToolCall("Write", "greeting.txt", "hello"),
                new ToolCall("Edit", "src/Greeting.cs", "- a\n+ b"),
                new ToolCall("Write", outside, "not here"),
                new ToolCall("Bash", "Run the tests", "dotnet test"),
            ],
        };
        var user = new ScriptedUser { Permit = question => new PermissionAnswer(true, ForTheRun: question.Tool == "Write") };
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);

        await new Pipeline(_store, config, agent, user, state).RunAsync(_ct);

        // The first change of the worktree could be allowed for the run, and was. The next one went
        // through unasked; a file elsewhere and a command were asked for all the same.
        Assert.Equal(
            [("Write", "greeting.txt", true), ("Write", outside, false), ("Bash", "Run the tests", false)],
            user.Permissions.Select(asked => (asked.Tool, asked.Subject, asked.ChangesTheWorktree)));
        Assert.All(agent.Answers, answer => Assert.True(answer.Allowed));
        Assert.True(state.EditsAllowed);
        Assert.True(_store.Load(state.Id)!.EditsAllowed);
        Assert.Single(
            _store.ReadJournal(state.Id),
            entry => entry.Text == "Allowed the implementation agent to change the files of the worktree without asking, for the rest of the run.");

        // Each answer is a step of the run in the conversation, and none of them a decision.
        var chat = _store.ReadChat(state.Id);
        Assert.Contains(chat, entry => entry.Kind == ChatKind.Permission && entry.Text.EndsWith("and to change files from now on without asking.", StringComparison.Ordinal));
        Assert.Equal(3, chat.Count(entry => entry.Kind == ChatKind.Permission));
        Assert.DoesNotContain(chat, entry => entry.Kind == ChatKind.Decided && entry.Text.Contains("agent to use"));
        Assert.Contains(chat, entry => entry is { Kind: ChatKind.Decided, Text: "Approved the plan." });
    }

    [Fact]
    public async Task With_approve_all_cid_allows_what_the_agents_ask_for_and_says_so_once()
    {
        // The user's configuration says so; the setting is read with each question.
        CidConfig.SetForUser(_store, CidConfig.ApproveAllKey, true);
        var config = new CidConfig();
        var agent = new FakeAgent
        {
            Asks = true,
            AsksFor = [new ToolCall("Read", @"C:\Users\someone\.nuget\packages\avalonia\README.md", "")],
        };
        var user = new ScriptedUser { Permit = _ => new PermissionAnswer(false, "Should not be asked.") };
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);

        await new Pipeline(_store, config, agent, user, state).RunAsync(_ct);

        // Nobody was asked, everything was allowed, and the run went through.
        Assert.Empty(user.Permissions);
        Assert.Equal([new PermissionAnswer(true), new PermissionAnswer(true)], agent.Answers);
        Assert.Equal(RunStatus.Done, _store.Load(state.Id)!.Status);

        // The conversation says so once, where it began; refusing what publishing needs is not for it to lift.
        var said = Assert.Single(_store.ReadChat(state.Id), entry => entry.Text.StartsWith("Approve all is on", StringComparison.Ordinal));
        Assert.Equal((StageId.Implementation, ChatKind.Note), (said.Stage, said.Kind));
        Assert.NotEmpty(agent.Calls.First(call => call.Name == "implementation").DeniedTools);

        // Turned off, the next question is the user's again, in the same configuration file.
        CidConfig.SetForUser(_store, CidConfig.ApproveAllKey, false);
        Assert.False(CidConfig.ApprovesAll(_store));
        Assert.Contains("\"approve_all\": false", File.ReadAllText(_store.ConfigPath));
    }

    [Fact]
    public async Task A_repository_cannot_approve_all_for_itself()
    {
        // The .cid.json of a repository says so, the user's configuration does not.
        File.WriteAllText(Path.Combine(_repo, ".cid.json"), """{ "approve_all": true, "language": "English" }""");
        var config = CidConfig.Load(_store, _repo);
        Assert.Equal("English", config.Language);
        Assert.False(CidConfig.ApprovesAll(_store));

        var agent = new FakeAgent { Asks = true };
        var user = new ScriptedUser { Permit = _ => new PermissionAnswer(true) };
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);

        await new Pipeline(_store, config, agent, user, state).RunAsync(_ct);

        Assert.Single(user.Permissions);
        Assert.DoesNotContain(_store.ReadChat(state.Id), entry => entry.Text.StartsWith("Approve all is on", StringComparison.Ordinal));
    }

    [Fact]
    public void A_configuration_that_cannot_be_read_approves_nothing()
    {
        Directory.CreateDirectory(_store.Home);
        File.WriteAllText(_store.ConfigPath, "{ not json");
        Assert.False(CidConfig.ApprovesAll(_store));
        File.WriteAllText(_store.ConfigPath, """{ "approve_all": "yes" }""");
        Assert.False(CidConfig.ApprovesAll(_store));
    }

    [Fact]
    public async Task What_the_configuration_lets_the_implementer_do_unasked_is_passed_on_to_it_alone()
    {
        // Only the calls that write are refused what publishing needs: by that they are told apart here.
        var config = new CidConfig { ImplementerAllowedTools = ["Bash(dotnet *)"] };
        var agent = new FakeAgent();
        var user = new ScriptedUser();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);

        await new Pipeline(_store, config, agent, user, state).RunAsync(_ct);

        Assert.All(agent.Calls, call =>
            Assert.Equal(call.DeniedTools.Length > 0 ? ["Glob", "Grep", "Bash(dotnet *)"] : ["Glob", "Grep"], call.AllowedTools));
        Assert.Empty(user.Permissions);
    }

    // ---- Mutation testing -------------------------------------------------------------------

    private static List<Mutant> TwoMutants() =>
    [
        new()
        {
            File = "greeting.cs", Line = 1, Original = "\"helo\"", Replacement = "\"bye\"", Breaks = "It says goodbye.",
            Tests = [new MutantTest { File = "tests/GreetingTests.cs", Selector = "GreetingTests" }],
            Caught = true, Reason = "GreetingTests.Says_hello compares the word.",
        },
        new()
        {
            File = "greeting.cs", Line = 2, Original = "Trim()", Replacement = "TrimEnd()", Breaks = "A space in front stays.",
            Tests = [new MutantTest { File = "tests/GreetingTests.cs", Selector = "GreetingTests" }],
            Caught = false, Reason = "No test has a space in front.",
        },
    ];

    [Fact]
    public async Task Without_mutation_testing_a_run_has_no_such_stage_and_calls_no_such_agent()
    {
        var agent = new FakeAgent { WritesCode = true, Mutants = TwoMutants() };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.DoesNotContain(state.Stages, stage => stage.Id == StageId.Mutation);
        Assert.DoesNotContain(agent.Calls, call => call.Name == "mutation");
    }

    [Fact]
    public async Task An_estimate_runs_nothing_and_hands_what_the_tests_would_miss_to_the_reviewer_and_the_implementer()
    {
        var agent = new FakeAgent { WritesCode = true, Mutants = TwoMutants() };
        var config = new CidConfig { Mutation = "estimated" };
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        var commands = new List<string>();

        await new Pipeline(_store, config, agent, new ScriptedUser(), state, (line, _, _) =>
        {
            commands.Add(line);
            return Task.FromResult(new ProcResult(0, "", ""));
        }).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Empty(commands);
        Assert.Equal(
            [StageId.Analysis, StageId.Implementation, StageId.Mutation, StageId.Review, StageId.Report, StageId.Publish],
            state.Stages.Select(stage => stage.Id));
        Assert.Equal((StageStatus.Done, "1 of 2 not noticed, estimated"), (state.Stage(StageId.Mutation).Status, state.Stage(StageId.Mutation).Detail));

        // The agent reads the diff and is told that its word is the result.
        var proposer = Assert.Single(agent.Calls, call => call.Name == "mutation");
        Assert.Equal("opus", proposer.Model);
        Assert.Contains("mutation.diff", proposer.Prompt);
        Assert.Contains("Nothing is run after you", proposer.Prompt);
        Assert.DoesNotContain("{{", proposer.Prompt);

        // The journal says that it is an estimate, and names what would be missed.
        var journal = _store.ReadJournal(state.Id);
        Assert.Contains(journal, e => e.Stage == StageId.Mutation && e.Kind == JournalKind.Note
            && e.Text.Contains("estimated by an agent that read the tests; nothing was run") && e.Text.Contains("2 faults tried, 1 noticed by the tests, 1 not noticed"));
        var missed = Assert.Single(journal, e => e.Stage == StageId.Mutation && e.Kind == JournalKind.Finding);
        Assert.Equal("M2", missed.Ref);
        Assert.Contains("`Trim()` changed to `TrimEnd()`", missed.Text);

        // The first reviewer reads it and is told not to report it again; the implementer gets it with the first findings.
        var reviews = agent.Calls.Where(call => call.Name == "review").ToList();
        Assert.Contains("## Faults the tests do not notice", reviews[0].Prompt);
        Assert.Contains("- M2 [minor] greeting.cs:2", reviews[0].Prompt);
        Assert.DoesNotContain("M1", reviews[0].Prompt);
        Assert.DoesNotContain("## Faults the tests do not notice", reviews[1].Prompt);
        var fixes = agent.Calls.Where(call => call.Name == "fix").ToList();
        Assert.Contains("- M2 [minor]", fixes[0].Prompt);
        Assert.DoesNotContain("M2", fixes[1].Prompt);
        Assert.Contains(journal, e => e.Kind == JournalKind.Fixed && e.Ref == "M2");
        Assert.Contains("Mutation", File.ReadAllText(_store.FilePath(state.Id, "pr.md")));
    }

    [Fact]
    public async Task Measured_puts_each_fault_in_place_runs_its_tests_and_leaves_the_code_as_it_was()
    {
        var agent = new FakeAgent { WritesCode = true, Mutants = TwoMutants() };
        var config = new CidConfig
        {
            Mutation = "measured",
            MutationBuild = "build {module}",
            MutationTest = "test {module} --only {test} ({file})",
        };
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        var commands = new List<string>();

        // A test run that notices a wrong word and nothing else.
        Task<ProcResult> Shell(string line, string directory, CancellationToken ct)
        {
            commands.Add(line);
            var code = File.ReadAllText(Path.Combine(directory, "greeting.cs"));
            return Task.FromResult(new ProcResult(line.StartsWith("test", StringComparison.Ordinal) && !code.Contains("\"helo\"") ? 1 : 0, "ran", ""));
        }

        await new Pipeline(_store, config, agent, new ScriptedUser(), state, Shell).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal("1 of 2 not noticed; tried again: 0 of 1 noticed now", state.Stage(StageId.Mutation).Detail);

        // Once unchanged, then once for each fault, the build before the test; the module is the folder with the project file.
        // After the implementer's answer the same again for the one fault it says it fixed: unchanged, then with the fault.
        string[] once = ["build tests", "test tests --only GreetingTests (tests/GreetingTests.cs)"];
        Assert.Equal([.. once, .. once, .. once, .. once, .. once], commands);
        Assert.Contains("`test {module} --only {test} ({file})`", Assert.Single(agent.Calls, call => call.Name == "mutation").Prompt);

        var mutants = JsonSerializer.Deserialize<List<Mutant>>(File.ReadAllText(_store.FilePath(state.Id, "mutation.json")), Json.Indented)!;
        Assert.Equal([("M1", "killed"), ("M2", "survived")], mutants.Select(mutant => (mutant.Id, mutant.Outcome)));
        Assert.Contains("measured: the tests were run with each in place", string.Join('\n', _store.ReadJournal(state.Id).Select(e => e.Text)));
        Assert.True(File.Exists(_store.FilePath(state.Id, Path.Combine("logs", "mutation-M1.log"))));

        // No fault stayed in the code: what was committed is what the implementer wrote.
        var git = new Git(_repo);
        Assert.Equal("return \"helo\";\nreturn word.Trim();\n", await git.RunAsync(_ct, "show", $"{state.Branch}:greeting.cs"));
    }

    // ---- The implementer's answer to a fault, tried again ---------------------------------------

    private static CidConfig Measuring() => new()
    {
        Mutation = "measured",
        MutationBuild = "build {module}",
        MutationTest = "test {module} --only {test} ({file})",
    };

    private const string GreetingRun = "test tests --only GreetingTests (tests/GreetingTests.cs)";
    private const string SpaceRun = "test tests --only SpaceTests (tests/SpaceTests.cs)";
    private const string CodeAsWritten = "return \"helo\";\nreturn word.Trim();\n";

    /// <summary>Test runs in which GreetingTests notices a wrong word, and SpaceTests, where there is one, a space left in front.</summary>
    private static ShellRunner TestRuns(List<string> commands) => (line, directory, _) =>
    {
        commands.Add(line);
        var code = File.ReadAllText(Path.Combine(directory, "greeting.cs"));
        var fails = line.StartsWith("test", StringComparison.Ordinal)
            && (!code.Contains("\"helo\"") || (line.Contains("--only SpaceTests") && code.Contains("TrimEnd()")));
        return Task.FromResult(new ProcResult(fails ? 1 : 0, "ran", ""));
    };

    /// <summary>What the journal says about a fault after the implementer answered: all but the finding itself and that answer.</summary>
    private List<JournalEntry> SaidAfterTheAnswer(RunState state, string id) =>
        _store.ReadJournal(state.Id).Where(e => e.Stage == StageId.Mutation && e.Ref == id && e.Kind != JournalKind.Finding).ToList();

    private async Task AssertNoFaultStayedAsync(RunState state)
    {
        Assert.Equal(CodeAsWritten, await new Git(_repo).RunAsync(_ct, "show", $"{state.Branch}:greeting.cs"));
        Assert.Equal(CodeAsWritten, File.ReadAllText(Path.Combine(state.WorktreePath, "greeting.cs")));
        Assert.Equal("", (await new Git(state.WorktreePath).RunAsync(_ct, "status", "--porcelain")).Trim());
    }

    [Fact]
    public async Task Measured_tries_a_fault_again_after_the_fix_and_says_that_the_tests_notice_it_now()
    {
        var agent = new FakeAgent
        {
            WritesCode = true,
            Mutants = TwoMutants(),
            MutantTests = [new MutantTest { File = "tests/SpaceTests.cs", Selector = "SpaceTests" }],
        };
        var config = Measuring();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        var commands = new List<string>();

        await new Pipeline(_store, config, agent, new ScriptedUser(), state, TestRuns(commands)).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal((StageStatus.Done, "1 of 2 not noticed; tried again: 1 of 1 noticed now"), (state.Stage(StageId.Mutation).Status, state.Stage(StageId.Mutation).Detail));

        // The implementer is told that its answer is tried, and what a selector is.
        var fix = agent.Calls.First(call => call.Name == "fix");
        Assert.Contains("puts the fault in place again", fix.Prompt);
        Assert.Contains("what stands for {test} in `test {module} --only {test} ({file})`", fix.Prompt);
        Assert.Contains("`tests`", fix.Prompt[fix.Prompt.IndexOf("## What to return", StringComparison.Ordinal)..]);

        // That is said to the implementer alone: not to the reviewer, and not in the journal that ends in the pull request.
        Assert.All(agent.Calls.Where(call => call.Name == "review"), review => Assert.DoesNotContain("puts the fault in place again", review.Prompt));
        Assert.DoesNotContain("puts the fault in place again", File.ReadAllText(_store.FilePath(state.Id, "pr.md")));
        Assert.DoesNotContain("puts the fault in place again", agent.Calls.Last(call => call.Name == "fix").Prompt);

        // Its answer may name tests and need not: an answer to a finding of the reviewer has none.
        var response = JsonDocument.Parse(fix.JsonSchema!).RootElement.GetProperty("properties").GetProperty("fix").GetProperty("properties").GetProperty("responses").GetProperty("items");
        Assert.Equal("array", response.GetProperty("properties").GetProperty("tests").GetProperty("type").GetString());
        Assert.Equal(["finding_id", "action", "note"], response.GetProperty("required").EnumerateArray().Select(name => name.GetString()));

        // After the first measurement: both tests with nothing changed, then the fault against the test
        // named for it before and the one the implementer added, the same way as the first time.
        Assert.Equal(
            ["build tests", GreetingRun, "build tests", SpaceRun, "build tests", GreetingRun, "build tests", SpaceRun],
            commands.Skip(6));

        var said = Assert.Single(SaidAfterTheAnswer(state, "M2"));
        Assert.Equal(JournalKind.Note, said.Kind);
        Assert.Equal("Tried again after the implementer's fix: the tests notice it now. SpaceTests failed.", said.Text);
        Assert.Contains("- *note M2:* Tried again after the implementer's fix: the tests notice it now.", File.ReadAllText(_store.FilePath(state.Id, "pr.md")));
        Assert.Contains("Mutation / Note (M2): Tried again after the implementer's fix", agent.Calls.Single(call => call.Name == "report").Prompt);

        // The first measurement stays what it was; the second has a file and logs of its own.
        var first = JsonSerializer.Deserialize<List<Mutant>>(File.ReadAllText(_store.FilePath(state.Id, "mutation.json")), Json.Indented)!;
        Assert.Equal([("M1", "killed"), ("M2", "survived")], first.Select(mutant => (mutant.Id, mutant.Outcome)));
        var second = Assert.Single(JsonSerializer.Deserialize<List<Mutant>>(File.ReadAllText(_store.FilePath(state.Id, "mutation-retry.json")), Json.Indented)!);
        Assert.Equal(("M2", "killed"), (second.Id, second.Outcome));
        Assert.Equal(["GreetingTests", "SpaceTests"], second.Tests.Select(test => test.Selector));
        Assert.True(File.Exists(_store.FilePath(state.Id, Path.Combine("logs", "mutation-retry-M2.log"))));

        await AssertNoFaultStayedAsync(state);
    }

    [Fact]
    public async Task A_fault_the_tests_still_do_not_notice_after_the_fix_is_left_open_and_not_handed_on_again()
    {
        // The implementer says it fixed the fault and names the test that was there before, which does not look at it.
        var agent = new FakeAgent
        {
            WritesCode = true,
            Mutants = TwoMutants(),
            MutantTests = [new MutantTest { File = "tests/GreetingTests.cs", Selector = "GreetingTests" }],
        };
        var config = Measuring();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        var commands = new List<string>();

        await new Pipeline(_store, config, agent, new ScriptedUser(), state, TestRuns(commands)).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal("1 of 2 not noticed; tried again: 0 of 1 noticed now", state.Stage(StageId.Mutation).Detail);

        // A test named twice is run once.
        Assert.Equal(["build tests", GreetingRun, "build tests", GreetingRun], commands.Skip(6));

        var said = Assert.Single(SaidAfterTheAnswer(state, "M2"));
        Assert.Equal(JournalKind.Open, said.Kind);
        Assert.StartsWith("Tried again after the implementer's fix: the tests still do not notice it. greeting.cs:2, `Trim()` changed to `TrimEnd()`.", said.Text);
        Assert.Contains("- *open M2:* Tried again after the implementer's fix: the tests still do not notice it.", File.ReadAllText(_store.FilePath(state.Id, "pr.md")));
        Assert.Contains("Mutation / Open (M2): Tried again", agent.Calls.Single(call => call.Name == "report").Prompt);

        // It went to the implementer once, and not again after the second try.
        Assert.Single(agent.Calls, call => call.Name == "fix" && call.Prompt.Contains("- M2 ["));
        Assert.Equal(2, agent.Calls.Count(call => call.Name == "fix"));

        await AssertNoFaultStayedAsync(state);
    }

    // Whatever the journal calls fixed is tried again: an answer is refused or it is not, however it is written.
    [Theory]
    [InlineData("Fixed")]
    [InlineData("done")]
    [InlineData("")]
    public async Task An_answer_that_does_not_refuse_counts_as_fixed_and_is_tried_again(string action)
    {
        var agent = new FakeAgent { WritesCode = true, Mutants = TwoMutants(), MutantAction = action };
        var config = Measuring();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        var commands = new List<string>();

        await new Pipeline(_store, config, agent, new ScriptedUser(), state, TestRuns(commands)).RunAsync(_ct);

        Assert.Contains(_store.ReadJournal(state.Id), e => e is { Kind: JournalKind.Fixed, Ref: "M2" });
        Assert.Equal(10, commands.Count);
        Assert.Equal(JournalKind.Open, Assert.Single(SaidAfterTheAnswer(state, "M2")).Kind);
    }

    [Fact]
    public async Task A_test_the_implementer_named_that_did_not_run_is_said()
    {
        // The test it names is there and fails with nothing changed, as with a selector that selects nothing.
        var agent = new FakeAgent
        {
            WritesCode = true,
            Mutants = TwoMutants(),
            MutantTests = [new MutantTest { File = "tests/SpaceTests.cs", Selector = "SpaceTests" }, new MutantTest { File = "tests/Gone.cs", Selector = "GoneTests" }],
        };
        var config = Measuring();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        var commands = new List<string>();
        var runs = TestRuns(commands);

        await new Pipeline(_store, config, agent, new ScriptedUser(), state, async (line, directory, ct) =>
        {
            var result = await runs(line, directory, ct);
            return line.Contains("--only GoneTests") ? new ProcResult(1, "", "no test matches") : result;
        }).RunAsync(_ct);

        // SpaceTests ran and noticed it, so nothing is said about the one that did not.
        Assert.Equal("Tried again after the implementer's fix: the tests notice it now. SpaceTests failed.", Assert.Single(SaidAfterTheAnswer(state, "M2")).Text);

        // Where the fault is still not noticed, the journal says which of the tests it named did not run.
        var blind = new FakeAgent
        {
            WritesCode = true,
            Mutants = TwoMutants(),
            MutantTests = [new MutantTest { File = "tests/Gone.cs", Selector = "GoneTests" }],
        };
        var second = await Pipeline.CreateRunAsync(_store, config, _repo, "Add another greeting", _ct);
        await new Pipeline(_store, config, blind, new ScriptedUser(), second, async (line, directory, ct) =>
        {
            var result = await runs(line, directory, ct);
            return line.Contains("--only GoneTests") ? new ProcResult(1, "", "no test matches") : result;
        }).RunAsync(_ct);

        var said = Assert.Single(SaidAfterTheAnswer(second, "M2"));
        Assert.Equal(JournalKind.Open, said.Kind);
        Assert.EndsWith(
            "Passed with it in place: GreetingTests. Named by the implementer and not run: GoneTests (does not pass with nothing changed, or is not there).",
            said.Text);
    }

    [Fact]
    public async Task A_fault_that_cannot_be_tried_again_is_left_open()
    {
        var agent = new FakeAgent { WritesCode = true, Mutants = TwoMutants() };
        var config = Measuring();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        var commands = new List<string>();
        var runs = TestRuns(commands);

        // After the first measurement the code no longer builds with the fault in place.
        await new Pipeline(_store, config, agent, new ScriptedUser(), state, async (line, directory, ct) =>
        {
            var result = await runs(line, directory, ct);
            var second = commands.Count > 6 && line.StartsWith("build", StringComparison.Ordinal);
            return second && File.ReadAllText(Path.Combine(directory, "greeting.cs")).Contains("TrimEnd()") ? new ProcResult(1, "", "") : result;
        }).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal("1 of 2 not noticed; tried again: 0 of 1 noticed now", state.Stage(StageId.Mutation).Detail);
        var said = Assert.Single(SaidAfterTheAnswer(state, "M2"));
        Assert.Equal(JournalKind.Open, said.Kind);
        Assert.StartsWith("Could not be tried again after the implementer's fix: The code does not build with it.", said.Text);
        await AssertNoFaultStayedAsync(state);
    }

    [Fact]
    public async Task Faults_handed_on_after_a_review_that_passed_are_tried_again_as_well()
    {
        var agent = new FakeAgent
        {
            WritesCode = true,
            Mutants = TwoMutants(),
            PassesAtOnce = true,
            MutantTests = [new MutantTest { File = "tests/SpaceTests.cs", Selector = "SpaceTests" }],
        };
        var config = Measuring();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        var commands = new List<string>();

        await new Pipeline(_store, config, agent, new ScriptedUser(), state, TestRuns(commands)).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        var fix = Assert.Single(agent.Calls, call => call.Name == "fix").Prompt;
        Assert.Contains("A last reviewer checks only what you change for these findings", fix);
        Assert.Contains("the whole test suite", fix);

        // What the implementer changed for the minor finding and the fault is reviewed once more, after the fault was tried again.
        var reviews = agent.Calls.Where(call => call.Name == "review").ToList();
        Assert.Equal(2, reviews.Count);
        Assert.Contains(FakeAgent.ReviewOfTheFixes, reviews[1].Prompt);
        Assert.Contains("- M2 [minor]", reviews[1].Prompt);
        Assert.Contains("- R1-1 [minor]", reviews[1].Prompt);
        Assert.Contains(_store.ReadJournal(state.Id), e => e is { Kind: JournalKind.Note }
            && e.Text.StartsWith("The minor findings and the faults the tests did not notice went to the implementer after the review had passed. What it changed for them is reviewed once more"));
        Assert.Equal(14, commands.Count);
        Assert.Equal("1 of 2 not noticed; tried again: 1 of 1 noticed now", state.Stage(StageId.Mutation).Detail);
        Assert.Equal("Tried again after the implementer's fix: the tests notice it now. SpaceTests failed.", Assert.Single(SaidAfterTheAnswer(state, "M2")).Text);
        await AssertNoFaultStayedAsync(state);
    }

    [Theory]
    [InlineData("rejected")]
    [InlineData(" Rejected")]
    public async Task A_fault_the_implementer_rejected_is_not_tried_again(string action)
    {
        var agent = new FakeAgent
        {
            WritesCode = true,
            Mutants = TwoMutants(),
            MutantAction = action,
            MutantTests = [new MutantTest { File = "tests/SpaceTests.cs", Selector = "SpaceTests" }],
        };
        var config = Measuring();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        var commands = new List<string>();

        await new Pipeline(_store, config, agent, new ScriptedUser(), state, TestRuns(commands)).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);

        // Nothing ran after the first measurement, and the stage says what it said then.
        Assert.Equal(6, commands.Count);
        Assert.Equal((StageStatus.Done, "1 of 2 not noticed"), (state.Stage(StageId.Mutation).Status, state.Stage(StageId.Mutation).Detail));
        Assert.Equal(1, state.Stage(StageId.Mutation).Round);
        Assert.Empty(SaidAfterTheAnswer(state, "M2"));
        Assert.False(File.Exists(_store.FilePath(state.Id, "mutation-retry.json")));
        Assert.Contains(_store.ReadJournal(state.Id), e => e is { Kind: JournalKind.Rejected, Ref: "M2" });
    }

    [Fact]
    public async Task An_estimate_does_not_check_the_answer_and_says_so()
    {
        var agent = new FakeAgent
        {
            WritesCode = true,
            Mutants = TwoMutants(),
            MutantTests = [new MutantTest { File = "tests/SpaceTests.cs", Selector = "SpaceTests" }],
        };
        var config = new CidConfig { Mutation = "estimated", MutationBuild = "build {module}", MutationTest = "test {module} --only {test} ({file})" };
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        var commands = new List<string>();

        await new Pipeline(_store, config, agent, new ScriptedUser(), state, TestRuns(commands)).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Empty(commands);
        Assert.Equal((StageStatus.Done, "1 of 2 not noticed, estimated"), (state.Stage(StageId.Mutation).Status, state.Stage(StageId.Mutation).Detail));
        Assert.Equal(1, state.Stage(StageId.Mutation).Round);
        Assert.False(File.Exists(_store.FilePath(state.Id, "mutation-retry.json")));

        // The implementer is not promised a second try that does not happen.
        Assert.DoesNotContain("puts the fault in place again", agent.Calls.First(call => call.Name == "fix").Prompt);

        var said = Assert.Single(SaidAfterTheAnswer(state, "M2"));
        Assert.Equal(JournalKind.Note, said.Kind);
        Assert.Contains("the implementer's answer to this fault was not checked; with \"estimated\" nothing is run", said.Text);
        Assert.Contains("- *note M2:* Mutation testing: the implementer's answer to this fault was not checked", File.ReadAllText(_store.FilePath(state.Id, "pr.md")));
    }

    [Fact]
    public async Task A_run_that_changed_no_code_skips_mutation_testing_without_calling_the_agent()
    {
        var agent = new FakeAgent { Mutants = TwoMutants() };
        var config = new CidConfig { Mutation = "estimated" };
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);

        await new Pipeline(_store, config, agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal((StageStatus.Skipped, "no code changed"), (state.Stage(StageId.Mutation).Status, state.Stage(StageId.Mutation).Detail));
        Assert.DoesNotContain(agent.Calls, call => call.Name == "mutation");
    }

    [Fact]
    public async Task Measured_without_a_test_command_and_a_mode_nobody_knows_are_said_before_a_run_begins()
    {
        var missing = await Assert.ThrowsAsync<PipelineException>(() =>
            Pipeline.CreateRunAsync(_store, new CidConfig { Mutation = "measured" }, _repo, "Add a greeting", _ct));
        Assert.Contains("\"mutation_test\" does not say how", missing.Message);

        var unknown = await Assert.ThrowsAsync<PipelineException>(() =>
            Pipeline.CreateRunAsync(_store, new CidConfig { Mutation = "full" }, _repo, "Add a greeting", _ct));
        Assert.Contains("\"off\", \"estimated\" or \"measured\"", unknown.Message);
        Assert.Empty(Directory.Exists(_store.RunsDir) ? Directory.GetDirectories(_store.RunsDir) : []);
    }

    [Fact]
    public async Task A_fault_that_cannot_be_judged_tells_nothing()
    {
        var directory = Path.Combine(_root, "plain");
        Directory.CreateDirectory(Path.Combine(directory, "src", "app"));
        File.WriteAllText(Path.Combine(directory, "src", "app", "app.csproj"), "<Project />");
        var code = Path.Combine(directory, "src", "app", "Calc.cs");
        File.WriteAllText(code, "a + b;\r\nx > 0;\r\na + b;\r\n");
        File.WriteAllText(Path.Combine(directory, "src", "app", "CalcTests.cs"), "");

        MutantTest Test(string selector, string file = "src/app/CalcTests.cs") => new() { File = file, Selector = selector };
        List<Mutant> mutants =
        [
            new() { Id = "M1", File = "src/app/Calc.cs", Line = 3, Original = "a + b", Replacement = "a - b", Tests = [Test("Good")] },
            new() { Id = "M2", File = "src/app/Calc.cs", Line = 2, Original = "x > 0", Replacement = "x >> 0 !!", Tests = [Test("Good")] },
            new() { Id = "M3", File = "src/app/Calc.cs", Line = 2, Original = "x > 0", Replacement = "x >= 0", Tests = [Test("Red")] },
            new() { Id = "M4", File = "src/app/Calc.cs", Line = 9, Original = "not there", Replacement = "x", Tests = [Test("Good")] },
            new() { Id = "M5", File = "src/app/Calc.cs", Line = 2, Original = "x > 0", Replacement = "x >= 0", Tests = [Test("Good", "src/app/Gone.cs")] },
            new() { Id = "M6", File = "src/app/Calc.cs", Line = 2, Original = "x > 0", Replacement = "x >= 0", Tests = [Test("Hangs")] },
            new() { Id = "M7", File = "src/app/Calc.cs", Line = 1, Original = "a + b", Replacement = "a - b" },
        ];
        var config = new CidConfig { MutationBuild = "build", MutationTest = "test {test} in {module}", MutationTimeoutMinutes = 1 };
        var seen = new List<string>();

        Task<ProcResult> Shell(string line, string where, CancellationToken ct)
        {
            var text = File.ReadAllText(code);
            seen.Add(text);
            if (line == "build") return Task.FromResult(new ProcResult(text.Contains("!!") ? 1 : 0, "", ""));
            if (line.StartsWith("test Red", StringComparison.Ordinal)) return Task.FromResult(new ProcResult(1, "", ""));

            // A command that ran into its limit ends like this, while the run itself was not cancelled.
            if (line.StartsWith("test Hangs", StringComparison.Ordinal) && text.Contains(">=")) throw new OperationCanceledException();

            Assert.Equal("test " + line.Split(' ')[1] + " in src/app", line);
            return Task.FromResult(new ProcResult(text.Contains("a - b") ? 1 : 0, "", ""));
        }

        var runner = new MutationRunner(directory, config, Shell, _ => { }, (_, _) => { });
        await runner.RunAsync(mutants, _ct);

        Assert.Equal(
            [("M1", "killed"), ("M2", "invalid"), ("M3", "invalid"), ("M4", "invalid"), ("M5", "invalid"), ("M6", "killed"), ("M7", "killed")],
            mutants.Select(mutant => (mutant.Id, mutant.Outcome)));
        Assert.Equal("The code does not build with it.", mutants[1].OutcomeNote);
        Assert.Contains("do not pass with nothing changed", mutants[2].OutcomeNote);
        Assert.Contains("was not found in the file", mutants[3].OutcomeNote);
        Assert.Equal("Hangs did not end in time.", mutants[5].OutcomeNote);

        // A fault for which no test was named is tried against those named for the others.
        Assert.Equal("Good failed.", mutants[6].OutcomeNote);

        // Of the two places that read alike, the one nearest to the line named was changed, and the line ends stayed.
        Assert.Contains("a + b;\r\nx > 0;\r\na - b;\r\n", seen);
        Assert.Equal("a + b;\r\nx > 0;\r\na + b;\r\n", File.ReadAllText(code));
    }

    // The schema is part of what an agent is told first: another one in the same session makes it
    // read everything anew at full price. Both calls of the implementer therefore have the same one.
    [Fact]
    public async Task The_implementer_has_one_schema_for_all_its_calls_and_returns_the_result_it_is_asked_for()
    {
        var agent = new FakeAgent { Wraps = true };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        var implementer = agent.Calls.Where(call => call.Name is "implementation" or "fix").ToList();
        Assert.True(implementer.Count >= 2);
        Assert.Single(implementer.Select(call => call.JsonSchema).Distinct());
        Assert.Single(implementer.Select(call => call.SessionId).Distinct());
        Assert.Contains("Return what is described above as `implementation`", implementer[0].Prompt);
        Assert.Contains("Return what is described above as `fix`", implementer[1].Prompt);

        // What came back in the object asked for was read: the fix is in the journal and in the code.
        Assert.Contains(_store.ReadJournal(state.Id), e => e.Kind == JournalKind.Fixed && e.Ref == "R1-1");
        Assert.Equal("hello\n", await new Git(_repo).RunAsync(_ct, "show", $"{state.Branch}:greeting.txt"));
    }

    // Claude Code reports the cost of the whole session when a session is taken up again.
    [Fact]
    public void A_session_that_is_taken_up_again_is_not_paid_for_twice()
    {
        var costs = new SessionCosts();

        Assert.Equal(3.32, costs.OfCall("implementer", 3.32), 2);
        Assert.Equal(4.85, costs.OfCall("implementer", 8.17), 2);
        Assert.Equal(1.04, costs.OfCall("analyst", 1.04), 2);

        // A number that went down is no sum that went on.
        Assert.Equal(0.50, costs.OfCall("implementer", 0.50), 2);
        Assert.Equal(0.20, costs.OfCall(null, 0.20), 2);
    }

    // A command of the configuration is a line for the shell, with its quotes, and its exit code is the answer.
    [Fact]
    public async Task A_command_of_the_configuration_runs_through_the_shell()
    {
        var passed = await Shell.RunAsync("git log -1 --format=\"%s and more\"", _repo, _ct);
        Assert.Equal((0, "Initial commit and more"), (passed.Code, passed.Out.Trim()));

        var failed = await Shell.RunAsync("git rev-parse --verify -q \"no such ref\"", _repo, _ct);
        Assert.NotEqual(0, failed.Code);
    }

    [Theory]
    [InlineData("Add a dark theme to the settings", "add-a-dark-theme-to-the-settings")]
    [InlineData("Größe ändern!", "groesse-aendern")]
    [InlineData("???", "task")]
    [InlineData("Refactor the notification pipeline so plugins can hook in", "refactor-the-notification")]
    public void A_task_becomes_a_short_branch_name(string task, string expected) =>
        Assert.Equal(expected, Pipeline.Slug(task));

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
        Assert.Equal("A file greeting.txt that says hello.\n\n1. Write greeting.txt with the word hello", plan.Text);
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
        Assert.Equal(["analysis", "analysis", "implementation", "review", "fix", "review", "fix", "report"], agent.Calls.Select(c => c.Name));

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
        Assert.Equal(["analysis", "analysis", "implementation", "review", "fix", "review", "fix", "report"], agent.Calls.Select(c => c.Name));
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
            agent.Calls.Select(c => c.Name));
        Assert.Contains("- U1: Add a line at the end.", agent.Calls[7].Prompt);
        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal(StageStatus.Skipped, state.Stage(StageId.Publish).Status);
    }

    [Fact]
    public async Task What_the_user_asks_after_the_end_is_done_reviewed_and_written_up()
    {
        // A reporter that miscounts below nothing leaves nothing for a person, not less.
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
        Assert.Equal(["fix", "review", "fix", "review", "report"], agent.Calls.Skip(before).Select(c => c.Name));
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
        Assert.Equal(["fix"], agent.Calls.Skip(before).Select(c => c.Name));
        Assert.Empty(ui.Proposed);
        Assert.Equal(reviewRounds, state.Stage(StageId.Review).Round);
        Assert.False(Directory.Exists(state.WorktreePath));
        Assert.Contains(_store.ReadChat(state.Id), entry => entry is { Kind: ChatKind.Result, Agent: "fix", Text: "It trims them already, in Tail()." });
    }

    // ---- Rules from what the user finds after the end -------------------------------------------

    private const string Lesson = "Decide on the state on disk, not on what a list still shows.";

    [Fact]
    public async Task A_wish_written_after_the_end_brings_no_rule_even_where_the_implementer_names_a_lesson()
    {
        // The implementer calls it a wish, and names a lesson all the same: a wish was owed nothing, so there is no rule in it.
        var agent = new FakeAgent { PassesAtOnce = true, Lesson = Lesson, RequestKind = "wish" };
        var ui = new ScriptedUser { Rule = _ => new RuleDecision(true, Lesson) };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        await new Pipeline(_store, new CidConfig(), agent, ui, state).RunAsync(_ct);

        var loaded = _store.Load(state.Id)!;
        var again = new Pipeline(_store, new CidConfig(), agent, ui, loaded);
        again.Say("Also say goodbye.");
        await again.ContinueAsync(_ct);

        Assert.Null(loaded.Error);
        Assert.Equal(RunStatus.Done, loaded.Status);
        Assert.Empty(ui.Proposed);
        Assert.NotEqual(0, (await new Git(_repo).TryRunAsync(_ct, "cat-file", "-e", $"{state.Branch}:.cid/rules.md")).Code);
        Assert.DoesNotContain(_store.ReadJournal(state.Id), entry => entry.Text.StartsWith("Kept as a rule", StringComparison.Ordinal));
        Assert.Contains(_store.ReadJournal(state.Id), entry => entry.Kind == JournalKind.Wish);
    }

    [Fact]
    public async Task The_lesson_in_a_fault_found_after_the_end_is_kept_as_a_rule_in_the_users_words_and_reviewed()
    {
        var agent = new FakeAgent { PassesAtOnce = true, Lesson = Lesson, RequestKind = "correction" };
        var ui = new ScriptedUser { Rule = _ => new RuleDecision(true, "Decide on the state on disk,\nnot on what a list still shows.") };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        await new Pipeline(_store, new CidConfig(), agent, ui, state).RunAsync(_ct);
        var git = new Git(_repo);
        var end = await git.LineAsync(_ct, "rev-parse", state.Branch);
        var before = agent.Calls.Count;

        var loaded = _store.Load(state.Id)!;
        var again = new Pipeline(_store, new CidConfig(), agent, ui, loaded);
        again.Say("The empty lines are still there.");
        await again.ContinueAsync(_ct);

        // The implementer was asked for the lesson, with the rules there are, and the user was asked whether to keep it.
        Assert.Null(loaded.Error);
        Assert.Equal(RunStatus.Done, loaded.Status);
        Assert.Contains("## The lesson in it", agent.Calls[before].Prompt);
        Assert.Contains("There are no rules yet.", agent.Calls[before].Prompt);
        Assert.Equal([Lesson], ui.Proposed);

        // Kept in the user's words, in .cid/rules.md on the branch of the run, in a commit of its own after the fix.
        Assert.Equal(
            Rules.Heading + "\n- Decide on the state on disk,\n  not on what a list still shows.\n",
            await git.RunAsync(_ct, "show", $"{state.Branch}:.cid/rules.md"));
        Assert.Equal(
            ["Do what was asked", "Keep as a rule for this repository: Decide on the state on disk,", "Fix typo in greeting"],
            (await git.RunAsync(_ct, "log", "--reverse", "--format=%s", $"{end}..{state.Branch}")).Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.False(File.Exists(Path.Combine(_repo, ".cid", "rules.md")));
        Assert.False(File.Exists(_store.FilePath(state.Id, "lessons.json")));

        // The journal says why .cid/rules.md changed, and the conversation keeps the question and the answer.
        Assert.Contains(
            _store.ReadJournal(state.Id),
            entry => entry is { Kind: JournalKind.Human, Stage: StageId.Implementation }
                     && entry.Text == "Kept as a rule for this repository, in .cid/rules.md: Decide on the state on disk, not on what a list still shows.");
        var chat = _store.ReadChat(state.Id);
        Assert.Contains(chat, entry => entry is { Kind: ChatKind.Question, Agent: "fix" } && entry.Text == $"{Texts.RuleQuestion}\n\n{Lesson}");
        Assert.Contains(chat, entry => entry is { Kind: ChatKind.Decided } && entry.Text.StartsWith("Keep it as a rule for this repository: Decide on the state on disk,", StringComparison.Ordinal));

        // The fix and the rule are reviewed and written up: the reviewer gets the rule, and why it came.
        Assert.Equal(["fix", "review", "fix", "review", "report"], agent.Calls.Skip(before).Select(c => c.Name));
        var review = agent.Calls[before + 1].Prompt;
        Assert.Contains("## Rules of this repository", review);
        Assert.Contains("- Decide on the state on disk,\n  not on what a list still shows.", review);
        Assert.Contains("Kept as a rule for this repository, in .cid/rules.md", review);
        Assert.Contains("Kept as a rule for this repository", File.ReadAllText(_store.FilePath(state.Id, "pr.md")));
        Assert.Equal(2, ui.Publishes);
    }

    [Fact]
    public async Task A_rule_the_user_declines_is_written_nowhere()
    {
        var agent = new FakeAgent { PassesAtOnce = true, Lesson = Lesson, RequestKind = "correction" };
        var ui = new ScriptedUser();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        await new Pipeline(_store, new CidConfig(), agent, ui, state).RunAsync(_ct);
        var git = new Git(_repo);
        var end = await git.LineAsync(_ct, "rev-parse", state.Branch);
        var before = agent.Calls.Count;

        var loaded = _store.Load(state.Id)!;
        var again = new Pipeline(_store, new CidConfig(), agent, ui, loaded);
        again.Say("The empty lines are still there.");
        await again.ContinueAsync(_ct);

        // Asked, declined: the fix is reviewed and written up as before, and nothing more.
        Assert.Equal(RunStatus.Done, loaded.Status);
        Assert.Equal([Lesson], ui.Proposed);
        Assert.Equal(["fix", "review", "fix", "review", "report"], agent.Calls.Skip(before).Select(c => c.Name));
        Assert.Equal(
            ["Do what was asked", "Fix typo in greeting"],
            (await git.RunAsync(_ct, "log", "--reverse", "--format=%s", $"{end}..{state.Branch}")).Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Null(await git.TryLineAsync(_ct, "cat-file", "-e", $"{state.Branch}:.cid/rules.md"));
        Assert.False(Directory.Exists(Path.Combine(state.WorktreePath, ".cid")));
        Assert.DoesNotContain(_store.ReadJournal(state.Id), entry => entry.Text.Contains("as a rule"));
        Assert.Contains(_store.ReadChat(state.Id), entry => entry is { Kind: ChatKind.Decided, Text: "Do not keep it as a rule." });
        Assert.DoesNotContain("Kept as a rule", agent.Calls[before + 1].Prompt);
        Assert.Equal(2, ui.Publishes);
    }

    [Fact]
    public async Task What_the_user_writes_while_the_run_works_gets_no_lesson()
    {
        var agent = new FakeAgent { PassesAtOnce = true, Lesson = Lesson, RequestKind = "correction" };
        var ui = new ScriptedUser { Rule = _ => new RuleDecision(true) };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        var pipeline = new Pipeline(_store, new CidConfig(), agent, ui, state);
        agent.During = request =>
        {
            if (request.Name == "review" && agent.Calls.Count(call => call.Name == "review") == 1) pipeline.Say("Trim the empty lines.");
        };

        await pipeline.RunAsync(_ct);

        // Done and reviewed as ever. The implementer is not asked for a lesson, and one it gives anyway is not proposed.
        Assert.Equal(RunStatus.Done, state.Status);
        var request = agent.Calls.First(c => c.Name == "fix");
        Assert.Contains("- U1: Trim the empty lines.", request.Prompt);
        Assert.DoesNotContain("## The lesson in it", request.Prompt);
        Assert.DoesNotContain("{{lesson}}", request.Prompt);
        Assert.Empty(ui.Proposed);
        Assert.False(File.Exists(Rules.RepositoryPath(state.WorktreePath)));
    }

    [Fact]
    public async Task The_implementer_and_the_reviewer_get_the_rules_of_the_repository_and_of_the_user()
    {
        var repository = "- Check the word before it is written.";
        Directory.CreateDirectory(Path.Combine(_repo, ".cid"));
        File.WriteAllText(Rules.RepositoryPath(_repo), $"# Rules\n\n{repository}\n");
        await new Git(_repo).CommitAllAsync("Keep a rule", _ct);
        Directory.CreateDirectory(_store.Home);
        File.WriteAllText(Rules.OwnPath(_store), "- Name no file after a person.\n");

        // A copy of the review of the user's own, older than the rules: it has no place for them.
        Directory.CreateDirectory(Path.Combine(_repo, ".cid", "prompts"));
        File.WriteAllText(Path.Combine(_repo, ".cid", "prompts", "review.md"), "Review the change in {{diff_path}} against:\n\n{{requirements}}\n");

        var agent = new FakeAgent { PassesAtOnce = true };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        var implementation = agent.Calls.Single(c => c.Name == "implementation").Prompt.ReplaceLineEndings("\n");
        var review = agent.Calls.First(c => c.Name == "review").Prompt.ReplaceLineEndings("\n");
        // The last reviewer, who reads only what was changed for the minor findings, checks the rules too.
        var fixes = agent.Calls.Last(c => c.Name == "review").Prompt.ReplaceLineEndings("\n");
        Assert.Contains(FakeAgent.ReviewOfTheFixes, fixes);
        Assert.Contains("also `rule`: that rule, word for word", fixes);
        Assert.True(fixes.IndexOf("## Rules of this repository", StringComparison.Ordinal) < fixes.IndexOf("## The fixes", StringComparison.Ordinal));
        foreach (var prompt in new[] { implementation, review, fixes })
        {
            Assert.Contains("## Rules of this repository", prompt);
            Assert.Contains("### Kept in the repository (.cid/rules.md)", prompt);
            Assert.Contains(repository, prompt);
            Assert.Contains("### The user's own rules (~/.consider-it-done/rules.md, for every repository)", prompt);
            Assert.Contains("- Name no file after a person.", prompt);
        }

        // In the built-in instruction, below the requirements and before the implementer's own rules.
        Assert.True(implementation.IndexOf("## Requirements", StringComparison.Ordinal) < implementation.IndexOf("## Rules of this repository", StringComparison.Ordinal));
        Assert.True(implementation.IndexOf("## Rules of this repository", StringComparison.Ordinal) < implementation.IndexOf("\n## Rules\n", StringComparison.Ordinal));
        Assert.StartsWith("Review the change in", review);
        Assert.DoesNotContain("{{rules}}", implementation);

        // A new session of the implementer, as after Claude Code forgot its own, is told them with the requirements.
        // A copy of what the user asks of their own, with no place for the lesson, gets it at its end.
        File.WriteAllText(Path.Combine(_repo, ".cid", "prompts", "requests.md"), "{{context}}\n\n## What the user asks\n\n{{requests}}\n");
        agent.Forgotten.Add(state.ImplementerSession!);
        var again = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), _store.Load(state.Id)!);
        again.Say("Trim the empty lines.");
        await again.ContinueAsync(_ct);
        var fresh = agent.Calls.Last(c => c is { Name: "fix", Resume: false } && c.Prompt.Contains("## What the user asks")).Prompt;
        Assert.Contains("## Requirements", fresh);
        Assert.Contains("## The lesson in it", fresh);
        Assert.DoesNotContain("There are no rules yet.", fresh);

        // Once, in its context below the requirements, which the lesson refers to instead of listing them again.
        Assert.Single(Regex.Matches(fresh, Regex.Escape(repository)));
        Assert.Single(Regex.Matches(fresh, Regex.Escape("- Name no file after a person.")));
        Assert.True(fresh.IndexOf(repository, StringComparison.Ordinal) < fresh.IndexOf("## What the user asks", StringComparison.Ordinal));
        Assert.Contains("The rules there are stand above, under \"Rules of this repository\".", fresh);
    }

    [Fact]
    public async Task Requirements_that_quote_a_placeholder_reach_the_agents_as_they_were_written()
    {
        // A task on cid itself talks about its placeholders; what is filled in is not filled again.
        const string task = "Say in the README where {{rules}} and {{lesson}} go.";
        const string rule = "- Check the word before it is written.";
        Directory.CreateDirectory(Path.Combine(_repo, ".cid"));
        File.WriteAllText(Rules.RepositoryPath(_repo), $"# Rules\n\n{rule}\n");
        await new Git(_repo).CommitAllAsync("Keep a rule", _ct);
        var agent = new FakeAgent { PassesAtOnce = true };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, task, _ct);
        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        // The implementer and the reviewer read the task as it was written, and the rules once, where they belong.
        Assert.Equal(RunStatus.Done, state.Status);
        foreach (var prompt in new[] { agent.Calls.Single(c => c.Name == "implementation").Prompt, agent.Calls.First(c => c.Name == "review").Prompt })
        {
            Assert.Contains(task, prompt);
            Assert.Single(Regex.Matches(prompt, Regex.Escape(rule)));
        }

        // A new session after the end is told the requirements once, with the task as it was written.
        agent.Forgotten.Add(state.ImplementerSession!);
        var again = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), _store.Load(state.Id)!);
        again.Say("Trim the empty lines.");
        await again.ContinueAsync(_ct);
        var fresh = agent.Calls.Last(c => c is { Name: "fix", Resume: false } && c.Prompt.Contains("## What the user asks")).Prompt;
        Assert.Contains(task, fresh);
        Assert.Single(Regex.Matches(fresh, "## Requirements"));
        Assert.Single(Regex.Matches(fresh, Regex.Escape(rule)));
        Assert.Single(Regex.Matches(fresh, "## The lesson in it"));
    }

    [Fact]
    public async Task A_finding_that_breaks_a_rule_names_it()
    {
        const string rule = "Check the word before it is written.";
        var agent = new FakeAgent { BreaksRule = rule };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        // It blocks, and the journal, the implementer, the next reviewer and the pull request read the rule with it.
        Assert.Equal(RunStatus.Done, state.Status);
        var finding = _store.ReadJournal(state.Id).Single(entry => entry is { Kind: JournalKind.Finding, Ref: "R1-1" });
        Assert.EndsWith($"Breaks the rule: {rule}", finding.Text);
        Assert.Contains($"  Breaks the rule: {rule}", agent.Calls.First(c => c.Name == "fix").Prompt);
        Assert.Contains($"Breaks the rule: {rule}", agent.Calls.Where(c => c.Name == "review").Last().Prompt);
        Assert.Contains($"Breaks the rule: {rule}", File.ReadAllText(_store.FilePath(state.Id, "pr.md")));
        Assert.Equal(rule, JsonSerializer.Deserialize<ReviewResult>(File.ReadAllText(_store.FilePath(state.Id, "review-1.json")), Json.Indented)!.Findings[0].Rule);

        // A finding that names no rule says nothing of one.
        Assert.DoesNotContain("Breaks the rule", _store.ReadJournal(state.Id).Single(entry => entry is { Kind: JournalKind.Finding, Ref: "R2-1" }).Text);
    }

    [Fact]
    public async Task A_run_interrupted_while_a_rule_waits_asks_again_and_then_reviews()
    {
        const string other = "Write the greeting once.";
        var agent = new FakeAgent { PassesAtOnce = true, LessonFor = id => id == "U1" ? Lesson : other, RequestKind = "correction" };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);
        var before = agent.Calls.Count;

        using var cancel = new CancellationTokenSource();
        var ui = new ScriptedUser();
        var pipeline = new Pipeline(_store, new CidConfig(), agent, ui, _store.Load(state.Id)!);
        ui.Instead[AskKind.Rule] = () => Interrupt(pipeline, cancel);
        pipeline.Say("The empty lines are still there.");
        pipeline.Say("And it writes the greeting twice.");
        await pipeline.ContinueAsync(cancel.Token);

        // The fix is committed; the first rule waits, on disk, with both lessons not decided yet.
        var saved = _store.Load(state.Id)!;
        Assert.Equal(RunStatus.Interrupted, saved.Status);
        Assert.Equal((StageStatus.Waiting, AskKind.Rule), (saved.Stage(StageId.Implementation).Status, saved.Stage(StageId.Implementation).Asking));
        Assert.Equal([Lesson, other], JsonSerializer.Deserialize<List<ProposedRule>>(File.ReadAllText(_store.FilePath(state.Id, "lessons.json")), Json.Indented)!.Select(lesson => lesson.Text));
        Assert.Equal(["fix"], agent.Calls.Skip(before).Select(c => c.Name));

        // Taken up again: the same lessons, asked again one after the other, kept, and then the fix and the rules are reviewed and written up.
        var again = new ScriptedUser { Rule = _ => new RuleDecision(true) };
        await new Pipeline(_store, new CidConfig(), agent, again, saved).ResumeAsync(_ct);

        Assert.Null(saved.Error);
        Assert.Equal(RunStatus.Done, saved.Status);
        Assert.Equal([Lesson, other], again.Proposed);
        Assert.Equal(["fix", "review", "fix", "review", "report"], agent.Calls.Skip(before).Select(c => c.Name));
        Assert.EndsWith($"- {Lesson}\n- {other}\n", await new Git(_repo).RunAsync(_ct, "show", $"{state.Branch}:.cid/rules.md"));
        Assert.Contains(Lesson, agent.Calls.Last(c => c.Name == "review").Prompt);
        Assert.False(File.Exists(_store.FilePath(state.Id, "lessons.json")));
        Assert.Equal(1, again.Publishes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_rule_whose_commit_failed_is_asked_again_on_resume_and_what_was_written_for_it_counts_for_nothing(bool keptAgain)
    {
        const string other = "Write the greeting once.";
        var agent = new FakeAgent
        {
            PassesAtOnce = true,
            RequestKind = "correction",
            LessonFor = id => id == "U1" ? Lesson : other,
            LessonMessage = lesson => $"Add to the rules: {lesson}",
        };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);
        var git = new Git(_repo);
        var end = await git.LineAsync(_ct, "rev-parse", state.Branch);
        var before = agent.Calls.Count;

        // git cannot write its index once the first rule is kept, as where another git holds it.
        var held = Path.GetFullPath(Path.Combine(state.WorktreePath, await new Git(state.WorktreePath).LineAsync(_ct, "rev-parse", "--git-path", "index.lock")));
        var ui = new ScriptedUser
        {
            Rule = _ =>
            {
                File.WriteAllText(held, "");
                return new RuleDecision(true);
            },
        };
        var run = _store.Load(state.Id)!;
        var pipeline = new Pipeline(_store, new CidConfig(), agent, ui, run);
        pipeline.Say("The empty lines are still there.");
        pipeline.Say("And it writes the greeting twice.");
        await pipeline.ContinueAsync(_ct);

        // The run failed with the rule written and not committed, and both lessons wait, with the implementer's messages.
        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal(StageStatus.Failed, run.Stage(StageId.Implementation).Status);
        Assert.Equal([Lesson], ui.Proposed);
        Assert.Equal(
            [(Lesson, $"Add to the rules: {Lesson}"), (other, $"Add to the rules: {other}")],
            JsonSerializer.Deserialize<List<ProposedRule>>(File.ReadAllText(_store.FilePath(state.Id, "lessons.json")), Json.Indented)!.Select(lesson => (lesson.Text, lesson.CommitMessage)));
        Assert.Contains(Lesson, File.ReadAllText(Rules.RepositoryPath(state.WorktreePath)));
        Assert.Null(await git.TryLineAsync(_ct, "cat-file", "-e", $"{state.Branch}:.cid/rules.md"));
        File.Delete(held);

        // Taken up again, both are asked anew, and what the user says now counts: the rule written before is
        // committed where they keep it again, and gone where they do not.
        var again = new ScriptedUser { Rule = rule => new RuleDecision(rule != Lesson || keptAgain) };
        var saved = _store.Load(state.Id)!;
        await new Pipeline(_store, new CidConfig(), agent, again, saved).ResumeAsync(_ct);

        Assert.Null(saved.Error);
        Assert.Equal(RunStatus.Done, saved.Status);
        Assert.Equal([Lesson, other], again.Proposed);
        Assert.Equal(["fix", "review", "fix", "review", "report"], agent.Calls.Skip(before).Select(c => c.Name));
        Assert.Equal(
            Rules.Heading + "\n" + (keptAgain ? $"- {Lesson}\n" : "") + $"- {other}\n",
            await git.RunAsync(_ct, "show", $"{saved.Branch}:.cid/rules.md"));
        string[] commits = keptAgain
            ? ["Do what was asked", $"Add to the rules: {Lesson}", $"Add to the rules: {other}", "Fix typo in greeting"]
            : ["Do what was asked", $"Add to the rules: {other}", "Fix typo in greeting"];
        Assert.Equal(commits, (await git.RunAsync(_ct, "log", "--reverse", "--format=%s", $"{end}..{saved.Branch}")).Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Equal(keptAgain ? 2 : 1, _store.ReadJournal(state.Id).Count(entry => entry is { Kind: JournalKind.Human } && entry.Text.StartsWith("Kept as a rule for this repository", StringComparison.Ordinal)));
        Assert.Equal("", await new Git(saved.WorktreePath).LineAsync(_ct, "status", "--porcelain"));
        Assert.False(File.Exists(_store.FilePath(state.Id, "lessons.json")));
    }

    [Fact]
    public async Task A_kept_rule_that_stands_there_already_changes_nothing_and_a_request_not_done_proposes_none()
    {
        const string other = "Write the greeting once.";
        Directory.CreateDirectory(Path.Combine(_repo, ".cid"));
        File.WriteAllText(Rules.RepositoryPath(_repo), $"# Rules\n\n- {Lesson}\n");
        await new Git(_repo).CommitAllAsync("Keep a rule", _ct);
        var agent = new FakeAgent
        {
            PassesAtOnce = true,
            RequestKind = "correction",
            LessonFor = id => id switch { "U1" => Lesson, "U2" => other, _ => "Never write a greeting." },
            Rejects = ["U3"],
        };
        var ui = new ScriptedUser { Rule = _ => new RuleDecision(true) };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        await new Pipeline(_store, new CidConfig(), agent, ui, state).RunAsync(_ct);
        var git = new Git(_repo);
        var end = await git.LineAsync(_ct, "rev-parse", state.Branch);
        var rules = await git.RunAsync(_ct, "show", $"{state.Branch}:.cid/rules.md");

        var loaded = _store.Load(state.Id)!;
        var again = new Pipeline(_store, new CidConfig(), agent, ui, loaded);
        again.Say("It still reads the old greeting from the list.");
        again.Say("And it writes the greeting twice.");
        again.Say("Remove the greeting.");
        await again.ContinueAsync(_ct);

        // The two that were done are asked about, one after the other; the one the implementer did not do is not.
        Assert.Null(loaded.Error);
        Assert.Equal(RunStatus.Done, loaded.Status);
        Assert.Equal([Lesson, other], ui.Proposed);

        // The first stands there already: the conversation says so, and nothing is committed for it. The second is kept.
        Assert.Contains(_store.ReadChat(state.Id), entry => entry is { Kind: ChatKind.Note, Text: "This rule stands in .cid/rules.md already: nothing was changed." });
        Assert.Equal(rules + $"- {other}\n", await git.RunAsync(_ct, "show", $"{state.Branch}:.cid/rules.md"));
        Assert.Equal(
            ["Do what was asked", $"Keep as a rule for this repository: {other}", "Fix typo in greeting"],
            (await git.RunAsync(_ct, "log", "--reverse", "--format=%s", $"{end}..{state.Branch}")).Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Single(_store.ReadJournal(state.Id), entry => entry.Text.StartsWith("Kept as a rule for this repository", StringComparison.Ordinal));
        Assert.False(File.Exists(_store.FilePath(state.Id, "lessons.json")));
    }

    [Fact]
    public async Task What_the_user_wrote_while_a_pull_request_is_brought_up_to_date_is_asked_for_its_lesson_too()
    {
        var git = await WithRemoteAsync();
        Pipeline? pipeline = null;

        // The user writes while the implementer builds what came in, after it read its letters: it is done after that.
        var agent = new FakeAgent { PassesAtOnce = true, Lesson = Lesson, RequestKind = "correction", CatchesUp = _ => pipeline?.Say("It still writes the greeting twice.") };
        var published = await PublishedAsync(git, agent);
        await PushToMainAsync(git, "other.txt", "other\n", "Add another file");
        var gh = new FakeGh();
        var run = _store.Load(published.Id)!;
        var ui = new ScriptedUser { Rule = _ => new RuleDecision(true) };
        pipeline = new Pipeline(_store, new CidConfig(), agent, ui, run, gh: gh.RunAsync);

        await pipeline.UpdateAsync(_ct);

        // As after the end: the lesson is asked for and proposed, and the rule kept goes to the pull request with the fix.
        Assert.Null(run.Error);
        Assert.Equal(RunStatus.Done, run.Status);
        Assert.Contains("## The lesson in it", agent.Calls.Single(c => c.Prompt.Contains("## What the user asks")).Prompt);
        Assert.Equal([Lesson], ui.Proposed);
        Assert.Contains($"- {Lesson}", await Remote().RunAsync(_ct, "show", $"{run.Branch}:.cid/rules.md"));
        Assert.Equal(["pr view", "pr edit"], gh.Calls);
    }

    [Fact]
    public void A_rule_is_appended_to_the_list_and_not_kept_twice()
    {
        var root = Path.Combine(_root, "rules");

        // The first one makes the file, with a heading that says what it is.
        Assert.True(Rules.Keep(root, "  - Write before you change what is held in memory.  "));
        Assert.Equal(Rules.Heading + "\n- Write before you change what is held in memory.\n", File.ReadAllText(Rules.RepositoryPath(root)));

        // The next goes below it, and so does one after a rule of two lines; the same rule again, however it is spaced, goes nowhere.
        Assert.True(Rules.Keep(root, "After waiting on something slow,\r\n\r\ndo not write back a state read before."));
        Assert.False(Rules.Keep(root, "After waiting on something slow,  do not write back a state read before."));
        Assert.False(Rules.Keep(root, "  "));
        Assert.True(Rules.Keep(root, "Decide on the state on disk."));
        Assert.Equal(
            Rules.Heading
            + "\n- Write before you change what is held in memory.\n- After waiting on something slow,\n  do not write back a state read before.\n- Decide on the state on disk.\n",
            File.ReadAllText(Rules.RepositoryPath(root)));

        // A file people wrote by hand stays as they left it, line endings and all: the rule is only appended, in
        // their line endings, and the list begins below it after a blank line.
        File.WriteAllText(Rules.RepositoryPath(root), "# Our rules\r\n\r\nWe keep these.  \r\n");
        Assert.True(Rules.Keep(root, "Decide on the state on disk,\nnot on what a list still shows."));
        Assert.Equal(
            "# Our rules\r\n\r\nWe keep these.  \r\n\r\n- Decide on the state on disk,\r\n  not on what a list still shows.\r\n",
            File.ReadAllText(Rules.RepositoryPath(root)));

        // One that ends without a line break gets one before the rule; one that ends in a blank line already is not given another.
        File.WriteAllText(Rules.RepositoryPath(root), "- Keep it short.");
        Assert.True(Rules.Keep(root, "Name the rule."));
        Assert.Equal("- Keep it short.\n- Name the rule.\n", File.ReadAllText(Rules.RepositoryPath(root)));
        File.WriteAllText(Rules.RepositoryPath(root), "Our rules:\n\n");
        Assert.True(Rules.Keep(root, "Name the rule."));
        Assert.Equal("Our rules:\n\n- Name the rule.\n", File.ReadAllText(Rules.RepositoryPath(root)));

        // Without text in either file, the agents get no section; a missing folder counts as none.
        Assert.Equal("", Rules.ForAgents(new RunStore(Path.Combine(_root, "nobody")), Path.Combine(_root, "nowhere")));
    }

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

    // ---- Taking a run up again where it stopped -------------------------------------------------

    /// <summary>What the end of the process that works a run does to it, as when Meerkat exits: it is interrupted, not aborted.</summary>
    private static void Interrupt(Pipeline pipeline, CancellationTokenSource cancel)
    {
        pipeline.Interrupt();
        cancel.Cancel();
    }

    /// <summary>The same, while an agent is at work: its process is killed, and the call ends with the cancellation.</summary>
    private static Exception Killed(Pipeline pipeline, CancellationTokenSource cancel)
    {
        Interrupt(pipeline, cancel);
        return new OperationCanceledException(cancel.Token);
    }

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
        Assert.Equal(["implementation", "review", "fix", "review", "fix", "report"], agent.Calls.Skip(2).Select(c => c.Name));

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
        Assert.Equal(["implementation", "review", "fix", "review", "fix", "report"], agent.Calls.Skip(before).Select(c => c.Name));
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
        Assert.Equal(["report"], agent.Calls.Skip(before).Select(c => c.Name));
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
        Assert.Equal(["analysis", "implementation", "review", "fix", "review", "fix", "report"], agent.Calls.Skip(before).Select(c => c.Name));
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
        Assert.Equal(["implementation", "review", "fix", "review", "fix", "report"], agent.Calls.Skip(before).Select(c => c.Name));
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
        Assert.Equal(["report"], agent.Calls.Skip(before).Select(c => c.Name));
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

        // The first round, again: its reviewer reads what mutation testing found, and the implementer gets it with the findings.
        Assert.Null(saved.Error);
        Assert.Equal(RunStatus.Done, saved.Status);
        var review = agent.Calls[before];
        Assert.Equal("review", review.Name);
        Assert.Contains("## Faults the tests do not notice", review.Prompt);
        Assert.Contains("- M2 [minor]", review.Prompt);
        var fix = agent.Calls[before + 1];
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

    // ---- The queue ---------------------------------------------------------------------------

    private const string QueueAddress = "https://queue.example.invalid";

    /// <summary>A run of a task of the queue, taken by Alex, as cid take and Take in Meerkat set it up.</summary>
    private async Task<RunState> QueuedAsync()
    {
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "# SHOP-1: Add a greeting", _ct);
        state.Queue = new QueueLink { Server = QueueAddress, TaskId = "t1", Key = "SHOP-1", TakenBy = "Alex" };
        _store.Save(state);
        return state;
    }

    private static QueueClient Client(FakeQueue queue) => new(new HttpClient(queue), QueueAddress, "s3cret");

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

    private static string? Text(JsonObject? body, string key) => body?[key] is JsonValue value ? value.GetValue<string>() : null;

    /// <summary>Plays the queue: notes what it was told, and answers as the queue does.</summary>
    private sealed class FakeQueue : HttpMessageHandler
    {
        public List<(string Method, string Path, JsonObject? Body)> Told { get; } = [];

        /// <summary>No queue answers at the address, as when it is down or the network is.</summary>
        public bool Unreachable { get; init; }

        /// <summary>The task as it is now, no longer the run's: given back by hand, and maybe taken by someone else.</summary>
        public QueueTask? Meanwhile { get; init; }

        /// <summary>Where set, it answers only once this is through, as a queue that is slow.</summary>
        public TaskCompletionSource? Holds { get; init; }

        /// <summary>The task is no longer in the queue: it was removed meanwhile.</summary>
        public bool Gone { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Unreachable) throw new HttpRequestException("No such host is known.");
            Assert.Equal("Bearer s3cret", request.Headers.Authorization?.ToString());
            var body = request.Content is null ? null : JsonNode.Parse(await request.Content.ReadAsStringAsync(ct)) as JsonObject;
            var path = request.RequestUri!.AbsolutePath;
            lock (Told) Told.Add((request.Method.Method, path, body));
            if (Holds is { } held) await held.Task.WaitAsync(ct);
            if (Gone)
                return new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("""{"error": "There is no task t1."}""") };
            if (Meanwhile is not null)
                return new HttpResponseMessage(HttpStatusCode.Conflict) { Content = new StringContent(JsonSerializer.Serialize(Meanwhile, Json.Line)) };

            var task = new QueueTask
            {
                Id = "t1",
                Key = "SHOP-1",
                Status = path.EndsWith("/done", StringComparison.Ordinal) ? QueueTaskStatus.Done : QueueTaskStatus.Open,
                PrUrl = Text(body, "pr_url"),
            };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(task, Json.Line)) };
        }
    }

    [Fact]
    public async Task Images_that_come_with_the_task_are_kept_with_the_run_and_looked_at_by_the_agents_but_never_committed()
    {
        var agent = new FakeAgent();
        var mockup = Image("mockup.png");
        var flow = Image("flow.PNG");
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct, attachments: [mockup, flow]);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        // Copied into the folder of the run, and named in what another surface reads.
        Assert.Null(state.Error);
        Assert.Equal(RunStatus.Done, state.Status);
        var folder = _store.AttachmentsDir(state.Id);
        Assert.Equal(Path.Combine(_store.RunDir(state.Id), "attachments"), folder);
        Assert.Equal(["mockup.png", "flow.PNG"], _store.Load(state.Id)!.Attachments);
        Assert.Equal(File.ReadAllBytes(mockup), File.ReadAllBytes(Path.Combine(folder, "mockup.png")));
        Assert.Equal(File.ReadAllBytes(flow), File.ReadAllBytes(Path.Combine(folder, "flow.PNG")));
        var kept = _store.Attachments(state);
        Assert.Equal([Path.Combine(folder, "mockup.png"), Path.Combine(folder, "flow.PNG")], kept);

        // Nothing of them is in the worktree or on the branch.
        Assert.Equal("", (await new Git(state.WorktreePath).RunAsync(_ct, "status", "--porcelain")).Trim());
        Assert.DoesNotContain(Directory.EnumerateFiles(state.WorktreePath, "*", SearchOption.AllDirectories), Attachments.IsImage);
        var changed = await new Git(_repo).RunAsync(_ct, "diff", "--name-only", state.BaseCommit, state.Branch);
        Assert.Equal(["greeting.txt"], changed.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        // The analyst is told of them with the task; the implementer, the reviewer and the reporter
        // through the requirements, where they follow the task.
        var analyst = agent.Calls.First(c => c.Name == "analysis");
        var implementer = agent.Calls.Single(c => c.Name == "implementation");
        var reviewer = agent.Calls.First(c => c.Name == "review");
        var reporter = agent.Calls.Single(c => c.Name == "report");
        Assert.All([analyst, implementer, reviewer, reporter], call =>
        {
            Assert.Contains("### Images attached to the task", call.Prompt);
            Assert.Contains("Look at each with the Read tool", call.Prompt);
            Assert.All(kept, path => Assert.Contains($"- {path}\n", call.Prompt.ReplaceLineEndings("\n")));
        });
        var requirements = File.ReadAllText(_store.FilePath(state.Id, "requirements.md"));
        var task = requirements.IndexOf("### Task, as the user wrote it", StringComparison.Ordinal);
        var images = requirements.IndexOf("### Images attached to the task", StringComparison.Ordinal);
        Assert.InRange(images, task + 1, requirements.IndexOf("### Understanding", StringComparison.Ordinal));

        // Each may read the folder without asking: the analyst and the implementer it alone, the
        // review the whole folder of the run, which holds it.
        Assert.All(
            agent.Calls.Where(c => c.Name is "analysis" or "implementation" or "fix" or "report"),
            call => Assert.Equal([folder], call.ExtraDirectories));
        Assert.Equal([_store.RunDir(state.Id)], reviewer.ExtraDirectories);

        // The journal says it once, for the details of the pull request.
        var note = Assert.Single(_store.ReadJournal(state.Id), entry => entry.Text.StartsWith("The task came with", StringComparison.Ordinal));
        Assert.Equal((StageId.Analysis, JournalKind.Note, "The task came with 2 images: mockup.png, flow.PNG."), (note.Stage, note.Kind, note.Text));
        Assert.Contains("The task came with 2 images: mockup.png, flow.PNG.", File.ReadAllText(_store.FilePath(state.Id, "pr.md")));
    }

    [Fact]
    public async Task A_run_begins_its_conversation_before_its_journal_says_anything()
    {
        // The analyst fails at once, having said nothing: the run is still no run older than the chat.
        var agent = new FakeAgent { FailOn = "analysis" };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct, attachments: [Image("mockup.png")]);
        Assert.False(File.Exists(_store.FilePath(state.Id, "chat.jsonl")));

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Equal(RunStatus.Failed, state.Status);
        Assert.NotEmpty(_store.ReadJournal(state.Id));
        Assert.True(File.Exists(_store.FilePath(state.Id, "chat.jsonl")));
    }

    [Fact]
    public async Task Two_images_of_the_same_name_are_both_kept_under_names_of_their_own()
    {
        var first = Image("mockup.png", "a", 1);
        var second = Image("mockup.png", "b", 2);

        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct, attachments: [first, second]);

        Assert.Equal(["mockup.png", "mockup-2.png"], state.Attachments);
        Assert.Equal(File.ReadAllBytes(first), File.ReadAllBytes(Path.Combine(_store.AttachmentsDir(state.Id), "mockup.png")));
        Assert.Equal(File.ReadAllBytes(second), File.ReadAllBytes(Path.Combine(_store.AttachmentsDir(state.Id), "mockup-2.png")));
    }

    [Fact]
    public async Task A_file_that_is_not_there_or_no_image_is_refused_before_anything_is_set_up()
    {
        var gone = Path.Combine(_root, "gone.png");
        var missing = await Assert.ThrowsAsync<PipelineException>(() =>
            Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct, attachments: [Image("mockup.png"), gone]));
        Assert.Equal($"'{gone}' does not exist.", missing.Message);

        var notes = Path.Combine(_root, "notes.txt");
        File.WriteAllText(notes, "Make it blue.\n");
        var text = await Assert.ThrowsAsync<PipelineException>(() =>
            Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct, attachments: [Image("mockup.png"), notes]));
        Assert.Equal("'notes.txt' is not an image the agents can look at: PNG, JPEG, GIF or WebP.", text.Message);

        // No run folder, no worktree, no branch.
        Assert.Empty(Directory.Exists(_store.RunsDir) ? Directory.GetDirectories(_store.RunsDir) : []);
        Assert.Empty(Directory.Exists(_store.WorktreesDir) ? Directory.GetFileSystemEntries(_store.WorktreesDir) : []);
        var git = new Git(_repo);
        Assert.Equal("main", (await git.RunAsync(_ct, "branch", "--format=%(refname:short)")).Trim());
        Assert.Single((await git.RunAsync(_ct, "worktree", "list", "--porcelain")).Split('\n'), line => line.StartsWith("worktree ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_run_without_images_says_nothing_of_them()
    {
        var agent = new FakeAgent();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Empty(state.Attachments);
        Assert.False(Directory.Exists(_store.AttachmentsDir(state.Id)));
        Assert.All(agent.Calls, call => Assert.DoesNotContain("Images attached to the task", call.Prompt));
        Assert.All(agent.Calls.Where(c => c.Name is "analysis" or "implementation" or "fix"), call => Assert.Empty(call.ExtraDirectories));
        Assert.DoesNotContain(_store.ReadJournal(state.Id), entry => entry.Text.StartsWith("The task came with", StringComparison.Ordinal));

        // A run.json written before there were images loads as a run without them.
        var path = _store.FilePath(state.Id, "run.json");
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        Assert.True(json.Remove("attachments"));
        File.WriteAllText(path, json.ToJsonString());
        Assert.Empty(_store.Load(state.Id)!.Attachments);
    }

    [Fact]
    public async Task A_run_with_images_taken_up_again_in_its_implementation_still_reads_them()
    {
        var agent = new FakeAgent();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct, attachments: [Image("mockup.png")]);
        using var cancel = new CancellationTokenSource();
        var pipeline = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state);
        agent.During = request =>
        {
            if (request.Name == "implementation") throw Killed(pipeline, cancel);
        };

        await pipeline.RunAsync(cancel.Token);

        var saved = _store.Load(state.Id)!;
        Assert.Equal((RunStatus.Interrupted, StageStatus.Running), (saved.Status, saved.Stage(StageId.Implementation).Status));
        var before = agent.Calls.Count;
        agent.During = null;
        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), saved).ResumeAsync(_ct);

        // The implementer goes on in its session, and it and every later call may still read the images.
        Assert.Null(saved.Error);
        Assert.Equal(RunStatus.Done, saved.Status);
        var calls = agent.Calls.Skip(before).ToList();
        Assert.Equal(("implementation", true), (calls[0].Name, calls[0].Resume));
        var folder = _store.AttachmentsDir(state.Id);
        Assert.All(calls.Where(c => c.Name is "implementation" or "fix" or "report"), call => Assert.Equal([folder], call.ExtraDirectories));
        Assert.Contains(Path.Combine(folder, "mockup.png"), calls.First(c => c.Name == "review").Prompt);

        // Said once, at the first start, and not again where the run was taken up.
        Assert.Single(_store.ReadJournal(state.Id), entry => entry.Text == "The task came with 1 image: mockup.png.");
    }

    [Fact]
    public async Task An_image_deleted_from_the_folder_of_the_run_is_named_to_no_agent()
    {
        var agent = new FakeAgent();
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct, attachments: [Image("mockup.png"), Image("flow.png")]);
        var folder = _store.AttachmentsDir(state.Id);
        File.Delete(Path.Combine(folder, "flow.png"));

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        // The run goes on with the image that is left, and no agent is sent to look for one that is not there.
        Assert.Null(state.Error);
        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal([Path.Combine(folder, "mockup.png")], _store.Attachments(state));
        var told = new[] { "analysis", "implementation", "review" }.Select(name => agent.Calls.First(c => c.Name == name));
        Assert.All(told, call =>
        {
            Assert.Contains(Path.Combine(folder, "mockup.png"), call.Prompt);
            Assert.DoesNotContain(Path.Combine(folder, "flow.png"), call.Prompt);
        });
    }

    /// <summary>A small PNG, written where a user keeps a mockup. The pipeline copies it and never decodes it.</summary>
    private string Image(string name, string folder = "pictures", byte mark = 0)
    {
        var directory = Path.Combine(_root, folder);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, name);
        File.WriteAllBytes(path, [.. Convert.FromBase64String(OnePixel), mark]);
        return path;
    }

    private const string OnePixel = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==";

    private sealed class ScriptedUser : IRunInteraction
    {
        public List<string> Asked { get; } = [];
        public PlanDecision Plan { get; init; } = new(PlanChoice.Approve);
        public EscalationChoice Escalation { get; init; } = EscalationChoice.Abort;
        public int Escalations { get; private set; }
        public int Plans { get; private set; }

        /// <summary>Done instead of answering, once, when the run asks this: the question waits until it is taken back.</summary>
        public Dictionary<AskKind, Action> Instead { get; } = [];

        private bool Waits<T>(AskKind kind, CancellationToken ct, out Task<T> waiting)
        {
            waiting = Task.FromResult(default(T)!);
            if (!Instead.Remove(kind, out var act)) return false;
            var source = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
            ct.Register(() => source.TrySetCanceled(ct));
            act();
            waiting = source.Task;
            return true;
        }

        public Task<IReadOnlyList<string>> AnswerQuestionsAsync(IReadOnlyList<AnalysisQuestion> questions, CancellationToken ct)
        {
            Asked.AddRange(questions.Select(q => q.Question));
            if (Waits<IReadOnlyList<string>>(AskKind.Questions, ct, out var waiting)) return waiting;
            return Task.FromResult<IReadOnlyList<string>>(questions.Select(_ => "hello").ToList());
        }

        public Task<PlanDecision> ReviewPlanAsync(AnalysisResult analysis, CancellationToken ct)
        {
            Plans++;
            return Waits<PlanDecision>(AskKind.Plan, ct, out var waiting) ? waiting : Task.FromResult(Plan);
        }

        public Task<EscalationChoice> ResolveEscalationAsync(IReadOnlyList<Finding> open, int rounds, CancellationToken ct)
        {
            Escalations++;
            return Waits<EscalationChoice>(AskKind.Escalation, ct, out var waiting) ? waiting : Task.FromResult(Escalation);
        }

        /// <summary>Done instead of deciding, once, when the pull request is asked about: the question waits until it is taken back.</summary>
        public Action? AtPublish { get; set; }
        public int Publishes { get; private set; }

        /// <summary>What is decided when the pull request is asked about.</summary>
        public PublishChoice Publishing { get; init; } = PublishChoice.KeepLocal;

        public Task<PublishChoice> ConfirmPublishAsync(PrDraft draft, CancellationToken ct)
        {
            Publishes++;
            if (AtPublish is not { } act) return Task.FromResult(Publishing);
            AtPublish = null;
            var waiting = new TaskCompletionSource<PublishChoice>(TaskCreationOptions.RunContinuationsAsynchronously);
            ct.Register(() => waiting.TrySetCanceled(ct));
            act();
            return waiting.Task;
        }

        public List<PermissionQuestion> Permissions { get; } = [];
        public Func<PermissionQuestion, PermissionAnswer> Permit { get; init; } = _ => new PermissionAnswer(true);

        public Task<PermissionAnswer> AllowAsync(PermissionQuestion question, CancellationToken ct)
        {
            Permissions.Add(question);
            return Task.FromResult(Permit(question));
        }

        /// <summary>The rules proposed to the user, in the order they were asked about.</summary>
        public List<string> Proposed { get; } = [];

        /// <summary>What the user decides on a proposed rule; without it, they decline.</summary>
        public Func<string, RuleDecision> Rule { get; init; } = _ => new RuleDecision(false);

        public Task<RuleDecision> ConfirmRuleAsync(string rule, CancellationToken ct)
        {
            Proposed.Add(rule);
            return Waits<RuleDecision>(AskKind.Rule, ct, out var waiting) ? waiting : Task.FromResult(Rule(rule));
        }
    }

    /// <summary>Plays gh for a pull request that is open: says how it stands, and takes its new text.</summary>
    private sealed class FakeGh
    {
        public string State { get; init; } = "OPEN";

        /// <summary>The first two words of each call, such as "pr view".</summary>
        public List<string> Calls { get; } = [];

        public Task<ProcResult> RunAsync(IReadOnlyList<string> args, string directory, CancellationToken ct)
        {
            Calls.Add(string.Join(' ', args.Take(2)));
            return Task.FromResult(args switch
            {
                ["pr", "view", PrUrl, ..] => new ProcResult(0, $$"""{"state":"{{State}}","mergeable":"CONFLICTING"}""", ""),
                ["pr", "edit", PrUrl, ..] => new ProcResult(0, "", ""),
                _ => new ProcResult(1, "", $"unexpected: gh {string.Join(' ', args)}"),
            });
        }
    }

    /// <summary>Plays all four agents: asks one question, writes a typo, finds it, fixes it.</summary>
    private sealed class FakeAgent : IAgentRunner
    {
        public const string Reasoning = "I-thought-helo-was-fine";
        private int _reviews;

        public List<AgentRequest> Calls { get; } = [];
        public List<PermissionAnswer> Answers { get; } = [];

        /// <summary>Called as each call begins: where a test has the user write while an agent works.</summary>
        public Action<AgentRequest>? During { get; set; }

        /// <summary>What the agents took from their mailbox, as a real one reads what comes in while it works.</summary>
        public List<string> Read { get; } = [];

        /// <summary>The implementer stops once to ask how to go on.</summary>
        public bool StopsToAsk { get; init; }

        /// <summary>What the implementer does when it is told what came in on the main branch, given its worktree.</summary>
        public Action<string>? CatchesUp { get; init; }

        /// <summary>Where the analyst says the task meets another run at work.</summary>
        public List<string> Overlaps { get; init; } = [];

        /// <summary>The patterns the analyst says the plan follows.</summary>
        public List<string> Patterns { get; init; } = [];

        /// <summary>Where the analyst says the plan extends code that has outgrown its place.</summary>
        public List<string> Structure { get; init; } = [];

        /// <summary>What the implementer changes besides greeting.txt, given its worktree.</summary>
        public Action<string>? AlsoChanges { get; init; }

        /// <summary>Whether the implementer changes something for what the user asks, or only answers.</summary>
        public bool DoesWhatIsAsked { get; init; } = true;

        /// <summary>What the implementer says each request of the user was: "correction", "wish", or nothing, as an own copy of the prompt would leave it.</summary>
        public string RequestKind { get; init; } = "wish";

        /// <summary>Taken up again in the round of what the user asked, the implementer answers none of the requests.</summary>
        public bool GoesOnWithoutAnswers { get; init; }
        public bool AlwaysBlocking { get; init; }
        public string? FailOn { get; init; }

        /// <summary>The agent named in <see cref="FailOn"/> fails its first call only, as one does that ran into its time or the usage limit.</summary>
        public bool FailsOnce { get; init; }

        private bool _failed;

        /// <summary>Sessions Claude Code no longer has: a call that takes one up again fails, as it does there.</summary>
        public HashSet<string> Forgotten { get; } = [];
        public bool ImplementsNothing { get; init; }

        /// <summary>The implementer returns its result inside the object it was asked for, as a real one does.</summary>
        public bool Wraps { get; init; }

        /// <summary>Whether the implementer meets something the settings of Claude Code leave to the user.</summary>
        public bool Asks { get; init; }

        /// <summary>The analyst answers the task instead of planning a change.</summary>
        public string? Answer { get; init; }

        /// <summary>What the implementer asks leave for besides, one after the other.</summary>
        public List<ToolCall> AsksFor { get; init; } = [];

        /// <summary>The implementer also writes a file of code, with a test project beside it.</summary>
        public bool WritesCode { get; init; }

        /// <summary>What the mutation tester proposes.</summary>
        public List<Mutant> Mutants { get; init; } = [];

        /// <summary>What the implementer answers to a fault the tests did not notice: "fixed" or "rejected".</summary>
        public string MutantAction { get; init; } = "fixed";

        private bool Fixes => !MutantAction.Trim().Equals("rejected", StringComparison.OrdinalIgnoreCase);

        /// <summary>The first review finds nothing that blocks, so what there is goes to the implementer after it.</summary>
        public bool PassesAtOnce { get; init; }

        /// <summary>How the prompt of the review of the fixes after the review is told from that of a whole round.</summary>
        public const string ReviewOfTheFixes = "## What they answer";

        /// <summary>The first review of the fixes after the review finds that one of them breaks something; the implementer mends it.</summary>
        public bool FixBreaksOnce { get; init; }

        private int _reviewsOfTheFixes;

        /// <summary>The tests the implementer names in that answer. It writes the file of each, as one that added a test does.</summary>
        public List<MutantTest> MutantTests { get; init; } = [];

        /// <summary>The lesson the implementer gives with each answer to what the user asks, asked for or not.</summary>
        public string Lesson { get; init; } = "";

        /// <summary>Where set, the lesson it gives with the answer to the request of that id, in place of <see cref="Lesson"/>.</summary>
        public Func<string, string>? LessonFor { get; init; }

        /// <summary>Where set, the message it gives for the commit that keeps a lesson, made from the lesson.</summary>
        public Func<string, string>? LessonMessage { get; init; }

        /// <summary>The ids of what the user asks that the implementer does not do: it answers them with "rejected".</summary>
        public HashSet<string> Rejects { get; init; } = [];

        /// <summary>The rule the first review finds the change to break; that finding blocks.</summary>
        public string? BreaksRule { get; init; }

        /// <summary>How many steps the reporter says it left for a person; set between runs to have a report written again count otherwise.</summary>
        public int RetestSteps { get; set; } = 1;

        public Task<AgentResult> RunAsync(AgentRequest request, Action<string> onActivity, CancellationToken ct)
        {
            Calls.Add(request);
            onActivity($"working on {request.Name}");
            request.Said?.Invoke($"Looking at {request.Name}.");
            During?.Invoke(request);
            if (request.Inbox is { } inbox) Read.AddRange(inbox.TakeAll());

            // Where it has someone to ask, the implementer asks before it runs the tests.
            if (Asks && request is { Name: "implementation", Permission: { } ask })
                Answers.Add(ask(new ToolCall("Bash", "Run the tests", "dotnet test"), ct).GetAwaiter().GetResult());
            if (request is { Name: "implementation", Permission: { } leave })
                foreach (var call in AsksFor) Answers.Add(leave(call, ct).GetAwaiter().GetResult());
            if (request.Resume && Forgotten.Contains(request.SessionId))
                return Task.FromResult(new AgentResult(false, null, "", 0, $"No conversation found with session ID: {request.SessionId}"));
            if (request.Name == FailOn && !(FailsOnce && _failed))
            {
                _failed = true;
                return Task.FromResult(new AgentResult(false, null, "", 0, "boom"));
            }

            var greeting = Path.Combine(request.WorkingDirectory, "greeting.txt");
            object result;
            switch (request.Name)
            {
                case "analysis" when Answer is not null:
                    result = new AnalysisResult { Understanding = "An analysis is wanted.", Answer = Answer };
                    break;
                case "analysis" when !request.Resume:
                    result = new AnalysisResult
                    {
                        Understanding = "A greeting file is wanted.",
                        Questions = [new AnalysisQuestion { Question = "Which greeting?", Why = "It is the content.", Options = ["hello", "hi"] }],
                        Plan = ["Write greeting.txt"],
                    };
                    break;
                case "analysis":
                    result = new AnalysisResult
                    {
                        Understanding = "A file greeting.txt that says hello.",
                        Plan = ["Write greeting.txt with the word hello"],
                        Assumptions = ["Lower case"],
                        Files = ["README.md: says where such files go"],
                        Overlaps = Overlaps,
                        Patterns = Patterns,
                        Structure = Structure,
                    };
                    break;
                case "implementation" when StopsToAsk && !request.Resume:
                    result = new ImplementationResult
                    {
                        Summary = "Stopped before writing.",
                        Question = new AnalysisQuestion { Question = "Bytes or lines?", Why = "The code cuts by bytes; the task says lines.", Options = ["Lines", "Bytes"] },
                    };
                    break;
                case "implementation" when ImplementsNothing:
                    result = new ImplementationResult { Summary = "Nothing done: the code this builds on is not here.\n\nRead the places again.", OpenIssues = ["Finding 4 needs more care."] };
                    break;
                case "mutation":
                    result = new MutationProposal { Mutants = Mutants };
                    break;
                case "implementation":
                    File.WriteAllText(greeting, "helo\n");
                    AlsoChanges?.Invoke(request.WorkingDirectory);
                    if (WritesCode)
                    {
                        File.WriteAllText(Path.Combine(request.WorkingDirectory, "greeting.cs"), "return \"helo\";\nreturn word.Trim();\n");
                        Directory.CreateDirectory(Path.Combine(request.WorkingDirectory, "tests"));
                        File.WriteAllText(Path.Combine(request.WorkingDirectory, "tests", "Tests.csproj"), "<Project />\n");
                        File.WriteAllText(Path.Combine(request.WorkingDirectory, "tests", "GreetingTests.cs"), "// tests\n");
                    }

                    result = new ImplementationResult
                    {
                        Summary = Reasoning,
                        CommitMessage = "Add greeting",
                        Assumptions = ["A trailing newline is wanted"],
                        Verification = "Nothing to build.",
                        Tried = ["Ran greeting.txt through cat: it says helo.", " ", "Ran wc -l on greeting.txt: 1 line."],
                        HowToTest = ["Open greeting.txt in the editor you use: it says hello. Needs a person: an app on a display."],
                    };
                    break;
                case "review" when BreaksRule is not null && _reviews == 0:
                    _reviews++;
                    result = new ReviewResult
                    {
                        Summary = "Read it.",
                        Findings = [new Finding { Severity = "blocking", File = "greeting.txt", Line = 1, Title = "Written before it is checked", Detail = "It writes the file and checks the word after.", Rule = BreaksRule }],
                    };
                    break;
                case "review" when request.Prompt.Contains(ReviewOfTheFixes):
                    _reviews++;
                    result = new ReviewResult
                    {
                        Summary = "Read the fixes.",
                        Findings = ++_reviewsOfTheFixes == 1 && FixBreaksOnce
                            ? [new Finding { Severity = "blocking", File = "greeting.txt", Line = 1, Title = "Breaks the greeting", Detail = "The fix lost the last line." }]
                            : [new Finding { Severity = "minor", File = "greeting.txt", Title = "Short of its finding", Detail = "The test checks only the first line." }],
                    };
                    break;
                case "review":
                    _reviews++;
                    result = new ReviewResult
                    {
                        Summary = "Read it.",
                        Findings = (_reviews == 1 && !PassesAtOnce) || AlwaysBlocking
                            ? [new Finding { Severity = "blocking", File = "greeting.txt", Line = 1, Title = "Typo", Detail = "It says helo." }]
                            : [new Finding { Severity = "minor", File = "greeting.txt", Title = "No test", Detail = "Nothing checks the file." }],
                    };
                    break;
                case "fix" when request.Prompt.Contains("## What came in on"):
                    CatchesUp?.Invoke(request.WorkingDirectory);
                    result = new FixResult { CommitMessage = "", Verification = "Built it and ran the tests: they pass." };
                    break;
                case "fix" when request.Prompt.Contains("## What the user asks"):
                    result = Requests(request.Prompt, greeting);
                    break;
                case "fix" when request.Resume && request.Prompt.Contains("Your work stopped") && CutOff() is { } cut:
                    // Taken up again in the round of what the user asked, it goes on with those requests.
                    result = GoesOnWithoutAnswers ? new FixResult { CommitMessage = "" } : Requests(cut.Prompt, greeting);
                    break;
                case "fix" when request.Prompt.Contains("Breaks the greeting"):
                    File.AppendAllText(greeting, "and welcome\n");
                    result = new FixResult
                    {
                        CommitMessage = "Keep the last line of the greeting",
                        Responses = Regex.Matches(request.Prompt, @"^- (R\d+-\d+) \[", RegexOptions.Multiline)
                            .Select(match => new FindingResponse { FindingId = match.Groups[1].Value, Action = "fixed", Note = "Put the last line back." })
                            .ToList(),
                        Verification = "Ran the whole test suite: it passes.",
                    };
                    break;
                case "fix" when request.Prompt.Contains("R2-1"):
                    result = new FixResult
                    {
                        CommitMessage = "Nothing",
                        Responses = [new FindingResponse { FindingId = "R2-1", Action = "rejected", Note = "A test is outside the requirements." }],
                    };
                    break;
                case "fix":
                    File.WriteAllText(greeting, "hello\n");
                    var faults = Mutants.Select((_, i) => $"M{i + 1}").Where(id => request.Prompt.Contains($"- {id} [")).ToList();
                    if (faults.Count > 0 && Fixes)
                    {
                        foreach (var test in MutantTests)
                            File.WriteAllText(Path.Combine(request.WorkingDirectory, test.File), "// tests\n");
                    }

                    result = new FixResult
                    {
                        CommitMessage = "Fix typo in greeting",
                        Responses =
                        [
                            new FindingResponse { FindingId = "R1-1", Action = "fixed", Note = "Spelled it right." },
                            .. faults.Select(id => new FindingResponse
                            {
                                FindingId = id,
                                Action = MutantAction,
                                Note = Fixes ? "Added a test for it." : "No caller passes a space in front.",
                                Tests = Fixes ? MutantTests : [],
                            }),
                        ],
                        Verification = "Read the file.",
                    };
                    break;
                case "report":
                    result = new PrDraft { Title = " Add greeting ", Body = "## Summary\n\nAdds a greeting.", RetestSteps = RetestSteps };
                    break;
                default:
                    throw new InvalidOperationException(request.Name);
            }

            var json = JsonSerializer.SerializeToElement(result, result.GetType(), Json.Indented);
            if (Wraps && request.ResultProperty is { } property)
                json = JsonSerializer.SerializeToElement(new Dictionary<string, JsonElement> { [property] = json });
            return Task.FromResult(new AgentResult(true, json, "", 0.01, null));
        }

        /// <summary>What the implementer answers to the requests of the user in a prompt: each done, or answered.</summary>
        private FixResult Requests(string prompt, string greeting)
        {
            if (DoesWhatIsAsked) File.AppendAllText(greeting, "asked for\n");
            return new FixResult
            {
                CommitMessage = DoesWhatIsAsked ? "Do what was asked" : "",
                Responses = Regex.Matches(prompt, @"^- (U\d+):", RegexOptions.Multiline)
                    .Select(match => new FindingResponse
                    {
                        FindingId = match.Groups[1].Value,
                        Action = Rejects.Contains(match.Groups[1].Value) ? "rejected" : "fixed",
                        Kind = RequestKind,
                        Note = DoesWhatIsAsked ? "Trimmed the empty lines." : "It trims them already, in Tail().",
                        Lesson = LessonFor?.Invoke(match.Groups[1].Value) ?? Lesson,
                        LessonCommitMessage = LessonMessage?.Invoke(LessonFor?.Invoke(match.Groups[1].Value) ?? Lesson) ?? "",
                    })
                    .ToList(),
                Verification = DoesWhatIsAsked ? "Read the file." : "",
            };
        }

        /// <summary>The call before this one of the implementer in a round of fixes, where it worked what the user asked.</summary>
        private AgentRequest? CutOff() =>
            Calls.Take(Calls.Count - 1).LastOrDefault(call => call.Name == "fix") is { } before && before.Prompt.Contains("## What the user asks")
                ? before
                : null;
    }
}
