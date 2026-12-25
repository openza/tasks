namespace Openza.Tasks.Desktop.Services;

public static class WhatsNew
{
    /// <summary>The newest release that did not record its version in settings; 1.8.0 added the banner.</summary>
    public const string LastReleaseWithoutBanner = "1.7.2";

    public static bool TryParseRelease(string? value, out Version version)
    {
        if (Version.TryParse(value, out var parsed) && parsed.Build >= 0 && parsed.Revision < 0)
        {
            version = parsed;
            return true;
        }

        version = null!;
        return false;
    }

    public static Version? GetUpdate(string currentVersion, DesktopPreferences preferences)
    {
        if (!TryParseRelease(currentVersion, out var current) ||
            (TryParseRelease(preferences.LastWhatsNewVersion, out var shown) && CompareReleaseLines(current, shown) <= 0))
            return null;

        return preferences.PendingWhatsNewVersion == currentVersion ||
            (TryParseRelease(preferences.LastAppVersion, out var previous) && CompareReleaseLines(current, previous) > 0)
            ? current
            : null;
    }

    private static int CompareReleaseLines(Version left, Version right) =>
        (left.Major, left.Minor).CompareTo((right.Major, right.Minor));
}
