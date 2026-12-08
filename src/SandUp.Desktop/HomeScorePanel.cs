using System.Collections.Immutable;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using SandUp.Application;
using SandUp.Domain;
using static SandUp.Desktop.JournalWidgets;

namespace SandUp.Desktop;

internal sealed class HomeScorePanel : StackPanel
{
    private readonly IJournalStore store;
    private readonly Func<DateOnly, Task> open;
    private readonly TextBox yearInput = Input("热力图年份");
    private readonly TextBlock status = Text("", true);
    private readonly ContentControl graph = new();
    private readonly Button previous = Button("上一年"), next = Button("下一年"), apply = Button("查看年份");
    private JournalCalendar? calendar;
    private int year;
    private DateOnly loadedOn;
    private DateTime nextRefreshUtc;
    private bool loading;

    public HomeScorePanel(IJournalStore store, Func<DateOnly, Task> open)
    {
        this.store = store;
        this.open = open;
        Name = "HomeAnnualHeatmap";
        yearInput.Width = 64;
        var filters = Actions(previous, yearInput, apply, next);
        var legend = Actions();
        int[] starts = [0, 20, 40, 60, 80, 100];
        legend.Children.Add(LegendItem(null, "未评"));
        for (int i = 0; i < starts.Length; i++)
            legend.Children.Add(LegendItem(starts[i], i + 1 == starts.Length ? "100" : $"{starts[i]}–{starts[i + 1] - 1}"));
        Children.Add(Card(Heading("年度热力图"), filters, status, graph, legend));
        previous.Click += async (_, _) => await LoadAsync(year - 1, loadedOn);
        next.Click += async (_, _) => await LoadAsync(year + 1, loadedOn);
        apply.Click += async (_, _) =>
        {
            if (int.TryParse(yearInput.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var targetYear) &&
                targetYear is >= 1 and <= 9999) await LoadAsync(targetYear, loadedOn);
            else SetStatus("请输入 1–9999 的年份。");
        };
        SetFilters(false);
    }

    public Task RefreshAsync(DateOnly date)
    {
        if (loading || (date == loadedOn && DateTime.UtcNow < nextRefreshUtc)) return Task.CompletedTask;
        bool followCurrentYear = year == 0 || year == loadedOn.Year;
        return LoadAsync(followCurrentYear ? date.Year : year, date);
    }

    public void Invalidate() => nextRefreshUtc = default;

    private async Task LoadAsync(int targetYear, DateOnly date)
    {
        if (loading) return;
        loading = true;
        SetFilters(false);
        if (calendar is null) SetStatus("正在读取…");
        try
        {
            var key = new PeriodKey(PeriodKind.Year, targetYear, 1);
            var data = await store.ReadCalendarAsync(key.Range());
            var select = targetYear == date.Year ? date : key.Range().Start;
            if (year != targetYear || date != loadedOn || calendar is null || !SameDays(calendar.Days, data.Days))
                graph.Content = new ScoreHeatmapControl(data.Days, select, open);
            year = targetYear;
            calendar = data;
            yearInput.Text = key.Key;
            SetStatus("");
        }
        catch (Exception error) { ErrorLog.Report("home.heatmap", error); SetStatus("热力图暂不可用，请重试。"); }
        finally
        {
            loadedOn = date;
            nextRefreshUtc = DateTime.UtcNow.AddSeconds(30);
            loading = false;
            SetFilters(true);
        }
    }

    private static bool SameDays(ImmutableArray<JournalDay> first, ImmutableArray<JournalDay> second) =>
        first.Length == second.Length && first.Zip(second).All(pair => SameDay(pair.First, pair.Second));

    private static bool SameDay(JournalDay first, JournalDay second) =>
        first.Date == second.Date && first.LegacyScore == second.LegacyScore && first.Assessment == second.Assessment &&
        first.WorkMs == second.WorkMs && first.CheckedHabits.SequenceEqual(second.CheckedHabits);

    private void SetFilters(bool enabled)
    {
        yearInput.IsEnabled = apply.IsEnabled = enabled;
        previous.IsEnabled = enabled && year > 1;
        next.IsEnabled = enabled && year is > 0 and < 9999;
    }

    private void SetStatus(string message)
    {
        status.Text = message;
        status.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
    }

    private static StackPanel LegendItem(int? value, string name)
    {
        var sample = new Border
        {
            Width = 10, Height = 10, Background = ScoreHeatmapControl.ColorFor(value), CornerRadius = new CornerRadius(2),
            Margin = new Thickness(0, 0, 4, 0)
        };
        return new StackPanel
        {
            Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 9, 0), Children = { sample, Text(name, true) }
        };
    }
}
