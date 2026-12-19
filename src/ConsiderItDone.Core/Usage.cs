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

    /// <summary>
    /// Claude Code refuses every request until it starts anew: it is used up, and no extra credit takes
    /// over. A window that is used up while extra credit is in use is not reached: the agents work on.
    /// </summary>
    public bool Reached { get; init; }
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
        var about = Text(info, "rateLimitType");
        var blocked = Blocks(info);
        var session = Window(windows, "five_hour", blocked) ?? (about == "five_hour" ? Window(info, blocked) : null);
        var week = Window(windows, "seven_day", blocked) ?? (about == "seven_day" ? Window(info, blocked) : null);
        return session is null && week is null ? null : new PlanUsage(session, week, now);
    }

    /// <summary>
    /// The window in which Claude Code refuses every request at <paramref name="now"/>, as last reported:
    /// of two, the one that starts anew later. Null where none is.
    /// </summary>
    public (string Name, DateTimeOffset ResetsAt)? ReachedAt(DateTimeOffset now)
    {
        (string, DateTimeOffset)? reached = null;
        if (Session is { Reached: true } session && session.ResetsAt > now) reached = ("session", session.ResetsAt);
        if (Week is { Reached: true } week && week.ResetsAt > now && (reached is null || week.ResetsAt > reached.Value.Item2)) reached = ("week", week.ResetsAt);
        return reached;
    }

    /// <summary>
    /// Whether a window that a line calls rejected refuses requests: unless extra credit takes over, as
    /// Claude Code says beside it with <c>overageStatus</c> and <c>isUsingOverage</c>.
    /// </summary>
    internal static bool Blocks(JsonElement info) =>
        Text(info, "overageStatus") is not ("allowed" or "allowed_warning")
        && !(info.TryGetProperty("isUsingOverage", out var overage) && overage.ValueKind == JsonValueKind.True);

    /// <summary>"session" for the window of five hours, "week" for one of seven days; null for any other.</summary>
    internal static string? WindowName(string? rateLimitType) => rateLimitType switch
    {
        "five_hour" => "session",
        { } type when type.StartsWith("seven_day", StringComparison.Ordinal) => "week",
        _ => null,
    };

    internal static string? Text(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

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

    private static UsageWindow? Window(JsonElement windows, string name, bool blocked) =>
        windows.ValueKind == JsonValueKind.Object && windows.TryGetProperty(name, out var window) ? Window(window, blocked) : null;

    /// <summary>
    /// A window from its <c>utilization</c>, a fraction, and its <c>resetsAt</c>, in seconds since 1970;
    /// reached where its <c>status</c> is <c>rejected</c> and no extra credit takes over.
    /// </summary>
    private static UsageWindow? Window(JsonElement window, bool blocked)
    {
        if (window.ValueKind != JsonValueKind.Object
            || Number(window, "utilization") is not { } used
            || Time(window, "resetsAt") is not { } resets)
            return null;

        return new UsageWindow(used, resets) { Reached = blocked && Text(window, "status") == "rejected" };
    }

    /// <summary>A time given in seconds since 1970; null where there is none, or none that can be.</summary>
    internal static DateTimeOffset? Time(JsonElement element, string property) =>
        Number(element, property) is { } seconds && seconds >= 0 && seconds <= DateTimeOffset.MaxValue.ToUnixTimeSeconds()
            ? DateTimeOffset.FromUnixTimeSeconds((long)seconds)
            : null;

    private static double? Number(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number)
            ? number
            : null;
}

/// <summary>
/// The limit of the user's plan that an agent ran into: Claude Code refuses every request until its
/// window starts anew.
/// </summary>
/// <param name="Window">"session" for the five hours, "week" for the seven days; null where Claude Code did not say.</param>
/// <param name="ResetsAt">When the window starts anew; null where Claude Code did not say.</param>
public sealed record UsageLimit(string? Window, DateTimeOffset? ResetsAt);

/// <summary>
/// Reads the stream of an agent, line by line as the runner reads it, for whether the agent ran into
/// the limit of the plan. Claude Code says so in more than one place: a <c>rate_limit_event</c> whose
/// window is rejected, the message it writes in place of the model's (<c>"error": "rate_limit"</c>,
/// with the window and its reset), and the result (<c>"api_error": "usage_limit_reached"</c>, status
/// 429). A call taken up while the limit still holds may end with the result alone; its text is
/// the last thing to go by.
/// </summary>
public sealed class LimitWatch
{
    private bool _said;
    private string? _window;
    private DateTimeOffset? _resetsAt;

    public void Read(JsonElement line)
    {
        switch (PlanUsage.Text(line, "type"))
        {
            case "rate_limit_event" when line.TryGetProperty("rate_limit_info", out var info) && info.ValueKind == JsonValueKind.Object:
                if (PlanUsage.Text(info, "status") == "rejected" && PlanUsage.Blocks(info))
                {
                    _said = true;
                    Take(info);
                }

                break;

            case "assistant" when PlanUsage.Text(line, "error") == "rate_limit" || PlanUsage.Text(line, "api_error") == "usage_limit_reached":
                _said = true;
                if (line.TryGetProperty("api_error_params", out var parameters) && parameters.ValueKind == JsonValueKind.Object)
                {
                    if (parameters.TryGetProperty("rate_limit_info", out var about) && about.ValueKind == JsonValueKind.Object) Take(about);
                    if (PlanUsage.Text(parameters, "limit_kind") is { } kind) _window ??= kind.StartsWith("week", StringComparison.Ordinal) ? "week" : kind == "session" ? "session" : null;
                }

                break;

            case "result" when PlanUsage.Text(line, "api_error") == "usage_limit_reached"
                               || (PlanUsage.Text(line, "api_error_type") == "rate_limit_error"
                                   && line.TryGetProperty("api_error_status", out var status) && status.ValueKind == JsonValueKind.Number && status.TryGetInt32(out var code) && code == 429):
                _said = true;
                break;
        }
    }

    /// <summary>The limit the agent ran into, where its call failed over it; null for a call that did not fail, or failed over anything else.</summary>
    /// <param name="text">The text of its result, or what it wrote to its error stream.</param>
    public UsageLimit? Limit(bool failed, string text) =>
        failed && (_said || Says(text)) ? new UsageLimit(_window, _resetsAt) : null;

    /// <summary>Whether a text is Claude Code's word for a used up plan, such as "You've hit your 5-hour limit · resets 3:50pm".</summary>
    private static bool Says(string text) =>
        System.Text.RegularExpressions.Regex.IsMatch(text, @"\b(hit your (\S+ )?limit|usage limit (reached|exceeded))\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private void Take(JsonElement info)
    {
        if (PlanUsage.WindowName(PlanUsage.Text(info, "rateLimitType")) is { } window) _window = window;
        if (PlanUsage.Time(info, "resetsAt") is { } resets) _resetsAt = resets;
    }
}
