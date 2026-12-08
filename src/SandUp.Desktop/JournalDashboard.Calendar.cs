using System.Collections.Immutable;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using SandUp.Application;
using SandUp.Domain;
using static SandUp.Desktop.JournalWidgets;

namespace SandUp.Desktop;

internal sealed partial class JournalDashboard
{
    private const double CalendarWidth = 260;

    private sealed class MonthCalendarView(ContentControl view, Button moon)
    {
        public ContentControl View { get; } = view;
        public Button Moon { get; } = moon;
        public Func<Task> Refresh { get; set; } = () => Task.CompletedTask;
        public Action? Toggle { get; set; }
    }

    private async Task<MonthCalendarView> MonthCalendarAsync(DateOnly focus, PeriodKey? activePeriod = null)
    {
        var holder = new ContentControl
        {
            Name = "JournalMonthCalendar",
            Width = CalendarWidth,
            HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Top
        };
        var displayed = focus;
        var moon = new PixelMoonView
        {
            Name = "JournalPixelMoon",
            Date = focus, LayoutTransform = new ScaleTransform(1.25, 1.25), IsHitTestVisible = false
        };
        var moonButton = Button("展开日历");
        StyleCalendarButton(moonButton);
        moonButton.Content = moon;
        moonButton.Background = UiTheme.CalendarMoonSurface;
        moonButton.BorderBrush = UiTheme.CalendarMoonBorder;
        moonButton.Padding = new Thickness(2);
        moonButton.Width = moonButton.Height = 46;
        moonButton.HorizontalAlignment = HorizontalAlignment.Right;
        moonButton.SetBinding(ToolTipProperty, new Binding(nameof(PixelMoonView.ToolTip)) { Source = moon });
        var calendar = new MonthCalendarView(holder, moonButton);
        calendar.Refresh = () => FillAsync(displayed);
        moonButton.Click += (_, _) => calendar.Toggle?.Invoke();
        await FillAsync(focus);
        return calendar;

        async Task FillAsync(DateOnly date)
        {
            var month = PeriodKey.For(PeriodKind.Month, date);
            var year = PeriodKey.For(PeriodKind.Year, date);
            var plans = store.ReadPlansAsync([year, month, .. month.ChildPeriods()]);
            var days = store.ReadCalendarAsync(CalendarRange(month));
            await Task.WhenAll(plans, days);
            var periodPlans = (await plans).ToDictionary(plan => plan.Period);
            var start = month.Range().Start;
            var moonDefaultDate = focus.Year == month.Year && focus.Month == month.Unit ? focus : date;

            moon.Date = moonDefaultDate;

            var yearPlan = periodPlans[year];
            var prevYear = BrowseArrow("‹", "上一年", () => start.AddYears(-1), start.Year > 1);
            var yearLink = DecoratePeriodLink(
                PlanLink(yearPlan, date, $"{year.Year}年", calendar: true),
                $"{year.Year}年", yearPlan.Revision > 0, active: activePeriod == year);
            var nextYear = BrowseArrow("›", "下一年", () => start.AddYears(1), start.Year < 9999);

            var yearCluster = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { prevYear, yearLink, nextYear }
            };

            var monthPlan = periodPlans[month];
            var prevMonth = BrowseArrow("‹", "上月", () => start.AddMonths(-1), start > DateOnly.MinValue);
            var monthLink = DecoratePeriodLink(
                PlanLink(monthPlan, date, $"{month.Unit}月", calendar: true),
                $"{month.Unit}月", monthPlan.Revision > 0, active: activePeriod == month);
            var nextMonth = BrowseArrow("›", "下月", () => start.AddMonths(1), start < new DateOnly(9999, 12, 1));

            var monthCluster = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(3, 0, 0, 0),
                Children = { prevMonth, monthLink, nextMonth }
            };

