using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Bunit;
using ConsiderItDone.Core;
using ConsiderItDone.Queue.Components.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using static ConsiderItDone.Queue.Tests.Acting;

namespace ConsiderItDone.Queue.Tests;

/// <summary>A machine joins the server with cid login, and asks as its developer from then on.</summary>
public sealed class LoginTests : IDisposable
{
    private const string Token = "s3cret";
    private const string Server = "http://localhost";
    private const string Shop = "https://github.com/team/shop.git";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "cid-tests", Guid.NewGuid().ToString("N")[..8]);
    private readonly Clock _clock = new();
    private readonly WebApplicationFactory<Program> _server;
    private readonly HttpClient _http;

    public LoginTests()
    {
        _server = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("CID_QUEUE_TOKEN", Token);
            builder.UseSetting("CID_QUEUE_DATA", Path.Combine(_root, "queue"));
            TestSignIn.Use(builder);
            builder.ConfigureTestServices(services => services.AddSingleton<TimeProvider>(_clock));
        });
        _http = _server.CreateClient();
    }

    private Machines Machines => _server.Services.GetRequiredService<Machines>();

    private static readonly Person Alex = TestSignIn.Person(TestSignIn.Alex);
    private static readonly Person Kim = TestSignIn.Person(TestSignIn.Kim);

    /// <summary>A clock the test sets.</summary>
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 19, 10, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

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

    /// <summary>Logs a machine in as cid does, with the developer confirming the code on the way.</summary>
    private async Task<LoggedIn> JoinAsync(Person person, string machine)
    {
        var started = await QueueLogin.StartAsync(_http, Server, machine, default);
        Assert.True(Machines.Confirm(started.UserCode, person));
        return (await QueueLogin.WaitAsync(_http, Server, started, TimeProvider.System, default))!;
    }

    private HttpClient As(string token)
    {
        var http = _server.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http;
    }

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<QueueTask> TaskAsync(HttpResponseMessage answer) =>
        JsonSerializer.Deserialize<QueueTask>(await answer.Content.ReadAsStringAsync(), Json.Line)!;

    [Fact]
    public async Task A_machine_asks_for_a_code_waits_until_it_is_confirmed_and_gets_its_token_once()
    {
        var started = await QueueLogin.StartAsync(_http, Server, "alex-laptop", default);

        // The code is one to read out and type, and the page it is confirmed on is of this server.
        Assert.Matches("^[BCDFGHJKLMNPQRSTVWXZ]{4}-[BCDFGHJKLMNPQRSTVWXZ]{4}$", started.UserCode);
        Assert.Equal($"{Server}/login/device", started.VerificationUri);
        Assert.Equal($"{Server}/login/device?code={started.UserCode}", started.VerificationUriComplete);
        Assert.Equal(600, started.ExpiresIn);

        // Nobody confirmed it yet: the machine is told to wait.
        var waiting = await _http.PostAsync("/login/token", Body($$"""{ "device_code": "{{started.DeviceCode}}" }"""));
        Assert.Equal(HttpStatusCode.Accepted, waiting.StatusCode);
        Assert.Equal("alex-laptop", Machines.Waiting(started.UserCode.ToLowerInvariant().Replace("-", " "))!.MachineName);

        Assert.True(Machines.Confirm(started.UserCode, Alex));
        var joined = await QueueLogin.WaitAsync(_http, Server, started, TimeProvider.System, default);

        Assert.StartsWith("cid_", joined!.Token);
        Assert.Equal("Alex Example", joined.Name);
        Assert.Equal(("alex-laptop", "Alex Example"), (Machines.Get(Alex.Id)!.MachineName, Machines.Get(Alex.Id)!.FullName));
        // The token is handed out once, and the server keeps only its hash.
        Assert.Equal(HttpStatusCode.Gone, (await _http.PostAsync("/login/token", Body($$"""{ "device_code": "{{started.DeviceCode}}" }"""))).StatusCode);
        Assert.False(Machines.Confirm(started.UserCode, Kim));
        Assert.DoesNotContain(joined.Token, await File.ReadAllBytesAsync(Path.Combine(_root, "queue", "cid-queue.db")) is var file ? Encoding.Latin1.GetString(file) : "");
        Assert.Equal(HttpStatusCode.OK, (await As(joined.Token).GetAsync("/tasks")).StatusCode);
    }

    [Fact]
    public async Task A_code_that_is_not_confirmed_in_ten_minutes_is_gone()
    {
        var started = await QueueLogin.StartAsync(_http, Server, "alex-laptop", default);

        _clock.Now += Machines.Patience + TimeSpan.FromSeconds(1);

        Assert.Null(Machines.Waiting(started.UserCode));
        Assert.False(Machines.Confirm(started.UserCode, Alex));
        Assert.Null(await QueueLogin.WaitAsync(_http, Server, started, TimeProvider.System, default));
        Assert.Equal(HttpStatusCode.Gone, (await _http.PostAsync("/login/token", Body("""{ "device_code": "never" }"""))).StatusCode);
    }

    [Fact]
    public async Task With_the_token_of_a_machine_a_task_is_taken_given_back_and_done_as_its_developer()
    {
        var team = As(Token);
        var alex = As((await JoinAsync(Alex, "alex-laptop")).Token);
        var kim = As((await JoinAsync(Kim, "kim-laptop")).Token);
        var task = await TaskAsync(await team.PostAsync("/tasks", Body($$"""{ "repository": "{{Shop}}", "title": "Add a greeting" }""")));

        // Whoever the body names, and without naming anyone: it is Alex who takes it.
        var taken = await TaskAsync(await alex.PostAsync($"/tasks/{task.Id}/take", Body("""{ "by": "Kim Example", "run_id": "run-1" }""")));
        Assert.Equal((QueueTaskStatus.Taken, "Alex Example", Alex.Id), (taken.Status, taken.TakenBy, taken.Person));

        // Kim can neither give it back nor mark it done, under Alex's name neither.
        Assert.Equal(HttpStatusCode.Conflict, (await kim.PostAsync($"/tasks/{task.Id}/release", Body("""{ "by": "Alex Example" }"""))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await kim.PostAsync($"/tasks/{task.Id}/done", Body("{}"))).StatusCode);

        var done = await alex.PostAsync($"/tasks/{task.Id}/done", Body("""{ "by": "whatever git says", "run_id": "run-1", "pr_url": "https://github.com/team/shop/pull/1" }"""));
        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        Assert.Equal(QueueTaskStatus.Done, (await TaskAsync(done)).Status);

        // A task taken under one's name with the token of the team, before the machine was joined, is still one's own.
        var old = await TaskAsync(await team.PostAsync("/tasks", Body($$"""{ "repository": "{{Shop}}", "title": "Another" }""")));
        await team.PostAsync($"/tasks/{old.Id}/take", Body("""{ "by": "Alex" }"""));
        Assert.Equal(HttpStatusCode.Conflict, (await kim.PostAsync($"/tasks/{old.Id}/release", Body("""{ "by": "Kim" }"""))).StatusCode);
        var back = await alex.PostAsync($"/tasks/{old.Id}/release", Body("""{ "by": "Alex" }"""));
        Assert.Equal((HttpStatusCode.OK, QueueTaskStatus.Open), (back.StatusCode, (await TaskAsync(back)).Status));
        Assert.Null((await TaskAsync(await alex.PostAsync($"/tasks/{old.Id}/take", Body("{}")))).RunId);
    }

    [Fact]
    public async Task A_login_on_another_machine_takes_the_place_of_the_one_before_and_a_withdrawn_token_is_refused()
    {
        var first = await JoinAsync(Alex, "alex-laptop");
        var second = await JoinAsync(Alex, "alex-new-laptop");

        Assert.Equal(HttpStatusCode.Unauthorized, (await As(first.Token).GetAsync("/tasks")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await As(second.Token).GetAsync("/tasks")).StatusCode);
        Assert.Equal("alex-new-laptop", Assert.Single(Machines.All()).MachineName);
        Assert.Equal(_clock.Now, Machines.Get(Alex.Id)!.SeenAt);

        Assert.True(Machines.Withdraw(Alex.Id));

        Assert.Equal(HttpStatusCode.Unauthorized, (await As(second.Token).GetAsync("/tasks")).StatusCode);
        Assert.False(Machines.Withdraw(Alex.Id));
        // What only looks like a token of a machine is refused as any other.
        Assert.Equal(HttpStatusCode.Unauthorized, (await As("cid_" + new string('A', 43)).GetAsync("/tasks")).StatusCode);
    }

    [Fact]
    public async Task Only_so_many_logins_wait_at_once_and_the_name_of_a_machine_is_kept_short()
    {
        var started = await QueueLogin.StartAsync(_http, Server, "line one\nline two " + new string('x', 100), default);
        Assert.Equal(64, Machines.Waiting(started.UserCode)!.MachineName.Length);
        Assert.DoesNotContain('\n', Machines.Waiting(started.UserCode)!.MachineName);

        for (var i = 1; i < Machines.MostWaiting; i++) Assert.NotNull(Machines.Start("m"));
        var refused = await _http.PostAsync("/login/start", Body("""{ "machine": "one too many" }"""));
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);

        // Those that are too old make room.
        _clock.Now += Machines.Patience + TimeSpan.FromSeconds(1);
        Assert.NotNull(Machines.Start("m"));
    }

    [Theory]
    [InlineData("https://cid.example.com/", "https://cid.example.com")]
    [InlineData(" http://localhost:5080 ", "http://localhost:5080")]
    [InlineData("http://127.0.0.1:5080", "http://127.0.0.1:5080")]
    [InlineData("http://cid.example.com", null)]
    [InlineData("cid.example.com", null)]
    [InlineData("ftp://cid.example.com", null)]
    public void A_token_is_asked_for_over_https_or_on_this_machine_only(string typed, string? address) =>
        Assert.Equal(address, QueueLogin.Address(typed));

    [Fact]
    public void A_queue_of_the_version_before_keeps_its_tasks_and_gets_the_new_tables()
    {
        var folder = Path.Combine(_root, "before");
        Directory.CreateDirectory(folder);
        var file = new SqliteConnectionStringBuilder { DataSource = Path.Combine(folder, "cid-queue.db"), Pooling = false }.ToString();
        using (var connection = new SqliteConnection(file))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = """
                CREATE TABLE tasks (
                    id TEXT PRIMARY KEY, repository TEXT NOT NULL, title TEXT NOT NULL, text TEXT NOT NULL, key TEXT NOT NULL, link TEXT,
                    status TEXT NOT NULL CHECK (status IN ('open', 'taken', 'done')),
                    taken_by TEXT, taken_at TEXT, run_id TEXT, pr_url TEXT, created_at TEXT NOT NULL);
                INSERT INTO tasks VALUES ('b', 'r', 'Second', '', 'GH-2', NULL, 'taken', 'Alex', '2026-12-01T10:00:00.0000000Z', 'run', NULL, '2026-12-01T09:00:00.0000000Z');
                INSERT INTO tasks VALUES ('a', 'r', 'First', 'text', 'GH-1', 'https://example.com/1', 'open', NULL, NULL, NULL, NULL, '2026-12-01T08:00:00.0000000Z');
                PRAGMA user_version = 1;
                """;
            command.ExecuteNonQuery();
        }

        var store = new QueueStore(folder);

        Assert.Equal(["First", "Second"], store.List().Select(task => task.Title));
        var second = store.Get("b")!;
        Assert.Equal((QueueTaskStatus.Taken, "Alex", "run", null), (second.Status, second.TakenBy, second.RunId, second.Person));
        Assert.Equal("https://example.com/1", store.Get("a")!.Link);
        Assert.NotNull(new Machines(store, TimeProvider.System).Start("m"));
        // A second start finds everything there.
        Assert.Equal(2, new QueueStore(folder).List().Count);
    }

    // ---- The pages ----------------------------------------------------------------------------

    private BunitContext Pages(Person person)
    {
        var pages = new BunitContext();
        pages.JSInterop.Mode = JSRuntimeMode.Loose;
        pages.Services.AddSingleton(Machines);
        var signedIn = SignIn.Principal(person).Claims.ToArray();
        pages.AddAuthorization().SetAuthorized(person.Name).SetClaims(signedIn);
        return pages;
    }

    [Fact]
    public async Task The_page_of_the_code_shows_which_machine_asks_and_joins_it_when_confirmed()
    {
        await JoinAsync(Alex, "alex-laptop");
        var started = await QueueLogin.StartAsync(_http, Server, "alex-new-laptop", default);
        using var pages = Pages(Alex);

        // The address cid opens has the code in it.
        var addresses = pages.Services.GetRequiredService<Microsoft.AspNetCore.Components.NavigationManager>();
        addresses.NavigateTo(addresses.GetUriWithQueryParameter("code", started.UserCode));
        var page = pages.Render<Device>();

        Assert.Contains("alex-new-laptop", page.Find("#found").TextContent);
        Assert.Contains("asks to join as Alex Example", page.Find("#found").TextContent);
        Assert.Contains("takes the place of alex-laptop", page.Find("#found").TextContent);
        Act(() => page.Find("#confirm").Click());

        Assert.Contains("alex-new-laptop is joined as Alex Example", page.Find("#joined").TextContent);
        Assert.NotNull(await QueueLogin.WaitAsync(_http, Server, started, TimeProvider.System, default));
        Assert.Equal("alex-new-laptop", Machines.Get(Alex.Id)!.MachineName);
    }

    [Fact]
    public void The_page_of_the_code_says_when_no_login_waits_under_what_was_typed()
    {
        using var pages = Pages(Kim);
        var page = pages.Render<Device>();
        Assert.Empty(page.FindAll("#unknown"));

        Act(() => page.Find("#code").Input("BBBB-BBBB"));
        page.Find("form").Submit();

        Assert.Contains("No login waits under that code", page.Find("#unknown").TextContent);
        Assert.Empty(page.FindAll("#confirm"));
    }

    [Fact]
    public void The_look_of_the_pages_is_chosen_from_three_on_the_page_of_ones_machine_and_kept_by_the_browser()
    {
        using var pages = Pages(Kim);
        var page = pages.Render<MachinePage>();

        // One group with a name, three choices with theirs, and the system's look at first.
        Assert.Equal(("FIELDSET", "Appearance"), (page.Find("#appearance").TagName, page.Find("#appearance legend").TextContent));
        Assert.Equal(["System", "Light", "Dark"], page.FindAll("#appearance label").Select(choice => choice.TextContent.Trim()));
        Assert.All(page.FindAll("#appearance input"), choice => Assert.Equal(("radio", "theme"), (choice.GetAttribute("type"), choice.GetAttribute("name"))));
        Assert.Equal("theme-system", Assert.Single(page.FindAll("#appearance input"), choice => choice.HasAttribute("checked")).Id);

        page.Find("#theme-dark").Change("dark");

        // The browser is told, and the page says what is chosen.
        Assert.Equal("dark", pages.JSInterop.Invocations.Last(call => call.Identifier == "cid.setTheme").Arguments[0]);
        Assert.Equal("theme-dark", Assert.Single(page.FindAll("#appearance input"), choice => choice.HasAttribute("checked")).Id);
        page.Find("#theme-system").Change("system");
        Assert.Equal("system", pages.JSInterop.Invocations.Last(call => call.Identifier == "cid.setTheme").Arguments[0]);

        // A browser that kept a choice: the page shows it. Something that is none of the three counts as the system.
        using var chosen = Pages(Kim);
        chosen.JSInterop.Setup<string?>("cid.theme").SetResult("light");
        var again = chosen.Render<MachinePage>();
        again.WaitForAssertion(() => Assert.Equal("theme-light", Assert.Single(again.FindAll("#appearance input"), choice => choice.HasAttribute("checked")).Id));
        using var odd = Pages(Kim);
        odd.JSInterop.Setup<string?>("cid.theme").SetResult("sepia");
        Assert.Equal("theme-system", Assert.Single(odd.Render<MachinePage>().FindAll("#appearance input"), choice => choice.HasAttribute("checked")).Id);
    }

    [Fact]
    public void The_switch_for_notifications_asks_the_browser_only_when_it_is_turned_on_and_goes_back_when_the_browser_refuses()
    {
        using var pages = Pages(Kim);
        pages.JSInterop.Setup<string?>("cid.notify.ask").SetResult("on");
        var page = pages.Render<MachinePage>();

        // Off at first, with a name, and nothing was asked of the browser by itself.
        var toggle = page.Find("#notifications #notify");
        Assert.Equal(("Notifications", "checkbox", "switch", false, false),
            (page.Find("#notifications legend").TextContent, toggle.GetAttribute("type"), toggle.GetAttribute("role"), toggle.HasAttribute("checked"), toggle.HasAttribute("disabled")));
        Assert.Equal("Tell me when a run needs me", toggle.ParentElement!.TextContent.Trim());
        Assert.Equal("notify-says", toggle.GetAttribute("aria-describedby"));
        Assert.DoesNotContain(pages.JSInterop.Invocations, call => call.Identifier == "cid.notify.ask");

        // Turned on: the browser is asked, allows, and the switch stays on.
        page.Find("#notify").Change(true);
        Assert.Single(pages.JSInterop.Invocations, call => call.Identifier == "cid.notify.ask");
        Assert.True(page.Find("#notify").HasAttribute("checked"));
        Assert.Contains("while a tab of these pages is open", page.Find("#notify-says").TextContent);

        // Turned off: kept at once, without asking.
        page.Find("#notify").Change(false);
        Assert.Single(pages.JSInterop.Invocations, call => call.Identifier == "cid.notify.off");
        Assert.False(page.Find("#notify").HasAttribute("checked"));

        // A browser that refuses: the switch goes back to off, and the page says where they are allowed again.
        using var refusing = Pages(Kim);
        refusing.JSInterop.Setup<string?>("cid.notify.ask").SetResult("blocked");
        var refused = refusing.Render<MachinePage>();
        refused.Find("#notify").Change(true);
        Assert.False(refused.Find("#notify").HasAttribute("checked"));
        Assert.Contains("The browser blocks notifications for this site.", refused.Find("#notify-says").TextContent);
        Assert.Contains("site settings of the browser", refused.Find("#notify-says").TextContent);

        // One that kept the switch on shows it on; one that blocks them since shows it off; one without notifications cannot be asked.
        using var kept = Pages(Kim);
        kept.JSInterop.Setup<string?>("cid.notify.state").SetResult("on");
        var on = kept.Render<MachinePage>();
        on.WaitForAssertion(() => Assert.True(on.Find("#notify").HasAttribute("checked")));
        using var blocking = Pages(Kim);
        blocking.JSInterop.Setup<string?>("cid.notify.state").SetResult("blocked");
        var blocked = blocking.Render<MachinePage>();
        blocked.WaitForAssertion(() => Assert.Contains("blocks notifications", blocked.Find("#notify-says").TextContent));
        Assert.False(blocked.Find("#notify").HasAttribute("checked"));
        using var without = Pages(Kim);
        without.JSInterop.Setup<string?>("cid.notify.state").SetResult("none");
        var none = without.Render<MachinePage>();
        none.WaitForAssertion(() => Assert.True(none.Find("#notify").HasAttribute("disabled")));
        Assert.Equal("This browser has no notifications.", none.Find("#notify-says").TextContent);
    }

    [Fact]
    public async Task A_developer_sees_and_withdraws_their_machine_and_an_admin_everyones()
    {
        await JoinAsync(Alex, "alex-laptop");
        var kims = await JoinAsync(Kim, "kim-laptop");

        // Kim sees one machine, her own.
        using (var pages = Pages(Kim))
        {
            var page = pages.Render<MachinePage>();
            Assert.Contains("kim-laptop", page.Markup);
            Assert.DoesNotContain("alex-laptop", page.Markup);
            Assert.DoesNotContain("Everyone", page.Markup);
        }

        // Alex, an admin, sees both, and withdraws Kim's: its token stops working.
        using (var pages = Pages(Alex))
        {
            var page = pages.Render<MachinePage>();
            Assert.Contains("Everyone's machines", page.Markup);
            Act(() => page.Find("button[aria-label='Withdraw kim-laptop']").Click());
            Assert.DoesNotContain("kim-laptop", page.Markup);
            Assert.Contains("alex-laptop", page.Markup);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await As(kims.Token).GetAsync("/tasks")).StatusCode);
        using (var pages = Pages(Kim))
        {
            Assert.Contains("No machine is joined. Run cid login http://localhost", pages.Render<MachinePage>().Find("#none").TextContent);
        }
    }
}
