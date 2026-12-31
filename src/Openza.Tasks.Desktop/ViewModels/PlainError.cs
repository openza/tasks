using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Openza.Tasks.Core.PersonalCloud;

namespace Openza.Tasks.Desktop.ViewModels;

/// <summary>
/// A failure as a person reads it: one plain sentence, with the technical text kept for "Show details"
/// so it can still be passed on.
/// </summary>
public sealed partial record PlainError(string Text, string? Detail)
{
    /// <summary>What followed a technical failure, when it can be told apart from a message written for people.</summary>
    public static PlainError From(Exception exception, string fallback)
    {
        var detail = exception is PersonalCloudK0ContractException coded ? $"{coded.Message} ({coded.Code})" : exception.Message;
        return exception switch
        {
            // These codes carry a sentence written for the person.
            PersonalCloudK0ContractException { Code: "desktop_update_required" or "release_requires_newer_desktop" } => new(exception.Message, null),
            PersonalCloudK0ContractException { Code: "unauthorized" } => new("Personal Cloud no longer accepts this computer. Connect it again in Settings.", detail),
            PersonalCloudK0ContractException => new($"{fallback} Personal Cloud didn't answer as expected.", detail),
            HttpRequestException or TaskCanceledException => new($"{fallback} Check your internet connection.", detail),
            JsonException or SqliteException or System.ComponentModel.Win32Exception or IOException or UnauthorizedAccessException => new(fallback, detail),
            _ when Internals().IsMatch(exception.Message) => new(fallback, detail),
            _ => new(exception.Message, null),
        };
    }

    [GeneratedRegex(@"\b(mutation|replica|envelope|checkpoint|outbox|projection|cursor|canonical|ledger|schema|HTTP \d{3})\b", RegexOptions.IgnoreCase)]
    private static partial Regex Internals();
}
