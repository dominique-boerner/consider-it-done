using System.Text.Json;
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

        // What does not block goes to the implementer once the review has passed, and is not
        // reviewed again: the implementer is told so, and the journal says it for the report.
        var afterwards = agent.Calls.Last(c => c.Name == "fix");
        Assert.Contains("R2-1", afterwards.Prompt);
        Assert.Contains("Nobody reviews your change again", afterwards.Prompt);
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
        Assert.Contains(journal, e => e.Kind == JournalKind.Note && e.Text.Contains("was not reviewed again"));
        var report = agent.Calls.Single(c => c.Name == "report");
        Assert.Contains("Implementation / Fixed (R1-1)", report.Prompt);

        // It writes from that and from what the implementer said it did, not from reading the change.
        Assert.Contains(FakeAgent.Reasoning, report.Prompt);

        // The steps for a retest come from the one who built it. The report itself stays short:
        // the pipeline folds the journal in below it, word for word.
        Assert.Contains("1. Open greeting.txt: it says hello.", report.Prompt);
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

        // What is on disk is what another surface would read.
        var saved = _store.Load(state.Id)!;
        Assert.Equal(RunStatus.Done, saved.Status);
        Assert.Equal(2, saved.Stage(StageId.Review).Round);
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

        Assert.Equal(RunStatus.Failed, state.Status);
        Assert.Contains("The code this builds on is not here.", state.Error);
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

        // Every agent has someone to ask. Nothing is allowed ahead and no mode is set: that is for
        // the settings of Claude Code. What publishing needs stays refused.
        Assert.All(agent.Calls, call =>
        {
            Assert.NotNull(call.Permission);
            Assert.Null(call.PermissionMode);
            Assert.Empty(call.AllowedTools);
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

        // The stage went on after the answer and is none that still waits.
        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal(StageStatus.Done, state.Stage(StageId.Implementation).Status);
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
            Assert.Equal(call.DeniedTools.Length > 0 ? ["Bash(dotnet *)"] : [], call.AllowedTools));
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
        Assert.Single(agent.Calls, call => call.Name == "review");
        Assert.Contains("Nobody reviews your change again", Assert.Single(agent.Calls, call => call.Name == "fix").Prompt);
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

    private sealed class ScriptedUser : IRunInteraction
    {
        public List<string> Asked { get; } = [];
        public PlanDecision Plan { get; init; } = new(PlanChoice.Approve);
        public EscalationChoice Escalation { get; init; } = EscalationChoice.Abort;
        public int Escalations { get; private set; }

        public Task<IReadOnlyList<string>> AnswerQuestionsAsync(IReadOnlyList<AnalysisQuestion> questions, CancellationToken ct)
        {
            Asked.AddRange(questions.Select(q => q.Question));
            return Task.FromResult<IReadOnlyList<string>>(questions.Select(_ => "hello").ToList());
        }

        public Task<PlanDecision> ReviewPlanAsync(AnalysisResult analysis, CancellationToken ct) => Task.FromResult(Plan);

        public Task<EscalationChoice> ResolveEscalationAsync(IReadOnlyList<Finding> open, int rounds, CancellationToken ct)
        {
            Escalations++;
            return Task.FromResult(Escalation);
        }

        public Task<PublishChoice> ConfirmPublishAsync(PrDraft draft, CancellationToken ct) =>
            Task.FromResult(PublishChoice.KeepLocal);

        public List<PermissionQuestion> Permissions { get; } = [];
        public Func<PermissionQuestion, PermissionAnswer> Permit { get; init; } = _ => new PermissionAnswer(true);

        public Task<PermissionAnswer> AllowAsync(PermissionQuestion question, CancellationToken ct)
        {
            Permissions.Add(question);
            return Task.FromResult(Permit(question));
        }
    }

    /// <summary>Plays all four agents: asks one question, writes a typo, finds it, fixes it.</summary>
    private sealed class FakeAgent : IAgentRunner
    {
        public const string Reasoning = "I-thought-helo-was-fine";
        private int _reviews;

        public List<AgentRequest> Calls { get; } = [];
        public List<PermissionAnswer> Answers { get; } = [];
        public bool AlwaysBlocking { get; init; }
        public string? FailOn { get; init; }
        public bool ImplementsNothing { get; init; }

        /// <summary>The implementer returns its result inside the object it was asked for, as a real one does.</summary>
        public bool Wraps { get; init; }

        /// <summary>Whether the implementer meets something the settings of Claude Code leave to the user.</summary>
        public bool Asks { get; init; }

        /// <summary>The implementer also writes a file of code, with a test project beside it.</summary>
        public bool WritesCode { get; init; }

        /// <summary>What the mutation tester proposes.</summary>
        public List<Mutant> Mutants { get; init; } = [];

        /// <summary>What the implementer answers to a fault the tests did not notice: "fixed" or "rejected".</summary>
        public string MutantAction { get; init; } = "fixed";

        private bool Fixes => !MutantAction.Trim().Equals("rejected", StringComparison.OrdinalIgnoreCase);

        /// <summary>The first review finds nothing that blocks, so what there is goes to the implementer after it.</summary>
        public bool PassesAtOnce { get; init; }

        /// <summary>The tests the implementer names in that answer. It writes the file of each, as one that added a test does.</summary>
        public List<MutantTest> MutantTests { get; init; } = [];

        public Task<AgentResult> RunAsync(AgentRequest request, Action<string> onActivity, CancellationToken ct)
        {
            Calls.Add(request);
            onActivity($"working on {request.Name}");

            // Where it has someone to ask, the implementer asks before it runs the tests.
            if (Asks && request is { Name: "implementation", Permission: { } ask })
                Answers.Add(ask(new ToolCall("Bash", "Run the tests", "dotnet test"), ct).GetAwaiter().GetResult());
            if (request.Name == FailOn) return Task.FromResult(new AgentResult(false, null, "", 0, "boom"));

            var greeting = Path.Combine(request.WorkingDirectory, "greeting.txt");
            object result;
            switch (request.Name)
            {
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
                    };
                    break;
                case "implementation" when ImplementsNothing:
                    result = new ImplementationResult { Summary = "Nothing done.", OpenIssues = ["The code this builds on is not here."] };
                    break;
                case "mutation":
                    result = new MutationProposal { Mutants = Mutants };
                    break;
                case "implementation":
                    File.WriteAllText(greeting, "helo\n");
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
                        HowToTest = ["Open greeting.txt: it says hello."],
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
                    result = new PrDraft { Title = " Add greeting ", Body = "## Summary\n\nAdds a greeting." };
                    break;
                default:
                    throw new InvalidOperationException(request.Name);
            }

            var json = JsonSerializer.SerializeToElement(result, result.GetType(), Json.Indented);
            if (Wraps && request.ResultProperty is { } property)
                json = JsonSerializer.SerializeToElement(new Dictionary<string, JsonElement> { [property] = json });
            return Task.FromResult(new AgentResult(true, json, "", 0.01, null));
        }
    }
}
