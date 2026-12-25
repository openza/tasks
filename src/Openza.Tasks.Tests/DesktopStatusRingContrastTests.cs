using Avalonia.Media;
using Avalonia.Styling;

namespace Openza.Tasks.Tests;

[Collection(nameof(EditorTestCollection))]
public sealed class DesktopStatusRingContrastTests(EditorTestSession fixture)
{
    // The ring is drawn in secondary text, and in primary text while pointed at. It must stand
    // out at least 3:1 on every surface a task row or the open task can have, and the tick in a
    // completed ring must stand out on the ring's fill.
    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    public async Task Rings_stand_out_on_every_row_surface(string theme)
    {
        await fixture.Session.Dispatch(() =>
        {
            var variant = theme == "Dark" ? ThemeVariant.Dark : ThemeVariant.Light;
            Color Brush(string key)
            {
                Assert.True(Avalonia.Application.Current!.TryGetResource(key, variant, out var value), key);
                return Assert.IsAssignableFrom<ISolidColorBrush>(value).Color;
            }

            var pane = Brush("OpenzaPaneBackgroundBrush");
            var surfaces = new Dictionary<string, Color>
            {
                ["list"] = pane,
                ["open task"] = Brush("OpenzaDetailPaneBackgroundBrush"),
                ["pointed-at row"] = Over(Brush("OpenzaRowHoverBrush"), pane),
                ["selected row"] = Over(Brush("OpenzaRowSelectedBrush"), pane),
            };
            foreach (var (ringKey, ring) in new[] { ("ring", Brush("OpenzaTextSecondaryBrush")), ("pointed-at ring", Brush("OpenzaTextPrimaryBrush")) })
                foreach (var (name, surface) in surfaces)
                {
                    var ratio = Contrast(ring, surface);
                    Assert.True(ratio >= 3, $"{theme}: {ringKey} {ring} on {name} {surface} has contrast {ratio:0.00}");
                }

            var tick = Contrast(Brush("OpenzaDetailPaneBackgroundBrush"), Brush("OpenzaTextSecondaryBrush"));
            Assert.True(tick >= 3, $"{theme}: tick on completed ring has contrast {tick:0.00}");
            return true;
        }, CancellationToken.None);
    }

    private static Color Over(Color top, Color bottom)
    {
        var a = top.A / 255d;
        byte Mix(byte t, byte b) => (byte)Math.Round(t * a + b * (1 - a));
        return Color.FromRgb(Mix(top.R, bottom.R), Mix(top.G, bottom.G), Mix(top.B, bottom.B));
    }

    private static double Contrast(Color a, Color b)
    {
        static double Channel(byte value)
        {
            var c = value / 255d;
            return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }
        static double Luminance(Color color) =>
            0.2126 * Channel(color.R) + 0.7152 * Channel(color.G) + 0.0722 * Channel(color.B);
        var (light, dark) = (Luminance(a), Luminance(b));
        if (light < dark) (light, dark) = (dark, light);
        return (light + 0.05) / (dark + 0.05);
    }
}
