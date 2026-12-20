using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ConsiderItDone.Core;

namespace ConsiderItDone.Tests;

/// <summary>The implementer's answer to a fault the tests missed, tried again.</summary>
public sealed class PipelineFaultAnswerTests : PipelineTestBase
{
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

        // Its code was where it was: the mutation tester was asked once, for the first faults, and not to place it anew.
        Assert.Single(agent.Calls, call => call.Name == "mutation");
        Assert.False(File.Exists(_store.FilePath(state.Id, "mutation-anew.diff")));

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
        var fix = Assert.Single(agent.Calls, call => call.Name == "fix").Prompt;
        Assert.Contains("A last reviewer checks only what you change for these findings", fix);
        Assert.Contains("the whole test suite, not only the tests near your change", fix);

        // What the implementer changed for the minor finding and the fault is reviewed once more, after the fault was tried again.
        var reviews = agent.Calls.Where(call => call.Name == "review").ToList();
        Assert.Equal(2, reviews.Count);
        Assert.Contains(FakeAgent.ReviewOfTheFixes, reviews[1].Prompt);
        Assert.Contains("- M2 [minor]", reviews[1].Prompt);
        Assert.Contains("- R1-1 [minor]", reviews[1].Prompt);
        Assert.Contains(_store.ReadJournal(state.Id), e => e is { Kind: JournalKind.Note }
            && e.Text.StartsWith("The minor findings and the faults the tests did not notice went to the implementer after the review had passed. What it changed for them is reviewed once more"));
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

    // ---- A fault whose code the fix moved -----------------------------------------------------

    /// <summary>greeting.cs after a fix that moved the trimming into a method of its own, with a constant: `Trim()` is not there any more.</summary>
    private const string Moved = "return \"helo\";\nreturn Clean(word);\nconst char Blank = ' ';\nstatic string Clean(string word) => word.Trim(Blank);\n";

    private static void MoveTheTrimming(string worktree) => File.WriteAllText(Path.Combine(worktree, "greeting.cs"), Moved);

    /// <summary>The same fault as M2, in the place the mutation tester gives it anew.</summary>
    private static MutantPlacement PlacedAt(string file = "greeting.cs", string original = "Trim(Blank)", int line = 4) => new()
    {
        File = file, Line = line, Original = original, Replacement = original.Replace("Trim(", "TrimEnd(", StringComparison.Ordinal),
        Reason = "The fix moved the trimming into Clean, with a constant for the blank.",
    };

    private static readonly MutantTest SpaceTests = new() { File = "tests/SpaceTests.cs", Selector = "SpaceTests" };

    private static bool PlacingAnew(AgentRequest call) => call.Name == "mutation" && call.Prompt.Contains(FakeAgent.PlacingAnew);

    private List<Mutant> Retried(RunState state) =>
        JsonSerializer.Deserialize<List<Mutant>>(File.ReadAllText(_store.FilePath(state.Id, "mutation-retry.json")), Json.Indented)!;

