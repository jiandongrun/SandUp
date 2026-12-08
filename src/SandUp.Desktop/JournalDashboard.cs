using System.Collections.Immutable;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using SandUp.Application;
using SandUp.Domain;
using static SandUp.Desktop.JournalWidgets;

namespace SandUp.Desktop;

internal sealed partial class JournalDashboard : StackPanel
{
    private readonly IJournalStore store;
    private readonly Func<DateOnly> today;
    private readonly StackPanel content = new();
    private readonly TextBlock status = Text("", true);
    private readonly JournalTaskManager taskManager;
    private TaskLibrary library = TaskLibrary.Empty;
    private DateOnly anchor;
    private bool busy, dirty, refreshingFacts;
    private Func<Task>? saveCurrent;
    private Func<Task>? reloadCurrent;
    private Func<bool>? differsFromSaved;
    private Func<Task>? refreshFacts;
    private Func<Task>? updateTaskReferences;
    private Func<Task>? updateLibrary;
    private bool applyingSavedValues;
    public SaveStatusBadge SaveBadge { get; } = new("JournalSaveStatus", "当前任务") { Visibility = Visibility.Collapsed };
    public Button SaveButton { get; } = IconButtons.Create("保存任务");
    public bool HasDraft => dirty || busy || taskManager.IsEditing || taskManager.HasRepeatChanges;

    public JournalDashboard(IJournalStore store, Func<DateOnly> today)
    {
        this.store = store;
        this.today = today;
        anchor = today();
        Name = "JournalDashboard";
        UiTheme.ApplyJournalColors(this);
        status.Name = "JournalStatus";
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        taskManager = new JournalTaskManager(CreateLibraryTaskAsync, AddLibrarySubtaskAsync, SaveLibraryTaskAsync,
            child => AssignTaskParentAsync(null, child), UnlinkTaskAsync, DeleteLibraryTaskAsync,
            ToggleLibraryTaskArchiveAsync, today, CreateRepeatEditor);
        taskManager.EditChanged += () => RefreshBadge();
        Children.Add(status);
        Children.Add(content);
        Children.Add(taskManager);
        IsVisibleChanged += (_, _) => RefreshBadge();
        SaveButton.Margin = new Thickness(8, 6, 8, 6);
        SaveButton.Click += async (_, _) =>
        {
            bool saved = false;
            await RunAsync(async () => { await SaveDraftAsync(); saved = true; });
            if (saved) await taskManager.CommitEditAsync(save: true);
        };
        Children.Add(BuildTransferCard());
    }

    public Task OpenAsync() => HasDraft ? RefreshTimingAsync() : RunAsync(() => ShowDayAsync(today()));

    public Task OpenDayAsync(DateOnly date) => NavigateAsync(() => ShowDayAsync(date));
    public Task OpenPeriodAsync(PeriodKey period, DateOnly focus) => NavigateAsync(() => ShowPlanAsync(period, focus));

    public async Task<bool> ConfirmLeaveAsync()
    {
        if (busy || !await taskManager.CommitEditAsync()) return false;
        if (!dirty) return true;
        bool confirmed = false;
        await RunAsync(async () => { confirmed = await ConfirmDraftAsync(restoreOnDiscard: true); });
        return confirmed;
    }

    public async Task RefreshTimingAsync()
    {
        if (busy || refreshingFacts || !IsVisible || refreshFacts is not { } refresh) return;
        refreshingFacts = true;
        try { await refresh(); }
        finally { refreshingFacts = false; }
    }

    private async Task RunAsync(Func<Task> action, Action<string>? showError = null)
    {
        if (busy) return;
        busy = true;
        IsEnabled = false;
        SaveButton.IsEnabled = false;
        showError ??= ShowError;
        try { await action(); }
        catch (JournalConflictException exception) { showError(exception.Message); }
        catch (ArgumentException exception) { showError(exception.Message); }
        catch (Exception error) { ErrorLog.Report("journal.operation", error); showError("任务数据操作失败，请重试。"); }
        finally { IsEnabled = true; SaveButton.IsEnabled = true; busy = false; }
    }

    private async Task NavigateAsync(Func<Task> show)
    {
        if (busy || !await taskManager.CommitEditAsync()) return;
        await RunAsync(async () =>
        {
            if (await ConfirmDraftAsync(restoreOnDiscard: false)) await show();
        });
    }

    private async Task<bool> ConfirmDraftAsync(bool restoreOnDiscard)
    {
        if (!dirty) return true;
        switch (SettingsLeaveDialog.Ask(Window.GetWindow(this), "任务"))
        {
            case SettingsLeaveChoice.Save:
                await SaveDraftAsync();
                return true;
            case SettingsLeaveChoice.Discard:
                if (restoreOnDiscard && reloadCurrent is { } reload) await reload();
                return true;
            default:
                return false;
        }
    }

