using System.Diagnostics;
using Xunit.Sdk;

namespace ConsiderItDone.Queue.Tests;

/// <summary>
/// A test that waits for what does happen gives it a minute by the clock, on a busy runner as well,
/// and then fails naming what it waited for.
/// </summary>
public sealed class WaitingTests
{
    [Fact]
    public async Task A_wait_for_what_never_comes_fails_naming_it_after_a_minute_by_the_clock()
    {
        var clock = Stopwatch.StartNew();
        var waiting = Waiting.UntilAsync(() => false, "what never comes");

        // Bounded here as well: a wait that never gives up fails this test rather than hang the suite.
        Assert.True(await Task.WhenAny(waiting, Task.Delay(TimeSpan.FromSeconds(90))) == waiting, "The wait did not give up within 90 seconds.");
        var failed = await Assert.ThrowsAsync<TrueException>(() => waiting);
        Assert.StartsWith("Waited in vain for what never comes.", failed.Message);
        Assert.InRange(clock.Elapsed, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(90));
    }
}
