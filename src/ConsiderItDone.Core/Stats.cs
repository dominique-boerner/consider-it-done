using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ConsiderItDone.Core;

// How often a person still corrects a run after its end, and how the run got there: read from what
// cid keeps of its runs on this machine, and sent nowhere.

/// <summary>What one run came to, from its files in the folder of the run.</summary>
public sealed partial class RunFigures
{
    public required RunState Run { get; init; }

    /// <summary>What the user wrote after the end that fixed what the run did wrong or left out, as the implementer told it apart.</summary>
    public int Corrections { get; init; }

    /// <summary>What the user wrote after the end that asked for more than was agreed. It does not count against the run.</summary>
    public int Wishes { get; init; }

    /// <summary>
    /// Something the user wrote after the end was worked without being told apart into a correction
    /// or a wish: in runs from before that was asked, and where an own copy of the prompt of the
    /// requests round does not ask for it. A run with nothing worked after its end never is.
    /// </summary>
    public bool NotToldApart { get; init; }

    /// <summary>How often the user sent the plan back with what to change.</summary>
    public int PlanChanges { get; init; }

    /// <summary>The review rounds of the run, those after its end among them.</summary>
    public int ReviewRounds { get; init; }

    /// <summary>The findings of every review round, by their severity.</summary>
    public int Blocking { get; init; }
    public int Minor { get; init; }

    /// <summary>The faults mutation testing tried, those that told nothing left out, and how many of them the tests noticed.</summary>
    public int FaultsTried { get; init; }
    public int FaultsNoticed { get; init; }

    /// <summary>Of the faults tried, those an agent judged by reading the tests, where nothing was run.</summary>
    public int FaultsEstimated { get; init; }

    /// <summary>
    /// The steps of "Retest required" the agents left for a person: <c>retest_steps</c> in
    /// <c>run.json</c>, as #28 writes it. Null in a run without it, which is not the same as none.
    /// </summary>
    public int? RetestSteps { get; init; }

    /// <summary>Whether the user corrected the run after its end.</summary>
    public bool IsCorrected => Corrections > 0;

    /// <summary>
    /// Whether the run is left out of the share: something written after its end was not told
    /// apart, and nothing that was told apart corrected it, so whether it needed a correction is
    /// not known. One that was corrected is known to have needed one, whatever else is not told apart.
    /// </summary>
    public bool IsLeftOut => NotToldApart && !IsCorrected;

    /// <summary>Reads the figures of a run. A file that is missing or cannot be read counts nothing.</summary>
    public static RunFigures Read(RunStore store, RunState run)
    {
        IReadOnlyList<JournalEntry> journal;
        try
        {
            journal = store.ReadJournal(run.Id);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            journal = [];
        }

        var told = journal.Where(entry => entry.Kind is JournalKind.Correction or JournalKind.Wish && Texts.IsRequest(entry.Ref)).ToList();
        var toldRefs = told.Select(entry => entry.Ref!).ToHashSet();

        // What the pipeline has always written at the end of a run; a request worked after it was written after the end.
        var end = journal.ToList().FindIndex(Texts.EndsTheRun);
        var notToldApart = end >= 0 && journal.Skip(end + 1).Any(entry =>
            entry.Kind is JournalKind.Fixed or JournalKind.Rejected or JournalKind.Open
            && Texts.IsRequest(entry.Ref)
            && !toldRefs.Contains(entry.Ref!));

        var reviews = Reviews(store, run.Id);
        var mutants = ReadJson<List<Mutant>>(store, run.Id, "mutation.json") ?? [];
        var tried = mutants.Count(mutant => mutant.Outcome != MutantOutcome.Invalid);

        // Taken up again, mutation testing writes its file anew: what it last said goes with it.
        var basis = journal.LastOrDefault(entry =>
            entry is { Stage: StageId.Mutation, Kind: JournalKind.Note } && entry.Text.StartsWith(Texts.MutationTesting, StringComparison.Ordinal));
        var estimated = basis is not null && basis.Text.StartsWith(Texts.MutationTesting + Texts.MutationEstimated, StringComparison.Ordinal);

        return new RunFigures
        {
            Run = run,
            Corrections = told.Where(entry => entry.Kind == JournalKind.Correction).DistinctBy(entry => entry.Ref).Count(),
            Wishes = told.Where(entry => entry.Kind == JournalKind.Wish).DistinctBy(entry => entry.Ref).Count(),
            NotToldApart = notToldApart,
            PlanChanges = journal.Count(entry =>
                entry is { Stage: StageId.Analysis, Kind: JournalKind.Human }
                && entry.Text.StartsWith(Texts.PlanChange.TrimEnd(), StringComparison.Ordinal)),
            ReviewRounds = run.Stages.FirstOrDefault(stage => stage.Id == StageId.Review)?.Round ?? 0,
            Blocking = reviews.Sum(review => review.Findings.Count(finding => finding.IsBlocking)),
            Minor = reviews.Sum(review => review.Findings.Count(finding => !finding.IsBlocking)),
            FaultsTried = tried,
            FaultsNoticed = mutants.Count(mutant => mutant.Outcome == MutantOutcome.Killed),
            FaultsEstimated = estimated ? tried : 0,
            RetestSteps = RetestStepsOf(store, run.Id),
        };
    }

