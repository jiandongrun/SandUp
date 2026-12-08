using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace SandUp.Desktop;

internal sealed partial class JournalChecklist
{
    private const string TaskDragFormat = "SandUp.JournalPlacement";
    private readonly DispatcherTimer dragHold = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private Row? pressedRow;
    private Point pressOrigin;
    private bool holdReady;
    private Row? draggedRow;
    private Row? highlightedTarget;

    private void EnableReordering()
    {
        dragHold.Tick += (_, _) =>
        {
            dragHold.Stop();
            if (pressedRow is { } row && Mouse.LeftButton == MouseButtonState.Pressed)
            {
                holdReady = true;
                row.Name.Cursor = Cursors.SizeNS;
            }
            else ResetPress();
        };
        Unloaded += (_, _) => ResetPress();

        listScroll.AllowDrop = true;
        listScroll.DragOver += (_, e) =>
        {
            if (!IsCurrentDrag(e)) return;
            double pointerY = e.GetPosition(listScroll).Y;
            const double scrollEdge = 16;
            if (pointerY < scrollEdge) listScroll.LineUp();
            else if (pointerY > listScroll.ActualHeight - scrollEdge) listScroll.LineDown();
            var target = FindDropTarget(e.GetPosition(list));
            HighlightTarget(target);
            e.Effects = target is null ? DragDropEffects.None : DragDropEffects.Move;
            e.Handled = true;
        };
        listScroll.DragLeave += (_, _) => HighlightTarget(null);
        listScroll.Drop += (_, e) =>
        {
            if (!IsCurrentDrag(e)) return;
            var target = FindDropTarget(e.GetPosition(list));
            bool swapped = target is not null && SwapPlacements(draggedRow!.Item.Id, target.Item.Id);
            e.Effects = swapped ? DragDropEffects.Move : DragDropEffects.None;
            e.Handled = true;
        };
    }

    private void EnableDrag(Row row)
    {
        row.Name.PreviewMouseLeftButtonDown += (_, e) =>
        {
            ResetPress();
            pressedRow = row;
            pressOrigin = e.GetPosition(row.Name);
            dragHold.Start();
        };
        row.Name.PreviewMouseLeftButtonUp += (_, _) => ResetPress();
        row.Name.LostMouseCapture += (_, _) => ResetPress();
        row.Name.PreviewMouseMove += (_, e) =>
        {
            if (pressedRow != row || e.LeftButton != MouseButtonState.Pressed) return;
            var distance = e.GetPosition(row.Name) - pressOrigin;
            if (Math.Abs(distance.X) <= SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(distance.Y) <= SystemParameters.MinimumVerticalDragDistance) return;
            bool startDrag = holdReady;
            ResetPress();
            if (!startDrag) return;
            e.Handled = true;
            row.Name.ReleaseMouseCapture();
            draggedRow = row;
            try
            {
                DragDrop.DoDragDrop(row.Name, new DataObject(TaskDragFormat, row.Item.Id.ToString()), DragDropEffects.Move);
            }
            finally
            {
                HighlightTarget(null);
                draggedRow = null;
            }
        };
    }

    private void ResetPress()
    {
        dragHold.Stop();
        pressedRow?.Name.ClearValue(CursorProperty);
        pressedRow = null;
        holdReady = false;
    }

    private bool IsCurrentDrag(DragEventArgs e) =>
        draggedRow is { } row && e.Data.GetData(TaskDragFormat, autoConvert: false) is string id && id == row.Item.Id.ToString();

    private Row? FindDropTarget(Point pointer)
    {
        if (pointer.X < 0 || pointer.X >= list.ActualWidth) return null;
        foreach (var row in rows)
        {
            if (row == draggedRow || row.Host.Parent != list) continue;
            double top = row.Host.TranslatePoint(new Point(), list).Y;
            if (pointer.Y >= top && pointer.Y < top + row.Host.ActualHeight + row.Host.Margin.Bottom)
                return row;
        }
        return null;
    }

    private void HighlightTarget(Row? row)
    {
        if (highlightedTarget == row) return;
        if (highlightedTarget is { } previous) previous.Host.BorderBrush = Brushes.Transparent;
        highlightedTarget = row;
        if (row is not null) row.Host.BorderBrush = UiTheme.JournalAccent;
    }

    internal bool SwapPlacements(Guid sourceId, Guid targetId)
    {
        int source = rows.FindIndex(row => row.Item.Id == sourceId && row.Host.Parent == list);
        int target = rows.FindIndex(row => row.Item.Id == targetId && row.Host.Parent == list);
        if (source < 0 || target < 0 || source == target) return false;

        var moved = rows[source];
        (rows[source], rows[target]) = (rows[target], moved);
        Select(moved);
        Rebuild();
        Submit();
        return true;
    }
}
