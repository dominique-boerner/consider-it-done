using System.Reflection;
using ConsiderItDone.Core;
using Spectre.Console;

namespace ConsiderItDone.Cli;

public static class Commands
{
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
        if (!AnsiConsole.Profile.Capabilities.Interactive || Console.IsInputRedirected)
            return Print("cid needs a terminal: it asks you questions on the way.", 2);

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

        var from = await ChooseStartAsync(root, config, begin);
        if (from is null) return 1;

        if (from.Ref == "HEAD" && await git.IsDirtyAsync(default))
        {
            AnsiConsole.MarkupLine(
                "[yellow]There are uncommitted changes here.[/] The run starts from the last commit and will not see them.");
            if (!AnsiConsole.Confirm("Start anyway?")) return 1;
        }

        var state = await Pipeline.CreateRunAsync(store, config, directory, task, default, from, images);
        var tui = new Tui();
        var pipeline = new Pipeline(store, config, new ClaudeCodeRunner(config), tui, state);
        return await tui.RunAsync(pipeline, state, pipeline.RunAsync);
    }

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
        var pipeline = new Pipeline(store, config, new ClaudeCodeRunner(config), tui, run);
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
            var mine = store.List().Where(run => run is { Status: RunStatus.Done, PrUrl: not null } && SamePath(run.RepoPath, root)).ToList();
            if (mine.Count == 0) return Print("No run here has a pull request open.");

            var open = await AnsiConsole.Status().StartAsync("Asking GitHub how the pull requests stand…", _ => PullRequests.OpenAsync(root, default));
            if (open is null) return Print("gh could not say how the pull requests stand. Name a run to bring it up to date anyway.", 1);
            runs = mine.Where(run => open.TryGetValue(run.PrUrl!, out var mergeable) && mergeable == Mergeable.Conflicting).ToList();
            if (runs.Count == 0) return Print("No pull request of a run here has conflicts.");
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
            await Pipeline.CheckUpdateAsync(run, default);
            if (!AnsiConsole.Profile.Capabilities.Interactive || Console.IsInputRedirected)
                return Print("cid needs a terminal: the implementer may ask you on the way.", 2);

            var config = CidConfig.Load(store, run.RepoPath);
            var tui = new Tui();
            var pipeline = new Pipeline(store, config, new ClaudeCodeRunner(config), tui, run);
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
                run.IsInterrupted() ? "[bold yellow]interrupted[/]" : Views.Status(run),
                Markup.Escape(Path.GetFileName(run.RepoPath)),
                Markup.Escape(task.Length > 60 ? task[..59] + "…" : task));
        }

        AnsiConsole.Write(table);
        return 0;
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
        if (run.PrUrl is not null) return Print($"This run already has a pull request: {run.PrUrl}");

        var body = store.FilePath(run.Id, "pr.md");
        if (run.PrTitle is null || !File.Exists(body)) return Print("This run did not get as far as a pull request text.", 1);

        AnsiConsole.Write(Views.PullRequest(run.PrTitle, File.ReadAllText(body)));
        if (!AnsiConsole.Confirm($"Push {run.Branch} and open this pull request?", defaultValue: false)) return 1;

        var config = CidConfig.Load(store, run.RepoPath);
        var url = await Publisher.PublishLaterAsync(store, config, run, line => AnsiConsole.MarkupLine($"[grey]{Markup.Escape(line)}[/]"), default);
        AnsiConsole.MarkupLine($"[green]Done.[/] {Markup.Escape(url)}");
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
        return runs.FirstOrDefault(r => here is not null && SamePath(r.RepoPath, here))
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

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\', '/'), Path.GetFullPath(b).TrimEnd('\\', '/'),
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string Version() =>
        typeof(Commands).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "0.0.0";

    private static int Print(string text, int code = 0)
    {
        Console.WriteLine(text);
        return code;
    }
}
