using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using SandUp.Domain;

namespace SandUp.Desktop;

internal sealed class ActivityRecoveryEditor : UniformGrid
{
    private readonly Dictionary<BodyPart, TextBox> inputs = new();

    public ActivityRecoveryEditor()
    {
        Columns = 2;
        foreach (var part in BodyPartDisplay.Order)
        {
            var name = BodyPartDisplay.Name(part);
            var input = new TextBox { Width = 44, TextAlignment = TextAlignment.Center };
            var label = new Label { Content = name, Target = input, Padding = new Thickness(0), VerticalAlignment = VerticalAlignment.Center };
            AutomationProperties.SetName(input, name + "耐久度恢复值");
            AutomationProperties.SetLabeledBy(input, label);
            var field = new DockPanel { Margin = new Thickness(0, 4, 6, 0) };
            DockPanel.SetDock(input, Dock.Right);
            field.Children.Add(input);
            field.Children.Add(label);
            Children.Add(field);
            inputs.Add(part, input);
        }
    }

    public IEnumerable<string> EditValues() => BodyPartDisplay.Order.Select(part => inputs[part].Text);

    public void Load(ActivityRecovery recovery)
    {
        foreach (var (part, input) in inputs) input.Text = recovery.For(part).ToString(CultureInfo.CurrentCulture);
    }

    public bool TryRead(bool requireValue, out ActivityRecovery recovery, out TextBox? invalid, out string error)
    {
        recovery = default;
        invalid = null;
        error = "";
        if (requireValue && inputs.Values.All(input => string.IsNullOrWhiteSpace(input.Text)))
        {
            invalid = inputs[BodyPart.Eyes];
            error = "至少填一项耐久度恢复值，可填 0。";
            return false;
        }
        var values = new Dictionary<BodyPart, double>();
        foreach (var (part, input) in inputs)
        {
            var value = 0d;
            if (!string.IsNullOrWhiteSpace(input.Text) &&
                (!double.TryParse(input.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out value) ||
                 !double.IsFinite(value) || value is < 0 or > 100))
            {
                invalid = input;
                error = $"{BodyPartDisplay.Name(part)}耐久度恢复值须为 0–100 之间的数字。";
                return false;
            }
            values.Add(part, value);
        }
        recovery = new(values[BodyPart.Eyes], values[BodyPart.Shoulders], values[BodyPart.Back],
            values[BodyPart.Abdomen], values[BodyPart.Legs], values[BodyPart.Pelvic]);
        return true;
    }
}
