using System.Collections.ObjectModel;

namespace Openza.Tasks.Desktop.ViewModels;

public enum CalendarViewMode
{
    List,
    Day,
    Week,
}

public sealed class CalendarWeekDayColumnViewModel : ObservableObject
{
    private bool _isToday;

    public CalendarWeekDayColumnViewModel(DateOnly date, bool isToday)
    {
        Date = date;
        _isToday = isToday;
    }

    public DateOnly Date { get; }
    public string DayName => Date.ToDateTime(TimeOnly.MinValue).ToString("ddd");
    public string DayNumber => Date.Day.ToString();
    public string FullDateText => Date.ToDateTime(TimeOnly.MinValue).ToString("dddd, d MMMM");
    public string HeaderAccessibleName => IsToday ? $"{FullDateText}, Today" : FullDateText;

    public bool IsToday
    {
        get => _isToday;
        internal set
        {
            if (!SetProperty(ref _isToday, value)) return;
            OnPropertyChanged(nameof(HeaderAccessibleName));
        }
    }

    public ObservableCollection<CalendarDayBlockViewModel> Blocks { get; } = [];
    public ObservableCollection<TaskListItemViewModel> AllDayTasks { get; } = [];
    public bool HasAllDayTasks => AllDayTasks.Count > 0;
}
