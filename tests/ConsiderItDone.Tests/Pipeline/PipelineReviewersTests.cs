using ConsiderItDone.Core;

namespace ConsiderItDone.Tests;

/// <summary>The two reviewers of a whole round, asked side by side.</summary>
public sealed class PipelineReviewersTests : PipelineTestBase
{
    /// <summary>Holds the reviewer back until the reviewer of failure paths has begun: one after the other, it would never end.</summary>
    private sealed class Waiting(FakeAgent played) : IAgentRunner
    {
        private readonly TaskCompletionSource _beside = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Held { get; private set; }

        public async Task<AgentResult> RunAsync(AgentRequest request, Action<string> onActivity, CancellationToken ct)
        {
            if (request.Name == "review-failures") _beside.TrySetResult();
            if (request.Name == "review" && !_beside.Task.IsCompleted)
            {
                Held++;
                await _beside.Task.WaitAsync(TimeSpan.FromSeconds(20), ct);
            }

            return await played.RunAsync(request, onActivity, ct);
        }
    }

    [Fact]
    public async Task The_reviewer_and_the_reviewer_of_failure_paths_work_side_by_side()
    {
        var played = new FakeAgent();
        var agent = new Waiting(played);
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);

        await new Pipeline(_store, new CidConfig(), agent, new ScriptedUser(), state).RunAsync(_ct);

        Assert.Null(state.Error);
        Assert.Equal(RunStatus.Done, state.Status);
        Assert.Equal(1, agent.Held);

        // Every whole round asked both, and what both found reached the implementer.
        Assert.Equal(2, played.Calls.Count(call => call.Name == "review-failures"));
        Assert.Contains(played.Calls, call => call.Name == "fix");
    }
}
