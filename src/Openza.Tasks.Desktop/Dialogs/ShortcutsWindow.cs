using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Openza.Tasks.Desktop.Commands;

namespace Openza.Tasks.Desktop.Dialogs;

/// <summary>One line of the shortcuts window: what a key does and its keys.</summary>
public sealed record ShortcutRow(string Name, string Keys, string Spoken);

/// <summary>
/// The F1 window: every shortcut in the catalogue, and nothing else, grouped as General, Go to and Tasks.
/// A plain list (design pass, 2026-12-25): no boxes, keys right-aligned in the quiet secondary colour.
/// Arrows move within a group, Tab between groups, and each line is spoken as "Complete or reopen, Control Enter".
/// </summary>
public sealed class ShortcutsWindow : Window
{
    /// <param name="listName">The sidebar list a number opens, such as "Inbox" for 1, or null if there is none.</param>
    public ShortcutsWindow(Func<int, string?> listName)
    {
        Title = "Keyboard shortcuts"; Width = 520; Height = 640; MinWidth = 420; MinHeight = 360;
        ShowInTaskbar = false; WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var panel = new StackPanel { Margin = new Thickness(24), Spacing = 4 };
        panel.Children.Add(new TextBlock { Text = "Keyboard shortcuts", Classes = { "dialog-title" }, Margin = new Thickness(0, 0, 0, 8) });
        foreach (var group in Rows(listName).GroupBy(row => row.Group))
        {
            var heading = new TextBlock { Text = group.Key, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 12, 0, 2) };
            AutomationProperties.SetHeadingLevel(heading, 2);
            panel.Children.Add(heading);
            var list = new ListBox
            {
                ItemsSource = group.Select(row => row.Row).ToArray(),
                Background = Brushes.Transparent,
                ItemTemplate = new FuncDataTemplate<ShortcutRow?>((row, _) => RowView(row)),
            };
            AutomationProperties.SetName(list, group.Key);
            list.ContainerPrepared += (_, e) =>
            {
                if (e.Container.DataContext is ShortcutRow row)
                    AutomationProperties.SetName(e.Container, $"{row.Name}, {row.Spoken}");
            };
            panel.Children.Add(list);
        }

        var close = new Button { Content = "Close", IsCancel = true, IsDefault = true, HorizontalAlignment = HorizontalAlignment.Right };
        close.Click += (_, _) => Close();
        var footer = new Border { Padding = new Thickness(24, 12), Child = close };
        Grid.SetRow(footer, 1);
        Content = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            Children = { new ScrollViewer { Content = panel }, footer },
        };
        KeyDown += (_, e) =>
        {
            if (e.Key is Key.Escape or Key.F1 && e.KeyModifiers == KeyModifiers.None)
            {
                e.Handled = true;
                Close();
            }
        };
    }

    /// <summary>The lines, in catalogue order. Go-to-list lines name the list each number opens.</summary>
    public static IReadOnlyList<(string Group, ShortcutRow Row)> Rows(Func<int, string?> listName)
    {
        var rows = new List<(string, ShortcutRow)>();
        foreach (var command in ShortcutCatalog.Commands)
        {
            var name = command.Name;
            if (ShortcutCatalog.ListNumber(command.Id) is { } number)
            {
                if (listName(number) is not { } list) continue;
                name = $"Go to {list}";
            }
            rows.Add((command.Group, new ShortcutRow(name, ShortcutCatalog.Describe(command),
                string.Join(" or ", command.Gestures.Select(ShortcutCatalog.Speak)))));
        }
        return rows;
    }

    private static Control RowView(ShortcutRow? row)
    {
        // A recycled container is briefly given no item.
        if (row is null) return new Panel();
        var keys = new TextBlock { Text = row.Keys, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        keys.Bind(TextBlock.ForegroundProperty, keys.GetResourceObservable("OpenzaTextSecondaryBrush"));
        Grid.SetColumn(keys, 1);
        return new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 16,
            Children = { new TextBlock { Text = row.Name, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center }, keys },
        };
    }
}
