using System.IO;
using System.Text.RegularExpressions;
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
    private readonly Dictionary<string, string> downloadLogLines = new();
    private string logHistory = "";
    private bool downloadLogChanged;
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
    private const double LogBottomTolerance = 0.5;
    private bool followLogTail = true;
    private bool logScrollQueued;
    private double lastLogVerticalOffset;
    private bool closed;

    public MainWindow()
    {
        InitializeComponent();
        SystemBackdrop = new MicaBackdrop();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(WindowDragRegion);
        LauncherNavigation.RegisterPropertyChangedCallback(NavigationView.IsPaneOpenProperty, (_, _) => UpdateTitleBarPosition());
        LauncherNavigation.DisplayModeChanged += (_, _) => UpdateTitleBarPosition();
        UpdateTitleBarPosition();
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Launcher.ico");
        if (File.Exists(iconPath))
            AppWindow.SetIcon(iconPath);
        sessions = new ServerSessionController(action => DispatcherQueue.TryEnqueue(() => action()), launcherLog.Write);
        LoadLauncherPreferences();
        InitializeMonitor();
        LauncherNavigation.SelectionChanged += OnNavigationSelectionChanged;
        LauncherNavigation.SelectedItem = HomeNavigationItem;
        tray = new LauncherTray(WinRT.Interop.WindowNative.GetWindowHandle(this), iconPath,
            action => DispatcherQueue.TryEnqueue(() => HandleTrayCommand(action)), TrayActionEnabled,
            preferences.CloseToTray);
        InitializeSettings();
        InitializeAppNotifications();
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
            CloseTranslationNotifications();
            UnregisterAppNotifications();
            sessions.Dispose();
            FinishDownloadProgress();
            launcherLog.Dispose();
        };
    }

    private void UpdateTitleBarPosition()
    {
        var left = LauncherNavigation.DisplayMode switch
        {
            NavigationViewDisplayMode.Minimal => 100,
            _ when LauncherNavigation.IsPaneOpen => 48,
            _ => LauncherNavigation.CompactPaneLength + 24,
        };
        WindowTitleIdentity.Margin = new Thickness(left - 48, 0, 0, 0);
        UpdateBackButton();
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

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Root.Loaded -= OnLoaded;
        ToolTipService.SetToolTip(ServerVersionText, ManagedServer.DirectoryPath);
        LauncherReleaseLink.NavigateUri = LauncherUpdates.ReleasesPage;
        try
        {
            launcherUpdates.ReadCurrentVersion();
            LauncherUpdateVersionText.Text = launcherUpdates.CurrentVersion is { } version ? $"版本 {version}" : "本地构建";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LauncherUpdateVersionText.Text = "版本不可用";
            ReportUpdateError(LauncherUpdateStatusText, "读取启动器版本失败", ex);
        }
        logFlushTimer = DispatcherQueue.CreateTimer();
        logFlushTimer.Interval = TimeSpan.FromMilliseconds(LauncherConfig.LogFlushIntervalMilliseconds);
        logFlushTimer.Tick += (_, _) => FlushLogBuffer();
        logFlushTimer.Start();
        _ = ShowSettingsWarningsAsync();
        await PrepareServerAsync();
        if (preferences.AutoStartServer)
            await StartServerAsync();
    }

    private async void OnCheckLauncherUpdate(object sender, RoutedEventArgs e) => await CheckLauncherUpdateAsync();

    private bool CanInstallLauncherUpdate() =>
        !closed && !closeAfterStop && !closePromptOpen && !settingsDialogOpen && !savingPort && state == UiState.Ready && Session is null;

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
        if (state == UiState.Updating || savingPort || launcherUpdates.IsBusy)
            return;
        var reporting = true;
        var reportDownload = CreateUpdateDownloadReporter(LauncherUpdateDownload, LauncherUpdateProgress,
            LauncherUpdateProgressText, () => reporting);
        try
        {
            if (await launcherUpdates.RunAsync(CanInstallLauncherUpdate, RefreshLauncherUpdateUi,
                    page => LauncherReleaseLink.NavigateUri = page,
                    message => ReportUpdateStatus(LauncherUpdateStatusText, "启动器更新", message), reportDownload,
                    launcherLifetime.Token))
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
            ReportUpdateError(LauncherUpdateStatusText, "启动器更新失败", ex);
        }
        finally
        {
            reporting = false;
            if (!closed)
                LauncherUpdateDownload.Visibility = Visibility.Collapsed;
        }
    }

    private void RefreshLauncherUpdateUi()
    {
        if (!closed)
            UpdateUi();
    }

    private async Task PrepareServerAsync()
    {
        if (serverInstalled || state is not (UiState.Preparing or UiState.Ready))
            return;
        ApplyState(UiState.Preparing);
        SetMessage(StatusText, "正在准备内置 Server…");
        try
        {
            await Task.Run(ManagedServer.EnsureInstalled);
            serverInstalled = true;
            ShowInstalledVersion();
            SetMessage(StatusText, "点击「启动 Server」运行内置环境。");
        }
        catch (Exception ex)
        {
            serverInstalled = false;
            LogError("准备内置 Server 失败", ex);
            SetMessage(StatusText, "内置 Server 准备失败，可点击「重试准备」。");
        }
        finally
        {
            LoadPortSettings();
            ReturnToReady();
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
        var installedServer = ManagedServer.InstalledVersion?.ToString() ?? "未知版本";
        SetMessage(ServerUpdateVersionText, "当前版本：{0}", installedServer);
        var mode = launcherUpdates.IsInstalled ? "安装版" : "便携版";
        var version = launcherUpdates.CurrentVersion is { } launcher ? $" v{launcher}" : "";
        SetMessage(ServerVersionText, "{0}{1} · 内置 Server {2}", mode, version, installedServer);
    }

    private Action<string, long, long> CreateUpdateDownloadReporter(FrameworkElement container, ProgressBar progress,
        TextBlock detailText, Func<bool> isActive)
    {
        (long Received, long Total)? previous = null;
        return (_, received, total) =>
        {
            if (previous == (received, total))
                return;
            previous = (received, total);
            double? percent = total > 0 ? Math.Clamp(received * 100.0 / total, 0, 100) : null;
            var detail = total > 0 ? $"{FormatBytes(received)} / {FormatBytes(total)}" : FormatBytes(received);
            DispatcherQueue.TryEnqueue(() =>
            {
                if (closed || !isActive())
                    return;
                progress.IsIndeterminate = percent is null;
                progress.Value = percent ?? 0;
                detailText.Text = percent is { } amount ? $"{amount:0}%  {detail}" : $"下载中  {detail}";
                container.Visibility = Visibility.Visible;
            });
        };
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

    private static void SetMessage(TextBlock target, string message, params string[] args) =>
        target.Text = args.Length == 0 ? message : string.Format(message, args);

    private void ReportUpdateStatus(TextBlock status, string context, string message)
    {
        if (!closed)
        {
            status.Text = message;
            status.Visibility = Visibility.Visible;
        }
        launcherLog.Write($"{context}：{message}");
    }

    private void ReportUpdateError(TextBlock status, string context, Exception exception)
    {
        if (!closed)
        {
            SetMessage(status, "{0}：{1}", context, exception.Message);
            status.Visibility = Visibility.Visible;
        }
        launcherLog.Write($"{context}：{exception}");
    }

    private async void OnUpdateServer(object sender, RoutedEventArgs e)
    {
        if (state != UiState.Ready || !serverInstalled || Session is not null || launcherUpdates.IsBusy || savingPort)
            return;
        ApplyState(UiState.Updating);
        const string context = "同步 Server 上游";
        ReportUpdateStatus(ServerUpdateStatusText, context, "正在检查本机 Server…");

        var reporting = true;
        void Report(string message) => DispatcherQueue.TryEnqueue(() =>
        {
            if (!closed && reporting)
                ReportUpdateStatus(ServerUpdateStatusText, context, message);
        });
        var reportDownload = CreateUpdateDownloadReporter(ServerUpdateDownload, ServerUpdateProgress,
            ServerUpdateProgressText, () => reporting);

        try
        {
            var result = await Task.Run(() => ManagedServer.UpdateAsync(Report,
                (received, total) => reportDownload("正在下载 Server 更新", received, total)));
            ReportUpdateStatus(ServerUpdateStatusText, context, result);
            ShowInstalledVersion();
        }
        catch (Exception ex)
        {
            ReportUpdateError(ServerUpdateStatusText, "同步 Server 上游失败", ex);
        }
        finally
        {
            reporting = false;
            if (!closed)
                ServerUpdateDownload.Visibility = Visibility.Collapsed;
            ReturnToReady();
        }
    }

    private void ApplyState(UiState next)
    {
        state = next;
        UpdateUi();
    }

    private void ReturnToReady()
    {
        FinishDownloadProgress("server-output:", prefix: true);
        ApplyState(UiState.Ready);
        ResumeLauncherUpdate();
    }

    private void UpdateUi()
    {
        var busy = state is UiState.Preparing or UiState.Starting or UiState.Stopping;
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
        UpdateSidebar();
        UpdateMonitor();
        UpdateTranslationNotifications();
        UpdateTrayTooltip();
    }

    private async void OnStart(object sender, RoutedEventArgs e) => await StartServerAsync();

    private async Task StartServerAsync()
    {
        if (closed || state != UiState.Ready || !serverInstalled || Session is not null || savingPort)
            return;

        preparation.Reset();
        AppendLog("开始启动准备。");
        var target = sessions.Create(HandleServerOutput, ApplyEndpoint, OnServerLost, OnManagedServerExited);
        ApplyState(UiState.Starting);
        SetMessage(StatusText, "正在查找本机 PDF2zh Server…");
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
            SetMessage(StatusText, "Server 未能启动，请查看日志后重试。");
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
            SetMessage(StatusText, "启动失败。可查看日志后重试。");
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
                SetMessage(StatusText, "启动失败且清理未完成，请重试停止。");
                ApplyState(UiState.Running);
            }
            return;
        }
        if (ReferenceEquals(Session, target) && state == UiState.Starting)
        {
            sessions.Release(target);
            ReturnToReady();
        }
    }

    private void ApplyEndpoint(ServerEndpoint endpoint)
    {
        if (state is not (UiState.Starting or UiState.Running))
            return;
        if (Session is { IsManaged: true } && endpoint.IsBundled && preparation.TryMarkServerStarted())
            AppendLog("Server 启动阶段完成。");
        SetMessage(StatusText, endpoint.Phase switch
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
        });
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
            ReturnToReady();
            SetMessage(StatusText, "Server 已断开。点击「启动 Server」重新连接。");
        }
        else
        {
            UpdateUi();
            SetMessage(StatusText, "正在重新连接 Server…");
        }
    }

    private void OnManagedServerExited(int exitCode)
    {
        if (state is UiState.Stopping or UiState.Preparing or UiState.Updating)
            return;
        if (Session is not { } current)
            return;
        preparation.MarkFailed(!preparation.ServerStarted);
        AppendLog($"Server 已退出（退出码 {exitCode}）。");
        sessions.Release(current);
        if (state is UiState.Running or UiState.Starting)
        {
            ReturnToReady();
        }
        SetMessage(StatusText, "Server 已退出（退出码 {0}）。可查看日志后重试。", exitCode.ToString());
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
        SetMessage(StatusText, "正在停止 Server…");
        AppendLog("正在停止 Server…");
        try
        {
            var stopped = await target.StopAsync();
            sessions.Release(target);
            SetMessage(StatusText, stopped ? "Server 已停止。" : "已断开 Server 连接。");
            AppendLog(StatusText.Text);
            ReturnToReady();
            return true;
        }
        catch (Exception ex)
        {
            LogError("停止 Server 失败", ex);
            SetMessage(StatusText, "停止失败，请查看日志。");
            if (Session is not null)
            {
                ApplyState(UiState.Running);
            }
            else
            {
                ReturnToReady();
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

    internal void ShowLauncherWindow()
    {
        if (closed)
            return;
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

    private void UpdateDownloadProgress(string key, string label, double? percent, string detail)
    {
        const int width = 20;
        var filled = percent is { } value ? (int)(value * width / 100) : 0;
        var bar = new string('█', filled) + new string('▌', width - filled);
        var status = percent is { } amount ? $"{(int)amount,3}%" : "下载中";
        var line = $"{label} [{bar}] {status}";
        if (!string.IsNullOrWhiteSpace(detail))
            line += $"  {detail}";

        if (percent >= 100)
        {
            downloadLogLines.Remove(key);
            if (pendingLogLines.Count > 0 ? pendingLogLines[^1] != line :
                !logHistory.EndsWith(line + Environment.NewLine, StringComparison.Ordinal))
                AppendLog(line);
        }
        else
        {
            downloadLogLines[key] = line;
        }
        downloadLogChanged = true;
    }

    private void FinishDownloadProgress(string? key = null, bool prefix = false)
    {
        foreach (var entry in downloadLogLines.ToArray())
        {
            if (key is not null && (prefix ? !entry.Key.StartsWith(key, StringComparison.Ordinal) : entry.Key != key))
                continue;
            downloadLogLines.Remove(entry.Key);
            AppendLog(entry.Value);
            downloadLogChanged = true;
        }
    }

    private static readonly Regex DownloadPercentage = new(
        @"(?<label>(?:正在下载|下载进度|下载|\bDownloading\b|\bDownload(?:ed)?\b|\bFetching\b).*?)\s*(?<percent>\d{1,3}(?:\.\d+)?)\s*%(?<detail>.*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ServerLogPrefix = new(@"^\d{2}:\d{2}:\d{2}\s+(?:\[[^\]]+\]\s*)+",
        RegexOptions.CultureInvariant);

    private static readonly Regex DownloadBar = new(
        @"(?<label>[^:\r\n]+):\s*(?<percent>\d{1,3}(?:\.\d+)?)\s*%\s*\|[^|]*\|(?<detail>.*(?:[KMGT]?B/s|[KMGT]B).*)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private bool TryLogServerDownloadProgress(string line)
    {
        if (!line.Contains('%'))
            return false;
        line = ServerLogPrefix.Replace(line, "");
        var bar = DownloadBar.Match(line);
        var download = DownloadPercentage.Match(line);
        if (!bar.Success && !download.Success)
            return false;

        var progress = bar.Success ? bar : download;
        var percentage = progress.Groups["percent"];
        if (!double.TryParse(percentage.Value, System.Globalization.NumberStyles.AllowDecimalPoint,
                System.Globalization.CultureInfo.InvariantCulture, out var percent) || percent > 100)
            return false;

        var label = progress.Groups["label"].Value.Trim().TrimEnd(':', '：', '·', '-', ' ');
        var detail = progress.Groups["detail"].Value.Trim();
        var barEnd = detail.StartsWith('|') ? detail.IndexOf('|', 1) : -1;
        if (barEnd > 0)
            detail = detail[(barEnd + 1)..].Trim();
        UpdateDownloadProgress("server-output:" + label, label, percent, detail);
        return true;
    }

    private void LogError(string context, Exception exception) => AppendLog($"{context}：{exception}");

    private void FlushLogBuffer()
    {
        if (pendingLogLines.Count == 0 && !downloadLogChanged)
            return;
        if (pendingLogLines.Count > 0)
            logHistory += string.Join(Environment.NewLine, pendingLogLines) + Environment.NewLine;
        pendingLogLines.Clear();
        downloadLogChanged = false;
        var progress = downloadLogLines.Count > 0
            ? string.Join(Environment.NewLine, downloadLogLines.Values) + Environment.NewLine : "";
        var historyLimit = Math.Max(0, LauncherConfig.MaxLogCharacters - progress.Length);
        if (logHistory.Length > historyLimit)
            logHistory = logHistory[^historyLimit..];
        var combined = logHistory + progress;
        if (combined.Length > LauncherConfig.MaxLogCharacters)
            combined = combined[^LauncherConfig.MaxLogCharacters..];
        LogText.Text = combined;
        QueueLogScrollToBottom();
    }

    private void OnLogSizeChanged(object sender, SizeChangedEventArgs e) => QueueLogScrollToBottom();

    private void QueueLogScrollToBottom()
    {
        if (!followLogTail || logScrollQueued || closed || HomeView.Visibility != Visibility.Visible)
            return;

        var queuedOffset = LogScrollViewer.VerticalOffset;
        logScrollQueued = DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () =>
        {
            logScrollQueued = false;
            if (!followLogTail || closed || HomeView.Visibility != Visibility.Visible)
                return;

            var offset = LogScrollViewer.VerticalOffset;
            if (offset < queuedOffset)
                return;
            var target = LogScrollViewer.ScrollableHeight;
            if (target - offset > LogBottomTolerance)
                LogScrollViewer.ChangeView(null, target, null, disableAnimation: true);
        });
    }

    private void OnLogScrollViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
    {
        var offset = LogScrollViewer.VerticalOffset;
        if (HomeView.Visibility == Visibility.Visible)
        {
            var atBottom = LogScrollViewer.ScrollableHeight - offset <= LogBottomTolerance;
            if (offset < lastLogVerticalOffset && !atBottom)
                followLogTail = false;
            else if (!e.IsIntermediate && atBottom)
                followLogTail = true;
        }
        lastLogVerticalOffset = offset;
    }

    private void HandleServerOutput(string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;
        if (!StartupProtocol.TryParse(line, out var startupEvent))
        {
            if (!TryLogServerDownloadProgress(line))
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
                if (startupEvent.Message is { } message && !TryLogServerDownloadProgress(message))
                    AppendLog(message);
                break;
        }
    }

    private void HandleStageEvent(string stage, string status)
    {
        if (!preparation.TryApplyStage(stage, status, out var label))
            return;
        var stateText = status switch
        {
            "running" => "进行中…",
            "done" => "完成",
            _ => status,
        };
        AppendLog($"启动准备 · {label}：{stateText}");
        const string preparingPrefix = "正在准备：";
        if (status == "running")
        {
            StatusText.Text = $"{preparingPrefix}{label}…";
        }
        else if (status == "done" && preparation.CurrentStage is null &&
                 StatusText.Text.StartsWith(preparingPrefix, StringComparison.Ordinal))
        {
            SetMessage(StatusText, "正在启动 Server…");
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
        if (settingsDialogOpen)
        {
            e.Cancel = true;
            return;
        }
        var requestedExit = exitFromTray;
        exitFromTray = false;
        var busy = state is UiState.Preparing or UiState.Starting or UiState.Stopping or UiState.Updating;
        if (!requestedExit && preferences.CloseToTray && tray?.Available == true && !closePromptOpen)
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
