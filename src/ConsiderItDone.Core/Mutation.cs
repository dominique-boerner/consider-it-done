using System.Diagnostics;
using System.Text;

namespace ConsiderItDone.Core;

// Mutation testing: an agent proposes small faults in the code the run changed, and the tests
// that should notice each. Whether they do is either the agent's estimate from reading the tests,
// or measured, by putting each fault in place and running those tests.

/// <summary>How a run looks for tests that would not notice a fault.</summary>
public static class MutationMode
{
    public const string Off = "off";

    /// <summary>An agent reads the tests and says which fault they would miss. Nothing is run.</summary>
    public const string Estimated = "estimated";

    /// <summary>Each fault is put in place and its tests are run.</summary>
    public const string Measured = "measured";

    public static bool IsKnown(string mode) => mode is Off or Estimated or Measured;
}

/// <summary>A test that should fail with a mutant in place.</summary>
public sealed class MutantTest
{
    /// <summary>The file of the test, from the root of the repository.</summary>
    public string File { get; set; } = "";

    /// <summary>What the test command of the repository takes to run this test and no other.</summary>
    public string Selector { get; set; } = "";
}

/// <summary>A small fault in the code of the run, as the agent proposes it.</summary>
public sealed class Mutant
{
    /// <summary>Given by the pipeline: M1, M2.</summary>
    public string Id { get; set; } = "";
    public string File { get; set; } = "";
    public int Line { get; set; }

    /// <summary>The code as it stands, exactly as in the file.</summary>
    public string Original { get; set; } = "";

    /// <summary>What stands there with the fault.</summary>
    public string Replacement { get; set; } = "";

    /// <summary>The behaviour that is wrong with the fault in place.</summary>
    public string Breaks { get; set; } = "";
    public List<MutantTest> Tests { get; set; } = [];

    /// <summary>The estimate of the agent: whether a test would fail. Not used where the tests are run.</summary>
    public bool Caught { get; set; }

    /// <summary>Why the agent thinks so: the test that fails, or what no test looks at.</summary>
    public string Reason { get; set; } = "";

    /// <summary>"killed", "survived" or "invalid", once it is known.</summary>
    public string Outcome { get; set; } = "";

    /// <summary>What the outcome rests on, in a sentence.</summary>
    public string OutcomeNote { get; set; } = "";

    /// <summary>
    /// The tests named for it that were not run against it: those that do not pass with nothing
    /// changed, or are not there. They say nothing about the fault.
    /// </summary>
    public List<MutantTest> NotRun { get; set; } = [];

    public bool Survived => Outcome == MutantOutcome.Survived;

    /// <summary>
    /// The same fault in the place the mutation tester gave it anew, under the same id, with its
    /// tests and what it breaks. Not yet tried: the copy has no outcome.
    /// </summary>
    public Mutant PlacedAnew(MutantPlacement placement) => new()
    {
        Id = Id,
        File = placement.File.Trim().Length > 0 ? placement.File.Trim() : File,
        Line = placement.Line,
        Original = placement.Original,
        Replacement = placement.Replacement,
        Breaks = Breaks,
        Tests = Tests.Select(test => new MutantTest { File = test.File, Selector = test.Selector }).ToList(),
        Caught = Caught,
        Reason = Reason,
    };
}

/// <summary>
/// Where the mutation tester places a fault anew whose code the implementer's fix moved or reworded,
/// or that the code it was in is gone.
/// </summary>
public sealed class MutantPlacement
{
    public bool Gone { get; set; }

    /// <summary>Where the code went; where it is gone, why, as the end of "the code is gone, …".</summary>
    public string Reason { get; set; } = "";

    /// <summary>The file, from the root of the repository: the one the fault was in, or the one its code moved to.</summary>
    public string File { get; set; } = "";
    public int Line { get; set; }
    public string Original { get; set; } = "";
    public string Replacement { get; set; } = "";
}

