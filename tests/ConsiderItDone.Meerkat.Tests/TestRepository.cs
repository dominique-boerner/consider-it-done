using ConsiderItDone.Core;

namespace ConsiderItDone.Meerkat.Tests;

/// <summary>
/// The repository every test starts from, made once for all of them: each test gets a copy, as git is a
/// process of its own for every command, and the tests run one after the other. Git leaves out the upkeep
/// it starts after a commit, which none of them needs.
/// </summary>
internal static class TestRepository
{
    private static readonly Lazy<string> Template = new(() =>
    {
        var path = Path.Combine(Path.GetTempPath(), "cid-meerkat-tests", "template-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(path);
        var git = new Git(path);
        git.RunAsync(default, "init", "-q", "-b", "main").Wait();
        git.RunAsync(default, "config", "user.name", "Test").Wait();
        git.RunAsync(default, "config", "user.email", "test@example.invalid").Wait();
        git.RunAsync(default, "config", "commit.gpgsign", "false").Wait();
        git.RunAsync(default, "config", "maintenance.auto", "false").Wait();
        git.RunAsync(default, "config", "gc.auto", "0").Wait();
        File.WriteAllText(Path.Combine(path, "README.md"), "# Test\n");
        git.CommitAllAsync("Initial commit", default).Wait();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Delete(path);
        return path;
    });

    /// <summary>Makes <paramref name="path"/> a repository on main with one commit, of a README.</summary>
    public static void CopyTo(string path)
    {
        var from = Template.Value;
        Directory.CreateDirectory(path);
        foreach (var folder in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(path, Path.GetRelativePath(from, folder)));
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            File.Copy(file, Path.Combine(path, Path.GetRelativePath(from, file)));
    }

    public static void Delete(string path)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                File.SetAttributes(file, FileAttributes.Normal);
            Directory.Delete(path, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
