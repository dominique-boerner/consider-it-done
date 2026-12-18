using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using ConsiderItDone.Core;
using ConsiderItDone.Meerkat.ViewModels;
using ConsiderItDone.Meerkat.Views;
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
    private readonly FakeOverlayState _overlay = new();

    public WidgetTests()
    {
        PageViewModel.LookAtTheLight = null;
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
        // Nothing in view: the page asks what should be done, and that is all it shows.
        Assert.True(page.IsComposing);
        Assert.Contains("What should be done?", window.Texts());
        Assert.DoesNotContain("Earlier runs", window.Texts());

        page.TaskText = "Add a greeting";
        Assert.True(page.Start.CanExecute(null));
        page.Start.Execute(null);

        // Setting the run up takes a moment. Meanwhile the light runs round the field, and neither the task nor a second click can change what was sent.
        var frame = window.GetVisualDescendants().OfType<GlowFrame>().Single();
        Assert.True(page.IsStarting);
        Assert.True(frame.IsSpinning);
        Assert.False(page.Start.CanExecute(null));

        // The analyst asks; the status bar says that the run waits.
        await Headless.Until(() => page.Selected?.Prompt is QuestionsPrompt, "the question of the analyst");
        Assert.False(page.IsStarting);
        Assert.False(frame.IsSpinning);
        Assert.Equal(0, frame.Progress);
        Assert.Contains("Which greeting?", window.Texts());
        Assert.Equal(WidgetSeverity.Warning, widget.Status!.Severity);
        var alert = Assert.Single(widget.Alerts);
        Assert.Contains("A run waits for you: Add a greeting", alert.Title);
        Assert.True(alert.Prominent);

        // The stages are kept in view below the bar, which by itself only names what is not fine.
        Assert.Equal("Add a greeting", widget.StatusCard!.Title);
        Assert.Equal("Analysis: waits for you", widget.StatusCard.Lines[0].Text);
        Assert.Equal(5, widget.StatusCard.Lines.Count);

        // The run is what the page shows now, under the task as its name; the field for a task is gone.
        Assert.False(page.IsComposing);
        Assert.Equal("Add a greeting", page.Selected!.Heading);
        Assert.Equal("Waits for you · Analysis", page.Selected.Chip);
        Assert.DoesNotContain("What should be done?", window.Texts());

        // Aborting is asked for over the run, and the safe answer leaves it as it was.
        page.Selected.AskAbort.Execute(null);
        Headless.Settle();
        Assert.Contains("Abort this run?", window.Texts());
        page.Selected.KeepGoing.Execute(null);
        Headless.Settle();
        Assert.DoesNotContain("Abort this run?", window.Texts());

        // The answer the analyst recommends is chosen; words of one's own take its place, and
        // without either there is nothing to send.
        var questions = (QuestionsPrompt)page.Selected!.Prompt!;
        var question = questions.Items[0];
        Assert.True(question.Options[0].IsPicked);
        Assert.True(questions.Submit.CanExecute(null));
        question.Own = "goodbye";
        Assert.False(question.Options[0].IsPicked);
        Assert.Equal("goodbye", question.Answer);
        question.Own = "";
        Assert.False(questions.Submit.CanExecute(null));
        question.Options[0].Pick.Execute(null);
        Headless.Picture(window, "question");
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
        Assert.Contains(page.Selected.Journal.SelectMany(stage => stage.Rows), row => row.Kind == "finding R1-1");

        // It can be taken along as Markdown, title first, for a ticket or a message.
        Assert.Equal("# Add greeting\n\n## Summary\n\nAdds a greeting.\n", page.Selected.PrText);
        Assert.Contains("Copy as Markdown", window.ButtonWith("Copy as Markdown").Content as string);

        // The text that would be pushed is open to read while the question for it stands.
        Assert.True(page.Selected.ShowPrText);
        ((PublishPrompt)page.Selected.Prompt!).KeepLocal.Execute(null);

        // The widget hears of the end a moment after the page does.
        await Headless.Until(() => page.Selected?.Kind == RunKind.Done && widget.Status is null, "the end of the run");
        Assert.Empty(widget.Alerts);
        Assert.Equal(["analysis", "analysis", "implementation", "review", "fix", "report"], _agent.Calls);

        // Nobody had the panel open when it ended, so the card says that it did, until somebody looks.
        Assert.Equal("Done: Add a greeting", widget.StatusCard!.Title);
        Assert.True(widget.StatusCard.Lines[0].IsDone);
        Assert.Equal("Done; nothing was pushed", widget.StatusCard.Lines[^1].Text);
        _overlay.IsPanelOpen = true;
        page.MarkSeen();
        Assert.Null(widget.StatusCard);
        Assert.True(page.Selected!.CanPublish);
        Assert.Contains("Nothing was pushed", window.Texts());
        Assert.Equal("", page.TaskText);
        Headless.Picture(window, "done");

        // "New run" leads back to the field for a task; what ended waits behind the button for earlier runs.
        page.Selected.NewRun.Execute(null);
        Headless.Settle();
        Assert.True(page.IsComposing);
        Assert.Contains("What should be done?", window.Texts());
        var history = window.GetVisualDescendants().OfType<ToggleButton>().Single(button => button.Name == "HistoryButton");
        Assert.True(history.IsEffectivelyVisible);
        Assert.Equal("Earlier runs", ToolTip.GetTip(history));
        Assert.DoesNotContain("Earlier runs", window.Texts());
        Assert.Equal(1, page.EarlierCount);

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
    public Task A_run_with_mutation_testing_shows_it_as_a_stage_of_its_own() => Headless.Run(async () =>
    {
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig { Mutation = "estimated" }, _repo, "Updates: take the newest of what was downloaded", default);
        state.Status = RunStatus.Done;
        foreach (var (stage, seconds) in state.Stages.Zip([160d, 270, 41, 52, 35, 8]))
        {
            stage.Status = StageStatus.Done;
            stage.Round = 1;
            stage.Seconds = seconds;
        }

        state.Stage(StageId.Mutation).Detail = "1 of 6 not noticed, estimated";
        state.Stage(StageId.Review).Detail = "no findings, to the implementer";
        state.Stage(StageId.Publish).Status = StageStatus.Skipped;
        state.Stage(StageId.Publish).Detail = "kept local";
        state.PrTitle = "Updates: take the newest of what was downloaded";
        _store.Save(state);
        _store.Write(state.Id, "pr.md", "## Changes\n\n- The newest download is taken.");
        void Entry(StageId stage, JournalKind kind, string text, string? reference = null) =>
            _store.AppendJournal(state.Id, new JournalEntry { Stage = stage, Kind = kind, Text = text, Ref = reference, Time = DateTimeOffset.UtcNow });
        Entry(StageId.Mutation, JournalKind.Note, "Mutation testing (estimated by an agent that read the tests; nothing was run): 6 faults tried, 5 noticed by the tests, 1 not noticed.");
        Entry(StageId.Mutation, JournalKind.Finding, "[minor] src/Updates/StagedUpdate.cs:98: A fault the tests do not notice.", "M4");
        Entry(StageId.Implementation, JournalKind.Fixed, "Added a test with two downloads.", "M4");

        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View, height: 1000);
        await Headless.Until(() => widget.Page.EarlierCount == 1, "the run on disk");
        widget.Page.Earlier[0].Select.Execute(null);
        await Headless.Until(() => widget.Page.Selected?.HasJournal == true, "the journal of the run");
        var run = widget.Page.Selected!;

        // Six stages, the new one between the implementation and the review, with what it found below it.
        Assert.Equal(["Analysis", "Implementation", "Mutation", "Review", "Report", "PR"], run.Stages.Select(stage => stage.Name));
        Assert.Equal("1 of 6 not noticed, estimated", run.Stages[2].Note);
        Assert.Contains("Mutation", window.Texts());
        Assert.Contains("Mutation", run.Journal.Select(stage => stage.Stage));
        Assert.Equal("3 entries  ·  1 fault the tests missed", run.JournalSummary);

        // Once the fault was tried again and the tests noticed it, the count says so.
        _store.Write(state.Id, "mutation-retry.json", """[{ "id": "M4", "outcome": "killed" }, { "id": "M5", "outcome": "survived" }]""");
        Entry(StageId.Mutation, JournalKind.Note, "Tried again after the implementer's fix: the tests notice it now.", "M4");
        await Headless.Until(() => run.JournalSummary.Contains("since the fix"), "the result of the second try");
        Assert.Equal("4 entries  ·  1 fault the tests missed, 1 noticed since the fix", run.JournalSummary);
        Headless.Picture(window, "finished-mutation");
        await widget.StopAsync(default);
    });

    [Fact]
    public Task A_finished_run_shows_its_result_first_and_its_journal_folded_by_stage() => Headless.Run(async () =>
    {
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Plugins: the page of a plugin names what it can do", default);
        state.Status = RunStatus.Done;
        foreach (var (stage, seconds) in state.Stages.Zip([160d, 270, 52, 35, 8]))
        {
            stage.Status = StageStatus.Done;
            stage.Round = 1;
            stage.Seconds = seconds;
        }

        state.Stage(StageId.Review).Detail = "no findings";
        state.Stage(StageId.Publish).Detail = "https://example.invalid/acme/app/pull/336";
        state.PrTitle = "Plugins: the page of a plugin names what it can do";
        state.PrUrl = "https://example.invalid/acme/app/pull/336";
        state.CostUsd = 13.58;
        state.Commits = 1;
        state.HeadCommit = "d1ac1ae";
        state.FilesChanged = 713;
        _store.Save(state);
        _store.Write(state.Id, "pr.md", "## Summary\n\nThe page of a plugin now shows what the row shows.\nIt names what needs trust.\n\nCloses #332\n\n## Review\n\nNothing found.");
        void Entry(StageId stage, JournalKind kind, string text) =>
            _store.AppendJournal(state.Id, new JournalEntry { Stage = stage, Kind = kind, Text = text, Time = DateTimeOffset.UtcNow });
        Entry(StageId.Analysis, JournalKind.Question, "Which page?");
        Entry(StageId.Analysis, JournalKind.Answer, "The page of the plugin.");
        Entry(StageId.Analysis, JournalKind.Assumption, "The row stays as it is.");
        Entry(StageId.Analysis, JournalKind.Assumption, "No new contract is needed.");
        Entry(StageId.Analysis, JournalKind.Human, "Plan approved.");
        Entry(StageId.Implementation, JournalKind.Decision, "Three tests instead of one.");
        Entry(StageId.Implementation, JournalKind.Deviation, "AbilityDetailsText changed, which the plan did not foresee.");
        Entry(StageId.Implementation, JournalKind.Open, "Whether another pull request is open could not be looked up.");
        Entry(StageId.Review, JournalKind.Note, "Round 1: nothing found.");

        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View, height: 1000);
        // What ended before is not brought up by itself: it waits in a menu next to the heading of the field for a task.
        await Headless.Until(() => widget.Page.EarlierCount == 1, "the run on disk");
        Assert.True(widget.Page.IsComposing);
        Assert.DoesNotContain("Plugins: the page of a plugin", window.Texts());
        var history = window.GetVisualDescendants().OfType<ToggleButton>().Single(button => button.Name == "HistoryButton");
        var menu = window.GetVisualDescendants().OfType<Popup>().Single(popup => popup.Name == "EarlierMenu");
        history.IsChecked = true;
        Headless.Settle();
        Assert.True(menu.IsOpen);
        Assert.True(widget.Page.IsEarlierOpen);
        Assert.Contains("Plugins: the page of a plugin names what it can do", menu.Child!.Texts());
        Assert.Contains("8m 45s", menu.Child!.Texts());
        Headless.Picture(window, "start");

        // A run chosen there comes into view, and the menu goes.
        widget.Page.Earlier[0].Select.Execute(null);
        Headless.Settle();
        Assert.False(widget.Page.IsEarlierOpen);
        Assert.False(menu.IsOpen);
        await Headless.Until(() => widget.Page.Selected?.HasJournal == true, "the journal of the run");
        var run = widget.Page.Selected!;
        var texts = window.Texts();

        // Below a run there is no list of the others: they are a click away from the field for a task.
        Assert.False(widget.Page.ShowsEarlier);
        Assert.DoesNotContain("Earlier runs", texts);

        // The result: state, time and cost in the head, and one button, which leads to the pull request.
        Assert.Equal("Pull request open", run.StatusLabel);
        Assert.Equal("8m 45s", run.TotalDuration);
        Assert.Contains("$13.58", texts);
        Assert.Equal("Pull request open", run.Chip);
        Assert.Contains("Open pull request", texts);
        Assert.Contains("New run", texts);
        Assert.False(run.CanRetry);
        Assert.Equal("#336", run.Stages[^1].Detail);

        // The timeline gives a stage the width of its time, and says below what each took.
        Assert.True(run.Stages[1].Weight > run.Stages[0].Weight);
        Assert.Equal("no findings", run.Stages[2].Note);
        Assert.Equal("", run.Stages[^1].Note);

        // What to check in the review and what is left to do are drawn up from the journal, apart
        // from each other, and stand above everything else of it.
        Assert.Equal(("Changed from the plan", 1), (run.Changed.Title, run.Changed.Count));
        Assert.Equal(("Left open", 1), (run.LeftOpen.Title, run.LeftOpen.Count));
        Assert.False(run.Changed.HasMore);
        Assert.True(texts.IndexOf("AbilityDetailsText changed", StringComparison.Ordinal) < texts.IndexOf("Pull request\n", StringComparison.Ordinal));

        // The pull request in its own first words, with what it closes and how large it is.
        Assert.Equal("The page of a plugin now shows what the row shows. It names what needs trust.", run.PrSummary);
        Assert.Equal("#336  ·  Closes #332  ·  1 commit d1ac1ae  ·  713 changed files", run.PrMeta);
        Assert.DoesNotContain("Nothing found.", texts.Replace("Round 1: nothing found.", ""));

        // The journal by stage, folded: the kinds are counted, the entries wait for a click.
        Assert.Equal(["Analysis", "Implementation", "Review"], run.Journal.Select(stage => stage.Stage));
        Assert.Equal(["1 question", "1 answer", "2 assumptions", "1 human"], run.Journal[0].Kinds.Select(kind => kind.Text));
        Assert.Contains("9 entries", texts);
        Assert.False(run.IsJournalOpen);
        Assert.DoesNotContain("Analysis\n", texts.Replace("Analysis\n2m 40s", ""));
        Headless.Picture(window, "finished");

        run.ToggleJournal.Execute(null);
        Headless.Settle();
        Assert.DoesNotContain("Three tests instead of one.", window.Texts());
        run.Journal[1].Toggle.Execute(null);
        run.Changed.Items[0].Toggle.Execute(null);
        Headless.Settle();
        Assert.Contains("Three tests instead of one.", window.Texts());
        Headless.Picture(window, "finished-open");

        // Back to the field for a task, with this run among the earlier ones.
        run.NewRun.Execute(null);
        Assert.True(widget.Page.IsComposing);
        Assert.Equal(1, widget.Page.EarlierCount);

        window.Close();
        await widget.StopAsync(default);
    });

    [Fact]
    public Task A_run_at_work_shows_what_its_agent_is_doing() => Headless.Run(async () =>
    {
        // As a cid in a terminal would have written it; this very process stands in for it.
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Say before it is installed what a plugin can reach for", default);
        state.Status = RunStatus.Running;
        var analysis = state.Stage(StageId.Analysis);
        analysis.Status = StageStatus.Running;
        analysis.Round = 1;
        analysis.Seconds = 3;
        analysis.Activity =
        [
            "I look for where a plugin says what it can do, and for the page that shows it, before I say what would have to change and in which order that is best done.",
            "Grep PluginAbilities|PluginAbility",
            "Glob docs/plugins/**",
            "Looking for the contract",
        ];
        _store.Save(state);

        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        await Headless.Until(() => widget.Page.Selected?.HasActivity == true, "the run at work");
        var run = widget.Page.Selected!;

        Assert.Equal("Analysis", run.StatusLabel);
        Assert.Equal("analysis", run.StatusText);
        Assert.StartsWith("Analysis", run.Chip);
        Assert.Equal("so far", run.JournalSummary);

        // One run at a time: while it is at work there is neither a field for a task nor a way to one.
        Assert.False(widget.Page.IsComposing);
        Assert.False(widget.Page.ShowsEarlier);
        Assert.DoesNotContain("New run", window.Texts());
        widget.Page.NewRun();
        Assert.Same(run, widget.Page.Selected);
        Assert.True(run.Stages[0].IsCurrent);
        Assert.True(run.Stages[1].IsAhead);
        Assert.Equal([("Grep", "PluginAbilities|PluginAbility", false), ("Glob", "docs/plugins/**", false), ("", "Looking for the contract", true)],
            run.Activity.Skip(1).Select(row => (row.Tool, row.Subject, row.IsLatest)));
        Assert.Contains("PluginAbilities|PluginAbility", window.Texts());

        // A sentence of the agent is no call: it heads those that follow.
        Assert.Equal([true, false, false, true], run.Activity.Select(row => row.IsSaid));

        // Not worked here, so there is nothing to abort from here.
        Assert.False(run.ShowsAbort);
        Headless.Picture(window, "running");

        window.Close();
        await widget.StopAsync(default);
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
        Assert.Equal("Waits for you · Analysis", run.Chip);

        window.Close();
        await widget.StopAsync(default);
    });

    [Fact]
    public Task A_run_that_stopped_says_why_and_can_be_started_again() => Headless.Run(async () =>
    {
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "The row of an installed plugin names what is to be weighed", default);
        state.Status = RunStatus.Failed;
        state.Error = "The implementer changed nothing.";
        state.Stage(StageId.Analysis).Status = StageStatus.Done;
        state.Stage(StageId.Analysis).Round = 1;
        state.Stage(StageId.Analysis).Seconds = 90;
        state.Stage(StageId.Implementation).Status = StageStatus.Failed;
        state.Stage(StageId.Implementation).Round = 1;
        state.Stage(StageId.Implementation).Seconds = 30;
        _store.Save(state);
        _store.AppendJournal(state.Id, new JournalEntry { Stage = StageId.Analysis, Kind = JournalKind.Human, Text = "Plan approved.", Time = DateTimeOffset.UtcNow });
        _store.AppendJournal(state.Id, new JournalEntry { Stage = StageId.Implementation, Kind = JournalKind.Note, Text = "Nothing to change was found.", Time = DateTimeOffset.UtcNow });

        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        await Headless.Until(() => widget.Page.EarlierCount == 1, "the run on disk");
        widget.Page.Earlier[0].Select.Execute(null);
        await Headless.Until(() => widget.Page.Selected?.HasJournal == true, "the journal of the run");
        var failed = widget.Page.Selected!;

        // Why it stopped stands out, and the last entries are open: the reason is there.
        Assert.Equal("failed", failed.Chip);
        Assert.True(failed.HasError);
        Assert.Contains("The implementer changed nothing.", window.Texts());
        Assert.Equal("last entries", failed.JournalSummary);
        Assert.True(failed.IsJournalOpen);
        Assert.Contains("Nothing to change was found.", window.Texts());
        Assert.DoesNotContain("Plan approved.", window.Texts());
        Headless.Picture(window, "failed");

        // "Retry" starts the same task again, in the same repository, and that run comes into view.
        // A second click while that run is being set up starts no second one.
        Assert.True(failed.CanRetry);
        failed.Retry.Execute(null);
        failed.Retry.Execute(null);
        await Headless.Until(() => widget.Page.Selected is { IsActive: true } again && again != failed, "the new run");
        Assert.Equal(failed.Task, widget.Page.Selected!.Task);
        Assert.Equal(1, widget.Page.EarlierCount);
        Assert.Empty(widget.Page.Others);

        // A second run, started on purpose, is named above the one in view and can be turned to.
        var first = widget.Page.Selected!;
        var second = await widget.Page.StartAsync(_repo, "Add a farewell");
        await Headless.Until(() => widget.Page.Others.Count == 1, "the other run to be named");
        Assert.Same(second, widget.Page.Selected);
        Assert.Same(first, widget.Page.Others[0]);
        Headless.Settle();
        Assert.Contains("Also:", window.Texts());
        Headless.Picture(window, "two-runs");
        widget.Page.Others[0].Select.Execute(null);
        Headless.Settle();
        Assert.Same(first, widget.Page.Selected);
        Assert.Same(second, Assert.Single(widget.Page.Others));

        window.Close();
        await widget.StopAsync(default);
    });

    [Fact]
    public Task An_agent_that_asks_first_is_answered_on_the_page_one_step_at_a_time() => Headless.Run(async () =>
    {
        // Nothing is set for this: the agent meets what the settings of Claude Code leave to the user.
        _agent.Asks = true;
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        var page = widget.Page;

        page.TaskText = "Add a greeting";
        page.Start.Execute(null);
        await Headless.Until(() => page.Selected?.Prompt is QuestionsPrompt, "the question of the analyst");
        ((QuestionsPrompt)page.Selected!.Prompt!).Submit.Execute(null);
        await Headless.Until(() => page.Selected?.Prompt is PlanPrompt, "the plan");
        ((PlanPrompt)page.Selected!.Prompt!).Approve.Execute(null);

        // The implementer wants to write a file. The run waits, and says for what.
        await Headless.Until(() => page.Selected?.Prompt is PermissionPrompt, "the question before the file is written");
        var write = (PermissionPrompt)page.Selected!.Prompt!;
        Assert.Equal(("Write", "greeting.txt"), (write.Tool, write.Subject));
        Assert.Contains("The implementation agent asks before it goes on", window.Texts());
        Assert.Contains("Enter allows", window.Texts());
        Assert.Equal(WidgetSeverity.Warning, widget.Status!.Severity);
        Assert.Equal("Waits for you · Implementation", page.Selected.Chip);
        Assert.Equal(StageStatus.Waiting, page.Selected.State.Stage(StageId.Implementation).Status);
        Headless.Picture(window, "permission");
        write.Allow.Execute(null);

        // The next step is asked for by itself: one answer is no answer for what follows.
        await Headless.Until(() => page.Selected?.Prompt is PermissionPrompt next && next != write, "the question before the command");
        var command = (PermissionPrompt)page.Selected!.Prompt!;
        Assert.Equal("Bash", command.Tool);
        Assert.Contains("dotnet test tests/Greeting.Tests --no-build", window.Texts());
        command.Reason = "No test run on this machine.";
        command.Deny.Execute(null);

        await Headless.Until(() => page.Selected?.Prompt is PublishPrompt, "the pull request", () => $"{page.Selected?.State.Status}: {page.Selected?.State.Error}");
        Assert.Equal([new PermissionAnswer(true), new PermissionAnswer(false, "No test run on this machine.")], _agent.Answers);
        Assert.Contains(
            _store.ReadJournal(page.Selected!.Id),
            entry => entry.Kind == JournalKind.Human
                     && entry.Text == "Did not allow the implementation agent to use Bash: Run the tests. Said why: No test run on this machine.");
        ((PublishPrompt)page.Selected.Prompt!).KeepLocal.Execute(null);
        await Headless.Until(() => page.Selected?.State.Status == RunStatus.Done, "the end of the run");
    });

    [Fact]
    public Task A_repository_is_edited_where_it_stands_and_saved_to_its_own_file_when_the_user_says_so() => Headless.Run(() =>
    {
        var other = Path.Combine(_root, "other");
        Directory.CreateDirectory(Path.Combine(other, ".git"));
        var stored = new CidSettings { Repositories = [Path.GetFullPath(_repo), other] };
        var file = Path.Combine(_repo, ".cid.json");
        File.WriteAllText(file, """{ "max_review_rounds": 2 }""");
        File.WriteAllText(Path.Combine(_repo, "app.csproj"), "<Project />");
        var section = new CidSettingsPage(() => stored, settings => stored = settings, _store).CreateSection();
        var window = Headless.Show(section, height: 900);
        var repositories = ((RepositoriesViewModel)section.DataContext!).Repositories;
        var repository = repositories[0];

        // A row says the repository and offers to edit it. No form is in sight, and nothing about asking first:
        // that is for the settings of Claude Code.
        Assert.Equal("", repository.Summary);
        Assert.DoesNotContain("Mutation testing", window.Texts());
        Assert.DoesNotContain("Permissions", window.Texts());
        repository.Edit.Execute(null);
        Headless.Settle();
        Assert.Contains("Empty, everything is written in the language of the commits of this repository", window.Texts());

        // The language is typed. Nothing is written before it is saved.
        repository.Language = "German";
        Assert.Equal("", CidConfig.Load(_store, _repo).Language);

        // Measured needs a command; what the repository is shows which.
        repository.IsMeasured = true;
        Headless.Settle();
        Assert.StartsWith("dotnet test {module}", repository.MutationTest);
        Assert.StartsWith("dotnet build {module}", repository.MutationBuild);
        Assert.False(repository.IsOff);
        Headless.Picture(window, "settings-repository");

        // Without one it is not saved, and the form says why, before a run would say it.
        repository.MutationTest = " ";
        repository.Save.Execute(null);
        Headless.Settle();
        Assert.True(repository.IsEdited);
        Assert.Contains("Say how one test is run.", window.Texts());
        Assert.Equal(["max_review_rounds"], RepositoryConfig.Read(_repo).Select(entry => entry.Key));

        repository.Presets.Single(preset => preset.Name == "Node").Apply.Execute(null);
        repository.Save.Execute(null);
        Headless.Settle();
        Assert.False(repository.IsEdited);
        var config = CidConfig.Load(_store, _repo);
        Assert.Equal(("German", MutationMode.Measured, "node --test {file}", ""), (config.Language, config.Mutation, config.MutationTest, config.MutationBuild));
        Assert.Equal(2, config.MaxReviewRounds);
        Assert.Equal("writes German  ·  mutation testing measured", repository.Summary);
        Assert.DoesNotContain("Mutation testing", window.Texts());

        // Cancel leaves the file as it is, and the form opens on what is stored.
        repository.Edit.Execute(null);
        repository.Language = "Dutch";
        repository.IsOff = true;
        repository.Cancel.Execute(null);
        Assert.Equal("German", CidConfig.Load(_store, _repo).Language);
        repository.Edit.Execute(null);
        Assert.Equal("German", repository.Language);
        Assert.True(repository.IsMeasured);

        // One form is open at a time.
        repositories[1].Edit.Execute(null);
        Assert.False(repository.IsEdited);
        Assert.True(repositories[1].IsEdited);
        repositories[1].Cancel.Execute(null);

        // Put back, a setting leaves the file: what remains is what was there before.
        repository.Edit.Execute(null);
        repository.Language = "";
        repository.IsOff = true;
        repository.MutationTest = "";
        repository.Save.Execute(null);
        Assert.Equal("", repository.Summary);
        Assert.Equal(["max_review_rounds"], RepositoryConfig.Read(_repo).Select(entry => entry.Key));

        // Where the user's own file sets a language, an empty field has to be written out to win.
        Directory.CreateDirectory(Path.GetDirectoryName(_store.ConfigPath)!);
        File.WriteAllText(_store.ConfigPath, """{ "language": "German", "mutation": "estimated" }""");
        repository.Edit.Execute(null);
        Assert.Equal("German", repository.Language);
        Assert.True(repository.IsEstimated);
        repository.Language = "";
        repository.IsOff = true;
        repository.Save.Execute(null);
        Assert.Equal("", CidConfig.Load(_store, _repo).Language);
        Assert.Equal(MutationMode.Off, CidConfig.Load(_store, _repo).Mutation);
        File.Delete(_store.ConfigPath);

        // A file that is no JSON is not written over, and the form stays open on what is wrong.
        File.WriteAllText(file, "{ not json");
        repository.Edit.Execute(null);
        repository.Language = "English";
        repository.Save.Execute(null);
        Headless.Settle();
        Assert.True(repository.IsEdited);
        Assert.Contains("is not valid JSON", window.Texts());
        Assert.Equal("{ not json", File.ReadAllText(file));
        repository.Cancel.Execute(null);

        // Taking a repository off the list is said twice, and leaves its file.
        repository.Edit.Execute(null);
        repository.AskRemove.Execute(null);
        Headless.Settle();
        Assert.Contains("Take this repository off the list?", window.Texts());
        Assert.Equal(2, stored.Repositories.Count);
        repository.Keep.Execute(null);
        Assert.True(repository.IsEdited);
        repository.AskRemove.Execute(null);
        repository.Remove.Execute(null);
        Assert.Equal([other], stored.Repositories);
        Assert.True(File.Exists(file));
        return Task.CompletedTask;
    });

    [Fact]
    public Task The_settings_list_repositories_by_name_and_refuse_a_folder_that_is_none() => Headless.Run(() =>
    {
        var stored = new CidSettings();
        var page = new CidSettingsPage(() => stored, settings => stored = settings, _store);
        var section = page.CreateSection();
        var window = Headless.Show(section, height: 760);
        var repositories = (RepositoriesViewModel)section.DataContext!;

        Assert.Equal("Runs a coding agent from analysis to pull request while you keep working.", page.Description);
        Assert.Contains("+ Add repository …", window.ButtonWith("+ Add repository …").Content as string);

        // What is no repository is refused, in words below the button.
        repositories.Add(_root);
        Headless.Settle();
        Assert.Contains("This folder is not a git repository.", window.Texts());
        Assert.Empty(stored.Repositories);

        // A repository is stored at once and shown with its name before its path.
        repositories.Add(_repo);
        Headless.Settle();
        Assert.Equal([Path.GetFullPath(_repo)], stored.Repositories);
        Assert.DoesNotContain("This folder is not a git repository.", window.Texts());
        var texts = window.Texts();
        Assert.True(texts.IndexOf("repo\n", StringComparison.Ordinal) < texts.IndexOf(Path.GetFullPath(_repo), StringComparison.Ordinal));
        Headless.Picture(window, "settings");

        repositories.Add(_repo);
        Headless.Settle();
        Assert.Contains("This repository is already in the list.", window.Texts());

        repositories.Repositories[0].Remove.Execute(null);
        Headless.Settle();
        Assert.Empty(stored.Repositories);
        Assert.DoesNotContain(Path.GetFullPath(_repo), window.Texts());

        // What the pipeline is set to is shown and can be opened: the file is made when there is none.
        Assert.Contains("Analysis opus  ·  Implementation default  ·  Review default  ·  Report sonnet", window.Texts());
        Assert.Contains("Open config.json", window.ButtonWith("Open config.json").Content as string);
        Assert.False(File.Exists(_store.ConfigPath));
        Assert.Equal(_store.ConfigPath, repositories.EnsureConfig());
        Assert.Equal(new CidConfig().MaxReviewRounds, CidConfig.Load(_store, null).MaxReviewRounds);
        File.WriteAllText(_store.ConfigPath, """{ "models": { "review": "opus" } }""");
        repositories.Reread();
        Headless.Settle();
        Assert.Contains("Review opus", window.Texts());
        Headless.Picture(window, "settings");

        // What the agents are told can be opened too. A copy nobody changed is no text of the user's.
        var analyst = repositories.Instructions[0];
        Assert.Equal(["Analyst", "Implementer", "Mutation tester", "Reviewer", "Reviewer, from the second round", "Implementer, after a review", "Reporter"],
            repositories.Instructions.Select(instruction => instruction.Name));
        Assert.Equal("built in", analyst.State);
        var copy = analyst.Ensure();
        Assert.Contains("{{task}}", File.ReadAllText(copy));
        repositories.Reread();
        Assert.Equal("built in", analyst.State);

        File.AppendAllText(copy, "\nAsk in German.\n");
        repositories.Reread();
        Headless.Settle();
        Assert.Equal("changed by you", analyst.State);
        Assert.Contains("Ask in German.", new Prompts(_store, _repo).Fill("analysis", ("task", "x")));
        Assert.Contains("changed by you", window.Texts());
        Headless.Picture(window, "settings");

        // An untouched copy is cleared away when the settings open again; a changed one stays until it is reset.
        var untouched = repositories.Instructions[^1].Ensure();
        var again = (RepositoriesViewModel)page.CreateSection().DataContext!;
        Assert.False(File.Exists(untouched));
        Assert.True(File.Exists(copy));
        again.Instructions[0].Reset.Execute(null);
        Assert.False(File.Exists(copy));
        Assert.Equal("built in", again.Instructions[0].State);

        // cid for the terminal: a plugin that brought none says so; one that did can point the terminal to it.
        Assert.Contains("This plugin was installed without cid for the terminal.", window.Texts());
        var cli = Path.Combine(_root, "plugin", "cli");
        Directory.CreateDirectory(cli);
        File.WriteAllText(Terminal.ProgramIn(cli), "cid");
        var withCli = new RepositoriesViewModel(() => stored, settings => stored = settings, _store) { CliDirectory = cli, MayChangePath = false };
        Assert.Equal("cid is not set up for a terminal.", withCli.TerminalState);
        Assert.Equal("Set up cid", withCli.LinkLabel);
        withCli.LinkTerminal();
        Assert.False(withCli.CanLink);
        Assert.StartsWith("cid starts the copy of this plugin", withCli.TerminalState);
        Assert.Equal(TerminalLink.Here, Terminal.State(_store, cli));

        // The switch is left to Meerkat to draw.
        Assert.All(page.Options, option => Assert.IsType<WidgetToggleOption>(option));
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public void A_dot_lights_up_the_more_the_nearer_it_is_to_the_pointer()
    {
        var pointer = new Point(100, 100);
        var lights = Enumerable.Range(0, 9).Select(step => DotGrid.Light(new Point(100 + (step * DotGrid.Reach / 8), 100), pointer)).ToList();

        Assert.Equal(1, lights[0]);
        Assert.Equal(0, lights[^1]);
        Assert.Equal(lights.OrderByDescending(light => light), lights);
        Assert.Equal(0.5, lights[4], precision: 6);
        Assert.Equal(0, DotGrid.Light(new Point(100, 100 + (2 * DotGrid.Reach)), pointer));
    }

    [Fact]
    public Task The_dots_behind_the_page_follow_the_pointer_also_over_a_card() => Headless.Run(async () =>
    {
        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        var dots = window.GetVisualDescendants().OfType<DotGrid>().Single();
        Assert.Null(dots.Pointer);

        // The field for the task lies on a card and takes the pointer for itself.
        var field = window.GetVisualDescendants().OfType<TextBox>().First(box => box.IsEffectivelyVisible);
        var overTheField = field.TranslatePoint(new Point(40, 12), window)!.Value;
        window.MouseMove(overTheField);
        Headless.Settle();
        Assert.Equal(window.TranslatePoint(overTheField, dots), dots.Pointer);

        var belowTheCard = new Point(320, 600);
        window.MouseMove(belowTheCard);
        Headless.Settle();
        Assert.Equal(window.TranslatePoint(belowTheCard, dots), dots.Pointer);
        Headless.Picture(window, "dots");

        window.Close();
        await widget.StopAsync(default);
    });

    [Fact]
    public Task The_field_for_a_task_lights_up_while_it_has_the_focus() => Headless.Run(async () =>
    {
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View, height: 360);
        var frame = window.GetVisualDescendants().OfType<GlowFrame>().Single();
        var field = window.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "TaskInput");
        Assert.False(frame.IsLit);
        Assert.Equal(0, frame.Progress);
        Assert.Contains("Paste an issue, or say it in a sentence.", window.Texts());
        Headless.Picture(window, "field");

        field.Focus();
        Headless.Settle();
        Assert.True(frame.IsLit);
        widget.Page.TaskText = "Add a greeting";
        Headless.Picture(window, "field-focused");

        // The button to send is an arrow; what it does is its name.
        var send = window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "StartButton");
        Assert.Equal("Consider it done", ToolTip.GetTip(send));
        Assert.Equal("Consider it done", AutomationProperties.GetName(send));
        Assert.True(send.IsEffectivelyEnabled);

        // Halfway round, in the opposite corner, as on its way while a run is set up.
        frame.Progress = 0.5;
        Headless.Picture(window, "field-turning");

        window.Close();
        await widget.StopAsync(default);
    });

    [Fact]
    public Task The_repository_of_a_run_is_chosen_in_a_menu_that_pops_up_from_the_field() => Headless.Run(async () =>
    {
        var other = Path.Combine(_root, "other");
        Directory.CreateDirectory(other);
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo, other] });
        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View, height: 420);
        var page = widget.Page;
        var picker = window.GetVisualDescendants().OfType<ToggleButton>().Single(button => button.Name == "RepositoryPicker");
        var menu = window.GetVisualDescendants().OfType<Popup>().Single(popup => popup.Name == "RepositoryMenu");

        // The field names where the run would work, and nothing more until it is asked.
        Assert.Equal("repo", page.Repository!.Name);
        Assert.Equal([true, false], page.Repositories.Select(choice => choice.IsChosen));
        Assert.Contains("repo", window.Texts());
        Assert.False(menu.IsOpen);

        picker.IsChecked = true;
        Headless.Settle();
        Assert.True(menu.IsOpen);
        var rows = menu.Child!.GetVisualDescendants().OfType<Button>().ToList();
        Assert.Equal(2, rows.Count);
        Assert.Contains(other, menu.Child!.Texts());
        Headless.Picture(TopLevel.GetTopLevel(menu.Child)!, "repository-menu");

        // A choice is taken at once, and the menu goes.
        rows[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Headless.Settle();
        Assert.Equal("other", page.Repository!.Name);
        Assert.Equal([false, true], page.Repositories.Select(choice => choice.IsChosen));
        Assert.False(picker.IsChecked);
        Assert.False(menu.IsOpen);

        window.Close();
        await widget.StopAsync(default);
    });

    private static readonly TimeSpan Frame = TimeSpan.FromSeconds(1.0 / 60);
    private static readonly TimeSpan Round = TimeSpan.FromSeconds(1.6);

    [Fact]
    public void The_light_of_a_glow_frame_gets_up_to_its_pace_gently()
    {
        var motion = GlowFrame.Motion.Still;
        var speeds = new List<double>();
        for (var frame = 0; frame < 60; frame++)
        {
            motion = GlowFrame.Step(motion, spinning: true, Frame, Round);
            speeds.Add(motion.Speed);
        }

        // It starts slowly, speeds up in small steps and then keeps the pace of once round in a round.
        Assert.True(speeds[0] < 0.05);
        Assert.All(speeds.Zip(speeds.Skip(1)), pair => Assert.InRange(pair.Second - pair.First, 0, 0.03));
        Assert.Equal(1 / Round.TotalSeconds, motion.Speed, precision: 6);
        var before = motion.Position;
        for (var frame = 0; frame < 96; frame++) motion = GlowFrame.Step(motion, spinning: true, Frame, Round);
        Assert.Equal(1, motion.Position - before, precision: 4);
    }

    [Theory]
    [InlineData(0.01)]
    [InlineData(0.3)]
    [InlineData(0.85)]
    [InlineData(2.5)]
    public void Once_the_spinning_ends_the_light_runs_on_into_its_corner_and_slows_down_there(double seconds)
    {
        var motion = GlowFrame.Motion.Still;
        for (var time = TimeSpan.Zero; time < TimeSpan.FromSeconds(seconds); time += Frame) motion = GlowFrame.Step(motion, spinning: true, Frame, Round);

        var positions = new List<double> { motion.Position };
        var speeds = new List<double> { motion.Speed };
        for (var frame = 0; frame < 600 && motion != GlowFrame.Motion.Still; frame++)
        {
            motion = GlowFrame.Step(motion, spinning: false, Frame, Round);
            positions.Add(motion.Position);
            speeds.Add(motion.Speed);
        }

        // It comes to rest in its corner within about a round, never runs back, and its speed
        // falls off in small steps rather than at once.
        Assert.Equal(GlowFrame.Motion.Still, motion);
        Assert.True(positions.Count * Frame < Round + GlowFrame.SpeedUp + GlowFrame.SlowDown);
        var moving = positions.Take(positions.Count - 1).ToList();
        Assert.All(moving.Zip(moving.Skip(1)), pair => Assert.True(pair.Second >= pair.First));
        var last = moving[^1];
        Assert.InRange(Math.Ceiling(last) - last, 0, 0.01);
        var slowing = speeds.Take(speeds.Count - 1).ToList();
        Assert.All(slowing.Zip(slowing.Skip(1)), pair => Assert.True(pair.First - pair.Second < 0.06));
    }

    [Fact]
    public void A_light_that_slows_down_picks_up_again_when_the_spinning_starts_again()
    {
        var motion = GlowFrame.Motion.Still;
        for (var frame = 0; frame < 60; frame++) motion = GlowFrame.Step(motion, spinning: true, Frame, Round);
        for (var frame = 0; frame < 70; frame++) motion = GlowFrame.Step(motion, spinning: false, Frame, Round);
        var slowed = motion.Speed;
        Assert.True(slowed < 1 / Round.TotalSeconds);

        motion = GlowFrame.Step(motion, spinning: true, Frame, Round);
        Assert.Null(motion.Rest);
        Assert.True(motion.Speed > slowed);
    }

    [Fact]
    public Task A_glow_frame_moves_its_light_while_it_spins_and_brings_it_back_round_when_it_stops() => Headless.Run(async () =>
    {
        var frame = new GlowFrame { Width = 400, Height = 120 };
        var window = Headless.Show(frame, 440, 160);

        frame.IsSpinning = true;
        Headless.Settle();
        await Task.Delay(300);
        Headless.Settle();
        Assert.NotEqual(0, frame.Progress);

        // It does not jump back: it runs on round the edge into its corner.
        frame.IsSpinning = false;
        Assert.NotEqual(0, frame.Progress);
        await Headless.Until(() => frame.Progress == 0, "the light back in its corner");
        window.Close();
    });

    private CidWidget Widget() => new(_overlay, _settings, _commands, _app, _store, _ => _agent);
}
