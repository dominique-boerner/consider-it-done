using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Logging;
using Avalonia.Threading;
using Avalonia.VisualTree;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace ConsiderItDone.Meerkat.Tests;

/// <summary>Runs a test on the UI thread of an application of its own, in a window no display shows.</summary>
internal static class Headless
{
    private static readonly Lazy<HeadlessUnitTestSession> Session = new(() => HeadlessUnitTestSession.StartNew(typeof(Headless)));

    // Found by HeadlessUnitTestSession through reflection. Skia lays text out as on a screen, so lines wrap.
    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<TestApp>()
        .UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });

    /// <summary>Fails the test if Avalonia complained meanwhile, above all about a binding that does not resolve.</summary>
    public static Task Run(Func<Task> test) => Session.Value.Dispatch(
        async () =>
        {
            var log = new Complaints();
            var previous = Logger.Sink;
            Logger.Sink = log;
            try
            {
                await test();
            }
            finally
            {
                Logger.Sink = previous;
            }

            Assert.True(log.Messages.Count == 0, string.Join("\n", log.Messages));
            return true;
        },
        CancellationToken.None);

    public static Window Show(Control content, double width = 640, double height = 900)
    {
        var window = new Window { Content = content, Width = width, Height = height };
        window.Show();
        Settle();
        return window;
    }

    /// <summary>Lets layout, bindings and everything that was posted happen.</summary>
    public static void Settle()
    {
        for (var pass = 0; pass < 3; pass++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }

        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// How long <see cref="Until"/> waits for what does happen, only later where the machine is busy, as a
    /// shared runner of CI is. A longer time costs nothing where it happens.
    /// </summary>
    private static readonly TimeSpan AtMost = TimeSpan.FromSeconds(60);

    /// <summary>Waits for something the background work brings about, such as the next prompt of a run.</summary>
    public static async Task Until(Func<bool> condition, string what, Func<string?>? state = null)
    {
        for (var waiting = Stopwatch.StartNew(); waiting.Elapsed < AtMost;)
        {
            Settle();
            if (condition()) return;
            await Task.Delay(20);
        }

        Assert.Fail($"Waited in vain for: {what}. {state?.Invoke()}");
    }

    /// <summary>Saves what the window shows, where CID_PICTURES names a folder: to look at a page without Meerkat.</summary>
    public static void Picture(TopLevel window, string name)
    {
        if (Environment.GetEnvironmentVariable("CID_PICTURES") is not { Length: > 0 } folder) return;
        Settle();
        Directory.CreateDirectory(folder);
        window.CaptureRenderedFrame()?.Save(Path.Combine(folder, name + ".png"));
    }

    /// <summary>Every text the user can read in the window right now.</summary>
    public static string Texts(this Visual root) => string.Join(
        "\n",
        root.GetVisualDescendants()
            .OfType<TextBlock>()
            .Where(text => text.IsEffectivelyVisible)
            .Select(text => text is Views.ProseText prose ? prose.Plain : text.Text)
            .Where(text => !string.IsNullOrEmpty(text)));

    public static Button ButtonWith(this Visual root, string content) =>
        root.GetVisualDescendants().OfType<Button>().Single(button => button.IsEffectivelyVisible && button.Content as string == content);

    private sealed class Complaints : ILogSink
    {
        public List<string> Messages { get; } = [];

        public bool IsEnabled(LogEventLevel level, string area) => level >= LogEventLevel.Warning;

        public void Log(LogEventLevel level, string area, object? source, string messageTemplate) => Log(level, area, source, messageTemplate, []);

        public void Log(LogEventLevel level, string area, object? source, string messageTemplate, params object?[] propertyValues)
        {
            if (IsEnabled(level, area))
            {
                Messages.Add($"{area}: {messageTemplate} [{string.Join(", ", propertyValues)}]");
            }
        }
    }
}
