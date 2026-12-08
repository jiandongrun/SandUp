using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using SandUp.Application;
using SandUp.Domain;
using static SandUp.Desktop.JournalWidgets;

namespace SandUp.Desktop;

internal sealed class HomeTasksPanel : Grid
{
    private const double Gap = 8;
    private static readonly Pen Outline = CreateOutline();
    private readonly IJournalStore store;
    private readonly HomeWeekPanel week;
    private readonly Func<DateOnly, Task> openDay;
    private readonly Button tasks;
    private readonly Button previousDay, nextDay;
    private readonly DispatcherTimer reviewSaveDelay = new() { Interval = TimeSpan.FromMilliseconds(600) };
    private readonly TextBlock feedback = Text("", true);
    private readonly ContentControl reviewHost = new();
    private readonly JournalCompletionList completion;
    private Point corner;
    private JournalDailyReview? review;
    private Button? yesterday;
    private JournalHome? shown;
    private DailyEntry? reviewOriginal;
    private DateOnly today;
    private DateOnly requestedDate;
    private DateOnly? pendingDate;
    private bool saving;
    private bool switchingDate;
    private Task<bool>? pendingWrite;
    private int request;
    private int reviewEditVersion;

    public HomeTasksPanel(IJournalStore store, Func<DateOnly, Task> open, HomeReminderPanel reminder, HomeWeekPanel week)
    {
        this.store = store;
        this.week = week;
        Name = "HomeTasks";
        Margin = new Thickness(0, Gap, 0, 0);
        tasks = Link("今日任务", () => shown is { } home
            ? open(home.Today.Date)
            : Task.CompletedTask);
        var caption = (TextBlock)tasks.Content;
        caption.TextWrapping = TextWrapping.NoWrap;
        caption.TextTrimming = TextTrimming.CharacterEllipsis;
        tasks.FontSize = HomeReminderPanel.HeadingFontSize;
        tasks.ToolTip = "打开每日任务编排";
        previousDay = DateArrow("←", "查看前一天任务", -1);
        nextDay = DateArrow("→", "查看后一天任务", 1);
        var arrows = new StackPanel { Orientation = Orientation.Horizontal, Children = { previousDay, nextDay } };
        DockPanel.SetDock(arrows, Dock.Right);
        var heading = new DockPanel { Children = { arrows, tasks } };
        openDay = open;
        completion = new JournalCompletionList(inlinePaths: true);
        completion.CompletionRequested += SetDoneAsync;
        reviewSaveDelay.Tick += async (_, _) =>
        {
            if (saving) return;
            reviewSaveDelay.Stop();
            await SaveReviewAsync();
        };
        AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
        var daily = new StackPanel
        {
            Name = "HomeDailyTasks", Margin = new Thickness(10, 7, 9, 0),
            Children = { TaskHeadingBar("HomeDailyTaskHeading", heading, UiTheme.JournalHeading), completion, feedback }
        };
        var reviewSection = new Border
        {
            Margin = new Thickness(10, 1, 9, 7), BorderBrush = UiTheme.JournalLine,
            BorderThickness = new Thickness(0, 1, 0, 0), Padding = new Thickness(0, 5, 0, 0),
            Child = reviewHost
        };
        UiTheme.ApplyJournalColors(daily);
        UiTheme.ApplyJournalColors(reviewSection);
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Gap) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(Gap) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        reminder.Margin = new Thickness(0);
        SetColumn(reminder, 2);
        SetRow(reviewSection, 2);
        SetColumn(week, 2);
        SetRow(week, 2);
        Children.Add(daily);
        Children.Add(reminder);
        Children.Add(reviewSection);
        Children.Add(week);
        ShowLoading();
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        var size = base.ArrangeOverride(arrangeSize);
        var notch = new Point(ColumnDefinitions[0].ActualWidth, RowDefinitions[0].ActualHeight + Gap);
        if (corner != notch)
        {
            corner = notch;
            InvalidateVisual();
        }
        return size;
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        const double inset = .5;
        double right = RenderSize.Width - inset, bottom = RenderSize.Height - inset;
        double leftWidth = corner.X - inset, join = corner.Y + inset;
        double radius = Math.Min(12, Math.Min(leftWidth, Math.Min(right - leftWidth, bottom - join)) / 2);
        if (radius <= 0) return;