/// <summary>
/// A fault whose code the implementer's fix moved or reworded, and what came of asking the mutation
/// tester to place it anew: a new place, that the code is gone, or, without a placement, why asking failed.
/// </summary>
public sealed record MutantMove(Mutant First, MutantPlacement? Placement, string? Failed = null)
{
    /// <summary>The fault to try: in its new place where the mutation tester gave it one, as it was first otherwise.</summary>
    public Mutant Fault { get; } = Placement is { Gone: false } placed ? First.PlacedAnew(placed) : First;

    public bool Gone => Placement is { Gone: true };

    /// <summary>Whether the fault is tried: it was placed anew, and can be put in place there.</summary>
    public bool Tried(string root) => Placement is { Gone: false } && MutationRunner.Places(root, Fault);

    /// <summary>Why a fault that is not tried is not, in a sentence.</summary>
    public string Note(string root) => Placement switch
    {
        { Gone: true } gone => $"The code is gone, {(Texts.OneLine(gone.Reason) is { Length: > 0 } reason ? reason : "the mutation tester gave no reason.")}",
        null => $"Its code was not where it was, and asking the mutation tester to place it anew failed: {Failed?.TrimEnd('.')}.",
        _ when !MutationRunner.Inside(root, Fault.File) =>
            "Its code was not where it was, and the mutation tester placed it anew in a file outside the repository, which cid does not write.",
        _ => "Its code was not where it was, and where the mutation tester placed it anew it was not found either.",
    };
}

public static class MutantOutcome
{
    public const string Killed = "killed";
    public const string Survived = "survived";

    /// <summary>It told nothing: the code was not found, it did not build, or its tests fail without it.</summary>
    public const string Invalid = "invalid";
}

public sealed class MutationProposal
{
    public List<Mutant> Mutants { get; set; } = [];
}

public static class MutationSchema
{
    public const string Proposal = """
        {"type":"object","properties":{
          "mutants":{"type":"array","items":{"type":"object","properties":{
            "file":{"type":"string"},
            "line":{"type":"integer"},
            "original":{"type":"string"},
            "replacement":{"type":"string"},
            "breaks":{"type":"string"},
            "tests":{"type":"array","items":{"type":"object","properties":{
              "file":{"type":"string"},"selector":{"type":"string"}},"required":["file","selector"]}},
            "caught":{"type":"boolean"},
            "reason":{"type":"string"}},
            "required":["file","line","original","replacement","breaks","tests","caught","reason"]}}},
         "required":["mutants"]}
        """;

    public const string Placement = """
        {"type":"object","properties":{
          "gone":{"type":"boolean"},
          "reason":{"type":"string"},
          "file":{"type":"string"},
          "line":{"type":"integer"},
          "original":{"type":"string"},
          "replacement":{"type":"string"}},
         "required":["gone","reason","file","line","original","replacement"]}
        """;
}

/// <summary>Runs a command line of the user's configuration through the shell of the system.</summary>
public delegate Task<ProcResult> ShellRunner(string commandLine, string directory, CancellationToken ct);

public static class Shell
{
    public static async Task<ProcResult> RunAsync(string commandLine, string directory, CancellationToken ct)
    {
        var info = new ProcessStartInfo
        {
            WorkingDirectory = directory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        if (OperatingSystem.IsWindows())
        {
            // cmd takes the line as it is between the outer quotes; escaping it as an argument would change it.
            info.FileName = "cmd.exe";
            info.Arguments = "/d /s /c \"" + commandLine + "\"";
        }
        else
        {
            info.FileName = "/bin/sh";
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add(commandLine);
        }

        using var process = Process.Start(info) ?? throw new PipelineException("Could not start the shell.");
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }

        return new ProcResult(process.ExitCode, await stdout, await stderr);
    }
}

/// <summary>
/// Puts mutants in place in a working tree, one at a time, runs the tests named for each and takes
/// each out again. The tree is left as it was found, also when a run is cancelled.
/// </summary>
public sealed class MutationRunner(string root, CidConfig config, ShellRunner shell, Action<string> onActivity, Action<string, string> log)
{
    /// <summary>Files that say "a module begins here", for the <c>{module}</c> of a command.</summary>
    private static readonly string[] ModuleMarkers =
        ["build.gradle", "build.gradle.kts", "pom.xml", "package.json", "Cargo.toml", "go.mod", "pyproject.toml", "*.csproj", "*.fsproj"];

