using System.Net;
using ConsiderItDone.Core;
using Microsoft.AspNetCore.SignalR.Client;
using Spectre.Console;

namespace ConsiderItDone.Cli;

/// <summary>
/// <c>cid runner</c> and <c>cid repos</c>: the machine of a developer as the CID server steers it.
/// The runner opens one connection to the server and keeps it open; nothing listens on the machine.
/// </summary>
internal static class RunnerCommands
{
    /// <summary>Runs until it is stopped: starts what its developer took in the browser, and tells the server how the runs get on.</summary>
    public static async Task<int> RunAsync(string version)
    {
        var store = new RunStore();
        var config = CidConfig.Load(store, null);
        if (QueueClient.From(config) is not { } queue)
            return Print("This machine is joined to no CID server yet: cid login https://cid.example.com.", 2);
        if (!config.QueueToken.Trim().StartsWith("cid_", StringComparison.Ordinal))
            return Print("The runner needs the token of this machine, not the one of the team: cid login " + queue.Server, 2);

        var folders = RunnerHost.Repositories(store);
        AnsiConsole.MarkupLine(folders.Count == 0
            ? "[yellow]This runner serves no repository yet.[/] Add a clone with cid repos add <path>; it is picked up while the runner runs."
            : $"[grey]Serves {folders.Count} {(folders.Count == 1 ? "repository" : "repositories")}: {Markup.Escape(string.Join(", ", folders))}[/]");

        var token = config.QueueToken.Trim();
        await using var connection = new HubConnectionBuilder()
            .WithUrl(queue.Server + RunnerProtocol.Path, options => options.AccessTokenProvider = () => Task.FromResult<string?>(token))
            .WithAutomaticReconnect(new Patient())
            .Build();

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, pressed) =>
        {
            pressed.Cancel = true;
            stop.Cancel();
        };

        var host = new RunnerHost(store, of => new ClaudeCodeRunner(of, store.SaveUsage), new Link(connection), version, queue, Environment.UserName);
        host.Said += Say;
        connection.On<string>(RunnerProtocol.Assigned, json => { _ = Task.Run(() => host.AssignedAsync(json)); });
        connection.On<string>(RunnerProtocol.Watch, host.Watch);
        connection.On<string, string?>(RunnerProtocol.Answer, host.Answer);
        connection.On<string, string?>(RunnerProtocol.Command, host.CommandAsync);
        connection.On(RunnerProtocol.Replaced, () =>
        {
            Say("Another runner of yours connected and took the place of this one, which stops.");
            stop.Cancel();
        });
        connection.Reconnecting += _ =>
        {
            Say("The server is gone. Runs that wait keep waiting; connecting again …");
            return Task.CompletedTask;
        };
        connection.Reconnected += _ =>
        {
            Say("Connected again.");
            return host.ConnectedAsync();
        };

        // The server may be down when the runner starts: it asks until it is there.
        for (var attempt = 0; !stop.IsCancellationRequested; attempt++)
        {
            try
            {
                await connection.StartAsync(stop.Token);
                break;
            }
            catch (HttpRequestException e) when (e.StatusCode == HttpStatusCode.Unauthorized)
            {
                return Print($"{queue.Server} does not know the token of this machine any more: it was withdrawn, or another machine of yours took its place. Join again with cid login {queue.Server}.", 1);
            }
            catch (Exception e) when (e is HttpRequestException or IOException or TimeoutException or InvalidOperationException)
            {
                if (attempt == 0) Say($"{queue.Server} cannot be reached ({e.Message}); trying until it can.");
                try
                {
                    await Task.Delay(Patient.Wait(attempt), stop.Token);
                }
                catch (OperationCanceledException)
                {
                    return 0;
                }
            }
            catch (OperationCanceledException)
            {
                return 0;
            }
        }

