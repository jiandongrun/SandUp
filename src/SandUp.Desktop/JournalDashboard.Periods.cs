using System.Collections.Immutable;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SandUp.Application;
using SandUp.Domain;
using static SandUp.Desktop.JournalWidgets;

namespace SandUp.Desktop;

internal sealed partial class JournalDashboard
{
    private bool calendarExpanded;
    private bool calendarOpenedByHover;
    private StackPanel? calendarRegion;

    private Grid PlanEditor(string title, MonthCalendarView month, UIElement[] sections)
    {
        var moon = month.Moon;
        var heading = Heading(title);
        heading.Name = "JournalPeriodHeading";
        heading.FontSize = 20;
        heading.Margin = new Thickness(0, 0, moon.Width + 8, 0);
        heading.VerticalAlignment = VerticalAlignment.Center;
        var header = new Grid { MinHeight = moon.Height, Children = { heading } };
        var taskCard = Card([header, .. sections]);
        taskCard.Name = "JournalTaskCard";
        taskCard.CornerRadius = new CornerRadius(14);
        taskCard.Background = UiTheme.JournalPanel;
        taskCard.BorderBrush = UiTheme.JournalLine;

        var calendar = month.View;
        var calendarGroup = new StackPanel
        {
            Name = "JournalCalendarRegion",
            Children = { moon, calendar }
        };
        // Align the overlay with the card header without measuring the expanded calendar in the card.
        var overlay = new Canvas { Children = { calendarGroup } };
        Canvas.SetRight(calendarGroup, taskCard.Margin.Right + taskCard.BorderThickness.Right + taskCard.Padding.Right);
        Canvas.SetTop(calendarGroup, taskCard.Margin.Top + taskCard.BorderThickness.Top + taskCard.Padding.Top);
        var editor = new Grid
        {
            Name = "JournalPlanEditor",
            Children = { taskCard, overlay }
        };
        // A date selection rebuilds the editor. Ignore leave events from the outgoing calendar.
        calendarRegion = calendarGroup;

        void UpdateCalendarVisibility()
        {
            calendar.Visibility = calendarExpanded ? Visibility.Visible : Visibility.Collapsed;
            AutomationProperties.SetName(moon, calendarExpanded ? "收起日历" : "展开日历");
        }
        void SetCalendarExpanded(bool expanded, bool byHover = false)
        {
            if (calendarRegion != calendarGroup || calendarExpanded == expanded) return;
            calendarExpanded = expanded;
            calendarOpenedByHover = byHover;
            UpdateCalendarVisibility();
        }
        month.Toggle = () => SetCalendarExpanded(!calendarExpanded);
        moon.MouseEnter += (_, _) => SetCalendarExpanded(true, byHover: true);
        static bool Over(FrameworkElement element) => new Rect(element.RenderSize).Contains(Mouse.GetPosition(element));
        bool PointerInside() => Over(moon) || (calendarExpanded && Over(calendar));
        calendarGroup.MouseLeave += (_, _) =>
        {
            if (!busy || !PointerInside()) SetCalendarExpanded(false);
        };
        void CloseIfPointerMoved()
        {
            if (!calendarOpenedByHover) return;
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (calendarRegion == calendarGroup && calendarOpenedByHover && !PointerInside()) SetCalendarExpanded(false);
            }, DispatcherPriority.Input);
        }
        calendarGroup.Loaded += (_, _) => CloseIfPointerMoved();
        calendarGroup.IsEnabledChanged += (_, _) =>
        {
            if (calendarGroup.IsEnabled) CloseIfPointerMoved();
        };
        UpdateCalendarVisibility();
        return editor;
    }

    private async Task ShowPlanAsync(PeriodKey period, DateOnly focus)
    {
        var range = period.Range();
        var parent = period.Parent(focus);
        var children = period.ChildPeriods();
        ImmutableArray<PeriodKey> keys = parent is PeriodKey upper ? [period, upper, .. children] : [period, .. children];
        var readingLibrary = store.ReadTaskLibraryAsync();
        var planRead = store.ReadPlansAsync(keys);
        Task<JournalCalendar>? factsRead = period.Kind == PeriodKind.Week ? store.ReadCalendarAsync(range) : null;
        var dailyTasks = period.Kind == PeriodKind.Week ? store.ReadDailyTasksAsync(range) : null;
        var month = MonthCalendarAsync(focus, period);
        if (factsRead is not null && dailyTasks is not null)
            await Task.WhenAll(planRead, factsRead, dailyTasks, month, readingLibrary);
        else
            await Task.WhenAll(planRead, month, readingLibrary);
        library = await readingLibrary;
        var plans = (await planRead).ToDictionary(plan => plan.Period);
        var facts = factsRead is not null ? (await factsRead).Days : [];
        var daysByDate = facts.ToDictionary(day => day.Date);
        DateOnly ChildFocus(PeriodKey child) => DateOnly.FromDayNumber(Math.Max(range.Start.DayNumber, child.Range().Start.DayNumber));
        ImmutableArray<ManagedTaskGroup> childTasks;
        if (dailyTasks is not null)
        {
            var tasksByDate = (await dailyTasks).ToDictionary(group => group.Date);
            childTasks = [.. facts.Select(day => tasksByDate.GetValueOrDefault(day.Date) ?? new(day.Date, null, []))];
        }
        else childTasks = [.. children.Select(key => new ManagedTaskGroup(ChildFocus(key), key, plans[key].Goals))];
        var plan = plans[period];
        var calendarView = await month;
        var parentReference = parent is PeriodKey parentKey ? ParentReference(plans[parentKey], focus) : null;
        var goals = new JournalChecklist(plan.Goals, "任务", library, parentReference);
        var progressList = new JournalCompletionList();
        var progress = new Expander { Header = "完成进度", Content = progressList, Margin = new Thickness(0, 4, 0, 4) };
        var notes = new JournalHarvestEditor(plan.Notes, plan.NoteFields, plan.Harvests, plan.Goals);
        progressList.CompletionRequested += (item, done) =>
        {
            goals.SetDraftCompletion(item.Id, done);
            RefreshPlanDraft();
            Edit();
            return Task.CompletedTask;
        };
        progress.Expanded += (_, e) =>
        {
            if (e.Source == progress) RefreshPlanDraft();
        };
        var trackingExpansion = new Dictionary<string, bool>();
        var tracking = new ContentControl { Name = "JournalChildTasks", Content = BuildTracking() };
        var review = ReviewPanel(notes, tracking, period.Kind);
        Display(focus, PlanEditor(PeriodHeading(period), calendarView, [goals, progress, Divider(), review]));
        taskManager.Show(library);
        TrackTaskChanges(goals, RefreshPlanDraft, period: period);
        void RefreshPlanDraft()
        {
            var draft = goals.ReadItems();
            progressList.Show(draft, library);
            notes.SetTasks(draft);
        }
        notes.Edited += Edit;
        TrackEditor(async () =>
        {
            var previous = plan;
            var draft = notes.Read();
            plan = await store.SavePlanAsync(plan with
            {
                Notes = draft.Notes, NoteFields = draft.NoteFields, Harvests = draft.Harvests, Goals = goals.Read()
            });
            await AfterCommitAsync("已保存", ApplyPlan,
                LibraryChanged(previous.Goals, plan.Goals) || !previous.Harvests.SequenceEqual(plan.Harvests) ? updateLibrary : null,
                CalendarChanged(previous, plan) ? calendarView.Refresh : null);
        }, () => ShowPlanAsync(period, focus), () => notes.HasChanges(plan.Notes, plan.NoteFields, plan.Harvests) ||
            !goals.Read().SequenceEqual(plan.Goals));
        updateTaskReferences = async () =>
        {
            var previous = plan;
            bool hasNotesDraft = notes.HasChanges(plan.Notes, plan.NoteFields, plan.Harvests);
            plan = await store.ReadPlanAsync(period);
            await ApplyPlanTasks();
            if (!hasNotesDraft) notes.ApplySaved(plan.Notes, plan.NoteFields, plan.Harvests);
            if (CalendarChanged(previous, plan)) await calendarView.Refresh();
        };
        updateLibrary = async () =>
        {
            await RefreshLibraryAsync(goals);
            var refreshedPlans = (await store.ReadPlansAsync([.. keys.Where(key => key != period)]))
                .ToDictionary(entry => entry.Period);
            if (parent is PeriodKey key && parentReference is not null)
            {
                var refreshed = refreshedPlans[key];
                if (!refreshed.Goals.SequenceEqual(plans[key].Goals)) parentReference.Child = ParentPreview(refreshed, focus);
            }
            foreach (var (periodKey, refreshed) in refreshedPlans) plans[periodKey] = refreshed;
            var dailyByDate = period.Kind == PeriodKind.Week
                ? (await store.ReadDailyTasksAsync(range)).ToDictionary(group => group.Date) : null;
            var refreshedChildren = childTasks.Select(group =>
            {
                var items = group.Period is PeriodKey child ? plans[child].Goals : dailyByDate?.GetValueOrDefault(group.Date)?.Items ?? [];
                return items.SequenceEqual(group.Items) ? group : group with { Items = items };
            }).ToImmutableArray();
            if (refreshedChildren.SequenceEqual(childTasks)) return;
            if (dailyByDate is not null) daysByDate = (await store.ReadCalendarAsync(range)).Days.ToDictionary(day => day.Date);
            childTasks = refreshedChildren;
            tracking.Content = BuildTracking();
        };

        StackPanel BuildTracking() => ChildTracking(childTasks, trackingExpansion, group => group.Period is PeriodKey key
            ? PlanLink(plans[key], group.Date, "↗")
            : ScoreHeatmapControl.DateButton(daysByDate[group.Date], "↗", date => NavigateAsync(() => ShowDayAsync(date))));

        async Task ApplyPlan()
        {
            await ApplyPlanTasks();
            notes.ApplySaved(plan.Notes, plan.NoteFields, plan.Harvests);
        }

        Task ApplyPlanTasks()
        {
            goals.ApplySavedItems(plan.Goals);
            if (progress.IsExpanded) progressList.Show(plan.Goals, library);
            notes.SetTasks(plan.Goals);
            return Task.CompletedTask;
        }
    }

    private static bool CalendarChanged(PeriodPlan previous, PeriodPlan current) =>
        previous.Revision == 0 || previous.Goals.Length != current.Goals.Length ||
        previous.Goals.Count(goal => goal.Done) != current.Goals.Count(goal => goal.Done);

    private static Grid ReviewPanel(JournalHarvestEditor notes, ContentControl tracking, PeriodKind kind)
    {
        notes.Margin = new Thickness(0, 0, 6, 0);
        var right = new StackPanel { Margin = new Thickness(6, 0, 0, 0), Children = { Heading(InheritedHeading(kind)), tracking } };
        var panel = new Grid { Children = { notes, right } };
        panel.ColumnDefinitions.Add(new ColumnDefinition());
        panel.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(right, 1);
        return panel;
    }

    private static StackPanel ChildTracking(ImmutableArray<ManagedTaskGroup> groups, Dictionary<string, bool> expanded,
        Func<ManagedTaskGroup, Button> openSource)
    {
        var panel = new StackPanel();
        foreach (var group in groups)
        {
            var source = group.Period?.Key ?? group.Date.ToString("yyyy-MM-dd");
            var done = group.Items.Count(item => item.Done);
            var entry = new Expander { Header = $"{source}  {done}/{group.Items.Length}", Margin = new Thickness(0, 2, 0, 2) };
            entry.Expanded += (_, _) =>
            {
                expanded[source] = true;
                if (entry.Content is not null) return;
                var rows = new StackPanel();
                if (group.Items.IsEmpty) rows.Children.Add(Text("暂无任务", true));
                foreach (var (item, depth) in JournalItemTree.OrderTree(group.Items))
                    rows.Children.Add(TaskPreview(item, depth, "查看描述 " + item.Text));
                entry.Content = rows;
            };
            entry.Collapsed += (_, _) => expanded[source] = false;
            entry.IsExpanded = expanded.GetValueOrDefault(source, !group.Items.IsEmpty);
            var open = openSource(group);
            open.Width = open.Height = 24;
            open.MinHeight = 0;
            open.Padding = new Thickness(0);
            open.Margin = new Thickness(0, 2, 0, 0);
            open.HorizontalAlignment = HorizontalAlignment.Right;
            open.VerticalAlignment = VerticalAlignment.Top;
            AutomationProperties.SetHelpText(open, "打开任务");
            panel.Children.Add(new Grid { Children = { entry, open } });
        }
        return panel;
    }

    private Border ParentReference(PeriodPlan parent, DateOnly focus)
    {
        var card = TaskDetailsCard("JournalParentTasks");
        card.Background = UiTheme.JournalReference;
        card.BorderBrush = UiTheme.JournalLine;
        card.Child = ParentPreview(parent, focus);
        return card;
    }

    private StackPanel ParentPreview(PeriodPlan parent, DateOnly focus)
    {
        var label = ParentHeading(parent.Period.Kind);
        var open = PlanLink(parent, focus, label);
        var caption = Heading(label);
        caption.Margin = new Thickness(0, 2, 0, 2);
        open.Content = caption;
        open.Background = Brushes.Transparent;
        open.BorderBrush = Brushes.Transparent;
        open.Padding = new Thickness(0);
        open.Margin = new Thickness(0);
        open.MinHeight = 0;
        open.HorizontalContentAlignment = HorizontalAlignment.Left;
        var heading = TaskHeadingBar("JournalParentHeading", open, UiTheme.JournalReferenceHeading);
        var list = new StackPanel();
        if (parent.Goals.IsEmpty) list.Children.Add(Text("暂无任务", true));
        foreach (var (goal, depth) in JournalItemTree.OrderTree(parent.Goals))
            list.Children.Add(TaskPreview(goal, Math.Min(depth, 2), "查看描述 " + goal.Text));
        var scroll = new ScrollViewer
        {
            Content = list, MaxHeight = 130, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        return new StackPanel { Children = { heading, scroll } };
    }

    private Button PlanLink(PeriodPlan plan, DateOnly focus, string? label = null, bool calendar = false)
    {
        var title = PeriodTitle(plan.Period);
        var periodName = $"{plan.Period.Key} {PlanLabel(plan.Period.Kind)}";
        var button = Link(label ?? title, () => ShowPlanAsync(plan.Period, focus), periodName);
        if (calendar) AutomationProperties.SetName(button, periodName + " 日历");
        if (plan.Revision > 0)
        {
            button.Background = UiTheme.Rest;
            button.ToolTip = $"{periodName} · {plan.Goals.Count(goal => goal.Done)}/{plan.Goals.Length} 项任务";
        }
        else button.ToolTip = $"{periodName} · 新建任务";
        button.Tag = plan.Period;
        return button;
    }

    private static string PeriodTitle(PeriodKey period) => period.Kind switch
    {
        PeriodKind.Week => $"第{period.Unit}周",
        PeriodKind.Month => $"{period.Unit}月",
        PeriodKind.Year => $"{period.Year}年",
        _ => throw new ArgumentOutOfRangeException(nameof(period))
    };

    private static string PeriodHeading(PeriodKey period) => period.Kind switch
    {
        PeriodKind.Week => $"第{period.Unit}周任务",
        PeriodKind.Month => $"{period.Unit}月任务",
        PeriodKind.Year => $"{period.Year}年任务",
        _ => throw new ArgumentOutOfRangeException(nameof(period))
    };

    private static string InheritedHeading(PeriodKind kind) => kind switch
    {
        PeriodKind.Week => "本周日任务追踪",
        PeriodKind.Month => "本月周任务追踪",
        PeriodKind.Year => "本年月任务追踪",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static string ParentHeading(PeriodKind kind) => kind switch
    {
        PeriodKind.Week => "本周参考",
        PeriodKind.Month => "本月参考",
        PeriodKind.Year => "本年参考",
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}
