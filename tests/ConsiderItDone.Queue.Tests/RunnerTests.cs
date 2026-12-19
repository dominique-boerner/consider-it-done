using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ConsiderItDone.Core;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace ConsiderItDone.Queue.Tests;

/// <summary>
/// A developer assigns a task to themselves, and the runner of their machine, connected to the hub
/// with the token of that machine, is told. The runner is played here: a connection that notes
/// what it is sent and says what a runner says.
/// </summary>
public sealed class RunnerTests : IAsyncDisposable
{
    private const string Token = "s3cret";
    private const string Server = "http://localhost";
    private const string Shop = "https://github.com/team/shop.git";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "cid-tests", Guid.NewGuid().ToString("N")[..8]);
    private readonly WebApplicationFactory<Program> _server;
    private readonly HttpClient _http;
    private readonly List<HubConnection> _connections = [];

    public RunnerTests()
    {
        _server = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("CID_QUEUE_TOKEN", Token);
            builder.UseSetting("CID_QUEUE_DATA", Path.Combine(_root, "queue"));
            TestSignIn.Use(builder);
        });
        _http = _server.CreateClient();
    }

    private static readonly Person Alex = TestSignIn.Person(TestSignIn.Alex);
    private static readonly Person Kim = TestSignIn.Person(TestSignIn.Kim);

    private Runners Runners => _server.Services.GetRequiredService<Runners>();

    public async ValueTask DisposeAsync()
    {
        foreach (var connection in _connections) await connection.DisposeAsync();
        await _server.DisposeAsync();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private async Task<string> JoinAsync(Person person, string machine)
    {
        var started = await QueueLogin.StartAsync(_http, Server, machine, default);
        Assert.True(_server.Services.GetRequiredService<Machines>().Confirm(started.UserCode, person));
        return (await QueueLogin.WaitAsync(_http, Server, started, TimeProvider.System, default))!.Token;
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

    private async Task<QueueTask> PostedAsync(string key)
    {
        var answer = await As(Token).PostAsync("/tasks", Body($$"""{"repository": "{{Shop}}", "title": "Add a greeting", "key": "{{key}}"}"""));
        Assert.Equal(HttpStatusCode.Created, answer.StatusCode);
        return await TaskAsync(answer);
    }

    /// <summary>A played runner: connected as cid runner connects, over the server of the test.</summary>
    private sealed class PlayedRunner(HubConnection connection)
    {
        public HubConnection Connection => connection;
        public List<List<QueueTask>> Assigned { get; } = [];
        public List<string> Watched { get; } = [];
        public List<RunAnswer> Answers { get; } = [];
        public List<RunCommand> Commands { get; } = [];
        public bool Replaced { get; set; }

        /// <summary>What it answers when asked to do something: what went wrong, or null.</summary>
        public string? Says { get; set; }

        public Task HelloAsync(params string[] runs) => connection.SendAsync(RunnerProtocol.Hello, RunnerProtocol.Write(new RunnerHello
        {
            Machine = "alex-laptop",
            Version = "1.2.3",
            Repositories = [new ServedRepository { Name = "shop", Remote = Remotes.Normal(Shop) }],
            Runs = [.. runs],
        }));

        public Task RunAsync(string id, RunStatus status, RunPrompt? prompt = null) => connection.SendAsync(RunnerProtocol.Run, RunnerProtocol.Write(new RunReport
        {
            State = new RunState { Id = id, Task = "Add a greeting", Status = status, CreatedAt = DateTimeOffset.UtcNow },
            Hosted = true,
            Active = status is RunStatus.Running or RunStatus.Waiting,
            Prompt = prompt,
            Repository = "shop",
        }));

        public Task ChatAsync(string run, int from, params string[] texts) => connection.SendAsync(RunnerProtocol.Chat, run, from,
            RunnerProtocol.Write(texts.Select(text => new ChatEntry { Kind = ChatKind.Said, Agent = "analyst", Text = text }).ToList()));
    }

    private async Task<PlayedRunner> ConnectAsync(string token)
    {
        var connection = new HubConnectionBuilder()
            .WithUrl(Server + RunnerProtocol.Path, options =>
            {
                options.HttpMessageHandlerFactory = _ => _server.Server.CreateHandler();
                options.Transports = HttpTransportType.LongPolling;
                options.AccessTokenProvider = () => Task.FromResult<string?>(token);
            })
            .Build();
        _connections.Add(connection);
        var runner = new PlayedRunner(connection);
        connection.On<string>(RunnerProtocol.Assigned, json => { lock (runner.Assigned) runner.Assigned.Add(RunnerProtocol.Read<List<QueueTask>>(json)!); });
        connection.On<string>(RunnerProtocol.Watch, id => { lock (runner.Watched) runner.Watched.Add(id); });
        connection.On<string, string?>(RunnerProtocol.Answer, json =>
        {
            runner.Answers.Add(RunnerProtocol.Read<RunAnswer>(json)!);
            return runner.Says;
        });
        connection.On<string, string?>(RunnerProtocol.Command, json =>
        {
            runner.Commands.Add(RunnerProtocol.Read<RunCommand>(json)!);
            return runner.Says;
        });
        connection.On(RunnerProtocol.Replaced, () => { runner.Replaced = true; });
        await connection.StartAsync();
        return runner;
    }

    private static async Task UntilAsync(Func<bool> what)
    {
        for (var tries = 0; tries < 500 && !what(); tries++) await Task.Delay(20);
        Assert.True(what(), "What was waited for did not come.");
    }

    [Fact]
    public async Task A_task_is_assigned_to_the_developer_of_the_token_and_to_nobody_else()
    {
        var alex = As(await JoinAsync(Alex, "alex-laptop"));
        var kim = As(await JoinAsync(Kim, "kim-desktop"));
        var task = await PostedAsync("SHOP-1");

        // The token of the team is nobody's, and nobody can be named.
        Assert.Equal(HttpStatusCode.Forbidden, (await As(Token).PostAsync($"/tasks/{task.Id}/assign", Body("""{"by": "Kim Example"}"""))).StatusCode);

        // Whatever the body names, it is assigned to whose token it is.
        var answer = await alex.PostAsync($"/tasks/{task.Id}/assign", Body("""{"by": "Kim Example", "person": "kim"}"""));
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var assigned = await TaskAsync(answer);
        Assert.Equal((QueueTaskStatus.Assigned, "Alex Example", Alex.Id), (assigned.Status, assigned.TakenBy, assigned.Person));

        // Not open any more: nobody else assigns or takes it, with the token of a machine or of the team.
        Assert.Equal(HttpStatusCode.Conflict, (await kim.PostAsync($"/tasks/{task.Id}/assign", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await kim.PostAsync($"/tasks/{task.Id}/take", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await As(Token).PostAsync($"/tasks/{task.Id}/take", Body("""{"by": "Alex Example"}"""))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await kim.PostAsync($"/tasks/{task.Id}/unassign", null)).StatusCode);

        // The same key is not posted a second time while it is assigned.
        var again = await As(Token).PostAsync("/tasks", Body($$"""{"repository": "{{Shop}}", "title": "Add a greeting", "key": "SHOP-1"}"""));
        Assert.Equal((HttpStatusCode.OK, task.Id), (again.StatusCode, (await TaskAsync(again)).Id));

        // What is mine, and what is assigned.
        var mine = JsonSerializer.Deserialize<List<QueueTask>>(await alex.GetStringAsync("/tasks?status=assigned&mine=true"), Json.Line)!;
        Assert.Equal(task.Id, Assert.Single(mine).Id);
        Assert.Equal("[]", await kim.GetStringAsync("/tasks?status=assigned&mine=true"));
        Assert.Equal("[]", await As(Token).GetStringAsync("/tasks?mine=true"));
        Assert.Equal(HttpStatusCode.BadRequest, (await alex.GetAsync("/tasks?mine=perhaps")).StatusCode);

        // Its developer's machine takes it, and it is theirs as any task they took.
        var taken = await TaskAsync(await alex.PostAsync($"/tasks/{task.Id}/take", Body("""{"run_id": "run-1"}""")));
        Assert.Equal((QueueTaskStatus.Taken, "Alex Example", Alex.Id, "run-1"), (taken.Status, taken.TakenBy, taken.Person, taken.RunId));
        // Taken: the assignment is not withdrawn any more.
        Assert.Equal(HttpStatusCode.Conflict, (await alex.PostAsync($"/tasks/{task.Id}/unassign", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await alex.PostAsync("/tasks/none/assign", null)).StatusCode);
    }

    [Fact]
    public async Task An_assignment_no_machine_took_yet_is_withdrawn_and_the_task_is_open_again()
    {
        var alex = As(await JoinAsync(Alex, "alex-laptop"));
        var task = await PostedAsync("SHOP-2");
        await alex.PostAsync($"/tasks/{task.Id}/assign", null);

        var answer = await alex.PostAsync($"/tasks/{task.Id}/unassign", null);
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        var open = await TaskAsync(answer);
        Assert.Equal((QueueTaskStatus.Open, (string?)null, (string?)null), (open.Status, open.TakenBy, open.Person));

        // Open for anyone, as before.
        var kim = As(await JoinAsync(Kim, "kim-desktop"));
        Assert.Equal(HttpStatusCode.OK, (await kim.PostAsync($"/tasks/{task.Id}/assign", null)).StatusCode);
    }

    [Fact]
    public async Task The_runner_of_a_developer_is_told_what_is_assigned_to_them_at_once_and_when_it_connects()
    {
        var token = await JoinAsync(Alex, "alex-laptop");
        var first = await PostedAsync("SHOP-1");

        // Assigned while no runner is connected.
        await As(token).PostAsync($"/tasks/{first.Id}/assign", null);
        Assert.False(Runners.Of(Alex.Id).Connected);

        var runner = await ConnectAsync(token);
        await runner.HelloAsync();
        await UntilAsync(() => runner.Assigned.Count == 1);
        Assert.Equal(first.Id, Assert.Single(runner.Assigned[0]).Id);
        var view = Runners.Of(Alex.Id);
        Assert.Equal((true, "alex-laptop", "1.2.3", Remotes.Normal(Shop)), (view.Connected, view.Machine, view.Version, Assert.Single(view.Repositories).Remote));

        // Assigned while it is connected: told at once. Kim's runner hears nothing of it.
        var kims = await ConnectAsync(await JoinAsync(Kim, "kim-desktop"));
        await kims.HelloAsync();
        var second = await PostedAsync("SHOP-2");
        await As(token).PostAsync($"/tasks/{second.Id}/assign", null);
        await UntilAsync(() => runner.Assigned.Count == 2);
        Assert.Equal([first.Id, second.Id], runner.Assigned[1].Select(task => task.Id));
        Assert.Empty(kims.Assigned);

        await runner.Connection.StopAsync();
        await UntilAsync(() => !Runners.Of(Alex.Id).Connected);
        Assert.True(Runners.Of(Kim.Id).Connected);
    }

    [Fact]
    public async Task A_runner_connects_with_the_token_of_a_machine_only()
    {
        // The token of the team is nobody's: the connection is ended, and nobody has a runner by it.
        var team = await ConnectAsync(Token);
        await UntilAsync(() => team.Connection.State == HubConnectionState.Disconnected);

        var unknown = await Assert.ThrowsAnyAsync<HttpRequestException>(() => ConnectAsync("cid_not-a-token"));
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        Assert.False(Runners.Of(Alex.Id).Connected);

        // A second runner of the same developer takes the place of the first, which is told.
        var token = await JoinAsync(Alex, "alex-laptop");
        var first = await ConnectAsync(token);
        var second = await ConnectAsync(token);
        await UntilAsync(() => first.Replaced);
        Assert.False(second.Replaced);
        await first.Connection.StopAsync();
        await Task.Delay(100);
        Assert.True(Runners.Of(Alex.Id).Connected);
    }

    [Fact]
    public async Task What_a_runner_says_of_its_runs_is_known_to_its_developer_only_and_goes_with_the_runs_that_are_gone()
    {
        var runner = await ConnectAsync(await JoinAsync(Alex, "alex-laptop"));
        var changed = 0;
        Runners.Changed += person => { if (person == Alex.Id) Interlocked.Increment(ref changed); };
        await runner.HelloAsync("run-1", "run-2");
        var asks = new RunPrompt { Id = "p1", Kind = RunPrompt.Rule, Payload = JsonSerializer.SerializeToElement(new RuleAsked { Rule = "Name what a button does." }, Json.Line) };
        await runner.RunAsync("run-1", RunStatus.Waiting, asks);
        await runner.RunAsync("run-2", RunStatus.Done);
        await UntilAsync(() => Runners.Of(Alex.Id).Runs.Count == 2);
        Assert.True(changed >= 3);

        var run = Runners.Of(Alex.Id).Runs.Single(report => report.State.Id == "run-1");
        Assert.Equal((RunStatus.Waiting, "shop", "Name what a button does."), (run.State.Status, run.Repository, run.Prompt!.As<RuleAsked>()!.Rule));
        Assert.Empty(Runners.Of(Kim.Id).Runs);

        // The same run, said again: as it is now.
        await runner.RunAsync("run-1", RunStatus.Running);
        await UntilAsync(() => Runners.Of(Alex.Id).Runs.Single(report => report.State.Id == "run-1").Prompt is null);

        // Its conversation, once someone looks at it: from the beginning, then what is added.
        Assert.Null(Runners.ChatOf(Alex.Id, "run-1"));
        Runners.Watch(Alex.Id, "run-1");
        await UntilAsync(() => runner.Watched.Count == 1);
        await runner.ChatAsync("run-1", 0, "I read the code.", "I have a question.");
        await runner.ChatAsync("run-1", 2, "Here is the plan.");
        await UntilAsync(() => Runners.ChatOf(Alex.Id, "run-1")?.Count == 3);
        Assert.Equal(["I read the code.", "I have a question.", "Here is the plan."], Runners.ChatOf(Alex.Id, "run-1")!.Select(entry => entry.Text));
        Assert.Null(Runners.ChatOf(Kim.Id, "run-1"));

        // What does not fit to what is here is not added, and the runner is asked for all of it anew.
        await runner.ChatAsync("run-1", 7, "Out of order.");
        await UntilAsync(() => runner.Watched.Count == 2);
        Assert.Equal(3, Runners.ChatOf(Alex.Id, "run-1")!.Count);
        await runner.ChatAsync("run-1", 0, "From the beginning.");
        await UntilAsync(() => Runners.ChatOf(Alex.Id, "run-1")?.Count == 1);

        // A run the machine no longer has is gone here, with its conversation.
        await runner.HelloAsync("run-2");
        await UntilAsync(() => Runners.Of(Alex.Id).Runs.Count == 1);
        Assert.Null(Runners.ChatOf(Alex.Id, "run-1"));

        // Disconnected: what it said last stays to be seen, and nothing of it is at work.
        await runner.Connection.StopAsync();
        await UntilAsync(() => !Runners.Of(Alex.Id).Connected);
        Assert.Equal("run-2", Assert.Single(Runners.Of(Alex.Id).Runs).State.Id);
    }

    [Fact]
    public async Task An_answer_and_a_command_reach_the_runner_of_whoever_gives_them_and_what_it_says_comes_back()
    {
        var runner = await ConnectAsync(await JoinAsync(Alex, "alex-laptop"));
        var kims = await ConnectAsync(await JoinAsync(Kim, "kim-desktop"));
        await runner.HelloAsync();
        await kims.HelloAsync();

        var answer = new RunAnswer { RunId = "run-1", PromptId = "p1", Answer = JsonSerializer.SerializeToElement(new PlanDecision(PlanChoice.Revise, "Smaller."), Json.Line) };
        Assert.Null(await Runners.AnswerAsync(Alex.Id, answer));
        var got = Assert.Single(runner.Answers);
        Assert.Equal(("run-1", "p1", "Smaller."), (got.RunId, got.PromptId, got.Answer.Deserialize<PlanDecision>(Json.Line)!.Feedback));

        runner.Says = "This run is at work.";
        Assert.Equal("This run is at work.", await Runners.CommandAsync(Alex.Id, new RunCommand { RunId = "run-1", Verb = RunCommand.Resume }));
        Assert.Equal(RunCommand.Resume, Assert.Single(runner.Commands).Verb);

        // Nothing of it reached Kim's machine.
        Assert.Empty(kims.Answers);
        Assert.Empty(kims.Commands);

        // No runner: said, and nothing is kept to be done later.
        await runner.Connection.StopAsync();
        await UntilAsync(() => !Runners.Of(Alex.Id).Connected);
        Assert.Equal(Runners.NotConnected, await Runners.CommandAsync(Alex.Id, new RunCommand { RunId = "run-1", Verb = RunCommand.Abort }));
        Assert.Equal(Runners.NotConnected, await Runners.AnswerAsync(Alex.Id, answer));
    }
}
