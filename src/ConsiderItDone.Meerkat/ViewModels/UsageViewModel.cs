using System.Globalization;
using ConsiderItDone.Core;

namespace ConsiderItDone.Meerkat.ViewModels;

/// <summary>How much is left of a window of the plan, in the color of its bar.</summary>
public enum UsageLevel
{
    /// <summary>Below 20 % left: red.</summary>
    Danger,

    /// <summary>Below 40 % left: orange.</summary>
    Warning,

    /// <summary>From 40 % to 80 % left: blue.</summary>
    Neutral,

    /// <summary>Above 80 % left: green.</summary>
    Fine,
}

/// <summary>One window of the plan in the menu of the usage: what is left of it, as a bar, and when it starts anew.</summary>
public sealed class UsageBar : Observable
{
    private int _left = 100;
    private UsageLevel _level = UsageLevel.Fine;
    private string _resetText = "";

    /// <summary>What is left, in whole percent.</summary>
    public int Left
    {
        get => _left;
        private set
        {
            if (Set(ref _left, value)) Raise(nameof(Fill), nameof(LeftText));
        }
    }

    /// <summary>How far the bar is filled, from 0 to 1: what is left.</summary>
    public double Fill => Left / 100.0;

    /// <summary>"18% left".</summary>
    public string LeftText => string.Create(CultureInfo.InvariantCulture, $"{Left}% left");

    /// <summary>When the window starts anew, as "Resets in 42 min · 06:03" or "Resets Mon 09:00".</summary>
    public string ResetText
    {
        get => _resetText;
        private set => Set(ref _resetText, value);
    }

    public UsageLevel Level
    {
        get => _level;
        private set
        {
            if (Set(ref _level, value)) Raise(nameof(IsDanger), nameof(IsWarning), nameof(IsNeutral), nameof(IsFine));
        }
    }

    public bool IsDanger => Level == UsageLevel.Danger;
    public bool IsWarning => Level == UsageLevel.Warning;
    public bool IsNeutral => Level == UsageLevel.Neutral;
    public bool IsFine => Level == UsageLevel.Fine;

    internal void Update(int left, string resetText)
    {
        Left = left;
        Level = UsageViewModel.Level(left);
        ResetText = resetText;
    }
}

/// <summary>
/// How much of the limits of the user's Claude plan is left: the numbers /usage shows, which Claude
/// Code reports with the steps of the agents of any run, here or at a terminal. A pill next to the
/// heading shows the current session, the five hours that /usage calls "Current session"; its menu
/// shows that and the week, each with when it starts anew. Between runs the last report stands, and
/// the menu says when it came in. A window whose time is up without a newer report has started anew.
/// </summary>
public sealed class UsageViewModel : Observable
{
    private bool _isKnown;
    private bool _hasWeek;
    private bool _isOpen;
    private string _reportedText = "";
    private string _pillText = "";
    private string _pillReset = "";

    /// <summary>The current session: five hours from the first step in it.</summary>
    public UsageBar Session { get; } = new();

    /// <summary>The week.</summary>
    public UsageBar Week { get; } = new();

    /// <summary>Whether Claude Code has reported the session yet. Before that, as with a sign-in by API key, nothing is shown.</summary>
    public bool IsKnown
    {
        get => _isKnown;
        private set => Set(ref _isKnown, value);
    }

    /// <summary>Whether the week was reported; where it was not, the menu leaves it out.</summary>
    public bool HasWeek
    {
        get => _hasWeek;
        private set => Set(ref _hasWeek, value);
    }

    /// <summary>Whether the menu is open.</summary>
    public bool IsOpen
    {
        get => _isOpen;
        set => Set(ref _isOpen, value);
    }

    /// <summary>When the numbers were reported, as "Updated 05:27".</summary>
    public string ReportedText
    {
        get => _reportedText;
        private set => Set(ref _reportedText, value);
    }

    /// <summary>What is left of the session, on the pill: "18%".</summary>
    public string PillText
    {
        get => _pillText;
        private set => Set(ref _pillText, value);
    }

    /// <summary>How long until the session starts anew, on the pill: "42m", "3h 12m"; empty once it has.</summary>
    public string PillReset
    {
        get => _pillReset;
        private set
        {
            if (Set(ref _pillReset, value)) Raise(nameof(HasPillReset));
        }
    }

    public bool HasPillReset => PillReset.Length > 0;

    /// <summary>The color of a bar, by the whole percent left it shows.</summary>
    public static UsageLevel Level(int left) => left switch
    {
        < 20 => UsageLevel.Danger,
        < 40 => UsageLevel.Warning,
        <= 80 => UsageLevel.Neutral,
        _ => UsageLevel.Fine,
    };

    /// <summary>Takes the last report, or null where there is none. Called with every read of the disk, so the times move on.</summary>
    public void Apply(PlanUsage? usage, DateTimeOffset now)
    {
        if (usage?.Session is { } session)
        {
            var over = now >= session.ResetsAt;
            Session.Update(over ? 100 : session.Left, over ? $"Reset at {Clock(session.ResetsAt)}" : $"Resets in {Long(session.ResetsAt - now)} · {Clock(session.ResetsAt)}");
            PillText = string.Create(CultureInfo.InvariantCulture, $"{Session.Left}%");
            PillReset = over ? "" : Short(session.ResetsAt - now);
        }

        if (usage?.Week is { } week)
        {
            var over = now >= week.ResetsAt;
            Week.Update(over ? 100 : week.Left, $"{(over ? "Reset" : "Resets")} {Day(week.ResetsAt)}");
        }

        ReportedText = usage is null ? "" : Reported(usage.ReportedAt, now);
        HasWeek = usage?.Week is not null;
        IsKnown = usage?.Session is not null;
        if (!IsKnown) IsOpen = false;
    }

    /// <summary>The minutes until a time, a minute begun counted whole: what is left of the last minute is still a minute.</summary>
    private static int Minutes(TimeSpan left) => Math.Max(0, (int)Math.Ceiling(left.TotalMinutes));

    /// <summary>"42m", "3h 12m"; a full hour as "2h".</summary>
    private static string Short(TimeSpan left)
    {
        var minutes = Minutes(left);
        return minutes < 60 ? $"{minutes}m" : minutes % 60 == 0 ? $"{minutes / 60}h" : $"{minutes / 60}h {minutes % 60}m";
    }

    /// <summary>"42 min", "3 h 12 min".</summary>
    private static string Long(TimeSpan left)
    {
        var minutes = Minutes(left);
        return minutes < 60 ? $"{minutes} min" : minutes % 60 == 0 ? $"{minutes / 60} h" : $"{minutes / 60} h {minutes % 60} min";
    }

    /// <summary>"06:03", in local time.</summary>
    private static string Clock(DateTimeOffset time) => time.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);

    /// <summary>"Mon 09:00", in local time.</summary>
    private static string Day(DateTimeOffset time) => time.ToLocalTime().ToString("ddd HH:mm", CultureInfo.InvariantCulture);

    /// <summary>"Updated 05:27" today, then with the day: "Updated yesterday 23:10", "Updated Mon 09:00", "Updated 3 Dec".</summary>
    private static string Reported(DateTimeOffset time, DateTimeOffset now)
    {
        var local = time.ToLocalTime();
        var today = now.ToLocalTime().Date;
        if (local.Date >= today) return $"Updated {Clock(time)}";
        if (local.Date == today.AddDays(-1)) return $"Updated yesterday {Clock(time)}";
        return local.Date > today.AddDays(-7) ? $"Updated {Day(time)}" : $"Updated {local.ToString("d MMM", CultureInfo.InvariantCulture)}";
    }
}
