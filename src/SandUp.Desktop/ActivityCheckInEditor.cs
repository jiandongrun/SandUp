using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SandUp.Application;
using SandUp.Domain;

namespace SandUp.Desktop;

internal sealed class ActivityCheckInEditor : StackPanel
{
    private readonly Dictionary<string, CheckBox> choices = new();
    private readonly TextBox description = new()
    {
        MaxHeight = 80, TextWrapping = TextWrapping.Wrap,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };
    private readonly ActivityRecoveryEditor recovery = new();
    private readonly TextBlock feedback = new() { Foreground = UiTheme.Warning, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    private readonly TextBlock preview = new() { Foreground = UiTheme.Green, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
    private readonly CheckBox? saveToCatalog;
    private ReminderLevels? previewLevels;

    public ActivityCheckInEditor(IReadOnlyList<ActivityDefinition> activities,
        IReadOnlyList<ActivityReport>? existing = null, double choiceSize = 15, bool allowSaveToCatalog = false)
    {
        var saved = (existing ?? []).ToDictionary(report => report.ActivityId);
        var knownIds = activities.Select(activity => activity.ActivityId).ToHashSet();
        var options = activities.Select(activity => (activity.ActivityId, activity.DisplayName))
            .Concat(saved.Values.Where(report => !knownIds.Contains(report.ActivityId)).Select(report => (report.ActivityId, report.Name)))
            .OrderBy(activity => activity.ActivityId == "other");
        foreach (var (activityId, displayName) in options)
        {
            var report = saved.GetValueOrDefault(activityId);
            var name = activityId != "other" && report is not null ? report.Name : displayName;
            var choice = new CheckBox
            {
                Content = new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap, MaxWidth = 290 },
                Tag = activityId, IsChecked = report is not null, FontSize = choiceSize, Margin = new Thickness(0, 5, 0, 5)
            };
            AutomationProperties.SetName(choice, name);
            choices.Add(activityId, choice);
            Children.Add(choice);
        }
        if (!choices.TryGetValue("other", out var other)) return;

        var label = new Label { Content = "活动描述", Target = description, Padding = new Thickness(0, 0, 0, 4) };
        AutomationProperties.SetName(description, "活动描述");
        AutomationProperties.SetLabeledBy(description, label);
        AutomationProperties.SetLiveSetting(feedback, AutomationLiveSetting.Polite);
        var otherFields = new StackPanel
        {
            Margin = new Thickness(14, 4, 0, 8), MaxWidth = 340,
            Children =
            {
                label, description,
                new TextBlock
                {
                    Text = "耐久度恢复值（0–100，至少填一项）", Foreground = UiTheme.Muted,
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0)
                },
                recovery, feedback, preview
            }
        };
        if (allowSaveToCatalog)
        {
            saveToCatalog = new CheckBox
            {
                Content = "同时保存为常用活动", Margin = new Thickness(0, 10, 0, 4),
                ToolTip = "确认本轮后加入「设置 → 休息活动」，下次可以直接勾选。"
            };
            AutomationProperties.SetName(saveToCatalog, "同时保存为常用活动");
            saveToCatalog.Unchecked += (_, _) => feedback.Visibility = Visibility.Collapsed;
            otherFields.Children.Insert(otherFields.Children.IndexOf(feedback), saveToCatalog);
        }
        if (saved.TryGetValue("other", out var savedOther))
        {
            description.Text = savedOther.DisplayName ?? "";
            if (savedOther.Recovery is { } values) recovery.Load(values);
        }
        Children.Add(otherFields);
        void ToggleDetails()
        {
            otherFields.Visibility = other.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
            RefreshOtherPreview();
        }
        other.Checked += (_, _) => ToggleDetails();
        other.Unchecked += (_, _) => ToggleDetails();
        otherFields.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler((_, _) =>
        {
            feedback.Visibility = Visibility.Collapsed;
            RefreshOtherPreview();
        }));
        ToggleDetails();
    }

    public CheckBox Choice(string activityId) => choices[activityId];

    public bool TryRead(out string[] selected, out OtherActivityDetails? other)
    {
        selected = choices.Where(choice => choice.Value.IsChecked == true).Select(choice => choice.Key).ToArray();
        other = null;
        if (!selected.Contains("other")) return true;
        if (!RestActivityOption.HasText(description.Text, OtherActivityDetails.MaxDescriptionLength))
            return Invalid(description, $"请填写活动描述，最多 {OtherActivityDetails.MaxDescriptionLength} 个字。");
        bool save = saveToCatalog?.IsChecked == true;
        if (save && !RestActivityOption.HasText(description.Text, RestActivityOption.MaxNameLength))
            return Invalid(description, $"常用活动名称最多 {RestActivityOption.MaxNameLength} 个字，请缩短描述。");
        if (!recovery.TryRead(true, out var values, out var input, out var error)) return Invalid(input!, error);
        other = new(description.Text.Trim(), values) { SaveToCatalog = save };
        feedback.Visibility = Visibility.Collapsed;
        return true;
    }

    public void ShowOtherPreview(ReminderLevels levels)
    {
        previewLevels = levels;
        RefreshOtherPreview();
    }

    private bool Invalid(TextBox input, string message)
    {
        feedback.Text = message;
        feedback.Visibility = Visibility.Visible;
        input.Focus();
        input.BringIntoView();
        return false;
    }

    private void RefreshOtherPreview()
    {
        preview.Visibility = Visibility.Collapsed;
        if (choices.GetValueOrDefault("other")?.IsChecked != true || previewLevels is not { } levels ||
            !recovery.TryRead(true, out var values, out _, out _) || values == default) return;
        var restored = levels.Restore(values);
        preview.Text = "此活动恢复后 " + string.Join("  ·  ", BodyPartDisplay.Order.Where(part => values.For(part) > 0)
            .Select(part => $"{BodyPartDisplay.Name(part)} {restored.For(part):0.#}/100"));
        preview.Visibility = Visibility.Visible;
    }
}
