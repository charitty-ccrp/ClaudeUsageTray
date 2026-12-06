using ClaudeUsageTray.Models;

namespace ClaudeUsageTray.Utilities;

/// <summary>
/// Usage compared with time: how far through its window a limit is, and when it runs out at the average pace so far.
/// Works for windows whose length is known from the key (5-hour, weekly); everything else returns null.
/// </summary>
public static class UsagePace
{
    /// <summary>Too early in a window to extrapolate: a few minutes of use would project wildly.</summary>
    public const double MinElapsedForForecast = 0.05;

    public static TimeSpan? WindowLength(string key) =>
        key == UsageSnapshot.FiveHourKey ? TimeSpan.FromHours(5)
        : key.StartsWith("seven_day", StringComparison.Ordinal) || key.StartsWith("limit_weekly", StringComparison.Ordinal) ? TimeSpan.FromDays(7)
        : null;

    /// <summary>Share of the window already gone, 0..1; null when the length or reset time is unknown.</summary>
    public static double? Elapsed(string key, DateTimeOffset? resetsAt, DateTimeOffset now) =>
        resetsAt is { } reset && WindowLength(key) is { } length ? Math.Clamp(1 - (reset - now) / length, 0, 1) : null;

    /// <summary>True when more is used than time has passed (on course to run out early).</summary>
    public static bool IsAhead(string key, UsageEntry entry, DateTimeOffset now) =>
        Elapsed(key, entry.ResetsAt, now) is { } elapsed && entry.Utilization > elapsed * 100;

    /// <summary>When the window runs out if use continues at its average pace so far; null if it lasts until the reset.</summary>
    public static DateTimeOffset? RunsOutAt(string key, UsageEntry entry, DateTimeOffset now)
    {
        if (entry.ResetsAt is not { } reset || WindowLength(key) is not { } length ||
            Elapsed(key, reset, now) is not { } elapsed || elapsed < MinElapsedForForecast || entry.Utilization <= 0)
            return null;
        if (entry.Utilization >= 100) return now;
        var fullAtFraction = elapsed * 100 / entry.Utilization;
        return fullAtFraction >= 1 ? null : reset - length + length * fullAtFraction;
    }
}
