using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

public sealed class SyncAfterEditTriggerTests
{
    private static readonly DateTimeOffset Start = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void A_change_is_sent_after_a_quiet_moment()
    {
        var trigger = new SyncAfterEditTrigger();
        Assert.False(trigger.ShouldSync(1, Start));
        Assert.False(trigger.ShouldSync(2, Start.AddSeconds(5))); // Still editing.
        Assert.False(trigger.ShouldSync(2, Start.AddSeconds(10)));
        Assert.True(trigger.ShouldSync(2, Start.AddSeconds(15)));
    }

    [Fact]
    public void A_change_a_sync_could_not_send_does_not_start_another()
    {
        var trigger = new SyncAfterEditTrigger();
        trigger.SyncStarting(4, Start);
        Assert.False(trigger.ShouldSync(4, Start.AddMinutes(2)));
        Assert.False(trigger.ShouldSync(4, Start.AddMinutes(3)));
        Assert.False(trigger.ShouldSync(0, Start.AddMinutes(4)));
    }

    [Fact]
    public void A_newer_change_waits_for_the_minimum_gap()
    {
        var trigger = new SyncAfterEditTrigger();
        trigger.SyncStarting(4, Start);
        Assert.False(trigger.ShouldSync(5, Start.AddSeconds(5)));
        Assert.False(trigger.ShouldSync(5, Start.AddSeconds(20)));
        Assert.True(trigger.ShouldSync(5, Start.AddSeconds(60)));
    }
}
