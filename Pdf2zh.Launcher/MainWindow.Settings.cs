using System.IO;
using System.Text.Json;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Pdf2zh.Launcher;

public partial class MainWindow
{
    private LauncherPreferences preferences = new();
    private bool applyingPreferences;
    private readonly Queue<string> settingsWarnings = new();
    private bool settingsDialogOpen;

    private void LoadLauncherPreferences()
    {
        try
        {
            preferences = LauncherPreferences.Read();
            if (preferences.Language != "en-US")
                preferences = preferences with { Language = "zh-CN" };
            if (preferences.Theme is not ("light" or "dark"))
                preferences = preferences with { Theme = "system" };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            ReportSettingsWarning("无法读取已保存的设置，已使用默认设置。");
            LogError("读取启动器设置失败", ex);
        }
    }

    private void InitializeSettings()
    {
        ApplyPreferenceControls();
        ApplyLanguage();
        Root.ActualThemeChanged += (_, _) => UpdateTitleBarTheme();
        ApplyTheme();
        LanguageSelector.SelectionChanged += OnPreferenceChanged;
        ThemeSelector.SelectionChanged += OnPreferenceChanged;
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
            ThemeSelector.SelectedIndex = preferences.Theme switch
            {
                "light" => 1,
                "dark" => 2,
                _ => 0,
            };
            CloseToTraySwitch.IsOn = preferences.CloseToTray;
            AutoStartServerSwitch.IsOn = preferences.AutoStartServer;
            TranslationNotificationsSwitch.IsOn = preferences.TranslationNotifications;
        }
        finally
        {
            applyingPreferences = false;
        }
    }

    private void ApplyTheme()
    {
        Root.RequestedTheme = preferences.Theme switch
        {
            "light" => ElementTheme.Light,
            "dark" => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
        UpdateTitleBarTheme();
    }

    private void UpdateTitleBarTheme()
    {
        if (AppWindowTitleBar.IsCustomizationSupported())
        {
            AppWindow.TitleBar.PreferredTheme = Root.ActualTheme == ElementTheme.Dark
                ? TitleBarTheme.Dark : TitleBarTheme.Light;
            AppWindow.TitleBar.ButtonBackgroundColor = Microsoft.UI.Colors.Transparent;
            AppWindow.TitleBar.ButtonInactiveBackgroundColor = Microsoft.UI.Colors.Transparent;
        }
    }

    private void OnPreferenceChanged(object sender, RoutedEventArgs e)
    {
        if (applyingPreferences)
            return;

        var next = new LauncherPreferences
        {
            Language = LanguageSelector.SelectedIndex == 1 ? "en-US" : "zh-CN",
            Theme = ThemeSelector.SelectedIndex switch
            {
                1 => "light",
                2 => "dark",
                _ => "system",
            },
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
            var themeChanged = preferences.Theme != next.Theme;
            var notificationsChanged = preferences.TranslationNotifications != next.TranslationNotifications;
            preferences = next;
            if (themeChanged)
                ApplyTheme();
            if (languageChanged)
            {
                ApplyLanguage();
                UpdateUi();
            }
            tray?.SetEnabled(preferences.CloseToTray);
            if (notificationsChanged && !ConfigureAppNotifications())
            {
                ReportSettingsWarning("设置已保存，但 Windows 应用通知暂不可用。");
                return;
            }
            UpdateTranslationNotifications();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ApplyPreferenceControls();
            ReportSettingsWarning("无法保存设置，请检查启动器目录的写入权限。");
            LogError("保存启动器设置失败", ex);
        }
    }

    private void ReportSettingsWarning(string message)
    {
        settingsWarnings.Enqueue(message);
        if (Root.IsLoaded)
            _ = ShowSettingsWarningsAsync();
    }

    private async Task ShowSettingsWarningsAsync()
    {
        if (closed || settingsDialogOpen || settingsWarnings.Count == 0 || Root.XamlRoot is not { } xamlRoot)
            return;

        settingsDialogOpen = true;
        try
        {
            while (!closed && settingsWarnings.TryDequeue(out var message))
            {
                var dialog = new ContentDialog
                {
                    XamlRoot = xamlRoot,
                    RequestedTheme = Root.ActualTheme,
                    Title = UiText.Get("设置提示"),
                    Content = UiText.Get(message),
                    CloseButtonText = UiText.Get("确定"),
                    DefaultButton = ContentDialogButton.Close,
                };
                await dialog.ShowAsync();
            }
        }
        catch (Exception ex)
        {
            if (!closed)
                LogError("显示设置提示失败", ex);
        }
        finally
        {
            settingsDialogOpen = false;
            if (!closed)
                ResumeLauncherUpdate();
        }
    }
}
