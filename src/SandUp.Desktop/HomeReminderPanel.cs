using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SandUp.Application;
using SandUp.Domain;

namespace SandUp.Desktop;

internal sealed class HomeReminderPanel : Border
{
    internal const double HeadingFontSize = 20;
    private static readonly Brush Ink = UiTheme.Text, Muted = UiTheme.Muted, TodayBrush = UiTheme.Green, HistoryBrush = UiTheme.Blue, Track = UiTheme.Line;
    private const double PartLabelWidth = 48, ScoreColumnWidth = 35;
    private const double SideBySideWidth = 74 + PartLabelWidth + 2 * ScoreColumnWidth;
    private readonly Grid table = new() { MaxWidth = 290 };
    private readonly RowDefinition figureRow = new() { Height = new GridLength(0) };
    private readonly ColumnDefinition figureColumn = new();
    private readonly BodyCompanionFigure figure;
    private readonly TextBlock historyHeader = new() { Text = "历史" };
    private readonly TextBlock status = new() { Foreground = Muted, FontSize = 12, TextWrapping = TextWrapping.Wrap };
    private readonly Dictionary<BodyPart, MetricRow> metrics = [];
    private Popup? guidePopup;
    private readonly DispatcherTimer guideTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private Border? guideTrigger;
    private Window? guideWindow;

    public HomeReminderPanel()
    {
        Name = "HomeDurability";
        Margin = new Thickness(0, 8, 0, 0); Padding = new Thickness(8, 8, 8, 8);
        BorderBrush = UiTheme.Line; BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(12); Background = UiTheme.Surface;
        var content = new StackPanel();
        content.Children.Add(new TextBlock { Text = "耐久度", Foreground = Ink, FontSize = HeadingFontSize, FontWeight = FontWeights.SemiBold });
        status.Margin = new Thickness(0, 5, 0, 0); content.Children.Add(status);
        guideTimer.Tick += (_, _) =>
        {
            guideTimer.Stop();
            if (guideTrigger?.IsMouseOver != true && guidePopup?.Child?.IsMouseOver != true && guideTrigger?.IsKeyboardFocusWithin != true)
                CloseGuide();
        };
        Loaded += (_, _) => { guideWindow = Window.GetWindow(this); if (guideWindow is not null) { guideWindow.PreviewKeyDown += DismissGuideOnEscape; guideWindow.Deactivated += DismissGuideOnDeactivate; } };
        Unloaded += (_, _) => { CloseGuide(); if (guideWindow is not null) { guideWindow.PreviewKeyDown -= DismissGuideOnEscape; guideWindow.Deactivated -= DismissGuideOnDeactivate; } guideWindow = null; };
        IsVisibleChanged += (_, _) => { if (!IsVisible) CloseGuide(); };
        BuildTable();
        figure = new BodyCompanionFigure(table.RowDefinitions);
        Grid.SetRow(figure, 1);
        Grid.SetRowSpan(figure, table.RowDefinitions.Count - 1);
        table.Children.Insert(0, figure);
        table.SizeChanged += (_, e) =>
        {
            if (e.WidthChanged) ArrangeFigure(e.NewSize.Width < SideBySideWidth);
        };
        content.Children.Add(table); Child = content;
        ShowLoading();
    }

    private void ArrangeFigure(bool stacked)
    {
        if (figure.Stacked == stacked) return;
        figureRow.Height = new GridLength(stacked ? 114 : 0);
        figureColumn.Width = stacked ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        Grid.SetRow(figure, stacked ? 0 : 1);
        Grid.SetRowSpan(figure, stacked ? 1 : table.RowDefinitions.Count - 1);
        Grid.SetColumnSpan(figure, stacked ? table.ColumnDefinitions.Count : 1);
        figure.Stacked = stacked;
    }

