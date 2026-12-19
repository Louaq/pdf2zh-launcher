using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;

namespace Pdf2zh.Launcher;

public partial class MainWindow
{
    private readonly Dictionary<TextBlock, UiMessage> messages = new();

    private void SetMessage(TextBlock target, string message, params string[] args)
    {
        messages[target] = new(message, args);
        target.Text = UiText.Format(message, args);
    }

    private void ApplyLanguage()
    {
        UiText.English = preferences.Language == "en-US";
        Root.Language = UiText.English ? "en-US" : "zh-CN";
        messages.TryAdd(StatusText, "等待启动");
        messages.TryAdd(ServerVersionText, "内置 Server");
        messages.TryAdd(LauncherUpdateVersionText, "当前启动器版本");
        messages.TryAdd(ServerUpdateVersionText, "当前 Server 版本");
        messages.TryAdd(ServerUpdateStatusText, "停止 Server 后可检查并同步上游版本。");
        messages.TryAdd(PortStatusText, "留空后保存可恢复自动端口。");
        UpdateSidebar();
        HomeNavigationItem.Content = UiText.Get("主页");
        MonitorNavigationItem.Content = UiText.Get("翻译监控");
        SettingsNavigationItem.Content = UiText.Get("设置");
        HomeSubtitle.Text = UiText.Get("PDF2zh Next · 本地翻译服务");
        ServiceHeading.Text = UiText.Get("本地服务");
        RetryPrepareButton.Content = UiText.Get("重试准备");
        StartButton.Content = UiText.Get("启动 Server");
        StopButton.Content = UiText.Get("停止 Server");
        LogHeading.Text = UiText.Get("运行日志");
        AutomationProperties.SetName(LogText, UiText.Get("运行日志"));
        MonitorHeading.Text = UiText.Get("翻译监控");
        RefreshMonitorButton.Content = UiText.Get("刷新");
        TasksTab.Header = UiText.Get("翻译任务");
        AutomationProperties.SetName(MonitorTasksList, UiText.Get("翻译任务"));
        MonitorTasksEmpty.Text = UiText.Get("暂无翻译任务。");
        HistoryTab.Header = UiText.Get("翻译历史");
        AutomationProperties.SetName(MonitorHistoryList, UiText.Get("翻译历史"));
        MonitorHistoryEmpty.Text = UiText.Get("暂无翻译记录。");
        SettingsHeading.Text = UiText.Get("设置");
        LanguageHeading.Text = UiText.Get("界面语言");
        AutomationProperties.SetName(LanguageSelector, UiText.Get("界面语言"));
        ThemeHeading.Text = UiText.Get("主题");
        AutomationProperties.SetName(ThemeSelector, UiText.Get("主题"));
        SystemThemeOption.Content = UiText.Get("跟随系统");
        LightThemeOption.Content = UiText.Get("浅色");
        DarkThemeOption.Content = UiText.Get("深色");
        StartupHeading.Text = UiText.Get("启动与窗口");
        TrayHeading.Text = UiText.Get("关闭窗口时隐藏到系统托盘");
        TrayDescription.Text = UiText.Get("开启后保留托盘图标并继续运行 Server。关闭此选项后，关闭窗口会退出启动器，运行中的 Server 将先提示确认停止。");
        CloseToTraySwitch.OnContent = UiText.Get("开启");
        CloseToTraySwitch.OffContent = UiText.Get("关闭");
        AutomationProperties.SetName(CloseToTraySwitch, UiText.Get("关闭窗口时隐藏到系统托盘"));
        AutoStartHeading.Text = UiText.Get("打开启动器时自动启动 Server");
        AutoStartDescription.Text = UiText.Get("下次打开启动器时自动准备并启动本地翻译服务。");
        AutoStartServerSwitch.OnContent = UiText.Get("开启");
        AutoStartServerSwitch.OffContent = UiText.Get("关闭");
        AutomationProperties.SetName(AutoStartServerSwitch, UiText.Get("打开启动器时自动启动 Server"));
        NotificationsHeading.Text = UiText.Get("通知");
        TranslationNotificationsHeading.Text = UiText.Get("翻译完成通知");
        TranslationNotificationsDescription.Text = UiText.Get("翻译成功后发送 Windows 通知，可在系统通知中心查看。");
        TranslationNotificationsSwitch.OnContent = UiText.Get("开启");
        TranslationNotificationsSwitch.OffContent = UiText.Get("关闭");
        AutomationProperties.SetName(TranslationNotificationsSwitch, UiText.Get("翻译完成通知"));
        PortHeading.Text = UiText.Get("端口与 Zotero");
        PortLabel.Text = UiText.Get("Server 端口");
        PortInput.PlaceholderText = UiText.Get("自动");
        AutomationProperties.SetName(PortInput, UiText.Get("Server 端口"));
        SavePortButton.Content = UiText.Get("保存");
        CopyAddressButton.Content = UiText.Get("复制地址");
        UpdatesHeading.Text = UiText.Get("更新");
        LauncherUpdateHeading.Text = UiText.Get("启动器更新");
        LauncherReleaseLink.Content = UiText.Get("GitHub 发布页");
        LauncherUpdateButton.Content = UiText.Get("检查更新");
        AutomationProperties.SetName(LauncherUpdateButton, UiText.Get("检查启动器更新"));
        AutomationProperties.SetName(LauncherUpdateProgress, UiText.Get("启动器下载进度"));
        ServerUpdateHeading.Text = UiText.Get("内置 Server 更新");
        UpdateButton.Content = UiText.Get("检查更新");
        AutomationProperties.SetName(UpdateButton, UiText.Get("检查上游 Server 更新"));
        AutomationProperties.SetName(ServerUpdateProgress, UiText.Get("Server 下载进度"));
        AutomationProperties.SetName(WindowBackButton, UiText.Get("返回"));
        ToolTipService.SetToolTip(WindowBackButton, UiText.Get("返回"));

        foreach (var (target, source) in messages)
            target.Text = UiText.Format(source.Format, source.Args);
    }
}
