using System.Globalization;
using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Styling;
using Avalonia.VisualTree;
using ConsiderItDone.Core;
using ConsiderItDone.Meerkat.ViewModels;
using ConsiderItDone.Meerkat.Views;
using Meerkat.Abstractions;
using Meerkat.Abstractions.Notes;
using Shape = Avalonia.Controls.Shapes.Shape;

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
    private readonly FakeGh _gh = new();
    private readonly FakeGlab _glab = new();

    public WidgetTests()
    {
        _repo = Path.Combine(_root, "repo");
        _store = new RunStore(Path.Combine(_root, "home"));
        TestRepository.CopyTo(_repo);
    }

    public void Dispose() => TestRepository.Delete(_root);

    [Fact]
    public Task A_run_started_on_the_page_is_answered_there_until_the_pull_request_is_written() => Headless.Run(async () =>
    {
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        var page = widget.Page;

        Assert.Null(widget.Status);
        // Nothing in view: the page asks what should be done, and without runs that is all it shows.
        Assert.True(page.IsComposing);
        Assert.Contains("What should be done?", window.Texts());
        Assert.False(window.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "RunList").IsEffectivelyVisible);

        page.TaskText = "Add a greeting";
        Assert.True(page.Start.CanExecute(null));
        page.Start.Execute(null);

        // Setting the run up takes a moment. Meanwhile the light runs round the field, and neither the task nor a second click can change what was sent.
        var frame = window.GetVisualDescendants().OfType<GlowFrame>().Single();
        Assert.True(page.IsStarting);
        Assert.True(frame.IsSpinning);
        Assert.False(page.Start.CanExecute(null));

        // The analyst asks; the status bar says that the run waits.
        await Headless.Until(() => page.Attention.Any(run => run.Prompt is QuestionsPrompt), "the question of the analyst");
        Assert.False(page.IsStarting);
        Assert.False(frame.IsSpinning);
        Assert.Equal(WidgetSeverity.Warning, widget.Status!.Severity);
        var alert = Assert.Single(widget.Alerts);
        Assert.Contains("A run waits for you: Add a greeting", alert.Title);
        Assert.True(alert.Prominent);

        // The stages are kept in view below the bar, which by itself only names what is not fine.
        Assert.Equal("Add a greeting", widget.StatusCard!.Title);
        Assert.Equal("Analysis: waits for you", widget.StatusCard.Lines[0].Text);
        Assert.Equal(5, widget.StatusCard.Lines.Count);

        // The run is not brought into view. The page still asks what should be done, the field is empty
        // for the next task, and its light runs on into its corner; the run is in the list, at the top
        // with its question.
        Assert.True(page.IsComposing);
        Assert.Null(page.Selected);
        Assert.Equal("", page.TaskText);
        await Headless.Until(() => frame.Progress == 0, "the light back in its corner");
        Assert.Contains("What should be done?", window.Texts());
        Assert.True(window.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "RunList").IsEffectivelyVisible);
        var row = Assert.Single(page.Attention);
        Assert.Equal(("Analyst", "Which greeting?"), (row.Speaker, row.Preview));
        Assert.Contains("Which greeting?", window.Texts());

        // A click on its row opens it. The run is what the page shows now, under the task as its name;
        // the field for a task is gone.
        row.Select.Execute(null);
        Headless.Settle();
        Assert.False(page.IsComposing);
        Assert.Same(row, page.Selected);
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
        Assert.Contains("Write greeting.txt with the word hello", window.Texts());

        // With the patterns it follows and the code that has outgrown its place, each under its header.
        Assert.Contains("PATTERNS IT FOLLOWS\nOne file per greeting, as README.md has it: it still fits.", window.Texts());
        Assert.Contains("CODE THAT HAS OUTGROWN ITS PLACE\nREADME.md lists every file: a task of its own afterwards.", window.Texts());
        Assert.Contains("DECISIONS\nOne file for the greeting, not a line in README.md.", window.Texts());
        Assert.Contains("ACCEPTANCE CRITERIA\nA1. When the run is done, then greeting.txt says hello.", window.Texts());
        Assert.Contains("THREATS\nT1. A greeting that runs a command, through the greeting, against the machine. Protection: written as data. Test: a hostile greeting runs nothing", window.Texts());
        Assert.Contains("ACCESSIBILITY\nW1. 4.1.2 Name, role, value: the greeting is read out by its text", window.Texts());
        Assert.Contains("HOT PATHS\nH1. Reading the greeting, on every tick", window.Texts());
        Assert.DoesNotContain("implementation", _agent.Calls);

        // The notes for the implementer are folded away, and open on a click.
        var plan = (PlanPrompt)page.Selected!.Prompt!;
        Assert.Equal("Details for the implementer · 2 notes, 1 file", plan.DetailsHeading);
        Assert.Contains("Details for the implementer · 2 notes, 1 file", window.Texts());
        Assert.DoesNotContain("File.WriteAllText", window.Texts());
        Headless.Picture(window, "plan");
        var toggle = window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "PlanDetailsToggle");
        toggle.Command!.Execute(null);
        Headless.Settle();
        Assert.True(window.GetVisualDescendants().OfType<Control>().Single(control => control.Name == "PlanDetailsText").IsEffectivelyVisible);
        Assert.Contains("Write greeting.txt in the root with File.WriteAllText.", window.Texts());
        Assert.Contains("No test: the file is data.", window.Texts());
        Assert.Contains("README.md: says where such files go", window.Texts());
        Headless.Picture(window, "plan-details");
        ((PlanPrompt)page.Selected!.Prompt!).Approve.Execute(null);

        // The pull request is written; nothing is pushed without a word.
        await Headless.Until(() => page.Selected?.Prompt is PublishPrompt, "the pull request", () => $"{page.Selected?.State.Status}: {page.Selected?.State.Error} after {string.Join(", ", _agent.Calls)}");
        Assert.Contains("The pull request is written", window.Texts());
        // What the review found stands in the conversation where it was found, folded to a line, with what became of it.
        Assert.Contains(page.Selected!.Conversation.Items.OfType<FindingsMessage>(), findings => findings.Rows.Any(row => row.Id == "R1-1"));

        // The conversation got there: the task first, then each agent in a bubble of its own, the
        // question of the analyst with the answer to it, and the plan as it was approved.
        var said = page.Selected.Conversation.Items;
        Assert.Equal("Add a greeting", Assert.IsType<YourMessage>(said[0]).Text);
        Assert.Contains(said.OfType<QuestionMessage>(), question => question.Question == "Which greeting?");
        Assert.Contains(said.OfType<YourMessage>(), message => message.Text == "hello");
        // What the user decided at a card stands out from what they wrote.
        Assert.Contains(said.OfType<DecisionMessage>(), decision => decision is { IsYours: true, Text: "Approved the plan.", Label: "DECISION" });
        Assert.DoesNotContain(said.OfType<YourMessage>(), message => message.Text == "Approved the plan.");
        Assert.Equal(["Analyst", "Implementer", "Reviewer", "Reviewer of failure paths", "Implementer", "Reporter"], said.OfType<AgentMessage>().Select(message => message.Name));
        Assert.Contains("The pull request is written: Add greeting", said.OfType<AgentMessage>().Last().Text);
        Assert.True(page.Selected.ShowsInput);
        Assert.Equal("Or ask for a change before anything is pushed …", page.Selected.Placeholder);
        Headless.Picture(window, "chat-publish");

        // The text that would be pushed is below the words of the reporter while the question for it stands,
        // to be read there and taken along as Markdown, title first, for a ticket or a message.
        var reporter = said.OfType<AgentMessage>().Last();
        await Headless.Until(() => reporter.HasAttachment, "the text of the pull request below the words of the reporter");
        // The folds below it stand as their summary lines, as GitHub shows them closed.
        const string none = "has no test (the implementer named no test, and gave no reason)";
        Assert.Equal(
            "# Add greeting\n\n## Changes\n\n- Adds a greeting.\n\n## Retest required\n\nNothing is left for a person to try.\n\n## Known issues\n\n"
            + $"- A1 {none}: When the run is done, then greeting.txt says hello.\n"
            + $"- T1 {none}: A greeting that runs a command\n"
            + $"- W1 {none}: 4.1.2 Name, role, value: the greeting is read out by its text\n"
            + $"- H1 {none}: Reading the greeting, on every tick\n\n"
            + "Acceptance criteria: 0 of 3 tested\n\nPerformance: 1 hot path, none counted by a test\n",
            reporter.AttachmentCopy);
        Assert.Contains("Adds a greeting.", window.Texts());
        Assert.Contains("Copy as Markdown", window.ButtonWith("Copy as Markdown").Content as string);
        ((PublishPrompt)page.Selected.Prompt!).KeepLocal.Execute(null);

        // The widget hears of the end a moment after the page does.
        await Headless.Until(() => page.Selected?.Kind == RunKind.Done && widget.Status is null, "the end of the run");
        Assert.Empty(widget.Alerts);
        Assert.Equal(["analysis", "analysis", "implementation", "review", "review-failures", "fix", "report"], _agent.Calls);

        // Nobody had the panel open when it ended, so the card says that it did, until somebody looks.
        Assert.Equal("Done: Add a greeting", widget.StatusCard!.Title);
        Assert.True(widget.StatusCard.Lines[0].IsDone);
        Assert.Equal("Done; nothing was pushed", widget.StatusCard.Lines[^1].Text);
        _overlay.IsPanelOpen = true;
        page.MarkSeen();
        Assert.Null(widget.StatusCard);

        // The conversation ends with how the run ended and what there is to do with it; asking for more is still open.
        Assert.True(page.Selected!.CanPublish);
        Assert.True(page.Selected.HasOutcome);
        Assert.Equal("Done", page.Selected.OutcomeTitle);
        Assert.Contains("kept local", page.Selected.OutcomeLine);
        Assert.DoesNotContain("Details & evidence", window.Texts());
        Assert.True(page.Selected.ShowsInput);
        Assert.Equal("Ask something or ask for a change …", page.Selected.Placeholder);
        Assert.Equal("", page.TaskText);
        AssertIconsFromTheFont(window);
        Headless.Picture(window, "done");

        // Back leads to the field for a task. The list holds the runs at work, so this one is behind the clock now.
        var done = page.Selected;
        done.NewRun.Execute(null);
        Headless.Settle();
        Assert.True(page.IsComposing);
        Assert.Contains("What should be done?", window.Texts());
        Assert.Same(done, Assert.Single(page.Earlier));
        Assert.False(page.ShowsList);
        Assert.True(page.ShowsEarlier);
        Assert.False(window.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "RunList").IsEffectivelyVisible);
        Assert.DoesNotContain(done.Heading, window.Texts());

        window.Close();
        await widget.StopAsync(default);
    });

    [Fact]
    public Task Images_attached_in_the_field_come_with_the_task_and_stand_with_it_in_the_conversation() => Headless.Run(async () =>
    {
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        var page = widget.Page;
        var mockup = Mockup("mockup.png", Colors.SteelBlue);
        var flow = Mockup("flow.png", Colors.IndianRed);
        var notes = Path.Combine(_root, "notes.txt");
        File.WriteAllText(notes, "Make it blue.\n");

        // The field has a button for them, next to the repository. An image comes as a chip below the
        // text; the same one twice is one, and what is no image is refused with a word why.
        Assert.True(window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "AttachButton").IsEffectivelyVisible);
        Assert.Equal("Attach images", AutomationProperties.GetName(window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "AttachButton")));
        page.TaskText = "Lay the settings out as in the mockup";
        page.Attach([mockup, flow, mockup]);
        Assert.Equal(["mockup.png", "flow.png"], page.Images.Select(image => image.Name));
        Assert.True(page.HasImages);
        page.Attach([notes]);
        Assert.Equal("'notes.txt' is not an image the agents can look at: PNG, JPEG, GIF or WebP.", page.StartMessage);
        Assert.Equal(2, page.Images.Count);
        Headless.Settle();
        Assert.Contains("flow.png", window.Texts());
        Assert.Contains("is not an image the agents can look at", window.Texts());
        Headless.Picture(window, "start-images");

        // The paperclip and the × of each chip are icons of the font, as every other icon of the page.
        AssertIconsFromTheFont(window);
        Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), text => text.Text == Icons.Attach && text.IsEffectivelyVisible);
        Assert.Equal(2, window.GetVisualDescendants().OfType<TextBlock>().Count(text => text.Text == Icons.Cross && text.IsEffectivelyVisible));

        // × takes one away again; a task still needs words of its own.
        page.Images[1].Remove.Execute(null);
        Assert.Equal(["mockup.png"], page.Images.Select(image => image.Name));
        page.Attach([flow]);
        Assert.Equal("", page.StartMessage);
        page.TaskText = "";
        Assert.False(page.Start.CanExecute(null));
        page.TaskText = "Lay the settings out as in the mockup";

        // Started, the run has both, and the field is empty for the next task.
        page.Start.Execute(null);
        await Headless.Until(() => page.Attention.Any(run => run.Prompt is QuestionsPrompt), "the question of the analyst");
        Assert.Empty(page.Images);
        Assert.False(page.HasImages);
        Assert.Equal("", page.TaskText);
        var run = Assert.Single(page.Runs);
        Assert.Equal(["mockup.png", "flow.png"], run.State.Attachments);
        var kept = new[] { "mockup.png", "flow.png" }.Select(name => Path.Combine(_store.AttachmentsDir(run.Id), name)).ToList();
        Assert.All(kept, path => Assert.True(File.Exists(path)));
        Assert.False(File.Exists(Path.Combine(run.State.WorktreePath, "mockup.png")));

        // What the user chose stays where it was.
        Assert.True(File.Exists(mockup));
        Assert.True(File.Exists(flow));

        // The conversation opens with the task and its images, small, each opened with a click.
        run.Select.Execute(null);
        await Headless.Until(() => page.Selected?.Conversation.Items.Count > 1, "the conversation");
        var task = Assert.IsType<YourMessage>(page.Selected!.Conversation.Items[0]);
        Assert.Equal(kept, task.Images.Select(image => image.Path));
        Assert.True(task.HasImages);

        // What the journal says of them comes before anybody spoke, and does not make the run look older than the chat.
        Assert.DoesNotContain(page.Selected.Conversation.Items.OfType<NoteMessage>(), note => note.Text.Contains("older than the chat"));
        Assert.Contains(
            page.Selected.Conversation.Items.OfType<GroupMessage>(),
            group => group.Items.Contains("The task came with 2 images: mockup.png, flow.png."));
        Headless.Settle();
        var thumbnails = window.GetVisualDescendants().OfType<Image>().Where(image => image.Name == "Thumbnail" && image.IsEffectivelyVisible).ToList();
        Assert.Equal(2, thumbnails.Count);
        Assert.All(thumbnails, thumbnail => Assert.NotNull(thumbnail.Source));
        Assert.All(thumbnails, thumbnail => Assert.InRange(thumbnail.Bounds.Height, 1, 160));
        Headless.Picture(window, "chat-images");
        thumbnails[0].FindAncestorOfType<Button>()!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(new Uri(kept[0]), Assert.Single(_commands.Opened));

        window.Close();
        await widget.StopAsync(default);
    });

    [Fact]
    public Task A_picture_pasted_into_the_field_comes_with_the_task_and_text_is_pasted_as_text() => Headless.Run(async () =>
    {
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        var widget = Widget();
        var page = widget.Page;

        // What an earlier session pasted and never sent is deleted when Meerkat starts.
        var stale = Path.Combine(page.PastedDir, "stale", "pasted.png");
        Directory.CreateDirectory(Path.GetDirectoryName(stale)!);
        File.WriteAllBytes(stale, [1, 2, 3]);
        await widget.StartAsync(default);
        Assert.False(Directory.Exists(Path.GetDirectoryName(stale)));

        var window = Headless.Show(widget.View);
        var clipboard = TopLevel.GetTopLevel(window)!.Clipboard!;
        var input = window.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "TaskInput");
        input.Focus();

        // A screenshot: no text, a picture. It is kept as a PNG of its own and attached.
        using var screenshot = new Bitmap(Mockup("screenshot.png", Colors.SteelBlue));
        await clipboard.SetBitmapAsync(screenshot);
        input.Paste();
        await Headless.Until(() => page.Images.Count == 1, "the pasted picture");
        var pasted = page.Images[0];
        Assert.Equal("pasted.png", pasted.Name);
        Assert.True(File.Exists(pasted.Path));
        Assert.Equal(page.PastedDir, Path.GetDirectoryName(Path.GetDirectoryName(pasted.Path)));
        Assert.Equal("", page.TaskText);

        // Text is pasted as text, and attaches nothing.
        await clipboard.SetTextAsync("Lay the settings out as in the screenshot");
        input.Paste();
        await Headless.Until(() => page.TaskText == "Lay the settings out as in the screenshot", "the pasted text");
        Assert.Same(pasted, Assert.Single(page.Images));

        // Taken away with ×, the picture is deleted: nothing else refers to it.
        pasted.Remove.Execute(null);
        Assert.Empty(page.Images);
        Assert.False(Directory.Exists(Path.GetDirectoryName(pasted.Path)));

        // Pasted again and sent, the run keeps a copy of its own, and the pasted one is deleted.
        await clipboard.SetBitmapAsync(screenshot);
        input.Paste();
        await Headless.Until(() => page.Images.Count == 1, "the picture pasted again");
        var again = page.Images[0];
        Assert.NotEqual(pasted.Path, again.Path);
        page.Start.Execute(null);
        await Headless.Until(() => page.Runs.Count == 1 && page.Images.Count == 0, "the run with the pasted picture");
        var run = Assert.Single(page.Runs);
        Assert.Equal(["pasted.png"], run.State.Attachments);
        Assert.True(File.Exists(Path.Combine(_store.AttachmentsDir(run.Id), "pasted.png")));
        Assert.Empty(Directory.GetDirectories(page.PastedDir));

        await Headless.Until(() => page.Attention.Any(r => r.Prompt is QuestionsPrompt), "the question of the analyst");
        window.Close();
        await widget.StopAsync(default);
    });

    [Fact]
    public Task Images_dropped_on_the_field_come_with_the_task() => Headless.Run(async () =>
    {
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        var input = window.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "TaskInput");
        var mockup = Mockup("mockup.png", Colors.SteelBlue);
        var notes = Path.Combine(_root, "notes.txt");
        File.WriteAllText(notes, "Make it blue.\n");

        // Files are taken where they are dropped on the field, the text box included; text is left to the text box.
        var storage = TopLevel.GetTopLevel(window)!.StorageProvider;
        var files = new DataTransfer();
        files.Add(DataTransferItem.CreateFile((await storage.TryGetFileFromPathAsync(new Uri(mockup)))!));
        files.Add(DataTransferItem.CreateFile((await storage.TryGetFileFromPathAsync(new Uri(notes)))!));
        var over = new DragEventArgs(DragDrop.DragOverEvent, files, input, new Point(10, 10), KeyModifiers.None);
        input.RaiseEvent(over);
        Assert.Equal(DragDropEffects.Copy, over.DragEffects);
        var text = new DataTransfer();
        text.Add(DataTransferItem.CreateText("hello"));
        var overWithText = new DragEventArgs(DragDrop.DragOverEvent, text, input, new Point(10, 10), KeyModifiers.None);
        input.RaiseEvent(overWithText);
        Assert.False(overWithText.Handled);

        input.RaiseEvent(new DragEventArgs(DragDrop.DropEvent, files, input, new Point(10, 10), KeyModifiers.None));
        Assert.Equal(["mockup.png"], widget.Page.Images.Select(image => image.Name));
        Assert.Equal(mockup, widget.Page.Images[0].Path);
        Assert.Equal("'notes.txt' is not an image the agents can look at: PNG, JPEG, GIF or WebP.", widget.Page.StartMessage);

        window.Close();
        await widget.StopAsync(default);
    });

    [Fact]
    public Task A_run_that_is_tried_again_takes_its_images_along_and_one_for_what_it_left_open_does_not() => Headless.Run(async () =>
    {
        // A run with an image, started at a terminal, that failed and left a point open.
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        var mockup = Mockup("mockup.png", Colors.SteelBlue);
        var broken = Path.Combine(_root, "broken.png");
        File.WriteAllText(broken, "not a picture");
        var gone = Mockup("gone.png", Colors.Gold);
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Lay the settings out as in the mockup", default, attachments: [mockup, gone, broken]);

        // One was deleted from the folder of the run since: it is shown nowhere, and does not keep the run from being tried again.
        File.Delete(Path.Combine(_store.AttachmentsDir(state.Id), "gone.png"));
        state.Status = RunStatus.Failed;
        state.Error = "The implementer changed nothing.";
        state.Stage(StageId.Analysis).Status = StageStatus.Done;
        state.Stage(StageId.Analysis).Round = 1;
        state.Stage(StageId.Implementation).Status = StageStatus.Failed;
        state.Stage(StageId.Implementation).Round = 1;
        _store.Save(state);
        _store.AppendJournal(state.Id, new JournalEntry { Stage = StageId.Implementation, Kind = JournalKind.Open, Text = "Add a farewell", Time = DateTimeOffset.UtcNow });

        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        var failed = await Open(widget.Page, run => run.Id == state.Id, "the failed run");
        await Headless.Until(() => failed.Conversation.Items.Count > 1, "the conversation of the run");

        // Its images stand with its task as for a run started here; one that cannot be shown by its name.
        var task = Assert.IsType<YourMessage>(failed.Conversation.Items[0]);
        Assert.Equal(["mockup.png", "broken.png"], task.Images.Select(image => image.Name));
        Headless.Settle();
        Assert.Contains("broken.png", window.Texts());
        Assert.DoesNotContain("mockup.png", window.Texts());
        Assert.DoesNotContain("gone.png", window.Texts());

        // Retry: the same task, with the same images.
        failed.Retry.Execute(null);
        await Headless.Until(() => widget.Page.Runs.Count == 2 && !widget.Page.IsStarting, "the run started again", () => failed.PublishError);
        var again = Assert.Single(widget.Page.Runs, run => run != failed);
        Assert.Equal(["mockup.png", "broken.png"], again.State.Attachments);
        Assert.Equal(File.ReadAllBytes(mockup), File.ReadAllBytes(Path.Combine(_store.AttachmentsDir(again.Id), "mockup.png")));

        // A run for what it left open is a task of its own, without them.
        await Open(widget.Page, run => run == failed, "the failed run");
        failed.LeftOpen[0].Act.Execute(null);
        await Headless.Until(() => widget.Page.Runs.Count == 3 && !widget.Page.IsStarting, "the run for what was left open", () => failed.PublishError);
        var open = Assert.Single(widget.Page.Runs, run => run.Task == "Add a farewell");
        Assert.Empty(open.State.Attachments);

        window.Close();
        await widget.StopAsync(default);
    });

    [Fact]
    public Task A_note_becomes_the_task_of_a_run_in_a_repository_of_the_settings() => Headless.Run(async () =>
    {
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        var earlier = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Docs: name the settings", default);
        earlier.Status = RunStatus.Done;
        _store.Save(earlier);
        var widget = Widget();
        await widget.StartAsync(default);

        var entry = Assert.Single(_app.Menu);
        Assert.Equal("Consider it done in repo", entry.Label);

        // A run that ended earlier is in view when the note is sent.
        await Headless.Until(() => widget.Page.Earlier.Count == 1, "the run on disk");
        var before = widget.Page.Earlier[0];
        before.Select.Execute(null);
        Assert.Equal(earlier.Id, widget.Page.Selected!.Id);

        var note = Path.Combine(_root, "note.md");
        File.WriteAllText(note, "Write a file that greets.");
        var result = await entry.Run(new NoteContext("Greeting", "", note), default);

        // The widget opens on the list, where the run is at work among the others; neither the run in
        // view before nor the new one is brought into view.
        Assert.True(result.Succeeded, result.Detail);
        Assert.Equal([CidWidget.WidgetId], _commands.Shown);
        Assert.True(widget.Page.IsComposing);
        Assert.Null(widget.Page.Selected);
        var run = Assert.Single(widget.Page.Runs, other => other.Id != earlier.Id);
        Assert.StartsWith("# Greeting", run.Task);
        Assert.Contains("Write a file that greets.", run.Task);
        Assert.Contains(run, widget.Page.Attention.Concat(widget.Page.Working));

        // The same where Meerkat runs the menu off the UI thread.
        before.Select.Execute(null);
        Assert.Same(before, widget.Page.Selected);
        var farewell = Path.Combine(_root, "farewell.md");
        File.WriteAllText(farewell, "Write a file that says goodbye.");
        result = await Task.Run(() => entry.Run(new NoteContext("Farewell", "", farewell), default));
        Assert.True(result.Succeeded, result.Detail);
        Assert.Equal([CidWidget.WidgetId, CidWidget.WidgetId], _commands.Shown);
        Assert.Null(widget.Page.Selected);
        var next = Assert.Single(widget.Page.Runs, other => other.Task.StartsWith("# Farewell", StringComparison.Ordinal));
        Assert.Contains(next, widget.Page.Attention.Concat(widget.Page.Working));

        // Ending Meerkat interrupts the runs: they are worked here, and taken up again from the page.
        await widget.StopAsync(default);
        await Headless.Until(() => _store.Load(run.Id)?.Status == RunStatus.Interrupted && _store.Load(next.Id)?.Status == RunStatus.Interrupted, "the runs to be interrupted");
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
        await Headless.Until(() => widget.Page.Earlier.Count == 1, "the run on disk");
        widget.Page.Earlier[0].Select.Execute(null);
        await Headless.Until(() => widget.Page.Selected?.Conversation.Items.Count > 1, "the conversation of the run");
        var run = widget.Page.Selected!;

        // Six stages, the new one between the implementation and the review. Its caption counts the
        // faults the tests missed, and while one is left it stands out instead of being checked off.
        Assert.Equal(["Analysis", "Implementation", "Mutation", "Review", "Report", "PR"], run.Stages.Select(stage => stage.Name));
        Assert.Equal("Mutation · 1/6", run.Stages[2].Caption);
        Assert.Equal("1 of 6 not noticed, estimated", run.Stages[2].Detail);
        Assert.True(run.Stages[2].IsWarned);
        Assert.Equal(StageMark.Flask, run.Stages[2].Mark);
        Assert.Equal(StageMark.Dash, run.Stages[^1].Mark);

        // The line at the head names the stages, with what each found.
        Assert.Equal(["Analysis", "Implementation", "Mutation", "Review", "Report", "PR"], run.Line.Select(stage => stage!.Name));
        Assert.Contains("Mutation · 1/6", window.Texts());

        // The fault the tests missed is among what mutation testing found, marked with what the implementer did.
        var faults = Assert.Single(run.Conversation.Items.OfType<FindingsMessage>());
        Assert.Equal("Mutation testing · 1 fault the tests did not notice · 1 fixed", faults.Heading);
        Assert.Equal(("M4", "fixed", "Added a test with two downloads."), (faults.Rows[0].Id, faults.Rows[0].Outcome, faults.Rows[0].Note));
        // Folded to its line, its chevron points at it; open, it points down into what was found.
        Assert.Equal(Icons.ChevronRight, faults.Arrow);
        faults.Toggle.Execute(null);
        Headless.Settle();
        Assert.Equal(Icons.ChevronDown, faults.Arrow);
        Assert.Contains("Added a test with two downloads.", window.Texts());
        faults.Toggle.Execute(null);
        Headless.Settle();
        Assert.Equal(Icons.ChevronRight, faults.Arrow);
        Headless.Picture(window, "finished-mutation");

        // Once the fault was tried again and the tests notice it, nothing is left to look at there.
        state.Stage(StageId.Mutation).Detail = "1 of 6 not noticed, estimated; tried again: 1 of 1 noticed now";
        _store.Save(state);
        Entry(StageId.Mutation, JournalKind.Note, "Tried again after the implementer's fix: the tests notice it now.", "M4");
        await Headless.Until(() => run.Stages[2].IsGood, "the result of the second try");
        Assert.Equal("Mutation · 1/6", run.Stages[2].Caption);
        Assert.Equal(StageMark.Check, run.Stages[2].Mark);
        await widget.StopAsync(default);
    });

    [Fact]
    public void What_the_review_of_the_fixes_after_the_review_left_for_the_pull_request_stands_out_with_its_count()
    {
        // As the pipeline ends the review where its last round, of the fixes after it, left minor findings.
        var review = new StageRow(StageId.Review);
        review.Update(new StageState { Id = StageId.Review, Status = StageStatus.Done, Round = 2, Detail = "1 minor finding in the fixes after the review, for the pull request" }, frozen: false);
        Assert.Equal(("Review ×2 · 1", StageMark.Bubble, true), (review.Caption, review.Mark, review.IsNoted));

        // Where it left nothing, the stage is checked off.
        review.Update(new StageState { Id = StageId.Review, Status = StageStatus.Done, Round = 2, Detail = "no findings in the fixes after the review" }, frozen: false);
        Assert.Equal(("Review ×2", StageMark.Check, true), (review.Caption, review.Mark, review.IsGood));
    }

    [Fact]
    public Task A_finished_run_tells_its_history_as_a_conversation_with_its_decisions_standing_out() => Headless.Run(async () =>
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
        Entry(StageId.Implementation, JournalKind.Human, "Allowed the implementation agent to change the files of the worktree without asking, for the rest of the run.");
        Entry(StageId.Implementation, JournalKind.Human, "Did not allow the implementation agent to use Bash: Run the tests. Said why: Not on this machine.");
        Entry(StageId.Implementation, JournalKind.Decision, "Three tests instead of one.");
        Entry(StageId.Implementation, JournalKind.Deviation, "`AbilityDetailsText` changed, which the plan did not foresee.");
        Entry(StageId.Implementation, JournalKind.Open, "Whether another pull request is open could not be looked up.");
        Entry(StageId.Review, JournalKind.Human, "Allowed another review round.");
        Entry(StageId.Review, JournalKind.Note, "Round 1: nothing found.");

        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View, height: 1000);
        // What ended before is not brought up by itself, nor is it in the list, which holds the runs
        // at work: it waits behind the clock next to the heading, with what came of it as its last word.
        await Headless.Until(() => widget.Page.Earlier.Count == 1, "the run on disk");
        Assert.True(widget.Page.IsComposing);
        Assert.False(widget.Page.ShowsList);
        Assert.Empty(widget.Page.Attention);
        Assert.Empty(widget.Page.Working);
        var row = widget.Page.Earlier[0];
        Assert.Equal(("Done", "PR #336 open · 713 files", StageMark.Check), (row.Speaker, row.Preview, row.RowMark));
        Assert.DoesNotContain("Plugins: the page of a plugin names what it can do", window.Texts());
        var history = window.GetVisualDescendants().OfType<ToggleButton>().Single(button => button.Name == "HistoryButton");
        var menu = window.GetVisualDescendants().OfType<Popup>().Single(popup => popup.Name == "EarlierMenu");
        history.IsChecked = true;
        Headless.Settle();
        Assert.True(widget.Page.IsEarlierOpen);
        Assert.Contains("Plugins: the page of a plugin names what it can do", menu.Child!.Texts());
        Assert.Contains("PR #336 open · 713 files", menu.Child!.Texts());
        AssertIconsFromTheFont(window);
        AssertIconsFromTheFont(menu.Child!);
        Headless.Picture(window, "start");

        // A run chosen there comes into view, and the menu goes.
        row.Select.Execute(null);
        Assert.False(widget.Page.IsEarlierOpen);
        Assert.False(menu.IsOpen);
        await Headless.Until(() => widget.Page.Selected?.Conversation.Items.Count > 1, "the conversation of the run");
        var run = widget.Page.Selected!;
        var texts = window.Texts();
        Assert.False(widget.Page.IsComposing);
        Assert.False(window.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "RunList").IsEffectivelyVisible);

        // The head: how it stands, with time and cost, and the way to the pull request; back is the
        // way to a new task.
        Assert.Equal("Pull request open", run.StatusLabel);
        Assert.Equal("8m 45s", run.TotalDuration);
        Assert.Contains("$13.58", texts);
        Assert.Equal("Done · PR #336", run.Chip);
        Assert.True(run.IsPrOpen);
        Assert.Contains("Open PR", texts);
        Assert.DoesNotContain("Push and open pull request", texts);
        Assert.DoesNotContain("New run", texts);
        Assert.True(window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "Back").IsEffectivelyVisible);
        Assert.False(run.CanRetry);

        // A run older than the chat: what its journal holds of the conversation, and that the rest was not kept.
        Assert.Contains("This run is older than the chat", texts);
        Assert.Contains("Which page?", texts);
        Assert.Contains("The page of the plugin.", texts);

        // Its last card says how it ended and what came of it, in a line, and what is left to do,
        // each point a round of its own away: the run is done and takes one.
        Assert.Contains("PR #336 open · 713 files · 1 deviation · 1 left open", run.OutcomeLine);
        Assert.Contains("Review: no findings; pull request #336 is open.", texts);
        Assert.Equal("LEFT OPEN · 1 FOLLOW-UP", run.LeftOpenHeading);
        Assert.Equal("Whether another pull request is open could not be looked up.", run.LeftOpen[0].Text);
        Assert.Equal("Do it", run.OpenActLabel);
        Assert.DoesNotContain("Details & evidence", texts);
        AssertIconsFromTheFont(window);
        Headless.Picture(window, "finished-chat");

        // The journal is in the conversation, where it happened: the decisions of the user and of the
        // agents stand out, where the implementer left the plan among them; assumptions are folded to a line.
        var items = run.Conversation.Items;
        var decisions = items.OfType<DecisionMessage>().ToList();
        Assert.Equal(
            [
                ("DECISION", "Plan approved.", true),
                ("DECISION", "Allowed another review round.", true),
                ("DECISION", "Three tests instead of one.", false),
                ("DEVIATION FROM THE PLAN", "`AbilityDetailsText` changed, which the plan did not foresee.", false),
            ],
            decisions.Select(decision => (decision.Label, decision.Text, decision.IsYours)));
        Assert.Equal("Implementer", decisions[2].Who);
        // A step the user allowed an agent or refused it is none of them, in a run written before it
        // was told apart as well; another review round still is one.
        Assert.Equal(
            [
                "Allowed the implementation agent to change the files of the worktree without asking, for the rest of the run.",
                "Did not allow the implementation agent to use Bash: Run the tests. Said why: Not on this machine.",
            ],
            items.OfType<NoteMessage>().Select(note => note.Text).Where(text => text.Contains("agent to")));
        Assert.Contains("Three tests instead of one.", texts);
        Assert.Contains("AbilityDetailsText changed, which the plan did not foresee.", texts);
        var assumptions = Assert.Single(items.OfType<GroupMessage>(), group => group.Kind == JournalKind.Assumption);
        Assert.Equal("2 assumptions of the analyst", assumptions.Heading);
        Assert.DoesNotContain("The row stays as it is.", texts);
        // Its chevron points at the line while it is folded and down into it while it is open.
        Assert.Equal(Icons.ChevronRight, assumptions.Arrow);
        assumptions.Toggle.Execute(null);
        Headless.Settle();
        Assert.Equal(Icons.ChevronDown, assumptions.Arrow);
        Assert.Contains("The row stays as it is.", window.Texts());
        assumptions.Toggle.Execute(null);
        Headless.Settle();
        Assert.Equal(Icons.ChevronRight, assumptions.Arrow);
        Assert.Contains(items.OfType<GroupMessage>(), group => group is { Kind: JournalKind.Note, Heading: "1 note of the reviewer" });

        // The filters narrow it: to the decisions alone, without the last card; to what is left open,
        // which is the last card alone; and back to all of it.
        Assert.Equal(("Decisions · 4", "Open · 1 follow-up"), (run.DecisionsLabel, run.OpenLabel));
        Assert.True(run.HasFilters);
        run.ShowDecisions.Execute(null);
        Headless.Settle();
        texts = window.Texts();
        Assert.True(run.IsDecisionsChosen);
        Assert.Contains("Three tests instead of one.", texts);
        Assert.DoesNotContain("Which page?", texts);
        Assert.False(run.ShowsOutcome);
        Headless.Picture(window, "finished-decisions");
        run.ShowOpen.Execute(null);
        Headless.Settle();
        texts = window.Texts();
        Assert.DoesNotContain("Three tests instead of one.", texts);
        Assert.Contains("Whether another pull request is open could not be looked up.", texts);
        run.ShowAll.Execute(null);
        Headless.Settle();
        Assert.Contains("Which page?", window.Texts());

        // The text of the pull request is below the words of the reporter; this run is older than the
        // chat and has none, so it is not shown at all.
        Assert.DoesNotContain(items.OfType<AgentMessage>(), message => message.HasAttachment);

        // Back to the field for a task, with this run behind the clock again.
        run.NewRun.Execute(null);
        Assert.True(widget.Page.IsComposing);
        Assert.Same(run, Assert.Single(widget.Page.Earlier));
        Assert.True(widget.Page.ShowsEarlier);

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

        // It is not brought into view by itself: the list names it, with what its agent does right
        // now in the color of that agent, and how long the run has been at it.
        await Headless.Until(() => widget.Page.Working.Count == 1, "the run at work in the list");
        var row = widget.Page.Working[0];
        Assert.True(widget.Page.IsComposing);
        Assert.Equal(("Analyst", "Looking for the contract", StageMark.Search), (row.Speaker, row.Preview, row.RowMark));
        Assert.True(row.RowIsAnalyst);
        Assert.Equal("3s", row.Elapsed);
        Assert.False(row.NeedsYou);
        Assert.Empty(widget.Page.Attention);
        Assert.False(widget.Page.ShowsWorkingHeading);
        Assert.False(widget.Page.ShowsEarlier);
        Assert.Contains("Looking for the contract", window.Texts());
        // Its icons are glyphs of the font of the plugin: nothing on the page is drawn by hand.
        AssertIconsFromTheFont(window);
        Headless.Picture(window, "list-running");

        // The search narrows the list to what it finds.
        widget.Page.Query = "plugin";
        Assert.Same(row, Assert.Single(widget.Page.Working));
        widget.Page.Query = "greeting";
        Headless.Settle();
        Assert.Empty(widget.Page.Working);
        Assert.True(widget.Page.HasNoMatch);
        Assert.Contains("No run matches.", window.Texts());
        widget.Page.Query = "";
        Assert.False(widget.Page.HasNoMatch);

        row.Select.Execute(null);
        await Headless.Until(() => widget.Page.Selected?.HasActivity == true, "the run at work");
        var run = widget.Page.Selected!;

        Assert.Equal("Analysis", run.StatusLabel);
        Assert.Equal("analysis", run.StatusText);
        Assert.StartsWith("Analysis", run.Chip);
        Assert.True(run.Stages[0].IsRunning);
        Assert.Equal(StageMark.None, run.Stages[0].Mark);

        // Runs work side by side: back leads to the list and the field for a task while this one works,
        // and it stays there when the runs are read again.
        Assert.True(window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "Back").IsEffectivelyVisible);
        widget.Page.NewRun();
        widget.Page.Apply(PageViewModel.Read(_store));
        Headless.Settle();
        Assert.True(widget.Page.IsComposing);
        Assert.Null(widget.Page.Selected);
        run.Select.Execute(null);
        Headless.Settle();
        Assert.Same(run, widget.Page.Selected);
        Assert.True(run.Stages[0].IsCurrent);
        Assert.True(run.Stages[1].IsAhead);
        Assert.Equal((StageMark.Search, StageMark.None), (run.Stages[0].LineMark, run.Stages[1].LineMark));
        Assert.Equal([("Grep", "PluginAbilities|PluginAbility", false), ("Glob", "docs/plugins/**", false), ("", "Looking for the contract", true)],
            run.Activity.Skip(1).Select(row => (row.Tool, row.Subject, row.IsLatest)));

        // A sentence of the agent is no call: it heads those that follow.
        Assert.Equal([true, false, false, true], run.Activity.Select(row => row.IsSaid));

        // In the conversation the agent at work has a bubble that says what it does right now.
        var working = Assert.Single(run.Conversation.Items.OfType<AgentMessage>());
        Assert.Equal(("Analyst", true, "Looking for the contract"), (working.Name, working.IsWorking, working.Step));
        Assert.Contains("Looking for the contract", window.Texts());
        // Next to it turns the spinner, a glyph of the font of the plugin.
        var spinner = window.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Name == "Spinner");
        Assert.True(spinner.IsEffectivelyVisible);
        Assert.Equal(Icons.Spinner, spinner.Text);
        Assert.Equal(Glyphs.Font, spinner.FontFamily);

        // Not worked here, so there is nothing to abort or to say from here.
        Assert.False(run.ShowsAbort);
        Assert.False(run.ShowsInput);
        AssertIconsFromTheFont(window);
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

        // It waits: at the top of the list, with what it waits for, where, and how many answers.
        var run = Assert.Single(widget.Page.Attention);
        Assert.True(widget.Page.IsComposing);
        Assert.Equal(("Analyst", "2 questions for you · in its terminal", 2), (run.Speaker, run.Preview, run.Badge));
        Assert.True(run.RowAsks);
        run.Select.Execute(null);
        Headless.Settle();

        Assert.False(run.IsHosted);
        Assert.False(run.CanAbort);
        Assert.Null(run.Prompt);
        Assert.Contains("Waits for you in the terminal it was started in: 2 questions for you", window.Texts());
        Assert.Contains("(in the terminal it was started in)", Assert.Single(widget.Alerts).Detail);
        Assert.Equal("Waits for you · Analysis", run.Chip);
        // The dot of its state is in the color of waiting, not in the accent of a run at work.
        var dot = window.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "State")
            .GetVisualDescendants().OfType<TextBlock>().Single(text => text.Classes.Contains("dot"));
        Assert.True(dot.IsEffectivelyVisible);
        Assert.Equal(Icons.Dot, dot.Text);
        Assert.True(dot.TryFindResource("Cid.WarningText", dot.ActualThemeVariant, out var warning));
        Assert.Same(warning, dot.Foreground);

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
        _store.AppendJournal(state.Id, new JournalEntry { Stage = StageId.Implementation, Kind = JournalKind.Open, Text = "Add a farewell", Time = DateTimeOffset.UtcNow });

        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);

        // A run that failed is behind the clock, with the runs that ended, and says why it stopped and
        // what it left open.
        await Headless.Until(() => widget.Page.Earlier.Count == 1, "the run on disk");
        Assert.False(widget.Page.ShowsList);
        var row = widget.Page.Earlier[0];
        Assert.Equal(("Failed", "The implementer changed nothing. · Resume tries it again · 1 follow-up open", StageMark.Alert), (row.Speaker, row.Preview, row.RowMark));
        Assert.False(row.NeedsYou);
        Assert.False(row.HasBadge);
        // Behind the clock it has a cross in front of it, as a run that failed.
        Assert.Equal(Icons.Cross, row.Icon);
        row.Select.Execute(null);
        await Headless.Until(() => widget.Page.Selected?.Conversation.Items.Count > 1, "the conversation of the run");
        var failed = widget.Page.Selected!;

        // Why it stopped stands out, and nothing more can be asked of it: it is taken up again where it
        // failed, or started again.
        Assert.Equal("failed", failed.Chip);
        Assert.True(failed.HasError);
        Assert.Contains("The implementer changed nothing. Resume tries the implementation again.", window.Texts());
        Assert.Equal("Failed", failed.OutcomeTitle);
        Assert.False(failed.ShowsInput);
        Assert.True(failed.CanResume);
        Assert.False(failed.CanAbort);
        Assert.True(window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "ResumeButton").IsEffectivelyVisible);
        Assert.True(window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "RetryButton").IsEffectivelyVisible);
        Assert.Equal(2, window.GetVisualDescendants().OfType<Button>().Count(button => button.IsEffectivelyVisible && button.Content as string == "Resume"));
        AssertIconsFromTheFont(window);
        Headless.Picture(window, "failed");

        // How it got there is in the conversation: the plan approved as a decision, and what the
        // implementer wrote down folded to a line. The line of stages shows where it stopped.
        Assert.Equal((StageMark.Check, StageMark.Cross), (failed.Stages[0].Mark, failed.Stages[1].Mark));
        Assert.True(failed.Stages[1].IsFailed);
        Assert.Contains(failed.Conversation.Items.OfType<DecisionMessage>(), decision => decision is { IsYours: true, Text: "Plan approved." });
        var notes = Assert.Single(failed.Conversation.Items.OfType<GroupMessage>());
        Assert.Equal("1 note of the implementer", notes.Heading);
        Assert.DoesNotContain("Nothing to change was found.", window.Texts());
        notes.Toggle.Execute(null);
        Headless.Settle();
        Assert.Contains("Nothing to change was found.", window.Texts());

        // What it left open is on its last card, and since it got nowhere, each point starts a run of its own.
        Assert.Equal("LEFT OPEN · 1 FOLLOW-UP", failed.LeftOpenHeading);
        Assert.Equal("Start a run", failed.OpenActLabel);
        Assert.Contains("Add a farewell", window.Texts());
        Headless.Picture(window, "failed-details");

        // "Retry" starts the same task again, in the same repository. Once that run is set up, the page
        // goes back to the list, where it is at work; it is not brought into view. A second click while
        // it is being set up starts no second one.
        Assert.True(failed.CanRetry);
        failed.Retry.Execute(null);
        failed.Retry.Execute(null);
        await Headless.Until(() => widget.Page.IsComposing && !widget.Page.IsStarting, "the list with the new run", () => failed.PublishError);
        Assert.Null(widget.Page.Selected);
        Assert.Equal(2, widget.Page.Runs.Count);
        var first = Assert.Single(widget.Page.Runs, run => run != failed);
        Assert.True(first.IsActive);
        Assert.Equal(failed.Task, first.Task);
        Assert.Contains(first, widget.Page.Attention.Concat(widget.Page.Working));

        // A second run, started for what the failed one left open, works beside it: from the failed run
        // in view, the page goes back to the list again, where both are.
        await Open(widget.Page, run => run == failed, "the failed run");
        failed.LeftOpen[0].Act.Execute(null);
        await Headless.Until(() => widget.Page.IsComposing && !widget.Page.IsStarting, "the list with the run for what was left open", () => failed.PublishError);
        Assert.Null(widget.Page.Selected);
        Assert.Equal(3, widget.Page.Runs.Count);
        var second = Assert.Single(widget.Page.Runs, run => run.Task == "Add a farewell");
        Assert.True(second.IsActive);

        // Each is opened from its row. What the other asks is named above the one in view, and it can be turned to.
        await Open(widget.Page, run => run == first, "the run started again");
        await Headless.Until(() => widget.Page.Others.Count == 1, "the other run to be named");
        Assert.Same(second, widget.Page.Others[0]);
        Headless.Settle();
        Assert.Contains("Also:", window.Texts());
        Headless.Picture(window, "two-runs");
        widget.Page.Others[0].Select.Execute(null);
        await Headless.Until(() => widget.Page.Others.Count == 1, "the first run to wait");
        Assert.Same(second, widget.Page.Selected);
        Assert.Same(first, Assert.Single(widget.Page.Others));

        // Whoever turns to another run while a run is set up stays with it once that is done.
        await Open(widget.Page, run => run == failed, "the failed run");
        failed.Retry.Execute(null);
        second.Select.Execute(null);
        await Headless.Until(() => widget.Page.Runs.Count == 4 && !widget.Page.IsStarting, "the run started once more", () => failed.PublishError);
        Assert.Same(second, widget.Page.Selected);

        // A start that fails leaves the run in view, which says why.
        File.WriteAllText(Path.Combine(_repo, ".cid.json"), "{ not json");
        await Open(widget.Page, run => run == failed, "the failed run");
        failed.Retry.Execute(null);
        await Headless.Until(() => failed.PublishError.Length > 0 && !widget.Page.IsStarting, "the start to fail");
        Assert.Same(failed, widget.Page.Selected);
        Assert.Equal(4, widget.Page.Runs.Count);
        Assert.Contains("is not valid JSON", failed.PublishError);
        Assert.Contains("is not valid JSON", window.Texts());

        window.Close();
        await widget.StopAsync(default);
    });

    [Fact]
    public Task A_run_that_waits_for_the_usage_limit_does_not_call_for_the_user_is_taken_up_by_itself_after_Meerkat_ended_and_goes_on_with_Continue_now() => Headless.Run(async () =>
    {
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        var until = DateTimeOffset.Now.AddHours(2);
        _agent.LimitUntil = until;
        var widget = Widget();
        await widget.StartAsync(default);
        var page = widget.Page;
        page.TaskText = "Add a greeting";
        page.Start.Execute(null);
        var run = await Open(page, started => started.Prompt is QuestionsPrompt, "the question of the analyst");
        ((QuestionsPrompt)run.Prompt!).Submit.Execute(null);
        await Headless.Until(() => run.Prompt is PlanPrompt, "the plan");
        ((PlanPrompt)run.Prompt!).Approve.Execute(null);
        // The page shows it once it has read the state again: what it shows is waited for, not the state behind it.
        await Headless.Until(() => run.StatusLabel == "Waiting for the usage limit", "the run to wait for the usage limit", () => $"{run.State.Status}: {run.State.Error}");

        // It waits, and goes on by itself: it is at work, and does not call for the user.
        var goesOn = Texts.At(until.AddMinutes(1), DateTimeOffset.Now);
        Assert.Equal(RunKind.Running, run.Kind);
        Assert.False(run.NeedsYou);
        Assert.Contains(run, page.Working);
        Assert.DoesNotContain(run, page.Attention);
        Assert.Equal("Waiting for the usage limit", run.StatusLabel);
        Assert.Equal($"Waiting for the usage limit · goes on at {goesOn}", run.Preview);
        Assert.True(run.CanContinueNow);
        Assert.Equal(["analysis", "analysis", "implementation"], _agent.Calls);
        Assert.Single(_store.ReadChat(run.Id), entry => entry.Text.Contains("Goes on by itself"));

        // Meerkat ends while it waits. Started again, it takes the run up by itself, and the run waits on.
        await widget.StopAsync(default);
        await Headless.Until(() => _store.Load(run.Id) is { Status: RunStatus.Interrupted, Limit: not null }, "the run to be interrupted, waiting");
        widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        page = widget.Page;
        await Headless.Until(() => page.Runs.Count == 1 && page.Runs[0] is { IsHosted: true, WaitsForLimit: true, Kind: RunKind.Running }, "the run taken up");
        run = page.Runs[0];
        Assert.Single(_store.ReadChat(run.Id), entry => entry.Text.Contains("Goes on by itself"));
        Assert.Empty(page.Attention);
        Assert.Equal(["analysis", "analysis", "implementation"], _agent.Calls);
        run.Select.Execute(null);
        Headless.Settle();
        var texts = window.Texts();
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(texts, $"Goes on by itself at {goesOn}\\."));
        Assert.Contains("Stopped by the session limit of the plan at ", texts);
        Assert.DoesNotContain(run.Conversation.Items.OfType<AgentMessage>(), message => message.IsWorking);
        var button = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ContinueNowButton");
        Assert.True(button.IsEffectivelyVisible);
        Assert.False(window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ResumeButton").IsEffectivelyVisible);
        Headless.Picture(window, "waiting-for-the-limit");

        // Continue now: the implementer goes on in its session, and the run to its end.
        button.Command!.Execute(null);
        await Headless.Until(() => run.Prompt is PublishPrompt, "the pull request", () => $"{run.State.Status}: {run.State.Error}");
        Assert.False(run.WaitsForLimit);
        ((PublishPrompt)run.Prompt!).KeepLocal.Execute(null);
        await Headless.Until(() => run.Kind == RunKind.Done, "the end of the run");
        Assert.Equal(["analysis", "analysis", "implementation", "implementation", "review", "review-failures", "fix", "report"], _agent.Calls);
        Assert.Contains(run.Conversation.Items.OfType<NoteMessage>(), note => note.Text.StartsWith("Stopped by the session limit of the plan at ", StringComparison.Ordinal) && note.Text.Contains("; went on at "));
    });

    [Fact]
    public Task A_run_at_work_when_Meerkat_ended_waits_at_the_top_and_is_resumed_where_it_stopped() => Headless.Run(async () =>
    {
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        var widget = Widget();
        await widget.StartAsync(default);
        widget.Page.TaskText = "Add a greeting";
        widget.Page.Start.Execute(null);
        var id = (await Open(widget.Page, started => started.Prompt is QuestionsPrompt, "the question of the analyst")).Id;

        // Meerkat ends while the analyst waits for an answer: the run is interrupted, not aborted.
        await widget.StopAsync(default);
        await Headless.Until(() => _store.Load(id)?.Status == RunStatus.Interrupted, "the run to be interrupted");
        Assert.Equal(["analysis"], _agent.Calls);

        // Started again, Meerkat has it at the top, saying where it stopped, until it is resumed or aborted.
        widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        var page = widget.Page;
        await Headless.Until(() => page.Runs.Count == 1, "the run on disk");
        var run = Assert.Single(page.Attention);
        Assert.Empty(page.Earlier);
        Assert.Equal(RunKind.Interrupted, run.Kind);
        Assert.True(run.NeedsYou);
        Assert.Equal(("Interrupted", "The program that worked it ended at the analysis · Resume takes it up there"), (run.Speaker, run.Preview));
        run.Select.Execute(null);
        Headless.Settle();
        Assert.Equal("Interrupted", run.OutcomeTitle);
        Assert.Contains("The program that worked this run ended at the analysis. Resume takes it up there.", window.Texts());
        Assert.True(run.CanResume);
        Assert.True(run.CanAbort);
        Assert.True(window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "ResumeButton").IsEffectivelyVisible);
        Assert.True(window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "AbortButton").IsEffectivelyVisible);
        Headless.Picture(window, "interrupted");

        // Resume asks the question again, without calling the analyst first. A second click takes it up once.
        run.Resume.Execute(null);
        run.Resume.Execute(null);
        await Headless.Until(() => run.Prompt is QuestionsPrompt, "the question again");
        Assert.Same(run, page.Selected);
        Assert.Equal(["analysis"], _agent.Calls);
        Assert.Contains("Which greeting?", window.Texts());
        Assert.Contains(run.Conversation.Items.OfType<NoteMessage>(), note => note.Text == "Resumed after an interruption at the analysis.");

        // From there it goes on to its end, in the same run.
        ((QuestionsPrompt)run.Prompt!).Submit.Execute(null);
        await Headless.Until(() => run.Prompt is PlanPrompt, "the plan");
        ((PlanPrompt)run.Prompt!).Approve.Execute(null);
        await Headless.Until(() => run.Prompt is PublishPrompt, "the pull request", () => $"{run.State.Status}: {run.State.Error}");
        ((PublishPrompt)run.Prompt!).KeepLocal.Execute(null);
        await Headless.Until(() => run.Kind == RunKind.Done, "the end of the run");
        Assert.Equal(id, run.Id);
        Assert.Equal(["analysis", "analysis", "implementation", "review", "review-failures", "fix", "report"], _agent.Calls);
        Assert.Single(page.Runs);

        // One whose process died without a word is at the top as well. Aborted, it ends for good and
        // goes from the list, and is not behind the clock either.
        var crashed = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a farewell", default);
        crashed.Status = RunStatus.Running;
        crashed.OwnerPid = int.MaxValue;
        crashed.Stage(StageId.Analysis).Status = StageStatus.Running;
        crashed.Stage(StageId.Analysis).Round = 1;
        _store.Save(crashed);
        await Headless.Until(() => page.Attention.Any(row => row.Id == crashed.Id), "the run whose process died");
        var dead = page.Attention.Single(row => row.Id == crashed.Id);
        Assert.Equal(RunKind.Interrupted, dead.Kind);
        dead.Select.Execute(null);
        Headless.Settle();
        dead.AskAbort.Execute(null);
        Headless.Settle();
        Assert.Contains("Abort this run?", window.Texts());
        dead.Abort.Execute(null);
        await Headless.Until(() => _store.Load(crashed.Id)?.Status == RunStatus.Aborted, "the run to be aborted");
        await Headless.Until(() => !page.Attention.Contains(dead), "the run to go from the list");
        Assert.DoesNotContain(dead, page.Working);
        Assert.DoesNotContain(dead, page.Earlier);
        var ended = _store.Load(crashed.Id)!;
        Assert.Equal((StageStatus.Failed, "aborted"), (ended.Stage(StageId.Analysis).Status, ended.Stage(StageId.Analysis).Detail));
        Assert.False(ended.CanResume);

        window.Close();
        await widget.StopAsync(default);
    });

    [Fact]
    public Task A_pull_request_with_conflicts_puts_its_run_at_the_top_until_they_are_resolved() => Headless.Run(async () =>
    {
        // A run that is done and whose pull request is open; then another pull request is merged.
        var git = new Git(_repo);
        var remote = new Git(Path.Combine(_root, "remote.git"));
        await git.RunAsync(default, "clone", "-q", "--bare", _repo, Path.Combine(_root, "remote.git"));
        await git.RunAsync(default, "remote", "add", "origin", Path.Combine(_root, "remote.git"));
        await git.RunAsync(default, "fetch", "-q", "origin");
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", default);
        File.WriteAllText(Path.Combine(state.WorktreePath, "greeting.txt"), "hello\n");
        await new Git(state.WorktreePath).CommitAllAsync("Add greeting", default);
        await git.RunAsync(default, "push", "-q", "origin", state.Branch);
        await Worktrees.RemoveAsync(state, default);
        foreach (var stage in state.Stages) stage.Status = StageStatus.Done;
        state.Status = RunStatus.Done;
        state.PrUrl = FakeGh.Url;
        state.PrTitle = "Add greeting";
        _store.Write(state.Id, "pr.md", "## Summary\n\nAdds a greeting.\n");
        _store.Save(state);
        File.WriteAllText(Path.Combine(_repo, "other.txt"), "other\n");
        await git.CommitAllAsync("Add another file", default);
        await git.RunAsync(default, "push", "-q", "origin", "main");
        var tip = await git.LineAsync(default, "rev-parse", "HEAD");

        _gh.Mergeable = "CONFLICTING";
        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        var page = widget.Page;
        await Headless.Until(() => page.Runs.Count == 1, "the run on disk");
        var run = page.Runs.Single();

        // GitHub says that its pull request has conflicts: the run is at the top, tinted as one that
        // asks, and so is the status bar.
        await widget.CheckPullRequestsAsync();
        await Headless.Until(() => run.ShowsConflicts, "GitHub to say that the pull request has conflicts");
        Assert.Same(run, Assert.Single(page.Attention));
        Assert.True(run.RowAsks);
        Assert.False(run.RowDone);
        Assert.Equal(("Pull request", "PR #1 has conflicts with main · Resolve conflicts brings it up to date"), (run.Speaker, run.Preview));
        Assert.Equal(WidgetSeverity.Warning, widget.Status!.Severity);
        Assert.Contains(widget.Alerts, alert => alert.Title == "A pull request has conflicts: Add greeting");
        Headless.Settle();
        Assert.Contains("PR #1 has conflicts with main · Resolve conflicts brings it up to date", window.Texts());
        Headless.Picture(window, "conflicts-list");

        // Opened, it says what that means, with the way to resolve them in its head and at its end.
        run.Select.Execute(null);
        Headless.Settle();
        Assert.Equal("PR #1 · conflicts", run.Chip);
        Assert.Equal("Conflicts", run.OutcomeTitle);
        Assert.StartsWith("PR #1 has conflicts with main: what was merged there since it was opened changes the same lines", run.OutcomeText);
        Assert.True(window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "CatchUpButton").IsEffectivelyVisible);
        Assert.Equal(2, window.GetVisualDescendants().OfType<Button>().Count(button => button.IsEffectivelyVisible && button.Content as string == "Resolve conflicts"));
        AssertIconsFromTheFont(window);
        Headless.Picture(window, "conflicts");

        // Resolve conflicts brings it up to date here. What came in fits, so the merge goes to the pull
        // request as it is, without another review. A second click brings it up to date once.
        _gh.MergeableOnceEdited = "MERGEABLE";
        run.CatchUp.Execute(null);
        run.CatchUp.Execute(null);
        await Headless.Until(
            () => _gh.Calls.Contains("pr edit") && run.Kind == RunKind.Done,
            "the pull request brought up to date",
            () => $"{run.State.Status}: {run.State.Error} {run.PublishError}");

        // Asked right then, as the widget's own round once a minute may happen to be, GitHub tells of
        // the pull request with the merge in it, and the conflicts stay away.
        await widget.CheckPullRequestsAsync();
        Assert.False(run.ShowsConflicts);
        Assert.Equal(["fix"], _agent.Calls);
        Assert.Single(_gh.Calls, call => call == "pr edit");
        Assert.Equal(0, (await remote.TryRunAsync(default, "merge-base", "--is-ancestor", tip, state.Branch)).Code);
        Assert.False(run.ShowsConflicts);
        Assert.False(run.CanCatchUp);
        await Headless.Until(
            () => run.Conversation.Items.OfType<NoteMessage>().Any(note => note.Text == "Brought the branch up to date: 1 commit came in on origin/main, and it was merged without a conflict."),
            "the note that it was brought up to date");

        // What GitHub said before the run did that is older than it, and brings no conflicts back.
        var conflicting = new Dictionary<string, IReadOnlyDictionary<string, Mergeable>>
        {
            [run.State.RepoPath] = new Dictionary<string, Mergeable> { [FakeGh.Url] = Mergeable.Conflicting },
        };
        page.ApplyPullRequests(conflicting, DateTimeOffset.Now.AddMinutes(-5));
        Assert.False(run.ShowsConflicts);

        // On GitHub, conflicts go once GitHub says it does not know yet, as they always did there.
        page.ApplyPullRequests(conflicting, DateTimeOffset.Now.AddMinutes(1));
        Assert.True(run.ShowsConflicts);
        _gh.MergeableOnceEdited = null;
        _gh.Mergeable = "UNKNOWN";
        await widget.CheckPullRequestsAsync();
        Assert.False(run.ShowsConflicts);
        _gh.Mergeable = "MERGEABLE";

        // A pull request that was merged meanwhile is not brought up to date: the run says why and stays as it was.
        page.ApplyPullRequests(conflicting, DateTimeOffset.Now.AddMinutes(1));
        Assert.True(run.CanCatchUp);
        _gh.State = "MERGED";
        run.CatchUp.Execute(null);
        await Headless.Until(() => run.PublishError.Length > 0, "the reason");
        Assert.Equal("The pull request was merged: there is nothing to bring up to date.", run.PublishError);
        Assert.Equal(["fix"], _agent.Calls);
        Assert.Equal(RunStatus.Done, _store.Load(state.Id)!.Status);

        // GitHub no longer lists it among the open ones, so the next question takes the conflicts away.
        await widget.CheckPullRequestsAsync();
        Assert.False(run.ShowsConflicts);

        window.Close();
        await widget.StopAsync(default);
    });

    [Fact]
    public Task A_merge_request_on_GitLab_is_called_one_and_with_conflicts_puts_its_run_at_the_top() => Headless.Run(async () =>
    {
        // A clone from a GitLab of one's own, which the user's configuration names; git is told where it really is.
        const string address = "https://gitlab.example.com/team/repo.git";
        CidConfig.SetForUser(_store, "gitlab_hosts", new System.Text.Json.Nodes.JsonArray("gitlab.example.com"));
        var git = new Git(_repo);
        var bare = Path.Combine(_root, "remote.git");
        var remote = new Git(bare);
        await git.RunAsync(default, "clone", "-q", "--bare", _repo, bare);
        await git.RunAsync(default, "remote", "add", "origin", address);
        await git.RunAsync(default, "config", $"url.{bare.Replace('\\', '/')}.insteadOf", address);
        await git.RunAsync(default, "fetch", "-q", "origin");

        // Three runs that are done with their request open: two merge requests, and one whose address is a pull request on GitHub.
        async Task<RunState> DoneAsync(string task, string file, string url)
        {
            var made = await Pipeline.CreateRunAsync(_store, CidConfig.Load(_store, _repo), _repo, task, default);
            File.WriteAllText(Path.Combine(made.WorktreePath, file), "hello\n");
            await new Git(made.WorktreePath).CommitAllAsync(task, default);
            await git.RunAsync(default, "push", "-q", "origin", made.Branch);
            await Worktrees.RemoveAsync(made, default);
            foreach (var stage in made.Stages) stage.Status = StageStatus.Done;
            made.Status = RunStatus.Done;
            made.PrUrl = url;
            made.PrTitle = task;
            made.Stage(StageId.Publish).Detail = url;
            _store.Write(made.Id, "pr.md", $"## Summary\n\n{task}.\n");
            _store.Save(made);
            return made;
        }

        var state = await DoneAsync("Add greeting", "greeting.txt", FakeGlab.Url);
        var second = await DoneAsync("Add farewell", "farewell.txt", "https://gitlab.example.com/team/repo/-/merge_requests/2");
        var third = await DoneAsync("Add thanks", "thanks.txt", FakeGh.Url);
        File.WriteAllText(Path.Combine(_repo, "other.txt"), "other\n");
        await git.CommitAllAsync("Add another file", default);
        await git.RunAsync(default, "push", "-q", "origin", "main");
        var tip = await git.LineAsync(default, "rev-parse", "HEAD");

        _glab.HasConflicts = true;
        _glab.DetailedStatus = "conflict";
        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        var page = widget.Page;
        await Headless.Until(() => page.Runs.Count == 3, "the runs on disk");
        var run = page.Runs.Single(one => one.Id == state.Id);
        var other = page.Runs.Single(one => one.Id == second.Id);
        var onGitHub = page.Runs.Single(one => one.Id == third.Id);

        // GitLab says that the merge request has conflicts: the run is at the top, and it is called a merge request there.
        await widget.CheckPullRequestsAsync();
        await Headless.Until(() => run.ShowsConflicts, "GitLab to say that the merge request has conflicts");
        Assert.Same(run, Assert.Single(page.Attention));
        Assert.True(run.RowAsks);
        Assert.Equal(("Merge request", "MR !1 has conflicts with main · Resolve conflicts brings it up to date"), (run.Speaker, run.Preview));
        Assert.Equal(WidgetSeverity.Warning, widget.Status!.Severity);
        Assert.Contains(widget.Alerts, alert => alert.Title == "A merge request has conflicts: Add greeting");
        Headless.Settle();
        Assert.Contains("MR !1 has conflicts with main · Resolve conflicts brings it up to date", window.Texts());

        // The others have none; each is called by what its address is.
        Assert.False(other.ShowsConflicts);
        Assert.StartsWith("MR !2 open", other.Preview);
        Assert.StartsWith("PR #1 open", onGitHub.Preview);
        Headless.Picture(window, "gitlab-conflicts-list");

        // Every call went to the host of the remote, and gh was not asked about a repository on GitLab.
        Assert.All(_glab.Calls, call => Assert.Equal("gitlab.example.com", call.Hostname));
        Assert.Empty(_gh.Calls);

        // Opened: "MR !1" in its chip and its outcome, and both buttons that open it say "Open MR" and open its address.
        IReadOnlyList<Button> Openers() => window.GetVisualDescendants().OfType<Button>()
            .Where(button => button.IsEffectivelyVisible && button.Command == page.Selected!.OpenPr).ToList();
        run.Select.Execute(null);
        Headless.Settle();
        Assert.Equal("MR !1 · conflicts", run.Chip);
        Assert.Equal("Merge request open", run.StatusLabel);
        Assert.StartsWith("MR !1 open", run.OutcomeMeta);
        Assert.StartsWith("MR !1 has conflicts with main: what was merged there since it was opened changes the same lines", run.OutcomeText);
        Assert.Contains("and the merge request gets the new commits.", run.OutcomeText);
        Assert.EndsWith("Merge request !1 is open.", run.OutcomeText);
        Assert.Equal(2, Openers().Count);
        Assert.All(Openers(), button => Assert.Equal("Open MR", button.Content));
        Assert.All(Openers(), button => Assert.Equal("Open MR", Avalonia.Automation.Peers.ControlAutomationPeer.CreatePeerForElement(button).GetName()));
        Assert.Contains(Openers(), button => button.Name == "OpenPrButton");
        Assert.Empty(Accessibility.Unnamed(window));
        Assert.DoesNotContain("Open PR", window.Texts());
        Assert.Equal(2, window.GetVisualDescendants().OfType<Button>().Count(button => button.IsEffectivelyVisible && button.Content as string == "Resolve conflicts"));
        foreach (var button in Openers()) button.Command!.Execute(button.CommandParameter);
        Assert.Equal([new Uri(FakeGlab.Url), new Uri(FakeGlab.Url)], _commands.Opened);
        Headless.Picture(window, "gitlab-conflicts");

        // While GitLab is still checking, as it does once the branch it goes to moved, nothing changes.
        _glab.DetailedStatus = "checking";
        _glab.HasConflicts = false;
        await widget.CheckPullRequestsAsync();
        Assert.True(run.ShowsConflicts);
        _glab.DetailedStatus = "conflict";
        _glab.HasConflicts = true;

        // Resolve conflicts brings it up to date here: the merge is pushed, and the merge request gets
        // its title and text once, also where the button is clicked twice.
        _glab.ConflictsOnceUpdated = false;
        run.CatchUp.Execute(null);
        run.CatchUp.Execute(null);
        await Headless.Until(
            () => _glab.Updates > 0 && run.Kind == RunKind.Done,
            "the merge request brought up to date",
            () => $"{run.State.Status}: {run.State.Error} {run.PublishError}");
        _glab.DetailedStatus = "mergeable";
        await widget.CheckPullRequestsAsync();
        Assert.False(run.ShowsConflicts);
        Assert.Equal(1, _glab.Updates);
        Assert.Equal(0, (await remote.TryRunAsync(default, "merge-base", "--is-ancestor", tip, state.Branch)).Code);
        Assert.False(run.CanCatchUp);
        Assert.Equal("Done · MR !1", run.Chip);
        await Headless.Until(
            () => run.Conversation.Items.OfType<NoteMessage>().Any(note => note.Text == "Pushed the new commits to the merge request and updated its text."),
            "the note that the merge request has the new commits");
        Headless.Picture(window, "gitlab-open-mr");

        // A run whose pull request is on GitHub keeps its words, in the same page.
        onGitHub.Select.Execute(null);
        Headless.Settle();
        Assert.Equal(("Done · PR #1", "Pull request open"), (onGitHub.Chip, onGitHub.StatusLabel));
        Assert.StartsWith("PR #1 open", onGitHub.OutcomeMeta);
        Assert.EndsWith("Pull request #1 is open.", onGitHub.OutcomeText);
        Assert.Equal(2, Openers().Count);
        Assert.All(Openers(), button => Assert.Equal("Open PR", button.Content));
        Assert.DoesNotContain("Open MR", window.Texts());
        run.Select.Execute(null);
        Headless.Settle();

        // A merge request that was merged meanwhile is not brought up to date: the run says why and stays as it was.
        var conflicting = new Dictionary<string, IReadOnlyDictionary<string, Mergeable>>
        {
            [run.State.RepoPath] = new Dictionary<string, Mergeable> { [FakeGlab.Url] = Mergeable.Conflicting },
        };
        page.ApplyPullRequests(conflicting, DateTimeOffset.Now.AddMinutes(1));
        Assert.True(run.CanCatchUp);
        _glab.State = "merged";
        var agents = _agent.Calls.Count;
        run.CatchUp.Execute(null);
        await Headless.Until(() => run.PublishError.Length > 0, "the reason");
        Assert.Equal("The merge request was merged: there is nothing to bring up to date.", run.PublishError);
        Assert.Equal(agents, _agent.Calls.Count);
        Assert.Equal(1, _glab.Updates);
        Assert.Equal(RunStatus.Done, _store.Load(state.Id)!.Status);

        // GitLab no longer lists it among the open ones, so the next question takes the conflicts away.
        await widget.CheckPullRequestsAsync();
        Assert.False(run.ShowsConflicts);

        window.Close();
        await widget.StopAsync(default);

        // With the widget's own round stopped, one check counts: three runs of one repository with a
        // request open are one question to GitLab, and none to GitHub.
        var (lists, calls) = (_glab.Lists, _glab.Calls.Count);
        await widget.CheckPullRequestsAsync();
        Assert.Equal((lists + 1, calls + 1), (_glab.Lists, _glab.Calls.Count));
        await widget.CheckPullRequestsAsync();
        Assert.Equal((lists + 2, calls + 2), (_glab.Lists, _glab.Calls.Count));
        Assert.Empty(_gh.Calls);

        // What a run is called takes nothing but its address: with a configuration that cannot be
        // read and no remote, a hundred refreshes of each run say the same, and ask nobody.
        File.WriteAllText(_store.ConfigPath, "{ not json");
        File.WriteAllText(Path.Combine(_repo, ".cid.json"), "{ not json");
        await git.RunAsync(default, "remote", "remove", "origin");
        calls = _glab.Calls.Count;
        for (var again = 0; again < 100; again++)
        {
            foreach (var one in page.Runs) one.Update(one.State, hosted: false, prompt: null);
        }

        Assert.Equal(("Done · MR !1", "Open MR", "Merge request open"), (run.Chip, run.OpenPrLabel, run.StatusLabel));
        Assert.Equal(("Done · MR !2", "Open MR"), (other.Chip, other.OpenPrLabel));
        Assert.Equal(("Done · PR #1", "Open PR"), (onGitHub.Chip, onGitHub.OpenPrLabel));
        Assert.Equal(calls, _glab.Calls.Count);
        Assert.Empty(_gh.Calls);
    });

    [Fact]
    public Task A_run_kept_local_in_a_GitLab_clone_is_published_from_the_page_as_a_merge_request() => Headless.Run(async () =>
    {
        const string address = "https://gitlab.example.com/team/repo.git";
        CidConfig.SetForUser(_store, "gitlab_hosts", new System.Text.Json.Nodes.JsonArray("gitlab.example.com"));
        var git = new Git(_repo);
        var bare = Path.Combine(_root, "remote.git");
        await git.RunAsync(default, "clone", "-q", "--bare", _repo, bare);
        await git.RunAsync(default, "remote", "add", "origin", address);
        await git.RunAsync(default, "config", $"url.{bare.Replace('\\', '/')}.insteadOf", address);
        await git.RunAsync(default, "fetch", "-q", "origin");
        var state = await Pipeline.CreateRunAsync(_store, CidConfig.Load(_store, _repo), _repo, "Add greeting", default);
        File.WriteAllText(Path.Combine(state.WorktreePath, "greeting.txt"), "hello\n");
        await new Git(state.WorktreePath).CommitAllAsync("Add greeting", default);
        foreach (var stage in state.Stages) stage.Status = StageStatus.Done;
        state.Stage(StageId.Publish).Status = StageStatus.Skipped;
        state.Status = RunStatus.Done;
        state.PrTitle = "Add greeting";
        _store.Write(state.Id, "pr.md", "## Summary\n\nAdds a greeting.\n");
        _store.Save(state);

        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        var page = widget.Page;
        await Headless.Until(() => page.Runs.Count == 1, "the run on disk");
        var run = page.Runs.Single();
        run.Select.Execute(null);
        Headless.Settle();
        IReadOnlyList<Button> Openers() => window.GetVisualDescendants().OfType<Button>()
            .Where(button => button.IsEffectivelyVisible && button.Command == run.OpenPr).ToList();
        Assert.True(run.CanPublish);
        Assert.Empty(Openers());

        // Published while it is in view: the played glab opens the merge request, and gh has no part in it.
        run.Publish.Execute(null);
        await Headless.Until(() => run.HasPrUrl, "the merge request", () => run.PublishError);
        Headless.Settle();
        Assert.Equal(FakeGlab.Url, run.PrUrl);
        Assert.Equal(["POST projects/team%2Frepo/merge_requests"], _glab.Calls.Where(call => call.Method != "GET").Select(call => $"{call.Method} {call.Endpoint}"));
        Assert.All(_glab.Calls, call => Assert.Equal("gitlab.example.com", call.Hostname));
        Assert.Empty(_gh.Calls);
        Assert.NotEqual("", await new Git(bare).LineAsync(default, "rev-parse", state.Branch));

        // The buttons that came with the address say what it is, at once.
        Assert.Equal("Done · MR !1", run.Chip);
        Assert.Equal(2, Openers().Count);
        Assert.All(Openers(), button => Assert.Equal("Open MR", button.Content));
        Assert.DoesNotContain("Open PR", window.Texts());
        Headless.Picture(window, "gitlab-published-from-the-page");

        window.Close();
        await widget.StopAsync(default);
    });

    [Fact]
    public Task A_configuration_with_a_value_of_the_wrong_type_in_one_repository_leaves_the_others_asked() => Headless.Run(async () =>
    {
        // Two repositories with a run each whose pull request is open; one names its GitLab as a text where a list belongs.
        var broken = Path.Combine(_root, "broken");
        TestRepository.CopyTo(broken);
        File.WriteAllText(Path.Combine(broken, ".cid.json"), """{"gitlab_hosts": "gitlab.example.com"}""");
        async Task<RunState> DoneAsync(string repository, string url)
        {
            var made = await Pipeline.CreateRunAsync(_store, new CidConfig(), repository, "Add greeting", default);
            foreach (var stage in made.Stages) stage.Status = StageStatus.Done;
            made.Status = RunStatus.Done;
            made.PrUrl = url;
            made.PrTitle = "Add greeting";
            _store.Save(made);
            return made;
        }

        var state = await DoneAsync(_repo, FakeGh.Url);
        await DoneAsync(broken, "https://github.com/example/other/pull/7");
        _gh.Mergeable = "CONFLICTING";
        var widget = Widget();
        await widget.StartAsync(default);
        var page = widget.Page;
        await Headless.Until(() => page.Runs.Count == 2, "the runs on disk");
        var run = page.Runs.Single(one => one.Id == state.Id);

        // The one that can be read is asked about, and its conflicts are shown.
        await widget.CheckPullRequestsAsync();
        await Headless.Until(() => run.ShowsConflicts, "GitHub to say that the pull request has conflicts");
        Assert.Contains("pr list", _gh.Calls);
        Assert.Empty(_glab.Calls);

        await widget.StopAsync(default);
    });

    [Fact]
    public Task Runs_work_side_by_side_and_what_ended_unseen_is_at_the_top_until_it_was_looked_at() => Headless.Run(async () =>
    {
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });

        // One that ended this morning, with a pull request and the user's thanks as its last word; one
        // that failed the day before; one that was aborted; and two at work, as a cid in a terminal
        // would have written them, this very process standing in for it.
        var morning = DateTimeOffset.Now.AddHours(-3);
        await Ended("Docker: remove the duplicate mounts", RunStatus.Done, morning, "Thanks!");
        await Ended("Settings: name the repositories", RunStatus.Failed, DateTimeOffset.Now.AddHours(-30), null);
        await Ended("Logs: rotate them daily", RunStatus.Aborted, DateTimeOffset.Now.AddHours(-1), null);
        var updates = await AtWork("Updates: check once a day", "Reading the updater");
        var finishing = await AtWork("Backups: keep the last seven", "Counting the backups");

        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View, height: 760);
        var page = widget.Page;
        await Headless.Until(() => page.Runs.Count == 5, "the runs on disk");

        // The list holds the runs at work. What ended, well or badly, is behind the clock next to the
        // heading, the newest first, each with its last word; what was aborted is in neither.
        Assert.Equal(2, page.Working.Count);
        var working = page.Working.Single(run => run.Task == "Updates: check once a day");
        var backups = page.Working.Single(run => run.Task == "Backups: keep the last seven");
        Assert.Empty(page.Attention);
        Assert.Equal(["Docker: remove the duplicate mounts", "Settings: name the repositories"], page.Earlier.Select(run => run.Task));

        // All of them work in one repository, so the list does not name it: one part, without a heading.
        Assert.False(page.ShowsRepositories);
        var group = Assert.Single(page.WorkingGroups);
        Assert.False(group.ShowsHeading);
        Assert.Equal(page.Working, group.Runs);
        var done = page.Earlier[0];
        var failed = page.Earlier[1];
        Assert.Equal(("You", "Thanks! · PR #1 open · 2 files"), (done.Speaker, done.Preview));
        Assert.Equal(morning.ToLocalTime().Date == DateTimeOffset.Now.Date ? morning.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture) : "Yesterday", done.TimeText);
        Assert.Equal("Failed", failed.Speaker);

        // It failed outside any stage, so Resume takes it up where it stopped.
        Assert.Equal("The implementer changed nothing. Resume takes it up where it stopped.", failed.Message);
        Assert.DoesNotContain(page.Attention.Concat(page.Working).Concat(page.Earlier), run => run.Task == "Logs: rotate them daily");
        var texts = window.Texts();
        Assert.Contains("Updates: check once a day", texts);
        Assert.DoesNotContain("Docker: remove the duplicate mounts", texts);
        Assert.DoesNotContain("Logs: rotate them daily", texts);

        var history = window.GetVisualDescendants().OfType<ToggleButton>().Single(button => button.Name == "HistoryButton");
        var menu = window.GetVisualDescendants().OfType<Popup>().Single(popup => popup.Name == "EarlierMenu");
        Assert.True(history.IsEffectivelyVisible);
        Assert.Equal("Earlier runs", ToolTip.GetTip(history));
        history.IsChecked = true;
        Headless.Settle();
        Assert.True(menu.IsOpen);

        // Above them, how many runs needed no correction after their end, read from disk as the menu
        // opens: the one that is done, and not the one that failed, was aborted or is at work.
        await Headless.Until(() => page.ShowsCorrectionLine, "the share of runs without a correction");
        Assert.Contains("1 of 1 run needed no correction in the last 30 days.", menu.Child!.Texts());
        var menuTexts = menu.Child!.Texts();
        Assert.Contains("Docker: remove the duplicate mounts", menuTexts);
        Assert.Contains("Thanks! · PR #1 open · 2 files", menuTexts);
        Assert.Contains("Settings: name the repositories", menuTexts);
        Assert.DoesNotContain("Logs: rotate them daily", menuTexts);
        Headless.Picture(window, "earlier");
        history.IsChecked = false;
        Headless.Settle();

        // In the field for a task Enter is a new line, as a task is often a whole issue; Ctrl+Enter sends it.
        var input = window.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "TaskInput");
        page.TaskText = "Add a greeting";
        input.Focus();
        input.CaretIndex = page.TaskText.Length;
        window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
        Headless.Settle();
        Assert.False(page.IsStarting);
        Assert.Equal(5, page.Runs.Count);
        Assert.EndsWith("\n", page.TaskText);
        page.TaskText = "Add a greeting";
        window.KeyPress(Key.Enter, RawInputModifiers.Control, PhysicalKey.Enter, null);
        await Headless.Until(() => page.Runs.Count == 6 && !page.IsStarting, "the first run", () => page.StartMessage);
        var first = page.Runs.Single(run => run.Task == "Add a greeting");

        // The run is not brought into view: the page stays on the field, which is empty again, so a
        // second one is written and started right away, beside the first.
        Assert.True(page.IsComposing);
        Assert.Null(page.Selected);
        Assert.Equal("", page.TaskText);
        Assert.True(input.IsEffectivelyVisible);
        page.TaskText = "Add a farewell";
        page.Start.Execute(null);
        await Headless.Until(() => page.Runs.Count == 7 && !page.IsStarting, "the second run", () => page.StartMessage);
        var second = page.Runs.Single(run => run.Task == "Add a farewell");
        Assert.True(page.IsComposing);
        Assert.Null(page.Selected);
        await Headless.Until(() => first.Prompt is QuestionsPrompt && second.Prompt is QuestionsPrompt, "the questions of both runs");

        // Both wait for an answer, so both are at the top, each with its question and how many there
        // are. The runs at work are below them.
        Assert.Equal(2, page.Attention.Count);
        Assert.Contains(first, page.Attention);
        Assert.Contains(second, page.Attention);
        Assert.All(page.Attention, run => Assert.Equal(("Analyst", "Which greeting?", 1, true), (run.Speaker, run.Preview, run.Badge, run.RowAsks)));
        Assert.Equal(2, page.Working.Count);
        Assert.True(page.ShowsWorkingHeading);
        Assert.False(page.ShowsRepositories);
        Assert.Equal(page.Working, Assert.Single(page.WorkingGroups).Runs);
        Assert.False(page.WorkingGroups[0].ShowsHeading);
        Assert.DoesNotContain(page.Attention, run => run.NamesRepository);

        // One of those at work is done while nobody looks. It stays at the top, below what waits for an
        // answer, set off in the color of success, until it was looked at once.
        finishing.Status = RunStatus.Done;
        foreach (var stage in finishing.Stages)
        {
            stage.Status = StageStatus.Done;
            stage.Round = 1;
        }

        finishing.PrUrl = "https://example.invalid/acme/app/pull/2";
        finishing.FilesChanged = 1;
        _store.Save(finishing);
        await Headless.Until(() => page.Attention.Count == 3, "the run that was done unseen to call for the user");
        Assert.Same(backups, page.Attention[2]);
        Assert.True(backups.RowDone);
        Assert.Equal(("Done", "PR #2 open · 1 file"), (backups.Speaker, backups.Preview));
        Assert.Same(working, Assert.Single(page.Working));
        Assert.DoesNotContain(backups, page.Earlier);
        texts = window.Texts();
        Assert.Contains("AT WORK", texts);
        Assert.Contains("Which greeting?", texts);
        Assert.Contains("Add a farewell", texts);
        Assert.Contains("PR #2 open · 1 file", texts);
        AssertIconsFromTheFont(window);
        Headless.Picture(window, "list");

        // Looked at once, it goes behind the clock.
        _overlay.IsPanelOpen = true;
        backups.Select.Execute(null);
        Headless.Settle();
        Assert.False(backups.IsUnseen);
        page.NewRun();
        Headless.Settle();
        Assert.Equal(2, page.Attention.Count);
        Assert.Same(backups, page.Earlier[0]);
        _overlay.IsPanelOpen = false;

        // A run that fails while nobody looks does the same: at the top, in the color of failing, with
        // why it failed, until it was looked at once; then behind the clock.
        updates.Status = RunStatus.Failed;
        updates.Error = "The updater could not be found.";
        updates.Stage(StageId.Analysis).Status = StageStatus.Failed;
        _store.Save(updates);
        await Headless.Until(() => page.Attention.Count == 3, "the run that failed unseen to call for the user");
        Assert.Same(working, page.Attention[2]);
        Assert.True(working.RowFailed);
        Assert.False(working.RowDone);
        Assert.Equal(("Failed", "The updater could not be found. · Resume tries it again"), (working.Speaker, working.Preview));
        Assert.Empty(page.Working);
        Assert.False(page.ShowsWorkingHeading);
        Assert.DoesNotContain(working, page.Earlier);
        Assert.Contains("The updater could not be found.", window.Texts());
        Headless.Picture(window, "list-failed");

        // Coming back to the list without opening it leaves it where it is.
        page.Apply(PageViewModel.Read(_store));
        Headless.Settle();
        Assert.Same(working, page.Attention[2]);

        _overlay.IsPanelOpen = true;
        working.Select.Execute(null);
        Headless.Settle();
        Assert.False(working.IsUnseen);
        page.NewRun();
        Headless.Settle();
        Assert.Equal(2, page.Attention.Count);
        Assert.Contains(working, page.Earlier);
        Assert.DoesNotContain(working, page.Attention);
        _overlay.IsPanelOpen = false;

        // A row opens its run, to answer it there. The other one waits on, named above it.
        first.Select.Execute(null);
        Assert.Same(second, Assert.Single(page.Others));
        ((QuestionsPrompt)first.Prompt!).Submit.Execute(null);
        await Headless.Until(() => first.Prompt is PlanPrompt, "the plan of the first run");
        page.NewRun();
        Headless.Settle();
        Assert.Empty(page.Others);
        Assert.Equal(("Analyst", "The plan is ready for you."), (first.Speaker, first.Preview));

        // A run chosen behind the clock comes into view, and the menu goes.
        page.IsEarlierOpen = true;
        failed.Select.Execute(null);
        Headless.Settle();
        Assert.Same(failed, page.Selected);
        Assert.False(page.IsEarlierOpen);
        Assert.False(page.ShowsEarlier);

        window.Close();
        await widget.StopAsync(default);

        async Task<RunState> AtWork(string task, string activity)
        {
            var run = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, task, default);
            run.Status = RunStatus.Running;
            run.Stage(StageId.Analysis).Status = StageStatus.Running;
            run.Stage(StageId.Analysis).Activity = [activity];
            _store.Save(run);
            return run;
        }

        async Task Ended(string task, RunStatus status, DateTimeOffset time, string? lastWord)
        {
            var run = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, task, default);
            run.Status = status;
            run.CreatedAt = time;
            foreach (var stage in run.Stages)
            {
                stage.Status = status == RunStatus.Done ? StageStatus.Done : StageStatus.Skipped;
                stage.Round = 1;
                stage.Seconds = 60;
            }

            if (status == RunStatus.Done)
            {
                run.PrUrl = "https://example.invalid/acme/app/pull/1";
                run.FilesChanged = 2;
            }
            else if (status == RunStatus.Failed)
            {
                run.Error = "The implementer changed nothing.";
            }

            _store.Save(run);
            if (lastWord is not null)
                _store.AppendChat(run.Id, new ChatEntry { Time = time, Stage = StageId.Publish, Kind = ChatKind.You, Text = lastWord });
        }
    });

    [Fact]
    public Task The_pill_left_of_the_clock_says_how_much_of_the_plan_is_left_as_the_agents_of_any_run_reported_it() => Headless.Run(async () =>
    {
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });

        // One run that ended, so that the clock is next to the heading.
        var ended = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Docker: remove the duplicate mounts", default);
        ended.Status = RunStatus.Done;
        foreach (var stage in ended.Stages) stage.Status = StageStatus.Done;
        _store.Save(ended);

        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        var page = widget.Page;
        await Headless.Until(() => page.ShowsEarlier, "the clock");

        // Before an agent reported the limits of the plan there is no pill, not even an empty one.
        var pill = window.GetVisualDescendants().OfType<ToggleButton>().Single(button => button.Name == "UsageButton");
        var menu = window.GetVisualDescendants().OfType<Popup>().Single(popup => popup.Name == "UsageMenu");
        var history = window.GetVisualDescendants().OfType<ToggleButton>().Single(button => button.Name == "HistoryButton");
        Assert.False(File.Exists(_store.UsagePath));
        Assert.False(page.ShowsUsage);
        Assert.False(pill.IsEffectivelyVisible);

        // A cid at a terminal keeps what Claude Code reported with a step of its agent; this process stands in for it.
        // The page reads it with the runs, so it shows within seconds. It comes in while a run is in view, which has no
        // use for it; back at the list, the pill is there.
        page.Earlier.Single().Select.Execute(null);
        Headless.Settle();
        var reported = DateTimeOffset.Now;
        var session = reported.AddMinutes(42);
        var week = reported.AddDays(3);
        _store.SaveUsage(new PlanUsage(new UsageWindow(0.82, session), new UsageWindow(0.16, week), reported));
        await Headless.Until(() => page.Usage.IsKnown, "the report");
        Assert.False(page.ShowsUsage);
        page.NewRun();
        await Headless.Until(() => pill.IsEffectivelyVisible, "the pill");

        // Left of the clock: what is left of the session and when it starts anew, in the color of danger.
        Assert.True(pill.TranslatePoint(default, window)!.Value.X + pill.Bounds.Width <= history.TranslatePoint(default, window)!.Value.X);
        Assert.Equal("Usage of your Claude plan", ToolTip.GetTip(pill));
        Assert.Equal("Usage of your Claude plan", AutomationProperties.GetName(pill));
        var pillTexts = pill.Texts();
        Assert.Contains("18%", pillTexts);
        Assert.Contains("42m", pillTexts);
        // Its text in the colour of danger for text, which keeps its contrast in either look; its edge in the theme's.
        Assert.True(pill.TryFindResource("Overlay.Danger", pill.ActualThemeVariant, out var danger));
        Assert.True(pill.TryFindResource("Cid.DangerText", pill.ActualThemeVariant, out var dangerText));
        Assert.True(pill.TryFindResource("Overlay.DangerSurface", pill.ActualThemeVariant, out var dangerSurface));
        Assert.Same(dangerText, pill.Foreground);
        Assert.Same(danger, pill.BorderBrush);
        Assert.Same(dangerSurface, pill.Background);
        Assert.Same(dangerText, pill.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == "18%").Foreground);
        var meter = pill.GetVisualDescendants().OfType<Meter>().Single();
        Assert.Equal(0.18, meter.Value, 6);
        Assert.Same(dangerText, meter.Fill);
        AssertIconsFromTheFont(window);

        // Its menu has the session and the week, each in its own color, with when it starts anew, and when the numbers came in.
        pill.IsChecked = true;
        Headless.Settle();
        Assert.True(menu.IsOpen);
        var card = menu.Child!;
        var menuTexts = card.Texts();
        Assert.Contains("USAGE", menuTexts);
        Assert.Contains($"Updated {reported.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture)}", menuTexts);
        Assert.Contains("Current session", menuTexts);
        Assert.Contains("18% left", menuTexts);
        Assert.Contains($"Resets in 42 min · {session.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture)}", menuTexts);
        Assert.Contains("Weekly", menuTexts);
        Assert.Contains("84% left", menuTexts);
        Assert.Contains($"Resets {week.ToLocalTime().ToString("ddd HH:mm", CultureInfo.InvariantCulture)}", menuTexts);
        Assert.True(card.TryFindResource("Overlay.Success", card.ActualThemeVariant, out var success));
        Assert.True(card.TryFindResource("Cid.SuccessText", card.ActualThemeVariant, out var successText));
        Assert.Same(dangerText, card.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == "18% left").Foreground);
        Assert.Same(successText, card.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == "84% left").Foreground);
        Assert.Equal(new[] { danger, success }, card.GetVisualDescendants().OfType<Meter>().Select(bar => (object?)bar.Fill));
        Headless.Picture(window, "usage");
        pill.IsChecked = false;
        Headless.Settle();
        Assert.False(menu.IsOpen);

        // A newer report, of an agent of any run, shows by itself. It names the session only, so the week stays as it was.
        _store.SaveUsage(new PlanUsage(new UsageWindow(0.5, session), null, DateTimeOffset.Now));
        await Headless.Until(() => pill.Texts().Contains("50%"), "the newer report");
        Assert.True(pill.TryFindResource("Overlay.Accent", pill.ActualThemeVariant, out var accent));
        Assert.Same(accent, pill.Foreground);
        Assert.Equal(84, page.Usage.Week.Left);

        // A run in view has no use for it, and the menu goes with the page.
        page.Usage.IsOpen = true;
        Headless.Settle();
        Assert.True(menu.IsOpen);
        page.Earlier.Single().Select.Execute(null);
        Headless.Settle();
        Assert.False(page.Usage.IsOpen);
        Assert.False(menu.IsOpen);
        Assert.False(page.ShowsUsage);
        Assert.False(pill.IsEffectivelyVisible);
        page.NewRun();
        Headless.Settle();
        Assert.True(pill.IsEffectivelyVisible);

        window.Close();
        await widget.StopAsync(default);
    });

    [Theory]
    [InlineData(0, UsageLevel.Danger)]
    [InlineData(19, UsageLevel.Danger)]
    [InlineData(20, UsageLevel.Warning)]
    [InlineData(39, UsageLevel.Warning)]
    [InlineData(40, UsageLevel.Neutral)]
    [InlineData(80, UsageLevel.Neutral)]
    [InlineData(81, UsageLevel.Fine)]
    [InlineData(100, UsageLevel.Fine)]
    public void The_color_of_a_bar_follows_the_whole_percent_left(int left, UsageLevel level) => Assert.Equal(level, UsageViewModel.Level(left));

    [Fact]
    public void A_window_whose_time_is_up_has_started_anew_until_the_next_report()
    {
        var now = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
        var usage = new UsageViewModel();
        var session = now.AddHours(3).AddMinutes(12);
        var week = now.AddDays(2);
        usage.Apply(new PlanUsage(new UsageWindow(0.65, session), new UsageWindow(0.85, week), now.AddDays(-1)), now);

        // Over an hour the time is in hours and minutes. The report came in the day before.
        Assert.True(usage.IsKnown);
        Assert.Equal(("35%", "3h 12m", true), (usage.PillText, usage.PillReset, usage.HasPillReset));
        Assert.Equal($"Resets in 3 h 12 min · {Clock(session)}", usage.Session.ResetText);
        Assert.Equal((35, "35% left", UsageLevel.Warning), (usage.Session.Left, usage.Session.LeftText, usage.Session.Level));
        Assert.Equal(0.35, usage.Session.Fill, 6);
        Assert.True(usage.Session.IsWarning);
        Assert.False(usage.Session.IsDanger || usage.Session.IsNeutral || usage.Session.IsFine);
        Assert.Equal(UsageLevel.Danger, usage.Week.Level);
        Assert.Equal($"Resets {week.ToLocalTime().ToString("ddd HH:mm", CultureInfo.InvariantCulture)}", usage.Week.ResetText);
        Assert.Equal($"Updated yesterday {Clock(now.AddDays(-1))}", usage.ReportedText);

        // The session's time is up with no newer report: it has started anew, and the pill names no time.
        var later = session.AddMinutes(1);
        usage.Apply(new PlanUsage(new UsageWindow(0.65, session), new UsageWindow(0.85, week), now), later);
        Assert.Equal(("100%", "", false), (usage.PillText, usage.PillReset, usage.HasPillReset));
        Assert.Equal((100, UsageLevel.Fine), (usage.Session.Left, usage.Session.Level));
        Assert.Equal($"Reset at {Clock(session)}", usage.Session.ResetText);
        Assert.Equal(15, usage.Week.Left);

        // So does the week, once its time is up.
        var afterWeek = week.AddMinutes(1);
        usage.Apply(new PlanUsage(new UsageWindow(0.65, session), new UsageWindow(0.85, week), now), afterWeek);
        Assert.True(usage.HasWeek);
        Assert.Equal((100, "100% left", UsageLevel.Fine), (usage.Week.Left, usage.Week.LeftText, usage.Week.Level));
        Assert.Equal(1, usage.Week.Fill, 6);
        Assert.True(usage.Week.IsFine);
        Assert.Equal($"Reset {week.ToLocalTime().ToString("ddd HH:mm", CultureInfo.InvariantCulture)}", usage.Week.ResetText);

        // A full hour is said without its minutes, and a report of the session alone has no week.
        var fresh = new PlanUsage(new UsageWindow(0.1, afterWeek.AddHours(2)), null, afterWeek);
        usage.Apply(fresh, afterWeek);
        Assert.Equal(("90%", "2h"), (usage.PillText, usage.PillReset));
        Assert.Equal($"Resets in 2 h · {Clock(afterWeek.AddHours(2))}", usage.Session.ResetText);
        Assert.Equal(UsageLevel.Fine, usage.Session.Level);
        Assert.False(usage.HasWeek);
        Assert.Equal($"Updated {Clock(afterWeek)}", usage.ReportedText);

        // Without a report of the session, as with a sign-in by API key, there is nothing to show.
        usage.IsOpen = true;
        usage.Apply(null, later);
        Assert.False(usage.IsKnown);
        Assert.False(usage.IsOpen);
        Assert.False(usage.HasWeek);

        static string Clock(DateTimeOffset time) => time.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
    }

    [Theory]
    [InlineData(0, "Updated 08:30")]
    [InlineData(1, "Updated yesterday 08:30")]
    [InlineData(5, "Updated Mon 08:30")]
    [InlineData(30, "Updated 19 Nov")]
    public void The_menu_says_when_the_numbers_came_in(int daysAgo, string text)
    {
        // Saturday 19 December, in the zone of the machine: what the menu shows is local time.
        var today = new DateTimeOffset(new DateTime(2026, 12, 19, 8, 30, 0, DateTimeKind.Local));
        var usage = new UsageViewModel();

        usage.Apply(new PlanUsage(new UsageWindow(0.5, today.AddHours(4)), null, today.AddDays(-daysAgo)), today.AddHours(2));

        Assert.Equal(text, usage.ReportedText);
    }

    [Fact]
    public Task The_menu_leaves_out_the_week_where_it_was_not_reported_and_shows_a_week_whose_time_is_up_as_started_anew() => Headless.Run(async () =>
    {
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        var page = widget.Page;

        // Claude Code reported the session alone: the pill shows, with no clock of earlier runs beside it, and the menu has no week.
        var now = DateTimeOffset.Now;
        var session = now.AddHours(3);
        _store.SaveUsage(new PlanUsage(new UsageWindow(0.3, session), null, now.AddMinutes(-10)));
        var pill = window.GetVisualDescendants().OfType<ToggleButton>().Single(button => button.Name == "UsageButton");
        var menu = window.GetVisualDescendants().OfType<Popup>().Single(popup => popup.Name == "UsageMenu");
        await Headless.Until(() => pill.IsEffectivelyVisible, "the pill");
        Assert.False(page.ShowsEarlier);
        Assert.Contains("70%", pill.Texts());
        Assert.True(pill.TryFindResource("Overlay.Accent", pill.ActualThemeVariant, out var accent));
        Assert.True(pill.TryFindResource("Overlay.Hover", pill.ActualThemeVariant, out var hover));
        Assert.Same(accent, pill.Foreground);
        Assert.Same(accent, pill.BorderBrush);
        Assert.Same(hover, pill.Background);

        pill.IsChecked = true;
        Headless.Settle();
        var card = menu.Child!;
        Assert.Contains("Current session", card.Texts());
        Assert.Contains("70% left", card.Texts());
        Assert.DoesNotContain("Weekly", card.Texts());
        Assert.Single(card.GetVisualDescendants().OfType<Meter>(), bar => bar.IsEffectivelyVisible);

        // Then the week, as it stood a few minutes ago: its time is up since, so all of it is left, in green, until the next report says otherwise.
        var week = now.AddMinutes(-1);
        _store.SaveUsage(new PlanUsage(new UsageWindow(0.3, session), new UsageWindow(0.85, week), now.AddMinutes(-5)));
        await Headless.Until(() => card.Texts().Contains("Weekly"), "the week");
        Assert.True(card.TryFindResource("Overlay.Success", card.ActualThemeVariant, out var success));
        Assert.True(card.TryFindResource("Cid.SuccessText", card.ActualThemeVariant, out var successText));
        Assert.Contains("100% left", card.Texts());
        Assert.Contains($"Reset {week.ToLocalTime().ToString("ddd HH:mm", CultureInfo.InvariantCulture)}", card.Texts());
        Assert.Same(successText, card.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Text == "100% left").Foreground);
        var weekly = card.GetVisualDescendants().OfType<Meter>().Where(bar => bar.IsEffectivelyVisible).Last();
        Assert.Equal(1, weekly.Value, 6);
        Assert.Same(success, weekly.Fill);

        // The pill stays with the session.
        Assert.Same(accent, pill.Foreground);
        Headless.Picture(window, "usage-week-reset");

        // Below 40 % of the session left it turns orange, while the week is fine.
        _store.SaveUsage(new PlanUsage(new UsageWindow(0.7, session), null, now.AddMinutes(-1)));
        await Headless.Until(() => pill.Texts().Contains("30%"), "the session at 30 %");
        Assert.True(pill.TryFindResource("Overlay.Warning", pill.ActualThemeVariant, out var warning));
        Assert.True(pill.TryFindResource("Cid.WarningText", pill.ActualThemeVariant, out var warningText));
        Assert.True(pill.TryFindResource("Overlay.WarningSurface", pill.ActualThemeVariant, out var warningSurface));
        Assert.Equal(UsageLevel.Fine, page.Usage.Week.Level);
        Assert.Same(warningText, pill.Foreground);
        Assert.Same(warning, pill.BorderBrush);
        Assert.Same(warningSurface, pill.Background);

        window.Close();
        await widget.StopAsync(default);
    });

    [Fact]
    public Task A_run_started_here_keeps_what_Claude_Code_reports_of_the_plan_and_the_pill_shows_it() => Headless.Run(async () =>
    {
        // Claude Code, played at claude_path: with a step of the analyst it reports the limits of the plan, works on until
        // the test lets it take the next step, reports them again with that, and ends.
        var resets = DateTimeOffset.Now.AddMinutes(42).ToUnixTimeSeconds();
        var next = Path.Combine(_root, "next-step");
        var claude = PlayedClaude(
            Path.Combine(_root, "claude"),
            Report(0.82),
            next,
            Report(0.9),
            """{"type":"result","subtype":"success","is_error":false,"result":"done","total_cost_usd":0}""");
        Directory.CreateDirectory(_store.Home);
        File.WriteAllText(_store.ConfigPath, $$"""{ "claude_path": {{System.Text.Json.JsonSerializer.Serialize(claude)}} }""");
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });

        // The agents are those the widget makes itself, and not played ones.
        var widget = Widget(claudeCode: true);
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        var page = widget.Page;
        var pill = window.GetVisualDescendants().OfType<ToggleButton>().Single(button => button.Name == "UsageButton");
        Assert.False(pill.IsEffectivelyVisible);

        try
        {
            // The pill comes with the first step of the agent, while the run works.
            await page.StartAsync(_repo, "Add a greeting");
            await Headless.Until(() => pill.IsEffectivelyVisible, "the pill", () => File.Exists(_store.UsagePath) ? File.ReadAllText(_store.UsagePath) : "No usage.json.");
            Assert.Contains("18%", pill.Texts());
            Assert.Contains("42m", pill.Texts());
            Assert.Equal(18, _store.LoadUsage()!.Session!.Left);
            Assert.True(page.Runs.Single().IsActive);

            // Under the pointer it dims a little and keeps its color; its tip says what it is.
            Assert.True(pill.TryFindResource("Cid.DangerText", pill.ActualThemeVariant, out var danger));
            Assert.Equal("Usage of your Claude plan", ToolTip.GetTip(pill));
            window.MouseMove(pill.TranslatePoint(new Point(pill.Bounds.Width / 2, pill.Bounds.Height / 2), window)!.Value);
            Headless.Settle();
            Assert.True(pill.IsPointerOver);
            Assert.Equal(0.85, pill.Opacity, 6);
            Assert.Same(danger, pill.Foreground);
            window.MouseMove(new Point(20, 600));
            Headless.Settle();
            Assert.Equal(1, pill.Opacity, 6);

            // The next step of the agent reports again, and the pill follows by itself while the run works on.
            File.WriteAllText(next, "");
            await Headless.Until(() => pill.Texts().Contains("10%"), "the report of the next step");
        }
        finally
        {
            File.WriteAllText(next, "");
        }

        // The played analyst returns nothing to go on with; the run ends there, and its last report stands.
        await Headless.Until(() => page.Runs.All(run => !run.IsActive), "the end of the run");
        Headless.Settle();
        Assert.Equal(10, _store.LoadUsage()!.Session!.Left);
        Assert.Contains("10%", pill.Texts());
        window.Close();
        await widget.StopAsync(default);

        string Report(double used) =>
            """{"type":"rate_limit_event","rate_limit_info":{"status":"allowed","resetsAt":RESETS,"rateLimitType":"five_hour","unifiedWindows":{"five_hour":{"utilization":USED,"resetsAt":RESETS,"status":"allowed"}}}}"""
                .Replace("RESETS", resets.ToString(CultureInfo.InvariantCulture))
                .Replace("USED", used.ToString(CultureInfo.InvariantCulture));
    });

    /// <summary>
    /// Claude Code, played by a script at <c>claude_path</c>: it writes the lines given as its stream,
    /// whatever it is asked. Like Claude Code it reads its stdin all along, in the background, so
    /// that the prompt goes in whole while it works; that ends once stdin is closed after the result.
    /// A line that is not JSON names a file: there the agent works until the file is there, as
    /// between two of its steps.
    /// </summary>
    private static string PlayedClaude(string folder, params string[] lines)
    {
        Directory.CreateDirectory(folder);
        if (OperatingSystem.IsWindows())
        {
            var batch = Path.Combine(folder, "claude.cmd");
            File.WriteAllLines(batch, ["@echo off", "start \"\" /b more >nul", .. lines.SelectMany((line, i) => line.StartsWith('{') ? ["echo " + line] : Wait(line, i))]);
            return batch;

            static string[] Wait(string file, int i) => [$":wait{i}", $"if exist \"{file}\" goto step{i}", "ping -n 2 127.0.0.1 >nul", $"goto wait{i}", $":step{i}"];
        }

        // Without job control a command in the background reads /dev/null, unless it is told to read stdin.
        var script = Path.Combine(folder, "claude");
        File.WriteAllLines(script, ["#!/bin/sh", "exec 3<&0", "cat <&3 >/dev/null &", .. lines.Select(line => line.StartsWith('{') ? $"printf '%s\\n' '{line}'" : $"while [ ! -e '{line}' ]; do sleep 0.2; done")]);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }

    [Theory]
    [InlineData("Dark")]
    [InlineData("Light")]
    public Task The_pill_and_its_menu_take_the_color_of_what_is_left_in_the_dark_and_the_light_look(string look) => Headless.Run(async () =>
    {
        var variant = look == "Light" ? ThemeVariant.Light : ThemeVariant.Dark;
        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        window.RequestedThemeVariant = variant;
        Headless.Settle();
        var page = widget.Page;
        var pill = window.GetVisualDescendants().OfType<ToggleButton>().Single(button => button.Name == "UsageButton");
        var menu = window.GetVisualDescendants().OfType<Popup>().Single(popup => popup.Name == "UsageMenu");
        Assert.Equal(variant, pill.ActualThemeVariant);

        // Each level of the session, with the week a level apart, as one sets them by hand in usage.json.
        // Text takes the colours for text, which keep their contrast in either look; edges and bars keep the theme's.
        (double Used, string Left, string Color, string Text, string Surface, string Name)[] levels =
        [
            (0.85, "15", "Overlay.Danger", "Cid.DangerText", "Overlay.DangerSurface", "danger"),
            (0.65, "35", "Overlay.Warning", "Cid.WarningText", "Overlay.WarningSurface", "warning"),
            (0.45, "55", "Overlay.Accent", "Overlay.Accent", "Overlay.Hover", "neutral"),
            (0.1, "90", "Overlay.Success", "Cid.SuccessText", "Overlay.SuccessSurface", "fine"),
        ];
        for (var i = 0; i < levels.Length; i++)
        {
            var (used, left, color, text, surface, name) = levels[i];
            var week = levels[(i + 2) % levels.Length];
            var now = DateTimeOffset.Now;
            WriteUsage($$"""
                {
                  "session": { "used": {{used}}, "resets_at": "{{now.AddMinutes(42):O}}" },
                  "week": { "used": {{week.Used}}, "resets_at": "{{now.AddDays(3):O}}" },
                  "reported_at": "{{now:O}}"
                }
                """);
            await Headless.Until(() => pill.Texts().Contains($"{left}%"), $"the session at {left} %");

            Assert.True(pill.TryFindResource(color, variant, out var brush));
            Assert.True(pill.TryFindResource(text, variant, out var textBrush));
            Assert.True(pill.TryFindResource(surface, variant, out var tint));
            Assert.True(pill.TryFindResource(week.Color, variant, out var weekBrush));
            Assert.True(pill.TryFindResource(week.Text, variant, out var weekText));
            Assert.Same(textBrush, pill.Foreground);
            Assert.Same(brush, pill.BorderBrush);
            Assert.Same(tint, pill.Background);
            Assert.Same(textBrush, pill.GetVisualDescendants().OfType<TextBlock>().Single(block => block.Text == $"{left}%").Foreground);
            Assert.Same(textBrush, pill.GetVisualDescendants().OfType<Meter>().Single().Fill);

            pill.IsChecked = true;
            Headless.Settle();
            var card = menu.Child!;
            Assert.Equal(variant, card.ActualThemeVariant);
            Assert.Same(textBrush, card.GetVisualDescendants().OfType<TextBlock>().Single(block => block.Text == $"{left}% left").Foreground);
            Assert.Same(weekText, card.GetVisualDescendants().OfType<TextBlock>().Single(block => block.Text == $"{week.Left}% left").Foreground);
            Assert.Equal(new[] { brush, weekBrush }, card.GetVisualDescendants().OfType<Meter>().Select(bar => (object?)bar.Fill));
            Headless.Picture(window, $"usage-{name}-{look.ToLowerInvariant()}");
            pill.IsChecked = false;
            Headless.Settle();
        }

        // The session's time is up, and no week was reported: all of it is left, in green, with no time on the pill and no week in the menu.
        var then = DateTimeOffset.Now.AddMinutes(-3);
        WriteUsage($$"""{ "session": { "used": 0.85, "resets_at": "{{then:O}}" }, "reported_at": "{{then.AddMinutes(-30):O}}" }""");
        await Headless.Until(() => !page.Usage.HasWeek, "the report without a week");
        Assert.True(pill.TryFindResource("Cid.SuccessText", variant, out var success));
        Assert.Contains("100%", pill.Texts());
        Assert.DoesNotContain("·", pill.Texts());
        Assert.Same(success, pill.Foreground);
        pill.IsChecked = true;
        Headless.Settle();
        Assert.Contains($"Reset at {then.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture)}", menu.Child!.Texts());
        Assert.Contains("100% left", menu.Child!.Texts());
        Assert.DoesNotContain("Weekly", menu.Child!.Texts());
        Headless.Picture(window, $"usage-reset-{look.ToLowerInvariant()}");

        window.Close();
        await widget.StopAsync(default);

        void WriteUsage(FormattableString json)
        {
            Directory.CreateDirectory(_store.Home);
            File.WriteAllText(_store.UsagePath, json.ToString(CultureInfo.InvariantCulture));
        }
    });

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-0.2, 0)]
    [InlineData(double.NaN, 0)]
    // 1 % of the bar on the pill is less than half a pixel: it shows as a dot as wide as the bar is high.
    [InlineData(0.01, 6)]
    [InlineData(0.1, 6)]
    [InlineData(0.5, 22)]
    [InlineData(1, 44)]
    [InlineData(1.5, 44)]
    public void A_bar_is_filled_as_far_as_is_left_and_anything_left_shows_at_least_as_a_dot(double value, double filled) =>
        Assert.Equal(filled, Meter.Filled(value, 44, 6), 6);

    [Fact]
    public Task Runs_at_work_are_grouped_by_their_repository_and_what_needs_you_names_its_own() => Headless.Run(async () =>
    {
        // A second project beside the first, which the settings do not name: its runs are started at a terminal.
        var meerkat = Path.Combine(_root, "meerkat");
        TestRepository.CopyTo(meerkat);
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });

        // Two runs at work in the one and one in the other, as a cid in a terminal would have written
        // them. The one in the other spoke between the two. The other also has a run that was done
        // this morning, which waits behind the clock.
        var now = DateTimeOffset.Now;
        var updates = await AtWork(_repo, "Updates: check once a day", "Reading the updater", now.AddMinutes(-3));
        var widgets = await AtWork(meerkat, "Widgets: snap them to the grid", "Reading the layout", now.AddMinutes(-2));
        await AtWork(_repo, "Backups: keep the last seven", "Counting the backups", now.AddMinutes(-1));
        var docs = await Pipeline.CreateRunAsync(_store, new CidConfig(), meerkat, "Docs: say how to install it", default);
        docs.Status = RunStatus.Done;
        docs.CreatedAt = now.AddHours(-3);
        foreach (var stage in docs.Stages)
        {
            stage.Status = StageStatus.Done;
            stage.Round = 1;
        }

        _store.Save(docs);

        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View, height: 760);
        var page = widget.Page;
        await Headless.Until(() => page.Runs.Count == 4, "the runs on disk");
        Assert.Equal(["Docs: say how to install it"], page.Earlier.Select(run => run.Task));

        // The runs at work are grouped by their repository, each part under its name: first the one
        // whose run spoke last, and in each the runs in the order of the list.
        Assert.True(page.ShowsRepositories);
        Assert.Empty(page.Attention);
        Assert.False(page.ShowsWorkingHeading);
        Assert.Equal(["Backups: keep the last seven", "Widgets: snap them to the grid", "Updates: check once a day"], page.Working.Select(run => run.Task));
        Assert.Equal(["repo", "meerkat"], page.WorkingGroups.Select(group => group.Name));
        var repo = page.WorkingGroups[0];
        var other = page.WorkingGroups[1];
        Assert.Equal((2, true), (repo.Count, repo.ShowsHeading));
        Assert.Equal((1, true), (other.Count, other.ShowsHeading));
        Assert.Equal(["Backups: keep the last seven", "Updates: check once a day"], repo.Runs.Select(run => run.Task));
        Assert.Equal(widgets.RepoPath, other.Path);

        // The rows at work do not name it again: their heading does. (The field above names the
        // repository a run is started in, so only the list is read.)
        Assert.DoesNotContain(page.Runs, run => run.NamesRepository);
        var list = window.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "RunList");
        var lines = list.Texts().Split('\n');
        Assert.Contains("repo", lines);
        Assert.Contains("meerkat", lines);
        Assert.Contains("Reading the layout", lines);
        Headless.Picture(window, "list-grouped");

        // The older run in the first repository speaks: it comes first in its part, which stays first.
        updates.Stage(StageId.Analysis).ActiveSince = DateTimeOffset.Now;
        updates.Stage(StageId.Analysis).Activity = ["Reading the updater", "Reading the schedule"];
        _store.Save(updates);
        await Headless.Until(() => page.Working[0].Task == "Updates: check once a day", "the run that spoke to come first");
        Assert.Same(repo, page.WorkingGroups[0]);
        Assert.Equal(["Updates: check once a day", "Backups: keep the last seven"], repo.Runs.Select(run => run.Task));

        // Then the run in the other repository speaks, and its part comes first.
        widgets.Stage(StageId.Analysis).ActiveSince = DateTimeOffset.Now;
        widgets.Stage(StageId.Analysis).Activity = ["Reading the layout", "Reading the grid"];
        _store.Save(widgets);
        await Headless.Until(() => page.Working[0].Task == "Widgets: snap them to the grid", "the run in the other repository to come first");
        Assert.Equal(["meerkat", "repo"], page.WorkingGroups.Select(group => group.Name));
        Assert.Same(other, page.WorkingGroups[0]);
        Assert.Same(repo, page.WorkingGroups[1]);

        // The run in the other repository is interrupted. It needs the user now, and is at the top,
        // which is one part across all repositories: its row names its repository. The list still
        // holds runs of both, so the runs at work keep their heading.
        widgets.Status = RunStatus.Interrupted;
        _store.Save(widgets);
        await Headless.Until(() => page.Attention.Count == 1, "the interrupted run at the top");
        var interrupted = Assert.Single(page.Attention);
        Assert.Equal("Widgets: snap them to the grid", interrupted.Task);
        Assert.True(interrupted.NamesRepository);
        Assert.Same(repo, Assert.Single(page.WorkingGroups));
        Assert.True(repo.ShowsHeading);
        Assert.Equal(2, repo.Count);
        Assert.DoesNotContain(page.Working, run => run.NamesRepository);
        Assert.True(page.ShowsWorkingHeading);
        var attentionList = window.GetVisualDescendants().OfType<ItemsControl>().Single(control => control.Name == "AttentionList");
        Assert.Contains("meerkat", attentionList.Texts().Split('\n'));
        lines = list.Texts().Split('\n');
        Assert.Contains("AT WORK", lines);
        Assert.Contains("repo", lines);
        // The folder before the repository, in the heading and in the row, is an icon of the font of the plugin.
        AssertIconsFromTheFont(window);
        Headless.Picture(window, "list-grouped-attention");

        // The search narrows the list as before. The part of the run it finds stays the part it was,
        // under its heading, as the list holds runs of two repositories while the user types.
        page.Query = "Backups";
        Headless.Settle();
        Assert.Empty(page.Attention);
        Assert.Same(repo, Assert.Single(page.WorkingGroups));
        Assert.Equal(["Backups: keep the last seven"], repo.Runs.Select(run => run.Task));
        Assert.True(repo.ShowsHeading);
        Assert.True(page.ShowsRepositories);
        Assert.False(interrupted.NamesRepository);
        lines = list.Texts().Split('\n');
        Assert.Contains("Backups: keep the last seven", lines);
        Assert.DoesNotContain("Updates: check once a day", lines);
        page.Query = "";
        Headless.Settle();
        Assert.True(interrupted.NamesRepository);
        Assert.Equal(2, repo.Count);
        Assert.Contains("Updates: check once a day", list.Texts().Split('\n'));

        // Once the run in the other repository is aborted, the list holds runs of one again, and
        // looks as if there were no repositories at all. The run that was done there is behind the
        // clock, not in the list, and does not count.
        widgets.Status = RunStatus.Aborted;
        _store.Save(widgets);
        await Headless.Until(() => page.Attention.Count == 0, "the aborted run to go from the list");
        Assert.Equal(["Docs: say how to install it"], page.Earlier.Select(run => run.Task));
        Assert.False(page.ShowsRepositories);
        Assert.False(Assert.Single(page.WorkingGroups).ShowsHeading);
        Assert.False(interrupted.NamesRepository);
        lines = list.Texts().Split('\n');
        Assert.DoesNotContain("repo", lines);
        Assert.DoesNotContain("meerkat", lines);

        // A clone of the first project elsewhere has the same folder name: there, the whole path tells
        // the two apart, and the one whose run spoke last comes first.
        var clone = Path.Combine(_root, "clone", "repo");
        Directory.CreateDirectory(Path.GetDirectoryName(clone)!);
        await new Git(_root).RunAsync(default, "clone", "-q", _repo, clone);
        var copied = await AtWork(clone, "Logs: rotate them daily", "Reading the logs", DateTimeOffset.Now);
        await Headless.Until(() => page.WorkingGroups.Count == 2, "the run in the clone in a part of its own");
        Assert.True(page.ShowsRepositories);
        Assert.Equal([copied.RepoPath, repo.Path], page.WorkingGroups.Select(group => group.Name));
        Assert.Same(repo, page.WorkingGroups[1]);
        Assert.Contains(copied.RepoPath, list.Texts().Split('\n'));

        // A search that leaves runs in only one of them keeps the whole path, while the user types.
        page.Query = "Logs";
        Headless.Settle();
        Assert.Equal(copied.RepoPath, Assert.Single(page.WorkingGroups).Name);
        Assert.Contains(copied.RepoPath, list.Texts().Split('\n'));
        page.Query = "";
        Headless.Settle();
        Assert.Equal(2, page.WorkingGroups.Count);

        window.Close();
        await widget.StopAsync(default);

        async Task<RunState> AtWork(string repository, string task, string activity, DateTimeOffset time)
        {
            var run = await Pipeline.CreateRunAsync(_store, new CidConfig(), repository, task, default);
            run.Status = RunStatus.Running;
            run.CreatedAt = time;
            run.Stage(StageId.Analysis).Status = StageStatus.Running;
            run.Stage(StageId.Analysis).Activity = [activity];
            _store.Save(run);
            return run;
        }
    });

    [Fact]
    public Task An_agent_that_asks_first_is_answered_on_the_page_one_step_at_a_time() => Headless.Run(async () =>
    {
        // Nothing is set for this: the agent meets what the settings of Claude Code leave to the user.
        _agent.Asks = true;
        _agent.Patterns = [];
        _agent.Structure = [];
        _agent.Decisions = [];
        _agent.Notes = [];
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        var page = widget.Page;

        page.TaskText = "Add a greeting";
        page.Start.Execute(null);
        await Open(page, run => run.Prompt is QuestionsPrompt, "the question of the analyst");
        ((QuestionsPrompt)page.Selected!.Prompt!).Submit.Execute(null);
        await Headless.Until(() => page.Selected?.Prompt is PlanPrompt, "the plan");

        // An analyst that names no pattern and no code that has outgrown its place gets no header for them on the card.
        Assert.Contains("Write greeting.txt with the word hello", window.Texts());
        Assert.DoesNotContain("PATTERNS IT FOLLOWS", window.Texts());
        Assert.DoesNotContain("CODE THAT HAS OUTGROWN ITS PLACE", window.Texts());

        // Nor for decisions or details it does not have, as in the analysis of a run older than they are.
        Assert.DoesNotContain("DECISIONS", window.Texts());
        Assert.DoesNotContain("Details for the implementer", window.Texts());
        Assert.False(window.GetVisualDescendants().OfType<Control>().Single(control => control.Name == "PlanDetails").IsEffectivelyVisible);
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
        // A change of the worktree can be allowed for the rest of the run.
        Assert.True(write.CanAllowEdits);
        Assert.True(window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "AllowEditsButton").IsEffectivelyVisible);
        Headless.Picture(window, "permission");
        write.AllowEdits.Execute(null);

        // The next step is asked for by itself: one answer is no answer for what follows.
        await Headless.Until(() => page.Selected?.Prompt is PermissionPrompt next && next != write, "the question before the command");
        var command = (PermissionPrompt)page.Selected!.Prompt!;
        Assert.Equal("Bash", command.Tool);
        Assert.False(command.CanAllowEdits);
        Assert.False(window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "AllowEditsButton").IsEffectivelyVisible);
        Assert.Contains("dotnet test tests/Greeting.Tests --no-build", window.Texts());

        // Why not is said in the field below the conversation, which says that it refuses.
        Assert.Equal("Or say why not; the agent is told …", page.Selected.Placeholder);
        page.Selected.Draft = "No test run on this machine.";
        page.Selected.Send.Execute(null);

        await Headless.Until(() => page.Selected?.Prompt is PublishPrompt, "the pull request", () => $"{page.Selected?.State.Status}: {page.Selected?.State.Error}");
        Assert.Equal([new PermissionAnswer(true, ForTheRun: true), new PermissionAnswer(false, "No test run on this machine.")], _agent.Answers);
        Assert.Contains(
            _store.ReadJournal(page.Selected!.Id),
            entry => entry.Kind == JournalKind.Human
                     && entry.Text == "Did not allow the implementation agent to use Bash: Run the tests. Said why: No test run on this machine.");

        // Both answers stay in the conversation as lines between the bubbles: steps of the run, not
        // decisions. Approving the plan still is one.
        var items = page.Selected.Conversation.Items;
        Assert.Contains(
            items.OfType<NoteMessage>(),
            note => note.Text == "Allowed the implementation agent to use Write: greeting.txt, and to change files from now on without asking.");
        Assert.Contains(
            items.OfType<NoteMessage>(),
            note => note.Text.StartsWith("Did not allow the implementation agent to use Bash: Run the tests", StringComparison.Ordinal)
                    && note.Text.EndsWith("No test run on this machine.", StringComparison.Ordinal));
        Assert.DoesNotContain(items.OfType<DecisionMessage>(), decision => decision.Text.Contains("agent to use"));
        Assert.Contains(items.OfType<DecisionMessage>(), decision => decision is { Text: "Approved the plan.", IsYours: true });
        ((PublishPrompt)page.Selected.Prompt!).KeepLocal.Execute(null);
        await Headless.Until(() => page.Selected?.State.Status == RunStatus.Done, "the end of the run");
    });

    [Fact]
    public Task What_is_written_below_a_run_answers_what_it_asks_and_after_its_end_asks_for_more() => Headless.Run(async () =>
    {
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View, width: 900);
        var page = widget.Page;
        page.TaskText = "Add a greeting";
        page.Start.Execute(null);

        // One question: what is written below is the answer in the user's own words.
        var run = await Open(page, started => started.Prompt is QuestionsPrompt, "the question of the analyst");
        Assert.Equal("Or write your own answer …", run.Placeholder);
        Assert.False(run.Send.CanExecute(null));
        run.Draft = "Good morning";
        run.Send.Execute(null);
        Assert.Equal("", run.Draft);

        // To the plan it says what should be different, and the analyst plans again.
        await Headless.Until(() => run.Prompt is PlanPrompt, "the plan");
        Assert.Contains(run.Conversation.Items.OfType<YourMessage>(), message => message.Text == "Good morning");
        Assert.Equal("Or say what should be different in the plan …", run.Placeholder);
        run.Draft = "Write it in upper case";
        run.Send.Execute(null);
        await Headless.Until(() => _agent.Calls.Count(call => call == "analysis") == 3 && run.Prompt is PlanPrompt, "the plan made again");
        Assert.Contains(run.Conversation.Items.OfType<YourMessage>(), message => message.Text.Contains("Write it in upper case"));
        ((PlanPrompt)run.Prompt!).Approve.Execute(null);
        await Headless.Until(() => run.Prompt is PublishPrompt, "the pull request", () => $"{run.State.Status}: {run.State.Error} after {string.Join(", ", _agent.Calls)}");
        ((PublishPrompt)run.Prompt!).KeepLocal.Execute(null);
        await Headless.Until(() => run.Kind == RunKind.Done, "the end of the run");

        // Once it is done, what is written takes it up again: the implementer does it, and says so in the conversation.
        Assert.True(run.ShowsInput);
        run.Draft = "Say it twice";
        run.Send.Execute(null);
        await Headless.Until(
            () => run.Kind == RunKind.Done && _agent.Calls.Count(call => call == "fix") == 2,
            "the run taken up again",
            () => $"{run.State.Status}: {run.State.Error} after {string.Join(", ", _agent.Calls)}");
        Assert.Contains(run.Conversation.Items.OfType<YourMessage>(), message => message.Text == "Say it twice");
        Assert.IsType<AgentMessage>(run.Conversation.Items[^1]);
        Assert.Equal("Implementer", ((AgentMessage)run.Conversation.Items[^1]).Name);
        Headless.Picture(window, "chat-follow-up");

        window.Close();
        await widget.StopAsync(default);
    });

    [Theory]
    [InlineData("Dark")]
    [InlineData("Light")]
    public Task Every_control_has_a_name_for_screen_readers_and_every_text_keeps_its_contrast_on_the_way_through_a_run(string look) => Headless.Run(async () =>
    {
        var variant = look == "Light" ? ThemeVariant.Light : ThemeVariant.Dark;
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View, width: 900);
        window.RequestedThemeVariant = variant;
        // The shell lays the surface of its theme behind the page.
        window.Background = widget.View.TryFindResource("Overlay.Surface", variant, out var surface) ? (IBrush)surface! : null;
        var page = widget.Page;
        var found = new List<string>();
        void Check(string where)
        {
            Headless.Settle();
            found.AddRange(Accessibility.Unnamed(window).Select(what => $"{where}: no name: {what}"));
            found.AddRange(Accessibility.Faint(window, variant).Select(what => $"{where}: {what}"));
        }

        Check("the empty page");
        page.TaskText = "Add a greeting";
        page.Start.Execute(null);
        var run = await Open(page, started => started.Prompt is QuestionsPrompt, "the question of the analyst");
        Check("the question");
        ((QuestionsPrompt)run.Prompt!).Submit.Execute(null);
        await Headless.Until(() => run.Prompt is PlanPrompt, "the plan");
        Check("the plan");
        ((PlanPrompt)run.Prompt!).Approve.Execute(null);
        await Headless.Until(() => run.Prompt is PublishPrompt, "the pull request", () => $"{run.State.Status}: {run.State.Error} after {string.Join(", ", _agent.Calls)}");
        Check("the pull request");
        ((PublishPrompt)run.Prompt!).KeepLocal.Execute(null);
        await Headless.Until(() => run.Kind == RunKind.Done, "the end of the run");
        Check("the end");
        page.NewRun();
        Check("the list of runs");

        Assert.True(found.Count == 0, string.Join("\n", found.Distinct()));
        window.Close();
        await widget.StopAsync(default);
    });

    [Theory]
    [InlineData(900)]
    [InlineData(640)]
    [InlineData(460)]
    public Task The_head_of_a_run_keeps_its_parts_apart_however_narrow_the_page(double width) => Headless.Run(async () =>
    {
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View, width: 900);
        var page = widget.Page;
        page.TaskText = "Turn what a person finds after a run has ended into a rule that the agents keep from then on";
        page.Start.Execute(null);
        var run = await Open(page, started => started.Prompt is QuestionsPrompt, "the question of the analyst");
        ((QuestionsPrompt)run.Prompt!).Submit.Execute(null);
        await Headless.Until(() => run.Prompt is PlanPrompt, "the plan");
        ((PlanPrompt)run.Prompt!).Approve.Execute(null);
        await Headless.Until(() => run.Prompt is PublishPrompt, "the pull request", () => $"{run.State.Status}: {run.State.Error} after {string.Join(", ", _agent.Calls)}");
        ((PublishPrompt)run.Prompt!).KeepLocal.Execute(null);
        await Headless.Until(() => run.Kind == RunKind.Done, "the end of the run");
        window.Width = width;
        Headless.Settle();

        Rect Of(Control control) => new(control.TranslatePoint(default, window)!.Value, control.Bounds.Size);
        var head = window.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "Head");
        var state = Of(head.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "State"));
        var heading = Of(head.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Name == "Heading"));
        // Measured by its texts, which run on past the bounds of their panel where it is too narrow for them.
        var where = head.GetVisualDescendants().OfType<Control>().Single(control => control.Name == "Where")
            .GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible).Select(Of).ToList();
        var line = head.GetVisualDescendants().OfType<Panel>().Single(panel => panel.Name == "StageLine");
        var stages = line.Children.OfType<ContentControl>().Where(stage => stage.IsVisible).Select(Of).ToList();
        var links = line.Children.OfType<Border>().Where(link => link.IsVisible).Select(Of).ToList();
        Headless.Picture(window, $"head-{width}");

        // The title and the line of the branch end before the state, which stays whole.
        Assert.True(heading.Right <= state.Left, $"the title ends at {heading.Right}, the state begins at {state.Left}");
        Assert.True(where.Max(text => text.Right) <= state.Left, $"the line of the branch ends at {where.Max(text => text.Right)}, the state begins at {state.Left}");
        Assert.True(where.Max(text => text.Right) <= Of(head).Right, "the line of the branch ends within the head");
        Assert.True(state.Right <= Of(head).Right, $"the state ends at {state.Right}, the head at {Of(head).Right}");

        // Each stage keeps a link of its own to the next, and the last ends within the line.
        Assert.All(line.Children.OfType<ContentControl>().Where(stage => stage.IsVisible), stage => Assert.NotNull(stage.Content));
        Assert.Equal(stages.Count - 1, links.Count);
        for (var i = 0; i < links.Count; i++)
        {
            Assert.True(stages[i].Right <= links[i].Left && links[i].Right <= stages[i + 1].Left, $"stage {i + 1} ends at {stages[i].Right}, the next begins at {stages[i + 1].Left}");
            // The least link is 28 wide; the layout rounds each edge to a whole pixel.
            Assert.True(stages[i + 1].Left - stages[i].Right >= 27, $"stage {i + 1} is {stages[i + 1].Left - stages[i].Right} from the next");
            Assert.True(links[i].Width >= 8, $"the link after stage {i + 1} is {links[i].Width} wide");
        }

        Assert.True(stages[^1].Right <= Of(line).Right + 0.5, $"the last stage ends at {stages[^1].Right}, the line at {Of(line).Right}");

        // Where there is room, no caption of a stage is cut short; where there is not, the widest is.
        var cut = line.GetVisualDescendants().OfType<TextBlock>().Where(text => text.IsEffectivelyVisible && text.TextLayout.TextLines.Any(row => row.HasCollapsed)).Select(text => text.Text).ToList();
        if (width >= 900) Assert.Empty(cut);
        else if (width <= 460) Assert.Contains(run.Line.OfType<StageRow>().Select(stage => stage.Caption).MaxBy(caption => caption.Length), cut);

        window.Close();
        await widget.StopAsync(default);
    });

    [Fact]
    public Task The_pictures_the_implementer_looked_at_show_in_its_message_and_one_goes_along_with_what_the_user_writes_about_it() => Headless.Run(async () =>
    {
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        _agent.LooksAtPictures = true;
        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View, width: 900);
        var page = widget.Page;
        page.TaskText = "Show the usage as a pill";
        page.Start.Execute(null);

        var run = await Open(page, started => started.Prompt is QuestionsPrompt, "the question of the analyst");
        ((QuestionsPrompt)run.Prompt!).Submit.Execute(null);
        await Headless.Until(() => run.Prompt is PlanPrompt, "the plan");
        ((PlanPrompt)run.Prompt!).Approve.Execute(null);
        await Headless.Until(() => run.Prompt is PublishPrompt, "the pull request", () => $"{run.State.Status}: {run.State.Error} after {string.Join(", ", _agent.Calls)}");
        ((PublishPrompt)run.Prompt!).KeepLocal.Execute(null);
        await Headless.Until(() => run.Kind == RunKind.Done, "the end of the run");

        // The implementer's message shows what it looked at, with what it shows and what was checked on it.
        const string caption = "The pill in the light look. Checked: the percentage is readable.";
        var message = run.Conversation.Items.OfType<AgentMessage>().Single(said => said.HasPictures);
        Assert.True(message.IsImplementer);
        var picture = Assert.Single(message.Pictures);
        Assert.Equal(("pill.png", caption), (picture.Name, picture.Caption));
        Headless.Settle();
        Assert.Contains(caption, window.Texts());
        var shown = window.GetVisualDescendants().OfType<Image>().Single(image => image.Name == "Picture" && image.IsEffectivelyVisible);
        Assert.NotNull(shown.Source);
        var reply = window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "ReplyToPicture");
        Assert.True(reply.IsEffectivelyVisible);
        Assert.Equal("Reply to pill.png", AutomationProperties.GetName(reply));
        shown.BringIntoView();
        Headless.Picture(window, "pictures");

        // Reply takes it along: the field shows it, and it can be taken away again.
        reply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Headless.Settle();
        Assert.True(run.IsReplying);
        Assert.Contains("About pill.png ×", window.Texts());
        var about = window.GetVisualDescendants().OfType<ItemsControl>().Single(items => items.Name == "Replying");
        about.GetVisualDescendants().OfType<Button>().First().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.False(run.IsReplying);
        reply.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        // What is written then goes to the implementer with the picture, and stands in the conversation with it.
        run.Draft = "The text is too faint.";
        run.Send.Execute(null);
        Assert.False(run.IsReplying);
        await Headless.Until(() => _agent.Asked.Count > 0, "the round of what was asked");
        Assert.Contains("The text is too faint.", _agent.Asked[0]);
        Assert.Contains(picture.Path, _agent.Asked[0]);
        await Headless.Until(() => !run.IsRunning, "the end of the round");
        var mine = run.Conversation.Items.OfType<YourMessage>().Last();
        Assert.Equal("The text is too faint.", mine.Text);
        Assert.Equal(picture.Path, Assert.Single(mine.Images).Path);

        window.Close();
        await widget.StopAsync(default);
    });

    [Fact]
    public Task The_lesson_in_what_is_found_after_the_end_is_kept_as_a_rule_on_the_page_in_the_users_words_or_not_at_all() => Headless.Run(async () =>
    {
        const string lesson = "Decide on the state on disk, not on what a list still shows.";
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        _agent.Lesson = lesson;
        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View, width: 900);
        var page = widget.Page;
        page.TaskText = "Add a greeting";
        page.Start.Execute(null);

        var run = await Open(page, started => started.Prompt is QuestionsPrompt, "the question of the analyst");
        ((QuestionsPrompt)run.Prompt!).Submit.Execute(null);
        await Headless.Until(() => run.Prompt is PlanPrompt, "the plan");
        ((PlanPrompt)run.Prompt!).Approve.Execute(null);
        await Headless.Until(() => run.Prompt is PublishPrompt, "the pull request", () => $"{run.State.Status}: {run.State.Error} after {string.Join(", ", _agent.Calls)}");
        ((PublishPrompt)run.Prompt!).KeepLocal.Execute(null);
        await Headless.Until(() => run.Kind == RunKind.Done, "the end of the run");

        // Written to after its end, the implementer fixes what was found and proposes the lesson in it: a card asks whether to keep it.
        run.Draft = "It still writes the greeting twice.";
        run.Send.Execute(null);
        await Headless.Until(() => run.Prompt is RulePrompt, "the rule", () => $"{run.State.Status}: {run.State.Error} after {string.Join(", ", _agent.Calls)}");
        var rule = (RulePrompt)run.Prompt!;
        Assert.Equal((lesson, lesson), (rule.Proposal, rule.Text));
        Assert.Contains("RULE · WAITS FOR YOU", window.Texts());
        Assert.Contains("Keep this as a rule for this repository?", window.Texts());
        Assert.Contains("It goes into .cid/rules.md on the branch of this run", window.Texts());
        Assert.Equal(lesson, window.GetVisualDescendants().OfType<TextBox>().Single(box => box.Name == "RuleText").Text);
        Assert.Equal(("Implementer", Texts.RuleQuestion), (run.Speaker, run.Preview));

        // What is written meanwhile waits for the decision: the field says so, and it goes to the run, not to the card.
        Assert.Equal("What you write now is done once you have decided on the rule …", run.Placeholder);
        Headless.Picture(window, "rule");

        // Without words there is nothing to keep. In words of the user's own, it is kept as they put it.
        rule.Text = "  ";
        Assert.False(rule.Keep.CanExecute(null));
        rule.Text = "Decide on what is on disk, never on what a list still shows.";
        Assert.True(rule.Keep.CanExecute(null));
        rule.Keep.Execute(null);

        // The fix and the rule are reviewed and written up, and the pull request is asked about again.
        await Headless.Until(() => run.Prompt is PublishPrompt, "the pull request after the rule", () => $"{run.State.Status}: {run.State.Error} after {string.Join(", ", _agent.Calls)}");
        ((PublishPrompt)run.Prompt!).KeepLocal.Execute(null);
        await Headless.Until(() => run.Kind == RunKind.Done, "the end after the rule");
        var git = new Git(_repo);
        var branch = run.State.Branch;
        var kept = await git.RunAsync(default, "show", $"{branch}:.cid/rules.md");
        Assert.Contains("- Decide on what is on disk, never on what a list still shows.\n", kept);
        Assert.DoesNotContain(lesson, kept);
        Assert.Equal("Keep as a rule for this repository: Decide on what is on disk, never on what a list still shows.", await git.LineAsync(default, "log", "-1", "--format=%s", branch));
        Assert.Contains(run.Conversation.Items.OfType<QuestionMessage>(), question => question.Heading == "Question · a rule for this repository" && question.Why == lesson);
        Assert.Contains(run.Conversation.Items.OfType<DecisionMessage>(), decision => decision.Text == "Keep it as a rule for this repository: Decide on what is on disk, never on what a list still shows.");

        // Declined, nothing is written: the rules on the branch stay as they were, and the last commit is the fix.
        run.Draft = "And it forgets the full stop.";
        run.Send.Execute(null);
        await Headless.Until(() => run.Prompt is RulePrompt, "the second rule", () => $"{run.State.Status}: {run.State.Error} after {string.Join(", ", _agent.Calls)}");
        ((RulePrompt)run.Prompt!).Decline.Execute(null);
        await Headless.Until(() => run.Prompt is PublishPrompt, "the pull request after declining", () => $"{run.State.Status}: {run.State.Error} after {string.Join(", ", _agent.Calls)}");
        ((PublishPrompt)run.Prompt!).KeepLocal.Execute(null);
        await Headless.Until(() => run.Kind == RunKind.Done, "the end after declining");
        Assert.Equal(kept, await git.RunAsync(default, "show", $"{branch}:.cid/rules.md"));
        Assert.Equal("Do what was asked", await git.LineAsync(default, "log", "-1", "--format=%s", branch));
        Assert.Contains(run.Conversation.Items.OfType<DecisionMessage>(), decision => decision.Text == "Do not keep it as a rule.");
        Assert.False(File.Exists(Path.Combine(_repo, ".cid", "rules.md")));

        window.Close();
        await widget.StopAsync(default);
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
        // The choice shows as a ring with a dot, the others as an empty ring: glyphs of the font of the plugin.
        var marks = window.GetVisualDescendants()
            .OfType<RadioButton>()
            .Where(radio => radio.IsEffectivelyVisible)
            .ToDictionary(radio => (string)radio.Content!, radio => radio.GetVisualDescendants().OfType<TextBlock>().Single(text => text.Name == "Mark" && text.TemplatedParent == radio));
        Assert.Equal(
            [("Off", Icons.Ring), ("Estimated", Icons.Ring), ("Measured", Icons.RadioOn)],
            marks.Select(mark => (mark.Key, mark.Value.Text)));
        Assert.All(marks.Values, mark => Assert.Equal(Glyphs.Font, mark.FontFamily));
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
        Assert.Equal(["Analyst", "Implementer", "Mutation tester", "Reviewer", "Reviewer of failure paths", "Reviewer, from the second round", "Implementer, after a review", "Mutation tester, after a fix", "Reviewer, of the fixes after the review", "Implementer, at your word", "Implementer, catching up", "Reviewer, after catching up", "Reporter"],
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

        // The switches are left to Meerkat to draw, and so are the fields for the queue after them.
        // Approve all is the first, and it is a setting of cid in the user's configuration, not of the widget.
        Assert.All(page.Options.Take(3), option => Assert.IsType<WidgetToggleOption>(option));
        Assert.Equal(["Queue address", "Queue token"], page.Options.Skip(3).Select(option => Assert.IsType<WidgetTextOption>(option).Title));
        Assert.Equal("Runs", page.OptionsTitle);
        var approveAll = (WidgetToggleOption)page.Options[0];
        Assert.Equal("Approve all", approveAll.Title);
        Assert.False(approveAll.Get());
        approveAll.Set(true);
        Assert.True(CidConfig.ApprovesAll(_store));
        Assert.True(approveAll.Get());
        approveAll.Set(false);
        Assert.False(CidConfig.ApprovesAll(_store));
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task Every_icon_of_the_page_is_in_the_font_the_plugin_brings() => Headless.Run(() =>
    {
        // The font itself, and not one Avalonia falls back to when the resource is missing.
        Assert.True(FontManager.Current.TryGetGlyphTypeface(new Typeface(Glyphs.Font), out var font));
        Assert.Equal("Consider It Done Icons", font!.FamilyName);

        // Every icon the views name is the one the font has under that name, by the table the script
        // wrote along with it, and has a glyph there.
        using var table = new StreamReader(AssetLoader.Open(new Uri("avares://ConsiderItDone.Meerkat/Assets/Fonts/CidIcons.codepoints.txt")));
        var written = table.ReadToEnd()
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd('\r').Split('\t'))
            .ToDictionary(cells => cells[1], cells => int.Parse(cells[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        var icons = typeof(Icons).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral)
            .ToDictionary(field => field.Name, field => char.ConvertToUtf32((string)field.GetRawConstantValue()!, 0));
        Assert.NotEmpty(icons);
        Assert.Equal(written.OrderBy(icon => icon.Key), icons.OrderBy(icon => icon.Key));
        Assert.All(icons, icon => Assert.True(font.CharacterToGlyphMap.TryGetGlyph(icon.Value, out var glyph) && glyph != 0, $"{icon.Key} has no glyph in the font"));

        // The mark of every stage is an icon, each of them another.
        var marks = Enum.GetValues<StageMark>()
            .Where(mark => mark != StageMark.None)
            .Select(mark => (Mark: mark, Icon: Glyphs.OfMark.Convert(mark, typeof(string), null, CultureInfo.InvariantCulture) as string))
            .ToList();
        Assert.All(marks, mark => Assert.False(string.IsNullOrEmpty(mark.Icon), $"{mark.Mark} has no icon"));
        Assert.Equal(marks.Count, marks.Select(mark => mark.Icon).Distinct().Count());
        return Task.CompletedTask;
    });

    [Fact]
    public Task Meerkat_shows_the_icon_of_the_widget_from_its_own_font() => Headless.Run(() =>
    {
        // Meerkat shows it itself, in its own icon font, which has only the icons of its list.
        Assert.True(Application.Current!.TryGetResource("Overlay.IconFont", Application.Current.ActualThemeVariant, out var family));
        Assert.True(FontManager.Current.TryGetGlyphTypeface(new Typeface((FontFamily)family!), out var font));
        Assert.Equal("Meerkat Icons", font!.FamilyName);
        var icon = Widget().Icon;
        Assert.True(font.CharacterToGlyphMap.TryGetGlyph(char.ConvertToUtf32(icon, 0), out var glyph) && glyph != 0, $"U+{(int)icon[0]:X4} is not in Meerkat's icon font");
        return Task.CompletedTask;
    });

    [Fact]
    public void Markdown_keeps_one_number_per_step_and_takes_code_out_of_its_backticks()
    {
        var blocks = Markdown.Parse("Two defects.\n\n1. `Prompts.Fill` replaces **one key** after the other.\n   It goes on here.\n2. A [link](https://example.invalid) and ``a `tick` inside``\n\n- a point\n```\ncid clean --all\n```\nAn unclosed ` stays.");

        Assert.Equal(
            [BlockKind.Paragraph, BlockKind.Item, BlockKind.Item, BlockKind.Item, BlockKind.Code, BlockKind.Paragraph],
            blocks.Select(block => block.Kind));
        Assert.Equal(["", "1.", "2.", "•", "", ""], blocks.Select(block => block.Marker));
        Assert.Equal(
            [new Span("Prompts.Fill", IsCode: true), new Span(" replaces "), new Span("one key", IsStrong: true), new Span(" after the other.\nIt goes on here.")],
            blocks[1].Spans);
        Assert.Equal([new Span("A link and "), new Span("a `tick` inside", IsCode: true)], blocks[2].Spans);
        Assert.Equal("cid clean --all", blocks[4].Code);
        Assert.Equal([new Span("An unclosed ` stays.")], blocks[5].Spans);
    }

    [Fact]
    public Task A_long_message_folds_to_its_beginning_and_code_in_it_is_copied_as_written() => Headless.Run(() =>
    {
        var steps = string.Join("\n", Enumerable.Range(1, 14).Select(i => $"{i}. Defect {i}: `Pipeline.cs:{i * 10}` does not check the run."));
        var prose = new Prose { Folds = true, FontSize = 13, Text = "What I found:\n\n" + steps };
        var window = Headless.Show(new StackPanel { Width = 600, Children = { prose } });

        // Folded, it shows its beginning and the way to the rest.
        Assert.True(prose.IsFolded);
        Assert.True(prose.Bounds.Height < 260);
        var more = prose.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "MoreButton");
        Assert.True(more.IsEffectivelyVisible);
        Assert.Contains("Show more", more.Texts());
        Headless.Picture(window, "prose-folded");
        more.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Headless.Settle();
        Assert.False(prose.IsFolded);
        Assert.True(prose.Bounds.Height > 300);
        Assert.Contains("Show less", more.Texts());

        // Code is a chip, and what is copied has it in its place, without backticks.
        var first = prose.GetVisualDescendants().OfType<ProseText>().First(text => text.Plain.StartsWith("Defect 1:", StringComparison.Ordinal));
        Assert.DoesNotContain("`", window.Texts());
        first.SelectAll();
        Assert.Equal("Defect 1: Pipeline.cs:10 does not check the run.", first.Copied());

        // A short one is shown whole.
        prose.Text = "Nothing changed, as the plan says.";
        Headless.Settle();
        Assert.False(prose.IsFolded);
        Assert.False(more.IsVisible);
        window.Close();
        return Task.CompletedTask;
    });

    [Fact]
    public Task A_run_that_answered_its_task_ends_with_the_answer_and_takes_a_change_after_it() => Headless.Run(async () =>
    {
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Analyse the code", default);
        var answer = "Three defects stand out.\n\n" + string.Join(
            "\n",
            Enumerable.Range(1, 12).Select(i => $"{i}. `Prompts.Fill` (Prompts.cs:{i}) replaces one key after the other, so a value that holds a later key gets it expanded."));
        state.Answer = answer;
        state.Status = RunStatus.Done;
        foreach (var stage in state.Stages)
        {
            stage.Status = stage.Id == StageId.Analysis ? StageStatus.Done : StageStatus.Skipped;
            stage.Round = stage.Id == StageId.Analysis ? 1 : 0;
        }

        _store.Save(state);
        _store.AppendChat(state.Id, new ChatEntry { Time = DateTimeOffset.Now, Stage = StageId.Analysis, Kind = ChatKind.Result, Agent = "analysis", Text = answer });

        var widget = Widget();
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View, width: 900);
        // Behind the clock, the answer is its last word, and that nothing changed.
        await Headless.Until(() => widget.Page.Earlier.Count == 1, "the run on disk");
        var row = widget.Page.Earlier[0];
        Assert.Equal(("Analyst", "Three defects stand out. · nothing changed"), (row.Speaker, row.Preview));
        row.Select.Execute(null);
        await Headless.Until(() => widget.Page.Selected?.Conversation.Items.OfType<AgentMessage>().Any() == true, "the conversation of the run");
        var run = widget.Page.Selected!;

        // It answered: nothing to push, and what is written below asks for a change.
        Assert.Equal(("Answered", "Answered"), (run.OutcomeTitle, run.Chip));
        Assert.Contains("nothing changed", run.OutcomeLine);
        Assert.False(run.CanPublish);
        Assert.True(run.ShowsInput);
        Assert.Contains("Prompts.Fill", window.Texts());
        Assert.DoesNotContain("`", window.Texts());

        // The long answer folds to its beginning.
        var said = window.GetVisualDescendants().OfType<Prose>().Single(prose => prose.Name == "Said");
        Assert.True(said.IsFolded);
        Headless.Picture(window, "answered");

        window.Close();
        await widget.StopAsync(default);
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
        Assert.Contains("Describe a change, or paste an issue.", window.Texts());
        Assert.Contains("Ctrl+Enter sends", window.Texts());
        Headless.Picture(window, "field");

        field.Focus();
        Headless.Settle();
        Assert.True(frame.IsLit);
        widget.Page.TaskText = "Add a greeting";
        Headless.Picture(window, "field-focused");

        // The button to send is an arrow; what it does is its name, and the tooltip names the keys for it.
        var send = window.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "StartButton");
        Assert.Equal("Consider it done (Ctrl+Enter)", ToolTip.GetTip(send));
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

        // The choice outlasts Meerkat: it is stored with the settings and chosen again at the next start,
        // and nothing else of the settings changes with it.
        Assert.Equal(other, _settings.Load<CidSettings>(CidWidget.WidgetId).LastRepository);
        Assert.Equal([_repo, other], _settings.Load<CidSettings>(CidWidget.WidgetId).Repositories);
        window.Close();
        await widget.StopAsync(default);
        var again = Widget();
        await again.StartAsync(default);
        Assert.Equal("other", again.Page.Repository!.Name);
        await again.StopAsync(default);

        // A repository that is no longer among them is not chosen: the first one is.
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo], LastRepository = other });
        var fewer = Widget();
        await fewer.StartAsync(default);
        Assert.Equal("repo", fewer.Page.Repository!.Name);
        await fewer.StopAsync(default);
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

    /// <param name="queue">The queue of the team it speaks to, where the test has one.</param>
    /// <param name="claudeCode">Whether the agents are those the widget makes itself, Claude Code at <c>claude_path</c>, and not the played one.</param>
    private CidWidget Widget(FakeQueue? queue = null, bool claudeCode = false)
    {
        // It reads the disk every third tick: a test need not wait seconds for what it wrote there.
        var widget = new CidWidget(_overlay, _settings, _commands, _app, _store, claudeCode ? null : _ => _agent, new Forges(_gh.RunAsync, _glab.RunAsync), queue is null ? null : new HttpClient(queue))
        {
            Tick = TimeSpan.FromMilliseconds(100),
        };

        // Not the folder of a Meerkat that may be at work on this machine, whose pasted pictures a start would delete.
        widget.Page.PastedDir = Path.Combine(_root, "pasted");
        return widget;
    }

    /// <summary>A picture as a mockup is one, in a folder of its own: a field of color with a bar on it.</summary>
    private string Mockup(string name, Color color)
    {
        var folder = Path.Combine(_root, "pictures", Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        using var bitmap = new RenderTargetBitmap(new PixelSize(320, 200));
        using (var context = bitmap.CreateDrawingContext())
        {
            context.FillRectangle(new SolidColorBrush(color), new Rect(0, 0, 320, 200));
            context.FillRectangle(Brushes.White, new Rect(24, 24, 160, 18));
            context.FillRectangle(Brushes.White, new Rect(24, 60, 272, 90));
        }

        bitmap.Save(path, PngBitmapEncoderOptions.Default);
        return path;
    }

    // ---- The queue ---------------------------------------------------------------------------

    private const string QueueAddress = "https://queue.example.invalid";

    /// <summary>Gives the repository a remote, as the clone of a team has; its address is what the tasks of the queue name.</summary>
    private async Task<string> WithRemoteAsync()
    {
        var remote = Path.Combine(_root, "remote.git");
        var git = new Git(_repo);
        await git.RunAsync(default, "clone", "-q", "--bare", _repo, remote);
        await git.RunAsync(default, "remote", "add", "origin", remote);
        await git.RunAsync(default, "fetch", "-q", "origin");
        return remote;
    }

    private void SetQueue()
    {
        CidConfig.SetForUser(_store, CidConfig.QueueUrlKey, QueueAddress);
        CidConfig.SetForUser(_store, CidConfig.QueueTokenKey, "s3cret");
    }

    [Fact]
    public Task The_queue_lists_its_open_tasks_for_the_repositories_here_and_one_is_taken_only_with_Take() => Headless.Run(async () =>
    {
        var remote = await WithRemoteAsync();
        var queue = new FakeQueue();
        queue.Tasks.Add(new QueueTask
        {
            Id = "t1", Repository = remote, Key = "SHOP-7", Title = "Pay by invoice", Text = "Customers ask for it.\nAll of them.",
            Link = "https://shop.atlassian.net/browse/SHOP-7", Status = QueueTaskStatus.Open,
        });
        queue.Tasks.Add(new QueueTask { Id = "t2", Repository = "https://github.com/team/elsewhere.git", Title = "Not for here", Status = QueueTaskStatus.Open });
        queue.Tasks.Add(new QueueTask { Id = "t3", Repository = remote, Title = "Taken by Kim", Status = QueueTaskStatus.Taken, TakenBy = "Kim" });
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        var widget = Widget(queue);
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        var page = widget.Page;
        var section = window.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "QueueSection");

        // Without a queue in the configuration there is no section, and nothing is asked.
        await Headless.Until(() => page.Queue.AskedAt > DateTimeOffset.MinValue, "the queue to be looked for");
        Assert.False(section.IsEffectivelyVisible);
        Assert.Empty(queue.Told);

        // The two fields of the settings name it, in the configuration of the user; the section follows at once.
        var options = widget.Settings.Options.OfType<WidgetTextOption>().ToList();
        var address = options.Single(option => option.Title == "Queue address");
        Assert.Equal("An address such as https://queue.example.com.", address.Set("queue.example.invalid"));
        Assert.Null(options.Single(option => option.Title == "Queue token").Set(" s3cret "));
        Assert.Null(address.Set(QueueAddress + "/"));
        Assert.Equal((QueueAddress, "s3cret"), (address.Get(), CidConfig.Load(_store, null).QueueToken));

        // Only the open task for this repository is listed, the one of another repository and the one Kim has are not.
        await Headless.Until(() => page.Queue.Tasks.Count == 1, "the task of the queue for this repository");
        Assert.True(section.IsEffectivelyVisible);
        var entry = page.Queue.Tasks[0];
        Assert.Equal(("SHOP-7: Pay by invoice", "Customers ask for it.", "repo"), (entry.Heading, entry.Preview, entry.Where));
        Assert.Contains("IN THE QUEUE", window.Texts());
        Assert.Contains("SHOP-7: Pay by invoice", window.Texts());
        entry.OpenLink.Execute(null);
        Assert.Equal("https://shop.atlassian.net/browse/SHOP-7", _commands.Opened[^1].ToString());
        Headless.Picture(window, "queue");

        // Listed is not taken: the queue was only asked what is open, and no run began.
        Assert.All(queue.Told, told => Assert.StartsWith("GET /tasks", told));
        Assert.Empty(page.Runs);
        Assert.Empty(_store.List());

        // Take takes it, and starts a run with it, which joins the list and is not brought into view.
        entry.Take.Execute(null);
        await Headless.Until(() => page.Runs.Count == 1, "the run of the task");
        var run = page.Runs[0];
        Assert.Contains("POST /tasks/t1/take by Test", queue.Told);
        Assert.Equal(
            "# SHOP-7: Pay by invoice\n\nCustomers ask for it.\nAll of them.\n\nhttps://shop.atlassian.net/browse/SHOP-7",
            run.State.Task);
        // The run is in the list before its link to the queue is on disk: on a slow machine that takes a moment.
        await Headless.Until(() => _store.Load(run.Id)?.Queue is not null, "the link of the run to the queue");
        var link = _store.Load(run.Id)!.Queue!;
        Assert.Equal((QueueAddress, "t1", "SHOP-7", "Test"), (link.Server, link.TaskId, link.Key, link.TakenBy));
        Assert.Null(page.Selected);
        Assert.True(page.IsComposing);
        await Headless.Until(() => page.Queue.IsEmpty, "the task to leave the section");
        Assert.Contains("Nothing open in the queue for your repositories.", window.Texts());

        // Aborted, its run gives it back to the queue.
        await Headless.Until(() => run.Prompt is QuestionsPrompt, "the question of the analyst");
        run.Abort.Execute(null);
        await Headless.Until(() => queue.Told.Contains("POST /tasks/t1/release by Test"), "the task to be given back");
        Assert.Equal(QueueTaskStatus.Open, queue.Tasks[0].Status);

        window.Close();
        await widget.StopAsync(default);
    });

    [Fact]
    public Task A_task_someone_else_took_meanwhile_starts_no_run_and_says_who_has_it() => Headless.Run(async () =>
    {
        var remote = await WithRemoteAsync();
        SetQueue();
        var queue = new FakeQueue { TakenMeanwhileBy = "Alex" };
        queue.Tasks.Add(new QueueTask { Id = "t1", Repository = remote, Key = "SHOP-8", Title = "Export", Status = QueueTaskStatus.Open });
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        var widget = Widget(queue);
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        var page = widget.Page;
        await Headless.Until(() => page.Queue.Tasks.Count == 1, "the task of the queue");

        page.Queue.Tasks[0].Take.Execute(null);

        await Headless.Until(() => page.Queue.HasMessage, "what came of taking it");
        Assert.Equal("Alex took SHOP-8 meanwhile.", page.Queue.Message);
        await Headless.Until(() => page.Queue.IsEmpty, "the section to be asked anew");
        Assert.Contains("Alex took SHOP-8 meanwhile.", window.Texts());
        Assert.Empty(page.Runs);
        Assert.Empty(_store.List());

        window.Close();
        await widget.StopAsync(default);
    });

    [Fact]
    public Task A_task_in_the_queue_is_removed_from_its_menu_only_after_asking() => Headless.Run(async () =>
    {
        var remote = await WithRemoteAsync();
        SetQueue();
        var queue = new FakeQueue();
        queue.Tasks.Add(new QueueTask { Id = "t1", Repository = remote, Key = "SHOP-10", Title = "Sent by mistake", Status = QueueTaskStatus.Open });
        queue.Tasks.Add(new QueueTask { Id = "t2", Repository = remote, Key = "SHOP-11", Title = "Export as CSV", Status = QueueTaskStatus.Open });
        queue.Tasks.Add(new QueueTask { Id = "t3", Repository = remote, Key = "SHOP-12", Title = "Nobody will work it", Status = QueueTaskStatus.Open });
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        var widget = Widget(queue);
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        var page = widget.Page;
        await Headless.Until(() => page.Queue.Tasks.Count == 3, "the tasks of the queue");
        var entry = page.Queue.Tasks[0];

        // The dots of a task open its menu; Remove there only asks.
        var more = window.GetVisualDescendants().OfType<ToggleButton>().Where(button => button.Name == "QueueTaskMore").ToList();
        Assert.Equal(3, more.Count);
        Assert.Equal("More for SHOP-10: Sent by mistake", AutomationProperties.GetName(more[0]));
        var menu = window.GetVisualDescendants().OfType<Popup>().Single(popup => popup.DataContext == entry);
        Assert.False(menu.IsOpen);
        more[0].IsChecked = true;
        Headless.Settle();
        Assert.Equal((true, true), (entry.IsMenuOpen, menu.IsOpen));
        Assert.Contains("Remove from the queue …", menu.Child!.Texts());
        Headless.Picture(TopLevel.GetTopLevel(menu.Child)!, "queue-menu");

        menu.Child!.GetVisualDescendants().OfType<Button>().Single().Command!.Execute(null);
        Headless.Settle();
        Assert.Equal((false, false, true), (entry.IsMenuOpen, menu.IsOpen, entry.IsAskingRemove));
        Assert.Contains("Remove it from the queue? Nobody can take it then, and it cannot be brought back.", window.Texts());
        Headless.Picture(window, "queue-remove");
        Assert.All(queue.Told, told => Assert.StartsWith("GET /tasks", told));

        // Keep: nothing happened.
        window.ButtonWith("Keep").Command!.Execute(null);
        Headless.Settle();
        Assert.False(entry.IsAskingRemove);
        Assert.DoesNotContain("Remove it from the queue?", window.Texts());
        Assert.Equal(3, queue.Tasks.Count);

        // Asked again, and Remove: it is gone from the queue and from the section.
        entry.AskRemove.Execute(null);
        Headless.Settle();
        window.ButtonWith("Remove").Command!.Execute(null);
        await Headless.Until(() => page.Queue.Tasks.Count == 2, "the task to leave the section");
        Assert.Contains("DELETE /tasks/t1", queue.Told);
        Assert.Equal(["t2", "t3"], queue.Tasks.Select(task => task.Id));
        Assert.False(page.Queue.HasMessage);
        Assert.DoesNotContain("SHOP-10", window.Texts());

        // Taken by Alex between the list and Remove: it stays in the queue, and it is said who has it.
        queue.TakenMeanwhileBy = "Alex";
        var other = page.Queue.Tasks.Single(task => task.Task.Id == "t2");
        other.AskRemove.Execute(null);
        other.Remove.Execute(null);
        await Headless.Until(() => page.Queue.HasMessage, "what came of removing it");
        Assert.Equal("Alex took SHOP-11 meanwhile; it stays in the queue.", page.Queue.Message);
        Assert.Contains("DELETE /tasks/t2", queue.Told);
        var alexs = queue.Tasks.Single(task => task.Id == "t2");
        Assert.Equal((QueueTaskStatus.Taken, "Alex"), (alexs.Status, alexs.TakenBy));
        await Headless.Until(() => page.Queue.Tasks.Count == 1, "the section to be asked anew");
        Assert.Contains("Alex took SHOP-11 meanwhile; it stays in the queue.", window.Texts());

        // The next Remove that goes through says nothing more of it: what came of the one before is gone.
        queue.TakenMeanwhileBy = null;
        var last = page.Queue.Tasks.Single();
        last.AskRemove.Execute(null);
        last.Remove.Execute(null);
        await Headless.Until(() => page.Queue.IsEmpty, "the last task to leave the section");
        Assert.Contains("DELETE /tasks/t3", queue.Told);
        Assert.False(page.Queue.HasMessage);
        Assert.DoesNotContain("Alex took SHOP-11", window.Texts());
        Assert.Equal(["t2"], queue.Tasks.Select(task => task.Id));

        // Nothing was taken, and no run began.
        Assert.DoesNotContain(queue.Told, told => told.Contains("/take", StringComparison.Ordinal));
        Assert.Empty(page.Runs);

        window.Close();
        await widget.StopAsync(default);
    });

    [Fact]
    public Task A_run_of_a_task_of_the_queue_that_was_interrupted_and_is_aborted_gives_it_back() => Headless.Run(async () =>
    {
        CidConfig.SetForUser(_store, CidConfig.QueueTokenKey, "s3cret");
        var queue = new FakeQueue();
        queue.Tasks.Add(new QueueTask { Id = "t1", Key = "SHOP-9", Title = "Export", Status = QueueTaskStatus.Taken, TakenBy = "Test" });
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "# SHOP-9: Export", default);
        state.Queue = new QueueLink { Server = QueueAddress, TaskId = "t1", Key = "SHOP-9", TakenBy = "Test" };
        state.Status = RunStatus.Interrupted;
        state.Stage(StageId.Analysis).Status = StageStatus.Running;
        state.Stage(StageId.Analysis).Round = 1;
        _store.Save(state);
        var widget = Widget(queue);
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        var page = widget.Page;

        await Headless.Until(() => page.Attention.Any(row => row.Id == state.Id), "the interrupted run");
        page.Attention.Single(row => row.Id == state.Id).Abort.Execute(null);

        // Ending it takes no network; giving the task back does, on the way.
        await Headless.Until(() => queue.Told.Contains("POST /tasks/t1/release by Test"), "the task to be given back");
        Assert.Equal(RunStatus.Aborted, _store.Load(state.Id)!.Status);
        Assert.Contains(_store.ReadChat(state.Id), entry => entry.Text == "Gave SHOP-9 back to the queue, for anyone to take.");

        window.Close();
        await widget.StopAsync(default);
    });

    [Fact]
    public Task A_task_whose_run_cannot_be_started_goes_back_to_the_queue_and_it_is_said_why() => Headless.Run(async () =>
    {
        var remote = await WithRemoteAsync();
        SetQueue();
        File.WriteAllText(Path.Combine(_repo, ".cid.json"), """{ "mutation": "bogus" }""");
        var queue = new FakeQueue();
        queue.Tasks.Add(new QueueTask { Id = "t1", Repository = remote, Key = "SHOP-10", Title = "Export", Status = QueueTaskStatus.Open });
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        var widget = Widget(queue);
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        var page = widget.Page;
        await Headless.Until(() => page.Queue.Tasks.Count == 1, "the task of the queue");

        page.Queue.Tasks[0].Take.Execute(null);

        // Taken, then the run cannot be set up: nobody works it, so it is open for anyone again.
        await Headless.Until(() => queue.Told.Contains("POST /tasks/t1/release by Test") && page.Queue.HasMessage, "the task to be given back");
        Assert.Equal(["GET /tasks", "POST /tasks/t1/take by Test", "POST /tasks/t1/release by Test"], queue.Told.Distinct());
        Assert.StartsWith("SHOP-10 could not be started: \"mutation\" is \"bogus\"", page.Queue.Message);
        Assert.Equal(QueueTaskStatus.Open, queue.Tasks[0].Status);
        Assert.Empty(page.Runs);
        Assert.Empty(_store.List());
        await Headless.Until(() => page.Queue.Tasks.Count == 1, "the task back in the section");
        Assert.Contains("SHOP-10 could not be started", window.Texts());

        window.Close();
        await widget.StopAsync(default);
    });

    [Fact]
    public Task A_run_of_a_task_of_the_queue_that_was_aborted_takes_the_task_again_when_it_is_started_again() => Headless.Run(async () =>
    {
        SetQueue();

        // Aborted, the run gave its task back; Alex took it since.
        var queue = new FakeQueue { TakenMeanwhileBy = "Alex" };
        queue.Tasks.Add(new QueueTask { Id = "t1", Key = "SHOP-13", Title = "Add a greeting", Status = QueueTaskStatus.Open });
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "# SHOP-13: Add a greeting", default);
        state.Queue = new QueueLink { Server = QueueAddress, TaskId = "t1", Key = "SHOP-13", TakenBy = "Test" };
        state.Status = RunStatus.Aborted;
        state.Stage(StageId.Analysis).Status = StageStatus.Failed;
        _store.Save(state);
        var widget = Widget(queue);
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        var page = widget.Page;

        // Started again, it is taken again first, as Take does: Alex has it, so nothing starts, and the run says so.
        var aborted = await Open(page, run => run.Id == state.Id, "the aborted run");
        aborted.Retry.Execute(null);
        await Headless.Until(() => aborted.PublishError.Length > 0 && !page.IsStarting, "the task to be asked for");
        Assert.Equal("Alex has SHOP-13 now; it was not started again.", aborted.PublishError);
        Assert.Contains("POST /tasks/t1/take by Test", queue.Told);
        Assert.Single(page.Runs);

        // Open again, it is taken; a run that cannot be set up then gives it back once more.
        queue.TakenMeanwhileBy = null;
        queue.Tasks[0].Status = QueueTaskStatus.Open;
        queue.Tasks[0].TakenBy = null;
        File.WriteAllText(Path.Combine(_repo, ".cid.json"), """{ "mutation": "bogus" }""");
        aborted.PublishError = "";
        aborted.Retry.Execute(null);
        await Headless.Until(() => queue.Told.Contains("POST /tasks/t1/release by Test") && !page.IsStarting, "the task to be given back");
        Assert.StartsWith("\"mutation\" is \"bogus\"", aborted.PublishError);
        Assert.Equal(QueueTaskStatus.Open, queue.Tasks[0].Status);
        Assert.Single(page.Runs);

        // And with a run that begins, the task goes on with it, taken anew.
        File.Delete(Path.Combine(_repo, ".cid.json"));
        aborted.PublishError = "";
        aborted.Retry.Execute(null);
        await Headless.Until(() => page.Runs.Count == 2 && !page.IsStarting, "the run started again", () => aborted.PublishError);
        var retried = page.Runs.Single(run => run.Id != state.Id);
        Assert.Equal(("t1", "Test"), (_store.Load(retried.Id)!.Queue!.TaskId, _store.Load(retried.Id)!.Queue!.TakenBy));
        Assert.Equal((QueueTaskStatus.Taken, "Test"), (queue.Tasks[0].Status, queue.Tasks[0].TakenBy));
        Assert.Null(_store.Load(state.Id)!.Queue);
        Assert.Equal(3, queue.Told.Count(told => told == "POST /tasks/t1/take by Test"));

        window.Close();
        await widget.StopAsync(default);
    });

    [Fact]
    public Task Retry_of_an_aborted_run_of_the_queue_waits_until_its_task_is_given_back_and_goes_on_with_one_still_its_own() => Headless.Run(async () =>
    {
        SetQueue();
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        var queue = new FakeQueue { HoldsRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        queue.Tasks.Add(new QueueTask { Id = "t1", Key = "SHOP-14", Title = "Add a greeting", Status = QueueTaskStatus.Taken, TakenBy = "Test" });
        queue.Tasks.Add(new QueueTask { Id = "t2", Key = "SHOP-15", Title = "Add a farewell", Status = QueueTaskStatus.Taken, TakenBy = "Test" });

        // Aborted while the queue was down: the task was never given back, and is still the user's.
        var stale = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "# SHOP-15: Add a farewell", default);
        stale.Queue = new QueueLink { Server = QueueAddress, TaskId = "t2", Key = "SHOP-15", TakenBy = "Test" };
        stale.Status = RunStatus.Aborted;
        stale.Stage(StageId.Analysis).Status = StageStatus.Failed;
        _store.Save(stale);
        var widget = Widget(queue);
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        var page = widget.Page;

        // Aborted here, and the queue is slow to hear that the task is given back.
        var run = await page.StartAsync(_repo, "# SHOP-14: Add a greeting", queue: new QueueLink { Server = QueueAddress, TaskId = "t1", Key = "SHOP-14", TakenBy = "Test" });
        await Headless.Until(() => run.Prompt is QuestionsPrompt, "the question of the analyst");
        run.Abort.Execute(null);
        await Headless.Until(() => queue.Told.Contains("POST /tasks/t1/release by Test") && run.Kind == RunKind.Aborted, "the task being given back");

        // Started again at once, it is taken again only once it was given back, and is the user's then:
        // taken while it is still being given back, it would be open once that went through.
        run.Retry.Execute(null);

        // Three seconds by the clock, not by turns: a run gives up on the queue after QueueReport.Patience,
        // and a slow machine must not spend that in turns of this loop and see the take that then follows.
        var waiting = System.Diagnostics.Stopwatch.StartNew();
        while (waiting.ElapsedMilliseconds < 3000 && !queue.Told.Contains("POST /tasks/t1/take by Test"))
        {
            Headless.Settle();
            await Task.Delay(20);
        }

        Assert.True(waiting.Elapsed < QueueReport.Patience, $"The wait took {waiting.Elapsed}, longer than the run waits for the queue.");

        Assert.DoesNotContain("POST /tasks/t1/take by Test", queue.Told);
        queue.HoldsRelease.SetResult();
        await Headless.Until(
            () => page.Runs.Count(other => other.Task.StartsWith("# SHOP-14", StringComparison.Ordinal)) == 2 && !page.IsStarting,
            "the run started again",
            () => run.PublishError);
        Assert.Contains("POST /tasks/t1/take by Test", queue.Told);
        Assert.Equal((QueueTaskStatus.Taken, "Test"), (queue.Tasks[0].Status, queue.Tasks[0].TakenBy));

        // The one the queue never heard was given back: still the user's, it goes on with the new run.
        queue.TakenMeanwhileBy = "Test";
        var aborted = await Open(page, other => other.Id == stale.Id, "the run aborted while the queue was down");
        aborted.Retry.Execute(null);
        await Headless.Until(
            () => page.Runs.Count(other => other.Task.StartsWith("# SHOP-15", StringComparison.Ordinal)) == 2 && !page.IsStarting,
            "the run started again",
            () => aborted.PublishError);
        Assert.Equal("", aborted.PublishError);
        var again = page.Runs.Single(other => other.Task.StartsWith("# SHOP-15", StringComparison.Ordinal) && other.Id != stale.Id);
        Assert.Equal(("t2", "Test"), (_store.Load(again.Id)!.Queue!.TaskId, _store.Load(again.Id)!.Queue!.TakenBy));
        Assert.Null(_store.Load(stale.Id)!.Queue);

        window.Close();
        await widget.StopAsync(default);
    });

    [Fact]
    public Task Retry_of_an_aborted_run_of_the_queue_starts_nothing_where_the_user_took_the_task_again_for_another_run() => Headless.Run(async () =>
    {
        SetQueue();
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        var link = new QueueLink { Server = QueueAddress, TaskId = "t1", Key = "SHOP-16", TakenBy = "Test" };

        // Aborted, the run gave SHOP-16 back; the user took it again since, and another run works it.
        var queue = new FakeQueue { TakenMeanwhileBy = "Test" };
        queue.Tasks.Add(new QueueTask { Id = "t1", Key = "SHOP-16", Title = "Add a greeting", Status = QueueTaskStatus.Taken, TakenBy = "Test" });
        var aborted = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "# SHOP-16: Add a greeting", default);
        aborted.Queue = link;
        aborted.Status = RunStatus.Aborted;
        aborted.Stage(StageId.Analysis).Status = StageStatus.Failed;
        _store.Save(aborted);
        var working = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "# SHOP-16: Add a greeting", default);
        working.Queue = link;
        working.Status = RunStatus.Failed;
        working.Error = "The implementer changed nothing.";
        working.Stage(StageId.Analysis).Status = StageStatus.Done;
        working.Stage(StageId.Implementation).Status = StageStatus.Failed;
        _store.Save(working);
        var widget = Widget(queue);
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        var page = widget.Page;

        // Taken under the user's name, but by that run: two runs on one task would each report on it, so nothing starts.
        var run = await Open(page, other => other.Id == aborted.Id, "the aborted run");
        run.Retry.Execute(null);
        await Headless.Until(() => run.PublishError.Length > 0 && !page.IsStarting, "the task to be asked for");
        Assert.Equal("Another run works SHOP-16 now; it was not started again.", run.PublishError);
        Assert.Equal(2, page.Runs.Count);
        Assert.Equal(("t1", "t1"), (_store.Load(working.Id)!.Queue!.TaskId, _store.Load(aborted.Id)!.Queue!.TaskId));
        Assert.DoesNotContain(queue.Told, told => told.Contains("/release", StringComparison.Ordinal));
        Assert.Equal((QueueTaskStatus.Taken, "Test"), (queue.Tasks[0].Status, queue.Tasks[0].TakenBy));

        // Once that run was aborted as well, without the queue hearing it, the task is nobody's run's: it goes on with the retry.
        working = _store.Load(working.Id)!;
        working.Status = RunStatus.Aborted;
        _store.Save(working);
        run.PublishError = "";
        run.Retry.Execute(null);
        await Headless.Until(() => page.Runs.Count == 3 && !page.IsStarting, "the run started again", () => run.PublishError);
        var again = page.Runs.Single(other => other.Id != aborted.Id && other.Id != working.Id);
        Assert.Equal(("t1", "Test"), (_store.Load(again.Id)!.Queue!.TaskId, _store.Load(again.Id)!.Queue!.TakenBy));
        Assert.Null(_store.Load(aborted.Id)!.Queue);

        window.Close();
        await widget.StopAsync(default);
    });

    [Fact]
    public Task Retry_right_after_an_interrupted_run_of_the_queue_is_aborted_takes_the_task_again_once_it_is_given_back() => Headless.Run(async () =>
    {
        SetQueue();
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        var queue = new FakeQueue { HoldsRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        queue.Tasks.Add(new QueueTask { Id = "t1", Key = "SHOP-17", Title = "Add a greeting", Status = QueueTaskStatus.Taken, TakenBy = "Test" });
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "# SHOP-17: Add a greeting", default);
        state.Queue = new QueueLink { Server = QueueAddress, TaskId = "t1", Key = "SHOP-17", TakenBy = "Test" };
        state.Status = RunStatus.Interrupted;
        state.Stage(StageId.Analysis).Status = StageStatus.Running;
        state.Stage(StageId.Analysis).Round = 1;
        _store.Save(state);
        var widget = Widget(queue);
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        var page = widget.Page;

        // Aborted, and the queue is slow to hear that the task is given back: the list still shows the run interrupted.
        var run = await Open(page, other => other.Id == state.Id, "the interrupted run");
        page.Attention.Single(row => row.Id == state.Id).Abort.Execute(null);
        await Headless.Until(() => queue.Told.Contains("POST /tasks/t1/release by Test"), "the task being given back");
        Assert.Equal(RunKind.Interrupted, run.Kind);

        // Started again now, it waits until the task is given back, and takes it again then.
        run.Retry.Execute(null);
        for (var waited = 0; waited < 3000 && page.Runs.Count == 1; waited += 20)
        {
            Headless.Settle();
            await Task.Delay(20);
        }

        Assert.Single(page.Runs);
        queue.HoldsRelease.SetResult();
        await Headless.Until(() => page.Runs.Count == 2 && !page.IsStarting, "the run started again", () => run.PublishError);
        Assert.Equal(["POST /tasks/t1/release by Test", "POST /tasks/t1/take by Test"], queue.Told.Where(told => told.StartsWith("POST", StringComparison.Ordinal)));
        Assert.Equal((QueueTaskStatus.Taken, "Test"), (queue.Tasks[0].Status, queue.Tasks[0].TakenBy));
        var again = page.Runs.Single(other => other.Id != state.Id);
        Assert.Equal(("t1", "Test"), (_store.Load(again.Id)!.Queue!.TaskId, _store.Load(again.Id)!.Queue!.TakenBy));
        Assert.Null(_store.Load(state.Id)!.Queue);

        window.Close();
        await widget.StopAsync(default);
    });

    [Fact]
    public Task A_run_of_a_task_of_the_queue_started_again_hands_the_task_on_to_the_new_run() => Headless.Run(async () =>
    {
        SetQueue();
        var queue = new FakeQueue();
        queue.Tasks.Add(new QueueTask { Id = "t1", Key = "SHOP-11", Title = "Add a greeting", Status = QueueTaskStatus.Taken, TakenBy = "Test" });
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        var state = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "# SHOP-11: Add a greeting", default);
        state.Queue = new QueueLink { Server = QueueAddress, TaskId = "t1", Key = "SHOP-11", TakenBy = "Test" };
        state.Status = RunStatus.Failed;
        state.Error = "The implementer changed nothing.";
        state.Stage(StageId.Analysis).Status = StageStatus.Done;
        state.Stage(StageId.Implementation).Status = StageStatus.Failed;
        _store.Save(state);
        _store.AppendJournal(state.Id, new JournalEntry { Stage = StageId.Implementation, Kind = JournalKind.Open, Text = "Add a farewell", Time = DateTimeOffset.UtcNow });
        var widget = Widget(queue);
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        var page = widget.Page;

        // Started again, the task goes on with the new run; the failed one, resumed later, tells the queue nothing.
        var failed = await Open(page, run => run.Id == state.Id, "the failed run");
        failed.Retry.Execute(null);
        await Headless.Until(() => page.Runs.Count == 2 && !page.IsStarting, "the run started again", () => failed.PublishError);
        var retried = page.Runs.Single(run => run.Id != state.Id);
        Assert.Equal(("t1", "Test"), (_store.Load(retried.Id)!.Queue!.TaskId, _store.Load(retried.Id)!.Queue!.TakenBy));
        await Headless.Until(() => _store.Load(state.Id)!.Queue is null, "the failed run to let go of the task");
        // The page reads the run anew a moment after it was written.
        await Headless.Until(() => failed.State.Queue is null, "the page to show that the failed run let go of the task");

        // What it left open is another task, not the one of the queue.
        await Open(page, run => run.Id == state.Id, "the failed run");
        failed.LeftOpen[0].Act.Execute(null);
        await Headless.Until(() => page.Runs.Count == 3 && !page.IsStarting, "the run for what was left open", () => failed.PublishError);
        Assert.Null(_store.Load(page.Runs.Single(run => run.Task == "Add a farewell").Id)!.Queue);

        // The new run tells the queue how it ends.
        await Headless.Until(() => retried.Prompt is QuestionsPrompt, "the question of the analyst");
        retried.Abort.Execute(null);
        await Headless.Until(() => queue.Told.Contains("POST /tasks/t1/release by Test"), "the task to be given back");
        Assert.Single(queue.Told, told => told.StartsWith("POST", StringComparison.Ordinal));

        window.Close();
        await widget.StopAsync(default);
    });

    [Fact]
    public Task What_is_written_to_a_run_of_the_queue_while_the_queue_is_told_it_is_done_takes_the_run_up_again() => Headless.Run(async () =>
    {
        SetQueue();
        var queue = new FakeQueue { HoldsDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        queue.Tasks.Add(new QueueTask { Id = "t1", Key = "SHOP-12", Title = "Add a greeting", Status = QueueTaskStatus.Taken, TakenBy = "Test" });
        _settings.Save(CidWidget.WidgetId, new CidSettings { Repositories = [_repo] });
        var widget = Widget(queue);
        await widget.StartAsync(default);
        var window = Headless.Show(widget.View);
        var page = widget.Page;
        var run = await page.StartAsync(_repo, "# SHOP-12: Add a greeting", queue: new QueueLink { Server = QueueAddress, TaskId = "t1", Key = "SHOP-12", TakenBy = "Test" });
        await Headless.Until(() => run.Prompt is QuestionsPrompt, "the question of the analyst");
        run.Draft = "Good morning";
        run.Send.Execute(null);
        await Headless.Until(() => run.Prompt is PlanPrompt, "the plan");
        ((PlanPrompt)run.Prompt!).Approve.Execute(null);
        await Headless.Until(() => run.Prompt is PublishPrompt, "the pull request", () => $"{run.State.Status}: {run.State.Error}");
        ((PublishPrompt)run.Prompt!).KeepLocal.Execute(null);

        // Done, and the queue is slow to hear it: the run can be written to already.
        await Headless.Until(() => queue.Told.Contains("POST /tasks/t1/done by Test") && run.Kind == RunKind.Done, "the queue to be told");
        Assert.True(run.ShowsInput);
        var fixes = _agent.Calls.Count(call => call == "fix");
        run.Draft = "Say it twice";
        run.Send.Execute(null);
        Headless.Settle();
        queue.HoldsDone.SetResult();

        // What was written is not lost on the round that ended: it takes the run up again.
        await Headless.Until(
            () => _agent.Calls.Count(call => call == "fix") == fixes + 1 && run.Kind == RunKind.Done && queue.Told.Count(told => told == "POST /tasks/t1/done by Test") == 2,
            "the run taken up again",
            () => $"{run.State.Status}: {run.State.Error} after {string.Join(", ", _agent.Calls)}; told {string.Join(", ", queue.Told)}");
        Assert.Single(_store.ReadChat(run.Id), entry => entry is { Kind: ChatKind.You, Text: "Say it twice" });

        window.Close();
        await widget.StopAsync(default);
    });

    /// <summary>
    /// The shapes the views of the plugin draw themselves, where an icon of its font belongs: those
    /// placed in them and those in their own templates, not those in the templates of Meerkat's theme.
    /// </summary>
    private static List<Shape> DrawnShapes(Visual root) => root.GetVisualDescendants()
        .OfType<Shape>()
        .Where(PlacedByTheViews)
        .ToList();

    /// <summary>
    /// Nothing is drawn by hand where the views show an icon, and every icon they show is one of the
    /// font of the plugin, set in that font: no other font has its code points, nor it those of Meerkat's.
    /// </summary>
    private static void AssertIconsFromTheFont(Visual root)
    {
        Assert.Empty(DrawnShapes(root));
        var known = typeof(Icons).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral)
            .Select(field => (string)field.GetRawConstantValue()!)
            .ToHashSet();
        var icons = root.GetVisualDescendants()
            .OfType<TextBlock>()
            .Where(text => text.IsEffectivelyVisible && PlacedByTheViews(text) && text.Text is { Length: > 0 } icon && icon.All(c => c is >= '\uE000' and <= '\uF8FF'))
            .ToList();
        Assert.NotEmpty(icons);
        Assert.All(icons, icon => Assert.Contains(icon.Text!, known));
        Assert.All(icons, icon => Assert.Equal(Glyphs.Font, icon.FontFamily));
    }

    /// <summary>Placed in the views of the plugin or in their own templates, as opposed to in a template of Meerkat's theme.</summary>
    private static bool PlacedByTheViews(StyledElement element) =>
        element.TemplatedParent is null || element.TemplatedParent is StyledElement { Theme: { } theme } themed && IsOwn(theme, themed);

    /// <summary>Whether a theme is one the views of the plugin define themselves, as opposed to one of Meerkat's.</summary>
    private static bool IsOwn(ControlTheme theme, StyledElement themed) => themed.GetLogicalAncestors()
        .OfType<UserControl>()
        .Any(view => view.Resources.Keys.Any(key => view.Resources.TryGetResource(key, null, out var value) && ReferenceEquals(value, theme)));

    /// <summary>Opens a run from its row once it is in the list, as the user does: a run is not brought into view by itself, not even one just started.</summary>
    private static async Task<RunViewModel> Open(PageViewModel page, Func<RunViewModel, bool> which, string what)
    {
        await Headless.Until(() => page.Runs.Any(which), what);
        var run = page.Runs.First(which);
        run.Select.Execute(null);
        Headless.Settle();
        return run;
    }
}
