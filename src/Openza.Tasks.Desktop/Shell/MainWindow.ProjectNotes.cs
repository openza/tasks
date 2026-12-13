using System.Text.RegularExpressions;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Desktop.Shell;

public sealed partial class MainWindow
{
    private static readonly Regex ProjectNotesLinks = new(@"https?://[^\s<>""]+", RegexOptions.IgnoreCase);
    private ProjectItem? _projectNotesEdit;
    private Task<bool> _projectNotesSave = Task.FromResult(true);
    private string? _displayedProjectId;
    private string? _displayedProjectNotes;
    private int _projectNotesTextSourceLength;

    private void UpdateProjectNotesView()
    {
        var item = ViewModel.SelectedProject;
        var notes = item?.Project.Description;
        var hasNotes = !string.IsNullOrWhiteSpace(notes);
        if (_displayedProjectId != item?.Project.Id)
        {
            _displayedProjectId = item?.Project.Id;
            SetProjectNotesExpanded(false);
            if (_projectNotesEdit is { } original && original.Id == _displayedProjectId)
                BeginProjectNotesEdit(original, ProjectNotesBox.Text);
            else
                _ = SaveProjectNotesEditorAsync();
        }

        ProjectNotesEditButton.IsVisible = item?.CanEdit == true;
        ProjectNotesEditButton.Content = hasNotes ? "Edit notes" : "Add notes…";
        AutomationProperties.SetName(ProjectNotesEditButton, hasNotes ? "Edit project notes" : "Add project notes");
        ProjectNotesPanel.IsVisible = hasNotes || item?.CanEdit == true;
        ProjectNotesPreview.IsVisible = hasNotes;
        if (_displayedProjectNotes != notes)
        {
            _displayedProjectNotes = notes;
            RenderProjectNotes(notes ?? string.Empty);
        }
    }

    private void RenderProjectNotes(string notes)
    {
        _projectNotesTextSourceLength = notes.Length;
        var inlines = ProjectNotesPreview.Inlines!;
        inlines.Clear();
        var offset = 0;
        foreach (Match match in ProjectNotesLinks.Matches(notes))
        {
            var opening = match.Index > 0 ? notes[match.Index - 1] : '\0';
            var link = TrimProjectNotesLink(match.Value, opening);
            if (!Uri.TryCreate(link, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
                continue;

            inlines.Add(new Run(notes[offset..match.Index]));
            var button = new HyperlinkButton
            {
                NavigateUri = uri,
                Content = new TextBlock { Text = link, TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis },
                Padding = new Avalonia.Thickness(0),
                MinHeight = 0,
                MaxWidth = 260,
            };
            AutomationProperties.SetName(button, link);
            ToolTip.SetTip(button, link);
            inlines.Add(new InlineUIContainer(button));
            _projectNotesTextSourceLength -= link.Length - 1;
            offset = match.Index + link.Length;
        }
        inlines.Add(new Run(notes[offset..]));
    }

    private static string TrimProjectNotesLink(string link, char opening)
    {
        while (true)
        {
            link = link.TrimEnd('.', ',');
            var beforePunctuation = link.TrimEnd(';', ':', '!', '?');
            if (beforePunctuation.Length == 0) return link;

            var removeCloser = beforePunctuation[^1] switch
            {
                ')' => beforePunctuation.Count(c => c == ')') > beforePunctuation.Count(c => c == '('),
                ']' => beforePunctuation.Count(c => c == ']') > beforePunctuation.Count(c => c == '['),
                '\'' => opening == '\'',
                '’' => opening == '‘',
                '”' => opening == '“',
                _ => false,
            };
            if (!removeCloser) return link;
            link = beforePunctuation[..^1];
        }
    }

    private void OnProjectNotesLayoutUpdated(object? sender, EventArgs e)
    {
        var collapsed = ProjectNotesPreview.MaxLines == 2;
        var lastLine = ProjectNotesPreview.TextLayout.TextLines.LastOrDefault();
        ProjectNotesToggleButton.IsVisible = ProjectNotesPreview.IsVisible &&
            (!collapsed || lastLine is not null && (lastLine.HasCollapsed ||
                lastLine.FirstTextSourceIndex + lastLine.Length < _projectNotesTextSourceLength));
    }

    private void OnToggleProjectNotesClicked(object? sender, RoutedEventArgs e) =>
        SetProjectNotesExpanded(ProjectNotesPreview.MaxLines == 2);

    private void SetProjectNotesExpanded(bool expanded)
    {
        ProjectNotesPreview.MaxLines = expanded ? 0 : 2;
        ProjectNotesToggleButton.Content = expanded ? "Show less" : "Show more";
        AutomationProperties.SetName(ProjectNotesToggleButton, expanded ? "Show less project notes" : "Show more project notes");
    }

    private async void OnEditProjectNotesClicked(object? sender, RoutedEventArgs e)
    {
        var item = ViewModel.SelectedProject;
        if (item?.CanEdit != true) return;
        if (!await SaveProjectNotesEditorAsync()) return;
        if (ViewModel.SelectedProject is { } current && current.Project.Id == item.Project.Id)
            BeginProjectNotesEdit(current.Project, current.Project.Description);
    }

    private void BeginProjectNotesEdit(ProjectItem project, string? notes)
    {
        _projectNotesEdit = project;
        ProjectNotesBox.Text = notes;
        ProjectNotesBox.CaretIndex = notes?.Length ?? 0;
        ProjectNotesReadView.IsVisible = false;
        ProjectNotesBox.IsVisible = true;
        ProjectNotesBox.Focus();
    }

    private void OnProjectNotesLostFocus(object? sender, RoutedEventArgs e)
    {
        if (_projectNotesEdit is null) return;

        Dispatcher.UIThread.Post(async () =>
        {
            if (ProjectNotesBox.IsVisible && !ProjectNotesBox.IsKeyboardFocusWithin)
                await SaveProjectNotesEditorAsync();
        }, DispatcherPriority.Background);
    }

    private Task<bool> SaveProjectNotesEditorAsync()
    {
        if (_projectNotesEdit is not { } original) return _projectNotesSave;

        var notes = ProjectNotesBox.Text;
        _projectNotesEdit = null;
        ProjectNotesBox.IsVisible = false;
        ProjectNotesReadView.IsVisible = true;
        return _projectNotesSave = PersistProjectNotesAsync(original, notes);
    }

    private async Task<bool> PersistProjectNotesAsync(ProjectItem original, string? notes)
    {
        if (await ViewModel.SaveProjectNotesAsync(original, notes)) return true;
        _projectNotesEdit = original;
        if (ViewModel.SelectedProject?.Project.Id == original.Id)
            BeginProjectNotesEdit(original, notes);
        return false;
    }
}
