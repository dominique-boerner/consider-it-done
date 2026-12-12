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
    private readonly FakeOverlayState _overlay = new();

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

        // The stages are kept in view below the bar, which by itself only names what is not fine.
        Assert.Equal("Add a greeting", widget.StatusCard!.Title);
        Assert.Equal("Analysis: waits for you", widget.StatusCard.Lines[0].Text);
        Assert.Equal(5, widget.StatusCard.Lines.Count);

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
        await Headless.Until(() => widget.Page.Selected?.HasJournal == true, "the journal of the run");
        var run = widget.Page.Selected!;
        var texts = window.Texts();

        // The result: state, time and cost in the head, and one button, which leads to the pull request.
        Assert.Equal("Pull request open", run.StatusLabel);
        Assert.Equal("8m 45s", run.TotalDuration);
        Assert.Contains("$13.58", texts);
        Assert.Contains("Open pull request", window.ButtonWith("Open pull request").Content as string);
        Assert.Equal("#336", run.Stages[^1].Detail);

        // What needs a look is drawn up from the journal and stands above everything else of it.
        Assert.Equal("Needs a look · 2", run.AttentionHeading);
        Assert.True(texts.IndexOf("AbilityDetailsText changed", StringComparison.Ordinal) < texts.IndexOf("PULL REQUEST", StringComparison.Ordinal));

        // The pull request in its own first words, with what it closes and how large it is.
        Assert.Equal("The page of a plugin now shows what the row shows. It names what needs trust.", run.PrSummary);
        Assert.Equal("Closes #332  ·  1 commit d1ac1ae  ·  713 changed files", run.PrMeta);
        Assert.DoesNotContain("Nothing found.", texts.Replace("Round 1: nothing found.", ""));

        // The journal by stage, folded: the kinds are counted, the entries wait for a click.
        Assert.Equal(["Analysis", "Implementation", "Review"], run.Journal.Select(stage => stage.Stage));
        Assert.Equal(["1 question", "1 answer", "2 assumptions", "1 human"], run.Journal[0].Kinds.Select(kind => kind.Text));
        Assert.Contains("9 entries", texts);
        Assert.DoesNotContain("Three tests instead of one.", texts);
        Headless.Picture(window, "finished");

        run.Journal[1].Toggle.Execute(null);
        Headless.Settle();
        Assert.Contains("Three tests instead of one.", window.Texts());
        Headless.Picture(window, "finished-open");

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
        analysis.Activity = ["Grep PluginAbilities|PluginAbility", "Glob docs/plugins/**", "Looking for the contract"];
        _store.Save(state);

        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        await Headless.Until(() => widget.Page.Selected?.HasActivity == true, "the run at work");
        var run = widget.Page.Selected!;

        Assert.Equal("Analysis", run.StatusLabel);
        Assert.Equal("analysis", run.StatusText);
        Assert.True(run.Stages[0].IsCurrent);
        Assert.True(run.Stages[1].IsAhead);
        Assert.Equal([("Grep", "PluginAbilities|PluginAbility", false), ("Glob", "docs/plugins/**", false), ("", "Looking for the contract", true)],
            run.Activity.Select(row => (row.Tool, row.Subject, row.IsLatest)));
        Assert.Contains("ACTIVITY", window.Texts());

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
        Assert.Contains("To start runs here, name the repositories", window.Texts());

        window.Close();
        await widget.StopAsync(default);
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
        Assert.Equal(["Analyst", "Implementer", "Reviewer", "Reviewer, from the second round", "Implementer, after a review", "Reporter"],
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

    private CidWidget Widget() => new(_overlay, _settings, _commands, _app, _store, _ => _agent);
}
