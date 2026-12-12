using ConsiderItDone.Core;
using ConsiderItDone.Meerkat.ViewModels;
using Meerkat.Abstractions;
using Meerkat.Abstractions.Notes;

namespace ConsiderItDone.Meerkat.Tests;

public sealed class WidgetTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cid-tests", Guid.NewGuid().ToString("N")[..8]);
    private readonly string _repo;
    private readonly RunStore _store;
    private readonly FakeAgent _agent = new();
    private readonly FakeCommands _commands = new();
    private readonly FakeApp _app = new();
    private readonly FakeSettingsStore _settings = new();

    public WidgetTests()
    {
        _repo = Path.Combine(_root, "repo");
        _store = new RunStore(Path.Combine(_root, "home"));
        Directory.CreateDirectory(_repo);
        var git = new Git(_repo);
        git.RunAsync(default, "init", "-q", "-b", "main").Wait();
        git.RunAsync(default, "config", "user.name", "Test").Wait();
        git.RunAsync(default, "config", "user.email", "test@example.invalid").Wait();
        git.RunAsync(default, "config", "commit.gpgsign", "false").Wait();
        File.WriteAllText(Path.Combine(_repo, "README.md"), "# Test\n");
        git.CommitAllAsync("Initial commit", default).Wait();
    }

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public Task A_run_started_on_the_page_is_answered_there_until_the_pull_request_is_written() => Headless.Run(async () =>
    {
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        var page = widget.Page;

        Assert.Null(widget.Status);
        Assert.Contains("No runs yet", window.Texts());

        page.TaskText = "Add a greeting";
        Assert.True(page.Start.CanExecute(null));
        page.Start.Execute(null);

        // The analyst asks; the status bar says that the run waits.
        await Headless.Until(() => page.Selected?.Prompt is QuestionsPrompt, "the question of the analyst");
        Assert.Contains("Which greeting?", window.Texts());
        Assert.Equal(WidgetSeverity.Warning, widget.Status!.Severity);
        var alert = Assert.Single(widget.Alerts);
        Assert.Contains("A run waits for you: Add a greeting", alert.Title);
        Assert.True(alert.Prominent);

        var questions = (QuestionsPrompt)page.Selected!.Prompt!;
        Assert.False(questions.Submit.CanExecute(null));
        questions.Items[0].Options[0].Pick.Execute(null);
        questions.Submit.Execute(null);

        // The plan is shown and nothing is implemented before it is approved.
        await Headless.Until(() => page.Selected?.Prompt is PlanPrompt, "the plan");
        Assert.Contains("1. Write greeting.txt with the word hello", window.Texts());
        Assert.DoesNotContain("implementation", _agent.Calls);
        Headless.Picture(window, "plan");
        ((PlanPrompt)page.Selected!.Prompt!).Approve.Execute(null);

        // The pull request is written and shown; nothing is pushed without a word.
        await Headless.Until(() => page.Selected?.Prompt is PublishPrompt, "the pull request", () => $"{page.Selected?.State.Status}: {page.Selected?.State.Error} after {string.Join(", ", _agent.Calls)}");
        Assert.Contains("Adds a greeting.", string.Join("\n", window.Texts()) + page.Selected!.PrBody);
        Assert.Contains(page.Selected.Journal, row => row.Kind == "finding R1-1");
        ((PublishPrompt)page.Selected.Prompt!).KeepLocal.Execute(null);

        await Headless.Until(() => page.Selected?.Kind == RunKind.Done, "the end of the run");
        Assert.Null(widget.Status);
        Assert.Empty(widget.Alerts);
        Assert.Equal(["analysis", "analysis", "implementation", "review", "report"], _agent.Calls);
        Assert.True(page.Selected!.CanPublish);
        Assert.Contains("Nothing was pushed", window.Texts());
        Assert.Equal("", page.TaskText);
        Headless.Picture(window, "done");

        window.Close();
        await widget.StopAsync(default);
    });

    [Fact]
    public Task A_note_becomes_the_task_of_a_run_in_a_repository_of_the_settings() => Headless.Run(async () =>
    {
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        var widget = Widget();
        await widget.StartAsync(default);

        var entry = Assert.Single(_app.Menu);
        Assert.Equal("Consider it done in repo", entry.Label);

        var note = Path.Combine(_root, "note.md");
        File.WriteAllText(note, "Write a file that greets.");
        var result = await entry.Run(new NoteContext("Greeting", "", note), default);

        Assert.True(result.Succeeded, result.Detail);
        Assert.Equal([CidWidget.WidgetId], _commands.Shown);
        Assert.StartsWith("# Greeting", widget.Page.Selected!.Task);
        Assert.Contains("Write a file that greets.", widget.Page.Selected.Task);

        // Ending Meerkat ends the run: it is worked here.
        await widget.StopAsync(default);
        await Headless.Until(() => _store.Load(widget.Page.Selected.Id)?.Status == RunStatus.Aborted, "the run to be aborted");
        Assert.Empty(_app.Menu);
    });

    [Fact]
    public Task A_run_of_a_terminal_is_shown_and_says_where_it_waits() => Headless.Run(async () =>
    {
        // As a cid in a terminal would have written it; this very process stands in for it.
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Tidy the README", default);
        state.Status = RunStatus.Waiting;
        state.Stage(StageId.Analysis).Status = StageStatus.Waiting;
        state.Stage(StageId.Analysis).Round = 1;
        state.Stage(StageId.Analysis).Detail = "2 questions for you";
        _store.Save(state);

        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        await Headless.Until(() => widget.Page.Runs.Count == 1, "the run on disk");

        var run = widget.Page.Selected!;
        Assert.False(run.IsHosted);
        Assert.False(run.CanAbort);
        Assert.Null(run.Prompt);
        Assert.Contains("Waits for you in the terminal it was started in: 2 questions for you", window.Texts());
        Assert.Contains("(in the terminal it was started in)", Assert.Single(widget.Alerts).Detail);
        Assert.Contains("To start runs here, name the repositories", window.Texts());

        window.Close();
        await widget.StopAsync(default);
    });

    [Fact]
    public void The_settings_take_a_repository_and_refuse_what_is_none()
    {
        var stored = new CidSettings();
        var page = new CidSettingsPage(() => stored, settings => stored = settings);
        var list = page.Options.OfType<WidgetListOption>().Single();

        Assert.Equal("This folder does not exist.", list.Add([Path.Combine(_root, "nowhere")]));
        Assert.Equal("This folder is not the top of a git repository.", list.Add([_root]));
        Assert.Null(list.Add([_repo]));
        Assert.Equal("This repository is already in the list.", list.Add([_repo]));
        Assert.Equal([_repo], stored.Repositories.Select(Path.GetFullPath));

        list.Remove(0);
        Assert.Empty(stored.Repositories);
    }

    private CidWidget Widget() => new(new FakeOverlayState(), _settings, _commands, _app, _store, _ => _agent);
}
