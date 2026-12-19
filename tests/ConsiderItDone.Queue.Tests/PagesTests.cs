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
        Assert.Equal("Implementation ×2 · writes the tests", page.Find("#group-working a[href='/runs/run-works'] .state").TextContent);
        Assert.Equal("Done · PR #53", page.Find("#group-done a[href='/runs/run-done'] .state").TextContent);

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
        Assert.Equal("1m 05s", page.Find(".stage.analyst .detail").TextContent);
        Assert.Contains("selected", page.Find("a[href='/runs/run-done']").ClassList);
        Assert.Contains("Fetching the conversation", page.Find("#chat-waits").TextContent);

        // The machine sends it: the page shows it without being asked, and what a text holds stays text.
        Runners.Chat(Alex, Alex.Id + "-connection", "run-done", 0,
        [
            new ChatEntry { Kind = ChatKind.Said, Agent = "implementer", Text = "I read `Greeting.cs`." },
            new ChatEntry { Kind = ChatKind.Said, Agent = "implementer", Text = "Now the tests." },
            new ChatEntry { Kind = ChatKind.Result, Agent = "implementer", Text = "Done: **trimmed**. <script>alert(1)</script>" },
            new ChatEntry { Kind = ChatKind.Decided, Text = "Approved the plan." },
            new ChatEntry { Kind = ChatKind.Note, Text = "Pushed the branch." },
        ]);
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("#talk")));

        Assert.Contains("2 notes while working", page.Find(".notes summary").TextContent);
        Assert.Equal("Greeting.cs", page.Find(".notes code").TextContent);
        var result = page.Find(".said.agent.implementer");
        Assert.Equal("trimmed", result.QuerySelector("strong")!.TextContent);
        Assert.Null(result.QuerySelector("script"));
        Assert.Contains("<script>alert(1)</script>", result.TextContent);
        Assert.Contains("Approved the plan.", page.Find(".said.you.decided").TextContent);
        Assert.Contains("Pushed the branch.", page.Find(".cid-note").TextContent);

        // A run of someone else, or one the machine does not have: not shown.
        using var kims = Pages(Kim);
        Assert.NotEmpty(kims.Render<RunPage>(parameters => parameters.Add(run => run.Id, "run-done")).FindAll("#no-run"));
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
