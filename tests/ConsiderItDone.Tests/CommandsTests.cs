using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using ConsiderItDone.Cli;
using ConsiderItDone.Core;
using Spectre.Console;
using Spectre.Console.Rendering;

namespace ConsiderItDone.Tests;

/// <summary>
/// The commands of cid at a terminal, against a home of their own: they find it in CID_HOME, as
/// cid does. No other test reads that variable; each names its store.
/// </summary>
[Collection(nameof(CommandsTests))]
public sealed class CommandsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cid-tests", Guid.NewGuid().ToString("N")[..8]);
    private readonly string _repo;
    private readonly RunStore _store;
    private readonly string? _home = Environment.GetEnvironmentVariable("CID_HOME");
    private readonly CancellationToken _ct = CancellationToken.None;

    public CommandsTests()
    {
        _repo = Path.Combine(_root, "repo");
        _store = new RunStore(Path.Combine(_root, "home"));
        Directory.CreateDirectory(_repo);
        var git = new Git(_repo);
        git.RunAsync(_ct, "init", "-q", "-b", "main").Wait();
        git.RunAsync(_ct, "config", "user.name", "Test").Wait();
        git.RunAsync(_ct, "config", "user.email", "test@example.invalid").Wait();
        git.RunAsync(_ct, "config", "commit.gpgsign", "false").Wait();
        File.WriteAllText(Path.Combine(_repo, "README.md"), "# Test\n");
        git.CommitAllAsync("Initial commit", _ct).Wait();
        Environment.SetEnvironmentVariable("CID_HOME", _store.Home);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("CID_HOME", _home);
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public async Task Cleaning_all_leaves_the_worktree_of_a_run_that_was_interrupted()
    {
        // One interrupted with work an agent had not handed back yet, and one that failed.
        var interrupted = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        interrupted.Status = RunStatus.Interrupted;
        _store.Save(interrupted);
        File.WriteAllText(Path.Combine(interrupted.WorktreePath, "half.txt"), "begun\n");
        var failed = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a farewell", _ct);
        failed.Status = RunStatus.Failed;
        _store.Save(failed);

        var code = await Commands.RunAsync(["clean", "--all"]);

        // The interrupted one is resumed in its worktree, with what is in it; the other one's goes.
        Assert.Equal(0, code);
        Assert.Equal("begun\n", File.ReadAllText(Path.Combine(interrupted.WorktreePath, "half.txt")));
        Assert.False(Directory.Exists(failed.WorktreePath));
    }

    [Fact]
    public async Task An_image_that_cannot_come_with_the_task_is_said_before_anything_is_asked()
    {
        var notes = Path.Combine(_root, "notes.txt");
        File.WriteAllText(notes, "Make it blue.\n");

        // Without a file after it, and with a file that is not there or no image: nothing is asked, and no run begins.
        Assert.Equal(2, await Commands.RunAsync(["Add a greeting", "--attach"]));
        Assert.Equal(1, await Commands.RunAsync(["--attach", Path.Combine(_root, "gone.png"), "Add a greeting"]));
        Assert.Equal(1, await Commands.RunAsync(["run", "Add a greeting", "--attach", notes]));
        Assert.Empty(_store.List());
    }

    [Fact]
    public async Task Without_a_queue_nothing_is_taken_and_it_is_said_where_to_name_one()
    {
        var said = new StringWriter();
        var console = Console.Out;
        Console.SetOut(said);
        int take, list;
        try
        {
            take = await Commands.RunAsync(["take"]);
            list = await Commands.RunAsync(["queue"]);
        }
        finally
        {
            Console.SetOut(console);
        }

        Assert.Equal((2, 2), (take, list));
        Assert.Contains("\"queue_url\"", said.ToString());
        Assert.Contains("\"queue_token\"", said.ToString());
        Assert.Contains("config.json", said.ToString());
        Assert.Empty(_store.List());
    }

    [Fact]
    public async Task Take_without_a_name_offers_the_oldest_open_task_for_this_repository_and_takes_nothing_unasked()
    {
        await new Git(_repo).RunAsync(_ct, "remote", "add", "origin", "https://github.com/team/shop.git");
        var now = DateTimeOffset.UtcNow;
        using var queue = new ListedQueue(
            new QueueTask { Id = "t2", Repository = "https://github.com/team/shop.git", Key = "SHOP-2", Title = "Pay by invoice", CreatedAt = now },
            new QueueTask { Id = "t1", Repository = "git@github.com:team/shop.git", Key = "SHOP-1", Title = "Add a dark theme", CreatedAt = now.AddDays(-1) },
            new QueueTask { Id = "t0", Repository = "https://github.com/team/elsewhere.git", Key = "WEB-1", Title = "Not for here", CreatedAt = now.AddDays(-2) });
        CidConfig.SetForUser(_store, CidConfig.QueueUrlKey, queue.Address);
        CidConfig.SetForUser(_store, CidConfig.QueueTokenKey, "s3cret");

        // Whoever is at the console reads the task, and says no.
        var (oldest, offered) = await AtTheConsoleAsync(["take"], "n");
        var (named, offeredByName) = await AtTheConsoleAsync(["take", "shop-2"], "n");
        var (elsewhere, saidElsewhere) = await AtTheConsoleAsync(["take", "WEB-1"], "n");

        Assert.Equal((1, 1, 1), (oldest, named, elsewhere));
        Assert.Contains("# SHOP-1: Add a dark theme", offered);
        Assert.DoesNotContain("Pay by invoice", offered);
        Assert.Contains("Work this task?", offered);
        Assert.Contains("# SHOP-2: Pay by invoice", offeredByName);
        Assert.Contains("WEB-1 is for https://github.com/team/elsewhere.git, not for this repository.", saidElsewhere);

        // The queue was only asked what is open: nothing was taken, and no run began.
        Assert.Equal(["GET /tasks?status=open"], queue.Told.Distinct());
        Assert.Empty(_store.List());
    }

    [Fact]
    public void The_end_of_a_run_at_the_terminal_says_what_came_of_telling_the_queue()
    {
        // Given back by hand and taken by Kim meanwhile: the run left the queue as it is, and says so where it ended.
        var run = new RunState { Id = "20261219-shop-1", Status = RunStatus.Done, PrUrl = "https://example.invalid/pull/1" };
        var said = new StringWriter();
        var console = AnsiConsole.Console;
        AnsiConsole.Console = new Answering(said, "");
        try
        {
            Views.Outcome(run, "Kim has SHOP-1 now; the queue was left as it is.");
            Views.Outcome(run);
        }
        finally
        {
            AnsiConsole.Console = console;
        }

        var lines = said.ToString().Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(
            [
                "Done. https://example.invalid/pull/1",
                "queue     Kim has SHOP-1 now; the queue was left as it is.",
                "journal   cid show 20261219-shop-1",
                "Done. https://example.invalid/pull/1",
                "journal   cid show 20261219-shop-1",
            ],
            lines);
    }

    [Fact]
    public void The_plan_at_the_terminal_names_the_patterns_it_follows_and_the_code_that_has_outgrown_its_place()
    {
        var said = new StringWriter();
        var console = new Answering(said, "");
        console.Write(Views.Plan(new AnalysisResult
        {
            Understanding = "A greeting file.",
            Plan = ["Write greeting.txt"],
            Patterns = ["One file per greeting"],
            Structure = ["README.md lists every file"],
            Overlaps = ["Say farewell"],
        }));
        var plan = said.ToString();

        // Each under its header, after the steps and before the other runs at work.
        string[] inOrder = ["Write greeting.txt", "Patterns it follows", "One file per greeting", "Code that has outgrown its place", "README.md lists every file", "Meets other runs at work"];
        var at = inOrder.Select(text => plan.IndexOf(text, StringComparison.Ordinal)).ToList();
        Assert.All(at, index => Assert.True(index >= 0, plan));
        Assert.Equal(at.Order(), at);

        // Where the analyst names none, there is no header for them.
        said.GetStringBuilder().Clear();
        console.Write(Views.Plan(new AnalysisResult { Understanding = "A greeting file.", Plan = ["Write greeting.txt"] }));
        Assert.DoesNotContain("Patterns it follows", said.ToString());
        Assert.DoesNotContain("Code that has outgrown its place", said.ToString());
    }

    /// <summary>A command of cid in the repository, with someone at the console who answers what it asks; what it said.</summary>
    private async Task<(int Code, string Said)> AtTheConsoleAsync(string[] args, string answer)
    {
        var said = new StringWriter();
        var (console, output, directory) = (AnsiConsole.Console, Console.Out, Directory.GetCurrentDirectory());
        AnsiConsole.Console = new Answering(said, answer);
        Console.SetOut(said);
        Directory.SetCurrentDirectory(_repo);
        Commands.Answering = true;
        try
        {
            return (await Commands.RunAsync(args), said.ToString());
        }
        finally
        {
            Commands.Answering = null;
            Directory.SetCurrentDirectory(directory);
            Console.SetOut(output);
            AnsiConsole.Console = console;
        }
    }

    /// <summary>A console of the tests: writes to a text, and types the answer given, then Enter, whenever it is asked.</summary>
    private sealed class Answering(TextWriter writer, string answer) : IAnsiConsole, IAnsiConsoleInput
    {
        private readonly IAnsiConsole _inner = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.Yes,
            Out = new AnsiConsoleOutput(writer),
        });

        private readonly Queue<ConsoleKeyInfo> _keys = new(
            answer.Select(key => new ConsoleKeyInfo(key, ConsoleKey.NoName, false, false, false))
                .Append(new ConsoleKeyInfo('\r', ConsoleKey.Enter, false, false, false)));

        public Profile Profile => _inner.Profile;
        public IAnsiConsoleCursor Cursor => _inner.Cursor;
        public IAnsiConsoleInput Input => this;
        public IExclusivityMode ExclusivityMode => _inner.ExclusivityMode;
        public RenderPipeline Pipeline => _inner.Pipeline;
        public void Clear(bool home) => _inner.Clear(home);
        public void Write(IRenderable renderable) => _inner.Write(renderable);
        public void WriteAnsi(Action<AnsiWriter> action) => _inner.WriteAnsi(action);
        public bool IsKeyAvailable() => _keys.Count > 0;

        public ConsoleKeyInfo? ReadKey(bool intercept) =>
            _keys.TryDequeue(out var key) ? key : throw new InvalidOperationException("Asked more than the test answers.");

        public Task<ConsoleKeyInfo?> ReadKeyAsync(bool intercept, CancellationToken cancellationToken) => Task.FromResult(ReadKey(intercept));
    }

    /// <summary>A queue at an address on this machine that lists the tasks it holds, and notes what it was asked.</summary>
    private sealed class ListedQueue : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly QueueTask[] _tasks;

        public ListedQueue(params QueueTask[] tasks)
        {
            _tasks = tasks;
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Address = $"http://localhost:{port}";
            _listener.Prefixes.Add(Address + "/");
            _listener.Start();
            _ = AnswerAsync();
        }

        public string Address { get; }

        public ConcurrentQueue<string> Told { get; } = new();

        private async Task AnswerAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException)
                {
                    return;
                }

                Told.Enqueue($"{context.Request.HttpMethod} {context.Request.Url!.PathAndQuery}");
                var allowed = context.Request.Headers["Authorization"] == "Bearer s3cret";
                var listed = allowed && context.Request is { HttpMethod: "GET", Url.AbsolutePath: "/tasks" };
                context.Response.StatusCode = listed ? 200 : allowed ? 405 : 401;
                var body = Encoding.UTF8.GetBytes(listed ? JsonSerializer.Serialize(_tasks, Json.Line) : "{}");
                context.Response.ContentType = "application/json";
                await context.Response.OutputStream.WriteAsync(body);
                context.Response.Close();
            }
        }

        public void Dispose() => _listener.Close();
    }
}

/// <summary>The commands run apart from the other tests: they set CID_HOME for the whole process.</summary>
[CollectionDefinition(nameof(CommandsTests), DisableParallelization = true)]
public sealed class CommandsCollection;