        if (stop.IsCancellationRequested) return 0;
        Say($"Connected to {queue.Server}. Stop with Ctrl+C: runs at work are interrupted, and can be resumed.");
        await host.ConnectedAsync();
        await host.RunAsync(stop.Token);
        await host.StopAsync();
        return 0;
    }

    /// <summary><c>cid repos</c>, <c>cid repos add [path]</c>, <c>cid repos remove [path]</c>.</summary>
    public static async Task<int> ReposAsync(string[] words)
    {
        var store = new RunStore();
        switch (words)
        {
            case []:
                var folders = RunnerHost.Repositories(store);
                if (folders.Count == 0) return Print("The runner of this machine serves no repository. Add a clone: cid repos add <path>.");
                foreach (var folder in folders)
                {
                    var remote = Directory.Exists(folder) ? await Remotes.OfAsync(folder, Remote(store, folder), default) : null;
                    AnsiConsole.MarkupLine(remote is null
                        ? $"{Markup.Escape(folder)}  [yellow]no clone with a remote, so not served[/]"
                        : $"{Markup.Escape(folder)}  [grey]{Markup.Escape(remote)}[/]");
                }

                return 0;

            case ["add", .. var rest] when rest.Length <= 1:
                if (await RootAsync(rest.FirstOrDefault()) is not { } added) return Print("That is no folder of a git repository.", 1);
                if (await Remotes.OfAsync(added, Remote(store, added), default) is not { } address)
                    return Print($"{added} has no remote, so no task could be said to be for it.", 1);
                return Print(RunnerHost.Add(store, added)
                    ? $"The runner serves {added} ({address}) from now on."
                    : $"The runner serves {added} already.");

            case ["remove", .. var rest] when rest.Length <= 1:
                // Also a folder that is gone can be taken out: by the path it was added with.
                var removed = await RootAsync(rest.FirstOrDefault()) ?? Path.GetFullPath(rest.FirstOrDefault() ?? ".");
                return RunnerHost.Remove(store, removed)
                    ? Print($"The runner no longer serves {removed}. Its runs stay on this machine.")
                    : Print($"The runner does not serve {removed}. cid repos lists what it serves.", 1);

            default:
                return Print("cid repos, cid repos add [path] or cid repos remove [path].", 2);
        }
    }

    private static string Remote(RunStore store, string folder)
    {
        try
        {
            return CidConfig.Load(store, folder).Remote;
        }
        catch (PipelineException)
        {
            return new CidConfig().Remote;
        }
    }

    /// <summary>The root of the repository a folder is in, as git names it; null where it is in none.</summary>
    private static async Task<string?> RootAsync(string? folder)
    {
        var path = Path.GetFullPath(folder ?? ".");
        if (!Directory.Exists(path)) return null;
        try
        {
            return Path.GetFullPath(await new Git(path).LineAsync(default, "rev-parse", "--show-toplevel"));
        }
        catch (PipelineException)
        {
            return null;
        }
    }

    private static void Say(string line) =>
        AnsiConsole.MarkupLine($"[grey]{DateTime.Now:HH:mm:ss}[/] {Markup.Escape(line)}");

    private static int Print(string text, int code = 0)
    {
        AnsiConsole.MarkupLine(Markup.Escape(text));
        return code;
    }

    private sealed class Link(HubConnection connection) : IRunnerLink
    {
        public async Task<bool> SendAsync(string method, params object?[] arguments)
        {
            if (connection.State != HubConnectionState.Connected) return false;
            try
            {
                await connection.SendCoreAsync(method, arguments);
                return true;
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or OperationCanceledException)
            {
                return false;
            }
        }
    }

    /// <summary>Connects again for as long as it takes, waiting longer each time, up to half a minute.</summary>
    private sealed class Patient : IRetryPolicy
    {
        public static TimeSpan Wait(long attempt) => TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, Math.Min(attempt, 5))));

        public TimeSpan? NextRetryDelay(RetryContext context) => Wait(context.PreviousRetryCount);
    }
}
