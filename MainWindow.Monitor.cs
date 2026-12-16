using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace Pdf2zh.Launcher;

public partial class MainWindow
{
    private WebView2? monitorBrowser;
    private Uri? monitorAddress;

    private void UpdateMonitor()
    {
        var address = sessions.Endpoint?.Address;
        OpenMonitorBrowserButton.IsEnabled = address is not null;
        if (monitorAddress is not null && monitorAddress != address)
            CloseMonitor();
        if (MonitorView.Visibility != Visibility.Visible)
            return;

        if (address is null)
            ShowMonitorStatus("连接 Server 后会自动显示翻译监控。");
        else if (monitorAddress is null)
            _ = LoadMonitorAsync(address);
    }

    private async Task LoadMonitorAsync(Uri address)
    {
        monitorAddress = address;
        ShowMonitorStatus("正在加载翻译监控…");
        WebView2? view = null;
        try
        {
            view = new WebView2
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                VerticalAlignment = VerticalAlignment.Stretch,
            };
            monitorBrowser = view;
            MonitorWebHost.Children.Add(view);
            await view.EnsureCoreWebView2Async();
            if (closed || !ReferenceEquals(monitorBrowser, view))
                return;

            var browser = view.CoreWebView2;
            browser.Settings.AreHostObjectsAllowed = false;
            browser.Settings.IsWebMessageEnabled = false;
            browser.NavigationStarting += (_, args) =>
            {
                var target = GetWebAddress(args.Uri);
                if (target is not null &&
                    address.Scheme == target.Scheme && address.Host == target.Host && address.Port == target.Port)
                    return;

                args.Cancel = true;
                if (args.IsUserInitiated && target is not null)
                    OpenMonitorLink(target);
            };
            browser.NewWindowRequested += (_, args) =>
            {
                args.Handled = true;
                if (args.IsUserInitiated && GetWebAddress(args.Uri) is { } target)
                    OpenMonitorLink(target);
            };
            browser.NavigationCompleted += (_, args) =>
            {
                if (!ReferenceEquals(monitorBrowser, view) || args.WebErrorStatus == CoreWebView2WebErrorStatus.OperationCanceled)
                    return;
                if (args.IsSuccess)
                    MonitorStatusPanel.Visibility = Visibility.Collapsed;
                else
                    ShowMonitorStatus("翻译监控加载失败。可重试加载或在浏览器中打开。", canRetry: true);
            };
            browser.Navigate(new Uri(address, "#tasks").AbsoluteUri);
        }
        catch (Exception ex)
        {
            if (!closed && monitorAddress == address && ReferenceEquals(monitorBrowser, view))
            {
                LogError("加载内置翻译监控失败", ex);
                ShowMonitorStatus("无法加载内置监控。可重试加载或在浏览器中打开。", canRetry: true);
            }
        }
    }

    private static Uri? GetWebAddress(string text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" ? uri : null;

    private void ShowMonitorStatus(string message, bool canRetry = false)
    {
        MonitorStatusText.Text = message;
        MonitorStatusPanel.Visibility = Visibility.Visible;
        RetryMonitorButton.Visibility = canRetry ? Visibility.Visible : Visibility.Collapsed;
    }

    private void CloseMonitor()
    {
        var view = monitorBrowser;
        monitorBrowser = null;
        monitorAddress = null;
        if (view is null)
            return;
        try
        {
            view.Close();
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException)
        {
            LogError("关闭内置翻译监控失败", ex);
        }
        finally
        {
            MonitorWebHost.Children.Remove(view);
        }
    }

    private void OnRetryMonitor(object sender, RoutedEventArgs e)
    {
        CloseMonitor();
        UpdateMonitor();
    }

    private void OnOpenMonitorInBrowser(object sender, RoutedEventArgs e)
    {
        if (sessions.Endpoint is { } endpoint)
            OpenMonitorLink(new Uri(endpoint.Address, "#tasks"));
    }

    private void OpenMonitorLink(Uri target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target.AbsoluteUri) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            LogError("打开翻译监控链接失败", ex);
        }
    }
}
