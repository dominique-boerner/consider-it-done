using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ConsiderItDone.Core;
using CsCheck;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ConsiderItDone.Queue.Tests;

/// <summary>
/// The queue tells the addresses of CID_QUEUE_WEBHOOKS what became of a task: receivers on this
/// machine, as a Jira hook or GitHub would be, that answer, fail, hang or redirect.
/// </summary>
public sealed class WebhookTests : IDisposable
{
    private const string Token = "s3cret";
    private const string Shop = "https://github.com/team/shop.git";

    /// <summary>A second a try, and three more tries soon after: what fails is noted in the log at once.</summary>
    private static readonly WebhookPatience Quick =
        new(TimeSpan.FromSeconds(1), [TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(50)], 1000);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "cid-tests", Guid.NewGuid().ToString("N")[..8]);
    private readonly List<WebApplicationFactory<Program>> _servers = [];
    private readonly List<Receiver> _receivers = [];

    public void Dispose()
    {
        foreach (var server in _servers) server.Dispose();
        foreach (var receiver in _receivers) receiver.Dispose();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>A queue on a folder of its own that tells these addresses, and a client that brings the token.</summary>
    private HttpClient Start(string webhooks, string? secret = null, WebhookPatience? patience = null, Said? log = null)
    {
        var server = Factory(webhooks, secret, patience, log);
        var http = server.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        return http;
    }

    private WebApplicationFactory<Program> Factory(string webhooks, string? secret = null, WebhookPatience? patience = null, Said? log = null)
    {
        var server = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("CID_QUEUE_TOKEN", Token);
            builder.UseSetting("CID_QUEUE_DATA", Path.Combine(_root, Guid.NewGuid().ToString("N")[..8]));
            builder.UseSetting("CID_QUEUE_WEBHOOKS", webhooks);
            if (secret is not null) builder.UseSetting("CID_QUEUE_WEBHOOK_SECRET", secret);
            if (log is not null) builder.ConfigureLogging(logging => logging.AddProvider(log));
            builder.ConfigureTestServices(services => services.AddSingleton(patience ?? Quick));
        });
        _servers.Add(server);
        return server;
    }

    private Receiver Keep(Receiver receiver)
    {
        _receivers.Add(receiver);
        return receiver;
    }

    [Fact]
    public async Task A_receiver_is_told_in_order_that_a_task_was_taken_given_back_taken_again_and_done_and_who_had_it()
    {
        var receiver = Keep(Receiver.Answering(204));
        var http = Start($"{receiver.Address}/hook");
        var task = await AddAsync(http, """, "key": "SHOP-123", "link": "https://issues.example.com/SHOP-123" """);
        var since = DateTimeOffset.UtcNow;

        Assert.Equal(HttpStatusCode.OK, (await http.PostAsync($"/tasks/{task.Id}/take", Body("""{ "by": "Alex" }"""))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsync($"/tasks/{task.Id}/release", Body("""{ "by": "Alex" }"""))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsync($"/tasks/{task.Id}/take", Body("""{ "by": "Kim" }"""))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsync($"/tasks/{task.Id}/done",
            Body("""{ "by": "Kim", "run_id": "20261221-1000-pay-by-invoice", "pr_url": "https://github.com/team/shop/pull/7" }"""))).StatusCode);

        await Waiting.UntilAsync(() => receiver.Received.Count >= 4, "four calls");
        var calls = receiver.Received.ToArray();
        Assert.Equal(["cid-taken", "cid-released", "cid-taken", "cid-done"], calls.Select(call => call.Json.GetProperty("event_type").GetString()));
        Assert.Equal(["taken", "released", "taken", "done"], calls.Select(call => call.Headers["X-Cid-Event"]));
        Assert.Equal(["taken", "released", "taken", "done"], calls.Select(call => call.Payload.GetProperty("event").GetString()));
        Assert.Equal(["Alex", "Alex", "Kim", "Kim"], calls.Select(call => call.Payload.GetProperty("taken_by").GetString()));
        Assert.All(calls, call =>
        {
            Assert.Equal(("POST", "/hook", "application/json; charset=utf-8"), (call.Method, call.PathAndQuery, call.Headers["Content-Type"]));
            Assert.StartsWith("cid-queue/", call.Headers["User-Agent"]);
            var told = call.Payload.GetProperty("task");
            Assert.Equal(
                (task.Id, "SHOP-123", "https://issues.example.com/SHOP-123", Shop, "Pay by invoice"),
                (told.GetProperty("id").GetString(), told.GetProperty("key").GetString(), told.GetProperty("link").GetString(),
                    told.GetProperty("repository").GetString(), told.GetProperty("title").GetString()));
            var at = call.Payload.GetProperty("at").GetDateTimeOffset();
            Assert.InRange(at, since, DateTimeOffset.UtcNow);
            Assert.Equal(TimeSpan.Zero, at.Offset);
            // GitHub takes at most ten properties at the top of client_payload.
            Assert.InRange(call.Payload.EnumerateObject().Count(), 1, 10);
        });
        Assert.Equal(4, calls.Select(call => call.Headers["X-Cid-Delivery"]).Distinct().Count());
        // The body has the id of the call as well, for a receiver that sees the body alone, as a workflow of GitHub or a rule of Jira.
        Assert.All(calls, call => Assert.Equal(call.Headers["X-Cid-Delivery"], call.Payload.GetProperty("delivery").GetString()));

        // The run is known once it is done, with its pull request; nulls are written as such.
        Assert.Equal(JsonValueKind.Null, calls[0].Payload.GetProperty("run_id").ValueKind);
        Assert.Equal(JsonValueKind.Null, calls[0].Payload.GetProperty("pr_url").ValueKind);
        Assert.Equal(
            ("20261221-1000-pay-by-invoice", "https://github.com/team/shop/pull/7"),
            (calls[3].Payload.GetProperty("run_id").GetString(), calls[3].Payload.GetProperty("pr_url").GetString()));
    }

    [Fact]
    public async Task Every_call_is_signed_with_the_secret_of_the_server_and_unsigned_without_one()
    {
        const string secret = "webhook-key-of-the-team";
        var signed = Keep(Receiver.Answering(204));
        var unsigned = Keep(Receiver.Answering(204));
        var withSecret = Start(signed.Address, secret);
        var without = Start(unsigned.Address);

        foreach (var http in new[] { withSecret, without })
        {
            var task = await AddAsync(http);
            await http.PostAsync($"/tasks/{task.Id}/take", Body("""{ "by": "Alex" }"""));
            await http.PostAsync($"/tasks/{task.Id}/release", Body("""{ "by": "Alex" }"""));
            await http.PostAsync($"/tasks/{task.Id}/done", null);
        }

        await Waiting.UntilAsync(() => signed.Received.Count >= 3 && unsigned.Received.Count >= 3, "three calls to each");
        Assert.All(signed.Received, call =>
        {
            var expected = "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), call.Body));
            Assert.Equal(expected, call.Headers["X-Cid-Signature"]);
            // The secret itself goes nowhere.
            Assert.DoesNotContain(secret, Encoding.UTF8.GetString(call.Body));
            Assert.DoesNotContain(call.Headers.AllKeys, name => call.Headers[name]!.Contains(secret, StringComparison.Ordinal));
        });
        Assert.All(unsigned.Received, call => Assert.Null(call.Headers["X-Cid-Signature"]));
    }

    [Fact]
    public async Task An_address_gets_the_headers_of_its_entry_and_its_path_and_query_as_written_and_another_none_of_them()
    {
        var jira = Keep(Receiver.Answering(200));
        var other = Keep(Receiver.Answering(200));
        var http = Start($"""
            {jira.Address}/hooks/a1b2?s=q X-Automation-Webhook-Token=s3cret
              Authorization=Bearer%20t0ken
            {other.Address}/other
            """);

        var task = await AddAsync(http);
        await http.PostAsync($"/tasks/{task.Id}/take", Body("""{ "by": "Alex" }"""));

        await Waiting.UntilAsync(() => !jira.Received.IsEmpty && !other.Received.IsEmpty, "a call to each");
        var toJira = Assert.Single(jira.Received);
        Assert.Equal(("/hooks/a1b2?s=q", "s3cret", "Bearer t0ken"), (toJira.PathAndQuery, toJira.Headers["X-Automation-Webhook-Token"], toJira.Headers["Authorization"]));
        var toOther = Assert.Single(other.Received);
        Assert.Equal(("/other", (string?)null, (string?)null), (toOther.PathAndQuery, toOther.Headers["X-Automation-Webhook-Token"], toOther.Headers["Authorization"]));
    }

    [Theory]
    [InlineData("down")]
    [InlineData("failing")]
    [InlineData("hanging")]
    public async Task A_receiver_that_is_down_fails_or_hangs_changes_nothing_of_the_task_and_the_others_are_told_all(string kind)
    {
        var bad = kind switch
        {
            "down" => Receiver.Down(),
            "failing" => Keep(Receiver.Answering(500)).Address,
            _ => Keep(Receiver.Holding()).Address,
        };
        var healthy = Keep(Receiver.Answering(204));
        var said = new Said();
        var patience = Quick with { Timeout = TimeSpan.FromMilliseconds(300) };
        var http = Start($"{bad}/hook {healthy.Address}/hook", patience: patience, log: said);
        var plain = Start("");

        // The same steps on a queue that tells nobody: they are answered alike, and the task reads alike.
        var answers = new List<string>();
        foreach (var queue in new[] { http, plain })
        {
            var task = await AddAsync(queue);
            var statuses = new List<HttpStatusCode>
            {
                (await queue.PostAsync($"/tasks/{task.Id}/take", Body("""{ "by": "Alex" }"""))).StatusCode,
                (await queue.PostAsync($"/tasks/{task.Id}/release", Body("""{ "by": "Alex" }"""))).StatusCode,
                (await queue.PostAsync($"/tasks/{task.Id}/done", Body("""{ "pr_url": "https://github.com/team/shop/pull/8" }"""))).StatusCode,
            };
            Assert.All(statuses, status => Assert.Equal(HttpStatusCode.OK, status));
            var read = JsonNodeOf(await (await queue.GetAsync($"/tasks/{task.Id}")).Content.ReadAsStringAsync());
            read.Remove("id");
            read.Remove("created_at");
            answers.Add(read.ToJsonString());
        }

        Assert.Equal(answers[0], answers[1]);
        Assert.Contains("\"status\":\"done\"", answers[0]);

        // The healthy one is told all; the bad one is noted once an event, by its scheme, host and port alone.
        await Waiting.UntilAsync(() => healthy.Received.Count >= 3, "three calls to the healthy receiver");
        Assert.Equal(["taken", "released", "done"], healthy.Received.Select(call => call.Headers["X-Cid-Event"]));
        await Waiting.UntilAsync(() => Failures(said).Count >= 3, "a warning for each of the three events");
        var failures = Failures(said);
        Assert.Equal(3, failures.Count);
        foreach (var (line, event_) in failures.Zip(new[] { "taken", "released", "done" }))
        {
            Assert.Contains($"{bad} could not be told that ", line);
            Assert.Contains($" was {event_}, after 4 tries: ", line);
            Assert.DoesNotContain($"{bad}/hook", line);
        }
    }

    [Fact]
    public async Task A_call_that_fails_is_tried_again_with_the_same_body_and_delivery_and_is_not_noted_once_it_went_through()
    {
        var receiver = Keep(Receiver.Answering(500, 500, 204));
        var said = new Said();
        var http = Start(receiver.Address, log: said);
        var task = await AddAsync(http);

        await http.PostAsync($"/tasks/{task.Id}/take", Body("""{ "by": "Alex" }"""));
        await http.PostAsync($"/tasks/{task.Id}/release", Body("""{ "by": "Alex" }"""));

        // The fourth call is the release: the take was through by then, as calls to one receiver go out in order.
        await Waiting.UntilAsync(() => receiver.Received.Count >= 4, "three tries of the take and the release");
        var calls = receiver.Received.ToArray();
        Assert.Equal(["taken", "taken", "taken", "released"], calls.Select(call => call.Headers["X-Cid-Event"]));
        Assert.Single(calls[..3].Select(call => call.Headers["X-Cid-Delivery"]).Distinct());
        Assert.All(calls[1..3], call => Assert.Equal(calls[0].Body, call.Body));
        Assert.NotEqual(calls[0].Headers["X-Cid-Delivery"], calls[3].Headers["X-Cid-Delivery"]);
        Assert.Empty(Failures(said));
    }

    [Fact]
    public async Task A_change_that_is_refused_and_one_that_is_not_told_call_nobody()
    {
        var receiver = Keep(Receiver.Answering(204));
        var http = Start(receiver.Address);
        var taken = await AddAsync(http);
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsync($"/tasks/{taken.Id}/take", Body("""{ "by": "Alex" }"""))).StatusCode);
        await Waiting.UntilAsync(() => !receiver.Received.IsEmpty, "the call of the take");

        // Refused: what someone else has, and what is not there.
        Assert.Equal(HttpStatusCode.Conflict, (await http.PostAsync($"/tasks/{taken.Id}/take", Body("""{ "by": "Kim" }"""))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await http.PostAsync($"/tasks/{taken.Id}/release", Body("""{ "by": "Kim" }"""))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await http.PostAsync($"/tasks/{taken.Id}/done", Body("""{ "by": "Kim" }"""))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsync("/tasks/nothing/take", Body("""{ "by": "Kim" }"""))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsync("/tasks/nothing/release", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsync("/tasks/nothing/done", null)).StatusCode);

        // Accepted, and not told: an open task given back, an assignment and its withdrawal.
        var open = await AddAsync(http);
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsync($"/tasks/{open.Id}/release", null)).StatusCode);
        var store = _servers[0].Services.GetRequiredService<QueueStore>();
        var alex = new Person("alex-id", "alex", "Alex Example", false);
        Assert.True(store.Assign(open.Id, alex)!.Accepted);
        Assert.True(store.Unassign(open.Id, alex.Id)!.Accepted);
        Assert.True(store.Assign(open.Id, alex)!.Accepted);

        // The machine takes what was assigned: told, and the only call since the first, as calls to a receiver go out in order.
        Assert.True(store.Take(open.Id, alex.FullName, null, alex.Id)!.Accepted);
        await Waiting.UntilAsync(() => receiver.Received.Count >= 2, "the call of the second take");
        var calls = receiver.Received.ToArray();
        Assert.Equal(2, calls.Length);
        Assert.Equal(
            [(taken.Id, "taken", "Alex"), (open.Id, "taken", "Alex Example")],
            calls.Select(call => (call.Payload.GetProperty("task").GetProperty("id").GetString(), call.Headers["X-Cid-Event"], call.Payload.GetProperty("taken_by").GetString())));
    }

    /// <summary>Settings the queue cannot read: the position of the bad part, and the bad part itself, which holds a secret.</summary>
    public static TheoryData<string, int, string> Unreadable => new()
    {
        { "ftp://hooks.example.com/s3cr3t-ftp", 1, "s3cr3t-ftp" },
        { "https://hooks.example.com/a http://[s3cr3t-nohost]/", 2, "s3cr3t-nohost" },
        { "https://user:s3cr3t-pw@hooks.example.com/a", 1, "s3cr3t-pw" },
        { "X-Automation-Webhook-Token=s3cr3t-before https://hooks.example.com/a", 1, "s3cr3t-before" },
        { "https://hooks.example.com/a s3cr3t-bare", 2, "s3cr3t-bare" },
        { "https://hooks.example.com/a X:Token=s3cr3t-name", 2, "s3cr3t-name" },
        { "https://hooks.example.com/a https://hooks.example.com/b X-Token=s3cr3t%0Aline", 3, "s3cr3t" },
        { "https://hooks.example.com/a X-Team=s3cr3t-B%C3%B6r", 2, "s3cr3t-B" },
        { "https://hooks.example.com/a =s3cr3t-noname", 2, "s3cr3t-noname" },
        { "https://hooks.example.com/a X-Token=", 2, "X-Token=" },
        { "https://hooks.example.com/a Content-Type=s3cr3t-type", 2, "s3cr3t-type" },
        { "https://hooks.example.com/a content-length=s3cr3t-length", 2, "s3cr3t-length" },
        { "https://hooks.example.com/a Host=s3cr3t-host", 2, "s3cr3t-host" },
        { "https://hooks.example.com/a Transfer-Encoding=s3cr3t-te", 2, "s3cr3t-te" },
        { "https://hooks.example.com/a X-Cid-Event=s3cr3t-event", 2, "s3cr3t-event" },
        { "https://hooks.example.com/a X-Cid-Delivery=s3cr3t-delivery", 2, "s3cr3t-delivery" },
        { "https://hooks.example.com/a x-cid-signature=s3cr3t-signature", 2, "s3cr3t-signature" },
    };

    [Theory]
    [MemberData(nameof(Unreadable))]
    public async Task A_setting_the_queue_cannot_read_keeps_it_from_starting_and_names_the_part_by_its_position_alone(string setting, int position, string secret)
    {
        var (settings, refusal) = WebhookSettings.Read(Settings(setting));

        Assert.NotNull(refusal);
        Assert.StartsWith($"The {position}. part of CID_QUEUE_WEBHOOKS is ", refusal);
        Assert.EndsWith("The queue does not start until it is right, or gone.", refusal);
        Assert.DoesNotContain(secret, refusal);
        Assert.DoesNotContain(setting.Split(' ')[position - 1], refusal);
        Assert.Empty(settings.Receivers);

        // The queue itself does not start, as without a token: its Program returns before it listens.
        var server = Factory(setting);
        var notStarted = await Assert.ThrowsAsync<InvalidOperationException>(() => server.CreateClient().GetAsync("/tasks"));
        Assert.Contains("server has not been started", notStarted.Message);
    }

    [Fact]
    public async Task An_address_or_a_header_named_in_a_task_is_never_called_nor_sent()
    {
        var receiver = Keep(Receiver.Answering(204));
        var elsewhere = Keep(Receiver.Answering(204));
        var http = Start($"{receiver.Address}/hook X-Entry=of-the-entry");
        var hostile = $$"""
            "webhook": "{{elsewhere.Address}}/webhook", "webhooks": ["{{elsewhere.Address}}/webhooks"],
            "callback_url": "{{elsewhere.Address}}/callback", "headers": { "X-Evil": "1", "Host": "{{elsewhere.Address}}" }
            """;

        var created = await http.PostAsync("/tasks", Body($$"""{ "repository": "{{Shop}}", "title": "Export", "link": "{{elsewhere.Address}}/link", {{hostile}} }"""));
        var task = await Read<QueueTask>(created);
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsync($"/tasks/{task.Id}/take", Body($$"""{ "by": "Alex", {{hostile}} }"""))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsync($"/tasks/{task.Id}/release", Body($$"""{ "by": "Alex", {{hostile}} }"""))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsync($"/tasks/{task.Id}/take", Body($$"""{ "by": "Alex", {{hostile}} }"""))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsync($"/tasks/{task.Id}/done", Body($$"""{ "by": "Alex", {{hostile}} }"""))).StatusCode);

        await Waiting.UntilAsync(() => receiver.Received.Count >= 4, "the four calls to the configured receiver");
        // A call elsewhere would go out beside these, not after them: it is given the time it would take.
        await Task.Delay(TimeSpan.FromSeconds(1));
        Assert.Empty(elsewhere.Received);
        string[] sent = ["Content-Type", "Content-Length", "Host", "User-Agent", "X-Cid-Event", "X-Cid-Delivery", "X-Entry", "Connection", "Expect"];
        Assert.All(receiver.Received, call =>
        {
            Assert.Equal("/hook", call.PathAndQuery);
            Assert.Equal("of-the-entry", call.Headers["X-Entry"]);
            Assert.All(call.Headers.AllKeys, name => Assert.Contains(name, sent, StringComparer.OrdinalIgnoreCase));
            Assert.StartsWith(new Uri(receiver.Address).Authority, call.Headers["Host"]);
        });
        // The link is passed along in the body, as the sender gave it, and nothing more of the task.
        Assert.Equal($"{elsewhere.Address}/link", receiver.Received.First().Payload.GetProperty("task").GetProperty("link").GetString());
        Assert.DoesNotContain("webhook", Encoding.UTF8.GetString(receiver.Received.First().Body));
    }

    [Fact]
    public async Task A_receiver_that_fails_is_noted_by_its_host_alone_and_no_secret_of_its_entry_is_logged()
    {
        string[] secrets = ["path-s3cr3t", "query-s3cr3t", "header-s3cr3t", "bearer-s3cr3t", "signing-s3cr3t"];
        var down = Receiver.Down();
        var said = new Said();
        var http = Start(
            $"{down}/hooks/path-s3cr3t?token=query-s3cr3t X-Automation-Webhook-Token=header-s3cr3t Authorization=Bearer%20bearer-s3cr3t",
            secret: "signing-s3cr3t", patience: Quick with { Timeout = TimeSpan.FromMilliseconds(300) }, log: said);

        var task = await AddAsync(http);
        await http.PostAsync($"/tasks/{task.Id}/take", Body("""{ "by": "Alex" }"""));

        await Waiting.UntilAsync(() => Failures(said).Count >= 1, "the warning of the failed call");
        Assert.Contains($"{down} could not be told that", Assert.Single(Failures(said)));
        Assert.Contains(said.Lines, line => line.Contains($"Tells 1 receiver ({down})", StringComparison.Ordinal));
        foreach (var secret in secrets) Assert.DoesNotContain(said.Lines, line => line.Contains(secret, StringComparison.Ordinal));

        // A setting that is refused does not say its text either.
        var (_, refusal) = WebhookSettings.Read(Settings($"{down}/hooks/path-s3cr3t Bad:Name=header-s3cr3t"));
        Assert.NotNull(refusal);
        foreach (var secret in secrets) Assert.DoesNotContain(secret, refusal);
    }

    [Fact]
    public async Task A_receiver_that_redirects_is_not_followed_and_its_call_counts_as_failed()
    {
        var inside = Keep(Receiver.Answering(204));
        var redirecting = Keep(Receiver.Redirecting($"{inside.Address}/admin"));
        var said = new Said();
        var http = Start($"{redirecting.Address}/hook X-Automation-Webhook-Token=s3cret", log: said);

        var task = await AddAsync(http);
        await http.PostAsync($"/tasks/{task.Id}/take", Body("""{ "by": "Alex" }"""));

        await Waiting.UntilAsync(() => Failures(said).Count >= 1, "the warning of the redirected call");
        Assert.Contains("after 4 tries: it answered 307", Assert.Single(Failures(said)));
        Assert.Equal(4, redirecting.Received.Count);
        Assert.Empty(inside.Received);
    }

    [Fact]
    public async Task Changes_are_answered_at_once_while_a_receiver_holds_its_call_and_what_it_is_behind_by_beyond_its_backlog_is_dropped()
    {
        var holding = Keep(Receiver.Holding());
        var said = new Said();
        var http = Start(holding.Address, patience: Quick with { Timeout = TimeSpan.FromMinutes(5), Backlog = 2 }, log: said);
        var task = await AddAsync(http);
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsync($"/tasks/{task.Id}/take", Body("""{ "by": "Alex" }"""))).StatusCode);
        await Waiting.UntilAsync(() => !holding.Received.IsEmpty, "the first call, which is held");

        // Four more changes, each answered while the first call is still held: no request waits for a receiver.
        foreach (var (change, body) in new[] { ("release", """{ "by": "Alex" }"""), ("take", """{ "by": "Kim" }"""), ("release", """{ "by": "Kim" }"""), ("done", "{}") })
        {
            Assert.Equal(HttpStatusCode.OK, (await http.PostAsync($"/tasks/{task.Id}/{change}", Body(body))).StatusCode);
        }

        Assert.Single(holding.Received);
        Assert.Equal(QueueTaskStatus.Done, (await Read<QueueTask>(await http.GetAsync($"/tasks/{task.Id}"))).Status);

        // Two wait behind the held one, the newest: the receiver is still told where the task stands last. The two oldest were dropped, each noted.
        await Waiting.UntilAsync(() => Dropped(said).Count >= 2, "two dropped calls");
        var dropped = Dropped(said);
        Assert.Equal(2, dropped.Count);
        Assert.All(dropped, line => Assert.Contains($"{holding.Address} is 2 calls behind", line));
        Assert.Contains(" was released, is dropped untold", dropped[0]);
        Assert.Contains(" was taken, is dropped untold", dropped[1]);
    }

    [Fact]
    public async Task A_call_larger_than_a_call_may_be_is_told_to_nobody_and_noted()
    {
        var receiver = Keep(Receiver.Answering(204));
        var said = new Said();
        var http = Start(receiver.Address, log: said);
        var huge = await Read<QueueTask>(await http.PostAsync("/tasks", Body($$"""{ "repository": "{{Shop}}", "title": "{{new string('x', Webhooks.MostBytes)}}" }""")));
        var task = await AddAsync(http);

        Assert.Equal(HttpStatusCode.OK, (await http.PostAsync($"/tasks/{huge.Id}/take", Body("""{ "by": "Alex" }"""))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await http.PostAsync($"/tasks/{task.Id}/take", Body("""{ "by": "Alex" }"""))).StatusCode);

        // The second call is the only one: nothing of the first was put in line before it.
        await Waiting.UntilAsync(() => !receiver.Received.IsEmpty, "the call of the second take");
        Assert.Equal(task.Id, Assert.Single(receiver.Received).Payload.GetProperty("task").GetProperty("id").GetString());
        var noted = Assert.Single(said.Lines, line => line.Contains("is told to nobody", StringComparison.Ordinal));
        Assert.Contains($"was taken is told to nobody: its call would have ", noted);
        Assert.Contains($"a call has {Webhooks.MostBytes} at most", noted);
    }

    /// <summary>
    /// Changes of one task made at the same moment are told in the order they were written: each
    /// one begins where the one told before it ended, and the last one told is where the task stands.
    /// </summary>
    [Fact]
    public async Task Changes_made_at_the_same_moment_are_told_in_the_order_they_were_written()
    {
        var store = new QueueStore(Path.Combine(_root, "order"));
        var id = store.Add(Shop, "Task", "", "", null).Task.Id;
        var heard = new List<(QueueTaskStatus Before, QueueTaskStatus After)>();
        store.TaskChanged += (before, after) =>
        {
            lock (heard) heard.Add((before.Status, after.Status));
        };
        // As the pages are drawn anew after a change, which reads the file and takes a while, longer or shorter.
        store.Changed += () => Thread.Sleep(Random.Shared.Next(0, 4));

        // A take is accepted where the task is open; a release and a done by hand always are.
        await Task.WhenAll(Enumerable.Range(0, 6).Select(who => Task.Run(() =>
        {
            for (var i = 0; i < 60; i++)
            {
                switch ((who + i) % 3)
                {
                    case 0: store.Take(id, $"dev-{who}", null); break;
                    case 1: store.Release(id, null); break;
                    default: store.Done(id, null, null, null); break;
                }
            }
        })));

        Assert.NotEmpty(heard);
        for (var i = 1; i < heard.Count; i++) Assert.True(heard[i].Before == heard[i - 1].After, $"Change {i} began at {heard[i].Before}, but the one told before it ended at {heard[i - 1].After}.");
        Assert.Equal(store.Get(id)!.Status, heard[^1].After);
    }

    /// <summary>
    /// Whatever is done to a task, in whatever order, a receiver that follows what it is told knows
    /// where it stands: taken while it is taken, open while it is open or only assigned, done while
    /// it is done; and it is told who has it. A refused change tells nothing.
    /// </summary>
    [Fact]
    public void Whatever_is_done_to_a_task_a_receiver_that_follows_the_events_knows_where_it_stands_and_who_has_it()
    {
        // One store for all samples, which CsCheck runs side by side: each has a task of its own, and hears of it alone.
        var store = new QueueStore(Path.Combine(_root, "property"));
        Person[] people = [new("alex-id", "alex", "Alex", false), new("kim-id", "kim", "Kim", false)];

        Gen.Select(Gen.Int[0, 7], Gen.Int[0, 1]).Array[1, 12].Sample(steps =>
        {
            var id = store.Add(Shop, "Task", "", "", null).Task.Id;
            var told = new List<(string Id, string Event, string? TakenBy)>();
            void Hear(QueueTask before, QueueTask after)
            {
                if (after.Id != id || Webhooks.EventOf(before, after) is not { } said) return;
                var payload = JsonDocument.Parse(Webhooks.Body(said, before, after, DateTimeOffset.UtcNow, "delivery")).RootElement.GetProperty("client_payload");
                told.Add((after.Id, said, payload.GetProperty("taken_by").GetString()));
            }

            store.TaskChanged += Hear;
            try
            {
                Play(id, steps, told);
            }
            finally
            {
                store.TaskChanged -= Hear;
            }
        }, iter: 100, print: steps => string.Join(", ", steps.Select(step => $"{step.Item1}/{step.Item2}")));

        void Play(string id, (int Act, int Who)[] steps, List<(string Id, string Event, string? TakenBy)> told)
        {
            var (believed, owner) = ("open", (string?)null);
            foreach (var (act, who) in steps)
            {
                var person = people[who];
                var before = store.Get(id)!;
                var count = told.Count;
                var answer = act switch
                {
                    0 => store.Take(id, person.FullName, null),
                    1 => store.Take(id, person.FullName, null, person.Id),
                    2 => store.Assign(id, person),
                    3 => store.Unassign(id, person.Id),
                    4 => store.Release(id, person.FullName),
                    5 => store.Release(id, null),
                    6 => store.Done(id, person.FullName, "run", "https://github.com/team/shop/pull/1"),
                    _ => store.Done(id, null, null, null),
                };

                Assert.True(told.Count - count <= 1);
                if (!answer!.Accepted) Assert.Equal(count, told.Count);
                if (told.Count > count)
                {
                    var (taskId, said, takenBy) = told[^1];
                    Assert.Equal(id, taskId);
                    (believed, owner) = said switch
                    {
                        "taken" => ("taken", takenBy),
                        "released" => ("open", null),
                        _ => ("done", takenBy),
                    };
                    if (said == "released") Assert.Equal(before.TakenBy, takenBy);
                }

                var now = store.Get(id)!;
                Assert.Equal(now.Status == QueueTaskStatus.Assigned ? "open" : now.Status.ToString().ToLowerInvariant(), believed);
                if (now.Status is QueueTaskStatus.Taken or QueueTaskStatus.Done) Assert.Equal(now.TakenBy, owner);
            }
        }
    }

    /// <summary>Whatever addresses and headers are written, as the documents say, they are read back as they were.</summary>
    [Fact]
    public void Addresses_and_headers_written_as_the_setting_says_are_read_back_as_they_were()
    {
        const string tokenCharacters = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789!#$%&'*+-.^_`|~";
        var names = Gen.String[Gen.Char[tokenCharacters], 1, 12].Where(name => !WebhookSettings.Reserved.Contains(name, StringComparer.OrdinalIgnoreCase));
        // What HttpClient sends in a header: visible ASCII and the space.
        var values = Gen.String[Gen.Char[" !\"#$%&'()*+,-./0123456789:;<=>?@AZaz[\\]^_`{|}~"], 1, 24];
        string[] schemes = ["http", "https", "HTTPS"];
        var addresses = Gen.Select(Gen.Int[0, schemes.Length - 1].Select(i => schemes[i]),Gen.String[Gen.Char["abcdefghij"], 1, 8], Gen.Int[0, 65535], Gen.String[Gen.Char["abc0123/-_"], 0, 16], Gen.String[Gen.Char["abc=&%20"], 0, 12],
            (scheme, host, port, path, query) => $"{scheme}://{host}.example.com{(port == 0 ? "" : $":{port}")}/{path}{(query.Length > 0 ? "?" + query : "")}");
        var receivers = Gen.Select(addresses, Gen.Select(names, values).Array[0, 3]).Array[0, 4];

        receivers.Sample(written =>
        {
            // An '=' in a value is written as it is, as base64 has it: a header is split at its first.
            var setting = string.Join("\n  ", written.Select(receiver =>
                string.Join(" ", receiver.Item2.Select(header => $"{header.Item1}={Uri.EscapeDataString(header.Item2).Replace("%3D", "=")}").Prepend(receiver.Item1))));

            var (settings, refusal) = WebhookSettings.Read(Settings(setting));

            Assert.Null(refusal);
            Assert.Equal(written.Length, settings.Receivers.Count);
            for (var i = 0; i < written.Length; i++)
            {
                Assert.Equal(new Uri(written[i].Item1), settings.Receivers[i].Address);
                Assert.Equal(written[i].Item2.Select(header => KeyValuePair.Create(header.Item1, header.Item2)), settings.Receivers[i].Headers);
            }
        }, iter: 500);
    }

    private static IConfiguration Settings(string webhooks) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["CID_QUEUE_WEBHOOKS"] = webhooks }).Build();

    private static List<string> Failures(Said said) => [.. said.Lines.Where(line => line.Contains(" could not be told that ", StringComparison.Ordinal))];

    private static List<string> Dropped(Said said) => [.. said.Lines.Where(line => line.Contains("is dropped untold", StringComparison.Ordinal))];

    private static async Task<QueueTask> AddAsync(HttpClient http, string more = "") =>
        await Read<QueueTask>(await http.PostAsync("/tasks", Body($$"""{ "repository": "{{Shop}}", "title": "Pay by invoice" {{more}} }""")));

    private static System.Text.Json.Nodes.JsonObject JsonNodeOf(string json) => System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject();

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<T> Read<T>(HttpResponseMessage response) =>
        JsonSerializer.Deserialize<T>(await response.Content.ReadAsStringAsync(), Json.Line)!;
}
