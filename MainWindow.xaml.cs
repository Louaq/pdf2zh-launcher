using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;

namespace Pdf2zh.Launcher;

public partial class MainWindow : Window
{
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
    }) { Timeout = TimeSpan.FromSeconds(2), MaxResponseContentBufferSize = 16_384 };

    private readonly record struct ServerEndpoint(Uri Address, string? Phase, string? OutputDirectory)
    {
        public bool IsBundled => !string.IsNullOrEmpty(OutputDirectory) &&
            string.Equals(Path.TrimEndingDirectorySeparator(OutputDirectory),
                Path.Combine(ManagedServer.DirectoryPath, "translated"), StringComparison.OrdinalIgnoreCase);
    }

    private static readonly (string Id, string Label)[] PreparationStages =
    {
        ("extract", "解包环境"),
        ("relocate", "修正路径"),
        ("dependencies", "检查依赖"),
        ("model", "版面模型"),
        ("fonts", "字体与字符映射"),
        ("server", "启动 Server"),
    };

    private readonly HashSet<string> completedStages = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource launcherLifetime = new();
    private readonly LauncherTray? tray;
    private string? preparationStage;
    private string? lastStartupError;
    private bool preparationFailed;
    private bool diagnosticsOpen;
    private bool exitFromTray;
    private Process? logSource;
    private DispatcherQueueTimer? launcherUpdateTimer;
    private Version? launcherInstalledVersion;
    private Version? launcherVersion;
    private LauncherUpdates.Downloaded? pendingLauncherUpdate;
    private bool checkingLauncherUpdate;
    private CancellationTokenSource? session;
    private Process? server;
    private Uri? address;
    private ServerEndpoint? connectedServer;
    private bool stopping;
    private bool closeAfterStop;
    private bool closePromptOpen;
    private bool logScrollQueued;
    private ScrollViewer? logScrollViewer;
    private bool serverMaintenance;
    private bool serverInstalled;
    private string? loggedPhase;

    public MainWindow()
    {
        InitializeComponent();
        SystemBackdrop = new MicaBackdrop();
        var iconPath = Path.Combine(AppContext.BaseDirectory, "Assets", "Launcher.ico");
        if (File.Exists(iconPath))
        {
            AppWindow.SetIcon(iconPath);
            tray = new LauncherTray(WinRT.Interop.WindowNative.GetWindowHandle(this), iconPath,
                action => DispatcherQueue.TryEnqueue(() => HandleTrayCommand(action)), TrayActionEnabled);
        }
        AppWindow.Resize(new SizeInt32(860, 680));
        AppWindow.Closing += OnClosing;
        Closed += (_, _) =>
        {
            tray?.Dispose();
            launcherUpdateTimer?.Stop();
            launcherLifetime.Cancel();
        };
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Root.Loaded -= OnLoaded;
        ToolTipService.SetToolTip(ServerVersionText, ManagedServer.DirectoryPath);
        LauncherReleaseLink.NavigateUri = LauncherUpdates.ReleasesPage;
        ShowPreparation();
        try
        {
            launcherInstalledVersion = LauncherUpdates.InstalledVersion();
            launcherVersion = launcherInstalledVersion ?? LauncherUpdates.PortableVersion();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppendLog(ex.Message);
        }
        await PrepareServerAsync();
        if (launcherInstalledVersion is not null)
        {
            launcherUpdateTimer = DispatcherQueue.CreateTimer();
            launcherUpdateTimer.Interval = TimeSpan.FromHours(1);
            launcherUpdateTimer.Tick += (_, _) => _ = CheckLauncherUpdateAsync();
            launcherUpdateTimer.Start();
            await CheckLauncherUpdateAsync();
        }
        else
        {
            LauncherUpdateStatus.Text = "便携版 · 可手动检查并下载更新";
        }
    }

    private async void OnCheckLauncherUpdate(object sender, RoutedEventArgs e) =>
        await CheckLauncherUpdateAsync(manual: true);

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
                LauncherUpdateStatus.Text = "正在检查 GitHub 上的启动器版本…";
                var release = await LauncherUpdates.FindLatestAsync(cancellation);
                LauncherReleaseLink.NavigateUri = release.Page;
                if (launcherVersion is { } current && release.Version <= current)
                {
                    LauncherUpdateStatus.Text = $"当前版本 v{current} 已是最新版本。";
                    return;
                }
                if (launcherInstalledVersion is null)
                {
                    LauncherUpdateStatus.Text = $"GitHub 最新版 v{release.Version} · 请手动下载便携 ZIP";
                    return;
                }
                if (release.Installer is not { } candidate)
                {
                    LauncherUpdateStatus.Text = $"v{release.Version} 暂无安装版附件。";
                    return;
                }

                LauncherUpdateStatus.Text = $"正在下载启动器 v{release.Version}…";
                AppendLog($"发现启动器 v{release.Version}，正在下载安装包。");
                pendingLauncherUpdate = await LauncherUpdates.DownloadAsync(candidate, cancellation);
                AppendLog($"启动器 v{release.Version} 已下载并校验，将在内置 Server 停止后安装。");
            }

            LauncherUpdateStatus.Text = $"v{pendingLauncherUpdate.Release.Version} 已下载，等待 Server 停止后安装。";

            if (session is not null || serverMaintenance || stopping || closePromptOpen)
                return;
            if (await DiscoverAsync(ManagedServer.DirectoryPath, cancellation) is { IsBundled: true })
                return;
            if (session is not null || serverMaintenance || stopping || closePromptOpen)
                return;

            cancellation.ThrowIfCancellationRequested();
            LauncherUpdates.ScheduleInstall(pendingLauncherUpdate);
            LauncherUpdateStatus.Text = $"正在安装启动器 v{pendingLauncherUpdate.Release.Version}…";
            closeAfterStop = true;
            Close();
        }
        catch (OperationCanceledException) when (launcherLifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            LauncherUpdateStatus.Text = "启动器更新检查或下载失败，可查看运行日志。";
            AppendLog(ex is OperationCanceledException ? "启动器更新下载超时。" : $"启动器更新失败。{ex.Message}");
        }
        finally
        {
            checkingLauncherUpdate = false;
            LauncherUpdateButton.IsEnabled = !launcherLifetime.IsCancellationRequested;
        }
    }

    private async Task PrepareServerAsync()
    {
        serverMaintenance = true;
        UpdateStartButton();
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
            lastStartupError = ex.Message;
            AppendLog(ex.Message);
            StatusText.Text = "内置 Server 准备失败，可点击「重试准备」。";
        }
        finally
        {
            serverMaintenance = false;
            UpdateStartButton();
        }
    }

    private void ShowInstalledVersion()
    {
        var serverVersion = $"内置 Server {ManagedServer.InstalledVersion}";
        var mode = launcherInstalledVersion is null ? "便携版" : "安装版";
        ServerVersionText.Text = launcherVersion is { } launcher
            ? $"{mode} v{launcher} · {serverVersion}"
            : $"{mode} · {serverVersion}";
    }

    private async void OnUpdateServer(object sender, RoutedEventArgs e)
    {
        if (serverMaintenance || session is not null)
            return;
        if (!serverInstalled)
        {
            await PrepareServerAsync();
            return;
        }

        serverMaintenance = true;
        UpdateStartButton();
        try
        {
            if (await DiscoverAsync(ManagedServer.DirectoryPath, CancellationToken.None) is not null)
            {
                StatusText.Text = "请先停止正在运行的 PDF2zh Server，再同步更新。";
                return;
            }

            var result = await Task.Run(() => ManagedServer.UpdateAsync(message =>
                DispatcherQueue.TryEnqueue(() =>
                {
                    StatusText.Text = message;
                    AppendLog(message);
                })));
            AppendLog(result);
            StatusText.Text = result;
            ShowInstalledVersion();
        }
        catch (Exception ex)
        {
            AppendLog(ex.Message);
            StatusText.Text = "同步上游更新失败，可查看日志后重试。";
        }
        finally
        {
            serverMaintenance = false;
            UpdateStartButton();
        }
    }

    private void UpdateStartButton()
    {
        var idle = !serverMaintenance && session is null;
        UpdateButton.IsEnabled = idle;
        UpdateButton.Content = serverInstalled ? "同步 Server 上游" : "重试准备";
        StartButton.IsEnabled = idle && serverInstalled;
        StartButton.Content = preparationFailed ? "重试启动" : "启动 Server";
        UpdateProgressIndicator();
    }

    private void UpdateProgressIndicator()
    {
        var busy = serverMaintenance || stopping || (session is not null && address is null);
        StatusProgress.IsActive = busy;
        StatusProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnStart(object sender, RoutedEventArgs e) => await RunAsync();

    private async Task RunAsync()
    {
        if (session is not null || serverMaintenance || !serverInstalled)
            return;
        var directory = ManagedServer.DirectoryPath;

        using var currentSession = new CancellationTokenSource();
        session = currentSession;
        var cancellation = currentSession.Token;
        UpdateStartButton();
        MonitorButton.IsEnabled = false;
        loggedPhase = null;
        preparationStage = null;
        preparationFailed = false;
        completedStages.Clear();
        logSource = null;
        ShowPreparation();
        AddressText.Text = "";
        StatusText.Text = "正在查找本机 PDF2zh Server…";

        FileStream? lease = null;
        try
        {
            var discovered = await DiscoverAsync(directory, cancellation);
            if (discovered is null)
            {
                lease = ManagedServer.AcquireLock();
                StatusText.Text = "正在启动 Server…";
                server = StartServer(directory);
                logSource = server;
                StopButton.Content = "停止 Server";
                StopButton.IsEnabled = true;
            }
            else
            {
                AppendLog($"已连接现有 Server。{discovered.Value.Address}");
                ShowServer(discovered.Value);
            }

            while (true)
            {
                if (stopping)
                {
                    await Task.Delay(200, cancellation);
                    continue;
                }

                if (server is { HasExited: true } exited)
                {
                    var exitCode = exited.ExitCode;
                    await exited.WaitForExitAsync(cancellation);
                    cancellation.ThrowIfCancellationRequested();
                    if (stopping)
                        continue;
                    exited.Dispose();
                    server = null;
                    lease?.Dispose();
                    lease = null;
                    // An orphaned Server can continue listening after its wrapper exits.
                    if (await DiscoverAsync(directory, cancellation) is null)
                    {
                        preparationFailed = !completedStages.Contains("server");
                        if (preparationFailed)
                            lastStartupError ??= $"启动进程退出，退出码 {exitCode}。";
                        ShowPreparation();
                        StatusText.Text = $"Server 已退出（退出码 {exitCode}）。可查看日志后重试。";
                        break;
                    }
                }

                var current = await DiscoverAsync(directory, cancellation);
                cancellation.ThrowIfCancellationRequested();
                if (stopping)
                    continue;
                if (current is not null)
                    ShowServer(current.Value);
                else if (address is not null)
                {
                    address = null;
                    connectedServer = null;
                    AddressText.Text = "";
                    MonitorButton.IsEnabled = false;
                    UpdateProgressIndicator();
                    StatusText.Text = "正在重新连接 Server…";
                }

                // An external server can disappear while this window is open.
                if (server is null && current is null)
                {
                    StatusText.Text = "Server 已断开。点击「启动 Server」重新连接。";
                    break;
                }
                await Task.Delay(1000, cancellation);
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // StopServerAsync has already waited for the targeted processes.
        }
        catch (Exception ex)
        {
            lastStartupError = ex.Message;
            preparationFailed = true;
            ShowPreparation();
            AppendLog(ex.Message);
            StatusText.Text = "启动失败。可查看日志后重试。";
        }
        finally
        {
            server?.Dispose();
            lease?.Dispose();
            server = null;
            address = null;
            connectedServer = null;
            session = null;
            AddressText.Text = "";
            UpdateStartButton();
            MonitorButton.IsEnabled = false;
            StopButton.IsEnabled = false;
            if (pendingLauncherUpdate is not null)
                DispatcherQueue.TryEnqueue(() => _ = CheckLauncherUpdateAsync());
        }
    }

    private Process StartServer(string directory)
    {
        var script = Path.Combine(AppContext.BaseDirectory, "Start-Pdf2zhServer.ps1");
        if (!File.Exists(script))
            throw new FileNotFoundException("缺少 Start-Pdf2zhServer.ps1。请保留发布目录中的全部文件。");

        var start = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe"),
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var argument in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script })
            start.ArgumentList.Add(argument);

        var process = new Process { StartInfo = start };
        process.OutputDataReceived += (_, e) => QueueLog(process, e.Data);
        process.ErrorDataReceived += (_, e) => QueueLog(process, e.Data);
        try
        {
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return process;
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }

    private static IEnumerable<int> CandidatePorts(string directory)
    {
        try
        {
            if (int.TryParse(File.ReadAllText(Path.Combine(directory, "launcher-port.txt")), out var port) &&
                port is >= 1 and <= 65535)
                return new[] { port };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The command-line launcher reports override errors when starting.
        }

        var ports = new List<int>();
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(ServerListener.DiscoveryPath));
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("port", out var port) &&
                port.ValueKind == JsonValueKind.Number && port.TryGetInt32(out var value) &&
                value is >= 1 and <= 65535)
                ports.Add(value);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Discovery may be absent or replaced while the server is starting.
        }

        ports.Add(8890);
        return ports.Distinct();
    }

    private static async Task<ServerEndpoint?> DiscoverAsync(
        string directory, CancellationToken cancellation)
    {
        foreach (var port in CandidatePorts(directory))
        {
            var uri = new Uri($"http://127.0.0.1:{port}/");
            try
            {
                using var response = await Http.GetAsync(new Uri(uri, "health"), cancellation);
                if (!response.IsSuccessStatusCode)
                    continue;

                using var stream = await response.Content.ReadAsStreamAsync(cancellation);
                using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellation);
                var root = document.RootElement;
                if (ReadString(root, "status") == "ok" &&
                    ReadString(root, "message") == "PDF2zh Server is running" &&
                    ReadString(root, "version") is not null)
                    return new ServerEndpoint(uri, ReadString(root, "startupStatus"), ReadString(root, "outputDir"));
            }
            catch (Exception ex) when (!cancellation.IsCancellationRequested &&
                                       (ex is HttpRequestException or JsonException or OperationCanceledException))
            {
                // No compatible server answered at this port.
            }
        }
        cancellation.ThrowIfCancellationRequested();
        return null;
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var item) &&
        item.ValueKind == JsonValueKind.String ? item.GetString() : null;

    private void ShowServer(ServerEndpoint result)
    {
        connectedServer = result;
        address = result.Address;
        if (server is not null && result.IsBundled && completedStages.Add("server"))
        {
            preparationStage = null;
            preparationFailed = false;
            ShowPreparation();
        }
        StopButton.Content = server is not null || result.IsBundled ? "停止 Server" : "断开连接";
        StopButton.IsEnabled = !stopping;
        AddressText.Text = result.Address.AbsoluteUri;
        MonitorButton.IsEnabled = true;
        UpdateProgressIndicator();
        StatusText.Text = (result.Phase ?? (server is null ? null : loggedPhase)) switch
        {
            "pending" => "Server 已连接，正在启动资源检查…",
            "engine" => "正在创建或检查默认翻译引擎环境…",
            "assets" => "正在检查或下载模型和字体…",
            "ready" => "Server 和默认翻译资源已就绪。",
            "failed" => server is null
                ? "预热失败。请在原启动窗口查看日志；首个翻译任务会重试。"
                : "预热失败。请查看日志，或停止后重新启动。首个翻译任务也会重试。",
            "cancelled" => "资源准备已取消。",
            _ => "Server 已连接。",
        };
    }

    private void QueueLog(Process source, string? line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;

        _ = DispatcherQueue.TryEnqueue(() =>
        {
            if (logSource != source)
                return;
            const string stagePrefix = "[PDF2ZH_STAGE] ";
            const string errorPrefix = "[PDF2ZH_ERROR] ";
            if (line.StartsWith(stagePrefix, StringComparison.Ordinal))
            {
                var stage = line[stagePrefix.Length..].Split(' ', 2);
                var label = stage.Length == 2
                    ? PreparationStages.FirstOrDefault(item => item.Id == stage[0]).Label
                    : null;
                if (label is null)
                    return;
                if (stage[1] == "running")
                {
                    preparationStage = stage[0];
                    StatusText.Text = $"正在准备：{label}…";
                }
                else if (stage[1] == "done")
                {
                    completedStages.Add(stage[0]);
                    if (preparationStage == stage[0])
                        preparationStage = null;
                }
                ShowPreparation();
                return;
            }
            if (line.StartsWith(errorPrefix, StringComparison.Ordinal))
            {
                lastStartupError = line[errorPrefix.Length..];
                preparationFailed = true;
                ShowPreparation();
                UpdateStartButton();
                AppendLog(lastStartupError);
                return;
            }

            AppendLog(line);
            if (line.Contains("BabelDOC resources are ready", StringComparison.Ordinal) ||
                line.Contains("BabelDOC 资源已就绪", StringComparison.Ordinal))
                loggedPhase = "ready";
        });
    }

    private void ShowPreparation()
    {
        PreparationText.Text = string.Join("  ·  ", PreparationStages.Select(item =>
            completedStages.Contains(item.Id) ? $"{item.Label} ✓" :
            preparationStage == item.Id ? $"{item.Label}（{(preparationFailed ? "失败" : "进行中")}）" :
            item.Label));
    }

    private async void OnDiagnose(object sender, RoutedEventArgs e)
    {
        if (diagnosticsOpen || closePromptOpen)
            return;

        diagnosticsOpen = true;
        try
        {
            var endpoint = await DiscoverAsync(ManagedServer.DirectoryPath, launcherLifetime.Token);
            var report = new StringBuilder()
                .AppendLine(ServerVersionText.Text)
                .AppendLine($"内置 Server 路径：{ManagedServer.DirectoryPath}")
                .AppendLine($"GitHub 更新：{LauncherUpdateStatus.Text}")
                .AppendLine($"准备步骤：{PreparationText.Text}");

            if (endpoint is { } current)
            {
                report.AppendLine($"监听地址：{current.Address}").AppendLine(
                    current.IsBundled ? "服务归属：当前启动器的内置 Server" : "服务归属：其他目录启动的 Server");
                if (current.IsBundled)
                {
                    try
                    {
                        using var listener = ServerListener.Open(current.Address.Port);
                        if (listener is not null)
                            report.AppendLine($"监听进程：{listener.ProcessName}（PID {listener.Id}）");
                    }
                    catch (Exception ex)
                    {
                        report.AppendLine($"监听进程核对：{ex.Message}");
                    }
                }
            }
            else
            {
                report.AppendLine("监听地址：没有发现在线的 PDF2zh Server")
                    .AppendLine($"启动状态：{StatusText.Text}");
            }

            if (lastStartupError is { } error)
                report.AppendLine($"最近一次启动失败：{error}");

            var text = report.ToString().TrimEnd();
            var dialog = new ContentDialog
            {
                XamlRoot = Root.XamlRoot,
                Title = "PDF2zh 一键排障",
                Content = new TextBox
                {
                    Text = text,
                    IsReadOnly = true,
                    TextWrapping = TextWrapping.Wrap,
                    AcceptsReturn = true,
                    MaxHeight = 330,
                },
                PrimaryButtonText = "复制诊断",
                SecondaryButtonText = endpoint is null && serverInstalled && session is null ? "重试启动" : "",
                CloseButtonText = "关闭",
            };
            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.Primary)
            {
                var data = new DataPackage();
                data.SetText(text);
                Clipboard.SetContent(data);
            }
            else if (result == ContentDialogResult.Secondary)
            {
                _ = RunAsync();
            }
        }
        catch (OperationCanceledException) when (launcherLifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            AppendLog($"排障信息不可用。{ex.Message}");
        }
        finally
        {
            diagnosticsOpen = false;
        }
    }

    private bool TrayActionEnabled(LauncherTray.Action action) => action switch
    {
        LauncherTray.Action.Monitor => address is not null,
        LauncherTray.Action.Stop => session is not null && !stopping,
        _ => true,
    };

    private async void HandleTrayCommand(LauncherTray.Action action)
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
                await StopServerAsync();
                break;
            case LauncherTray.Action.Exit:
                ShowLauncherWindow();
                exitFromTray = true;
                Close();
                break;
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

    private void AppendLog(string line)
    {
        const int maxCharacters = 100_000;
        var previous = LogText.Text;
        if (previous.Length + line.Length > maxCharacters)
        {
            previous = previous[Math.Max(0, previous.Length - maxCharacters / 2)..];
            if (line.Length > maxCharacters / 2)
                line = line[^(maxCharacters / 2)..];
        }

        logScrollViewer ??= FindLogScrollViewer(LogText);
        var follow = logScrollViewer is null ||
                     logScrollViewer.ScrollableHeight - logScrollViewer.VerticalOffset < 20;
        LogText.Text = previous + line + Environment.NewLine;
        if (follow && !logScrollQueued)
        {
            logScrollQueued = true;
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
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

    private async void OnStop(object sender, RoutedEventArgs e) => await StopServerAsync();

    private async Task<bool> StopServerAsync()
    {
        if (stopping)
            return false;

        var wrapper = server;
        var endpoint = connectedServer;
        if (wrapper is null && endpoint is not { IsBundled: true })
        {
            StatusText.Text = "已断开 Server 连接。";
            session?.Cancel();
            return true;
        }

        stopping = true;
        UpdateProgressIndicator();
        StopButton.IsEnabled = false;
        StatusText.Text = "正在停止 Server…";
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            // Obtain the real listener even when only the PowerShell/Conda wrapper was tracked.
            using var listener = endpoint is { IsBundled: true } managed
                ? ServerListener.Open(managed.Address.Port)
                : null;
            if (listener is null && wrapper is null)
                throw new InvalidOperationException("无法确认内置 Server 的监听进程，请刷新连接后重试。");

            if (listener is { HasExited: false })
                listener.Kill(entireProcessTree: true);
            if (wrapper is { HasExited: false })
                wrapper.Kill(entireProcessTree: true);

            if (listener is not null)
                await listener.WaitForExitAsync(timeout.Token);
            if (wrapper is not null)
                await wrapper.WaitForExitAsync(timeout.Token);

            StatusText.Text = "Server 已停止。";
            session?.Cancel();
            return true;
        }
        catch (Exception ex)
        {
            AppendLog(ex is OperationCanceledException ? "等待 Server 进程退出超时。" : ex.Message);
            StatusText.Text = "停止失败，请查看日志。";
            StopButton.IsEnabled = true;
            return false;
        }
        finally
        {
            stopping = false;
            UpdateProgressIndicator();
        }
    }

    private void OnMonitor(object sender, RoutedEventArgs e) => OpenMonitor();

    private void OpenMonitor()
    {
        if (address is null)
            return;
        try
        {
            Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        }
        catch (Win32Exception ex)
        {
            AppendLog(ex.Message);
        }
    }

    private async void OnClosing(AppWindow sender, AppWindowClosingEventArgs e)
    {
        if (closeAfterStop)
            return;
        var requestedExit = exitFromTray;
        exitFromTray = false;
        if (!requestedExit && tray?.Available == true && !closePromptOpen && !diagnosticsOpen &&
            (session is not null || serverMaintenance))
        {
            e.Cancel = true;
            AppWindow.Hide();
            return;
        }
        if (serverMaintenance || stopping || closePromptOpen || diagnosticsOpen)
        {
            e.Cancel = true;
            return;
        }

        if (server is { HasExited: false })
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
            finally
            {
                closePromptOpen = false;
            }
            return;
        }

        session?.Cancel();
    }
}
