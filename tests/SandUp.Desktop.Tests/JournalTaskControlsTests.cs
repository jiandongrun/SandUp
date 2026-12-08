using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SandUp.Application;
using SandUp.Desktop;
using SandUp.Domain;
using SandUp.Infrastructure;

namespace SandUp.Desktop.Tests;

[Collection("Desktop windows")]
public sealed class JournalTaskControlsTests
{
    [Fact]
    public Task FivePointSelfRatingReadsLegacyScoresAndKeepsUnchangedValues() => RunStaAsync(() =>
    {
        var day = DailyEntry.Empty(new DateOnly(2026, 12, 7)) with { SelfFulfillment = 81 };
        var review = new JournalDailyReview(day);
        var rating = Descendants(review).OfType<ComboBox>().Single(box => AccessibleName(box) == "自我充实度");
        Assert.Equal("4 分", rating.SelectedItem);
        Assert.False(review.HasChanges(day));
        Assert.Equal(81, review.ReadSelfFulfillment(day.SelfFulfillment));
        rating.SelectedIndex = 3;
        Assert.Equal(60, review.ReadSelfFulfillment(day.SelfFulfillment));
        Assert.True(review.HasChanges(day));
        rating.SelectedIndex = 0;
        Assert.Null(review.ReadSelfFulfillment(day.SelfFulfillment));
        Assert.Equal(1, JournalDailyReview.ToRating(0));
        Assert.Equal(5, JournalDailyReview.ToRating(100));
        return Task.CompletedTask;
    });

