using ConsiderItDone.Core;
using Microsoft.AspNetCore.SignalR;

namespace ConsiderItDone.Queue;

/// <summary>What the server knows of the runner of one developer: whether it is connected, the repositories it serves, and the runs on the machine.</summary>
/// <param name="Connected">Whether the runner is connected at this moment. What else is here is as it last said.</param>
/// <param name="Runs">The newest first.</param>
public sealed record RunnerView(bool Connected, string Machine, string Version, IReadOnlyList<ServedRepository> Repositories, IReadOnlyList<RunReport> Runs)
{
    public static readonly RunnerView None = new(false, "", "", [], []);
}

/// <summary>
/// The runners connected to this server, one per developer, and what each said of the runs on its
/// machine. Kept in memory only: a runner says everything anew whenever it connects, so nothing of
/// it has to outlast the server. The pages read from here and steer the runs through here; the
/// server itself decides nothing for a run.
/// </summary>
public sealed class Runners(IHubContext<RunnerHub> hub, QueueStore store, Statistics statistics, ILogger<Runners> log)
{
    /// <summary>How long a runner has to answer what it is asked.</summary>
    internal static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    public const string NotConnected = "Your machine is not connected. Start cid runner on it.";

    private readonly object _gate = new();
    private readonly Dictionary<string, Runner> _runners = [];

    /// <summary>Called with the id of a developer whenever what is known of their runner changed. From any thread.</summary>
    public event Action<string>? Changed;

    public RunnerView Of(string person)
    {
        lock (_gate)
        {
            return _runners.TryGetValue(person, out var runner)
                ? new RunnerView(runner.Connection is not null, runner.Hello.Machine, runner.Hello.Version, [.. runner.Hello.Repositories],
                    [.. runner.Runs.Values.OrderByDescending(run => run.State.CreatedAt)])
                : RunnerView.None;
        }
    }

    /// <summary>The conversation of a run as far as the runner sent it; null until it sent any of it.</summary>
    public IReadOnlyList<ChatEntry>? ChatOf(string person, string runId)
    {
        lock (_gate)
        {
            return _runners.TryGetValue(person, out var runner) && runner.Chats.TryGetValue(runId, out var chat) ? [.. chat] : null;
        }
    }

    /// <summary>What the agents of a run wrote down on the way, as the runner sent it; empty until it did, and from a runner older than that.</summary>
    public IReadOnlyList<JournalEntry> JournalOf(string person, string runId)
    {
        lock (_gate)
        {
            return _runners.TryGetValue(person, out var runner) && runner.Journals.TryGetValue(runId, out var journal) ? journal : [];
        }
    }

    /// <summary>What a run changed, as the runner sent it last; null until it did. Kept with the runner's connection alone, and gone with it.</summary>
    public RunDiff? DiffOf(string person, string runId)
    {
        lock (_gate)
        {
            return _runners.TryGetValue(person, out var runner) ? runner.Diffs.GetValueOrDefault(runId) : null;
        }
    }

    /// <summary>Whether the runner of a developer sends diffs at all: one older than that does not.</summary>
    public bool SendsDiffs(string person)
    {
        lock (_gate)
        {
            return _runners.TryGetValue(person, out var runner) && runner.Hello.Diffs;
        }
    }

    // ---- What a runner says -------------------------------------------------------------------

    internal void Connected(Person person, string connection)
    {
        string? before;
        lock (_gate)
        {
            if (!_runners.TryGetValue(person.Id, out var runner)) _runners[person.Id] = runner = new Runner();
            before = runner.Connection;
            runner.Connection = connection;
        }

        // One runner per developer, as one machine: a second takes the place of the first.
        if (before is not null && before != connection) _ = hub.Clients.Client(before).SendAsync(RunnerProtocol.Replaced);
        log.LogInformation("The runner of {Person} connected", person.FullName);
        Changed?.Invoke(person.Id);
    }

    internal void Disconnected(Person person, string connection)
    {
        lock (_gate)
        {
            if (!_runners.TryGetValue(person.Id, out var runner) || runner.Connection != connection) return;
            runner.Connection = null;
            // The code is on the machine: what it changed is known only while it is there.
            runner.Diffs.Clear();
            // What its runs asked cannot be answered now, and is asked anew when it is back.
            foreach (var run in runner.Runs.Values) run.Active = false;
        }

        log.LogInformation("The runner of {Person} is gone", person.FullName);
        Changed?.Invoke(person.Id);
    }

    internal void Hello(Person person, string connection, RunnerHello hello)
    {
        lock (_gate)
        {
            if (!Current(person, connection, out var runner)) return;
            runner.Hello = hello;
            var known = hello.Runs.ToHashSet();
            foreach (var gone in runner.Runs.Keys.Where(id => !known.Contains(id)).ToList())
            {
                runner.Runs.Remove(gone);
                runner.Chats.Remove(gone);
                runner.Journals.Remove(gone);
                runner.Diffs.Remove(gone);
            }
        }

        Changed?.Invoke(person.Id);
        // What was assigned while it was away, or for a repository it serves only now.
        Assigned(person.Id);
    }

    internal void Run(Person person, string connection, RunReport report)
    {
        if (report.State.Id.Length == 0) return;
        lock (_gate)
        {
            if (!Current(person, connection, out var runner)) return;
            runner.Runs[report.State.Id] = report;
        }

        statistics.Keep(person.Id, report);

        Changed?.Invoke(person.Id);
    }

