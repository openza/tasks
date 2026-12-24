using System.Collections.ObjectModel;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Openza.Tasks.Application.Tasks;

namespace Openza.Tasks.Desktop.Dialogs;

public sealed partial class LabelPickerWindow : Window
{
    private IReadOnlyList<LabelChoice> _allChoices;
    private bool _isLabelSpacePressed;

    public LabelPickerWindow()
        : this([], [])
    {
    }

    public LabelPickerWindow(IEnumerable<string> labels, IEnumerable<string> selectedLabels)
    {
        InitializeComponent();
        var selected = selectedLabels.ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        _allChoices = labels
            .Distinct(StringComparer.CurrentCultureIgnoreCase)
            .OrderBy(label => label, StringComparer.CurrentCultureIgnoreCase)
            .Select(label => new LabelChoice(label, selected.Contains(label)))
            .ToList();
        LabelsList.ItemsSource = FilteredChoices;
        LabelsList.AddHandler(KeyDownEvent, OnLabelKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnLabelKeyUp, RoutingStrategies.Tunnel, handledEventsToo: true);
        Deactivated += (_, _) => _isLabelSpacePressed = false;
        RefreshChoices();
    }

    private bool _forSelection;

    // For several tasks each label is on all, some or none of them, and only the ones changed here are written.
    public static LabelPickerWindow ForSelection(IReadOnlyList<(string Name, int Tasks)> labels, int taskCount)
    {
        var dialog = new LabelPickerWindow([], []) { _forSelection = true };
        dialog._allChoices = labels.OrderBy(label => label.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(label => new LabelChoice(label.Name,
                label.Tasks == 0 ? false : label.Tasks >= taskCount ? true : null, forSelection: true))
            .ToList();
        dialog.Subtitle.Text = "Tick to add to every selected task, untick to remove. Other labels stay as they are.";
        dialog.RefreshChoices();
        return dialog;
    }

    private ObservableCollection<LabelChoice> FilteredChoices { get; } = [];

    private void OnOpened(object? sender, EventArgs e) => SearchBox.Focus();

    private void OnSearchChanged(object? sender, TextChangedEventArgs e) => RefreshChoices();

    private void OnLabelKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || e.Source is not Control source) return;
        if (_isLabelSpacePressed)
        {
            e.Handled = true;
            return;
        }
        if (source is CheckBox || source.FindAncestorOfType<CheckBox>() is not null) return;
        var row = source as ListBoxItem ?? source.FindAncestorOfType<ListBoxItem>();
        var checkbox = row?.GetVisualDescendants().OfType<CheckBox>().FirstOrDefault();
        if (checkbox is null) return;
        _isLabelSpacePressed = true;
        // Same order as a click: ticked, then "some" where the label started that way, then unticked.
        checkbox.SetCurrentValue(CheckBox.IsCheckedProperty, checkbox.IsChecked switch
        {
            false => true,
            true => checkbox.IsThreeState ? (bool?)null : false,
            _ => false,
        });
        e.Handled = true;
    }

    private void OnLabelKeyUp(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || !_isLabelSpacePressed) return;
        _isLabelSpacePressed = false;
        e.Handled = true;
    }

    private void RefreshChoices()
    {
        var search = SearchBox.Text?.Trim() ?? string.Empty;
        FilteredChoices.Clear();
        foreach (var choice in _allChoices.Where(choice => choice.Name.Contains(search, StringComparison.CurrentCultureIgnoreCase)))
        {
            FilteredChoices.Add(choice);
        }
    }

    private void OnCancelClicked(object? sender, RoutedEventArgs e) => Close(null);

    private void OnApplyClicked(object? sender, RoutedEventArgs e)
    {
        var created = (NewLabelsBox.Text ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (_forSelection)
        {
            Close(new TaskLabelChange(
                _allChoices.Where(choice => choice.IsChanged && choice.State == true).Select(choice => choice.Name)
                    .Concat(created).Distinct(StringComparer.CurrentCultureIgnoreCase).ToArray(),
                _allChoices.Where(choice => choice.IsChanged && choice.State == false).Select(choice => choice.Name)
                    .Except(created, StringComparer.CurrentCultureIgnoreCase).ToArray()));
            return;
        }
        var labels = _allChoices.Where(choice => choice.State == true).Select(choice => choice.Name)
            .Concat(created)
            .Distinct(StringComparer.CurrentCultureIgnoreCase);
        Close(string.Join(", ", labels));
    }
}

public sealed class LabelChoice(string name, bool? state, bool forSelection = false) : INotifyPropertyChanged
{
    private readonly bool? _initial = state;
    private bool? _state = state;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Name { get; } = name;
    public bool IsThreeState => _initial is null;
    public bool IsChanged => _state != _initial;
    public bool IsSelected { get => State == true; set => State = value; }

    public bool? State
    {
        get => _state;
        set
        {
            if (_state == value) return;
            _state = value;
            foreach (var property in new[] { nameof(State), nameof(SelectionText), nameof(AccessibleName) })
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
        }
    }

    public string? SelectionText => !forSelection ? null : State switch
    {
        true => "On all selected tasks",
        false => "On no selected tasks",
        _ => "On some selected tasks",
    };

    public string AccessibleName => SelectionText is { } text ? $"{Name}, {char.ToLowerInvariant(text[0])}{text[1..]}" : Name;
}
