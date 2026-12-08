using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace SandUp.Desktop;

internal sealed class SaveStatusBadge : Border
{
    private readonly TextBlock label;
    private readonly string subject;

    public SaveStatusBadge(string name, string subject)
    {
        this.subject = subject;
        label = new TextBlock { Name = name, FontSize = 12, FontWeight = FontWeights.SemiBold };
        VerticalAlignment = VerticalAlignment.Center;
        Margin = new Thickness(10, 0, 0, 0);
        Padding = new Thickness(8, 3, 8, 3);
        CornerRadius = new CornerRadius(7);
        Child = label;
    }

    public void Update(bool dirty, bool saving)
    {
        label.Text = saving ? "保存中" : dirty ? "未保存" : "已保存";
        label.Foreground = dirty ? UiTheme.Warning : UiTheme.Green;
        Background = dirty ? UiTheme.WarningSurface : UiTheme.Rest;
        AutomationProperties.SetName(label, subject + label.Text);
    }
}
