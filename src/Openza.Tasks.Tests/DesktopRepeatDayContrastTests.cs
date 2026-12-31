using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Openza.Tasks.Desktop.Views;

namespace Openza.Tasks.Tests;

[Collection(nameof(EditorTestCollection))]
public sealed class DesktopRepeatDayContrastTests(EditorTestSession fixture)
{
    // A chosen weekday in the weekly repeat sits on the accent colour. In dark mode that colour
    // is light, so the letter must not stay white.
    [Theory]
    [InlineData("Dark")]
    [InlineData("Light")]
    public async Task Chosen_repeat_day_letter_is_readable_on_its_background(string theme)
    {
        await fixture.Session.Dispatch(() =>
        {
            var picker = new RepeatPicker();
            var window = new Window
            {
                Width = 480,
                Height = 300,
                RequestedThemeVariant = theme == "Dark" ? ThemeVariant.Dark : ThemeVariant.Light,
                Content = picker,
            };
            try
            {
                window.Show();
                var saturday = picker.GetVisualDescendants().OfType<ToggleButton>()
                    .Single(button => Avalonia.Automation.AutomationProperties.GetName(button) == "Repeat on Saturday");
                saturday.IsVisible = true;
                foreach (var ancestor in saturday.GetVisualAncestors().OfType<Control>()) ancestor.IsVisible = true;
                window.UpdateLayout();
                // The theme fades the background to its new colour; drop the fade to read the colour it ends on.
                saturday.GetVisualDescendants().OfType<ContentPresenter>()
                    .Single(item => item.Name == "PART_ContentPresenter").Transitions = null;
                saturday.IsChecked = true;
                window.UpdateLayout();
                Dispatcher.UIThread.RunJobs();

                var presenter = saturday.GetVisualDescendants().OfType<ContentPresenter>()
                    .Single(item => item.Name == "PART_ContentPresenter");
                var foreground = Assert.IsAssignableFrom<ISolidColorBrush>(presenter.Foreground).Color;
                var background = Assert.IsAssignableFrom<ISolidColorBrush>(presenter.Background).Color;
                var ratio = Contrast(foreground, background);
                Assert.True(ratio >= 4.5, $"{theme}: {foreground} on {background} has contrast {ratio:0.00}");
            }
            finally
            {
                window.Close();
            }
            return true;
        }, CancellationToken.None);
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
