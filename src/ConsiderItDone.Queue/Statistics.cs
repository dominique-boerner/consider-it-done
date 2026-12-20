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
