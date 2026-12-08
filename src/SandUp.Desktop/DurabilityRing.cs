using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SandUp.Desktop;

internal sealed class DurabilityRing : ProgressBar
{
    public DurabilityRing() => Template = new ControlTemplate(typeof(ProgressBar));

    protected override void OnValueChanged(double oldValue, double newValue)
    {
        base.OnValueChanged(oldValue, newValue);
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawing)
    {
        base.OnRender(drawing);
        const double stroke = 2.25;
        var center = new Point(ActualWidth / 2, ActualHeight / 2);
        var radius = Math.Min(center.X, center.Y) - stroke;
        if (radius <= 0) return;
        drawing.DrawEllipse(null, new Pen(Background, stroke), center, radius, radius);
        if (Value <= Minimum) return;

        var pen = new Pen(Foreground, stroke) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        if (Value >= Maximum)
        {
            drawing.DrawEllipse(null, pen, center, radius, radius);
            return;
        }
        var fraction = (Value - Minimum) / (Maximum - Minimum);
        var angle = fraction * Math.Tau;
        var end = new Point(center.X + radius * Math.Sin(angle), center.Y - radius * Math.Cos(angle));
        var arc = new StreamGeometry();
        using (var path = arc.Open())
        {
            path.BeginFigure(new Point(center.X, center.Y - radius), false, false);
            path.ArcTo(end, new Size(radius, radius), 0, fraction > .5, SweepDirection.Clockwise, true, false);
        }
        drawing.DrawGeometry(null, pen, arc);
    }
}
