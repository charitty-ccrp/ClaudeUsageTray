using ClaudeUsageTray.Models;
using ClaudeUsageTray.Services;
using ClaudeUsageTray.Utilities;

namespace ClaudeUsageTray.UI;

internal enum StatusTone { None, Info, Warning, Error }

/// <param name="Elapsed">Share of the window's time already gone (0..1) for the bar's time marker; null when unknown.</param>
/// <param name="Ahead">Used faster than time passes: the marker is drawn as a warning.</param>
internal sealed record WindowRow(string Key, string Label, int Percent, UsageLevel Level, string Detail,
    double? Elapsed = null, bool Ahead = false);

/// <summary>Everything the popup paints, as plain text/numbers, so the panel has no logic and the content is testable.</summary>
internal sealed record PanelModel(
    string Title,
    string Badge,
    WindowRow? Primary,
    string? BurnLine,
    bool BurnWarn,
    IReadOnlyList<WindowRow> Others,
    string? Status,
    StatusTone Tone,
    string Footer,
    string Summary)
{
    /// <summary>Changes exactly when something visible changes; lets the panel skip identical repaints.</summary>
    public string Signature { get; init; } = string.Empty;

    /// <summary>One-or-two-word problem description for the compact overlay, which has no room for the long status text.</summary>
    public string? ShortStatus { get; init; }

    public bool IsStale { get; init; }

    /// <summary>"≈ 61% (est.) ..." under the 5-hour bar between real polls; null when off or there is nothing to add.</summary>
    public string? EstimateLine { get; init; }

    /// <summary>Show the "Sign in" button: Claude Code's login is gone, missing, or about to run out.</summary>
    public bool NeedsSignIn { get; init; }
}

internal static class PanelModelBuilder
{
    public static PanelModel Build(UsageState state, DateTimeOffset now, BurnRateTracker tracker, string badge,
        int? credentialAgeDays, bool refreshing, int? estimatePercent = null, TimeSpan? loginExpiresIn = null, bool signingIn = false)
    {
        WindowRow? primary = null;
        var others = new List<WindowRow>();
        string? burn = null;
        var burnWarn = false;

        if (state.Snapshot is { } snapshot)
        {
            foreach (var window in snapshot.Windows)
            {
                var percent = UsageMath.DisplayUtilization(window.Entry.Utilization);
                var level = UsageColor.Classify(percent);

                var elapsed = UsagePace.Elapsed(window.Key, window.Entry.ResetsAt, now);
                var ahead = UsagePace.IsAhead(window.Key, window.Entry, now);

                if (window.Key == UsageSnapshot.FiveHourKey)
                    primary = new WindowRow(window.Key, window.Label, percent, level, UsageText.PrimaryDetail(state, now), elapsed, ahead);
                else
                    others.Add(new WindowRow(window.Key, window.Label, percent, level,
                        UsageText.WindowDetail(window.Entry, now, state.IsStale ? null : UsagePace.RunsOutAt(window.Key, window.Entry, now)),
                        elapsed, ahead));
            }

            var projection = tracker.Current(UsageSnapshot.FiveHourKey, now, snapshot.FiveHour);
            (burn, burnWarn) = UsageText.BurnLine(snapshot.FiveHour, now, projection, state.IsStale);
        }

        var (status, tone) = signingIn ? (UsageText.SigningIn, StatusTone.Info) : Status(state, credentialAgeDays, loginExpiresIn);
        var footer = Footer(state, now, refreshing);
        var title = UsageText.PlanTitle(state);

        var model = new PanelModel(title, badge, primary, burn, burnWarn, others, status, tone, footer,
            Summary(title, primary, others))
        {
            ShortStatus = state.Error == UsageErrorKind.None || state.IsQuietFailure ? null : UsageText.ShortError(state.Error),
            IsStale = state.IsStale && !state.IsQuietFailure,
            EstimateLine = primary is null ? null : UsageText.EstimateLine(primary.Percent, estimatePercent),
            NeedsSignIn = (state.Error is UsageErrorKind.SignedOut or UsageErrorKind.CredentialUnavailable && !state.IsQuietFailure)
                          || UsageText.LoginExpiresSoon(loginExpiresIn),
        };
        return model with { Signature = Sign(model) };
    }

    public static (string? Text, StatusTone Tone) Status(UsageState state, int? credentialAgeDays, TimeSpan? loginExpiresIn = null)
    {
        if (state.Error != UsageErrorKind.None && !state.IsQuietFailure)
        {
            var text = string.IsNullOrWhiteSpace(state.ErrorMessage) ? UsageText.LongError(state.Error) : state.ErrorMessage;
            if (state.Snapshot is { } snapshot)
                text += $" Last good value: {UsageMath.DisplayUtilization(snapshot.FiveHour.Utilization)}%";
            return (text, StatusTone.Error);
        }
        if (state.Snapshot is null) return ("Waiting for first update...", StatusTone.Info);
        if (credentialAgeDays is >= 25)
            return ($"Credential saved {credentialAgeDays} days ago and may expire soon.", StatusTone.Warning);
        if (UsageText.LoginExpiresSoon(loginExpiresIn))
            return (UsageText.LoginExpiryWarning(loginExpiresIn!.Value), StatusTone.Warning);
        return (null, StatusTone.None);
    }

    public static string Footer(UsageState state, DateTimeOffset now, bool refreshing)
    {
        if (refreshing) return "Refreshing...";

        var head = state.LastSuccessfulUpdate is { } at
            ? (state.IsStale && !state.IsQuietFailure ? $"Last update {TimeFormatter.FormatClock(at)} (last known value)" : $"Updated {TimeFormatter.FormatClock(at)}")
            : "No data yet";

        if (state.NextAttemptAt is { } next)
        {
            var wait = next - now;
            var verb = state.Error == UsageErrorKind.None ? "next" : "retry";
            head += wait > TimeSpan.Zero ? $" · {verb} in {UsageText.Countdown(wait)}" : " · refreshing soon";
        }
        else if (state.Error is UsageErrorKind.Authentication or UsageErrorKind.NotConfigured or UsageErrorKind.SignedOut)
        {
            head += " · waiting for you";
        }
        return head;
    }

    private static string Summary(string title, WindowRow? primary, IReadOnlyList<WindowRow> others)
    {
        var parts = new List<string> { title };
        if (primary is not null) parts.Add($"5-hour session {primary.Percent} percent. {primary.Detail}");
        parts.AddRange(others.Select(o => $"{o.Label.ToLowerInvariant()} {o.Percent} percent. {o.Detail}"));
        return string.Join(". ", parts);
    }

    private static string Sign(PanelModel m)
    {
        // the time marker moves slowly: whole percent steps are enough to repaint
        static string Row(WindowRow? r) => r is null ? "-" : $"{r.Key}:{r.Percent}:{r.Level}:{r.Detail}:{(int?)(r.Elapsed * 100)}:{r.Ahead}";
        return string.Join('', m.Title, m.Badge, Row(m.Primary), m.BurnLine, m.BurnWarn, string.Join('', m.Others.Select(Row)),
            m.Status, m.Tone, m.Footer, m.ShortStatus, m.IsStale, m.EstimateLine, m.NeedsSignIn);
    }
}