        // Draw one rounded outline with a cutout for the durability card.
        var shape = new StreamGeometry();
        using (var path = shape.Open())
        {
            path.BeginFigure(new(inset + radius, inset), isFilled: true, isClosed: true);
            path.LineTo(new(leftWidth - radius, inset), true, false);
            path.QuadraticBezierTo(new(leftWidth, inset), new(leftWidth, inset + radius), true, false);
            path.LineTo(new(leftWidth, join - radius), true, false);
            path.QuadraticBezierTo(new(leftWidth, join), new(leftWidth + radius, join), true, false);
            path.LineTo(new(right - radius, join), true, false);
            path.QuadraticBezierTo(new(right, join), new(right, join + radius), true, false);
            path.LineTo(new(right, bottom - radius), true, false);
            path.QuadraticBezierTo(new(right, bottom), new(right - radius, bottom), true, false);
            path.LineTo(new(inset + radius, bottom), true, false);
            path.QuadraticBezierTo(new(inset, bottom), new(inset, bottom - radius), true, false);
            path.LineTo(new(inset, inset + radius), true, false);
            path.QuadraticBezierTo(new(inset, inset), new(inset + radius, inset), true, false);
        }
        shape.Freeze();
        drawingContext.DrawGeometry(UiTheme.JournalPanel, null, shape);
        drawingContext.PushClip(shape);
        var blueStart = corner.X + Gap / 2;
        drawingContext.DrawRectangle(UiTheme.HomeWeekSurface, null, new Rect(blueStart, join - radius, right - blueStart, bottom - join + radius));
        drawingContext.Pop();
        drawingContext.DrawGeometry(null, Outline, shape);
    }

    private static Pen CreateOutline()
    {
        var pen = new Pen(UiTheme.JournalLine, 1);
        pen.Freeze();
        return pen;
    }

    public bool HasDraft => saving || HasReviewChanges;

    private bool HasReviewChanges => reviewOriginal is { } original && review?.HasChanges(original) == true;

    public async Task RefreshAsync(DateOnly date)
    {
        if (requestedDate == today || requestedDate > date) requestedDate = date;
        today = date;
        week.SetDate(date);
        var selected = requestedDate;
        if (switchingDate) return;
        if (saving)
        {
            UpdateNavigation();
            return;
        }
        if (pendingDate == selected) return;
        if (shown is { } previous && previous.Today.Date != selected && HasReviewChanges)
        {
            request++;
            pendingDate = null;
            ShowTaskList(previous);
            if (feedback.Text.Length == 0) SetFeedback("上一天的记录等待自动保存。");
            return;
        }
        bool loading = shown?.Today.Date != selected;
        if (loading) ShowLoading();
        pendingDate = selected;
        var current = ++request;
        try
        {
            var home = await store.ReadHomeAsync(selected, date);
            if (current != request) return;
            RenderHome(home);
            if (loading) SetFeedback("");
        }
        catch (Exception error)
        {
            ErrorLog.Report("home.tasks", error);
            if (current == request) SetFeedback("任务数据暂不可用。");
        }
        finally
        {
            if (current == request) pendingDate = null;
        }
    }

    private Button DateArrow(string arrow, string action, int direction)
    {
        var button = Button(arrow, action);
        button.Width = 23;
        button.Height = 24;
        button.Padding = new Thickness(0);
        button.Margin = new Thickness(3, 0, 0, 0);
        button.VerticalAlignment = VerticalAlignment.Center;
        button.FontSize = 15;
        button.FontWeight = FontWeights.SemiBold;
        button.Background = UiTheme.JournalTask;
        button.ToolTip = action;
        button.Click += async (_, _) => await MoveDateAsync(direction);
        return button;
    }

    private async Task MoveDateAsync(int direction)
    {
        if (switchingDate) return;
        var target = requestedDate.DayNumber + direction;
        if (target < 0 || target > today.DayNumber) return;
        switchingDate = true;
        completion.IsEnabled = false;
        if (review is not null) review.IsEnabled = false;
        UpdateNavigation();
        try
        {
            if (!await ConfirmLeaveAsync()) return;
            requestedDate = DateOnly.FromDayNumber(Math.Min(target, today.DayNumber));
        }
        finally
        {
            switchingDate = false;
            if (review is not null) review.IsEnabled = true;
            completion.IsEnabled = shown?.Today.Date == requestedDate;
            UpdateNavigation();
        }
        await RefreshAsync(today);
    }

    public async Task<bool> ConfirmLeaveAsync()
    {
        reviewSaveDelay.Stop();
        if (pendingWrite is { } pending) await pending;
        while (HasReviewChanges)
        {
            if (await SaveReviewAsync()) continue;
            if (MessageBox.Show(Window.GetWindow(this),
                    "首页记录未能自动保存。要放弃未保存的修改并离开吗？", "首页记录未保存",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return false;
            if (shown is { } home) ApplySavedReview(home.Today);
            SetFeedback("");
            break;
        }
        reviewSaveDelay.Stop();
        return true;
    }

    private void RenderHome(JournalHome home)
    {
        bool keepDraft = HasReviewChanges && shown?.Today.Date == home.Today.Date;
        shown = home;
        week.ShowPlan(home.Week);
        ShowTaskList(home);
        if (!keepDraft) ApplySavedReview(home.Today);
        review?.SetTasks(home.Today.Tasks);
        review?.ShowAssessment(home.Today.Date, today, home.Assessment, showUnratedHint: false);
        if (yesterday is { } link)
        {
            var score = home.Yesterday?.Score;
            var caption = home.Today.Date < today && home.Yesterday is { } past ? $"{past.Date:MM-dd} 状态评分" : "昨日状态评分";
            SetLabel(link, score is int value ? $"{caption}  {value} 分" : $"{caption}  未评");
            AutomationProperties.SetName(link, caption);
            link.Foreground = score is null ? UiTheme.JournalMuted : UiTheme.JournalAccent;
            link.IsEnabled = home.Today.Date != DateOnly.MinValue;
        }
    }

    private void ShowTaskList(JournalHome home)
    {
        var date = home.Today.Date;
        var items = home.Today.Tasks;
        var title = date == today ? "今日任务" : $"{date:MM-dd} 任务";
        completion.Show(items, home.Library);
        completion.Visibility = Visibility.Visible;
        completion.IsEnabled = !saving && !switchingDate && date == requestedDate;
        tasks.IsEnabled = true;
        tasks.FontSize = date == today ? HomeReminderPanel.HeadingFontSize : 15;
        SetLabel(tasks, $"{title}  {items.Count(item => item.Done)}/{items.Length}");
        AutomationProperties.SetName(tasks, date == today ? title : $"{date:yyyy-MM-dd} 任务");
        tasks.ToolTip = $"{date:yyyy-MM-dd} · 打开每日任务编排";
        UpdateNavigation();
    }

    private void UpdateNavigation()
    {
        bool ready = !switchingDate && (shown is null || shown.Today.Date == requestedDate);
        previousDay.IsEnabled = ready && requestedDate > DateOnly.MinValue;
        nextDay.IsEnabled = ready && requestedDate < today;
    }

    private void ApplySavedReview(DailyEntry daily)
    {
        if (review is null || reviewOriginal?.Date != daily.Date)
        {
            if (review is not null) review.Edited -= ReviewEdited;
            yesterday = Link("昨日状态评分", () => openDay(daily.Date.AddDays(-1)));
            yesterday.Margin = new Thickness(0, 4, 0, 0);
            yesterday.ToolTip = "打开昨日任务";
            review = new JournalDailyReview(daily, stackWhenNarrow: true, yesterday: yesterday);
            reviewHost.Content = review;
        }
        reviewOriginal = daily;
        review.Edited -= ReviewEdited;
        review.ApplySaved(daily);
        review.Edited += ReviewEdited;
    }

    private void ReviewEdited()
    {
        reviewEditVersion++;
        if (!saving) SetFeedback("");
        reviewSaveDelay.Stop();
        if (HasReviewChanges) reviewSaveDelay.Start();
    }

    private Task SetDoneAsync(JournalItem task, bool done)
    {
        if (switchingDate || shown is not { } home || home.Today.Date != requestedDate || requestedDate > today)
            return Task.CompletedTask;
        return WriteAsync(async () =>
        {
            if (home.Today.Date == today)
            {
                var updated = await store.SetTodayTaskDoneAsync(home.Today.Date, task.Id, done);
                RenderHome(home with { Today = updated });
            }
            else
            {
                await store.SetItemDoneAsync(home.Today.Date, null, task.Id, done);
                RenderHome(await store.ReadHomeAsync(home.Today.Date, today));
            }
        }, "勾选未保存，请重试。");
    }

    private Task<bool> SaveReviewAsync()
    {
        if (!HasReviewChanges || reviewOriginal is not { } original || review is not { } editor || shown is not { } home)
            return Task.FromResult(!saving);
        return WriteAsync(async () =>
        {
            int submittedVersion = reviewEditVersion;
            var draft = editor.ReadHarvest();
            var saved = await store.SaveDayReviewAsync(original, draft.Notes, draft.Harvests, editor.ReadSelfFulfillment(original.SelfFulfillment),
                draft.NoteFields);
            if (submittedVersion == reviewEditVersion) ApplySavedReview(saved);
            else reviewOriginal = saved;
            RenderHome(home with { Today = saved });
            if (saved.Date < today)
                RenderHome(await store.ReadHomeAsync(saved.Date, today));
        }, "首页记录未能自动保存。");
    }

    private Task<bool> WriteAsync(Func<Task> write, string failure) =>
        saving ? Task.FromResult(false) : pendingWrite = WriteCoreAsync(write, failure);

    private async Task<bool> WriteCoreAsync(Func<Task> write, string failure)
    {
        saving = true;
        request++;
        pendingDate = null;
        completion.IsEnabled = false;
        SetFeedback("");
        bool succeeded = false;
        try
        {
            await write();
            succeeded = true;
        }
        catch (JournalConflictException error) { SetFeedback(error.Message); }
        catch (ArgumentException error) { SetFeedback(error.Message); }
        catch (Exception error) { ErrorLog.Report("home.tasks.write", error); SetFeedback(failure); }
        finally
        {
            saving = false;
            completion.IsEnabled = !switchingDate && shown?.Today.Date == requestedDate;
        }
        if (succeeded && HasReviewChanges && !reviewSaveDelay.IsEnabled) reviewSaveDelay.Start();
        if (succeeded && !HasReviewChanges && shown?.Today.Date != requestedDate && !switchingDate) await RefreshAsync(today);
        return succeeded;
    }

    private void ShowLoading()
    {
        reviewSaveDelay.Stop();
        if (review is not null) review.Edited -= ReviewEdited;
        shown = null;
        reviewOriginal = null;
        review = null;
        yesterday = null;
        reviewHost.Content = null;
        completion.Show([]);
        completion.Visibility = Visibility.Collapsed;
        tasks.IsEnabled = false;
        tasks.FontSize = HomeReminderPanel.HeadingFontSize;
        SetLabel(tasks, "今日任务");
        AutomationProperties.SetName(tasks, "今日任务");
        UpdateNavigation();
        SetFeedback("正在读取…");
    }

    private static Button Link(string label, Func<Task> open)
    {
        var link = TaskName(label, label);
        link.FontSize = 14;
        link.FontWeight = FontWeights.SemiBold;
        link.Click += async (_, _) => await open();
        return link;
    }

    private static void SetLabel(Button button, string label) => ((TextBlock)button.Content).Text = label;

    private void SetFeedback(string message)
    {
        feedback.Text = message;
        feedback.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
}
