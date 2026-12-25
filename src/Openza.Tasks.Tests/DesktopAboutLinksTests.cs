using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Openza.Tasks.Application.Runtime;
using Openza.Tasks.Core.Credentials;
using Openza.Tasks.Core.Data;
using Openza.Tasks.Desktop.Services;
using Openza.Tasks.Desktop.Shell;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Tests;

[Collection(nameof(EditorTestCollection))]
public sealed class DesktopAboutLinksTests(EditorTestSession fixture)
{
    private static readonly Regex EmailLike = new(
        @"[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    [Fact]
    public void About_links_point_at_the_project_pages_and_contact()
    {
        Assert.Equal(
            [
                ProjectLinks.Website,
                ProjectLinks.Documentation,
                ProjectLinks.Source,
                ProjectLinks.NewIssue,
                ProjectLinks.SecurityPolicy,
                ProjectLinks.License,
                ProjectLinks.ThirdPartyNotices,
                ProjectLinks.Contact,
            ],
            ProjectLinks.About.Select(link => link.Url));
        Assert.Equal("mailto:" + ProjectLinks.ContactEmail, ProjectLinks.Contact);
        Assert.Contains("Contact: " + ProjectLinks.ContactEmail, ProjectLinks.About.Select(link => link.Title));
        Assert.All(ProjectLinks.About, link =>
        {
            Assert.True(ProjectLinks.TryCreate(link.Url, out var uri));
            Assert.False(string.IsNullOrWhiteSpace(link.Title));
            Assert.False(string.IsNullOrWhiteSpace(link.Description));
            Assert.False(string.IsNullOrWhiteSpace(link.AccessibleName));
            Assert.Equal(uri.Scheme is "mailto" ? "mailto" : "https", uri.Scheme);
        });
        Assert.Single(ProjectLinks.About, link => link.Url.StartsWith("mailto:", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(
            [ProjectLinks.ContactEmail],
            EmailsIn(ProjectLinks.About.SelectMany(link => new[] { link.Title, link.Description, link.Url, link.AccessibleName })));
        Assert.False(ProjectLinks.TryCreate("file:///etc/passwd", out _));
        Assert.False(ProjectLinks.TryCreate("http://openza.org/tasks/", out _));
        Assert.False(ProjectLinks.TryCreate("  https://openza.org/tasks/", out _));
        Assert.False(ProjectLinks.TryCreate("https://openza.org/tasks/ page", out _));
    }

    [Theory]
    [InlineData("1.7.2", OpenzaChannel.Production, "https://github.com/openza/tasks/releases/tag/v1.7.2")]
    [InlineData("1.7.2", OpenzaChannel.Dev, ProjectLinks.Releases)]
    [InlineData("1.7.2", OpenzaChannel.Preview, ProjectLinks.Releases)]
    [InlineData(null, OpenzaChannel.Production, ProjectLinks.Releases)]
    public void Release_notes_follow_the_installed_app_version_and_channel(string? version, OpenzaChannel channel, string expected) =>
        Assert.Equal(expected, ProjectLinks.ReleaseNotesFor(version, channel));

    [Fact]
    public void Desktop_sources_mention_only_the_project_contact_email()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/Openza.Tasks.Desktop"));
        Assert.True(Directory.Exists(root), root);
        var sources = Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
            .Where(path => path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
                || path.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase))
            .Where(path => path.Split(Path.DirectorySeparatorChar).All(part => part is not "bin" and not "obj"));
        var found = EmailsIn(sources.Select(File.ReadAllText));
        Assert.Equal([ProjectLinks.ContactEmail], found);
    }

    [Fact]
    public async Task Opening_a_link_reports_a_visible_failure_and_does_not_build_a_shell_command()
    {
        var launcher = new StubLauncher();
        Assert.Null(await ProjectLinks.TryOpenAsync(launcher, ProjectLinks.Source));
        Assert.Equal(new Uri(ProjectLinks.Source), launcher.Opened);
        Assert.Equal(ProjectLinks.OpenFailedMessage, await ProjectLinks.TryOpenAsync(new StubLauncher(opened: false), ProjectLinks.Website));
        Assert.Equal(ProjectLinks.OpenFailedMessage, await ProjectLinks.TryOpenAsync(launcher, "file:///tmp/notes"));
        Assert.Equal("browser missing", await ProjectLinks.TryOpenAsync(new StubLauncher(error: new InvalidOperationException("browser missing")), ProjectLinks.Documentation));
        Assert.Equal(ProjectLinks.OpenFailedMessage, await ProjectLinks.TryOpenAsync(new StubLauncher(error: new InvalidOperationException(" ")), ProjectLinks.Contact));
    }

    [Theory]
    [InlineData("Light")]
    [InlineData("Dark")]
    [InlineData("HighContrastLight")]
    [InlineData("HighContrastDark")]
    public async Task About_rows_are_named_focusable_and_fit_a_narrow_window(string theme)
    {
        await fixture.Session.Dispatch(async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "openza-about-links", Guid.NewGuid().ToString("N"));
            var store = new SqliteTaskStore(Path.Combine(directory, "tasks.db"));
            await store.InitializeAsync();
            var preferences = new DesktopPreferencesStore(Path.Combine(directory, "settings.json"));
            await preferences.SaveAsync(new()
            {
                ShowGetStarted = false,
                AutomaticSyncEnabled = false,
                AutomaticRestorePointsEnabled = false,
            });
            var vm = new MainWindowViewModel(store, new InMemoryCredentialStore(), preferencesStore: preferences);
            var window = new MainWindow(vm) { Width = 920, Height = 640, WindowState = WindowState.Normal };
            var closed = new TaskCompletionSource();
            window.Closed += (_, _) => closed.TrySetResult();
            try
            {
                ApplyTheme(window, theme);
                window.Show();
                // Startup keeps using the database after the window appears, and reopens the last view when
                // it ends. Opening Settings before then leaves that work running into the cleanup below.
                await WaitForAsync(() => vm.SelectedNavigation is not null && !vm.IsBusy && !vm.IsFinishingStartup);
                window.FindControl<Button>("SettingsNavigationButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var settings = window.FindControl<ScrollViewer>("SettingsWorkspace")!;
                await WaitForAsync(() => settings.IsVisible && !vm.IsBusy);
                await window.ShowSettingsSectionAsync("About");
                window.UpdateLayout();
                var card = settings.GetVisualDescendants().OfType<Border>()
                    .Last(border => border.Classes.Contains("settings-card"));
                var whatsNewLink = window.FindControl<HyperlinkButton>("AboutWhatsNewLink")!;
                Assert.Equal("See what's new", AutomationProperties.GetName(whatsNewLink));
                Assert.Equal(vm.ReleaseNotesUrl, whatsNewLink.Tag);
                Assert.True(whatsNewLink.IsTabStop);
                Assert.True(whatsNewLink.Focus());
                var buttons = card.GetVisualDescendants().OfType<Button>().Where(button => button != whatsNewLink).ToList();
                Assert.Equal(ProjectLinks.About.Select(link => link.AccessibleName), buttons.Select(AutomationProperties.GetName));
                Assert.Equal(ProjectLinks.About.Select(link => link.Url), buttons.Select(button => button.Tag));
                Assert.Equal(
                    [ProjectLinks.ContactEmail],
                    EmailsIn(settings.GetVisualDescendants().OfType<TextBlock>().Select(block => block.Text ?? "")));
                Assert.True(card.Bounds.Width <= settings.Viewport.Width + 1, $"About card is {card.Bounds.Width} in a {settings.Viewport.Width} viewport.");
                Assert.True(settings.Extent.Width <= settings.Viewport.Width + 1);
                foreach (var button in buttons)
                {
                    Assert.Contains("about-link", button.Classes);
                    Assert.True(button.Focusable);
                    Assert.True(button.IsTabStop);
                    Assert.True(button.IsEnabled);
                    Assert.True(button.Focus());
                    Assert.True(button.IsFocused);
                    Assert.True(button.Bounds.Width <= card.Bounds.Width);
                    Assert.True(button.Bounds.Height >= 32);
                    foreach (var text in button.GetVisualDescendants().OfType<TextBlock>())
                    {
                        Assert.Equal(TextWrapping.Wrap, text.TextWrapping);
                        var origin = text.TranslatePoint(default, button)!.Value;
                        Assert.True(origin.X >= 0);
                        Assert.True(origin.X + text.Bounds.Width <= button.Bounds.Width + 1,
                            $"'{text.Text}' overflows the link row ({origin.X + text.Bounds.Width} > {button.Bounds.Width}).");
                    }
                    var icon = button.GetVisualDescendants().OfType<FluentIcons.Avalonia.FluentIcon>().Single();
                    Assert.True(icon.Bounds.Width > 0 && icon.Bounds.Height > 0);
                }

                var title = buttons[0].GetVisualDescendants().OfType<TextBlock>().First();
                var foreground = Assert.IsAssignableFrom<ISolidColorBrush>(title.Foreground!).Color;
                var background = Assert.IsAssignableFrom<ISolidColorBrush>(card.Background!).Color;
                Assert.NotEqual(foreground, background);
                if (theme == "HighContrastDark") Assert.Equal(Colors.White, foreground);
                if (theme == "HighContrastLight") Assert.Equal(Colors.Black, foreground);

                var output = Environment.GetEnvironmentVariable("OPENZA_ABOUT_SCREENSHOTS");
                if (!string.IsNullOrWhiteSpace(output))
                {
                    Directory.CreateDirectory(output);
                    var heading = settings.GetVisualDescendants().OfType<TextBlock>()
                        .First(text => text.Text == "About" && text.Classes.Contains("section-title"));
                    heading.BringIntoView();
                    window.UpdateLayout();
                    using (var frame = window.CaptureRenderedFrame())
                    {
                        Assert.NotNull(frame);
                        frame.Save(Path.Combine(output, $"about-{theme}.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
                    }
                    buttons[^1].BringIntoView();
                    window.UpdateLayout();
                    using (var frame = window.CaptureRenderedFrame())
                    {
                        Assert.NotNull(frame);
                        frame.Save(Path.Combine(output, $"about-{theme}-end.png"), new Avalonia.Media.Imaging.PngBitmapEncoderOptions());
                    }
                }
            }
            finally
            {
                // Closing saves first, so the window closes later than this call.
                window.Close();
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                TestDirectory.Delete(directory);
            }

            return true;
        }, CancellationToken.None);
    }

    private static void ApplyTheme(Window window, string theme)
    {
        var resources = window.Resources as ResourceDictionary ?? new ResourceDictionary();
        window.Resources = resources;
        if (theme.StartsWith("HighContrast", StringComparison.Ordinal))
        {
            var dark = theme == "HighContrastDark";
            var colors = dark
                ? new HighContrastColors(Colors.Black, Colors.White, Colors.Yellow, Colors.Black, Colors.Black, Colors.White, Colors.Lime)
                : new HighContrastColors(Colors.White, Colors.Black, Colors.Navy, Colors.White, Colors.White, Colors.Black, Colors.Gray);
            var variant = dark ? DesktopThemeController.HighContrastDark : DesktopThemeController.HighContrastLight;
            resources.ThemeDictionaries[variant] = DesktopThemeController.CreateResources(colors);
            window.RequestedThemeVariant = variant;
            return;
        }

        window.RequestedThemeVariant = theme == "Dark" ? ThemeVariant.Dark : ThemeVariant.Light;
    }

    private static List<string> EmailsIn(IEnumerable<string> values)
    {
        var found = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in values)
        {
            foreach (Match match in EmailLike.Matches(value)) found.Add(match.Value);
        }

        return found.ToList();
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < deadline) await Task.Delay(10);
        Assert.True(condition(), "The expected UI state was not reached.");
    }

    private sealed class StubLauncher(bool opened = true, Exception? error = null) : ILauncher
    {
        public Uri? Opened { get; private set; }

        public Task<bool> LaunchUriAsync(Uri uri)
        {
            if (error is not null) throw error;
            Opened = uri;
            return Task.FromResult(opened);
        }

        public Task<bool> LaunchFileAsync(IStorageItem storageItem) => Task.FromResult(false);
    }
}
