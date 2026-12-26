using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Openza.Tasks.Application.Tasks;
using Openza.Tasks.Desktop.ViewModels;

namespace Openza.Tasks.Desktop.Dialogs;

public sealed class MicrosoftToDoMoveWindow : Window
{
    private static readonly ProjectChoice Create = new(null, "Create a new project");
    private readonly BatchProgressViewModel _progress = new();
    private readonly List<ListControls> _rows = [];
    private readonly StackPanel _listRows = new() { Spacing = 6 };
    private readonly Button _start = new() { Content = "Add open tasks", Classes = { "accent" } };
    private readonly Button _stop = new() { Content = "Stop", IsVisible = false };
    private readonly Button _keep = new() { Content = "Cancel", IsCancel = true };
    private readonly Button _disconnect = new() { Content = "Disconnect", IsVisible = false };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ProgressBar _bar = new() { IsVisible = false };
    private readonly MicrosoftToDoMoveOptions _options;
    private readonly Func<string, IReadOnlyList<MicrosoftToDoListChoice>, BatchProgressViewModel, Task<string>> _move;
    private bool _working;

    public MicrosoftToDoMoveWindow(MicrosoftToDoMoveOptions options,
        Func<string, IReadOnlyList<MicrosoftToDoListChoice>, BatchProgressViewModel, Task<string>> move)
    {
        _options = options;
        _move = move;
        Title = "Bring in my To Do lists as projects";
        Width = 740;
        Height = 570;
        MinWidth = 540;
        MinHeight = 390;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        foreach (var list in options.Lists)
        {
            var space = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = options.Spaces.Select(item => new SpaceChoice(item.Id, item.Name)).ToArray() };
            var project = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
            AutomationProperties.SetName(space, $"Space for {list.Name}");
            AutomationProperties.SetName(project, $"Project for {list.Name}");
            var include = new CheckBox
            {
                Content = new TextBlock { Text = list.Name, TextWrapping = TextWrapping.Wrap },
                IsChecked = true,
                VerticalAlignment = VerticalAlignment.Center,
            };
            AutomationProperties.SetName(include, $"Add {list.Name}");
            var saved = options.Destinations.GetValueOrDefault(list.Id);
            var spaces = (SpaceChoice[])space.ItemsSource!;
            var savedSpace = spaces.FirstOrDefault(item => item.Id == saved?.SpaceId);
            space.SelectedItem = savedSpace ?? spaces.FirstOrDefault(item => item.Id == options.DefaultSpaceId) ?? spaces.FirstOrDefault();
            PopulateProjects(space, project, saved?.ProjectId);
            if (options.Destinations.ContainsKey(list.Id) &&
                (savedSpace is null || (project.SelectedItem as ProjectChoice) == Create && saved is not null))
                include.IsChecked = false;
            space.SelectionChanged += (_, _) => PopulateProjects(space, project);
            include.IsCheckedChanged += (_, _) => RenderStart();
            _rows.Add(new(list.Id, list.Name, include, space, project));
            _listRows.Children.Add(CreateRow(include, space, project));
        }
        RenderStart();

