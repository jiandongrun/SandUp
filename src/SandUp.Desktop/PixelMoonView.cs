using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using SandUp.Domain;

namespace SandUp.Desktop;

/// <summary>
/// Renders a crisp 16x16 pixel-art moon with realistic near-side lunar maria,
/// seasonal terminator tilt, perigee/apogee apparent size, and eclipse tinting.
/// </summary>
internal sealed class PixelMoonView : FrameworkElement
{
    private const int GridSize = 16;
    private const double PixelSize = 2.0;
    private const double Center = 7.5;
    private const double BaseRadius = 6.2;

    private static readonly Brush Sky = UiTheme.Paint("#0D141E");

    // Natural silver-ivory lunar surface palette
    private static readonly Brush LitHighlight = UiTheme.Paint("#F5EFE0");
    private static readonly Brush LitMid = UiTheme.Paint("#DED7C4");
    private static readonly Brush LitEdge = UiTheme.Paint("#ABA494");
    private static readonly Brush MariaHighlight = UiTheme.Paint("#BDB7A6");
    private static readonly Brush MariaMid = UiTheme.Paint("#9C9789");
    private static readonly Brush MariaEdge = UiTheme.Paint("#767268");

    // Earthshine dark side
    private static readonly Brush DarkDisc = UiTheme.Paint("#1E2734");
    private static readonly Brush DarkMaria = UiTheme.Paint("#171F2A");
    private static readonly Brush DarkRim = UiTheme.Paint("#2B384A");

    // Coppery-red lunar eclipse palette
    private static readonly Brush EclipseLitHighlight = UiTheme.Paint("#C86A4B");
    private static readonly Brush EclipseLitMid = UiTheme.Paint("#A85038");
    private static readonly Brush EclipseLitEdge = UiTheme.Paint("#7C3828");
    private static readonly Brush EclipseMariaHighlight = UiTheme.Paint("#934733");
    private static readonly Brush EclipseMariaMid = UiTheme.Paint("#773626");
    private static readonly Brush EclipseMariaEdge = UiTheme.Paint("#5A271C");

    private DateOnly date = new(2026, 1, 1);

    public PixelMoonView()
    {
        Width = GridSize * PixelSize;
        Height = GridSize * PixelSize;
        SnapsToDevicePixels = true;
        RenderOptions.SetEdgeMode(this, EdgeMode.Aliased);
        UpdateState();
    }

    public MoonPhase CurrentPhase { get; private set; }

    public DateOnly Date
    {
        get => date;
        set
        {
            if (date == value) return;
            date = value;
            UpdateState();
            InvalidateVisual();
        }
    }

    private void UpdateState()
    {
        var phase = MoonPhase.For(date);
        CurrentPhase = phase;
        var eventSuffix = phase.SpecialEvent is { } evt ? $" · {evt}" : "";
        ToolTip = $"{date:yyyy-MM-dd} · {phase.Name} · 照度 {phase.IlluminationPercent}%（月龄 {phase.AgeDays:0.0} 天）{eventSuffix}";
        AutomationProperties.SetName(this, $"{date:yyyy-MM-dd} 月相 {phase.Name}");
    }

    protected override void OnRender(DrawingContext dc)
    {
        dc.DrawRectangle(Sky, null, new Rect(0, 0, Width, Height));

        double radius = BaseRadius * Math.Clamp(CurrentPhase.RelativeRadius, 0.94, 1.08);
        double elongRad = 2.0 * Math.PI * CurrentPhase.Phase;
        double sx0 = Math.Sin(elongRad);
        double sz = -Math.Cos(elongRad);
        double tilt = CurrentPhase.TerminatorTiltRad;
        double sx = sx0 * Math.Cos(tilt);
        double sy = sx0 * Math.Sin(tilt);
        bool nearNewMoon = CurrentPhase.Illumination < 0.04;

        for (int py = 0; py < GridSize; py++)
        {
            double dy = (py - Center) / radius;
            for (int px = 0; px < GridSize; px++)
            {
                double dx = (px - Center) / radius;
                double r2 = dx * dx + dy * dy;
                if (r2 > 1.0) continue;

                double nz = Math.Sqrt(Math.Max(0.0, 1.0 - r2));
                double dot = dx * sx + dy * sy + nz * sz;
                bool maria = IsMaria(dx, dy);

                bool eclipsedPixel = CurrentPhase.Eclipse switch
                {
                    LunarEclipseKind.Total => true,
                    LunarEclipseKind.Partial => dx + dy * 0.5 > 0.15,
                    _ => false
                };

                Brush brush = dot switch
                {
                    > 0.38 => eclipsedPixel
                        ? (maria ? EclipseMariaHighlight : EclipseLitHighlight)
                        : (maria ? MariaHighlight : LitHighlight),
                    > 0.14 => eclipsedPixel
                        ? (maria ? EclipseMariaMid : EclipseLitMid)
                        : (maria ? MariaMid : LitMid),
                    > 0.02 => eclipsedPixel
                        ? (maria ? EclipseMariaEdge : EclipseLitEdge)
                        : (maria ? MariaEdge : LitEdge),
                    _ => nearNewMoon && r2 > 0.76
                        ? DarkRim
                        : (maria ? DarkMaria : DarkDisc)
                };
                dc.DrawRectangle(brush, null, new Rect(px * PixelSize, py * PixelSize, PixelSize, PixelSize));
            }
        }
    }

    private static bool IsMaria(double dx, double dy)
    {
        // Keep the bright southern highlands clear of dark maria.
        if (dy > 0.45) return false;

        return InEllipse(dx, dy, -0.48, -0.05, 0.30, 0.34) // Oceanus Procellarum
            || InEllipse(dx, dy, -0.22, -0.38, 0.26, 0.23) // Mare Imbrium
            || InEllipse(dx, dy, 0.22, -0.35, 0.20, 0.18)  // Mare Serenitatis
            || InEllipse(dx, dy, 0.36, -0.04, 0.23, 0.18)  // Mare Tranquillitatis
            || InEllipse(dx, dy, 0.58, 0.16, 0.15, 0.15)   // Mare Fecunditatis
            || InEllipse(dx, dy, 0.74, -0.24, 0.11, 0.12)  // Mare Crisium
            || InEllipse(dx, dy, -0.26, 0.30, 0.22, 0.14); // Mare Nubium & Humorum
    }

    private static bool InEllipse(double x, double y, double cx, double cy, double rx, double ry)
    {
        double nx = (x - cx) / rx;
        double ny = (y - cy) / ry;
        return nx * nx + ny * ny <= 1.0;
    }
}
