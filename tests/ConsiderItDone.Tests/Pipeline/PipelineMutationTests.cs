using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ConsiderItDone.Core;
using CsCheck;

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

    [Fact]
    public async Task A_fault_in_a_file_outside_the_repository_or_in_the_folder_of_git_is_never_put_in_place()
    {
        // Each of these files holds the code the faults quote, as one an agent was steered to name would.
        const string Code = "a + b;\n";
        var directory = Path.Combine(_root, "plain");
        Directory.CreateDirectory(Path.Combine(directory, ".git"));
        File.WriteAllText(Path.Combine(directory, "Calc.cs"), Code);
        File.WriteAllText(Path.Combine(directory, "CalcTests.cs"), "");
        string[] elsewhere = [Path.Combine(_root, "outside.cs"), Path.Combine(directory, ".git", "config")];
        foreach (var file in elsewhere) File.WriteAllText(file, Code);

        Mutant Fault(string id, string file) => new()
        {
            Id = id, File = file, Line = 1, Original = "a + b", Replacement = "a - b",
            Tests = [new MutantTest { File = "CalcTests.cs", Selector = "CalcTests" }],
        };
        List<Mutant> mutants =
        [
            Fault("M1", "../outside.cs"),
            Fault("M2", elsewhere[0]),
            Fault("M3", ".git/config"),
            Fault("M4", "./sub/../../plain/.git/config"),
            Fault("M5", "sub/../../plain/Calc.cs"),
        ];
        var seen = new List<string>();

        Task<ProcResult> Shell(string line, string where, CancellationToken ct)
        {
            seen.AddRange(elsewhere.Select(File.ReadAllText));
            return Task.FromResult(new ProcResult(File.ReadAllText(Path.Combine(directory, "Calc.cs")).Contains("a - b") ? 1 : 0, "", ""));
        }

        await new MutationRunner(directory, new CidConfig { MutationTest = "test {test}" }, Shell, _ => { }, (_, _) => { }).RunAsync(mutants, _ct);

        // Only the fault in the repository was put in place: the tests ran with it and noticed it.
        Assert.Equal(
            [("M1", "invalid"), ("M2", "invalid"), ("M3", "invalid"), ("M4", "invalid"), ("M5", "killed")],
            mutants.Select(mutant => (mutant.Id, mutant.Outcome)));
        Assert.All(mutants.Take(4), mutant => Assert.Equal("The file it changes lies outside the repository.", mutant.OutcomeNote));
        Assert.NotEmpty(seen);
        Assert.All(seen, text => Assert.Equal(Code, text));
        Assert.All(elsewhere, file => Assert.Equal(Code, File.ReadAllText(file)));
    }

    private static readonly string[] Segments = ["a", "b", "plain", "..", ".", ".git", ".Git", "git", ".gitignore"];

    [Fact]
    public void Whatever_path_an_agent_names_a_fault_goes_only_into_a_file_below_the_worktree_and_outside_the_folder_of_git()
    {
        var root = Path.Combine(_root, "plain");
        var top = Path.GetFullPath(root).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        var step = Gen.OneOf(Segments.Select(name => Gen.Const(name)).ToArray());
        Gen.Select(step.Array[1, 6], Gen.OneOf(Gen.Const('/'), Gen.Const(Path.DirectorySeparatorChar))).Sample(made =>
        {
            var (segments, separator) = made;
            var file = string.Join(separator, segments);

            // Where the path leads, by walking its segments from the root one by one.
            var at = top.ToList();
            foreach (var segment in segments)
            {
                // Above the root of the drive, or of the file system, there is nothing to go to.
                if (segment == "..") { if (at.Count > (OperatingSystem.IsWindows() ? 1 : 0)) at.RemoveAt(at.Count - 1); }
                else if (segment != ".") at.Add(segment);
            }

            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var below = at.Count > top.Length && at.Take(top.Length).SequenceEqual(top, comparer);
            var expected = below && !at.Skip(top.Length).Contains(".git", comparer);
            Assert.True(expected == MutationRunner.Inside(root, file), $"{file}: expected {expected}");
        });
    }
}
