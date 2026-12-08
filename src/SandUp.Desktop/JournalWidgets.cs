using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using SandUp.Domain;

namespace SandUp.Desktop;

internal static class JournalWidgets
{
    public static Border TaskDetailsCard(string name) => new()
    {
        Name = name, Background = UiTheme.JournalPanel, BorderBrush = UiTheme.JournalDetailLine,
        BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(9),
        VerticalAlignment = VerticalAlignment.Top
    };

    public static Border TaskSelectionMark()
    {
        var mark = new Border
        {
            Name = "JournalTaskSelectionMark", Background = UiTheme.JournalAccent, Width = 3,
            CornerRadius = new CornerRadius(4, 0, 0, 4), IsHitTestVisible = false, Visibility = Visibility.Hidden
        };
        DockPanel.SetDock(mark, Dock.Left);
        return mark;
    }

    public static Border TaskDetailTitle(string name, UIElement title, TextBlock? path = null)
    {
        var accent = new Border
        {
            Name = "JournalTaskDetailAccent", Width = 3, Height = 16, CornerRadius = new CornerRadius(2),
            Background = UiTheme.JournalAccent, Margin = new Thickness(2, 0, 4, 0), IsHitTestVisible = false
        };
        DockPanel.SetDock(accent, Dock.Left);
        var content = new StackPanel { Children = { new DockPanel { Children = { accent, title } } } };
        if (path is not null)
        {
            path.Margin = new Thickness(12, 0, 3, 4);
            content.Children.Add(path);
        }
        return new Border
        {
            Name = name, Background = UiTheme.JournalDetailHeading, CornerRadius = new CornerRadius(4),
            Padding = new Thickness(5, 0, 5, 0), Child = content
        };
    }

    public static Border TaskHeadingBar(string name, UIElement title, Brush background) => new()
    {
        Name = name, Background = background, CornerRadius = new CornerRadius(5),
        Padding = new Thickness(8, 0, 8, 0), Margin = new Thickness(0, 0, 0, 4), Child = title
    };

