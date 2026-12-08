using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Markup;
using SandUp.Application;
using SandUp.Domain;
using static SandUp.Desktop.JournalWidgets;

namespace SandUp.Desktop;

internal sealed class JournalRepeatEditor : StackPanel
{
    private readonly ComboBox frequency = new()
    {
        ItemsSource = new[] { "从不", "每天", "周一至周五", "每周指定星期", "每周一次" },
        Width = 100, MinHeight = 28, FontSize = 12
    };
    private readonly DatePicker date = new()
    {
        Width = 124, FontSize = 12, Tag = "生效日期", SelectedDateFormat = DatePickerFormat.Short,
        Foreground = UiTheme.JournalAccent, Language = XmlLanguage.GetLanguage("zh-CN"), FirstDayOfWeek = DayOfWeek.Monday
    };
    private readonly WrapPanel weekdays = new() { Visibility = Visibility.Collapsed };
    private readonly (CheckBox Choice, int Mask)[] picks;
    private readonly Button save = Button("保存", "保存重复安排");
    private readonly WrapPanel actions;
    private readonly TextBlock error = Text("", true);
    private readonly Func<DateOnly> today;
    private readonly Func<TaskRepeatRule, Task<bool>> write;
    private TaskRepeatRule? saved;
    private DateOnly baseline;
    private bool ready, restoring;

    public Guid TaskId { get; }
    public event Action? Edited;
    public bool HasChanges => ready &&
        (Kind != (saved?.Kind ?? TaskRepeatKind.Paused) || Days != (saved?.Days ?? 0) ||
         date.SelectedDate != baseline.ToDateTime(TimeOnly.MinValue));

    private TaskRepeatKind Kind => (TaskRepeatKind)frequency.SelectedIndex;
    private int Days => Kind == TaskRepeatKind.SelectedDays ? picks.Sum(pick => pick.Choice.IsChecked == true ? pick.Mask : 0) : 0;

    public JournalRepeatEditor(Guid taskId, Func<DateOnly> today, Func<Guid, Task<TaskRepeatRule?>> read,
        Func<TaskRepeatRule, Task<bool>> write)
    {
        TaskId = taskId;
        this.today = today;
        this.write = write;
        Name = "JournalRepeatEditor";
        Margin = new Thickness(0, 4, 0, 0);
        AutomationProperties.SetName(frequency, "重复频率");
        AutomationProperties.SetName(date, "生效日期");
        frequency.IsEnabled = date.IsEnabled = false;
        var frequencyField = new Border
        {
            Child = frequency, BorderBrush = UiTheme.JournalLine, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(5)
        };
        var (frequencyPhrase, frequencyLabel) = Phrase(frequencyField);
        var (datePhrase, dateLabel) = Phrase(date);
        Children.Add(new WrapPanel { Children = { frequencyPhrase, datePhrase } });
        ArrangePhrases(compact: true);
        SizeChanged += (_, e) =>
        {
            if (e.WidthChanged) ArrangePhrases(compact: e.NewSize.Width < 156);
        };

        var weekLabels = new[] { "周一", "周二", "周三", "周四", "周五", "周六", "周日" };
        picks = weekLabels.Select((label, index) => (new CheckBox
        {
            Content = label, Margin = new Thickness(0, 3, 8, 2)
        }, 1 << ((index + (int)DayOfWeek.Monday) % 7))).ToArray();
        foreach (var (choice, _) in picks)
        {
            weekdays.Children.Add(choice);
            choice.Checked += (_, _) => ChangeFrequency();
            choice.Unchecked += (_, _) => ChangeFrequency();
        }
        var cancel = Button("取消", "取消修改重复安排");
        actions = Actions(cancel, save);
        actions.Visibility = Visibility.Collapsed;
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        error.Visibility = Visibility.Collapsed;
        Children.Add(weekdays);
        Children.Add(error);
        Children.Add(actions);

        cancel.Click += (_, _) => Restore();
        save.Click += async (_, _) => await SaveAsync();
        frequency.SelectionChanged += (_, _) => ChangeFrequency();
        date.SelectedDateChanged += (_, _) => Update();
        date.DateValidationError += (_, e) =>
        {
            e.ThrowException = false;
            error.Text = "请选择有效的生效日期。";
            error.Visibility = Visibility.Visible;
        };
        Loaded += LoadAsync;

        void ArrangePhrases(bool compact)
        {
            ArrangePhrase(frequencyField, frequencyLabel, compact, "重复频率", "重复，从");
            ArrangePhrase(date, dateLabel, compact, "生效日期", "开始");
        }

        async void LoadAsync(object sender, RoutedEventArgs args)
        {
            Loaded -= LoadAsync;
            try { saved = await read(TaskId); }
            catch (Exception exception)
            {
                ErrorLog.Report("journal.read-repeat", exception);
                error.Text = "重复安排暂时无法读取。";
                error.Visibility = Visibility.Visible;
                return;
            }
            ready = true;
            frequency.IsEnabled = date.IsEnabled = true;
            Restore();
        }
    }

