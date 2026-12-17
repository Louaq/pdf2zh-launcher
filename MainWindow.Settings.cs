using System.IO;
using System.Text.Json;
using Microsoft.UI.Xaml;

namespace Pdf2zh.Launcher;

public partial class MainWindow
{
    private LauncherPreferences preferences = new();
    private bool applyingPreferences;

    private void LoadLauncherPreferences()
    {
        try
        {
            preferences = LauncherPreferences.Read();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            SettingsStatusText.Text = "无法读取已保存的设置，已使用默认设置。";
            LogError("读取启动器设置失败", ex);
        }
    }

    private void InitializeSettings()
    {
        ApplyPreferenceControls();
        CloseToTraySwitch.Toggled += OnPreferenceChanged;
        AutoStartServerSwitch.Toggled += OnPreferenceChanged;
        AutoScrollLogSwitch.Toggled += OnPreferenceChanged;
    }

    private void ApplyPreferenceControls()
    {
        applyingPreferences = true;
        try
        {
            CloseToTraySwitch.IsOn = preferences.CloseToTray;
            AutoStartServerSwitch.IsOn = preferences.AutoStartServer;
            AutoScrollLogSwitch.IsOn = preferences.AutoScrollLog;
        }
        finally
        {
            applyingPreferences = false;
        }
    }

    private void OnPreferenceChanged(object sender, RoutedEventArgs e)
    {
        if (applyingPreferences)
            return;

        var next = new LauncherPreferences
        {
            CloseToTray = CloseToTraySwitch.IsOn,
            AutoStartServer = AutoStartServerSwitch.IsOn,
            AutoScrollLog = AutoScrollLogSwitch.IsOn,
        };
        if (next == preferences)
            return;

        try
        {
            next.Save();
            preferences = next;
            tray?.SetEnabled(preferences.CloseToTray);
            SettingsStatusText.Text = "设置已保存。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ApplyPreferenceControls();
            SettingsStatusText.Text = "无法保存设置，请检查启动器目录的写入权限。";
            LogError("保存启动器设置失败", ex);
        }
    }
}
