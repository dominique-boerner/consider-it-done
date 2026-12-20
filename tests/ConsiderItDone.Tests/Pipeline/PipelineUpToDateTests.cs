using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ConsiderItDone.Core;

namespace ConsiderItDone.Tests;

/// <summary>When the pull request of a run that ended is brought up to date, and when it is not.</summary>
public sealed class PipelineUpToDateTests : PipelineTestBase
{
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

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), run, forges: new Forges(gh.RunAsync)).UpdateAsync(_ct);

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

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), run, forges: new Forges(gh.RunAsync)).UpdateAsync(_ct);

        // It failed, and nothing went to the pull request.
        Assert.Equal(RunStatus.Failed, run.Status);
        Assert.Equal("The implementer left conflict markers in greeting.txt after merging origin/main.", run.Error);
        Assert.Equal(pushed, await Remote().LineAsync(_ct, "rev-parse", run.Branch));

        var saved = _store.Load(run.Id)!;
        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), saved, forges: new Forges(gh.RunAsync)).ResumeAsync(_ct);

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
            () => new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), run, forges: new Forges(new FakeGh { State = state }.RunAsync)).UpdateAsync(_ct));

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
        var open = await PullRequests.OpenAsync(_repo, new CidConfig(), _ct, new Forges(gh));

        Assert.NotNull(open);
        Assert.Equal(Mergeable.Conflicting, open["https://github.com/o/r/pull/1"]);
        Assert.Equal(Mergeable.Yes, open["https://github.com/o/r/pull/2"]);
        Assert.Equal(Mergeable.Unknown, open["https://github.com/o/r/pull/3"]);

        // Without gh, or where it fails, nothing is known, and nothing is taken for a conflict.
        Assert.Null(await PullRequests.OpenAsync(_repo, new CidConfig(), _ct, new Forges((_, _, _) => throw new PipelineException("'gh' was not found. Is it installed and on the PATH?"))));
        Assert.Null(await PullRequests.OpenAsync(_repo, new CidConfig(), _ct, new Forges((_, _, _) => Task.FromResult(new ProcResult(1, "", "not logged in")))));
        Assert.Null(await PullRequests.StatusAsync(PrUrl, _repo, _ct, new Forges((_, _, _) => Task.FromResult(new ProcResult(1, "", "not logged in")))));
    }
}
