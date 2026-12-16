using System.IO;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace Pdf2zh.Launcher;

public partial class MainWindow : Window
{
    private enum UiState { Preparing, Ready, Starting, Running, Stopping, Updating }

    private readonly StartupPreparation preparation = new();
    private readonly CancellationTokenSource launcherLifetime = new();
    private readonly LauncherLog launcherLog = new(LauncherConfig.LogDirectory);
    private readonly List<string> pendingLogLines = new();
    private readonly LauncherTray? tray;
    private UiState state = UiState.Preparing;
    private DispatcherQueueTimer? logFlushTimer;
    private readonly LauncherUpdateCoordinator launcherUpdates = new();
    private readonly ServerSessionController sessions;
    private ServerSession? Session => sessions.Current;
    private bool serverInstalled;
    private bool exitFromTray;
    private bool closeAfterStop;
    private bool closePromptOpen;
    private bool logScrollQueued;
    private ScrollViewer? logScrollViewer;
    private bool closed;

    public MainWindow()
    {
        InitializeComponent();
        SystemBackdrop = new MicaBackdrop();
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Launcher.ico");
        if (File.Exists(iconPath))
            AppWindow.SetIcon(iconPath);
        sessions = new ServerSessionController(action => DispatcherQueue.TryEnqueue(() => action()), launcherLog.Write);
        LauncherNavigation.SelectionChanged += OnNavigationSelectionChanged;
        LauncherNavigation.SelectedItem = HomeNavigationItem;
        tray = new LauncherTray(WinRT.Interop.WindowNative.GetWindowHandle(this), iconPath,
            action => DispatcherQueue.TryEnqueue(() => HandleTrayCommand(action)), TrayActionEnabled);
        StatusText.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => UpdateTrayTooltip());
        UpdateTrayTooltip();
        CenterOnPrimaryDisplay();
        AppWindow.Closing += OnClosing;
        Closed += (_, _) =>
        {
            closed = true;
            tray?.Dispose();
            logFlushTimer?.Stop();
            launcherLifetime.Cancel();
            CloseMonitor();
            sessions.Dispose();
            launcherLog.Dispose();
        };
    }

    private void UpdateTrayTooltip()
    {
        var status = StatusText.Text?.Trim() ?? "";
        var address = sessions.Endpoint?.Address.AbsoluteUri ?? "";
        var tip = string.IsNullOrEmpty(status) ? "PDF2zh Launcher" : $"PDF2zh Launcher · {status}";
        if (!string.IsNullOrEmpty(address) && tip.Length + address.Length + 3 <= 127)
            tip += $" · {address}";
        tray?.SetTooltip(tip);
    }

    private void CenterOnPrimaryDisplay()
    {
        var workArea = DisplayArea.Primary.WorkArea;
        var width = Math.Min(1120, Math.Max(720, workArea.Width - 32));
        var height = Math.Min(820, Math.Max(560, workArea.Height - 32));
        AppWindow.MoveAndResize(new RectInt32(
            workArea.X + (workArea.Width - width) / 2,
            workArea.Y + (workArea.Height - height) / 2,
            width,
            height));
    }

    private void ShowUpdateProgress(string text)
    {
        UpdateProgressPanel.Visibility = Visibility.Visible;
        UpdateProgressText.Text = text;
        UpdateProgressBar.IsIndeterminate = true;
        UpdateProgressBar.Value = 0;
    }

    private void ShowUpdateDownloadProgress(string label, long received, long total)
    {
        UpdateProgressPanel.Visibility = Visibility.Visible;
        UpdateProgressText.Text = FormatDownloadStatus(label, received, total);
        if (total > 0)
        {
            UpdateProgressBar.IsIndeterminate = false;
            UpdateProgressBar.Value = Math.Clamp(received * 100.0 / total, 0, 100);
        }
        else
        {
            UpdateProgressBar.IsIndeterminate = true;
        }
    }

    private void HideUpdateProgress()
    {
        UpdateProgressPanel.Visibility = Visibility.Collapsed;
        UpdateProgressBar.IsIndeterminate = false;
        UpdateProgressBar.Value = 0;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Root.Loaded -= OnLoaded;
        ToolTipService.SetToolTip(ServerVersionText, ManagedServer.DirectoryPath);
        LauncherReleaseLink.NavigateUri = LauncherUpdates.ReleasesPage;
        try
        {
            launcherUpdates.ReadCurrentVersion();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogError("读取启动器版本失败", ex);
        }
        logFlushTimer = DispatcherQueue.CreateTimer();
        logFlushTimer.Interval = TimeSpan.FromMilliseconds(LauncherConfig.LogFlushIntervalMilliseconds);
        logFlushTimer.Tick += (_, _) => FlushLogBuffer();
        logFlushTimer.Start();
        await PrepareServerAsync();
    }

    private async void OnCheckLauncherUpdate(object sender, RoutedEventArgs e) => await CheckLauncherUpdateAsync();

    private bool CanInstallLauncherUpdate() =>
        !closed && !closeAfterStop && !closePromptOpen && !savingPort && state == UiState.Ready && Session is null;

    private void ResumeLauncherUpdate()
    {
        if (launcherUpdates.HasPendingInstall && !launcherUpdates.IsBusy && CanInstallLauncherUpdate())
            DispatcherQueue.TryEnqueue(() =>
            {
                if (launcherUpdates.HasPendingInstall && CanInstallLauncherUpdate())
                    _ = CheckLauncherUpdateAsync();
            });
    }

    private async Task CheckLauncherUpdateAsync()
    {
        if (state == UiState.Updating || savingPort)
            return;
        try
        {
            if (await launcherUpdates.RunAsync(CanInstallLauncherUpdate, RefreshLauncherUpdateUi,
                    page => LauncherReleaseLink.NavigateUri = page, ShowUpdateProgress,
                    (label, received, total) => DispatcherQueue.TryEnqueue(() =>
                    {
                        if (!closed && launcherUpdates.IsBusy)
                            ShowUpdateDownloadProgress(label, received, total);
                    }),
                    LogLauncherUpdate, launcherLifetime.Token))
            {
                closeAfterStop = true;
                Close();
            }
        }
        catch (OperationCanceledException) when (launcherLifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            LogError("启动器更新", ex);
        }
    }

    private void RefreshLauncherUpdateUi()
    {
        if (closed)
            return;
        if (!launcherUpdates.IsBusy)
            HideUpdateProgress();
        UpdateUi();
    }

    private async Task PrepareServerAsync()
    {
        if (serverInstalled || state is not (UiState.Preparing or UiState.Ready))
            return;
        ApplyState(UiState.Preparing);
        StatusText.Text = "正在准备内置 Server…";
        try
        {
            await Task.Run(ManagedServer.EnsureInstalled);
            serverInstalled = true;
            ShowInstalledVersion();
            StatusText.Text = "点击「启动 Server」运行内置环境。";
        }
        catch (Exception ex)
        {
            serverInstalled = false;
            LogError("准备内置 Server 失败", ex);
            StatusText.Text = "内置 Server 准备失败，可点击「重试准备」。";
        }
        finally
        {
            LoadPortSettings();
            ApplyState(UiState.Ready);
            ResumeLauncherUpdate();
        }
    }

    private async void OnRetryPrepare(object sender, RoutedEventArgs e)
    {
        try
        {
            await PrepareServerAsync();
        }
        catch (Exception ex)
        {
            LogError("重试准备失败", ex);
        }
    }

    private void ShowInstalledVersion()
    {
        var serverVersion = $"内置 Server {ManagedServer.InstalledVersion?.ToString() ?? "未知版本"}";
        var mode = launcherUpdates.IsInstalled ? "安装版" : "便携版";
        ServerVersionText.Text = launcherUpdates.CurrentVersion is { } launcher
            ? $"{mode} v{launcher} · {serverVersion}"
            : $"{mode} · {serverVersion}";
    }

    private static string FormatDownloadStatus(string label, long received, long total)
    {
        if (total <= 0)
            return $"{label} {FormatBytes(received)}";
        var percent = Math.Clamp(received * 100 / total, 0, 100);
        return $"{label} {percent}%（{FormatBytes(received)} / {FormatBytes(total)}）";
    }

    private static string FormatBytes(long bytes)
    {
        const double Kilobyte = 1024;
        if (bytes < Kilobyte)
            return $"{bytes} B";
        if (bytes < Kilobyte * Kilobyte)
            return $"{bytes / Kilobyte:0.0} KB";
        if (bytes < Kilobyte * Kilobyte * Kilobyte)
            return $"{bytes / (Kilobyte * Kilobyte):0.0} MB";
        return $"{bytes / (Kilobyte * Kilobyte * Kilobyte):0.00} GB";
    }

    private void LogLauncherUpdate(string message)
    {
        AppendLog($"启动器更新：{message}");
    }

    private async void OnUpdateServer(object sender, RoutedEventArgs e)
    {
        try
        {
            await UpdateServerAsync();
        }
        catch (Exception ex)
        {
            LogError("同步 Server 上游失败", ex);
            StatusText.Text = "同步上游更新失败，可查看日志后重试。";
        }
    }

    private async Task UpdateServerAsync()
    {
        if (state != UiState.Ready || !serverInstalled || Session is not null || launcherUpdates.IsBusy || savingPort)
            return;
        ApplyState(UiState.Updating);
        StatusText.Text = "正在同步 Server 上游…";
        ShowUpdateProgress("正在检查本机 Server…");
        try
        {
            if (await ServerDiscovery.DiscoverAsync(ManagedServer.DirectoryPath, CancellationToken.None) is not null)
            {
                StatusText.Text = "请先停止正在运行的 PDF2zh Server，再同步更新。";
                return;
            }

            const string downloadLabel = "正在下载 Server 更新";
            var result = await Task.Run(() => ManagedServer.UpdateAsync(
                message => DispatcherQueue.TryEnqueue(() => ShowUpdateProgress(message)),
                (received, total) =>
                {
                    DispatcherQueue.TryEnqueue(() => ShowUpdateDownloadProgress(downloadLabel, received, total));
                }));
            AppendLog(result);
            StatusText.Text = result;
            ShowInstalledVersion();
        }
        catch (Exception ex)
        {
            LogError("同步 Server 上游失败", ex);
            StatusText.Text = "同步上游更新失败，可查看日志后重试。";
        }
        finally
        {
            HideUpdateProgress();
            ApplyState(UiState.Ready);
            ResumeLauncherUpdate();
        }
    }

    private void ApplyState(UiState next)
    {
        state = next;
        UpdateUi();
    }

    private void UpdateUi()
    {
        var busy = state is UiState.Preparing or UiState.Starting or UiState.Stopping or UiState.Updating;
        StatusProgress.IsActive = busy;
        StatusProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        LauncherUpdateButton.IsEnabled = !launcherUpdates.IsBusy && state != UiState.Updating &&
            !launcherLifetime.IsCancellationRequested && !savingPort;
        UpdateButton.IsEnabled = state == UiState.Ready && serverInstalled && !launcherUpdates.IsBusy && !savingPort;
        RetryPrepareButton.Visibility = state == UiState.Ready && !serverInstalled
            ? Visibility.Visible : Visibility.Collapsed;
        StartButton.IsEnabled = state == UiState.Ready && serverInstalled && !savingPort;
        StartButton.Content = preparation.Failed ? "重试启动" : "启动 Server";
        StopButton.IsEnabled = Session is not null && (state is UiState.Running or UiState.Starting);
        StopButton.Content = "停止 Server";
        UpdateSidebar();
        UpdateMonitor();
        UpdateTrayTooltip();
    }

    private async void OnStart(object sender, RoutedEventArgs e)
    {
        if (state != UiState.Ready || !serverInstalled || Session is not null || savingPort)
            return;

        preparation.Reset();
        AppendLog("开始启动准备。");
        var target = sessions.Create(HandleServerOutput, ApplyEndpoint, OnServerLost, OnManagedServerExited);
        ApplyState(UiState.Starting);
        StatusText.Text = "正在查找本机 PDF2zh Server…";
        try
        {
            var endpoint = await sessions.StartAsync(target);
            if (!ReferenceEquals(Session, target) || state != UiState.Starting)
                return;
            if (endpoint is { } connected)
            {
                ApplyEndpoint(connected);
                return;
            }

            preparation.MarkFailed();
            AppendLog($"Server 未能启动（退出码 {target.ExitCode}）。");
            StatusText.Text = "Server 未能启动，请查看日志后重试。";
        }
        catch (OperationCanceledException) when (target.StartupCancelled)
        {
            return;
        }
        catch (Exception ex)
        {
            LogError("启动 Server 失败", ex);
            if (!ReferenceEquals(Session, target) || state != UiState.Starting)
                return;
            preparation.MarkFailed();
            StatusText.Text = "启动失败。可查看日志后重试。";
        }

        try
        {
            await target.StopAsync();
        }
        catch (Exception ex)
        {
            LogError("清理 Server 进程失败", ex);
            if (ReferenceEquals(Session, target) && state == UiState.Starting)
            {
                StatusText.Text = "启动失败且清理未完成，请重试停止。";
                ApplyState(UiState.Running);
            }
            return;
        }
        if (ReferenceEquals(Session, target) && state == UiState.Starting)
        {
            sessions.Release(target);
            ApplyState(UiState.Ready);
            ResumeLauncherUpdate();
        }
    }

    private void ApplyEndpoint(ServerEndpoint endpoint)
    {
        if (state is not (UiState.Starting or UiState.Running))
            return;
        if (Session is { IsManaged: true } && endpoint.IsBundled && preparation.TryMarkServerStarted())
            AppendLog("Server 启动阶段完成。");
        StatusText.Text = endpoint.Phase switch
        {
            "pending" => "Server 已连接，正在启动资源检查…",
            "engine" => "正在创建或检查默认翻译引擎环境…",
            "assets" => "正在检查或下载模型和字体…",
            "ready" => "Server 和默认翻译资源已就绪。",
            "failed" => Session is { IsManaged: false }
                ? "预热失败。请在原启动窗口查看日志；首个翻译任务会重试。"
                : "预热失败。请查看日志，或停止后重新启动。首个翻译任务也会重试。",
            "cancelled" => "资源准备已取消。",
            _ => "Server 已连接。",
        };
        if (state == UiState.Starting)
            ApplyState(UiState.Running);
        else if (state == UiState.Running)
            UpdateUi();
    }

    private void OnServerLost()
    {
        if (state is not (UiState.Running or UiState.Starting))
            return;
        if (Session is not { } current)
            return;
        if (!current.IsManaged)
        {
            sessions.Release(current);
            ApplyState(UiState.Ready);
            ResumeLauncherUpdate();
            StatusText.Text = "Server 已断开。点击「启动 Server」重新连接。";
        }
        else
        {
            UpdateUi();
            StatusText.Text = "正在重新连接 Server…";
        }
    }

    private void OnManagedServerExited(int exitCode)
    {
        if (state is UiState.Stopping or UiState.Preparing or UiState.Updating)
            return;
        if (Session is not { } current)
            return;
        preparation.MarkFailed(!preparation.IsCompleted("server"));
        AppendLog($"Server 已退出（退出码 {exitCode}）。");
        sessions.Release(current);
        if (state is UiState.Running or UiState.Starting)
        {
            ApplyState(UiState.Ready);
            ResumeLauncherUpdate();
        }
        StatusText.Text = $"Server 已退出（退出码 {exitCode}）。可查看日志后重试。";
    }

    private async void OnStop(object sender, RoutedEventArgs e)
    {
        try
        {
            await StopServerAsync();
        }
        catch (Exception ex)
        {
            LogError("停止 Server 失败", ex);
        }
    }

    private async Task<bool> StopServerAsync()
    {
        if (state is not (UiState.Running or UiState.Starting) || Session is not { } target)
            return false;
        ApplyState(UiState.Stopping);
        StatusText.Text = "正在停止 Server…";
        try
        {
            var stopped = await target.StopAsync();
            sessions.Release(target);
            StatusText.Text = stopped ? "Server 已停止。" : "已断开 Server 连接。";
            ApplyState(UiState.Ready);
            ResumeLauncherUpdate();
            return true;
        }
        catch (Exception ex)
        {
            LogError("停止 Server 失败", ex);
            StatusText.Text = "停止失败，请查看日志。";
            if (Session is not null)
            {
                ApplyState(UiState.Running);
            }
            else
            {
                ApplyState(UiState.Ready);
                ResumeLauncherUpdate();
            }
            return false;
        }
    }

    private bool TrayActionEnabled(LauncherTray.Action action) => action switch
    {
        LauncherTray.Action.Monitor => state == UiState.Running && sessions.Endpoint is not null,
        LauncherTray.Action.Stop => Session is not null && (state is UiState.Running or UiState.Starting),
        _ => true,
    };

    private void HandleTrayCommand(LauncherTray.Action action)
    {
        switch (action)
        {
            case LauncherTray.Action.Show:
                ShowLauncherWindow();
                break;
            case LauncherTray.Action.Monitor:
                LauncherNavigation.SelectedItem = MonitorNavigationItem;
                ShowLauncherWindow();
                break;
            case LauncherTray.Action.Stop:
                _ = StopFromTrayAsync();
                break;
            case LauncherTray.Action.Exit:
                ShowLauncherWindow();
                exitFromTray = true;
                Close();
                break;
        }
    }

    private async Task StopFromTrayAsync()
    {
        try
        {
            await StopServerAsync();
        }
        catch (Exception ex)
        {
            LogError("托盘停止 Server 失败", ex);
        }
    }

    private void ShowLauncherWindow()
    {
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter presenter &&
            presenter.State == OverlappedPresenterState.Minimized)
            presenter.Restore();
        Activate();
    }

    private void AppendLog(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;
        pendingLogLines.Add(line);
        launcherLog.Write(line);
    }

    private void LogError(string context, Exception exception)
    {
        var message = $"{context}：{exception}";
        pendingLogLines.Add(message);
        launcherLog.Write(message);
    }

    private void FlushLogBuffer()
    {
        if (pendingLogLines.Count == 0)
            return;
        var appended = string.Join(Environment.NewLine, pendingLogLines) + Environment.NewLine;
        pendingLogLines.Clear();
        var combined = LogText.Text + appended;
        if (combined.Length > LauncherConfig.MaxLogCharacters)
            combined = combined[^LauncherConfig.MaxLogCharacters..];
        logScrollViewer ??= FindLogScrollViewer(LogText);
        var follow = logScrollViewer is null ||
                     logScrollViewer.ScrollableHeight - logScrollViewer.VerticalOffset < 20;
        LogText.Text = combined;
        if (follow && !logScrollQueued)
        {
            logScrollQueued = true;
            DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
            {
                logScrollQueued = false;
                logScrollViewer ??= FindLogScrollViewer(LogText);
                logScrollViewer?.ChangeView(null, logScrollViewer.ScrollableHeight, null, true);
            });
        }
    }

    private static ScrollViewer? FindLogScrollViewer(DependencyObject element)
    {
        if (element is ScrollViewer viewer)
            return viewer;
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
        {
            if (FindLogScrollViewer(VisualTreeHelper.GetChild(element, i)) is { } child)
                return child;
        }
        return null;
    }

    private void HandleServerOutput(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;
        if (!StartupProtocol.TryParse(line, out var startupEvent))
        {
            AppendLog(line);
            return;
        }
        if (state != UiState.Starting && startupEvent.Kind is StartupEventKind.Stage or StartupEventKind.Error)
            return;
        switch (startupEvent.Kind)
        {
            case StartupEventKind.Stage:
                HandleStageEvent(startupEvent.Stage ?? "", startupEvent.Status ?? "");
                break;
            case StartupEventKind.Error:
                HandleStartupError(startupEvent.Message ?? "Server 启动脚本报告了错误。");
                break;
            case StartupEventKind.Log:
                AppendLog(startupEvent.Message);
                break;
        }
    }

    private void HandleStageEvent(string stage, string status)
    {
        if (!StartupPreparation.TryGetLabel(stage, out var label) || !preparation.ApplyStage(stage, status))
            return;
        var stateText = status switch
        {
            "running" => "进行中…",
            "done" => "完成",
            _ => status,
        };
        AppendLog($"启动准备 · {label}：{stateText}");
        if (status == "running")
        {
            StatusText.Text = $"正在准备：{label}…";
        }
        else if (status == "done" && preparation.CurrentStage is null &&
                 StatusText.Text.StartsWith("正在准备：", StringComparison.Ordinal))
        {
            StatusText.Text = "正在启动 Server…";
        }
    }

    private void HandleStartupError(string message)
    {
        preparation.MarkFailed();
        UpdateUi();
        AppendLog($"启动准备失败：{message}");
    }

    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs e)
    {
        if (closeAfterStop)
            return;
        var requestedExit = exitFromTray;
        exitFromTray = false;
        var busy = state is UiState.Preparing or UiState.Starting or UiState.Stopping or UiState.Updating;
        if (!requestedExit && tray?.Available == true && !closePromptOpen)
        {
            e.Cancel = true;
            AppWindow.Hide();
            return;
        }
        if (busy || closePromptOpen)
        {
            e.Cancel = true;
            return;
        }

        if (Session is { IsManaged: true })
        {
            e.Cancel = true;
            closePromptOpen = true;
            try
            {
                var dialog = new ContentDialog
                {
                    XamlRoot = Root.XamlRoot,
                    Title = "关闭 PDF2zh Server",
                    Content = "关闭窗口会停止本次启动的 Server，并中断正在运行的翻译。",
                    PrimaryButtonText = "停止并关闭",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close,
                };
                if (await dialog.ShowAsync() == ContentDialogResult.Primary && await StopServerAsync())
                {
                    closeAfterStop = true;
                    Close();
                }
            }
            catch (Exception ex)
            {
                LogError("关闭前停止 Server 失败", ex);
            }
            finally
            {
                closePromptOpen = false;
                ResumeLauncherUpdate();
            }
            return;
        }

        sessions.Dispose();
        launcherLifetime.Cancel();
    }
}