    private readonly Dictionary<string, bool> _passesUnchanged = new(StringComparer.Ordinal);

    public async Task RunAsync(IReadOnlyList<Mutant> mutants, CancellationToken ct)
    {
        // An agent that expects no test to notice a fault tends to name none. The tests named for the
        // others are those of this change, so they are what such a fault is tried against.
        var named = mutants.SelectMany(mutant => mutant.Tests).DistinctBy(Key).ToList();
        foreach (var mutant in mutants.Where(mutant => mutant.Tests.Count == 0)) mutant.Tests = [.. named];

        // A test that fails with nothing changed says nothing about a mutant. Each is run once before any.
        foreach (var test in mutants.SelectMany(mutant => mutant.Tests).DistinctBy(Key))
        {
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(Path.Combine(root, test.File)))
            {
                _passesUnchanged[Key(test)] = false;
                continue;
            }

            onActivity($"unchanged: {test.Selector}");
            var passes = await BuildAsync(test, "baseline", ct) && await TestAsync(test, "baseline", ct) == 0;
            _passesUnchanged[Key(test)] = passes;
        }

        foreach (var mutant in mutants)
        {
            ct.ThrowIfCancellationRequested();
            await RunAsync(mutant, ct);
            onActivity($"{mutant.Id}: {mutant.Outcome}");
        }
    }

    private async Task RunAsync(Mutant mutant, CancellationToken ct)
    {
        var tests = mutant.Tests.Where(test => _passesUnchanged.GetValueOrDefault(Key(test))).DistinctBy(Key).ToList();
        mutant.NotRun = mutant.Tests.Where(test => !_passesUnchanged.GetValueOrDefault(Key(test))).DistinctBy(Key).ToList();
        if (tests.Count == 0)
        {
            Set(mutant, MutantOutcome.Invalid, mutant.Tests.Count == 0
                ? "No test was named for it."
                : "The tests named for it do not pass with nothing changed, or are not there.");
            return;
        }

        // The file is written while the tests run: one an agent names outside the worktree never is.
        if (FullPath(root, mutant.File) is not { } path)
        {
            Set(mutant, MutantOutcome.Invalid, "The file it changes lies outside the repository.");
            return;
        }

        if (!File.Exists(path) || Replace(File.ReadAllText(path), mutant) is not { } changed)
        {
            Set(mutant, MutantOutcome.Invalid, "The code it changes was not found in the file as the agent quoted it.");
            return;
        }

        var before = File.ReadAllBytes(path);
        try
        {
            File.WriteAllText(path, changed, new UTF8Encoding(HasBom(before)));
            foreach (var test in tests)
            {
                if (!await BuildAsync(test, mutant.Id, ct))
                {
                    Set(mutant, MutantOutcome.Invalid, "The code does not build with it.");
                    return;
                }

                var code = await TestAsync(test, mutant.Id, ct);
                if (code != 0)
                {
                    Set(mutant, MutantOutcome.Killed, code == TimedOut
                        ? $"{test.Selector} did not end in time."
                        : $"{test.Selector} failed.");
                    return;
                }
            }

            Set(mutant, MutantOutcome.Survived, $"Passed with it in place: {string.Join(", ", tests.Select(test => test.Selector))}.");
        }
        finally
        {
            File.WriteAllBytes(path, before);
        }
    }

    private const int TimedOut = -1000;

    /// <returns>True where there is nothing to build or the build passed.</returns>
    private async Task<bool> BuildAsync(MutantTest test, string id, CancellationToken ct) =>
        config.MutationBuild.Trim().Length == 0 || await CommandAsync(config.MutationBuild, test, $"{id}-build", ct) == 0;

    private Task<int> TestAsync(MutantTest test, string id, CancellationToken ct) => CommandAsync(config.MutationTest, test, id, ct);

    private async Task<int> CommandAsync(string template, MutantTest test, string id, CancellationToken ct)
    {
        var line = template
            .Replace("{test}", test.Selector, StringComparison.Ordinal)
            .Replace("{file}", test.File.Replace('\\', '/'), StringComparison.Ordinal)
            .Replace("{module}", Module(test.File), StringComparison.Ordinal);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(Math.Max(1, config.MutationTimeoutMinutes)));
        try
        {
            var result = await shell(line, root, limit.Token);
            log(id, $"$ {line}\n(exit {result.Code})\n{result.Out}{result.Err}\n");
            return result.Code;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Not the user: the command ran into its limit. A fault that hangs the tests was noticed.
            log(id, $"$ {line}\n(stopped after {config.MutationTimeoutMinutes} min)\n");
            return TimedOut;
        }
    }

    /// <summary>The folder of the module a file belongs to, from the root: the nearest one above it that holds a project or build file.</summary>
    public string Module(string file)
    {
        var top = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var directory = Path.GetDirectoryName(Path.GetFullPath(Path.Combine(top, file)));
        while (directory is not null && directory.Length > top.Length && directory.StartsWith(top, StringComparison.OrdinalIgnoreCase))
        {
            if (ModuleMarkers.Any(marker => Directory.EnumerateFiles(directory, marker).Any()))
                return Path.GetRelativePath(top, directory).Replace('\\', '/');
            directory = Path.GetDirectoryName(directory);
        }

        return ".";
    }

    /// <summary>
    /// The text of a file with the mutant in place, or null where the code it quotes is not there.
    /// Where the quote stands more than once, the place nearest to the line the agent named is meant.
    /// </summary>
    public static string? Replace(string content, Mutant mutant)
    {
        var usesCrLf = content.Contains("\r\n", StringComparison.Ordinal);
        var text = content.Replace("\r\n", "\n", StringComparison.Ordinal);
        var original = mutant.Original.Replace("\r\n", "\n", StringComparison.Ordinal);
        var replacement = mutant.Replacement.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (original.Trim().Length == 0 || original == replacement) return null;

        int? best = null;
        var bestDistance = int.MaxValue;
        for (var at = text.IndexOf(original, StringComparison.Ordinal); at >= 0; at = text.IndexOf(original, at + 1, StringComparison.Ordinal))
        {
            var line = 1 + text.AsSpan(0, at).Count('\n');
            var distance = Math.Abs(line - mutant.Line);
            if (distance < bestDistance) (best, bestDistance) = (at, distance);
        }

        if (best is not { } place) return null;
        var result = string.Concat(text.AsSpan(0, place), replacement, text.AsSpan(place + original.Length));
        return usesCrLf ? result.Replace("\n", "\r\n", StringComparison.Ordinal) : result;
    }

    /// <summary>
    /// Whether a file a fault names lies in the worktree, and not in the folder git keeps there.
    /// Only such a file is ever given a fault.
    /// </summary>
    public static bool Inside(string root, string file) => FullPath(root, file) is not null;

    /// <summary>Whether a fault can be put in place in the worktree as it is now: its file is there, and the code it quotes too.</summary>
    public static bool Places(string root, Mutant mutant) =>
        FullPath(root, mutant.File) is { } path && File.Exists(path) && Replace(File.ReadAllText(path), mutant) is not null;

    /// <summary>The full path of a file a fault names, which is the one checked and the one written; null where it is not <see cref="Inside"/>.</summary>
    private static string? FullPath(string root, string file)
    {
        if (file.Trim().Length == 0 || file.Contains('\0')) return null;
        var top = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(top, file));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var inside = full.StartsWith(top, comparison)
            && !full[top.Length..].Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains(".git", StringComparer.FromComparison(comparison));
        return inside ? full : null;
    }

    private static bool HasBom(byte[] bytes) => bytes is [0xEF, 0xBB, 0xBF, ..];

    private static string Key(MutantTest test) => test.File.Replace('\\', '/') + "\n" + test.Selector;

    private static void Set(Mutant mutant, string outcome, string note)
    {
        mutant.Outcome = outcome;
        mutant.OutcomeNote = note;
    }
}
