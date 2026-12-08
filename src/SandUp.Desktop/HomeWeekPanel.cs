using System.Collections.Immutable;
using System.Windows;
using System.Windows.Controls;
using SandUp.Domain;
using static SandUp.Desktop.JournalWidgets;

namespace SandUp.Desktop;

internal sealed class HomeWeekPanel : Border
{
    private readonly Button heading;
    private readonly TextBlock caption;
    private readonly StackPanel list = new();
    private DateOnly focus;
    private PeriodKey? requested;
    private ImmutableArray<JournalItem> shown;

    public HomeWeekPanel(Func<PeriodKey, DateOnly, Task> open)
    {
        Name = "HomeWeekTasks";
        UiTheme.ApplyHomeWeekColors(this);
        Padding = new Thickness(8, 7, 8, 7);
        heading = TaskName("本周任务", "本周任务");
        heading.ToolTip = "打开本周任务编排";
        caption = (TextBlock)heading.Content;
        caption.FontSize = 15;
        caption.FontWeight = FontWeights.SemiBold;
        heading.Click += async (_, _) =>
        {
            if (requested is { } week) await open(week, focus);
        };
        var scroll = new ScrollViewer { Content = list, MaxHeight = 135, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Child = new StackPanel { Children = { TaskHeadingBar("HomeWeekTaskHeading", heading, UiTheme.HomeWeekHeading), scroll } };
        ShowLoading();
    }

    public void SetDate(DateOnly date)
    {
        focus = date;
        var week = PeriodKey.For(PeriodKind.Week, date);
        if (requested == week) return;
        requested = week;
        ShowLoading();
    }

    public void ShowPlan(PeriodPlan plan)
    {
        if (plan.Period != requested || (!shown.IsDefault && shown.SequenceEqual(plan.Goals))) return;
        shown = plan.Goals;
        caption.Text = $"本周任务  {shown.Count(item => item.Done)}/{shown.Length}";
        heading.IsEnabled = true;
        list.Children.Clear();
        if (shown.IsEmpty) list.Children.Add(Text("暂无周任务", true));
        foreach (var (goal, depth) in JournalItemTree.OrderTree(shown))
            list.Children.Add(TaskPreview(goal, Math.Min(depth, 2), "查看周任务 " + goal.Text));
    }

    private void ShowLoading()
    {
        shown = default;
        caption.Text = "本周任务";
        heading.IsEnabled = false;
        list.Children.Clear();
        list.Children.Add(Text("正在读取…", true));
    }
}
