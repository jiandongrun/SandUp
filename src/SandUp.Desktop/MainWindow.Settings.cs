using System.ComponentModel;
using System.Security;
using System.Windows;
using System.Windows.Controls;
using SandUp.Application;
using SandUp.Domain;

namespace SandUp.Desktop;

public partial class MainWindow
{
    private readonly SaveStatusBadge settingsStatus = new("SettingsSaveStatus", "当前设置");
    private SettingsSnapshot lastSavedSettings = null!;
    private string[] savedEditValues = [];
    private bool settingsDirty, savingSettings, checkingSettingsLeave, restoringSettings;
    private StartupRegistration? startupRegistration;
    private CheckBox? startupSetting, floatingSetting;
    private FloatingClockPresenter? floatingPresenter;
    private bool savedStartup, savedFloating;

    internal void AddStartupSetting(StartupRegistration registration)
    {
        var option = new StackPanel { Margin = new Thickness(0, 18, 0, 0) };
        var toggle = new CheckBox { Content = "开机自启动", Margin = new Thickness(0, 0, 0, 6) };
        var hint = new TextBlock
        {
            Text = "保存设置后，下次登录 Windows 生效。",
            Foreground = UiTheme.Muted, TextWrapping = TextWrapping.Wrap
        };
        var feedback = new TextBlock { Foreground = UiTheme.Warning, TextWrapping = TextWrapping.Wrap };
        option.Children.Add(toggle);
        option.Children.Add(hint);
        option.Children.Add(feedback);
        startupRegistration = registration;
        startupSetting = toggle;

        option.IsVisibleChanged += (_, _) =>
        {
            if (!option.IsVisible) return;
            try
            {
                savedStartup = registration.IsRegistered();
                toggle.IsChecked = savedStartup;
                toggle.IsEnabled = registration.CanEnable || savedStartup;
                SetOptionalText(feedback, toggle.IsEnabled ? null : "当前启动路径无法注册。请从固定位置打开 SandUp.exe。");
            }
            catch (Exception error) when (error is UnauthorizedAccessException or SecurityException or IOException)
            {
                ErrorLog.Report("settings.startup-read", error);
                toggle.IsEnabled = false;
                SetOptionalText(feedback, "无法读取 Windows 开机自启动设置。");
            }
        };
        toggle.Click += (_, _) => OnSettingsEdited();
        settingsPage.Children.Add(option);
    }

    private void AddFloatingSetting(FloatingClockPresenter floating)
    {
        floatingPresenter = floating;
        savedFloating = floating.Enabled;
        var toggle = new CheckBox
        {
            Content = "显示悬浮沙漏", IsChecked = savedFloating, Margin = new Thickness(0, 20, 0, 8),
            ToolTip = "保存设置后生效。"
        };
        floatingSetting = toggle;
        toggle.Click += (_, _) => OnSettingsEdited();
        void Changed(bool enabled)
        {
            bool edited = toggle.IsChecked != savedFloating;
            savedFloating = enabled;
            if (!edited || savingSettings) toggle.IsChecked = enabled;
            UpdateSettingsStatus(SettingsHaveChanges());
        }
        floating.EnabledChanged += Changed;
        Closed += (_, _) => floating.EnabledChanged -= Changed;
        settingsPage.Children.Add(toggle);
    }

    private IEnumerable<string> SettingsEditValues() => cycleEditor.EditValues().Concat(rateEditor.EditValues()).Concat(activitySettingsEditor.EditValues());

    private bool SettingsHaveChanges() => !SettingsEditValues().SequenceEqual(savedEditValues) ||
        startupSetting is { } startup && startup.IsChecked != savedStartup ||
        floatingSetting is { } floating && floating.IsChecked != savedFloating;

    private void AddActivitiesSavedDuringCheckIn(SettingsSnapshot settings)
    {
        if (settings.RestActivities is not { } recent || ReferenceEquals(recent, lastSavedSettings.RestActivities)) return;
        var known = lastSavedSettings.RestActivities?.CustomActivities.Select(activity => activity.Id).ToHashSet() ?? [];
        var added = recent.CustomActivities.Where(activity => !known.Contains(activity.Id)).ToArray();
        if (added.Length == 0) return;
        savedEditValues = [.. savedEditValues, .. added.SelectMany(activitySettingsEditor.AddSavedActivity)];
        lastSavedSettings = lastSavedSettings with { RestActivities = recent };
        UpdateSettingsStatus(SettingsHaveChanges());
    }

    private void RestoreSettings(SettingsSnapshot settings)
    {
        restoringSettings = true;
        cycleEditor.Load(settings);
        rateEditor.SetRates(settings.ReminderRates);
        activitySettingsEditor.Load(settings.RestActivities);
        if (startupSetting is { } startup) startup.IsChecked = savedStartup;
        if (floatingSetting is { } floating) floating.IsChecked = savedFloating;
        lastSavedSettings = settings;
        savedEditValues = SettingsEditValues().ToArray();
        restoringSettings = false;
        settingsFeedback.Text = "";
        UpdateSettingsStatus(false);
    }

