using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ConsiderItDone.Core;

namespace ConsiderItDone.Tests;

/// <summary>How a rule is kept: written once, committed, and asked again where a run stopped while it waited.</summary>
public sealed class PipelineRuleKeepingTests : PipelineTestBase
{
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
}
