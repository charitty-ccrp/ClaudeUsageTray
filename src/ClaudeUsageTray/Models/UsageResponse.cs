namespace ClaudeUsageTray.Models;

/// <summary>
/// Parsed usage payload. Only FiveHour is required. OtherWindows holds whatever else Claude reported (new per-model
/// windows, the "limits" list, extra usage), already labelled, so new limits show up without a code change.
/// </summary>
public sealed record UsageResponse(
    UsageEntry FiveHour,
    UsageEntry? SevenDay,
    UsageEntry? SevenDayOpus,
    UsageEntry? SevenDaySonnet,
    IReadOnlyList<UsageWindow>? OtherWindows = null);
