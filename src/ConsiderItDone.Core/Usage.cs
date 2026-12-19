using System.Text.Json;
using System.Text.Json.Serialization;

namespace ConsiderItDone.Core;

/// <summary>
/// One window of the limits of the user's Claude plan: the current session of five hours, or the
/// week. How much of it is used, and when it starts anew.
/// </summary>
/// <param name="Used">The part of it used, from 0 to 1, as Claude Code reports it.</param>
/// <param name="ResetsAt">When it starts anew, with nothing of it used.</param>
public sealed record UsageWindow(double Used, DateTimeOffset ResetsAt)
{
    /// <summary>What is left of it, in whole percent from 0 to 100.</summary>
    [JsonIgnore]
    public int Left => (int)Math.Clamp(Math.Round((1 - Used) * 100, MidpointRounding.AwayFromZero), 0, 100);
}

/// <summary>
/// How much of the limits of the user's Claude plan is used: the numbers /usage shows as "Current
/// session" and "Current week". Claude Code reports them with the steps of an agent, as percentages,
/// not as tokens. A window it did not report is null.
/// </summary>
/// <param name="ReportedAt">When Claude Code reported them.</param>
public sealed record PlanUsage(UsageWindow? Session, UsageWindow? Week, DateTimeOffset ReportedAt)
{
    /// <summary>
    /// The limits a line of the stream of an agent reports: one of type <c>rate_limit_event</c>, which
    /// Claude Code writes as the agent works. Null for any other line, and for one without a window of
    /// the plan, as with a sign-in by API key, which has no plan limits.
    /// </summary>
    /// <param name="now">When the line was read: the time of the report.</param>
    public static PlanUsage? FromEvent(JsonElement root, DateTimeOffset now)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("type", out var type) || type.ValueKind != JsonValueKind.String || type.GetString() != "rate_limit_event"
            || !root.TryGetProperty("rate_limit_info", out var info) || info.ValueKind != JsonValueKind.Object)
            return null;

        // Each window of the plan on its own. Where those are not there, the one the line is about.
        var windows = info.TryGetProperty("unifiedWindows", out var unified) && unified.ValueKind == JsonValueKind.Object ? unified : default;
        var about = info.TryGetProperty("rateLimitType", out var kind) && kind.ValueKind == JsonValueKind.String ? kind.GetString() : null;
        var session = Window(windows, "five_hour") ?? (about == "five_hour" ? Window(info) : null);
        var week = Window(windows, "seven_day") ?? (about == "seven_day" ? Window(info) : null);
        return session is null && week is null ? null : new PlanUsage(session, week, now);
    }

    /// <summary>
    /// Hands what a line of the stream of an agent reports of the limits of the plan to where it is
    /// kept, as the runner of the agent reads the line. A line that reports nothing, or a runner that
    /// keeps nothing, does nothing. Where the report cannot be written, the agent works on: the next
    /// step reports again.
    /// </summary>
    /// <param name="line">A line of the stream of the agent.</param>
    /// <param name="sink">Where the report goes, such as <see cref="RunStore.SaveUsage"/>; null to keep nothing.</param>
    /// <param name="now">When the line was read: the time of the report.</param>
    public static void Report(JsonElement line, Action<PlanUsage>? sink, DateTimeOffset now)
    {
        if (sink is null || FromEvent(line, now) is not { } report) return;
        try
        {
            sink(report);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A run does not fail over this.
        }
    }

    private static UsageWindow? Window(JsonElement windows, string name) =>
        windows.ValueKind == JsonValueKind.Object && windows.TryGetProperty(name, out var window) ? Window(window) : null;

    /// <summary>A window from its <c>utilization</c>, a fraction, and its <c>resetsAt</c>, in seconds since 1970.</summary>
    private static UsageWindow? Window(JsonElement window)
    {
        if (window.ValueKind != JsonValueKind.Object
            || Number(window, "utilization") is not { } used
            || Number(window, "resetsAt") is not { } seconds
            || seconds < 0 || seconds > DateTimeOffset.MaxValue.ToUnixTimeSeconds())
            return null;

        return new UsageWindow(used, DateTimeOffset.FromUnixTimeSeconds((long)seconds));
    }

    private static double? Number(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number)
            ? number
            : null;
}
