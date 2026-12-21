using System.Collections;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AngleSharp.Dom;
using Bunit;
using ConsiderItDone.Core;
using ConsiderItDone.Queue.Components;
using ConsiderItDone.Queue.Components.Pages;
using CsCheck;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using static ConsiderItDone.Queue.Tests.Acting;

namespace ConsiderItDone.Queue.Tests;

/// <summary>
/// A developer joins the projects they work on, on the page of the projects, and sees on the start
/// page and in the list of runs what is of those, and of repositories that belong to no project. Kim's
/// machine is joined with cid login and played here on a real connection; SHOP is cloned from shop,
/// WEB from web, and tools belongs to no project.
/// </summary>
public sealed class JoiningTests : IAsyncDisposable
{
    private const string Shop = "https://github.com/team/shop.git";
    private const string Web = "https://github.com/team/web.git";
    private const string Tools = "https://github.com/team/tools.git";

    private static readonly Person Alex = TestSignIn.Person(TestSignIn.Alex);
    private static readonly Person Kim = TestSignIn.Person(TestSignIn.Kim);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "cid-tests", Guid.NewGuid().ToString("N")[..8]);
    private readonly WebApplicationFactory<Program> _server;

    /// <summary>The API with the token of the team, as an admin's script speaks to it.</summary>
    private readonly HttpClient _team;

    private PlayedRunner? _runner;

    /// <summary>The token of Kim's machine, once it is joined.</summary>
    private string _token = "";

    public JoiningTests()
    {
        _server = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("CID_QUEUE_TOKEN", "s3cret");
            builder.UseSetting("CID_QUEUE_DATA", Path.Combine(_root, "queue"));
            TestSignIn.Use(builder);
        });
        _team = _server.CreateClient();
        _team.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "s3cret");
    }

    public async ValueTask DisposeAsync()
    {
        if (_runner is not null) await _runner.Connection.DisposeAsync();
        await _server.DisposeAsync();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A file of the test is still held: the folder is temporary, and stays.
        }
    }

    private QueueStore Store => _server.Services.GetRequiredService<QueueStore>();
    private Runners Runners => _server.Services.GetRequiredService<Runners>();
    private Projects Known => _server.Services.GetRequiredService<Projects>();

    private BunitContext Pages(Person person) => TestPages.Of(_server, person);

    /// <summary>SHOP and WEB; tools stays a repository of no project.</summary>
    private void TwoProjects()
    {
        Known.Put("SHOP", Shop);
        Known.Put("WEB", Web);
    }

    private static ServedRepository Served(string name) => new() { Name = name, Remote = Remotes.Normal($"https://github.com/team/{name}.git") };

    /// <summary>Kim's machine, joined with cid login and connected, serving the repositories of these names.</summary>
    private async Task<PlayedRunner> KimsMachineAsync(params string[] serves)
    {
        var http = _server.CreateClient();
        var started = await QueueLogin.StartAsync(http, "http://localhost", "kim-laptop", default);
        Assert.True(_server.Services.GetRequiredService<Machines>().Confirm(started.UserCode, Kim));
        _token = (await QueueLogin.WaitAsync(http, "http://localhost", started, TimeProvider.System, default))!.Token;
        _runner = await PlayedRunner.ConnectAsync(_server, _token);
        _runner.Repositories = [.. serves.Select(Served)];
        await _runner.HelloAsync();
        await Waiting.UntilAsync(() => Runners.Of(Kim.Id) is { Connected: true, Machine.Length: > 0 } view && view.Repositories.Count == serves.Length,
            "Kim's runner to say what it serves");
        return _runner;
    }

    private QueueTask Posted(string repository, string key, string title = "A task") => Store.Add(repository, title, "", key, null).Task;

    /// <summary>Joins projects as their person does: with the button of each row on the page of the projects, in a tab of its own.</summary>
    private void Join(Person person, params string[] names)
    {
        using var pages = Pages(person);
        var page = pages.Render<ProjectsPage>();
        foreach (var name in names)
        {
            Act(() => page.Find($"#join-{name}").Click());
            Assert.Equal($"Leave {name}", page.Find($"#join-{name}").GetAttribute("aria-label"));
        }
    }

    /// <summary>GET /me/projects with a token, or with the sign-in of a person, or with neither: its status, and the names where it answers with them.</summary>
    private async Task<(HttpStatusCode Status, List<string>? Names, string Body)> MeAsync(string? token = null, string? person = null, string query = "")
    {
        using var http = _server.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/me/projects" + query);
        if (token is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (person is not null) request.Headers.Add(TestSignIn.Header, person);
        using var response = await http.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, response.IsSuccessStatusCode ? JsonSerializer.Deserialize<List<string>>(body, Json.Line) : null, body);
    }

    private async Task<List<string>> NamesOfAsync(string person) => (await MeAsync(person: person)).Names!;

    private static string[] Keys(IRenderedComponent<Home> page) => [.. page.FindAll(".task .key").Select(key => key.TextContent)];

    /// <summary>The runs a group of the list shows, by their ids.</summary>
    private static string[] Runs<T>(IRenderedComponent<T> page, string group) where T : IComponent =>
        [.. page.FindAll($"#group-{group} a.run").Select(run => run.GetAttribute("href")!["/runs/".Length..])];

    private static int Focused(BunitContext pages) => pages.JSInterop.Invocations.Count(call => call.Identifier.EndsWith(".focus", StringComparison.Ordinal));

    /// <summary>The title the page told the browser to show in the tab last.</summary>
    private static string? Tab(BunitContext pages) =>
        pages.JSInterop.Invocations.Where(call => call.Identifier == "cid.title").Select(call => (string?)call.Arguments[0]).LastOrDefault();

    /// <summary>The row of the open choice of the queue that shows a name.</summary>
    private static IElement Row(IRenderedComponent<Home> page, string name) =>
        page.FindAll("#only-list [role=option]").Single(row => row.QuerySelector(".name")!.TextContent == name);

    private static RunPrompt Asks() =>
        new() { Id = "p1", Kind = RunPrompt.Questions, Payload = JsonSerializer.SerializeToElement(new QuestionsAsked { Asker = "analyst" }, Json.Line) };

    [Fact]
    public async Task Kim_joins_SHOP_with_the_button_of_its_row_and_it_holds_when_the_page_is_drawn_anew_and_in_a_second_session()
    {
        TwoProjects();
        using var pages = Pages(Kim);
        var page = pages.Render<ProjectsPage>();

        // Not joined: the button says what it does, to a screen reader as well, beginning with the word that is shown.
        var join = page.Find("#join-SHOP");
        Assert.Equal(("BUTTON", "button", "Join", "Join SHOP"), (join.TagName, join.GetAttribute("type"), join.TextContent, join.GetAttribute("aria-label")));
        Assert.Empty(page.FindAll(".joined"));
        Assert.Equal(("status", ""), (page.Find("#said").GetAttribute("role"), page.Find("#said").TextContent));
        var focused = Focused(pages);

        Act(() => page.Find("#join-SHOP").Click());

        // The same button says "Leave" now, the row says in a word that it is joined, and the line for a screen reader says what happened.
        var leave = page.Find("#join-SHOP");
        Assert.Equal(("button", "Leave", "Leave SHOP"), (leave.GetAttribute("type"), leave.TextContent, leave.GetAttribute("aria-label")));
        Assert.Equal("Joined", page.Find("#project-SHOP #joined-SHOP").TextContent);
        Assert.Equal("You joined SHOP.", page.Find("#said").TextContent);
        Assert.Contains("muted", page.Find("#said").ClassList);
        // The focus stays where it is: on that button, which the page does not move it from, also when it is drawn anew.
        page.Render();
        Assert.Equal(focused, Focused(pages));
        // WEB is as it was.
        Assert.Equal(("Join", "Join WEB"), (page.Find("#join-WEB").TextContent, page.Find("#join-WEB").GetAttribute("aria-label")));
        Assert.Empty(page.FindAll("#joined-WEB"));
        Assert.Equal(["SHOP"], await NamesOfAsync(TestSignIn.Kim));

        // Drawn anew, and in a second session of Kim's, as on another device: kept on the server.
        var again = pages.Render<ProjectsPage>();
        Assert.Equal(("Leave SHOP", "Joined"), (again.Find("#join-SHOP").GetAttribute("aria-label"), again.Find("#joined-SHOP").TextContent));
        using var elsewhere = Pages(Kim);
        var second = elsewhere.Render<ProjectsPage>();
        Assert.Equal(("Leave SHOP", "Joined"), (second.Find("#join-SHOP").GetAttribute("aria-label"), second.Find("#joined-SHOP").TextContent));
        // Nobody else joined anything by it.
        using var alexs = Pages(Alex);
        Assert.Equal("Join SHOP", alexs.Render<ProjectsPage>().Find("#join-SHOP").GetAttribute("aria-label"));

        // Leaving: the button turns back, the mark goes, and the focus stays as well.
        Act(() => page.Find("#join-SHOP").Click());
        Assert.Equal(("Join", "Join SHOP"), (page.Find("#join-SHOP").TextContent, page.Find("#join-SHOP").GetAttribute("aria-label")));
        Assert.Empty(page.FindAll("#joined-SHOP"));
        Assert.Equal("You left SHOP.", page.Find("#said").TextContent);
        page.Render();
        Assert.Equal(focused, Focused(pages));
        Assert.Empty(await NamesOfAsync(TestSignIn.Kim));
    }

    [Fact]
    public async Task Who_joined_nothing_sees_the_queue_and_the_list_of_runs_as_before()
    {
        TwoProjects();
        var runner = await KimsMachineAsync("shop", "web", "tools");
        await runner.RunAsync("run-web", RunStatus.Running, more: run => run.Repository = "web");
        await runner.RunAsync("run-web-done", RunStatus.Done, more: run => run.Repository = "web");
        await Waiting.UntilAsync(() => Runners.Of(Kim.Id).Runs.Count == 2, "the runs of Kim's machine");
        using var pages = Pages(Kim);
        var page = pages.Render<Home>();
        Assert.Equal("Nothing waits in the queue for your repositories.", page.Find("#queue-empty").TextContent);

        Posted(Shop, "SHOP-1");
        Posted(Web, "WEB-1");
        Posted(Tools, "TOOLS-1");
        Store.Tell();

        page.WaitForAssertion(() => Assert.Equal(["SHOP-1", "WEB-1", "TOOLS-1"], Keys(page)));
        Assert.Equal("In the queue 3", page.Find("#queue-title").TextContent);
        Assert.Empty(page.FindAll("#queue-projects, .not-here"));
        Assert.Equal(3, page.FindAll(".task button.take").Count);
        Assert.Equal("Which repositories: All my repositories", page.Find("#only").GetAttribute("aria-label"));
        Act(() => page.Find("#only").Click());
        Assert.Equal(["All my repositories", "shop", "web", "tools"], page.FindAll("#only-list [role=option] .name").Select(name => name.TextContent));
        Assert.Equal(["run-web"], Runs(page, "working"));
        Assert.Equal(["run-web-done"], Runs(page, "done"));
    }

    [Fact]
    public void Who_joined_nothing_and_has_no_machine_sees_how_to_connect_one_and_no_queue_as_before()
    {
        TwoProjects();
        Posted(Shop, "SHOP-1");
        using var pages = Pages(Kim);

        var page = pages.Render<Home>();

        Assert.Equal("Your machine is not connected.", page.Find("#no-machine strong").TextContent);
        Assert.Empty(page.FindAll(".queue, .task"));
    }

    [Fact]
    public async Task With_SHOP_joined_the_queue_lists_the_tasks_of_shop_and_of_tools_which_is_of_no_project_and_none_of_web()
    {
        TwoProjects();
        await KimsMachineAsync("shop", "web", "tools");
        var shop = Posted(Shop, "SHOP-1");
        Posted(Web, "WEB-1");
        Posted(Tools, "TOOLS-1");
        Join(Kim, "SHOP");
        using var pages = Pages(Kim);

        var page = pages.Render<Home>();

        Assert.Equal(["SHOP-1", "TOOLS-1"], Keys(page));
        Assert.DoesNotContain("WEB-1", page.Markup);
        Assert.Equal("2", page.Find("#open-count").TextContent);
        // Both are on the machine, and are taken as before.
        Assert.Equal(2, page.FindAll(".task button.take").Count);
        Assert.Empty(page.FindAll(".not-here"));
        Act(() => page.Find($"#task-{shop.Id} button.take").Click());
        Assert.Equal((QueueTaskStatus.Assigned, Kim.Id), (Store.Get(shop.Id)!.Status, Store.Get(shop.Id)!.Person));
        Assert.Contains("SHOP-1 is yours.", page.Find("#said").TextContent);
    }

    [Fact]
    public async Task A_task_of_a_joined_project_that_is_not_on_ones_machine_says_where_to_clone_it_from_and_cannot_be_taken()
    {
        TwoProjects();
        var runner = await KimsMachineAsync("web", "tools");
        // The task writes the address in its own way; the sentence names it as the project keeps it.
        var shop = Posted("https://github.com/Team/Shop", "SHOP-1");
        Join(Kim, "SHOP");
        using var pages = Pages(Kim);
        var page = pages.Render<Home>();
        const string sentence = "Not on your machine: clone https://github.com/team/shop.git and add it with cid repos add.";

        var card = page.Find($"#task-{shop.Id}");
        Assert.Empty(card.QuerySelectorAll("button, .acts a"));
        var said = card.QuerySelector(".acts .not-here")!;
        Assert.Equal(sentence, said.TextContent);
        Assert.Contains("muted", said.ClassList);
        // Its project names it where a repository of one's machine would.
        Assert.Equal("SHOP", card.QuerySelector(".meta span")!.TextContent);
        Assert.Equal("1", page.Find("#open-count").TextContent);

        // A press that was on its way, or one made by hand, assigns nothing, and says why.
        await page.InvokeAsync(() => page.Instance.Take(Store.Get(shop.Id)!));
        page.Render();
        Assert.Equal((QueueTaskStatus.Open, (string?)null), (Store.Get(shop.Id)!.Status, Store.Get(shop.Id)!.Person));
        Assert.Equal(sentence, page.Find("#said").TextContent);
        Assert.Contains("bad", page.Find("#said").ClassList);
        Assert.DoesNotContain(runner.Assigned.ToList().SelectMany(tasks => tasks), task => task.Id == shop.Id);

        // Once the machine serves it, it is taken as any other.
        runner.Repositories = [Served("shop"), Served("web"), Served("tools")];
        await runner.HelloAsync();
        page.WaitForAssertion(() => Assert.Single(page.FindAll($"#task-{shop.Id} button.take")));
        Assert.Empty(page.FindAll(".not-here"));
    }

    [Fact]
    public void With_a_project_joined_and_no_machine_its_tasks_are_listed_under_what_says_how_to_connect_one()
    {
        TwoProjects();
        var shop = Posted(Shop, "SHOP-1");
        Posted(Web, "WEB-1");
        Posted(Tools, "TOOLS-1");
        Join(Kim, "SHOP");
        using var pages = Pages(Kim);

        var page = pages.Render<Home>();

        Assert.Equal("Your machine is not connected.", page.Find("#no-machine strong").TextContent);
        // The card first, and the queue after it.
        Assert.Contains("queue", page.Find("#no-machine").NextElementSibling!.ClassList);
        Assert.Equal(["SHOP-1"], Keys(page));
        Assert.Equal("Not on your machine: clone https://github.com/team/shop.git and add it with cid repos add.", page.Find($"#task-{shop.Id} .not-here").TextContent);
        Assert.Empty(page.FindAll(".task button"));
        // One project, and nothing else: nothing to choose.
        Assert.Equal("All my projects", page.Find("span.only").TextContent);
        Assert.Empty(page.FindAll("#only"));
    }

    [Theory]
    [InlineData(1, "A")]
    [InlineData(2, "A, B")]
    [InlineData(3, "A, B, C")]
    [InlineData(4, "A, B, C and 1 more")]
    [InlineData(5, "A, B, C and 2 more")]
    public void The_heading_of_the_queue_names_three_joined_projects_and_how_many_more_and_leads_to_their_page(int joined, string names)
    {
        string[] all = ["A", "B", "C", "D", "E", "F"];
        foreach (var name in all) Known.Put(name, $"https://github.com/team/{name.ToLowerInvariant()}.git");
        Join(Kim, all[..joined]);
        using var pages = Pages(Kim);

        var page = pages.Render<Home>();

        var link = page.Find("#queue-title a");
        Assert.Equal(("queue-projects", "/all-projects", names), (link.Id, link.GetAttribute("href"), link.TextContent));
        Assert.Equal($"In the queue: {names} 0", page.Find("#queue-title").TextContent);
        Assert.Equal("Nothing waits in the queue for your projects.", page.Find("#queue-empty").TextContent);
    }

    [Fact]
    public async Task With_projects_joined_the_choice_of_the_queue_offers_them_and_the_repositories_of_no_project_and_shows_what_is_picked()
    {
        TwoProjects();
        Known.Put("API", "git@github.com:team/api.git");
        await KimsMachineAsync("shop", "web", "tools");
        Posted(Shop, "SHOP-1");
        Posted(Web, "WEB-1");
        Posted(Tools, "TOOLS-1");
        Posted("https://github.com/team/api.git", "API-1");
        Join(Kim, "SHOP", "API");
        using var pages = Pages(Kim);
        var page = pages.Render<Home>();

        Assert.Equal("In the queue: API, SHOP 3", page.Find("#queue-title").TextContent);
        Assert.Equal(["SHOP-1", "TOOLS-1", "API-1"], Keys(page));
        Assert.Equal("Which projects: All my projects", page.Find("#only").GetAttribute("aria-label"));

        Act(() => page.Find("#only").Click());

        // Everything, the projects joined, and what of the machine belongs to no project; not web, whose project is not joined.
        Assert.Equal(["All my projects|", "API|github.com:team/api", "SHOP|github.com/team/shop", "tools|github.com/team/tools"],
            page.FindAll("#only-list [role=option]").Select(row => $"{row.QuerySelector(".name")!.TextContent}|{row.QuerySelector("small")?.TextContent}"));
        Assert.Equal("Which projects", page.Find("#only-list").GetAttribute("aria-label"));
        Act(() => Row(page, "SHOP").Click());
        Assert.Equal(("Which projects: SHOP", "SHOP-1"), (page.Find("#only").GetAttribute("aria-label"), Assert.Single(Keys(page))));
        Act(() => page.Find("#only").Click());
        Act(() => Row(page, "tools").Click());
        Assert.Equal(["TOOLS-1"], Keys(page));
        // A project that is not on the machine is picked as well, and stays picked when the page is drawn anew.
        Act(() => page.Find("#only").Click());
        Act(() => Row(page, "API").Click());
        Assert.Equal(["API-1"], Keys(page));
        Posted("https://github.com/team/api.git", "API-2");
        page.WaitForAssertion(() => Assert.Equal(["API-1", "API-2"], Keys(page)));
        Assert.Equal("Which projects: API", page.Find("#only").GetAttribute("aria-label"));
        Act(() => page.Find("#only").Click());
        Act(() => Row(page, "All my projects").Click());
        Assert.Equal(["SHOP-1", "TOOLS-1", "API-1", "API-2"], Keys(page));

        // The repository a task written here goes to is one of the machine's, as before.
        Act(() => page.Find("#repository").Click());
        Assert.Equal(["shop", "web", "tools"], page.FindAll("#repository-list [role=option] .name").Select(name => name.TextContent));
    }

    [Theory]
    [InlineData(1, false, false)]
    [InlineData(2, true, false)]
    [InlineData(8, true, false)]
    [InlineData(9, true, true)]
    public void The_choice_of_the_queue_is_there_for_more_than_one_project_and_has_a_search_field_for_more_than_eight(int joined, bool choice, bool search)
    {
        var names = Enumerable.Range(1, joined).Select(number => $"P{number}").ToArray();
        foreach (var name in names) Known.Put(name, $"https://github.com/team/{name.ToLowerInvariant()}.git");
        Join(Kim, names);
        using var pages = Pages(Kim);
        var page = pages.Render<Home>();

        Assert.Equal(choice, page.FindAll("#only").Count == 1);
        Assert.Equal(!choice, page.FindAll("span.only").Count == 1);
        if (!choice) return;
        Act(() => page.Find("#only").Click());
        Assert.Equal(joined + 1, page.FindAll("#only-list [role=option]").Count);
        Assert.Equal(search, page.FindAll("#only-search").Count == 1);
    }

    [Fact]
    public async Task With_SHOP_joined_Working_and_Done_leave_out_the_runs_in_web_while_what_needs_one_is_shown_and_counted_whatever_its_project()
    {
        TwoProjects();
        var runner = await KimsMachineAsync("shop", "web", "tools");
        await runner.RunAsync("run-shop", RunStatus.Running);
        await runner.RunAsync("run-web", RunStatus.Running, more: run => run.Repository = "web");
        await runner.RunAsync("run-web-done", RunStatus.Done, more: run => run.Repository = "web");
        await runner.RunAsync("run-tools", RunStatus.Done, more: run => run.Repository = "tools");
        await runner.RunAsync("run-web-asks", RunStatus.Waiting, Asks(), more: run => run.Repository = "web");
        // A run in a folder the machine does not list belongs to no project.
        await runner.RunAsync("run-elsewhere", RunStatus.Running, more: run => run.Repository = "elsewhere");
        await Waiting.UntilAsync(() => Runners.Of(Kim.Id).Runs.Count == 6, "the runs of Kim's machine");
        Join(Kim, "SHOP");
        using var pages = Pages(Kim);

        var page = pages.Render<Home>();

        Assert.Equal(["run-elsewhere", "run-shop"], Runs(page, "working").Order());
        Assert.Equal(["run-tools"], Runs(page, "done"));
        Assert.Equal(["run-web-asks"], Runs(page, "needsyou"));
        // The heading of a group counts what it lists.
        Assert.Equal("Working, 2 runs", page.Find("#fold-working").GetAttribute("aria-label"));
        // The bell, its name, the tab and the greeting count what needs one, whatever its project.
        Assert.Equal(("1", "Notifications: 1 run needs you"), (page.Find("#bell .badge").TextContent, page.Find("#bell").GetAttribute("aria-label")));
        page.WaitForAssertion(() => Assert.Equal("(1) cid", Tab(pages)));
        Assert.StartsWith("One run is waiting for you.", page.Find("#intro").TextContent);
        Act(() => page.Find("#bell").Click());
        Assert.Equal(["/runs/run-web-asks"], page.FindAll("#notifications a.run").Select(run => run.GetAttribute("href")));
        Act(() => page.Find("#bell").Click());

        // A search finds what is left out.
        Act(() => page.Find("#search-open").Click());
        Act(() => page.Find("#search input").Input("web"));
        Assert.Equal(["run-web"], Runs(page, "working"));
        Assert.Equal(["run-web-done"], Runs(page, "done"));
        Act(() => page.Find("#search input").Input(""));
        Assert.Equal(["run-elsewhere", "run-shop"], Runs(page, "working").Order());

        // The page of a run that is left out keeps that run in the list, marked as the page.
        using var others = Pages(Kim);
        var run = others.Render<RunPage>(parameters => parameters.Add(shown => shown.Id, "run-web"));
        Assert.Equal(["run-elsewhere", "run-shop", "run-web"], Runs(run, "working").Order());
        Assert.Equal("page", run.Find("#group-working a[href='/runs/run-web']").GetAttribute("aria-current"));
        Assert.Equal(["run-tools"], Runs(run, "done"));
    }

    [Fact]
    public async Task Joining_and_leaving_in_one_tab_changes_the_start_page_the_list_of_runs_and_the_projects_in_the_others_at_once()
    {
        TwoProjects();
        var runner = await KimsMachineAsync("shop", "web");
        Posted(Shop, "SHOP-1");
        Posted(Web, "WEB-1");
        await runner.RunAsync("run-web", RunStatus.Running, more: run => run.Repository = "web");
        await Waiting.UntilAsync(() => Runners.Of(Kim.Id).Runs.Count == 1, "the run of Kim's machine");
        using var starts = Pages(Kim);
        var start = starts.Render<Home>();
        using var others = Pages(Kim);
        var other = others.Render<ProjectsPage>();
        Assert.Equal(["SHOP-1", "WEB-1"], Keys(start));
        Assert.Equal(["run-web"], Runs(start, "working"));
        using var tabs = Pages(Kim);
        var projects = tabs.Render<ProjectsPage>();

        Act(() => projects.Find("#join-SHOP").Click());

        start.WaitForAssertion(() => Assert.Equal(["SHOP-1"], Keys(start)));
        Assert.Equal("In the queue: SHOP 1", start.Find("#queue-title").TextContent);
        start.WaitForAssertion(() => Assert.Empty(start.FindAll("a[href='/runs/run-web']")));
        other.WaitForAssertion(() => Assert.Equal("Joined", other.Find("#joined-SHOP").TextContent));
        Assert.Equal("Leave SHOP", other.Find("#join-SHOP").GetAttribute("aria-label"));
        other.WaitForAssertion(() => Assert.Empty(other.FindAll("a[href='/runs/run-web']")));

        Act(() => projects.Find("#join-SHOP").Click());

        start.WaitForAssertion(() => Assert.Equal(["SHOP-1", "WEB-1"], Keys(start)));
        start.WaitForAssertion(() => Assert.Equal(["run-web"], Runs(start, "working")));
        Assert.Equal("In the queue 2", start.Find("#queue-title").TextContent);
        other.WaitForAssertion(() => Assert.Empty(other.FindAll("#joined-SHOP")));
    }

    [Fact]
    public async Task Leaving_the_one_project_one_joined_shows_everything_again()
    {
        TwoProjects();
        var runner = await KimsMachineAsync("shop", "web", "tools");
        Posted(Shop, "SHOP-1");
        Posted(Web, "WEB-1");
        Posted(Tools, "TOOLS-1");
        await runner.RunAsync("run-web", RunStatus.Running, more: run => run.Repository = "web");
        await runner.RunAsync("run-web-done", RunStatus.Done, more: run => run.Repository = "web");
        await Waiting.UntilAsync(() => Runners.Of(Kim.Id).Runs.Count == 2, "the runs of Kim's machine");
        using var pages = Pages(Kim);
        var page = pages.Render<ProjectsPage>();
        Act(() => page.Find("#join-SHOP").Click());
        Assert.Empty(page.FindAll("#group-working, #group-done"));

        Act(() => page.Find("#join-SHOP").Click());

        Assert.Equal(["run-web"], Runs(page, "working"));
        Assert.Equal(["run-web-done"], Runs(page, "done"));
        var start = pages.Render<Home>();
        Assert.Equal(["SHOP-1", "WEB-1", "TOOLS-1"], Keys(start));
        Assert.Equal("In the queue 3", start.Find("#queue-title").TextContent);
        Assert.Equal("Which repositories: All my repositories", start.Find("#only").GetAttribute("aria-label"));
        Assert.Empty(start.FindAll("#queue-projects, .not-here"));
    }

    [Fact]
    public async Task Removing_a_project_on_the_page_or_through_the_api_removes_who_joined_it_and_adding_it_again_brings_nobody_back()
    {
        TwoProjects();
        Join(Kim, "SHOP", "WEB");
        Join(Alex, "SHOP");
        Assert.Equal(["SHOP", "WEB"], await NamesOfAsync(TestSignIn.Kim));

        // On the page, by an admin.
        using var pages = Pages(Alex);
        var page = pages.Render<ProjectsPage>();
        Act(() => page.Find("#remove-SHOP").Click());
        Act(() => page.Find("#remove-yes-SHOP").Click());
        Assert.Equal("SHOP is removed.", page.Find("#said").TextContent);
        Assert.Equal(["WEB"], await NamesOfAsync(TestSignIn.Kim));
        Assert.Empty(await NamesOfAsync(TestSignIn.Alex));
        Assert.Equal(HttpStatusCode.Created, (await _team.PutAsync("/projects/SHOP", new StringContent(JsonSerializer.Serialize(new { repository = Shop }), Encoding.UTF8, "application/json"))).StatusCode);
        Assert.Equal(["WEB"], await NamesOfAsync(TestSignIn.Kim));
        Assert.Empty(await NamesOfAsync(TestSignIn.Alex));

        // Through the API, by its name in another case.
        Assert.Equal(HttpStatusCode.OK, (await _team.DeleteAsync("/projects/web")).StatusCode);
        Assert.Empty(await NamesOfAsync(TestSignIn.Kim));
        Known.Put("WEB", Web);
        Assert.Empty(await NamesOfAsync(TestSignIn.Kim));
        using var kims = Pages(Kim);
        Assert.Equal(["Join SHOP", "Join WEB"], kims.Render<ProjectsPage>().FindAll(".project button").Select(button => button.GetAttribute("aria-label")));

        // Nothing of either is left in the file.
        using var connection = Store.Open();
        using var count = QueueStore.Command(connection, "SELECT COUNT(*) FROM memberships");
        Assert.Equal(0L, (long)count.ExecuteScalar()!);
    }

    [Fact]
    public async Task Me_projects_answers_with_the_names_of_whose_token_or_session_it_is_and_with_nothing_of_anyone_else()
    {
        TwoProjects();
        await KimsMachineAsync("shop");
        Join(Kim, "SHOP");
        Join(Alex, "WEB");

        // The token of Kim's machine, as a header or in the address, and Kim's session: a plain list of names.
        var machine = await MeAsync(token: _token);
        Assert.Equal((HttpStatusCode.OK, "[\"SHOP\"]"), (machine.Status, machine.Body));
        Assert.Equal(["SHOP"], (await MeAsync(query: $"?token={_token}")).Names);
        Assert.Equal(["SHOP"], (await MeAsync(person: TestSignIn.Kim)).Names);
        Assert.Equal(["WEB"], (await MeAsync(person: TestSignIn.Alex)).Names);
        // Nothing in the address names another person.
        Assert.Equal(["SHOP"], (await MeAsync(token: _token, query: "?person=alex-id")).Names);
        Assert.Equal(["SHOP"], (await MeAsync(person: TestSignIn.Kim, query: "?person=alex-id&sub=alex-id")).Names);
        // Whoever joined nothing gets an empty list.
        Assert.Equal("[]", (await MeAsync(person: "lee-id|Lee|Lee Example")).Body);

        // The token of the team is nobody's, also beside a session.
        var team = await MeAsync(token: "s3cret");
        Assert.Equal(HttpStatusCode.Forbidden, team.Status);
        Assert.Contains("The token of the team is nobody's", team.Body);
        Assert.DoesNotContain("SHOP", team.Body);
        Assert.Equal(HttpStatusCode.Forbidden, (await MeAsync(query: "?token=s3cret")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await MeAsync(token: "s3cret", person: TestSignIn.Kim)).Status);

        // No token and nobody signed in, or a token nobody has: refused, and a wrong token is not passed over for the session.
        foreach (var (token, person) in new (string?, string?)[] { (null, null), ("cid_unknown", null), ("unknown", null), ("cid_unknown", TestSignIn.Kim) })
        {
            var refused = await MeAsync(token: token, person: person);
            Assert.Equal(HttpStatusCode.Unauthorized, refused.Status);
            Assert.DoesNotContain("SHOP", refused.Body);
        }

        // A machine that was withdrawn is nobody's any more.
        Assert.True(_server.Services.GetRequiredService<Machines>().Withdraw(Kim.Id));
        Assert.Equal(HttpStatusCode.Unauthorized, (await MeAsync(token: _token)).Status);
    }

    [Fact]
    public void A_queue_of_the_version_before_keeps_its_tasks_machines_and_projects_and_keeps_who_joined_what_from_then_on()
    {
        var folder = Path.Combine(_root, "before");
        var before = new QueueStore(folder);
        var task = before.Add(Shop, "Add a dark theme", "", "SHOP-1", null).Task;
        var machines = new Machines(before, TimeProvider.System);
        var login = machines.Start("kim-laptop")!;
        Assert.True(machines.Confirm(login.UserCode, Kim));
        Assert.Equal(LoginState.Joined, machines.Redeem(login.DeviceCode).State);
        new Projects(before).Put("SHOP", Shop);
        var file = new SqliteConnectionStringBuilder { DataSource = before.Database, Pooling = false }.ToString();
        using (var connection = new SqliteConnection(file))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE memberships; PRAGMA user_version = 5;";
            command.ExecuteNonQuery();
        }

        var store = new QueueStore(folder);

        Assert.Equal((task.Id, Shop), (Assert.Single(store.List()).Id, Assert.Single(store.List()).Repository));
        Assert.Equal("kim-laptop", Assert.Single(new Machines(store, TimeProvider.System).All()).MachineName);
        Assert.Equal([new Project("SHOP", Shop)], new Projects(store).All());
        var memberships = new Memberships(store);
        Assert.Empty(memberships.Of(Kim.Id).Projects);
        Assert.True(memberships.Join(Kim.Id, "shop"));
        // A second start finds it there, in the version that has it.
        var again = new QueueStore(folder);
        Assert.Equal(["SHOP"], new Memberships(again).Of(Kim.Id).Projects.Select(project => project.Name));
        using (var connection = again.Open())
        using (var version = QueueStore.Command(connection, "PRAGMA user_version"))
        {
            Assert.Equal(6L, (long)version.ExecuteScalar()!);
        }

        Assert.Equal(Path.Combine(folder, "cid-queue.db"), Assert.Single(Directory.EnumerateFiles(folder)));
    }

    [Fact]
    public async Task Join_or_Leave_on_a_project_that_was_removed_meanwhile_says_so_keeps_nothing_and_takes_the_focus_to_the_heading()
    {
        TwoProjects();
        using var pages = Pages(Kim);
        var page = pages.Render<ProjectsPage>();
        var heading = page.Find("#projects-title").GetAttribute("blazor:elementreference");
        Assert.Equal(HttpStatusCode.OK, (await _team.DeleteAsync("/projects/SHOP")).StatusCode);
        var focused = Focused(pages);

        Act(() => page.Find("#join-SHOP").Click());

        Assert.Equal("There is no project SHOP.", page.Find("#said").TextContent);
        Assert.Contains("bad", page.Find("#said").ClassList);
        Assert.Equal(["WEB"], page.FindAll(".project .name").Select(name => name.TextContent));
        Assert.Empty(await NamesOfAsync(TestSignIn.Kim));
        // Its row is gone, and the focus with it to the heading.
        page.WaitForAssertion(() => Assert.Equal(focused + 1, Focused(pages)));
        Assert.Equal(heading, ((ElementReference)pages.JSInterop.Invocations.Last(call => call.Identifier.EndsWith(".focus", StringComparison.Ordinal)).Arguments[0]!).Id);

        // Leave, on one that was removed after it was joined.
        Act(() => page.Find("#join-WEB").Click());
        Assert.Equal(["WEB"], await NamesOfAsync(TestSignIn.Kim));
        Known.Remove("WEB");
        Assert.Equal("Leave WEB", page.Find("#join-WEB").GetAttribute("aria-label"));
        Act(() => page.Find("#join-WEB").Click());
        Assert.Equal("There is no project WEB.", page.Find("#said").TextContent);
        Assert.Equal("No projects yet. An admin adds them.", page.Find("#no-projects").TextContent);
        Assert.Empty(await NamesOfAsync(TestSignIn.Kim));
    }

    [Fact]
    public async Task A_name_that_is_sql_or_no_project_joins_nothing_and_a_person_joins_and_leaves_for_themselves_alone()
    {
        TwoProjects();
        Posted(Shop, "SHOP-1");
        Posted(Web, "WEB-1");
        using var pages = Pages(Kim);
        var page = pages.Render<ProjectsPage>();

        // As a message made by hand would call the page, with any name.
        foreach (var name in new[] { "x'); DROP TABLE tasks;--", "NOPE", "SHOP' OR '1'='1", "%", "" })
        {
            await page.InvokeAsync(() => page.Instance.Join(name));
            page.Render();
            Assert.Equal($"There is no project {name}.", page.Find("#said").TextContent);
            Assert.Empty(await NamesOfAsync(TestSignIn.Kim));
        }

        Assert.Equal(2, Store.List().Count);
        Assert.Equal(["SHOP", "WEB"], Known.All().Select(project => project.Name));

        // A name in another case is the project's, kept as the project is spelled; and only for Kim.
        await page.InvokeAsync(() => page.Instance.Join("shop"));
        Assert.Equal(["SHOP"], await NamesOfAsync(TestSignIn.Kim));
        Assert.Empty(await NamesOfAsync(TestSignIn.Alex));
        // Leaving with a name that is SQL leaves nothing, of Kim's or of anyone's.
        Join(Alex, "SHOP");
        await page.InvokeAsync(() => page.Instance.Leave("SHOP' OR '1'='1"));
        Assert.Equal(["SHOP"], await NamesOfAsync(TestSignIn.Kim));
        Assert.Equal(["SHOP"], await NamesOfAsync(TestSignIn.Alex));
        // Kim's leaving is Kim's alone.
        await page.InvokeAsync(() => page.Instance.Leave("SHOP"));
        Assert.Empty(await NamesOfAsync(TestSignIn.Kim));
        Assert.Equal(["SHOP"], await NamesOfAsync(TestSignIn.Alex));
    }

    [Fact]
    public async Task An_address_that_would_be_markup_or_a_script_stands_as_text_in_the_sentence_of_a_task_not_on_ones_machine()
    {
        const string hostile = "javascript:alert(1)//\"><img src=x onerror=alert(1)>";
        Assert.Equal(HttpStatusCode.Created, (await _team.PutAsync("/projects/SHOP", new StringContent(JsonSerializer.Serialize(new { repository = hostile }), Encoding.UTF8, "application/json"))).StatusCode);
        var created = await _team.PostAsync("/tasks", new StringContent("""{ "project": "SHOP", "title": "Add a greeting" }""", Encoding.UTF8, "application/json"));
        var task = JsonSerializer.Deserialize<QueueTask>(await created.Content.ReadAsStringAsync(), Json.Line)!;
        Assert.Equal(hostile, task.Repository);
        await KimsMachineAsync("tools");
        Join(Kim, "SHOP");
        using var pages = Pages(Kim);

        var page = pages.Render<Home>();

        var card = page.Find($"#task-{task.Id}");
        Assert.Empty(card.QuerySelectorAll("a, img, script, [href], [src], [onerror]"));
        Assert.Equal($"Not on your machine: clone {hostile} and add it with cid repos add.", card.QuerySelector(".not-here")!.TextContent);
        Assert.Empty(page.FindAll(".start img, .start script"));
        Assert.Contains("&lt;img src=x onerror=alert(1)&gt;", page.Markup);

        // As the page is sent to a browser, before anything is drawn in it.
        var kim = _server.CreateClient();
        kim.DefaultRequestHeaders.Add(TestSignIn.Header, TestSignIn.Kim);
        var html = await kim.GetStringAsync("/");
        Assert.Contains("Not on your machine: clone javascript:alert(1)//", html);
        Assert.DoesNotContain("<img src=x", html);
        Assert.Contains("&lt;img src=x onerror=alert(1)&gt;", html);
    }

    [Fact]
    public async Task What_the_runner_says_reads_nothing_of_the_memberships_while_a_change_of_a_task_and_the_tick_read_them_anew()
    {
        TwoProjects();
        var runner = await KimsMachineAsync("shop", "web");
        Posted(Shop, "SHOP-1");
        Posted(Web, "WEB-1");
        Join(Kim, "SHOP");
        var clock = new Clock();
        using var pages = Pages(Kim);
        pages.Services.AddSingleton<TimeProvider>(clock);
        var page = pages.Render<Home>();
        Assert.Equal(["SHOP-1"], Keys(page));
        // WEB joined behind the server's back: written into the file, and nobody told. A page that reads the memberships sees it.
        using (var connection = Store.Open()) QueueStore.Execute(connection, "INSERT INTO memberships (person, project) VALUES ($person, 'WEB')", ("$person", Kim.Id));
        var heard = 0;
        void Heard(string person)
        {
            if (person == Kim.Id) Interlocked.Increment(ref heard);
        }

        Runners.Changed += Heard;
        try
        {
            // Every kind of message a runner sends many times while its runs work.
            for (var round = 1; round <= 10; round++)
            {
                await runner.RunAsync($"run-{round}", RunStatus.Running);
                await runner.ChatAsync($"run-{round}", 0, "I read the code.");
                await runner.JournalAsync($"run-{round}", new JournalEntry { Time = DateTimeOffset.UtcNow, Stage = StageId.Analysis, Text = "Read the code." });
                await runner.DiffAsync($"run-{round}", new RunDiff());
            }

            // The last shows in the list: the page went through all that came before it. The page hears of
            // each before this test does, so the count is waited for as well.
            await runner.RunAsync("run-last", RunStatus.Running);
            page.WaitForAssertion(() => Assert.Single(page.FindAll("a[href='/runs/run-last']")));
            await Waiting.UntilAsync(() => Volatile.Read(ref heard) == 41, "the runner to have said all 41");
        }
        finally
        {
            Runners.Changed -= Heard;
        }

        // Drawn anew 41 times, each without reading the memberships: for the page, WEB is not joined.
        Assert.Equal(["SHOP-1"], Keys(page));
        Assert.Equal("In the queue: SHOP 1", page.Find("#queue-title").TextContent);

        // The tick, twice a minute, reads them.
        clock.Tick();
        page.WaitForAssertion(() => Assert.Equal(["SHOP-1", "WEB-1"], Keys(page)));
        Assert.Equal("In the queue: SHOP, WEB 2", page.Find("#queue-title").TextContent);

        // And so does a change of a task: WEB is left behind the server's back again, and a task comes in.
        using (var connection = Store.Open()) QueueStore.Execute(connection, "DELETE FROM memberships WHERE project = 'WEB'");
        Assert.Equal(HttpStatusCode.Created, (await _team.PostAsync("/tasks", new StringContent($$"""{ "repository": "{{Shop}}", "key": "SHOP-2", "title": "Pay by invoice" }""", Encoding.UTF8, "application/json"))).StatusCode);
        page.WaitForAssertion(() => Assert.Equal(["SHOP-1", "SHOP-2"], Keys(page)));
    }

    [Fact]
    public async Task What_is_joined_in_another_tab_while_the_start_page_reads_for_the_first_time_shows_on_it_at_once()
    {
        TwoProjects();
        await KimsMachineAsync("shop", "web");
        Posted(Shop, "SHOP-1");
        Posted(Web, "WEB-1");
        var memberships = _server.Services.GetRequiredService<Memberships>();
        var clock = new Clock();
        var joined = false;
        // The start page asks for the time while it reads what it shows, after it read what Kim joined:
        // just then, Kim joins SHOP in another tab, whose circuit is another thread.
        clock.AtNextNow(() => joined = Task.Run(() => memberships.Join(Kim.Id, "SHOP")).GetAwaiter().GetResult());
        using var pages = Pages(Kim);
        pages.Services.AddSingleton<TimeProvider>(clock);

        var page = pages.Render<Home>();

        Assert.True(joined);
        // At once, and not at the tick, which this clock never gives.
        page.WaitForAssertion(() => Assert.Equal(["SHOP-1"], Keys(page)));
        Assert.Equal("In the queue: SHOP 1", page.Find("#queue-title").TextContent);
    }

    [Fact]
    public void The_queue_lists_what_the_machine_serves_while_nothing_is_joined_and_with_projects_joined_those_also_where_the_machine_has_them_not()
    {
        Project[] all = [new("SHOP", Shop), new("WEB", Web)];
        // SHOP, WEB, tools of no project, and elsewhere of no project, which the machine does not serve.
        string[] addresses = [.. new[] { Shop, Web, Tools, "https://github.com/team/elsewhere.git" }.Select(Remotes.Normal)];
        var everything = new HashSet<string> { Remotes.Normal(Shop), Remotes.Normal(Web), Remotes.Normal(Tools) };
        var withoutShop = new HashSet<string> { Remotes.Normal(Web), Remotes.Normal(Tools) };

        // Nothing joined: what the machine serves, whatever its project.
        var nothing = new Joined([], all);
        Assert.Equal([true, true, true, false], addresses.Select(address => nothing.Lists(address, everything)));
        Assert.Equal([false, false, false, false], addresses.Select(address => nothing.Lists(address, new HashSet<string>())));

        // SHOP joined: SHOP, and what the machine serves of no project; not WEB, whose project is not joined.
        var shop = new Joined([all[0]], all);
        Assert.Equal([true, false, true, false], addresses.Select(address => shop.Lists(address, everything)));
        // SHOP also where the machine has it not, or where there is no machine.
        Assert.Equal([true, false, true, false], addresses.Select(address => shop.Lists(address, withoutShop)));
        Assert.Equal([true, false, false, false], addresses.Select(address => shop.Lists(address, new HashSet<string>())));
    }

    [Fact]
    public void Matching_tasks_and_runs_to_projects_touches_each_project_once_and_each_repository_of_the_machine_once_a_drawing()
    {
        var all = new Touched<Project>([.. Enumerable.Range(0, 1000).Select(number => new Project($"P{number}", $"https://github.com/team/p{number}.git"))]);
        var joined = new Touched<Project>([.. all.Items.Take(10)]);
        var served = new Touched<ServedRepository>([.. Enumerable.Range(0, 50).Select(number => Served($"p{number}"))]);

        var of = new Joined(joined, all);
        Assert.Equal((1000, 10), (all.Touches, joined.Touches));

        // 5000 tasks: p0 to p9 are joined, p10 to p999 are projects that are not, the rest are of no project.
        var machine = served.Items.Select(repository => repository.Remote).ToHashSet();
        var shown = 0;
        for (var task = 0; task < 5000; task++)
        {
            var address = Remotes.Normal($"https://github.com/team/p{task % 1200}.git");
            if (of.Shows(address)) shown++;
            _ = (of.Lists(address, machine), of.Holds(address), of.OfAnyProject(address), of.JoinedProjectOf(address));
        }

        // 300 runs, in p0 to p59, of which the machine serves p0 to p49.
        var shows = of.ShowsRuns(served);
        var runs = Enumerable.Range(0, 300).Count(number => shows(new RunReport { Repository = $"p{number % 60}" }));

        // No project was touched again for a task, nor a repository of the machine for a run.
        Assert.Equal((1000, 10, 50), (all.Touches, joined.Touches, served.Touches));
        Assert.Equal(Enumerable.Range(0, 5000).Count(task => task % 1200 < 10 || task % 1200 >= 1000), shown);
        Assert.Equal(Enumerable.Range(0, 300).Count(number => number % 60 < 10 || number % 60 >= 50), runs);
    }

    [Fact]
    public void Whatever_is_joined_left_removed_and_added_again_each_person_has_joined_what_the_steps_say_and_nothing_that_is_gone()
    {
        string[] people = [Kim.Id, Alex.Id];
        string[] names = ["SHOP", "web", "Api"];

        // A step: join, leave, remove the project, or add it again; by whom; which project; and its name in capitals or not.
        Gen.Select(Gen.Int[0, 3], Gen.Int[0, 1], Gen.Int[0, 2], Gen.Bool).Array[1, 16].Sample(steps =>
        {
            var store = new QueueStore(Path.Combine(_root, "model", Guid.NewGuid().ToString("N")[..8]));
            var projects = new Projects(store);
            var memberships = new Memberships(store);
            foreach (var name in names) projects.Put(name, $"https://github.com/team/{name.ToLowerInvariant()}.git");
            var there = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
            var model = people.ToDictionary(person => person, _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase));

            foreach (var (act, who, which, capitals) in steps)
            {
                var (person, name) = (people[who], names[which]);
                var asked = capitals ? name.ToUpperInvariant() : name.ToLowerInvariant();
                switch (act)
                {
                    case 0:
                        Assert.Equal(there.Contains(name), memberships.Join(person, asked));
                        if (there.Contains(name)) model[person].Add(name);
                        break;
                    case 1:
                        Assert.Equal(there.Contains(name), memberships.Leave(person, asked));
                        model[person].Remove(name);
                        break;
                    case 2:
                        Assert.Equal(there.Contains(name), projects.Remove(asked) is not null);
                        there.Remove(name);
                        foreach (var joined in model.Values) joined.Remove(name);
                        break;
                    default:
                        projects.Put(name, $"https://github.com/team/{name.ToLowerInvariant()}.git");
                        there.Add(name);
                        break;
                }

                foreach (var one in people)
                {
                    var joined = memberships.Of(one).Projects.Select(project => project.Name).ToList();
                    // As the projects are spelled, by their names, and never one that is not there.
                    Assert.Equal(model[one].Order(StringComparer.OrdinalIgnoreCase), joined);
                    Assert.All(joined, project => Assert.Contains(project, there));
                }
            }
        }, iter: 60, threads: 1);
    }

    /// <summary>The time of the system, with the tick of the pages coming only when the test says so.</summary>
    private sealed class Clock : TimeProvider
    {
        private readonly List<Action> _ticks = [];
        private Action? _now;

        /// <summary>Does something once, the next time the time is asked for.</summary>
        public void AtNextNow(Action action) => _now = action;

        public override DateTimeOffset GetUtcNow()
        {
            Interlocked.Exchange(ref _now, null)?.Invoke();
            return base.GetUtcNow();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_ticks) _ticks.Add(() => callback(state));
            return new Still();
        }

        public void Tick()
        {
            Action[] ticks;
            lock (_ticks) ticks = [.. _ticks];
            foreach (var tick in ticks) tick();
        }

        private sealed class Still : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>Items that count how often one of them was handed out to whoever goes through them.</summary>
    private sealed class Touched<T>(IReadOnlyList<T> items) : IEnumerable<T>
    {
        public IReadOnlyList<T> Items => items;

        public int Touches { get; private set; }

        public IEnumerator<T> GetEnumerator()
        {
            foreach (var item in items)
            {
                Touches++;
                yield return item;
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
