using System.Globalization;
using System.Reflection;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

public sealed class DesktopTaskDateTextTests
{
    // Microsoft To Do keeps a due day as local midnight written in UTC, which east of UTC is the day before.
    [Fact]
    public void A_moment_written_in_another_offset_shows_its_local_day()
    {
        var midnight = new DateTimeOffset(new DateTime(2030, 3, 10, 0, 0, 0, DateTimeKind.Local));
        var written = midnight.ToOffset(midnight.Offset - TimeSpan.FromHours(1));
        Assert.Equal(9, written.Day);

        var format = typeof(MainWindowViewModel).GetMethod("FormatTaskDate", BindingFlags.NonPublic | BindingFlags.Static)!;

        Assert.Equal(midnight.DateTime.ToString("MMM d, yyyy", CultureInfo.CurrentCulture), format.Invoke(null, [written]));
    }
}