    /// <summary>Entries of the conversation of a run, from the index <paramref name="from"/> on. Whether they fit to what is here: where not, the runner is asked for all of it anew.</summary>
    internal bool Chat(Person person, string connection, string runId, int from, List<ChatEntry> entries)
    {
        lock (_gate)
        {
            if (!Current(person, connection, out var runner)) return true;
            if (!runner.Chats.TryGetValue(runId, out var chat))
            {
                if (from != 0) return false;
                runner.Chats[runId] = chat = [];
            }

            if (from == 0) chat.Clear();
            else if (from != chat.Count) return false;
            chat.AddRange(entries);
        }

        Changed?.Invoke(person.Id);
        return true;
    }

    internal void Journal(Person person, string connection, string runId, List<JournalEntry> entries)
    {
        lock (_gate)
        {
            if (!Current(person, connection, out var runner)) return;
            runner.Journals[runId] = entries;
        }

        Changed?.Invoke(person.Id);
    }

    internal void Diff(Person person, string connection, string runId, RunDiff diff)
    {
        lock (_gate)
        {
            if (!Current(person, connection, out var runner)) return;
            runner.Diffs[runId] = diff;
        }

        Changed?.Invoke(person.Id);
    }

    private bool Current(Person person, string connection, out Runner runner) =>
        _runners.TryGetValue(person.Id, out runner!) && runner.Connection == connection;

    // ---- What the server says to a runner -----------------------------------------------------

    /// <summary>Tells the runner of a developer the tasks assigned to them, where it is connected; it takes and starts them. It is told again whenever it connects.</summary>
    public void Assigned(string person)
    {
        if (ConnectionOf(person) is not { } connection) return;
        var tasks = store.AssignedTo(person);
        if (tasks.Count > 0) _ = hub.Clients.Client(connection).SendAsync(RunnerProtocol.Assigned, RunnerProtocol.Write(tasks));
    }

    /// <summary>Someone looks at the conversation of a run: the runner sends it, and what is added to it.</summary>
    public void Watch(string person, string runId)
    {
        if (ConnectionOf(person) is { } connection) _ = hub.Clients.Client(connection).SendAsync(RunnerProtocol.Watch, runId);
    }

    /// <summary>The answer to what a run asked. What went wrong, or null.</summary>
    public Task<string?> AnswerAsync(string person, RunAnswer answer) => AskAsync(person, RunnerProtocol.Answer, RunnerProtocol.Write(answer));

    /// <summary>Something to do with a run. What went wrong, or null.</summary>
    public Task<string?> CommandAsync(string person, RunCommand command) => AskAsync(person, RunnerProtocol.Command, RunnerProtocol.Write(command));

    private async Task<string?> AskAsync(string person, string method, string json)
    {
        if (ConnectionOf(person) is not { } connection) return NotConnected;
        using var patience = new CancellationTokenSource(Patience);
        try
        {
            return await hub.Clients.Client(connection).InvokeAsync<string?>(method, json, patience.Token);
        }
        catch (OperationCanceledException)
        {
            return "Your machine did not answer in time. Try again.";
        }
        catch (Exception e) when (e is HubException or IOException or InvalidOperationException)
        {
            return $"Your machine could not be reached: {e.Message}";
        }
    }

    private string? ConnectionOf(string person)
    {
        lock (_gate) return _runners.GetValueOrDefault(person)?.Connection;
    }

    private sealed class Runner
    {
        public string? Connection { get; set; }
        public RunnerHello Hello { get; set; } = new();
        public Dictionary<string, RunReport> Runs { get; } = [];
        public Dictionary<string, List<ChatEntry>> Chats { get; } = [];
        public Dictionary<string, IReadOnlyList<JournalEntry>> Journals { get; } = [];
        public Dictionary<string, RunDiff> Diffs { get; } = [];
    }
}

/// <summary>
/// Where the runner of a developer's machine connects, with the token of that machine: so the
/// server knows whose it is. A runner only tells; what it is told to do, it decides itself.
/// </summary>
public sealed class RunnerHub(Runners runners) : Hub
{
    private Person? Person => Context.GetHttpContext()?.Items[Program.PersonItem] as Person;

    public override Task OnConnectedAsync()
    {
        // The token of the team is nobody's: a runner is the machine of one developer.
        if (Person is not { } person)
        {
            Context.Abort();
            return Task.CompletedTask;
        }

        runners.Connected(person, Context.ConnectionId);
        return base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        if (Person is { } person) runners.Disconnected(person, Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }

    public void Hello(string json)
    {
        if (Person is { } person && RunnerProtocol.Read<RunnerHello>(json) is { } hello) runners.Hello(person, Context.ConnectionId, hello);
    }

    public void Run(string json)
    {
        if (Person is { } person && RunnerProtocol.Read<RunReport>(json) is { } report) runners.Run(person, Context.ConnectionId, report);
    }

    public void Journal(string runId, string json)
    {
        if (Person is { } person && RunnerProtocol.Read<List<JournalEntry>>(json) is { } entries) runners.Journal(person, Context.ConnectionId, runId, entries);
    }

    public void Diff(string runId, string json)
    {
        if (Person is { } person && RunnerProtocol.Read<RunDiff>(json) is { } diff) runners.Diff(person, Context.ConnectionId, runId, diff);
    }

    public async Task Chat(string runId, int from, string json)
    {
        if (Person is not { } person || RunnerProtocol.Read<List<ChatEntry>>(json) is not { } entries) return;
        if (!runners.Chat(person, Context.ConnectionId, runId, from, entries)) await Clients.Caller.SendAsync(RunnerProtocol.Watch, runId);
    }
}
