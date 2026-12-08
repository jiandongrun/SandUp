using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SandUp.Application;
using SandUp.Domain;

namespace SandUp.Desktop;

internal sealed class HomePlanPanel : Border
{
    private const double MinBlockWidth = 9;
    private readonly TextBlock work = new() { Name = "HomeWorkTotal" };
    private readonly TextBlock rest = new() { Name = "HomeRestTotal" };
    private readonly UniformGrid blocks = new() { Name = "PlanProgressBlocks", Rows = 1 };
    private readonly ScrollViewer track;
    private readonly Button reset = new()
    {
        Content = "重置进度", FontSize = 11, Padding = new Thickness(7, 2, 7, 2),
        Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center
    };
    private PlanProgress? displayed;
    private (long WorkMs, long RestMs)? durations;
    private bool compact;

    public event RoutedEventHandler ResetClicked { add => reset.Click += value; remove => reset.Click -= value; }

    public HomePlanPanel()
    {
        Background = UiTheme.Surface;
        BorderBrush = UiTheme.Line;
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(9);
        Padding = new Thickness(8, 5, 8, 5);
        Margin = new Thickness(8, 0, 0, 0);
        VerticalAlignment = VerticalAlignment.Center;
        var totals = new Grid { ToolTip = "按当天已保存的计时累计，每 5 秒刷新。" };
        totals.ColumnDefinitions.Add(new ColumnDefinition());
        totals.ColumnDefinitions.Add(new ColumnDefinition());
        var (workLabel, workDot) = AddTotal(totals, "今日工作", work, UiTheme.Blue, 0);
        var (restLabel, restDot) = AddTotal(totals, "今日休息", rest, UiTheme.Green, 1);

        track = new ScrollViewer
        {
            Content = blocks, Focusable = true, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden
        };
        track.ScrollChanged += (_, args) => { if (args.ViewportWidthChange != 0) FitStrip(); };
        track.PreviewMouseWheel += (_, args) =>
        {
            if (track.ScrollableWidth <= 0) return;
            track.ScrollToHorizontalOffset(track.HorizontalOffset - args.Delta / 2d);
            args.Handled = true;
        };
        var progress = new DockPanel();
        var label = new TextBlock { Text = "计划进度", FontSize = 11, Foreground = UiTheme.Muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 9, 0) };
        DockPanel.SetDock(label, Dock.Left);
        progress.Children.Add(label);
        progress.Children.Add(track);
        var totalsRow = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        DockPanel.SetDock(reset, Dock.Right);
        AutomationProperties.SetName(reset, "重置计划进度");
        ToolTipService.SetShowOnDisabled(reset, true);
        totalsRow.Children.Add(reset);
        totalsRow.Children.Add(totals);
        Child = new StackPanel { Children = { progress, totalsRow } };
        SizeChanged += (_, e) =>
        {
            if (!e.WidthChanged) return;
            compact = e.NewSize.Width < 258;
            workLabel.Text = compact ? "工作" : "今日工作";
            restLabel.Text = compact ? "休息" : "今日休息";
            workLabel.FontSize = restLabel.FontSize = compact ? 10 : 12;
            workLabel.Margin = restLabel.Margin = new Thickness(0, 0, compact ? 2 : 5, 0);
            work.FontSize = rest.FontSize = compact ? 11 : 13;
            workDot.Visibility = restDot.Visibility = label.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            reset.Content = compact ? "重置" : "重置进度";
            reset.FontSize = compact ? 10 : 11;
            reset.Margin = new Thickness(compact ? 3 : 6, 0, 0, 0);
            reset.Padding = compact ? new Thickness(2, 2, 2, 2) : new Thickness(7, 2, 7, 2);
            if (durations is { } day) ShowTotals(day.WorkMs, day.RestMs);
        };
        ShowTotalsLoading();
    }

    public void ShowResetAvailability(AppSnapshot snapshot)
    {
        reset.IsEnabled = snapshot.AllowedCommands.Contains(CommandType.ResetPlanProgress);
        reset.ToolTip = reset.IsEnabled ? "下次从计划开头开始，保留计时记录。" :
            snapshot.Session.Phase == SessionPhase.Idle ? "计划已有进度时可重置。" : "暂停计时或完成本轮后可重置。";
    }

    private static (TextBlock Caption, Border Dot) AddTotal(Grid totals, string label, TextBlock value, Brush accent, int column)
    {
        var row = new DockPanel();
        var dot = new Border { Background = accent, Width = 5, Height = 5, CornerRadius = new CornerRadius(2),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) };
        var caption = new TextBlock { Text = label, Foreground = UiTheme.Muted, FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0) };
        row.Children.Add(dot);
        row.Children.Add(caption);
        value.Foreground = accent;
        value.FontSize = 13;
        value.FontWeight = FontWeights.SemiBold;
        value.VerticalAlignment = VerticalAlignment.Center;
        value.TextTrimming = TextTrimming.CharacterEllipsis;
        AutomationProperties.SetName(value, label);
        row.Children.Add(value);
        Grid.SetColumn(row, column);
        totals.Children.Add(row);
        return (caption, dot);
    }

    public void ShowTotals(long workMs, long restMs)
    {
        durations = (workMs, restMs);
        Show(work, workMs);
        Show(rest, restMs);

        void Show(TextBlock value, long ms)
        {
            var label = Duration(ms, precise: false);
            value.Text = compact ? (ms >= 60_000 ? $"{ms / 60_000}分" : label.Replace(" ", "")) : label;
            value.ToolTip = label;
            AutomationProperties.SetHelpText(value, label);
        }
    }

    public void ShowTotalsLoading() => ShowTotalsStatus("正在读取今日统计…");
    public void ShowTotalsError() => ShowTotalsStatus("今日统计暂不可用，稍后自动重试。");

    private void ShowTotalsStatus(string message)
    {
        durations = null;
        work.Text = rest.Text = "—";
        work.ToolTip = rest.ToolTip = message;
        AutomationProperties.SetHelpText(work, message);
        AutomationProperties.SetHelpText(rest, message);
    }

    public void ShowPlan(PlanProgress? plan)
    {
        if (ReferenceEquals(displayed, plan)) return;
        var sameShape = displayed is not null && plan is not null && plan.Modules.SequenceEqual(displayed.Modules);
        displayed = plan;
        if (plan is null)
        {
            blocks.Children.Clear();
            return;
        }
        if (!sameShape)
        {
            blocks.Children.Clear();
            foreach (var module in plan.Modules)
                blocks.Children.Add(new Border { Height = 10, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(3), Margin = new Thickness(0, 2, 3, 2) });
            blocks.Columns = Math.Max(1, blocks.Children.Count);
            FitStrip();
        }

        for (int i = 0; i < plan.Modules.Count; i++)
        {
            var module = plan.Modules[i];
            var tile = (Border)blocks.Children[i];
            bool completed = i < plan.CompletedCount;
            bool current = plan.HasCurrent && i == plan.CompletedCount;
            bool working = module.Kind == SliceKind.Work;
            var color = working ? UiTheme.Blue : UiTheme.Green;
            tile.Background = completed ? color : working ? UiTheme.Work : UiTheme.Rest;
            tile.BorderBrush = current ? color : Brushes.Transparent;
            var description = $"{(working ? "工作" : "休息")} · {Duration(module.DurationMs)} · {(completed ? "已完成" : current ? "当前模块" : "待完成")}";
            tile.ToolTip = description;
            AutomationProperties.SetName(tile, description);
        }
        AutomationProperties.SetName(track, $"计划进度，显示 {plan.Modules.Count} 个模块，已完成 {plan.CompletedCount} 个。");
        track.ToolTip = plan.HasEarlierModules || plan.HasLaterModules ? "长计划展示当前模块附近的进度。" : null;
        var cursor = Math.Min(plan.CompletedCount, plan.Modules.Count - 1);
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (!ReferenceEquals(displayed, plan) || cursor < 0) return;
            if (cursor == 0) track.ScrollToLeftEnd();
            else if (track.ScrollableWidth > 0)
            {
                var cellWidth = blocks.Width / plan.Modules.Count;
                track.ScrollToHorizontalOffset(Math.Max(0, (cursor + 0.5) * cellWidth - track.ViewportWidth / 2));
            }
        });
    }

    private void FitStrip() => blocks.Width = Math.Max(blocks.Children.Count * MinBlockWidth, track.ViewportWidth);

    private static string Duration(long milliseconds, bool precise = true)
    {
        var time = TimeSpan.FromMilliseconds(milliseconds);
        var parts = new List<string>(3);
        if (time.TotalHours >= 1) parts.Add($"{(long)time.TotalHours} 小时");
        if (time.Minutes > 0) parts.Add($"{time.Minutes} 分");
        if (time.Seconds > 0 && (precise || parts.Count == 0)) parts.Add($"{time.Seconds} 秒");
        return parts.Count == 0 ? "0 分" : string.Join(" ", parts);
    }
}
