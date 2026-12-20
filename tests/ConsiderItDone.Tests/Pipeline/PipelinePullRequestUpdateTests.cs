using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ConsiderItDone.Core;

namespace ConsiderItDone.Tests;

/// <summary>Bringing a pull request up to date: conflicts, what the user writes meanwhile, and what came in while it was done.</summary>
public sealed class PipelinePullRequestUpdateTests : PipelineTestBase
{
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

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), run, forges: new Forges(gh.RunAsync)).UpdateAsync(_ct);

        Assert.Null(run.Error);
        Assert.Equal(RunStatus.Done, run.Status);

        // The implementer resolved the conflicts in its session; as that changed the change, what it
        // changed was reviewed and the change written up again, and nobody was asked before the push:
        // the pull request is open.
        var names = agent.Calls.Skip(before).Where(c => c.Name != "review-failures").Select(c => c.Prompt.Contains("## What came in on") ? "catch-up" : c.Name).ToList();
        Assert.Equal(["catch-up", "review", "report"], names);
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
        var pipeline = new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), run, forges: new Forges(new FakeGh().RunAsync));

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

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), run, forges: new Forges(gh.RunAsync)).UpdateAsync(_ct);

        // The implementer built and tested the two together and changed nothing: the change is the one reviewed.
        Assert.Null(run.Error);
        Assert.Equal(RunStatus.Done, run.Status);
        Assert.Equal(["catch-up"], agent.Calls.Skip(before).Where(c => c.Name != "review-failures").Select(c => c.Prompt.Contains("## What came in on") ? "catch-up" : c.Name));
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

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), run, forges: new Forges(gh.RunAsync)).UpdateAsync(_ct);

        // The first merge fit as it was; the second did not, so the change was reviewed and written up before it went out.
        Assert.Null(run.Error);
        Assert.Equal(RunStatus.Done, run.Status);
        var names = agent.Calls.Skip(before).Where(c => c.Name != "review-failures").Select(c => c.Prompt.Contains("## What came in on") ? "catch-up" : c.Name).ToList();
        Assert.Equal(["catch-up", "catch-up", "review", "report"], names);
        Assert.Contains(FakeAgent.ReviewOfTheMerge, agent.Calls.Skip(before).Single(call => call.Name == "review").Prompt);
        Assert.All(run.Stages, stage => Assert.Equal(StageStatus.Done, stage.Status));
        Assert.Equal(0, (await Remote().TryRunAsync(_ct, "merge-base", "--is-ancestor", later!, run.Branch)).Code);
        Assert.Equal("fit", (await Remote().LineAsync(_ct, "show", $"{run.Branch}:fit.txt")).Trim());
        Assert.Single(gh.Calls, call => call == "pr edit");
    }

    [Fact]
    public async Task A_conflict_resolved_while_a_pull_request_is_brought_up_to_date_is_reviewed_alone_and_what_that_finds_goes_to_the_pull_request()
    {
        var git = await WithRemoteAsync();
        var agent = new FakeAgent
        {
            PassesAtOnce = true,
            AlsoChanges = worktree => File.WriteAllText(Path.Combine(worktree, "extra.txt"), "extra\n"),
            CatchesUp = worktree => File.WriteAllText(Path.Combine(worktree, "greeting.txt"), "hello\n"),
        };
        var published = await PublishedAsync(git, agent);
        await PushToMainAsync(git, "greeting.txt", "hallo\n", "Greet in German");
        var before = agent.Calls.Count;
        var run = _store.Load(published.Id)!;

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), run, forges: new Forges(new FakeGh().RunAsync)).UpdateAsync(_ct);

        // One reviewer, of the merge alone: no reviewer of the whole, none of failure paths, and no fix round.
        Assert.Null(run.Error);
        Assert.Equal(RunStatus.Done, run.Status);
        var calls = agent.Calls.Skip(before).ToList();
        Assert.Equal(["fix", "review", "report"], calls.Select(call => call.Name));
        var review = calls[1].Prompt.ReplaceLineEndings("\n");
        Assert.Contains(FakeAgent.ReviewOfTheMerge, review);
        Assert.Contains("Since then other changes went into origin/main", Regex.Replace(review, @"\s+", " "));
        Assert.Contains("Merging it left conflicts in greeting.txt, which the implementer resolved.", review);

        // What it reads is the merge against both sides, for the file with the conflict, and not the whole change.
        var round = run.Stage(StageId.Review).Round;
        var diff = File.ReadAllText(_store.FilePath(run.Id, $"review-{round}.diff")).ReplaceLineEndings("\n");
        Assert.Contains(_store.FilePath(run.Id, $"review-{round}.diff"), review);
        Assert.Contains("# The files that had conflicts, as merged, against this change as it was before (git diff <merge>^1 <merge>)", diff);
        Assert.Contains("# The same files, as merged, against origin/main (git diff <merge>^2 <merge>)", diff);
        Assert.Contains("-hallo\n+hello", diff);
        Assert.DoesNotContain("extra.txt", diff);

        // Nothing blocks, so what it found is not handed on: it is left for the pull request.
        var journal = _store.ReadJournal(run.Id);
        Assert.Contains(journal, entry => entry.Text.StartsWith(
            $"What bringing the branch up to date with origin/main changed was reviewed in round {round}, and not the whole change again: nothing blocks; 1 minor finding left for the pull request.", StringComparison.Ordinal));
        Assert.Contains(journal, entry => entry.Kind == JournalKind.Open && entry.Text.StartsWith(
            "Left for the pull request by the review of what bringing the branch up to date changed, not handed to the implementer: ", StringComparison.Ordinal));
        Assert.Equal("1 minor finding in what bringing the branch up to date changed, for the pull request", run.Stage(StageId.Review).Detail);
    }

    [Fact]
    public async Task A_resolution_that_breaks_something_goes_back_to_the_implementer_and_its_fix_is_reviewed_alone_as_well()
    {
        var git = await WithRemoteAsync();
        var agent = new FakeAgent
        {
            PassesAtOnce = true,
            MergeBreaksOnce = true,
            CatchesUp = worktree => File.WriteAllText(Path.Combine(worktree, "greeting.txt"), "hello\n"),
        };
        var published = await PublishedAsync(git, agent);
        await PushToMainAsync(git, "greeting.txt", "hallo\n", "Greet in German");
        var before = agent.Calls.Count;
        var run = _store.Load(published.Id)!;

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), run, forges: new Forges(new FakeGh().RunAsync)).UpdateAsync(_ct);

        Assert.Null(run.Error);
        Assert.Equal(RunStatus.Done, run.Status);
        var calls = agent.Calls.Skip(before).ToList();
        Assert.Equal(["fix", "review", "fix", "review", "report"], calls.Select(call => call.Name));
        Assert.Contains(FakeAgent.ReviewOfTheMerge, calls[1].Prompt);
        Assert.Contains("Drops what came in", calls[2].Prompt);

        // The fix is reviewed as the fixes after a review are: what changed since, against the finding it answers.
        Assert.Contains(FakeAgent.ReviewOfTheFixes, calls[3].Prompt);
        Assert.DoesNotContain(FakeAgent.ReviewOfTheMerge, calls[3].Prompt);
        Assert.Contains("Drops what came in", calls[3].Prompt);
        Assert.Equal("hello\nhallo", (await Remote().RunAsync(_ct, "show", $"{run.Branch}:greeting.txt")).ReplaceLineEndings("\n").Trim());
        Assert.Contains(_store.ReadJournal(run.Id), entry => entry.Text.StartsWith("What bringing the branch up to date with origin/main changed was reviewed in round", StringComparison.Ordinal));
    }

    [Fact]
    public void The_reviewer_of_a_merge_is_asked_whether_both_changes_are_kept_and_not_for_the_whole_change_again()
    {
        Assert.Contains("review-merge", Prompts.Names);
        var prompt = Regex.Replace(Prompts.BuiltIn("review-merge"), @"\s+", " ");
        Assert.Contains("You review only what bringing it up to date changed", prompt);
        Assert.Contains("Whether the resolution keeps both changes", prompt);
        Assert.Contains("Whether it drops anything of either side, or has anything twice.", prompt);
        Assert.Contains("Do not review the rest of the change again", prompt);
        Assert.Contains("Anything else worth knowing is `minor`: it is not handed on, but goes to the pull request.", prompt);
        foreach (var slot in new[] { "{{requirements}}", "{{rules}}", "{{target}}", "{{resolution}}", "{{diff_path}}" })
            Assert.Contains(slot, Prompts.BuiltIn("review-merge"));
    }
}