    [Fact]
    public Task InlineHarvestEnterReturnsFromTaskToOverallNotes() => RunStaAsync(async () =>
    {
        var editor = new HarvestTextBox("收获记录", task => "@" + task.TaskName + "：");
        var window = new Window { Content = editor, Width = 320, Height = 220 };
        UiTheme.Apply(window);
        UiTheme.ApplyJournalColors(window);
        window.Show();
        try
        {
            editor.Focus();
            await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            editor.Text = "总结@早起已有文字";
            var task = new TaskHarvest(Guid.NewGuid(), Guid.NewGuid(), "早起", "");
            editor.InsertTask(task, "总结".Length, "总结@早起".Length);
            AddField(new(0, Time: new(7, 43)));
            await Type("起床");
            await Type(" ");
            AddField(new(0, Number: 2.5m));

            const string taskText = "07:43起床 2.5";
            var beforeEnter = editor.Read();
            var record = Assert.Single(beforeEnter.Harvests);
            Assert.Equal("总结已有文字", beforeEnter.Notes);
            Assert.Equal(taskText, record.Text);
            Assert.Equal(task.TaskId, record.TaskId);
            Assert.Equal(new HarvestField[] { new(0, Time: new(7, 43)), new(8, Number: 2.5m) }, record.Fields);
            var paragraph = Assert.IsType<Paragraph>(editor.Document.Blocks.FirstBlock);
            var span = Assert.Single(paragraph.Inlines.OfType<Span>());
            Assert.NotNull(span.Background);
            Assert.Equal("起床 ", string.Concat(span.Inlines.OfType<Run>().Select(run => run.Text)));
            var labels = span.Inlines.OfType<InlineUIContainer>().Select(token => token.Child).OfType<TextBlock>().ToArray();
            Assert.All(labels, label => Assert.Same(span.Background, label.Background));
            Assert.All(labels.Skip(1), field =>
            {
                Assert.NotEqual(labels[0].Foreground, field.Foreground);
                Assert.Equal(FontWeights.SemiBold, field.FontWeight);
            });

            EditingCommands.EnterLineBreak.Execute(null, editor);
            Assert.Equal(taskText + "\n", Assert.Single(editor.Read().Harvests).Text);
            editor.Undo();
            editor.CaretIndex = ("总结@早起：" + taskText).Length;
            EditingCommands.EnterParagraphBreak.Execute(null, editor);
            Assert.Equal("总结\n已有文字", editor.Read().Notes);
            Assert.Equal(record, Assert.Single(editor.Read().Harvests));
            editor.Undo();
            Assert.Equal(beforeEnter.Notes, editor.Read().Notes);
            editor.Redo();
            AddField(new(0, Time: new(8, 15)));
            await Type("当天");
            var afterEnter = editor.Read();
            Assert.Equal("总结\n08:15当天已有文字", afterEnter.Notes);
            Assert.Equal(new HarvestField(3, Time: new(8, 15)), Assert.Single(afterEnter.NoteFields));
            Assert.Equal(record, Assert.Single(afterEnter.Harvests));

            var reopened = new HarvestTextBox("收获记录", task => "@" + task.TaskName + "：");
            reopened.SetContent(afterEnter);
            Assert.Equal(editor.Text, reopened.Text);
            Assert.Equal(record, Assert.Single(reopened.Read().Harvests));

            async Task Type(string text)
            {
                TextCompositionManager.StartComposition(new(InputManager.Current, editor, text, TextCompositionAutoComplete.On));
                await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            }
            void AddField(HarvestField field) => editor.InsertField(field, editor.Selection.Start, editor.Selection.End);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task NativeTextInsertionAfterSecondMentionStaysInTheHighlightedTask() => RunStaAsync(async () =>
    {
        var editor = new HarvestTextBox("收获记录", task => "@" + task.TaskName + "：");
        var window = new Window { Content = editor, Width = 230, Height = 170 };
        UiTheme.Apply(window);
        UiTheme.ApplyJournalColors(window);
        window.Show();
        try
        {
            editor.Focus();
            await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            editor.Text = "@早起";
            editor.InsertTask(new(Guid.NewGuid(), Guid.NewGuid(), "早起", ""), 0, editor.Text.Length);
            var time = new HarvestField(0, Time: new(7, 43));
            editor.InsertField(time, editor.Selection.Start, editor.Selection.End);
            EditingCommands.EnterParagraphBreak.Execute(null, editor);
            var offset = editor.CaretIndex;
            editor.Selection.Text = "@运动";
            editor.InsertTask(new(Guid.NewGuid(), Guid.NewGuid(), "运动", ""), offset, offset + "@运动".Length);
            editor.Selection.Text = "走路";

            var draft = editor.Read();
            Assert.Equal("\n", draft.Notes);
            Assert.Equal(time, Assert.Single(draft.Harvests[0].Fields));
            var exercise = draft.Harvests[1];
            Assert.Equal("运动", exercise.TaskName);
            Assert.Equal("走路", exercise.Text);
            var last = Assert.IsType<Paragraph>(editor.Document.Blocks.LastBlock);
            var scope = Assert.Single(last.Inlines.OfType<Span>(), item => item.Inlines.OfType<Run>().Any(run => run.Text == "走路"));
            Assert.NotNull(scope.Background);
            Assert.Equal("走路", Assert.Single(scope.Inlines.OfType<Run>()).Text);
            var reopened = new HarvestTextBox("收获记录", task => "@" + task.TaskName + "：");
            reopened.SetContent(draft);
            Assert.Equal(editor.Text, reopened.Text);
            Assert.Equal(exercise, reopened.Read().Harvests[1]);
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task InlineHarvestTokensCanBeDeletedAndUndone() => RunStaAsync(async () =>
    {
        var editor = new HarvestTextBox("收获记录", task => "@" + task.TaskName);
        var window = new Window { Content = editor, Width = 320, Height = 220 };
        UiTheme.Apply(window);
        UiTheme.ApplyJournalColors(window);
        window.Show();
        try
        {
            editor.Focus();
            await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var task = new TaskHarvest(Guid.NewGuid(), Guid.NewGuid(), "早起", "") { NoteOffset = 0 };
            editor.SetContent(new("", [], [task]));
            Assert.Equal("@早起", editor.Text);
            editor.CaretIndex = editor.Text.Length;
            Delete(EditingCommands.Backspace);
            Assert.Equal("", editor.Text);
            Assert.Empty(editor.Read().Harvests);
            editor.Undo();
            Assert.Equal(task, Assert.Single(editor.Read().Harvests));
            editor.CaretIndex = 0;
            Delete(EditingCommands.Delete);
            Assert.Empty(editor.Read().Harvests);
            editor.Undo();
            Assert.Equal(task, Assert.Single(editor.Read().Harvests));
            editor.Redo();
            Assert.Empty(editor.Read().Harvests);

            const string plain = "手输07:45和3.5 ";
            var expected = task with
            {
                Text = "07:45，3.5",
                NoteOffset = plain.Length,
                Fields = [new(0, Time: new(7, 45)), new(6, Number: 3.5m)]
            };
            editor.SetContent(new(plain, [], [expected]));
            editor.CaretIndex = plain.Length;
            var start = editor.CaretPosition;
            editor.CaretIndex = editor.Text.Length;
            editor.Selection.Select(start, editor.CaretPosition);
            Delete(EditingCommands.Delete);
            Assert.Equal(plain, editor.Text);
            Assert.Empty(editor.Read().NoteFields);
            Assert.Empty(editor.Read().Harvests);
            editor.Undo();
            Assert.Equal(expected, Assert.Single(editor.Read().Harvests));

            void Delete(RoutedUICommand command)
            {
                Assert.True(command.CanExecute(null, editor));
                command.Execute(null, editor);
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task ChecklistSwapsVisibleRowsAndRemovesOnlyTheSelectedPlacement() => RunStaAsync(() =>
    {
        var a = new JournalItem(Guid.NewGuid(), "主任务A");
        var a1 = new JournalItem(Guid.NewGuid(), "子任务A1", ParentId: a.Id);
        var a1a = new JournalItem(Guid.NewGuid(), "孙任务A1a", Done: true, ParentId: a1.Id);
        var a2 = new JournalItem(Guid.NewGuid(), "子任务A2", ParentId: a.Id);
        var b = new JournalItem(Guid.NewGuid(), "主任务B");

        var checklist = new JournalChecklist([a, a1, a1a, a2, b], "任务");
        int editCount = 0;
        checklist.Edited += () => editCount++;

        int saves = 0;
        checklist.TaskCommitted += () => saves++;
        Assert.False(checklist.SwapPlacements(a.Id, b.Id));
        Assert.True(checklist.SwapPlacements(b.Id, a1a.Id));
        Assert.Equal(1, saves);
        var swapped = new[] { a, a1, b, a2, a1a };
        Assert.Equal(swapped, checklist.Read().AsEnumerable());
        checklist.ApplySavedItems([.. swapped]);
        Assert.Equal(swapped, checklist.Read().AsEnumerable());

        // All depths share the same shades and selection opens the read-only preview.
        Border ActivityRow(string name)
        {
            var pick = Descendants(checklist).OfType<Button>().Single(button => AccessibleName(button) == "任务详情 " + name);
            return Assert.IsType<Border>(Assert.IsType<DockPanel>(pick.Parent).Parent);
        }
        Color Shade(string name) => Assert.IsType<SolidColorBrush>(ActivityRow(name).Background).Color;
        Border SelectionMark(string name) => Descendants(ActivityRow(name)).OfType<Border>()
            .Single(border => border.Name == "JournalTaskSelectionMark");
        static int Brightness(Color shade) => shade.R + shade.G + shade.B;
        Assert.DoesNotContain(Descendants(checklist).OfType<Button>(), button =>
            AccessibleName(button) is "任务详情 主任务A" or "任务详情 子任务A1");
        ClickNamed(checklist, "任务详情 子任务A2");
        var rootNormal = Shade("主任务B");
        var beforeOpening = editCount;
        ClickNamed(checklist, "任务详情 主任务B");
        Assert.Equal(beforeOpening, editCount);
        Assert.True(Brightness(Shade("主任务B")) > Brightness(rootNormal));
        var childNormal = Shade("孙任务A1a");
        Assert.Equal(rootNormal, childNormal);
        var sidePanel = Descendants(checklist).OfType<Border>().Single(border => border.Name == "JournalTaskDetails");
        var titleBand = Descendants(sidePanel).OfType<Border>().Single(border => border.Name == "JournalTaskTitleBand");
        Assert.Same(UiTheme.JournalDetailHeading, titleBand.Background);
        Assert.Same(UiTheme.JournalAccent, SelectionMark("主任务B").Background);
        Assert.Equal(Visibility.Visible, SelectionMark("主任务B").Visibility);
        Assert.Equal(Visibility.Hidden, SelectionMark("孙任务A1a").Visibility);
        Assert.Empty(Descendants(sidePanel).OfType<TextBox>());
        var preview = Descendants(sidePanel).OfType<Button>().Single(button => AccessibleName(button) == "双击编辑任务描述");
        preview.RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = Control.MouseDoubleClickEvent });
        var descBox = Descendants(checklist).OfType<TextBox>().Single(box => AccessibleName(box) == "任务描述 主任务B");
        var details = sidePanel.Child;
        Assert.Empty(descBox.Text);
        descBox.Text = "第一行\n第二行";
        ClickNamed(sidePanel, "完成编辑任务");
        Assert.Empty(Descendants(sidePanel).OfType<TextBox>());
        Assert.Contains(Descendants(sidePanel).OfType<TextBlock>(), text => text.Text == "第一行\n第二行");
        ClickNamed(checklist, "任务详情 主任务B");
        Assert.Same(details, sidePanel.Child);
        ClickNamed(checklist, "任务详情 孙任务A1a");
        Assert.NotSame(details, sidePanel.Child);
        var nested = Descendants(checklist).OfType<Button>().Single(button => AccessibleName(button) == "任务详情 孙任务A1a");
        var path = Assert.IsType<TextBlock>(nested.Content);
        const string expectedPath = "孙任务A1a ‹ 子任务A1 ‹ 主任务A";
        Assert.Equal(expectedPath, string.Concat(path.Inlines.OfType<Run>().Select(run => run.Text)));
        var tooltip = Assert.IsType<TextBlock>(nested.ToolTip);
        Assert.Equal(expectedPath, tooltip.Text);
        Assert.Equal(TextWrapping.Wrap, tooltip.TextWrapping);
        Assert.Equal(expectedPath, AutomationProperties.GetHelpText(nested));
        Assert.Equal(TextWrapping.NoWrap, path.TextWrapping);
        Assert.Equal(TextTrimming.CharacterEllipsis, path.TextTrimming);
        Assert.Equal(FontWeights.SemiBold, Assert.IsType<Run>(path.Inlines.FirstInline).FontWeight);
        Assert.Same(UiTheme.JournalMuted, Assert.IsType<Run>(path.Inlines.LastInline).Foreground);
        Assert.Equal(Assert.IsType<SolidColorBrush>(UiTheme.JournalTaskSelected).Color, Shade("孙任务A1a"));
        Assert.Equal(Visibility.Hidden, SelectionMark("主任务B").Visibility);
        Assert.Equal(Visibility.Visible, SelectionMark("孙任务A1a").Visibility);
        Assert.DoesNotContain(Descendants(checklist), item => ReferenceEquals(item, descBox));
        ClickNamed(checklist, "任务详情 主任务B");
        checklist.ApplySavedItems(checklist.Read());
        Assert.Same(details, sidePanel.Child);
        Assert.Empty(Descendants(sidePanel).OfType<TextBox>());
        Assert.Equal("第一行\n第二行", descBox.Text);
        Assert.False(checklist.Read().Single(i => i.Id == b.Id).Done);
        Assert.Equal("第一行\n第二行", checklist.Read().Single(i => i.Id == b.Id).Description);

        AddSubtask(checklist, "孙任务A1a");
        var subInput = Descendants(checklist).OfType<TextBox>().Single(box => AccessibleName(box) == "新子任务");
        subInput.Text = "子任务A1b";
        ClickNamed(checklist, "确认添加子任务");
        var afterAdd = checklist.Read();
        var descendant = Assert.Single(afterAdd, i => i.Text == "子任务A1b" && i.ParentId == a1a.Id);

        subInput.Text = "未提交草稿";
        AddSubtask(checklist, "主任务B");
        Assert.Empty(subInput.Text);
        Assert.Throws<ArgumentException>(() => checklist.Read());
        ClickNamed(checklist, "取消添加子任务");
        ClickNamed(checklist, "从编排中移除 子任务A1b");
        AddSubtask(checklist, "孙任务A1a");
        Assert.Equal("未提交草稿", subInput.Text);
        var remove = Descendants(checklist).OfType<Button>()
            .Single(button => AccessibleName(button) == "从编排中移除 孙任务A1a");
        Assert.Equal("×", remove.Content);
        Assert.Equal("从编排中移除", remove.ToolTip);
        Assert.Null(remove.ContextMenu);
        remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var remaining = checklist.Read();
        Assert.Equal(new[] { a.Id, a1.Id, b.Id, a2.Id }, remaining.Select(item => item.Id));
        Assert.DoesNotContain(remaining, item => item.Id == descendant.Id);
        var only = remaining.Single(item => item.Id == b.Id);
        Assert.Equal("第一行\n第二行", only.Description);
        ClickNamed(checklist, "任务详情 主任务B");
        Assert.Same(details, sidePanel.Child);
        Assert.True(editCount >= 5);

        var longerList = Enumerable.Range(1, 16).Select(index => new JournalItem(Guid.NewGuid(), $"额外任务{index}"));
        checklist.ApplySavedItems([only, .. longerList]);
        checklist.Measure(new Size(328, double.PositiveInfinity));
        checklist.Arrange(new Rect(new Point(), checklist.DesiredSize));
        checklist.UpdateLayout();
        var listScroll = Descendants(checklist).OfType<ScrollViewer>().Single(scroll => scroll.Name == "JournalTaskListScroll");
        Assert.True(listScroll.ScrollableHeight > 0);
        var detailOrigin = sidePanel.TranslatePoint(new Point(), checklist);
        listScroll.ScrollToEnd();
        checklist.UpdateLayout();
        Assert.True(listScroll.VerticalOffset > 0);
        ClickNamed(checklist, "任务详情 额外任务16");
        Assert.Equal(detailOrigin, sidePanel.TranslatePoint(new Point(), checklist));
        Assert.Contains(Descendants(sidePanel).OfType<TextBlock>(), text => text.Text == "额外任务16");
        return Task.CompletedTask;
    });

    [Fact]
    public Task ChecklistPicksTheSelectedSameNameSubtreeAndExcludesAncestors() => RunStaAsync(() =>
    {
        var parent = new LibraryTask(Guid.NewGuid(), "校稿");
        var ancestor = new LibraryTask(Guid.NewGuid(), "审阅");
        var first = new LibraryTask(Guid.NewGuid(), "复核", "图");
        var second = new LibraryTask(Guid.NewGuid(), "复核", "表");
        var leaf = new LibraryTask(Guid.NewGuid(), "检查表头");
        var library = new TaskLibrary([parent, ancestor, first, second, leaf],
            [new(ancestor.Id, parent.Id), new(second.Id, leaf.Id)], []);
        var planned = library.Schedule(parent.Id, null);
        var checklist = new JournalChecklist(planned, "任务", library);
        AddSubtask(checklist, "校稿");
        var input = Descendants(checklist).OfType<TextBox>().Single(box => AccessibleName(box) == "新子任务");
        input.Text = "审阅";
        Assert.False(Descendants(checklist).OfType<Button>().Single(button => AccessibleName(button) == "确认添加子任务").IsEnabled);
        ClickNamed(checklist, "确认添加子任务");
        Assert.Single(checklist.ReadItems());
        input.Text = "复核";
        var matches = Descendants(checklist).OfType<JournalTaskMatches>().Single(view => view.Visibility == Visibility.Visible);
        var choices = Descendants(matches).OfType<ComboBox>().Single();
        Assert.Equal(2, choices.Items.Count);
        Assert.Equal(-1, choices.SelectedIndex);
        Assert.False(Descendants(matches).OfType<Button>().Single(button => AccessibleName(button) == "使用选中的已有任务").IsEnabled);
        choices.SelectedIndex = 1;
        ClickNamed(checklist, "确认添加子任务");
        var assigned = checklist.Read();
        Assert.Equal(new[] { parent.Id, second.Id, leaf.Id }, assigned.Select(item => item.TaskId));
        Assert.Equal(assigned[0].Id, assigned[1].ParentId);
        Assert.Equal(assigned[1].Id, assigned[2].ParentId);
        var rootInput = Descendants(checklist).OfType<TextBox>().Single(box => AccessibleName(box) == "新任务");
        rootInput.Text = leaf.Name;
        ClickNamed(checklist, "添加任务");
        Assert.Contains(checklist.Read(), item => item.ParentId is null && item.TaskId == leaf.Id);
        rootInput.Text = leaf.Name;
        Assert.False(Descendants(checklist).OfType<Button>().Single(button => AccessibleName(button) == "添加任务").IsEnabled);
        ClickNamed(checklist, "添加任务");
        Assert.Single(checklist.ReadItems(), item => item.ParentId is null && item.TaskId == leaf.Id);
        return Task.CompletedTask;
    });

    [Fact]
    public Task TaskLibraryFiltersAndEditsAcrossPeriods() => RunStaAsync(() =>
    {
        var day = new DateOnly(2026, 12, 3);
        var week = PeriodKey.For(PeriodKind.Week, day);
        var dailyParent = new LibraryTask(Guid.NewGuid(), "写周报", "整理本周进展与风险");
        var dailyChild = new LibraryTask(Guid.NewGuid(), "核对数据");
        var weekTask = new LibraryTask(Guid.NewGuid(), "完成架构拆分", "拆分大文件");
        var unscheduled = new LibraryTask(Guid.NewGuid(), "未来任务");
        var previous = day.AddDays(-1);
        var future = day.AddDays(1);
        var library = new TaskLibrary([dailyParent, dailyChild, weekTask, unscheduled],
            [new(dailyParent.Id, dailyChild.Id)],
            [new(weekTask.Id, week.Range(), week, Count: 2), new(dailyParent.Id, new(previous, previous)),
                new(weekTask.Id, new(future, future))],
            [new(week.Range().Start, week, new(Guid.NewGuid(), weekTask.Id, weekTask.Name, "确认拆分方案"))]);
        LibraryTask? addParent = null;
        int addRequests = 0;
        Guid? assigningParent = null;
        (LibraryTask Original, LibraryTask Updated)? saved = null;
        (Guid Parent, Guid Child)? removed = null;
        LibraryTask? deleted = null;
        LibraryTask? archived = null;
        string? created = null;
        var manager = new JournalTaskManager(
            name => { created = name; return Task.FromResult(true); },
            parent => { addParent = parent; addRequests++; return Task.CompletedTask; },
            (original, updated) => { saved = (original, updated); return Task.FromResult(true); },
            task => { assigningParent = task; return Task.CompletedTask; },
            (parent, child) => { removed = (parent, child); return Task.CompletedTask; },
            task => { deleted = task; return Task.CompletedTask; },
            task => { archived = task; return Task.CompletedTask; }, () => day);
        manager.Show(library);
        Assert.Empty(Descendants(manager).OfType<CheckBox>());
        Assert.DoesNotContain(Descendants(manager).OfType<ComboBox>(), box => box.Items.Contains("当前安排"));
        ClickNamed(manager, "选择库任务 未来任务");
        Assert.Equal(unscheduled.Name, Preview("双击编辑库任务名称").Text);
        Assert.Equal("记录，已编排 0 次", AccessibleName(Uses()));
        Assert.False(Uses().IsExpanded);

        var datePanel = Descendants(manager).OfType<Border>().Single(border => border.Name == "JournalLibraryDateFilter");
        Assert.Equal(Visibility.Hidden, datePanel.Visibility);
        ClickNamed(manager, "筛选");
        Assert.Equal(Visibility.Visible, datePanel.Visibility);
        var start = Descendants(datePanel).OfType<DatePicker>().Single(picker => AccessibleName(picker) == "开始日期");
        var end = Descendants(datePanel).OfType<DatePicker>().Single(picker => AccessibleName(picker) == "结束日期");
        start.SelectedDate = day.ToDateTime(TimeOnly.MinValue);
        Assert.Same(UiTheme.JournalReferenceHeading, FindButton("筛选").Background);
        ClickNamed(manager, "筛选");
        Assert.Equal("筛选", FindButton("筛选").Content);
        Assert.Contains("已筛选", Assert.IsType<string>(FindButton("筛选").ToolTip));
        Assert.Equal(Visibility.Hidden, datePanel.Visibility);
        Assert.DoesNotContain(Descendants(manager).OfType<Button>(), button => AccessibleName(button) == "选择库任务 未来任务");
        ClickNamed(manager, "筛选");
        ClickNamed(manager, "选择库任务 " + weekTask.Name);
        Assert.Equal(weekTask.Description, Preview("双击编辑库任务描述").Text);
        var uses = Uses();
        Assert.Equal("记录，已编排 2 次", AccessibleName(uses));
        uses.IsExpanded = true;
        Assert.Contains(Descendants(uses).OfType<TextBlock>(), label => label.Text == "2026 年第 49 周 · 2 次");
        Assert.Contains(Descendants(uses).OfType<TextBlock>(), label => label.Text == "确认拆分方案");
        manager.Show(library, preserveScroll: true);
        Assert.True(Uses().IsExpanded);
        Assert.DoesNotContain(Descendants(manager).OfType<Button>(), button => AccessibleName(button) == "选择库任务 写周报");
        end.SelectedDate = day.ToDateTime(TimeOnly.MinValue);
        start.SelectedDate = previous.ToDateTime(TimeOnly.MinValue);
        ClickNamed(manager, "选择库任务 写周报");
        Assert.Equal(dailyParent.Description, Preview("双击编辑库任务描述").Text);
        Assert.False(Uses().IsExpanded);
        Uses().IsExpanded = true;
        Assert.Contains(Descendants(Uses()).OfType<TextBlock>(), label => label.Text == "2026-12-02");
        var search = Descendants(manager).OfType<TextBox>().Single(box => AccessibleName(box) == "搜索任务或描述");
        search.Text = "风险";
        ClickNamed(manager, "重置");
        Assert.Equal(Visibility.Hidden, datePanel.Visibility);
        Assert.Equal("筛选", FindButton("筛选").Content);
        Assert.Null(start.SelectedDate);
        Assert.Null(end.SelectedDate);
        Assert.Equal("风险", search.Text);
        search.Clear();
        Assert.NotNull(FindButton("选择库任务 未来任务"));
        ClickNamed(manager, "展开子任务 写周报");
        var parentRow = Assert.IsType<Border>(Assert.IsType<DockPanel>(FindButton("选择库任务 写周报").Parent).Parent);
        var childRow = Assert.IsType<Border>(Assert.IsType<DockPanel>(FindButton("选择库任务 核对数据").Parent).Parent);
        var parentMark = SelectionMark(parentRow);
        var childMark = SelectionMark(childRow);
        Assert.Equal(Visibility.Visible, parentMark.Visibility);
        Assert.Equal(Visibility.Hidden, childMark.Visibility);
        Assert.Equal(dailyChild.Name, Preview("选择库任务 核对数据").Text);
        Assert.True(childRow.Margin.Left > parentRow.Margin.Left);
        var unselected = childRow.Background;
        ClickNamed(manager, "选择库任务 核对数据");
        Assert.Same(UiTheme.JournalTask, parentRow.Background);
        Assert.NotSame(parentRow.Background, unselected);
        Assert.NotEqual(unselected, childRow.Background);
        Assert.Equal(Visibility.Hidden, parentMark.Visibility);
        Assert.Equal(Visibility.Visible, childMark.Visibility);
        Assert.Same(UiTheme.JournalAccent, childMark.Background);
        Assert.Equal(dailyChild.Name, Preview("双击编辑库任务名称").Text);
        Assert.Equal("暂无描述", Preview("双击编辑库任务描述").Text);
        Assert.DoesNotContain(Descendants(manager).OfType<TextBox>(), box => AccessibleName(box) == "库任务描述");
        FindButton("双击编辑库任务描述").RaiseEvent(new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
            { RoutedEvent = Control.MouseDoubleClickEvent });
        Descendants(manager).OfType<TextBox>().Single(box => AccessibleName(box) == "库任务描述").Text = "核对最终版本";
        Assert.Null(saved);
        ClickNamed(manager, "完成编辑库任务");
        ClickNamed(manager, "选择库任务 写周报");
        Assert.Equal((dailyChild, dailyChild with { Description = "核对最终版本" }), saved);
        Assert.Same(unselected, childRow.Background);
        Assert.Equal(dailyParent.Name, Preview("双击编辑库任务名称").Text);
        Assert.DoesNotContain(Descendants(manager).OfType<Button>(), button => Equals(button.Content, "+"));
        Assert.Equal(new[] { "加入父任务", "添加子任务" }, parentRow.ContextMenu.Items.OfType<MenuItem>().Select(item => item.Header));
        Assert.Equal(new[] { "加入父任务", "添加子任务", "离开父任务" }, childRow.ContextMenu.Items.OfType<MenuItem>().Select(item => item.Header));
        InvokeRowMenu(childRow, "加入父任务");
        Assert.Equal(dailyChild.Id, assigningParent);
        InvokeRowMenu(parentRow, "添加子任务");
        Assert.Equal(dailyParent, addParent);
        InvokeRowMenu(childRow, "离开父任务");
        Assert.Equal((dailyParent.Id, dailyChild.Id), removed);
        ClickNamed(manager, "归档库任务 未来任务");
        Assert.Equal(unscheduled, archived);
        var archivedTask = unscheduled with { Archived = true };
        manager.Show(new TaskLibrary([dailyParent, dailyChild, weekTask, archivedTask], library.Links, library.Uses));
        Assert.DoesNotContain(Descendants(manager).OfType<Button>(), button => AccessibleName(button) == "选择库任务 未来任务");
        ClickNamed(manager, "打开归档任务库");
        ClickNamed(manager, "恢复库任务 未来任务");
        Assert.Equal(archivedTask, archived);
        var trash = FindButton("删除库任务 未来任务");
        Click(trash);
        Assert.Equal(archivedTask, deleted);
        Assert.Null(trash.ContextMenu);
        ClickNamed(manager, "返回任务库");
        manager.Show(library);
        Assert.Equal(1, addRequests);
        var newTaskName = Descendants(manager).OfType<TextBox>().Single(box => AccessibleName(box) == "新任务名称");
        var create = FindButton("新建任务");
        Assert.False(create.IsEnabled);
        newTaskName.Text = " 写周报 ";
        Assert.False(create.IsEnabled);
        Click(create);
        Assert.Null(created);
        newTaskName.Text = " 新任务 ";
        Assert.True(create.IsEnabled);
        Click(create);
        Assert.Equal("新任务", created);
        Assert.Empty(newTaskName.Text);

        search.Text = "风险";
        Assert.Equal(dailyParent.Name, Preview("双击编辑库任务名称").Text);
        Assert.DoesNotContain(Descendants(manager).OfType<Button>(), box => AccessibleName(box) == "选择库任务 未来任务");
        return Task.CompletedTask;

        Button FindButton(string name) => Descendants(manager).OfType<Button>().Single(button => AccessibleName(button) == name);
        TextBlock Preview(string name) => Assert.IsType<TextBlock>(FindButton(name).Content);
        Expander Uses() => Descendants(manager).OfType<Expander>().Single(control => control.Name == "JournalLibraryTaskUses");
        static Border SelectionMark(Border row) => Assert.IsType<Border>(Assert.IsType<DockPanel>(row.Child).Children[0]);
        static void InvokeRowMenu(Border row, string label) => row.ContextMenu.Items.OfType<MenuItem>()
            .Single(entry => Equals(entry.Header, label)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    });

    [Fact]
    public Task SuccessfulCommitRemainsSavedWhenTheLocalRefreshFails() => RunStaAsync(async () =>
    {
        var directory = Directory.CreateTempSubdirectory("SandUp-refresh-");
        try
        {
            var date = new DateOnly(2026, 12, 4);
            var path = Path.Combine(directory.FullName, "journal.db");
            Assert.True((await new SqliteWorkClockStore(path).OpenAndMigrateAsync()).Succeeded);
            var journal = new SqliteJournalStore(path, () => date);
            var store = DispatchProxy.Create<IJournalStore, RefreshProbe>();
            var probe = (RefreshProbe)(object)store;
            probe.Store = journal;
            var view = new JournalDashboard(store, () => date);
            await view.OpenAsync();
            var checklist = Descendants(view).OfType<JournalChecklist>().Single();
            Descendants(checklist).OfType<TextBox>().Single(box => AccessibleName(box) == "新任务").Text = "记录刷新";
            probe.LibraryRefresh = new(TaskCreationOptions.RunContinuationsAsynchronously);
            ClickNamed(checklist, "添加任务");
            Assert.Empty((await journal.ReadDayAsync(date)).Tasks);
            view.SaveButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await probe.RefreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var status = Descendants(view).OfType<TextBlock>().Single(label => label.Name == "JournalStatus");
            Assert.Equal("已保存", status.Text);
            var badge = Assert.IsType<TextBlock>(view.SaveBadge.Child);
            Assert.Equal("已保存", badge.Text);
            Assert.Equal("记录刷新", Assert.Single((await journal.ReadDayAsync(date)).Tasks).Text);
            probe.LibraryRefresh.SetException(new IOException("simulated refresh failure"));
            for (var attempt = 0; attempt < 100 && !view.IsEnabled; attempt++) await Task.Delay(15);
            Assert.True(view.IsEnabled);
            Assert.Equal("已保存，部分内容刷新失败。", status.Text);
            Assert.Equal("已保存", badge.Text);
            Assert.Same(checklist, Descendants(view).OfType<JournalChecklist>().Single());
            Assert.False(view.HasDraft);
        }
        finally { directory.Delete(recursive: true); }
    });

    public class RefreshProbe : DispatchProxy
    {
        public IJournalStore Store { get; set; } = null!;
        public TaskCompletionSource<TaskLibrary>? LibraryRefresh { get; set; }
        public TaskCompletionSource RefreshStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IJournalStore.ReadTaskLibraryAsync) && LibraryRefresh is { } refresh)
            {
                RefreshStarted.TrySetResult();
                return refresh.Task;
            }
            return targetMethod!.Invoke(Store, args);
        }
    }

    [Fact]
    public Task CrossYearWeekTracksSevenDaysAndUsesTheFocusedMonth() => RunStaAsync(async () =>
    {
        var directory = Directory.CreateTempSubdirectory("SandUp-week-tasks-");
        try
        {
            var path = Path.Combine(directory.FullName, "journal.db");
            Assert.True((await new SqliteWorkClockStore(path).OpenAndMigrateAsync()).Succeeded);
            var january = new DateOnly(2027, 1, 1);
            var december = january.AddDays(-1);
            var week = PeriodKey.For(PeriodKind.Week, january);
            var range = week.Range();
            var store = new SqliteJournalStore(path, () => january);
            foreach (var date in range.Days().Append(range.Start.AddDays(-1)).Append(range.End.AddDays(1)))
                await store.SaveDayAsync(DailyEntry.Empty(date) with { Tasks = [new(Guid.NewGuid(), date.ToString("MM-dd"))] });
            var months = new[] { PeriodKey.For(PeriodKind.Month, december), PeriodKey.For(PeriodKind.Month, january) };
            foreach (var key in months.Append(week))
                await store.SavePlanAsync(PeriodPlan.Empty(key) with { Goals = [new(Guid.NewGuid(), key.Key)] });

            var dashboard = new JournalDashboard(store, () => january);
            string[] ChecklistNames() => Descendants(dashboard).OfType<JournalChecklist>().Single().Read()
                .Select(item => item.Text).ToArray();
            string[] PreviewNames() => Descendants(dashboard).OfType<Button>().Select(AccessibleName)
                .Where(name => name.StartsWith("查看描述 ", StringComparison.Ordinal)).ToArray();
            foreach (var focus in new[] { december, january })
            {
                await dashboard.OpenDayAsync(focus);
                Assert.Equal([focus.ToString("MM-dd")], ChecklistNames());
                Assert.Equal(["查看描述 " + week.Key], PreviewNames());
                ClickNamed(dashboard, week.Key + " 周任务");
                for (var i = 0; i < 200 && !dashboard.IsEnabled; i++) await Task.Delay(15);
                Assert.True(dashboard.IsEnabled);
                var month = PeriodKey.For(PeriodKind.Month, focus);
                Assert.Equal([week.Key], ChecklistNames());
                Assert.Equal(range.Days().Select(date => $"查看描述 {date:MM-dd}").Prepend("查看描述 " + month.Key), PreviewNames());
                var tracking = Descendants(dashboard).OfType<ContentControl>().Single(control => control.Name == "JournalChildTasks");
                Assert.Equal(range.Days().Select(date => $"{date:yyyy-MM-dd}  0/1"),
                    Descendants(tracking).OfType<Expander>().Select(entry => entry.Header));
            }
        }
        finally { directory.Delete(recursive: true); }
    });

    private static Task RunStaAsync(Func<Task> body)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var frame = new DispatcherFrame();
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
            _ = RunAsync();
            Dispatcher.PushFrame(frame);

            async Task RunAsync()
            {
                try { await body(); done.TrySetResult(); }
                catch (Exception ex) { done.TrySetException(ex); }
                finally { frame.Continue = false; }
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }

    private static void AddSubtask(DependencyObject root, string task)
    {
        var name = Descendants(root).OfType<Button>().Single(button => AccessibleName(button) == "任务详情 " + task);
        var row = Assert.IsType<Border>(Assert.IsType<DockPanel>(name.Parent).Parent);
        row.ContextMenu.Items.OfType<MenuItem>().Single(entry => Equals(entry.Header, "添加子任务"))
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    }

    private static void ClickNamed(DependencyObject root, string name) =>
        Click(Descendants(root).OfType<Button>().Single(b => AccessibleName(b) == name));

    private static void Click(System.Windows.Controls.Primitives.ButtonBase button) =>
        button.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

    private static string AccessibleName(DependencyObject item) => AutomationProperties.GetName(item);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
        {
            yield return child;
            foreach (var nested in Descendants(child)) yield return nested;
        }
    }
}
