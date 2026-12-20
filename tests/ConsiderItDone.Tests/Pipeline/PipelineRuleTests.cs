using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ConsiderItDone.Core;

namespace ConsiderItDone.Tests;

/// <summary>Rules from what the user finds after the end of a run: which requests bring one, and who is given them.</summary>
public sealed class PipelineRuleTests : PipelineTestBase
{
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
        Assert.Equal(["fix", "review", "fix", "review", "report"], agent.Calls.Skip(before).Names());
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
        Assert.Equal(["fix", "review", "fix", "review", "report"], agent.Calls.Skip(before).Names());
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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Requirements_that_quote_the_markers_of_a_part_reach_the_implementer_as_they_were_written(bool userInterface)
    {
        // A task on cid itself quotes the markers, each on a line of its own as in the prompt; they are not taken for a part.
        const string task = "Put the part between {{#interface}} and {{/interface}} in the prompt, like this:\n\n{{#interface}}\n- Test it as a user.\n{{/interface}}";
        var agent = new FakeAgent { Files = userInterface ? ["src/Web/Components/Bell.razor: the bell"] : ["README.md: says where such files go"] };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, task, _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        var prompt = agent.Calls.Single(c => c.Name == "implementation").Prompt.ReplaceLineEndings("\n");
        Assert.Contains(task, prompt);
        Assert.Equal(userInterface, prompt.Contains("- This change touches a user interface", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_finding_that_breaks_a_rule_names_it()
    {
        const string rule = "Check the word before it is written.";
        var agent = new FakeAgent { BreaksRule = rule };
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        // It blocks, and the journal, the implementer, the next reviewer and the reporter read the rule with it;
        // the folded journal of the pull request shows the finding by its first sentence.
        Assert.Equal(RunStatus.Done, state.Status);
        var finding = _store.ReadJournal(state.Id).Single(entry => entry is { Kind: JournalKind.Finding, Ref: "R1-1" });
        Assert.EndsWith($"Breaks the rule: {rule}", finding.Text);
        Assert.Contains($"  Breaks the rule: {rule}", agent.Calls.First(c => c.Name == "fix").Prompt);
        Assert.Contains($"Breaks the rule: {rule}", agent.Calls.Where(c => c.Name == "review").Last().Prompt);
        Assert.Contains($"Breaks the rule: {rule}", agent.Calls.Single(c => c.Name == "report").Prompt);
        Assert.Contains("- *finding R1-1:* ", File.ReadAllText(_store.FilePath(state.Id, "pr.md")));
        Assert.Equal(rule, JsonSerializer.Deserialize<ReviewResult>(File.ReadAllText(_store.FilePath(state.Id, "review-1.json")), Json.Indented)!.Findings[0].Rule);

        // A finding that names no rule says nothing of one.
        Assert.DoesNotContain("Breaks the rule", _store.ReadJournal(state.Id).Single(entry => entry is { Kind: JournalKind.Finding, Ref: "R2-1" }).Text);
    }
}
