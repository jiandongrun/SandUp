using SandUp.Application;
using SandUp.Desktop;
using SandUp.Domain;
using SandUp.Infrastructure;
using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using System.Windows.Automation;

namespace SandUp.Desktop.Tests;

[Collection("Desktop windows")]
public sealed class PageNavigationTests
{
    [Fact]
    public async Task JournalNavigationEditsDailyPlanAndReturnsFromAnAnnualTileAtMinimumWidth()
    {
        var directory = Directory.CreateTempSubdirectory("SandUp-journal-desktop-");
        var path = Path.Combine(directory.FullName, "journal.db");
        try
        {
            Assert.True((await new SqliteWorkClockStore(path).OpenAndMigrateAsync()).Succeeded);
            var date = new DateOnly(2026, 12, 3);
            var localDate = date;
            var journal = new SqliteJournalStore(path, () => localDate, unifiedTasks: true);
            var previous = date.AddDays(-1);
            await journal.SaveDayAsync(DailyEntry.Empty(previous) with
            {
                LegacyScore = 1, Notes = "昨天的记录", Tasks = [new(Guid.NewGuid(), "整理笔记", Done: true, Description: "按日期整理")]
            });
            var older = previous.AddDays(-1);
            await journal.SaveDayAsync(DailyEntry.Empty(older) with
            {
                Notes = "更早的记录", Tasks = [new(Guid.NewGuid(), "核对旧记录")]
            });
            var week = PeriodKey.For(PeriodKind.Week, date);
            await journal.SavePlanAsync(PeriodPlan.Empty(week) with { Goals = [new(Guid.NewGuid(), "完成实验")] });

            var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var thread = new Thread(() =>
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                dispatcher.BeginInvoke(async () =>
                {
                    MainWindow? window = null;
                    try
                    {
                        window = new MainWindow(new AppStub(), new HistoryStub(), new ExportStub(),
                            localClock: () => localDate.ToDateTime(new TimeOnly(9, 0)), journal: journal) { Width = 440 };
                        window.Show();
                        var root = (DependencyObject)window.Content;
                        T[] Find<T>() where T : DependencyObject => Walk(root).OfType<T>().ToArray();
                        Button Nav(string name) => Find<Button>().Single(button => AutomationProperties.GetName(button) == name);
                        void Click(string name) => Nav(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        async Task Leave(string name)
                        {
                            Click(name);
                            await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                        }
                        string Badge() => Find<TextBlock>().Single(text => text.Name == "JournalSaveStatus").Text;
                        async Task WaitFor(Func<bool> ready)
                        {
                            bool Stable() => ready() && Find<JournalDashboard>().All(view => view.IsEnabled);
                            for (var attempt = 0; attempt < 200 && !Stable(); attempt++) await Task.Delay(15);
                            Assert.True(Stable(), Find<TextBlock>().FirstOrDefault(text => text.Name == "JournalStatus")?.Text);
                        }
                        string Status() => Find<TextBlock>().FirstOrDefault(text => text.Name == "JournalStatus")?.Text ?? "";
                        await WaitFor(() => Find<TextBlock>().Any(text => text.Text == "昨日状态评分  1 分"));
                        var homeTasks = Find<HomeTasksPanel>().Single();
                        var durability = Find<HomeReminderPanel>().Single();
                        var homeWeek = Find<HomeWeekPanel>().Single();
                        AssertHomeLayout(stacked: true);
                        var back = Nav("查看前一天任务");
                        var forward = Nav("查看后一天任务");
                        Assert.Equal("←", back.Content);
                        Assert.Equal("→", forward.Content);
                        Assert.False(forward.IsEnabled);
                        Click("查看前一天任务");
                        await WaitFor(() => Find<TextBlock>().Any(text => text.Text == $"{previous:MM-dd} 任务  1/1"));
                        Assert.True(forward.IsEnabled);
                        Assert.True(Find<CheckBox>().Single(box => AutomationProperties.GetName(box) == "完成任务 整理笔记").IsChecked);
                        Assert.Equal("昨天的记录", Find<HarvestTextBox>().Single().Text);
                        Click("查看任务详情 整理笔记");
                        Assert.Contains(Walk(homeTasks).OfType<TextBlock>(), text => text.Text == "按日期整理");
                        Click("查看前一天任务");
                        await WaitFor(() => Find<TextBlock>().Any(text => text.Text == $"{older:MM-dd} 任务  0/1"));
                        Assert.DoesNotContain(Walk(homeTasks).OfType<TextBlock>(), text =>
                            text.IsVisible && text.Text == "填写自我充实度并保存后显示综合分");
                        ToggleHome("完成任务 核对旧记录");
                        await WaitFor(() => Find<TextBlock>().Any(text => text.Text == $"{older:MM-dd} 任务  1/1"));
                        Find<HarvestTextBox>().Single().Text = "补记旧日收获";
                        Find<ComboBox>().Single(box => AutomationProperties.GetName(box) == "自我充实度").SelectedIndex = 4;
                        Click("查看后一天任务");
                        await WaitFor(() => Find<HarvestTextBox>().Any(field => field.Text == "昨天的记录"));
                        var editedHistory = await journal.ReadDayAsync(older);
                        Assert.True(Assert.Single(editedHistory.Tasks).Done);
                        Assert.Equal("补记旧日收获", editedHistory.Notes);
                        Assert.Equal(80, editedHistory.SelfFulfillment);
                        SaveElementPreview(homeTasks, "home-yesterday-440.png", window.Background);
                        Click("查看后一天任务");
                        await WaitFor(() => Find<TextBlock>().Any(text => text.Text == "今日任务  0/0"));
                        Assert.False(forward.IsEnabled);
                        Assert.Empty(Find<HarvestTextBox>().Single().Text);
                        Assert.Contains(Walk(homeWeek).OfType<TextBlock>(), text => text.Text == "本周任务  0/1");
                        Assert.Empty(Walk(homeWeek).OfType<CheckBox>());
                        Click("查看周任务 完成实验");
                        Assert.Contains(Walk(homeWeek).OfType<TextBlock>(), text => text.Text == "暂无描述");
                        Click("本周任务");
                        await WaitFor(() => Find<TextBlock>().Any(text => text.Text == $"第{week.Unit}周任务"));
                        Click("返回");
                        await WaitFor(() => homeWeek.IsVisible);
                        Assert.IsType<Canvas>(Nav("任务").Content);
                        Click("设置");
                        Assert.DoesNotContain(Find<TextBlock>(), text => text.Text == "系列任务");
                        Assert.DoesNotContain(Find<Button>(), button => AutomationProperties.GetName(button) == "新建系列");
                        Click("任务");
                        await WaitFor(() => Find<TextBlock>().Any(text => text.Text == $"{date:yyyy-MM-dd} 每日任务"));
                        Assert.DoesNotContain(Find<Grid>(), grid => grid.Name == "JournalPlanCalendar");
                        var largerMoon = Assert.IsType<PixelMoonView>(Nav("展开日历").Content);
                        Assert.Equal(1.25, Assert.IsType<ScaleTransform>(largerMoon.LayoutTransform).ScaleX);
                        AssertJournalHeaderAndFooter($"{date:yyyy-MM-dd} 每日任务", "今日任务");
                        var closedCard = JournalCardBounds();
                        var closedScrollExtent = ((ScrollViewer)root).ExtentHeight;
                        SavePreview(window, "journal-moon-collapsed-440.png");
                        void MoveOver(UIElement element, RoutedEvent routedEvent) =>
                            element.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = routedEvent });
                        MoveOver(Nav("展开日历"), Mouse.MouseEnterEvent);
                        AssertJournalOverlayLayout();
                        Assert.Equal(closedCard, JournalCardBounds());
                        Assert.Equal(closedScrollExtent, ((ScrollViewer)root).ExtentHeight);
                        var savedDay = Find<Button>().Single(button => Equals(button.Tag, previous));
                        Assert.Contains("有日常记录", Assert.IsType<string>(savedDay.ToolTip));
                        Border RecordDot(Button dateButton) => Assert.IsType<StackPanel>(dateButton.Content)
                            .Children.OfType<Border>().Single(dot => dot.Name == "JournalCalendarRecordDot");
                        Assert.Same(UiTheme.Green, RecordDot(savedDay).Background);
                        Assert.Same(Brushes.Transparent, RecordDot(Nav("2026-12-04 每日任务")).Background);
                        MoveOver(savedDay, Mouse.MouseEnterEvent);
                        Assert.Equal(previous, largerMoon.Date);
                        MoveOver(savedDay, Mouse.MouseLeaveEvent);
                        Assert.Contains(Find<Grid>(), grid => grid.Name == "JournalPlanCalendar");
                        MoveOver(Find<Grid>().Single(grid => grid.Name == "JournalPlanCalendar"), Mouse.MouseLeaveEvent);
                        Assert.Equal(date, largerMoon.Date);
                        MoveOver(Find<StackPanel>().Single(panel => panel.Name == "JournalCalendarRegion"), Mouse.MouseLeaveEvent);
                        Assert.DoesNotContain(Find<Grid>(), grid => grid.Name == "JournalPlanCalendar");
                        Assert.Equal(closedCard, JournalCardBounds());
                        Click("展开日历");
                        Assert.Contains(Find<Grid>(), grid => grid.Name == "JournalPlanCalendar");
                        var moonView = Find<PixelMoonView>().Single(view => view.Name == "JournalPixelMoon");
                        Assert.Same(largerMoon, moonView);
                        Assert.Equal(date, moonView.Date);
                        var moonTip = Assert.IsType<string>(Nav("收起日历").ToolTip);
                        Assert.Contains(moonView.CurrentPhase.Name, moonTip);
                        Assert.Contains($"{moonView.CurrentPhase.IlluminationPercent}%", moonTip);
                        Assert.DoesNotContain(Find<TextBlock>(), text => text.Name is "JournalMoonLabel" or "JournalDayTiming");
                        Assert.DoesNotContain(Find<TextBlock>(), text => text.Text.Contains("计划") || text.Text.Contains("工作 0 分") || text.Text.Contains("季度") || text.Text.Contains("本级") || text.Text.Contains("下级") || text.Text.Contains("上级") || text.Text.Contains("Q4"));
                        Assert.DoesNotContain(Find<Button>(), button => AutomationProperties.GetName(button).Contains("季度") || AutomationProperties.GetName(button).Contains("计划"));
                        Assert.Equal(35, Find<Button>().Count(button => button.Tag is DateOnly));
                        var view = Find<JournalDashboard>().Single();
                        var sectionTitles = new[] { $"{date:yyyy-MM-dd} 每日任务", "任务编排", "本周参考", "收获记录", "每日状态评分" };
                        var taskCard = Find<Border>().Single(card => card.Name == "JournalTaskCard");
                        Assert.Equal(sectionTitles, Walk(taskCard).OfType<TextBlock>().Select(text => text.Text).Where(sectionTitles.Contains));
                        Assert.Equal(sectionTitles, Find<TextBlock>().Select(text => text.Text).Where(sectionTitles.Contains));
                        AssertParentReference("本周参考");
                        Click("查看描述 完成实验");
                        var parentBand = Walk(taskCard).OfType<Border>().Single(border => border.Name == "JournalParentTasks");
                        Assert.Contains(Walk(parentBand).OfType<TextBlock>(), text => text.Text == "暂无描述" && text.IsVisible);
                        Click("查看描述 完成实验");
                        AssertDailyReviewColumns();
                        Assert.Equal("已保存", Badge());
                        Assert.DoesNotContain(Find<TextBox>(), box => AutomationProperties.GetName(box) == "一句话总结");
                        Find<HarvestTextBox>().Single(box => AutomationProperties.GetName(box) == "收获记录").Text = "今天完成整理";
                        var rating = Find<ComboBox>().Single(box => AutomationProperties.GetName(box) == "自我充实度");
                        await AssertRatingGuide(rating);
                        rating.SelectedIndex = 4;
                        Find<TextBox>().Single(box => AutomationProperties.GetName(box) == "新任务").Text = "学习 D2L";
                        Click("添加任务");
                        Assert.Empty((await journal.ReadDayAsync(date)).Tasks);
                        Click("任务详情 学习 D2L");
                        Nav("双击编辑任务描述").RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                            { RoutedEvent = Control.MouseDoubleClickEvent });
                        Find<TextBox>().Single(box => AutomationProperties.GetName(box) == "任务描述 学习 D2L").Text = "重点看反向传播推导";
                        Click("完成编辑任务");
                        Assert.Equal("未保存", Badge());
                        AddSubtask("学习 D2L");
                        Find<TextBox>().Single(box => AutomationProperties.GetName(box) == "新子任务").Text = "学习第一章";
                        Click("确认添加子任务");
                        Assert.Equal("未保存", Badge());
                        Click("任务详情 学习第一章");
                        AssertTaskDetailsLayout("学习第一章");
                        AssertTaskPath("学习第一章", "学习 D2L");
                        Assert.Equal("暂无描述", Find<TextBlock>().Single(text => text.Name == "JournalTaskNotePreview").Text);
                        Assert.DoesNotContain(Find<Button>(), button => AutomationProperties.GetName(button) == "任务详情 学习 D2L");
                        var overall = Find<HarvestTextBox>().Single(box => AutomationProperties.GetName(box) == "收获记录");
                        overall.Focus();
                        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                        overall.AppendText("@学习第一");
                        overall.CaretIndex = overall.Text.Length;
                        var choices = await FindHarvestChoices(overall);
                        Assert.Equal("学习第一章", Assert.IsType<JournalItem>(choices.SelectedItem).Text);
                        overall.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(overall), 0, Key.Enter)
                            { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                        Assert.Equal("今天完成整理@学习第一章：", overall.Text);
                        overall.Selection.Text = "读完一章，手输 11:29 和 3.5";
                        overall.CaretIndex = "今天完成整理@学习第一章：读完".Length;
                        var harvestMenu = await OpenHarvestMenu(overall);
                        var cancelTime = AnswerTaskDialog("加入时间", "取消");
                        InvokeTaskMenu(harvestMenu, "加入时间");
                        await cancelTime;
                        Assert.Equal("今天完成整理@学习第一章：读完一章，手输 11:29 和 3.5", overall.Text);
                        harvestMenu = await OpenHarvestMenu(overall);
                        var timeResponse = AnswerTaskDialog("加入时间", "加入", "7:45");
                        InvokeTaskMenu(harvestMenu, "加入时间");
                        await timeResponse;
                        Assert.Equal("今天完成整理@学习第一章：读完07:45一章，手输 11:29 和 3.5", overall.Text);
                        harvestMenu = await OpenHarvestMenu(overall);
                        var numberResponse = AnswerTaskDialog("加入数字", "加入", "3.5");
                        InvokeTaskMenu(harvestMenu, "加入数字");
                        await numberResponse;
                        const string harvestText = "读完07:453.5一章，手输 11:29 和 3.5";
                        Assert.Equal("今天完成整理@学习第一章：" + harvestText, overall.Text);
                        var inlineRecord = Assert.Single(overall.Read().Harvests);
                        Assert.Equal("今天完成整理".Length, inlineRecord.NoteOffset);
                        Assert.Equal(new HarvestField[] { new(2, Time: new(7, 45)), new(7, Number: 3.5m) }, inlineRecord.Fields);
                        SaveElementPreview(overall, "harvest-inline-structured.png", window.Background);
                        var beforeManualSave = await journal.ReadDayAsync(date);
                        Assert.Empty(beforeManualSave.Tasks);
                        Assert.Empty(beforeManualSave.Notes);
                        Assert.Empty(beforeManualSave.Harvests);
                        Assert.Null(beforeManualSave.SelfFulfillment);
                        Assert.DoesNotContain((await journal.ReadTaskLibraryAsync()).Tasks, task => task.Name == "学习 D2L");
                        Assert.Equal("未保存", Badge());
                        Click("下一年");
                        await WaitFor(() => Find<Button>().Any(button => AutomationProperties.GetName(button) == "2027-12-03 每日任务"));
                        Assert.Equal("未保存", Badge());
                        Click("上一年");
                        await WaitFor(() => Find<Button>().Any(button => AutomationProperties.GetName(button) == "2026-12-04 每日任务"));
                        Click("下月");
                        await WaitFor(() => Find<Button>().Any(button => AutomationProperties.GetName(button) == "2027-01-20 每日任务"));
                        Assert.Equal("未保存", Badge());
                        Click("回到今天");
                        await WaitFor(() => Find<Button>().Any(button => AutomationProperties.GetName(button) == "2026-12-04 每日任务"));
                        await ChooseLeave(window, "继续编辑", () => Leave("2026-12-04 每日任务"), "任务");
                        Assert.Equal("未保存", Badge());
                        var originalChecklist = Find<JournalChecklist>().Single();
                        var pageScroll = (ScrollViewer)root;
                        pageScroll.ScrollToEnd();
                        window.UpdateLayout();
                        var offsetBeforeSave = pageScroll.VerticalOffset;
                        Assert.True(offsetBeforeSave > 0);
                        Assert.IsType<Canvas>(Nav("保存任务").Content);
                        Click("保存任务");
                        await WaitFor(() => Status() == "已保存");
                        Assert.Equal("已保存", Badge());
                        window.UpdateLayout();
                        Assert.InRange(pageScroll.VerticalOffset, offsetBeforeSave - 1, offsetBeforeSave + 1);
                        pageScroll.ScrollToEnd();
                        pageScroll.ScrollToTop();
                        SavePreview(window, "journal-save-header-440.png");
                        Assert.Same(originalChecklist, Find<JournalChecklist>().Single());
                        Assert.Contains("有日常记录", Assert.IsType<string>(Find<Button>().Single(button => Equals(button.Tag, date)).ToolTip));
                        Assert.Equal(80, (await journal.ReadDayAsync(date)).SelfFulfillment);
                        Assert.Equal(harvestText, Assert.Single((await journal.ReadDayAsync(date)).Harvests).Text);
                        Assert.StartsWith("综合分次日显示",
                            Assert.IsType<string>(Find<TextBlock>().Single(text => text.Text == "每日状态评分").ToolTip));
                        var savedTasks = (await journal.ReadDayAsync(date)).Tasks;
                        Assert.Equal(2, savedTasks.Length);
                        var parentTask = savedTasks.Single(t => t.Text == "学习 D2L");
                        var childTask = savedTasks.Single(t => t.Text == "学习第一章");
                        Assert.Null(parentTask.ParentId);
                        Assert.Equal("重点看反向传播推导", parentTask.Description);
                        Assert.Equal(parentTask.Id, childTask.ParentId);
                        var manager = Find<JournalTaskManager>().Single();
                        Assert.Contains(Walk(manager).OfType<TextBlock>(), text => text.Text == "任务库");
                        Assert.NotNull(Nav("选择库任务 学习 D2L"));
                        Assert.DoesNotContain(Walk(manager).OfType<ComboBox>(), box => box.Items.Contains("当前安排"));
                        Assert.Empty(Walk(manager).OfType<CheckBox>());
                        AssertTaskDetailsLayout("学习第一章");
                        Assert.Equal("暂无描述", Find<TextBlock>().Single(text => text.Name == "JournalTaskNotePreview").Text);
                        Assert.Equal("", PlacementCompletion("未完成 学习第一章").Text);
                        Assert.Equal("已保存", Badge());
                        Click("取消添加子任务");
                        AssertJournalOverlayLayout();
                        pageScroll.ScrollToTop();
                        SavePreview(window, "journal-day-440.png");
                        Click("收起日历");
                        SavePreview(window, "task-details-440.png");
                        Click("展开日历");
                        window.Width = 640;
                        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                        AssertJournalOverlayLayout();
                        AssertTaskDetailsLayout("学习第一章");
                        AssertDailyReviewColumns();
                        var wideCard = JournalCardBounds();
                        MoveOver(Find<StackPanel>().Single(panel => panel.Name == "JournalCalendarRegion"), Mouse.MouseLeaveEvent);
                        Assert.Equal(wideCard, JournalCardBounds());
                        SavePreview(window, "task-details-640.png");
                        Click("展开日历");
                        SavePreview(window, "journal-day-640.png");
                        SaveElementPreview(manager, "task-manager-640.png");

                        Click($"{week.Key} 周任务");
                        await WaitFor(() => Find<HarvestTextBox>().Any(box => AutomationProperties.GetName(box) == "收获记录"));
                        AssertJournalHeaderAndFooter($"第{week.Unit}周任务", "本周任务");
                        AssertTaskDetailsLayout("完成实验");
                        Assert.Contains(Find<Grid>(), grid => grid.Name == "JournalPlanCalendar");
                        Assert.Contains(Find<TextBlock>(), text => text.Text == "本周日任务追踪");
                        Assert.Contains(Find<TextBlock>(), text => text.Text == "任务编排");
                        AssertParentReference("本月参考");
                        Assert.DoesNotContain(Find<TextBlock>(), text => text.Text.Contains("计划") || text.Text.Contains("本级") || text.Text.Contains("下级") || text.Text.Contains("上级") || text.Text.Contains("季度"));
                        var weekTracking = AssertReviewLayout("本周日任务追踪");
                        var daysTracked = Walk(weekTracking).OfType<Expander>().ToArray();
                        Assert.Equal(week.Range().Days().Select(day => $"{day:yyyy-MM-dd}"),
                            daysTracked.Select(entry => Assert.IsType<string>(entry.Header).Split(' ')[0]));
                        var previousTracking = daysTracked.Single(entry => Equals(entry.Header, $"{previous:yyyy-MM-dd}  1/1"));
                        Assert.True(previousTracking.IsExpanded);
                        Assert.Contains(Walk(previousTracking).OfType<TextBlock>(), text => text.Text == "✓");
                        Assert.Contains(Walk(previousTracking).OfType<TextBlock>(), text => text.Text == "整理笔记");
                        var dailyTracking = daysTracked.Single(entry => Equals(entry.Header, $"{date:yyyy-MM-dd}  0/2"));
                        Assert.True(dailyTracking.IsExpanded);
                        Assert.Contains(Walk(dailyTracking).OfType<TextBlock>(), text => text.Text == "○");
                        Click("查看描述 学习 D2L");
                        Assert.Contains(Walk(dailyTracking).OfType<TextBlock>(), text => text.Text == "重点看反向传播推导");
                        Click("收起日历");
                        pageScroll.ScrollToTop();
                        SavePreview(window, "journal-week-640.png");
                        Click("展开日历");
                        var emptyDay = week.Range().End;
                        Assert.Contains(daysTracked, entry => !entry.IsExpanded && Equals(entry.Header, $"{emptyDay:yyyy-MM-dd}  0/0"));
                        Click($"{emptyDay:yyyy-MM-dd} 未评分");
                        await WaitFor(() => Find<TextBlock>().Any(text => text.Text == $"{emptyDay:yyyy-MM-dd} 每日任务"));
                        AssertJournalHeaderAndFooter($"{emptyDay:yyyy-MM-dd} 每日任务", "当日任务");
                        Click($"{week.Key} 周任务");
                        await WaitFor(() => Find<HarvestTextBox>().Any(box => AutomationProperties.GetName(box) == "收获记录"));
                        Assert.Equal("已保存", Badge());
                        Assert.DoesNotContain(Find<TextBox>(), box => AutomationProperties.GetName(box) == "一句话概括");
                        Assert.Equal("", PlacementCompletion("未完成 完成实验").Text);
                        OpenProgress();
                        ToggleHome("完成任务 完成实验");
                        Assert.Equal("未保存", Badge());
                        Assert.Equal("✓", PlacementCompletion("已完成 完成实验").Text);
                        Assert.False(Assert.Single((await journal.ReadPlanAsync(week)).Goals).Done);
                        Find<HarvestTextBox>().Single(box => AutomationProperties.GetName(box) == "收获记录").Text = "周复盘";
                        await ChooseLeave(window, "保存并离开", () => Leave("2026-12 月任务"), "任务");
                        await WaitFor(() => Find<TextBlock>().Any(text => text.Text == "12月任务"));
                        Assert.True(Assert.Single((await journal.ReadPlanAsync(week)).Goals).Done);
                        Assert.Equal("周复盘", (await journal.ReadPlanAsync(week)).Notes);
                        AssertJournalHeaderAndFooter("12月任务", "本月任务");
                        Assert.Contains(Find<TextBlock>(), text => text.Text == "本月周任务追踪");
                        var monthTracking = AssertReviewLayout("本月周任务追踪");
                        Assert.Equal(PeriodKey.For(PeriodKind.Month, date).ChildPeriods().Length, Walk(monthTracking).OfType<Expander>().Count());
                        var weekEntry = Walk(monthTracking).OfType<Expander>().Single(entry => Equals(entry.Header, $"{week.Key}  1/1"));
                        Assert.Contains(Walk(weekEntry).OfType<TextBlock>(), text => text.Text == "✓");
                        Assert.NotNull(Nav("选择库任务 学习 D2L"));
                        Assert.Contains(Find<TextBlock>(), text => text.Text == "任务编排");
                        AssertParentReference("本年参考");
                        Find<TextBox>().Single(box => AutomationProperties.GetName(box) == "新任务").Text = "月度主线";
                        Click("添加任务");
                        AddSubtask("月度主线");
                        Find<TextBox>().Single(box => AutomationProperties.GetName(box) == "新子任务").Text = "阶段一";
                        Click("确认添加子任务");
                        Assert.Empty((await journal.ReadPlanAsync(PeriodKey.For(PeriodKind.Month, date))).Goals);
                        Click("保存任务");
                        await WaitFor(() => Status() == "已保存");
                        AssertTaskDetailsLayout("阶段一");
                        AssertTaskPath("阶段一", "月度主线");
                        var monthGoals = (await journal.ReadPlanAsync(PeriodKey.For(PeriodKind.Month, date))).Goals;
                        Assert.Equal(2, monthGoals.Length);
                        Assert.Equal(monthGoals[0].Id, monthGoals[1].ParentId);
                        AssertJournalOverlayLayout();
                        SavePreview(window, "journal-month-640.png");
                        SaveElementPreview(Find<Border>().Single(card => card.Name == "JournalTaskCard"), "review-month-640.png", window.Background);

                        Click("2026 年任务");
                        await WaitFor(() => view.IsEnabled && Find<TextBlock>().Any(text => text.Text == "2026年任务"));
                        Assert.NotNull(Nav("2026-12 月任务"));
                        AssertJournalHeaderAndFooter("2026年任务", "本年任务");
                        Assert.Contains(Find<TextBlock>(), text => text.Text == "任务编排");
                        Assert.DoesNotContain(Find<Border>(), border => border.Name == "JournalParentTasks");
                        Assert.Equal(8, Find<System.Windows.Shapes.Polygon>().Single(polygon => polygon.Name == "JournalTaskSurface").Points.Count);
                        Assert.Contains(Find<TextBlock>(), text => text.Text == "本年月任务追踪");
                        Assert.Equal(12, Walk(AssertReviewLayout("本年月任务追踪")).OfType<Expander>().Count());
                        Assert.DoesNotContain(Find<TextBlock>(), text => text.Text.Contains("计划") || text.Text.Contains("季度") || text.Text.Contains("本级") || text.Text.Contains("下级") || text.Text.Contains("上级"));
                        AssertJournalOverlayLayout();
                        SavePreview(window, "journal-year-640.png");

                        var inherited = Find<Expander>().Single(expander => Equals(expander.Header, "2026-12  0/2"));
                        inherited.IsExpanded = true;
                        var inheritedLines = Walk((DependencyObject)inherited.Content).OfType<TextBlock>().Select(t => t.Text).ToArray();
                        Assert.Contains("阶段一", inheritedLines);
                        Assert.DoesNotContain("学习 D2L", inheritedLines);
                        Assert.DoesNotContain("完成实验", inheritedLines);
                        var search = Find<TextBox>().Single(box => AutomationProperties.GetName(box) == "搜索任务或描述");
                        search.Text = "反向传播";
                        Assert.NotNull(Nav("选择库任务 学习 D2L"));
                        Assert.DoesNotContain(Walk(manager).OfType<Button>(), button => AutomationProperties.GetName(button) == "选择库任务 完成实验");
                        search.Text = "";

                        Find<HarvestTextBox>().Single(box => AutomationProperties.GetName(box) == "收获记录").Text = "应丢弃";
                        await ChooseLeave(window, "放弃修改", async () =>
                        {
                            window.Close();
                            await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                        }, "任务");
                        await WaitFor(() => !window.IsVisible);
                        Assert.Equal("", (await journal.ReadPlanAsync(PeriodKey.For(PeriodKind.Year, date))).Notes);
                        window.Width = 440;
                        window.Show();
                        Assert.Equal("已保存", Badge());
                        Click("2026-12 月任务");
                        await WaitFor(() => Find<TextBlock>().Any(text => text.Text == "12月任务"));
                        AssertJournalHeaderAndFooter("12月任务", "本月任务");
                        AssertReviewLayout("本月周任务追踪");
                        SaveElementPreview(Find<Border>().Single(card => card.Name == "JournalTaskCard"), "review-month-440.png", window.Background);
                        Assert.Equal("", PlacementCompletion("未完成 阶段一").Text);
                        OpenProgress();
                        ToggleHome("完成任务 月度主线 · 阶段一");
                        Assert.Equal("未保存", Badge());
                        AddSubtask("阶段一");
                        Find<TextBox>().Single(box => AutomationProperties.GetName(box) == "新子任务").Text = "完成实";
                        Click("使用选中的已有任务");
                        Click("保存任务");
                        await WaitFor(() => Status() == "已保存");
                        var savedMonth = (await journal.ReadPlanAsync(PeriodKey.For(PeriodKind.Month, date))).Goals;
                        Assert.True(savedMonth[1].Done);
                        var monthCopy = savedMonth.Last();
                        Assert.Equal(monthGoals[1].Id, monthCopy.ParentId);
                        Assert.False(monthCopy.Done);
                        Assert.Equal(Assert.Single((await journal.ReadPlanAsync(week)).Goals).TaskId, monthCopy.TaskId);
                        Click("2026 年任务");
                        await WaitFor(() => Find<Expander>().Any(e => Equals(e.Header, "2026-12  1/3")));
                        var monthEntry = Find<Expander>().Single(entry => Equals(entry.Header, "2026-12  1/3"));
                        Assert.True(monthEntry.IsExpanded);
                        Assert.Contains(Walk(monthEntry).OfType<TextBlock>(), text => text.Text == "✓");
                        Click("回到今天");
                        await WaitFor(() => Find<TextBlock>().Any(text => text.Text == $"{date:yyyy-MM-dd} 每日任务"));
                        Click("返回");
                        await WaitFor(() => !view.IsVisible && Find<ScoreHeatmapControl>().Length == 1);
                        Assert.DoesNotContain(Find<ComboBox>(), box => AutomationProperties.GetName(box) == "热力图统计月份");
                        Assert.DoesNotContain(Find<TextBlock>(), text => text.Text.Contains("全年  已评分"));
                        var tiles = Find<Button>().Where(button => button.Tag is DateOnly).ToArray();
                        Assert.Equal(365, tiles.Length);
                        var target = tiles.Single(button => Equals(button.Tag, previous));
                        Assert.Equal((Color)ColorConverter.ConvertFromString("#63aa82"), ((SolidColorBrush)target.Background).Color);
                        target.BringIntoView();
                        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                        Assert.True(target.IsEnabled);
                        ((ScrollViewer)root).ScrollToEnd();
                        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                        SavePreview(window, "home-heatmap-440.png");
                        target.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await WaitFor(() => view.IsEnabled && Find<HarvestTextBox>().Any(box => box.Text == "昨天的记录"));
                        Click("返回");
                        await WaitFor(() => !view.IsVisible);
                        await WaitFor(() => Find<CheckBox>().Any(box => AutomationProperties.GetName(box) == "完成任务 学习 D2L · 学习第一章"));
                        var homeTask = Nav("查看任务详情 学习第一章");
                        var homePath = Assert.IsType<TextBlock>(homeTask.Content);
                        Assert.Equal("学习第一章 ‹ 学习 D2L", string.Concat(homePath.Inlines.OfType<Run>().Select(run => run.Text)));
                        Assert.Equal(TextWrapping.NoWrap, homePath.TextWrapping);
                        Assert.Equal(TextTrimming.CharacterEllipsis, homePath.TextTrimming);
                        Assert.Equal("学习第一章 ‹ 学习 D2L", Assert.IsType<TextBlock>(homeTask.ToolTip).Text);
                        await WaitFor(() => Walk(homeWeek).OfType<TextBlock>().Any(text => text.Text == "本周任务  1/1"));
                        Assert.Contains(Walk(homeWeek).OfType<TextBlock>(), text => text.Text == "✓");
                        ToggleHome("完成任务 学习 D2L · 学习第一章");
                        await WaitFor(() => Find<TextBlock>().Any(text => text.Text == "今日任务  1/2"));
                        ToggleHome("完成任务 学习 D2L");
                        await WaitFor(() => Find<TextBlock>().Any(text => text.Text == "今日任务  2/2"));
                        Assert.All((await journal.ReadDayAsync(date)).Tasks, item => Assert.True(item.Done));
                        Assert.DoesNotContain(Walk(homeTasks).OfType<Button>(), button =>
                            AutomationProperties.GetName(button).StartsWith("从编排中移除") || AutomationProperties.GetName(button) == "添加任务");
                        var homeOverall = Walk(homeTasks).OfType<HarvestTextBox>().Single(box => AutomationProperties.GetName(box) == "收获记录");
                        ReplaceHarvestText(homeOverall, 0, "今天完成整理".Length, "首页整理记录");
                        homeOverall.Focus();
                        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                        var homeJournal = Walk(homeTasks).OfType<JournalHarvestEditor>().Single();
                        homeOverall.AppendText("@");
                        homeOverall.CaretIndex = homeOverall.Text.Length;
                        var homeChoices = await FindHarvestChoices(homeOverall);
                        SaveElementPreview(homeChoices, "home-harvest-task-choices.png", homeTasks.Background);
                        var editorHeight = homeJournal.ActualHeight;
                        var down = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(homeOverall), 0, Key.Down)
                            { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                        homeOverall.RaiseEvent(down);
                        Assert.True(down.Handled);
                        Assert.Equal(1, homeChoices.SelectedIndex);
                        homeOverall.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(homeOverall), 0, Key.Escape)
                            { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                        Assert.False(HarvestPopup(homeOverall).IsOpen);
                        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                        Assert.Equal(editorHeight, homeJournal.ActualHeight);
                        ReplaceHarvestText(homeOverall, homeOverall.Text.Length - 1, 1, "@学习第一");
                        homeOverall.CaretIndex = homeOverall.Text.Length;
                        homeChoices = await FindHarvestChoices(homeOverall);
                        var homeChoice = Assert.IsType<ListBoxItem>(homeChoices.ItemContainerGenerator.ContainerFromIndex(0));
                        homeChoice.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                            { RoutedEvent = Mouse.PreviewMouseDownEvent });
                        var homeTimeMenu = await OpenHarvestMenu(homeOverall);
                        var homeTime = AnswerTaskDialog("加入时间", "加入", "7:43");
                        InvokeTaskMenu(homeTimeMenu, "加入时间");
                        await homeTime;
                        TextCompositionManager.StartComposition(new(InputManager.Current, homeOverall, "首页补充第一章",
                            TextCompositionAutoComplete.On));
                        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                        EditingCommands.EnterParagraphBreak.Execute(null, homeOverall);
                        homeOverall.Selection.Text = "当天总评";
                        Assert.Single(Walk(homeTasks).OfType<HarvestTextBox>());
                        (await OpenHarvestMenu(homeOverall)).IsOpen = false;
                        Walk(homeTasks).OfType<ComboBox>().Single(box => AutomationProperties.GetName(box) == "自我充实度").SelectedIndex = 3;
                        Assert.DoesNotContain(Walk(homeTasks).OfType<Button>(), button =>
                            AutomationProperties.GetName(button) == "保存今日记录");
                        Assert.DoesNotContain(Walk(homeTasks).OfType<TextBlock>(), text => text.Text == "已保存");
                        var reviewedOnHome = await WaitForHomeReview(day => day.SelfFulfillment == 60 && day.Harvests.Length == 2);
                        Assert.Equal("首页整理记录\n当天总评", reviewedOnHome.Notes);
                        Assert.Equal(60, reviewedOnHome.SelfFulfillment);
                        const string homeRecordText = "@学习第一章：07:43首页补充第一章";
                        Assert.Equal(new[] { harvestText, "07:43首页补充第一章" }, reviewedOnHome.Harvests.Select(record => record.Text));
                        Assert.Equal(new HarvestField(0, Time: new TimeOnly(7, 43)), Assert.Single(reviewedOnHome.Harvests[1].Fields));
                        Assert.All(reviewedOnHome.Tasks, item => Assert.True(item.Done));
                        SaveElementPreview(homeOverall, "home-harvest-task-scope.png", homeTasks.Background);
                        int lastRecord = homeOverall.Text.LastIndexOf(homeRecordText, StringComparison.Ordinal);
                        Assert.True(lastRecord > "首页整理记录".Length);
                        ReplaceHarvestText(homeOverall, lastRecord, homeRecordText.Length, "");
                        var afterHarvestDelete = await WaitForHomeReview(day => day.Harvests.Length == 1);
                        Assert.Equal(reviewedOnHome.Notes, afterHarvestDelete.Notes);
                        Assert.Equal(reviewedOnHome.Harvests[0], Assert.Single(afterHarvestDelete.Harvests));
                        SavePreview(window, "home-tasks-440.png");
                        SaveElementPreview(homeTasks, "home-task-shape-440.png", window.Background);
                        window.Width = 640;
                        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                        AssertHomeLayout(stacked: false);
                        SavePreview(window, "home-tasks-640.png");
                        SaveElementPreview(homeTasks, "home-task-shape-640.png", window.Background);
                        ReplaceHarvestText(homeOverall, 0, "首页整理记录".Length, "切页前自动保存");
                        Click("今日任务");
                        await WaitFor(() => view.IsVisible && view.IsEnabled && Find<HarvestTextBox>().Any(box => box.Text.StartsWith("切页前自动保存", StringComparison.Ordinal)));
                        Assert.Equal("切页前自动保存\n当天总评", (await journal.ReadDayAsync(date)).Notes);
                        Assert.Equal("✓", PlacementCompletion("已完成 学习第一章").Text);
                        localDate = date.AddDays(1);
                        Click("返回");
                        await WaitFor(() => Find<TextBlock>().Any(text => text.Text == "昨日状态评分  65 分"));
                        Click("查看前一天任务");
                        await WaitFor(() => Find<TextBlock>().Any(text => text.Text == $"{date:MM-dd} 任务  2/2"));
                        Assert.DoesNotContain(Walk(homeTasks).OfType<Button>(), button =>
                            AutomationProperties.GetName(button) == "查看任务详情 整理笔记");
                        Click("查看后一天任务");
                        await WaitFor(() => Find<TextBlock>().Any(text => text.Text == "昨日状态评分  65 分"));
                        Click("昨日状态评分");
                        await WaitFor(() => view.IsEnabled && Find<TextBlock>().Any(text =>
                            text.Text.StartsWith("综合 65 分") && text.Text.EndsWith("自评 3/5")));
                        Click("返回");
                        await WaitFor(() => !view.IsVisible);
                        Assert.IsType<Canvas>(Nav("开始工作").Content);
                        Click("任务");
                        await WaitFor(() => Find<TextBlock>().Any(text => text.Text == $"{localDate:yyyy-MM-dd} 每日任务"));
                        Assert.DoesNotContain(Find<TextBlock>(), text => text.Text.StartsWith("综合 65 分"));
                        await CreateTaskInLibrary("新日任务");
                        await AddSubtaskFromManager("新日任务", "第一步");
                        Assert.Empty((await journal.ReadDayAsync(localDate)).Tasks);
                        await AddSubtaskFromManager("新日任务", "D2L", reuse: true);
                        var taskLibrary = await journal.ReadTaskLibraryAsync();
                        var rootTask = taskLibrary.Tasks.Single(task => task.Name == "新日任务");
                        Assert.Contains(parentTask.TaskId, taskLibrary.Children[rootTask.Id]);
                        Click("展开子任务 学习 D2L");
                        Click("选择库任务 学习 D2L");
                        Assert.Equal("学习第一章", Assert.IsType<TextBlock>(Nav("选择库任务 学习第一章").Content).Text);
                        Assert.Equal("重点看反向传播推导", Assert.IsType<TextBlock>(Nav("双击编辑库任务描述").Content).Text);
                        window.UpdateLayout();
                        Assert.Same(UiTheme.JournalPanel, manager.Background);
                        Assert.Same(UiTheme.JournalHeading, Walk(manager).OfType<Border>().Single(border => border.Name == "JournalLibraryHeading").Background);
                        Assert.Same(UiTheme.JournalDetailHeading, Walk(manager).OfType<Border>().Single(border => border.Name == "JournalLibraryTitleBand").Background);
                        Assert.Same(UiTheme.JournalReference, Walk(manager).OfType<Border>().Single(border => border.Name == "JournalLibraryUsesCard").Background);
                        AssertLibraryToolbar(narrow: false, "task-library.png", "task-library-filter-open-640.png");
                        window.Width = 440;
                        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                        AssertLibraryToolbar(narrow: true, "task-library-440.png", "task-library-filter-open-440.png");
                        window.Width = 640;
                        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                        search.Text = "D2L";
                        Click("选择库任务 学习 D2L");
                        Nav("双击编辑库任务名称").RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                            { RoutedEvent = Control.MouseDoubleClickEvent });
                        Find<TextBox>().Single(box => AutomationProperties.GetName(box) == "库任务名称").Text = "复习 D2L";
                        Click("完成编辑库任务");
                        await WaitFor(() => Status() == "任务已保存" && Find<Button>().Any(button =>
                            AutomationProperties.GetName(button) == "双击编辑库任务名称"));
                        Assert.Equal("复习 D2L", Assert.IsType<TextBlock>(Nav("选择库任务 复习 D2L").Content).Text);
                        Assert.Equal("复习 D2L", Assert.IsType<TextBlock>(Nav("双击编辑库任务名称").Content).Text);
                        Assert.True((await journal.ReadDayAsync(date)).Tasks.Single(item => item.Text == "复习 D2L").Done);
                        search.Text = "";
                        await view.OpenDayAsync(date);
                        AssertTaskPath("学习第一章", "新日任务 | 复习 D2L");
                        Assert.DoesNotContain((await journal.ReadDayAsync(date)).Tasks, item => item.TaskId == rootTask.Id);
                        Click("选择库任务 新日任务");
                        Nav("双击编辑库任务名称").RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
                            { RoutedEvent = Control.MouseDoubleClickEvent });
                        Find<TextBox>().Single(box => AutomationProperties.GetName(box) == "库任务名称").Text = "阅读计划";
                        Click("完成编辑库任务");
                        await WaitFor(() => Status() == "任务已保存");
                        AssertTaskPath("学习第一章", "阅读计划 | 复习 D2L");
                        Assert.Equal("阅读计划 | 复习 D2L", Find<TextBlock>().Single(text => text.Name == "JournalTaskDetailsPath").Text);

                        await view.OpenDayAsync(localDate);
                        Find<TextBox>().Single(box => AutomationProperties.GetName(box) == "新任务").Text = "阅读计";
                        Click("使用选中的已有任务");
                        Click("保存任务");
                        await WaitFor(() => Status() == "已保存");
                        var nextDayTasks = (await journal.ReadDayAsync(localDate)).Tasks;
                        Assert.Equal(4, nextDayTasks.Length);
                        Assert.All(nextDayTasks, item => Assert.False(item.Done));
                        Assert.Equal(rootTask.Id, nextDayTasks[0].TaskId);
                        Click("选择库任务 阅读计划");
                        var uses = Find<Expander>().Single(entry => entry.Name == "JournalLibraryTaskUses");
                        Assert.Equal("记录，已编排 1 次", AutomationProperties.GetName(uses));
                        uses.IsExpanded = true;
                        Assert.Contains(Walk(uses).OfType<TextBlock>(), text => text.Text == $"{localDate:yyyy-MM-dd}");
                        Assert.Equal(nextDayTasks[0].Id, nextDayTasks.Single(item => item.TaskId == parentTask.TaskId).ParentId);
                        Click("任务详情 学习第一章");
                        AssertTaskPath("学习第一章", "阅读计划 | 复习 D2L");
                        Find<HarvestTextBox>().Single(box => AutomationProperties.GetName(box) == "收获记录").Text = "留在编辑框";
                        await AddSubtaskFromManager("学习第一章", "回顾要点");
                        Assert.Equal("留在编辑框", Find<HarvestTextBox>().Single(box => AutomationProperties.GetName(box) == "收获记录").Text);
                        Assert.Empty((await journal.ReadDayAsync(localDate)).Notes);
                        Assert.Equal(nextDayTasks.AsEnumerable(), (await journal.ReadDayAsync(localDate)).Tasks.AsEnumerable());
                        AssertTaskPath("学习第一章", "阅读计划 | 复习 D2L");
                        var afterLibraryAddition = await journal.ReadTaskLibraryAsync();
                        var leafTask = afterLibraryAddition.Tasks.Single(task => task.Name == "学习第一章");
                        var newChild = afterLibraryAddition.Tasks.Single(task => task.Name == "回顾要点");
                        Assert.Contains(newChild.Id, afterLibraryAddition.Children[leafTask.Id]);
                        Assert.Empty(afterLibraryAddition.UsesByTask[newChild.Id]);
                        await CreateTaskInLibrary("待删除任务", rejectName: "阅读计划");
                        var archiveSingle = AnswerTaskDialog("归档任务", "保存");
                        Click("归档库任务 待删除任务");
                        await archiveSingle;
                        await WaitFor(() => Status() == "任务已归档");
                        Assert.True((await journal.ReadTaskLibraryAsync()).Tasks.Single(task => task.Name == "待删除任务").Archived);
                        Click("打开归档任务库");
                        var restoreSingle = AnswerTaskDialog("恢复任务", "保存");
                        Click("恢复库任务 待删除任务");
                        await restoreSingle;
                        await WaitFor(() => Status() == "任务已恢复");
                        Click("返回任务库");
                        Find<HarvestTextBox>().Single(box => AutomationProperties.GetName(box) == "收获记录").Text = "";
                        if (Find<Button>().Any(button => AutomationProperties.GetName(button) == "收起日历")) Click("收起日历");
                        window.Width = 560;
                        pageScroll.ScrollToTop();
                        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                        AssertTaskDetailsLayout("学习第一章");
                        AssertParentReference("本周参考");
                        SavePreview(window, "task-reference-day-560.png");
                        Assert.Equal("×", Nav("从编排中移除 学习第一章").Content);
                        Assert.Equal("从编排中移除", Nav("从编排中移除 学习第一章").ToolTip);
                        var archiveResponse = AnswerTaskDialog("归档任务", "仅归档此任务");
                        Click("归档库任务 阅读计划");
                        await archiveResponse;
                        await WaitFor(() => Status() == "任务已归档" && view.IsEnabled);
                        Assert.Equal(nextDayTasks.AsEnumerable(), (await journal.ReadDayAsync(localDate)).Tasks.AsEnumerable());
                        Click("打开归档任务库");
                        await DeleteArrangedTask("取消");
                        Assert.True((await journal.ReadTaskLibraryAsync()).ById.ContainsKey(rootTask.Id));
                        AssertTaskPath("学习第一章", "阅读计划 | 复习 D2L");
                        await DeleteArrangedTask("删除任务");
                        await WaitFor(() => Status() == "任务已删除");
                        Assert.False((await journal.ReadTaskLibraryAsync()).ById.ContainsKey(rootTask.Id));
                        Click("返回任务库");
                        var afterDelete = (await journal.ReadDayAsync(localDate)).Tasks;
                        Assert.Equal(nextDayTasks.Length - 1, afterDelete.Length);
                        Assert.All(afterDelete, item => Assert.NotEqual(rootTask.Id, item.TaskId));
                        AssertTaskPath("学习第一章", "复习 D2L");

                        const string movingTask = "第一步";
                        var moving = afterDelete.Single(item => item.Text == movingTask);
                        var chapter = afterDelete.Single(item => item.Text == "学习第一章");
                        var checklist = Find<JournalChecklist>().Single();
                        var swapped = afterDelete.SetItem(afterDelete.IndexOf(moving), chapter)
                            .SetItem(afterDelete.IndexOf(chapter), moving);
                        Assert.True(checklist.SwapPlacements(moving.Id, chapter.Id));
                        Assert.Equal(afterDelete.AsEnumerable(), (await journal.ReadDayAsync(localDate)).Tasks.AsEnumerable());
                        Click("保存任务");
                        await WaitFor(() => Status() == "已保存");
                        Assert.Equal(swapped.AsEnumerable(), (await journal.ReadDayAsync(localDate)).Tasks.AsEnumerable());
                        AssertTaskPath("学习第一章", "复习 D2L");
                        var parentOccurrence = afterDelete.Single(item => item.Text == "复习 D2L");
                        var menu = await OpenTaskMenu();
                        Assert.Equal(new[] { "加入父任务", "添加子任务" }, VisibleMenuEntries(menu));
                        var useParent = ChooseParent();
                        InvokeTaskMenu(menu, "加入父任务");
                        await useParent;
                        await WaitFor(() => Status() == "已加入「复习 D2L」");
                        AssertTaskPath(movingTask, "复习 D2L");
                        var nested = (await journal.ReadDayAsync(localDate)).Tasks.Single(item => item.Id == moving.Id);
                        Assert.Equal(moving with { ParentId = parentOccurrence.Id }, nested);

                        menu = await OpenTaskMenu();
                        Assert.Equal(new[] { "加入父任务", "添加子任务", "离开父任务" }, VisibleMenuEntries(menu));
                        var unlinkResponse = AnswerTaskDialog("解除父子关系", "保存");
                        InvokeTaskMenu(menu, "离开父任务");
                        await unlinkResponse;
                        await WaitFor(() => Status() == "已解除父子关系");
                        AssertTaskPath(movingTask, "");
                        menu = await OpenTaskMenu();
                        Assert.Equal(new[] { "加入父任务", "添加子任务" }, VisibleMenuEntries(menu));
                        InvokeTaskMenu(menu, "添加子任务");
                        Assert.Contains(Find<TextBox>(), box => AutomationProperties.GetName(box) == "新子任务");
                        Click("取消添加子任务");

                        Click("选择库任务 " + movingTask);
                        var repeat = Find<JournalRepeatEditor>().Single();
                        var repeatFrequency = Walk(repeat).OfType<ComboBox>().Single();
                        var repeatDate = Walk(repeat).OfType<DatePicker>().Single();
                        await WaitFor(() => Equals(repeatFrequency.SelectedItem, "从不"));
                        Assert.Equal(localDate.ToDateTime(TimeOnly.MinValue), repeatDate.SelectedDate);
                        Assert.Equal(repeatDate.SelectedDate, repeatDate.DisplayDateStart);
                        repeatDate.SelectedDate = localDate.AddDays(7).ToDateTime(TimeOnly.MinValue);
                        repeatFrequency.SelectedItem = "周一至周五";
                        Assert.Null(await journal.ReadRepeatRuleAsync(moving.TaskId));
                        Click("保存重复安排");
                        await WaitFor(() => Status() == "已保存重复安排" && !repeat.HasChanges);
                        var rule = await journal.ReadRepeatRuleAsync(moving.TaskId);
                        Assert.NotNull(rule);
                        Assert.Equal(TaskRepeatKind.Weekdays, rule.Kind);
                        Assert.Equal(localDate.AddDays(7), rule.Start);
                        Assert.Equal(rule.Start.ToDateTime(TimeOnly.MinValue), repeatDate.SelectedDate);
                        repeatFrequency.SelectedItem = "每周指定星期";
                        Assert.False(Nav("保存重复安排").IsEnabled);
                        Walk(repeat).OfType<CheckBox>().Single(box => Equals(box.Content, "周一")).IsChecked = true;
                        Assert.True(Nav("保存重复安排").IsEnabled);
                        Click("取消修改重复安排");
                        Assert.Equal("周一至周五", repeatFrequency.SelectedItem);
                        Assert.Equal(rule, await journal.ReadRepeatRuleAsync(moving.TaskId));
                        window.Width = window.MinWidth;
                        window.UpdateLayout();
                        var repeatLabels = Walk(repeat).OfType<TextBlock>().Where(label => label.Text is "重复频率" or "生效日期").ToArray();
                        Assert.Equal(2, repeatLabels.Length);
                        Assert.All(repeatLabels, label =>
                            Assert.InRange(label.TranslatePoint(new Point(label.ActualWidth, 0), repeat).X, 0, repeat.ActualWidth));
                        SaveElementPreview(Find<JournalTaskManager>().Single(), "task-repeat-inline-440.png", UiTheme.JournalPanel);
                        window.Width = 560;
                        window.UpdateLayout();
                        Assert.Contains(Walk(repeat).OfType<TextBlock>(), label => label.Text == "重复，从");
                        Assert.Contains(Walk(repeat).OfType<TextBlock>(), label => label.Text == "开始");
                        SaveElementPreview(Find<JournalTaskManager>().Single(), "task-repeat-inline-560.png", UiTheme.JournalPanel);
                        repeatFrequency.SelectedItem = "从不";
                        repeatDate.SelectedDate = localDate.AddDays(8).ToDateTime(TimeOnly.MinValue);
                        Click("保存任务");
                        await WaitFor(() => Status() == "已保存从不重复" && !repeat.HasChanges);
                        Assert.Equal(new TaskRepeatRule(moving.TaskId, localDate.AddDays(8), TaskRepeatKind.Paused),
                            await journal.ReadRepeatRuleAsync(moving.TaskId));
                        Assert.DoesNotContain(Find<TextBlock>(), text => text.Text == "习惯库");

                        var beforeLibraryLink = await journal.ReadDayAsync(localDate);
                        var chooseLibraryParent = ChooseParent();
                        InvokeLibraryMenu(movingTask, "加入父任务");
                        await chooseLibraryParent;
                        await WaitFor(() => Status() == "已加入「复习 D2L」");
                        AssertTaskPath(movingTask, "复习 D2L");
                        var afterLibraryLink = await journal.ReadDayAsync(localDate);
                        Assert.Equal(beforeLibraryLink.Tasks.AsEnumerable(), afterLibraryLink.Tasks.AsEnumerable());

                        var nationalDay = new DateOnly(2026, 10, 1);
                        await journal.SaveDayAsync(DailyEntry.Empty(nationalDay) with { Notes = "节假日记录" });
                        await view.OpenDayAsync(nationalDay);
                        if (Find<Button>().Any(button => AutomationProperties.GetName(button) == "展开日历")) Click("展开日历");
                        var holiday = Nav("2026-10-01 每日任务");
                        var makeup = Nav("2026-10-10 每日任务");
                        Assert.Equal("1", DayNumber(holiday).Text);
                        Assert.Equal("10", DayNumber(makeup).Text);
                        Assert.Same(UiTheme.Warning, DayNumber(holiday).Foreground);
                        Assert.Same(UiTheme.Text, DayNumber(makeup).Foreground);
                        Assert.Single(Walk(holiday).OfType<TextBlock>());
                        Assert.Single(Walk(makeup).OfType<TextBlock>());
                        Assert.Same(UiTheme.Green, RecordDot(holiday).Background);
                        Assert.Equal("国庆节放假 · 有日常记录", AutomationProperties.GetHelpText(holiday));
                        Assert.Equal("2026-10-10 · 国庆节调休上班", makeup.ToolTip);
                        Assert.Same(UiTheme.Warning, DayNumber(Nav("2026-10-11 每日任务")).Foreground);
                        Assert.Equal("2026-10-11 · 周末", Nav("2026-10-11 每日任务").ToolTip);
                        Assert.Same(UiTheme.Warning, DayNumber(Nav("2026-10-17 每日任务")).Foreground);
                        Assert.Same(UiTheme.Text, DayNumber(Nav("2026-10-09 每日任务")).Foreground);
                        SaveElementPreview(Find<ContentControl>().Single(control => control.Name == "JournalMonthCalendar"),
                            "calendar-holiday-and-makeup.png", window.Background);
                        finished.TrySetResult();

                        static TextBlock DayNumber(Button button) => Walk(button).OfType<TextBlock>()
                            .Single(text => text.Name == "JournalCalendarDayNumber");

                        void AddSubtask(string title)
                        {
                            var row = Assert.IsType<Border>(Assert.IsType<DockPanel>(Nav("任务详情 " + title).Parent).Parent);
                            InvokeTaskMenu(row.ContextMenu, "添加子任务");
                        }

                        async Task<ContextMenu> OpenTaskMenu()
                        {
                            var row = Assert.IsType<Border>(Assert.IsType<DockPanel>(Nav("任务详情 " + movingTask).Parent).Parent);
                            Click("任务详情 " + movingTask);
                            var current = Assert.IsType<ContextMenu>(row.ContextMenu);
                            current.IsOpen = true;
                            await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                            return current;
                        }

                        static void ReplaceHarvestText(HarvestTextBox field, int offset, int length, string text)
                        {
                            field.CaretIndex = offset;
                            var start = field.CaretPosition;
                            field.CaretIndex = offset + length;
                            field.Selection.Select(start, field.CaretPosition);
                            field.Selection.Text = text;
                        }

                        async Task<ContextMenu> OpenHarvestMenu(HarvestTextBox field)
                        {
                            var menu = Assert.IsType<ContextMenu>(field.ContextMenu);
                            menu.PlacementTarget = field;
                            field.BringIntoView();
                            menu.IsOpen = true;
                            await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                            Assert.True(menu.IsOpen);
                            Assert.True(menu.ActualHeight > 0);
                            Assert.Equal(new[] { "加入时间", "加入数字" }, VisibleMenuEntries(menu));
                            Assert.All(menu.Items.OfType<MenuItem>(), item => Assert.Equal(typeof(MenuItem), item.Style?.TargetType));
                            Assert.Equal(2, menu.Items.Count);
                            return menu;
                        }

                        async Task<ListBox> FindHarvestChoices(HarvestTextBox field)
                        {
                            await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                            var popup = HarvestPopup(field);
                            Assert.Same(field, popup.PlacementTarget);
                            Assert.Equal(PlacementMode.Top, popup.Placement);
                            var list = Assert.IsType<ListBox>(popup.Child);
                            Assert.True(popup.IsOpen, $"Focus: {field.IsKeyboardFocused}. Task choices: {list.Items.Count}.");
                            Assert.Same(UiTheme.JournalPanel, list.Background);
                            Assert.InRange(list.ActualWidth, field.ActualWidth - 1, field.ActualWidth + 1);
                            if (field.PointToScreen(default).Y >= list.ActualHeight + 10)
                                Assert.True(list.PointToScreen(new Point(0, list.ActualHeight)).Y < field.PointToScreen(default).Y);
                            return list;
                        }

                        static Popup HarvestPopup(HarvestTextBox field) => Assert.IsType<JournalHarvestEditor>(field.Parent)
                            .Children.OfType<Popup>().Single(item => item.Name == "JournalHarvestTaskPopup");

                        static string[] VisibleMenuEntries(ContextMenu menu) => menu.Items.OfType<MenuItem>()
                            .Where(item => item.Visibility == Visibility.Visible).Select(item => (string)item.Header).ToArray();

                        static void InvokeTaskMenu(ContextMenu menu, string action)
                        {
                            var item = menu.Items.OfType<MenuItem>().Single(entry => Equals(entry.Header, action));
                            menu.IsOpen = false;
                            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                        }

                        async Task ChooseParent()
                        {
                            Window? FindDialog() => window.OwnedWindows.Cast<Window>()
                                .SingleOrDefault(owned => owned.Title == "选择父任务" && owned.IsVisible);
                            for (var attempt = 0; attempt < 200 && FindDialog() is null; attempt++) await Task.Delay(15);
                            var dialog = FindDialog();
                            Assert.NotNull(dialog);
                            try
                            {
                                var elements = Walk((DependencyObject)dialog.Content).ToArray();
                                var query = elements.OfType<TextBox>().Single(box => AutomationProperties.GetName(box) == "搜索父任务");
                                var add = elements.OfType<Button>().Single(button => Equals(button.Content, "保存父子关系"));
                                query.Text = movingTask;
                                Assert.False(add.IsEnabled);
                                query.Text = "复习 D2L";
                                Assert.True(add.IsEnabled);
                                SavePreview(dialog, "task-arrangement-parent-picker.png");
                                add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            }
                            finally { if (dialog.IsVisible) dialog.Close(); }
                        }

                        void AssertLibraryToolbar(bool narrow, string closedPreview, string openPreview)
                        {
                            window.UpdateLayout();
                            var heading = Walk(manager).OfType<Border>().Single(border => border.Name == "JournalLibraryHeading");
                            var createRow = Walk(manager).OfType<DockPanel>().Single(panel => panel.Name == "JournalLibraryCreateRow");
                            var add = Nav("新建任务");
                            var newName = Walk(createRow).OfType<TextBox>().Single();
                            var taskRow = Assert.IsType<Border>(Assert.IsType<DockPanel>(Nav("选择库任务 新日任务").Parent).Parent);
                            Assert.Contains(add, Walk(createRow));
                            Assert.DoesNotContain(add, Walk(heading));
                            Assert.Equal("保存新任务", add.Content);
                            var libraryDetails = Walk(manager).OfType<Border>().Single(border => border.Name == "JournalLibraryTaskDetails");
                            Assert.True(createRow.TranslatePoint(new Point(), manager).Y >=
                                libraryDetails.TranslatePoint(new Point(0, libraryDetails.ActualHeight), manager).Y);
                            AssertCreateRowAlignment();
                            var taskList = Walk(manager).OfType<StackPanel>().Single(panel => panel.Name == "JournalTaskManagerList");
                            var taskScroll = Walk(manager).OfType<ScrollViewer>().Single(viewer => viewer.Content == taskList);
                            taskScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Visible;
                            window.UpdateLayout();
                            AssertCreateRowAlignment();
                            taskScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                            window.UpdateLayout();
                            var filter = Nav("筛选");
                            var searchOrigin = search.TranslatePoint(new Point(), manager);
                            var filterOrigin = filter.TranslatePoint(new Point(), manager);
                            if (narrow) Assert.True(searchOrigin.Y + search.ActualHeight <= filterOrigin.Y);
                            else
                            {
                                Assert.InRange(Math.Abs(searchOrigin.Y - filterOrigin.Y), 0, 1);
                                Assert.True(searchOrigin.X + search.ActualWidth <= filterOrigin.X);
                            }
                            Assert.True(heading.TranslatePoint(new Point(0, heading.ActualHeight), manager).Y <= searchOrigin.Y);
                            var searchRow = Walk(manager).OfType<Grid>().Single(grid => grid.Name == "JournalLibrarySearchRow");
                            Assert.Empty(Walk(searchRow).OfType<DatePicker>());
                            SaveElementPreview(manager, closedPreview, window.Background);
                            Click("筛选");
                            window.UpdateLayout();
                            Assert.Equal(filterOrigin, filter.TranslatePoint(new Point(), manager));
                            var options = Walk(searchRow).OfType<Border>().Single(border => border.Name == "JournalLibraryDateFilter");
                            var optionsOrigin = options.TranslatePoint(new Point(), manager);
                            Assert.InRange(Math.Abs(optionsOrigin.Y - filterOrigin.Y), 0, 1);
                            Assert.True(optionsOrigin.X >= filterOrigin.X + filter.ActualWidth);
                            Assert.InRange(optionsOrigin.X + options.ActualWidth, 0, manager.ActualWidth);
                            SaveElementPreview(manager, openPreview, window.Background);
                            Click("筛选");
                            window.UpdateLayout();
                            Assert.Equal(filterOrigin, filter.TranslatePoint(new Point(), manager));

                            void AssertCreateRowAlignment()
                            {
                                Point field = newName.TranslatePoint(new Point(), manager);
                                Point row = taskRow.TranslatePoint(new Point(), manager);
                                Point button = add.TranslatePoint(new Point(), manager);
                                Assert.InRange(Math.Abs(field.X - row.X), 0, 1);
                                Assert.InRange(Math.Abs(button.X + add.ActualWidth - row.X - taskRow.ActualWidth), 0, 1);
                                Assert.InRange(Math.Abs(newName.ActualHeight - taskRow.ActualHeight), 0, 1);
                                Assert.InRange(Math.Abs(add.ActualHeight - taskRow.ActualHeight), 0, 1);
                                Assert.InRange(Math.Abs(field.Y - button.Y), 0, 1);
                                Assert.InRange(button.X - field.X - newName.ActualWidth, 4, 6);
                            }
                        }

                        async Task DeleteArrangedTask(string choice)
                        {
                            var respond = AnswerTaskDialog("永久删除归档任务", choice);
                            Click("删除库任务 阅读计划");
                            await respond;
                            await WaitFor(() => view.IsEnabled);
                        }

                        async Task AnswerTaskDialog(string title, string choice, string? input = null)
                        {
                            Window? FindDialog() => window.OwnedWindows.Cast<Window>().SingleOrDefault(owned => owned.Title == title && owned.IsVisible);
                            for (var attempt = 0; attempt < 200 && FindDialog() is null; attempt++) await Task.Delay(15);
                            var dialog = FindDialog();
                            Assert.NotNull(dialog);
                            try
                            {
                                var elements = Walk((DependencyObject)dialog.Content).ToArray();
                                if (title == "加入时间")
                                {
                                    var timeInputs = elements.OfType<TextBox>().ToArray();
                                    Assert.Equal(2, timeInputs.Length);
                                    Assert.All(timeInputs, field => Assert.Empty(field.Text));
                                    var insert = elements.OfType<Button>().Single(button => Equals(button.Content, "加入"));
                                    Assert.False(insert.IsEnabled);
                                    timeInputs[0].Text = "24";
                                    timeInputs[1].Text = "00";
                                    Assert.False(insert.IsEnabled);
                                    if (input is not null)
                                    {
                                        var parts = input.Split(':');
                                        timeInputs[0].Text = parts[0];
                                        timeInputs[1].Text = parts[1];
                                        Assert.True(insert.IsEnabled);
                                    }
                                }
                                else if (input is not null) elements.OfType<TextBox>().Single().Text = input;
                                if (title == "永久删除归档任务")
                                    Assert.Contains(elements.OfType<TextBlock>(), text => text.Text.Contains("保存了 1 次编排"));
                                if (choice == "删除任务") SavePreview(dialog, "delete-arranged-task.png");
                                elements.OfType<Button>().Single(button => Equals(button.Content, choice))
                                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                            }
                            finally { if (dialog.IsVisible) dialog.Close(); }
                        }

                        async Task CreateTaskInLibrary(string name, string? rejectName = null)
                        {
                            var field = Find<TextBox>().Single(box => AutomationProperties.GetName(box) == "新任务名称");
                            var create = Nav("新建任务");
                            Assert.False(create.IsEnabled);
                            if (rejectName is not null)
                            {
                                field.Text = rejectName;
                                Assert.False(create.IsEnabled);
                            }
                            field.Text = name;
                            Click("新建任务");
                            await WaitFor(() => Status() == "已添加任务" && field.Text.Length == 0);
                            var task = (await journal.ReadTaskLibraryAsync()).Tasks.Single(item => item.Name == name);
                            Assert.Empty(task.Description);
                        }

                        async Task AddSubtaskFromManager(string parent, string name, bool reuse = false)
                        {
                            const string dialogTitle = "添加子任务";
                            async Task Respond()
                            {
                                for (var i = 0; i < 200 && !window.OwnedWindows.Cast<Window>().Any(w => w.Title == dialogTitle); i++)
                                    await Task.Delay(15);
                                var dialog = window.OwnedWindows.Cast<Window>().Single(w => w.Title == dialogTitle);
                                try
                                {
                                    var fields = Walk((DependencyObject)dialog.Content).OfType<TextBox>().ToArray();
                                    var add = Walk((DependencyObject)dialog.Content).OfType<Button>()
                                        .Single(b => Equals(b.Content, "保存子任务"));
                                    Assert.False(add.IsEnabled);
                                    Assert.Empty(fields.Single(b => AutomationProperties.GetName(b) == "任务描述").Text);
                                    var title = fields.Single(b => AutomationProperties.GetName(b) == "任务名称");
                                    title.Text = name;
                                    if (reuse) SavePreview(dialog, "task-library-match.png");
                                    if (reuse)
                                        Walk((DependencyObject)dialog.Content).OfType<Button>().Single(b =>
                                            AutomationProperties.GetName(b) == "使用选中的已有任务").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                                    else add.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                                }
                                finally { if (dialog.IsVisible) dialog.Close(); }
                            }
                            var respond = Respond();
                            InvokeLibraryMenu(parent, "添加子任务");
                            await respond;
                            await WaitFor(() => Status() == "已添加子任务");
                        }

                        void InvokeLibraryMenu(string title, string action)
                        {
                            var row = Assert.IsType<Border>(Assert.IsType<DockPanel>(Nav("选择库任务 " + title).Parent).Parent);
                            InvokeTaskMenu(row.ContextMenu, action);
                        }

                        void AssertHomeLayout(bool stacked)
                        {
                            window.UpdateLayout();
                            var planProgress = Find<HomePlanPanel>().Single();
                            var settingsButton = Nav("设置");
                            var planTop = planProgress.TranslatePoint(new Point(), window).Y;
                            var planBottom = planProgress.TranslatePoint(new Point(0, planProgress.ActualHeight), window).Y;
                            var toolbarBottom = settingsButton.TranslatePoint(new Point(0, settingsButton.ActualHeight), window).Y;
                            var taskCardTop = homeTasks.TranslatePoint(new Point(), window).Y;
                            Assert.InRange(planTop - toolbarBottom, 9, 16);
                            Assert.InRange(taskCardTop - planBottom, 11, 18);
                            var leftWidth = homeTasks.ColumnDefinitions[0].ActualWidth;
                            var right = durability.TranslatePoint(new Point(), homeTasks).X;
                            Assert.InRange(right - leftWidth, 7, 9);
                            Assert.InRange(leftWidth / (leftWidth + durability.ActualWidth), .595, .605);
                            var (weekPosition, durabilityBottom) = (homeWeek.TranslatePoint(new Point(), homeTasks),
                                durability.TranslatePoint(new Point(0, durability.ActualHeight), homeTasks));
                            Assert.InRange(Math.Abs(weekPosition.X - durabilityBottom.X), 0, 1);
                            Assert.InRange(weekPosition.Y - durabilityBottom.Y, 7, 9);
                            Assert.Equal(durability.ActualWidth, homeWeek.ActualWidth);
                            var geometry = Assert.Single(VisualTreeHelper.GetDrawing(homeTasks).Children.OfType<GeometryDrawing>(),
                                drawing => drawing.Brush == UiTheme.JournalPanel).Geometry;
                            var seam = new Point((right + leftWidth) / 2, weekPosition.Y + 24);
                            Assert.True(geometry.FillContains(seam));
                            Assert.False(geometry.FillContains(new Point(seam.X, durabilityBottom.Y / 2)));
                            var harvestHeading = Walk(homeTasks).OfType<TextBlock>().Single(text => text.Text == "收获记录");
                            Assert.InRange(harvestHeading.TranslatePoint(new Point(), homeTasks).Y - weekPosition.Y, 0, 14);
                            var weekHeading = Walk(homeWeek).OfType<Border>().Single(border => border.Name == "HomeWeekTaskHeading");
                            Assert.Same(UiTheme.HomeWeekHeading, weekHeading.Background);
                            var title = Walk(durability).OfType<TextBlock>().Single(text => text.Text == "耐久度");
                            Assert.Equal(title.FontSize, Nav("今日任务").FontSize);
                            var heading = Walk(homeTasks).OfType<Border>().Single(border => border.Name == "HomeDailyTaskHeading");
                            Assert.All(Walk(heading).OfType<Button>().Where(button => button.Content is "←" or "→"),
                                arrow => Assert.True(arrow.TranslatePoint(new Point(), heading).X > heading.ActualWidth / 2));
                            var scoreHeading = Walk(homeTasks).OfType<TextBlock>().Single(text => text.Text == "每日状态评分");
                            Assert.StartsWith("综合分次日显示", Assert.IsType<string>(scoreHeading.ToolTip));
                            Assert.DoesNotContain(Walk(homeTasks).OfType<TextBlock>(), text =>
                                text.IsVisible && text.Text.StartsWith("综合分次日显示"));
                            Assert.Same(scoreHeading.Parent, Nav("昨日状态评分").Parent);
                            Assert.True(Nav("昨日状态评分").TranslatePoint(new Point(), homeTasks).Y >
                                scoreHeading.TranslatePoint(new Point(0, scoreHeading.ActualHeight), homeTasks).Y);
                            var figure = Walk(durability).OfType<BodyCompanionFigure>().Single();
                            Assert.Equal(stacked, figure.Stacked);
                            var placement = typeof(BodyCompanionFigure).GetMethod("FigurePlacement",
                                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                            var (scale, _, _) = ((double, double, double))placement.Invoke(figure, null)!;
                            Assert.InRange(scale, .73, 1);
                            var rings = Walk(durability).OfType<DurabilityRing>().ToArray();
                            Assert.Equal(12, rings.Length);
                            Assert.All(rings, ring =>
                            {
                                var origin = ring.TranslatePoint(new Point(), durability);
                                Assert.True(origin.X >= 0 && origin.X + ring.ActualWidth <= durability.ActualWidth);
                            });
                        }

                        async Task<DailyEntry> WaitForHomeReview(Func<DailyEntry, bool> saved)
                        {
                            for (var attempt = 0; attempt < 200; attempt++)
                            {
                                var day = await journal.ReadDayAsync(date);
                                if (saved(day)) return day;
                                await Task.Delay(15);
                            }
                            throw new TimeoutException("首页记录未自动保存。");
                        }

                        void ToggleHome(string name)
                        {
                            var check = Find<CheckBox>().Single(box => AutomationProperties.GetName(box) == name);
                            check.IsChecked = true;
                            check.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                        }

                        TextBlock PlacementCompletion(string name)
                        {
                            var checklist = Find<JournalChecklist>().Single();
                            Assert.Empty(Walk(checklist).OfType<CheckBox>());
                            return Walk(checklist).OfType<TextBlock>().Single(text =>
                                text.Name == "JournalPlacementCompletion" && AutomationProperties.GetName(text) == name);
                        }

                        void OpenProgress() => Find<Expander>().Single(expander => Equals(expander.Header, "完成进度")).IsExpanded = true;

                        Rect JournalCardBounds()
                        {
                            window.UpdateLayout();
                            var editor = Find<Grid>().Single(grid => grid.Name == "JournalPlanEditor");
                            var card = Find<Border>().Single(border => border.Name == "JournalTaskCard");
                            return new Rect(card.TranslatePoint(new Point(), editor), card.RenderSize);
                        }

                        void AssertJournalOverlayLayout()
                        {
                            var cardBounds = JournalCardBounds();
                            var editor = Find<Grid>().Single(grid => grid.Name == "JournalPlanEditor");
                            var calendar = Find<ContentControl>().Single(control => control.Name == "JournalMonthCalendar");
                            var moon = Nav("收起日历");
                            var moonBounds = new Rect(moon.TranslatePoint(new Point(), editor), moon.RenderSize);
                            var calendarBounds = new Rect(calendar.TranslatePoint(new Point(), editor), calendar.RenderSize);
                            Assert.True(cardBounds.Contains(moonBounds));
                            Assert.InRange(Math.Abs(calendarBounds.Right - moonBounds.Right), 0, 1);
                            Assert.InRange(Math.Abs(calendarBounds.Top - moonBounds.Bottom), 0, 1);
                            Assert.InRange(calendarBounds.Width, 240, 265);
                            var overlap = Rect.Intersect(calendarBounds, cardBounds);
                            Assert.False(overlap.IsEmpty);
                            var hit = editor.InputHitTest(new Point(overlap.Left + 24, overlap.Top + 16));
                            Assert.True(hit is DependencyObject visual && calendar.IsAncestorOf(visual));
                        }

                        void AssertJournalHeaderAndFooter(string title, string oldTitle)
                        {
                            window.UpdateLayout();
                            var card = Find<Border>().Single(border => border.Name == "JournalTaskCard");
                            var heading = Assert.Single(Find<TextBlock>(), text => text.Text == title);
                            Assert.Contains(heading, Walk(card));
                            Assert.True(heading.FontSize > 15);
                            Assert.DoesNotContain(Walk(card).OfType<TextBlock>(), text => text.Text == oldTitle);
                            var moon = Find<Button>().Single(button => button.Content is PixelMoonView);
                            var moonBounds = new Rect(moon.TranslatePoint(new Point(), card), moon.RenderSize);
                            var headingCenter = heading.TranslatePoint(new Point(heading.ActualWidth, heading.ActualHeight / 2), card);
                            Assert.True(new Rect(card.RenderSize).Contains(moonBounds));
                            Assert.InRange(Math.Abs(headingCenter.Y - moonBounds.Top - moonBounds.Height / 2), 0, 1);
                            Assert.True(headingCenter.X < moonBounds.Left);

                            var save = Nav("保存任务");
                            var settingsSave = IconButtons.Create("保存设置");
                            Assert.Same(settingsSave.Background, save.Background);
                            Assert.Equal(settingsSave.Width, save.Width);
                            Assert.Equal(settingsSave.Height, save.Height);
                            var saveRow = Assert.IsType<StackPanel>(save.Parent);
                            var pageTitle = Assert.IsType<TextBlock>(saveRow.Children[0]);
                            Assert.Equal("任务", pageTitle.Text);
                            Assert.Same(save, saveRow.Children[2]);
                            var exportRow = Assert.IsType<WrapPanel>(Nav("导出 JSON").Parent);
                            Assert.Same(exportRow, Nav("导入 JSON").Parent);
                            Assert.Same(exportRow, Nav("下载填写模板").Parent);
                            var dashboard = Find<JournalDashboard>().Single();
                            Assert.DoesNotContain(save, Walk(dashboard));
                            var transfer = Assert.IsType<Border>(dashboard.Children[^1]);
                            Assert.Equal("JournalTransferCard", transfer.Name);
                            SaveElementPreview(transfer, "journal-task-data-transfer.png", UiTheme.Surface);
                        }

                        void AssertTaskDetailsLayout(string title)
                        {
                            window.UpdateLayout();
                            var checklist = Find<JournalChecklist>().Single();
                            var heading = Walk(checklist).OfType<Border>().Single(border => border.Name == "JournalTaskHeading");
                            var list = Walk(checklist).OfType<StackPanel>().Single(panel => panel.Name == "JournalTaskList");
                            var detail = Walk(checklist).OfType<Border>().Single(border => border.Name == "JournalTaskDetails");
                            var firstTask = list.Children.OfType<Border>().First();
                            var firstTaskTop = firstTask.TranslatePoint(new Point(), checklist).Y;
                            var detailOrigin = detail.TranslatePoint(new Point(), checklist);
                            Assert.Same(UiTheme.JournalHeading, heading.Background);
                            Assert.InRange(Math.Abs(heading.TranslatePoint(new Point(heading.ActualWidth, 0), checklist).X -
                                detailOrigin.X - detail.ActualWidth), 0, 1);
                            Assert.True(heading.TranslatePoint(new Point(0, heading.ActualHeight), checklist).Y < firstTaskTop);
                            Assert.True(list.TranslatePoint(new Point(list.ActualWidth, 0), checklist).X < detailOrigin.X);
                            Assert.InRange(Math.Abs(detailOrigin.Y - firstTaskTop), 0, 1);
                            Assert.Same(UiTheme.JournalPanel, detail.Background);
                            Assert.Same(UiTheme.JournalDetailLine, detail.BorderBrush);
                            var titlePreview = Walk(detail).OfType<TextBlock>().Single(text => text.Name == "JournalTaskTitlePreview");
                            Assert.Same(UiTheme.JournalText, titlePreview.Foreground);
                            var titleBand = Walk(detail).OfType<Border>().Single(border => border.Name == "JournalTaskTitleBand");
                            var accent = Walk(titleBand).OfType<Border>().Single(border => border.Name == "JournalTaskDetailAccent");
                            Assert.Same(UiTheme.JournalAccent, accent.Background);
                            var detailsPath = Assert.IsType<StackPanel>(titleBand.Child).Children.OfType<TextBlock>().Single();
                            var notePreview = Walk(detail).OfType<TextBlock>().Single(text => text.Name == "JournalTaskNotePreview");
                            Assert.Equal(title, titlePreview.Text);
                            AssertTaskPath(title, detailsPath.Text);
                            Assert.Equal(detailsPath.Text.Length > 0, detailsPath.IsVisible);
                            var preview = Assert.IsType<StackPanel>(Assert.IsType<Button>(notePreview.Parent).Parent);
                            Assert.IsType<Border>(preview.Children[1]);
                            Assert.Empty(Walk(detail).OfType<TextBox>());
                            Assert.DoesNotContain(Walk(list).OfType<TextBox>(), box => AutomationProperties.GetName(box).StartsWith("任务描述"));
                        }

                        void AssertDailyReviewColumns()
                        {
                            window.UpdateLayout();
                            var card = Find<Border>().Single(border => border.Name == "JournalTaskCard");
                            var notes = Walk(card).OfType<HarvestTextBox>().Single(box => AutomationProperties.GetName(box) == "收获记录");
                            var score = Walk(card).OfType<TextBlock>().Single(text => text.Text == "每日状态评分");
                            var notesTitle = Walk(card).OfType<TextBlock>().Single(text => text.Text == "收获记录");
                            var scorePosition = score.TranslatePoint(new Point(), card);
                            Assert.True(notes.TranslatePoint(new Point(notes.ActualWidth, 0), card).X < scorePosition.X);
                            Assert.InRange(Math.Abs(notesTitle.TranslatePoint(new Point(), card).Y - scorePosition.Y), 0, 1);
                        }

                        async Task AssertRatingGuide(ComboBox rating)
                        {
                            Assert.False(rating.IsEditable);
                            Assert.Equal(new[] { "未评", "1 分", "2 分", "3 分", "4 分", "5 分" }, rating.Items.Cast<string>());
                            var row = Assert.IsType<StackPanel>(rating.Parent);
                            var help = row.Children.OfType<Button>().Single();
                            Assert.Equal("?", help.Content);
                            var circle = Assert.IsType<Border>(help.Template.FindName("Circle", help));
                            Assert.Equal(13, circle.CornerRadius.TopLeft);
                            Assert.True(help.TranslatePoint(new Point(), row).X >= rating.ActualWidth);
                            var popup = row.Children.OfType<Popup>().Single();
                            Assert.Same(help, popup.PlacementTarget);
                            Assert.Equal(PlacementMode.Bottom, popup.Placement);
                            Assert.False(popup.IsOpen);
                            help.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = Mouse.MouseEnterEvent });
                            await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                            Assert.True(popup.IsOpen);
                            var card = Assert.IsType<Border>(popup.Child);
                            var criteria = Assert.IsType<StackPanel>(card.Child).Children.OfType<TextBlock>().ToArray();
                            Assert.Equal(5, criteria.Length);
                            Assert.Equal("1 分 · 状态差，没工作好也没休息好", criteria[0].Text);
                            Assert.Equal("3 分 · 琐事缠身／工作尽力但没进展（合格）", criteria[2].Text);
                            Assert.Same(UiTheme.JournalAccent, criteria[2].Foreground);
                            SaveElementPreview(card, "self-rating-guide.png", window.Background);
                            help.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(help), 0, Key.Escape)
                                { RoutedEvent = Keyboard.PreviewKeyDownEvent });
                            Assert.False(popup.IsOpen);
                        }

                        void AssertTaskPath(string title, string path)
                        {
                            var button = Nav("任务详情 " + title);
                            var line = Assert.IsType<TextBlock>(button.Content);
                            var expected = path.Length == 0 ? title : title + " ‹ " + string.Join(" ‹ ", path.Split(" | ").Reverse());
                            Assert.Equal(expected, string.Concat(line.Inlines.OfType<Run>().Select(run => run.Text)));
                            Assert.Equal(expected, Assert.IsType<TextBlock>(button.ToolTip).Text);
                            Assert.Equal(expected, AutomationProperties.GetHelpText(button));
                            Assert.Equal(TextWrapping.NoWrap, line.TextWrapping);
                            Assert.Equal(TextTrimming.CharacterEllipsis, line.TextTrimming);
                        }

                        void AssertParentReference(string heading)
                        {
                            window.UpdateLayout();
                            var card = Find<Border>().Single(border => border.Name == "JournalTaskCard");
                            var checklist = Walk(card).OfType<JournalChecklist>().Single();
                            var addRow = Walk(checklist).OfType<DockPanel>().Single(panel => panel.Name == "JournalTaskAddRow");
                            var details = Walk(checklist).OfType<Border>().SingleOrDefault(border => border.Name == "JournalTaskDetails");
                            var reference = Walk(checklist).OfType<Border>().Single(border => border.Name == "JournalParentTasks");
                            var surface = Walk(checklist).OfType<System.Windows.Shapes.Polygon>().Single(polygon => polygon.Name == "JournalTaskSurface");
                            Assert.Equal(12, surface.Points.Count);
                            Assert.Same(UiTheme.JournalArrangement, surface.Fill);
                            Assert.Null(surface.Stroke);
                            Assert.Same(UiTheme.JournalReference, reference.Background);
                            var referenceHeading = Walk(reference).OfType<Border>().Single(border => border.Name == "JournalParentHeading");
                            var arrangementHeading = Walk(checklist).OfType<Border>().Single(border => border.Name == "JournalTaskHeading");
                            Assert.Same(UiTheme.JournalReferenceHeading, referenceHeading.Background);
                            Assert.InRange(Math.Abs(referenceHeading.ActualHeight - arrangementHeading.ActualHeight), 0, 1);
                            Assert.Contains(Walk(referenceHeading).OfType<TextBlock>(), text => text.Text == heading);
                            var addButton = Walk(addRow).OfType<Button>().Single(button => AutomationProperties.GetName(button) == "添加任务");
                            Assert.Same(UiTheme.JournalTask, addButton.Background);
                            var referenceOrigin = reference.TranslatePoint(new Point(), card);
                            var referenceBounds = reference.TransformToVisual(surface).TransformBounds(new Rect(reference.RenderSize));
                            Assert.Equal(IntersectionDetail.Empty,
                                surface.RenderedGeometry.FillContainsWithDetail(new RectangleGeometry(referenceBounds)));
                            Assert.True(surface.RenderedGeometry.FillContains(
                                addButton.TranslatePoint(new Point(addButton.ActualWidth / 2, addButton.ActualHeight / 2), surface)));
                            Assert.InRange(Math.Abs(referenceOrigin.Y - addButton.TranslatePoint(new Point(), card).Y), 0, 1);
                            if (details is { IsVisible: true })
                                Assert.True(referenceOrigin.Y > details.TranslatePoint(new Point(0, details.ActualHeight), card).Y);
                        }

                        ContentControl AssertReviewLayout(string title)
                        {
                            window.UpdateLayout();
                            var card = Find<Border>().Single(border => border.Name == "JournalTaskCard");
                            var contents = Walk(card).ToArray();
                            var notes = contents.OfType<HarvestTextBox>().Single(box => AutomationProperties.GetName(box) == "收获记录");
                            var tracking = contents.OfType<ContentControl>().Single(control => control.Name == "JournalChildTasks");
                            var reviewTitle = contents.OfType<TextBlock>().Single(text => text.Text == "收获记录");
                            var trackingTitle = contents.OfType<TextBlock>().Single(text => text.Text == title);
                            var checklist = contents.OfType<JournalChecklist>().Single();
                            var notesPosition = notes.TranslatePoint(new Point(), card);
                            var trackingPosition = tracking.TranslatePoint(new Point(), card);
                            Assert.True(notesPosition.X + notes.ActualWidth <= trackingPosition.X);
                            Assert.InRange(Math.Abs(reviewTitle.TranslatePoint(new Point(), card).Y - trackingTitle.TranslatePoint(new Point(), card).Y), 0, 1);
                            Assert.True(checklist.TranslatePoint(new Point(0, checklist.ActualHeight), card).Y < notesPosition.Y);
                            foreach (var entry in Walk(tracking).OfType<Expander>())
                            {
                                var row = Assert.IsType<Grid>(entry.Parent);
                                var toggle = Assert.IsType<ToggleButton>(entry.Template.FindName("HeaderSite", entry));
                                var open = row.Children.OfType<Button>().Single();
                                Assert.True(toggle.TranslatePoint(new Point(toggle.ActualWidth, 0), row).X <= open.TranslatePoint(new Point(), row).X);
                            }
                            return tracking;
                        }
                    }
                    catch (Exception error) { finished.TrySetException(error); }
                    finally
                    {
                        if (window is not null) { window.AllowClose = true; window.Close(); }
                        dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                    }
                });
                Dispatcher.Run();
            }) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            await finished.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(thread.Join(TimeSpan.FromSeconds(3)));
        }
        finally
        {
            // Home refreshes on its own connection. A read already dispatched may finish after the WPF window closes.
            for (int attempt = 0; ; attempt++)
            {
                try { directory.Delete(recursive: true); break; }
                catch (IOException) when (attempt < 19) { await Task.Delay(50); }
            }
        }
    }

    [Fact]
    public async Task StartupAndFloatingSettingsWaitForExplicitSave()
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.BeginInvoke(async () =>
            {
                var suffix = Guid.NewGuid().ToString("N");
                var registryPath = $@"Software\SandUp.StartupTests.{suffix}";
                var executable = Path.Combine(Path.GetTempPath(), $"SandUp Test {suffix}.exe");
                var preferences = Path.ChangeExtension(executable, ".json");
                MainWindow? window = null;
                try
                {
                    File.WriteAllText(executable, "");
                    using (var key = Registry.CurrentUser.CreateSubKey(registryPath))
                        key.SetValue("AnotherApp", "unrelated");

                    var registration = new StartupRegistration(executable, registryPath);
                    var app = new AppStub();
                    const string hiddenPreference = "{\"Enabled\":false}";
                    File.WriteAllText(preferences, hiddenPreference);
                    using var presenter = new FloatingClockPresenter(app, dispatcher, preferences, () => { });
                    window = new MainWindow(app, new HistoryStub(), new ExportStub(), presenter);
                    window.AddStartupSetting(registration);
                    window.Show();
                    Assert.False(registration.IsRegistered());
                    Walk((DependencyObject)window.Content).OfType<Button>()
                        .Single(button => button.IsVisible && AutomationProperties.GetName(button) == "设置")
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    var toggle = Walk((DependencyObject)window.Content).OfType<CheckBox>()
                        .Single(option => option.IsVisible && Equals(option.Content, "开机自启动"));
                    Assert.False(toggle.IsChecked);
                    toggle.IsChecked = true;
                    Assert.False(registration.IsRegistered());
                    toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.False(registration.IsRegistered());
                    Assert.Empty(app.Commands);
                    var floating = Walk((DependencyObject)window.Content).OfType<CheckBox>()
                        .Single(option => option.IsVisible && Equals(option.Content, "显示悬浮沙漏"));
                    floating.IsChecked = true;
                    floating.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.False(presenter.Enabled);
                    Assert.Equal(hiddenPreference, File.ReadAllText(preferences));
                    var save = Walk((DependencyObject)window.Content).OfType<Button>()
                        .Single(button => button.IsVisible && AutomationProperties.GetName(button) == "保存设置");
                    save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    for (var attempt = 0; attempt < 100 && !save.IsEnabled; attempt++) await Task.Delay(15);
                    Assert.True(presenter.Enabled);
                    Assert.Contains("\"Enabled\":true", File.ReadAllText(preferences));
                    using (var key = Registry.CurrentUser.OpenSubKey(registryPath))
                    {
                        Assert.Equal($"\"{executable}\" --startup", key!.GetValue("SandUp"));
                        Assert.Equal(RegistryValueKind.String, key.GetValueKind("SandUp"));
                    }
                    toggle.IsChecked = false;
                    toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.True(registration.IsRegistered());
                    save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.False(registration.IsRegistered());
                    using (var key = Registry.CurrentUser.OpenSubKey(registryPath))
                        Assert.Equal("unrelated", key!.GetValue("AnotherApp"));
                    finished.TrySetResult();
                }
                catch (Exception ex) { finished.TrySetException(ex); }
                finally
                {
                    if (window is not null) { window.AllowClose = true; window.Close(); }
                    Registry.CurrentUser.DeleteSubKeyTree(registryPath, throwOnMissingSubKey: false);
                    File.Delete(executable);
                    File.Delete(preferences);
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task MidnightDiscardsLateOldDayAndLoadsNewDay()
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.BeginInvoke(async () =>
            {
                MainWindow? window = null;
                try
                {
                    var now = new DateTime(2026, 11, 19, 23, 59, 59);
                    var oldDate = DateOnly.FromDateTime(now);
                    var history = new HistoryStub();
                    var delayed = new TaskCompletionSource<DaySummary>(TaskCreationOptions.RunContinuationsAsynchronously);
                    bool block = false;
                    history.DayOverride = date =>
                    {
                        var levels = date == oldDate ? new ReminderLevels(20, 20, 20, 20, 20, 20) : ReminderLevels.Full;
                        var past = date == oldDate ? new ReminderLevels(60, 60, 60, 60, 60, 60) : new ReminderLevels(52, 52, 52, 52, 52, 52);
                        var day = history.MakeDay(date) with { Reminder = new(levels, true) { History = past, HistoryDays = 1 } };
                        return block && date == oldDate ? delayed.Task : Task.FromResult(day);
                    };
                    window = new MainWindow(new AppStub(), history, new ExportStub(), localClock: () => now);
                    window.Show();
                    await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    var bars = Walk((DependencyObject)window.Content).OfType<ProgressBar>().ToArray();
                    Assert.Equal(20, bars[0].Value);
                    Assert.Equal(60, bars[1].Value);
                    block = true;
                    var refresh = (Task)typeof(MainWindow).GetMethod("RefreshHomeSummaryAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(window, null)!;
                    now = now.AddSeconds(1);
                    var check = (Task)typeof(MainWindow).GetMethod("CheckDateAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(window, null)!;
                    await check;
                    Assert.False(bars[0].IsVisible);
                    delayed.SetResult(history.MakeDay(oldDate) with { Reminder = new(new(20, 20, 20, 20, 20, 20), true) { History = new(60, 60, 60, 60, 60, 60), HistoryDays = 1 } });
                    await refresh;
                    await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.All(bars.Where((_, i) => i % 2 == 0), b => Assert.Equal(100, b.Value));
                    Assert.All(bars.Where((_, i) => i % 2 == 1), b => Assert.Equal(52, b.Value));
                    finished.SetResult();
                }
                catch (Exception e) { finished.SetException(e); }
                finally { if (window is not null) { window.AllowClose = true; window.Close(); } dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task NavigationSeparatesControlsAndPreservesSettingsInput()
    {
        var finished=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread=new Thread(()=>
        {
            var dispatcher=Dispatcher.CurrentDispatcher;
            dispatcher.BeginInvoke(async()=>
            {
                MainWindow? window=null;
                try
                {
                    var app=new AppStub();var history=new HistoryStub();
                    window=new MainWindow(app,history,new ExportStub());window.Show();
                    await dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);
                    var root=(DependencyObject)window.Content;
                    T[] Visible<T>() where T:DependencyObject=>Walk(root).OfType<T>().ToArray();
                    async Task Click(string label)
                    {
                        Visible<Button>().Single(b=>AutomationProperties.GetName(b)==label).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);
                    }
                    Assert.Equal(new[]{"设置","记录","开始工作","重置计划进度"},Visible<Button>().Select(AutomationProperties.GetName));
                    Assert.Equal("SandUp · 沙立", window.Title);
                    var wordmark = Visible<TextBlock>().Single(text => text.Text == "SandUp");
                    Assert.Equal(40, wordmark.FontSize);
                    var settings = Visible<Button>().Single(button => AutomationProperties.GetName(button) == "设置");
                    var wordmarkCenter = wordmark.TranslatePoint(new Point(wordmark.ActualWidth, wordmark.ActualHeight / 2), window);
                    var settingsCenter = settings.TranslatePoint(new Point(0, settings.ActualHeight / 2), window);
                    Assert.True(wordmarkCenter.X < settingsCenter.X);
                    Assert.InRange(Math.Abs(wordmarkCenter.Y - settingsCenter.Y), 0, 1);
                    var reset = Visible<Button>().Single(b => AutomationProperties.GetName(b) == "重置计划进度");
                    Assert.Equal("重置进度", reset.Content);
                    Assert.False(reset.IsEnabled);
                    Assert.All(Visible<Button>().Where(b => b != reset), b =>
                    {
                        Assert.IsNotType<string>(b.Content);
                        Assert.Equal(AutomationProperties.GetName(b), b.ToolTip);
                    });
                    AssertAppFont(Visible<TextBlock>().Single(t => t.Name == "HomeTimer").FontFamily, FontWeights.Normal);
                    AssertAppFont(window.FontFamily, FontWeights.Bold);
                    Assert.Same(UiTheme.Canvas, window.Background);
                    Assert.Empty(Visible<TextBox>());
                    Assert.Equal("1 小时 20 分", Visible<TextBlock>().Single(t => t.Name == "HomeWorkTotal").Text);
                    Assert.Equal("15 分", Visible<TextBlock>().Single(t => t.Name == "HomeRestTotal").Text);
                    Assert.InRange(window.Width, 639, 641);
                    Assert.InRange(window.Height, 689, 691);
                    void AssertInlineStart()
                    {
                        var timer = Visible<TextBlock>().Single(text => text.Name == "HomeTimer");
                        var start = Visible<Button>().Single(button => AutomationProperties.GetName(button) == "开始工作");
                        var progress = Visible<HomePlanPanel>().Single();
                        var timerEnd = timer.TranslatePoint(new Point(timer.ActualWidth, timer.ActualHeight / 2), window);
                        var startCenter = start.TranslatePoint(new Point(0, start.ActualHeight / 2), window);
                        var progressCenter = progress.TranslatePoint(new Point(0, progress.ActualHeight / 2), window);
                        Assert.True(timerEnd.X < startCenter.X);
                        Assert.True(startCenter.X + start.ActualWidth < progressCenter.X);
                        Assert.InRange(Math.Abs(timerEnd.Y - startCenter.Y), 0, 1);
                        Assert.InRange(Math.Abs(progressCenter.Y - startCenter.Y), 0, 1);
                        Assert.DoesNotContain(Visible<TextBlock>(), text => text.Text == "准备好后，开始一轮");
                        var work = Visible<TextBlock>().Single(text => text.Name == "HomeWorkTotal");
                        var rest = Visible<TextBlock>().Single(text => text.Name == "HomeRestTotal");
                        Point Center(FrameworkElement element) => element.TranslatePoint(
                            new Point(element.ActualWidth / 2, element.ActualHeight / 2), progress);
                        Assert.InRange(Math.Abs(Center(work).Y - Center(rest).Y), 0, 1);
                        Assert.InRange(Math.Abs(Center(work).Y - Center(reset).Y), 0, 1);
                        Assert.True(Center(work).X < Center(rest).X && Center(rest).X < Center(reset).X);
                        Assert.True(Center(Visible<UniformGrid>().Single(panel => panel.Name == "PlanProgressBlocks")).Y < Center(work).Y);
                    }
                    AssertInlineStart();
                    Assert.DoesNotContain(Visible<TextBlock>(), t => t.Text.Contains("上一轮"));
                    Assert.DoesNotContain(Visible<TextBlock>(), t => t.Text.Contains("循环 · 第"));
                    var initialPlan = app.ReadSnapshot().PlanProgress!;
                    var homeBlocks = Visible<UniformGrid>().Single(g => g.Name == "PlanProgressBlocks");
                    var planTop = homeBlocks.TranslatePoint(new Point(), window).Y;
                    app.SetPersistence(PersistenceStatus.Saving);
                    await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.DoesNotContain(Visible<TextBlock>(), t => t.Text.Contains("正在保存计时记录"));
                    Assert.Equal(planTop, homeBlocks.TranslatePoint(new Point(), window).Y);
                    app.SetPersistence(PersistenceStatus.PendingRetry, "暂时无法写入");
                    await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.Contains(Visible<TextBlock>(), t => t.Text.Contains("暂时无法写入"));
                    Assert.Contains(Visible<Button>(), b => AutomationProperties.GetName(b) == "重试保存");
                    app.SetPersistence(PersistenceStatus.Saved);
                    await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.Equal(planTop, homeBlocks.TranslatePoint(new Point(), window).Y);
                    Assert.Collection(homeBlocks.Children.OfType<Border>(),
                        tile => Assert.Same(UiTheme.Work, tile.Background), tile => Assert.Same(UiTheme.Rest, tile.Background));
                    var sample = new PlanProgress([
                        new(SliceKind.Work, 1_200_000), new(SliceKind.Rest, 20_000), new(SliceKind.Work, 1_200_000), new(SliceKind.Rest, 600_000)
                    ], 2, true);
                    app.SetProgress(sample);
                    await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.Collection(homeBlocks.Children.OfType<Border>(), tile => Assert.Same(UiTheme.Blue, tile.Background),
                        tile => Assert.Same(UiTheme.Green, tile.Background), tile => Assert.Same(UiTheme.Blue, tile.BorderBrush),
                        tile => Assert.Same(UiTheme.Rest, tile.Background));
                    SavePreview(window, "home-plan-progress.png");
                    Assert.True(reset.IsEnabled);
                    await Click("重置计划进度");
                    Assert.Single(app.Commands.OfType<ResetPlanProgress>());
                    Assert.False(reset.IsEnabled);
                    app.SetProgress(initialPlan);
                    await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.Equal(64, Visible<TextBlock>().Single(t => t.Text == "25:00").FontSize);
                    window.Width = 440;
                    await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    AssertInlineStart();
                    window.Width = 640;
                    await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    var parts = new[] { "眼睛", "肩颈", "腰背", "腹部", "臀腿", "肛门" };
                    var bars = Visible<ProgressBar>();
                    Assert.Equal(12, bars.Length);
                    Assert.Equal(new double[] { 75, 50, 65, 70, 25, 80 }, bars.Where((_, index) => index % 2 == 0).Select(b => b.Value));
                    Assert.Equal(new double[] { 60, 61, 62, 63, 64, 65 }, bars.Where((_, index) => index % 2 == 1).Select(b => b.Value));
                    Assert.All(bars, b => { Assert.Equal(0, b.Minimum); Assert.Equal(100, b.Maximum); });
                    Assert.Equal(parts.SelectMany(p => new[] { p + "今日耐久度", p + "历史耐久度" }), bars.Select(AutomationProperties.GetName));
                    Assert.Contains(Visible<TextBlock>(), t => t.Text == "历史" && t.ToolTip is string tip && tip.Contains("3 个有记录日的实际结余逐日加权计算"));
                    var durability = Visible<Border>().Single(b => b.Name == "HomeDurability");
                    var durabilityLabels = Walk(durability).OfType<TextBlock>().Select(text => text.Text).ToArray();
                    Assert.Contains("耐久度", durabilityLabels);
                    Assert.DoesNotContain("身体耐久度", durabilityLabels);
                    Assert.DoesNotContain(durabilityLabels, label => label.Contains("仅用于休息提醒"));
                    var triggers = Visible<Border>().Where(b => parts.Any(part => AutomationProperties.GetName(b) == part + "休息建议")).ToArray();
                    Assert.Equal(6, triggers.Length);
                    var diagram = Visible<FrameworkElement>().Single(element => AutomationProperties.GetName(element) == "身体部位示意");
                    const System.Reflection.BindingFlags diagramFields = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
                    var eyes = Assert.IsType<ScaleTransform>(diagram.GetType().GetField("eyeBlink", diagramFields)!.GetValue(diagram));
                    var blinkTimer = Assert.IsType<DispatcherTimer>(diagram.GetType().GetField("blinkTimer", diagramFields)!.GetValue(diagram));
                    var leftWave = Assert.IsType<RotateTransform>(diagram.GetType().GetField("leftWave", diagramFields)!.GetValue(diagram));
                    var rightWave = Assert.IsType<RotateTransform>(diagram.GetType().GetField("rightWave", diagramFields)!.GetValue(diagram));
                    var figurePlacement = diagram.GetType().GetMethod("FigurePlacement", diagramFields)!;
                    var updateHover = diagram.GetType().GetMethod("UpdateHover", diagramFields)!;
                    Point FigurePoint(double x, double y)
                    {
                        var (scale, left, top) = ((double, double, double))figurePlacement.Invoke(diagram, null)!;
                        return new(left + x * scale, top + y * scale);
                    }
                    void AssertCompanionHitRegions()
                    {
                        Assert.Same(diagram, diagram.InputHitTest(FigurePoint(45, 27)));
                        Assert.Same(diagram, diagram.InputHitTest(FigurePoint(6, 90)));
                        Assert.Same(diagram, diagram.InputHitTest(FigurePoint(84, 90)));
                        Assert.Null(diagram.InputHitTest(FigurePoint(45, 90)));
                    }
                    void HoverCompanion(double x, double y) => updateHover.Invoke(diagram, [FigurePoint(x, y)]);
                    Assert.Equal(SystemParameters.ClientAreaAnimation, blinkTimer.IsEnabled);
                    Assert.True(diagram.TranslatePoint(new Point(diagram.ActualWidth, 0), durability).X <= triggers[0].TranslatePoint(new Point(), durability).X);
                    Assert.All(bars, b => Assert.InRange(b.ActualWidth, 1, 95));
                    var homeScroll = (ScrollViewer)window.Content;
                    Assert.Equal(0, homeScroll.ScrollableHeight);
                    var regularHeight = window.Height;
                    window.Width = window.MinWidth; window.Height = window.MinHeight;
                    window.UpdateLayout();
                    AssertInlineStart();
                    var narrowTitleEdge = wordmark.TranslatePoint(new Point(wordmark.ActualWidth, 0), window).X;
                    Assert.Equal(wordmarkCenter.X, narrowTitleEdge, precision: 2);
                    Assert.True(narrowTitleEdge < settings.TranslatePoint(new Point(), window).X);
                    SavePreview(window, "home-compact-narrow.png");
                    Assert.Equal(0, homeScroll.ScrollableHeight);
                    Assert.Equal(0, homeScroll.ScrollableWidth);
                    window.Width = 650; window.Height = regularHeight;
                    window.UpdateLayout();
                    AssertCompanionHitRegions();
                    SaveElementPreview(durability, "home-durability.png");
                    Popup OpenCard() => Assert.IsType<Popup>(durability.Tag);
                    string[] risks = ["干眼", "肩颈痛", "腰痛", "2型糖尿病", "臀部", "痔"];
                    string[] actions = ["眨眼", "转头", "起身", "走动", "走动", "走动"];
                    void MouseEvent(UIElement element, RoutedEvent routedEvent) => element.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, 0) { RoutedEvent = routedEvent });
                    for (int i = 0; i < triggers.Length; i++)
                    {
                        var trigger = triggers[i];
                        Assert.True(trigger.Focusable);
                        Assert.Equal(parts[i] + "休息建议", AutomationProperties.GetName(trigger));
                        MouseEvent(trigger, Mouse.MouseEnterEvent);
                        var card = OpenCard();
                        Assert.True(card.IsOpen);
                        Assert.Same(trigger, card.PlacementTarget);
                        AssertAppFont(Walk(card.Child).OfType<TextBlock>().First().FontFamily, FontWeights.Normal);
                        var texts = Walk(card.Child).OfType<TextBlock>().Select(t => t.Text).ToArray();
                        Assert.Collection(texts,
                            text => Assert.Equal(parts[i], text),
                            text => Assert.Equal("休息方式", text),
                            text => Assert.Contains(actions[i], text),
                            text => Assert.Equal("久坐伏案", text),
                            text => Assert.Contains(risks[i], text),
                            text => Assert.Equal("依据", text),
                            text => Assert.False(string.IsNullOrWhiteSpace(text)));
                        if (i == 4) SaveElementPreview((FrameworkElement)card.Child, "home-guide-legs.png");
                        MouseEvent(trigger, Mouse.MouseLeaveEvent);
                        MouseEvent((UIElement)card.Child, Mouse.MouseEnterEvent);
                        await Task.Delay(300);
                        Assert.True(card.IsOpen);
                        MouseEvent((UIElement)card.Child, Mouse.MouseLeaveEvent);
                    }
                    triggers[0].Focus();
                    var firstCard = OpenCard();
                    Assert.True(firstCard.IsOpen);
                    MouseEvent(triggers[1], Mouse.MouseEnterEvent);
                    Assert.False(firstCard.IsOpen);
                    var popup = OpenCard();
                    Assert.Same(triggers[1], popup.PlacementTarget);
                    Assert.Contains(Walk(popup.Child).OfType<TextBlock>(), text => text.Text == "肩颈");
                    var escape = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(triggers[0])!, 0, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
                    triggers[0].RaiseEvent(escape);
                    Assert.False(popup.IsOpen); Assert.False(escape.Handled);
                    triggers[1].Focus();
                    popup = OpenCard();
                    Assert.True(popup.IsOpen);
                    Visible<Button>().Single(b => AutomationProperties.GetName(b) == "设置").Focus();
                    await Task.Delay(300);
                    Assert.False(popup.IsOpen);
                    Assert.Equal(new double[] { 75, 50, 65, 70, 25, 80 }, bars.Where((_, index) => index % 2 == 0).Select(b => b.Value));
                    window.Width = 440; window.UpdateLayout();
                    Assert.All(bars, b => Assert.True(b.ActualWidth > 0));
                    AssertCompanionHitRegions();
                    SaveElementPreview(durability, "home-durability-narrow.png");
                    window.Width = 650;
                    var showDays = durability.GetType().GetMethod("ShowDays")!;
                    showDays.Invoke(durability, [DateOnly.FromDateTime(DateTime.Today), Array.Empty<DaySummary>()]);
                    Assert.Equal(bars, Visible<ProgressBar>());
                    Assert.All(bars.Where((_, index) => index % 2 == 1), b => { Assert.Equal(0, b.Value); Assert.Equal("无历史记录", AutomationProperties.GetHelpText(b)); });
                    Assert.Equal(6, Visible<TextBlock>().Count(t => t.Text == "—"));
                    showDays.Invoke(durability, [DateOnly.FromDateTime(DateTime.Today), new[] { await history.GetDayAsync(DateOnly.FromDateTime(DateTime.Today)) }]);
                    Assert.Empty(history.Ranges);
                    Assert.Empty(Visible<DatePicker>());
                    Assert.DoesNotContain(Visible<TextBlock>(), t => t.Text.Contains("回来接着做什么"));
                    ((ScrollViewer)window.Content).ScrollToTop();
                    SavePreview(window,"home-page.png");
                    if (SystemParameters.ClientAreaAnimation)
                    {
                        await WaitForMotion(() => eyes.ScaleY < .25, TimeSpan.FromSeconds(7));
                        SaveElementPreview(durability, "companion-eyes-closed.png");
                        await WaitForMotion(() => eyes.ScaleY == 1, TimeSpan.FromSeconds(1));
                        SaveElementPreview(durability, "companion-eyes-open.png");

                        HoverCompanion(45, 27);
                        await WaitForMotion(() => eyes.ScaleY < .5, TimeSpan.FromSeconds(1));
                        HoverCompanion(6, 90);
                        await WaitForMotion(() => leftWave.Angle > 74, TimeSpan.FromSeconds(1));
                        Assert.Equal(0, rightWave.Angle);
                        SaveElementPreview(durability, "companion-left-wave.png");
                        await WaitForMotion(() => leftWave.Angle == 0, TimeSpan.FromSeconds(2));
                        HoverCompanion(84, 90);
                        await WaitForMotion(() => rightWave.Angle > 74, TimeSpan.FromSeconds(1));
                        Assert.Equal(0, leftWave.Angle);
                        SaveElementPreview(durability, "companion-right-wave.png");
                    }
                    else
                    {
                        HoverCompanion(45, 27);
                        HoverCompanion(6, 90);
                        Assert.False(eyes.HasAnimatedProperties);
                        Assert.False(leftWave.HasAnimatedProperties);
                    }
                    static async Task WaitForMotion(Func<bool> expected, TimeSpan timeout)
                    {
                        var elapsed = Stopwatch.StartNew();
                        while (!expected() && elapsed.Elapsed < timeout) await Task.Delay(12);
                        Assert.True(expected(), "The companion did not reach the expected animation pose.");
                    }
                    window.Activate();
                    await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    MouseEvent(triggers[0], Mouse.MouseEnterEvent);
                    popup = OpenCard();
                    Assert.True(popup.IsOpen);
                    await Click("设置");
                    Assert.False(popup.IsOpen);
                    Assert.False(blinkTimer.IsEnabled);
                    Assert.False(eyes.HasAnimatedProperties);
                    Assert.False(leftWave.HasAnimatedProperties);
                    Assert.False(rightWave.HasAnimatedProperties);
                    Assert.Empty(Visible<DatePicker>());
                    Assert.Equal(8, Visible<TextBox>().Count(box => !AutomationProperties.GetName(box).EndsWith("耐久度恢复值") &&
                        !AutomationProperties.GetName(box).EndsWith("的活动名称")));
                    Assert.DoesNotContain(Visible<TextBlock>(), text => text.Text is "循环计划" or "默认时长");
                    Assert.DoesNotContain(Visible<CheckBox>(), box => Equals(box.Content, "使用多层循环"));
                    Assert.All(parts, part => Assert.Contains(Visible<TextBox>(), box => AutomationProperties.GetName(box) == part + "每小时扣分"));
                    Assert.Contains(Visible<Button>(), button => AutomationProperties.GetName(button) == "恢复默认扣分");
                    var work = Visible<TextBox>().Single(box => AutomationProperties.GetName(box) == "工作时长");
                    AssertAppFont(work.FontFamily, FontWeights.Normal);
                    var rest = Visible<TextBox>().Single(box => AutomationProperties.GetName(box) == "休息时长");
                    Assert.Equal("25", work.Text); Assert.Equal("5", rest.Text);
                    var activity = Visible<ComboBox>().Single(box => AutomationProperties.GetName(box) == "休息方式");
                    activity.ApplyTemplate();
                    var activityPopup = Assert.IsType<Popup>(activity.Template.FindName("PART_Popup", activity));
                    activity.IsDropDownOpen = true;
                    Assert.True(activityPopup.IsOpen);
                    activity.IsDropDownOpen = false;
                    activity.SelectedValue = "look_away";
                    Assert.Contains(Visible<TextBlock>(), text => text.Text.Contains("休息 5 分钟 · 远眺"));
                    activity.SelectedValue = "walk";
                    SavePreview(window,"settings-default-modules.png");
                    work.Text="35";
                    var eyeRate = Visible<TextBox>().Single(box => AutomationProperties.GetName(box) == "眼睛每小时扣分");
                    eyeRate.Text = "41";
                    await Click("保存设置");
                    Assert.Empty(app.Commands.OfType<UpdateSettings>());
                    Assert.Contains(Visible<TextBlock>(), t => t.Text.Contains("眼睛每小时扣分须为"));
                    await Click("恢复默认扣分");
                    Assert.Equal("12", eyeRate.Text);
                    Assert.Equal("35", work.Text);
                    eyeRate.Text = "17.5";
                    var walkSettings = Visible<Expander>().Single(expander => Equals(expander.Header, "起身走动"));
                    walkSettings.IsExpanded = true;
                    await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    var walkInputs = Walk((DependencyObject)walkSettings.Content).OfType<TextBox>().ToArray();
                    Assert.DoesNotContain(Visible<TextBox>(), box => AutomationProperties.GetName(box).EndsWith("的活动名称"));
                    walkInputs.Single(box => AutomationProperties.GetName(box) == "腰背耐久度恢复值").Text = "9";
                    await Click("添加活动");
                    var customSettings = Visible<Expander>().Single(expander => Equals(expander.Header, "新活动"));
                    Assert.True(customSettings.IsExpanded);
                    await Click("保存设置");
                    Assert.Empty(app.Commands.OfType<UpdateSettings>());
                    var customInputs = Walk((DependencyObject)customSettings.Content).OfType<TextBox>().ToArray();
                    customInputs.Single(box => AutomationProperties.GetName(box) == "新活动的活动名称").Text = "站姿伸展";
                    customInputs.Single(box => AutomationProperties.GetName(box) == "肩颈耐久度恢复值").Text = "8";
                    Assert.Equal("站姿伸展", customSettings.Header);
                    var fromCheckIn = new CustomRestActivity(Guid.NewGuid(), new("伸展小腿", new(0, 0, 0, 0, 6, 0)));
                    app.SetActivitySavedFromCheckIn(fromCheckIn);
                    await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    Assert.Contains(Visible<Expander>(), expander => Equals(expander.Header, fromCheckIn.Option.Name));
                    Assert.Equal("35", work.Text);
                    Assert.Equal("未保存", Visible<TextBlock>().Single(text => text.Name == "SettingsSaveStatus").Text);
                    SaveElementPreview(Visible<RestActivitySettingsEditor>().Single(), "activity-settings.png", window.Background);
                    SavePreview(window,"settings-page.png");
                    await ChooseLeave(window, "保存并离开", () => Click("记录"));
                    Assert.Single(Visible<DatePicker>());Assert.Empty(Visible<TextBox>());
                    Assert.Contains(Visible<Button>(),b=>AutomationProperties.GetName(b)=="导出全部记录");
                    Assert.Contains(Visible<Button>(),b=>AutomationProperties.GetName(b)=="清空已结束记录");
                    Assert.Contains(Visible<Button>(),b=>AutomationProperties.GetName(b)=="补填或修改活动");
                    Assert.Contains(Visible<TextBlock>(), t => t.Text == "刷新统计");
                    Assert.Contains(Visible<TextBlock>(), t => t.Text == "导出记录");
                    Assert.Contains(Visible<TextBlock>(), t => t.Text == "清空记录");
                    Assert.Contains(Visible<TextBlock>(), t => t.Text.EndsWith("看向远处、拉伸手臂"));
                    Assert.Contains(Visible<TextBlock>(), t => t.Text.EndsWith("未活动"));
                    var earlierRound = DateOnly.FromDateTime(DateTime.Today).AddDays(-1);
                    Assert.Contains(Visible<TextBlock>(), t => t.Text.StartsWith($"{earlierRound:M/d} ") && t.Text.EndsWith("计时完成"));
                    Assert.DoesNotContain(Visible<TextBlock>(), t => t.Text.EndsWith("跨日"));
                    Assert.Equal("备忘录  ·  回来核对数据\n补齐表格", Assert.Single(Visible<TextBlock>(),
                        text => text.Text.StartsWith("备忘录")).Text);
                    SaveElementPreview(Visible<StackPanel>().Single(panel => panel.Name == "SessionRows"), "records-memo.png", window.Background);
                    SaveElementPreview(Visible<WrapPanel>().Single(panel => panel.Name == "ManagementActions"), "record-actions.png", window.Background);
                    Assert.Single(history.Ranges);
                    Assert.Contains(Visible<TextBlock>(),t=>t.Text=="工作 1 小时 20 分   ·   休息 15 分");
                    string Metric(string name) => Visible<TextBlock>().Single(text => text.Name == name).Text;
                    string ActivityCount(string activity) => Visible<DockPanel>().Where(panel => panel.Children.OfType<TextBlock>().Any(text => text.Text == activity))
                        .Single().Children.OfType<TextBlock>().First().Text;
                    var today = DateOnly.FromDateTime(DateTime.Today);
                    Assert.Equal($"今日概览 · {today:yyyy/MM/dd}", Metric("OverviewDate"));
                    Assert.Equal("1 小时 20 分", Metric("WorkTotal"));
                    Assert.Equal("15 分", Metric("RestTotal"));
                    Assert.Equal("3 轮", Metric("CompletedTotal"));
                    Assert.Equal("18 分 45 秒", Metric("WorkAverage"));
                    Assert.Equal("5 分", Metric("RestAverage"));
                    Assert.Contains("眼睛 75", Metric("DayReminder"));
                    Assert.Equal("每轮平均工作 18 分 45 秒   ·   平均休息 5 分", Metric("DayAverages"));
                    Assert.Equal("2 次", ActivityCount("起身走动"));
                    Assert.Equal("1 次", ActivityCount("看向远处"));
                    Assert.Equal("1 次", ActivityCount("放松肩手"));
                    Assert.Equal("0 次", ActivityCount("其他活动"));
                    RadioButton[] DayColumns() => Visible<RadioButton>().Where(b=>b.ToolTip is string tip && tip.Contains("· 工作")).ToArray();
                    Assert.Equal(7,DayColumns().Length);
                    SavePreview(window,"records-page.png");
                    var datePicker = Visible<DatePicker>().Single();
                    datePicker.IsDropDownOpen = true;
                    await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    var datePopup = Assert.IsType<Popup>(datePicker.Template.FindName("PART_Popup", datePicker));
                    Assert.True(datePopup.IsOpen);
                    var calendar = Assert.IsType<Calendar>(datePopup.Child);
                    SaveElementPreview(calendar, "records-calendar.png");
                    var calendarItem = Assert.IsType<CalendarItem>(calendar.Template.FindName("PART_CalendarItem", calendar));
                    var monthView = Assert.IsType<Grid>(calendarItem.Template.FindName("PART_MonthView", calendarItem));
                    Assert.Equal(42, monthView.Children.OfType<CalendarDayButton>().Count());
                    var header = Assert.IsType<Button>(calendarItem.Template.FindName("PART_HeaderButton", calendarItem));
                    header.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal(CalendarMode.Year, calendar.DisplayMode);
                    calendar.DisplayMode = CalendarMode.Month;
                    datePicker.IsDropDownOpen = false;
                    DayColumns()[5].IsChecked=true;
                    await dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);
                    Assert.Equal(today.AddDays(-1),history.Queries.Last().Range.From);
                    Assert.True(history.Queries.Last().IncludeRelatedDates);
                    Assert.Contains(Visible<TextBlock>(), t => t.Text.StartsWith($"{earlierRound:M/d} ") && t.Text.EndsWith("计时完成"));
                    Assert.DoesNotContain(Visible<TextBlock>(), t => t.Text.EndsWith("跨日"));
                    Assert.Single(history.Ranges);
                    Assert.Equal($"单日概览 · {today.AddDays(-1):yyyy/MM/dd}", Metric("OverviewDate"));
                    Assert.Equal("1 小时 12 分", Metric("WorkTotal"));
                    Assert.Equal("12 分", Metric("RestTotal"));
                    Assert.Contains("眼睛 60", Metric("DayReminder"));
                    Assert.Equal("2 轮", Metric("CompletedTotal"));
                    Assert.Equal("36 分", Metric("WorkAverage"));
                    Assert.Equal("6 分", Metric("RestAverage"));
                    Assert.Equal("每轮平均工作 36 分   ·   平均休息 6 分", Metric("DayAverages"));
                    Assert.Equal("1 次", ActivityCount("其他活动"));
                    Assert.Equal("0 次", ActivityCount("看向远处"));
                    Visible<RadioButton>().Single(b=>AutomationProperties.GetName(b)=="最近 30 天").IsChecked=true;
                    await dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);
                    Assert.Equal(30,DayColumns().Length);
                    Assert.Equal(today.AddDays(-29),history.Ranges.Last().From);
                    Assert.Equal(today.AddDays(-1),history.Queries.Last().Range.From);
                    Assert.True(history.Queries.Last().IncludeRelatedDates);
                    Assert.Equal("1 小时 12 分", Metric("WorkTotal"));
                    Assert.Equal("36 分", Metric("WorkAverage"));
                    Assert.Equal($"{today.AddDays(-29):M/d} — {today:M/d}", Metric("TrendPeriod"));
                    window.Width=440;SavePreview(window,"records-30-days-narrow.png");window.Width=650;
                    Visible<DatePicker>().Single().SelectedDate=today.AddDays(-60).ToDateTime(TimeOnly.MinValue);
                    await dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);
                    Assert.Equal(today.AddDays(-60),history.Ranges.Last().To);
                    Assert.Equal(today.AddDays(-60),history.Queries.Last().Range.From);
                    Assert.Contains(Visible<TextBlock>(),t=>t.Text=="这段时间还没有工作或休息计时。");
                    Assert.Equal($"单日概览 · {today.AddDays(-60):yyyy/MM/dd}", Metric("OverviewDate"));
                    Assert.Equal("0 分", Metric("WorkTotal"));
                    Assert.Equal("0 分", Metric("RestTotal"));
                    Assert.Equal("0 轮", Metric("CompletedTotal"));
                    Assert.Equal("—", Metric("WorkAverage"));
                    Assert.Equal("—", Metric("RestAverage"));
                    Assert.Equal("0 次", ActivityCount("起身走动"));
                    Assert.Equal("0 次", ActivityCount("其他活动"));
                    SavePreview(window,"records-empty.png");
                    await Click("设置");Assert.Equal("35",work.Text);
                    Assert.True(CyclePlan.Compose([new CycleWork(2100), new CycleRest(300, "walk")], true).SameAs(Assert.Single(app.Commands.OfType<UpdateSettings>()).CyclePlan));
                    Assert.Equal(17.5, Assert.Single(app.Commands.OfType<UpdateSettings>()).Rates!.Eyes);
                    Assert.Equal(new RestActivityOption("起身走动", new(0, 0, 9, 3, 12, 4)),
                        Assert.Single(app.Commands.OfType<UpdateSettings>()).RestActivities!.Walk);
                    var activityCommand = Assert.Single(app.Commands.OfType<UpdateSettings>());
                    var savedCustom = Assert.Single(activityCommand.RestActivities!.CustomActivities, item => item.Option.Name == "站姿伸展");
                    Assert.Contains(fromCheckIn, activityCommand.RestActivities.CustomActivities);
                    Assert.Contains(fromCheckIn.Id, activityCommand.KnownCustomActivityIds!);
                    Assert.NotEqual(Guid.Empty, savedCustom.Id);
                    Assert.Equal(new RestActivityOption("站姿伸展", new(0, 8, 0, 0, 0, 0)), savedCustom.Option);
                    Assert.Contains(Visible<TextBlock>(),t=>t.Text.Contains("设置已保存"));
                    await Click("添加活动");
                    Assert.Equal("未保存", Metric("SettingsSaveStatus"));
                    var extra = Visible<Expander>().Single(expander => Equals(expander.Header, "新活动"));
                    Walk((DependencyObject)extra.Content).OfType<Button>().Single(button => Equals(button.Content, "移除活动"))
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.DoesNotContain(Visible<Expander>(), expander => Equals(expander.Header, "新活动"));
                    Assert.Equal("已保存", Metric("SettingsSaveStatus"));
                    // Validate and save from the same editable module list.
                    work.Text = "invalid";
                    await Click("保存设置");
                    Assert.Single(app.Commands.OfType<UpdateSettings>());
                    work.Text = "35";
                    Visible<Button>().Single(b => Equals(b.Content, "+ 休息")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.True(Visible<CheckBox>().Single(box => Equals(box.Content, "合并连续模块")).IsChecked);
                    await dispatcher.InvokeAsync(()=>{},DispatcherPriority.ApplicationIdle);
                    Assert.Contains(Visible<TextBlock>(), t => t.Text == "休息 10 分钟 · 走动");
                    Visible<Button>().Single(b => Equals(b.Content, "保存为组合")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Single(app.Commands.OfType<UpdateSettings>());
                    Assert.Contains(Visible<TextBlock>(), t => t.Text.Contains("已加入组合1"));
                    window.Height = 1100; window.UpdateLayout();
                    SavePreview(window,"settings-save-as-combination.png");
                    await Click("保存设置");
                    var cycleCommand = app.Commands.OfType<UpdateSettings>().Last();
                    Assert.True(CyclePlan.Compose([new CycleWork(2100), new CycleRest(300, "walk"), new CycleRest(300, "walk")], true).SameAs(cycleCommand.CyclePlan));
                    var arrangement = Assert.IsType<CycleArrangement>(cycleCommand.Arrangement);
                    Assert.Equal(arrangement.Blocks.ToArray(), Assert.Single(arrangement.Combinations).Blocks.ToArray());
                    Assert.DoesNotContain(Visible<TextBlock>(), t => t.Text.Contains("已加入组合1"));
                    Assert.Equal(25, cycleCommand.WorkMinutes); Assert.Equal(5, cycleCommand.RestMinutes);
                    Assert.Contains(Visible<TextBlock>(), t => t.Text.Contains("新计划从下一轮生效"));
                    await Click("记录"); await Click("设置");
                    Assert.Contains(Visible<TextBlock>(), t => t.Text == "休息 10 分钟 · 走动");
                    window.Height = 760;
                    await Click("返回");Assert.Empty(Visible<TextBox>());
                    Assert.Equal(new[]{"设置","记录","开始工作","重置计划进度"},Visible<Button>().Select(AutomationProperties.GetName));
                    Assert.Empty(app.Commands.OfType<PauseSession>());
                    finished.TrySetResult();
                }
                catch(Exception ex){finished.TrySetException(ex);}
                finally{if(window is not null){window.AllowClose=true;window.Close();}dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);}
            });
            Dispatcher.Run();
        }){IsBackground=true};
        thread.SetApartmentState(ApartmentState.STA);thread.Start();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    [Fact]
    public async Task SettingsWarnOnDirtyNavigationAndClosingAndDiscardRestoresSavedValues()
    {
        var finished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.BeginInvoke(async () =>
            {
                MainWindow? window = null;
                try
                {
                    var app = new AppStub();
                    window = new MainWindow(app, new HistoryStub(), new ExportStub());
                    window.Show();
                    await Click("设置");
                    Assert.Equal("已保存", Badge());
                    var activity = Items<ComboBox>().Single(c => AutomationProperties.GetName(c) == "休息方式");
                    activity.SelectedValue = "look_away";
                    Assert.Equal("未保存", Badge());
                    activity.SelectedValue = "walk";
                    Assert.Equal("已保存", Badge());
                    Items<Button>().Single(button => Equals(button.Content, "新建组合")).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal("未保存", Badge());
                    Items<Button>().Single(button => AutomationProperties.GetName(button) == "从组合库删除").RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal("已保存", Badge());

                    var merge = Items<CheckBox>().Single(c => Equals(c.Content, "合并连续模块"));
                    merge.IsChecked = false;
                    var work = Items<TextBox>().Single(box => AutomationProperties.GetName(box) == "工作时长");
                    work.Text = "19";
                    Assert.Equal("未保存", Badge());
                    SavePreview(window, "settings-unsaved.png");
                    await ChooseLeave(window, "继续编辑", () => Click("返回"));
                    Assert.Equal("19", work.Text);
                    Assert.Equal("未保存", Badge());
                    await ChooseLeave(window, "继续编辑", Close);
                    Assert.True(window.IsVisible);
                    await ChooseLeave(window, null, Close);
                    Assert.True(window.IsVisible);
                    await ChooseLeave(window, "放弃修改", Close);
                    Assert.False(window.IsVisible);
                    Assert.Empty(app.Commands.OfType<UpdateSettings>());

                    window.Show();
                    Assert.Equal("已保存", Badge());
                    Assert.Equal("25", Items<TextBox>().Single(box => AutomationProperties.GetName(box) == "工作时长").Text);
                    Assert.True(merge.IsChecked);
                    var eyes = Items<TextBox>().Single(box => AutomationProperties.GetName(box) == "眼睛每小时扣分");
                    eyes.Text = "41";
                    await ChooseLeave(window, "保存并离开", () => Click("记录"));
                    Assert.Equal("未保存", Badge());
                    Assert.Contains(Items<TextBlock>(), t => t.Text.Contains("眼睛每小时扣分须为"));

                    eyes.Text = "18";
                    app.RejectSettings = true;
                    await ChooseLeave(window, "保存并离开", () => Click("记录"));
                    Assert.Equal("未保存", Badge());
                    Assert.Equal("18", eyes.Text);
                    Assert.Contains(Items<TextBlock>(), t => t.Text.Contains("设置未保存"));
                    app.RejectSettings = false;
                    await ChooseLeave(window, "保存并离开", () => Click("记录"));
                    Assert.DoesNotContain(Items<TextBlock>(), t => t.Name == "SettingsSaveStatus");
                    await Click("设置");
                    Assert.Equal("已保存", Badge());
                    Assert.Equal(18, app.ReadSnapshot().DefaultSettings.ReminderRates.Eyes);
                    await Close();
                    Assert.False(window.IsVisible);
                    finished.SetResult();

                    T[] Items<T>() where T : DependencyObject => Walk((DependencyObject)window.Content).OfType<T>().ToArray();
                    string Badge() => Items<TextBlock>().Single(item => item.Name == "SettingsSaveStatus").Text;
                    async Task Click(string label)
                    {
                        Items<Button>().Single(b => AutomationProperties.GetName(b) == label).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    }
                    async Task Close()
                    {
                        window.Close();
                        await dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                    }
                }
                catch (Exception e) { finished.SetException(e); }
                finally { if (window is not null) { window.AllowClose = true; window.Close(); } dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await finished.Task.WaitAsync(TimeSpan.FromSeconds(20));
    }

    private static async Task ChooseLeave(Window window, string? choice, Func<Task> leave, string subject = "设置")
    {
        var respond = window.Dispatcher.InvokeAsync(() =>
        {
            var dialog = window.OwnedWindows.Cast<Window>().SingleOrDefault(item => item.IsVisible && item.Title == $"未保存的{subject}");
            try
            {
                Assert.NotNull(dialog);
                SavePreview(dialog, subject == "设置" ? "settings-leave-confirmation.png" : "plan-leave-confirmation.png");
                if (choice is null) dialog.Close();
                else Walk((DependencyObject)dialog.Content).OfType<Button>().Single(button => Equals(button.Content, choice))
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            finally { if (dialog?.IsVisible == true) dialog.Close(); }
        }, DispatcherPriority.Background);
        await leave();
        await respond.Task;
    }

    private static IEnumerable<DependencyObject> Walk(DependencyObject node)
    {
        if(node is UIElement element&&element.Visibility!=Visibility.Visible)yield break;
        yield return node;
        foreach(var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>())
            foreach(var descendant in Walk(child))yield return descendant;
    }
    internal static void AssertAppFont(FontFamily family, FontWeight weight)
    {
        var typeface = new Typeface(family, FontStyles.Normal, weight, FontStretches.Normal);
        Assert.True(typeface.TryGetGlyphTypeface(out var glyphs), $"Could not resolve {family.Source}");
        Assert.Contains("/SandUp;component/Assets/Fonts/", glyphs.FontUri.OriginalString, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(weight, glyphs.Weight);
        Assert.All("计划休息25:00", character => Assert.True(glyphs.CharacterToGlyphMap.ContainsKey(character)));
    }

    private static void SavePreview(Window window,string filename)
    {
        var directory=Environment.GetEnvironmentVariable("SANDUP_TEST_PREVIEWS");
        if(string.IsNullOrEmpty(directory))return;
        Directory.CreateDirectory(directory);window.UpdateLayout();
        var bitmap=new RenderTargetBitmap((int)window.ActualWidth,(int)window.ActualHeight,96,96,PixelFormats.Pbgra32);bitmap.Render(window);
        var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file=File.Create(Path.Combine(directory,filename));encoder.Save(file);
    }
    internal static void SaveElementPreview(FrameworkElement element, string filename, Brush? background = null)
    {
        var directory = Environment.GetEnvironmentVariable("SANDUP_TEST_PREVIEWS");
        if (string.IsNullOrEmpty(directory)) return;
        Directory.CreateDirectory(directory); element.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth), (int)Math.Ceiling(element.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        var drawing = new DrawingVisual();
        using (var dc = drawing.RenderOpen())
        {
            var bounds = new Rect(element.RenderSize);
            if (background is not null) dc.DrawRectangle(background, null, bounds);
            dc.DrawRectangle(new VisualBrush(element), null, bounds);
        }
        bitmap.Render(drawing);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var file = File.Create(Path.Combine(directory, filename)); encoder.Save(file);
    }
    private sealed class AppStub:IWorkClockApplication
    {
        private Action<AppSnapshot>? observer;
        public List<WorkClockCommand> Commands=[];
        public bool RejectSettings { get; set; }
        private AppSnapshot snapshot=new(1,new(SessionPhase.Idle,1500000,0,0,new HashSet<SessionAction>()),null,null,"",
            new(1500000,300000,30000,new long[]{180000,300000},1),new BuiltinActivityCatalog().List(),new(PersistenceStatus.Saved,null,null),null,new HashSet<CommandType>{CommandType.StartSession})
        { PlanProgress = new PlanProgress([new(SliceKind.Work, 1_500_000), new(SliceKind.Rest, 300_000)], 0, false) };
        public Task<AppSnapshot> InitializeAsync()=>Task.FromResult(snapshot);
        public AppSnapshot ReadSnapshot()=>snapshot;
        public void SetProgress(PlanProgress value)
        {
            var allowed = snapshot.AllowedCommands.ToHashSet();
            if (value.CompletedCount > 0) allowed.Add(CommandType.ResetPlanProgress);
            else allowed.Remove(CommandType.ResetPlanProgress);
            snapshot = snapshot with { PlanProgress = value, AllowedCommands = allowed };
            observer?.Invoke(snapshot);
        }
        public void SetPersistence(PersistenceStatus status, string? failureReason = null)
        {
            var revision = status == PersistenceStatus.Saving ? snapshot.ViewRevision : snapshot.ViewRevision + 1;
            snapshot = snapshot with { Persistence = new(status, null, failureReason), ViewRevision = revision };
            observer?.Invoke(snapshot);
        }
        public void SetActivitySavedFromCheckIn(CustomRestActivity activity)
        {
            var restActivities = snapshot.DefaultSettings.RestActivities ?? RestActivitySettings.Default;
            snapshot = snapshot with
            {
                DefaultSettings = snapshot.DefaultSettings with
                {
                    RestActivities = restActivities with { CustomActivities = [.. restActivities.CustomActivities, activity] }
                },
                ViewRevision = snapshot.ViewRevision + 1
            };
            observer?.Invoke(snapshot);
        }
        public Task<CommandResult> HandleAsync(CommandEnvelope envelope)
        {
            Commands.Add(envelope.Command);
            if (envelope.Command is ResetPlanProgress && snapshot.PlanProgress is { } progress)
                SetProgress(progress with { CompletedCount = 0, HasCurrent = false });
            if (envelope.Command is UpdateSettings settings)
            {
                if (RejectSettings) return Task.FromResult(new CommandResult(CommandDisposition.Rejected, ErrorCode.StorageUnavailable, snapshot, snapshot.Persistence, null));
                var saved = snapshot.DefaultSettings with { CyclePlan = settings.CyclePlan, Arrangement = settings.Arrangement,
                    ReminderRates = settings.Rates ?? snapshot.DefaultSettings.ReminderRates, RestActivities = settings.RestActivities };
                snapshot = snapshot with { DefaultSettings = saved, ViewRevision = snapshot.ViewRevision + 1 };
            }
            return Task.FromResult(new CommandResult(CommandDisposition.Accepted,null,snapshot,snapshot.Persistence,null));
        }
        public IDisposable SubscribeSnapshots(Action<AppSnapshot> observer)
        {
            this.observer = observer;
            return new Subscription(() => this.observer = null);
        }
        public void PostSystemEvent(SystemSignal signal){}
        public Task<CommandResult> RetryPendingSaveAsync()=>throw new NotSupportedException();
        public Task<ShutdownReport> ShutdownAsync(TimeSpan deadline)=>Task.FromResult(new ShutdownReport(true,true,null));
    }
    private sealed class HistoryStub:IHistoryService
    {
        public List<DateRange> Ranges { get; } = [];
        public List<SessionQuery> Queries { get; } = [];
        public Func<DateOnly, Task<DaySummary>>? DayOverride { get; set; }
        public DaySummary MakeDay(DateOnly date) => Day(date);
        public Task<DaySummary> GetDayAsync(DateOnly date)=>DayOverride?.Invoke(date) ?? Task.FromResult(Day(date));
        public Task<IReadOnlyList<DaySummary>> GetDaysAsync(DateRange range)
        {
            Ranges.Add(range);
            return Task.FromResult<IReadOnlyList<DaySummary>>(Enumerable.Range(0, range.To.DayNumber-range.From.DayNumber+1)
                .Select(index=>Day(range.From.AddDays(index))).ToArray());
        }
        private static DaySummary Day(DateOnly date)
        {
            int ago = DateOnly.FromDateTime(DateTime.Today).DayNumber - date.DayNumber;
            int[] work = [80,72,109,0,44,92,64];
            int[] rest = [15,12,17,0,8,16,11];
            int[] completed = [3,2,4,0,1,3,2];
            var activityCounts = new Dictionary<string,int>();
            if (ago == 0) { activityCounts["walk"] = 2; activityCounts["look_away"] = 1; activityCounts["relax_shoulders_hands"] = 1; }
            if (ago == 1) { activityCounts["walk"] = 1; activityCounts["other"] = 1; }
            return ago is >= 0 and < 7
                ? new(date,work[ago]*60000L,rest[ago]*60000L,completed[ago],ago==0?1:0,0,0,
                    new((ago==0 ? 75 : work[ago])*60000L,completed[ago]+(ago==0 ? 1 : 0)),
                    new(rest[ago]*60000L,completed[ago]),activityCounts,DateTimeOffset.UtcNow) { Reminder = new(new(ago == 0 ? 75 : 60, 50, 65, 70, 25, 80), ago != 3) { History = new(60, 61, 62, 63, 64, 65), HistoryDays = 3 } }
                : new(date,0,0,0,0,0,0,default,default,activityCounts,DateTimeOffset.UtcNow);
        }
        public Task<SessionPage> GetSessionsAsync(SessionQuery query)
        {
            Queries.Add(query);
            var date = query.Range.From;
            var now = date.ToDateTime(new TimeOnly(14,25),DateTimeKind.Local);
            SessionRecord MakeRecord(int minutes, CheckInStatus status, string memo = "") =>
                new(Guid.NewGuid(),now.AddMinutes(-minutes-5),now,"UTC",date,"UTC",date,minutes*60000L,300000,20000,false,0,0,minutes*60000L,300000,SessionOutcome.Completed,EndReason.RestTargetReached,status,memo,now);
            IReadOnlyList<SessionRecord> items = Day(date).WorkMs > 0
                ? [MakeRecord(25, CheckInStatus.Reported, "回来核对数据\n补齐表格"), MakeRecord(30, CheckInStatus.Unrecorded)]
                : [];
            var today = DateOnly.FromDateTime(DateTime.Today);
            if (query.IncludeRelatedDates && (date == today || date == today.AddDays(-1)))
            {
                var start = today.AddDays(-1);
                var crossDay = MakeRecord(10, CheckInStatus.Unrecorded) with
                {
                    StartedLocalDate = start, EndedLocalDate = today,
                    StartedAtUtc = start.ToDateTime(new TimeOnly(23, 55), DateTimeKind.Local),
                    EndedAtUtc = today.ToDateTime(new TimeOnly(0, 10), DateTimeKind.Local)
                };
                items = [.. items, crossDay];
            }
            return Task.FromResult(new SessionPage(items, null, now)
            {
                Activities = items.Count == 0 ? [] :
                [
                    new(items[0].SessionId, "look_away", now),
                    new(items[0].SessionId, "other", now) { DisplayName = "拉伸手臂", Recovery = new(0, 7, 0, 0, 0, 0) }
                ]
            });
        }
        public Task<IReadOnlyList<ActivityReport>> GetActivitiesAsync(Guid sessionId)=>Task.FromResult<IReadOnlyList<ActivityReport>>([]);
    }
    private sealed class ExportStub:IHistoryExporter
    {
        public Task<ExportReport> ExportAsync(ExportRequest request,CancellationToken cancellation)=>throw new NotSupportedException();
    }
}
