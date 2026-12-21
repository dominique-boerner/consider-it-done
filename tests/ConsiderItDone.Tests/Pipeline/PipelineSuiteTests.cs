using System.Text.RegularExpressions;
using ConsiderItDone.Core;

namespace ConsiderItDone.Tests;

/// <summary>The whole test suite, run once by the pipeline itself where the repository names its command.</summary>
public sealed class PipelineSuiteTests : PipelineTestBase
{
    private const string Command = "run-all-tests";

    /// <summary>A shell whose suite ends as the codes say, one after the other, and passes from then on.</summary>
    private static ShellRunner Suite(List<string> ran, params int[] codes) => (line, _, _) =>
    {
        ran.Add(line);
        var code = ran.Count <= codes.Length ? codes[ran.Count - 1] : 0;
        return Task.FromResult(new ProcResult(code, code == 0 ? "Passed! 415 tests" : "Failed Greeting_is_trimmed\nFailed! 1 of 415 tests", ""));
    };

    private async Task<(RunState State, FakeAgent Agent, List<string> Ran)> RunAsync(CidConfig config, params int[] codes)
    {
        var agent = new FakeAgent();
        var ran = new List<string>();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        await new Pipeline(_store, config, agent, new ScriptedUser(), state, Suite(ran, codes)).RunAsync(_ct);
        Assert.Equal(RunStatus.Done, state.Status);
        return (state, agent, ran);
    }

    [Fact]
    public async Task With_a_test_command_a_fix_round_runs_no_whole_suite_and_the_pipeline_runs_it_once_before_the_report()
    {
        var (state, agent, ran) = await RunAsync(new CidConfig { TestCommand = Command });

        Assert.Equal([Command], ran);
        foreach (var fix in agent.Calls.Where(call => call.Name == "fix"))
        {
            var prompt = Regex.Replace(fix.Prompt, @"\s+", " ");
            Assert.Contains("Do not run the whole test suite: build, and run only the tests near your fixes.", prompt);
            Assert.DoesNotContain("run the whole test suite once", prompt);
            Assert.DoesNotContain("build and run the whole test suite", prompt);
            Assert.DoesNotContain("{{", prompt);
        }

        var journal = _store.ReadJournal(state.Id).Select(entry => entry.Text).ToList();
        Assert.Contains(journal, text => Regex.IsMatch(text, $@"^Verification by cid after the last review: the whole test suite passed \(`{Command}`, \d+ s\)\. Its output ends: Passed! 415 tests$"));
        Assert.Matches(@"\(exit code 0, \d+ s\)", File.ReadAllText(_store.FilePath(state.Id, "suite.log")));
        Assert.Contains("Passed! 415 tests", File.ReadAllText(_store.FilePath(state.Id, "suite.log")));
        Assert.Contains("the whole test suite passed", agent.Calls.Single(call => call.Name == "report").Prompt);
    }

