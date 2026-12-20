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

        // The implementer resolved the conflicts in its session; as that changed the change, it was
        // reviewed and written up again, and nobody was asked before the push: the pull request is open.
        var names = agent.Calls.Skip(before).Where(c => c.Name != "review-failures").Select(c => c.Prompt.Contains("## What came in on") ? "catch-up" : c.Name).ToList();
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
        Assert.Equal(["catch-up", "catch-up", "review", "fix", "report"], names);
        Assert.All(run.Stages, stage => Assert.Equal(StageStatus.Done, stage.Status));
        Assert.Equal(0, (await Remote().TryRunAsync(_ct, "merge-base", "--is-ancestor", later!, run.Branch)).Code);
        Assert.Equal("fit", (await Remote().LineAsync(_ct, "show", $"{run.Branch}:fit.txt")).Trim());
        Assert.Single(gh.Calls, call => call == "pr edit");
    }
}