        var header = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = Title, Classes = { "dialog-title" } },
                new TextBlock
                {
                    Text = "Choose a destination for each list. Only open tasks are added. Future tasks wait in Connected until you select Add.",
                    TextWrapping = TextWrapping.Wrap,
                },
                CreateRow(Header("To Do list"), Header("Space"), Header("Openza project")),
            },
        };
        var scroll = new ScrollViewer { Content = _listRows };
        AutomationProperties.SetLiveSetting(_status, AutomationLiveSetting.Polite);
        AutomationProperties.SetName(_bar, "Adding Microsoft To Do tasks");
        var footer = new StackPanel
        {
            Spacing = 8,
            Children =
            {
                _status, _bar,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8,
                    Children = { _disconnect, _keep, _stop, _start },
                },
            },
        };
        var layout = new Grid { Margin = new Thickness(24), RowDefinitions = new RowDefinitions("Auto,*,Auto"), RowSpacing = 12 };
        Grid.SetRow(scroll, 1);
        Grid.SetRow(footer, 2);
        layout.Children.Add(header);
        layout.Children.Add(scroll);
        layout.Children.Add(footer);
        Content = layout;

        _start.Click += OnStart;
        _stop.Click += (_, _) => _progress.Stop();
        _keep.Click += (_, _) => Close(false);
        _disconnect.Click += (_, _) => Close(true);
        _progress.PropertyChanged += (_, _) => RenderProgress();
        Closing += (_, args) => args.Cancel = _working;
    }

    private static TextBlock Header(string text) => new() { Text = text, FontWeight = FontWeight.SemiBold };

    private static Grid CreateRow(Control list, Control space, Control project)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*,1.4*"), ColumnSpacing = 8 };
        Grid.SetColumn(space, 1);
        Grid.SetColumn(project, 2);
        row.Children.Add(list);
        row.Children.Add(space);
        row.Children.Add(project);
        return row;
    }

    private void PopulateProjects(ComboBox space, ComboBox project, string? projectId = null)
    {
        var spaceId = (space.SelectedItem as SpaceChoice)?.Id;
        ProjectChoice[] choices = [Create, .. _options.Projects.Where(item => item.SpaceId == spaceId)
            .Select(item => new ProjectChoice(item.Id, item.Name))];
        project.ItemsSource = choices;
        project.SelectedItem = projectId is null ? Create : choices.FirstOrDefault(item => item.Id == projectId) ?? Create;
    }

    private void RenderStart()
    {
        var count = _rows.Count(row => row.Include.IsChecked == true);
        _start.Content = count switch
        {
            0 when HasSavedList => "Save without these lists",
            0 => "Add open tasks",
            1 => "Add open tasks from 1 list",
            _ => $"Add open tasks from {count} lists",
        };
        _start.IsEnabled = count > 0 || HasSavedList;
    }

    // With every list unticked there is still something to save: a list linked last time is let go.
    private bool HasSavedList => _rows.Any(row => _options.Destinations.GetValueOrDefault(row.Id) is not null);

    private async void OnStart(object? sender, RoutedEventArgs e)
    {
        if (_working)
            return;

        _working = true;
        _listRows.IsEnabled = _keep.IsEnabled = _start.IsEnabled = false;
        _status.Text = "Preparing list destinations…";
        try
        {
            var choices = _rows.Select(row =>
            {
                var project = (ProjectChoice)row.Project.SelectedItem!;
                // A list without a space is left out.
                var spaceId = row.Include.IsChecked == true ? (row.Space.SelectedItem as SpaceChoice)?.Id : null;
                return new MicrosoftToDoListChoice(row.Id, row.Name, spaceId, spaceId is null ? null : project.Id);
            }).ToArray();
            _status.Text = await _move(_options.AccountId, choices, _progress);
            _keep.Content = "Keep connected";
            _disconnect.IsVisible = true;
            _start.IsVisible = false;
        }
        catch (Exception exception)
        {
            _status.Text = $"Could not bring in lists: {exception.Message}";
            _listRows.IsEnabled = _start.IsEnabled = true;
        }
        finally
        {
            _keep.IsEnabled = true;
            _working = false;
        }
    }

    private void RenderProgress()
    {
        _bar.IsVisible = _stop.IsVisible = _progress.IsRunning;
        _stop.IsEnabled = _progress.CanStop;
        if (_progress.IsRunning)
        {
            _bar.Maximum = _progress.Total;
            _bar.Value = _progress.Completed;
            _status.Text = $"Adding {_progress.Completed} of {_progress.Total}…";
        }
    }

    private sealed record SpaceChoice(string Id, string Name)
    {
        public override string ToString() => Name;
    }

    private sealed record ProjectChoice(string? Id, string Name)
    {
        public override string ToString() => Name;
    }

    private sealed record ListControls(string Id, string Name, CheckBox Include, ComboBox Space, ComboBox Project);
}
