using ConsiderItDone.Core;

namespace ConsiderItDone.Tests;

/// <summary>Mutation testing at work beside the first round of the review.</summary>
public sealed class PipelineBesideTests : PipelineTestBase
{
    /// <summary>Holds mutation testing back until the reviewer has begun: one after the other, it would never end.</summary>
    private sealed class Waiting(FakeAgent played) : IAgentRunner
    {
        private readonly TaskCompletionSource _review = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Held { get; private set; }

        public async Task<AgentResult> RunAsync(AgentRequest request, Action<string> onActivity, CancellationToken ct)
        {
            if (request.Name == "review") _review.TrySetResult();
            if (request.Name == "mutation")
            {
                Held++;
                await _review.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
            }

            return await played.RunAsync(request, onActivity, ct);
        }
    }

    [Fact]
    public async Task Mutation_testing_and_the_first_review_are_at_work_together_and_one_fix_round_gets_what_both_found()
    {
        var played = new FakeAgent { WritesCode = true, Mutants = TwoMutants() };
        var agent = new Waiting(played);
        var config = new CidConfig { Mutation = "estimated" };
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);

        await new Pipeline(_store, config, agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Null(state.Error);
        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal(1, agent.Held);
        Assert.Equal(StageStatus.Done, state.Stage(StageId.Mutation).Status);

        // The fix round comes after both, with the findings of the review and the fault the tests would miss.
        var names = played.Calls.Select(call => call.Name).ToList();
        Assert.True(names.IndexOf("fix") > names.IndexOf("mutation") && names.IndexOf("fix") > names.IndexOf("review"));
        var fix = played.Calls.First(call => call.Name == "fix").Prompt;
        Assert.Contains("- M2 [minor]", fix);
        Assert.Contains("- R1-", fix);
        Assert.Single(played.Calls, call => call.Name == "mutation");
    }

    [Fact]
    public async Task Measured_beside_the_review_tries_its_faults_in_a_second_worktree_that_is_gone_afterwards()
    {
        var agent = new FakeAgent { WritesCode = true, Mutants = TwoMutants() };
        var config = new CidConfig { Mutation = "measured", MutationBuild = "build {module}", MutationTest = "test {module} --only {test} ({file})" };
        var state = await Pipeline.CreateRunAsync(_store, config, _repo, "Add a greeting", _ct);
        var second = state.WorktreePath.TrimEnd('/', '\\') + "-mutation";
        var where = new List<string>();
        var dirty = new List<string>();

        Task<ProcResult> Shell(string line, string directory, CancellationToken ct)
        {
            where.Add(Path.GetFullPath(directory));

            // While a fault is in place, the worktree the reviewer reads is as it was committed.
            dirty.Add(new Git(state.WorktreePath).RunAsync(ct, "status", "--porcelain").GetAwaiter().GetResult().Trim());
            var code = File.ReadAllText(Path.Combine(directory, "greeting.cs"));
            return Task.FromResult(new ProcResult(line.StartsWith("test", StringComparison.Ordinal) && !code.Contains("\"helo\"") ? 1 : 0, "ran", ""));
        }

        await new Pipeline(_store, config, agent, new ScriptedUser(), state, Shell).RunAsync(_ct);

        Assert.Equal(RunStatus.Done, state.Status);

        // Unchanged, then each of the two faults, a build before each test: all of it in the second worktree.
        Assert.Equal(Enumerable.Repeat(Path.GetFullPath(second), 6), where.Take(6));
        Assert.All(dirty.Take(6), status => Assert.Equal("", status));

        // Trying the answer of the implementer again comes after the fix round, in the worktree of the run.
        Assert.Equal(Enumerable.Repeat(Path.GetFullPath(state.WorktreePath), 4), where.Skip(6));
        Assert.False(Directory.Exists(second));
        Assert.DoesNotContain("-mutation", await new Git(_repo).RunAsync(_ct, "worktree", "list"));
        await AssertNoFaultStayedAsync(state, CodeAsWritten);
    }
}
