using System.Text.Json;
using ConsiderItDone.Core;

namespace ConsiderItDone.Tests;

public sealed class UsageTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "cid-tests", Guid.NewGuid().ToString("N")[..8]);
    private readonly RunStore _store;

    public UsageTests()
    {
        _store = new RunStore(Path.Combine(_root, "home"));
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>A line as Claude Code writes it into the stream of an agent, with a step of it.</summary>
    private const string Event = """
        {"type":"rate_limit_event","rate_limit_info":{"status":"allowed","resetsAt":1797691800,"rateLimitType":"five_hour","overageStatus":"allowed","overageResetsAt":1798761600,"isUsingOverage":false,"unifiedWindows":{"five_hour":{"utilization":0.82,"resetsAt":1797691800,"status":"allowed"},"seven_day":{"utilization":0.16,"resetsAt":1798250400,"status":"allowed"}},"usageScopes":{"others":{"264d05e766ec":{"utilization":0,"resets_at":1798250400,"at_limit":false}}}},"uuid":"1c59ad19-77a4-4e30-9e51-cf54d1c76212","session_id":"103466a2-cbd0-4cb4-89fa-2a4a6a3d1950"}
        """;

    private static readonly DateTimeOffset Now = new(2026, 12, 19, 10, 34, 17, TimeSpan.Zero);

    private static PlanUsage? Read(string line, DateTimeOffset? now = null)
    {
        using var document = JsonDocument.Parse(line);
        return PlanUsage.FromEvent(document.RootElement, now ?? Now);
    }

    [Fact]
    public void A_rate_limit_event_says_how_much_of_the_session_and_the_week_is_left_and_when_they_start_anew()
    {
        var usage = Read(Event);

        Assert.NotNull(usage);
        Assert.Equal(Now, usage.ReportedAt);
        Assert.Equal(0.82, usage.Session!.Used, 3);
        Assert.Equal(18, usage.Session.Left);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1797691800), usage.Session.ResetsAt);
        Assert.Equal(84, usage.Week!.Left);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1798250400), usage.Week.ResetsAt);

        // What is left is a whole percent from 0 to 100, also where more than the limit was used.
        Assert.Equal(0, new UsageWindow(1.03, Now).Left);
        Assert.Equal(100, new UsageWindow(0, Now).Left);
        Assert.Equal(59, new UsageWindow(0.41, Now).Left);
    }

    [Fact]
    public void Without_the_windows_of_the_plan_the_window_the_line_is_about_is_taken()
    {
        var session = Read("""
            {"type":"rate_limit_event","rate_limit_info":{"status":"allowed_warning","resetsAt":1797090000,"rateLimitType":"five_hour","utilization":0.93,"surpassedThreshold":0.9}}
            """);

        Assert.Equal(7, session!.Session!.Left);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1797090000), session.Session.ResetsAt);
        Assert.Null(session.Week);

        // The same for the week, where the line is about the week.
        var week = Read("""
            {"type":"rate_limit_event","rate_limit_info":{"status":"allowed_warning","resetsAt":1798250400,"rateLimitType":"seven_day","utilization":0.76,"surpassedThreshold":0.75}}
            """);

        Assert.Null(week!.Session);
        Assert.Equal(24, week.Week!.Left);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1798250400), week.Week.ResetsAt);

        // A window the line names does not stand in for another.
        Assert.Null(Read("""
            {"type":"rate_limit_event","rate_limit_info":{"status":"allowed","resetsAt":1798250400,"rateLimitType":"seven_day_opus","utilization":0.5}}
            """));
    }

    [Fact]
    public void The_runner_hands_what_a_line_reports_to_where_it_is_kept_and_works_on_where_that_fails()
    {
        var kept = new List<PlanUsage>();
        using (var report = JsonDocument.Parse(Event))
            PlanUsage.Report(report.RootElement, kept.Add, Now);

        Assert.Equal(18, Assert.Single(kept).Session!.Left);
        Assert.Equal(84, kept[0].Week!.Left);
        Assert.Equal(Now, kept[0].ReportedAt);

        // Other lines report nothing, and nothing is handed on.
        using (var other = JsonDocument.Parse("""{"type":"assistant","message":{"content":[]}}"""))
            PlanUsage.Report(other.RootElement, kept.Add, Now);
        using (var none = JsonDocument.Parse("""{"type":"rate_limit_event","rate_limit_info":{"status":"allowed"}}"""))
            PlanUsage.Report(none.RootElement, kept.Add, Now);
        Assert.Single(kept);

        // A disk that cannot be written does not end the run, and a runner that keeps nothing reads the line all the same.
        using var line = JsonDocument.Parse(Event);
        var tried = 0;
        PlanUsage.Report(line.RootElement, _ =>
        {
            tried++;
            throw new IOException("The disk is full.");
        }, Now);
        PlanUsage.Report(line.RootElement, _ =>
        {
            tried++;
            throw new UnauthorizedAccessException("Access is denied.");
        }, Now);
        PlanUsage.Report(line.RootElement, null, Now);
        Assert.Equal(2, tried);
    }

    [Fact]
    public async Task The_runner_of_an_agent_keeps_what_Claude_Code_reports_with_its_steps()
    {
        // Claude Code, played: with the step of the agent it reports the limits of the plan, then the result.
        var claude = PlayedClaude(Path.Combine(_root, "claude"), Event, """{"type":"result","subtype":"success","is_error":false,"result":"done","total_cost_usd":0}""");
        var work = Directory.CreateDirectory(Path.Combine(_root, "work")).FullName;
        var log = Path.Combine(_root, "logs", "analysis.jsonl");
        var runner = new ClaudeCodeRunner(new CidConfig { ClaudePath = claude }, _store.SaveUsage);

        var result = await runner.RunAsync(
            new AgentRequest
            {
                Name = "analysis",
                Prompt = "What should be done?",
                WorkingDirectory = work,
                JsonSchema = "{}",
                SessionId = Guid.NewGuid().ToString(),
                LogPath = log,
            },
            _ => { },
            CancellationToken.None);

        Assert.True(result.Ok, result.Error);
        var kept = _store.LoadUsage();
        Assert.Equal(18, kept!.Session!.Left);
        Assert.Equal(84, kept.Week!.Left);

        // The line stays in the log of the agent as it came.
        Assert.Contains("\"rate_limit_event\"", File.ReadAllText(log));
    }

    /// <summary>
    /// Claude Code, played by a script at <c>claude_path</c>: it writes the lines given as its stream,
    /// whatever it is asked, and ends once its stdin is closed, as Claude Code does with the result.
    /// </summary>
    private static string PlayedClaude(string folder, params string[] lines)
    {
        Directory.CreateDirectory(folder);
        if (OperatingSystem.IsWindows())
        {
            var batch = Path.Combine(folder, "claude.cmd");
            File.WriteAllLines(batch, ["@echo off", .. lines.Select(line => "echo " + line), "more >nul"]);
            return batch;
        }

        var script = Path.Combine(folder, "claude");
        File.WriteAllLines(script, ["#!/bin/sh", .. lines.Select(line => $"printf '%s\\n' '{line}'"), "cat >/dev/null"]);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return script;
    }

    [Theory]
    [InlineData("""{"type":"assistant","message":{"content":[]}}""")]
    [InlineData("""{"type":"result","result":"done","total_cost_usd":0.2}""")]
    [InlineData("""{"type":"system","subtype":"init"}""")]
    [InlineData("""{"type":"rate_limit_event"}""")]
    // A sign-in by API key has no limits of a plan: the line says nothing of a window.
    [InlineData("""{"type":"rate_limit_event","rate_limit_info":{"status":"allowed","isUsingOverage":false}}""")]
    [InlineData("""{"type":"rate_limit_event","rate_limit_info":{"status":"allowed","unifiedWindows":{}}}""")]
    [InlineData("""{"type":"rate_limit_event","rate_limit_info":{"unifiedWindows":{"five_hour":{"utilization":"much","resetsAt":1797090000}}}}""")]
    public void Any_other_line_reports_nothing(string line) => Assert.Null(Read(line));

    [Fact]
    public void What_was_reported_is_read_back_as_it_was_kept()
    {
        Assert.Null(_store.LoadUsage());

        var usage = Read(Event)!;
        _store.SaveUsage(usage);

        Assert.True(File.Exists(_store.UsagePath));
        Assert.Equal(Path.Combine(_store.Home, "usage.json"), _store.UsagePath);
        Assert.Equal(usage, _store.LoadUsage());
        Assert.Empty(Directory.GetFiles(_store.Home, "*.tmp"));
    }

    [Fact]
    public void The_newest_report_stands_and_a_window_it_leaves_out_keeps_what_was_known()
    {
        var usage = Read(Event)!;
        _store.SaveUsage(usage);

        // A report that comes in late, from an agent that read it before, changes nothing.
        _store.SaveUsage(new PlanUsage(new UsageWindow(0.5, usage.Session!.ResetsAt), null, Now.AddMinutes(-1)));
        Assert.Equal(usage, _store.LoadUsage());

        // One with only the session keeps the week.
        var later = new PlanUsage(new UsageWindow(0.9, usage.Session.ResetsAt), null, Now.AddMinutes(2));
        _store.SaveUsage(later);
        Assert.Equal(later with { Week = usage.Week }, _store.LoadUsage());

        // And one with only the week keeps the session.
        var week = new PlanUsage(null, new UsageWindow(0.3, usage.Week!.ResetsAt), Now.AddMinutes(3));
        _store.SaveUsage(week);
        Assert.Equal(week with { Session = later.Session }, _store.LoadUsage());
    }

    [Fact]
    public void A_broken_file_reads_as_no_report_and_is_written_anew()
    {
        Directory.CreateDirectory(_store.Home);
        File.WriteAllText(_store.UsagePath, "{\"session\": {\"used\": 0.4");
        Assert.Null(_store.LoadUsage());

        var usage = Read(Event)!;
        _store.SaveUsage(usage);
        Assert.Equal(usage, _store.LoadUsage());
    }

    /// <summary>What Claude Code wrote when the plan was used up, as a run kept it: in data/, with ids and paths left out.</summary>
    private static List<JsonElement> Stream(string name) =>
        File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "Data", name))
            .Select(line => JsonDocument.Parse(line).RootElement.Clone())
            .ToList();

    [Fact]
    public void The_limit_of_the_session_is_read_from_what_Claude_Code_wrote_when_the_plan_was_used_up()
    {
        var lines = Stream("usage-limit.jsonl");
        var now = DateTimeOffset.FromUnixTimeSeconds(1797691800).AddHours(-3);
        var resets = DateTimeOffset.FromUnixTimeSeconds(1797691800);

        // A used up window while extra credit is in use stops nothing: the agent worked on after this line.
        var overage = new LimitWatch();
        overage.Read(lines[0]);
        Assert.Null(overage.Limit(true, "Something else went wrong."));
        Assert.False(PlanUsage.FromEvent(lines[0], now)!.Session!.Reached);

        // Once the credit is used up as well, the window is reached until it starts anew, and the week is not.
        var reached = PlanUsage.FromEvent(lines[1], now)!;
        Assert.Equal((true, false), (reached.Session!.Reached, reached.Week!.Reached));
        Assert.Equal(("session", resets), reached.ReachedAt(now));
        Assert.Null(reached.ReachedAt(resets));

        var watch = new LimitWatch();
        foreach (var line in lines) watch.Read(line);
        Assert.Null(watch.Limit(false, ""));
        Assert.Equal(new UsageLimit("session", resets), watch.Limit(true, lines[3].GetProperty("result").GetString()!));
    }

    [Fact]
    public void A_call_refused_before_it_reported_anything_is_known_by_its_result_or_its_text_alone()
    {
        var watch = new LimitWatch();
        foreach (var line in Stream("usage-limit-again.jsonl")) watch.Read(line);
        Assert.Equal(new UsageLimit(null, null), watch.Limit(true, ""));

        Assert.Equal(new UsageLimit(null, null), new LimitWatch().Limit(true, "You've hit your 5-hour limit · resets 3:50pm (Europe/Berlin)"));
        Assert.Equal(new UsageLimit(null, null), new LimitWatch().Limit(true, "Claude AI usage limit reached|1797691800"));
        Assert.Null(new LimitWatch().Limit(true, "API Error: 500 Internal server error"));
        Assert.Null(new LimitWatch().Limit(true, "The limit of 8 hours for this task was hit."));
    }

    [Fact]
    public void Of_two_windows_reached_the_one_that_starts_anew_later_holds_and_a_used_up_one_is_not_reached_by_itself()
    {
        var now = new DateTimeOffset(2026, 12, 19, 13, 0, 0, TimeSpan.Zero);
        var both = new PlanUsage(new UsageWindow(1, now.AddHours(2)) { Reached = true }, new UsageWindow(1, now.AddDays(2)) { Reached = true }, now);
        Assert.Equal(("week", now.AddDays(2)), both.ReachedAt(now));
        Assert.Null(both.ReachedAt(now.AddDays(2)));

        var session = both with { Week = new UsageWindow(0.4, now.AddDays(2)) };
        Assert.Equal(("session", now.AddHours(2)), session.ReachedAt(now));
        Assert.Null(new PlanUsage(new UsageWindow(1, now.AddHours(2)), null, now).ReachedAt(now));

        // usage.json keeps it, for the runs of other processes.
        _store.SaveUsage(both);
        Assert.Equal(("week", now.AddDays(2)), _store.LoadUsage()!.ReachedAt(now));
    }
}
