using System.Collections.Immutable;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using SandUp.Application;
using SandUp.Domain;

namespace SandUp.Desktop;

internal sealed class ScoreHeatmapControl : ScrollViewer
{
    private static readonly IReadOnlyDictionary<int, Brush> Colors = JournalScore.Levels.ToDictionary(level => level.Value, level => UiTheme.Paint(level.Color));

    internal static Brush ColorFor(int? score) => JournalScore.Band(score) is { } band ? Colors[band.Value] : UiTheme.Line;

    public ScoreHeatmapControl(ImmutableArray<JournalDay> days, DateOnly selected, Func<DateOnly, Task> open)
    {
        Name = "JournalScoreHeatmap";
        Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/SandUp;component/JournalHeatmapStyles.xaml", UriKind.Relative)
        });
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        var grid = new Grid { Margin = new Thickness(0, 0, 4, 4) };
        Content = grid;
        if (days.IsEmpty) return;
        const double cell = 17;
        var offset = MondayIndex(days[0].Date.DayOfWeek);
        var weeks = (offset + days.Length + 6) / 7;
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
        for (var week = 0; week < weeks; week++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(cell) });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(20) });
        for (var row = 0; row < 7; row++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(cell) });
            AddAt(JournalWidgets.Text("一二三四五六日"[row].ToString(), true), row + 1, 0);
        }
        for (var index = 0; index < days.Length; index++)
        {
            var day = days[index];
            var column = (index + offset) / 7 + 1;
            if (day.Date.Day == 1)
            {
                var month = JournalWidgets.Text($"{day.Date.Month}月", true);
                month.FontSize = 10;
                Grid.SetColumnSpan(month, Math.Min(3, weeks + 1 - column));
                AddAt(month, 0, column);
            }
            var tile = DateButton(day, "", open);
            tile.MinHeight = 0;
            tile.Width = tile.Height = 14;
            tile.Padding = tile.Margin = new Thickness(0);
            tile.BorderBrush = day.Date == selected ? UiTheme.Text : Brushes.Transparent;
            tile.BorderThickness = new Thickness(day.Date == selected ? 2 : 1);
            AddAt(tile, (index + offset) % 7 + 1, column);
        }
        var selectedColumn = (selected.DayNumber - days[0].Date.DayNumber + offset) / 7;
        Loaded += (_, _) => _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            ScrollToHorizontalOffset(Math.Max(0, selectedColumn * cell - ViewportWidth * .7)));
        PreviewMouseWheel += (_, e) =>
        {
            if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) || ScrollableWidth <= 0) return;
            ScrollToHorizontalOffset(HorizontalOffset - e.Delta / 2.0);
            e.Handled = true;
        };

        void AddAt(UIElement element, int row, int column)
        {
            Grid.SetRow(element, row);
            Grid.SetColumn(element, column);
            grid.Children.Add(element);
        }
    }

    internal static Button DateButton(JournalDay day, string label, Func<DateOnly, Task> open)
    {
        var rating = day.Score is int score ? $"{score} 分" : "未评分";
        var date = day.Date.ToString("yyyy-MM-dd");
        var explanation = $"{date} · {rating}\n工作 {JournalWidgets.Duration(day.WorkMs)}";
        if (day.Assessment is { } result)
            explanation += $"\n番茄钟 {result.Pomodoro:0.#} · 任务 {result.Tasks:0.#} · 自评 {JournalDailyReview.ToRating(result.SelfFulfillment)}/5";
        var button = JournalWidgets.Button(label, date + " " + rating);
        button.ToolTip = new TextBlock { Text = explanation, TextWrapping = TextWrapping.Wrap, MaxWidth = 300 };
        button.Tag = day.Date;
        button.Background = ColorFor(day.Score);
        button.Foreground = day.Score is null or 100 ? Brushes.White : UiTheme.Canvas;
        button.Click += async (_, _) => await open(day.Date);
        return button;
    }

    private static int MondayIndex(DayOfWeek day) => ((int)day + 6) % 7;
}
