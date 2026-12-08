using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using SandUp.Domain;
using static SandUp.Desktop.JournalWidgets;

namespace SandUp.Desktop;

internal sealed class JournalTaskManager : Border
{
    private const double TaskRowMinHeight = 24;

    private sealed record Row(LibraryTask Task, string Branch, Border Host, Border SelectionMark, int Depth);

    private static readonly (Brush Normal, Brush Selected)[] DepthColors =
    [
        (UiTheme.JournalTask, UiTheme.JournalTaskSelected),
        (UiTheme.Paint("#34423D"), UiTheme.Paint("#465A50")),
        (UiTheme.JournalReference, UiTheme.Paint("#465863")),
        (UiTheme.Paint("#403B47"), UiTheme.Paint("#514B5D")),
        (UiTheme.Paint("#433D32"), UiTheme.Paint("#5A513D"))
    ];

    private readonly Func<LibraryTask, Task> addSubtask;
    private readonly Func<LibraryTask, LibraryTask, Task<bool>> saveTask;
    private readonly Func<Guid, Task> assignParent;
    private readonly Func<Guid, Guid, Task> unlink;
    private readonly Func<LibraryTask, Task> deleteTask;
    private readonly Func<LibraryTask, Task> toggleArchive;
    private readonly Func<DateOnly> today;
    private readonly Func<LibraryTask, JournalRepeatEditor>? createRepeatEditor;
    private readonly DatePicker startFilter = DateField("开始日期");
    private readonly DatePicker endFilter = DateField("结束日期");
    private readonly HashSet<Guid> expanded = [];
    private TaskLibrary library = TaskLibrary.Empty;
    private readonly TextBlock summary = Text("", true);
    private readonly TextBox search = Input("搜索任务或描述");
    private readonly TextBox newName = Input("新任务名称");
    private readonly Button create = Button("保存新任务", "新建任务");
    private readonly StackPanel list = new() { Name = "JournalTaskManagerList" };
    private readonly ScrollViewer scroll;
    private readonly List<Row> rows = [];
    private readonly Border detail = TaskDetailsCard("JournalLibraryTaskDetails");
    private readonly TextBox titleEdit = Input("库任务名称");
    private readonly TextBox noteEdit = Input("库任务描述", multiline: true);
    private readonly StackPanel editor;
    private Row? selectedRow;
    private LibraryTask? editing;
    private JournalRepeatEditor? repeat;
    private bool usesExpanded;
    private bool showArchived;
    private int visibleRoots = 50;
    public bool IsEditing => editing is not null;
    public bool HasRepeatChanges => repeat?.HasChanges == true;
    public bool HasEditChanges => editing is { } task &&
        (titleEdit.Text.Trim() != task.Name || noteEdit.Text.Trim() != task.Description);
    public event Action? EditChanged;

