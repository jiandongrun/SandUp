using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using SandUp.Domain;

namespace SandUp.Desktop;

internal sealed class RestActivitySettingsEditor : Border
{
    private sealed class OptionEditor
    {
        private readonly string title;
        private readonly TextBox? name;
        private readonly ActivityRecoveryEditor values = new();
        public Expander Section { get; }

        public OptionEditor(string title, Action? remove = null)
        {
            this.title = title;
            var content = new StackPanel { Margin = new Thickness(6, 2, 0, 8), Children = { values } };
            Section = new Expander
            {
                Header = title, Margin = new Thickness(0, 5, 0, 0), Content = content
            };
            if (remove is null) return;

            name = new TextBox();
            var label = new Label { Content = "活动名称", Target = name, Padding = new Thickness(0, 4, 0, 4) };
            AutomationProperties.SetName(name, title + "的活动名称");
            AutomationProperties.SetLabeledBy(name, label);
            content.Children.Insert(0, label);
            content.Children.Insert(1, name);
            name.TextChanged += (_, _) => Section.Header = string.IsNullOrWhiteSpace(name.Text) ? title : name.Text.Trim();
            var removeButton = new Button
            {
                Content = "移除活动", HorizontalAlignment = HorizontalAlignment.Right,
                Foreground = UiTheme.Danger, Padding = new Thickness(8, 5, 8, 5), Margin = new Thickness(0, 8, 0, 0)
            };
            AutomationProperties.SetName(removeButton, "移除活动");
            removeButton.Click += (_, _) => remove();
            content.Children.Add(removeButton);
        }

        public void BeginEditing()
        {
            Section.IsExpanded = true;
            Section.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
            {
                name?.BringIntoView();
                name?.Focus();
            });
        }

        public IEnumerable<string> EditValues() => name is null ? values.EditValues() : values.EditValues().Prepend(name.Text);

        public void Load(RestActivityOption option)
        {
            if (name is not null) name.Text = option.Name;
            values.Load(option.Recovery);
        }

        public bool TryRead(out RestActivityOption option, out string error)
        {
            option = null!;
            if (name is not null && !RestActivityOption.HasText(name.Text, RestActivityOption.MaxNameLength))
            {
                error = $"活动名称须填写，最多 {RestActivityOption.MaxNameLength} 个字。";
                Section.IsExpanded = true;
                name.Focus();
                return false;
            }
            if (!values.TryRead(false, out var recovery, out var invalid, out error))
            {
                Section.IsExpanded = true;
                invalid!.Focus();
                return false;
            }
            option = new(name?.Text.Trim() ?? title, recovery);
            return true;
        }
    }

    private readonly OptionEditor walk = new(RestActivitySettings.Default.Walk.Name);
    private readonly OptionEditor lookAway = new(RestActivitySettings.Default.LookAway.Name);
    private readonly OptionEditor relax = new(RestActivitySettings.Default.RelaxShouldersHands.Name);
    private readonly StackPanel customOptions = new();
    private readonly List<(Guid Id, OptionEditor Editor)> custom = [];

    public event Action? Edited;

    public RestActivitySettingsEditor()
    {
        Margin = new Thickness(0, 8, 0, 8);
        Padding = new Thickness(14);
        CornerRadius = new CornerRadius(10);
        Background = UiTheme.Surface;
        BorderBrush = UiTheme.Line;
        BorderThickness = new Thickness(1);
        var add = new Button
        {
            Content = "添加活动", Padding = new Thickness(10, 5, 10, 5),
            Foreground = UiTheme.Green, BorderBrush = UiTheme.Line
        };
        AutomationProperties.SetName(add, "添加活动");
        add.Click += (_, _) =>
        {
            var editor = AddCustom(Guid.NewGuid(), new("", default));
            editor.BeginEditing();
            Edited?.Invoke();
        };
        var header = new DockPanel();
        DockPanel.SetDock(add, Dock.Right);
        header.Children.Add(add);
        header.Children.Add(new TextBlock
        {
            Text = "休息活动", FontSize = 18, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center
        });
        Child = new StackPanel
        {
            Children =
            {
                header,
                new TextBlock
                {
                    Text = "恢复值可设为 0–100，自定义活动可改名。保存后可在休息结束时勾选。",
                    TextWrapping = TextWrapping.Wrap, Foreground = UiTheme.Muted, Margin = new Thickness(0, 5, 0, 4)
                },
                walk.Section, lookAway.Section, relax.Section, customOptions
            }
        };
    }

    public IEnumerable<string> EditValues() => walk.EditValues().Concat(lookAway.EditValues()).Concat(relax.EditValues())
        .Concat(custom.SelectMany(item => CustomEditValues(item.Id, item.Editor)));

    public IEnumerable<string> AddSavedActivity(CustomRestActivity activity) =>
        CustomEditValues(activity.Id, AddCustom(activity.Id, activity.Option));

    private static IEnumerable<string> CustomEditValues(Guid id, OptionEditor editor) => editor.EditValues().Prepend(id.ToString("N"));

    public void Load(RestActivitySettings? settings)
    {
        settings ??= RestActivitySettings.Default;
        walk.Load(settings.Walk);
        lookAway.Load(settings.LookAway);
        relax.Load(settings.RelaxShouldersHands);
        custom.Clear();
        customOptions.Children.Clear();
        foreach (var activity in settings.CustomActivities) AddCustom(activity.Id, activity.Option);
    }

    public bool TryRead(out RestActivitySettings settings, out string error)
    {
        settings = RestActivitySettings.Default;
        if (!walk.TryRead(out var walkOption, out error) || !lookAway.TryRead(out var lookOption, out error)
            || !relax.TryRead(out var relaxOption, out error)) return false;
        var customActivities = new List<CustomRestActivity>(custom.Count);
        foreach (var (id, editor) in custom)
        {
            if (!editor.TryRead(out var option, out error)) return false;
            customActivities.Add(new(id, option));
        }
        settings = new(walkOption, lookOption, relaxOption) { CustomActivities = customActivities.AsReadOnly() };
        return true;
    }

    private OptionEditor AddCustom(Guid id, RestActivityOption option)
    {
        void Remove()
        {
            var item = custom.Single(item => item.Id == id);
            custom.Remove(item);
            customOptions.Children.Remove(item.Editor.Section);
            Edited?.Invoke();
        }

        var editor = new OptionEditor("新活动", Remove);
        editor.Load(option);
        custom.Add((id, editor));
        customOptions.Children.Add(editor.Section);
        return editor;
    }
}
