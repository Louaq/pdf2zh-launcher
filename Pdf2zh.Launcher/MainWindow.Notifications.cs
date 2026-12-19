using System.IO;
using System.Net.Http;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.AppLifecycle;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace Pdf2zh.Launcher;

public partial class MainWindow
{
    private DispatcherQueueTimer? notificationTimer;
    private CancellationTokenSource? notificationRequest;
    private Uri? notificationAddress;
    private DateTimeOffset notificationStart;
    private readonly HashSet<(string TaskId, DateTimeOffset CompletedAt)> notifiedTasks = new();
    private AppNotificationManager? appNotifications;

    private void InitializeAppNotifications()
    {
        if (!ConfigureAppNotifications())
        {
            SetMessage(SettingsStatusText, "Windows 应用通知暂不可用。");
            return;
        }
        if (appNotifications is null)
            return;

        try
        {
            var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
            if (activation.Kind == ExtendedActivationKind.AppNotification &&
                activation.Data is AppNotificationActivatedEventArgs notification)
                OnAppNotificationInvoked(appNotifications, notification);
        }
        catch (Exception ex)
        {
            LogError("读取 Windows 应用通知启动参数失败", ex);
        }
    }

    private bool ConfigureAppNotifications()
    {
        if (!preferences.TranslationNotifications)
        {
            CloseTranslationNotifications();
            if (appNotifications is { } manager)
                _ = ClearAppNotificationsAsync(manager);
            return true;
        }
        if (appNotifications is not null)
            return true;

        AppNotificationManager? registeredManager = null;
        try
        {
            if (!AppNotificationManager.IsSupported())
                return false;
            registeredManager = AppNotificationManager.Default;
            registeredManager.NotificationInvoked += OnAppNotificationInvoked;
            var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Launcher.png");
            if (File.Exists(iconPath))
                registeredManager.Register("PDF2zh Launcher", new Uri(iconPath));
            else
                registeredManager.Register();
            appNotifications = registeredManager;
            return true;
        }
        catch (Exception ex)
        {
            if (registeredManager is not null)
                registeredManager.NotificationInvoked -= OnAppNotificationInvoked;
            LogError("注册 Windows 应用通知失败", ex);
            return false;
        }
    }

    private void OnAppNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        if (!args.Arguments.TryGetValue("action", out var action) || action != "monitor")
            return;
        DispatcherQueue.TryEnqueue(() =>
        {
            if (closed || !preferences.TranslationNotifications)
                return;
            LauncherNavigation.SelectedItem = MonitorNavigationItem;
            ShowLauncherWindow();
        });
    }

    private async Task ClearAppNotificationsAsync(AppNotificationManager manager)
    {
        try { await manager.RemoveAllAsync(); }
        catch (Exception ex)
        {
            if (!closed)
                LogError("清除 Windows 应用通知失败", ex);
        }
    }

    private void UnregisterAppNotifications()
    {
        if (appNotifications is not { } manager)
            return;
        appNotifications = null;
        try
        {
            manager.NotificationInvoked -= OnAppNotificationInvoked;
            manager.Unregister();
        }
        catch (Exception ex)
        {
            LogError("注销 Windows 应用通知失败", ex);
        }
    }

    private void UpdateTranslationNotifications()
    {
        var address = !closed && preferences.TranslationNotifications && appNotifications is not null
            ? sessions.Endpoint?.Address : null;
        if (notificationAddress == address)
            return;

        CloseTranslationNotifications();
        if (address is null)
            return;

        notificationAddress = address;
        notificationStart = DateTimeOffset.Now;
        if (notificationTimer is null)
        {
            notificationTimer = DispatcherQueue.CreateTimer();
            notificationTimer.Interval = TimeSpan.FromSeconds(3);
            notificationTimer.Tick += (_, _) => _ = CheckTranslationNotificationsAsync();
        }
        notificationTimer.Start();
        _ = CheckTranslationNotificationsAsync();
    }

    private async Task CheckTranslationNotificationsAsync()
    {
        if (closed || notificationAddress is not { } address || notificationRequest is not null)
            return;

        using var request = CancellationTokenSource.CreateLinkedTokenSource(launcherLifetime.Token);
        notificationRequest = request;
        try
        {
            var history = await TranslationMonitor.ReadAsync(address, history: true, request.Token);
            if (!ReferenceEquals(notificationRequest, request))
                return;

            var completed = new List<TranslationMonitorEntry>();
            foreach (var entry in history)
            {
                if (entry.TaskId is { Length: > 0 } id && entry.CompletedAt is { } time && time >= notificationStart &&
                    !notifiedTasks.Contains((id, time)))
                    completed.Add(entry);
            }
            if (completed.Count == 0)
                return;

            var message = completed.Count == 1 ? completed[0].FileName :
                UiText.Format("{0} 项翻译已完成。", completed.Count.ToString());
            try
            {
                if (appNotifications is { Setting: AppNotificationSetting.Enabled } manager)
                {
                    var notification = new AppNotificationBuilder()
                        .AddArgument("action", "monitor")
                        .AddText(UiText.Get("翻译完成"))
                        .AddText(message)
                        .BuildNotification();
                    manager.Show(notification);
                }
            }
            catch (Exception ex)
            {
                LogError("发送 Windows 应用通知失败", ex);
            }
            foreach (var entry in completed)
                notifiedTasks.Add((entry.TaskId!, entry.CompletedAt!.Value));
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException or
                                   InvalidDataException or JsonException)
        {
            // Retry on the next poll if the server is temporarily unavailable.
        }
        finally
        {
            if (ReferenceEquals(notificationRequest, request))
                notificationRequest = null;
        }
    }

    private void CloseTranslationNotifications()
    {
        notificationTimer?.Stop();
        var request = notificationRequest;
        notificationRequest = null;
        request?.Cancel();
        notificationAddress = null;
        notifiedTasks.Clear();
    }
}
