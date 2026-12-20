using System.Diagnostics;
using Microsoft.Extensions.Time.Testing;

namespace ConsiderItDone.Tests;

/// <summary>
/// Waiting for something that does happen, only later where the machine is busy, as a shared runner
/// of CI is. The time is counted by the clock, not by turns, and a longer one costs nothing where it
/// happens. What checks that something does not happen for a while waits as long as it means to.
/// </summary>
internal static class Waiting
{
    /// <summary>How long a test waits for something that does happen before it fails.</summary>
    public static readonly TimeSpan AtMost = TimeSpan.FromSeconds(60);

    /// <summary>Waits until the condition holds, and fails naming what it waited for once <see cref="AtMost"/> is over.</summary>
    public static async Task UntilAsync(Func<bool> condition, string what)
    {
        var waiting = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(waiting.Elapsed < AtMost, $"Waited in vain for {what}.");
            await Task.Delay(10);
        }
    }

    /// <summary>Lets the time of a run go on, five minutes at a step, until something happened, as a run that waits for the limit of the plan needs.</summary>
    public static async Task AdvanceUntilAsync(FakeTimeProvider time, Func<bool> happened)
    {
        var waiting = Stopwatch.StartNew();
        while (!happened())
        {
            Assert.True(waiting.Elapsed < AtMost, "The run did not go on.");
            time.Advance(TimeSpan.FromMinutes(5));
            await Task.Delay(10);
        }
    }
}
