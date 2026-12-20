using System.Diagnostics;
using Bunit.Rendering;

namespace ConsiderItDone.Queue.Tests;

/// <summary>
/// Acting on a page that is drawn anew by itself, as the pages of the server are whenever a runner
/// says something. Between finding an element and acting on it the page may have been drawn again,
/// and the element found is then of the page before: bUnit refuses it, the page never heard of
/// it, and it is found and acted on anew.
/// </summary>
internal static class Acting
{
    public static void Act(Action act)
    {
        for (var waiting = Stopwatch.StartNew(); ;)
        {
            try
            {
                act();
                return;
            }
            catch (Exception stale) when (waiting.Elapsed < Waiting.AtMost && stale is (UnknownEventHandlerIdException or Bunit.ElementNotFoundException))
            {
                Thread.Sleep(20);
            }
        }
    }
}