    /// <summary>Every review round the run kept: <c>review-1.json</c>, <c>review-2.json</c> and so on.</summary>
    private static List<ReviewResult> Reviews(RunStore store, string id)
    {
        var folder = store.RunDir(id);
        if (!Directory.Exists(folder)) return [];
        return Directory.EnumerateFiles(folder, "review-*.json")
            .Select(Path.GetFileName)
            .OfType<string>()
            .Where(name => ReviewFile().IsMatch(name))
            .Select(name => ReadJson<ReviewResult>(store, id, name))
            .OfType<ReviewResult>()
            .ToList();
    }

    [GeneratedRegex(@"^review-\d+\.json$")]
    private static partial Regex ReviewFile();

    /// <summary>
    /// <c>retest_steps</c> at the top of <c>run.json</c>, read past <see cref="RunState"/>: #28 writes
    /// it and defines it there. Null where it is missing or no whole number.
    /// </summary>
    private static int? RetestStepsOf(RunStore store, string id)
    {
        var path = store.FilePath(id, "run.json");
        try
        {
            return File.Exists(path)
                   && JsonNode.Parse(RunStore.ReadShared(path)) is JsonObject run
                   && run["retest_steps"] is JsonValue steps
                   && steps.TryGetValue<int>(out var count)
                   && count >= 0
                ? count
                : null;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    private static T? ReadJson<T>(RunStore store, string id, string name) where T : class
    {
        var path = store.FilePath(id, name);
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<T>(RunStore.ReadShared(path), Json.Indented) : null;
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}

/// <summary>
/// The figures of the runs that ended done in a span of time, summed, and the share of them that
/// needed no correction after their end. <c>cid stats</c> shows them, and Meerkat the share.
/// </summary>
public sealed class RunStats
{
    /// <summary>How far back the runs are taken.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromDays(30);

    public RunStats(IReadOnlyList<RunFigures> runs, IReadOnlyList<RunState> notCounted)
    {
        Runs = runs;
        NotCounted = notCounted;
    }

    /// <summary>The runs that ended done, the newest first: those left out of the share among them.</summary>
    public IReadOnlyList<RunFigures> Runs { get; }

    /// <summary>The runs of the span that did not end done: failed, aborted, interrupted or at work. They are in no figure.</summary>
    public IReadOnlyList<RunState> NotCounted { get; }

    public int Failed => NotCounted.Count(run => run.Status == RunStatus.Failed);
    public int Aborted => NotCounted.Count(run => run.Status == RunStatus.Aborted);

    /// <summary>Interrupted, as well as one that says it is at work while its process is gone.</summary>
    public int Interrupted => NotCounted.Count(run => run.IsInterrupted());
    public int AtWork => NotCounted.Count(run => run.IsActive && !run.IsInterrupted());

    /// <summary>The runs the share is of: done, and not left out.</summary>
    public int Counted => Runs.Count(run => !run.IsLeftOut);

    public int WithoutCorrection => Runs.Count(run => !run.IsLeftOut && !run.IsCorrected);

    /// <summary>The runs left out of the share, as something written after their end was not told apart.</summary>
    public int LeftOut => Runs.Count(run => run.IsLeftOut);

    /// <summary>The share of the runs counted that needed no correction, in whole percent; null without such runs.</summary>
    public int? Percent => Counted == 0 ? null : (int)Math.Round(100.0 * WithoutCorrection / Counted, MidpointRounding.AwayFromZero);

    public int Corrections => Runs.Sum(run => run.Corrections);
    public int Wishes => Runs.Sum(run => run.Wishes);
    public int PlanChanges => Runs.Sum(run => run.PlanChanges);
    public int ReviewRounds => Runs.Sum(run => run.ReviewRounds);
    public int Blocking => Runs.Sum(run => run.Blocking);
    public int Minor => Runs.Sum(run => run.Minor);
    public int FaultsTried => Runs.Sum(run => run.FaultsTried);
    public int FaultsNoticed => Runs.Sum(run => run.FaultsNoticed);
    public int FaultsEstimated => Runs.Sum(run => run.FaultsEstimated);

    /// <summary>The steps of "Retest required" left for a person, over the runs that say; null where none does.</summary>
    public int? RetestSteps => RetestRuns == 0 ? null : Runs.Sum(run => run.RetestSteps ?? 0);

    /// <summary>How many runs say how many steps of "Retest required" they left: those after #28.</summary>
    public int RetestRuns => Runs.Count(run => run.RetestSteps is not null);

    /// <summary>The runs the user corrected after their end, the newest first.</summary>
    public IReadOnlyList<RunFigures> Corrected => Runs.Where(run => run.IsCorrected).ToList();

    /// <summary>
    /// The share in a sentence, as <c>cid stats</c> and Meerkat say it: "8 of 10 runs needed no
    /// correction in the last 30 days". The runs left out are in neither number. Empty without runs counted.
    /// </summary>
    public string Sentence =>
        Counted == 0 ? "" : $"{WithoutCorrection} of {Counted} {(Counted == 1 ? "run" : "runs")} needed no correction in the last {Window.Days} days";

    /// <summary>
    /// The runs of the last 30 days, of one repository or of all, read from the folder of the runs
    /// and from nowhere else.
    /// </summary>
    /// <param name="repository">The root of the repository whose runs count; null for every repository.</param>
    public static RunStats Read(RunStore store, DateTimeOffset now, string? repository = null)
    {
        var since = now - Window;
        var runs = store.List()
            .Where(run => run.CreatedAt > since && run.CreatedAt <= now)
            .Where(run => repository is null || SamePath(run.RepoPath, repository))
            .ToList();

        var done = runs.Where(run => run.Status == RunStatus.Done).ToList();
        return new RunStats(done.Select(run => RunFigures.Read(store, run)).ToList(), runs.Except(done).ToList());
    }

    /// <summary>The runs by calendar week, from Monday in local time, by the day each was started; the oldest week first.</summary>
    public IReadOnlyList<(DateTime Monday, RunStats Stats)> Weeks() =>
        Runs.GroupBy(run => Monday(run.Run.CreatedAt))
            .OrderBy(week => week.Key)
            .Select(week => (week.Key, new RunStats(week.ToList(), [])))
            .ToList();

    /// <summary>The Monday of the week a moment falls in, in local time.</summary>
    public static DateTime Monday(DateTimeOffset time)
    {
        var day = time.ToLocalTime().Date;
        return day.AddDays(-(((int)day.DayOfWeek + 6) % 7));
    }

    /// <summary>Paths are one where the system takes them as one: on Windows whatever their case.</summary>
    public static bool SamePath(string a, string b)
    {
        if (a.Trim().Length == 0 || b.Trim().Length == 0) return false;
        try
        {
            return string.Equals(
                Path.GetFullPath(a).TrimEnd('\\', '/'),
                Path.GetFullPath(b).TrimEnd('\\', '/'),
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
    }
}
