using Microsoft.Win32;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SandUp.Application;
using static SandUp.Desktop.JournalWidgets;

namespace SandUp.Desktop;

internal sealed partial class JournalDashboard
{
    private readonly TextBlock transferStatus = Text("", true);

    private Border BuildTransferCard()
    {
        var import = Button("导入 JSON");
        import.ToolTip = "导入 SandUp 任务页 JSON，合并到已有数据";
        import.Click += async (_, _) =>
        {
            if (!busy && await taskManager.CommitEditAsync()) await RunTransferAsync(ImportTransferAsync);
        };
        var export = Button("导出 JSON");
        export.ToolTip = "选择任务页模块并导出";
        export.Click += async (_, _) =>
        {
            if (!busy && await taskManager.CommitEditAsync()) await RunTransferAsync(ExportTransferAsync);
        };
        var template = Button("下载填写模板");
        template.ToolTip = "保存含填写说明及示例的 JSON 模板";
        template.Click += async (_, _) => await RunTransferAsync(SaveTransferTemplateAsync);
        transferStatus.Name = "JournalTransferStatus";
        transferStatus.Visibility = Visibility.Collapsed;
        AutomationProperties.SetLiveSetting(transferStatus, AutomationLiveSetting.Polite);
        var card = Card(Heading("任务数据导入与导出"), Actions(import, export, template), transferStatus);
        card.Name = "JournalTransferCard";
        card.Background = UiTheme.JournalPanel;
        return card;
    }

    private Task RunTransferAsync(Func<Task> operation) => RunAsync(async () =>
    {
        SetTransferStatus("");
        await operation();
    }, message => SetTransferStatus(message, error: true));

    private void SetTransferStatus(string message, bool error = false)
    {
        transferStatus.Text = message;
        transferStatus.Foreground = error ? UiTheme.Warning : UiTheme.JournalMuted;
        transferStatus.Visibility = message.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (message.Length > 0) transferStatus.BringIntoView();
    }

    private async Task ImportTransferAsync()
    {
        var dialog = new OpenFileDialog { Title = "选择 SandUp 任务页 JSON", Filter = "JSON 文件|*.json" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var data = await JournalTransfer.ReadAsync(dialog.FileName);
        if (!await ConfirmDraftAsync(restoreOnDiscard: true)) return;
        var result = await store.ImportTransferAsync(data);
        if (!result.Changed)
        {
            SetTransferStatus("文件已检查，没有需要合并的内容。");
            return;
        }
        var message = $"已导入 · 新增 {result.Tasks} 个任务、{result.Links} 个关系 · 写入 {result.ScheduleChanges} 条重复安排或跳过记录、{result.Days} 条日记录、{result.Plans} 条周期记录";
        try
        {
            if (reloadCurrent is { } reload) await reload();
            else await ShowDayAsync(anchor);
        }
        catch (Exception error)
        {
            ErrorLog.Report("journal.refresh-after-import", error);
            SetTransferStatus($"{message}。页面刷新失败，请重新打开任务页。", error: true);
            return;
        }
        SetTransferStatus(message);
    }

    private async Task ExportTransferAsync()
    {
        var owner = Window.GetWindow(this);
        var modules = ChooseExportModules(owner);
        if (modules == 0) return;
        var dialog = NewTransferSaveDialog("导出任务数据", $"SandUp-任务数据-{today():yyyy-MM-dd}.json");
        if (dialog.ShowDialog(owner) != true || !await ConfirmDraftAsync(restoreOnDiscard: true)) return;
        await JournalTransfer.ExportAsync(store, modules, dialog.FileName);
        SetTransferStatus("任务数据已导出。");
    }

    private async Task SaveTransferTemplateAsync()
    {
        var dialog = NewTransferSaveDialog("保存任务数据填写模板", "SandUp-任务模板.json");
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        await JournalTransfer.SaveTemplateAsync(dialog.FileName);
        SetTransferStatus("模板已保存，可把文件和填写要求一起交给 AI。");
    }

    private static SaveFileDialog NewTransferSaveDialog(string title, string fileName) => new()
    {
        Title = title, FileName = fileName, Filter = "JSON 文件|*.json", DefaultExt = ".json"
    };

    private static JournalTransferModules ChooseExportModules(Window owner)
    {
        (JournalTransferModules Module, string Label)[] options =
        [
            (JournalTransferModules.Tasks, "任务库、父子关系及重复安排"),
            (JournalTransferModules.Days, "每日任务及自评"),
            (JournalTransferModules.Weeks, "每周任务与复盘"),
            (JournalTransferModules.Months, "每月任务与复盘"),
            (JournalTransferModules.Years, "每年任务与复盘")
        ];
        var selection = new StackPanel();
        var choices = options.Select(option => new CheckBox
        {
            Content = option.Label, IsChecked = true, Margin = new Thickness(0, 3, 0, 3)
        }).ToArray();
        foreach (var choice in choices) selection.Children.Add(choice);
        var cancel = Button("取消");
        cancel.IsCancel = true;
        var export = Button("继续导出");
        export.IsDefault = true;
        var actions = Actions(cancel, export);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var dialog = Dialog(owner, "选择导出模块", new StackPanel
        {
            Children = { Text("导出所选模块的已保存记录，自动附上引用的任务。", true), selection, actions }
        });
        foreach (var choice in choices)
        {
            choice.Checked += (_, _) => export.IsEnabled = true;
            choice.Unchecked += (_, _) => export.IsEnabled = choices.Any(item => item.IsChecked == true);
        }
        export.Click += (_, _) => dialog.DialogResult = true;
        if (dialog.ShowDialog() != true) return 0;
        return options.Where((_, index) => choices[index].IsChecked == true)
            .Aggregate((JournalTransferModules)0, (modules, option) => modules | option.Module);
    }
}
