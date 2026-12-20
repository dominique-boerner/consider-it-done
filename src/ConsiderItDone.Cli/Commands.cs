using System.Reflection;
using ConsiderItDone.Core;
using Spectre.Console;

namespace ConsiderItDone.Cli;

public static class Commands
{
    /// <summary>The tools that speak to the hosts of the pull requests: those installed, and played ones in tests.</summary>
    internal static Forges Forges { get; set; } = Forges.Installed;

    private const string Help = """
        consider-it-done (cid): hand a task to a pipeline of agents and get a pull request.

          cid "<task>"            work a task in the repository of the current folder
          cid paste               the same, with the task taken from the clipboard
          cid run -f <file>       the same, with the task read from a file
          cid runs                list the runs
          cid show [run]          the journal and the pull request text of a run
          cid resume [run]        take a run that was interrupted or failed up again where it stopped
          cid publish [run]       push the branch of a run and open its pull request
          cid update [run|--all]  bring the open pull request of a run up to date with the branch
                                  it goes to, resolving the conflicts; --all: every one here that
                                  has conflicts
          cid clean [run|--all]   remove the worktree of a run (its branch and record stay)
          cid stats               how many runs of this repository still needed a correction
                                  after their end, in the last 30 days and week by week, with
                                  what the review and mutation testing found on the way
          cid queue               the tasks of the queue for the repository of the current folder
          cid take [key|id]       take a task of the queue and work it here: the one named, or
                                  else the oldest open one for this repository
          cid queue remove <key|id>  take a task out of the queue; asks first where someone has it
          cid login <server>      join this machine to a CID server: confirm a code in the browser
          cid repos [add|remove] [path]  the clones the runner of this machine serves
          cid runner              run until stopped: start what you took in the browser, steered from there
                                  and get a token of your own, in the place of queue_token

        Ctrl+C interrupts a run: 'cid resume' takes it up there. x aborts it, and an aborted run
        stays ended.

        A task of several lines, or one with quotes in it, does not survive a command line:
        copy it and use 'cid paste', or put it in a file.

        Where a run begins: where your checkout stands, if that has everything the main branch
        of the remote has. Otherwise you are asked. Say it up front with
          --here                  where the checkout stands
          --from <ref>            any branch or commit, such as origin/main

        Images, such as mockups of what is wanted, come with the task with
          --attach <file>         once for each image: PNG, JPEG, GIF or WebP
        The agents look at them. They are kept with the run, not put in the repository.

        Without [run], the newest run of the current repository is meant. A run can be named by
        any part of its id.

        The queue holds tasks for a team, put there with a POST by hand or by any tool.
        queue_url and queue_token in your config.json say where it is; 'cid login' sets both,
        with a token of your own, where the server has people sign in. A task is only taken
        with 'cid take', and the queue is told when its run is done, with the pull request, or
        aborted. One task per key: a key that is open or taken in the queue does not come in
        twice. 'cid queue remove' takes a task out for good.

        The pipeline: an analyst takes the task apart and asks you what the code cannot answer;
        you approve its plan; an implementer builds it; a reviewer who has not seen the
        implementer's reasoning checks it and sends it back while something blocks; a reporter
        writes the pull request, with what was assumed and what the review found. Nothing is
        pushed until you say so.
        """;

    /// <summary>Makes cid in a terminal start this copy: the one a Meerkat plugin brought along.</summary>
    private static int Link()
    {
        var store = new RunStore();
        Terminal.Link(store, AppContext.BaseDirectory);
        return Print(Terminal.IsOnPath(store)
            ? "cid in a terminal now starts this copy. Open a new terminal if it does not find it yet."
            : $"cid now starts this copy. Put {Terminal.BinDirectory(store)} on your PATH to reach it.");
    }

    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            // Where the run begins may be said anywhere on the line.
            var words = args.ToList();
            var here = words.Remove("--here");
            string? from = null;
            if (words.IndexOf("--from") is >= 0 and var at)
            {
                if (at + 1 >= words.Count) return Print("--from needs a branch or a commit.", 2);
                from = words[at + 1];
                words.RemoveRange(at, 2);
            }

            // So are the images that come with the task, one for each --attach.
            var images = new List<string>();
            while (words.IndexOf("--attach") is >= 0 and var attach)
            {
                if (attach + 1 >= words.Count || words[attach + 1].Trim().Length == 0) return Print("--attach needs a file.", 2);
                images.Add(Path.GetFullPath(words[attach + 1]));
                words.RemoveRange(attach, 2);
            }

