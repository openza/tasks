using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Markdig;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace Openza.Tasks.Desktop.Views;

/// <summary>
/// Shows Markdown text formatted for reading: headings, emphasis, lists, task lists, quotes, code and links.
/// It never changes the text; editing happens in a plain text box over the same Markdown.
/// Kept apart from the task panel so other notes can use it.
/// </summary>
public sealed class MarkdownView : StackPanel
{
    public static readonly StyledProperty<string?> MarkdownProperty =
        AvaloniaProperty.Register<MarkdownView, string?>(nameof(Markdown));

    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseEmphasisExtras()
        .UseTaskLists()
        .UseAutoLinks()
        .Build();

    private readonly List<(TextBlock Block, int Start, int End, Uri Uri)> _links = [];

    public MarkdownView()
    {
        Spacing = 6;
    }

    public string? Markdown
    {
        get => GetValue(MarkdownProperty);
        set => SetValue(MarkdownProperty, value);
    }

    /// <summary>Raised when a link is pressed; the host decides how to open it.</summary>
    public event EventHandler<Uri>? LinkPressed;

    /// <summary>The links shown, in order, for tests and keyboard users of the host.</summary>
    public IReadOnlyList<Uri> Links => _links.Select(link => link.Uri).ToList();

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == MarkdownProperty) Render();
    }

    /// <summary>
    /// The place in the Markdown text nearest to a point in this view, so a click can put the
    /// caret near where the reader pressed. Exact for plain text; the start of the block otherwise.
    /// </summary>
    public int SourceIndexAt(Point point)
    {
        var text = Markdown ?? string.Empty;
        var hit = Deepest(this, point);
        if (hit is null) return text.Length;
        var span = (SourceSpan)hit.Tag!;
        var start = Math.Clamp(span.Start, 0, text.Length);
        var end = Math.Clamp(span.End + 1, start, text.Length);
        if (FindTextBlock(hit) is not { } block || !text.AsSpan(start, end - start).SequenceEqual(block.Inlines?.Text ?? block.Text)) return start;
        var position = block.TextLayout.HitTestPoint(point - (block.TranslatePoint(default, this) ?? default));
        return Math.Clamp(start + position.TextPosition, start, end);
    }

    // The innermost rendered block (paragraph, list item, heading) at a point.
    private Control? Deepest(Control parent, Point point)
    {
        foreach (var child in parent.GetVisualChildren().OfType<Control>())
        {
            if (child.TranslatePoint(default, this) is not { } origin || point.Y < origin.Y || point.Y > origin.Y + child.Bounds.Height) continue;
            var inner = Deepest(child, point);
            if (inner is not null) return inner;
            if (child.Tag is SourceSpan) return child;
        }
        return null;
    }

    private static TextBlock? FindTextBlock(Control control) => control switch
    {
        TextBlock block => block,
        Decorator { Child: Control inner } => FindTextBlock(inner),
        _ => null,
    };

    private void Render()
    {
        Children.Clear();
        _links.Clear();
        var text = Markdown;
        if (string.IsNullOrWhiteSpace(text)) return;
        var document = Markdig.Markdown.Parse(text, Pipeline);
        foreach (var block in document)
        {
            Children.Add(RenderBlock(block, 0));
        }
    }

    private Control RenderBlock(Block block, int depth)
    {
        var control = RenderBlockControl(block, depth);
        control.Tag = block.Span;
        return control;
    }

    private Control RenderBlockControl(Block block, int depth)
    {
        switch (block)
        {
            case HeadingBlock heading:
            {
                var text = NewTextBlock(heading.Inline);
                text.Classes.Add("markdown-heading");
                text.Classes.Add($"markdown-h{Math.Min(heading.Level, 3)}");
                return text;
            }
            case ParagraphBlock paragraph:
                return NewTextBlock(paragraph.Inline);
            case ListBlock list:
                return RenderList(list, depth);
            case QuoteBlock quote:
            {
                var inner = new StackPanel { Spacing = 4 };
                foreach (var child in quote) inner.Children.Add(RenderBlock(child, depth));
                return new Border { Classes = { "markdown-quote" }, Child = inner };
            }
            case FencedCodeBlock or CodeBlock:
            {
                var code = (LeafBlock)block;
                var lines = string.Join('\n', code.Lines.Lines.Take(code.Lines.Count).Select(line => line.ToString()));
                return new Border
                {
                    Classes = { "markdown-code-block" },
                    Child = new TextBlock { Text = lines, TextWrapping = TextWrapping.Wrap, Classes = { "markdown-code" } },
                };
            }
            case ThematicBreakBlock:
                return new Border { Classes = { "markdown-rule" } };
            default:
            {
                // Anything else (HTML, tables) shows as typed, so nothing is ever hidden.
                var source = Markdown ?? string.Empty;
                var start = Math.Clamp(block.Span.Start, 0, source.Length);
                var end = Math.Clamp(block.Span.End + 1, start, source.Length);
                return new TextBlock { Text = source[start..end], TextWrapping = TextWrapping.Wrap };
            }
        }
    }

    private Control RenderList(ListBlock list, int depth)
    {
        var panel = new StackPanel { Spacing = 3 };
        var number = int.TryParse(list.OrderedStart, out var first) ? first : 1;
        foreach (var item in list.OfType<ListItemBlock>())
        {
            var task = (item.FirstOrDefault() as ParagraphBlock)?.Inline?.FirstChild as TaskList;
            var marker = task is not null ? (task.Checked ? "☑" : "☐")
                : list.IsOrdered ? $"{number}{list.OrderedDelimiter}"
                : depth == 0 ? "•" : "◦";
            number++;
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
            row.Children.Add(new TextBlock { Text = marker, Classes = { "markdown-marker" }, MinWidth = list.IsOrdered ? 18 : 14 });
            var content = new StackPanel { Spacing = 3 };
            foreach (var child in item) content.Children.Add(RenderBlock(child, depth + 1));
            if (task is { Checked: true })
                foreach (var done in content.Children.OfType<TextBlock>()) done.Classes.Add("markdown-done");
            Grid.SetColumn(content, 1);
            row.Children.Add(content);
            row.Tag = item.Span;
            panel.Children.Add(row);
        }
        return panel;
    }

    private TextBlock NewTextBlock(ContainerInline? inline)
    {
        var block = new TextBlock { TextWrapping = TextWrapping.Wrap, Inlines = [] };
        if (inline is not null) AddInlines(block, block.Inlines!, inline, default);
        block.PointerMoved += OnTextPointerMoved;
        block.PointerReleased += OnTextPointerReleased;
        return block;
    }

    [Flags]
    private enum Look { None = 0, Bold = 1, Italic = 2, Strike = 4, Code = 8 }

    private void AddInlines(TextBlock owner, InlineCollection target, ContainerInline container, Look look)
    {
        foreach (var inline in container)
        {
            switch (inline)
            {
                case TaskList:
                    break;
                case LiteralInline literal:
                    target.Add(NewRun(literal.Content.ToString(), look));
                    break;
                case CodeInline code:
                    target.Add(NewRun(code.Content, look | Look.Code));
                    break;
                case LineBreakInline:
                    // Notes keep the line breaks people type, as Obsidian does by default.
                    target.Add(new LineBreak());
                    break;
                case EmphasisInline emphasis:
                    var added = emphasis.DelimiterChar == '~' ? Look.Strike
                        : emphasis.DelimiterCount >= 2 ? Look.Bold : Look.Italic;
                    AddInlines(owner, target, emphasis, look | added);
                    break;
                case LinkInline { IsImage: false } link:
                {
                    var start = target.Text?.Length ?? 0;
                    if (link.FirstChild is null) target.Add(NewRun(link.Url ?? string.Empty, look));
                    else AddInlines(owner, target, link, look);
                    var end = target.Text?.Length ?? start;
                    var uri = SafeUri(link.Url);
                    if (uri is not null)
                    {
                        foreach (var run in target.OfType<Run>().Skip(CountRuns(target, start))) run.Classes.Add("markdown-link");
                        _links.Add((owner, start, end, uri));
                    }
                    break;
                }
                case AutolinkInline autolink:
                {
                    var start = target.Text?.Length ?? 0;
                    var run = NewRun(autolink.Url, look);
                    target.Add(run);
                    var uri = SafeUri(autolink.IsEmail ? $"mailto:{autolink.Url}" : autolink.Url);
                    if (uri is not null)
                    {
                        run.Classes.Add("markdown-link");
                        _links.Add((owner, start, start + autolink.Url.Length, uri));
                    }
                    break;
                }
                case HtmlInline html:
                    target.Add(NewRun(html.Tag, look));
                    break;
                case HtmlEntityInline entity:
                    target.Add(NewRun(entity.Transcoded.ToString(), look));
                    break;
                case ContainerInline nested:
                    AddInlines(owner, target, nested, look);
                    break;
            }
        }
    }

    // Runs whose text starts before a position, so the runs added for a link can be found again.
    private static int CountRuns(InlineCollection target, int position)
    {
        var length = 0;
        var count = 0;
        foreach (var inline in target)
        {
            if (length >= position) break;
            if (inline is Run run) count++;
            length += inline is Run r ? r.Text?.Length ?? 0 : inline is LineBreak ? Environment.NewLine.Length : 0;
        }
        return count;
    }

    private static Run NewRun(string text, Look look)
    {
        var run = new Run(text);
        if (look.HasFlag(Look.Bold)) run.FontWeight = FontWeight.SemiBold;
        if (look.HasFlag(Look.Italic)) run.FontStyle = FontStyle.Italic;
        if (look.HasFlag(Look.Strike)) run.TextDecorations = TextDecorations.Strikethrough;
        if (look.HasFlag(Look.Code)) run.Classes.Add("markdown-code");
        return run;
    }

    // Only web and mail links open; anything else (files, scripts) stays plain text.
    private static Uri? SafeUri(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) && !Uri.TryCreate($"https://{url}", UriKind.Absolute, out uri)) return null;
        return uri.Scheme is "http" or "https" or "mailto" ? uri : null;
    }

    private Uri? LinkAt(TextBlock block, PointerEventArgs e)
    {
        var position = block.TextLayout.HitTestPoint(e.GetPosition(block));
        if (!position.IsInside) return null;
        foreach (var link in _links)
            if (link.Block == block && position.TextPosition >= link.Start && position.TextPosition < link.End) return link.Uri;
        return null;
    }

    private void OnTextPointerMoved(object? sender, PointerEventArgs e)
    {
        if (sender is TextBlock block) block.Cursor = LinkAt(block, e) is null ? null : new Cursor(StandardCursorType.Hand);
    }

    private void OnTextPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (sender is not TextBlock block || e.InitialPressMouseButton != MouseButton.Left || LinkAt(block, e) is not { } uri) return;
        e.Handled = true;
        LinkPressed?.Invoke(this, uri);
    }
}
