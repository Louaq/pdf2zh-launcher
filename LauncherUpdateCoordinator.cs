namespace Pdf2zh.Launcher;

internal sealed class LauncherUpdateCoordinator
{
    private SemanticVersion? installedVersion;
    private LauncherUpdates.Downloaded? pending;

    internal SemanticVersion? CurrentVersion { get; private set; }
    internal bool IsInstalled => installedVersion is not null;
    internal bool IsBusy { get; private set; }
    internal bool HasPendingInstall => pending is not null;

    internal void ReadCurrentVersion()
    {
        installedVersion = LauncherUpdates.InstalledVersion();
        CurrentVersion = installedVersion ?? LauncherUpdates.PortableVersion();
    }

    internal async Task<bool> RunAsync(Func<bool> canInstall, Action refreshUi, Action<Uri> showRelease,
        Action<string> log, Action<string, long, long> logDownloadProgress,
        CancellationToken cancellation)
    {
        if (IsBusy || cancellation.IsCancellationRequested)
            return false;

        IsBusy = true;
        try
        {
            refreshUi();
            var installer = pending;
            if (installer is null)
            {
                log("正在检查 GitHub 上的启动器版本…");
                var release = await LauncherUpdates.FindLatestAsync(cancellation);
                cancellation.ThrowIfCancellationRequested();
                showRelease(release.Page);
                if (CurrentVersion is { } current && release.Version.CompareTo(current) <= 0)
                {
                    log($"当前版本 v{current} 已是最新版本。");
                    return false;
                }
                if (!IsInstalled)
                {
                    log($"GitHub 最新版 v{release.Version} · 请手动下载便携 ZIP");
                    return false;
                }
                if (release.Installer is not { } candidate)
                {
                    log($"v{release.Version} 暂无安装版附件。");
                    return false;
                }

                var label = $"正在下载启动器 v{release.Version}";
                log(label + "…");
                installer = await LauncherUpdates.DownloadAsync(candidate, cancellation,
                    (received, total) => logDownloadProgress(label, received, total));
                pending = installer;
                cancellation.ThrowIfCancellationRequested();
                log($"v{release.Version} 已下载并校验。");
            }

            if (!canInstall() ||
                await ServerDiscovery.DiscoverAsync(ManagedServer.DirectoryPath, cancellation, bundledOnly: true) is not null ||
                !canInstall())
            {
                log($"v{installer.Release.Version} 等待安装。请停止内置 Server，或等待当前操作结束。");
                return false;
            }

            cancellation.ThrowIfCancellationRequested();
            LauncherUpdates.ScheduleInstall(installer);
            log($"正在安装启动器 v{installer.Release.Version}…");
            pending = null;
            return true;
        }
        finally
        {
            IsBusy = false;
            refreshUi();
        }
    }
}
