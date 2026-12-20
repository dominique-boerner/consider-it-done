using System.Diagnostics;
using Bunit.Rendering;

namespace ConsiderItDone.Queue.Tests;

/// <summary>
/// Acting on a page that is drawn anew by itself, as the pages of the server are whenever a runner
/// says something. Between finding an element and acting on it the page may have been drawn again,
/// and the element found is then of the page before: bUnit refuses it, the page never heard of
/// it, and it is found and acted on anew. An element not drawn yet is waited for as well, up to
/// <see cref="Waiting.AtMost"/> by the clock: one that never comes, as with a wrong selector, fails
/// only then, with what bUnit said of the last try.
/// </summary>
internal static class Acting
{
    /// <param name="act">What is done on the page, finding its element anew each time.</param>
    /// <param name="atMost">
    /// How long it is tried, <see cref="Waiting.AtMost"/> where not given. Shorter on a page that
    /// nothing draws by itself: there an element missing is a fault, and is not waited for a minute.
    /// </param>
    public static void Act(Action act, TimeSpan? atMost = null)
    {
        for (var waiting = Stopwatch.StartNew(); ;)
        {
            try
            {
                act();
                return;
            }
            catch (Exception stale) when (waiting.Elapsed < (atMost ?? Waiting.AtMost) && stale is (UnknownEventHandlerIdException or Bunit.ElementNotFoundException))
            {
                Thread.Sleep(20);
            }
        }
    }
}