    [Fact]
    public async Task A_suite_that_fails_goes_to_the_implementer_as_a_round_of_its_own_and_is_run_again_after_the_fix()
    {
        var (state, agent, ran) = await RunAsync(new CidConfig { TestCommand = Command }, 1, 1);

        // Twice for the failure, and once more after the fix.
        Assert.Equal([Command, Command, Command], ran);
        var names = agent.Calls.Names();
        Assert.Equal(["fix", "review", "report"], names.TakeLast(3));
        var fix = agent.Calls.Last(call => call.Name == "fix").Prompt;
        Assert.Contains("[blocking]", fix);
        Assert.Contains("The whole test suite fails", fix);
        Assert.Contains("Failed Greeting_is_trimmed", fix);
        Assert.Contains(FakeAgent.ReviewOfTheFixes, agent.Calls.Last(call => call.Name == "review").Prompt);
        Assert.Contains(_store.ReadJournal(state.Id), entry => entry.Kind == JournalKind.Finding && entry.Text.Contains("The whole test suite fails"));
        Assert.Contains(_store.ReadJournal(state.Id), entry => entry.Text.StartsWith("Verification by cid after the last review: the whole test suite passed (", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_suite_that_fails_once_and_passes_the_second_time_is_said_to_be_flaky_and_stops_nothing()
    {
        var plain = await RunAsync(new CidConfig { TestCommand = Command });
        var (state, agent, ran) = await RunAsync(new CidConfig { TestCommand = Command }, 1);

        Assert.Equal([Command, Command], ran);
        Assert.Equal(plain.Agent.Calls.Names(), agent.Calls.Names());
        Assert.Contains(_store.ReadJournal(state.Id), entry => entry.Kind == JournalKind.Open
            && entry.Text.StartsWith("The whole test suite failed once and passed when run again without a change, so a test in it is flaky.", StringComparison.Ordinal));
    }

    /// <summary>As this repository sets it: the tests xUnit marks as failed, run again by a filter of dotnet test.</summary>
    private static CidConfig OnlyWhatFailed() => new()
    {
        TestCommand = Command,
        TestFailed = @"\]\s+([\w.+]+)(?:\(.*\))? \[FAIL\]",
        TestAgain = "run-tests --filter \"Name~{tests}\"",
        TestAgainJoin = "|Name~",
    };

    /// <summary>A shell whose whole suite fails with what xUnit writes, and whose other commands end as the code says.</summary>
    private static ShellRunner Failing(List<string> ran, string failed, int again) => (line, _, _) =>
    {
        ran.Add(line);
        if (line == Command && ran.Count(one => one == Command) == 1) return Task.FromResult(new ProcResult(1, failed + "\r\nFailed! 2 of 415 tests", ""));
        return Task.FromResult(line == Command || again == 0 ? new ProcResult(0, "Passed! 415 tests", "") : new ProcResult(again, "Failed Shop.GreetingTests.Is_trimmed\nFailed! 1 of 2 tests", ""));
    };

    private const string TwoFailed = "[xUnit.net 00:00:24.49]     Shop.GreetingTests.Is_trimmed [FAIL]\r\n[xUnit.net 00:00:25.10]     Shop.GreetingTests.Greets(name: \"Kim\") [FAIL]\r\n[xUnit.net 00:00:25.20]     Shop.GreetingTests.Is_trimmed [FAIL]";

    [Fact]
    public async Task Only_what_failed_is_run_again_where_the_repository_says_how_and_what_passes_then_is_named_as_flaky()
    {
        var agent = new FakeAgent();
        var ran = new List<string>();
        var config = OnlyWhatFailed();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        await new Pipeline(_store, config, agent, new ScriptedUser(), state, Failing(ran, TwoFailed, 0)).RunAsync(_ct);

        // The whole suite once; then the two tests that failed, each once, a row of a theory by the name of its test.
        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal([Command, "run-tests --filter \"Name~Shop.GreetingTests.Is_trimmed|Name~Shop.GreetingTests.Greets\""], ran);
        Assert.DoesNotContain(agent.Calls, call => call.Prompt.Contains("The whole test suite fails"));
        var journal = _store.ReadJournal(state.Id);
        Assert.Contains(journal, entry => entry.Kind == JournalKind.Open && entry.Text.StartsWith(
            "The whole test suite failed once, and what failed passed when run again on its own without a change, so it is flaky: Shop.GreetingTests.Is_trimmed, Shop.GreetingTests.Greets. The run that failed ended:", StringComparison.Ordinal));
        Assert.Contains(journal, entry => Regex.IsMatch(entry.Text, @"^Verification by cid after the last review: the whole test suite failed \(`run-all-tests`, \d+ s\), and what failed in it passed when run again on its own \(`run-tests --filter .*`, \d+ s\)\."));
        Assert.Contains("(once more)", File.ReadAllText(_store.FilePath(state.Id, "suite.log")));
    }

    [Fact]
    public async Task What_fails_again_on_its_own_goes_to_the_implementer_with_its_names_and_the_whole_suite_runs_after_the_fix()
    {
        var agent = new FakeAgent();
        var ran = new List<string>();
        var config = OnlyWhatFailed();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        await new Pipeline(_store, config, agent, new ScriptedUser(), state, Failing(ran, TwoFailed, 1)).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal(3, ran.Count);
        Assert.Equal((Command, Command), (ran[0], ran[2]));
        Assert.StartsWith("run-tests --filter ", ran[1]);
        var fix = agent.Calls.Last(call => call.Name == "fix").Prompt;
        Assert.Contains("The whole test suite fails", fix);
        Assert.Contains("what failed in it failed again when run on its own", fix);
        Assert.Contains("Shop.GreetingTests.Is_trimmed, Shop.GreetingTests.Greets", fix);
    }

    [Theory]
    [InlineData("[xUnit.net 00:00:01.00]     Shop.Tests.A&calc [FAIL]")]
    [InlineData("error CS1002: ; expected")]
    public async Task A_name_that_is_none_of_a_test_or_no_name_at_all_runs_the_whole_suite_again_and_puts_nothing_into_the_command(string failed)
    {
        var ran = new List<string>();
        var config = OnlyWhatFailed();
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        await new Pipeline(_store, config, new FakeAgent(), new ScriptedUser(), state, Failing(ran, failed, 0)).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal([Command, Command], ran);
    }

    [Theory]
    [InlineData("(", "run-tests {tests}")]
    [InlineData(@"(\S+) \[FAIL\]", "run-tests")]
    [InlineData(@"(\S+) \[FAIL\]", "run-tests {tests}")]
    public async Task A_pattern_that_is_none_or_a_command_without_a_place_for_the_names_runs_the_whole_suite_again(string pattern, string again)
    {
        var ran = new List<string>();
        var config = new CidConfig { TestCommand = Command, TestFailed = pattern, TestAgain = again };
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        await new Pipeline(_store, config, new FakeAgent(), new ScriptedUser(), state, Failing(ran, TwoFailed, 0)).RunAsync(_ct);

        Assert.Equal([Command, Command], ran);
    }

    [Fact]
    public async Task Without_a_test_command_nothing_is_run_and_a_fix_round_is_asked_for_the_whole_suite_as_before()
    {
        var (state, agent, ran) = await RunAsync(new CidConfig());

        Assert.Empty(ran);
        Assert.False(File.Exists(_store.FilePath(state.Id, "suite.log")));
        var fix = Regex.Replace(agent.Calls.First(call => call.Name == "fix").Prompt, @"\s+", " ");
        Assert.Contains("run the whole test suite once, as the last thing before you answer", fix);
        Assert.DoesNotContain("Do not run the whole test suite", fix);
    }

    [Fact]
    public async Task What_came_in_without_a_conflict_is_tested_by_the_pipeline_itself_and_the_implementer_is_not_asked()
    {
        var git = await WithRemoteAsync();
        var config = new CidConfig { TestCommand = Command };
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        var tip = await PushToMainAsync(git, "other.txt", "other\n", "Add another file");
        var agent = new FakeAgent();
        var ran = new List<string>();

        await new Pipeline(_store, config, agent, new ScriptedUser(), state, Suite(ran)).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        Assert.DoesNotContain(agent.Calls, call => call.Prompt.Contains("## What came in on"));
        Assert.Equal(tip, state.BaseCommit);
        Assert.Equal(0, (await git.TryRunAsync(_ct, "merge-base", "--is-ancestor", tip, state.Branch)).Code);
        Assert.Contains(_store.ReadJournal(state.Id), entry => entry.Text
            == $"Brought the branch up to date: 1 commit came in on origin/main, and the branch was rebased onto it without a conflict. The whole test suite passed on what came of it (`{Command}`), run by cid.");

        // Once for what came in, and once after the review, whose fixes changed the code since.
        Assert.Equal([Command, Command], ran);
    }

    [Fact]
    public async Task What_came_in_without_a_conflict_and_fails_with_the_change_goes_to_the_implementer_as_before()
    {
        var git = await WithRemoteAsync();
        var config = new CidConfig { TestCommand = Command };
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        await PushToMainAsync(git, "other.txt", "other\n", "Add another file");
        var agent = new FakeAgent();
        var ran = new List<string>();

        await new Pipeline(_store, config, agent, new ScriptedUser(), state, Suite(ran, 1)).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Single(agent.Calls, call => call.Prompt.Contains("## What came in on"));
    }
}
