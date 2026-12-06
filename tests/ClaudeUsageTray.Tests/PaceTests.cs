using ClaudeUsageTray.Models;
using ClaudeUsageTray.Services;
using ClaudeUsageTray.UI;
using ClaudeUsageTray.Utilities;

namespace ClaudeUsageTray.Tests;

public class UsagePaceTests
{
    private static readonly DateTimeOffset Now = new(2026, 9, 19, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Elapsed_is_the_share_of_the_window_gone()
    {
        Assert.Equal(0.6, UsagePace.Elapsed("five_hour", Now.AddHours(2), Now)!.Value, 6);
        Assert.Equal(0.5, UsagePace.Elapsed("seven_day", Now.AddDays(3.5), Now)!.Value, 6);
        Assert.Equal(0.5, UsagePace.Elapsed("limit_weekly_fable", Now.AddDays(3.5), Now)!.Value, 6);
        Assert.Null(UsagePace.Elapsed("extra_usage", Now.AddDays(3), Now));
        Assert.Null(UsagePace.Elapsed("five_hour", null, Now));
    }

    [Fact]
    public void Runs_out_only_when_the_average_pace_beats_the_reset()
    {
        // half the week gone, 80% used: full at 0.5 * 100 / 80 = 62.5% of the week
        var reset = Now.AddDays(3.5);
        var fast = UsagePace.RunsOutAt("seven_day", new UsageEntry(80, reset), Now);
        Assert.Equal(reset - TimeSpan.FromDays(7) + TimeSpan.FromDays(7 * 0.625), fast);

        Assert.Null(UsagePace.RunsOutAt("seven_day", new UsageEntry(40, reset), Now)); // lasts
        Assert.Null(UsagePace.RunsOutAt("seven_day", new UsageEntry(80, Now.AddDays(6.9)), Now)); // too early to tell
        Assert.Null(UsagePace.RunsOutAt("extra_usage", new UsageEntry(80, reset), Now));
        Assert.True(UsagePace.IsAhead("seven_day", new UsageEntry(80, reset), Now));
        Assert.False(UsagePace.IsAhead("seven_day", new UsageEntry(40, reset), Now));
    }

    [Fact]
    public void Weekly_rows_say_when_they_run_out_and_carry_the_time_marker()
    {
        var reset = Now.AddDays(3.5);
        var usage = new UsageResponse(new UsageEntry(10, Now.AddHours(4)), new UsageEntry(80, reset), null, null);
        var state = new UsageState(new UsageSnapshot(usage, Now), false, UsageErrorKind.None, null, Now, null);

        var model = PanelModelBuilder.Build(state, Now, new BurnRateTracker(), "Claude Code", null, false);

        var weekly = Assert.Single(model.Others);
        Assert.Contains("at this pace, runs out", weekly.Detail);
        Assert.Equal(0.5, weekly.Elapsed!.Value, 6);
        Assert.True(weekly.Ahead);
        Assert.Equal(0.2, model.Primary!.Elapsed!.Value, 6);
        Assert.False(model.Primary.Ahead); // 10% used, 20% of the time gone
    }

    [Fact]
    public void No_forecast_text_when_the_window_lasts()
    {
        var reset = Now.AddDays(3.5);
        Assert.DoesNotContain("runs out", UsageText.WindowDetail(new UsageEntry(40, reset), Now,
            UsagePace.RunsOutAt("seven_day", new UsageEntry(40, reset), Now)));
    }
}

public class AwayAlertHoldTests
{
    private static UsageNotification Alert(string key, UsageLevel level, bool reset = false) => new(key, key, 80, level, reset, null);

    [Fact]
    public void Keeps_the_latest_alert_per_window_and_empties_on_release()
    {
        var hold = new AwayAlertHold();
        hold.Hold([Alert("five_hour", UsageLevel.Warning), Alert("seven_day", UsageLevel.Warning)]);
        hold.Hold([Alert("five_hour", UsageLevel.High)]);

        var released = hold.Release();

        Assert.Equal([("five_hour", UsageLevel.High), ("seven_day", UsageLevel.Warning)], released.Select(a => (a.WindowKey, a.Level)));
        Assert.Equal(0, hold.Count);
        Assert.Empty(hold.Release());
    }
}

public class ConfigDirTests
{
    [Fact]
    public void Credentials_follow_CLAUDE_CONFIG_DIR_like_claude_code_does()
    {
        Assert.Equal(Path.Combine(@"C:\Users\me", ".claude", ".credentials.json"), ClaudeCodeOAuthClient.CredentialsPath(null, @"C:\Users\me"));
        Assert.Equal(Path.Combine(@"C:\Users\me", ".claude", ".credentials.json"), ClaudeCodeOAuthClient.CredentialsPath("  ", @"C:\Users\me"));
        Assert.Equal(Path.Combine(@"D:\claude-work", ".credentials.json"), ClaudeCodeOAuthClient.CredentialsPath(@"D:\claude-work", @"C:\Users\me"));
    }
}

public class WeeklyRingIconTests
{
    [Theory]
    [InlineData(16)]
    [InlineData(32)]
    public void Weekly_ring_draws_at_tray_sizes_and_changes_the_icon(int size)
    {
        using var plain = TrayIconRenderer.DrawTile(size, 63, UsageLevel.Normal, false);
        using var withWeekly = TrayIconRenderer.DrawTile(size, 63, UsageLevel.Normal, false, weekly: 40);

        var differs = false;
        for (var x = 0; x < size && !differs; x++)
            for (var y = 0; y < size && !differs; y++)
                differs = plain.GetPixel(x, y) != withWeekly.GetPixel(x, y);
        Assert.True(differs);
    }
}
