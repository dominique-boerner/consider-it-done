using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ConsiderItDone.Core;

namespace ConsiderItDone.Tests;

/// <summary>How a run starts and what every agent is given: the checkout, models, language, sessions and commands of the configuration.</summary>
public sealed class PipelineSetupTests : PipelineTestBase
{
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

    // The whole suite takes minutes, and an implementer that runs it after every edit spends a run waiting.
    [Theory]
    [InlineData("implementation")]
    [InlineData("fix")]
    [InlineData("requests")]
    public void Every_agent_that_changes_code_runs_the_tests_near_it_while_it_works_and_the_whole_suite_once_at_the_end(string name)
    {
        var prompt = Regex.Replace(Prompts.BuiltIn(name), @"\s+", " ");

        Assert.Contains("build and run only the tests near", prompt);
        Assert.Contains("run the whole test suite once, as the last thing before you answer", prompt);
        Assert.Contains("which tests ran when", prompt);
    }
}
