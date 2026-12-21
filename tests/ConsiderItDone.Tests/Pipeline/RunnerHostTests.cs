using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using ConsiderItDone.Core;

namespace ConsiderItDone.Tests;

/// <summary>
/// The runner of a developer's machine, with a played server: what it is told and what it tells is
/// noted here, as <see cref="PipelineTestBase.FakeQueue"/> plays the queue.
/// </summary>
public class RunnerHostTests : PipelineTestBase
{
    private const string Token = "cid_of-this-machine";

    /// <summary>Plays the server at the other end of the connection.</summary>
    private sealed class PlayedServer : IRunnerLink
    {
        private readonly List<(string Method, object?[] Arguments)> _got = [];

        /// <summary>No connection, as with the server stopped.</summary>
        public bool Down { get; set; }

        public Task<bool> SendAsync(string method, params object?[] arguments)
        {
            if (Down) return Task.FromResult(false);
            lock (_got) _got.Add((method, arguments));
            return Task.FromResult(true);
        }

        public List<RunnerHello> Hellos => [.. Of(RunnerProtocol.Hello).Select(got => RunnerProtocol.Read<RunnerHello>((string)got[0]!)!)];

        public List<RunReport> Reports => [.. Of(RunnerProtocol.Run).Select(got => RunnerProtocol.Read<RunReport>((string)got[0]!)!)];

        /// <summary>The run as the server last heard of it.</summary>
        public RunReport? Run(string id) => Reports.LastOrDefault(report => report.State.Id == id);

        /// <summary>The conversation of a run as the server has it, put together as the server does.</summary>
        public List<ChatEntry> Chat(string id)
        {
            var chat = new List<ChatEntry>();
            foreach (var got in Of(RunnerProtocol.Chat).Where(got => (string)got[0]! == id))
            {
                var from = (int)got[1]!;
                if (from == 0) chat.Clear();
                Assert.Equal(chat.Count, from);
                chat.AddRange(RunnerProtocol.Read<List<ChatEntry>>((string)got[2]!)!);
            }

            return chat;
        }

        /// <summary>What the agents of a run wrote down, as the server last heard it; null while it heard nothing of it.</summary>
        public List<JournalEntry>? Journal(string id) =>
            Of(RunnerProtocol.Journal).LastOrDefault(got => (string)got[0]! == id) is { } last ? RunnerProtocol.Read<List<JournalEntry>>((string)last[1]!) : null;

        public int Journals(string id) => Of(RunnerProtocol.Journal).Count(got => (string)got[0]! == id);

        /// <summary>Every diff of a run the server was sent, in their order.</summary>
        public List<RunDiff> Diffs(string id) => [.. Of(RunnerProtocol.Diff).Where(got => (string)got[0]! == id).Select(got => RunnerProtocol.Read<RunDiff>((string)got[1]!)!)];

        private List<object?[]> Of(string method)
        {
            lock (_got) return [.. _got.Where(got => got.Method == method).Select(got => got.Arguments)];
        }
    }

    /// <summary>Plays the queue of the server: gives a task to whoever takes it, as it is assigned to them, and notes what it was told.</summary>
    private sealed class PlayedQueue(QueueTask task) : HttpMessageHandler
    {
        public List<string> Told { get; } = [];

        /// <summary>The images it serves, by the path each is asked for.</summary>
        public Dictionary<string, byte[]> Images { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal("Bearer " + Token, request.Headers.Authorization?.ToString());
            var path = request.RequestUri!.AbsolutePath;
            lock (Told) Told.Add(path);
            if (path.Contains("/images/", StringComparison.Ordinal))
            {
                return Task.FromResult(Images.TryGetValue(path, out var image)
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(image) }
                    : new HttpResponseMessage(HttpStatusCode.NotFound));
            }

