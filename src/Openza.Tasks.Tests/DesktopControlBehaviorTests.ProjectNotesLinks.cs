using Avalonia.Controls;
using Avalonia.Controls.Documents;

namespace Openza.Tasks.Tests;

public sealed partial class DesktopControlBehaviorTests
{
    [Fact]
    public Task Project_notes_links_keep_URL_punctuation_and_exclude_prose_punctuation() => Run(async context =>
    {
        await context.Store.UpsertProjectAsync((await context.Store.GetProjectAsync("project"))! with
        {
            Description = """
                Open https://example.org/O'Brien; or (https://example.org/page_(one)).
                See https://example.org/search?q=what? and https://example.org/help.
                """,
        });
        await context.Vm.ApplyListOptionsAsync();
        await context.Vm.SelectProjectAsync(Assert.Single(context.Vm.ProjectItems));

        var preview = context.Window.FindControl<TextBlock>("ProjectNotesPreview")!;
        Assert.Equal(new[]
        {
            "https://example.org/O'Brien;",
            "https://example.org/page_(one)",
            "https://example.org/search?q=what?",
            "https://example.org/help",
        }, preview.Inlines!.OfType<InlineUIContainer>()
            .Select(inline => Assert.IsType<HyperlinkButton>(inline.Child).NavigateUri!.OriginalString));
    });
}
