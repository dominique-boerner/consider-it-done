using Avalonia.Controls;
using Avalonia.VisualTree;
using ConsiderItDone.Core;
using ConsiderItDone.Meerkat.ViewModels;
using ConsiderItDone.Meerkat.Views;

namespace ConsiderItDone.Meerkat.Tests;

/// <summary>The text of the pull request as Meerkat shows it and copies it: as GitHub shows it with its folds closed.</summary>
public sealed class PullRequestTextTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cid-tests", Guid.NewGuid().ToString("N")[..8]);
    private readonly string _repo;
    private readonly RunStore _store;
    private readonly FakeAgent _agent = new()
    {
        LooksAtPictures = true,
        Report = new ReportResult
        {
            Title = "Add greeting",
            Changes = ["Adds a greeting."],
            Tests = "12 tests passed & 3 skipped, each < 1 s",
            Checked = "Built it and ran the 12 tests: they pass.",
        },
    };
    private readonly FakeSettingsStore _settings = new();

    public PullRequestTextTests()
    {
        _repo = Path.Combine(_root, "repo");
        _store = new RunStore(Path.Combine(_root, "home"));
        TestRepository.CopyTo(_repo);
    }

    public void Dispose() => TestRepository.Delete(_root);

    [Fact]
    public Task The_pull_request_shows_its_three_sections_and_the_summary_lines_of_its_folds_and_nothing_folded() => Headless.Run(async () =>
    {
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        var widget = new CidWidget(new FakeOverlayState(), _settings, new FakeCommands(), new FakeApp(), _store, _ => _agent, new Forges(new FakeGh().RunAsync, new FakeGlab().RunAsync))
        {
            Tick = TimeSpan.FromMilliseconds(100),
        };
        widget.Page.PastedDir = Path.Combine(_root, "pasted");
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View, width: 900, height: 1200);
        var page = widget.Page;
        page.TaskText = "Show the usage as a pill";
        page.Start.Execute(null);

        await Headless.Until(() => page.Runs.Any(started => started.Prompt is QuestionsPrompt), "the question of the analyst");
        var run = page.Runs.First(started => started.Prompt is QuestionsPrompt);
        run.Select.Execute(null);
        Headless.Settle();
        ((QuestionsPrompt)run.Prompt!).Submit.Execute(null);
        await Headless.Until(() => run.Prompt is PlanPrompt, "the plan");
        ((PlanPrompt)run.Prompt!).Approve.Execute(null);
        await Headless.Until(() => run.Prompt is PublishPrompt, "the pull request", () => $"{run.State.Status}: {run.State.Error} after {string.Join(", ", _agent.Calls)}");

        // What would be pushed folds the criteria, the hot path, what was checked and the picture, each with its numbers;
        // on the summary line, what could end it is escaped.
        var pushed = File.ReadAllText(_store.FilePath(run.State.Id, "pr.md")).ReplaceLineEndings("\n");
        Assert.Contains("<details><summary>Acceptance criteria: 0 of 3 tested</summary>", pushed);
        Assert.Contains("<details><summary>Performance: 1 hot path, none counted by a test</summary>", pushed);
        Assert.Contains(
            "<details><summary>Checked automatically: 12 tests passed &amp; 3 skipped, each &lt; 1 s</summary>\n\nBuilt it and ran the 12 tests: they pass.\n\n</details>",
            pushed);
        Assert.Contains("<details><summary>What the agents looked at: 1 picture</summary>\n\n- `pill.png`: The pill in the light look.", pushed);

        // Meerkat shows it as GitHub does with the folds closed: the three sections, then the summary lines,
        // and copies the same; no tag of a fold, and nothing of what is folded.
        const string none = "has no test (the implementer named no test, and gave no reason)";
        const string shown =
            "## Changes\n\n- Adds a greeting.\n\n## Retest required\n\nNothing is left for a person to try.\n\n## Known issues\n\n"
            + $"- A1 {none}: When the run is done, then greeting.txt says hello.\n"
            + $"- T1 {none}: A greeting that runs a command\n"
            + $"- W1 {none}: 4.1.2 Name, role, value: the greeting is read out by its text\n"
            + $"- H1 {none}: Reading the greeting, on every tick\n\n"
            + "Acceptance criteria: 0 of 3 tested\n\nPerformance: 1 hot path, none counted by a test\n\n"
            + "Checked automatically: 12 tests passed & 3 skipped, each < 1 s\n\nWhat the agents looked at: 1 picture";
        Assert.Equal(shown, run.Report);
        var reporter = run.Conversation.Items.OfType<AgentMessage>().Last(message => message.IsReporter);
        Assert.Equal(shown, reporter.Attachment);
        Assert.Equal($"# Add greeting\n\n{shown}\n", reporter.AttachmentCopy);
        Assert.Equal($"# Add greeting\n\n{shown}\n", run.PrText);

        var text = window.GetVisualDescendants().OfType<Prose>().Single(prose => prose.Name == "PrText" && prose.IsEffectivelyVisible);
        text.IsExpanded = true;
        Headless.Settle();
        text.BringIntoView();
        Headless.Settle();
        var read = text.Texts();
        Assert.Contains("Acceptance criteria: 0 of 3 tested", read);
        Assert.Contains("Checked automatically: 12 tests passed & 3 skipped, each < 1 s", read);
        Assert.Contains("What the agents looked at: 1 picture", read);
        foreach (var hidden in new[] { "<details>", "<summary>", "</details>", ": no test, ", "Built it and ran", "&amp;", "&lt;", "pill.png", "Details of the run" })
        {
            Assert.DoesNotContain(hidden, read);
            Assert.DoesNotContain(hidden, reporter.AttachmentCopy);
        }

        Headless.Picture(window, "pull-request-folds");
        ((PublishPrompt)run.Prompt!).KeepLocal.Execute(null);
        await Headless.Until(() => run.Kind == RunKind.Done, "the end of the run");
        await widget.StopAsync(default);
    });
}
