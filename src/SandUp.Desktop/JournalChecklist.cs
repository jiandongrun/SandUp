using System.Collections.Immutable;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using SandUp.Domain;

namespace SandUp.Desktop;

internal sealed partial class JournalChecklist : StackPanel
{
    private sealed class Row
    {
        public required JournalItem Item { get; set; }
        public required TextBox Title { get; init; }
        public required TextBlock Completion { get; init; }
        public required TextBox Description { get; init; }
        public required Border Host { get; init; }
        public required Border SelectionMark { get; init; }
        public required Button Name { get; init; }
        public required TextBlock DetailsPath { get; init; }
        public required ContentControl Details { get; init; }
        public required StackPanel Preview { get; init; }
    }

    private readonly List<Row> rows = [];
    private readonly StackPanel list = new() { Name = "JournalTaskList" };
    private readonly ScrollViewer listScroll;
    private readonly Border detail = JournalWidgets.TaskDetailsCard("JournalTaskDetails");
    private readonly TextBox input;
    private readonly JournalTaskMatches rootMatches;
    private readonly TextBox subtaskInput;
    private readonly JournalTaskMatches subtaskMatches;
    private readonly Border subtaskHost;
    private readonly string itemName;
    private Row? selected;
    private Guid? activeSubtaskParentId;
    private readonly Dictionary<Guid, string> subtaskDrafts = [];
    private TaskLibrary Library { get; set; }

