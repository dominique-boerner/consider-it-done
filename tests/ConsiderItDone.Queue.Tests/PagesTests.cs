using System.Text.Json;
using Bunit;
using ConsiderItDone.Core;
using ConsiderItDone.Queue.Components;
using ConsiderItDone.Queue.Components.Pages;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using static ConsiderItDone.Queue.Tests.Acting;

namespace ConsiderItDone.Queue.Tests;

/// <summary>The pages a developer works on: the start with the queue, the list of their runs, and a run.</summary>
public sealed class PagesTests : IDisposable
{
    private const string Shop = "https://github.com/team/shop.git";
    private const string Web = "https://github.com/team/web.git";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "cid-tests", Guid.NewGuid().ToString("N")[..8]);
    private readonly WebApplicationFactory<Program> _server;

    public PagesTests()
    {
        _server = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("CID_QUEUE_TOKEN", "s3cret");
            builder.UseSetting("CID_QUEUE_DATA", Path.Combine(_root, "queue"));
            TestSignIn.Use(builder);
        });
        _ = _server.Server;
    }

    private static readonly Person Alex = TestSignIn.Person(TestSignIn.Alex);
    private static readonly Person Kim = TestSignIn.Person(TestSignIn.Kim);

    private Runners Runners => _server.Services.GetRequiredService<Runners>();
    private QueueStore Store => _server.Services.GetRequiredService<QueueStore>();

    public void Dispose()
    {
        _server.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private BunitContext Pages(Person person)
    {
        var pages = new BunitContext();
        pages.JSInterop.Mode = JSRuntimeMode.Loose;
        pages.Services.AddSingleton(Runners);
        pages.Services.AddSingleton(Store);
        pages.Services.AddSingleton(_server.Services.GetRequiredService<Machines>());
        pages.Services.AddSingleton(TimeProvider.System);
        pages.AddAuthorization().SetAuthorized(person.Name).SetClaims(SignIn.Principal(person).Claims.ToArray());
        return pages;
    }

    /// <summary>The runner of a developer says that it is there, and which repositories it serves.</summary>
    private void Runner(Person person, params string[] remotes)
    {
        Runners.Connected(person, person.Id + "-connection");
        Runners.Hello(person, person.Id + "-connection", new RunnerHello
        {
            Machine = person.Name.ToLowerInvariant() + "-laptop",
            Version = "1.2.3",
            Repositories = [.. remotes.Select(remote => new ServedRepository { Name = remote.Split('/').Last().Replace(".git", ""), Remote = Remotes.Normal(remote) })],
            Runs = ["run-asks", "run-works", "run-done", "run-terminal"],
        });
    }

    private void Run(Person person, string id, RunStatus status, string task, Action<RunReport>? more = null)
    {
        var report = new RunReport
        {
            State = new RunState
            {
                Id = id,
                Task = task,
                Status = status,
                Branch = "cid/" + id,
                CreatedAt = DateTimeOffset.UtcNow.AddHours(-2),
                Stages =
                [
                    new StageState { Id = StageId.Analysis, Status = StageStatus.Done, Seconds = 65 },
                    new StageState { Id = StageId.Implementation, Status = status == RunStatus.Done ? StageStatus.Done : StageStatus.Running, Round = 2, Detail = "writes the tests" },
                    new StageState { Id = StageId.Review, Status = status == RunStatus.Done ? StageStatus.Done : StageStatus.Pending },
                ],
            },
            Hosted = true,
            Active = status is RunStatus.Running or RunStatus.Waiting,
            Repository = "shop",
        };
        more?.Invoke(report);
        Runners.Run(person, person.Id + "-connection", report);
    }

    private QueueTask Posted(string repository, string key, string title, string text = "") => Store.Add(repository, title, text, key, null).Task;

    [Fact]
    public void The_start_lists_only_the_tasks_of_the_repositories_ones_runner_serves_and_Take_makes_one_ones_own()
    {
        Runner(Alex, Shop);
        Runner(Kim, Shop);
        var greeting = Posted(Shop, "SHOP-1", "Add a greeting", "Greet whoever starts the program.");
        Posted(Web, "WEB-1", "Not for Alex");
        var invoice = Posted(Shop, "SHOP-3", "Pay by invoice");
        Store.Take(invoice.Id, "Kim Example", null, Kim.Id);
        using var pages = Pages(Alex);

        var page = pages.Render<Home>();

        // Read before it is taken: its text is there. What is for another repository is not shown at all.
        Assert.Contains("Greet whoever starts the program.", page.Find($"#task-{greeting.Id} .text").TextContent);
        Assert.DoesNotContain("WEB-1", page.Markup);
        Assert.Contains("Kim Example has it", page.Find($"#task-{invoice.Id} .who").TextContent);
        Assert.Empty(page.FindAll($"#task-{invoice.Id} button"));
        Assert.Equal("1", page.Find("#open-count").TextContent);

        Act(() => page.Find($"#task-{greeting.Id} button.take").Click());

        // Assigned to whoever is signed in; their runner starts it.
        var assigned = Store.Get(greeting.Id)!;
        Assert.Equal((QueueTaskStatus.Assigned, Alex.Id, "Alex Example"), (assigned.Status, assigned.Person, assigned.TakenBy));
        Assert.Contains("SHOP-1 is yours. Its run starts on alex-laptop.", page.Find("#said").TextContent);
        Assert.Empty(page.FindAll($"#task-{greeting.Id} button.take"));
        Assert.Equal("0", page.Find("#open-count").TextContent);

        // Kim sees whose it is, and cannot take it.
        using var kims = Pages(Kim);
        var kim = kims.Render<Home>();
        Assert.Contains("Alex Example has it", kim.Find($"#task-{greeting.Id} .who").TextContent);
        Assert.Empty(kim.FindAll($"#task-{greeting.Id} button"));
        // What Kim's own machine took is a run of Kim's, not a task of the queue.
        Assert.Empty(kim.FindAll($"#task-{invoice.Id}"));

        // Given back while no machine took it: open again, on Kim's page as well, which is open meanwhile.
        Act(() => page.Find($"#task-{greeting.Id} button.withdraw").Click());
        Assert.Equal(QueueTaskStatus.Open, Store.Get(greeting.Id)!.Status);
        kim.WaitForAssertion(() => Assert.Single(kim.FindAll($"#task-{greeting.Id} button.take")));

        // Taken by Kim: Alex's page, open meanwhile, no longer offers it.
        Act(() => kim.Find($"#task-{greeting.Id} button.take").Click());
        Assert.Equal(Kim.Id, Store.Get(greeting.Id)!.Person);
        page.WaitForAssertion(() => Assert.Contains("Kim Example has it", page.Find($"#task-{greeting.Id} .who").TextContent));
        Assert.Empty(page.FindAll($"#task-{greeting.Id} button"));
    }

    [Fact]
    public void A_task_written_on_the_start_goes_into_the_queue_as_ones_own_for_the_repository_that_was_picked()
    {
        Runner(Alex, Shop, Web);
        using var pages = Pages(Alex);
        var page = pages.Render<Home>();

        // Nothing written: nothing to send.
        Assert.True(page.Find("#send").HasAttribute("disabled"));

        Act(() => page.Find("#repository").Change(Remotes.Normal(Web)));
        Act(() => page.Find("#task").Input("# Trim empty lines\n\nLines of only spaces count as empty."));
        Act(() => page.Find("#send").Click());

        var task = Assert.Single(Store.List());
        Assert.Equal((Remotes.Normal(Web), "Trim empty lines", "Lines of only spaces count as empty."), (task.Repository, task.Title, task.Text));
        Assert.Equal((QueueTaskStatus.Assigned, Alex.Id), (task.Status, task.Person));
        Assert.Equal("", page.Find("#task").GetAttribute("value") ?? "");
        Assert.Contains("Its run starts on alex-laptop.", page.Find("#said").TextContent);

        // Ctrl+Enter sends as the button does.
        Act(() => page.Find("#task").Input("Say hello"));
        Act(() => page.Find("#task").KeyDown(new Microsoft.AspNetCore.Components.Web.KeyboardEventArgs { Key = "Enter", CtrlKey = true }));
        Assert.Equal(2, Store.List().Count);
    }

    [Fact]
    public void Without_a_machine_the_start_says_how_to_connect_one_and_shows_no_task()
    {
        Posted(Shop, "SHOP-1", "Add a greeting");
        using var pages = Pages(Alex);

        var page = pages.Render<Home>();

        Assert.Contains("Your machine is not connected.", page.Find("#no-machine").TextContent);
        Assert.Contains("cid runner", page.Find("#no-machine").TextContent);
        Assert.Empty(page.FindAll(".task"));
        Assert.Contains("off", page.Find("#machine").ClassList);

        // It connects while the page is open: the page shows its queue without being asked.
        Runner(Alex, Shop);
        page.WaitForAssertion(() => Assert.Single(page.FindAll(".task")));
        Assert.Contains("on", page.Find("#machine").ClassList);
        Assert.Equal("alex-laptop is connected", page.Find("#machine").GetAttribute("aria-label"));
    }

    [Fact]
    public void The_runs_of_ones_machine_are_listed_by_what_they_need_and_found_by_a_search()
    {
        Runner(Alex, Shop);
        Run(Alex, "run-asks", RunStatus.Waiting, "# SHOP-1: Add a greeting", report =>
        {
            report.State.Queue = new QueueLink { Key = "SHOP-1" };
            report.Prompt = new RunPrompt { Id = "p1", Kind = RunPrompt.Questions, Payload = JsonSerializer.SerializeToElement(new QuestionsAsked { Asker = "analyst" }, Json.Line) };
        });
        Run(Alex, "run-works", RunStatus.Running, "Pay by invoice");
        Run(Alex, "run-done", RunStatus.Done, "Trim empty lines", report => report.State.PrUrl = "https://github.com/team/shop/pull/53");
        Run(Alex, "run-terminal", RunStatus.Running, "Stopped half way", report => (report.Hosted, report.Active, report.Interrupted) = (false, false, true));
        using var pages = Pages(Alex);

        var page = pages.Render<Home>();

        var needs = page.Find("#group-needsyou");
        Assert.Contains("Needs you", needs.QuerySelector("h2")!.TextContent);
        Assert.Equal("2", needs.QuerySelector(".count")!.TextContent);
        var asks = needs.QuerySelector("a[href='/runs/run-asks']")!;
        Assert.Equal(("SHOP-1", "Add a greeting", "Implementer: Question for you"),
            (asks.QuerySelector(".key")!.TextContent, asks.QuerySelector(".title")!.TextContent, asks.QuerySelector(".state")!.TextContent));
        Assert.Contains("Interrupted", needs.QuerySelector("a[href='/runs/run-terminal'] .state")!.TextContent);
        Assert.Equal("Implementer: writes the tests", page.Find("#group-working a[href='/runs/run-works'] .state").TextContent);
        Assert.Equal("Reporter: Done · PR #53", page.Find("#group-done a[href='/runs/run-done'] .state").TextContent);

        // What needs its user is marked at its left; each run is in the colour of the agent it is with.
        Assert.Contains("needs", asks.ClassList);
        Assert.DoesNotContain("needs", page.Find("a[href='/runs/run-done']").ClassList);
        Assert.Contains("reporter", page.Find("a[href='/runs/run-done']").ClassList);

        // Kim sees none of Alex's runs.
        using var kims = Pages(Kim);
        Assert.Empty(kims.Render<Home>().FindAll(".run"));

        Act(() => page.Find(".search input").Input("invoice"));
        Assert.Equal("/runs/run-works", Assert.Single(page.FindAll(".run")).GetAttribute("href"));
    }

    [Fact]
    public void The_page_of_a_run_shows_its_head_its_stages_and_its_conversation_as_the_machine_sends_it()
    {
        Runner(Alex, Shop);
        Run(Alex, "run-done", RunStatus.Done, "Trim empty lines", report => report.State.PrUrl = "https://github.com/team/shop/pull/53");
        using var pages = Pages(Alex);

        var page = pages.Render<RunPage>(parameters => parameters.Add(run => run.Id, "run-done"));

        Assert.Equal("Trim empty lines", page.Find("#run-title").TextContent);
        Assert.Equal("https://github.com/team/shop/pull/53", page.Find("#open-pr").GetAttribute("href"));
        Assert.Contains("Open PR #53", page.Find("#open-pr").TextContent);
        Assert.Equal(["Analysis", "Implementation ×2", "Review"], page.FindAll(".stage .cap").Select(caption => caption.TextContent));
        // Between two stages a line, and what a stage took on a look at it.
        Assert.Equal(2, page.FindAll(".stages .join").Count);
        Assert.Contains("1m 05s", page.Find(".stage.analyst").GetAttribute("title"));
        Assert.Contains("cid/run-done", page.Find(".head .where").TextContent);
        Assert.Contains("selected", page.Find("a[href='/runs/run-done']").ClassList);
        Assert.Contains("Fetching the conversation", page.Find("#chat-waits").TextContent);

        // The machine sends it: the page shows it without being asked, and what a text holds stays text.
        Runners.Chat(Alex, Alex.Id + "-connection", "run-done", 0,
        [
            new ChatEntry { Kind = ChatKind.Said, Stage = StageId.Implementation, Agent = "implementation", Text = "I read `Greeting.cs`." },
            new ChatEntry { Kind = ChatKind.Said, Stage = StageId.Implementation, Agent = "implementation", Text = "Now the tests." },
            new ChatEntry { Kind = ChatKind.Result, Stage = StageId.Implementation, Agent = "implementation", Text = "Done: **trimmed**. <script>alert(1)</script>" },
            new ChatEntry { Kind = ChatKind.Decided, Text = "Approved the plan." },
            new ChatEntry { Kind = ChatKind.Decided, Text = "Allowed the implementer to run dotnet test." },
            new ChatEntry { Kind = ChatKind.Note, Text = "Pushed and opened https://github.com/team/shop/pull/53. See `https://example.com` and javascript:alert(1)." },
        ]);
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("#talk")));

        // One bubble for the stretch of work: what the agent handed back, and what it said on the way folded.
        var result = Assert.Single(page.FindAll(".item.agent.implementer"));
        Assert.Equal("Implementer", result.QuerySelector(".who .name")!.TextContent);
        Assert.Equal("2 more things it said on the way", result.QuerySelector(".earlier summary")!.TextContent);
        Assert.Equal("Greeting.cs", result.QuerySelector(".earlier code")!.TextContent);
        Assert.Equal("trimmed", result.QuerySelector(".bubble > .words strong")!.TextContent);
        Assert.Null(result.QuerySelector("script"));
        Assert.Contains("<script>alert(1)</script>", result.TextContent);

        // What its user decided stands at the right as a decision; a step allowed, and what cid did, are lines.
        var decided = Assert.Single(page.FindAll(".item.decision.yours"));
        Assert.Equal(("DECISION", "You"), (decided.QuerySelector(".label")!.TextContent, decided.QuerySelector(".by")!.TextContent));
        Assert.Contains("Approved the plan.", decided.QuerySelector(".bubble")!.TextContent);
        Assert.Equal(
            ["Allowed the implementer to run dotnet test.", "Pushed and opened shop/pull/53. See https://example.com and javascript:alert(1)."],
            page.FindAll(".note-line").Select(note => note.TextContent.Trim()));

        // An address of the web is a link, short where it is a pull request; nothing else is, nor what is code.
        var link = Assert.Single(page.FindAll(".note-line a"));
        Assert.Equal(("https://github.com/team/shop/pull/53", "shop/pull/53", "noopener noreferrer"), (link.GetAttribute("href"), link.TextContent, link.GetAttribute("rel")));

        // A run of someone else, or one the machine does not have: not shown.
        using var kims = Pages(Kim);
        Assert.NotEmpty(kims.Render<RunPage>(parameters => parameters.Add(run => run.Id, "run-done")).FindAll("#no-run"));
    }

    [Fact]
    public void What_the_agents_wrote_down_stands_in_the_conversation_where_it_happened()
    {
        Runner(Alex, Shop);
        Run(Alex, "run-done", RunStatus.Done, "Trim empty lines", report =>
        {
            report.State.FilesChanged = 4;
            report.State.Stages.Add(new StageState { Id = StageId.Mutation, Status = StageStatus.Done, Round = 2, Detail = "5 of 10 not noticed" });
            report.State.Stages[2].Detail = "3 findings, 1 blocking";
        });
        using var pages = Pages(Alex);
        var page = pages.Render<RunPage>(parameters => parameters.Add(run => run.Id, "run-done"));

        var start = DateTimeOffset.UtcNow.AddHours(-1);
        Runners.Chat(Alex, Alex.Id + "-connection", "run-done", 0,
        [
            new ChatEntry { Time = start, Kind = ChatKind.Result, Stage = StageId.Analysis, Agent = "analysis", Text = "The plan." },
            new ChatEntry { Time = start.AddMinutes(10), Kind = ChatKind.Result, Stage = StageId.Implementation, Agent = "implementation", Text = "Trimmed." },
            new ChatEntry { Time = start.AddMinutes(20), Kind = ChatKind.Result, Stage = StageId.Review, Agent = "review", Text = "Two things." },
            new ChatEntry { Time = start.AddMinutes(30), Kind = ChatKind.Result, Stage = StageId.Implementation, Agent = "fix", Text = "Mended one." },
        ]);
        Runners.Journal(Alex, Alex.Id + "-connection", "run-done",
        [
            // The analyst's decisions are part of the plan, and not said again.
            new JournalEntry { Time = start.AddMinutes(-1), Stage = StageId.Analysis, Kind = JournalKind.Decision, Text = "Trim at the edges only." },
            new JournalEntry { Time = start.AddMinutes(5), Stage = StageId.Implementation, Kind = JournalKind.Decision, Text = "Keep `Trim` public." },
            new JournalEntry { Time = start.AddMinutes(6), Stage = StageId.Implementation, Kind = JournalKind.Deviation, Text = "No new file, against the plan." },
            new JournalEntry { Time = start.AddMinutes(7), Stage = StageId.Implementation, Kind = JournalKind.Assumption, Text = "Tabs count as empty." },
            new JournalEntry { Time = start.AddMinutes(7), Stage = StageId.Implementation, Kind = JournalKind.Assumption, Text = "Windows line ends too." },
            // Written a moment before its agent's words arrived: it stands after them.
            new JournalEntry { Time = start.AddMinutes(20).AddSeconds(-1), Stage = StageId.Review, Kind = JournalKind.Finding, Ref = "R1-1", Text = "Null is not handled." },
            new JournalEntry { Time = start.AddMinutes(20).AddSeconds(-1), Stage = StageId.Review, Kind = JournalKind.Finding, Ref = "R1-2", Text = "The name is too wide." },
            new JournalEntry { Time = start.AddMinutes(29), Stage = StageId.Implementation, Kind = JournalKind.Fixed, Ref = "R1-1", Text = "Returns the empty text." },
            new JournalEntry { Time = start.AddMinutes(29), Stage = StageId.Implementation, Kind = JournalKind.Rejected, Ref = "R1-2", Text = "Renaming is a change of its own." },
            new JournalEntry { Time = start.AddMinutes(31), Stage = StageId.Implementation, Kind = JournalKind.Open, Text = "The invoice is not trimmed." },
        ]);
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll(".fold")));

        // In the order it happened: the analyst, the implementer's decisions and notes, its words, the review and what came of it.
        Assert.Equal(
            ["agent analyst", "decision", "decision", "fold", "agent implementer", "agent reviewer", "fold", "decision", "agent implementer"],
            page.FindAll("#talk > *").Select(item => item.QuerySelector(".fold") is not null ? "fold" : string.Join(' ', item.ClassList.Where(name => name != "item")).Trim()));
        Assert.Equal(
            [("DECISION", "Implementer"), ("DEVIATION FROM THE PLAN", "Implementer"), ("FINDING R1-2 NOT FIXED", "Implementer")],
            page.FindAll(".item.decision").Select(decision => (decision.QuerySelector(".label")!.TextContent, decision.QuerySelector(".by")!.TextContent)));
        Assert.Equal("Trim", page.Find(".item.decision code").TextContent);
        Assert.Equal(["2 assumptions of the implementer", "Review · 2 findings · 1 fixed · 1 not fixed"], page.FindAll(".fold summary > span").Select(heading => heading.TextContent));
        Assert.Equal(["fixed", "not fixed"], page.FindAll(".found .out").Select(outcome => outcome.TextContent));

        // The head counts what the stages found; the last card what came out, and what is left to do.
        Assert.Equal(["Analysis", "Implementation ×2", "Review · 3", "Mutation ×2 · 5/10"], page.FindAll(".stage .cap").Select(caption => caption.TextContent));
        var ended = page.Find("#ended");
        Assert.Contains("good", ended.ClassList);
        Assert.Equal("Done", ended.QuerySelector("h2")!.TextContent);
        Assert.Contains("kept local · 4 files · 1 deviation · 2 left open", ended.QuerySelector(".facts")!.TextContent);
        Assert.Equal("Mutation testing: 5 of 10 not noticed; review: 3 findings, 1 blocking; kept local on cid/run-done.", page.Find("#ended-text").TextContent);
        Assert.Equal("LEFT OPEN · 2 FOLLOW-UPS", page.Find("#left-open").TextContent);
        Assert.Equal(["Renaming is a change of its own.", "The invoice is not trimmed."], page.FindAll(".open-point .words").Select(point => point.TextContent));
    }

    [Fact]
    public void A_run_at_work_shows_its_agent_and_the_step_it_is_at()
    {
        Runner(Alex, Shop);
        Run(Alex, "run-works", RunStatus.Running, "Trim empty lines", report =>
        {
            report.Active = report.Hosted = true;
            report.State.Stages[1].Activity = ["Read Greeting.cs", "Edit README.md"];
        });
        using var pages = Pages(Alex);
        var page = pages.Render<RunPage>(parameters => parameters.Add(run => run.Id, "run-works"));
        Runners.Chat(Alex, Alex.Id + "-connection", "run-works", 0, [new ChatEntry { Kind = ChatKind.Result, Stage = StageId.Analysis, Agent = "analysis", Text = "The plan." }]);
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("#talk .item")));

        // In the list: the agent in its colour, and what it does. In the conversation: its bubble, at work.
        var listed = page.Find("a[href='/runs/run-works']");
        Assert.Contains("implementer", listed.ClassList);
        Assert.Equal(("Implementer:", "Implementer: Edit README.md"), (listed.QuerySelector(".state b")!.TextContent, listed.QuerySelector(".state")!.TextContent));
        var working = page.FindAll("#talk .item.agent").Last();
        Assert.Contains("implementer", working.ClassList);
        Assert.Contains("Edit README.md", working.QuerySelector(".step")!.TextContent);
        Assert.Empty(page.FindAll("#ended"));
    }

    [Fact]
    public void What_a_run_or_a_task_names_as_an_address_is_linked_only_where_it_is_one_of_the_web()
    {
        Assert.Equal("https://github.com/team/shop/pull/53", RunLines.Link("https://github.com/team/shop/pull/53"));
        Assert.Null(RunLines.Link("javascript:alert(1)"));
        Assert.Null(RunLines.Link("file:///etc/passwd"));
        Assert.Null(RunLines.Link(null));
        Assert.Equal("MR !7", RunLines.PullRequestName("https://gitlab.example.com/team/shop/-/merge_requests/7"));
        Assert.Equal("PR #53", RunLines.PullRequestName("https://github.com/team/shop/pull/53/"));
        Assert.Null(RunLines.PullRequestName(""));

        var now = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(["now", "5m", "2h", "3d"], new[] { 20, 5 * 60, 2 * 3600 + 5, 3 * 86400 + 5 }.Select(seconds => RunLines.Ago(now.AddSeconds(-seconds), now)));
        Assert.Equal(["42s", "7m 05s", "1h 12m"], new[] { 42, 425, 4320 }.Select(seconds => RunLines.Lasted(seconds)));
    }
}
