using System.IO;
using System.Net.Http;
using System.Text.Json;
using Microsoft.UI.Dispatching;

namespace Pdf2zh.Launcher;

public partial class MainWindow
{
    private DispatcherQueueTimer? notificationTimer;
    private CancellationTokenSource? notificationRequest;
    private Uri? notificationAddress;
    private DateTimeOffset notificationStart;
    private readonly HashSet<(string TaskId, DateTimeOffset CompletedAt)> notifiedTasks = new();

    private void UpdateTranslationNotifications()
    {
        var address = !closed && preferences.TranslationNotifications ? sessions.Endpoint?.Address : null;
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
            if (tray?.ShowNotification(UiText.Get("翻译完成"), message) == true)
            {
                foreach (var entry in completed)
                    notifiedTasks.Add((entry.TaskId!, entry.CompletedAt!.Value));
            }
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
