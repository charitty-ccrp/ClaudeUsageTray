using ClaudeUsageTray.Models;
using ClaudeUsageTray.Utilities;

namespace ClaudeUsageTray.Services;

public sealed record UsageNotification(
    string WindowKey, string Label, int Percent, UsageLevel Level, bool IsReset, DateTimeOffset? ResetsAt);

/// <summary>
/// Decides which alerts to raise. Reuses UsageColor thresholds so alerts match the icon colour. Alerts only fire when
/// a window's level goes UP, never on the first reading (that becomes a silent baseline), never for stale/failed data,
/// and a reset is announced only if the user had been warned about that window.
/// </summary>
public sealed class NotificationPolicy
{
    private static readonly TimeSpan ResetTolerance = TimeSpan.FromMinutes(2);
    private const double DropThreshold = 20; // a real reset falls to ~0; a few points down is not a reset

    private sealed class Track
    {
        public DateTimeOffset? ResetsAt;
        public UsageLevel Notified;
        public double LastUtilization;
    }

    private readonly Dictionary<string, Track> _tracks = [];

    public IReadOnlyList<UsageNotification> Evaluate(UsageState state)
    {
        var result = new List<UsageNotification>();
        if (state.Snapshot is null || state.IsStale || state.Error != UsageErrorKind.None) return result;

        foreach (var window in state.Snapshot.Windows)
        {
            var entry = window.Entry;
            var percent = UsageMath.DisplayUtilization(entry.Utilization);
            var level = UsageColor.Classify(percent);

            if (!_tracks.TryGetValue(window.Key, out var track))
            {
                _tracks[window.Key] = new Track { ResetsAt = entry.ResetsAt, Notified = level, LastUtilization = entry.Utilization };
                continue;
            }

            var windowReset = ResetTimeChanged(track.ResetsAt, entry.ResetsAt) ||
                              entry.Utilization < track.LastUtilization - DropThreshold;

            if (windowReset)
            {
                if (track.Notified >= UsageLevel.Warning)
                    result.Add(new UsageNotification(window.Key, window.Label, percent, level, true, entry.ResetsAt));
                track.Notified = level;
            }
            else if (level > track.Notified)
            {
                result.Add(new UsageNotification(window.Key, window.Label, percent, level, false, entry.ResetsAt));
                track.Notified = level;
            }
            else if (level < track.Notified)
            {
                track.Notified = level; // allow the same level to alert again if usage climbs back
            }

            track.ResetsAt = entry.ResetsAt;
            track.LastUtilization = entry.Utilization;
        }
        return result;
    }

    private static bool ResetTimeChanged(DateTimeOffset? previous, DateTimeOffset? current) =>
        previous is { } a && current is { } b && (a - b).Duration() > ResetTolerance;
}

/// <summary>Applies the user's notification choices (which levels, resets, quiet hours) on top of NotificationPolicy.</summary>
public static class NotificationFilter
{
    public static IReadOnlyList<UsageNotification> Apply(IReadOnlyList<UsageNotification> alerts, AppConfig config, DateTime localNow,
        DateTimeOffset? now = null)
    {
        if (!config.NotificationsEnabled || InQuietHours(config, localNow)) return [];
        var utcNow = now ?? DateTimeOffset.UtcNow;
        return alerts.Where(a => a.IsReset ? config.NotifyReset : a.Level switch
        {
            UsageLevel.Warning => config.NotifyWarning && (!config.NotifyOnlyWhenAhead || IsAheadOfPace(a, utcNow)),
            UsageLevel.High => config.NotifyHigh && (!config.NotifyOnlyWhenAhead || IsAheadOfPace(a, utcNow)),
            UsageLevel.Critical => config.NotifyCritical, // 95% always matters, whatever the pace
            _ => false,
        }).ToArray();
    }

    /// <summary>
    /// True when more of the window is used than time has passed (e.g. 70% used 2 hours into a 5-hour window, 40%),
    /// i.e. it will run out early at this pace. Unknown window length or reset time: true, so nothing is hidden by guessing.
    /// </summary>
    public static bool IsAheadOfPace(UsageNotification alert, DateTimeOffset now) =>
        UsagePace.Elapsed(alert.WindowKey, alert.ResetsAt, now) is not { } elapsed || alert.Percent > elapsed * 100;

    public static bool InQuietHours(AppConfig config, DateTime localNow)
    {
        if (!config.QuietHoursEnabled || config.QuietStartHour == config.QuietEndHour) return false;
        var hour = localNow.Hour;
        return config.QuietStartHour < config.QuietEndHour
            ? hour >= config.QuietStartHour && hour < config.QuietEndHour
            : hour >= config.QuietStartHour || hour < config.QuietEndHour; // wraps past midnight
    }
}

/// <summary>
/// Alerts raised while the user is away from the PC, kept until they are back so none is missed. Only the latest alert
/// per window is kept: a reset that followed a warning replaces it.
/// </summary>
public sealed class AwayAlertHold
{
    /// <summary>No keyboard or mouse input for this long counts as away.</summary>
    public static readonly TimeSpan AwayAfter = TimeSpan.FromMinutes(5);

    private readonly Dictionary<string, UsageNotification> _held = [];

    public int Count => _held.Count;

    public void Hold(IEnumerable<UsageNotification> alerts)
    {
        foreach (var alert in alerts) _held[alert.WindowKey] = alert;
    }

    /// <summary>Everything held, in the order first held, and empties the hold.</summary>
    public IReadOnlyList<UsageNotification> Release()
    {
        var all = _held.Values.ToArray();
        _held.Clear();
        return all;
    }
}