    public static TextBlock Text(string text, bool muted = false)
    {
        var label = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 3) };
        label.SetResourceReference(TextBlock.ForegroundProperty, muted ? "ControlMutedBrush" : "ControlTextBrush");
        return label;
    }

    public static TextBlock Heading(string text)
    {
        var label = Text(text);
        label.FontSize = 15;
        label.FontWeight = FontWeights.SemiBold;
        return label;
    }

    public static Border Card(params UIElement[] elements)
    {
        var panel = new StackPanel();
        foreach (var element in elements) panel.Children.Add(element);
        return new Border
        {
            Child = panel, Background = UiTheme.Surface, BorderBrush = UiTheme.Line, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Margin = new Thickness(0, 5, 0, 6), Padding = new Thickness(12, 8, 12, 10)
        };
    }

    public static Border Divider()
    {
        var divider = new Border { Height = 1, Margin = new Thickness(0, 6, 0, 4) };
        divider.SetResourceReference(Border.BackgroundProperty, "ControlLineBrush");
        return divider;
    }

    public static Button ArrangementRemoveButton(string accessibleName, string hint)
    {
        var button = Button("×", accessibleName);
        button.ToolTip = hint;
        button.Padding = new Thickness(4, 1, 4, 1);
        button.MinWidth = 22;
        button.MinHeight = 23;
        return button;
    }

    public static Button Button(string text, string? accessibleName = null)
    {
        var button = new Button
        {
            Content = text, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(0, 2, 5, 2),
            MinHeight = 28, BorderThickness = new Thickness(1)
        };
        button.SetResourceReference(Control.BorderBrushProperty, "ControlLineBrush");
        AutomationProperties.SetName(button, accessibleName ?? text);
        return button;
    }

    public static Button TaskName(string title, string accessibleName)
    {
        var button = Button(title, accessibleName);
        button.Content = new TextBlock { Text = title, TextWrapping = TextWrapping.Wrap };
        button.HorizontalContentAlignment = HorizontalAlignment.Left;
        button.Background = Brushes.Transparent;
        button.BorderBrush = Brushes.Transparent;
        button.BorderThickness = new Thickness(0);
        button.Margin = new Thickness(0);
        button.Padding = new Thickness(3, 1, 3, 1);
        button.MinHeight = 24;
        button.Cursor = Cursors.Hand;
        button.ToolTip = "点击任务名查看描述";
        return button;
    }

    public static void SetTaskRowPath(Button button, string title, IReadOnlyList<string> ancestors)
    {
        const string separator = " ‹ ";
        title = title.ReplaceLineEndings(" ");
        var path = ancestors.Count == 0 ? "" : separator +
            string.Join(separator, ancestors.Select(name => name.ReplaceLineEndings(" ")));
        var label = new TextBlock { TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis };
        label.Inlines.Add(new Run(title) { FontWeight = FontWeights.SemiBold });
        if (path.Length > 0)
            label.Inlines.Add(new Run(path) { Foreground = UiTheme.JournalMuted });
        button.Content = label;
        var fullPath = title + path;
        button.ToolTip = new TextBlock { Text = fullPath, TextWrapping = TextWrapping.Wrap, MaxWidth = 360 };
        AutomationProperties.SetHelpText(button, fullPath);
    }

    public static Button EditTaskPreview(TextBlock text, string label, Action beginEditing)
    {
        var button = TaskName(text.Text, label);
        button.Content = text;
        button.ToolTip = label;
        button.MouseDoubleClick += (_, e) => { e.Handled = true; beginEditing(); };
        button.PreviewKeyDown += (_, e) =>
        {
            if (e.Key is not (Key.Enter or Key.F2 or Key.Space)) return;
            e.Handled = true;
            beginEditing();
        };
        return button;
    }

    public static StackPanel TaskPreview(JournalItem item, int depth, string accessibleName)
    {
        var name = TaskName(item.Text, accessibleName);
        var line = new DockPanel();
        var marker = Text(item.Done ? "✓" : "○", true);
        marker.SetResourceReference(TextBlock.ForegroundProperty, "ControlAccentBrush");
        DockPanel.SetDock(marker, Dock.Left);
        line.Children.Add(marker);
        line.Children.Add(name);
        var row = new StackPanel { Margin = new Thickness(Math.Min(depth, 6) * 12, 1, 0, 1), Children = { line } };
        var note = Text(string.IsNullOrWhiteSpace(item.Description) ? "暂无描述" : item.Description, true);
        note.Margin = new Thickness(21, 0, 2, 4);
        name.Click += (_, _) =>
        {
            if (row.Children.Contains(note)) row.Children.Remove(note);
            else row.Children.Add(note);
        };
        return row;
    }

    public static TextBox Input(string label, string text = "", bool multiline = false)
    {
        var input = new TextBox
        {
            Text = text, Padding = new Thickness(5, 4, 5, 4), MinHeight = multiline ? 76 : 28,
            AcceptsReturn = multiline, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
            VerticalScrollBarVisibility = multiline ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
            MaxHeight = multiline ? 240 : double.PositiveInfinity
        };
        AutomationProperties.SetName(input, label);
        return input;
    }

    public static WrapPanel Actions(params UIElement[] elements)
    {
        var panel = new WrapPanel { Margin = new Thickness(0, 3, 0, 3) };
        foreach (var element in elements) panel.Children.Add(element);
        return panel;
    }

    public static Window Dialog(Window owner, string caption, StackPanel content)
    {
        content.Margin = new Thickness(16);
        var dialog = new Window
        {
            Owner = owner, Title = caption, Icon = AppBranding.WindowIcon, FontFamily = UiTypography.Family,
            Width = 350, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = content
        };
        UiTheme.Apply(dialog);
        UiTheme.ApplyJournalColors(dialog);
        dialog.Background = UiTheme.JournalPanel;
        dialog.Foreground = UiTheme.JournalText;
        return dialog;
    }

    public static string Duration(long milliseconds)
    {
        long minutes = milliseconds / 60000;
        return minutes >= 60 ? $"{minutes / 60} 小时 {minutes % 60} 分" :
            minutes > 0 || milliseconds == 0 ? $"{minutes} 分" : $"{milliseconds / 1000} 秒";
    }
}
