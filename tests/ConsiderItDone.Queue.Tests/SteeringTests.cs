using System.Text.Json;
using Bunit;
using ConsiderItDone.Core;
using ConsiderItDone.Queue.Components.Pages;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using static ConsiderItDone.Queue.Tests.Acting;

namespace ConsiderItDone.Queue.Tests;

/// <summary>
/// A run is answered and steered on its page: what is clicked there reaches the runner of whoever
/// is signed in, played here on a real connection, and what the runner says comes back.
/// </summary>
public sealed class SteeringTests : IAsyncDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cid-tests", Guid.NewGuid().ToString("N")[..8]);
    private readonly WebApplicationFactory<Program> _server;
    private PlayedRunner? _runner;
    private string _token = "";

    public SteeringTests()
    {
        _server = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("CID_QUEUE_TOKEN", "s3cret");
            builder.UseSetting("CID_QUEUE_DATA", Path.Combine(_root, "queue"));
            TestSignIn.Use(builder);
        });
    }

    private static readonly Person Alex = TestSignIn.Person(TestSignIn.Alex);
    private static readonly Person Kim = TestSignIn.Person(TestSignIn.Kim);

    private Runners Runners => _server.Services.GetRequiredService<Runners>();

    public async ValueTask DisposeAsync()
    {
        if (_runner is not null) await _runner.Connection.DisposeAsync();
        await _server.DisposeAsync();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>Alex's machine, joined and connected, with one run as it is described.</summary>
    private async Task<PlayedRunner> RunnerAsync(RunStatus status, RunPrompt? prompt = null, Action<RunReport>? more = null)
    {
        var http = _server.CreateClient();
        var started = await QueueLogin.StartAsync(http, "http://localhost", "alex-laptop", default);
        Assert.True(_server.Services.GetRequiredService<Machines>().Confirm(started.UserCode, Alex));
        var token = (await QueueLogin.WaitAsync(http, "http://localhost", started, TimeProvider.System, default))!.Token;

        _token = token;
        _runner = await PlayedRunner.ConnectAsync(_server, token);
        await _runner.HelloAsync("run-1");
        await _runner.RunAsync("run-1", status, prompt, more);
        await Waiting.UntilAsync(() => Runners.Of(Alex.Id).Runs.Count > 0, "the runner to say its run");
        return _runner;
    }

    private IRenderedComponent<RunPage> Page(BunitContext pages) => pages.Render<RunPage>(parameters => parameters.Add(run => run.Id, "run-1"));

    private BunitContext Pages(Person? person = null)
    {
        person ??= Alex;
        var pages = new BunitContext();
        pages.JSInterop.Mode = JSRuntimeMode.Loose;
        pages.Services.AddSingleton(Runners);
        pages.Services.AddSingleton(_server.Services.GetRequiredService<QueueStore>());
        pages.Services.AddSingleton(_server.Services.GetRequiredService<TaskImages>());
        pages.Services.AddSingleton(TimeProvider.System);
        pages.AddAuthorization().SetAuthorized(person.Name).SetClaims(SignIn.Principal(person).Claims.ToArray());
        return pages;
    }

    private static RunPrompt Asks(string kind, object payload, string id = "p1") =>
        new() { Id = id, Kind = kind, Payload = JsonSerializer.SerializeToElement(payload, payload.GetType(), Json.Line) };

    private static T Read<T>(RunAnswer answer) => answer.Answer.Deserialize<T>(Json.Line)!;

    [Fact]
    public async Task The_questions_of_an_agent_are_answered_by_an_option_or_in_ones_own_words()
    {
        var runner = await RunnerAsync(RunStatus.Waiting, Asks(RunPrompt.Questions, new QuestionsAsked
        {
            Asker = "analyst",
            Questions =
            [
                new AnalysisQuestion { Question = "Which greeting?", Why = "It is the content.", Options = ["hello", "hi"] },
                new AnalysisQuestion { Question = "For whom?" },
            ],
        }));
        using var pages = Pages();
        var page = Page(pages);

        Assert.Contains("Analyst asks", page.Find("#prompt-title").TextContent);
        Assert.Equal(["Which greeting?", "For whom?"], page.FindAll(".question legend").Select(legend => legend.TextContent));
        // Not all answered yet: nothing to send.
        Assert.True(page.Find("#answer").HasAttribute("disabled"));

        Act(() => page.FindAll(".question input[type=radio]")[1].Change(true));
        Act(() => page.FindAll(".question input[type=text]")[1].Input("Whoever starts the program"));
        Act(() => page.Find("#answer").Click());

        page.WaitForAssertion(() => Assert.Single(runner.Answers));
        Assert.Equal(("run-1", "p1"), (runner.Answers[0].RunId, runner.Answers[0].PromptId));
        Assert.Equal(["hi", "Whoever starts the program"], Read<List<string>>(runner.Answers[0]));
    }

    [Fact]
    public async Task The_plan_is_shown_with_the_details_for_the_implementer_folded_and_is_approved_or_sent_back_with_what_should_change()
    {
        var runner = await RunnerAsync(RunStatus.Waiting, Asks(RunPrompt.Plan, new AnalysisResult
        {
            Understanding = "A greeting is to be added.",
            Decisions = ["A function of its own, not a constant."],
            Plan = ["Add `greeting()`.", "Test it."],
            Assumptions = ["English only."],
            Notes = ["The tests are in tests/."],
            Files = ["greeting.py"],
        }));
        using var pages = Pages();
        var page = Page(pages);

        Assert.Contains("A greeting is to be added.", page.Find("#prompt").TextContent);
        Assert.Equal(["Add greeting().", "Test it."], page.FindAll("#prompt .part ol li").Select(step => step.TextContent));
        Assert.Contains("The tests are in tests/.", page.Find("#prompt details.more").TextContent);
        Assert.False(page.Find("#prompt details.more").HasAttribute("open"));
        // Nothing said on what should change: it cannot be sent back.
        Assert.True(page.Find("#revise").HasAttribute("disabled"));

        Act(() => page.Find("#prompt textarea").Input("Also a farewell."));
        Act(() => page.Find("#revise").Click());
        page.WaitForAssertion(() => Assert.Single(runner.Answers));
        Assert.Equal(new PlanDecision(PlanChoice.Revise, "Also a farewell."), Read<PlanDecision>(runner.Answers[0]));

        // The plan anew, as another question: what was typed for the one before is gone.
        await runner.RunAsync("run-1", RunStatus.Waiting, Asks(RunPrompt.Plan, new AnalysisResult { Understanding = "Both.", Plan = ["Add both."] }, "p2"));
        page.WaitForAssertion(() => Assert.Contains("Both.", page.Find("#prompt").TextContent));
        Assert.Equal("", page.Find("#prompt textarea").GetAttribute("value") ?? "");
        Act(() => page.Find("#approve").Click());
        page.WaitForAssertion(() => Assert.Equal(2, runner.Answers.Count));
        Assert.Equal(("p2", PlanChoice.Approve), (runner.Answers[1].PromptId, Read<PlanDecision>(runner.Answers[1]).Choice));
    }

    [Fact]
    public async Task Findings_left_open_the_publish_leave_for_a_step_and_a_rule_are_each_answered_as_the_runner_reads_them()
    {
        var runner = await RunnerAsync(RunStatus.Waiting, Asks(RunPrompt.Escalation, new EscalationAsked
        {
            Rounds = 3,
            Open = [new Finding { Id = "F1", Severity = "blocking", File = "greeting.py", Line = 2, Title = "No test for the empty name", Detail = "`greeting('')` is not covered." }],
        }));
        using var pages = Pages();
        var page = Page(pages);

        Assert.Contains("1 finding is left open after 3 rounds", page.Find("#prompt-title").TextContent);
        Assert.Contains("greeting.py:2", page.Find(".findings").TextContent);
        Act(() => page.Find("#another-round").Click());
        page.WaitForAssertion(() => Assert.Single(runner.Answers));
        Assert.Equal(EscalationChoice.AnotherRound, Read<Chosen<EscalationChoice>>(runner.Answers[0]).Choice);

        await runner.RunAsync("run-1", RunStatus.Waiting, Asks(RunPrompt.Publish, new PrDraft { Title = "Add a greeting", Body = "## Summary\n\nGreets.", RetestSteps = 1 }, "p2"));
        page.WaitForAssertion(() => Assert.Contains("Add a greeting", page.Find("#prompt-title").TextContent));
        Assert.Contains("1 step is left for you to retest.", page.Find("#prompt").TextContent);
        Act(() => page.Find("#keep-local").Click());
        page.WaitForAssertion(() => Assert.Equal(2, runner.Answers.Count));
        Assert.Equal(PublishChoice.KeepLocal, Read<Chosen<PublishChoice>>(runner.Answers[1]).Choice);

        await runner.RunAsync("run-1", RunStatus.Waiting, Asks(RunPrompt.Permission, new PermissionQuestion(StageId.Implementation, "implementer", "Bash", "curl https://example.com", "Fetches a page."), "p3"));
        page.WaitForAssertion(() => Assert.Contains("Implementer wants to use Bash", page.Find("#prompt-title").TextContent));
        Assert.Equal("curl https://example.com", page.Find("#prompt .subject code").TextContent);
        Act(() => page.Find("#prompt input[type=text]").Input("Not on this machine."));
        Act(() => page.Find("#refuse").Click());
        page.WaitForAssertion(() => Assert.Equal(3, runner.Answers.Count));
        Assert.Equal(new PermissionAnswer(false, "Not on this machine."), Read<PermissionAnswer>(runner.Answers[2]));

        await runner.RunAsync("run-1", RunStatus.Waiting, Asks(RunPrompt.Permission, new PermissionQuestion(StageId.Implementation, "implementer", "Bash", "dotnet test", ""), "p4"));
        page.WaitForAssertion(() => Assert.Equal("dotnet test", page.Find("#prompt .subject code").TextContent));
        Act(() => page.Find("#allow-run").Click());
        page.WaitForAssertion(() => Assert.Equal(4, runner.Answers.Count));
        Assert.Equal(new PermissionAnswer(true, "", ForTheRun: true), Read<PermissionAnswer>(runner.Answers[3]));

        await runner.RunAsync("run-1", RunStatus.Waiting, Asks(RunPrompt.Rule, new RuleAsked { Rule = "Test the empty input." }, "p5"));
        page.WaitForAssertion(() => Assert.Equal("Test the empty input.", page.Find("#prompt textarea").GetAttribute("value")));
        Act(() => page.Find("#prompt textarea").Input("Test the empty input of every function."));
        Act(() => page.Find("#keep-rule").Click());
        page.WaitForAssertion(() => Assert.Equal(5, runner.Answers.Count));
        Assert.Equal(new RuleDecision(true, "Test the empty input of every function."), Read<RuleDecision>(runner.Answers[4]));

        // The run asks nothing any more: the card is gone.
        await runner.RunAsync("run-1", RunStatus.Running);
        page.WaitForAssertion(() => Assert.Empty(page.FindAll("#prompt")));
    }

    [Fact]
    public async Task What_the_machine_says_is_wrong_with_an_answer_is_shown_and_nothing_is_lost()
    {
        var runner = await RunnerAsync(RunStatus.Waiting, Asks(RunPrompt.Plan, new AnalysisResult { Understanding = "A greeting.", Plan = ["Add it."] }));
        runner.Says = "The run does not ask that any more.";
        using var pages = Pages();
        var page = Page(pages);

        Act(() => page.Find("#approve").Click());

        page.WaitForAssertion(() => Assert.Equal("The run does not ask that any more.", page.Find("#run-said").TextContent));
        Assert.NotEmpty(page.FindAll("#prompt"));

        // The machine is gone: said, and the card stays for when it is back.
        await runner.Connection.StopAsync();
        page.WaitForAssertion(() => Assert.Contains("off", page.Find("#machine").ClassList));
        Act(() => page.Find("#approve").Click());
        page.WaitForAssertion(() => Assert.Equal(Runners.NotConnected, page.Find("#run-said").TextContent));
    }

    private HttpClient As(string token)
    {
        var http = _server.CreateClient();
        http.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        return http;
    }

    [Fact]
    public async Task A_message_with_images_names_them_to_the_machine_which_fetches_them_while_it_answers_and_nothing_stays_on_the_server()
    {
        var runner = await RunnerAsync(RunStatus.Running);
        byte[]? fetched = null;
        System.Net.HttpStatusCode? team = null, unknown = null;
        string? folder = null;
        runner.WhenTold = async command =>
        {
            // As cid runner does: with the token of the machine, by the name of the message and of the image.
            using var http = As(_token);
            using var images = await new QueueClient(http, "http://localhost", _token).FetchMessageImagesAsync(command.Message!, command.Images!, default);
            fetched = File.ReadAllBytes(images.Paths[0]);
            folder = Path.Combine(_root, "queue", "images", "messages", command.Message!);
            Assert.True(Directory.Exists(folder));
            // Not for the token of the team, which is nobody's machine, and no other name.
            using var asTeam = As("s3cret");
            team = (await asTeam.GetAsync($"/messages/{command.Message}/images/mockup.png")).StatusCode;
            unknown = (await http.GetAsync($"/messages/{command.Message}/images/..%2F..%2Fcid-queue.db")).StatusCode;
        };
        using var pages = Pages();
        var page = Page(pages);

        // The paperclip of the field, with a name; an image shows above the field with a button that removes it.
        var clip = page.Find("#say-attach");
        Assert.Equal(("Attach images", false), (clip.GetAttribute("aria-label"), clip.HasAttribute("disabled")));
        Assert.Equal("say-images", page.Find(".say").GetAttribute("data-images"));
        page.FindComponent<Microsoft.AspNetCore.Components.Forms.InputFile>().UploadFiles(
            InputFileContent.CreateFromBinary(TaskImagesTests.Png(500), "mockup.png"), InputFileContent.CreateFromBinary(TaskImagesTests.Png(), "notes.bmp"));
        page.WaitForAssertion(() => Assert.Equal("Remove mockup.png", Assert.Single(page.FindAll("#say-attached li button")).GetAttribute("aria-label")));
        Assert.Equal("alert", page.Find("#say-refused").GetAttribute("role"));
        Assert.Contains("'notes.bmp' is not an image", page.Find("#say-refused").TextContent);

        Act(() => page.Find("#say").Input("Lay it out as in the mockup."));
        Act(() => page.Find("#say-send").Click());

        page.WaitForAssertion(() => Assert.Single(runner.Commands));
        var told = runner.Commands[0];
        Assert.Equal((RunCommand.Say, "Lay it out as in the mockup.", "run-1"), (told.Verb, told.Text, told.RunId));
        Assert.Equal("mockup.png:500", Assert.Single(told.Images!) is var image ? $"{image.Name}:{image.Size}" : "");
        Assert.Matches("^[0-9a-f]{32}$", told.Message);
        Assert.Equal(TaskImagesTests.Png(500), fetched);
        Assert.Equal((System.Net.HttpStatusCode.NotFound, System.Net.HttpStatusCode.NotFound), (team, unknown));

        // Sent: the field is empty, and the server holds nothing of the message any more.
        page.WaitForAssertion(() => Assert.Equal("", page.Find("#say").GetAttribute("value") ?? ""));
        Assert.Empty(page.FindAll("#say-attached"));
        Assert.Empty(page.FindAll("#say-refused"));
        await Waiting.UntilAsync(() => !Directory.Exists(folder), "the images of the message to go from the server");
        using var later = As(_token);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await later.GetAsync($"/messages/{told.Message}/images/mockup.png")).StatusCode);

        // A message without images names none.
        runner.WhenTold = null;
        Act(() => page.Find("#say").Input("And British spelling."));
        Act(() => page.Find("#say-send").Click());
        page.WaitForAssertion(() => Assert.Equal(2, runner.Commands.Count));
        Assert.Equal((null, null), (runner.Commands[1].Images, runner.Commands[1].Message));

        // The machine refuses: said, with what became of the images, and nothing stays either.
        runner.Says = "The run is ending; write once it has.";
        page.FindComponent<Microsoft.AspNetCore.Components.Forms.InputFile>().UploadFiles(InputFileContent.CreateFromBinary(TaskImagesTests.Png(), "late.png"));
        page.WaitForAssertion(() => Assert.Single(page.FindAll("#say-attached li")));
        Act(() => page.Find("#say").Input("One more thing."));
        Act(() => page.Find("#say-send").Click());
        page.WaitForAssertion(() => Assert.Equal("The run is ending; write once it has. The images were not sent: attach them again.", page.Find("#run-said").TextContent));
        Assert.Equal("One more thing.", page.Find("#say").GetAttribute("value"));
        var messages = Path.Combine(_root, "queue", "images", "messages");
        await Waiting.UntilAsync(() => !Directory.Exists(messages) || Directory.GetDirectories(messages).Length == 0, "the images of the refused message to go");
    }

    private static DiffFile Changed(string path, string kind, int added, int removed, params DiffHunk[] hunks) =>
        new() { Path = path, Kind = kind, Added = added, Removed = removed, Hunks = [.. hunks] };

    private static DiffHunk Stretch(int old, int @new, params string[] lines) => new() { OldStart = old, NewStart = @new, Lines = [.. lines] };

    private static RunDiff Summed(params DiffFile[] files) => new() { Files = [.. files], Added = files.Sum(file => file.Added), Removed = files.Sum(file => file.Removed) };

    private async Task<IRenderedComponent<RunPage>> WithDiffAsync(PlayedRunner runner, BunitContext pages, RunDiff diff)
    {
        await runner.DiffAsync("run-1", diff);
        await Waiting.UntilAsync(() => Runners.DiffOf(Alex.Id, "run-1") is not null, "the diff of the run to reach the server");
        return Page(pages);
    }

    [Fact]
    public async Task The_changes_of_a_run_show_file_by_file_with_numbered_and_signed_lines_and_update_in_place()
    {
        var runner = await RunnerAsync(RunStatus.Running);
        using var pages = Pages();
        pages.JSInterop.Setup<string?>("cid.changes.state").SetResult("on");
        var greeting = Changed("src/Greeting.cs", DiffFile.WasChanged, 2, 1, Stretch(10, 10, " class Greeting", "-    old();", "+    <script>alert(1)</script>", "+    added();", " }", "\\ No newline at end of file"));
        greeting.Hunks[0].In = "namespace Shop";
        var renamed = Changed("src/New.cs", DiffFile.WasRenamed, 0, 0);
        renamed.Before = "src/Old.cs";
        var page = await WithDiffAsync(runner, pages, Summed(Changed("README.md", DiffFile.WasAdded, 2, 0, Stretch(0, 1, "+# Shop", "+")), greeting, renamed));

        // The button of the head says what there is, and the column its sum.
        page.WaitForAssertion(() => Assert.Equal("on", page.Find(".run-page").GetAttribute("data-changes")));
        var toggle = page.Find("#changes-toggle");
        Assert.Equal(("Changes · 3 files +4 −1", "true", "changes"), (toggle.QuerySelector(".to-changes")!.TextContent, toggle.GetAttribute("aria-pressed"), toggle.GetAttribute("aria-controls")));
        Assert.Equal("3 files +4 −1", string.Join(' ', page.FindAll("#changes .sum > *").Select(part => part.TextContent)));

        // Three files in the order they came in, each a button that says whether it is open, with its path, what happened to it and its numbers.
        var heads = page.FindAll("#changes .file h3 button");
        Assert.Equal(["README.md added +2 −0", "src/Greeting.cs +2 −1", "src/New.cs renamed from src/Old.cs +0 −0"],
            heads.Select(head => string.Join(' ', head.QuerySelectorAll(".path, .kind, .plus, .minus").Select(part => part.TextContent))));
        Assert.All(heads, head => Assert.Equal(("true", "BUTTON"), (head.GetAttribute("aria-expanded"), head.TagName)));
        Assert.Equal("file-1-lines", heads[1].GetAttribute("aria-controls"));
        Assert.Empty(page.FindAll("#changes .fresh"));

        // The lines: old and new numbers beside them, and a sign in front that tells added from removed without colour.
        var lines = page.FindAll("#file-1-lines .l");
        Assert.Equal(["stretch|@@ namespace Shop", "ctx|  class Greeting", "del|−     old();", "add|+     <script>alert(1)</script>", "add|+     added();", "ctx|  }", "note|  No newline at end of file"],
            lines.Select(line => $"{line.ClassList.First(name => name != "l")}|{line.TextContent}"));
        var numbers = page.FindAll("#file-1-lines .n");
        Assert.Equal("\n10\n11\n\n\n12\n", numbers[0].TextContent);
        Assert.Equal("\n10\n\n11\n12\n13\n", numbers[1].TextContent);
        // What a file holds is text on the page, never markup.
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", page.Markup);
        Assert.Empty(page.FindAll("#changes script"));
        Assert.Equal("Renamed, with no line changed.", page.Find("#file-2-lines").TextContent.Trim());
        // The lines scroll sideways by keyboard as well, and the line between the columns is moved by it.
        Assert.Equal(("0", "Lines of src/Greeting.cs"), (page.Find("#file-1-lines .code").GetAttribute("tabindex"), page.Find("#file-1-lines .code").GetAttribute("aria-label")));
        Assert.Equal(("separator", "0", "vertical"), (page.Find("#changes-split").GetAttribute("role"), page.Find("#changes-split").GetAttribute("tabindex"), page.Find("#changes-split").GetAttribute("aria-orientation")));

        // The reader folds the first file away; then the run changes one file more and adds another.
        Act(() => page.Find("#file-0").Click());
        Assert.Equal("false", page.Find("#file-0").GetAttribute("aria-expanded"));
        Assert.Empty(page.FindAll("#file-0-lines"));
        greeting = Changed("src/Greeting.cs", DiffFile.WasChanged, 3, 1, greeting.Hunks[0], Stretch(40, 41, " end", "+more();"));
        await runner.DiffAsync("run-1", Summed(Changed("README.md", DiffFile.WasAdded, 2, 0, Stretch(0, 1, "+# Shop", "+")), greeting, renamed, Changed("tests/GreetingTests.cs", DiffFile.WasAdded, 1, 0, Stretch(0, 1, "+test"))));

        // Without a reload: the numbers, the new lines, and a mark at what changed since; what was folded stays folded.
        page.WaitForAssertion(() => Assert.Equal("Changes · 4 files +6 −1", page.Find("#changes-toggle .to-changes").TextContent));
        Assert.Equal("false", page.Find("#file-0").GetAttribute("aria-expanded"));
        Assert.Equal("true", page.Find("#file-1").GetAttribute("aria-expanded"));
        Assert.Contains(page.FindAll("#file-1-lines .l"), line => line.TextContent == "+ more();");
        Assert.Equal(["src/Greeting.cs", "tests/GreetingTests.cs"], page.FindAll("#changes .file").Where(file => file.QuerySelector(".fresh") is not null).Select(file => file.QuerySelector(".path")!.TextContent));
        Assert.Equal("Changed since you looked", page.Find("#file-1 .fresh").TextContent);

        // Looked at, the mark goes: by folding it, or by the pointer coming to it.
        Act(() => page.Find("#file-1").Click());
        Assert.Null(page.Find("#file-1").QuerySelector(".fresh"));
        Act(() => page.FindAll("#changes .file")[3].TriggerEvent("onpointerenter", new Microsoft.AspNetCore.Components.Web.PointerEventArgs()));
        Assert.Empty(page.FindAll("#changes .fresh"));

        // Folded away with the button of the head: kept in the browser, and said to those who do not see it.
        Act(() => page.Find("#changes-toggle").Click());
        Assert.Equal(("off", "false"), (page.Find(".run-page").GetAttribute("data-changes"), page.Find("#changes-toggle").GetAttribute("aria-pressed")));
        Assert.Equal(false, Assert.Single(pages.JSInterop.Invocations, call => call.Identifier == "cid.changes.keep").Arguments[0]);
        Act(() => page.Find("#changes-toggle").Click());
        Assert.Equal("on", page.Find(".run-page").GetAttribute("data-changes"));
        Assert.Equal("Conversation", page.Find("#changes-toggle .to-talk").TextContent);
    }

    [Fact]
    public async Task Files_that_are_left_out_say_why_only_the_first_ten_are_open_and_no_other_developer_gets_any_of_it()
    {
        var runner = await RunnerAsync(RunStatus.Running);
        using var pages = Pages();
        var large = Changed("a-generated.txt", DiffFile.WasAdded, 2001, 0);
        large.LeftOut = Diffs.TooLarge(2001);
        var binary = Changed("b-logo.png", DiffFile.WasChanged, 0, 0);
        binary.LeftOut = Diffs.Binary;
        var rest = Enumerable.Range(1, 10).Select(number => Changed($"c-{number:00}.txt", DiffFile.WasChanged, 1, 0, Stretch(1, 1, "+x"))).ToArray();
        var page = await WithDiffAsync(runner, pages, Summed([large, binary, .. rest]));

        // Their numbers, and why their lines are not there; the column says that something is left out.
        page.WaitForAssertion(() => Assert.Equal(12, page.FindAll("#changes .file").Count));
        Assert.Equal("+2,001", page.Find("#file-0 .plus").TextContent);
        Assert.Equal("Too large to show here: 2,001 changed lines. Look at it in the worktree or in the pull request.", page.Find("#file-0-lines .why").TextContent);
        Assert.Equal("A binary file: its lines are not shown.", page.Find("#file-1-lines .why").TextContent);
        Assert.Equal("The lines of 2 files are not shown: each says why.", page.Find("#changes-left").TextContent);
        Assert.Equal("12 files", page.Find("#changes .sum h2").TextContent);

        // The first ten are open, the others are opened by their button.
        Assert.Equal(Enumerable.Repeat("true", 10).Concat(["false", "false"]), page.FindAll("#changes .file h3 button").Select(head => head.GetAttribute("aria-expanded")));
        Act(() => page.Find("#file-11").Click());
        Assert.Equal("+ x", page.Find("#file-11-lines .l.add").TextContent);

        // Until the browser said what it keeps, the stylesheet decides by the width, and the button does not say more than it knows.
        Assert.Equal(("", null), (page.Find(".run-page").GetAttribute("data-changes"), page.Find("#changes-toggle").GetAttribute("aria-pressed")));

        // Another developer: neither the run nor what it changed, by the page or by what the page reads from.
        Assert.Null(Runners.DiffOf(Kim.Id, "run-1"));
        using var others = Pages(Kim);
        var other = Page(others);
        Assert.Equal("No such run", other.Find("h1").TextContent);
        Assert.Empty(other.FindAll("#changes"));
        Assert.Empty(other.FindAll("#changes-toggle"));
        Assert.DoesNotContain("a-generated.txt", other.Markup);

        // The code is on the machine: once it is gone, the server has nothing of it any more.
        await runner.Connection.StopAsync();
        await Waiting.UntilAsync(() => !Runners.Of(Alex.Id).Connected, "the runner to be gone");
        Assert.Null(Runners.DiffOf(Alex.Id, "run-1"));
        page.WaitForAssertion(() => Assert.Equal("Your machine is not connected: the changes show once it is.", page.Find("#changes-none").TextContent));
    }

    [Fact]
    public async Task Without_changes_the_column_says_so_and_an_older_cid_is_told_to_be_installed_anew()
    {
        var runner = await RunnerAsync(RunStatus.Running);
        using var pages = Pages();
        var page = Page(pages);

        // Asked for, not there yet.
        Assert.Equal("Fetching the changes from your machine …", page.Find("#changes-none").TextContent);
        Assert.Equal("Changes", page.Find("#changes-toggle .to-changes").TextContent);

        await runner.DiffAsync("run-1", new RunDiff());
        page.WaitForAssertion(() => Assert.Equal("No changes yet.", page.Find("#changes-none").TextContent));

        // A runner from before it could: it says nothing of diffs.
        runner.SendsDiffs = false;
        await runner.HelloAsync("run-1");
        await Waiting.UntilAsync(() => !Runners.SendsDiffs(Alex.Id), "the older runner to say hello");
        await runner.Connection.StopAsync();
        await Waiting.UntilAsync(() => !Runners.Of(Alex.Id).Connected, "the runner to be gone");
        await runner.Connection.StartAsync();
        await runner.HelloAsync("run-1");
        await runner.RunAsync("run-1", RunStatus.Running);
        await Waiting.UntilAsync(() => Runners.Of(Alex.Id) is { Connected: true, Runs.Count: > 0 }, "the older runner to be back");
        using var later = Pages();
        var old = Page(later);
        Assert.Equal("Your cid is older than this page: install it anew to see the changes.", old.Find("#changes-none").TextContent);
    }

    [Fact]
    public async Task The_conversation_names_the_images_that_came_with_a_message()
    {
        var runner = await RunnerAsync(RunStatus.Running);
        using var pages = Pages();
        var page = Page(pages);
        await Waiting.UntilAsync(() => runner.Watched.Count > 0, "the page to watch the run");

        await runner.SaidAsync("run-1", 0, new List<ChatEntry>
        {
            new() { Kind = ChatKind.You, Text = "As in the mockup.", Images = [@"C:\Users\alex\.consider-it-done\runs\run-1\attachments\mockup.png", "/home/alex/.consider-it-done/runs/run-1/attachments/bug-2.png"] },
            new() { Kind = ChatKind.You, Text = "And British spelling." },
        });

        // By their names alone: the paths are those of the machine.
        page.WaitForAssertion(() => Assert.Equal(2, page.FindAll(".said-you").Count));
        var first = page.FindAll(".said-you")[0];
        Assert.Equal("Images with this message", first.QuerySelector(".with")!.GetAttribute("aria-label"));
        Assert.Equal(["mockup.png", "bug-2.png"], first.QuerySelectorAll(".with li").Select(item => item.TextContent.TrimStart(ConsiderItDone.Queue.Components.RunLines.Attach[0])));
        Assert.DoesNotContain("Users", first.TextContent);
        Assert.Null(page.FindAll(".said-you")[1].QuerySelector(".with"));
    }

    [Fact]
    public async Task A_run_at_work_is_written_to_and_aborted_and_one_that_ended_is_taken_up_or_started_anew()
    {
        var runner = await RunnerAsync(RunStatus.Running);
        using var pages = Pages();
        var page = Page(pages);

        // At work: a message to its agent, and Abort.
        Assert.Equal(["Abort"], page.FindAll("#run-acts button").Select(button => button.TextContent));
        Assert.True(page.Find("#say-send").HasAttribute("disabled"));
        Act(() => page.Find("#say").Input("Use British spelling."));
        Act(() => page.Find("#say-send").Click());
        page.WaitForAssertion(() => Assert.Single(runner.Commands));
        Assert.Equal((RunCommand.Say, "Use British spelling.", "run-1"), (runner.Commands[0].Verb, runner.Commands[0].Text, runner.Commands[0].RunId));
        page.WaitForAssertion(() => Assert.Equal("", page.Find("#say").GetAttribute("value") ?? ""));
        Act(() => page.Find("#do-abort").Click());
        page.WaitForAssertion(() => Assert.Equal(RunCommand.Abort, runner.Commands.Last().Verb));
        Free(page);

        // Aborted: started anew, and nothing to write to.
        await runner.RunAsync("run-1", RunStatus.Aborted);
        page.WaitForAssertion(() => Assert.Equal(["Start anew"], page.FindAll("#run-acts button").Select(button => button.TextContent)));
        // And it does not look like one that is done.
        Assert.DoesNotContain("status-done", page.Find("#run-state").ClassList);
        Assert.True(page.Find("#say").HasAttribute("disabled"));

        // Interrupted, as after the runner was stopped: resumed, started anew or ended.
        await runner.RunAsync("run-1", RunStatus.Running, more: report => (report.Active, report.Interrupted) = (false, true));
        page.WaitForAssertion(() => Assert.Equal(["Resume", "Start anew", "End it"], page.FindAll("#run-acts button").Select(button => button.TextContent)));
        Act(() => page.Find("#do-resume").Click());
        page.WaitForAssertion(() => Assert.Equal(RunCommand.Resume, runner.Commands.Last().Verb));
        Free(page);

        // Done and kept local: pushed from here. A message takes it up again.
        await runner.RunAsync("run-1", RunStatus.Done);
        page.WaitForAssertion(() => Assert.Equal(["Push and open pull request"], page.FindAll("#run-acts button").Select(button => button.TextContent)));
        Assert.Contains("status-done", page.Find("#run-state").ClassList);
        Assert.Contains("Kept local", page.Find("#ended").TextContent);
        Act(() => page.Find("#say").Input("Are empty lines trimmed?"));
        Act(() => page.Find("#say").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Enter", CtrlKey = true }));
        page.WaitForAssertion(() => Assert.Equal((RunCommand.Say, "Are empty lines trimmed?"), (runner.Commands.Last().Verb, runner.Commands.Last().Text)));
        Free(page);

        // What the run left open is listed on its last card, and done by asking the run for it in the words it was left with.
        await runner.JournalAsync("run-1",
            new JournalEntry { Stage = StageId.Implementation, Kind = JournalKind.Open, Text = "The greeting of the invoice is not trimmed." },
            new JournalEntry { Stage = StageId.Implementation, Kind = JournalKind.Rejected, Ref = "R1-2", Text = "Renaming `Greeting` is a change of its own." });
        page.WaitForAssertion(() => Assert.Equal("LEFT OPEN · 2 FOLLOW-UPS", page.Find("#left-open").TextContent));
        Assert.Contains("2 left open", page.Find("#ended .facts").TextContent);
        Act(() => page.FindAll(".do-it")[1].Click());
        page.WaitForAssertion(() => Assert.Equal((RunCommand.Say, "Renaming `Greeting` is a change of its own."), (runner.Commands.Last().Verb, runner.Commands.Last().Text)));
        Free(page);

        // Done with a pull request: brought up to date with what was merged since.
        await runner.RunAsync("run-1", RunStatus.Done, more: report => report.State.PrUrl = "https://github.com/team/shop/pull/53");
        page.WaitForAssertion(() => Assert.Equal(["Resolve conflicts"], page.FindAll("#run-acts button").Select(button => button.TextContent)));
        Assert.Contains("PR #53 open", page.Find("#ended .facts").TextContent);
        Assert.Equal("Open PR", page.Find("#ended-pr").TextContent);
        Act(() => page.Find("#do-update").Click());
        page.WaitForAssertion(() => Assert.Equal(RunCommand.Update, runner.Commands.Last().Verb));
        Free(page);

        // What the machine cannot do is said, and what was typed stays.
        runner.Says = "The pull request is merged already.";
        Act(() => page.Find("#say").Input("One more thing."));
        Act(() => page.Find("#say-send").Click());
        page.WaitForAssertion(() => Assert.Equal("The pull request is merged already.", page.Find("#run-said").TextContent));
        Assert.Equal("One more thing.", page.Find("#say").GetAttribute("value"));
    }

    /// <summary>
    /// Waits until the page has the answer of the machine to what it was last asked. The runner notes a
    /// command before its answer is back; pressed in between, the next button does nothing, as on a real
    /// page, where it is disabled meanwhile.
    /// </summary>
    private static void Free(IRenderedComponent<RunPage> page) =>
        page.WaitForAssertion(() => Assert.DoesNotContain(page.FindAll("#run-acts button"), button => button.HasAttribute("disabled")), Waiting.AtMost);

    [Fact]
    public async Task What_the_runner_says_later_than_a_second_still_reaches_a_page_that_waits_for_it()
    {
        var runner = await RunnerAsync(RunStatus.Running);
        using var pages = Pages();
        var page = Page(pages);

        // As on a busy machine: the run ends only after bUnit by itself would have given up waiting for it.
        var later = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(1.5));
            await runner.RunAsync("run-1", RunStatus.Aborted);
        });
        page.WaitForAssertion(() => Assert.Equal(["Start anew"], page.FindAll("#run-acts button").Select(button => button.TextContent)));
        await later;
    }

    [Fact]
    public async Task A_button_the_page_draws_only_seconds_later_is_still_clicked()
    {
        var runner = await RunnerAsync(RunStatus.Running);
        using var pages = Pages();
        var page = Page(pages);

        // As on a busy machine: Retry is there only once the run has ended, seconds after it was to be clicked.
        var later = Task.Run(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            await runner.RunAsync("run-1", RunStatus.Aborted);
        });
        Act(() => page.Find("#do-retry").Click());
        Act(() => page.Find("#anew-yes").Click());
        page.WaitForAssertion(() => Assert.Equal(RunCommand.Retry, Assert.Single(runner.Commands).Verb));
        await later;
    }

    [Fact]
    public async Task Starting_anew_asks_first_and_then_goes_to_the_new_run()
    {
        var runner = await RunnerAsync(RunStatus.Failed);
        using var pages = Pages();
        var page = Page(pages);
        var address = pages.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        var first = address.Uri;

        // Pressed: nothing is asked of the machine yet. The question says what it would do, and how to go on instead.
        Act(() => page.Find("#do-retry").Click());
        Assert.Empty(runner.Commands);
        var asks = page.Find("#anew-confirm");
        Assert.Equal(("group", "anew-asks"), (asks.GetAttribute("role"), asks.GetAttribute("aria-labelledby")));
        Assert.Contains("Start this task anew as a run of its own?", page.Find("#anew-asks").TextContent);
        Assert.Contains("To go on where it stopped, use Resume instead.", page.Find("#anew-asks").TextContent);
        Assert.Equal(["Start a new run", "Cancel"], page.FindAll("#anew-confirm button").Select(button => button.TextContent));
        // The other buttons give way to it, so that none is pressed by the way.
        Assert.Empty(page.FindAll("#do-retry, #do-resume"));

        // Cancelled: the buttons are back, and still nothing was asked.
        Act(() => page.Find("#anew-no").Click());
        Assert.Equal(["Resume", "Start anew"], page.FindAll("#run-acts button").Select(button => button.TextContent));
        Assert.Empty(runner.Commands);

        // Confirmed: asked once, and the page says that it waits for the new run.
        Act(() => page.Find("#do-retry").Click());
        Act(() => page.Find("#anew-yes").Click());
        page.WaitForAssertion(() => Assert.Equal(RunCommand.Retry, Assert.Single(runner.Commands).Verb));
        page.WaitForAssertion(() => Assert.Equal("status", page.Find("#run-starting").GetAttribute("role")));
        Assert.Empty(page.FindAll("#anew-confirm"));
        Assert.Equal(first, address.Uri);

        // A run of another task that the machine starts meanwhile is not it.
        await runner.HelloAsync("run-1", "run-other", "run-2");
        await runner.RunAsync("run-other", RunStatus.Running, more: report => report.State.Task = "Something else");
        await Waiting.UntilAsync(() => Runners.Of(Alex.Id).Runs.Count == 2, "the other run to reach the server");
        Assert.Equal(first, address.Uri);

        // The new run of this task: the page goes to it.
        await runner.RunAsync("run-2", RunStatus.Running);
        await Waiting.UntilAsync(() => address.Uri.EndsWith("/runs/run-2", StringComparison.Ordinal), "the page to go to the new run");
    }

    [Fact]
    public async Task A_refused_start_stays_on_the_run_and_says_why()
    {
        var runner = await RunnerAsync(RunStatus.Aborted);
        runner.Says = "This run is at work.";
        using var pages = Pages();
        var page = Page(pages);
        var address = pages.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        var first = address.Uri;

        Act(() => page.Find("#do-retry").Click());
        // An aborted run cannot be resumed: the question does not speak of it.
        Assert.DoesNotContain("Resume", page.Find("#anew-asks").TextContent);
        Act(() => page.Find("#anew-yes").Click());

        page.WaitForAssertion(() => Assert.Equal("This run is at work.", page.Find("#run-said").TextContent));
        Assert.Empty(page.FindAll("#run-starting"));
        await runner.HelloAsync("run-1", "run-2");
        await runner.RunAsync("run-2", RunStatus.Running);
        await Waiting.UntilAsync(() => Runners.Of(Alex.Id).Runs.Count == 2, "the second run to reach the server");
        Assert.Equal(first, address.Uri);
    }

    [Fact]
    public async Task A_run_at_a_terminal_is_shown_and_not_steered_from_here()
    {
        await RunnerAsync(RunStatus.Waiting, more: report => (report.Hosted, report.Active) = (false, false));
        using var pages = Pages();
        var page = Page(pages);

        Assert.Contains("answered there", page.Find("#elsewhere").TextContent);
        Assert.Empty(page.FindAll("#run-acts button"));
        Assert.Empty(page.FindAll("#prompt"));
        Assert.True(page.Find("#say").HasAttribute("disabled"));
    }
}
