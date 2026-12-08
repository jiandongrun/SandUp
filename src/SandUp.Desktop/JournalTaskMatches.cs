using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using SandUp.Domain;
using static SandUp.Desktop.JournalWidgets;

namespace SandUp.Desktop;

internal sealed class JournalTaskMatches : DockPanel
{
    private sealed record Choice(LibraryTask Task, string Label);
    private readonly ComboBox matches = new() { DisplayMemberPath = nameof(Choice.Label), MinWidth = 60 };
    private readonly Action<LibraryTask> use;
    private readonly Button primary;
    private int exactCount;
    private readonly Action refresh;

    public JournalTaskMatches(TextBox input, Func<IEnumerable<LibraryTask>> candidates, Func<string, bool> hasName, Action<LibraryTask> use,
        Button primary, string createLabel, Action create, string reuseLabel = "使用已有")
    {
        this.use = use;
        this.primary = primary;
        Visibility = Visibility.Collapsed;
        AutomationProperties.SetName(matches, "匹配的已有任务");
        var pick = Button(reuseLabel, "使用选中的已有任务");
        pick.Margin = new Thickness(4, 0, 0, 0);
        var conflict = Text("已有同名任务，无法在这里添加。", true);
        var selection = new DockPanel();
        SetDock(pick, Dock.Right);
        selection.Children.Add(pick);
        selection.Children.Add(matches);
        Children.Add(new StackPanel { Children = { selection, conflict } });
        primary.Click += (_, _) => Commit(create);
        matches.SelectionChanged += (_, _) => pick.IsEnabled = matches.SelectedItem is Choice;
        string previousQuery = "";
        refresh = () =>
        {
            var query = input.Text.Trim();
            var selectedId = query == previousQuery ? (matches.SelectedItem as Choice)?.Task.Id : null;
            previousQuery = query;
            var found = query.Length == 0 ? [] : candidates()
                .Where(task => task.Name.Trim().Contains(query, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(task => TaskLibrary.NamesEqual(task.Name, query)).ToArray();
            var names = found.ToLookup(task => task.Name.Trim(), StringComparer.OrdinalIgnoreCase);
            exactCount = names[query].Count();
            bool blocked = query.Length > 0 && exactCount == 0 && hasName(query);
            matches.ItemsSource = found.Select(task => new Choice(task, names[task.Name.Trim()].Skip(1).Any()
                ? $"{task.Name} · {task.Description.Split('\n')[0]} [{task.Id.ToString("N")[..8]}]" : task.Name)).ToArray();
            int previous = Array.FindIndex(found, task => task.Id == selectedId);
            matches.SelectedIndex = exactCount == 1 || found.Length == 1 ? 0 : previous;
            pick.IsEnabled = matches.SelectedItem is Choice;
            selection.Visibility = found.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            conflict.Visibility = blocked ? Visibility.Visible : Visibility.Collapsed;
            Visibility = found.Length > 0 || blocked ? Visibility.Visible : Visibility.Collapsed;
            primary.Content = exactCount > 0 ? reuseLabel : createLabel;
            primary.IsEnabled = query.Length > 0 && !blocked;
        };
        input.TextChanged += (_, _) => Refresh();
        pick.Click += (_, _) => UseSelection();
        Refresh();
    }

    public void Refresh() => refresh();

    private void Commit(Action create)
    {
        if (!primary.IsEnabled) return;
        if (exactCount == 0) create();
        else if (!UseSelection())
        {
            matches.Focus();
            matches.IsDropDownOpen = true;
        }
    }

    public void Confirm() => primary.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    private bool UseSelection()
    {
        if (matches.SelectedItem is not Choice selected) return false;
        use(selected.Task);
        return true;
    }
}
