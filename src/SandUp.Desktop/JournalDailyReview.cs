using System.Collections.Immutable;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using SandUp.Application;
using SandUp.Domain;
using static SandUp.Desktop.JournalWidgets;

namespace SandUp.Desktop;

internal sealed class JournalDailyReview : Grid
{
    private const int PointsPerRating = 20;
    private readonly JournalHarvestEditor notes;
    private readonly ComboBox self = new()
    {
        Width = 86, MinHeight = 30, Background = UiTheme.JournalArrangement,
        ItemsSource = new[] { "未评", "1 分", "2 分", "3 分", "4 分", "5 分" }
    };
    private readonly TextBlock assessment = Text("", true);
    private readonly StackPanel score;

    public HarvestTextBox.Draft ReadHarvest() => notes.Read();
    public event Action? Edited;

    public JournalDailyReview(DailyEntry day, bool stackWhenNarrow = false, Button? yesterday = null)
    {
        Name = "JournalDailyReview";
        notes = new JournalHarvestEditor(day.Notes, day.NoteFields, day.Harvests, day.Tasks);
        AutomationProperties.SetName(self, "自我充实度");
        self.SelectedIndex = RatingIndex(day.SelfFulfillment);
        self.SelectionChanged += (_, _) => Edited?.Invoke();
        notes.Edited += () => Edited?.Invoke();
        var heading = Heading("每日状态评分");
        const string explanation = "综合分次日显示 · 任务 50% · 番茄钟 25% · 自评 25%";
        heading.ToolTip = explanation;
        AutomationProperties.SetHelpText(heading, explanation);
        ToolTipService.SetInitialShowDelay(heading, 250);
        assessment.Visibility = Visibility.Collapsed;
        score = new StackPanel
        {
            Children = { heading, Text("自我充实度（1–5 分）"), RatingControls(self), assessment }
        };
        if (yesterday is not null) score.Children.Add(yesterday);
        ColumnDefinitions.Add(new ColumnDefinition());
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        ColumnDefinitions.Add(new ColumnDefinition());
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        SetColumn(score, 2);
        Children.Add(notes);
        Children.Add(score);
        if (stackWhenNarrow) SizeChanged += (_, e) =>
        {
            bool narrow = e.NewSize.Width < 290;
            SetColumnSpan(notes, narrow ? 3 : 1);
            SetColumnSpan(score, narrow ? 3 : 1);
            SetColumn(score, narrow ? 0 : 2);
            SetRow(score, narrow ? 1 : 0);
            score.Margin = narrow ? new Thickness(0, 8, 0, 0) : new Thickness(0);
        };
    }

    public bool HasChanges(DailyEntry day) =>
        self.SelectedIndex != RatingIndex(day.SelfFulfillment) || notes.HasChanges(day.Notes, day.NoteFields, day.Harvests);

    public int? ReadSelfFulfillment(int? previousPoints)
    {
        if (self.SelectedIndex <= 0) return null;
        return self.SelectedIndex == RatingIndex(previousPoints) ? previousPoints : self.SelectedIndex * PointsPerRating;
    }

    public void ApplySaved(DailyEntry day)
    {
        notes.SetTasks(day.Tasks);
        notes.ApplySaved(day.Notes, day.NoteFields, day.Harvests);
        self.SelectedIndex = RatingIndex(day.SelfFulfillment);
    }

    public void SetTasks(ImmutableArray<JournalItem> tasks) => notes.SetTasks(tasks);

    public void ShowAssessment(DateOnly date, DateOnly today, JournalDay? day = null, bool showUnratedHint = true)
    {
        assessment.Text = day?.Assessment is { } result
            ? $"综合 {result.Total} 分 · 番茄钟 {result.Pomodoro:0.#} · 任务 {result.Tasks:0.#} · 自评 {ToRating(result.SelfFulfillment)}/5"
            : day?.Score is int score ? $"{score} 分"
            : showUnratedHint && date < today ? "填写自我充实度并保存后显示综合分"
            : "";
        assessment.Visibility = assessment.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    public void ShowAssessmentError()
    {
        assessment.Text = "状态评分暂时无法读取。";
        assessment.Visibility = Visibility.Visible;
    }

    internal static int ToRating(int points) => Math.Clamp((points + PointsPerRating / 2) / PointsPerRating, 1, 5);

    private static int RatingIndex(int? points) => points is int saved ? ToRating(saved) : 0;

    private static StackPanel RatingControls(ComboBox input)
    {
        var help = new Button
        {
            Content = "?", Cursor = Cursors.Hand, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0)
        };
        help.SetResourceReference(StyleProperty, "JournalRatingHelpButton");
        AutomationProperties.SetName(help, "自评评分说明");
        const string passing = "3 分 · 琐事缠身／工作尽力但没进展（合格）";
        var criteria = new[]
        {
            "1 分 · 状态差，没工作好也没休息好", "2 分 · 纯休息", passing,
            "4 分 · 工作进展缓慢", "5 分 · 工作进展顺利"
        };
        AutomationProperties.SetHelpText(help, string.Join("。", criteria));
        var content = new StackPanel { MaxWidth = 285 };
        foreach (var criterion in criteria)
        {
            var line = Text(criterion);
            if (criterion == passing)
            {
                line.Foreground = UiTheme.JournalAccent;
                line.FontWeight = FontWeights.SemiBold;
            }
            content.Children.Add(line);
        }
        var card = new Border
        {
            Child = content, Background = UiTheme.JournalPanel, BorderBrush = UiTheme.JournalLine,
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7), Padding = new Thickness(10, 5, 10, 5)
        };
        var guide = new Popup
        {
            Name = "JournalRatingGuide", Child = card, PlacementTarget = help, Placement = PlacementMode.Bottom,
            VerticalOffset = 4, AllowsTransparency = true, Focusable = false
        };
        var closeDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        closeDelay.Tick += (_, _) =>
        {
            closeDelay.Stop();
            if (!help.IsMouseOver && !help.IsKeyboardFocused && !card.IsMouseOver) guide.IsOpen = false;
        };
        help.MouseEnter += (_, _) => Open();
        help.GotKeyboardFocus += (_, _) => Open();
        help.Click += (_, _) => Open();
        help.MouseLeave += (_, _) => DelayClose();
        help.LostKeyboardFocus += (_, _) => DelayClose();
        card.MouseEnter += (_, _) => closeDelay.Stop();
        card.MouseLeave += (_, _) => DelayClose();
        help.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || !guide.IsOpen) return;
            guide.IsOpen = false;
            e.Handled = true;
        };
        help.IsVisibleChanged += (_, _) =>
        {
            if (help.IsVisible) return;
            closeDelay.Stop();
            guide.IsOpen = false;
        };
        return new StackPanel { Orientation = Orientation.Horizontal, Children = { input, help, guide } };

        void Open()
        {
            closeDelay.Stop();
            guide.IsOpen = help.IsVisible;
        }
        void DelayClose()
        {
            closeDelay.Stop();
            closeDelay.Start();
        }
    }
}
