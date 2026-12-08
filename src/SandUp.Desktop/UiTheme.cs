using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace SandUp.Desktop;

public static class UiTheme
{
    public static Brush Canvas { get; } = Paint("#10151C");
    public static Brush Surface { get; } = Paint("#18212C");
    public static Brush Raised { get; } = Paint("#202C3A");
    public static Brush Field { get; } = Paint("#111922");
    public static Brush Line { get; } = Paint("#334353");
    public static Brush Text { get; } = Paint("#E6EFF6");
    public static Brush Muted { get; } = Paint("#AABCCF");
    public static Brush Blue { get; } = Paint("#8FC1F4");
    public static Brush Green { get; } = Paint("#7BD1AD");
    public static Brush Work { get; } = Paint("#223953");
    public static Brush Rest { get; } = Paint("#1F3B34");
    public static Brush Selected { get; } = Paint("#314B63");
    public static Brush Hover { get; } = Paint("#2B4156");
    public static Brush Warning { get; } = Paint("#F4BD84");
    public static Brush WarningSurface { get; } = Paint("#433326");
    public static Brush Danger { get; } = Paint("#F9A0A5");
    internal static Brush JournalArrangement { get; } = Paint("#1E2326");
    internal static Brush JournalPanel { get; } = Paint("#272E33");
    internal static Brush JournalTask { get; } = Paint("#2E383C");
    internal static Brush JournalHeading { get; } = Paint("#414B50");
    internal static Brush JournalTaskSelected { get; } = Paint("#4F5D4E");
    internal static Brush JournalLine { get; } = Paint("#4F5B58");
    internal static Brush JournalText { get; } = Paint("#E6DCC7");
    internal static Brush JournalMuted { get; } = Paint("#C3CDBB");
    internal static Brush JournalAccent { get; } = Paint("#A7C080");
    internal static Brush JournalDetailHeading { get; } = Paint("#39443E");
    internal static Brush JournalDetailLine { get; } = Paint("#687763");
    internal static Brush JournalReference { get; } = Paint("#2E3942");
    internal static Brush JournalReferenceHeading { get; } = Paint("#3B4956");
    internal static Brush HomeWeekSurface { get; } = Paint("#233442");
    internal static Brush HomeWeekHeading { get; } = Paint("#304B63");
    public static Brush PureWhite { get; } = Paint("#FFFFFF");
    public static Brush CalendarMoonSurface { get; } = Paint("#0D141E");
    public static Brush CalendarMoonBorder { get; } = Paint("#2A3B4E");
    public static Brush CalendarChip { get; } = Paint("#1E2C3B");
    public static Brush CalendarActive { get; } = Paint("#20364D");
    public static Brush CalendarPlanTint { get; } = Paint("#1A342E");
    public static Brush CalendarSelectedToday { get; } = Paint("#244968");
    public static Brush CalendarSelected { get; } = Paint("#274769");
    public static Brush CalendarToday { get; } = Paint("#19312B");

    internal static Brush Paint(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }

    internal static void AddControls(FrameworkElement element)
    {
        element.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("/SandUp;component/DarkControls.xaml", UriKind.Relative)
        });
        SetControlColors(element.Resources, Text, Muted, Raised, Field, Line, Green, Hover, Selected);
    }

    internal static void ApplyJournalColors(FrameworkElement element) =>
        SetControlColors(element.Resources, JournalText, JournalMuted, JournalTask, JournalPanel, JournalLine,
            JournalAccent, JournalHeading, JournalTaskSelected);

    internal static void ApplyHomeWeekColors(FrameworkElement element) =>
        SetControlColors(element.Resources, Text, Muted, Raised, HomeWeekSurface, Line, Blue, Hover, Selected);

    private static void SetControlColors(ResourceDictionary resources, Brush text, Brush muted, Brush raised,
        Brush field, Brush line, Brush accent, Brush hover, Brush selected)
    {
        resources["ControlTextBrush"] = text;
        resources["ControlMutedBrush"] = muted;
        resources["ControlRaisedBrush"] = raised;
        resources["ControlFieldBrush"] = field;
        resources["ControlLineBrush"] = line;
        resources["ControlAccentBrush"] = accent;
        resources["ControlHoverBrush"] = hover;
        resources["ControlSelectedBrush"] = selected;
    }

    internal static void Apply(Window window, bool dim = false)
    {
        window.Background = dim ? Canvas : Surface;
        window.Foreground = Text;
        AddControls(window);
        if (window.WindowStyle != WindowStyle.None)
            window.SourceInitialized += (_, _) => UseDarkCaption(new WindowInteropHelper(window).Handle);
    }

    private static void UseDarkCaption(IntPtr handle)
    {
        const int useDarkMode = 20;
        const int useDarkModeBeforeWindows20H1 = 19;
        int enabled = 1;
        if (DwmSetWindowAttribute(handle, useDarkMode, ref enabled, sizeof(int)) != 0)
            DwmSetWindowAttribute(handle, useDarkModeBeforeWindows20H1, ref enabled, sizeof(int));
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
}

internal sealed class TrayMenuColors : System.Windows.Forms.ProfessionalColorTable
{
    public override System.Drawing.Color ToolStripDropDownBackground => ToColor(UiTheme.Surface);
    public override System.Drawing.Color MenuBorder => ToColor(UiTheme.Line);
    public override System.Drawing.Color MenuItemBorder => ToColor(UiTheme.Hover);
    public override System.Drawing.Color MenuItemSelected => ToColor(UiTheme.Hover);

    internal static System.Drawing.Color ToColor(Brush brush)
    {
        var color = ((SolidColorBrush)brush).Color;
        return System.Drawing.Color.FromArgb(color.A, color.R, color.G, color.B);
    }
}