    private void OnSettingsEdited()
    {
        if (restoringSettings) return;
        settingsFeedback.Text = "";
        UpdateSettingsStatus(SettingsHaveChanges());
    }

    private void UpdateSettingsStatus(bool dirty)
    {
        settingsDirty = dirty;
        settingsStatus.Update(dirty, savingSettings);
    }

    private async Task<bool> SaveSettingsAsync()
    {
        if (savingSettings) return false;
        AddActivitiesSavedDuringCheckIn(app.ReadSnapshot().DefaultSettings);
        if (!cycleEditor.TryRead(out var plan, out var arrangement, out var cycleError)) return SettingsSaveFailed(cycleError);
        if (!rateEditor.TryRead(out var rates, out var rateError)) return SettingsSaveFailed(rateError);
        if (!activitySettingsEditor.TryRead(out var activities, out var activityError)) return SettingsSaveFailed(activityError);

        var submittedValues = SettingsEditValues().ToArray();
        var knownActivities = lastSavedSettings.RestActivities?.CustomActivities.Select(activity => activity.Id).ToArray() ?? [];
        savingSettings = true;
        settingsPage.IsEnabled = false;
        UpdateSettingsStatus(settingsDirty);
        try
        {
            if (app.ReadSnapshot().Persistence.Status == PersistenceStatus.PendingRetry)
            {
                var recovery = await app.RetryPendingSaveAsync();
                Render(recovery.Snapshot);
                if (recovery.Persistence.Status != PersistenceStatus.Saved)
                    return SettingsSaveFailed("本地记录仍无法写入，设置尚未保存。");
            }
            var command = new UpdateSettings((int)(lastSavedSettings.WorkDurationMs / 60_000),
                (int)(lastSavedSettings.RestDurationMs / 60_000), rates)
            {
                CyclePlan = plan, Arrangement = arrangement, RestActivities = activities, KnownCustomActivityIds = knownActivities
            };
            var result = await app.HandleAsync(new(Guid.NewGuid(), command, null, null));
            Render(result.Snapshot);
            if (result.Disposition == CommandDisposition.Rejected || result.Persistence.Status != PersistenceStatus.Saved)
                return SettingsSaveFailed("设置未保存，请重试。");

            var submittedIds = activities.CustomActivities.Select(activity => activity.Id).ToHashSet();
            var added = result.Snapshot.DefaultSettings.RestActivities?.CustomActivities.Where(activity => !submittedIds.Contains(activity.Id)) ?? [];
            savedEditValues = [.. submittedValues, .. added.SelectMany(activitySettingsEditor.AddSavedActivity)];
            lastSavedSettings = result.Snapshot.DefaultSettings;
            if (startupRegistration is { } registration && startupSetting?.IsChecked is bool startup && startup != savedStartup)
            {
                registration.SetEnabled(startup);
                savedStartup = startup;
                startupSetting.IsEnabled = registration.CanEnable || startup;
            }
            if (floatingPresenter is { } presenter && floatingSetting?.IsChecked is bool floating && floating != savedFloating &&
                !await presenter.SaveEnabledAsync(floating))
                return SettingsSaveFailed("悬浮沙漏设置未保存，请重试。");
            cycleEditor.ClearCaptureFeedback();
            settingsFeedback.Text = "设置已保存，新计划从下一轮生效。";
            return true;
        }
        catch (Exception error)
        {
            ErrorLog.Report("settings.save", error);
            return SettingsSaveFailed("设置未保存，请重试。");
        }
        finally
        {
            savingSettings = false;
            settingsPage.IsEnabled = true;
            AddActivitiesSavedDuringCheckIn(app.ReadSnapshot().DefaultSettings);
            UpdateSettingsStatus(SettingsHaveChanges());
        }
    }

    private bool SettingsSaveFailed(string message)
    {
        settingsFeedback.Text = message;
        settingsFeedback.BringIntoView();
        return false;
    }

    internal async Task<bool> ConfirmSettingsLeaveAsync()
    {
        if (checkingSettingsLeave || savingSettings) return false;
        if (!settingsDirty) return true;
        checkingSettingsLeave = true;
        try
        {
            if (!IsVisible) Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            switch (SettingsLeaveDialog.Ask(this))
            {
                case SettingsLeaveChoice.Discard:
                    RestoreSettings(lastSavedSettings);
                    return true;
                case SettingsLeaveChoice.Save when await SaveSettingsAsync():
                    return true;
                default:
                    if (settingsPage.Visibility != Visibility.Visible) ShowPage(settingsPage, "设置");
                    if (settingsFeedback.Text.Length > 0) settingsFeedback.BringIntoView();
                    return false;
            }
        }
        finally { checkingSettingsLeave = false; }
    }

    private async void CloseToTray(object? sender, CancelEventArgs e)
    {
        if (AllowClose) return;
        e.Cancel = true;
        if (!await ConfirmAllLeaveAsync()) return;
        Hide();
    }
}
