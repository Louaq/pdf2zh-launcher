using System.Collections.ObjectModel;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Pdf2zh.Launcher;

public partial class MainWindow
{
    private readonly ObservableCollection<TranslationMonitorEntry> monitorTasks = new();
    private readonly ObservableCollection<TranslationMonitorEntry> monitorHistory = new();
    private DispatcherQueueTimer? monitorTimer;
    private CancellationTokenSource? monitorRequest;
    private Uri? monitorAddress;

    private void InitializeMonitor()
    {
        MonitorTasksList.ItemsSource = monitorTasks;
        MonitorHistoryList.ItemsSource = monitorHistory;
        MonitorTabs.SelectionChanged += OnMonitorTabChanged;
    }

    private void UpdateMonitor()
    {
        var address = sessions.Endpoint?.Address;
        var changed = monitorAddress != address;
        if (changed)
        {
            CloseMonitor();
            monitorAddress = address;
            monitorTasks.Clear();
            monitorHistory.Clear();
            MonitorTasksEmpty.Visibility = Visibility.Collapsed;
            MonitorHistoryEmpty.Visibility = Visibility.Collapsed;
        }

        MonitorTabs.Visibility = address is null ? Visibility.Collapsed : Visibility.Visible;
        RefreshMonitorButton.IsEnabled = address is not null && monitorRequest is null;
        if (MonitorView.Visibility != Visibility.Visible || address is null)
        {
            CloseMonitor();
            if (address is null)
                SetMessage(MonitorStatusText, "请先在主页启动或连接 Server。");
            return;
        }

        if (monitorTimer is null)
        {
            monitorTimer = DispatcherQueue.CreateTimer();
            monitorTimer.Tick += (_, _) => _ = RefreshMonitorAsync();
        }
        if (!monitorTimer.IsRunning)
        {
            monitorTimer.Interval = MonitorRefreshInterval();
            monitorTimer.Start();
            _ = RefreshMonitorAsync();
        }
    }

    private TimeSpan MonitorRefreshInterval() => TimeSpan.FromSeconds(MonitorTabs.SelectedIndex == 1 ? 10 : 3);

    private void OnMonitorTabChanged(object sender, SelectionChangedEventArgs e)
    {
        CancelMonitorRequest();
        if (monitorTimer?.IsRunning == true)
            monitorTimer.Interval = MonitorRefreshInterval();
        _ = RefreshMonitorAsync();
    }

    private async Task RefreshMonitorAsync()
    {
        if (closed || MonitorView.Visibility != Visibility.Visible || monitorAddress is not { } address ||
            monitorRequest is not null)
            return;

        var history = MonitorTabs.SelectedIndex == 1;
        var entries = history ? monitorHistory : monitorTasks;
        var empty = history ? MonitorHistoryEmpty : MonitorTasksEmpty;
        var label = history ? "翻译历史" : "翻译任务";
        using var request = CancellationTokenSource.CreateLinkedTokenSource(launcherLifetime.Token);
        monitorRequest = request;
        RefreshMonitorButton.IsEnabled = false;
        if (entries.Count == 0 && empty.Visibility != Visibility.Visible)
            SetMessage(MonitorStatusText, "正在读取{0}…", label);
        try
        {
            var snapshot = await TranslationMonitor.ReadAsync(address, history, request.Token);
            if (!ReferenceEquals(monitorRequest, request))
                return;

            for (var index = 0; index < snapshot.Count; index++)
            {
                if (index == entries.Count)
                    entries.Add(snapshot[index]);
                else if (entries[index] != snapshot[index])
                    entries[index] = snapshot[index];
            }
            while (entries.Count > snapshot.Count)
                entries.RemoveAt(entries.Count - 1);

            empty.Visibility = entries.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            SetMessage(MonitorStatusText, history ? "{0} 条历史记录" : "{0} 项任务", entries.Count.ToString());
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException or
                                   InvalidDataException or JsonException)
        {
            if (ReferenceEquals(monitorRequest, request))
                SetMessage(MonitorStatusText, entries.Count == 0 && empty.Visibility != Visibility.Visible
                    ? "暂时无法读取{0}，可点击刷新重试。"
                    : "暂时无法刷新{0}，下方显示上次读取的内容。", label);
        }
        finally
        {
            if (ReferenceEquals(monitorRequest, request))
            {
                monitorRequest = null;
                RefreshMonitorButton.IsEnabled = !closed && monitorAddress is not null;
            }
        }
    }

    private void CloseMonitor()
    {
        monitorTimer?.Stop();
        CancelMonitorRequest();
    }

    private void CancelMonitorRequest()
    {
        var request = monitorRequest;
        monitorRequest = null;
        request?.Cancel();
    }

    private async void OnRefreshMonitor(object sender, RoutedEventArgs e) => await RefreshMonitorAsync();
}
