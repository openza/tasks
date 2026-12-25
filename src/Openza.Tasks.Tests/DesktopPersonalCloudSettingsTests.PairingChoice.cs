using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Desktop.Dialogs;

namespace Openza.Tasks.Tests;

// The window for a computer that already had tasks when it paired (#251, design step 8).
public sealed partial class DesktopPersonalCloudSettingsTests
{
    private static PersonalCloudPairingCounts ChoiceCounts(bool clearlyOld, int sameTitle = 2) => new(
        LocalTasks: 42, CloudTasks: 118, SameId: 30, SameSource: 5, OnlyHere: 7,
        OnlyHereRecent: clearlyOld ? 0 : 5, OnlyInCloud: 83, SameTitle: sameTitle,
        LocalLastChanged: clearlyOld ? DateTimeOffset.Now.AddDays(-60) : DateTimeOffset.Now.AddDays(-5),
        CloudLastChanged: DateTimeOffset.Now, PairedAt: DateTimeOffset.Now.AddMinutes(-1));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Pairing_a_computer_with_tasks_asks_before_anything_is_uploaded(bool clearlyOld) => fixture.Session.Dispatch(async () =>
    {
        var counts = ChoiceCounts(clearlyOld);
        var service = new PairingChoiceStubService(counts) { EditsSincePairing = clearlyOld ? 0 : 3 };
        var vm = CreateViewModel(service);
        var owner = new Window();
        owner.Show();
        var dialog = new PersonalCloudSetupWindow(vm, pairExisting: true);
        dialog.Show(owner);
        var shot = 0;
        void Capture(string name)
        {
            dialog.UpdateLayout();
            using var frame = dialog.CaptureRenderedFrame();
            var output = Environment.GetEnvironmentVariable("OPENZA_CONTROL_SCREENSHOTS");
            if (string.IsNullOrWhiteSpace(output)) return;
            Directory.CreateDirectory(output);
            frame!.Save(Path.Combine(output, $"pairing-choice-{(clearlyOld ? "old" : "recent")}-{++shot}-{name}.png"),
                new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
        }
        try
        {
            dialog.FindControl<TextBox>("ExistingCloudAddress")!.Text = "https://example.test/";
            dialog.FindControl<TextBox>("ExistingPairingGrant")!.Text = "pair-this-is-a-long-one-time-code";
            dialog.FindControl<Button>("PairExistingButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (var i = 0; i < 50 && !dialog.FindControl<StackPanel>("ChoicePanel")!.IsVisible; i++) await Task.Delay(20);
            await Task.Delay(50);

            Assert.True(dialog.FindControl<StackPanel>("ChoicePanel")!.IsVisible);
            Assert.True(dialog.IsVisible);
            Assert.True(vm.HasWaitingPairingChoice);
            Assert.False(vm.CanRetryInitialSync);
            Assert.Equal("35 tasks look the same in both places.", dialog.FindControl<TextBlock>("ChoiceMatched")!.Text);
            Assert.StartsWith("42 tasks, last changed ", dialog.FindControl<TextBlock>("ChoiceLocalFacts")!.Text);
            Assert.Equal("118 tasks, last changed today", dialog.FindControl<TextBlock>("ChoiceCloudFacts")!.Text);
            Assert.Contains("7 tasks that are only on this computer", dialog.FindControl<TextBlock>("CombineDescription")!.Text);
            Assert.Equal(clearlyOld ? "No task only here changed in the last 30 days. 2 tasks only here match a Personal Cloud task by title, project and date."
                : "5 tasks only here changed in the last 30 days. 2 tasks only here match a Personal Cloud task by title, project and date.",
                dialog.FindControl<TextBlock>("ChoiceDetails")!.Text);
            Assert.Equal(clearlyOld, dialog.FindControl<Border>("SuggestedTag")!.IsVisible);
            Assert.Equal(clearlyOld, dialog.FindControl<RadioButton>("UseCloudChoice")!.IsChecked == true);
            Assert.Equal(clearlyOld, dialog.FindControl<Button>("ChoiceContinueButton")!.IsEnabled);
            Assert.Equal(!clearlyOld, dialog.FindControl<TextBlock>("ChoiceEditsLine")!.IsVisible);
            Capture("opened");

            var pick = clearlyOld ? "UseCloudChoice" : "CombineChoice";
            dialog.FindControl<RadioButton>(pick)!.IsChecked = true;
            Assert.Contains("selected", dialog.FindControl<Border>(clearlyOld ? "UseCloudOption" : "CombineOption")!.Classes);
            Assert.True(dialog.FindControl<Button>("ChoiceContinueButton")!.IsEnabled);
            Capture("chosen");

            dialog.FindControl<Button>("ChoiceContinueButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (var i = 0; i < 50 && dialog.IsVisible; i++) await Task.Delay(20);

            Assert.Equal(clearlyOld ? PersonalCloudPairingChoice.UseCloud : PersonalCloudPairingChoice.Combine, service.AppliedChoice);
            Assert.Same(counts, service.ShownCounts);
            Assert.False(dialog.IsVisible);
            Assert.False(vm.HasWaitingPairingChoice);
            Assert.Equal("Connected", vm.PersonalCloudStatusText);
        }
        finally { dialog.Close(); owner.Close(); }
        return true;
    }, CancellationToken.None);

    [Fact]
    public Task Changed_counts_are_shown_again_and_nothing_is_applied() => fixture.Session.Dispatch(async () =>
    {
        var service = new PairingChoiceStubService(ChoiceCounts(clearlyOld: true)) { CountsOnApply = ChoiceCounts(clearlyOld: false, sameTitle: 0) };
        var vm = CreateViewModel(service);
        await vm.PairExistingPersonalCloudAsync("https://example.test/", "pair-this-is-a-long-one-time-code", false);
        var waiting = await vm.GetWaitingPairingChoiceAsync();
        var owner = new Window();
        owner.Show();
        var dialog = new PersonalCloudSetupWindow(vm, waitingChoice: waiting);
        dialog.Show(owner);
        try
        {
            await Task.Delay(50);
            dialog.FindControl<Button>("ChoiceContinueButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (var i = 0; i < 50 && !dialog.FindControl<TextBlock>("ChoiceMessage")!.Text!.Contains("changed"); i++) await Task.Delay(20);

            Assert.True(dialog.IsVisible);
            Assert.Null(service.AppliedChoice);
            Assert.Contains("Check the new numbers", dialog.FindControl<TextBlock>("ChoiceMessage")!.Text);
            Assert.Equal("5 tasks only here changed in the last 30 days.", dialog.FindControl<TextBlock>("ChoiceDetails")!.Text);
            Assert.False(dialog.FindControl<RadioButton>("UseCloudChoice")!.IsChecked == true);
            Assert.False(dialog.FindControl<Button>("ChoiceContinueButton")!.IsEnabled);
        }
        finally { dialog.Close(); owner.Close(); }
        return true;
    }, CancellationToken.None);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task Cancel_unpairs_or_keeps_the_choice_waiting_when_the_cloud_is_unreachable(bool reachable) => fixture.Session.Dispatch(async () =>
    {
        var service = new PairingChoiceStubService(ChoiceCounts(clearlyOld: false)) { CancelFails = !reachable };
        var vm = CreateViewModel(service);
        await vm.PairExistingPersonalCloudAsync("https://example.test/", "pair-this-is-a-long-one-time-code", false);
        var owner = new Window();
        owner.Show();
        var dialog = new PersonalCloudSetupWindow(vm, waitingChoice: await vm.GetWaitingPairingChoiceAsync());
        dialog.Show(owner);
        try
        {
            await Task.Delay(50);
            dialog.FindControl<Button>("ChoiceCancelButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (var i = 0; i < 50 && dialog.IsVisible && !dialog.FindControl<TextBlock>("ChoiceMessage")!.Text!.Contains("could not"); i++) await Task.Delay(20);

            Assert.Equal(reachable, !dialog.IsVisible);
            Assert.Equal(reachable, !vm.IsPersonalCloudConnected);
            if (!reachable)
            {
                Assert.Contains("Nothing was uploaded", dialog.FindControl<TextBlock>("ChoiceMessage")!.Text);
                Assert.True(dialog.FindControl<Button>("ChoiceCancelButton")!.IsEnabled);
            }
            else Assert.Contains("nothing was uploaded", vm.PersonalCloudSummaryText);
        }
        finally { dialog.Close(); owner.Close(); }
        return true;
    }, CancellationToken.None);

    private sealed class PairingChoiceStubService(PersonalCloudPairingCounts counts)
        : StubSetupService(new PersonalCloudProvisioningResult(new Uri("https://example.test/"), "worker", "database", "1.2.3",
            new Uri("https://example.test/#setup=unused"))), IPersonalCloudPairingChoiceService
    {
        private bool _waiting = true;
        public int EditsSincePairing { get; init; }
        public PersonalCloudPairingCounts? CountsOnApply { get; set; }
        public bool CancelFails { get; init; }
        public PersonalCloudPairingChoice? AppliedChoice { get; private set; }
        public PersonalCloudPairingCounts? ShownCounts { get; private set; }

        public override Task<PersonalCloudSyncResult> SyncAsync(CancellationToken cancellationToken = default)
        {
            base.SyncAsync(cancellationToken);
            var current = CurrentConnection!;
            return Task.FromResult(_waiting
                ? new PersonalCloudSyncResult(0, 0, 0)
                {
                    BlockedCode = PersonalCloudSetupService.PairingChoiceRequiredCode,
                    InitialSyncProgress = new(current.InstanceId, current.DeviceId, PersonalCloudInitialSyncPhase.Blocked, null, null,
                        PersonalCloudSetupService.PairingChoiceRequiredCode),
                }
                : new PersonalCloudSyncResult(0, 0, 0)
                {
                    InitialSyncProgress = new(current.InstanceId, current.DeviceId, PersonalCloudInitialSyncPhase.Complete, 7, 7),
                });
        }

        public Task<PersonalCloudPairingComparison?> GetWaitingPairingChoiceAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(_waiting && CurrentConnection is { } current
                ? new PersonalCloudPairingComparison(current.InstanceId, current.DeviceId, PersonalCloudPairingComparisonState.AwaitingChoice,
                    counts.PairedAt, DateTimeOffset.Now, counts)
                : null);

        public Task<int> CountEditsSincePairingAsync(CancellationToken cancellationToken = default) => Task.FromResult(EditsSincePairing);

        public Task<PersonalCloudPairingChoiceResult> ApplyPairingChoiceAsync(PersonalCloudPairingChoice choice, PersonalCloudPairingCounts shown,
            CancellationToken cancellationToken = default)
        {
            if (CountsOnApply is { } changed)
            {
                counts = changed;
                CountsOnApply = null;
                return Task.FromResult(new PersonalCloudPairingChoiceResult(true, changed, []));
            }
            AppliedChoice = choice;
            ShownCounts = shown;
            _waiting = false;
            return Task.FromResult(new PersonalCloudPairingChoiceResult(false, shown, []));
        }

        public Task CancelPairingAsync(CancellationToken cancellationToken = default)
        {
            if (CancelFails) return Task.FromException(new HttpRequestException("unreachable"));
            _waiting = false;
            return DisconnectAsync(cancellationToken);
        }
    }
}
