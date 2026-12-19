using System.IO;
using System.Text.Json;

namespace Pdf2zh.Core;

internal sealed record LauncherPreferences
{
    public LauncherPreferences() { }

    public string Language { get; init; } = "zh-CN";
    public string Theme { get; init; } = "system";
    public bool CloseToTray { get; init; }
    public bool AutoStartServer { get; init; }
    public bool TranslationNotifications { get; init; }

    private static string PathName => Path.Combine(LauncherConfig.LauncherDirectory, "launcher-settings.json");

    internal static LauncherPreferences Read()
    {
        try
        {
            return JsonSerializer.Deserialize<LauncherPreferences>(File.ReadAllText(PathName))
                ?? throw new InvalidDataException("启动器设置格式无效。");
        }
        catch (FileNotFoundException) { return new LauncherPreferences(); }
        catch (DirectoryNotFoundException) { return new LauncherPreferences(); }
    }

    internal void Save()
    {
        var path = PathName;
        var temporary = path + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