    // SpaceTests notices a space left in front, wherever the trimming is; GreetingTests does not look at it.
    [Theory]
    [InlineData("SpaceTests", true)]
    [InlineData("GreetingTests", false)]
    public async Task A_fault_whose_code_the_fix_moved_is_placed_anew_and_tried_again_under_its_id(string named, bool noticed)
    {
        var agent = new FakeAgent
        {
            WritesCode = true,
            Mutants = TwoMutants(),
            MutantTests = [new MutantTest { File = $"tests/{named}.cs", Selector = named }],
            FixMoves = MoveTheTrimming,
            Placement = PlacedAt(),
        };
        var config = Measuring();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        var commands = new List<string>();

        await new Pipeline(_store, config, agent, new ScriptedUser(), state, TestRuns(commands)).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal($"1 of 2 not noticed; tried again: {(noticed ? 1 : 0)} of 1 noticed now", state.Stage(StageId.Mutation).Detail);

        // Asked once, in a session of its own: what the fault breaks, where it was, the file as it is now and what changed since.
        var placing = Assert.Single(agent.Calls, PlacingAnew);
        Assert.Contains("A space in front stays.", placing.Prompt);
        Assert.Contains("Trim()", placing.Prompt);
        Assert.Contains("TrimEnd()", placing.Prompt);
        Assert.Contains($"The file as it is now: `{Path.Combine(state.WorktreePath, "greeting.cs")}`", placing.Prompt);
        Assert.Contains(_store.FilePath(state.Id, "mutation-anew.diff"), placing.Prompt);
        Assert.DoesNotContain("{{", placing.Prompt);
        Assert.Equal(MutationSchema.Placement, placing.JsonSchema);
        Assert.NotEqual(agent.Calls.First(call => call.Name == "mutation").SessionId, placing.SessionId);
        Assert.False(placing.Resume);
        Assert.Contains(_store.RunDir(state.Id), placing.ExtraDirectories);

        // The diff is that of the fix: from the commit the faults were first tried on.
        var diff = File.ReadAllText(_store.FilePath(state.Id, "mutation-anew.diff"));
        Assert.Contains("+static string Clean(string word) => word.Trim(Blank);", diff);
        Assert.DoesNotContain("Tests.csproj", diff);

        // It was tried where the fix moved the code, under its id, as the tests decided, and taken out again.
        var retried = Assert.Single(Retried(state));
        Assert.Equal(
            ("M2", "greeting.cs", 4, "Trim(Blank)", "TrimEnd(Blank)", noticed ? "killed" : "survived"),
            (retried.Id, retried.File, retried.Line, retried.Original, retried.Replacement, retried.Outcome));
        string[] runs = noticed
            ? ["build tests", GreetingRun, "build tests", SpaceRun, "build tests", GreetingRun, "build tests", SpaceRun]
            : ["build tests", GreetingRun, "build tests", GreetingRun];
        Assert.Equal(runs, commands.Skip(6));

        var said = Assert.Single(SaidAfterTheAnswer(state, "M2"));
        Assert.Equal(noticed ? JournalKind.Note : JournalKind.Open, said.Kind);
        Assert.StartsWith(
            noticed
                ? "Tried again after the implementer's fix: the tests notice it now. SpaceTests failed."
                : "Tried again after the implementer's fix: the tests still do not notice it. greeting.cs:2, `Trim()` changed to `TrimEnd()`. Passed with it in place: GreetingTests.",
            said.Text);
        Assert.EndsWith(" Placed anew where the fix moved its code: greeting.cs:4, `Trim(Blank)` changed to `TrimEnd(Blank)`.", said.Text);
        var pr = File.ReadAllText(_store.FilePath(state.Id, "pr.md"));
        Assert.Contains($"- *{(noticed ? "note" : "open")} M2:* Tried again after the implementer's fix", pr);
        Assert.Contains("Placed anew where the fix moved its code: greeting.cs:4", pr);

        // The call is counted in the cost of the run, as every call is.
        Assert.Equal(0.01 * agent.Calls.Count, state.CostUsd, 6);

        await AssertNoFaultStayedAsync(state, Moved);
    }

    [Fact]
    public async Task A_fault_placed_anew_where_its_code_is_not_found_either_is_not_tried_and_says_what_was_attempted()
    {
        var agent = new FakeAgent
        {
            WritesCode = true,
            Mutants = TwoMutants(),
            MutantTests = [SpaceTests],
            FixMoves = MoveTheTrimming,
            Placement = PlacedAt(original: "Trim(Space)"),
        };
        var config = Measuring();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        var commands = new List<string>();

        await new Pipeline(_store, config, agent, new ScriptedUser(), state, TestRuns(commands)).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal("1 of 2 not noticed; tried again: 0 of 1 noticed now", state.Stage(StageId.Mutation).Detail);

        // One attempt, and no test ran after the first measurement: there was no fault to run them with.
        Assert.Single(agent.Calls, PlacingAnew);
        Assert.Equal(6, commands.Count);

        var said = Assert.Single(SaidAfterTheAnswer(state, "M2"));
        Assert.Equal(JournalKind.Open, said.Kind);
        Assert.Equal(
            "Could not be tried again after the implementer's fix: Its code was not where it was, and where the mutation tester placed it anew it was not found either. "
            + "greeting.cs:2, `Trim()` changed to `TrimEnd()`. Placed anew: greeting.cs:4, `Trim(Space)` changed to `TrimEnd(Space)`.",
            said.Text);
        Assert.Contains("- *open M2:* Could not be tried again after the implementer's fix: Its code was not where it was", File.ReadAllText(_store.FilePath(state.Id, "pr.md")));
        Assert.Contains("Mutation / Open (M2): Could not be tried again", agent.Calls.Single(call => call.Name == "report").Prompt);
        Assert.Equal(("M2", "Trim(Space)", "invalid"), Retried(state).Select(mutant => (mutant.Id, mutant.Original, mutant.Outcome)).Single());

        await AssertNoFaultStayedAsync(state, Moved);
    }