    private async Task SaveDraftAsync()
    {
        if (!dirty || saveCurrent is not { } save) return;
        RefreshBadge(saving: true);
        try { await save(); }
        finally { RefreshBadge(); }
    }

    private void Edit()
    {
        if (applyingSavedValues) return;
        SetStatus("");
        RecheckDraft();
    }

    private void RecheckDraft()
    {
        try { dirty = differsFromSaved?.Invoke() ?? false; }
        catch (ArgumentException) { dirty = true; }
        RefreshBadge();
    }

    private void MarkSaved(string message = "已保存")
    {
        dirty = false;
        SetStatus(message);
        RefreshBadge();
    }

    private void SetStatus(string message, bool error = false)
    {
        status.Text = message;
        status.Foreground = error ? UiTheme.Warning : UiTheme.JournalMuted;
        status.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void ShowError(string message)
    {
        SetStatus(message, error: true);
        status.BringIntoView();
    }

    private void Display(DateOnly date, UIElement editor)
    {
        anchor = date;
        dirty = false;
        SetStatus("");
        refreshFacts = saveCurrent = reloadCurrent = null;
        updateTaskReferences = updateLibrary = null;
        differsFromSaved = null;
        content.Children.Clear();
        content.Children.Add(editor);
        RefreshBadge();
        content.BringIntoView(new Rect(0, 0, 1, 1));
    }

    private async Task<bool> CreateLibraryTaskAsync(string name)
    {
        bool saved = false;
        await RunAsync(async () =>
        {
            await store.SaveLibraryTaskAsync(new LibraryTask(Guid.NewGuid(), name), null, null);
            saved = true;
            await AfterTaskCommitAsync("已添加任务", updateLibrary);
        });
        return saved;
    }

    private Task AddLibrarySubtaskAsync(LibraryTask parent) => RunAsync(async () =>
    {
        parent = library.ById[parent.Id];
        var result = JournalTaskDialog.OpenSubtask(Window.GetWindow(this), library, parent);
        if (result is null) return;
        if (result.UseExisting)
            await store.LinkLibraryTaskAsync(parent.Id, result.Task.Id);
        else
            await store.SaveLibraryTaskAsync(result.Task, null, parent.Id);
        await AfterTaskCommitAsync("已添加子任务", updateLibrary);
    });

    private async Task<bool> SaveLibraryTaskAsync(LibraryTask original, LibraryTask updated)
    {
        bool saved = false;
        await RunAsync(async () =>
        {
            if (!await ConfirmDraftAsync(restoreOnDiscard: true)) return;
            await store.SaveLibraryTaskAsync(updated, original, null);
            saved = true;
            await AfterTaskCommitAsync("任务已保存", updateTaskReferences, updateLibrary);
        });
        return saved;
    }

    private Task DeleteLibraryTaskAsync(LibraryTask task) => RunAsync(async () =>
    {
        if (!await ConfirmDraftAsync(restoreOnDiscard: true)) return;
        var currentLibrary = await store.ReadTaskLibraryAsync();
        if (currentLibrary.ById.GetValueOrDefault(task.Id) is not { Archived: true }) throw new JournalConflictException();
        int placements = currentLibrary.UsesByTask[task.Id].Sum(use => use.Count);
        if (!JournalTaskDialog.ConfirmDelete(Window.GetWindow(this), task.Name, placements)) return;
        await store.DeleteLibraryTaskAsync(task.Id, placements);
        await AfterTaskCommitAsync("任务已删除", updateTaskReferences, updateLibrary);
    });

    private Task ToggleLibraryTaskArchiveAsync(LibraryTask task) => RunAsync(async () =>
    {
        var current = await store.ReadTaskLibraryAsync();
        task = current.ById.GetValueOrDefault(task.Id) ?? throw new JournalConflictException();
        bool archive = !task.Archived;
        bool includeDescendants = false;
        if (archive)
        {
            int descendants = current.DescendantsAndSelf(task.Id).Count(id => id != task.Id && !current.ById[id].Archived);
            if (descendants > 0)
            {
                if (JournalTaskDialog.ConfirmArchiveDescendants(Window.GetWindow(this), task.Name, descendants) is not bool include) return;
                includeDescendants = include;
            }
            else if (!ConfirmLibraryAction("归档任务", task.Name)) return;
        }
        else if (!ConfirmLibraryAction("恢复任务", task.Name)) return;
        await store.SetLibraryTaskArchivedAsync(task.Id, archive, includeDescendants);
        await AfterTaskCommitAsync(archive ? "任务已归档" : "任务已恢复", updateLibrary);
    });

    private Task UnlinkTaskAsync(Guid parent, Guid child) => RunAsync(async () =>
    {
        if (!await ConfirmDraftAsync(restoreOnDiscard: true) || !ConfirmLibraryAction("解除父子关系", null)) return;
        await store.UnlinkLibraryTaskAsync(parent, child);
        await AfterTaskCommitAsync("已解除父子关系", updateTaskReferences, updateLibrary);
    });

    private Task AssignTaskParentAsync(Guid? occurrence, Guid childId, DateOnly? date = null, PeriodKey? period = null) => RunAsync(async () =>
    {
        if (!await ConfirmDraftAsync(restoreOnDiscard: true)) return;
        var currentLibrary = await store.ReadTaskLibraryAsync();
        if (!currentLibrary.ById.TryGetValue(childId, out var child)) throw new JournalConflictException();
        var parent = JournalTaskDialog.SelectParent(Window.GetWindow(this), currentLibrary, child);
        if (parent is null) return;
        if (occurrence is Guid id) await store.AssignArrangedTaskParentAsync(parent.Id, childId, id, date, period);
        else
        {
            await store.LinkLibraryTaskAsync(parent.Id, childId);
            taskManager.ExpandBranch(parent.Id);
        }
        await AfterTaskCommitAsync($"已加入「{parent.Name}」", occurrence is not null ? updateTaskReferences : null, updateLibrary);
    });

    private bool ConfirmLibraryAction(string action, string? taskName)
    {
        var save = Button("保存");
        save.IsDefault = true;
        var cancel = Button("取消");
        cancel.IsCancel = true;
        var prompt = taskName is null ? $"保存操作「{action}」？" : $"对「{taskName}」执行「{action}」？";
        var dialog = Dialog(Window.GetWindow(this), action, new StackPanel { Children = { Text(prompt), Actions(cancel, save) } });
        save.Click += (_, _) => dialog.DialogResult = true;
        return dialog.ShowDialog() == true;
    }

    private Task AfterCommitAsync(string message, params Func<Task>?[] updates) => RefreshAfterCommitAsync(message, false, updates);

    private Task AfterTaskCommitAsync(string message, params Func<Task>?[] updates) => RefreshAfterCommitAsync(message, true, updates);

    private async Task RefreshAfterCommitAsync(string message, bool keepDraft, Func<Task>?[] updates)
    {
        FrameworkElement? ancestor = this;
        while (ancestor is not null and not ScrollViewer) ancestor = ancestor.Parent as FrameworkElement;
        var scroll = ancestor as ScrollViewer;
        var offset = scroll?.VerticalOffset ?? 0;
        if (keepDraft) SetStatus(message);
        else MarkSaved(message);
        applyingSavedValues = true;
        bool failed = false;
        try
        {
            foreach (var update in updates)
            {
                if (update is null) continue;
                try
                {
                    await update();
                    if (keepDraft) RecheckDraft();
                }
                catch (Exception error) { ErrorLog.Report("journal.refresh-after-save", error); failed = true; }
            }
            if (failed) SetStatus($"{message}，部分内容刷新失败。", error: true);
        }
        finally
        {
            applyingSavedValues = false;
            if (keepDraft) RecheckDraft();
            if (scroll is not null)
            {
                scroll.UpdateLayout();
                scroll.ScrollToVerticalOffset(offset);
            }
        }
    }

    private async Task RefreshLibraryAsync(JournalChecklist checklist)
    {
        library = await store.ReadTaskLibraryAsync();
        checklist.ApplyLibrary(library);
        taskManager.Show(library, preserveScroll: true);
    }

    private static bool LibraryChanged(ImmutableArray<JournalItem> before, ImmutableArray<JournalItem> after)
    {
        static (Guid, Guid, Guid?, string, string) Definition(JournalItem item) =>
            (item.Id, item.TaskId, item.ParentId, item.Text, item.Description);
        return !before.Select(Definition).ToHashSet().SetEquals(after.Select(Definition));
    }

    private void TrackEditor(Func<Task> save, Func<Task> reload, Func<bool> changed)
    {
        saveCurrent = save;
        reloadCurrent = reload;
        differsFromSaved = changed;
        RefreshBadge();
    }

    private void RefreshBadge(bool saving = false)
    {
        SaveBadge.Visibility = IsVisible && saveCurrent is not null ? Visibility.Visible : Visibility.Collapsed;
        SaveBadge.Update(dirty || taskManager.HasEditChanges || taskManager.HasRepeatChanges, saving);
    }

    private void TrackTaskChanges(JournalChecklist checklist, Action refreshDraft, DateOnly? date = null, PeriodKey? period = null)
    {
        checklist.Edited += Edit;
        checklist.TaskCommitted += refreshDraft;
        checklist.ParentRequested += (occurrence, child) => _ = AssignTaskParentAsync(occurrence, child, date, period);
        checklist.UnlinkRequested += (parent, child) => _ = UnlinkTaskAsync(parent, child);
    }

    private Button Link(string text, Func<Task> navigate, string? accessibleName = null)
    {
        var button = Button(text, accessibleName);
        button.Click += async (_, _) => await NavigateAsync(navigate);
        return button;
    }

    private async Task ShowDayAsync(DateOnly date)
    {
        var week = PeriodKey.For(PeriodKind.Week, date);
        var readingLibrary = store.ReadTaskLibraryAsync();
        var readingDay = store.ReadDayAsync(date);
        var readingFacts = store.ReadCalendarAsync(new(date, date));
        var readingWeek = store.ReadPlanAsync(week);
        var month = MonthCalendarAsync(date);
        await Task.WhenAll(readingDay, readingFacts, readingWeek, month, readingLibrary);
        library = await readingLibrary;
        var daily = await readingDay;
        var calendar = await readingFacts;
        var weekPlan = await readingWeek;
        var calendarView = await month;
        var weekReference = ParentReference(weekPlan, date);
        var carry = Button("顺延昨日");
        var tasks = new JournalChecklist(daily.Tasks, "任务", library,
            weekReference, Actions(carry));
        var lastFacts = calendar.Days[0];
        var review = new JournalDailyReview(daily);
        review.ShowAssessment(date, today(), lastFacts);
        carry.ToolTip = "将昨日手动编排的未完成任务顺延到今天";
        carry.IsEnabled = date == today() && date != DateOnly.MinValue;
        carry.Click += async (_, _) => await RunAsync(async () =>
        {
            var draft = tasks.Read();
            var yesterday = await store.ReadDayAsync(date.AddDays(-1));
            var carried = JournalItemTree.CarryUnfinished(draft, yesterday.Tasks);
            var count = carried.Length - draft.Length;
            if (count == 0)
            {
                SetStatus("没有可顺延的任务");
                return;
            }
            tasks.ApplySavedItems(carried);
            review.SetTasks(carried);
            Edit();
            SetStatus($"已顺延 {count} 项任务，待保存。");
        });
        UIElement[] sections =
        [
            tasks, Divider(), review
        ];
        Display(date, PlanEditor($"{date:yyyy-MM-dd} 每日任务", calendarView, sections));
        taskManager.Show(library);
        TrackTaskChanges(tasks, () => review.SetTasks(tasks.ReadItems()), date: date);
        review.Edited += Edit;
        DailyEntry ReadDraft()
        {
            var draft = review.ReadHarvest();
            return daily with
            {
                SelfFulfillment = review.ReadSelfFulfillment(daily.SelfFulfillment), Notes = draft.Notes, NoteFields = draft.NoteFields,
                Harvests = draft.Harvests, Tasks = tasks.Read()
            };
        }
        TrackEditor(async () =>
        {
            var previous = daily;
            daily = await store.SaveDayAsync(ReadDraft());
            await AfterCommitAsync("已保存", ApplyDay,
                LibraryChanged(previous.Tasks, daily.Tasks) || !previous.Harvests.SequenceEqual(daily.Harvests) ? updateLibrary : null,
                previous.Revision == 0 ? calendarView.Refresh : null);
        }, () => ShowDayAsync(date), () =>
        {
            return review.HasChanges(daily) || !tasks.Read().SequenceEqual(daily.Tasks);
        });
        updateTaskReferences = async () =>
        {
            bool hasNotesDraft = review.HasChanges(daily);
            daily = await store.ReadDayAsync(date);
            await ApplyDayTasks();
            if (!hasNotesDraft) review.ApplySaved(daily);
        };
        updateLibrary = async () =>
        {
            await RefreshLibraryAsync(tasks);
            var refreshed = await store.ReadPlanAsync(week);
            if (refreshed.Goals.SequenceEqual(weekPlan.Goals)) return;
            weekPlan = refreshed;
            weekReference.Child = ParentPreview(weekPlan, date);
        };
        refreshFacts = async () =>
        {
            try
            {
                lastFacts = (await store.ReadCalendarAsync(new(date, date))).Days[0];
                review.ShowAssessment(date, today(), lastFacts);
            }
            catch (Exception error)
            {
                ErrorLog.Report("journal.assessment", error);
                review.ShowAssessmentError();
            }
        };

        async Task ApplyDay()
        {
            await ApplyDayTasks();
            review.ApplySaved(daily);
        }

        Task ApplyDayTasks()
        {
            tasks.ApplySavedItems(daily.Tasks);
            review.SetTasks(daily.Tasks);
            review.ShowAssessment(date, today(), lastFacts with { Assessment = DailyAssessment.ForTasks(daily, lastFacts.CompletedRounds, today()) });
            return Task.CompletedTask;
        }
    }

    private static string PlanLabel(PeriodKind kind) => kind switch
    {
        PeriodKind.Week => "周任务", PeriodKind.Month => "月任务",
        PeriodKind.Year => "年任务", _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
}