    public async Task<bool> SaveAsync()
    {
        if (!HasChanges) return true;
        if (ReadDraft() is not { } rule)
        {
            error.Text = Kind == TaskRepeatKind.SelectedDays && Days == 0 ? "请至少选一个星期几。" : "生效日期须为今天或以后。";
            error.Visibility = Visibility.Visible;
            BringIntoView();
            return false;
        }
        if (!await write(rule)) return false;
        saved = rule;
        Restore();
        return true;
    }

    public void Restore()
    {
        restoring = true;
        var minimum = today();
        baseline = saved?.Start ?? minimum;
        frequency.SelectedIndex = (int)(saved?.Kind ?? TaskRepeatKind.Paused);
        foreach (var (choice, mask) in picks) choice.IsChecked = ((saved?.Days ?? 0) & mask) != 0;
        date.SelectedDate = null;
        date.BlackoutDates.Clear();
        date.DisplayDateStart = (baseline < minimum ? baseline : minimum).ToDateTime(TimeOnly.MinValue);
        if (baseline.DayNumber + 1 < minimum.DayNumber)
            date.BlackoutDates.Add(new(baseline.AddDays(1).ToDateTime(TimeOnly.MinValue), minimum.AddDays(-1).ToDateTime(TimeOnly.MinValue)));
        date.SelectedDate = baseline.ToDateTime(TimeOnly.MinValue);
        restoring = false;
        Update();
    }

    private void ChangeFrequency()
    {
        if (!ready || restoring) return;
        var minimum = today().ToDateTime(TimeOnly.MinValue);
        if (date.SelectedDate < minimum) date.SelectedDate = minimum;
        Update();
    }

    private void Update()
    {
        if (!ready || restoring) return;
        error.Visibility = Visibility.Collapsed;
        weekdays.Visibility = Kind == TaskRepeatKind.SelectedDays ? Visibility.Visible : Visibility.Collapsed;
        actions.Visibility = HasChanges ? Visibility.Visible : Visibility.Collapsed;
        save.IsEnabled = ReadDraft() is not null;
        Edited?.Invoke();
    }

    private TaskRepeatRule? ReadDraft()
    {
        if (date.SelectedDate is not { } picked || frequency.SelectedIndex < 0) return null;
        var start = DateOnly.FromDateTime(picked);
        int days = Days;
        return start < today() || Kind == TaskRepeatKind.SelectedDays && days == 0 ? null : new(TaskId, start, Kind, days);
    }

    private static (Grid Panel, TextBlock Label) Phrase(FrameworkElement field)
    {
        var label = Text("");
        label.FontSize = 12;
        label.VerticalAlignment = VerticalAlignment.Center;
        var panel = new Grid { Margin = new Thickness(0, 0, 0, 3), Children = { field, label } };
        panel.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        panel.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        panel.RowDefinitions.Add(new() { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new() { Height = GridLength.Auto });
        field.HorizontalAlignment = HorizontalAlignment.Left;
        return (panel, label);
    }

    private static void ArrangePhrase(FrameworkElement field, TextBlock label, bool compact, string caption, string suffix)
    {
        label.Text = compact ? caption : suffix;
        label.Margin = compact ? new Thickness(0, 0, 0, 1) : new Thickness(4, 0, 2, 0);
        Grid.SetColumn(label, compact ? 0 : 1);
        Grid.SetRow(field, compact ? 1 : 0);
    }
}
