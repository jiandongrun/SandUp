using System.Collections.Immutable;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using SandUp.Domain;
using static SandUp.Desktop.JournalWidgets;

namespace SandUp.Desktop;

internal sealed class JournalHarvestEditor : StackPanel
{
    private readonly HarvestTextBox overall;
    private readonly ListBox matches = new() { Name = "JournalHarvestTaskChoices" };
    private readonly Popup taskChoices;
    private ImmutableArray<JournalItem> tasks = [];
    private (int Start, int End)? mention;

    public HarvestTextBox.Draft Read() => overall.Read();
    public event Action? Edited;

    public bool HasChanges(string notes, ImmutableArray<HarvestField> fields, ImmutableArray<TaskHarvest> harvests)
    {
        var current = Read();
        return current.Notes != notes || !current.NoteFields.SequenceEqual(fields) || !current.Harvests.SequenceEqual(harvests);
    }

    public JournalHarvestEditor(string notes, ImmutableArray<HarvestField> noteFields, ImmutableArray<TaskHarvest> harvests,
        ImmutableArray<JournalItem> tasks)
    {
        Name = "JournalHarvestEditor";
        overall = new HarvestTextBox("收获记录", MentionLabel);
        overall.Name = "JournalOverallHarvest";
        overall.ToolTip = "输入 @ 选择已编排的任务，按回车退出任务记录";
        matches.SetResourceReference(StyleProperty, "JournalHarvestChoices");
        matches.SetBinding(WidthProperty, new Binding(nameof(ActualWidth)) { Source = overall });
        AutomationProperties.SetName(matches, "选择收获记录对应的任务");
        taskChoices = new Popup
        {
            Name = "JournalHarvestTaskPopup", Child = matches, PlacementTarget = overall,
            Placement = PlacementMode.Top, VerticalOffset = -5, AllowsTransparency = true, Focusable = false
        };
        Children.Add(Heading("收获记录"));
        Children.Add(overall);
        Children.Add(taskChoices);
        SetTasks(tasks);
        ApplySaved(notes, noteFields, harvests);

        AddTextMenu(overall);
        overall.TextChanged += (_, _) =>
        {
            RefreshMatches();
            Edited?.Invoke();
        };
        overall.SelectionChanged += (_, _) => RefreshMatches();
        overall.GotKeyboardFocus += (_, _) => RefreshMatches();
        overall.PreviewKeyDown += (_, e) =>
        {
            if (!taskChoices.IsOpen || matches.Items.Count == 0) return;
            switch (e.Key)
            {
                case Key.Escape:
                    HideMatches();
                    break;
                case Key.Up:
                case Key.Down:
                    matches.SelectedIndex = Math.Clamp(matches.SelectedIndex + (e.Key == Key.Up ? -1 : 1), 0, matches.Items.Count - 1);
                    matches.ScrollIntoView(matches.SelectedItem);
                    break;
                case Key.Enter:
                    SelectTask();
                    break;
                default:
                    return;
            }
            e.Handled = true;
        };
        matches.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject source &&
                ItemsControl.ContainerFromElement(matches, source) is ListBoxItem { Content: JournalItem task })
            {
                matches.SelectedItem = task;
                SelectTask();
                e.Handled = true;
            }
        };
        IsKeyboardFocusWithinChanged += (_, _) =>
        {
            if (!IsKeyboardFocusWithin) HideMatches();
        };
        Unloaded += (_, _) => HideMatches();
    }

    public void SetTasks(ImmutableArray<JournalItem> items)
    {
        ImmutableArray<JournalItem> choices = [.. items.DistinctBy(item => item.TaskId)];
        if (tasks.SequenceEqual(choices)) return;
        tasks = choices;
        overall.RefreshTaskLabels();
        RefreshMatches();
    }

    public void ApplySaved(string notes, ImmutableArray<HarvestField> noteFields, ImmutableArray<TaskHarvest> harvests) =>
        overall.SetContent(new(notes, noteFields, harvests));

    private void RefreshMatches()
    {
        if (!overall.IsKeyboardFocused || !overall.Selection.IsEmpty || PresentationSource.FromVisual(overall) is null)
        {
            HideMatches();
            return;
        }
        var (offset, text) = overall.TextBeforeCaret();
        int start = text.LastIndexOfAny(['@', '＠', '\r', '\n']);
        if (start < 0 || text[start] is not ('@' or '＠'))
        {
            HideMatches();
            return;
        }
        var query = text[(start + 1)..].Trim();
        var found = tasks.Where(task => task.Text.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (found.Length == 0)
        {
            HideMatches();
            return;
        }
        mention = (offset + start, offset + text.Length);
        if (matches.ItemsSource is not JournalItem[] current || !current.SequenceEqual(found))
        {
            var selected = taskChoices.IsOpen ? (matches.SelectedItem as JournalItem)?.TaskId : null;
            matches.ItemsSource = found;
            matches.SelectedIndex = Math.Max(0, Array.FindIndex(found, item => item.TaskId == selected));
        }
        if (taskChoices.IsOpen) return;
        matches.SelectedIndex = 0;
        matches.ScrollIntoView(matches.SelectedItem);
        taskChoices.IsOpen = true;
    }

    private void HideMatches()
    {
        mention = null;
        taskChoices.IsOpen = false;
    }

    private void SelectTask()
    {
        if (mention is not { } token || matches.SelectedItem is not JournalItem task) return;
        HideMatches();
        overall.InsertTask(new(Guid.NewGuid(), task.TaskId, task.Text, ""), token.Start, token.End);
    }

    private string MentionLabel(TaskHarvest record) =>
        "@" + (tasks.FirstOrDefault(item => item.TaskId == record.TaskId)?.Text ?? record.TaskName) + "：";

    private static void AddTextMenu(HarvestTextBox field)
    {
        var menu = new ContextMenu();
        menu.SetResourceReference(StyleProperty, "FloatingContextMenu");
        field.ContextMenu = menu;
        var time = new MenuItem { Header = "加入时间" };
        var number = new MenuItem { Header = "加入数字" };
        menu.Items.Add(time);
        menu.Items.Add(number);
        field.PreviewMouseRightButtonDown += (_, e) =>
        {
            field.Focus();
            var position = field.GetPositionFromPoint(e.GetPosition(field), snapToText: true);
            if (position is not null && !field.KeepCaretForMenu(position) &&
                (field.Selection.IsEmpty || position.CompareTo(field.Selection.Start) < 0 ||
                position.CompareTo(field.Selection.End) >= 0))
                field.Selection.Select(position, position);
        };
        time.Click += (_, _) =>
        {
            var start = field.Selection.Start;
            var end = field.Selection.End;
            if (AskTime(Window.GetWindow(field)) is { } value) field.InsertField(value, start, end);
        };
        number.Click += (_, _) =>
        {
            var start = field.Selection.Start;
            var end = field.Selection.End;
            if (AskNumber(Window.GetWindow(field)) is { } value) field.InsertField(value, start, end);
        };
    }

    private static HarvestField? AskTime(Window owner)
    {
        var hour = Input("小时（00–23）");
        var minute = Input("分钟（00–59）");
        var colon = Text(":");
        colon.VerticalAlignment = VerticalAlignment.Center;
        colon.Margin = new Thickness(4, 0, 4, 0);
        var boxes = new StackPanel { Orientation = Orientation.Horizontal, Children = { Slot(hour), colon, Slot(minute) } };
        return AskField(owner, "加入时间", new StackPanel { Children = { Text("时间（24 小时制）"), boxes } }, () =>
            int.TryParse(hour.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var h) && h is >= 0 and <= 23 &&
            int.TryParse(minute.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var m) && m is >= 0 and <= 59
                ? new HarvestField(0, Time: new(h, m)) : null, hour, minute);

        static Grid Slot(TextBox field)
        {
            field.Width = 46;
            field.MaxLength = 2;
            field.TextAlignment = TextAlignment.Center;
            var placeholder = Text("__", true);
            placeholder.HorizontalAlignment = HorizontalAlignment.Center;
            placeholder.VerticalAlignment = VerticalAlignment.Center;
            placeholder.IsHitTestVisible = false;
            field.TextChanged += (_, _) => placeholder.Visibility = field.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            return new Grid { Children = { field, placeholder } };
        }
    }

    private static HarvestField? AskNumber(Window owner)
    {
        var number = Input("要加入的数字");
        return AskField(owner, "加入数字", number, () => decimal.TryParse(number.Text.Trim(),
            NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
                ? new HarvestField(0, Number: value) : null, number);
    }

    private static HarvestField? AskField(Window owner, string caption, UIElement input, Func<HarvestField?> read,
        params TextBox[] fields)
    {
        var cancel = Button("取消");
        cancel.IsCancel = true;
        var insert = Button("加入");
        insert.IsDefault = true;
        var value = read();
        insert.IsEnabled = value is not null;
        var form = new StackPanel { Children = { input, Actions(cancel, insert) } };
        var dialog = Dialog(owner, caption, form);
        foreach (var field in fields)
            field.TextChanged += (_, _) =>
            {
                value = read();
                insert.IsEnabled = value is not null;
            };
        insert.Click += (_, _) => dialog.DialogResult = true;
        dialog.Loaded += (_, _) => fields[0].Focus();
        return dialog.ShowDialog() == true ? value : null;
    }
}
