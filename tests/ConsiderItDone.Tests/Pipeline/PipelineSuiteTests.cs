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
        Assert.Contains($"Verification by cid after the last review: the whole test suite passed (`{Command}`). Its output ends: Passed! 415 tests", journal);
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
