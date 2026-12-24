using System.Globalization;
using Openza.Tasks.Core.Models;

namespace Openza.Tasks.Desktop.ViewModels.Editing;

/// <summary>
/// State of the repeat picker for one task. It reads a task's Openza repeat into simple choices
/// and turns the person's choices back into a rule. <see cref="RuleChosen"/> fires only when a
/// choice made in the picker gives a valid rule that differs from the task's current one.
/// </summary>
public sealed class RepeatPickerViewModel : ObservableObject
{
    public const int Never = 0, Daily = 1, Weekly = 2, Monthly = 3, Yearly = 4, AfterFinishing = 5;
    public const int EndsNever = 0, EndsOnDate = 1, EndsAfterTimes = 2;

    private static readonly DayOfWeek[] MondayFirst =
    [
        DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday,
        DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday,
    ];

    private bool _loading;
    private string? _currentRule;
    private DateOnly? _taskDate;
    private int _kindIndex;
    private decimal? _interval = 1;
    private readonly bool[] _weekdays = new bool[7];
    private bool _monthlyByWeekday;
    private decimal? _monthDay = 1;
    private int _weekOfMonthIndex;
    private int _monthWeekdayIndex;
    private int _yearMonthIndex;
    private decimal? _yearDay = 1;
    private int _afterUnitIndex;
    private int _endsIndex;
    private DateTime? _until;
    private decimal? _times = 2;
    private bool _isEditable;
    private bool _isOpen;
    private string? _providerRepeat;
    private string _summary = string.Empty;

    /// <summary>Raised with the new rule text, or null to stop repeating.</summary>
    public event Action<string?>? RuleChosen;
    public event Action? SkipRequested;
    public event Action? StopRequested;

    public void RequestSkip() => SkipRequested?.Invoke();
    public void RequestStop() => StopRequested?.Invoke();

    public IReadOnlyList<string> KindOptions { get; } =
        ["Doesn't repeat", "Daily", "Weekly", "Monthly", "Yearly", "After finishing"];
    public IReadOnlyList<string> WeekOfMonthOptions { get; } = ["First", "Second", "Third", "Fourth", "Last"];
    public IReadOnlyList<string> WeekdayOptions { get; } =
        MondayFirst.Select(day => CultureInfo.InvariantCulture.DateTimeFormat.GetDayName(day)).ToArray();
    public IReadOnlyList<string> MonthOptions { get; } =
        CultureInfo.InvariantCulture.DateTimeFormat.MonthNames.Take(12).ToArray();
    public IReadOnlyList<string> AfterUnitOptions { get; } = ["days", "weeks", "months", "years"];
    public IReadOnlyList<string> EndsOptions { get; } = ["Never ends", "Ends on", "Ends after"];

    public int KindIndex { get => _kindIndex; set { if (SetProperty(ref _kindIndex, value)) Changed(kindChanged: true); } }
    public decimal? Interval { get => _interval; set { if (SetProperty(ref _interval, value)) Changed(); } }
    public bool Monday { get => _weekdays[0]; set => SetWeekday(0, value); }
    public bool Tuesday { get => _weekdays[1]; set => SetWeekday(1, value); }
    public bool Wednesday { get => _weekdays[2]; set => SetWeekday(2, value); }
    public bool Thursday { get => _weekdays[3]; set => SetWeekday(3, value); }
    public bool Friday { get => _weekdays[4]; set => SetWeekday(4, value); }
    public bool Saturday { get => _weekdays[5]; set => SetWeekday(5, value); }
    public bool Sunday { get => _weekdays[6]; set => SetWeekday(6, value); }
    public bool MonthlyByDay { get => !_monthlyByWeekday; set { if (value) MonthlyByWeekday = false; } }
    public bool MonthlyByWeekday
    {
        get => _monthlyByWeekday;
        set
        {
            if (!SetProperty(ref _monthlyByWeekday, value)) return;
            OnPropertyChanged(nameof(MonthlyByDay));
            Changed();
        }
    }
    public decimal? MonthDay { get => _monthDay; set { if (SetProperty(ref _monthDay, value)) Changed(); } }
    public int WeekOfMonthIndex { get => _weekOfMonthIndex; set { if (SetProperty(ref _weekOfMonthIndex, value)) Changed(); } }
    public int MonthWeekdayIndex { get => _monthWeekdayIndex; set { if (SetProperty(ref _monthWeekdayIndex, value)) Changed(); } }
    public int YearMonthIndex { get => _yearMonthIndex; set { if (SetProperty(ref _yearMonthIndex, value)) Changed(); } }
    public decimal? YearDay { get => _yearDay; set { if (SetProperty(ref _yearDay, value)) Changed(); } }
    public int AfterUnitIndex { get => _afterUnitIndex; set { if (SetProperty(ref _afterUnitIndex, value)) Changed(); } }
    public int EndsIndex { get => _endsIndex; set { if (SetProperty(ref _endsIndex, value)) Changed(); } }
    public DateTime? UntilDate { get => _until; set { if (SetProperty(ref _until, value)) Changed(); } }
    public decimal? Times { get => _times; set { if (SetProperty(ref _times, value)) Changed(); } }

