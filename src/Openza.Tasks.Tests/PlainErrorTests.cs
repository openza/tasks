using Openza.Tasks.Core.PersonalCloud;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

public sealed class PlainErrorTests
{
    [Fact]
    public void Technical_failures_get_a_plain_sentence_and_keep_the_text_for_later()
    {
        var error = PlainError.From(new PersonalCloudK0ContractException("invalid_request", "The workspace projection is invalid."), "Sync didn't finish.");
        Assert.Equal("Sync didn't finish. Personal Cloud didn't answer as expected.", error.Text);
        Assert.Equal("The workspace projection is invalid. (invalid_request)", error.Detail);
        Assert.Equal("Sync didn't finish.", PlainError.From(new InvalidOperationException("A queued mutation is stale."), "Sync didn't finish.").Text);
    }

    [Fact]
    public void A_message_written_for_the_person_is_shown_as_it_is() => Assert.Equal(new PlainError("Wait for sync to finish.", null),
        PlainError.From(new InvalidOperationException("Wait for sync to finish."), "That didn't work."));

    [Fact]
    public void A_pause_says_when_it_ends_in_the_persons_own_time()
    {
        var resume = new DateTimeOffset(DateTime.Today.AddDays(1).AddHours(5));
        var pause = new PersonalCloudDispatchStatus("daily_quota_exceeded", null, null, resume, true, 0, 0, 1, 1);
        Assert.Equal($"Personal Cloud has reached today's limit. It carries on by itself tomorrow at {resume.LocalDateTime:t}. Your changes are safe.",
            MainWindowViewModel.DescribePause(pause));
    }
}
