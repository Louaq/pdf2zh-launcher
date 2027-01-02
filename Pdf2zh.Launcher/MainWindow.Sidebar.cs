using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.ApplicationModel.DataTransfer;

namespace Pdf2zh.Launcher;

public partial class MainWindow
{
    private int? configuredPort;
    private bool savingPort;
    private readonly Stack<NavigationViewItem> navigationHistory = new();
    private NavigationViewItem? currentNavigationItem;

    private bool CanSavePort => state == UiState.Ready && serverInstalled && Session is null && !savingPort;

    private void OnNavigationSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        var selected = args.SelectedItem as NavigationViewItem;
        if (selected is not null && selected != currentNavigationItem)
        {
            if (currentNavigationItem is not null)
                navigationHistory.Push(currentNavigationItem);
            currentNavigationItem = selected;
        }
        var showMonitor = selected == MonitorNavigationItem;
        var showSettings = selected == SettingsNavigationItem;
        HomeView.Visibility = showMonitor || showSettings ? Visibility.Collapsed : Visibility.Visible;
        MonitorView.Visibility = showMonitor ? Visibility.Visible : Visibility.Collapsed;
        SettingsView.Visibility = showSettings ? Visibility.Visible : Visibility.Collapsed;
        QueueLogScrollToBottom();
        UpdateBackButton();
        UpdateMonitor();
    }

    private bool IsNavigationOverlayOpen => LauncherNavigation.IsPaneOpen &&
        LauncherNavigation.DisplayMode != NavigationViewDisplayMode.Expanded;

    private void UpdateBackButton() =>
        WindowBackButton.IsEnabled = navigationHistory.Count > 0 || IsNavigationOverlayOpen;

    private void OnNavigateBack(object sender, RoutedEventArgs e)
    {
        if (IsNavigationOverlayOpen)
        {
            LauncherNavigation.IsPaneOpen = false;
            return;
        }

        if (navigationHistory.TryPop(out var previous))
        {
            currentNavigationItem = previous;
            LauncherNavigation.SelectedItem = previous;
            UpdateBackButton();
        }
    }

    private void LoadPortSettings()
    {
        try
        {
            configuredPort = ServerPortSettings.Read(ManagedServer.DirectoryPath);
            PortInput.Text = configuredPort?.ToString(CultureInfo.InvariantCulture) ?? "";
            SetPortStatus(null);
        }
        catch (InvalidDataException ex)
        {
            SetPortStatus(ex.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SetPortStatus("无法读取端口设置，请检查 Server 目录。");
            LogError("读取端口设置失败", ex);
        }
    }

    private void SetPortStatus(string? message)
    {
        if (message is null)
        {
            PortStatusText.Visibility = Visibility.Collapsed;
            PortStatusText.Text = "";
            return;
        }

        SetMessage(PortStatusText, message);
        PortStatusText.Visibility = Visibility.Visible;
    }

    private void UpdateSidebar()
    {
        PortInput.IsEnabled = CanSavePort;
        SavePortButton.IsEnabled = CanSavePort;

        var connected = sessions.Endpoint is not null;
        var address = ZoteroAddress;
        SetMessage(ZoteroAddressLabel, connected ? "Zotero 当前服务地址" :
            address is not null ? "Zotero 配置地址" : "Zotero 服务地址");
        var display = address ?? "启动 Server 后显示实际地址。";
        if (AddressText.Text != display)
        {
            AddressText.Text = display;
            AddressCopyStatus.Visibility = Visibility.Collapsed;
        }
        CopyAddressButton.IsEnabled = address is not null;
    }

    private string? ZoteroAddress => sessions.Endpoint?.Address.AbsoluteUri ??
        (configuredPort is { } port ? $"http://127.0.0.1:{port}/" : null);

    private async void OnSavePort(object sender, RoutedEventArgs e)
    {
        if (!CanSavePort)
            return;

        int? port = null;
        if (!string.IsNullOrWhiteSpace(PortInput.Text))
        {
            if (!ServerPortSettings.TryParse(PortInput.Text, out var number))
            {
                SetPortStatus("请输入 1 到 65535，或留空使用自动端口。");
                return;
            }
            port = number;
        }

        savingPort = true;
        SetPortStatus("正在检查并保存端口…");
        UpdateUi();
        try
        {
            await ServerPortSettings.SaveAsync(ManagedServer.DirectoryPath, port, launcherLifetime.Token);
            if (closed)
                return;
            configuredPort = port;
            PortInput.Text = port?.ToString(CultureInfo.InvariantCulture) ?? "";
            SetPortStatus(port.HasValue ? "固定端口将在下次启动时生效。" : "已恢复自动端口。");
        }
        catch (OperationCanceledException) when (launcherLifetime.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        {
            if (!closed)
            {
                SetPortStatus(ex is InvalidOperationException ? ex.Message : "无法保存端口设置，请查看运行日志。");
                LogError("保存端口设置失败", ex);
            }
        }
        finally
        {
            savingPort = false;
            if (!closed)
            {
                UpdateUi();
                ResumeLauncherUpdate();
            }
        }
    }

    private void OnCopyAddress(object sender, RoutedEventArgs e)
    {
        if (ZoteroAddress is not { } address)
            return;
        try
        {
            var data = new DataPackage();
            data.SetText(address);
            Clipboard.SetContent(data);
            Clipboard.Flush();
            SetMessage(AddressCopyStatus, "已复制。");
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            SetMessage(AddressCopyStatus, "复制失败，可选中文本后手动复制。");
            LogError("写入剪贴板失败", ex);
        }
        AddressCopyStatus.Visibility = Visibility.Visible;
    }
}