            var answered = HttpStatusCode.OK;
            lock (task)
            {
                if (path.EndsWith("/take", StringComparison.Ordinal))
                {
                    if (task.Status == QueueTaskStatus.Assigned) (task.Status, task.TakenBy) = (QueueTaskStatus.Taken, "Alex Example");
                    else answered = HttpStatusCode.Conflict;
                }
                else if (path.EndsWith("/done", StringComparison.Ordinal)) task.Status = QueueTaskStatus.Done;
                else if (path.EndsWith("/release", StringComparison.Ordinal)) (task.Status, task.TakenBy) = (QueueTaskStatus.Open, null);

                return Task.FromResult(new HttpResponseMessage(answered) { Content = new StringContent(JsonSerializer.Serialize(task, Json.Line)) });
            }
        }
    }

    private readonly PlayedServer _server = new();

    private async Task<QueueTask> AssignedAsync()
    {
        await WithRemoteAsync();
        return new QueueTask
        {
            Id = "t1",
            Key = "SHOP-1",
            Title = "Add a greeting",
            Text = "Greet whoever starts the program.",
            Repository = Path.Combine(_root, "remote.git"),
            Status = QueueTaskStatus.Assigned,
            TakenBy = "Alex Example",
            Person = "alex",
        };
    }

    private RunnerHost Runner(FakeAgent agent, PlayedQueue? queue = null, Forges? forges = null)
    {
        CidConfig.SetForUser(_store, CidConfig.QueueTokenKey, Token);
        var http = queue is null ? null : new HttpClient(queue);
        return new RunnerHost(_store, _ => agent, _server, "1.2.3", http is null ? null : new QueueClient(http, QueueAddress, Token), "alex", forges, http: http);
    }

    private static string Announced(params QueueTask[] tasks) => RunnerProtocol.Write(tasks.ToList());

    /// <summary>Tells the server what changed until what is waited for is there, as the runner does by itself every second.</summary>
    private async Task<T> UntilAsync<T>(RunnerHost runner, string what, Func<T?> came) where T : class
    {
        for (var waiting = Stopwatch.StartNew(); waiting.Elapsed < Waiting.AtMost;)
        {
            await runner.SyncAsync();
            if (came() is { } there) return there;
            await Task.Delay(20, _ct);
        }

        throw new Xunit.Sdk.XunitException($"Waited in vain for {what}.");
    }

    private Task<RunReport> AsksAsync(RunnerHost runner, string run, string kind) =>
        UntilAsync(runner, $"{run} to ask for {kind}", () => _server.Run(run) is { Prompt: { } prompt } report && prompt.Kind == kind ? report : null);

    private static string Answered(RunReport asks, object answer) => RunnerProtocol.Write(new RunAnswer
    {
        RunId = asks.State.Id,
        PromptId = asks.Prompt!.Id,
        Answer = JsonSerializer.SerializeToElement(answer, Json.Line),
    });

    private static string Told(string run, string verb, string? text = null) =>
        RunnerProtocol.Write(new RunCommand { RunId = run, Verb = verb, Text = text });

    [Fact]
    public async Task A_task_its_developer_took_in_the_browser_is_taken_started_asked_about_through_the_server_and_done()
    {
        var task = await AssignedAsync();
        var queue = new PlayedQueue(task);
        var runner = Runner(new FakeAgent { PassesAtOnce = true }, queue);
        Assert.True(RunnerHost.Add(_store, _repo));

        await runner.ConnectedAsync();
        var hello = Assert.Single(_server.Hellos);
        Assert.Equal("1.2.3", hello.Version);
        var served = Assert.Single(hello.Repositories);
        Assert.Equal(("repo", Remotes.Normal(task.Repository)), (served.Name, served.Remote));

        await runner.AssignedAsync(Announced(task));

        // Taken the atomic way, and started in the clone its remote names.
        Assert.Equal("/tasks/t1/take", Assert.Single(queue.Told));
        var state = Assert.Single(_store.List());
        Assert.Equal((Path.GetFullPath(_repo), "t1", "Alex Example"), (Path.GetFullPath(state.RepoPath), state.Queue!.TaskId, state.Queue.TakenBy));
        Assert.Contains("Greet whoever starts the program.", state.Task);

        // What the run asks reaches the server with all that is needed to answer, and an answer from there moves it on.
        var questions = await AsksAsync(runner, state.Id, RunPrompt.Questions);
        Assert.True(questions is { Hosted: true, Active: true, Repository: "repo" });
        var asked = questions.Prompt!.As<QuestionsAsked>()!;
        Assert.Equal(("analyst", "Which greeting?"), (asked.Asker, Assert.Single(asked.Questions).Question));
        Assert.Null(runner.Answer(Answered(questions, new[] { "hello" })));

        var plan = await AsksAsync(runner, state.Id, RunPrompt.Plan);
        Assert.NotEmpty(plan.Prompt!.As<AnalysisResult>()!.Plan);
        // An answer to what it asked before is not taken for what it asks now.
        Assert.NotNull(runner.Answer(RunnerProtocol.Write(new RunAnswer { RunId = state.Id, PromptId = questions.Prompt.Id, Answer = JsonSerializer.SerializeToElement(new PlanDecision(PlanChoice.Abort), Json.Line) })));
        Assert.Null(runner.Answer(Answered(plan, new PlanDecision(PlanChoice.Approve))));

        var publish = await AsksAsync(runner, state.Id, RunPrompt.Publish);
        Assert.False(string.IsNullOrWhiteSpace(publish.Prompt!.As<PrDraft>()!.Title));
        // What is no answer to this question leaves the run waiting.
        Assert.NotNull(runner.Answer(Answered(publish, new { choice = "sell" })));
        Assert.Null(runner.Answer(Answered(publish, new Chosen<PublishChoice>(PublishChoice.KeepLocal))));

        await runner.EndedAsync(state.Id);
        var done = await UntilAsync(runner, "the server to hear the run is done", () => _server.Run(state.Id) is { Active: false, State.Status: RunStatus.Done } report ? report : null);
        Assert.Null(done.Prompt);
        Assert.Equal(QueueTaskStatus.Done, task.Status);
        Assert.Equal("/tasks/t1/done", queue.Told.Last());
    }

    [Fact]
    public async Task Only_a_task_that_is_assigned_and_for_a_repository_it_serves_is_started()
    {
        var task = await AssignedAsync();
        var queue = new PlayedQueue(task);
        var runner = Runner(new FakeAgent(), queue);
        var said = new List<string>();
        runner.Said += said.Add;

        // The clone is there, but the runner was not told to serve it.
        await runner.AssignedAsync(Announced(task));
        Assert.Empty(queue.Told);
        Assert.Contains("which this runner does not serve", Assert.Single(said));

        // A task nobody assigned is not taken, whatever the server says.
        RunnerHost.Add(_store, _repo);
        task.Status = QueueTaskStatus.Open;
        await runner.AssignedAsync(Announced(task));
        Assert.Empty(queue.Told);
        Assert.Contains("Refused SHOP-1", said.Last());

        // Announced for a repository it serves, but the queue has it for another: given back.
        task.Status = QueueTaskStatus.Assigned;
        var announced = JsonSerializer.Deserialize<QueueTask>(JsonSerializer.Serialize(task, Json.Line), Json.Line)!;
        task.Repository = "https://git.example.com/other/shop.git";
        await runner.AssignedAsync(Announced(announced));
        Assert.Equal(["/tasks/t1/take", "/tasks/t1/release"], queue.Told);
        Assert.Empty(_store.List());

        // What is no list of tasks is nothing.
        await runner.AssignedAsync("rm -rf /");
        Assert.Equal(2, queue.Told.Count);
    }

    [Fact]
    public async Task With_the_server_gone_a_run_that_waits_keeps_waiting_and_goes_on_with_the_answer_once_it_is_back()
    {
        await WithRemoteAsync();
        RunnerHost.Add(_store, _repo);
        var runner = Runner(new FakeAgent { PassesAtOnce = true });
        await runner.ConnectedAsync();

        _server.Down = true;
        var state = await runner.StartAsync(_repo, "Add a greeting");
        for (var waiting = Stopwatch.StartNew(); waiting.Elapsed < Waiting.AtMost && _store.Load(state.Id)?.Status != RunStatus.Waiting;)
        {
            await runner.SyncAsync();
            await Task.Delay(20, _ct);
        }

        // It waits for its user, and the server heard nothing of it.
        Assert.Equal(RunStatus.Waiting, _store.Load(state.Id)!.Status);
        Assert.Empty(_server.Reports);
        Assert.True(runner.AnyActive);

        // Back: everything is said anew, what the run asks included, and the answer moves it on.
        _server.Down = false;
        await runner.ConnectedAsync();
        Assert.Contains(state.Id, _server.Hellos.Last().Runs);
        var questions = await AsksAsync(runner, state.Id, RunPrompt.Questions);
        Assert.Null(runner.Answer(Answered(questions, new[] { "hello" })));
        await AsksAsync(runner, state.Id, RunPrompt.Plan);
    }

    /// <summary>A clock the test sets.</summary>
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 21, 10, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task The_diff_of_a_run_is_sent_only_while_it_is_watched_only_when_it_changed_and_looked_for_every_five_seconds()
    {
        await WithRemoteAsync();
        RunnerHost.Add(_store, _repo);
        var clock = new Clock();
        var runner = new RunnerHost(_store, _ => new FakeAgent { PassesAtOnce = true }, _server, "1.2.3", time: clock);
        await runner.ConnectedAsync();
        var state = await runner.StartAsync(_repo, "Add a greeting");
        var asks = await AsksAsync(runner, state.Id, RunPrompt.Questions);
        var worktree = asks.State.WorktreePath;
        Assert.True(Directory.Exists(worktree));

        // It says that it sends diffs, and sends none of a run nobody looks at.
        Assert.True(_server.Hellos[^1].Diffs);
        File.WriteAllText(Path.Combine(worktree, "greeting.txt"), "hello\n");
        await runner.SyncAsync();
        Assert.Empty(_server.Diffs(state.Id));

        // Watched: sent at once, with the file git does not know yet.
        runner.Watch(state.Id);
        await runner.SyncAsync();
        var first = Assert.Single(_server.Diffs(state.Id));
        Assert.Contains(first.Files, file => file is { Path: "greeting.txt", Kind: DiffFile.WasAdded, Added: 1 } && file.Hunks[0].Lines[0] == "+hello");

        // What changes is seen at the next look, which is five seconds on; not before.
        File.WriteAllText(Path.Combine(worktree, "greeting.txt"), "hello\nworld\n");
        clock.Now += RunnerHost.DiffEvery - TimeSpan.FromSeconds(1);
        await runner.SyncAsync();
        Assert.Single(_server.Diffs(state.Id));
        clock.Now += TimeSpan.FromSeconds(1);
        await runner.SyncAsync();
        Assert.Equal(2, _server.Diffs(state.Id).Count);
        Assert.Contains(_server.Diffs(state.Id)[^1].Files, file => file is { Path: "greeting.txt", Added: 2 });

        // Looked at again without a change: nothing is sent.
        clock.Now += RunnerHost.DiffEvery;
        await runner.SyncAsync();
        Assert.Equal(2, _server.Diffs(state.Id).Count);

        // A large and a binary file come without their lines, and say why.
        File.WriteAllText(Path.Combine(worktree, "generated.txt"), string.Concat(Enumerable.Range(1, Diffs.FileLines + 1).Select(number => $"line {number}\n")));
        File.WriteAllBytes(Path.Combine(worktree, "logo.png"), [0x89, 0x50, 0x4E, 0x47, 0, 0, 1, 2]);
        clock.Now += RunnerHost.DiffEvery;
        await runner.SyncAsync();
        var limited = _server.Diffs(state.Id)[^1];
        Assert.Contains(limited.Files, file => file is { Path: "generated.txt", Hunks.Count: 0 } && file.Added == Diffs.FileLines + 1 && file.LeftOut == Diffs.TooLarge(file.Added));
        Assert.Contains(limited.Files, file => file is { Path: "logo.png", Hunks.Count: 0, LeftOut: Diffs.Binary });
        Assert.All(_server.Diffs(state.Id), diff => Assert.True(RunnerProtocol.Write(diff).Length < 2 * 1024 * 1024));

        // The server lost what it had: watched anew, it is told all of it again.
        var sent = _server.Diffs(state.Id).Count;
        runner.Watch(state.Id);
        await runner.SyncAsync();
        Assert.Equal(sent + 1, _server.Diffs(state.Id).Count);
    }

    [Fact]
    public async Task The_conversation_of_a_run_the_server_watches_is_sent_whole_and_then_as_it_grows()
    {
        await WithRemoteAsync();
        RunnerHost.Add(_store, _repo);
        var runner = Runner(new FakeAgent { PassesAtOnce = true });
        await runner.ConnectedAsync();
        var state = await runner.StartAsync(_repo, "Add a greeting");
        var questions = await AsksAsync(runner, state.Id, RunPrompt.Questions);

        // Nobody looks at it: nothing of its conversation is sent, nor of what its agents wrote down.
        Assert.Empty(_server.Chat(state.Id));
        Assert.Null(_server.Journal(state.Id));

        runner.Watch(state.Id);
        await runner.SyncAsync();
        var before = _server.Chat(state.Id);
        Assert.Equal(_store.ReadChat(state.Id).Select(entry => entry.Text), before.Select(entry => entry.Text));

        // With it what the agents wrote down, which the page puts among what was said: once, until it changes.
        Assert.Equal(_store.ReadJournal(state.Id).Select(entry => (entry.Kind, entry.Text)), _server.Journal(state.Id)!.Select(entry => (entry.Kind, entry.Text)));
        var told = _server.Journals(state.Id);
        await runner.SyncAsync();
        Assert.Equal(told, _server.Journals(state.Id));
        _store.AppendJournal(state.Id, new JournalEntry { Time = DateTimeOffset.UtcNow, Stage = StageId.Implementation, Kind = JournalKind.Deviation, Text = "Left the plan in one point." });
        await runner.SyncAsync();
        Assert.Equal(told + 1, _server.Journals(state.Id));
        Assert.Contains(_server.Journal(state.Id)!, entry => entry is { Kind: JournalKind.Deviation, Text: "Left the plan in one point." });

        Assert.Null(runner.Answer(Answered(questions, new[] { "hello" })));
        await AsksAsync(runner, state.Id, RunPrompt.Plan);
        var after = _server.Chat(state.Id);
        Assert.True(after.Count > before.Count);
        Assert.Equal(_store.ReadChat(state.Id).Select(entry => entry.Text), after.Select(entry => entry.Text));
        Assert.Contains(after, entry => entry is { Kind: ChatKind.You, Text: "hello" });

        // After the connection was made anew, the server gets it from its beginning again.
        var journals = _server.Journals(state.Id);
        await runner.ConnectedAsync();
        Assert.Equal(_store.ReadChat(state.Id).Count, _server.Chat(state.Id).Count);
        Assert.Equal(journals + 1, _server.Journals(state.Id));
    }

    [Fact]
    public async Task A_run_is_steered_from_the_server_and_what_cannot_be_done_is_said()
    {
        await WithRemoteAsync();
        RunnerHost.Add(_store, _repo);
        var runner = Runner(new FakeAgent { PassesAtOnce = true });
        await runner.ConnectedAsync();

        // Aborted while it waits for its plan to be approved.
        var state = await runner.StartAsync(_repo, "Add a greeting");
        var questions = await AsksAsync(runner, state.Id, RunPrompt.Questions);
        Assert.Equal("This run is at work.", await runner.CommandAsync(Told(state.Id, RunCommand.Resume)));
        Assert.Null(await runner.CommandAsync(Told(state.Id, RunCommand.Abort)));
        await runner.EndedAsync(state.Id);
        await UntilAsync(runner, "the server to hear the run was aborted", () => _server.Run(state.Id) is { Active: false, State.Status: RunStatus.Aborted } report ? report : null);
        Assert.Equal("The run does not ask that any more.", runner.Answer(Answered(questions, new[] { "hello" })));

        // Its task started anew, as a run of its own.
        Assert.Null(await runner.CommandAsync(Told(state.Id, RunCommand.Retry)));
        var again = Assert.Single(_store.List(), run => run.Id != state.Id);
        Assert.Equal(state.Task, again.Task);
        await AsksAsync(runner, again.Id, RunPrompt.Questions);
        Assert.Null(await runner.CommandAsync(Told(again.Id, RunCommand.Abort)));
        await runner.EndedAsync(again.Id);

        Assert.Equal("This machine has no such run.", await runner.CommandAsync(Told("20260101-000000-none", RunCommand.Abort)));
        Assert.Contains("does not know 'format-disk'", await runner.CommandAsync(Told(state.Id, "format-disk")));
        Assert.Equal("There is nothing to say.", await runner.CommandAsync(Told(state.Id, RunCommand.Say, "  ")));
        Assert.Equal("That is no command.", await runner.CommandAsync("not json"));
        Assert.Equal("That is no answer.", runner.Answer("not json"));

        // A run of a repository the runner no longer serves is not steered from the server.
        RunnerHost.Remove(_store, _repo);
        Assert.Equal("That run is in a repository this runner does not serve.", await runner.CommandAsync(Told(state.Id, RunCommand.Retry)));
        Assert.Equal(2, _store.List().Count);
    }

    [Fact]
    public async Task A_message_with_images_is_said_with_them_once_they_are_fetched_and_not_at_all_where_one_cannot_be()
    {
        var task = await AssignedAsync();
        RunnerHost.Add(_store, _repo);
        var queue = new PlayedQueue(task);
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
        queue.Images["/messages/m1/images/mockup.png"] = png;
        var agent = new FakeAgent { PassesAtOnce = true, DoesWhatIsAsked = false };
        var runner = Runner(agent, queue);
        await runner.ConnectedAsync();
        var state = await runner.StartAsync(_repo, "Add a greeting");
        await AsksAsync(runner, state.Id, RunPrompt.Questions);

        // One that cannot be fetched: nothing is said, and the answer names it.
        string With(params string[] names) => RunnerProtocol.Write(new RunCommand
        {
            RunId = state.Id, Verb = RunCommand.Say, Text = "As in the mockup.", Message = "m1",
            Images = [.. names.Select(name => new QueueImage { Name = name, Size = png.Length })],
        });
        var refused = await runner.CommandAsync(With("mockup.png", "gone.png"));
        Assert.Contains("'gone.png'", refused);
        Assert.DoesNotContain(_store.ReadChat(state.Id), entry => entry.Kind == ChatKind.You);

        // Fetched: kept with the attachments of the run, shown with what was written, and the agent is told where they are.
        var said = With("mockup.png");
        Assert.Null(await runner.CommandAsync(said));

        var written = Assert.Single(_store.ReadChat(state.Id), entry => entry.Kind == ChatKind.You);
        var kept = Assert.Single(written.Images!);
        Assert.Equal(Path.Combine(_store.AttachmentsDir(state.Id), "mockup.png"), kept);
        Assert.Equal(png, File.ReadAllBytes(kept));
        Assert.Contains(_store.ReadJournal(state.Id), entry => entry.Kind == JournalKind.Human && entry.Text.Contains("The user attached these images to this message", StringComparison.Ordinal) && entry.Text.Contains(kept, StringComparison.Ordinal));
        Assert.Contains("/messages/m1/images/mockup.png", queue.Told);

        // Images, and no queue to fetch them from: said, and nothing is written to the run.
        var alone = Runner(agent);
        Assert.Contains("knows no server", await alone.CommandAsync(said));
    }

    [Fact]
    public async Task A_message_after_the_end_of_a_run_takes_it_up_again()
    {
        await WithRemoteAsync();
        RunnerHost.Add(_store, _repo);
        var agent = new FakeAgent { PassesAtOnce = true, DoesWhatIsAsked = false };
        var runner = Runner(agent);
        await runner.ConnectedAsync();
        var state = await runner.StartAsync(_repo, "Add a greeting");
        Assert.Null(runner.Answer(Answered(await AsksAsync(runner, state.Id, RunPrompt.Questions), new[] { "hello" })));
        Assert.Null(runner.Answer(Answered(await AsksAsync(runner, state.Id, RunPrompt.Plan), new PlanDecision(PlanChoice.Approve))));
        Assert.Null(runner.Answer(Answered(await AsksAsync(runner, state.Id, RunPrompt.Publish), new Chosen<PublishChoice>(PublishChoice.KeepLocal))));
        await runner.EndedAsync(state.Id);
        Assert.Equal(RunStatus.Done, _store.Load(state.Id)!.Status);

        Assert.Null(await runner.CommandAsync(Told(state.Id, RunCommand.Say, "Are empty lines trimmed?")));
        await runner.EndedAsync(state.Id);

        Assert.Contains(_store.ReadChat(state.Id), entry => entry is { Kind: ChatKind.You, Text: "Are empty lines trimmed?" });
        Assert.Equal(RunStatus.Done, _store.Load(state.Id)!.Status);
    }

    [Fact]
    public async Task A_run_published_and_brought_up_to_date_from_the_server_goes_through_the_tools_the_runner_was_given()
    {
        var git = await WithGitLabRemoteAsync();
        CidConfig.SetForUser(_store, "gitlab_hosts", new JsonArray("gitlab.example.com"));
        RunnerHost.Add(_store, _repo);
        var (gh, glab) = (new FakeGh(), new FakeGlab());
        var runner = Runner(new FakeAgent { PassesAtOnce = true }, forges: new Forges(gh.RunAsync, glab.RunAsync));
        await runner.ConnectedAsync();
        var state = await runner.StartAsync(_repo, "Add a greeting");
        Assert.Null(runner.Answer(Answered(await AsksAsync(runner, state.Id, RunPrompt.Questions), new[] { "hello" })));
        Assert.Null(runner.Answer(Answered(await AsksAsync(runner, state.Id, RunPrompt.Plan), new PlanDecision(PlanChoice.Approve))));
        Assert.Null(runner.Answer(Answered(await AsksAsync(runner, state.Id, RunPrompt.Publish), new Chosen<PublishChoice>(PublishChoice.KeepLocal))));
        await runner.EndedAsync(state.Id);
        Assert.Empty(glab.Calls);

        // Published from the page: the merge request is opened by the played glab.
        Assert.Null(await runner.CommandAsync(Told(state.Id, RunCommand.Publish)));
        Assert.Equal(FakeGlab.Url, _store.Load(state.Id)!.PrUrl);
        Assert.Equal(["POST"], glab.Calls.Select(call => call.Method));

        // Merged meanwhile: it is asked of the same glab before anything starts, and the run stays as it was.
        glab.State = "merged";
        Assert.Equal("The merge request was merged: there is nothing to bring up to date.", await runner.CommandAsync(Told(state.Id, RunCommand.Update)));
        Assert.Equal(["POST", "GET"], glab.Calls.Select(call => call.Method));

        // Open, and the main branch moved: the run brings it up to date, and gives it its title and text through the same glab.
        await PushToMainAsync(git, "other.txt", "other\n", "Add another file");
        glab.State = "opened";
        Assert.Null(await runner.CommandAsync(Told(state.Id, RunCommand.Update)));
        await runner.EndedAsync(state.Id);
        Assert.Null(_store.Load(state.Id)!.Error);
        Assert.Equal("PUT", glab.Calls[^1].Method);
        Assert.All(glab.Calls, call => Assert.Equal("gitlab.example.com", call.Hostname));
        Assert.Empty(gh.Calls);
    }

    [Fact]
    public async Task The_runs_of_a_terminal_in_a_served_repository_are_told_and_those_of_other_repositories_are_not()
    {
        await WithRemoteAsync();
        var runner = Runner(new FakeAgent());
        var ofATerminal = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a farewell", _ct);

        // Not served: the server learns nothing of it.
        await runner.ConnectedAsync();
        Assert.Empty(_server.Reports);
        Assert.Empty(Assert.Single(_server.Hellos).Repositories);

        // Served from now on, picked up while the runner runs: told, as a run that is not the runner's to steer.
        RunnerHost.Add(_store, _repo);
        await runner.SyncAsync();
        Assert.Equal(2, _server.Hellos.Count);
        var report = Assert.Single(_server.Reports);
        Assert.True(report is { Hosted: false, Active: false, Prompt: null } && report.State.Id == ofATerminal.Id);

        // Nothing changed: nothing is said again.
        await runner.SyncAsync();
        Assert.Single(_server.Reports);
    }

    [Fact]
    public async Task A_run_that_ended_done_is_told_with_what_it_came_to_and_one_that_did_not_without()
    {
        await WithRemoteAsync();
        RunnerHost.Add(_store, _repo);
        var done = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        await new Pipeline(_store, new CidConfig(), new FakeAgent { WritesCode = true }, new ScriptedUser(), done).RunAsync(_ct);
        Assert.Equal(RunStatus.Done, done.Status);
        var open = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a farewell", _ct);
        var runner = Runner(new FakeAgent());

        await runner.ConnectedAsync();
        await runner.SyncAsync();

        // The figures of cid stats, and the lines of the change against the commit it began from.
        var figures = _server.Run(done.Id)!.Figures!;
        var counted = RunFigures.Read(_store, _store.Load(done.Id)!);
        Assert.Equal(
            (counted.ReviewRounds, counted.Blocking, counted.Minor, counted.Corrections, counted.IsLeftOut),
            (figures.ReviewRounds, figures.Blocking, figures.Minor, figures.Corrections, figures.LeftOut));
        Assert.True(figures.ReviewRounds > 0 && figures.Blocking + figures.Minor > 0);
        var stat = await new Git(_repo).RunAsync(_ct, "diff", "--numstat", done.BaseCommit, done.Branch);
        var lines = stat.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.Split('\t')).ToList();
        Assert.Equal(
            (lines.Sum(line => int.Parse(line[0])), lines.Sum(line => int.Parse(line[1]))),
            (figures.LinesAdded, figures.LinesRemoved));
        Assert.True(figures.LinesAdded > 0);

        // A run that has not ended done counts in no figure.
        Assert.Null(_server.Run(open.Id)!.Figures);

        // Nothing changed: nothing is said again.
        var told = _server.Reports.Count;
        await runner.SyncAsync();
        Assert.Equal(told, _server.Reports.Count);
    }

    [Fact]
    public void The_served_repositories_are_kept_in_the_configuration_of_the_user_next_to_what_is_there()
    {
        CidConfig.SetForUser(_store, CidConfig.QueueUrlKey, "https://cid.example.com");
        Assert.Empty(RunnerHost.Repositories(_store));

        Assert.True(RunnerHost.Add(_store, _repo));
        Assert.False(RunnerHost.Add(_store, _repo));
        Assert.True(RunnerHost.Add(_store, Path.Combine(_root, "other")));
        Assert.Equal([_repo, Path.Combine(_root, "other")], RunnerHost.Repositories(_store));

        var written = JsonNode.Parse(File.ReadAllText(_store.ConfigPath))!.AsObject();
        Assert.Equal("https://cid.example.com", written[CidConfig.QueueUrlKey]!.GetValue<string>());
        Assert.Equal(2, written[RunnerHost.RepositoriesKey]!.AsArray().Count);

        Assert.True(RunnerHost.Remove(_store, _repo));
        Assert.False(RunnerHost.Remove(_store, _repo));
        Assert.Equal([Path.Combine(_root, "other")], RunnerHost.Repositories(_store));
    }
}
