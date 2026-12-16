using System.IO;

namespace Pdf2zh.Launcher;

internal static class LauncherConfig
{
    internal const int DefaultPort = 8890;
    internal const string UserAgent = "Pdf2zh-Windows-Launcher";
    internal const string ServerRepository = "guaguastandup/zotero-pdf2zh";
    internal const string LauncherRepository = "Louaq/pdf2zh-launcher";
    internal const long MaxServerArchiveBytes = 64L * 1024 * 1024;
    internal const long MaxInstallerBytes = 2L * 1024 * 1024 * 1024;
    internal const int MaxLogCharacters = 100_000;
    internal const int LogFlushIntervalMilliseconds = 150;
    internal const int HealthCheckIntervalSeconds = 3;
    internal static readonly TimeSpan DiscoveryTimeout = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan UpdateRequestTimeout = TimeSpan.FromSeconds(40);
    internal static readonly TimeSpan InstallerDownloadTimeout = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan ServerDownloadTimeout = TimeSpan.FromMinutes(5);

    internal static string LauncherDirectory => Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
    internal static string ServerDirectory => Path.Combine(LauncherDirectory, "server");
    internal static string ServerLockPath => Path.Combine(LauncherDirectory, "server.lock");
    internal static string ServerUpdateJournalPath => Path.Combine(LauncherDirectory, "server-update-journal.json");
    internal static string ServerInstalledFilesPath => Path.Combine(LauncherDirectory, "server-installed-files.json");
    internal static string LogDirectory => Path.Combine(LauncherDirectory, "logs");
    internal static string LegacyDataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Pdf2zh.Launcher");
    internal static string UpdatesDirectory => Path.Combine(LegacyDataDirectory, "updates");
    internal static readonly Uri ReleasesPage = new($"https://github.com/{LauncherRepository}/releases");
}
