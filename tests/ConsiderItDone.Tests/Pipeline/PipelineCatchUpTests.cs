using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ConsiderItDone.Core;

namespace ConsiderItDone.Tests;

/// <summary>Bringing the branch of a run up to date with what came in on the main branch while it works.</summary>
public sealed class PipelineCatchUpTests : PipelineTestBase
{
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
        var names = agent.Calls.Where(c => c.Name != "review-failures").Select(c => c.Prompt.Contains("## What came in on") ? "catch-up" : c.Name).ToList();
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
        var names = agent.Calls.Where(c => c.Name != "review-failures").Select(c => c.Prompt.Contains("## What came in on") ? "catch-up" : c.Name).ToList();
        Assert.Equal(["report", "catch-up", "review"], names.Skip(names.IndexOf("report")).Take(3));

        // The change was reviewed before the user was asked, so only what came of the merge is reviewed now.
        Assert.Contains(FakeAgent.ReviewOfTheMerge, agent.Calls.Last(call => call.Name == "review").Prompt);
        Assert.Equal(1, agent.Calls.Count(call => call.Name == "review-failures"));
        Assert.Equal(2, names.Count(name => name == "report"));
        Assert.Single(_store.ReadChat(state.Id), entry => entry is { Kind: ChatKind.Decided, Text: "Push and open the pull request." });
        Assert.Equal("", await git.LineAsync(_ct, "ls-remote", "--heads", "origin", state.Branch));
    }
}