    public bool IsEditable { get => _isEditable; private set => SetProperty(ref _isEditable, value); }
    public string? ProviderRepeat { get => _providerRepeat; private set { if (SetProperty(ref _providerRepeat, value)) OnPropertyChanged(nameof(HasProviderRepeat)); } }
    public bool HasProviderRepeat => ProviderRepeat is not null;
    public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }

    public bool Repeats => KindIndex != Never;
    public bool ShowInterval => Repeats;
    public bool ShowWeekdays => KindIndex == Weekly;
    public bool ShowMonthly => KindIndex == Monthly;
    public bool ShowYearly => KindIndex == Yearly;
    public bool ShowAfterUnit => KindIndex == AfterFinishing;
    public bool ShowEnds => Repeats;
    public bool ShowUntil => Repeats && EndsIndex == EndsOnDate;
    public bool ShowTimes => Repeats && EndsIndex == EndsAfterTimes;
    public string IntervalUnit => KindIndex switch
    {
        Daily => Interval == 1 ? "day" : "days",
        Weekly => Interval == 1 ? "week" : "weeks",
        Monthly => Interval == 1 ? "month" : "months",
        Yearly => Interval == 1 ? "year" : "years",
        _ => "",
    };
    /// <summary>Skip and Stop repeating apply to the saved repeat of an open task.</summary>
    public bool CanSkipOrStop => IsEditable && _isOpen && _currentRule is not null;
    /// <summary>The last round has no next date to skip to; it can only be finished, deleted or stopped.</summary>
    public bool CanSkip => CanSkipOrStop && RepeatRule.TryParse(_currentRule, out var rule) && !rule.IsLastRound;

    /// <summary>Shows the task's current repeat without raising <see cref="RuleChosen"/>.</summary>
    public void Load(TaskItem? task)
    {
        _loading = true;
        try
        {
            _taskDate = task?.PlannedOn ?? task?.DeadlineOn ?? LocalDay(task?.PlannedAt) ?? LocalDay(task?.DeadlineAt);
            _isOpen = task?.IsOpen == true;
            var local = task is not null && task.IntegrationId == IntegrationIds.Local && !TaskFieldCapabilities.IsProviderLinked(task);
            IsEditable = local;
            ProviderRepeat = !local && !string.IsNullOrWhiteSpace(task?.EffectiveRecurrenceRule) ? task!.EffectiveRecurrenceRule : null;
            var hasRule = local && RepeatRule.TryParse(task!.RecurrenceRule, out var rule);
            _currentRule = hasRule ? task!.RecurrenceRule : null;
            SetDefaultsFromDate();
            if (hasRule) LoadRule(RepeatRule.Parse(task!.RecurrenceRule!));
            else KindIndex = Never;
            RefreshDerived(task);
        }
        finally
        {
            _loading = false;
        }
    }

    /// <summary>The rule the picker's choices describe, or null when they do not make one.</summary>
    public RepeatRule? BuildRule()
    {
        if (KindIndex == Never || Interval is not { } intervalValue) return null;
        var interval = (int)intervalValue;
        try
        {
            var rule = KindIndex switch
            {
                Daily => RepeatRule.Daily(interval),
                Weekly => RepeatRule.Weekly(MondayFirst.Where((_, index) => _weekdays[index]), interval),
                Monthly when MonthlyByWeekday => RepeatRule.MonthlyOnWeekday(
                    WeekOfMonthIndex == 4 ? RepeatRule.LastWeekOfMonth : WeekOfMonthIndex + 1, MondayFirst[MonthWeekdayIndex], interval),
                Monthly => RepeatRule.MonthlyOnDay((int)(MonthDay ?? 0), interval),
                Yearly => RepeatRule.Yearly(YearMonthIndex + 1, (int)(YearDay ?? 0), interval),
                _ => RepeatRule.AfterCompletion((RepeatFrequency)(AfterUnitIndex), interval),
            };
            if (EndsIndex == EndsOnDate && UntilDate is { } until) rule = rule.WithUntil(DateOnly.FromDateTime(until.Date));
            if (EndsIndex == EndsAfterTimes && Times is { } times) rule = rule.WithCount((int)times);
            return rule;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private void Changed(bool kindChanged = false)
    {
        if (_loading) return;
        if (kindChanged && KindIndex == Weekly && !_weekdays.Any(day => day))
            SetWeekdayQuietly(MondayIndex((_taskDate ?? Today()).DayOfWeek), true);
        RefreshDerived(null);
        if (KindIndex == Never)
        {
            if (_currentRule is not null) RuleChosen?.Invoke(null);
            return;
        }
        var text = BuildRule()?.ToString();
        if (text is not null && text != _currentRule) RuleChosen?.Invoke(text);
    }

    private void RefreshDerived(TaskItem? task)
    {
        var rule = KindIndex == Never ? null : BuildRule();
        Summary = KindIndex == Never ? "" : rule is null ? "Choose when it repeats." : rule.Describe();
        foreach (var name in new[]
        {
            nameof(Repeats), nameof(ShowInterval), nameof(ShowWeekdays), nameof(ShowMonthly), nameof(ShowYearly),
            nameof(ShowAfterUnit), nameof(ShowEnds), nameof(ShowUntil), nameof(ShowTimes), nameof(IntervalUnit), nameof(CanSkipOrStop), nameof(CanSkip),
        })
            OnPropertyChanged(name);
    }

    private void LoadRule(RepeatRule rule)
    {
        Interval = rule.Interval;
        if (rule.Mode == RepeatMode.AfterCompletion)
        {
            KindIndex = AfterFinishing;
            AfterUnitIndex = (int)rule.Frequency;
        }
        else
        {
            KindIndex = rule.Frequency switch
            {
                RepeatFrequency.Daily => Daily,
                RepeatFrequency.Weekly => Weekly,
                RepeatFrequency.Monthly => Monthly,
                _ => Yearly,
            };
            if (rule.Frequency == RepeatFrequency.Weekly)
                for (var index = 0; index < 7; index++) SetWeekdayQuietly(index, rule.Weekdays.Contains(MondayFirst[index]));
            if (rule.Frequency == RepeatFrequency.Monthly)
            {
                MonthlyByWeekday = rule.WeekOfMonth is not null;
                if (rule.WeekOfMonth is int week)
                {
                    WeekOfMonthIndex = week == RepeatRule.LastWeekOfMonth ? 4 : week - 1;
                    MonthWeekdayIndex = MondayIndex(rule.Weekdays[0]);
                }
                else MonthDay = rule.MonthDay;
            }
            if (rule.Frequency == RepeatFrequency.Yearly)
            {
                YearMonthIndex = rule.Month!.Value - 1;
                YearDay = rule.MonthDay;
            }
        }
        EndsIndex = rule.Until is not null ? EndsOnDate : rule.Count is not null ? EndsAfterTimes : EndsNever;
        if (rule.Until is { } until) UntilDate = until.ToDateTime(TimeOnly.MinValue);
        if (rule.Count is { } count) Times = count;
    }

    private void SetDefaultsFromDate()
    {
        var date = _taskDate ?? Today();
        Interval = 1;
        for (var index = 0; index < 7; index++) SetWeekdayQuietly(index, false);
        MonthlyByWeekday = false;
        MonthDay = date.Day;
        var week = (date.Day - 1) / 7;
        WeekOfMonthIndex = week >= 4 ? 4 : week;
        MonthWeekdayIndex = MondayIndex(date.DayOfWeek);
        YearMonthIndex = date.Month - 1;
        YearDay = date.Day;
        AfterUnitIndex = 0;
        EndsIndex = EndsNever;
        UntilDate = null;
        Times = 2;
    }

    private void SetWeekday(int index, bool value)
    {
        if (_weekdays[index] == value) return;
        SetWeekdayQuietly(index, value);
        Changed();
    }

    private void SetWeekdayQuietly(int index, bool value)
    {
        _weekdays[index] = value;
        OnPropertyChanged(MondayFirst[index].ToString());
    }

    private static int MondayIndex(DayOfWeek day) => Array.IndexOf(MondayFirst, day);
    private static DateOnly Today() => DateOnly.FromDateTime(DateTime.Now);
    private static DateOnly? LocalDay(DateTimeOffset? moment) =>
        moment is { } value ? DateOnly.FromDateTime(value.ToLocalTime().DateTime) : null;
}
