using ConsiderItDone.Cli;
using ConsiderItDone.Core;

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
}

/// <summary>The commands run apart from the other tests: they set CID_HOME for the whole process.</summary>
[CollectionDefinition(nameof(CommandsTests), DisableParallelization = true)]
public sealed class CommandsCollection;
