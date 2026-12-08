using System.Collections.Immutable;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SandUp.Domain;
using static SandUp.Desktop.JournalWidgets;

namespace SandUp.Desktop;

internal sealed class JournalCompletionList : Grid
{
    private sealed record Row(JournalItem Item, string Path, CheckBox Check, Border Host, Border Mark);

    private readonly StackPanel list = new();
    private readonly Border details = TaskDetailsCard("JournalCompletionDetails");
    private readonly Dictionary<Guid, Row> rows = [];
    private readonly bool inlinePaths;
    private ImmutableArray<JournalItem> items = [];
    private TaskLibrary library = TaskLibrary.Empty;
    private Guid? selected;

    public event Func<JournalItem, bool, Task>? CompletionRequested;

    public JournalCompletionList(bool inlinePaths = false)
    {
        this.inlinePaths = inlinePaths;
        Name = "JournalCompletionList";
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        ColumnDefinitions.Add(new ColumnDefinition());
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var scroll = new ScrollViewer
        {
            Content = list, MaxHeight = 224, VerticalAlignment = VerticalAlignment.Top,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Children.Add(scroll);
        Children.Add(details);
        SetColumn(details, 2);
        SizeChanged += (_, e) =>
        {
            bool narrow = e.NewSize.Width < 290;
            SetColumnSpan(scroll, narrow ? 3 : 1);
            SetColumnSpan(details, narrow ? 3 : 1);
            SetColumn(details, narrow ? 0 : 2);
            SetRow(details, narrow ? 1 : 0);
            details.Margin = narrow ? new Thickness(0, 5, 0, 0) : new Thickness(0);
        };
        Show([]);
    }

    public void Show(ImmutableArray<JournalItem> tasks, TaskLibrary? taskLibrary = null)
    {
        taskLibrary ??= TaskLibrary.Empty;
        if (list.Children.Count > 0 && items.SequenceEqual(tasks) &&
            library.Tasks.SequenceEqual(taskLibrary.Tasks) && library.Links.SequenceEqual(taskLibrary.Links)) return;
        items = tasks;
        library = taskLibrary;
        list.Children.Clear();
        rows.Clear();
        var byId = tasks.ToDictionary(item => item.Id);
        foreach (var (item, depth) in JournalItemTree.OrderTree(tasks))
        {
            var ancestors = JournalItemTree.AncestorNames(item, byId, library);
            var row = MakeRow(item, depth, ancestors, "完成任务 " + JournalItemTree.DisplayPath(item, byId));
            rows.Add(item.Id, row);
            list.Children.Add(row.Host);
        }
        if (tasks.IsEmpty) list.Children.Add(Text("暂无任务", true));
        Select(selected is Guid id && rows.ContainsKey(id) ? id : rows.Values.FirstOrDefault()?.Item.Id);
    }

    private Row MakeRow(JournalItem item, int depth, IReadOnlyList<string> ancestors, string accessibleName)
    {
        var path = string.Join(" | ", ancestors.Reverse());
        var name = TaskName(item.Text, "查看任务详情 " + item.Text);
        if (inlinePaths) SetTaskRowPath(name, item.Text, ancestors);
        else
        {
            var text = (TextBlock)name.Content;
            text.FontWeight = FontWeights.SemiBold;
            if (path.Length > 0)
            {
                var parents = Text(path, true);
                parents.FontSize = 10.5;
                name.Content = null;
                name.Content = new StackPanel { Children = { text, parents } };
                name.ToolTip = $"{path} | {item.Text}";
            }
        }
        name.Click += (_, _) => Select(item.Id);
        var check = CompletionCheck(item, accessibleName);
        var mark = TaskSelectionMark();
        DockPanel.SetDock(check, Dock.Left);
        var host = new Border
        {
            CornerRadius = new CornerRadius(4), Margin = new Thickness(inlinePaths ? 0 : Math.Min(depth, 4) * 6, 0, 0, 2),
            Child = new DockPanel { Children = { mark, check, name } }
        };
        return new(item, path, check, host, mark);
    }

    private CheckBox CompletionCheck(JournalItem item, string accessibleName)
    {
        var check = new CheckBox
        {
            IsChecked = item.Done, Margin = new Thickness(3, 0, 2, 0), VerticalAlignment = VerticalAlignment.Center,
            ToolTip = item.Text
        };
        AutomationProperties.SetName(check, accessibleName);
        check.Click += async (_, _) =>
        {
            bool value = check.IsChecked == true;
            bool restoreFocus = check.IsKeyboardFocused;
            check.IsChecked = item.Done;
            if (CompletionRequested is { } setDone) await setDone(item, value);
            if (restoreFocus && rows.TryGetValue(item.Id, out var current)) current.Check.Focus();
        };
        return check;
    }

    private void Select(Guid? id)
    {
        selected = id;
        foreach (var row in rows.Values)
        {
            bool active = row.Item.Id == id;
            row.Host.Background = active ? UiTheme.JournalTaskSelected : UiTheme.JournalTask;
            row.Mark.Visibility = active ? Visibility.Visible : Visibility.Hidden;
        }
        if (id is not Guid itemId || !rows.TryGetValue(itemId, out var current))
        {
            details.Visibility = Visibility.Collapsed;
            details.Child = null;
            return;
        }
        var path = current.Path.Length > 0 ? Text(current.Path, true) : null;
        var title = TaskDetailTitle("JournalCompletionTitle", Heading(current.Item.Text), path);
        var description = Text(string.IsNullOrWhiteSpace(current.Item.Description) ? "暂无描述" : current.Item.Description, true);
        var scroll = new ScrollViewer { Content = description, MaxHeight = 144, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        details.Child = new StackPanel { Children = { title, Divider(), scroll } };
        details.Visibility = Visibility.Visible;
    }
}
