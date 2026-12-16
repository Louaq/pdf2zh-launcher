using System.ComponentModel;
using System.Diagnostics;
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
    private DispatcherQueueTimer? launcherUpdateTimer;
    private DispatcherQueueTimer? logFlushTimer;
    private SemanticVersion? launcherInstalledVersion;
    private SemanticVersion? launcherVersion;
    private LauncherUpdates.Downloaded? pendingLauncherUpdate;
    private ServerSession? session;
    private CancellationTokenSource? startCancellation;
    private ServerEndpoint? connectedServer;
    private bool serverInstalled;
    private bool checkingLauncherUpdate;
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
        tray = new LauncherTray(WinRT.Interop.WindowNative.GetWindowHandle(this), iconPath,
            action => DispatcherQueue.TryEnqueue(() => HandleTrayCommand(action)), TrayActionEnabled);
        StatusText.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => UpdateTrayTooltip());
        AddressText.RegisterPropertyChangedCallback(TextBlock.TextProperty, (_, _) => UpdateTrayTooltip());
        UpdateTrayTooltip();
        CenterOnPrimaryDisplay();
        AppWindow.Closing += OnClosing;
        Closed += (_, _) =>
        {
            closed = true;
            tray?.Dispose();
            launcherUpdateTimer?.Stop();
            logFlushTimer?.Stop();
            launcherLifetime.Cancel();
            session?.Dispose();
            session = null;
            launcherLog.Dispose();
        };
    }

    private void UpdateTrayTooltip()
    {
        var status = StatusText.Text?.Trim() ?? "";
        var address = AddressText.Text?.Trim() ?? "";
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

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Root.Loaded -= OnLoaded;
        ToolTipService.SetToolTip(ServerVersionText, ManagedServer.DirectoryPath);
        LauncherReleaseLink.NavigateUri = LauncherUpdates.ReleasesPage;
        try
        {
            launcherInstalledVersion = LauncherUpdates.InstalledVersion();
            launcherVersion = launcherInstalledVersion ?? LauncherUpdates.PortableVersion();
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
        if (launcherInstalledVersion is not null)
        {
            launcherUpdateTimer = DispatcherQueue.CreateTimer();
            launcherUpdateTimer.Interval = TimeSpan.FromHours(1);
            launcherUpdateTimer.Tick += (_, _) => _ = CheckLauncherUpdateAsync();
            launcherUpdateTimer.Start();
            await CheckLauncherUpdateAsync();
        }
    }

    private async void OnCheckLauncherUpdate(object sender, RoutedEventArgs e)
    {
        try
        {
            await CheckLauncherUpdateAsync(manual: true);
        }
        catch (Exception ex)
        {
            LogError("检查启动器更新失败", ex);
        }
    }

    private async Task CheckLauncherUpdateAsync(bool manual = false)
    {
        if ((!manual && launcherInstalledVersion is null) || checkingLauncherUpdate ||
            launcherLifetime.IsCancellationRequested)
            return;

        checkingLauncherUpdate = true;
        LauncherUpdateButton.IsEnabled = false;
        var cancellation = launcherLifetime.Token;
        try
        {
            if (pendingLauncherUpdate is null)
            {
                LogLauncherUpdate("正在检查 GitHub 上的启动器版本…");
                var release = await LauncherUpdates.FindLatestAsync(cancellation);
                LauncherReleaseLink.NavigateUri = release.Page;
                if (launcherVersion is { } current && release.Version.CompareTo(current) <= 0)
                {
                    LogLauncherUpdate($"当前版本 v{current} 已是最新版本。");
                    return;
                }
                if (launcherInstalledVersion is null)
                {
                    LogLauncherUpdate($"GitHub 最新版 v{release.Version} · 请手动下载便携 ZIP");
                    return;
                }
                if (release.Installer is not { } candidate)
                {
                    LogLauncherUpdate($"v{release.Version} 暂无安装版附件。");
                    return;
                }

                var downloadLabel = $"正在下载启动器 v{release.Version}";
                var lastBucket = -1;
                LogLauncherUpdate($"发现 v{release.Version}，正在下载安装包…");
                pendingLauncherUpdate = await LauncherUpdates.DownloadAsync(candidate, cancellation, (received, total) =>
                    DispatcherQueue.TryEnqueue(() =>
                    {
                        var bucket = total > 0 ? Math.Clamp((int)(received * 100 / total), 0, 100) / 20 : 0;
                        if (bucket != lastBucket || (total > 0 && received >= total))
                        {
                            lastBucket = bucket;
                            AppendLog($"启动器更新：{FormatDownloadStatus(downloadLabel, received, total)}");
                        }
                    }));
                LogLauncherUpdate($"v{release.Version} 已下载并校验，将在内置 Server 停止后安装。");
            }

            if (session is not null || state != UiState.Ready || closePromptOpen)
                return;
            if (await ServerDiscovery.DiscoverAsync(ManagedServer.DirectoryPath, cancellation) is { IsBundled: true })
                return;
            if (session is not null || state != UiState.Ready || closePromptOpen)
                return;

            cancellation.ThrowIfCancellationRequested();
            LauncherUpdates.ScheduleInstall(pendingLauncherUpdate);
            LogLauncherUpdate($"正在安装启动器 v{pendingLauncherUpdate.Release.Version}…");
            closeAfterStop = true;
            Close();
        }
        catch (OperationCanceledException) when (launcherLifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            LogError("启动器更新", ex);
        }
        finally
        {
            checkingLauncherUpdate = false;
            if (!closed)
                LauncherUpdateButton.IsEnabled = !launcherLifetime.IsCancellationRequested;
        }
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
            ApplyState(UiState.Ready);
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
        var mode = launcherInstalledVersion is null ? "便携版" : "安装版";
        ServerVersionText.Text = launcherVersion is { } launcher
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
        if (state != UiState.Ready || !serverInstalled || session is not null)
            return;
        ApplyState(UiState.Updating);
        StatusText.Text = "正在检查本机 Server…";
        try
        {
            if (await ServerDiscovery.DiscoverAsync(ManagedServer.DirectoryPath, CancellationToken.None) is not null)
            {
                StatusText.Text = "请先停止正在运行的 PDF2zh Server，再同步更新。";
                return;
            }

            const string downloadLabel = "正在下载 Server 更新";
            var lastBucket = -1;
            var result = await Task.Run(() => ManagedServer.UpdateAsync(
                message => DispatcherQueue.TryEnqueue(() =>
                {
                    StatusText.Text = message;
                    AppendLog(message);
                }),
                (received, total) => DispatcherQueue.TryEnqueue(() =>
                {
                    var bucket = total > 0 ? Math.Clamp((int)(received * 100 / total), 0, 100) / 20 : 0;
                    if (bucket != lastBucket || (total > 0 && received >= total))
                    {
                        lastBucket = bucket;
                        var text = FormatDownloadStatus(downloadLabel, received, total);
                        StatusText.Text = text;
                        AppendLog($"Server 更新：{text}");
                    }
                })));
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
            ApplyState(UiState.Ready);
        }
    }

    private void ApplyState(UiState next)
    {
        state = next;
        UpdateUi();
        if (next == UiState.Ready && pendingLauncherUpdate is not null && !checkingLauncherUpdate &&
            !launcherLifetime.IsCancellationRequested)
            DispatcherQueue.TryEnqueue(() => _ = CheckLauncherUpdateAsync());
    }

    private void UpdateUi()
    {
        var busy = state is UiState.Preparing or UiState.Starting or UiState.Stopping or UiState.Updating;
        StatusProgress.IsActive = busy;
        StatusProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        LauncherUpdateButton.IsEnabled = !checkingLauncherUpdate && !launcherLifetime.IsCancellationRequested;
        UpdateButton.IsEnabled = state == UiState.Ready && serverInstalled;
        RetryPrepareButton.Visibility = state == UiState.Ready && !serverInstalled
            ? Visibility.Visible : Visibility.Collapsed;
        StartButton.IsEnabled = state == UiState.Ready && serverInstalled;
        StartButton.Content = preparation.Failed ? "重试启动" : "启动 Server";
        StopButton.IsEnabled = session is not null && (state is UiState.Running or UiState.Starting);
        StopButton.Content = "停止 Server";
        MonitorButton.IsEnabled = state == UiState.Running && connectedServer is not null;
    }

    private async void OnStart(object sender, RoutedEventArgs e)
    {
        try
        {
            await StartServerAsync();
        }
        catch (Exception ex)
        {
            LogError("启动 Server 失败", ex);
            preparation.MarkFailed();
            StatusText.Text = "启动失败。可查看日志后重试。";
            if (session is not null)
                await CleanupSessionAsync(session);
            if (state is UiState.Starting or UiState.Stopping)
                ApplyState(UiState.Ready);
        }
    }

    private async Task StartServerAsync()
    {
        if (state != UiState.Ready || !serverInstalled)
            return;
        preparation.Reset();
        AppendLog("开始启动准备。");
        connectedServer = null;
        AddressText.Text = "";
        var cancellation = new CancellationTokenSource();
        var newSession = new ServerSession(
            ManagedServer.DirectoryPath,
            action => DispatcherQueue.TryEnqueue(() => action()),
            QueueLog,
            ApplyEndpoint,
            OnServerLost,
            OnManagedServerExited,
            message => launcherLog.Write(message));
        session = newSession;
        startCancellation = cancellation;
        ApplyState(UiState.Starting);
        StatusText.Text = "正在查找本机 PDF2zh Server…";
        try
        {
            var started = await newSession.StartAsync(cancellation.Token);
            if (!started || !ReferenceEquals(session, newSession))
            {
                if (!cancellation.IsCancellationRequested && ReferenceEquals(session, newSession))
                {
                    preparation.MarkFailed(!preparation.IsCompleted("server"));
                    StatusText.Text = "Server 未能启动，请查看日志后重试。";
                }
                await CleanupSessionAsync(newSession);
                if (state == UiState.Starting)
                    ApplyState(UiState.Ready);
                return;
            }
            ApplyState(UiState.Running);
            if (newSession.Endpoint is { } endpoint)
                ApplyEndpoint(endpoint);
            else if (connectedServer is null)
                StatusText.Text = "正在等待 Server 就绪…";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            await CleanupSessionAsync(newSession);
            if (state == UiState.Starting)
                ApplyState(UiState.Ready);
        }
        catch (Exception ex)
        {
            LogError("启动 Server 失败", ex);
            preparation.MarkFailed();
            StatusText.Text = "启动失败。可查看日志后重试。";
            await CleanupSessionAsync(newSession);
            if (state == UiState.Starting)
                ApplyState(UiState.Ready);
        }
        finally
        {
            if (ReferenceEquals(startCancellation, cancellation))
                startCancellation = null;
            cancellation.Dispose();
        }
    }

    private async Task CleanupSessionAsync(ServerSession target)
    {
        try
        {
            await target.StopAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            LogError("清理 Server 进程失败", ex);
        }
        if (ReferenceEquals(session, target))
            session = null;
        try { target.Dispose(); }
        catch (Exception ex) { LogError("释放 Server 会话失败", ex); }
        connectedServer = null;
        AddressText.Text = "";
    }

    private void ApplyEndpoint(ServerEndpoint endpoint)
    {
        if (state is not (UiState.Starting or UiState.Running))
            return;
        connectedServer = endpoint;
        if (session is { IsManaged: true } && endpoint.IsBundled && preparation.TryMarkServerStarted())
            AppendLog("Server 启动阶段完成。");
        AddressText.Text = endpoint.Address.AbsoluteUri;
        StatusText.Text = endpoint.Phase switch
        {
            "pending" => "Server 已连接，正在启动资源检查…",
            "engine" => "正在创建或检查默认翻译引擎环境…",
            "assets" => "正在检查或下载模型和字体…",
            "ready" => "Server 和默认翻译资源已就绪。",
            "failed" => session is { IsManaged: false }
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
        connectedServer = null;
        AddressText.Text = "";
        if (session is null)
            return;
        if (!session.IsManaged)
        {
            var lost = session;
            session = null;
            lost.Dispose();
            ApplyState(UiState.Ready);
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
        if (session is null)
            return;
        preparation.MarkFailed(!preparation.IsCompleted("server"));
        AppendLog($"Server 已退出（退出码 {exitCode}）。");
        connectedServer = null;
        AddressText.Text = "";
        var exited = session;
        session = null;
        exited.Dispose();
        if (state is UiState.Running or UiState.Starting)
            ApplyState(UiState.Ready);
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
        if (state is not (UiState.Running or UiState.Starting) || session is null)
            return false;
        var previousState = state;
        var target = session;
        ApplyState(UiState.Stopping);
        StatusText.Text = "正在停止 Server…";
        startCancellation?.Cancel();
        try
        {
            await target.StopAsync(CancellationToken.None);
            if (ReferenceEquals(session, target))
                session = null;
            target.Dispose();
            connectedServer = null;
            AddressText.Text = "";
            StatusText.Text = "Server 已停止。";
            ApplyState(UiState.Ready);
            return true;
        }
        catch (Exception ex)
        {
            LogError("停止 Server 失败", ex);
            StatusText.Text = "停止失败，请查看日志。";
            if (session is not null)
                ApplyState(previousState);
            else
                ApplyState(UiState.Ready);
            return false;
        }
    }

    private bool TrayActionEnabled(LauncherTray.Action action) => action switch
    {
        LauncherTray.Action.Monitor => state == UiState.Running && connectedServer is not null,
        LauncherTray.Action.Stop => session is not null && (state is UiState.Running or UiState.Starting),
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
                OpenMonitor();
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

    private void QueueLog(Process source, string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;
        _ = DispatcherQueue.TryEnqueue(() =>
        {
            if (closed)
                return;
            if (StartupProtocol.TryParse(line, out var startupEvent))
            {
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
                return;
            }
            AppendLog(line);
        });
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

    private void OnMonitor(object sender, RoutedEventArgs e) => OpenMonitor();

    private void OpenMonitor()
    {
        if (state != UiState.Running || connectedServer is not { } endpoint)
            return;
        try
        {
            Process.Start(new ProcessStartInfo(endpoint.Address.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        }
        catch (Win32Exception ex)
        {
            LogError("打开翻译监控失败", ex);
        }
    }

    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs e)
    {
        if (closeAfterStop)
            return;
        var requestedExit = exitFromTray;
        exitFromTray = false;
        var busy = state is UiState.Preparing or UiState.Starting or UiState.Stopping or UiState.Updating;
        if (!requestedExit && tray?.Available == true && !closePromptOpen && (session is not null || busy))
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

        if (session is { IsManaged: true })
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
            }
            return;
        }

        if (session is { } external)
        {
            session = null;
            external.Dispose();
        }
        launcherLifetime.Cancel();
    }
}
