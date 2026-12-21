using ConsiderItDone.Core;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;

namespace ConsiderItDone.Queue.Tests;

/// <summary>A played runner: connected as cid runner connects, over the server of the test.</summary>
internal sealed class PlayedRunner(HubConnection connection)
{
    public HubConnection Connection => connection;
    public List<List<QueueTask>> Assigned { get; } = [];
    public List<string> Watched { get; } = [];
    public List<RunAnswer> Answers { get; } = [];
    public List<RunCommand> Commands { get; } = [];
    public bool Replaced { get; set; }

    /// <summary>What it answers when asked to do something: what went wrong, or null.</summary>
    public string? Says { get; set; }

    /// <summary>What it does with a command before it answers, as a runner that fetches the images of a message.</summary>
    public Func<RunCommand, Task>? WhenTold { get; set; }

    /// <summary>Whether it says that it sends diffs, as a runner does since it can; an older one does not.</summary>
    public bool SendsDiffs { get; set; } = true;

    /// <summary>What a run changed, as the runner read it from git.</summary>
    public Task DiffAsync(string run, RunDiff diff) => connection.SendAsync(RunnerProtocol.Diff, run, RunnerProtocol.Write(diff));

    /// <summary>The repositories it says it serves when it says hello: shop alone, unless others are set.</summary>
    public List<ServedRepository> Repositories { get; set; } = [new ServedRepository { Name = "shop", Remote = Remotes.Normal("https://github.com/team/shop.git") }];

    public Task HelloAsync(params string[] runs) => connection.SendAsync(RunnerProtocol.Hello, RunnerProtocol.Write(new RunnerHello
    {
        Machine = "alex-laptop",
        Version = "1.2.3",
        Repositories = Repositories,
        Runs = [.. runs],
        Diffs = SendsDiffs,
    }));

    public Task RunAsync(string id, RunStatus status, RunPrompt? prompt = null, Action<RunReport>? more = null)
    {
        var report = new RunReport
        {
            State = new RunState { Id = id, Task = "Add a greeting", Status = status, CreatedAt = DateTimeOffset.UtcNow },
            Hosted = true,
            Active = status is RunStatus.Running or RunStatus.Waiting,
            Prompt = prompt,
            Repository = "shop",
        };
        more?.Invoke(report);
        return connection.SendAsync(RunnerProtocol.Run, RunnerProtocol.Write(report));
    }

    /// <summary>What the agents of a run wrote down on the way, all of it.</summary>
    public Task JournalAsync(string run, params JournalEntry[] entries) => connection.SendAsync(RunnerProtocol.Journal, run, RunnerProtocol.Write(entries.ToList()));

    /// <summary>What was said in a run, as the runner has it.</summary>
    public Task SaidAsync(string run, int from, List<ChatEntry> entries) => connection.SendAsync(RunnerProtocol.Chat, run, from, RunnerProtocol.Write(entries));

    public Task ChatAsync(string run, int from, params string[] texts) => connection.SendAsync(RunnerProtocol.Chat, run, from,
        RunnerProtocol.Write(texts.Select(text => new ChatEntry { Kind = ChatKind.Said, Agent = "analyst", Text = text }).ToList()));

    /// <summary>Connects to the hub of a started server with a token, as cid runner does. Failing as the client fails where the server refuses it.</summary>
    public static async Task<PlayedRunner> ConnectAsync(WebApplicationFactory<Program> server, string token)
    {
        var connection = new HubConnectionBuilder()
            .WithUrl("http://localhost" + RunnerProtocol.Path, options =>
            {
                options.HttpMessageHandlerFactory = _ => server.Server.CreateHandler();
                options.Transports = HttpTransportType.LongPolling;
                options.AccessTokenProvider = () => Task.FromResult<string?>(token);
            })
            .Build();
        var runner = new PlayedRunner(connection);
        connection.On<string>(RunnerProtocol.Assigned, json => { lock (runner.Assigned) runner.Assigned.Add(RunnerProtocol.Read<List<QueueTask>>(json)!); });
        connection.On<string>(RunnerProtocol.Watch, id => { lock (runner.Watched) runner.Watched.Add(id); });
        connection.On<string, string?>(RunnerProtocol.Answer, json =>
        {
            runner.Answers.Add(RunnerProtocol.Read<RunAnswer>(json)!);
            return runner.Says;
        });
        connection.On<string, string?>(RunnerProtocol.Command, async json =>
        {
            var command = RunnerProtocol.Read<RunCommand>(json)!;
            if (runner.WhenTold is { } told) await told(command);
            lock (runner.Commands) runner.Commands.Add(command);
            return runner.Says;
        });
        connection.On(RunnerProtocol.Replaced, () => { runner.Replaced = true; });
        try
        {
            await connection.StartAsync();
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }

        return runner;
    }
}
