using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ConsiderItDone.Core;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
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
    private HttpClient Start(ILoggerProvider? log = null)
    {
        var server = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("CID_QUEUE_TOKEN", Token);
            builder.UseSetting("CID_QUEUE_DATA", Data);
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
    public async Task A_task_posted_with_a_key_and_a_link_is_worked_under_them_and_each_post_is_a_task_of_its_own()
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

        // Posted again, it is a task of its own: one POST takes one task.
        Assert.Equal(HttpStatusCode.Created, (await _http.PostAsync("/tasks", Body(posted))).StatusCode);
        Assert.Equal(2, (await Read<List<QueueTask>>(await _http.GetAsync("/tasks?status=open"))).Count);

        // There is no other way in.
        Assert.Equal(HttpStatusCode.NotFound, (await _http.PostAsync($"/jira?repository={Uri.EscapeDataString(Shop)}", Body(posted))).StatusCode);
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
        Assert.DoesNotContain(Directory.EnumerateFiles(Data), file => !file.EndsWith(".json", StringComparison.Ordinal));
    }

    [Fact]
    public void A_change_that_cannot_be_written_is_not_held_either()
    {
        var store = new QueueStore(Path.Combine(_root, "held"));
        var task = store.Add(Shop, "Add a dark theme", "", "", null);
        var blocked = Path.Combine(store.Folder, task.Id + ".tmp");

        // While its file cannot be written, as while a virus scanner holds it, taking it fails, and it stays open for anyone.
        Directory.CreateDirectory(blocked);
        Assert.True(Assert.ThrowsAny<Exception>(() => store.Take(task.Id, "Alex", null)) is IOException or UnauthorizedAccessException);
        Assert.Equal((QueueTaskStatus.Open, (string?)null), (store.Get(task.Id)!.Status, store.Get(task.Id)!.TakenBy));
        Assert.Equal(QueueTaskStatus.Open, new QueueStore(store.Folder).Get(task.Id)!.Status);

        Directory.Delete(blocked);
        Assert.True(store.Take(task.Id, "Kim", null)!.Accepted);

        // Given back or done while it cannot be written: it stays Kim's.
        Directory.CreateDirectory(blocked);
        Assert.ThrowsAny<Exception>(() => store.Release(task.Id, "Kim"));
        Assert.ThrowsAny<Exception>(() => store.Done(task.Id, "Kim", "20261219-shop", "https://example.invalid/pull/1"));
        var held = store.Get(task.Id)!;
        Assert.Equal((QueueTaskStatus.Taken, "Kim", (string?)null), (held.Status, held.TakenBy, held.PrUrl));
        Assert.Equal(QueueTaskStatus.Taken, new QueueStore(store.Folder).Get(task.Id)!.Status);

        Directory.Delete(blocked);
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
    public async Task The_client_of_cid_lists_takes_gives_back_and_says_done()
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

        Assert.False((await queue.ReleaseAsync(task.Id, "Kim", default)).Accepted);
        Assert.True((await queue.ReleaseAsync(task.Id, "Alex", default)).Accepted);
        await queue.TakeAsync(task.Id, "Kim", default);
        Assert.False((await queue.DoneAsync(task.Id, "Alex", "20261219-0900-add", null, default)).Accepted);
        var done = await queue.DoneAsync(task.Id, "Kim", "20261219-0900-add", null, default);
        Assert.True(done.Accepted);
        Assert.Equal((QueueTaskStatus.Done, "Kim", (string?)null), (done.Task.Status, done.Task.TakenBy, done.Task.PrUrl));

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