    [Fact]
    public async Task A_fault_whose_code_is_gone_is_not_tried_and_the_pull_request_says_why()
    {
        var agent = new FakeAgent
        {
            WritesCode = true,
            Mutants = TwoMutants(),
            MutantTests = [SpaceTests],
            FixMoves = MoveTheTrimming,
            Placement = new MutantPlacement { Gone = true, Reason = "the fix moved the greeting into a resource file." },
        };
        var config = Measuring();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        var commands = new List<string>();

        await new Pipeline(_store, config, agent, new ScriptedUser(), state, TestRuns(commands)).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal("1 of 2 not noticed; tried again: 0 of 1 noticed now", state.Stage(StageId.Mutation).Detail);
        Assert.Single(agent.Calls, PlacingAnew);
        Assert.Equal(6, commands.Count);

        var said = Assert.Single(SaidAfterTheAnswer(state, "M2"));
        Assert.Equal((JournalKind.Open, "The code is gone, the fix moved the greeting into a resource file."), (said.Kind, said.Text));
        Assert.DoesNotContain(_store.ReadJournal(state.Id), e => e.Ref == "M2" && e.Text.Contains("Could not be tried again"));
        Assert.Contains("- *open M2:* The code is gone, the fix moved the greeting into a resource file.", File.ReadAllText(_store.FilePath(state.Id, "pr.md")));

        // The reporter lists it under Known issues as gone, with its id and the reason.
        var report = agent.Calls.Single(call => call.Name == "report").Prompt;
        Assert.Contains("Mutation / Open (M2): The code is gone, the fix moved the greeting into a resource file.", report);
        Assert.Contains("\"M9: the code is gone, <reason>\"", report);
        Assert.Equal(("M2", "invalid", "The code is gone, the fix moved the greeting into a resource file."), Retried(state).Select(mutant => (mutant.Id, mutant.Outcome, mutant.OutcomeNote)).Single());

        await AssertNoFaultStayedAsync(state, Moved);
    }

    [Fact]
    public async Task Where_asking_to_place_a_fault_anew_fails_the_run_goes_on_and_says_why_it_was_not_tried()
    {
        var agent = new FakeAgent { WritesCode = true, Mutants = TwoMutants(), MutantTests = [SpaceTests], FixMoves = MoveTheTrimming, PlacingFails = true };
        var config = Measuring();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        var commands = new List<string>();

        await new Pipeline(_store, config, agent, new ScriptedUser(), state, TestRuns(commands)).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Single(agent.Calls, PlacingAnew);
        Assert.Equal(6, commands.Count);
        var said = Assert.Single(SaidAfterTheAnswer(state, "M2"));
        Assert.Equal(JournalKind.Open, said.Kind);
        Assert.Equal(
            "Could not be tried again after the implementer's fix: Its code was not where it was, and asking the mutation tester to place it anew failed: "
            + "The mutation agent failed: it ran out of time. greeting.cs:2, `Trim()` changed to `TrimEnd()`.",
            said.Text);

        // What the failed call cost is counted all the same.
        Assert.Equal(0.01 * agent.Calls.Count, state.CostUsd, 6);
    }

    // An agent that reads a task written by others can be steered to name a file that is not the repository's.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_fault_placed_anew_in_a_file_outside_the_repository_is_never_written_there(bool absolute)
    {
        var config = Measuring();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        var outside = Path.GetFullPath(Path.Combine(state.WorktreePath, "..", "outside.cs"));
        const string Outside = "static string Clean(string word) => word.Trim(Blank);\n";
        var agent = new FakeAgent
        {
            WritesCode = true,
            Mutants = TwoMutants(),
            MutantTests = [SpaceTests],
            FixMoves = worktree =>
            {
                MoveTheTrimming(worktree);
                File.WriteAllText(outside, Outside);
            },
            Placement = PlacedAt(absolute ? outside : "../outside.cs", line: 1),
        };
        var commands = new List<string>();
        var runs = TestRuns(commands);
        var seen = new List<string>();

        // Each command that runs notes what the file outside holds then.
        await new Pipeline(_store, config, agent, new ScriptedUser(), state, async (line, directory, ct) =>
        {
            if (File.Exists(outside)) seen.Add(File.ReadAllText(outside));
            return await runs(line, directory, ct);
        }).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal(Outside, File.ReadAllText(outside));
        Assert.All(seen, text => Assert.Equal(Outside, text));
        Assert.Equal(6, commands.Count);

        var said = Assert.Single(SaidAfterTheAnswer(state, "M2"));
        Assert.Equal(JournalKind.Open, said.Kind);
        Assert.StartsWith(
            "Could not be tried again after the implementer's fix: Its code was not where it was, and the mutation tester placed it anew in a file outside the repository, which cid does not write.",
            said.Text);
        Assert.EndsWith($"Placed anew: {(absolute ? outside : "../outside.cs")}:1, `Trim(Blank)` changed to `TrimEnd(Blank)`.", said.Text);
        await AssertNoFaultStayedAsync(state, Moved);
    }
}