    private void BuildTable()
    {
        table.Margin = new Thickness(0, 4, 0, 0);
        table.ColumnDefinitions.Add(figureColumn);
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(PartLabelWidth) });
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ScoreColumnWidth) });
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(ScoreColumnWidth) });
        table.RowDefinitions.Add(figureRow);
        table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        AddHeader(new TextBlock { Text = "今日" }, 2); AddHeader(historyHeader, 3);
        int rowIndex = 2;
        foreach (var part in BodyPartDisplay.Order)
        {
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var identity = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            identity.Children.Add(new BodyMetricIcon(part) { Width = 20, Height = 20 });
            identity.Children.Add(new TextBlock { Text = BodyPartDisplay.Name(part), Foreground = Ink, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(3, 0, 0, 0) });
            var trigger = CreateGuideTrigger(part, identity);
            Grid.SetRow(trigger, rowIndex); Grid.SetColumn(trigger, 1); table.Children.Add(trigger);
            var today = new MetricCell(BodyPartDisplay.Name(part) + "今日耐久度", TodayBrush);
            var past = new MetricCell(BodyPartDisplay.Name(part) + "历史耐久度", HistoryBrush);
            Grid.SetRow(today.Container, rowIndex); Grid.SetColumn(today.Container, 2); table.Children.Add(today.Container);
            Grid.SetRow(past.Container, rowIndex); Grid.SetColumn(past.Container, 3); table.Children.Add(past.Container);
            metrics.Add(part, new(today, past)); rowIndex++;
        }
    }

    private Border CreateGuideTrigger(BodyPart part, UIElement identity)
    {
        var trigger = new Border { Child = identity, Background = Brushes.Transparent, Focusable = true };
        AutomationProperties.SetName(trigger, BodyPartDisplay.Name(part) + "休息建议");
        var entry = BodyPartGuide.For(part);
        AutomationProperties.SetHelpText(trigger, $"{entry.Activity} {entry.Risk}");
        KeyboardNavigation.SetIsTabStop(trigger, true);
        trigger.MouseEnter += (_, _) => OpenGuide(trigger, part);
        trigger.MouseLeave += (_, _) => ScheduleGuideClose();
        trigger.GotKeyboardFocus += (_, _) => { trigger.Background = UiTheme.Hover; OpenGuide(trigger, part); };
        trigger.LostKeyboardFocus += (_, _) => { trigger.Background = Brushes.Transparent; ScheduleGuideClose(); };
        return trigger;
    }

    private void OpenGuide(Border trigger, BodyPart part)
    {
        guideTimer.Stop();
        if (guidePopup?.IsOpen == true && guideTrigger == trigger) return;
        CloseGuide();
        guideTrigger = trigger;
        figure.Highlight(part);
        var guide = BodyPartGuide.For(part);
        var content = new StackPanel();
        var heading = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 10) };
        heading.Children.Add(new BodyMetricIcon(part) { Width = 36, Height = 36 });
        heading.Children.Add(new TextBlock { Text = BodyPartDisplay.Name(part), FontSize = 17, FontWeight = FontWeights.SemiBold, Foreground = Ink, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) });
        content.Children.Add(heading);
        static TextBlock Label(string title) => new() { Text = title, FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = Ink, Margin = new Thickness(0, 0, 0, 3) };
        static TextBlock Paragraph(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap, Foreground = Ink, FontSize = 13, LineHeight = 20 };
        var action = new StackPanel();
        action.Children.Add(Label("休息方式"));
        action.Children.Add(Paragraph(guide.Activity));
        content.Children.Add(new Border { Child = action, Background = UiTheme.Rest, CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 7, 10, 8), Margin = new Thickness(0, 0, 0, 10) });
        content.Children.Add(Label("久坐伏案"));
        content.Children.Add(Paragraph(guide.Risk));
        content.Children.Add(new TextBlock { Text = "依据", Foreground = Muted, FontSize = 11, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 9, 0, 0) });
        content.Children.Add(new TextBlock { Text = guide.Evidence, Foreground = Muted, TextWrapping = TextWrapping.Wrap, FontSize = 11, LineHeight = 16 });
        var scroll = new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, MaxHeight = Math.Max(120, SystemParameters.WorkArea.Height - 60) };
        var card = new Border { Child = scroll, Width = 300, MaxWidth = Math.Max(180, SystemParameters.WorkArea.Width - 32), Padding = new Thickness(14), Background = UiTheme.Raised, BorderBrush = UiTheme.Line, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10) };
        TextElement.SetFontFamily(card, UiTypography.Family);
        card.MouseEnter += (_, _) => { if (guidePopup?.Child == card) guideTimer.Stop(); };
        card.MouseLeave += (_, _) => { if (guidePopup?.Child == card) ScheduleGuideClose(); };
        // WPF may keep the old PopupRoot attached until its native window closes.
        guidePopup = new Popup { Placement = PlacementMode.Right, AllowsTransparency = true, StaysOpen = true,
            Child = card, PlacementTarget = trigger };
        Tag = guidePopup;
        guidePopup.IsOpen = true;
    }

    private void ScheduleGuideClose() { guideTimer.Stop(); guideTimer.Start(); }
    private void CloseGuide()
    {
        guideTimer.Stop();
        var closing = guidePopup;
        guidePopup = null;
        guideTrigger = null;
        figure.Highlight(null);
        Tag = null;
        if (closing is not null) closing.IsOpen = false;
    }
    private void DismissGuideOnEscape(object sender, KeyEventArgs e) { if (e.Key == Key.Escape) CloseGuide(); }
    private void DismissGuideOnDeactivate(object? sender, EventArgs e) => CloseGuide();

    private void AddHeader(TextBlock header, int column)
    {
        header.Foreground = Ink;
        header.FontSize = 12;
        header.FontWeight = FontWeights.SemiBold;
        header.HorizontalAlignment = HorizontalAlignment.Center;
        header.Margin = new Thickness(0, 0, 0, 3);
        Grid.SetRow(header, 1);
        Grid.SetColumn(header, column); table.Children.Add(header);
    }

    public void ShowLoading() => ShowMessage("正在读取…");
    public void ShowError() => ShowMessage("耐久度暂不可用。");
    private void ShowMessage(string message) { CloseGuide(); status.Text = message; status.Visibility = Visibility.Visible; table.Visibility = Visibility.Collapsed; }

    public void ShowDays(DateOnly date, IReadOnlyList<DaySummary> days)
    {
        var current = days.FirstOrDefault(day => day.LocalDate == date);
        var levels = current?.Reminder.Levels ?? ReminderLevels.Full;
        var history = current?.Reminder.History ?? ReminderLevels.Full;
        var historyDays = current?.Reminder.HistoryDays ?? 0;
        foreach (var part in BodyPartDisplay.Order)
        {
            metrics[part].Today.Set(levels.For(part));
            metrics[part].History.Set(historyDays == 0 ? null : history.For(part));
        }
        status.Visibility = Visibility.Collapsed; table.Visibility = Visibility.Visible;
        historyHeader.ToolTip = historyDays == 0 ? "此前暂无记录。" : $"此前 {historyDays} 个有记录日的实际结余逐日加权计算。";
    }

    private sealed record MetricRow(MetricCell Today, MetricCell History);
    private sealed class MetricCell
    {
        public Grid Container { get; } = new() { Margin = new Thickness(0, 1, 0, 1), HorizontalAlignment = HorizontalAlignment.Center };
        private readonly ProgressBar bar;
        private readonly TextBlock value = new()
        {
            Foreground = Ink, FontSize = 9.5, FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        public MetricCell(string name, Brush foreground)
        {
            bar = new DurabilityRing { Width = 32, Height = 32, Background = Track, Foreground = foreground };
            AutomationProperties.SetName(bar, name); Container.Children.Add(bar); Container.Children.Add(value);
        }
        public void Set(double? amount)
        {
            bar.Value = amount is double n ? Math.Clamp(n, 0, 100) : 0;
            value.Text = amount is double number ? $"{Math.Clamp(number, 0, 100):0.#}" : "—";
            AutomationProperties.SetHelpText(bar, amount is null ? "无历史记录" : value.Text);
        }
    }
}