    public JournalTaskManager(Func<string, Task<bool>> createTask, Func<LibraryTask, Task> addSubtask, Func<LibraryTask, LibraryTask, Task<bool>> saveTask,
        Func<Guid, Task> assignParent, Func<Guid, Guid, Task> unlink, Func<LibraryTask, Task> deleteTask,
        Func<LibraryTask, Task> toggleArchive, Func<DateOnly> today, Func<LibraryTask, JournalRepeatEditor>? createRepeatEditor = null)
    {
        this.createRepeatEditor = createRepeatEditor;
        this.addSubtask = addSubtask;
        this.saveTask = saveTask;
        this.assignParent = assignParent;
        this.unlink = unlink;
        this.deleteTask = deleteTask;
        this.toggleArchive = toggleArchive;
        this.today = today;
        Name = "JournalTaskManager";
        Background = UiTheme.JournalPanel;
        BorderBrush = UiTheme.JournalLine;
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(12);
        Margin = new Thickness(0, 8, 0, 6);
        Padding = new Thickness(12, 10, 12, 10);

        summary.Name = "JournalTaskManagerSummary";
        summary.VerticalAlignment = VerticalAlignment.Center;
        summary.Margin = new Thickness(0);
        var archiveView = SmallButton("归档任务库", "打开归档任务库");
        var heading = Heading("任务库");
        var headerActions = new StackPanel { Orientation = Orientation.Horizontal, Children = { summary, archiveView } };
        DockPanel.SetDock(headerActions, Dock.Right);
        var header = new DockPanel { Children = { headerActions, heading } };
        var headingBar = TaskHeadingBar("JournalLibraryHeading", header, UiTheme.JournalHeading);

        search.MinHeight = 28;
        search.Padding = new Thickness(6, 4, 6, 4);
        search.ToolTip = "搜索名称或描述";
        var hint = Text("搜索任务", true);
        hint.IsHitTestVisible = false;
        hint.VerticalAlignment = VerticalAlignment.Center;
        hint.Margin = new Thickness(7, 0, 0, 0);

        var timeFilter = Button("筛选");
        timeFilter.Margin = new Thickness(0);
        timeFilter.ToolTip = "按编排日期筛选任务";
        var tools = new Grid { Name = "JournalLibrarySearchRow", Margin = new Thickness(0, 4, 0, 6) };
        tools.ColumnDefinitions.Add(new ColumnDefinition());
        tools.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        tools.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        tools.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var searchField = new Grid { Children = { search, hint } };
        tools.Children.Add(searchField);

        var through = Text("至", true);
        through.Margin = new Thickness(3, 0, 3, 0);
        through.VerticalAlignment = VerticalAlignment.Center;
        var reset = Button("重置");
        reset.Padding = new Thickness(5, 4, 5, 4);
        reset.Margin = new Thickness(3, 0, 0, 0);
        reset.IsEnabled = false;
        reset.ToolTip = "清空开始和结束日期，保留搜索文字";
        var dateOptions = Actions(startFilter, through, endFilter, reset);
        dateOptions.Margin = new Thickness(0);
        var datePanel = new Border
        {
            Name = "JournalLibraryDateFilter", Visibility = Visibility.Hidden, HorizontalAlignment = HorizontalAlignment.Right,
            Background = UiTheme.JournalReference, BorderBrush = UiTheme.JournalLine, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5), Padding = new Thickness(3, 0, 3, 0), Margin = new Thickness(4, 0, 0, 0), Child = dateOptions
        };
        var timeControls = new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left,
            Children = { timeFilter, datePanel }
        };
        tools.Children.Add(timeControls);
        tools.SizeChanged += (_, _) => LayoutFilters();
        LayoutFilters();
        timeFilter.Click += (_, _) => datePanel.Visibility = datePanel.Visibility == Visibility.Visible ? Visibility.Hidden : Visibility.Visible;
        bool updatingDates = false;
        reset.Click += (_, _) =>
        {
            updatingDates = true;
            startFilter.SelectedDate = endFilter.SelectedDate = null;
            updatingDates = false;
            ApplyTimeFilter();
            datePanel.Visibility = Visibility.Hidden;
            timeFilter.Focus();
        };
        startFilter.SelectedDateChanged += (_, _) => UpdateDateRange(startFilter, endFilter);
        endFilter.SelectedDateChanged += (_, _) => UpdateDateRange(endFilter, startFilter);

        void UpdateDateRange(DatePicker changed, DatePicker other)
        {
            if (updatingDates) return;
            if (startFilter.SelectedDate > endFilter.SelectedDate)
            {
                updatingDates = true;
                other.SelectedDate = changed.SelectedDate;
                updatingDates = false;
            }
            ApplyTimeFilter();
        }

        void ApplyTimeFilter()
        {
            bool active = startFilter.SelectedDate is not null || endFilter.SelectedDate is not null;
            timeFilter.Background = active ? UiTheme.JournalReferenceHeading : UiTheme.JournalTask;
            var start = startFilter.SelectedDate?.ToString("yyyy-MM-dd") ?? "不限";
            var end = endFilter.SelectedDate?.ToString("yyyy-MM-dd") ?? "不限";
            timeFilter.ToolTip = active ? $"已筛选 {start} 至 {end}" : "按编排日期筛选任务";
            reset.IsEnabled = active;
            AutomationProperties.SetHelpText(timeFilter, timeFilter.ToolTip as string ?? "");
            Render();
        }

        void LayoutFilters()
        {
            bool narrow = tools.ActualWidth < 460;
            Grid.SetColumnSpan(searchField, narrow ? 2 : 1);
            Grid.SetRow(timeControls, narrow ? 1 : 0);
            Grid.SetColumn(timeControls, narrow ? 0 : 1);
            Grid.SetColumnSpan(timeControls, narrow ? 2 : 1);
            timeControls.Margin = narrow ? new Thickness(0, 4, 0, 0) : new Thickness(6, 0, 0, 0);
        }

        scroll = new ScrollViewer
        {
            MaxHeight = 260,
            VerticalAlignment = VerticalAlignment.Top,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = list
        };

        var finish = Button("保存", "完成编辑库任务");
        finish.Margin = new Thickness(0, 6, 0, 0);
        finish.HorizontalAlignment = HorizontalAlignment.Right;
        finish.Click += async (_, _) => await CommitEditAsync(save: true);
        titleEdit.TextChanged += (_, _) => EditChanged?.Invoke();
        noteEdit.TextChanged += (_, _) => EditChanged?.Invoke();
        noteEdit.MinHeight = 56;
        noteEdit.MaxHeight = 180;
        editor = new StackPanel { Children = { titleEdit, Divider(), noteEdit, finish } };
        var columns = new Grid();
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        columns.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(detail, 2);
        columns.Children.Add(scroll);
        columns.Children.Add(detail);

        newName.MinHeight = TaskRowMinHeight;
        newName.Padding = new Thickness(6, 1, 6, 1);
        newName.VerticalContentAlignment = VerticalAlignment.Center;
        var nameHint = Text("任务名称", true);
        nameHint.IsHitTestVisible = false;
        nameHint.VerticalAlignment = VerticalAlignment.Center;
        nameHint.Margin = hint.Margin;
        create.MinHeight = TaskRowMinHeight;
        create.Margin = new Thickness(5, 0, 0, 0);
        create.Padding = new Thickness(8, 1, 8, 1);
        ToolTipService.SetShowOnDisabled(create, true);
        DockPanel.SetDock(create, Dock.Right);
        var createRow = new DockPanel
        {
            Name = "JournalLibraryCreateRow", Margin = new Thickness(0, 8, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            Children = { create, new Grid { Children = { newName, nameHint } } }
        };
        createRow.SetBinding(WidthProperty, new Binding(nameof(ActualWidth)) { Source = list });
        async Task Create()
        {
            if (!create.IsEnabled || !await CommitEditAsync() || !create.IsEnabled) return;
            if (await createTask(newName.Text.Trim())) newName.Clear();
        }
        create.Click += async (_, _) => await Create();
        newName.KeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            await Create();
        };
        newName.TextChanged += (_, _) =>
        {
            nameHint.Visibility = newName.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            UpdateCreateButton();
        };
        UpdateCreateButton();
        Child = new StackPanel { Children = { headingBar, tools, columns, createRow } };
        archiveView.Click += async (_, _) =>
        {
            if (!await CommitEditAsync()) return;
            showArchived = !showArchived;
            var label = showArchived ? "返回任务库" : "打开归档任务库";
            archiveView.Content = showArchived ? label : "归档任务库";
            AutomationProperties.SetName(archiveView, label);
            heading.Text = showArchived ? "归档任务库" : "任务库";
            createRow.Visibility = showArchived ? Visibility.Collapsed : Visibility.Visible;
            Render();
        };

        search.TextChanged += (_, _) =>
        {
            hint.Visibility = search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            Render();
        };
    }

    public void Show(TaskLibrary library, bool preserveScroll = false)
    {
        this.library = library;
        if (!HasRepeatChanges) repeat = null;
        UpdateCreateButton();
        Render(preserveScroll);
    }

    private void UpdateCreateButton()
    {
        var name = newName.Text.Trim();
        bool duplicate = name.Length > 0 && library.HasName(name);
        create.IsEnabled = name.Length > 0 && !duplicate;
        create.ToolTip = duplicate ? "任务库已有同名任务" : null;
    }

    public void ExpandBranch(Guid taskId) => expanded.UnionWith(library.AncestorsAndSelf([taskId]));

    private void Render(bool preserveScroll = false)
    {
        var offset = preserveScroll ? scroll.VerticalOffset : 0;
        if (!preserveScroll) visibleRoots = 50;
        list.Children.Clear();
        rows.Clear();
        var query = search.Text.Trim();
        var available = library.Tasks.Where(task => task.Archived == showArchived).ToArray();
        var matches = available.AsEnumerable();
        bool filteringDates = startFilter.SelectedDate is not null || endFilter.SelectedDate is not null;
        if (filteringDates)
        {
            var start = startFilter.SelectedDate is { } from ? DateOnly.FromDateTime(from) : DateOnly.MinValue;
            var end = endFilter.SelectedDate is { } to ? DateOnly.FromDateTime(to) : DateOnly.MaxValue;
            var used = library.Uses.Where(use => use.Range.Start <= end && use.Range.End >= start)
                .Select(use => use.TaskId).ToHashSet();
            matches = matches.Where(task => used.Contains(task.Id));
        }
        matches = matches.Where(task => task.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
            task.Description.Contains(query, StringComparison.OrdinalIgnoreCase));
        var results = matches.ToArray();
        summary.Text = $"共 {results.Length} 项";
        bool browsing = query.Length == 0 && !filteringDates;
        var children = library.Links.Where(link => library.ById[link.ParentId].Archived == showArchived)
            .Select(link => link.ChildId).ToHashSet();
        var roots = browsing ? results.Where(task => !children.Contains(task.Id)).ToArray() : results;
        int next = 0;
        void ShowMore(int limit)
        {
            foreach (var task in roots.Skip(next).Take(limit - next))
                AddBranch(task, null, task.Id.ToString("N"), 0, browsing);
            next = limit;
            if (next >= roots.Length) return;
            var more = Button("显示更多任务");
            more.Click += (_, _) =>
            {
                list.Children.Remove(more);
                visibleRoots += 50;
                ShowMore(visibleRoots);
            };
            list.Children.Add(more);
        }
        ShowMore(visibleRoots);
        if (results.Length == 0) list.Children.Add(Text(available.Length == 0
            ? showArchived ? "暂无归档任务" : "任务库暂无任务" : "暂无匹配任务", true));
        var visibleSelection = FindSelection(selectedRow);
        if (visibleSelection is not null || !IsEditing && !HasRepeatChanges) Select(visibleSelection ?? rows.FirstOrDefault());
        scroll.ScrollToVerticalOffset(offset);
    }

    private Row? FindSelection(Row? previous) => previous is null ? null :
        rows.Find(row => row.Branch == previous.Branch) ?? rows.Find(row => row.Task.Id == previous.Task.Id);

    private void AddBranch(LibraryTask task, Guid? parent, string branch, int depth, bool browsing)
    {
        var selectionMark = TaskSelectionMark();
        var line = new DockPanel { Children = { selectionMark } };
        var host = new Border
        {
            Child = line, CornerRadius = new CornerRadius(4),
            Background = DepthColors[depth % DepthColors.Length].Normal,
            Margin = new Thickness(Math.Min(depth, 6) * 12, 1, 0, 1)
        };
        var row = new Row(task, branch, host, selectionMark, depth);
        rows.Add(row);
        list.Children.Add(host);
        var childIds = library.Children[task.Id].Where(id => library.ById[id].Archived == showArchived).ToArray();
        bool showChildren = browsing && expanded.Contains(task.Id);
        if (browsing && childIds.Any())
        {
            var expand = SmallButton(showChildren ? "▾" : "▸", (showChildren ? "收起" : "展开") + "子任务 " + task.Name);
            expand.Width = 20;
            expand.Click += async (_, _) =>
            {
                if (!await CommitEditAsync()) return;
                if (!expanded.Remove(task.Id)) expanded.Add(task.Id);
                Render(preserveScroll: true);
            };
            DockPanel.SetDock(expand, Dock.Left);
            line.Children.Add(expand);
        }
        AddRowAction(showArchived ? "恢复" : "归档", toggleArchive);
        if (showArchived) AddRowAction("删除", deleteTask);
        if (!showArchived) AddTaskMenu();
        var name = TaskName(task.Name, "选择库任务 " + task.Name);
        name.MinHeight = TaskRowMinHeight;
        if (browsing && !childIds.Any()) name.Padding = new Thickness(25, 1, 3, 1);
        name.ToolTip = "查看任务详情";
        name.Click += async (_, _) =>
        {
            if (selectedRow == row || !await CommitEditAsync()) return;
            Select(FindSelection(row) ?? selectedRow);
        };
        line.Children.Add(name);
        if (showChildren)
            foreach (var child in childIds)
                AddBranch(library.ById[child], task.Id, branch + "/" + child.ToString("N"), depth + 1, browsing);

        async Task RunRowAction(Func<Task> action)
        {
            if (!await CommitEditAsync()) return;
            if (selectedRow != row) Select(FindSelection(row) ?? selectedRow);
            await action();
        }

        void AddRowAction(string label, Func<LibraryTask, Task> action)
        {
            var button = SmallButton(label, label + "库任务 " + task.Name);
            button.ToolTip = label + "任务";
            button.Click += async (_, _) => await RunRowAction(() => action(FindSelection(row)?.Task ?? task));
            DockPanel.SetDock(button, Dock.Right);
            line.Children.Add(button);
        }

        void AddTaskMenu()
        {
            var taskMenu = new ContextMenu
            {
                Placement = PlacementMode.MousePoint, PlacementTarget = host,
                Background = UiTheme.JournalPanel, BorderBrush = UiTheme.JournalLine
            };
            taskMenu.SetResourceReference(StyleProperty, "FloatingContextMenu");
            host.ContextMenu = taskMenu;
            taskMenu.Opened += (_, _) =>
            {
                if (!IsEditing && !HasRepeatChanges && selectedRow != row) Select(FindSelection(row) ?? selectedRow);
            };
            AddAction("加入父任务", "库任务加入父任务 " + task.Name, () => assignParent(task.Id));
            AddAction("添加子任务", "管理添加子任务 " + task.Name, () =>
            {
                expanded.Add(task.Id);
                return addSubtask(task);
            });
            if ((parent ?? library.FirstParent(task.Id)?.Id) is Guid parentId)
                AddAction("离开父任务", "移出子任务 " + task.Name, () => unlink(parentId, task.Id));

            void AddAction(string label, string accessibleName, Func<Task> action)
            {
                var entry = new MenuItem { Header = label };
                AutomationProperties.SetName(entry, accessibleName);
                entry.Click += async (_, e) =>
                {
                    e.Handled = true;
                    await RunRowAction(action);
                };
                taskMenu.Items.Add(entry);
            }
        }
    }

    private void Select(Row? row)
    {
        if (selectedRow?.Task.Id != row?.Task.Id) usesExpanded = false;
        if (selectedRow is { } previous) SetSelected(previous, false);
        selectedRow = row;
        if (row is not null) SetSelected(row, true);
        if (!IsEditing) ShowDetails(row?.Task);
    }

    private static void SetSelected(Row row, bool selected)
    {
        var colors = DepthColors[row.Depth % DepthColors.Length];
        row.Host.Background = selected ? colors.Selected : colors.Normal;
        row.SelectionMark.Visibility = selected ? Visibility.Visible : Visibility.Hidden;
    }

    private void ShowDetails(LibraryTask? task)
    {
        if (repeat?.TaskId != task?.Id || task?.Archived == true) repeat = null;
        detail.Visibility = task is null ? Visibility.Collapsed : Visibility.Visible;
        if (task is null)
        {
            detail.Child = null;
            return;
        }
        var titleText = Heading(task.Name);
        var noteText = Text(string.IsNullOrWhiteSpace(task.Description) ? "暂无描述" : task.Description, true);
        var title = task.Archived ? (FrameworkElement)titleText
            : EditTaskPreview(titleText, "双击编辑库任务名称", () => _ = BeginEditingAsync(task, titleEdit));
        var note = task.Archived ? (FrameworkElement)noteText
            : EditTaskPreview(noteText, "双击编辑库任务描述", () => _ = BeginEditingAsync(task, noteEdit));
        var titleBand = TaskDetailTitle("JournalLibraryTitleBand", title);
        var uses = new Border
        {
            Name = "JournalLibraryUsesCard", Background = UiTheme.JournalReference, CornerRadius = new CornerRadius(4),
            Margin = new Thickness(0, 6, 0, 0), Padding = new Thickness(3, 1, 3, 1), Child = UsesPreview(task.Id)
        };
        var body = new StackPanel { Children = { titleBand, Divider(), note } };
        if (!task.Archived && createRepeatEditor is { } createEditor)
        {
            if (repeat is null)
            {
                repeat = createEditor(task);
                repeat.Edited += () => EditChanged?.Invoke();
            }
            if (repeat.Parent is Panel previousBody) previousBody.Children.Remove(repeat);
            body.Children.Add(repeat);
        }
        body.Children.Add(uses);
        detail.Child = body;
    }

    private Expander UsesPreview(Guid taskId)
    {
        var uses = library.UsesThrough(taskId, today()).ToArray();
        var count = Text($"已编排 {uses.Sum(use => use.Count)} 次", true);
        count.Margin = new Thickness(8, 0, 0, 0);
        var label = Text("记录");
        label.Margin = new Thickness(0);
        var details = new Expander
        {
            Name = "JournalLibraryTaskUses",
            Header = new StackPanel { Orientation = Orientation.Horizontal, Children = { label, count } }
        };
        AutomationProperties.SetName(details, $"记录，{count.Text}");
        details.Expanded += (_, e) =>
        {
            if (e.Source != details) return;
            usesExpanded = true;
            if (details.Content is not null) return;
            var dates = new StackPanel();
            var counts = uses.ToLookup(use => (Date: use.Range.Start, use.Period));
            var records = library.HarvestsByTask[taskId].ToLookup(entry => (entry.Date, entry.Period));
            var sources = counts.Select(group => group.Key).Union(records.Select(group => group.Key));
            foreach (var source in sources.OrderByDescending(key => key.Date).ThenBy(key => key.Period?.Kind))
            {
                string time = source.Period is PeriodKey period ? period.Kind switch
                {
                    PeriodKind.Week => $"{period.Year} 年第 {period.Unit} 周",
                    PeriodKind.Month => $"{period.Year} 年 {period.Unit} 月",
                    _ => $"{period.Year} 年"
                } : $"{source.Date:yyyy-MM-dd}";
                int times = counts[source].Sum(use => use.Count);
                var date = Text(times > 1 ? $"{time} · {times} 次" : time, true);
                if (source.Period is PeriodKey key)
                    date.ToolTip = $"{key.Range().Start:yyyy-MM-dd} 至 {key.Range().End:yyyy-MM-dd}";
                var entry = new StackPanel { Children = { date } };
                foreach (var record in records[source])
                {
                    if (record.Record.Text.Length == 0) continue;
                    var content = Text("");
                    HarvestTextBox.ShowSaved(content, record.Record.Text, record.Record.Fields);
                    content.Margin = new Thickness(8, 0, 0, 4);
                    entry.Children.Add(content);
                }
                dates.Children.Add(entry);
            }
            if (dates.Children.Count == 0) dates.Children.Add(Text("暂无记录", true));
            details.Content = new ScrollViewer
            {
                MaxHeight = 144, Margin = new Thickness(4, 0, 0, 0), Content = dates,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
        };
        details.Collapsed += (_, _) => usesExpanded = false;
        details.IsExpanded = usesExpanded;
        return details;
    }

    private async Task BeginEditingAsync(LibraryTask task, TextBox field)
    {
        if (!await CommitRepeatAsync()) return;
        editing = task;
        titleEdit.Text = task.Name;
        noteEdit.Text = task.Description;
        detail.Child = editor;
        detail.UpdateLayout();
        field.Focus();
    }

    public async Task<bool> CommitEditAsync(bool save = false)
    {
        if (!await CommitRepeatAsync(save)) return false;
        if (editing is not { } original) return true;
        var updated = original with { Name = titleEdit.Text.Trim(), Description = noteEdit.Text.Trim() };
        if (updated != original)
        {
            var choice = save ? SettingsLeaveChoice.Save : SettingsLeaveDialog.Ask(Window.GetWindow(this), "任务资料");
            if (choice == SettingsLeaveChoice.KeepEditing ||
                choice == SettingsLeaveChoice.Save && !await saveTask(original, updated)) return false;
        }
        editing = null;
        Select(FindSelection(selectedRow) ?? rows.FirstOrDefault());
        EditChanged?.Invoke();
        return true;
    }

    private async Task<bool> CommitRepeatAsync(bool save = false)
    {
        if (repeat is not { HasChanges: true } editor) return true;
        var choice = save ? SettingsLeaveChoice.Save : SettingsLeaveDialog.Ask(Window.GetWindow(this), "重复安排");
        if (choice == SettingsLeaveChoice.Save) return await editor.SaveAsync();
        if (choice == SettingsLeaveChoice.KeepEditing) return false;
        editor.Restore();
        return true;
    }

    private static DatePicker DateField(string label)
    {
        var field = new DatePicker
        {
            Width = 101, Foreground = UiTheme.JournalAccent, SelectedDateFormat = DatePickerFormat.Short,
            Tag = label, ToolTip = label
        };
        AutomationProperties.SetName(field, label);
        return field;
    }

    private static Button SmallButton(string label, string accessibleName)
    {
        var button = Button(label, accessibleName);
        button.MinHeight = 22;
        button.Padding = new Thickness(5, 0, 5, 0);
        button.Margin = new Thickness(2, 0, 0, 0);
        return button;
    }
}
