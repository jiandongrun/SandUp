using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SandUp.Domain;
using static SandUp.Desktop.JournalWidgets;

namespace SandUp.Desktop;

internal static class JournalTaskDialog
{
    internal sealed record Result(LibraryTask Task, bool UseExisting);
    private sealed record ParentOption(LibraryTask Task, string Label);

    public static Result? OpenSubtask(Window owner, TaskLibrary library, LibraryTask parent)
    {
        var title = Input("任务名称");
        var note = Input("任务描述", multiline: true);
        const string createLabel = "保存子任务";
        var add = Button(createLabel, "新建子任务");
        add.IsDefault = true;
        add.IsEnabled = false;
        LibraryTask? selected = null;
        var cancel = Button("取消");
        cancel.IsCancel = true;
        var actions = Actions(cancel, add);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var form = new StackPanel
        {
            Children = { Text("父任务 · " + parent.Name, true), Text("任务名称"), title, Text("描述（可留空）"), note, actions }
        };
        var dialog = Dialog(owner, "添加子任务", form);
        var unavailable = library.AncestorsAndSelf([parent.Id]);
        unavailable.UnionWith(library.Children[parent.Id]);
        var matches = new JournalTaskMatches(title, () => library.Tasks.Where(task => !task.Archived && !unavailable.Contains(task.Id)), library.HasName, task =>
        {
            selected = task;
            dialog.DialogResult = true;
        }, add, createLabel, () => dialog.DialogResult = true, reuseLabel: "保存已有子任务");
        form.Children.Insert(3, matches);
        dialog.Loaded += (_, _) => title.Focus();
        if (dialog.ShowDialog() != true) return null;
        return selected is null
            ? new(new LibraryTask(Guid.NewGuid(), title.Text.Trim(), note.Text.Trim()), false)
            : new(selected, true);
    }

    public static LibraryTask? SelectParent(Window owner, TaskLibrary library, LibraryTask child)
    {
        var unavailable = library.DescendantsAndSelf(child.Id);
        var candidates = library.Tasks.Where(task => !task.Archived && !unavailable.Contains(task.Id)).ToArray();
        var names = candidates.ToLookup(task => task.Name.Trim(), StringComparer.OrdinalIgnoreCase);
        var options = candidates.Select(task => new ParentOption(task, names[task.Name.Trim()].Skip(1).Any()
            ? $"{task.Name} · {task.Description.Split('\n')[0]} [{task.Id.ToString("N")[..8]}]" : task.Name)).ToArray();
        var query = Input("搜索父任务");
        var matches = new ComboBox { DisplayMemberPath = nameof(ParentOption.Label), MinHeight = 28 };
        AutomationProperties.SetName(matches, "父任务");
        var empty = Text("没有可选的父任务", true);
        var cancel = Button("取消");
        cancel.IsCancel = true;
        var add = Button("保存父子关系", "加入父任务");
        add.IsDefault = true;
        var actions = Actions(cancel, add);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var form = new StackPanel { Children = { Text("当前任务 · " + child.Name), Text("搜索父任务"), query, matches, empty, actions } };
        var dialog = Dialog(owner, "选择父任务", form);
        query.TextChanged += (_, _) => Refresh();
        matches.SelectionChanged += (_, _) => add.IsEnabled = matches.SelectedItem is ParentOption;
        add.Click += (_, _) => { if (matches.SelectedItem is ParentOption) dialog.DialogResult = true; };
        dialog.Loaded += (_, _) => query.Focus();
        Refresh();
        return dialog.ShowDialog() == true ? (matches.SelectedItem as ParentOption)?.Task : null;

        void Refresh()
        {
            string value = query.Text.Trim();
            var found = options.Where(option => option.Task.Name.Contains(value, StringComparison.OrdinalIgnoreCase)).ToArray();
            var exact = found.Where(option => TaskLibrary.NamesEqual(option.Task.Name, value)).ToArray();
            matches.ItemsSource = found;
            matches.SelectedItem = found.Length == 1 ? found[0] : exact.Length == 1 ? exact[0] : null;
            matches.Visibility = found.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            empty.Visibility = found.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            add.IsEnabled = matches.SelectedItem is ParentOption;
        }
    }

    public static bool ConfirmDelete(Window owner, string name, int placements)
    {
        var cancel = Button("取消");
        cancel.IsCancel = cancel.IsDefault = true;
        var delete = Button("删除任务");
        delete.Foreground = UiTheme.Danger;
        var actions = Actions(cancel, delete);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var message = Text(placements == 0
            ? $"永久删除「{name}」？该任务的重复规则也会删除。子任务和收获记录会保留。"
            : $"「{name}」保存了 {placements} 次编排。永久删除会移除这些编排、完成状态和重复规则。子任务及其编排，以及已写下的收获记录会保留。");
        var dialog = Dialog(owner, "永久删除归档任务", new StackPanel { Children = { message, actions } });
        dialog.Loaded += (_, _) => cancel.Focus();
        cancel.Click += (_, _) => dialog.DialogResult = false;
        delete.Click += (_, _) => dialog.DialogResult = true;
        return dialog.ShowDialog() == true;
    }

    public static bool? ConfirmArchiveDescendants(Window owner, string name, int descendants)
    {
        var cancel = Button("取消");
        cancel.IsCancel = true;
        var onlyThis = Button("仅归档此任务");
        onlyThis.IsDefault = true;
        var include = Button("一并归档");
        var actions = Actions(cancel, onlyThis, include);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var message = Text($"「{name}」下还有 {descendants} 个未归档的子任务。是否一并归档？");
        var dialog = Dialog(owner, "归档任务", new StackPanel { Children = { message, actions } });
        bool includeChildren = false;
        onlyThis.Click += (_, _) => dialog.DialogResult = true;
        include.Click += (_, _) =>
        {
            includeChildren = true;
            dialog.DialogResult = true;
        };
        dialog.Loaded += (_, _) => onlyThis.Focus();
        return dialog.ShowDialog() == true ? includeChildren : null;
    }

}
