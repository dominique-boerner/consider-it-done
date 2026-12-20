using System.Diagnostics;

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
}
