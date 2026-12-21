using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ConsiderItDone.Core;
using CsCheck;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace ConsiderItDone.Queue.Tests;

/// <summary>The projects of the server: a sender of tasks names one, or only a key of one, instead of the clone address.</summary>
public sealed class ProjectsTests : IDisposable
{
    private const string Token = "s3cret";
    private const string Server = "http://localhost";
    private const string Shop = "https://github.com/team/shop.git";
    private const string Web = "https://github.com/team/web.git";
    private const string Hostile = "x'); DROP TABLE tasks;--";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "cid-tests", Guid.NewGuid().ToString("N")[..8]);
    private readonly List<WebApplicationFactory<Program>> _servers = [];
    private HttpClient _http;

    public ProjectsTests()
    {
        _http = Start();
    }

    private string Data => Path.Combine(_root, "queue");

    private WebApplicationFactory<Program> Running => _servers[^1];

    /// <summary>A queue on the folder of this test, and a client that brings the token of the team.</summary>
    private HttpClient Start()
    {
        _servers.Add(new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("CID_QUEUE_TOKEN", Token);
            builder.UseSetting("CID_QUEUE_DATA", Data);
            TestSignIn.Use(builder);
        }));
        return As(Token);
    }

    public void Dispose()
    {
        foreach (var server in _servers) server.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private HttpClient As(string token)
    {
        var http = Running.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http;
    }

    /// <summary>Logs a machine in as cid does, with the developer confirming the code on the way; the client brings its token.</summary>
    private async Task<HttpClient> JoinAsync(string who, string machine)
    {
        var bare = Running.CreateClient();
        var started = await QueueLogin.StartAsync(bare, Server, machine, default);
        Assert.True(Running.Services.GetRequiredService<Machines>().Confirm(started.UserCode, TestSignIn.Person(who)));
        return As((await QueueLogin.WaitAsync(bare, Server, started, TimeProvider.System, default))!.Token);
    }

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<T> Read<T>(HttpResponseMessage response) =>
        JsonSerializer.Deserialize<T>(await response.Content.ReadAsStringAsync(), Json.Line)!;

    private Task<HttpResponseMessage> PutAsync(string name, string repository, HttpClient? http = null) =>
        (http ?? _http).PutAsync($"/projects/{Uri.EscapeDataString(name)}", Body(JsonSerializer.Serialize(new { repository })));

    private async Task<List<Project>> ProjectsAsync(HttpClient? http = null) => await Read<List<Project>>(await (http ?? _http).GetAsync("/projects"));

    private async Task<List<QueueTask>> TasksAsync() => await Read<List<QueueTask>>(await _http.GetAsync("/tasks"));

    private async Task ShopAndWebAsync()
    {
        Assert.Equal(HttpStatusCode.Created, (await PutAsync("SHOP", Shop)).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await PutAsync("WEB", Web)).StatusCode);
    }

    /// <summary>The answer to a task of a project the server does not know.</summary>
    private sealed class Unknown
    {
        public string Error { get; set; } = "";
        public List<string>? Projects { get; set; }
    }

    [Fact]
    public async Task An_admin_puts_a_project_replaces_it_in_any_case_and_removes_it()
    {
        Assert.Empty(await ProjectsAsync());

        var put = await PutAsync("SHOP", $"  {Shop} ");
        Assert.Equal(HttpStatusCode.Created, put.StatusCode);
        Assert.Equal(new Project("SHOP", Shop), await Read<Project>(put));
        Assert.Equal([new Project("SHOP", Shop)], await ProjectsAsync());

        // Under the same name in other letters it is the same project, with another address.
        var replaced = await PutAsync("shop", "git@github.com:team/shop-2.git");
        Assert.Equal(HttpStatusCode.OK, replaced.StatusCode);
        Assert.Equal([new Project("shop", "git@github.com:team/shop-2.git")], await ProjectsAsync());

        await PutAsync("WEB", Web);
        await PutAsync("api_2", "https://github.com/team/api.git");
        Assert.Equal(["api_2", "shop", "WEB"], (await ProjectsAsync()).Select(project => project.Name));

        var removed = await _http.DeleteAsync("/projects/Shop");
        Assert.Equal(HttpStatusCode.OK, removed.StatusCode);
        Assert.Equal(new Project("shop", "git@github.com:team/shop-2.git"), await Read<Project>(removed));
        Assert.Equal(["api_2", "WEB"], (await ProjectsAsync()).Select(project => project.Name));

        var again = await _http.DeleteAsync("/projects/Shop");
        Assert.Equal(HttpStatusCode.NotFound, again.StatusCode);
        Assert.Contains("There is no project Shop.", await again.Content.ReadAsStringAsync());

        // The longest name there may be has 64 letters.
        var longest = new string('a', 64);
        Assert.Equal(HttpStatusCode.Created, (await PutAsync(longest, Shop)).StatusCode);
        Assert.Contains(new Project(longest, Shop), await ProjectsAsync());
    }

    [Theory]
    [InlineData("-shop")]
    [InlineData("my shop")]
    [InlineData("shöp")]
    [InlineData("a.b")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")] // 65 letters
    public async Task A_project_of_a_name_no_key_could_have_is_refused(string name)
    {
        var refused = await PutAsync(name, Shop);

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("SHOP for SHOP-123", await refused.Content.ReadAsStringAsync());
        Assert.Empty(await ProjectsAsync());
    }

    [Theory]
    [InlineData("")]
    [InlineData("{}")]
    [InlineData("""{ "repository": "  " }""")]
    [InlineData("""{ "repository": "https://github.com/team/shop.git\nsecond line" }""")]
    public async Task A_project_without_the_address_of_its_repository_is_refused(string body)
    {
        var refused = await _http.PutAsync("/projects/SHOP", Body(body));

        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Equal("A project needs \"repository\", the address it is cloned from.", (await Read<Unknown>(refused)).Error);
        Assert.Empty(await ProjectsAsync());
    }

    [Fact]
    public async Task Only_the_token_of_the_team_changes_the_projects_and_the_token_of_a_machine_reads_them()
    {
        await PutAsync("SHOP", Shop);
        var bare = Running.CreateClient();
        var kim = await JoinAsync(TestSignIn.Kim, "kim-laptop");
        const string theirs = "https://github.com/kim/elsewhere.git";

        // Without a token nothing of the projects is answered.
        Assert.Equal(HttpStatusCode.Unauthorized, (await bare.GetAsync("/projects")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PutAsync("SHOP", theirs, bare)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await PutAsync("OTHER", theirs, bare)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await bare.DeleteAsync("/projects/SHOP")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await bare.PutAsync("/projects/SHOP?token=guessed", Body($$"""{ "repository": "{{theirs}}" }"""))).StatusCode);

        // A developer's machine reads them, and changes none: not to another repository, not away, and adds none.
        Assert.Equal([new Project("SHOP", Shop)], await ProjectsAsync(kim));
        var repointed = await PutAsync("SHOP", theirs, kim);
        Assert.Equal(HttpStatusCode.Forbidden, repointed.StatusCode);
        Assert.Contains("token of the team", await repointed.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await PutAsync("OTHER", theirs, kim)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await kim.DeleteAsync("/projects/SHOP")).StatusCode);

        // The table is as the admin left it, and a task of the project still goes where the admin said.
        Assert.Equal([new Project("SHOP", Shop)], await ProjectsAsync());
        var created = await _http.PostAsync("/tasks", Body("""{ "key": "SHOP-1", "title": "Add a greeting" }"""));
        Assert.Equal((HttpStatusCode.Created, Shop), (created.StatusCode, (await Read<QueueTask>(created)).Repository));
    }

    [Fact]
    public async Task A_task_that_names_a_project_is_put_at_the_repository_of_that_project()
    {
        await ShopAndWebAsync();

        var created = await _http.PostAsync("/tasks", Body("""{ "project": "SHOP", "title": "Add a dark theme", "text": "To the settings." }"""));

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var task = await Read<QueueTask>(created);
        Assert.Equal((Shop, "Add a dark theme", "To the settings.", "", QueueTaskStatus.Open), (task.Repository, task.Title, task.Text, task.Key, task.Status));

        // The project is named in whatever case, and wins over what the key would say.
        var web = await Read<QueueTask>(await _http.PostAsync("/tasks", Body("""{ "project": "web", "key": "SHOP-77", "title": "Another" }""")));
        Assert.Equal(Web, web.Repository);
    }

    [Fact]
    public async Task One_rule_that_sends_key_title_text_and_link_puts_each_task_at_the_repository_of_its_project()
    {
        await ShopAndWebAsync();
        static string Rule(string key, string title) =>
            $$"""{ "key": "{{key}}", "title": "{{title}}", "text": "As the issue says.", "link": "https://jira.example.com/browse/{{key}}" }""";

        var shop = await _http.PostAsync("/tasks", Body(Rule("SHOP-123", "Pay by invoice")));
        var web = await _http.PostAsync("/tasks", Body(Rule("WEB-7", "A new front page")));
        var lower = await _http.PostAsync("/tasks", Body(Rule("shop-5", "Typed in small letters")));

        Assert.Equal((HttpStatusCode.Created, HttpStatusCode.Created, HttpStatusCode.Created), (shop.StatusCode, web.StatusCode, lower.StatusCode));
        var first = await Read<QueueTask>(shop);
        Assert.Equal((Shop, "SHOP-123", "Pay by invoice", "As the issue says.", "https://jira.example.com/browse/SHOP-123"),
            (first.Repository, first.Key, first.Title, first.Text, first.Link));
        Assert.Equal((Web, "WEB-7"), ((await Read<QueueTask>(web)).Repository, (await Read<QueueTask>(web)).Key));
        Assert.Equal(Shop, (await Read<QueueTask>(lower)).Repository);

        // The issue moved to the status once more: the task there is, and no second one.
        var again = await _http.PostAsync("/tasks", Body(Rule("SHOP-123", "Pay by invoice, said again")));
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal((first.Id, "Pay by invoice"), ((await Read<QueueTask>(again)).Id, (await Read<QueueTask>(again)).Title));
        Assert.Equal(3, (await TasksAsync()).Count);

        // A rule that sends a field for the project and leaves it empty names none: the key does.
        var blank = await _http.PostAsync("/tasks", Body("""{ "project": " ", "key": "WEB-8", "title": "With an empty project" }"""));
        Assert.Equal((HttpStatusCode.Created, Web), (blank.StatusCode, (await Read<QueueTask>(blank)).Repository));
    }

    [Fact]
    public async Task A_key_names_its_project_by_all_that_stands_before_its_number()
    {
        await PutAsync("MY-APP", Web);
        await PutAsync("APP", Shop);

        var task = await Read<QueueTask>(await _http.PostAsync("/tasks", Body("""{ "key": " MY-APP-7 ", "title": "Of the project with a hyphen" }""")));

        Assert.Equal((Web, "MY-APP-7"), (task.Repository, task.Key));
    }

    [Fact]
    public async Task A_project_the_server_does_not_know_is_answered_with_422_and_the_ones_it_knows()
    {
        await ShopAndWebAsync();
        var kept = await Read<QueueTask>(await _http.PostAsync("/tasks", Body("""{ "key": "SHOP-1", "title": "Kept" }""")));

        var named = await _http.PostAsync("/tasks", Body("""{ "project": "CRM", "key": "SHOP-2", "title": "Of a project nobody added" }"""));
        var byKey = await _http.PostAsync("/tasks", Body("""{ "key": "CRM-9", "title": "Of a key nobody added", "text": "", "link": "https://jira.example.com/browse/CRM-9" }"""));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, named.StatusCode);
        var first = await Read<Unknown>(named);
        Assert.Equal("There is no project CRM on this server. It knows SHOP, WEB.", first.Error);
        Assert.Equal(["SHOP", "WEB"], first.Projects);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, byKey.StatusCode);
        var second = await Read<Unknown>(byKey);
        Assert.Equal("The key CRM-9 names the project CRM, which this server does not know, and the task names no \"repository\". It knows SHOP, WEB.", second.Error);
        Assert.Equal(["SHOP", "WEB"], second.Projects);

        Assert.Equal(kept.Id, Assert.Single(await TasksAsync()).Id);

        // A project that was removed is not known any more; the task that came in by it stays where it is.
        await _http.DeleteAsync("/projects/SHOP");
        var removed = await _http.PostAsync("/tasks", Body("""{ "key": "SHOP-3", "title": "Too late" }"""));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, removed.StatusCode);
        var one = await Read<Unknown>(removed);
        Assert.Equal(["WEB"], one.Projects);
        Assert.EndsWith("It knows WEB.", one.Error);
        Assert.Equal((kept.Id, Shop), (Assert.Single(await TasksAsync()).Id, Assert.Single(await TasksAsync()).Repository));
    }

    [Fact]
    public async Task A_server_without_projects_says_how_one_is_added()
    {
        var refused = await _http.PostAsync("/tasks", Body("""{ "key": "SHOP-123", "title": "Pay by invoice" }"""));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused.StatusCode);
        var answer = await Read<Unknown>(refused);
        Assert.Contains("It knows none yet: an admin adds one with PUT /projects/<name> and the token of the team.", answer.Error);
        Assert.NotNull(answer.Projects);
        Assert.Empty(answer.Projects);
        Assert.Empty(await TasksAsync());
    }

    [Fact]
    public async Task A_repository_wins_over_the_key_and_both_or_neither_is_refused()
    {
        await ShopAndWebAsync();
        const string other = "https://github.com/team/other.git";

        // As every sender of today: the repository is where the task goes, whatever its key looks like.
        var explicitly = await _http.PostAsync("/tasks", Body($$"""{ "repository": "{{other}}", "key": "WEB-1", "title": "Not of the project" }"""));
        Assert.Equal((HttpStatusCode.Created, other), (explicitly.StatusCode, (await Read<QueueTask>(explicitly)).Repository));
        var unknown = await _http.PostAsync("/tasks", Body($$"""{ "repository": "{{other}}", "key": "CRM-1", "title": "Of no project at all" }"""));
        Assert.Equal((HttpStatusCode.Created, other), (unknown.StatusCode, (await Read<QueueTask>(unknown)).Repository));

        var both = await _http.PostAsync("/tasks", Body($$"""{ "repository": "{{Shop}}", "project": "SHOP", "title": "Both" }"""));
        Assert.Equal(HttpStatusCode.BadRequest, both.StatusCode);
        Assert.Contains("not both", await both.Content.ReadAsStringAsync());

        foreach (var neither in new[]
                 {
                     """{ "title": "No key" }""",
                     """{ "key": "misc", "title": "A key without a number" }""",
                     """{ "key": "SHOP-", "title": "A key without a number" }""",
                     """{ "key": "-12", "title": "A key without a prefix" }""",
                     """{ "key": "SHOP-12a", "title": "A key that ends in a letter" }""",
                     """{ "key": "SHOP-1", "repository": " ", "project": "" }""",
                 })
        {
            var refused = await _http.PostAsync("/tasks", Body(neither));
            Assert.True(refused.StatusCode == HttpStatusCode.BadRequest, neither);
            Assert.Contains("SHOP-123 whose prefix is a project of this server", await refused.Content.ReadAsStringAsync());
        }

        Assert.Equal(2, (await TasksAsync()).Count);
    }

    [Fact]
    public async Task Cid_lists_a_task_of_a_project_at_its_clone_address_and_one_posted_with_the_address_before_is_the_same()
    {
        await ShopAndWebAsync();
        var created = await Read<QueueTask>(await _http.PostAsync("/tasks", Body("""{ "key": "SHOP-123", "title": "Pay by invoice" }""")));

        var client = new QueueClient(Running.CreateClient(), Server, Token);
        var listed = Assert.Single(await client.ListAsync(default, QueueTaskStatus.Open));

        // What cid queue and Meerkat compare with the remote of the clone they are in.
        Assert.Equal((created.Id, Shop, "SHOP-123"), (listed.Id, listed.Repository, listed.Key));
        Assert.Equal(Remotes.Normal("git@github.com:team/shop.git"), Remotes.Normal(listed.Repository));
        Assert.Equal(Remotes.Normal("https://github.com/Team/Shop"), Remotes.Normal(listed.Repository));

        // A sender of before named the SSH address; the rule of now sends the key alone.
        var before = await Read<QueueTask>(await _http.PostAsync("/tasks", Body("""{ "repository": "git@github.com:team/shop.git", "key": "SHOP-9", "title": "Sent with the address" }""")));
        var now = await _http.PostAsync("/tasks", Body("""{ "key": "SHOP-9", "title": "Sent with the key" }"""));
        Assert.Equal((HttpStatusCode.OK, before.Id), (now.StatusCode, (await Read<QueueTask>(now)).Id));
        Assert.Equal(2, (await client.ListAsync(default)).Count);
    }

    [Fact]
    public async Task The_projects_are_still_there_after_the_queue_started_again_on_the_same_folder()
    {
        await ShopAndWebAsync();
        var task = await Read<QueueTask>(await _http.PostAsync("/tasks", Body("""{ "key": "SHOP-123", "title": "Pay by invoice" }""")));
        await JoinAsync(TestSignIn.Kim, "kim-laptop");
        foreach (var server in _servers) server.Dispose();
        _servers.Clear();

        _http = Start();

        Assert.Equal([new Project("SHOP", Shop), new Project("WEB", Web)], await ProjectsAsync());
        Assert.Equal((task.Id, Shop), (Assert.Single(await TasksAsync()).Id, Assert.Single(await TasksAsync()).Repository));
        Assert.Equal("kim-laptop", Assert.Single(Running.Services.GetRequiredService<Machines>().All()).MachineName);
        var next = await _http.PostAsync("/tasks", Body("""{ "key": "WEB-1", "title": "After the start" }"""));
        Assert.Equal((HttpStatusCode.Created, Web), (next.StatusCode, (await Read<QueueTask>(next)).Repository));

        // One file is all the queue keeps, and nothing lies beside it once nobody writes.
        Assert.Equal(Path.Combine(Data, "cid-queue.db"), Assert.Single(Directory.EnumerateFiles(Data)));
    }

    [Fact]
    public void A_queue_of_the_version_before_keeps_its_tasks_and_machines_and_gets_the_projects()
    {
        var folder = Path.Combine(_root, "before");
        var before = new QueueStore(folder);
        var task = before.Add(Shop, "Add a dark theme", "", "SHOP-1", null).Task;
        var machines = new Machines(before, TimeProvider.System);
        var login = machines.Start("kim-laptop")!;
        Assert.True(machines.Confirm(login.UserCode, TestSignIn.Person(TestSignIn.Kim)));
        Assert.Equal(LoginState.Joined, machines.Redeem(login.DeviceCode).State);
        var file = new SqliteConnectionStringBuilder { DataSource = before.Database, Pooling = false }.ToString();
        using (var connection = new SqliteConnection(file))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE projects; PRAGMA user_version = 2;";
            command.ExecuteNonQuery();
        }

        var store = new QueueStore(folder);

        Assert.Equal((task.Id, Shop), (Assert.Single(store.List()).Id, Assert.Single(store.List()).Repository));
        Assert.Equal("kim-laptop", Assert.Single(new Machines(store, TimeProvider.System).All()).MachineName);
        var projects = new Projects(store);
        Assert.Empty(projects.All());
        Assert.True(projects.Put("SHOP", Shop).Created);
        // A second start finds everything there.
        Assert.Equal([new Project("SHOP", Shop)], new Projects(new QueueStore(folder)).All());
        Assert.Equal(Path.Combine(folder, "cid-queue.db"), Assert.Single(Directory.EnumerateFiles(folder)));
    }

    [Fact]
    public async Task A_name_that_is_sql_is_only_ever_a_name()
    {
        await ShopAndWebAsync();
        var kept = await Read<QueueTask>(await _http.PostAsync("/tasks", Body("""{ "key": "SHOP-1", "title": "Kept" }""")));

        var asProject = await _http.PostAsync("/tasks", Body(JsonSerializer.Serialize(new { project = Hostile, title = "Hostile" })));
        var asKey = await _http.PostAsync("/tasks", Body(JsonSerializer.Serialize(new { key = Hostile + "-1", title = "Hostile" })));
        var asName = await PutAsync("x');DROP", Shop);
        var asLongName = await PutAsync(Hostile, Shop);
        var removed = await _http.DeleteAsync($"/projects/{Uri.EscapeDataString("x' OR '1'='1")}");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, asProject.StatusCode);
        Assert.Equal(["SHOP", "WEB"], (await Read<Unknown>(asProject)).Projects);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, asKey.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, asName.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, asLongName.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, removed.StatusCode);

        // The tables are there, with what they held.
        Assert.Equal(kept.Id, Assert.Single(await TasksAsync()).Id);
        Assert.Equal([new Project("SHOP", Shop), new Project("WEB", Web)], await ProjectsAsync());

        // An address is kept as it is given, whatever it says.
        var address = "https://example.com/a.git'); DROP TABLE projects;--";
        Assert.Equal(HttpStatusCode.OK, (await PutAsync("WEB", address)).StatusCode);
        Assert.Equal([new Project("SHOP", Shop), new Project("WEB", address)], await ProjectsAsync());
    }

    [Fact]
    public async Task A_task_with_a_repository_and_one_refused_for_its_form_do_not_read_the_projects()
    {
        await ShopAndWebAsync();

        // Without the table, whatever reads it fails. So what these two read of it is counted as
        // nothing, on any machine, through the table itself and without a counter in the product.
        using (var connection = Running.Services.GetRequiredService<QueueStore>().Open())
        using (var drop = QueueStore.Command(connection, "DROP TABLE projects"))
        {
            drop.ExecuteNonQuery();
        }

        Assert.Throws<SqliteException>(() => Running.Services.GetRequiredService<Projects>().Find("SHOP"));

        // With a repository, as every sender of before.
        var explicitly = await _http.PostAsync("/tasks", Body($$"""{ "repository": "{{Shop}}", "key": "SHOP-1", "title": "With the address" }"""));
        Assert.Equal(HttpStatusCode.Created, explicitly.StatusCode);

        // What is refused for its form.
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PostAsync("/tasks", Body("""{ "key": "misc", "title": "No project" }"""))).StatusCode);
    }

    [Fact]
    public async Task A_task_finds_its_project_among_many_by_its_key_and_by_its_name()
    {
        for (var i = 0; i < 50; i++) await PutAsync($"P{i}", $"https://github.com/team/p{i}.git");
        await ShopAndWebAsync();

        // One lookup by the name, which the test below shows goes by the index.
        Assert.Equal(HttpStatusCode.Created, (await _http.PostAsync("/tasks", Body("""{ "key": "SHOP-2", "title": "By its key" }"""))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await _http.PostAsync("/tasks", Body("""{ "project": "WEB", "title": "By its project" }"""))).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await _http.PostAsync("/tasks", Body("""{ "key": "CRM-1", "title": "Unknown" }"""))).StatusCode);
    }

    [Fact]
    public void The_lookup_of_a_project_goes_by_the_index_of_its_name()
    {
        var store = new QueueStore(Path.Combine(_root, "plan"));
        using var connection = store.Open();
        using var command = QueueStore.Command(connection, "EXPLAIN QUERY PLAN " + Projects.ByName, ("$name", "shop"));
        using var row = command.ExecuteReader();
        var plan = new List<string>();
        while (row.Read()) plan.Add(row.GetString(3));

        Assert.Contains("SEARCH projects USING INDEX", Assert.Single(plan));
    }

    // ---- Properties -----------------------------------------------------------------------------

    private static readonly Gen<string> Names =
        Gen.Select(Gen.Char["ABCxyz019"], Gen.Char["ABCabc019-_"].Array[0, 12], (first, rest) => first + new string(rest));

    [Fact]
    public void A_key_made_of_a_name_and_a_number_names_that_project()
    {
        Gen.Select(Names, Gen.Int[0, int.MaxValue]).Sample((name, number) =>
        {
            Assert.True(Projects.IsName(name));
            Assert.Equal(name, Projects.OfKey($"{name}-{number}"));
            Assert.Equal(name, Projects.OfKey($"  {name}-{number:D12} "));
            // Without its number it is the key of no project, unless its own end looks like one.
            Assert.Null(Projects.OfKey(name + "-"));
            Assert.Null(Projects.OfKey($"{name}-{number}x"));
        });
    }

    /// <summary>What is done to the table: put through the API, added and changed on the page, removed by either.</summary>
    private enum Does { Put, Add, Change, Remove }

    private sealed record Step(Does Does, string Name, int Repository)
    {
        public override string ToString() => Does == Does.Remove ? $"remove {Name}" : $"{Does.ToString().ToLowerInvariant()} {Name} at {Repository}";
    }

    private static readonly string[] TableNames = ["SHOP", "shop", "Shop", "WEB", "web", "MY-APP", "my-app", "a_1"];

    private static readonly Gen<Step[]> Sequences =
        Gen.Select(Gen.Int[0, 3], Gen.Int[0, TableNames.Length - 1].Select(index => TableNames[index]), Gen.Int[0, 3], (does, name, repository) => new Step((Does)does, name, repository))
            .Array[1, 25];

    [Fact]
    public void Whatever_is_put_added_changed_and_removed_in_whatever_case_the_table_holds_the_last_of_each_name()
    {
        Sequences.Sample(steps =>
        {
            var folder = Path.Combine(_root, "table-" + Guid.NewGuid().ToString("N")[..12]);
            var projects = new Projects(new QueueStore(folder));
            var model = new Dictionary<string, Project>(StringComparer.OrdinalIgnoreCase);

            foreach (var step in steps)
            {
                var project = new Project(step.Name, $"https://example.invalid/{step.Repository}.git");
                switch (step.Does)
                {
                    case Does.Put:
                        Assert.Equal((!model.ContainsKey(step.Name), project), projects.Put(project.Name, project.Repository));
                        model[step.Name] = project;
                        break;
                    case Does.Add:
                        // Only under a free name; what is there stays as it is, and is what is answered.
                        var free = model.TryAdd(step.Name, project);
                        Assert.Equal((free, model[step.Name]), projects.Add(project.Name, $" {project.Repository} "));
                        break;
                    case Does.Change:
                        // Only what is there, and its name stays as it was spelled.
                        if (model.TryGetValue(step.Name, out var known)) model[step.Name] = known with { Repository = project.Repository };
                        Assert.Equal(model.GetValueOrDefault(step.Name), projects.Change(project.Name, $" {project.Repository} "));
                        break;
                    default:
                        Assert.Equal(model.GetValueOrDefault(step.Name), projects.Remove(step.Name));
                        model.Remove(step.Name);
                        break;
                }

                Assert.Equal(model.GetValueOrDefault(step.Name), projects.Find(step.Name.ToUpperInvariant()));
            }

            Assert.Equal(model.Values.OrderBy(project => project.Name, StringComparer.OrdinalIgnoreCase), projects.All());
        }, iter: 100, print: steps => string.Join(", ", steps.Select(step => step.ToString())));
    }
}