            var begin = new Begin(here, from);
            return words switch
            {
                [] or ["help" or "--help" or "-h"] => Print(Help),
                ["--version" or "-v"] => Print(Version()),
                ["runs"] => Runs(),
                ["show", .. var rest] => Show([.. rest]),
                ["resume", .. var rest] => await ResumeAsync([.. rest]),
                ["publish", .. var rest] => await PublishAsync([.. rest]),
                ["update", .. var rest] => await UpdateAsync([.. rest]),
                ["clean", .. var rest] => await CleanAsync([.. rest]),
                ["stats"] => Stats(),
                ["queue"] => await QueueAsync(),
                ["queue", "remove", var name] when name.Trim().Length > 0 => await RemoveAsync(name.Trim()),
                // No name, an empty one or more than one: nothing is removed, and no run is started with these words.
                ["queue", "remove", ..] => Print("Name one task: cid queue remove <key|id>.", 2),
                ["login", var server] when server.Trim().Length > 0 => await LoginAsync(server),
                ["login", ..] => Print("Name the server: cid login https://cid.example.com.", 2),
                ["runner"] => await RunnerCommands.RunAsync(Version()),
                ["repos", .. var rest] => await RunnerCommands.ReposAsync([.. rest]),
                ["take", .. var rest] => rest.Count <= 1 ? await TakeAsync(rest.FirstOrDefault(), begin) : Print(Help, 2),
                ["link"] => Link(),
                ["paste"] => await WorkAsync(await Clipboard.ReadAsync(), begin, images, confirm: true),
                ["run", "-f" or "--file", var file] => await WorkAsync(File.ReadAllText(file), begin, images, confirm: false),
                ["run", .. var task] when task.Count > 0 => await WorkAsync(string.Join(' ', task), begin, images, confirm: false),
                [var first, ..] when !first.StartsWith('-') => await WorkAsync(string.Join(' ', words), begin, images, confirm: false),
                _ => Print(Help, 2),
            };
        }
        catch (PipelineException e)
        {
            AnsiConsole.MarkupLine($"[red]{Markup.Escape(e.Message)}[/]");
            return 1;
        }
        catch (FileNotFoundException e)
        {
            AnsiConsole.MarkupLine($"[red]{Markup.Escape(e.Message)}[/]");
            return 1;
        }
    }

    /// <summary>What the command line said about where the run begins.</summary>
    private sealed record Begin(bool Here, string? From);

    /// <param name="images">The full paths of the images that come with the task.</param>
    private static async Task<int> WorkAsync(string task, Begin begin, IReadOnlyList<string> images, bool confirm)
    {
        if (task.Trim().Length == 0) return Print(confirm ? "The clipboard holds no text." : "The task is empty.", 2);

        // An image that cannot be handed over is said before anything is asked.
        Attachments.Check(images);
        if (!IsTerminal) return Print(NeedsTerminal, 2);

        var store = new RunStore();
        var directory = Directory.GetCurrentDirectory();
        var git = new Git(directory);
        var root = await git.LineAsync(default, "rev-parse", "--show-toplevel");
        var config = CidConfig.Load(store, root);

        if (confirm)
        {
            // What was copied is not always what one meant to copy.
            AnsiConsole.Write(Views.Task(task, images));
            if (!AnsiConsole.Confirm("Work this task?")) return 1;
        }

        var from = await WhereToBeginAsync(git, root, config, begin);
        if (from is null) return 1;

        var state = await Pipeline.CreateRunAsync(store, config, directory, task, default, from, images);
        return await WorkRunAsync(store, config, state);
    }

    private static bool IsTerminal => Answering ?? (AnsiConsole.Profile.Capabilities.Interactive && !Console.IsInputRedirected);

    private const string NeedsTerminal = "cid needs a terminal: it asks you questions on the way.";

    /// <summary>Where the run begins, as the user says or is asked; null when they would rather not start.</summary>
    private static async Task<StartPoint?> WhereToBeginAsync(Git git, string root, CidConfig config, Begin begin)
    {
        var from = await ChooseStartAsync(root, config, begin);
        if (from is null) return null;

        if (from.Ref == "HEAD" && await git.IsDirtyAsync(default))
        {
            AnsiConsole.MarkupLine(
                "[yellow]There are uncommitted changes here.[/] The run starts from the last commit and will not see them.");
            if (!AnsiConsole.Confirm("Start anyway?")) return null;
        }

        return from;
    }

    private static async Task<int> WorkRunAsync(RunStore store, CidConfig config, RunState state)
    {
        var tui = new Tui();
        var pipeline = new Pipeline(store, config, new ClaudeCodeRunner(config, store.SaveUsage), tui, state, forges: Forges);
        return await tui.RunAsync(pipeline, state, pipeline.RunAsync);
    }

    // ---- The queue ---------------------------------------------------------------------------

    private const string NoQueue =
        "No queue is set. Name it in your config.json with \"queue_url\" (such as https://queue.example.com) and \"queue_token\".";

    /// <summary>
    /// Joins this machine to a CID server: shows the code the server gave, opens the page it is
    /// confirmed on, and waits for the token, which it keeps with the address of the server in the
    /// user's configuration. A login on another machine takes the place of this one.
    /// </summary>
    private static async Task<int> LoginAsync(string server)
    {
        if (QueueLogin.Address(server) is not { } address)
            return Print("That is no address of a server: it begins with https://, or with http:// for one on this machine.", 2);

        var store = new RunStore();
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        try
        {
            var started = await QueueLogin.StartAsync(http, address, Environment.MachineName, default);
            AnsiConsole.MarkupLine($"Confirm this code in the browser, signed in at {Markup.Escape(address)}: [bold]{Markup.Escape(started.UserCode)}[/]");
            AnsiConsole.MarkupLine($"[grey]{Markup.Escape(started.VerificationUriComplete)}[/]");
            // Only to a page of the server that was named: what it answers is not trusted to say where to go.
            if (IsTerminal && started.VerificationUriComplete.StartsWith(address + "/", StringComparison.Ordinal)) OpenInBrowser(started.VerificationUriComplete);

            if (await QueueLogin.WaitAsync(http, address, started, TimeProvider.System, default) is not { } joined)
                return Print("The code was not confirmed in time. Start again with cid login.", 1);

            CidConfig.SetForUser(store, CidConfig.QueueUrlKey, address);
            CidConfig.SetForUser(store, CidConfig.QueueTokenKey, joined.Token);
            AnsiConsole.MarkupLine($"[green]This machine is joined as {Markup.Escape(joined.Name)}.[/] cid queue and cid take ask as you from now on.");
            return 0;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return Print($"{address} cannot be reached: {e.Message}", 1);
        }
    }

    private static void OpenInBrowser(string page)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(page) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException)
        {
            // The address is shown; it can be opened by hand.
        }
    }

    /// <summary>The queue of the user's configuration, or null where it names none.</summary>
    private static QueueClient? Queue(RunStore store, string? root, out CidConfig config)
    {
        config = CidConfig.Load(store, root);
        return QueueClient.From(config);
    }

    /// <summary>The tasks of the queue for the repository of the current folder; outside a repository, all of them.</summary>
    private static async Task<int> QueueAsync()
    {
        var store = new RunStore();
        var root = TryRoot();
        if (Queue(store, root, out var config) is not { } queue) return Print(NoQueue, 2);

        var here = root is null ? null : await Remotes.OfAsync(root, config.Remote, default);
        var tasks = await queue.ListAsync(default);
        if (here is not null) tasks = tasks.Where(task => Remotes.Normal(task.Repository) == here).ToList();
        AnsiConsole.MarkupLine(here is null
            ? $"[grey]All tasks in the queue at {Markup.Escape(queue.Server)}[/]"
            : $"[grey]Tasks in the queue at {Markup.Escape(queue.Server)} for {Markup.Escape(here)}[/]");
        if (tasks.Count == 0) return Print("None.");

        var table = new Table().Border(TableBorder.Rounded).BorderColor(Color.Grey35);
        table.AddColumns("Task", "Title", "Status", "Who", "Pull request");
        foreach (var task in tasks.OrderBy(task => task.Status).ThenBy(task => task.CreatedAt))
        {
            var title = task.Title.ReplaceLineEndings(" ");
            table.AddRow(
                Markup.Escape(task.Name),
                Markup.Escape(title.Length > 50 ? title[..49] + "…" : title),
                task.Status switch
                {
                    QueueTaskStatus.Open => "[bold]open[/]",
                    QueueTaskStatus.Assigned => "[blue]assigned[/]",
                    QueueTaskStatus.Taken => "[yellow]taken[/]",
                    _ => "[green]done[/]",
                },
                Markup.Escape(task.TakenBy ?? ""),
                Markup.Escape(task.PrUrl ?? ""));
        }

        AnsiConsole.Write(table);
        return 0;
    }

    /// <summary>
    /// Takes a task of the queue on purpose and works it here, as a task typed at the terminal: it
    /// is shown and asked about first, since its text comes from outside, and taken only then.
    /// </summary>
    /// <param name="name">The key of the task or any part of its id; null for the oldest open task for this repository.</param>
    private static async Task<int> TakeAsync(string? name, Begin begin)
    {
        var store = new RunStore();
        var root = TryRoot();
        if (Queue(store, root, out var config) is not { } queue) return Print(NoQueue, 2);
        if (!IsTerminal) return Print(NeedsTerminal, 2);
        if (root is null) return Print("A task of the queue is worked in its repository: go to a checkout of it first.", 2);

        var here = await Remotes.OfAsync(root, config.Remote, default);
        if (here is null) return Print($"This repository has no remote '{config.Remote}', so no task of the queue can be said to be for it.", 1);

        // What its developer assigned to themselves in the browser comes first, then what is open.
        var assigned = (await queue.ListAsync(default, QueueTaskStatus.Assigned, mine: true)).Where(candidate => candidate.Status == QueueTaskStatus.Assigned).ToList();
        var open = (IReadOnlyList<QueueTask>)[.. assigned, .. await queue.ListAsync(default, QueueTaskStatus.Open)];
        var mine = open.Where(candidate => Remotes.Normal(candidate.Repository) == here).ToList();
        var task = name is null
            ? mine.OrderBy(candidate => candidate.Status == QueueTaskStatus.Assigned ? 0 : 1).ThenBy(candidate => candidate.CreatedAt).FirstOrDefault()
            : Named(mine, name);
        if (task is null && name is not null && Named(open, name) is { } elsewhere)
            return Print($"{elsewhere.Name} is for {elsewhere.Repository}, not for this repository. Take it in a checkout of that one.", 1);
        if (task is null)
        {
            return Print(name is null
                ? $"No open task in the queue for {here}. 'cid queue' lists what there is."
                : $"No open task '{name}' in the queue. 'cid queue' lists what there is.", 1);
        }

        // The text comes from whoever posted it: read it before an agent does.
        AnsiConsole.Write(Views.Task(task.RunTask(), []));
        if (!AnsiConsole.Confirm("Work this task?")) return 1;

        var git = new Git(root);
        var from = await WhereToBeginAsync(git, root, config, begin);
        if (from is null) return 1;

        var by = await git.TryLineAsync(default, "config", "user.name") is { Length: > 0 } user ? user : Environment.UserName;
        var take = await queue.TakeAsync(task.Id, by, default);
        if (!take.Accepted)
        {
            return Print(take.Task.Status == QueueTaskStatus.Done
                ? $"{task.Name} is done already."
                : $"{take.Task.TakenBy} took {task.Name} meanwhile.", 1);
        }

        RunState state;
        try
        {
            // The images its developer attached to it on the pages come with it, as with cid run --image.
            using var images = await queue.FetchImagesAsync(take.Task, default);
            state = await Pipeline.CreateRunAsync(store, config, root, task.RunTask(), default, from, images.Paths);
            state.Queue = new QueueLink { Server = queue.Server, TaskId = task.Id, Key = task.Key, Link = task.Link, TakenBy = by };
            store.Save(state);
        }
        catch (Exception e) when (e is PipelineException or IOException or UnauthorizedAccessException)
        {
            // Nobody works it: it goes back for someone else.
            try
            {
                await queue.ReleaseAsync(task.Id, by, default);
            }
            catch (PipelineException)
            {
                AnsiConsole.MarkupLine($"[yellow]{Markup.Escape(task.Name)} stays taken in the queue; give it back by hand.[/]");
            }

            throw;
        }

        return await WorkRunAsync(store, config, state);
    }

    /// <summary>
    /// Takes a task out of the queue for good, such as one sent by mistake. An open or a done one
    /// goes without a question; one that someone has is only removed after asking, since a run of
    /// theirs may be working on it. The queue is sent the id alone: a key is looked up here.
    /// </summary>
    /// <param name="name">The key of the task or any part of its id; never empty.</param>
    private static async Task<int> RemoveAsync(string name)
    {
        var store = new RunStore();
        var root = TryRoot();
        if (Queue(store, root, out var config) is not { } queue) return Print(NoQueue, 2);

        var here = root is null ? null : await Remotes.OfAsync(root, config.Remote, default);
        var tasks = await queue.ListAsync(default);
        // By its key: of one key in several repositories, the one of this repository; of one key done
        // before, the one still in work. Else by its whole id, else by a part of it: a part that holds
        // for several tasks names none of them, wherever they are.
        var candidates = tasks.Where(task => task.Key.Length > 0 && task.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (candidates.Count > 0)
        {
            if (here is not null && candidates.Where(task => Remotes.Normal(task.Repository) == here).ToList() is { Count: > 0 } mine) candidates = mine;
            if (candidates.Where(task => task.Status != QueueTaskStatus.Done).ToList() is { Count: > 0 } current) candidates = current;
        }

        if (candidates.Count == 0) candidates = tasks.Where(task => task.Id.Equals(name, StringComparison.OrdinalIgnoreCase)).ToList();
        if (candidates.Count == 0) candidates = tasks.Where(task => task.Id.Contains(name, StringComparison.OrdinalIgnoreCase)).ToList();

        if (candidates.Count == 0) return Print($"No task '{name}' in the queue. 'cid queue' lists what there is.", 1);
        if (candidates.Count > 1)
        {
            var table = new Table().Border(TableBorder.Rounded).BorderColor(Color.Grey35);
            table.AddColumns("Task", "Title", "Repository", "Status", "Id");
            foreach (var candidate in candidates.OrderBy(candidate => candidate.CreatedAt))
            {
                var title = candidate.Title.ReplaceLineEndings(" ");
                table.AddRow(
                    Markup.Escape(candidate.Name),
                    Markup.Escape(title.Length > 40 ? title[..39] + "…" : title),
                    Markup.Escape(candidate.Repository),
                    candidate.Status.ToString().ToLowerInvariant(),
                    Markup.Escape(candidate.Id));
            }

            AnsiConsole.Write(table);
            return Print($"{name} names several tasks; name one by its id.", 1);
        }

        var task = candidates[0];
        var taken = task.Status == QueueTaskStatus.Taken;
        if (taken)
        {
            if (!IsTerminal)
                return Print($"{task.TakenBy} has {task.Name}. A task someone has is only removed after asking: run 'cid queue remove {name}' at a terminal.", 2);

            AnsiConsole.MarkupLine(
                $"[yellow]{Markup.Escape($"{task.TakenBy} has {task.Name}; a run of theirs may be working on it.")}[/] That run keeps its work, and says at its end that the task is gone.");
            if (!AnsiConsole.Confirm("Remove it anyway?", defaultValue: false)) return 1;
        }

        var answer = await queue.RemoveAsync(task.Id, force: taken, default);
        if (answer is null) return Print($"{task.Name} is no longer in the queue.");
        return answer.Accepted
            ? Print($"Removed {task.Name} from the queue.")
            : Print($"{answer.Task.TakenBy} took {task.Name} meanwhile; it stays in the queue.", 1);
    }

    /// <summary>The task of that key, or else the first whose id holds what was given.</summary>
    private static QueueTask? Named(IReadOnlyList<QueueTask> tasks, string name) =>
        tasks.FirstOrDefault(task => task.Key.Length > 0 && task.Key.Equals(name, StringComparison.OrdinalIgnoreCase))
        ?? tasks.FirstOrDefault(task => task.Id.Contains(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// For tests: whether someone at the console answers what cid asks, where the process cannot
    /// tell, as with a console of the tests in place of the terminal. Null: the terminal says.
    /// </summary>
    internal static bool? Answering { get; set; }

    /// <summary>
    /// Takes a run that was interrupted or failed up again where it stopped, in this terminal,
    /// wherever it was worked before.
    /// </summary>
    private static async Task<int> ResumeAsync(IReadOnlyList<string> args)
    {
        var store = new RunStore();
        var run = Find(store, args.FirstOrDefault());
        if (!run.CanResume)
        {
            return Print(
                run.Status switch
                {
                    RunStatus.Done => $"{run.Id} is done: there is nothing to take up again. 'cid show {run.Id}' shows what came of it.",
                    RunStatus.Aborted => $"{run.Id} was aborted, and an aborted run stays ended. Start the task again for a new run.",
                    _ => $"{run.Id} is at work in another process: a cid in another terminal, or Meerkat.",
                },
                1);
        }

        if (!AnsiConsole.Profile.Capabilities.Interactive || Console.IsInputRedirected)
            return Print("cid needs a terminal: it asks you questions on the way.", 2);

        var config = CidConfig.Load(store, run.RepoPath);
        var tui = new Tui();
        var pipeline = new Pipeline(store, config, new ClaudeCodeRunner(config, store.SaveUsage), tui, run, forges: Forges);
        return await tui.RunAsync(pipeline, run, pipeline.ResumeAsync);
    }

    /// <summary>
    /// Brings the open pull request of a run that is done up to date with the branch it goes to, in
    /// this terminal: what was merged there since is merged into it, and the implementer resolves
    /// the conflicts. With --all, every run of this repository whose pull request has conflicts,
    /// one after the other.
    /// </summary>
    private static async Task<int> UpdateAsync(IReadOnlyList<string> args)
    {
        var store = new RunStore();
        List<RunState> runs;
        if (args is ["--all"])
        {
            var root = TryRoot() ?? throw new PipelineException("--all means the runs of the repository of the current folder, and this folder is in none.");
            var mine = store.List().Where(run => run is { Status: RunStatus.Done, PrUrl: not null } && RunStats.SamePath(run.RepoPath, root)).ToList();
            var settings = CidConfig.Load(store, root);

            // Where the repository is hosted cannot be told: why is said, and nobody is asked.
            var forge = await Forges.OfRepositoryAsync(root, settings, default);
            var kind = forge.Kind;
            var (noun, host, tool) = (PullRequests.Noun(kind), kind == ForgeKind.GitLab ? "GitLab" : "GitHub", kind == ForgeKind.GitLab ? "glab" : "gh");
            if (mine.Count == 0) return Print($"No run here has a {noun} open.");

            var open = await AnsiConsole.Status().StartAsync($"Asking {host} how the {noun}s stand…", _ => forge.OpenAsync(root, default));
            if (open is null) return Print($"{tool} could not say how the {noun}s stand. Name a run to bring it up to date anyway.", 1);
            runs = mine.Where(run => open.TryGetValue(run.PrUrl!, out var mergeable) && mergeable == Mergeable.Conflicting).ToList();
            if (runs.Count == 0) return Print($"No {noun} of a run here has conflicts.");
        }
        else
        {
            var run = Find(store, args.FirstOrDefault());
            if (run.PrUrl is null)
                return Print($"{run.Id} has no pull request. 'cid publish {run.Id}' opens one, from the newest state of its branch.", 1);
            runs = [run];
        }

        foreach (var run in runs)
        {
            // A run that cannot be brought up to date, as one whose pull request was merged, stays as it
            // was, and why is said before anything starts.
            await Pipeline.CheckUpdateAsync(run, default, Forges);
            if (!AnsiConsole.Profile.Capabilities.Interactive || Console.IsInputRedirected)
                return Print("cid needs a terminal: the implementer may ask you on the way.", 2);

            var config = CidConfig.Load(store, run.RepoPath);
            var tui = new Tui();
            var pipeline = new Pipeline(store, config, new ClaudeCodeRunner(config, store.SaveUsage), tui, run, forges: Forges);
            var code = await tui.RunAsync(pipeline, run, pipeline.UpdateAsync);
            if (code != 0) return code;
        }

        return 0;
    }

    /// <returns>Null when the user would rather not start.</returns>
    private static async Task<StartPoint?> ChooseStartAsync(string root, CidConfig config, Begin begin)
    {
        if (begin.From is not null) return await StartPoints.NamedAsync(root, begin.From, config, default);

        var points = await AnsiConsole.Status().StartAsync(
            $"Asking {config.Remote} for the newest state…", _ => StartPoints.FindAsync(root, config, default));
        if (begin.Here || points.Agree) return points.Here;

        // The checkout lacks commits of the main branch. Building on it may mean building on code that is gone.
        var remote = points.Remote!;
        var where = points.Here.BaseBranch.Length > 0 ? points.Here.BaseBranch : "a detached commit";
        AnsiConsole.MarkupLine(
            $"[yellow]This checkout is on {Markup.Escape(where)}, which lacks {points.Behind} commit{(points.Behind == 1 ? "" : "s")} of {Markup.Escape(remote.Ref)}.[/]");
        var newest = $"From {remote.Ref}, the newest state";
        var checkout = $"From this checkout ({where})";
        const string abort = "Do not start";
        var choice = AnsiConsole.Prompt(new SelectionPrompt<string>().Title("Where should the run begin?").AddChoices(newest, checkout, abort));
        return choice == newest ? remote : choice == checkout ? points.Here : null;
    }

    private static int Runs()
    {
        var runs = new RunStore().List();
        if (runs.Count == 0) return Print("No runs yet.");

        var table = new Table().Border(TableBorder.Rounded).BorderColor(Color.Grey35);
        table.AddColumns("Run", "Status", "Repository", "Task");
        foreach (var run in runs)
        {
            var task = run.Task.ReplaceLineEndings(" ");
            table.AddRow(
                Markup.Escape(run.Id),
                run.IsInterrupted() && run.Limit is null ? "[bold yellow]interrupted[/]" : Views.Status(run),
                Markup.Escape(Path.GetFileName(run.RepoPath)),
                Markup.Escape(task.Length > 60 ? task[..59] + "…" : task));
        }

        AnsiConsole.Write(table);
        return 0;
    }

    /// <summary>
    /// How many runs of the repository of the current folder still needed a correction after their
    /// end, in the last 30 days and week by week, with what the review and mutation testing found on
    /// the way; outside a repository, of every run. Read from the folder of the runs alone: nothing
    /// is asked of anyone.
    /// </summary>
    private static int Stats()
    {
        var store = new RunStore();
        var root = TryRoot();
        var stats = RunStats.Read(store, DateTimeOffset.Now, root);
        var days = RunStats.Window.Days;
        AnsiConsole.MarkupLine(root is null
            ? $"[grey]All runs of the last {days} days, from {Markup.Escape(store.RunsDir)}[/]"
            : $"[grey]Runs of {Markup.Escape(root)} in the last {days} days, from {Markup.Escape(store.RunsDir)}[/]");

        if (stats.Runs.Count == 0)
        {
            AnsiConsole.WriteLine(root is null ? $"No run ended in the last {days} days." : $"No run here ended in the last {days} days.");
            NotCounted(stats);
            return 0;
        }

        if (stats.Percent is { } percent) AnsiConsole.MarkupLine($"{Markup.Escape(stats.Sentence)}: [bold]{percent}%[/].");
        if (stats.LeftOut > 0)
        {
            AnsiConsole.MarkupLine(stats.LeftOut == 1
                ? "[grey]1 run is left out: what was written to it after its end was not told apart, as in runs from before cid stats, or as an agent at work read it.[/]"
                : $"[grey]{stats.LeftOut} runs are left out: what was written to them after their end was not told apart, as in runs from before cid stats, or as an agent at work read it.[/]");
        }

        NotCounted(stats);
        AnsiConsole.WriteLine();

        var table = new Table().Border(TableBorder.Rounded).BorderColor(Color.Grey35);
        // A narrow terminal wraps the headings, and never a date.
        table.AddColumn(new TableColumn("Week").NoWrap());
        foreach (var heading in new[] { "Runs", "No correction", "Corrections", "Plan changes", "Review rounds", "Findings blocking / minor", "Faults noticed", "Retest steps" })
            table.AddColumn(new TableColumn(heading).RightAligned());
        foreach (var (monday, week) in stats.Weeks())
            table.AddRow(StatsRow(monday.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), week));
        table.AddRow(StatsRow($"[bold]{days} days[/]", stats));
        AnsiConsole.Write(table);

        // Named, so that 'cid show' finds what was corrected.
        if (stats.Corrected.Count > 0)
        {
            AnsiConsole.WriteLine();
            AnsiConsole.MarkupLine("Corrected after their end:");
            foreach (var run in stats.Corrected)
            {
                var task = run.Run.Task.ReplaceLineEndings(" ");
                var times = run.Corrections == 1 ? "1 correction" : $"{run.Corrections} corrections";
                AnsiConsole.MarkupLine(
                    $"  {Markup.Escape(run.Run.Id)}  [grey]{times}[/]  {Markup.Escape(task.Length > 60 ? task[..59] + "…" : task)}");
            }
        }

        return 0;
    }

    /// <summary>A row of the table of <see cref="Stats"/>: a week, or the whole span.</summary>
    private static string[] StatsRow(string label, RunStats stats)
    {
        var below = (string text) => $"\n[grey]{text}[/]";
        return
        [
            label,
            $"{stats.Runs.Count}",
            stats.Percent is { } percent ? $"{stats.WithoutCorrection} of {stats.Counted}{below($"{percent}%")}" : "–",
            $"{stats.Corrections}" + (stats.Wishes > 0 ? below(stats.Wishes == 1 ? "1 wish" : $"{stats.Wishes} wishes") : ""),
            $"{stats.PlanChanges}",
            $"{stats.ReviewRounds}",
            $"{stats.Blocking} / {stats.Minor}",
            stats.FaultsTried == 0
                ? "–"
                : $"{stats.FaultsNoticed} of {stats.FaultsTried}" + (stats.FaultsEstimated > 0 ? below($"{stats.FaultsEstimated} estimated") : ""),
            stats.RetestSteps is not { } steps
                ? "–"
                : $"{steps}" + (stats.RetestRuns < stats.Runs.Count ? below($"in {stats.RetestRuns} of {stats.Runs.Count} runs") : ""),
        ];
    }

    /// <summary>The runs of the span that are in no figure, as they did not end done; nothing where there are none.</summary>
    private static void NotCounted(RunStats stats)
    {
        var not = new List<string>();
        if (stats.Failed > 0) not.Add($"{stats.Failed} failed");
        if (stats.Aborted > 0) not.Add($"{stats.Aborted} aborted");
        if (stats.Interrupted > 0) not.Add($"{stats.Interrupted} interrupted");
        if (stats.AtWork > 0) not.Add($"{stats.AtWork} at work");
        if (not.Count > 0) AnsiConsole.MarkupLine($"[grey]Not counted, as they did not end done: {string.Join(", ", not)}.[/]");
    }

    private static int Show(IReadOnlyList<string> args)
    {
        var store = new RunStore();
        var run = Find(store, args.FirstOrDefault());

        AnsiConsole.MarkupLine($"[bold]{Markup.Escape(run.Id)}[/]  {Views.Status(run)}");
        AnsiConsole.MarkupLine($"[grey]{Markup.Escape(run.Task.ReplaceLineEndings(" "))}[/]");
        AnsiConsole.MarkupLine($"[grey]branch {Markup.Escape(run.Branch)}, files in {Markup.Escape(store.RunDir(run.Id))}[/]");
        if (run.Attachments.Count > 0)
        {
            var images = run.Attachments.Count == 1 ? "1 image" : $"{run.Attachments.Count} images";
            AnsiConsole.MarkupLine(
                $"[grey]{images} with the task, in {Markup.Escape(store.AttachmentsDir(run.Id))}:[/] {Markup.Escape(string.Join(", ", run.Attachments))}");
        }

        if (run.Error is not null) AnsiConsole.MarkupLine($"[red]{Markup.Escape(run.Error)}[/]");
        AnsiConsole.WriteLine();

        foreach (var stage in run.Stages.Where(s => s.Round > 0))
        {
            var rounds = stage.Round > 1 ? $", {stage.Round} rounds" : "";
            AnsiConsole.MarkupLine(
                $"  {Views.Label(stage.Id),-15}[grey]{stage.Status.ToString().ToLowerInvariant()}  {Views.Duration(stage.Seconds)}{rounds}[/]");
        }

        AnsiConsole.WriteLine();
        Views.Journal(store.ReadJournal(run.Id));

        // The pictures the agents looked at, where they lie, to open them.
        if (Pictures.Read(store, run.Id).Kept is { Count: > 0 } pictures)
        {
            AnsiConsole.MarkupLine("[bold]Pictures the agents looked at[/]");
            foreach (var picture in pictures)
                AnsiConsole.MarkupLine($"  {Markup.Escape(picture.Path)}\n  [grey]{Markup.Escape(picture.Caption)}[/]");
            AnsiConsole.WriteLine();
        }

        var body = store.FilePath(run.Id, "pr.md");
        if (run.PrTitle is not null && File.Exists(body))
        {
            AnsiConsole.Write(Views.PullRequest(run.PrTitle, File.ReadAllText(body)));
            if (run.PrUrl is not null) AnsiConsole.MarkupLine(Markup.Escape(run.PrUrl));
        }

        return 0;
    }

    private static async Task<int> PublishAsync(IReadOnlyList<string> args)
    {
        var store = new RunStore();
        var run = Find(store, args.FirstOrDefault());
        if (run.PrUrl is not null) return Print($"This run already has a {PullRequests.Noun(run.PrUrl)}: {run.PrUrl}");

        var body = store.FilePath(run.Id, "pr.md");
        if (run.PrTitle is null || !File.Exists(body)) return Print("This run did not get as far as a pull request text.", 1);

        AnsiConsole.Write(Views.PullRequest(run.PrTitle, File.ReadAllText(body)));
        if (!AnsiConsole.Confirm($"Push {run.Branch} and open this pull request?", defaultValue: false)) return 1;

        var config = CidConfig.Load(store, run.RepoPath);
        var (url, told) = await Publisher.PublishLaterAsync(store, config, run, line => AnsiConsole.MarkupLine($"[grey]{Markup.Escape(line)}[/]"), default, forges: Forges);
        AnsiConsole.MarkupLine($"[green]Done.[/] {Markup.Escape(url)}");
        Views.QueueTold(told);
        return 0;
    }

    private static async Task<int> CleanAsync(IReadOnlyList<string> args)
    {
        var store = new RunStore();
        // An interrupted run is left alone as one at work is: its worktree may hold what an agent had not handed back yet.
        var runs = args is ["--all"]
            ? store.List().Where(r => r.Status is not (RunStatus.Running or RunStatus.Waiting or RunStatus.Interrupted)).ToList()
            : [Find(store, args.FirstOrDefault())];
        var removed = 0;
        foreach (var run in runs)
        {
            if (!await Worktrees.RemoveAsync(run, default)) continue;
            removed++;
            AnsiConsole.MarkupLine($"[grey]removed the worktree of[/] {Markup.Escape(run.Id)} [grey](branch {Markup.Escape(run.Branch)} stays)[/]");
        }

        if (removed == 0) AnsiConsole.MarkupLine("[grey]No worktree to remove.[/]");
        return 0;
    }

    private static RunState Find(RunStore store, string? name)
    {
        var runs = store.List();
        if (name is not null)
        {
            return runs.FirstOrDefault(r => r.Id == name)
                ?? runs.FirstOrDefault(r => r.Id.Contains(name, StringComparison.OrdinalIgnoreCase))
                ?? throw new PipelineException($"There is no run '{name}'. See 'cid runs'.");
        }

        var here = TryRoot();
        return runs.FirstOrDefault(r => here is not null && RunStats.SamePath(r.RepoPath, here))
            ?? runs.FirstOrDefault()
            ?? throw new PipelineException("No runs yet.");
    }

    private static string? TryRoot()
    {
        try
        {
            return new Git(Directory.GetCurrentDirectory()).LineAsync(default, "rev-parse", "--show-toplevel").GetAwaiter().GetResult();
        }
        catch (PipelineException)
        {
            return null;
        }
    }

    private static string Version() =>
        typeof(Commands).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    private static int Print(string text, int code = 0)
    {
        Console.WriteLine(text);
        return code;
    }
}
