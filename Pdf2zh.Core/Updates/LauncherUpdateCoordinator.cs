namespace Pdf2zh.Core;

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
        Action<UiMessage> log, Action<string, long, long> logDownloadProgress,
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
                    log(new UiMessage("当前版本 v{0} 已是最新版本。", current.ToString()));
                    return false;
                }
                if (!IsInstalled)
                {
                    log(new UiMessage("GitHub 最新版 v{0} · 请手动下载便携 ZIP", release.Version.ToString()));
                    return false;
                }
                if (release.Installer is not { } candidate)
                {
                    log(new UiMessage("v{0} 暂无安装版附件。", release.Version.ToString()));
                    return false;
                }

                var label = $"正在下载启动器 v{release.Version}";
                log(new UiMessage("正在下载启动器 v{0}…", release.Version.ToString()));
                installer = await LauncherUpdates.DownloadAsync(candidate, cancellation,
                    (received, total) => logDownloadProgress(label, received, total));
                pending = installer;
                cancellation.ThrowIfCancellationRequested();
                log(new UiMessage("v{0} 已下载并校验。", release.Version.ToString()));
            }

            if (!canInstall() ||
                await ServerDiscovery.DiscoverAsync(ManagedServer.DirectoryPath, cancellation, bundledOnly: true) is not null ||
                !canInstall())
            {
                log(new UiMessage("v{0} 等待安装。请停止内置 Server，或等待当前操作结束。", installer.Release.Version.ToString()));
                return false;
            }

            cancellation.ThrowIfCancellationRequested();
            LauncherUpdates.ScheduleInstall(installer);
            log(new UiMessage("正在安装启动器 v{0}…", installer.Release.Version.ToString()));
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