            var leftHeader = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Children = { yearCluster, monthCluster }
            };

            var todayButton = Button("今", "回到今天");
            todayButton.ToolTip = "回到今天";
            todayButton.Click += async (_, _) =>
            {
                var currentToday = today();
                if (activePeriod is null && focus == currentToday)
                    await RunAsync(() => FillAsync(currentToday));
                else
                    await NavigateAsync(() => ShowDayAsync(currentToday));
            };
            StyleCalendarButton(todayButton, 6);
            todayButton.MinWidth = 24;
            todayButton.Height = 22;
            todayButton.FontSize = 10.5;
            todayButton.FontWeight = FontWeights.SemiBold;
            todayButton.Background = UiTheme.CalendarChip;
            todayButton.Foreground = UiTheme.Blue;
            todayButton.Padding = new Thickness(4, 0, 4, 0);
            DockPanel.SetDock(todayButton, Dock.Right);

            var topBar = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
            topBar.Children.Add(todayButton);
            topBar.Children.Add(leftHeader);

            var headerDivider = new Border
            {
                Height = 1,
                Background = UiTheme.Line,
                Opacity = 0.45,
                Margin = new Thickness(0, 0, 0, 7)
            };

            var grid = BuildCalendar(month, focus, activePeriod, (await days).Days, periodPlans, target => moon.Date = target, moonDefaultDate);
            var card = Card(topBar, headerDivider, grid);
            card.Background = UiTheme.Raised;
            card.CornerRadius = new CornerRadius(14);
            card.Padding = new Thickness(10, 10, 10, 10);
            card.Margin = new Thickness(0);
            holder.Content = card;
            displayed = date;
        }

        Button BrowseArrow(string label, string hint, Func<DateOnly> target, bool enabled)
        {
            var button = Button(label, hint);
            button.ToolTip = hint;
            button.IsEnabled = enabled;
            StyleCalendarButton(button, 5);
            button.Width = 13;
            button.Height = 22;
            button.FontSize = 12;
            button.Foreground = UiTheme.Muted;
            button.Click += async (_, _) => await RunAsync(() => FillAsync(target()));
            return button;
        }
    }

    private static Button DecoratePeriodLink(Button button, string text, bool hasPlan, bool active)
    {
        StyleCalendarButton(button, 6);
        button.FontSize = 12;
        button.FontWeight = FontWeights.SemiBold;
        button.Padding = new Thickness(3, 1, 3, 1);
        button.Margin = new Thickness(0);
        if (active)
        {
            button.Background = UiTheme.CalendarActive;
            button.BorderBrush = UiTheme.Blue;
            button.BorderThickness = new Thickness(1);
            button.Foreground = UiTheme.PureWhite;
        }

        if (hasPlan)
        {
            button.Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center },
                    new Border
                    {
                        Width = 3.5, Height = 3.5, CornerRadius = new CornerRadius(2),
                        Background = UiTheme.Green, Margin = new Thickness(3, 0, 0, 0),
                        VerticalAlignment = VerticalAlignment.Center
                    }
                }
            };
        }
        else
        {
            button.Content = text;
        }
        return button;
    }

    private static void StyleCalendarButton(Button button, double cornerRadius = 7)
    {
        button.Template = CalendarButtonTemplate(cornerRadius);
        button.Cursor = Cursors.Hand;
        button.Background = Brushes.Transparent;
        button.BorderBrush = Brushes.Transparent;
        button.BorderThickness = new Thickness(1);
        button.Foreground = UiTheme.Text;
        button.Margin = new Thickness(0);
        button.Padding = new Thickness(0);
        button.MinHeight = 0;
    }

    private static ControlTemplate CalendarButtonTemplate(double cornerRadius = 7)
    {
        var surface = new FrameworkElementFactory(typeof(Border)) { Name = "CellSurface" };
        surface.SetValue(Border.CornerRadiusProperty, new CornerRadius(cornerRadius));
        surface.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        surface.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        surface.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        surface.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));

        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        surface.AppendChild(presenter);

        var template = new ControlTemplate(typeof(Button)) { VisualTree = surface };

        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, UiTheme.Hover, "CellSurface"));
        template.Triggers.Add(hover);

        var pressed = new Trigger { Property = ButtonBase.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(Border.BackgroundProperty, UiTheme.Selected, "CellSurface"));
        template.Triggers.Add(pressed);

        var focused = new Trigger { Property = UIElement.IsKeyboardFocusedProperty, Value = true };
        focused.Setters.Add(new Setter(Border.BorderBrushProperty, UiTheme.Green, "CellSurface"));
        focused.Setters.Add(new Setter(Border.BorderThicknessProperty, new Thickness(1.5), "CellSurface"));
        template.Triggers.Add(focused);

        var disabled = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabled.Setters.Add(new Setter(UIElement.OpacityProperty, 0.28));
        template.Triggers.Add(disabled);

        return template;
    }

    private static JournalDateRange CalendarRange(PeriodKey month)
    {
        var range = month.Range();
        var start = Math.Max(DateOnly.MinValue.DayNumber, range.Start.DayNumber - MondayIndex(range.Start));
        var end = Math.Min(DateOnly.MaxValue.DayNumber, range.End.DayNumber + 6 - MondayIndex(range.End));
        return new(DateOnly.FromDayNumber(start), DateOnly.FromDayNumber(end));
    }

    private Grid BuildCalendar(PeriodKey month, DateOnly focus, PeriodKey? activePeriod,
        ImmutableArray<JournalDay> days, IReadOnlyDictionary<PeriodKey, PeriodPlan> plans,
        Action<DateOnly> onPreviewDate, DateOnly moonDefaultDate)
    {
        var range = month.Range();
        var dateFacts = days.ToDictionary(day => day.Date);
        var calendar = new Grid { Name = "JournalPlanCalendar" };
        calendar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        calendar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(7) });
        for (var column = 0; column < 7; column++) calendar.ColumnDefinitions.Add(new ColumnDefinition());
        calendar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var weekHeader = new TextBlock
        {
            Text = "周",
            FontSize = 10,
            Foreground = UiTheme.Muted,
            Opacity = 0.65,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 4)
        };
        AddAt(weekHeader, 0, 0);

        for (var column = 0; column < 7; column++)
        {
            var label = new TextBlock
            {
                Text = "一二三四五六日"[column].ToString(),
                FontSize = 10.5,
                FontWeight = FontWeights.Medium,
                Foreground = UiTheme.Muted,
                Opacity = column >= 5 ? 0.58 : 0.80,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 0, 0, 4)
            };
            AddAt(label, 0, column + 2);
        }

        int start = range.Start.DayNumber - MondayIndex(range.Start);
        var now = today();
        var row = 1;
        for (int weekStart = start; weekStart <= range.End.DayNumber; weekStart += 7, row++)
        {
            calendar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var weekFocus = DateOnly.FromDayNumber(Math.Max(range.Start.DayNumber, weekStart));
            var weekKey = PeriodKey.For(PeriodKind.Week, weekFocus);
            var weekPlan = plans[weekKey];
            var week = PlanLink(weekPlan, weekFocus, weekKey.Unit.ToString(), calendar: true);
            StyleCalendarButton(week, 6);
            week.Height = 28;
            week.Margin = new Thickness(0, 1, 0, 1);
            week.FontSize = 10;
            if (activePeriod == weekKey)
            {
                week.Background = UiTheme.CalendarActive;
                week.BorderBrush = UiTheme.Blue;
                week.BorderThickness = new Thickness(1.2);
                week.Foreground = UiTheme.PureWhite;
                week.FontWeight = FontWeights.SemiBold;
            }
            else if (weekPlan.Revision > 0)
            {
                week.Background = UiTheme.CalendarPlanTint;
                week.Foreground = UiTheme.Green;
                week.FontWeight = FontWeights.SemiBold;
            }
            else
            {
                week.Foreground = UiTheme.Muted;
                week.Opacity = 0.70;
            }
            AddAt(week, row, 0);

            for (int column = 0; column < 7; column++)
            {
                var number = weekStart + column;
                if (number < DateOnly.MinValue.DayNumber || number > DateOnly.MaxValue.DayNumber) continue;
                var date = DateOnly.FromDayNumber(number);
                var hasRecord = dateFacts.TryGetValue(date, out var info) && info.HasPlan;
                var holiday = ChinaHolidayCalendar.Find(date);
                bool isRestDay = holiday is not null ? !holiday.IsMakeupWorkday : date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
                var button = Link(date.Day.ToString(), () => ShowDayAsync(date), $"{date:yyyy-MM-dd} 每日任务");
                button.Tag = date;
                StyleCalendarButton(button, 7);
                button.Height = 28;
                button.Margin = new Thickness(1);

                var dayLabel = new TextBlock
                {
                    Name = "JournalCalendarDayNumber",
                    Text = date.Day.ToString(),
                    FontSize = 11.5,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 0, 0, 1)
                };
                if (isRestDay) dayLabel.Foreground = UiTheme.Warning;
                else if (holiday?.IsMakeupWorkday == true) dayLabel.Foreground = UiTheme.Text;
                var dot = new Border
                {
                    Name = "JournalCalendarRecordDot",
                    Width = 3.5,
                    Height = 3.5,
                    CornerRadius = new CornerRadius(2),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Background = hasRecord ? UiTheme.Green : Brushes.Transparent
                };
                button.Content = new StackPanel
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { dayLabel, dot }
                };

                bool isToday = date == now;
                bool isSelected = activePeriod is null && date == focus;
                if (isSelected && isToday)
                {
                    button.Background = UiTheme.CalendarSelectedToday;
                    button.BorderBrush = UiTheme.Green;
                    button.BorderThickness = new Thickness(1.5);
                    button.Foreground = UiTheme.PureWhite;
                    button.FontWeight = FontWeights.SemiBold;
                }
                else if (isSelected)
                {
                    button.Background = UiTheme.CalendarSelected;
                    button.BorderBrush = UiTheme.Blue;
                    button.BorderThickness = new Thickness(1.2);
                    button.Foreground = UiTheme.PureWhite;
                    button.FontWeight = FontWeights.SemiBold;
                }
                else if (isToday)
                {
                    button.Background = UiTheme.CalendarToday;
                    button.BorderBrush = UiTheme.Green;
                    button.BorderThickness = new Thickness(1.2);
                    button.Foreground = UiTheme.Green;
                    button.FontWeight = FontWeights.SemiBold;
                }
                else if (date.Month != month.Unit)
                {
                    button.Foreground = UiTheme.Muted;
                    button.Opacity = holiday is null ? 0.32 : 0.60;
                }
                else
                {
                    button.Foreground = UiTheme.Text;
                }

                var hints = new List<string>();
                if (holiday is not null) hints.Add($"{holiday.Name}{(holiday.IsMakeupWorkday ? "调休上班" : "放假")}");
                else if (isRestDay) hints.Add("周末");
                if (hasRecord) hints.Add("有日常记录");
                var help = string.Join(" · ", hints);
                button.ToolTip = hints.Count == 0 ? $"{date:yyyy-MM-dd}" : $"{date:yyyy-MM-dd} · {help}";
                if (hints.Count > 0) AutomationProperties.SetHelpText(button, help);
                button.MouseEnter += (_, _) => onPreviewDate(date);
                AddAt(button, row, column + 2);
            }
        }

        calendar.MouseLeave += (_, _) => onPreviewDate(moonDefaultDate);

        var divider = new Border
        {
            Width = 1,
            Background = UiTheme.Line,
            Opacity = 0.45,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 4)
        };
        Grid.SetRow(divider, 0);
        Grid.SetColumn(divider, 1);
        Grid.SetRowSpan(divider, row);
        calendar.Children.Add(divider);

        return calendar;

        void AddAt(UIElement element, int rowIndex, int column)
        {
            Grid.SetRow(element, rowIndex);
            Grid.SetColumn(element, column);
            calendar.Children.Add(element);
        }
    }

    private static int MondayIndex(DateOnly date) => ((int)date.DayOfWeek + 6) % 7;
}
