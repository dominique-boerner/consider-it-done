using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ConsiderItDone.Core;

namespace ConsiderItDone.Tests;

/// <summary>Mutation testing: estimated and measured, and when there is none.</summary>
public sealed class PipelineMutationTests : PipelineTestBase
{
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
}
