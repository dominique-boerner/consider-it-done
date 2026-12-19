using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ConsiderItDone.Core;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace ConsiderItDone.Queue.Tests;

/// <summary>The queue, started in the process of the tests on a folder of its own, spoken to as a sender of tasks and cid speak to it.</summary>
public sealed class QueueTests : IDisposable
{
    private const string Token = "s3cret";
    private const string Shop = "https://github.com/team/shop.git";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "cid-tests", Guid.NewGuid().ToString("N")[..8]);
    private readonly List<WebApplicationFactory<Program>> _servers = [];
    private readonly HttpClient _http;

    public QueueTests()
    {
        _http = Start();
    }

    private string Data => Path.Combine(_root, "queue");

    /// <summary>A queue on the folder of this test, and a client that brings the token.</summary>
    /// <param name="log">Where what the queue logs goes as well.</param>
    /// <param name="data">Another folder for the queue than the one of this test.</param>
    private HttpClient Start(ILoggerProvider? log = null, string? data = null)
    {
        var server = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("CID_QUEUE_TOKEN", Token);
            builder.UseSetting("CID_QUEUE_DATA", data ?? Data);
            if (log is not null) builder.ConfigureLogging(logging => logging.AddProvider(log));
        });
        _servers.Add(server);
        var http = server.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return http;
    }

    /// <summary>Keeps every line the queue logs.</summary>
    private sealed class Said : ILoggerProvider
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

        public void Dispose()
        {
        }

        private sealed class Logger(Said said, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                said.Lines.Enqueue($"{category}: {formatter(state, exception)}");
        }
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

    [Fact]
    public async Task A_request_without_the_token_or_with_another_one_is_refused()
    {
        var bare = _servers[0].CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await bare.GetAsync("/tasks")).StatusCode);

        bare.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "guessed");
        var refused = await bare.GetAsync("/tasks");
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Contains("\"error\"", await refused.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await bare.PostAsync("/tasks?token=guessed", Body("{}"))).StatusCode);

        // For a tool that cannot set a header, the token in the address does as well.
        var plain = _servers[0].CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await plain.GetAsync($"/tasks?token={Token}")).StatusCode);
    }

    [Fact]
    public async Task A_task_put_in_by_hand_is_listed_as_open_until_it_is_taken()
    {
        var created = await _http.PostAsync("/tasks", Body($$"""{ "repository": "{{Shop}}", "title": "Add a dark theme", "text": "To the settings." }"""));

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var task = await Read<QueueTask>(created);
        Assert.Equal((QueueTaskStatus.Open, "Add a dark theme", "To the settings.", "", Shop), (task.Status, task.Title, task.Text, task.Key, task.Repository));
        Assert.Equal(12, task.Id.Length);

        var open = await Read<List<QueueTask>>(await _http.GetAsync("/tasks?status=open"));
        Assert.Equal(task.Id, Assert.Single(open).Id);
        Assert.Empty(await Read<List<QueueTask>>(await _http.GetAsync("/tasks?status=taken")));
        Assert.Equal("Add a dark theme", (await Read<QueueTask>(await _http.GetAsync($"/tasks/{task.Id}"))).Title);

        await _http.PostAsync($"/tasks/{task.Id}/take", Body("""{ "by": "Alex" }"""));
        Assert.Empty(await Read<List<QueueTask>>(await _http.GetAsync("/tasks?status=open")));

        // What is wrong is said.
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PostAsync("/tasks", Body("""{ "title": "No repository" }"""))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PostAsync("/tasks", Body("{ not json"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.GetAsync("/tasks?status=lost")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync("/tasks/nothing")).StatusCode);
    }

    [Fact]
    public async Task Of_two_who_take_a_task_one_gets_it_and_the_other_is_told_who_has_it()
    {
        var task = await AddAsync("Add a dark theme");

        var first = await _http.PostAsync($"/tasks/{task.Id}/take", Body("""{ "by": "Alex" }"""));
        var second = await _http.PostAsync($"/tasks/{task.Id}/take", Body("""{ "by": "Kim" }"""));

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal((QueueTaskStatus.Taken, "Alex"), ((await Read<QueueTask>(first)).Status, (await Read<QueueTask>(first)).TakenBy));
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal("Alex", (await Read<QueueTask>(second)).TakenBy);

        // Kim cannot give back what Alex has; given back by hand, it is open for anyone again.
        Assert.Equal(HttpStatusCode.Conflict, (await _http.PostAsync($"/tasks/{task.Id}/release", Body("""{ "by": "Kim" }"""))).StatusCode);
        var released = await _http.PostAsync($"/tasks/{task.Id}/release", null);
        Assert.Equal(HttpStatusCode.OK, released.StatusCode);
        var open = await Read<QueueTask>(released);
        Assert.Equal((QueueTaskStatus.Open, (string?)null), (open.Status, open.TakenBy));
        Assert.Equal(HttpStatusCode.OK, (await _http.PostAsync($"/tasks/{task.Id}/take", Body("""{ "by": "Kim" }"""))).StatusCode);

        // Someone has to take it.
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.PostAsync($"/tasks/{task.Id}/take", Body("{}"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.PostAsync("/tasks/nothing/take", Body("""{ "by": "Kim" }"""))).StatusCode);
    }

    [Fact]
    public async Task A_task_that_is_done_keeps_its_run_and_its_pull_request()
    {
        var task = await AddAsync("Add a dark theme");
        await _http.PostAsync($"/tasks/{task.Id}/take", Body("""{ "by": "Alex" }"""));

        var done = await _http.PostAsync($"/tasks/{task.Id}/done", Body("""{ "run_id": "20261219-0900-add", "pr_url": "https://github.com/team/shop/pull/7" }"""));

        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        var kept = await Read<QueueTask>(await _http.GetAsync($"/tasks/{task.Id}"));
        Assert.Equal(
            (QueueTaskStatus.Done, "Alex", "20261219-0900-add", "https://github.com/team/shop/pull/7"),
            (kept.Status, kept.TakenBy, kept.RunId, kept.PrUrl));

        // A done task is not taken again, and not given back by the run that did it.
        Assert.Equal(HttpStatusCode.Conflict, (await _http.PostAsync($"/tasks/{task.Id}/take", Body("""{ "by": "Kim" }"""))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _http.PostAsync($"/tasks/{task.Id}/release", Body("""{ "by": "Alex" }"""))).StatusCode);
    }

    [Fact]
    public async Task Done_is_said_by_whoever_has_the_task_and_not_by_a_run_whose_task_went_to_someone_else()
    {
        var task = await AddAsync("Add a dark theme");
        await _http.PostAsync($"/tasks/{task.Id}/take", Body("""{ "by": "Alex" }"""));

        // Kim does not have it.
        var notKims = await _http.PostAsync($"/tasks/{task.Id}/done", Body("""{ "by": "Kim", "run_id": "kims-run" }"""));
        Assert.Equal(HttpStatusCode.Conflict, notKims.StatusCode);
        Assert.Equal((QueueTaskStatus.Taken, "Alex"), ((await Read<QueueTask>(notKims)).Status, (await Read<QueueTask>(notKims)).TakenBy));

        // Alex does, and says it again with the pull request of a later round.
        Assert.Equal(HttpStatusCode.OK, (await _http.PostAsync($"/tasks/{task.Id}/done", Body("""{ "by": "Alex", "run_id": "alexs-run" }"""))).StatusCode);
        var again = await _http.PostAsync($"/tasks/{task.Id}/done", Body("""{ "by": "Alex", "run_id": "alexs-run", "pr_url": "https://github.com/team/shop/pull/8" }"""));
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal("https://github.com/team/shop/pull/8", (await Read<QueueTask>(again)).PrUrl);

        // Given back by hand and taken by Kim: what Alex's run says later changes nothing; open, neither.
        await _http.PostAsync($"/tasks/{task.Id}/release", null);
        var open = await _http.PostAsync($"/tasks/{task.Id}/done", Body("""{ "by": "Alex", "run_id": "alexs-run" }"""));
        Assert.Equal((HttpStatusCode.Conflict, QueueTaskStatus.Open), (open.StatusCode, (await Read<QueueTask>(open)).Status));
        await _http.PostAsync($"/tasks/{task.Id}/take", Body("""{ "by": "Kim" }"""));
        var kims = await _http.PostAsync($"/tasks/{task.Id}/done", Body("""{ "by": "Alex", "run_id": "alexs-run", "pr_url": "https://github.com/team/shop/pull/8" }"""));
        Assert.Equal(HttpStatusCode.Conflict, kims.StatusCode);
        var kept = await Read<QueueTask>(await _http.GetAsync($"/tasks/{task.Id}"));
        Assert.Equal((QueueTaskStatus.Taken, "Kim", (string?)null), (kept.Status, kept.TakenBy, kept.PrUrl));

        // By hand, without saying who, it is marked done whoever has it.
        Assert.Equal(HttpStatusCode.OK, (await _http.PostAsync($"/tasks/{task.Id}/done", Body("{}"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.PostAsync("/tasks/nothing/done", Body("""{ "by": "Alex" }"""))).StatusCode);
    }

    [Fact]
    public async Task A_task_given_back_keeps_nothing_of_its_run_and_one_marked_done_by_hand_keeps_the_run_that_worked_it()
    {
        var task = await AddAsync("Add a dark theme");
        await _http.PostAsync($"/tasks/{task.Id}/take", Body("""{ "by": "Alex", "run_id": "20261219-0900-add" }"""));

        // Given back, it names no one and no run, in the answer as in the list: whoever takes it next starts anew.
        var released = await Read<QueueTask>(await _http.PostAsync($"/tasks/{task.Id}/release", Body("""{ "by": "Alex" }""")));
        Assert.Equal(
            (QueueTaskStatus.Open, (string?)null, (DateTimeOffset?)null, (string?)null),
            (released.Status, released.TakenBy, released.TakenAt, released.RunId));
        var listed = Assert.Single(await Read<List<QueueTask>>(await _http.GetAsync("/tasks")));
        Assert.Equal(((string?)null, (string?)null), (listed.TakenBy, listed.RunId));

        // Taken by Kim's run and marked done by hand, which names no run: the run that worked it stays.
        await _http.PostAsync($"/tasks/{task.Id}/take", Body("""{ "by": "Kim", "run_id": "20261219-1000-add" }"""));
        var done = await Read<QueueTask>(await _http.PostAsync($"/tasks/{task.Id}/done", Body("""{ "pr_url": "https://github.com/team/shop/pull/7" }""")));
        Assert.Equal(
            (QueueTaskStatus.Done, "Kim", "20261219-1000-add", "https://github.com/team/shop/pull/7"),
            (done.Status, done.TakenBy, done.RunId, done.PrUrl));
        Assert.Equal("20261219-1000-add", (await Read<QueueTask>(await _http.GetAsync($"/tasks/{task.Id}"))).RunId);
    }

    [Fact]
    public async Task The_token_in_the_address_is_not_written_to_the_log()
    {
        var said = new Said();
        var http = Start(said);
        http.DefaultRequestHeaders.Authorization = null;

        var posted = await http.PostAsync($"/tasks?token={Token}", Body($$"""{ "repository": "{{Shop}}", "title": "Export" }"""));

        Assert.Equal(HttpStatusCode.Created, posted.StatusCode);

        Assert.Contains(said.Lines, line => line.Contains("The tasks are kept in", StringComparison.Ordinal));
        Assert.DoesNotContain(said.Lines, line => line.Contains(Token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_task_posted_with_a_key_and_a_link_is_worked_under_them_and_posted_again_is_the_same_task()
    {
        // As a rule of an issue tracker posts it, with what it knows of the issue; the queue knows no tracker.
        var posted = $$"""
            { "repository": "{{Shop}}", "title": "Pay by invoice", "text": "Customers ask for it.",
              "key": "SHOP-123", "link": "https://issues.example.com/SHOP-123" }
            """;

        var answer = await _http.PostAsync("/tasks", Body(posted));

        Assert.Equal(HttpStatusCode.Created, answer.StatusCode);
        var task = await Read<QueueTask>(answer);
        Assert.Equal(
            ("SHOP-123", "Pay by invoice", "Customers ask for it.", "https://issues.example.com/SHOP-123", Shop, QueueTaskStatus.Open),
            (task.Key, task.Title, task.Text, task.Link, task.Repository, task.Status));

        // What a run gets: the key and the title as its heading, then the text and where to read more.
        Assert.Equal("# SHOP-123: Pay by invoice\n\nCustomers ask for it.\n\nhttps://issues.example.com/SHOP-123", task.RunTask());
        Assert.StartsWith("shop-123-pay-by-invoice", Pipeline.Slug(task.RunTask()));

        // Posted again, as a rule does for an issue that comes by twice, it is the same task: one key is one task.
        var again = await _http.PostAsync("/tasks", Body(posted));
        Assert.Equal((HttpStatusCode.OK, task.Id), (again.StatusCode, (await Read<QueueTask>(again)).Id));
        Assert.Equal(task.Id, Assert.Single(await Read<List<QueueTask>>(await _http.GetAsync("/tasks?status=open"))).Id);

        // There is no other way in.
        // Nothing takes a POST there; beside the pages of the server that is "not allowed" as well as "not found".
        Assert.Contains((await _http.PostAsync($"/jira?repository={Uri.EscapeDataString(Shop)}", Body(posted))).StatusCode, new[] { HttpStatusCode.NotFound, HttpStatusCode.MethodNotAllowed });
    }

    [Fact]
    public async Task A_key_whose_task_is_open_or_taken_is_one_task_and_comes_again_once_it_is_done()
    {
        async Task<(HttpStatusCode Status, QueueTask Task)> PostAsync(string repository, string key, string title = "Pay by invoice")
        {
            var answer = await _http.PostAsync("/tasks", Body($$"""{ "repository": "{{repository}}", "title": "{{title}}", "key": "{{key}}" }"""));
            return (answer.StatusCode, await Read<QueueTask>(answer));
        }

        var (created, task) = await PostAsync(Shop, "SHOP-123");
        Assert.Equal(HttpStatusCode.Created, created);

        // The same key, in other letters or from the SSH address of the same repository: the task there is, as it is.
        var (again, same) = await PostAsync(Shop, "SHOP-123", "Pay by invoice, once more");
        Assert.Equal((HttpStatusCode.OK, task.Id, "Pay by invoice"), (again, same.Id, same.Title));
        Assert.Equal((HttpStatusCode.OK, task.Id), ((await PostAsync(Shop, " shop-123 ")).Status, (await PostAsync(Shop, "shop-123")).Task.Id));
        Assert.Equal((HttpStatusCode.OK, task.Id), ((await PostAsync("git@github.com:team/shop.git", "SHOP-123")).Status, (await PostAsync("ssh://git@github.com/Team/Shop", "SHOP-123")).Task.Id));

        // Another repository may have a key of the same name: a task of its own.
        var (elsewhere, theirs) = await PostAsync("https://github.com/team/web.git", "SHOP-123");
        Assert.Equal(HttpStatusCode.Created, elsewhere);
        Assert.NotEqual(task.Id, theirs.Id);

        // Taken, it is still the one task of its key.
        await _http.PostAsync($"/tasks/{task.Id}/take", Body("""{ "by": "Alex" }"""));
        var (taken, held) = await PostAsync(Shop, "SHOP-123");
        Assert.Equal((HttpStatusCode.OK, task.Id, QueueTaskStatus.Taken, "Alex"), (taken, held.Id, held.Status, held.TakenBy));

        // Done, the key comes again as a new task, as for an issue that was opened again.
        await _http.PostAsync($"/tasks/{task.Id}/done", Body("""{ "by": "Alex" }"""));
        var (reopened, anew) = await PostAsync(Shop, "SHOP-123");
        Assert.Equal((HttpStatusCode.Created, QueueTaskStatus.Open), (reopened, anew.Status));
        Assert.NotEqual(task.Id, anew.Id);
        Assert.Equal(HttpStatusCode.OK, (await PostAsync(Shop, "SHOP-123")).Status);

        // Without a key, every POST is a task of its own.
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(Shop, "", "Add a dark theme")).Status);
        Assert.Equal(HttpStatusCode.Created, (await PostAsync(Shop, "", "Add a dark theme")).Status);
        Assert.Equal(4, (await Read<List<QueueTask>>(await _http.GetAsync("/tasks?status=open"))).Count);
    }

    [Fact]
    public async Task Of_many_who_post_the_same_key_at_the_same_moment_on_two_servers_of_one_folder_one_makes_the_task()
    {
        var folder = Path.Combine(_root, "shared");
        QueueStore[] stores = [new(folder), new(folder)];

        const int senders = 8;
        using var ready = new Barrier(senders);
        var answers = await Task.WhenAll(Enumerable.Range(0, senders).Select(i => Task.Factory.StartNew(() =>
        {
            ready.SignalAndWait();
            return stores[i % 2].Add(Shop, $"Pay by invoice ({i})", "", "SHOP-123", null);
        }, TaskCreationOptions.LongRunning)));

        // One made it, and everyone is answered with that one.
        var made = Assert.Single(answers, answer => answer.Accepted);
        Assert.All(answers, answer => Assert.Equal(made.Task.Id, answer.Task.Id));
        Assert.Equal(made.Task.Id, Assert.Single(new QueueStore(folder).List()).Id);
    }

    [Fact]
    public async Task An_open_or_a_done_task_is_removed_and_a_taken_one_only_with_force()
    {
        // Sent by mistake: gone, from the list and by its id.
        var mistake = await AddAsync("Sent by mistake");
        var removed = await _http.DeleteAsync($"/tasks/{mistake.Id}");
        Assert.Equal((HttpStatusCode.OK, mistake.Id), (removed.StatusCode, (await Read<QueueTask>(removed)).Id));
        Assert.Equal(HttpStatusCode.NotFound, (await _http.GetAsync($"/tasks/{mistake.Id}")).StatusCode);
        Assert.Empty(await Read<List<QueueTask>>(await _http.GetAsync("/tasks")));

        // Done long ago: it no longer stands in the list either.
        var done = await AddAsync("Export as CSV");
        await _http.PostAsync($"/tasks/{done.Id}/done", Body("{}"));
        Assert.Equal(HttpStatusCode.OK, (await _http.DeleteAsync($"/tasks/{done.Id}")).StatusCode);

        // Taken: a run works on it, so it stays, and who has it is said; only by force does it go.
        var taken = await AddAsync("Add a dark theme");
        await _http.PostAsync($"/tasks/{taken.Id}/take", Body("""{ "by": "Alex" }"""));
        var refused = await _http.DeleteAsync($"/tasks/{taken.Id}");
        Assert.Equal((HttpStatusCode.Conflict, "Alex"), (refused.StatusCode, (await Read<QueueTask>(refused)).TakenBy));
        Assert.Equal(HttpStatusCode.Conflict, (await _http.DeleteAsync($"/tasks/{taken.Id}?force=false")).StatusCode);
        Assert.Equal(QueueTaskStatus.Taken, (await Read<QueueTask>(await _http.GetAsync($"/tasks/{taken.Id}"))).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await _http.DeleteAsync($"/tasks/{taken.Id}?force=maybe")).StatusCode);

        var forced = await _http.DeleteAsync($"/tasks/{taken.Id}?force=true");
        Assert.Equal((HttpStatusCode.OK, "Alex"), (forced.StatusCode, (await Read<QueueTask>(forced)).TakenBy));
        Assert.Empty(await Read<List<QueueTask>>(await _http.GetAsync("/tasks")));

        // What is not there cannot go: once more, or never there.
        Assert.Equal(HttpStatusCode.NotFound, (await _http.DeleteAsync($"/tasks/{taken.Id}?force=true")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _http.DeleteAsync("/tasks/nothing")).StatusCode);

        // And the token is needed for it, as for everything else.
        var bare = _servers[0].CreateClient();
        var kept = await AddAsync("Pay by invoice");
        Assert.Equal(HttpStatusCode.Unauthorized, (await bare.DeleteAsync($"/tasks/{kept.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _http.GetAsync($"/tasks/{kept.Id}")).StatusCode);
    }

    [Fact]
    public async Task The_tasks_are_still_there_after_the_queue_started_again_on_the_same_folder()
    {
        var task = await AddAsync("Add a dark theme");
        await _http.PostAsync($"/tasks/{task.Id}/take", Body("""{ "by": "Alex" }"""));
        foreach (var server in _servers) server.Dispose();
        _servers.Clear();

        var again = Start();

        var kept = Assert.Single(await Read<List<QueueTask>>(await again.GetAsync("/tasks")));
        Assert.Equal((task.Id, QueueTaskStatus.Taken, "Alex"), (kept.Id, kept.Status, kept.TakenBy));
        Assert.Equal(task.Id, Assert.Single(new QueueStore(Data).List(QueueTaskStatus.Taken)).Id);

        // One file is all the queue keeps, and nothing lies beside it once nobody writes.
        Assert.Equal(Path.Combine(Data, "cid-queue.db"), Assert.Single(Directory.EnumerateFiles(Data)));
    }

    [Fact]
    public void A_change_that_cannot_be_written_is_not_held_either()
    {
        var store = new QueueStore(Path.Combine(_root, "held"), wait: TimeSpan.FromSeconds(1));
        var task = store.Add(Shop, "Add a dark theme", "", "", null).Task;

        // While someone reads the file for longer than the queue waits, as a backup may, taking it is
        // made but cannot be written at its end; it fails, and the task stays open for anyone.
        using (Reading(store))
        {
            Assert.Throws<SqliteException>(() => store.Take(task.Id, "Alex", null));
            Assert.Equal((QueueTaskStatus.Open, (string?)null), (store.Get(task.Id)!.Status, store.Get(task.Id)!.TakenBy));
            Assert.Equal(QueueTaskStatus.Open, new QueueStore(store.Folder).Get(task.Id)!.Status);
        }

        Assert.True(store.Take(task.Id, "Kim", null)!.Accepted);

        // Given back or done while someone else writes the file, as a second server or a person with sqlite3: it stays Kim's.
        using (Writing(store))
        {
            Assert.Throws<SqliteException>(() => store.Release(task.Id, "Kim"));
            Assert.Throws<SqliteException>(() => store.Done(task.Id, "Kim", "20261219-shop", "https://example.invalid/pull/1"));
            var held = store.Get(task.Id)!;
            Assert.Equal((QueueTaskStatus.Taken, "Kim", (string?)null), (held.Status, held.TakenBy, held.PrUrl));
            Assert.Equal(QueueTaskStatus.Taken, new QueueStore(store.Folder).Get(task.Id)!.Status);
        }

        Assert.True(store.Done(task.Id, "Kim", "20261219-shop", "https://example.invalid/pull/1")!.Accepted);
        Assert.Equal(QueueTaskStatus.Done, new QueueStore(store.Folder).Get(task.Id)!.Status);
    }

    [Fact]
    public async Task Behind_a_proxy_the_queue_knows_it_is_reached_over_https_and_by_whom()
    {
        // As Caddy forwards it from a container of its own: from an address that is not the queue's
        // own, with what the client asked over and from where.
        var proxy = IPAddress.Parse("172.18.0.3");
        Task<HttpContext> Get(bool forwarded) => _servers[0].Server.SendAsync(context =>
        {
            context.Request.Method = "GET";
            context.Request.Path = "/tasks";
            context.Request.Headers.Authorization = $"Bearer {Token}";
            context.Connection.RemoteIpAddress = proxy;
            if (!forwarded) return;
            context.Request.Headers["X-Forwarded-Proto"] = "https";
            context.Request.Headers["X-Forwarded-For"] = "203.0.113.7";
        });

        var behind = await Get(forwarded: true);

        Assert.Equal(StatusCodes.Status200OK, behind.Response.StatusCode);
        Assert.Equal(("https", true, IPAddress.Parse("203.0.113.7")), (behind.Request.Scheme, behind.Request.IsHttps, behind.Connection.RemoteIpAddress));

        // Without the headers it is what it is: plain HTTP, from the one who sent it.
        var plain = await Get(forwarded: false);
        Assert.Equal(StatusCodes.Status200OK, plain.Response.StatusCode);
        Assert.Equal(("http", false, proxy), (plain.Request.Scheme, plain.Request.IsHttps, plain.Connection.RemoteIpAddress));
    }

    [Fact]
    public void The_image_keeps_the_tasks_in_its_volume_in_a_folder_the_queue_may_write_to()
    {
        // The image itself is built and tried by the job "Image of the queue" in CI; the tests run where
        // there is no Docker. So here the Dockerfile is held to what that try needs: the queue keeps the
        // tasks in the folder that is the volume, so that they outlive an update, and that folder belongs
        // to the user the queue runs as, since a new volume takes its owner from it.
        var dockerfile = File.ReadAllLines(Path.Combine(Root(), "src", "ConsiderItDone.Queue", "Dockerfile"))
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .ToList();
        var image = dockerfile[dockerfile.FindLastIndex(line => line.StartsWith("FROM ", StringComparison.Ordinal))..];
        string Of(string instruction) => Assert.Single(image, line => line.StartsWith(instruction + " ", StringComparison.Ordinal))[(instruction.Length + 1)..].Trim();
        var environment = image
            .Where(line => line.StartsWith("ENV ", StringComparison.Ordinal))
            .Select(line => line["ENV ".Length..].Split('=', 2))
            .ToDictionary(pair => pair[0].Trim(), pair => pair.Length > 1 ? pair[1].Trim() : "");

        var volume = Of("VOLUME");
        Assert.Equal("/data", volume);
        Assert.Equal(volume, environment.GetValueOrDefault("CID_QUEUE_DATA"));

        var copied = Assert.Single(image, line => line.StartsWith("COPY ", StringComparison.Ordinal) && line.EndsWith(" " + volume, StringComparison.Ordinal));
        Assert.Contains($"--chown={Of("USER")}:", copied);
    }

    /// <summary>The root of the repository the tests were built in.</summary>
    private static string Root()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "ConsiderItDone.slnx"))) return folder.FullName;
        throw new InvalidOperationException("The tests do not run inside the repository.");
    }

    [Fact]
    public async Task Of_many_who_take_a_task_at_the_same_moment_on_two_servers_of_one_folder_one_gets_it()
    {
        // Two stores on one folder, as two servers would be: nothing in the process keeps them apart, only the file.
        var folder = Path.Combine(_root, "shared");
        QueueStore[] stores = [new(folder), new(folder)];
        var task = stores[0].Add(Shop, "Add a dark theme", "", "", null).Task;

        const int takers = 8;
        using var ready = new Barrier(takers);
        var answers = await Task.WhenAll(Enumerable.Range(0, takers).Select(i => Task.Factory.StartNew(() =>
        {
            ready.SignalAndWait();
            return stores[i % 2].Take(task.Id, $"Developer {i}", $"run-{i}")!;
        }, TaskCreationOptions.LongRunning)));

        // One got it, and everyone is told the same one has it, with that one's run, as it is kept.
        var winner = Assert.Single(answers, answer => answer.Accepted);
        Assert.All(answers, answer => Assert.Equal((QueueTaskStatus.Taken, winner.Task.TakenBy), (answer.Task.Status, answer.Task.TakenBy)));
        Assert.Equal($"run-{winner.Task.TakenBy!["Developer ".Length..]}", winner.Task.RunId);
        var kept = new QueueStore(folder).Get(task.Id)!;
        Assert.Equal((QueueTaskStatus.Taken, winner.Task.TakenBy, winner.Task.RunId), (kept.Status, kept.TakenBy, kept.RunId));
    }

    [Fact]
    public async Task The_tasks_of_a_folder_of_the_queue_before_are_taken_over_at_its_first_start_and_their_files_moved_aside()
    {
        // A folder as the queue before kept it, one JSON file per task as it wrote them: the oldest is done, then one taken, then one open.
        var data = Path.Combine(_root, "before");
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "7c6b5a4f3e2d.json"), """
            {
              "id": "7c6b5a4f3e2d",
              "repository": "https://github.com/team/shop.git",
              "title": "Pay by invoice",
              "text": "Customers ask for it.",
              "key": "SHOP-123",
              "link": "https://issues.example.com/SHOP-123",
              "status": "open",
              "taken_by": null,
              "taken_at": null,
              "run_id": null,
              "pr_url": null,
              "created_at": "2026-12-03T08:30:00.1234567+00:00"
            }
            """);
        File.WriteAllText(Path.Combine(data, "0a1b2c3d4e5f.json"), """
            {
              "id": "0a1b2c3d4e5f",
              "repository": "https://github.com/team/shop.git",
              "title": "Add a dark theme",
              "text": "To the settings.",
              "key": "",
              "link": null,
              "status": "taken",
              "taken_by": "Alex",
              "taken_at": "2026-12-02T10:15:00.5+00:00",
              "run_id": "20261202-1015-add-a-dark-theme",
              "pr_url": null,
              "created_at": "2026-12-01T16:00:00+00:00"
            }
            """);
        File.WriteAllText(Path.Combine(data, "f1d0e2c3b4a5.json"), """
            {
              "id": "f1d0e2c3b4a5",
              "repository": "https://github.com/team/shop.git",
              "title": "Export as CSV",
              "text": "",
              "key": "SHOP-99",
              "link": "https://issues.example.com/SHOP-99",
              "status": "done",
              "taken_by": "Kim",
              "taken_at": "2026-11-28T09:00:00+00:00",
              "run_id": "20261128-0900-export",
              "pr_url": "https://github.com/team/shop/pull/5",
              "created_at": "2026-11-27T12:00:00+00:00"
            }
            """);
        // And JSON files that are no task: one no JSON at all, one of some other tool, with no id, and one whose status the queue does not know.
        File.WriteAllText(Path.Combine(data, "broken.json"), "{ this is no task");
        File.WriteAllText(Path.Combine(data, "settings.json"), """{ "theme": "dark" }""");
        File.WriteAllText(Path.Combine(data, "9e8d7c6b5a4f.json"), $$"""{ "id": "9e8d7c6b5a4f", "repository": "{{Shop}}", "title": "Odd", "status": 9 }""");
        var said = new Said();

        var http = Start(said, data);

        var tasks = await Read<List<QueueTask>>(await http.GetAsync("/tasks"));
        Assert.Equal(["f1d0e2c3b4a5", "0a1b2c3d4e5f", "7c6b5a4f3e2d"], tasks.Select(task => task.Id));
        var (done, taken, open) = (tasks[0], tasks[1], tasks[2]);
        Assert.Equal(
            (QueueTaskStatus.Done, "Kim", DateTimeOffset.Parse("2026-11-28T09:00:00+00:00"), "20261128-0900-export", "https://github.com/team/shop/pull/5", "SHOP-99", "https://issues.example.com/SHOP-99"),
            (done.Status, done.TakenBy, done.TakenAt!.Value, done.RunId, done.PrUrl, done.Key, done.Link));
        Assert.Equal(
            (QueueTaskStatus.Taken, "Alex", DateTimeOffset.Parse("2026-12-02T10:15:00.5+00:00"), "20261202-1015-add-a-dark-theme", (string?)null, "", (string?)null),
            (taken.Status, taken.TakenBy, taken.TakenAt!.Value, taken.RunId, taken.PrUrl, taken.Key, taken.Link));
        Assert.Equal(
            (QueueTaskStatus.Open, (string?)null, (DateTimeOffset?)null, (string?)null, (string?)null, "SHOP-123", "https://issues.example.com/SHOP-123"),
            (open.Status, open.TakenBy, open.TakenAt, open.RunId, open.PrUrl, open.Key, open.Link));
        Assert.Equal(
            ("Pay by invoice", "Customers ask for it.", Shop, DateTimeOffset.Parse("2026-12-03T08:30:00.1234567+00:00")),
            (open.Title, open.Text, open.Repository, open.CreatedAt));

        // The files of the tasks are moved aside, not deleted; those that are no task stay, and the log names each.
        var aside = Path.Combine(data, "json-imported");
        Assert.Equal(
            ["0a1b2c3d4e5f.json", "7c6b5a4f3e2d.json", "f1d0e2c3b4a5.json"],
            Directory.EnumerateFiles(aside).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(
            ["9e8d7c6b5a4f.json", "broken.json", "cid-queue.db", "settings.json"],
            Directory.EnumerateFiles(data).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Contains(said.Lines, line => line.Contains("Took over 3 tasks", StringComparison.Ordinal));
        Assert.Contains(said.Lines, line => line.Contains("broken.json", StringComparison.Ordinal));
        Assert.Contains(said.Lines, line => line.Contains("settings.json", StringComparison.Ordinal) && line.Contains("no id", StringComparison.Ordinal));
        Assert.Contains(said.Lines, line => line.Contains("9e8d7c6b5a4f.json", StringComparison.Ordinal) && line.Contains("status", StringComparison.Ordinal));

        // Kim takes the open one. Started again, even with an old copy of its file put back, the queue doubles nothing and keeps what changed since.
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsync($"/tasks/{open.Id}/take", Body("""{ "by": "Kim" }"""))).StatusCode);
        File.Copy(Path.Combine(aside, "7c6b5a4f3e2d.json"), Path.Combine(data, "7c6b5a4f3e2d.json"));
        foreach (var server in _servers) server.Dispose();
        _servers.Clear();

        var again = Start(data: data);

        var kept = await Read<List<QueueTask>>(await again.GetAsync("/tasks"));
        Assert.Equal(3, kept.Count);
        Assert.Equal((QueueTaskStatus.Taken, "Kim"), (kept[2].Status, kept[2].TakenBy));
        Assert.False(File.Exists(Path.Combine(data, "7c6b5a4f3e2d.json")));

        // Alex's run, which took its task from the queue before, still says it is done.
        var alexs = await again.PostAsync($"/tasks/{taken.Id}/done", Body("""{ "by": "Alex", "run_id": "20261202-1015-add-a-dark-theme", "pr_url": "https://github.com/team/shop/pull/6" }"""));
        Assert.Equal(HttpStatusCode.OK, alexs.StatusCode);
        var finished = await Read<QueueTask>(alexs);
        Assert.Equal((QueueTaskStatus.Done, "Alex", "https://github.com/team/shop/pull/6"), (finished.Status, finished.TakenBy, finished.PrUrl));
    }

    /// <summary>Someone reading the file of a queue: no change can be written while they hold it, until disposed.</summary>
    private static IDisposable Reading(QueueStore store)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = store.Database, Pooling = false }.ToString());
        connection.Open();
        var transaction = connection.BeginTransaction(deferred: true);
        using (var read = connection.CreateCommand())
        {
            read.CommandText = "SELECT count(*) FROM tasks";
            read.ExecuteScalar();
        }

        return new Held(connection, transaction);
    }

    /// <summary>Someone else writing the file of a queue: holds its lock for writing until disposed.</summary>
    private static IDisposable Writing(QueueStore store)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = store.Database, Pooling = false }.ToString());
        connection.Open();
        return new Held(connection, connection.BeginTransaction(deferred: false));
    }

    private sealed class Held(SqliteConnection connection, SqliteTransaction transaction) : IDisposable
    {
        public void Dispose()
        {
            transaction.Dispose();
            connection.Dispose();
        }
    }

    [Fact]
    public async Task The_client_of_cid_lists_takes_gives_back_says_done_and_removes()
    {
        var task = await AddAsync("Add a dark theme");
        var queue = new QueueClient(_servers[0].CreateClient(), "http://localhost/", Token);

        Assert.Equal("http://localhost", queue.Server);
        Assert.Equal(task.Id, Assert.Single(await queue.ListAsync(default, QueueTaskStatus.Open)).Id);
        var mine = await queue.TakeAsync(task.Id, "Alex", default);
        var theirs = await queue.TakeAsync(task.Id, "Kim", default);
        Assert.True(mine.Accepted);
        Assert.False(theirs.Accepted);
        Assert.Equal("Alex", theirs.Task.TakenBy);

        Assert.False((await queue.ReleaseAsync(task.Id, "Kim", default))!.Accepted);
        Assert.True((await queue.ReleaseAsync(task.Id, "Alex", default))!.Accepted);
        await queue.TakeAsync(task.Id, "Kim", default);
        Assert.False((await queue.DoneAsync(task.Id, "Alex", "20261219-0900-add", null, default))!.Accepted);
        var done = await queue.DoneAsync(task.Id, "Kim", "20261219-0900-add", null, default);
        Assert.True(done!.Accepted);
        Assert.Equal((QueueTaskStatus.Done, "Kim", (string?)null), (done.Task.Status, done.Task.TakenBy, done.Task.PrUrl));

        // Taken out of the queue: one that someone has only by force, and then it is gone for whoever tells the queue about it.
        var other = await AddAsync("Export as CSV");
        await queue.TakeAsync(other.Id, "Alex", default);
        var kept = await queue.RemoveAsync(other.Id, force: false, default);
        Assert.Equal((false, QueueTaskStatus.Taken, "Alex"), (kept!.Accepted, kept.Task.Status, kept.Task.TakenBy));
        var removed = await queue.RemoveAsync(other.Id, force: true, default);
        Assert.Equal((true, other.Id), (removed!.Accepted, removed.Task.Id));
        Assert.Null(await queue.RemoveAsync(other.Id, force: true, default));
        Assert.Null(await queue.DoneAsync(other.Id, "Alex", "20261219-1000-export", null, default));
        Assert.Null(await queue.ReleaseAsync(other.Id, "Alex", default));
        Assert.True((await queue.RemoveAsync(task.Id, force: false, default))!.Accepted);
        Assert.Empty(await queue.ListAsync(default));

        // What goes wrong is said in a sentence for the user.
        var refused = await Assert.ThrowsAsync<PipelineException>(() => new QueueClient(_servers[0].CreateClient(), "http://localhost", "guessed").ListAsync(default));
        Assert.Contains("refused the token", refused.Message);
        var missing = await Assert.ThrowsAsync<PipelineException>(() => queue.TakeAsync("nothing", "Kim", default));
        Assert.Contains("There is no task nothing", missing.Message);
    }

    private async Task<QueueTask> AddAsync(string title) =>
        await Read<QueueTask>(await _http.PostAsync("/tasks", Body($$"""{ "repository": "{{Shop}}", "title": "{{title}}" }""")));

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<T> Read<T>(HttpResponseMessage response) =>
        JsonSerializer.Deserialize<T>(await response.Content.ReadAsStringAsync(), Json.Line)!;
}
