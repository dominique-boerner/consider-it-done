using System.Globalization;
using System.Text.Json;
using ConsiderItDone.Core;

namespace ConsiderItDone.Queue;

/// <summary>A run that ended done, as the statistics keep it: when it began, where, and what it came to.</summary>
public sealed record KeptRun(string RunId, string Repository, DateTimeOffset StartedAt, ReportedFigures Figures);

/// <summary>
/// What the runs of the developers came to, kept from what their machines report: the figures of
/// `cid stats`, a row a run. A run stays in it when its machine no longer reports it.
/// </summary>
public sealed class Statistics(QueueStore store)
{
    /// <summary>What was last written for a run, so that a report that says the same again writes nothing.</summary>
    private readonly Dictionary<(string Person, string Run), string> _kept = [];

    /// <summary>Keeps the figures of a reported run that ended done; any other report changes nothing.</summary>
    public void Keep(string person, RunReport report)
    {
        if (report.Figures is not { } figures || report.State.Id.Length == 0) return;
        var started = report.State.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        var json = JsonSerializer.Serialize(figures, Json.Line);
        var row = $"{report.Repository}\n{started}\n{json}";
        lock (_kept)
        {
            if (_kept.GetValueOrDefault((person, report.State.Id)) == row) return;
            _kept[(person, report.State.Id)] = row;
        }

        using var connection = store.Open();
        using var command = QueueStore.Command(
            connection,
            """
            INSERT INTO run_figures (person, run_id, repository, started_at, figures) VALUES ($person, $run, $repository, $started, $figures)
            ON CONFLICT (person, run_id) DO UPDATE SET repository = excluded.repository, started_at = excluded.started_at, figures = excluded.figures
            """,
            ("$person", person), ("$run", report.State.Id), ("$repository", report.Repository), ("$started", started), ("$figures", json));
        command.ExecuteNonQuery();
    }

    /// <summary>The runs of a person that began at <paramref name="since"/> or later, the oldest first.</summary>
    public IReadOnlyList<KeptRun> Of(string person, DateTimeOffset since)
    {
        using var connection = store.Open();
        using var command = QueueStore.Command(
            connection,
            "SELECT run_id, repository, started_at, figures FROM run_figures WHERE person = $person AND started_at >= $since ORDER BY started_at",
            ("$person", person), ("$since", since.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)));
        using var row = command.ExecuteReader();
        var runs = new List<KeptRun>();
        while (row.Read())
        {
            ReportedFigures? figures;
            try
            {
                figures = JsonSerializer.Deserialize<ReportedFigures>(row.GetString(3), Json.Line);
            }
            catch (JsonException)
            {
                continue;
            }

            if (figures is null) continue;
            runs.Add(new KeptRun(
                row.GetString(0),
                row.GetString(1),
                DateTimeOffset.Parse(row.GetString(2), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind),
                figures));
        }

        return runs;
    }
}

/// <summary>
/// The runs of a span of days summed, and split by the day each began on (UTC): what the page of
/// statistics and the cards of the start page show. The figures are those of `cid stats`.
/// </summary>
public sealed class Summary
{
    private Summary(IReadOnlyList<KeptRun> runs, DateOnly from, DateOnly to)
    {
        Dates = [.. Enumerable.Range(0, to.DayNumber - from.DayNumber + 1).Select(from.AddDays)];
        var days = Dates.Count;
        RunsPerDay = new int[days];
        MinorPerDay = new int[days];
        BlockingPerDay = new int[days];
        NoticedPerDay = new int[days];
        MissedPerDay = new int[days];
        foreach (var run in runs)
        {
            var day = DateOnly.FromDateTime(run.StartedAt.UtcDateTime).DayNumber - from.DayNumber;
            if (day < 0 || day >= days) continue;
            var figures = run.Figures;
            Runs++;
            if (figures.LeftOut) LeftOut++;
            else if (figures.Corrections > 0) Corrected++;
            ReviewRounds += figures.ReviewRounds;
            Minor += figures.Minor;
            Blocking += figures.Blocking;
            FaultsTried += figures.FaultsTried;
            FaultsNoticed += figures.FaultsNoticed;
            if (figures.RetestSteps is { } steps)
            {
                RetestSteps += steps;
                RetestRuns++;
            }

            LinesAdded += figures.LinesAdded ?? 0;
            LinesRemoved += figures.LinesRemoved ?? 0;
            RunsPerDay[day]++;
            MinorPerDay[day] += figures.Minor;
            BlockingPerDay[day] += figures.Blocking;
            NoticedPerDay[day] += figures.FaultsNoticed;
            MissedPerDay[day] += figures.FaultsTried - figures.FaultsNoticed;
        }
    }

    /// <summary>The last <paramref name="days"/> days, today among them.</summary>
    public static Summary OfDays(IReadOnlyList<KeptRun> runs, DateTimeOffset now, int days)
    {
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        return new Summary(runs, today.AddDays(1 - Math.Max(1, days)), today);
    }

    /// <summary>This week, from its Monday on, as `cid stats` takes a week.</summary>
    public static Summary OfThisWeek(IReadOnlyList<KeptRun> runs, DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        return new Summary(runs, today.AddDays(-(((int)today.DayOfWeek + 6) % 7)), today);
    }

    /// <summary>The days of the span, the oldest first.</summary>
    public IReadOnlyList<DateOnly> Dates { get; }

    /// <summary>The runs that ended done.</summary>
    public int Runs { get; }

    /// <summary>Those left out of the share: written to after their end, without it being told apart whether that corrected them.</summary>
    public int LeftOut { get; }

    public int Corrected { get; }

    /// <summary>The runs the share is of.</summary>
    public int Counted => Runs - LeftOut;

    public int NoCorrection => Counted - Corrected;
    public int ReviewRounds { get; }
    public int Minor { get; }
    public int Blocking { get; }
    public int Findings => Minor + Blocking;
    public int FaultsTried { get; }
    public int FaultsNoticed { get; }
    public int FaultsMissed => FaultsTried - FaultsNoticed;
    public int RetestSteps { get; }

    /// <summary>The runs that keep their retest steps: the others say nothing of them.</summary>
    public int RetestRuns { get; }

    public int LinesAdded { get; }
    public int LinesRemoved { get; }
    public int[] RunsPerDay { get; }
    public int[] MinorPerDay { get; }
    public int[] BlockingPerDay { get; }
    public int[] NoticedPerDay { get; }
    public int[] MissedPerDay { get; }

    /// <summary>A share as a whole per cent; null of nothing.</summary>
    public static int? Share(int part, int of) => of > 0 ? (int)Math.Round(100.0 * part / of, MidpointRounding.AwayFromZero) : null;
}
