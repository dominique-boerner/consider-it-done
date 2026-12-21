using ConsiderItDone.Core;

namespace ConsiderItDone.Tests;

/// <summary>
/// What a run changed, read from git for the page of the run: against the commit it started from,
/// with what is not committed and what git does not know yet, and small enough for one message.
/// </summary>
public sealed class DiffsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cid-tests", Guid.NewGuid().ToString("N")[..8]);
    private readonly CancellationToken _ct = CancellationToken.None;

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string Lines(int count, string word = "line") => string.Concat(Enumerable.Range(1, count).Select(number => $"{word} {number}\n"));

    private void Write(string name, string text)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    /// <summary>A repository with one commit, and a run that started from it and works in it.</summary>
    private async Task<(Git Git, RunState State)> StartedAsync()
    {
        Directory.CreateDirectory(_root);
        var git = new Git(_root);
        await git.RunAsync(_ct, "init", "-q", "-b", "main");
        foreach (var (key, value) in new[] { ("user.email", "test@example.com"), ("user.name", "Test"), ("core.autocrlf", "false"), ("commit.gpgsign", "false") })
            await git.RunAsync(_ct, "config", key, value);
        Write("src/greeting.txt", Lines(30));
        Write("src/old-name.txt", Lines(12, "kept"));
        Write("gone.txt", "bye\n");
        Write("logo.png", "\u0089PNG\0\0one");
        Write(".gitignore", "bin/\n");
        await git.RunAsync(_ct, "add", "-A");
        await git.RunAsync(_ct, "commit", "-q", "-m", "Base");
        var state = new RunState { Id = "run-1", RepoPath = _root, WorktreePath = _root, Branch = "main", BaseCommit = await git.LineAsync(_ct, "rev-parse", "HEAD") };
        return (git, state);
    }

    [Fact]
    public async Task The_diff_of_a_run_holds_what_is_committed_what_is_not_and_what_git_does_not_know_yet()
    {
        var (git, state) = await StartedAsync();
        var nothing = await Diffs.ReadAsync(state, _ct);
        Assert.Equal((0, 0, 0), (nothing!.Files.Count, nothing.Added, nothing.Removed));

        // Committed: a line changed near the top. Not committed: one added at the end, a file renamed, one removed.
        Write("src/greeting.txt", Lines(30).Replace("line 3\n", "line three\n"));
        await git.RunAsync(_ct, "commit", "-q", "-am", "Three");
        Write("src/greeting.txt", Lines(30).Replace("line 3\n", "line three\n") + "<script>alert(1)</script>\n");
        await git.RunAsync(_ct, "mv", "src/old-name.txt", "src/new name.txt");
        File.Delete(Path.Combine(_root, "gone.txt"));
        // Not known to git yet; and one it ignores.
        Write("docs/notes.md", "# Notes\n\nFirst.\n");
        Write("bin/built.dll", "ignored");

        var diff = (await Diffs.ReadAsync(state, _ct))!;

        // In the order of their paths, each with what happened to it and its numbers.
        Assert.Equal(
            ["docs/notes.md:added:3:0", "gone.txt:removed:0:1", "src/greeting.txt:changed:2:1", "src/new name.txt:renamed:0:0"],
            diff.Files.Select(file => $"{file.Path}:{file.Kind}:{file.Added}:{file.Removed}"));
        Assert.Equal((5, 2), (diff.Added, diff.Removed));
        Assert.Equal("src/old-name.txt", diff.Files[3].Before);
        Assert.Empty(diff.Files[3].Hunks);
        Assert.All(diff.Files, file => Assert.Null(file.LeftOut));

        // The lines of a file, in stretches that say where they begin before and after.
        var greeting = diff.Files[2];
        Assert.Equal([(1, 1), (28, 28)], greeting.Hunks.Select(hunk => (hunk.OldStart, hunk.NewStart)));
        Assert.Equal([" line 1", " line 2", "-line 3", "+line three", " line 4", " line 5", " line 6"], greeting.Hunks[0].Lines);
        Assert.Equal("+<script>alert(1)</script>", greeting.Hunks[1].Lines[^1]);

        // A file git does not know: all its lines, as added.
        var notes = diff.Files[0];
        Assert.Equal((0, 1), (notes.Hunks[0].OldStart, notes.Hunks[0].NewStart));
        Assert.Equal(["+# Notes", "+", "+First."], notes.Hunks[0].Lines);
    }

    [Fact]
    public async Task A_large_and_a_binary_file_come_with_their_numbers_and_why_their_lines_are_left_out()
    {
        var (_, state) = await StartedAsync();
        Write("src/greeting.txt", Lines(30) + Lines(Diffs.FileLines + 1, "more"));
        Write("generated.txt", Lines(Diffs.FileLines + 5));
        Write("wide.txt", new string('x', Diffs.FileBytes + 10) + "\n");
        Write("logo.png", "\u0089PNG\0\0two");
        Write("photo.jpg", "\u00ff\u00d8\0\0\0");
        Write("small.txt", "fits\n");

        var diff = (await Diffs.ReadAsync(state, _ct))!;
        DiffFile Of(string path) => Assert.Single(diff.Files, file => file.Path == path);

        // Over the lines a file may have: tracked and not.
        Assert.Equal((Diffs.FileLines + 1, 0, 0, Diffs.TooLarge(Diffs.FileLines + 1)), (Of("src/greeting.txt").Added, Of("src/greeting.txt").Removed, Of("src/greeting.txt").Hunks.Count, Of("src/greeting.txt").LeftOut));
        Assert.Equal((Diffs.FileLines + 5, 0, Diffs.TooLarge(Diffs.FileLines + 5)), (Of("generated.txt").Added, Of("generated.txt").Hunks.Count, Of("generated.txt").LeftOut));
        Assert.Contains("2,001 changed lines", Of("src/greeting.txt").LeftOut);
        // Over the size: one line that is too long.
        Assert.Equal((1, 0, Diffs.TooLarge(1)), (Of("wide.txt").Added, Of("wide.txt").Hunks.Count, Of("wide.txt").LeftOut));
        // Binary: tracked and not.
        Assert.Equal((DiffFile.WasChanged, 0, Diffs.Binary), (Of("logo.png").Kind, Of("logo.png").Hunks.Count, Of("logo.png").LeftOut));
        Assert.Equal((DiffFile.WasAdded, 0, Diffs.Binary), (Of("photo.jpg").Kind, Of("photo.jpg").Hunks.Count, Of("photo.jpg").LeftOut));
        // What fits stays.
        Assert.Equal((null, "+fits"), (Of("small.txt").LeftOut, Of("small.txt").Hunks[0].Lines[0]));
        Assert.Equal(diff.Files.Sum(file => file.Added), diff.Added);

        // And all of them together stay under what one message takes: the files after that say so.
        var many = Enumerable.Range(1, 12).Select(number => new DiffFile
        {
            Path = $"file-{number:00}.txt", Added = 1500,
            Hunks = [new DiffHunk { OldStart = 0, NewStart = 1, Lines = [.. Enumerable.Repeat("+" + new string('y', 120), 1500)] }],
        }).ToList();
        var limited = Diffs.Limited(many);
        var kept = limited.Files.TakeWhile(file => file.LeftOut is null).Count();
        Assert.InRange(kept, 1, 11);
        Assert.All(limited.Files.Skip(kept), file => Assert.Equal((Diffs.TooMuch, 0, 1500), (file.LeftOut, file.Hunks.Count, file.Added)));
        Assert.True(limited.Files.Sum(file => file.Hunks.Sum(hunk => hunk.Lines.Sum(line => line.Length + 1))) <= Diffs.AllBytes);
        Assert.Equal(12 * 1500, limited.Added);
    }

    [Fact]
    public async Task Without_its_worktree_the_diff_is_that_of_the_branch_and_without_either_there_is_none()
    {
        var (git, state) = await StartedAsync();
        await git.RunAsync(_ct, "checkout", "-q", "-b", "cid/greeting");
        Write("src/greeting.txt", Lines(30) + "one more\n");
        await git.RunAsync(_ct, "commit", "-q", "-am", "More");
        await git.RunAsync(_ct, "checkout", "-q", "main");
        Write("not-of-the-run.txt", "in the folder of the repository, not on the branch\n");

        (state.Branch, state.WorktreePath) = ("cid/greeting", Path.Combine(_root, "gone-worktree"));
        var diff = (await Diffs.ReadAsync(state, _ct))!;
        Assert.Equal("src/greeting.txt:changed:1:0", Assert.Single(diff.Files) is var file ? $"{file.Path}:{file.Kind}:{file.Added}:{file.Removed}" : "");

        state.Branch = "cid/never-was";
        Assert.Null(await Diffs.ReadAsync(state, _ct));
        (state.Branch, state.BaseCommit) = ("cid/greeting", "");
        Assert.Null(await Diffs.ReadAsync(state, _ct));
    }

    [Fact]
    public void What_git_prints_is_read_with_quoted_paths_and_lines_that_look_like_heads()
    {
        var files = Diffs.Parse(string.Join('\n',
            "diff --git \"a/tab\\there.txt\" \"b/tab\\there.txt\"",
            "index 1111111..2222222 100644",
            "--- \"a/tab\\there.txt\"",
            "+++ \"b/tab\\there.txt\"",
            "@@ -1,3 +1,3 @@ void Greet()",
            " one",
            "--- not a head",
            "+++ not a head either",
            "\\ No newline at end of file",
            "diff --git a/mode only.sh b/mode only.sh",
            "old mode 100644",
            "new mode 100755",
            ""));

        Assert.Equal(["tab\there.txt", "mode only.sh"], files.Select(file => file.Path));
        var hunk = Assert.Single(files[0].Hunks);
        Assert.Equal((1, 1, "void Greet()"), (hunk.OldStart, hunk.NewStart, hunk.In));
        Assert.Equal([" one", "--- not a head", "+++ not a head either", "\\ No newline at end of file"], hunk.Lines);
        Assert.Equal((1, 1), (files[0].Added, files[0].Removed));
        Assert.Empty(files[1].Hunks);
    }
}
