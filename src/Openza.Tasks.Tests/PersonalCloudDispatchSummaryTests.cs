using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Tests;

/// <summary>The status line never says uploads are paused when they are not, and never shows an empty time.</summary>
public sealed class PersonalCloudDispatchSummaryTests
{
    private static PersonalCloudDispatchStatus Status(string? code, DateTimeOffset? resumeAt) =>
        new(code, null, null, resumeAt, true, 8, 45, 3000, 10000) { WriteUnitLimit = 45000, ReservedWriteUnits = 480 };

    [Fact]
    public void A_sync_that_is_not_paused_says_so_and_gives_the_counts()
    {
        var summary = Status(null, null).Summary;

        Assert.False(Status(null, null).IsPaused);
        Assert.StartsWith("Personal Cloud uploads are not paused. Today: 8 of 3000 upload attempts, 45 of 10000 requests.", summary);
        Assert.DoesNotContain("until", summary);
        Assert.DoesNotContain("backoff", summary);
    }

    [Fact]
    public void A_pause_with_a_known_end_names_the_time()
    {
        var summary = Status("retry_backoff", DateTimeOffset.Parse("2026-12-26T05:10:00Z")).Summary;

        Assert.StartsWith("Personal Cloud is paused until 2026-12-26 05:10:00 UTC (retry backoff).", summary);
    }

    [Fact]
    public void A_pause_without_a_known_end_has_no_empty_time()
    {
        var summary = Status("retry_backoff", null).Summary;

        Assert.StartsWith("Personal Cloud is paused for now (retry backoff).", summary);
        Assert.DoesNotContain("  ", summary);
    }
}
