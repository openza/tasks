using Openza.Tasks.Desktop.Services.Continuity;

namespace Openza.Tasks.Tests;

public sealed class WindowsMoveNoticeTests
{
    /// <summary>The text 1.4.0 to 2.0.0 saved, which people still have in their settings.</summary>
    private static readonly string[] Earlier =
    [
        "Windows transition: automatic sync and OneDrive upload start disabled. Review connections before enabling them.",
        "Legacy provider tokens have no channel ownership proof. Reconnect Todoist, GitHub or backup as needed; original credentials were not read or removed.",
        "Some Windows settings remain in the retained original; review the transition archive for unsupported preferences.",
        "OneDrive cache was not imported. Sign in again if requested; its original cache and backup settings were retained.",
    ];

    private static readonly WindowsMoveNotice.State Settled = new(true, true, true, true, false, false, false, false);

    [Fact]
    public void Nothing_is_said_once_everything_is_back_on() =>
        Assert.Null(WindowsMoveNotice.Message(WindowsMoveNotice.StillNeeded(WindowsMoveNotice.Read(Earlier), Settled)));

    [Fact]
    public void Only_the_part_that_still_applies_is_said() => Assert.Equal(
        "Openza Tasks moved your tasks to the new Windows app. To be safe, OneDrive backup was paused. Turn it back on in Settings when you're ready.",
        WindowsMoveNotice.Message(WindowsMoveNotice.StillNeeded(WindowsMoveNotice.Read(Earlier), Settled with { BackupOn = false })));

    [Fact]
    public void Each_app_is_named_only_when_it_needs_signing_in_again() => Assert.Equal(
        "Openza Tasks moved your tasks to the new Windows app. To be safe, automatic sync was paused. Turn it back on in Settings when you're ready. " +
        "Connect Todoist again in Settings to keep syncing.",
        WindowsMoveNotice.Message(WindowsMoveNotice.StillNeeded(WindowsMoveNotice.Read(Earlier), Settled with { AutomaticSyncOn = false, TodoistSignedOut = true })));

    [Fact]
    public void A_computer_with_nothing_connected_is_told_nothing() => Assert.Null(WindowsMoveNotice.Message(WindowsMoveNotice.StillNeeded(
        WindowsMoveNotice.Read(Earlier), new(false, false, false, false, false, false, false, false))));

    [Fact]
    public void The_earlier_cloud_sentence_is_replaced_and_other_notes_are_kept() => Assert.Equal(
        [WindowsContinuityCoordinator.CloudRecoveryNotice, "Something else."],
        WindowsMoveNotice.Read([WindowsContinuityCoordinator.EarlierCloudRecoveryNotice, "Something else."]));
}
