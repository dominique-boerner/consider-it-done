using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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
    public async Task Update_all_asks_glab_about_a_repository_on_a_GitLab_of_ones_own_and_says_why_where_it_cannot_tell_the_project()
    {
        const string url = "https://gitlab.example.com/team/repo/-/merge_requests/1";
        CidConfig.SetForUser(_store, "gitlab_hosts", new JsonArray("gitlab.example.com"));
        var git = new Git(_repo);
        await git.RunAsync(_ct, "remote", "add", "origin", "https://gitlab.example.com/team/repo.git");
        var run = await Pipeline.CreateRunAsync(_store, CidConfig.Load(_store, _repo), _repo, "Add a greeting", _ct);
        run.Status = RunStatus.Done;
        run.PrUrl = url;
        _store.Save(run);
        var (gh, glab) = (new List<string>(), new List<string>());
        var (console, output, directory) = (AnsiConsole.Console, Console.Out, Directory.GetCurrentDirectory());
        var said = new StringWriter();
        var saidUnknown = new StringWriter();
        AnsiConsole.Console = new Answering(said, "");
        Console.SetOut(said);
        Directory.SetCurrentDirectory(_repo);
        Commands.Forges = new Forges(
            (args, _, _) =>
            {
                gh.Add(string.Join(' ', args));
                return Task.FromResult(new ProcResult(1, "", "not a repository on GitHub"));
            },
            (args, _, _) =>
            {
                glab.Add(string.Join(' ', args));
                return Task.FromResult(new ProcResult(0, $$"""[{"web_url":"{{url}}","has_conflicts":false,"detailed_merge_status":"mergeable"}]""", ""));
            });
        int code, unknown;
        try
        {
            code = await Commands.RunAsync(["update", "--all"]);

            // Set to GitLab, with a remote that is a folder: no project to ask about.
            File.WriteAllText(Path.Combine(_repo, ".cid.json"), """{"forge":"gitlab"}""");
            await git.RunAsync(_ct, "remote", "set-url", "origin", Path.Combine(_root, "elsewhere.git"));
            AnsiConsole.Console = new Answering(saidUnknown, "");
            Console.SetOut(saidUnknown);
            unknown = await Commands.RunAsync(["update", "--all"]);
        }
        finally
        {
            Commands.Forges = Forges.Installed;
            Directory.SetCurrentDirectory(directory);
            Console.SetOut(output);
            AnsiConsole.Console = console;
        }

        // glab is asked once, for the project of the remote on its host, and gh not at all.
        Assert.Equal(0, code);
        Assert.Contains("No merge request of a run here has conflicts.", said.ToString());
        Assert.Equal(["api projects/team%2Frepo/merge_requests?state=opened&per_page=100&with_merge_status_recheck=true --hostname gitlab.example.com"], glab);
        Assert.Empty(gh);

        // The reason is said, and no tool is blamed that was never asked.
        Assert.NotEqual(0, unknown);
        Assert.Contains("origin has no address on a server", saidUnknown.ToString());
        Assert.DoesNotContain("could not say", saidUnknown.ToString());
        Assert.Single(glab);
        Assert.Empty(gh);
    }

    [Fact]
    public async Task Without_a_queue_nothing_is_taken_and_it_is_said_where_to_name_one()
    {
        var said = new StringWriter();
        var console = Console.Out;
        Console.SetOut(said);
        int take, list, remove;
        try
        {
            take = await Commands.RunAsync(["take"]);
            list = await Commands.RunAsync(["queue"]);
            remove = await Commands.RunAsync(["queue", "remove", "SHOP-1"]);
        }
        finally
        {
            Console.SetOut(console);
        }

        Assert.Equal((2, 2, 2), (take, list, remove));
        Assert.Equal(3, said.ToString().Split("No queue is set.").Length - 1);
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

        // The queue was only asked what is assigned to its developer and what is open: nothing was taken, and no run began.
        Assert.Equal(["GET /tasks?status=assigned&mine=true", "GET /tasks?status=open"], queue.Told.Distinct());
        Assert.Empty(_store.List());
    }

    [Fact]
    public async Task Take_without_a_name_offers_what_its_developer_assigned_to_themselves_before_what_is_open()
    {
        await new Git(_repo).RunAsync(_ct, "remote", "add", "origin", "https://github.com/team/shop.git");
        var now = DateTimeOffset.UtcNow;
        using var queue = new ListedQueue(
            new QueueTask { Id = "t1", Repository = "https://github.com/team/shop.git", Key = "SHOP-1", Title = "Add a dark theme", CreatedAt = now.AddDays(-1) },
            new QueueTask { Id = "t2", Repository = "https://github.com/team/shop.git", Key = "SHOP-2", Title = "Pay by invoice", CreatedAt = now, Status = QueueTaskStatus.Assigned, TakenBy = "Alex Example", Person = "alex" },
            new QueueTask { Id = "t3", Repository = "https://github.com/team/elsewhere.git", Key = "WEB-1", Title = "Not for here", CreatedAt = now.AddDays(-2), Status = QueueTaskStatus.Assigned, Person = "alex" });
        CidConfig.SetForUser(_store, CidConfig.QueueUrlKey, queue.Address);
        CidConfig.SetForUser(_store, CidConfig.QueueTokenKey, "s3cret");

        // Taken in the browser, so first here, although an older one for this repository is open.
        var (code, offered) = await AtTheConsoleAsync(["take"], "n");

        Assert.Equal(1, code);
        Assert.Contains("# SHOP-2: Pay by invoice", offered);
        Assert.DoesNotContain("Add a dark theme", offered);
        Assert.Empty(_store.List());
    }

    [Fact]
    public async Task A_task_is_removed_from_the_queue_by_its_key_and_one_someone_has_only_after_asking()
    {
        await new Git(_repo).RunAsync(_ct, "remote", "add", "origin", "https://github.com/team/shop.git");
        var now = DateTimeOffset.UtcNow;
        using var queue = new ListedQueue(
            new QueueTask { Id = "t4", Repository = "https://github.com/team/shop.git", Key = "SHOP-1", Title = "Done before the issue was opened again", Status = QueueTaskStatus.Done, CreatedAt = now.AddDays(-4) },
            new QueueTask { Id = "t0", Repository = "https://github.com/team/web.git", Key = "SHOP-1", Title = "Of another repository", CreatedAt = now.AddDays(-3) },
            new QueueTask { Id = "t1", Repository = "git@github.com:team/shop.git", Key = "SHOP-1", Title = "Sent by mistake", CreatedAt = now.AddDays(-2) },
            new QueueTask { Id = "t2", Repository = "https://github.com/team/shop.git", Key = "SHOP-2", Title = "Export", Status = QueueTaskStatus.Done, CreatedAt = now.AddDays(-1) },
            new QueueTask { Id = "t3", Repository = "https://github.com/team/shop.git", Key = "SHOP-3", Title = "Pay by invoice", Status = QueueTaskStatus.Taken, TakenBy = "Kim", CreatedAt = now });
        CidConfig.SetForUser(_store, CidConfig.QueueUrlKey, queue.Address);
        CidConfig.SetForUser(_store, CidConfig.QueueTokenKey, "s3cret");

        // A name that is no task, or a part of an id that several tasks have, takes nothing out.
        var (unknown, saidUnknown) = await AtTheConsoleAsync(["queue", "remove", "SHOP-9"], "");
        var (several, saidSeveral) = await AtTheConsoleAsync(["queue", "remove", "t"], "");
        Assert.Equal((1, 1), (unknown, several));
        Assert.Contains("No task 'SHOP-9' in the queue. 'cid queue' lists what there is.", saidUnknown);
        Assert.Contains("t names several tasks; name one by its id.", saidSeveral);
        Assert.DoesNotContain(queue.Told, told => told.StartsWith("DELETE", StringComparison.Ordinal));

        // Open, sent by mistake: by its key, in this repository, without a question. Of the key, it is
        // the task still in work that is meant, not the one done before its issue was opened again.
        var (open, saidOpen) = await AtTheConsoleAsync(["queue", "remove", "shop-1"], "");
        Assert.Equal(0, open);
        Assert.Contains("Removed SHOP-1 from the queue.", saidOpen);
        Assert.DoesNotContain("?", saidOpen);
        Assert.Equal(["DELETE /tasks/t1"], queue.Told.Where(told => told.StartsWith("DELETE", StringComparison.Ordinal)));

        // A part of an id that several tasks have names none of them, even where only one of this repository is in work.
        var (part, saidPart) = await AtTheConsoleAsync(["queue", "remove", "t"], "");
        Assert.Equal(1, part);
        Assert.Contains("t names several tasks; name one by its id.", saidPart);
        Assert.DoesNotContain("Remove it anyway?", saidPart);

        // Taken by Kim: asked first, and no is no.
        var (kept, saidKept) = await AtTheConsoleAsync(["queue", "remove", "SHOP-3"], "n");
        Assert.Equal(1, kept);
        Assert.Contains("Kim has SHOP-3; a run of theirs may be working on it.", saidKept);
        Assert.Contains("Remove it anyway?", saidKept);
        Assert.DoesNotContain(queue.Told, told => told.StartsWith("DELETE /tasks/t3", StringComparison.Ordinal));

        // Where nobody can be asked, it stays as well.
        var (console, output, directory) = (AnsiConsole.Console, Console.Out, Directory.GetCurrentDirectory());
        var saidUnasked = new StringWriter();
        AnsiConsole.Console = new Answering(saidUnasked, "");
        Console.SetOut(saidUnasked);
        Directory.SetCurrentDirectory(_repo);
        Commands.Answering = false;
        int unasked;
        try
        {
            unasked = await Commands.RunAsync(["queue", "remove", "SHOP-3"]);
        }
        finally
        {
            Commands.Answering = null;
            Directory.SetCurrentDirectory(directory);
            Console.SetOut(output);
            AnsiConsole.Console = console;
        }

        Assert.Equal(2, unasked);
        Assert.Contains("only removed after asking", saidUnasked.ToString());
        Assert.DoesNotContain(queue.Told, told => told.StartsWith("DELETE /tasks/t3", StringComparison.Ordinal));

        // Yes: taken out by force, and the done one by its id.
        var (forced, saidForced) = await AtTheConsoleAsync(["queue", "remove", "SHOP-3"], "y");
        var (done, saidDone) = await AtTheConsoleAsync(["queue", "remove", "t2"], "");
        Assert.Equal((0, 0), (forced, done));
        Assert.Contains("Removed SHOP-3 from the queue.", saidForced);
        Assert.Contains("Removed SHOP-2 from the queue.", saidDone);
        Assert.Equal(
            ["DELETE /tasks/t1", "DELETE /tasks/t3?force=true", "DELETE /tasks/t2"],
            queue.Told.Where(told => told.StartsWith("DELETE", StringComparison.Ordinal)));

        // What is left of SHOP-1: the one done here before, and then the one of the other repository.
        var (_, saidDoneBefore) = await AtTheConsoleAsync(["queue", "remove", "SHOP-1"], "");
        var (_, saidLeft) = await AtTheConsoleAsync(["queue", "remove", "SHOP-1"], "");
        Assert.Contains("Removed SHOP-1 from the queue.", saidDoneBefore);
        Assert.Contains("Removed SHOP-1 from the queue.", saidLeft);
        Assert.Equal(["DELETE /tasks/t4", "DELETE /tasks/t0"], queue.Told.Where(told => told.StartsWith("DELETE", StringComparison.Ordinal)).TakeLast(2));
    }

    [Fact]
    public async Task Queue_remove_without_one_name_removes_nothing_and_starts_no_run()
    {
        await new Git(_repo).RunAsync(_ct, "remote", "add", "origin", "https://github.com/team/shop.git");
        using var queue = new ListedQueue(
            new QueueTask { Id = "t1", Repository = "https://github.com/team/shop.git", Key = "SHOP-1", Title = "The only one in work here", CreatedAt = DateTimeOffset.UtcNow });
        CidConfig.SetForUser(_store, CidConfig.QueueUrlKey, queue.Address);
        CidConfig.SetForUser(_store, CidConfig.QueueTokenKey, "s3cret");

        // No name, an empty one, as from an empty variable, more than one, or a flag the command does not have.
        string[][] lines = [["queue", "remove"], ["queue", "remove", ""], ["queue", "remove", "  "], ["queue", "remove", "SHOP-1", "--force"], ["queue", "remove", "SHOP-1", "SHOP-2"]];
        foreach (var line in lines)
        {
            var (code, said) = await AtTheConsoleAsync(line, "");
            Assert.Equal(2, code);
            Assert.Contains("Name one task: cid queue remove <key|id>.", said);
        }

        // The queue was not even asked, and none of these words became the task of a run.
        Assert.Empty(queue.Told);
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

    [Fact]
    public void The_plan_at_the_terminal_has_the_decisions_and_shows_the_notes_for_the_implementer_only_on_request()
    {
        var analysis = new AnalysisResult
        {
            Understanding = "A greeting file.",
            Decisions = ["One file, not a line in README.md"],
            Plan = ["Write greeting.txt"],
            Acceptance = ["When the run is done, then greeting.txt says hello"],
            Threats = [new Threat { Asset = "the machine", Entry = "the greeting", Attack = "A greeting that runs a command", Protection = "written as data", Test = "a hostile greeting runs nothing" }],
            Accessibility = ["1.4.3 Contrast: the greeting keeps 4.5:1"],
            HotPaths = ["Listing the greetings, on every request"],
            Notes = ["Use File.WriteAllText in the root", "No test: the file is data"],
            Files = ["README.md: says where such files go"],
        };
        var said = new StringWriter();
        var console = AnsiConsole.Console;
        AnsiConsole.Console = new Answering(said, "", ansi: true).Pressing(ConsoleKey.DownArrow, ConsoleKey.DownArrow, ConsoleKey.Enter, ConsoleKey.Enter);
        PlanDecision decision;
        try
        {
            decision = Tui.ChoosePlan(analysis);
        }
        finally
        {
            AnsiConsole.Console = console;
        }

        // The plan says what was decided and that there are details; the details come once asked for, and then the plan is approved.
        var text = said.ToString();
        var asked = text.IndexOf("Show the details for the implementer (2 notes)", StringComparison.Ordinal);
        var shown = text.IndexOf("Use File.WriteAllText in the root", StringComparison.Ordinal);
        Assert.True(text.IndexOf("Decisions", StringComparison.Ordinal) is >= 0 and var decisions && decisions < text.IndexOf("Write greeting.txt", StringComparison.Ordinal), text);
        Assert.Contains("One file, not a line in README.md", text);
        Assert.True(text.IndexOf("Acceptance criteria", StringComparison.Ordinal) is var acceptance && acceptance > text.IndexOf("Write greeting.txt", StringComparison.Ordinal), text);
        Assert.Contains("A1. When the run is done, then greeting.txt says hello", text);
        Assert.True(text.IndexOf("Threats", StringComparison.Ordinal) is var threats && threats > text.IndexOf("A1. When", StringComparison.Ordinal), text);
        Assert.Contains("T1. A greeting that runs a command, through the greeting,", text);
        Assert.True(text.IndexOf("Accessibility", StringComparison.Ordinal) is var accessibility && accessibility > threats, text);
        Assert.Contains("W1. 1.4.3 Contrast: the greeting keeps 4.5:1", text);
        Assert.Contains("Hot paths", text);
        Assert.Contains("H1. Listing the greetings, on every request", text);
        Assert.Contains("Details for the implementer: 2 notes, shown on request.", text);
        Assert.True(asked >= 0 && shown > asked, text);
        Assert.Contains("README.md: says where such files go", text[shown..]);
        Assert.Equal(PlanChoice.Approve, decision.Choice);

        // Without notes, as in the analysis of an older run, there is nothing more to show.
        said.GetStringBuilder().Clear();
        AnsiConsole.Console = new Answering(said, "", ansi: true).Pressing(ConsoleKey.Enter);
        try
        {
            Assert.Equal(PlanChoice.Approve, Tui.ChoosePlan(new AnalysisResult { Understanding = "A greeting file.", Plan = ["Write greeting.txt"] }).Choice);
        }
        finally
        {
            AnsiConsole.Console = console;
        }

        Assert.DoesNotContain("details for the implementer", said.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Decisions", said.ToString());
    }

    [Fact]
    public async Task Stats_says_how_many_runs_of_this_repository_needed_no_correction_and_how_it_went_week_by_week()
    {
        var root = Path.GetFullPath(await new Git(_repo).LineAsync(_ct, "rev-parse", "--show-toplevel"));
        var now = DateTimeOffset.Now;
        var clean = Ended(root, "Add a greeting", now.AddDays(-1));

        // How it got there: a change to the plan, a review round, mutation testing an agent estimated, and the steps left for a person.
        _store.AppendJournal(clean.Id, new JournalEntry { Time = now, Stage = StageId.Analysis, Kind = JournalKind.Human, Text = "Asked for a change to the plan: Smaller steps." });
        _store.AppendJournal(clean.Id, new JournalEntry
        {
            Time = now,
            Stage = StageId.Mutation,
            Kind = JournalKind.Note,
            Text = "Mutation testing (estimated by an agent that read the tests; nothing was run): 3 faults tried, 2 noticed by the tests, 1 not noticed.",
        });
        _store.Write(clean.Id, "review-1.json", JsonSerializer.Serialize(
            new ReviewResult { Findings = [new Finding { Severity = "blocking" }, new Finding { Severity = "minor" }, new Finding { Severity = "minor" }] }, Json.Indented));
        _store.Write(clean.Id, "mutation.json", JsonSerializer.Serialize(
            new[] { MutantOutcome.Killed, MutantOutcome.Killed, MutantOutcome.Survived }.Select(outcome => new Mutant { Outcome = outcome }).ToList(), Json.Indented));
        var runJson = JsonNode.Parse(File.ReadAllText(_store.FilePath(clean.Id, "run.json")))!.AsObject();
        runJson["retest_steps"] = 2;
        File.WriteAllText(_store.FilePath(clean.Id, "run.json"), runJson.ToJsonString(Json.Indented));

        // Corrected after its end, and asked for something more: only the first counts against it.
        var corrected = Ended(root, "Add a farewell", now.AddDays(-9), "Kept the result local; nothing was pushed.");
        _store.AppendJournal(corrected.Id, new JournalEntry { Time = now, Stage = StageId.Implementation, Kind = JournalKind.Correction, Text = "It says helo.", Ref = "U1" });
        _store.AppendJournal(corrected.Id, new JournalEntry { Time = now, Stage = StageId.Implementation, Kind = JournalKind.Wish, Text = "Also say goodbye.", Ref = "U2" });
        var old = Ended(root, "Add a welcome", now.AddDays(-2), "Pushed and opened https://example.invalid/pull/8.");
        _store.AppendJournal(old.Id, new JournalEntry { Time = now, Stage = StageId.Implementation, Kind = JournalKind.Fixed, Text = "Trimmed it.", Ref = "U1" });
        var failed = Ended(root, "Add a footer", now.AddDays(-1));
        failed.Status = RunStatus.Failed;
        _store.Save(failed);

        // Corrected as well, in another repository: not one of these.
        var elsewhere = Ended(Path.Combine(_root, "elsewhere"), "Add a header", now.AddDays(-1));
        _store.AppendJournal(elsewhere.Id, new JournalEntry { Time = now, Stage = StageId.Implementation, Kind = JournalKind.Correction, Text = "Wrong.", Ref = "U1" });

        var (code, said) = await AtTheConsoleAsync(["stats"], "", width: 200);

        Assert.Equal(0, code);
        Assert.Contains(_store.RunsDir, said);
        Assert.Contains("1 of 2 runs needed no correction in the last 30 days: 50%.", said);
        Assert.Contains("1 run is left out: what was written to it after its end was not told apart", said);
        Assert.Contains("Not counted, as they did not end done: 1 failed.", said);

        // A row for each week with runs, and one for the 30 days, each with a second line below it.
        var lines = said.Split('\n').Select(line => line.TrimEnd('\r')).ToList();
        foreach (var run in new[] { clean, corrected, old })
            Assert.Contains(lines, line => line.StartsWith($"│ {Week(run)} ", StringComparison.Ordinal));
        Assert.Equal(["Week", "Runs", "No correction", "Corrections", "Plan changes", "Review rounds", "Findings blocking / minor", "Faults noticed", "Retest steps"], Row(lines, "Week"));

        // The 30 days: three runs, one of the two counted without a correction, one wish beside the correction,
        // the figures of the run that has them, the faults an agent only estimated, and the steps of the one run that says.
        var total = lines.FindIndex(line => line.StartsWith("│ 30 days ", StringComparison.Ordinal));
        Assert.Equal(["30 days", "3", "1 of 2", "1", "1", "3", "1 / 2", "2 of 3", "2"], Row(lines, "30 days"));
        Assert.Equal(["", "", "50%", "1 wish", "", "", "", "3 estimated", "in 1 of 3 runs"], Cells(lines[total + 1]));

        // The week of the corrected run alone: no faults were tried, and no step is known; that is not none.
        Assert.Equal([Week(corrected), "1", "0 of 1", "1", "0", "1", "0 / 0", "–", "–"], Row(lines, Week(corrected)));

        // The run that was corrected is named, for cid show, and the one of the other repository is not.
        Assert.Contains("Corrected after their end:", said);
        Assert.Contains(corrected.Id, said);
        Assert.DoesNotContain(elsewhere.Id, said);
        Assert.DoesNotContain(clean.Id, said);
    }

    /// <summary>The row of the week a run was started in, as the table of cid stats names it.</summary>
    private static string Week(RunState run) => RunStats.Monday(run.CreatedAt).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The cells of the line of a table that begins with the label given.</summary>
    private static string[] Row(List<string> lines, string label) =>
        Cells(Assert.Single(lines, line => line.StartsWith($"│ {label} ", StringComparison.Ordinal)));

    private static string[] Cells(string line) => line.Split('│').Select(cell => cell.Trim()).ToArray()[1..^1];

    /// <summary>A run that ended done, as the pipeline leaves it on disk, with what its journal says at the end.</summary>
    private RunState Ended(string repository, string task, DateTimeOffset created, string? end = null)
    {
        var run = new RunState
        {
            Id = $"{created:yyyyMMdd-HHmmss}-{Pipeline.Slug(task)}",
            Task = task,
            RepoPath = repository,
            Status = RunStatus.Done,
            CreatedAt = created,
            Stages = Enum.GetValues<StageId>().Select(id => new StageState { Id = id, Status = StageStatus.Done, Round = 1 }).ToList(),
        };
        _store.Save(run);
        if (end is not null)
            _store.AppendJournal(run.Id, new JournalEntry { Time = created, Stage = StageId.Publish, Kind = JournalKind.Human, Text = end });
        return run;
    }

    [Fact]
    public async Task Show_and_runs_say_that_a_run_waits_for_the_usage_limit_and_when_it_goes_on()
    {
        var now = DateTimeOffset.Now;
        var pause = new LimitPause("session", now, now.AddHours(2));
        var at = Texts.At(pause.GoesOnAt, now);

        // At work in this process, it waits; its program ended, it waits on once taken up.
        var waiting = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a greeting", _ct);
        waiting.Status = RunStatus.Running;
        waiting.OwnerPid = Environment.ProcessId;
        waiting.Limit = pause;
        _store.Save(waiting);
        var interrupted = await Pipeline.CreateRunAsync(_store, new CidConfig(), _repo, "Add a farewell", _ct);
        interrupted.Status = RunStatus.Interrupted;
        interrupted.Limit = pause;
        _store.Save(interrupted);

        var (code, said) = await AtTheConsoleAsync(["show", waiting.Id], "", width: 200);
        Assert.Equal(0, code);
        Assert.Contains($"waiting for the usage limit · goes on at {at}", said);
        (code, said) = await AtTheConsoleAsync(["show", interrupted.Id], "", width: 200);
        Assert.Equal(0, code);
        Assert.Contains($"interrupted · waits for the usage limit until {at}, once taken up", said);
        (code, said) = await AtTheConsoleAsync(["runs"], "", width: 240);
        Assert.Equal(0, code);
        Assert.Contains("waiting for the usage limit", said);
        Assert.Contains("waits for the usage limit until", said);
    }

    /// <summary>A command of cid in the repository, with someone at the console who answers what it asks; what it said.</summary>
    /// <param name="width">How wide the console is; that of a console that is no terminal where none is given.</param>
    private async Task<(int Code, string Said)> AtTheConsoleAsync(string[] args, string answer, int? width = null)
    {
        var said = new StringWriter();
        var (console, output, directory) = (AnsiConsole.Console, Console.Out, Directory.GetCurrentDirectory());
        var answering = new Answering(said, answer);
        if (width is { } columns) answering.Profile.Width = columns;
        AnsiConsole.Console = answering;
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
    /// <param name="ansi">Whether it can move the cursor, as Spectre.Console needs for a list to choose from.</param>
    private sealed class Answering(TextWriter writer, string answer, bool ansi = false) : IAnsiConsole, IAnsiConsoleInput
    {
        private readonly IAnsiConsole _inner = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = ansi ? AnsiSupport.Yes : AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Interactive = InteractionSupport.Yes,
            Out = new AnsiConsoleOutput(writer),
            // On a CI server, such as GitHub Actions, Spectre.Console turns ANSI on by itself otherwise.
            Enrichment = new ProfileEnrichment { UseDefaultEnrichers = false },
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

        /// <summary>Has it press these keys instead of typing its answer, as in a list to choose from.</summary>
        public Answering Pressing(params ConsoleKey[] keys)
        {
            _keys.Clear();
            foreach (var key in keys) _keys.Enqueue(new ConsoleKeyInfo(key == ConsoleKey.Enter ? '\r' : '\0', key, false, false, false));
            return this;
        }

        public ConsoleKeyInfo? ReadKey(bool intercept) =>
            _keys.TryDequeue(out var key) ? key : throw new InvalidOperationException("Asked more than the test answers.");

        public Task<ConsoleKeyInfo?> ReadKeyAsync(bool intercept, CancellationToken cancellationToken) => Task.FromResult(ReadKey(intercept));
    }

    /// <summary>
    /// A queue at an address on this machine that lists the tasks it holds and removes them as the
    /// queue does, and notes what it was asked.
    /// </summary>
    private sealed class ListedQueue : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly List<QueueTask> _tasks;

        public ListedQueue(params QueueTask[] tasks)
        {
            _tasks = [.. tasks];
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
                var (status, answer) = Answer(context.Request);
                context.Response.StatusCode = status;
                var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(answer, Json.Line));
                context.Response.ContentType = "application/json";
                await context.Response.OutputStream.WriteAsync(body);
                context.Response.Close();
            }
        }

        private (int Status, object Body) Answer(HttpListenerRequest request)
        {
            if (request.Headers["Authorization"] != "Bearer s3cret") return (401, new { Error = "No token." });
            var path = request.Url!.AbsolutePath;
            lock (_tasks)
            {
                // As the queue: with a status, only those.
                if (request is { HttpMethod: "GET" } && path == "/tasks")
                    return (200, _tasks.Where(task => request.QueryString["status"] is not { } only || task.Status.ToString().Equals(only, StringComparison.OrdinalIgnoreCase)).ToList());
                if (request is not { HttpMethod: "DELETE" } || !path.StartsWith("/tasks/", StringComparison.Ordinal)) return (405, new { });

                // Taken out for good: an open or a done one, a taken one only by force.
                var id = Uri.UnescapeDataString(path["/tasks/".Length..]);
                if (_tasks.FirstOrDefault(task => task.Id == id) is not { } found) return (404, new { Error = $"There is no task {id}." });
                if (found.Status == QueueTaskStatus.Taken && request.QueryString["force"] != "true") return (409, found);
                _tasks.Remove(found);
                return (200, found);
            }
        }

        public void Dispose() => _listener.Close();
    }
}

/// <summary>The commands run apart from the other tests: they set CID_HOME for the whole process.</summary>
[CollectionDefinition(nameof(CommandsTests), DisableParallelization = true)]
public sealed class CommandsCollection;
