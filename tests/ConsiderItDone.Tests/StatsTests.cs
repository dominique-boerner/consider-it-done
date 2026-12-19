using System.Text.Json;
using System.Text.Json.Nodes;
using ConsiderItDone.Core;

namespace ConsiderItDone.Tests;

/// <summary>
/// What cid stats reads of the runs on disk. The runs are written by hand, as the pipeline and
/// older versions of it left them, journal lines and all.
/// </summary>
public sealed class StatsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cid-tests", Guid.NewGuid().ToString("N")[..8]);
    private readonly string _repo;
    private readonly RunStore _store;

    /// <summary>A Thursday at noon, local time: the weeks of the tests do not depend on the day they run.</summary>
    private readonly DateTimeOffset _now = new(new DateTime(2026, 12, 17, 12, 0, 0, DateTimeKind.Local));

    private int _runs;

    public StatsTests()
    {
        _repo = Path.Combine(_root, "repo");
        _store = new RunStore(Path.Combine(_root, "home"));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void The_figures_of_a_run_come_from_its_journal_its_reviews_its_mutation_testing_and_its_run_json()
    {
        var run = Saved("Add a greeting", daysAgo: 2, reviewRounds: 2);
        Journal(run, StageId.Analysis, JournalKind.Human, "Asked for a change to the plan: Smaller steps.");
        Journal(run, StageId.Analysis, JournalKind.Human, "Asked for a change to the plan: Leave the README alone.");
        Journal(run, StageId.Analysis, JournalKind.Human, "Approved the plan.");
        Journal(run, StageId.Mutation, JournalKind.Note,
            "Mutation testing (estimated by an agent that read the tests; nothing was run): 4 faults tried, 2 noticed by the tests, 1 not noticed, 1 told nothing.");
        Journal(run, StageId.Mutation, JournalKind.Note, "Mutation testing: the implementer's answer to this fault was not checked; with \"estimated\" nothing is run, so whether a test notices it now is not known.", "M3");
        Journal(run, StageId.Publish, JournalKind.Human, "Pushed and opened https://example.invalid/pull/1.");
        Journal(run, StageId.Implementation, JournalKind.Correction, "It says helo.", "U1");
        Journal(run, StageId.Implementation, JournalKind.Fixed, "Spelled it right.", "U1");
        Journal(run, StageId.Implementation, JournalKind.Wish, "Also say goodbye.", "U2");
        Journal(run, StageId.Implementation, JournalKind.Fixed, "Added a goodbye.", "U2");
        Reviews(run, new ReviewResult { Findings = [Finding("blocking"), Finding("blocking"), Finding("minor")] }, new ReviewResult { Findings = [Finding("minor"), Finding("minor")] });
        Mutants(run, MutantOutcome.Killed, MutantOutcome.Killed, MutantOutcome.Survived, MutantOutcome.Invalid);
        RetestSteps(run, JsonValue.Create(3));

        var figures = RunFigures.Read(_store, _store.Load(run.Id)!);

        Assert.Equal((2, 2, 2, 3), (figures.PlanChanges, figures.ReviewRounds, figures.Blocking, figures.Minor));
        Assert.Equal((3, 2, 3), (figures.FaultsTried, figures.FaultsNoticed, figures.FaultsEstimated));
        Assert.Equal(3, figures.RetestSteps);
        Assert.Equal((1, 1, false, true, false), (figures.Corrections, figures.Wishes, figures.NotToldApart, figures.IsCorrected, figures.IsLeftOut));

        // Measured, without that field, and without anything else: nothing is estimated, and the steps are not known rather than none.
        var measured = Saved("Add a farewell", daysAgo: 1);
        Journal(measured, StageId.Mutation, JournalKind.Note,
            "Mutation testing (measured: the tests were run with each in place): 2 faults tried, 1 noticed by the tests, 1 not noticed.");
        Mutants(measured, MutantOutcome.Killed, MutantOutcome.Survived);
        var plain = RunFigures.Read(_store, measured);
        Assert.Equal((2, 1, 0), (plain.FaultsTried, plain.FaultsNoticed, plain.FaultsEstimated));
        Assert.Null(plain.RetestSteps);
        Assert.Equal((0, 0, 0, 0), (plain.PlanChanges, plain.ReviewRounds, plain.Blocking, plain.Minor));

        // Summed, the steps are of the runs that say, and it is said how many those are.
        var stats = RunStats.Read(_store, _now, _repo);
        Assert.Equal((3, 1, 2), (stats.RetestSteps, stats.RetestRuns, stats.Runs.Count));
        Assert.Equal((5, 3, 2), (stats.FaultsTried, stats.FaultsEstimated, stats.PlanChanges));
    }

    [Fact]
    public void Only_the_runs_of_this_repository_that_ended_done_in_the_last_30_days_count()
    {
        var counted = Saved("Add a greeting", daysAgo: 2);
        Saved("Add a farewell", daysAgo: 31);
        var elsewhere = Saved("Add a welcome", daysAgo: 1, repository: Path.Combine(_root, "elsewhere"));
        Saved("Add a footer", daysAgo: 1, status: RunStatus.Failed);
        Saved("Add a header", daysAgo: 3, status: RunStatus.Aborted);
        Saved("Add a sidebar", daysAgo: 4, status: RunStatus.Interrupted);
        Saved("Add a menu", daysAgo: 0, status: RunStatus.Running);

        // The root as git gives it, with or without a separator at its end.
        var stats = RunStats.Read(_store, _now, _repo + Path.DirectorySeparatorChar);

        Assert.Equal([counted.Id], stats.Runs.Select(run => run.Run.Id));
        Assert.Equal((1, 1, 0), (stats.Counted, stats.WithoutCorrection, stats.LeftOut));
        Assert.Equal(100, stats.Percent);
        Assert.Equal("1 of 1 run needed no correction in the last 30 days", stats.Sentence);

        // What did not end done is in no figure, and is named as a number.
        Assert.Equal((1, 1, 1, 1), (stats.Failed, stats.Aborted, stats.Interrupted, stats.AtWork));

        // No run says how many steps of "Retest required" it left: that is not known, and not none.
        Assert.Equal(0, stats.RetestRuns);
        Assert.Null(stats.RetestSteps);

        // A repository is the same folder in another case where the system takes it as one, as Windows does.
        Assert.Equal(
            OperatingSystem.IsWindows() ? new[] { counted.Id } : Array.Empty<string>(),
            RunStats.Read(_store, _now, _repo.ToUpperInvariant()).Runs.Select(run => run.Run.Id));
        Assert.Equal(OperatingSystem.IsWindows(), RunStats.SamePath(_repo, _repo.ToUpperInvariant().Replace('\\', '/')));

        // Outside a repository: every one of them.
        var all = RunStats.Read(_store, _now);
        Assert.Equal([counted.Id, elsewhere.Id], all.Runs.Select(run => run.Run.Id).Order());
        Assert.Equal("2 of 2 runs needed no correction in the last 30 days", all.Sentence);

        // Without a run, there is no share to say.
        Assert.Equal("", RunStats.Read(_store, _now, Path.Combine(_root, "empty")).Sentence);
        Assert.Null(RunStats.Read(_store, _now, Path.Combine(_root, "empty")).Percent);
    }

    [Fact]
    public void A_run_from_before_this_whose_request_after_its_end_was_not_told_apart_is_left_out_of_the_share()
    {
        // Published, then asked for more, as #8 was: whether that was a correction was not kept.
        var asked = Saved("Pushed, then asked", daysAgo: 2);
        Journal(asked, StageId.Publish, JournalKind.Human, "Pushed and opened https://example.invalid/pull/8.");
        Journal(asked, StageId.Implementation, JournalKind.Fixed, "Trimmed the empty lines.", "U1");

        // An answer, then something built after it: the same.
        var answered = Saved("Answered, then built", daysAgo: 2);
        Journal(answered, StageId.Analysis, JournalKind.Note, "The task asked for an answer, not for a change: the analyst answered it, and nothing was built.");
        Journal(answered, StageId.Implementation, JournalKind.Fixed, "Filled each placeholder in one pass.", "U1");

        // Asked for something while it worked, and kept local: nothing after its end.
        var during = Saved("Asked while it worked", daysAgo: 3);
        Journal(during, StageId.Implementation, JournalKind.Fixed, "Used a capital H.", "U1");
        Journal(during, StageId.Publish, JournalKind.Human, "Kept the result local; nothing was pushed.");

        // Nothing written to it at all.
        var quiet = Saved("Nothing after it", daysAgo: 4);
        Journal(quiet, StageId.Publish, JournalKind.Human, "Pushed and opened https://example.invalid/pull/9.");

        // A correction told apart, and a request that was not: it needed a correction either way.
        var mixed = Saved("Corrected, and something not told apart", daysAgo: 5);
        Journal(mixed, StageId.Publish, JournalKind.Human, "Kept the result local; nothing was pushed.");
        Journal(mixed, StageId.Implementation, JournalKind.Correction, "It says helo.", "U1");
        Journal(mixed, StageId.Implementation, JournalKind.Fixed, "Spelled it right.", "U1");
        Journal(mixed, StageId.Implementation, JournalKind.Open, "The implementer gave no answer to this request.", "U2");

        var stats = RunStats.Read(_store, _now, _repo);
        var figures = stats.Runs.ToDictionary(run => run.Run.Id);

        Assert.Equal((true, true), (figures[asked.Id].NotToldApart, figures[asked.Id].IsLeftOut));
        Assert.Equal((true, true), (figures[answered.Id].NotToldApart, figures[answered.Id].IsLeftOut));
        Assert.Equal((false, false, false), (figures[during.Id].NotToldApart, figures[during.Id].IsLeftOut, figures[during.Id].IsCorrected));
        Assert.Equal((false, false, false), (figures[quiet.Id].NotToldApart, figures[quiet.Id].IsLeftOut, figures[quiet.Id].IsCorrected));
        Assert.Equal((true, false, true), (figures[mixed.Id].NotToldApart, figures[mixed.Id].IsLeftOut, figures[mixed.Id].IsCorrected));

        // The two left out are in neither number of the share.
        Assert.Equal((2, 3, 2), (stats.LeftOut, stats.Counted, stats.WithoutCorrection));
        Assert.Equal("2 of 3 runs needed no correction in the last 30 days", stats.Sentence);
        Assert.Equal(67, stats.Percent);
        Assert.Equal([mixed.Id], stats.Corrected.Select(run => run.Run.Id));
    }

    [Fact]
    public void A_message_after_the_end_that_an_agent_at_work_read_leaves_the_run_out_of_the_share()
    {
        // Written after the end and read by the agent at work as it worked: no request came of it, and nobody said what it was.
        var read = Saved("Read as it worked", daysAgo: 2);
        Journal(read, StageId.Publish, JournalKind.Human, "Pushed and opened https://example.invalid/pull/3.");
        Journal(read, StageId.Implementation, JournalKind.Human, "Wrote to the run: Use a capital H.");

        // Each message a request of its own, told apart as a wish: it counts, as one that needed no correction.
        var asked = Saved("Asked after it", daysAgo: 2);
        Journal(asked, StageId.Publish, JournalKind.Human, "Kept the result local; nothing was pushed.");
        Journal(asked, StageId.Publish, JournalKind.Human, "Wrote to the run: Also say goodbye.");
        Journal(asked, StageId.Implementation, JournalKind.Wish, "Also say goodbye.", "U1");
        Journal(asked, StageId.Implementation, JournalKind.Fixed, "Added a goodbye.", "U1");

        // A correction, and a second message an agent read as it worked: it needed a correction all the same.
        var corrected = Saved("Corrected, and read as it worked", daysAgo: 3);
        Journal(corrected, StageId.Publish, JournalKind.Human, "Kept the result local; nothing was pushed.");
        Journal(corrected, StageId.Publish, JournalKind.Human, "Wrote to the run: It says helo.");
        Journal(corrected, StageId.Implementation, JournalKind.Correction, "It says helo.", "U1");
        Journal(corrected, StageId.Implementation, JournalKind.Human, "Wrote to the run: And trim it.");
        Journal(corrected, StageId.Implementation, JournalKind.Fixed, "Spelled it right.", "U1");

        // Written while the run worked, before its end: whoever read it, it is no correction.
        var during = Saved("Written while it worked", daysAgo: 4);
        Journal(during, StageId.Implementation, JournalKind.Human, "Wrote to the run: Use a capital H.");
        Journal(during, StageId.Publish, JournalKind.Human, "Kept the result local; nothing was pushed.");

        var stats = RunStats.Read(_store, _now, _repo);
        var figures = stats.Runs.ToDictionary(run => run.Run.Id);

        Assert.Equal((true, true, false), (figures[read.Id].NotToldApart, figures[read.Id].IsLeftOut, figures[read.Id].IsCorrected));
        Assert.Equal((false, false, false), (figures[asked.Id].NotToldApart, figures[asked.Id].IsLeftOut, figures[asked.Id].IsCorrected));
        Assert.Equal((true, false, true), (figures[corrected.Id].NotToldApart, figures[corrected.Id].IsLeftOut, figures[corrected.Id].IsCorrected));
        Assert.Equal((false, false, false), (figures[during.Id].NotToldApart, figures[during.Id].IsLeftOut, figures[during.Id].IsCorrected));
        Assert.Equal((1, 3, 2), (stats.LeftOut, stats.Counted, stats.WithoutCorrection));
    }

    [Fact]
    public void The_runs_are_grouped_by_calendar_week_from_Monday_the_oldest_week_first()
    {
        Saved("Thursday", daysAgo: 0);
        Saved("Monday", daysAgo: 3);
        var sunday = Saved("Sunday before", daysAgo: 4);
        Saved("Three weeks back", daysAgo: 17);
        Journal(sunday, StageId.Implementation, JournalKind.Correction, "It says helo.", "U1");

        var weeks = RunStats.Read(_store, _now, _repo).Weeks();

        Assert.Equal(
            [(new DateTime(2026, 11, 30), 1, 1), (new DateTime(2026, 12, 7), 1, 0), (new DateTime(2026, 12, 14), 2, 2)],
            weeks.Select(week => (week.Monday, week.Stats.Runs.Count, week.Stats.WithoutCorrection)));
        Assert.Equal(new DateTime(2026, 12, 7), RunStats.Monday(new DateTimeOffset(new DateTime(2026, 12, 13, 23, 30, 0, DateTimeKind.Local))));
        Assert.Equal(new DateTime(2026, 12, 14), RunStats.Monday(new DateTimeOffset(new DateTime(2026, 12, 14, 0, 30, 0, DateTimeKind.Local))));
    }

    /// <summary>A run that ended as given, written as the pipeline leaves it: every stage behind it.</summary>
    private RunState Saved(string task, int daysAgo, RunStatus status = RunStatus.Done, string? repository = null, int reviewRounds = 0)
    {
        var created = _now.AddDays(-daysAgo);
        var run = new RunState
        {
            Id = $"{created:yyyyMMdd-HHmmss}-{Pipeline.Slug(task)}-{++_runs}",
            Task = task,
            RepoPath = repository ?? _repo,
            Status = status,
            CreatedAt = created,
            Stages = Enum.GetValues<StageId>()
                .Select(id => new StageState { Id = id, Status = StageStatus.Done, Round = id == StageId.Review ? reviewRounds : 0 })
                .ToList(),
        };
        _store.Save(run);
        return run;
    }

    private void Journal(RunState run, StageId stage, JournalKind kind, string text, string? reference = null) =>
        _store.AppendJournal(run.Id, new JournalEntry { Time = _now, Stage = stage, Kind = kind, Text = text, Ref = reference });

    private static Finding Finding(string severity) => new() { Severity = severity, File = "greeting.txt", Title = "Something", Detail = "Something is off." };

    private void Reviews(RunState run, params ReviewResult[] rounds)
    {
        for (var i = 0; i < rounds.Length; i++)
            _store.Write(run.Id, $"review-{i + 1}.json", JsonSerializer.Serialize(rounds[i], Json.Indented));
    }

    private void Mutants(RunState run, params string[] outcomes) =>
        _store.Write(
            run.Id,
            "mutation.json",
            JsonSerializer.Serialize(outcomes.Select((outcome, i) => new Mutant { Id = $"M{i + 1}", File = "greeting.cs", Line = 1, Outcome = outcome }).ToList(), Json.Indented));

    /// <summary>Writes <c>retest_steps</c> into run.json by hand, as the report of a run keeps it there (#28).</summary>
    private void RetestSteps(RunState run, JsonNode value)
    {
        var path = _store.FilePath(run.Id, "run.json");
        var json = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        json["retest_steps"] = value;
        File.WriteAllText(path, json.ToJsonString(Json.Indented));
    }
}