    public JournalChecklist(ImmutableArray<JournalItem> items, string itemName, TaskLibrary? library = null,
        Border? reference = null, UIElement? extraActions = null)
    {
        Library = library ?? TaskLibrary.Empty;
        this.itemName = itemName;
        AutomationProperties.SetName(this, "任务编排");
        var columns = new Grid();
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
        columns.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        columns.ColumnDefinitions.Add(new ColumnDefinition());
        columns.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        columns.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        columns.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        detail.Visibility = Visibility.Collapsed;
        listScroll = new ScrollViewer
        {
            Name = "JournalTaskListScroll", Content = list, MaxHeight = 224, VerticalAlignment = VerticalAlignment.Top,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        listScroll.PreviewMouseWheel += (_, e) =>
        {
            bool canScroll = e.Delta > 0 ? listScroll.VerticalOffset > 0 : listScroll.VerticalOffset < listScroll.ScrollableHeight;
            if (canScroll) return;
            e.Handled = true;
            RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent });
        };
        EnableReordering();
        subtaskInput = JournalWidgets.Input("新子" + itemName);
        subtaskInput.MinHeight = 24;
        subtaskInput.Padding = new Thickness(5, 2, 5, 2);
        var subtaskAdd = JournalWidgets.Button("添加", "确认添加子" + itemName);
        subtaskAdd.MinHeight = 24;
        subtaskAdd.Padding = new Thickness(7, 2, 7, 2);
        subtaskAdd.Margin = new Thickness(4, 0, 0, 0);
        var subtaskCancel = JournalWidgets.Button("取消", "取消添加子" + itemName);
        subtaskCancel.MinHeight = 24;
        subtaskCancel.Padding = new Thickness(6, 2, 6, 2);
        subtaskCancel.Margin = new Thickness(4, 0, 0, 0);
        var subtaskActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Children = { subtaskAdd, subtaskCancel }
        };
        var subtaskDock = new DockPanel();
        DockPanel.SetDock(subtaskActions, Dock.Right);
        subtaskDock.Children.Add(subtaskActions);
        subtaskDock.Children.Add(subtaskInput);
        subtaskMatches = new JournalTaskMatches(subtaskInput, () => Candidates(activeSubtaskParentId), HasName,
            task => Reuse(task, activeSubtaskParentId, subtaskInput), subtaskAdd, "添加", CommitSubtask);
        subtaskHost = new Border
        {
            BorderBrush = UiTheme.JournalLine,
            BorderThickness = new Thickness(1.5, 0, 0, 0),
            Padding = new Thickness(6, 0, 0, 0),
            Child = new StackPanel { Children = { subtaskDock, subtaskMatches } }
        };

        void CommitSubtask()
        {
            if (activeSubtaskParentId is not Guid parentId || string.IsNullOrWhiteSpace(subtaskInput.Text)) return;
            var created = new JournalItem(Guid.NewGuid(), subtaskInput.Text.Trim(), ParentId: parentId);
            rows.Insert(IndexAfterSubtree(parentId), CreateRow(created));
            subtaskInput.Clear();
            Rebuild();
            subtaskInput.Focus();
            Submit();
        }
        void CancelSubtask()
        {
            subtaskInput.Clear();
            activeSubtaskParentId = null;
            Rebuild();
            Edited?.Invoke();
        }
        subtaskCancel.Click += (_, _) => CancelSubtask();
        subtaskInput.TextChanged += (_, _) =>
        {
            if (activeSubtaskParentId is Guid parent)
            {
                if (subtaskInput.Text.Length == 0) subtaskDrafts.Remove(parent);
                else subtaskDrafts[parent] = subtaskInput.Text;
            }
            Edited?.Invoke();
        };
        subtaskInput.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                e.Handled = true;
                subtaskMatches.Confirm();
            }
            else if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CancelSubtask();
            }
        };

        input = JournalWidgets.Input("新" + itemName);
        input.MinHeight = 26;
        input.Padding = new Thickness(5, 3, 5, 3);
        var add = JournalWidgets.Button("添加" + itemName);
        add.Margin = new Thickness(5, 0, 0, 0);
        add.Padding = new Thickness(8, 3, 8, 3);
        add.MinHeight = 26;

        void AddInput()
        {
            if (string.IsNullOrWhiteSpace(input.Text)) return;
            rows.Add(CreateRow(new(Guid.NewGuid(), input.Text.Trim())));
            input.Clear();
            Rebuild();
            input.Focus();
            Submit();
        }
        rootMatches = new JournalTaskMatches(input, () => Candidates(null), HasName, task => Reuse(task, null, input),
            add, "添加" + itemName, AddInput);
        input.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            rootMatches.Confirm();
        };
        input.TextChanged += (_, _) => Edited?.Invoke();
        var bar = new DockPanel { Name = "JournalTaskAddRow" };
        DockPanel.SetDock(add, Dock.Right);
        bar.Children.Add(add);
        bar.Children.Add(input);
        var heading = JournalWidgets.TaskHeadingBar("JournalTaskHeading", JournalWidgets.Heading("任务编排"), UiTheme.JournalHeading);
        var actions = new StackPanel
        {
            Margin = new Thickness(0, 8, 0, 0), VerticalAlignment = VerticalAlignment.Top,
            Children = { bar, rootMatches }
        };
        if (extraActions is not null) actions.Children.Add(extraActions);
        Grid.SetColumnSpan(heading, 3);
        Grid.SetRow(listScroll, 1);
        Grid.SetRow(detail, 1);
        Grid.SetRow(actions, 2);
        Grid.SetColumn(detail, 2);
        columns.Children.Add(heading);
        columns.Children.Add(listScroll);
        columns.Children.Add(actions);
        columns.Children.Add(detail);
        if (reference is not null)
        {
            reference.Margin = actions.Margin;
            Grid.SetRow(reference, 2);
            Grid.SetColumn(reference, 2);
            columns.Children.Add(reference);
        }
        Children.Add(ArrangementSurface(columns, actions, reference));

        foreach (var item in items)
            rows.Add(CreateRow(item));
        Rebuild();

        bool HasName(string name) => Library.HasName(name) || rows.Any(row => TaskLibrary.NamesEqual(row.Title.Text, name));

        IEnumerable<LibraryTask> Candidates(Guid? parent)
        {
            var unavailable = Library.UnavailableForPlacement(rows.Select(row => row.Item), parent);
            return Library.Tasks.Where(task => !task.Archived && !unavailable.Contains(task.Id));
        }

        void Reuse(LibraryTask task, Guid? parent, TextBox field)
        {
            int index = parent is Guid parentId ? IndexAfterSubtree(parentId) : rows.Count;
            rows.InsertRange(index, Library.Schedule(task.Id, parent).Select(CreateRow));
            field.Clear();
            Rebuild();
            field.Focus();
            Submit();
        }
    }

    private static Grid ArrangementSurface(Grid columns, StackPanel actions, Border? reference)
    {
        const double padding = 7;
        var surface = new Polygon { Name = "JournalTaskSurface", Fill = UiTheme.JournalArrangement };
        var canvas = new Canvas { IsHitTestVisible = false, Children = { surface } };
        columns.Margin = new Thickness(padding);
        var frame = new Grid { Children = { canvas, columns } };
        (double Right, double Bottom, Point Corner)? previous = null;
        frame.LayoutUpdated += (_, _) =>
        {
            if (frame.ActualWidth <= padding * 2 || frame.ActualHeight <= padding * 2) return;
            double right = frame.ActualWidth;
            double bottom = frame.ActualHeight;
            Point corner = default;
            if (reference is not null)
            {
                var origin = reference.TranslatePoint(new Point(), frame);
                corner = new Point(origin.X - columns.ColumnDefinitions[1].ActualWidth / 2, origin.Y - actions.Margin.Top / 2);
                bottom = actions.TranslatePoint(new Point(0, actions.ActualHeight), frame).Y + padding;
            }
            var bounds = (Right: right, Bottom: bottom, Corner: corner);
            if (previous == bounds) return;
            previous = bounds;
            surface.Points = reference is null
                ? ChamferCorners([new(0, 0), new(right, 0), new(right, bottom), new(0, bottom)])
                : ChamferCorners([new(0, 0), new(right, 0), new(right, corner.Y), corner, new(corner.X, bottom), new(0, bottom)]);
        };
        return frame;
    }

    private static PointCollection ChamferCorners(Point[] corners)
    {
        const double bevel = 7;
        var points = new PointCollection(corners.Length * 2);
        for (int i = 0; i < corners.Length; i++)
        {
            var corner = corners[i];
            var incoming = corners[(i + corners.Length - 1) % corners.Length] - corner;
            var outgoing = corners[(i + 1) % corners.Length] - corner;
            double length = Math.Min(bevel, Math.Min(incoming.Length, outgoing.Length) / 2);
            points.Add(corner + incoming * (length / Math.Max(1, incoming.Length)));
            points.Add(corner + outgoing * (length / Math.Max(1, outgoing.Length)));
        }
        points.Freeze();
        return points;
    }

    public event Action? Edited;
    public event Action? TaskCommitted;
    public event Action<Guid, Guid>? ParentRequested;
    public event Action<Guid, Guid>? UnlinkRequested;

    public void ApplyLibrary(TaskLibrary library)
    {
        Library = library;
        UpdatePaths();
        rootMatches.Refresh();
        subtaskMatches.Refresh();
    }

    private void Submit()
    {
        UpdatePaths();
        Edited?.Invoke();
        TaskCommitted?.Invoke();
    }

    public void ApplySavedItems(ImmutableArray<JournalItem> items)
    {
        bool rebuild = !rows.Select(row => (row.Item.Id, row.Item.ParentId))
            .SequenceEqual(items.Select(item => (item.Id, item.ParentId)));
        var existing = rows.ToDictionary(row => row.Item.Id);
        rows.Clear();
        foreach (var item in items)
        {
            if (!existing.TryGetValue(item.Id, out var row)) row = CreateRow(item);
            row.Item = item;
            if (row.Title.Text != item.Text) row.Title.Text = item.Text;
            if (row.Description.Text != item.Description) row.Description.Text = item.Description;
            UpdateCompletion(row.Completion, item.Done, item.Text);
            rows.Add(row);
        }
        if (rebuild) Rebuild();
        else UpdatePaths();
        if (selected is { } rowSelected) rowSelected.Details.Content = rowSelected.Preview;
    }

    public ImmutableArray<JournalItem> Read()
    {
        if (!string.IsNullOrWhiteSpace(input.Text))
            throw new ArgumentException($"请先点「添加{itemName}」，或清空新增输入框。");
        var pending = rows.FirstOrDefault(row => subtaskDrafts.TryGetValue(row.Item.Id, out var draft) && !string.IsNullOrWhiteSpace(draft));
        if (pending is not null)
            throw new ArgumentException($"请先处理「{pending.Title.Text}」下尚未添加的子{itemName}。");
        return ReadItems();
    }

    public ImmutableArray<JournalItem> ReadItems() =>
        [.. rows.Select(row => row.Item with
        {
            Text = row.Title.Text.Trim(),
            Description = row.Description.Text.Trim()
        })];

    public void SetDraftCompletion(Guid itemId, bool done)
    {
        var row = rows.Single(item => item.Item.Id == itemId);
        row.Item = row.Item with { Done = done };
        UpdateCompletion(row.Completion, done, row.Title.Text);
    }

    private Row CreateRow(JournalItem item)
    {
        var title = JournalWidgets.Input(itemName + "名称", item.Text);
        title.FontSize = 15;
        title.FontWeight = FontWeights.SemiBold;
        title.TextWrapping = TextWrapping.Wrap;
        title.MaxHeight = 92;
        title.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        var done = JournalWidgets.Text("");
        done.Name = "JournalPlacementCompletion";
        done.Width = 15;
        done.Margin = new Thickness(2, 0, 3, 0);
        done.VerticalAlignment = VerticalAlignment.Center;
        done.Foreground = UiTheme.JournalAccent;
        UpdateCompletion(done, item.Done, item.Text);
        var remove = JournalWidgets.ArrangementRemoveButton("从编排中移除 " + item.Text,
            item.Recurring ? "跳过本次" : "从编排中移除");
        remove.Margin = new Thickness(3, 1, 0, 1);
        var panel = new DockPanel();
        var selectionMark = JournalWidgets.TaskSelectionMark();
        DockPanel.SetDock(done, Dock.Left);
        DockPanel.SetDock(remove, Dock.Right);
        panel.Children.Add(selectionMark);
        panel.Children.Add(done);
        panel.Children.Add(remove);
        var name = JournalWidgets.TaskName(item.Text, "任务详情 " + item.Text);
        name.Padding = new Thickness(3, 3, 3, 3);
        panel.Children.Add(name);

        var descBox = JournalWidgets.Input(itemName + "描述 " + item.Text, item.Description, multiline: true);
        descBox.MinHeight = 56;
        descBox.MaxHeight = 180;
        var titlePreview = JournalWidgets.Heading(item.Text);
        titlePreview.Name = "JournalTaskTitlePreview";
        var detailsPath = JournalWidgets.Text("", true);
        detailsPath.Name = "JournalTaskDetailsPath";
        detailsPath.FontSize = 11.5;
        var notePreview = JournalWidgets.Text(string.IsNullOrWhiteSpace(item.Description) ? "暂无描述" : item.Description, true);
        notePreview.Name = "JournalTaskNotePreview";
        var complete = JournalWidgets.Button("完成", "完成编辑任务");
        complete.Margin = new Thickness(0, 6, 0, 0);
        complete.HorizontalAlignment = HorizontalAlignment.Right;
        var editor = new StackPanel
        {
            Children = { title, JournalWidgets.Divider(), descBox, complete }
        };
        var details = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var titleView = JournalWidgets.EditTaskPreview(titlePreview, "双击编辑任务名称", () => BeginEditing(title));
        var noteView = JournalWidgets.EditTaskPreview(notePreview, "双击编辑任务描述", () => BeginEditing(descBox));
        var titleBand = JournalWidgets.TaskDetailTitle("JournalTaskTitleBand", titleView, detailsPath);
        var preview = new StackPanel { Children = { titleBand, JournalWidgets.Divider(), noteView } };
        details.Content = preview;
        void BeginEditing(TextBox field)
        {
            details.Content = editor;
            details.UpdateLayout();
            field.Focus();
        }
        complete.Click += (_, _) =>
        {
            details.Content = preview;
            Submit();
        };
        var host = new Border
        {
            Child = panel, CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 0, 2),
            BorderThickness = new Thickness(1), BorderBrush = Brushes.Transparent
        };
        var row = new Row
        {
            Item = item, Title = title, Description = descBox, Completion = done, Host = host, Name = name,
            SelectionMark = selectionMark, DetailsPath = detailsPath,
            Details = details, Preview = preview
        };
        name.Click += (_, _) => SelectAndCommit();
        EnableDrag(row);
        remove.Click += (_, _) => RemoveRow(row);
        descBox.TextChanged += (_, _) =>
        {
            notePreview.Text = string.IsNullOrWhiteSpace(descBox.Text) ? "暂无描述" : descBox.Text;
            Edited?.Invoke();
        };

        var taskMenu = new ContextMenu
        {
            Placement = PlacementMode.MousePoint, PlacementTarget = host,
            Background = UiTheme.JournalPanel, BorderBrush = UiTheme.JournalLine
        };
        taskMenu.SetResourceReference(StyleProperty, "FloatingContextMenu");
        host.ContextMenu = taskMenu;
        AddMenuAction(taskMenu, "加入父任务", "加入父任务", () => ParentRequested?.Invoke(row.Item.Id, row.Item.TaskId));
        AddMenuAction(taskMenu, "添加子任务", "添加子任务", () => OpenSubtaskComposer(row));
        var detach = AddMenuAction(taskMenu, "离开父任务", "离开父任务", () => UnlinkParent(row));
        detach.Visibility = Visibility.Collapsed;
        taskMenu.Opened += (_, _) =>
        {
            SelectAndCommit();
            detach.Visibility = HasParent(row) ? Visibility.Visible : Visibility.Collapsed;
        };

        title.TextChanged += (_, _) =>
        {
            UpdateCompletion(done, row.Item.Done, title.Text);
            titlePreview.Text = string.IsNullOrWhiteSpace(title.Text) ? "未命名任务" : title.Text;
            AutomationProperties.SetName(name, "任务详情 " + title.Text);
            AutomationProperties.SetName(descBox, itemName + "描述 " + title.Text);
            AutomationProperties.SetName(remove, "从编排中移除 " + title.Text);
            Edited?.Invoke();
        };
        return row;

        void SelectAndCommit()
        {
            bool finish = IsLeavingEdit(row);
            Select(row);
            if (finish) Submit();
        }
    }

    private static void UpdateCompletion(TextBlock indicator, bool done, string title)
    {
        indicator.Text = done ? "✓" : "";
        AutomationProperties.SetName(indicator, $"{(done ? "已完成" : "未完成")} {title}");
    }

    private static MenuItem AddMenuAction(ItemsControl menu, string label, string accessibleName, Action action)
    {
        var entry = new MenuItem { Header = label };
        AutomationProperties.SetName(entry, accessibleName);
        entry.Click += (_, _) => action();
        menu.Items.Add(entry);
        return entry;
    }

    private void OpenSubtaskComposer(Row parent)
    {
        bool finish = IsLeavingEdit(parent);
        Select(parent);
        if (activeSubtaskParentId != parent.Item.Id)
        {
            activeSubtaskParentId = parent.Item.Id;
            var pending = subtaskDrafts.GetValueOrDefault(parent.Item.Id) ?? "";
            if (subtaskInput.Text != pending) subtaskInput.Text = pending;
            else subtaskMatches.Refresh();
            Rebuild();
        }
        subtaskInput.Focus();
        if (finish) Submit();
    }

    private Row? ParentOf(Row row) => row.Item.ParentId is Guid parent ? rows.FirstOrDefault(item => item.Item.Id == parent) : null;

    private bool HasParent(Row row) => row.Item.ParentId is not null || SharedParentOf(row) is not null;

    private void UnlinkParent(Row row)
    {
        if (SharedParentOf(row) is Guid parent)
        {
            UnlinkRequested?.Invoke(parent, row.Item.TaskId);
        }
        else if (row.Item.ParentId is not null)
        {
            row.Item = row.Item with { ParentId = null };
            Rebuild();
            Submit();
        }
    }

    private Guid? SharedParentOf(Row row)
    {
        if (ParentOf(row) is not { } parent) return Library.FirstParent(row.Item.TaskId)?.Id;
        return Library.Children[parent.Item.TaskId].Contains(row.Item.TaskId) ? parent.Item.TaskId : null;
    }

    private bool IsLeavingEdit(Row row) => selected is { } previous && previous != row && previous.Details.Content != previous.Preview;

    private void Select(Row? row)
    {
        if (selected == row) return;
        var previous = selected;
        selected = row;
        if (previous is not null)
        {
            previous.Details.Content = previous.Preview;
            ColorRow(previous);
        }
        detail.Child = row?.Details;
        detail.Visibility = row is null ? Visibility.Collapsed : Visibility.Visible;
        if (row is not null) ColorRow(row);
    }

    private void ColorRow(Row row)
    {
        bool active = row == selected;
        row.Host.Background = active ? UiTheme.JournalTaskSelected : UiTheme.JournalTask;
        row.SelectionMark.Visibility = active ? Visibility.Visible : Visibility.Hidden;
    }

    private void Rebuild()
    {
        int composerIndex = 0;
        if (activeSubtaskParentId is Guid parentId)
        {
            composerIndex = IndexAfterSubtree(parentId);
            if (composerIndex == 0)
            {
                activeSubtaskParentId = null;
                subtaskDrafts.Remove(parentId);
                subtaskInput.Clear();
            }
        }

        list.Children.Clear();
        var parents = rows.Select(row => row.Item.ParentId).OfType<Guid>().ToHashSet();
        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            ColorRow(row);
            if (!parents.Contains(row.Item.Id)) list.Children.Add(row.Host);
            if (composerIndex == i + 1) list.Children.Add(subtaskHost);
        }
        Select(selected is not null && list.Children.Contains(selected.Host) ? selected :
            rows.FirstOrDefault(row => !parents.Contains(row.Item.Id)));
        UpdatePaths();
    }

    private void UpdatePaths()
    {
        var items = rows.ToDictionary(row => row.Item.Id, row => row.Item with
        {
            Text = string.IsNullOrWhiteSpace(row.Title.Text) ? "未命名任务" : row.Title.Text.Trim()
        });
        foreach (var row in rows)
        {
            var item = items[row.Item.Id];
            var ancestors = JournalItemTree.AncestorNames(item, items, Library);
            JournalWidgets.SetTaskRowPath(row.Name, item.Text, ancestors);
            row.DetailsPath.Text = string.Join(" | ", ancestors.Reverse());
            row.DetailsPath.Visibility = ancestors.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private int IndexAfterSubtree(Guid parentId)
    {
        var children = rows.ToLookup(row => row.Item.ParentId);
        var subtree = new HashSet<Guid> { parentId };
        var pending = new Stack<Guid>();
        pending.Push(parentId);
        while (pending.TryPop(out var current))
            foreach (var child in children[current])
                if (subtree.Add(child.Item.Id)) pending.Push(child.Item.Id);
        return rows.FindLastIndex(row => subtree.Contains(row.Item.Id)) + 1;
    }

    private void RemoveRow(Row row)
    {
        rows.Remove(row);
        subtaskDrafts.Remove(row.Item.Id);
        if (activeSubtaskParentId == row.Item.Id)
        {
            activeSubtaskParentId = null;
            subtaskInput.Clear();
        }
        Rebuild();
        Submit();
    }
}
