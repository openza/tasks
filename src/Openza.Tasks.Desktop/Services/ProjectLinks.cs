using Avalonia.Platform.Storage;
using FluentIcons.Common;

namespace Openza.Tasks.Desktop.Services;

/// <summary>
/// Public pages for the About card. The What's new banner (#190) should use
/// <see cref="ReleaseNotesFor"/> instead of adding another copy of these addresses.
/// </summary>
public static class ProjectLinks
{
    public const string Website = "https://openza.org/tasks/";
    public const string Documentation = "https://openza.org/docs/tasks/";
    public const string Source = "https://github.com/openza/tasks";
    public const string NewIssue = "https://github.com/openza/tasks/issues/new/choose";
    public const string Releases = "https://github.com/openza/tasks/releases";
    public const string SecurityPolicy = "https://github.com/openza/tasks/blob/main/SECURITY.md";
    public const string License = "https://github.com/openza/tasks/blob/main/LICENSE";
    public const string ThirdPartyNotices = "https://github.com/openza/tasks/blob/main/THIRD-PARTY-NOTICES.md";
    public const string ContactEmail = "hello@openza.org";
    public const string Contact = "mailto:" + ContactEmail;
    public const string OpenFailedMessage = "Could not open that link.";

    /// <summary>
    /// Release notes for an installed version. Shared with the What's new banner (#190).
    /// Until that lands, every version opens the releases page.
    /// </summary>
    public static string ReleaseNotesFor(string? appVersion)
    {
        _ = appVersion;
        return Releases;
    }

    public static IReadOnlyList<ProjectLink> About { get; } =
    [
        new("Website", "Product page", Website, "Open the Openza Tasks website", Icon.GlobeDesktop),
        new("Documentation", "Install, lists, backup, and connected apps", Documentation, "Open documentation", Icon.BookOpen),
        new("Source code", "The project on GitHub", Source, "Open source code on GitHub", Icon.Branch),
        new("Report an issue", "Bug and feature templates", NewIssue, "Report an issue on GitHub", Icon.Bug),
        new("What's new", "Release notes", ReleaseNotesFor(null), "See what's new", Icon.News),
        new("Security policy", "How to report a vulnerability", SecurityPolicy, "Open the security policy", Icon.ShieldLock),
        new("License", "MIT license", License, "Open the license", Icon.DocumentText),
        new("Third-party notices", "Licenses for bundled dependencies", ThirdPartyNotices, "Open third-party notices", Icon.DocumentBulletList),
        new("Contact: " + ContactEmail, "Email the project", Contact, "Email " + ContactEmail, Icon.MailLink),
    ];

    public static bool TryCreate(string? value, out Uri uri)
    {
        if (!string.IsNullOrWhiteSpace(value)
            && value.All(character => !char.IsWhiteSpace(character))
            && Uri.TryCreate(value, UriKind.Absolute, out var parsed)
            && parsed.Scheme is "https" or "mailto")
        {
            uri = parsed;
            return true;
        }

        uri = null!;
        return false;
    }

    /// <summary>
    /// Opens an About link with the window launcher. Returns a message to show when it does not open.
    /// </summary>
    public static async Task<string?> TryOpenAsync(ILauncher launcher, string? value)
    {
        try
        {
            if (!TryCreate(value, out var uri) || !await launcher.LaunchUriAsync(uri))
                return OpenFailedMessage;
            return null;
        }
        catch (Exception exception)
        {
            return string.IsNullOrWhiteSpace(exception.Message) ? OpenFailedMessage : exception.Message;
        }
    }
}

public sealed record ProjectLink(string Title, string Description, string Url, string AccessibleName, Icon Icon);
