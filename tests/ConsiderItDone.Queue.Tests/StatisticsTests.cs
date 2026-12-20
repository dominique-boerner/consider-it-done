using ConsiderItDone.Core;
using Microsoft.Data.Sqlite;

namespace ConsiderItDone.Queue.Tests;

/// <summary>What the runs came to, as the server keeps it from what the machines report.</summary>
public sealed class StatisticsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cid-tests", Guid.NewGuid().ToString("N")[..8]);
    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Left for the system to tidy.
        }
    }

    private static RunReport Report(string id, DateTimeOffset started, ReportedFigures? figures, string repository = "shop") => new()
    {
        State = new RunState { Id = id, CreatedAt = started, Status = figures is null ? RunStatus.Running : RunStatus.Done },
        Repository = repository,
        Figures = figures,
    };

    [Fact]
    public void The_figures_of_a_run_that_ended_done_are_kept_for_its_developer_and_outlast_a_new_start_of_the_server()
    {
        var statistics = new Statistics(new QueueStore(_root));
        var figures = new ReportedFigures { ReviewRounds = 2, Blocking = 1, Minor = 4, FaultsTried = 10, FaultsNoticed = 6, RetestSteps = 3, LinesAdded = 120, LinesRemoved = 15 };

        statistics.Keep("kim", Report("r1", Now.AddDays(-2), figures));
        statistics.Keep("kim", Report("r2", Now.AddDays(-40), new ReportedFigures { Minor = 1 }));
        statistics.Keep("kim", Report("r3", Now.AddDays(-1), null));
        statistics.Keep("alex", Report("r4", Now.AddDays(-1), new ReportedFigures { Corrections = 1 }, "web"));

        // Read by a server started anew: what is kept is on disk.
        var read = new Statistics(new QueueStore(_root));
        var kept = Assert.Single(read.Of("kim", Now.AddDays(-30)));
        Assert.Equal(("r1", "shop", Now.AddDays(-2)), (kept.RunId, kept.Repository, kept.StartedAt));
        Assert.Equal(
            (2, 1, 4, 10, 6, 3, 120, 15),
            (kept.Figures.ReviewRounds, kept.Figures.Blocking, kept.Figures.Minor, kept.Figures.FaultsTried, kept.Figures.FaultsNoticed,
                kept.Figures.RetestSteps, kept.Figures.LinesAdded, kept.Figures.LinesRemoved));

        // Further back, the older run as well, the oldest first; nobody reads the runs of another.
        Assert.Equal(["r2", "r1"], read.Of("kim", Now.AddDays(-90)).Select(run => run.RunId));
        Assert.Equal("r4", Assert.Single(read.Of("alex", Now.AddDays(-30))).RunId);
        Assert.Null(Assert.Single(read.Of("kim", Now.AddDays(-90)), run => run.RunId == "r2").Figures.RetestSteps);
    }

    [Fact]
    public void A_run_corrected_after_its_end_is_kept_once_with_what_it_came_to_last()
    {
        var statistics = new Statistics(new QueueStore(_root));
        statistics.Keep("kim", Report("r1", Now, new ReportedFigures { ReviewRounds = 2 }));

        // Taken up again, it reports nothing while it works, and then what it came to.
        statistics.Keep("kim", Report("r1", Now, null));
        statistics.Keep("kim", Report("r1", Now, new ReportedFigures { ReviewRounds = 3, Corrections = 1 }));

        var kept = Assert.Single(statistics.Of("kim", Now.AddDays(-1)));
        Assert.Equal((3, 1), (kept.Figures.ReviewRounds, kept.Figures.Corrections));
    }

    [Fact]
    public void A_queue_of_the_version_before_gets_the_table_of_the_figures()
    {
        var before = new QueueStore(_root);
        var file = new SqliteConnectionStringBuilder { DataSource = before.Database, Pooling = false }.ToString();
        using (var connection = new SqliteConnection(file))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "DROP TABLE run_figures; PRAGMA user_version = 3;";
            command.ExecuteNonQuery();
        }

        var statistics = new Statistics(new QueueStore(_root));

        statistics.Keep("kim", Report("r1", Now, new ReportedFigures { Minor = 2 }));
        Assert.Equal(2, Assert.Single(statistics.Of("kim", Now.AddDays(-1))).Figures.Minor);
    }

    private static KeptRun Run(int daysAgo, ReportedFigures figures) => new($"r{daysAgo}", "shop", Now.AddDays(-daysAgo), figures);

    [Fact]
    public void A_span_is_summed_and_split_by_the_day_each_run_began_on()
    {
        KeptRun[] runs =
        [
            Run(6, new ReportedFigures { Minor = 2, FaultsTried = 4, FaultsNoticed = 1 }),
            Run(0, new ReportedFigures { ReviewRounds = 2, Minor = 3, Blocking = 1, Corrections = 2, RetestSteps = 0, LinesAdded = 10, LinesRemoved = 4 }),
            Run(0, new ReportedFigures { ReviewRounds = 1, LeftOut = true, Corrections = 0, FaultsTried = 2, FaultsNoticed = 2 }),
            Run(7, new ReportedFigures { Minor = 50 }),
        ];

        var week = Summary.OfDays(runs, Now, 7);

        // Seven days end today: the run of seven days ago is outside.
        Assert.Equal((new DateOnly(2026, 12, 14), new DateOnly(2026, 12, 20), 7), (week.Dates[0], week.Dates[^1], week.Dates.Count));
        Assert.Equal((3, 1, 1, 2, 1), (week.Runs, week.LeftOut, week.Corrected, week.Counted, week.NoCorrection));
        Assert.Equal((3, 5, 1, 6, 6, 3, 3), (week.ReviewRounds, week.Minor, week.Blocking, week.Findings, week.FaultsTried, week.FaultsNoticed, week.FaultsMissed));
        Assert.Equal((0, 1, 10, 4), (week.RetestSteps, week.RetestRuns, week.LinesAdded, week.LinesRemoved));
        Assert.Equal([1, 0, 0, 0, 0, 0, 2], week.RunsPerDay);
        Assert.Equal([2, 0, 0, 0, 0, 0, 3], week.MinorPerDay);
        Assert.Equal([0, 0, 0, 0, 0, 0, 1], week.BlockingPerDay);
        Assert.Equal([1, 0, 0, 0, 0, 0, 2], week.NoticedPerDay);
        Assert.Equal([3, 0, 0, 0, 0, 0, 0], week.MissedPerDay);

        // The week of cid stats begins on its Monday: 2026-12-20 is a Sunday, so the 14th is in it and the 13th is not.
        Assert.Equal((new DateOnly(2026, 12, 14), 3), (Summary.OfThisWeek(runs, Now).Dates[0], Summary.OfThisWeek(runs, Now).Runs));
        Assert.Equal(new DateOnly(2026, 12, 21), Summary.OfThisWeek(runs, Now.AddDays(1)).Dates[0]);
        Assert.Equal((58, 100, null), (Summary.Share(102, 175), Summary.Share(18, 18), Summary.Share(0, 0)));
    }
}
