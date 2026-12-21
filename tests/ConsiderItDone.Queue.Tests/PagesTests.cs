using System.Collections;
using System.Text.Json;
using Bunit;
using ConsiderItDone.Core;
using ConsiderItDone.Queue.Components;
using ConsiderItDone.Queue.Components.Pages;
using CsCheck;
using Microsoft.AspNetCore.Components.Web;
using Shell = ConsiderItDone.Queue.Components.Shell;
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

    private Statistics Kept => _server.Services.GetRequiredService<Statistics>();

    /// <summary>A run that ended done some days ago, as the machine of its developer reported it.</summary>
    private void Ended(Person person, string id, int daysAgo, ReportedFigures figures) => Kept.Keep(person.Id, new RunReport
    {
        State = new RunState { Id = id, Status = RunStatus.Done, CreatedAt = DateTimeOffset.UtcNow.AddDays(-daysAgo) },
        Repository = "shop",
        Figures = figures,
    });

    [Fact]
    public void The_page_of_statistics_shows_what_the_runs_of_its_reader_came_to_for_the_span_and_the_view_they_pick()
    {
        Ended(Alex, "r1", 0, new ReportedFigures { ReviewRounds = 2, Minor = 9, Blocking = 1, FaultsTried = 10, FaultsNoticed = 6, RetestSteps = 3 });
        Ended(Alex, "r2", 3, new ReportedFigures { ReviewRounds = 1, Minor = 1, Corrections = 1, FaultsTried = 2, FaultsNoticed = 1 });
        Ended(Alex, "r3", 5, new ReportedFigures { ReviewRounds = 1, LeftOut = true });
        Ended(Alex, "r4", 40, new ReportedFigures { ReviewRounds = 4, Minor = 2 });
        Ended(Kim, "r5", 1, new ReportedFigures { ReviewRounds = 7, Blocking = 7 });
        using var pages = Pages(Alex);

        var page = pages.Render<StatisticsPage>();

        // Thirty days and the runs at first: three runs, one corrected, one left out of the share. Nothing of Kim.
        Assert.Equal(("true", "true"), (page.Find("#days-30").GetAttribute("aria-pressed"), page.Find("#view-runs").GetAttribute("aria-pressed")));
        Assert.Equal("3", page.Find("#big").TextContent);
        Assert.Contains("runs in 30 days", page.Find(".lead").TextContent);
        Assert.Equal(["No correction50% of ended runs", "Correctedafter their end", "Not told apartwritten to after their end"], page.FindAll(".rows dt").Select(row => row.TextContent));
        Assert.Equal(["1", "1", "1"], page.FindAll(".rows dd").Select(row => row.TextContent));
        Assert.Equal(["3", "1 of 2", "4", "11", "7 of 12", "3"], page.FindAll("#totals dd").Select(total => total.TextContent));
        Assert.Contains("Runs 3 in all, at most 1 a day", page.Find("#chart-runs svg").GetAttribute("aria-label"));
        Assert.Equal(["Noticed by the tests 7", "Not noticed at first 5", "Minor 10", "Blocking 1"], page.FindAll(".bars .legend li").Select(item => item.TextContent));

        // The findings, with a line for each kind.
        page.Find("#view-review").Click();
        Assert.Equal("11", page.Find("#big").TextContent);
        Assert.Equal(["Minor91% of findings", "Blocking9% of findings", "Review roundsabout 1.3 per run"], page.FindAll(".rows dt").Select(row => row.TextContent));
        Assert.Equal(["Minor", "Blocking"], page.FindAll("#chart-review figcaption .legend li").Select(item => item.TextContent));
        Assert.Equal(2, page.FindAll("#chart-review path.line").Count);

        // The faults, and what was left to a person.
        page.Find("#view-faults").Click();
        Assert.Equal("58%", page.Find("#big").TextContent);
        Assert.Contains("Retest stepsleft to a person, in 1 of 3 runs", page.FindAll(".rows dt").Select(row => row.TextContent));

        // Further back, the older run counts as well; a week holds what began in it.
        page.Find("#days-90").Click();
        Assert.Equal(["4", "2 of 3", "8", "13", "7 of 12", "3"], page.FindAll("#totals dd").Select(total => total.TextContent));
        page.Find("#days-7").Click();
        Assert.Equal("3", page.FindAll("#totals dd")[0].TextContent);
        Assert.Empty(page.FindAll("#no-figures"));
    }

    [Fact]
    public void The_page_of_statistics_says_so_where_no_run_ended_yet()
    {
        using var pages = Pages(Alex);

        var page = pages.Render<StatisticsPage>();

        Assert.Equal("0", page.Find("#big").TextContent);
        Assert.Contains("No run of yours ended done in these 30 days.", page.Find("#no-figures").TextContent);
        Assert.Equal(["0", "0 of 0", "0", "0", "0 of 0", "0"], page.FindAll("#totals dd").Select(total => total.TextContent));
        Assert.Contains("none of ended runs yet", page.Find(".rows dt").TextContent);
    }

    [Fact]
    public void The_start_page_greets_its_reader_and_shows_what_their_runs_came_to_this_week()
    {
        Ended(Alex, "r1", 0, new ReportedFigures { ReviewRounds = 2, Minor = 9, Blocking = 1, LinesAdded = 1284, LinesRemoved = 412 });
        Ended(Alex, "r2", 20, new ReportedFigures { ReviewRounds = 5, Minor = 30 });
        Runner(Alex, Shop);
        Runners.Run(Alex, Alex.Id + "-connection", Report("waiting", RunStatus.Waiting, "Add a greeting"));
        using var pages = Pages(Alex);

        var page = pages.Render<Home>();

        // The browser puts the time of day in place of "Hello" once the page is drawn.
        Assert.Equal($"Hello, {Alex.Name}", page.Find("#greeting").TextContent);
        page.WaitForAssertion(() => Assert.Contains(pages.JSInterop.Invocations, call => call.Identifier == "cid.greet"));
        Assert.StartsWith("One run is waiting for you. Here is what your agents did this week, and how well it held.", page.Find("#intro").TextContent);
        Assert.Equal("/statistics", page.Find("#intro a").GetAttribute("href"));
        Assert.Equal("1", page.Find("#week-runs").TextContent);
        Assert.Equal("+1,284 −412", page.Find("#week-lines").TextContent);
        Assert.Equal("1 of 1", page.Find("#week-held").TextContent);
        Assert.Equal("10", page.Find("#week-findings").TextContent);
        Assert.Equal(["this week", "lines this week", "100% of ended runs", "1 blocking, 9 minor, in 2 rounds"], page.FindAll("#week dd.sub").Select(sub => sub.TextContent));
        Assert.Equal("What should be done?", page.Find("h2.ask").TextContent);
    }

    private BunitContext Pages(Person person)
    {
        var pages = new BunitContext();
        pages.JSInterop.Mode = JSRuntimeMode.Loose;
        pages.Services.AddSingleton(Runners);
        pages.Services.AddSingleton(Store);
        pages.Services.AddSingleton(Kept);
        pages.Services.AddSingleton(_server.Services.GetRequiredService<TaskImages>());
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

    private void Run(Person person, string id, RunStatus status, string task, Action<RunReport>? more = null) =>
        Runners.Run(person, person.Id + "-connection", Report(id, status, task, more));

    private static RunReport Report(string id, RunStatus status, string task, Action<RunReport>? more = null)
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
        return report;
    }

    /// <summary>Two runs that need Alex, one at work and one that ended, as the list of runs is tested with.</summary>
    private void FourRuns()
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
    }

    private static readonly KeyboardEventArgs Escape = new() { Key = "Escape" };

    /// <summary>
    /// The buttons of the bar and of the list by what the page knows each as, read from a page as it was
    /// drawn first: a page drawn again no longer says it.
    /// </summary>
    private static Dictionary<string, string> Known(IRenderedComponent<Microsoft.AspNetCore.Components.IComponent> page) =>
        new[] { "runs-open", "runs-close", "bell", "me-open", "search-open" }.ToDictionary(id => page.Find("#" + id).GetAttribute("blazor:elementreference") is { Length: > 0 } known
            ? known
            : throw new InvalidOperationException($"The page was drawn again before #{id} was read."), id => id);

    /// <summary>What the page asks of the browser to give the focus back to a button, unless its user is elsewhere by then.</summary>
    private const string FocusBack = "cid.focusBack";

    /// <summary>
    /// The buttons the page put the focus on, and after the stroke those it gave the focus back to, each
    /// in the order it did, by their ids: "runs-close+runs-close / runs-open".
    /// </summary>
    private static string Focused(BunitContext pages, Dictionary<string, string> known)
    {
        string Buttons(Func<string, bool> asked) => string.Join('+', pages.JSInterop.Invocations.Where(call => asked(call.Identifier))
            .Select(call => known.GetValueOrDefault(((Microsoft.AspNetCore.Components.ElementReference)call.Arguments[0]!).Id, "field")));
        return $"{Buttons(asked => asked.EndsWith(".focus", StringComparison.Ordinal))} / {Buttons(asked => asked == FocusBack)}";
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

        Act(() => page.Find("#repository").Click());
        Act(() => Row(page, "repository", "web").Click());
        Assert.Equal("The repository the task is for: web", page.Find("#repository").GetAttribute("aria-label"));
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

    /// <summary>The row of an open choice that shows a name.</summary>
    private static AngleSharp.Dom.IElement Row(IRenderedComponent<Home> page, string choice, string name) =>
        page.FindAll($"#{choice}-list [role=option]").Single(row => row.QuerySelector(".name")!.TextContent == name);

    private static KeyboardEventArgs Key(string key) => new() { Key = key };

    /// <summary>The name of the row an open choice marks for the keyboard, as its button says it to a screen reader.</summary>
    private static string? Marked(IRenderedComponent<Home> page, string choice) =>
        page.Find("#" + choice).GetAttribute("aria-activedescendant") is { Length: > 0 } id ? page.Find("#" + id + " .name").TextContent : null;

    [Fact]
    public void Both_choices_of_the_start_open_a_popover_of_the_page_and_the_queue_shows_what_was_chosen()
    {
        Runner(Alex, Shop, Web, "https://gitlab.example.com/other/shop.git");
        Posted(Shop, "SHOP-1", "Add a greeting");
        Posted(Web, "WEB-1", "Offer pickup at a store");
        using var pages = Pages(Alex);
        var page = pages.Render<Home>();

        // No list of the operating system anywhere on the page.
        Assert.Empty(page.FindAll("select"));
        var button = page.Find("#repository");
        Assert.Equal(("BUTTON", "combobox", "listbox", "false", "repository-list", "The repository the task is for: shop", "shop"),
            (button.TagName, button.GetAttribute("role"), button.GetAttribute("aria-haspopup"), button.GetAttribute("aria-expanded"), button.GetAttribute("aria-controls"), button.GetAttribute("aria-label"), button.GetAttribute("title")));
        Assert.Empty(page.FindAll("[role=listbox]"));

        Act(() => page.Find("#repository").Click());

        // One row for each, with where it is cloned from, which tells two of one name apart; the chosen one is said as selected and has the check.
        Assert.Equal("true", page.Find("#repository").GetAttribute("aria-expanded"));
        Assert.Equal("The repository the task is for", page.Find("#repository-list").GetAttribute("aria-label"));
        Assert.Equal(["shop|github.com/team/shop", "web|github.com/team/web", "shop|gitlab.example.com/other/shop"],
            page.FindAll("#repository-list [role=option]").Select(row => $"{row.QuerySelector(".name")!.TextContent}|{row.QuerySelector("small")!.TextContent}"));
        Assert.Equal(["true", "false", "false"], page.FindAll("#repository-list [role=option]").Select(row => row.GetAttribute("aria-selected")));
        Assert.Equal([RunLines.Check, "", ""], page.FindAll("#repository-list .mark").Select(mark => mark.TextContent));
        // Three rows: no search field.
        Assert.Empty(page.FindAll("#repository-search"));

        // The queue's: "All my repositories" first, and what is chosen there is all the queue shows.
        Act(() => page.Find("#only").Click());
        Assert.Empty(page.FindAll("#repository-list"));
        Assert.Equal(["All my repositories", "shop", "web", "shop"], page.FindAll("#only-list [role=option] .name").Select(name => name.TextContent));
        Assert.Equal("Which repositories: All my repositories", page.Find("#only").GetAttribute("aria-label"));
        Act(() => Row(page, "only", "web").Click());
        Assert.Empty(page.FindAll("[role=listbox]"));
        Assert.Equal("Which repositories: web", page.Find("#only").GetAttribute("aria-label"));
        Assert.Equal("WEB-1", Assert.Single(page.FindAll(".task .key")).TextContent);

        Act(() => page.Find("#only").Click());
        Act(() => Row(page, "only", "All my repositories").Click());
        Assert.Equal(["SHOP-1", "WEB-1"], page.FindAll(".task .key").Select(key => key.TextContent));

        // A press beside it closes it without choosing, and so does a second press on its button.
        Act(() => page.Find("#only").Click());
        Act(() => page.Find("#queue-title").ParentElement!.QuerySelector(".veil")!.Click());
        Assert.Empty(page.FindAll("[role=listbox]"));
        Act(() => page.Find("#only").Click());
        Act(() => page.Find("#only").Click());
        Assert.Empty(page.FindAll("[role=listbox]"));
        Assert.Equal("Which repositories: All my repositories", page.Find("#only").GetAttribute("aria-label"));
    }

    [Fact]
    public void A_choice_is_opened_moved_through_and_made_by_the_keys_and_the_focus_stays_with_its_button()
    {
        Runner(Alex, Shop, Web, "https://github.com/team/warehouse.git", "https://github.com/team/api.git");
        using var pages = Pages(Alex);
        var page = pages.Render<Home>();
        var known = page.Find("#repository").GetAttribute("blazor:elementreference")!;
        string[] Focus() => [.. pages.JSInterop.Invocations.Where(call => call.Identifier.EndsWith(".focus", StringComparison.Ordinal))
            .Select(call => ((Microsoft.AspNetCore.Components.ElementReference)call.Arguments[0]!).Id == known ? "button" : "elsewhere")];

        // Arrow down opens it, with the mark on what is chosen.
        Act(() => page.Find("#repository").KeyDown(Key("ArrowDown")));
        Assert.Equal(("true", "shop"), (page.Find("#repository").GetAttribute("aria-expanded"), Marked(page, "repository")));

        // The arrows move and stop at the ends; Home and End go to the first and the last.
        Act(() => page.Find("#repository").KeyDown(Key("ArrowDown")));
        Assert.Equal("web", Marked(page, "repository"));
        Act(() => page.Find("#repository").KeyDown(Key("End")));
        Assert.Equal("api", Marked(page, "repository"));
        Act(() => page.Find("#repository").KeyDown(Key("ArrowDown")));
        Assert.Equal("api", Marked(page, "repository"));
        Act(() => page.Find("#repository").KeyDown(Key("Home")));
        Act(() => page.Find("#repository").KeyDown(Key("ArrowUp")));
        Assert.Equal("shop", Marked(page, "repository"));
        Assert.Contains("marked", page.Find("#repository-option-0").ClassList);

        // A letter goes to the next row that starts with it, round from the one below.
        Act(() => page.Find("#repository").KeyDown(Key("w")));
        Assert.Equal("web", Marked(page, "repository"));
        Act(() => page.Find("#repository").KeyDown(Key("W")));
        Assert.Equal("warehouse", Marked(page, "repository"));
        Act(() => page.Find("#repository").KeyDown(Key("w")));
        Assert.Equal("web", Marked(page, "repository"));
        Act(() => page.Find("#repository").KeyDown(Key("x")));
        Assert.Equal("web", Marked(page, "repository"));

        // Escape closes it without choosing, and the focus is on the button.
        Act(() => page.Find("#repository").KeyDown(Escape));
        Assert.Empty(page.FindAll("[role=listbox]"));
        Assert.Equal("The repository the task is for: shop", page.Find("#repository").GetAttribute("aria-label"));
        Assert.Equal(["button"], Focus());

        // Enter chooses what is marked and closes; the press of the button that the key makes as well does not open it again.
        Act(() => page.Find("#repository").KeyDown(Key("ArrowDown")));
        Act(() => page.Find("#repository").KeyDown(Key("End")));
        Act(() => page.Find("#repository").KeyDown(Key("Enter")));
        Act(() => page.Find("#repository").Click(new MouseEventArgs { Detail = 0 }));
        Assert.Empty(page.FindAll("[role=listbox]"));
        Assert.Equal("The repository the task is for: api", page.Find("#repository").GetAttribute("aria-label"));
        Assert.Equal(["button", "button"], Focus());

        // Enter and Space on the closed button press it, which opens it; Space chooses as Enter does.
        Act(() => page.Find("#repository").Click(new MouseEventArgs { Detail = 0 }));
        Assert.Equal(("true", "api"), (page.Find("#repository").GetAttribute("aria-expanded"), Marked(page, "repository")));
        Act(() => page.Find("#repository").KeyDown(Key("ArrowUp")));
        Act(() => page.Find("#repository").KeyDown(Key(" ")));
        Act(() => page.Find("#repository").Click(new MouseEventArgs { Detail = 0 }));
        Assert.Empty(page.FindAll("[role=listbox]"));
        Assert.Equal("The repository the task is for: warehouse", page.Find("#repository").GetAttribute("aria-label"));

        // The task goes where the keys chose.
        Act(() => page.Find("#task").Input("Count the pallets"));
        Act(() => page.Find("#send").Click());
        Assert.Equal(Remotes.Normal("https://github.com/team/warehouse.git"), Assert.Single(Store.List()).Repository);
    }

    [Fact]
    public void With_more_than_eight_repositories_a_search_field_narrows_the_rows_and_has_the_focus()
    {
        Runner(Alex, [.. Enumerable.Range(1, 9).Select(number => $"https://github.com/team/service-{number}.git")]);
        using var pages = Pages(Alex);
        var page = pages.Render<Home>();
        var button = page.Find("#repository").GetAttribute("blazor:elementreference")!;

        Act(() => page.Find("#repository").Click());

        var field = page.Find("#repository-search");
        Assert.Equal(("search", "Search: The repository the task is for", "repository-list"), (field.GetAttribute("type"), field.GetAttribute("aria-label"), field.GetAttribute("aria-controls")));
        var focused = pages.JSInterop.Invocations.Last(call => call.Identifier.EndsWith(".focus", StringComparison.Ordinal));
        Assert.NotEqual(button, ((Microsoft.AspNetCore.Components.ElementReference)focused.Arguments[0]!).Id);
        Assert.Equal(9, page.FindAll("#repository-list [role=option]").Count);

        // By name, and by where it is cloned from; capitals do not matter.
        Act(() => page.Find("#repository-search").Input("SERVICE-7"));
        Assert.Equal("service-7", Assert.Single(page.FindAll("#repository-list [role=option] .name")).TextContent);
        Assert.Equal("repository-option-6", page.Find("#repository-search").GetAttribute("aria-activedescendant"));
        Act(() => page.Find("#repository-search").Input("github.com/team"));
        Assert.Equal(9, page.FindAll("#repository-list [role=option]").Count);
        Act(() => page.Find("#repository-search").Input("nothing such"));
        Assert.Empty(page.FindAll("#repository-list [role=option]"));
        Assert.Equal("No repository matches.", page.Find("#repository-list .none").TextContent);

        // Enter with nothing found chooses nothing; with a row found it chooses it, and the focus goes back to the button.
        Act(() => page.Find("#repository-search").Input("service-4"));
        Act(() => page.Find("#repository-search").KeyDown(Key("Enter")));
        Assert.Empty(page.FindAll("[role=listbox]"));
        Assert.Equal("The repository the task is for: service-4", page.Find("#repository").GetAttribute("aria-label"));
        focused = pages.JSInterop.Invocations.Last(call => call.Identifier.EndsWith(".focus", StringComparison.Ordinal));
        Assert.Equal(button, ((Microsoft.AspNetCore.Components.ElementReference)focused.Arguments[0]!).Id);

        // The queue's choice has the field too.
        Act(() => page.Find("#only").Click());
        Assert.NotEmpty(page.FindAll("#only-search"));
    }

    [Fact]
    public void A_choice_and_the_panels_of_the_bar_are_open_one_at_a_time_and_rows_that_change_do_not_close_it()
    {
        Runner(Alex, Shop, Web);
        Run(Alex, "run-asks", RunStatus.Waiting, "Add a greeting");
        using var pages = Pages(Alex);
        var page = pages.Render<Home>();

        // The bell closes the choice, the choice closes the bell, and one choice the other.
        Act(() => page.Find("#repository").Click());
        Act(() => page.Find("#bell").Click());
        Assert.Empty(page.FindAll("[role=listbox]"));
        Assert.NotEmpty(page.FindAll("#notifications"));
        Act(() => page.Find("#only").Click());
        Assert.Empty(page.FindAll("#notifications"));
        Assert.NotEmpty(page.FindAll("#only-list"));
        Act(() => page.Find("#repository").Click());
        Assert.Empty(page.FindAll("#only-list"));
        Assert.Equal(2, page.FindAll("#repository-list [role=option]").Count);

        // A repository more on the machine: the rows follow, and the popover stays.
        Act(() => Runner(Alex, Shop, Web, "https://github.com/team/api.git"));
        page.WaitForAssertion(() => Assert.Equal(["shop", "web", "api"], page.FindAll("#repository-list [role=option] .name").Select(name => name.TextContent)));
        Assert.Equal("true", page.Find("#repository").GetAttribute("aria-expanded"));
    }

    [Fact]
    public void Without_a_repository_the_choice_says_so_and_cannot_be_pressed()
    {
        Runners.Connected(Alex, Alex.Id + "-connection");
        Runners.Hello(Alex, Alex.Id + "-connection", new RunnerHello { Machine = "alex-laptop", Version = "1.2.3" });
        using var pages = Pages(Alex);

        var button = pages.Render<Home>().Find("#repository");

        Assert.Equal(("No repository", "The repository the task is for: No repository", true), (button.QuerySelector(".name")!.TextContent, button.GetAttribute("aria-label"), button.HasAttribute("disabled")));
    }

    private static InputFileContent Picture(string name, byte[]? bytes = null) =>
        InputFileContent.CreateFromBinary(bytes ?? TaskImagesTests.Png(), name);

    [Fact]
    public void A_task_written_with_images_is_in_the_queue_with_them_and_its_card_counts_them()
    {
        Runner(Alex, Shop);
        using var pages = Pages(Alex);
        pages.JSInterop.Setup<string?[]?>("cid.previews", "images").SetResult(["blob:http://localhost/one", "javascript:alert(1)"]);
        var page = pages.Render<Home>();

        // The paperclip is a button with a name, and no longer switched off; the file field takes the four kinds, several at once.
        var clip = page.Find("#attach");
        Assert.Equal(("BUTTON", "Attach images", false), (clip.TagName, clip.GetAttribute("aria-label"), clip.HasAttribute("disabled")));
        Assert.DoesNotContain("cannot", clip.GetAttribute("title"));
        var field = page.Find("#images");
        Assert.Equal(("file", "image/png,image/jpeg,image/gif,image/webp", true), (field.GetAttribute("type"), field.GetAttribute("accept"), field.HasAttribute("multiple")));
        Assert.Equal("images", page.Find(".compose").GetAttribute("data-images"));
        Assert.Empty(page.FindAll("#attached"));

        page.FindComponent<Microsoft.AspNetCore.Components.Forms.InputFile>().UploadFiles(Picture("mockup.png", TaskImagesTests.Png(2048)), Picture("bug.png"));

        // Each shows with its name, its size and a button that removes it, before anything is sent.
        page.WaitForAssertion(() => Assert.Equal(2, page.FindAll("#attached li").Count));
        Assert.Equal("Attached images", page.Find("#attached").GetAttribute("aria-label"));
        Assert.Equal(["mockup.png|2 KB|Remove mockup.png", "bug.png|1 KB|Remove bug.png"],
            page.FindAll("#attached li").Select(item => $"{item.QuerySelector(".name")!.TextContent}|{item.QuerySelector(".size")!.TextContent}|{item.QuerySelector("button")!.GetAttribute("aria-label")}"));
        // The small picture comes from the browser's own address of the file, and from nothing else it says.
        Assert.Equal("blob:http://localhost/one", page.Find("#attached li:first-child img").GetAttribute("src"));
        Assert.Empty(page.FindAll("#attached li:last-child img"));
        Assert.Empty(Store.List());

        // One more, and one taken away again.
        page.FindComponent<Microsoft.AspNetCore.Components.Forms.InputFile>().UploadFiles(Picture("wrong.png"));
        page.WaitForAssertion(() => Assert.Equal(3, page.FindAll("#attached li").Count));
        Act(() => page.Find("button[aria-label='Remove wrong.png']").Click());
        Assert.Equal(["mockup.png", "bug.png"], page.FindAll("#attached .name").Select(name => name.TextContent));

        Act(() => page.Find("#task").Input("Add a greeting"));
        Act(() => page.Find("#send").Click());

        var task = Assert.Single(Store.List());
        Assert.Equal(["mockup.png:2048", "bug.png:64"], task.Images.Select(image => $"{image.Name}:{image.Size}"));
        Assert.Equal((QueueTaskStatus.Assigned, Alex.Id), (task.Status, task.Person));
        Assert.Equal(["bug.png", "mockup.png"], Directory.GetFiles(Store.ImagesFolder(task.Id)).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(TaskImagesTests.Png(2048), File.ReadAllBytes(Path.Combine(Store.ImagesFolder(task.Id), "mockup.png")));
        // The field is empty again, and the card of the task has a paperclip with their number.
        Assert.Empty(page.FindAll("#attached"));
        page.WaitForAssertion(() => Assert.EndsWith("Images: 2", page.Find($"#task-{task.Id} .meta .images").TextContent));
        Assert.Equal("2 images", page.Find($"#task-{task.Id} .meta .images").GetAttribute("title"));

        // The next task has none.
        Act(() => page.Find("#task").Input("Say hello"));
        Act(() => page.Find("#send").Click());
        Assert.Empty(Store.List()[1].Images);
    }

    [Fact]
    public void What_is_not_an_image_too_large_or_one_too_many_is_refused_with_a_sentence_that_is_told()
    {
        Runner(Alex, Shop);
        using var pages = Pages(Alex);
        var page = pages.Render<Home>();
        var field = page.FindComponent<Microsoft.AspNetCore.Components.Forms.InputFile>();

        field.UploadFiles(Picture("photo.bmp"), Picture("x.png", System.Text.Encoding.UTF8.GetBytes("only text")), Picture("good.png"));

        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("#refused")));
        Assert.Equal("alert", page.Find("#refused").GetAttribute("role"));
        Assert.Equal("'photo.bmp' is not an image the agents can look at: PNG, JPEG, GIF or WebP. 'x.png' is not an image the agents can look at: PNG, JPEG, GIF or WebP.", page.Find("#refused").TextContent);
        Assert.Equal("good.png", Assert.Single(page.FindAll("#attached .name")).TextContent);

        // Over 10 MB.
        field.UploadFiles(Picture("large.png", TaskImagesTests.Png((int)TaskImages.Largest + 1)));
        page.WaitForAssertion(() => Assert.Equal("'large.png' is larger than 10 MB.", page.Find("#refused").TextContent));

        // Ten are taken; the eleventh is not, and what was said goes with the next that is taken.
        field.UploadFiles([.. Enumerable.Range(2, 10).Select(number => Picture($"more-{number}.png"))]);
        page.WaitForAssertion(() => Assert.Equal("At most 10 images can be attached.", page.Find("#refused").TextContent));
        Assert.Equal(10, page.FindAll("#attached li").Count);
        Act(() => page.Find("button[aria-label='Remove good.png']").Click());
        Assert.Empty(page.FindAll("#refused"));
        Assert.Equal(9, page.FindAll("#attached li").Count);
    }

    /// <summary>The title the page told the browser to show in the tab last.</summary>
    private static string? Tab(BunitContext pages) =>
        pages.JSInterop.Invocations.Where(call => call.Identifier == "cid.title").Select(call => (string?)call.Arguments[0]).LastOrDefault();

    /// <summary>The notifications the page asked the browser to show: id, title, text and where a click leads.</summary>
    private static List<(string Id, string Title, string Text, string Address)> Told(BunitContext pages) =>
        [.. pages.JSInterop.Invocations.Where(call => call.Identifier == "cid.notify.tell")
            .Select(call => ((string)call.Arguments[0]!, (string)call.Arguments[1]!, (string)call.Arguments[2]!, (string)call.Arguments[3]!))];

    [Fact]
    public void The_title_of_the_tab_starts_with_the_number_of_runs_that_need_one_as_the_bell_has_it()
    {
        Runner(Alex, Shop);
        Run(Alex, "run-works", RunStatus.Running, "Pay by invoice");
        using var pages = Pages(Alex);
        var page = pages.Render<Home>();
        page.WaitForAssertion(() => Assert.Equal("cid", Tab(pages)));

        Act(() => Run(Alex, "run-asks", RunStatus.Waiting, "Add a greeting"));
        page.WaitForAssertion(() => Assert.Equal("(1) cid", Tab(pages)));
        Assert.Equal("1", page.Find("#bell .badge").TextContent);
        Act(() => Run(Alex, "run-works", RunStatus.Waiting, "Pay by invoice"));
        page.WaitForAssertion(() => Assert.Equal("(2) cid", Tab(pages)));

        // Answered, they count no longer; with none the title has no brackets.
        Act(() => Run(Alex, "run-asks", RunStatus.Running, "Add a greeting"));
        page.WaitForAssertion(() => Assert.Equal("(1) cid", Tab(pages)));
        Act(() => Run(Alex, "run-works", RunStatus.Done, "Pay by invoice"));
        page.WaitForAssertion(() => Assert.Equal("cid", Tab(pages)));

        // A run's page: the number stands before the run's title.
        Act(() => Run(Alex, "run-asks", RunStatus.Waiting, "Add a greeting"));
        using var others = Pages(Alex);
        var run = others.Render<RunPage>(parameters => parameters.Add(shown => shown.Id, "run-asks"));
        run.WaitForAssertion(() => Assert.Equal("(1) Add a greeting · cid", Tab(others)));

        // Over 99 it says so, as the bell does.
        using var many = new BunitContext();
        many.JSInterop.Mode = JSRuntimeMode.Loose;
        var view = new RunnerView(true, "alex-laptop", "1.2.3", [], [.. Enumerable.Range(0, 100).Select(number => Report($"run-{number}", RunStatus.Waiting, $"Task {number}"))]);
        var frame = many.Render<Shell>(parameters => parameters.Add(shell => shell.Me, Alex).Add(shell => shell.View, view).Add(shell => shell.Title, "Statistics · cid"));
        frame.WaitForAssertion(() => Assert.Equal("(99+) Statistics · cid", Tab(many)));
    }

    [Fact]
    public void A_run_that_comes_to_need_one_gives_one_notification_while_nobody_looks_and_what_waited_already_gives_none()
    {
        Runner(Alex, Shop);
        Run(Alex, "run-old", RunStatus.Waiting, "Add a greeting");
        using var pages = Pages(Alex);
        pages.JSInterop.Setup<bool>("cid.notify.wanted").SetResult(true);
        pages.JSInterop.Setup<bool>("cid.notify.away").SetResult(true);
        var page = pages.Render<Home>();
        page.WaitForAssertion(() => Assert.Equal("(1) cid", Tab(pages)));

        // What waited when the page was opened is no news: the number in the title tells of it.
        Assert.Empty(Told(pages));

        var asks = Report("run-new", RunStatus.Waiting, "Pay by invoice", report => report.State.Queue = new QueueLink { Key = "SHOP-2" });
        Act(() => Runners.Run(Alex, Alex.Id + "-connection", asks));

        // One notification: the run's key and title, what it needs in the words of the list, and its id as tag.
        page.WaitForAssertion(() => Assert.Single(Told(pages)));
        var told = Told(pages)[0];
        Assert.Equal(("run-new", "SHOP-2 Pay by invoice", "/runs/run-new"), (told.Id, told.Title, told.Address));
        Assert.Equal(RunLines.Line(asks), told.Text);
        Assert.NotEmpty(told.Text);

        // Drawn again for something else: not told again.
        Act(() => Run(Alex, "run-other", RunStatus.Running, "Trim empty lines"));
        page.WaitForAssertion(() => Assert.NotEmpty(page.FindAll("a[href='/runs/run-other']")));
        Assert.Single(Told(pages));

        // It leaves what needs one and comes back later: news again.
        Act(() => Run(Alex, "run-new", RunStatus.Running, "Pay by invoice"));
        page.WaitForAssertion(() => Assert.Equal("(1) cid", Tab(pages)));
        Act(() => Run(Alex, "run-new", RunStatus.Waiting, "Pay by invoice"));
        page.WaitForAssertion(() => Assert.Equal(2, Told(pages).Count));
        Assert.Equal(["run-new", "run-new"], Told(pages).Select(note => note.Id));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void No_notification_comes_with_the_switch_off_or_while_the_page_is_looked_at(bool wanted, bool away)
    {
        Runner(Alex, Shop);
        using var pages = Pages(Alex);
        pages.JSInterop.Setup<bool>("cid.notify.wanted").SetResult(wanted);
        pages.JSInterop.Setup<bool>("cid.notify.away").SetResult(away);
        var page = pages.Render<Home>();
        page.WaitForAssertion(() => Assert.Equal("cid", Tab(pages)));

        Act(() => Run(Alex, "run-new", RunStatus.Waiting, "Pay by invoice"));

        // The title follows all the same.
        page.WaitForAssertion(() => Assert.Equal("(1) cid", Tab(pages)));
        Assert.Empty(Told(pages));
        // Who does not want them is not even asked whether they look.
        Assert.Equal(wanted ? 1 : 0, pages.JSInterop.Invocations.Count(call => call.Identifier == "cid.notify.away"));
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

        Act(() => page.Find("#search-open").Click());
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

    [Fact]
    public void The_bell_counts_and_names_what_needs_one_and_opens_Notifications_with_those_runs()
    {
        FourRuns();
        using var pages = Pages(Alex);
        var page = pages.Render<Home>();

        // Closed: the count as a number and in the name, and nothing of the popover in the page.
        var bell = page.Find("#bell");
        Assert.Equal("BUTTON", bell.TagName);
        Assert.Equal(("Notifications: 2 runs need you", "false", null), (bell.GetAttribute("aria-label"), bell.GetAttribute("aria-expanded"), bell.GetAttribute("aria-controls")));
        Assert.Equal(("2", "true"), (page.Find("#bell .badge").TextContent, page.Find("#bell .badge").GetAttribute("aria-hidden")));
        Assert.Equal("true", page.Find("#bell svg").GetAttribute("aria-hidden"));
        Assert.Empty(page.FindAll("#notifications"));
        Assert.Empty(page.FindAll(".backdrop"));

        Act(() => page.Find("#bell").Click());

        Assert.Equal(("true", "notifications"), (page.Find("#bell").GetAttribute("aria-expanded"), page.Find("#bell").GetAttribute("aria-controls")));
        var notifications = page.Find("#notifications");
        Assert.Equal("Notifications", notifications.QuerySelector("h2")!.TextContent);
        Assert.Equal("notifications-title", notifications.GetAttribute("aria-labelledby"));
        // Its content follows its button, so Tab goes from the bell into it.
        Assert.Equal("notifications", page.Find("#bell").NextElementSibling!.Id);
        // Each run that needs one, in the order of the list, and no other.
        Assert.Equal(page.FindAll("#group-needsyou .run").Select(run => run.GetAttribute("href")), notifications.QuerySelectorAll(".run").Select(run => run.GetAttribute("href")));
        Assert.Equal(["/runs/run-asks", "/runs/run-terminal"], notifications.QuerySelectorAll(".run").Select(run => run.GetAttribute("href")).Order());
        var asks = notifications.QuerySelector("a[href='/runs/run-asks']")!;
        Assert.Equal(("SHOP-1", "Add a greeting", "Implementer: Question for you"),
            (asks.QuerySelector(".key")!.TextContent, asks.QuerySelector(".title")!.TextContent, asks.QuerySelector(".state")!.TextContent));
        Assert.Contains("needs", asks.ClassList);
        Assert.Contains("Interrupted", notifications.QuerySelector("a[href='/runs/run-terminal'] .state")!.TextContent);
        Assert.Empty(page.FindAll("#no-notifications"));

        // The search of the list does not hide what needs one from the bell.
        Act(() => page.Find("#search-open").Click());
        Act(() => page.Find(".search input").Input("invoice"));
        Assert.Equal("2", page.Find("#bell .badge").TextContent);
        Assert.Equal(2, page.FindAll("#notifications .run").Count);

        // One run is said as one.
        Run(Alex, "run-terminal", RunStatus.Done, "Stopped half way");
        page.WaitForAssertion(() => Assert.Equal("Notifications: 1 run needs you", page.Find("#bell").GetAttribute("aria-label")));
        Assert.Equal("1", page.Find("#bell .badge").TextContent);
        // It is listed, and nothing says that nothing needs one.
        Assert.Equal("/runs/run-asks", Assert.Single(page.FindAll("#notifications .run")).GetAttribute("href"));
        Assert.Empty(page.FindAll("#no-notifications"));
    }

    [Fact]
    public void With_nothing_that_needs_one_the_bell_has_no_number_and_Notifications_says_so()
    {
        Runner(Alex, Shop);
        Run(Alex, "run-done", RunStatus.Done, "Trim empty lines");
        using var pages = Pages(Alex);
        var page = pages.Render<Home>();

        Assert.Equal("Notifications: nothing needs you", page.Find("#bell").GetAttribute("aria-label"));
        Assert.Empty(page.FindAll(".badge"));

        Act(() => page.Find("#bell").Click());

        Assert.Equal("Nothing needs you.", page.Find("#notifications #no-notifications").TextContent);
        Assert.Empty(page.FindAll("#notifications .run"));
    }

    [Fact]
    public void The_button_for_the_list_opens_it_as_a_panel_and_the_focus_goes_into_it_and_back()
    {
        FourRuns();
        using var pages = Pages(Alex);
        var page = pages.Render<Home>();
        var known = Known(page);

        var opener = page.Find("#runs-open");
        Assert.Equal("BUTTON", opener.TagName);
        Assert.Equal(("Your runs", "false", "side"), (opener.GetAttribute("aria-label"), opener.GetAttribute("aria-expanded"), opener.GetAttribute("aria-controls")));
        Assert.Equal("true", page.Find("#runs-open svg").GetAttribute("aria-hidden"));
        Assert.DoesNotContain("listing", page.Find(".shell").ClassList);
        // The bar comes first in the page, then the list, then the page itself: Tab goes that way.
        Assert.Equal(["topbar", "side", "page"], page.Find(".shell").Children.Select(child => child.ClassName));

        Act(() => page.Find("#runs-open").Click());

        // The list with its search and its groups, and a button that closes it, which has the focus.
        Assert.Contains("listing", page.Find(".shell").ClassList);
        Assert.Equal("true", page.Find("#runs-open").GetAttribute("aria-expanded"));
        Assert.Equal("Search runs", page.Find("#side #search-open").GetAttribute("aria-label"));
        Assert.Equal(["group-needsyou", "group-working", "group-done"], page.FindAll("#side .group").Select(group => group.Id));
        Assert.Equal(("BUTTON", "Close the list of runs"), (page.Find("#side #runs-close").TagName, page.Find("#runs-close").GetAttribute("aria-label")));
        Assert.Equal("runs-close / ", Focused(pages, known));

        // Escape in the panel: closed, and the focus is back on its button.
        Act(() => page.Find(".side .top").KeyDown(Escape));
        Assert.DoesNotContain("listing", page.Find(".shell").ClassList);
        Assert.Equal("false", page.Find("#runs-open").GetAttribute("aria-expanded"));
        Assert.Empty(page.FindAll(".backdrop"));
        Assert.Equal("runs-close / runs-open", Focused(pages, known));

        // Escape on a run of the list closes it too; another key does not.
        Act(() => page.Find("#runs-open").Click());
        Act(() => page.Find("#side a[href='/runs/run-works']").KeyDown(new KeyboardEventArgs { Key = "ArrowDown" }));
        Assert.Contains("listing", page.Find(".shell").ClassList);
        Act(() => page.Find("#side a[href='/runs/run-works']").KeyDown(Escape));
        Assert.DoesNotContain("listing", page.Find(".shell").ClassList);
        Assert.Equal("runs-close+runs-close / runs-open+runs-open", Focused(pages, known));

        // A tap beside it.
        Act(() => page.Find("#runs-open").Click());
        Act(() => page.Find(".backdrop").Click());
        Assert.DoesNotContain("listing", page.Find(".shell").ClassList);
        Assert.Equal("runs-close+runs-close+runs-close / runs-open+runs-open+runs-open", Focused(pages, known));

        // Its close button.
        Act(() => page.Find("#runs-open").Click());
        Act(() => page.Find("#runs-close").Click());
        Assert.DoesNotContain("listing", page.Find(".shell").ClassList);
        Assert.Equal("runs-close+runs-close+runs-close+runs-close / runs-open+runs-open+runs-open+runs-open", Focused(pages, known));

        // A run picked in it: closed, and the focus is left to the page that comes.
        Act(() => page.Find("#runs-open").Click());
        Act(() => page.Find("#side a[href='/runs/run-works']").Click());
        Assert.DoesNotContain("listing", page.Find(".shell").ClassList);
        Assert.Equal("false", page.Find("#runs-open").GetAttribute("aria-expanded"));
        Assert.Equal("runs-close+runs-close+runs-close+runs-close+runs-close / runs-open+runs-open+runs-open+runs-open", Focused(pages, known));

        // Escape in the search of the list ends the search and goes back to the magnifier; a further Escape closes the list.
        Act(() => page.Find("#runs-open").Click());
        Act(() => page.Find("#search-open").Click());
        Act(() => page.Find("#side .search input").Input("invoice"));
        Act(() => page.Find("#side .search input").KeyDown(Escape));
        Assert.Contains("listing", page.Find(".shell").ClassList);
        Assert.Empty(page.FindAll("#side .search"));
        Assert.Equal(4, page.FindAll("#side .run").Count);
        Act(() => page.Find("#search-open").KeyDown(Escape));
        Assert.DoesNotContain("listing", page.Find(".shell").ClassList);
        Assert.Equal("runs-close+runs-close+runs-close+runs-close+runs-close+runs-close+field+search-open / runs-open+runs-open+runs-open+runs-open+runs-open", Focused(pages, known));

        // Its own button pressed again closes it; the focus is on that button already, and is sent nowhere.
        Act(() => page.Find("#runs-open").Click());
        Act(() => page.Find("#runs-open").Click());
        Assert.DoesNotContain("listing", page.Find(".shell").ClassList);
        Assert.Equal("runs-close+runs-close+runs-close+runs-close+runs-close+runs-close+field+search-open+runs-close / runs-open+runs-open+runs-open+runs-open+runs-open", Focused(pages, known));
    }

    [Fact]
    public void Ones_initials_open_a_menu_with_ones_name_the_state_of_ones_machine_in_words_and_the_way_to_it()
    {
        Runner(Alex, Shop);
        using var pages = Pages(Alex);
        var page = pages.Render<Home>();

        var opener = page.Find("#me-open");
        Assert.Equal("BUTTON", opener.TagName);
        Assert.Equal(("Alex Example: your machine and signing out", "false", null), (opener.GetAttribute("aria-label"), opener.GetAttribute("aria-expanded"), opener.GetAttribute("aria-controls")));
        Assert.All(opener.Children, picture => Assert.Equal("true", picture.GetAttribute("aria-hidden")));
        Assert.Equal(["dot", "on"], page.Find("#me-open .dot").ClassList);
        Assert.Empty(page.FindAll("#me-menu"));

        Act(() => page.Find("#me-open").Click());

        Assert.Equal(("true", "me-menu"), (page.Find("#me-open").GetAttribute("aria-expanded"), page.Find("#me-open").GetAttribute("aria-controls")));
        Assert.Equal("me-menu", page.Find("#me-open").NextElementSibling!.Id);
        Assert.Equal("Alex Example, admin", page.Find("#me-name").TextContent);
        // In words, and not only by the colour of the dot beside them.
        Assert.Equal("alex-laptop is connected", page.Find("#me-machine-state").TextContent);
        Assert.Equal("true", page.Find("#me-menu .machine .dot").GetAttribute("aria-hidden"));
        Assert.Equal(("/machine", "Your machine and signing out"), (page.Find("#me-machine").GetAttribute("href"), page.Find("#me-machine").TextContent));

        // Kim has no machine connected.
        using var kims = Pages(Kim);
        var kim = kims.Render<Home>();
        Assert.Equal(["dot", "off"], kim.Find("#me-open .dot").ClassList);
        Act(() => kim.Find("#me-open").Click());
        Assert.Equal("Kim Example", kim.Find("#me-name").TextContent);
        Assert.Equal(["dot", "off"], kim.Find("#me-menu .dot").ClassList);
        Assert.Equal("Your machine is not connected: cid login, then cid runner", kim.Find("#me-machine-state").TextContent);
    }

    [Fact]
    public void Only_one_panel_is_open_at_a_time_and_Escape_or_picking_a_run_closes_it()
    {
        FourRuns();
        using var pages = Pages(Alex);
        var page = pages.Render<RunPage>(parameters => parameters.Add(run => run.Id, "run-done"));
        var known = Known(page);

        // Another button of the bar: only its panel is open.
        Act(() => page.Find("#bell").Click());
        Act(() => page.Find("#me-open").Click());
        Assert.Empty(page.FindAll("#notifications"));
        Assert.NotEmpty(page.FindAll("#me-menu"));
        Assert.Equal(("false", "true"), (page.Find("#bell").GetAttribute("aria-expanded"), page.Find("#me-open").GetAttribute("aria-expanded")));
        Act(() => page.Find("#runs-open").Click());
        Assert.Empty(page.FindAll("#me-menu"));
        Assert.Contains("listing", page.Find(".shell").ClassList);
        Act(() => page.Find("#bell").Click());
        Assert.DoesNotContain("listing", page.Find(".shell").ClassList);
        Assert.NotEmpty(page.FindAll("#notifications"));
        // A popover takes no focus: it follows its button. Only the list did, when it opened.
        Assert.Equal("runs-close / ", Focused(pages, known));

        // Escape on a button of the bar, or in its popover: closed, collapsed, and the focus is on the button.
        Act(() => page.Find("#notifications a").KeyDown(Escape));
        Assert.Empty(page.FindAll("#notifications"));
        Assert.Equal(("false", null), (page.Find("#bell").GetAttribute("aria-expanded"), page.Find("#bell").GetAttribute("aria-controls")));
        Assert.Equal("runs-close / bell", Focused(pages, known));

        Act(() => page.Find("#me-open").Click());
        Act(() => page.Find("#me-open").KeyDown(Escape));
        Assert.Empty(page.FindAll("#me-menu"));
        Assert.Equal("false", page.Find("#me-open").GetAttribute("aria-expanded"));
        Assert.Equal("runs-close / bell+me-open", Focused(pages, known));

        // A tap beside a popover.
        Act(() => page.Find("#me-open").Click());
        Act(() => page.Find(".backdrop").Click());
        Assert.Empty(page.FindAll("#me-menu"));
        Assert.Equal("runs-close / bell+me-open+me-open", Focused(pages, known));

        // A run picked in Notifications.
        Act(() => page.Find("#bell").Click());
        Act(() => page.Find("#notifications a[href='/runs/run-asks']").Click());
        Assert.Empty(page.FindAll("#notifications"));
        Assert.Empty(page.FindAll(".backdrop"));
        Assert.Equal("runs-close / bell+me-open+me-open", Focused(pages, known));

        // The page of another run keeps the frame: what was open is closed with it, and stays open while the same run is drawn anew.
        Act(() => page.Find("#bell").Click());
        Run(Alex, "run-works", RunStatus.Running, "Pay by invoice", report => report.State.Stages[1].Detail = "reads on");
        page.WaitForAssertion(() => Assert.Contains("reads on", page.Find("#side a[href='/runs/run-works'] .state").TextContent));
        Assert.NotEmpty(page.FindAll("#notifications"));
        page.Render(parameters => parameters.Add(run => run.Id, "run-terminal"));
        Assert.Empty(page.FindAll("#notifications"));
        Assert.Contains("selected", page.Find("#side a[href='/runs/run-terminal']").ClassList);

        // In Notifications the run the page shows is marked as it is in the list, and no other.
        Act(() => page.Find("#bell").Click());
        var shown = page.Find("#notifications a[href='/runs/run-terminal']");
        Assert.Contains("selected", shown.ClassList);
        Assert.Equal("page", shown.GetAttribute("aria-current"));
        Assert.DoesNotContain("selected", page.Find("#notifications a[href='/runs/run-asks']").ClassList);
        Assert.Null(page.Find("#notifications a[href='/runs/run-asks']").GetAttribute("aria-current"));
    }

    private enum Press { Runs, Bell, Me, Escape, Beside, Pick }

    [Fact]
    public void Whatever_is_pressed_in_whatever_order_at_most_one_panel_is_open_and_each_button_says_whether_its_own_is()
    {
        FourRuns();
        // Only the presses draw this page: an element missing after one is a fault, and each sample CsCheck
        // tries for the smallest that fails finds it in the time Act took before, not after a minute.
        var briefly = TimeSpan.FromSeconds(2);
        Gen.Enum<Press>().Array[1, 16].Sample(presses =>
        {
            using var pages = Pages(Alex);
            var page = pages.Render<Home>();
            var open = "";
            foreach (var press in presses)
            {
                switch (press)
                {
                    case Press.Runs:
                        Act(() => page.Find("#runs-open").Click(), briefly);
                        open = open == "runs" ? "" : "runs";
                        break;
                    case Press.Bell:
                        Act(() => page.Find("#bell").Click(), briefly);
                        open = open == "bell" ? "" : "bell";
                        break;
                    case Press.Me:
                        Act(() => page.Find("#me-open").Click(), briefly);
                        open = open == "me" ? "" : "me";
                        break;
                    case Press.Escape:
                        Act(() => page.Find(open == "runs" ? "#runs-close" : "#bell").KeyDown(Escape), briefly);
                        open = "";
                        break;
                    // Beside a panel there is something to tap only while one is open.
                    case Press.Beside when open.Length > 0:
                        Act(() => page.Find(".backdrop").Click(), briefly);
                        open = "";
                        break;
                    case Press.Pick when open is "runs" or "bell":
                        Act(() => page.Find(open == "runs" ? "#side .run" : "#notifications .run").Click(), briefly);
                        open = "";
                        break;
                }

                Assert.Equal(
                    (open == "runs" ? "true" : "false", open == "bell" ? "true" : "false", open == "me" ? "true" : "false"),
                    (page.Find("#runs-open").GetAttribute("aria-expanded"), page.Find("#bell").GetAttribute("aria-expanded"), page.Find("#me-open").GetAttribute("aria-expanded")));
                Assert.Equal(
                    (open == "runs", open == "bell" ? 1 : 0, open == "me" ? 1 : 0, open.Length > 0 ? 1 : 0),
                    (page.Find(".shell").ClassList.Contains("listing"), page.FindAll("#notifications").Count, page.FindAll("#me-menu").Count, page.FindAll(".backdrop").Count));
            }
        }, iter: 60, print: presses => string.Join(", ", presses));
    }

    [Fact]
    public void The_bell_shows_the_number_up_to_99_and_says_99_and_more_beyond()
    {
        using var pages = new BunitContext();
        pages.JSInterop.Mode = JSRuntimeMode.Loose;
        string Badge(int waiting) => pages
            .Render<Shell>(parameters => parameters.Add(shell => shell.Me, Alex).Add(shell => shell.View, new RunnerView(true, "alex-laptop", "1.2.3", [],
                [.. Enumerable.Range(0, waiting).Select(number => Report($"run-{number}", RunStatus.Waiting, $"Task {number}"))])))
            .Find("#bell .badge").TextContent;

        Assert.Equal(["1", "99", "99+"], new[] { 1, 99, 100 }.Select(Badge));
    }

    /// <summary>The runs of a machine, counting how many of them a drawing of the frame reads.</summary>
    private sealed class CountedRuns(IReadOnlyList<RunReport> runs) : IReadOnlyList<RunReport>
    {
        public int Read { get; private set; }

        public int Count => runs.Count;

        public RunReport this[int index]
        {
            get
            {
                Read++;
                return runs[index];
            }
        }

        public IEnumerator<RunReport> GetEnumerator()
        {
            foreach (var run in runs)
            {
                Read++;
                yield return run;
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    /// <summary>A frame with one run that waits, two at work and twelve that ended.</summary>
    private static RunnerView Listed() => new(true, "alex-laptop", "1.2.3", [],
    [
        Report("asks", RunStatus.Waiting, "Add a greeting"),
        Report("works-1", RunStatus.Running, "Pay by invoice"),
        Report("works-2", RunStatus.Running, "Offer pickup at a store"),
        .. Enumerable.Range(0, 12).Select(number => Report($"done-{number}", RunStatus.Done, $"Trim line {number}")),
    ]);

    [Fact]
    public void The_heading_of_Done_folds_its_rows_away_and_keeps_its_count_and_what_needs_one_cannot_be_folded()
    {
        using var pages = new BunitContext();
        pages.JSInterop.Mode = JSRuntimeMode.Loose;
        var frame = pages.Render<Shell>(parameters => parameters.Add(shell => shell.Me, Alex).Add(shell => shell.View, Listed()));
        var done = frame.Find("#fold-done");
        Assert.Equal(("true", "rows-done", "Done, 12 runs"), (done.GetAttribute("aria-expanded"), done.GetAttribute("aria-controls"), done.GetAttribute("aria-label")));
        Assert.Equal(8, frame.FindAll("#rows-done .run").Count);
        Assert.Equal("Show all 12", frame.Find("#rows-done .more").TextContent);

        frame.Find("#fold-done").Click();

        // Its rows and "Show all" are gone, its heading and its count stay; the other groups are as they were.
        Assert.Equal("false", frame.Find("#fold-done").GetAttribute("aria-expanded"));
        Assert.Empty(frame.FindAll("#group-done .run"));
        Assert.Empty(frame.FindAll("#group-done .more"));
        Assert.True(frame.Find("#rows-done").HasAttribute("hidden"));
        Assert.Equal("12", frame.Find("#group-done .count").TextContent);
        Assert.Equal(2, frame.FindAll("#group-working .run").Count);
        // The browser is told, so that it holds on the next page.
        Assert.Equal("done", pages.JSInterop.Invocations.Last(call => call.Identifier == "cid.keepGroups").Arguments[0]);

        frame.Find("#fold-working").Click();
        Assert.Empty(frame.FindAll("#group-working .run"));
        Assert.Equal("working,done", pages.JSInterop.Invocations.Last(call => call.Identifier == "cid.keepGroups").Arguments[0]);

        frame.Find("#fold-done").Click();
        Assert.Equal("true", frame.Find("#fold-done").GetAttribute("aria-expanded"));
        Assert.Equal(8, frame.FindAll("#rows-done .run").Count);
        Assert.False(frame.Find("#rows-done").HasAttribute("hidden"));

        // What waits for its user is never hidden: its heading is no button.
        Assert.Empty(frame.FindAll("#group-needsyou button"));
        Assert.Single(frame.FindAll("#group-needsyou .run"));
        Assert.Equal("Working, 2 runs", frame.Find("#fold-working").GetAttribute("aria-label"));
    }

    [Fact]
    public void A_search_shows_what_it_finds_in_a_folded_group_and_the_group_is_folded_again_once_the_field_is_empty()
    {
        using var pages = new BunitContext();
        pages.JSInterop.Mode = JSRuntimeMode.Loose;
        var frame = pages.Render<Shell>(parameters => parameters.Add(shell => shell.Me, Alex).Add(shell => shell.View, Listed()));
        frame.Find("#fold-done").Click();
        Assert.Empty(frame.FindAll("#group-done .run"));

        frame.Find("#search-open").Click();
        frame.Find(".search input").Input("line 7");

        Assert.Equal("Trim line 7", Assert.Single(frame.FindAll("#group-done .run .title")).TextContent);
        Assert.Equal(("true", "Done, 1 run"), (frame.Find("#fold-done").GetAttribute("aria-expanded"), frame.Find("#fold-done").GetAttribute("aria-label")));

        frame.Find(".search input").Input("");

        Assert.Empty(frame.FindAll("#group-done .run"));
        Assert.Equal(("false", "12"), (frame.Find("#fold-done").GetAttribute("aria-expanded"), frame.Find("#group-done .count").TextContent));
    }

    [Fact]
    public void What_the_browser_kept_as_folded_is_folded_when_the_frame_is_drawn_anew()
    {
        using var pages = new BunitContext();
        pages.JSInterop.Mode = JSRuntimeMode.Loose;
        // A note that names what cannot be folded, or something else, folds nothing more.
        pages.JSInterop.Setup<string?>("cid.groups").SetResult("done, needsyou, 7, elsewhere");

        var frame = pages.Render<Shell>(parameters => parameters.Add(shell => shell.Me, Alex).Add(shell => shell.View, Listed()).Add(shell => shell.Selected, "works-1"));

        frame.WaitForAssertion(() => Assert.Equal("false", frame.Find("#fold-done").GetAttribute("aria-expanded")));
        Assert.Empty(frame.FindAll("#group-done .run"));
        Assert.Equal("true", frame.Find("#fold-working").GetAttribute("aria-expanded"));
        Assert.Single(frame.FindAll("#group-needsyou .run"));

        // The page of another run keeps what is folded.
        frame.Render(parameters => parameters.Add(shell => shell.Selected, "works-2"));
        Assert.Empty(frame.FindAll("#group-done .run"));
        Assert.Contains("selected", frame.Find("#group-working a[href='/runs/works-2']").ClassList);
    }

    /// <summary>Where the frame put the focus, in the order it did: the search field, or the magnifier as the frame knew it when it was drawn first.</summary>
    private static string[] FocusOf(BunitContext pages, string magnifier) =>
        [.. pages.JSInterop.Invocations.Where(call => call.Identifier.EndsWith(".focus", StringComparison.Ordinal))
            .Select(call => ((Microsoft.AspNetCore.Components.ElementReference)call.Arguments[0]!).Id == magnifier ? "search-open" : "field")];

    [Fact]
    public void The_search_field_is_shown_by_the_magnifier_and_hidden_again_by_it_by_Escape_or_by_leaving_it_empty()
    {
        using var pages = new BunitContext();
        pages.JSInterop.Mode = JSRuntimeMode.Loose;
        var frame = pages.Render<Shell>(parameters => parameters.Add(shell => shell.Me, Alex).Add(shell => shell.View, Listed()));

        var known = frame.Find("#search-open").GetAttribute("blazor:elementreference")!;

        // At first: no field, a magnifier that says so, and no "cid" in the row.
        var magnifier = frame.Find("#side .top #search-open");
        Assert.Equal(("BUTTON", "Search runs", "Search runs", "false", "search"),
            (magnifier.TagName, magnifier.GetAttribute("aria-label"), magnifier.GetAttribute("title"), magnifier.GetAttribute("aria-expanded"), magnifier.GetAttribute("aria-controls")));
        Assert.Empty(frame.FindAll("#side input"));
        Assert.Empty(frame.FindAll("#side .brand"));
        Assert.DoesNotContain("cid", frame.Find("#side .top").TextContent);
        Assert.DoesNotContain("shown", frame.Find("#search").ClassList);

        frame.Find("#search-open").Click();

        // The field is there, under the row, and has the focus.
        Assert.Equal("true", frame.Find("#search-open").GetAttribute("aria-expanded"));
        Assert.Equal("Search runs", frame.Find("#search.shown input[type=search]").GetAttribute("aria-label"));
        Assert.Equal(["field"], FocusOf(pages, known));

        // Typing narrows the list; leaving the field with text keeps it.
        frame.Find("#search input").Input("invoice");
        Assert.Equal("Pay by invoice", Assert.Single(frame.FindAll("#side .run .title")).TextContent);
        frame.Find("#search input").Blur();
        Assert.Equal("invoice", frame.Find("#search input").GetAttribute("value"));
        Assert.Single(frame.FindAll("#side .run"));

        // Escape: the search is cleared, the field hidden, the focus on the magnifier.
        frame.Find("#search input").KeyDown(Escape);
        Assert.Empty(frame.FindAll("#side input"));
        Assert.Equal("false", frame.Find("#search-open").GetAttribute("aria-expanded"));
        Assert.Equal(11, frame.FindAll("#side .run").Count);
        Assert.Equal(["field", "search-open"], FocusOf(pages, known));

        // Leaving the empty field hides it; one that only holds blanks is empty.
        frame.Find("#search-open").Click();
        frame.Find("#search input").Input("  ");
        frame.Find("#search input").Blur();
        Assert.Empty(frame.FindAll("#side input"));
        Assert.DoesNotContain("shown", frame.Find("#search").ClassList);

        // The magnifier pressed again while a search stands: cleared and hidden.
        frame.Find("#search-open").Click();
        frame.Find("#search input").Input("pickup");
        Assert.Single(frame.FindAll("#side .run"));
        frame.Find("#search-open").Click();
        Assert.Empty(frame.FindAll("#side input"));
        Assert.Equal(11, frame.FindAll("#side .run").Count);
    }

    [Fact]
    public void With_the_list_folded_the_magnifier_unfolds_it_and_goes_into_the_field()
    {
        using var pages = new BunitContext();
        pages.JSInterop.Mode = JSRuntimeMode.Loose;
        var frame = pages.Render<Shell>(parameters => parameters.Add(shell => shell.Me, Alex).Add(shell => shell.View, Listed()));
        var known = frame.Find("#search-open").GetAttribute("blazor:elementreference")!;
        frame.Find("#fold").Click();
        Assert.Contains("folded", frame.Find(".shell").ClassList);
        // Folded, the three stand in the row in the order they are shown below one another.
        Assert.Equal(["search-open", "home", "fold"], frame.FindAll("#side .top > *").Where(part => part.Id is { Length: > 0 } && part.Id != "runs-close").Select(part => part.Id));

        frame.Find("#search-open").Click();

        Assert.DoesNotContain("folded", frame.Find(".shell").ClassList);
        Assert.Equal("true", frame.Find("#fold").GetAttribute("aria-expanded"));
        Assert.NotEmpty(frame.FindAll("#search.shown input"));
        Assert.Equal(["field"], FocusOf(pages, known));

        // Folded again with a search standing, the magnifier shows the list and the search, and goes into the field.
        frame.Find("#search input").Input("invoice");
        frame.Find("#fold").Click();
        frame.Find("#search-open").Click();
        Assert.DoesNotContain("folded", frame.Find(".shell").ClassList);
        Assert.Equal("invoice", frame.Find("#search input").GetAttribute("value"));
        Assert.Equal(["field", "field"], FocusOf(pages, known));
    }

    [Fact]
    public void The_house_of_the_list_leads_to_the_start_page_and_says_when_one_is_there()
    {
        Runner(Alex, Shop);
        Run(Alex, "run-works", RunStatus.Running, "Pay by invoice");
        using var pages = Pages(Alex);

        var house = pages.Render<Home>().Find("#side .top #home");
        Assert.Equal(("A", "/", "Start page", "Start page", "page"),
            (house.TagName, house.GetAttribute("href"), house.GetAttribute("aria-label"), house.GetAttribute("title"), house.GetAttribute("aria-current")));
        Assert.Equal("true", house.QuerySelector("svg")!.GetAttribute("aria-hidden"));

        var elsewhere = pages.Render<StatisticsPage>().Find("#side .top #home");
        Assert.Equal(("/", "Start page", false), (elsewhere.GetAttribute("href"), elsewhere.GetAttribute("aria-label"), elsewhere.HasAttribute("aria-current")));
        // A narrow screen has the house in the bar above the page, in place of the word "cid": it is its way to the start page.
        var narrow = pages.Render<StatisticsPage>().Find(".topbar a#bar-home");
        Assert.Equal(("/", "Start page", "Start page", false), (narrow.GetAttribute("href"), narrow.GetAttribute("aria-label"), narrow.GetAttribute("title"), narrow.HasAttribute("aria-current")));
        Assert.Equal("true", narrow.QuerySelector("svg")!.GetAttribute("aria-hidden"));
        Assert.Equal("page", pages.Render<Home>().Find(".topbar a#bar-home").GetAttribute("aria-current"));
        Assert.Empty(pages.Render<StatisticsPage>().FindAll(".topbar .brand"));
    }

    [Fact]
    public void A_drawing_of_the_frame_goes_over_the_runs_of_ones_machine_once_for_the_list_and_the_bell_together()
    {
        var statuses = new[] { RunStatus.Waiting, RunStatus.Running, RunStatus.Done };
        var runs = new CountedRuns([.. Enumerable.Range(0, 300).Select(number => Report($"run-{number}", statuses[number % 3], $"Task {number}"))]);
        var view = new RunnerView(true, "alex-laptop", "1.2.3", [], runs);
        using var pages = new BunitContext();
        pages.JSInterop.Mode = JSRuntimeMode.Loose;

        var frame = pages.Render<Shell>(parameters => parameters.Add(shell => shell.Me, Alex).Add(shell => shell.View, view));

        // Three groups and the bell: each of the 300 runs is read once.
        Assert.Equal(("99+", "Notifications: 100 runs need you"), (frame.Find("#bell .badge").TextContent, frame.Find("#bell").GetAttribute("aria-label")));
        Assert.Equal(["100", "100", "100"], frame.FindAll("#side .group .count").Select(count => count.TextContent));
        Assert.Equal(300, runs.Read);

        // With Notifications open, and with a search: once per drawing still.
        frame.Find("#bell").Click();
        Assert.Equal(100, frame.FindAll("#notifications .run").Count);
        Assert.Equal(600, runs.Read);
        // The search does not mind capitals.
        frame.Find("#search-open").Click();
        Assert.Equal(900, runs.Read);
        frame.Find(".search input").Input("task 7");
        Assert.Equal(["3", "5", "3"], frame.FindAll("#side .group .count").Select(count => count.TextContent));
        Assert.Equal(1200, runs.Read);
    }
}
