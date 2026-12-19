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
            if (preferences.Language != "en-US")
                preferences = preferences with { Language = "zh-CN" };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            SetMessage(SettingsStatusText, "无法读取已保存的设置，已使用默认设置。");
            LogError("读取启动器设置失败", ex);
        }
    }

    private void InitializeSettings()
    {
        ApplyPreferenceControls();
        ApplyLanguage();
        LanguageSelector.SelectionChanged += OnPreferenceChanged;
        CloseToTraySwitch.Toggled += OnPreferenceChanged;
        AutoStartServerSwitch.Toggled += OnPreferenceChanged;
        TranslationNotificationsSwitch.Toggled += OnPreferenceChanged;
    }

    private void ApplyPreferenceControls()
    {
        applyingPreferences = true;
        try
        {
            LanguageSelector.SelectedIndex = preferences.Language == "en-US" ? 1 : 0;
            CloseToTraySwitch.IsOn = preferences.CloseToTray;
            AutoStartServerSwitch.IsOn = preferences.AutoStartServer;
            TranslationNotificationsSwitch.IsOn = preferences.TranslationNotifications;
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
            Language = LanguageSelector.SelectedIndex == 1 ? "en-US" : "zh-CN",
            CloseToTray = CloseToTraySwitch.IsOn,
            AutoStartServer = AutoStartServerSwitch.IsOn,
            TranslationNotifications = TranslationNotificationsSwitch.IsOn,
        };
        if (next == preferences)
            return;

        try
        {
            next.Save();
            var languageChanged = preferences.Language != next.Language;
            preferences = next;
            if (languageChanged)
            {
                ApplyLanguage();
                UpdateUi();
            }
            tray?.SetEnabled(preferences.CloseToTray || preferences.TranslationNotifications);
            if (!preferences.TranslationNotifications)
                tray?.ClearNotification();
            UpdateTranslationNotifications();
            SetMessage(SettingsStatusText, "设置已保存。");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ApplyPreferenceControls();
            SetMessage(SettingsStatusText, "无法保存设置，请检查启动器目录的写入权限。");
            LogError("保存启动器设置失败", ex);
        }
    }
}
