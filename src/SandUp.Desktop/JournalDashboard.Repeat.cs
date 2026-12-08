using SandUp.Domain;

namespace SandUp.Desktop;

internal sealed partial class JournalDashboard
{
    private JournalRepeatEditor CreateRepeatEditor(LibraryTask task) =>
        new(task.Id, today, store.ReadRepeatRuleAsync, SaveRepeatRuleAsync);

    private async Task<bool> SaveRepeatRuleAsync(TaskRepeatRule rule)
    {
        bool saved = false;
        await RunAsync(async () =>
        {
            if (!await ConfirmDraftAsync(restoreOnDiscard: true)) return;
            await store.SaveRepeatRuleAsync(rule);
            saved = true;
            var message = rule.Kind == TaskRepeatKind.Paused ? "已保存从不重复" : "已保存重复安排";
            await AfterCommitAsync(message, async () =>
            {
                if (reloadCurrent is { } reload) await reload();
                SetStatus(message);
            });
        });
        return saved;
    }
}
